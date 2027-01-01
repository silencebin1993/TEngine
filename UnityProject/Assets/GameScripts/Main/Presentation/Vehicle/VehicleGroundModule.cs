// M3 / PL-VEH-03a 通用车辆贴地悬挂注册表与 AOT/Burst 模块（4 点微地形采样 + 临界阻尼弹簧 + 平地零误差等价保证）
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Jobs;

namespace BinGames.Presentation
{
    /// <summary>单台车辆当前帧的贴地悬挂输出快照（供调试 HUD 与量化自检读取）。</summary>
    public struct VehicleGroundPose
    {
        public float GroundY;
        public float GroundPitchDeg;
        public float GroundRollDeg;
        public float TargetY;
        public float TargetPitchDeg;
        public float TargetRollDeg;
        /// <summary>车底 5 采样点（FL/FR/RL/RR/中心）相对地面的最小净空（米）。</summary>
        public float UnderbodyClearance;
        public float SampledFL;
        public float SampledFR;
        public float SampledRL;
        public float SampledRR;
        public byte Active;
        public byte Valid;
        public float SampledC;
        public float MaxCompression;
        public float MaxExtension;
        public float HullClearance;
    }

    /// <summary>
    /// 通用贴地悬挂注册表：支持敌方车辆、多底盘原型与独立测试跑道对象独立登记（不强依赖 <see cref="VehicleRigSystem"/>）。
    /// 当车辆已通过 <see cref="VehicleRigSystem.Register"/> 登记且未在此处重复登记时，<see cref="VehicleGroundModule"/> 会自动衔接驱动其贴地偏移。
    /// </summary>
    public static class VehicleGroundSystem
    {
        internal struct Entry
        {
            public int Key;
            public object Owner;
            public VehicleArchetype Archetype;
            public float HalfLength;
            public float HalfWidth;
            public Transform BodyNode;
            public Transform RootNode;
            public float3 BaseLocalPos;
            public quaternion BaseLocalRot;
            public float BaseYawRad;
            public byte SameRootAsBody;
            public byte HasSynthetic;
            public float3 SyntheticPos;
            public float SyntheticYawRad;
            public float JounceMax;
            public float DroopMax;
            public float BellyClearance;
        }

        internal static Entry[] Entries = new Entry[16];
        internal static GroundSpringState[] States = new GroundSpringState[16];
        internal static VehicleGroundPose[] Poses = new VehicleGroundPose[16];
        private static readonly Dictionary<int, int> IndexOfKey = new Dictionary<int, int>(64);

        public static int Count { get; private set; }

        /// <summary>登记 / 注销 / 替换节点时 +1。</summary>
        public static int Version { get; private set; }

        public static bool IsRegistered(int key) => IndexOfKey.ContainsKey(key);

        /// <summary>O(1) 零 GC 判断某键是否已显式登记。</summary>
        public static bool ContainsKey(int key) => IndexOfKey.ContainsKey(key);

        /// <summary>
        /// 通用登记接口（敌方车辆、多底盘或测试跑道车辆）。
        /// 只写 <paramref name="bodyNode"/> 的 localPosition / localRotation，绝不改写玩法根 Transform.position。
        /// </summary>
        public static void Register(int key, float wheelBaseHalfLength, float trackHalfWidth, VehicleArchetype chassisArchetype, Transform bodyNode)
        {
            Register(key, null, wheelBaseHalfLength, trackHalfWidth, chassisArchetype, bodyNode, null);
        }

        /// <summary>带持有者与显式根节点的通用登记接口。</summary>
        public static void Register(int key, object owner, float wheelBaseHalfLength, float trackHalfWidth, VehicleArchetype chassisArchetype, Transform bodyNode, Transform rootNode)
        {
            if (bodyNode == null)
            {
                return;
            }
            if (IndexOfKey.TryGetValue(key, out int old))
            {
                RemoveAt(old);
            }
            if (Count == Entries.Length)
            {
                int n = Count * 2;
                System.Array.Resize(ref Entries, n);
                System.Array.Resize(ref States, n);
                System.Array.Resize(ref Poses, n);
            }
            Transform effectiveRoot = rootNode != null ? rootNode : (bodyNode.parent != null ? bodyNode.parent : bodyNode);
            Quaternion baseRotQ = bodyNode.localRotation;
            quaternion baseRot = new quaternion(baseRotQ.x, baseRotQ.y, baseRotQ.z, baseRotQ.w);
            float3 fwd = math.mul(baseRot, new float3(0f, 0f, 1f));
            float baseYaw = math.lengthsq(fwd.xz) > 1e-6f ? math.atan2(fwd.x, fwd.z) : 0f;

            int i = Count++;
            Entries[i] = new Entry
            {
                Key = key,
                Owner = owner,
                Archetype = chassisArchetype,
                HalfLength = math.max(wheelBaseHalfLength, 0.1f),
                HalfWidth = math.max(trackHalfWidth, 0.1f),
                BodyNode = bodyNode,
                RootNode = effectiveRoot,
                BaseLocalPos = bodyNode.localPosition,
                BaseLocalRot = baseRot,
                BaseYawRad = baseYaw,
                SameRootAsBody = ReferenceEquals(effectiveRoot, bodyNode) ? (byte)1 : (byte)0,
                HasSynthetic = 0,
            };
            States[i] = default;
            Poses[i] = default;
            IndexOfKey[key] = i;
            Version++;
        }

        /// <summary>注销登记并复位写过的车身节点。</summary>
        public static void Unregister(int key, object owner = null)
        {
            if (IndexOfKey.TryGetValue(key, out int i) && (owner == null || Entries[i].Owner == null || ReferenceEquals(Entries[i].Owner, owner)))
            {
                RemoveAt(i);
            }
        }

        /// <summary>为自检 / 无场景压测设置合成世界位置与朝向（弧度，0 = +Z）。</summary>
        public static void SetSyntheticPose(int key, float3 worldPos, float yawRad)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            ref Entry e = ref Entries[i];
            e.HasSynthetic = 1;
            e.SyntheticPos = worldPos;
            e.SyntheticYawRad = yawRad;
        }

