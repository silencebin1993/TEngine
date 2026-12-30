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
                p.PrevailingWindYawDeg, p.CloudShadowStrength, p.CloudScaleM, p.GrassWaveSSS, p.WaterCausticsIntensity);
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
