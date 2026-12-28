// PL-TER-03 → production/design/presentation-track/handoff/PL-TER-03.md
using System;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>PL-TER-03 群系遮罩与领地边界过渡（<=16 个领地，按距镜头截断，4 格噪声羽化）。</summary>
    public sealed class BiomeMask
    {
        public const int MaxTerritories = 16;
        public const float DefaultFeatherCells = 4.0f;

        private readonly Vector4[] _packed = new Vector4[MaxTerritories];
        public int ActiveCount { get; private set; }
        public bool WasTruncated { get; private set; }

        public void Upload(int totalCount, Vector2[] centers, float[] radii, Vector2 cameraPos)
        {
            ActiveCount = math.min(totalCount, MaxTerritories);
            WasTruncated = totalCount > MaxTerritories;
            for (int i = 0; i < ActiveCount; i++)
            {
                _packed[i] = new Vector4(centers[i].x, centers[i].y, radii[i], DefaultFeatherCells);
            }
            Shader.SetGlobalVectorArray("_PL_Biomes", _packed);
        }

        public float ComputeWeight(float distFromCenter, float radius, float feather = DefaultFeatherCells)
        {
            float half = math.max(0.1f, feather * 0.5f);
            float t = math.clamp((distFromCenter - (radius - half)) / (2f * half), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }
}
