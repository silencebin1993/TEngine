using System;
using System.Collections.Generic;
using BinGames.Sim.Nav;
using BinGames.Sim.WorldGen;
using GameLogic.Campaign.Combat;
using Unity.Mathematics;

namespace GameLogic.Campaign.Nav
{
    /// <summary>
    /// 远征站点（FracturedCity / FoundryOutpost）与室内站点（InteriorSite）的轻量独立寻路适配器。
    /// - 进场一次性由静态障碍（悬崖/水域/实体锚点/驻军据点/废墟桩/室内墙柱）烘焙为少量 32×32 Chunk 推送进独立 NavKernel；
    /// - 支持动态门禁（如 FoundryOutpost CoreGate 解锁后即时移除阻挡并失效受阻路线）；
    /// - 每模拟步推进采纳/失效检查/收集请求/调度批次，与家园 NavService 互不干扰。
    /// </summary>
    public sealed class LocalSiteNavAdapter : IDisposable
    {
        public const int OwnerLocalCombat = 100;
        private const byte TerrainWalkable = 0;
        private const byte TerrainBlockedNatural = 1;
        private const byte TerrainBlockedArtificial = 2;

        public NavKernel Kernel { get; private set; }
        public int ChunkSize { get; }
        public int MinChunkX { get; }
        public int MaxChunkX { get; }
        public int MinChunkY { get; }
        public int MaxChunkY { get; }
        public bool IsDisposed => Kernel == null || Kernel.IsDisposed;

        private readonly int _cellsPerChunk;
        private readonly Dictionary<long, byte[]> _chunkTerrain = new Dictionary<long, byte[]>();
        private readonly int[] _emptyOccupancy;
        private readonly List<float3> _dynamicGateCircles = new List<float3>(4);
        private readonly List<long> _touchedScratch = new List<long>(8);
        private CombatSite _boundSite;
        private long _stepTick;

        public LocalSiteNavAdapter(int minWorldX, int minWorldY, int maxWorldX, int maxWorldY, int chunkSize = 32, int latencySteps = 1)
        {
            ChunkSize = Math.Max(8, chunkSize);
            _cellsPerChunk = ChunkSize * ChunkSize;
            _emptyOccupancy = new int[_cellsPerChunk];

            MinChunkX = NavGridOps.FloorDiv(minWorldX, ChunkSize);
            MaxChunkX = NavGridOps.FloorDiv(maxWorldX, ChunkSize);
            MinChunkY = NavGridOps.FloorDiv(minWorldY, ChunkSize);
            MaxChunkY = NavGridOps.FloorDiv(maxWorldY, ChunkSize);

            var navTable = new ushort[256];
            for (int i = 0; i < 256; i++) navTable[i] = NavConst.Solid;
            // 陆地可走（阻挡 Naval）
            navTable[TerrainWalkable] = (ushort)((1 << NavConst.CostShift) | (1 << NavConst.ClassNaval));
            // 自然障碍（悬崖/水域/大石）
            navTable[TerrainBlockedNatural] = (ushort)((1 << NavConst.CostShift) | NavConst.BlockAll | NavConst.FlagNaturalObstacle);
            // 人造障碍（据点/废墟/墙体/门）
            navTable[TerrainBlockedArtificial] = (ushort)((1 << NavConst.CostShift) | NavConst.BlockAll);

            var cfg = NavConfig.Default;
            cfg.ChunkSize = ChunkSize;
            cfg.LatencySteps = Math.Max(1, latencySteps);
            cfg.BatchMaxRequests = 32;
            cfg.BatchDistanceBudget = 2000;
            cfg.SearchMarginChunks = 2;
            cfg.MaxExpansions = 8000;
            cfg.GoalSearchRadius = 5;
            cfg.StartSearchRadius = 5;
            cfg.SmoothLookahead = 32;
            cfg.CoordLimit = Math.Max(Math.Max(Math.Abs(minWorldX), Math.Abs(maxWorldX)),
                                      Math.Max(Math.Abs(minWorldY), Math.Abs(maxWorldY))) + ChunkSize;

            Kernel = new NavKernel(cfg, navTable, hasGen: false, default(WorldGenParams), null, null);
        }

