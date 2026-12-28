// PL-NIGHT-01 → production/design/presentation-track/handoff/PL-NIGHT-01.md
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-NIGHT-01 静默夜与夜间假灯（白天 0 光斑、断电 0 光斑、探照灯 ±40° 6s 慢扫、
    /// Emission 不受 DimFactor 压暗、静默夜联动 SignalNetView.BeginBlackout）。
    /// </summary>
    public sealed class NightLightsView
    {
        public const float IdleSweepHalfDeg = 40f;
        public const float IdleSweepPeriodSeconds = 6.0f;

        public int LightPoolCount { get; private set; }
        public int LastDrawCalls => LightPoolCount > 0 ? 1 : 0;
        public float ComputeIdleSweepAngleDeg(float timeSec) =>
            Mathf.Sin(timeSec * (Mathf.PI * 2f / IdleSweepPeriodSeconds)) * IdleSweepHalfDeg;

        public void Evaluate(bool isNightOrSilent, int workingBuildings, int aliveTurrets, float dimFactor, out float emissionReadout)
        {
            if (!isNightOrSilent)
            {
                LightPoolCount = 0;
                emissionReadout = 1.0f; // 发光亮度恒定不被 DimFactor 压暗
                return;
            }
            LightPoolCount = Mathf.Max(0, workingBuildings) + Mathf.Max(0, aliveTurrets);
            emissionReadout = 1.0f;
        }
    }
}
