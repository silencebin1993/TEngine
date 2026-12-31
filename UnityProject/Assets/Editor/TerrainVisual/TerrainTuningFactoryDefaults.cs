using BinGames.TerrainVisual.GenV6;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    /// <summary>
    /// 生态与无缝星球参数只读出厂快照（156 项全字段）。
    /// </summary>
    public struct TerrainEcologyProfileSnapshot
    {
        public string PresetLabel;
        public string CompositionStyleLabel;

        // 1. 地质产土、裸斑与重力碎石（8项）
        public float SoilMaxDepthM;
        public float SoilBareCutoffM;
        public float SoilTreeMinDepthM;
        public float SoilSlopeDecayLambda;
        public float SoilCurvWeight;
        public float BarePatchThreshold;
        public float BareEdgeSharpness;
        public float ScreeClusterDensity;

        // 2. 河流曲流、内凹断层与辫状砾石洲（9项）
        public float MeanderLagRatio;
        public float CutbankMinBendCurv;
        public float CutbankCavityAO;
        public float CutbankWetRiseM;
        public float BarAnisoRatio;
        public float BarFlowFreqAlong;
        public float ActiveBedNoGrassHandM;
        public float ShoreWetDarken;
        public float ShoreWetSmoothness;

        // 3. 森林核化聚生、生态位与自疏龄级（9项）
        public float CopseGridSizeM;
        public float CopseDensityScale;
        public int CopseMaxTrees;
        public float SelfThinningExclK;
        public float AgeCohortCoreRatio;
        public float SaplingOuterScale;
        public float RiparianWillowWeight;
        public float BirchPioneerWeight;
        public float UplandPineWeight;

        // 4. 树冠抑草、林下腐殖与倒木（7项）
        public float CanopyGrassSuppressMax;
        public float CanopyDriplineExpand;
        public float UnderstoryLitterGain;
        public float UnderstoryMossBoost;
        public float UnderstoryAO;
        public float DeadwoodRatio;
        public float NurseLogMossWeight;

        // 5. 镜头加密草、异质草与护石微生境（8项）
        public float GrassRing0DensityMult;
        public float GrassRing0RadiusM;
        public float GrassRing1RadiusM;
        public float WildWheatRatio;
        public float RiparianSedgeDensity;
        public float WildflowerDriftDensity;
        public float EcotoneForbBoost;
        public float NurseRockHeightBoost;

        // 6. 荒废双道车辙与遗迹返野（7项）
        public float RoadHalfGaugeM;
        public float RoadRutHalfWidthM;
        public float RoadBasePersist;
        public float RoadGrassEncroachM;
        public float RoadRutGrassSuppress;
        public float WorldAbandonYears;
        public float RuinMossStrength;

        // 7. 写实日照光影、色调与树冠着色（7项）
        public float PostSaturation;
        public float PostContrast;
        public float SunIntensity;
        public float ShadowBlueShift;
        public float DayFogStartM;
        public float CanopyNormalSmooth;
        public float CanopySSSStrength;

        // 8. 动态自然氛围与盛行风微气候（5项）
        public float PrevailingWindYawDeg;
        public float CloudShadowStrength;
        public float CloudScaleM;
        public float GrassWaveSSS;
        public float WaterCausticsIntensity;

        // 9. 阵风、高山雪峰高度雾与后期活体特效（16项）
        public float WindBaseLean;
        public float WindGustStrength;
        public float WindGustSpeed;
        public float WindMaxDeflectDeg;
        public float WindDriftSpeed;
        public float AlpineSnowLineY;
        public float AlpineSnowSlopeMax;
        public float AlpineSnowStrength;
        public float AlpineRockFacetStrength;
        public float HeightFogFalloff;
        public float HeightFogMaxOpacity;
        public float PostExposure;
        public float PostBloomIntensity;
        public float PostVignetteIntensity;
        public float AmbientLeavesDensity;
        public float AmbientTumbleweedDensity;

        // 10. 风吹麦浪静态流场、湍流与丝绸高光（6项）
        public float GrassFlowStrength;
        public float GrassFlowScaleM;
        public float GrassRidgeContrast;
        public float GrassTurbulenceScaleM;
        public float GrassSilkSpecStrength;
        public float GrassSkySheenStrength;

        // 11. 场景构图留白、三级林缘与边缘藏缝（10项）
        public float OpenMeadowWhitespaceRatio;
        public float EdgeAnchorClustering;
        public float ForestTierHeightSpread;
        public float ForestEdgeShrubSkirtRatio;
        public float CutbankTopHideRatio;
        public float CutbankBaseRubbleDensity;
        public float CutbankSaturationScale;
        public float CutbankMinAmbientFloor;
        public int RockClusterMinChildren;
        public float RockRoadClearanceM;

        // 12. 雪线绝生区、河岸聚团与故事引导（8项）
        public float SnowlineNoFloraY;
        public float SteepRockNoFloraSlopeDeg;
        public float CragArmorClusterDensity;
        public float BankFloraClusterCoverage;
        public float ReedPlumeMaxSat;
        public float RoadsideStoryDensity;
        public float BarePatchBreakupStrength;
        public float StylizedSilhouetteSimplify;

        // 13. 草地距离防噪点缩放（9项）
        public float GrassDistRefM;
        public float GrassWidthBaseScale;
        public float GrassWidthDistRate;
        public float GrassWidthMinScale;
        public float GrassWidthMaxScale;
        public float GrassHeightBaseScale;
        public float GrassHeightDistRate;
        public float GrassHeightMinScale;
        public float GrassHeightMaxScale;

        // 14. 全元素缓动起止高度与地表/模型缩放（21项）
        public float GrassFadeStartAglM;
        public float GrassFadeEndAglM;
        public float AquaticFadeStartAglM;
        public float AquaticFadeEndAglM;
        public float MinorPropFadeStartAglM;
        public float MinorPropFadeEndAglM;
        public float TreeImpostorStartAglM;
        public float TreeImpostorEndAglM;
        public float TreeFadeStartAglM;
        public float TreeFadeEndAglM;
        public float MajorPropFadeStartAglM;
        public float MajorPropFadeEndAglM;
        public float WaterFarBlendStartAglM;
        public float WaterFarBlendEndAglM;
        public float GroundWorldTileScale;
        public float GroundDetailFadeScale;
        public float GroundMacroBlendStrength;
        public float GroundMicroGrainScale;
        public float TreeGlobalScaleMult;
        public float RockGlobalScaleMult;
        public float MountainReliefBoost;

        // 15. 连续曲率与无缝星球融接（5项）
        public float PlanetCurvatureStartAglM;
        public float PlanetCurvatureFullAglM;
        public float PlanetCurvatureRadiusM;
        public float GroundToGlobeBlendStartAglM;
        public float GroundToGlobeBlendEndAglM;

        // 16. 稀疏飘浮云层与太空星球外观（18项）
        public float SparseCloudMinAglM;
        public float SparseCloudMaxAglM;
        public float SparseCloudDensity;
        public float SparseCloudCoverage;
        public float SparseCloudSoftness;
        public float SparseCloudDriftSpeed;
        public float OrbitalCloudAltitudeRatio;
        public float OrbitalCloudCoverage;
        public float OrbitalCloudSwirlStrength;
        public float OrbitalCloudShadowStrength;
        public float OrbitalDetailStrength;
        public float OrbitalMountainRelief;
        public float OrbitalOceanShallowBoost;
        public float OrbitalOceanSpecStrength;
        public float OrbitalAtmoIntensity;
        public float OrbitalAtmoThickness;
        public float OrbitalAtmoFresnelPower;
        public float OrbitalLandSaturation;

        // 17. 真 3D 星球核心尺寸与细分（3项）
        public float RealPlanetRadiusM;
        public float RealPlanetLodDetail;
        public float RealPlanetCloudAltitudeM;
    }

    /// <summary>
    /// 水体档案只读出厂快照（物理清溪与深海默认值）。
    /// </summary>
    public struct TerrainWaterProfileSnapshot
    {
        public WaterStyleMode StyleMode;
        public float ClarityMode01;
        public bool EnableGerstnerAndTess;
        public bool EnableWaveNormalMap;
        public bool EnableRefractionDepthGuard;
        public bool EnableDynamicInteract;
        public bool EnableForwardCaustics;
        public bool EnableDielectricFresnel;
        public bool EnableSubmergeLens;
        public float CapillaryWaveStrength;
        public float ShoreWetClearcoatStrength;
        public float WaveAmplitudeMul;
        public float WaveNormalMul;
        public float GerstnerAmplitude;
        public float GerstnerSteepness;
        public float GerstnerWavelength;
        public float GerstnerSpeed;
        public float WaveNormalStrengthA;
        public float WaveNormalStrengthB;
        public float WaveNormalTilingA;
        public float WaveNormalTilingB;
        public float WaveScale;
        public float WaveNormalStrength;
        public float WaveMicroScale;
        public float WaveMicroStrength;
        public float TessMaxFactor;
        public float FlowSpeedMul;
        public float WaveSpeed;
        public float FlowNormalScale;
        public float FlowStreakStrength;
        public float ShoreFoamWidth;
        public float ShoreFoamStrength;
        public float SwashWaveSpeed;
        public float SwashFoamIntensity;
        public float ObstacleWakeStrength;
        public Color ShoreFoamColor;
        public float WetBandWidth;
        public float WetBandDarken;
        public float CrestFoamThreshold;
        public float CrestFoamStrength;
        public Color ShallowColor;
        public Color DeepColor;
        public Color TurbidShallowColor;
        public Color TurbidDeepColor;
        public Color AlgaeMatColor;
        public Color CrestSSSColor;
        public float CrestSSSStrength;
        public float AbsorptionCoeff;
        public float ShoreTransparentDepth;
        public float TurbidityStrength;
        public float AlgaeStrength;
        public float CausticsIntensity;
        public float CausticsChromatic;
        public float SpecRoughness;
        public float SpecIntensity;
        public float RefractionStrength;
    }

    /// <summary>
    /// 只读出厂默认基线：永不被实时自动保存覆盖，用于每条参数的“↺ 还原”、分组“已改 N 项”计数及一键全部恢复出厂。
    /// </summary>
    public static class TerrainTuningFactoryDefaults
    {
        public static readonly TerrainEcologyProfileSnapshot Ecology = CreateDefaultEcologySnapshot();
        public static readonly TerrainWaterProfileSnapshot Water = CreateDefaultWaterSnapshot();

        public static TerrainEcologyProfileSnapshot CreateDefaultEcologySnapshot()
        {
            var s = TerrainSeamlessRuntimeConfig.Default;
            return new TerrainEcologyProfileSnapshot
            {
                PresetLabel = "3A写实默认草原河谷",
                CompositionStyleLabel = "半写实艺术整理",

                // 1. 地质产土、裸斑与碎石
                SoilMaxDepthM = 1.60f,
                SoilBareCutoffM = 0.12f,
                SoilTreeMinDepthM = 0.45f,
                SoilSlopeDecayLambda = 2.60f,
                SoilCurvWeight = 0.55f,
                BarePatchThreshold = 0.58f,
                BareEdgeSharpness = 0.09f,
                ScreeClusterDensity = 1.00f,

                // 2. 河流曲流、陡坎与砾石洲
                MeanderLagRatio = 0.25f,
                CutbankMinBendCurv = -0.25f,
                CutbankCavityAO = 0.32f,
                CutbankWetRiseM = 0.55f,
                BarAnisoRatio = 4.50f,
                BarFlowFreqAlong = 0.06f,
                ActiveBedNoGrassHandM = 0.15f,
                ShoreWetDarken = 0.62f,
                ShoreWetSmoothness = 0.82f,

                // 3. 森林核化聚生、生态位与龄级
                CopseGridSizeM = 40.0f,
                CopseDensityScale = 1.00f,
                CopseMaxTrees = 10,
                SelfThinningExclK = 0.85f,
                AgeCohortCoreRatio = 0.32f,
                SaplingOuterScale = 0.45f,
                RiparianWillowWeight = 1.00f,
                BirchPioneerWeight = 1.00f,
                UplandPineWeight = 1.00f,

                // 4. 树冠抑草、腐殖与倒木
                CanopyGrassSuppressMax = 0.62f,
                CanopyDriplineExpand = 1.08f,
                UnderstoryLitterGain = 0.68f,
                UnderstoryMossBoost = 0.45f,
                UnderstoryAO = 0.88f,
                DeadwoodRatio = 0.075f,
                NurseLogMossWeight = 0.75f,

                // 5. 镜头加密草、异质草与护石
                GrassRing0DensityMult = 3.60f,
                GrassRing0RadiusM = 42.0f,
                GrassRing1RadiusM = 74.0f,
                WildWheatRatio = 0.15f,
                RiparianSedgeDensity = 1.00f,
                WildflowerDriftDensity = 0.016f,
                EcotoneForbBoost = 1.35f,
                NurseRockHeightBoost = 1.55f,

                // 6. 荒废车辙与遗迹返野
                RoadHalfGaugeM = 0.75f,
                RoadRutHalfWidthM = 0.18f,
                RoadBasePersist = 0.55f,
                RoadGrassEncroachM = 0.11f,
                RoadRutGrassSuppress = 0.82f,
                WorldAbandonYears = 65.0f,
                RuinMossStrength = 0.70f,

                // 7. 光照色调与树冠着色
                PostSaturation = 0.5f,
                PostContrast = 9.5f,
                SunIntensity = 3.05f,
                ShadowBlueShift = 0.32f,
                DayFogStartM = 165.0f,
                CanopyNormalSmooth = 0.18f,
                CanopySSSStrength = 0.36f,

                // 8. 氛围与盛行风
                PrevailingWindYawDeg = 35.0f,
                CloudShadowStrength = 0.28f,
                CloudScaleM = 340.0f,
                GrassWaveSSS = 0.38f,
                WaterCausticsIntensity = 0.42f,

                // 9. 阵风、雪峰与后期活体特效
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

                // 10. 麦浪流场与双路丝绸高光
                GrassFlowStrength = 0.88f,
                GrassFlowScaleM = 12.0f,
                GrassRidgeContrast = 0.82f,
                GrassTurbulenceScaleM = 16.0f,
                GrassSilkSpecStrength = 0.78f,
                GrassSkySheenStrength = 0.52f,

                // 11. 构图留白与边缘藏缝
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

                // 12. 雪线绝生区与故事引导
                SnowlineNoFloraY = 11.5f,
                SteepRockNoFloraSlopeDeg = 34.0f,
                CragArmorClusterDensity = 1.00f,
                BankFloraClusterCoverage = 0.40f,
                ReedPlumeMaxSat = 0.34f,
                RoadsideStoryDensity = 0.65f,
                BarePatchBreakupStrength = 0.55f,
                StylizedSilhouetteSimplify = 0.35f,

                // 13. 草地距离防噪点缩放
                GrassDistRefM = s.GrassDistRefM,
                GrassWidthBaseScale = s.GrassWidthBaseScale,
                GrassWidthDistRate = s.GrassWidthDistRate,
                GrassWidthMinScale = s.GrassWidthMinScale,
                GrassWidthMaxScale = s.GrassWidthMaxScale,
                GrassHeightBaseScale = s.GrassHeightBaseScale,
                GrassHeightDistRate = s.GrassHeightDistRate,
                GrassHeightMinScale = s.GrassHeightMinScale,
                GrassHeightMaxScale = s.GrassHeightMaxScale,

                // 14. 全元素缓动与缩放
                GrassFadeStartAglM = s.GrassFadeStartAglM,
                GrassFadeEndAglM = s.GrassFadeEndAglM,
                AquaticFadeStartAglM = s.AquaticFadeStartAglM,
                AquaticFadeEndAglM = s.AquaticFadeEndAglM,
                MinorPropFadeStartAglM = s.MinorPropFadeStartAglM,
                MinorPropFadeEndAglM = s.MinorPropFadeEndAglM,
                TreeImpostorStartAglM = s.TreeImpostorStartAglM,
                TreeImpostorEndAglM = s.TreeImpostorEndAglM,
                TreeFadeStartAglM = s.TreeFadeStartAglM,
                TreeFadeEndAglM = s.TreeFadeEndAglM,
                MajorPropFadeStartAglM = s.MajorPropFadeStartAglM,
                MajorPropFadeEndAglM = s.MajorPropFadeEndAglM,
                WaterFarBlendStartAglM = s.WaterFarBlendStartAglM,
                WaterFarBlendEndAglM = s.WaterFarBlendEndAglM,
                GroundWorldTileScale = s.GroundWorldTileScale,
                GroundDetailFadeScale = s.GroundDetailFadeScale,
                GroundMacroBlendStrength = s.GroundMacroBlendStrength,
                GroundMicroGrainScale = s.GroundMicroGrainScale,
                TreeGlobalScaleMult = s.TreeGlobalScaleMult,
                RockGlobalScaleMult = s.RockGlobalScaleMult,
                MountainReliefBoost = s.MountainReliefBoost,

                // 15. 连续曲率与星球融接
                PlanetCurvatureStartAglM = s.PlanetCurvatureStartAglM,
                PlanetCurvatureFullAglM = s.PlanetCurvatureFullAglM,
                PlanetCurvatureRadiusM = s.PlanetCurvatureRadiusM,
                GroundToGlobeBlendStartAglM = s.GroundToGlobeBlendStartAglM,
                GroundToGlobeBlendEndAglM = s.GroundToGlobeBlendEndAglM,

                // 16. 稀疏云层与星球外观
                SparseCloudMinAglM = s.SparseCloudMinAglM,
                SparseCloudMaxAglM = s.SparseCloudMaxAglM,
                SparseCloudDensity = s.SparseCloudDensity,
                SparseCloudCoverage = s.SparseCloudCoverage,
                SparseCloudSoftness = s.SparseCloudSoftness,
                SparseCloudDriftSpeed = s.SparseCloudDriftSpeed,
                OrbitalCloudAltitudeRatio = s.OrbitalCloudAltitudeRatio,
                OrbitalCloudCoverage = s.OrbitalCloudCoverage,
                OrbitalCloudSwirlStrength = s.OrbitalCloudSwirlStrength,
                OrbitalCloudShadowStrength = s.OrbitalCloudShadowStrength,
                OrbitalDetailStrength = s.OrbitalDetailStrength,
                OrbitalMountainRelief = s.OrbitalMountainRelief,
                OrbitalOceanShallowBoost = s.OrbitalOceanShallowBoost,
                OrbitalOceanSpecStrength = s.OrbitalOceanSpecStrength,
                OrbitalAtmoIntensity = s.OrbitalAtmoIntensity,
                OrbitalAtmoThickness = s.OrbitalAtmoThickness,
                OrbitalAtmoFresnelPower = s.OrbitalAtmoFresnelPower,
                OrbitalLandSaturation = s.OrbitalLandSaturation,

                // 17. 真 3D 星球核心尺寸与细分
                RealPlanetRadiusM = s.RealPlanetRadiusM,
                RealPlanetLodDetail = s.RealPlanetLodDetail,
                RealPlanetCloudAltitudeM = s.RealPlanetCloudAltitudeM,
            };
        }

        public static TerrainWaterProfileSnapshot CreateDefaultWaterSnapshot()
        {
            return new TerrainWaterProfileSnapshot
            {
                StyleMode = WaterStyleMode.PhysicalRealisticStream,
                ClarityMode01 = 0.65f,
                EnableGerstnerAndTess = true,
                EnableWaveNormalMap = true,
                EnableRefractionDepthGuard = true,
                EnableDynamicInteract = true,
                EnableForwardCaustics = true,
                EnableDielectricFresnel = true,
                EnableSubmergeLens = true,
                CapillaryWaveStrength = 0.95f,
                ShoreWetClearcoatStrength = 0.92f,
                WaveAmplitudeMul = 1f,
                WaveNormalMul = 1f,
                GerstnerAmplitude = 0.115f,
                GerstnerSteepness = 0.48f,
                GerstnerWavelength = 5.6f,
                GerstnerSpeed = 1.24f,
                WaveNormalStrengthA = 0.60f,
                WaveNormalStrengthB = 0.44f,
                WaveNormalTilingA = 0.18f,
                WaveNormalTilingB = 0.46f,
                WaveScale = 0.74f,
                WaveNormalStrength = 0.36f,
                WaveMicroScale = 3.4f,
                WaveMicroStrength = 0.44f,
                TessMaxFactor = 6f,
                FlowSpeedMul = 1f,
                WaveSpeed = 1.12f,
                FlowNormalScale = 2.55f,
                FlowStreakStrength = 0.54f,
                ShoreFoamWidth = 0.28f,
                ShoreFoamStrength = 0.62f,
                SwashWaveSpeed = 1.55f,
                SwashFoamIntensity = 0.48f,
                ObstacleWakeStrength = 0.78f,
                ShoreFoamColor = new Color(0.92f, 0.96f, 0.98f, 0.85f),
                WetBandWidth = 0.55f,
                WetBandDarken = 0.28f,
                CrestFoamThreshold = 0.68f,
                CrestFoamStrength = 0.24f,
                ShallowColor = new Color(0.14f, 0.38f, 0.36f, 0.28f),
                DeepColor = new Color(0.03f, 0.14f, 0.19f, 0.92f),
                TurbidShallowColor = new Color(0.24f, 0.28f, 0.18f, 1f),
                TurbidDeepColor = new Color(0.08f, 0.12f, 0.08f, 1f),
                AlgaeMatColor = new Color(0.20f, 0.30f, 0.12f, 1f),
                CrestSSSColor = new Color(0.12f, 0.56f, 0.50f, 1f),
                CrestSSSStrength = 0.46f,
                AbsorptionCoeff = 0.62f,
                ShoreTransparentDepth = 0.88f,
                TurbidityStrength = 0.08f,
                AlgaeStrength = 0.0f,
                CausticsIntensity = 0.92f,
                CausticsChromatic = 0.008f,
                SpecRoughness = 0.024f,
                SpecIntensity = 2.15f,
                RefractionStrength = 0.020f,
            };
        }

        public static void ApplyFactoryTo(TerrainEcologyProfile profile)
        {
            if (profile == null) return;
            TerrainEcologyProfileSnapshot d = Ecology;
            profile.PresetLabel = d.PresetLabel;
            profile.CompositionStyleLabel = d.CompositionStyleLabel;
            profile._seamlessSchemaVersion = TerrainEcologyProfile.CurrentSeamlessSchemaVersion;

            profile.SoilMaxDepthM = d.SoilMaxDepthM;
            profile.SoilBareCutoffM = d.SoilBareCutoffM;
            profile.SoilTreeMinDepthM = d.SoilTreeMinDepthM;
            profile.SoilSlopeDecayLambda = d.SoilSlopeDecayLambda;
            profile.SoilCurvWeight = d.SoilCurvWeight;
            profile.BarePatchThreshold = d.BarePatchThreshold;
            profile.BareEdgeSharpness = d.BareEdgeSharpness;
            profile.ScreeClusterDensity = d.ScreeClusterDensity;

            profile.MeanderLagRatio = d.MeanderLagRatio;
            profile.CutbankMinBendCurv = d.CutbankMinBendCurv;
            profile.CutbankCavityAO = d.CutbankCavityAO;
            profile.CutbankWetRiseM = d.CutbankWetRiseM;
            profile.BarAnisoRatio = d.BarAnisoRatio;
            profile.BarFlowFreqAlong = d.BarFlowFreqAlong;
            profile.ActiveBedNoGrassHandM = d.ActiveBedNoGrassHandM;
            profile.ShoreWetDarken = d.ShoreWetDarken;
            profile.ShoreWetSmoothness = d.ShoreWetSmoothness;

            profile.CopseGridSizeM = d.CopseGridSizeM;
            profile.CopseDensityScale = d.CopseDensityScale;
            profile.CopseMaxTrees = d.CopseMaxTrees;
            profile.SelfThinningExclK = d.SelfThinningExclK;
            profile.AgeCohortCoreRatio = d.AgeCohortCoreRatio;
            profile.SaplingOuterScale = d.SaplingOuterScale;
            profile.RiparianWillowWeight = d.RiparianWillowWeight;
            profile.BirchPioneerWeight = d.BirchPioneerWeight;
            profile.UplandPineWeight = d.UplandPineWeight;

            profile.CanopyGrassSuppressMax = d.CanopyGrassSuppressMax;
            profile.CanopyDriplineExpand = d.CanopyDriplineExpand;
            profile.UnderstoryLitterGain = d.UnderstoryLitterGain;
            profile.UnderstoryMossBoost = d.UnderstoryMossBoost;
            profile.UnderstoryAO = d.UnderstoryAO;
            profile.DeadwoodRatio = d.DeadwoodRatio;
            profile.NurseLogMossWeight = d.NurseLogMossWeight;

            profile.GrassRing0DensityMult = d.GrassRing0DensityMult;
            profile.GrassRing0RadiusM = d.GrassRing0RadiusM;
            profile.GrassRing1RadiusM = d.GrassRing1RadiusM;
            profile.WildWheatRatio = d.WildWheatRatio;
            profile.RiparianSedgeDensity = d.RiparianSedgeDensity;
            profile.WildflowerDriftDensity = d.WildflowerDriftDensity;
            profile.EcotoneForbBoost = d.EcotoneForbBoost;
            profile.NurseRockHeightBoost = d.NurseRockHeightBoost;

            profile.RoadHalfGaugeM = d.RoadHalfGaugeM;
            profile.RoadRutHalfWidthM = d.RoadRutHalfWidthM;
            profile.RoadBasePersist = d.RoadBasePersist;
            profile.RoadGrassEncroachM = d.RoadGrassEncroachM;
            profile.RoadRutGrassSuppress = d.RoadRutGrassSuppress;
            profile.WorldAbandonYears = d.WorldAbandonYears;
            profile.RuinMossStrength = d.RuinMossStrength;

            profile.PostSaturation = d.PostSaturation;
            profile.PostContrast = d.PostContrast;
            profile.SunIntensity = d.SunIntensity;
            profile.ShadowBlueShift = d.ShadowBlueShift;
            profile.DayFogStartM = d.DayFogStartM;
            profile.CanopyNormalSmooth = d.CanopyNormalSmooth;
            profile.CanopySSSStrength = d.CanopySSSStrength;

            profile.PrevailingWindYawDeg = d.PrevailingWindYawDeg;
            profile.CloudShadowStrength = d.CloudShadowStrength;
            profile.CloudScaleM = d.CloudScaleM;
            profile.GrassWaveSSS = d.GrassWaveSSS;
            profile.WaterCausticsIntensity = d.WaterCausticsIntensity;

            profile.WindBaseLean = d.WindBaseLean;
            profile.WindGustStrength = d.WindGustStrength;
            profile.WindGustSpeed = d.WindGustSpeed;
            profile.WindMaxDeflectDeg = d.WindMaxDeflectDeg;
            profile.WindDriftSpeed = d.WindDriftSpeed;
            profile.AlpineSnowLineY = d.AlpineSnowLineY;
            profile.AlpineSnowSlopeMax = d.AlpineSnowSlopeMax;
            profile.AlpineSnowStrength = d.AlpineSnowStrength;
            profile.AlpineRockFacetStrength = d.AlpineRockFacetStrength;
            profile.HeightFogFalloff = d.HeightFogFalloff;
            profile.HeightFogMaxOpacity = d.HeightFogMaxOpacity;
            profile.PostExposure = d.PostExposure;
            profile.PostBloomIntensity = d.PostBloomIntensity;
            profile.PostVignetteIntensity = d.PostVignetteIntensity;
            profile.AmbientLeavesDensity = d.AmbientLeavesDensity;
            profile.AmbientTumbleweedDensity = d.AmbientTumbleweedDensity;

            profile.GrassFlowStrength = d.GrassFlowStrength;
            profile.GrassFlowScaleM = d.GrassFlowScaleM;
            profile.GrassRidgeContrast = d.GrassRidgeContrast;
            profile.GrassTurbulenceScaleM = d.GrassTurbulenceScaleM;
            profile.GrassSilkSpecStrength = d.GrassSilkSpecStrength;
            profile.GrassSkySheenStrength = d.GrassSkySheenStrength;

            profile.OpenMeadowWhitespaceRatio = d.OpenMeadowWhitespaceRatio;
            profile.EdgeAnchorClustering = d.EdgeAnchorClustering;
            profile.ForestTierHeightSpread = d.ForestTierHeightSpread;
            profile.ForestEdgeShrubSkirtRatio = d.ForestEdgeShrubSkirtRatio;
            profile.CutbankTopHideRatio = d.CutbankTopHideRatio;
            profile.CutbankBaseRubbleDensity = d.CutbankBaseRubbleDensity;
            profile.CutbankSaturationScale = d.CutbankSaturationScale;
            profile.CutbankMinAmbientFloor = d.CutbankMinAmbientFloor;
            profile.RockClusterMinChildren = d.RockClusterMinChildren;
            profile.RockRoadClearanceM = d.RockRoadClearanceM;

            profile.SnowlineNoFloraY = d.SnowlineNoFloraY;
            profile.SteepRockNoFloraSlopeDeg = d.SteepRockNoFloraSlopeDeg;
            profile.CragArmorClusterDensity = d.CragArmorClusterDensity;
            profile.BankFloraClusterCoverage = d.BankFloraClusterCoverage;
            profile.ReedPlumeMaxSat = d.ReedPlumeMaxSat;
            profile.RoadsideStoryDensity = d.RoadsideStoryDensity;
            profile.BarePatchBreakupStrength = d.BarePatchBreakupStrength;
            profile.StylizedSilhouetteSimplify = d.StylizedSilhouetteSimplify;

            profile.GrassDistRefM = d.GrassDistRefM;
            profile.GrassWidthBaseScale = d.GrassWidthBaseScale;
            profile.GrassWidthDistRate = d.GrassWidthDistRate;
            profile.GrassWidthMinScale = d.GrassWidthMinScale;
            profile.GrassWidthMaxScale = d.GrassWidthMaxScale;
            profile.GrassHeightBaseScale = d.GrassHeightBaseScale;
            profile.GrassHeightDistRate = d.GrassHeightDistRate;
            profile.GrassHeightMinScale = d.GrassHeightMinScale;
            profile.GrassHeightMaxScale = d.GrassHeightMaxScale;

            profile.GrassFadeStartAglM = d.GrassFadeStartAglM;
            profile.GrassFadeEndAglM = d.GrassFadeEndAglM;
            profile.AquaticFadeStartAglM = d.AquaticFadeStartAglM;
            profile.AquaticFadeEndAglM = d.AquaticFadeEndAglM;
            profile.MinorPropFadeStartAglM = d.MinorPropFadeStartAglM;
            profile.MinorPropFadeEndAglM = d.MinorPropFadeEndAglM;
            profile.TreeImpostorStartAglM = d.TreeImpostorStartAglM;
            profile.TreeImpostorEndAglM = d.TreeImpostorEndAglM;
            profile.TreeFadeStartAglM = d.TreeFadeStartAglM;
            profile.TreeFadeEndAglM = d.TreeFadeEndAglM;
            profile.MajorPropFadeStartAglM = d.MajorPropFadeStartAglM;
            profile.MajorPropFadeEndAglM = d.MajorPropFadeEndAglM;
            profile.WaterFarBlendStartAglM = d.WaterFarBlendStartAglM;
            profile.WaterFarBlendEndAglM = d.WaterFarBlendEndAglM;
            profile.GroundWorldTileScale = d.GroundWorldTileScale;
            profile.GroundDetailFadeScale = d.GroundDetailFadeScale;
            profile.GroundMacroBlendStrength = d.GroundMacroBlendStrength;
            profile.GroundMicroGrainScale = d.GroundMicroGrainScale;
            profile.TreeGlobalScaleMult = d.TreeGlobalScaleMult;
            profile.RockGlobalScaleMult = d.RockGlobalScaleMult;
            profile.MountainReliefBoost = d.MountainReliefBoost;

            profile.PlanetCurvatureStartAglM = d.PlanetCurvatureStartAglM;
            profile.PlanetCurvatureFullAglM = d.PlanetCurvatureFullAglM;
            profile.PlanetCurvatureRadiusM = d.PlanetCurvatureRadiusM;
            profile.GroundToGlobeBlendStartAglM = d.GroundToGlobeBlendStartAglM;
            profile.GroundToGlobeBlendEndAglM = d.GroundToGlobeBlendEndAglM;

            profile.SparseCloudMinAglM = d.SparseCloudMinAglM;
            profile.SparseCloudMaxAglM = d.SparseCloudMaxAglM;
            profile.SparseCloudDensity = d.SparseCloudDensity;
            profile.SparseCloudCoverage = d.SparseCloudCoverage;
            profile.SparseCloudSoftness = d.SparseCloudSoftness;
            profile.SparseCloudDriftSpeed = d.SparseCloudDriftSpeed;
            profile.OrbitalCloudAltitudeRatio = d.OrbitalCloudAltitudeRatio;
            profile.OrbitalCloudCoverage = d.OrbitalCloudCoverage;
            profile.OrbitalCloudSwirlStrength = d.OrbitalCloudSwirlStrength;
            profile.OrbitalCloudShadowStrength = d.OrbitalCloudShadowStrength;
            profile.OrbitalDetailStrength = d.OrbitalDetailStrength;
            profile.OrbitalMountainRelief = d.OrbitalMountainRelief;
            profile.OrbitalOceanShallowBoost = d.OrbitalOceanShallowBoost;
            profile.OrbitalOceanSpecStrength = d.OrbitalOceanSpecStrength;
            profile.OrbitalAtmoIntensity = d.OrbitalAtmoIntensity;
            profile.OrbitalAtmoThickness = d.OrbitalAtmoThickness;
            profile.OrbitalAtmoFresnelPower = d.OrbitalAtmoFresnelPower;
            profile.OrbitalLandSaturation = d.OrbitalLandSaturation;

            profile.RealPlanetRadiusM = d.RealPlanetRadiusM;
            profile.RealPlanetLodDetail = d.RealPlanetLodDetail;
            profile.RealPlanetCloudAltitudeM = d.RealPlanetCloudAltitudeM;
        }

        public static void ApplyFactoryTo(TerrainWaterProfile water)
        {
            if (water == null) return;
            TerrainWaterProfileSnapshot d = Water;
            water.StyleMode = d.StyleMode;
            water.ClarityMode01 = d.ClarityMode01;
            water.EnableGerstnerAndTess = d.EnableGerstnerAndTess;
            water.EnableWaveNormalMap = d.EnableWaveNormalMap;
            water.EnableRefractionDepthGuard = d.EnableRefractionDepthGuard;
            water.EnableDynamicInteract = d.EnableDynamicInteract;
            water.EnableForwardCaustics = d.EnableForwardCaustics;
            water.EnableDielectricFresnel = d.EnableDielectricFresnel;
            water.EnableSubmergeLens = d.EnableSubmergeLens;
            water.CapillaryWaveStrength = d.CapillaryWaveStrength;
            water.ShoreWetClearcoatStrength = d.ShoreWetClearcoatStrength;
            water.WaveAmplitudeMul = d.WaveAmplitudeMul;
            water.WaveNormalMul = d.WaveNormalMul;
            water.GerstnerAmplitude = d.GerstnerAmplitude;
            water.GerstnerSteepness = d.GerstnerSteepness;
            water.GerstnerWavelength = d.GerstnerWavelength;
            water.GerstnerSpeed = d.GerstnerSpeed;
            water.WaveNormalStrengthA = d.WaveNormalStrengthA;
            water.WaveNormalStrengthB = d.WaveNormalStrengthB;
            water.WaveNormalTilingA = d.WaveNormalTilingA;
            water.WaveNormalTilingB = d.WaveNormalTilingB;
            water.WaveScale = d.WaveScale;
            water.WaveNormalStrength = d.WaveNormalStrength;
            water.WaveMicroScale = d.WaveMicroScale;
            water.WaveMicroStrength = d.WaveMicroStrength;
            water.TessMaxFactor = d.TessMaxFactor;
            water.FlowSpeedMul = d.FlowSpeedMul;
            water.WaveSpeed = d.WaveSpeed;
            water.FlowNormalScale = d.FlowNormalScale;
            water.FlowStreakStrength = d.FlowStreakStrength;
            water.ShoreFoamWidth = d.ShoreFoamWidth;
            water.ShoreFoamStrength = d.ShoreFoamStrength;
            water.SwashWaveSpeed = d.SwashWaveSpeed;
            water.SwashFoamIntensity = d.SwashFoamIntensity;
            water.ObstacleWakeStrength = d.ObstacleWakeStrength;
            water.ShoreFoamColor = d.ShoreFoamColor;
            water.WetBandWidth = d.WetBandWidth;
            water.WetBandDarken = d.WetBandDarken;
            water.CrestFoamThreshold = d.CrestFoamThreshold;
            water.CrestFoamStrength = d.CrestFoamStrength;
            water.ShallowColor = d.ShallowColor;
            water.DeepColor = d.DeepColor;
            water.TurbidShallowColor = d.TurbidShallowColor;
            water.TurbidDeepColor = d.TurbidDeepColor;
            water.AlgaeMatColor = d.AlgaeMatColor;
            water.CrestSSSColor = d.CrestSSSColor;
            water.CrestSSSStrength = d.CrestSSSStrength;
            water.AbsorptionCoeff = d.AbsorptionCoeff;
            water.ShoreTransparentDepth = d.ShoreTransparentDepth;
            water.TurbidityStrength = d.TurbidityStrength;
            water.AlgaeStrength = d.AlgaeStrength;
            water.CausticsIntensity = d.CausticsIntensity;
            water.CausticsChromatic = d.CausticsChromatic;
            water.SpecRoughness = d.SpecRoughness;
            water.SpecIntensity = d.SpecIntensity;
            water.RefractionStrength = d.RefractionStrength;
        }

        public static bool IsModified(float current, float factory, float eps = 1e-4f)
        {
            if (float.IsNaN(current) || float.IsInfinity(current)) return true;
            return Mathf.Abs(current - factory) > eps;
        }

        public static bool IsModified(int current, int factory) => current != factory;

        public static bool IsModified(bool current, bool factory) => current != factory;

        public static bool IsModified(WaterStyleMode current, WaterStyleMode factory) => current != factory;

        public static bool IsModified(Color current, Color factory, float eps = 1e-3f)
        {
            return Mathf.Abs(current.r - factory.r) > eps ||
                   Mathf.Abs(current.g - factory.g) > eps ||
                   Mathf.Abs(current.b - factory.b) > eps ||
                   Mathf.Abs(current.a - factory.a) > eps;
        }
    }
}
