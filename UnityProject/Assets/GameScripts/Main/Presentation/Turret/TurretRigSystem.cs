// M4 / PL-VEH-05 炮塔平滑转向、纯表现俯仰、多管交替后坐、受击微抖闪白与底盘后挫 AOT/Burst 模块
using System;
using System.Collections.Generic;
using BinGames.Sim.Combat;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>炮塔纯表现俯仰弹道类型（绝不改动战斗内核判定）。</summary>
    public enum TurretFireArc : byte
    {
        Direct = 0,
        Indirect = 1,
        AntiAir = 2,
    }

    /// <summary>档位文件 Presentation/Profiles/TurretRig.json 对应结构。</summary>
    [Serializable]
    public sealed class TurretRigProfileFile
    {
        public float defaultTurnRateDeg = 720f;
        public float directPitchDeg = 3f;
        public float indirectPitchDeg = 35f;
        public float antiAirPitchDeg = 60f;
        public float rearYawThresholdDeg = 90f;
        public float rearPitchFloorDeg = 0f;
        public float recoilDistanceMeters = -0.12f;
        public float recoilKickSeconds = 0.06f;
        public float recoilReturnSeconds = 0.25f;
        public float hitJitterDeg = 2f;
        public float hitJitterSeconds = 0.15f;
        public float hitJitterFrequencyHz = 22f;
        public float hitFlashSeconds = 0.1f;
        public float flashReducedMultiplier = 0.45f;
        public float chassisImpulseBasePitchDeg = 2.5f;
        public float chassisImpulseBaseY = -0.025f;
        public float chassisImpulseDuration = 0.18f;
        public float wheelRecoilFactor = 1.0f;
        public float hoverRecoilFactor = 1.2f;
        public float trackRecoilFactor = 0.6f;
        public float fixedRecoilFactor = 0.0f;
    }

    /// <summary>Burst 作业可直接读取的扁平参数值类型。</summary>
    public struct TurretRigParams
    {
        public float DefaultTurnRateDeg;
        public float DirectPitchDeg;
        public float IndirectPitchDeg;
        public float AntiAirPitchDeg;
        public float RearYawThresholdDeg;
        public float RearPitchFloorDeg;
        public float RecoilDistanceMeters;
        public float RecoilKickSeconds;
        public float RecoilReturnSeconds;
        public float HitJitterDeg;
        public float HitJitterSeconds;
        public float HitJitterFrequencyHz;
        public float HitFlashSeconds;
        public float FlashReducedMultiplier;

        public static TurretRigParams From(TurretRigProfileFile f) => new TurretRigParams
        {
            DefaultTurnRateDeg = f.defaultTurnRateDeg,
            DirectPitchDeg = f.directPitchDeg,
            IndirectPitchDeg = f.indirectPitchDeg,
            AntiAirPitchDeg = f.antiAirPitchDeg,
            RearYawThresholdDeg = f.rearYawThresholdDeg,
            RearPitchFloorDeg = f.rearPitchFloorDeg,
            RecoilDistanceMeters = f.recoilDistanceMeters,
            RecoilKickSeconds = f.recoilKickSeconds,
            RecoilReturnSeconds = f.recoilReturnSeconds,
            HitJitterDeg = f.hitJitterDeg,
            HitJitterSeconds = f.hitJitterSeconds,
            HitJitterFrequencyHz = f.hitJitterFrequencyHz,
            HitFlashSeconds = f.hitFlashSeconds,
            FlashReducedMultiplier = f.flashReducedMultiplier,
        };
    }

    /// <summary>炮塔默认档位（运行时唯一真相，与 Profiles/TurretRig.json 逐字段一致）。</summary>
    public static class TurretRigProfiles
    {
        public static TurretRigProfileFile Defaults() => new TurretRigProfileFile();

        public static TurretRigProfileFile Current { get; private set; } = Defaults();

        public static int Revision { get; private set; }

        public static void Apply(TurretRigProfileFile file)
        {
            Current = file ?? Defaults();
            Revision++;
        }

        public static TurretRigProfileFile Parse(string json) => JsonUtility.FromJson<TurretRigProfileFile>(json);

        public static float PitchDegOf(TurretRigProfileFile f, TurretFireArc arc) =>
            arc == TurretFireArc.Indirect ? f.indirectPitchDeg
                : arc == TurretFireArc.AntiAir ? f.antiAirPitchDeg
                : f.directPitchDeg;

        public static float ChassisRecoilFactor(TurretRigProfileFile f, VehicleArchetype archetype) =>
            archetype == VehicleArchetype.Hover ? f.hoverRecoilFactor
                : archetype == VehicleArchetype.Track ? f.trackRecoilFactor
                : archetype == VehicleArchetype.Fixed ? f.fixedRecoilFactor
                : f.wheelRecoilFactor;
    }

    /// <summary>单门炮塔的运行时状态快照（供自检与调试面板读取）。</summary>
    public struct TurretRigSnapshot
    {
        public float YawDeg;
        public float TargetYawDeg;
        public float PitchDeg;
        public float JitterDeg;
        public float FlashAlpha;
        public int BarrelCount;
        public int NextBarrelIndex;
        public int FireCount;
        public int LastRevision;
        public float LastCycle;
        public float LastChassisImpulseFactor;
        public float LastChassisImpulsePitchDeg;
        public float LastChassisImpulseY;
    }

    /// <summary>单根炮管的后坐状态（绝对计时驱动，绝不产生累积漂移）。</summary>
    internal struct TurretBarrelState
    {
        public float Timer;
        public float StartOffset;
        public float Offset;
        public byte Active;
    }

    internal struct TurretInput
    {
        public int Revision;
        public float Cycle;
        public float TargetYawDeg;
        public float TurnRateDeg;
        public float BaseYawDeg;
        public float CustomPitchDeg;
        public byte FireArc;
        public byte HasCustomPitch;
        public byte BarrelCount;
        public byte FlashReduced;
        public byte PendingFire;
        public byte PendingHit;
        public byte Valid;
    }

    internal struct TurretState
    {
        public float YawDeg;
        public float PitchDeg;
        public float JitterTimer;
        public float JitterDeg;
        public float FlashTimer;
        public float FlashAlpha;
        public int LastRevision;
        public float LastCycle;
        public int NextBarrel;
        public int FireCount;
        public int ShotsFiredThisStep;
        public byte Init;
        public byte FlashActive;
    }

    /// <summary>
    /// 炮塔运动学纯函数（Burst Job 与直接 Step 路径共用同一份公式，保证逐位一致、零漂移）。
    /// </summary>
    internal static class TurretRigKinematics
    {
        public const int MaxBarrels = 8;
        public const float CycleJumpEpsilon = 1e-4f;

        public static float WrapDeg(float deg) => deg - 360f * math.floor((deg + 180f) / 360f);

        public static float TargetPitchDeg(in TurretInput input, in TurretRigParams p, float currentYawDeg)
        {
            float basePitch = input.HasCustomPitch != 0
                ? input.CustomPitchDeg
                : (input.FireArc == (byte)TurretFireArc.Indirect ? p.IndirectPitchDeg
                    : input.FireArc == (byte)TurretFireArc.AntiAir ? p.AntiAirPitchDeg
                    : p.DirectPitchDeg);

            // 限制极端负俯仰/过仰防止炮尾穿入炮塔顶甲（保留直射 3° / 曲射 35° / 对空 60° 完整行程）
            basePitch = math.clamp(basePitch, -8f, 65f);

            float relYaw = math.abs(WrapDeg(currentYawDeg - input.BaseYawDeg));
            if (relYaw >= p.RearYawThresholdDeg && basePitch < p.RearPitchFloorDeg)
            {
                return p.RearPitchFloorDeg;
            }
            return basePitch;
        }

        public static void AdvanceOne(
            int index,
            ref TurretInput input,
            ref TurretState state,
            NativeArray<TurretBarrelState> barrels,
            in TurretRigParams p,
            float dt)
        {
            int barrelBase = index * MaxBarrels;
            int barrelCount = math.clamp((int)input.BarrelCount, 0, MaxBarrels);
            state.ShotsFiredThisStep = 0;

            if (input.Valid == 0)
            {
                return;
            }

            if (state.Init == 0)
            {
                state.YawDeg = WrapDeg(input.TargetYawDeg);
                state.PitchDeg = TargetPitchDeg(in input, in p, state.YawDeg);
                state.LastRevision = input.Revision;
                state.LastCycle = input.Cycle;
                state.JitterTimer = 0f;
                state.JitterDeg = 0f;
                state.FlashTimer = 0f;
                state.FlashAlpha = 0f;
                state.FlashActive = 0;
                state.NextBarrel = 0;
                state.Init = 1;
                for (int b = 0; b < MaxBarrels; b++)
                {
                    barrels[barrelBase + b] = default;
                }
            }

            // 偏航步间平滑插值（TurnRate <= 0 时使用默认 720°/s）
            float turnRate = input.TurnRateDeg > 0f ? input.TurnRateDeg : p.DefaultTurnRateDeg;
            if (dt > 0f && turnRate > 0f)
            {
                float delta = WrapDeg(input.TargetYawDeg - state.YawDeg);
                float maxStep = turnRate * dt;
                state.YawDeg = WrapDeg(state.YawDeg + math.clamp(delta, -maxStep, maxStep));
            }
            else if (dt > 0f)
            {
                state.YawDeg = WrapDeg(input.TargetYawDeg);
            }

            // 纯表现俯仰（后向 ±90° 下限 0°）
            state.PitchDeg = TargetPitchDeg(in input, in p, state.YawDeg);

            // 检测相邻 Revision 的 Cycle 跳升或显式触发开火
            bool revChanged = input.Revision != state.LastRevision;
            bool cycleJumped = revChanged && input.Cycle > state.LastCycle + CycleJumpEpsilon;
            state.LastRevision = input.Revision;
            state.LastCycle = input.Cycle;

            if (cycleJumped || input.PendingFire != 0)
            {
                input.PendingFire = 0;
                state.FireCount++;
                state.ShotsFiredThisStep = 1;

                if (barrelCount > 0)
                {
                    int bIdx = state.NextBarrel % barrelCount;
                    state.NextBarrel = (bIdx + 1) % barrelCount;
                    TurretBarrelState bs = barrels[barrelBase + bIdx];
                    bs.StartOffset = bs.Active != 0 ? bs.Offset : 0f;
                    bs.Timer = 0f;
                    bs.Active = 1;
                    barrels[barrelBase + bIdx] = bs;
                }
            }

            // 推进所有炮管的冲出 + 临界阻尼回位（绝对位置，零累积漂移）
            float kickDur = math.max(0.001f, p.RecoilKickSeconds);
            float returnDur = math.max(0.001f, p.RecoilReturnSeconds);
            float totalDur = kickDur + returnDur;
            float omega = 9.2f / returnDur; // rt = returnDur 时 (1+9.2)*e^-9.2 ≈ 0.00103，随后归零

            for (int b = 0; b < barrelCount; b++)
            {
                TurretBarrelState bs = barrels[barrelBase + b];
                if (bs.Active == 0)
                {
                    bs.Offset = 0f;
                    continue;
                }

                if (dt > 0f)
                {
                    bs.Timer += dt;
                }

                if (bs.Timer < kickDur)
                {
                    float u = math.saturate(bs.Timer / kickDur);
                    float ease = 1f - (1f - u) * (1f - u);
                    bs.Offset = math.lerp(bs.StartOffset, p.RecoilDistanceMeters, ease);
                }
                else if (bs.Timer < totalDur)
                {
                    float rt = bs.Timer - kickDur;
                    bs.Offset = p.RecoilDistanceMeters * (1f + omega * rt) * math.exp(-omega * rt);
                }
                else
                {
                    bs.Timer = 0f;
                    bs.StartOffset = 0f;
                    bs.Offset = 0f;
                    bs.Active = 0;
                }
                barrels[barrelBase + b] = bs;
            }

            // 受击微抖与闪白
            if (input.PendingHit != 0)
            {
                input.PendingHit = 0;
                state.JitterTimer = p.HitJitterSeconds;
                state.FlashTimer = p.HitFlashSeconds;
                state.FlashActive = 1;
            }

            if (state.JitterTimer > 0f)
            {
                if (dt > 0f)
                {
                    state.JitterTimer = math.max(0f, state.JitterTimer - dt);
                }
                float elapsed = p.HitJitterSeconds - state.JitterTimer;
                float env = p.HitJitterSeconds > 1e-4f ? math.saturate(state.JitterTimer / p.HitJitterSeconds) : 0f;
                float osc = math.sin(elapsed * 2f * math.PI * p.HitJitterFrequencyHz);
                state.JitterDeg = math.clamp(osc * env * p.HitJitterDeg, -p.HitJitterDeg, p.HitJitterDeg);
            }
            else
            {
                state.JitterDeg = 0f;
            }

            if (state.FlashTimer > 0f)
            {
                if (dt > 0f)
                {
                    state.FlashTimer = math.max(0f, state.FlashTimer - dt);
                }
                float env = p.HitFlashSeconds > 1e-4f ? math.saturate(state.FlashTimer / p.HitFlashSeconds) : 0f;
                float mul = input.FlashReduced != 0 ? p.FlashReducedMultiplier : 1f;
                state.FlashAlpha = env * mul;
                state.FlashActive = 1;
            }
            else
            {
                state.FlashAlpha = 0f;
                state.FlashActive = 0;
            }
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    internal struct TurretRigDynamicsJob : IJobFor
    {
        public NativeArray<TurretInput> Inputs;
        public NativeArray<TurretState> States;
        [NativeDisableParallelForRestriction]
        public NativeArray<TurretBarrelState> Barrels;
        public TurretRigParams Params;
        public float Dt;

        public void Execute(int i)
        {
            TurretInput input = Inputs[i];
            TurretState state = States[i];
            TurretRigKinematics.AdvanceOne(i, ref input, ref state, Barrels, in Params, Dt);
            Inputs[i] = input;
            States[i] = state;
        }
    }

    /// <summary>
    /// M4 / PL-VEH-05 炮塔平滑转向与开火后坐注册表（静态）。
    /// 支持标准层级：p_base → p_turret (j_turret_yaw) → p_gun (j_gun_pitch) → p_barrel_* (j_barrel_slide) → skt_muzzle*。
    /// 自动解析多管炮塔并交替后坐；零克隆材质（共享 static MaterialPropertyBlock 闪白）。
    /// </summary>
    public static class TurretRigSystem
    {
        internal struct Entry
        {
            public int Key;
            public object Owner;
            public CombatKernel Kernel;
            public int UnitId;
            public int ChassisKey;
            public VehicleArchetype ChassisArchetype;
            public Transform Root;
            public Transform BaseNode;
            public Transform YawNode;
            public Transform PitchNode;
            public Quaternion BaseYawRot;
            public Quaternion BasePitchRot;
            public Vector3 PitchLocalAxis;
            public Vector3 RecoilLocalAxis;
            public float MinPitchDeg;
            public float MaxPitchDeg;
            public Transform[] BarrelNodes;
            public Vector3[] BarrelBasePos;
            public float[] BarrelLastOffset;
            public Transform[] MuzzleSockets;
            public Renderer[] Renderers;
            public Color[] BaseColors;
            public int BarrelCount;
            public int SeenKernelRevision;
            public byte FlashWasApplied;
            public float LastChassisFactor;
            public float LastChassisPitch;
            public float LastChassisY;
            public float LastYawDeg;
            public float LastPitchJitterDeg;
        }

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int LegacyColorId = Shader.PropertyToID("_Color");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

        internal static Entry[] Entries = new Entry[16];
        internal static TurretInput[] Inputs = new TurretInput[16];
        internal static TurretState[] States = new TurretState[16];
        internal static TurretBarrelState[] Barrels = new TurretBarrelState[16 * TurretRigKinematics.MaxBarrels];
        private static readonly Dictionary<int, int> IndexOfKey = new Dictionary<int, int>(32);
        private static readonly List<Transform> ScratchBarrels = new List<Transform>(TurretRigKinematics.MaxBarrels);
        private static readonly List<Transform> ScratchMuzzles = new List<Transform>(TurretRigKinematics.MaxBarrels);
        private static readonly Plane[] FrustumPlanes = new Plane[6];
        private static MaterialPropertyBlock s_mpb;

        public static int Count { get; private set; }

        /// <summary>登记 / 注销变化时 +1。</summary>
        public static int Version { get; private set; }

        /// <summary>累计检测到的开火跳升事件总数（供自检核对）。</summary>
        public static int TotalFireEventsDetected { get; private set; }

        /// <summary>全局降低闪光开关（同步自 PresentationAccess.FlashReduction）。</summary>
        public static bool FlashReduced { get; set; }

        public static bool IsRegistered(int key) => IndexOfKey.ContainsKey(key);

        public static void ResetFireEventCounter() => TotalFireEventsDetected = 0;

        public static float GetChassisRecoilFactor(VehicleArchetype archetype) =>
            TurretRigProfiles.ChassisRecoilFactor(TurretRigProfiles.Current, archetype);

        /// <summary>
        /// 登记一座炮塔并自动解析标准层级：p_base → p_turret (j_turret_yaw) → p_gun (j_gun_pitch) → p_barrel_* (j_barrel_slide) → skt_muzzle*。
        /// 登记本身不修改任何 Transform，避免开关关闭时产生副作用写入。
        /// </summary>
        public static void Register(
            int key,
            Transform root,
            TurretFireArc fireArc = TurretFireArc.Direct,
            int chassisKey = 0,
            VehicleArchetype chassisArchetype = VehicleArchetype.Fixed,
            object owner = null,
            CombatKernel kernel = null,
            int unitId = 0)
        {
            if (root == null)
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
                Array.Resize(ref Entries, n);
                Array.Resize(ref Inputs, n);
                Array.Resize(ref States, n);
                Array.Resize(ref Barrels, n * TurretRigKinematics.MaxBarrels);
            }

            Transform baseNode = FindDeepByName(root, "p_base") ?? root;
            Transform yawNode = FindDeepByName(baseNode, "p_turret")
                ?? FindDeepByName(baseNode, "j_turret_yaw")
                ?? FindDeepByName(root, "p_turret")
                ?? FindDeepByName(root, "j_turret_yaw");
            Transform pitchSearchRoot = yawNode != null ? yawNode : baseNode;
            Transform pitchNode = FindDeepByName(pitchSearchRoot, "p_gun")
                ?? FindDeepByName(pitchSearchRoot, "j_gun_pitch")
                ?? FindDeepByName(pitchSearchRoot, "j_turret_pitch")
                ?? FindDeepByName(root, "p_gun")
                ?? FindDeepByName(root, "j_gun_pitch")
                ?? FindDeepByName(root, "j_turret_pitch");

            ScratchBarrels.Clear();
            ScratchMuzzles.Clear();
            Transform barrelSearchRoot = pitchNode != null ? pitchNode : (yawNode != null ? yawNode : baseNode);
            CollectBarrels(barrelSearchRoot, ScratchBarrels);
            if (ScratchBarrels.Count == 0 && barrelSearchRoot != root)
            {
                CollectBarrels(root, ScratchBarrels);
            }
            ScratchBarrels.Sort((a, b) => string.CompareOrdinal(a.name, b.name));

            int barrelCount = math.min(ScratchBarrels.Count, TurretRigKinematics.MaxBarrels);
            Transform[] barrelNodes = new Transform[barrelCount];
            Vector3[] barrelBasePos = new Vector3[barrelCount];
            float[] barrelLastOffset = new float[barrelCount];
            for (int b = 0; b < barrelCount; b++)
            {
                Transform bt = ScratchBarrels[b];
                barrelNodes[b] = bt;
                barrelBasePos[b] = bt.localPosition;
                barrelLastOffset[b] = float.NaN;
                Transform muzzle = FindDeepByPrefix(bt, "skt_muzzle");
                if (muzzle != null)
                {
                    ScratchMuzzles.Add(muzzle);
                }
            }
            if (ScratchMuzzles.Count == 0)
            {
                CollectByPrefix(root, "skt_muzzle", ScratchMuzzles);
                ScratchMuzzles.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            }
            Transform[] muzzles = ScratchMuzzles.Count > 0 ? ScratchMuzzles.ToArray() : Array.Empty<Transform>();

            // 自动识别正式 3D Prefab（+X 前向）与传统 +Z 节点朝向：
            // 若炮口相对俯仰/炮管节点主要沿 +X，则绕 +Z 正角仰起炮口、沿 -X 轴后坐；否则沿 -Z 后坐、绕 -X 仰起。
            bool plusXForward = DetectPlusXForward(pitchNode ?? yawNode ?? root, barrelNodes, muzzles);
            Vector3 pitchLocalAxis = plusXForward ? Vector3.forward : Vector3.left;
            Vector3 recoilLocalAxis = plusXForward ? Vector3.right : Vector3.forward;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            Color[] baseColors = new Color[renderers.Length];
            for (int r = 0; r < renderers.Length; r++)
            {
                Material m = renderers[r] != null ? renderers[r].sharedMaterial : null;
                if (m != null && m.HasProperty(BaseColorId))
                {
                    baseColors[r] = m.GetColor(BaseColorId);
                }
                else if (m != null && m.HasProperty(LegacyColorId))
                {
                    baseColors[r] = m.GetColor(LegacyColorId);
                }
                else
                {
                    baseColors[r] = Color.white;
                }
            }

            string pitchAssetId = ArtJointAnimProfile.ResolveAssetIdForJoint(pitchNode ?? root, root);
            bool hasPitchLimits = ArtJointAnimProfile.TryGetTurretPitchLimits(pitchAssetId, out ArtTurretPitchLimits pitchLimits);

            int i = Count++;
            Entries[i] = new Entry
            {
                Key = key,
                Owner = owner,
                Kernel = kernel,
                UnitId = unitId,
                ChassisKey = chassisKey,
                ChassisArchetype = chassisArchetype,
                Root = root,
                BaseNode = baseNode,
                YawNode = yawNode,
                PitchNode = pitchNode,
                BaseYawRot = yawNode != null ? yawNode.localRotation : Quaternion.identity,
                BasePitchRot = pitchNode != null ? pitchNode.localRotation : Quaternion.identity,
                PitchLocalAxis = pitchLocalAxis,
                RecoilLocalAxis = recoilLocalAxis,
                MinPitchDeg = hasPitchLimits ? pitchLimits.MinDeg : -8f,
                MaxPitchDeg = hasPitchLimits ? pitchLimits.MaxDeg : 65f,
                BarrelNodes = barrelNodes,
                BarrelBasePos = barrelBasePos,
                BarrelLastOffset = barrelLastOffset,
                MuzzleSockets = muzzles,
                Renderers = renderers,
                BaseColors = baseColors,
                BarrelCount = barrelCount,
                SeenKernelRevision = -1,
                FlashWasApplied = 0,
                LastYawDeg = float.NaN,
                LastPitchJitterDeg = float.NaN,
            };

            Inputs[i] = new TurretInput
            {
                FireArc = (byte)fireArc,
                BarrelCount = (byte)barrelCount,
                FlashReduced = FlashReduced ? (byte)1 : (byte)0,
                Valid = 1,
            };
            States[i] = default;
            int barrelBase = i * TurretRigKinematics.MaxBarrels;
            for (int b = 0; b < TurretRigKinematics.MaxBarrels; b++)
            {
                Barrels[barrelBase + b] = default;
            }
            IndexOfKey[key] = i;
            Version++;
        }

        public static void Unregister(int key, object owner = null)
        {
            if (IndexOfKey.TryGetValue(key, out int i) && (owner == null || Entries[i].Owner == null || ReferenceEquals(Entries[i].Owner, owner)))
            {
                RemoveAt(i);
            }
        }

        public static void SetChassisBinding(int key, int chassisKey, VehicleArchetype chassisArchetype)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Entries[i].ChassisKey = chassisKey;
            Entries[i].ChassisArchetype = chassisArchetype;
        }

        public static void SetFireArc(int key, TurretFireArc fireArc)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Inputs[i].FireArc = (byte)fireArc;
            Inputs[i].HasCustomPitch = 0;
        }

        public static void SetCustomPitch(int key, float pitchDeg)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Inputs[i].CustomPitchDeg = pitchDeg;
            Inputs[i].HasCustomPitch = 1;
        }

        public static void ClearCustomPitch(int key)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Inputs[i].HasCustomPitch = 0;
        }

        public static void SetTargetYaw(int key, float targetYawDeg, float turnRateDeg = 0f, float baseYawDeg = 0f)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            ref TurretInput n = ref Inputs[i];
            n.TargetYawDeg = targetYawDeg;
            n.TurnRateDeg = turnRateDeg;
            n.BaseYawDeg = baseYawDeg;
            n.Valid = 1;
        }

        /// <summary>设置一帧输入（含相邻 Revision 与 Cycle；用于合成测试或热更适配推送）。</summary>
        public static void SetInput(
            int key,
            int revision,
            float cycle,
            float targetYawDeg,
            float turnRateDeg = 0f,
            TurretFireArc fireArc = TurretFireArc.Direct,
            float baseYawDeg = 0f)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            ref TurretInput n = ref Inputs[i];
            n.Revision = revision;
            n.Cycle = cycle;
            n.TargetYawDeg = targetYawDeg;
            n.TurnRateDeg = turnRateDeg;
            n.FireArc = (byte)fireArc;
            n.BaseYawDeg = baseYawDeg;
            n.FlashReduced = FlashReduced ? (byte)1 : (byte)0;
            n.Valid = 1;
        }

        /// <summary>显式触发一次开火（不等待 Revision/Cycle 跳升）。</summary>
        public static void TriggerFire(int key)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Inputs[i].PendingFire = 1;
        }

        public static void TriggerHit(int key) => TriggerHit(key, FlashReduced);

        public static void TriggerHit(int key, bool flashReduced)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return;
            }
            Inputs[i].FlashReduced = flashReduced ? (byte)1 : (byte)0;
            Inputs[i].PendingHit = 1;
        }

        public static float YawDegOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].YawDeg : float.NaN;

        public static float PitchDegOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].PitchDeg : float.NaN;

        public static float JitterDegOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].JitterDeg : float.NaN;

        public static float FlashAlphaOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].FlashAlpha : float.NaN;

        public static int BarrelCountOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? Entries[i].BarrelCount : 0;

        public static int NextBarrelOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].NextBarrel : -1;

        public static int FireCountOf(int key) => IndexOfKey.TryGetValue(key, out int i) ? States[i].FireCount : 0;

        public static float BarrelOffsetOf(int key, int barrelIndex)
        {
            if (!IndexOfKey.TryGetValue(key, out int i) || barrelIndex < 0 || barrelIndex >= Entries[i].BarrelCount)
            {
                return float.NaN;
            }
            return Barrels[i * TurretRigKinematics.MaxBarrels + barrelIndex].Offset;
        }

        public static bool TryGetMuzzleWorld(int key, int barrelIndex, out Vector3 worldPos)
        {
            worldPos = default;
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                return false;
            }
            Transform[] muzzles = Entries[i].MuzzleSockets;
            if (muzzles == null || muzzles.Length == 0)
            {
                return false;
            }
            int idx = math.clamp(barrelIndex, 0, muzzles.Length - 1);
            Transform t = muzzles[idx];
            if (t == null)
            {
                return false;
            }
            worldPos = t.position;
            return true;
        }

        public static bool TryGetState(int key, out TurretRigSnapshot snapshot)
        {
            if (!IndexOfKey.TryGetValue(key, out int i))
            {
                snapshot = default;
                return false;
            }
            ref Entry e = ref Entries[i];
            ref TurretInput n = ref Inputs[i];
            ref TurretState s = ref States[i];
            snapshot = new TurretRigSnapshot
            {
                YawDeg = s.YawDeg,
                TargetYawDeg = n.TargetYawDeg,
                PitchDeg = s.PitchDeg,
                JitterDeg = s.JitterDeg,
                FlashAlpha = s.FlashAlpha,
                BarrelCount = e.BarrelCount,
                NextBarrelIndex = s.NextBarrel,
                FireCount = s.FireCount,
                LastRevision = s.LastRevision,
                LastCycle = s.LastCycle,
                LastChassisImpulseFactor = e.LastChassisFactor,
                LastChassisImpulsePitchDeg = e.LastChassisPitch,
                LastChassisImpulseY = e.LastChassisY,
            };
            return true;
        }

        /// <summary>直接推进一步（零 GC，与 Burst 作业使用完全相同的运动学函数）。</summary>
        public static void Step(float dt, float stepAlpha = 1f)
        {
            if (Count == 0)
            {
                return;
            }
            RefreshKernelInputs();
            TurretRigProfileFile pf = TurretRigProfiles.Current;
            TurretRigParams p = TurretRigParams.From(pf);
            float clampedDt = math.max(0f, dt);

            var nativeBarrels = new NativeArray<TurretBarrelState>(Barrels.Length, Allocator.Temp);
            NativeArray<TurretBarrelState>.Copy(Barrels, 0, nativeBarrels, 0, Count * TurretRigKinematics.MaxBarrels);
            for (int i = 0; i < Count; i++)
            {
                TurretRigKinematics.AdvanceOne(i, ref Inputs[i], ref States[i], nativeBarrels, in p, clampedDt);
            }
            NativeArray<TurretBarrelState>.Copy(nativeBarrels, 0, Barrels, 0, Count * TurretRigKinematics.MaxBarrels);
            nativeBarrels.Dispose();

            ApplyAllOutputs(pf);
        }

        public static int PurgeInvalid()
        {
            int removed = 0;
            for (int i = Count - 1; i >= 0; i--)
            {
                Entry e = Entries[i];
                if (e.Root == null || (e.Kernel != null && e.Kernel.IsDisposed))
                {
                    RemoveAt(i);
                    removed++;
                }
            }
            return removed;
        }

        public static void Clear()
        {
            for (int i = Count - 1; i >= 0; i--)
            {
                RemoveAt(i);
            }
            TotalFireEventsDetected = 0;
        }

        public static void ResetAll()
        {
            for (int i = 0; i < Count; i++)
            {
                ResetNodes(i);
                States[i] = default;
                int bBase = i * TurretRigKinematics.MaxBarrels;
                for (int b = 0; b < TurretRigKinematics.MaxBarrels; b++)
                {
                    Barrels[bBase + b] = default;
                }
                Inputs[i].PendingFire = 0;
                Inputs[i].PendingHit = 0;
            }
        }

        internal static void RefreshKernelInputs()
        {
            for (int i = 0; i < Count; i++)
            {
                ref Entry e = ref Entries[i];
                CombatKernel k = e.Kernel;
                if (k == null)
                {
                    continue;
                }
                ref TurretInput n = ref Inputs[i];
                if (k.IsDisposed)
                {
                    n.Valid = 0;
                    continue;
                }
                int rev = k.Revision;
                if (rev == e.SeenKernelRevision && n.Valid != 0)
                {
                    continue;
                }
                e.SeenKernelRevision = rev;
                if (!k.TryGetUnit(e.UnitId, out CombatUnitView v))
                {
                    n.Valid = 0;
                    continue;
                }
                n.Revision = rev;
                n.Cycle = v.Cycle;
                if (math.lengthsq(v.Facing) > 1e-6f)
                {
                    n.TargetYawDeg = math.degrees(math.atan2(v.Facing.x, v.Facing.y));
                }
                if (k.TryGetWeapon(v.Weapon, out CombatWeapon wp))
                {
                    n.TurnRateDeg = wp.TurnRate;
                }
                n.Valid = 1;
            }
        }

        internal static void ApplyAllOutputs(TurretRigProfileFile pf, Camera cam = null)
        {
            bool useFrustum = cam != null && Count > 0;
            if (useFrustum)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, FrustumPlanes);
            }

            for (int i = 0; i < Count; i++)
            {
                ref Entry e = ref Entries[i];
                ref TurretState s = ref States[i];
                if (s.Init == 0)
                {
                    continue;
                }

                // 累计开火事件与底盘后挫冲量
                if (s.ShotsFiredThisStep > 0)
                {
                    TotalFireEventsDetected += s.ShotsFiredThisStep;
                    s.ShotsFiredThisStep = 0;
                    float factor = TurretRigProfiles.ChassisRecoilFactor(pf, e.ChassisArchetype);
                    float impPitch = pf.chassisImpulseBasePitchDeg * factor;
                    float impY = pf.chassisImpulseBaseY * factor;
                    e.LastChassisFactor = factor;
                    e.LastChassisPitch = impPitch;
                    e.LastChassisY = impY;
                    if (e.ChassisKey != 0 && factor > 0f && VehicleRigSystem.IsRegistered(e.ChassisKey))
                    {
                        VehicleRigSystem.AddImpulse(e.ChassisKey, impPitch, impY, pf.chassisImpulseDuration);
                    }
                }

                if (useFrustum && e.Root != null)
                {
                    Vector3 pos = e.Root.position;
                    bool visible = true;
                    for (int p = 0; p < 6; p++)
                    {
                        if (FrustumPlanes[p].GetDistanceToPoint(pos) < -6f)
                        {
                            visible = false;
                            break;
                        }
                    }
                    if (!visible)
                    {
                        continue;
                    }
                }

                if (e.YawNode != null && (float.IsNaN(e.LastYawDeg) || Mathf.Abs(s.YawDeg - e.LastYawDeg) > 1e-3f))
                {
                    e.LastYawDeg = s.YawDeg;
                    e.YawNode.localRotation = e.BaseYawRot * Quaternion.Euler(0f, s.YawDeg, 0f);
                }
                float pitchJitter = Mathf.Clamp(s.PitchDeg - s.JitterDeg, e.MinPitchDeg, e.MaxPitchDeg);
                if (e.PitchNode != null && (float.IsNaN(e.LastPitchJitterDeg) || Mathf.Abs(pitchJitter - e.LastPitchJitterDeg) > 1e-3f))
                {
                    e.LastPitchJitterDeg = pitchJitter;
                    e.PitchNode.localRotation = e.BasePitchRot * Quaternion.AngleAxis(pitchJitter, e.PitchLocalAxis);
                }

                int bBase = i * TurretRigKinematics.MaxBarrels;
                float[] lastOffsets = e.BarrelLastOffset;
                for (int b = 0; b < e.BarrelCount; b++)
                {
                    Transform bt = e.BarrelNodes[b];
                    if (bt != null)
                    {
                        float off = Barrels[bBase + b].Offset;
                        if (lastOffsets == null || float.IsNaN(lastOffsets[b]) || Mathf.Abs(off - lastOffsets[b]) > 1e-4f)
                        {
                            if (lastOffsets != null) lastOffsets[b] = off;
                            Vector3 basePos = e.BarrelBasePos[b];
                            bt.localPosition = basePos + e.RecoilLocalAxis * off;
                        }
                    }
                }

                // 共享静态 MaterialPropertyBlock 闪白（严禁访问 renderer.material）
                if (s.FlashActive != 0 && s.FlashAlpha > 0f)
                {
                    MaterialPropertyBlock mpb = EnsureMpb();
                    Color emit = Color.white * (1.2f * s.FlashAlpha);
                    Renderer[] renderers = e.Renderers;
                    Color[] baseColors = e.BaseColors;
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        Renderer rend = renderers[r];
                        if (rend == null)
                        {
                            continue;
                        }
                        Color c = Color.Lerp(baseColors[r], Color.white, math.saturate(s.FlashAlpha));
                        mpb.SetColor(BaseColorId, c);
                        mpb.SetColor(LegacyColorId, c);
                        mpb.SetColor(EmissionColorId, emit);
                        rend.SetPropertyBlock(mpb);
                    }
                    e.FlashWasApplied = 1;
                }
                else if (e.FlashWasApplied != 0)
                {
                    Renderer[] renderers = e.Renderers;
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        if (renderers[r] != null)
                        {
                            renderers[r].SetPropertyBlock(null);
                        }
                    }
                    e.FlashWasApplied = 0;
                }
            }
        }

        private static MaterialPropertyBlock EnsureMpb()
        {
            if (s_mpb == null)
            {
                s_mpb = new MaterialPropertyBlock();
            }
            return s_mpb;
        }

        private static void ResetNodes(int i)
        {
            if (States[i].Init == 0)
            {
                return;
            }
            ref Entry e = ref Entries[i];
            e.LastYawDeg = float.NaN;
            e.LastPitchJitterDeg = float.NaN;
            if (e.YawNode != null)
            {
                e.YawNode.localRotation = e.BaseYawRot;
            }
            if (e.PitchNode != null)
            {
                e.PitchNode.localRotation = e.BasePitchRot;
            }
            if (e.BarrelNodes != null)
            {
                for (int b = 0; b < e.BarrelCount; b++)
                {
                    if (e.BarrelLastOffset != null)
                    {
                        e.BarrelLastOffset[b] = float.NaN;
                    }
                    if (e.BarrelNodes[b] != null)
                    {
                        e.BarrelNodes[b].localPosition = e.BarrelBasePos[b];
                    }
                }
            }
            if (e.FlashWasApplied != 0 && e.Renderers != null)
            {
                for (int r = 0; r < e.Renderers.Length; r++)
                {
                    if (e.Renderers[r] != null)
                    {
                        e.Renderers[r].SetPropertyBlock(null);
                    }
                }
                e.FlashWasApplied = 0;
            }
        }

        private static void RemoveAt(int i)
        {
            ResetNodes(i);
            int key = Entries[i].Key;
            IndexOfKey.Remove(key);
            int last = --Count;
            if (i != last)
            {
                Entries[i] = Entries[last];
                Inputs[i] = Inputs[last];
                States[i] = States[last];
                int dstBase = i * TurretRigKinematics.MaxBarrels;
                int srcBase = last * TurretRigKinematics.MaxBarrels;
                for (int b = 0; b < TurretRigKinematics.MaxBarrels; b++)
                {
                    Barrels[dstBase + b] = Barrels[srcBase + b];
                }
                IndexOfKey[Entries[i].Key] = i;
            }
            Entries[last] = default;
            Inputs[last] = default;
            States[last] = default;
            Version++;
        }

        private static bool DetectPlusXForward(Transform frameNode, Transform[] barrels, Transform[] muzzles)
        {
            if (frameNode == null)
            {
                return false;
            }
            if (muzzles != null && muzzles.Length > 0 && muzzles[0] != null)
            {
                Vector3 localMuzzle = frameNode.InverseTransformPoint(muzzles[0].position);
                if (Mathf.Abs(localMuzzle.x) > Mathf.Abs(localMuzzle.z) + 0.05f && localMuzzle.x > 0f)
                {
                    return true;
                }
                if (Mathf.Abs(localMuzzle.z) > Mathf.Abs(localMuzzle.x) + 0.05f)
                {
                    return false;
                }
            }
            if (barrels != null && barrels.Length > 0 && barrels[0] != null)
            {
                Vector3 localBarrel = frameNode.InverseTransformPoint(barrels[0].position);
                if (Mathf.Abs(localBarrel.x) > Mathf.Abs(localBarrel.z) + 0.05f && localBarrel.x > 0f)
                {
                    return true;
                }
            }
            return string.Equals(frameNode.name, "j_turret_pitch", StringComparison.Ordinal);
        }

        private static void CollectBarrels(Transform parent, List<Transform> results)
        {
            if (parent == null)
            {
                return;
            }
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                string name = c.name;
                if (name.StartsWith("skt_", StringComparison.Ordinal))
                {
                    continue;
                }
                // 跳过旋转枪管自旋关节（由 ArtSecondaryJointSystem 绕 +X 自旋）与静止机匣/护套外壳，避免误抓为后坐炮管
                if (name.EndsWith("_spin", StringComparison.OrdinalIgnoreCase)
                    || name.IndexOf("receiver", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("shroud", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("cowling", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    CollectBarrels(c, results);
                    continue;
                }
                if (name.StartsWith("p_barrel", StringComparison.Ordinal)
                    || name.IndexOf("_barrel", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("mortar_tube", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("railgun_rails", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    Transform slide = FindDirectOrDeepByName(c, "j_barrel_slide");
                    results.Add(slide != null ? slide : c);
                    continue;
                }
                if (name.StartsWith("j_barrel_slide", StringComparison.Ordinal))
                {
                    results.Add(c);
                    continue;
                }
                CollectBarrels(c, results);
            }
        }

        private static void CollectByPrefix(Transform parent, string prefix, List<Transform> results)
        {
            if (parent == null)
            {
                return;
            }
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                if (c.name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    results.Add(c);
                }
                CollectByPrefix(c, prefix, results);
            }
        }

        private static Transform FindDeepByName(Transform parent, string name)
        {
            if (parent == null)
            {
                return null;
            }
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                if (string.Equals(c.name, name, StringComparison.Ordinal))
                {
                    return c;
                }
                Transform d = FindDeepByName(c, name);
                if (d != null)
                {
                    return d;
                }
            }
            return null;
        }

        private static Transform FindDirectOrDeepByName(Transform parent, string name) => FindDeepByName(parent, name);

        private static Transform FindDeepByPrefix(Transform parent, string prefix)
        {
            if (parent == null)
            {
                return null;
            }
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform c = parent.GetChild(i);
                if (c.name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return c;
                }
                Transform d = FindDeepByPrefix(c, prefix);
                if (d != null)
                {
                    return d;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// M4 / PL-VEH-05 功能模块（pl.turretrig）：每帧驱动 <see cref="TurretRigSystem"/> 的 Burst 作业。
    /// 时间域：Game（随暂停停止、随倍速缩放）；无登记炮塔或开关关闭时零 GC 零写入。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class TurretRigModule : IPresentationModule
    {
        private NativeArray<TurretInput> _inputs;
        private NativeArray<TurretState> _states;
        private NativeArray<TurretBarrelState> _barrels;
        private int _seenVersion = -1;
        private double _lastTime = double.NaN;
        private static TurretRigModule s_owner;

        /// <summary>可选只读状态同步钩子（由热更层 TurretRigAdapter / FormalArtRuntimeBridge 注册，零修改模拟内核）。</summary>
        public static Action OnBeforeTick;

        public string Id => PresentationFeatureRegistry.TurretRigId;

        public bool IsOwner => ReferenceEquals(s_owner, this);

        public int LastJobCount { get; private set; }

        public void OnEnable()
        {
            if (s_owner != null && !ReferenceEquals(s_owner, this))
            {
                Debug.LogWarning("[PL-VEH-05] Another TurretRigModule is already active; skipping duplicate instance.");
                return;
            }
            s_owner = this;
            _seenVersion = -1;
            _lastTime = double.NaN;
            TurretRigSystem.ResetAll();
        }

        public void OnDisable()
        {
            if (!IsOwner)
            {
                return;
            }
            s_owner = null;
            TurretRigSystem.ResetAll();
            DisposeBuffers();
            LastJobCount = 0;
        }

        public void Rebuild(RebuildReason reason)
        {
            if (!IsOwner)
            {
                return;
            }
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                TurretRigSystem.PurgeInvalid();
                TurretRigSystem.ResetAll();
                _lastTime = double.NaN;
                _seenVersion = -1;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            LastJobCount = 0;
            if (!IsOwner)
            {
                return;
            }
            if (frame.InWorld && OnBeforeTick != null)
            {
                OnBeforeTick.Invoke();
            }
            int count = TurretRigSystem.Count;
            if (count == 0)
            {
                _lastTime = frame.SmoothGameSeconds;
                return;
            }
            if (_seenVersion != TurretRigSystem.Version || !_inputs.IsCreated || _inputs.Length < count)
            {
                SyncBuffers(count);
            }
            TurretRigSystem.RefreshKernelInputs();
            double now = frame.SmoothGameSeconds;
            float dt = double.IsNaN(_lastTime) ? 0f : math.max(0f, (float)(now - _lastTime));
            _lastTime = now;

            bool anyUninit = false;
            for (int i = 0; i < count; i++)
            {
                if (TurretRigSystem.States[i].Init == 0)
                {
                    anyUninit = true;
                    break;
                }
            }
            if (dt <= 0f && !anyUninit)
            {
                return;
            }

            TurretRigProfileFile pf = TurretRigProfiles.Current;
            TurretRigParams p = TurretRigParams.From(pf);
            int barrelLen = count * TurretRigKinematics.MaxBarrels;

            NativeArray<TurretInput>.Copy(TurretRigSystem.Inputs, 0, _inputs, 0, count);
            NativeArray<TurretState>.Copy(TurretRigSystem.States, 0, _states, 0, count);
            NativeArray<TurretBarrelState>.Copy(TurretRigSystem.Barrels, 0, _barrels, 0, barrelLen);

            var job = new TurretRigDynamicsJob
            {
                Inputs = _inputs,
                States = _states,
                Barrels = _barrels,
                Params = p,
                Dt = dt,
            };
            JobHandle h = job.Schedule(count, default);
            h.Complete();

            NativeArray<TurretInput>.Copy(_inputs, 0, TurretRigSystem.Inputs, 0, count);
            NativeArray<TurretState>.Copy(_states, 0, TurretRigSystem.States, 0, count);
            NativeArray<TurretBarrelState>.Copy(_barrels, 0, TurretRigSystem.Barrels, 0, barrelLen);

            TurretRigSystem.ApplyAllOutputs(pf, frame.Camera);
            LastJobCount = count;
        }

        private void SyncBuffers(int count)
        {
            _seenVersion = TurretRigSystem.Version;
            int cap = math.max(16, math.ceilpow2(count));
            int barrelCap = cap * TurretRigKinematics.MaxBarrels;
            if (!_inputs.IsCreated || _inputs.Length < cap)
            {
                DisposeBuffers();
                _inputs = new NativeArray<TurretInput>(cap, Allocator.Persistent);
                _states = new NativeArray<TurretState>(cap, Allocator.Persistent);
                _barrels = new NativeArray<TurretBarrelState>(barrelCap, Allocator.Persistent);
            }
        }

        private void DisposeBuffers()
        {
            if (_inputs.IsCreated)
            {
                _inputs.Dispose();
            }
            if (_states.IsCreated)
            {
                _states.Dispose();
            }
            if (_barrels.IsCreated)
            {
                _barrels.Dispose();
            }
        }
    }
}
