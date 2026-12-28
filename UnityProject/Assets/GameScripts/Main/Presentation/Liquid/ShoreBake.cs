// PL-LIQ-02 → production/design/presentation-track/handoff/PL-LIQ-02.md
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>PL-LIQ-02 岸线距离变换与 0.5 格淡出（可走格中心水面不透明度恒为 0）。</summary>
    public static class ShoreBake
    {
        public const float ShoreExtendCells = 0.5f;

        public static float ComputeShoreAlpha(float distFromWaterEdge)
        {
            if (distFromWaterEdge >= ShoreExtendCells) return 0f;
            if (distFromWaterEdge <= 0f) return 1f;
            float t = distFromWaterEdge / ShoreExtendCells;
            return 1f - t * t * (3f - 2f * t);
        }
    }
}
