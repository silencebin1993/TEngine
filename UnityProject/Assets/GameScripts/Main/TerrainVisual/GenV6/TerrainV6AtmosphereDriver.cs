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
        private Color _currentFogColor = new Color(0.78f, 0.706f, 0.60f, 1f);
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
            PlanetLightingPreset preset = (theme is TerrainVisualThemeResolver resolver)
                ? resolver.LightingPreset
                : PlanetLightingPreset.EarthGoldenSunset;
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

            Color baseFog = Color.Lerp(profile.NightFogColor, profile.DayFogColor, Mathf.Clamp01(dayFactor * 1.15f));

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

            // 计算暖金夕阳色温与强度曲线（晨昏深金橙 -> 白天暖金 -> 夜间冷月蓝）
            float twilightBand = Mathf.Clamp01(1f - Mathf.Abs(dayFactor - 0.35f) * 2.8f);
            Color daySun = Color.Lerp(lighting.SunDayColor, lighting.SunDuskColor, twilightBand * 0.65f);
            Color sunCol = Color.Lerp(lighting.SunNightColor, daySun, Mathf.SmoothStep(0f, 1f, dayFactor));
            if (Mathf.Abs(sunTempShift) > 0.001f)
            {
                Color shiftTarget = sunTempShift > 0f ? lighting.SunDuskColor : lighting.SunNightColor;
                sunCol = Color.Lerp(sunCol, shiftTarget, Mathf.Clamp01(Mathf.Abs(sunTempShift) * 0.25f));
            }
            float sunIntensity = Mathf.Lerp(
                lighting.SunNightIntensity > 0f ? lighting.SunNightIntensity : 0.26f,
                lighting.SunDayIntensity > 0f ? lighting.SunDayIntensity : 1.45f,
                dayFactor);

            float ambMul = Mathf.Lerp(0.32f, 1.0f, dayFactor);
            Quaternion sunRot = Quaternion.Euler(_currentSunElevDeg, _currentSunAzimDeg, 0f);

            _snapshot = new AtmosphereLightingSnapshot
            {
                SunRotation = sunRot,
                SunColor = sunCol,
                SunIntensity = sunIntensity,
                SunElevationDeg = _currentSunElevDeg,
                SunAzimuthDeg = _currentSunAzimDeg,
                AmbientSky = lighting.AmbientSkyColor * ambMul,
                AmbientEquator = lighting.AmbientEquatorColor * ambMul,
                AmbientGround = lighting.AmbientGroundColor * ambMul,
                FogColor = _currentFogColor,
                FogLinearStart = lighting.FogLinearStart > 1f ? lighting.FogLinearStart : 135f,
                FogLinearEnd = lighting.FogLinearEnd > 10f ? lighting.FogLinearEnd : 320f,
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
