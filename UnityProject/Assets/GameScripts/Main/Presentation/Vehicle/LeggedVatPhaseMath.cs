// 方案 1 · 六足 VAT 真实位移锁相共用数学工具（AOT BinGames.Presentation 程序集，供 HotFix/GameLogic 与 PresentationLab 共用）
// 与 UrpLeggedVatInstanced.shader 锁相协议严格对齐：
//   - phase ∈ [0, 1) 增大 = 车体沿前进方向（模型 +X）移动 = 支撑脚沿 -X 匀速后蹬；
//   - 写入 _VatPhase = phase 且 _VatSpeed = 0f 进入 Shader 锁相模式（p = frac(phase)，完全不依赖 _Time.y）；
//   - 严禁对 MaterialPropertyBlock 调用 Clear()，避免抹除 ChassisDeformationRig 写入的 _FootConformHeights / _FootConformParams。
using System.Runtime.CompilerServices;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// 六足 VAT 真实位移锁相纯数学工具（零 GC、零材质克隆、支持倒车反播与暂停零跳变）。
    /// </summary>
    public static class LeggedVatPhaseMath
    {
        /// <summary>
        /// S76 舒展无过冲五次摆动 VAT v2.2 的精确理论无滑步物理步距（米/完整步态周期 = 2 × 0.76 m 支撑期扫掠）。
        /// 与 <c>mch_player_legged_vat_meta.json</c> 的 <c>strideMetersPerCycle</c> 一致。
        /// </summary>
        public static float DefaultStrideMetersPerCycle = 1.52f;

        /// <summary>单步支撑期脚底直线匀速扫掠距离（米）。</summary>
        public const float DefaultStanceSweepMeters = 0.76f;

        /// <summary>摆动期拱形抬脚高度（米）。</summary>
        public const float DefaultLiftHeightMeters = 0.25f;

        /// <summary>合法步距下限（米），防止除零与 NaN。</summary>
        public const float MinStrideMetersPerCycle = 0.05f;

        public static readonly int VatPhaseId = Shader.PropertyToID("_VatPhase");
        public static readonly int VatSpeedId = Shader.PropertyToID("_VatSpeed");
        public static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        /// <summary>
        /// 将任意相位归一化到严格半开区间 [0, 1)；NaN/Infinity 安全归零。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float WrapPhase01(float phase)
        {
            if (!math.isfinite(phase))
            {
                return 0f;
            }

            float wrapped = phase - math.floor(phase);
            // IEEE 754 下极小负数做 x - floor(x) 可能舍入为 1.0f，显式钳制回 0
            if (wrapped >= 1f || wrapped < 0f)
            {
                return 0f;
            }

            return wrapped;
        }

        /// <summary>
        /// 基于实体键的确定性初始错峰相位 [0, 1)，纯函数零分配，避免百台军团齐步走。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float DeterministicPhase(int instanceKey)
        {
            unchecked
            {
                uint h = (uint)(instanceKey * 747796405 + 2891336453u);
                h = ((h >> ((int)((h >> 28) + 4))) ^ h) * 277803737u;
                h = (h >> 22) ^ h;
                return (h & 0xFFFFu) / 65536f;
            }
        }

        /// <summary>
        /// 按真实有符号位移增量积分步态相位并归一化到 [0, 1)。
        /// <paramref name="signedDeltaDistanceMeters"/> &gt; 0 为前进（相位递增），&lt; 0 为倒车（自然反播），== 0 严格冻结零跳变。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float AdvancePhaseByDistance(
            float currentPhase,
            float signedDeltaDistanceMeters,
            float strideMetersPerCycle)
        {
            float basePhase = WrapPhase01(currentPhase);
            if (!math.isfinite(signedDeltaDistanceMeters) || signedDeltaDistanceMeters == 0f)
            {
                return basePhase;
            }

            float stride = (math.isfinite(strideMetersPerCycle) && strideMetersPerCycle >= MinStrideMetersPerCycle)
                ? strideMetersPerCycle
                : math.max(MinStrideMetersPerCycle, DefaultStrideMetersPerCycle);

            return WrapPhase01(basePhase + signedDeltaDistanceMeters / stride);
        }

        /// <summary>
        /// 按默认步距 <see cref="DefaultStrideMetersPerCycle"/> 积分真实有符号位移。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float AdvancePhaseByDistance(float currentPhase, float signedDeltaDistanceMeters)
        {
            return AdvancePhaseByDistance(currentPhase, signedDeltaDistanceMeters, DefaultStrideMetersPerCycle);
        }

        /// <summary>
        /// 按速度与游戏时间步长积分步态相位；<paramref name="dt"/> &lt;= 0（暂停）时严格冻结返回原归一化相位，零跳变。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float AdvancePhaseBySpeed(
            float currentPhase,
            float signedSpeedMetersPerSec,
            float dt,
            float strideMetersPerCycle = -1f)
        {
            float basePhase = WrapPhase01(currentPhase);
            if (dt <= 0f || !math.isfinite(dt) || !math.isfinite(signedSpeedMetersPerSec) || signedSpeedMetersPerSec == 0f)
            {
                return basePhase;
            }

            float stride = strideMetersPerCycle >= MinStrideMetersPerCycle
                ? strideMetersPerCycle
                : DefaultStrideMetersPerCycle;
            return AdvancePhaseByDistance(basePhase, signedSpeedMetersPerSec * dt, stride);
        }

        /// <summary>
        /// 将 CPU 位移锁相结果写入已读取的 <see cref="MaterialPropertyBlock"/>：
        /// 写入 <c>_VatPhase = WrapPhase01(phase)</c> 且 <c>_VatSpeed = 0f</c>（进入 Shader 锁相模式，不依赖 _Time.y）。
        /// 绝不调用 <c>mpb.Clear()</c>，完整保留 <c>_FootConformHeights</c> / <c>_FootConformParams</c> / <c>_BaseColor</c>。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ApplyDrivenPhaseToMpb(MaterialPropertyBlock mpb, float phase)
        {
            if (mpb == null)
            {
                return;
            }

            mpb.SetFloat(VatPhaseId, WrapPhase01(phase));
            mpb.SetFloat(VatSpeedId, 0f);
        }

        /// <summary>
        /// 便捷安全写入：对渲染器执行 GetPropertyBlock -> ApplyDrivenPhaseToMpb -> SetPropertyBlock，零材质克隆、零 Clear()。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ApplyDrivenPhaseToRenderer(Renderer renderer, MaterialPropertyBlock reusableMpb, float phase)
        {
            if (renderer == null || reusableMpb == null)
            {
                return false;
            }

            renderer.GetPropertyBlock(reusableMpb);
            ApplyDrivenPhaseToMpb(reusableMpb, phase);
            renderer.SetPropertyBlock(reusableMpb);
            return true;
        }
    }
}
