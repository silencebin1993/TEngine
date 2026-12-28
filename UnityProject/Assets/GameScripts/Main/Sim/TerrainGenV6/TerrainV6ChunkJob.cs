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

            // 收集命中的 4x4 Chunk CSR 空间桶 Zone 索引，并按阶段预分类避免 36x36 内循环重复扫描
            var localZones = new NativeList<int>(32, Allocator.Temp);
            var naturalPatchZones = new NativeList<int>(8, Allocator.Temp);
            var terrZones = new NativeList<int>(8, Allocator.Temp);
            var waterZones = new NativeList<int>(8, Allocator.Temp);
            var townZones = new NativeList<int>(4, Allocator.Temp);
            var padZones = new NativeList<int>(16, Allocator.Temp);
            var roadArenaZones = new NativeList<int>(8, Allocator.Temp);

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
                            if (!dup)
                            {
                                localZones.Add(zi);
                                MacroZoneV6 z = Zones[zi];
                                // 精确 AABB 裁剪到本 36x36 Halo，彻底免除无关桶内 Zone 开销
                                if (z.MaxX < minWx || z.MinX > maxWx || z.MaxY < minWy || z.MinY > maxWy) continue;
                                switch (z.Kind)
                                {
                                    case MacroZoneKind.NaturalBiomePatch:
                                        naturalPatchZones.Add(zi);
                                        break;
                                    case MacroZoneKind.Territory:
                                    case MacroZoneKind.HazardBand:
                                    case MacroZoneKind.WhiteTideReserve:
                                        terrZones.Add(zi);
                                        break;
                                    case MacroZoneKind.LakeBasin:
                                    case MacroZoneKind.RiverChannel:
                                        waterZones.Add(zi);
                                        break;
                                    case MacroZoneKind.RuinTownBounds:
                                        townZones.Add(zi);
                                        break;
                                    case MacroZoneKind.LandmarkPad:
                                        padZones.Add(zi);
                                        break;
                                    case MacroZoneKind.ArenaSite:
                                    case MacroZoneKind.RoadCorridor:
                                    case MacroZoneKind.FlattenCorridor:
                                        roadArenaZones.Add(zi);
                                        break;
                                }
                            }
                        }
                    }
                }
            }

            uint stageSeedMeso = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.BiomeGrammar, Planet.GenVersion);
            uint stageSeedRes = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.ResourceCluster, Planet.GenVersion);

            // O(1) Biome 规则查找表（单星 <= 16 生态；内置补全 BiomeId=8 蔓生丛林 与 BiomeId=9 温带草甸河谷）
            var biomeLut = new NativeArray<BiomeRuleBlittable>(TerrainV6Const.MaxBiomesPerPlanet, Allocator.Temp);
            var hasBiomeRule = new NativeArray<byte>(TerrainV6Const.MaxBiomesPerPlanet, Allocator.Temp);
            BiomeRuleBlittable defaultRule = Biomes.Length > 0 ? Biomes[0] : new BiomeRuleBlittable
            {
                BiomeId = 0,
                TerraceStepQ8 = 512,
                MacroFreqQ = 16,
                MesoFreqQ = 40,
                CliffRatioPermille = 75,
                LowCliffRatioPermille = 35,
                WaterRatioPermille = 90,
                RuinMeltablePermille = 80,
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
            if (hasBiomeRule[BiomeIdV6.OvergrownJungle] == 0)
            {
                biomeLut[BiomeIdV6.OvergrownJungle] = new BiomeRuleBlittable
                {
                    BiomeId = BiomeIdV6.OvergrownJungle,
                    ArenaTemplateId = 1,
                    RoadStyle = 0,
                    RuntimeActivationOnly = 0,
                    HeightBaseQ8 = 0,
                    HeightAmpQ8 = 384,
                    TerraceStepQ8 = 512,
                    MacroFreqQ = 18,
                    MesoFreqQ = 42,
                    CliffRatioPermille = 75,
                    LowCliffRatioPermille = 55,
                    WaterRatioPermille = 115,
                    RuinMeltablePermille = 140,
                    CoverClusterDensity = 40,
                    HazardWeight = 45,
                };
                hasBiomeRule[BiomeIdV6.OvergrownJungle] = 1;
            }
            if (hasBiomeRule[BiomeIdV6.TemperateValley] == 0)
            {
                biomeLut[BiomeIdV6.TemperateValley] = new BiomeRuleBlittable
                {
                    BiomeId = BiomeIdV6.TemperateValley,
                    ArenaTemplateId = 0,
                    RoadStyle = 0,
                    RuntimeActivationOnly = 0,
                    HeightBaseQ8 = 0,
                    HeightAmpQ8 = 320,
                    TerraceStepQ8 = 512,
                    MacroFreqQ = 14,
                    MesoFreqQ = 36,
                    CliffRatioPermille = 60,
                    LowCliffRatioPermille = 40,
                    WaterRatioPermille = 130,
                    RuinMeltablePermille = 60,
                    CoverClusterDensity = 20,
                    HazardWeight = 15,
                };
                hasBiomeRule[BiomeIdV6.TemperateValley] = 1;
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
                        if (Planet.HasOcean != 0)
                        {
                            // 地球外围野地按低频湿度场自然分化：干旱红土荒漠(6) / 温带草甸河谷(9) / 蔓生丛林(8)
                            int moisture = TerrainV6Math.Fbm3Q16(warpX, warpY, 170, PlanetSeed ^ 0x4D4F4953u);
                            if (moisture > 42500)
                                cellBiome = BiomeIdV6.OvergrownJungle;
                            else if (moisture > 36000)
                                cellBiome = BiomeIdV6.TemperateValley;
                            else
                                cellBiome = Planet.FringeBiomeId;
                        }
                        else
                        {
                            cellBiome = Planet.FringeBiomeId;
                        }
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

                    // 叠加自然生态斑块（丛林带 Biome=8 / 荒漠带 Biome=6 / 温带草甸河谷 Biome=9，优先级低于阵营领地与起始核心）
                    if (!isOcean && naturalPatchZones.Length > 0 && distCore > 30)
                    {
                        byte bestPatchPri = 0;
                        for (int k = 0; k < naturalPatchZones.Length; k++)
                        {
                            MacroZoneV6 pz = Zones[naturalPatchZones[k]];
                            long pdx = warpX - pz.Ax;
                            long pdy = warpY - pz.Ay;
                            if (pdx * pdx + pdy * pdy <= (long)pz.Radius * pz.Radius && pz.Priority >= bestPatchPri)
                            {
                                bestPatchPri = pz.Priority;
                                if (pz.BiomeId != BiomeIdV6.WhiteTideBeachhead)
                                {
                                    cellBiome = pz.BiomeId;
                                }
                            }
                        }
                    }

                    // 判定命中本地桶内的领地/危害带/白潮预留
                    int bestTerrDist = int.MaxValue;
                    for (int k = 0; k < terrZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[terrZones[k]];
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

                    // 2. O(1) 查表取生态规则参数 + 三层阶梯高程（低矮自然分层台地 1.5~3.0m 为主 + r>=85m 少量边界高崖 5.0~7.0m）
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
                        // 三层阶梯配比：
                        // - 80%+ 为自然开阔平地与分层低崖/砂岩台地 (TierPlateau1: 1.8 / 2.3 / 2.8m)
                        // - 仅 r >= 85m 外圈保留 <= 20% 边界高崖 (TierHighCliff: 5.2 / 6.0 / 6.8m)
                        int totalCliffPermille = math.clamp((int)rule.CliffRatioPermille + (int)rule.LowCliffRatioPermille, 70, 145);
                        if (cellBiome == BiomeIdV6.ReturnValley || cellBiome == BiomeIdV6.TemperateValley)
                        {
                            totalCliffPermille = math.min(totalCliffPermille, 90);
                        }
                        else if (cellBiome == BiomeIdV6.OvergrownJungle)
                        {
                            totalCliffPermille = math.min(totalCliffPermille, 105);
                        }

                        int highCliffPermille = distCore >= 85 ? math.max(14, (totalCliffPermille * 18) / 100) : 0;
                        int plateauCliffPermille = totalCliffPermille - highCliffPermille;
                        int lowCliffSubPermille = (plateauCliffPermille * 38) / 100;
                        int waterPermille = math.max(85, (int)rule.WaterRatioPermille);

                        int highCliffCut = 65536 - (highCliffPermille * 65536) / 1000;
                        int solidPlateauCut = highCliffCut - ((plateauCliffPermille - lowCliffSubPermille) * 65536) / 1000;
                        int lowCliffCut = solidPlateauCut - (lowCliffSubPermille * 65536) / 1000;
                        int waterCut = (waterPermille * 65536) / 1000;
                        int combined = (fbm * 2 + ridge * 3) / 5;

                        // 用低频台面噪声决定 3 档平坦沉积层，保证每片台地顶面平直硬朗而非起伏馒头
                        int strataBand = (TerrainV6Math.ValueNoiseQ16(wx * 900, wy * 900, PlanetSeed ^ 0x53545241u) * 3) >> 16;
                        byte quantRelief = (byte)(strataBand <= 0 ? 5 : (strataBand == 1 ? 16 : 27));

                        if (highCliffPermille > 0 && combined >= highCliffCut)
                        {
                            cCode = TerrainCodeV6.Cliff;
                            cTier = TerrainV6Height.TierHighCliff;
                            cRelief = quantRelief;
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (combined >= solidPlateauCut)
                        {
                            // 二层全阻砂岩/岩层台地（1.8 / 2.3 / 2.8m，Cliff + TierPlateau1）
                            cCode = TerrainCodeV6.Cliff;
                            cTier = TerrainV6Height.TierPlateau1;
                            cRelief = quantRelief;
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (combined >= lowCliffCut)
                        {
                            // 二层可攀爬低崖（1.8 / 2.3 / 2.8m，供六足翻越）
                            cCode = TerrainCodeV6.LowCliff;
                            cTier = TerrainV6Height.TierPlateau1;
                            cRelief = quantRelief;
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (fbm <= waterCut)
                        {
                            cCode = (cellBiome == 3 && cellHazard >= 2) ? TerrainCodeV6.AcidMarsh : TerrainCodeV6.Water;
                            cTier = TerrainV6Height.TierShallowWater;
                        }
                        else if (combined >= (lowCliffCut + 32768) / 2 && rule.BiomeId == 2)
                        {
                            // 铸造前哨：工业可走二层梯田台地
                            cTier = TerrainV6Height.TierPlateau1;
                            cRelief = 0;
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

                    // 3. 叠加本地空间桶 Zone（按严格优先级：水系 -> 废墟城镇三步 -> 废墟印章底座 -> 竞技场与主干道）
                    byte pMask = 0;

                    // 3a. 湖盆与河道
                    for (int k = 0; k < waterZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[waterZones[k]];
                        if (z.Kind == MacroZoneKind.LakeBasin)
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
                        }
                        else if (z.Kind == MacroZoneKind.RiverChannel)
                        {
                            long dSq = TerrainV6Math.DistSqToSegment(wx, wy, z.Ax, z.Ay, z.Bx, z.By);
                            int r = z.Radius;
                            if (dSq <= (long)r * r)
                            {
                                cCode = TerrainCodeV6.Water;
                                cTier = TerrainV6Height.TierShallowWater;
                                pMask |= 8;
                            }
                        }
                    }

                    // 3b. 废墟城镇三步构造（Step A 宽主街+中心广场写保护; Step C 广场侧翼可破坏半高掩体）
                    for (int k = 0; k < townZones.Length; k++)
                    {
                        MacroZoneV6 tz = Zones[townZones[k]];
                        int dx = wx - tz.Ax;
                        int dy = wy - tz.Ay;
                        int dSq = dx * dx + dy * dy;
                        int outerR = tz.OuterRadius;
                        if (dSq > outerR * outerR) continue;

                        int rot90 = tz.Bx & 3;
                        int townTier = (tz.Bx >> 8) & 0xFF;
                        int plazaR = tz.By & 0xFF;
                        int streetHalfW = (tz.By >> 8) & 0xFF;
                        WorldToTownLocal(dx, dy, rot90, out int u, out int v);
                        int au = math.abs(u);
                        int av = math.abs(v);
                        int maxUV = math.max(au, av);

                        // 保持城镇与所在生态深度融合（荒漠沾沙 / 丛林覆苔，绝不输出 BiomeId=5）
                        if (tz.BiomeId != BiomeIdV6.WhiteTideBeachhead && !isOcean)
                        {
                            cellBiome = tz.BiomeId;
                        }

                        if (dSq <= tz.Radius * tz.Radius)
                        {
                            // 城镇基底全部平整为 TierBase0，清除自然山崖/碎水，让废墟大楼与街道干净贴地
                            cTier = TerrainV6Height.TierBase0;
                            cRelief = 0;
                            if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff || cCode == TerrainCodeV6.Water || cCode == TerrainCodeV6.DeepWater)
                            {
                                cCode = TerrainCodeV6.Buildable;
                            }

                            bool onCrossStreet = au <= streetHalfW || av <= streetHalfW;
                            bool onLargeRingRoad = townTier >= 2 &&
                                                   ((au >= 29 && au <= 34 && av <= 34) || (av >= 29 && av <= 34 && au <= 34));
                            bool inPlaza = au <= plazaR && av <= plazaR;

                            if (onCrossStreet || onLargeRingRoad)
                            {
                                // Step A: 先划死 6~9m 宽主街，绝不被废墟或掩体侵占
                                cCode = TerrainCodeV6.Road;
                                cTier = TerrainV6Height.TierBase0;
                                cFlags |= TacticalFlagBits.MainCorridor | TacticalFlagBits.NoPropScatter;
                                pMask |= 2;
                            }
                            else if (inPlaza)
                            {
                                // Step A: 中心广场 / 战区开阔底盘
                                cCode = TerrainCodeV6.Buildable;
                                cTier = TerrainV6Height.TierBase0;
                                cFlags |= TacticalFlagBits.ArenaFloor | TacticalFlagBits.NoPropScatter;
                                pMask |= 4;

                                // Step C: 广场侧翼可破坏半高掩体 CoverWall(17)（严格避开主街轴线，簇净距 >= 4m）
                                if (plazaR >= 8)
                                {
                                    int ring = plazaR - 2;
                                    if ((au == ring && av >= streetHalfW + 1 && av <= streetHalfW + 2) ||
                                        (av == ring && au >= streetHalfW + 1 && au <= streetHalfW + 2))
                                    {
                                        cCode = TerrainCodeV6.CoverWall;
                                        cFlags |= TacticalFlagBits.CoverEdge;
                                    }
                                }
                            }
                            else
                            {
                                // 建筑外围瓦砾裙边：稀疏铺设可熔 Ruin(5) 供 FG19 反应与破碎水泥质感
                                if (maxUV <= plazaR + 4 && (fbm & 3) == 0)
                                {
                                    cCode = TerrainCodeV6.Ruin;
                                }
                            }
                        }
                        else
                        {
                            // 城镇外过渡带：保证主街出口畅通，轻度散落废墟瓦砾
                            if (au <= streetHalfW || av <= streetHalfW)
                            {
                                cCode = TerrainCodeV6.Road;
                                cTier = TerrainV6Height.TierBase0;
                                cFlags |= TacticalFlagBits.MainCorridor | TacticalFlagBits.NoPropScatter;
                                pMask |= 2;
                            }
                            else if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff)
                            {
                                cCode = TerrainCodeV6.Buildable;
                                cTier = TerrainV6Height.TierBase0;
                            }
                        }
                    }

                    // 3c. Step B: 废墟印章脚下强制压平为 Ruin(5) + TierBase0 + LandmarkFootprint | NoPropScatter（严禁鼓包刺穿模型）
                    for (int k = 0; k < padZones.Length; k++)
                    {
                        MacroZoneV6 pz = Zones[padZones[k]];
                        if (wx >= pz.MinX && wx <= pz.MaxX && wy >= pz.MinY && wy <= pz.MaxY)
                        {
                            if ((pMask & 2) == 0)
                            {
                                cCode = TerrainCodeV6.Ruin;
                                cTier = TerrainV6Height.TierBase0;
                                cRelief = 0;
                                cFlags |= TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.NoPropScatter;
                                pMask |= 4;
                            }
                        }
                    }

                    // 3d. 阵营竞技场与主干道走廊
                    for (int k = 0; k < roadArenaZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[roadArenaZones[k]];
                        if (z.Kind == MacroZoneKind.ArenaSite)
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
                        }
                        else if (z.Kind == MacroZoneKind.RoadCorridor || z.Kind == MacroZoneKind.FlattenCorridor)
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
                        }
                    }

                    // 4. 最高优先级执行起始自然柔和保护区（无人工围墙：完整护住 R12/R24 与全部 START_LAYOUT 至 R28，外缘域翘曲自然过渡）
                    if (Planet.StartGuaranteeEnabled != 0)
                    {
                        int softStartWarp = (TerrainV6Math.Fbm3Q16(wx, wy, 2200, PlanetSeed ^ 0x53545254u) - 32768) >> 13; // [-4..+4]m
                        if (distCore <= 28)
                        {
                            pMask |= 1;
                            cTier = TerrainV6Height.TierBase0;
                            cRelief = 0;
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
                        else if (distCore + softStartWarp <= 31)
                        {
                            // R28..R35 自然柔和边缘（清除硬圆盘切痕，保持自然过渡）
                            if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff || cCode == TerrainCodeV6.DeepWater)
                            {
                                cCode = TerrainCodeV6.Buildable;
                                cTier = TerrainV6Height.TierBase0;
                            }
                        }
                        else if (distCore <= 64)
                        {
                            if (wx >= Planet.CoreX + 36 && wx <= Planet.CoreX + 39 && wy >= Planet.CoreY + 36 && wy <= Planet.CoreY + 39)
                            {
                                cCode = TerrainCodeV6.OreRare;
                                cTier = TerrainV6Height.TierBase0;
                            }
                        }
                        else if (distCore <= 128)
                        {
                            if (wx >= Planet.CoreX - 88 && wx <= Planet.CoreX - 84 && wy >= Planet.CoreY - 12 && wy <= Planet.CoreY - 9)
                            {
                                cCode = TerrainCodeV6.Oil;
                                cTier = TerrainV6Height.TierBase0;
                            }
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

            // ── Pass U1b: 2m 最小崖厚与 2×2 对角棋盘鞍点清理（杜绝 1 格纸片崖与斜向卡死缝）──
            for (int i = 0; i < N; i++) tempCode[i] = code[i];
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    if ((prot[idx] & 7) != 0) continue;
                    byte c = tempCode[idx];
                    if (!IsCliffCode(c)) continue;

                    // 崖格必须至少属于一个 2×2 全崖块（同时保证最小 2m 崖厚并清除孤立 1 格对角棋盘鞍点）
                    bool qNE = IsCliffCode(tempCode[y * W + (x + 1)]) && IsCliffCode(tempCode[(y + 1) * W + x]) && IsCliffCode(tempCode[(y + 1) * W + (x + 1)]);
                    bool qNW = IsCliffCode(tempCode[y * W + (x - 1)]) && IsCliffCode(tempCode[(y + 1) * W + x]) && IsCliffCode(tempCode[(y + 1) * W + (x - 1)]);
                    bool qSE = IsCliffCode(tempCode[y * W + (x + 1)]) && IsCliffCode(tempCode[(y - 1) * W + x]) && IsCliffCode(tempCode[(y - 1) * W + (x + 1)]);
                    bool qSW = IsCliffCode(tempCode[y * W + (x - 1)]) && IsCliffCode(tempCode[(y - 1) * W + x]) && IsCliffCode(tempCode[(y - 1) * W + (x - 1)]);
                    if (!qNE && !qNW && !qSE && !qSW)
                    {
                        code[idx] = TerrainCodeV6.Buildable;
                        tier[idx] = TerrainV6Height.TierBase0;
                        relief[idx] = 0;
                    }
                }
            }

            // ── Pass U2: 保留完整水域并升级深海 deep_water(11)、沿岸沙滩 coast(12)、跨块对称 3 格连续缓坡 ramp(15) 与崖脚 CoverEdge ──
            var tempTier = new NativeArray<byte>(N, Allocator.Temp);
            for (int i = 0; i < N; i++)
            {
                tempCode[i] = code[i];
                tempTier[i] = tier[i];
            }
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
                    else if (c == TerrainCodeV6.Buildable && (prot[idx] & 7) == 0)
                    {
                        // 紧贴水面的 1 格可走平地标为 Coast(12) 浅沙河岸（保留可建造+船坞语义，不侵占主干道与 R28 核心区）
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
                        else
                        {
                            // 纯局部对称 3 格连续线性斜坡（仅依赖 <=2 格邻域，跨 Chunk 边界 100% 一致）：
                            // Base0 坡底格 -> step=5 (0.34m); Plateau1 边格 -> step=16 (1.03m); Plateau1 内1格 -> step=27 (1.72m)
                            int gx = minWx + x;
                            int gy = minWy + y;
                            byte rampStep = EvaluateSymmetricRamp3(tempCode, tempTier, x, y, W, gx, gy);
                            if (rampStep != 0)
                            {
                                code[idx] = TerrainCodeV6.Ramp;
                                tier[idx] = TerrainV6Height.TierBase0;
                                relief[idx] = rampStep;
                            }
                        }
                    }
                }
            }
            tempTier.Dispose();

            // 紧邻 Cliff/LowCliff 外围 1 格平地自动置 CoverEdge 位（供 PlanetGroundV6 归零崖脚微下凹、防 3D 断崖模块底缝）
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    byte c = code[idx];
                    if (IsCliffCode(c) || IsWaterLike(c)) continue;
                    if (IsCliffCode(code[y * W + (x - 1)]) ||
                        IsCliffCode(code[y * W + (x + 1)]) ||
                        IsCliffCode(code[(y - 1) * W + x]) ||
                        IsCliffCode(code[(y + 1) * W + x]))
                    {
                        flags[idx] |= TacticalFlagBits.CoverEdge;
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
                    byte edge4 = ComputeEdgeMask4(code, tier, wx, wy, W, c, tier[wIdx]);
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
                    byte edge4 = ComputeEdgeMask4(code, tier, wx, wy, W, c, tier[wIdx]);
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
            naturalPatchZones.Dispose();
            terrZones.Dispose();
            waterZones.Dispose();
            townZones.Dispose();
            padZones.Dispose();
            roadArenaZones.Dispose();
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

        private static bool IsCliffCode(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff;

        private static bool IsWaterLike(byte c) =>
            c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater || c == TerrainCodeV6.Coast;

        private static void WorldToTownLocal(int dx, int dy, int rot90, out int u, out int v)
        {
            switch (rot90 & 3)
            {
                case 1: u = dy; v = -dx; break;
                case 2: u = -dx; v = -dy; break;
                case 3: u = -dy; v = dx; break;
                default: u = dx; v = dy; break;
            }
        }

        private static bool IsWalkablePlateau(NativeArray<byte> tc, NativeArray<byte> tt, int x, int y, int w)
        {
            if (x < 0 || x >= w || y < 0 || y >= w) return false;
            int idx = y * w + x;
            return tc[idx] == TerrainCodeV6.Buildable && tt[idx] == TerrainV6Height.TierPlateau1;
        }

        private static bool IsWalkableBase0(NativeArray<byte> tc, NativeArray<byte> tt, int x, int y, int w)
        {
            if (x < 0 || x >= w || y < 0 || y >= w) return false;
            int idx = y * w + x;
            return tc[idx] == TerrainCodeV6.Buildable && tt[idx] == TerrainV6Height.TierBase0;
        }

        /// <summary>
        /// 3 格连续线性斜坡纯局部判定（step = 5 -> 16 -> 27，仅依赖 2 格内 Halo，跨 Chunk 边界 100% 确定性对称）。
        /// </summary>
        private static byte EvaluateSymmetricRamp3(
            NativeArray<byte> tc,
            NativeArray<byte> tt,
            int x,
            int y,
            int w,
            int gx,
            int gy)
        {
            bool xLane = (gy & 7) >= 2 && (gy & 7) <= 5;
            bool yLane = (gx & 7) >= 2 && (gx & 7) <= 5;
            byte curT = tt[y * w + x];

            if (curT == TerrainV6Height.TierBase0)
            {
                if (xLane && (IsWalkablePlateau(tc, tt, x + 1, y, w) || IsWalkablePlateau(tc, tt, x - 1, y, w))) return 5;
                if (yLane && (IsWalkablePlateau(tc, tt, x, y + 1, w) || IsWalkablePlateau(tc, tt, x, y - 1, w))) return 5;
                return 0;
            }
            if (curT == TerrainV6Height.TierPlateau1)
            {
                if (xLane && (IsWalkableBase0(tc, tt, x - 1, y, w) || IsWalkableBase0(tc, tt, x + 1, y, w))) return 16;
                if (yLane && (IsWalkableBase0(tc, tt, x, y - 1, w) || IsWalkableBase0(tc, tt, x, y + 1, w))) return 16;
                if (xLane && (IsWalkableBase0(tc, tt, x - 2, y, w) || IsWalkableBase0(tc, tt, x + 2, y, w))) return 27;
                if (yLane && (IsWalkableBase0(tc, tt, x, y - 2, w) || IsWalkableBase0(tc, tt, x, y + 2, w))) return 27;
            }
            return 0;
        }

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

        private static byte ComputeEdgeMask4(NativeArray<byte> code, NativeArray<byte> tier, int x, int y, int w, byte center, byte centerTier)
        {
            byte m = 0;
            if (code[(y + 1) * w + x] != center || tier[(y + 1) * w + x] != centerTier) m |= 1; // N
            if (code[y * w + (x + 1)] != center || tier[y * w + (x + 1)] != centerTier) m |= 2; // E
            if (code[(y - 1) * w + x] != center || tier[(y - 1) * w + x] != centerTier) m |= 4; // S
            if (code[y * w + (x - 1)] != center || tier[y * w + (x - 1)] != centerTier) m |= 8; // W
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
