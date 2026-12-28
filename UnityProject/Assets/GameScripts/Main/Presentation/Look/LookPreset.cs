// PL-LOOK-01 → production/design/presentation-track/handoff/PL-LOOK-01.md
using System;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    [Serializable]
    public struct LookPresetData
    {
        public string Id;
        public float Exposure;
        public float Contrast;
        public float Saturation;
        public float BloomIntensity;
        public float FogDensity;
        public float AmbientScale;
        public float NightFloor;
    }

    /// <summary>
    /// PL-LOOK-01 三套整体观感预设（默认 B_WarmDust，0 GC 切换，尊重 NightBrightnessFloor）。
    /// </summary>
    public static class LookPresetRegistry
    {
        public const string ColdAshId = "A_ColdAsh";
        public const string WarmDustId = "B_WarmDust";
        public const string HighContrastId = "C_HighContrast";

        public static readonly LookPresetData[] Presets =
        {
            new LookPresetData { Id = ColdAshId, Exposure = 1.00f, Contrast = 1.05f, Saturation = 0.85f, BloomIntensity = 0.25f, FogDensity = 0.008f, AmbientScale = 1.00f, NightFloor = 0.28f },
            new LookPresetData { Id = WarmDustId, Exposure = 1.04f, Contrast = 1.08f, Saturation = 0.92f, BloomIntensity = 0.30f, FogDensity = 0.010f, AmbientScale = 1.05f, NightFloor = 0.30f },
            new LookPresetData { Id = HighContrastId, Exposure = 1.02f, Contrast = 1.18f, Saturation = 0.98f, BloomIntensity = 0.38f, FogDensity = 0.006f, AmbientScale = 0.95f, NightFloor = 0.26f },
        };

        private static int _activeIndex = 1; // B_WarmDust 默认

        public static int ActiveIndex => _activeIndex;
        public static LookPresetData Active => Presets[_activeIndex];

        public static void Select(int index)
        {
            _activeIndex = math.clamp(index, 0, Presets.Length - 1);
        }

        public static void Select(string id)
        {
            for (int i = 0; i < Presets.Length; i++)
            {
                if (string.Equals(Presets[i].Id, id, StringComparison.Ordinal))
                {
                    _activeIndex = i;
                    return;
                }
            }
        }
    }
}
