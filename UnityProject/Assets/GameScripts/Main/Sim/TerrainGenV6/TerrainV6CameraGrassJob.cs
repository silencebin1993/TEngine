// TerrainV6CameraGrassJob — Burst-compiled 16x16m world-aligned frustum grass tile generator.
// Implements 3-ring LOD density (3.5x-4.0x foreground density in Ring 0, zero off-frustum waste),
// 4 ecological grass species (Meadow + WildWheatTall + RiparianSedge + WildflowerHerb),
// Beer-Lambert CrownCover 85%-95% understory suppression, Nurse-Rock leeward boost,
// bare stress patches, two-track abandoned road median preservation, and active-bed zero-grass rule.

using System;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public static class TerrainV6CameraGrassConst
    {
        public const float TileSizeM = 16.0f;
        public const int CapMeadowPerTile = 1024;
        public const int CapWildWheatPerTile = 192;
        public const int CapRiparianSedgePerTile = 192;
        public const int CapWildflowerPerTile = 128;
        public const int CountSlots = 4;
    }

    /// <summary>
    /// AOT 侧可复用单瓦片草海原生暂存区（由 HotFix 流式器持有一个实例并随 Dispose 释放，彻底遵守 HotFix 零原生容器铁律）。
    /// </summary>
    public sealed class TerrainV6CameraGrassScratch : IDisposable
    {
        internal NativeArray<TerrainPropInstance> Meadow;
        internal NativeArray<TerrainPropInstance> WildWheat;
        internal NativeArray<TerrainPropInstance> RiparianSedge;
        internal NativeArray<TerrainPropInstance> Wildflower;
        internal NativeArray<int> Counts;

        public TerrainV6CameraGrassScratch()
        {
            Meadow = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapMeadowPerTile, Allocator.Persistent);
            WildWheat = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapWildWheatPerTile, Allocator.Persistent);
            RiparianSedge = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapRiparianSedgePerTile, Allocator.Persistent);
            Wildflower = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapWildflowerPerTile, Allocator.Persistent);
            Counts = new NativeArray<int>(TerrainV6CameraGrassConst.CountSlots, Allocator.Persistent);
        }

        public void Dispose()
        {
            if (Meadow.IsCreated) Meadow.Dispose();
            if (WildWheat.IsCreated) WildWheat.Dispose();
            if (RiparianSedge.IsCreated) RiparianSedge.Dispose();
            if (Wildflower.IsCreated) Wildflower.Dispose();
            if (Counts.IsCreated) Counts.Dispose();
        }
    }

    /// <summary>
    /// 供 HotFix GameLogic 零原生容器依赖调用的 AOT Burst 调度门面（严守 HybridCLR 边界）。
    /// </summary>
    public static class TerrainV6CameraGrassRunner
    {
        public static void RunTileManaged(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            byte ringTier,
            TerrainV6CameraGrassScratch scratch,
            TerrainPropInstance[] outMeadow,
            TerrainPropInstance[] outWildWheat,
            TerrainPropInstance[] outRiparianSedge,
            TerrainPropInstance[] outWildflower,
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
                ringTier,
                scratch.Meadow,
                scratch.WildWheat,
                scratch.RiparianSedge,
                scratch.Wildflower,
                scratch.Counts);

            int c0 = math.min(scratch.Counts[0], outMeadow.Length);
            int c1 = math.min(scratch.Counts[1], outWildWheat.Length);
            int c2 = math.min(scratch.Counts[2], outRiparianSedge.Length);
            int c3 = math.min(scratch.Counts[3], outWildflower.Length);
            outCounts[0] = c0;
            outCounts[1] = c1;
            outCounts[2] = c2;
            outCounts[3] = c3;

            if (c0 > 0) NativeArray<TerrainPropInstance>.Copy(scratch.Meadow, 0, outMeadow, 0, c0);
            if (c1 > 0) NativeArray<TerrainPropInstance>.Copy(scratch.WildWheat, 0, outWildWheat, 0, c1);
            if (c2 > 0) NativeArray<TerrainPropInstance>.Copy(scratch.RiparianSedge, 0, outRiparianSedge, 0, c2);
            if (c3 > 0) NativeArray<TerrainPropInstance>.Copy(scratch.Wildflower, 0, outWildflower, 0, c3);
        }

        public static void RunTile(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            byte ringTier,
            NativeArray<TerrainPropInstance> outMeadow,
            NativeArray<TerrainPropInstance> outWildWheat,
            NativeArray<TerrainPropInstance> outRiparianSedge,
            NativeArray<TerrainPropInstance> outWildflower,
            NativeArray<int> outCounts)
        {
            if (plan == null || !plan.IsCreated)
            {
                for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                return;
            }
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var job = new JobBuildCameraGrassTileV6
            {
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Eco = eco,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TileX = tileX,
                TileZ = tileZ,
                RingTier = ringTier,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                OutMeadow = outMeadow,
                OutWildWheat = outWildWheat,
                OutRiparianSedge = outRiparianSedge,
                OutWildflower = outWildflower,
                OutCounts = outCounts,
            };
            job.Run();
        }

        public static JobHandle ScheduleTile(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            byte ringTier,
            NativeArray<TerrainPropInstance> outMeadow,
            NativeArray<TerrainPropInstance> outWildWheat,
            NativeArray<TerrainPropInstance> outRiparianSedge,
            NativeArray<TerrainPropInstance> outWildflower,
            NativeArray<int> outCounts)
        {
            if (plan == null || !plan.IsCreated)
            {
                for (int i = 0; i < outCounts.Length; i++) outCounts[i] = 0;
                return default;
            }
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var job = new JobBuildCameraGrassTileV6
            {
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Eco = eco,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TileX = tileX,
                TileZ = tileZ,
                RingTier = ringTier,
                Zones = plan.Zones,
                BucketRanges = plan.BucketRanges,
                BucketZoneIndices = plan.BucketZoneIndices,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                OutMeadow = outMeadow,
                OutWildWheat = outWildWheat,
                OutRiparianSedge = outRiparianSedge,
                OutWildflower = outWildflower,
                OutCounts = outCounts,
            };
            return job.Schedule();
        }
    }

    /// <summary>
    /// AOT 侧异步单瓦片草海 Burst 任务槽（封装 JobHandle 与原生缓冲，严守 HotFix 零原生容器边界）。
    /// </summary>
    public sealed class TerrainV6CameraGrassAsyncSlot : IDisposable
    {
        public readonly TerrainV6CameraGrassScratch Scratch = new TerrainV6CameraGrassScratch();
        public JobHandle Handle;
        public bool InFlight;
        public bool IsReady => InFlight && Handle.IsCompleted;
        public long Key;
        public int TileX;
        public int TileZ;
        public byte RingTier;

        public void BeginSchedule(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            UnityEngine.Vector3 originOffset,
            int tileX,
            int tileZ,
            byte ringTier,
            long key)
        {
            if (InFlight)
            {
                Handle.Complete();
                InFlight = false;
            }
            Key = key;
            TileX = tileX;
            TileZ = tileZ;
            RingTier = ringTier;
            if (plan == null || !plan.IsCreated)
            {
                for (int i = 0; i < Scratch.Counts.Length; i++) Scratch.Counts[i] = 0;
                return;
            }
            Handle = TerrainV6CameraGrassRunner.ScheduleTile(
                plan, in eco, originOffset, tileX, tileZ, ringTier,
                Scratch.Meadow, Scratch.WildWheat, Scratch.RiparianSedge, Scratch.Wildflower, Scratch.Counts);
            InFlight = true;
        }

        public bool TryCompleteManaged(
            TerrainPropInstance[] outMeadow,
            TerrainPropInstance[] outWildWheat,
            TerrainPropInstance[] outRiparianSedge,
            TerrainPropInstance[] outWildflower,
            int[] outCounts,
            bool forceComplete = false)
        {
            if (!InFlight) return false;
            if (!forceComplete && !Handle.IsCompleted) return false;
            Handle.Complete();
            InFlight = false;

            int c0 = math.min(Scratch.Counts[0], outMeadow.Length);
            int c1 = math.min(Scratch.Counts[1], outWildWheat.Length);
            int c2 = math.min(Scratch.Counts[2], outRiparianSedge.Length);
            int c3 = math.min(Scratch.Counts[3], outWildflower.Length);
            outCounts[0] = c0;
            outCounts[1] = c1;
            outCounts[2] = c2;
            outCounts[3] = c3;
            if (c0 > 0) NativeArray<TerrainPropInstance>.Copy(Scratch.Meadow, 0, outMeadow, 0, c0);
            if (c1 > 0) NativeArray<TerrainPropInstance>.Copy(Scratch.WildWheat, 0, outWildWheat, 0, c1);
            if (c2 > 0) NativeArray<TerrainPropInstance>.Copy(Scratch.RiparianSedge, 0, outRiparianSedge, 0, c2);
            if (c3 > 0) NativeArray<TerrainPropInstance>.Copy(Scratch.Wildflower, 0, outWildflower, 0, c3);
            return true;
        }

        public void CompleteAndCancel()
        {
            if (InFlight)
            {
                Handle.Complete();
                InFlight = false;
            }
        }

        public void Dispose()
        {
            CompleteAndCancel();
            Scratch.Dispose();
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildCameraGrassTileV6 : IJob
    {
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;
        public TerrainEcologyParamsBlittable Eco;
        public float3 OriginOffset;

        public int TileX;
        public int TileZ;
        /// <summary>0 = Ring0 (0..42m 高密前景), 1 = Ring1 (42..74m 中景), 2 = Ring2 (74..118m 远景过渡)。</summary>
        public byte RingTier;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        public NativeArray<TerrainPropInstance> OutMeadow;
        public NativeArray<TerrainPropInstance> OutWildWheat;
        public NativeArray<TerrainPropInstance> OutRiparianSedge;
        public NativeArray<TerrainPropInstance> OutWildflower;
        public NativeArray<int> OutCounts; // [0]=Meadow, [1]=WildWheat, [2]=RiparianSedge, [3]=Wildflower

        public void Execute()
        {
            int cMeadow = 0;
            int cWheat = 0;
            int cSedge = 0;
            int cFlower = 0;
            OutCounts[0] = 0;
            OutCounts[1] = 0;
            OutCounts[2] = 0;
            OutCounts[3] = 0;

            const float TileSize = TerrainV6CameraGrassConst.TileSizeM;
            float minWx = TileX * TileSize;
            float minWz = TileZ * TileSize;
            float maxWx = minWx + TileSize;
            float maxWz = minWz + TileSize;
            int iSeed = unchecked((int)PlanetSeed);
            float2 windDir = Eco.GetPrevailingWindDir();

            // 1. 收集本瓦片及外扩 6m 邻域的排序 Zone（确保跨瓦片边界 100% 确定性）
            var localZones = new NativeList<int>(28, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                (int)math.floor(minWx - 6f),
                (int)math.floor(minWz - 6f),
                (int)math.ceil(maxWx + 6f),
                (int)math.ceil(maxWz + 6f),
                ref localZones);
            NativeArray<int> sortedArr = localZones.AsArray();

            // 2. 预采样 18x18（1m 步距 + 1m Halo）连续地形网格，避免逐草点重复求值 EvaluatePointCore
            const int GDim = 18; // [0..17] -> wx = minWx - 1 + gx
            int totalPts = GDim * GDim;
            var gridH = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridErosion = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridRoad = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridPad = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridBiome = new NativeArray<byte>(totalPts, Allocator.Temp);
            var gridOcean = new NativeArray<byte>(totalPts, Allocator.Temp);
            var gridMeadow = new NativeArray<float>(totalPts, Allocator.Temp);
            var gridJungle = new NativeArray<float>(totalPts, Allocator.Temp);

            bool anyEligibleCell = false;
            for (int gz = 0; gz < GDim; gz++)
            {
                float wz = minWz - 1.0f + gz;
                int row = gz * GDim;
                for (int gx = 0; gx < GDim; gx++)
                {
                    float wx = minWx - 1.0f + gx;
                    int idx = row + gx;
                    float hC = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides, in Eco,
                        wx, wz,
                        out float er, out float rMask, out _, out float padMask,
                        out byte biome, out _, out byte isOc, out float jW, out float mW, out _);

                    gridH[idx] = hC;
                    gridErosion[idx] = er;
                    gridRoad[idx] = rMask;
                    gridPad[idx] = padMask;
                    gridBiome[idx] = biome;
                    gridOcean[idx] = isOc;
                    gridMeadow[idx] = mW;
                    gridJungle[idx] = jW;

                    if (isOc == 0 && hC > TerrainV6Const.DefaultWaterLevelY + 0.05f &&
                        (biome == BiomeIdV6.TemperateValley || biome == BiomeIdV6.ReturnValley ||
                         (biome == BiomeIdV6.OvergrownJungle && mW > 0.20f)))
                    {
                        anyEligibleCell = true;
                    }
                }
            }

            if (!anyEligibleCell)
            {
                gridH.Dispose(); gridErosion.Dispose(); gridRoad.Dispose(); gridPad.Dispose();
                gridBiome.Dispose(); gridOcean.Dispose(); gridMeadow.Dispose(); gridJungle.Dispose();
                localZones.Dispose();
                return;
            }

            // 3. 确定性收集覆盖本瓦片的 40m 生态树群（供 CrownCover 85%-95% 强抑草 + 林缘野花跃迁）与 25m 锚岩（供护石微生境）
            var tileTrees = new NativeList<EcoTreeInstance>(24, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides, in Eco,
                minWx, minWz, maxWx, maxWz, 12.0f, ref tileTrees);
            NativeArray<EcoTreeInstance> treeArr = tileTrees.AsArray();

            var tileRocks = new NativeList<EcoAnchorRock>(12, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicMotherRocksForRegion(
                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides,
                minWx, minWz, maxWx, maxWz, 5.0f, ref tileRocks);
            NativeArray<EcoAnchorRock> rockArr = tileRocks.AsArray();

            var tileStories = new NativeList<EcoStoryPropPlacement>(8, Allocator.Temp);
            if (Eco.RoadsideStoryDensity > 0.01f)
            {
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in BucketRanges, in BucketZoneIndices, in RuntimeOverrides, in Eco,
                    minWx - 2.0f, minWz - 2.0f, maxWx + 2.0f, maxWz + 2.0f, ref tileStories);
            }

            // 4. 3 环网格步距与密度参数（严格绑定世界坐标格点，镜头移动 0 闪烁/游泳）
            float densityScale = math.clamp(Eco.GrassRing0DensityMult / 3.60f, 0.28f, 1.45f);
            float baseStep;
            float ringScaleXZ;
            float ringScaleY;
            int subClumpMax;
            if (RingTier == 0)
            {
                // Ring 0 (0..42m): 超高密毛皮绒毯草海（约 0.82m 步距 -> 20x20 格点 + 丰茂区双簇交错）
                baseStep = math.clamp(0.82f / math.sqrt(math.max(0.45f, densityScale)), 0.72f, 1.28f);
                ringScaleXZ = 1.00f;
                ringScaleY = 1.00f;
                subClumpMax = densityScale >= 0.82f ? 2 : 1;
            }
            else if (RingTier == 1)
            {
                // Ring 1 (42..74m): 中景平滑高密过渡
                baseStep = 1.3333334f;
                ringScaleXZ = 1.18f;
                ringScaleY = 1.06f;
                subClumpMax = 1;
            }
            else
            {
                // Ring 2 (74..192m): 远景主草海无缝融地表（搭配 252t 宽叶清爽草簇 + Shader 自适应加粗，9x9 满铺零秃斑）
                baseStep = 1.7777778f;
                ringScaleXZ = 1.42f;
                ringScaleY = 1.12f;
                subClumpMax = 1;
            }

            int gridCount = math.max(1, (int)math.round(TileSize / baseStep));
            int totalSamples = gridCount * gridCount;
            const float waterY = TerrainV6Const.DefaultWaterLevelY;

            // R2 黄金比例准随机低差异序列（φ₂ = 1.324717957244746, α₁ = 1/φ₂, α₂ = 1/φ₂²）
            // 保持每瓦片完全相同样本预算与确定性世界锚定，零网格条纹、零镜头移动游泳、更自然均匀铺满！
            const double R2Alpha1 = 0.75487766624669276; // 1.0 / 1.324717957244746
            const double R2Alpha2 = 0.56984029099805327; // 1.0 / (1.324717957244746^2)
            uint tileSeedHash = FastNoiseLite.HashUint(
                unchecked((uint)TileX),
                unchecked((uint)TileZ),
                (uint)(0x47525330 + RingTier),
                PlanetSeed);
            double r2OffX = (tileSeedHash & 0xFFFFu) * (1.0 / 65536.0);
            double r2OffZ = ((tileSeedHash >> 16) & 0xFFFFu) * (1.0 / 65536.0);

            for (int sampleIdx = 0; sampleIdx < totalSamples; sampleIdx++)
            {
                double uRaw = r2OffX + (sampleIdx + 1) * R2Alpha1;
                double vRaw = r2OffZ + (sampleIdx + 1) * R2Alpha2;
                float u01 = (float)(uRaw - math.floor(uRaw));
                float v01 = (float)(vRaw - math.floor(vRaw));
                float lx = math.clamp(u01 * TileSize, 0.02f, TileSize - 0.02f);
                float lz = math.clamp(v01 * TileSize, 0.02f, TileSize - 0.02f);
                float wx = minWx + lx;
                float wz = minWz + lz;

                uint h = FastNoiseLite.HashUint(
                    unchecked((uint)TileX * 73856093u ^ (uint)sampleIdx),
                    unchecked((uint)TileZ * 19349663u ^ unchecked((uint)(sampleIdx * 2654435761u))),
                    (uint)(0x47525330 + RingTier),
                    PlanetSeed);

                    // 开局 R7.0m 基地核中心留净空，外围柔和切入
                    float dxCore = wx - Planet.CoreX;
                    float dzCore = wz - Planet.CoreY;
                    float distCoreSq = dxCore * dxCore + dzCore * dzCore;
                    if (Planet.StartGuaranteeEnabled != 0 && distCoreSq < 6.5f * 6.5f) continue;

                    // 从预采样 18x18 网格双线性插值高度、法线、曲率、生态与掩码
                    SampleGridBilinear(
                        in gridH, in gridErosion, in gridRoad, in gridPad, in gridBiome, in gridOcean, in gridMeadow,
                        lx, lz,
                        out float hC, out float3 normalWS, out float slopeDeg, out float slopeGrade,
                        out float planCurv, out float profCurv, out float erosion01,
                        out float roadMask, out float padMask, out byte biomeId, out byte isOc, out float meadowW,
                        out bool nearNonFloraBiome);

                    // 强同步 meadowW 门控：杜绝在无草坡荒漠浅白沙砾上强行长出 100% 绿草！
                    // ECO-R17 根治开局核心周围直径 ~50m 的“圆规草洞”：核心区 padMask 由半径 12~34m 的硬圆 corePadMask 贡献，
                    // 此处仅在核心区附近用域扭曲毛边放行外圈草海（保留内核 R6.5~11m 供基地落位，外围镇子平台不受影响）。
                    bool inCoreRing = Planet.StartGuaranteeEnabled != 0 && distCoreSq < 36.0f * 36.0f;
                    float effPadGate = inCoreRing ? 0.0f : padMask;
                    if (isOc != 0 || effPadGate > 0.22f || meadowW < 0.16f) continue;
                    // 未净化/战区/酸湖/热寂/白潮/荒原/外海严禁边界双线性 meadowW 泄漏绿草（0 影响 Biome 0/9 草原与 Biome 8 丛林）
                    if (biomeId != BiomeIdV6.ReturnValley &&
                        biomeId != BiomeIdV6.TemperateValley &&
                        biomeId != BiomeIdV6.OvergrownJungle)
                    {
                        continue;
                    }
                    if (nearNonFloraBiome)
                    {
                        continue;
                    }
                    bool isPrairie = biomeId == BiomeIdV6.TemperateValley || biomeId == BiomeIdV6.ReturnValley || meadowW > 0.22f;
                    if (!isPrairie) continue;

                    float handM = hC - waterY;
                    // ECO-R04 & ECO-R16 硬物理红线：活水冲刷河床强制 0% 草；雪线以上与陡岩 100% 绝生
                    if (handM < Eco.ActiveBedNoGrassHandM) continue;
                    float snowWGrass = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(wx, wz), hC, normalWS.y, in Eco);
                    if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(hC, slopeDeg, snowWGrass, in Eco)) continue;

                    // 护石微生境检查（ECO-R02：仅石体内部 r < R_rock 清草防穿模，岩脚背阴 0.3~1.2m 增肥长高草，绝不剃秃环）
                    TerrainEcologyField.EvaluateNurseRockField(new float2(wx, wz), in rockArr, windDir, out bool insideRock, out float nurseRockBoost);
                    if (insideRock) continue;

                    // ECO-R19 路缘故事摆件底座清草与周边压矮过渡，确保木栅栏/矮石墙/路标/桥墩清晰可见不穿模
                    float storyGrassHeightMult = 1.0f;
                    bool insideStory = false;
                    for (int sti = 0; sti < tileStories.Length; sti++)
                    {
                        float2 spXZ = tileStories[sti].PositionWS.xz;
                        float sdx = wx - spXZ.x;
                        float sdz = wz - spXZ.y;
                        float sdSq = sdx * sdx + sdz * sdz;
                        if (sdSq < 0.60f * 0.60f) { insideStory = true; break; }
                        if (sdSq < 1.85f * 1.85f)
                        {
                            float sd = math.sqrt(sdSq);
                            storyGrassHeightMult = math.min(storyGrassHeightMult, math.lerp(0.28f, 0.85f, (sd - 0.60f) / 1.25f));
                        }
                    }
                    if (insideStory) continue;

                    // 道路精确双车辙 + 河流沙洲上下文
                    TerrainV6EcologySampler.EvaluateRoadRiverContext(
                        PlanetSeed, in Zones, in sortedArr, wx, wz, handM,
                        out float roadDistM, out float roadHalfW, out bool isRuralTrack,
                        out float2 riverFlowDir, out float riverProx01, out float riverDryCore01, out float paleoChannel01);

                    // 主干公路完全禁草；乡野废弃双辙小径保留中央草脊，仅在显露的 ±0.75m 轮辙内按 RoadRutGrassSuppress 抑草！
                    float roadGrassMult = 1.0f;
                    if (roadDistM < roadHalfW + 1.8f)
                    {
                        if (!isRuralTrack && roadMask > 0.26f) continue;
                        if (isRuralTrack)
                        {
                            float macroMoistTmp = FastNoiseLite.Fbm01(iSeed ^ 0x4D4F4943, wx, wz, 0.0085f, 2);
                            float twiTmp = TerrainEcologyField.EvaluateTwi01(handM, slopeGrade, planCurv, paleoChannel01, macroMoistTmp);
                            TerrainEcologyField.EvaluateTwoTrackRoad(
                                iSeed, new float2(wx, wz), roadDistM, slopeDeg, twiTmp, 0f, in Eco,
                                out float rutVis, out float rutMask, out float medianMask, out _);
                            // 适度放宽 3D 草簇对 ±0.75m 双轮辙的清退半宽（halfW + 0.16m，避免宽草叶遮盖暖赭轮辙），同时保持中央草脊茂盛
                            float grassRutHalfW = Eco.RoadRutHalfWidthM + 0.16f;
                            float trackDist = math.abs(roadDistM - Eco.RoadHalfGaugeM);
                            float grassRutMask = (1.0f - FastNoiseLite.Smoothstep(grassRutHalfW - 0.06f, grassRutHalfW + 0.10f, trackDist)) * math.max(rutVis, 0.35f * Eco.RoadBasePersist);
                            float effRutMask = math.max(rutMask, grassRutMask);
                            roadGrassMult = math.lerp(1.0f, 1.0f - Eco.RoadRutGrassSuppress, effRutMask);
                            if (medianMask > 0.32f) roadGrassMult = math.max(roadGrassMult, math.lerp(0.60f, 0.92f, medianMask));
                        }
                    }

                    // 5+2 物理环境场
                    TerrainEcologyField.ComputeSlopeAndAspect(normalWS, out _, out _, out _);
                    float macroMoist = FastNoiseLite.Fbm01(iSeed ^ 0x4D4F4943, wx, wz, 0.0085f, 2);
                    float twi01 = TerrainEcologyField.EvaluateTwi01(handM, slopeGrade, planCurv, paleoChannel01, macroMoist);
                    float soilDepthM = TerrainEcologyField.EvaluateSoilDepthM(slopeGrade, profCurv, twi01, in Eco);

                    // ECO-R01 极薄土基岩露头禁草门禁
                    if (soilDepthM < Eco.SoilBareCutoffM * 0.92f) continue;

                    // ECO-R02 沿坡降拉伸的尖角无草裸斑胁迫带
                    float2 downslopeDir = math.normalizesafe(new float2(normalWS.x, normalWS.z), windDir);
                    float bareMask = TerrainEcologyField.EvaluateBarePatchMask(
                        iSeed, new float2(wx, wz), downslopeDir, soilDepthM, slopeDeg, profCurv, erosion01, in Eco, out _);
                    if (bareMask > 0.68f) continue;
                    float bareSurvive = 1.0f - FastNoiseLite.Smoothstep(0.28f, 0.68f, bareMask);

                    // ECO-R04 辫状尖头砾石洲：迎水粗砾尖头 0% 草，中段高台锯齿孤岛允许先锋野草
                    float barSurvive = 1.0f;
                    if (riverProx01 > 0.25f && handM < 0.72f)
                    {
                        TerrainEcologyField.EvaluateBraidedBarAndSorting(
                            iSeed, new float2(wx, wz), riverFlowDir, riverDryCore01, handM, in Eco,
                            out float sharpBarWedge, out _, out _, out _, out float apexNoGrass);
                        if (apexNoGrass > 0.62f) continue;
                        // 沙洲中台锯齿状不规则草岛（保留 45%~75% 裸鹅卵石穿插）
                        float barIslandMask = FastNoiseLite.Smoothstep(0.40f, 0.74f, sharpBarWedge)
                                              * FastNoiseLite.Smoothstep(Eco.ActiveBedNoGrassHandM + 0.04f, 0.48f, handM);
                        barSurvive = math.lerp(1.0f, barIslandMask * (1.0f - apexNoGrass), FastNoiseLite.Smoothstep(0.70f, 0.28f, handM));
                        if (barSurvive < 0.08f) continue;
                    }

                    // 晴天微凹湿泥洼地（与 PlanetGroundV6.shader 逐比特同源：避开道路，仅 1.5~3.5m 稀少洼心禁草不穿模）
                    float puddleCore01 = 0f;
                    float puddleRim01 = 0f;
                    if (roadMask < 0.03f)
                    {
                        TerrainEcologyField.EvaluateMeadowPuddleMask01(
                            new float2(wx, wz), normalWS.y, handM, planCurv,
                            out puddleCore01, out puddleRim01);
                        if (puddleCore01 > 0.48f) continue;
                    }

                    // ECO-R07 Beer-Lambert 树冠闭郁度强抑草（密林压掉 85%~95% 草，白桦压掉 55%~70%，林缘跃迁增肥）
                    TerrainEcologyField.EvaluateCrownCoverAndUnderstory(
                        new float2(wx, wz), in treeArr, in Eco,
                        out float crownCover01, out float canopyGrassMult, out float canopyHeightMult,
                        out float ecotoneMask01, out float nurseLogBoost01);

                    // 连续营养肥力场 Fertility + 18m 高草核化母簇场（像树团 Copse 一样非均匀聚类生长！）
                    float fertility01 = TerrainEcologyField.EvaluateSoilFertility01(
                        soilDepthM, twi01, planCurv, slopeDeg, ecotoneMask01, nurseRockBoost);
                    float tallCluster01 = TerrainEcologyField.EvaluateTallGrassCluster(
                        iSeed, new float2(wx, wz), windDir, fertility01);

                    // 合成该点的总草本活力概率（开阔草原拉开 0.24..1.0 高矮疏密反差；树冠下解除双重压暗确保林下密度比稳落 [0.22..0.48]！）
                    float distCore = math.sqrt(distCoreSq);
                    float coreEdgeWarp = FastNoiseLite.OpenSimplex2(iSeed ^ 0x43475750, wx * 0.16f, wz * 0.16f) * 3.8f
                                       + FastNoiseLite.OpenSimplex2(iSeed ^ 0x43475732, wx * 0.34f - 6.1f, wz * 0.34f + 4.7f) * 1.8f;
                    float coreFade = Planet.StartGuaranteeEnabled != 0
                        ? FastNoiseLite.Smoothstep(6.2f, 15.5f, distCore + coreEdgeWarp)
                        : 1.0f;
                    float slopeFade = 1.0f - FastNoiseLite.Smoothstep(22.0f, 34.0f, slopeDeg);
                    float macroWave = FastNoiseLite.OpenSimplex201(iSeed ^ 0x47524153, wx * 0.028f, wz * 0.028f);
                    float mesoPatch = FastNoiseLite.OpenSimplex201(iSeed ^ 0x47524D32, wx * 0.095f, wz * 0.095f);
                    float rawVigor = macroWave * 0.46f + mesoPatch * 0.30f + fertility01 * 0.24f;
                    // 消除开阔草原随机剃秃：铺满连绵毛皮绒毯（仅留树冠/河床/车辙/裸斑/岩石等真实生态留空）
                    float organicWave = math.lerp(0.84f, 1.00f, FastNoiseLite.Smoothstep(0.20f, 0.75f, rawVigor));
                    float shadeMask = FastNoiseLite.Smoothstep(0.18f, 0.55f, crownCover01);
                    // 冠下精确维持 25%~42% 自然疏草红线（开阔区 0.84..1.00 + 双簇，冠下单簇不重复压制 effWave，使 ratio ≈ 0.27~0.34）
                    float effWave = math.lerp(organicWave, math.clamp(organicWave, 0.85f, 1.00f), shadeMask);

                    // 洼心边缘平滑减草、洼缘略增湿生密度
                    float puddleEdgeFade = 1.0f - FastNoiseLite.Smoothstep(0.20f, 0.48f, puddleCore01);
                    float meadowGate = FastNoiseLite.Smoothstep(0.16f, 0.56f, meadowW);
                    float totalSurvive = effWave * coreFade * slopeFade * bareSurvive * barSurvive * roadGrassMult * meadowGate * puddleEdgeFade;
                    // 树冠下自然稀疏抑草后置乘算（避免双重压暗导致比例跌破 0.22，稳守 0.28..0.44 斑驳稀疏矮草！）
                    totalSurvive *= canopyGrassMult;
                    if (crownCover01 < 0.35f)
                    {
                        totalSurvive = math.saturate(totalSurvive + nurseRockBoost * 0.30f + tallCluster01 * 0.26f + puddleRim01 * 0.22f);
                    }
                    else
                    {
                        totalSurvive = math.saturate(totalSurvive + nurseLogBoost01 * 0.08f);
                    }

                    float roll01 = ((h >> 16) & 0xFFu) * (1.0f / 255.0f);
                    if (roll01 > totalSurvive) continue;

                    // ECO-R09（增强版）评估 3 类“不合群草”权重
                    TerrainEcologyField.EvaluateOutlierGrassWeights(
                        iSeed, new float2(wx, wz), handM, twi01, paleoChannel01,
                        ecotoneMask01, nurseRockBoost, crownCover01, fertility01, tallCluster01, puddleRim01, in Eco,
                        out float wheatW, out float sedgeW, out float flowerW);

                    // 选定当前格点主导草种（高草在核化肥沃中心飙升至 0.72~0.90，核外迅速跌至 0%！）
                    EcoGrassSpecies species = EcoGrassSpecies.MeadowMatrix;
                    float spRoll = ((h >> 24) & 0xFFu) * (1.0f / 255.0f);
                    if (RingTier <= 1)
                    {
                        float pSedge = math.min(0.78f, sedgeW * 0.85f);
                        float pWheat = tallCluster01 > 0.06f
                            ? math.clamp(wheatW * 0.92f, 0.0f, 0.88f)
                            : math.min(0.18f, wheatW * 0.38f);
                        float pFlower = (RingTier == 0) ? math.min(0.30f, flowerW * 0.28f) : 0f;

                        if (spRoll < pSedge) species = EcoGrassSpecies.RiparianSedge;
                        else if (spRoll < pSedge + pWheat) species = EcoGrassSpecies.WildWheatTall;
                        else if (spRoll < pSedge + pWheat + pFlower) species = EcoGrassSpecies.WildflowerHerb;
                    }

                    // 护石微生境株高增幅（1.3x~1.8x）+ 冠下株高衰减
                    float nurseHMult = math.lerp(1.0f, Eco.NurseRockHeightBoost, nurseRockBoost);
                    float invNy = 1.0f / math.max(normalWS.y, 0.35f);

                    // 树冠覆盖 > 0.30 严禁双簇加倍；肥沃高草核中心允许高草同样生成双簇，形成厚实群落感
                    bool isFertileTallCore = species == EcoGrassSpecies.WildWheatTall && tallCluster01 > 0.56f && fertility01 > 0.42f;
                    int emitCount = (RingTier == 0 && subClumpMax >= 2 && crownCover01 < 0.30f &&
                                     ((species == EcoGrassSpecies.MeadowMatrix && totalSurvive > 0.60f) || isFertileTallCore))
                        ? 2 : 1;

                    for (int si = 0; si < emitCount; si++)
                    {
                        uint sh = si == 0 ? h : FastNoiseLite.HashUint(h, (uint)(si + 1), 0x53554247u, PlanetSeed);
                        float ox = si == 0 ? 0f : ((((sh & 0x3Fu) / 63f) - 0.5f) * 0.62f);
                        float oz = si == 0 ? 0f : (((((sh >> 6) & 0x3Fu) / 63f) - 0.5f) * 0.62f);
                        if (si > 0 && tileStories.Length > 0)
                        {
                            bool subInStory = false;
                            for (int sti = 0; sti < tileStories.Length; sti++)
                            {
                                float2 spXZ = tileStories[sti].PositionWS.xz;
                                float sdx2 = (wx + ox) - spXZ.x;
                                float sdz2 = (wz + oz) - spXZ.y;
                                if (sdx2 * sdx2 + sdz2 * sdz2 < 0.60f * 0.60f) { subInStory = true; break; }
                            }
                            if (subInStory) continue;
                        }
                        float subY = hC - (normalWS.x * ox + normalWS.z * oz) * invNy;

                        float yawDeg = ((sh >> 12) & 0xFFu) * (360.0f / 256.0f);
                        float rXZ = ((sh >> 20) & 0x0Fu) * (1.0f / 15.0f);
                        float rY = ((sh >> 24) & 0x0Fu) * (1.0f / 15.0f);
                        byte wear = (byte)((sh >> 8) & 0xFFu);

                        float wear01 = wear * (1.0f / 255.0f);
                        float scXZ;
                        float scY;
                        switch (species)
                        {
                            case EcoGrassSpecies.WildWheatTall:
                            {
                                // 对齐 PlanetGrassV6 多色自然高草；核中心更挺拔高耸、外缘自然过渡
                                float morphXZ = wear01 < 0.42f ? 1.07f : (wear01 < 0.68f ? 1.02f : (wear01 < 0.88f ? 0.94f : 0.90f));
                                float morphY = wear01 < 0.42f ? 0.94f : (wear01 < 0.68f ? 1.02f : (wear01 < 0.88f ? 1.12f : 1.18f));
                                float clusterBoostY = math.lerp(0.88f, 1.36f, math.max(tallCluster01, nurseRockBoost * 0.7f));
                                scXZ = math.lerp(0.84f, 1.24f, rXZ) * morphXZ * ringScaleXZ;
                                scY = math.lerp(0.92f, 1.36f, rY) * morphY * clusterBoostY * ringScaleY * nurseHMult * canopyHeightMult;
                                break;
                            }
                            case EcoGrassSpecies.RiparianSedge:
                                scXZ = math.lerp(0.84f, 1.30f, rXZ) * ringScaleXZ;
                                scY = math.lerp(0.90f, 1.40f, rY) * ringScaleY * canopyHeightMult;
                                break;
                            case EcoGrassSpecies.WildflowerHerb:
                                scXZ = math.lerp(0.84f, 1.22f, rXZ) * ringScaleXZ;
                                scY = math.lerp(0.88f, 1.28f, rY) * ringScaleY * math.lerp(1.0f, 1.28f, math.max(nurseRockBoost, fertility01 * 0.55f));
                                break;
                            default: // MeadowMatrix：取消开阔区 0.32x 压矮惩罚，呈现舒展飘逸长草海起伏
                                scXZ = math.lerp(0.88f, 1.20f, rXZ) * ringScaleXZ;
                                scY = math.lerp(0.85f, 1.26f, rY) * math.lerp(0.86f, 1.14f, totalSurvive) * ringScaleY * nurseHMult * canopyHeightMult;
                                break;
                        }
                        scY *= storyGrassHeightMult;

                        var inst = new TerrainPropInstance
                        {
                            PositionWS = new float3(OriginOffset.x + wx + ox, OriginOffset.y + subY - 0.035f, OriginOffset.z + wz + oz),
                            RotQuatPacked = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(math.radians(yawDeg))),
                            ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(scXZ, scY),
                            ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(scXZ, 0, TerrainPropPackV6.KindFlagGrass),
                            VisualPack = TerrainPropPackV6.PackVisual(biomeId, (byte)species, wear, 255),
                            AuxMeta = TerrainPropPackV6.PackAux((ushort)species, RingTier, TerrainPropPackV6.KindFlagGrass),
                        };

                        switch (species)
                        {
                            case EcoGrassSpecies.WildWheatTall:
                                if (cWheat < OutWildWheat.Length) OutWildWheat[cWheat++] = inst;
                                break;
                            case EcoGrassSpecies.RiparianSedge:
                                if (cSedge < OutRiparianSedge.Length) OutRiparianSedge[cSedge++] = inst;
                                break;
                            case EcoGrassSpecies.WildflowerHerb:
                                if (cFlower < OutWildflower.Length) OutWildflower[cFlower++] = inst;
                                break;
                            default:
                                if (cMeadow < OutMeadow.Length) OutMeadow[cMeadow++] = inst;
                                break;
                        }
                    }
            }

            OutCounts[0] = cMeadow;
            OutCounts[1] = cWheat;
            OutCounts[2] = cSedge;
            OutCounts[3] = cFlower;

            tileStories.Dispose();
            tileRocks.Dispose();
            tileTrees.Dispose();
            gridH.Dispose();
            gridErosion.Dispose();
            gridRoad.Dispose();
            gridPad.Dispose();
            gridBiome.Dispose();
            gridOcean.Dispose();
            gridMeadow.Dispose();
            gridJungle.Dispose();
            localZones.Dispose();
        }

        private static void SampleGridBilinear(
            in NativeArray<float> gridH,
            in NativeArray<float> gridErosion,
            in NativeArray<float> gridRoad,
            in NativeArray<float> gridPad,
            in NativeArray<byte> gridBiome,
            in NativeArray<byte> gridOcean,
            in NativeArray<float> gridMeadow,
            float lx,
            float lz,
            out float hC,
            out float3 normalWS,
            out float slopeDeg,
            out float slopeGrade,
            out float planCurv,
            out float profCurv,
            out float erosion01,
            out float roadMask,
            out float padMask,
            out byte biomeId,
            out byte isOcean,
            out float meadowW,
            out bool nearNonFloraBiome)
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

            byte b00 = gridBiome[i00];
            byte b10 = gridBiome[i10];
            byte b01 = gridBiome[i01];
            byte b11 = gridBiome[i11];
            nearNonFloraBiome =
                (b00 != BiomeIdV6.ReturnValley && b00 != BiomeIdV6.TemperateValley && b00 != BiomeIdV6.OvergrownJungle) ||
                (b10 != BiomeIdV6.ReturnValley && b10 != BiomeIdV6.TemperateValley && b10 != BiomeIdV6.OvergrownJungle) ||
                (b01 != BiomeIdV6.ReturnValley && b01 != BiomeIdV6.TemperateValley && b01 != BiomeIdV6.OvergrownJungle) ||
                (b11 != BiomeIdV6.ReturnValley && b11 != BiomeIdV6.TemperateValley && b11 != BiomeIdV6.OvergrownJungle);

            float h0 = math.lerp(gridH[i00], gridH[i10], fx);
            float h1 = math.lerp(gridH[i01], gridH[i11], fx);
            hC = math.lerp(h0, h1, fz);

            erosion01 = math.lerp(math.lerp(gridErosion[i00], gridErosion[i10], fx), math.lerp(gridErosion[i01], gridErosion[i11], fx), fz);
            roadMask = math.lerp(math.lerp(gridRoad[i00], gridRoad[i10], fx), math.lerp(gridRoad[i01], gridRoad[i11], fx), fz);
            padMask = math.lerp(math.lerp(gridPad[i00], gridPad[i10], fx), math.lerp(gridPad[i01], gridPad[i11], fx), fz);
            meadowW = math.lerp(math.lerp(gridMeadow[i00], gridMeadow[i10], fx), math.lerp(gridMeadow[i01], gridMeadow[i11], fx), fz);

            int cx = math.clamp((int)math.round(gxF), 1, GDim - 2);
            int cz = math.clamp((int)math.round(gzF), 1, GDim - 2);
            int ci = cz * GDim + cx;
            biomeId = gridBiome[ci];
            isOcean = gridOcean[ci];

            float hL = gridH[ci - 1];
            float hR = gridH[ci + 1];
            float hD = gridH[ci - GDim];
            float hU = gridH[ci + GDim];
            float dhdx = (hR - hL) * 0.5f;
            float dhdz = (hU - hD) * 0.5f;
            normalWS = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
            slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);
            slopeDeg = math.degrees(math.atan(slopeGrade));

            float lap = -(hL + hR + hD + hU - 4.0f * gridH[ci]);
            float curv = math.clamp(lap * 1.85f, -1.0f, 1.0f);
            planCurv = curv;
            profCurv = curv;
        }
    }
}
