using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unity.Burst;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainEcologyKit
{
    /// <summary>
    /// 四套内置一键风格对比预设（与 posthuman-earth-pcg-ecology 宝典 100% 对齐）。
    /// </summary>
    public enum TerrainEcologyPresetKind : byte
    {
        GhibliPrairieDefault = 0, // 吉卜力默认草原河谷
        DenseForestValley = 1,    // 茂密森林河谷
        RockyBraidedShoal = 2,    // 粗犷多岩辫状浅滩
        WildOvergrownMeadow = 3,  // 荒野高草深返野
    }

    /// <summary>
    /// 两套可一键切换的非草非水场景构图与风格预设（与 4 套生态预设正交叠加）。
    /// </summary>
    public enum TerrainCompositionStylePreset : byte
    {
        StylizedOrganizedSemiReal = 0, // 预设 A · 半写实艺术整理（推荐默认）
        CleanStylizedPrairie = 1,      // 预设 B · 清爽风格化（备选）
    }

    /// <summary>
    /// 独立可移植的 60 项后人类自然生态规则与视觉全开放参数结构体（全 Blittable、0 托管引用、Burst 安全）。
    /// 严禁引用任何项目业务类型，可直接整夹复制到其他游戏项目中复用。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TerrainEcologyParamsBlittable
    {
        // 非 0 表示已显式初始化；默认 default(struct) 为 0 时自动回退 GhibliPrairieDefault
        public int Initialized;

        // ── 组 1：地质产土、裸斑与重力碎石（8 项 · ECO-R01 / R02） ──
        public float SoilMaxDepthM;          // #1  default 1.60  [0.80, 2.60]
        public float SoilBareCutoffM;        // #2  default 0.12  [0.04, 0.30] [Guard]
        public float SoilTreeMinDepthM;      // #3  default 0.45  [0.20, 0.80] [Guard]
        public float SoilSlopeDecayLambda;   // #4  default 2.60  [1.20, 4.50]
        public float SoilCurvWeight;         // #5  default 0.55  [0.15, 1.00]
        public float BarePatchThreshold;     // #6  default 0.58  [0.30, 0.85]
        public float BareEdgeSharpness;      // #7  default 0.09  [0.04, 0.22]
        public float ScreeClusterDensity;    // #8  default 1.00  [0.00, 2.50]

        // ── 组 2：河流曲流、内凹断层与辫状砾石洲（9 项 · ECO-R03 / R04） ──
        public float MeanderLagRatio;        // #9  default 0.25  [0.05, 0.45] [Guard]
        public float CutbankMinBendCurv;     // #10 default -0.25 [-0.50, -0.10]
        public float CutbankCavityAO;        // #11 default 0.32  [0.15, 0.60]
        public float CutbankWetRiseM;        // #12 default 0.55  [0.15, 1.20]
        public float BarAnisoRatio;          // #13 default 4.50  [2.00, 6.50]
        public float BarFlowFreqAlong;       // #14 default 0.06  [0.03, 0.14]
        public float ActiveBedNoGrassHandM;  // #15 default 0.15  [0.05, 0.35] [Guard]
        public float ShoreWetDarken;         // #16 default 0.62  [0.42, 0.85]
        public float ShoreWetSmoothness;     // #17 default 0.82  [0.45, 0.95]

        // ── 组 3：森林核化聚生、4 树种生态位与自疏龄级（9 项 · ECO-R05 / R06） ──
        public float CopseGridSizeM;         // #18 default 40.0  [24.0, 64.0]
        public float CopseDensityScale;      // #19 default 1.00  [0.00, 2.20]
        public int CopseMaxTrees;            // #20 default 10    [3, 18]
        public float SelfThinningExclK;      // #21 default 0.85  [0.65, 1.15] [Guard >=0.80]
        public float AgeCohortCoreRatio;     // #22 default 0.32  [0.15, 0.50]
        public float SaplingOuterScale;      // #23 default 0.45  [0.28, 0.65]
        public float RiparianWillowWeight;   // #24 default 1.00  [0.00, 2.00]
        public float BirchPioneerWeight;     // #25 default 1.00  [0.00, 2.00]
        public float UplandPineWeight;       // #26 default 1.00  [0.00, 2.00]

        // ── 组 4：树冠抑草、林下腐殖与倒木微生境（7 项 · ECO-R07 / R08） ──
        public float CanopyGrassSuppressMax; // #27 default 0.62  [0.25, 0.95]
        public float CanopyDriplineExpand;   // #28 default 1.08  [0.85, 1.45]
        public float UnderstoryLitterGain;   // #29 default 0.68  [0.20, 1.80]
        public float UnderstoryMossBoost;    // #30 default 0.45  [0.00, 1.00]
        public float UnderstoryAO;           // #31 default 0.88  [0.62, 0.96]
        public float DeadwoodRatio;          // #32 default 0.075 [0.00, 0.18]
        public float NurseLogMossWeight;     // #33 default 0.75  [0.00, 1.00]

        // ── 组 5：镜头加密草、3 类“不合群草”与护石微生境（8 项 · ECO-R02 / R09） ──
        public float GrassRing0DensityMult;  // #34 default 3.60  [1.00, 5.00]
        public float GrassRing0RadiusM;      // #35 default 42.0  [24.0, 60.0]
        public float GrassRing1RadiusM;      // #36 default 74.0  [55.0, 100.0]
        public float WildWheatRatio;         // #37 default 0.15  [0.00, 0.28]
        public float RiparianSedgeDensity;   // #38 default 1.00  [0.00, 2.20]
        public float WildflowerDriftDensity; // #39 default 0.016 [0.00, 0.12]
        public float EcotoneForbBoost;       // #40 default 1.35  [0.80, 2.20]
        public float NurseRockHeightBoost;   // #41 default 1.55  [1.00, 2.10]

        // ── 组 6：荒废双道车辙与百年遗迹返野（7 项 · ECO-R11 / R12） ──
        public float RoadHalfGaugeM;         // #42 default 0.75  [0.55, 0.95] [Guard 0.72..0.82]
        public float RoadRutHalfWidthM;      // #43 default 0.18  [0.12, 0.30]
        public float RoadBasePersist;        // #44 default 0.55  [0.10, 1.00]
        public float RoadGrassEncroachM;     // #45 default 0.11  [0.02, 0.24]
        public float RoadRutGrassSuppress;   // #46 default 0.82  [0.30, 0.98]
        public float WorldAbandonYears;      // #47 default 65.0  [15.0, 150.0]
        public float RuinMossStrength;       // #48 default 0.70  [0.00, 1.00]

        // ── 组 7：3A 写实日照光影、色调与树冠着色（7 项 · ECO-R05 / R10） ──
        public float PostSaturation;         // #49 default +0.5  [-6.0, +12.0]
        public float PostContrast;           // #50 default 9.5   [4.0, 18.0]
        public float SunIntensity;           // #51 default 3.05  [1.80, 4.00]
        public float ShadowBlueShift;        // #52 default 0.32  [0.00, 1.20]
        public float DayFogStartM;           // #53 default 165.0 [60.0, 260.0]
        public float CanopyNormalSmooth;     // #54 default 0.18  [0.00, 0.95]
        public float CanopySSSStrength;      // #55 default 0.36  [0.00, 1.00]

        // ── 组 8：动态自然氛围与盛行风微气候（5 项 · ECO-R04 / R09 / R10） ──
        public float PrevailingWindYawDeg;   // #56 default 35.0  [0.0, 360.0]
        public float CloudShadowStrength;    // #57 default 0.28  [0.00, 0.65]
        public float CloudScaleM;            // #58 default 340.0 [120.0, 450.0]
        public float GrassWaveSSS;           // #59 default 0.38  [0.00, 0.80]
        public float WaterCausticsIntensity; // #60 default 0.42  [0.00, 0.90]

        // ── 扩展 16 项：无 180° 反向阵风、阿尔卑斯雪峰高度雾与写实后期动态生态（末尾追加保顺序） ──
        public float WindBaseLean;             // #61 default 0.22  [0.00, 0.65]
        public float WindGustStrength;         // #62 default 0.78  [0.00, 1.50]
        public float WindGustSpeed;            // #63 default 3.80  [0.50, 10.00]
        public float WindMaxDeflectDeg;        // #64 default 62.0  [15.0, 70.0]
        public float WindDriftSpeed;           // #65 default 0.055 [0.005, 0.25]
        public float AlpineSnowLineY;          // #66 default 38.0  [10.0, 75.0]
        public float AlpineSnowSlopeMax;       // #67 default 0.30  [0.15, 0.95]
        public float AlpineSnowStrength;       // #68 default 0.92  [0.00, 1.00]
        public float AlpineRockFacetStrength;  // #69 default 0.72  [0.00, 1.00]
        public float HeightFogFalloff;         // #70 default 0.018 [0.002, 0.080]
        public float HeightFogMaxOpacity;      // #71 default 0.55  [0.00, 0.90]
        public float PostExposure;             // #72 default 0.08  [-1.00, 1.00]
        public float PostBloomIntensity;       // #73 default 0.28  [0.00, 0.80]
        public float PostVignetteIntensity;    // #74 default 0.15  [0.00, 0.45]
        public float AmbientLeavesDensity;     // #75 default 1.00  [0.00, 2.00]
        public float AmbientTumbleweedDensity; // #76 default 1.00  [0.00, 2.00]

        // ── 扩展 6 项：风吹麦浪静态流场、3D 湍流风浪与双路丝绸高光（末尾追加保顺序） ──
        public float GrassFlowStrength;        // #77 default 0.72  [0.00, 1.50]
        public float GrassFlowScaleM;          // #78 default 13.0  [8.0, 60.0]
        public float GrassRidgeContrast;       // #79 default 0.68  [0.00, 1.20]
        public float GrassTurbulenceScaleM;    // #80 default 16.5  [10.0, 80.0]
        public float GrassSilkSpecStrength;    // #81 default 0.50  [0.00, 1.50]
        public float GrassSkySheenStrength;    // #82 default 0.34  [0.00, 1.20]

        // ── 组 9：构图留白、三级林缘与边缘藏缝（10 项 · ECO-R13~R15 / R17，末尾追加保布局） ──
        public float OpenMeadowWhitespaceRatio;  // #83 default 0.72  [0.50, 0.90]
        public float EdgeAnchorClustering;       // #84 default 0.70  [0.20, 1.00]
        public float ForestTierHeightSpread;     // #85 default 0.24  [0.10, 0.40]
        public float ForestEdgeShrubSkirtRatio;  // #86 default 0.58  [0.20, 0.85]
        public float CutbankTopHideRatio;        // #87 default 0.55  [0.20, 0.80]
        public float CutbankBaseRubbleDensity;   // #88 default 1.10  [0.30, 1.80]
        public float CutbankSaturationScale;     // #89 default 0.78  [0.45, 1.20]
        public float CutbankMinAmbientFloor;     // #90 default 0.42  [0.25, 0.72]
        public int RockClusterMinChildren;       // #91 default 2     [1, 4]
        public float RockRoadClearanceM;         // #92 default 0.90  [0.50, 2.00]

        // ── 组 10：雪线绝生区、河岸聚团与故事引导（8 项 · ECO-R16~R19） ──
        public float SnowlineNoFloraY;           // #93 default 11.5  [9.5, 15.0]
        public float SteepRockNoFloraSlopeDeg;   // #94 default 34.0  [26.0, 45.0]
        public float CragArmorClusterDensity;    // #95 default 1.00  [0.30, 1.60]
        public float BankFloraClusterCoverage;   // #96 default 0.40  [0.15, 0.70]
        public float ReedPlumeMaxSat;            // #97 default 0.34  [0.18, 0.55]
        public float RoadsideStoryDensity;       // #98 default 0.65  [0.00, 1.50]
        public float BarePatchBreakupStrength;   // #99 default 0.55  [0.20, 0.85]
        public float StylizedSilhouetteSimplify; // #100 default 0.35 [0.00, 1.00]

        // ── 组 11：草地距离防噪点缩放（9 项，末尾追加保旧布局） ──
        public float GrassDistRefM;              // #101 default 18.0  [5.0, 60.0]
        public float GrassWidthBaseScale;        // #102 default 1.00  [0.3, 2.5]
        public float GrassWidthDistRate;         // #103 default 0.18  [-0.5, 1.0]
        public float GrassWidthMinScale;         // #104 default 0.75  [0.2, 2.0]
        public float GrassWidthMaxScale;         // #105 default 2.40  [0.5, 5.0]
        public float GrassHeightBaseScale;       // #106 default 1.00  [0.3, 2.5]
        public float GrassHeightDistRate;        // #107 default -0.04 [-0.5, 1.0]
        public float GrassHeightMinScale;        // #108 default 0.35  [0.1, 2.0]
        public float GrassHeightMaxScale;        // #109 default 1.80  [0.5, 4.0]

        // ── 组 12：全元素缓动起止高度与地表/模型缩放（21 项） ──
        public float GrassFadeStartAglM;         // #110 default 42.0
        public float GrassFadeEndAglM;           // #111 default 110.0
        public float AquaticFadeStartAglM;       // #112 default 40.0
        public float AquaticFadeEndAglM;         // #113 default 85.0
        public float MinorPropFadeStartAglM;     // #114 default 55.0
        public float MinorPropFadeEndAglM;       // #115 default 125.0
        public float TreeImpostorStartAglM;      // #116 default 80.0
        public float TreeImpostorEndAglM;        // #117 default 130.0
        public float TreeFadeStartAglM;          // #118 default 160.0
        public float TreeFadeEndAglM;            // #119 default 320.0
        public float MajorPropFadeStartAglM;     // #120 default 200.0
        public float MajorPropFadeEndAglM;       // #121 default 380.0
        public float WaterFarBlendStartAglM;     // #122 default 65.0
        public float WaterFarBlendEndAglM;       // #123 default 150.0
        public float GroundWorldTileScale;       // #124 default 0.24
        public float GroundDetailFadeScale;      // #125 default 1.0
        public float GroundMacroBlendStrength;   // #126 default 0.30
        public float GroundMicroGrainScale;      // #127 default 1.0
        public float TreeGlobalScaleMult;        // #128 default 1.0
        public float RockGlobalScaleMult;        // #129 default 1.0
        public float MountainReliefBoost;        // #130 default 1.0

        // ── 组 13：连续曲率与无缝星球融接（5 项） ──
        public float PlanetCurvatureStartAglM;   // #131 default 95.0
        public float PlanetCurvatureFullAglM;    // #132 default 460.0
        public float PlanetCurvatureRadiusM;     // #133 default 420.0
        public float GroundToGlobeBlendStartAglM;// #134 default 280.0
        public float GroundToGlobeBlendEndAglM;  // #135 default 540.0

        // ── 组 14：稀疏飘浮云层与太空星球外观（18 项） ──
        public float SparseCloudMinAglM;         // #136 default 180.0
        public float SparseCloudMaxAglM;         // #137 default 560.0
        public float SparseCloudDensity;         // #138 default 0.34
        public float SparseCloudCoverage;        // #139 default 0.38
        public float SparseCloudSoftness;        // #140 default 0.55
        public float SparseCloudDriftSpeed;      // #141 default 0.012
        public float OrbitalCloudAltitudeRatio;  // #142 default 0.036
        public float OrbitalCloudCoverage;       // #143 default 0.42
        public float OrbitalCloudSwirlStrength;  // #144 default 0.65
        public float OrbitalCloudShadowStrength; // #145 default 0.32
        public float OrbitalDetailStrength;      // #146 default 0.62
        public float OrbitalMountainRelief;      // #147 default 0.78
        public float OrbitalOceanShallowBoost;   // #148 default 0.68
        public float OrbitalOceanSpecStrength;   // #149 default 0.75
        public float OrbitalAtmoIntensity;       // #150 default 1.18
        public float OrbitalAtmoThickness;       // #151 default 0.068
        public float OrbitalAtmoFresnelPower;    // #152 default 3.6
        public float OrbitalLandSaturation;      // #153 default 1.12

        // ── 组 15：真 3D 球面星球核心参数（3 项，末尾追加保旧布局） ──
        public float RealPlanetRadiusM;          // #154 default 1200.0 [600.0, 3000.0]
        public float RealPlanetLodDetail;        // #155 default 1.0    [0.6, 1.6]
        public float RealPlanetCloudAltitudeM;   // #156 default 190.0  [80.0, 420.0]

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float2 GetPrevailingWindDir()
        {
            float rad = math.radians(PrevailingWindYawDeg);
            math.sincos(rad, out float s, out float c);
            return new float2(c, s);
        }

        public static TerrainEcologyParamsBlittable GhibliPrairieDefault()
        {
            return new TerrainEcologyParamsBlittable
            {
                Initialized = 1,

                // 组 1
                SoilMaxDepthM = 1.60f,
                SoilBareCutoffM = 0.12f,
                SoilTreeMinDepthM = 0.45f,
                SoilSlopeDecayLambda = 2.60f,
                SoilCurvWeight = 0.55f,
                BarePatchThreshold = 0.58f,
                BareEdgeSharpness = 0.09f,
                ScreeClusterDensity = 1.00f,

                // 组 2
                MeanderLagRatio = 0.25f,
                CutbankMinBendCurv = -0.25f,
                CutbankCavityAO = 0.32f,
                CutbankWetRiseM = 0.55f,
                BarAnisoRatio = 4.50f,
                BarFlowFreqAlong = 0.06f,
                ActiveBedNoGrassHandM = 0.15f,
                ShoreWetDarken = 0.62f,
                ShoreWetSmoothness = 0.82f,

                // 组 3
                CopseGridSizeM = 40.0f,
                CopseDensityScale = 1.00f,
                CopseMaxTrees = 10,
                SelfThinningExclK = 0.85f,
                AgeCohortCoreRatio = 0.32f,
                SaplingOuterScale = 0.45f,
                RiparianWillowWeight = 1.00f,
                BirchPioneerWeight = 1.00f,
                UplandPineWeight = 1.00f,

                // 组 4
                CanopyGrassSuppressMax = 0.62f,
                CanopyDriplineExpand = 1.08f,
                UnderstoryLitterGain = 0.68f,
                UnderstoryMossBoost = 0.45f,
                UnderstoryAO = 0.88f,
                DeadwoodRatio = 0.075f,
                NurseLogMossWeight = 0.75f,

                // 组 5
                GrassRing0DensityMult = 3.60f,
                GrassRing0RadiusM = 42.0f,
                GrassRing1RadiusM = 74.0f,
                WildWheatRatio = 0.15f,
                RiparianSedgeDensity = 1.00f,
                WildflowerDriftDensity = 0.016f,
                EcotoneForbBoost = 1.35f,
                NurseRockHeightBoost = 1.55f,

                // 组 6
                RoadHalfGaugeM = 0.75f,
                RoadRutHalfWidthM = 0.18f,
                RoadBasePersist = 0.55f,
                RoadGrassEncroachM = 0.11f,
                RoadRutGrassSuppress = 0.82f,
                WorldAbandonYears = 65.0f,
                RuinMossStrength = 0.70f,

                // 组 7（3A 写实日照自然主义）
                PostSaturation = 0.5f,
                PostContrast = 9.5f,
                SunIntensity = 3.05f,
                ShadowBlueShift = 0.32f,
                DayFogStartM = 165.0f,
                CanopyNormalSmooth = 0.18f,
                CanopySSSStrength = 0.36f,

                // 组 8
                PrevailingWindYawDeg = 35.0f,
                CloudShadowStrength = 0.28f,
                CloudScaleM = 340.0f,
                GrassWaveSSS = 0.38f,
                WaterCausticsIntensity = 0.42f,

                // 扩展：动态阵风 / 阿尔卑斯雪峰高度雾 / 写实后期与活体风效
                WindBaseLean = 0.22f,
                WindGustStrength = 0.78f,
                WindGustSpeed = 3.80f,
                WindMaxDeflectDeg = 62.0f,
                WindDriftSpeed = 0.055f,
                AlpineSnowLineY = 38.0f,
                AlpineSnowSlopeMax = 0.30f,
                AlpineSnowStrength = 0.92f,
                AlpineRockFacetStrength = 0.72f,
                HeightFogFalloff = 0.018f,
                HeightFogMaxOpacity = 0.55f,
                PostExposure = 0.08f,
                PostBloomIntensity = 0.28f,
                PostVignetteIntensity = 0.15f,
                AmbientLeavesDensity = 1.00f,
                AmbientTumbleweedDensity = 1.00f,

                // 扩展：风吹麦浪静态流场、3D 湍流与双路丝绸高光
                GrassFlowStrength = 0.88f,
                GrassFlowScaleM = 12.0f,
                GrassRidgeContrast = 0.82f,
                GrassTurbulenceScaleM = 16.0f,
                GrassSilkSpecStrength = 0.78f,
                GrassSkySheenStrength = 0.52f,

                // 组 9：构图留白、三级林缘与边缘藏缝（预设 A · 半写实艺术整理）
                OpenMeadowWhitespaceRatio = 0.72f,
                EdgeAnchorClustering = 0.70f,
                ForestTierHeightSpread = 0.24f,
                ForestEdgeShrubSkirtRatio = 0.58f,
                CutbankTopHideRatio = 0.55f,
                CutbankBaseRubbleDensity = 1.10f,
                CutbankSaturationScale = 0.78f,
                CutbankMinAmbientFloor = 0.42f,
                RockClusterMinChildren = 2,
                RockRoadClearanceM = 0.90f,

                // 组 10：雪线绝生区、河岸聚团与故事引导（预设 A · 半写实艺术整理）
                SnowlineNoFloraY = 11.5f,
                SteepRockNoFloraSlopeDeg = 34.0f,
                CragArmorClusterDensity = 1.00f,
                BankFloraClusterCoverage = 0.40f,
                ReedPlumeMaxSat = 0.34f,
                RoadsideStoryDensity = 0.65f,
                BarePatchBreakupStrength = 0.55f,
                StylizedSilhouetteSimplify = 0.35f,

                // 组 11：草地距离缩放
                GrassDistRefM = 18f,
                GrassWidthBaseScale = 1.0f,
                GrassWidthDistRate = 0.18f,
                GrassWidthMinScale = 0.75f,
                GrassWidthMaxScale = 2.40f,
                GrassHeightBaseScale = 1.0f,
                GrassHeightDistRate = -0.04f,
                GrassHeightMinScale = 0.35f,
                GrassHeightMaxScale = 1.80f,

                // 组 12：全元素缓动起止高度与地表/模型缩放
                GrassFadeStartAglM = 42f,
                GrassFadeEndAglM = 110f,
                AquaticFadeStartAglM = 40f,
                AquaticFadeEndAglM = 85f,
                MinorPropFadeStartAglM = 55f,
                MinorPropFadeEndAglM = 125f,
                TreeImpostorStartAglM = 80f,
                TreeImpostorEndAglM = 130f,
                TreeFadeStartAglM = 160f,
                TreeFadeEndAglM = 320f,
                MajorPropFadeStartAglM = 200f,
                MajorPropFadeEndAglM = 380f,
                WaterFarBlendStartAglM = 65f,
                WaterFarBlendEndAglM = 150f,
                GroundWorldTileScale = 0.24f,
                GroundDetailFadeScale = 1.0f,
                GroundMacroBlendStrength = 0.30f,
                GroundMicroGrainScale = 1.0f,
                TreeGlobalScaleMult = 1.0f,
                RockGlobalScaleMult = 1.0f,
                MountainReliefBoost = 1.0f,

                // 组 13：连续曲率与无缝星球融接
                PlanetCurvatureStartAglM = 95f,
                PlanetCurvatureFullAglM = 460f,
                PlanetCurvatureRadiusM = 420f,
                GroundToGlobeBlendStartAglM = 280f,
                GroundToGlobeBlendEndAglM = 540f,

                // 组 14：稀疏飘浮云层与太空星球外观
                SparseCloudMinAglM = 180f,
                SparseCloudMaxAglM = 560f,
                SparseCloudDensity = 0.34f,
                SparseCloudCoverage = 0.38f,
                SparseCloudSoftness = 0.55f,
                SparseCloudDriftSpeed = 0.012f,
                OrbitalCloudAltitudeRatio = 0.036f,
                OrbitalCloudCoverage = 0.42f,
                OrbitalCloudSwirlStrength = 0.65f,
                OrbitalCloudShadowStrength = 0.32f,
                OrbitalDetailStrength = 0.62f,
                OrbitalMountainRelief = 0.78f,
                OrbitalOceanShallowBoost = 0.68f,
                OrbitalOceanSpecStrength = 0.75f,
                OrbitalAtmoIntensity = 1.18f,
                OrbitalAtmoThickness = 0.068f,
                OrbitalAtmoFresnelPower = 3.6f,
                OrbitalLandSaturation = 1.12f,

                // 组 15：真 3D 球面星球核心参数
                RealPlanetRadiusM = 1200f,
                RealPlanetLodDetail = 1.0f,
                RealPlanetCloudAltitudeM = 190f,
            };
        }

        /// <summary>正交切换非草非水构图风格预设（预设 A 半写实艺术整理 / 预设 B 清爽风格化）。</summary>
        public void ApplyCompositionStyle(TerrainCompositionStylePreset style)
        {
            if (style == TerrainCompositionStylePreset.CleanStylizedPrairie)
            {
                OpenMeadowWhitespaceRatio = 0.80f;
                EdgeAnchorClustering = 0.82f;
                ForestTierHeightSpread = 0.28f;
                ForestEdgeShrubSkirtRatio = 0.48f;
                CutbankTopHideRatio = 0.45f;
                CutbankBaseRubbleDensity = 0.75f;
                CutbankSaturationScale = 0.88f;
                CutbankMinAmbientFloor = 0.55f;
                RockClusterMinChildren = 2;
                RockRoadClearanceM = 1.10f;

                SnowlineNoFloraY = 11.5f;
                SteepRockNoFloraSlopeDeg = 32.0f;
                CragArmorClusterDensity = 0.78f;
                BankFloraClusterCoverage = 0.32f;
                ReedPlumeMaxSat = 0.38f;
                RoadsideStoryDensity = 0.85f;
                BarePatchBreakupStrength = 0.42f;
                StylizedSilhouetteSimplify = 0.78f;
            }
            else
            {
                OpenMeadowWhitespaceRatio = 0.72f;
                EdgeAnchorClustering = 0.70f;
                ForestTierHeightSpread = 0.24f;
                ForestEdgeShrubSkirtRatio = 0.58f;
                CutbankTopHideRatio = 0.55f;
                CutbankBaseRubbleDensity = 1.10f;
                CutbankSaturationScale = 0.78f;
                CutbankMinAmbientFloor = 0.42f;
                RockClusterMinChildren = 2;
                RockRoadClearanceM = 0.90f;

                SnowlineNoFloraY = 11.5f;
                SteepRockNoFloraSlopeDeg = 34.0f;
                CragArmorClusterDensity = 1.00f;
                BankFloraClusterCoverage = 0.40f;
                ReedPlumeMaxSat = 0.34f;
                RoadsideStoryDensity = 0.65f;
                BarePatchBreakupStrength = 0.55f;
                StylizedSilhouetteSimplify = 0.35f;
            }
        }

        public static TerrainEcologyParamsBlittable DenseForestValley()
        {
            TerrainEcologyParamsBlittable p = GhibliPrairieDefault();
            p.SoilSlopeDecayLambda = 1.90f;
            p.BarePatchThreshold = 0.72f;
            p.ScreeClusterDensity = 0.55f;
            p.CutbankMinBendCurv = -0.30f;
            p.CutbankCavityAO = 0.28f;
            p.BarAnisoRatio = 3.80f;
            p.CopseGridSizeM = 28.0f;
            p.CopseDensityScale = 1.75f;
            p.CopseMaxTrees = 15;
            p.RiparianWillowWeight = 1.40f;
            p.BirchPioneerWeight = 1.10f;
            p.UplandPineWeight = 0.80f;
            p.CanopyGrassSuppressMax = 0.74f;
            p.UnderstoryLitterGain = 0.95f;
            p.UnderstoryMossBoost = 0.68f;
            p.DeadwoodRatio = 0.11f;
            p.GrassRing0DensityMult = 3.10f;
            p.WildWheatRatio = 0.10f;
            p.RiparianSedgeDensity = 1.45f;
            p.WildflowerDriftDensity = 0.022f;
            p.NurseRockHeightBoost = 1.60f;
            p.RoadBasePersist = 0.40f;
            p.RoadGrassEncroachM = 0.13f;
            p.WorldAbandonYears = 110.0f;
            p.PostSaturation = 0.5f;
            p.PostContrast = 10.0f;
            p.SunIntensity = 2.95f;
            p.ShadowBlueShift = 0.38f;
            p.CloudShadowStrength = 0.24f;
            p.GrassWaveSSS = 0.24f;
            p.WaterCausticsIntensity = 0.35f;
            p.WindGustStrength = 0.58f;
            p.AmbientLeavesDensity = 1.45f;
            p.AmbientTumbleweedDensity = 0.35f;
            p.HeightFogMaxOpacity = 0.62f;
            p.GrassFlowStrength = 0.60f;
            p.GrassRidgeContrast = 0.58f;
            p.GrassSilkSpecStrength = 0.40f;
            p.GrassSkySheenStrength = 0.38f;
            return p;
        }

        public static TerrainEcologyParamsBlittable RockyBraidedShoal()
        {
            TerrainEcologyParamsBlittable p = GhibliPrairieDefault();
            p.SoilSlopeDecayLambda = 3.60f;
            p.BarePatchThreshold = 0.42f;
            p.ScreeClusterDensity = 1.95f;
            p.CutbankMinBendCurv = -0.16f;
            p.CutbankCavityAO = 0.24f;
            p.BarAnisoRatio = 5.40f;
            p.CopseGridSizeM = 52.0f;
            p.CopseDensityScale = 0.50f;
            p.CopseMaxTrees = 6;
            p.RiparianWillowWeight = 0.70f;
            p.BirchPioneerWeight = 0.60f;
            p.UplandPineWeight = 1.75f;
            p.CanopyGrassSuppressMax = 0.58f;
            p.UnderstoryLitterGain = 0.58f;
            p.UnderstoryMossBoost = 0.25f;
            p.DeadwoodRatio = 0.05f;
            p.GrassRing0DensityMult = 2.60f;
            p.WildWheatRatio = 0.16f;
            p.RiparianSedgeDensity = 0.75f;
            p.WildflowerDriftDensity = 0.010f;
            p.NurseRockHeightBoost = 1.45f;
            p.RoadBasePersist = 0.78f;
            p.RoadGrassEncroachM = 0.07f;
            p.WorldAbandonYears = 45.0f;
            p.PostSaturation = 0.0f;
            p.PostContrast = 10.2f;
            p.SunIntensity = 3.00f;
            p.ShadowBlueShift = 0.26f;
            p.CloudShadowStrength = 0.32f;
            p.GrassWaveSSS = 0.22f;
            p.WaterCausticsIntensity = 0.62f;
            p.WindGustStrength = 0.95f;
            p.AlpineSnowLineY = 34.0f;
            p.AlpineRockFacetStrength = 0.85f;
            p.AmbientLeavesDensity = 0.55f;
            p.AmbientTumbleweedDensity = 1.55f;
            p.GrassFlowStrength = 0.80f;
            p.GrassTurbulenceScaleM = 14.5f;
            p.GrassSilkSpecStrength = 0.54f;
            return p;
        }

        public static TerrainEcologyParamsBlittable WildOvergrownMeadow()
        {
            TerrainEcologyParamsBlittable p = GhibliPrairieDefault();
            p.SoilSlopeDecayLambda = 2.20f;
            p.BarePatchThreshold = 0.68f;
            p.ScreeClusterDensity = 0.85f;
            p.CutbankMinBendCurv = -0.24f;
            p.CutbankCavityAO = 0.34f;
            p.BarAnisoRatio = 4.20f;
            p.CopseGridSizeM = 36.0f;
            p.CopseDensityScale = 1.15f;
            p.CopseMaxTrees = 11;
            p.RiparianWillowWeight = 1.30f;
            p.BirchPioneerWeight = 1.55f;
            p.UplandPineWeight = 0.75f;
            p.CanopyGrassSuppressMax = 0.56f;
            p.UnderstoryLitterGain = 0.78f;
            p.UnderstoryMossBoost = 0.55f;
            p.DeadwoodRatio = 0.12f;
            p.GrassRing0DensityMult = 4.20f;
            p.WildWheatRatio = 0.22f;
            p.RiparianSedgeDensity = 1.65f;
            p.WildflowerDriftDensity = 0.036f;
            p.NurseRockHeightBoost = 1.80f;
            p.RoadBasePersist = 0.28f;
            p.RoadGrassEncroachM = 0.17f;
            p.WorldAbandonYears = 95.0f;
            p.PostSaturation = 1.0f;
            p.PostContrast = 9.2f;
            p.SunIntensity = 3.10f;
            p.ShadowBlueShift = 0.34f;
            p.CloudShadowStrength = 0.28f;
            p.GrassWaveSSS = 0.36f;
            p.WaterCausticsIntensity = 0.40f;
            p.WindGustStrength = 0.92f;
            p.WindGustSpeed = 4.30f;
            p.AmbientLeavesDensity = 1.25f;
            p.AmbientTumbleweedDensity = 1.20f;
            p.GrassFlowStrength = 0.88f;
            p.GrassRidgeContrast = 0.78f;
            p.GrassSilkSpecStrength = 0.56f;
            p.GrassSkySheenStrength = 0.40f;
            return p;
        }

        public static TerrainEcologyParamsBlittable FromPreset(TerrainEcologyPresetKind preset)
        {
            switch (preset)
            {
                case TerrainEcologyPresetKind.DenseForestValley: return DenseForestValley();
                case TerrainEcologyPresetKind.RockyBraidedShoal: return RockyBraidedShoal();
                case TerrainEcologyPresetKind.WildOvergrownMeadow: return WildOvergrownMeadow();
                default: return GhibliPrairieDefault();
            }
        }

        /// <summary>将全部参数钳位至安全数值范围，防止序列化异常或外部 JSON 传入 NaN/负值导致除零。</summary>
        public TerrainEcologyParamsBlittable Sanitized()
        {
            if (Initialized == 0) return GhibliPrairieDefault();
            TerrainEcologyParamsBlittable p = this;
            p.SoilMaxDepthM = math.clamp(p.SoilMaxDepthM, 0.80f, 2.60f);
            p.SoilBareCutoffM = math.clamp(p.SoilBareCutoffM, 0.04f, 0.30f);
            p.SoilTreeMinDepthM = math.clamp(p.SoilTreeMinDepthM, 0.20f, 0.80f);
            p.SoilSlopeDecayLambda = math.clamp(p.SoilSlopeDecayLambda, 1.20f, 4.50f);
            p.SoilCurvWeight = math.clamp(p.SoilCurvWeight, 0.15f, 1.00f);
            p.BarePatchThreshold = math.clamp(p.BarePatchThreshold, 0.30f, 0.85f);
            p.BareEdgeSharpness = math.clamp(p.BareEdgeSharpness, 0.04f, 0.22f);
            p.ScreeClusterDensity = math.clamp(p.ScreeClusterDensity, 0.00f, 2.50f);

            p.MeanderLagRatio = math.clamp(p.MeanderLagRatio, 0.05f, 0.45f);
            p.CutbankMinBendCurv = math.clamp(p.CutbankMinBendCurv, -0.50f, -0.10f);
            p.CutbankCavityAO = math.clamp(p.CutbankCavityAO, 0.15f, 0.60f);
            p.CutbankWetRiseM = math.clamp(p.CutbankWetRiseM, 0.15f, 1.20f);
            p.BarAnisoRatio = math.clamp(p.BarAnisoRatio, 2.00f, 6.50f);
            p.BarFlowFreqAlong = math.clamp(p.BarFlowFreqAlong, 0.03f, 0.14f);
            p.ActiveBedNoGrassHandM = math.clamp(p.ActiveBedNoGrassHandM, 0.05f, 0.35f);
            p.ShoreWetDarken = math.clamp(p.ShoreWetDarken, 0.42f, 0.85f);
            p.ShoreWetSmoothness = math.clamp(p.ShoreWetSmoothness, 0.45f, 0.95f);

            p.CopseGridSizeM = math.clamp(p.CopseGridSizeM, 24.0f, 64.0f);
            p.CopseDensityScale = math.clamp(p.CopseDensityScale, 0.00f, 2.20f);
            p.CopseMaxTrees = math.clamp(p.CopseMaxTrees, 3, 18);
            p.SelfThinningExclK = math.clamp(p.SelfThinningExclK, 0.65f, 1.15f);
            p.AgeCohortCoreRatio = math.clamp(p.AgeCohortCoreRatio, 0.15f, 0.50f);
            p.SaplingOuterScale = math.clamp(p.SaplingOuterScale, 0.28f, 0.65f);
            p.RiparianWillowWeight = math.clamp(p.RiparianWillowWeight, 0.00f, 2.00f);
            p.BirchPioneerWeight = math.clamp(p.BirchPioneerWeight, 0.00f, 2.00f);
            p.UplandPineWeight = math.clamp(p.UplandPineWeight, 0.00f, 2.00f);

            p.CanopyGrassSuppressMax = math.clamp(p.CanopyGrassSuppressMax, 0.25f, 0.95f);
            p.CanopyDriplineExpand = math.clamp(p.CanopyDriplineExpand, 0.85f, 1.45f);
            p.UnderstoryLitterGain = math.clamp(p.UnderstoryLitterGain, 0.20f, 1.80f);
            p.UnderstoryMossBoost = math.clamp(p.UnderstoryMossBoost, 0.00f, 1.00f);
            p.UnderstoryAO = math.clamp(p.UnderstoryAO, 0.62f, 0.96f);
            p.DeadwoodRatio = math.clamp(p.DeadwoodRatio, 0.00f, 0.18f);
            p.NurseLogMossWeight = math.clamp(p.NurseLogMossWeight, 0.00f, 1.00f);

            p.GrassRing0DensityMult = math.clamp(p.GrassRing0DensityMult, 1.00f, 5.00f);
            p.GrassRing0RadiusM = math.clamp(p.GrassRing0RadiusM, 24.0f, 60.0f);
            p.GrassRing1RadiusM = math.clamp(p.GrassRing1RadiusM, math.max(p.GrassRing0RadiusM + 12.0f, 55.0f), 100.0f);
            p.WildWheatRatio = math.clamp(p.WildWheatRatio, 0.00f, 0.28f);
            p.RiparianSedgeDensity = math.clamp(p.RiparianSedgeDensity, 0.00f, 2.20f);
            p.WildflowerDriftDensity = math.clamp(p.WildflowerDriftDensity, 0.00f, 0.12f);
            p.EcotoneForbBoost = math.clamp(p.EcotoneForbBoost, 0.80f, 2.20f);
            p.NurseRockHeightBoost = math.clamp(p.NurseRockHeightBoost, 1.00f, 2.10f);

            p.RoadHalfGaugeM = math.clamp(p.RoadHalfGaugeM, 0.55f, 0.95f);
            p.RoadRutHalfWidthM = math.clamp(p.RoadRutHalfWidthM, 0.12f, 0.30f);
            p.RoadBasePersist = math.clamp(p.RoadBasePersist, 0.10f, 1.00f);
            p.RoadGrassEncroachM = math.clamp(p.RoadGrassEncroachM, 0.02f, 0.24f);
            p.RoadRutGrassSuppress = math.clamp(p.RoadRutGrassSuppress, 0.30f, 0.98f);
            p.WorldAbandonYears = math.clamp(p.WorldAbandonYears, 15.0f, 150.0f);
            p.RuinMossStrength = math.clamp(p.RuinMossStrength, 0.00f, 1.00f);

            p.PostSaturation = math.clamp(p.PostSaturation, -6.0f, 12.0f);
            p.PostContrast = math.clamp(p.PostContrast, 4.0f, 18.0f);
            p.SunIntensity = math.clamp(p.SunIntensity, 1.80f, 4.00f);
            p.ShadowBlueShift = math.clamp(p.ShadowBlueShift, 0.00f, 1.20f);
            p.DayFogStartM = math.clamp(p.DayFogStartM, 60.0f, 260.0f);
            p.CanopyNormalSmooth = math.clamp(p.CanopyNormalSmooth, 0.00f, 0.95f);
            p.CanopySSSStrength = math.clamp(p.CanopySSSStrength, 0.00f, 1.00f);

            p.PrevailingWindYawDeg = ((p.PrevailingWindYawDeg % 360.0f) + 360.0f) % 360.0f;
            p.CloudShadowStrength = math.clamp(p.CloudShadowStrength, 0.00f, 0.65f);
            p.CloudScaleM = math.clamp(p.CloudScaleM, 120.0f, 450.0f);
            p.GrassWaveSSS = math.clamp(p.GrassWaveSSS, 0.00f, 0.80f);
            p.WaterCausticsIntensity = math.clamp(p.WaterCausticsIntensity, 0.00f, 0.90f);

            // 兼容旧零值结构体回退至安全默认后再钳位
            if (p.WindGustSpeed <= 0.001f) p.WindGustSpeed = 3.80f;
            if (p.WindMaxDeflectDeg <= 0.001f) p.WindMaxDeflectDeg = 62.0f;
            if (p.WindDriftSpeed <= 0.0001f) p.WindDriftSpeed = 0.055f;
            if (p.AlpineSnowLineY <= 0.001f) p.AlpineSnowLineY = 38.0f;
            if (p.AlpineSnowSlopeMax <= 0.001f) p.AlpineSnowSlopeMax = 0.30f;
            if (p.HeightFogFalloff <= 0.0001f) p.HeightFogFalloff = 0.018f;

            p.WindBaseLean = math.clamp(p.WindBaseLean, 0.00f, 0.65f);
            p.WindGustStrength = math.clamp(p.WindGustStrength, 0.00f, 1.50f);
            p.WindGustSpeed = math.clamp(p.WindGustSpeed, 0.50f, 10.00f);
            p.WindMaxDeflectDeg = math.clamp(p.WindMaxDeflectDeg, 15.0f, 70.0f);
            p.WindDriftSpeed = math.clamp(p.WindDriftSpeed, 0.005f, 0.25f);
            p.AlpineSnowLineY = math.clamp(p.AlpineSnowLineY, 10.0f, 75.0f);
            p.AlpineSnowSlopeMax = math.clamp(p.AlpineSnowSlopeMax, 0.15f, 0.95f);
            p.AlpineSnowStrength = math.clamp(p.AlpineSnowStrength, 0.00f, 1.00f);
            p.AlpineRockFacetStrength = math.clamp(p.AlpineRockFacetStrength, 0.00f, 1.00f);
            p.HeightFogFalloff = math.clamp(p.HeightFogFalloff, 0.002f, 0.080f);
            p.HeightFogMaxOpacity = math.clamp(p.HeightFogMaxOpacity, 0.00f, 0.90f);
            p.PostExposure = math.clamp(p.PostExposure, -1.00f, 1.00f);
            p.PostBloomIntensity = math.clamp(p.PostBloomIntensity, 0.00f, 0.80f);
            p.PostVignetteIntensity = math.clamp(p.PostVignetteIntensity, 0.00f, 0.45f);
            p.AmbientLeavesDensity = math.clamp(p.AmbientLeavesDensity, 0.00f, 2.00f);
            p.AmbientTumbleweedDensity = math.clamp(p.AmbientTumbleweedDensity, 0.00f, 2.00f);

            // 兼容旧零值结构体（末尾 6 字段尚未序列化时自动回退至安全写实默认）
            if (p.GrassFlowScaleM <= 0.001f && p.GrassTurbulenceScaleM <= 0.001f)
            {
                p.GrassFlowStrength = 0.88f;
                p.GrassFlowScaleM = 12.0f;
                p.GrassRidgeContrast = 0.82f;
                p.GrassTurbulenceScaleM = 16.0f;
                p.GrassSilkSpecStrength = 0.78f;
                p.GrassSkySheenStrength = 0.52f;
            }
            else
            {
                if (p.GrassFlowScaleM <= 0.001f) p.GrassFlowScaleM = 12.0f;
                if (p.GrassTurbulenceScaleM <= 0.001f) p.GrassTurbulenceScaleM = 16.0f;
            }
            p.GrassFlowStrength = math.clamp(p.GrassFlowStrength, 0.00f, 1.50f);
            p.GrassFlowScaleM = math.clamp(p.GrassFlowScaleM, 8.0f, 60.0f);
            p.GrassRidgeContrast = math.clamp(p.GrassRidgeContrast, 0.00f, 1.20f);
            p.GrassTurbulenceScaleM = math.clamp(p.GrassTurbulenceScaleM, 10.0f, 80.0f);
            p.GrassSilkSpecStrength = math.clamp(p.GrassSilkSpecStrength, 0.00f, 1.80f);
            p.GrassSkySheenStrength = math.clamp(p.GrassSkySheenStrength, 0.00f, 1.20f);

            // 兼容旧零值结构体（末尾 18 项构图参数尚未序列化时自动回退至预设 A 默认值）
            if (p.SnowlineNoFloraY <= 0.001f && p.OpenMeadowWhitespaceRatio <= 0.001f)
            {
                p.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
            }
            else
            {
                if (p.OpenMeadowWhitespaceRatio <= 0.001f) p.OpenMeadowWhitespaceRatio = 0.72f;
                if (p.EdgeAnchorClustering <= 0.001f) p.EdgeAnchorClustering = 0.70f;
                if (p.ForestTierHeightSpread <= 0.001f) p.ForestTierHeightSpread = 0.24f;
                if (p.ForestEdgeShrubSkirtRatio <= 0.001f) p.ForestEdgeShrubSkirtRatio = 0.58f;
                if (p.CutbankTopHideRatio <= 0.001f) p.CutbankTopHideRatio = 0.55f;
                if (p.CutbankBaseRubbleDensity <= 0.001f) p.CutbankBaseRubbleDensity = 1.10f;
                if (p.CutbankSaturationScale <= 0.001f) p.CutbankSaturationScale = 0.78f;
                if (p.CutbankMinAmbientFloor <= 0.001f) p.CutbankMinAmbientFloor = 0.42f;
                if (p.RockClusterMinChildren <= 0) p.RockClusterMinChildren = 2;
                if (p.RockRoadClearanceM <= 0.001f) p.RockRoadClearanceM = 0.90f;
                if (p.SnowlineNoFloraY <= 0.001f) p.SnowlineNoFloraY = 11.5f;
                if (p.SteepRockNoFloraSlopeDeg <= 0.001f) p.SteepRockNoFloraSlopeDeg = 34.0f;
                if (p.CragArmorClusterDensity <= 0.001f) p.CragArmorClusterDensity = 1.00f;
                if (p.BankFloraClusterCoverage <= 0.001f) p.BankFloraClusterCoverage = 0.40f;
                if (p.ReedPlumeMaxSat <= 0.001f) p.ReedPlumeMaxSat = 0.34f;
                if (p.BarePatchBreakupStrength <= 0.001f) p.BarePatchBreakupStrength = 0.55f;
            }
            p.OpenMeadowWhitespaceRatio = math.clamp(p.OpenMeadowWhitespaceRatio, 0.50f, 0.90f);
            p.EdgeAnchorClustering = math.clamp(p.EdgeAnchorClustering, 0.20f, 1.00f);
            p.ForestTierHeightSpread = math.clamp(p.ForestTierHeightSpread, 0.10f, 0.40f);
            p.ForestEdgeShrubSkirtRatio = math.clamp(p.ForestEdgeShrubSkirtRatio, 0.20f, 0.85f);
            p.CutbankTopHideRatio = math.clamp(p.CutbankTopHideRatio, 0.20f, 0.80f);
            p.CutbankBaseRubbleDensity = math.clamp(p.CutbankBaseRubbleDensity, 0.30f, 1.80f);
            p.CutbankSaturationScale = math.clamp(p.CutbankSaturationScale, 0.45f, 1.20f);
            p.CutbankMinAmbientFloor = math.clamp(p.CutbankMinAmbientFloor, 0.25f, 0.72f);
            p.RockClusterMinChildren = math.clamp(p.RockClusterMinChildren, 1, 4);
            p.RockRoadClearanceM = math.clamp(p.RockRoadClearanceM, 0.50f, 2.00f);
            p.SnowlineNoFloraY = math.clamp(p.SnowlineNoFloraY, 9.5f, 15.0f);
            p.SteepRockNoFloraSlopeDeg = math.clamp(p.SteepRockNoFloraSlopeDeg, 26.0f, 45.0f);
            p.CragArmorClusterDensity = math.clamp(p.CragArmorClusterDensity, 0.30f, 1.60f);
            p.BankFloraClusterCoverage = math.clamp(p.BankFloraClusterCoverage, 0.15f, 0.70f);
            p.ReedPlumeMaxSat = math.clamp(p.ReedPlumeMaxSat, 0.18f, 0.55f);
            p.RoadsideStoryDensity = math.clamp(p.RoadsideStoryDensity, 0.00f, 1.50f);
            p.BarePatchBreakupStrength = math.clamp(p.BarePatchBreakupStrength, 0.20f, 0.85f);
            p.StylizedSilhouetteSimplify = math.clamp(p.StylizedSilhouetteSimplify, 0.00f, 1.00f);

            // 兼容旧 100 字段结构体：0/NaN/Inf 安全回退默认，防除零 NaN
            p.GrassDistRefM = SafePosClamp(p.GrassDistRefM, 18f, 5f, 60f);
            p.GrassWidthBaseScale = SafePosClamp(p.GrassWidthBaseScale, 1.0f, 0.3f, 2.5f);
            p.GrassWidthDistRate = SafeFiniteClamp(p.GrassWidthDistRate, 0.18f, -0.5f, 1.0f);
            p.GrassWidthMinScale = SafePosClamp(p.GrassWidthMinScale, 0.75f, 0.2f, 2.0f);
            p.GrassWidthMaxScale = SafePosClamp(p.GrassWidthMaxScale, 2.40f, 0.5f, 5.0f);
            if (p.GrassWidthMaxScale < p.GrassWidthMinScale) p.GrassWidthMaxScale = p.GrassWidthMinScale;
            p.GrassHeightBaseScale = SafePosClamp(p.GrassHeightBaseScale, 1.0f, 0.3f, 2.5f);
            p.GrassHeightDistRate = SafeFiniteClamp(p.GrassHeightDistRate, -0.04f, -0.5f, 1.0f);
            p.GrassHeightMinScale = SafePosClamp(p.GrassHeightMinScale, 0.35f, 0.1f, 2.0f);
            p.GrassHeightMaxScale = SafePosClamp(p.GrassHeightMaxScale, 1.80f, 0.5f, 4.0f);
            if (p.GrassHeightMaxScale < p.GrassHeightMinScale) p.GrassHeightMaxScale = p.GrassHeightMinScale;

            p.GrassFadeStartAglM = SafePosClamp(p.GrassFadeStartAglM, 42f, 15f, 120f);
            p.GrassFadeEndAglM = SafePosClamp(p.GrassFadeEndAglM, 110f, 40f, 240f);
            if (p.GrassFadeEndAglM < p.GrassFadeStartAglM + 8f) p.GrassFadeEndAglM = math.clamp(p.GrassFadeStartAglM + 8f, 40f, 240f);
            p.AquaticFadeStartAglM = SafePosClamp(p.AquaticFadeStartAglM, 40f, 15f, 120f);
            p.AquaticFadeEndAglM = SafePosClamp(p.AquaticFadeEndAglM, 85f, 35f, 200f);
            if (p.AquaticFadeEndAglM < p.AquaticFadeStartAglM + 6f) p.AquaticFadeEndAglM = math.clamp(p.AquaticFadeStartAglM + 6f, 35f, 200f);
            p.MinorPropFadeStartAglM = SafePosClamp(p.MinorPropFadeStartAglM, 55f, 20f, 160f);
            p.MinorPropFadeEndAglM = SafePosClamp(p.MinorPropFadeEndAglM, 125f, 50f, 260f);
            if (p.MinorPropFadeEndAglM < p.MinorPropFadeStartAglM + 8f) p.MinorPropFadeEndAglM = math.clamp(p.MinorPropFadeStartAglM + 8f, 50f, 260f);
            p.TreeImpostorStartAglM = SafePosClamp(p.TreeImpostorStartAglM, 80f, 30f, 200f);
            p.TreeImpostorEndAglM = SafePosClamp(p.TreeImpostorEndAglM, 130f, 60f, 300f);
            if (p.TreeImpostorEndAglM < p.TreeImpostorStartAglM + 8f) p.TreeImpostorEndAglM = math.clamp(p.TreeImpostorStartAglM + 8f, 60f, 300f);
            p.TreeFadeStartAglM = SafePosClamp(p.TreeFadeStartAglM, 160f, 80f, 360f);
            p.TreeFadeEndAglM = SafePosClamp(p.TreeFadeEndAglM, 320f, 140f, 560f);
            if (p.TreeFadeEndAglM < p.TreeFadeStartAglM + 15f) p.TreeFadeEndAglM = math.clamp(p.TreeFadeStartAglM + 15f, 140f, 560f);
            p.MajorPropFadeStartAglM = SafePosClamp(p.MajorPropFadeStartAglM, 200f, 100f, 400f);
            p.MajorPropFadeEndAglM = SafePosClamp(p.MajorPropFadeEndAglM, 380f, 180f, 620f);
            if (p.MajorPropFadeEndAglM < p.MajorPropFadeStartAglM + 15f) p.MajorPropFadeEndAglM = math.clamp(p.MajorPropFadeStartAglM + 15f, 180f, 620f);
            p.WaterFarBlendStartAglM = SafePosClamp(p.WaterFarBlendStartAglM, 65f, 25f, 180f);
            p.WaterFarBlendEndAglM = SafePosClamp(p.WaterFarBlendEndAglM, 150f, 60f, 320f);
            if (p.WaterFarBlendEndAglM < p.WaterFarBlendStartAglM + 10f) p.WaterFarBlendEndAglM = math.clamp(p.WaterFarBlendStartAglM + 10f, 60f, 320f);
            p.GroundWorldTileScale = SafePosClamp(p.GroundWorldTileScale, 0.24f, 0.05f, 1.0f);
            p.GroundDetailFadeScale = SafePosClamp(p.GroundDetailFadeScale, 1.0f, 0.3f, 2.5f);
            p.GroundMacroBlendStrength = SafeFiniteClamp(p.GroundMacroBlendStrength, 0.30f, 0.0f, 1.0f);
            p.GroundMicroGrainScale = SafePosClamp(p.GroundMicroGrainScale, 1.0f, 0.2f, 2.5f);
            p.TreeGlobalScaleMult = SafePosClamp(p.TreeGlobalScaleMult, 1.0f, 0.4f, 2.2f);
            p.RockGlobalScaleMult = SafePosClamp(p.RockGlobalScaleMult, 1.0f, 0.4f, 2.2f);
            p.MountainReliefBoost = SafePosClamp(p.MountainReliefBoost, 1.0f, 0.3f, 2.5f);

            p.PlanetCurvatureStartAglM = SafePosClamp(p.PlanetCurvatureStartAglM, 95f, 30f, 260f);
            p.PlanetCurvatureFullAglM = SafePosClamp(p.PlanetCurvatureFullAglM, 460f, 200f, 800f);
            if (p.PlanetCurvatureFullAglM < p.PlanetCurvatureStartAglM + 20f) p.PlanetCurvatureFullAglM = math.clamp(p.PlanetCurvatureStartAglM + 20f, 200f, 800f);
            p.PlanetCurvatureRadiusM = SafePosClamp(p.PlanetCurvatureRadiusM, 420f, 150f, 2000f);
            p.GroundToGlobeBlendStartAglM = SafePosClamp(p.GroundToGlobeBlendStartAglM, 280f, 140f, 520f);
            p.GroundToGlobeBlendEndAglM = SafePosClamp(p.GroundToGlobeBlendEndAglM, 540f, 260f, 900f);
            if (p.GroundToGlobeBlendEndAglM < p.GroundToGlobeBlendStartAglM + 20f) p.GroundToGlobeBlendEndAglM = math.clamp(p.GroundToGlobeBlendStartAglM + 20f, 260f, 900f);

            bool cloudAllZero = p.SparseCloudDensity <= 0.0001f && p.SparseCloudCoverage <= 0.0001f && p.SparseCloudMaxAglM <= 0.0001f;
            p.SparseCloudMinAglM = SafePosClamp(p.SparseCloudMinAglM, 180f, 80f, 400f);
            p.SparseCloudMaxAglM = SafePosClamp(p.SparseCloudMaxAglM, 560f, 300f, 900f);
            if (p.SparseCloudMaxAglM < p.SparseCloudMinAglM + 20f) p.SparseCloudMaxAglM = math.clamp(p.SparseCloudMinAglM + 20f, 300f, 900f);
            p.SparseCloudDensity = SafeFiniteClamp(cloudAllZero ? 0.34f : p.SparseCloudDensity, 0.34f, 0.0f, 0.65f);
            p.SparseCloudCoverage = SafePosClamp(p.SparseCloudCoverage, 0.38f, 0.05f, 0.85f);
            p.SparseCloudSoftness = SafePosClamp(p.SparseCloudSoftness, 0.55f, 0.10f, 1.0f);
            p.SparseCloudDriftSpeed = SafeFiniteClamp(cloudAllZero ? 0.012f : p.SparseCloudDriftSpeed, 0.012f, 0.0f, 0.08f);
            p.OrbitalCloudAltitudeRatio = SafePosClamp(p.OrbitalCloudAltitudeRatio, 0.036f, 0.008f, 0.09f);
            p.OrbitalCloudCoverage = SafePosClamp(p.OrbitalCloudCoverage, 0.42f, 0.05f, 0.85f);
            bool orbAllZero = p.OrbitalCloudSwirlStrength <= 0.0001f && p.OrbitalDetailStrength <= 0.0001f && p.OrbitalAtmoIntensity <= 0.0001f;
            p.OrbitalCloudSwirlStrength = SafeFiniteClamp(orbAllZero ? 0.65f : p.OrbitalCloudSwirlStrength, 0.65f, 0.0f, 1.5f);
            p.OrbitalCloudShadowStrength = SafeFiniteClamp(orbAllZero ? 0.32f : p.OrbitalCloudShadowStrength, 0.32f, 0.0f, 0.8f);
            p.OrbitalDetailStrength = SafeFiniteClamp(orbAllZero ? 0.62f : p.OrbitalDetailStrength, 0.62f, 0.0f, 1.5f);
            p.OrbitalMountainRelief = SafeFiniteClamp(orbAllZero ? 0.78f : p.OrbitalMountainRelief, 0.78f, 0.0f, 1.8f);
            p.OrbitalOceanShallowBoost = SafeFiniteClamp(orbAllZero ? 0.68f : p.OrbitalOceanShallowBoost, 0.68f, 0.0f, 1.5f);
            p.OrbitalOceanSpecStrength = SafeFiniteClamp(orbAllZero ? 0.75f : p.OrbitalOceanSpecStrength, 0.75f, 0.0f, 2.0f);
            p.OrbitalAtmoIntensity = SafeFiniteClamp(orbAllZero ? 1.18f : p.OrbitalAtmoIntensity, 1.18f, 0.0f, 2.5f);
            p.OrbitalAtmoThickness = SafePosClamp(p.OrbitalAtmoThickness, 0.068f, 0.015f, 0.16f);
            p.OrbitalAtmoFresnelPower = SafePosClamp(p.OrbitalAtmoFresnelPower, 3.6f, 1.2f, 7.0f);
            p.OrbitalLandSaturation = SafePosClamp(p.OrbitalLandSaturation, 1.12f, 0.4f, 1.8f);

            p.RealPlanetRadiusM = SafePosClamp(p.RealPlanetRadiusM, 1200f, 600f, 3000f);
            p.RealPlanetLodDetail = SafePosClamp(p.RealPlanetLodDetail, 1.0f, 0.6f, 1.6f);
            p.RealPlanetCloudAltitudeM = SafePosClamp(p.RealPlanetCloudAltitudeM, 190f, 80f, 420f);
            return p;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SafeFiniteClamp(float val, float fallback, float min, float max)
        {
            if (!math.isfinite(val)) val = fallback;
            return math.clamp(val, min, max);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SafePosClamp(float val, float fallback, float min, float max)
        {
            if (!math.isfinite(val) || val <= 0.0001f) val = fallback;
            return math.clamp(val, min, max);
        }
    }

    /// <summary>
    /// Burst 线程安全共享生态参数槽（0 托管访问、0 改现有 Presenter 签名即可实时切换并重建地形）。
    /// 主线程在调度新 Chunk/Tile Burst Job 前写入 Set()，Burst Job 内直接调用 Get() 零开销读取。
    /// </summary>
    public static class TerrainEcologySharedParams
    {
        // 结构体从 153 字段扩充至 156 字段（末尾追加真 3D 星球半径、四叉树精细度与云壳高度），升级 Key 类型避免热重载时撞上旧尺寸 SharedStatic 槽位。
        private sealed class ParamsKeyV6_156 { }
        private sealed class VersionKey { }

        private static readonly SharedStatic<TerrainEcologyParamsBlittable> CurrentStorage =
            SharedStatic<TerrainEcologyParamsBlittable>.GetOrCreate<ParamsKeyV6_156>();

        private static readonly SharedStatic<int> VersionStorage =
            SharedStatic<int>.GetOrCreate<VersionKey>();

        /// <summary>非 0 表示视锥高密草流式接管器正在运行，旧 Chunk 级草原散草与糊状 ShoreReeds 自动让位。</summary>
        private sealed class StreamerActiveKey { }
        private static readonly SharedStatic<int> StreamerActiveStorage =
            SharedStatic<int>.GetOrCreate<StreamerActiveKey>();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static TerrainEcologyParamsBlittable Get()
        {
            return CurrentStorage.Data.Initialized != 0
                ? CurrentStorage.Data
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
        }

        public static void Set(in TerrainEcologyParamsBlittable value)
        {
            CurrentStorage.Data = value.Sanitized();
            VersionStorage.Data = VersionStorage.Data + 1;
        }

        public static int Version
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => VersionStorage.Data;
        }

        public static bool IsCameraGrassStreamerActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => StreamerActiveStorage.Data != 0;
            set => StreamerActiveStorage.Data = value ? 1 : 0;
        }
    }
}
