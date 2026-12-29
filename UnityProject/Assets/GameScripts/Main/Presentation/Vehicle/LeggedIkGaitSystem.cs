// 方案 1 · 实战六足世界空间锁脚三角步态与 2-Link 解析逆向运动学（IK）核心系统
// AOT BinGames.Presentation 程序集（Burst + NativeArray + TransformAccessArray），供 HotFix/GameLogic 与 PresentationLab 共用。
// 设计原则：
//   1. 稳态零 GC、零材质克隆、零 Animator/SkinnedMeshRenderer、绝不修改玩法根 Transform 或 SimHash；
//   2. 严格自动标定 6 条腿（fl/mr/rl 组 A、fr/ml/rr 组 B）的节长、Rest 角度、脚底相对 ankle 高度 soleOffsetY 与落脚中心 homeLocalPos；
//   3. 支撑期（Stance）将脚掌世界坐标与朝向完全钉死地面（水平漂移 <= 2 mm，理论 < 0.1 mm），摆动期（Swing）随车身动态预测落点 + 拱形抬脚防刮地；
//   4. 2-Link 平面解析 IK 保持与 Rest 态一致的外拱膝盖，防反折/奇异点 NaN，ankle 贴合地形法线；
//   5. 默认直连 Burst 友好的 MicroReliefSurfaceSampler（自动衔接 VehicleGroundModule.Owner.ActiveSampler），亦支持可选自定义地形高度委托。
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;

namespace BinGames.Presentation
{
    /// <summary>单条腿当前帧只读状态快照（供量化滑步探针与调试 HUD 读取）。</summary>
    public struct LeggedIkFootState
    {
        /// <summary>当前帧脚底中心的世界坐标（由实际关节姿态算出）。</summary>
        public float3 SoleWorldPos;
        /// <summary>支撑期锁定的世界钉地坐标。</summary>
        public float3 PlantedWorldPos;
        /// <summary>脚底贴合的世界地表法线。</summary>
        public float3 GroundNormal;
        /// <summary>摆动进度 [0, 1]（支撑期为 0）。</summary>
        public float SwingProgress;
        /// <summary>当前 3D 伸展率 |hip->ankle| / (L_upper + L_lower)。</summary>
        public float StretchRatio;
        /// <summary>1 = 支撑期着地（Stance），0 = 摆动期离地（Swing）。</summary>
        public byte Grounded;
        /// <summary>三角步态分组：0 = A 组 [fl, mr, rl]，1 = B 组 [fr, ml, rr]。</summary>
        public byte Group;
    }

    /// <summary>自定义地形高度与法线采样委托（可选，未设置时走 Burst 全速 MicroReliefSurfaceSampler 通道）。</summary>
    public delegate void LeggedSurfaceQuery(float worldX, float worldZ, out float height, out float3 normal);

    internal enum LeggedKinematicInputMode : byte
    {
        AutoFromTransform = 0,
        WorldVelocity = 1,
        BodySignals = 2,
    }

    internal struct LeggedHullPoseSample
    {
        public float3 Position;
        public float3 LocalPosition;
        public quaternion Rotation;
        public float UniformScale;
        public byte Valid;
    }

    internal struct LeggedUnitConfig
    {
        public float3 RestHullLocalPos;
        public float RestHullHeightY;
        public byte CanCrouchHull;
    }

    internal struct LeggedUnitInput
    {
        public float3 WorldVelocity;
        public float ForwardSpeed;
        public float YawRateRad;
        public LeggedKinematicInputMode InputMode;
    }

    internal struct LeggedUnitState
    {
        public float3 PrevHullPos;
        public float2 PrevRefXZ;
        public float2 PrevFwdXZ;
        public float3 EstWorldVel;
        public float EstYawRateRad;
        public float EstVeff;
        public float CrouchY;
        public float RoughSmooth;
        public float IdleTime;
        public byte NextGroup;
        public byte Init;
    }

    internal struct LeggedLegCalib
    {
        public float3 HipLocalPos;
        public float3 HomeLocalPos;
        public float3 RestFootOutwardInHull;
        public float UpperLen;
        public float LowerLen;
        public float AlphaUpper;
        public float AlphaLower;
        public float SoleOffsetY;
        public float SideSignZ;
        public float SafeZMinAbs;
        public float SafeZMaxAbs;
        public byte Group;
        public byte IsCorner;
    }

    internal struct LeggedLegState
    {
        public float3 PlantedWorldPos;
        public float3 PlantedNormal;
        public float3 PlantedFootFwdWorld;
        public float3 SmoothedNormal;
        public float2 SwingStartLocalXZ;
        public float SwingStartY;
        public float3 SwingStartNormal;
        public float3 SwingStartFootFwdWorld;
        public float2 SwingTargetLocalXZ;
        public float SwingTargetY;
        public float3 SwingTargetNormal;
        public float3 SwingTargetFootFwdWorld;
        public float3 ActualSoleWorldPos;
        public float StanceTime;
        public float SwingProgress;
        public float SwingDuration;
        public float SwingArcHeight;
        public float StretchRatio;
        public byte Grounded;
    }

    /// <summary>
    /// 供主线程可选委托回退复用的零分配地表采样包装（与 Burst 通道共用同一套步态与 IK 核心数学）。
    /// </summary>
    internal struct DelegateSurfaceSampler : ISurfaceSampler
    {
        private const float FiniteDiffEps = 0.08f;

        public LeggedSurfaceQuery FullQuery;
        public Func<float, float, float> HeightOnlyQuery;

        public void SampleSurface(float2 xz, out float height, out float3 normal)
        {
            if (FullQuery != null)
            {
                FullQuery(xz.x, xz.y, out height, out normal);
                if (!math.isfinite(height))
                {
                    height = 0f;
                }
                float nLenSq = math.lengthsq(normal);
                normal = (math.isfinite(nLenSq) && nLenSq > 1e-6f)
                    ? normal * math.rsqrt(nLenSq)
                    : new float3(0f, 1f, 0f);
                return;
            }

            if (HeightOnlyQuery != null)
            {
                float hC = SafeHeight(HeightOnlyQuery(xz.x, xz.y));
                float hPx = SafeHeight(HeightOnlyQuery(xz.x + FiniteDiffEps, xz.y));
                float hMx = SafeHeight(HeightOnlyQuery(xz.x - FiniteDiffEps, xz.y));
                float hPz = SafeHeight(HeightOnlyQuery(xz.x, xz.y + FiniteDiffEps));
                float hMz = SafeHeight(HeightOnlyQuery(xz.x, xz.y - FiniteDiffEps));
                float inv2Eps = 0.5f / FiniteDiffEps;
                float dhdx = (hPx - hMx) * inv2Eps;
                float dhdz = (hPz - hMz) * inv2Eps;
                float3 n = new float3(-dhdx, 1f, -dhdz);
                float lenSq = math.lengthsq(n);
                height = hC;
                normal = (math.isfinite(lenSq) && lenSq > 1e-8f) ? n * math.rsqrt(lenSq) : new float3(0f, 1f, 0f);
                return;
            }

            height = 0f;
            normal = new float3(0f, 1f, 0f);
        }

        public float SampleHeight(float2 xz)
        {
            if (HeightOnlyQuery != null)
            {
                return SafeHeight(HeightOnlyQuery(xz.x, xz.y));
            }

            if (FullQuery != null)
            {
                FullQuery(xz.x, xz.y, out float h, out _);
                return SafeHeight(h);
            }

            return 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SafeHeight(float h) => math.isfinite(h) ? h : 0f;
    }

    /// <summary>
    /// 纯数学步态状态机与 2-Link 解析 IK 求解核心（无托管引用，Burst 与主线程委托通道共用 100% 同一套算法）。
    /// </summary>
    internal static class LeggedIkSolverCore
    {
        public const int LegCount = 6;
        public const int JointsPerLeg = 3;
        public const int JointsPerUnit = LegCount * JointsPerLeg; // 18

        // 运动学与步态核心标定参数（S76 统一舒展口径：双链对齐 sweep=0.76m / crouch=-0.095m / 角腿摆动外绕弧 0.12m）
        private const float FootRingRadius = 1.45f;
        private const float MinHalfStride = 0.340f;
        private const float CruiseHalfStride = 0.380f; // 平地 1.6~2.2 m/s 稳态跨距 ~0.76 m，对齐 VAT S76 (1.52 m/周期)
        private const float SprintHalfStrideBonus = 0.004f; // 5.6 m/s 疾跑微扩至 ~0.384 m（sweep=0.768 m），兼顾 OBB ≥ 0.085 m 与伸展余量
        private const float MaxLocalExcursionX = 0.395f;
        private const float MinLiftHeight = 0.220f;
        private const float LiftHeightSpeedBonus = 0.016f;
        private const float CornerSwingOutZ = 0.120f;  // 角腿摆动期横向平滑外绕弧峰值（+0.12m * sin²(πu)，u=0/1 位置与速度归零）
        private const float MinSwingDuration = 0.146f;     // 稳态保 >= 9 帧摆动，根治短摆动关节甩鞭
        private const float TightAccelMinSwingDuration = 0.108f; // 急加速/高伸展防拉断保护下限（仍 >= 6.5 帧，绝不出现 2 帧瞬移甩鞭）
        private const float MaxSwingDuration = 0.520f;     // 1.6 m/s 慢走保 ~1.05 Hz 沉稳重机甲步频
        private const float IdleSettleSwingDuration = 0.240f;
        private const float NormalMinStanceDwell = 0.112f; // 硬驻留期（>= 6 帧），彻底根治落地后 <= 4 帧连点抖动
        private const float SprintMinStanceDwell = 0.097f;
        private const float AbsoluteMinStanceDwell = 0.088f; // 极端伸展保护亦保 > 5 帧（60fps 下连点 == 0）
        private const float CombatCrouchDepth = 0.095f;    // 行走自动微蹲 -95 mm（对齐 VAT S76），释放前后四肢外展余量
        private const float RoughTerrainExtraCrouch = 0.050f; // 锁定大起伏总下蹲上限 0.095+0.050+0.065 = 0.210 m 不变，保越野腹底净空
        private const float RoughStretchExtraCrouch = 0.065f;
        private const float IdleSpeedThreshold = 0.05f;
        private const float IdleYawRateRadThreshold = 0.034906585f; // 2 deg/s
        private const float IdleSettleDelaySeconds = 0.15f;
        private const float IdleSettleTriggerDist = 0.14f;
        private const float IdleSettleCoStepDist = 0.06f;
        private const float TeleportDistanceSq = 1.44f; // 1.2 m 单帧瞬移保护（正常 5.6m/s 即使 2× 倍速单帧位移也仅 ~0.19m）
        private const float MaxPlanarSpeedClamp = 25f;
        private const float ReachSafeFactor = 0.938f;
        private const float StepSlopeReachSafeFactor = 0.915f; // 陡坡/阶缘（normal.y < 0.94）按倾斜脚踝真实 3D 距离预留余量，根治 BigSteps 落地过伸拉扯
        private const float StretchTriggerThreshold = 0.952f;
        private const float SoftIkStretchStart = 0.995f;   // 可达区间内绝对零拉扯（0.00 mm 滑步），极端越障 C1 软缓冲防膝盖伸直奇异突变
        private const float MaxIkStretchFactor = 0.999f;
        private const float MaxAnkleTiltCos = 0.78801075f; // cos(38°)：机械脚踝倾角保护上限
        private const float MaxAnkleYawTwistRad = 0.9599311f; // 55°：宽幅大步距下防脚掌偏转夹死或侵占中腿通道
        private const float StanceYawTriggerRad = 0.6195919f; // 35.5°：原地猛转时提前换脚，防脚踝拧麻花

        public static void StepUnit<TSampler>(
            int unitIndex,
            float dt,
            ref TSampler sampler,
            in LeggedHullPoseSample hull,
            in LeggedUnitConfig cfg,
            in LeggedUnitInput input,
            ref LeggedUnitState uState,
            NativeArray<LeggedLegCalib> calibs,
            NativeArray<LeggedLegState> legStates,
            NativeArray<quaternion> outJointRots,
            NativeArray<float3> outHullLocalPos,
            NativeArray<byte> outUnitValid)
            where TSampler : struct, ISurfaceSampler
        {
            if (hull.Valid == 0)
            {
                outUnitValid[unitIndex] = 0;
                return;
            }

            float hullScale = hull.UniformScale > 1e-4f ? hull.UniformScale : 1f;
            float invHullScale = 1f / hullScale;
            float3 hullPos = hull.Position;
            quaternion hullRot = math.normalize(hull.Rotation);
            quaternion invHullRot = math.inverse(hullRot);

            // p_hull 约定：局部 +X 为车头、+Y 为上、+Z 为左（与 mch_player_legged_base.prefab 实测严格一致）
            float3 hullFwdRaw = math.mul(hullRot, new float3(1f, 0f, 0f));
            float2 fwdXZ = hullFwdRaw.xz;
            float fwdLenSq = math.lengthsq(fwdXZ);
            if (fwdLenSq > 1e-6f)
            {
                fwdXZ *= math.rsqrt(fwdLenSq);
            }
            else
            {
                fwdXZ = new float2(1f, 0f);
            }
            // Unity 左手系：cross(fwd, up) = (-fwd.z, 0, fwd.x) 指向车体左侧 (+Z_local)
            float2 leftXZ = new float2(-fwdXZ.y, fwdXZ.x);

            float3 hullUp = math.mul(hullRot, new float3(0f, 1f, 0f));
            float tiltSin = math.sqrt(math.max(0f, 1f - math.min(1f, hullUp.y * hullUp.y)));

            // 消除 p_hull 离地 0.446 m 侧倾杠杆臂：将步态水平参考中心投影回底盘基座平面（根治交叉丘陵侧倾 20° 诱发假横移抖动）
            float curCrouchOffsetY = cfg.CanCrouchHull != 0 ? (hull.LocalPosition.y - cfg.RestHullLocalPos.y) : 0f;
            float curHullHeightY = math.max(0.15f, cfg.RestHullHeightY + curCrouchOffsetY);
            float3 chassisBaseWorld = hullPos - math.mul(hullRot, new float3(0f, curHullHeightY * hullScale, 0f));
            float2 refXZ = chassisBaseWorld.xz;

            int legBase = unitIndex * LegCount;
            int jointBase = unitIndex * JointsPerUnit;

            // 检测首次初始化或单帧传送/原点平移，避免跨图拉丝
            bool needSnapInit = uState.Init == 0;
            if (!needSnapInit)
            {
                float3 hullDelta = hullPos - uState.PrevHullPos;
                if (math.lengthsq(hullDelta.xz) > TeleportDistanceSq || math.abs(hullDelta.y) > 2.5f)
                {
                    needSnapInit = true;
                }
            }

            // 已初始化且暂停（dt <= 0）时：严格冻结步态状态、蹲姿与关节变换，帧间跳变 == 0
            if (!needSnapInit && dt <= 0f)
            {
                outHullLocalPos[unitIndex] = hull.LocalPosition;
                outUnitValid[unitIndex] = 0;
                return;
            }

            if (needSnapInit)
            {
                if (cfg.CanCrouchHull != 0 && math.abs(curCrouchOffsetY) > 1e-5f)
                {
                    hullPos += math.mul(hullRot, new float3(0f, -curCrouchOffsetY * hullScale, 0f));
                }
                outHullLocalPos[unitIndex] = cfg.RestHullLocalPos;

                uState.PrevHullPos = hullPos;
                uState.PrevRefXZ = refXZ;
                uState.PrevFwdXZ = fwdXZ;
                uState.EstWorldVel = float3.zero;
                uState.EstYawRateRad = 0f;
                uState.EstVeff = 0f;
                uState.CrouchY = 0f;
                uState.RoughSmooth = 0f;
                uState.IdleTime = 0f;
                uState.NextGroup = 0;
                uState.Init = 1;

                for (int i = 0; i < LegCount; i++)
                {
                    LeggedLegCalib c = calibs[legBase + i];
                    float2 homeWorldXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, c.HomeLocalPos.xz * hullScale);
                    sampler.SampleSurface(homeWorldXZ, out float gy, out float3 gn);
                    gn = ClampNormalTilt(gn);

                    float3 footFwd = ComputeChassisFootOutwardWorld(c.RestFootOutwardInHull, fwdXZ, leftXZ, gn);
                    float3 planted = new float3(homeWorldXZ.x, gy, homeWorldXZ.y);

                    LeggedLegState ls = new LeggedLegState
                    {
                        PlantedWorldPos = planted,
                        PlantedNormal = gn,
                        PlantedFootFwdWorld = footFwd,
                        SmoothedNormal = gn,
                        SwingStartLocalXZ = c.HomeLocalPos.xz,
                        SwingStartY = gy,
                        SwingStartNormal = gn,
                        SwingStartFootFwdWorld = footFwd,
                        SwingTargetLocalXZ = c.HomeLocalPos.xz,
                        SwingTargetY = gy,
                        SwingTargetNormal = gn,
                        SwingTargetFootFwdWorld = footFwd,
                        ActualSoleWorldPos = planted,
                        StanceTime = 0.5f,
                        SwingProgress = 0f,
                        SwingDuration = 0.22f,
                        SwingArcHeight = MinLiftHeight * hullScale,
                        StretchRatio = 0.7f,
                        Grounded = 1,
                    };

                    SolveLegAndWrite(
                        jointBase + i * JointsPerLeg,
                        hullPos, hullRot, invHullRot, hullScale, invHullScale,
                        in c, planted, gn, footFwd,
                        out ls.ActualSoleWorldPos, out ls.StretchRatio,
                        outJointRots);

                    legStates[legBase + i] = ls;
                }

                outUnitValid[unitIndex] = 1;
                return;
            }

