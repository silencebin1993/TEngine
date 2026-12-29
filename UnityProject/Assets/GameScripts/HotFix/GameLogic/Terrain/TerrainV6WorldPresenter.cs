using System;
using System.Collections.Generic;
using System.Diagnostics;
using BinGames.Presentation;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 热更表现调度器：
    /// - 按镜头位置驱动 3 级 Chunk LOD（0..3=LOD0 7x7近中景防跨块水下LOD错位, 4..5=LOD1, >=6=LOD2）；
    /// - 按每帧集成预算分帧构建网格、34x34 控制图与 34x34 硬件 Bilinear 连续权重图并上传；
    /// - 同步 6 时刻太阳角与跨生态 2s 平滑氛围过渡；
    /// - 支持正式战役的实时逻辑区块（地形改造/污染/探索迷雾/建筑占位）零 GC 融合同步。
    /// </summary>
    public sealed class TerrainV6WorldPresenter : IDisposable
    {
        public const int MaxIntegratePerFrame = 4;
        public const int MaxCampaignIntegratePerFrame = 6;
        public const double StreamingFrameBudgetMs = 2.5;

        private const ulong AllBucketsMask = (1UL << 34) - 1UL;
        private const ulong RuinBucketsMask = 0xFUL << BucketRuinStart;
        private const ulong HeroWindowBucketsMask = (1UL << 26) | (1UL << 28) | (1UL << 29) | (1UL << 30) | (1UL << 31) | (1UL << 32);
        private const ulong WindowRefreshBucketsMask = RuinBucketsMask | HeroWindowBucketsMask;
        private static readonly int PropOcclusionFocusWS = Shader.PropertyToID("_TerrainOcclusionFocusWS");

        private readonly PlanetRuntimeContext _context;
        private readonly TerrainV6ChunkRenderer _renderer;
        private readonly TerrainV6AtmosphereDriver _atmosphere = new TerrainV6AtmosphereDriver();
        private readonly FarRing _farRingState = new FarRing();
        private readonly TerrainV6FarRingRenderer _farRingRenderer;
        private readonly TerrainV6FarRingRenderer.SampleFarPoint _farSampleDelegate;
        private readonly Func<float, float, float> _conformingGridHeightDelegate;
        private int _lastFarRingRadius = -1;
        private bool _farRingStrategicHidden;
        private Material _runtimeFoliageFallbackMat;
        private Material _runtimeFoliageSourceMat;
        private readonly Dictionary<long, byte> _loadedLods = new Dictionary<long, byte>();
        private readonly Dictionary<long, int> _loadedStamps = new Dictionary<long, int>();
        private readonly List<long> _toRemove = new List<long>();
        private readonly List<ChunkCoord> _pendingBuild = new List<ChunkCoord>();
        private readonly TerrainV6PropAccumulator _propAccumulator = new TerrainV6PropAccumulator(1024);
        private readonly TerrainV6DetailBatchEmitter _detailEmitter = new TerrainV6DetailBatchEmitter();
        private readonly byte[] _propPackedBuffer = new byte[TerrainV6ChunkRenderer.MaxIndirectInstances * 32];

        // 34 活跃槽零 GC 间接合批汇总缓冲（40 物理槽）：
        // 0..6=断崖Trim, 7=贴地印花, 8..15=生态散点, 16..19=废墟印章, 20..21=草海/芦苇, 22..25=线性战地套件, 26..33=英雄结构/垂藤/河岸断坎/圆石
        public const int BucketTrimStart = 0;
        public const int BucketDecalIndex = 7;
        public const int BucketScatterStart = 8;
        public const int BucketRuinStart = 16;
        public const int BucketGrassStart = 20;
        public const int BucketLinearStart = 22;
        public const int BucketHeroStart = 26;
        public const int TotalActiveBuckets = 34;
        private const int ChunkDetailSlotCount = 24; // 0..15=Trim/Decal/Scatter, 16..17=Grass(20..21), 18..21=Linear(22..25), 22=Bank(27), 23=Boulder(33)
        private const int MaxActiveChunksCached = 512;
        private const int PerBucketByteCap = TerrainV6ChunkRenderer.MaxIndirectInstances * 32; // 与 TerrainV6ChunkRenderer.MaxIndirectInstances 严格同步
        private readonly Dictionary<long, ChunkDetailCache> _chunkDetails = new Dictionary<long, ChunkDetailCache>();
        private readonly Stack<ChunkDetailCache> _chunkDetailPool = new Stack<ChunkDetailCache>();
        private readonly byte[] _bucketUploadScratch = new byte[PerBucketByteCap];
        private readonly List<TerrainPropColliderCircle> _activePropCircles = new List<TerrainPropColliderCircle>(256);
        private readonly List<float3> _mergedCirclesScratch = new List<float3>(512);
        private readonly int[] _bucketLastCounts = new int[TotalActiveBuckets];
        private ulong _dirtyBucketMask = AllBucketsMask;
        private bool _hasLastRuinWindow;
        private int _lastRuinFocusCx;
        private int _lastRuinFocusCy;
        private int _lastRuinRadius;
        private bool _enableLegacyRockFallback;

        // 时间预算熔断、并行预热与 3x3 邻域零重复查表复用缓冲
        private readonly Stopwatch _frameBudgetSw = new Stopwatch();
        private readonly List<long> _prewarmKeysScratch = new List<long>(128);
        private readonly HashSet<long> _prewarmSeenScratch = new HashSet<long>();
        private readonly TerrainV6GridSource.ChunkData[] _haloBase3x3 = new TerrainV6GridSource.ChunkData[9];
        private readonly HomeGridMap.Chunk[] _haloLogic3x3 = new HomeGridMap.Chunk[9];
        private readonly bool[] _haloExists3x3 = new bool[9];
        private ITerrainVisualTheme _lastVisualTheme;
        private bool _hadFormalBuckets;

        private static int BucketToCacheSlot(int bucketIdx)
        {
            if (bucketIdx < 16) return bucketIdx;
            if (bucketIdx >= BucketGrassStart && bucketIdx < BucketHeroStart) return 16 + (bucketIdx - BucketGrassStart);
            if (bucketIdx == BucketHeroStart + 1) return 22; // EarthRiverBank (27)
            if (bucketIdx == BucketHeroStart + 7) return 23; // RiverBoulder (33)
            return -1;
        }

        private static int CacheSlotToBucket(int slot)
        {
            if (slot < 16) return slot;
            if (slot < 22) return BucketGrassStart + (slot - 16);
            if (slot == 22) return BucketHeroStart + 1;
            return BucketHeroStart + 7;
        }

        private sealed class ChunkDetailCache
        {
            public readonly byte[][] Buckets = new byte[ChunkDetailSlotCount][];
            public readonly int[] Counts = new int[ChunkDetailSlotCount];
            public int ControlSlice;

            public ChunkDetailCache()
            {
                for (int i = 0; i < ChunkDetailSlotCount; i++)
                {
                    int cap = i == BucketDecalIndex ? 256
                        : i == 16 ? 640               // MeadowGrassPatch 宽润纯 3D 实体草海
                        : i == 17 ? 256               // ShoreReeds 河岸立体芦苇
                        : (i >= 18 && i < 22) ? 96    // Linear barriers/walls/sandbags/wrecks
                        : (i >= 22) ? 80              // EarthRiverBank / RiverBoulder
                        : (i < 7 ? 128 : 96);         // Trim / Scatter
                    Buckets[i] = new byte[cap * 32];
                }
            }

            public void ClearCounts()
            {
                for (int i = 0; i < ChunkDetailSlotCount; i++) Counts[i] = 0;
            }
        }

        public IReadOnlyList<TerrainPropColliderCircle> ActivePropCircles => _activePropCircles;
        public int ObstacleCircleRevision { get; private set; }
        public int LastTrimInstanceCount { get; private set; }
        public int LastDecalInstanceCount { get; private set; }
        public int LastScatterInstanceCount { get; private set; }
        public int LastRuinInstanceCount { get; private set; }
        public int LastGrassInstanceCount { get; private set; }
        public int LastLinearInstanceCount { get; private set; }
        public int LastHeroInstanceCount { get; private set; }

        // 战役同步零 GC 复用缓冲
        private readonly byte[] _mergedTerrain = new byte[TerrainV6Const.ChunkCells];
        private readonly ChunkSemanticCell[] _mergedSemantic = new ChunkSemanticCell[TerrainV6Const.ChunkCells];
        private readonly byte[] _mergedTerrain34 = new byte[TerrainV6Const.ControlCells];
        private readonly ChunkSemanticCell[] _mergedSemantic34 = new ChunkSemanticCell[TerrainV6Const.ControlCells];
        private readonly byte[] _mergedTerrain36 = new byte[TerrainV6Const.MeshHaloCells];
        private readonly ChunkSemanticCell[] _mergedSemantic36 = new ChunkSemanticCell[TerrainV6Const.MeshHaloCells];
        private readonly Color32[] _mergedControl34 = new Color32[TerrainV6Const.ControlCells];
        private readonly Color32[] _mergedBlend34 = new Color32[TerrainV6Const.ControlCells];
        private readonly List<Matrix4x4> _primaryRocksScratch = new List<Matrix4x4>(32);
        private readonly List<Matrix4x4> _variantRocksScratch = new List<Matrix4x4>(32);
        private float _rockPrimaryBaseScale = 0.7f;
        private float _rockVariantBaseScale = 0.7f;
        private bool _hasRockAssets;

        private int _lastRevision = -1;
        private bool _lastWhiteTide;
        private Vector3 _lastParentPos;
        private bool _hasParentPos;
        private int _disposedCount;
        private bool _disposed;

        private struct ChunkCoord
        {
            public int X;
            public int Y;
            public byte Lod;
            public int Stamp;
            public int DistSq;
        }

        public TerrainV6ChunkRenderer Renderer => _renderer;
        public TerrainV6AtmosphereDriver Atmosphere => _atmosphere;
        public TerrainV6FarRingRenderer FarRingRenderer => _farRingRenderer;
        public FarRing FarRingState => _farRingState;
        public PlanetRuntimeContext Context => _context;
        public int ActiveChunkCount => _renderer.ActiveChunkCount;
        public int WindowChunkX { get; private set; }
        public int WindowChunkY { get; private set; }
        public int WindowRadius { get; private set; }

        /// <summary>查询区块 (cx, cy) 当前是否处于活跃渲染窗口中（与 <see cref="ActiveChunkCount"/> 保持同步）。</summary>
        public bool HasActiveChunk(int cx, int cy) => !_disposed && _loadedLods.ContainsKey(TerrainV6Math.PackChunkKey(cx, cy));

        /// <summary>控制远景环在战略地图打开时自动隐藏（收口 PL-TER-06 FarRing 契约）。</summary>
        public void SetFarRingStrategicMapHidden(bool strategicMapOpen)
        {
            _farRingStrategicHidden = strategicMapOpen;
            _farRingRenderer?.SetVisible(!strategicMapOpen);
        }

        /// <summary>采样唯一真源连续自然地形高度（供 LabViewer 锚点贴地、镜头防穿地与表现层对齐）。</summary>
        public float SampleContinuousHeight(float wx, float wz)
        {
            if (_disposed || _context?.Source?.Plan == null) return 0f;
            return TerrainV6ContinuousField.SampleHeight(_context.Source.Plan, wx, wz);
        }

        /// <summary>采样唯一真源连续自然地形完整语义（高度、光滑法线、坡度、侵蚀度、弯道切线与生态）。</summary>
        public ContinuousTerrainSample SampleContinuous(float wx, float wz)
        {
            if (_disposed || _context?.Source?.Plan == null)
            {
                return new ContinuousTerrainSample { Normal = new float3(0f, 1f, 0f), RoadTangent = new float2(0f, 1f) };
            }
            return TerrainV6ContinuousField.Sample(_context.Source.Plan, wx, wz);
        }

        /// <summary>设置高楼/高架桥/跨街管/垂藤透视防遮挡焦点（写入全局 _TerrainOcclusionFocusWS）。</summary>
        public void SetOcclusionFocusWorldPos(Vector3 pos, bool enabled)
        {
            Shader.SetGlobalVector(PropOcclusionFocusWS, new Vector4(pos.x, pos.y, pos.z, enabled ? 1.0f : 0.0f));
        }

        /// <summary>定位指定类别的英雄地标槽位（供实拍机位与任务指引直接复用）。</summary>
        public bool TryFindHeroLandmark(byte category, out PlannedLandmarkSlot slot)
        {
            slot = default;
            if (_disposed || _context?.Source?.Plan == null || !_context.Source.Plan.Landmarks.IsCreated) return false;
            var landmarks = _context.Source.Plan.Landmarks;
            for (int i = 0; i < landmarks.Length; i++)
            {
                if (landmarks[i].Category == category)
                {
                    slot = landmarks[i];
                    return true;
                }
            }
            return false;
        }

        public bool TryFindStoneArchBridge(out PlannedLandmarkSlot slot) =>
            TryFindHeroLandmark(LandmarkCategoryV6.StoneArchBridge, out slot);

        public bool TryFindTownCenter(int townId, out PlannedLandmarkSlot slot)
        {
            slot = default;
            if (_disposed || _context?.Source?.Plan == null || !_context.Source.Plan.Landmarks.IsCreated) return false;
            var landmarks = _context.Source.Plan.Landmarks;
            for (int i = 0; i < landmarks.Length; i++)
            {
                if (landmarks[i].Category == LandmarkCategoryV6.RuinTownCenter && landmarks[i].ParentTownId == townId)
                {
                    slot = landmarks[i];
                    return true;
                }
            }
            return false;
        }

        public bool TryFindUrbanViaduct(int preferredTownId, out PlannedLandmarkSlot slot)
        {
            slot = default;
            if (_disposed || _context?.Source?.Plan == null || !_context.Source.Plan.Landmarks.IsCreated) return false;
            var landmarks = _context.Source.Plan.Landmarks;
            bool foundFallback = false;
            PlannedLandmarkSlot fallback = default;
            for (int i = 0; i < landmarks.Length; i++)
            {
                if (landmarks[i].Category != LandmarkCategoryV6.UrbanViaduct) continue;
                if (landmarks[i].ParentTownId == preferredTownId)
                {
                    slot = landmarks[i];
                    return true;
                }
                if (!foundFallback)
                {
                    fallback = landmarks[i];
                    foundFallback = true;
                }
            }
            if (foundFallback)
            {
                slot = fallback;
                return true;
            }
            return false;
        }

        public TerrainV6WorldPresenter(PlanetRuntimeContext context, Transform parent, int controlPoolCapacity = TerrainV6ControlTexPool.DefaultSliceCapacity)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _renderer = new TerrainV6ChunkRenderer(parent, controlPoolCapacity);
            Shader.SetGlobalVector(PropOcclusionFocusWS, Vector4.zero);
            _farRingRenderer = new TerrainV6FarRingRenderer(parent);
            _farSampleDelegate = SampleFarRingPoint;
            _conformingGridHeightDelegate = SampleRenderHeightForBuildGrid;

            _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
            _lastRevision = _context.Revision;
            _lastWhiteTide = _context.WhiteTideActivated;
            _lastVisualTheme = _context.VisualTheme;
            _hadFormalBuckets = HasAnyFormalIndirectAssets();
        }

        private void SampleFarRingPoint(float wx, float wz, out float heightY, out float meadowW, out float jungleW, out float oceanW)
        {
            TerrainV6ContinuousField.SampleFarHorizon(_context.Source.Plan, wx, wz, out heightY, out meadowW, out jungleW, out oceanW);
        }

        private float SampleRenderHeightForBuildGrid(float wx, float wz)
        {
            return SampleContinuousHeight(wx, wz) + _renderer.OriginOffset.y;
        }

        private void UpdateFarRing(int focusCx, int focusCy, int radius)
        {
            if (_farRingRenderer == null || _context?.Source?.Plan == null) return;
            bool strategicHidden = _farRingStrategicHidden;
            bool chunkMoved = _farRingState.UpdateWindowChunk(focusCx, focusCy, strategicHidden);
            _farRingRenderer.SetVisible(_farRingState.Visible);
            if (!_farRingState.Visible) return;
            if (chunkMoved || _lastFarRingRadius != radius)
            {
                _lastFarRingRadius = radius;
                _farRingRenderer.RebuildForWindow(focusCx, focusCy, radius, _renderer.OriginOffset, _farSampleDelegate);
            }
        }

        public void SyncWindow(
            Vector3 focusWorldPos,
            int viewRadiusChunks,
            float normalizedTimeOfDay01,
            float deltaTime,
            bool buildAllImmediate = false,
            Light directionalSun = null)
        {
            if (_disposed) return;

            _context.Source.PollCompletedPrefetches();

            bool hasFormalBuckets = HasAnyFormalIndirectAssets();
            bool themeChanged = !ReferenceEquals(_lastVisualTheme, _context.VisualTheme) || _hadFormalBuckets != hasFormalBuckets;
            if (_lastRevision != _context.Revision || _lastWhiteTide != _context.WhiteTideActivated || themeChanged)
            {
                _loadedLods.Clear();
                ReleaseAllDetailCaches();
                _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
                _lastRevision = _context.Revision;
                _lastWhiteTide = _context.WhiteTideActivated;
                _lastVisualTheme = _context.VisualTheme;
                _hadFormalBuckets = hasFormalBuckets;
                _dirtyBucketMask = AllBucketsMask;
                _hasLastRuinWindow = false;
                _lastFarRingRadius = -1;
            }

            _renderer.SetViewOriginOffset(Vector3.zero);

            int focusWx = Mathf.FloorToInt(focusWorldPos.x);
            int focusWz = Mathf.FloorToInt(focusWorldPos.z);
            int focusCx = TerrainV6Math.FloorDiv(focusWx, TerrainV6Const.ChunkSize);
            int focusCy = TerrainV6Math.FloorDiv(focusWz, TerrainV6Const.ChunkSize);
            int radius = Mathf.Clamp(viewRadiusChunks, 1, 10);

            UpdateAtmosphereForFocus(focusWx, focusWz, focusCx, focusCy, normalizedTimeOfDay01, deltaTime, directionalSun, buildAllImmediate);
            UpdateFarRing(focusCx, focusCy, radius);

            // 1. 卸载超出视窗的 Chunk
            _toRemove.Clear();
            foreach (var kv in _loadedLods)
            {
                int cx = (int)(kv.Key >> 32);
                int cy = (int)kv.Key;
                if (Mathf.Abs(cx - focusCx) > radius || Mathf.Abs(cy - focusCy) > radius)
                {
                    _toRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < _toRemove.Count; i++)
            {
                long rk = _toRemove[i];
                _loadedLods.Remove(rk);
                ReleaseChunkDetailCache(rk);
                _renderer.ReleaseSlot(rk);
            }

            // 2. 收集需要新建或切换 LOD 的 Chunk，按近到远排序
            _pendingBuild.Clear();
            for (int cy = focusCy - radius; cy <= focusCy + radius; cy++)
            {
                for (int cx = focusCx - radius; cx <= focusCx + radius; cx++)
                {
                    if (!_context.Source.ChunkExists(cx, cy, TerrainV6Const.ChunkSize)) continue;
                    int dx = cx - focusCx;
                    int dy = cy - focusCy;
                    int cheb = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                    byte targetLod = cheb <= 3 ? (byte)TerrainV6LodLevel.Lod0_Full32
                        : (cheb <= 5 ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8);

                    long key = TerrainV6Math.PackChunkKey(cx, cy);
                    if (!_loadedLods.TryGetValue(key, out byte loadedLod) || loadedLod != targetLod)
                    {
                        _pendingBuild.Add(new ChunkCoord { X = cx, Y = cy, Lod = targetLod, DistSq = dx * dx + dy * dy });
                    }
                }
            }
            _pendingBuild.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

            bool anyUpdated = false;
            if (_pendingBuild.Count > 0)
            {
                if (buildAllImmediate)
                {
                    PrewarmPendingNeighborhoodsParallel(_pendingBuild.Count);
                    _renderer.BeginControlBatch();
                    try
                    {
                        for (int i = 0; i < _pendingBuild.Count; i++)
                        {
                            BuildStandardChunk(_pendingBuild[i], hasFormalBuckets);
                            anyUpdated = true;
                        }
                    }
                    finally
                    {
                        _renderer.FlushControlBatch();
                    }
                }
                else
                {
                    // 先把缺失的 3x3 邻域数据排入后台 Burst Job Ring 并立刻唤醒工作线程
                    SchedulePendingPrefetches();

                    _frameBudgetSw.Restart();
                    _renderer.BeginControlBatch();
                    int integrated = 0;
                    try
                    {
                        for (int i = 0; i < _pendingBuild.Count && integrated < MaxIntegratePerFrame; i++)
                        {
                            ChunkCoord cc = _pendingBuild[i];
                            if (!IsNeighborhoodCached(cc.X, cc.Y)) continue;
                            if (integrated > 0 && _frameBudgetSw.Elapsed.TotalMilliseconds >= StreamingFrameBudgetMs) break;

                            BuildStandardChunk(cc, hasFormalBuckets);
                            integrated++;
                            anyUpdated = true;
                            if (_frameBudgetSw.Elapsed.TotalMilliseconds >= StreamingFrameBudgetMs) break;
                        }

                        if (integrated == 0)
                        {
                            _context.Source.PollCompletedPrefetches();
                            if (_context.Source.InFlightCount == 0)
                            {
                                // 无后台工作线程推进时的安全兜底：每帧仅同步预热 1 个最小单元，绝不一次卡死 9~52 块
                                WarmOneMissingNeighborhoodCell(_pendingBuild[0].X, _pendingBuild[0].Y);
                            }
                        }
                    }
                    finally
                    {
                        _renderer.FlushControlBatch();
                    }
                }
            }

            // 3. 若主题装配了正式间接桶资产，仅增量重打包并上传脏桶（稳态 0 B GC）
            if (hasFormalBuckets)
            {
                MarkRuinWindowDirtyIfChanged(focusCx, focusCy, radius);
                RebuildAndUploadDirtyBuckets(focusWorldPos, focusCx, focusCy, radius);
                _renderer.SubmitAllIndirectBuckets();
            }
            else
            {
                if (anyUpdated && _context.VisualTheme != null &&
                    _context.VisualTheme.TryResolveScatterPool(0, TerrainCodeV6.Buildable, 0, out ScatterPoolBlob blob) &&
                    blob.Meshes != null && blob.Meshes.Length > 0 && blob.Meshes[0] != null && blob.Material != null)
                {
                    _propAccumulator.Clear();
                    foreach (var kv in _loadedLods)
                    {
                        if (kv.Value == (byte)TerrainV6LodLevel.Lod2_Coarse8) continue;
                        int cx = (int)(kv.Key >> 32);
                        int cy = (int)kv.Key;
                        TerrainV6GridSource.ChunkData cd = _context.Source.GetOrGenerateChunk(cx, cy);
                        _propAccumulator.AppendChunk(
                            _context.Source.Plan.PlanetSeed,
                            cx,
                            cy,
                            (TerrainV6LodLevel)kv.Value,
                            0,
                            cd.Terrain,
                            cd.Hazard,
                            cd.Semantic,
                            TerrainV6ChunkRenderer.MaxIndirectInstances);
                    }
                    int count = _propAccumulator.CopyPackedBytes(_propPackedBuffer);
                    if (count > 0)
                    {
                        _renderer.UploadIndirectInstances(_propPackedBuffer, count, blob.Meshes[0], blob.Material, new Bounds(focusWorldPos, new Vector3(1024f, 64f, 1024f)));
                    }
                }
                _renderer.SubmitIndirectDraws();
            }
        }

        private void BuildStandardChunk(in ChunkCoord cc, bool hasFormalBuckets)
        {
            long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
            TerrainV6GridSource.ChunkData chunkData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);

            var slot = _renderer.AcquireOrUpdateSlot(key, cc.X, cc.Y, cc.Lod, chunkData.ControlPixels34, chunkData.BlendPixels34, out Mesh gMesh, out Mesh wMesh);
            FillHalo36And34(cc.X, cc.Y, chunkData.Terrain, chunkData.Semantic, null);
            TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(_context.Source.Plan, cc.X, cc.Y, _mergedTerrain36, _mergedSemantic36, (TerrainV6LodLevel)cc.Lod, gMesh, controlSlice: slot.ControlSlice, planetId: _context.PlanetId);
            bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, (TerrainV6LodLevel)cc.Lod, wMesh);
            _renderer.SetSlotWaterVisible(slot, hasWater);
            _renderer.SetSlotGroundShadowCasting(slot, cc.Lod != (byte)TerrainV6LodLevel.Lod2_Coarse8 && ChunkHasCliffOrCover(chunkData.Terrain));
            if (hasFormalBuckets)
            {
                RebuildChunkDetailCache(key, cc.X, cc.Y, (TerrainV6LodLevel)cc.Lod, slot.ControlSlice, chunkData.Hazard);
            }
            _loadedLods[key] = cc.Lod;
        }

        /// <summary>
        /// 正式战役专用实时同步入口：将 HomeGridMap 中的权威地形码、污染、迷雾、建筑/带/管占位
        /// 与 GenV6 的有机多生态/高差语义及 3 级 LOD URP 渲染融为一体（0 原生容器分配）。
        /// </summary>
        public void SyncCampaignWindow(
            CampaignState state,
            HomeGridMap map,
            GridCell focus,
            int viewRadiusChunks,
            float normalizedTimeOfDay01,
            float deltaTime,
            bool pollutionView,
            bool whiteTideRevealed,
            Transform rootTransform = null,
            Light directionalSun = null,
            bool buildAllImmediate = false)
        {
            if (_disposed || map == null) return;
            _activePurifyState = state;

            _context.Source.PollCompletedPrefetches();

            bool hasFormalBuckets = HasAnyFormalIndirectAssets();
            bool themeChanged = !ReferenceEquals(_lastVisualTheme, _context.VisualTheme) || _hadFormalBuckets != hasFormalBuckets;
            if (_lastRevision != _context.Revision || _lastWhiteTide != whiteTideRevealed || themeChanged)
            {
                _loadedLods.Clear();
                _loadedStamps.Clear();
                ReleaseAllDetailCaches();
                _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, whiteTideRevealed);
                _lastRevision = _context.Revision;
                _lastWhiteTide = whiteTideRevealed;
                _lastVisualTheme = _context.VisualTheme;
                _hadFormalBuckets = hasFormalBuckets;
                _dirtyBucketMask = AllBucketsMask;
                _hasLastRuinWindow = false;
                _lastFarRingRadius = -1;
            }

            // 挂接 GenV6 连续地形高度采样给贴地 9×9 建造格线（严格独立于 S-40 PlLocalGridHook，Dispose 时自动解绑）
            if (!ReferenceEquals(WorldTerrainOverlay.GenV6HeightSampler, _conformingGridHeightDelegate))
            {
                WorldTerrainOverlay.GenV6HeightSampler = _conformingGridHeightDelegate;
            }

            _renderer.SetViewOriginOffset(rootTransform != null ? rootTransform.position : Vector3.zero);

            if (rootTransform != null)
            {
                Vector3 curPos = rootTransform.position;
                if (!_hasParentPos || (curPos - _lastParentPos).sqrMagnitude > 1e-4f)
                {
                    _lastParentPos = curPos;
                    _hasParentPos = true;
                    _renderer.RefreshAllChunkControlParams();
                }
            }

            int focusCx = TerrainV6Math.FloorDiv(focus.X, TerrainV6Const.ChunkSize);
            int focusCy = TerrainV6Math.FloorDiv(focus.Y, TerrainV6Const.ChunkSize);
            int radius = Mathf.Clamp(viewRadiusChunks, 1, 10);
            WindowChunkX = focusCx;
            WindowChunkY = focusCy;
            WindowRadius = radius;

            UpdateAtmosphereForFocus(focus.X, focus.Y, focusCx, focusCy, normalizedTimeOfDay01, deltaTime, directionalSun, buildAllImmediate);
            UpdateFarRing(focusCx, focusCy, radius);
            // 正式战役单权责合成：仅在晴天（WeatherView 未接管雾）时同步晴天线性远景雾；不抢 DayNightLighting 主光强；始终同步天空盒与水体天空反射
            bool clearWeatherFog = GameLogic.View.WeatherView.FogDensity <= 1e-5f;
            Camera campaignCam = GameLogic.Campaign.WorldSim.WorldView.Camera != null
                ? GameLogic.Campaign.WorldSim.WorldView.Camera
                : Camera.main;
            _atmosphere.ApplyToScene(
                directionalSun,
                campaignCam,
                overrideFog: clearWeatherFog,
                overrideSun: false,
                ambientScale: GameLogic.View.DayNightLighting.Brightness);

            // 1. 卸载超出视窗的区块
            _toRemove.Clear();
            foreach (var kv in _loadedLods)
            {
                int cx = (int)(kv.Key >> 32);
                int cy = (int)kv.Key;
                if (Mathf.Abs(cx - focusCx) > radius || Mathf.Abs(cy - focusCy) > radius)
                {
                    _toRemove.Add(kv.Key);
                }
            }
            for (int i = 0; i < _toRemove.Count; i++)
            {
                long rk = _toRemove[i];
                _loadedLods.Remove(rk);
                _loadedStamps.Remove(rk);
                ReleaseChunkDetailCache(rk);
                _renderer.ReleaseSlot(rk);
            }

            // 2. 收集新建 / LOD 切换 / 逻辑内容或迷雾发生变化的区块
            _pendingBuild.Clear();
            for (int cy = focusCy - radius; cy <= focusCy + radius; cy++)
            {
                for (int cx = focusCx - radius; cx <= focusCx + radius; cx++)
                {
                    if (!_context.Source.ChunkExists(cx, cy, TerrainV6Const.ChunkSize)) continue;
                    int dx = cx - focusCx;
                    int dy = cy - focusCy;
                    int cheb = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                    byte targetLod = cheb <= 3 ? (byte)TerrainV6LodLevel.Lod0_Full32
                        : (cheb <= 5 ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8);

                    HomeGridMap.Chunk logicChunk = map.TryGetLoaded(cx, cy);
                    int contentRev = logicChunk != null ? logicChunk.ContentRevision : -1;
                    int expRev = logicChunk != null ? logicChunk.ExploredMaskRevision : -1;
                    int structFlag = (logicChunk != null && logicChunk.HasStructures()) ? 1 : 0;
                    int stamp = ComputeCampaignStamp(targetLod, contentRev, expRev, structFlag, pollutionView, whiteTideRevealed);

                    long key = TerrainV6Math.PackChunkKey(cx, cy);
                    if (!_loadedLods.TryGetValue(key, out byte loadedLod) || loadedLod != targetLod ||
                        !_loadedStamps.TryGetValue(key, out int loadedStamp) || loadedStamp != stamp)
                    {
                        _pendingBuild.Add(new ChunkCoord
                        {
                            X = cx,
                            Y = cy,
                            Lod = targetLod,
                            Stamp = stamp,
                            DistSq = dx * dx + dy * dy
                        });
                    }
                }
            }
            _pendingBuild.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

            if (_pendingBuild.Count > 0)
            {
                if (buildAllImmediate)
                {
                    PrewarmPendingNeighborhoodsParallel(_pendingBuild.Count);
                    _renderer.BeginControlBatch();
                    try
                    {
                        for (int i = 0; i < _pendingBuild.Count; i++)
                        {
                            BuildCampaignChunk(_pendingBuild[i], map, pollutionView, hasFormalBuckets);
                        }
                    }
                    finally
                    {
                        _renderer.FlushControlBatch();
                    }
                }
                else
                {
                    // 先把缺失的 3x3 邻域数据排入后台 Burst Job Ring 并立刻唤醒工作线程
                    SchedulePendingPrefetches();

                    _frameBudgetSw.Restart();
                    _renderer.BeginControlBatch();
                    int integrated = 0;
                    try
                    {
                        for (int i = 0; i < _pendingBuild.Count && integrated < MaxCampaignIntegratePerFrame; i++)
                        {
                            ChunkCoord cc = _pendingBuild[i];
                            if (!IsNeighborhoodCached(cc.X, cc.Y)) continue;
                            if (integrated > 0 && _frameBudgetSw.Elapsed.TotalMilliseconds >= StreamingFrameBudgetMs) break;

                            BuildCampaignChunk(cc, map, pollutionView, hasFormalBuckets);
                            integrated++;
                            if (_frameBudgetSw.Elapsed.TotalMilliseconds >= StreamingFrameBudgetMs) break;
                        }

                        if (integrated == 0)
                        {
                            _context.Source.PollCompletedPrefetches();
                            if (_context.Source.InFlightCount == 0)
                            {
                                WarmOneMissingNeighborhoodCell(_pendingBuild[0].X, _pendingBuild[0].Y);
                            }
                        }
                    }
                    finally
                    {
                        _renderer.FlushControlBatch();
                    }
                }
            }

            if (hasFormalBuckets)
            {
                MarkRuinWindowDirtyIfChanged(focusCx, focusCy, radius);
                RebuildAndUploadDirtyBuckets(new Vector3(focus.X, 0f, focus.Y), focusCx, focusCy, radius);
                _renderer.SubmitAllIndirectBuckets();
            }
            else if (_enableLegacyRockFallback)
            {
                _renderer.DrawInstancedRocks();
            }
        }

        private void BuildCampaignChunk(in ChunkCoord cc, HomeGridMap map, bool pollutionView, bool hasFormalBuckets)
        {
            long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
            TerrainV6GridSource.ChunkData baseData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);
            HomeGridMap.Chunk logicChunk = map.TryGetLoaded(cc.X, cc.Y);

            MergeCampaignChunkData(baseData, logicChunk, map, cc.X, cc.Y, pollutionView);
            FillHalo36And34(cc.X, cc.Y, _mergedTerrain, _mergedSemantic, map);

            var slot = _renderer.AcquireOrUpdateSlot(key, cc.X, cc.Y, cc.Lod, _mergedControl34, _mergedBlend34, out Mesh gMesh, out Mesh wMesh);
            TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(_context.Source.Plan, cc.X, cc.Y, _mergedTerrain36, _mergedSemantic36, (TerrainV6LodLevel)cc.Lod, gMesh, controlSlice: slot.ControlSlice, planetId: _context.PlanetId);
            bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, (TerrainV6LodLevel)cc.Lod, wMesh);
            _renderer.SetSlotWaterVisible(slot, hasWater);
            _renderer.SetSlotGroundShadowCasting(slot, cc.Lod != (byte)TerrainV6LodLevel.Lod2_Coarse8 && ChunkHasCliffOrCover(_mergedTerrain));
            if (hasFormalBuckets)
            {
                RebuildChunkDetailCache(key, cc.X, cc.Y, (TerrainV6LodLevel)cc.Lod, slot.ControlSlice, logicChunk != null ? logicChunk.Pollution : baseData.Hazard);
            }
            if (_enableLegacyRockFallback && !hasFormalBuckets)
            {
                BuildAndAttachSlotRocks(slot, cc.X, cc.Y, (TerrainV6LodLevel)cc.Lod, _mergedTerrain, _mergedSemantic, logicChunk);
            }
            else
            {
                _renderer.SetSlotRocks(slot, null, null);
            }

            _loadedLods[key] = cc.Lod;
            _loadedStamps[key] = cc.Stamp;
        }

        private void UpdateAtmosphereForFocus(
            int focusWx,
            int focusWz,
            int focusCx,
            int focusCy,
            float normalizedTimeOfDay01,
            float deltaTime,
            Light directionalSun,
            bool allowSyncChunkGen)
        {
            byte biomeId;
            if (_context.Source.TryGetCachedChunk(focusCx, focusCy, out TerrainV6GridSource.ChunkData cached))
            {
                int lx = focusWx - focusCx * TerrainV6Const.ChunkSize;
                int ly = focusWz - focusCy * TerrainV6Const.ChunkSize;
                biomeId = cached.Semantic[ly * TerrainV6Const.ChunkSize + lx].BiomeId;
            }
            else if (allowSyncChunkGen)
            {
                if (!_context.Source.SampleSemantic(focusWx, focusWz, out _, out ChunkSemanticCell centerSem)) return;
                biomeId = centerSem.BiomeId;
            }
            else
            {
                // 流式扫图经过未缓存区块时：直接 O(1) 采样连续真源生态，绝不在主线程同步触发整块 Chunk 生成
                _context.Source.TryPrefetchChunk(focusCx, focusCy);
                biomeId = TerrainV6ContinuousField.Sample(_context.Source.Plan, focusWx + 0.5f, focusWz + 0.5f).DominantBiome;
            }
            _atmosphere.Update(_context.VisualTheme.Atmosphere, _context.VisualTheme, biomeId, normalizedTimeOfDay01, deltaTime, directionalSun);
        }

        private bool IsNeighborhoodCached(int cx, int cy)
        {
            TerrainV6GridSource src = _context.Source;
            const int CS = TerrainV6Const.ChunkSize;
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = cy + dy;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = cx + dx;
                    if (!src.IsChunkCached(nx, ny) && src.ChunkExists(nx, ny, CS))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private void SchedulePendingPrefetches()
        {
            TerrainV6GridSource src = _context.Source;
            int maxInflight = src.MaxInFlight;
            if (src.InFlightCount >= maxInflight) return;

            bool scheduledAny = false;
            for (int i = 0; i < _pendingBuild.Count && src.InFlightCount < maxInflight; i++)
            {
                ChunkCoord cc = _pendingBuild[i];
                if (src.TryPrefetchChunk(cc.X, cc.Y)) scheduledAny = true;
                if (src.InFlightCount >= maxInflight) break;

                for (int dy = -1; dy <= 1 && src.InFlightCount < maxInflight; dy++)
                {
                    for (int dx = -1; dx <= 1 && src.InFlightCount < maxInflight; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        if (src.TryPrefetchChunk(cc.X + dx, cc.Y + dy)) scheduledAny = true;
                    }
                }
            }
            if (scheduledAny)
            {
                src.KickPrefetch();
            }
        }

        private void WarmOneMissingNeighborhoodCell(int cx, int cy)
        {
            TerrainV6GridSource src = _context.Source;
            const int CS = TerrainV6Const.ChunkSize;
            if (!src.IsChunkCached(cx, cy) && src.ChunkExists(cx, cy, CS))
            {
                src.GetOrGenerateChunk(cx, cy);
                return;
            }
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int nx = cx + dx;
                    int ny = cy + dy;
                    if (!src.IsChunkCached(nx, ny) && src.ChunkExists(nx, ny, CS))
                    {
                        src.GetOrGenerateChunk(nx, ny);
                        return;
                    }
                }
            }
        }

        private void PrewarmPendingNeighborhoodsParallel(int count)
        {
            TerrainV6GridSource src = _context.Source;
            const int CS = TerrainV6Const.ChunkSize;
            _prewarmKeysScratch.Clear();
            _prewarmSeenScratch.Clear();

            for (int i = 0; i < count; i++)
            {
                ChunkCoord cc = _pendingBuild[i];
                for (int dy = -1; dy <= 1; dy++)
                {
                    int ny = cc.Y + dy;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int nx = cc.X + dx;
                        if (src.IsChunkCached(nx, ny) || !src.ChunkExists(nx, ny, CS)) continue;
                        long k = TerrainV6Math.PackChunkKey(nx, ny);
                        if (_prewarmSeenScratch.Add(k))
                        {
                            _prewarmKeysScratch.Add(k);
                        }
                    }
                }
            }

            if (_prewarmKeysScratch.Count > 0)
            {
                src.PrewarmChunksParallel(_prewarmKeysScratch);
            }
        }

        private static bool ChunkHasCliffOrCover(byte[] terrain32)
        {
            for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
            {
                byte c = terrain32[i];
                if (c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff || c == TerrainCodeV6.CoverWall)
                {
                    return true;
                }
            }
            return false;
        }

        private void MarkRuinWindowDirtyIfChanged(int focusCx, int focusCy, int radius)
        {
            if (!_hasLastRuinWindow || _lastRuinFocusCx != focusCx || _lastRuinFocusCy != focusCy || _lastRuinRadius != radius)
            {
                _hasLastRuinWindow = true;
                _lastRuinFocusCx = focusCx;
                _lastRuinFocusCy = focusCy;
                _lastRuinRadius = radius;
                _dirtyBucketMask |= WindowRefreshBucketsMask;
            }
        }

        /// <summary>挂接现有地表细节贴图/法线及 3D 悬崖岩石资源，立即提升地形质感与山体立体感。</summary>
        public void AttachCampaignDetailAssets(
            Texture soilTex,
            Texture soilNormal,
            Texture cliffTex,
            Mesh rockMesh,
            Mesh rockVariantMesh,
            Material propMat)
        {
            if (_disposed) return;
            _renderer.SetLegacyDetailProfile(soilTex, soilNormal, cliffTex, rockMesh, rockVariantMesh, propMat);
            _hasRockAssets = rockMesh != null && propMat != null;
            _enableLegacyRockFallback = _hasRockAssets;
            if (rockMesh != null)
            {
                float w = Mathf.Max(0.05f, Mathf.Max(rockMesh.bounds.size.x, rockMesh.bounds.size.z));
                _rockPrimaryBaseScale = Mathf.Min(1.25f / w, 1.35f);
            }
            if (rockVariantMesh != null)
            {
                float w = Mathf.Max(0.05f, Mathf.Max(rockVariantMesh.bounds.size.x, rockVariantMesh.bounds.size.z));
                _rockVariantBaseScale = Mathf.Min(1.25f / w, 1.35f);
            }
            else
            {
                _rockVariantBaseScale = _rockPrimaryBaseScale;
            }
            _loadedStamps.Clear(); // 触发一次岩石矩阵刷新
        }

        private void BuildAndAttachSlotRocks(
            TerrainV6ChunkRenderer.RenderSlot slot,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            byte[] terrain,
            ChunkSemanticCell[] semantic,
            HomeGridMap.Chunk logicChunk)
        {
            _primaryRocksScratch.Clear();
            _variantRocksScratch.Clear();
            if (!_hasRockAssets || lod == TerrainV6LodLevel.Lod2_Coarse8)
            {
                _renderer.SetSlotRocks(slot, _primaryRocksScratch, _variantRocksScratch);
                return;
            }

            const int CS = TerrainV6Const.ChunkSize;
            int maxRocks = lod == TerrainV6LodLevel.Lod0_Full32 ? 28 : 10;
            int stride = lod == TerrainV6LodLevel.Lod0_Full32 ? 2 : 4;
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(_context.Source.Plan.PlanetSeed ^ 0x524F434Bu, chunkX, chunkY);
            Vector3 off = _renderer.OriginOffset;
            float baseX = chunkX * CS + off.x;
            float baseZ = chunkY * CS + off.z;
            int placed = 0;

            for (int ly = 0; ly < CS && placed < maxRocks; ly += stride)
            {
                for (int lx = 0; lx < CS && placed < maxRocks; lx += stride)
                {
                    int idx = ly * CS + lx;
                    byte code = terrain[idx];
                    if (code != TerrainCodeV6.Cliff && code != TerrainCodeV6.LowCliff && code != TerrainCodeV6.CoverWall)
                    {
                        continue;
                    }
                    if (logicChunk != null && logicChunk.Explored[idx] == 0) continue;

                    // 严格检查 36×36 邻域 8 邻格（含跨 Chunk 边界）：凡紧邻任何平地/道路/水域的边缘悬崖均不放 3D 大岩块，仅放在山体内部峰区
                    const int Halo36 = TerrainV6Const.MeshHaloSize;
                    const int Margin36 = TerrainV6Const.MeshHaloMargin;
                    int hx36 = lx + Margin36;
                    int hy36 = ly + Margin36;
                    bool onCliffRim = false;
                    for (int oy = -1; oy <= 1 && !onCliffRim; oy++)
                    {
                        int r36 = (hy36 + oy) * Halo36;
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            if (ox == 0 && oy == 0) continue;
                            if (!IsCliffOrObstacleCode(_mergedTerrain36[r36 + hx36 + ox]))
                            {
                                onCliffRim = true;
                                break;
                            }
                        }
                    }
                    if (onCliffRim) continue;

                    uint h = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x524B5354u);
                    if ((h & 255u) > (code == TerrainCodeV6.Cliff ? 128u : 72u)) continue;

                    float hMeters = TerrainV6Height.DecodeCellHeight(code, semantic[idx].HeightTierAndRelief);
                    bool useVar = (h & 256u) != 0u;
                    float sMul = (useVar ? _rockVariantBaseScale : _rockPrimaryBaseScale) * (0.75f + ((h >> 12) & 0x1Fu) * 0.025f);
                    float yaw = (h & 0xFFu) * (360f / 256f);
                    float jx = (((h >> 16) & 0x3Fu) / 63f - 0.5f) * 0.40f;
                    float jz = (((h >> 22) & 0x3Fu) / 63f - 0.5f) * 0.40f;

                    var pos = new Vector3(baseX + lx + 0.5f + jx, off.y + hMeters - 0.25f, baseZ + ly + 0.5f + jz);
                    var mtx = Matrix4x4.TRS(pos, Quaternion.Euler(0f, yaw, 0f), new Vector3(sMul, sMul * 1.15f, sMul));
                    if (useVar) _variantRocksScratch.Add(mtx);
                    else _primaryRocksScratch.Add(mtx);
                    placed++;
                }
            }

            _renderer.SetSlotRocks(slot, _primaryRocksScratch, _variantRocksScratch);
        }

        private static int ComputeCampaignStamp(byte lod, int contentRev, int expRev, int structFlag, bool pollutionView, bool whiteTideRevealed)
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + lod;
                h = h * 31 + contentRev;
                h = h * 31 + expRev;
                h = h * 31 + structFlag;
                h = h * 31 + (pollutionView ? 1 : 0);
                h = h * 31 + (whiteTideRevealed ? 1 : 0);
                return h;
            }
        }

        private void MergeCampaignChunkData(
            TerrainV6GridSource.ChunkData baseData,
            HomeGridMap.Chunk logicChunk,
            HomeGridMap map,
            int chunkX,
            int chunkY,
            bool pollutionView)
        {
            const int CS = TerrainV6Const.ChunkSize;
            Array.Copy(baseData.Semantic, _mergedSemantic, TerrainV6Const.ChunkCells);
            Array.Copy(baseData.ControlPixels34, _mergedControl34, TerrainV6Const.ControlCells);
            Array.Copy(baseData.BlendPixels34, _mergedBlend34, TerrainV6Const.ControlCells);

            if (logicChunk == null)
            {
                Array.Copy(baseData.Terrain, _mergedTerrain, TerrainV6Const.ChunkCells);
                return;
            }

            bool isNativeGenV6 = map.TerrainSource is TerrainV6GridSource;
            for (int ly = 0; ly < CS; ly++)
            {
                int row = ly * CS;
                int ctrlRow = (ly + 1) * TerrainV6Const.ControlSize + 1;
                for (int lx = 0; lx < CS; lx++)
                {
                    int idx = row + lx;
                    byte realCode = logicChunk.Terrain[idx];
                    if (realCode > TerrainCodeV6.MaxCode) realCode = TerrainCodeV6.Buildable;
                    _mergedTerrain[idx] = realCode;

                    ChunkSemanticCell sem = _mergedSemantic[idx];
                    if (!isNativeGenV6 || realCode != baseData.Terrain[idx])
                    {
                        sem = NormalizeSemanticTier(ref realCode, sem);
                        _mergedSemantic[idx] = sem;
                    }

                    bool hasStructure = logicChunk.Occupancy[idx] != 0 || logicChunk.Belt[idx] != 0 || logicChunk.Pipe[idx] != 0;
                    byte tactical4 = (byte)((sem.TacticalFlags & 0x07) | (hasStructure ? 8 : 0));

                    byte haz = logicChunk.Pollution[idx];
                    if (haz > 3) haz = 3;
                    if (pollutionView && haz > 0) haz = (byte)Mathf.Min(3, haz + 1);

                    // FG07 净化区新绿：接入真实 PurificationService 判定（bits 2..3），外缘 1 格柔和过渡
                    byte purified2 = 0;
                    if (state_purify_check(lx, ly, chunkX, chunkY, _activePurifyState))
                    {
                        purified2 = haz == 0 ? (byte)3 : (byte)2;
                    }

                    // 探索迷雾叠加软遮罩：已探索=255，贴边=175，未探索=96（保清晰地形轮廓，避免脏黑块）
                    byte fogByte = 96;
                    if (logicChunk.Explored[idx] != 0)
                    {
                        fogByte = 255;
                    }
                    else if ((lx > 0 && logicChunk.Explored[idx - 1] != 0) ||
                             (lx + 1 < CS && logicChunk.Explored[idx + 1] != 0) ||
                             (ly > 0 && logicChunk.Explored[idx - CS] != 0) ||
                             (ly + 1 < CS && logicChunk.Explored[idx + CS] != 0))
                    {
                        fogByte = 175;
                    }

                    int ctrlIdx = ctrlRow + lx;
                    byte edgeHi = (byte)(_mergedControl34[ctrlIdx].g & 0xF0);
                    byte rByte = (byte)((realCode & 31) | ((hasStructure ? 1 : 0) << 5));
                    byte gByte = (byte)((sem.BiomeId & 15) | edgeHi);
                    byte bByte = (byte)((haz & 3) | ((purified2 & 3) << 2) | ((tactical4 & 15) << 4));
                    _mergedControl34[ctrlIdx] = new Color32(rByte, gByte, bByte, fogByte);

                    byte baseCode = baseData.Terrain[idx];
                    if (realCode != baseCode)
                    {
                        Color32 bPx = _mergedBlend34[ctrlIdx];
                        if (realCode == TerrainCodeV6.Road) bPx.r = 255;
                        else if (baseCode == TerrainCodeV6.Road) bPx.r = 0;

                        bool realSoft = realCode == TerrainCodeV6.Oil || realCode == TerrainCodeV6.OreMetal ||
                                        realCode == TerrainCodeV6.OreRare || realCode == TerrainCodeV6.Ruin;
                        bool baseSoft = baseCode == TerrainCodeV6.Oil || baseCode == TerrainCodeV6.OreMetal ||
                                        baseCode == TerrainCodeV6.OreRare || baseCode == TerrainCodeV6.Ruin;
                        if (realSoft && !baseSoft) bPx.a = 230;
                        else if (!realSoft && baseSoft) bPx.a = 0;
                        _mergedBlend34[ctrlIdx] = bPx;
                    }
                }
            }

            // 同步 34x34 控制图外圈 1 格 Halo 边框，保持切块跨界处 Height-Blend 零接缝
            for (int x = 0; x < CS; x++)
            {
                _mergedControl34[x + 1] = _mergedControl34[TerrainV6Const.ControlSize + x + 1];
                _mergedControl34[(TerrainV6Const.ControlSize - 1) * TerrainV6Const.ControlSize + x + 1] =
                    _mergedControl34[CS * TerrainV6Const.ControlSize + x + 1];
            }
            for (int y = 0; y < TerrainV6Const.ControlSize; y++)
            {
                int r0 = y * TerrainV6Const.ControlSize;
                _mergedControl34[r0] = _mergedControl34[r0 + 1];
                _mergedControl34[r0 + TerrainV6Const.ControlSize - 1] = _mergedControl34[r0 + CS];
            }
        }

        private static bool IsCliffOrObstacleCode(byte code) =>
            code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall;

        private static ChunkSemanticCell NormalizeSemanticTier(ref byte realCode, ChunkSemanticCell sem)
        {
            byte reliefLow5 = (byte)(sem.HeightTierAndRelief & 0x1F);
            int tier = TerrainV6Height.TierBase0;
            if (realCode == TerrainCodeV6.Cliff) tier = TerrainV6Height.TierHighCliff;
            else if (realCode == TerrainCodeV6.DeepWater) tier = TerrainV6Height.TierDeepWater;
            else if (realCode == TerrainCodeV6.Water) tier = TerrainV6Height.TierShallowWater;
            else if (realCode == TerrainCodeV6.AcidMarsh) tier = TerrainV6Height.TierBase0;
            else if (realCode == TerrainCodeV6.Ramp) realCode = TerrainCodeV6.Buildable;
            sem.HeightTierAndRelief = TerrainV6Height.EncodeHeightByte(tier, reliefLow5);
            return sem;
        }

        private void FillHalo36And34(int chunkX, int chunkY, byte[] centerTerrain, ChunkSemanticCell[] centerSemantic, HomeGridMap map)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo34 = TerrainV6Const.ControlSize;
            const int Halo36 = TerrainV6Const.MeshHaloSize;
            const int Margin36 = TerrainV6Const.MeshHaloMargin;

            // 循环外一次性解析并缓存 3x3 邻居引用，彻底消除 272 次重复字典查询
            TerrainV6GridSource src = _context.Source;
            bool isNativeGenV6 = map != null && map.TerrainSource is TerrainV6GridSource;
            for (int ny = -1; ny <= 1; ny++)
            {
                int ncy = chunkY + ny;
                int rowSlot = (ny + 1) * 3;
                for (int nx = -1; nx <= 1; nx++)
                {
                    int slot = rowSlot + (nx + 1);
                    if (nx == 0 && ny == 0)
                    {
                        _haloExists3x3[slot] = true;
                        _haloBase3x3[slot] = null;
                        _haloLogic3x3[slot] = null;
                        continue;
                    }
                    int ncx = chunkX + nx;
                    bool exists = src.ChunkExists(ncx, ncy, CS);
                    _haloExists3x3[slot] = exists;
                    if (exists)
                    {
                        _haloBase3x3[slot] = src.GetOrGenerateChunk(ncx, ncy);
                        _haloLogic3x3[slot] = map != null ? map.TryGetLoaded(ncx, ncy) : null;
                    }
                    else
                    {
                        _haloBase3x3[slot] = null;
                        _haloLogic3x3[slot] = null;
                    }
                }
            }

            // 中心 32x32 区域按行整块拷贝（避免 1024 次逐格分支）
            for (int gy = 0; gy < CS; gy++)
            {
                int srcOff = gy * CS;
                int dst36Off = (gy + Margin36) * Halo36 + Margin36;
                int dst34Off = (gy + 1) * Halo34 + 1;
                Array.Copy(centerTerrain, srcOff, _mergedTerrain36, dst36Off, CS);
                Array.Copy(centerSemantic, srcOff, _mergedSemantic36, dst36Off, CS);
                Array.Copy(centerTerrain, srcOff, _mergedTerrain34, dst34Off, CS);
                Array.Copy(centerSemantic, srcOff, _mergedSemantic34, dst34Off, CS);
            }

            // 仅对 272 个外圈 Halo 格从已缓存的 3x3 数组 O(1) 采样
            for (int hy = 0; hy < Halo36; hy++)
            {
                int gy = hy - Margin36;
                int dstRow36 = hy * Halo36;
                bool inY34 = gy >= -1 && gy <= CS;
                int dstRow34 = inY34 ? (gy + 1) * Halo34 : -1;
                bool yIsBorder = gy < 0 || gy >= CS;

                int nyOff = gy < 0 ? 0 : (gy >= CS ? 2 : 1);
                int nly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                int rowSlot = nyOff * 3;

                for (int hx = 0; hx < Halo36; hx++)
                {
                    int gx = hx - Margin36;
                    if (!yIsBorder && gx >= 0 && gx < CS)
                    {
                        hx = CS + Margin36 - 1; // 跳过已整行拷贝的中心 32 格
                        continue;
                    }

                    SampleHaloCellCached(gx, gy, rowSlot, nly, isNativeGenV6, centerTerrain, centerSemantic, out byte code, out ChunkSemanticCell sem);
                    _mergedTerrain36[dstRow36 + hx] = code;
                    _mergedSemantic36[dstRow36 + hx] = sem;
                    if (inY34 && gx >= -1 && gx <= CS)
                    {
                        int i34 = dstRow34 + (gx + 1);
                        _mergedTerrain34[i34] = code;
                        _mergedSemantic34[i34] = sem;
                    }
                }
            }

            Array.Clear(_haloBase3x3, 0, 9);
            Array.Clear(_haloLogic3x3, 0, 9);
        }

        private void SampleHaloCellCached(
            int localX,
            int localY,
            int rowSlot,
            int nly,
            bool isNativeGenV6,
            byte[] centerTerrain,
            ChunkSemanticCell[] centerSemantic,
            out byte code,
            out ChunkSemanticCell sem)
        {
            const int CS = TerrainV6Const.ChunkSize;
            int nxOff = localX < 0 ? 0 : (localX >= CS ? 2 : 1);
            int slot = rowSlot + nxOff;

            if (!_haloExists3x3[slot])
            {
                int cx = Mathf.Clamp(localX, 0, CS - 1);
                int cy = Mathf.Clamp(localY, 0, CS - 1);
                int cIdx = cy * CS + cx;
                code = centerTerrain[cIdx];
                sem = centerSemantic[cIdx];
                return;
            }

            int nlx = localX < 0 ? CS + localX : (localX >= CS ? localX - CS : localX);
            int nIdx = nly * CS + nlx;
            TerrainV6GridSource.ChunkData nBase = _haloBase3x3[slot];
            code = nBase.Terrain[nIdx];
            sem = nBase.Semantic[nIdx];

            HomeGridMap.Chunk logicN = _haloLogic3x3[slot];
            if (logicN != null)
            {
                byte realCode = logicN.Terrain[nIdx];
                if (realCode > TerrainCodeV6.MaxCode) realCode = TerrainCodeV6.Buildable;
                if (!isNativeGenV6 || realCode != code)
                {
                    sem = NormalizeSemanticTier(ref realCode, sem);
                }
                code = realCode;
            }
        }

        private CampaignState _activePurifyState;

        private static bool state_purify_check(int lx, int ly, int chunkX, int chunkY, CampaignState state)
        {
            if (state == null) return false;
            return PurificationService.InPurifiedZone(state, new GridCell(chunkX * TerrainV6Const.ChunkSize + lx, chunkY * TerrainV6Const.ChunkSize + ly));
        }

        private bool HasAnyFormalIndirectAssets()
        {
            return _context.VisualTheme is TerrainVisualThemeResolver resolver && resolver.Pack != null &&
                   (resolver.Pack.CliffTrimMaterial != null || resolver.Pack.RuinStampMaterial != null ||
                    resolver.Pack.PropIndirectMaterial != null || resolver.Pack.DecalAtlasMaterial != null ||
                    resolver.Pack.FoliageAlphaMaterial != null || resolver.Pack.GrassSeaMaterial != null ||
                    resolver.Pack.LinearPropMaterial != null || resolver.Pack.StoneArchBridgeMesh != null ||
                    resolver.Pack.UrbanViaductSpanMesh != null || resolver.Pack.EarthRiverBankMesh != null ||
                    resolver.Pack.RiverBoulderMesh != null);
        }

        private void RebuildChunkDetailCache(long chunkKey, int cx, int cy, TerrainV6LodLevel lod, int controlSlice, byte[] haz32)
        {
            if (!_chunkDetails.TryGetValue(chunkKey, out ChunkDetailCache cache))
            {
                cache = _chunkDetailPool.Count > 0 ? _chunkDetailPool.Pop() : new ChunkDetailCache();
                _chunkDetails[chunkKey] = cache;
            }

            // 记录该块更新前非空桶位，避免 0 -> 0 的无关桶被误标脏并重传 GraphicsBuffer
            ulong prevNonEmptyMask = 0UL;
            for (int s = 0; s < ChunkDetailSlotCount; s++)
            {
                if (cache.Counts[s] > 0) prevNonEmptyMask |= (1UL << CacheSlotToBucket(s));
            }

            cache.ClearCounts();
            cache.ControlSlice = controlSlice;

            if (lod == TerrainV6LodLevel.Lod2_Coarse8)
            {
                _dirtyBucketMask |= prevNonEmptyMask;
                return;
            }

            _detailEmitter.GenerateForChunk(
                _context.Source.Plan,
                _context.Source.Plan.PlanetSeed,
                cx,
                cy,
                lod,
                controlSlice,
                _mergedTerrain36,
                haz32,
                _mergedSemantic36,
                _renderer.OriginOffset,
                out _,
                out _,
                out _);

            ulong newNonEmptyMask = 0UL;
            for (int arch = 0; arch < TerrainTrimArchetypeV6.Count; arch++)
            {
                int b = BucketTrimStart + arch;
                int cnt = _detailEmitter.CopyTrimBytes(cache.Buckets[b], 0, arch);
                cache.Counts[b] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }
            {
                int cnt = _detailEmitter.CopyDecalBytes(cache.Buckets[BucketDecalIndex], 0, -1);
                cache.Counts[BucketDecalIndex] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << BucketDecalIndex);
            }
            for (int arch = 0; arch < TerrainScatterArchetypeV6.Count; arch++)
            {
                int b = BucketScatterStart + arch;
                int cnt = _detailEmitter.CopyScatterBytes(cache.Buckets[b], 0, arch);
                cache.Counts[b] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }
            for (int arch = 0; arch < TerrainGrassArchetypeV6.Count; arch++)
            {
                int b = BucketGrassStart + arch;
                int slot = BucketToCacheSlot(b);
                int cnt = _detailEmitter.CopyGrassBytes(cache.Buckets[slot], 0, arch);
                cache.Counts[slot] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }
            for (int arch = 0; arch < TerrainLinearArchetypeV6.Count; arch++)
            {
                int b = BucketLinearStart + arch;
                int slot = BucketToCacheSlot(b);
                int cnt = _detailEmitter.CopyLinearBytes(cache.Buckets[slot], 0, arch);
                cache.Counts[slot] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }
            // 桶 27: 陡峭黄土河岸断坎
            {
                int b = BucketHeroStart + 1;
                int slot = BucketToCacheSlot(b);
                int cnt = _detailEmitter.CopyBankBytes(cache.Buckets[slot], 0);
                cache.Counts[slot] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }
            // 桶 33: 灰白花岗岩河滩圆石
            {
                int b = BucketHeroStart + 7;
                int slot = BucketToCacheSlot(b);
                int cnt = _detailEmitter.CopyRiverBoulderBytes(cache.Buckets[slot], 0);
                cache.Counts[slot] = cnt;
                if (cnt > 0) newNonEmptyMask |= (1UL << b);
            }

            _dirtyBucketMask |= (prevNonEmptyMask | newNonEmptyMask);
        }

        private void RebuildAndUploadDirtyBuckets(Vector3 focusWorldPos, int focusCx, int focusCy, int radius)
        {
            if (!(_context.VisualTheme is TerrainVisualThemeResolver resolver))
            {
                if (_dirtyBucketMask != 0UL)
                {
                    _renderer.ClearAllBuckets();
                    Array.Clear(_bucketLastCounts, 0, _bucketLastCounts.Length);
                    LastTrimInstanceCount = 0;
                    LastDecalInstanceCount = 0;
                    LastScatterInstanceCount = 0;
                    LastRuinInstanceCount = 0;
                    LastGrassInstanceCount = 0;
                    LastLinearInstanceCount = 0;
                    LastHeroInstanceCount = 0;
                    _dirtyBucketMask = 0UL;
                }
                return;
            }

            Vector3 viewFocus = focusWorldPos + _renderer.ViewOriginOffset;
            Bounds drawBounds = new Bounds(viewFocus, new Vector3((radius * 2 + 4) * 32f, 96f, (radius * 2 + 4) * 32f));
            ulong mask = _dirtyBucketMask;
            if (mask == 0UL)
            {
                _renderer.UpdateAllActiveBucketBounds(drawBounds);
                return;
            }

            // 1. 桶 0..6: 7 种砂岩断崖自然巨岩（仅重传脏桶，保留阴影）
            for (int arch = 0; arch < TerrainTrimArchetypeV6.Count; arch++)
            {
                int bucketIdx = BucketTrimStart + arch;
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!resolver.TryResolveCliffTrimArchetype(arch, out Mesh mesh, out Material mat) || mesh == null || mat == null)
                {
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }
                int written = PackChunkBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, mesh, mat, drawBounds, ShadowCastingMode.On, true);
                else
                    _renderer.ClearBucket(bucketIdx);
            }

            // 2. 桶 7: 单张 2K 4x2 贴地印花 Atlas
            if ((mask & (1UL << BucketDecalIndex)) != 0UL)
            {
                if (resolver.TryResolveDecalAtlas(out Mesh decalQuad, out Material decalMat) && decalQuad != null && decalMat != null)
                {
                    int written = PackChunkBucket(BucketDecalIndex);
                    _bucketLastCounts[BucketDecalIndex] = written;
                    if (written > 0)
                        _renderer.UploadBucketInstances(BucketDecalIndex, _bucketUploadScratch, written, decalQuad, decalMat, drawBounds, ShadowCastingMode.Off, true);
                    else
                        _renderer.ClearBucket(BucketDecalIndex);
                }
                else
                {
                    _renderer.ClearBucket(BucketDecalIndex);
                    _bucketLastCounts[BucketDecalIndex] = 0;
                }
            }

            // 3. 桶 8..15: 8 种生态与崖脚散点
            for (int arch = 0; arch < TerrainScatterArchetypeV6.Count; arch++)
            {
                int bucketIdx = BucketScatterStart + arch;
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!resolver.TryResolveScatterArchetype(arch, out Mesh mesh, out Material mat) || mesh == null || mat == null)
                {
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }
                if (arch >= 4 && mat.shader != null && !string.Equals(mat.shader.name, "BinGames/Terrain/PlanetFoliageV6", StringComparison.Ordinal))
                {
                    mat = GetOrCreateFoliageFallbackMaterial(mat);
                }
                int written = PackChunkBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                {
                    ShadowCastingMode scatterShadow = (arch == TerrainScatterArchetypeV6.JungleTree || arch == TerrainScatterArchetypeV6.JungleShrub)
                        ? ShadowCastingMode.On
                        : ShadowCastingMode.Off;
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, mesh, mat, drawBounds, scatterShadow, true);
                }
                else
                {
                    _renderer.ClearBucket(bucketIdx);
                }
            }

            // 3b. 桶 20..21: 草海与河岸芦苇（关投影、收阴影）
            for (int arch = 0; arch < TerrainGrassArchetypeV6.Count; arch++)
            {
                int bucketIdx = BucketGrassStart + arch;
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!resolver.TryResolveGrassArchetype(arch, out Mesh mesh, out Material mat) || mesh == null || mat == null)
                {
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }
                int written = PackChunkBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, mesh, mat, drawBounds, ShadowCastingMode.Off, true);
                else
                    _renderer.ClearBucket(bucketIdx);
            }

            // 3c. 桶 22..25: 《突袭4》线性战地套件与半埋残骸（开投影、收阴影）
            for (int arch = 0; arch < TerrainLinearArchetypeV6.Count; arch++)
            {
                int bucketIdx = BucketLinearStart + arch;
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!resolver.TryResolveLinearArchetype(arch, out Mesh mesh, out Material mat) || mesh == null || mat == null)
                {
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }
                int written = PackChunkBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, mesh, mat, drawBounds, ShadowCastingMode.On, true);
                else
                    _renderer.ClearBucket(bucketIdx);
            }

            // 3d. 桶 27 & 33: 逐块流式陡峭黄土河岸断坎 & 灰白花岗岩圆石
            for (int hi = 1; hi <= 7; hi += 6)
            {
                int bucketIdx = BucketHeroStart + hi;
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!resolver.TryResolveHeroArchetype(hi, out Mesh hMesh, out Material hMat) || hMesh == null || hMat == null)
                {
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }
                int written = PackChunkBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, hMesh, hMat, drawBounds, ShadowCastingMode.On, true);
                else
                    _renderer.ClearBucket(bucketIdx);
            }

            // 4. 桶 16..19 & 26/28/29/30/31/32: 废墟大楼 + 石拱断桥 + 高架铁路 + 龙门吊 + 跨街管 + 伴生垂藤罩 + 精确桥墩碰撞圆
            if ((mask & WindowRefreshBucketsMask) != 0UL)
            {
                _activePropCircles.Clear();
                int minWx = (focusCx - radius) * TerrainV6Const.ChunkSize;
                int maxWx = (focusCx + radius + 1) * TerrainV6Const.ChunkSize;
                int minWy = (focusCy - radius) * TerrainV6Const.ChunkSize;
                int maxWy = (focusCy + radius + 1) * TerrainV6Const.ChunkSize;
                var landmarks = _context.Source.Plan.Landmarks;
                if (landmarks.IsCreated)
                {
                    for (int variant = 0; variant < 4; variant++)
                    {
                        int bucketIdx = BucketRuinStart + variant;
                        if (!resolver.TryResolveRuinStampArchetype(variant, out Mesh ruinMesh, out Material ruinMat, out Vector3[] localCircles) || ruinMesh == null || ruinMat == null)
                        {
                            _renderer.ClearBucket(bucketIdx);
                            _bucketLastCounts[bucketIdx] = 0;
                            continue;
                        }
                        int written = 0;
                        for (int i = 0; i < landmarks.Length; i++)
                        {
                            PlannedLandmarkSlot lm = landmarks[i];
                            if (lm.Category != LandmarkCategoryV6.RuinBlockLarge &&
                                lm.Category != LandmarkCategoryV6.RuinBlockMedium &&
                                lm.Category != LandmarkCategoryV6.RuinBlockSmall)
                            {
                                continue;
                            }
                            if ((lm.ArchetypeVariant & 3) != variant) continue;
                            if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;

                            if (TerrainV6DetailBatchEmitter.WriteLandmarkInstance(in lm, _renderer.OriginOffset, 0, 0, _bucketUploadScratch, written))
                            {
                                written++;
                                AppendRotatedLandmarkCircles(lm, localCircles);
                            }
                        }
                        _bucketLastCounts[bucketIdx] = written;
                        if (written > 0)
                            _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, ruinMesh, ruinMat, drawBounds, ShadowCastingMode.On, true);
                        else
                            _renderer.ClearBucket(bucketIdx);
                    }

                    // 4b. 英雄级静态跨跨结构（26 石拱桥 / 28 高架桥 / 29 龙门吊 / 30 跨街管）
                    UploadWindowHeroCategory(resolver, minWx, maxWx, minWy, maxWy, LandmarkCategoryV6.StoneArchBridge, 0, drawBounds);
                    UploadWindowHeroCategory(resolver, minWx, maxWx, minWy, maxWy, LandmarkCategoryV6.UrbanViaduct, 2, drawBounds);
                    UploadWindowHeroCategory(resolver, minWx, maxWx, minWy, maxWy, LandmarkCategoryV6.UrbanGantryCrane, 3, drawBounds);
                    UploadWindowHeroCategory(resolver, minWx, maxWx, minWy, maxWy, LandmarkCategoryV6.UrbanPipeBridge, 4, drawBounds);

                    // 4c. 伴生 2K 镂空垂藤罩（31 OvergrowthA / 32 OvergrowthB，与大楼/高架/石桥/跨街管严格同位同朝向）
                    UploadOvergrowthBucket(resolver, minWx, maxWx, minWy, maxWy, 5, isGroupA: true, drawBounds);
                    UploadOvergrowthBucket(resolver, minWx, maxWx, minWy, maxWy, 6, isGroupA: false, drawBounds);
                }
                else
                {
                    for (int variant = 0; variant < 4; variant++)
                    {
                        int bucketIdx = BucketRuinStart + variant;
                        _renderer.ClearBucket(bucketIdx);
                        _bucketLastCounts[bucketIdx] = 0;
                    }
                    foreach (int hi in new[] { 0, 2, 3, 4, 5, 6 })
                    {
                        int b = BucketHeroStart + hi;
                        _renderer.ClearBucket(b);
                        _bucketLastCounts[b] = 0;
                    }
                }
                ObstacleCircleRevision++;
            }

            _renderer.UpdateAllActiveBucketBounds(drawBounds);

            int totalTrims = 0, totalScatter = 0, totalRuins = 0, totalGrass = 0, totalLinear = 0, totalHero = 0;
            for (int arch = 0; arch < TerrainTrimArchetypeV6.Count; arch++) totalTrims += _bucketLastCounts[BucketTrimStart + arch];
            for (int arch = 0; arch < TerrainScatterArchetypeV6.Count; arch++) totalScatter += _bucketLastCounts[BucketScatterStart + arch];
            for (int variant = 0; variant < 4; variant++) totalRuins += _bucketLastCounts[BucketRuinStart + variant];
            for (int arch = 0; arch < TerrainGrassArchetypeV6.Count; arch++) totalGrass += _bucketLastCounts[BucketGrassStart + arch];
            for (int arch = 0; arch < TerrainLinearArchetypeV6.Count; arch++) totalLinear += _bucketLastCounts[BucketLinearStart + arch];
            for (int hi = 0; hi < TerrainHeroArchetypeV6.Count; hi++) totalHero += _bucketLastCounts[BucketHeroStart + hi];

            LastTrimInstanceCount = totalTrims;
            LastDecalInstanceCount = _bucketLastCounts[BucketDecalIndex];
            LastScatterInstanceCount = totalScatter;
            LastRuinInstanceCount = totalRuins;
            LastGrassInstanceCount = totalGrass;
            LastLinearInstanceCount = totalLinear;
            LastHeroInstanceCount = totalHero;
            _dirtyBucketMask = 0UL;
        }

        private void UploadWindowHeroCategory(
            TerrainVisualThemeResolver resolver,
            int minWx, int maxWx, int minWy, int maxWy,
            byte category,
            int heroIndex,
            Bounds drawBounds)
        {
            int bucketIdx = BucketHeroStart + heroIndex;
            if (!resolver.TryResolveHeroArchetype(heroIndex, out Mesh hMesh, out Material hMat) || hMesh == null || hMat == null)
            {
                _renderer.ClearBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = 0;
                return;
            }
            var landmarks = _context.Source.Plan.Landmarks;
            int written = 0;
            for (int i = 0; i < landmarks.Length; i++)
            {
                PlannedLandmarkSlot lm = landmarks[i];
                if (lm.Category != category) continue;
                if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;
                if (TerrainV6DetailBatchEmitter.WriteLandmarkInstance(in lm, _renderer.OriginOffset, 0, 0, _bucketUploadScratch, written))
                {
                    written++;
                    AppendHeroPierColliders(in lm);
                }
            }
            _bucketLastCounts[bucketIdx] = written;
            if (written > 0)
                _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, hMesh, hMat, drawBounds, ShadowCastingMode.On, true);
            else
                _renderer.ClearBucket(bucketIdx);
        }

        private void UploadOvergrowthBucket(
            TerrainVisualThemeResolver resolver,
            int minWx, int maxWx, int minWy, int maxWy,
            int heroIndex,
            bool isGroupA,
            Bounds drawBounds)
        {
            int bucketIdx = BucketHeroStart + heroIndex;
            if (!resolver.TryResolveHeroArchetype(heroIndex, out Mesh oMesh, out Material oMat) || oMesh == null || oMat == null)
            {
                _renderer.ClearBucket(bucketIdx);
                _bucketLastCounts[bucketIdx] = 0;
                return;
            }
            var landmarks = _context.Source.Plan.Landmarks;
            int written = 0;
            for (int i = 0; i < landmarks.Length; i++)
            {
                PlannedLandmarkSlot lm = landmarks[i];
                if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;

                bool match = false;
                if (isGroupA)
                {
                    // overgrowth_a 按 L 型大楼尺寸（9.8m）定制，仅挂匹配的大/中废墟楼（严禁误挂 16m 高架桥防浮空藤片）
                    if ((lm.Category == LandmarkCategoryV6.RuinBlockLarge ||
                         lm.Category == LandmarkCategoryV6.RuinBlockMedium ||
                         lm.Category == LandmarkCategoryV6.RuinBlockSmall) &&
                        (lm.ArchetypeVariant & 3) <= 1 &&
                        (lm.ParentTownId == 1 || lm.BiomeOverlayId == BiomeIdV6.OvergrownJungle || lm.BiomeOverlayId == BiomeIdV6.TemperateValley))
                    {
                        match = true;
                    }
                }
                else
                {
                    // overgrowth_b 按双拱石断桥护栏尺寸（12.9×6.3m）定制，仅挂石拱断桥（严禁误挂跨街管桥或废墟楼）
                    if (lm.Category == LandmarkCategoryV6.StoneArchBridge)
                    {
                        match = true;
                    }
                }

                if (match && TerrainV6DetailBatchEmitter.WriteLandmarkInstance(in lm, _renderer.OriginOffset, 0, 0, _bucketUploadScratch, written))
                {
                    written++;
                }
            }
            _bucketLastCounts[bucketIdx] = written;
            if (written > 0)
                _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, oMesh, oMat, drawBounds, ShadowCastingMode.On, true);
            else
                _renderer.ClearBucket(bucketIdx);
        }

        private void AppendHeroPierColliders(in PlannedLandmarkSlot lm)
        {
            if (_activePropCircles.Count >= 480) return;
            float yawDeg = Mathf.Abs(lm.YawDegrees) > 1e-4f ? lm.YawDegrees : (lm.Rotation90 & 3) * 90f;
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            float ox = lm.OriginX + 0.5f;
            float oz = lm.OriginY + 0.5f;

            void AddLocal(float lx, float lz, float r)
            {
                if (_activePropCircles.Count >= 480) return;
                float rx = lx * cos + lz * sin;
                float rz = -lx * sin + lz * cos;
                _activePropCircles.Add(new TerrainPropColliderCircle(ox + rx, oz + rz, r));
            }

            if (lm.Category == LandmarkCategoryV6.StoneArchBridge)
            {
                AddLocal(-9.2f, 0f, 2.2f);
                AddLocal(9.2f, 0f, 2.2f);
            }
            else if (lm.Category == LandmarkCategoryV6.UrbanViaduct)
            {
                AddLocal(-6.2f, -2.5f, 1.05f);
                AddLocal(-6.2f, 2.5f, 1.05f);
                AddLocal(6.2f, -2.5f, 1.05f);
                AddLocal(6.2f, 2.5f, 1.05f);
            }
            else if (lm.Category == LandmarkCategoryV6.UrbanPipeBridge)
            {
                AddLocal(-6.8f, 0f, 0.9f);
                AddLocal(6.8f, 0f, 0.9f);
            }
        }

        private void AppendRotatedLandmarkCircles(in PlannedLandmarkSlot lm, Vector3[] localCircles)
        {
            if (localCircles == null || localCircles.Length == 0 || _activePropCircles.Count >= 480) return;
            // 与 TerrainV6DetailBatchEmitter.WriteLandmarkInstance 的 quaternion.RotateY(YawDegrees) 严格同步任意角度旋转
            float yawDeg = Mathf.Abs(lm.YawDegrees) > 1e-4f ? lm.YawDegrees : (lm.Rotation90 & 3) * 90f;
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            for (int c = 0; c < localCircles.Length && _activePropCircles.Count < 480; c++)
            {
                Vector3 lc = localCircles[c];
                float dx = lc.x;
                float dz = lc.y;
                float rx = dx * cos + dz * sin;
                float rz = -dx * sin + dz * cos;
                _activePropCircles.Add(new TerrainPropColliderCircle(lm.OriginX + 0.5f + rx, lm.OriginY + 0.5f + rz, lc.z));
            }
        }

        private int PackChunkBucket(int bucketIdx)
        {
            int slot = BucketToCacheSlot(bucketIdx);
            if (slot < 0) return 0;
            int maxInst = TerrainV6ChunkRenderer.MaxIndirectInstances;
            int written = 0;
            foreach (var kv in _chunkDetails)
            {
                ChunkDetailCache c = kv.Value;
                int cnt = c.Counts[slot];
                if (cnt <= 0) continue;
                int copyCnt = Mathf.Min(cnt, maxInst - written);
                if (copyCnt <= 0) break;
                Buffer.BlockCopy(c.Buckets[slot], 0, _bucketUploadScratch, written * 32, copyCnt * 32);
                written += copyCnt;
            }
            return written;
        }

        private void ReleaseChunkDetailCache(long chunkKey)
        {
            if (_chunkDetails.TryGetValue(chunkKey, out ChunkDetailCache c))
            {
                for (int s = 0; s < ChunkDetailSlotCount; s++)
                {
                    if (c.Counts[s] > 0) _dirtyBucketMask |= (1UL << CacheSlotToBucket(s));
                }
                _chunkDetails.Remove(chunkKey);
                c.ClearCounts();
                _chunkDetailPool.Push(c);
            }
        }

        private void ReleaseAllDetailCaches()
        {
            foreach (var kv in _chunkDetails)
            {
                kv.Value.ClearCounts();
                _chunkDetailPool.Push(kv.Value);
            }
            _chunkDetails.Clear();
            _activePropCircles.Clear();
            _dirtyBucketMask = AllBucketsMask;
            _hasLastRuinWindow = false;
        }

        public void CopyMergedTerrainCircles(List<float3> dst)
        {
            dst.Clear();
            TerrainV6ObstacleBridge.MergeTerrainObstacles(null, _activePropCircles, dst);
        }

        public void SetVisualMode(TerrainVisualMode mode)
        {
            if (_context.VisualTheme is TerrainVisualThemeResolver resolver)
            {
                resolver.SetMode(mode);
            }
            _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
            _dirtyBucketMask = AllBucketsMask;
            _hasLastRuinWindow = false;
        }

        private Material GetOrCreateFoliageFallbackMaterial(Material propMat)
        {
            if (_runtimeFoliageFallbackMat != null && ReferenceEquals(_runtimeFoliageSourceMat, propMat))
            {
                return _runtimeFoliageFallbackMat;
            }
            Shader foliageShader = Shader.Find("BinGames/Terrain/PlanetFoliageV6");
            if (foliageShader == null) return propMat;

            if (_runtimeFoliageFallbackMat != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_runtimeFoliageFallbackMat);
                else UnityEngine.Object.DestroyImmediate(_runtimeFoliageFallbackMat);
            }
            _runtimeFoliageSourceMat = propMat;
            _runtimeFoliageFallbackMat = new Material(foliageShader)
            {
                name = "TerrainV6_FoliageFallbackMat",
                enableInstancing = true,
                hideFlags = HideFlags.DontSave,
            };
            if (propMat.HasProperty("_BaseMap")) _runtimeFoliageFallbackMat.SetTexture("_BaseMap", propMat.GetTexture("_BaseMap"));
            if (propMat.HasProperty("_BumpMap")) _runtimeFoliageFallbackMat.SetTexture("_BumpMap", propMat.GetTexture("_BumpMap"));
            if (propMat.HasProperty("_MetallicGlossMap"))
            {
                Texture mg = propMat.GetTexture("_MetallicGlossMap");
                _runtimeFoliageFallbackMat.SetTexture("_MetallicGlossMap", mg);
                _runtimeFoliageFallbackMat.SetFloat("_UseMetallicGlossMap", mg != null ? 1.0f : 0.0f);
            }
            _runtimeFoliageFallbackMat.EnableKeyword("_TERRAIN_INDIRECT_BUFFER");
            return _runtimeFoliageFallbackMat;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _disposedCount++;
            if (ReferenceEquals(WorldTerrainOverlay.GenV6HeightSampler, _conformingGridHeightDelegate))
            {
                WorldTerrainOverlay.GenV6HeightSampler = null;
            }
            Shader.SetGlobalVector(PropOcclusionFocusWS, Vector4.zero);
            _loadedLods.Clear();
            _loadedStamps.Clear();
            ReleaseAllDetailCaches();
            _detailEmitter.Dispose();
            _propAccumulator.Dispose();
            _farRingRenderer?.Dispose();
            _atmosphere.Dispose();
            if (_runtimeFoliageFallbackMat != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_runtimeFoliageFallbackMat);
                else UnityEngine.Object.DestroyImmediate(_runtimeFoliageFallbackMat);
                _runtimeFoliageFallbackMat = null;
                _runtimeFoliageSourceMat = null;
            }
            _renderer.Dispose();
        }
    }
}
