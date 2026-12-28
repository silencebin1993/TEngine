// PL-TER-05 → production/design/presentation-track/handoff/PL-TER-05.md
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct BuildGridVertex
    {
        public float3 Position;
        public float Alpha;
        public bool DiagonalHatch;
    }

    /// <summary>
    /// PL-TER-05 9x9 建造格线贴合起伏网格（每格细分 4 段，y = height + 0.02m；
    /// 不可建格透明度 <= 0.2 且带 45° 斜纹）。
    /// </summary>
    public sealed class BuildGridMesh
    {
        public const int GridRadius = 4;
        public const int GridCells = GridRadius * 2 + 1; // 9x9
        public const int SubSegments = 4;
        public const float HeightOffset = 0.02f;
        public const float UnbuildableMaxAlpha = 0.20f;

        public BuildGridVertex SampleVertex(float2 worldXZ, float terrainHeight, bool buildable, bool enabled)
        {
            if (!enabled)
            {
                return new BuildGridVertex { Position = new float3(worldXZ.x, terrainHeight + HeightOffset, worldXZ.y), Alpha = 0f, DiagonalHatch = false };
            }
            return new BuildGridVertex
            {
                Position = new float3(worldXZ.x, terrainHeight + HeightOffset, worldXZ.y),
                Alpha = buildable ? 0.82f : UnbuildableMaxAlpha,
                DiagonalHatch = !buildable,
            };
        }
    }
}
