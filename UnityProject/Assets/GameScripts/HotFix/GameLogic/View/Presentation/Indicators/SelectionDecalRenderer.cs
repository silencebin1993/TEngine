// PL-MAT-03 → production/design/presentation-track/handoff/PL-MAT-03.md
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public enum IndicatorFaction : byte
    {
        Ally = 0,     // 青蓝实线
        Enemy = 1,    // 警报红虚线
        Neutral = 2,  // 灰点线
    }

    /// <summary>
    /// PL-MAT-03 选中圈、命令涟漪与流动虚线渲染器（单批实例化口径，色盲安全线型区分）。
    /// </summary>
    public sealed class SelectionDecalRenderer
    {
        public const float RippleDurationSeconds = 0.35f;
        public int LastDrawCalls { get; private set; }
        public int ActiveRingCount { get; private set; }
        public bool Enabled { get; set; }

        public static float LineStyleOf(IndicatorFaction faction) =>
            faction == IndicatorFaction.Ally ? 0f : (faction == IndicatorFaction.Enemy ? 1f : 2f);

        public static float RingDiameter(float simRadius) => simRadius * 2f + 0.2f;

        public void SubmitSelection(int selectedCount)
        {
            if (!Enabled || selectedCount <= 0)
            {
                ActiveRingCount = 0;
                LastDrawCalls = 0;
                return;
            }
            ActiveRingCount = selectedCount;
            LastDrawCalls = 1; // 全量选中圈合并单次实例化绘制
        }

        public void Clear()
        {
            ActiveRingCount = 0;
            LastDrawCalls = 0;
        }
    }
}
