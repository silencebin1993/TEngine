using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 热更表现调度器：
    /// - 按镜头位置驱动 3 级 Chunk LOD（0..2=LOD0, 3..5=LOD1, >=6=LOD2）；
    /// - 按每帧集成预算分帧构建网格与 34x34 控制图并上传；
    /// - 同步 6 时刻太阳角与跨生态 2s 平滑氛围过渡。
    /// </summary>
    public sealed class TerrainV6WorldPresenter : IDisposable
    {
        public const int MaxIntegratePerFrame = 4;

        private readonly PlanetRuntimeContext _context;
        private readonly TerrainV6ChunkRenderer _renderer;
        private readonly TerrainV6AtmosphereDriver _atmosphere = new TerrainV6AtmosphereDriver();
        private readonly Dictionary<long, byte> _loadedLods = new Dictionary<long, byte>();
        private readonly List<long> _toRemove = new List<long>();
        private readonly List<ChunkCoord> _pendingBuild = new List<ChunkCoord>();
        private readonly TerrainV6PropAccumulator _propAccumulator = new TerrainV6PropAccumulator(1024);
        private readonly byte[] _propPackedBuffer = new byte[TerrainV6ChunkRenderer.MaxIndirectInstances * 32];
        private int _lastRevision = -1;
        private bool _lastWhiteTide;
        private bool _disposed;

        private struct ChunkCoord
        {
            public int X;
            public int Y;
            public byte Lod;
            public int DistSq;
        }

        public TerrainV6ChunkRenderer Renderer => _renderer;
        public TerrainV6AtmosphereDriver Atmosphere => _atmosphere;
        public PlanetRuntimeContext Context => _context;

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
                TerrainV6MeshBuilder.BuildChunkTerrainMesh(chunkData.Terrain, chunkData.Semantic, (TerrainV6LodLevel)cc.Lod, gMesh);
                bool hasWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(chunkData.Terrain, (TerrainV6LodLevel)cc.Lod, wMesh);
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
            _loadedLods.Clear();
            _propAccumulator.Dispose();
            _renderer.Dispose();
        }
    }
}
