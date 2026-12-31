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
        private readonly Transform _parentTransform;
        private readonly TerrainV6ChunkRenderer _renderer;
        private readonly TerrainV6AtmosphereDriver _atmosphere = new TerrainV6AtmosphereDriver();
        private readonly FarRing _farRingState = new FarRing();
        private readonly TerrainV6FarRingRenderer _farRingRenderer;
        private readonly TerrainV6FarHorizonBatch _farHorizonBatch;
        private TerrainV6AquaticStreamer _aquaticStreamer;
        private GameObject _ambientWindFxGo;
        private TerrainV6AmbientWindFx _ambientWindFx;
        private readonly TerrainV6ChunkBuildRing _buildRing = new TerrainV6ChunkBuildRing(MaxCampaignIntegratePerFrame);
        private readonly Dictionary<long, int> _inflightBuildSlots = new Dictionary<long, int>(MaxCampaignIntegratePerFrame * 2);
        private readonly Func<float, float, float> _conformingGridHeightDelegate;
        private int _lastFarRingRadius = -1;
        private bool _farRingStrategicHidden;
        private static readonly int[] WindowHeroIndices = { 0, 2, 3, 4, 5, 6 };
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
        private readonly byte[] _zeroUploadScratch = new byte[640 * 32];
        private readonly BucketArena[] _arenas = new BucketArena[ChunkDetailSlotCount];
        private readonly List<ChunkDetailPatch> _pendingPatches = new List<ChunkDetailPatch>(64);
        private readonly List<TerrainPropColliderCircle> _activePropCircles = new List<TerrainPropColliderCircle>(256);
        private readonly List<float3> _mergedCirclesScratch = new List<float3>(512);
        private readonly int[] _bucketLastCounts = new int[TotalActiveBuckets];
        private ulong _dirtyBucketMask = AllBucketsMask;
        private bool _hasLastRuinWindow;
        private int _lastRuinFocusCx;
        private int _lastRuinFocusCy;
        private int _lastRuinRadius;
        private bool _hasWindowLandmarkSig;
        private long _lastWindowLandmarkSig;
        private TerrainV6MacroPlan _indexedLandmarkPlan;
        private int _indexedLandmarkCount = -1;
        private readonly List<int>[] _ruinLandmarkIndices = new List<int>[4];
        private readonly List<int> _bridgeLandmarkIndices = new List<int>(8);
        private readonly List<int> _viaductLandmarkIndices = new List<int>(32);
        private readonly List<int> _gantryLandmarkIndices = new List<int>(16);
        private readonly List<int> _pipeLandmarkIndices = new List<int>(32);
        private readonly List<int> _overgrowthALandmarkIndices = new List<int>(64);
        private readonly List<int> _overgrowthBLandmarkIndices = new List<int>(8);
        private bool _enableLegacyRockFallback;

        private struct FreeSeg
        {
            public int Offset;
            public int Cap;
        }

        private struct BucketArena
        {
            public int HighWater;
            public int LiveCount;
            public List<FreeSeg> FreeList;
            public bool NeedsZeroFree;

            public void EnsureInit()
            {
                if (FreeList == null) FreeList = new List<FreeSeg>(32);
            }

            public void Reset()
            {
                HighWater = 0;
                LiveCount = 0;
                FreeList?.Clear();
                NeedsZeroFree = false;
            }
        }

        private struct ChunkDetailPatch
        {
            public int Slot;
            public int DstOffsetInst;
            public int ByteCount;
            public int ZeroTailOffsetInst;
            public int ZeroTailByteCount;
            public byte[] SrcBytes;
        }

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
            public readonly int[] GpuOffset = new int[ChunkDetailSlotCount];
            public readonly int[] GpuCap = new int[ChunkDetailSlotCount];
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
                    GpuOffset[i] = -1;
                }
            }

            public void ClearCounts()
            {
                for (int i = 0; i < ChunkDetailSlotCount; i++) Counts[i] = 0;
            }

            public void ResetGpuSlots()
            {
                for (int i = 0; i < ChunkDetailSlotCount; i++)
                {
                    GpuOffset[i] = -1;
                    GpuCap[i] = 0;
                }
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
        private readonly List<MeshRenderer> _rendererScanScratch = new List<MeshRenderer>(160);
        private readonly List<MeshRenderer> _suspendedRenderers = new List<MeshRenderer>(160);
        private readonly List<MeshRenderer> _flatMeshHiddenRenderers = new List<MeshRenderer>(160);
        private readonly byte[] _patchSphereScratch = new byte[640 * 32];
        private Vector3 _lastParentPos;
        private bool _hasParentPos;
        private bool _groundWorldVisible = true;
        private bool _groundRenderingSuspended;
        private bool _terrainMeshHiddenForRealSphere;
        private bool _sphereProjectionEnabled;
        private float _sphereRadiusM = PlanetSphereMath.DefaultRadiusM;
        private float _sphereCoreX;
        private float _sphereCoreZ;
        private int _disposedCount;
        private bool _disposed;

        private struct ChunkCoord
        {
            public int X;
            public int Y;
            public byte Lod;
            public byte InFrustum;
            public int Stamp;
            public int DistSq;
        }

        public TerrainV6ChunkRenderer Renderer => _renderer;
        public TerrainV6AtmosphereDriver Atmosphere => _atmosphere;
        public TerrainV6FarRingRenderer FarRingRenderer => _farRingRenderer;
        public TerrainV6AquaticStreamer AquaticStreamer => _aquaticStreamer;
        public TerrainV6AmbientWindFx AmbientWindFx => _ambientWindFx;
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
            _farRingRenderer?.SetVisible(_groundWorldVisible && !_groundRenderingSuspended && !_terrainMeshHiddenForRealSphere && !strategicMapOpen);
        }

        /// <summary>
        /// 真 3D 球面星球模式下仅隐藏平面 Chunk 地面/水体 MeshRenderer 与 FarRing，
        /// 保持 34 槽间接桶（废墟/桥梁/岩石/陡坎/线件）及水生流式器正常运行与提交。
        /// </summary>
        public void SetTerrainMeshHiddenForRealSphere(bool hidden)
        {
            if (_disposed || _terrainMeshHiddenForRealSphere == hidden) return;
            _terrainMeshHiddenForRealSphere = hidden;

            if (hidden)
            {
                _flatMeshHiddenRenderers.Clear();
                if (_parentTransform != null)
                {
                    _rendererScanScratch.Clear();
                    _parentTransform.GetComponentsInChildren(includeInactive: true, _rendererScanScratch);
                    for (int i = 0; i < _rendererScanScratch.Count; i++)
                    {
                        MeshRenderer mr = _rendererScanScratch[i];
                        if (mr != null && mr.enabled)
                        {
                            mr.enabled = false;
                            _flatMeshHiddenRenderers.Add(mr);
                        }
                    }
                    _rendererScanScratch.Clear();
                }
                _farRingRenderer?.SetVisible(false);
            }
            else
            {
                if (!_groundRenderingSuspended)
                {
                    for (int i = 0; i < _flatMeshHiddenRenderers.Count; i++)
                    {
                        MeshRenderer mr = _flatMeshHiddenRenderers[i];
                        if (mr != null) mr.enabled = true;
                    }
                }
                _flatMeshHiddenRenderers.Clear();
                _farRingRenderer?.SetVisible(_groundWorldVisible && !_groundRenderingSuspended && !_farRingStrategicHidden);
            }
        }

        /// <summary>
        /// 启用/关闭真 3D 球面投影模式（透传至水生流式器与全部 34 槽间接道具上传；默认关闭，平面模式逐比特不变）。
        /// </summary>
        public void SetSphereProjection(bool enabled, float radiusM, float coreX = 0f, float coreZ = 0f)
        {
            float clampedR = PlanetSphereMath.ClampRadius(radiusM);
            bool changed = _sphereProjectionEnabled != enabled ||
                           Mathf.Abs(_sphereRadiusM - clampedR) > 0.01f ||
                           Mathf.Abs(_sphereCoreX - coreX) > 0.01f ||
                           Mathf.Abs(_sphereCoreZ - coreZ) > 0.01f;
            _sphereProjectionEnabled = enabled;
            _sphereRadiusM = clampedR;
            _sphereCoreX = coreX;
            _sphereCoreZ = coreZ;
            _aquaticStreamer?.SetSphereProjection(enabled, clampedR, coreX, coreZ);
            if (changed)
            {
                _dirtyBucketMask = AllBucketsMask;
                _hasWindowLandmarkSig = false;
            }
        }

        /// <summary>
        /// 高空完全融进星球时挂起每帧区块/远景环/水生同步提交与低空特效更新，
        /// 仅轻量化关闭既有地面/水体 MeshRenderer.enabled（记录精确原态防误开无水块）与远景环可见性，
        /// 绝不调用 SetActive(false) 整棵 _parentTransform 或清空任何缓存，确保太空视角地面 DrawCall=0 且回落秒恢复。
        /// </summary>
        public void SetGroundRenderingSuspended(bool suspended)
        {
            if (_disposed || _groundRenderingSuspended == suspended) return;
            _groundRenderingSuspended = suspended;

            if (suspended)
            {
                _suspendedRenderers.Clear();
                if (_parentTransform != null)
                {
                    _rendererScanScratch.Clear();
                    _parentTransform.GetComponentsInChildren(includeInactive: true, _rendererScanScratch);
                    for (int i = 0; i < _rendererScanScratch.Count; i++)
                    {
                        MeshRenderer mr = _rendererScanScratch[i];
                        if (mr != null && mr.enabled)
                        {
                            mr.enabled = false;
                            _suspendedRenderers.Add(mr);
                        }
                    }
                    _rendererScanScratch.Clear();
                }
                _farRingRenderer?.SetVisible(false);
            }
            else
            {
                if (!_terrainMeshHiddenForRealSphere)
                {
                    for (int i = 0; i < _suspendedRenderers.Count; i++)
                    {
                        MeshRenderer mr = _suspendedRenderers[i];
                        if (mr != null)
                        {
                            mr.enabled = true;
                        }
                    }
                }
                _suspendedRenderers.Clear();
                _farRingRenderer?.SetVisible(_groundWorldVisible && !_terrainMeshHiddenForRealSphere && !_farRingStrategicHidden);
            }

            if (_ambientWindFx != null)
            {
                _ambientWindFx.enabled = !suspended && _groundWorldVisible;
            }
        }

        /// <summary>一键开关整棵地面/远景/水草渲染树（供穿云换景与全屏战略图零空跑挂起）。</summary>
        public void SetGroundWorldVisible(bool visible)
        {
            if (_disposed || _groundWorldVisible == visible) return;
            _groundWorldVisible = visible;
            if (_parentTransform != null && _parentTransform.gameObject.activeSelf != visible)
            {
                _parentTransform.gameObject.SetActive(visible);
            }
            _farRingRenderer?.SetVisible(visible && !_groundRenderingSuspended && !_terrainMeshHiddenForRealSphere && !_farRingStrategicHidden);
            if (_ambientWindFxGo != null && _ambientWindFxGo.activeSelf != visible)
            {
                _ambientWindFxGo.SetActive(visible);
            }
            if (_ambientWindFx != null)
            {
                _ambientWindFx.enabled = visible && !_groundRenderingSuspended;
            }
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

        /// <summary>
        /// 在渲染世界坐标系下执行零 MeshCollider 连续地形射线求交（内部自动扣除与回补 Renderer.OriginOffset，
        /// 确保命中点与渲染三角形顶点严格零相位差）。
        /// </summary>
        public bool TryRaycastContinuousWorld(Ray worldRay, float maxDistance, out Vector3 hitWorld)
        {
            hitWorld = Vector3.zero;
            if (_disposed || _context?.Source?.Plan == null || !_context.Source.Plan.IsCreated || maxDistance <= 0f)
            {
                return false;
            }
            Vector3 off = _renderer != null ? _renderer.OriginOffset : Vector3.zero;
            Vector3 localOrigin = worldRay.origin - off;
            if (!TerrainV6Raycast.RaycastContinuous(localOrigin, worldRay.direction, maxDistance, _context.Source.Plan, out _, out _, out Vector3 hitLocal))
            {
                return false;
            }
            hitWorld = hitLocal + off;
            return true;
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
            _parentTransform = parent;
            _renderer = new TerrainV6ChunkRenderer(parent, controlPoolCapacity);
            Shader.SetGlobalVector(PropOcclusionFocusWS, Vector4.zero);
            _farRingRenderer = new TerrainV6FarRingRenderer(parent);
            _farHorizonBatch = new TerrainV6FarHorizonBatch(TerrainV6FarRingRenderer.DefaultRadialRings, TerrainV6FarRingRenderer.DefaultAngularSegments);
            _conformingGridHeightDelegate = SampleRenderHeightForBuildGrid;
            for (int i = 0; i < ChunkDetailSlotCount; i++) _arenas[i].EnsureInit();
            for (int v = 0; v < 4; v++) _ruinLandmarkIndices[v] = new List<int>(32);

            _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
            _lastRevision = _context.Revision;
            _lastWhiteTide = _context.WhiteTideActivated;
            _lastVisualTheme = _context.VisualTheme;
            _hadFormalBuckets = HasAnyFormalIndirectAssets();
        }

        /// <summary>
        /// 挂载三层水生植物流式器（沉水/浮叶/挺水）与动态飘叶/风滚草/飞絮特效系统（缺省资产安全兜底，无水区零开销）。
        /// </summary>
        public void ConfigureEcologyExtensions(PlanetArtPack artPack, PlanetEcoPackV6 ecoPack, Transform cameraTransform = null)
        {
            if (_disposed || _context == null) return;

            _aquaticStreamer?.Dispose();
            _aquaticStreamer = null;
            if (artPack != null || ecoPack != null)
            {
                _aquaticStreamer = new TerrainV6AquaticStreamer(_context, artPack, ecoPack, _renderer.OriginOffset);
                if (_sphereProjectionEnabled)
                {
                    _aquaticStreamer.SetSphereProjection(true, _sphereRadiusM, _sphereCoreX, _sphereCoreZ);
                }
            }

            if (_ambientWindFxGo == null)
            {
                _ambientWindFxGo = new GameObject("TerrainV6_AmbientWindFx");
                if (_parentTransform != null) _ambientWindFxGo.transform.SetParent(_parentTransform, false);
                _ambientWindFx = _ambientWindFxGo.AddComponent<TerrainV6AmbientWindFx>();
            }
            if (_ambientWindFx != null)
            {
                Transform camTr = cameraTransform != null ? cameraTransform : (Camera.main != null ? Camera.main.transform : null);
                _ambientWindFx.Configure(_context.Source, ecoPack, camTr);
                _ambientWindFx.SetOriginOffset(_renderer.OriginOffset);
            }
        }

        /// <summary>向指定离屏/自定义相机提交水生植物三层间接批次。</summary>
        public void SubmitAquaticForCamera(Camera targetCamera, int layer = 0)
        {
            _aquaticStreamer?.SubmitForCamera(targetCamera, layer);
        }

        /// <summary>更新并按需同步水生植物流式窗口（供离屏截图或自定义相机直接驱动）。</summary>
        public void UpdateAquaticForCamera(Camera targetCamera, Vector3 focusWorldPos, bool buildAllImmediate, bool submitImmediate, int layer = 0)
        {
            if (_disposed || _aquaticStreamer == null || targetCamera == null) return;
            _aquaticStreamer.UpdateForCamera(
                targetCamera,
                focusWorldPos,
                Vector3.zero,
                TerrainV6Const.DefaultWaterLevelY,
                buildAllImmediate: buildAllImmediate,
                submitImmediate: submitImmediate,
                submitLayer: layer);
        }

        private float SampleRenderHeightForBuildGrid(float wx, float wz)
        {
            return SampleContinuousHeight(wx, wz) + _renderer.OriginOffset.y;
        }

        private void UpdateFarRing(int focusCx, int focusCy, int radius, bool buildAllImmediate = false)
        {
            if (_farRingRenderer == null || _context?.Source?.Plan == null) return;
            bool zoomHide = TerrainV6ZoomLodBus.Current.IsValid && TerrainV6ZoomLodBus.Current.HideFarRing;
            bool strategicHidden = _farRingStrategicHidden || !_groundWorldVisible || _terrainMeshHiddenForRealSphere || zoomHide;
            bool chunkMoved = _farRingState.UpdateWindowChunk(focusCx, focusCy, strategicHidden);
            _farRingRenderer.SetVisible(_farRingState.Visible);
            if (!_farRingState.Visible) return;

            if (_farHorizonBatch.PollCompletedAsync(
                _farRingRenderer.HeightsBuffer,
                _farRingRenderer.SeaFlagsBuffer,
                _farRingRenderer.ColorsBuffer,
                out int doneCx,
                out int doneCy,
                out int doneRadius,
                out float doneWaterY))
            {
                _farRingRenderer.RebuildFromSampleBuffers(doneCx, doneCy, doneRadius, _renderer.OriginOffset, doneWaterY);
            }

            if (chunkMoved || _lastFarRingRadius != radius)
            {
                _lastFarRingRadius = radius;
                float centerWx = (focusCx + 0.5f) * 32f;
                float centerWz = (focusCy + 0.5f) * 32f;
                float halfWindow = Mathf.Max(64f, (radius + 0.5f) * 32f);
                float farEdge = Mathf.Max(halfWindow * 1.45f + 220f, TerrainV6FarRingRenderer.DefaultOuterRadiusMeters);
                if (buildAllImmediate)
                {
                    _farHorizonBatch.SampleBatch(
                        _context.Source.Plan,
                        centerWx,
                        centerWz,
                        halfWindow,
                        farEdge,
                        TerrainV6Const.DefaultWaterLevelY,
                        _farRingRenderer.HeightsBuffer,
                        _farRingRenderer.SeaFlagsBuffer,
                        _farRingRenderer.ColorsBuffer);
                    _farRingRenderer.RebuildFromSampleBuffers(focusCx, focusCy, radius, _renderer.OriginOffset, TerrainV6Const.DefaultWaterLevelY);
                }
                else
                {
                    _farHorizonBatch.TryStartAsync(
                        _context.Source.Plan,
                        focusCx,
                        focusCy,
                        radius,
                        centerWx,
                        centerWz,
                        halfWindow,
                        farEdge,
                        TerrainV6Const.DefaultWaterLevelY);
                }
            }
        }

        private void CancelAsyncBuilds()
        {
            _buildRing.CancelAllInFlight();
            _inflightBuildSlots.Clear();
            _farHorizonBatch.CancelPending();
        }

        public void SyncWindow(
            Vector3 focusWorldPos,
            int viewRadiusChunks,
            float normalizedTimeOfDay01,
            float deltaTime,
            bool buildAllImmediate = false,
            Light directionalSun = null)
        {
            if (_disposed || !_groundWorldVisible || _groundRenderingSuspended) return;

            _context.Source.PollCompletedPrefetches();

            bool hasFormalBuckets = HasAnyFormalIndirectAssets();
            bool themeChanged = !ReferenceEquals(_lastVisualTheme, _context.VisualTheme) || _hadFormalBuckets != hasFormalBuckets;
            if (_lastRevision != _context.Revision || _lastWhiteTide != _context.WhiteTideActivated || themeChanged)
            {
                CancelAsyncBuilds();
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
                _aquaticStreamer?.InvalidateAllTiles();
            }

            _renderer.SetViewOriginOffset(Vector3.zero);

            int focusWx = Mathf.FloorToInt(focusWorldPos.x);
            int focusWz = Mathf.FloorToInt(focusWorldPos.z);
            int focusCx = TerrainV6Math.FloorDiv(focusWx, TerrainV6Const.ChunkSize);
            int focusCy = TerrainV6Math.FloorDiv(focusWz, TerrainV6Const.ChunkSize);
            int radius = Mathf.Clamp(viewRadiusChunks, 1, 10);

            UpdateAtmosphereForFocus(focusWx, focusWz, focusCx, focusCy, normalizedTimeOfDay01, deltaTime, directionalSun, buildAllImmediate);
            UpdateFarRing(focusCx, focusCy, radius, buildAllImmediate);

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

            // 2. 收集需要新建或切换 LOD 的 Chunk，按视锥梯形优先 + 近到远排序
            TerrainV6ZoomLodSnapshot zoomSnap = TerrainV6ZoomLodBus.Current;
            bool useZoomLod = !buildAllImmediate && zoomSnap.IsValid;
            int lod0Cheb = useZoomLod ? zoomSnap.DynamicLod0Cheb : 3;
            // T2 下 AGL < 160m 保留中心 7x7 区域为 LOD1，避免 LOD2 粗网格拉平陡岸造成河道米白三角缺口/破洞
            bool keepCenterLod1 = useZoomLod && zoomSnap.AltitudeAGL < 160f;
            int lod1Cheb = useZoomLod
                ? (lod0Cheb <= 0 ? (keepCenterLod1 ? 3 : -1) : Mathf.Max(lod0Cheb + 2, 3))
                : 5;
            bool useFrustum = !_sphereProjectionEnabled && useZoomLod && zoomSnap.HasGroundFrustum;
            bool fastZoom = useZoomLod && zoomSnap.IsFastZooming;

            _pendingBuild.Clear();
            for (int cy = focusCy - radius; cy <= focusCy + radius; cy++)
            {
                for (int cx = focusCx - radius; cx <= focusCx + radius; cx++)
                {
                    if (!_context.Source.ChunkExists(cx, cy, TerrainV6Const.ChunkSize)) continue;
                    int dx = cx - focusCx;
                    int dy = cy - focusCy;
                    int cheb = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                    byte targetLod = (useZoomLod && lod0Cheb <= 0)
                        ? (cheb <= lod1Cheb ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8)
                        : (cheb <= lod0Cheb ? (byte)TerrainV6LodLevel.Lod0_Full32
                            : (cheb <= lod1Cheb ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8));

                    long key = TerrainV6Math.PackChunkKey(cx, cy);
                    bool alreadyLoaded = _loadedLods.TryGetValue(key, out byte loadedLod);
                    if (alreadyLoaded && loadedLod == targetLod) continue;

                    float chunkMinX = cx * TerrainV6Const.ChunkSize + _renderer.OriginOffset.x;
                    float chunkMinZ = cy * TerrainV6Const.ChunkSize + _renderer.OriginOffset.z;
                    bool inFrustum = !useFrustum || zoomSnap.IntersectsAabbXZ(chunkMinX, chunkMinZ, chunkMinX + TerrainV6Const.ChunkSize, chunkMinZ + TerrainV6Const.ChunkSize);
                    // 高速缩放时跳过非视锥新建，降低瞬间卡顿
                    if (fastZoom && !alreadyLoaded && !inFrustum) continue;

                    _pendingBuild.Add(new ChunkCoord { X = cx, Y = cy, Lod = targetLod, InFrustum = inFrustum ? (byte)1 : (byte)0, DistSq = dx * dx + dy * dy });
                }
            }
            _pendingBuild.Sort((a, b) =>
            {
                int fc = b.InFrustum.CompareTo(a.InFrustum);
                return fc != 0 ? fc : a.DistSq.CompareTo(b.DistSq);
            });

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
                        ProjectPacked32BInPlace(_propPackedBuffer, count);
                        Bounds propBounds = ComputeBucketDrawBounds(focusWorldPos, 512f, 64f);
                        _renderer.UploadIndirectInstances(_propPackedBuffer, count, blob.Meshes[0], blob.Material, propBounds);
                    }
                }
                _renderer.SubmitIndirectDraws();
            }

            if (_aquaticStreamer != null)
            {
                Camera activeCam = Camera.main;
                if (activeCam != null)
                {
                    _aquaticStreamer.UpdateForCamera(
                        activeCam,
                        focusWorldPos,
                        Vector3.zero,
                        TerrainV6Const.DefaultWaterLevelY,
                        buildAllImmediate: buildAllImmediate,
                        submitImmediate: true,
                        submitLayer: 0);
                }
            }
            if (_ambientWindFx != null)
            {
                _ambientWindFx.SetOriginOffset(_renderer.OriginOffset);
                _ambientWindFx.DaylightFactor = Mathf.Clamp01(Mathf.Sin(Mathf.Repeat(normalizedTimeOfDay01, 1f) * Mathf.PI));
            }
        }

        private void BuildStandardChunk(in ChunkCoord cc, bool hasFormalBuckets)
        {
            long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
            TerrainV6GridSource.ChunkData chunkData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);

            var slot = _renderer.AcquireOrUpdateSlot(key, cc.X, cc.Y, cc.Lod, chunkData.ControlPixels34, chunkData.BlendPixels34, out Mesh gMesh, out Mesh wMesh);
            FillHalo36And34(cc.X, cc.Y, chunkData.Terrain, chunkData.Semantic, null);
            TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(_context.Source.Plan, cc.X, cc.Y, _mergedTerrain36, _mergedSemantic36, (TerrainV6LodLevel)cc.Lod, gMesh, controlSlice: slot.ControlSlice, planetId: _context.PlanetId);
            bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, _mergedSemantic34, (TerrainV6LodLevel)cc.Lod, wMesh);
            _renderer.SetSlotWaterVisible(slot, hasWater);
            _renderer.SetSlotGroundShadowCasting(slot, cc.Lod != (byte)TerrainV6LodLevel.Lod2_Coarse8 && ChunkHasCliffOrCover(chunkData.Terrain));
            ApplyFlatMeshVisibilityForSlot(slot);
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
            if (_disposed || !_groundWorldVisible || _groundRenderingSuspended || map == null) return;
            _activePurifyState = state;

            _context.Source.PollCompletedPrefetches();

            bool hasFormalBuckets = HasAnyFormalIndirectAssets();
            bool themeChanged = !ReferenceEquals(_lastVisualTheme, _context.VisualTheme) || _hadFormalBuckets != hasFormalBuckets;
            if (_lastRevision != _context.Revision || _lastWhiteTide != whiteTideRevealed || themeChanged)
            {
                CancelAsyncBuilds();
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
                _aquaticStreamer?.InvalidateAllTiles();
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
            UpdateFarRing(focusCx, focusCy, radius, buildAllImmediate);
            // 正式战役单权责合成：仅在晴天（WeatherView 未接管雾）时同步晴天线性远景雾；不抢 DayNightLighting 主光强；始终同步天空盒与水体天空反射
            bool clearWeatherFog = GameLogic.View.WeatherView.FogDensity <= 1e-5f;
            Camera campaignCam = GameLogic.Campaign.WorldSim.WorldView.Camera != null
                ? GameLogic.Campaign.WorldSim.WorldView.Camera
                : Camera.main;
            if (directionalSun != null)
            {
                // 与 TerrainV6LabViewer 对齐软阴影偏差，避免近景草海/陡坎阴影痤疮或悬浮漏光
                directionalSun.shadows = LightShadows.Soft;
                directionalSun.shadowBias = 0.025f;
                directionalSun.shadowNormalBias = 0.30f;
            }
            _atmosphere.ApplyToScene(
                directionalSun,
                campaignCam,
                overrideFog: clearWeatherFog,
                overrideSun: false,
                ambientScale: Mathf.Max(0.25f, GameLogic.View.DayNightLighting.Brightness));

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

            // 2. 收集新建 / LOD 切换 / 逻辑内容或迷雾发生变化的区块（视锥梯形优先 + 动态 LOD0）
            TerrainV6ZoomLodSnapshot zoomSnap = TerrainV6ZoomLodBus.Current;
            bool useZoomLod = !buildAllImmediate && zoomSnap.IsValid;
            int lod0Cheb = useZoomLod ? zoomSnap.DynamicLod0Cheb : 3;
            bool keepCenterLod1 = useZoomLod && zoomSnap.AltitudeAGL < 160f;
            int lod1Cheb = useZoomLod
                ? (lod0Cheb <= 0 ? (keepCenterLod1 ? 3 : -1) : Mathf.Max(lod0Cheb + 2, 3))
                : 5;
            bool useFrustum = !_sphereProjectionEnabled && useZoomLod && zoomSnap.HasGroundFrustum;
            bool fastZoom = useZoomLod && zoomSnap.IsFastZooming;

            _pendingBuild.Clear();
            for (int cy = focusCy - radius; cy <= focusCy + radius; cy++)
            {
                for (int cx = focusCx - radius; cx <= focusCx + radius; cx++)
                {
                    if (!_context.Source.ChunkExists(cx, cy, TerrainV6Const.ChunkSize)) continue;
                    int dx = cx - focusCx;
                    int dy = cy - focusCy;
                    int cheb = Mathf.Max(Mathf.Abs(dx), Mathf.Abs(dy));
                    byte targetLod = (useZoomLod && lod0Cheb <= 0)
                        ? (cheb <= lod1Cheb ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8)
                        : (cheb <= lod0Cheb ? (byte)TerrainV6LodLevel.Lod0_Full32
                            : (cheb <= lod1Cheb ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8));

                    HomeGridMap.Chunk logicChunk = map.TryGetLoaded(cx, cy);
                    int contentRev = logicChunk != null ? logicChunk.ContentRevision : -1;
                    int expRev = logicChunk != null ? logicChunk.ExploredMaskRevision : -1;
                    int structFlag = (logicChunk != null && logicChunk.HasStructures()) ? 1 : 0;
                    int stamp = ComputeCampaignStamp(targetLod, contentRev, expRev, structFlag, pollutionView, whiteTideRevealed);

                    long key = TerrainV6Math.PackChunkKey(cx, cy);
                    bool alreadyLoaded = _loadedLods.TryGetValue(key, out byte loadedLod);
                    if (alreadyLoaded && loadedLod == targetLod &&
                        _loadedStamps.TryGetValue(key, out int loadedStamp) && loadedStamp == stamp)
                    {
                        continue;
                    }

                    float chunkMinX = cx * TerrainV6Const.ChunkSize + _renderer.OriginOffset.x;
                    float chunkMinZ = cy * TerrainV6Const.ChunkSize + _renderer.OriginOffset.z;
                    bool inFrustum = !useFrustum || zoomSnap.IntersectsAabbXZ(chunkMinX, chunkMinZ, chunkMinX + TerrainV6Const.ChunkSize, chunkMinZ + TerrainV6Const.ChunkSize);
                    if (fastZoom && !alreadyLoaded && !inFrustum) continue;

                    _pendingBuild.Add(new ChunkCoord
                    {
                        X = cx,
                        Y = cy,
                        Lod = targetLod,
                        InFrustum = inFrustum ? (byte)1 : (byte)0,
                        Stamp = stamp,
                        DistSq = dx * dx + dy * dy
                    });
                }
            }
            _pendingBuild.Sort((a, b) =>
            {
                int fc = b.InFrustum.CompareTo(a.InFrustum);
                return fc != 0 ? fc : a.DistSq.CompareTo(b.DistSq);
            });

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
                    int scheduled = 0;
                    try
                    {
                        // A. 零阻塞采纳已在 Worker 线程完成的异步网格 + 实例构建（主线程 <0.35ms/块）
                        integrated = PollAndApplyCompletedBuilds(focusCx, focusCy, radius, isCampaign: true);

                        // B. 将已具备 3x3 缓存邻域的新块提交给后台并行 BuildRing（不阻塞主线程）
                        for (int i = 0; i < _pendingBuild.Count && _buildRing.InFlightCount < _buildRing.SlotCapacity; i++)
                        {
                            ChunkCoord cc = _pendingBuild[i];
                            long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
                            if (_inflightBuildSlots.TryGetValue(key, out _))
                            {
                                // 已在后台构建队列中；待完成采纳后若 Stamp/Lod 仍不匹配会在下一帧自动重调度
                                continue;
                            }
                            if (!IsNeighborhoodCached(cc.X, cc.Y)) continue;

                            if (TryScheduleCampaignChunkAsync(cc, map, pollutionView, hasFormalBuckets))
                            {
                                scheduled++;
                            }
                        }

                        if (integrated == 0 && scheduled == 0 && _buildRing.InFlightCount == 0)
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
            else if (!buildAllImmediate && _buildRing.InFlightCount > 0)
            {
                _renderer.BeginControlBatch();
                try
                {
                    PollAndApplyCompletedBuilds(focusCx, focusCy, radius, isCampaign: true);
                }
                finally
                {
                    _renderer.FlushControlBatch();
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

            if (_aquaticStreamer != null && campaignCam != null)
            {
                _aquaticStreamer.UpdateForCamera(
                    campaignCam,
                    new Vector3(focus.X, 0f, focus.Y),
                    rootTransform != null ? rootTransform.position : Vector3.zero,
                    TerrainV6Const.DefaultWaterLevelY,
                    buildAllImmediate: buildAllImmediate,
                    submitImmediate: true,
                    submitLayer: 0);
            }
            if (_ambientWindFx != null)
            {
                _ambientWindFx.SetOriginOffset(rootTransform != null ? rootTransform.position : Vector3.zero);
                _ambientWindFx.DaylightFactor = Mathf.Clamp01(GameLogic.View.DayNightLighting.Brightness);
            }
        }

        private bool TryScheduleCampaignChunkAsync(in ChunkCoord cc, HomeGridMap map, bool pollutionView, bool hasFormalBuckets)
        {
            long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
            TerrainV6GridSource.ChunkData baseData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);
            HomeGridMap.Chunk logicChunk = map.TryGetLoaded(cc.X, cc.Y);

            MergeCampaignChunkData(baseData, logicChunk, map, cc.X, cc.Y, pollutionView);
            FillHalo36And34(cc.X, cc.Y, _mergedTerrain, _mergedSemantic, map);

            bool shadowCast = cc.Lod != (byte)TerrainV6LodLevel.Lod2_Coarse8 && ChunkHasCliffOrCover(_mergedTerrain);
            byte[] haz = logicChunk != null ? logicChunk.Pollution : baseData.Hazard;
            int slotIdx = _buildRing.TrySchedule(
                _context.Source.Plan,
                key,
                cc.X,
                cc.Y,
                (TerrainV6LodLevel)cc.Lod,
                cc.Stamp,
                controlSlice: 0,
                hasFormalBuckets: hasFormalBuckets,
                groundShadowCast: shadowCast,
                planetId: _context.PlanetId,
                originOffset: _renderer.OriginOffset,
                code36: _mergedTerrain36,
                code34: _mergedTerrain34,
                haz32: haz,
                sem36: _mergedSemantic36,
                controlPixels34: _mergedControl34,
                blendPixels34: _mergedBlend34);
            if (slotIdx < 0) return false;
            _inflightBuildSlots[key] = slotIdx;
            return true;
        }

        private int PollAndApplyCompletedBuilds(int focusCx, int focusCy, int radius, bool isCampaign)
        {
            int applied = 0;
            while (_buildRing.TryGetCompletedSlot(out int slotIdx))
            {
                TerrainV6ChunkBuildRing.BuildSlot bs = _buildRing.GetSlot(slotIdx);
                long key = bs.ChunkKey;
                if (_inflightBuildSlots.TryGetValue(key, out int mapped) && mapped == slotIdx)
                {
                    _inflightBuildSlots.Remove(key);
                }

                if (Mathf.Abs(bs.ChunkX - focusCx) > radius || Mathf.Abs(bs.ChunkY - focusCy) > radius)
                {
                    _buildRing.CompleteDiscard(slotIdx);
                    continue;
                }

                var slot = _renderer.AcquireOrUpdateSlot(key, bs.ChunkX, bs.ChunkY, (byte)bs.Lod, bs.Control34Copy, bs.Blend34Copy, out Mesh gMesh, out Mesh wMesh);
                ChunkDetailCache cache = null;
                if (bs.HasFormalBuckets)
                {
                    if (!_chunkDetails.TryGetValue(key, out cache))
                    {
                        cache = _chunkDetailPool.Count > 0 ? _chunkDetailPool.Pop() : new ChunkDetailCache();
                        cache.ResetGpuSlots();
                        _chunkDetails[key] = cache;
                    }
                    for (int s = 0; s < ChunkDetailSlotCount; s++) _prevDetailCountsScratch[s] = cache.Counts[s];
                    cache.ClearCounts();
                    cache.ControlSlice = slot.ControlSlice;
                }

                _buildRing.CompleteApply(
                    slotIdx,
                    slot.ControlSlice,
                    gMesh,
                    wMesh,
                    out bool hasWater,
                    cache != null ? cache.Buckets : null,
                    cache != null ? cache.Counts : null,
                    trimSlotBase: BucketTrimStart,
                    decalSlot: BucketDecalIndex,
                    scatterSlotBase: BucketScatterStart,
                    grassSlotBase: 16,
                    linearSlotBase: 18,
                    bankSlot: 22,
                    boulderSlot: 23);

                _renderer.SetSlotWaterVisible(slot, hasWater);
                _renderer.SetSlotGroundShadowCasting(slot, bs.GroundShadowCast);
                ApplyFlatMeshVisibilityForSlot(slot);

                if (cache != null)
                {
                    EnqueueDetailCacheArenaPatches(cache);
                }
                if (isCampaign)
                {
                    _loadedStamps[key] = bs.Stamp;
                }
                _loadedLods[key] = (byte)bs.Lod;
                applied++;
            }
            return applied;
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
            bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, _mergedSemantic34, (TerrainV6LodLevel)cc.Lod, wMesh);
            _renderer.SetSlotWaterVisible(slot, hasWater);
            _renderer.SetSlotGroundShadowCasting(slot, cc.Lod != (byte)TerrainV6LodLevel.Lod2_Coarse8 && ChunkHasCliffOrCover(_mergedTerrain));
            ApplyFlatMeshVisibilityForSlot(slot);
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
                cache.ResetGpuSlots();
                _chunkDetails[chunkKey] = cache;
            }

            // 先快照旧计数，用于增量判断扩/缩容与末尾归零
            for (int s = 0; s < ChunkDetailSlotCount; s++)
            {
                _prevDetailCountsScratch[s] = cache.Counts[s];
            }

            cache.ClearCounts();
            cache.ControlSlice = controlSlice;

            if (lod != TerrainV6LodLevel.Lod2_Coarse8)
            {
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

                // 单遍分桶写出（消除 24 次全扫与 22 次 Allocator.Temp 分配）
                _detailEmitter.ScatterAllToDetailBuckets(
                    cache.Buckets,
                    cache.Counts,
                    trimSlotBase: BucketTrimStart,
                    decalSlot: BucketDecalIndex,
                    scatterSlotBase: BucketScatterStart,
                    grassSlotBase: 16,
                    linearSlotBase: 18,
                    bankSlot: 22,
                    boulderSlot: 23);
            }

            EnqueueDetailCacheArenaPatches(cache);
        }

        private void EnqueueDetailCacheArenaPatches(ChunkDetailCache cache)
        {
            for (int s = 0; s < ChunkDetailSlotCount; s++)
            {
                int oldCnt = _prevDetailCountsScratch[s];
                int newCnt = cache.Counts[s];
                if (oldCnt == 0 && newCnt == 0) continue;

                int bucketIdx = CacheSlotToBucket(s);
                if ((_dirtyBucketMask & (1UL << bucketIdx)) != 0UL)
                {
                    _arenas[s].LiveCount += (newCnt - oldCnt);
                    continue;
                }

                ref BucketArena arena = ref _arenas[s];
                arena.LiveCount += (newCnt - oldCnt);
                if (arena.LiveCount < 0) arena.LiveCount = 0;

                int oldOff = cache.GpuOffset[s];
                int oldCap = cache.GpuCap[s];

                if (newCnt == 0)
                {
                    if (oldOff >= 0 && oldCap > 0)
                    {
                        QueueZeroAndFree(s, oldOff, oldCap);
                        cache.GpuOffset[s] = -1;
                        cache.GpuCap[s] = 0;
                    }
                    continue;
                }

                if (oldOff >= 0 && newCnt <= oldCap)
                {
                    // 原位增量覆盖（O(1) 仅上传本 Chunk 字节，缩小时归零尾部）
                    int tailBytes = oldCnt > newCnt ? (oldCnt - newCnt) * 32 : 0;
                    _pendingPatches.Add(new ChunkDetailPatch
                    {
                        Slot = s,
                        DstOffsetInst = oldOff,
                        ByteCount = newCnt * 32,
                        ZeroTailOffsetInst = oldOff + newCnt,
                        ZeroTailByteCount = tailBytes,
                        SrcBytes = cache.Buckets[s],
                    });
                }
                else
                {
                    if (oldOff >= 0 && oldCap > 0)
                    {
                        QueueZeroAndFree(s, oldOff, oldCap);
                    }
                    int newOff = TryAllocArenaSegment(ref arena, newCnt, out int actualCap, out bool needCompact);
                    if (needCompact)
                    {
                        cache.GpuOffset[s] = -1;
                        cache.GpuCap[s] = 0;
                        _dirtyBucketMask |= (1UL << bucketIdx);
                    }
                    else
                    {
                        cache.GpuOffset[s] = newOff;
                        cache.GpuCap[s] = actualCap;
                        _pendingPatches.Add(new ChunkDetailPatch
                        {
                            Slot = s,
                            DstOffsetInst = newOff,
                            ByteCount = newCnt * 32,
                            ZeroTailOffsetInst = 0,
                            ZeroTailByteCount = 0,
                            SrcBytes = cache.Buckets[s],
                        });
                    }
                }
            }
        }

        private readonly int[] _prevDetailCountsScratch = new int[ChunkDetailSlotCount];

        private void QueueZeroAndFree(int slot, int offsetInst, int capInst)
        {
            if (capInst <= 0 || offsetInst < 0) return;
            _arenas[slot].FreeList.Add(new FreeSeg { Offset = offsetInst, Cap = capInst });
            int maxZeroInstPerPatch = _zeroUploadScratch.Length / 32;
            int remaining = capInst;
            int curOff = offsetInst;
            while (remaining > 0)
            {
                int chunk = remaining > maxZeroInstPerPatch ? maxZeroInstPerPatch : remaining;
                _pendingPatches.Add(new ChunkDetailPatch
                {
                    Slot = slot,
                    DstOffsetInst = 0,
                    ByteCount = 0,
                    ZeroTailOffsetInst = curOff,
                    ZeroTailByteCount = chunk * 32,
                    SrcBytes = null,
                });
                curOff += chunk;
                remaining -= chunk;
            }
            // 碎片过多时自动触发一次性紧凑重排
            if (_arenas[slot].HighWater > 2048 && _arenas[slot].LiveCount * 2 < _arenas[slot].HighWater)
            {
                _dirtyBucketMask |= (1UL << CacheSlotToBucket(slot));
            }
        }

        private static int TryAllocArenaSegment(ref BucketArena arena, int count, out int actualCap, out bool needCompact)
        {
            actualCap = 0;
            needCompact = false;
            var freeList = arena.FreeList;
            int bestIdx = -1;
            int bestCap = int.MaxValue;
            for (int i = 0; i < freeList.Count; i++)
            {
                int c = freeList[i].Cap;
                if (c >= count && c < bestCap)
                {
                    bestCap = c;
                    bestIdx = i;
                    if (c == count) break;
                }
            }
            if (bestIdx >= 0)
            {
                FreeSeg seg = freeList[bestIdx];
                freeList.RemoveAt(bestIdx);
                int leftover = seg.Cap - count;
                if (leftover >= 8)
                {
                    freeList.Add(new FreeSeg { Offset = seg.Offset + count, Cap = leftover });
                    actualCap = count;
                }
                else
                {
                    // 小余量随新段一并归还给该 Chunk（记录完整 seg.Cap），避免永久泄漏 1..7 槽位
                    actualCap = seg.Cap;
                }
                return seg.Offset;
            }
            int maxInst = TerrainV6ChunkRenderer.MaxIndirectInstances;
            if (arena.HighWater + count > maxInst)
            {
                needCompact = true;
                return -1;
            }
            int off = arena.HighWater;
            arena.HighWater += count;
            actualCap = count;
            return off;
        }

        private bool TryResolveBucketAssets(
            TerrainVisualThemeResolver resolver,
            int bucketIdx,
            out Mesh mesh,
            out Material mat,
            out ShadowCastingMode shadowMode,
            out bool receiveShadows)
        {
            mesh = null;
            mat = null;
            shadowMode = ShadowCastingMode.On;
            receiveShadows = true;

            if (bucketIdx < BucketDecalIndex)
            {
                return resolver.TryResolveCliffTrimArchetype(bucketIdx - BucketTrimStart, out mesh, out mat) && mesh != null && mat != null;
            }
            if (bucketIdx == BucketDecalIndex)
            {
                shadowMode = ShadowCastingMode.Off;
                return resolver.TryResolveDecalAtlas(out mesh, out mat) && mesh != null && mat != null;
            }
            if (bucketIdx < BucketRuinStart)
            {
                int arch = bucketIdx - BucketScatterStart;
                if (!resolver.TryResolveScatterArchetype(arch, out mesh, out mat) || mesh == null || mat == null) return false;
                if (arch >= 4 && mat.shader != null && !string.Equals(mat.shader.name, "BinGames/Terrain/PlanetFoliageV6", StringComparison.Ordinal))
                {
                    mat = GetOrCreateFoliageFallbackMaterial(mat);
                }
                // 仅保留高大乔木 JungleTree 投影；低矮灌木 JungleShrub 关闭双面 AlphaClip 投影以消除无谓 ShadowCaster 负担
                shadowMode = arch == TerrainScatterArchetypeV6.JungleTree ? ShadowCastingMode.On : ShadowCastingMode.Off;
                return true;
            }
            if (bucketIdx >= BucketGrassStart && bucketIdx < BucketLinearStart)
            {
                shadowMode = ShadowCastingMode.Off;
                return resolver.TryResolveGrassArchetype(bucketIdx - BucketGrassStart, out mesh, out mat) && mesh != null && mat != null;
            }
            if (bucketIdx >= BucketLinearStart && bucketIdx < BucketHeroStart)
            {
                return resolver.TryResolveLinearArchetype(bucketIdx - BucketLinearStart, out mesh, out mat) && mesh != null && mat != null;
            }
            if (bucketIdx == BucketHeroStart + 1 || bucketIdx == BucketHeroStart + 7)
            {
                return resolver.TryResolveHeroArchetype(bucketIdx - BucketHeroStart, out mesh, out mat) && mesh != null && mat != null;
            }
            return false;
        }

        private void EnsureLandmarkIndices()
        {
            TerrainV6MacroPlan plan = _context.Source.Plan;
            if (plan == null || !plan.Landmarks.IsCreated)
            {
                _indexedLandmarkPlan = plan;
                _indexedLandmarkCount = 0;
                for (int v = 0; v < 4; v++) _ruinLandmarkIndices[v].Clear();
                _bridgeLandmarkIndices.Clear();
                _viaductLandmarkIndices.Clear();
                _gantryLandmarkIndices.Clear();
                _pipeLandmarkIndices.Clear();
                _overgrowthALandmarkIndices.Clear();
                _overgrowthBLandmarkIndices.Clear();
                return;
            }
            var landmarks = plan.Landmarks;
            if (ReferenceEquals(_indexedLandmarkPlan, plan) && _indexedLandmarkCount == landmarks.Length) return;

            _indexedLandmarkPlan = plan;
            _indexedLandmarkCount = landmarks.Length;
            _hasWindowLandmarkSig = false;
            for (int v = 0; v < 4; v++) _ruinLandmarkIndices[v].Clear();
            _bridgeLandmarkIndices.Clear();
            _viaductLandmarkIndices.Clear();
            _gantryLandmarkIndices.Clear();
            _pipeLandmarkIndices.Clear();
            _overgrowthALandmarkIndices.Clear();
            _overgrowthBLandmarkIndices.Clear();

            for (int i = 0; i < landmarks.Length; i++)
            {
                PlannedLandmarkSlot lm = landmarks[i];
                switch (lm.Category)
                {
                    case LandmarkCategoryV6.RuinBlockLarge:
                    case LandmarkCategoryV6.RuinBlockMedium:
                    case LandmarkCategoryV6.RuinBlockSmall:
                    {
                        int v = lm.ArchetypeVariant & 3;
                        _ruinLandmarkIndices[v].Add(i);
                        if (v <= 1 && (lm.ParentTownId == 1 || lm.BiomeOverlayId == BiomeIdV6.OvergrownJungle || lm.BiomeOverlayId == BiomeIdV6.TemperateValley))
                        {
                            _overgrowthALandmarkIndices.Add(i);
                        }
                        break;
                    }
                    case LandmarkCategoryV6.StoneArchBridge:
                        _bridgeLandmarkIndices.Add(i);
                        _overgrowthBLandmarkIndices.Add(i);
                        break;
                    case LandmarkCategoryV6.UrbanViaduct:
                        _viaductLandmarkIndices.Add(i);
                        break;
                    case LandmarkCategoryV6.UrbanGantryCrane:
                        _gantryLandmarkIndices.Add(i);
                        break;
                    case LandmarkCategoryV6.UrbanPipeBridge:
                        _pipeLandmarkIndices.Add(i);
                        break;
                }
            }
        }

        private long ComputeWindowLandmarkSignature(int minWx, int maxWx, int minWy, int maxWy)
        {
            var landmarks = _context.Source.Plan.Landmarks;
            long h = 1469598103934665603L;
            void Mix(List<int> idxs, long tag)
            {
                long cnt = 0;
                for (int k = 0; k < idxs.Count; k++)
                {
                    int i = idxs[k];
                    PlannedLandmarkSlot lm = landmarks[i];
                    if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;
                    h ^= (i + 1) * 1099511628211L + tag;
                    h *= 1099511628211L;
                    cnt++;
                }
                h ^= cnt * 31L + tag;
            }
            for (int v = 0; v < 4; v++) Mix(_ruinLandmarkIndices[v], 10 + v);
            Mix(_bridgeLandmarkIndices, 26);
            Mix(_viaductLandmarkIndices, 28);
            Mix(_gantryLandmarkIndices, 29);
            Mix(_pipeLandmarkIndices, 30);
            Mix(_overgrowthALandmarkIndices, 31);
            Mix(_overgrowthBLandmarkIndices, 32);
            return h;
        }

        private void RebuildAndUploadDirtyBuckets(Vector3 focusWorldPos, int focusCx, int focusCy, int radius)
        {
            if (!(_context.VisualTheme is TerrainVisualThemeResolver resolver))
            {
                _pendingPatches.Clear();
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
            Bounds drawBounds = ComputeBucketDrawBounds(viewFocus, (radius + 2) * 32f, 96f);
            ulong mask = _dirtyBucketMask;
            if (mask == 0UL && _pendingPatches.Count == 0)
            {
                _renderer.UpdateAllActiveBucketBounds(drawBounds);
                return;
            }

            // 0. 先提交 O(1) 增量区块补丁（每个桶的全部补丁只写 1 次 IndirectArgs，消除 40~80 次驱动同步）
            if (_pendingPatches.Count > 0)
            {
                ulong argsDirtyMask = 0UL;
                for (int p = 0; p < _pendingPatches.Count; p++)
                {
                    ChunkDetailPatch patch = _pendingPatches[p];
                    int bucketIdx = CacheSlotToBucket(patch.Slot);
                    if ((mask & (1UL << bucketIdx)) != 0UL) continue;

                    if (!TryResolveBucketAssets(resolver, bucketIdx, out Mesh mesh, out Material mat, out ShadowCastingMode shMode, out bool recvSh))
                    {
                        _renderer.ClearBucket(bucketIdx);
                        _bucketLastCounts[bucketIdx] = 0;
                        continue;
                    }
                    ref BucketArena arena = ref _arenas[patch.Slot];
                    if (arena.HighWater <= 0 || arena.LiveCount <= 0)
                    {
                        arena.Reset();
                        _renderer.ClearBucket(bucketIdx);
                        _bucketLastCounts[bucketIdx] = 0;
                        continue;
                    }

                    bool reallocated = _renderer.EnsureBucketCapacity(bucketIdx, arena.HighWater, mesh, mat, drawBounds, shMode, recvSh, out _);
                    if (reallocated)
                    {
                        // Buffer 新建/扩容后必须全量填满一次，避免历史 Chunk 槽位为空
                        mask |= (1UL << bucketIdx);
                        continue;
                    }

                    if (patch.ByteCount > 0 && patch.SrcBytes != null)
                    {
                        byte[] srcBytes = patch.SrcBytes;
                        if (_sphereProjectionEnabled && patch.ByteCount <= _patchSphereScratch.Length)
                        {
                            Buffer.BlockCopy(patch.SrcBytes, 0, _patchSphereScratch, 0, patch.ByteCount);
                            ProjectPacked32BInPlace(_patchSphereScratch, patch.ByteCount / 32);
                            srcBytes = _patchSphereScratch;
                        }
                        _renderer.UploadBucketSubRange(bucketIdx, srcBytes, 0, patch.DstOffsetInst * 32, patch.ByteCount, arena.HighWater, mesh, mat, drawBounds, shMode, recvSh, updateArgs: false);
                        argsDirtyMask |= (1UL << bucketIdx);
                    }
                    if (patch.ZeroTailByteCount > 0)
                    {
                        _renderer.UploadBucketSubRange(bucketIdx, _zeroUploadScratch, 0, patch.ZeroTailOffsetInst * 32, patch.ZeroTailByteCount, arena.HighWater, mesh, mat, drawBounds, shMode, recvSh, updateArgs: false);
                        argsDirtyMask |= (1UL << bucketIdx);
                    }
                    _bucketLastCounts[bucketIdx] = arena.LiveCount;
                }
                _pendingPatches.Clear();

                if (argsDirtyMask != 0UL)
                {
                    for (int s = 0; s < ChunkDetailSlotCount; s++)
                    {
                        int bucketIdx = CacheSlotToBucket(s);
                        if ((argsDirtyMask & (1UL << bucketIdx)) == 0UL || (mask & (1UL << bucketIdx)) != 0UL) continue;
                        _renderer.SetBucketActiveInstanceCount(bucketIdx, _arenas[s].HighWater, forceUploadArgs: true);
                    }
                }
            }

            // 1. 仅对确实标脏或需要紧凑化的流式桶执行全量重打包（0..6, 7, 8..15, 20..21, 22..25, 27, 33）
            for (int s = 0; s < ChunkDetailSlotCount; s++)
            {
                int bucketIdx = CacheSlotToBucket(s);
                if ((mask & (1UL << bucketIdx)) == 0UL) continue;

                if (!TryResolveBucketAssets(resolver, bucketIdx, out Mesh mesh, out Material mat, out ShadowCastingMode shMode, out bool recvSh))
                {
                    _arenas[s].Reset();
                    _renderer.ClearBucket(bucketIdx);
                    _bucketLastCounts[bucketIdx] = 0;
                    continue;
                }

                int written = PackChunkBucket(bucketIdx, reassignArena: true);
                _bucketLastCounts[bucketIdx] = written;
                if (written > 0)
                {
                    ProjectPacked32BInPlace(_bucketUploadScratch, written);
                    _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, mesh, mat, drawBounds, shMode, recvSh);
                }
                else
                    _renderer.ClearBucket(bucketIdx);
            }

            // 4. 桶 16..19 & 26/28/29/30/31/32: 预索引 + 集合签名脏判定，仅可见地标集合真正变化时才上传与递增 ObstacleCircleRevision
            if ((mask & WindowRefreshBucketsMask) != 0UL)
            {
                EnsureLandmarkIndices();
                int minWx = (focusCx - radius) * TerrainV6Const.ChunkSize;
                int maxWx = (focusCx + radius + 1) * TerrainV6Const.ChunkSize;
                int minWy = (focusCy - radius) * TerrainV6Const.ChunkSize;
                int maxWy = (focusCy + radius + 1) * TerrainV6Const.ChunkSize;
                var landmarks = _context.Source.Plan.Landmarks;
                if (landmarks.IsCreated)
                {
                    long sig = ComputeWindowLandmarkSignature(minWx, maxWx, minWy, maxWy);
                    if (!_hasWindowLandmarkSig || sig != _lastWindowLandmarkSig)
                    {
                        _hasWindowLandmarkSig = true;
                        _lastWindowLandmarkSig = sig;
                        _activePropCircles.Clear();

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
                            List<int> idxs = _ruinLandmarkIndices[variant];
                            for (int k = 0; k < idxs.Count; k++)
                            {
                                PlannedLandmarkSlot lm = landmarks[idxs[k]];
                                if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;
                                if (TerrainV6DetailBatchEmitter.WriteLandmarkInstance(in lm, _renderer.OriginOffset, 0, 0, _bucketUploadScratch, written))
                                {
                                    written++;
                                    AppendRotatedLandmarkCircles(lm, localCircles);
                                }
                            }
                            _bucketLastCounts[bucketIdx] = written;
                            if (written > 0)
                            {
                                ProjectPacked32BInPlace(_bucketUploadScratch, written);
                                _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, ruinMesh, ruinMat, drawBounds, ShadowCastingMode.On, true);
                            }
                            else
                                _renderer.ClearBucket(bucketIdx);
                        }

                        // 4b. 英雄级静态跨跨结构（26 石拱桥 / 28 高架桥 / 29 龙门吊 / 30 跨街管）
                        UploadWindowHeroIndexed(resolver, _bridgeLandmarkIndices, minWx, maxWx, minWy, maxWy, 0, drawBounds, ShadowCastingMode.On);
                        UploadWindowHeroIndexed(resolver, _viaductLandmarkIndices, minWx, maxWx, minWy, maxWy, 2, drawBounds, ShadowCastingMode.On);
                        UploadWindowHeroIndexed(resolver, _gantryLandmarkIndices, minWx, maxWx, minWy, maxWy, 3, drawBounds, ShadowCastingMode.On);
                        UploadWindowHeroIndexed(resolver, _pipeLandmarkIndices, minWx, maxWx, minWy, maxWy, 4, drawBounds, ShadowCastingMode.On);

                        // 4c. 伴生 2K 镂空垂藤罩（31/32）：关闭 AlphaClip 阴影投射（主体楼桥已投影，无损画质降 GPU 负荷）
                        UploadWindowHeroIndexed(resolver, _overgrowthALandmarkIndices, minWx, maxWx, minWy, maxWy, 5, drawBounds, ShadowCastingMode.Off, addPierColliders: false);
                        UploadWindowHeroIndexed(resolver, _overgrowthBLandmarkIndices, minWx, maxWx, minWy, maxWy, 6, drawBounds, ShadowCastingMode.Off, addPierColliders: false);

                        ObstacleCircleRevision++;
                    }
                }
                else
                {
                    if (!_hasWindowLandmarkSig || _lastWindowLandmarkSig != 0L)
                    {
                        _hasWindowLandmarkSig = true;
                        _lastWindowLandmarkSig = 0L;
                        _activePropCircles.Clear();
                        for (int variant = 0; variant < 4; variant++)
                        {
                            int bucketIdx = BucketRuinStart + variant;
                            _renderer.ClearBucket(bucketIdx);
                            _bucketLastCounts[bucketIdx] = 0;
                        }
                        for (int k = 0; k < WindowHeroIndices.Length; k++)
                        {
                            int b = BucketHeroStart + WindowHeroIndices[k];
                            _renderer.ClearBucket(b);
                            _bucketLastCounts[b] = 0;
                        }
                        ObstacleCircleRevision++;
                    }
                }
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

        private void UploadWindowHeroIndexed(
            TerrainVisualThemeResolver resolver,
            List<int> indices,
            int minWx, int maxWx, int minWy, int maxWy,
            int heroIndex,
            Bounds drawBounds,
            ShadowCastingMode shadowMode,
            bool addPierColliders = true)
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
            for (int k = 0; k < indices.Count; k++)
            {
                PlannedLandmarkSlot lm = landmarks[indices[k]];
                if (lm.OriginX < minWx || lm.OriginX > maxWx || lm.OriginY < minWy || lm.OriginY > maxWy) continue;
                if (TerrainV6DetailBatchEmitter.WriteLandmarkInstance(in lm, _renderer.OriginOffset, 0, 0, _bucketUploadScratch, written))
                {
                    written++;
                    if (addPierColliders) AppendHeroPierColliders(in lm);
                }
            }
            _bucketLastCounts[bucketIdx] = written;
            if (written > 0)
            {
                ProjectPacked32BInPlace(_bucketUploadScratch, written);
                _renderer.UploadBucketInstances(bucketIdx, _bucketUploadScratch, written, hMesh, hMat, drawBounds, shadowMode, true);
            }
            else
                _renderer.ClearBucket(bucketIdx);
        }

        private Bounds ComputeBucketDrawBounds(Vector3 viewFocus, float halfExtentXZ, float heightY)
        {
            if (!_sphereProjectionEnabled)
            {
                return new Bounds(viewFocus, new Vector3(halfExtentXZ * 2f, heightY, halfExtentXZ * 2f));
            }
            Vector3 off = _renderer != null ? _renderer.ViewOriginOffset : Vector3.zero;
            float3 sPos = PlanetSphereMath.FlatToSpherePos(viewFocus.x - off.x, viewFocus.y - off.y, viewFocus.z - off.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM);
            float extent = Mathf.Max(halfExtentXZ * 2f + 192f, 384f);
            return new Bounds(new Vector3(sPos.x + off.x, sPos.y + off.y, sPos.z + off.z), new Vector3(extent, extent, extent));
        }

        private void ApplyFlatMeshVisibilityForSlot(TerrainV6ChunkRenderer.RenderSlot slot)
        {
            if (slot == null || (!_terrainMeshHiddenForRealSphere && !_groundRenderingSuspended)) return;
            if (slot.GroundRenderer != null && slot.GroundRenderer.enabled)
            {
                slot.GroundRenderer.enabled = false;
            }
            if (slot.WaterRenderer != null && slot.WaterRenderer.enabled)
            {
                slot.WaterRenderer.enabled = false;
            }
        }

        private void ProjectPacked32BInPlace(byte[] buf, int count)
        {
            if (!_sphereProjectionEnabled || buf == null || count <= 0) return;
            Vector3 off = _renderer != null ? _renderer.OriginOffset : Vector3.zero;
            var offF = new float3(off.x, off.y, off.z);
            for (int i = 0; i < count; i++)
            {
                int o = i * 32;
                if (o + 16 > buf.Length) break;
                var src = new TerrainPropInstance
                {
                    PositionWS = new float3(
                        BitConverter.ToSingle(buf, o),
                        BitConverter.ToSingle(buf, o + 4),
                        BitConverter.ToSingle(buf, o + 8)),
                    RotQuatPacked = BitConverter.ToUInt32(buf, o + 12),
                };
                TerrainPropInstance dst = PlanetSphereMath.ProjectPropInstanceToSphere(in src, _sphereCoreX, _sphereCoreZ, _sphereRadiusM, offF);
                WriteFloatLE(buf, o, dst.PositionWS.x);
                WriteFloatLE(buf, o + 4, dst.PositionWS.y);
                WriteFloatLE(buf, o + 8, dst.PositionWS.z);
                WriteUIntLE(buf, o + 12, dst.RotQuatPacked);
            }
        }

        private static void WriteFloatLE(byte[] buf, int offset, float v)
        {
            int bits = BitConverter.SingleToInt32Bits(v);
            buf[offset] = (byte)bits;
            buf[offset + 1] = (byte)(bits >> 8);
            buf[offset + 2] = (byte)(bits >> 16);
            buf[offset + 3] = (byte)(bits >> 24);
        }

        private static void WriteUIntLE(byte[] buf, int offset, uint v)
        {
            buf[offset] = (byte)v;
            buf[offset + 1] = (byte)(v >> 8);
            buf[offset + 2] = (byte)(v >> 16);
            buf[offset + 3] = (byte)(v >> 24);
        }

        private void AppendHeroPierColliders(in PlannedLandmarkSlot lm)
        {
            if (_activePropCircles.Count >= 1024) return;
            float yawDeg = Mathf.Abs(lm.YawDegrees) > 1e-4f ? lm.YawDegrees : (lm.Rotation90 & 3) * 90f;
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            float ox = lm.OriginX + 0.5f;
            float oz = lm.OriginY + 0.5f;

            void AddLocal(float lx, float lz, float r)
            {
                if (_activePropCircles.Count >= 1024) return;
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
            else if (lm.Category == LandmarkCategoryV6.UrbanGantryCrane)
            {
                AddLocal(-5.5f, -3.5f, 0.9f);
                AddLocal(-5.5f, 3.5f, 0.9f);
                AddLocal(5.5f, -3.5f, 0.9f);
                AddLocal(5.5f, 3.5f, 0.9f);
            }
            else if (lm.Category == LandmarkCategoryV6.UrbanPipeBridge)
            {
                AddLocal(-6.8f, 0f, 0.9f);
                AddLocal(6.8f, 0f, 0.9f);
            }
        }

        private void AppendRotatedLandmarkCircles(in PlannedLandmarkSlot lm, Vector3[] localCircles)
        {
            if (localCircles == null || localCircles.Length == 0 || _activePropCircles.Count >= 1024) return;
            // 与 TerrainV6DetailBatchEmitter.WriteLandmarkInstance 的 quaternion.RotateY(YawDegrees) 严格同步任意角度旋转
            float yawDeg = Mathf.Abs(lm.YawDegrees) > 1e-4f ? lm.YawDegrees : (lm.Rotation90 & 3) * 90f;
            float rad = yawDeg * Mathf.Deg2Rad;
            float cos = Mathf.Cos(rad);
            float sin = Mathf.Sin(rad);
            for (int c = 0; c < localCircles.Length && _activePropCircles.Count < 1024; c++)
            {
                Vector3 lc = localCircles[c];
                float dx = lc.x;
                float dz = lc.y;
                float rx = dx * cos + dz * sin;
                float rz = -dx * sin + dz * cos;
                _activePropCircles.Add(new TerrainPropColliderCircle(lm.OriginX + 0.5f + rx, lm.OriginY + 0.5f + rz, lc.z));
            }
        }

        private int PackChunkBucket(int bucketIdx, bool reassignArena = false)
        {
            int slot = BucketToCacheSlot(bucketIdx);
            if (slot < 0) return 0;
            int maxInst = TerrainV6ChunkRenderer.MaxIndirectInstances;
            int written = 0;
            if (reassignArena)
            {
                _arenas[slot].Reset();
            }
            foreach (var kv in _chunkDetails)
            {
                ChunkDetailCache c = kv.Value;
                int cnt = c.Counts[slot];
                if (cnt <= 0)
                {
                    if (reassignArena)
                    {
                        c.GpuOffset[slot] = -1;
                        c.GpuCap[slot] = 0;
                    }
                    continue;
                }
                int copyCnt = Mathf.Min(cnt, maxInst - written);
                if (copyCnt <= 0)
                {
                    if (reassignArena)
                    {
                        c.GpuOffset[slot] = -1;
                        c.GpuCap[slot] = 0;
                        continue;
                    }
                    break;
                }
                Buffer.BlockCopy(c.Buckets[slot], 0, _bucketUploadScratch, written * 32, copyCnt * 32);
                if (reassignArena)
                {
                    c.GpuOffset[slot] = written;
                    c.GpuCap[slot] = copyCnt;
                }
                written += copyCnt;
            }
            if (reassignArena)
            {
                _arenas[slot].HighWater = written;
                _arenas[slot].LiveCount = written;
            }
            return written;
        }

        private void ReleaseChunkDetailCache(long chunkKey)
        {
            if (_chunkDetails.TryGetValue(chunkKey, out ChunkDetailCache c))
            {
                for (int s = 0; s < ChunkDetailSlotCount; s++)
                {
                    int cnt = c.Counts[s];
                    if (cnt > 0)
                    {
                        _arenas[s].LiveCount -= cnt;
                        if (_arenas[s].LiveCount < 0) _arenas[s].LiveCount = 0;
                    }
                    int off = c.GpuOffset[s];
                    int cap = c.GpuCap[s];
                    if (off >= 0 && cap > 0)
                    {
                        QueueZeroAndFree(s, off, cap);
                    }
                }
                _chunkDetails.Remove(chunkKey);
                c.ClearCounts();
                c.ResetGpuSlots();
                _chunkDetailPool.Push(c);
            }
        }

        private void ReleaseAllDetailCaches()
        {
            foreach (var kv in _chunkDetails)
            {
                kv.Value.ClearCounts();
                kv.Value.ResetGpuSlots();
                _chunkDetailPool.Push(kv.Value);
            }
            _chunkDetails.Clear();
            _pendingPatches.Clear();
            for (int s = 0; s < ChunkDetailSlotCount; s++) _arenas[s].Reset();
            _activePropCircles.Clear();
            _dirtyBucketMask = AllBucketsMask;
            _hasLastRuinWindow = false;
            _hasWindowLandmarkSig = false;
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
            _rendererScanScratch.Clear();
            _suspendedRenderers.Clear();
            _flatMeshHiddenRenderers.Clear();
            ReleaseAllDetailCaches();
            _detailEmitter.Dispose();
            _propAccumulator.Dispose();
            _inflightBuildSlots.Clear();
            _buildRing.Dispose();
            _farHorizonBatch?.Dispose();
            _farRingRenderer?.Dispose();
            _aquaticStreamer?.Dispose();
            _aquaticStreamer = null;
            if (_ambientWindFxGo != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_ambientWindFxGo);
                else UnityEngine.Object.DestroyImmediate(_ambientWindFxGo);
                _ambientWindFxGo = null;
                _ambientWindFx = null;
            }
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
