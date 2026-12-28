using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "biome_kit", menuName = "BinGames/地形/生态视觉套件 (BiomeVisualKit)")]
    public sealed class BiomeVisualKit : ScriptableObject
    {
        public byte BiomeId;
        public string BiomeSlug = "return_valley";
        public BiomeAtmosphereOverride AtmosphereOverride = new BiomeAtmosphereOverride
        {
            FogTint = Color.white,
            BlendDurationSeconds = 2.0f,
        };
        public TerrainTileSet TrimOverride;
        public PropScatterLibrary ScatterOverride;
        public Color BiomeTintMultiplier = Color.white;
        public float WetnessBias;
        public float HazardVisualIntensity = 1f;
    }
}
