using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 星球六时刻太阳角度/雾效联动与跨生态 >=2s 平滑过渡驱动器。
    /// 严守：任何昼夜与雾效绝不压暗单位与地标 Emission（MinEmissionRatioAtNight >= 0.90）。
    /// </summary>
    public sealed class TerrainV6AtmosphereDriver
    {
        private Color _currentFogColor = new Color(0.45f, 0.48f, 0.52f, 1f);
        private float _currentSunElevDeg = 48f;
        private float _currentSunAzimDeg = 140f;
        private byte _lastBiomeId = 255;
        private float _blendTimer = 1f;
        private BiomeAtmosphereOverride _fromOverride;
        private BiomeAtmosphereOverride _toOverride;

        public float EffectiveEmissionPreservation { get; private set; } = 0.92f;
        public Color CurrentFogColor => _currentFogColor;
        public float CurrentSunElevationDeg => _currentSunElevDeg;

        public void Update(
            PlanetAtmosphereProfile profile,
            ITerrainVisualTheme theme,
            byte currentBiomeId,
            float normalizedTimeOfDay01,
            float deltaTime,
            Light directionalSun = null)
        {
            float t = Mathf.Repeat(normalizedTimeOfDay01, 1.0f);
            float dayFactor = Mathf.Sin(t * Mathf.PI); // 0=夜, 1=正午

            EffectiveEmissionPreservation = Mathf.Clamp(profile.MinEmissionRatioAtNight, 0.90f, 1.0f);

            float targetElev = Mathf.Lerp(profile.SunriseAngleDeg, profile.NoonAngleDeg, dayFactor);
            if (t > 0.5f)
            {
                targetElev = Mathf.Lerp(profile.NoonAngleDeg, profile.SunsetAngleDeg, (t - 0.5f) * 2.0f);
            }
            float targetAzim = Mathf.Lerp(65f, 265f, t);

            Color baseFog = Color.Lerp(profile.NightFogColor, profile.DayFogColor, Mathf.Clamp01(dayFactor * 1.15f));

            if (currentBiomeId != _lastBiomeId)
            {
                _lastBiomeId = currentBiomeId;
                _fromOverride = _toOverride;
                if (theme == null || !theme.TryResolveBiomeTint(currentBiomeId, out _, out _toOverride))
                {
                    _toOverride = new BiomeAtmosphereOverride
                    {
                        FogTint = Color.white,
                        BlendDurationSeconds = 2.0f,
                    };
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

            _currentFogColor = baseFog * Color.Lerp(Color.white, bioTint, 0.35f);
            _currentSunElevDeg = Mathf.Lerp(_currentSunElevDeg, targetElev, Mathf.Clamp01(deltaTime * 4f));
            _currentSunAzimDeg = Mathf.Lerp(_currentSunAzimDeg, targetAzim, Mathf.Clamp01(deltaTime * 4f));

            if (directionalSun != null)
            {
                directionalSun.transform.rotation = Quaternion.Euler(_currentSunElevDeg, _currentSunAzimDeg, 0f);
            }
        }
    }
}
