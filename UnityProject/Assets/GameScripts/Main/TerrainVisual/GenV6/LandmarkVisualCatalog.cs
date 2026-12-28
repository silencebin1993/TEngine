using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "landmark_catalog", menuName = "BinGames/地形/地标目录 (LandmarkVisualCatalog)")]
    public sealed class LandmarkVisualCatalog : ScriptableObject
    {
        public LandmarkCatalogEntry[] Entries = Array.Empty<LandmarkCatalogEntry>();
    }
}