        /// <summary>
        /// 烘焙静态阻挡（AABB 与圆）到局部 Chunk 格网，并绑定到 <paramref name="site"/>。
        /// 传 <paramref name="clearPoints"/> 保护出生/出口等净空区不被误封（半径内格强制保持可走）。
        /// </summary>
        public void BakeAndBind(
            CombatSite site,
            IReadOnlyList<float4> staticBlockers,
            IReadOnlyList<float3> extraNaturalCircles = null,
            IReadOnlyList<float3> clearPoints = null)
        {
            if (IsDisposed) return;
            _boundSite = site;
            _chunkTerrain.Clear();

            for (int cy = MinChunkY; cy <= MaxChunkY; cy++)
            {
                for (int cx = MinChunkX; cx <= MaxChunkX; cx++)
                {
                    _chunkTerrain[NavGridOps.Key(cx, cy)] = new byte[_cellsPerChunk];
                }
            }

            if (extraNaturalCircles != null)
            {
                for (int i = 0; i < extraNaturalCircles.Count; i++)
                {
                    float3 c = extraNaturalCircles[i];
                    if (c.z > 0.01f)
                    {
                        RasterizeCircle(c.x, c.y, c.z, TerrainBlockedNatural);
                    }
                }
            }

            if (staticBlockers != null)
            {
                for (int i = 0; i < staticBlockers.Count; i++)
                {
                    float4 b = staticBlockers[i];
                    if (b.w > 0f)
                    {
                        RasterizeAabb(b.x, b.y, b.z, b.w, TerrainBlockedArtificial);
                    }
                    else if (b.z > 0.01f)
                    {
                        RasterizeCircle(b.x, b.y, b.z, TerrainBlockedArtificial);
                    }
                }
            }

            if (clearPoints != null)
            {
                for (int i = 0; i < clearPoints.Count; i++)
                {
                    float3 cp = clearPoints[i];
                    if (cp.z > 0.01f)
                    {
                        RasterizeCircle(cp.x, cp.y, cp.z, TerrainWalkable);
                    }
                }
            }

            foreach (var kv in _chunkTerrain)
            {
                NavGridOps.Unkey(kv.Key, out int cx, out int cy);
                Kernel.PushChunk(cx, cy, kv.Value, _emptyOccupancy, null, 0, asChange: false);
            }

            site?.BindNav(Kernel);
        }

        /// <summary>动态门禁开关（如铸造前哨 CoreGate）：解锁后即时移出寻路阻挡并失效旧路线。</summary>
        public void SetDynamicGateBlocked(float centerX, float centerY, float radius, bool blocked)
        {
            if (IsDisposed) return;
            _dynamicGateCircles.Clear();
            if (blocked && radius > 0.01f)
            {
                _dynamicGateCircles.Add(new float3(centerX, centerY, radius));
            }
            Kernel.SetStaticCircleBlocks(_dynamicGateCircles, _touchedScratch);
            for (int i = 0; i < _touchedScratch.Count; i++)
            {
                long key = _touchedScratch[i];
                if (_chunkTerrain.TryGetValue(key, out byte[] terrain))
                {
                    NavGridOps.Unkey(key, out int cx, out int cy);
                    Kernel.PushChunk(cx, cy, terrain, _emptyOccupancy, null, 0, asChange: true);
                }
            }
            _touchedScratch.Clear();
            if (_boundSite != null && !_boundSite.IsDisposed && Kernel.ChangedCount > 0)
            {
                _boundSite.InvalidateBlockedRoutes();
                Kernel.ClearChanged();
            }
        }