        /// <summary>
        /// 配置单台车辆的柔顺悬挂压缩/回弹行程与车腹净空预算（默认全 0，未调用时 100% 沿用旧 5 点刚体逻辑）。
        /// </summary>
        public static void SetChassisCompliance(int key, float jounceMax, float droopMax, float bellyClearance = 0.08f)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            ref Entry e = ref Entries[i];
            e.JounceMax = math.max(0f, jounceMax);
            e.DroopMax = math.max(0f, droopMax);
            e.BellyClearance = math.max(0f, bellyClearance);
        }

        public static void ClearSyntheticPose(int key)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Entries[i].HasSynthetic = 0;
        }

        /// <summary>读取某台显式登记车辆的当前贴地悬挂姿态快照。</summary>
        public static bool TryGetGroundPose(int key, out VehicleGroundPose pose)
        {
            if (IndexOfKey.TryGetValue(key, out int i))
            {
                pose = Poses[i];
                return true;
            }
            pose = default;
            return false;
        }

        /// <summary>清理已销毁节点。</summary>
        public static int PurgeInvalid()
        {
            int removed = 0;
            for (int i = Count - 1; i >= 0; i--)
            {
                if (Entries[i].BodyNode == null)
                {
                    RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        /// <summary>清空全部显式登记并复位已写入的节点。</summary>
        public static void Clear()
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                RemoveAt(i);
            }
        }

        internal static void ResetAll()
        {
            for (int i = 0; i < Count; i++)
            {
                ResetNode(i);
                States[i] = default;
                Poses[i] = default;
            }
        }

        private static void ResetNode(int i)
        {
            if (States[i].Active == 0)
            {
                return;
            }
            Entry e = Entries[i];
            if (e.BodyNode != null)
            {
                e.BodyNode.localPosition = e.BaseLocalPos;
                e.BodyNode.localRotation = e.BaseLocalRot;
            }
        }

        private static void RemoveAt(int i)
        {
            ResetNode(i);
            IndexOfKey.Remove(Entries[i].Key);
            int last = --Count;
            if (i != last)
            {
                Entries[i] = Entries[last];
                States[i] = States[last];
                Poses[i] = Poses[last];
                IndexOfKey[Entries[i].Key] = i;
            }
            Entries[last] = default;
            States[last] = default;
            Poses[last] = default;
            Version++;
        }
    }

    internal struct GroundEntryInput
    {
        public float3 WorldPos;
        public float YawRad;
        public float HalfLength;
        public float HalfWidth;
        public float3 BaseLocalPosA;
        public quaternion BaseLocalRotA;
        public float3 BaseLocalPosB;
        public quaternion BaseLocalRotB;
        public float3 BaseLocalPosC;
        public quaternion BaseLocalRotC;
        public float BaseYawOffsetRad;
        public byte IsRigEntry;
        public byte HasSynthetic;
        public byte SameRootAsBody;
        public byte Valid;
        public float JounceMax;
        public float DroopMax;
        public float BellyClearance;
    }

    /// <summary>主线程预采的 9 点地形高度样本（避免 Burst Job 内调用托管回调，零 Raycast）。</summary>
    internal struct ExternalGroundHeights9
    {
        public float FL, FM, FR, ML, C, MR, RL, RM, RR;
    }

    internal struct GroundSpringState
    {
        public float GroundY;
        public float GroundYVel;
        public float GroundPitch;
        public float GroundPitchVel;
        public float GroundRoll;
        public float GroundRollVel;
        public byte Init;
        public byte Active;
    }

    internal struct GroundWritePose
    {
        public float3 LocalPosA;
        public quaternion LocalRotA;
        public float3 LocalPosB;
        public quaternion LocalRotB;
        public float3 LocalPosC;
        public quaternion LocalRotC;
        public byte WriteB;
        public byte WriteC;
        public byte Valid;
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct VehicleGroundReadRootJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<int> RootTargets;
        [NativeDisableParallelForRestriction] public NativeArray<GroundEntryInput> Inputs;

        public void Execute(int index, TransformAccess t)
        {
            if (!t.isValid)
            {
                return;
            }
            int i = RootTargets[index];
            GroundEntryInput n = Inputs[i];
            if (n.Valid == 0 || n.HasSynthetic != 0)
            {
                return;
            }
            n.WorldPos = t.position;
            if (n.IsRigEntry == 0 && n.SameRootAsBody == 0)
            {
                float3 fwd = math.mul(t.rotation, new float3(0f, 0f, 1f));
                if (math.lengthsq(fwd.xz) > 1e-6f)
                {
                    n.YawRad = math.atan2(fwd.x, fwd.z) + n.BaseYawOffsetRad;
                }
            }
            Inputs[i] = n;
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct VehicleGroundDynamicsJob : IJobFor
    {
        public const float MaxPitchDeg = 12f;
        public const float MaxRollDeg = 8f;
        public const float MaxPenetration = 0.02f;
        // 临界阻尼：ωt = 4.74 时偏差剩 5%；0.22s 回稳下 0.5s 处 ωt ≈ 10.77、残差 < 0.03%，无高频抖动
        private const float AngleSettleSeconds = 0.22f;
        private const float HeightSettleSeconds = 0.16f;
        private const float SettleEpsilon = 1e-5f;

        [ReadOnly] public NativeArray<GroundEntryInput> Inputs;
        [ReadOnly] public NativeArray<ExternalGroundHeights9> ExternalSamples;
        public byte UseExternalSamples;
        public NativeArray<GroundSpringState> States;
        [WriteOnly] public NativeArray<GroundWritePose> Writes;
        [WriteOnly] public NativeArray<VehicleGroundPose> Poses;
        public MicroReliefSurfaceSampler Sampler;
        public float Dt;
        /// <summary>俯仰限角覆盖值（度）；&lt;= 0 时回退 <see cref="MaxPitchDeg"/>。</summary>
        public float MaxPitchDegOverride;
        /// <summary>侧倾限角覆盖值（度）；&lt;= 0 时回退 <see cref="MaxRollDeg"/>。</summary>
        public float MaxRollDegOverride;
        public byte SamplerIsFlat;

        public void Execute(int i)
        {
            GroundEntryInput n = Inputs[i];
            GroundSpringState s = States[i];
            if (n.Valid == 0)
            {
                Writes[i] = default;
                Poses[i] = default;
                return;
            }

            float hl = math.max(n.HalfLength, 0.1f);
            float hw = math.max(n.HalfWidth, 0.1f);
            float2 center = n.WorldPos.xz;
            bool localFlat = UseExternalSamples == 0 && (SamplerIsFlat != 0 || Sampler.IsRegionFlat(center, hl + hw));

            // 平地 / 越界零写入快速通道：采样区域全 0 且弹簧无残余时直接保持严格 0 误差，不触碰节点变换（避免无谓脏化包围盒）
            if (localFlat && s.Active == 0 && s.GroundY == 0f && s.GroundPitch == 0f && s.GroundRoll == 0f)
            {
                s.Init = 1;
                States[i] = s;
                Writes[i] = default;
                Poses[i] = new VehicleGroundPose { Valid = 1 };
                return;
            }

            math.sincos(n.YawRad, out float sinYaw, out float cosYaw);
            float2 fwd = new float2(sinYaw, cosYaw);
            float2 right = new float2(cosYaw, -sinYaw);

            float hFL, hFR, hRL, hRR, hC;
            bool compliant = n.JounceMax > 1e-4f || n.DroopMax > 1e-4f;
            float targetPitch;
            float targetRoll;
            float targetY;
            float angleSettle = AngleSettleSeconds;
            float heightSettle = HeightSettleSeconds;
            float maxPitchDeg = MaxPitchDegOverride > 0f ? MaxPitchDegOverride : MaxPitchDeg;
            float maxRollDeg = MaxRollDegOverride > 0f ? MaxRollDegOverride : MaxRollDeg;
            float maxPitchRad = math.radians(maxPitchDeg);
            float maxRollRad = math.radians(maxRollDeg);
            float hFM = 0f, hML = 0f, hMR = 0f, hRM = 0f;
            float jounce = 0f, midBudget = 0f;

            if (!compliant)
            {
                if (UseExternalSamples != 0)
                {
                    ExternalGroundHeights9 ext = ExternalSamples[i];
                    hFL = ext.FL;
                    hFR = ext.FR;
                    hRL = ext.RL;
                    hRR = ext.RR;
                    hC = ext.C;
                }
                else if (localFlat)
                {
                    hFL = 0f;
                    hFR = 0f;
                    hRL = 0f;
                    hRR = 0f;
                    hC = 0f;
                }
                else
                {
                    hFL = Sampler.SampleHeight(center + fwd * hl - right * hw);
                    hFR = Sampler.SampleHeight(center + fwd * hl + right * hw);
                    hRL = Sampler.SampleHeight(center - fwd * hl - right * hw);
                    hRR = Sampler.SampleHeight(center - fwd * hl + right * hw);
                    hC = Sampler.SampleHeight(center);
                }

                float hFront = 0.5f * (hFL + hFR);
                float hRear = 0.5f * (hRL + hRR);
                float hLeft = 0.5f * (hFL + hRL);
                float hRight = 0.5f * (hFR + hRR);

                // Unity 左手系约定（同 VehicleRigSystem）：Pitch > 0 车头下沉，Roll > 0 向左倾
                targetPitch = math.clamp(math.atan((hRear - hFront) / (2f * hl)), -maxPitchRad, maxPitchRad);
                targetRoll = math.clamp(math.atan((hRight - hLeft) / (2f * hw)), -maxRollRad, maxRollRad);

                // 与刚体旋转 RotateX(Pitch)*RotateZ(Roll) 及下方托底保护统一使用 sin，避免大坡度下 tan-sin 造成虚高悬空
                float targetSinP = math.sin(targetPitch);
                float targetSinR = math.sin(targetRoll);
                targetY = 0.25f * (hFL + hFR + hRL + hRR);
                targetY = math.max(targetY, hC);
                targetY = math.max(targetY, hFL - (-hw * targetSinR - hl * targetSinP));
                targetY = math.max(targetY, hFR - (hw * targetSinR - hl * targetSinP));
                targetY = math.max(targetY, hRL - (-hw * targetSinR + hl * targetSinP));
                targetY = math.max(targetY, hRR - (hw * targetSinR + hl * targetSinP));
            }
            else
            {
                if (UseExternalSamples != 0)
                {
                    ExternalGroundHeights9 ext = ExternalSamples[i];
                    hFL = ext.FL;
                    hFM = ext.FM;
                    hFR = ext.FR;
                    hML = ext.ML;
                    hC = ext.C;
                    hMR = ext.MR;
                    hRL = ext.RL;
                    hRM = ext.RM;
                    hRR = ext.RR;
                }
                else if (localFlat)
                {
                    hFL = 0f;
                    hFM = 0f;
                    hFR = 0f;
                    hML = 0f;
                    hC = 0f;
                    hMR = 0f;
                    hRL = 0f;
                    hRM = 0f;
                    hRR = 0f;
                }
                else
                {
                    hFL = Sampler.SampleHeight(center + fwd * hl - right * hw);
                    hFM = Sampler.SampleHeight(center + fwd * hl);
                    hFR = Sampler.SampleHeight(center + fwd * hl + right * hw);
                    hML = Sampler.SampleHeight(center - right * hw);
                    hC = Sampler.SampleHeight(center);
                    hMR = Sampler.SampleHeight(center + right * hw);
                    hRL = Sampler.SampleHeight(center - fwd * hl - right * hw);
                    hRM = Sampler.SampleHeight(center - fwd * hl);
                    hRR = Sampler.SampleHeight(center - fwd * hl + right * hw);
                }

                // 正交 9 点最小二乘宏观支撑平面拟合
                float hFront3 = (hFL + hFM + hFR) / 3f;
                float hMid3 = (hML + hC + hMR) / 3f;
                float hRear3 = (hRL + hRM + hRR) / 3f;
                float hLeft3 = (hFL + hML + hRL) / 3f;
                float hRight3 = (hFR + hMR + hRR) / 3f;
                float hMean9 = (hFL + hFM + hFR + hML + hC + hMR + hRL + hRM + hRR) / 9f;

                targetPitch = math.clamp(math.atan((hRear3 - hFront3) / (2f * hl)), -maxPitchRad, maxPitchRad);
                targetRoll = math.clamp(math.atan((hRight3 - hLeft3) / (2f * hw)), -maxRollRad, maxRollRad);

                // 悬挂容差解耦 + 大坡台阶/跨棱防卡底
                float targetSinP = math.sin(targetPitch);
                float targetSinR = math.sin(targetRoll);
                jounce = math.max(0f, n.JounceMax);
                midBudget = math.min(jounce, math.max(n.BellyClearance, 0.04f));

                targetY = hMean9;
                targetY = math.max(targetY, (hFL - jounce) - (-hw * targetSinR - hl * targetSinP));
                targetY = math.max(targetY, (hFM - jounce) - (-hl * targetSinP));
                targetY = math.max(targetY, (hFR - jounce) - (hw * targetSinR - hl * targetSinP));
                targetY = math.max(targetY, (hML - jounce) - (-hw * targetSinR));
                targetY = math.max(targetY, hC - midBudget);
                targetY = math.max(targetY, (hMR - jounce) - (hw * targetSinR));
                targetY = math.max(targetY, (hRL - jounce) - (-hw * targetSinR + hl * targetSinP));
                targetY = math.max(targetY, (hRM - jounce) - (hl * targetSinP));
                targetY = math.max(targetY, (hRR - jounce) - (hw * targetSinR + hl * targetSinP));

                // 大坡台阶阶跃加速阻尼：缩短跨阶回稳时间，减少滞空与猛砸
                float stepDiff = math.abs(hFront3 - hRear3);
                float crestBump = math.max(0f, hMid3 - 0.5f * (hFront3 + hRear3));
                float stepUrgency = math.saturate(math.max((stepDiff - 0.16f) / 0.25f, (crestBump - 0.06f) / 0.14f));
                angleSettle = math.lerp(AngleSettleSeconds, 0.135f, stepUrgency);
                heightSettle = math.lerp(HeightSettleSeconds, 0.105f, stepUrgency);
            }

            if (s.Init == 0)
            {
                s.GroundY = targetY;
                s.GroundYVel = 0f;
                s.GroundPitch = targetPitch;
                s.GroundPitchVel = 0f;
                s.GroundRoll = targetRoll;
                s.GroundRollVel = 0f;
                s.Init = 1;
            }
            else if (Dt > 0f)
            {
                float omegaAngle = 4.74f / angleSettle;
                float omegaHeight = 4.74f / heightSettle;
                Spring(ref s.GroundPitch, ref s.GroundPitchVel, targetPitch, omegaAngle, Dt);
                Spring(ref s.GroundRoll, ref s.GroundRollVel, targetRoll, omegaAngle, Dt);
                Spring(ref s.GroundY, ref s.GroundYVel, targetY, omegaHeight, Dt);
            }

            s.GroundPitch = math.clamp(s.GroundPitch, -maxPitchRad, maxPitchRad);
            s.GroundRoll = math.clamp(s.GroundRoll, -maxRollRad, maxRollRad);

            float sinP = math.sin(s.GroundPitch);
            float sinR = math.sin(s.GroundRoll);
            float minClearance;
            float hullClr;
            float maxComp = 0f;
            float maxExt = 0f;

            if (!compliant)
            {
                // 刚性托底保护：按当前弹簧俯仰/侧倾角校验 5 个车底采样点，确保始终 >= 地面 - 0.02 m
                float reqMinY = hC;
                reqMinY = math.max(reqMinY, hFL - (-hw * sinR - hl * sinP));
                reqMinY = math.max(reqMinY, hFR - (hw * sinR - hl * sinP));
                reqMinY = math.max(reqMinY, hRL - (-hw * sinR + hl * sinP));
                reqMinY = math.max(reqMinY, hRR - (hw * sinR + hl * sinP));
                float floorY = reqMinY - (MaxPenetration - 1e-4f);
                if (s.GroundY < floorY)
                {
                    s.GroundY = floorY;
                    if (s.GroundYVel < 0f)
                    {
                        s.GroundYVel = 0f;
                    }
                }

                minClearance = math.min(
                    s.GroundY - hC,
                    math.min(
                        math.min(
                            (s.GroundY + (-hw * sinR - hl * sinP)) - hFL,
                            (s.GroundY + (hw * sinR - hl * sinP)) - hFR),
                        math.min(
                            (s.GroundY + (-hw * sinR + hl * sinP)) - hRL,
                            (s.GroundY + (hw * sinR + hl * sinP)) - hRR)));
                hullClr = minClearance;
            }
            else
            {
                // 硬限位托底保护（Bump-Stop）：按当前 sinP/sinR 校验 9 点不穿透允许压缩预算
                float offFL = -hw * sinR - hl * sinP;
                float offFM = -hl * sinP;
                float offFR = hw * sinR - hl * sinP;
                float offML = -hw * sinR;
                float offMR = hw * sinR;
                float offRL = -hw * sinR + hl * sinP;
                float offRM = hl * sinP;
                float offRR = hw * sinR + hl * sinP;

                float reqMinY = hC - midBudget;
                reqMinY = math.max(reqMinY, (hFL - jounce) - offFL);
                reqMinY = math.max(reqMinY, (hFM - jounce) - offFM);
                reqMinY = math.max(reqMinY, (hFR - jounce) - offFR);
                reqMinY = math.max(reqMinY, (hML - jounce) - offML);
                reqMinY = math.max(reqMinY, (hMR - jounce) - offMR);
                reqMinY = math.max(reqMinY, (hRL - jounce) - offRL);
                reqMinY = math.max(reqMinY, (hRM - jounce) - offRM);
                reqMinY = math.max(reqMinY, (hRR - jounce) - offRR);

                float floorY = reqMinY - (MaxPenetration - 1e-4f);
                if (s.GroundY < floorY)
                {
                    s.GroundY = floorY;
                    if (s.GroundYVel < 0f)
                    {
                        s.GroundYVel = 0f;
                    }
                }

                float cFL = (s.GroundY + offFL) - hFL;
                float cFM = (s.GroundY + offFM) - hFM;
                float cFR = (s.GroundY + offFR) - hFR;
                float cML = (s.GroundY + offML) - hML;
                float cC = s.GroundY - hC;
                float cMR = (s.GroundY + offMR) - hMR;
                float cRL = (s.GroundY + offRL) - hRL;
                float cRM = (s.GroundY + offRM) - hRM;
                float cRR = (s.GroundY + offRR) - hRR;

                AccumulateTravel(cFL, ref maxComp, ref maxExt);
                AccumulateTravel(cFM, ref maxComp, ref maxExt);
                AccumulateTravel(cFR, ref maxComp, ref maxExt);
                AccumulateTravel(cML, ref maxComp, ref maxExt);
                AccumulateTravel(cC, ref maxComp, ref maxExt);
                AccumulateTravel(cMR, ref maxComp, ref maxExt);
                AccumulateTravel(cRL, ref maxComp, ref maxExt);
                AccumulateTravel(cRM, ref maxComp, ref maxExt);
                AccumulateTravel(cRR, ref maxComp, ref maxExt);

                hullClr = cC + midBudget;
                hullClr = math.min(hullClr, cFL + jounce);
                hullClr = math.min(hullClr, cFM + jounce);
                hullClr = math.min(hullClr, cFR + jounce);
                hullClr = math.min(hullClr, cML + jounce);
                hullClr = math.min(hullClr, cMR + jounce);
                hullClr = math.min(hullClr, cRL + jounce);
                hullClr = math.min(hullClr, cRM + jounce);
                hullClr = math.min(hullClr, cRR + jounce);
                minClearance = hullClr;
            }

            if (localFlat
                && math.abs(s.GroundY) < SettleEpsilon
                && math.abs(s.GroundYVel) < SettleEpsilon
                && math.abs(s.GroundPitch) < SettleEpsilon
                && math.abs(s.GroundPitchVel) < SettleEpsilon
                && math.abs(s.GroundRoll) < SettleEpsilon
                && math.abs(s.GroundRollVel) < SettleEpsilon)
            {
                s.GroundY = 0f;
                s.GroundYVel = 0f;
                s.GroundPitch = 0f;
                s.GroundPitchVel = 0f;
                s.GroundRoll = 0f;
                s.GroundRollVel = 0f;
                s.Active = 0;
            }
            else
            {
                s.Active = 1;
            }

            States[i] = s;
            Poses[i] = new VehicleGroundPose
            {
                GroundY = s.GroundY,
                GroundPitchDeg = math.degrees(s.GroundPitch),
                GroundRollDeg = math.degrees(s.GroundRoll),
                TargetY = targetY,
                TargetPitchDeg = math.degrees(targetPitch),
                TargetRollDeg = math.degrees(targetRoll),
                UnderbodyClearance = minClearance,
                SampledFL = hFL,
                SampledFR = hFR,
                SampledRL = hRL,
                SampledRR = hRR,
                Active = s.Active,
                Valid = 1,
                SampledC = hC,
                MaxCompression = maxComp,
                MaxExtension = maxExt,
                HullClearance = hullClr,
            };

            quaternion groundLocalRot = math.mul(quaternion.RotateX(s.GroundPitch), quaternion.RotateZ(s.GroundRoll));
            float3 yOffset = new float3(0f, s.GroundY, 0f);
            if (n.IsRigEntry != 0)
            {
                quaternion yawQ = quaternion.RotateY(n.YawRad);
                quaternion invYawQ = quaternion.RotateY(-n.YawRad);
                quaternion rotA = s.Active != 0
                    ? math.mul(yawQ, math.mul(groundLocalRot, math.mul(invYawQ, n.BaseLocalRotA)))
                    : n.BaseLocalRotA;
                quaternion rotB = s.Active != 0
                    ? math.mul(yawQ, math.mul(groundLocalRot, math.mul(invYawQ, n.BaseLocalRotB)))
                    : n.BaseLocalRotB;
                quaternion rotC = s.Active != 0
                    ? math.mul(yawQ, math.mul(groundLocalRot, math.mul(invYawQ, n.BaseLocalRotC)))
                    : n.BaseLocalRotC;
                Writes[i] = new GroundWritePose
                {
                    LocalPosA = n.BaseLocalPosA + yOffset,
                    LocalRotA = rotA,
                    LocalPosB = n.BaseLocalPosB + yOffset,
                    LocalRotB = rotB,
                    LocalPosC = n.BaseLocalPosC + yOffset,
                    LocalRotC = rotC,
                    WriteB = 1,
                    WriteC = 1,
                    Valid = 1,
                };
            }
            else
            {
                Writes[i] = new GroundWritePose
                {
                    LocalPosA = n.BaseLocalPosA + yOffset,
                    LocalRotA = s.Active != 0 ? math.mul(n.BaseLocalRotA, groundLocalRot) : n.BaseLocalRotA,
                    WriteB = 0,
                    WriteC = 0,
                    Valid = 1,
                };
            }
        }

        private static void AccumulateTravel(float clearance, ref float maxComp, ref float maxExt)
        {
            if (clearance < 0f)
            {
                maxComp = math.max(maxComp, -clearance);
            }
            else
            {
                maxExt = math.max(maxExt, clearance);
            }
        }

        private static void Spring(ref float x, ref float v, float target, float omega, float dt)
        {
            if (omega <= 0f)
            {
                x = target;
                v = 0f;
                return;
            }
            float y = x - target;
            float e = math.exp(-omega * dt);
            float c = v + omega * y;
            x = target + (y + c * dt) * e;
            v = (v - omega * c * dt) * e;
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct VehicleGroundWriteJob : IJobParallelForTransform
    {
        [ReadOnly] public NativeArray<int> WriteTargets;
        [ReadOnly] public NativeArray<GroundWritePose> Writes;

        public void Execute(int index, TransformAccess t)
        {
            if (!t.isValid)
            {
                return;
            }
            int packed = WriteTargets[index];
            GroundWritePose w = Writes[packed >> 2];
            if (w.Valid == 0)
            {
                return;
            }
            int sub = packed & 3;
            if (sub == 0)
            {
                t.localPosition = w.LocalPosA;
                t.localRotation = w.LocalRotA;
            }
            else if (sub == 1 && w.WriteB != 0)
            {
                t.localPosition = w.LocalPosB;
                t.localRotation = w.LocalRotB;
            }
            else if (sub == 2 && w.WriteC != 0)
            {
                t.localPosition = w.LocalPosC;
                t.localRotation = w.LocalRotC;
            }
        }
    }

    /// <summary>
    /// M3 / PL-VEH-03a 贴地悬挂功能模块（<c>pl.vehground</c>）。
    /// 对 <see cref="VehicleGroundSystem"/> 与未被覆盖的 <see cref="VehicleRigSystem"/> 车辆执行 4 点地表采样 + 临界阻尼悬挂 Burst Job。
    /// 平地（<see cref="FlatSurfaceSampler"/> 或 <see cref="MicroReliefSurfaceSampler.Flat"/>）下叠加偏移恒为 0，与旧 <see cref="VehicleRigSystem"/> 严格等价。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class VehicleGroundModule : IPresentationModule
    {
        private MicroReliefSurfaceSampler _sampler = MicroReliefSurfaceSampler.Flat;
        private float _maxPitchDeg = VehicleGroundDynamicsJob.MaxPitchDeg;
        private float _maxRollDeg = VehicleGroundDynamicsJob.MaxRollDeg;
        private TransformAccessArray _rootTransforms;
        private TransformAccessArray _writeTransforms;
        private NativeArray<GroundEntryInput> _inputs;
        private NativeArray<ExternalGroundHeights9> _externalSamples;
        private NativeArray<GroundSpringState> _states;
        private NativeArray<GroundWritePose> _writes;
        private NativeArray<VehicleGroundPose> _poses;
        private NativeArray<int> _rootTargets;
        private NativeArray<int> _writeTargets;
        private GroundSpringState[] _rigStates = new GroundSpringState[0];
        private VehicleGroundPose[] _rigPoses = new VehicleGroundPose[0];
        private int[] _rigKeys = new int[0];
        private int[] _rigIndices = new int[0];
        private int[] _rigKeysScratch = new int[0];
        private GroundSpringState[] _rigStatesScratch = new GroundSpringState[0];
        private readonly Dictionary<int, int> _oldRigKeyToIdx = new Dictionary<int, int>(32);
        private Transform[] _rootList = new Transform[0];
        private Transform[] _writeList = new Transform[0];
        private int _seenGroundVersion = -1;
        private int _seenRigVersion = -1;
        private int _groundCount;
        private int _rigCount;
        private int _totalCount;
        private int _rootCount;
        private int _writeCount;
        private bool _flatInitialized;
        private double _lastTime = double.NaN;
        private static VehicleGroundModule s_owner;
        private static System.Func<float, float, float> s_globalExternalSampler;
        private static float s_globalMaxPitchOverride = -1f;
        private static float s_globalMaxRollOverride = -1f;

        /// <summary>设置全局外部连续地形高度采样回调（供星球表面主线注入，null 时还原 MicroRelief / Flat 路径）。</summary>
        public static void SetGlobalExternalHeightSampler(System.Func<float, float, float> sampler, float maxPitchDeg = -1f, float maxRollDeg = -1f)
        {
            s_globalExternalSampler = sampler;
            s_globalMaxPitchOverride = maxPitchDeg;
            s_globalMaxRollOverride = maxRollDeg;
            if (s_owner != null)
            {
                s_owner._flatInitialized = false;
                if (maxPitchDeg > 0f && maxRollDeg > 0f)
                {
                    s_owner.SetTiltLimits(maxPitchDeg, maxRollDeg);
                }
                else
                {
                    s_owner.ResetTiltLimits();
                }
            }
        }

        public static bool HasGlobalExternalHeightSampler => s_globalExternalSampler != null;

        /// <summary>当前激活的外部连续地形高度采样委托（供 ChassisDeformationRig 等表现模块读取；未激活时为 null）。</summary>
        public static System.Func<float, float, float> GlobalExternalHeightSampler => s_globalExternalSampler;

        /// <summary>查询由 VehicleRigSystem 衔接驱动的车辆当前贴地姿态快照（供定量自检与调试面板读取）。</summary>
        public bool TryGetRigGroundPose(int key, out VehicleGroundPose pose)
        {
            for (int i = 0; i < _rigCount; i++)
            {
                if (_rigKeys[i] == key)
                {
                    pose = _rigPoses[i];
                    return pose.Valid != 0;
                }
            }
            pose = default;
            return false;
        }

        /// <summary>统一查询任意已登记车辆（优先 VehicleGroundSystem，再查 VehicleRigSystem 衔接条目）的贴地姿态快照。</summary>
        public static bool TryGetAnyGroundPose(int key, out VehicleGroundPose pose)
        {
            if (VehicleGroundSystem.TryGetGroundPose(key, out pose) && pose.Valid != 0)
            {
                return true;
            }
            if (s_owner != null && s_owner.TryGetRigGroundPose(key, out pose))
            {
                return true;
            }
            pose = default;
            return false;
        }

        public string Id => PresentationFeatureRegistry.VehGroundId;

        /// <summary>当前模块实例是否正在驱动贴地悬挂。</summary>
        public bool IsOwner => ReferenceEquals(s_owner, this);

        /// <summary>当前启用的模块单例（无启用实例时为 null）。</summary>
        public static VehicleGroundModule Owner => s_owner;

        /// <summary>当前生效的地表采样器（默认为全 0 平地）。</summary>
        public MicroReliefSurfaceSampler ActiveSampler => _sampler;

        /// <summary>当前生效的最大俯仰倾角限制（度）。</summary>
        public float MaxPitchDegLimit => _maxPitchDeg;

        /// <summary>当前生效的最大侧倾倾角限制（度）。</summary>
        public float MaxRollDegLimit => _maxRollDeg;

        /// <summary>最近一帧 Burst 作业处理的车辆总数。</summary>
        public int LastJobCount { get; private set; }

        /// <summary>最近一帧衔接驱动的 <see cref="VehicleRigSystem"/> 车辆数。</summary>
        public int LastRigCount { get; private set; }

        /// <summary>设置贴地悬挂最大俯仰/侧倾角限制（度，硬限 [1°, 45°]）。</summary>
        public void SetTiltLimits(float maxPitchDeg, float maxRollDeg)
        {
            _maxPitchDeg = math.clamp(maxPitchDeg, 1f, 45f);
            _maxRollDeg = math.clamp(maxRollDeg, 1f, 45f);
        }

        /// <summary>将贴地悬挂俯仰/侧倾限角恢复为默认值（12° / 8°）。</summary>
        public void ResetTiltLimits()
        {
            _maxPitchDeg = VehicleGroundDynamicsJob.MaxPitchDeg;
            _maxRollDeg = VehicleGroundDynamicsJob.MaxRollDeg;
        }

        /// <summary>设置当前生效的微地形或跑道采样器。</summary>
        public void SetActiveSampler(MicroReliefSurfaceSampler sampler)
        {
            _sampler = sampler;
            _flatInitialized = false;
        }

        /// <summary>切回严格全 0 平地采样器。</summary>
        public void SetActiveSampler(FlatSurfaceSampler _)
        {
            _sampler = MicroReliefSurfaceSampler.Flat;
            _flatInitialized = false;
        }

        public void OnEnable()
        {
            if (s_owner != null && !ReferenceEquals(s_owner, this))
            {
                Debug.LogWarning("[PL-VEH-03a] Another VehicleGroundModule instance is already active; this instance will stay idle.");
                return;
            }
            s_owner = this;
            _seenGroundVersion = -1;
            _seenRigVersion = -1;
            _flatInitialized = false;
            _lastTime = double.NaN;
            ResetStatesAndNodes();
        }

        public void OnDisable()
        {
            if (!IsOwner)
            {
                return;
            }
            s_owner = null;
            RestoreRigNodes();
            ResetStatesAndNodes();
            DisposeAll();
            _rootList = new Transform[0];
            _writeList = new Transform[0];
            _rigKeys = new int[0];
            _rigIndices = new int[0];
            _rigStates = new GroundSpringState[0];
            _rigPoses = new VehicleGroundPose[0];
            _rigKeysScratch = new int[0];
            _rigStatesScratch = new GroundSpringState[0];
            _oldRigKeyToIdx.Clear();
            _groundCount = 0;
            _rigCount = 0;
            _totalCount = 0;
            _rootCount = 0;
            _writeCount = 0;
            LastJobCount = 0;
            LastRigCount = 0;
        }

        public void Rebuild(RebuildReason reason)
        {
            if (!IsOwner)
            {
                return;
            }
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                VehicleGroundSystem.PurgeInvalid();
                RestoreRigNodes();
                ResetStatesAndNodes();
                _seenGroundVersion = -1;
                _seenRigVersion = -1;
                _flatInitialized = false;
                _lastTime = double.NaN;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            LastJobCount = 0;
            LastRigCount = 0;
            if (!IsOwner)
            {
                return;
            }

            if (_seenGroundVersion != VehicleGroundSystem.Version || _seenRigVersion != VehicleRigSystem.Version)
            {
                SyncEntries();
                _flatInitialized = false;
            }

            int total = _totalCount;
            if (total == 0)
            {
                _lastTime = frame.SmoothGameSeconds;
                return;
            }

            bool useExternal = s_globalExternalSampler != null;
            bool isFlat = !useExternal && _sampler.IsFlat;
            if (isFlat && _flatInitialized)
            {
                _lastTime = frame.SmoothGameSeconds;
                LastJobCount = total;
                LastRigCount = _rigCount;
                return;
            }

            bool anyActive = false;
            for (int i = 0; i < _groundCount && !anyActive; i++)
            {
                anyActive = VehicleGroundSystem.States[i].Active != 0;
            }
            for (int i = 0; i < _rigCount && !anyActive; i++)
            {
                anyActive = _rigStates[i].Active != 0;
            }

            double now = frame.SmoothGameSeconds;
            float dt = double.IsNaN(_lastTime) ? 0f : (float)(now - _lastTime);
            _lastTime = now;

            // 平地且无残余弹簧状态时完全不改写节点变换，确保与旧 VehicleRigSystem 零误差等价
            if (isFlat && !anyActive)
            {
                for (int i = 0; i < _groundCount; i++)
                {
                    VehicleGroundSystem.States[i].Init = 1;
                    VehicleGroundSystem.Poses[i] = new VehicleGroundPose { Valid = 1 };
                }
                for (int i = 0; i < _rigCount; i++)
                {
                    _rigStates[i].Init = 1;
                }
                _flatInitialized = true;
                LastJobCount = total;
                LastRigCount = _rigCount;
                return;
            }
            _flatInitialized = false;

            bool anyUninit = false;
            for (int i = 0; i < _groundCount && !anyUninit; i++)
            {
                anyUninit = VehicleGroundSystem.States[i].Init == 0;
            }
            for (int i = 0; i < _rigCount && !anyUninit; i++)
            {
                anyUninit = _rigStates[i].Init == 0;
            }
            if (dt <= 0f && !anyUninit)
            {
                return;
            }

            RefreshInputs(math.saturate(frame.StepAlpha));

            JobHandle h = default;
            if (_rootCount > 0)
            {
                h = new VehicleGroundReadRootJob { RootTargets = _rootTargets, Inputs = _inputs }.Schedule(_rootTransforms);
            }
            if (useExternal)
            {
                // 主线程先完成根节点位置读取，再批量预采 9 点高度填入 NativeArray（零 Raycast、Burst 内零托管回调）
                if (_rootCount > 0)
                {
                    h.Complete();
                    h = default;
                }
                System.Func<float, float, float> extFn = s_globalExternalSampler;
                for (int i = 0; i < total; i++)
                {
                    GroundEntryInput n = _inputs[i];
                    if (n.Valid == 0)
                    {
                        _externalSamples[i] = default;
                        continue;
                    }
                    float hl = math.max(n.HalfLength, 0.1f);
                    float hw = math.max(n.HalfWidth, 0.1f);
                    math.sincos(n.YawRad, out float sinYaw, out float cosYaw);
                    float2 fwd = new float2(sinYaw, cosYaw);
                    float2 right = new float2(cosYaw, -sinYaw);
                    float2 c = n.WorldPos.xz;
                    // 当从 Transform 根节点读取位置时，坐标处于视图空间；转换为世界空间再采样连续地形（严禁与 ViewOrigin 偏移错位）
                    if (n.HasSynthetic == 0)
                    {
                        c.x += BinGames.Sim.ViewOrigin.X;
                        c.y += BinGames.Sim.ViewOrigin.Z;
                    }
                    float hC = extFn(c.x, c.y);
                    float hFL = extFn(c.x + fwd.x * hl - right.x * hw, c.y + fwd.y * hl - right.y * hw) - hC;
                    float hFR = extFn(c.x + fwd.x * hl + right.x * hw, c.y + fwd.y * hl + right.y * hw) - hC;
                    float hRL = extFn(c.x - fwd.x * hl - right.x * hw, c.y - fwd.y * hl - right.y * hw) - hC;
                    float hRR = extFn(c.x - fwd.x * hl + right.x * hw, c.y - fwd.y * hl + right.y * hw) - hC;
                    bool compliant = n.JounceMax > 1e-4f || n.DroopMax > 1e-4f;
                    ExternalGroundHeights9 sample = new ExternalGroundHeights9
                    {
                        FL = hFL,
                        FR = hFR,
                        RL = hRL,
                        RR = hRR,
                        C = 0f,
                    };
                    if (compliant)
                    {
                        sample.FM = extFn(c.x + fwd.x * hl, c.y + fwd.y * hl) - hC;
                        sample.ML = extFn(c.x - right.x * hw, c.y - right.y * hw) - hC;
                        sample.MR = extFn(c.x + right.x * hw, c.y + right.y * hw) - hC;
                        sample.RM = extFn(c.x - fwd.x * hl, c.y - fwd.y * hl) - hC;
                    }
                    _externalSamples[i] = sample;
                }
            }
            var dynJob = new VehicleGroundDynamicsJob
            {
                Inputs = _inputs,
                ExternalSamples = _externalSamples,
                UseExternalSamples = useExternal ? (byte)1 : (byte)0,
                States = _states,
                Writes = _writes,
                Poses = _poses,
                Sampler = _sampler,
                Dt = math.max(0f, dt),
                MaxPitchDegOverride = s_globalMaxPitchOverride > 0f ? s_globalMaxPitchOverride : _maxPitchDeg,
                MaxRollDegOverride = s_globalMaxRollOverride > 0f ? s_globalMaxRollOverride : _maxRollDeg,
                SamplerIsFlat = isFlat ? (byte)1 : (byte)0,
            };
            h = total >= 32
                ? dynJob.ScheduleParallel(total, 16, h)
                : dynJob.Schedule(total, h);
            if (_writeCount > 0)
            {
                h = new VehicleGroundWriteJob { WriteTargets = _writeTargets, Writes = _writes }.Schedule(_writeTransforms, h);
            }
            h.Complete();

            if (_groundCount > 0)
            {
                NativeArray<GroundSpringState>.Copy(_states, 0, VehicleGroundSystem.States, 0, _groundCount);
                NativeArray<VehicleGroundPose>.Copy(_poses, 0, VehicleGroundSystem.Poses, 0, _groundCount);
            }
            if (_rigCount > 0)
            {
                NativeArray<GroundSpringState>.Copy(_states, _groundCount, _rigStates, 0, _rigCount);
                NativeArray<VehicleGroundPose>.Copy(_poses, _groundCount, _rigPoses, 0, _rigCount);
            }

            LastJobCount = total;
            LastRigCount = _rigCount;
        }

        private void RefreshInputs(float alpha)
        {
            if (_groundCount > 0)
            {
                NativeArray<GroundSpringState>.Copy(VehicleGroundSystem.States, 0, _states, 0, _groundCount);
            }
            for (int i = 0; i < _groundCount; i++)
            {
                ref VehicleGroundSystem.Entry e = ref VehicleGroundSystem.Entries[i];
                _inputs[i] = new GroundEntryInput
                {
                    WorldPos = e.HasSynthetic != 0 ? e.SyntheticPos : float3.zero,
                    YawRad = e.HasSynthetic != 0 ? e.SyntheticYawRad : e.BaseYawRad,
                    HalfLength = e.HalfLength,
                    HalfWidth = e.HalfWidth,
                    BaseLocalPosA = e.BaseLocalPos,
                    BaseLocalRotA = e.BaseLocalRot,
                    BaseYawOffsetRad = e.BaseYawRad,
                    IsRigEntry = 0,
                    HasSynthetic = e.HasSynthetic,
                    SameRootAsBody = e.SameRootAsBody,
                    Valid = e.BodyNode != null ? (byte)1 : (byte)0,
                    JounceMax = e.JounceMax,
                    DroopMax = e.DroopMax,
                    BellyClearance = e.BellyClearance,
                };
            }

            if (_rigCount > 0)
            {
                NativeArray<GroundSpringState>.Copy(_rigStates, 0, _states, _groundCount, _rigCount);
                VehicleRigProfileFile prof = VehicleRigProfiles.Current;
                for (int j = 0; j < _rigCount; j++)
                {
                    int slot = _groundCount + j;
                    int rigIdx = _rigIndices[j];
                    ref VehicleRigSystem.Entry re = ref VehicleRigSystem.Entries[rigIdx];
                    ref RigInput ri = ref VehicleRigSystem.Inputs[rigIdx];
                    ref RigPose rp = ref VehicleRigSystem.LastPoses[rigIdx];
                    VehicleRigProfile pr = VehicleRigProfiles.Of(prof, re.Archetype);

                    double2 simP = math.lerp(ri.Prev, ri.Pos, alpha);
                    bool hasRootTransform = (re.A != null && re.A.parent != null)
                                            || (re.B != null && re.B.parent != null)
                                            || (re.C != null && re.C.parent != null);
                    quaternion rot = rp.Valid != 0 ? rp.Rotation : quaternion.identity;
                    float3 offset = rp.Valid != 0 ? rp.Offset : float3.zero;
                    float halfLen = re.GroundHalfLength > 1e-4f ? re.GroundHalfLength : math.max(pr.footHalfLength, 0.2f);
                    float halfWid = re.GroundHalfWidth > 1e-4f ? re.GroundHalfWidth : math.max(pr.footHalfWidth, 0.2f);
                    _inputs[slot] = new GroundEntryInput
                    {
                        WorldPos = new float3((float)simP.x, 0f, (float)simP.y),
                        YawRad = VehicleRigSystem.States[rigIdx].Yaw,
                        HalfLength = halfLen,
                        HalfWidth = halfWid,
                        BaseLocalPosA = (float3)re.BaseA + offset,
                        BaseLocalRotA = rot,
                        BaseLocalPosB = (float3)re.BaseB + offset,
                        BaseLocalRotB = rot,
                        BaseLocalPosC = (float3)re.BaseC + offset,
                        BaseLocalRotC = rot,
                        IsRigEntry = 1,
                        HasSynthetic = hasRootTransform ? (byte)0 : (byte)1,
                        SameRootAsBody = 0,
                        Valid = (re.A != null || re.B != null || re.C != null) && ri.Valid != 0 ? (byte)1 : (byte)0,
                        JounceMax = re.GroundJounceMax,
                        DroopMax = re.GroundDroopMax,
                        BellyClearance = re.GroundBellyClearance,
                    };
                }
            }
        }

        private void SyncEntries()
        {
            _seenGroundVersion = VehicleGroundSystem.Version;
            _seenRigVersion = VehicleRigSystem.Version;

            int gCount = VehicleGroundSystem.Count;
            int rSrcCount = VehicleRigSystem.Count;
            int rCount = 0;
            for (int i = 0; i < rSrcCount; i++)
            {
                if (!VehicleGroundSystem.ContainsKey(VehicleRigSystem.Entries[i].Key))
                {
                    rCount++;
                }
            }

            // 保留仍存在于 VehicleRigSystem 的弹簧状态，避免无关增删引起跳变
            int prevRigCount = _rigCount;
            GroundSpringState[] oldRigStates = _rigStates;
            int[] oldRigKeys = _rigKeys;

            int total = gCount + rCount;
            _groundCount = gCount;
            _rigCount = rCount;
            _totalCount = total;

            if (total == 0)
            {
                _rootCount = 0;
                _writeCount = 0;
                return;
            }

            if (!_inputs.IsCreated || _inputs.Length < total)
            {
                int cap = math.max(16, math.ceilpow2(total));
                Dispose(ref _inputs);
                Dispose(ref _externalSamples);
                Dispose(ref _states);
                Dispose(ref _writes);
                Dispose(ref _poses);
                Dispose(ref _rootTargets);
                Dispose(ref _writeTargets);
                _inputs = new NativeArray<GroundEntryInput>(cap, Allocator.Persistent);
                _externalSamples = new NativeArray<ExternalGroundHeights9>(cap, Allocator.Persistent);
                _states = new NativeArray<GroundSpringState>(cap, Allocator.Persistent);
                _writes = new NativeArray<GroundWritePose>(cap, Allocator.Persistent);
                _poses = new NativeArray<VehicleGroundPose>(cap, Allocator.Persistent);
                _rootTargets = new NativeArray<int>(cap, Allocator.Persistent);
                _writeTargets = new NativeArray<int>(cap * 3, Allocator.Persistent);
            }

            if (_rigKeys.Length < rCount)
            {
                int rCap = math.max(16, math.ceilpow2(rCount));
                _rigKeys = new int[rCap];
                _rigIndices = new int[rCap];
                _rigStates = new GroundSpringState[rCap];
                _rigPoses = new VehicleGroundPose[rCap];
                _rigKeysScratch = new int[rCap];
                _rigStatesScratch = new GroundSpringState[rCap];
            }

            // 仅收集非空 Transform，彻底消除 TransformAccessArray 添加 null 的性能警告
            int rootWrite = 0;
            int transformWrite = 0;
            for (int i = 0; i < gCount; i++)
            {
                ref VehicleGroundSystem.Entry e = ref VehicleGroundSystem.Entries[i];
                if (e.RootNode != null)
                {
                    rootWrite++;
                }
                if (e.BodyNode != null)
                {
                    transformWrite++;
                }
            }

            if (rCount > 0)
            {
                _oldRigKeyToIdx.Clear();
                for (int i = 0; i < prevRigCount; i++)
                {
                    _oldRigKeyToIdx[oldRigKeys[i]] = i;
                }

                int dst = 0;
                int[] nextRigKeys = _rigKeysScratch;
                GroundSpringState[] nextRigStates = _rigStatesScratch;
                for (int i = 0; i < rSrcCount; i++)
                {
                    ref VehicleRigSystem.Entry re = ref VehicleRigSystem.Entries[i];
                    if (VehicleGroundSystem.ContainsKey(re.Key))
                    {
                        continue;
                    }
                    Transform root = ResolveRigRoot(in re);
                    if (root != null)
                    {
                        rootWrite++;
                    }
                    if (re.A != null)
                    {
                        transformWrite++;
                    }
                    if (re.B != null)
                    {
                        transformWrite++;
                    }
                    if (re.C != null)
                    {
                        transformWrite++;
                    }
                    nextRigKeys[dst] = re.Key;
                    _rigIndices[dst] = i;
                    nextRigStates[dst] = _oldRigKeyToIdx.TryGetValue(re.Key, out int oldIdx) ? oldRigStates[oldIdx] : default;
                    dst++;
                }
                _oldRigKeyToIdx.Clear();
                _rigKeysScratch = _rigKeys;
                _rigStatesScratch = _rigStates;
                _rigKeys = nextRigKeys;
                _rigStates = nextRigStates;
            }

            if (_rootList.Length != rootWrite)
            {
                _rootList = new Transform[rootWrite];
            }
            if (_writeList.Length != transformWrite)
            {
                _writeList = new Transform[transformWrite];
            }

            int rc = 0;
            int wc = 0;
            for (int i = 0; i < gCount; i++)
            {
                ref VehicleGroundSystem.Entry e = ref VehicleGroundSystem.Entries[i];
                if (e.RootNode != null)
                {
                    _rootList[rc] = e.RootNode;
                    _rootTargets[rc] = i;
                    rc++;
                }
                if (e.BodyNode != null)
                {
                    _writeList[wc] = e.BodyNode;
                    _writeTargets[wc] = i << 2;
                    wc++;
                }
            }
            for (int j = 0; j < rCount; j++)
            {
                int slot = gCount + j;
                ref VehicleRigSystem.Entry re = ref VehicleRigSystem.Entries[_rigIndices[j]];
                Transform root = ResolveRigRoot(in re);
                if (root != null)
                {
                    _rootList[rc] = root;
                    _rootTargets[rc] = slot;
                    rc++;
                }
                if (re.A != null)
                {
                    _writeList[wc] = re.A;
                    _writeTargets[wc] = slot << 2;
                    wc++;
                }
                if (re.B != null)
                {
                    _writeList[wc] = re.B;
                    _writeTargets[wc] = (slot << 2) | 1;
                    wc++;
                }
                if (re.C != null)
                {
                    _writeList[wc] = re.C;
                    _writeTargets[wc] = (slot << 2) | 2;
                    wc++;
                }
            }

            _rootCount = rc;
            _writeCount = wc;

            if (rc > 0)
            {
                if (!_rootTransforms.isCreated)
                {
                    _rootTransforms = new TransformAccessArray(_rootList);
                }
                else
                {
                    _rootTransforms.SetTransforms(_rootList);
                }
            }
            else if (_rootTransforms.isCreated)
            {
                _rootTransforms.SetTransforms(_rootList);
            }

            if (wc > 0)
            {
                if (!_writeTransforms.isCreated)
                {
                    _writeTransforms = new TransformAccessArray(_writeList);
                }
                else
                {
                    _writeTransforms.SetTransforms(_writeList);
                }
            }
            else if (_writeTransforms.isCreated)
            {
                _writeTransforms.SetTransforms(_writeList);
            }
        }

        private static Transform ResolveRigRoot(in VehicleRigSystem.Entry re)
        {
            if (re.C != null && re.C.parent != null)
            {
                return re.C.parent;
            }
            if (re.A != null && re.A.parent != null)
            {
                return re.A.parent;
            }
            if (re.B != null && re.B.parent != null)
            {
                return re.B.parent;
            }
            return null;
        }

        private void ResetStatesAndNodes()
        {
            VehicleGroundSystem.ResetAll();
            for (int i = 0; i < _rigCount; i++)
            {
                _rigStates[i] = default;
                if (i < _rigPoses.Length)
                {
                    _rigPoses[i] = default;
                }
            }
        }

        private void RestoreRigNodes()
        {
            for (int i = 0; i < _rigCount; i++)
            {
                if (_rigStates[i].Active == 0 || _rigIndices[i] >= VehicleRigSystem.Count)
                {
                    continue;
                }
                VehicleRigSystem.Entry re = VehicleRigSystem.Entries[_rigIndices[i]];
                if (re.Key != _rigKeys[i])
                {
                    continue;
                }
                RigPose rp = VehicleRigSystem.LastPoses[_rigIndices[i]];
                Vector3 rigOffset = rp.Valid != 0 ? (Vector3)rp.Offset : Vector3.zero;
                Quaternion rigRot = rp.Valid != 0 ? (Quaternion)rp.Rotation : Quaternion.identity;
                if (re.A != null)
                {
                    re.A.localPosition = re.BaseA + rigOffset;
                    re.A.localRotation = rigRot;
                }
                if (re.B != null)
                {
                    re.B.localPosition = re.BaseB + rigOffset;
                    re.B.localRotation = rigRot;
                }
                if (re.C != null)
                {
                    re.C.localPosition = re.BaseC + rigOffset;
                    re.C.localRotation = rigRot;
                }
            }
        }

        private void DisposeAll()
        {
            if (_rootTransforms.isCreated)
            {
                _rootTransforms.Dispose();
            }
            if (_writeTransforms.isCreated)
            {
                _writeTransforms.Dispose();
            }
            Dispose(ref _inputs);
            Dispose(ref _externalSamples);
            Dispose(ref _states);
            Dispose(ref _writes);
            Dispose(ref _poses);
            Dispose(ref _rootTargets);
            Dispose(ref _writeTargets);
        }

        private static void Dispose<T>(ref NativeArray<T> a) where T : struct
        {
            if (a.IsCreated)
            {
                a.Dispose();
            }
        }
    }
}
