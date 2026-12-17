using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign;
using GameLogic.Campaign.Grid;
using UnityEngine;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 热更表现调度器：
    /// - 按镜头位置驱动 3 级 Chunk LOD（0..2=LOD0, 3..5=LOD1, >=6=LOD2）；
    /// - 按每帧集成预算分帧构建网格与 34x34 控制图并上传；
    /// - 同步 6 时刻太阳角与跨生态 2s 平滑氛围过渡；
    /// - 支持正式战役的实时逻辑区块（地形改造/污染/探索迷雾/建筑占位）零 GC 融合同步。
    /// </summary>
    public sealed class TerrainV6WorldPresenter : IDisposable
    {
        public const int MaxIntegratePerFrame = 4;
        public const int MaxCampaignIntegratePerFrame = 6;

        private readonly PlanetRuntimeContext _context;
        private readonly TerrainV6ChunkRenderer _renderer;
        private readonly TerrainV6AtmosphereDriver _atmosphere = new TerrainV6AtmosphereDriver();
        private readonly Dictionary<long, byte> _loadedLods = new Dictionary<long, byte>();
        private readonly Dictionary<long, int> _loadedStamps = new Dictionary<long, int>();
        private readonly List<long> _toRemove = new List<long>();
        private readonly List<ChunkCoord> _pendingBuild = new List<ChunkCoord>();
        private readonly TerrainV6PropAccumulator _propAccumulator = new TerrainV6PropAccumulator(1024);
        private readonly byte[] _propPackedBuffer = new byte[TerrainV6ChunkRenderer.MaxIndirectInstances * 32];

        // 战役同步零 GC 复用缓冲
        private readonly byte[] _mergedTerrain = new byte[TerrainV6Const.ChunkCells];
        private readonly ChunkSemanticCell[] _mergedSemantic = new ChunkSemanticCell[TerrainV6Const.ChunkCells];
        private readonly byte[] _mergedTerrain34 = new byte[TerrainV6Const.ControlCells];
        private readonly ChunkSemanticCell[] _mergedSemantic34 = new ChunkSemanticCell[TerrainV6Const.ControlCells];
        private readonly byte[] _mergedTerrain36 = new byte[TerrainV6Const.MeshHaloCells];
        private readonly ChunkSemanticCell[] _mergedSemantic36 = new ChunkSemanticCell[TerrainV6Const.MeshHaloCells];
        private readonly Color32[] _mergedControl34 = new Color32[TerrainV6Const.ControlCells];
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
        public PlanetRuntimeContext Context => _context;
        public int ActiveChunkCount => _renderer.ActiveChunkCount;
        public int WindowChunkX { get; private set; }
        public int WindowChunkY { get; private set; }
        public int WindowRadius { get; private set; }

        public TerrainV6WorldPresenter(PlanetRuntimeContext context, Transform parent, int controlPoolCapacity = TerrainV6ControlTexPool.DefaultSliceCapacity)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _renderer = new TerrainV6ChunkRenderer(parent, controlPoolCapacity);

            _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
            _lastRevision = _context.Revision;
            _lastWhiteTide = _context.WhiteTideActivated;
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

            if (_lastRevision != _context.Revision || _lastWhiteTide != _context.WhiteTideActivated)
            {
                _loadedLods.Clear();
                _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
                _lastRevision = _context.Revision;
                _lastWhiteTide = _context.WhiteTideActivated;
            }

            int focusWx = Mathf.FloorToInt(focusWorldPos.x);
            int focusWz = Mathf.FloorToInt(focusWorldPos.z);
            int focusCx = TerrainV6Math.FloorDiv(focusWx, TerrainV6Const.ChunkSize);
            int focusCy = TerrainV6Math.FloorDiv(focusWz, TerrainV6Const.ChunkSize);
            int radius = Mathf.Clamp(viewRadiusChunks, 1, 10);

            if (_context.Source.SampleSemantic(focusWx, focusWz, out _, out ChunkSemanticCell centerSem))
            {
                _atmosphere.Update(_context.VisualTheme.Atmosphere, _context.VisualTheme, centerSem.BiomeId, normalizedTimeOfDay01, deltaTime, directionalSun);
            }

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
                _loadedLods.Remove(_toRemove[i]);
                _renderer.ReleaseSlot(_toRemove[i]);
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
                    byte targetLod = cheb <= 2 ? (byte)TerrainV6LodLevel.Lod0_Full32
                        : (cheb <= 5 ? (byte)TerrainV6LodLevel.Lod1_Half16 : (byte)TerrainV6LodLevel.Lod2_Coarse8);

                    long key = TerrainV6Math.PackChunkKey(cx, cy);
                    if (!_loadedLods.TryGetValue(key, out byte loadedLod) || loadedLod != targetLod)
                    {
                        _pendingBuild.Add(new ChunkCoord { X = cx, Y = cy, Lod = targetLod, DistSq = dx * dx + dy * dy });
                    }
                }
            }
            _pendingBuild.Sort((a, b) => a.DistSq.CompareTo(b.DistSq));

            int budget = buildAllImmediate ? _pendingBuild.Count : Mathf.Min(_pendingBuild.Count, MaxIntegratePerFrame);
            bool anyUpdated = false;
            for (int i = 0; i < budget; i++)
            {
                ChunkCoord cc = _pendingBuild[i];
                long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
                TerrainV6GridSource.ChunkData chunkData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);

                var slot = _renderer.AcquireOrUpdateSlot(key, cc.X, cc.Y, cc.Lod, chunkData.ControlPixels34, out Mesh gMesh, out Mesh wMesh);
                FillHalo36And34(cc.X, cc.Y, chunkData.Terrain, chunkData.Semantic, null);
                TerrainV6MeshBuilder.BuildChunkTerrainMeshWithHalo36(cc.X, cc.Y, _mergedTerrain36, _mergedSemantic36, (TerrainV6LodLevel)cc.Lod, gMesh, controlSlice: slot.ControlSlice, planetId: _context.PlanetId);
                bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, (TerrainV6LodLevel)cc.Lod, wMesh);
                _renderer.SetSlotWaterVisible(slot, hasWater);

                _loadedLods[key] = cc.Lod;
                anyUpdated = true;
            }

            // 3. 若有更新且主题提供了实体散点网格，汇总近景 LOD0/LOD1 实例并上传 GPU 间接缓冲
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

            if (_lastRevision != _context.Revision || _lastWhiteTide != whiteTideRevealed)
            {
                _loadedLods.Clear();
                _loadedStamps.Clear();
                _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, whiteTideRevealed);
                _lastRevision = _context.Revision;
                _lastWhiteTide = whiteTideRevealed;
            }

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

            if (_context.Source.SampleSemantic(focus.X, focus.Y, out _, out ChunkSemanticCell centerSem))
            {
                _atmosphere.Update(_context.VisualTheme.Atmosphere, _context.VisualTheme, centerSem.BiomeId, normalizedTimeOfDay01, deltaTime, directionalSun);
            }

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
                    byte targetLod = cheb <= 2 ? (byte)TerrainV6LodLevel.Lod0_Full32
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

            int budget = buildAllImmediate ? _pendingBuild.Count : Mathf.Min(_pendingBuild.Count, MaxCampaignIntegratePerFrame);
            for (int i = 0; i < budget; i++)
            {
                ChunkCoord cc = _pendingBuild[i];
                long key = TerrainV6Math.PackChunkKey(cc.X, cc.Y);
                TerrainV6GridSource.ChunkData baseData = _context.Source.GetOrGenerateChunk(cc.X, cc.Y);
                HomeGridMap.Chunk logicChunk = map.TryGetLoaded(cc.X, cc.Y);

                MergeCampaignChunkData(baseData, logicChunk, map, cc.X, cc.Y, pollutionView);
                FillHalo36And34(cc.X, cc.Y, _mergedTerrain, _mergedSemantic, map);

                var slot = _renderer.AcquireOrUpdateSlot(key, cc.X, cc.Y, cc.Lod, _mergedControl34, out Mesh gMesh, out Mesh wMesh);
                TerrainV6MeshBuilder.BuildChunkTerrainMeshWithHalo36(cc.X, cc.Y, _mergedTerrain36, _mergedSemantic36, (TerrainV6LodLevel)cc.Lod, gMesh, controlSlice: slot.ControlSlice, planetId: _context.PlanetId);
                bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(_mergedTerrain34, (TerrainV6LodLevel)cc.Lod, wMesh);
                _renderer.SetSlotWaterVisible(slot, hasWater);
                BuildAndAttachSlotRocks(slot, cc.X, cc.Y, (TerrainV6LodLevel)cc.Lod, _mergedTerrain, _mergedSemantic, logicChunk);

                _loadedLods[key] = cc.Lod;
                _loadedStamps[key] = cc.Stamp;
            }

            _renderer.DrawInstancedRocks();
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
                    byte bByte = (byte)((haz & 3) | ((tactical4 & 15) << 4));
                    _mergedControl34[ctrlIdx] = new Color32(rByte, gByte, bByte, fogByte);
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

            for (int hy = 0; hy < Halo36; hy++)
            {
                int gy = hy - Margin36;
                int dstRow36 = hy * Halo36;
                bool inY34 = gy >= -1 && gy <= CS;
                int dstRow34 = inY34 ? (gy + 1) * Halo34 : -1;

                for (int hx = 0; hx < Halo36; hx++)
                {
                    int gx = hx - Margin36;
                    byte code;
                    ChunkSemanticCell sem;
                    if (gx >= 0 && gx < CS && gy >= 0 && gy < CS)
                    {
                        int cIdx = gy * CS + gx;
                        code = centerTerrain[cIdx];
                        sem = centerSemantic[cIdx];
                    }
                    else
                    {
                        SampleHaloCell(chunkX, chunkY, gx, gy, map, centerTerrain, centerSemantic, out code, out sem);
                    }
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
        }

        private void SampleHaloCell(
            int chunkX,
            int chunkY,
            int localX,
            int localY,
            HomeGridMap map,
            byte[] centerTerrain,
            ChunkSemanticCell[] centerSemantic,
            out byte code,
            out ChunkSemanticCell sem)
        {
            const int CS = TerrainV6Const.ChunkSize;
            int ncx = chunkX + (localX < 0 ? -1 : (localX >= CS ? 1 : 0));
            int ncy = chunkY + (localY < 0 ? -1 : (localY >= CS ? 1 : 0));
            int nlx = localX < 0 ? CS - 1 : (localX >= CS ? 0 : localX);
            int nly = localY < 0 ? CS - 1 : (localY >= CS ? 0 : localY);

            if (!_context.Source.ChunkExists(ncx, ncy, CS))
            {
                int cx = Mathf.Clamp(localX, 0, CS - 1);
                int cy = Mathf.Clamp(localY, 0, CS - 1);
                int cIdx = cy * CS + cx;
                code = centerTerrain[cIdx];
                sem = centerSemantic[cIdx];
                return;
            }

            TerrainV6GridSource.ChunkData nBase = _context.Source.GetOrGenerateChunk(ncx, ncy);
            int nIdx = nly * CS + nlx;
            code = nBase.Terrain[nIdx];
            sem = nBase.Semantic[nIdx];
            if (map != null)
            {
                HomeGridMap.Chunk logicN = map.TryGetLoaded(ncx, ncy);
                if (logicN != null)
                {
                    bool isNativeGenV6 = map.TerrainSource is TerrainV6GridSource;
                    byte realCode = logicN.Terrain[nIdx];
                    if (realCode > TerrainCodeV6.MaxCode) realCode = TerrainCodeV6.Buildable;
                    if (!isNativeGenV6 || realCode != code)
                    {
                        sem = NormalizeSemanticTier(ref realCode, sem);
                    }
                    code = realCode;
                }
            }
        }

        public void SetVisualMode(TerrainVisualMode mode)
        {
            if (_context.VisualTheme is TerrainVisualThemeResolver resolver)
            {
                resolver.SetMode(mode);
            }
            _renderer.ApplyVisualTheme(_context.PlanetId, _context.VisualTheme, _context.WhiteTideActivated);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _disposedCount++;
            _loadedLods.Clear();
            _loadedStamps.Clear();
            _propAccumulator.Dispose();
            _renderer.Dispose();
        }
    }
}
