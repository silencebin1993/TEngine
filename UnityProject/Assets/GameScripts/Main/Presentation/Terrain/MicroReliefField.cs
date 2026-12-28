// M3 / PL-VEH-03a 纯表现微地形视觉偏移场（Burst 友好、默认关闭返回 0、任意输入恒满足 -0.12 <= y <= 0 且连续可导）
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// 全局微地形视觉偏移场参数（值类型，通过 <see cref="SharedStatic{T}"/> 供 Burst Job 只读安全访问）。
    /// </summary>
    public struct MicroReliefFieldParams
    {
        public byte Enabled;
        public float Amplitude;
        public float Frequency;
        public float2 Offset;
    }

    /// <summary>
    /// 纯表现微地形视觉偏移场：
    /// 1. 默认关闭（<see cref="Enabled"/> == false），此时 <see cref="ComputeVisualOffset"/> 恒返回 0；
    /// 2. 开启时使用光滑有界三角函数组合，数学上恒满足 -0.12f &lt;= y &lt;= 0f 且处处无穷阶连续可导（无硬截断折角）；
    /// 3. 仅供表现渲染与悬挂视觉采样，绝不参与玩法物理与寻路高度判定。
    /// </summary>
    public static class MicroReliefField
    {
        private struct FieldParamsKey
        {
        }

        private static readonly SharedStatic<MicroReliefFieldParams> SharedState =
            SharedStatic<MicroReliefFieldParams>.GetOrCreate<FieldParamsKey>();

        public static bool Enabled
        {
            get => SharedState.Data.Enabled != 0;
            set
            {
                ref MicroReliefFieldParams p = ref SharedState.Data;
                p.Enabled = value ? (byte)1 : (byte)0;
                if (value && p.Amplitude <= 0f)
                {
                    p.Amplitude = 0.06f;
                }
                if (value && p.Frequency <= 1e-4f)
                {
                    p.Frequency = 0.5f;
                }
            }
        }

        public static float Amplitude
        {
            get => SharedState.Data.Amplitude;
            set => SharedState.Data.Amplitude = math.clamp(math.isfinite(value) ? value : 0f, 0f, MicroReliefSurfaceSampler.MaxReliefDepth);
        }

        public static float Frequency
        {
            get => SharedState.Data.Frequency;
            set => SharedState.Data.Frequency = (math.isfinite(value) && value > 1e-4f) ? value : 0.5f;
        }

        public static float2 Offset
        {
            get => SharedState.Data.Offset;
            set => SharedState.Data.Offset = math.all(math.isfinite(value)) ? value : float2.zero;
        }

        /// <summary>一次性配置全局微地形视觉场。</summary>
        public static void Configure(bool enabled, float amplitude = 0.06f, float frequency = 0.5f, float2 offset = default)
        {
            SharedState.Data = new MicroReliefFieldParams
            {
                Enabled = enabled ? (byte)1 : (byte)0,
                Amplitude = math.clamp(math.isfinite(amplitude) ? amplitude : 0f, 0f, MicroReliefSurfaceSampler.MaxReliefDepth),
                Frequency = (math.isfinite(frequency) && frequency > 1e-4f) ? frequency : 0.5f,
                Offset = math.all(math.isfinite(offset)) ? offset : float2.zero,
            };
        }

        /// <summary>关闭并复位默认参数（确保后续 ComputeVisualOffset 恒返回 0）。</summary>
        public static void Reset()
        {
            SharedState.Data = default;
        }

        /// <summary>
        /// 静态 Burst 函数：返回给定 XZ 坐标的纯表现视觉微地形高度偏移。
        /// 默认关闭时返回 0f；开启时恒满足 -0.12f &lt;= y &lt;= 0f 且连续可导。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ComputeVisualOffset(float2 xz)
        {
            MicroReliefFieldParams p = SharedState.Data;
            if (p.Enabled == 0)
            {
                return 0f;
            }
            return Evaluate(xz, p.Amplitude, p.Frequency, p.Offset, out float h, out _) == 0f ? 0f : h;
        }

        /// <summary>
        /// 无状态纯函数评估微地形高度与解析法线（Burst 友好）。
        /// 恒满足 -0.12f &lt;= height &lt;= 0f，使用严格有界的双频光滑波避免硬裁剪导致的导数间断。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Evaluate(float2 xz, float amplitude, float frequency, float2 offset, out float height, out float3 normal)
        {
            if (!math.all(math.isfinite(xz)))
            {
                height = 0f;
                normal = new float3(0f, 1f, 0f);
                return 0f;
            }

            float amp = math.clamp(math.isfinite(amplitude) ? amplitude : 0f, 0f, MicroReliefSurfaceSampler.MaxReliefDepth);
            if (amp <= 0f)
            {
                height = 0f;
                normal = new float3(0f, 1f, 0f);
                return 0f;
            }

            float freq = (math.isfinite(frequency) && frequency > 1e-4f) ? frequency : 0.5f;
            float2 safeOffset = math.all(math.isfinite(offset)) ? offset : float2.zero;
            float2 q = (xz + safeOffset) * freq;

            float a = q.x;
            float b = 0.87f * q.y + 0.4f;
            float c = 1.31f * q.x - 0.73f * q.y + 1.1f;

            math.sincos(a, out float sa, out float ca);
            math.sincos(b, out float sb, out float cb);
            math.sincos(c, out float sc, out float cc);

            // |0.65 * sa * cb + 0.35 * sc| <= 1.0 => u 严格位于 [0, 1]，无硬裁剪折角
            float u = 0.5f + 0.5f * (0.65f * sa * cb + 0.35f * sc);
            float rawH = -amp * u;
            height = MicroReliefSurfaceSampler.ClampMicroReliefDepth(rawH);

            float duDqx = 0.5f * (0.65f * ca * cb + 0.35f * 1.31f * cc);
            float duDqy = 0.5f * (-0.65f * 0.87f * sa * sb - 0.35f * 0.73f * cc);
            float dhdx = -amp * freq * duDqx;
            float dhdz = -amp * freq * duDqy;

            float3 n = new float3(-dhdx, 1f, -dhdz);
            float lenSq = math.lengthsq(n);
            normal = (math.isfinite(lenSq) && lenSq > 1e-8f) ? n * math.rsqrt(lenSq) : new float3(0f, 1f, 0f);
            return height;
        }
    }
}
