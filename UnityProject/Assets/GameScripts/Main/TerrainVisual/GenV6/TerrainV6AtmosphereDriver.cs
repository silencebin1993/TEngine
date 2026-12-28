using UnityEngine;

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
        public float EmissionPreservation; // >= 0.90（红线：严禁压暗 Emission）
    }

    /// <summary>
    /// 星球六时刻暖金斜射太阳角度 / 色温 / 三色环境光 / 地平线雾联动与跨生态 >=2s 平滑过渡驱动器。
    /// 严守：任何昼夜与雾效绝不压暗单位与地标 Emission（MinEmissionRatioAtNight >= 0.90）。
    /// </summary>
    public sealed class TerrainV6AtmosphereDriver
    {
        private static readonly PlanetLightingPreset BrightGoldenDefault = new PlanetLightingPreset
        {
            SunDayColor = new Color(1.0f, 0.90f, 0.74f, 1.0f),
            SunDuskColor = new Color(1.0f, 0.78f, 0.56f, 1.0f),
            SunNightColor = new Color(0.55f, 0.65f, 0.92f, 1.0f),
            SunDayIntensity = 2.05f,
            SunNightIntensity = 0.42f,
            SunAzimuthStartDeg = 128f,
            SunAzimuthEndDeg = 148f,
            AmbientSkyColor = new Color(0.58f, 0.64f, 0.70f, 1.0f),
            AmbientEquatorColor = new Color(0.64f, 0.56f, 0.46f, 1.0f),
            AmbientGroundColor = new Color(0.36f, 0.30f, 0.24f, 1.0f),
            FogLinearStart = 145f,
            FogLinearEnd = 335f,
            AmbientDustAlpha = 0.14f,
        };

        private Color _currentFogColor = new Color(0.85f, 0.77f, 0.65f, 1f);
        private float _currentSunElevDeg = 33f;
        private float _currentSunAzimDeg = 136f;
        private byte _lastBiomeId = 255;
        private float _blendTimer = 1f;
        private BiomeAtmosphereOverride _fromOverride;
        private BiomeAtmosphereOverride _toOverride;
        private AtmosphereLightingSnapshot _snapshot;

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

            // 暖金斜射低仰角曲线：日出 22° -> 黄金主光 30°~35° -> 日落 18°；方位角 128°~148° 保持清晰长投影
            float sunriseDeg = profile.SunriseAngleDeg > 1f ? profile.SunriseAngleDeg : 22f;
            float goldenPeakDeg = (profile.NoonAngleDeg > 1f && profile.NoonAngleDeg <= 45f) ? profile.NoonAngleDeg : 34f;
            float sunsetDeg = profile.SunsetAngleDeg > 1f ? profile.SunsetAngleDeg : 18f;

            float targetElev = t <= 0.5f
                ? Mathf.Lerp(sunriseDeg, goldenPeakDeg, Mathf.SmoothStep(0f, 1f, t * 2f))
                : Mathf.Lerp(goldenPeakDeg, sunsetDeg, Mathf.SmoothStep(0f, 1f, (t - 0.5f) * 2f));

            float azStart = lighting.SunAzimuthStartDeg > 0.1f ? lighting.SunAzimuthStartDeg : 128f;
            float azEnd = lighting.SunAzimuthEndDeg > 0.1f ? lighting.SunAzimuthEndDeg : 148f;
            float targetAzim = Mathf.Lerp(azStart, azEnd, t);

            Color dayFogFallback = (profile.DayFogColor.a > 0.001f && profile.DayFogColor.r >= 0.80f)
                ? profile.DayFogColor
                : new Color(0.85f, 0.77f, 0.65f, 1f);
            Color nightFogFallback = profile.NightFogColor.a > 0.001f
                ? profile.NightFogColor
                : new Color(0.10f, 0.14f, 0.22f, 1f);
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

            // 计算明快暖金日光与冷蓝深夜曲线（黄金时段 0.72 保持 2.05f 亮暖光照，深夜严格守住冷蓝与 Emission >= 90%）
            float twilightBand = Mathf.Clamp01(1f - Mathf.Abs(dayFactor - 0.35f) * 2.8f);
            Color daySun = Color.Lerp(lighting.SunDayColor, lighting.SunDuskColor, twilightBand * 0.45f);
            Color sunCol = Color.Lerp(lighting.SunNightColor, daySun, brightDay);
            if (Mathf.Abs(sunTempShift) > 0.001f)
            {
                Color shiftTarget = sunTempShift > 0f ? lighting.SunDuskColor : lighting.SunNightColor;
                sunCol = Color.Lerp(sunCol, shiftTarget, Mathf.Clamp01(Mathf.Abs(sunTempShift) * 0.20f));
            }
            float sunIntensity = Mathf.Lerp(
                lighting.SunNightIntensity > 0f ? lighting.SunNightIntensity : 0.42f,
                lighting.SunDayIntensity > 0f ? lighting.SunDayIntensity : 2.05f,
                brightDay);

            Color ambSky = Color.Lerp(new Color(0.16f, 0.21f, 0.30f), lighting.AmbientSkyColor, brightDay);
            Color ambEq = Color.Lerp(new Color(0.12f, 0.16f, 0.24f), lighting.AmbientEquatorColor, brightDay);
            Color ambGnd = Color.Lerp(new Color(0.08f, 0.10f, 0.15f), lighting.AmbientGroundColor, brightDay);
            Quaternion sunRot = Quaternion.Euler(_currentSunElevDeg, _currentSunAzimDeg, 0f);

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
                FogLinearStart = lighting.FogLinearStart > 1f ? lighting.FogLinearStart : 145f,
                FogLinearEnd = lighting.FogLinearEnd > 10f ? lighting.FogLinearEnd : 335f,
                DaylightFactor01 = dayFactor,
                EmissionPreservation = EffectiveEmissionPreservation,
            };

            if (directionalSun != null)
            {
                directionalSun.transform.rotation = sunRot;
            }
        }

        private static BiomeAtmosphereOverride DefaultBiomeOverride(byte biomeId)
        {
            if (biomeId == 8) // OvergrownJungle：微凉潮湿森林雾偏色
            {
                return new BiomeAtmosphereOverride
                {
                    FogTint = new Color(0.84f, 0.90f, 0.82f, 1f),
                    SunTempShift = -0.15f,
                    BlendDurationSeconds = 2.4f,
                };
            }
            if (biomeId == 9 || biomeId == 3) // TemperateValley / SedimentLake
            {
                return new BiomeAtmosphereOverride
                {
                    FogTint = new Color(0.90f, 0.92f, 0.88f, 1f),
                    SunTempShift = -0.08f,
                    BlendDurationSeconds = 2.2f,
                };
            }
            return new BiomeAtmosphereOverride
            {
                FogTint = Color.white,
                BlendDurationSeconds = 2.0f,
            };
        }
    }
}
