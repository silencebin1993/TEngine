// PL-CAM-04 → production/design/presentation-track/handoff/PL-CAM-04.md
using System.IO;
using UnityEditor;
using UnityEngine;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// PL-CAM-04 宣传机位清单与菜单入口（对齐 PL-NS-01 8 个英雄时刻）。
    /// 菜单位置严格遵循 QA/表现泳道/ 下。
    /// </summary>
    public static class PromoShots
    {
        public static readonly string[] HeroMoments =
        {
            "Ns01FirstRaid",
            "Ns02MorphUplink",
            "Ns03ReactionChain",
            "Ns04FactoryPulse",
            "Ns05SilentNight",
            "Ns06WhiteTide",
            "Ns07BossIntro",
            "Ns08ExpeditionDepart",
        };

        public const string PresetPath = "Assets/PresentationLab/Presets/promo_shots.json";

        [MenuItem("QA/表现泳道/宣传机位/校验清单")]
        public static void ValidatePreset()
        {
            bool exists = File.Exists(PresetPath);
            Debug.Log($"[PromoShots] 宣传机位清单 {(exists ? "已就绪" : "缺失")}: {PresetPath}（{HeroMoments.Length} 机位）");
        }
    }
}
