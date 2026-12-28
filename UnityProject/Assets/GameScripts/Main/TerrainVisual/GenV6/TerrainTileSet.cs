using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "terrain_tileset", menuName = "BinGames/地形/模块化边缘库 (TerrainTileSet)")]
    public sealed class TerrainTileSet : ScriptableObject
    {
        public TrimRuleEntry[] Rules = Array.Empty<TrimRuleEntry>();
    }
}
