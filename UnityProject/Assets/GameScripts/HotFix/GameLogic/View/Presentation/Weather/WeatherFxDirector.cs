// PL-ATM-02 → production/design/presentation-track/handoff/PL-ATM-02.md
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-ATM-02 天气表现升级（酸雨湿润 _PL_Wetness、寒潮白霜 _PL_Frost、沙暴、闪电 >=8s 且降低闪光 <=30%）。
    /// </summary>
    public sealed class WeatherFxDirector
    {
        public static readonly int WetnessId = Shader.PropertyToID("_PL_Wetness");
        public static readonly int FrostId = Shader.PropertyToID("_PL_Frost");
        public const int HardParticleCap = 2000;
        public const float MinLightningInterval = 8.0f;

        private float _wetness;
        private float _frost;
        private float _lightningTimer;

        public float Wetness => _wetness;
        public float Frost => _frost;
        public int ActiveParticles { get; private set; }
        public float LastLightningIntensity { get; private set; }

        public void Reset()
        {
            _wetness = 0f;
            _frost = 0f;
            _lightningTimer = 0f;
            ActiveParticles = 0;
            LastLightningIntensity = 0f;
            Shader.SetGlobalFloat(WetnessId, 0f);
            Shader.SetGlobalFloat(FrostId, 0f);
        }

        public void Step(string weatherKind, float strength, float weatherFxSetting, bool observed, float dt, bool isNight)
        {
            if (!observed || weatherFxSetting <= 0.001f || string.IsNullOrEmpty(weatherKind) || weatherKind == "clear")
            {
                ActiveParticles = 0;
                LastLightningIntensity = 0f;
                return;
            }
            float eff = Mathf.Clamp01(strength * weatherFxSetting);
            ActiveParticles = Mathf.Min(HardParticleCap, Mathf.RoundToInt(eff * 1200f));
            if (weatherKind == "acid_rain")
            {
                _wetness = Mathf.Clamp01(_wetness + dt * 0.05f * eff);
                _frost = Mathf.Clamp01(_frost - dt * 0.05f);
                if (isNight)
                {
                    _lightningTimer += dt;
                    if (_lightningTimer >= MinLightningInterval)
                    {
                        _lightningTimer = 0f;
                        LastLightningIntensity = PresentationAccess.FlashReduction ? 0.28f : 0.85f;
                    }
                    else
                    {
                        LastLightningIntensity = 0f;
                    }
                }
            }
            else if (weatherKind == "cold_snap")
            {
                _frost = Mathf.Clamp01(_frost + dt * 0.05f * eff);
                _wetness = Mathf.Clamp01(_wetness - dt * 0.05f);
                LastLightningIntensity = 0f;
            }
            Shader.SetGlobalFloat(WetnessId, _wetness);
            Shader.SetGlobalFloat(FrostId, _frost);
        }
    }
}