            // 1. 解析并平滑线速度与偏航角速度（全模式统一抗变帧率与微抖滤波，上行加速快响应、下行平稳衰减）
            float safeDt = math.min(dt, 0.25f);
            float3 rawVel;
            float rawYawRate;

            if (input.InputMode == LeggedKinematicInputMode.WorldVelocity)
            {
                rawVel = math.all(math.isfinite(input.WorldVelocity))
                    ? new float3(input.WorldVelocity.x, 0f, input.WorldVelocity.z)
                    : float3.zero;
                rawYawRate = math.isfinite(input.YawRateRad) ? input.YawRateRad : 0f;
            }
            else if (input.InputMode == LeggedKinematicInputMode.BodySignals)
            {
                float spd = math.isfinite(input.ForwardSpeed) ? input.ForwardSpeed : 0f;
                rawVel = new float3(fwdXZ.x * spd, 0f, fwdXZ.y * spd);
                rawYawRate = math.isfinite(input.YawRateRad) ? input.YawRateRad : 0f;
            }
            else
            {
                // 自动差分使用抗侧倾底盘基座 refXZ，避免侧倾摇摆混入虚假横向速度
                float2 dRef = refXZ - uState.PrevRefXZ;
                float invDt = 1f / math.max(safeDt, 1e-5f);
                rawVel = new float3(dRef.x * invDt, 0f, dRef.y * invDt);
                float sinYaw = uState.PrevFwdXZ.y * fwdXZ.x - uState.PrevFwdXZ.x * fwdXZ.y;
                float cosYaw = uState.PrevFwdXZ.x * fwdXZ.x + uState.PrevFwdXZ.y * fwdXZ.y;
                rawYawRate = math.atan2(sinYaw, cosYaw) * invDt;
                if (math.length(rawVel.xz) > MaxPlanarSpeedClamp || dt > 0.5f)
                {
                    rawVel = float3.zero;
                    rawYawRate = 0f;
                }
            }

            uState.PrevRefXZ = refXZ;
            uState.PrevFwdXZ = fwdXZ;

            float rawSpeed = math.length(rawVel.xz);
            float estSpeedNow = math.length(uState.EstWorldVel.xz);
            float tauVel = rawSpeed > estSpeedNow + 0.25f ? 0.022f : 0.045f;
            float alphaVel = 1f - math.exp(-safeDt / tauVel);
            float alphaYaw = 1f - math.exp(-safeDt / 0.045f);
            uState.EstWorldVel = math.lerp(uState.EstWorldVel, rawVel, alphaVel);
            uState.EstYawRateRad = math.lerp(uState.EstYawRateRad, rawYawRate, alphaYaw);
            if (rawSpeed < 0.005f && math.length(uState.EstWorldVel.xz) < 0.02f)
            {
                uState.EstWorldVel = float3.zero;
            }
            if (math.abs(rawYawRate) < 0.005f && math.abs(uState.EstYawRateRad) < 0.01f)
            {
                uState.EstYawRateRad = 0f;
            }

            float3 worldVel = uState.EstWorldVel;
            float yawRateRad = uState.EstYawRateRad;
            float planarSpeed = math.length(worldVel.xz);
            float absYawRate = math.abs(yawRateRad);
            float rawVeff = rawSpeed + math.abs(rawYawRate) * FootRingRadius * hullScale;
            float filtVeff = planarSpeed + absYawRate * FootRingRadius * hullScale;
            float alphaEnv = 1f - math.exp(-safeDt / (rawVeff > uState.EstVeff ? 0.025f : 0.080f));
            uState.EstVeff = math.lerp(uState.EstVeff, rawVeff, alphaEnv);
            float vEff = math.max(filtVeff, uState.EstVeff);
            float vEffTiming = math.max(vEff, rawVeff);

            // 评估地形起伏度（平地与 6 cm 微波浪均为 0，仅在陡坡/大台阶/交叉丘陵等极端地形平滑介入）
            float footYMin = 1e9f;
            float footYMax = -1e9f;
            float maxGroundedStretchPrev = 0f;
            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegState ls = legStates[legBase + i];
                float yy = ls.Grounded != 0 ? ls.PlantedWorldPos.y : ls.SwingTargetY;
                footYMin = math.min(footYMin, yy);
                footYMax = math.max(footYMax, yy);
                if (ls.Grounded != 0)
                {
                    maxGroundedStretchPrev = math.max(maxGroundedStretchPrev, ls.StretchRatio);
                }
            }
            float spreadT = math.saturate(((footYMax - footYMin) * invHullScale - 0.14f) / 0.35f);
            float tiltT = math.saturate((tiltSin - 0.07f) / 0.25f);
            float rawRough = math.max(spreadT, tiltT);
            float alphaRough = 1f - math.exp(-safeDt / (rawRough > uState.RoughSmooth ? 0.08f : 0.25f));
            uState.RoughSmooth = math.lerp(uState.RoughSmooth, rawRough, alphaRough);
            float roughT = uState.RoughSmooth;

            // 方案 B 行走微蹲与极端起伏柔顺下蹲（同帧生效零延迟：先同步位移 hullPos 再写 p_hull.localPosition）
            if (cfg.CanCrouchHull != 0)
            {
                float moveGate = math.saturate((vEff * invHullScale - 0.10f) / 0.50f);
                float extraSquat = RoughTerrainExtraCrouch * roughT
                                   + RoughStretchExtraCrouch * roughT * math.saturate((maxGroundedStretchPrev - 0.88f) / 0.08f);
                float targetCrouch = -(CombatCrouchDepth + extraSquat) * moveGate;
                float tauCrouch = (targetCrouch < uState.CrouchY && roughT > 0.15f) ? 0.045f : 0.16f;
                float alphaCrouch = 1f - math.exp(-safeDt / tauCrouch);
                float newCrouchY = math.lerp(uState.CrouchY, targetCrouch, alphaCrouch);
                float actualDeltaY = newCrouchY - curCrouchOffsetY;
                uState.CrouchY = newCrouchY;
                hullPos += math.mul(hullRot, new float3(0f, actualDeltaY * hullScale, 0f));
                outHullLocalPos[unitIndex] = cfg.RestHullLocalPos + new float3(0f, newCrouchY, 0f);
            }
            else
            {
                uState.CrouchY = 0f;
                outHullLocalPos[unitIndex] = cfg.RestHullLocalPos;
            }

            uState.PrevHullPos = hullPos;

            // 方案 B 大步幅低频调度：平地 1.6~5.6 m/s 全跨距 0.84~0.86 m；急弯与极端起伏轻微收敛防干涉（保 CrossMogul 步频 <= 1.70 Hz）
            float turnScale = 1f / (1f + 0.30f * absYawRate);
            float roughScale = 1f - 0.03f * roughT;
            float speedT = math.saturate((vEff * invHullScale - 0.15f) / 1.05f);
            float sprintT = math.saturate((vEffTiming * invHullScale - 2.80f) / 2.80f);
            float halfStride = (math.lerp(MinHalfStride, CruiseHalfStride, speedT) + SprintHalfStrideBonus * sprintT)
                               * turnScale * roughScale * hullScale;
            float liftHeight = (MinLiftHeight + LiftHeightSpeedBonus * math.saturate((vEff * invHullScale - 0.30f) / 5.0f)) * hullScale;
            float nomSwingDur = math.clamp((1.93f * halfStride) / math.max(vEffTiming, 0.25f * hullScale), MinSwingDuration, MaxSwingDuration);
            float minStanceDwell = math.lerp(NormalMinStanceDwell, SprintMinStanceDwell, sprintT);

            if (planarSpeed < IdleSpeedThreshold && absYawRate < IdleYawRateRadThreshold)
            {
                uState.IdleTime += safeDt;
            }
            else
            {
                uState.IdleTime = 0f;
            }

            // 2. 摆动中腿精修落点并维持 3D 可达圆钳制，支撑中腿计算局部坐标、伸展率、偏航余弦与有符号后移量
            // （支撑腿的理想前瞻落点延后到实际起脚帧按需采样，纯只读数学逐位等价，大幅削减稳态与空闲期冗余采样）
            float2 fdirL0 = default, fdirL1 = default, fdirL2 = default, fdirL3 = default, fdirL4 = default, fdirL5 = default;
            float2 curL0 = default, curL1 = default, curL2 = default, curL3 = default, curL4 = default, curL5 = default;
            float str0 = 0f, str1 = 0f, str2 = 0f, str3 = 0f, str4 = 0f, str5 = 0f;
            float yawCos0 = 1f, yawCos1 = 1f, yawCos2 = 1f, yawCos3 = 1f, yawCos4 = 1f, yawCos5 = 1f;
            float sBeh0 = 0f, sBeh1 = 0f, sBeh2 = 0f, sBeh3 = 0f, sBeh4 = 0f, sBeh5 = 0f;

            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegCalib c = calibs[legBase + i];
                LeggedLegState ls = legStates[legBase + i];

                float2 footDirLocal = ComputeFootDirLocal(refXZ, fwdXZ, leftXZ, hullScale, worldVel.xz, yawRateRad, in c);
                SetFloat2(i, footDirLocal, ref fdirL0, ref fdirL1, ref fdirL2, ref fdirL3, ref fdirL4, ref fdirL5);

                // 摆动中腿：前 65% 平滑微调车身局部目标，后 35% 锁定平面落点并持续维持精确 3D 可达圆钳制（防大台阶/侧倾落地过伸）
                if (ls.Grounded == 0)
                {
                    float3 hipWorld = hullPos + math.mul(hullRot, c.HipLocalPos * hullScale);
                    float2 hipPlanarXZ = WorldXZToHullPlanar(hipWorld.xz, refXZ, fwdXZ, leftXZ) * invHullScale;

                    if (ls.SwingProgress < 0.65f)
                    {
                        ComputeIdealTarget(
                            ref sampler,
                            refXZ, hipWorld, fwdXZ, leftXZ, hipPlanarXZ, hullScale, invHullScale,
                            worldVel.xz, yawRateRad, halfStride, in c,
                            out _, out _, out float2 targetLocalXZ, out _);
                        float refineWeight = (1f - ls.SwingProgress / 0.65f) * (1f - math.exp(-safeDt / 0.040f));
                        ls.SwingTargetLocalXZ = math.lerp(ls.SwingTargetLocalXZ, targetLocalXZ, refineWeight);
                    }

                    float2 prevTargetXZ = ls.SwingTargetLocalXZ;
                    float2 twXZ0 = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, prevTargetXZ * hullScale);
                    sampler.SampleSurface(twXZ0, out float tgy0, out float3 tgn0);
                    float2 clampedTargetXZ = ClampLocalFootTargetXZ(
                        in c, prevTargetXZ, refXZ, fwdXZ, leftXZ, hullScale, invHullScale, hipWorld, hipPlanarXZ, tgy0, tgn0);
                    ls.SwingTargetLocalXZ = clampedTargetXZ;

