using BinGames.Sim.TerrainEcologyKit;
using BinGames.TerrainVisual.GenV6;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 桥接纯视觉层 TerrainEcologyProfile (BinGames.TerrainVisual) 与 Burst 共享参数槽 TerrainEcologyParamsBlittable (BinGames.Sim)。
    /// 保持 BinGames.TerrainVisual 零 BinGames.Sim 依赖，维持工程零循环引用与可独立移植性。
    /// </summary>
    public static class TerrainEcologyProfileBridge
    {
        public static TerrainEcologyParamsBlittable ToBlittable(TerrainEcologyProfile profile)
        {
            if (profile == null) return TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            var p = new TerrainEcologyParamsBlittable
            {
                Initialized = 1,
                SoilMaxDepthM = profile.SoilMaxDepthM,
                SoilBareCutoffM = profile.SoilBareCutoffM,
                SoilTreeMinDepthM = profile.SoilTreeMinDepthM,
                SoilSlopeDecayLambda = profile.SoilSlopeDecayLambda,
                SoilCurvWeight = profile.SoilCurvWeight,
                BarePatchThreshold = profile.BarePatchThreshold,
                BareEdgeSharpness = profile.BareEdgeSharpness,
                ScreeClusterDensity = profile.ScreeClusterDensity,
                MeanderLagRatio = profile.MeanderLagRatio,
                CutbankMinBendCurv = profile.CutbankMinBendCurv,
                CutbankCavityAO = profile.CutbankCavityAO,
                CutbankWetRiseM = profile.CutbankWetRiseM,
                BarAnisoRatio = profile.BarAnisoRatio,
                BarFlowFreqAlong = profile.BarFlowFreqAlong,
                ActiveBedNoGrassHandM = profile.ActiveBedNoGrassHandM,
                ShoreWetDarken = profile.ShoreWetDarken,
                ShoreWetSmoothness = profile.ShoreWetSmoothness,
                CopseGridSizeM = profile.CopseGridSizeM,
                CopseDensityScale = profile.CopseDensityScale,
                CopseMaxTrees = profile.CopseMaxTrees,
                SelfThinningExclK = profile.SelfThinningExclK,
                AgeCohortCoreRatio = profile.AgeCohortCoreRatio,
                SaplingOuterScale = profile.SaplingOuterScale,
                RiparianWillowWeight = profile.RiparianWillowWeight,
                BirchPioneerWeight = profile.BirchPioneerWeight,
                UplandPineWeight = profile.UplandPineWeight,
                CanopyGrassSuppressMax = profile.CanopyGrassSuppressMax,
                CanopyDriplineExpand = profile.CanopyDriplineExpand,
                UnderstoryLitterGain = profile.UnderstoryLitterGain,
                UnderstoryMossBoost = profile.UnderstoryMossBoost,
                UnderstoryAO = profile.UnderstoryAO,
                DeadwoodRatio = profile.DeadwoodRatio,
                NurseLogMossWeight = profile.NurseLogMossWeight,
                GrassRing0DensityMult = profile.GrassRing0DensityMult,
                GrassRing0RadiusM = profile.GrassRing0RadiusM,
                GrassRing1RadiusM = profile.GrassRing1RadiusM,
                WildWheatRatio = profile.WildWheatRatio,
                RiparianSedgeDensity = profile.RiparianSedgeDensity,
                WildflowerDriftDensity = profile.WildflowerDriftDensity,
                EcotoneForbBoost = profile.EcotoneForbBoost,
                NurseRockHeightBoost = profile.NurseRockHeightBoost,
                RoadHalfGaugeM = profile.RoadHalfGaugeM,
                RoadRutHalfWidthM = profile.RoadRutHalfWidthM,
                RoadBasePersist = profile.RoadBasePersist,
                RoadGrassEncroachM = profile.RoadGrassEncroachM,
                RoadRutGrassSuppress = profile.RoadRutGrassSuppress,
                WorldAbandonYears = profile.WorldAbandonYears,
                RuinMossStrength = profile.RuinMossStrength,
                PostSaturation = profile.PostSaturation,
                PostContrast = profile.PostContrast,
                SunIntensity = profile.SunIntensity,
                ShadowBlueShift = profile.ShadowBlueShift,
                DayFogStartM = profile.DayFogStartM,
                CanopyNormalSmooth = profile.CanopyNormalSmooth,
                CanopySSSStrength = profile.CanopySSSStrength,
                PrevailingWindYawDeg = profile.PrevailingWindYawDeg,
                CloudShadowStrength = profile.CloudShadowStrength,
                CloudScaleM = profile.CloudScaleM,
                GrassWaveSSS = profile.GrassWaveSSS,
                WaterCausticsIntensity = profile.WaterCausticsIntensity,
                WindBaseLean = profile.WindBaseLean,
                WindGustStrength = profile.WindGustStrength,
                WindGustSpeed = profile.WindGustSpeed,
                WindMaxDeflectDeg = profile.WindMaxDeflectDeg,
                WindDriftSpeed = profile.WindDriftSpeed,
                AlpineSnowLineY = profile.AlpineSnowLineY,
                AlpineSnowSlopeMax = profile.AlpineSnowSlopeMax,
                AlpineSnowStrength = profile.AlpineSnowStrength,
                AlpineRockFacetStrength = profile.AlpineRockFacetStrength,
                HeightFogFalloff = profile.HeightFogFalloff,
                HeightFogMaxOpacity = profile.HeightFogMaxOpacity,
                PostExposure = profile.PostExposure,
                PostBloomIntensity = profile.PostBloomIntensity,
                PostVignetteIntensity = profile.PostVignetteIntensity,
                AmbientLeavesDensity = profile.AmbientLeavesDensity,
                AmbientTumbleweedDensity = profile.AmbientTumbleweedDensity,
                GrassFlowStrength = profile.GrassFlowStrength,
                GrassFlowScaleM = profile.GrassFlowScaleM,
                GrassRidgeContrast = profile.GrassRidgeContrast,
                GrassTurbulenceScaleM = profile.GrassTurbulenceScaleM,
                GrassSilkSpecStrength = profile.GrassSilkSpecStrength,
                GrassSkySheenStrength = profile.GrassSkySheenStrength,
                OpenMeadowWhitespaceRatio = profile.OpenMeadowWhitespaceRatio,
                EdgeAnchorClustering = profile.EdgeAnchorClustering,
                ForestTierHeightSpread = profile.ForestTierHeightSpread,
                ForestEdgeShrubSkirtRatio = profile.ForestEdgeShrubSkirtRatio,
                CutbankTopHideRatio = profile.CutbankTopHideRatio,
                CutbankBaseRubbleDensity = profile.CutbankBaseRubbleDensity,
                CutbankSaturationScale = profile.CutbankSaturationScale,
                CutbankMinAmbientFloor = profile.CutbankMinAmbientFloor,
                RockClusterMinChildren = profile.RockClusterMinChildren,
                RockRoadClearanceM = profile.RockRoadClearanceM,
                SnowlineNoFloraY = profile.SnowlineNoFloraY,
                SteepRockNoFloraSlopeDeg = profile.SteepRockNoFloraSlopeDeg,
                CragArmorClusterDensity = profile.CragArmorClusterDensity,
                BankFloraClusterCoverage = profile.BankFloraClusterCoverage,
                ReedPlumeMaxSat = profile.ReedPlumeMaxSat,
                RoadsideStoryDensity = profile.RoadsideStoryDensity,
                BarePatchBreakupStrength = profile.BarePatchBreakupStrength,
                StylizedSilhouetteSimplify = profile.StylizedSilhouetteSimplify,
            };
            return p.Sanitized();
        }

        public static void PushBlittableLiveGlobals(in TerrainEcologyParamsBlittable raw)
        {
            TerrainEcologyParamsBlittable p = raw.Sanitized();
            TerrainEcologyProfile.PushLiveShaderGlobals(
                p.SoilBareCutoffM, p.BarePatchThreshold, p.BareEdgeSharpness,
                p.CutbankCavityAO, p.CutbankWetRiseM, p.BarAnisoRatio, p.BarFlowFreqAlong,
                p.ActiveBedNoGrassHandM, p.ShoreWetDarken, p.ShoreWetSmoothness,
                p.UnderstoryLitterGain, p.UnderstoryMossBoost, p.UnderstoryAO, p.NurseLogMossWeight,
                p.GrassRing0RadiusM, p.GrassRing1RadiusM,
                p.RoadHalfGaugeM, p.RoadRutHalfWidthM, p.RoadBasePersist, p.RoadGrassEncroachM, p.RuinMossStrength,
                p.PostSaturation, p.PostContrast, p.SunIntensity, p.ShadowBlueShift, p.DayFogStartM,
                p.CanopyNormalSmooth, p.CanopySSSStrength,
                p.PrevailingWindYawDeg, p.CloudShadowStrength, p.CloudScaleM, p.GrassWaveSSS, p.WaterCausticsIntensity,
                p.WindBaseLean, p.WindGustStrength, p.WindGustSpeed, p.WindMaxDeflectDeg, p.WindDriftSpeed,
                p.AlpineSnowLineY, p.AlpineSnowSlopeMax, p.AlpineSnowStrength, p.AlpineRockFacetStrength,
                p.HeightFogFalloff, p.HeightFogMaxOpacity,
                p.GrassFlowStrength, p.GrassFlowScaleM, p.GrassRidgeContrast, p.GrassTurbulenceScaleM,
                p.GrassSilkSpecStrength, p.GrassSkySheenStrength,
                p.CutbankSaturationScale, p.CutbankMinAmbientFloor, p.ReedPlumeMaxSat,
                p.BarePatchBreakupStrength, p.StylizedSilhouetteSimplify);
        }

        public static TerrainEcologyParamsBlittable SyncToRuntime(TerrainEcologyProfile profile)
        {
            TerrainEcologyParamsBlittable b = ToBlittable(profile);
            TerrainEcologySharedParams.Set(in b);
            PushBlittableLiveGlobals(in b);
            return b;
        }
    }
}
