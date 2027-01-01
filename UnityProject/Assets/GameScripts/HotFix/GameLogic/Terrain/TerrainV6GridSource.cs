using System;
using System.Collections.Generic;
using BinGames.Sim.Nav;
using BinGames.Sim.TerrainGenV6;
using GameLogic.Campaign.Grid;
using UnityEngine;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 对既有 IGridTerrainSource 的解耦实现（SourceId = "worldgen-v6"）。
    /// 不修改旧 WorldTerrainSource / WorldGenMath，保证 v1~v5 零回归风险；同时向上提供 4B 语义层与 34x34 控制图数据。
    /// </summary>
    public sealed class TerrainV6GridSource : IGridTerrainSource, IDisposable
    {
        public const string Id = "worldgen-v6";

        public sealed class ChunkData
        {
            public readonly byte[] Terrain = new byte[TerrainV6Const.ChunkCells];
            public readonly byte[] Hazard = new byte[TerrainV6Const.ChunkCells];
            public readonly ChunkSemanticCell[] Semantic = new ChunkSemanticCell[TerrainV6Const.ChunkCells];
            public readonly Color32[] ControlPixels34 = new Color32[TerrainV6Const.ControlCells];
            public readonly Color32[] BlendPixels34 = new Color32[TerrainV6Const.ControlCells];
        }

        private readonly CompiledPlanetGenData _planetData;
        private readonly TerrainV6MacroPlan _plan;
        private readonly TerrainV6Kernel _kernel;
        private TerrainV6StaticObstacleBaker _obstacleBaker;
        private readonly Dictionary<long, ChunkData> _cache = new Dictionary<long, ChunkData>();
        private readonly Dictionary<long, TerrainV6StaticChunkObstacles> _obstacleCache = new Dictionary<long, TerrainV6StaticChunkObstacles>();
        private readonly Stack<TerrainV6StaticChunkObstacles> _obstaclePool = new Stack<TerrainV6StaticChunkObstacles>(64);
        private int _obstacleEcoVersion = int.MinValue;
        private int _landmarkTemplateRevision;
        private readonly Stack<ChunkData> _chunkDataPool = new Stack<ChunkData>(64);
        private readonly Dictionary<long, int> _inflightSlots = new Dictionary<long, int>(TerrainV6Const.JobRingSlots);
        private readonly List<long> _completedKeysScratch = new List<long>(TerrainV6Const.JobRingSlots);
        private bool _hasLastScan;
        private int _lastScanCx;
        private int _lastScanCy;
        private int _seqRowStreak;
        private int _seqRowDir = 1;
        private bool _gridScanActive;
        private bool _disposed;

        private const int SpeculativeRowLookahead = 4;

        public string SourceId => Id;
        public string SourceKey { get; }
        public TerrainV6MacroPlan Plan => _plan;
        public CompiledPlanetGenData PlanetData => _planetData;
        public int InFlightCount => _inflightSlots.Count;
        public int MaxInFlight => _kernel.SlotCapacity;

        public TerrainV6GridSource(CompiledPlanetGenData planetData)
        {
            _planetData = planetData ?? throw new ArgumentNullException(nameof(planetData));
            _plan = TerrainV6MacroPlanner.Build(_planetData.Config, _planetData.Biomes, _planetData.Passes);
            _kernel = new TerrainV6Kernel(TerrainV6Const.JobRingSlots);
            SourceKey = $"{Id}|{_planetData.PlanetId}|{_planetData.Config.WorldSeed}|{_planetData.Config.GenVersion}|{_planetData.PipelineId}";
        }

        public bool ChunkExists(int chunkX, int chunkY, int size)
        {
            if (_disposed || size != TerrainV6Const.ChunkSize) return false;
            int maxChunks = _planetData.Config.CoordLimit / size;
            return chunkX >= -maxChunks && chunkX <= maxChunks && chunkY >= -maxChunks && chunkY <= maxChunks;
        }

        /// <summary>只读检查指定区块是否已在主线程缓存就绪（零阻塞、不触发生成）。</summary>
        public bool IsChunkCached(int chunkX, int chunkY)
        {
            if (_disposed) return false;
            return _cache.ContainsKey(TerrainV6Math.PackChunkKey(chunkX, chunkY));
        }

        /// <summary>只读获取已缓存区块（零阻塞、不触发生成）。</summary>
        public bool TryGetCachedChunk(int chunkX, int chunkY, out ChunkData data)
        {
            if (_disposed)
            {
                data = null;
                return false;
            }
            return _cache.TryGetValue(TerrainV6Math.PackChunkKey(chunkX, chunkY), out data);
        }

        /// <summary>异步将缺失区块排入 Burst Job Ring 工作线程预生成（不阻塞主线程）。</summary>
        public bool TryPrefetchChunk(int chunkX, int chunkY)
        {
            if (_disposed || !ChunkExists(chunkX, chunkY, TerrainV6Const.ChunkSize)) return false;
            long key = TerrainV6Math.PackChunkKey(chunkX, chunkY);
            if (_cache.ContainsKey(key) || _inflightSlots.ContainsKey(key)) return false;

            if (_inflightSlots.Count >= _kernel.SlotCapacity)
            {
                PollCompletedPrefetches();
                if (_inflightSlots.Count >= _kernel.SlotCapacity) return false;
            }

            int slot = _kernel.TryScheduleChunk(_plan, chunkX, chunkY);
            if (slot < 0) return false;
            _inflightSlots[key] = slot;
            return true;
        }

        /// <summary>立即唤醒工作线程执行所有已排队的异步预生成任务。</summary>
        public void KickPrefetch()
        {
            if (_disposed || _inflightSlots.Count == 0) return;
            _kernel.KickBatch();
        }

        /// <summary>零阻塞采纳所有已在工作线程完成的区块数据到主线程缓存。</summary>
        public int PollCompletedPrefetches(int maxAdopt = int.MaxValue)
        {
            if (_disposed || _inflightSlots.Count == 0 || maxAdopt <= 0) return 0;
            _completedKeysScratch.Clear();
            foreach (var kv in _inflightSlots)
            {
                if (_kernel.IsSlotCompleted(kv.Value))
                {
                    _completedKeysScratch.Add(kv.Key);
                    if (_completedKeysScratch.Count >= maxAdopt) break;
                }
            }
            for (int i = 0; i < _completedKeysScratch.Count; i++)
            {
                long key = _completedKeysScratch[i];
                if (_inflightSlots.TryGetValue(key, out int slot))
                {
                    _inflightSlots.Remove(key);
                    AdoptSlotIntoCache(key, slot);
                }
            }
            return _completedKeysScratch.Count;
        }

        /// <summary>同步批量并行预热指定区块清单（供 buildAllImmediate=true 或大窗口初始化利用多核工作线程加速）。</summary>
        public void PrewarmChunksParallel(IReadOnlyList<long> chunkKeys)
        {
            if (_disposed || chunkKeys == null || chunkKeys.Count == 0) return;
            PollCompletedPrefetches();

            int cap = _kernel.SlotCapacity;
            for (int i = 0; i < chunkKeys.Count; i++)
            {
                long key = chunkKeys[i];
                if (_cache.ContainsKey(key) || _inflightSlots.ContainsKey(key)) continue;

                int cx = (int)(key >> 32);
                int cy = (int)key;
                if (!ChunkExists(cx, cy, TerrainV6Const.ChunkSize)) continue;

                while (_inflightSlots.Count >= cap)
                {
                    if (PollCompletedPrefetches() == 0)
                    {
                        _kernel.KickBatch();
                        CompleteOneInFlightSlot();
                    }
                }

                int slot = _kernel.TryScheduleChunk(_plan, cx, cy);
                if (slot >= 0)
                {
                    _inflightSlots[key] = slot;
                    if (_inflightSlots.Count >= cap) _kernel.KickBatch();
                }
            }

            if (_inflightSlots.Count > 0)
            {
                _kernel.KickBatch();
                for (int i = 0; i < chunkKeys.Count; i++)
                {
                    long key = chunkKeys[i];
                    if (_inflightSlots.TryGetValue(key, out int slot))
                    {
                        _inflightSlots.Remove(key);
                        AdoptSlotIntoCache(key, slot);
                    }
                }
            }
        }

        public ChunkData GetOrGenerateChunk(int chunkX, int chunkY)
        {
            long key = TerrainV6Math.PackChunkKey(chunkX, chunkY);
            if (_cache.TryGetValue(key, out ChunkData existing))
            {
                return existing;
            }

            if (_inflightSlots.TryGetValue(key, out int inflightSlot))
            {
                _inflightSlots.Remove(key);
                UpdateSequentialScanTracker(chunkX, chunkY);
                if (_gridScanActive)
                {
                    ScheduleSpeculativeRowLookahead(chunkX, chunkY);
                }
                return AdoptSlotIntoCache(key, inflightSlot);
            }

            UpdateSequentialScanTracker(chunkX, chunkY);
            if (_gridScanActive)
            {
                ScheduleSpeculativeRowLookahead(chunkX, chunkY);
            }

            var data = RentChunkData();
            _kernel.GenerateChunkImmediate(_plan, chunkX, chunkY, data.Terrain, data.Hazard, data.Semantic, data.ControlPixels34, data.BlendPixels34);
            _cache[key] = data;
            return data;
        }

        private ChunkData RentChunkData()
        {
            return _chunkDataPool.Count > 0 ? _chunkDataPool.Pop() : new ChunkData();
        }

        private ChunkData AdoptSlotIntoCache(long key, int slot)
        {
            var data = RentChunkData();
            _kernel.CompleteSlot(slot, data.Terrain, data.Hazard, data.Semantic, data.ControlPixels34, data.BlendPixels34);
            _cache[key] = data;
            return data;
        }

        private void CompleteOneInFlightSlot()
        {
            long firstKey = 0;
            int firstSlot = -1;
            foreach (var kv in _inflightSlots)
            {
                firstKey = kv.Key;
                firstSlot = kv.Value;
                break;
            }
            if (firstSlot >= 0)
            {
                _inflightSlots.Remove(firstKey);
                AdoptSlotIntoCache(firstKey, firstSlot);
            }
        }

        private void UpdateSequentialScanTracker(int chunkX, int chunkY)
        {
            if (!_hasLastScan)
            {
                _hasLastScan = true;
                _lastScanCx = chunkX;
                _lastScanCy = chunkY;
                _seqRowStreak = 0;
                _gridScanActive = false;
                return;
            }

            int dx = chunkX - _lastScanCx;
            int dy = chunkY - _lastScanCy;
            if (dy == 0 && (dx == 1 || dx == -1))
            {
                if (_seqRowStreak == 0 || dx == _seqRowDir)
                {
                    _seqRowDir = dx;
                    _seqRowStreak++;
                    if (_seqRowStreak >= 2) _gridScanActive = true;
                }
                else
                {
                    _seqRowDir = dx;
                    _seqRowStreak = 1;
                    _gridScanActive = false;
                }
            }
            else if (_gridScanActive && (dy == 1 || dy == -1) &&
                     ((_seqRowDir > 0 && chunkX < _lastScanCx) || (_seqRowDir < 0 && chunkX > _lastScanCx)))
            {
                // 2D 网格行扫描换行（如 NavService.Bind [-4..4]x[-4..4]）：保持并行预取加速
                _seqRowStreak = 2;
            }
            else
            {
                _seqRowStreak = 0;
                _gridScanActive = false;
            }

            _lastScanCx = chunkX;
            _lastScanCy = chunkY;
        }

        private void ScheduleSpeculativeRowLookahead(int chunkX, int chunkY)
        {
            int scheduled = 0;
            for (int step = 1; step <= SpeculativeRowLookahead; step++)
            {
                if (TryPrefetchChunk(chunkX + _seqRowDir * step, chunkY))
                {
                    scheduled++;
                }
            }
            if (scheduled > 0)
            {
                _kernel.KickBatch();
            }
        }

        public void FillChunk(int chunkX, int chunkY, int size, byte[] terrain, byte[] pollution)
        {
            if (size != TerrainV6Const.ChunkSize)
            {
                throw new ArgumentException($"GenV6 requires frozen chunk size {TerrainV6Const.ChunkSize}, got {size}.");
            }
            ChunkData data = GetOrGenerateChunk(chunkX, chunkY);
            if (terrain != null) Array.Copy(data.Terrain, terrain, TerrainV6Const.ChunkCells);
            if (pollution != null) Array.Copy(data.Hazard, pollution, TerrainV6Const.ChunkCells);
        }

        public void Sample(int x, int y, out byte terrain, out byte pollution)
        {
            int cx = TerrainV6Math.FloorDiv(x, TerrainV6Const.ChunkSize);
            int cy = TerrainV6Math.FloorDiv(y, TerrainV6Const.ChunkSize);
            int lx = x - cx * TerrainV6Const.ChunkSize;
            int ly = y - cy * TerrainV6Const.ChunkSize;
            int idx = ly * TerrainV6Const.ChunkSize + lx;
            ChunkData data = GetOrGenerateChunk(cx, cy);
            terrain = data.Terrain[idx];
            pollution = data.Hazard[idx];
        }

        public bool SampleSemantic(int x, int y, out byte terrainCode, out ChunkSemanticCell semantic)
        {
            int cx = TerrainV6Math.FloorDiv(x, TerrainV6Const.ChunkSize);
            int cy = TerrainV6Math.FloorDiv(y, TerrainV6Const.ChunkSize);
            int lx = x - cx * TerrainV6Const.ChunkSize;
            int ly = y - cy * TerrainV6Const.ChunkSize;
            int idx = ly * TerrainV6Const.ChunkSize + lx;
            ChunkData data = GetOrGenerateChunk(cx, cy);
            terrainCode = data.Terrain[idx];
            semantic = data.Semantic[idx];
            return true;
        }

        public int LandmarkTemplateRevision => _landmarkTemplateRevision;

        /// <summary>可选注入与 PlanetArtPack.Landmarks.Entries 同步的废墟印章局部碰撞圆模板（清理旧缓存确保下次查询按新模板重烘）。</summary>
        public void SetLandmarkCircleTemplates(IReadOnlyList<TerrainV6LandmarkCircleTemplate> templates)
        {
            if (_disposed) return;
            _obstacleBaker ??= new TerrainV6StaticObstacleBaker();
            _obstacleBaker.SetLandmarkTemplates(templates);
            _landmarkTemplateRevision++;
            ClearObstacleCache();
        }

        /// <summary>
        /// 获取指定 Chunk 的确定性静态障碍缓存（掩码 + 连续圆），与相机视锥/缩放完全无关。
        /// 首次命中时按需烘焙并缓存；生态参数变化时自动失效重烘。
        /// </summary>
        public bool TryGetChunkObstacles(int chunkX, int chunkY, out byte[] obstacleMask, out Unity.Mathematics.float3[] circles)
        {
            obstacleMask = null;
            circles = null;
            if (_disposed || !ChunkExists(chunkX, chunkY, TerrainV6Const.ChunkSize)) return false;

            int ecoVer = BinGames.Sim.TerrainEcologyKit.TerrainEcologySharedParams.Version;
            if (ecoVer != _obstacleEcoVersion)
            {
                _obstacleEcoVersion = ecoVer;
                ClearObstacleCache();
            }

            long key = TerrainV6Math.PackChunkKey(chunkX, chunkY);
            if (!_obstacleCache.TryGetValue(key, out TerrainV6StaticChunkObstacles obs))
            {
                _obstacleBaker ??= new TerrainV6StaticObstacleBaker();
                ChunkData data = GetOrGenerateChunk(chunkX, chunkY);
                obs = _obstaclePool.Count > 0 ? _obstaclePool.Pop() : new TerrainV6StaticChunkObstacles();
                _obstacleBaker.BakeChunk(_plan, chunkX, chunkY, data.Terrain, data.Hazard, data.Semantic, obs);
                _obstacleCache[key] = obs;
            }
            obstacleMask = obs.ObstacleMask;
            circles = obs.Circles;
            return true;
        }

        public void ClearObstacleCache()
        {
            foreach (var kv in _obstacleCache)
            {
                if (_obstaclePool.Count < 128) _obstaclePool.Push(kv.Value);
            }
            _obstacleCache.Clear();
        }

        public void ClearChunkCache()
        {
            if (!_disposed)
            {
                _kernel.CancelAllInFlight();
            }
            _inflightSlots.Clear();
            foreach (var kv in _cache)
            {
                if (_chunkDataPool.Count < 128) _chunkDataPool.Push(kv.Value);
            }
            _cache.Clear();
            ClearObstacleCache();
            _hasLastScan = false;
            _seqRowStreak = 0;
            _gridScanActive = false;
        }

        /// <summary>生成 256 项 NavGrid 8 类别掩码对照表（0..18 精确对齐 FG17A 矩阵）。</summary>
        public static ushort[] BuildNavTerrainCellTable()
        {
            var table = new ushort[256];
            for (int i = 0; i < 256; i++)
            {
                table[i] = i <= TerrainCodeV6.MaxCode
                    ? TerrainV6NavMeta.GetNavCellEncoding((byte)i)
                    : NavConst.Solid;
            }
            return table;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _inflightSlots.Clear();
            _cache.Clear();
            _chunkDataPool.Clear();
            _obstacleCache.Clear();
            _obstaclePool.Clear();
            _obstacleBaker?.Dispose();
            _obstacleBaker = null;
            _kernel.Dispose();
            _plan.Dispose();
        }
    }
}
