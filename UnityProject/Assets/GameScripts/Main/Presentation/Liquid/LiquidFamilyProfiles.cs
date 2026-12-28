// PL-LIQ-01 → production/design/presentation-track/handoff/PL-LIQ-01.md
namespace BinGames.Presentation
{
    public readonly struct LiquidPreset
    {
        public readonly string Id;
        public readonly float R, G, B, Gloss;
        public LiquidPreset(string id, float r, float g, float b, float gloss)
        {
            Id = id; R = r; G = g; B = b; Gloss = gloss;
        }
    }

    /// <summary>PL-LIQ-01 液体家族 9 预设（地形水面 + 8 种液体物质）。</summary>
    public static class LiquidFamilyProfiles
    {
        public static readonly LiquidPreset[] Presets =
        {
            new LiquidPreset("terrain_water", 0.16f, 0.40f, 0.54f, 0.50f),
            new LiquidPreset("oil",           0.14f, 0.13f, 0.16f, 0.65f),
            new LiquidPreset("water",         0.20f, 0.48f, 0.66f, 0.52f),
            new LiquidPreset("coolant",       0.18f, 0.62f, 0.58f, 0.42f),
            new LiquidPreset("cryo",          0.62f, 0.84f, 0.96f, 0.58f),
            new LiquidPreset("acid",          0.54f, 0.78f, 0.18f, 0.35f),
            new LiquidPreset("polymer",       0.72f, 0.62f, 0.24f, 0.30f),
            new LiquidPreset("molten",        0.96f, 0.38f, 0.08f, 0.25f),
            new LiquidPreset("sludge",        0.28f, 0.25f, 0.18f, 0.20f),
        };
    }
}
