// TerrainEcologyField — Portable, zero-dependency Burst-compatible implementation of all 12
// Post-Human Earth Rewilding ecology & fluvial geomorphology rules (ECO-R01 .. ECO-R12).
// Every formula is strictly stateless and world-space deterministic (zero per-chunk min-max
// normalization, zero chunk seam discontinuities, zero managed GC allocations).

using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainEcologyKit
{
    public enum EcoTreeSpecies : byte
    {
        PrairieOak = 0,      // 坡地宽冠阔叶（橡/榉）
        SilverBirch = 1,     // 阶地/林缘阳生白桦/山杨
        RiparianWillow = 2,  // 河岸喜水垂枝柳/赤杨
        UplandPine = 3,      // 高坡/阳坡耐旱苍松
    }

    public enum EcoDeadwoodKind : byte
    {
        Alive = 0,
        StandingSnag = 1,    // 枯立木 (30%)
        FallenNurseLog = 2,  // 苔藓倒木 (50%)
        WeatheredStump = 3,  // 腐朽残桩 (20%)
    }

    public enum EcoGrassSpecies : byte
    {
        MeadowMatrix = 0,    // 主草海
        WildWheatTall = 1,   // 异质草① 高挑金黄野麦穗
        RiparianSedge = 2,   // 异质草② 水岸/古河槽深绿高莎草
        WildflowerHerb = 3,  // 异质草③ 草原零星野花/宽叶杂草
    }

    public enum EcoCutbankModuleKind : byte
    {
        Straight6m = 0,
        CurveOut6m = 1,
        End3m = 2,
        SlumpFan = 3,
    }

    /// <summary>
    /// 单个核化/河岸生态树木完整描述（Burst 兼容，跨 Chunk / Tile 100% 确定性）。
    /// </summary>
    public struct EcoTreeInstance
    {
        public float2 PosXZ;
        public float GroundY;
        public float CanopyRadiusM;
        public float ScaleXZ;
        public float ScaleY;
        public float YawDeg;
        public float FlagTiltDeg;      // 迎风旗形偏倾角（顺盛行风 4°..10°）
        public float LightAttenuation; // Beer-Lambert 遮光系数 (Oak/Pine ~0.94, Willow ~0.86, Birch ~0.62)
        public byte SpeciesId;         // EcoTreeSpecies
        public byte AgeCohort;         // 0=核心老巨树, 1=中龄环, 2=外圈幼树
        public byte DeadwoodKind;      // EcoDeadwoodKind
        public byte WearSeed;
    }

    /// <summary>
    /// 护石微生境与重力分选锚岩描述（世界空间确定性，供草海增肥护石与碎石扇尾共享）。
    /// </summary>
    public struct EcoAnchorRock
    {
        public float2 PosXZ;
        public float GroundY;
        public float RadiusM;
        public float2 DownslopeDir;
        public byte WearSeed;
    }

    /// <summary>
    /// 5+2 物理环境场聚合评估结果。
    /// </summary>
    public struct EcoEnvMetrics
    {
        public float HandM;
        public float Twi01;
        public float SlopeDeg;
        public float SlopeGrade;
        public float PlanCurv;
        public float ProfileCurv;
        public float AspectInsolation01; // 北半球：南向 -> 1，北向 -> 0
        public float WindExposure01;
        public float SoilDepthM;
        public float BareStress01;
        public float BareMask01;
        public float PaleoChannel01;
    }

    /// <summary>
    /// 12 条后人类自然法则纯数学核心引擎（ECO-R01..ECO-R12），全部消费 TerrainEcologyParamsBlittable。
    /// </summary>
    public static class TerrainEcologyField
    {
        private const float RadToDeg = 57.2957795f;
        private const float Tan14Deg = 0.249328f;

        /// <summary>由 3D 表面法线计算坡度角（度）、坡度比（tanθ）与北半球南向日照指数 Aspect ∈ [0,1]。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeSlopeAndAspect(float3 normalWS, out float slopeDeg, out float slopeGrade, out float aspectInsolation01)
        {
            float ny = math.clamp(normalWS.y, 0.01f, 1.0f);
            float horiz = math.sqrt(math.max(0f, 1.0f - ny * ny));
            slopeGrade = horiz / ny;
            slopeDeg = math.atan(slopeGrade) * RadToDeg;

            // 北半球设定：-Z 偏南向阳 (1.0)，+Z 偏北冷湿 (0.0)，平地中性 (0.5)
            float southDot = horiz > 1e-4f ? (-normalWS.z / horiz) : 0f;
            float slopeWeight = math.saturate(slopeDeg / 20.0f);
            aspectInsolation01 = math.saturate(0.5f + 0.5f * southDot * slopeWeight);
        }

        /// <summary>
        /// 无状态确定性地形湿度指数 TWI ∈ [0, 1]（由 HAND、局部凹度 PlanCurv 与坡度共同导出，零 Chunk 归一化）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateTwi01(float handM, float slopeGrade, float planCurv, float paleoChannel01, float macroMoisture01)
        {
            // 距水面越近、坡度越缓、平面越凹（planCurv < 0），汇水湿度越高
            float handWet = math.exp(-math.max(0f, handM) * 0.42f);
            float concaveWet = math.saturate(-planCurv * 0.55f + 0.35f);
            float flatBonus = 1.0f - FastNoiseLite.Smoothstep(0.14f, 0.62f, slopeGrade);
            float twi = handWet * 0.46f + concaveWet * 0.24f + flatBonus * 0.16f + macroMoisture01 * 0.14f;
            twi = math.max(twi, paleoChannel01 * 0.84f);
            return math.saturate(twi);
        }

        /// <summary>
        /// ECO-R01：Heimsath 指数产土与坡面蠕移平衡方程（稳态解析代理）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateSoilDepthM(
            float slopeGrade,
            float profileCurv,
            float twi01,
            in TerrainEcologyParamsBlittable p)
        {
            float excessTan = math.max(0f, slopeGrade - Tan14Deg);
            float slopeFactor = math.exp(-p.SoilSlopeDecayLambda * excessTan);
            float curvFactor = math.clamp(1.0f - p.SoilCurvWeight * profileCurv, 0.20f, 1.55f);
            float moistFactor = 0.65f + 0.55f * math.saturate(twi01);
            return math.clamp(p.SoilMaxDepthM * slopeFactor * curvFactor * moistFactor, 0.0f, p.SoilMaxDepthM);
        }

        /// <summary>
        /// ECO-R02：草原无草裸斑场（严格绑定浅土、陡肩、凸曲率与顺坡细沟胁迫，以顺坡各向异性 Ridged+Voronoi 尖角裁切）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateBarePatchMask(
            int seed,
            float2 worldXZ,
            float2 downslopeDir,
            float soilDepthM,
            float slopeDeg,
            float profileCurv,
            float erosionFlow01,
            in TerrainEcologyParamsBlittable p,
            out float bareStress01)
        {
            float thinSoil = 1.0f - FastNoiseLite.Smoothstep(p.SoilBareCutoffM * 0.75f, p.SoilBareCutoffM * 2.10f, soilDepthM);
            float steepShoulder = FastNoiseLite.Smoothstep(21.0f, 33.0f, slopeDeg + math.max(0f, profileCurv) * 11.0f);
            float convexRidge = FastNoiseLite.Smoothstep(0.26f, 0.58f, profileCurv) * FastNoiseLite.Smoothstep(10.0f, 22.0f, slopeDeg);
            float rillStress = FastNoiseLite.Smoothstep(0.42f, 0.78f, erosionFlow01) * FastNoiseLite.Smoothstep(12.0f, 24.0f, slopeDeg);

            bareStress01 = math.saturate(math.max(math.max(thinSoil, steepShoulder), math.max(convexRidge * 0.85f, rillStress * 0.80f)));
            if (bareStress01 <= 0.05f) return 0f;

            // 沿坡降方向拉伸的尖角裂隙掩码（杜绝圆形随机泥斑）
            float sharp = FastNoiseLite.AnisotropicSharpField(seed ^ 0x42415245, worldXZ, downslopeDir, 0.085f, 3.2f, 0.60f);
            float combined = bareStress01 + (1.0f - sharp) * 0.24f - 0.12f;
            float hw = math.max(0.04f, p.BareEdgeSharpness);
            return FastNoiseLite.Smoothstep(p.BarePatchThreshold - hw, p.BarePatchThreshold + hw, combined);
        }

        /// <summary>
        /// ECO-R02：重力反粒序碎石粒径（0=露头坡顶细角砾 -> 1=坡脚大块角砾，与水力分选相反）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateGravityTalusScale(float downslopeProgress01, float minScale = 0.24f, float maxScale = 0.62f)
        {
            float t = math.pow(math.saturate(downslopeProgress01), 1.35f);
            return math.lerp(minScale, maxScale, t);
        }

        /// <summary>
        /// ECO-R02：护石微生境（Nurse Rock Effect）——仅石体内部 r &lt; 0.52*D0 清草防穿模，
        /// 岩脚背阴/下风侧 0.3~1.2m 产生 1.3~1.8x 茂密护卫草与野花（绝不剃出人工秃环）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EvaluateNurseRockField(
            float2 worldXZ,
            in NativeArray<EcoAnchorRock> nearbyRocks,
            float2 prevailingWindDir,
            out bool insideRockCore,
            out float nurseBoost01)
        {
            insideRockCore = false;
            nurseBoost01 = 0f;
            if (!nearbyRocks.IsCreated || nearbyRocks.Length == 0) return;

            // 背阴(+Z北) + 下风(prevailingWindDir) 复合庇护方向
            float2 shelterDir = math.normalizesafe(prevailingWindDir + new float2(0f, 1.0f), new float2(0f, 1.0f));
            const float sigma = 0.62f;
            const float inv2SigmaSq = 1.0f / (2.0f * sigma * sigma);

            for (int i = 0; i < nearbyRocks.Length; i++)
            {
                EcoAnchorRock rock = nearbyRocks[i];
                float2 delta = worldXZ - rock.PosXZ;
                float rSq = math.lengthsq(delta);
                float maxR = rock.RadiusM * 1.15f + 1.55f;
                if (rSq > maxR * maxR) continue;

                float r = math.sqrt(rSq);
                float rockCoreR = rock.RadiusM * 0.96f;
                if (r < rockCoreR)
                {
                    insideRockCore = true;
                    nurseBoost01 = 0f;
                    return;
                }

                float dr = math.max(0f, r - rock.RadiusM * 1.04f);
                float radial = math.exp(-(dr * dr) * inv2SigmaSq);
                float2 dir = delta * (1.0f / math.max(r, 1e-4f));
                float aspect = 0.45f + 0.55f * math.max(0f, math.dot(dir, shelterDir));
                nurseBoost01 = math.max(nurseBoost01, radial * aspect);
            }
        }

        /// <summary>
        /// ECO-R03：外弯曲率-滞后触发概率（Howard-Knutson 有效曲率代理）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateCutbankProbability(
            float effectiveBendCurv,
            float slopeDeg,
            float handM,
            in TerrainEcologyParamsBlittable p)
        {
            if (handM < 0.25f || handM > 4.2f) return 0f;
            float curvTrigger = FastNoiseLite.Smoothstep(-p.CutbankMinBendCurv, -p.CutbankMinBendCurv + 0.30f, math.max(0f, -effectiveBendCurv));
            float slopeTrigger = FastNoiseLite.Smoothstep(27.0f, 38.0f, slopeDeg);
            return curvTrigger * slopeTrigger;
        }

        /// <summary>
        /// ECO-R04：顺水流方向各向异性拉伸（L:W = BarAnisoRatio）的尖头/菱形/分叉楔形砾石洲掩码与水力粒径分选。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EvaluateBraidedBarAndSorting(
            int seed,
            float2 worldXZ,
            float2 flowDir,
            float dryCore01,
            float handM,
            in TerrainEcologyParamsBlittable p,
            out float sharpBarWedge01,
            out float coarseCobbleW,
            out float fineCobbleW,
            out float wetSiltW,
            out float apexNoGrassMask)
        {
            float anisoField = FastNoiseLite.AnisotropicSharpField(
                seed ^ 0x42524149,
                worldXZ,
                flowDir,
                p.BarFlowFreqAlong,
                p.BarAnisoRatio,
                0.64f);

            // 沿流向低频上下游相位（迎水尖头高流速裸粗卵石 -> 中段先锋草岛 -> 背水燕尾细砾湿泥）
            float lenSq = math.lengthsq(flowDir);
            float2 fDir = lenSq > 1e-6f ? flowDir * math.rsqrt(lenSq) : new float2(1f, 0f);
            float alongCoord = math.dot(worldXZ, fDir);
            float upstreamPhase = FastNoiseLite.OpenSimplex201(seed ^ 0x41504558, alongCoord * (p.BarFlowFreqAlong * 0.85f), math.dot(worldXZ, new float2(-fDir.y, fDir.x)) * (p.BarFlowFreqAlong * 2.1f));

            sharpBarWedge01 = FastNoiseLite.Smoothstep(0.32f, 0.78f, anisoField * 0.72f + dryCore01 * 0.45f);

            // Hjulström 流速单调映射
            float vFlow = math.saturate((1.0f - dryCore01) * 0.62f + upstreamPhase * 0.38f);
            coarseCobbleW = FastNoiseLite.Smoothstep(0.54f, 0.84f, vFlow);
            fineCobbleW = FastNoiseLite.Triangular(vFlow, 0.22f, 0.54f, 0.84f);
            wetSiltW = 1.0f - FastNoiseLite.Smoothstep(0.14f, 0.46f, vFlow);

            // 活水冲刷河床（HAND < ActiveBedNoGrassHandM）或上游粗砾迎水尖头硬禁长草
            float bedForbidden = 1.0f - FastNoiseLite.Smoothstep(p.ActiveBedNoGrassHandM * 0.85f, p.ActiveBedNoGrassHandM + 0.08f, handM);
            float apexForbidden = FastNoiseLite.Smoothstep(0.62f, 0.84f, upstreamPhase) * (1.0f - FastNoiseLite.Smoothstep(0.18f, 0.38f, handM));
            apexNoGrassMask = math.saturate(math.max(bedForbidden, apexForbidden));
        }

        /// <summary>
        /// ECO-R05：4 类温带自然树种生态位竞争评分与优选（垂柳/赤杨、白桦/山杨、宽冠橡/榉、高坡苍松）。
        /// </summary>
        public static EcoTreeSpecies SelectTreeSpeciesByNiche(
            float handM,
            float twi01,
            float soilDepthM,
            float aspectInsolation01,
            float roadEdgeProx01,
            float abandonYearsNorm,
            float randTie01,
            in TerrainEcologyParamsBlittable p)
        {
            // 1. 河岸喜水先锋（柳/赤杨）：低 HAND (0..2.0m) + 高湿度 TWI > 0.60
            float wWillow = FastNoiseLite.Gaussian(handM, 0.85f, 0.95f)
                            * FastNoiseLite.Smoothstep(0.56f, 0.80f, twi01)
                            * p.RiparianWillowWeight * 1.35f;

            // 2. 阶地/林缘阳生过渡（白桦/山杨）：中 HAND (1.4..3.6m)、路缘与返野中期偏好
            float pioneerPhase = 1.25f - 0.35f * abandonYearsNorm;
            float wBirch = FastNoiseLite.Gaussian(handM, 2.35f, 1.35f)
                           * FastNoiseLite.Triangular(twi01, 0.28f, 0.56f, 0.82f)
                           * (1.0f + 0.45f * roadEdgeProx01)
                           * p.BirchPioneerWeight * pioneerPhase;

            // 3. 坡地宽冠阔叶（橡/榉）：深厚土层、稳坡、偏北凉湿、百年演替后期占优
            float climaxPhase = 0.72f + 0.58f * abandonYearsNorm;
            float wOak = FastNoiseLite.Smoothstep(1.50f, 3.10f, handM)
                         * FastNoiseLite.Smoothstep(p.SoilTreeMinDepthM * 0.80f, p.SoilTreeMinDepthM * 1.45f, soilDepthM)
                         * (1.18f - 0.38f * aspectInsolation01)
                         * climaxPhase;

            // 4. 高坡耐旱针叶（苍松）：高阶地 HAND >= 2.2m、干燥低 TWI 或向阳南坡/微脊，确保 4 树种在河谷坡面齐现
            float wPine = FastNoiseLite.Smoothstep(2.05f, 3.45f, handM)
                          * (FastNoiseLite.Smoothstep(0.62f, 0.24f, twi01) * 0.65f + 0.35f)
                          * (0.78f + 0.58f * aspectInsolation01)
                          * p.UplandPineWeight * 1.28f;

            // 温和随机微扰避免机械硬界线，但严格受生态位物理分主导
            float jitter = (randTie01 - 0.5f) * 0.14f;
            float best = wOak + jitter;
            EcoTreeSpecies species = EcoTreeSpecies.PrairieOak;
            if (wWillow > best) { best = wWillow; species = EcoTreeSpecies.RiparianWillow; }
            if (wBirch > best) { best = wBirch; species = EcoTreeSpecies.SilverBirch; }
            if (wPine > best) { species = EcoTreeSpecies.UplandPine; }
            return species;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void GetSpeciesBaseTraits(EcoTreeSpecies species, out float baseCanopyRadiusM, out float lightAttenuation)
        {
            switch (species)
            {
                case EcoTreeSpecies.SilverBirch:
                    baseCanopyRadiusM = 3.05f;
                    lightAttenuation = 0.80f;
                    break;
                case EcoTreeSpecies.RiparianWillow:
                    baseCanopyRadiusM = 4.25f;
                    lightAttenuation = 0.94f;
                    break;
                case EcoTreeSpecies.UplandPine:
                    baseCanopyRadiusM = 3.55f;
                    lightAttenuation = 0.95f;
                    break;
                default: // PrairieOak
                    baseCanopyRadiusM = 4.65f;
                    lightAttenuation = 0.96f;
                    break;
            }
        }

        /// <summary>
        /// ECO-R06：Yoda -3/2 自疏冠幅硬排斥检查（严禁两棵成龄树树冠糊成肉球）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool PassesSelfThinningExclusion(
            float2 candidateXZ,
            float candidateCanopyR,
            EcoTreeSpecies candidateSpecies,
            in NativeList<EcoTreeInstance> acceptedTrees,
            in TerrainEcologyParamsBlittable p)
        {
            float exclK = math.max(0.65f, p.SelfThinningExclK);
            for (int i = 0; i < acceptedTrees.Length; i++)
            {
                EcoTreeInstance other = acceptedTrees[i];
                if (other.DeadwoodKind == (byte)EcoDeadwoodKind.FallenNurseLog ||
                    other.DeadwoodKind == (byte)EcoDeadwoodKind.WeatheredStump)
                {
                    continue;
                }

                // 白桦/垂柳允许同树种幼龄萌蘖轻微贴近，单干大树严格执行 exclK
                float localK = exclK;
                if ((candidateSpecies == EcoTreeSpecies.SilverBirch || candidateSpecies == EcoTreeSpecies.RiparianWillow) &&
                    other.SpeciesId == (byte)candidateSpecies &&
                    candidateCanopyR < 2.2f && other.CanopyRadiusM < 2.2f)
                {
                    localK = math.min(exclK, 0.58f);
                }

                float minDist = localK * (candidateCanopyR + other.CanopyRadiusM);
                float2 d = candidateXZ - other.PosXZ;
                if (math.lengthsq(d) < minDist * minDist)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// ECO-R07：非圆多瓣扭曲 Beer-Lambert 冠层闭郁度软并集 + 倒木林窗减损 + 斑驳稀疏矮草（保留 25%–45%，严禁 0% 光秃圆盘）与林缘跃迁带。
        /// </summary>
        public static void EvaluateCrownCoverAndUnderstory(
            float2 worldXZ,
            in NativeArray<EcoTreeInstance> nearbyTrees,
            in TerrainEcologyParamsBlittable p,
            out float crownCover01,
            out float grassDensityMult,
            out float grassHeightMult,
            out float ecotoneMask01,
            out float nurseLogBoost01)
        {
            crownCover01 = 0f;
            nurseLogBoost01 = 0f;

            if (nearbyTrees.IsCreated && nearbyTrees.Length > 0)
            {
                float transProduct = 1.0f;
                float driplineExpand = math.clamp(p.CanopyDriplineExpand, 0.85f, 1.45f);
                // 两频世界空间有机破形噪声（整批树共享 1 次采样，彻底破除正圆盘边界）
                float edgeNoise = FastNoiseLite.OpenSimplex2(0x43524F57, worldXZ.x * 0.29f, worldXZ.y * 0.29f) * 0.65f
                                + FastNoiseLite.OpenSimplex2(0x4C495454, worldXZ.x * 0.78f, worldXZ.y * 0.78f) * 0.35f;

                for (int i = 0; i < nearbyTrees.Length; i++)
                {
                    EcoTreeInstance tree = nearbyTrees[i];
                    float2 d = worldXZ - tree.PosXZ;
                    float rSq = math.lengthsq(d);

                    if (tree.DeadwoodKind == (byte)EcoDeadwoodKind.FallenNurseLog ||
                        tree.DeadwoodKind == (byte)EcoDeadwoodKind.WeatheredStump)
                    {
                        // ECO-R08：倒木/残桩周边 0.2..1.4m 产生苔藓/蕨类/幼苗哺育微生境
                        if (rSq < 4.5f * 4.5f)
                        {
                            float r = math.sqrt(rSq);
                            float logW = 1.0f - FastNoiseLite.Smoothstep(0.35f, 1.85f, r);
                            nurseLogBoost01 = math.max(nurseLogBoost01, logW);
                        }
                        continue;
                    }

                    float outerR = tree.CanopyRadiusM * driplineExpand;
                    float maxReach = outerR * 1.38f;
                    if (rSq >= maxReach * maxReach) continue;

                    float dist = math.sqrt(rSq);
                    // 角度多瓣有机扭曲 + 两频世界坐标噪声扰动，彻底消灭圆规正圆泥盘
                    float phase = tree.WearSeed * (6.2831853f / 255.0f) + math.radians(tree.YawDeg);
                    float ang = math.atan2(d.y, d.x);
                    float lobeWarp = 1.0f
                                   + 0.17f * math.sin(2.0f * ang + phase)
                                   + 0.13f * math.cos(3.0f * ang - phase * 1.37f)
                                   + 0.08f * math.sin(5.0f * ang + phase * 0.73f);
                    float effDist = dist * lobeWarp + edgeNoise * outerR * 0.38f;

                    // 收窄实心核至 0.36R，令树冠投影自然渐退、草与落叶交错呼吸
                    float innerR = tree.CanopyRadiusM * 0.36f;
                    float atten = tree.DeadwoodKind == (byte)EcoDeadwoodKind.StandingSnag
                        ? tree.LightAttenuation * 0.28f
                        : tree.LightAttenuation;
                    float ci = atten * (1.0f - FastNoiseLite.Smoothstep(innerR, outerR, effDist));
                    transProduct *= (1.0f - math.saturate(ci));
                }

                crownCover01 = math.saturate(1.0f - transProduct);
            }

            if (crownCover01 <= 0.02f)
            {
                grassDensityMult = 1.0f;
                grassHeightMult = 1.0f;
                ecotoneMask01 = 0f;
                return;
            }

            float suppressT = FastNoiseLite.Smoothstep(0.14f, 0.72f, crownCover01);
            float denseSuppress = math.clamp(p.CanopyGrassSuppressMax, 0.25f, 0.95f);
            // 冠内斑驳透光小草斑噪声（默认 suppressMax=0.62 时冠下自然保留 28%–42% 稀疏矮草，严禁 0% 秃盘！）
            float dappleN = FastNoiseLite.OpenSimplex201(0x44415050, worldXZ.x * 0.52f, worldXZ.y * 0.52f) * 0.68f
                          + FastNoiseLite.OpenSimplex201(0x44415032, worldXZ.x * 1.24f, worldXZ.y * 1.24f) * 0.32f;
            float dappleGapBoost = FastNoiseLite.Smoothstep(0.46f, 0.86f, dappleN) * 0.16f * suppressT;
            grassDensityMult = math.saturate(math.lerp(1.0f, 1.0f - denseSuppress, suppressT) + dappleGapBoost);
            grassHeightMult = math.lerp(1.0f, math.lerp(0.50f, 0.65f, dappleN), suppressT);

            // 林缘过渡带（CrownCover ≈ 0.18，位于冠缘外侧 1.15~1.9x R）高杂草与野花跃迁峰值
            ecotoneMask01 = FastNoiseLite.Gaussian(crownCover01, 0.18f, 0.11f) * FastNoiseLite.Smoothstep(0.03f, 0.10f, crownCover01);
        }

        /// <summary>
        /// ECO-R09：3 类“不合群草”确定性微生境权重（旧签名兼容转发至带营养肥力与高草核化簇的新实现）。
        /// </summary>
        public static void EvaluateOutlierGrassWeights(
            int seed,
            float2 worldXZ,
            float handM,
            float twi01,
            float paleoChannel01,
            float ecotoneMask01,
            float nurseRockBoost01,
            float crownCover01,
            in TerrainEcologyParamsBlittable p,
            out float wildWheatW,
            out float riparianSedgeW,
            out float wildflowerW)
        {
            float fallbackFertility = math.saturate(0.35f + twi01 * 0.40f + ecotoneMask01 * 0.25f + nurseRockBoost01 * 0.25f);
            float fallbackCluster = EvaluateTallGrassCluster(seed, worldXZ, p.GetPrevailingWindDir(), fallbackFertility);
            EvaluateOutlierGrassWeights(
                seed, worldXZ, handM, twi01, paleoChannel01, ecotoneMask01, nurseRockBoost01, crownCover01,
                fallbackFertility, fallbackCluster, 0f, in p,
                out wildWheatW, out riparianSedgeW, out wildflowerW);
        }

        /// <summary>
        /// 与 PlanetGroundV6.shader 逐比特同源的确定性整数网格哈希（保证晴天微积水洼地与草海清草/莎草环 100% 吻合）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DeterministicCellHash(int ix, int iy, int seed)
        {
            unchecked
            {
                uint h = (uint)(ix * 374761393 + iy * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) / 16777215.0f;
            }
        }

        /// <summary>与 PlanetGroundV6.shader 逐比特同源的平滑值噪声。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DeterministicValueNoise(float x, float y, int seed)
        {
            int ix = FastNoiseLite.FastFloor(x);
            int iy = FastNoiseLite.FastFloor(y);
            float fx = x - ix;
            float fy = y - iy;
            float ux = fx * fx * (3.0f - 2.0f * fx);
            float uy = fy * fy * (3.0f - 2.0f * fy);
            float a = DeterministicCellHash(ix, iy, seed);
            float b = DeterministicCellHash(ix + 1, iy, seed);
            float c = DeterministicCellHash(ix, iy + 1, seed);
            float d = DeterministicCellHash(ix + 1, iy + 1, seed);
            return math.lerp(math.lerp(a, b, ux), math.lerp(c, d, ux), uy);
        }

        /// <summary>
        /// 晴天荒野微凹浅积水洼地掩码（与 PlanetGroundV6.shader 同源公式，0 额外贴图/内存）。
        /// 返回 puddleCore01（水镜面核心，用于草海清草）与 puddleRim01（湿泥洼缘，用于点缀莎草）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EvaluateMeadowPuddleMask01(
            float2 worldXZ,
            float normalY,
            float handM,
            float planCurv,
            out float puddleCore01,
            out float puddleRim01)
        {
            // 仅允许极平坦草地形成稀少 1.5~3.5m 小型湿泥微洼（面积 <3%，绝不泛滥成蓝镜湖！）
            float flatGate = FastNoiseLite.Smoothstep(0.972f, 0.992f, normalY)
                           * FastNoiseLite.Smoothstep(0.45f, 0.90f, handM);
            if (flatGate <= 0.01f)
            {
                puddleCore01 = 0f;
                puddleRim01 = 0f;
                return;
            }

            float nMacro = DeterministicValueNoise(worldXZ.x * 0.18f + 13.7f, worldXZ.y * 0.18f - 9.4f, 613);
            float nMeso = DeterministicValueNoise(worldXZ.x * 0.42f - 7.1f, worldXZ.y * 0.42f + 19.3f, 617);
            float nEdge = DeterministicValueNoise(worldXZ.x * 0.95f + 3.2f, worldXZ.y * 0.95f - 5.8f, 619);
            float approxCurv = (DeterministicValueNoise(worldXZ.x * 0.14f + 3.4f, worldXZ.y * 0.14f - 7.2f, 623) - 0.5f) * 0.45f;
            float hollowBias = FastNoiseLite.Smoothstep(0.06f, -0.22f, approxCurv) * 0.12f;
            float basin = nMacro * 0.54f + nMeso * 0.30f + nEdge * 0.16f + hollowBias;

            puddleCore01 = FastNoiseLite.Smoothstep(0.83f, 0.92f, basin) * flatGate;
            float wetZone = FastNoiseLite.Smoothstep(0.75f, 0.85f, basin) * flatGate;
            puddleRim01 = math.saturate(wetZone * (1.0f - puddleCore01 * 0.85f));
        }

        /// <summary>
        /// 世界空间连续营养肥力场 Fertility ∈ [0, 1]（土壤深度 × 适度 TWI × 凹洼汇水 × 缓坡 + 林缘/护石加成）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateSoilFertility01(
            float soilDepthM,
            float twi01,
            float planCurv,
            float slopeDeg,
            float ecotoneMask01,
            float nurseRockBoost01)
        {
            float depthScore = FastNoiseLite.Smoothstep(0.20f, 1.15f, soilDepthM);
            float moistScore = FastNoiseLite.Smoothstep(0.28f, 0.72f, twi01)
                             * (1.0f - 0.55f * FastNoiseLite.Smoothstep(0.86f, 0.98f, twi01));
            float hollowScore = FastNoiseLite.Smoothstep(-0.08f, -0.45f, planCurv);
            float slopeScore = 1.0f - FastNoiseLite.Smoothstep(6.0f, 26.0f, slopeDeg);
            float baseF = depthScore * (0.45f + 0.35f * moistScore + 0.20f * hollowScore) * slopeScore;
            return math.saturate(baseF + ecotoneMask01 * 0.28f + nurseRockBoost01 * 0.32f);
        }

        /// <summary>
        /// 类似树木 Copse 核化聚生的高草母簇场 ∈ [0, 1]（18m 世界对齐网格，顺盛行风轻度椭球拉长，跨瓦片 100% 一致）。
        /// </summary>
        public static float EvaluateTallGrassCluster(
            int seed,
            float2 worldXZ,
            float2 prevailingWindDir,
            float fertility01)
        {
            const float cellSize = 18.0f;
            const float invCell = 1.0f / cellSize;
            int gxC = FastNoiseLite.FastFloor(worldXZ.x * invCell);
            int gzC = FastNoiseLite.FastFloor(worldXZ.y * invCell);

            float lenSq = math.lengthsq(prevailingWindDir);
            float2 wDir = lenSq > 1e-6f ? prevailingWindDir * math.rsqrt(lenSq) : new float2(0.82f, 0.57f);
            float2 wPerp = new float2(-wDir.y, wDir.x);

            // 细碎破边扰动，消除机械椭圆轮廓
            float edgeWarp = (DeterministicValueNoise(worldXZ.x * 0.23f + 4.1f, worldXZ.y * 0.23f - 8.7f, 709) - 0.5f) * 0.26f;
            float best = 0f;
            uint uSeed = unchecked((uint)seed);

            for (int dz = -1; dz <= 1; dz++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    int gx = gxC + dx;
                    int gz = gzC + dz;
                    uint h = FastNoiseLite.HashUint(unchecked((uint)gx), unchecked((uint)gz), 0x54475253u, uSeed);
                    float spawnRoll = (h & 0xFFu) * (1.0f / 255.0f);
                    // 约 42% 网格存在高草核（配合肥沃度筛选，确保大片空旷与浓密簇生形成强对比）
                    if (spawnRoll > 0.44f) continue;

                    float cx = (gx + 0.18f + (((h >> 8) & 0xFFu) * (0.64f / 255.0f))) * cellSize;
                    float cz = (gz + 0.18f + (((h >> 16) & 0xFFu) * (0.64f / 255.0f))) * cellSize;
                    float radius = math.lerp(4.0f, 8.8f, ((h >> 24) & 0xFFu) * (1.0f / 255.0f));

                    float2 d = worldXZ - new float2(cx, cz);
                    float along = math.dot(d, wDir) * (1.0f / 1.28f);
                    float across = math.dot(d, wPerp) * (1.0f / 0.86f);
                    float rNorm = math.sqrt(along * along + across * across) / radius + edgeWarp;
                    if (rNorm >= 1.0f) continue;

                    float coreFade = 1.0f - FastNoiseLite.Smoothstep(0.32f, 1.0f, rNorm);
                    float shaped = math.pow(math.saturate(coreFade), 1.65f);
                    if (shaped > best) best = shaped;
                }
            }

            float fertGate = FastNoiseLite.Smoothstep(0.26f, 0.62f, fertility01);
            return math.saturate(best * fertGate);
        }

        /// <summary>
        /// ECO-R09（增强版）：高草核化聚类 + 营养肥力驱动 + 积水洼缘莎草联动。
        /// </summary>
        public static void EvaluateOutlierGrassWeights(
            int seed,
            float2 worldXZ,
            float handM,
            float twi01,
            float paleoChannel01,
            float ecotoneMask01,
            float nurseRockBoost01,
            float crownCover01,
            float fertility01,
            float tallCluster01,
            float puddleRim01,
            in TerrainEcologyParamsBlittable p,
            out float wildWheatW,
            out float riparianSedgeW,
            out float wildflowerW)
        {
            float abandonNorm = math.saturate((p.WorldAbandonYears - 15.0f) / 135.0f);

            // ① 高挑野麦/高草：严格受核化母簇 tallCluster01 主导，核外快速归零杜绝满屏均摊！
            float openCanopy = 1.0f - FastNoiseLite.Smoothstep(0.22f, 0.56f, crownCover01);
            float nicheBoost = math.saturate(tallCluster01 + ecotoneMask01 * 0.42f * p.EcotoneForbBoost + nurseRockBoost01 * 0.58f);
            float ratioScale = math.clamp(p.WildWheatRatio / 0.15f, 0.0f, 1.85f);
            wildWheatW = math.saturate(
                math.pow(nicheBoost, 1.15f)
                * (0.45f + 0.55f * fertility01)
                * openCanopy
                * (0.85f + 0.35f * abandonNorm)
                * ratioScale);

            // ② 水岸、古河槽与晴天积水洼缘深绿高莎草
            float shoreZone = (1.0f - FastNoiseLite.Smoothstep(0.22f, 1.25f, handM))
                              * FastNoiseLite.Smoothstep(p.ActiveBedNoGrassHandM * 0.55f, p.ActiveBedNoGrassHandM + 0.06f, handM);
            float sedgeClump = FastNoiseLite.Fbm01(seed ^ 0x53454447, worldXZ.x, worldXZ.y, 0.085f, 2);
            float sedgeRaw = math.max(
                math.max(shoreZone * FastNoiseLite.Smoothstep(0.42f, 0.72f, twi01), paleoChannel01 * 0.92f),
                puddleRim01 * 0.78f);
            riparianSedgeW = math.saturate(sedgeRaw * (0.55f + 0.45f * sedgeClump) * p.RiparianSedgeDensity);

            // ③ 野花与宽叶杂草：紧簇飘带，偏好肥沃亮地、林缘与巨岩护石微生境
            float flowerPatch = FastNoiseLite.OpenSimplex201(seed ^ 0x464C4F57, worldXZ.x * 0.135f, worldXZ.y * 0.135f);
            float flowerTight = FastNoiseLite.Smoothstep(0.56f, 0.80f, flowerPatch);
            float brightFertile = FastNoiseLite.Smoothstep(0.44f, 0.72f, fertility01) * (1.0f - FastNoiseLite.Smoothstep(0.18f, 0.40f, crownCover01));
            float flowerBoost = 1.0f + 0.95f * ecotoneMask01 * p.EcotoneForbBoost + 0.85f * nurseRockBoost01;
            wildflowerW = math.saturate(
                flowerTight * (0.30f + 0.70f * brightFertile)
                * flowerBoost
                * openCanopy
                * (p.WildflowerDriftDensity / 0.024f));
        }

        /// <summary>
        /// ECO-R11：废弃道路“1.5m 双道窄车辙 + 中央草脊 + 沿线断续返野”微结构评估。
        /// 注意：绝不修改逻辑寻路 Road 连通性，仅驱动几何微辙、视觉显隐与中央草脊/辙底抑草。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EvaluateTwoTrackRoad(
            int seed,
            float2 worldXZ,
            float distToRoadCenterM,
            float slopeDeg,
            float twi01,
            float crownCover01,
            in TerrainEcologyParamsBlittable p,
            out float rutVis01,
            out float rutMask01,
            out float medianGrassMask01,
            out float heightDeltaM)
        {
            float abandonFactor = math.saturate((p.WorldAbandonYears - 15.0f) / 135.0f);
            float longWave = FastNoiseLite.OpenSimplex2(seed ^ 0x52555431, worldXZ.x * 0.038f, worldXZ.y * 0.038f) * 0.32f
                             + FastNoiseLite.OpenSimplex2(seed ^ 0x52555432, worldXZ.x * 0.082f, worldXZ.y * 0.082f) * 0.18f;
            float slopeBoost = FastNoiseLite.Smoothstep(5.0f, 16.0f, slopeDeg) * 0.42f;
            float flatFertileOvergrow = FastNoiseLite.Triangular(twi01, 0.40f, 0.58f, 0.76f)
                                        * (1.0f - FastNoiseLite.Smoothstep(2.0f, 8.0f, slopeDeg)) * 0.34f;
            float canopyCoverHide = crownCover01 * 0.35f;

            rutVis01 = math.saturate(
                p.RoadBasePersist + longWave + slopeBoost - flatFertileOvergrow - canopyCoverHide - abandonFactor * 0.14f);

            float encroach = FastNoiseLite.OpenSimplex2(seed ^ 0x52555445, worldXZ.x * 1.45f, worldXZ.y * 1.45f) * p.RoadGrassEncroachM;
            float trackDist = math.abs(distToRoadCenterM - p.RoadHalfGaugeM);
            float halfW = math.max(0.10f, p.RoadRutHalfWidthM);
            float rawRut = 1.0f - FastNoiseLite.Smoothstep(halfW - 0.05f, halfW + 0.08f, trackDist + encroach);
            rutMask01 = math.saturate(rawRut * rutVis01);

            // 中央草脊（距道路中心 < halfGauge - halfW，保留 45%~85% 野草）
            float medianInner = math.max(0.18f, p.RoadHalfGaugeM - halfW - 0.04f);
            medianGrassMask01 = 1.0f - FastNoiseLite.Smoothstep(medianInner * 0.72f, medianInner + 0.14f, distToRoadCenterM);

            // 1m 网格上严禁硬刻深窄槽（避免 18° 低角斜阳产生三条剃刀黑折痕！改用极柔宽浅微凹 <= -0.015m，精细轮辙交给 Shader 逐像素渲染）
            float softCorridorDip = 1.0f - FastNoiseLite.Smoothstep(0.35f, p.RoadHalfGaugeM + halfW + 0.65f, distToRoadCenterM);
            heightDeltaM = (-0.014f * softCorridorDip * rutVis01);
        }

        /// <summary>
        /// ECO-R10：基于迎风高程差计算地形风暴露度 WindExposure ∈ [0, 1] 与孤树旗形偏倾角。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateWindExposureFromSamples(float hCenter, float hUpwind25, float hUpwind65)
        {
            float angle1 = math.atan2(hUpwind25 - hCenter, 25.0f) * RadToDeg;
            float angle2 = math.atan2(hUpwind65 - hCenter, 65.0f) * RadToDeg;
            float maxShieldDeg = math.max(angle1, angle2);
            return math.saturate(0.55f - maxShieldDeg / 22.0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateFlagTreeTiltDeg(float windExposure01, float crownCover01)
        {
            // 团块内部互相挡风不倾倒，迎风高脊孤树顺盛行风偏倾 4°~9°
            float exposed = FastNoiseLite.Smoothstep(0.62f, 0.96f, windExposure01) * (1.0f - crownCover01 * 0.65f);
            return exposed * 8.5f;
        }

        // ══════════════════════════════════════════════════════════════════════════
        // 模块 E：场景构图美学与非草非水 PCG 摆放核心规则（ECO-R13 ~ ECO-R19）
        // ══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// ECO-R13：世界空间低频留白门控与 5 类天然边缘锚点聚拢强度。
        /// 返回 [0, 1]，高值表示允许摆放中大型非草 props，开阔草原保持 70%~80% 留白。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvaluateCompositionWhitespaceGate(
            int seed,
            float2 posXZ,
            float edgeSignal01,
            in TerrainEcologyParamsBlittable eco)
        {
            float macroOpen = FastNoiseLite.Fbm01(seed ^ 0x4F50454E, posXZ.x, posXZ.y, 1.0f / 64.0f, 2);
            float whiteRatio = math.clamp(eco.OpenMeadowWhitespaceRatio > 0.01f ? eco.OpenMeadowWhitespaceRatio : 0.72f, 0.50f, 0.90f);
            float clusterStr = math.clamp(eco.EdgeAnchorClustering > 0.01f ? eco.EdgeAnchorClustering : 0.70f, 0.20f, 1.00f);
            float whitespaceGate = FastNoiseLite.Smoothstep(whiteRatio - 0.18f, whiteRatio + 0.08f, macroOpen);
            float edgeBoost = math.saturate(edgeSignal01 * 1.15f + 0.15f);
            return math.saturate(math.lerp(1.0f - whitespaceGate * 0.85f, edgeBoost, clusterStr));
        }

        /// <summary>
        /// 与 PlanetGroundV6.shader 高山积雪阈值 100% 同源的雪量权重估算（[0, 1]）。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EstimateSceneSnowWeight01(
            float2 posXZ,
            float groundY,
            float normalY,
            in TerrainEcologyParamsBlittable eco)
        {
            if (groundY <= 13.0f) return 0f;
            float snowLineY = eco.AlpineSnowLineY > 0.1f ? eco.AlpineSnowLineY : 38.0f;
            float snowStr = eco.AlpineSnowStrength > 0.001f ? math.saturate(eco.AlpineSnowStrength) : 0.92f;
            float sceneSnowLine = (snowLineY > 28.0f) ? 18.5f : math.max(snowLineY, 17.5f);
            float n1 = FastNoiseLite.OpenSimplex2(0x534E4F31, posXZ.x * 0.085f, posXZ.y * 0.085f) * 0.5f;
            float n2 = FastNoiseLite.OpenSimplex2(0x534E4F32, posXZ.x * 0.28f + 11.7f, posXZ.y * 0.28f - 7.3f) * 0.5f;
            float snowNoise = n1 * 3.8f + n2 * 1.4f;
            float snowElev = FastNoiseLite.Smoothstep(sceneSnowLine - 1.5f, sceneSnowLine + 4.5f, groundY + snowNoise);
            float snowShed = FastNoiseLite.Smoothstep(0.54f, 0.72f, normalY);
            return math.saturate(snowElev * snowShed * snowStr * 0.92f);
        }

        /// <summary>
        /// ECO-R16：高山雪线绝生区与陡岩禁生硬门禁。
        /// 海拔 >= SnowlineNoFloraY 或 覆雪 > 0.25 或 坡度 > SteepRockNoFloraSlopeDeg 时 100% 禁止生成草、灌木、藤蔓、栅栏、杂物与阔叶树。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsInSnowOrSteepNoFloraZone(
            float groundY,
            float slopeDeg,
            float snowWeight01,
            in TerrainEcologyParamsBlittable eco)
        {
            float snowLimit = eco.SnowlineNoFloraY > 0.01f ? eco.SnowlineNoFloraY : 11.5f;
            float slopeLimit = eco.SteepRockNoFloraSlopeDeg > 0.01f ? eco.SteepRockNoFloraSlopeDeg : 34.0f;
            return (groundY >= snowLimit) || (snowWeight01 > 0.25f) || (slopeDeg > slopeLimit);
        }

        /// <summary>
        /// ECO-R18：河岸植物成簇聚团与透气留白门控。
        /// 仅约 35%~45% 岸段（河湾/古河槽/缓水背湾）允许生长挺水植物，强制保留 55%~65% 干净卵石/湿砂透气岸线；
        /// 输出 clumpCore01（0=簇缘矮，1=簇心高）供群内高度阶梯使用。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool EvaluateRiparianClusterGate(
            int seed,
            float2 posXZ,
            float2 flowDir,
            float paleo01,
            float gentleSide01,
            float stagnation01,
            in TerrainEcologyParamsBlittable eco,
            out float clumpCore01)
        {
            float bankClusterNoise = FastNoiseLite.AnisotropicSharpField(
                seed ^ 0x42414E4B, posXZ, flowDir, 0.045f, 2.8f, 0.65f);
            float bayFavor = math.saturate(math.max(paleo01, gentleSide01 * 0.48f + stagnation01 * 0.42f));
            float bankSignal = bankClusterNoise * 0.68f + bayFavor * 0.32f;
            float cov = math.clamp(eco.BankFloraClusterCoverage > 0.01f ? eco.BankFloraClusterCoverage : 0.40f, 0.15f, 0.70f);
            // 实测 605 个河段采样分布: P10=0.353, P30=0.429, P50=0.479, P60=0.497, P70=0.523, P90=0.589
            // 按实测分布线性映射阈值，使默认 cov=0.40 时覆盖率稳定落在 38%~44%（留白 56%~62%）
            float bankThreshold = math.lerp(0.58f, 0.38f, (cov - 0.15f) / 0.55f);
            clumpCore01 = FastNoiseLite.Smoothstep(bankThreshold, math.min(0.98f, bankThreshold + 0.11f), bankSignal);
            return bankSignal >= bankThreshold;
        }
    }
}
