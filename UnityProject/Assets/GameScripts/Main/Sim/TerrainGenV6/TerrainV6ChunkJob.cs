using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 单次 Burst Job：在 36x36 Halo (Allocator.Temp) 内执行全部 Meso + Micro + 形态学去噪/窄缝修复，
    /// 与区块访问顺序无关（FGR-GEN-002），0 托管 GC，输出 32x32 逻辑+语义层与 34x34 控制图像素。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobGenerateChunkV6 : IJob
    {
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int ChunkX;
        public int ChunkY;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeRuleBlittable> Biomes;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        [WriteOnly] public NativeArray<byte> OutTerrain;
        [WriteOnly] public NativeArray<byte> OutHazard;
        [WriteOnly] public NativeArray<ChunkSemanticCell> OutSemantic;
        [WriteOnly] public NativeArray<Color32> OutControlPixels34; // 34x34 RGBA8 (FilterMode.Point)

        public void Execute()
        {
            const int W = TerrainV6Const.WorkSize; // 36
            const int N = TerrainV6Const.WorkCells; // 1296
            const int Halo = TerrainV6Const.Halo; // 2
            const int CS = TerrainV6Const.ChunkSize; // 32

            var code = new NativeArray<byte>(N, Allocator.Temp);
            var hazard = new NativeArray<byte>(N, Allocator.Temp);
            var biome = new NativeArray<byte>(N, Allocator.Temp);
            var tier = new NativeArray<byte>(N, Allocator.Temp);
            var relief = new NativeArray<byte>(N, Allocator.Temp);
            var flags = new NativeArray<byte>(N, Allocator.Temp);
            var prot = new NativeArray<byte>(N, Allocator.Temp); // bit0=Start, bit1=Road, bit2=Anchor/Arena, bit3=River
            var tempCode = new NativeArray<byte>(N, Allocator.Temp);

            // 收集命中的 4x4 Chunk CSR 空间桶 Zone 索引（通常 0..8 个）
            var localZones = new NativeList<int>(16, Allocator.Temp);
            int minWx = ChunkX * CS - Halo;
            int minWy = ChunkY * CS - Halo;
            int maxWx = minWx + W - 1;
            int maxWy = minWy + W - 1;

            const int bucketSpan = CS * TerrainV6Const.BucketSpanChunks;
            int bx0 = TerrainV6Math.FloorDiv(minWx, bucketSpan);
            int by0 = TerrainV6Math.FloorDiv(minWy, bucketSpan);
            int bx1 = TerrainV6Math.FloorDiv(maxWx, bucketSpan);
            int by1 = TerrainV6Math.FloorDiv(maxWy, bucketSpan);

            for (int by = by0; by <= by1; by++)
            {
                for (int bx = bx0; bx <= bx1; bx++)
                {
                    long key = TerrainV6Math.PackChunkKey(bx, by);
                    if (BucketRanges.TryGetValue(key, out int2 range))
                    {
                        for (int k = 0; k < range.y; k++)
                        {
                            int zi = BucketZoneIndices[range.x + k];
                            bool dup = false;
                            for (int d = 0; d < localZones.Length; d++)
                            {
                                if (localZones[d] == zi) { dup = true; break; }
                            }
                            if (!dup) localZones.Add(zi);
                        }
                    }
                }
            }

            uint stageSeedMeso = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.BiomeGrammar, Planet.GenVersion);
            uint stageSeedRes = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.ResourceCluster, Planet.GenVersion);
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(stageSeedMeso, ChunkX, ChunkY);

            // O(1) Biome 规则查找表（单星 <= 16 生态）
            var biomeLut = new NativeArray<BiomeRuleBlittable>(TerrainV6Const.MaxBiomesPerPlanet, Allocator.Temp);
            var hasBiomeRule = new NativeArray<byte>(TerrainV6Const.MaxBiomesPerPlanet, Allocator.Temp);
            BiomeRuleBlittable defaultRule = Biomes.Length > 0 ? Biomes[0] : new BiomeRuleBlittable
            {
                BiomeId = 0,
                TerraceStepQ8 = 512,
                MacroFreqQ = 16,
                MesoFreqQ = 40,
                CliffRatioPermille = 90,
                LowCliffRatioPermille = 40,
                WaterRatioPermille = 80,
                RuinMeltablePermille = 100,
            };
            for (int i = 0; i < TerrainV6Const.MaxBiomesPerPlanet; i++) biomeLut[i] = defaultRule;
            for (int i = 0; i < Biomes.Length; i++)
            {
                byte bid = Biomes[i].BiomeId;
                if (bid < TerrainV6Const.MaxBiomesPerPlanet)
                {
                    biomeLut[bid] = Biomes[i];
                    hasBiomeRule[bid] = 1;
                }
            }

            // ── Pass S1 + S2 + S3(前置): 逐格基础高程、生态分区、生物群系语法与 Macro 骨架 ──
            for (int ly = 0; ly < W; ly++)
            {
                int wy = minWy + ly;
                for (int lx = 0; lx < W; lx++)
                {
                    int wx = minWx + lx;
                    int idx = ly * W + lx;

                    // 1. 判定生态 BiomeId（带 Domain Warping，且绝不生成 BiomeId=5）
                    byte cellBiome = Planet.DefaultBiomeId;
                    byte cellHazard = 0;
                    long dxCore = wx - Planet.CoreX;
                    long dyCore = wy - Planet.CoreY;
                    int distCore = TerrainV6Math.IntSqrt(dxCore * dxCore + dyCore * dyCore);

                    TerrainV6Math.DomainWarp(wx, wy, 28, 1200, PlanetSeed ^ 0x57415250u, out int warpX, out int warpY);

                    if (distCore > 210)
                    {
                        cellBiome = Planet.FringeBiomeId;
                    }

                    // 判定外海扇区
                    bool isOcean = false;
                    if (HasOceanZone != 0)
                    {
                        int oceanMid = (int)OceanZone.SubSeed;
                        int halfSpan = math.max(20, OceanZone.OuterRadius / 2);
                        int deg = Atan2DegApprox(warpX - Planet.CoreX, warpY - Planet.CoreY);
                        int angDiff = TerrainV6Math.AbsAngleDiffDeg(deg, oceanMid);
                        int edgeCoast = OceanZone.Radius + ((TerrainV6Math.Fbm3Q16(wx, wy, 900, PlanetSeed ^ 0x434F5354u) - 32768) >> 9);
                        if (angDiff <= halfSpan && distCore >= edgeCoast)
                        {
                            isOcean = true;
                            cellBiome = Planet.OceanBiomeId;
                        }
                    }

                    // 判定命中本地桶内的领地/危害带/白潮预留
                    int bestTerrDist = int.MaxValue;
                    for (int k = 0; k < localZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[localZones[k]];
                        if (z.Kind == MacroZoneKind.Territory || z.Kind == MacroZoneKind.HazardBand)
                        {
                            long dx = warpX - z.Ax;
                            long dy = warpY - z.Ay;
                            int d = TerrainV6Math.IntSqrt(dx * dx + dy * dy);
                            if (z.Kind == MacroZoneKind.Territory && d <= z.Radius && d < bestTerrDist)
                            {
                                bestTerrDist = d;
                                cellBiome = z.BiomeId;
                                cellHazard = (byte)math.max((int)cellHazard, (int)z.HazardLevel);
                                isOcean = false;
                            }
                            else if (z.Kind == MacroZoneKind.HazardBand && d > z.Radius && d <= z.OuterRadius)
                            {
                                cellHazard = (byte)math.max((int)cellHazard, (int)z.HazardLevel);
                                if (z.BiomeId == 3)
                                {
                                    // 澄净外圈酸沼带
                                    cellBiome = z.BiomeId;
                                }
                            }
                        }
                        else if (z.Kind == MacroZoneKind.WhiteTideReserve)
                        {
                            // 严守 FGR-GEN-041：生成期白潮预留区不输出 BiomeId=5，按荒原外延处理
                            long dx = warpX - z.Ax;
                            long dy = warpY - z.Ay;
                            if (dx * dx + dy * dy <= (long)z.Radius * z.Radius && !isOcean)
                            {
                                cellBiome = Planet.FringeBiomeId;
                            }
                        }
                    }

                    // 2. O(1) 查表取生态规则参数 + 对比度拉伸，确保山脉/水域稳定按生态密度显现
                    BiomeRuleBlittable rule = biomeLut[cellBiome & 0x0F];
                    int rawFbm = TerrainV6Math.Fbm3Q16(wx, wy, math.max(100, rule.MesoFreqQ * 64), PlanetSeed ^ (uint)(cellBiome * 977 + 17));
                    int rawRidge = TerrainV6Math.RidgedQ16(wx, wy, math.max(100, rule.MacroFreqQ * 48), PlanetSeed ^ 0x52494447u);
                    int fbm = TerrainV6Math.ContrastStretchQ16(rawFbm, 18500, 47000);
                    int ridge = TerrainV6Math.ContrastStretchQ16(rawRidge, 20000, 56000);

                    byte cCode = TerrainCodeV6.Buildable;
                    byte cTier = TerrainV6Height.TierBase0;
                    byte cRelief = (byte)((fbm >> 11) & 0x1F);
                    byte cFlags = TacticalFlagBits.None;

                    if (isOcean)
                    {
                        cCode = TerrainCodeV6.Water;
                        cTier = TerrainV6Height.TierShallowWater;
                    }
                    else
                    {
                        // 生态地貌差异化语法（S2）：强化连绵山脊脉络与自然湖泊
                        int cliffPermille = math.max(95, (int)rule.CliffRatioPermille);
                        int lowCliffPermille = math.max(45, (int)rule.LowCliffRatioPermille);
                        int waterPermille = math.max(100, (int)rule.WaterRatioPermille);

                        int cliffCut = 65536 - (cliffPermille * 65536) / 1000;
                        int lowCliffCut = cliffCut - (lowCliffPermille * 65536) / 1000;
                        int waterCut = (waterPermille * 65536) / 1000;
                        int combined = (fbm * 2 + ridge * 3) / 5;

                        if (combined >= cliffCut)
                        {
                            cCode = TerrainCodeV6.Cliff;
                            cTier = TerrainV6Height.TierHighCliff;
                            // 山峰连续高度包络 (0..31)，越靠近山脊中心越高耸
                            int peakT = TerrainV6Math.ContrastStretchQ16(combined, cliffCut, 65536);
                            cRelief = (byte)math.clamp((peakT * 31) >> 16, 4, 31);
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (combined >= lowCliffCut)
                        {
                            cCode = TerrainCodeV6.LowCliff;
                            cTier = TerrainV6Height.TierPlateau1;
                            int subT = TerrainV6Math.ContrastStretchQ16(combined, lowCliffCut, cliffCut);
                            cRelief = (byte)math.clamp((subT * 31) >> 16, 0, 31);
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (fbm <= waterCut)
                        {
                            cCode = (cellBiome == 3 && cellHazard >= 2) ? TerrainCodeV6.AcidMarsh : TerrainCodeV6.Water;
                            cTier = TerrainV6Height.TierShallowWater;
                        }
                        else if (combined >= (cliffCut + 32768) / 2 && rule.BiomeId == 2)
                        {
                            // 铸造前哨：工业梯田台地
                            cTier = TerrainV6Height.TierPlateau1;
                            cFlags |= TacticalFlagBits.HighGround;
                        }

                        // 破碎都市（BiomeId=1）：旋转正交街区语法 + 可熔废墟 + 半高掩体
                        if (rule.BiomeId == 1 && cCode == TerrainCodeV6.Buildable)
                        {
                            int gx = (wx + wy / 2) & 15;
                            int gy = (wy - wx / 2) & 15;
                            if (gx >= 6 && gx <= 13 && gy >= 6 && gy <= 13)
                            {
                                uint bh = TerrainV6Math.Hash((uint)(wx >> 4), (uint)(wy >> 4), 1u, stageSeedMeso);
                                if ((bh & 3u) == 0u)
                                {
                                    cCode = TerrainCodeV6.Ruin;
                                }
                                else if ((gx == 6 || gy == 6) && (bh & 7u) == 1u && (gx % 3 == 0 || gy % 3 == 0))
                                {
                                    cCode = TerrainCodeV6.CoverWall;
                                }
                            }
                        }

                        // 热寂数据城（BiomeId=4）：散热沟槽与可攀爬低崖断层
                        if (rule.BiomeId == 4 && cCode == TerrainCodeV6.Buildable)
                        {
                            int lane = math.abs((wx + wy) % 18);
                            if (lane == 0)
                            {
                                cCode = TerrainCodeV6.LowCliff;
                                cTier = TerrainV6Height.TierPlateau1;
                            }
                            else if (lane == 9 && (fbm & 3) == 0)
                            {
                                cCode = TerrainCodeV6.Ruin;
                            }
                        }

                        // 资源成簇（U3）：确保成片出现，便于摆下 2x2 / 4x4 采集建筑（单层值噪声即可成簇）
                        if (cCode == TerrainCodeV6.Buildable && distCore > 18)
                        {
                            int resNoise = TerrainV6Math.ValueNoiseQ16(wx * 2600, wy * 2600, stageSeedRes);
                            if (resNoise > 55000)
                            {
                                int resSelect = TerrainV6Math.ValueNoiseQ16((wx + 313) * 1400, (wy - 197) * 1400, stageSeedRes ^ 0x99887766u);
                                int mod = (resSelect >> 12) & 3;
                                cCode = mod == 0 ? TerrainCodeV6.OreMetal : (mod == 1 ? TerrainCodeV6.OreRare : (mod == 2 ? TerrainCodeV6.Oil : TerrainCodeV6.Ruin));
                            }
                            else if ((rule.RuinMeltablePermille > 120) && resNoise > 50500)
                            {
                                cCode = TerrainCodeV6.Ruin;
                            }
                        }
                    }

                    // 3. 叠加本地空间桶 Zone（湖盆、河道、主干道、浅滩、竞技场、起始保护）
                    byte pMask = 0;
                    for (int k = 0; k < localZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[localZones[k]];
                        switch (z.Kind)
                        {
                            case MacroZoneKind.LakeBasin:
                            {
                                long dx = warpX - z.Ax;
                                long dy = warpY - z.Ay;
                                int d = TerrainV6Math.IntSqrt(dx * dx + dy * dy);
                                if (d <= z.Radius)
                                {
                                    cCode = TerrainCodeV6.Water;
                                    cTier = TerrainV6Height.TierShallowWater;
                                    pMask |= 8;
                                }
                                else if (d <= z.OuterRadius)
                                {
                                    cCode = TerrainCodeV6.AcidMarsh;
                                    cTier = TerrainV6Height.TierBase0;
                                    cellHazard = (byte)math.max((int)cellHazard, 2);
                                    cFlags |= TacticalFlagBits.HazardZone;
                                }
                                break;
                            }
                            case MacroZoneKind.RiverChannel:
                            {
                                long dSq = TerrainV6Math.DistSqToSegment(wx, wy, z.Ax, z.Ay, z.Bx, z.By);
                                int r = z.Radius;
                                if (dSq <= (long)r * r)
                                {
                                    cCode = TerrainCodeV6.Water;
                                    cTier = TerrainV6Height.TierShallowWater;
                                    pMask |= 8;
                                }
                                break;
                            }
                            case MacroZoneKind.ArenaSite:
                            {
                                long dx = wx - z.Ax;
                                long dy = wy - z.Ay;
                                int d = TerrainV6Math.IntSqrt(dx * dx + dy * dy);
                                if (d <= z.Radius)
                                {
                                    pMask |= 4;
                                    cFlags |= TacticalFlagBits.ArenaFloor | TacticalFlagBits.NoPropScatter;
                                    cTier = TerrainV6Height.TierBase0;
                                    cCode = TerrainCodeV6.Buildable;

                                    // 竞技场中环 (R=7..12) 规则半高掩体簇 + FG19 可熔废墟点
                                    if (d >= 7 && d <= 12)
                                    {
                                        int adx = math.abs((int)dx);
                                        int ady = math.abs((int)dy);
                                        if ((adx == 9 && ady <= 1) || (ady == 9 && adx <= 1))
                                        {
                                            cCode = TerrainCodeV6.CoverWall;
                                            cFlags |= TacticalFlagBits.CoverEdge;
                                        }
                                        else if (adx == 7 && ady == 7)
                                        {
                                            cCode = TerrainCodeV6.Ruin;
                                        }
                                    }
                                    if (d <= 6)
                                    {
                                        cFlags |= TacticalFlagBits.LandmarkFootprint;
                                    }
                                }
                                break;
                            }
                            case MacroZoneKind.RoadCorridor:
                            case MacroZoneKind.FlattenCorridor:
                            {
                                long dSq = TerrainV6Math.DistSqToSegment(wx, wy, z.Ax, z.Ay, z.Bx, z.By);
                                int r = z.Radius;
                                if (dSq <= (long)r * r)
                                {
                                    pMask |= 2;
                                    cFlags |= TacticalFlagBits.MainCorridor | TacticalFlagBits.NoPropScatter;
                                    cTier = TerrainV6Height.TierBase0;
                                    // 遇河（之前已刻的 Water）保留浅滩通行但打平为可过浅滩/路面
                                    cCode = TerrainCodeV6.Road;
                                    if (cellHazard > 1 && z.Kind == MacroZoneKind.RoadCorridor) cellHazard = 1;
                                }
                                break;
                            }
                            case MacroZoneKind.StartProtect:
                                // StartProtect 拥有最高优先级，留在 localZones 循环结束后强制收口，防止被河道/道路覆盖
                                break;
                        }
                    }

                    // 4. 最高优先级执行起始保护区（确保 R12 绝不被河流/悬崖侵入，R24/R64/R128 保障资源簇）
                    if (Planet.StartGuaranteeEnabled != 0)
                    {
                        if (distCore <= 24)
                        {
                            pMask |= 1;
                            cTier = TerrainV6Height.TierBase0;
                            if (distCore <= 12)
                            {
                                cCode = TerrainCodeV6.Buildable;
                                cellHazard = 0;
                                cFlags |= TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.NoPropScatter;
                            }
                            else
                            {
                                if (wx >= Planet.CoreX + 14 && wx <= Planet.CoreX + 17 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 1)
                                    cCode = TerrainCodeV6.OreMetal;
                                else if (wx >= Planet.CoreX - 18 && wx <= Planet.CoreX - 14 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 2)
                                    cCode = TerrainCodeV6.Ruin;
                                else if (wx >= Planet.CoreX - 2 && wx <= Planet.CoreX + 1 && wy >= Planet.CoreY + 15 && wy <= Planet.CoreY + 18)
                                    cCode = TerrainCodeV6.Water;
                                else if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff || cCode == TerrainCodeV6.DeepWater || cCode == TerrainCodeV6.Water)
                                    cCode = TerrainCodeV6.Buildable;
                            }
                        }
                        else if (distCore <= 64)
                        {
                            if (wx >= Planet.CoreX + 36 && wx <= Planet.CoreX + 39 && wy >= Planet.CoreY + 36 && wy <= Planet.CoreY + 39)
                                cCode = TerrainCodeV6.OreRare;
                        }
                        else if (distCore <= 128)
                        {
                            if (wx >= Planet.CoreX - 88 && wx <= Planet.CoreX - 84 && wy >= Planet.CoreY - 12 && wy <= Planet.CoreY - 9)
                                cCode = TerrainCodeV6.Oil;
                        }
                    }

                    // 运行时生态覆写（如第三幕白潮着陆激活 BiomeId=5）
                    if (RuntimeOverrides.IsCreated)
                    {
                        for (int r = 0; r < RuntimeOverrides.Length; r++)
                        {
                            BiomeOverrideZone ov = RuntimeOverrides[r];
                            if (ov.Active == 0) continue;
                            long dx = wx - ov.CenterX;
                            long dy = wy - ov.CenterY;
                            if (dx * dx + dy * dy <= (long)ov.Radius * ov.Radius)
                            {
                                cellBiome = ov.BiomeId;
                            }
                        }
                    }

                    if (cellHazard > 0) cFlags |= TacticalFlagBits.HazardZone;

                    code[idx] = cCode;
                    hazard[idx] = cellHazard;
                    biome[idx] = cellBiome;
                    tier[idx] = cTier;
                    relief[idx] = cRelief;
                    flags[idx] = cFlags;
                    prot[idx] = pMask;
                    tempCode[idx] = cCode;
                }
            }

            // ── Pass U1: 3x3 确定性形态学去噪与“卡车窄缝 / 对角假通道”消除（在 36x36 Halo 内进行）──
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    if ((prot[idx] & 7) != 0) continue; // 保护区（起始/主干道/竞技场）不动

                    byte c = tempCode[idx];
                    int solidNeighbors = 0;
                    int waterNeighbors = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            byte nc = tempCode[(y + dy) * W + (x + dx)];
                            if (nc == TerrainCodeV6.Cliff || nc == TerrainCodeV6.LowCliff) solidNeighbors++;
                            if (nc == TerrainCodeV6.Water || nc == TerrainCodeV6.DeepWater) waterNeighbors++;
                        }
                    }

                    // 1. 清除孤立 1~2 格碎崖与碎水点
                    if ((c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff) && solidNeighbors <= 1)
                    {
                        code[idx] = TerrainCodeV6.Buildable;
                        tier[idx] = TerrainV6Height.TierBase0;
                    }
                    else if (c == TerrainCodeV6.Water && waterNeighbors <= 1)
                    {
                        code[idx] = TerrainCodeV6.Buildable;
                        tier[idx] = TerrainV6Height.TierBase0;
                    }
                    else if (c == TerrainCodeV6.Buildable)
                    {
                        // 2. 消除 1 格卡车微缝（左右或上下均被硬崖夹死）与对角棋盘假通路
                        bool hPinch = IsSolid(tempCode[y * W + (x - 1)]) && IsSolid(tempCode[y * W + (x + 1)]);
                        bool vPinch = IsSolid(tempCode[(y - 1) * W + x]) && IsSolid(tempCode[(y + 1) * W + x]);
                        if (hPinch || vPinch)
                        {
                            // 优先打通为可通行平地（清理其中一侧半格或直接保持开放），这里清理左右/上下夹壁为平地避免窄缝卡死巨像
                            if (hPinch)
                            {
                                code[y * W + (x - 1)] = TerrainCodeV6.Buildable;
                                tier[y * W + (x - 1)] = TerrainV6Height.TierBase0;
                            }
                            if (vPinch)
                            {
                                code[(y - 1) * W + x] = TerrainCodeV6.Buildable;
                                tier[(y - 1) * W + x] = TerrainV6Height.TierBase0;
                            }
                        }
                    }
                }
            }

            // ── Pass U2: 保留完整水域并升级深海 deep_water(11)、沿岸沙滩 coast(12) 与台地坡道 ramp(15) ──
            for (int i = 0; i < N; i++) tempCode[i] = code[i];
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    byte c = tempCode[idx];
                    if (c == TerrainCodeV6.Water)
                    {
                        bool nearLand =
                            !IsWaterLike(tempCode[y * W + (x - 1)]) ||
                            !IsWaterLike(tempCode[y * W + (x + 1)]) ||
                            !IsWaterLike(tempCode[(y - 1) * W + x]) ||
                            !IsWaterLike(tempCode[(y + 1) * W + x]);
                        // 仅水心深处升级为深水，边缘水域保留为真实水体绝不缩成干地
                        if (!nearLand && distToBorderWater(tempCode, x, y, W) >= 2)
                        {
                            code[idx] = TerrainCodeV6.DeepWater;
                            tier[idx] = TerrainV6Height.TierDeepWater;
                        }
                    }
                    else if (c == TerrainCodeV6.Buildable && (prot[idx] & 3) == 0)
                    {
                        // 紧贴水面的 1 格可走平地标为 Coast(12) 浅沙河岸（保留可建造+船坞语义，不侵占主干道与 R24 核心区）
                        bool touchesWater =
                            tempCode[y * W + (x - 1)] == TerrainCodeV6.Water ||
                            tempCode[y * W + (x + 1)] == TerrainCodeV6.Water ||
                            tempCode[(y - 1) * W + x] == TerrainCodeV6.Water ||
                            tempCode[(y + 1) * W + x] == TerrainCodeV6.Water ||
                            tempCode[y * W + (x - 1)] == TerrainCodeV6.DeepWater ||
                            tempCode[y * W + (x + 1)] == TerrainCodeV6.DeepWater ||
                            tempCode[(y - 1) * W + x] == TerrainCodeV6.DeepWater ||
                            tempCode[(y + 1) * W + x] == TerrainCodeV6.DeepWater;
                        if (touchesWater)
                        {
                            code[idx] = TerrainCodeV6.Coast;
                            tier[idx] = TerrainV6Height.TierBase0;
                        }
                        else if (tier[idx] == TerrainV6Height.TierPlateau1)
                        {
                            // 高台边缘与低平地相接处插一圈 ramp(15) 缓坡
                            if (tier[y * W + (x - 1)] == TerrainV6Height.TierBase0 ||
                                tier[y * W + (x + 1)] == TerrainV6Height.TierBase0 ||
                                tier[(y - 1) * W + x] == TerrainV6Height.TierBase0 ||
                                tier[(y + 1) * W + x] == TerrainV6Height.TierBase0)
                            {
                                if ((x & 3) < 2)
                                {
                                    code[idx] = TerrainCodeV6.Ramp;
                                    tier[idx] = TerrainV6Height.TierBase0;
                                    relief[idx] = 16; // 中点坡面高度
                                }
                            }
                        }
                    }
                }
            }

            // ── 输出 32x32 逻辑与 4B 语义层 ──
            for (int ly = 0; ly < CS; ly++)
            {
                int wy = ly + Halo;
                for (int lx = 0; lx < CS; lx++)
                {
                    int wx = lx + Halo;
                    int wIdx = wy * W + wx;
                    int outIdx = ly * CS + lx;

                    byte c = code[wIdx];
                    byte edge4 = ComputeEdgeMask4(code, wx, wy, W, c);
                    byte blend4 = (byte)((edge4 != 0) ? 12 : 0);

                    OutTerrain[outIdx] = c;
                    OutHazard[outIdx] = hazard[wIdx];
                    OutSemantic[outIdx] = new ChunkSemanticCell
                    {
                        BiomeId = biome[wIdx],
                        HeightTierAndRelief = TerrainV6Height.EncodeHeightByte(tier[wIdx], relief[wIdx]),
                        EdgeMask = (byte)((edge4 << 4) | (blend4 & 0x0F)),
                        TacticalFlags = flags[wIdx],
                    };
                }
            }

            // ── 输出 34x34 RGBA8 控制图（含 1px 邻边防采样接缝，强制 Point 采样位布局）──
            const int Ctrl = TerrainV6Const.ControlSize; // 34
            for (int cy = 0; cy < Ctrl; cy++)
            {
                int wy = cy + (Halo - 1); // [1..34]
                for (int cx = 0; cx < Ctrl; cx++)
                {
                    int wx = cx + (Halo - 1);
                    int wIdx = wy * W + wx;
                    int cIdx = cy * Ctrl + cx;

                    byte c = code[wIdx];
                    byte edge4 = ComputeEdgeMask4(code, wx, wy, W, c);
                    byte blend4 = (byte)(edge4 != 0 ? 12 : 0);
                    byte bId = (byte)(biome[wIdx] & 0x0F);
                    byte haz2 = (byte)(hazard[wIdx] & 0x03);
                    byte f = flags[wIdx];
                    byte tac4 = (byte)(
                        ((f & TacticalFlagBits.MainCorridor) != 0 ? 1 : 0) |
                        ((f & TacticalFlagBits.CoverEdge) != 0 ? 2 : 0) |
                        ((f & TacticalFlagBits.LandmarkFootprint) != 0 ? 4 : 0));

                    OutControlPixels34[cIdx] = new Color32(
                        c,
                        (byte)(bId | (blend4 << 4)),
                        (byte)(haz2 | (tac4 << 4)),
                        255); // FogSoft 默认全亮，热更迷雾系统按探索写入
                }
            }

            code.Dispose();
            hazard.Dispose();
            biome.Dispose();
            tier.Dispose();
            relief.Dispose();
            flags.Dispose();
            prot.Dispose();
            tempCode.Dispose();
            localZones.Dispose();
            biomeLut.Dispose();
            hasBiomeRule.Dispose();
        }

        private BiomeRuleBlittable FindBiomeRule(byte biomeId)
        {
            for (int i = 0; i < Biomes.Length; i++)
            {
                if (Biomes[i].BiomeId == biomeId) return Biomes[i];
            }
            return Biomes.Length > 0 ? Biomes[0] : new BiomeRuleBlittable
            {
                BiomeId = biomeId,
                TerraceStepQ8 = 512,
                MacroFreqQ = 16,
                MesoFreqQ = 40,
                CliffRatioPermille = 90,
                LowCliffRatioPermille = 40,
                WaterRatioPermille = 80,
                RuinMeltablePermille = 100,
            };
        }

        private static bool IsSolid(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff || c == TerrainCodeV6.Meltpit;

        private static bool IsWaterLike(byte c) =>
            c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater || c == TerrainCodeV6.Coast;

        private static int distToBorderWater(NativeArray<byte> code, int x, int y, int w)
        {
            int count = 0;
            for (int dy = -2; dy <= 2; dy++)
            {
                int yy = y + dy;
                if (yy < 0 || yy >= w) continue;
                for (int dx = -2; dx <= 2; dx++)
                {
                    int xx = x + dx;
                    if (xx < 0 || xx >= w) continue;
                    if (!IsWaterLike(code[yy * w + xx])) return 0;
                    count++;
                }
            }
            return count >= 24 ? 2 : 1;
        }

        private static byte ComputeEdgeMask4(NativeArray<byte> code, int x, int y, int w, byte center)
        {
            byte m = 0;
            if (code[(y + 1) * w + x] != center) m |= 1; // N
            if (code[y * w + (x + 1)] != center) m |= 2; // E
            if (code[(y - 1) * w + x] != center) m |= 4; // S
            if (code[y * w + (x - 1)] != center) m |= 8; // W
            return m;
        }

        private static int Atan2DegApprox(int x, int y)
        {
            if (x == 0 && y == 0) return 0;
            // 用 Unity.Mathematics atan2（在 Burst 下完全支持并保证跨平台一致整型化取整）
            float rad = math.atan2(y, x);
            int deg = (int)math.round(math.degrees(rad));
            deg %= 360;
            if (deg < 0) deg += 360;
            return deg;
        }
    }
}
