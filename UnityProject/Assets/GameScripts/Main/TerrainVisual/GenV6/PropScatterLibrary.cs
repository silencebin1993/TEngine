using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    [CreateAssetMenu(fileName = "prop_scatter_lib", menuName = "BinGames/地形/散点资产库 (PropScatterLibrary)")]
    public sealed class PropScatterLibrary : ScriptableObject
    {
        public PropScatterRule[] Rules = Array.Empty<PropScatterRule>();
    }
}
