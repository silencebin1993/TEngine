using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "whitebox_fallback_kit", menuName = "BinGames/地形/白盒兜底包 (WhiteboxFallbackKit)")]
    public sealed class WhiteboxFallbackKit : ScriptableObject
    {
        public Material WhiteboxGroundMaterial;
        public Material WhiteboxWaterMaterial;
        public Material WhiteboxTrimMaterial;
        public Material WhiteboxDecalMaterial;
        public Mesh WhiteboxBlockMesh;
        public Mesh WhiteboxDebrisMesh;
        public Color[] BiomeFallbackTints =
        {
            new Color(0.55f, 0.52f, 0.44f, 1f), // 0 ReturnValley
            new Color(0.46f, 0.48f, 0.52f, 1f), // 1 ShatteredCity
            new Color(0.52f, 0.44f, 0.40f, 1f), // 2 FoundryOutpost
            new Color(0.42f, 0.50f, 0.48f, 1f), // 3 SedimentLake
            new Color(0.48f, 0.42f, 0.46f, 1f), // 4 HeatDeathDatacity
            new Color(0.82f, 0.80f, 0.76f, 1f), // 5 WhiteTideBeachhead
            new Color(0.54f, 0.48f, 0.40f, 1f), // 6 WastelandFringe
            new Color(0.32f, 0.46f, 0.56f, 1f), // 7 OceanShelf
            new Color(0.34f, 0.41f, 0.30f, 1f), // 8 OvergrownJungle
            new Color(0.44f, 0.47f, 0.35f, 1f), // 9 TemperateValley
        };
    }
}
