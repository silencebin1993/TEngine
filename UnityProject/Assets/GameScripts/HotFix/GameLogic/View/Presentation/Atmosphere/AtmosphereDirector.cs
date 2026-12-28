// PL-ATM-01 → production/design/presentation-track/handoff/PL-ATM-01.md
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public readonly struct AtmosphereKeyframe
    {
        public readonly float Hour;
        public readonly float SunElevationDeg;
        public readonly Color HorizonColor;
        public readonly float FogDensity;
        public AtmosphereKeyframe(float hour, float elev, Color horizon, float fog)
        {
            Hour = hour; SunElevationDeg = elev; HorizonColor = horizon; FogDensity = fog;
        }
    }

    /// <summary>
    /// PL-ATM-01 天空、雾、昼夜联动（6 关键帧纯函数驱动，保留 NightBrightnessFloor，不压发光）。
    /// </summary>
    public sealed class AtmosphereDirector
    {
        public static readonly AtmosphereKeyframe[] Keyframes =
        {
            new AtmosphereKeyframe(6f,   10f, new Color(0.76f, 0.60f, 0.48f), 0.012f),
            new AtmosphereKeyframe(9f,   36f, new Color(0.68f, 0.70f, 0.72f), 0.008f),
            new AtmosphereKeyframe(12f,  60f, new Color(0.72f, 0.74f, 0.76f), 0.006f),
            new AtmosphereKeyframe(17.5f,14f, new Color(0.82f, 0.56f, 0.36f), 0.011f),
            new AtmosphereKeyframe(20f,  -8f, new Color(0.18f, 0.24f, 0.34f), 0.014f),
            new AtmosphereKeyframe(24f, -25f, new Color(0.10f, 0.14f, 0.22f), 0.016f),
        };

        public float ComputeSunElevationDeg(float hour0_24)
        {
            float h = Mathf.Repeat(hour0_24, 24f);
            if (h <= Keyframes[0].Hour) return Mathf.Lerp(-25f, Keyframes[0].SunElevationDeg, h / Keyframes[0].Hour);
            for (int i = 0; i < Keyframes.Length - 1; i++)
            {
                if (h >= Keyframes[i].Hour && h <= Keyframes[i + 1].Hour)
                {
                    float t = (h - Keyframes[i].Hour) / (Keyframes[i + 1].Hour - Keyframes[i].Hour);
                    return Mathf.Lerp(Keyframes[i].SunElevationDeg, Keyframes[i + 1].SunElevationDeg, t);
                }
            }
            return -25f;
        }

        public float ComputeBrightness(float rawBrightness, float userFloor) => Mathf.Max(rawBrightness, userFloor);
    }
}