                    float tgy;
                    float3 tgn;
                    if (clampedTargetXZ.x == prevTargetXZ.x && clampedTargetXZ.y == prevTargetXZ.y)
                    {
                        tgy = tgy0;
                        tgn = tgn0;
                    }
                    else
                    {
                        float2 twXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, clampedTargetXZ * hullScale);
                        sampler.SampleSurface(twXZ, out tgy, out tgn);
                    }
                    tgn = ClampNormalTilt(tgn);
                    ls.SwingTargetY = tgy;
                    ls.SwingTargetNormal = tgn;
                    ls.SwingTargetFootFwdWorld = ComputeChassisFootOutwardWorld(c.RestFootOutwardInHull, fwdXZ, leftXZ, tgn);
                    legStates[legBase + i] = ls;
                    continue;
                }

                float2 curLocalXZ = WorldXZToHullPlanar(ls.PlantedWorldPos.xz, refXZ, fwdXZ, leftXZ) * invHullScale;
                float3 plantedAnkleW = ls.PlantedWorldPos + ls.PlantedNormal * (c.SoleOffsetY * hullScale);
                float3 plantedAnkleInHull = math.mul(invHullRot, plantedAnkleW - hullPos) * invHullScale;
                float stretch = math.length(plantedAnkleInHull - c.HipLocalPos) / math.max(c.UpperLen + c.LowerLen, 1e-4f);

                float3 desiredOutW = ComputeChassisFootOutwardWorld(c.RestFootOutwardInHull, fwdXZ, leftXZ, ls.PlantedNormal);
                float yawCos = math.clamp(math.dot(math.normalize(ls.PlantedFootFwdWorld), desiredOutW), -1f, 1f);

                // 有符号后移量：仅当脚掌相对 home 向运动反方向滞后时为正；刚落地在车前时为负，彻底杜绝落地同帧幽灵反弹
                float signedBehind = -math.dot(curLocalXZ - c.HomeLocalPos.xz, footDirLocal) * hullScale;

                SetFloat2(i, curLocalXZ, ref curL0, ref curL1, ref curL2, ref curL3, ref curL4, ref curL5);
                SetFloat(i, stretch, ref str0, ref str1, ref str2, ref str3, ref str4, ref str5);
                SetFloat(i, yawCos, ref yawCos0, ref yawCos1, ref yawCos2, ref yawCos3, ref yawCos4, ref yawCos5);
                SetFloat(i, signedBehind, ref sBeh0, ref sBeh1, ref sBeh2, ref sBeh3, ref sBeh4, ref sBeh5);
            }

            // 3. 推进支撑驻留时间与摆动进度（仅在急加速或对侧伸展逼近阈值时平滑提速，稳态 5.6 m/s 保 9 帧柔顺摆动）
            bool rapidAccel = rawVeff > vEff + 0.06f * hullScale;
            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegState ls = legStates[legBase + i];
                if (ls.Grounded != 0)
                {
                    ls.StanceTime += safeDt;
                    legStates[legBase + i] = ls;
                    continue;
                }

                LeggedLegCalib c = calibs[legBase + i];
                byte oppGroup = (byte)(1 - c.Group);

                float minOppRem = 999f;
                float oppMaxStretch = 0f;
                for (int oi = 0; oi < LegCount; oi++)
                {
                    LeggedLegCalib oc = calibs[legBase + oi];
                    if (oc.Group != oppGroup)
                    {
                        continue;
                    }
                    LeggedLegState ols = legStates[legBase + oi];
                    if (ols.Grounded == 0)
                    {
                        continue;
                    }
                    float oSb = GetFloat(oi, sBeh0, sBeh1, sBeh2, sBeh3, sBeh4, sBeh5);
                    float rem = math.max(0.02f * hullScale, halfStride - oSb);
                    minOppRem = math.min(minOppRem, rem);
                    if (oSb > -0.05f * hullScale || ols.StanceTime > 0.10f)
                    {
                        oppMaxStretch = math.max(oppMaxStretch, GetFloat(oi, str0, str1, str2, str3, str4, str5));
                    }
                }

                float effDur = math.min(ls.SwingDuration, nomSwingDur);
                if (minOppRem < 900f && vEffTiming > 0.25f * hullScale)
                {
                    float remFrac = math.max(1e-4f, 1f - ls.SwingProgress);
                    float kAvail = rapidAccel ? 0.78f : 1.04f;
                    float durFloor = rapidAccel ? TightAccelMinSwingDuration : 0.140f;
                    float availTime = (kAvail * minOppRem) / math.max(vEffTiming, 0.25f * hullScale);
                    if (remFrac * effDur > availTime)
                    {
                        effDur = math.max(durFloor, availTime / remFrac);
                    }
                }
                if ((oppMaxStretch >= 0.942f || (rapidAccel && oppMaxStretch >= 0.910f)) && ls.SwingProgress < 0.85f)
                {
                    effDur = math.max(0.105f, math.min(effDur, 0.115f));
                }

                ls.SwingProgress += safeDt / math.max(effDur, 1e-4f);
                if (ls.SwingProgress >= 1f)
                {
                    // 落脚瞬间再做一次精确倾斜脚踝 3D 可达圆保护，保证陡坡/阶缘落地即零过伸、零拉扯漂移
                    float3 hipWorldL = hullPos + math.mul(hullRot, c.HipLocalPos * hullScale);
                    float2 hipPlanarL = WorldXZToHullPlanar(hipWorldL.xz, refXZ, fwdXZ, leftXZ) * invHullScale;
                    float2 prevLandXZ = ls.SwingTargetLocalXZ;
                    float2 landXZ0 = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, prevLandXZ * hullScale);
                    sampler.SampleSurface(landXZ0, out float lgy0, out float3 lgn0);
                    float2 clampedLandXZ = ClampLocalFootTargetXZ(
                        in c, prevLandXZ, refXZ, fwdXZ, leftXZ, hullScale, invHullScale, hipWorldL, hipPlanarL, lgy0, lgn0);
                    ls.SwingTargetLocalXZ = clampedLandXZ;

                    float2 landXZ;
                    float lgy;
                    float3 lgn;
                    if (clampedLandXZ.x == prevLandXZ.x && clampedLandXZ.y == prevLandXZ.y)
                    {
                        landXZ = landXZ0;
                        lgy = lgy0;
                        lgn = lgn0;
                    }
                    else
                    {
                        landXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, clampedLandXZ * hullScale);
                        sampler.SampleSurface(landXZ, out lgy, out lgn);
                    }
                    lgn = ClampNormalTilt(lgn);

                    ls.SwingProgress = 0f;
                    ls.Grounded = 1;
                    ls.StanceTime = 0f;
                    ls.PlantedWorldPos = new float3(landXZ.x, lgy, landXZ.y);
                    ls.PlantedNormal = lgn;
                    ls.PlantedFootFwdWorld = ComputeChassisFootOutwardWorld(c.RestFootOutwardInHull, fwdXZ, leftXZ, lgn);

                    // 立即刷新落地腿的局部坐标、伸展率与有符号后移量，供本帧后续对侧起脚判断使用
                    float2 landedLocalXZ = WorldXZToHullPlanar(landXZ, refXZ, fwdXZ, leftXZ) * invHullScale;
                    float3 landedAnkleW = ls.PlantedWorldPos + ls.PlantedNormal * (c.SoleOffsetY * hullScale);
                    float3 landedAnkleH = math.mul(invHullRot, landedAnkleW - hullPos) * invHullScale;
                    float landedStretch = math.length(landedAnkleH - c.HipLocalPos) / math.max(c.UpperLen + c.LowerLen, 1e-4f);
                    float2 fdL = GetFloat2(i, fdirL0, fdirL1, fdirL2, fdirL3, fdirL4, fdirL5);
                    float landedSb = -math.dot(landedLocalXZ - c.HomeLocalPos.xz, fdL) * hullScale;

                    SetFloat2(i, landedLocalXZ, ref curL0, ref curL1, ref curL2, ref curL3, ref curL4, ref curL5);
                    SetFloat(i, landedStretch, ref str0, ref str1, ref str2, ref str3, ref str4, ref str5);
                    SetFloat(i, 1f, ref yawCos0, ref yawCos1, ref yawCos2, ref yawCos3, ref yawCos4, ref yawCos5);
                    SetFloat(i, landedSb, ref sBeh0, ref sBeh1, ref sBeh2, ref sBeh3, ref sBeh4, ref sBeh5);
                }

                legStates[legBase + i] = ls;
            }

            // 4. 三角步态协同起脚决策（A=[fl,mr,rl], B=[fr,ml,rr]；有符号滞后触发 + 硬驻留门禁）
            bool allSixNearHome = true;
            for (int i = 0; i < LegCount; i++)
            {
                if (legStates[legBase + i].Grounded == 0)
                {
                    allSixNearHome = false;
                    break;
                }
                float2 cl = GetFloat2(i, curL0, curL1, curL2, curL3, curL4, curL5);
                float dHome = math.length(cl - calibs[legBase + i].HomeLocalPos.xz) * hullScale;
                if (dHome >= halfStride * 0.42f)
                {
                    allSixNearHome = false;
                    break;
                }
            }

            float frameMargin = math.min(0.030f * hullScale, vEff * safeDt * 0.34f);
            float cosStanceYawTrigger = math.cos(StanceYawTriggerRad);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                byte g = attempt == 0 ? uState.NextGroup : (byte)(1 - uState.NextGroup);
                byte opp = (byte)(1 - g);

                bool groupAllGrounded = true;
                bool oppAllGrounded = true;
                bool oppAlmostDone = true;
                float oppMinProgress = 1f;
                bool groupLaneBreach = false;
                float maxSignedBehind = -999f;
                float maxErrHome = 0f;
                float maxStretchTrailing = 0f;
                float minYawCos = 1f;
                float minGroupStanceTime = 999f;

                for (int i = 0; i < LegCount; i++)
                {
                    LeggedLegCalib c = calibs[legBase + i];
                    LeggedLegState ls = legStates[legBase + i];
                    if (c.Group == g)
                    {
                        if (ls.Grounded == 0)
                        {
                            groupAllGrounded = false;
                            break;
                        }
                        minGroupStanceTime = math.min(minGroupStanceTime, ls.StanceTime);
                        float sb = GetFloat(i, sBeh0, sBeh1, sBeh2, sBeh3, sBeh4, sBeh5);
                        maxSignedBehind = math.max(maxSignedBehind, sb);
                        float2 cl = GetFloat2(i, curL0, curL1, curL2, curL3, curL4, curL5);
                        maxErrHome = math.max(maxErrHome, math.length(cl - c.HomeLocalPos.xz) * hullScale);
                        // 仅后撤侧/已过中段支撑腿允许触发伸展换脚，绝不对刚落在车前方的支撑腿误触发弹起
                        if (sb > -0.05f * hullScale || ls.StanceTime > 0.10f)
                        {
                            maxStretchTrailing = math.max(maxStretchTrailing, GetFloat(i, str0, str1, str2, str3, str4, str5));
                        }
                        minYawCos = math.min(minYawCos, GetFloat(i, yawCos0, yawCos1, yawCos2, yawCos3, yawCos4, yawCos5));

                        // 急弯通道防侵界（直行大起伏使用宽松迟滞 0.14 m，急弯收紧至 0.04 m 防 OBB 擦碰）
                        float absZ = math.abs(cl.y);
                        float zPad = absYawRate > 0.25f ? 0.04f : 0.14f;
                        if ((c.IsCorner != 0 && absZ > c.SafeZMaxAbs + zPad)
                            || (c.IsCorner == 0 && absZ < c.SafeZMinAbs - zPad))
                        {
                            groupLaneBreach = true;
                        }
                    }
                    else
                    {
                        if (ls.Grounded == 0)
                        {
                            oppAllGrounded = false;
                            oppMinProgress = math.min(oppMinProgress, ls.SwingProgress);
                            if (ls.SwingProgress < 0.88f)
                            {
                                oppAlmostDone = false;
                            }
                        }
                    }
                }

                if (!groupAllGrounded)
                {
                    continue;
                }

                bool dwellOk = (minGroupStanceTime >= minStanceDwell)
                               || (maxStretchTrailing >= 0.960f && minGroupStanceTime >= AbsoluteMinStanceDwell);
                if (!dwellOk)
                {
                    continue;
                }

                bool canOverlap = ((maxStretchTrailing >= 0.948f
                                    || groupLaneBreach
                                    || (maxSignedBehind >= halfStride - frameMargin && vEffTiming > 3.5f * hullScale))
                                   && oppAlmostDone)
                                  || (maxStretchTrailing >= 0.962f && oppMinProgress >= 0.50f);
                if (!oppAllGrounded && !canOverlap)
                {
                    continue;
                }

                bool triggerNormal = maxSignedBehind >= (halfStride - frameMargin)
                                     || maxStretchTrailing >= StretchTriggerThreshold
                                     || minYawCos <= cosStanceYawTrigger
                                     || groupLaneBreach;

                // 起步破对称：6 脚均在站姿附近且开始移动时，优先放行 NextGroup 立即进入 180° 错相三角步态
                bool triggerStartup = allSixNearHome
                                      && vEffTiming > 0.15f * hullScale
                                      && g == uState.NextGroup
                                      && (maxSignedBehind >= 0.02f * hullScale || vEffTiming > 1.0f * hullScale);

                // 停稳自然收脚：静止超 0.15s 且劈叉偏离 home > 0.14m 时温和迈回站姿，绝不瞬移弹回
                bool triggerIdleSettle = uState.IdleTime > IdleSettleDelaySeconds
                                         && maxErrHome > IdleSettleTriggerDist * hullScale
                                         && oppAllGrounded;

                if (!triggerNormal && !triggerStartup && !triggerIdleSettle)
                {
                    continue;
                }

                float launchDur = triggerIdleSettle ? IdleSettleSwingDuration : nomSwingDur;
                if (!triggerIdleSettle && oppAllGrounded && vEffTiming > 0.25f * hullScale)
                {
                    float minOppRem = 999f;
                    for (int oi = 0; oi < LegCount; oi++)
                    {
                        if (calibs[legBase + oi].Group != opp)
                        {
                            continue;
                        }
                        float oSb = GetFloat(oi, sBeh0, sBeh1, sBeh2, sBeh3, sBeh4, sBeh5);
                        minOppRem = math.min(minOppRem, math.max(0.04f * hullScale, halfStride - oSb));
                    }
                    if (rapidAccel || minOppRem < halfStride * 0.75f)
                    {
                        float safeDur = (0.78f * minOppRem) / math.max(vEffTiming, 0.25f * hullScale);
                        launchDur = math.clamp(math.min(nomSwingDur, safeDur), 0.112f, MaxSwingDuration);
                    }
                    else
                    {
                        float safeDur = (1.04f * minOppRem) / math.max(vEffTiming, 0.25f * hullScale);
                        launchDur = math.clamp(math.min(nomSwingDur, safeDur), MinSwingDuration, MaxSwingDuration);
                    }
                }

                // 起脚当帧预推 0.5 帧摆动相位，消除 launch 帧停滞原地与次帧二阶加速度尖峰
                float initProgress = math.min(0.10f, 0.5f * safeDt / math.max(launchDur, 1e-4f));
                bool anyLaunched = false;
                for (int i = 0; i < LegCount; i++)
                {
                    LeggedLegCalib c = calibs[legBase + i];
                    if (c.Group != g)
                    {
                        continue;
                    }

                    float2 cl = GetFloat2(i, curL0, curL1, curL2, curL3, curL4, curL5);
                    float dHome = math.length(cl - c.HomeLocalPos.xz) * hullScale;
                    if (triggerIdleSettle && dHome < IdleSettleCoStepDist * hullScale)
                    {
                        continue;
                    }

                    float3 hipWorld = hullPos + math.mul(hullRot, c.HipLocalPos * hullScale);
                    float2 hipPlanarXZ = WorldXZToHullPlanar(hipWorld.xz, refXZ, fwdXZ, leftXZ) * invHullScale;
                    ComputeIdealTarget(
                        ref sampler,
                        refXZ, hipWorld, fwdXZ, leftXZ, hipPlanarXZ, hullScale, invHullScale,
                        worldVel.xz, yawRateRad, halfStride, in c,
                        out float3 launchTargetW, out float3 launchTargetN, out float2 launchTargetLocalXZ, out _);

                    LeggedLegState ls = legStates[legBase + i];
                    ls.Grounded = 0;
                    ls.SwingProgress = initProgress;
                    ls.SwingDuration = launchDur;
                    ls.SwingStartLocalXZ = cl;
                    ls.SwingStartY = ls.PlantedWorldPos.y;
                    ls.SwingStartNormal = ls.PlantedNormal;
                    ls.SwingStartFootFwdWorld = ls.PlantedFootFwdWorld;
                    ls.SwingTargetLocalXZ = launchTargetLocalXZ;
                    ls.SwingTargetY = launchTargetW.y;
                    ls.SwingTargetNormal = launchTargetN;
                    ls.SwingTargetFootFwdWorld = ComputeChassisFootOutwardWorld(c.RestFootOutwardInHull, fwdXZ, leftXZ, ls.SwingTargetNormal);
                    ls.SwingArcHeight = liftHeight;
                    legStates[legBase + i] = ls;
                    anyLaunched = true;
                }

                if (anyLaunched)
                {
                    uState.NextGroup = opp;
                    break;
                }
            }

            // 5. 生成每只脚当前帧的脚底世界坐标（支撑期绝对锁死 plantedWorldPos；摆动期车身局部平滑插值 + 相对地表严格单峰拱线）并解算 2-Link 解析 IK
            float alphaNormal = 1f - math.exp(-safeDt / 0.040f);
            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegCalib c = calibs[legBase + i];
                LeggedLegState ls = legStates[legBase + i];

                float3 soleWorldTarget;
                float3 footNormalTarget;
                float3 footFwdTarget;

                if (ls.Grounded != 0)
                {
                    soleWorldTarget = ls.PlantedWorldPos;
                    footNormalTarget = ls.PlantedNormal;
                    footFwdTarget = ls.PlantedFootFwdWorld;
                }
                else
                {
                    float u = math.saturate(ls.SwingProgress);
                    float su = u * u * (3f - 2f * u);
                    float2 swingLocalXZ = math.lerp(ls.SwingStartLocalXZ, ls.SwingTargetLocalXZ, su);
                    float sinArc = math.sin(math.PI * u);

                    // S76 角腿摆动平滑外绕弧：+0.12m * sin²(πu)（u=0/1 位置与速度归零，零滑步零撞脚；不被 SafeZMaxAbs 截断）
                    if (c.IsCorner != 0)
                    {
                        swingLocalXZ.y += c.SideSignZ * CornerSwingOutZ * (sinArc * sinArc);
                        float2 fromHipSw = swingLocalXZ - c.HipLocalPos.xz;
                        float rr = math.length(fromHipSw);
                        float maxSwingR = (c.UpperLen + c.LowerLen) * ReachSafeFactor;
                        if (rr > maxSwingR && rr > 1e-5f)
                        {
                            swingLocalXZ = c.HipLocalPos.xz + fromHipSw * (maxSwingR / rr);
                        }
                        else if (rr < 0.25f)
                        {
                            swingLocalXZ.y += c.SideSignZ * (0.25f - rr) * sinArc;
                        }
                    }

                    float2 xz = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, swingLocalXZ * hullScale);
                    // 相对当前足下真实地表的严格单峰抬脚拱线：h(u) = sole.y - ground(xz) === arc * sin(pi * u)，全地形零刮地、零二次弹跳
                    float groundUnderY = sampler.SampleHeight(xz);
                    float soleY = groundUnderY + ls.SwingArcHeight * sinArc;
                    soleWorldTarget = new float3(xz.x, soleY, xz.y);

                    float3 upWorld = new float3(0f, 1f, 0f);
                    float3 nMid = math.normalize(math.lerp(ls.SwingStartNormal, ls.SwingTargetNormal, su));
                    footNormalTarget = math.normalize(math.lerp(nMid, upWorld, 0.40f * sinArc));

                    float3 fwdBlend = math.lerp(ls.SwingStartFootFwdWorld, ls.SwingTargetFootFwdWorld, su);
                    float fwdBLenSq = math.lengthsq(fwdBlend);
                    footFwdTarget = fwdBLenSq > 1e-6f ? fwdBlend * math.rsqrt(fwdBLenSq) : ls.SwingTargetFootFwdWorld;
                }

                // 脚踝贴地法线一阶平滑，消除地形微凸/阶缘切向跳变引起的脚踝高频抖动
                float3 prevSmoothedN = math.lengthsq(ls.SmoothedNormal) > 1e-6f ? ls.SmoothedNormal : footNormalTarget;
                ls.SmoothedNormal = math.normalize(math.lerp(prevSmoothedN, footNormalTarget, alphaNormal));

                SolveLegAndWrite(
                    jointBase + i * JointsPerLeg,
                    hullPos, hullRot, invHullRot, hullScale, invHullScale,
                    in c, soleWorldTarget, ls.SmoothedNormal, footFwdTarget,
                    out ls.ActualSoleWorldPos, out ls.StretchRatio,
                    outJointRots);

                legStates[legBase + i] = ls;
            }

            outUnitValid[unitIndex] = 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float2 ComputeFootDirLocal(
            float2 refXZ,
            float2 fwdXZ,
            float2 leftXZ,
            float hullScale,
            float2 velXZ,
            float yawRateRad,
            in LeggedLegCalib c)
        {
            float2 homeWorldXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, c.HomeLocalPos.xz * hullScale);
            float2 rWorld = homeWorldXZ - refXZ;
            // Unity 左手系 RotateY(+yawRateRad)：v_rot = (+yawRate * r.z, -yawRate * r.x)
            float2 footVelXZ = velXZ + new float2(yawRateRad * rWorld.y, -yawRateRad * rWorld.x);
            float footSpeed = math.length(footVelXZ);
            if (footSpeed > 0.05f)
            {
                float2 footDirWorld = footVelXZ / footSpeed;
                return new float2(math.dot(footDirWorld, fwdXZ), math.dot(footDirWorld, leftXZ));
            }
            return new float2(1f, 0f);
        }

        private static void ComputeIdealTarget<TSampler>(
            ref TSampler sampler,
            float2 refXZ,
            float3 hipWorld,
            float2 fwdXZ,
            float2 leftXZ,
            float2 hipPlanarXZ,
            float hullScale,
            float invHullScale,
            float2 velXZ,
            float yawRateRad,
            float halfStride,
            in LeggedLegCalib c,
            out float3 targetWorld,
            out float3 targetNormal,
            out float2 clampedLocalXZ,
            out float2 footDirLocal)
            where TSampler : struct, ISurfaceSampler
        {
            float2 homeWorldXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, c.HomeLocalPos.xz * hullScale);
            float2 rWorld = homeWorldXZ - refXZ;

            // Unity 左手系 RotateY(+yawRateRad)：v_rot = (+yawRate * r.z, -yawRate * r.x)
            float2 footVelXZ = velXZ + new float2(yawRateRad * rWorld.y, -yawRateRad * rWorld.x);
            float footSpeed = math.length(footVelXZ);

            float2 rawTargetWorldXZ;
            if (footSpeed > 0.05f)
            {
                float2 footDirWorld = footVelXZ / footSpeed;
                float speedScale = footSpeed > 0.20f ? 1f : (footSpeed / 0.20f);
                float leadDist = halfStride * speedScale;
                rawTargetWorldXZ = homeWorldXZ + footDirWorld * leadDist;
                footDirLocal = new float2(math.dot(footDirWorld, fwdXZ), math.dot(footDirWorld, leftXZ));
            }
            else
            {
                rawTargetWorldXZ = homeWorldXZ;
                footDirLocal = new float2(1f, 0f);
            }

            // 预采样高度与法线估算精确倾斜脚踝 3D 距离，基于真实 hipWorld 投影点钳制可达圆（大倾角/大台阶绝不超伸）
            sampler.SampleSurface(rawTargetWorldXZ, out float estGroundY, out float3 estNormal);
            float2 rawLocalXZ = WorldXZToHullPlanar(rawTargetWorldXZ, refXZ, fwdXZ, leftXZ) * invHullScale;
            clampedLocalXZ = ClampLocalFootTargetXZ(
                in c, rawLocalXZ, refXZ, fwdXZ, leftXZ, hullScale, invHullScale, hipWorld, hipPlanarXZ, estGroundY, estNormal);

            float2 finalWorldXZ;
            float finalGroundY;
            float3 finalNormal;
            if (clampedLocalXZ.x == rawLocalXZ.x && clampedLocalXZ.y == rawLocalXZ.y)
            {
                finalWorldXZ = rawTargetWorldXZ;
                finalGroundY = estGroundY;
                finalNormal = estNormal;
            }
            else
            {
                finalWorldXZ = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, clampedLocalXZ * hullScale);
                sampler.SampleSurface(finalWorldXZ, out finalGroundY, out finalNormal);
            }
            targetNormal = ClampNormalTilt(finalNormal);
            targetWorld = new float3(finalWorldXZ.x, finalGroundY, finalWorldXZ.y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float2 ClampLocalFootTargetXZ(
            in LeggedLegCalib c,
            float2 localXZ,
            float2 refXZ,
            float2 fwdXZ,
            float2 leftXZ,
            float hullScale,
            float invHullScale,
            float3 hipWorld,
            float2 hipPlanarXZ,
            float groundY,
            float3 groundNormal)
        {
            // 1. 纵向安全钳制：确保前/中/后腿永远保留充足邻脚 OBB 与 3D 腿杆安全隙，绝不剪刀穿模
            float tx = math.clamp(localXZ.x, c.HomeLocalPos.x - MaxLocalExcursionX, c.HomeLocalPos.x + MaxLocalExcursionX);

            // 2. 横向通道隔离：角腿与中腿分道而行，且远离机身外装甲
            float tz;
            if (c.SideSignZ > 0f)
            {
                tz = math.clamp(localXZ.y, c.SafeZMinAbs, c.SafeZMaxAbs);
            }
            else
            {
                tz = math.clamp(localXZ.y, -c.SafeZMaxAbs, -c.SafeZMinAbs);
            }

            // 3. 精确 3D 球面可达圆钳制：陡坡/阶缘（normal.y < 0.94）按倾斜后的真实脚踝 3D 欧氏距离收紧至 91.5%，
            //    消除 BigSteps 38° 阶缘上脚踝沿法线外偏 9 cm 导致的落地过伸拉扯；平地保持精确 93.8% 零变化。
            float lTot = c.UpperLen + c.LowerLen;
            float3 safeNormal = ClampNormalTilt(groundNormal);
            if (safeNormal.y < 0.94f)
            {
                float max3DStep = lTot * StepSlopeReachSafeFactor;
                float2 wxz = HullPlanarToWorldXZ(refXZ, fwdXZ, leftXZ, new float2(tx, tz) * hullScale);
                float3 ankleW = new float3(wxz.x, groundY, wxz.y) + safeNormal * (c.SoleOffsetY * hullScale);
                float3 d3InHull = (ankleW - hipWorld) * invHullScale;
                if (math.length(d3InHull) > max3DStep)
                {
                    float clampedDyStep = math.min(math.abs(d3InHull.y), max3DStep * 0.94f);
                    float maxHorizRStep = math.sqrt(math.max(0.01f, max3DStep * max3DStep - clampedDyStep * clampedDyStep));
                    float2 anklePl = WorldXZToHullPlanar(ankleW.xz, refXZ, fwdXZ, leftXZ) * invHullScale;
                    float2 fromHipStep = anklePl - hipPlanarXZ;
                    float rStep = math.length(fromHipStep);
                    if (rStep > maxHorizRStep && rStep > 1e-5f)
                    {
                        float2 shrink = fromHipStep * (1f - maxHorizRStep / rStep);
                        tx -= shrink.x;
                        tz -= shrink.y;
                    }
                }
                return new float2(tx, tz);
            }

            float dyAnkleInHull = ((groundY + c.SoleOffsetY * hullScale) - hipWorld.y) * invHullScale;
            float max3D = lTot * ReachSafeFactor;
            float clampedDy = math.min(math.abs(dyAnkleInHull), max3D * 0.90f);
            float maxHorizR = math.sqrt(math.max(0.02f, max3D * max3D - clampedDy * clampedDy));

            float2 fromHip = new float2(tx - hipPlanarXZ.x, tz - hipPlanarXZ.y);
            float r = math.length(fromHip);
            if (r > maxHorizR && r > 1e-5f)
            {
                fromHip *= maxHorizR / r;
                tx = hipPlanarXZ.x + fromHip.x;
                tz = hipPlanarXZ.y + fromHip.y;
            }

            return new float2(tx, tz);
        }

        /// <summary>
        /// 精确 2-Link 平面解析 IK（防反折、防奇异点 NaN、脚掌贴合地形法线并保持世界锁朝向）。
        /// </summary>
        private static void SolveLegAndWrite(
            int jointWriteBase,
            float3 hullPos,
            quaternion hullRot,
            quaternion invHullRot,
            float hullScale,
            float invHullScale,
            in LeggedLegCalib c,
            float3 soleWorldPos,
            float3 footNormalWorld,
            float3 footFwdWorld,
            out float3 actualSoleWorldPos,
            out float stretchRatio,
            NativeArray<quaternion> outJointRots)
        {
            float3 safeNormal = ClampNormalTilt(footNormalWorld);
            float3 ankleWorldTarget = soleWorldPos + safeNormal * (c.SoleOffsetY * hullScale);
            float3 ankleInHull = math.mul(invHullRot, ankleWorldTarget - hullPos) * invHullScale;

            float3 d = ankleInHull - c.HipLocalPos;
            float horizSq = d.x * d.x + d.z * d.z;
            float r = math.sqrt(horizSq);
            float psi;
            float2 radialXZ;
            if (r > 1e-4f)
            {
                // Unity LH RotateY(psi) 将 +X 映至 (cos psi, 0, -sin psi) => psi = atan2(-d.z, d.x)
                psi = math.atan2(-d.z, d.x);
                radialXZ = new float2(d.x / r, d.z / r);
            }
            else
            {
                float2 fallbackXZ = c.HomeLocalPos.xz - c.HipLocalPos.xz;
                float fl = math.length(fallbackXZ);
                radialXZ = fl > 1e-4f ? fallbackXZ / fl : new float2(0f, c.SideSignZ);
                psi = math.atan2(-radialXZ.y, radialXZ.x);
                r = 1e-4f;
            }

            float l1 = c.UpperLen;
            float l2 = c.LowerLen;
            float lTot = math.max(l1 + l2, 1e-4f);
            float dist = math.sqrt(r * r + d.y * d.y);
            stretchRatio = dist / lTot;

            float dMin = math.max(math.abs(l1 - l2) + 0.02f, 0.12f);
            float dSoft = lTot * SoftIkStretchStart;
            float dMax = lTot * MaxIkStretchFactor;
            float dEff;
            if (dist < dMin)
            {
                dEff = dMin;
            }
            else if (dist > dSoft)
            {
                // C1 双曲软上限：常规行走 dist <= 0.985*lTot 完全恒等（零漂移），极端地形柔和吸收膝盖伸直奇异点
                float excess = dist - dSoft;
                float span = math.max(dMax - dSoft, 1e-4f);
                dEff = dSoft + span * (excess / (excess + span));
            }
            else
            {
                dEff = dist;
            }
            float scale = dist > 1e-5f ? (dEff / dist) : 1f;
            float rEff = r * scale;
            float yEff = d.y * scale;

            // 余弦定理求髋关节仰角与外拱膝盖（knee 始终在 hip->ankle 连线上方，与 Rest 态一致绝不反折）
            float gamma = math.atan2(yEff, rEff);
            float cosBeta = math.clamp((l1 * l1 + dEff * dEff - l2 * l2) / math.max(2f * l1 * dEff, 1e-5f), -1f, 1f);
            float beta = math.acos(cosBeta);
            float phi1 = gamma + beta;

            math.sincos(phi1, out float sinPhi1, out float cosPhi1);
            float kx = l1 * cosPhi1;
            float ky = l1 * sinPhi1;
            float phi2 = math.atan2(yEff - ky, rEff - kx);

            float thetaHip = WrapAnglePi(phi1 - c.AlphaUpper);
            float thetaKnee = WrapAnglePi(phi2 - c.AlphaLower - thetaHip);

            quaternion yawQ = quaternion.RotateY(psi);
            quaternion hipLocalRot = math.normalize(math.mul(yawQ, quaternion.RotateZ(thetaHip)));
            quaternion kneeLocalRot = math.normalize(quaternion.RotateZ(thetaKnee));

            // 脚踝旋转：脚掌 +Y 对齐地表法线 safeNormal，脚掌 +X 保持锁定的水平朝向（限相对腿平面 ±42° 防拧麻花）
            float3 legPlaneOutWorld = math.mul(hullRot, math.mul(yawQ, new float3(1f, 0f, 0f)));
            float3 legOutProj = ProjectOntoPlane(legPlaneOutWorld, safeNormal, new float3(1f, 0f, 0f));
            float3 desiredFootFwdProj = ProjectOntoPlane(footFwdWorld, safeNormal, legOutProj);
            float3 clampedFootX = ClampDirectionAroundAxis(legOutProj, desiredFootFwdProj, safeNormal, MaxAnkleYawTwistRad);

            // Unity LH 正交基：X × Y = Z
            float3 footY = safeNormal;
            float3 footZ = math.normalize(math.cross(clampedFootX, footY));
            float3 footX = math.cross(footY, footZ);
            quaternion desiredAnkleWorldRot = math.normalize(new quaternion(new float3x3(footX, footY, footZ)));

            quaternion kneeWorldRot = math.mul(hullRot, math.mul(hipLocalRot, kneeLocalRot));
            quaternion ankleLocalRot = math.normalize(math.mul(math.inverse(kneeWorldRot), desiredAnkleWorldRot));

            outJointRots[jointWriteBase] = hipLocalRot;
            outJointRots[jointWriteBase + 1] = kneeLocalRot;
            outJointRots[jointWriteBase + 2] = ankleLocalRot;

            // 正向运动学回算实际落脚世界坐标（与写入 Transform 后的真实脚底位置精确一致）
            math.sincos(phi2, out float sinPhi2, out float cosPhi2);
            float ax2d = kx + l2 * cosPhi2;
            float ay2d = ky + l2 * sinPhi2;
            float3 ankleSolvedInHull = new float3(
                c.HipLocalPos.x + radialXZ.x * ax2d,
                c.HipLocalPos.y + ay2d,
                c.HipLocalPos.z + radialXZ.y * ax2d);
            float3 ankleSolvedWorld = hullPos + math.mul(hullRot, ankleSolvedInHull * hullScale);
            actualSoleWorldPos = ankleSolvedWorld - footY * (c.SoleOffsetY * hullScale);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float2 HullPlanarToWorldXZ(float2 hullPosXZ, float2 fwdXZ, float2 leftXZ, float2 localXZ)
        {
            return hullPosXZ + fwdXZ * localXZ.x + leftXZ * localXZ.y;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float2 WorldXZToHullPlanar(float2 worldXZ, float2 hullPosXZ, float2 fwdXZ, float2 leftXZ)
        {
            float2 d = worldXZ - hullPosXZ;
            return new float2(math.dot(d, fwdXZ), math.dot(d, leftXZ));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 ComputeChassisFootOutwardWorld(float3 restOutInHull, float2 fwdXZ, float2 leftXZ, float3 groundNormal)
        {
            float2 worldXZ = fwdXZ * restOutInHull.x + leftXZ * restOutInHull.z;
            float3 worldDir = new float3(worldXZ.x, 0f, worldXZ.y);
            float3 fallback = new float3(fwdXZ.x, 0f, fwdXZ.y);
            return ProjectOntoPlane(worldDir, groundNormal, fallback);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 ClampNormalTilt(float3 n)
        {
            float lenSq = math.lengthsq(n);
            if (!math.isfinite(lenSq) || lenSq < 1e-6f)
            {
                return new float3(0f, 1f, 0f);
            }
            n *= math.rsqrt(lenSq);
            if (n.y < 0f)
            {
                n = -n;
            }
            if (n.y >= MaxAnkleTiltCos)
            {
                return n;
            }
            float horizLen = math.length(n.xz);
            if (horizLen < 1e-5f)
            {
                return new float3(0f, 1f, 0f);
            }
            float sinMax = math.sqrt(1f - MaxAnkleTiltCos * MaxAnkleTiltCos);
            float2 h = n.xz * (sinMax / horizLen);
            return new float3(h.x, MaxAnkleTiltCos, h.y);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 ProjectOntoPlane(float3 v, float3 normal, float3 fallback)
        {
            float3 proj = v - math.dot(v, normal) * normal;
            float lenSq = math.lengthsq(proj);
            if (lenSq > 1e-6f)
            {
                return proj * math.rsqrt(lenSq);
            }
            float3 fb = fallback - math.dot(fallback, normal) * normal;
            float fbLenSq = math.lengthsq(fb);
            if (fbLenSq > 1e-6f)
            {
                return fb * math.rsqrt(fbLenSq);
            }
            float3 any = math.abs(normal.x) < 0.9f ? new float3(1f, 0f, 0f) : new float3(0f, 0f, 1f);
            return math.normalize(any - math.dot(any, normal) * normal);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float3 ClampDirectionAroundAxis(float3 refDir, float3 curDir, float3 axis, float maxAngleRad)
        {
            float cosA = math.clamp(math.dot(refDir, curDir), -1f, 1f);
            float angle = math.acos(cosA);
            if (angle <= maxAngleRad)
            {
                return curDir;
            }
            float3 cross = math.cross(refDir, curDir);
            float sign = math.dot(cross, axis) >= 0f ? 1f : -1f;
            quaternion q = quaternion.AxisAngle(axis, sign * maxAngleRad);
            return math.normalize(math.mul(q, refDir));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float WrapAnglePi(float rad)
        {
            return rad - 2f * math.PI * math.floor((rad + math.PI) / (2f * math.PI));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFloat(int i, float v, ref float a0, ref float a1, ref float a2, ref float a3, ref float a4, ref float a5)
        {
            switch (i)
            {
                case 0: a0 = v; break;
                case 1: a1 = v; break;
                case 2: a2 = v; break;
                case 3: a3 = v; break;
                case 4: a4 = v; break;
                default: a5 = v; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float GetFloat(int i, float a0, float a1, float a2, float a3, float a4, float a5)
        {
            switch (i)
            {
                case 0: return a0;
                case 1: return a1;
                case 2: return a2;
                case 3: return a3;
                case 4: return a4;
                default: return a5;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SetFloat2(int i, float2 v, ref float2 a0, ref float2 a1, ref float2 a2, ref float2 a3, ref float2 a4, ref float2 a5)
        {
            switch (i)
            {
                case 0: a0 = v; break;
                case 1: a1 = v; break;
                case 2: a2 = v; break;
                case 3: a3 = v; break;
                case 4: a4 = v; break;
                default: a5 = v; break;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float2 GetFloat2(int i, float2 a0, float2 a1, float2 a2, float2 a3, float2 a4, float2 a5)
        {
            switch (i)
            {
                case 0: return a0;
                case 1: return a1;
                case 2: return a2;
                case 3: return a3;
                case 4: return a4;
                default: return a5;
            }
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct LeggedIkReadHullJob : IJobParallelForTransform
    {
        [WriteOnly] public NativeArray<LeggedHullPoseSample> HullPoses;

        public void Execute(int index, TransformAccess t)
        {
            if (!t.isValid)
            {
                HullPoses[index] = default;
                return;
            }

            float4x4 l2w = t.localToWorldMatrix;
            float scale = math.length(l2w.c0.xyz);
            Quaternion r = t.rotation;
            Vector3 lp = t.localPosition;
            HullPoses[index] = new LeggedHullPoseSample
            {
                Position = l2w.c3.xyz,
                LocalPosition = new float3(lp.x, lp.y, lp.z),
                Rotation = new quaternion(r.x, r.y, r.z, r.w),
                UniformScale = scale > 1e-4f ? scale : 1f,
                Valid = 1,
            };
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct LeggedIkSolveJob : IJobFor
    {
        [ReadOnly] public NativeArray<LeggedHullPoseSample> HullPoses;
        [ReadOnly] public NativeArray<LeggedUnitConfig> UnitConfigs;
        [ReadOnly] public NativeArray<LeggedUnitInput> UnitInputs;
        [ReadOnly] public NativeArray<LeggedLegCalib> LegCalibs;
        public NativeArray<LeggedUnitState> UnitStates;
        [NativeDisableParallelForRestriction] public NativeArray<LeggedLegState> LegStates;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<quaternion> JointRots;
        [WriteOnly] public NativeArray<float3> HullLocalPos;
        [WriteOnly] public NativeArray<byte> UnitValid;
        public MicroReliefSurfaceSampler Sampler;
        public float Dt;

        public void Execute(int u)
        {
            LeggedUnitState uState = UnitStates[u];
            LeggedIkSolverCore.StepUnit(
                u,
                Dt,
                ref Sampler,
                HullPoses[u],
                UnitConfigs[u],
                UnitInputs[u],
                ref uState,
                LegCalibs,
                LegStates,
                JointRots,
                HullLocalPos,
                UnitValid);
            UnitStates[u] = uState;
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct LeggedIkWriteHullCrouchJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<LeggedUnitConfig> UnitConfigs;
        [ReadOnly] public NativeArray<float3> HullLocalPos;
        [ReadOnly] public NativeArray<byte> UnitValid;

        public void Execute(int index, TransformAccess t)
        {
            if (!t.isValid || UnitValid[index] == 0 || UnitConfigs[index].CanCrouchHull == 0)
            {
                return;
            }

            float3 p = HullLocalPos[index];
            t.localPosition = new Vector3(p.x, p.y, p.z);
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct LeggedIkWriteJointsJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<quaternion> JointRots;
        [ReadOnly] public NativeArray<byte> UnitValid;

        public void Execute(int index, TransformAccess t)
        {
            if (!t.isValid)
            {
                return;
            }

            int unitIndex = index / LeggedIkSolverCore.JointsPerUnit;
            if (UnitValid[unitIndex] == 0)
            {
                return;
            }

            t.localRotation = JointRots[index];
        }
    }

    /// <summary>
    /// 实战六足世界空间锁脚三角步态与 2-Link 解析 IK 注册表与调度系统（AOT + Burst，稳态 0 B GC）。
    /// 支持战斗主场景（<c>LocomotionDriverModule</c>）与实验沙盒（<c>VehicleDynamicsLabRig</c>）统一调用；
    /// 只原地写入 18 个腿关节（<c>j_leg_*_{hip,knee,ankle}</c>）的 <c>localRotation</c>，绝不克隆材质，绝不修改玩法根 Transform。
    /// </summary>
    public static class LeggedIkGaitSystem
    {
        public const int LegCount = LeggedIkSolverCore.LegCount;
        public const int JointsPerUnit = LeggedIkSolverCore.JointsPerUnit;

        // 规范 6 腿索引（0..2 = 三角步态 A 组，3..5 = 三角步态 B 组）
        public const int LegFL = 0;
        public const int LegMR = 1;
        public const int LegRL = 2;
        public const int LegFR = 3;
        public const int LegML = 4;
        public const int LegRR = 5;

        private static readonly string[] LegSuffixes = { "fl", "mr", "rl", "fr", "ml", "rr" };
        private static readonly byte[] LegGroups = { 0, 0, 0, 1, 1, 1 };

        private struct ManagedEntry
        {
            public int Key;
            public object Owner;
            public Transform RootNode;
            public Transform BodyNode;
            public Transform HipParent;
            public Vector3 RestHullLocalPos;
            public byte CanCrouchHull;
            public Transform[] Joints; // 18: per leg [hip, knee, ankle]
            public Transform[] Feet;   // 6: optional p_leg_foot_*
            public Quaternion[] RestJointLocalRots; // 18
        }

        private static ManagedEntry[] s_entries = new ManagedEntry[16];
        private static LeggedUnitConfig[] s_unitConfigs = new LeggedUnitConfig[16];
        private static LeggedUnitInput[] s_unitInputs = new LeggedUnitInput[16];
        private static LeggedUnitState[] s_unitStates = new LeggedUnitState[16];
        private static LeggedLegCalib[] s_legCalibs = new LeggedLegCalib[16 * LegCount];
        private static LeggedLegState[] s_legStates = new LeggedLegState[16 * LegCount];
        private static readonly Dictionary<int, int> s_indexOfKey = new Dictionary<int, int>(64);

        // 仅在 Register 扫描阶段复用的临时缓冲（StepAll 期间永不触碰）
        private static readonly List<Transform> s_scanStack = new List<Transform>(64);

        // 持久 Native 缓冲与 TransformAccessArray（稳态 StepAll 零分配；退出/重载域自动释放防泄漏）
        private static TransformAccessArray s_hullAccess;
        private static TransformAccessArray s_jointAccess;
        private static NativeArray<LeggedHullPoseSample> s_nativeHullPoses;
        private static NativeArray<LeggedUnitConfig> s_nativeUnitConfigs;
        private static NativeArray<LeggedUnitInput> s_nativeUnitInputs;
        private static NativeArray<LeggedUnitState> s_nativeUnitStates;
        private static NativeArray<LeggedLegCalib> s_nativeLegCalibs;
        private static NativeArray<LeggedLegState> s_nativeLegStates;
        private static NativeArray<quaternion> s_nativeJointRots;
        private static NativeArray<float3> s_nativeHullLocalPos;
        private static NativeArray<byte> s_nativeUnitValid;
        private static Transform[] s_hullTransformCache = Array.Empty<Transform>();
        private static Transform[] s_jointTransformCache = Array.Empty<Transform>();
        private static int s_syncedVersion = -1;
        private static int s_uninitCount;
        private static bool s_nativeStateLive;
        private static bool s_nativeStateDirty = true;
        private static bool s_inputsDirty = true;
        private static bool s_exitHooked;

        // 地形采样配置
        private static bool s_hasExplicitSampler;
        private static MicroReliefSurfaceSampler s_explicitSampler = MicroReliefSurfaceSampler.Flat;
        private static Func<float, float, float> s_customHeightQuery;
        private static LeggedSurfaceQuery s_customSurfaceQuery;

        /// <summary>当前已登记的六足单位数量。</summary>
        public static int Count { get; private set; }

        /// <summary>登记 / 注销 / 重绑键时递增。</summary>
        public static int Version { get; private set; }

        /// <summary>返回腿索引对应的规范短名（fl/mr/rl/fr/ml/rr）。</summary>
        public static string GetLegName(int legIndex) =>
            (legIndex >= 0 && legIndex < LegCount) ? LegSuffixes[legIndex] : string.Empty;

        /// <summary>O(1) 零 GC 判断某键是否已登记。</summary>
        public static bool ContainsKey(int key) => s_indexOfKey.ContainsKey(key);

        /// <summary>
        /// 显式指定 Burst 高速地表采样器（例如单元测试或独立沙盒调用 <c>MicroReliefSurfaceSampler.CreateCompositeLab()</c>）。
        /// 未显式指定时自动读取 <see cref="VehicleGroundModule.Owner"/> 的 <c>ActiveSampler</c>（无模块时回退平地）。
        /// </summary>
        public static void SetSurfaceSampler(in MicroReliefSurfaceSampler sampler)
        {
            s_explicitSampler = sampler;
            s_hasExplicitSampler = true;
        }

        /// <summary>清除显式地表采样器覆盖，恢复自动跟随 <see cref="VehicleGroundModule.Owner"/>。</summary>
        public static void ClearSurfaceSamplerOverride()
        {
            s_hasExplicitSampler = false;
            s_explicitSampler = MicroReliefSurfaceSampler.Flat;
        }

        /// <summary>
        /// 设置可选自定义地形高度回调（<c>(worldX, worldZ) =&gt; groundY</c>）；传 <c>null</c> 恢复 Burst 高速通道。
        /// 回调期间仍保持稳态 0 B GC（通过有限差分自动计算地表法线）。
        /// </summary>
        public static void SetCustomTerrainHeightProvider(Func<float, float, float> heightQuery)
        {
            s_customHeightQuery = heightQuery;
            if (heightQuery != null)
            {
                s_customSurfaceQuery = null;
            }
        }

        /// <summary>设置可选自定义地形高度与法线联合回调；传 <c>null</c> 恢复 Burst 高速通道。</summary>
        public static void SetCustomSurfaceProvider(LeggedSurfaceQuery surfaceQuery)
        {
            s_customSurfaceQuery = surfaceQuery;
            if (surfaceQuery != null)
            {
                s_customHeightQuery = null;
            }
        }

        /// <summary>
        /// 快速检测某层级是否包含完整的 6 腿 × 3 关节（hip/knee/ankle）骨骼节点（只读，不修改任何节点或材质）。
        /// </summary>
        public static bool HasValidHexapodRig(Transform searchRoot)
        {
            if (searchRoot == null)
            {
                return false;
            }
            return TryScanLegHierarchy(searchRoot, null, null, out _);
        }

        /// <summary>
        /// 登记一台实战六足并自动标定全部 6 条腿的节长、Rest 角度、脚底高度 <c>soleOffsetY</c> 与优化落脚中心 <c>homeLocalPos</c>。
        /// 保留原生共享材质（零克隆）。若节点层级不具备完整 6 腿 18 关节则返回 <c>false</c> 且不做任何修改。
        /// </summary>
        public static bool Register(int key, Transform rootNode, Transform bodyNode = null, object owner = null)
        {
            Transform searchRoot = bodyNode != null ? bodyNode : rootNode;
            if (searchRoot == null)
            {
                return false;
            }

            var joints = new Transform[JointsPerUnit];
            var feet = new Transform[LegCount];
            if (!TryScanLegHierarchy(searchRoot, joints, feet, out Transform hipParent))
            {
                if (bodyNode != null && rootNode != null && !ReferenceEquals(bodyNode, rootNode))
                {
                    if (!TryScanLegHierarchy(rootNode, joints, feet, out hipParent))
                    {
                        return false;
                    }
                }
                else
                {
                    return false;
                }
            }

            if (s_indexOfKey.TryGetValue(key, out int oldIdx))
            {
                RemoveAt(oldIdx);
            }

            FlushNativeStatesToManaged();
            EnsureExitHooked();
            EnsureManagedCapacity(Count + 1);

            int idx = Count++;
            var restRots = new Quaternion[JointsPerUnit];
            int legBase = idx * LegCount;

            for (int i = 0; i < LegCount; i++)
            {
                int jb = i * LeggedIkSolverCore.JointsPerLeg;
                Transform hip = joints[jb];
                Transform knee = joints[jb + 1];
                Transform ankle = joints[jb + 2];
                Transform foot = feet[i];

                restRots[jb] = hip.localRotation;
                restRots[jb + 1] = knee.localRotation;
                restRots[jb + 2] = ankle.localRotation;

                s_legCalibs[legBase + i] = CalibrateLeg(i, hipParent, hip, knee, ankle, foot);
                s_legStates[legBase + i] = default;
            }

            Vector3 restHullLocalPos = hipParent.localPosition;
            Transform effectiveRoot = rootNode != null ? rootNode : hipParent;
            byte canCrouchHull = (!ReferenceEquals(hipParent, effectiveRoot) && hipParent.parent != null)
                ? (byte)1
                : (byte)0;
            float restHullHeightY = math.clamp(restHullLocalPos.y, 0.20f, 0.80f);

            s_entries[idx] = new ManagedEntry
            {
                Key = key,
                Owner = owner,
                RootNode = effectiveRoot,
                BodyNode = bodyNode != null ? bodyNode : hipParent,
                HipParent = hipParent,
                RestHullLocalPos = restHullLocalPos,
                CanCrouchHull = canCrouchHull,
                Joints = joints,
                Feet = feet,
                RestJointLocalRots = restRots,
            };
            s_unitConfigs[idx] = new LeggedUnitConfig
            {
                RestHullLocalPos = new float3(restHullLocalPos.x, restHullLocalPos.y, restHullLocalPos.z),
                RestHullHeightY = restHullHeightY,
                CanCrouchHull = canCrouchHull,
            };
            s_unitInputs[idx] = default;
            s_unitStates[idx] = default;
            s_indexOfKey[key] = idx;
            s_uninitCount++;
            s_nativeStateDirty = true;
            s_inputsDirty = true;
            Version++;
            return true;
        }

        /// <summary>
        /// O(1) 零 GC 重绑登记键（用于先以 InstanceID 登记、后切换为真实 LogicId 的场景）。
        /// </summary>
        public static bool RebindKey(int oldKey, int newKey)
        {
            if (oldKey == newKey || !s_indexOfKey.TryGetValue(oldKey, out int idx))
            {
                return false;
            }

            if (s_indexOfKey.TryGetValue(newKey, out int existingIdx))
            {
                RemoveAt(existingIdx);
                if (!s_indexOfKey.TryGetValue(oldKey, out idx))
                {
                    return false;
                }
            }

            s_indexOfKey.Remove(oldKey);
            s_entries[idx].Key = newKey;
            s_indexOfKey[newKey] = idx;
            return true;
        }

        /// <summary>注销一台六足并将 18 个关节复位为登记时的 Rest 局部旋转。</summary>
        public static bool Unregister(int key, object owner = null)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            if (owner != null && s_entries[idx].Owner != null && !ReferenceEquals(s_entries[idx].Owner, owner))
            {
                return false;
            }

            RemoveAt(idx);
            return true;
        }

        /// <summary>
        /// 显式喂入单台六足的运动学输入（世界线速度与偏航角速度，弧度/秒，俯视顺时针 = +Y 为正）。
        /// 默认不改写 <c>rootNode</c> 位置旋转（尊重玩法根与 VehicleGroundModule 驱动结果）；
        /// 若在纯独立测试中需要同步驱动根节点，可将 <paramref name="applyPoseToRoot"/> 设为 <c>true</c>。
        /// </summary>
        public static void SetKinematicInput(
            int key,
            float3 worldPos,
            quaternion worldRot,
            float3 worldVelocity,
            float yawRateRadPerSec,
            bool applyPoseToRoot = false)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx))
            {
                return;
            }

            if (applyPoseToRoot && s_entries[idx].RootNode != null)
            {
                s_entries[idx].RootNode.SetPositionAndRotation(worldPos, worldRot);
            }

            ref LeggedUnitInput cur = ref s_unitInputs[idx];
            if (cur.InputMode == LeggedKinematicInputMode.WorldVelocity
                && cur.WorldVelocity.x == worldVelocity.x
                && cur.WorldVelocity.y == worldVelocity.y
                && cur.WorldVelocity.z == worldVelocity.z
                && cur.YawRateRad == yawRateRadPerSec)
            {
                return;
            }

            cur = new LeggedUnitInput
            {
                WorldVelocity = worldVelocity,
                ForwardSpeed = 0f,
                YawRateRad = yawRateRadPerSec,
                InputMode = LeggedKinematicInputMode.WorldVelocity,
            };
            s_inputsDirty = true;
        }

        /// <summary>
        /// 直接喂入 <see cref="VehicleRigSignals"/> 语义的纵向速度（米/秒，倒车为负）与偏航角速度（度/秒，俯视顺时针为正）。
        /// </summary>
        public static void SetBodySignals(int key, float forwardSpeedMetersPerSec, float yawRateDegPerSec)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx))
            {
                return;
            }

            float yawRad = math.radians(yawRateDegPerSec);
            ref LeggedUnitInput cur = ref s_unitInputs[idx];
            if (cur.InputMode == LeggedKinematicInputMode.BodySignals
                && cur.ForwardSpeed == forwardSpeedMetersPerSec
                && cur.YawRateRad == yawRad)
            {
                return;
            }

            cur = new LeggedUnitInput
            {
                WorldVelocity = float3.zero,
                ForwardSpeed = forwardSpeedMetersPerSec,
                YawRateRad = yawRad,
                InputMode = LeggedKinematicInputMode.BodySignals,
            };
            s_inputsDirty = true;
        }

        /// <summary>清除显式运动学输入覆盖，切回基于 Transform 的零 GC 自动速度/转向差分。</summary>
        public static void ClearKinematicInput(int key)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx))
            {
                return;
            }

            ref LeggedUnitInput cur = ref s_unitInputs[idx];
            if (cur.InputMode == LeggedKinematicInputMode.AutoFromTransform)
            {
                return;
            }
            cur = default;
            s_inputsDirty = true;
        }

        /// <summary>
        /// 步进全部已登记六足的锁脚步态与 2-Link 解析 IK（稳态 0 B GC）。
        /// <paramref name="dt"/> &lt;= 0 时：已初始化单位完全冻结（帧间跳变 = 0），尚未初始化单位在当前地形完成首帧着地贴合。
        /// </summary>
        public static void StepAll(float dt)
        {
            int count = Count;
            if (count == 0)
            {
                return;
            }

            if (dt <= 0f && s_uninitCount <= 0)
            {
                return;
            }

            if (s_syncedVersion != Version)
            {
                FlushNativeStatesToManaged();
                PurgeInvalid();
                count = Count;
                if (count == 0)
                {
                    return;
                }
                SyncNativeBuffers(count);
            }

            float safeDt = math.max(0f, dt);

            if (s_inputsDirty)
            {
                NativeArray<LeggedUnitInput>.Copy(s_unitInputs, 0, s_nativeUnitInputs, 0, count);
                s_inputsDirty = false;
            }
            if (s_nativeStateDirty)
            {
                NativeArray<LeggedUnitState>.Copy(s_unitStates, 0, s_nativeUnitStates, 0, count);
                NativeArray<LeggedLegState>.Copy(s_legStates, 0, s_nativeLegStates, 0, count * LegCount);
                s_nativeStateDirty = false;
            }

            // 若外部设置了托管地形委托则走主线程同源数学通道（仍 0 B GC）；否则走全 Burst + Parallel Transform 通道
            if (s_customSurfaceQuery != null || s_customHeightQuery != null)
            {
                StepAllWithCustomDelegate(count, safeDt);
                s_nativeStateLive = true;
                s_uninitCount = 0;
                return;
            }

            MicroReliefSurfaceSampler sampler;
            if (s_hasExplicitSampler)
            {
                sampler = s_explicitSampler;
            }
            else
            {
                VehicleGroundModule ground = VehicleGroundModule.Owner;
                sampler = ground != null ? ground.ActiveSampler : MicroReliefSurfaceSampler.Flat;
            }

            JobHandle h = new LeggedIkReadHullJob
            {
                HullPoses = s_nativeHullPoses,
            }.Schedule(s_hullAccess);

            var solveJob = new LeggedIkSolveJob
            {
                HullPoses = s_nativeHullPoses,
                UnitConfigs = s_nativeUnitConfigs,
                UnitInputs = s_nativeUnitInputs,
                LegCalibs = s_nativeLegCalibs,
                UnitStates = s_nativeUnitStates,
                LegStates = s_nativeLegStates,
                JointRots = s_nativeJointRots,
                HullLocalPos = s_nativeHullLocalPos,
                UnitValid = s_nativeUnitValid,
                Sampler = sampler,
                Dt = safeDt,
            };
            h = count >= 16
                ? solveJob.ScheduleParallel(count, 4, h)
                : solveJob.Schedule(count, h);

            h = new LeggedIkWriteHullCrouchJob
            {
                UnitConfigs = s_nativeUnitConfigs,
                HullLocalPos = s_nativeHullLocalPos,
                UnitValid = s_nativeUnitValid,
            }.Schedule(s_hullAccess, h);

            h = new LeggedIkWriteJointsJob
            {
                JointRots = s_nativeJointRots,
                UnitValid = s_nativeUnitValid,
            }.Schedule(s_jointAccess, h);

            h.Complete();
            s_nativeStateLive = true;
            s_uninitCount = 0;
        }

        /// <summary>
        /// 只读探针接口：读取指定六足 6 只脚掌的真实世界坐标（按 <c>fl, mr, rl, fr, ml, rr</c> 序）与着地标志（1=支撑，0=摆动）。
        /// 优先从实际写入后的 <c>ankle</c> Transform 变换回算脚底世界坐标，零 GC，供定量滑步探针直接核验。
        /// </summary>
        public static bool TryGetFootWorldPositions(int key, Span<float3> outSoles, Span<byte> outGrounded)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx)
                || outSoles.Length < LegCount
                || outGrounded.Length < LegCount)
            {
                return false;
            }

            ref ManagedEntry e = ref s_entries[idx];
            int legBase = idx * LegCount;
            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegState ls = GetCurrentLegState(legBase + i);
                LeggedLegCalib lc = s_legCalibs[legBase + i];
                outGrounded[i] = ls.Grounded;

                Transform ankle = e.Joints[i * LeggedIkSolverCore.JointsPerLeg + 2];
                if (ankle != null)
                {
                    Vector3 soleW = ankle.TransformPoint(new Vector3(0f, -lc.SoleOffsetY, 0f));
                    outSoles[i] = new float3(soleW.x, soleW.y, soleW.z);
                }
                else
                {
                    outSoles[i] = ls.ActualSoleWorldPos;
                }
            }

            return true;
        }

        /// <summary>只读探针接口：读取指定六足 6 条腿的完整步态与伸展状态快照（零 GC）。</summary>
        public static bool TryGetFootStates(int key, Span<LeggedIkFootState> outStates)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx) || outStates.Length < LegCount)
            {
                return false;
            }

            ref ManagedEntry e = ref s_entries[idx];
            int legBase = idx * LegCount;
            for (int i = 0; i < LegCount; i++)
            {
                LeggedLegState ls = GetCurrentLegState(legBase + i);
                LeggedLegCalib lc = s_legCalibs[legBase + i];
                float3 soleW = ls.ActualSoleWorldPos;
                Transform ankle = e.Joints[i * LeggedIkSolverCore.JointsPerLeg + 2];
                if (ankle != null)
                {
                    Vector3 p = ankle.TransformPoint(new Vector3(0f, -lc.SoleOffsetY, 0f));
                    soleW = new float3(p.x, p.y, p.z);
                }

                outStates[i] = new LeggedIkFootState
                {
                    SoleWorldPos = soleW,
                    PlantedWorldPos = ls.PlantedWorldPos,
                    GroundNormal = ls.PlantedNormal,
                    SwingProgress = ls.Grounded != 0 ? 0f : ls.SwingProgress,
                    StretchRatio = ls.StretchRatio,
                    Grounded = ls.Grounded,
                    Group = lc.Group,
                };
            }

            return true;
        }

        /// <summary>只读探针接口：获取指定六足 6 个脚踝与脚掌节点引用（可用于独立验证材质共享与 Transform 位置）。</summary>
        public static bool TryGetFootTransforms(int key, Span<Transform> outAnkles, Span<Transform> outFeet)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            ref ManagedEntry e = ref s_entries[idx];
            if (outAnkles.Length >= LegCount)
            {
                for (int i = 0; i < LegCount; i++)
                {
                    outAnkles[i] = e.Joints[i * LeggedIkSolverCore.JointsPerLeg + 2];
                }
            }
            if (outFeet.Length >= LegCount)
            {
                for (int i = 0; i < LegCount; i++)
                {
                    outFeet[i] = e.Feet[i];
                }
            }
            return true;
        }

        /// <summary>只读探针接口：读取自动标定的 6 只脚底相对 ankle 高度（米）。</summary>
        public static bool TryGetSoleOffsets(int key, Span<float> outSoleOffsetsY)
        {
            if (!s_indexOfKey.TryGetValue(key, out int idx) || outSoleOffsetsY.Length < LegCount)
            {
                return false;
            }

            int legBase = idx * LegCount;
            for (int i = 0; i < LegCount; i++)
            {
                outSoleOffsetsY[i] = s_legCalibs[legBase + i].SoleOffsetY;
            }
            return true;
        }

        /// <summary>清理已销毁节点对应的失效登记。</summary>
        public static int PurgeInvalid()
        {
            int removed = 0;
            for (int i = Count - 1; i >= 0; i--)
            {
                if (s_entries[i].HipParent == null)
                {
                    RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        /// <summary>复位全部已登记六足的步态状态并将 18 关节恢复 Rest 局部旋转（保留登记）。</summary>
        public static void ResetAll()
        {
            s_nativeStateLive = false;
            for (int i = 0; i < Count; i++)
            {
                RestoreJoints(i);
                s_unitStates[i] = default;
                int legBase = i * LegCount;
                for (int l = 0; l < LegCount; l++)
                {
                    s_legStates[legBase + l] = default;
                }
            }
            s_uninitCount = Count;
            s_nativeStateDirty = true;
        }

        /// <summary>清空全部登记、恢复全部关节 Rest 姿态并释放持久 Native 缓冲。</summary>
        public static void Clear()
        {
            s_nativeStateLive = false;
            for (int i = Count - 1; i >= 0; i--)
            {
                RestoreJoints(i);
                s_entries[i] = default;
                s_unitConfigs[i] = default;
                s_unitInputs[i] = default;
                s_unitStates[i] = default;
            }
            Count = 0;
            s_uninitCount = 0;
            s_indexOfKey.Clear();
            s_hasExplicitSampler = false;
            s_explicitSampler = MicroReliefSurfaceSampler.Flat;
            s_customHeightQuery = null;
            s_customSurfaceQuery = null;
            s_nativeStateDirty = true;
            s_inputsDirty = true;
            Version++;
            DisposeNativeBuffers();
        }

        private static void StepAllWithCustomDelegate(int count, float safeDt)
        {
            var delegateSampler = new DelegateSurfaceSampler
            {
                FullQuery = s_customSurfaceQuery,
                HeightOnlyQuery = s_customHeightQuery,
            };

            for (int u = 0; u < count; u++)
            {
                ref ManagedEntry e = ref s_entries[u];
                LeggedHullPoseSample hull = default;
                if (e.HipParent != null)
                {
                    Matrix4x4 l2w = e.HipParent.localToWorldMatrix;
                    float scale = new Vector3(l2w.m00, l2w.m10, l2w.m20).magnitude;
                    Quaternion r = e.HipParent.rotation;
                    Vector3 lp = e.HipParent.localPosition;
                    hull = new LeggedHullPoseSample
                    {
                        Position = new float3(l2w.m03, l2w.m13, l2w.m23),
                        LocalPosition = new float3(lp.x, lp.y, lp.z),
                        Rotation = new quaternion(r.x, r.y, r.z, r.w),
                        UniformScale = scale > 1e-4f ? scale : 1f,
                        Valid = 1,
                    };
                }

                LeggedUnitState uState = s_nativeUnitStates[u];
                LeggedIkSolverCore.StepUnit(
                    u,
                    safeDt,
                    ref delegateSampler,
                    hull,
                    s_nativeUnitConfigs[u],
                    s_nativeUnitInputs[u],
                    ref uState,
                    s_nativeLegCalibs,
                    s_nativeLegStates,
                    s_nativeJointRots,
                    s_nativeHullLocalPos,
                    s_nativeUnitValid);
                s_nativeUnitStates[u] = uState;

                if (s_nativeUnitValid[u] != 0)
                {
                    if (e.CanCrouchHull != 0 && e.HipParent != null)
                    {
                        float3 hp = s_nativeHullLocalPos[u];
                        e.HipParent.localPosition = new Vector3(hp.x, hp.y, hp.z);
                    }
                    int jb = u * JointsPerUnit;
                    for (int j = 0; j < JointsPerUnit; j++)
                    {
                        Transform jt = e.Joints[j];
                        if (jt != null)
                        {
                            jt.localRotation = s_nativeJointRots[jb + j];
                        }
                    }
                }
            }
        }

        private static LeggedLegCalib CalibrateLeg(
            int legIndex,
            Transform hipParent,
            Transform hip,
            Transform knee,
            Transform ankle,
            Transform foot)
        {
            float3 hipPos = hip.localPosition;
            Quaternion hq = hip.localRotation;
            Quaternion kq = knee.localRotation;
            Quaternion aq = ankle.localRotation;
            quaternion hipRestRot = new quaternion(hq.x, hq.y, hq.z, hq.w);
            quaternion kneeRestRot = new quaternion(kq.x, kq.y, kq.z, kq.w);
            quaternion ankleRestRot = new quaternion(aq.x, aq.y, aq.z, aq.w);

            float3 kneeLocal = knee.localPosition;
            float3 ankleLocal = ankle.localPosition;

            float upperLen = math.length(kneeLocal.xy);
            if (upperLen < 0.05f)
            {
                upperLen = math.max(0.05f, math.length(kneeLocal));
            }
            float lowerLen = math.length(ankleLocal.xy);
            if (lowerLen < 0.05f)
            {
                lowerLen = math.max(0.05f, math.length(ankleLocal));
            }
            float alphaUpper = math.atan2(kneeLocal.y, kneeLocal.x);
            float alphaLower = math.atan2(ankleLocal.y, ankleLocal.x);

            // 正向运动学求 Rest 态脚踝在 p_hull 局部坐标中的位置
            float3 kneeInHull = hipPos + math.mul(hipRestRot, kneeLocal);
            quaternion kneeInHullRot = math.mul(hipRestRot, kneeRestRot);
            float3 restAnkleInHull = kneeInHull + math.mul(kneeInHullRot, ankleLocal);
            quaternion restAnkleRotInHull = math.mul(kneeInHullRot, ankleRestRot);

            float3 restOut = math.mul(restAnkleRotInHull, new float3(1f, 0f, 0f));
            restOut.y = 0f;
            float outLenSq = math.lengthsq(restOut);
            if (outLenSq > 1e-6f)
            {
                restOut *= math.rsqrt(outLenSq);
            }
            else
            {
                restOut = new float3(0f, 0f, hipPos.z >= 0f ? 1f : -1f);
            }

            // 自动标定脚底相对 ankle 的高度 soleOffsetY（只读 sharedMesh.bounds，绝不克隆网格或材质）
            float soleOffsetY = EstimateSoleOffsetY(hipParent, ankle, foot, restAnkleInHull.y);
            float restSoleYInHull = restAnkleInHull.y - soleOffsetY;

            // 自动标定落脚中心 homeLocalPos（S76 统一舒展口径：对齐 VAT S76，角腿外展至 dx≈±0.400m / dz≈±0.360m，中腿保持外侧独立通道 ±0.765m）
            float rdx = restAnkleInHull.x - hipPos.x;
            float rdz = restAnkleInHull.z - hipPos.z;
            float sideSignZ = hipPos.z >= 0f ? 1f : -1f;
            bool isCorner = math.abs(rdx) > 0.15f;

            float homeDx;
            float homeDz;
            float safeZMinAbs;
            float safeZMaxAbs;
            if (isCorner)
            {
                // S76 角腿通道：dx≈±0.400m（0.7385*rdx，sweep=0.76m 后撤仍停在髋前侧 +0.020m），dz≈±0.360m（0.851*rdz，离机身壁 +0.341m）
                homeDx = rdx * 0.7385f;
                float rawDz = rdz * 0.851f;
                homeDz = sideSignZ * math.max(0.355f, math.abs(rawDz));
                safeZMinAbs = math.abs(hipPos.z) + 0.320f;
                safeZMaxAbs = math.abs(hipPos.z) + 0.410f;
            }
            else
            {
                // S76 中腿通道：微外展至 dz≈±0.765m（1.113*rdz），保证全周期外展美感并与角腿维持安全 OBB / 3D 杆距隔离
                homeDx = rdx;
                homeDz = rdz * 1.113f;
                safeZMinAbs = math.abs(hipPos.z) + 0.735f;
                safeZMaxAbs = math.abs(hipPos.z) + 0.845f;
            }

            float3 homeLocal = new float3(hipPos.x + homeDx, restSoleYInHull, hipPos.z + homeDz);

            return new LeggedLegCalib
            {
                HipLocalPos = hipPos,
                HomeLocalPos = homeLocal,
                RestFootOutwardInHull = restOut,
                UpperLen = upperLen,
                LowerLen = lowerLen,
                AlphaUpper = alphaUpper,
                AlphaLower = alphaLower,
                SoleOffsetY = soleOffsetY,
                SideSignZ = sideSignZ,
                SafeZMinAbs = safeZMinAbs,
                SafeZMaxAbs = safeZMaxAbs,
                Group = LegGroups[legIndex],
                IsCorner = isCorner ? (byte)1 : (byte)0,
            };
        }

        private static float EstimateSoleOffsetY(Transform hipParent, Transform ankle, Transform foot, float restAnkleYInHull)
        {
            Transform meshNode = foot != null ? foot : ankle;
            if (meshNode != null)
            {
                MeshFilter mf = meshNode.GetComponent<MeshFilter>();
                if (mf == null && ankle != null && ankle.childCount > 0)
                {
                    mf = ankle.GetComponentInChildren<MeshFilter>(true);
                }

                if (mf != null && mf.sharedMesh != null)
                {
                    Bounds b = mf.sharedMesh.bounds;
                    // 把网格局部底面换算回 ankle 局部空间（防 foot 相对 ankle 存在偏移）
                    Vector3 bottomInAnkle = ankle.InverseTransformPoint(mf.transform.TransformPoint(new Vector3(0f, b.min.y, 0f)));
                    float depth = -bottomInAnkle.y;
                    if (math.isfinite(depth) && depth >= 0.02f && depth <= 0.45f)
                    {
                        return depth;
                    }
                }
            }

            // 无网格测试层级时的几何回退：按 p_hull 离地高度 + restAnkleY 推算
            float hullHeight = hipParent != null ? hipParent.localPosition.y : 0.44573f;
            float fallback = hullHeight + restAnkleYInHull;
            return (math.isfinite(fallback) && fallback >= 0.02f && fallback <= 0.45f) ? fallback : 0.1484f;
        }

        private static bool TryScanLegHierarchy(
            Transform root,
            Transform[] outJoints,
            Transform[] outFeet,
            out Transform hipParent)
        {
            hipParent = null;
            int foundJoints = 0;
            uint foundMask = 0u;

            s_scanStack.Clear();
            s_scanStack.Add(root);

            while (s_scanStack.Count > 0)
            {
                int last = s_scanStack.Count - 1;
                Transform cur = s_scanStack[last];
                s_scanStack.RemoveAt(last);

                string n = cur.name;
                if (n.Length >= 10)
                {
                    if (TryMatchLegNode(n, out int legIdx, out int partSlot))
                    {
                        if (partSlot < 3)
                        {
                            int jSlot = legIdx * LeggedIkSolverCore.JointsPerLeg + partSlot;
                            uint bit = 1u << jSlot;
                            if ((foundMask & bit) == 0u)
                            {
                                foundMask |= bit;
                                foundJoints++;
                                if (outJoints != null)
                                {
                                    outJoints[jSlot] = cur;
                                }
                            }
                        }
                        else if (outFeet != null && outFeet[legIdx] == null)
                        {
                            outFeet[legIdx] = cur;
                        }
                    }
                }

                int childCount = cur.childCount;
                for (int i = 0; i < childCount; i++)
                {
                    s_scanStack.Add(cur.GetChild(i));
                }
            }

            s_scanStack.Clear();

            if (foundJoints < JointsPerUnit)
            {
                return false;
            }

            if (outJoints == null)
            {
                return true;
            }

            hipParent = outJoints[0] != null ? outJoints[0].parent : null;
            if (hipParent == null)
            {
                return false;
            }

            for (int i = 0; i < LegCount; i++)
            {
                int jb = i * LeggedIkSolverCore.JointsPerLeg;
                if (outJoints[jb] == null || outJoints[jb + 1] == null || outJoints[jb + 2] == null)
                {
                    return false;
                }
                if (!ReferenceEquals(outJoints[jb].parent, hipParent))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryMatchLegNode(string name, out int legIdx, out int partSlot)
        {
            legIdx = -1;
            partSlot = -1;

            // 匹配 j_leg_{fl|mr|rl|fr|ml|rr}_{hip|knee|ankle}
            if (name.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase))
            {
                if (name.Length < 12 || name[8] != '_')
                {
                    return false;
                }
                legIdx = MatchLegSuffix(name[6], name[7]);
                if (legIdx < 0)
                {
                    return false;
                }

                if (name.EndsWith("_hip", StringComparison.OrdinalIgnoreCase))
                {
                    partSlot = 0;
                    return true;
                }
                if (name.EndsWith("_knee", StringComparison.OrdinalIgnoreCase))
                {
                    partSlot = 1;
                    return true;
                }
                if (name.EndsWith("_ankle", StringComparison.OrdinalIgnoreCase))
                {
                    partSlot = 2;
                    return true;
                }
                return false;
            }

            // 匹配 p_leg_foot_{fl|mr|rl|fr|ml|rr}
            if (name.StartsWith("p_leg_foot_", StringComparison.OrdinalIgnoreCase) && name.Length >= 13)
            {
                legIdx = MatchLegSuffix(name[11], name[12]);
                if (legIdx >= 0)
                {
                    partSlot = 3;
                    return true;
                }
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int MatchLegSuffix(char a, char b)
        {
            char la = (char)(a | 0x20);
            char lb = (char)(b | 0x20);
            if (la == 'f' && lb == 'l') return LegFL;
            if (la == 'm' && lb == 'r') return LegMR;
            if (la == 'r' && lb == 'l') return LegRL;
            if (la == 'f' && lb == 'r') return LegFR;
            if (la == 'm' && lb == 'l') return LegML;
            if (la == 'r' && lb == 'r') return LegRR;
            return -1;
        }

        private static void EnsureManagedCapacity(int needed)
        {
            if (needed <= s_entries.Length)
            {
                return;
            }
            int newCap = math.max(16, s_entries.Length * 2);
            while (newCap < needed)
            {
                newCap *= 2;
            }
            Array.Resize(ref s_entries, newCap);
            Array.Resize(ref s_unitConfigs, newCap);
            Array.Resize(ref s_unitInputs, newCap);
            Array.Resize(ref s_unitStates, newCap);
            Array.Resize(ref s_legCalibs, newCap * LegCount);
            Array.Resize(ref s_legStates, newCap * LegCount);
        }

        private static void SyncNativeBuffers(int count)
        {
            s_syncedVersion = Version;

            if (!s_nativeHullPoses.IsCreated || s_nativeHullPoses.Length < count)
            {
                int cap = math.max(16, math.ceilpow2(count));
                DisposeNativeArraysOnly();
                s_nativeHullPoses = new NativeArray<LeggedHullPoseSample>(cap, Allocator.Persistent);
                s_nativeUnitConfigs = new NativeArray<LeggedUnitConfig>(cap, Allocator.Persistent);
                s_nativeUnitInputs = new NativeArray<LeggedUnitInput>(cap, Allocator.Persistent);
                s_nativeUnitStates = new NativeArray<LeggedUnitState>(cap, Allocator.Persistent);
                s_nativeLegCalibs = new NativeArray<LeggedLegCalib>(cap * LegCount, Allocator.Persistent);
                s_nativeLegStates = new NativeArray<LeggedLegState>(cap * LegCount, Allocator.Persistent);
                s_nativeJointRots = new NativeArray<quaternion>(cap * JointsPerUnit, Allocator.Persistent);
                s_nativeHullLocalPos = new NativeArray<float3>(cap, Allocator.Persistent);
                s_nativeUnitValid = new NativeArray<byte>(cap, Allocator.Persistent);
            }

            NativeArray<LeggedUnitConfig>.Copy(s_unitConfigs, 0, s_nativeUnitConfigs, 0, count);
            NativeArray<LeggedLegCalib>.Copy(s_legCalibs, 0, s_nativeLegCalibs, 0, count * LegCount);
            NativeArray<LeggedUnitInput>.Copy(s_unitInputs, 0, s_nativeUnitInputs, 0, count);
            NativeArray<LeggedUnitState>.Copy(s_unitStates, 0, s_nativeUnitStates, 0, count);
            NativeArray<LeggedLegState>.Copy(s_legStates, 0, s_nativeLegStates, 0, count * LegCount);
            s_inputsDirty = false;
            s_nativeStateDirty = false;
            s_nativeStateLive = true;

            if (s_hullTransformCache.Length != count)
            {
                s_hullTransformCache = new Transform[count];
            }
            int totalJoints = count * JointsPerUnit;
            if (s_jointTransformCache.Length != totalJoints)
            {
                s_jointTransformCache = new Transform[totalJoints];
            }

            for (int u = 0; u < count; u++)
            {
                s_hullTransformCache[u] = s_entries[u].HipParent;
                int jb = u * JointsPerUnit;
                Transform[] jts = s_entries[u].Joints;
                for (int j = 0; j < JointsPerUnit; j++)
                {
                    s_jointTransformCache[jb + j] = jts[j];
                }
            }

            if (!s_hullAccess.isCreated)
            {
                s_hullAccess = new TransformAccessArray(s_hullTransformCache);
            }
            else
            {
                s_hullAccess.SetTransforms(s_hullTransformCache);
            }

            if (!s_jointAccess.isCreated)
            {
                s_jointAccess = new TransformAccessArray(s_jointTransformCache);
            }
            else
            {
                s_jointAccess.SetTransforms(s_jointTransformCache);
            }
        }

        private static void RestoreJoints(int index)
        {
            ref ManagedEntry e = ref s_entries[index];
            if (e.CanCrouchHull != 0 && e.HipParent != null)
            {
                e.HipParent.localPosition = e.RestHullLocalPos;
            }
            if (e.Joints == null || e.RestJointLocalRots == null)
            {
                return;
            }

            for (int j = 0; j < JointsPerUnit; j++)
            {
                if (e.Joints[j] != null)
                {
                    e.Joints[j].localRotation = e.RestJointLocalRots[j];
                }
            }
        }

        private static void RemoveAt(int i)
        {
            FlushNativeStatesToManaged();
            RestoreJoints(i);
            if (s_unitStates[i].Init == 0 && s_uninitCount > 0)
            {
                s_uninitCount--;
            }
            s_indexOfKey.Remove(s_entries[i].Key);

            int last = --Count;
            if (i != last)
            {
                s_entries[i] = s_entries[last];
                s_unitConfigs[i] = s_unitConfigs[last];
                s_unitInputs[i] = s_unitInputs[last];
                s_unitStates[i] = s_unitStates[last];
                int dstBase = i * LegCount;
                int srcBase = last * LegCount;
                for (int l = 0; l < LegCount; l++)
                {
                    s_legCalibs[dstBase + l] = s_legCalibs[srcBase + l];
                    s_legStates[dstBase + l] = s_legStates[srcBase + l];
                }
                s_indexOfKey[s_entries[i].Key] = i;
            }

            s_entries[last] = default;
            s_unitConfigs[last] = default;
            s_unitInputs[last] = default;
            s_unitStates[last] = default;
            int lastBase = last * LegCount;
            for (int l = 0; l < LegCount; l++)
            {
                s_legCalibs[lastBase + l] = default;
                s_legStates[lastBase + l] = default;
            }

            s_nativeStateDirty = true;
            s_inputsDirty = true;
            Version++;
            if (Count == 0)
            {
                s_uninitCount = 0;
                DisposeNativeBuffers();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static LeggedLegState GetCurrentLegState(int flatIdx)
        {
            return (s_nativeStateLive && s_nativeLegStates.IsCreated && flatIdx < s_nativeLegStates.Length)
                ? s_nativeLegStates[flatIdx]
                : s_legStates[flatIdx];
        }

        private static void FlushNativeStatesToManaged()
        {
            if (!s_nativeStateLive)
            {
                return;
            }
            int count = Count;
            if (count > 0)
            {
                if (s_nativeUnitStates.IsCreated && s_nativeUnitStates.Length >= count)
                {
                    NativeArray<LeggedUnitState>.Copy(s_nativeUnitStates, 0, s_unitStates, 0, count);
                }
                int totalLegs = count * LegCount;
                if (s_nativeLegStates.IsCreated && s_nativeLegStates.Length >= totalLegs)
                {
                    NativeArray<LeggedLegState>.Copy(s_nativeLegStates, 0, s_legStates, 0, totalLegs);
                }
            }
            s_nativeStateLive = false;
        }

        private static void EnsureExitHooked()
        {
            if (s_exitHooked)
            {
                return;
            }
            s_exitHooked = true;
            Application.quitting += DisposeNativeBuffers;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.quitting += DisposeNativeBuffers;
            UnityEditor.EditorApplication.playModeStateChanged += state =>
            {
                if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode)
                {
                    DisposeNativeBuffers();
                }
            };
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += DisposeNativeBuffers;
#endif
        }

        private static void DisposeNativeArraysOnly()
        {
            Dispose(ref s_nativeHullPoses);
            Dispose(ref s_nativeUnitConfigs);
            Dispose(ref s_nativeUnitInputs);
            Dispose(ref s_nativeUnitStates);
            Dispose(ref s_nativeLegCalibs);
            Dispose(ref s_nativeLegStates);
            Dispose(ref s_nativeJointRots);
            Dispose(ref s_nativeHullLocalPos);
            Dispose(ref s_nativeUnitValid);
        }

        internal static void DisposeNativeBuffers()
        {
            FlushNativeStatesToManaged();
            if (s_hullAccess.isCreated)
            {
                s_hullAccess.Dispose();
            }
            if (s_jointAccess.isCreated)
            {
                s_jointAccess.Dispose();
            }
            DisposeNativeArraysOnly();
            s_hullTransformCache = Array.Empty<Transform>();
            s_jointTransformCache = Array.Empty<Transform>();
            s_syncedVersion = -1;
            s_nativeStateDirty = true;
            s_inputsDirty = true;
        }

        private static void Dispose<T>(ref NativeArray<T> array) where T : struct
        {
            if (array.IsCreated)
            {
                array.Dispose();
            }
        }
    }

    /// <summary>
    /// 实战六足 IK 步态 <see cref="IPresentationModule"/> 接入点（复用既有 <c>pl.vehground</c> 开关，不新增独立 FeatureId）。
    /// 时间域为 <see cref="TimeDomain.Game"/>（按 <c>frame.SmoothGameSeconds</c> 差值推进：暂停冻结零跳变，2× 倍速等比推进）。
    /// 注意：若调用方已在 <c>LocomotionDriverModule.UpdateAll(dt)</c> 中主动调用 <see cref="LeggedIkGaitSystem.StepAll"/>，
    /// 请勿重复挂载本模块以免同一帧步进两次；独立使用本模块挂入 <see cref="PresentationHost"/> 时可通过 <see cref="IsOwnerActive"/> 判重。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class LeggedIkGaitModule : IPresentationModule
    {
        private static LeggedIkGaitModule s_owner;
        private double _lastTime = double.NaN;

        public string Id => PresentationFeatureRegistry.VehGroundId;

        /// <summary>当前生效的模块实例（无启用实例时为 null）。</summary>
        public static LeggedIkGaitModule Owner => s_owner;

        /// <summary>是否有启用中的模块实例正在自动驱动 <see cref="LeggedIkGaitSystem.StepAll"/>。</summary>
        public static bool IsOwnerActive => s_owner != null;

        /// <summary>本实例是否为主驱动者。</summary>
        public bool IsOwner => ReferenceEquals(s_owner, this);

        /// <summary>最近一帧处理的六足台数。</summary>
        public int LastJobCount { get; private set; }

        public void OnEnable()
        {
            if (s_owner != null && !ReferenceEquals(s_owner, this))
            {
                Debug.LogWarning("[LeggedIkGaitModule] 已存在启用中的实例，本实例将保持空转。");
                return;
            }
            s_owner = this;
            _lastTime = double.NaN;
            LastJobCount = 0;
            LeggedIkGaitSystem.ResetAll();
        }

        public void OnDisable()
        {
            if (!IsOwner)
            {
                return;
            }
            s_owner = null;
            _lastTime = double.NaN;
            LastJobCount = 0;
            LeggedIkGaitSystem.ResetAll();
            LeggedIkGaitSystem.DisposeNativeBuffers();
        }

        public void Rebuild(RebuildReason reason)
        {
            if (!IsOwner)
            {
                return;
            }
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch || reason == RebuildReason.OriginShift)
            {
                LeggedIkGaitSystem.PurgeInvalid();
                LeggedIkGaitSystem.ResetAll();
                _lastTime = double.NaN;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            LastJobCount = 0;
            if (!IsOwner)
            {
                return;
            }

            int count = LeggedIkGaitSystem.Count;
            double now = frame.SmoothGameSeconds;
            float dt = double.IsNaN(_lastTime) ? 0f : math.max(0f, (float)(now - _lastTime));
            _lastTime = now;

            if (count == 0)
            {
                return;
            }

            LeggedIkGaitSystem.StepAll(dt);
            LastJobCount = count;
        }
    }
}
