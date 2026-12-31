using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 零 GC 星球氛围与暖金斜射光照每帧快照（供阶段 2 与 DayNightLighting / WeatherView 统一无冲突合成）。
    /// </summary>
    public struct AtmosphereLightingSnapshot
    {
        public Quaternion SunRotation;
        public Color SunColor;
        public float SunIntensity;
        public float SunElevationDeg;
        public float SunAzimuthDeg;
        public Color AmbientSky;
        public Color AmbientEquator;
        public Color AmbientGround;
        public Color FogColor;
        public float FogLinearStart;
        public float FogLinearEnd;
        public float DaylightFactor01;
        public float BrightDay01;
        public float EmissionPreservation; // >= 0.90（红线：严禁压暗 Emission）
    }

    /// <summary>
    /// 星球六时刻暖金斜射太阳角度 / 色温 / 三色环境光 / 地平线雾与程序天空盒（BinGames/PL_ProceduralSky）统一驱动器。
    /// 严守：
    /// - 任何昼夜与雾效绝不压暗单位与地标 Emission（MinEmissionRatioAtNight >= 0.90）；
    /// - 晴天使用匹配 FarRing 的线性地平线雾（115~420m），恶劣天气时自动让位给 WeatherView 指数雾且天空盒地平线色无缝跟踪当前雾色；
    /// - 同步推送 _TerrainSkyZenithColor / _TerrainSkyHorizonColor 供 PlanetWaterV6 物理天空反射消费。
    /// </summary>
    public sealed class TerrainV6AtmosphereDriver : IDisposable
    {
        public const string ProceduralSkyShaderName = "BinGames/PL_ProceduralSky";

        private static readonly int PropSkyZenithGlobal = Shader.PropertyToID("_TerrainSkyZenithColor");
        private static readonly int PropSkyHorizonGlobal = Shader.PropertyToID("_TerrainSkyHorizonColor");
        private static readonly int PropCloudShadowStrength = Shader.PropertyToID("_TerrainCloudShadowStrength");
        private static readonly int PropZenithColor = Shader.PropertyToID("_ZenithColor");
        private static readonly int PropMidSkyColor = Shader.PropertyToID("_MidSkyColor");
        private static readonly int PropHorizonColor = Shader.PropertyToID("_HorizonColor");
        private static readonly int PropGroundColor = Shader.PropertyToID("_GroundColor");
        private static readonly int PropSunDir = Shader.PropertyToID("_SunDir");
        private static readonly int PropSunColor = Shader.PropertyToID("_SunColor");
        private static readonly int PropMieStrength = Shader.PropertyToID("_MieStrength");
        private static readonly int PropCloudColor = Shader.PropertyToID("_CloudColor");
        private static readonly int PropCloudCoverage = Shader.PropertyToID("_CloudCoverage");
        private static readonly int PropStarFade = Shader.PropertyToID("_StarFade");

        private static readonly PlanetLightingPreset BrightGoldenDefault = new PlanetLightingPreset
        {
            SunDayColor = new Color(1.0f, 0.96f, 0.89f, 1.0f),
            SunDuskColor = new Color(1.0f, 0.86f, 0.68f, 1.0f),
            SunNightColor = new Color(0.50f, 0.66f, 0.92f, 1.0f),
            SunDayIntensity = 3.05f,
            SunNightIntensity = 0.36f,
            SunAzimuthStartDeg = 128f,
            SunAzimuthEndDeg = 148f,
            AmbientSkyColor = new Color(0.46f, 0.60f, 0.80f, 1.0f),
            AmbientEquatorColor = new Color(0.54f, 0.58f, 0.60f, 1.0f),
            AmbientGroundColor = new Color(0.30f, 0.29f, 0.25f, 1.0f),
            FogLinearStart = 165f,
            FogLinearEnd = 520f,
            AmbientDustAlpha = 0.08f,
        };

        private Color _currentFogColor = new Color(0.68f, 0.76f, 0.84f, 1f);
        private float _currentSunElevDeg = 18.0f;
        private float _currentSunAzimDeg = 142f;
        private byte _lastBiomeId = 255;
        private float _blendTimer = 1f;
        private BiomeAtmosphereOverride _fromOverride;
        private BiomeAtmosphereOverride _toOverride;
        private AtmosphereLightingSnapshot _snapshot;
        private Material _ownedSkyboxMat;
        private bool _disposed;

        public float EffectiveEmissionPreservation { get; private set; } = 0.92f;
        public Color CurrentFogColor => _currentFogColor;
        public float CurrentSunElevationDeg => _currentSunElevDeg;
        public float CurrentSunAzimuthDeg => _currentSunAzimDeg;
        public AtmosphereLightingSnapshot CurrentSnapshot => _snapshot;

        public void Update(
            PlanetAtmosphereProfile profile,
            ITerrainVisualTheme theme,
            byte currentBiomeId,
            float normalizedTimeOfDay01,
            float deltaTime,
            Light directionalSun = null)
        {
            PlanetLightingPreset preset = (theme is TerrainVisualThemeResolver resolver && resolver.LightingPreset.SunDayIntensity >= 1.65f)
                ? resolver.LightingPreset
                : BrightGoldenDefault;
            Update(profile, theme, preset, currentBiomeId, normalizedTimeOfDay01, deltaTime, directionalSun);
        }

        public void Update(
            PlanetAtmosphereProfile profile,
            ITerrainVisualTheme theme,
            PlanetLightingPreset lighting,
            byte currentBiomeId,
            float normalizedTimeOfDay01,
            float deltaTime,
            Light directionalSun = null)
        {
            float t = Mathf.Repeat(normalizedTimeOfDay01, 1.0f);
            float dayFactor = Mathf.Clamp01(Mathf.Sin(t * Mathf.PI)); // 0=夜, 1=午后黄金主光

            EffectiveEmissionPreservation = Mathf.Clamp(profile.MinEmissionRatioAtNight, 0.90f, 1.0f);

            // 电影级 17°~19° 暖金下午斜阳锁定（黄金默认 18°，拉出硬朗立体长阴影，冷蓝灰阴影暗部通透不发绿发闷）
            float sunriseDeg = (profile.SunriseAngleDeg >= 17f && profile.SunriseAngleDeg <= 19f) ? profile.SunriseAngleDeg : 17.2f;
            float goldenPeakDeg = (profile.NoonAngleDeg >= 17f && profile.NoonAngleDeg <= 19f) ? profile.NoonAngleDeg : 19.0f;
            float sunsetDeg = (profile.SunsetAngleDeg >= 17f && profile.SunsetAngleDeg <= 19f) ? profile.SunsetAngleDeg : 17.0f;

            float targetElev = t <= 0.5f
                ? Mathf.Lerp(sunriseDeg, goldenPeakDeg, Mathf.SmoothStep(0f, 1f, t * 2f))
                : Mathf.Lerp(goldenPeakDeg, sunsetDeg, Mathf.SmoothStep(0f, 1f, (t - 0.5f) * 2f));
            targetElev = Mathf.Clamp(targetElev, 17.0f, 19.0f);

            float azStart = lighting.SunAzimuthStartDeg > 0.1f ? lighting.SunAzimuthStartDeg : 128f;
            float azEnd = lighting.SunAzimuthEndDeg > 0.1f ? lighting.SunAzimuthEndDeg : 148f;
            float targetAzim = Mathf.Lerp(azStart, azEnd, t);

            Color dayFogFallback = (profile.DayFogColor.a > 0.001f && profile.DayFogColor.b >= 0.78f)
                ? profile.DayFogColor
                : new Color(0.68f, 0.76f, 0.84f, 1f);
            Color nightFogFallback = profile.NightFogColor.a > 0.001f
                ? profile.NightFogColor
                : new Color(0.08f, 0.11f, 0.16f, 1f);
            float brightDay = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.08f, 0.68f, dayFactor));
            Color baseFog = Color.Lerp(nightFogFallback, dayFogFallback, brightDay);

            if (currentBiomeId != _lastBiomeId)
            {
                _lastBiomeId = currentBiomeId;
                _fromOverride = _toOverride;
                if (theme == null || !theme.TryResolveBiomeTint(currentBiomeId, out _, out _toOverride))
                {
                    _toOverride = DefaultBiomeOverride(currentBiomeId);
                }
                _blendTimer = 0f;
            }

            float blendDur = Mathf.Max(2.0f, _toOverride.BlendDurationSeconds);
            if (_blendTimer < 1f)
            {
                _blendTimer = Mathf.Min(1f, _blendTimer + Mathf.Max(0f, deltaTime) / blendDur);
            }

            Color bioTint = Color.Lerp(
                _fromOverride.FogTint.a > 0.001f ? _fromOverride.FogTint : Color.white,
                _toOverride.FogTint.a > 0.001f ? _toOverride.FogTint : Color.white,
                _blendTimer);
            float sunTempShift = Mathf.Lerp(_fromOverride.SunTempShift, _toOverride.SunTempShift, _blendTimer);

            _currentFogColor = baseFog * Color.Lerp(Color.white, bioTint, 0.35f);
            float lerpK = deltaTime > 0f ? Mathf.Clamp01(deltaTime * 4f) : 1f;
            _currentSunElevDeg = Mathf.Lerp(_currentSunElevDeg, targetElev, lerpK);
            _currentSunAzimDeg = Mathf.Lerp(_currentSunAzimDeg, targetAzim, lerpK);

            float twilightBand = Mathf.Clamp01(1f - Mathf.Abs(dayFactor - 0.35f) * 2.8f);
            Color daySun = Color.Lerp(lighting.SunDayColor, lighting.SunDuskColor, twilightBand * 0.45f);
            Color sunCol = Color.Lerp(lighting.SunNightColor, daySun, brightDay);
            if (Mathf.Abs(sunTempShift) > 0.001f)
            {
                Color shiftTarget = sunTempShift > 0f ? lighting.SunDuskColor : lighting.SunNightColor;
                sunCol = Color.Lerp(sunCol, shiftTarget, Mathf.Clamp01(Mathf.Abs(sunTempShift) * 0.20f));
            }
            TerrainEcologyProfile eco = TerrainEcologyProfile.ActiveProfile;
            float ecoSunDayInt = eco != null ? Mathf.Clamp(eco.SunIntensity, 1.8f, 4.0f) : (lighting.SunDayIntensity > 0f ? lighting.SunDayIntensity : 3.05f);
            float sunIntensity = Mathf.Lerp(
                lighting.SunNightIntensity > 0f ? lighting.SunNightIntensity : 0.36f,
                ecoSunDayInt,
                brightDay);

            float shadowBlue = eco != null ? Mathf.Clamp(eco.ShadowBlueShift, 0.0f, 1.2f) : 0.32f;
            float blueShift01 = Mathf.Clamp01(shadowBlue / 1.0f);
            Color dayAmbSky = Color.Lerp(new Color(0.52f, 0.60f, 0.70f, 1f), lighting.AmbientSkyColor, Mathf.Lerp(0.55f, 1.15f, blueShift01));
            Color dayAmbEq = Color.Lerp(new Color(0.56f, 0.58f, 0.60f, 1f), lighting.AmbientEquatorColor, Mathf.Lerp(0.55f, 1.15f, blueShift01));
            Color dayAmbGnd = Color.Lerp(new Color(0.31f, 0.30f, 0.27f, 1f), lighting.AmbientGroundColor, Mathf.Lerp(0.55f, 1.15f, blueShift01));

            Color ambSky = Color.Lerp(new Color(0.16f, 0.21f, 0.30f), dayAmbSky, brightDay);
            Color ambEq = Color.Lerp(new Color(0.12f, 0.16f, 0.24f), dayAmbEq, brightDay);
            Color ambGnd = Color.Lerp(new Color(0.08f, 0.10f, 0.15f), dayAmbGnd, brightDay);
            Quaternion sunRot = Quaternion.Euler(_currentSunElevDeg, _currentSunAzimDeg, 0f);

            // 晴天雾距推远至 165~520m（优先读取实时生态配置 DayFogStartM，3A 写实通透明朗同时无缝隐入 FarRing 远山）
            float fogStart = eco != null
                ? Mathf.Clamp(eco.DayFogStartM, 60f, 260f)
                : ((lighting.FogLinearStart > 1f && lighting.FogLinearStart <= 240f) ? lighting.FogLinearStart : 165f);
            float fogEnd = Mathf.Max(fogStart + 280f, (lighting.FogLinearEnd >= 400f) ? lighting.FogLinearEnd : 520f);

            _snapshot = new AtmosphereLightingSnapshot
            {
                SunRotation = sunRot,
                SunColor = sunCol,
                SunIntensity = sunIntensity,
                SunElevationDeg = _currentSunElevDeg,
                SunAzimuthDeg = _currentSunAzimDeg,
                AmbientSky = ambSky,
                AmbientEquator = ambEq,
                AmbientGround = ambGnd,
                FogColor = _currentFogColor,
                FogLinearStart = fogStart,
                FogLinearEnd = fogEnd,
                DaylightFactor01 = dayFactor,
                BrightDay01 = brightDay,
                EmissionPreservation = EffectiveEmissionPreservation,
            };

            if (directionalSun != null)
            {
                directionalSun.transform.rotation = sunRot;
            }

            // 推送全局流动云影强度（优先同步生态配置 CloudShadowStrength，夜晚强制归 0；0 压暗 Emission）
            float dayCloudPeak = eco != null ? Mathf.Clamp(eco.CloudShadowStrength, 0.0f, 0.65f) : 0.38f;
            float cloudStrength = Mathf.Lerp(0.0f, dayCloudPeak, brightDay);
            if (brightDay > 0.05f && twilightBand > 0.0f)
            {
                cloudStrength = Mathf.Lerp(cloudStrength, dayCloudPeak * 0.65f, twilightBand * 0.85f);
            }
            Shader.SetGlobalFloat(PropCloudShadowStrength, cloudStrength);
        }

        /// <summary>
        /// 统一同步程序天空盒（BinGames/PL_ProceduralSky）、水体天空反射全局色、三色环境光与晴天线性雾。
        /// - 正式战役：传 overrideFog = (WeatherView.FogDensity <= 1e-5f)、overrideSun = false（不与 DayNightLighting 抢太阳光强）；
        /// - 自由验收场 / 截图器：传 overrideFog = true、overrideSun = true。
        /// </summary>
        public void ApplyToScene(
            Light directionalSun,
            Camera cam,
            bool overrideFog,
            bool overrideSun,
            float ambientScale = 1.0f)
        {
            if (_disposed) return;

            float bright = _snapshot.BrightDay01;
            if (overrideSun && directionalSun != null)
            {
                directionalSun.transform.rotation = _snapshot.SunRotation;
                directionalSun.color = _snapshot.SunColor;
                directionalSun.intensity = _snapshot.SunIntensity;
                directionalSun.shadowStrength = Mathf.Lerp(0.74f, 0.72f, bright);
            }

            float aScale = Mathf.Clamp(ambientScale, 0.15f, 1.5f);
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = _snapshot.AmbientSky * aScale;
            RenderSettings.ambientEquatorColor = _snapshot.AmbientEquator * aScale;
            RenderSettings.ambientGroundColor = _snapshot.AmbientGround * aScale;

            if (overrideFog)
            {
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;
                RenderSettings.fogColor = _snapshot.FogColor;
                RenderSettings.fogStartDistance = _snapshot.FogLinearStart;
                RenderSettings.fogEndDistance = _snapshot.FogLinearEnd;
            }

            // 天空地平线始终严格追踪当前生效的 RenderSettings.fogColor（吉卜力清透天蓝空气透视，天顶通透亮蓝供浅溪清晰倒影）
            Color activeHorizon = RenderSettings.fog ? RenderSettings.fogColor : _snapshot.FogColor;
            Color zenithCol = Color.Lerp(new Color(0.04f, 0.07f, 0.14f, 1f), new Color(0.24f, 0.52f, 0.86f, 1f), bright);
            Color midSkyCol = Color.Lerp(new Color(0.08f, 0.12f, 0.21f, 1f), new Color(0.52f, 0.74f, 0.94f, 1f), bright);
            Color cloudCol = Color.Lerp(new Color(0.16f, 0.20f, 0.28f, 1f), new Color(0.98f, 0.97f, 0.93f, 1f), bright);
            Color groundCol = Color.Lerp(activeHorizon * 0.78f, activeHorizon * 0.88f, bright);
            Vector3 sunDir = -(_snapshot.SunRotation * Vector3.forward);
            if (sunDir.sqrMagnitude < 1e-4f) sunDir = new Vector3(-0.58f, 0.52f, 0.62f).normalized;

            // 推送给 PlanetWaterV6 与 PlanetGroundV6 湿滩水泽的物理天空梯度反射
            Shader.SetGlobalColor(PropSkyZenithGlobal, zenithCol.linear);
            Shader.SetGlobalColor(PropSkyHorizonGlobal, activeHorizon.linear);

            EnsureSkyboxMaterial();
            if (_ownedSkyboxMat != null)
            {
                _ownedSkyboxMat.SetColor(PropZenithColor, zenithCol);
                _ownedSkyboxMat.SetColor(PropMidSkyColor, midSkyCol);
                _ownedSkyboxMat.SetColor(PropHorizonColor, activeHorizon);
                _ownedSkyboxMat.SetColor(PropGroundColor, groundCol);
                _ownedSkyboxMat.SetVector(PropSunDir, new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f));
                _ownedSkyboxMat.SetColor(PropSunColor, _snapshot.SunColor);
                _ownedSkyboxMat.SetFloat(PropMieStrength, Mathf.Lerp(0.18f, 0.58f, bright));
                _ownedSkyboxMat.SetColor(PropCloudColor, cloudCol);
                _ownedSkyboxMat.SetFloat(PropCloudCoverage, Mathf.Lerp(0.22f, 0.38f, bright));
                _ownedSkyboxMat.SetFloat(PropStarFade, Mathf.Clamp01(1.0f - bright * 1.45f));

                if (RenderSettings.skybox != _ownedSkyboxMat)
                {
                    RenderSettings.skybox = _ownedSkyboxMat;
                }
            }

            if (cam != null)
            {
                cam.backgroundColor = activeHorizon;
                if (_ownedSkyboxMat != null && cam.clearFlags != CameraClearFlags.Skybox)
                {
                    cam.clearFlags = CameraClearFlags.Skybox;
                }
            }
        }

        private void EnsureSkyboxMaterial()
        {
            if (_ownedSkyboxMat != null) return;
            Shader skyShader = Shader.Find(ProceduralSkyShaderName);
            if (skyShader != null)
            {
                _ownedSkyboxMat = new Material(skyShader)
                {
                    name = "TerrainV6_ProceduralSkyMat",
                    hideFlags = HideFlags.DontSave,
                };
            }
        }

        private static BiomeAtmosphereOverride DefaultBiomeOverride(byte biomeId)
        {
            switch (biomeId)
            {
                case 1: // ShatteredCity：冷电紫灰雾（电磁噪声废墟）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.84f, 0.83f, 0.94f, 1f),
                        SunTempShift = -0.22f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 2: // FoundryOutpost：暖锈烟雾（熔渣热区工业烟尘）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.98f, 0.82f, 0.72f, 1f),
                        SunTempShift = 0.28f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 3: // SedimentLake：沉稳低饱和消毒白灰黄绿雾（避过曝粉绿）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.86f, 0.88f, 0.82f, 1f),
                        SunTempShift = -0.08f,
                        BlendDurationSeconds = 2.5f,
                    };
                case 4: // HeatDeathDatacity：中性偏暖焦烟热雾（配合炭黑地表禁偏紫）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.95f, 0.84f, 0.77f, 1f),
                        SunTempShift = 0.32f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 5: // WhiteTideBeachhead：洁净冷白雾（第三幕揭示后生效）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.94f, 0.97f, 1.00f, 1f),
                        SunTempShift = -0.18f,
                        BlendDurationSeconds = 2.2f,
                    };
                case 6: // WastelandFringe：干旱沙尘雾
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.98f, 0.90f, 0.78f, 1f),
                        SunTempShift = 0.16f,
                        BlendDurationSeconds = 2.3f,
                    };
                case 7: // OceanShelf：清蓝海雾
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.84f, 0.92f, 1.00f, 1f),
                        SunTempShift = -0.14f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 8: // OvergrownJungle：微凉潮湿森林雾偏色（保持原值不变）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.84f, 0.90f, 0.82f, 1f),
                        SunTempShift = -0.15f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 9: // TemperateValley：保持干爽淡暖灰蓝空气透视（保持原值不变）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.95f, 0.97f, 1.00f, 1f),
                        SunTempShift = 0.0f,
                        BlendDurationSeconds = 2.2f,
                    };
                case 10: // PolarIcefield：冷冽清澄蓝白极地光与薄雪雾（ref_06）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.84f, 0.91f, 0.99f, 1f),
                        SunTempShift = -0.34f,
                        BlendDurationSeconds = 2.4f,
                    };
                case 11: // RedRockDesert：低角度暖金落日斜阳与极淡暖赭尘沙雾（ref_05）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = new Color(0.98f, 0.87f, 0.74f, 1f),
                        SunTempShift = 0.30f,
                        BlendDurationSeconds = 2.4f,
                    };
                default: // ReturnValley(0) 等默认返回（保持原值不变）
                    return new BiomeAtmosphereOverride
                    {
                        FogTint = Color.white,
                        BlendDurationSeconds = 2.0f,
                    };
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ownedSkyboxMat != null)
            {
                if (RenderSettings.skybox == _ownedSkyboxMat)
                {
                    RenderSettings.skybox = null;
                }
                if (Application.isPlaying) UnityEngine.Object.Destroy(_ownedSkyboxMat);
                else UnityEngine.Object.DestroyImmediate(_ownedSkyboxMat);
                _ownedSkyboxMat = null;
            }
        }
    }
}
