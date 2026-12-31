// TerrainV6EcologySampler — Deterministic cross-chunk/cross-tile bridge connecting
// TerrainV6ContinuousField with TerrainEcologyKit (ECO-R01 .. ECO-R12).
// Every regional query evaluates per-cell fixed world AABBs so TerrainV6ChunkJob,
// TerrainV6CameraGrassJob, and TerrainV6EcoPropTileJob observe bit-for-bit identical
// trees, crown cover, mother rocks, and outer-bend concave cut-bank modules.

using System.Runtime.CompilerServices;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public struct EcoCutbankPlacement
    {
        public float3 PositionWS;
        public float2 OutwardToRiverXZ;
        public float ScaleXZ;
        public float ScaleY;
        public byte ModuleKind; // EcoCutbankModuleKind
        public byte WearSeed;
    }

    /// <summary>
    /// ECO-R19：路弯/岔口/桥头/废墟缘/坡顶视野口 5 类锚点故事引导摆件描述（0 挡路、低矮、断续、<3%）。
    /// </summary>
    public struct EcoStoryPropPlacement
    {
        public float3 PositionWS;
        public float YawDeg;
        public float ScaleXZ;
        public float ScaleY;
        public byte StoryKind; // 0=WoodFence, 1=StoneWall, 2=Signpost, 3=BridgeBollard
        public byte WearSeed;
    }

    public static class TerrainV6EcologySampler
    {
        private const float WaterY = TerrainV6Const.DefaultWaterLevelY;

        /// <summary>
        /// 评估某世界点附近的道路精确中心距、河流流向、干沙洲核与废弃古河槽低洼权重（跨 Chunk 100% 一致）。
        /// </summary>
        public static void EvaluateRoadRiverContext(
            uint planetSeed,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            float wx,
            float wz,
            float handM,
            out float bestRoadDistM,
            out float bestRoadHalfW,
            out bool bestRoadIsRural,
            out float2 riverFlowDir,
            out float riverProximity01,
            out float riverDryCore01,
            out float paleoChannel01)
        {
            int seed = unchecked((int)planetSeed);
            bestRoadDistM = 1e6f;
            bestRoadHalfW = 2.0f;
            bestRoadIsRural = true;
            riverFlowDir = new float2(1f, 0f);
            riverProximity01 = 0f;
            riverDryCore01 = 0f;
            paleoChannel01 = 0f;

            float2 flowAccum = float2.zero;
            float flowWeight = 0f;
            float signedAcrossAccum = 0f;
            float halfWAccum = 0f;
            float nearestRiverDist = 1e6f;

            for (int k = 0; k < sortedLocalZones.Length; k++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[k]];
                if (z.Kind == MacroZoneKind.RoadCorridor || z.Kind == MacroZoneKind.FlattenCorridor)
                {
                    float d = DistToSegment(wx, wz, z.Ax, z.Ay, z.Bx, z.By, out _, out _);
                    if (d < bestRoadDistM)
                    {
                        bestRoadDistM = d;
                        bestRoadIsRural = z.Kind == MacroZoneKind.RoadCorridor && z.Radius <= 2;
                        bestRoadHalfW = bestRoadIsRural ? math.max(1.85f, z.Radius - 0.15f) : math.max(2.5f, (float)z.Radius);
                    }
                }
                else if (z.Kind == MacroZoneKind.RiverChannel)
                {
                    float d = DistToSegment(wx, wz, z.Ax, z.Ay, z.Bx, z.By, out float2 closest, out float2 segTan);
                    float baseHalfW = math.max(2.6f, z.Radius);
                    if (d < nearestRiverDist) nearestRiverDist = d;
                    if (d < baseHalfW + 24.0f)
                    {
                        float w = 1.0f / (d * d + 4.0f);
                        float sideSign = (wx - closest.x) * (-segTan.y) + (wz - closest.y) * segTan.x;
                        if (flowWeight > 0f && math.dot(flowAccum, segTan) < 0f)
                        {
                            segTan = -segTan;
                            sideSign = -sideSign;
                        }
                        flowAccum += segTan * w;
                        signedAcrossAccum += sideSign * w;
                        halfWAccum += baseHalfW * w;
                        flowWeight += w;
                    }
                }
            }

            if (flowWeight > 1e-5f)
            {
                riverFlowDir = math.normalizesafe(flowAccum, new float2(1f, 0f));
                float localHalfW = halfWAccum / flowWeight;
                float signedAcross = signedAcrossAccum / flowWeight;
                riverProximity01 = 1.0f - FastNoiseLite.Smoothstep(localHalfW * 0.6f, localHalfW + 18.0f, nearestRiverDist);

                // 沙洲中部干脊估算（对齐 ErosionField 辫状流束）
                float acrossNorm = math.abs(signedAcross) / math.max(2.0f, localHalfW);
                float barWave = FastNoiseLite.OpenSimplex201(seed + 457, wx * 0.032f, wz * 0.032f);
                riverDryCore01 = math.saturate((1.0f - FastNoiseLite.Smoothstep(0.65f, 1.08f, acrossNorm)) * (0.35f + 0.65f * barWave));

                // ECO-R03 废弃古河槽/牛轭浅湿洼（紧邻河谷外侧 10..26m、低 HAND < 1.15m 弧形湿生莎草带）
                if (nearestRiverDist > localHalfW + 4.0f && nearestRiverDist < localHalfW + 28.0f && handM > 0.04f && handM < 1.25f)
                {
                    float oxNoise = FastNoiseLite.AnisotropicSharpField(seed ^ 0x4F58424F, new float2(wx, wz), riverFlowDir, 0.032f, 3.6f, 0.70f);
                    paleoChannel01 = FastNoiseLite.Smoothstep(0.56f, 0.80f, oxNoise)
                                     * (1.0f - FastNoiseLite.Smoothstep(0.25f, 1.20f, handM));
                }
            }
        }

        /// <summary>
        /// 确定性收集覆盖 [minX..maxX, minZ..maxZ]（含外扩边距）的全部 4 树种生态群落（Copse 核化团块 + 河岸垂柳走廊林 + 老林倒木/枯桩）。
        /// 每个 CopseGrid 单元独立收集自身固定 AABB 的 Zone，严格保证跨 Chunk / 跨 Tile 逐比特一致！
        /// </summary>
        public static void CollectDeterministicTreesForRegion(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            in TerrainEcologyParamsBlittable eco,
            float minX,
            float minZ,
            float maxX,
            float maxZ,
            float searchPadM,
            ref NativeList<EcoTreeInstance> outTrees)
        {
            outTrees.Clear();
            if (eco.CopseDensityScale <= 0.001f) return;

            int seed = unchecked((int)planetSeed);
            uint stageSeedRes = TerrainV6Math.DeriveStageSeed(planetSeed, (uint)GenPassOp.ResourceCluster, planet.GenVersion);
            int seedMetal = unchecked((int)(stageSeedRes ^ 0x4D45544Cu));
            int seedRare = unchecked((int)(stageSeedRes ^ 0x52415245u));
            int seedOil = unchecked((int)(stageSeedRes ^ 0x4F494C53u));
            float cellSize = math.clamp(eco.CopseGridSizeM, 24.0f, 64.0f);
            float invCell = 1.0f / cellSize;
            float2 windDir = eco.GetPrevailingWindDir();
            float abandonNorm = math.saturate((eco.WorldAbandonYears - 15.0f) / 135.0f);

            int gx0 = FastNoiseLite.FastFloor((minX - searchPadM) * invCell);
            int gz0 = FastNoiseLite.FastFloor((minZ - searchPadM) * invCell);
            int gx1 = FastNoiseLite.FastFloor((maxX + searchPadM) * invCell);
            int gz1 = FastNoiseLite.FastFloor((maxZ + searchPadM) * invCell);

            var cellZones = new NativeList<int>(24, Allocator.Temp);
            var cellAccepted = new NativeList<EcoTreeInstance>(20, Allocator.Temp);

            float outMinX = minX - searchPadM;
            float outMaxX = maxX + searchPadM;
            float outMinZ = minZ - searchPadM;
            float outMaxZ = maxZ + searchPadM;
            float maxCopseR = math.min(18.0f, cellSize * 0.44f) + 0.05f;

            for (int gz = gz0; gz <= gz1; gz++)
            {
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    uint cellHash = FastNoiseLite.HashUint(unchecked((uint)gx), unchecked((uint)gz), 0x434F5053u, planetSeed);
                    float cellRoll = (cellHash & 0xFFFFu) * (1.0f / 65535.0f);

                    // 约 62% * CopseDensityScale 的 40m 网格有机会孕育自然团块（保留大片开阔阳光草原）
                    float baseTrigger = math.saturate(0.62f * eco.CopseDensityScale);
                    if (cellRoll > baseTrigger) continue;

                    float cellMinX = gx * cellSize;
                    float cellMinZ = gz * cellSize;
                    float cx = cellMinX + (0.22f + (((cellHash >> 16) & 0xFFu) * (0.56f / 255.0f))) * cellSize;
                    float cz = cellMinZ + (0.22f + (((cellHash >> 24) & 0xFFu) * (0.56f / 255.0f))) * cellSize;

                    // 100% 逐比特等价提前剔除：团块最大半径 <= maxCopseR，中心超界不可能向目标区产出任何树！
                    if (cx < outMinX - maxCopseR || cx > outMaxX + maxCopseR ||
                        cz < outMinZ - maxCopseR || cz > outMaxZ + maxCopseR) continue;

                    // 保护开局核心平地与建筑建造环（R24 以内不生树林阻挡基地，R26 外自然生景）
                    float dxCore = cx - planet.CoreX;
                    float dzCore = cz - planet.CoreY;
                    float distCore = math.sqrt(dxCore * dxCore + dzCore * dzCore);
                    if (planet.StartGuaranteeEnabled != 0 && distCore < 25.0f) continue;

                    // 仅按当前 Copse Cell 固定世界 AABB 收集 Zone，100% 与调用方 Chunk/Tile 边界无关！
                    TerrainV6ContinuousField.CollectRegionZonesSorted(
                        in zones, in bucketRanges, in bucketZoneIndices,
                        (int)math.floor(cellMinX - 10f),
                        (int)math.floor(cellMinZ - 10f),
                        (int)math.ceil(cellMinX + cellSize + 10f),
                        (int)math.ceil(cellMinZ + cellSize + 10f),
                        ref cellZones);

                    // 先单点校验团块中心，海/沙/路/水直接早退，省去 4 次无用差分采样（100% 逐比特等价！）
                    NativeArray<int> cellZonesArr = cellZones.AsArray();
                    float hC = TerrainV6ContinuousField.EvaluatePointCore(
                        in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                        cx, cz,
                        out _, out float roadMaskC, out _, out float flatPadC, out byte biomeC, out _, out byte isOceanC,
                        out float jungleWC, out float meadowWC, out _);

                    if (isOceanC != 0 || flatPadC > 0.16f || roadMaskC > 0.10f) continue;
                    bool isTemperateOrLush = biomeC == BiomeIdV6.TemperateValley ||
                                             biomeC == BiomeIdV6.ReturnValley ||
                                             biomeC == BiomeIdV6.OvergrownJungle ||
                                             meadowWC > 0.25f || jungleWC > 0.25f;
                    if (!isTemperateOrLush) continue;

                    float handC = hC - WaterY;
                    if (handC < 0.22f) continue;

                    EvaluateRoadRiverContext(planetSeed, in zones, in cellZonesArr, cx, cz, handC,
                        out float roadDistC, out float roadHalfWC, out _, out _, out float riverProxC, out _, out float paleoC);
                    if (roadDistC < roadHalfWC + 2.8f) continue;

                    ComputeNormalAndCurvFromCenter(
                        in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                        cx, cz, hC, 1.5f,
                        out float3 nrmC, out float planCurvC, out float profCurvC);

                    TerrainEcologyField.ComputeSlopeAndAspect(nrmC, out float slopeDegC, out float slopeGradeC, out float aspectC);
                    if (slopeDegC > 27.5f) continue;

                    float macroMoistC = FastNoiseLite.Fbm01(seed ^ 0x4D4F4943, cx, cz, 0.0085f, 2);
                    float twiC = TerrainEcologyField.EvaluateTwi01(handC, slopeGradeC, planCurvC, paleoC, macroMoistC);
                    float soilC = TerrainEcologyField.EvaluateSoilDepthM(slopeGradeC, profCurvC, twiC, in eco);
                    if (soilC < math.min(0.24f, eco.SoilBareCutoffM * 1.8f)) continue;

                    // 迎风暴露度（背风洼与凹汇水更易核化成团，开阔风脊偶发耐旱苍松）
                    float hUp25 = TerrainV6ContinuousField.EvaluatePointCore(
                        in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                        cx - windDir.x * 25f, cz - windDir.y * 25f,
                        out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                    float hUp65 = TerrainV6ContinuousField.EvaluatePointCore(
                        in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                        cx - windDir.x * 65f, cz - windDir.y * 65f,
                        out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                    float windExpC = TerrainEcologyField.EvaluateWindExposureFromSamples(hC, hUp25, hUp65);

                    // 核化概率评分（ECO-R05 + ECO-R13 视觉留白与 5 类天然边缘聚拢锚点）
                    float roadEdgeProxC = 1.0f - FastNoiseLite.Smoothstep(roadHalfWC + 2.8f, roadHalfWC + 14.0f, roadDistC);
                    float edgeSignalC = math.saturate(math.max(
                        math.max(riverProxC, paleoC),
                        math.max(roadEdgeProxC * 0.85f, math.saturate((slopeDegC - 8.0f) / 14.0f) * 0.72f)));
                    float whitespaceKeepC = TerrainEcologyField.EvaluateCompositionWhitespaceGate(seed, new float2(cx, cz), edgeSignalC, in eco);
                    float nucScore = FastNoiseLite.Smoothstep(0.22f, 0.52f, soilC)
                                     * FastNoiseLite.Smoothstep(27.5f, 11.0f, slopeDegC)
                                     * (0.58f + 0.42f * (1.0f - windExpC))
                                     * (0.65f + 0.35f * math.saturate(-planCurvC + 0.4f))
                                     * math.lerp(0.42f, 1.24f, whitespaceKeepC);
                    if (riverProxC > 0.35f && handC < 2.2f) nucScore = math.max(nucScore, 0.78f * eco.RiparianWillowWeight);
                    if (nucScore * eco.CopseDensityScale < 0.24f) continue;

                    // 决定本团块目标株数（3 .. CopseMaxTrees，河岸走廊稍拉长，草原主面聚生紧凑团块）
                    int maxTrees = math.clamp(eco.CopseMaxTrees, 3, 18);
                    int targetCount = math.clamp(
                        (int)math.round(math.lerp(3.0f, (float)maxTrees, math.saturate(nucScore * 0.75f + (cellRoll * 0.35f)))),
                        3, maxTrees);

                    float copseRadius = math.lerp(8.5f, math.min(18.0f, cellSize * 0.44f), math.saturate((targetCount - 3f) / 11f));
                    cellAccepted.Clear();

                    // 按龄级同心环顺序试放：老巨树核心 -> 中龄扩殖环 -> 最外圈幼树（严格遵守 Yoda 自疏冠幅排斥）
                    int attempts = targetCount * 2 + 4;
                    for (int ti = 0; ti < attempts && cellAccepted.Length < targetCount; ti++)
                    {
                        uint th = FastNoiseLite.HashUint(cellHash, (uint)(ti + 1), 0x54524545u, planetSeed);
                        float u0 = (th & 0x3FFu) * (1.0f / 1023.0f);
                        float u1 = ((th >> 10) & 0x3FFu) * (1.0f / 1023.0f);
                        float u2 = ((th >> 20) & 0xFFu) * (1.0f / 255.0f);
                        byte wear = (byte)((th >> 24) & 0xFFu);

                        // 决定龄级（先放 1~2 棵老树核心，再放中龄，最后放外围幼树）
                        byte cohort;
                        float rho;
                        if (ti < math.max(1, (int)math.round(targetCount * eco.AgeCohortCoreRatio)))
                        {
                            cohort = 0; // 老巨树核心
                            rho = math.sqrt(u0) * eco.AgeCohortCoreRatio;
                        }
                        else if (ti < (int)math.round(targetCount * 0.72f))
                        {
                            cohort = 1; // 中龄环
                            rho = math.lerp(eco.AgeCohortCoreRatio, 0.72f, u0);
                        }
                        else
                        {
                            cohort = 2; // 外圈幼树/灌丛
                            rho = math.lerp(0.72f, 1.00f, u0);
                        }

                        // 顺风与河岸轻度椭球伸展，打破正圆团块感
                        float angle = u1 * 6.2831853f;
                        math.sincos(angle, out float sa, out float ca);
                        float rad = (ti == 0 ? 0.0f : rho * copseRadius);
                        float tx = cx + ca * rad;
                        float tz = cz + sa * rad;

                        // 单树地形微生境精确校验
                        float tdxCore = tx - planet.CoreX;
                        float tdzCore = tz - planet.CoreY;
                        float tDistCoreSq = tdxCore * tdxCore + tdzCore * tdzCore;
                        if (planet.StartGuaranteeEnabled != 0)
                        {
                            if (tDistCoreSq < 23.0f * 23.0f) continue;
                            // 避开起始保障稀土(R64)与油井(R128)核心，避免树冠腐殖与矿点互相挖洞
                            float dRareX = tx - (planet.CoreX + 37.5f);
                            float dRareZ = tz - (planet.CoreY + 37.5f);
                            if (dRareX * dRareX + dRareZ * dRareZ < 9.0f * 9.0f) continue;
                            float dOilX = tx - (planet.CoreX - 86.0f);
                            float dOilZ = tz - (planet.CoreY - 10.5f);
                            if (dOilX * dOilX + dOilZ * dOilZ < 9.0f * 9.0f) continue;
                        }
                        if (tDistCoreSq > 28.0f * 28.0f)
                        {
                            // 与 TerrainV6ChunkJob 同源的矿脉/油田外扩避让（约 ~4m 余量，确保树冠外缘不骑在 1m 矿脉格点上）
                            float2 wRes = TerrainV6FastNoise.DomainWarp2D(seedMetal, tx, tz, 1.0f / 29.0f, 5.4f, 1);
                            float vM = TerrainV6FastNoise.OpenSimplex2S(seedMetal + 17, wRes.x * (1.0f / 18.5f), wRes.y * (1.0f / 18.5f));
                            if (vM > 0.48f) continue;
                            float vR = TerrainV6FastNoise.OpenSimplex2S(seedRare + 31, (wRes.x + 137.3f) * (1.0f / 20.0f), (wRes.y - 89.7f) * (1.0f / 20.0f));
                            if (vR > 0.52f) continue;
                            float vO = TerrainV6FastNoise.OpenSimplex2S(seedOil + 53, (wRes.x - 211.9f) * (1.0f / 19.5f), (wRes.y + 173.1f) * (1.0f / 19.5f));
                            if (vO > 0.54f) continue;
                        }

                        // 零分配 25×25m 母岩避让（复用 TerrainV6PrairieCluster 确定性哈希，严禁树干直插巨岩！）
                        if (HitsAnyPrairieMotherRock(in planet, planetSeed, tx, tz, 1.50f)) continue;

                        // 先单点校验候选树微生境，淘汰后免除 4 次邻点差分求值（100% 逐比特等价！）
                        float hT = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                            tx, tz,
                            out _, out float roadMaskT, out _, out float flatPadT, out byte biomeT, out _, out byte isOceanT,
                            out _, out float meadowWT, out _);

                        if (isOceanT != 0 || flatPadT > 0.14f || roadMaskT > 0.08f) continue;
                        if (biomeT == BiomeIdV6.OceanShelf || biomeT == BiomeIdV6.SedimentLake) continue;
                        // 未净化/战区/荒原/白潮严禁邻近草原团块外溢茂盛绿树与花树（0 影响 ReturnValley/TemperateValley/OvergrownJungle）
                        if (biomeT == BiomeIdV6.ShatteredCity ||
                            biomeT == BiomeIdV6.FoundryOutpost ||
                            biomeT == BiomeIdV6.HeatDeathDatacity ||
                            biomeT == BiomeIdV6.WhiteTideBeachhead ||
                            biomeT == BiomeIdV6.WastelandFringe)
                        {
                            continue;
                        }

                        float handT = hT - WaterY;
                        // 严禁在活水与河心窄沙洲长树（根治 p2_01/02/07 河心沙洲孤立白桦）：
                        // 垂柳限河岸外侧湿带 handT >= 0.85m 且非河心沙洲；白桦/橡/松严限高台 handT >= 1.65m
                        if (handT < 0.85f) continue;

                        EvaluateRoadRiverContext(planetSeed, in zones, in cellZonesArr, tx, tz, handT,
                            out float roadDistT, out float roadHalfWT, out _, out _, out _, out float riverDryCoreT, out float paleoT);
                        if (roadDistT < roadHalfWT + 3.2f) continue;
                        // 严禁落在河心沙洲岛上（仅允许河岸外沿长垂柳）
                        if (riverDryCoreT > 0.14f && handT < 1.65f) continue;

                        ComputeNormalAndCurvFromCenter(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in cellZonesArr, in runtimeOverrides, in eco,
                            tx, tz, hT, 1.0f,
                            out float3 nrmT, out float planCurvT, out float profCurvT);

                        TerrainEcologyField.ComputeSlopeAndAspect(nrmT, out float slopeDegT, out float slopeGradeT, out float aspectT);
                        if (slopeDegT > 29.0f) continue;
                        // ECO-R16 高山雪线绝生区硬门禁（任何树木禁止越过雪线或立于极陡裸岩）
                        float snowWT = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(tx, tz), hT, nrmT.y, in eco);
                        if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(hT, slopeDegT, snowWT, in eco)) continue;

                        float roadEdgeProx = 1.0f - FastNoiseLite.Smoothstep(roadHalfWT + 3.2f, roadHalfWT + 12.0f, roadDistT);
                        float twiT = TerrainEcologyField.EvaluateTwi01(handT, slopeGradeT, planCurvT, paleoT, macroMoistC);
                        float soilT = TerrainEcologyField.EvaluateSoilDepthM(slopeGradeT, profCurvT, twiT, in eco);
                        if (soilT < eco.SoilBareCutoffM * 1.4f) continue;

                        // ECO-R05 四树种生态位择优
                        EcoTreeSpecies species = TerrainEcologyField.SelectTreeSpeciesByNiche(
                            handT, twiT, soilT, aspectT, roadEdgeProx, abandonNorm, u2, in eco);

                        // 河岸低台 (0.85..1.65m) 仅允许垂柳/赤杨，严禁白桦/橡/松下河滩
                        if (handT < 1.65f)
                        {
                            if (eco.RiparianWillowWeight <= 0.05f) continue;
                            species = EcoTreeSpecies.RiparianWillow;
                        }
                        else
                        {
                            // 深根宽冠橡/榉严守土深门禁（ECO-R01）
                            if (species == EcoTreeSpecies.PrairieOak && soilT < eco.SoilTreeMinDepthM)
                            {
                                species = twiT > 0.50f ? EcoTreeSpecies.SilverBirch : EcoTreeSpecies.UplandPine;
                            }
                            // 垂柳严格限低 HAND 河岸湿带
                            if (species == EcoTreeSpecies.RiparianWillow && handT > 2.35f)
                            {
                                species = EcoTreeSpecies.SilverBirch;
                            }
                        }

                        TerrainEcologyField.GetSpeciesBaseTraits(species, out float baseCanopyR, out float lightAtten);

                        // ECO-R14 树林 1:2:4 三级阶梯（主树 1.05~1.30x / 次树 0.68~0.92x / 外圈幼树 0.48~0.66x，修长树干）
                        float tierSpread = math.clamp(eco.ForestTierHeightSpread > 0.01f ? eco.ForestTierHeightSpread : 0.24f, 0.10f, 0.40f);
                        float scaleXZ;
                        float scaleY;
                        if (cohort == 0)
                        {
                            float oakBonus = species == EcoTreeSpecies.PrairieOak ? 1.08f : 1.00f;
                            scaleXZ = math.lerp(1.02f, 1.24f, u2) * oakBonus;
                            scaleY = math.clamp(scaleXZ * math.lerp(1.00f, 1.12f + tierSpread * 0.25f, u1), 1.05f, 1.38f);
                        }
                        else if (cohort == 1)
                        {
                            scaleXZ = math.lerp(0.68f, 0.90f, u2);
                            scaleY = math.clamp(scaleXZ * math.lerp(0.96f, 1.08f, u1), 0.66f, 0.96f);
                        }
                        else
                        {
                            float sMin = math.clamp(math.max(0.48f, eco.SaplingOuterScale * 1.06f), 0.46f, 0.60f);
                            float sMax = math.clamp(sMin + 0.16f, sMin + 0.08f, 0.68f);
                            scaleXZ = math.lerp(sMin, sMax, u2);
                            scaleY = math.clamp(scaleXZ * 1.12f, 0.50f, 0.72f);
                        }

                        // ECO-R14 同级相邻树高度差硬保障（|h_i - h_j| / max >= 18%，彻底打破等高克隆树干墙）
                        float minRelDiff = math.max(0.18f, tierSpread * 0.78f);
                        for (int ai = 0; ai < cellAccepted.Length; ai++)
                        {
                            EcoTreeInstance other = cellAccepted[ai];
                            if (other.DeadwoodKind != (byte)EcoDeadwoodKind.Alive || other.AgeCohort != cohort) continue;
                            if (math.lengthsq(new float2(tx, tz) - other.PosXZ) > 14.0f * 14.0f) continue;
                            float hi = math.max(scaleY, other.ScaleY);
                            float relDiff = math.abs(scaleY - other.ScaleY) / math.max(hi, 1e-4f);
                            if (relDiff < minRelDiff)
                            {
                                bool pushDown = ((ti + ai) & 1) == 0;
                                float altY = pushDown
                                    ? other.ScaleY * (1.0f - minRelDiff - 0.03f)
                                    : other.ScaleY * (1.0f + minRelDiff + 0.03f);
                                scaleY = math.clamp(altY, cohort == 0 ? 0.92f : (cohort == 1 ? 0.60f : 0.44f), cohort == 0 ? 1.42f : (cohort == 1 ? 1.02f : 0.76f));
                            }
                        }

                        float effCanopyR = baseCanopyR * scaleXZ;

                        // ECO-R06 Yoda 自疏冠幅排斥硬校验（本团块内部）
                        if (!TerrainEcologyField.PassesSelfThinningExclusion(new float2(tx, tz), effCanopyR, species, in cellAccepted, in eco))
                        {
                            continue;
                        }

                        // ECO-R08 老龄核心 5%~10% 自然倒木 / 枯立木 / 残桩
                        byte deadKind = (byte)EcoDeadwoodKind.Alive;
                        float yawDeg = u1 * 360.0f;
                        if (cohort <= 1 && eco.DeadwoodRatio > 0.001f)
                        {
                            float deadRoll = FastNoiseLite.Hash01(planetSeed ^ 0x44454144u, gx * 31 + ti, gz * 37 + ti, 3u);
                            if (deadRoll < eco.DeadwoodRatio)
                            {
                                float splitRoll = FastNoiseLite.Hash01(planetSeed ^ 0x53504C54u, gx * 19 + ti, gz * 23 + ti, 7u);
                                if (splitRoll < 0.30f)
                                {
                                    deadKind = (byte)EcoDeadwoodKind.StandingSnag;
                                }
                                else if (splitRoll < 0.80f)
                                {
                                    deadKind = (byte)EcoDeadwoodKind.FallenNurseLog;
                                    // 倒伏朝向 = 0.65 * 盛行风 + 0.35 * 下坡梯度 ± 30°
                                    float2 downslope = math.normalizesafe(new float2(nrmT.x, nrmT.z), windDir);
                                    float2 fallDir = math.normalizesafe(windDir * 0.65f + downslope * 0.35f, windDir);
                                    yawDeg = math.degrees(math.atan2(fallDir.x, fallDir.y)) + (u2 - 0.5f) * 60.0f;
                                }
                                else
                                {
                                    deadKind = (byte)EcoDeadwoodKind.WeatheredStump;
                                }
                            }
                        }

                        float flagTilt = deadKind == 0
                            ? TerrainEcologyField.EvaluateFlagTreeTiltDeg(windExpC, cohort == 0 ? 0.65f : 0.20f)
                            : 0f;

                        cellAccepted.Add(new EcoTreeInstance
                        {
                            PosXZ = new float2(tx, tz),
                            GroundY = hT,
                            CanopyRadiusM = effCanopyR,
                            ScaleXZ = scaleXZ,
                            ScaleY = scaleY,
                            YawDeg = yawDeg,
                            FlagTiltDeg = flagTilt,
                            LightAttenuation = lightAtten,
                            SpeciesId = (byte)species,
                            AgeCohort = cohort,
                            DeadwoodKind = deadKind,
                            WearSeed = wear,
                        });
                    }

                    for (int ai = 0; ai < cellAccepted.Length; ai++)
                    {
                        EcoTreeInstance inst = cellAccepted[ai];
                        if (inst.PosXZ.x >= outMinX && inst.PosXZ.x <= outMaxX &&
                            inst.PosXZ.y >= outMinZ && inst.PosXZ.y <= outMaxZ)
                        {
                            outTrees.Add(inst);
                        }
                    }
                }
            }

            cellAccepted.Dispose();
            cellZones.Dispose();
        }

        /// <summary>
        /// 零 GC / 零地形重采样快速检测候选树是否侵入任一 25×25m 草原母岩安全圈（RadiusM + marginM），
        /// 与 TerrainV6MeshJobs / CollectDeterministicMotherRocksForRegion 100% 确定性同源且不拖累 Chunk 耗时。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HitsAnyPrairieMotherRock(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            float tx,
            float tz,
            float marginM)
        {
            const float cellSize = 25.0f;
            const float invCell = 1.0f / cellSize;
            float maxCheckR = 2.60f + marginM; // 最大母岩半径 ~2.4m + 安全余量
            int rx0 = FastNoiseLite.FastFloor((tx - maxCheckR) * invCell);
            int rx1 = FastNoiseLite.FastFloor((tx + maxCheckR) * invCell);
            int rz0 = FastNoiseLite.FastFloor((tz - maxCheckR) * invCell);
            int rz1 = FastNoiseLite.FastFloor((tz + maxCheckR) * invCell);
            float2 pt = new float2(tx, tz);

            for (int rz = rz0; rz <= rz1; rz++)
            {
                for (int rx = rx0; rx <= rx1; rx++)
                {
                    int clusterCount = TerrainV6PrairieCluster.GetCellClusterCount(planetSeed, rx, rz);
                    for (int ci = 0; ci < clusterCount; ci++)
                    {
                        TerrainV6PrairieCluster.MotherSpec m = TerrainV6PrairieCluster.EvaluateMother(planetSeed, rx, rz, ci, clusterCount);
                        if (planet.StartGuaranteeEnabled != 0)
                        {
                            float mdx = m.PosXZ.x - planet.CoreX;
                            float mdz = m.PosXZ.y - planet.CoreY;
                            if (mdx * mdx + mdz * mdz < 28.0f * 28.0f) continue;
                        }
                        float clearR = m.WorldWidth * 0.50f + marginM;
                        if (math.lengthsq(pt - m.PosXZ) < clearR * clearR)
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// 确定性收集 25×25m 泊松母岩锚点（与 TerrainV6MeshJobs 100% 同步），供视锥草海护石微生境与重力碎石扇尾共享。
        /// </summary>
        public static void CollectDeterministicMotherRocksForRegion(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float minX,
            float minZ,
            float maxX,
            float maxZ,
            float padM,
            ref NativeList<EcoAnchorRock> outRocks)
        {
            outRocks.Clear();
            const float cellSize = 25.0f;
            const float invCell = 1.0f / cellSize;

            int gx0 = FastNoiseLite.FastFloor((minX - padM) * invCell);
            int gz0 = FastNoiseLite.FastFloor((minZ - padM) * invCell);
            int gx1 = FastNoiseLite.FastFloor((maxX + padM) * invCell);
            int gz1 = FastNoiseLite.FastFloor((maxZ + padM) * invCell);

            var localZones = new NativeList<int>(24, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in zones, in bucketRanges, in bucketZoneIndices,
                (int)math.floor(minX - padM - 6f),
                (int)math.floor(minZ - padM - 6f),
                (int)math.ceil(maxX + padM + 6f),
                (int)math.ceil(maxZ + padM + 6f),
                ref localZones);
            NativeArray<int> sortedLocalArr = localZones.AsArray();
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            float roadExtraClearM = math.clamp(eco.RockRoadClearanceM > 0.01f ? eco.RockRoadClearanceM : 0.90f, 0.50f, 2.00f);

            for (int gz = gz0; gz <= gz1; gz++)
            {
                for (int gx = gx0; gx <= gx1; gx++)
                {
                    int clusterCount = TerrainV6PrairieCluster.GetCellClusterCount(planetSeed, gx, gz);
                    for (int ci = 0; ci < clusterCount; ci++)
                    {
                        TerrainV6PrairieCluster.MotherSpec m = TerrainV6PrairieCluster.EvaluateMother(planetSeed, gx, gz, ci, clusterCount);
                        float mx = m.PosXZ.x;
                        float mz = m.PosXZ.y;
                        if (mx < minX - padM || mx > maxX + padM || mz < minZ - padM || mz > maxZ + padM) continue;

                        float dxCore = mx - planet.CoreX;
                        float dzCore = mz - planet.CoreY;
                        if (planet.StartGuaranteeEnabled != 0 && (dxCore * dxCore + dzCore * dzCore) < 28.0f * 28.0f) continue;

                        float mH = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, sortedLocalArr, in runtimeOverrides,
                            mx, mz,
                            out _, out float mRoad, out _, out float mPad, out byte mBiome, out _, out byte mOcean,
                            out _, out float mMeadow, out _);

                        if (mOcean != 0 || mRoad > 0.08f || mPad > 0.12f) continue;
                        if (!TerrainV6PrairieCluster.IsPrairieBiome(mBiome) && mMeadow < 0.30f) continue;
                        float mWaterDepth = WaterY - mH;
                        if (mWaterDepth > -0.10f) continue;

                        // ECO-R17 道路硬净距：母岩距道路中心 >= roadHalfW + rockRadius + RockRoadClearanceM
                        float mRadius = m.WorldWidth * 0.50f;
                        EvaluateRoadRiverContext(planetSeed, in zones, in sortedLocalArr, mx, mz, mH - WaterY,
                            out float mRoadDist, out float mRoadHalfW, out _, out _, out _, out _, out _);
                        if (mRoadDist < mRoadHalfW + mRadius + roadExtraClearM) continue;

                        float hR = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, sortedLocalArr, in runtimeOverrides, mx + 1.0f, mz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        float hU = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, sortedLocalArr, in runtimeOverrides, mx, mz + 1.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        float2 grad = new float2(hR - mH, hU - mH);
                        float slopeG = math.length(grad);
                        if (slopeG > 0.62f) continue;

                        outRocks.Add(new EcoAnchorRock
                        {
                            PosXZ = m.PosXZ,
                            GroundY = mH,
                            RadiusM = mRadius,
                            DownslopeDir = math.normalizesafe(-grad, new float2(1f, 0f)),
                            WearSeed = (byte)((m.Hash >> 16) & 0xFFu),
                        });
                    }
                }
            }

            localZones.Dispose();
        }

        /// <summary>
        /// ECO-R03：沿河谷外弯凹岸精确切线收集 4 件内凹悬挑裸根断层模块（直段 / 外弯弧段 / 两端收口 / 底部崩积扇）。
        /// 仅在实测高差 >= 1.25m、坡度 24°~58° 且避开渡口道路/城镇/核心区的冲刷外弯投放，0 绿海绵外凸假墙。
        /// </summary>
        public static void CollectDeterministicCutbanksForRegion(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            in TerrainEcologyParamsBlittable eco,
            float minX,
            float minZ,
            float maxX,
            float maxZ,
            ref NativeList<EcoCutbankPlacement> outCutbanks)
        {
            outCutbanks.Clear();
            int seed = unchecked((int)planetSeed);

            var localZones = new NativeList<int>(32, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in zones, in bucketRanges, in bucketZoneIndices,
                (int)math.floor(minX - 24f),
                (int)math.floor(minZ - 24f),
                (int)math.ceil(maxX + 24f),
                (int)math.ceil(maxZ + 24f),
                ref localZones);

            var runValid = new NativeList<byte>(16, Allocator.Temp);
            var runPos = new NativeList<float3>(16, Allocator.Temp);
            var runToePt = new NativeList<float2>(16, Allocator.Temp);
            var runOutDir = new NativeList<float2>(16, Allocator.Temp);
            var runScaleY = new NativeList<float>(16, Allocator.Temp);
            var runCurv = new NativeList<float>(16, Allocator.Temp);
            var runShoulderH = new NativeList<float>(16, Allocator.Temp);

            for (int zi = 0; zi < localZones.Length; zi++)
            {
                MacroZoneV6 z = zones[localZones[zi]];
                if (z.Kind != MacroZoneKind.RiverChannel || z.Radius < 5) continue;

                float2 a = new float2(z.Ax, z.Ay);
                float2 b = new float2(z.Bx, z.By);
                float segLen = math.length(b - a);
                if (segLen < 4.0f) continue;

                float2 segTan = (b - a) / segLen;
                float2 leftPerp = new float2(-segTan.y, segTan.x);

                // 步距 5.0m（对齐 6m 内凹断层模块并留 ~1.0m 轻叠消缝，杜绝相邻模块间黑缝）
                int steps = math.clamp((int)math.round(segLen / 5.0f), 1, 16);
                float baseHalfW = math.max(2.6f, z.Radius);

                for (int sideIdx = 0; sideIdx < 2; sideIdx++)
                {
                    float sideSign = sideIdx == 0 ? 1.0f : -1.0f;
                    runValid.Clear();
                    runPos.Clear();
                    runToePt.Clear();
                    runOutDir.Clear();
                    runScaleY.Clear();
                    runCurv.Clear();
                    runShoulderH.Clear();

                    for (int si = 0; si < steps; si++)
                    {
                        float t = (si + 0.5f) / steps;
                        float2 center = math.lerp(a, b, t);

                        // 模拟 Howard-Knutson 下游曲率滞后偏移（MeanderLagRatio）
                        float2 lagPt = center - segTan * (eco.MeanderLagRatio * baseHalfW * 1.4f);
                        float asymBias = math.clamp(TerrainV6FastNoise.OpenSimplex2S(seed + 419, lagPt.x * 0.020f, lagPt.y * 0.020f) * 1.45f, -1.0f, 1.0f);
                        float gentleSide01 = math.saturate(0.5f + 0.5f * sideSign * asymBias);

                        // 严格仅对真正的连续陡切外弯（gentleSide01 <= 0.34）投 3D 断层，缓坡绝不贴黑顶切片穿帮
                        float effBendCurv = -(1.0f - gentleSide01 * 2.0f) * 0.55f;
                        float minBendThresh = math.max(eco.CutbankMinBendCurv, -0.18f);
                        if (gentleSide01 > 0.34f || effBendCurv > minBendThresh)
                        {
                            runValid.Add(0);
                            runPos.Add(float3.zero);
                            runToePt.Add(float2.zero);
                            runOutDir.Add(float2.zero);
                            runScaleY.Add(1f);
                            runCurv.Add(0f);
                            runShoulderH.Add(0f);
                            continue;
                        }

                        float meander = TerrainV6FastNoise.OpenSimplex2S(seed + 401, center.x * 0.036f, center.y * 0.036f) * 2.6f;
                        float bankScallop = TerrainV6FastNoise.OpenSimplex2S(seed + 433, center.x * 0.095f, center.y * 0.095f) * 1.60f;
                        float effHalfW = math.max(2.4f, baseHalfW + meander * 0.45f + bankScallop * 0.48f);
                        float bankW = math.lerp(1.9f, 12.8f, math.saturate((gentleSide01 - 0.14f) / 0.86f));

                        float2 outFromCenter = leftPerp * sideSign;
                        float2 toePt = center + outFromCenter * (effHalfW + bankW * 0.12f);
                        float2 topPt = center + outFromCenter * (effHalfW + bankW * 0.96f);

                        if (topPt.x < minX - 14f || topPt.x > maxX + 14f || topPt.y < minZ - 14f || topPt.y > maxZ + 14f)
                        {
                            runValid.Add(0);
                            runPos.Add(float3.zero);
                            runToePt.Add(float2.zero);
                            runOutDir.Add(float2.zero);
                            runScaleY.Add(1f);
                            runCurv.Add(0f);
                            runShoulderH.Add(0f);
                            continue;
                        }

                        // 测量真实陡坎顶缘（平台草坡）到陡坎真实崖脚的落差与坡度
                        float hTop = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                            topPt.x, topPt.y, out _, out float rTop, out _, out float pTop, out _, out _, out byte isOcTop, out _, out _, out _);
                        float hToe = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                            toePt.x, toePt.y, out _, out float rToe, out _, out _, out _, out _, out _, out _, out _, out _);

                        float horizSpan = math.max(1.8f, math.length(topPt - toePt));
                        float drop = hTop - hToe;
                        float slopeDeg = math.degrees(math.atan(math.max(0f, drop) / horizSpan));
                        // 严苛触发门槛（drop >= 1.75m, slopeDeg >= 30°），宁缺毋滥，杜绝缓坡腰部冒出孤立黑顶切片
                        if (isOcTop != 0 || rTop > 0.05f || rToe > 0.08f || pTop > 0.10f || drop < 1.75f || slopeDeg < 30.0f || hTop < WaterY + 1.45f)
                        {
                            runValid.Add(0);
                            runPos.Add(float3.zero);
                            runToePt.Add(float2.zero);
                            runOutDir.Add(float2.zero);
                            runScaleY.Add(1f);
                            runCurv.Add(0f);
                            runShoulderH.Add(0f);
                            continue;
                        }

                        // 沿 toePt..topPt 精确搜索草坡顶缘真实崖唇（h ≈ hTop - 0.10..0.22m），严禁滑进黄土斜坡半腰凸出！
                        float hLipTarget = hTop - math.clamp(drop * 0.08f, 0.10f, 0.22f);
                        float2 shoulderPt = math.lerp(toePt, topPt, 0.56f);
                        float2 prevPt = math.lerp(toePt, topPt, 0.88f);
                        float prevH = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                            prevPt.x, prevPt.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        for (int ms = 1; ms <= 8; ms++)
                        {
                            float curFrac = math.lerp(0.88f, 0.30f, ms * (1.0f / 8.0f));
                            float2 curPt = math.lerp(toePt, topPt, curFrac);
                            float curH = TerrainV6ContinuousField.EvaluatePointCore(
                                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                                curPt.x, curPt.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            if (curH <= hLipTarget)
                            {
                                float denom = math.max(1e-4f, prevH - curH);
                                float alpha = math.saturate((prevH - hLipTarget) / denom);
                                shoulderPt = math.lerp(prevPt, curPt, alpha);
                                break;
                            }
                            prevPt = curPt;
                            prevH = curH;
                        }

                        // 严守道路与平缓土路禁区（roadDist >= roadHalfW + 4.5m）
                        EvaluateRoadRiverContext(planetSeed, in zones, localZones.AsArray(), shoulderPt.x, shoulderPt.y, 2.0f,
                            out float roadDistCb, out float roadHalfWCb, out _, out _, out _, out _, out _);
                        if (roadDistCb < roadHalfWCb + 4.5f)
                        {
                            runValid.Add(0);
                            runPos.Add(float3.zero);
                            runToePt.Add(float2.zero);
                            runOutDir.Add(float2.zero);
                            runScaleY.Add(1f);
                            runCurv.Add(0f);
                            runShoulderH.Add(0f);
                            continue;
                        }

                        // 计算精确坡面朝河外法向（用真崖壁中段高程梯度，完美贴合弯曲凹岸！）
                        float2 slopeMidPt = math.lerp(shoulderPt, toePt, 0.35f);
                        float hSm = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides, slopeMidPt.x, slopeMidPt.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        float hPx = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides, slopeMidPt.x + 1.0f, slopeMidPt.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        float hPz = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides, slopeMidPt.x, slopeMidPt.y + 1.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        float2 downGrad = new float2(-(hPx - hSm), -(hPz - hSm));
                        float2 faceToRiver = math.normalizesafe(math.lerp(-outFromCenter, math.normalizesafe(downGrad, -outFromCenter), 0.65f), -outFromCenter);

                        // 紧贴草坡顶缘真实崖唇（轻内嵌 0.18m + 仅下沉 0.12m），确保草皮连续咬合不滑落坡腰
                        float2 embeddedPt = shoulderPt - faceToRiver * 0.18f;
                        float hShoulder = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                            embeddedPt.x, embeddedPt.y, out _, out float rMid, out _, out float padM, out _, out _, out byte isOc, out _, out _, out _);
                        // 前缘防悬空校验：朝河 0.85m 处严禁直接落进深水，彻底消灭凌空探出水面的黑顶切片
                        float2 waterCheckPt = embeddedPt + faceToRiver * 0.85f;
                        float hWaterCheck = TerrainV6ContinuousField.EvaluatePointCore(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                            waterCheckPt.x, waterCheckPt.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                        if (isOc != 0 || rMid > 0.05f || padM > 0.10f || hWaterCheck < WaterY + 0.02f)
                        {
                            runValid.Add(0);
                            runPos.Add(float3.zero);
                            runToePt.Add(float2.zero);
                            runOutDir.Add(float2.zero);
                            runScaleY.Add(1f);
                            runCurv.Add(0f);
                            runShoulderH.Add(0f);
                            continue;
                        }

                        float scY = math.clamp(drop / 1.95f, 0.80f, 1.38f);
                        float seatY = hShoulder - 0.12f * scY;

                        runValid.Add(1);
                        runPos.Add(new float3(embeddedPt.x, seatY, embeddedPt.y));
                        runToePt.Add(toePt);
                        runOutDir.Add(faceToRiver);
                        runScaleY.Add(scY);
                        runCurv.Add(math.abs(effBendCurv));
                        runShoulderH.Add(hShoulder);
                    }

                    // 按连续有效区间 [runStart..runEnd] 发射无缝拼接模块：
                    // - 严格剔除孤立单段 (runLen < 2)；
                    // - runLen == 2 发射 2 段轻叠 CurveOut6m（两端弧形自然埋入草坡，严禁吐两块隔空 End3m 短块！）；
                    // - runLen >= 3 中段发 Straight6m/CurveOut6m，+X 尾端发向内靠拢 1.1m 的 End3m 渐隐收口，-X 首端发内收 CurveOut6m 藏入土坡！
                    int runCursor = 0;
                    while (runCursor < runValid.Length)
                    {
                        if (runValid[runCursor] == 0) { runCursor++; continue; }
                        int runStart = runCursor;
                        while (runCursor + 1 < runValid.Length && runValid[runCursor + 1] != 0) runCursor++;
                        int runEnd = runCursor;
                        int runLen = runEnd - runStart + 1;
                        runCursor++;

                        // 严格剔除孤立单段与短双段 (runLen < 3)，绝不投放断开留缝的黑顶切片
                        if (runLen < 3) continue;

                        for (int ri = runStart; ri <= runEnd; ri++)
                        {
                            float3 basePos = runPos[ri];
                            float2 emitXZ = new float2(basePos.x, basePos.z);
                            float2 faceDir = runOutDir[ri];
                            float scY = runScaleY[ri];
                            byte kind;
                            bool shifted = false;

                            if (ri == runStart || ri == runEnd)
                            {
                                int neighborIdx = (ri == runStart) ? (ri + 1) : (ri - 1);
                                float2 toNeighbor = math.normalizesafe(new float2(runPos[neighborIdx].x - basePos.x, runPos[neighborIdx].z - basePos.z), float2.zero);
                                // 本地 +X = cross(up, intoLand) = (-faceDir.y, faceDir.x)；End3m 在 -X 满高对接、+X 渐隐收尾
                                float2 rightDir = new float2(-faceDir.y, faceDir.x);
                                if (math.dot(toNeighbor, rightDir) < 0f)
                                {
                                    // 邻接主体在 -X：End3m 向内靠拢 1.1m 与主体咬合，+X 尾端自然渐隐埋坡
                                    emitXZ += toNeighbor * 1.10f;
                                    kind = (byte)EcoCutbankModuleKind.End3m;
                                }
                                else
                                {
                                    // 邻接主体在 +X：用弧形收尾 CurveOut6m 向内靠拢 0.55m 并微埋 0.14m，避免 End3m 平头外露
                                    emitXZ += toNeighbor * 0.55f - faceDir * 0.14f;
                                    kind = (byte)EcoCutbankModuleKind.CurveOut6m;
                                }
                                shifted = true;
                            }
                            else
                            {
                                kind = runCurv[ri] > 0.34f
                                    ? (byte)EcoCutbankModuleKind.CurveOut6m
                                    : (byte)EcoCutbankModuleKind.Straight6m;
                            }

                            if (emitXZ.x < minX || emitXZ.x > maxX || emitXZ.y < minZ || emitXZ.y > maxZ) continue;

                            float hAnchor = runShoulderH[ri];
                            if (shifted)
                            {
                                hAnchor = TerrainV6ContinuousField.EvaluatePointCore(
                                    in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                                    emitXZ.x, emitXZ.y, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                            }
                            float emitY = hAnchor - 0.12f * scY;

                            uint h = FastNoiseLite.HashUint(unchecked((uint)z.SubSeed), (uint)(ri * 2 + sideIdx), 0x43555442u, planetSeed);
                            outCutbanks.Add(new EcoCutbankPlacement
                            {
                                PositionWS = new float3(emitXZ.x, emitY, emitXZ.y),
                                OutwardToRiverXZ = faceDir,
                                ScaleXZ = math.lerp(1.02f, 1.12f, (h & 0xFFu) * (1.0f / 255.0f)),
                                ScaleY = scY,
                                ModuleKind = kind,
                                WearSeed = (byte)((h >> 8) & 0xFFu),
                            });

                            // 崖脚崩塌滑坡土扇：仅在连续陡坎中段（ri > runStart && ri < runEnd）锚定，绝不孤立贴在缓坡上
                            if (ri > runStart && ri < runEnd && (((ri - runStart) & 1) == 0 || runCurv[ri] > 0.38f))
                            {
                                float2 fanXZ = math.lerp(emitXZ, runToePt[ri], 0.80f);
                                if (fanXZ.x >= minX && fanXZ.x <= maxX && fanXZ.y >= minZ && fanXZ.y <= maxZ)
                                {
                                    float fanH = TerrainV6ContinuousField.EvaluatePointCore(
                                        in planet, planetSeed, hasOceanZone, in oceanZone, in zones, localZones.AsArray(), in runtimeOverrides,
                                        fanXZ.x, fanXZ.y, out _, out float fanRoad, out _, out _, out _, out _, out _, out _, out _, out _);
                                    if (fanRoad < 0.08f && fanH > WaterY - 0.12f && fanH < hAnchor - 0.75f)
                                    {
                                        outCutbanks.Add(new EcoCutbankPlacement
                                        {
                                            PositionWS = new float3(fanXZ.x, fanH - 0.06f, fanXZ.y),
                                            OutwardToRiverXZ = faceDir,
                                            ScaleXZ = math.lerp(0.95f, 1.24f, ((h >> 16) & 0xFFu) * (1.0f / 255.0f)),
                                            ScaleY = math.clamp(scY * 0.72f, 0.70f, 1.05f),
                                            ModuleKind = (byte)EcoCutbankModuleKind.SlumpFan,
                                            WearSeed = (byte)((h >> 24) & 0xFFu),
                                        });
                                    }
                                }
                            }
                        }
                    }
                }
            }

            runValid.Dispose();
            runPos.Dispose();
            runToePt.Dispose();
            runOutDir.Dispose();
            runScaleY.Dispose();
            runCurv.Dispose();
            runShoulderH.Dispose();
            localZones.Dispose();
        }

        /// <summary>
        /// ECO-R19：严格限定于 5 类天然/人文锚点（大路弯外侧、岔路口外缘、跨河渡口/桥头、废墟镇边缘路侧、坡顶视野口），
        /// 断续摆放残破木栅栏、低矮石墙、风化路标与桥头矮墩（退让路缘 0.6~1.8m、单段 <=6m、全图 <3%、严禁入雪线或挡路）。
        /// </summary>
        public static void CollectDeterministicRoadsideStoryPropsForRegion(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            in TerrainEcologyParamsBlittable eco,
            float minX,
            float minZ,
            float maxX,
            float maxZ,
            ref NativeList<EcoStoryPropPlacement> outProps)
        {
            outProps.Clear();
            float density = math.clamp(eco.RoadsideStoryDensity, 0.0f, 1.50f);
            if (density <= 0.01f) return;

            var localZones = new NativeList<int>(40, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in zones, in bucketRanges, in bucketZoneIndices,
                (int)math.floor(minX - 24f),
                (int)math.floor(minZ - 24f),
                (int)math.ceil(maxX + 24f),
                (int)math.ceil(maxZ + 24f),
                ref localZones);
            NativeArray<int> sortedArr = localZones.AsArray();

            int roadCount = 0;
            for (int zi = 0; zi < sortedArr.Length; zi++)
            {
                if (zones[sortedArr[zi]].Kind == MacroZoneKind.RoadCorridor) roadCount++;
            }
            if (roadCount == 0)
            {
                localZones.Dispose();
                return;
            }

            float triggerProbScale = math.clamp(0.55f * density, 0.0f, 0.85f);
            const int maxPerRegion = 16;

            for (int zi = 0; zi < sortedArr.Length && outProps.Length < maxPerRegion; zi++)
            {
                MacroZoneV6 z = zones[sortedArr[zi]];
                if (z.Kind != MacroZoneKind.RoadCorridor) continue;

                float2 a = new float2(z.Ax, z.Ay);
                float2 b = new float2(z.Bx, z.By);
                float segLen = math.length(b - a);
                if (segLen < 3.5f) continue;

                float2 segDir = (b - a) / segLen;
                float2 leftPerp = new float2(-segDir.y, segDir.x);
                float2 mid = (a + b) * 0.5f;
                if (mid.x < minX - 6f || mid.x > maxX + 6f || mid.y < minZ - 6f || mid.y > maxZ + 6f) continue;

                bool isRural = z.Radius <= 2;
                float roadHalfW = isRural ? math.max(1.85f, z.Radius - 0.15f) : math.max(2.5f, (float)z.Radius);

                // 判断是否命中 5 类锚点之一
                bool isCurve = false;
                float curveOutSide = 1.0f;
                bool isJunction = false;
                int adjCount = 0;
                bool isNearTown = false;
                for (int zj = 0; zj < sortedArr.Length; zj++)
                {
                    if (zj == zi) continue;
                    MacroZoneV6 nz = zones[sortedArr[zj]];
                    if (nz.Kind == MacroZoneKind.RoadCorridor)
                    {
                        float2 na = new float2(nz.Ax, nz.Ay);
                        float2 nb = new float2(nz.Bx, nz.By);
                        float nLen = math.length(nb - na);
                        if (nLen < 1.0f) continue;
                        bool connectsEnd = math.distancesq(b, na) < 9.0f || math.distancesq(a, nb) < 9.0f ||
                                           math.distancesq(b, nb) < 9.0f || math.distancesq(a, na) < 9.0f;
                        if (!connectsEnd) continue;
                        adjCount++;
                        float2 nDir = (nb - na) / nLen;
                        if (math.dot(nDir, segDir) < 0f) nDir = -nDir;
                        float dotAng = math.clamp(math.dot(segDir, nDir), -1.0f, 1.0f);
                        if (dotAng < 0.978f) // 折角 > ~12° 判定为大路弯
                        {
                            isCurve = true;
                            float crossZ = segDir.x * nDir.y - segDir.y * nDir.x;
                            curveOutSide = crossZ >= 0f ? -1.0f : 1.0f;
                        }
                    }
                    else if (nz.Kind == MacroZoneKind.RuinTownBounds)
                    {
                        float dt = math.length(mid - new float2(nz.Ax, nz.Ay));
                        if (dt >= nz.OuterRadius - 4.0f && dt <= nz.OuterRadius + 18.0f) isNearTown = true;
                    }
                }
                if (adjCount >= 3) isJunction = true;

                float midH = TerrainV6ContinuousField.EvaluatePointCore(
                    in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedArr, in runtimeOverrides,
                    mid.x, mid.y, out _, out _, out _, out _, out _, out _, out byte midOc, out _, out _, out _);
                if (midOc != 0) continue;

                EvaluateRoadRiverContext(planetSeed, in zones, in sortedArr, mid.x, mid.y, midH - WaterY,
                    out _, out _, out _, out _, out float riverProx, out _, out _);
                bool isBridgeHead = riverProx > 0.32f && midH > WaterY + 0.12f;

                // 坡顶视野口判定
                float hAhead = TerrainV6ContinuousField.EvaluatePointCore(
                    in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedArr, in runtimeOverrides,
                    mid.x + segDir.x * 6.0f, mid.y + segDir.y * 6.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                float hBack = TerrainV6ContinuousField.EvaluatePointCore(
                    in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedArr, in runtimeOverrides,
                    mid.x - segDir.x * 6.0f, mid.y - segDir.y * 6.0f, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
                bool isCrestVista = (midH - hAhead > 0.45f) && (midH - hBack > 0.25f);

                if (!isCurve && !isJunction && !isBridgeHead && !isNearTown && !isCrestVista) continue;

                // 严禁使用局部 sortedArr 索引 zi 参与哈希（否则大区域查询与 32m 单瓦片渲染结果不一致！）
                uint h = FastNoiseLite.HashUint(
                    unchecked((uint)z.Ax * 73856093u ^ (uint)z.Bx * 19349663u),
                    unchecked((uint)z.Ay * 83492791u ^ (uint)z.By * 2654435761u),
                    0x53544F52u,
                    planetSeed);
                float roll = (h & 0xFFu) * (1.0f / 255.0f);
                float anchorMult = isBridgeHead ? 1.35f : (isJunction ? 1.25f : (isCurve ? 1.05f : 0.85f));
                if (roll > math.min(0.92f, triggerProbScale * anchorMult)) continue;

                // 选择外侧并严格退让 roadHalfW + [0.75..1.65m]，绝不侵入车辙与路面
                float sideSign = isCurve ? curveOutSide : (((h >> 8) & 1u) == 0u ? 1.0f : -1.0f);
                float setback = roadHalfW + math.lerp(0.75f, 1.65f, ((h >> 9) & 0x1Fu) * (1.0f / 31.0f));
                float2 basePt = mid + leftPerp * (sideSign * setback);
                if (basePt.x < minX || basePt.x >= maxX || basePt.y < minZ || basePt.y >= maxZ) continue;

                // 开局 R25m 核心绝不清障干扰
                float dxC = basePt.x - planet.CoreX;
                float dzC = basePt.y - planet.CoreY;
                if (planet.StartGuaranteeEnabled != 0 && (dxC * dxC + dzC * dzC) < 25.0f * 25.0f) continue;

                // 精确校验最终点位距离任何路段均 >= roadHalfW + 0.65m（防弯道内插撞另一条路）
                float pH = EvaluateWithNormalAndCurv(
                    in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedArr, in runtimeOverrides,
                    basePt.x, basePt.y, 0.8f, out float3 pNrm, out _, out _, out float pRoadMask, out float pPad,
                    out _, out byte pOc, out _, out _);
                if (pOc != 0 || pRoadMask > 0.14f || pPad > 0.25f || pH < WaterY + 0.18f) continue;

                EvaluateRoadRiverContext(planetSeed, in zones, in sortedArr, basePt.x, basePt.y, pH - WaterY,
                    out float finalRoadDist, out float finalRoadHW, out _, out _, out _, out _, out _);
                if (finalRoadDist < finalRoadHW + 0.62f) continue;

                // ECO-R16 雪线绝生硬门禁（禁止任何栅栏/路标/矮墙跑上雪山或极陡岩壁）
                TerrainEcologyField.ComputeSlopeAndAspect(pNrm, out float pSlopeDeg, out _, out _);
                float pSnow = TerrainEcologyField.EstimateSceneSnowWeight01(basePt, pH, pNrm.y, in eco);
                if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(pH, pSlopeDeg, pSnow, in eco)) continue;

                byte kind;
                if (isBridgeHead) kind = (((h >> 14) & 1u) == 0u) ? (byte)3 : (byte)1; // 桥头矮墩 / 低石墙
                else if (isJunction) kind = (byte)2; // 岔路口风化路标
                else if (isNearTown) kind = (((h >> 15) & 1u) == 0u) ? (byte)1 : (byte)0; // 矮石墙 / 残木栅栏
                else kind = (((h >> 16) & 3u) == 0u) ? (byte)2 : (byte)0; // 路弯/坡缘断续木栅栏或孤立路标

                float roadYawDeg = math.degrees(math.atan2(segDir.x, segDir.y)) + ((((h >> 18) & 0x0Fu) * (1.0f / 15.0f)) - 0.5f) * 14.0f;
                float sc = math.lerp(0.76f, 0.96f, ((h >> 22) & 0x0Fu) * (1.0f / 15.0f));
                float scY = kind == 2 ? math.lerp(0.72f, 0.92f, ((h >> 26) & 0x0Fu) * (1.0f / 15.0f)) : math.lerp(0.65f, 0.88f, ((h >> 26) & 0x0Fu) * (1.0f / 15.0f));

                outProps.Add(new EcoStoryPropPlacement
                {
                    PositionWS = new float3(basePt.x, pH - 0.08f, basePt.y),
                    YawDeg = roadYawDeg,
                    ScaleXZ = sc,
                    ScaleY = scY,
                    StoryKind = kind,
                    WearSeed = (byte)((h >> 20) & 0xFFu),
                });

                // 单处连续长度 <= 6m：仅栅栏/矮石墙偶发第 2 节且留 ~3.4m 断续缺口
                if ((kind == 0 || kind == 1) && isCurve && ((h >> 24) & 3u) == 1u && outProps.Length < maxPerRegion)
                {
                    float2 seg2 = basePt + segDir * 3.4f;
                    if (seg2.x >= minX && seg2.x < maxX && seg2.y >= minZ && seg2.y < maxZ)
                    {
                        float h2 = EvaluateWithNormalAndCurv(
                            in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedArr, in runtimeOverrides,
                            seg2.x, seg2.y, 0.8f, out float3 n2, out _, out _, out float r2, out _, out _, out byte oc2, out _, out _);
                        EvaluateRoadRiverContext(planetSeed, in zones, in sortedArr, seg2.x, seg2.y, h2 - WaterY,
                            out float rd2, out float rhw2, out _, out _, out _, out _, out _);
                        TerrainEcologyField.ComputeSlopeAndAspect(n2, out float sl2, out _, out _);
                        float sn2 = TerrainEcologyField.EstimateSceneSnowWeight01(seg2, h2, n2.y, in eco);
                        if (oc2 == 0 && r2 <= 0.14f && rd2 >= rhw2 + 0.62f && h2 >= WaterY + 0.18f &&
                            !TerrainEcologyField.IsInSnowOrSteepNoFloraZone(h2, sl2, sn2, in eco))
                        {
                            outProps.Add(new EcoStoryPropPlacement
                            {
                                PositionWS = new float3(seg2.x, h2 - 0.10f, seg2.y),
                                YawDeg = roadYawDeg + 8.0f,
                                ScaleXZ = sc * 0.90f,
                                ScaleY = scY * 0.85f,
                                StoryKind = kind,
                                WearSeed = (byte)(h & 0xFFu),
                            });
                        }
                    }
                }
            }

            localZones.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ComputeNormalAndCurvFromCenter(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            in TerrainEcologyParamsBlittable eco,
            float wx,
            float wz,
            float hC,
            float eps,
            out float3 normalWS,
            out float planCurv,
            out float profileCurv)
        {
            float hL = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx - eps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hR = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx + eps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hD = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx, wz - eps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hU = TerrainV6ContinuousField.EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx, wz + eps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);

            float inv2E = 0.5f / math.max(0.1f, eps);
            float invESq = 1.0f / math.max(0.01f, eps * eps);
            float dhdx = (hR - hL) * inv2E;
            float dhdz = (hU - hD) * inv2E;
            normalWS = math.normalize(new float3(-dhdx, 1.0f, -dhdz));

            float lap = -(hL + hR + hD + hU - 4.0f * hC) * invESq;
            float curvNorm = math.clamp(lap * 1.85f, -1.0f, 1.0f);
            profileCurv = curvNorm;
            planCurv = curvNorm;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateWithNormalAndCurv(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float wx,
            float wz,
            float eps,
            out float3 normalWS,
            out float planCurv,
            out float profileCurv,
            out float roadMask,
            out float flatPadMask,
            out byte biome,
            out byte isOcean,
            out float jungleW,
            out float meadowW)
        {
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            float hC = TerrainV6ContinuousField.EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco,
                wx, wz,
                out _, out roadMask, out _, out flatPadMask, out biome, out _, out isOcean,
                out jungleW, out meadowW, out _);
            ComputeNormalAndCurvFromCenter(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco,
                wx, wz, hC, eps,
                out normalWS, out planCurv, out profileCurv);
            return hC;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float DistToSegment(float px, float pz, float ax, float az, float bx, float bz, out float2 closest, out float2 tan)
        {
            float dx = bx - ax;
            float dz = bz - az;
            float lenSq = dx * dx + dz * dz;
            if (lenSq <= 1e-6f)
            {
                closest = new float2(ax, az);
                tan = new float2(0f, 1f);
                return math.length(new float2(px - ax, pz - az));
            }
            float t = math.saturate(((px - ax) * dx + (pz - az) * dz) / lenSq);
            closest = new float2(ax + dx * t, az + dz * t);
            float invLen = math.rsqrt(lenSq);
            tan = new float2(dx * invLen, dz * invLen);
            return math.length(new float2(px - closest.x, pz - closest.y));
        }
    }
}
