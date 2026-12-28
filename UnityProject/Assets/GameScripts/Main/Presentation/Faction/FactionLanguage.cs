// PL-FAC-01 → production/design/presentation-track/handoff/PL-FAC-01.md
using System;
using UnityEngine;

namespace BinGames.Presentation
{
    public readonly struct FactionLanguageDef
    {
        public readonly string Id;
        public readonly Color Primary;
        public readonly Color Glow;
        public readonly float AspectRatio;
        public readonly float RimContrast;

        public FactionLanguageDef(string id, Color primary, Color glow, float aspectRatio, float rimContrast)
        {
            Id = id; Primary = primary; Glow = glow; AspectRatio = aspectRatio; RimContrast = rimContrast;
        }
    }

    /// <summary>
    /// PL-FAC-01 阵营轮廓与发光语言（严格对齐 art-rules/03，不改任何正式色相）。
    /// </summary>
    public static class FactionLanguage
    {
        public static readonly FactionLanguageDef[] Table =
        {
            new FactionLanguageDef("player",    new Color(0.55f, 0.58f, 0.62f), new Color(0.21f, 0.84f, 0.91f), 1.0f, 0.15f), // #36D6E7 青蓝
            new FactionLanguageDef("silent",    new Color(0.20f, 0.21f, 0.24f), new Color(0.52f, 0.34f, 0.86f), 0.7f, 0.20f), // 暗电紫
            new FactionLanguageDef("foundry",   new Color(0.32f, 0.28f, 0.25f), new Color(0.98f, 0.45f, 0.16f), 1.2f, 0.18f), // 熔渣橙
            new FactionLanguageDef("clarity",   new Color(0.68f, 0.70f, 0.64f), new Color(0.76f, 0.90f, 0.22f), 1.1f, 0.16f), // 酸黄绿
            new FactionLanguageDef("overclock", new Color(0.26f, 0.24f, 0.26f), new Color(0.96f, 0.20f, 0.18f), 1.4f, 0.22f), // 过热红
            new FactionLanguageDef("fleet",     new Color(0.95f, 0.94f, 0.92f), new Color(0.96f, 0.84f, 0.49f), 1.3f, 0.45f), // 白潮瓷白+淡金 #F5D77E
            new FactionLanguageDef("neutral",   new Color(0.45f, 0.45f, 0.45f), new Color(0.75f, 0.75f, 0.75f), 1.0f, 0.10f),
        };

        public static bool TryGet(string id, out FactionLanguageDef def)
        {
            for (int i = 0; i < Table.Length; i++)
            {
                if (string.Equals(Table[i].Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    def = Table[i];
                    return true;
                }
            }
            def = Table[Table.Length - 1];
            return false;
        }

        public static float HueDistanceDeg(Color a, Color b)
        {
            Color.RGBToHSV(a, out float ha, out _, out _);
            Color.RGBToHSV(b, out float hb, out _, out _);
            float d = Mathf.Abs(ha - hb) * 360f;
            return d > 180f ? 360f - d : d;
        }
    }
}
