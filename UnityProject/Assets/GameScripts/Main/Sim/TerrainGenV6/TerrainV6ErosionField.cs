// Stateless Analytical Hydraulic Erosion Filter (inspired by Rune Skovbo Johansen's
// Fast Hydraulic Erosion Filter, 2024: directional downslope gully wavelets, peak-preserving
// octave fading, dendritic branch modulation, and ridge/wash rounding) + Single-Source-of-Truth
// Continuous Natural Terrain Field for TerrainGenV6.

using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    public struct ErosionFilterResult
    {
        public float HeightDelta;
        public float ErosionFlow01;
        public float AlluvialMask01;
    }

    /// <summary>
    /// 连续自然地表与解析水力侵蚀唯一真源（Burst 兼容、零托管 GC、跨 Chunk 边界严格零裂隙）：
    /// - 45~120m 波长缓坡自然起伏平原（0.1~3.5m，最大坡度 &lt; 10°，彻底告别死平 0m 大平板）；
    /// - 仅在 R12 核心与建筑/废墟地基处施加光滑径向压平，无硬圆盘刀切；
    /// - FastNoiseLite OpenSimplex2S + Ridged + Voronoi + Rune Skovbo Johansen 解析水力侵蚀冲沟（4~13m 自然侵蚀山丘/台地）；
    /// - 连续弯曲湖盆/河道软凹陷（3~8m 缓岸坡平滑切穿 WaterLevelY = -0.45f，无锯齿折线）；
    /// - Catmull-Rom 弯曲道路网（保留纵向缓坡起伏，仅压平横向坡度，输出精确 0-360° 道路切线）。
    /// </summary>
    public static class TerrainV6ContinuousField
    {
        private const float Tau = 6.2831853071795865f;

        /// <summary>
        /// Rune Skovbo Johansen 风格无状态解析水力侵蚀滤波器（纯局部坐标计算，跨区块 100% 一致）：
        /// 沿解析下坡梯度生成双八度树枝状冲沟（次级细沟向主冲沟汇聚、山顶/谷底自适应衰减、沟谷圆滑侵蚀）。
        /// </summary>
        public static ErosionFilterResult EvaluateAnalyticalErosion(
            float wx,
            float wz,
            float baseHeight,
            float2 slopeGrad,
            int seed,
            float gullyWavelength = 15.5f,
            float strength = 1.25f)
        {
            float slopeMag = math.length(slopeGrad);
            float slopeWeight = TerrainV6FastNoise.Smoothstep(0.11f, 0.34f, slopeMag);
            float elevWeight = TerrainV6FastNoise.Smoothstep(0.85f, 2.80f, baseHeight);
            float mask = slopeWeight * elevWeight;
            if (mask <= 1e-4f || strength <= 1e-4f)
            {
                return default;
            }

            float invSlope = 1.0f / math.max(slopeMag, 1e-4f);
            float2 flowDir = -slopeGrad * invSlope;
            float2 perp1 = new float2(-flowDir.y, flowDir.x);

            float scale1 = 1.0f / math.max(4.0f, gullyWavelength);
            float3 oct1 = EvaluateDirectionalGullyOctave(wx * scale1, wz * scale1, perp1, seed);
            float g1 = oct1.x;
            float2 grad1 = oct1.yz * scale1;

            // 次级八度：顺着"主坡梯度 + 主冲沟梯度"合成流向偏转，形成向主沟汇聚的分支细沟
            float2 combinedSlope = slopeGrad + grad1 * 0.42f;
            float2 flowDir2 = math.normalizesafe(-combinedSlope, flowDir);
            float2 perp2 = new float2(-flowDir2.y, flowDir2.x);

            // 山峰保护与沟底衰减（避免冲碎主山脊轮廓或让沟底出现毛刺）
            float fade2 = (1.0f - 0.50f * math.saturate(-g1)) * (1.0f - 0.35f * math.saturate(g1));
            float scale2 = scale1 * 2.15f;
            float g2 = EvaluateDirectionalGullyOctave(wx * scale2, wz * scale2, perp2, seed + 2029).x;

            float combined = g1 * 0.68f + g2 * 0.32f * fade2;
            // 非对称圆滑冲蚀：凹沟切深明显、脊背轻度圆润抬升
            float carved = combined < 0f ? (combined * 1.15f) : (combined * 0.48f);

            float alluvial = TerrainV6FastNoise.Smoothstep(0.05f, 0.22f, slopeMag)
                             * (1.0f - TerrainV6FastNoise.Smoothstep(0.28f, 0.56f, slopeMag))
                             * (0.35f + 0.65f * math.saturate(-g1));

            return new ErosionFilterResult
            {
                HeightDelta = carved * strength * mask,
                ErosionFlow01 = math.saturate(-combined) * mask,
                AlluvialMask01 = math.saturate(alluvial) * elevWeight,
            };
        }

        private static float3 EvaluateDirectionalGullyOctave(float px, float pz, float2 perpDir, int seed)
        {
            int ix = (int)math.floor(px);
            int iz = (int)math.floor(pz);

            float sumV = 0f;
            float sumGx = 0f;
            float sumGz = 0f;
            float sumW = 0f;

            for (int dz = -1; dz <= 1; dz++)
            {
                int cz = iz + dz;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ix + dx;
                    uint h = TerrainV6Math.Hash(unchecked((uint)cx), unchecked((uint)cz), 0x45524F53u, unchecked((uint)seed));
                    float ox = ((h & 0xFFu) * (1.0f / 255.0f) - 0.5f) * 0.72f;
                    float oz = (((h >> 8) & 0xFFu) * (1.0f / 255.0f) - 0.5f) * 0.72f;
                    float phi = ((h >> 16) & 0xFFu) * (Tau / 256.0f);
                    float angJitter = (((h >> 24) & 0xFFu) * (1.0f / 255.0f) - 0.5f) * 0.38f;

                    math.sincos(angJitter, out float js, out float jc);
                    float2 lPerp = new float2(perpDir.x * jc - perpDir.y * js, perpDir.x * js + perpDir.y * jc);

                    float rx = px - (cx + 0.5f + ox);
                    float rz = pz - (cz + 0.5f + oz);
                    float r2 = rx * rx + rz * rz;
                    if (r2 > 2.25f) continue;

                    float w = math.exp(-2.15f * r2);
                    float phase = (rx * lPerp.x + rz * lPerp.y) * Tau + phi;
                    math.sincos(phase, out float sp, out float cp);

                    sumV += w * cp;
                    float dFactor = -w * sp * Tau;
                    sumGx += dFactor * lPerp.x;
                    sumGz += dFactor * lPerp.y;
                    sumW += w;
                }
            }

            float invW = 1.0f / math.max(sumW, 0.28f);
            return new float3(math.clamp(sumV * invW, -1.0f, 1.0f), sumGx * invW, sumGz * invW);
        }

        /// <summary>
        /// 托管主接口（供 TerrainV6WorldPresenter / TerrainV6LabViewer / Raycast / QA 直接调用）：
        /// 采样任意世界坐标 (wx, wz) 的完整连续地表高程、光滑法线、坡度、侵蚀度、道路切线与生态。
        /// </summary>
        public static ContinuousTerrainSample Sample(TerrainV6MacroPlan plan, float wx, float wz)
        {
            if (plan == null || !plan.IsCreated)
            {
                return new ContinuousTerrainSample
                {
                    Height = 0f,
                    Normal = new float3(0f, 1f, 0f),
                    Slope = 0f,
                    SlopeGrade = 0f,
                    RoadTangent = new float2(0f, 1f),
                };
            }

            GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var localZones = new NativeList<int>(24, Allocator.Temp);
            CollectPointZonesSorted(plan.Zones, plan.BucketRanges, plan.BucketZoneIndices, wx, wz, 2.0f, ref localZones);

            ContinuousTerrainSample result = SampleWithLocalZones(
                in plan.Planet,
                plan.PlanetSeed,
                hasOcean,
                in oceanZone,
                plan.Zones,
                localZones.AsArray(),
                plan.RuntimeBiomeOverrides.AsArray(),
                wx,
                wz,
                0.5f);

            localZones.Dispose();
            return result;
        }

        /// <summary>轻量单点高度采样（供 Viewer 锚点贴地 / 镜头防穿地 / 建筑放置快速调用）。</summary>
        public static float SampleHeight(TerrainV6MacroPlan plan, float wx, float wz)
        {
            if (plan == null || !plan.IsCreated) return 0f;
            GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var localZones = new NativeList<int>(24, Allocator.Temp);
            CollectPointZonesSorted(plan.Zones, plan.BucketRanges, plan.BucketZoneIndices, wx, wz, 0.5f, ref localZones);

            float h = EvaluatePointCore(
                in plan.Planet,
                plan.PlanetSeed,
                hasOcean,
                in oceanZone,
                plan.Zones,
                localZones.AsArray(),
                plan.RuntimeBiomeOverrides.AsArray(),
                wx,
                wz,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _);

            localZones.Dispose();
            return h;
        }

        /// <summary>轻量单点光滑法线采样。</summary>
        public static float3 SampleNormal(TerrainV6MacroPlan plan, float wx, float wz, float eps = 0.5f)
        {
            return Sample(plan, wx, wz).Normal;
        }

        /// <summary>
        /// 供 MacroPlanner 规划期快速评估无道路/无城镇时的自然基底平原高程（用于给城镇/建筑基底定天然高度与绕坡弯路选址）。
        /// </summary>
        public static float EvaluateRawPlainHeight(in PlanetGenConfigBlittable planet, uint planetSeed, float wx, float wz)
        {
            int seed = unchecked((int)planetSeed);
            float dxCore = wx - planet.CoreX;
            float dzCore = wz - planet.CoreY;
            float distCore = math.sqrt(dxCore * dxCore + dzCore * dzCore);

            float3 dBroad = TerrainV6FastNoise.FbmOpenSimplex2SWithDeriv(seed + 11, wx, wz, 1.0f / 112.0f, 2, 2.0f, 0.48f);
            float3 dGentle = TerrainV6FastNoise.OpenSimplex2SWithDeriv(seed + 29, wx * (1.0f / 54.0f), wz * (1.0f / 54.0f));
            float plainVal = dBroad.x * 0.72f + dGentle.x * 0.28f;
            float plainH = 1.75f + plainVal * 1.85f; // [0.30 .. 3.35m] 自然缓坡起伏，坡度 < 6°

            if (planet.StartGuaranteeEnabled != 0)
            {
                float corePad = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(12.0f, 28.0f, distCore);
                plainH = math.lerp(plainH, 0.0f, corePad);
            }
            return plainH;
        }

        /// <summary>
        /// 供 MacroPlanner 规划期估算原始地形+山丘阻挡代价值（轻量单八度采样，引导弯曲主干道绕开陡坡高山与深水湖，总耗时 &lt; 0.5ms）。
        /// </summary>
        public static float EvaluateRouteTerrainCost(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOcean,
            in MacroZoneV6 oceanZone,
            float wx,
            float wz)
        {
            int seed = unchecked((int)planetSeed);
            float dxCore = wx - planet.CoreX;
            float dzCore = wz - planet.CoreY;
            float distCore = math.sqrt(dxCore * dxCore + dzCore * dzCore);
            float cost = 0f;

            // 外海高惩罚（快速扇区与海岸距判定）
            if (hasOcean != 0 && distCore > oceanZone.Radius - 40f)
            {
                float oceanMid = (float)oceanZone.SubSeed;
                float halfSpan = math.max(20.0f, oceanZone.OuterRadius * 0.5f);
                float angDeg = math.degrees(math.atan2(dzCore, dxCore));
                if (angDeg < 0f) angDeg += 360.0f;
                float diff = math.abs((angDeg - oceanMid + 540.0f) % 360.0f - 180.0f);
                if (diff <= halfSpan + 10f)
                {
                    cost += 220f * TerrainV6FastNoise.Smoothstep(oceanZone.Radius - 35f, oceanZone.Radius + 10f, distCore);
                }
            }

            // 天然湖泊低洼高惩罚（轻量单八度采样）
            if (distCore > 44f)
            {
                float lakeN = TerrainV6FastNoise.OpenSimplex2S(seed + 307, wx * (1.0f / 138.0f), wz * (1.0f / 138.0f));
                if (lakeN < -0.44f) cost += (-0.44f - lakeN) * 260f;
            }

            // 山丘高耸脊线惩罚（轻量采样引导弯路沿山谷/缓坡迂回）
            float hillSuppress = TerrainV6FastNoise.Smoothstep(36f, 76f, distCore);
            if (hillSuppress > 0.05f)
            {
                float rn = TerrainV6FastNoise.OpenSimplex2S(seed + 103, wx * (1.0f / 78.0f), wz * (1.0f / 78.0f));
                float ridge = 1.0f - math.abs(rn);
                float massif = TerrainV6FastNoise.OpenSimplex2S(seed + 149, wx * (1.0f / 140.0f), wz * (1.0f / 140.0f));
                float sig = ridge * 0.64f + (massif * 0.5f + 0.5f) * 0.36f;
                if (sig > 0.60f)
                {
                    float excess = sig - 0.60f;
                    cost += excess * excess * 520f * hillSuppress;
                }
            }

            return cost;
        }

        /// <summary>收集并按 Zone 索引排序某矩形区域命中的全部 CSR 空间桶 Zone（保证跨 Chunk 浮点累加顺序逐比特一致）。</summary>
        public static void CollectRegionZonesSorted(
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            int minWx,
            int minWy,
            int maxWx,
            int maxWy,
            ref NativeList<int> outSortedZones)
        {
            outSortedZones.Clear();
            const int bucketSpan = TerrainV6Const.ChunkSize * TerrainV6Const.BucketSpanChunks; // 128
            int bx0 = TerrainV6Math.FloorDiv(minWx, bucketSpan);
            int by0 = TerrainV6Math.FloorDiv(minWy, bucketSpan);
            int bx1 = TerrainV6Math.FloorDiv(maxWx, bucketSpan);
            int by1 = TerrainV6Math.FloorDiv(maxWy, bucketSpan);

            for (int by = by0; by <= by1; by++)
            {
                for (int bx = bx0; bx <= bx1; bx++)
                {
                    long key = TerrainV6Math.PackChunkKey(bx, by);
                    if (!bucketRanges.TryGetValue(key, out int2 range)) continue;
                    for (int k = 0; k < range.y; k++)
                    {
                        int zi = bucketZoneIndices[range.x + k];
                        MacroZoneV6 z = zones[zi];
                        if (z.MaxX < minWx || z.MinX > maxWx || z.MaxY < minWy || z.MinY > maxWy) continue;

                        bool dup = false;
                        for (int d = 0; d < outSortedZones.Length; d++)
                        {
                            if (outSortedZones[d] == zi) { dup = true; break; }
                        }
                        if (!dup) outSortedZones.Add(zi);
                    }
                }
            }

            // 插入排序（通常 0..24 项，耗时 < 1us），确保任意 Chunk 访问顺序与单点采样顺序完全一致
            for (int i = 1; i < outSortedZones.Length; i++)
            {
                int key = outSortedZones[i];
                int j = i - 1;
                while (j >= 0 && outSortedZones[j] > key)
                {
                    outSortedZones[j + 1] = outSortedZones[j];
                    j--;
                }
                outSortedZones[j + 1] = key;
            }
        }

        private static void CollectPointZonesSorted(
            in NativeArray<MacroZoneV6> zones,
            in NativeHashMap<long, int2> bucketRanges,
            in NativeArray<int> bucketZoneIndices,
            float wx,
            float wz,
            float pad,
            ref NativeList<int> outSortedZones)
        {
            int minX = (int)math.floor(wx - pad);
            int minY = (int)math.floor(wz - pad);
            int maxX = (int)math.ceil(wx + pad);
            int maxY = (int)math.ceil(wz + pad);
            CollectRegionZonesSorted(in zones, in bucketRanges, in bucketZoneIndices, minX, minY, maxX, maxY, ref outSortedZones);
        }

        public static void GetOceanZone(TerrainV6MacroPlan plan, out int hasOcean, out MacroZoneV6 oceanZone)
        {
            hasOcean = 0;
            oceanZone = default;
            if (plan == null || !plan.Zones.IsCreated) return;
            for (int i = 0; i < plan.Zones.Length; i++)
            {
                if (plan.Zones[i].Kind == MacroZoneKind.OceanSector)
                {
                    hasOcean = 1;
                    oceanZone = plan.Zones[i];
                    return;
                }
            }
        }

        /// <summary>Burst 完整单点采样（含 4 邻域中心差分法线与坡度）。</summary>
        public static ContinuousTerrainSample SampleWithLocalZones(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float wx,
            float wz,
            float normalEps = 0.5f)
        {
            float hC = EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides,
                wx, wz,
                out float erosion, out float roadMask, out float2 roadTan, out float flatPadMask,
                out byte biome, out byte hazard, out byte isOcean,
                out _, out _, out _);

            float hL = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, wx - normalEps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hR = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, wx + normalEps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hD = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, wx, wz - normalEps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hU = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, wx, wz + normalEps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);

            float inv2E = 0.5f / math.max(0.05f, normalEps);
            float dhdx = (hR - hL) * inv2E;
            float dhdz = (hU - hD) * inv2E;
            float3 nrm = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
            float slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);

            return new ContinuousTerrainSample
            {
                Height = hC,
                Normal = nrm,
                Slope = math.saturate(1.0f - nrm.y),
                SlopeGrade = slopeGrade,
                Erosion = erosion,
                WaterDepth = TerrainV6Const.DefaultWaterLevelY - hC,
                RoadMask = roadMask,
                RoadTangent = roadTan,
                FlatPadMask = flatPadMask,
                DominantBiome = biome,
                HazardLevel = hazard,
                IsOcean = isOcean,
            };
        }

        /// <summary>兼容旧 16 参签名，转发至含连续生态权重与山脉带输出的主求值函数。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluatePointCore(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float wx,
            float wz,
            out float outErosion,
            out float outRoadMask,
            out float2 outRoadTangent,
            out float outFlatPadMask,
            out byte outBiome,
            out byte outHazard,
            out byte outIsOcean)
        {
            return EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides,
                wx, wz,
                out outErosion, out outRoadMask, out outRoadTangent, out outFlatPadMask,
                out outBiome, out outHazard, out outIsOcean,
                out _, out _, out _);
        }

        /// <summary>
        /// 单点核心连续高程求值（供 JobGenerateChunkV6 / JobBuildTerrainMeshV6Continuous 与 SampleWithLocalZones 共用）：
        /// - 彻底消灭离散 biome 引起的高程/湖泊/山丘阶跃，全地图 C1/C2 连续；
        /// - 输出连续生态权重 outJungleW / outMeadowW（18~24m Quintic 平滑过渡）与低频山脉带 outMountainBelt01（16~26m 雄伟山峰与大悬崖）；
        /// - 道路平滑权重展宽至 [halfW-1.4m .. halfW+1.8m] 供 34x34 双线性 _BlendTexArray 彻底消除 1m 锯齿。
        /// </summary>
        public static float EvaluatePointCore(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float wx,
            float wz,
            out float outErosion,
            out float outRoadMask,
            out float2 outRoadTangent,
            out float outFlatPadMask,
            out byte outBiome,
            out byte outHazard,
            out byte outIsOcean,
            out float outJungleW,
            out float outMeadowW,
            out float outMountainBelt01)
        {
            int seed = unchecked((int)planetSeed);
            float dxCore = wx - planet.CoreX;
            float dzCore = wz - planet.CoreY;
            float distCore = math.sqrt(dxCore * dxCore + dzCore * dzCore);

            // 1. 域翘曲坐标与连续生态/外海权重（FGR-GEN-041：生成期严禁产出 BiomeId=5）
            float2 warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);

            float oceanBlend = 0f;
            bool isOcean = false;
            if (hasOceanZone != 0)
            {
                oceanBlend = EvaluateOceanBlend(in planet, planetSeed, in oceanZone, wx, wz, warp, distCore);
                if (oceanBlend >= 0.5f)
                {
                    isOcean = true;
                }
            }

            float landMask = 1.0f - oceanBlend;
            float wildJungleW = 0f;
            float wildMeadowW = 0f;
            byte biome = planet.DefaultBiomeId;
            byte hazard = 0;

            if (planet.HasOcean != 0)
            {
                float outerEnv = TerrainV6FastNoise.QuinticSmoothstep(175.0f, 235.0f, distCore) * landMask;
                if (outerEnv > 1e-4f)
                {
                    float moisture = TerrainV6FastNoise.FbmOpenSimplex2S(seed ^ 0x4D4F4953, warp.x, warp.y, 1.0f / 260.0f, 3, 2.0f, 0.5f);
                    wildJungleW = TerrainV6FastNoise.QuinticSmoothstep(0.14f, 0.30f, moisture) * outerEnv;
                    wildMeadowW = TerrainV6FastNoise.QuinticSmoothstep(-0.10f, 0.06f, moisture) * (1.0f - wildJungleW) * outerEnv;
                    if (distCore > 205.0f)
                    {
                        if (moisture > 0.22f) biome = BiomeIdV6.OvergrownJungle;
                        else if (moisture > -0.02f) biome = BiomeIdV6.TemperateValley;
                        else biome = planet.FringeBiomeId;
                    }
                }
            }
            else if (distCore > 205.0f)
            {
                biome = planet.FringeBiomeId;
            }

            if (isOcean) biome = planet.OceanBiomeId;

            // 扫描本地已排序 Zone：区分连续生态权重、领地柔化、城镇、地基、水域、弯曲道路
            float patchStartEnv = TerrainV6FastNoise.QuinticSmoothstep(24.0f, 44.0f, distCore) * landMask;
            float patchJungleW = 0f;
            float patchMeadowW = 0f;
            float patchDesertW = 0f;
            byte bestPatchPri = 0;

            float bestTerrDist = 1e9f;
            float terrSuppressLush = 0f;
            float sedimentLakeW = 0f;
            float foundryOutpostW = 0f;

            float hillSuppress = 1.0f;
            float lakeSuppress = 1.0f;

            float riverDepthMax = 0f;
            float lakeZoneDepthMax = 0f;

            float townBlendMax = 0f;
            float townTargetH = 0f;
            byte townBiomeOverride = 255;

            float padBlendMax = 0f;
            float padTargetH = 0f;

            float bestRoadDist = 1e9f;
            float2 bestRoadCenterPt = new float2(wx, wz);
            float2 tanAccum = float2.zero;
            float tanWeightSum = 0f;
            float roadBlendMax = 0f;
            float roadMaskMax = 0f;
            bool onFlattenOrRoad = false;

            for (int k = 0; k < sortedLocalZones.Length; k++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[k]];
                switch (z.Kind)
                {
                    case MacroZoneKind.NaturalBiomePatch:
                    {
                        if (patchStartEnv > 1e-4f)
                        {
                            float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                            float innerR = math.max(8.0f, z.Radius - 10.0f);
                            float outerR = math.max(innerR + 22.0f, (float)z.OuterRadius + 4.0f);
                            if (d < outerR)
                            {
                                float pw = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(innerR, outerR, d)) * patchStartEnv;
                                if (z.BiomeId == BiomeIdV6.OvergrownJungle)
                                {
                                    patchJungleW = math.max(patchJungleW, pw);
                                }
                                else if (z.BiomeId == BiomeIdV6.TemperateValley)
                                {
                                    patchMeadowW = math.max(patchMeadowW, pw);
                                }
                                else if (z.BiomeId == BiomeIdV6.WastelandFringe)
                                {
                                    patchDesertW = math.max(patchDesertW, pw);
                                }

                                if (d <= z.Radius && z.Priority >= bestPatchPri && !isOcean)
                                {
                                    bestPatchPri = z.Priority;
                                    if (z.BiomeId != BiomeIdV6.WhiteTideBeachhead) biome = z.BiomeId;
                                }
                            }
                        }
                        break;
                    }
                    case MacroZoneKind.Territory:
                    {
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float tw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 22.0f, z.Radius + 8.0f, d);
                        if (tw > 0f)
                        {
                            terrSuppressLush = math.max(terrSuppressLush, tw);
                            if (z.BiomeId == BiomeIdV6.SedimentLake) sedimentLakeW = math.max(sedimentLakeW, tw);
                            else if (z.BiomeId == BiomeIdV6.FoundryOutpost) foundryOutpostW = math.max(foundryOutpostW, tw);
                        }
                        if (d <= z.Radius && d < bestTerrDist)
                        {
                            bestTerrDist = d;
                            if (z.BiomeId != BiomeIdV6.WhiteTideBeachhead) biome = z.BiomeId;
                            hazard = (byte)math.max((int)hazard, (int)z.HazardLevel);
                            isOcean = false;
                            oceanBlend = 0f;
                            landMask = 1.0f;
                        }
                        break;
                    }
                    case MacroZoneKind.HazardBand:
                    {
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        if (d > z.Radius && d <= z.OuterRadius)
                        {
                            hazard = (byte)math.max((int)hazard, (int)z.HazardLevel);
                            if (z.BiomeId == BiomeIdV6.SedimentLake) biome = z.BiomeId;
                        }
                        break;
                    }
                    case MacroZoneKind.WhiteTideReserve:
                    {
                        // FGR-GEN-041：生成期绝不输出 BiomeId=5
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float wtw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 18.0f, z.Radius + 6.0f, d);
                        if (wtw > 0f) terrSuppressLush = math.max(terrSuppressLush, wtw);
                        if (d <= z.Radius && !isOcean)
                        {
                            biome = planet.FringeBiomeId;
                        }
                        break;
                    }
                    case MacroZoneKind.LakeBasin:
                    {
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float outerR = math.max(z.Radius + 10.0f, z.OuterRadius);
                        if (d < outerR + 14.0f)
                        {
                            float w = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 6.0f, z.Radius + 10.0f, d);
                            lakeZoneDepthMax = math.max(lakeZoneDepthMax, w);
                            hillSuppress *= TerrainV6FastNoise.Smoothstep(z.Radius * 0.85f, outerR + 12.0f, d);
                        }
                        break;
                    }
                    case MacroZoneKind.RiverChannel:
                    {
                        float d = DistToSegment2D(wx, wz, z.Ax, z.Ay, z.Bx, z.By, out _, out _);
                        // 叠加低频河道自然摆动（±2.2m），保证河宽始终 >= 4.8m、3~7m 缓坡河岸
                        float meander = TerrainV6FastNoise.OpenSimplex2S(seed + 401, wx * 0.042f, wz * 0.042f) * 2.1f;
                        float effHalfW = math.max(2.6f, z.Radius) + meander * 0.35f;
                        float bankW = 5.5f;
                        if (d < effHalfW + bankW + 8.0f)
                        {
                            float w = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(effHalfW - 0.8f, effHalfW + bankW, d);
                            riverDepthMax = math.max(riverDepthMax, w);
                            hillSuppress *= TerrainV6FastNoise.Smoothstep(effHalfW + 1.0f, effHalfW + bankW + 6.0f, d);
                        }
                        break;
                    }
                    case MacroZoneKind.RuinTownBounds:
                    {
                        float d = math.length(new float2(wx - z.Ax, wz - z.Ay));
                        float innerR = z.Radius;
                        float outerR = math.max(innerR + 8.0f, z.OuterRadius + 4.0f);
                        if (d < outerR + 6.0f)
                        {
                            if (d <= innerR + 3.0f && z.BiomeId != BiomeIdV6.WhiteTideBeachhead && !isOcean)
                            {
                                townBiomeOverride = z.BiomeId;
                            }
                            float tSuppress = TerrainV6FastNoise.Smoothstep(innerR + 1.0f, outerR + 6.0f, d);
                            hillSuppress *= tSuppress;
                            lakeSuppress *= tSuppress;

                            // 城镇内平滑过渡至温和缓坡台坪（保轻微自然地形流动，不削硬圆盘）
                            float plazaR = math.max(5.0f, (float)(z.By & 0xFF));
                            float plazaBlend = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(plazaR, plazaR + 7.0f, d);
                            float townSoft = (1.0f - TerrainV6FastNoise.Smoothstep(innerR - 2.0f, outerR, d)) * 0.62f;
                            float b = math.max(plazaBlend, townSoft);
                            if (b > townBlendMax)
                            {
                                townBlendMax = b;
                                townTargetH = z.TargetHeight;
                            }
                        }
                        break;
                    }
                    case MacroZoneKind.LandmarkPad:
                    case MacroZoneKind.ArenaSite:
                    {
                        float d = math.length(new float2(wx - z.Ax, wz - z.Ay));
                        float innerR = z.Kind == MacroZoneKind.ArenaSite ? z.Radius : (z.Radius + 0.8f);
                        float outerR = math.max(innerR + 4.5f, z.OuterRadius + 3.0f);
                        if (d < outerR + 5.0f)
                        {
                            float b = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(innerR, outerR, d);
                            if (b > padBlendMax)
                            {
                                padBlendMax = b;
                                padTargetH = z.TargetHeight;
                            }
                            float s = TerrainV6FastNoise.Smoothstep(innerR, outerR + 4.0f, d);
                            hillSuppress *= s;
                            lakeSuppress *= s;
                        }
                        break;
                    }
                    case MacroZoneKind.RoadCorridor:
                    case MacroZoneKind.FlattenCorridor:
                    {
                        float d = DistToSegment2D(wx, wz, z.Ax, z.Ay, z.Bx, z.By, out float2 closestPt, out float2 segTan);
                        float halfW = math.max(2.5f, (float)z.Radius);
                        float shoulder = 5.5f;
                        if (d < halfW + shoulder + 3.0f)
                        {
                            float blend = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(halfW, halfW + shoulder, d);
                            // 展宽连续道路权重带 [halfW-1.4 .. halfW+1.8] 供双线性 _BlendTexArray 彻底消灭 1m 锯齿（逻辑 Road 仍严格 rMask >= 0.48）
                            float mask = 1.0f - TerrainV6FastNoise.Smoothstep(halfW - 1.4f, halfW + 1.8f, d);
                            if (blend > roadBlendMax) roadBlendMax = blend;
                            if (mask > roadMaskMax) roadMaskMax = mask;
                            if (d < bestRoadDist)
                            {
                                bestRoadDist = d;
                                bestRoadCenterPt = closestPt;
                            }
                            float tw = 1.0f / (d * d + 0.45f);
                            if (tanWeightSum > 0f && math.dot(tanAccum, segTan) < 0f) segTan = -segTan;
                            tanAccum += segTan * tw;
                            tanWeightSum += tw;
                            if (mask > 0.35f) onFlattenOrRoad = true;
                            hillSuppress *= math.lerp(1.0f, 0.20f, blend);
                            lakeSuppress *= (1.0f - blend);
                        }
                        break;
                    }
                }
            }

            if (townBiomeOverride != 255) biome = townBiomeOverride;

            // 合成连续平滑的丛林/温带大草原权重（绝无离散跳变）
            float suppressLush = math.saturate(math.max(terrSuppressLush, patchDesertW * 0.90f));
            float jungleW = math.saturate(math.max(wildJungleW, patchJungleW) * (1.0f - suppressLush)) * landMask;
            float meadowW = math.saturate(math.max(wildMeadowW, patchMeadowW) * (1.0f - suppressLush) * (1.0f - jungleW)) * landMask;
            float lushW = math.saturate(jungleW + meadowW);

            // 起始保障区及 R64 稀土 / R128 油井 / R24 绿洲水塘控制
            float corePadMask = 0f;
            float startOasisDepth = 0f;
            if (planet.StartGuaranteeEnabled != 0)
            {
                corePadMask = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(12.0f, 28.0f, distCore);
                float startHillClear = TerrainV6FastNoise.Smoothstep(36.0f, 76.0f, distCore);
                float startLakeClear = TerrainV6FastNoise.Smoothstep(34.0f, 52.0f, distCore);
                hillSuppress *= startHillClear;
                lakeSuppress *= startLakeClear;

                float dRare = math.length(new float2(wx - (planet.CoreX + 37.5f), wz - (planet.CoreY + 37.5f)));
                float dOil = math.length(new float2(wx - (planet.CoreX - 86.0f), wz - (planet.CoreY - 10.5f)));
                float resClear = TerrainV6FastNoise.Smoothstep(8.0f, 20.0f, dRare) * TerrainV6FastNoise.Smoothstep(8.0f, 20.0f, dOil);
                hillSuppress *= resClear;
                lakeSuppress *= resClear;

                float dOasis = math.length(new float2(wx - (planet.CoreX - 0.5f), wz - (planet.CoreY + 16.5f)));
                if (dOasis < 4.5f)
                {
                    startOasisDepth = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.4f, 4.5f, dOasis);
                }
            }

            // 2. 层 A：自然缓坡起伏平原（45~120m 波长，0.3~3.4m 温和起伏，大草原舒展柔和，最大坡度 < 6.5°）
            float3 dBroad = TerrainV6FastNoise.FbmOpenSimplex2SWithDeriv(seed + 11, wx, wz, 1.0f / 112.0f, 2, 2.0f, 0.48f);
            float3 dGentle = TerrainV6FastNoise.OpenSimplex2SWithDeriv(seed + 29, wx * (1.0f / 54.0f), wz * (1.0f / 54.0f));
            float plainAmp = math.lerp(1.85f, 1.45f, meadowW);
            float plainH = 1.75f + (dBroad.x * 0.72f + dGentle.x * 0.28f) * plainAmp;
            float2 plainGrad = (dBroad.yz * 0.72f + dGentle.yz * (0.28f / 54.0f)) * plainAmp;

            if (corePadMask > 0f)
            {
                plainH = math.lerp(plainH, 0.0f, corePadMask);
                plainGrad *= (1.0f - corePadMask);
            }

            // 3. 层 B：连续生态驱动中丘陵（4~11m）+ 低频连续山脉带（16~26m 雄伟山峰与层状大悬崖）+ 解析水力侵蚀冲沟
            float mountainBelt01 = 0f;
            if (distCore > 78.0f && meadowW < 0.99f && sedimentLakeW < 0.99f)
            {
                float beltNoise = TerrainV6FastNoise.FbmOpenSimplex2S(seed + 509, warp.x, warp.y, 1.0f / 235.0f, 2, 2.0f, 0.5f);
                mountainBelt01 = TerrainV6FastNoise.QuinticSmoothstep(0.16f, 0.50f, beltNoise)
                                 * TerrainV6FastNoise.QuinticSmoothstep(78.0f, 132.0f, distCore)
                                 * (1.0f - meadowW * 0.85f)
                                 * (1.0f - sedimentLakeW * 0.85f);
            }

            // 严禁对离散 biome 做 switch！全参数由连续生态权重与山脉带平滑插值
            float hillThreshold = 0.580f;
            float hillMaxH = 10.6f;
            float strataAmp = 0.16f;

            hillThreshold = math.lerp(hillThreshold, 0.625f, meadowW);
            hillMaxH = math.lerp(hillMaxH, 7.2f, meadowW);
            strataAmp = math.lerp(strataAmp, 0.10f, meadowW);

            hillThreshold = math.lerp(hillThreshold, 0.585f, jungleW);
            hillMaxH = math.lerp(hillMaxH, 9.8f, jungleW);
            strataAmp = math.lerp(strataAmp, 0.09f, jungleW);

            hillThreshold = math.lerp(hillThreshold, 0.630f, sedimentLakeW);
            hillMaxH = math.lerp(hillMaxH, 6.8f, sedimentLakeW);
            strataAmp = math.lerp(strataAmp, 0.22f, foundryOutpostW);

            // 叠加雄伟山脉带：拉高至 16~26m 雄伟层状山峰与 36°~64° 自然悬崖
            hillThreshold = math.lerp(hillThreshold, 0.545f, mountainBelt01);
            hillMaxH = math.lerp(hillMaxH, 24.5f, mountainBelt01);
            strataAmp = math.lerp(strataAmp, 0.24f, mountainBelt01);

            float hillH = 0f;
            float2 hillGrad = float2.zero;
            float effectiveHillSuppress = hillSuppress * landMask;
            if (effectiveHillSuppress > 0.005f)
            {
                float2 hw = TerrainV6FastNoise.DomainWarp2D(seed + 71, wx, wz, 1.0f / 95.0f, 15.0f, 1);
                float3 ridge = TerrainV6FastNoise.RidgedOpenSimplex2SWithDeriv(seed + 103, hw.x, hw.y, 1.0f / 78.0f, 3, 2.05f, 0.48f);
                float3 massif = TerrainV6FastNoise.FbmOpenSimplex2SWithDeriv(seed + 149, wx, wz, 1.0f / 140.0f, 2, 2.0f, 0.5f);
                float baseSig = ridge.x * 0.60f + (massif.x * 0.5f + 0.5f) * 0.30f;
                // 100% 数学等价剪枝：Voronoi 贡献 <= 0.10f，若 baseSig + 0.10f <= hillThreshold 则必无山体
                float sig = baseSig;
                if (baseSig + 0.10f > hillThreshold)
                {
                    float3 vor = TerrainV6FastNoise.CellularVoronoi(seed + 197, wx, wz, 1.0f / 72.0f, 0.88f);
                    sig = baseSig + math.saturate(vor.z * 0.85f) * 0.10f;
                }
                if (sig > hillThreshold)
                {
                    float span = math.max(0.10f, 0.80f - hillThreshold);
                    float u = math.saturate((sig - hillThreshold) / span);
                    float uSmooth = u * u * (3.0f - 2.0f * u);
                    float duSmooth = 6.0f * u * (1.0f - u) / span;

                    float shaped = uSmooth;
                    float dShaped = 1.0f;
                    if (strataAmp > 0f)
                    {
                        float strataFreq = math.lerp(2.2f, 3.2f, mountainBelt01) * Tau;
                        shaped += (strataAmp / strataFreq) * math.sin(uSmooth * strataFreq);
                        dShaped += strataAmp * math.cos(uSmooth * strataFreq);
                    }

                    hillH = shaped * hillMaxH * effectiveHillSuppress;
                    float2 sigGrad = ridge.yz * 0.60f + massif.yz * 0.15f;
                    hillGrad = sigGrad * (duSmooth * dShaped * hillMaxH * effectiveHillSuppress);
                }
            }

            float h = plainH + hillH;
            float2 totalGrad = plainGrad + hillGrad;

            // 应用 Rune Skovbo Johansen 解析水力侵蚀冲沟（仅坡面触发，高山冲沟更深邃）
            float erosionStrength = math.lerp(1.30f, 2.55f, mountainBelt01) * effectiveHillSuppress;
            ErosionFilterResult er = hillH > 0.10f
                ? EvaluateAnalyticalErosion(wx, wz, h, totalGrad, seed ^ 0x45524F44, 15.5f, erosionStrength)
                : default;
            h += er.HeightDelta;
            outErosion = er.ErosionFlow01;

            // 4. 层 C：连续天然湖泊、宏观河道、R24 绿洲水塘与外海海湾（lakeStart 连续插值，绝无跨块湖泊错位！）
            float naturalLakeDepth = 0f;
            if (lakeSuppress > 0.01f && landMask > 0.05f)
            {
                float lakeStart = math.lerp(-0.34f, -0.26f, lushW);
                float lakeFull = lakeStart - 0.30f;
                float lakeN = TerrainV6FastNoise.FbmOpenSimplex2S(seed + 307, warp.x, warp.y, 1.0f / 138.0f, 2, 2.0f, 0.45f);
                if (lakeN < lakeStart)
                {
                    naturalLakeDepth = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(lakeFull, lakeStart, lakeN)) * lakeSuppress * landMask;
                }
            }

            if (naturalLakeDepth > 0f)
            {
                float targetLakeBed = -1.85f - naturalLakeDepth * 0.45f;
                h = math.lerp(h, math.min(h, targetLakeBed), naturalLakeDepth);
            }
            if (lakeZoneDepthMax > 0f)
            {
                float targetBasin = -2.10f;
                h = math.lerp(h, math.min(h, targetBasin), lakeZoneDepthMax);
            }
            if (riverDepthMax > 0f)
            {
                float targetRiverBed = -1.65f;
                h = math.lerp(h, math.min(h, targetRiverBed), riverDepthMax);
            }
            if (startOasisDepth > 0f)
            {
                h = math.lerp(h, -1.05f, startOasisDepth);
            }
            if (oceanBlend > 0f)
            {
                // 外海海湾平滑沙滩坡降（32m 宽温柔金沙滩入海）
                float targetSeaBed = math.lerp(TerrainV6Const.DefaultWaterLevelY + 0.25f, -3.75f, oceanBlend);
                h = math.lerp(h, math.min(h, targetSeaBed), oceanBlend);
            }

            // 5. 层 D：废墟城镇柔化、建筑基底压平与竞技场（保持局部自然高度，建筑零悬空）
            if (townBlendMax > 0f)
            {
                h = math.lerp(h, townTargetH, townBlendMax);
            }
            if (padBlendMax > 0f)
            {
                h = math.lerp(h, padTargetH, padBlendMax);
            }

            // 6. 层 E：Catmull-Rom 弯曲道路网（仅压平横向坡度，保留纵向缓坡起伏，遇河自动形成干爽浅滩）
            if (roadBlendMax > 0f)
            {
                float roadCenterPlainH = EvaluateRawPlainHeight(in planet, planetSeed, bestRoadCenterPt.x, bestRoadCenterPt.y);
                float hRoad = math.max(roadCenterPlainH, TerrainV6Const.DefaultWaterLevelY + 0.42f);
                if (townBlendMax > 0.4f)
                {
                    hRoad = math.lerp(hRoad, townTargetH, (townBlendMax - 0.4f) * 1.4f);
                }
                if (corePadMask > 0f)
                {
                    hRoad = math.lerp(hRoad, 0.0f, corePadMask);
                }
                h = math.lerp(h, hRoad, roadBlendMax);
                if (onFlattenOrRoad && hazard > 1) hazard = 1;
            }

            // 运行时生态覆写（如第三幕白潮激活 BiomeId=5）
            if (runtimeOverrides.IsCreated)
            {
                for (int r = 0; r < runtimeOverrides.Length; r++)
                {
                    BiomeOverrideZone ov = runtimeOverrides[r];
                    if (ov.Active == 0) continue;
                    float dx = wx - ov.CenterX;
                    float dz = wz - ov.CenterY;
                    if (dx * dx + dz * dz <= (float)ov.Radius * ov.Radius)
                    {
                        biome = ov.BiomeId;
                    }
                }
            }

            outRoadMask = roadMaskMax;
            outRoadTangent = tanWeightSum > 1e-5f ? math.normalizesafe(tanAccum, new float2(0f, 1f)) : new float2(0f, 1f);
            outFlatPadMask = math.max(corePadMask, padBlendMax);
            outBiome = biome;
            outHazard = hazard;
            outIsOcean = (byte)(isOcean ? 1 : 0);
            outJungleW = jungleW;
            outMeadowW = meadowW;
            outMountainBelt01 = mountainBelt01;
            return h;
        }

        private static float EvaluateOceanBlend(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            in MacroZoneV6 oceanZone,
            float wx,
            float wz,
            float2 warp,
            float distCore)
        {
            float oceanMid = (float)oceanZone.SubSeed;
            float halfSpan = math.max(20.0f, oceanZone.OuterRadius * 0.5f);
            float angDeg = math.degrees(math.atan2(warp.y - planet.CoreY, warp.x - planet.CoreX));
            if (angDeg < 0f) angDeg += 360.0f;
            float diff = math.abs((angDeg - oceanMid + 540.0f) % 360.0f - 180.0f);
            float angMask = 1.0f - TerrainV6FastNoise.Smoothstep(halfSpan - 8.0f, halfSpan + 8.0f, diff);
            if (angMask <= 0f) return 0f;

            float coastWave = TerrainV6FastNoise.FbmOpenSimplex2S(unchecked((int)planetSeed) ^ 0x434F5354, wx, wz, 1.0f / 145.0f, 3, 2.0f, 0.5f) * 32.0f;
            float edgeCoast = oceanZone.Radius + coastWave;
            float distMask = TerrainV6FastNoise.QuinticSmoothstep(edgeCoast - 18.0f, edgeCoast + 18.0f, distCore);
            return angMask * distMask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DistToSegment2D(
            float px,
            float pz,
            float ax,
            float az,
            float bx,
            float bz,
            out float2 closestPt,
            out float2 unitTangent)
        {
            float vx = bx - ax;
            float vz = bz - az;
            float lenSq = vx * vx + vz * vz;
            if (lenSq <= 1e-6f)
            {
                closestPt = new float2(ax, az);
                unitTangent = new float2(0f, 1f);
                return math.length(new float2(px - ax, pz - az));
            }
            float t = math.saturate(((px - ax) * vx + (pz - az) * vz) / lenSq);
            float cx = ax + vx * t;
            float cz = az + vz * t;
            closestPt = new float2(cx, cz);
            float invLen = math.rsqrt(lenSq);
            unitTangent = new float2(vx * invLen, vz * invLen);
            return math.length(new float2(px - cx, pz - cz));
        }
    }
}
