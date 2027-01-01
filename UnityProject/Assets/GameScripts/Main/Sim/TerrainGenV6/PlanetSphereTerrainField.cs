using System;
using System.Runtime.CompilerServices;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// 真 3D 球面单点连续地貌与生态通道求值结果（供四叉树顶点与水体网格及主线程探针统一消费）。
    /// </summary>
    public struct PlanetSphereSample
    {
        public float Height;          // 连续高程（米，水线 DefaultWaterLevelY = -0.45m）
        public float WaterDepth;      // max(0, DefaultWaterLevelY - Height)
        public float MeadowW;         // 草原/草甸权重 [0..1]
        public float JungleW;         // 森林/丛林权重 [0..1]
        public float RoadMask;        // 道路权重 [0..1]
        public float Erosion;         // 侵蚀度 [0..1]
        public float DesertW;         // 荒漠/沙地/干旱高原权重 [0..1]
        public float SnowMask;        // 积雪/冰盖权重 [0..1]
        public float OceanMask;       // 海洋权重 [0..1]
        public float FlatPadMask;     // 压平基地/废墟权重 [0..1]
        public float CliffBoost;      // 陡岩/山脊强化权重 [0..1]
        public float WhiteTideMask;   // 白潮权重 [0..1]（FGR-GEN-041：揭示前严格为 0）
        public byte DominantBiome;    // 主导群系 BiomeIdV6 (0..15)
    }

    /// <summary>
    /// 供 Burst Job 只读嵌入的 Blittable 球面地形场数据视图（由 <see cref="PlanetSphereSnapshot.AsFieldData"/> 导出）。
    /// </summary>
    public struct PlanetSphereFieldData
    {
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;
        public TerrainEcologyParamsBlittable Eco;
        public byte WhiteTideRevealed;
        public byte HasWhiteTideReserve;
        public int WhiteTideCenterX;
        public int WhiteTideCenterY;
        public float WhiteTideRadiusSafe;
        public float RadiusM;
        public float CoreX;
        public float CoreZ;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;
    }

    /// <summary>
    /// 真 3D 星球全球连续地形只读快照（构造时一次性深拷贝 MacroPlan 全部 Native 索引，
    /// 彻底脱离外部 MacroPlan 生命周期，支持任意数量四叉树 Burst Job 并发无锁只读采样）。
    /// </summary>
    public sealed class PlanetSphereSnapshot : IDisposable
    {
        public readonly PlanetGenConfigBlittable Planet;
        public readonly uint PlanetSeed;
        public readonly int HasOceanZone;
        public readonly MacroZoneV6 OceanZone;
        public readonly TerrainEcologyParamsBlittable Eco;
        public readonly bool WhiteTideRevealed;
        public readonly bool HasWhiteTideReserve;
        public readonly int WhiteTideCenterX;
        public readonly int WhiteTideCenterY;
        public readonly float WhiteTideRadiusSafe;
        public readonly float RadiusM;
        public readonly float CoreX;
        public readonly float CoreZ;

        public NativeArray<MacroZoneV6> Zones;
        public NativeHashMap<long, int2> BucketRanges;
        public NativeArray<int> BucketZoneIndices;
        public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        private bool _disposed;

        public bool IsCreated => !_disposed && Zones.IsCreated && BucketRanges.IsCreated && BucketZoneIndices.IsCreated && RuntimeOverrides.IsCreated;
        public float3 SphereCenterWS => PlanetSphereMath.GetSphereCenter(CoreX, CoreZ, RadiusM);

        public PlanetSphereSnapshot(TerrainV6MacroPlan plan, float radiusM, bool whiteTideRevealed)
        {
            RadiusM = PlanetSphereMath.ClampRadius(radiusM);
            WhiteTideRevealed = whiteTideRevealed;
            Eco = TerrainEcologySharedParams.Get();

            if (plan != null && plan.IsCreated)
            {
                Planet = plan.Planet;
                PlanetSeed = plan.PlanetSeed;
                CoreX = plan.Planet.CoreX;
                CoreZ = plan.Planet.CoreY;

                TerrainV6ContinuousField.GetOceanZone(plan, out HasOceanZone, out OceanZone);
                HasWhiteTideReserve = plan.TryGetWhiteTideReserve(out WhiteTideCenterX, out WhiteTideCenterY, out int wtR);
                WhiteTideRadiusSafe = math.max(60.0f, (float)wtR);

                int zoneLen = plan.Zones.IsCreated ? plan.Zones.Length : 0;
                Zones = new NativeArray<MacroZoneV6>(zoneLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (zoneLen > 0)
                {
                    NativeArray<MacroZoneV6>.Copy(plan.Zones, Zones, zoneLen);
                }

                int idxLen = plan.BucketZoneIndices.IsCreated ? plan.BucketZoneIndices.Length : 0;
                BucketZoneIndices = new NativeArray<int>(idxLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (idxLen > 0)
                {
                    NativeArray<int>.Copy(plan.BucketZoneIndices, BucketZoneIndices, idxLen);
                }

                int mapCount = plan.BucketRanges.IsCreated ? plan.BucketRanges.Count : 0;
                BucketRanges = new NativeHashMap<long, int2>(math.max(16, mapCount), Allocator.Persistent);
                if (mapCount > 0)
                {
                    using (var kva = plan.BucketRanges.GetKeyValueArrays(Allocator.Temp))
                    {
                        for (int i = 0; i < kva.Length; i++)
                        {
                            BucketRanges.TryAdd(kva.Keys[i], kva.Values[i]);
                        }
                    }
                }

                int ovLen = plan.RuntimeBiomeOverrides.IsCreated ? plan.RuntimeBiomeOverrides.Length : 0;
                RuntimeOverrides = new NativeArray<BiomeOverrideZone>(ovLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (ovLen > 0)
                {
                    NativeArray<BiomeOverrideZone>.Copy(plan.RuntimeBiomeOverrides.AsArray(), RuntimeOverrides, ovLen);
                }
            }
            else
            {
                Planet = default;
                PlanetSeed = 1337u;
                CoreX = 0.0f;
                CoreZ = 0.0f;
                HasOceanZone = 0;
                OceanZone = default;
                HasWhiteTideReserve = false;
                WhiteTideCenterX = 0;
                WhiteTideCenterY = 0;
                WhiteTideRadiusSafe = 220.0f;

                Zones = new NativeArray<MacroZoneV6>(0, Allocator.Persistent);
                BucketRanges = new NativeHashMap<long, int2>(16, Allocator.Persistent);
                BucketZoneIndices = new NativeArray<int>(0, Allocator.Persistent);
                RuntimeOverrides = new NativeArray<BiomeOverrideZone>(0, Allocator.Persistent);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public PlanetSphereFieldData AsFieldData()
        {
            return new PlanetSphereFieldData
            {
                Planet = Planet,
                PlanetSeed = PlanetSeed,
                HasOceanZone = HasOceanZone,
                OceanZone = OceanZone,
                Eco = Eco,
                WhiteTideRevealed = (byte)(WhiteTideRevealed ? 1 : 0),
                HasWhiteTideReserve = (byte)(HasWhiteTideReserve ? 1 : 0),
                WhiteTideCenterX = WhiteTideCenterX,
                WhiteTideCenterY = WhiteTideCenterY,
                WhiteTideRadiusSafe = WhiteTideRadiusSafe,
                RadiusM = RadiusM,
                CoreX = CoreX,
                CoreZ = CoreZ,
                Zones = Zones,
                BucketRanges = BucketRanges,
                BucketZoneIndices = BucketZoneIndices,
                RuntimeOverrides = RuntimeOverrides,
            };
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            if (Zones.IsCreated) Zones.Dispose();
            if (BucketRanges.IsCreated) BucketRanges.Dispose();
            if (BucketZoneIndices.IsCreated) BucketZoneIndices.Dispose();
            if (RuntimeOverrides.IsCreated) RuntimeOverrides.Dispose();
        }
    }

    /// <summary>
    /// 真 3D 星球全球连续地貌真源（Burst 兼容、C1 连续零台阶、FGR-GEN-041 防剧透硬锁）：
    /// - arcDist &lt; coreFullR（min(R*0.72, 1150m)）：100% 调用 TerrainV6ContinuousField.EvaluatePointCore，完整保真核心战区+前哨站+白潮区；
    /// - arcDist &gt;= coreBlendEndR（min(R*0.96, 1520m)）：纯 3D 球面方向程序化全球大陆/山脉/裂谷/群岛/浅海大陆架/深海盆地/极地冰冠；
    /// - 过渡带 [coreFullR, coreBlendEndR] 使用 Quintic 平滑混合，C1 连续零接缝。
    /// </summary>
    public static class PlanetSphereTerrainField
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetCoreBlendRadii(float radiusM, out float coreFullR, out float coreBlendEndR)
        {
            coreFullR = math.min(radiusM * 0.72f, 1150.0f);
            coreBlendEndR = math.min(radiusM * 0.96f, 1520.0f);
            if (coreBlendEndR < coreFullR + 20.0f)
            {
                coreBlendEndR = coreFullR + 20.0f;
            }
        }

        /// <summary>主线程/探针便捷接口：按单位球面方向查询地表真实高程与 3D 世界坐标。</summary>
        public static float SampleSphereElevation(PlanetSphereSnapshot snapshot, float3 sphereDir, out float3 surfacePosWS)
        {
            float3 dir = math.normalizesafe(sphereDir, new float3(0.0f, 1.0f, 0.0f));
            if (snapshot == null || !snapshot.IsCreated)
            {
                surfacePosWS = PlanetSphereMath.GetSphereCenter(0f, 0f, PlanetSphereMath.DefaultRadiusM) + dir * PlanetSphereMath.DefaultRadiusM;
                return 0.0f;
            }

            PlanetSphereFieldData field = snapshot.AsFieldData();
            var scratch = new NativeList<int>(32, Allocator.Temp);
            PlanetSphereSample s = EvaluateSpherePoint(in field, dir, ref scratch);
            scratch.Dispose();

            surfacePosWS = PlanetSphereMath.GetSphereCenter(field.CoreX, field.CoreZ, field.RadiusM) + dir * (field.RadiusM + s.Height);
            return s.Height;
        }

        /// <summary>主线程/探针便捷接口：按平面世界坐标 (wx, wz) 查询球面真实高程、3D 世界坐标与单位法向。</summary>
        public static float SampleSphereElevation(
            PlanetSphereSnapshot snapshot,
            float wx,
            float wz,
            out float3 surfacePosWS,
            out float3 sphereDir)
        {
            float coreX = snapshot != null ? snapshot.CoreX : 0.0f;
            float coreZ = snapshot != null ? snapshot.CoreZ : 0.0f;
            float r = snapshot != null ? snapshot.RadiusM : PlanetSphereMath.DefaultRadiusM;
            sphereDir = PlanetSphereMath.FlatToSphereDir(wx - coreX, wz - coreZ, r);
            return SampleSphereElevation(snapshot, sphereDir, out surfacePosWS);
        }

        /// <summary>主线程/探针便捷接口：按单位球面方向获取完整生态样本。</summary>
        public static PlanetSphereSample SampleSpherePoint(PlanetSphereSnapshot snapshot, float3 sphereDir)
        {
            float3 dir = math.normalizesafe(sphereDir, new float3(0.0f, 1.0f, 0.0f));
            if (snapshot == null || !snapshot.IsCreated)
            {
                return default;
            }
            PlanetSphereFieldData field = snapshot.AsFieldData();
            var scratch = new NativeList<int>(32, Allocator.Temp);
            PlanetSphereSample s = EvaluateSpherePoint(in field, dir, ref scratch);
            scratch.Dispose();
            return s;
        }

        /// <summary>Burst 单点求值（自动按需收集主大陆空间桶 Zone）。</summary>
        public static PlanetSphereSample EvaluateSpherePoint(
            in PlanetSphereFieldData field,
            float3 sphereDir,
            ref NativeList<int> scratchZones)
        {
            float3 dir = math.normalizesafe(sphereDir, new float3(0.0f, 1.0f, 0.0f));
            PlanetSphereMath.SphereDirToFlat(dir, field.CoreX, field.CoreZ, field.RadiusM, out float wx, out float wz, out float polarAngleRad);
            float arcDist = polarAngleRad * field.RadiusM;
            GetCoreBlendRadii(field.RadiusM, out float coreFullR, out float coreBlendEndR);

            if (arcDist >= coreBlendEndR)
            {
                return EvaluateGlobalSphereProcedural(in field, dir);
            }

            int minX = (int)math.floor(wx - 2.0f);
            int minZ = (int)math.floor(wz - 2.0f);
            int maxX = (int)math.ceil(wx + 2.0f);
            int maxZ = (int)math.ceil(wz + 2.0f);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in field.Zones, in field.BucketRanges, in field.BucketZoneIndices,
                minX, minZ, maxX, maxZ,
                ref scratchZones);

            NativeArray<int> sorted = scratchZones.AsArray();
            PlanetSphereSample core = EvaluateCoreContinentalPoint(in field, dir, wx, wz, in sorted);
            if (arcDist <= coreFullR)
            {
                return core;
            }

            PlanetSphereSample global = EvaluateGlobalSphereProcedural(in field, dir);
            float blendT = TerrainV6FastNoise.QuinticSmoothstep(coreFullR, coreBlendEndR, arcDist);
            return BlendSamples(in core, in global, blendT);
        }

        /// <summary>Burst 高速求值（供四叉树 Patch 作业使用：整个 Patch 仅收集一次已排序 Zone 集合）。</summary>
        public static PlanetSphereSample EvaluateSpherePointWithSortedZones(
            in PlanetSphereFieldData field,
            float3 sphereDir,
            in NativeArray<int> sortedPatchZones)
        {
            float3 dir = math.normalizesafe(sphereDir, new float3(0.0f, 1.0f, 0.0f));
            PlanetSphereMath.SphereDirToFlat(dir, field.CoreX, field.CoreZ, field.RadiusM, out float wx, out float wz, out float polarAngleRad);
            float arcDist = polarAngleRad * field.RadiusM;
            GetCoreBlendRadii(field.RadiusM, out float coreFullR, out float coreBlendEndR);

            if (arcDist >= coreBlendEndR)
            {
                return EvaluateGlobalSphereProcedural(in field, dir);
            }

            PlanetSphereSample core = EvaluateCoreContinentalPoint(in field, dir, wx, wz, in sortedPatchZones);
            if (arcDist <= coreFullR)
            {
                return core;
            }

            PlanetSphereSample global = EvaluateGlobalSphereProcedural(in field, dir);
            float blendT = TerrainV6FastNoise.QuinticSmoothstep(coreFullR, coreBlendEndR, arcDist);
            return BlendSamples(in core, in global, blendT);
        }

        /// <summary>主大陆真源求值（严格复用 TerrainV6ContinuousField.EvaluatePointCore 与 FGR-GEN-041 防剧透硬锁）。</summary>
        private static PlanetSphereSample EvaluateCoreContinentalPoint(
            in PlanetSphereFieldData field,
            float3 sphereDir,
            float wx,
            float wz,
            in NativeArray<int> sortedZones)
        {
            float h = TerrainV6ContinuousField.EvaluatePointCore(
                in field.Planet,
                field.PlanetSeed,
                field.HasOceanZone,
                in field.OceanZone,
                in field.Zones,
                in sortedZones,
                in field.RuntimeOverrides,
                in field.Eco,
                wx,
                wz,
                out float erosion,
                out float roadMask,
                out _,
                out float flatPadMask,
                out byte biome,
                out _,
                out byte isOcean,
                out float jungleW,
                out float meadowW,
                out float mountainBelt01);

            float waterDepth = math.max(0.0f, TerrainV6Const.DefaultWaterLevelY - h);
            float depthOcean = SmoothStep01(-0.12f, 0.38f, TerrainV6Const.DefaultWaterLevelY - h);
            float oceanMask = isOcean != 0 ? 1.0f : depthOcean;

            // FGR-GEN-041 防剧透硬锁：揭示前绝不输出白潮掩码，且将白潮生态映射为普通荒原
            float wtMask = 0.0f;
            if (biome == BiomeIdV6.WhiteTideBeachhead)
            {
                if (field.WhiteTideRevealed != 0)
                {
                    wtMask = 1.0f;
                }
                else
                {
                    biome = field.Planet.FringeBiomeId;
                }
            }
            if (field.WhiteTideRevealed != 0 && field.HasWhiteTideReserve != 0)
            {
                float dx = wx - field.WhiteTideCenterX;
                float dz = wz - field.WhiteTideCenterY;
                float dist = math.sqrt(dx * dx + dz * dz);
                float detailN = EvalSphereNoise3(sphereDir * 16.0f, field.PlanetSeed ^ 0x51A7u);
                float noiseR = field.WhiteTideRadiusSafe * (0.86f + 0.28f * detailN);
                float resMask = 1.0f - SmoothStep01(noiseR * 0.80f, noiseR * 1.04f, dist);
                wtMask = math.max(wtMask, resMask);
            }

            // 推导荒漠/干旱高原、雪线与陡岩强化通道
            float desertW = 0.0f;
            if (biome == BiomeIdV6.WastelandFringe || biome == BiomeIdV6.RedRockDesert)
            {
                desertW = math.saturate(0.85f * (1.0f - math.max(jungleW, meadowW) * 0.8f));
            }
            else if (biome == BiomeIdV6.FoundryOutpost || biome == BiomeIdV6.SedimentLake)
            {
                desertW = math.saturate(0.45f * (1.0f - math.max(jungleW, meadowW) * 0.85f));
            }

            float snowLineY = math.clamp(field.Eco.AlpineSnowLineY > 1.0f ? field.Eco.AlpineSnowLineY : 38.0f, 14.0f, 75.0f);
            float snowMask = SmoothStep01(math.min(snowLineY - 12.0f, 18.0f), math.min(snowLineY + 2.0f, 34.0f), h);
            if (biome == BiomeIdV6.PolarIcefield)
            {
                snowMask = math.max(snowMask, 0.90f);
            }
            snowMask *= (1.0f - oceanMask);

            float cliffBoost = math.saturate(mountainBelt01 * 0.72f + erosion * 0.42f + SmoothStep01(10.0f, 22.0f, h) * 0.45f);

            return new PlanetSphereSample
            {
                Height = h,
                WaterDepth = waterDepth,
                MeadowW = math.saturate(meadowW),
                JungleW = math.saturate(jungleW),
                RoadMask = math.saturate(roadMask),
                Erosion = math.saturate(erosion),
                DesertW = desertW,
                SnowMask = math.saturate(snowMask),
                OceanMask = math.saturate(oceanMask),
                FlatPadMask = math.saturate(flatPadMask),
                CliffBoost = cliffBoost,
                WhiteTideMask = field.WhiteTideRevealed != 0 ? math.saturate(wtMask) : 0.0f,
                DominantBiome = biome,
            };
        }

        /// <summary>
        /// 全球 3D 球面程序化连续地貌（零极点奇点、360° 完美闭环）：
        /// 生成跨洋大陆板块、20~78m 雄伟山脉与大裂谷、火山群岛、-0.5~-12m 浅海大陆架、-18~-48m 深海盆地与南北极冰冠。
        /// 极地纬度取 |sphereDir.z|（主大陆位于球顶 +Y 赤道温带 z=0，南北两极 z=±1 自然呈现冰盖）。
        /// </summary>
        public static PlanetSphereSample EvaluateGlobalSphereProcedural(in PlanetSphereFieldData field, float3 dir)
        {
            uint seed = field.PlanetSeed;
            bool hasOcean = field.Planet.HasOcean != 0;

            // 轻微 3D 域扭曲塑造自然洋盆弧线、半岛海湾与板块碰撞山脉
            float3 warp = new float3(
                EvalSphereFbm3(dir * 2.15f + new float3(3.1f, -2.4f, 1.7f), seed ^ 0x1A2Bu) - 0.5f,
                EvalSphereFbm3(dir * 2.15f + new float3(-4.7f, 5.2f, -3.1f), seed ^ 0x3C4Du) - 0.5f,
                EvalSphereFbm3(dir * 2.15f + new float3(1.9f, -6.3f, 4.8f), seed ^ 0x5E6Fu) - 0.5f
            ) * 0.28f;
            float3 p = math.normalize(dir + warp);

            // 1. 大陆板块宏观信号 + 岛弧群岛高频信号
            float contRaw = EvalSphereFbm4(p * 2.25f, seed);
            float cont01 = math.saturate((contRaw - 0.24f) * 1.92f);
            float islandRaw = EvalSphereFbm3(dir * 7.4f + new float3(-2.3f, 4.1f, 6.2f), seed ^ 0x91E3u);
            float island01 = math.saturate((islandRaw - 0.26f) * 2.08f);
            float detailN = math.saturate((EvalSphereFbm3(dir * 13.5f + new float3(5.4f, -3.8f, 2.7f), seed ^ 0x51A7u) - 0.26f) * 2.08f);

            // 海洋覆盖阈值（默认 ~56% 海洋 + 44% 大陆与群岛）
            float seaThresh = hasOcean ? 0.51f : 0.14f;
            // 在浅海边缘叠加细碎火山群岛与珊瑚礁
            float archipelagoBoost = SmoothStep01(seaThresh - 0.14f, seaThresh + 0.02f, cont01) * SmoothStep01(0.62f, 0.90f, island01) * 0.18f;
            float plateSig = cont01 + archipelagoBoost;

            // 2. 山脉脊线与大裂谷雕刻（20~78m 真 3D 雄伟山峰轮廓）
            float ridgeMacro = EvalSphereRidge3(p * 3.8f + new float3(1.2f, 4.5f, -2.8f), seed ^ 0x7711u);
            float ridgeFine = EvalSphereRidge3(dir * 10.5f + new float3(-6.1f, 2.9f, 3.4f), seed ^ 0x2299u);
            float mountainBelt = SmoothStep01(0.32f, 0.78f, EvalSphereFbm3(p * 2.9f + new float3(-3.3f, -1.9f, 5.5f), seed ^ 0x44AAu));
            float mountainMask = ridgeMacro * (0.45f + 0.55f * mountainBelt) + ridgeFine * 0.22f;

            // 构造裂谷带（狭长低谷切穿高原）
            float riftRaw = math.abs(EvalSphereNoise3(p * 4.6f + new float3(4.2f, -5.1f, -1.6f), seed ^ 0x88CCu) * 2.0f - 1.0f);
            float riftCut = 1.0f - SmoothStep01(0.02f, 0.14f, riftRaw);

            // 3. 连续高程计算：深海盆地(-18..-48m) <-> 浅海大陆架(-0.5..-12m) <-> 平原丘陵(+1..+16m) <-> 高山雪峰(+20..+78m)
            float heightY;
            float oceanMask;
            float waterLevel = TerrainV6Const.DefaultWaterLevelY;

            if (plateSig < seaThresh)
            {
                float seaDist = (seaThresh - plateSig) / math.max(0.08f, seaThresh); // 0=海岸线, 1=深海中心
                float shelfT = SmoothStep01(0.0f, 0.24f, seaDist);
                float basinT = SmoothStep01(0.20f, 0.85f, seaDist);
                // 浅海大陆架 -0.55 .. -12m，深海盆地 -18 .. -48m（含洋中脊轻微起伏）
                float shelfDepth = math.lerp(-0.55f, -12.0f, shelfT);
                float deepDepth = math.lerp(-18.0f, -48.0f, basinT) + (ridgeMacro - 0.5f) * 6.5f * basinT;
                heightY = math.lerp(shelfDepth, deepDepth, SmoothStep01(0.18f, 0.34f, seaDist));
                oceanMask = SmoothStep01(0.0f, 0.035f, seaDist);
            }
            else
            {
                float landT = math.saturate((plateSig - seaThresh) / math.max(0.08f, 1.0f - seaThresh));
                // 平缓海岸平原 0.4..14m + 雄伟造山带 20..78m
                float plainH = math.lerp(0.35f, 14.5f, math.pow(landT, 0.78f)) + (detailN - 0.5f) * 2.8f;
                float peakLift = math.pow(math.saturate(mountainMask), 1.45f) * math.lerp(10.0f, 64.0f, SmoothStep01(0.06f, 0.65f, landT));
                float canyonCarve = riftCut * SmoothStep01(0.18f, 0.55f, landT) * 14.0f;
                heightY = math.max(waterLevel + 0.12f, plainH + peakLift - canyonCarve);
                oceanMask = 0.0f;
            }

            // 海岸线极窄平滑过渡带，避免陡峭台阶
            float coastTransition = SmoothStep01(seaThresh - 0.016f, seaThresh + 0.016f, plateSig);
            oceanMask = 1.0f - coastTransition;

            // 4. 全球纬度气候带与极地冰冠（z=±1 为南北极，主大陆 z=0 为温带）
            float absLat = math.abs(dir.z);
            float polarLine = 0.83f + (detailN - 0.5f) * 0.07f;
            float polarMask = SmoothStep01(polarLine, polarLine + 0.09f, absLat);
            if (polarMask > 0.001f)
            {
                // 极地冰冠：将海洋冻结成平坦冰架，陆地覆盖 6..26m 厚冰川
                float iceCapH = math.lerp(3.5f, 24.0f, detailN * 0.6f + mountainMask * 0.4f);
                heightY = math.lerp(heightY, math.max(heightY, iceCapH), polarMask * 0.88f);
                oceanMask *= (1.0f - polarMask * 0.92f);
            }

            float moistureRaw = EvalSphereFbm3(dir * 3.1f + new float3(-4.2f, 2.8f, 6.1f), seed ^ 0x61C8u);
            float moisture = math.saturate((moistureRaw - 0.26f) * 2.08f);

            float landMask = 1.0f - oceanMask;
            float tropical = 1.0f - SmoothStep01(0.18f, 0.46f, absLat);
            float aridLat = math.saturate(1.0f - math.abs(absLat - 0.40f) * 2.7f);

            float jungleW = math.saturate((tropical * 0.65f + moisture * 0.55f - 0.30f) * 1.6f) * landMask * (1.0f - polarMask);
            float desertW = math.saturate((aridLat * 0.78f + (1.0f - moisture) * 0.58f - 0.42f) * 1.85f) * landMask * (1.0f - jungleW * 0.85f) * (1.0f - polarMask);
            float meadowW = math.saturate((1.0f - desertW) * (1.0f - jungleW * 0.65f) * (0.45f + 0.55f * moisture)) * landMask * (1.0f - polarMask);

            // 高海拔雪线（36~54m 自然积雪）+ 极地冰盖
            float alpineSnow = SmoothStep01(34.0f, 54.0f, heightY + (detailN - 0.5f) * 6.0f) * landMask;
            float snowMask = math.max(alpineSnow, polarMask);

            // 雪峰与荒岩抑制植被
            float vegSuppress = math.max(snowMask * 0.95f, SmoothStep01(24.0f, 44.0f, heightY) * 0.75f);
            jungleW *= (1.0f - vegSuppress);
            meadowW *= (1.0f - vegSuppress);

            float erosion = math.saturate(riftCut * 0.85f + ridgeFine * 0.55f * SmoothStep01(10.0f, 40.0f, heightY));
            float cliffBoost = math.saturate(mountainMask * 0.85f + riftCut * 0.65f + SmoothStep01(18.0f, 48.0f, heightY) * 0.55f) * landMask;

            byte domBiome;
            if (oceanMask > 0.55f) domBiome = BiomeIdV6.OceanShelf;
            else if (polarMask > 0.55f) domBiome = BiomeIdV6.PolarIcefield;
            else if (desertW > 0.52f) domBiome = (detailN > 0.55f) ? BiomeIdV6.RedRockDesert : BiomeIdV6.WastelandFringe;
            else if (jungleW > 0.48f) domBiome = BiomeIdV6.OvergrownJungle;
            else domBiome = BiomeIdV6.TemperateValley;

            return new PlanetSphereSample
            {
                Height = heightY,
                WaterDepth = math.max(0.0f, waterLevel - heightY),
                MeadowW = meadowW,
                JungleW = jungleW,
                RoadMask = 0.0f,
                Erosion = erosion,
                DesertW = desertW,
                SnowMask = snowMask,
                OceanMask = oceanMask,
                FlatPadMask = 0.0f,
                CliffBoost = cliffBoost,
                WhiteTideMask = 0.0f, // 远半球永无白潮剧透
                DominantBiome = domBiome,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PlanetSphereSample BlendSamples(in PlanetSphereSample a, in PlanetSphereSample b, float t)
        {
            float h = math.lerp(a.Height, b.Height, t);
            return new PlanetSphereSample
            {
                Height = h,
                WaterDepth = math.max(0.0f, TerrainV6Const.DefaultWaterLevelY - h),
                MeadowW = math.lerp(a.MeadowW, b.MeadowW, t),
                JungleW = math.lerp(a.JungleW, b.JungleW, t),
                RoadMask = math.lerp(a.RoadMask, b.RoadMask, t),
                Erosion = math.lerp(a.Erosion, b.Erosion, t),
                DesertW = math.lerp(a.DesertW, b.DesertW, t),
                SnowMask = math.lerp(a.SnowMask, b.SnowMask, t),
                OceanMask = math.lerp(a.OceanMask, b.OceanMask, t),
                FlatPadMask = math.lerp(a.FlatPadMask, b.FlatPadMask, t),
                CliffBoost = math.lerp(a.CliffBoost, b.CliffBoost, t),
                WhiteTideMask = math.lerp(a.WhiteTideMask, b.WhiteTideMask, t),
                DominantBiome = t < 0.5f ? a.DominantBiome : b.DominantBiome,
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = math.saturate((x - edge0) / math.max(1e-4f, edge1 - edge0));
            return t * t * (3.0f - 2.0f * t);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalSphereFbm3(float3 p, uint seed)
        {
            float v = EvalSphereNoise3(p, seed) * 0.56f;
            v += EvalSphereNoise3(p * 2.09f + new float3(4.3f, -2.9f, 6.1f), seed + 31u) * 0.29f;
            v += EvalSphereNoise3(p * 4.33f + new float3(-7.1f, 5.4f, -3.2f), seed + 67u) * 0.15f;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalSphereFbm4(float3 p, uint seed)
        {
            float v = EvalSphereNoise3(p, seed) * 0.52f;
            v += EvalSphereNoise3(p * 2.07f + new float3(4.3f, -2.9f, 6.1f), seed + 31u) * 0.27f;
            v += EvalSphereNoise3(p * 4.31f + new float3(-7.1f, 5.4f, -3.2f), seed + 67u) * 0.14f;
            v += EvalSphereNoise3(p * 8.77f + new float3(2.8f, 8.2f, -5.7f), seed + 131u) * 0.07f;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalSphereRidge3(float3 p, uint seed)
        {
            float r0 = 1.0f - math.abs(EvalSphereNoise3(p, seed) * 2.0f - 1.0f);
            float r1 = 1.0f - math.abs(EvalSphereNoise3(p * 2.21f + new float3(5.2f, -3.7f, 2.1f), seed + 53u) * 2.0f - 1.0f);
            return math.saturate(r0 * r0 * 0.65f + r1 * r1 * 0.35f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalSphereNoise3(float3 p, uint seed)
        {
            int ix = (int)math.floor(p.x);
            int iy = (int)math.floor(p.y);
            int iz = (int)math.floor(p.z);
            float fx = p.x - ix;
            float fy = p.y - iy;
            float fz = p.z - iz;
            float ux = fx * fx * (3.0f - 2.0f * fx);
            float uy = fy * fy * (3.0f - 2.0f * fy);
            float uz = fz * fz * (3.0f - 2.0f * fz);

            float c000 = Hash3(ix, iy, iz, seed);
            float c100 = Hash3(ix + 1, iy, iz, seed);
            float c010 = Hash3(ix, iy + 1, iz, seed);
            float c110 = Hash3(ix + 1, iy + 1, iz, seed);
            float c001 = Hash3(ix, iy, iz + 1, seed);
            float c101 = Hash3(ix + 1, iy, iz + 1, seed);
            float c011 = Hash3(ix, iy + 1, iz + 1, seed);
            float c111 = Hash3(ix + 1, iy + 1, iz + 1, seed);

            float x00 = math.lerp(c000, c100, ux);
            float x10 = math.lerp(c010, c110, ux);
            float x01 = math.lerp(c001, c101, ux);
            float x11 = math.lerp(c011, c111, ux);
            return math.lerp(math.lerp(x00, x10, uy), math.lerp(x01, x11, uy), uz);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Hash3(int x, int y, int z, uint seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 1597334677u + seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) * (1.0f / 16777215.0f);
            }
        }
    }
}
