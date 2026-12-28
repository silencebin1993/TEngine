using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "decal_visual_lib", menuName = "BinGames/地形/战痕贴花库 (DecalVisualLibrary)")]
    public sealed class DecalVisualLibrary : ScriptableObject
    {
        public DecalCatalogEntry[] Entries = Array.Empty<DecalCatalogEntry>();
    }
}
