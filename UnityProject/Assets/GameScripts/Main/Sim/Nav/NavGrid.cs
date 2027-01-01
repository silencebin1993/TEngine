using System;
using BinGames.Sim.WorldGen;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace BinGames.Sim.Nav
{
    /// <summary>通行格网的标量（长度 1 的原生数组，作业与托管调用共用）。</summary>
    public struct NavGridScalars
    {
        public WorldGenParams Gen;
        public int HasGen;
        public int RectCount;
        public int ZoneCount;
        public int CoordLimit;
        public long Generated;
    }

    /// <summary>
    /// FG0-ARCH-06：一张表面的通行格网（按区块存，每格一个字节，编码见 <see cref="NavConst"/>）。
    ///
    /// 两份实例：<b>镜像</b>（主线程：战斗内核的碰撞、路线失效检查、放置预览的可达性）与<b>工作副本</b>（只在寻路作业里读写）。
    /// 纯地形区块（没有被修改、没有建筑）不需要热更层推送：缺哪个区块就按（种子, 生成器版本, 世界设置）用世界生成的同一个纯函数
    /// （<see cref="WorldGenMath.Sample"/>）就地生成，结果与格网里的区块逐字节一致（FGR-GEN-002）。
    /// 被修改过或有建筑的区块由热更层推送（<see cref="NavGridOps.ComputeChunkCells"/>），此后以推送的为准。
    /// </summary>
    public struct NavGrid : IDisposable
    {
        public int ChunkSize;
        public int Cells;
        public NativeHashMap<long, int> Slots;
        public NativeList<long> SlotKeys;
        public NativeList<ushort> Cell;
        /// <summary>地形码 → 通行编码（256 项，ushort：低 8 位类别阻挡 + bits 8..11 代价）。</summary>
        public NativeArray<ushort> TerrainCell;
        public NativeArray<WorldGenRect> Rects;
        public NativeArray<WorldGenZone> Zones;
        public NativeArray<NavGridScalars> S;

        public bool IsCreated => Slots.IsCreated;

        public static NavGrid Create(int chunkSize, ushort[] terrainCell, bool hasGen, in WorldGenParams gen, WorldGenRect[] rects, WorldGenZone[] zones,
            int coordLimit, int capacity)
        {
            int n = chunkSize * chunkSize;
            var g = new NavGrid
            {
                ChunkSize = chunkSize,
                Cells = n,
                Slots = new NativeHashMap<long, int>(math.max(16, capacity), Allocator.Persistent),
                SlotKeys = new NativeList<long>(math.max(16, capacity), Allocator.Persistent),
                Cell = new NativeList<ushort>(math.max(16, capacity) * n, Allocator.Persistent),
                TerrainCell = new NativeArray<ushort>(256, Allocator.Persistent),
                Rects = new NativeArray<WorldGenRect>(math.max(1, rects?.Length ?? 0), Allocator.Persistent),
                Zones = new NativeArray<WorldGenZone>(math.max(1, zones?.Length ?? 0), Allocator.Persistent),
                S = new NativeArray<NavGridScalars>(1, Allocator.Persistent),
            };
            for (int i = 0; i < 256; i++)
            {
                g.TerrainCell[i] = terrainCell != null && i < terrainCell.Length ? terrainCell[i] : NavConst.Solid;
            }
            if (rects != null)
            {
                for (int i = 0; i < rects.Length; i++)
                {
                    g.Rects[i] = rects[i];
                }
            }
            if (zones != null)
            {
                for (int i = 0; i < zones.Length; i++)
                {
                    g.Zones[i] = zones[i];
                }
            }
            g.S[0] = new NavGridScalars
            {
                Gen = gen,
                HasGen = hasGen ? 1 : 0,
                RectCount = rects?.Length ?? 0,
                ZoneCount = zones?.Length ?? 0,
                CoordLimit = coordLimit,
            };
            return g;
        }

        public void Dispose()
        {
            if (Slots.IsCreated)
            {
                Slots.Dispose();
            }
            if (SlotKeys.IsCreated)
            {
                SlotKeys.Dispose();
            }
            if (Cell.IsCreated)
            {
                Cell.Dispose();
            }
            if (TerrainCell.IsCreated)
            {
                TerrainCell.Dispose();
            }
            if (Rects.IsCreated)
            {
                Rects.Dispose();
            }
            if (Zones.IsCreated)
            {
                Zones.Dispose();
            }
            if (S.IsCreated)
            {
                S.Dispose();
            }
        }

        public int ChunkCount => SlotKeys.Length;
    }

    /// <summary>通行格网的全部读写（Burst 与托管共用；与 HomeGridMap.Key 同一区块键）。</summary>
    public static class NavGridOps
    {
        public static long Key(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

        public static void Unkey(long key, out int cx, out int cy)
        {
            cx = (int)(key >> 32);
            cy = (int)(uint)key;
        }

        public static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

        public static bool IsBlockedClass(ushort cell, int cls) => (cell & (1 << cls)) != 0;

        public static bool IsNaturalObstacle(ushort cell) => (cell & NavConst.FlagNaturalObstacle) != 0;

        public static int CostOf(ushort cell) => math.max(1, (cell >> NavConst.CostShift) & 0x0F);

        public static bool InWorld(ref NavGrid g, int x, int y)
        {
            int lim = g.S[0].CoordLimit;
            return lim <= 0 || (x >= -lim && x <= lim && y >= -lim && y <= lim);
        }

        /// <summary>区块的槽位；没有时按种子生成（没有生成参数时返回 -1 = 地形未知）。</summary>
        public static int EnsureSlot(ref NavGrid g, int cx, int cy)
        {
            long key = Key(cx, cy);
            if (g.Slots.TryGetValue(key, out int slot))
            {
                return slot;
            }
            NavGridScalars s = g.S[0];
            if (s.HasGen == 0)
            {
                return -1;
            }
            slot = g.SlotKeys.Length;
            g.SlotKeys.Add(key);
            int baseIndex = slot * g.Cells;
            g.Cell.ResizeUninitialized(baseIndex + g.Cells);
            int size = g.ChunkSize;
            int bx = cx * size;
            int by = cy * size;
            for (int ly = 0; ly < size; ly++)
            {
                for (int lx = 0; lx < size; lx++)
                {
                    int x = bx + lx;
                    int y = by + ly;
                    ushort c;
                    if (s.CoordLimit > 0 && (x < -s.CoordLimit || x > s.CoordLimit || y < -s.CoordLimit || y > s.CoordLimit))
                    {
                        c = NavConst.Solid;
                    }
                    else
                    {
                        WorldGenMath.Sample(in s.Gen, x, y, g.Rects, s.RectCount, g.Zones, s.ZoneCount, out byte terrain, out _);
                        c = g.TerrainCell[terrain];
                    }
                    g.Cell[baseIndex + ly * size + lx] = c;
                }
            }
            g.Slots.Add(key, slot);
            s.Generated++;
            g.S[0] = s;
            // 沿岸 1 格潮间浅滩：可通行的陆地格若 8 邻域紧贴纯水域格（可通 ClassNaval 但阻挡 ClassPlayer），放行 ClassNaval，保持内陆干地严格阻挡
            for (int ly = 0; ly < size; ly++)
            {
                for (int lx = 0; lx < size; lx++)
                {
                    int idx = baseIndex + ly * size + lx;
                    ushort c = g.Cell[idx];
                    if (IsBlockedClass(c, NavConst.ClassPlayer) || !IsBlockedClass(c, NavConst.ClassNaval))
                    {
                        continue;
                    }
                    int x = bx + lx;
                    int y = by + ly;
                    bool adjWater = false;
                    for (int dy = -1; dy <= 1 && !adjWater; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                            {
                                continue;
                            }
                            int nx = x + dx;
                            int ny = y + dy;
                            if (s.CoordLimit > 0 && (nx < -s.CoordLimit || nx > s.CoordLimit || ny < -s.CoordLimit || ny > s.CoordLimit))
                            {
                                continue;
                            }
                            int nlx = lx + dx;
                            int nly = ly + dy;
                            ushort nb;
                            if (nlx >= 0 && nlx < size && nly >= 0 && nly < size)
                            {
                                nb = g.Cell[baseIndex + nly * size + nlx];
                            }
                            else
                            {
                                WorldGenMath.Sample(in s.Gen, nx, ny, g.Rects, s.RectCount, g.Zones, s.ZoneCount, out byte nt, out _);
                                nb = g.TerrainCell[nt];
                            }
                            if (!IsBlockedClass(nb, NavConst.ClassNaval) && IsBlockedClass(nb, NavConst.ClassPlayer))
                            {
                                adjWater = true;
                                break;
                            }
                        }
                    }
                    if (adjWater)
                    {
                        g.Cell[idx] = (ushort)(c & ~(1 << NavConst.ClassNaval));
                    }
                }
            }
            return slot;
        }

        public static bool IsKnown(ref NavGrid g, int cx, int cy) => g.Slots.ContainsKey(Key(cx, cy)) || g.S[0].HasGen != 0;

        /// <summary>格子的通行编码（必要时生成区块）。超出世界 / 地形未知 = 完全不能走。</summary>
        public static ushort CellAt(ref NavGrid g, int x, int y)
        {
            if (!InWorld(ref g, x, y))
            {
                return NavConst.Solid;
            }
            int size = g.ChunkSize;
            int cx = FloorDiv(x, size);
            int cy = FloorDiv(y, size);
            int slot = EnsureSlot(ref g, cx, cy);
            if (slot < 0)
            {
                return NavConst.Solid;
            }
            return g.Cell[slot * g.Cells + (y - cy * size) * size + (x - cx * size)];
        }

        public static bool Passable(ref NavGrid g, int x, int y, int cls) => !IsBlockedClass(CellAt(ref g, x, y), cls);

        public static bool Passable(ref NavGrid g, int2 c, int cls) => Passable(ref g, c.x, c.y, cls);

        /// <summary>写入 / 覆盖一个区块（主线程推送或镜像 → 工作副本）。返回内容是否与原来不同（原来没有也算不同）。</summary>
        public static bool SetChunk(ref NavGrid g, long key, NativeArray<ushort> cells, int offset)
        {
            if (!g.Slots.TryGetValue(key, out int slot))
            {
                slot = g.SlotKeys.Length;
                g.SlotKeys.Add(key);
                g.Cell.ResizeUninitialized((slot + 1) * g.Cells);
                g.Slots.Add(key, slot);
                for (int i = 0; i < g.Cells; i++)
                {
                    g.Cell[slot * g.Cells + i] = cells[offset + i];
                }
                return true;
            }
            bool changed = false;
            int b = slot * g.Cells;
            for (int i = 0; i < g.Cells; i++)
            {
                ushort v = cells[offset + i];
                if (g.Cell[b + i] != v)
                {
                    g.Cell[b + i] = v;
                    changed = true;
                }
            }
            return changed;
        }

        /// <summary>从另一份格网复制一个区块（镜像 → 工作副本）。源里没有时什么也不做。</summary>
        public static bool CopyChunk(ref NavGrid from, ref NavGrid to, long key)
        {
            if (!from.Slots.TryGetValue(key, out int src))
            {
                return false;
            }
            return SetChunk(ref to, key, from.Cell.AsArray(), src * from.Cells);
        }

        /// <summary>
        /// 由格网区块的地形层 + 占用层算出通行编码（Burst）：地形码查表；有建筑占地的格子按占用者的挡路位追加（建筑挡住全部类别；
        /// FG06 的闸门只挡敌方，由 <paramref name="occupantBlock"/> 的位区分）。超出世界坐标上限的格子完全不能走。
        /// </summary>
        public static void ComputeChunkCells(NativeArray<ushort> terrainCell, NativeArray<byte> terrain, NativeArray<int> occupancy, NativeArray<byte> occupantBlock,
            int occupantCount, int chunkSize, int cx, int cy, int coordLimit, NativeArray<ushort> outCells)
        {
            ComputeChunkCells(terrainCell, terrain, occupancy, occupantBlock, occupantCount, default, 0, chunkSize, cx, cy, coordLimit, outCells);
        }

        /// <summary>
        /// 由格网区块的地形层 + 占用层 + 可选静态自然/人造摆件掩码算出通行编码（Burst）：
        /// staticPropMask: 0=无, 1=自然石块/树干(带 FlagNaturalObstacle), 2=人造废墟/桥墩/工事(清 FlagNaturalObstacle)。
        /// </summary>
        public static void ComputeChunkCells(NativeArray<ushort> terrainCell, NativeArray<byte> terrain, NativeArray<int> occupancy, NativeArray<byte> occupantBlock,
            int occupantCount, NativeArray<byte> staticPropMask, int hasStaticPropMask, int chunkSize, int cx, int cy, int coordLimit, NativeArray<ushort> outCells)
        {
            int n = chunkSize * chunkSize;
            int bx = cx * chunkSize;
            int by = cy * chunkSize;
            for (int i = 0; i < n; i++)
            {
                int x = bx + i % chunkSize;
                int y = by + i / chunkSize;
                if (coordLimit > 0 && (x < -coordLimit || x > coordLimit || y < -coordLimit || y > coordLimit))
                {
                    outCells[i] = NavConst.Solid;
                    continue;
                }
                ushort c = terrainCell[terrain[i]];
                int occ = occupancy[i];
                if (occ > 0)
                {
                    byte bits = occ <= occupantCount ? occupantBlock[occ - 1] : NavConst.BlockAll;
                    c = (ushort)((c & ~NavConst.FlagNaturalObstacle) | bits);
                }
                else if (hasStaticPropMask != 0 && staticPropMask[i] != 0)
                {
                    // 静态摆件阻挡全部地面类别（Player|Hostile|Amphibious|Climb = 0x0F）
                    const ushort blockGround = 0x0F;
                    if (staticPropMask[i] == 1)
                    {
                        c = (ushort)(c | blockGround | NavConst.FlagNaturalObstacle);
                    }
                    else
                    {
                        c = (ushort)((c & ~NavConst.FlagNaturalObstacle) | NavConst.BlockAll);
                    }
                }
                outCells[i] = c;
            }
            // 沿岸 1 格潮间浅滩：无占用的可行陆地格紧贴无占用的纯水域格时放行 ClassNaval（仅限区块内 8 邻域，纯 Burst 无分配）
            for (int ly = 0; ly < chunkSize; ly++)
            {
                for (int lx = 0; lx < chunkSize; lx++)
                {
                    int i = ly * chunkSize + lx;
                    if (occupancy[i] > 0 || (hasStaticPropMask != 0 && staticPropMask[i] != 0))
                    {
                        continue;
                    }
                    ushort c = outCells[i];
                    if (IsBlockedClass(c, NavConst.ClassPlayer) || !IsBlockedClass(c, NavConst.ClassNaval))
                    {
                        continue;
                    }
                    bool adjWater = false;
                    for (int dy = -1; dy <= 1 && !adjWater; dy++)
                    {
                        int nly = ly + dy;
                        if (nly < 0 || nly >= chunkSize)
                        {
                            continue;
                        }
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0)
                            {
                                continue;
                            }
                            int nlx = lx + dx;
                            if (nlx < 0 || nlx >= chunkSize)
                            {
                                continue;
                            }
                            int ni = nly * chunkSize + nlx;
                            if (occupancy[ni] > 0)
                            {
                                continue;
                            }
                            ushort nb = terrainCell[terrain[ni]];
                            if (!IsBlockedClass(nb, NavConst.ClassNaval) && IsBlockedClass(nb, NavConst.ClassPlayer))
                            {
                                adjWater = true;
                                break;
                            }
                        }
                    }
                    if (adjWater)
                    {
                        outCells[i] = (ushort)(c & ~(1 << NavConst.ClassNaval));
                    }
                }
            }
        }
    }

    /// <summary>主线程推送一个区块时的计算（Burst，Run）。</summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct NavComputeChunkJob : IJob
    {
        [ReadOnly] public NativeArray<ushort> TerrainCell;
        [ReadOnly] public NativeArray<byte> Terrain;
        [ReadOnly] public NativeArray<int> Occupancy;
        [ReadOnly] public NativeArray<byte> OccupantBlock;
        [ReadOnly] public NativeArray<byte> StaticPropMask;
        public int HasStaticPropMask;
        public int OccupantCount;
        public int ChunkSize;
        public int ChunkX;
        public int ChunkY;
        public int CoordLimit;
        public NativeArray<ushort> Out;

        public void Execute()
        {
            NavGridOps.ComputeChunkCells(TerrainCell, Terrain, Occupancy, OccupantBlock, OccupantCount, StaticPropMask, HasStaticPropMask, ChunkSize, ChunkX, ChunkY, CoordLimit, Out);
        }
    }
}
