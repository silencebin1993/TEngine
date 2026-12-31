// TerrainV6AquaticTileJob — Burst-compiled 16x16m world-aligned 3-layer aquatic flora tile generator.
// Emits 5 ecological slots inside the existing 32-byte TerrainPropInstance format (zero struct change):
//   0 = SubmergedWeed (depth 0.10..0.95m, slow/moderate flow; rendered BEFORE water for refraction + caustics)
//   1 = FloatingLilyPad (depth 0.05..1.60m, strictly stagnant flow < 0.30; inner bends, oxbows, lakes, oasis)
//   2 = TallReed        (HAND -0.28..+0.68m, emergent dense clusters standing in shallow water & moist shore)
//   3 = Cattail         (HAND -0.24..+0.42m, emergent clumps favoring calm inner bends & oxbow swales)
//   4 = RiparianSedge   (HAND -0.10..+0.95m, 3x-5x denser moist-bank sedge belt; cutbank toes left open)
// Dry tiles skip in O(1) via coarse 5x5 height probe (zero overhead away from water).

using System;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public static class TerrainV6AquaticConst
    {
        public const float TileSizeM = 16.0f;
        public const int CapSubmergedPerTile = 320;
        public const int CapFloatingPerTile = 220;
        public const int CapTallReedPerTile = 256;
        public const int CapCattailPerTile = 160;
        public const int CapRiparianSedgePerTile = 256;
        public const int CountSlots = 5;

        public const byte LayerSubmergedWeed = 0;
        public const byte LayerFloatingLilyPad = 1;
        public const byte LayerTallReed = 2;
        public const byte LayerCattail = 3;
        public const byte LayerRiparianSedge = 4;
    }

    /// <summary>
    /// AOT 侧可复用单瓦片水生植物原生暂存区（供 HotFix 流式器持有并 Dispose，严守 HotFix 零原生容器铁律）。
    /// </summary>
    public sealed class TerrainV6AquaticScratch : IDisposable
    {
        internal NativeArray<TerrainPropInstance> Submerged;
        internal NativeArray<TerrainPropInstance> Floating;
        internal NativeArray<TerrainPropInstance> TallReed;
        internal NativeArray<TerrainPropInstance> Cattail;
        internal NativeArray<TerrainPropInstance> Sedge;
        internal NativeArray<int> Counts;

        public TerrainV6AquaticScratch()
        {
            Submerged = new NativeArray<TerrainPropInstance>(TerrainV6AquaticConst.CapSubmergedPerTile, Allocator.Persistent);
            Floating = new NativeArray<TerrainPropInstance>(TerrainV6AquaticConst.CapFloatingPerTile, Allocator.Persistent);
            TallReed = new NativeArray<TerrainPropInstance>(TerrainV6AquaticConst.CapTallReedPerTile, Allocator.Persistent);
            Cattail = new NativeArray<TerrainPropInstance>(TerrainV6AquaticConst.CapCattailPerTile, Allocator.Persistent);
            Sedge = new NativeArray<TerrainPropInstance>(TerrainV6AquaticConst.CapRiparianSedgePerTile, Allocator.Persistent);
            Counts = new NativeArray<int>(TerrainV6AquaticConst.CountSlots, Allocator.Persistent);
        }

        internal NativeArray<TerrainPropInstance> GetSlot(int idx)
        {
            switch (idx)
            {
                case 0: return Submerged;
                case 1: return Floating;
                case 2: return TallReed;
                case 3: return Cattail;
                default: return Sedge;
            }
        }

        public void Dispose()
        {
            if (Submerged.IsCreated) Submerged.Dispose();
            if (Floating.IsCreated) Floating.Dispose();
            if (TallReed.IsCreated) TallReed.Dispose();
            if (Cattail.IsCreated) Cattail.Dispose();
            if (Sedge.IsCreated) Sedge.Dispose();
            if (Counts.IsCreated) Counts.Dispose();
        }
    }

    /// <summary>
    /// 供 HotFix GameLogic 零原生容器依赖调用的水生植物 AOT Burst 调度门面（严守 HybridCLR 边界）。
    /// </summary>
    public static class TerrainV6AquaticRunner
    {
        public static void RunTileManaged(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            float waterLevelY,
            TerrainV6AquaticScratch scratch,
            TerrainPropInstance[][] outSlots,
            int[] outCounts)
        {
            if (plan == null || !plan.IsCreated || scratch == null || !scratch.Counts.IsCreated)
            {
                if (outCounts != null)
                {
                    for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                }
                return;
            }

            RunTile(
                plan,
                in eco,
                originOffset,
                tileX,
                tileZ,
                waterLevelY,
                scratch.Submerged,
                scratch.Floating,
                scratch.TallReed,
                scratch.Cattail,
                scratch.Sedge,
                scratch.Counts);

            int slotCount = math.min(TerrainV6AquaticConst.CountSlots, math.min(outSlots.Length, outCounts.Length));
            for (int s = 0; s < slotCount; s++)
            {
                TerrainPropInstance[] dst = outSlots[s];
                int len = math.min(scratch.Counts[s], dst.Length);
                outCounts[s] = len;
                if (len > 0)
                {
                    NativeArray<TerrainPropInstance>.Copy(scratch.GetSlot(s), 0, dst, 0, len);
                }
            }
        }

        public static void RunTile(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            float waterLevelY,
            NativeArray<TerrainPropInstance> outSubmerged,
            NativeArray<TerrainPropInstance> outFloating,
            NativeArray<TerrainPropInstance> outTallReed,
            NativeArray<TerrainPropInstance> outCattail,
            NativeArray<TerrainPropInstance> outSedge,
            NativeArray<int> outCounts)
        {
            if (plan == null || !plan.IsCreated)
            {
                for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                return;
            }
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var job = new JobBuildAquaticTileV6
            {
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Eco = eco,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TileX = tileX,
                TileZ = tileZ,
                WaterLevelY = waterLevelY,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                OutSubmerged = outSubmerged,
                OutFloating = outFloating,
                OutTallReed = outTallReed,
                OutCattail = outCattail,
                OutSedge = outSedge,
                OutCounts = outCounts,
            };
            job.Run();
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildAquaticTileV6 : IJob
    {
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;
        public TerrainEcologyParamsBlittable Eco;
        public float3 OriginOffset;

        public int TileX;
        public int TileZ;
        public float WaterLevelY;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        public NativeArray<TerrainPropInstance> OutSubmerged;
        public NativeArray<TerrainPropInstance> OutFloating;
        public NativeArray<TerrainPropInstance> OutTallReed;
        public NativeArray<TerrainPropInstance> OutCattail;
        public NativeArray<TerrainPropInstance> OutSedge;
        public NativeArray<int> OutCounts; // 0..4

        public void Execute()
        {
            for (int i = 0; i < OutCounts.Length; i++) OutCounts[i] = 0;

            const float TileSize = TerrainV6AquaticConst.TileSizeM;
            float minWx = TileX * TileSize;
            float minWz = TileZ * TileSize;
            float maxWx = minWx + TileSize;
            float maxWz = minWz + TileSize;
            int iSeed = unchecked((int)PlanetSeed);

            var localZones = new NativeList<int>(24, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                (int)math.floor(minWx - 24f),
                (int)math.floor(minWz - 24f),
                (int)math.ceil(maxWx + 24f),
                (int)math.ceil(maxWz + 24f),
                ref localZones);
            NativeArray<int> sortedArr = localZones.AsArray();

            // O(1) 旱地瓦片极速早退：先检查是否存在邻近河/湖/泉塘，再做 5x5 粗网格探测（无水域 0 开销）
            bool hasWaterZoneNear = HasOceanZone != 0;
            for (int k = 0; k < sortedArr.Length && !hasWaterZoneNear; k++)
            {
                MacroZoneKind kind = Zones[sortedArr[k]].Kind;
                if (kind == MacroZoneKind.RiverChannel || kind == MacroZoneKind.LakeBasin)
                {
                    hasWaterZoneNear = true;
                }
            }
            if (!hasWaterZoneNear && Planet.StartGuaranteeEnabled != 0)
            {
                float oX = Planet.CoreX;
                float oZ = Planet.CoreY + 17.0f;
                if (oX >= minWx - 8f && oX <= maxWx + 8f && oZ >= minWz - 8f && oZ <= maxWz + 8f)
                {
                    hasWaterZoneNear = true;
                }
            }

            if (!hasWaterZoneNear)
            {
                localZones.Dispose();
                return;
            }

            float coarseMinH = float.MaxValue;
            for (int pz = 0; pz < 5; pz++)
            {
                float wz = minWz + pz * 4.0f;
                for (int px = 0; px < 5; px++)
                {
                    float wx = minWx + px * 4.0f;
                    float h = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                        wx, wz, out _, out _, out _, out _, out _, out _, out byte isOc, out _, out _, out _);
                    if (isOc != 0) { coarseMinH = math.min(coarseMinH, WaterLevelY - 1.5f); break; }
                    if (h < coarseMinH) coarseMinH = h;
                }
            }
            if (coarseMinH > WaterLevelY + 1.15f)
            {
                localZones.Dispose();
                return;
            }

            // 预采样 18x18 (1m 步距 + 1m Halo) 精确高度场与生态场
            const int GDim = 18;
            int totalPts = GDim * GDim;
            var gridH = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridRoad = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridBiome = new NativeArray<byte>(totalPts, Allocator.Temp);
            var gridOcean = new NativeArray<byte>(totalPts, Allocator.Temp);

            bool anyInBand = false;
            for (int gz = 0; gz < GDim; gz++)
            {
                float wz = minWz - 1.0f + gz;
                int row = gz * GDim;
                for (int gx = 0; gx < GDim; gx++)
                {
                    float wx = minWx - 1.0f + gx;
                    int idx = row + gx;
                    float h = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                        wx, wz, out _, out float rMask, out _, out _, out byte biome, out _, out byte isOc, out _, out _, out _);
                    gridH[idx] = h;
                    gridRoad[idx] = rMask;
                    gridBiome[idx] = biome;
                    gridOcean[idx] = isOc;
                    if (h >= WaterLevelY - 1.65f && h <= WaterLevelY + 0.98f &&
                        (biome == BiomeIdV6.ReturnValley || biome == BiomeIdV6.TemperateValley || biome == BiomeIdV6.OvergrownJungle))
                    {
                        anyInBand = true;
                    }
                }
            }

            if (!anyInBand)
            {
                gridH.Dispose(); gridRoad.Dispose(); gridBiome.Dispose(); gridOcean.Dispose();
                localZones.Dispose();
                return;
            }

            int cSub = 0, cFloat = 0, cReed = 0, cCattail = 0, cSedge = 0;

            // 使用 0.80m 细密世界格点（20x20 网格）实现 3~5 倍加密自然挺水/浮叶/沉水簇群
            const int SubGrid = 20;
            const float step = TileSize / SubGrid; // 0.80m
            float densityMult = math.clamp(Eco.RiparianSedgeDensity, 0.25f, 2.20f);

            for (int iz = 0; iz < SubGrid; iz++)
            {
                for (int ix = 0; ix < SubGrid; ix++)
                {
                    int globalIx = TileX * SubGrid + ix;
                    int globalIz = TileZ * SubGrid + iz;
                    uint h = FastNoiseLite.HashUint(unchecked((uint)globalIx), unchecked((uint)globalIz), 0x41515541u, PlanetSeed);

                    float jx = (((h & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 0.82f;
                    float lz = math.clamp((iz + 0.5f + ((((h >> 8) & 0xFFu) * (1.0f / 255.0f)) - 0.5f) * 0.82f) * step, 0.02f, TileSize - 0.02f);
                    float lx = math.clamp((ix + 0.5f + jx) * step, 0.02f, TileSize - 0.02f);
                    float wx = minWx + lx;
                    float wz = minWz + lz;

                    SampleGrid(in gridH, in gridRoad, in gridBiome, in gridOcean, lx, lz,
                        out float hC, out float slopeDeg, out float roadMask, out byte biomeId, out byte isOc);

                    // 未净化/战区/酸湖/热寂/白潮/荒原/咸海严禁滋生新鲜绿睡莲、鲜绿芦苇、香蒲与沉水草（0 影响 Biome 0/9 草原与 Biome 8 丛林）
                    if (biomeId != BiomeIdV6.ReturnValley &&
                        biomeId != BiomeIdV6.TemperateValley &&
                        biomeId != BiomeIdV6.OvergrownJungle)
                    {
                        continue;
                    }

                    float handM = hC - WaterLevelY;
                    if (handM > 0.96f || handM < -1.65f) continue;
                    if (roadMask > 0.35f) continue;
                    if (isOc != 0 && handM < -0.60f) continue; // 仅浅海湾岸带放少量挺水/沉水

                    // 与水网格完全同源的流速/流向/滞水评估
                    EvaluateWaterFlowPoint(
                        iSeed, wx, wz, handM, in sortedArr,
                        out float2 flowDir, out float flowSpeed01, out float stagnation01, out float gentleSide01, out float paleo01);

                    float depthM = math.max(0f, -handM);
                    float clumpLow = FastNoiseLite.Fbm01(iSeed ^ 0x41515031, wx, wz, 0.095f, 2);
                    float clumpHigh = FastNoiseLite.OpenSimplex201(iSeed ^ 0x41515032, wx * 0.24f, wz * 0.24f);
                    float patchMask = clumpLow * 0.65f + clumpHigh * 0.35f;

                    float yawDeg = ((h >> 12) & 0xFFu) * (360.0f / 256.0f);
                    byte colorSeed = (byte)((h >> 20) & 0xFFu);
                    float roll01 = ((h >> 16) & 0xFFu) * (1.0f / 255.0f);
                    float flowAng = math.atan2(flowDir.y, flowDir.x); // [-pi, pi]
                    if (flowAng < 0f) flowAng += 6.2831853f;
                    ushort flowAngU16 = (ushort)math.clamp((int)math.round(flowAng * (65535.0f / 6.2831853f)), 0, 65535);
                    byte flowSpdByte = (byte)math.clamp((int)math.round(flowSpeed01 * 255.0f), 0, 255);
                    byte depthByte = (byte)math.clamp((int)math.round(math.saturate(depthM / 1.6f) * 255.0f), 0, 255);

                    // ── 层 1: 沉水摆动水草（水深 0.12..0.90m，低中流速，河槽边沿与浅湾成丛；避开急流主航道中央）──
                    if (isOc == 0 && depthM >= 0.12f && depthM <= 0.90f && flowSpeed01 < 0.58f && cSub < OutSubmerged.Length)
                    {
                        float subProb = FastNoiseLite.Smoothstep(0.32f, 0.70f, patchMask)
                                      * (1.0f - FastNoiseLite.Smoothstep(0.38f, 0.58f, flowSpeed01))
                                      * (0.55f + 0.45f * math.sin(math.saturate((depthM - 0.10f) / 0.85f) * 3.14159f))
                                      * 0.86f * math.min(densityMult, 1.45f);
                        if (roll01 < subProb)
                        {
                            float scXZ = math.lerp(0.75f, 1.38f, (colorSeed & 0x0Fu) / 15.0f);
                            float scY = math.clamp(depthM * math.lerp(0.78f, 1.12f, ((colorSeed >> 4) & 0x0Fu) / 15.0f), 0.16f, 0.88f);
                            // 编码：VisualPack.g=Layer, b=colorSeed, a=flowSpeedByte; AuxMeta.low16=flowAngU16, bits16..23=depthByte
                            var inst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.02f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ, scY),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ, 0, TerrainPropPackV6.KindFlagGrass),
                                VisualPack = (uint)(biomeId & 0x0F) | ((uint)TerrainV6AquaticConst.LayerSubmergedWeed << 8) | ((uint)colorSeed << 16) | ((uint)flowSpdByte << 24),
                                AuxMeta = (uint)flowAngU16 | ((uint)depthByte << 16) | ((uint)TerrainPropPackV6.KindFlagGrass << 24),
                            };
                            OutSubmerged[cSub++] = inst;
                        }
                    }

                    // ── 层 2: 水面荷叶/睡莲/浮萍垫（严格限低流速 < 0.30 的静水湾、古河槽、湖湾与泉塘）──
                    float rollFloat = (((h >> 24) ^ (h >> 8)) & 0xFFu) * (1.0f / 255.0f);
                    if (isOc == 0 && depthM >= 0.05f && depthM <= 1.60f && flowSpeed01 < 0.30f && cFloat < OutFloating.Length)
                    {
                        float calmFactor = 1.0f - FastNoiseLite.Smoothstep(0.14f, 0.30f, flowSpeed01);
                        float matPatch = FastNoiseLite.OpenSimplex201(iSeed ^ 0x4C494C59, wx * 0.14f, wz * 0.14f) * 0.60f
                                       + clumpHigh * 0.40f;
                        float floatProb = FastNoiseLite.Smoothstep(0.36f, 0.72f, matPatch) * calmFactor * (0.48f + 0.52f * stagnation01) * 0.72f;
                        if (rollFloat < floatProb)
                        {
                            float sc = math.lerp(0.65f, 1.38f, (colorSeed & 0x1Fu) / 31.0f);
                            float yJitter = 0.016f + (colorSeed & 0x07u) * 0.0018f;
                            var inst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + WaterLevelY + yJitter, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sc, sc),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sc, 0, TerrainPropPackV6.KindFlagGrass),
                                VisualPack = (uint)(biomeId & 0x0F) | ((uint)TerrainV6AquaticConst.LayerFloatingLilyPad << 8) | ((uint)colorSeed << 16) | ((uint)flowSpdByte << 24),
                                AuxMeta = (uint)flowAngU16 | ((uint)depthByte << 16) | ((uint)TerrainPropPackV6.KindFlagGrass << 24),
                            };
                            OutFloating[cFloat++] = inst;
                        }
                    }

                    // ── 层 3: ECO-R18 河岸挺水植物成簇聚团与透气留白（仅 35%~45% 岸段聚团，留出 55%~65% 干净卵石/湿砂岸线，簇内边矮心高）──
                    bool inFastMainChannel = handM < -0.02f && flowSpeed01 > 0.52f;
                    bool tooDeepForFastFlow = handM < -0.10f && flowSpeed01 > 0.38f;
                    if (!inFastMainChannel && !tooDeepForFastFlow && handM >= -0.22f && handM <= 0.95f && slopeDeg < 29.0f && hC < Eco.SnowlineNoFloraY)
                    {
                        if (!TerrainEcologyField.EvaluateRiparianClusterGate(
                                iSeed, new float2(wx, wz), flowDir, paleo01, gentleSide01, stagnation01, in Eco, out float clumpCore01))
                        {
                            continue;
                        }
                        // 外弯冲刷崖脚刻意稀疏留白，内弯缓岸与古河槽自然成簇
                        float cutbankSuppress = (gentleSide01 < 0.30f && slopeDeg > 16.0f && handM > -0.02f) ? 0.18f : 1.0f;
                        float slopeFade = 1.0f - FastNoiseLite.Smoothstep(20.0f, 29.0f, slopeDeg);
                        float edgeEnvelope = FastNoiseLite.Smoothstep(-0.23f, -0.06f, handM) * (1.0f - FastNoiseLite.Smoothstep(0.55f, 0.95f, handM));
                        float clumpGate = math.lerp(0.62f, 1.00f, clumpCore01);
                        float baseProb = math.max(edgeEnvelope * clumpGate, paleo01 * 0.65f) * slopeFade * cutbankSuppress * math.min(densityMult * 0.92f, 1.35f);
                        // 群内高度阶梯：边缘缩至 0.56~0.75x，中心保持 1.00~1.22x，绝不齐平一刀齐
                        float tierHeightMult = math.lerp(0.58f, 1.18f, clumpCore01);

                        if (roll01 < baseProb)
                        {
                            float spRoll = ((h >> 24) & 0xFFu) * (1.0f / 255.0f);
                            // 浅水带 (-0.28..+0.18m) 偏高芦苇与香蒲；湿润岸带 (+0.05..+0.95m) 高密深绿莎草 + 芦苇混生
                            byte layer;
                            float scXZ;
                            float scY;
                            if (handM < 0.18f && isOc == 0)
                            {
                                if (spRoll < 0.50f && cReed < OutTallReed.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerTallReed;
                                    scXZ = math.lerp(0.82f, 1.32f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.88f, 1.38f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else if (spRoll < 0.80f && flowSpeed01 < 0.45f && cCattail < OutCattail.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerCattail;
                                    scXZ = math.lerp(0.78f, 1.24f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.86f, 1.30f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else if (cSedge < OutSedge.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerRiparianSedge;
                                    scXZ = math.lerp(0.88f, 1.36f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.84f, 1.24f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else continue;
                            }
                            else
                            {
                                if (spRoll < 0.24f && cReed < OutTallReed.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerTallReed;
                                    scXZ = math.lerp(0.78f, 1.22f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.80f, 1.26f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else if (spRoll < 0.36f && (paleo01 > 0.20f || handM < 0.32f) && cCattail < OutCattail.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerCattail;
                                    scXZ = math.lerp(0.78f, 1.18f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.80f, 1.22f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else if (cSedge < OutSedge.Length)
                                {
                                    layer = TerrainV6AquaticConst.LayerRiparianSedge;
                                    scXZ = math.lerp(0.85f, 1.38f, (colorSeed & 0x0Fu) / 15.0f);
                                    scY = math.lerp(0.80f, 1.28f, ((colorSeed >> 4) & 0x0Fu) / 15.0f) * tierHeightMult;
                                }
                                else continue;
                            }

                            var inst = new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + wx, OriginOffset.y + hC - 0.05f, OriginOffset.z + wz),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ, scY),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ, 0, TerrainPropPackV6.KindFlagGrass),
                                VisualPack = (uint)(biomeId & 0x0F) | ((uint)layer << 8) | ((uint)colorSeed << 16) | ((uint)flowSpdByte << 24),
                                AuxMeta = (uint)flowAngU16 | ((uint)depthByte << 16) | ((uint)TerrainPropPackV6.KindFlagGrass << 24),
                            };

                            if (layer == TerrainV6AquaticConst.LayerTallReed) OutTallReed[cReed++] = inst;
                            else if (layer == TerrainV6AquaticConst.LayerCattail) OutCattail[cCattail++] = inst;
                            else OutSedge[cSedge++] = inst;
                        }
                    }
                }
            }

            OutCounts[0] = cSub;
            OutCounts[1] = cFloat;
            OutCounts[2] = cReed;
            OutCounts[3] = cCattail;
            OutCounts[4] = cSedge;

            gridH.Dispose();
            gridRoad.Dispose();
            gridBiome.Dispose();
            gridOcean.Dispose();
            localZones.Dispose();
        }

        private void EvaluateWaterFlowPoint(
            int iSeed,
            float wx,
            float wz,
            float handM,
            in NativeArray<int> sortedZones,
            out float2 flowDir,
            out float flowSpeed01,
            out float stagnation01,
            out float gentleSide01,
            out float paleoChannel01)
        {
            flowDir = new float2(1f, 0f);
            flowSpeed01 = 0.04f;
            stagnation01 = 0.85f;
            gentleSide01 = 0.5f;
            paleoChannel01 = 0f;

            float2 tanAccum = float2.zero;
            float tanWeight = 0f;
            float signedAccum = 0f;
            float halfWAccum = 0f;
            float nearestRiverDist = 1e6f;
            float lakeProx = 0f;

            for (int k = 0; k < sortedZones.Length; k++)
            {
                MacroZoneV6 z = Zones[sortedZones[k]];
                if (z.Kind == MacroZoneKind.RiverChannel)
                {
                    float2 a = new float2(z.Ax, z.Ay);
                    float2 b = new float2(z.Bx, z.By);
                    float2 ab = b - a;
                    float lenSq = math.lengthsq(ab);
                    float2 closest = a;
                    float2 segTan = new float2(1f, 0f);
                    if (lenSq > 1e-5f)
                    {
                        float t = math.saturate(math.dot(new float2(wx, wz) - a, ab) / lenSq);
                        closest = a + ab * t;
                        segTan = ab * math.rsqrt(lenSq);
                    }
                    float d = math.length(new float2(wx, wz) - closest);
                    float baseHalfW = math.max(2.6f, z.Radius);
                    if (d < nearestRiverDist) nearestRiverDist = d;
                    if (d < baseHalfW + 24.0f)
                    {
                        float w = 1.0f / (d * d + 4.0f);
                        float sideSign = (wx - closest.x) * (-segTan.y) + (wz - closest.y) * segTan.x;
                        if (tanWeight > 0f && math.dot(tanAccum, segTan) < 0f)
                        {
                            segTan = -segTan;
                            sideSign = -sideSign;
                        }
                        tanAccum += segTan * w;
                        signedAccum += sideSign * w;
                        halfWAccum += baseHalfW * w;
                        tanWeight += w;
                    }
                }
                else if (z.Kind == MacroZoneKind.LakeBasin)
                {
                    float d = math.length(new float2(wx - z.Ax, wz - z.Ay));
                    float effR = math.max(12.0f, z.OuterRadius);
                    if (d < effR + 20.0f)
                    {
                        float lw = 1.0f - TerrainV6FastNoise.Smoothstep(effR * 0.4f, effR + 18.0f, d);
                        if (lw > lakeProx) lakeProx = lw;
                    }
                }
            }

            if (tanWeight <= 1e-5f)
            {
                stagnation01 = math.max(0.65f, lakeProx * 0.92f);
                return;
            }

            flowDir = math.normalizesafe(tanAccum, new float2(1f, 0f));
            float localHalfW = halfWAccum / tanWeight;
            float signedAcross = signedAccum / tanWeight;
            float acrossNorm = math.abs(signedAcross) / math.max(2.2f, localHalfW);
            float smoothSide = signedAcross * math.rsqrt(signedAcross * signedAcross + 6.25f);
            float asymBias = math.clamp(TerrainV6FastNoise.OpenSimplex2S(iSeed + 419, wx * 0.020f, wz * 0.020f) * 1.45f, -1.0f, 1.0f);
            gentleSide01 = math.saturate(0.5f + 0.5f * smoothSide * asymBias);

            float riverProx = 1.0f - TerrainV6FastNoise.Smoothstep(localHalfW * 0.72f, localHalfW + 14.0f, nearestRiverDist);
            float centerBoost = 1.0f - TerrainV6FastNoise.Smoothstep(0.18f, 1.08f, acrossNorm);
            float outerBendBoost = math.lerp(1.22f, 0.52f, gentleSide01);
            float depthBoost = math.lerp(0.62f, 1.15f, math.saturate(-handM / 1.1f));
            float pocketNoise = TerrainV6FastNoise.OpenSimplex2S(iSeed + 613, wx * 0.032f, wz * 0.032f) * 0.5f + 0.5f;

            float rawSpeed = riverProx * (0.26f + 0.64f * centerBoost) * outerBendBoost * depthBoost * math.lerp(0.84f, 1.16f, pocketNoise);
            rawSpeed *= (1.0f - lakeProx * 0.78f);
            flowSpeed01 = math.clamp(rawSpeed, 0.03f, 1.0f);

            float slowFactor = 1.0f - TerrainV6FastNoise.Smoothstep(0.18f, 0.66f, flowSpeed01);
            float edgePool = TerrainV6FastNoise.Smoothstep(0.52f, 1.02f, acrossNorm) * gentleSide01;
            stagnation01 = math.saturate(math.max(slowFactor * 0.92f, math.max(edgePool * 0.88f, lakeProx * 0.82f)) * math.lerp(0.55f, 1.18f, 1.0f - pocketNoise));

            if (nearestRiverDist > localHalfW + 3.5f && nearestRiverDist < localHalfW + 26.0f && handM > -0.25f && handM < 1.10f)
            {
                float oxNoise = FastNoiseLite.AnisotropicSharpField(iSeed ^ 0x4F58424F, new float2(wx, wz), flowDir, 0.032f, 3.6f, 0.70f);
                paleoChannel01 = FastNoiseLite.Smoothstep(0.52f, 0.78f, oxNoise) * (1.0f - FastNoiseLite.Smoothstep(0.20f, 1.05f, handM));
            }
        }

        private static void SampleGrid(
            in NativeArray<float> gridH,
            in NativeArray<float> gridRoad,
            in NativeArray<byte> gridBiome,
            in NativeArray<byte> gridOcean,
            float lx,
            float lz,
            out float hC,
            out float slopeDeg,
            out float roadMask,
            out byte biomeId,
            out byte isOcean)
        {
            const int GDim = 18;
            float gxF = math.clamp(lx + 1.0f, 1.0f, 16.999f);
            float gzF = math.clamp(lz + 1.0f, 1.0f, 16.999f);
            int x0 = (int)math.floor(gxF);
            int z0 = (int)math.floor(gzF);
            int x1 = math.min(x0 + 1, GDim - 1);
            int z1 = math.min(z0 + 1, GDim - 1);
            float fx = gxF - x0;
            float fz = gzF - z0;

            int i00 = z0 * GDim + x0;
            int i10 = z0 * GDim + x1;
            int i01 = z1 * GDim + x0;
            int i11 = z1 * GDim + x1;

            hC = math.lerp(math.lerp(gridH[i00], gridH[i10], fx), math.lerp(gridH[i01], gridH[i11], fx), fz);
            roadMask = math.lerp(math.lerp(gridRoad[i00], gridRoad[i10], fx), math.lerp(gridRoad[i01], gridRoad[i11], fx), fz);

            int cx = math.clamp((int)math.round(gxF), 1, GDim - 2);
            int cz = math.clamp((int)math.round(gzF), 1, GDim - 2);
            int ci = cz * GDim + cx;
            biomeId = gridBiome[ci];
            isOcean = gridOcean[ci];

            float dhdx = (gridH[ci + 1] - gridH[ci - 1]) * 0.5f;
            float dhdz = (gridH[ci + GDim] - gridH[ci - GDim]) * 0.5f;
            slopeDeg = math.degrees(math.atan(math.sqrt(dhdx * dhdx + dhdz * dhdz)));
        }
    }
}
