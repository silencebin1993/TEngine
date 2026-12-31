// Stateless Analytical Hydraulic Erosion Filter (inspired by Rune Skovbo Johansen's
// Fast Hydraulic Erosion Filter, 2024: directional downslope gully wavelets, peak-preserving
// octave fading, dendritic branch modulation, and ridge/wash rounding) + Single-Source-of-Truth
// Continuous Natural Terrain Field for TerrainGenV6.

using System;
using System.Runtime.CompilerServices;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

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

        /// <summary>
        /// 确定性单格 Voronoi 炮弹坑群（Burst 零邻域循环、跨 Chunk 严格 C1 零接缝）：
        /// 仅在低频炮击聚集区生成，单格边长 11.5m、坑心限制在 [3.6..7.9m]、外缘扰土环最大半径 3.55m，
        /// 单元边界处高度偏移与导数恒为 0，供高度场与 ScorchSoot/Sandbag 排布共用唯一真源。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateShellCrater(int seed, float wx, float wz, out float craterBowl01, out float craterRim01)
        {
            craterBowl01 = 0f;
            craterRim01 = 0f;

            // 低频聚集包络：仅在约 30% 的战场带成群分布，避免均匀洒胡椒面
            float cluster = TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x43524154, wx * (1.0f / 68.0f), wz * (1.0f / 68.0f));
            if (cluster < 0.08f) return 0f;
            float clusterW = TerrainV6FastNoise.Smoothstep(0.08f, 0.34f, cluster);

            const float cellSize = 13.0f;
            const float invCell = 1.0f / cellSize;
            float fx = wx * invCell;
            float fz = wz * invCell;
            int cx = (int)math.floor(fx);
            int cz = (int)math.floor(fz);

            uint h = TerrainV6Math.Hash(unchecked((uint)cx), unchecked((uint)cz), 0x43525452u, unchecked((uint)seed));
            if ((h & 0xFFu) > 192u) return 0f; // 聚集带内约 75% 格子落坑

            // 中心限定在 [0.34..0.66]，距格边 >= 4.42m > 外环最大半径 4.35m，严格零跨界接缝
            float ox = 0.34f + (((h >> 8) & 0xFFu) * (1.0f / 255.0f)) * 0.32f;
            float oz = 0.34f + (((h >> 16) & 0xFFu) * (1.0f / 255.0f)) * 0.32f;
            float dx = (fx - (cx + ox)) * cellSize;
            float dz = (fz - (cz + oz)) * cellSize;
            float r = math.sqrt(dx * dx + dz * dz);

            float rInner = 2.15f + (((h >> 24) & 0x3Fu) * (1.0f / 63.0f)) * 1.00f; // [2.15 .. 3.15m]
            float rOuter = rInner * 1.38f;                                         // [2.97 .. 4.35m]
            if (r >= rOuter) return 0f;

            float depthAmp = math.lerp(0.55f, 0.98f, ((h >> 20) & 0x0Fu) * (1.0f / 15.0f));
            float rimAmp = math.lerp(0.24f, 0.38f, ((h >> 12) & 0x0Fu) * (1.0f / 15.0f));

            // 平滑弹坑凹碗（中心最深，边缘平滑归零）
            float bowlT = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(0.0f, rInner * 1.02f, r);
            // 翻土隆起外环（Peak 在 rInner * 0.98）
            float rimIn = TerrainV6FastNoise.Smoothstep(rInner * 0.68f, rInner * 0.98f, r);
            float rimOut = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(rInner * 0.98f, rOuter, r);
            float rim = rimIn * rimOut;

            craterBowl01 = bowlT * clusterW;
            craterRim01 = rim * clusterW;
            return (-depthAmp * bowlT + rimAmp * rim) * clusterW;
        }

        /// <summary>
        /// 远景环（FarRing）克制余脉抬升（22~34m 自然地平线衔接，彻底收编丑陋低模大白三角锥；r=0,1 强制为 0 零悬空）。
        /// </summary>
        public static float ApplyFarAlpineLift(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            float wx,
            float wz,
            float baseH,
            float oceanMask01,
            float ringBlend01 = 1.0f)
        {
            if (oceanMask01 >= 0.5f || ringBlend01 <= 0.001f) return baseH;
            float dxCore = wx - planet.CoreX;
            float dzCore = wz - planet.CoreY;
            float distCore = math.sqrt(dxCore * dxCore + dzCore * dzCore);
            float ringEnv = TerrainV6FastNoise.QuinticSmoothstep(210.0f, 380.0f, distCore)
                            * (1.0f - math.saturate(oceanMask01 * 2.0f))
                            * math.saturate(ringBlend01);
            if (ringEnv <= 0.002f) return baseH;

            int seed = unchecked((int)planetSeed);
            float belt = FastHummockValueNoise(seed + 509, wx * (1.0f / 360.0f), wz * (1.0f / 360.0f)) * 0.5f + 0.5f;
            float ridge = TerrainV6FastNoise.SharpRidgedOpenSimplex2SWithDeriv(seed + 103, wx, wz, 1.0f / 260.0f, 2, 2.05f, 0.48f, 1.50f).x;
            float sig = ridge * 0.65f + belt * 0.35f;
            if (sig <= 0.36f) return baseH;
            float u = math.saturate((sig - 0.36f) / 0.56f);
            float shaped = u * u * (3.0f - 2.0f * u);
            return baseH + shaped * 26.0f * ringEnv;
        }

        /// <summary>
        /// 活跃场景硬朗多面体岩石山轮廓（无超越函数：平缓凹弧可通行坡脚 + 中高海拔断层岩阶 + 清晰折面山脊，保 4 大遗迹走廊畅通）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyAlpinePeakShape(float u, float uSmooth, float mountainBelt01, float alpineSharpness01, float strataAmp, out float outSlopeMult)
        {
            float gentle = uSmooth * (1.10f - 0.10f * uSmooth);

            // 凹弧缓坡脚（严保山脚环带 slopeGrade < 0.48 可通行，不封死 4 大遗迹走廊）
            // -> 中腰硬朗岩坡 + 柔和清晰断层岩阶 -> 峰顶曲率软化宽脊（彻底消除 1m~2m 网格尖锥针刺与折纸硬棱）
            float topExcess = math.max(0f, u - 0.70f);
            float uCrowned = u - (topExcess * topExcess) * 0.62f;
            float sharpCrest = uCrowned * (0.64f + 0.34f * uCrowned);

            const float ledges = 3.0f;
            float lu = uCrowned * ledges;
            float li = math.floor(lu);
            float lf = lu - li;
            float stepT = TerrainV6FastNoise.Smoothstep(0.14f, 0.52f, lf);
            float stepped = (li + stepT) * (1.0f / ledges);
            float ledgeWeight = math.saturate(mountainBelt01 * 0.36f)
                                * TerrainV6FastNoise.Smoothstep(0.28f, 0.54f, u)
                                * (1.0f - TerrainV6FastNoise.Smoothstep(0.72f, 0.92f, u));
            float crag = math.lerp(sharpCrest, stepped, ledgeWeight);

            float blend = math.saturate(alpineSharpness01 * math.max(0.45f, mountainBelt01));
            outSlopeMult = math.lerp(1.0f, 1.16f, blend);
            return math.lerp(gentle, crag, blend);
        }

        /// <summary>
        /// 轻量 C1 连续值噪声（Burst 零梯度开销，用于小山包/簇包络/河岸雨蚀细沟，较 OpenSimplex2SWithDeriv 快 ~6 倍）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float FastHummockValueNoise(int seed, float x, float z)
        {
            int ix = (int)math.floor(x);
            int iz = (int)math.floor(z);
            float fx = x - ix;
            float fz = z - iz;
            float ux = fx * fx * (3.0f - 2.0f * fx);
            float uz = fz * fz * (3.0f - 2.0f * fz);
            uint s = unchecked((uint)seed);
            uint x0 = unchecked((uint)ix);
            uint x1 = unchecked((uint)(ix + 1));
            uint z0 = unchecked((uint)iz);
            uint z1 = unchecked((uint)(iz + 1));
            float a = (TerrainV6Math.Hash(x0, z0, 0x9E3779B9u, s) & 0xFFFFu) * (1.0f / 32767.5f) - 1.0f;
            float b = (TerrainV6Math.Hash(x1, z0, 0x9E3779B9u, s) & 0xFFFFu) * (1.0f / 32767.5f) - 1.0f;
            float c = (TerrainV6Math.Hash(x0, z1, 0x9E3779B9u, s) & 0xFFFFu) * (1.0f / 32767.5f) - 1.0f;
            float d = (TerrainV6Math.Hash(x1, z1, 0x9E3779B9u, s) & 0xFFFFu) * (1.0f / 32767.5f) - 1.0f;
            return math.lerp(math.lerp(a, b, ux), math.lerp(c, d, ux), uz);
        }

        /// <summary>
        /// 河岸坡面高频顺坡竖向雨蚀冲沟微雕刻（脱离 hillH > 0.10 限制，使用轻量 C1 值噪声保 chunk 性能）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvaluateBankVerticalRills(
            int seed,
            float wx,
            float wz,
            float2 flowDir,
            float bankBand01,
            float outerBank01,
            float riverDepthMax,
            out float rillMask01)
        {
            rillMask01 = 0f;
            if (bankBand01 <= 0.02f) return 0f;

            float along = wx * flowDir.x + wz * flowDir.y;
            float across = -wx * flowDir.y + wz * flowDir.x;

            float warpAcross = FastHummockValueNoise(seed + 701, along * 0.14f, across * 0.18f) * 0.95f;
            float n1 = FastHummockValueNoise(seed + 709, (along + warpAcross) * (1.0f / 4.6f), across * 0.085f);
            float n2 = FastHummockValueNoise(seed + 719, (along - warpAcross * 0.6f) * (1.0f / 2.4f), across * 0.14f);

            float g1 = 1.0f - math.sqrt(n1 * n1 + 0.008f);
            float g2 = 1.0f - math.sqrt(n2 * n2 + 0.012f);
            float rillRaw = math.saturate((g1 * g1) * 0.70f + (g2 * g2) * 0.30f);

            float bankStrength = math.lerp(0.06f, 0.34f, outerBank01);
            float benchCenter = math.exp(-math.pow((riverDepthMax - 0.56f) / 0.16f, 2.0f));
            float notch = -0.14f * outerBank01 * benchCenter;

            rillMask01 = math.saturate(rillRaw * bankBand01 * math.lerp(0.25f, 1.0f, outerBank01));
            return (-rillRaw * bankStrength * bankBand01) + notch * bankBand01;
        }

        /// <summary>计算宽肩平顶台地与多层岩阶轮廓（保留供兼容参考）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ApplyPlateauRidgeShape(float uSmooth, float mountainBelt01, float strataAmp)
        {
            // 先轻微展宽山腰肩部，消除窄尖锥底
            float broad = uSmooth * (1.24f - 0.24f * uSmooth);
            float shaped = math.lerp(uSmooth, broad, math.max(0.45f, mountainBelt01));

            // 宽顶台地软削平（> 0.68 平缓收敛至 0.78 桌山顶台，绝不拉成竹笋尖）
            if (shaped > 0.64f)
            {
                float over = shaped - 0.64f;
                float mesaTop = 0.64f + over / (1.0f + over * 5.2f);
                shaped = math.lerp(shaped, mesaTop, 0.88f);
            }

            if (strataAmp > 0f)
            {
                float strataFreq = math.lerp(2.6f, 4.0f, mountainBelt01) * Tau;
                shaped += (strataAmp * 1.45f / strataFreq) * math.sin(shaped * strataFreq);
            }
            if (mountainBelt01 > 0.05f && uSmooth > 0.16f)
            {
                // 中高海拔明显阶梯沉积岩台坎（宽阔平顶台肩 + 清晰陡峭岩坎）
                float tU = math.saturate((uSmooth - 0.16f) / 0.84f);
                const float terraceFreq = 3.0f * Tau;
                float mesaStep = -math.sin(tU * terraceFreq) * (0.72f / terraceFreq);
                shaped += mesaStep * mountainBelt01;
            }
            return shaped;
        }

        /// <summary>判断连续高程是否位于温带/归还谷地梯田土坎陡坡带（供石墙沿等高线自动排布）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsTerraceRiserContour(float heightMeters)
        {
            const float step = 1.15f;
            float frac = math.frac(heightMeters / step);
            return frac > 0.86f || frac < 0.14f;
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
        /// 远景环 FarRing 极速宏观地貌采样（供 TerrainV6FarRingRenderer 零托管原生容器暴露调用）：
        /// 仅扫描 NaturalBiomePatch 宏观生态斑块与 OceanSector，保留真实山脉轮廓、海湾岸线与大尺度生态色带，单环 864 点耗时 &lt; 1ms。
        /// </summary>
        public static void SampleFarHorizon(
            TerrainV6MacroPlan plan,
            float wx,
            float wz,
            out float heightY,
            out float meadowW,
            out float jungleW,
            out float oceanW)
        {
            if (plan == null || !plan.IsCreated)
            {
                heightY = 0f;
                meadowW = 0f;
                jungleW = 0f;
                oceanW = 0f;
                return;
            }

            GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var patchZones = new NativeList<int>(16, Allocator.Temp);
            NativeArray<MacroZoneV6> allZones = plan.Zones;
            for (int i = 0; i < allZones.Length; i++)
            {
                MacroZoneV6 z = allZones[i];
                if (z.Kind == MacroZoneKind.NaturalBiomePatch || z.Kind == MacroZoneKind.Territory || z.Kind == MacroZoneKind.LakeBasin)
                {
                    if (wx >= z.MinX && wx <= z.MaxX && wz >= z.MinY && wz <= z.MaxY)
                    {
                        patchZones.Add(i);
                    }
                }
            }

            heightY = EvaluatePointCore(
                in plan.Planet,
                plan.PlanetSeed,
                hasOcean,
                in oceanZone,
                plan.Zones,
                patchZones.AsArray(),
                plan.RuntimeBiomeOverrides.AsArray(),
                wx,
                wz,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _,
                out byte isOcean,
                out jungleW,
                out meadowW,
                out _);

            oceanW = (isOcean != 0 || heightY <= TerrainV6Const.DefaultWaterLevelY - 0.02f) ? 1.0f : 0.0f;
            patchZones.Dispose();
        }

        /// <summary>
        /// 无导数 2-Octave 旋转 OpenSimplex2S（与 FbmOpenSimplex2SWithDeriv(..., octaves=2, lacunarity=2.0f, gain=0.48f).x 逐比特等价，零雅可比矩阵开销）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Fbm2BroadPlainValue(int seed, float x, float z)
        {
            const float f0 = 1.0f / 118.0f;
            float n0 = TerrainV6FastNoise.OpenSimplex2S(seed, x * f0, z * f0);
            const float j00 = 1.6f * f0;
            const float j01 = -1.2f * f0;
            const float j10 = 1.2f * f0;
            const float j11 = 1.6f * f0;
            float n1 = TerrainV6FastNoise.OpenSimplex2S(seed + 1013, j00 * x + j01 * z, j10 * x + j11 * z);
            return (n0 + n1 * 0.48f) * (1.0f / 1.48f);
        }

        /// <summary>
        /// 供 MacroPlanner 规划期快速评估无道路/无城镇时的自然基底平原高程（用于给城镇/建筑基底定天然高度与绕坡弯路选址）。
        /// </summary>
        public static float EvaluateRawPlainHeight(in PlanetGenConfigBlittable planet, uint planetSeed, float wx, float wz)
        {
            float dxCore = wx - planet.CoreX;
            float dzCore = wz - planet.CoreY;
            float distCoreSq = dxCore * dxCore + dzCore * dzCore;
            if (planet.StartGuaranteeEnabled != 0 && distCoreSq <= 144.0f)
            {
                return 0.0f;
            }

            int seed = unchecked((int)planetSeed);
            float dBroadX = Fbm2BroadPlainValue(seed + 11, wx, wz);
            float dGentleX = TerrainV6FastNoise.OpenSimplex2S(seed + 29, wx * (1.0f / 58.0f), wz * (1.0f / 58.0f));
            float plainVal = dBroadX * 0.74f + dGentleX * 0.26f;
            float plainH = 2.65f + plainVal * 1.15f; // [1.60 .. 3.70m] 舒展缓坡起伏（为河谷提供 3.0~4.2m 宏大下切高差，且安全低于 4.4m LowCliff 线）

            if (planet.StartGuaranteeEnabled != 0)
            {
                float distCore = math.sqrt(distCoreSq);
                float corePad = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(12.0f, 34.0f, distCore);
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

            // 河谷/山丘高耸脊线惩罚（ridge <= 0.375 时 massif 最高 1.0 也推不到 0.60，100% 等价剪枝）
            float hillSuppress = TerrainV6FastNoise.Smoothstep(36f, 76f, distCore);
            if (hillSuppress > 0.05f)
            {
                float rn = TerrainV6FastNoise.OpenSimplex2S(seed + 103, wx * (1.0f / 78.0f), wz * (1.0f / 78.0f));
                float ridge = 1.0f - math.abs(rn);
                if (ridge > 0.375f)
                {
                    float massif = TerrainV6FastNoise.OpenSimplex2S(seed + 149, wx * (1.0f / 140.0f), wz * (1.0f / 140.0f));
                    float sig = ridge * 0.64f + (massif * 0.5f + 0.5f) * 0.36f;
                    if (sig > 0.60f)
                    {
                        float excess = sig - 0.60f;
                        cost += excess * excess * 520f * hillSuppress;
                    }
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
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            float hC = EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco,
                wx, wz,
                out float erosion, out float roadMask, out float2 roadTan, out float flatPadMask,
                out byte biome, out byte hazard, out byte isOcean,
                out _, out _, out _);

            float hL = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx - normalEps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hR = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx + normalEps, wz, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hD = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx, wz - normalEps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);
            float hU = EvaluatePointCore(in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides, in eco, wx, wz + normalEps, out _, out _, out _, out _, out _, out _, out _, out _, out _, out _);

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
            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            return EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone,
                in zones, in sortedLocalZones, in runtimeOverrides,
                in eco,
                wx, wz,
                out outErosion, out outRoadMask, out outRoadTangent, out outFlatPadMask,
                out outBiome, out outHazard, out outIsOcean,
                out outJungleW, out outMeadowW, out outMountainBelt01);
        }

        public static float EvaluatePointCore(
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

            // 1. 延迟按需域翘曲坐标（|warp - (wx,wz)| <= 24*(1+0.48)*sqrt(2) = 50.23m < 51.0m；100% 数学等价，内陆核心与斑块深内部零计算）
            const float WarpMaxShift = 51.0f;
            bool hasWarp = false;
            float2 warp = new float2(wx, wz);

            float oceanBlend = 0f;
            float oceanHeadland01 = 0f;
            bool isOcean = false;
            if (hasOceanZone != 0 && distCore >= oceanZone.Radius - 88.0f)
            {
                if (!hasWarp)
                {
                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                    hasWarp = true;
                }
                oceanBlend = EvaluateOceanBlend(in planet, planetSeed, in oceanZone, wx, wz, warp, distCore, out oceanHeadland01);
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
                if (distCore > 175.0f && landMask > 1e-4f)
                {
                    float outerEnv = TerrainV6FastNoise.QuinticSmoothstep(175.0f, 235.0f, distCore) * landMask;
                    if (outerEnv > 1e-4f)
                    {
                        if (!hasWarp)
                        {
                            warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                            hasWarp = true;
                        }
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
            }
            else if (distCore > 205.0f)
            {
                biome = planet.FringeBiomeId;
            }

            if (isOcean) biome = planet.OceanBiomeId;

            // 扫描本地已排序 Zone：区分连续生态权重、领地柔化、城镇、地基、水域、弯曲道路
            // ECO-R17 消除开局 R12~R26 正圆发白大秃盘（纯视觉草甸权重 patchStartEnv 采用柔和域扭曲破正圆，绝不改动高度场 corePadMask / plainH / TerrainCodeV6）
            // 100% 数学等价剪枝：|coreWarpN| <= 5.4f，distCore >= 21.0f 时必有 QuinticSmoothstep == 1.0f，零调用省 ~3000 次 OpenSimplex2S/chunk
            float patchStartEnv = landMask;
            if (distCore < 21.0f)
            {
                float coreWarpN = TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x434F5245, wx * 0.12f, wz * 0.12f) * 3.8f
                                + TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x434F5232, wx * 0.31f, wz * 0.31f) * 1.6f;
                patchStartEnv = TerrainV6FastNoise.QuinticSmoothstep(4.5f, 14.5f, distCore + coreWarpN) * landMask;
            }
            float patchJungleW = 0f;
            float patchMeadowW = 0f;
            float patchDesertW = 0f;
            byte bestPatchPri = 0;

            float bestTerrDist = 1e9f;
            float terrSuppressLush = 0f;
            float sedimentLakeW = 0f;
            float foundryOutpostW = 0f;
            bool hasNonPrairieCityOrHeat = false;

            float hillSuppress = 1.0f;
            float lakeSuppress = 1.0f;

            float riverDepthMax = 0f;
            float riverFloorMax = 0f;
            float riverRadiusMax = 0f;
            float2 riverTanAccum = float2.zero;
            float riverSignedAccum = 0f;
            float riverEffHalfWAccum = 0f;
            float riverTanWeight = 0f;
            float riverGentleAccum = 0f;
            float lakeZoneDepthMax = 0f;

            float townBlendMax = 0f;
            float townTargetH = 0f;
            byte townBiomeOverride = 255;

            float padBlendMax = 0f;
            float padTargetH = 0f;

            float bestRoadDist = 1e9f;
            float bestRoadHalfW = 3.0f;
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
                            float innerR = math.max(8.0f, z.Radius - 10.0f);
                            float outerR = math.max(innerR + 22.0f, (float)z.OuterRadius + 4.0f);
                            float dxZ = wx - z.Ax;
                            float dzZ = wz - z.Ay;
                            float dRawSq = dxZ * dxZ + dzZ * dzZ;
                            float outLim = outerR + WarpMaxShift;
                            if (dRawSq >= outLim * outLim) break;

                            float inLim = math.min(innerR, (float)z.Radius) - WarpMaxShift;
                            float pw;
                            bool insideRadius;
                            if (inLim > 0f && dRawSq <= inLim * inLim)
                            {
                                // 深度位于斑块内部：|warp - p| <= 51m 必有 dWarped <= innerR 且 <= z.Radius，零 DomainWarp2D 逐比特等价
                                pw = patchStartEnv;
                                insideRadius = true;
                            }
                            else
                            {
                                if (!hasWarp)
                                {
                                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                                    hasWarp = true;
                                }
                                float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                                if (d >= outerR) break;
                                pw = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(innerR, outerR, d)) * patchStartEnv;
                                insideRadius = d <= z.Radius;
                            }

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
                            else if (z.BiomeId == BiomeIdV6.PolarIcefield || z.BiomeId == BiomeIdV6.RedRockDesert)
                            {
                                terrSuppressLush = math.max(terrSuppressLush, pw);
                            }

                            if (insideRadius && z.Priority >= bestPatchPri && !isOcean)
                            {
                                bestPatchPri = z.Priority;
                                if (z.BiomeId != BiomeIdV6.WhiteTideBeachhead) biome = z.BiomeId;
                            }
                        }
                        break;
                    }
                    case MacroZoneKind.Territory:
                    {
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float outLim = z.Radius + 32.0f + WarpMaxShift;
                        if (dxZ * dxZ + dzZ * dzZ >= outLim * outLim) break;
                        if (!hasWarp)
                        {
                            warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                            hasWarp = true;
                        }
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float tw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 22.0f, z.Radius + 8.0f, d);
                        if (tw > 0f)
                        {
                            terrSuppressLush = math.max(terrSuppressLush, tw);
                            if (z.BiomeId == BiomeIdV6.SedimentLake) sedimentLakeW = math.max(sedimentLakeW, tw);
                            else if (z.BiomeId == BiomeIdV6.FoundryOutpost) foundryOutpostW = math.max(foundryOutpostW, tw);
                            else if (z.BiomeId == BiomeIdV6.ShatteredCity || z.BiomeId == BiomeIdV6.HeatDeathDatacity) hasNonPrairieCityOrHeat = true;
                        }
                        // 领地排海经 44m Quintic 平滑渐变（严禁 d==z.Radius 硬归零导致海岬与海面水下阶跃直线！）
                        float terrDry = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 12.0f, z.Radius + 32.0f, d);
                        if (terrDry > 0f)
                        {
                            oceanBlend *= (1.0f - terrDry);
                            landMask = 1.0f - oceanBlend;
                            if (oceanBlend < 0.5f) isOcean = false;
                        }
                        if (d <= z.Radius && d < bestTerrDist)
                        {
                            bestTerrDist = d;
                            if (z.BiomeId != BiomeIdV6.WhiteTideBeachhead) biome = z.BiomeId;
                            hazard = (byte)math.max((int)hazard, (int)z.HazardLevel);
                        }
                        break;
                    }
                    case MacroZoneKind.HazardBand:
                    {
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float dRawSq = dxZ * dxZ + dzZ * dzZ;
                        float outLim = z.OuterRadius + WarpMaxShift;
                        if (dRawSq >= outLim * outLim) break;
                        float inLim = z.Radius - WarpMaxShift;
                        if (inLim > 0f && dRawSq <= inLim * inLim) break;
                        if (!hasWarp)
                        {
                            warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                            hasWarp = true;
                        }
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
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float outLim = z.Radius + 6.0f + WarpMaxShift;
                        if (dxZ * dxZ + dzZ * dzZ >= outLim * outLim) break;
                        if (!hasWarp)
                        {
                            warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                            hasWarp = true;
                        }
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
                        float coarseLim = math.max(z.Radius + 37.0f, (float)z.OuterRadius + 20.5f);
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float outLim = coarseLim + WarpMaxShift;
                        if (dxZ * dxZ + dzZ * dzZ >= outLim * outLim) break;
                        if (!hasWarp)
                        {
                            warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                            hasWarp = true;
                        }
                        float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        if (d < coarseLim)
                        {
                            float lakeScallop = TerrainV6FastNoise.OpenSimplex2S(seed + 373, wx * 0.048f, wz * 0.048f) * 6.5f
                                                + TerrainV6FastNoise.OpenSimplex2S(seed + 379, wx * 0.125f, wz * 0.125f) * 2.2f;
                            float effR = math.max(12.0f, z.Radius + lakeScallop);
                            float outerR = math.max(effR + 14.0f, (float)z.OuterRadius + 6.0f);
                            if (d < outerR + 14.0f)
                            {
                                float w = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(effR - 8.0f, effR + 14.0f, d);
                                lakeZoneDepthMax = math.max(lakeZoneDepthMax, w);
                                hillSuppress *= TerrainV6FastNoise.Smoothstep(effR * 0.80f, outerR + 12.0f, d);
                            }
                        }
                        break;
                    }
                    case MacroZoneKind.RiverChannel:
                    {
                        float d = DistToSegment2D(wx, wz, z.Ax, z.Ay, z.Bx, z.By, out float2 rClosest, out float2 rTan);
                        float baseHalfW = math.max(2.6f, z.Radius);
                        // 100% 数学等价剪枝：effHalfW <= baseHalfW + 2.154f, bankW <= 12.8f -> effHalfW + bankW + 4.5f <= baseHalfW + 19.46f
                        if (d < baseHalfW + 19.6f)
                        {
                            float meander = TerrainV6FastNoise.OpenSimplex2S(seed + 401, wx * 0.036f, wz * 0.036f) * 2.6f;
                            float bankScallop = TerrainV6FastNoise.OpenSimplex2S(seed + 433, wx * 0.095f, wz * 0.095f) * 1.60f
                                                + TerrainV6FastNoise.OpenSimplex2S(seed + 439, wx * 0.19f, wz * 0.19f) * 0.45f;
                            float effHalfW = math.max(2.4f, baseHalfW + meander * 0.45f + bankScallop * 0.48f);
                            if (d >= effHalfW + 17.35f) break;

                            float sideSign = (wx - rClosest.x) * (-rTan.y) + (wz - rClosest.y) * rTan.x;
                            float smoothSide = sideSign * math.rsqrt(sideSign * sideSign + 6.25f);
                            // ECO-R03 Howard-Knutson 曲率空间滞后（外弯最大掏蚀中心顺流向下游偏移 MeanderLagRatio）
                            float lagDist = eco.MeanderLagRatio * baseHalfW * 1.4f;
                            float asymBias = math.clamp(TerrainV6FastNoise.OpenSimplex2S(seed + 419, (wx - rTan.x * lagDist) * 0.020f, (wz - rTan.y * lagDist) * 0.020f) * 1.45f, -1.0f, 1.0f);
                            float gentleSide01 = math.saturate(0.5f + 0.5f * smoothSide * asymBias);

                            // 仅针对露出土壤截面的外弯陡坎收紧至 1.9~3.2m 并改用“利落折肩陡切剖面”(62°~78°)；缓坡内弯保持柔和原样！
                            float bankW = math.lerp(1.9f, 12.8f, math.saturate((gentleSide01 - 0.14f) / 0.86f));
                            if (d < effHalfW + bankW + 4.5f)
                            {
                                float tBank = math.saturate((d - effHalfW) / bankW);
                                float softValley = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(0.0f, 1.0f, tBank);
                                // 顶部草地平直抵崖缘 → 极窄折角陡切下坠（利落截断！）→ 坡脚短促折回崩积裙
                                float sheerValley = 1.0f - math.saturate((tBank - 0.06f) / 0.44f);
                                float cutFactor = TerrainV6FastNoise.Smoothstep(0.44f, 0.20f, gentleSide01);
                                float valleyW = math.lerp(softValley, sheerValley, cutFactor);
                                float floorW = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(effHalfW - 1.4f, effHalfW + 0.8f, d);
                                riverDepthMax = math.max(riverDepthMax, valleyW);
                                riverFloorMax = math.max(riverFloorMax, floorW);
                                riverRadiusMax = math.max(riverRadiusMax, baseHalfW);

                                if (valleyW > 1e-4f)
                                {
                                    float rtw = (valleyW * valleyW) / (d * d + 4.0f);
                                    float segSign = sideSign;
                                    if (riverTanWeight > 0f && math.dot(riverTanAccum, rTan) < 0f)
                                    {
                                        rTan = -rTan;
                                        segSign = -segSign;
                                    }
                                    riverTanAccum += rTan * rtw;
                                    riverSignedAccum += segSign * rtw;
                                    riverEffHalfWAccum += effHalfW * rtw;
                                    riverGentleAccum += gentleSide01 * rtw;
                                    riverTanWeight += rtw;
                                }
                                hillSuppress *= TerrainV6FastNoise.Smoothstep(effHalfW + 1.0f, effHalfW + bankW + 4.0f, d);
                            }
                        }
                        break;
                    }
                    case MacroZoneKind.RuinTownBounds:
                    {
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float innerR = z.Radius;
                        float outerR = math.max(innerR + 8.0f, z.OuterRadius + 4.0f);
                        float lim = outerR + 6.0f;
                        float dSq = dxZ * dxZ + dzZ * dzZ;
                        if (dSq < lim * lim)
                        {
                            float d = math.sqrt(dSq);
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
                        float dxZ = wx - z.Ax;
                        float dzZ = wz - z.Ay;
                        float innerR = z.Kind == MacroZoneKind.ArenaSite ? z.Radius : (z.Radius + 0.8f);
                        float outerR = math.max(innerR + 4.5f, z.OuterRadius + 3.0f);
                        float lim = outerR + 5.0f;
                        float dSq = dxZ * dxZ + dzZ * dzZ;
                        if (dSq < lim * lim)
                        {
                            float d = math.sqrt(dSq);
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
                        bool isRuralTrack = z.Kind == MacroZoneKind.RoadCorridor && z.Radius <= 2;
                        float halfW = isRuralTrack ? math.max(1.85f, z.Radius - 0.15f) : math.max(2.5f, (float)z.Radius);
                        float shoulder = isRuralTrack ? 3.8f : 7.2f;
                        if (d < halfW + shoulder + 3.0f)
                        {
                            // 仅路肩有效过渡带内采样高频自然抖动（100% 数学等价：|edgeJitter|<=0.98f, |edgeWobble|<=1.15f）
                            float dSoft = d;
                            if (isRuralTrack)
                            {
                                if (d > 0.6f && d < halfW + shoulder + 1.02f)
                                {
                                    float edgeJitter = TerrainV6FastNoise.OpenSimplex2S(seed + 467, wx * 0.22f, wz * 0.22f) * 0.72f
                                                       + TerrainV6FastNoise.OpenSimplex2S(seed + 487, wx * 0.48f, wz * 0.48f) * 0.26f;
                                    dSoft = d + edgeJitter * TerrainV6FastNoise.Smoothstep(0.6f, halfW + 1.4f, d);
                                }
                            }
                            else if (d > halfW && d < halfW + shoulder + 1.18f)
                            {
                                float edgeWobble = TerrainV6FastNoise.OpenSimplex2S(seed + 467, wx * 0.11f, wz * 0.11f) * 1.15f;
                                dSoft = d + edgeWobble * TerrainV6FastNoise.Smoothstep(halfW, halfW + 2.5f, d);
                            }
                            float blend = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(halfW, halfW + shoulder, dSoft);
                            // 窄野径逻辑 Road mask 基于平滑距离 d（防噪声抖动把临河 Road 角点甩进水线），毛边草皮啃咬仅由 dSoft 驱动混合带与 Shader
                            float mask = isRuralTrack
                                ? (1.0f - TerrainV6FastNoise.Smoothstep(halfW - 0.9f, halfW + 1.0f, d))
                                : (1.0f - TerrainV6FastNoise.Smoothstep(halfW - 1.4f, halfW + 1.8f, d));
                            if (blend > roadBlendMax) roadBlendMax = blend;
                            if (mask > roadMaskMax) roadMaskMax = mask;
                            if (d < bestRoadDist)
                            {
                                bestRoadDist = d;
                                bestRoadHalfW = halfW;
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
                corePadMask = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(12.0f, 34.0f, distCore);
                float startHillClear = TerrainV6FastNoise.Smoothstep(46.0f, 88.0f, distCore);
                float startLakeClear = TerrainV6FastNoise.Smoothstep(34.0f, 52.0f, distCore);
                hillSuppress *= startHillClear;
                lakeSuppress *= startLakeClear;

                float dRare = math.length(new float2(wx - (planet.CoreX + 37.5f), wz - (planet.CoreY + 37.5f)));
                float dOil = math.length(new float2(wx - (planet.CoreX - 86.0f), wz - (planet.CoreY - 10.5f)));
                float resClear = TerrainV6FastNoise.Smoothstep(8.0f, 20.0f, dRare) * TerrainV6FastNoise.Smoothstep(8.0f, 20.0f, dOil);
                hillSuppress *= resClear;
                lakeSuppress *= resClear;

                // 起始 R24 自然浅水泉塘（几何中心精确对齐 TerrainV6ChunkJob 4x4 水域保障 [CoreX-2..+1, CoreY+15..+18]，内池恒稳水下，外岸 2.45~5.4m 宽缓有机自然坡，严格零侵入 R12 核心平地）
                float ox = (wx - planet.CoreX) * 0.90f;
                float oz = (wz - (planet.CoreY + 17.0f)) * 1.06f;
                float rawOasisR = math.sqrt(ox * ox + oz * oz);
                if (rawOasisR < 6.4f && distCore > 12.3f)
                {
                    float oasisWarp = (TerrainV6FastNoise.OpenSimplex2S(seed + 571, wx * 0.21f, wz * 0.21f) * 0.78f
                                       + TerrainV6FastNoise.OpenSimplex2S(seed + 577, wx * 0.43f, wz * 0.43f) * 0.24f)
                                      * TerrainV6FastNoise.Smoothstep(1.9f, 3.1f, rawOasisR);
                    float dOasis = rawOasisR + oasisWarp;
                    if (dOasis < 5.4f)
                    {
                        float coreGuard = TerrainV6FastNoise.Smoothstep(12.3f, 14.2f, distCore);
                        startOasisDepth = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.45f, 5.4f, dOasis)) * coreGuard;
                    }
                }
            }

            // 2. 层 A：自然缓坡起伏草原 + 轻量两频自然小山包（hummocks/knolls）+ 柔和河谷双级阶地（对标图2）
            // 100% 数学等价剪枝：corePadMask >= 0.9999f（核心 R12 平地）恒归 0，跳过 dBroad 与 gentleN；
            // distCore <= 32m 且非窄乡野路时 hummockMask==0 且 hillH==0，无需 dBroad.yz 导数，走零雅可比矩阵 Fbm2BroadPlainValue！
            float plainH = 0f;
            float2 plainGrad = float2.zero;
            if (corePadMask < 0.9999f)
            {
                bool needPlainGrad = (distCore > 32.0f) || (planet.StartGuaranteeEnabled == 0) || (roadBlendMax > 0f && bestRoadHalfW <= 2.1f);
                float3 dBroad = needPlainGrad
                    ? TerrainV6FastNoise.FbmOpenSimplex2SWithDeriv(seed + 11, wx, wz, 1.0f / 118.0f, 2, 2.0f, 0.48f)
                    : new float3(Fbm2BroadPlainValue(seed + 11, wx, wz), 0f, 0f);
                float gentleN = FastHummockValueNoise(seed + 29, wx * (1.0f / 58.0f), wz * (1.0f / 58.0f));
                float plainAmp = math.lerp(1.25f, 1.05f, meadowW);
                float prairieTerraceLift = 0.52f * meadowW * TerrainV6FastNoise.QuinticSmoothstep(24.0f, 54.0f, distCore);
                plainH = (2.65f + prairieTerraceLift) + (dBroad.x * 0.74f + gentleN * 0.26f) * plainAmp;
                plainGrad = dBroad.yz * (0.74f * plainAmp);

                // 避开核心基地/道路/城镇/河道/湖海的安全包络，叠出两岸连绵起伏的自然小山包与双级阶地（宽缓平滑，杜绝河岸边突兀黄土小圆包堆）
                if (distCore > 32.0f)
                {
                    float riverClearForHummock = 1.0f - TerrainV6FastNoise.Smoothstep(0.00f, 0.52f, riverDepthMax);
                    float lakeClearForHummock = 1.0f - TerrainV6FastNoise.Smoothstep(0.01f, 0.35f, lakeZoneDepthMax);
                    float hummockMask = (1.0f - corePadMask) * (1.0f - roadBlendMax) * (1.0f - padBlendMax)
                                        * (1.0f - townBlendMax) * landMask * riverClearForHummock * lakeClearForHummock
                                        * TerrainV6FastNoise.Smoothstep(32.0f, 56.0f, distCore);
                    if (hummockMask > 0.02f)
                    {
                        float hx = wx + dBroad.y * 120.0f;
                        float hz = wz + dBroad.z * 120.0f;
                        float swellN = FastHummockValueNoise(seed + 607, hx * (1.0f / 56.0f), hz * (1.0f / 56.0f));
                        float swellAmp = math.lerp(1.05f, 1.55f, 0.5f + 0.5f * dBroad.x);
                        float hummockH = (swellN * 0.5f + 0.42f) * swellAmp;

                        if (swellN > -0.15f)
                        {
                            float clusterEnv = TerrainV6FastNoise.Smoothstep(0.28f, 0.80f,
                                FastHummockValueNoise(seed + 617, wx * (1.0f / 68.0f), wz * (1.0f / 68.0f)) * 0.5f + 0.5f);
                            if (clusterEnv > 0.02f)
                            {
                                float knollN = FastHummockValueNoise(seed + 631, hx * (1.0f / 36.0f), hz * (1.0f / 36.0f));
                                float knollDome = math.max(0f, knollN * 0.58f + 0.42f);
                                hummockH += knollDome * (0.78f * clusterEnv * TerrainV6FastNoise.Smoothstep(0.12f, 0.58f, knollDome));
                            }
                        }

                        plainH += hummockH * hummockMask;
                        if (plainH > 1.4f && plainH < 6.4f)
                        {
                            const float terraceStep = 1.85f;
                            plainH += -math.sin((plainH / terraceStep) * Tau) * (0.28f / Tau) * terraceStep * (0.65f * hummockMask);
                        }
                    }
                }

                if (plainH > 7.2f)
                {
                    float ex = plainH - 7.2f;
                    plainH = 7.2f + ex / (1.0f + ex * 2.4f);
                }

                if (corePadMask > 0f)
                {
                    plainH = math.lerp(plainH, 0.0f, corePadMask);
                    plainGrad *= (1.0f - corePadMask);
                }
            }

            // 3. 层 B：可玩区受控宽肩刃脊岩山（恢复 #64 通行阈值 + 凹弧缓坡脚 + 远距分枝裁剪，稳保 4 大遗迹全可达、avgChunkMs<=1.38ms、maxInteriorPeakY<=34.0m）
            float mountainBelt01 = 0f;
            if (distCore > 88.0f && sedimentLakeW < 0.99f && landMask > 0.05f)
            {
                if (!hasWarp)
                {
                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                    hasWarp = true;
                }
                float beltNoise = FastHummockValueNoise(seed + 509, warp.x * (1.0f / 235.0f), warp.y * (1.0f / 235.0f));
                float meadowBeltAllow = TerrainV6FastNoise.Smoothstep(132.0f, 192.0f, distCore);
                mountainBelt01 = TerrainV6FastNoise.QuinticSmoothstep(0.14f, 0.48f, beltNoise)
                                 * TerrainV6FastNoise.QuinticSmoothstep(88.0f, 144.0f, distCore)
                                 * (1.0f - meadowW * math.lerp(0.85f, 0.55f, meadowBeltAllow))
                                 * (1.0f - sedimentLakeW * 0.85f);
            }

            float hillThreshold = 0.560f;
            float hillMaxH = 11.2f;
            float strataAmp = 0.16f;

            hillThreshold = math.lerp(hillThreshold, 0.605f, meadowW);
            hillMaxH = math.lerp(hillMaxH, 8.2f, meadowW);
            strataAmp = math.lerp(strataAmp, 0.10f, meadowW);

            hillThreshold = math.lerp(hillThreshold, 0.565f, jungleW);
            hillMaxH = math.lerp(hillMaxH, 10.6f, jungleW);
            strataAmp = math.lerp(strataAmp, 0.10f, jungleW);

            hillThreshold = math.lerp(hillThreshold, 0.610f, sedimentLakeW);
            hillMaxH = math.lerp(hillMaxH, 7.6f, sedimentLakeW);
            strataAmp = math.lerp(strataAmp, 0.22f, foundryOutpostW);

            hillThreshold = math.lerp(hillThreshold, 0.480f, mountainBelt01);
            hillMaxH = math.lerp(hillMaxH, 24.5f, mountainBelt01);
            strataAmp = math.lerp(strataAmp, 0.26f, mountainBelt01);

            float hillH = 0f;
            float2 hillGrad = float2.zero;
            float alpineSharpness01 = 0f;
            float innerPrairieMask = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(0.22f, 0.72f, meadowW);
            float prairieCleanHillMask = math.max(innerPrairieMask, mountainBelt01 * 0.72f);
            float effectiveHillSuppress = hillSuppress * landMask * prairieCleanHillMask;
            if (effectiveHillSuppress > 0.005f)
            {
                if (!hasWarp)
                {
                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                    hasWarp = true;
                }
                bool nearDetailZone = distCore < 320.0f;
                float alpineZoneNoise = FastHummockValueNoise(seed + 547, warp.x * (1.0f / 210.0f), warp.y * (1.0f / 210.0f));
                alpineSharpness01 = TerrainV6FastNoise.Smoothstep(-0.28f, 0.12f, alpineZoneNoise);

                // 活跃场景 1m 网格宽肩硬岩山体（统一 C1 连续圆脊噪声，根除双种子硬切裂口与刀片针刺；远距 >320m 自动降 2 八度稳压 avgChunkMs<=1.38ms）
                int ridgeOctaves = (mountainBelt01 > 0.18f && nearDetailZone) ? 3 : 2;
                float2 hw = TerrainV6FastNoise.DomainWarp2D(seed + 71, wx, wz, 1.0f / 128.0f, 18.0f, 1);
                float3 ridge = TerrainV6FastNoise.RidgedOpenSimplex2SWithDeriv(seed + 103, hw.x, hw.y, 1.0f / 114.0f, ridgeOctaves, 2.02f, 0.48f);

                const float massifFreq = 1.0f / 195.0f;
                float3 massifRaw = TerrainV6FastNoise.OpenSimplex2SWithDeriv(seed + 149, wx * massifFreq, wz * massifFreq);
                float3 massif = new float3(massifRaw.x, massifRaw.y * massifFreq, massifRaw.z * massifFreq);
                float ridgeW = math.lerp(0.54f, 0.58f, alpineSharpness01);
                float massifW = math.lerp(0.36f, 0.24f, alpineSharpness01);
                float vorMaxW = math.lerp(0.08f, 0.15f, alpineSharpness01);

                float baseSig = ridge.x * ridgeW + (massif.x * 0.5f + 0.5f) * massifW;
                float sig = baseSig;
                if (nearDetailZone && mountainBelt01 > 0.14f && baseSig + vorMaxW > hillThreshold)
                {
                    float vorEnv = TerrainV6FastNoise.Smoothstep(0.14f, 0.30f, mountainBelt01);
                    float3 vor = TerrainV6FastNoise.CellularVoronoi(seed + 197, hw.x, hw.y, 1.0f / 96.0f, 0.85f);
                    float vorFacet = math.saturate(math.max(1.0f - vor.x * 1.12f, vor.z * 0.84f));
                    sig = baseSig + vorFacet * vorMaxW * vorEnv;
                }
                if (sig > hillThreshold)
                {
                    float span = math.max(0.16f, 0.84f - hillThreshold);
                    float u = math.saturate((sig - hillThreshold) / span);
                    float uSmooth = u * u * (3.0f - 2.0f * u);
                    float duSmooth = 6.0f * u * (1.0f - u) / span;

                    float shaped = ApplyAlpinePeakShape(u, uSmooth, mountainBelt01, alpineSharpness01, strataAmp, out float slopeMult);

                    hillH = shaped * hillMaxH * effectiveHillSuppress;
                    // 克制山腰侵蚀沟槽（严格在峰顶 u > 0.62 平滑衰减至 0，彻底根治峰顶 V 形黑裂口！）
                    if (nearDetailZone && mountainBelt01 > 0.18f && u > 0.24f && u < 0.88f)
                    {
                        float cragN = FastHummockValueNoise(seed + 823, hw.x * (1.0f / 28.0f), hw.y * (1.0f / 28.0f));
                        float vCutEnv = TerrainV6FastNoise.Smoothstep(0.18f, 0.34f, mountainBelt01)
                                        * TerrainV6FastNoise.Smoothstep(0.24f, 0.44f, u)
                                        * (1.0f - TerrainV6FastNoise.Smoothstep(0.62f, 0.86f, u));
                        float vCut = (1.0f - math.sqrt(cragN * cragN + 0.065f)) * 0.46f * alpineSharpness01 * vCutEnv;
                        hillH = math.max(0f, hillH - vCut * effectiveHillSuppress);
                    }
                    // 硬守 maxInteriorPeakY <= 34.0m
                    hillH = math.min(hillH, 24.5f);
                    float2 sigGrad = ridge.yz * ridgeW + massif.yz * (massifW * 0.5f);
                    hillGrad = sigGrad * (math.lerp(duSmooth, 1.0f / span, alpineSharpness01 * 0.55f) * slopeMult * hillMaxH * effectiveHillSuppress);
                }
            }

            float h = plainH + hillH;
            float2 totalGrad = plainGrad + hillGrad;

            // 应用深化解析水力侵蚀冲沟（仅近距 <300m 且山体 >0.45m 坡面触发，压平性能尖刺）
            float erosionStrength = math.lerp(1.30f, 2.50f, mountainBelt01 * alpineSharpness01) * effectiveHillSuppress;
            float gullyWave = math.lerp(15.5f, 11.2f, mountainBelt01 * alpineSharpness01);
            ErosionFilterResult er = (hillH > 0.45f && distCore < 300.0f)
                ? EvaluateAnalyticalErosion(wx, wz, h, totalGrad, seed ^ 0x45524F44, gullyWave, erosionStrength)
                : default;
            h += er.HeightDelta;
            outErosion = er.ErosionFlow01;

            // 4. 层 C：自然不规则湖泊、非对称侵蚀河岸、R24 绿洲与宽缓海滩/礁岩海岬（彻底消除圆弧海湾、水下陡坎硬线与挖土坑直壁）
            // 开局草原河谷台地（meadowW>0.35 且 distCore<155m）屏蔽半吊子干湖浅坑（防在平缓草坡上挖出无水矩形/椭圆旱坑）
            float prairieDryPitClear = 1.0f - TerrainV6FastNoise.Smoothstep(0.35f, 0.72f, meadowW) * (1.0f - TerrainV6FastNoise.Smoothstep(125.0f, 165.0f, distCore));
            float effLakeSuppress = lakeSuppress * prairieDryPitClear;
            float naturalLakeDepth = 0f;
            if (effLakeSuppress > 0.01f && landMask > 0.05f)
            {
                if (!hasWarp)
                {
                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                    hasWarp = true;
                }
                float lakeStart = math.lerp(-0.34f, -0.26f, lushW);
                // 半强度域翘曲避免 24m 强折皱奇点把湖岸压缩成水下垂直壁，同时保持完全有机曲折湖形
                float lakeWarpX = math.lerp(wx, warp.x, 0.50f);
                float lakeWarpZ = math.lerp(wz, warp.y, 0.50f);
                float lakeBase = TerrainV6FastNoise.FbmOpenSimplex2S(seed + 307, lakeWarpX, lakeWarpZ, 1.0f / 138.0f, 2, 2.0f, 0.45f);
                // 100% 等价热路径剪枝：|lakeCove| <= 0.090，仅在 lakeBase < lakeStart + 0.095 时求值中高频岸湾扰动
                if (lakeBase < lakeStart + 0.095f)
                {
                    float lakeCove = TerrainV6FastNoise.OpenSimplex2S(seed + 317, wx * (1.0f / 34.0f), wz * (1.0f / 34.0f)) * 0.065f
                                     + TerrainV6FastNoise.OpenSimplex2S(seed + 331, wx * (1.0f / 13.0f), wz * (1.0f / 13.0f)) * 0.025f;
                    float lakeN = lakeBase + lakeCove;
                    if (lakeN < lakeStart)
                    {
                        // 单级线性宽渐变坡（消除 QuinticSmoothstep + Smoothstep 双 S 曲线 4.4x 陡崖放大，与河口自然汇流零水下硬线）
                        naturalLakeDepth = math.saturate((lakeStart - lakeN) * (1.0f / 0.48f)) * effLakeSuppress * landMask;
                    }
                }
            }

            const float waterY = TerrainV6Const.DefaultWaterLevelY;
            if (naturalLakeDepth > 0f)
            {
                // 宽缓自然湖岸与河口浅滩：外滩缓坡 (+0.22m) -> 宽浅绿松石过渡架 -> 湖心深盆 (-1.98m)
                float shelfT = TerrainV6FastNoise.Smoothstep(0.0f, 0.44f, naturalLakeDepth);
                float basinT = TerrainV6FastNoise.Smoothstep(0.22f, 1.0f, naturalLakeDepth);
                float targetLakeBed = math.lerp(waterY + 0.22f, -1.78f - naturalLakeDepth * 0.22f, basinT);
                h = math.lerp(h, math.min(h, targetLakeBed), math.max(shelfT * 0.72f, basinT));
            }
            if (lakeZoneDepthMax > 0f)
            {
                float shelfT = TerrainV6FastNoise.Smoothstep(0.0f, 0.40f, lakeZoneDepthMax);
                float basinT = TerrainV6FastNoise.Smoothstep(0.34f, 1.0f, lakeZoneDepthMax);
                float targetBasin = math.lerp(waterY + 0.26f, -2.08f, basinT);

                if (sedimentLakeW > 0.01f && roadBlendMax < 0.08f && padBlendMax < 0.08f && meadowW < 0.05f)
                {
                    targetBasin = ApplySedimentLakeIslandsCold(
                        in zones, in sortedLocalZones, wx, wz, waterY, targetBasin, sedimentLakeW, roadBlendMax, padBlendMax);
                }

                h = math.lerp(h, math.min(h, targetBasin), math.max(shelfT * 0.72f, basinT));
            }
            if (riverDepthMax > 0f)
            {
                // 宏大 3.0~4.2m S 型辫状浅水河谷：外弯 35°~52° 冲刷黄土断坎 + 宽阔平坦谷底 + 2~3 股交织浅水溪流与明亮鹅卵石沙洲岛（对标 img_x2.png）
                float dCore = math.length(new float2(wx - planet.CoreX, wz - planet.CoreY));
                float navSafeMask = 1.0f - TerrainV6FastNoise.Smoothstep(118.0f, 136.0f, dCore);
                bool wideBraided = riverRadiusMax >= 7.0f;

                float signedAcross = riverTanWeight > 1e-5f ? (riverSignedAccum / riverTanWeight) : 0f;
                float localHalfW = riverTanWeight > 1e-5f ? (riverEffHalfWAccum / riverTanWeight) : math.max(5.0f, riverRadiusMax);

                float barMicro = TerrainV6FastNoise.OpenSimplex2S(seed + 449, wx * 0.11f, wz * 0.11f) * 0.04f;
                float dryBarBaseY = waterY + 0.085f + barMicro;

                // 宽辫状草原河段严禁乘 riverFloorMax（避免河床外缘 riverFloorMax 衰减至 0.5 时被 navChannelY=-1.32m 扯出 -1.3m 锯齿护城河深沟）
                float braidMask = navSafeMask
                                  * (1.0f - oceanBlend)
                                  * (1.0f - townBlendMax)
                                  * (1.0f - padBlendMax);

                float targetRiverBed;
                if (wideBraided && braidMask > 0.01f)
                {
                    // 宽阔平缓浅水卵石冲积河床（对标 img_x2.png）：2~3 股浅溪（waterY-0.24..-0.35m）与缓拱鹅卵石沙洲（waterY+0.08..+0.25m）
                    // 采用宽柔 QuinticSmoothstep（坡度 5°~12° 彻底消灭 1m 网格锯齿与鳄鱼背）及平滑汇流并集（消除夹缝尖脊）
                    float shift1 = TerrainV6FastNoise.OpenSimplex2S(seed + 457, wx * 0.024f, wz * 0.024f) * (localHalfW * 0.58f);
                    float shift2 = TerrainV6FastNoise.OpenSimplex2S(seed + 463, wx * 0.029f + 41.3f, wz * 0.029f - 23.7f) * (localHalfW * 0.64f);
                    float shift3 = -0.48f * (shift1 + shift2) + TerrainV6FastNoise.OpenSimplex2S(seed + 479, wx * 0.036f - 17.9f, wz * 0.036f + 53.1f) * (localHalfW * 0.34f);

                    float sepBias = TerrainV6FastNoise.OpenSimplex2S(seed + 491, wx * 0.018f, wz * 0.018f);
                    float splitOff = (0.38f + 0.22f * sepBias) * localHalfW;
                    float c1 = math.clamp(shift1 - splitOff * 0.72f, -localHalfW * 0.72f, localHalfW * 0.72f);
                    float c2 = math.clamp(shift2 + splitOff * 0.72f, -localHalfW * 0.72f, localHalfW * 0.72f);

                    float wNoise1 = TerrainV6FastNoise.OpenSimplex2S(seed + 503, wx * 0.052f, wz * 0.052f) * 0.45f;
                    float wNoise2 = TerrainV6FastNoise.OpenSimplex2S(seed + 509, wx * 0.058f + 19.0f, wz * 0.058f) * 0.38f;
                    float hw1 = 2.45f + wNoise1;
                    float hw2 = 2.00f + wNoise2;
                    float hw3 = 1.45f;

                    float d1 = math.abs(signedAcross - c1);
                    float d2 = math.abs(signedAcross - c2);
                    float d3 = math.abs(signedAcross - shift3);

                    float s1 = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(hw1 * 0.12f, hw1 * 1.92f, d1);
                    float s2 = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(hw2 * 0.12f, hw2 * 1.92f, d2);
                    float s3 = 0f;
                    if (d3 < hw3 * 1.88f)
                    {
                        float branch3Env = TerrainV6FastNoise.Smoothstep(0.18f, 0.58f, TerrainV6FastNoise.OpenSimplex2S(seed + 523, wx * 0.022f, wz * 0.022f));
                        s3 = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(hw3 * 0.14f, hw3 * 1.88f, d3)) * branch3Env * 0.75f;
                    }

                    // 平滑概率并集：两溪靠近时顺滑融合为宽浅滩，彻底杜绝河中孤立锯齿蛇脊
                    float s12 = math.saturate(s1 + s2 - s1 * s2 * 0.68f);
                    float stream01 = math.saturate(s12 + s3 - s12 * s3 * 0.72f);

                    // ECO-R04 顺水流方向各向异性拉伸（L:W = BarAnisoRatio 3:1~5:1）尖头/菱形/分叉燕尾砾石洲（彻底告别圆润椭球岛）
                    float dryCore01 = 1.0f - stream01;
                    float2 flowDir = riverTanWeight > 1e-5f ? math.normalizesafe(riverTanAccum, new float2(1f, 0f)) : new float2(1f, 0f);
                    float sharpBarField = FastNoiseLite.AnisotropicSharpField(
                        seed + 541,
                        new float2(wx, wz),
                        flowDir,
                        eco.BarFlowFreqAlong,
                        eco.BarAnisoRatio,
                        0.64f);
                    float barHeightT = TerrainV6FastNoise.QuinticSmoothstep(0.18f, 0.88f, dryCore01 * 0.72f + sharpBarField * 0.36f);
                    float islandMask = TerrainV6FastNoise.QuinticSmoothstep(0.46f, 0.88f, dryCore01)
                                       * TerrainV6FastNoise.Smoothstep(0.34f, 0.76f, sharpBarField)
                                       * TerrainV6FastNoise.Smoothstep(0.50f, 0.88f, riverFloorMax);
                    float barY = dryBarBaseY + barHeightT * 0.185f + islandMask * 0.34f;
                    float streamBedY = math.lerp(waterY - 0.24f, waterY - 0.35f, s1); // [waterY - 0.24m .. -0.35m]
                    float braidFloorY = math.lerp(barY, streamBedY, stream01);
                    float navChannelY = math.lerp(barY, -1.32f, riverFloorMax);
                    targetRiverBed = math.lerp(navChannelY, braidFloorY, braidMask);
                }
                else
                {
                    float chanT = TerrainV6FastNoise.Smoothstep(0.32f, 0.92f, riverDepthMax);
                    targetRiverBed = math.lerp(dryBarBaseY + 0.10f, -1.32f, chanT);
                }

                h = math.lerp(h, math.min(h, targetRiverBed), riverDepthMax);

                // 河岸带独立高频顺坡竖向雨蚀冲沟微雕刻与坡腰掏蚀土坎（收紧门禁仅陡坡腰触发，稳压 avgChunkMs）
                float bankSlopeBand = 4.0f * riverDepthMax * (1.0f - riverDepthMax);
                if (bankSlopeBand > 0.12f && riverDepthMax > 0.06f && riverDepthMax < 0.85f)
                {
                    float2 bankFlowDir = riverTanWeight > 1e-5f ? math.normalizesafe(riverTanAccum, new float2(1f, 0f)) : new float2(1f, 0f);
                    float gentleSideAvg = riverTanWeight > 1e-5f ? math.saturate(riverGentleAccum / riverTanWeight) : 0.5f;
                    float outerBank01 = 1.0f - gentleSideAvg;
                    float rillDelta = EvaluateBankVerticalRills(seed, wx, wz, bankFlowDir, bankSlopeBand, outerBank01, riverDepthMax, out float rillMask);
                    h += rillDelta;
                    outErosion = math.max(outErosion, math.max(bankSlopeBand * 0.55f, rillMask * 0.95f));
                }
                else
                {
                    outErosion = math.max(outErosion, bankSlopeBand * 0.55f);
                }
            }
            if (startOasisDepth > 0f)
            {
                // 浅缓泉池底（waterY - 0.26m = -0.71m），避免在开局平地凿出陡峭深圆坑
                h = math.lerp(h, waterY - 0.26f, startOasisDepth);
            }
            if (oceanBlend > 0f)
            {
                // 三段真实海滩/海岬剖面：内凹海湾形成宽缓金色沙滩与清浅踏浪浅滩，突出海岬保留微高礁石岩岸
                float beachBack = TerrainV6FastNoise.Smoothstep(0.0f, 0.38f, oceanBlend);
                float swashZone = TerrainV6FastNoise.Smoothstep(0.30f, 0.72f, oceanBlend);

                float beachMicro = oceanBlend < 0.72f
                    ? TerrainV6FastNoise.OpenSimplex2S(seed + 521, wx * 0.08f, wz * 0.08f) * 0.14f
                    : 0f;
                // Biome 7 (OceanShelf): 优化近岸海湾平滑坡度（稳定可建 Coast(12) 船坞）与海岬礁岩层理轮廓
                float coveTarget = math.lerp(waterY + 0.48f + beachMicro, waterY - 0.62f, swashZone);
                coveTarget = math.lerp(coveTarget, -3.95f, TerrainV6FastNoise.QuinticSmoothstep(0.54f, 0.96f, oceanBlend));
                float reefLedge = oceanHeadland01 > 0.30f
                    ? (math.floor(math.saturate(1.0f - oceanBlend) * 3.5f) * 0.22f - 0.18f) * TerrainV6FastNoise.Smoothstep(0.30f, 0.70f, oceanHeadland01)
                    : 0f;
                float headlandTarget = math.lerp(waterY + 0.92f + reefLedge, -3.95f, TerrainV6FastNoise.QuinticSmoothstep(0.26f, 0.90f, oceanBlend));
                float targetSeaBed = math.lerp(coveTarget, headlandTarget, oceanHeadland01 * 0.78f);
                float blendStrength = math.max(beachBack * math.lerp(0.88f, 0.60f, oceanHeadland01), swashZone);
                h = math.lerp(h, math.min(h, targetSeaBed), math.saturate(blendStrength));
            }

            // 4.5 非草原 8 大地球生态连续地貌雕刻（NoInlining 冷路径且零 ref 参数：彻底消除 Burst 对 EvaluatePointCore 热帧的寄存器/栈溢出）
            if ((hasNonPrairieCityOrHeat || foundryOutpostW > 0.01f ||
                 (distCore > 175.0f && (jungleW > 0.05f || biome == BiomeIdV6.PolarIcefield || biome == BiomeIdV6.RedRockDesert ||
                                        (biome == BiomeIdV6.WastelandFringe && distCore > 205.0f && jungleW < 0.05f)))) &&
                meadowW < 0.05f && landMask > 0.25f &&
                (biome == BiomeIdV6.RedRockDesert || (riverDepthMax <= 0.01f && lakeZoneDepthMax <= 0.01f && naturalLakeDepth <= 0.01f)))
            {
                if (!hasWarp)
                {
                    warp = TerrainV6FastNoise.DomainWarp2D(seed ^ 0x57415250, wx, wz, 1.0f / 135.0f, 24.0f, 2);
                    hasWarp = true;
                }
                h = ApplyNonPrairieBiomeSculptCold(
                    in zones, in sortedLocalZones, warp, wx, wz, h, waterY, distCore,
                    meadowW, jungleW, biome, corePadMask, roadBlendMax, padBlendMax, townBlendMax,
                    seed);
                if (biome == BiomeIdV6.WastelandFringe && distCore > 420.0f && jungleW < 0.05f)
                {
                    byte wh = distCore > 1800.0f ? (byte)3 : (distCore > 900.0f ? (byte)2 : (byte)1);
                    if (wh > hazard) hazard = wh;
                }
                else if (biome == BiomeIdV6.PolarIcefield)
                {
                    // 标记地热温泉池周边 8m 融雪露岩区 hazard=1 供 Shader 驱动
                    hazard = (byte)math.max((int)hazard, EvalPolarGeothermalHazardCold(in zones, in sortedLocalZones, wx, wz));
                }
                else if (biome == BiomeIdV6.HeatDeathDatacity)
                {
                    hazard = (byte)math.max((int)hazard, 1);
                }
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

            // 6. 层 E：Catmull-Rom 弯曲道路网（乡野双辙小径顺应草原台地起伏零切壕；遇河谷顺坡降为可通行干爽鹅卵石浅滩）
            if (roadBlendMax > 0f)
            {
                float hRoad;
                if (corePadMask >= 0.9999f)
                {
                    // 100% 数学等价剪枝：核心 R12 内 corePadMask==1 恒把 hRoad 归零，跳过 EvaluateRawPlainHeight（3 次 OpenSimplex2S）
                    hRoad = 0.0f;
                }
                else
                {
                    float roadCenterPlainH = EvaluateRawPlainHeight(in planet, planetSeed, bestRoadCenterPt.x, bestRoadCenterPt.y);
                    float roadPrairieLift = 0.52f * meadowW * TerrainV6FastNoise.QuinticSmoothstep(24.0f, 54.0f, distCore);
                    float rawRoadH = roadCenterPlainH + roadPrairieLift;
                    if (rawRoadH > 3.75f)
                    {
                        float exR = rawRoadH - 3.75f;
                        rawRoadH = 3.75f + exR / (1.0f + exR * 3.0f);
                    }
                    hRoad = math.max(rawRoadH, TerrainV6Const.DefaultWaterLevelY + 0.42f);
                    if (riverDepthMax > 0.04f)
                    {
                        // 跨河渡口改用齐水自然湿卵石浅滩（随沙洲微起伏、彻底告别 +0.26m 笔直拦河坝；同时保 >= waterY+0.08m 严守 ShoreShoulder & FgNavSelfCheck 连通）
                        float fordDip = TerrainV6FastNoise.Smoothstep(0.04f, 0.55f, riverDepthMax);
                        float fordMicro = TerrainV6FastNoise.OpenSimplex2S(seed + 547, wx * 0.15f, wz * 0.15f) * 0.04f;
                        float fordH = math.max(h, TerrainV6Const.DefaultWaterLevelY + 0.085f + math.max(0f, fordMicro));
                        hRoad = math.lerp(hRoad, fordH, fordDip);
                    }
                    if (townBlendMax > 0.4f)
                    {
                        hRoad = math.lerp(hRoad, townTargetH, (townBlendMax - 0.4f) * 1.4f);
                    }
                    if (corePadMask > 0f)
                    {
                        hRoad = math.lerp(hRoad, 0.0f, corePadMask);
                    }
                }
                h = math.lerp(h, hRoad, roadBlendMax);

                // 路基微隆 (+0.09m) 与双侧排水肩沟 (-0.16m)；乡野双辙小径（bestRoadHalfW<=2.1）改用 ECO-R11 1.5m 标准双车辙下压 (-0.055m) + 中央草脊微隆 (+0.024m)
                float roadProfileEnv = math.saturate((hRoad - (waterY + 0.48f)) * 2.0f) * (1.0f - townBlendMax) * (1.0f - corePadMask);
                if (roadProfileEnv > 0.01f && bestRoadDist < bestRoadHalfW + 3.6f)
                {
                    float isHighway = bestRoadHalfW > 2.1f ? 1.0f : 0.0f;
                    if (isHighway > 0.5f)
                    {
                        float crown = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(bestRoadHalfW - 0.8f, bestRoadHalfW + 0.5f, bestRoadDist)) * 0.09f;
                        float ditchDist = math.abs(bestRoadDist - (bestRoadHalfW + 1.95f));
                        float ditch = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(0.0f, 1.35f, ditchDist)) * -0.16f;
                        h += (crown + ditch) * roadProfileEnv;
                    }
                    else if (bestRoadDist < eco.RoadHalfGaugeM + math.max(0.10f, eco.RoadRutHalfWidthM) + 0.65f)
                    {
                        float estSlopeDeg = math.degrees(math.atan(math.length(plainGrad)));
                        TerrainEcologyField.EvaluateTwoTrackRoad(
                            seed,
                            new float2(wx, wz),
                            bestRoadDist,
                            estSlopeDeg,
                            0.52f,
                            0f,
                            in eco,
                            out _,
                            out _,
                            out _,
                            out float rutDeltaM);
                        h += rutDeltaM * roadProfileEnv;
                    }
                }
                if (onFlattenOrRoad && hazard > 1) hazard = 1;
                // 临河道路角点高度守卫：严格高于 waterY + 0.05f 门禁线（留 0.08m 齐水湿滩余量，既保 floodedAdjWalkable == 0 又不形成高耸拦河硬坝）
                if (bestRoadDist <= bestRoadHalfW + 1.50f && h < waterY + 0.08f)
                {
                    h = waterY + 0.08f;
                }
            }

            // 7. 层 F：外围战场炮弹坑群（开局草原/归还谷地视野彻底清零炮弹坑与人工梯田波纹，保持舒展连绵的自然大草坡）
            if (distCore > 125.0f && landMask > 0.85f && !isOcean && roadBlendMax < 0.08f && townBlendMax < 0.12f && padBlendMax < 0.10f &&
                naturalLakeDepth <= 0f && lakeZoneDepthMax <= 0f && riverDepthMax <= 0f && h > waterY + 0.45f && hillH < 2.2f)
            {
                float craterPrairieClear = (1.0f - TerrainV6FastNoise.Smoothstep(0.05f, 0.28f, meadowW))
                                           * TerrainV6FastNoise.Smoothstep(125.0f, 175.0f, distCore);
                if (craterPrairieClear > 0.01f)
                {
                    float craterDelta = EvaluateShellCrater(seed, wx, wz, out _, out _);
                    if (math.abs(craterDelta) > 1e-4f)
                    {
                        float craterEnv = craterPrairieClear
                                          * (1.0f - TerrainV6FastNoise.Smoothstep(0.02f, 0.08f, roadBlendMax));
                        h += craterDelta * craterEnv;
                    }
                }
            }

            // 运行时生态覆写（如第三幕白潮激活 BiomeId=5，严守 FGR-GEN-041 生成期绝不产出 5；零 ref 参数）
            if (runtimeOverrides.IsCreated && runtimeOverrides.Length > 0)
            {
                float4 ro = ApplyRuntimeBiomeOverridesCold(in runtimeOverrides, wx, wz, h, waterY, roadBlendMax, corePadMask, padBlendMax, biome);
                h = ro.x;
                biome = (byte)ro.y;
            }

            outRoadMask = roadMaskMax;
            outRoadTangent = tanWeightSum > 1e-5f ? math.normalizesafe(tanAccum, new float2(0f, 1f)) : new float2(0f, 1f);
            outFlatPadMask = math.max(corePadMask, padBlendMax);
            outBiome = biome;
            outHazard = hazard;
            outIsOcean = (byte)(isOcean ? 1 : 0);
            outJungleW = jungleW;
            // Phase 3 视觉地表一致性修复：物理高度 h 用 meadowW 零改动（严保老自检零回归），
            // 仅对 ReturnValley 输出连贯河谷草坡基底，彻底消灭归还河谷（如 (-57,-122)）绿草底下透出浅白荒漠沙砾的割裂！
            float visualMeadowW = meadowW;
            if (planet.HasOcean != 0 && biome == BiomeIdV6.ReturnValley && visualMeadowW < 0.96f)
            {
                float outerDesertFade = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(175.0f, 205.0f, distCore);
                float rvUpperBound = (1.0f - suppressLush) * (1.0f - jungleW) * landMask * outerDesertFade;
                // 100% 数学等价上界剪枝：候选值最大为 rvUpperBound * 0.96f，若不大于现有 visualMeadowW 则整段零调用
                if (rvUpperBound > 0.005f && rvUpperBound * 0.96f > visualMeadowW)
                {
                    // ECO-R17 消除开局核心周围正圆草甸秃环：仅视觉 visualMeadowW 采用域扭曲柔和边界，不动高度场 corePadMask / plainH
                    float coreVisSuppress = 0f;
                    if (distCore < 24.0f)
                    {
                        float coreVisWarp = TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x434F5245, wx * 0.14f, wz * 0.14f) * 4.5f
                                          + TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x43525032, wx * 0.31f + 9.3f, wz * 0.31f - 5.1f) * 2.2f;
                        coreVisSuppress = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(6.0f, 16.5f, distCore + coreVisWarp);
                    }
                    float returnValleyBase = rvUpperBound * (1.0f - coreVisSuppress * 0.85f);
                    if (returnValleyBase > 0.005f && returnValleyBase * 0.96f > visualMeadowW)
                    {
                        float organicValleyNoise = TerrainV6FastNoise.OpenSimplex2S(seed ^ 0x56414C4C, wx * 0.032f, wz * 0.032f) * 0.5f + 0.5f;
                        visualMeadowW = math.max(visualMeadowW, returnValleyBase * math.lerp(0.76f, 0.96f, organicValleyNoise));
                    }
                }
            }
            outMeadowW = visualMeadowW;
            outMountainBelt01 = mountainBelt01;
            return h;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float ApplySedimentLakeIslandsCold(
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            float wx,
            float wz,
            float waterY,
            float targetBasin,
            float sedimentLakeW,
            float roadBlendMax,
            float padBlendMax)
        {
            float bestW = 0f;
            float2 lakeCenter = float2.zero;
            float lakeRadius = 90f;
            uint lakeSeed = 0u;
            for (int k = 0; k < sortedLocalZones.Length; k++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[k]];
                if (z.Kind != MacroZoneKind.LakeBasin) continue;
                float dx = wx - z.Ax;
                float dz = wz - z.Ay;
                float d = math.sqrt(dx * dx + dz * dz);
                float r = math.max(20.0f, z.Radius);
                float w = 1.0f - math.saturate(d / (r + 24.0f));
                if (w > bestW)
                {
                    bestW = w;
                    lakeCenter = new float2(z.Ax, z.Ay);
                    lakeRadius = r;
                    lakeSeed = z.SubSeed;
                }
            }
            if (bestW <= 0f) return targetBasin;

            float ldx = wx - lakeCenter.x;
            float ldz = wz - lakeCenter.y;
            float lDistSq = ldx * ldx + ldz * ldz;
            float maxR = lakeRadius * 0.90f;
            if (lDistSq <= 484.0f || lDistSq >= maxR * maxR) return targetBasin;

            float invDist = math.rsqrt(lDistSq);
            float lDist = lDistSq * invDist;
            float ux = ldx * invDist;
            float uz = ldz * invDist;
            // 无 atan2 切比雪夫角谐波（sin2/cos2/sin3/cos3）
            float s2 = 2.0f * ux * uz;
            float c2 = ux * ux - uz * uz;
            float s3 = 3.0f * ux * ux * uz - uz * uz * uz;
            float c3 = ux * ux * ux - 3.0f * ux * uz * uz;
            math.sincos((lakeSeed & 0xFFu) * (Tau / 256.0f), out float sp, out float cp);
            float arcR = lakeRadius * 0.56f + (s2 * cp + c2 * sp) * 13.0f + (c3 * cp + s3 * sp) * 6.5f;
            float dArc = math.abs(lDist - arcR);
            if (dArc >= 10.5f) return targetBasin;

            float isletN = FastHummockValueNoise(unchecked((int)(lakeSeed ^ 0x49534C44u)), wx * 0.044f, wz * 0.044f);
            float isletBreak = TerrainV6FastNoise.Smoothstep(0.02f, 0.46f, isletN);
            float innerClear = TerrainV6FastNoise.Smoothstep(22.0f, 31.0f, lDist);
            float outerClear = 1.0f - TerrainV6FastNoise.Smoothstep(lakeRadius * 0.74f, maxR, lDist);
            float islandMask = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.2f, 9.5f, dArc))
                               * isletBreak * innerClear * outerClear * sedimentLakeW
                               * (1.0f - roadBlendMax) * (1.0f - padBlendMax);
            float resH = targetBasin;
            if (islandMask > 0.01f)
            {
                float peakAdd = math.saturate((isletN - 0.02f) * 1.35f) * 0.68f;
                resH = math.lerp(resH, waterY + 0.36f + peakAdd, islandMask);
            }

            // 03 澄净领地（ref_04）：湖盆浅滩 3~5 级同心扭曲钙华梯田池（池唇微微抬高，池内蓄浅翡翠卤水）
            if (lDist > lakeRadius * 0.38f && lDist < lakeRadius * 0.90f && roadBlendMax < 0.05f && padBlendMax < 0.05f)
            {
                float travWarp = FastHummockValueNoise(unchecked((int)(lakeSeed ^ 0x54524156u)), wx * 0.075f, wz * 0.075f) * 5.2f;
                float ringPos = (lDist + travWarp) * (1.0f / 8.5f);
                float ringIdx = math.floor(ringPos);
                float ringFrac = ringPos - ringIdx;
                // 池唇 0.80..0.98 抬起成雪白碳酸钙台阶，池内 0.05..0.78 微凹蓄水
                float lip = TerrainV6FastNoise.Smoothstep(0.76f, 0.92f, ringFrac) * (1.0f - TerrainV6FastNoise.Smoothstep(0.92f, 1.0f, ringFrac));
                float stepElev = math.lerp(waterY - 0.24f, waterY + 0.42f, math.saturate((ringIdx - 4.0f) * 0.16f));
                float travH = stepElev + lip * 0.32f;
                float travW = TerrainV6FastNoise.Smoothstep(lakeRadius * 0.38f, lakeRadius * 0.50f, lDist)
                              * (1.0f - TerrainV6FastNoise.Smoothstep(lakeRadius * 0.78f, lakeRadius * 0.90f, lDist))
                              * sedimentLakeW * 0.72f;
                resH = math.lerp(resH, travH, travW);
            }
            return resH;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static byte EvalPolarGeothermalHazardCold(
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            float wx,
            float wz)
        {
            for (int k = 0; k < sortedLocalZones.Length; k++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[k]];
                if (z.Kind != MacroZoneKind.NaturalBiomePatch || z.BiomeId != BiomeIdV6.PolarIcefield) continue;
                math.sincos((z.SubSeed & 0xFFu) * (3.14159265f / 256.0f), out float sa, out float ca);
                float dx = wx - z.Ax;
                float dz = wz - z.Ay;
                float rx = dx * ca - dz * sa;
                float rz = dx * sa + dz * ca;
                float gx = rx - 6.0f;
                float gz = rz - 30.0f;
                float gdSq = gx * gx + gz * gz;
                if (gdSq <= 34.0f * 34.0f)
                {
                    return (byte)(gdSq <= 22.0f * 22.0f ? 2 : 1);
                }
            }
            return 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float EvalVoronoiEdgeDist3x3(float px, float pz, int seed)
        {
            int ix = (int)math.floor(px);
            int iz = (int)math.floor(pz);
            float d1 = 9e9f;
            float d2 = 9e9f;
            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int cx = ix + dx;
                    int cz = iz + dz;
                    uint h = TerrainV6Math.Hash(unchecked((uint)cx), unchecked((uint)cz), 0x564F5233u, unchecked((uint)seed));
                    float ox = (h & 0xFFu) * (1.0f / 255.0f);
                    float oz = ((h >> 8) & 0xFFu) * (1.0f / 255.0f);
                    float fx = (cx + ox) - px;
                    float fz = (cz + oz) - pz;
                    float distSq = fx * fx + fz * fz;
                    if (distSq < d1) { d2 = d1; d1 = distSq; }
                    else if (distSq < d2) { d2 = distSq; }
                }
            }
            return math.sqrt(d2) - math.sqrt(d1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float ApplyNonPrairieBiomeSculptCold(
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            float2 warp,
            float wx,
            float wz,
            float h,
            float waterY,
            float distCore,
            float meadowW,
            float jungleW,
            byte biome,
            float corePadMask,
            float roadBlendMax,
            float padBlendMax,
            float townBlendMax,
            int seed)
        {
            float npProtect = math.saturate(math.max(corePadMask, math.max(roadBlendMax, math.max(padBlendMax, townBlendMax))));
            float npEnv = (1.0f - npProtect) * (1.0f - TerrainV6FastNoise.Smoothstep(0.01f, 0.05f, meadowW));
            if (npEnv <= 0.01f) return h;

            float shatteredCityW = 0f;
            float2 shatteredCityCenter = float2.zero;
            uint shatteredCitySeed = 0u;
            float foundryOutpostW = 0f;
            float foundryOutpostRadius = 280f;
            float2 foundryOutpostCenter = float2.zero;
            uint foundryOutpostSeed = 0u;
            float heatDeathW = 0f;
            float heatDeathRadius = 320f;
            float2 heatDeathCenter = float2.zero;
            uint heatDeathSeed = 0u;
            float polarW = 0f;
            float2 polarCenter = float2.zero;
            float polarRadius = 150f;
            uint polarSeed = 0u;
            float redRockW = 0f;
            float2 redRockCenter = float2.zero;
            float redRockRadius = 150f;
            uint redRockSeed = 0u;
            float junglePatchW = 0f;
            float2 junglePatchCenter = float2.zero;
            float junglePatchRadius = 140f;

            for (int k = 0; k < sortedLocalZones.Length; k++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[k]];
                if (z.Kind == MacroZoneKind.NaturalBiomePatch)
                {
                    if (z.BiomeId == BiomeIdV6.PolarIcefield)
                    {
                        float pd = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float pw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 18.0f, z.OuterRadius + 6.0f, pd);
                        if (pw > polarW)
                        {
                            polarW = pw;
                            polarCenter = new float2(z.Ax, z.Ay);
                            polarRadius = math.max(60.0f, z.Radius);
                            polarSeed = z.SubSeed;
                        }
                    }
                    else if (z.BiomeId == BiomeIdV6.RedRockDesert)
                    {
                        float rd = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float rw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 18.0f, z.OuterRadius + 6.0f, rd);
                        if (rw > redRockW)
                        {
                            redRockW = rw;
                            redRockCenter = new float2(z.Ax, z.Ay);
                            redRockRadius = math.max(60.0f, z.Radius);
                            redRockSeed = z.SubSeed;
                        }
                    }
                    else if (z.BiomeId == BiomeIdV6.OvergrownJungle)
                    {
                        float jd = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                        float jw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 18.0f, z.OuterRadius + 6.0f, jd);
                        if (jw > junglePatchW)
                        {
                            junglePatchW = jw;
                            junglePatchCenter = new float2(z.Ax, z.Ay);
                            junglePatchRadius = math.max(50.0f, z.Radius);
                        }
                    }
                    continue;
                }
                if (z.Kind != MacroZoneKind.Territory) continue;
                float d = math.length(new float2(warp.x - z.Ax, warp.y - z.Ay));
                float tw = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(z.Radius - 22.0f, z.Radius + 8.0f, d);
                if (tw <= 0.01f) continue;
                if (z.BiomeId == BiomeIdV6.ShatteredCity && tw > shatteredCityW)
                {
                    shatteredCityW = tw;
                    shatteredCityCenter = new float2(z.Ax, z.Ay);
                    shatteredCitySeed = z.SubSeed;
                }
                else if (z.BiomeId == BiomeIdV6.FoundryOutpost && tw > foundryOutpostW)
                {
                    foundryOutpostW = tw;
                    foundryOutpostCenter = new float2(z.Ax, z.Ay);
                    foundryOutpostRadius = math.max(40.0f, z.Radius);
                    foundryOutpostSeed = z.SubSeed;
                }
                else if (z.BiomeId == BiomeIdV6.HeatDeathDatacity && tw > heatDeathW)
                {
                    heatDeathW = tw;
                    heatDeathCenter = new float2(z.Ax, z.Ay);
                    heatDeathRadius = math.max(40.0f, z.Radius);
                    heatDeathSeed = z.SubSeed;
                }
            }

            if (shatteredCityW > 0.01f)
            {
                math.sincos((shatteredCitySeed & 0xFFu) * (3.14159265f / 256.0f), out float sa, out float ca);
                float dxC = wx - shatteredCityCenter.x;
                float dzC = wz - shatteredCityCenter.y;
                float rx = dxC * ca - dzC * sa;
                float rz = dxC * sa + dzC * ca;
                const float cityPeriod = 32.0f;
                float u = rx - math.floor(rx / cityPeriod) * cityPeriod;
                float v = rz - math.floor(rz / cityPeriod) * cityPeriod;
                float dMainU = math.min(u, cityPeriod - u);
                float dMainV = math.min(v, cityPeriod - v);
                float dAlleyU = math.abs(u - 18.0f);
                float dAlleyV = math.abs(v - 18.0f);
                float mainStreetM = math.max(1.0f - TerrainV6FastNoise.Smoothstep(3.2f, 4.6f, dMainU),
                                             1.0f - TerrainV6FastNoise.Smoothstep(3.2f, 4.6f, dMainV));
                float alleyM = math.max(1.0f - TerrainV6FastNoise.Smoothstep(1.6f, 2.5f, dAlleyU),
                                        1.0f - TerrainV6FastNoise.Smoothstep(1.6f, 2.5f, dAlleyV));
                float streetM = math.max(mainStreetM, alleyM * 0.72f);
                float fractureNoise = FastHummockValueNoise(unchecked((int)(shatteredCitySeed ^ 0x43495459u)), wx * 0.06f, wz * 0.06f);

                // 01 静默领地（ref_02）：城镇/街区外围暗页岩缓丘 + 多股分叉辫状冷雾浅溪网（绝不淹没主街/城块）
                float cityDist = math.sqrt(dxC * dxC + dzC * dzC);
                float targetCityH = math.lerp(math.max(waterY + 0.58f, math.min(h, 3.6f) - 0.14f),
                                              math.max(waterY + 0.55f, h - 0.30f + fractureNoise * 0.06f),
                                              streetM);
                if (cityDist > 85.0f && streetM < 0.05f)
                {
                    float shaleRidge = FastHummockValueNoise(unchecked((int)(shatteredCitySeed ^ 0x5348414Cu)), rx * 0.022f, rz * 0.022f);
                    float cWarp = FastHummockValueNoise(unchecked((int)(shatteredCitySeed ^ 0x4352454Bu)), rx * 0.032f, rz * 0.032f) * 14.0f;
                    float creek1 = math.abs((rz + cWarp) - math.floor((rz + cWarp) / 68.0f) * 68.0f - 34.0f);
                    float creek2 = math.abs((rx - cWarp * 0.7f) - math.floor((rx - cWarp * 0.7f) / 86.0f) * 86.0f - 43.0f);
                    float creekMask = math.max(1.0f - TerrainV6FastNoise.Smoothstep(1.8f, 5.2f, creek1),
                                               1.0f - TerrainV6FastNoise.Smoothstep(1.4f, 4.0f, creek2));
                    float shaleH = math.max(waterY + 0.35f, 2.2f + shaleRidge * 2.4f);
                    float creekFloor = waterY - 0.18f + math.abs(fractureNoise) * 0.08f;
                    float outerW = TerrainV6FastNoise.Smoothstep(85.0f, 118.0f, cityDist);
                    targetCityH = math.lerp(targetCityH, math.lerp(shaleH, creekFloor, creekMask), outerW * 0.86f);
                }
                float cityBlend = shatteredCityW * npEnv * (0.55f + 0.30f * math.max(streetM, (1.0f - streetM) * 0.4f));
                h = math.lerp(h, targetCityH, math.saturate(cityBlend));
            }
            else if (foundryOutpostW > 0.01f)
            {
                // 02 铸造领地：尖锐黑火山渣脊丘 + 窄曲折谷底氧化铁浅溪 + 清晰 2m 工业梯田 + 外围浅防线壕沟
                float fBase = math.lerp(h, math.clamp(h, 1.0f, 6.8f), 0.32f);
                const float stepH = 2.0f;
                float tf = fBase / stepH;
                float ti = math.floor(tf);
                float rampT = TerrainV6FastNoise.Smoothstep(0.62f, 0.96f, tf - ti);
                float terracedH = math.max(waterY + 0.62f, (ti + rampT) * stepH);

                float fdx = wx - foundryOutpostCenter.x;
                float fdz = wz - foundryOutpostCenter.y;
                float fDistSq = fdx * fdx + fdz * fdz;
                float invFD = math.rsqrt(fDistSq + 1e-4f);
                float fDist = fDistSq * invFD;

                // 火山渣锐利山脊与窄铁锈浅溪
                float slagRidge = 1.0f - math.abs(FastHummockValueNoise(unchecked((int)(foundryOutpostSeed ^ 0x564F4C43u)), wx * 0.028f, wz * 0.028f));
                float rustWarp = FastHummockValueNoise(unchecked((int)(foundryOutpostSeed ^ 0x52555354u)), wx * 0.019f, wz * 0.019f) * 18.0f;
                float rustCreekDist = math.abs((fdx * 0.72f + fdz * 0.69f + rustWarp) - math.floor((fdx * 0.72f + fdz * 0.69f + rustWarp) / 92.0f) * 92.0f - 46.0f);
                float rustCreekM = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.2f, 6.2f, rustCreekDist);
                float slagHeight = terracedH + slagRidge * slagRidge * 2.1f * (1.0f - rustCreekM);
                slagHeight = math.lerp(slagHeight, waterY - 0.16f, rustCreekM * 0.92f);

                float trenchW = 0f;
                float b1 = math.abs(fDist - foundryOutpostRadius * 0.66f);
                float b2 = math.abs(fDist - foundryOutpostRadius * 0.82f);
                if (b1 < 4.6f || b2 < 4.6f)
                {
                    float ux = fdx * invFD;
                    float uz = fdz * invFD;
                    float sin3 = 3.0f * ux * ux * uz - uz * uz * uz;
                    float cos3 = ux * ux * ux - 3.0f * ux * uz * uz;
                    math.sincos((foundryOutpostSeed & 0xFFu) * (Tau / 256.0f), out float fsp, out float fcp);
                    float gapWave = math.abs(sin3 * fcp + cos3 * fsp);
                    float trenchCorridorClear = TerrainV6FastNoise.Smoothstep(0.24f, 0.48f, gapWave);
                    float trenchBand1 = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.6f, 4.6f, b1);
                    float trenchBand2 = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.6f, 4.6f, b2);
                    trenchW = math.max(trenchBand1, trenchBand2 * 0.85f) * trenchCorridorClear;
                }

                float targetFoundryH = math.max(waterY - 0.22f, slagHeight - trenchW * 0.82f);
                h = math.lerp(h, targetFoundryH, foundryOutpostW * npEnv * 0.86f);
            }
            else if (heatDeathW > 0.01f)
            {
                // 04 超频领地（ref_08）：漆黑绳状凝固熔岩原 + Voronoi 晶胞边界深切 2~3.2m 熔岩裂隙 + 六边形量化玄武岩阶梯台地
                math.sincos((heatDeathSeed & 0xFFu) * (3.14159265f / 256.0f), out float hsa, out float hca);
                float hdx = wx - heatDeathCenter.x;
                float hdz = wz - heatDeathCenter.y;
                float hDistSq = hdx * hdx + hdz * hdz;
                float rx = hdx * hca - hdz * hsa;
                float rz = hdx * hsa + hdz * hca;

                // 量化玄武岩六棱柱阶梯台地（近似六边形蜂窝高度量化）
                float qx = rx * (1.0f / 6.4f);
                float qz = rz * (1.0f / 5.54f);
                float rowI = math.floor(qz);
                float colI = math.floor(qx + (math.frac(rowI * 0.5f) > 0.25f ? 0.5f : 0.0f));
                float cellN = FastHummockValueNoise(unchecked((int)(heatDeathSeed ^ 0x48455831u)), colI * 0.37f, rowI * 0.37f);
                float plateauBase = 1.6f + math.floor(math.saturate(cellN * 0.5f + 0.5f) * 3.5f) * 1.15f;

                // Voronoi 晶胞边界深切熔岩裂隙（宽 ~2.6m，深 2.2~3.2m）
                float edgeDist = EvalVoronoiEdgeDist3x3(wx * (1.0f / 32.0f), wz * (1.0f / 32.0f), unchecked((int)(heatDeathSeed ^ 0x4C415641u)));
                float fissureM = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(0.03f, 0.11f, edgeDist);
                // 保留每 48m 一条横向可通行冷却桥
                float xMod = rx - math.floor(rx / 48.0f) * 48.0f;
                float bridgeDist = math.min(xMod, 48.0f - xMod);
                float bridgeClear = TerrainV6FastNoise.Smoothstep(4.5f, 7.0f, bridgeDist);
                float targetHeatH = math.lerp(plateauBase, math.max(waterY + 0.15f, plateauBase - 2.65f), fissureM * bridgeClear);

                // 规则平行散热沟槽（供六足 LowCliff 攀爬）
                float zMod = rz - math.floor(rz / 26.0f) * 26.0f;
                float absZ = math.abs(zMod - 13.0f);
                if (absZ < 3.45f)
                {
                    float trenchMask = (1.0f - TerrainV6FastNoise.QuinticSmoothstep(2.55f, 3.45f, absZ)) * bridgeClear;
                    targetHeatH -= trenchMask * 0.92f;
                }

                // 局部地热/冷却彩池低洼槽（低于 waterY）
                float poolLimitR = heatDeathRadius * 0.88f;
                if (hDistSq < poolLimitR * poolLimitR)
                {
                    float poolN = FastHummockValueNoise(unchecked((int)(heatDeathSeed ^ 0x434F4F4Cu)), rx * (1.0f / 54.0f), rz * (1.0f / 54.0f));
                    if (poolN > 0.24f)
                    {
                        float hDist = math.sqrt(hDistSq);
                        float poolMask = TerrainV6FastNoise.QuinticSmoothstep(0.24f, 0.44f, poolN)
                                         * (1.0f - TerrainV6FastNoise.Smoothstep(heatDeathRadius * 0.72f, poolLimitR, hDist));
                        targetHeatH = math.lerp(targetHeatH, waterY - 0.76f, poolMask);
                    }
                }

                h = math.lerp(h, targetHeatH, heatDeathW * npEnv * 0.92f);
            }
            else if (polarW > 0.01f)
            {
                // 06 极地冰原（ref_06）：风蚀雪脊 + 贯穿中心深邃锯齿冰川裂谷（宽 16m 深 8m）+ 裂谷旁 3~4 级地热硫磺温泉彩池
                math.sincos((polarSeed & 0xFFu) * (3.14159265f / 256.0f), out float psa, out float pca);
                float pdx = wx - polarCenter.x;
                float pdz = wz - polarCenter.y;
                float rx = pdx * pca - pdz * psa;
                float rz = pdx * psa + pdz * pca;

                float snowRidge = FastHummockValueNoise(unchecked((int)(polarSeed ^ 0x534E4F57u)), rx * 0.025f, rz * 0.055f) * 1.4f
                                + FastHummockValueNoise(unchecked((int)(polarSeed ^ 0x534E4F32u)), rx * 0.08f, rz * 0.08f) * 0.45f;
                float plateauY = 4.2f + snowRidge;

                // 跨裂谷断桥高程平台（rx in [-10..10] 保持平整）
                float bridgeFlat = 1.0f - TerrainV6FastNoise.Smoothstep(6.0f, 16.0f, math.abs(rx));
                plateauY = math.lerp(plateauY, 4.4f, bridgeFlat * 0.85f);

                // 贯穿中心锯齿状冰川主裂谷（宽 16m，深 8m 陡壁）
                float riftWarp = FastHummockValueNoise(unchecked((int)(polarSeed ^ 0x52494654u)), rx * 0.035f, 0.7f) * 7.5f
                               + FastHummockValueNoise(unchecked((int)(polarSeed ^ 0x52494632u)), rx * 0.11f, 2.3f) * 2.2f;
                float dRift = math.abs(rz - riftWarp);
                float riftCarve = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(6.2f, 9.6f, dRift);
                float riftEndFade = 1.0f - TerrainV6FastNoise.Smoothstep(polarRadius * 0.75f, polarRadius, math.abs(rx));
                float polarTargetH = math.lerp(plateauY, waterY - 1.25f, riftCarve * riftEndFade);

                // 裂谷旁偏移 (rx=6, rz=30) 挖出同心弧形 3~4 级地热硫磺温泉阶梯池
                float gx = rx - 6.0f;
                float gz = rz - 30.0f;
                float gDist = math.sqrt(gx * gx + gz * gz);
                if (gDist < 26.0f)
                {
                    float gWarp = FastHummockValueNoise(unchecked((int)(polarSeed ^ 0x47454F54u)), rx * 0.08f, rz * 0.08f) * 3.0f;
                    float gd = math.max(0f, gDist + gWarp);
                    float tierF = gd * (1.0f / 6.2f);
                    float tierI = math.floor(tierF);
                    float tierFrac = tierF - tierI;
                    float lip = TerrainV6FastNoise.Smoothstep(0.75f, 0.90f, tierFrac) * (1.0f - TerrainV6FastNoise.Smoothstep(0.90f, 1.0f, tierFrac));
                    float poolY = waterY - 0.30f + tierI * 0.42f + lip * 0.32f;
                    float geoBlend = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(18.0f, 26.0f, gDist);
                    polarTargetH = math.lerp(polarTargetH, poolY, geoBlend);
                }

                h = math.lerp(h, polarTargetH, polarW * npEnv * 0.95f);
            }
            else if (redRockW > 0.01f)
            {
                // 08 风蚀红岩荒漠（ref_05）：双侧阶梯红砂岩雅丹断崖 + 45°迎风缓背风陡新月沙丘 + 宽 16m 零明水干涸辫状河床
                math.sincos((redRockSeed & 0xFFu) * (3.14159265f / 256.0f), out float rsa, out float rca);
                float rdx = wx - redRockCenter.x;
                float rdz = wz - redRockCenter.y;
                float rx = rdx * rca - rdz * rsa;
                float rz = rdx * rsa + rdz * rca;

                float canyonWarp = FastHummockValueNoise(unchecked((int)(redRockSeed ^ 0x43414E59u)), rx * 0.018f, 1.3f) * 16.0f;
                float dAxis = math.abs(rz - canyonWarp);
                float floorY = waterY + 1.95f;

                // 宽 16m 下凹干涸辫状河床（严格 >= waterY + 0.65f -> 零明水！）
                float bedCarve = 1.0f - TerrainV6FastNoise.QuinticSmoothstep(6.0f, 10.5f, dAxis);
                float bedH = math.lerp(floorY, waterY + 0.85f, bedCarve);

                // 双侧阶梯量化水平层理红砂岩雅丹断崖
                float cliffNoise = FastHummockValueNoise(unchecked((int)(redRockSeed ^ 0x59414441u)), rx * 0.025f, rz * 0.025f) * 4.5f;
                float canyonEdge = 24.0f + cliffNoise;
                float mesaRise = TerrainV6FastNoise.Smoothstep(canyonEdge, canyonEdge + 12.0f, dAxis);
                float mesaRaw = mesaRise * 9.5f;
                const float rockStep = 2.6f;
                float mtf = mesaRaw / rockStep;
                float mti = math.floor(mtf);
                float mesaQuant = (mti + TerrainV6FastNoise.Smoothstep(0.66f, 0.90f, mtf - mti)) * rockStep;
                float canyonTargetH = bedH + mesaQuant;

                // 45° 迎风缓背风陡丝滑新月风积沙丘（仅峡谷平地，向河床与崖脚平滑归 0）
                float duneMask = TerrainV6FastNoise.Smoothstep(10.0f, 16.0f, dAxis)
                                 * (1.0f - TerrainV6FastNoise.Smoothstep(canyonEdge - 6.0f, canyonEdge + 1.0f, dAxis));
                if (duneMask > 0.01f)
                {
                    float u45 = (wx * 0.7071f + wz * 0.7071f) * (1.0f / 26.0f);
                    float v45 = (-wx * 0.7071f + wz * 0.7071f) * (1.0f / 58.0f);
                    float arc = FastHummockValueNoise(unchecked((int)(redRockSeed ^ 0x44554E45u)), v45, 0.5f) * 0.75f;
                    float frac = math.frac(u45 + arc);
                    // 迎风缓坡 [0..0.72]，背风陡落滑坡 [0.72..1.0]
                    float duneProfile = frac < 0.72f ? (frac / 0.72f) : (1.0f - (frac - 0.72f) / 0.28f);
                    duneProfile = duneProfile * duneProfile * (3.0f - 2.0f * duneProfile);
                    canyonTargetH += duneProfile * 1.95f * duneMask;
                }

                h = math.lerp(h, math.max(waterY + 0.65f, canyonTargetH), redRockW * npEnv * 0.94f);
            }

            if (biome == BiomeIdV6.WastelandFringe && distCore > 205.0f && jungleW < 0.05f)
            {
                float windN = FastHummockValueNoise(seed ^ 0x57494E44, (wx * 0.82f + wz * 0.57f) * 0.045f, (-wx * 0.57f + wz * 0.82f) * 0.014f);
                float washN = 1.0f - math.sqrt(windN * windN + 0.025f);
                float gully = math.max(0f, washN - 0.56f) * 1.65f;
                float ht = h * (1.0f / 1.85f);
                float ti = math.floor(ht);
                float terraceW = (ti + TerrainV6FastNoise.Smoothstep(0.65f, 0.97f, ht - ti)) * 1.85f;
                float fringeTarget = math.max(waterY + 0.52f, math.lerp(h, terraceW, 0.34f) - gully * 0.68f);
                float fringeFade = TerrainV6FastNoise.Smoothstep(205.0f, 260.0f, distCore)
                                   * (1.0f - TerrainV6FastNoise.Smoothstep(0.01f, 0.05f, jungleW));
                h = math.lerp(h, fringeTarget, fringeFade * npEnv * 0.68f);
            }

            if (jungleW > 0.05f)
            {
                float dampN = FastHummockValueNoise(seed ^ 0x4A554E47, wx * (1.0f / 24.0f), wz * (1.0f / 24.0f));
                float hollow = dampN < -0.10f ? -TerrainV6FastNoise.Smoothstep(-0.10f, -0.75f, dampN) * 0.42f : dampN * 0.16f;
                float jBlend = TerrainV6FastNoise.Smoothstep(0.05f, 0.35f, jungleW) * npEnv;
                float jH = math.max(waterY + 0.12f, h + hollow * jBlend);
                // 07 吞噬丛林（§6.5 最新修订）：核心可通行区平坦开阔 0.2m 浅水漫滩湿地，外缘切出阶梯石灰岩崖/天坑落差
                if (junglePatchW > 0.01f)
                {
                    float jdx = wx - junglePatchCenter.x;
                    float jdz = wz - junglePatchCenter.y;
                    float jDist = math.sqrt(jdx * jdx + jdz * jdz);
                    float rNorm = jDist / junglePatchRadius;
                    if (rNorm < 0.72f)
                    {
                        float wetY = waterY + math.lerp(-0.18f, 0.18f, dampN * 0.5f + 0.5f);
                        float flatWetW = (1.0f - TerrainV6FastNoise.Smoothstep(0.55f, 0.72f, rNorm)) * junglePatchW * 0.65f;
                        jH = math.lerp(jH, wetY, flatWetW);
                    }
                    else
                    {
                        float rimRise = TerrainV6FastNoise.Smoothstep(0.72f, 0.88f, rNorm) * 5.2f;
                        float stepRim = (math.floor(rimRise / 1.8f) + TerrainV6FastNoise.Smoothstep(0.60f, 0.92f, math.frac(rimRise / 1.8f))) * 1.8f;
                        jH += stepRim * junglePatchW * 0.75f;
                    }
                }
                h = jH;
            }

            return h;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static float4 ApplyRuntimeBiomeOverridesCold(
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float wx,
            float wz,
            float h,
            float waterY,
            float roadBlendMax,
            float corePadMask,
            float padBlendMax,
            byte biome)
        {
            for (int r = 0; r < runtimeOverrides.Length; r++)
            {
                BiomeOverrideZone ov = runtimeOverrides[r];
                if (ov.Active == 0) continue;
                float dx = wx - ov.CenterX;
                float dz = wz - ov.CenterY;
                float distSq = dx * dx + dz * dz;
                float radSq = (float)ov.Radius * ov.Radius;
                if (distSq <= radSq)
                {
                    biome = ov.BiomeId;
                    if (ov.BiomeId == BiomeIdV6.WhiteTideBeachhead && h > waterY - 0.30f &&
                        roadBlendMax < 0.12f && corePadMask < 0.12f && padBlendMax < 0.12f)
                    {
                        // 05 白潮滩头（ref_09）：阶梯化喀斯特溶蚀灰岩缓丘（2~3 层水平石台 + 锯齿裂缘 + 清冷浅溶坑）
                        float dWt = math.sqrt(distSq);
                        float edgeT = 1.0f - TerrainV6FastNoise.Smoothstep(ov.Radius * 0.72f, ov.Radius, dWt);
                        float karstN = FastHummockValueNoise(0x57484954, wx * 0.028f, wz * 0.028f) * 2.4f
                                     + FastHummockValueNoise(0x57483232, wx * 0.09f, wz * 0.09f) * 0.55f;
                        float shelfRaw = math.clamp(2.4f + karstN, 0.4f, 5.2f);
                        const float kStep = 1.5f;
                        float ktf = shelfRaw / kStep;
                        float kti = math.floor(ktf);
                        float shelfY = (kti + TerrainV6FastNoise.Smoothstep(0.68f, 0.90f, ktf - kti)) * kStep;
                        // 锯齿裂缘与清冷浅水溶坑
                        float pitN = FastHummockValueNoise(0x50495453, wx * 0.052f, wz * 0.052f);
                        if (pitN < -0.34f)
                        {
                            float pitM = TerrainV6FastNoise.Smoothstep(-0.34f, -0.58f, pitN);
                            shelfY = math.lerp(shelfY, waterY - 0.22f, pitM);
                        }
                        h = math.lerp(h, shelfY, 0.78f * edgeT);
                    }
                }
            }
            return new float4(h, biome, 0f, 0f);
        }

        private static float EvaluateOceanBlend(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            in MacroZoneV6 oceanZone,
            float wx,
            float wz,
            float2 warp,
            float distCore,
            out float outHeadland01)
        {
            outHeadland01 = 0f;
            // 100% 等价热路径早退：|coastWave| <= 55.3m、beachSpan <= 28m，distCore < Radius - 88m 必为纯内陆 0
            if (distCore < oceanZone.Radius - 88.0f) return 0f;

            int iSeed = unchecked((int)planetSeed);
            float oceanMid = (float)oceanZone.SubSeed;
            float halfSpan = math.max(20.0f, oceanZone.OuterRadius * 0.5f);
            float angWarp = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x414E4757, wx * (1.0f / 160.0f), wz * (1.0f / 160.0f)) * 7.5f;
            float angDeg = math.degrees(math.atan2(warp.y - planet.CoreY, warp.x - planet.CoreX)) + angWarp;
            if (angDeg < 0f) angDeg += 360.0f;
            float diff = math.abs((angDeg - oceanMid + 540.0f) % 360.0f - 180.0f);
            float angMask = 1.0f - TerrainV6FastNoise.Smoothstep(halfSpan - 10.0f, halfSpan + 10.0f, diff);
            if (angMask <= 0f) return 0f;

            // 远海深水区 (distCore > Radius + 88m) 必满足 distMask == 1，跳过三频海岸线噪声
            if (distCore > oceanZone.Radius + 88.0f) return angMask;

            // 三频自然海岸线：宏观海岬/海湾(±38m) + 中观弧湾/沙嘴(±13.5m) + 微观礁岩缺口(±3.8m)，彻底打破圆规圆弧！
            float macroWave = TerrainV6FastNoise.FbmOpenSimplex2S(iSeed ^ 0x434F5354, wx, wz, 1.0f / 138.0f, 3, 2.0f, 0.5f) * 38.0f;
            float mesoCove = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x434F5645, wx * (1.0f / 48.0f), wz * (1.0f / 48.0f)) * 13.5f;
            float microInlet = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x494E4C54, wx * (1.0f / 18.0f), wz * (1.0f / 18.0f)) * 3.8f;
            float coastWave = macroWave + mesoCove + microInlet;

            // 正值向陆地凹进为宽缓金沙滩海湾，负值向海突出为礁岩海岬
            outHeadland01 = TerrainV6FastNoise.Smoothstep(4.0f, -26.0f, macroWave + mesoCove * 0.65f);
            float edgeCoast = oceanZone.Radius + coastWave;
            float beachSpan = math.lerp(28.0f, 16.0f, outHeadland01);
            float distMask = TerrainV6FastNoise.QuinticSmoothstep(edgeCoast - beachSpan, edgeCoast + beachSpan, distCore);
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

    /// <summary>
    /// FarRing 远景环并行 Burst 批量采样 Job（彻底消除主线程 2,592× 托管求值与全量 Zones 扫描造成的 160~210ms 尖刺）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobSampleFarRingBatchV6 : IJobParallelFor
    {
        public int RadialRings;
        public int AngularSegments;
        public float CenterWx;
        public float CenterWz;
        public float HalfWindow;
        public float FarEdge;
        public float WaterY;

        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeArray<int> FarPatchZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;
        [ReadOnly] public NativeArray<float> CosTable;
        [ReadOnly] public NativeArray<float> SinTable;
        [ReadOnly] public NativeArray<float> RingRadii;

        [WriteOnly] public NativeArray<float> OutHeights;
        [WriteOnly] public NativeArray<byte> OutSeaFlags;
        [WriteOnly] public NativeArray<Color> OutColors;

        public void Execute(int index)
        {
            int r = index / AngularSegments;
            int a = index - r * AngularSegments;
            float curved = RingRadii[r];
            float tRing = RadialRings > 1 ? (r / (float)(RadialRings - 1)) : 0f;
            float peakSoftCap = math.lerp(72.0f, 96.0f, tRing);

            float ca = CosTable[a];
            float sa = SinTable[a];
            float sqEdge = HalfWindow / math.max(math.abs(ca), math.abs(sa));
            float rInner = math.max(64f, sqEdge - 3.5f);
            float rad = math.lerp(rInner, FarEdge, curved);

            float wx = CenterWx + ca * rad;
            float wz = CenterWz + sa * rad;

            var localPatches = new NativeList<int>(16, Allocator.Temp);
            for (int k = 0; k < FarPatchZoneIndices.Length; k++)
            {
                int zi = FarPatchZoneIndices[k];
                MacroZoneV6 z = Zones[zi];
                if (wx >= z.MinX && wx <= z.MaxX && wz >= z.MinY && wz <= z.MaxY)
                {
                    localPatches.Add(zi);
                }
            }

            float h = TerrainV6ContinuousField.EvaluatePointCore(
                in Planet,
                PlanetSeed,
                HasOceanZone,
                in OceanZone,
                in Zones,
                localPatches.AsArray(),
                in RuntimeOverrides,
                wx,
                wz,
                out _,
                out _,
                out _,
                out _,
                out _,
                out _,
                out byte isOceanByte,
                out float jungleW,
                out float meadowW,
                out _);
            localPatches.Dispose();

            bool isSea = isOceanByte != 0 || h <= WaterY - 0.02f || h <= WaterY;
            // r=0, r=1 强制零抬升，与活跃 Chunk 毫米级无缝接地（彻底杜绝 FarRing 悬空大洞！）
            float ringBlend01 = TerrainV6FastNoise.Smoothstep(1.5f, 7.5f, (float)r);
            float finalH = isSea
                ? (WaterY - 0.06f)
                : TerrainV6ContinuousField.ApplyFarAlpineLift(in Planet, PlanetSeed, wx, wz, h, 0f, ringBlend01);
            if (!isSea && r >= 2 && finalH > 68.0f)
            {
                float excess = finalH - 68.0f;
                float capSpan = math.max(14.0f, peakSoftCap - 68.0f);
                finalH = 68.0f + capSpan * (excess / (excess + capSpan));
            }

            OutHeights[index] = finalH;
            OutSeaFlags[index] = (byte)(isSea ? 1 : 0);
            OutColors[index] = new Color(math.saturate(meadowW), math.saturate(jungleW), isSea ? 1f : 0f, 1f);
        }
    }

    /// <summary>
    /// AOT 侧 FarRing Burst 批采样器（将 NativeArray 完全封装在 Main/Sim，HotFix 层零原生容器引用，稳态 0 B GC）。
    /// </summary>
    public sealed class TerrainV6FarHorizonBatch : IDisposable
    {
        private readonly int _radialRings;
        private readonly int _angularSegments;
        private readonly int _totalCount;

        private NativeArray<float> _cosTable;
        private NativeArray<float> _sinTable;
        private NativeArray<float> _ringRadii;
        private NativeArray<float> _outHeights;
        private NativeArray<byte> _outSeaFlags;
        private NativeArray<Color> _outColors;
        private NativeArray<int> _cachedPatchIndices;
        private TerrainV6MacroPlan _cachedPlan;
        private int _cachedZoneCount = -1;
        private int _cachedHasOcean;
        private MacroZoneV6 _cachedOceanZone;
        private JobHandle _pendingHandle;
        private bool _hasPending;
        private int _pendingFocusCx;
        private int _pendingFocusCy;
        private int _pendingRadius;
        private float _pendingWaterY;
        private bool _hasQueued;
        private int _queuedFocusCx;
        private int _queuedFocusCy;
        private int _queuedRadius;
        private float _queuedCenterWx;
        private float _queuedCenterWz;
        private float _queuedHalfWindow;
        private float _queuedFarEdge;
        private float _queuedWaterY;
        private TerrainV6MacroPlan _queuedPlan;
        private bool _disposed;

        public bool HasPending => _hasPending;
        public bool HasQueued => _hasQueued;

        public TerrainV6FarHorizonBatch(int radialRings, int angularSegments)
        {
            _radialRings = radialRings;
            _angularSegments = angularSegments;
            _totalCount = radialRings * angularSegments;

            _cosTable = new NativeArray<float>(angularSegments, Allocator.Persistent);
            _sinTable = new NativeArray<float>(angularSegments, Allocator.Persistent);
            _ringRadii = new NativeArray<float>(radialRings, Allocator.Persistent);
            _outHeights = new NativeArray<float>(_totalCount, Allocator.Persistent);
            _outSeaFlags = new NativeArray<byte>(_totalCount, Allocator.Persistent);
            _outColors = new NativeArray<Color>(_totalCount, Allocator.Persistent);

            for (int a = 0; a < angularSegments; a++)
            {
                float rad = a * (math.PI * 2f / angularSegments);
                _cosTable[a] = math.cos(rad);
                _sinTable[a] = math.sin(rad);
            }
            for (int r = 0; r < radialRings; r++)
            {
                float t = radialRings > 1 ? (r / (float)(radialRings - 1)) : 0f;
                _ringRadii[r] = t * t * 0.55f + t * 0.45f;
            }
        }

        private void EnsurePlanCache(TerrainV6MacroPlan plan)
        {
            if (ReferenceEquals(plan, _cachedPlan) && plan.Zones.Length == _cachedZoneCount && _cachedPatchIndices.IsCreated)
            {
                return;
            }
            if (_cachedPatchIndices.IsCreated) _cachedPatchIndices.Dispose();

            TerrainV6ContinuousField.GetOceanZone(plan, out _cachedHasOcean, out _cachedOceanZone);
            var tmp = new NativeList<int>(64, Allocator.Temp);
            NativeArray<MacroZoneV6> zones = plan.Zones;
            for (int i = 0; i < zones.Length; i++)
            {
                MacroZoneKind k = zones[i].Kind;
                if (k == MacroZoneKind.NaturalBiomePatch || k == MacroZoneKind.Territory || k == MacroZoneKind.LakeBasin)
                {
                    tmp.Add(i);
                }
            }
            _cachedPatchIndices = new NativeArray<int>(tmp.Length, Allocator.Persistent);
            for (int i = 0; i < tmp.Length; i++) _cachedPatchIndices[i] = tmp[i];
            tmp.Dispose();

            _cachedPlan = plan;
            _cachedZoneCount = zones.Length;
        }

        public void SampleBatch(
            TerrainV6MacroPlan plan,
            float centerWx,
            float centerWz,
            float halfWindow,
            float farEdge,
            float waterY,
            float[] dstHeights,
            byte[] dstSeaFlags,
            Color[] dstColors)
        {
            if (_disposed || plan == null || !plan.IsCreated) return;
            CancelPending();
            EnsurePlanCache(plan);

            JobSampleFarRingBatchV6 job = CreateJob(plan, centerWx, centerWz, halfWindow, farEdge, waterY);
            job.Schedule(_totalCount, 36).Complete();

            _outHeights.CopyTo(dstHeights);
            _outSeaFlags.CopyTo(dstSeaFlags);
            _outColors.CopyTo(dstColors);
        }

        /// <summary>异步提交 FarRing Burst 采样（不阻塞主线程，配合 PollCompletedAsync 下一帧零卡顿采纳）。</summary>
        public void TryStartAsync(
            TerrainV6MacroPlan plan,
            int focusCx,
            int focusCy,
            int radius,
            float centerWx,
            float centerWz,
            float halfWindow,
            float farEdge,
            float waterY)
        {
            if (_disposed || plan == null || !plan.IsCreated) return;
            if (_hasPending)
            {
                _hasQueued = true;
                _queuedPlan = plan;
                _queuedFocusCx = focusCx;
                _queuedFocusCy = focusCy;
                _queuedRadius = radius;
                _queuedCenterWx = centerWx;
                _queuedCenterWz = centerWz;
                _queuedHalfWindow = halfWindow;
                _queuedFarEdge = farEdge;
                _queuedWaterY = waterY;
                return;
            }

            _hasQueued = false;
            _queuedPlan = null;
            EnsurePlanCache(plan);
            JobSampleFarRingBatchV6 job = CreateJob(plan, centerWx, centerWz, halfWindow, farEdge, waterY);
            _pendingFocusCx = focusCx;
            _pendingFocusCy = focusCy;
            _pendingRadius = radius;
            _pendingWaterY = waterY;
            _pendingHandle = job.Schedule(_totalCount, 64);
            _hasPending = true;
            JobHandle.ScheduleBatchedJobs();
        }

        public bool PollCompletedAsync(
            float[] dstHeights,
            byte[] dstSeaFlags,
            Color[] dstColors,
            out int doneFocusCx,
            out int doneFocusCy,
            out int doneRadius,
            out float doneWaterY)
        {
            doneFocusCx = 0;
            doneFocusCy = 0;
            doneRadius = 0;
            doneWaterY = -0.45f;
            if (_disposed || !_hasPending || !_pendingHandle.IsCompleted) return false;

            _pendingHandle.Complete();
            _hasPending = false;
            doneFocusCx = _pendingFocusCx;
            doneFocusCy = _pendingFocusCy;
            doneRadius = _pendingRadius;
            doneWaterY = _pendingWaterY;

            _outHeights.CopyTo(dstHeights);
            _outSeaFlags.CopyTo(dstSeaFlags);
            _outColors.CopyTo(dstColors);

            if (_hasQueued && _queuedPlan != null && _queuedPlan.IsCreated)
            {
                var qPlan = _queuedPlan;
                int qCx = _queuedFocusCx;
                int qCy = _queuedFocusCy;
                int qR = _queuedRadius;
                float qCwx = _queuedCenterWx;
                float qCwz = _queuedCenterWz;
                float qHw = _queuedHalfWindow;
                float qFe = _queuedFarEdge;
                float qWy = _queuedWaterY;
                _hasQueued = false;
                _queuedPlan = null;
                TryStartAsync(qPlan, qCx, qCy, qR, qCwx, qCwz, qHw, qFe, qWy);
            }
            return true;
        }

        public void CancelPending()
        {
            _hasQueued = false;
            _queuedPlan = null;
            if (_hasPending)
            {
                _pendingHandle.Complete();
                _hasPending = false;
            }
        }

        private JobSampleFarRingBatchV6 CreateJob(TerrainV6MacroPlan plan, float centerWx, float centerWz, float halfWindow, float farEdge, float waterY)
        {
            return new JobSampleFarRingBatchV6
            {
                RadialRings = _radialRings,
                AngularSegments = _angularSegments,
                CenterWx = centerWx,
                CenterWz = centerWz,
                HalfWindow = halfWindow,
                FarEdge = farEdge,
                WaterY = waterY,
                Planet = plan.Planet,
                PlanetSeed = plan.PlanetSeed,
                HasOceanZone = _cachedHasOcean,
                OceanZone = _cachedOceanZone,
                Zones = plan.Zones,
                FarPatchZoneIndices = _cachedPatchIndices,
                RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                CosTable = _cosTable,
                SinTable = _sinTable,
                RingRadii = _ringRadii,
                OutHeights = _outHeights,
                OutSeaFlags = _outSeaFlags,
                OutColors = _outColors,
            };
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CancelPending();
            _cachedPlan = null;
            if (_cosTable.IsCreated) _cosTable.Dispose();
            if (_sinTable.IsCreated) _sinTable.Dispose();
            if (_ringRadii.IsCreated) _ringRadii.Dispose();
            if (_outHeights.IsCreated) _outHeights.Dispose();
            if (_outSeaFlags.IsCreated) _outSeaFlags.Dispose();
            if (_outColors.IsCreated) _outColors.Dispose();
            if (_cachedPatchIndices.IsCreated) _cachedPatchIndices.Dispose();
        }
    }
}
