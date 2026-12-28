// M3 / PL-VEH-03a 地表采样接口与 Burst 零虚调用实现（纯表现微地形，绝不改变玩法 0 高度平地判定）
using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// Burst 友好的地表高度与法线采样接口。
    /// 调用方在 Burst Job 中请使用泛型约束 <c>where T : struct, ISurfaceSampler</c> 或直接持有值类型字段，避免虚调用与托管装箱。
    /// </summary>
    public interface ISurfaceSampler
    {
        void SampleSurface(float2 xz, out float height, out float3 normal);
    }

    /// <summary>
    /// 平地采样器：恒返回高度 0、法线 (0, 1, 0)。
    /// 用于默认平地等价硬保证以及与旧 <see cref="VehicleRigSystem"/> 的逐帧回归对齐。
    /// </summary>
    public readonly struct FlatSurfaceSampler : ISurfaceSampler
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void SampleSurface(float2 xz, out float height, out float3 normal)
        {
            height = 0f;
            normal = new float3(0f, 1f, 0f);
        }
    }

    /// <summary>
    /// <see cref="MicroReliefSurfaceSampler"/> 的预设地形模式。
    /// </summary>
    public enum SurfacePreset : byte
    {
        /// <summary>全 0 平地。</summary>
        Flat = 0,
        /// <summary>线性斜坡（用于 VehicleDynamicsLab 爬坡验证）。</summary>
        Slope = 1,
        /// <summary>0.15 m 平滑过渡台阶或平台（用于越障贴地验证）。</summary>
        Step015 = 2,
        /// <summary>连续波浪起伏（用于悬挂阻尼与多轮跟随验证）。</summary>
        Wave = 3,
        /// <summary>纯表现微地形缓起伏（硬限只向下凹 [-0.12 m, 0 m]）。</summary>
        MicroRelief = 4,
        /// <summary>独立跑道四车道组合：X &lt; -10 平地、[-10, 0) 斜坡、[0, 10) 0.15 m 台阶、&gt;= 10 波浪。</summary>
        CompositeLab = 5,
    }

    /// <summary>
    /// 纯表现微地形与实验跑道采样器（值类型、无托管引用、可直接放进 Burst Job）。
    /// 战役微地形模式下通过 <see cref="ClampMicroReliefDepth"/> 硬限只向下凹 &lt;= 0.12 m（范围 [-0.12f, 0f]），
    /// 绝不改变玩法 0 高度平地判定。
    /// </summary>
    public struct MicroReliefSurfaceSampler : ISurfaceSampler
    {
        /// <summary>纯表现微地形最大允许下凹深度（米）。</summary>
        public const float MaxReliefDepth = 0.12f;

        /// <summary>标准实验台阶高度（米）。</summary>
        public const float DefaultStepHeight = 0.15f;

        public SurfacePreset Preset;
        /// <summary>非 0 时对采样结果执行 [-0.12 m, 0 m] 向下凹硬限幅。</summary>
        public byte ClampDownwardOnly;
        /// <summary>台阶采样轴：0 = Z 轴，1 = X 轴。</summary>
        public byte StepAxis;
        /// <summary>非 0 时启用微地形缓起伏叠加（默认 0 关闭）。</summary>
        public byte MicroReliefEnabled;

        /// <summary>斜坡倾角（度，限 ±30°）。</summary>
        public float SlopeAngleDeg;
        /// <summary>斜坡上坡方向（XZ 平面，零向量默认 +Z）。</summary>
        public float2 SlopeDir;

        /// <summary>台阶高度（米，默认 0.15）。</summary>
        public float StepHeightMeters;
        /// <summary>台阶上升沿位置（米）。</summary>
        public float StepStartCoord;
        /// <summary>台阶下降沿位置（米；&lt;= StepStartCoord 表示无限高台）。</summary>
        public float StepEndCoord;
        /// <summary>台阶边缘平滑过渡宽度（米，下限 0.005 m，保证法线连续）。</summary>
        public float StepEdgeWidth;

        /// <summary>波浪振幅（米）。</summary>
        public float WaveAmplitude;
        /// <summary>波浪角频率（弧度/米）。</summary>
        public float WaveFrequency;
        /// <summary>波浪传播方向（XZ 平面，零向量默认 +Z）。</summary>
        public float2 WaveDir;
        /// <summary>横向次波振幅（米，可为 0）。</summary>
        public float WaveCrossAmplitude;
        /// <summary>横向次波角频率（弧度/米）。</summary>
        public float WaveCrossFrequency;

        /// <summary>微地形缓起伏振幅（米，限 [0, 0.12]）。</summary>
        public float ReliefAmplitude;
        /// <summary>微地形缓起伏角频率（弧度/米）。</summary>
        public float ReliefFrequency;
        /// <summary>微地形相位偏移（米）。</summary>
        public float2 ReliefOffset;

        /// <summary>全 0 平地默认采样器。</summary>
        public static MicroReliefSurfaceSampler Flat => new MicroReliefSurfaceSampler
        {
            Preset = SurfacePreset.Flat,
            ClampDownwardOnly = 1,
            MicroReliefEnabled = 0,
            StepHeightMeters = DefaultStepHeight,
            StepEdgeWidth = 0.04f,
            SlopeDir = new float2(0f, 1f),
            WaveDir = new float2(0f, 1f),
            ReliefFrequency = 0.5f,
        };

        /// <summary>当前采样器是否严格等价于全 0 平地。</summary>
        public bool IsFlat => Preset == SurfacePreset.Flat && MicroReliefEnabled == 0;

        /// <summary>创建斜坡采样器（用于 VehicleDynamicsLab）。</summary>
        public static MicroReliefSurfaceSampler CreateSlope(float angleDeg = 8f, float2 dir = default)
        {
            float2 d = math.lengthsq(dir) > 1e-6f ? math.normalize(dir) : new float2(0f, 1f);
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.Slope,
                ClampDownwardOnly = 0,
                SlopeAngleDeg = math.clamp(angleDeg, -30f, 30f),
                SlopeDir = d,
            };
        }

        /// <summary>创建台阶/平台采样器（默认 0.15 m 高）。</summary>
        public static MicroReliefSurfaceSampler CreateStep(float heightMeters = DefaultStepHeight, float startCoord = 4f, float endCoord = -1f, float edgeWidth = 0.04f, byte axis = 0)
        {
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.Step015,
                ClampDownwardOnly = 0,
                StepAxis = axis,
                StepHeightMeters = heightMeters,
                StepStartCoord = startCoord,
                StepEndCoord = endCoord,
                StepEdgeWidth = math.max(edgeWidth, 0.005f),
            };
        }

        /// <summary>创建连续波浪起伏采样器。</summary>
        public static MicroReliefSurfaceSampler CreateWave(float amplitude = 0.05f, float wavelength = 4f, float2 dir = default, float crossAmplitude = 0f, float crossWavelength = 6f)
        {
            float2 d = math.lengthsq(dir) > 1e-6f ? math.normalize(dir) : new float2(0f, 1f);
            float wl = math.max(wavelength, 0.25f);
            float cwl = math.max(crossWavelength, 0.25f);
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.Wave,
                ClampDownwardOnly = 0,
                WaveAmplitude = amplitude,
                WaveFrequency = (2f * math.PI) / wl,
                WaveDir = d,
                WaveCrossAmplitude = crossAmplitude,
                WaveCrossFrequency = (2f * math.PI) / cwl,
            };
        }

        /// <summary>创建只向下凹 [-0.12 m, 0 m] 的纯表现微地形采样器。</summary>
        public static MicroReliefSurfaceSampler CreateMicroRelief(float amplitude = 0.06f, float frequency = 0.5f, float2 offset = default)
        {
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.MicroRelief,
                ClampDownwardOnly = 1,
                MicroReliefEnabled = 1,
                ReliefAmplitude = math.clamp(amplitude, 0f, MaxReliefDepth),
                ReliefFrequency = frequency > 1e-4f ? frequency : 0.5f,
                ReliefOffset = offset,
            };
        }

        /// <summary>创建四车道组合测试跑道采样器（供 VehicleDynamicsLab 使用）。</summary>
        public static MicroReliefSurfaceSampler CreateCompositeLab()
        {
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.CompositeLab,
                ClampDownwardOnly = 0,
                StepAxis = 0,
                StepHeightMeters = DefaultStepHeight,
                StepStartCoord = 4f,
                StepEndCoord = 14f,
                StepEdgeWidth = 0.04f,
                WaveAmplitude = 0.06f,
                WaveFrequency = (2f * math.PI) / 4f,
                WaveDir = new float2(0f, 1f),
            };
        }

        /// <summary>
        /// 硬限微地形偏移：严格只向下凹，输出范围 [-0.12f, 0f]；NaN / Infinity 归零。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float ClampMicroReliefDepth(float rawOffset)
        {
            if (!math.isfinite(rawOffset))
            {
                return 0f;
            }
            return math.clamp(rawOffset, -MaxReliefDepth, 0f);
        }

        public void SampleSurface(float2 xz, out float height, out float3 normal)
        {
            if (!math.all(math.isfinite(xz)))
            {
                height = 0f;
                normal = new float3(0f, 1f, 0f);
                return;
            }

            if (Preset == SurfacePreset.Flat && MicroReliefEnabled == 0)
            {
                height = 0f;
                normal = new float3(0f, 1f, 0f);
                return;
            }

            float h = 0f;
            float dhdx = 0f;
            float dhdz = 0f;

            switch (Preset)
            {
                case SurfacePreset.Slope:
                {
                    float2 dir = math.lengthsq(SlopeDir) > 1e-6f ? math.normalize(SlopeDir) : new float2(0f, 1f);
                    float tanA = math.tan(math.radians(math.clamp(SlopeAngleDeg, -30f, 30f)));
                    h = math.dot(xz, dir) * tanA;
                    dhdx = dir.x * tanA;
                    dhdz = dir.y * tanA;
                    break;
                }
                case SurfacePreset.Step015:
                {
                    float coord = StepAxis == 0 ? xz.y : xz.x;
                    EvaluateStep(coord, StepHeightMeters, StepStartCoord, StepEndCoord, StepEdgeWidth, out h, out float dh);
                    if (StepAxis == 0)
                    {
                        dhdz = dh;
                    }
                    else
                    {
                        dhdx = dh;
                    }
                    break;
                }
                case SurfacePreset.Wave:
                {
                    EvaluateWave(xz, WaveDir, WaveAmplitude, WaveFrequency, WaveCrossAmplitude, WaveCrossFrequency, out h, out dhdx, out dhdz);
                    break;
                }
                case SurfacePreset.MicroRelief:
                {
                    MicroReliefField.Evaluate(xz, ReliefAmplitude, ReliefFrequency, ReliefOffset, out h, out float3 n);
                    float clamped = ClampMicroReliefDepth(h);
                    height = clamped;
                    normal = n;
                    return;
                }
                case SurfacePreset.CompositeLab:
                {
                    EvaluateCompositeLab(xz, StepHeightMeters, StepStartCoord, StepEndCoord, StepEdgeWidth, WaveAmplitude, WaveFrequency, out h, out dhdx, out dhdz);
                    break;
                }
            }

            if (MicroReliefEnabled != 0)
            {
                MicroReliefField.Evaluate(xz, ReliefAmplitude, ReliefFrequency, ReliefOffset, out float rh, out float3 rn);
                float invY = rn.y > 1e-4f ? 1f / rn.y : 1f;
                h += rh;
                dhdx -= rn.x * invY;
                dhdz -= rn.z * invY;
            }

            if (ClampDownwardOnly != 0)
            {
                float clamped = ClampMicroReliefDepth(h);
                if (clamped != h)
                {
                    h = clamped;
                    dhdx = 0f;
                    dhdz = 0f;
                }
            }

            height = math.isfinite(h) ? h : 0f;
            float3 nOut = new float3(-dhdx, 1f, -dhdz);
            float lenSq = math.lengthsq(nOut);
            normal = (math.isfinite(lenSq) && lenSq > 1e-8f) ? nOut * math.rsqrt(lenSq) : new float3(0f, 1f, 0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EvaluateStep(float coord, float stepH, float startCoord, float endCoord, float edgeWidth, out float h, out float dh)
        {
            float w = math.max(edgeWidth, 0.005f);
            float hw = 0.5f * w;
            float rise = SmoothStep01((coord - (startCoord - hw)) / w, out float dRise);
            dRise /= w;
            if (endCoord > startCoord)
            {
                float fall = SmoothStep01((coord - (endCoord - hw)) / w, out float dFall);
                dFall /= w;
                h = stepH * (rise - fall);
                dh = stepH * (dRise - dFall);
            }
            else
            {
                h = stepH * rise;
                dh = stepH * dRise;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EvaluateWave(float2 xz, float2 rawDir, float amp, float freq, float crossAmp, float crossFreq, out float h, out float dhdx, out float dhdz)
        {
            float2 dir = math.lengthsq(rawDir) > 1e-6f ? math.normalize(rawDir) : new float2(0f, 1f);
            float u = math.dot(xz, dir) * freq;
            math.sincos(u, out float su, out float cu);
            h = amp * su;
            float du = amp * freq * cu;
            dhdx = du * dir.x;
            dhdz = du * dir.y;

            if (math.abs(crossAmp) > 1e-6f)
            {
                float2 perp = new float2(-dir.y, dir.x);
                float v = math.dot(xz, perp) * crossFreq;
                math.sincos(v, out float sv, out float cv);
                h += crossAmp * sv;
                float dv = crossAmp * crossFreq * cv;
                dhdx += dv * perp.x;
                dhdz += dv * perp.y;
            }
        }

        private static void EvaluateCompositeLab(float2 xz, float stepH, float stepStart, float stepEnd, float stepEdge, float waveAmp, float waveFreq, out float h, out float dhdx, out float dhdz)
        {
            h = 0f;
            dhdx = 0f;
            dhdz = 0f;

            if (xz.x < -10f)
            {
                // 车道 0：平地
                return;
            }
            if (xz.x < 0f)
            {
                // 车道 1：平滑斜坡（0 -> 1.6 m，z in [0, 16]，峰值倾角约 8.5°）
                float s = SmoothStep01(xz.y / 16f, out float ds);
                h = 1.6f * s;
                dhdz = 1.6f * ds / 16f;
                return;
            }
            if (xz.x < 10f)
            {
                // 车道 2：0.15 m 台阶平台
                float effH = math.abs(stepH) > 1e-6f ? stepH : DefaultStepHeight;
                float effEnd = stepEnd > stepStart ? stepEnd : stepStart + 10f;
                EvaluateStep(xz.y, effH, stepStart, effEnd, stepEdge, out h, out dhdz);
                return;
            }

            // 车道 3：连续波浪起伏
            float effAmp = math.abs(waveAmp) > 1e-6f ? waveAmp : 0.06f;
            float effFreq = math.abs(waveFreq) > 1e-6f ? waveFreq : (2f * math.PI) / 4f;
            EvaluateWave(xz, new float2(0f, 1f), effAmp, effFreq, 0f, 0f, out h, out dhdx, out dhdz);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SmoothStep01(float x, out float derivative)
        {
            if (x <= 0f)
            {
                derivative = 0f;
                return 0f;
            }
            if (x >= 1f)
            {
                derivative = 0f;
                return 1f;
            }
            derivative = 6f * x * (1f - x);
            return x * x * (3f - 2f * x);
        }
    }
}
