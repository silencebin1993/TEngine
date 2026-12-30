using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 单次 Burst Job：在内部 42x42 扩展 Halo (Allocator.Temp) 内基于 TerrainV6ContinuousField（FastNoiseLite + 解析水力侵蚀）
    /// 生成连续自然起伏地形对应的 32x32 逻辑地形码/危害/4B 语义、34x34 RGBA8 点采样控制图与 34x34 RGBA8 双线性连续权重图；
    /// 彻底消灭 32m Chunk / 128m 空间桶 1px Halo 接缝误差与等高线矿脉斑马条带，与区块访问顺序严格无关（FGR-GEN-002）。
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
        [WriteOnly] public NativeArray<Color32> OutBlendPixels34;   // 34x34 RGBA8 (FilterMode.Bilinear): r=roadMask, g=jungleW, b=meadowW, a=featureSoft

        public void Execute()
        {
            // 内部扩展 5 格 Halo (42x42)，保证经 S2 斜率 + U1 去噪 + U2 岸线 + EdgeMask4 四步后，
            // 输出的 34x34 ControlPixels34 与 BlendPixels34 1px 邻边在任意相邻区块间 100% 逐字节一致！
            const int CS = TerrainV6Const.ChunkSize; // 32
            const int IntHalo = 5;
            const int W = CS + IntHalo * 2;          // 42
            const int N = W * W;                     // 1764
            const float waterY = TerrainV6Const.DefaultWaterLevelY; // -0.45f

            var heights = new NativeArray<float>(N, Allocator.Temp);
            var roadMasks = new NativeArray<float>(N, Allocator.Temp);
            var erosions = new NativeArray<float>(N, Allocator.Temp);
            var flatPads = new NativeArray<float>(N, Allocator.Temp);
            var jungleWs = new NativeArray<float>(N, Allocator.Temp);
            var meadowWs = new NativeArray<float>(N, Allocator.Temp);
            var featureSofts = new NativeArray<float>(N, Allocator.Temp);

            var code = new NativeArray<byte>(N, Allocator.Temp);
            var hazard = new NativeArray<byte>(N, Allocator.Temp);
            var biome = new NativeArray<byte>(N, Allocator.Temp);
            var tier = new NativeArray<byte>(N, Allocator.Temp);
            var relief = new NativeArray<byte>(N, Allocator.Temp);
            var flags = new NativeArray<byte>(N, Allocator.Temp);
            var prot = new NativeArray<byte>(N, Allocator.Temp); // bit0=Start, bit1=Road, bit2=Anchor/Arena/Pad, bit3=Water
            var tempCode = new NativeArray<byte>(N, Allocator.Temp);

            int minWx = ChunkX * CS - IntHalo;
            int minWy = ChunkY * CS - IntHalo;
            int maxWx = minWx + W - 1;
            int maxWy = minWy + W - 1;

            // 收集并排序命中本 42x42 工作区的全部 CSR 空间桶 Zone（跨区块逐比特一致）
            var localZones = new NativeList<int>(32, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                minWx, minWy, maxWx, maxWy, ref localZones);

            var townZones = new NativeList<int>(4, Allocator.Temp);
            var padZones = new NativeList<int>(16, Allocator.Temp);
            var arenaZones = new NativeList<int>(4, Allocator.Temp);
            var lakeZones = new NativeList<int>(4, Allocator.Temp);
            var ruralRoadZones = new NativeList<int>(12, Allocator.Temp);
            var wideRoadZones = new NativeList<int>(8, Allocator.Temp);

            for (int k = 0; k < localZones.Length; k++)
            {
                int zi = localZones[k];
                MacroZoneV6 z = Zones[zi];
                switch (z.Kind)
                {
                    case MacroZoneKind.RuinTownBounds: townZones.Add(zi); break;
                    case MacroZoneKind.LandmarkPad: padZones.Add(zi); break;
                    case MacroZoneKind.ArenaSite: arenaZones.Add(zi); break;
                    case MacroZoneKind.LakeBasin: lakeZones.Add(zi); break;
                    case MacroZoneKind.RoadCorridor:
                        if (z.Radius <= 2) ruralRoadZones.Add(zi);
                        else wideRoadZones.Add(zi);
                        break;
                    case MacroZoneKind.FlattenCorridor:
                        wideRoadZones.Add(zi);
                        break;
                }
            }

            uint stageSeedMeso = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.BiomeGrammar, Planet.GenVersion);
            uint stageSeedRes = TerrainV6Math.DeriveStageSeed(PlanetSeed, (uint)GenPassOp.ResourceCluster, Planet.GenVersion);
            int seedMetal = unchecked((int)(stageSeedRes ^ 0x4D45544Cu));
            int seedRare = unchecked((int)(stageSeedRes ^ 0x52415245u));
            int seedOil = unchecked((int)(stageSeedRes ^ 0x4F494C53u));
            int seedRuin = unchecked((int)(stageSeedRes ^ 0x5255494Eu));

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
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            bool anyTreeEligibleBiome = false;

            // ── Pass S1: 批量求值唯一真源连续高度场与连续生态权重（单次外提 eco 零拷贝透传） ──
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
                        in eco,
                        wx,
                        wz,
                        out float er,
                        out float rMask,
                        out _,
                        out float padMask,
                        out byte bId,
                        out byte haz,
                        out byte isOc,
                        out float jW,
                        out float mW,
                        out _);

                    heights[idx] = h;
                    roadMasks[idx] = rMask;
                    erosions[idx] = er;
                    flatPads[idx] = padMask;
                    biome[idx] = bId;
                    hazard[idx] = haz;
                    jungleWs[idx] = jW;
                    meadowWs[idx] = mW;
                    if (!anyTreeEligibleBiome && isOc == 0 &&
                        (bId == BiomeIdV6.TemperateValley || bId == BiomeIdV6.ReturnValley ||
                         bId == BiomeIdV6.OvergrownJungle || mW > 0.05f || jW > 0.05f))
                    {
                        anyTreeEligibleBiome = true;
                    }
                }
            }

            // ── Pass S2: 基于连续高度与真实斜率推导逻辑码 TerrainCodeV6、有机矿斑 featureSoft 与五级起始保障 ──
            // 最外 1 环仅作 heights 中心差分边界，不入 U1/U2 判定
            bool anyFeatureSoft = false;
            for (int ly = 1; ly < W - 1; ly++)
            {
                int wy = minWy + ly;
                float wzF = wy + 0.5f;
                int row = ly * W;
                int rowD = (ly - 1) * W;
                int rowU = (ly + 1) * W;
                const float spanZ = 2.0f;

                for (int lx = 1; lx < W - 1; lx++)
                {
                    int wx = minWx + lx;
                    float wxF = wx + 0.5f;
                    int idx = row + lx;
                    float h = heights[idx];
                    float rMask = roadMasks[idx];
                    float padMask = flatPads[idx];
                    byte cellBiome = biome[idx];
                    byte cellHazard = hazard[idx];

                    float hL = heights[row + (lx - 1)];
                    float hR = heights[row + (lx + 1)];
                    float hD = heights[rowD + lx];
                    float hU = heights[rowU + lx];
                    const float spanX = 2.0f;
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
                    float featSoft = 0f;

                    // 1. 弯曲主干道 / 城镇街网（逻辑 Road 仍严格 rMask >= 0.48f）
                    if (rMask >= 0.48f)
                    {
                        cCode = TerrainCodeV6.Road;
                        cTier = TerrainV6Height.TierBase0;
                        cFlags |= TacticalFlagBits.MainCorridor | TacticalFlagBits.NoPropScatter;
                        pMask |= 2;
                    }
                    // 2. 连续水域与自然缓坡岸带（WaterLevelY = -0.45f）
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
                        cCode = TerrainCodeV6.Coast;
                        cTier = TerrainV6Height.TierBase0;
                    }
                    // 3. 自然小山包与高海拔缓坡保持可通行 Buildable；仅真实陡坡才判定为 LowCliff/Cliff（避免封死 mem_letters 等遗迹通路）
                    else if (padMask < 0.35f)
                    {
                        if (slopeGrade >= 0.68f || (h >= 12.0f && slopeGrade >= 0.48f))
                        {
                            cCode = TerrainCodeV6.Cliff;
                            cTier = (byte)(h >= 5.0f ? TerrainV6Height.TierHighCliff : TerrainV6Height.TierPlateau1);
                            cFlags |= TacticalFlagBits.HighGround;
                        }
                        else if (slopeGrade >= 0.48f)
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

                    // 5. 生态中观微语法 + 3 个独立域翘曲 OpenSimplex2S 有机矿斑场（彻底消灭平行紫条与阴阳脸）
                    if (cCode == TerrainCodeV6.Buildable && pMask == 0 && padMask < 0.35f && slopeGrade < 0.26f)
                    {
                        BiomeRuleBlittable rule = biomeLut[cellBiome & 0x0F];
                        if (cellBiome == BiomeIdV6.ShatteredCity)
                        {
                            int gx = (wx + wy / 2) & 15;
                            int gy = (wy - wx / 2) & 15;
                            if (gx >= 6 && gx <= 13 && gy >= 6 && gy <= 13)
                            {
                                uint bh = TerrainV6Math.Hash((uint)(wx >> 4), (uint)(wy >> 4), 1u, stageSeedMeso);
                                if ((bh & 3u) == 0u) { cCode = TerrainCodeV6.Ruin; featSoft = 0.85f; }
                                else if ((gx == 6 || gy == 6) && (bh & 7u) == 1u && (gx % 3 == 0 || gy % 3 == 0)) cCode = TerrainCodeV6.CoverWall;
                            }
                        }

                        if (cCode == TerrainCodeV6.Buildable && distCore > 28 &&
                            lx >= IntHalo - 2 && lx <= IntHalo + CS + 1 &&
                            ly >= IntHalo - 2 && ly <= IntHalo + CS + 1)
                        {
                            // 单次共享域翘曲坐标，分别偏移采样 3 个完全独立种子（金属/稀土/原油互不粘连，零斑马条带）
                            float2 wRes = TerrainV6FastNoise.DomainWarp2D(seedMetal, wxF, wzF, 1.0f / 29.0f, 5.4f, 1);

                            float vM = TerrainV6FastNoise.OpenSimplex2S(seedMetal + 17, wRes.x * (1.0f / 18.5f), wRes.y * (1.0f / 18.5f));
                            float sM = TerrainV6FastNoise.Smoothstep(0.42f, 0.78f, vM);

                            float vR = TerrainV6FastNoise.OpenSimplex2S(seedRare + 31, (wRes.x + 137.3f) * (1.0f / 20.0f), (wRes.y - 89.7f) * (1.0f / 20.0f));
                            float sR = TerrainV6FastNoise.Smoothstep(0.46f, 0.82f, vR);

                            float vO = TerrainV6FastNoise.OpenSimplex2S(seedOil + 53, (wRes.x - 211.9f) * (1.0f / 19.5f), (wRes.y + 173.1f) * (1.0f / 19.5f));
                            float sO = TerrainV6FastNoise.Smoothstep(0.48f, 0.82f, vO);

                            if (vM > 0.65f)
                            {
                                cCode = TerrainCodeV6.OreMetal;
                                featSoft = math.max(featSoft, sM);
                            }
                            else if (vR > 0.69f && vM < 0.48f)
                            {
                                cCode = TerrainCodeV6.OreRare;
                                featSoft = math.max(featSoft, sR);
                            }
                            else if (vO > 0.70f && vM < 0.48f && vR < 0.52f)
                            {
                                cCode = TerrainCodeV6.Oil;
                                featSoft = math.max(featSoft, sO);
                            }
                            else
                            {
                                // 矿斑边缘宽柔渐隐权重（消除原 *0.45 边界断崖跳变，完全不改变逻辑地形码）
                                featSoft = math.max(featSoft, math.max(sM, math.max(sR, sO)) * 0.82f);
                                if (rule.RuinMeltablePermille > 120)
                                {
                                    float vU = TerrainV6FastNoise.OpenSimplex2S(seedRuin, wxF * (1.0f / 22.0f), wzF * (1.0f / 22.0f));
                                    if (vU > 0.68f)
                                    {
                                        cCode = TerrainCodeV6.Ruin;
                                        featSoft = math.max(featSoft, TerrainV6FastNoise.Smoothstep(0.46f, 0.80f, vU));
                                    }
                                }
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
                                float pdx = wxF - (tz.Ax + pOffX);
                                float pdy = wzF - (tz.Ay + pOffY);
                                float pDist = math.length(new float2(pdx, pdy));
                                float pAng = math.atan2(pdy, pdx);
                                float pPhase = (tz.SubSeed & 0xFFu) * 0.02454f;
                                float irregPlazaR = plazaR * (1.0f + 0.16f * math.sin(2.0f * pAng + pPhase) + 0.10f * math.cos(3.0f * pAng - pPhase));

                                if (pDist <= irregPlazaR)
                                {
                                    cCode = TerrainCodeV6.Buildable;
                                    cFlags |= TacticalFlagBits.ArenaFloor | TacticalFlagBits.NoPropScatter;
                                    pMask |= 4;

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
                                else if (pDist <= irregPlazaR + 5.0f)
                                {
                                    float vDebris = TerrainV6FastNoise.OpenSimplex2S(unchecked((int)tz.SubSeed) ^ 0x525542, wxF * 0.18f, wzF * 0.18f);
                                    if (vDebris > 0.42f)
                                    {
                                        cCode = TerrainCodeV6.Ruin;
                                        featSoft = math.max(featSoft, TerrainV6FastNoise.Smoothstep(0.20f, 0.65f, vDebris));
                                    }
                                }
                            }
                        }
                    }

                    // 7. 废墟建筑圆形压平底座 LandmarkPad -> Ruin(5) + 外缘 2.8m 平滑柔化 featureSoft
                    for (int k = 0; k < padZones.Length; k++)
                    {
                        MacroZoneV6 pz = Zones[padZones[k]];
                        if ((pMask & 2) != 0) break;
                        float d = math.length(new float2(wxF - pz.Ax, wzF - pz.Ay));
                        float r = pz.Radius;
                        if (d <= r + 3.2f)
                        {
                            float pSoft = 1.0f - TerrainV6FastNoise.Smoothstep(math.max(1.0f, r - 0.8f), r + 2.8f, d);
                            featSoft = math.max(featSoft, pSoft);
                            if (d <= r)
                            {
                                cCode = TerrainCodeV6.Ruin;
                                cTier = TerrainV6Height.TierBase0;
                                cFlags |= TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.NoPropScatter;
                                pMask |= 4;
                            }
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
                                        featSoft = math.max(featSoft, 0.85f);
                                    }
                                }
                            }
                            if (d <= 6) cFlags |= TacticalFlagBits.LandmarkFootprint;
                        }
                    }

                    // 9. 最高优先级执行五级起始保障（I-03: R12 洁净 / R24 金属+废墟+自然绿洲池 / R64 稀土 / R128 油井）并附柔化边缘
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
                                float dM = math.length(new float2(wxF - (Planet.CoreX + 16.0f), wzF - (Planet.CoreY - 0.0f)));
                                float dU = math.length(new float2(wxF - (Planet.CoreX - 16.0f), wzF - (Planet.CoreY + 0.5f)));
                                if (dM < 4.5f) featSoft = math.max(featSoft, 1.0f - TerrainV6FastNoise.Smoothstep(1.6f, 4.2f, dM));
                                if (dU < 5.0f) featSoft = math.max(featSoft, 1.0f - TerrainV6FastNoise.Smoothstep(2.0f, 4.8f, dU));

                                if (wx >= Planet.CoreX + 14 && wx <= Planet.CoreX + 17 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 1)
                                {
                                    cCode = TerrainCodeV6.OreMetal;
                                    cTier = TerrainV6Height.TierBase0;
                                    featSoft = math.max(featSoft, 0.85f);
                                }
                                else if (wx >= Planet.CoreX - 18 && wx <= Planet.CoreX - 14 && wy >= Planet.CoreY - 2 && wy <= Planet.CoreY + 2)
                                {
                                    cCode = TerrainCodeV6.Ruin;
                                    cTier = TerrainV6Height.TierBase0;
                                    featSoft = math.max(featSoft, 0.85f);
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
                            float dR = math.length(new float2(wxF - (Planet.CoreX + 38.0f), wzF - (Planet.CoreY + 38.0f)));
                            if (dR < 4.5f) featSoft = math.max(featSoft, 1.0f - TerrainV6FastNoise.Smoothstep(1.6f, 4.2f, dR));
                            if (wx >= Planet.CoreX + 36 && wx <= Planet.CoreX + 39 && wy >= Planet.CoreY + 36 && wy <= Planet.CoreY + 39)
                            {
                                cCode = TerrainCodeV6.OreRare;
                                cTier = TerrainV6Height.TierBase0;
                                featSoft = math.max(featSoft, 0.85f);
                            }
                        }
                        else if (distCore <= 128)
                        {
                            float dO = math.length(new float2(wxF - (Planet.CoreX - 86.0f), wzF - (Planet.CoreY - 10.0f)));
                            if (dO < 4.5f) featSoft = math.max(featSoft, 1.0f - TerrainV6FastNoise.Smoothstep(1.6f, 4.2f, dO));
                            if (wx >= Planet.CoreX - 88 && wx <= Planet.CoreX - 84 && wy >= Planet.CoreY - 12 && wy <= Planet.CoreY - 9)
                            {
                                cCode = TerrainCodeV6.Oil;
                                cTier = TerrainV6Height.TierBase0;
                                featSoft = math.max(featSoft, 0.85f);
                            }
                        }
                    }

                    if (cellHazard > 0) cFlags |= TacticalFlagBits.HazardZone;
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
                    float clampedSoft = math.saturate(featSoft);
                    featureSofts[idx] = clampedSoft;
                    if (clampedSoft > 0f) anyFeatureSoft = true;
                    tempCode[idx] = cCode;
                }
            }

            // ── Pass U1: 纯局部对称 3x3 确定性形态学去噪与卡车窄缝清理（2..W-3，零跨块不对称副作用）──
            for (int y = 2; y < W - 2; y++)
            {
                for (int x = 2; x < W - 2; x++)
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
                    else if (IsSolid(c))
                    {
                        // 纯对称读本地判定：若右侧 (x+1) 为水平 1 格窄缝或上方 (y+1) 为竖向 1 格窄缝，则清本壁格（不写邻格，跨块严格对称）
                        bool clearForHPinch = tempCode[y * W + (x + 1)] == TerrainCodeV6.Buildable && IsSolid(tempCode[y * W + (x + 2)]);
                        bool clearForVPinch = tempCode[(y + 1) * W + x] == TerrainCodeV6.Buildable && IsSolid(tempCode[(y + 2) * W + x]);
                        if (clearForHPinch || clearForVPinch)
                        {
                            code[idx] = TerrainCodeV6.Buildable;
                            tier[idx] = TerrainV6Height.TierBase0;
                        }
                    }
                }
            }

            // ── Pass U2: 纯局部对称岸线标 Coast(12) 与崖脚 CoverEdge（3..W-4）──
            for (int i = 0; i < N; i++) tempCode[i] = code[i];
            for (int y = 3; y < W - 3; y++)
            {
                for (int x = 3; x < W - 3; x++)
                {
                    int idx = y * W + x;
                    byte c = tempCode[idx];
                    bool isCoastEligible = (c == TerrainCodeV6.Buildable && (flags[idx] & TacticalFlagBits.LandmarkFootprint) == 0)
                                           || ((c == TerrainCodeV6.OreMetal || c == TerrainCodeV6.OreRare || c == TerrainCodeV6.Oil || c == TerrainCodeV6.Ruin || c == TerrainCodeV6.Scorched) && (prot[idx] & 1) == 0);
                    if (isCoastEligible && (prot[idx] & 2) == 0)
                    {
                        bool touchesWater =
                            IsPureWater(tempCode[y * W + (x - 1)]) ||
                            IsPureWater(tempCode[y * W + (x + 1)]) ||
                            IsPureWater(tempCode[(y - 1) * W + x]) ||
                            IsPureWater(tempCode[(y + 1) * W + x]) ||
                            IsPureWater(tempCode[(y - 1) * W + (x - 1)]) ||
                            IsPureWater(tempCode[(y - 1) * W + (x + 1)]) ||
                            IsPureWater(tempCode[(y + 1) * W + (x - 1)]) ||
                            IsPureWater(tempCode[(y + 1) * W + (x + 1)]);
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

            // ── 输出 32x32 逻辑与 4B 语义层（中心 [IntHalo .. IntHalo+31] = [5..36]）──
            for (int ly = 0; ly < CS; ly++)
            {
                int wy = ly + IntHalo;
                for (int lx = 0; lx < CS; lx++)
                {
                    int wx = lx + IntHalo;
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

            // ── Pass U2.5: 对纯视觉 featureSofts 做 1 遍对称 3x3 高斯平滑 + 0 显存林下枯叶腐殖通道 (OutBlendPixels34.a) ──
            const int Ctrl = TerrainV6Const.ControlSize; // 34
            var chunkTrees = new NativeList<EcoTreeInstance>(32, Allocator.Temp);
            float driplineExpand = math.clamp(eco.CanopyDriplineExpand, 0.85f, 1.45f);
            if (anyTreeEligibleBiome && eco.CopseDensityScale > 0.001f)
            {
                // 精确覆盖非圆多瓣冠幅外径（最大老橡 4.65*1.41*driplineExpand*1.32），零截断且稳控 avgChunkMs
                float treeSearchPad = math.clamp(6.6f * driplineExpand * 1.32f, 8.8f, 11.5f);
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in Planet,
                    PlanetSeed,
                    HasOceanZone,
                    in OceanZone,
                    in Zones,
                    in BucketRanges,
                    in BucketZoneIndices,
                    in RuntimeOverrides,
                    in eco,
                    minWx + (IntHalo - 1),
                    minWy + (IntHalo - 1),
                    minWx + (IntHalo - 1) + Ctrl,
                    minWy + (IntHalo - 1) + Ctrl,
                    treeSearchPad,
                    ref chunkTrees);
            }
            bool hasChunkTrees = chunkTrees.Length > 0;
            NativeArray<EcoTreeInstance> chunkTreeArr = chunkTrees.AsArray();

            // 预计算紧致树冠世界 AABB 与乡野路世界 AABB，内层 34x34 像素循环 100% 逐比特等价早退
            float treeMinX = float.MaxValue, treeMaxX = float.MinValue;
            float treeMinZ = float.MaxValue, treeMaxZ = float.MinValue;
            if (hasChunkTrees)
            {
                for (int ti = 0; ti < chunkTreeArr.Length; ti++)
                {
                    EcoTreeInstance tr = chunkTreeArr[ti];
                    float reach = math.max(2.0f, tr.CanopyRadiusM * driplineExpand * 1.38f + 0.1f);
                    treeMinX = math.min(treeMinX, tr.PosXZ.x - reach);
                    treeMaxX = math.max(treeMaxX, tr.PosXZ.x + reach);
                    treeMinZ = math.min(treeMinZ, tr.PosXZ.y - reach);
                    treeMaxZ = math.max(treeMaxZ, tr.PosXZ.y + reach);
                }
            }

            bool hasRuralRoads = ruralRoadZones.Length > 0;
            float ruralMinX = float.MaxValue, ruralMaxX = float.MinValue;
            float ruralMinZ = float.MaxValue, ruralMaxZ = float.MinValue;
            if (hasRuralRoads)
            {
                for (int ri = 0; ri < ruralRoadZones.Length; ri++)
                {
                    MacroZoneV6 rz = Zones[ruralRoadZones[ri]];
                    ruralMinX = math.min(ruralMinX, math.min(rz.Ax, rz.Bx) - 3.0f);
                    ruralMaxX = math.max(ruralMaxX, math.max(rz.Ax, rz.Bx) + 3.0f);
                    ruralMinZ = math.min(ruralMinZ, math.min(rz.Ay, rz.By) - 3.0f);
                    ruralMaxZ = math.max(ruralMaxZ, math.max(rz.Ay, rz.By) + 3.0f);
                }
            }

            if (anyFeatureSoft)
            {
                var smoothFeat = new NativeArray<float>(N, Allocator.Temp);
                for (int y = 3; y < W - 3; y++)
                {
                    int r0 = (y - 1) * W;
                    int r1 = y * W;
                    int r2 = (y + 1) * W;
                    for (int x = 3; x < W - 3; x++)
                    {
                        float f0 = featureSofts[r0 + x - 1] + featureSofts[r0 + x] * 2f + featureSofts[r0 + x + 1];
                        float f1 = featureSofts[r1 + x - 1] * 2f + featureSofts[r1 + x] * 4f + featureSofts[r1 + x + 1] * 2f;
                        float f2 = featureSofts[r2 + x - 1] + featureSofts[r2 + x] * 2f + featureSofts[r2 + x + 1];
                        float sum = f0 + f1 + f2;
                        if (sum > 0f) smoothFeat[r1 + x] = math.saturate(sum * (1.0f / 16.0f));
                    }
                }
                for (int cy = 0; cy < Ctrl; cy++)
                {
                    int wy = cy + (IntHalo - 1); // [4..37]
                    float wzF = (minWy + wy) + 0.5f;
                    bool treeZHit = hasChunkTrees && wzF >= treeMinZ && wzF <= treeMaxZ;
                    bool ruralZHit = hasRuralRoads && wzF >= ruralMinZ && wzF <= ruralMaxZ;
                    for (int cx = 0; cx < Ctrl; cx++)
                    {
                        int wx = cx + (IntHalo - 1); // [4..37]
                        float wxF = (minWx + wx) + 0.5f;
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

                        byte smoothByte = (byte)math.clamp((int)math.round(smoothFeat[wIdx] * 255.0f), 0, 255);
                        bool nearSoftFeat = smoothByte > 0 && HasSoftFeatureIn3x3(code, wx, wy, W);
                        byte alphaByte = nearSoftFeat ? smoothByte : (byte)0;
                        // 严禁在近矿脉/废墟格（nearSoftFeat）混入树冠腐殖值，彻底断绝树冠与 1m 矿脉撞车产生的方形暗斑！
                        if (!nearSoftFeat && treeZHit && wxF >= treeMinX && wxF <= treeMaxX &&
                            !IsSoftFeatureCode(c) && c != TerrainCodeV6.Water && c != TerrainCodeV6.DeepWater)
                        {
                            TerrainEcologyField.EvaluateCrownCoverAndUnderstory(
                                new float2(wxF, wzF), in chunkTreeArr, in eco,
                                out float crownCover01, out _, out _, out _, out _);
                            alphaByte = (byte)math.clamp((int)math.round(crownCover01 * 255.0f), 0, 255);
                        }

                        float rawRoadM = roadMasks[wIdx];
                        float visualRoadR = (ruralZHit && rawRoadM > 0.002f && wxF >= ruralMinX && wxF <= ruralMaxX)
                            ? ComputeVisualRoadRamp(rawRoadM, wxF, wzF, in Zones, in ruralRoadZones, in wideRoadZones, in townZones)
                            : rawRoadM;

                        OutBlendPixels34[cIdx] = new Color32(
                            (byte)math.clamp((int)math.round(visualRoadR * 255.0f), 0, 255),
                            (byte)math.clamp((int)math.round(jungleWs[wIdx] * 255.0f), 0, 255),
                            (byte)math.clamp((int)math.round(meadowWs[wIdx] * 255.0f), 0, 255),
                            alphaByte);
                    }
                }
                smoothFeat.Dispose();
            }
            else
            {
                for (int cy = 0; cy < Ctrl; cy++)
                {
                    int wy = cy + (IntHalo - 1);
                    float wzF = (minWy + wy) + 0.5f;
                    bool treeZHit = hasChunkTrees && wzF >= treeMinZ && wzF <= treeMaxZ;
                    bool ruralZHit = hasRuralRoads && wzF >= ruralMinZ && wzF <= ruralMaxZ;
                    for (int cx = 0; cx < Ctrl; cx++)
                    {
                        int wx = cx + (IntHalo - 1);
                        float wxF = (minWx + wx) + 0.5f;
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

                        byte alphaByte = 0;
                        if (treeZHit && wxF >= treeMinX && wxF <= treeMaxX &&
                            c != TerrainCodeV6.Water && c != TerrainCodeV6.DeepWater)
                        {
                            TerrainEcologyField.EvaluateCrownCoverAndUnderstory(
                                new float2(wxF, wzF), in chunkTreeArr, in eco,
                                out float crownCover01, out _, out _, out _, out _);
                            alphaByte = (byte)math.clamp((int)math.round(crownCover01 * 255.0f), 0, 255);
                        }

                        float rawRoadM = roadMasks[wIdx];
                        float visualRoadR = (ruralZHit && rawRoadM > 0.002f && wxF >= ruralMinX && wxF <= ruralMaxX)
                            ? ComputeVisualRoadRamp(rawRoadM, wxF, wzF, in Zones, in ruralRoadZones, in wideRoadZones, in townZones)
                            : rawRoadM;

                        OutBlendPixels34[cIdx] = new Color32(
                            (byte)math.clamp((int)math.round(visualRoadR * 255.0f), 0, 255),
                            (byte)math.clamp((int)math.round(jungleWs[wIdx] * 255.0f), 0, 255),
                            (byte)math.clamp((int)math.round(meadowWs[wIdx] * 255.0f), 0, 255),
                            alphaByte);
                    }
                }
            }
            chunkTrees.Dispose();

            heights.Dispose();
            roadMasks.Dispose();
            erosions.Dispose();
            flatPads.Dispose();
            jungleWs.Dispose();
            meadowWs.Dispose();
            featureSofts.Dispose();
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
            ruralRoadZones.Dispose();
            wideRoadZones.Dispose();
            biomeLut.Dispose();
        }

        /// <summary>
        /// ECO-R11 乡野双道车辙线性距离坡道编码：仅在视觉 BlendTex.r 输出 saturate(1 - d / 2.40m)，
        /// 供地表 Shader 精确反算距路中线距离 estDistToCenterM = (1 - r) * 2.40m（0m=中央草脊，±0.75m=双车辙，2.40m=草坡）；
        /// 城镇街网、主干宽路与逻辑 TerrainCodeV6.Road 保持 100% 原样不变。
        /// </summary>
        private static float ComputeVisualRoadRamp(
            float rawRoadMask,
            float wx,
            float wz,
            in NativeArray<MacroZoneV6> zones,
            in NativeList<int> ruralRoadZones,
            in NativeList<int> wideRoadZones,
            in NativeList<int> townZones)
        {
            if (rawRoadMask <= 0.002f || ruralRoadZones.Length == 0)
            {
                return rawRoadMask;
            }

            // 城镇内部街道保持原平顶掩码，不套乡野双车辙
            for (int k = 0; k < townZones.Length; k++)
            {
                MacroZoneV6 tz = zones[townZones[k]];
                float dx = wx - tz.Ax;
                float dz = wz - tz.Ay;
                float guardR = tz.Radius + 2.5f;
                if (dx * dx + dz * dz <= guardR * guardR)
                {
                    return rawRoadMask;
                }
            }

            // 若邻近主干宽路或平整廊道，保持主干路原掩码
            for (int k = 0; k < wideRoadZones.Length; k++)
            {
                MacroZoneV6 wzZone = zones[wideRoadZones[k]];
                float halfW = math.max(2.5f, (float)wzZone.Radius);
                if (DistToSegment2D(wx, wz, wzZone.Ax, wzZone.Ay, wzZone.Bx, wzZone.By) <= halfW + 1.85f)
                {
                    return rawRoadMask;
                }
            }

            float bestRuralDist = 1e6f;
            for (int k = 0; k < ruralRoadZones.Length; k++)
            {
                MacroZoneV6 rz = zones[ruralRoadZones[k]];
                float d = DistToSegment2D(wx, wz, rz.Ax, rz.Ay, rz.Bx, rz.By);
                if (d < bestRuralDist)
                {
                    bestRuralDist = d;
                }
            }

            return bestRuralDist <= 2.95f ? math.saturate(1.0f - bestRuralDist * (1.0f / 2.40f)) : rawRoadMask;
        }

        private static float DistToSegment2D(float px, float pz, float ax, float az, float bx, float bz)
        {
            float abx = bx - ax;
            float abz = bz - az;
            float lenSq = abx * abx + abz * abz;
            if (lenSq <= 1e-6f)
            {
                return math.length(new float2(px - ax, pz - az));
            }
            float t = math.saturate(((px - ax) * abx + (pz - az) * abz) / lenSq);
            float cx = ax + abx * t;
            float cz = az + abz * t;
            return math.length(new float2(px - cx, pz - cz));
        }

        private static byte EncodeHeightLow5(float hMeters)
        {
            float norm = math.saturate((hMeters + 1.0f) / 26.0f);
            return (byte)math.clamp((int)math.round(norm * 31.0f), 0, 31);
        }

        private static bool IsSolid(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff || c == TerrainCodeV6.Meltpit;

        private static bool IsCliffCode(byte c) =>
            c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff;

        private static bool IsPureWater(byte c) =>
            c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater;

        private static bool IsSoftFeatureCode(byte c) =>
            c == TerrainCodeV6.OreMetal || c == TerrainCodeV6.OreRare ||
            c == TerrainCodeV6.Oil || c == TerrainCodeV6.Ruin;

        private static bool HasSoftFeatureIn3x3(NativeArray<byte> code, int x, int y, int w)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                int r = (y + dy) * w;
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (IsSoftFeatureCode(code[r + x + dx])) return true;
                }
            }
            return false;
        }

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
