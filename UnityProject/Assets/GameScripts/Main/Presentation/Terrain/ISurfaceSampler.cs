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
        /// <summary>独立测试区四大起伏地形组合（块间留 2m 平地分隔带，Z ∈ [0, 36]，界外严格归零）。</summary>
        CompositeLab = 5,
        /// <summary>单元测试专用：平地 + 可配置单颗小石头 + 单条小沟 + 可选大坡台阶。</summary>
        ObstacleTest = 6,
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

        // ── CompositeLab 四块大起伏地形统一布局常量（测试场景网格与采样器 100% 同源） ──
        /// <summary>测试区 Z 轴下界（米，小于此值严格返回 0 防止串扰其他展区）。</summary>
        public const float LabZMin = 0f;
        /// <summary>测试区 Z 轴上界（米，大于此值严格返回 0 防止串扰其他展区）。</summary>
        public const float LabZMax = 36f;

        /// <summary>地形 0（陡坡山脊）X 轴下界（米）。</summary>
        public const float LabSlopeXMin = -63f;
        /// <summary>地形 0（陡坡山脊）X 轴上界（米）。</summary>
        public const float LabSlopeXMax = -33f;
        /// <summary>地形 0（陡坡山脊）平台高度（米）。</summary>
        public const float LabSlopeHeight = 3.2f;
        /// <summary>地形 0（陡坡山脊）爬升起点 Z（米）。</summary>
        public const float LabSlopeRiseStartZ = 2f;
        /// <summary>地形 0（陡坡山脊）爬升终点 Z（米）。</summary>
        public const float LabSlopeRiseEndZ = 13f;
        /// <summary>地形 0（陡坡山脊）下降起点 Z（米）。</summary>
        public const float LabSlopeFallStartZ = 21f;
        /// <summary>地形 0（陡坡山脊）下降终点 Z（米）。</summary>
        public const float LabSlopeFallEndZ = 32f;

        /// <summary>地形 1（多级大阶梯）X 轴下界（米）。</summary>
        public const float LabStepsXMin = -31f;
        /// <summary>地形 1（多级大阶梯）X 轴上界（米）。</summary>
        public const float LabStepsXMax = -1f;
        /// <summary>地形 1（多级大阶梯）单级落差（米，3 级总高 1.26m）。</summary>
        public const float LabStepHeight = 0.42f;
        /// <summary>地形 1（多级大阶梯）每级过渡斜缘宽度（米；平均坡角约 27.7°，SmoothStep 峰值约 38.2°）。</summary>
        public const float LabStepEdgeWidth = 0.80f;
        /// <summary>地形 1（多级大阶梯）第 1 级上升沿 Z（米）。</summary>
        public const float LabStepRiseZ1 = 5.5f;
        /// <summary>地形 1（多级大阶梯）第 2 级上升沿 Z（米）。</summary>
        public const float LabStepRiseZ2 = 10.5f;
        /// <summary>地形 1（多级大阶梯）第 3 级上升沿 Z（米）。</summary>
        public const float LabStepRiseZ3 = 15.5f;
        /// <summary>地形 1（多级大阶梯）第 1 级下降沿 Z（米）。</summary>
        public const float LabStepFallZ1 = 21.5f;
        /// <summary>地形 1（多级大阶梯）第 2 级下降沿 Z（米）。</summary>
        public const float LabStepFallZ2 = 26.5f;
        /// <summary>地形 1（多级大阶梯）第 3 级下降沿 Z（米）。</summary>
        public const float LabStepFallZ3 = 31.5f;

        /// <summary>地形 2（大波浪丘陵）X 轴下界（米）。</summary>
        public const float LabWaveXMin = 1f;
        /// <summary>地形 2（大波浪丘陵）X 轴上界（米）。</summary>
        public const float LabWaveXMax = 31f;
        /// <summary>地形 2（大波浪丘陵）振幅（米，峰谷落差 1.30m）。</summary>
        public const float LabWaveAmplitude = 0.65f;
        /// <summary>地形 2（大波浪丘陵）波长（米）。</summary>
        public const float LabWaveWavelength = 9.0f;
        /// <summary>地形 2（大波浪丘陵）前端平滑窗起点 Z（米）。</summary>
        public const float LabWaveEnvFadeStartZ = 1.5f;
        /// <summary>地形 2（大波浪丘陵）后端平滑窗起点 Z（米）。</summary>
        public const float LabWaveEnvFadeEndZ = 31.5f;
        /// <summary>地形 2（大波浪丘陵）首尾平滑窗宽度（米）。</summary>
        public const float LabWaveEnvFadeWidth = 3.0f;

        /// <summary>地形 3（交叉侧倾丘陵）X 轴下界（米）。</summary>
        public const float LabMogulXMin = 33f;
        /// <summary>地形 3（交叉侧倾丘陵）X 轴上界（米）。</summary>
        public const float LabMogulXMax = 63f;
        /// <summary>地形 3（交叉侧倾丘陵）中心 X（米）。</summary>
        public const float LabMogulXMid = 48f;
        /// <summary>地形 3（交叉侧倾丘陵）左右边缘平滑归零宽度（米）。</summary>
        public const float LabMogulEdgeFadeX = 1.2f;
        /// <summary>地形 3（交叉侧倾丘陵）前端平滑窗起点 Z（米）。</summary>
        public const float LabMogulEnvFadeStartZ = 1.5f;
        /// <summary>地形 3（交叉侧倾丘陵）后端平滑窗起点 Z（米）。</summary>
        public const float LabMogulEnvFadeEndZ = 31.5f;
        /// <summary>地形 3（交叉侧倾丘陵）首尾平滑窗宽度（米）。</summary>
        public const float LabMogulEnvFadeWidth = 3.0f;

        /// <summary>测试区 6 条车道相对地形中心的 X 偏移（米，与 VehicleDynamicsLabRig.ChassisSpecs 100% 同源）。</summary>
        public const float LabLaneOffset0 = -11.6f;
        public const float LabLaneOffset1 = -7.1f;
        public const float LabLaneOffset2 = -2.6f;
        public const float LabLaneOffset3 = 2.0f;
        public const float LabLaneOffset4 = 6.9f;
        public const float LabLaneOffset5 = 11.6f;
        /// <summary>测试区单块地形内的车道总数。</summary>
        public const int LabLaneCount = 6;
        /// <summary>微观小石头/小沟相对车道中心线的左右轮迹偏置（米，对齐轮式/履带/掘进/巨像真实轮迹中心）。</summary>
        public const float LabWheelTrackHalfOffset = 0.62f;

        /// <summary>按车道索引 [0, 5] 获取相对地形中心的 X 偏移（米）。</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float GetLabLaneOffset(int laneIndex)
        {
            switch (laneIndex)
            {
                case 0: return LabLaneOffset0;
                case 1: return LabLaneOffset1;
                case 2: return LabLaneOffset2;
                case 3: return LabLaneOffset3;
                case 4: return LabLaneOffset4;
                case 5: return LabLaneOffset5;
                default: return 0f;
            }
        }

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

        /// <summary>ObstacleTest 预设：单颗小石头中心 XZ（米）。</summary>
        public float2 ObstacleStonePos;
        /// <summary>ObstacleTest 预设：单颗小石头 X/Z 半宽（米）。</summary>
        public float2 ObstacleStoneRadii;
        /// <summary>ObstacleTest 预设：单颗小石头高度（米，正值隆起）。</summary>
        public float ObstacleStoneHeight;
        /// <summary>ObstacleTest 预设：单条小沟中心 XZ（米）。</summary>
        public float2 ObstacleDitchPos;
        /// <summary>ObstacleTest 预设：单条小沟 X/Z 半宽（米）。</summary>
        public float2 ObstacleDitchRadii;
        /// <summary>ObstacleTest 预设：单条小沟深度（米，按正值向下凹）。</summary>
        public float ObstacleDitchDepth;
        /// <summary>ObstacleTest 预设：非 0 时叠加 Z 轴平滑台阶。</summary>
        public byte ObstacleHasStep;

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

        /// <summary>创建四块大起伏测试地形组合采样器（供 VehicleDynamicsLab 使用，边界与常量完全同源）。</summary>
        public static MicroReliefSurfaceSampler CreateCompositeLab()
        {
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.CompositeLab,
                ClampDownwardOnly = 0,
                StepAxis = 0,
                StepHeightMeters = LabStepHeight,
                StepStartCoord = LabStepRiseZ1,
                StepEndCoord = LabStepFallZ3,
                StepEdgeWidth = LabStepEdgeWidth,
                WaveAmplitude = LabWaveAmplitude,
                WaveFrequency = (2f * math.PI) / LabWaveWavelength,
                WaveDir = new float2(0f, 1f),
            };
        }

        /// <summary>
        /// 创建单元测试专用采样器：平地 + 可配置单颗小石头 + 单条小沟 + 可选大坡台阶。
        /// <paramref name="ditchDepth"/> 按深度幅值理解（内部取绝对值并向下凹）。
        /// </summary>
        public static MicroReliefSurfaceSampler CreateObstacleTest(
            float2 stonePos = default,
            float2 stoneRadii = default,
            float stoneHeight = 0.095f,
            float2 ditchPos = default,
            float2 ditchRadii = default,
            float ditchDepth = 0.095f,
            bool hasStep = false,
            float stepHeight = DefaultStepHeight,
            float stepStartZ = 8f,
            float stepEndZ = -1f,
            float stepEdgeWidth = 0.6f)
        {
            float2 sRad = (stoneRadii.x > 1e-4f && stoneRadii.y > 1e-4f) ? stoneRadii : new float2(0.40f, 0.38f);
            float2 dRad = (ditchRadii.x > 1e-4f && ditchRadii.y > 1e-4f) ? ditchRadii : new float2(0.42f, 0.40f);
            return new MicroReliefSurfaceSampler
            {
                Preset = SurfacePreset.ObstacleTest,
                ClampDownwardOnly = 0,
                StepAxis = 0,
                StepHeightMeters = stepHeight,
                StepStartCoord = stepStartZ,
                StepEndCoord = stepEndZ,
                StepEdgeWidth = math.max(stepEdgeWidth, 0.005f),
                ObstacleStonePos = stonePos,
                ObstacleStoneRadii = sRad,
                ObstacleStoneHeight = stoneHeight,
                ObstacleDitchPos = ditchPos,
                ObstacleDitchRadii = dRad,
                ObstacleDitchDepth = math.abs(ditchDepth),
                ObstacleHasStep = hasStep ? (byte)1 : (byte)0,
            };
        }

        /// <summary>
        /// 同源查询 CompositeLab 微观路障高度差（&gt;0.015m 为小石头，&lt;-0.015m 为小沟），供 Lab 渲染岩石盖帽与沟槽内衬。
        /// 界外（Z &lt; LabZMin 或 Z &gt; LabZMax 或非地形区）严格返回 0。
        /// </summary>
        public static float SampleCompositeLabMicroFeature(float2 xz)
        {
            if (!math.all(math.isfinite(xz)))
            {
                return 0f;
            }
            EvaluateCompositeLabMicroFeatures(xz, out float mh, out _, out _);
            return mh;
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
                case SurfacePreset.ObstacleTest:
                {
                    if (ObstacleHasStep != 0)
                    {
                        EvaluateStep(xz.y, StepHeightMeters, StepStartCoord, StepEndCoord, StepEdgeWidth, out h, out dhdz);
                    }
                    AccumulateBump(xz, ObstacleStonePos.x, ObstacleStonePos.y, ObstacleStoneRadii.x, ObstacleStoneRadii.y, ObstacleStoneHeight, ref h, ref dhdx, ref dhdz);
                    AccumulateBump(xz, ObstacleDitchPos.x, ObstacleDitchPos.y, ObstacleDitchRadii.x, ObstacleDitchRadii.y, -ObstacleDitchDepth, ref h, ref dhdx, ref dhdz);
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

            // Z 边界硬裁剪：杜绝串扰下方压测区与 VAT 展区
            if (xz.y < LabZMin || xz.y > LabZMax)
            {
                return;
            }

            if (xz.x >= LabSlopeXMin && xz.x <= LabSlopeXMax)
            {
                // 地形 0：陡坡山脊（0 -> 3.2 m 平台 -> 0；上坡段嵌入 2 级 0.18m 平滑阶坎调制，总高仍为精确 3.20m，最大局部坡角约 27.4°）
                float riseLen = LabSlopeRiseEndZ - LabSlopeRiseStartZ;
                float fallLen = LabSlopeFallEndZ - LabSlopeFallStartZ;
                float rise = SmoothStep01((xz.y - LabSlopeRiseStartZ) / riseLen, out float dRise);
                float fall = SmoothStep01((xz.y - LabSlopeFallStartZ) / fallLen, out float dFall);
                const float embeddedStepH = 0.18f;
                const float embeddedEdgeW = 1.50f;
                float baseH = LabSlopeHeight - 2f * embeddedStepH;
                EvaluateStep(xz.y, embeddedStepH, 5.5f, 28.5f, embeddedEdgeW, out float sr1, out float dsr1);
                EvaluateStep(xz.y, embeddedStepH, 9.5f, 24.5f, embeddedEdgeW, out float sr2, out float dsr2);
                h = baseH * (rise - fall) + sr1 + sr2;
                dhdz = baseH * (dRise / riseLen - dFall / fallLen) + dsr1 + dsr2;
                EvaluateCompositeLabMicroFeatures(xz, out float mh, out float mdx, out float mdz);
                h += mh;
                dhdx += mdx;
                dhdz += mdz;
                return;
            }

            if (xz.x >= LabStepsXMin && xz.x <= LabStepsXMax)
            {
                // 地形 1：多级大阶梯（3 级上升 + 3 级下降，每级 0.42 m，总高 1.26 m，锐化阶缘 LabStepEdgeWidth=0.80m）
                EvaluateStep(xz.y, LabStepHeight, LabStepRiseZ1, LabStepFallZ1, LabStepEdgeWidth, out float h1, out float d1);
                EvaluateStep(xz.y, LabStepHeight, LabStepRiseZ2, LabStepFallZ2, LabStepEdgeWidth, out float h2, out float d2);
                EvaluateStep(xz.y, LabStepHeight, LabStepRiseZ3, LabStepFallZ3, LabStepEdgeWidth, out float h3, out float d3);
                h = h1 + h2 + h3;
                dhdz = d1 + d2 + d3;
                EvaluateCompositeLabMicroFeatures(xz, out float mh, out float mdx, out float mdz);
                h += mh;
                dhdx += mdx;
                dhdz += mdz;
                return;
            }

            if (xz.x >= LabWaveXMin && xz.x <= LabWaveXMax)
            {
                // 地形 2：大波浪丘陵（振幅 0.65 m，波长 9.0 m，抬升基准使波谷贴近 0 m）
                float e1 = SmoothStep01((xz.y - LabWaveEnvFadeStartZ) / LabWaveEnvFadeWidth, out float dE1);
                float e2 = SmoothStep01((xz.y - LabWaveEnvFadeEndZ) / LabWaveEnvFadeWidth, out float dE2);
                dE1 /= LabWaveEnvFadeWidth;
                dE2 /= LabWaveEnvFadeWidth;
                float env = e1 * (1f - e2);
                float dEnv = dE1 * (1f - e2) - e1 * dE2;

                float freq = (2f * math.PI) / LabWaveWavelength;
                EvaluateWave(xz, new float2(0f, 1f), LabWaveAmplitude, freq, 0f, 0f, out float waveH, out _, out float waveDhdz);
                float baseH = LabWaveAmplitude + waveH;
                h = env * baseH;
                dhdz = dEnv * baseH + env * waveDhdz;
                EvaluateCompositeLabMicroFeatures(xz, out float mh, out float mdx, out float mdz);
                h += mh;
                dhdx += mdx;
                dhdz += mdz;
                return;
            }

            if (xz.x >= LabMogulXMin && xz.x <= LabMogulXMax)
            {
                // 地形 3：交叉侧倾丘陵（首尾与左右边缘平滑归零贴回 y=0，最小高度恒 >= 0）
                float lx = xz.x - LabMogulXMid;
                float fz = (2f * math.PI) / 9.0f;
                float fx1 = (2f * math.PI) / 7.5f;
                float fx2 = (2f * math.PI) / 8.5f;
                math.sincos((xz.y - 2f) * fz, out float sz, out float cz);
                math.sincos(lx * fx1, out float sx1, out float cx1);
                math.sincos(lx * fx2, out float sx2, out float cx2);

                float core = 0.80f + 0.52f * sz * cx1 + 0.27f * sx2;
                float dCoreDx = -0.52f * sz * sx1 * fx1 + 0.27f * cx2 * fx2;
                float dCoreDz = 0.52f * cz * fz * cx1;

                float ez1 = SmoothStep01((xz.y - LabMogulEnvFadeStartZ) / LabMogulEnvFadeWidth, out float dEz1);
                float ez2 = SmoothStep01((xz.y - LabMogulEnvFadeEndZ) / LabMogulEnvFadeWidth, out float dEz2);
                dEz1 /= LabMogulEnvFadeWidth;
                dEz2 /= LabMogulEnvFadeWidth;
                float envZ = ez1 * (1f - ez2);
                float dEnvZ = dEz1 * (1f - ez2) - ez1 * dEz2;

                float ex1 = SmoothStep01((xz.x - LabMogulXMin) / LabMogulEdgeFadeX, out float dEx1);
                float ex2 = SmoothStep01((xz.x - (LabMogulXMax - LabMogulEdgeFadeX)) / LabMogulEdgeFadeX, out float dEx2);
                dEx1 /= LabMogulEdgeFadeX;
                dEx2 /= LabMogulEdgeFadeX;
                float envX = ex1 * (1f - ex2);
                float dEnvX = dEx1 * (1f - ex2) - ex1 * dEx2;

                h = envX * envZ * core;
                dhdx = (dEnvX * core + envX * dCoreDx) * envZ;
                dhdz = (dEnvZ * core + envZ * dCoreDz) * envX;
                EvaluateCompositeLabMicroFeatures(xz, out float mh, out float mdx, out float mdz);
                h += mh;
                dhdx += mdx;
                dhdz += mdz;
                return;
            }
        }

        private static void EvaluateCompositeLabMicroFeatures(float2 xz, out float mh, out float mdhdx, out float mdhdz)
        {
            mh = 0f;
            mdhdx = 0f;
            mdhdz = 0f;

            // Z 边界硬裁剪：杜绝污染下方压测区与 VAT 展区
            if (xz.y < LabZMin || xz.y > LabZMax)
            {
                return;
            }

            if (xz.x >= LabSlopeXMin && xz.x <= LabSlopeXMax)
            {
                if (xz.y < 14.0f || xz.y > 20.5f)
                {
                    return;
                }
                const float centerX = 0.5f * (LabSlopeXMin + LabSlopeXMax);
                for (int i = 0; i < LabLaneCount; i++)
                {
                    float laneX = centerX + GetLabLaneOffset(i);
                    float leftX = laneX - LabWheelTrackHalfOffset;
                    float rightX = laneX + LabWheelTrackHalfOffset;
                    // 第 1 组交叉轴炮弹坑（间隔 1.30m 匹配轮式轴距 1.32m）
                    AccumulateBump(xz, rightX, 14.85f, 0.46f, 0.40f, 0.160f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, leftX, 14.85f, 0.46f, 0.40f, -0.155f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, rightX, 16.15f, 0.46f, 0.40f, -0.155f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, leftX, 16.15f, 0.46f, 0.40f, 0.160f, ref mh, ref mdhdx, ref mdhdz);
                    // 第 2 组履带 S 形大波浪区（间隔 0.95m 落在履带 1.18m 接地底段两端）
                    AccumulateBump(xz, rightX, 17.65f, 0.46f, 0.38f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, leftX, 17.65f, 0.46f, 0.38f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, rightX, 18.60f, 0.46f, 0.38f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, leftX, 18.60f, 0.46f, 0.38f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    // 第 3 组山顶后段交叉石沟
                    AccumulateBump(xz, rightX, 19.75f, 0.46f, 0.38f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, leftX, 19.75f, 0.46f, 0.38f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                }
                return;
            }

            if (xz.x >= LabStepsXMin && xz.x <= LabStepsXMax)
            {
                if (xz.y < 12.2f || xz.y > 24.8f)
                {
                    return;
                }
                const float centerX = 0.5f * (LabStepsXMin + LabStepsXMax);
                for (int i = 0; i < LabLaneCount; i++)
                {
                    float laneX = centerX + GetLabLaneOffset(i);
                    float s = (i & 1) == 0 ? 1f : -1f;
                    float sideA = laneX - s * LabWheelTrackHalfOffset;
                    float sideB = laneX + s * LabWheelTrackHalfOffset;
                    AccumulateBump(xz, sideA, 13.0f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 13.0f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 17.8f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 17.8f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 19.1f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 19.1f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 24.0f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 24.0f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                }
                return;
            }

            if (xz.x >= LabWaveXMin && xz.x <= LabWaveXMax)
            {
                if (xz.y < 10.8f || xz.y > 23.2f)
                {
                    return;
                }
                const float centerX = 0.5f * (LabWaveXMin + LabWaveXMax);
                for (int i = 0; i < LabLaneCount; i++)
                {
                    float laneX = centerX + GetLabLaneOffset(i);
                    float s = (i & 1) == 0 ? 1f : -1f;
                    float sideA = laneX - s * LabWheelTrackHalfOffset;
                    float sideB = laneX + s * LabWheelTrackHalfOffset;
                    AccumulateBump(xz, sideA, 11.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 11.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 17.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 17.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 22.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 22.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                }
                return;
            }

            if (xz.x >= LabMogulXMin && xz.x <= LabMogulXMax)
            {
                if (xz.y < 10.8f || xz.y > 23.2f)
                {
                    return;
                }
                const float centerX = LabMogulXMid;
                for (int i = 0; i < LabLaneCount; i++)
                {
                    float laneX = centerX + GetLabLaneOffset(i);
                    float s = (i & 1) == 0 ? 1f : -1f;
                    float sideA = laneX - s * LabWheelTrackHalfOffset;
                    float sideB = laneX + s * LabWheelTrackHalfOffset;
                    AccumulateBump(xz, sideA, 11.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 11.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 17.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 17.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideA, 22.5f, 0.46f, 0.40f, 0.105f, ref mh, ref mdhdx, ref mdhdz);
                    AccumulateBump(xz, sideB, 22.5f, 0.46f, 0.40f, -0.100f, ref mh, ref mdhdx, ref mdhdz);
                }
                return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AccumulateBump(
            float2 xz, float cx, float cz, float rx, float rz, float amp,
            ref float h, ref float dhdx, ref float dhdz)
        {
            if (math.abs(amp) <= 1e-6f || rx <= 1e-4f || rz <= 1e-4f)
            {
                return;
            }
            float ux = (xz.x - cx) / rx;
            if (math.abs(ux) >= 1f)
            {
                return;
            }
            float uz = (xz.y - cz) / rz;
            if (math.abs(uz) >= 1f)
            {
                return;
            }
            math.sincos(math.PI * ux, out float sx, out float cxCos);
            math.sincos(math.PI * uz, out float sz, out float czCos);
            float bx = 0.5f + 0.5f * cxCos;
            float bz = 0.5f + 0.5f * czCos;
            float dbx = (-0.5f * math.PI * sx) / rx;
            float dbz = (-0.5f * math.PI * sz) / rz;
            float b = bx * bz;
            float shape = b * (2f - b);
            float dShape = 2f * (1f - b);
            h += amp * shape;
            dhdx += amp * dShape * (dbx * bz);
            dhdz += amp * dShape * (bx * dbz);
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
