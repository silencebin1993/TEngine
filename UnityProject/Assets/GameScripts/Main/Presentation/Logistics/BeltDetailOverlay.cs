// PL-LOG-01a → production/design/presentation-track/handoff/PL-LOG-01a.md
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-LOG-01a 传送带近景细节叠加层（AOT，稳态 0 GC）。
    /// 提供 90° 拐角弧线插值（半径恒为 0.5 格，不切角）与 ±0.01m 滚轮起伏（暂停冻结）。
    /// </summary>
    public sealed class BeltDetailOverlay
    {
        public const float CornerRadius = 0.5f;
        public const float MaxBobMeters = 0.01f;

        private int _cachedCellCount = -1;
        private int _cachedDirHash;
        private int _cornerRebuildCount;

        public int CornerRebuildCount => _cornerRebuildCount;
        public bool Enabled { get; set; }

        public bool UpdateCornerTableIfChanged(int cellCount, int dirHash)
        {
            if (cellCount == _cachedCellCount && dirHash == _cachedDirHash) return false;
            _cachedCellCount = cellCount;
            _cachedDirHash = dirHash;
            _cornerRebuildCount++;
            return true;
        }

        public void Reset()
        {
            _cachedCellCount = -1;
            _cachedDirHash = 0;
        }

        /// <summary>
        /// 沿 90° 拐角弧线插值（t ∈ [0,1]），保证轨迹到弧心距离恒为 0.5 格。
        /// </summary>
        public static float2 EvaluateCornerArc(float2 arcCenter, float startAngleRad, float deltaAngleRad, float t)
        {
            float ang = startAngleRad + deltaAngleRad * math.clamp(t, 0f, 1f);
            return arcCenter + new float2(math.cos(ang), math.sin(ang)) * CornerRadius;
        }

        /// <summary>物品滚轮起伏高度（±0.01m，暂停时 gameTime 不推进故冻结）。</summary>
        public static float EvaluateRollerBob(int itemSeed, double gameTime)
        {
            return (float)(math.sin(gameTime * 8.0 + itemSeed * 1.73) * MaxBobMeters);
        }
    }
}
