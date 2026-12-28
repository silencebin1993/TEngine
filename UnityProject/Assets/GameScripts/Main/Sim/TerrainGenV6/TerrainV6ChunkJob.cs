using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 单次 Burst Job：在 36x36 Halo (Allocator.Temp) 内基于 TerrainV6ContinuousField（FastNoiseLite + 解析水力侵蚀）
    /// 生成连续自然起伏地形对应的逻辑地形码、危害、4B 语义与 34x34 RGBA8 控制图；
    /// 与区块访问顺序严格无关（FGR-GEN-002），0 托管 GC，全量守住 I-01~I-10 与五级起始保障。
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
            const float waterY = TerrainV6Const.DefaultWaterLevelY; // -0.45f

            var heights = new NativeArray<float>(N, Allocator.Temp);
            var roadMasks = new NativeArray<float>(N, Allocator.Temp);
            var erosions = new NativeArray<float>(N, Allocator.Temp);
            var flatPads = new NativeArray<float>(N, Allocator.Temp);
            var code = new NativeArray<byte>(N, Allocator.Temp);
            var hazard = new NativeArray<byte>(N, Allocator.Temp);
            var biome = new NativeArray<byte>(N, Allocator.Temp);
            var tier = new NativeArray<byte>(N, Allocator.Temp);
            var relief = new NativeArray<byte>(N, Allocator.Temp);
            var flags = new NativeArray<byte>(N, Allocator.Temp);
            var prot = new NativeArray<byte>(N, Allocator.Temp); // bit0=Start, bit1=Road, bit2=Anchor/Arena/Pad, bit3=Water
            var tempCode = new NativeArray<byte>(N, Allocator.Temp);

            int minWx = ChunkX * CS - Halo;
            int minWy = ChunkY * CS - Halo;
            int maxWx = minWx + W - 1;
            int maxWy = minWy + W - 1;

            // 收集并排序命中本 36x36 Halo 的全部 CSR 空间桶 Zone（跨区块逐比特一致）
            var localZones = new NativeList<int>(32, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                minWx, minWy, maxWx, maxWy, ref localZones);

            var townZones = new NativeList<int>(4, Allocator.Temp);
            var padZones = new NativeList<int>(16, Allocator.Temp);
            var arenaZones = new NativeList<int>(4, Allocator.Temp);
            var lakeZones = new NativeList<int>(4, Allocator.Temp);

            for (int k = 0; k < localZones.Length; k++)
            {
                int zi = localZones[k];
                switch (Zones[zi].Kind)
                {
                    case MacroZoneKind.RuinTownBounds: townZones.Add(zi); break;
                    case MacroZoneKind.LandmarkPad: padZones.Add(zi); break;
                    case MacroZoneKind.ArenaSite: arenaZones.Add(zi); break;
                    case MacroZoneKind.LakeBasin: lakeZones.Add(zi); break;
                }
            }

            uint stageSeedMeso = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.BiomeGrammar, Planet.GenVersion);
            uint stageSeedRes = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.ResourceCluster, Planet.GenVersion);

            // O(1) Biome 规则查找表（供生态可熔废墟比例与微语法读取）
            var biomeLut = new NativeArray<BiomeRuleBlittable>(TerrainV6Const.MaxBiomesPerPlanet, Allocator.Temp);
            BiomeRuleBlittable defaultRule = Biomes.Length > 0 ? Biomes[0] : new BiomeRuleBlittable
            {
                BiomeId = 0,
                RuinMeltablePermille = 90,
            };
            for (int i = 0; i < TerrainV6Const.MaxBiomesPerPlanet; i++) biomeLut[i] = defaultRule;
            for (int i = 0; i < Biomes.Length; i++)
            {
                byte bid = Biomes[i].BiomeId;
                if (bid < TerrainV6Const.MaxBiomesPerPlanet) biomeLut[bid] = Biomes[i];
            }

            NativeArray<int> sortedArr = localZones.AsArray();

            // ── Pass S1: 批量求值唯一真源连续高度场（每格仅求值 1 次，0.3ms 级 Burst） ──
            for (int ly = 0; ly < W; ly++)
            {
                float wz = (minWy + ly) + 0.5f;
                int row = ly * W;
                for (int lx = 0; lx < W; lx++)
                {
                    float wx = (minWx + lx) + 0.5f;
                    int idx = row + lx;

                    float h = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet,
                        PlanetSeed,
                        HasOceanZone,
                        in OceanZone,
                        in Zones,
                        in sortedArr,
                        in RuntimeOverrides,
                        wx,
                        wz,
                        out float er,
                        out float rMask,
                        out _,
                        out float padMask,
                        out byte bId,
                        out byte haz,
                        out _);

                    heights[idx] = h;
                    roadMasks[idx] = rMask;
                    erosions[idx] = er;
                    flatPads[idx] = padMask;
                    biome[idx] = bId;
                    hazard[idx] = haz;
                }
            }

            // ── Pass S2: 基于连续高度与真实斜率推导逻辑码 TerrainCodeV6、城镇语法与起始五级保障 ──
            for (int ly = 0; ly < W; ly++)
            {
                int wy = minWy + ly;
                int row = ly * W;
                int rowD = math.max(0, ly - 1) * W;
                int rowU = math.min(W - 1, ly + 1) * W;
                float spanZ = (ly == 0 || ly == W - 1) ? 1.0f : 2.0f;

                for (int lx = 0; lx < W; lx++)
                {
                    int wx = minWx + lx;
                    int idx = row + lx;
                    float h = heights[idx];
                    float rMask = roadMasks[idx];
                    float padMask = flatPads[idx];
                    byte cellBiome = biome[idx];
                    byte cellHazard = hazard[idx];

                    float hL = heights[row + math.max(0, lx - 1)];
                    float hR = heights[row + math.min(W - 1, lx + 1)];
                    float hD = heights[rowD + lx];
                    float hU = heights[rowU + lx];
                    float spanX = (lx == 0 || lx == W - 1) ? 1.0f : 2.0f;
                    float dhdx = (hR - hL) / spanX;
                    float dhdz = (hU - hD) / spanZ;
                    float slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);

                    long dxCore = wx - Planet.CoreX;
                    long dyCore = wy - Planet.CoreY;
                    int distCore = TerrainV6Math.IntSqrt(dxCore * dxCore + dyCore * dyCore);

                    byte cCode = TerrainCodeV6.Buildable;
                    byte cTier = TerrainV6Height.TierBase0;
                    byte cRelief = EncodeHeightLow5(h);
                    byte cFlags = TacticalFlagBits.None;
                    byte pMask = 0;

                    // 1. 弯曲主干道 / 城镇街网（最高通行优先级，遇河自动浅滩化为干爽 Road）
                    if (rMask >= 0.48f)
                    {
                        cCode = TerrainCodeV6.Road;
                        cTier = TerrainV6Height.TierBase0;
                        cFlags |= TacticalFlagBits.MainCorridor | TacticalFlagBits.NoPropScatter;
                        pMask |= 2;
                    }
                    // 2. 连续水域与自然缓坡岸带（WaterLevelY = -0.45f，杜绝锯齿碎水与淹没车轮）
                    else if (h <= waterY - 0.85f)
                    {
                        cCode = TerrainCodeV6.DeepWater;
                        cTier = TerrainV6Height.TierDeepWater;
                        pMask |= 8;
                    }
                    else if (h <= waterY)
                    {
                        cCode = (cellBiome == BiomeIdV6.SedimentLake && cellHazard >= 2) ? TerrainCodeV6.AcidMarsh : TerrainCodeV6.Water;
                        cTier = TerrainV6Height.TierShallowWater;
                        pMask |= 8;
                    }
                    else if (h <= waterY + 0.36f)
                    {
                        // 邻水 3~8m 缓坡滩涂标为 Coast(12)（可建船坞、陆/两栖/船全通，且让非岸 Buildable 稳高于水面 +0.36m）
                        cCode = TerrainCodeV6.Coast;
                        cTier = TerrainV6Height.TierBase0;
                    }
                    // 3. 自然侵蚀山丘与陡崖（按连续坡度与海拔平滑区分，无 90° 硬方块与山顶不可达孤岛）
                    else if (padMask < 0.35f)
                    {
                        if (slopeGrade >= 0.66f || (h >= 5.6f && slopeGrade >= 0.32f) || h >= 7.0f)
                        {
                            cCode = TerrainCodeV6.Cliff;
                            cTier = (byte)(h >= 5.0f ? TerrainV6Height.TierHighCliff : TerrainV6Height.TierPlateau1);
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (slopeGrade >= 0.44f || h >= 4.4f)
                        {
                            cCode = TerrainCodeV6.LowCliff;
                            cTier = TerrainV6Height.TierPlateau1;
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                    }

                    // 4. 沉淀湖外圈酸沼带
                    for (int k = 0; k < lakeZones.Length; k++)
                    {
                        MacroZoneV6 lz = Zones[lakeZones[k]];
                        if (cCode == TerrainCodeV6.Buildable || cCode == TerrainCodeV6.Coast)
                        {
                            long dSq = (long)(wx - lz.Ax) * (wx - lz.Ax) + (long)(wy - lz.Ay) * (wy - lz.Ay);
                            if (dSq > (long)lz.Radius * lz.Radius && dSq <= (long)lz.OuterRadius * lz.OuterRadius && pMask == 0)
                            {
                                cCode = TerrainCodeV6.AcidMarsh;
                                cellHazard = (byte)math.max((int)cellHazard, 2);
                                cFlags |= TacticalFlagBits.HazardZone;
                            }
                        }
                    }

                    // 5. 生态中观微语法与资源成簇（仅在缓坡可建区 slopeGrade < 0.25f 出现）
                    if (cCode == TerrainCodeV6.Buildable && pMask == 0 && padMask < 0.35f && slopeGrade < 0.25f)
                    {
                        BiomeRuleBlittable rule = biomeLut[cellBiome & 0x0F];
                        if (cellBiome == BiomeIdV6.ShatteredCity)
                        {
                            int gx = (wx + wy / 2) & 15;
                            int gy = (wy - wx / 2) & 15;
                            if (gx >= 6 && gx <= 13 && gy >= 6 && gy <= 13)
                            {
                                uint bh = TerrainV6Math.Hash((uint)(wx >> 4), (uint)(wy >> 4), 1u, stageSeedMeso);
                                if ((bh & 3u) == 0u) cCode = TerrainCodeV6.Ruin;
                                else if ((gx == 6 || gy == 6) && (bh & 7u) == 1u && (gx % 3 == 0 || gy % 3 == 0)) cCode = TerrainCodeV6.CoverWall;
                            }
                        }
                        else if (cellBiome == BiomeIdV6.HeatDeathDatacity)
                        {
                            int lane = math.abs((wx + wy) % 18);
                            if (lane == 9 && (TerrainV6Math.Hash((uint)wx, (uint)wy, 0u, stageSeedMeso) & 3u) == 0u)
                            {
                                cCode = TerrainCodeV6.Ruin;
                            }
                        }

                        if (cCode == TerrainCodeV6.Buildable && distCore > 18)
                        {
                            int resNoise = TerrainV6Math.ValueNoiseQ16(wx * 2600, wy * 2600, stageSeedRes);
                            if (resNoise > 55000)
                            {
                                int resSelect = TerrainV6Math.ValueNoiseQ16((wx + 313) * 1400, (wy - 197) * 1400, stageSeedRes ^ 0x99887766u);
                                int mod = (resSelect >> 12) & 3;
                                cCode = mod == 0 ? TerrainCodeV6.OreMetal : (mod == 1 ? TerrainCodeV6.OreRare : (mod == 2 ? TerrainCodeV6.Oil : TerrainCodeV6.Ruin));
                            }
                            else if (rule.RuinMeltablePermille > 120 && resNoise > 50500)
                            {
                                cCode = TerrainCodeV6.Ruin;
                            }
                        }
                    }

                    // 6. 有机 WFC 废墟城镇：不规则中心广场 + 偏心侧翼可破坏半高掩体 CoverWall(17)
                    for (int k = 0; k < townZones.Length; k++)
                    {
                        MacroZoneV6 tz = Zones[townZones[k]];
                        int dx = wx - tz.Ax;
                        int dy = wy - tz.Ay;
                        int dSq = dx * dx + dy * dy;
                        if (dSq > tz.OuterRadius * tz.OuterRadius) continue;

                        if (dSq <= tz.Radius * tz.Radius)
                        {
                            // 清除城镇内残留阻挡崖体，确保巷道与广场 100% 畅通
                            if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff)
                            {
                                cCode = TerrainCodeV6.Buildable;
                                cTier = TerrainV6Height.TierBase0;
                            }

                            if ((pMask & 2) == 0)
                            {
                                int plazaR = math.max(5, tz.By & 0xFF);
                                int pOffX = ((tz.By >> 16) & 0x3F) - 16;
                                int pOffY = ((tz.By >> 22) & 0x3F) - 16;
                                float pdx = (wx + 0.5f) - (tz.Ax + pOffX);
                                float pdy = (wy + 0.5f) - (tz.Ay + pOffY);
                                float pDist = math.length(new float2(pdx, pdy));
                                float pAng = math.atan2(pdy, pdx);
                                float pPhase = (tz.SubSeed & 0xFFu) * 0.02454f;
                                float irregPlazaR = plazaR * (1.0f + 0.16f * math.sin(2.0f * pAng + pPhase) + 0.10f * math.cos(3.0f * pAng - pPhase));

                                if (pDist <= irregPlazaR)
                                {
                                    cCode = TerrainCodeV6.Buildable;
                                    cFlags |= TacticalFlagBits.ArenaFloor | TacticalFlagBits.NoPropScatter;
                                    pMask |= 4;

                                    // 在不规则广场外缘零星布置 3 组可破坏半高掩体（绝不挡道且簇间净距 >= 4m）
                                    if (plazaR >= 7 && rMask < 0.05f && pDist >= irregPlazaR - 2.3f && pDist <= irregPlazaR - 1.1f)
                                    {
                                        float normAng = (pAng + 3.14159265f) * (3.0f / 6.2831853f);
                                        float frac = normAng - math.floor(normAng);
                                        if (frac > 0.12f && frac < 0.24f)
                                        {
                                            cCode = TerrainCodeV6.CoverWall;
                                            cFlags |= TacticalFlagBits.CoverEdge;
                                        }
                                    }
                                }
                                else if (pDist <= irregPlazaR + 5.0f && (TerrainV6Math.Hash((uint)wx, (uint)wy, tz.SubSeed, 0x525542u) & 3u) == 0u)
                                {
                                    cCode = TerrainCodeV6.Ruin;
                                }
                            }
                        }
                    }

                    // 7. 废墟建筑圆形压平底座 LandmarkPad -> Ruin(5) + LandmarkFootprint | NoPropScatter
                    for (int k = 0; k < padZones.Length; k++)
                    {
                        MacroZoneV6 pz = Zones[padZones[k]];
                        if ((pMask & 2) != 0) break;
                        float pdx = (wx + 0.5f) - pz.Ax;
                        float pdy = (wy + 0.5f) - pz.Ay;
                        float r = pz.Radius;
                        if (pdx * pdx + pdy * pdy <= r * r)
                        {
                            cCode = TerrainCodeV6.Ruin;
                            cTier = TerrainV6Height.TierBase0;
                            cFlags |= TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.NoPropScatter;
                            pMask |= 4;
                            break;
                        }
                    }

                    // 8. 阵营竞技场 ArenaSite
                    for (int k = 0; k < arenaZones.Length; k++)
                    {
                        MacroZoneV6 z = Zones[arenaZones[k]];
                        long dx = wx - z.Ax;
                        long dy = wy - z.Ay;
                        int d = TerrainV6Math.IntSqrt(dx * dx + dy * dy);
                        if (d <= z.Radius)
                        {
                            pMask |= 4;
                            cFlags |= TacticalFlagBits.ArenaFloor | TacticalFlagBits.NoPropScatter;
                            cTier = TerrainV6Height.TierBase0;
                            if ((pMask & 2) == 0)
                            {
                                cCode = TerrainCodeV6.Buildable;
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
                            }
                            if (d <= 6) cFlags |= TacticalFlagBits.LandmarkFootprint;
                        }
                    }

                    // 9. 最高优先级执行五级起始保障（I-03: R12 洁净 / R24 金属+废墟+自然绿洲池 / R64 稀土 / R128 油井）
                    if (Planet.StartGuaranteeEnabled != 0)
                    {
                        if (distCore <= 28)
                        {
                            pMask |= 1;
                            if (distCore <= 12)
                            {
                                cCode = TerrainCodeV6.Buildable;
                                cTier = TerrainV6Height.TierBase0;
                                cellHazard = 0;
                                cFlags |= TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.NoPropScatter;
                            }
                            else
                            {
                                if (wx >= Planet.CoreX + 14 && wx <= Planet.CoreX + 17 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 1)
                                {
                                    cCode = TerrainCodeV6.OreMetal;
                                    cTier = TerrainV6Height.TierBase0;
                                }
                                else if (wx >= Planet.CoreX - 18 && wx <= Planet.CoreX - 14 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 2)
                                {
                                    cCode = TerrainCodeV6.Ruin;
                                    cTier = TerrainV6Height.TierBase0;
                                }
                                else if (wx >= Planet.CoreX - 2 && wx <= Planet.CoreX + 1 && wy >= Planet.CoreY + 15 && wy <= Planet.CoreY + 18)
                                {
                                    cCode = TerrainCodeV6.Water;
                                    cTier = TerrainV6Height.TierShallowWater;
                                }
                                else if (cCode == TerrainCodeV6.Cliff || cCode == TerrainCodeV6.LowCliff || cCode == TerrainCodeV6.DeepWater)
                                {
                                    cCode = TerrainCodeV6.Buildable;
                                    cTier = TerrainV6Height.TierBase0;
                                }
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

                    if (cellHazard > 0) cFlags |= TacticalFlagBits.HazardZone;

                    // 山脚滑坡碎石过渡带标记 CoverEdge（供 Shader 与散点自然衔接）
                    if (cCode == TerrainCodeV6.Buildable && slopeGrade >= 0.22f && slopeGrade < 0.44f)
                    {
                        cFlags |= TacticalFlagBits.CoverEdge;
                    }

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

            // ── Pass U1: 3x3 确定性形态学去噪与卡车窄缝清理（守 I-08，消除 1~2 格孤立碎崖/碎水/夹缝）──
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    if ((prot[idx] & 7) != 0) continue;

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

                    if ((c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff) && solidNeighbors <= 1)
                    {
                        code[idx] = TerrainCodeV6.Buildable;
                        tier[idx] = TerrainV6Height.TierBase0;
                    }
                    else if (c == TerrainCodeV6.Water && waterNeighbors <= 1)
                    {
                        code[idx] = TerrainCodeV6.Coast;
                        tier[idx] = TerrainV6Height.TierBase0;
                    }
                    else if (c == TerrainCodeV6.Buildable)
                    {
                        bool hPinch = IsSolid(tempCode[y * W + (x - 1)]) && IsSolid(tempCode[y * W + (x + 1)]);
                        bool vPinch = IsSolid(tempCode[(y - 1) * W + x]) && IsSolid(tempCode[(y + 1) * W + x]);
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

            // ── Pass U2: 确保所有紧邻水面的非保护可走格标为 Coast(12)，及紧邻崖体平地置 CoverEdge ──
            for (int i = 0; i < N; i++) tempCode[i] = code[i];
            for (int y = 1; y < W - 1; y++)
            {
                for (int x = 1; x < W - 1; x++)
                {
                    int idx = y * W + x;
                    byte c = tempCode[idx];
                    if (c == TerrainCodeV6.Buildable && (prot[idx] & 7) == 0)
                    {
                        bool touchesWater =
                            IsPureWater(tempCode[y * W + (x - 1)]) ||
                            IsPureWater(tempCode[y * W + (x + 1)]) ||
                            IsPureWater(tempCode[(y - 1) * W + x]) ||
                            IsPureWater(tempCode[(y + 1) * W + x]);
                        if (touchesWater)
                        {
                            code[idx] = TerrainCodeV6.Coast;
                            tier[idx] = TerrainV6Height.TierBase0;
                        }
                    }
                    if (!IsCliffCode(c) && !IsWaterLike(c))
                    {
                        if (IsCliffCode(tempCode[y * W + (x - 1)]) ||
                            IsCliffCode(tempCode[y * W + (x + 1)]) ||
                            IsCliffCode(tempCode[(y - 1) * W + x]) ||
                            IsCliffCode(tempCode[(y + 1) * W + x]))
                        {
                            flags[idx] |= TacticalFlagBits.CoverEdge;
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
                    byte edge4 = ComputeEdgeMask4(code, tier, wx, wy, W, c, tier[wIdx]);
                    byte erBlend = (byte)math.clamp((int)math.round(erosions[wIdx] * 15.0f), 0, 15);
                    byte blend4 = (byte)math.max(edge4 != 0 ? 12 : 0, (int)erBlend);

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
                    byte erBlend = (byte)math.clamp((int)math.round(erosions[wIdx] * 15.0f), 0, 15);
                    byte blend4 = (byte)math.max(edge4 != 0 ? 12 : 0, (int)erBlend);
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
                        255);
                }
            }

            heights.Dispose();
            roadMasks.Dispose();
            erosions.Dispose();
            flatPads.Dispose();
            code.Dispose();
            hazard.Dispose();
            biome.Dispose();
            tier.Dispose();
            relief.Dispose();
            flags.Dispose();
            prot.Dispose();
            tempCode.Dispose();
            localZones.Dispose();
            townZones.Dispose();
            padZones.Dispose();
            arenaZones.Dispose();
            lakeZones.Dispose();
            biomeLut.Dispose();
        }

        private static byte EncodeHeightLow5(float hMeters)
        {
            // 将连续高度量化到 0..31 存入低 5 位作为辅助微起伏语义
            float norm = math.saturate((hMeters + 1.0f) / 14.0f);
            return (byte)math.clamp((int)math.round(norm * 31.0f), 0, 31);
        }

        private static bool IsSolid(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff || c == TerrainCodeV6.Meltpit;

        private static bool IsCliffCode(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff;

        private static bool IsPureWater(byte c) =>
            c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater;

        private static bool IsWaterLike(byte c) =>
            c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater || c == TerrainCodeV6.Coast;

        private static byte ComputeEdgeMask4(NativeArray<byte> code, NativeArray<byte> tier, int x, int y, int w, byte center, byte centerTier)
        {
            byte m = 0;
            if (code[(y + 1) * w + x] != center || tier[(y + 1) * w + x] != centerTier) m |= 1; // N
            if (code[y * w + (x + 1)] != center || tier[y * w + (x + 1)] != centerTier) m |= 2; // E
            if (code[(y - 1) * w + x] != center || tier[(y - 1) * w + x] != centerTier) m |= 4; // S
            if (code[y * w + (x - 1)] != center || tier[y * w + (x - 1)] != centerTier) m |= 8; // W
            return m;
        }
    }
}