        /// <summary>更新横向封锁线门禁（如 CoreGateUnlocked==false 时封锁整条 Y 线防止绕门）。</summary>
        public void SetHorizontalGateBand(float minX, float maxX, float centerY, float halfThickness, bool blocked)
        {
            if (IsDisposed) return;
            _dynamicGateCircles.Clear();
            if (blocked && maxX > minX)
            {
                float r = Math.Max(0.8f, halfThickness);
                float step = Math.Max(0.9f, r * 1.1f);
                for (float x = minX; x <= maxX + 0.01f; x += step)
                {
                    _dynamicGateCircles.Add(new float3(Math.Min(x, maxX), centerY, r));
                }
            }
            Kernel.SetStaticCircleBlocks(_dynamicGateCircles, _touchedScratch);
            for (int i = 0; i < _touchedScratch.Count; i++)
            {
                long key = _touchedScratch[i];
                if (_chunkTerrain.TryGetValue(key, out byte[] terrain))
                {
                    NavGridOps.Unkey(key, out int cx, out int cy);
                    Kernel.PushChunk(cx, cy, terrain, _emptyOccupancy, null, 0, asChange: true);
                }
            }
            _touchedScratch.Clear();
            if (_boundSite != null && !_boundSite.IsDisposed && Kernel.ChangedCount > 0)
            {
                _boundSite.InvalidateBlockedRoutes();
                Kernel.ClearChanged();
            }
        }

        /// <summary>每模拟步调用（置于 CombatSite.Step 之前）：采纳已完成批次、失效被挡路线、收集新请求并调度。</summary>
        public void Step(CombatSite site)
        {
            if (IsDisposed || site == null || site.IsDisposed) return;
            _boundSite = site;
            _stepTick++;

            if (Kernel.IsDue(_stepTick))
            {
                Kernel.BeginAdoption();
                site.DeliverRoutes(Kernel, OwnerLocalCombat);
                Kernel.EndAdoption();
            }
            if (Kernel.ChangedCount > 0)
            {
                site.InvalidateBlockedRoutes();
                Kernel.ClearChanged();
            }
            site.CollectNavRequests(Kernel, OwnerLocalCombat, _stepTick);
            Kernel.TrySchedule(_stepTick);
        }

        private void RasterizeCircle(float cxWorld, float cyWorld, float radius, byte code)
        {
            // 对阻挡格略收紧 0.05m 以防 1m 栅格过膨胀堵死邻近通道，但保持核心完全密封
            float r = code == TerrainWalkable ? radius : Math.Max(0.45f, radius - 0.05f);
            float r2 = r * r;
            int x0 = (int)Math.Floor(cxWorld - r);
            int x1 = (int)Math.Ceiling(cxWorld + r);
            int y0 = (int)Math.Floor(cyWorld - r);
            int y1 = (int)Math.Ceiling(cyWorld + r);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    float dx = x - cxWorld;
                    float dy = y - cyWorld;
                    if (dx * dx + dy * dy > r2) continue;
                    SetCell(x, y, code);
                }
            }
        }

        private void RasterizeAabb(float cxWorld, float cyWorld, float hx, float hy, byte code)
        {
            int x0 = (int)Math.Floor(cxWorld - hx);
            int x1 = (int)Math.Ceiling(cxWorld + hx);
            int y0 = (int)Math.Floor(cyWorld - hy);
            int y1 = (int)Math.Ceiling(cyWorld + hy);
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    SetCell(x, y, code);
                }
            }
        }

        private void SetCell(int x, int y, byte code)
        {
            int cx = NavGridOps.FloorDiv(x, ChunkSize);
            int cy = NavGridOps.FloorDiv(y, ChunkSize);
            if (!_chunkTerrain.TryGetValue(NavGridOps.Key(cx, cy), out byte[] terrain)) return;
            int lx = x - cx * ChunkSize;
            int ly = y - cy * ChunkSize;
            int idx = ly * ChunkSize + lx;
            if (code == TerrainWalkable)
            {
                terrain[idx] = TerrainWalkable;
            }
            else if (code > terrain[idx])
            {
                terrain[idx] = code;
            }
        }

        public void Dispose()
        {
            if (_boundSite != null && !_boundSite.IsDisposed)
            {
                _boundSite.UnbindNav();
            }
            _boundSite = null;
            Kernel?.Dispose();
            Kernel = null;
            _chunkTerrain.Clear();
            _dynamicGateCircles.Clear();
            _touchedScratch.Clear();
        }
    }
}
