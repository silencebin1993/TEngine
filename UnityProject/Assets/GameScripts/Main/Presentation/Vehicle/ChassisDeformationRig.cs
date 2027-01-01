// M3 / 独立底盘悬挂与地表柔顺形变驱动器（轮式独立随动+可见连杆 / 履带负重轮+带面MPB波纹 / 气垫压缩 / 步足VAT接地合规）
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>底盘局部形变与悬挂随动类型。</summary>
    public enum ChassisDeformKind : byte
    {
        None = 0,
        Wheeled = 1,
        Tracked = 2,
        Hover = 3,
        LeggedVat = 4,
    }

    /// <summary>单台底盘形变驱动器当前帧遥测快照（供调试 HUD 与量化测试读取）。</summary>
    public struct ChassisDeformTelemetry
    {
        public ChassisDeformKind Kind;
        public int ActiveElementCount;
        public float MaxCompressionMeters;
        public float MaxExtensionMeters;
        public float MaxAxleAngleDeg;
        public float MaxTrackBeltDeformMeters;
    }

    /// <summary>
    /// 零运行期 GC 的四类底盘局部悬挂与贴地柔顺形变驱动器。
    /// 绑定时一次性分配数组并复用静态 <see cref="MaterialPropertyBlock"/>；
    /// 写入 GPU 形变参数时一律使用 <c>GetPropertyBlock -> SetVector -> SetPropertyBlock</c>，
    /// 绝不调用 <c>Clear()</c> 抹除 <c>_TrackScroll</c> / <c>_VatPhase</c> / <c>_VatSpeed</c>，也绝不克隆材质。
    /// </summary>
    public sealed class ChassisDeformationRig : IDisposable
    {
        private const float WheeledJounceMax = 0.155f;
        private const float WheeledDroopMax = 0.160f;
        private const float TrackedStandardJounce = 0.085f;
        private const float TrackedStandardDroop = 0.085f;
        private const float TrackedColossusJounce = 0.095f;
        private const float TrackedColossusDroop = 0.095f;
        private const float TrackedBurrowJounce = 0.068f;
        private const float TrackedBurrowDroop = 0.080f;

        private static readonly MaterialPropertyBlock s_mpb = new MaterialPropertyBlock();
        private static readonly Color ControlArmColor = new Color(0.20f, 0.22f, 0.25f, 1f);

        private static Mesh s_sharedCylinderMesh;

        internal struct WheelSim
        {
            public float3 RestLocalPos;
            public float3 InnerHingeLocal;
            public float3 FenderRestLocalPos;
            public float3 FenderTravelAxis;
            public float Radius;
            public float SideSign;
            public float JounceMax;
            public float DroopMax;
            public float Travel;
            public float TravelVel;
            public int SideIndex;
            public byte Valid;
            public byte HasControlArm;
            public byte HasFender;
            public byte ParentIsRoot;
            public byte OwnedByBogie;
            public float3 OutLocalPos;
            public float3 OutFenderPos;
            public quaternion OutCamberRot;
            public float3 OutArmPos;
            public quaternion OutArmRot;
            public float3 OutArmScale;
            public float OutAxleDeg;
        }

        private struct WheelNodes
        {
            public Transform Transform;
            public Transform Parent;
            public Quaternion RestLocalRot;
            public Quaternion AppliedCamber;
            public Quaternion LastWrittenLocalRot;
            public Vector3 LastWrittenLocalPos;
            public Transform ControlArm;
            public Transform Fender;
            public Vector3 LastWrittenFenderPos;
            public float LastLinkTravel;
            public bool HasWrittenPos;
            public bool HasWrittenFender;
            public bool HasWrittenLink;
        }

        internal struct BogieSim
        {
            public float3 RestLocalPos;
            public quaternion RestLocalRot;
            public int WheelStart;
            public int WheelCount;
            public float PivotX;
            public float PivotY;
            public float JounceMax;
            public float DroopMax;
            public float Lift;
            public float LiftVel;
            public float PitchRad;
            public float PitchVel;
            public byte Valid;
            public float3 OutLocalPos;
            public quaternion OutLocalRot;
        }

        private struct BogieNodes
        {
            public Transform Transform;
            public Vector3 LastWrittenLocalPos;
            public Quaternion LastWrittenLocalRot;
            public bool HasWrittenPose;
        }

        internal struct BeltSim
        {
            public float4x4 BeltL2W;
            public float4 DeformParams;
            public float BottomY;
            public float HeightSpan;
            public float XMin;
            public float XMax;
            public float CenterZ;
            public float JounceMax;
            public float DroopMax;
            public int WheelStart;
            public int WheelCount;
            public float S0, S1, S2, S3;
            public float V0, V1, V2, V3;
            public byte Valid;
            public byte HasWrittenMpb;
            public float4 OutOffsets;
            public byte OutShouldWriteMpb;
            public byte OutClearedMpb;
        }

        private struct BeltNodes
        {
            public Renderer Renderer;
            public Transform Transform;
            public Vector4 LastWrittenOffsets;
            public bool HasWrittenMpb;
        }

        internal struct HoverSim
        {
            public float3 RestPos;
            public float3 RestScale;
            public quaternion RestRot;
            public float HalfLength;
            public float HalfWidth;
            public float Lift, LiftVel;
            public float PitchDeg, PitchVel;
            public float RollDeg, RollVel;
            public float3 OutPos;
            public float3 OutScale;
            public quaternion OutRot;
            public float OutMaxComp;
            public float OutMaxAxleDeg;
            public byte OutSettledReset;
            public byte OutResidual;
        }

        internal struct LeggedSim
        {
            public float HalfLength;
            public float HalfWidth;
            public float FL, FR, RL, RR;
            public float FLVel, FRVel, RLVel, RRVel;
            public byte HasWrittenMpb;
            public float4 OutHeights;
            public float4 OutConformParams;
            public float OutMaxComp;
            public float OutMaxExt;
            public byte OutAction; // 0 = none, 1 = write active, 2 = write zero clear
            public byte OutResidual;
        }

        private struct WheelBindTemp
        {
            public WheelSim Sim;
            public WheelNodes Nodes;
        }

        private Transform _modelRoot;
        private ChassisDeformKind _kind;
        private ChassisDeformTelemetry _telemetry;
        private float _halfLength = 1.0f;
        private float _halfWidth = 0.75f;
        private bool _hasResidual;

        // Wheeled & Tracked 共用（SoA 拆分：值类型直传 Burst，托管引用留于主线程）
        private WheelSim[] _wheelSim = Array.Empty<WheelSim>();
        private WheelNodes[] _wheelNodes = Array.Empty<WheelNodes>();
        private float[] _extWheelGroundY = Array.Empty<float>();
        private Transform _sharedWheelParent;
        private bool _allWheelsShareParent;
        private bool _sharedParentIsRoot;
        private float4x4[] _wheelParentL2W = Array.Empty<float4x4>();
        private float4x4[] _wheelParentToRoot = Array.Empty<float4x4>();
        private readonly List<GameObject> _ownedLinks = new List<GameObject>(8);

        // Tracked
        private BeltSim[] _beltSim = Array.Empty<BeltSim>();
        private BeltNodes[] _beltNodes = Array.Empty<BeltNodes>();
        private float4[] _extBeltGroundDeltas = Array.Empty<float4>();
        private BogieSim[] _bogieSim = Array.Empty<BogieSim>();
        private BogieNodes[] _bogieNodes = Array.Empty<BogieNodes>();

        // Hover
        private Transform _hoverSkirt;
        private Transform _hoverParent;
        private HoverSim _hoverSim;
        private Vector3 _hoverLastWrittenPos;
        private Vector3 _hoverLastWrittenScale;
        private Quaternion _hoverLastWrittenRot;
        private bool _hoverHasWritten;

        // LeggedVat
        private Renderer _leggedRenderer;
        private LeggedSim _leggedSim;
        private Vector4 _legLastWrittenHeights;
        private bool _legHasWrittenMpb;

        // 绑定阶段复用缓冲（不在 Update 中分配）
        private static readonly List<Transform> s_scanTransforms = new List<Transform>(64);
        private static readonly List<Transform> s_fenderScan = new List<Transform>(8);
        private static readonly List<Transform> s_bogieScan = new List<Transform>(8);
        private static readonly List<WheelBindTemp> s_leftWheels = new List<WheelBindTemp>(8);
        private static readonly List<WheelBindTemp> s_rightWheels = new List<WheelBindTemp>(8);
        private static readonly List<BogieSim> s_bogiesSimTemp = new List<BogieSim>(4);
        private static readonly List<BogieNodes> s_bogiesNodesTemp = new List<BogieNodes>(4);

        public ChassisDeformKind Kind => _kind;
        public ChassisDeformTelemetry Telemetry => _telemetry;
        public bool HasResidual => _hasResidual;

        public void Bind(
            Transform modelRoot,
            ChassisDeformKind kind,
            bool createWheeledAxleLinks = true,
            Renderer leggedVatRenderer = null,
            float halfLength = 1.0f,
            float halfWidth = 0.75f)
        {
            Dispose();
            _modelRoot = modelRoot;
            _kind = kind;
            _halfLength = Mathf.Max(halfLength, 0.25f);
            _halfWidth = Mathf.Max(halfWidth, 0.20f);
            _hasResidual = false;
            _telemetry = new ChassisDeformTelemetry { Kind = kind };

            if (modelRoot == null || kind == ChassisDeformKind.None)
            {
                return;
            }

            switch (kind)
            {
                case ChassisDeformKind.Wheeled:
                    BindWheeled(modelRoot, createWheeledAxleLinks);
                    break;
                case ChassisDeformKind.Tracked:
                    BindTracked(modelRoot);
                    break;
                case ChassisDeformKind.Hover:
                    BindHover(modelRoot);
                    break;
                case ChassisDeformKind.LeggedVat:
                    _leggedRenderer = leggedVatRenderer;
                    _leggedSim = new LeggedSim
                    {
                        HalfLength = _halfLength,
                        HalfWidth = _halfWidth,
                    };
                    _legLastWrittenHeights = Vector4.zero;
                    _legHasWrittenMpb = false;
                    _telemetry.ActiveElementCount = leggedVatRenderer != null ? 4 : 0;
                    break;
            }
        }

        public void Update(float dt, in MicroReliefSurfaceSampler sampler)
        {
            if (_modelRoot == null || _kind == ChassisDeformKind.None)
            {
                return;
            }

            if (sampler.IsFlat && !_hasResidual)
            {
                _telemetry.MaxCompressionMeters = 0f;
                _telemetry.MaxExtensionMeters = 0f;
                _telemetry.MaxAxleAngleDeg = 0f;
                _telemetry.MaxTrackBeltDeformMeters = 0f;
                return;
            }

            float safeDt = Mathf.Clamp(dt, 0f, 0.1f);
            bool isFlat = sampler.IsFlat;

            switch (_kind)
            {
                case ChassisDeformKind.Wheeled:
                    UpdateWheeled(safeDt, isFlat, in sampler, null, 0f, 0f);
                    break;
                case ChassisDeformKind.Tracked:
                    UpdateTracked(safeDt, isFlat, in sampler, null, 0f, 0f);
                    break;
                case ChassisDeformKind.Hover:
                    UpdateHover(safeDt, isFlat, in sampler, null, 0f, 0f);
                    break;
                case ChassisDeformKind.LeggedVat:
                    UpdateLeggedVat(safeDt, isFlat, in sampler, null, 0f, 0f);
                    break;
            }
        }

        /// <summary>
        /// 零 GC 外部连续地形驱动入口（供 GenV6 星球连续地形激活时使用）：
        /// 主线程预采车轮/负重轮/履带 4 站/气垫四角高度后直传 Burst 内核执行同一套悬挂与形变物理，
        /// 严禁在 Burst 内调用托管委托；<paramref name="externalWorldHeightSampler"/> 为 null 时自动平滑回平。
        /// </summary>
        public void Update(float dt, Func<float, float, float> externalWorldHeightSampler, bool applyViewOrigin = true)
        {
            if (_modelRoot == null || _kind == ChassisDeformKind.None)
            {
                return;
            }

            if (externalWorldHeightSampler == null)
            {
                if (_hasResidual)
                {
                    MicroReliefSurfaceSampler flat = MicroReliefSurfaceSampler.Flat;
                    Update(dt, in flat);
                }
                return;
            }

            float safeDt = Mathf.Clamp(dt, 0f, 0.1f);
            float ox = applyViewOrigin ? (float)BinGames.Sim.ViewOrigin.X : 0f;
            float oz = applyViewOrigin ? (float)BinGames.Sim.ViewOrigin.Z : 0f;
            MicroReliefSurfaceSampler dummy = MicroReliefSurfaceSampler.Flat;

            switch (_kind)
            {
                case ChassisDeformKind.Wheeled:
                    UpdateWheeled(safeDt, isFlat: false, in dummy, externalWorldHeightSampler, ox, oz);
                    break;
                case ChassisDeformKind.Tracked:
                    UpdateTracked(safeDt, isFlat: false, in dummy, externalWorldHeightSampler, ox, oz);
                    break;
                case ChassisDeformKind.Hover:
                    UpdateHover(safeDt, isFlat: false, in dummy, externalWorldHeightSampler, ox, oz);
                    break;
                case ChassisDeformKind.LeggedVat:
                    UpdateLeggedVat(safeDt, isFlat: false, in dummy, externalWorldHeightSampler, ox, oz);
                    break;
            }
        }

        public void Reset()
        {
            _hasResidual = false;
            _telemetry.MaxCompressionMeters = 0f;
            _telemetry.MaxExtensionMeters = 0f;
            _telemetry.MaxAxleAngleDeg = 0f;
            _telemetry.MaxTrackBeltDeformMeters = 0f;

            for (int i = 0; i < _wheelSim.Length; i++)
            {
                ref WheelSim ws = ref _wheelSim[i];
                ref WheelNodes wn = ref _wheelNodes[i];
                ws.Travel = 0f;
                ws.TravelVel = 0f;
                wn.HasWrittenPos = false;
                wn.HasWrittenFender = false;
                wn.HasWrittenLink = false;
                wn.LastLinkTravel = 0f;
                if (wn.Transform != null)
                {
                    Vector3 restPos = ws.RestLocalPos;
                    Quaternion targetRot;
                    if (wn.AppliedCamber != Quaternion.identity)
                    {
                        Quaternion cur = wn.Transform.localRotation;
                        targetRot = Quaternion.Angle(cur, wn.LastWrittenLocalRot) > 0.01f
                            ? cur
                            : Quaternion.Inverse(wn.AppliedCamber) * cur;
                        wn.AppliedCamber = Quaternion.identity;
                        wn.LastWrittenLocalRot = targetRot;
                    }
                    else
                    {
                        targetRot = wn.RestLocalRot;
                        wn.LastWrittenLocalRot = targetRot;
                    }
                    wn.Transform.SetLocalPositionAndRotation(restPos, targetRot);
                    wn.LastWrittenLocalPos = restPos;
                }
                if (wn.Fender != null)
                {
                    Vector3 fRest = ws.FenderRestLocalPos;
                    wn.Fender.localPosition = fRest;
                    wn.LastWrittenFenderPos = fRest;
                }
                if (wn.ControlArm != null)
                {
                    UpdateWheeledLinkRest(ref ws, ref wn);
                }
            }

            for (int i = 0; i < _bogieSim.Length; i++)
            {
                ref BogieSim bs = ref _bogieSim[i];
                ref BogieNodes bn = ref _bogieNodes[i];
                bs.Lift = 0f;
                bs.LiftVel = 0f;
                bs.PitchRad = 0f;
                bs.PitchVel = 0f;
                bn.HasWrittenPose = false;
                if (bn.Transform != null)
                {
                    bn.Transform.SetLocalPositionAndRotation(bs.RestLocalPos, bs.RestLocalRot);
                    bn.LastWrittenLocalPos = bs.RestLocalPos;
                    bn.LastWrittenLocalRot = bs.RestLocalRot;
                }
            }

            for (int i = 0; i < _beltSim.Length; i++)
            {
                ref BeltSim bs = ref _beltSim[i];
                ref BeltNodes bn = ref _beltNodes[i];
                bs.S0 = bs.S1 = bs.S2 = bs.S3 = 0f;
                bs.V0 = bs.V1 = bs.V2 = bs.V3 = 0f;
                if (bn.Renderer != null && bn.HasWrittenMpb)
                {
                    WriteTrackBeltMpb(bn.Renderer, Vector4.zero, bs.DeformParams);
                }
                bn.HasWrittenMpb = false;
                bs.HasWrittenMpb = 0;
                bn.LastWrittenOffsets = Vector4.zero;
            }

            if (_hoverSkirt != null)
            {
                _hoverSim.Lift = 0f;
                _hoverSim.LiftVel = 0f;
                _hoverSim.PitchDeg = 0f;
                _hoverSim.PitchVel = 0f;
                _hoverSim.RollDeg = 0f;
                _hoverSim.RollVel = 0f;
                _hoverHasWritten = false;
                _hoverSkirt.SetLocalPositionAndRotation(_hoverSim.RestPos, _hoverSim.RestRot);
                _hoverSkirt.localScale = _hoverSim.RestScale;
                _hoverLastWrittenPos = _hoverSim.RestPos;
                _hoverLastWrittenRot = _hoverSim.RestRot;
                _hoverLastWrittenScale = _hoverSim.RestScale;
            }

            _leggedSim.FL = _leggedSim.FR = _leggedSim.RL = _leggedSim.RR = 0f;
            _leggedSim.FLVel = _leggedSim.FRVel = _leggedSim.RLVel = _leggedSim.RRVel = 0f;
            if (_leggedRenderer != null && _legHasWrittenMpb)
            {
                WriteLeggedVatMpb(_leggedRenderer, Vector4.zero, Vector4.zero);
            }
            _legHasWrittenMpb = false;
            _leggedSim.HasWrittenMpb = 0;
            _legLastWrittenHeights = Vector4.zero;
        }

        public void Dispose()
        {
            Reset();
            for (int i = 0; i < _ownedLinks.Count; i++)
            {
                GameObject go = _ownedLinks[i];
                if (go == null)
                {
                    continue;
                }
                if (Application.isPlaying)
                {
                    UnityEngine.Object.Destroy(go);
                }
                else
                {
                    UnityEngine.Object.DestroyImmediate(go);
                }
            }
            _ownedLinks.Clear();
            _wheelSim = Array.Empty<WheelSim>();
            _wheelNodes = Array.Empty<WheelNodes>();
            _extWheelGroundY = Array.Empty<float>();
            _sharedWheelParent = null;
            _allWheelsShareParent = false;
            _sharedParentIsRoot = false;
            _wheelParentL2W = Array.Empty<float4x4>();
            _wheelParentToRoot = Array.Empty<float4x4>();
            _beltSim = Array.Empty<BeltSim>();
            _beltNodes = Array.Empty<BeltNodes>();
            _extBeltGroundDeltas = Array.Empty<float4>();
            _bogieSim = Array.Empty<BogieSim>();
            _bogieNodes = Array.Empty<BogieNodes>();
            _hoverSkirt = null;
            _hoverParent = null;
            _hoverSim = default;
            _hoverHasWritten = false;
            _leggedRenderer = null;
            _leggedSim = default;
            _legLastWrittenHeights = Vector4.zero;
            _legHasWrittenMpb = false;
            _modelRoot = null;
            _kind = ChassisDeformKind.None;
            _telemetry = default;
            _hasResidual = false;
        }

        private void BindWheeled(Transform root, bool createAxleLinks)
        {
            s_scanTransforms.Clear();
            root.GetComponentsInChildren(true, s_scanTransforms);
            s_leftWheels.Clear();
            s_fenderScan.Clear();

            Material armMat = null;
            Mesh cylMesh = null;
            if (createAxleLinks)
            {
                cylMesh = GetOrCreateCylinderMesh();
                armMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, ControlArmColor);
            }

            for (int i = 0; i < s_scanTransforms.Count; i++)
            {
                Transform t = s_scanTransforms[i];
                if (t == root || t.parent == null)
                {
                    continue;
                }
                if (ContainsIgnoreCase(t.name, "fender"))
                {
                    s_fenderScan.Add(t);
                }
            }

            for (int i = 0; i < s_scanTransforms.Count; i++)
            {
                Transform t = s_scanTransforms[i];
                if (t == root || t.parent == null)
                {
                    continue;
                }
                string name = t.name;
                if (!StartsWithIgnoreCase(name, "p_wheel_") || ContainsIgnoreCase(name, "fender"))
                {
                    continue;
                }
                float radius = ReadWheelRadius(t, 0.21f);
                Vector3 localPos = t.localPosition;
                float sideSign = localPos.z >= 0f ? 1f : -1f;
                Transform fender = FindMatchingFender(t, name, s_fenderScan);
                var sim = new WheelSim
                {
                    RestLocalPos = localPos,
                    Radius = radius,
                    SideSign = sideSign,
                    JounceMax = WheeledJounceMax,
                    DroopMax = WheeledDroopMax,
                    SideIndex = sideSign >= 0f ? 0 : 1,
                    ParentIsRoot = ReferenceEquals(t.parent, root) ? (byte)1 : (byte)0,
                    HasFender = fender != null ? (byte)1 : (byte)0,
                    FenderRestLocalPos = fender != null ? (float3)fender.localPosition : float3.zero,
                    FenderTravelAxis = (fender != null && fender.parent != null && t.parent != null)
                        ? (float3)fender.parent.InverseTransformDirection(t.parent.up)
                        : new float3(0f, 1f, 0f),
                };
                var nodes = new WheelNodes
                {
                    Transform = t,
                    Parent = t.parent,
                    RestLocalRot = t.localRotation,
                    AppliedCamber = Quaternion.identity,
                    LastWrittenLocalRot = t.localRotation,
                    LastWrittenLocalPos = localPos,
                    Fender = fender,
                    LastWrittenFenderPos = fender != null ? fender.localPosition : Vector3.zero,
                };

                if (createAxleLinks && cylMesh != null)
                {
                    Vector3 wheelInRoot = root.InverseTransformPoint(t.position);
                    float absZ = Mathf.Abs(wheelInRoot.z);
                    sim.InnerHingeLocal = new float3(wheelInRoot.x, wheelInRoot.y - 0.02f, sideSign * Mathf.Min(absZ * 0.36f, 0.25f));
                    sim.HasControlArm = 1;
                    nodes.ControlArm = CreateLinkObject(root, name + "_arm", cylMesh, armMat);
                    _ownedLinks.Add(nodes.ControlArm.gameObject);
                    UpdateWheeledLinkRest(ref sim, ref nodes);
                }

                s_leftWheels.Add(new WheelBindTemp { Sim = sim, Nodes = nodes });
            }

            int count = s_leftWheels.Count;
            _wheelSim = new WheelSim[count];
            _wheelNodes = new WheelNodes[count];
            _extWheelGroundY = count > 0 ? new float[count] : Array.Empty<float>();
            for (int i = 0; i < count; i++)
            {
                _wheelSim[i] = s_leftWheels[i].Sim;
                _wheelNodes[i] = s_leftWheels[i].Nodes;
            }
            CacheWheelParentSharing(root);

            s_leftWheels.Clear();
            s_fenderScan.Clear();
            s_scanTransforms.Clear();
            _telemetry.ActiveElementCount = count;
        }

        private void BindTracked(Transform root)
        {
            s_scanTransforms.Clear();
            root.GetComponentsInChildren(true, s_scanTransforms);
            s_leftWheels.Clear();
            s_rightWheels.Clear();
            s_bogieScan.Clear();
            s_bogiesSimTemp.Clear();
            s_bogiesNodesTemp.Clear();

            BeltSim leftBeltSim = default;
            BeltNodes leftBeltNodes = default;
            BeltSim rightBeltSim = default;
            BeltNodes rightBeltNodes = default;
            bool hasLeftBelt = false;
            bool hasRightBelt = false;
            bool hasDrill = false;

            for (int i = 0; i < s_scanTransforms.Count; i++)
            {
                Transform t = s_scanTransforms[i];
                if (t == root || t.parent == null)
                {
                    continue;
                }
                string name = t.name;
                if (ContainsIgnoreCase(name, "p_drill") || ContainsIgnoreCase(name, "j_drill"))
                {
                    hasDrill = true;
                }
                if (StartsWithIgnoreCase(name, "p_bogie_"))
                {
                    s_bogieScan.Add(t);
                    continue;
                }
                if (StartsWithIgnoreCase(name, "p_track_belt_"))
                {
                    Renderer r = t.GetComponent<Renderer>();
                    MeshFilter mf = t.GetComponent<MeshFilter>();
                    if (r == null || mf == null || mf.sharedMesh == null)
                    {
                        continue;
                    }
                    Bounds b = mf.sharedMesh.bounds;
                    Vector3 posInRoot = root.InverseTransformPoint(t.TransformPoint(b.center));
                    bool isLeft = ClassifyIsLeft(name, posInRoot.z);
                    var bSim = new BeltSim
                    {
                        BottomY = b.min.y,
                        HeightSpan = Mathf.Max(b.size.y, 1e-3f),
                        XMin = b.min.x,
                        XMax = b.max.x,
                        CenterZ = b.center.z,
                        DeformParams = new float4(b.min.y, Mathf.Max(b.size.y, 1e-3f), b.min.x, b.max.x),
                    };
                    var bNodes = new BeltNodes
                    {
                        Renderer = r,
                        Transform = t,
                    };
                    if (isLeft)
                    {
                        leftBeltSim = bSim;
                        leftBeltNodes = bNodes;
                        hasLeftBelt = true;
                    }
                    else
                    {
                        rightBeltSim = bSim;
                        rightBeltNodes = bNodes;
                        hasRightBelt = true;
                    }
                    continue;
                }

                if (!StartsWithIgnoreCase(name, "p_wheel_"))
                {
                    continue;
                }
                if (ContainsIgnoreCase(name, "sprocket") || ContainsIgnoreCase(name, "idler")
                    || ContainsIgnoreCase(name, "fender") || ContainsIgnoreCase(name, "frame"))
                {
                    continue;
                }

                Vector3 wPosInRoot = root.InverseTransformPoint(t.position);
                bool wLeft = ClassifyIsLeft(name, wPosInRoot.z);
                float radius = ReadWheelRadius(t, 0.16f);
                var temp = new WheelBindTemp
                {
                    Sim = new WheelSim
                    {
                        RestLocalPos = t.localPosition,
                        Radius = radius,
                        SideSign = wLeft ? 1f : -1f,
                        SideIndex = wLeft ? 0 : 1,
                        ParentIsRoot = ReferenceEquals(t.parent, root) ? (byte)1 : (byte)0,
                    },
                    Nodes = new WheelNodes
                    {
                        Transform = t,
                        Parent = t.parent,
                        RestLocalRot = t.localRotation,
                        AppliedCamber = Quaternion.identity,
                        LastWrittenLocalRot = t.localRotation,
                        LastWrittenLocalPos = t.localPosition,
                    },
                };
                if (wLeft)
                {
                    s_leftWheels.Add(temp);
                }
                else
                {
                    s_rightWheels.Add(temp);
                }
            }

            SortWheelsByLocalX(s_leftWheels);
            SortWheelsByLocalX(s_rightWheels);

            // 按实测白色侧裙净空严格分档限幅（Burrow / Colossus / 标准履带）
            ComputeTrackedTravelLimits(hasDrill, hasLeftBelt, leftBeltSim.HeightSpan, out float jounceL, out float droopL);
            ComputeTrackedTravelLimits(hasDrill, hasRightBelt, rightBeltSim.HeightSpan, out float jounceR, out float droopR);

            // 将 4 站接地锚定精准对齐首尾负重轮心（钳制在原 mesh.bounds X 范围内），避免带端收口吃掉接地变形幅度
            if (hasLeftBelt)
            {
                AnchorBeltGroundSpan(ref leftBeltSim, leftBeltNodes.Transform, s_leftWheels);
            }
            if (hasRightBelt)
            {
                AnchorBeltGroundSpan(ref rightBeltSim, rightBeltNodes.Transform, s_rightWheels);
            }

            float leftBeltBottomInRootY = hasLeftBelt
                ? root.InverseTransformPoint(leftBeltNodes.Transform.TransformPoint(new Vector3(0.5f * (leftBeltSim.XMin + leftBeltSim.XMax), leftBeltSim.BottomY, leftBeltSim.CenterZ))).y
                : 0f;
            float rightBeltBottomInRootY = hasRightBelt
                ? root.InverseTransformPoint(rightBeltNodes.Transform.TransformPoint(new Vector3(0.5f * (rightBeltSim.XMin + rightBeltSim.XMax), rightBeltSim.BottomY, rightBeltSim.CenterZ))).y
                : 0f;

            int totalWheels = s_leftWheels.Count + s_rightWheels.Count;
            _wheelSim = new WheelSim[totalWheels];
            _wheelNodes = new WheelNodes[totalWheels];
            _extWheelGroundY = totalWheels > 0 ? new float[totalWheels] : Array.Empty<float>();
            int idx = 0;
            for (int i = 0; i < s_leftWheels.Count; i++)
            {
                WheelBindTemp wt = s_leftWheels[i];
                // 负重轮下压着履带带体/齿板（如 tracked_base 轮心 0.152m、轮半径 0.10m、履带底厚 0.052m），必须把静息触地半径补齐到同侧履带底面，杜绝平地虚垂
                float wheelCenterY = root.InverseTransformPoint(wt.Nodes.Transform.position).y;
                float effRadius = Mathf.Clamp(Mathf.Max(wt.Sim.Radius, wheelCenterY - leftBeltBottomInRootY), wt.Sim.Radius, 0.35f);
                wt.Sim.Radius = effRadius;
                wt.Sim.JounceMax = jounceL;
                wt.Sim.DroopMax = droopL;
                _wheelSim[idx] = wt.Sim;
                _wheelNodes[idx] = wt.Nodes;
                idx++;
            }
            for (int i = 0; i < s_rightWheels.Count; i++)
            {
                WheelBindTemp wt = s_rightWheels[i];
                float wheelCenterY = root.InverseTransformPoint(wt.Nodes.Transform.position).y;
                float effRadius = Mathf.Clamp(Mathf.Max(wt.Sim.Radius, wheelCenterY - rightBeltBottomInRootY), wt.Sim.Radius, 0.35f);
                wt.Sim.Radius = effRadius;
                wt.Sim.JounceMax = jounceR;
                wt.Sim.DroopMax = droopR;
                _wheelSim[idx] = wt.Sim;
                _wheelNodes[idx] = wt.Nodes;
                idx++;
            }
            CacheWheelParentSharing(root);

            int beltCount = (hasLeftBelt ? 1 : 0) + (hasRightBelt ? 1 : 0);
            _beltSim = new BeltSim[beltCount];
            _beltNodes = new BeltNodes[beltCount];
            _extBeltGroundDeltas = beltCount > 0 ? new float4[beltCount] : Array.Empty<float4>();
            int bIdx = 0;
            if (hasLeftBelt)
            {
                leftBeltSim.JounceMax = jounceL;
                leftBeltSim.DroopMax = droopL;
                leftBeltSim.WheelStart = 0;
                leftBeltSim.WheelCount = s_leftWheels.Count;
                _beltSim[bIdx] = leftBeltSim;
                _beltNodes[bIdx] = leftBeltNodes;
                bIdx++;
            }
            if (hasRightBelt)
            {
                rightBeltSim.JounceMax = jounceR;
                rightBeltSim.DroopMax = droopR;
                rightBeltSim.WheelStart = s_leftWheels.Count;
                rightBeltSim.WheelCount = s_rightWheels.Count;
                _beltSim[bIdx] = rightBeltSim;
                _beltNodes[bIdx] = rightBeltNodes;
                bIdx++;
            }

            // 绑定独立刚体三角平衡摇臂（p_bogie_rear_l/r、p_bogie_front_l/r），仅对摇臂与圆轮施加纯刚体旋转+平移
            for (int i = 0; i < s_bogieScan.Count; i++)
            {
                Transform bt = s_bogieScan[i];
                Vector3 bPosInRoot = root.InverseTransformPoint(bt.position);
                bool bLeft = ClassifyIsLeft(bt.name, bPosInRoot.z);
                int sideStart = bLeft ? 0 : s_leftWheels.Count;
                int sideCount = bLeft ? s_leftWheels.Count : s_rightWheels.Count;
                if (sideCount <= 0)
                {
                    continue;
                }
                int wStart, wCount;
                if (sideCount >= 2)
                {
                    // 按空间最近 X 质心匹配对应半组负重轮（免疫 FBX 导入 ±X 命名翻转）
                    int half = sideCount / 2;
                    float lowMeanX = 0f;
                    for (int k = 0; k < half; k++)
                    {
                        lowMeanX += _wheelSim[sideStart + k].RestLocalPos.x;
                    }
                    lowMeanX /= half;

                    int highCount = sideCount - half;
                    float highMeanX = 0f;
                    for (int k = half; k < sideCount; k++)
                    {
                        highMeanX += _wheelSim[sideStart + k].RestLocalPos.x;
                    }
                    highMeanX /= highCount;

                    bool pickHigh = Mathf.Abs(bt.localPosition.x - highMeanX) < Mathf.Abs(bt.localPosition.x - lowMeanX);
                    wStart = pickHigh ? (sideStart + half) : sideStart;
                    wCount = pickHigh ? highCount : half;
                }
                else
                {
                    wStart = sideStart;
                    wCount = sideCount;
                }
                for (int k = 0; k < wCount; k++)
                {
                    _wheelSim[wStart + k].OwnedByBogie = 1;
                }
                Quaternion bRot = bt.localRotation;
                s_bogiesSimTemp.Add(new BogieSim
                {
                    RestLocalPos = bt.localPosition,
                    RestLocalRot = new quaternion(bRot.x, bRot.y, bRot.z, bRot.w),
                    WheelStart = wStart,
                    WheelCount = wCount,
                    PivotX = bt.localPosition.x,
                    PivotY = bt.localPosition.y,
                    JounceMax = bLeft ? jounceL : jounceR,
                    DroopMax = bLeft ? droopL : droopR,
                });
                s_bogiesNodesTemp.Add(new BogieNodes
                {
                    Transform = bt,
                    LastWrittenLocalPos = bt.localPosition,
                    LastWrittenLocalRot = bRot,
                });
            }
            _bogieSim = s_bogiesSimTemp.Count > 0 ? s_bogiesSimTemp.ToArray() : Array.Empty<BogieSim>();
            _bogieNodes = s_bogiesNodesTemp.Count > 0 ? s_bogiesNodesTemp.ToArray() : Array.Empty<BogieNodes>();
            s_bogiesSimTemp.Clear();
            s_bogiesNodesTemp.Clear();
            s_bogieScan.Clear();

            s_leftWheels.Clear();
            s_rightWheels.Clear();
            s_scanTransforms.Clear();
            _telemetry.ActiveElementCount = totalWheels + beltCount + _bogieSim.Length;
        }

        private void CacheWheelParentSharing(Transform root)
        {
            int count = _wheelNodes.Length;
            if (count == 0)
            {
                _sharedWheelParent = null;
                _allWheelsShareParent = false;
                _sharedParentIsRoot = false;
                _wheelParentL2W = Array.Empty<float4x4>();
                _wheelParentToRoot = Array.Empty<float4x4>();
                return;
            }

            Transform firstParent = _wheelNodes[0].Parent;
            bool shared = firstParent != null;
            for (int i = 1; i < count && shared; i++)
            {
                if (!ReferenceEquals(_wheelNodes[i].Parent, firstParent))
                {
                    shared = false;
                }
            }

            _allWheelsShareParent = shared;
            _sharedWheelParent = shared ? firstParent : null;
            _sharedParentIsRoot = shared && ReferenceEquals(firstParent, root);
            if (shared)
            {
                _wheelParentL2W = Array.Empty<float4x4>();
                _wheelParentToRoot = Array.Empty<float4x4>();
            }
            else
            {
                _wheelParentL2W = new float4x4[count];
                _wheelParentToRoot = new float4x4[count];
            }
        }

        private void BindHover(Transform root)
        {
            s_scanTransforms.Clear();
            root.GetComponentsInChildren(true, s_scanTransforms);
            for (int i = 0; i < s_scanTransforms.Count; i++)
            {
                Transform t = s_scanTransforms[i];
                if (string.Equals(t.name, "p_hover_skirt", StringComparison.OrdinalIgnoreCase))
                {
                    _hoverSkirt = t;
                    _hoverParent = t.parent;
                    Quaternion r = t.localRotation;
                    _hoverSim = new HoverSim
                    {
                        RestPos = t.localPosition,
                        RestScale = t.localScale,
                        RestRot = new quaternion(r.x, r.y, r.z, r.w),
                        HalfLength = _halfLength,
                        HalfWidth = _halfWidth,
                    };
                    _hoverLastWrittenPos = t.localPosition;
                    _hoverLastWrittenScale = t.localScale;
                    _hoverLastWrittenRot = r;
                    _hoverHasWritten = false;
                    break;
                }
            }
            s_scanTransforms.Clear();
            _telemetry.ActiveElementCount = _hoverSkirt != null ? 1 : 0;
        }

        private unsafe void UpdateWheeled(
            float dt,
            bool isFlat,
            in MicroReliefSurfaceSampler sampler,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            int count = _wheelSim.Length;
            if (count == 0)
            {
                _hasResidual = false;
                _telemetry.MaxCompressionMeters = 0f;
                _telemetry.MaxExtensionMeters = 0f;
                _telemetry.MaxAxleAngleDeg = 0f;
                _telemetry.MaxTrackBeltDeformMeters = 0f;
                return;
            }

            float3 fwdXZ = GetForwardXZ(_modelRoot);
            float4x4 sharedParentL2W = float4x4.identity;
            float4x4 sharedParentToRoot = float4x4.identity;
            byte shareFlag = 0;

            if (_allWheelsShareParent)
            {
                shareFlag = 1;
                if (_sharedWheelParent != null)
                {
                    sharedParentL2W = _sharedWheelParent.localToWorldMatrix;
                    sharedParentToRoot = _sharedParentIsRoot
                        ? float4x4.identity
                        : math.mul((float4x4)_modelRoot.worldToLocalMatrix, sharedParentL2W);
                    for (int i = 0; i < count; i++)
                    {
                        _wheelSim[i].Valid = _wheelNodes[i].Transform != null ? (byte)1 : (byte)0;
                    }
                }
                else
                {
                    for (int i = 0; i < count; i++)
                    {
                        _wheelSim[i].Valid = 0;
                    }
                }
            }
            else
            {
                float4x4 rootW2L = _modelRoot.worldToLocalMatrix;
                for (int i = 0; i < count; i++)
                {
                    ref WheelNodes wn = ref _wheelNodes[i];
                    if (wn.Transform != null && wn.Parent != null)
                    {
                        float4x4 pl2w = wn.Parent.localToWorldMatrix;
                        _wheelParentL2W[i] = pl2w;
                        _wheelParentToRoot[i] = _wheelSim[i].ParentIsRoot != 0 ? float4x4.identity : math.mul(rootW2L, pl2w);
                        _wheelSim[i].Valid = 1;
                    }
                    else
                    {
                        _wheelSim[i].Valid = 0;
                    }
                }
            }

            byte useExt = 0;
            if (extWorldHeight != null && !isFlat)
            {
                useExt = 1;
                SampleWheelGroundHeightsManaged(count, shareFlag != 0, in sharedParentL2W, in fwdXZ, extWorldHeight, ox, oz);
            }

            float maxComp, maxExt, maxAxleDeg;
            byte residual;
            fixed (WheelSim* pWheels = _wheelSim)
            fixed (float4x4* pL2W = _wheelParentL2W)
            fixed (float4x4* pToRoot = _wheelParentToRoot)
            fixed (float* pExtY = _extWheelGroundY)
            {
                ChassisDeformBurstKernel.StepWheeled(
                    dt,
                    isFlat ? (byte)1 : (byte)0,
                    useExt,
                    pExtY,
                    in sampler,
                    in fwdXZ,
                    shareFlag,
                    in sharedParentL2W,
                    in sharedParentToRoot,
                    pWheels,
                    pL2W,
                    pToRoot,
                    count,
                    out maxComp,
                    out maxExt,
                    out maxAxleDeg,
                    out residual);
            }

            for (int i = 0; i < count; i++)
            {
                ref WheelSim ws = ref _wheelSim[i];
                if (ws.Valid == 0)
                {
                    continue;
                }
                ref WheelNodes wn = ref _wheelNodes[i];
                Transform wt = wn.Transform;

                // 非累乘外倾角：检测外部是否已更新轮转，未更新则先剥离上一帧施加的外倾再叠加
                Quaternion cur = wt.localRotation;
                Quaternion baseRot = Quaternion.Angle(cur, wn.LastWrittenLocalRot) > 0.01f
                    ? cur
                    : Quaternion.Inverse(wn.AppliedCamber) * cur;
                Quaternion camber = ws.OutCamberRot;
                Quaternion written = camber * baseRot;
                Vector3 newPos = ws.OutLocalPos;
                wt.SetLocalPositionAndRotation(newPos, written);
                wn.AppliedCamber = camber;
                wn.LastWrittenLocalRot = written;
                wn.LastWrittenLocalPos = newPos;
                wn.HasWrittenPos = true;

                if (wn.Fender != null)
                {
                    Vector3 fPos = ws.OutFenderPos;
                    if (!wn.HasWrittenFender || (fPos - wn.LastWrittenFenderPos).sqrMagnitude > 1e-12f)
                    {
                        wn.Fender.localPosition = fPos;
                        wn.LastWrittenFenderPos = fPos;
                        wn.HasWrittenFender = true;
                    }
                }

                if (wn.ControlArm != null)
                {
                    if (!wn.HasWrittenLink || ws.ParentIsRoot == 0 || math.abs(ws.Travel - wn.LastLinkTravel) > 1e-6f)
                    {
                        wn.ControlArm.SetLocalPositionAndRotation(ws.OutArmPos, ws.OutArmRot);
                        wn.ControlArm.localScale = ws.OutArmScale;
                        wn.LastLinkTravel = ws.Travel;
                        wn.HasWrittenLink = true;
                    }
                }
            }

            _hasResidual = residual != 0;
            _telemetry.MaxCompressionMeters = maxComp;
            _telemetry.MaxExtensionMeters = maxExt;
            _telemetry.MaxAxleAngleDeg = maxAxleDeg;
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private unsafe void UpdateTracked(
            float dt,
            bool isFlat,
            in MicroReliefSurfaceSampler sampler,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            int wheelCount = _wheelSim.Length;
            int bogieCount = _bogieSim.Length;
            int beltCount = _beltSim.Length;

            float3 fwdXZ = GetForwardXZ(_modelRoot);
            float4x4 sharedParentL2W = float4x4.identity;
            byte shareFlag = 0;

            if (_allWheelsShareParent)
            {
                shareFlag = 1;
                if (_sharedWheelParent != null)
                {
                    sharedParentL2W = _sharedWheelParent.localToWorldMatrix;
                    for (int i = 0; i < wheelCount; i++)
                    {
                        _wheelSim[i].Valid = _wheelNodes[i].Transform != null ? (byte)1 : (byte)0;
                    }
                }
                else
                {
                    for (int i = 0; i < wheelCount; i++)
                    {
                        _wheelSim[i].Valid = 0;
                    }
                }
            }
            else
            {
                for (int i = 0; i < wheelCount; i++)
                {
                    ref WheelNodes wn = ref _wheelNodes[i];
                    if (wn.Transform != null && wn.Parent != null)
                    {
                        _wheelParentL2W[i] = wn.Parent.localToWorldMatrix;
                        _wheelSim[i].Valid = 1;
                    }
                    else
                    {
                        _wheelSim[i].Valid = 0;
                    }
                }
            }

            for (int bi = 0; bi < bogieCount; bi++)
            {
                _bogieSim[bi].Valid = _bogieNodes[bi].Transform != null ? (byte)1 : (byte)0;
            }

            for (int bIdx = 0; bIdx < beltCount; bIdx++)
            {
                ref BeltNodes bn = ref _beltNodes[bIdx];
                ref BeltSim bs = ref _beltSim[bIdx];
                if (bn.Renderer != null && bn.Transform != null)
                {
                    bs.Valid = 1;
                    bs.HasWrittenMpb = bn.HasWrittenMpb ? (byte)1 : (byte)0;
                    if (!isFlat)
                    {
                        bs.BeltL2W = bn.Transform.localToWorldMatrix;
                    }
                }
                else
                {
                    bs.Valid = 0;
                }
            }

            byte useExt = 0;
            if (extWorldHeight != null && !isFlat)
            {
                useExt = 1;
                if (wheelCount > 0)
                {
                    SampleWheelGroundHeightsManaged(wheelCount, shareFlag != 0, in sharedParentL2W, in fwdXZ, extWorldHeight, ox, oz);
                }
                if (beltCount > 0)
                {
                    SampleBeltGroundDeltasManaged(beltCount, extWorldHeight, ox, oz);
                }
            }

            float maxComp, maxExt, maxBeltDef;
            byte residual;
            fixed (WheelSim* pWheels = _wheelSim)
            fixed (float4x4* pL2W = _wheelParentL2W)
            fixed (BogieSim* pBogies = _bogieSim)
            fixed (BeltSim* pBelts = _beltSim)
            fixed (float* pExtY = _extWheelGroundY)
            fixed (float4* pExtBelt = _extBeltGroundDeltas)
            {
                ChassisDeformBurstKernel.StepTracked(
                    dt,
                    isFlat ? (byte)1 : (byte)0,
                    useExt,
                    pExtY,
                    pExtBelt,
                    in sampler,
                    in fwdXZ,
                    shareFlag,
                    in sharedParentL2W,
                    pWheels,
                    pL2W,
                    wheelCount,
                    pBogies,
                    bogieCount,
                    pBelts,
                    beltCount,
                    out maxComp,
                    out maxExt,
                    out maxBeltDef,
                    out residual);
            }

            // 每个负重轮仅写入 1 次最终 localPosition（彻底消除摇臂覆盖前的重复写入）
            for (int i = 0; i < wheelCount; i++)
            {
                ref WheelSim ws = ref _wheelSim[i];
                if (ws.Valid == 0)
                {
                    continue;
                }
                ref WheelNodes wn = ref _wheelNodes[i];
                Vector3 newPos = ws.OutLocalPos;
                if (!wn.HasWrittenPos || (newPos - wn.LastWrittenLocalPos).sqrMagnitude > 1e-12f)
                {
                    wn.Transform.localPosition = newPos;
                    wn.LastWrittenLocalPos = newPos;
                    wn.HasWrittenPos = true;
                }
            }

            for (int bi = 0; bi < bogieCount; bi++)
            {
                ref BogieSim bs = ref _bogieSim[bi];
                if (bs.Valid == 0 || bs.WheelCount <= 0)
                {
                    continue;
                }
                ref BogieNodes bn = ref _bogieNodes[bi];
                Vector3 bPos = bs.OutLocalPos;
                Quaternion bRot = bs.OutLocalRot;
                if (!bn.HasWrittenPose
                    || (bPos - bn.LastWrittenLocalPos).sqrMagnitude > 1e-12f
                    || Mathf.Abs(Quaternion.Dot(bRot, bn.LastWrittenLocalRot)) < 0.9999999f)
                {
                    bn.Transform.SetLocalPositionAndRotation(bPos, bRot);
                    bn.LastWrittenLocalPos = bPos;
                    bn.LastWrittenLocalRot = bRot;
                    bn.HasWrittenPose = true;
                }
            }

            for (int bIdx = 0; bIdx < beltCount; bIdx++)
            {
                ref BeltSim bs = ref _beltSim[bIdx];
                if (bs.Valid == 0)
                {
                    continue;
                }
                ref BeltNodes bn = ref _beltNodes[bIdx];
                if (bs.OutClearedMpb != 0)
                {
                    WriteTrackBeltMpb(bn.Renderer, Vector4.zero, bs.DeformParams);
                    bn.HasWrittenMpb = false;
                    bs.HasWrittenMpb = 0;
                    bn.LastWrittenOffsets = Vector4.zero;
                }
                else if (bs.OutShouldWriteMpb != 0)
                {
                    Vector4 offsets = bs.OutOffsets;
                    if (!bn.HasWrittenMpb || (offsets - bn.LastWrittenOffsets).sqrMagnitude > 1e-10f)
                    {
                        WriteTrackBeltMpb(bn.Renderer, offsets, bs.DeformParams);
                        bn.HasWrittenMpb = true;
                        bs.HasWrittenMpb = 1;
                        bn.LastWrittenOffsets = offsets;
                    }
                }
            }

            _hasResidual = residual != 0;
            _telemetry.MaxCompressionMeters = maxComp;
            _telemetry.MaxExtensionMeters = maxExt;
            _telemetry.MaxAxleAngleDeg = 0f;
            _telemetry.MaxTrackBeltDeformMeters = maxBeltDef;
        }

        private void UpdateHover(
            float dt,
            bool isFlat,
            in MicroReliefSurfaceSampler sampler,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            if (_hoverSkirt == null || _hoverParent == null)
            {
                _hasResidual = false;
                return;
            }

            float4x4 hoverParentL2W = isFlat ? float4x4.identity : (float4x4)_hoverParent.localToWorldMatrix;
            byte useExt = 0;
            float4 extQuad = float4.zero;
            if (extWorldHeight != null && !isFlat)
            {
                useExt = 1;
                float lx = _hoverSim.HalfLength * 0.72f;
                float lz = _hoverSim.HalfWidth * 0.72f;
                float3 restWorld = math.transform(hoverParentL2W, _hoverSim.RestPos);
                float3 dx = hoverParentL2W.c0.xyz * lx;
                float3 dz = hoverParentL2W.c2.xyz * lz;
                float3 fwdPt = restWorld + dx;
                float3 rearPt = restWorld - dx;
                float3 leftPt = restWorld + dz;
                float3 rightPt = restWorld - dz;
                extQuad = new float4(
                    extWorldHeight(fwdPt.x + ox, fwdPt.z + oz) - fwdPt.y,
                    extWorldHeight(rearPt.x + ox, rearPt.z + oz) - rearPt.y,
                    extWorldHeight(leftPt.x + ox, leftPt.z + oz) - leftPt.y,
                    extWorldHeight(rightPt.x + ox, rightPt.z + oz) - rightPt.y);
            }

            ChassisDeformBurstKernel.StepHover(dt, isFlat ? (byte)1 : (byte)0, useExt, in extQuad, in sampler, in hoverParentL2W, ref _hoverSim);

            Vector3 pos = _hoverSim.OutPos;
            Vector3 scale = _hoverSim.OutScale;
            Quaternion rot = _hoverSim.OutRot;
            if (_hoverSim.OutSettledReset != 0
                || !_hoverHasWritten
                || (pos - _hoverLastWrittenPos).sqrMagnitude > 1e-12f
                || (scale - _hoverLastWrittenScale).sqrMagnitude > 1e-12f
                || Mathf.Abs(Quaternion.Dot(rot, _hoverLastWrittenRot)) < 0.9999999f)
            {
                _hoverSkirt.SetLocalPositionAndRotation(pos, rot);
                _hoverSkirt.localScale = scale;
                _hoverLastWrittenPos = pos;
                _hoverLastWrittenScale = scale;
                _hoverLastWrittenRot = rot;
                _hoverHasWritten = _hoverSim.OutSettledReset == 0;
            }

            _hasResidual = _hoverSim.OutResidual != 0;
            _telemetry.MaxCompressionMeters = _hoverSim.OutMaxComp;
            _telemetry.MaxExtensionMeters = 0f;
            _telemetry.MaxAxleAngleDeg = _hoverSim.OutMaxAxleDeg;
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private void UpdateLeggedVat(
            float dt,
            bool isFlat,
            in MicroReliefSurfaceSampler sampler,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            if (_leggedRenderer == null)
            {
                _hasResidual = false;
                return;
            }

            _leggedSim.HasWrittenMpb = _legHasWrittenMpb ? (byte)1 : (byte)0;
            float4x4 rootL2W = isFlat ? float4x4.identity : (float4x4)_modelRoot.localToWorldMatrix;
            byte useExt = 0;
            float4 extQuad = float4.zero;
            if (extWorldHeight != null && !isFlat)
            {
                useExt = 1;
                float lx = _leggedSim.HalfLength * 0.72f;
                float lz = _leggedSim.HalfWidth * 0.72f;
                float3 origin = rootL2W.c3.xyz;
                float3 dx = rootL2W.c0.xyz * lx;
                float3 dz = rootL2W.c2.xyz * lz;
                float3 pFL = origin + dx + dz;
                float3 pFR = origin + dx - dz;
                float3 pRL = origin - dx + dz;
                float3 pRR = origin - dx - dz;
                extQuad = new float4(
                    extWorldHeight(pFL.x + ox, pFL.z + oz) - pFL.y,
                    extWorldHeight(pFR.x + ox, pFR.z + oz) - pFR.y,
                    extWorldHeight(pRL.x + ox, pRL.z + oz) - pRL.y,
                    extWorldHeight(pRR.x + ox, pRR.z + oz) - pRR.y);
            }

            ChassisDeformBurstKernel.StepLeggedVat(dt, isFlat ? (byte)1 : (byte)0, useExt, in extQuad, in sampler, in rootL2W, ref _leggedSim);

            if (_leggedSim.OutAction == 2)
            {
                WriteLeggedVatMpb(_leggedRenderer, Vector4.zero, Vector4.zero);
                _legHasWrittenMpb = false;
                _leggedSim.HasWrittenMpb = 0;
                _legLastWrittenHeights = Vector4.zero;
            }
            else if (_leggedSim.OutAction == 1)
            {
                Vector4 heights = _leggedSim.OutHeights;
                if (!_legHasWrittenMpb || (heights - _legLastWrittenHeights).sqrMagnitude > 1e-10f)
                {
                    WriteLeggedVatMpb(_leggedRenderer, heights, _leggedSim.OutConformParams);
                    _legHasWrittenMpb = true;
                    _leggedSim.HasWrittenMpb = 1;
                    _legLastWrittenHeights = heights;
                }
            }

            _hasResidual = _leggedSim.OutResidual != 0;
            _telemetry.MaxCompressionMeters = _leggedSim.OutMaxComp;
            _telemetry.MaxExtensionMeters = _leggedSim.OutMaxExt;
            _telemetry.MaxAxleAngleDeg = 0f;
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private void SampleWheelGroundHeightsManaged(
            int count,
            bool allShareParent,
            in float4x4 sharedParentL2W,
            in float3 fwdXZ,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            float3 sharedUp = allShareParent ? math.normalizesafe(sharedParentL2W.c1.xyz, new float3(0f, 1f, 0f)) : float3.zero;
            for (int i = 0; i < count; i++)
            {
                ref WheelSim w = ref _wheelSim[i];
                if (w.Valid == 0)
                {
                    _extWheelGroundY[i] = 0f;
                    continue;
                }
                float4x4 pL2W = allShareParent ? sharedParentL2W : _wheelParentL2W[i];
                float3 parentUp = allShareParent ? sharedUp : math.normalizesafe(pL2W.c1.xyz, new float3(0f, 1f, 0f));
                float3 restCenterWorld = math.transform(pL2W, w.RestLocalPos);
                float3 restContactWorld = restCenterWorld - parentUp * w.Radius;
                float span = w.Radius * 0.45f;
                float2 baseXZ = restContactWorld.xz;
                float2 stepXZ = fwdXZ.xz * span;

                float h0 = extWorldHeight(baseXZ.x + ox, baseXZ.y + oz);
                float hF = extWorldHeight(baseXZ.x + stepXZ.x + ox, baseXZ.y + stepXZ.y + oz);
                float hR = extWorldHeight(baseXZ.x - stepXZ.x + ox, baseXZ.y - stepXZ.y + oz);
                _extWheelGroundY[i] = math.max(h0, math.max(hF, hR));
            }
        }

        private void SampleBeltGroundDeltasManaged(
            int beltCount,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            for (int bIdx = 0; bIdx < beltCount; bIdx++)
            {
                ref BeltSim b = ref _beltSim[bIdx];
                if (b.Valid == 0)
                {
                    _extBeltGroundDeltas[bIdx] = float4.zero;
                    continue;
                }
                float beltUpY = math.max(math.normalizesafe(b.BeltL2W.c1.xyz, new float3(0f, 1f, 0f)).y, 0.5f);
                float3 origin = math.transform(b.BeltL2W, new float3(0f, b.BottomY, b.CenterZ));
                float3 axisX = b.BeltL2W.c0.xyz;
                _extBeltGroundDeltas[bIdx] = new float4(
                    SampleBeltStationRawDeltaManaged(in b, origin, axisX, 0f, beltUpY, extWorldHeight, ox, oz),
                    SampleBeltStationRawDeltaManaged(in b, origin, axisX, 1f / 3f, beltUpY, extWorldHeight, ox, oz),
                    SampleBeltStationRawDeltaManaged(in b, origin, axisX, 2f / 3f, beltUpY, extWorldHeight, ox, oz),
                    SampleBeltStationRawDeltaManaged(in b, origin, axisX, 1f, beltUpY, extWorldHeight, ox, oz));
            }
        }

        private static float SampleBeltStationRawDeltaManaged(
            in BeltSim b,
            float3 origin,
            float3 axisX,
            float u,
            float beltUpY,
            Func<float, float, float> extWorldHeight,
            float ox,
            float oz)
        {
            float halfSpan = (b.XMax - b.XMin) * 0.08f;
            float xLocal = math.lerp(b.XMin, b.XMax, u);
            float xA = math.max(b.XMin, xLocal - halfSpan);
            float xB = math.min(b.XMax, xLocal + halfSpan);

            float3 p0 = origin + axisX * xLocal;
            float3 pA = origin + axisX * xA;
            float3 pB = origin + axisX * xB;

            float d0 = (extWorldHeight(p0.x + ox, p0.z + oz) - p0.y) / beltUpY;
            float dA = (extWorldHeight(pA.x + ox, pA.z + oz) - pA.y) / beltUpY;
            float dB = (extWorldHeight(pB.x + ox, pB.z + oz) - pB.y) / beltUpY;

            float dPeak = math.max(d0, math.max(dA, dB));
            float dTrough = math.min(d0, math.min(dA, dB));
            if (d0 < -0.015f)
            {
                return math.min(d0, 0.5f * (d0 + dTrough));
            }
            if (dPeak > 0.015f)
            {
                return dPeak;
            }
            return d0;
        }

        private void UpdateWheeledLinkRest(ref WheelSim ws, ref WheelNodes wn)
        {
            if (_modelRoot == null || wn.ControlArm == null || wn.Transform == null)
            {
                return;
            }
            float3 hubInRoot;
            if (ws.ParentIsRoot != 0 || wn.Parent == null)
            {
                hubInRoot = ws.RestLocalPos;
            }
            else
            {
                float4x4 parentToRoot = math.mul((float4x4)_modelRoot.worldToLocalMatrix, (float4x4)wn.Parent.localToWorldMatrix);
                hubInRoot = math.transform(parentToRoot, ws.RestLocalPos);
            }
            ChassisDeformBurstKernel.ComputeControlArm(ws.InnerHingeLocal, hubInRoot, 0.042f, out float3 pos, out quaternion rot, out float3 scale, out _);
            wn.ControlArm.SetLocalPositionAndRotation(pos, rot);
            wn.ControlArm.localScale = scale;
        }

        private static Transform CreateLinkObject(Transform parent, string name, Mesh mesh, Material mat)
        {
            var go = new GameObject(name);
            go.hideFlags = HideFlags.DontSave;
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go.transform;
        }

        private static Mesh GetOrCreateCylinderMesh()
        {
            if (s_sharedCylinderMesh != null)
            {
                return s_sharedCylinderMesh;
            }
            GameObject temp = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Mesh src = temp.GetComponent<MeshFilter>().sharedMesh;
            // Primitive cylinder is height 2, radius 0.5 -> normalize to unit height 1 for direct len scaling
            Vector3[] verts = src.vertices;
            for (int i = 0; i < verts.Length; i++)
            {
                verts[i].y *= 0.5f;
            }
            var mesh = new Mesh
            {
                name = "ChassisDeformLink_CylinderUnit",
                hideFlags = HideFlags.DontSave,
                vertices = verts,
                normals = src.normals,
                uv = src.uv,
                triangles = src.triangles,
            };
            mesh.RecalculateBounds();
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(temp);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(temp);
            }
            s_sharedCylinderMesh = mesh;
            return mesh;
        }

        private static void WriteTrackBeltMpb(Renderer r, Vector4 offsets, Vector4 deformParams)
        {
            r.GetPropertyBlock(s_mpb);
            s_mpb.SetVector(PresentationMaterials.TrackDeformOffsetPropId, offsets);
            s_mpb.SetVector(PresentationMaterials.TrackDeformParamsPropId, deformParams);
            r.SetPropertyBlock(s_mpb);
        }

        private static void WriteLeggedVatMpb(Renderer r, Vector4 heights, Vector4 conformParams)
        {
            r.GetPropertyBlock(s_mpb);
            s_mpb.SetVector(PresentationMaterials.FootConformHeightsPropId, heights);
            s_mpb.SetVector(PresentationMaterials.FootConformParamsPropId, conformParams);
            r.SetPropertyBlock(s_mpb);
        }

        private static float3 GetForwardXZ(Transform root)
        {
            Vector3 fwd = root.right; // 游戏车体 prefab 统一约定：+X 车头、+Y 上、+Z 左
            fwd.y = 0f;
            float sq = fwd.sqrMagnitude;
            if (sq > 1e-6f)
            {
                float inv = 1f / Mathf.Sqrt(sq);
                return new float3(fwd.x * inv, 0f, fwd.z * inv);
            }
            return new float3(1f, 0f, 0f);
        }

        private static float ReadWheelRadius(Transform wheel, float fallback)
        {
            MeshFilter mf = wheel.GetComponent<MeshFilter>();
            if (mf == null || mf.sharedMesh == null)
            {
                return fallback;
            }
            Bounds b = mf.sharedMesh.bounds;
            float r = Mathf.Max(b.extents.x, b.extents.y);
            return r > 0.02f ? r : fallback;
        }

        private static bool ClassifyIsLeft(string name, float localZInRoot)
        {
            if (EndsWithIgnoreCase(name, "_l") || ContainsIgnoreCase(name, "_fl") || ContainsIgnoreCase(name, "_rl"))
            {
                return true;
            }
            if (EndsWithIgnoreCase(name, "_r") || ContainsIgnoreCase(name, "_fr") || ContainsIgnoreCase(name, "_rr"))
            {
                return false;
            }
            return localZInRoot >= 0f;
        }

        private static void SortWheelsByLocalX(List<WheelBindTemp> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                WheelBindTemp key = list[i];
                float kx = key.Sim.RestLocalPos.x;
                int j = i - 1;
                while (j >= 0 && list[j].Sim.RestLocalPos.x > kx)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = key;
            }
        }

        private static void ComputeTrackedTravelLimits(bool hasDrill, bool hasBelt, float heightSpan, out float jounce, out float droop)
        {
            if (hasDrill)
            {
                jounce = TrackedBurrowJounce;
                droop = TrackedBurrowDroop;
                return;
            }
            if (hasBelt && heightSpan >= 0.54f)
            {
                jounce = TrackedColossusJounce;
                droop = TrackedColossusDroop;
                return;
            }
            jounce = TrackedStandardJounce;
            droop = TrackedStandardDroop;
        }

        private static void AnchorBeltGroundSpan(ref BeltSim belt, Transform beltTransform, List<WheelBindTemp> sortedWheels)
        {
            float rawMin = belt.XMin;
            float rawMax = belt.XMax;
            if (sortedWheels.Count >= 2 && beltTransform != null)
            {
                float xFirst = beltTransform.InverseTransformPoint(sortedWheels[0].Nodes.Transform.position).x;
                float xLast = beltTransform.InverseTransformPoint(sortedWheels[sortedWheels.Count - 1].Nodes.Transform.position).x;
                float lo = Mathf.Clamp(Mathf.Min(xFirst, xLast), rawMin, rawMax);
                float hi = Mathf.Clamp(Mathf.Max(xFirst, xLast), rawMin, rawMax);
                if (hi - lo > 0.10f)
                {
                    belt.XMin = lo;
                    belt.XMax = hi;
                    belt.DeformParams = new float4(belt.BottomY, belt.HeightSpan, belt.XMin, belt.XMax);
                    return;
                }
            }
            belt.XMin = Mathf.Lerp(rawMin, rawMax, 0.16f);
            belt.XMax = Mathf.Lerp(rawMin, rawMax, 0.84f);
            belt.DeformParams = new float4(belt.BottomY, belt.HeightSpan, belt.XMin, belt.XMax);
        }

        private static Transform FindMatchingFender(Transform wheel, string wheelName, List<Transform> fenders)
        {
            if (fenders.Count == 0)
            {
                return null;
            }
            string suffix = GetCornerSuffix(wheelName);
            if (suffix != null)
            {
                for (int i = 0; i < fenders.Count; i++)
                {
                    Transform f = fenders[i];
                    if (f != null && EndsWithIgnoreCase(f.name, suffix))
                    {
                        fenders[i] = null;
                        return f;
                    }
                }
            }
            Vector3 wp = wheel.position;
            int bestIdx = -1;
            float bestDistSq = 0.25f * 0.25f;
            for (int i = 0; i < fenders.Count; i++)
            {
                Transform f = fenders[i];
                if (f == null)
                {
                    continue;
                }
                Vector3 fp = f.position;
                float dx = fp.x - wp.x;
                float dz = fp.z - wp.z;
                float dSq = dx * dx + dz * dz;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestIdx = i;
                }
            }
            if (bestIdx >= 0)
            {
                Transform chosen = fenders[bestIdx];
                fenders[bestIdx] = null;
                return chosen;
            }
            return null;
        }

        private static string GetCornerSuffix(string name)
        {
            if (EndsWithIgnoreCase(name, "_fl")) return "_fl";
            if (EndsWithIgnoreCase(name, "_fr")) return "_fr";
            if (EndsWithIgnoreCase(name, "_rl")) return "_rl";
            if (EndsWithIgnoreCase(name, "_rr")) return "_rr";
            return null;
        }

        private static bool StartsWithIgnoreCase(string s, string prefix)
        {
            return s != null && s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool EndsWithIgnoreCase(string s, string suffix)
        {
            return s != null && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ContainsIgnoreCase(string s, string sub)
        {
            return s != null && s.IndexOf(sub, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    /// <summary>
    /// <see cref="ChassisDeformationRig"/> 的纯值类型 Burst 数学内核（仅接收 unmanaged <see cref="MicroReliefSurfaceSampler"/>，0 GC、零 Native 泄漏）。
    /// </summary>
    [BurstCompile]
    internal static unsafe class ChassisDeformBurstKernel
    {
        private const float WheeledMaxCamberDeg = 6.5f;
        private const float MaxBogiePitchRad = 15f * (math.PI / 180f);
        private const float OmegaCompress = 38f;
        private const float OmegaRebound = 22f;
        private const float OmegaBeltCompress = 32f;
        private const float OmegaBeltRebound = 20f;
        private const float HoverMaxLift = 0.16f;
        private const float HoverMinScaleY = 0.70f;
        private const float HoverMaxScaleXZ = 1.04f;
        private const float HoverMaxTiltDeg = 10f;
        private const float LeggedMaxTravel = 0.17f;
        private const float LeggedBodySafeY = 0.42f;
        private const float SettleEps = 1e-4f;
        private const float Rad2Deg = 180f / math.PI;

        [BurstCompile(CompileSynchronously = true)]
        public static void StepWheeled(
            float dt,
            byte isFlatByte,
            byte useExternalHeights,
            float* extWheelGroundY,
            in MicroReliefSurfaceSampler sampler,
            in float3 fwdXZ,
            byte allShareParent,
            in float4x4 sharedParentL2W,
            in float4x4 sharedParentToRoot,
            ChassisDeformationRig.WheelSim* wheels,
            float4x4* perWheelL2W,
            float4x4* perWheelToRoot,
            int wheelCount,
            out float maxComp,
            out float maxExt,
            out float maxAxleDeg,
            out byte residualByte)
        {
            maxComp = 0f;
            maxExt = 0f;
            maxAxleDeg = 0f;
            bool residual = false;
            bool isFlat = isFlatByte != 0;

            float3 sharedUp = float3.zero;
            float sharedUpY = 1f;
            if (!isFlat && allShareParent != 0)
            {
                sharedUp = math.normalizesafe(sharedParentL2W.c1.xyz, new float3(0f, 1f, 0f));
                sharedUpY = math.max(sharedUp.y, 0.5f);
            }

            for (int i = 0; i < wheelCount; i++)
            {
                ChassisDeformationRig.WheelSim w = wheels[i];
                if (w.Valid == 0)
                {
                    continue;
                }

                float target = 0f;
                if (!isFlat)
                {
                    float4x4 pL2W = allShareParent != 0 ? sharedParentL2W : perWheelL2W[i];
                    float3 parentUp = allShareParent != 0
                        ? sharedUp
                        : math.normalizesafe(pL2W.c1.xyz, new float3(0f, 1f, 0f));
                    float parentUpY = allShareParent != 0 ? sharedUpY : math.max(parentUp.y, 0.5f);
                    float3 restCenterWorld = math.transform(pL2W, w.RestLocalPos);
                    float3 restContactWorld = restCenterWorld - parentUp * w.Radius;

                    float hGround;
                    if (useExternalHeights != 0)
                    {
                        hGround = extWheelGroundY[i];
                    }
                    else
                    {
                        float span = w.Radius * 0.45f;
                        float2 baseXZ = restContactWorld.xz;
                        float2 stepXZ = fwdXZ.xz * span;

                        float h0 = sampler.SampleHeight(baseXZ);
                        float hF = sampler.SampleHeight(baseXZ + stepXZ);
                        float hR = sampler.SampleHeight(baseXZ - stepXZ);
                        hGround = math.max(h0, math.max(hF, hR));
                    }

                    target = math.clamp((hGround - restContactWorld.y) / parentUpY, -w.DroopMax, w.JounceMax);
                }

                float omega = target > w.Travel ? OmegaCompress : OmegaRebound;
                if (dt > 0f)
                {
                    Spring(ref w.Travel, ref w.TravelVel, target, omega, dt);
                }
                else
                {
                    w.Travel = target;
                    w.TravelVel = 0f;
                }
                w.Travel = math.clamp(w.Travel, -w.DroopMax, w.JounceMax);

                if (isFlat && math.abs(w.Travel) < SettleEps && math.abs(w.TravelVel) < SettleEps)
                {
                    w.Travel = 0f;
                    w.TravelVel = 0f;
                }
                else if (math.abs(w.Travel) >= SettleEps || math.abs(w.TravelVel) >= SettleEps)
                {
                    residual = true;
                }

                float3 newLocalPos = w.RestLocalPos + new float3(0f, w.Travel, 0f);
                w.OutLocalPos = newLocalPos;
                if (w.HasFender != 0)
                {
                    w.OutFenderPos = w.FenderRestLocalPos + w.FenderTravelAxis * w.Travel;
                }

                float normTravel = w.Travel / math.max(w.JounceMax, 0.05f);
                float camberDeg = -w.SideSign * math.clamp(normTravel, -1.2f, 1.0f) * WheeledMaxCamberDeg;
                w.OutCamberRot = quaternion.RotateX(math.radians(camberDeg));

                if (w.HasControlArm != 0)
                {
                    float3 hubInRoot = w.ParentIsRoot != 0
                        ? newLocalPos
                        : math.transform(allShareParent != 0 ? sharedParentToRoot : perWheelToRoot[i], newLocalPos);
                    ComputeControlArm(w.InnerHingeLocal, hubInRoot, 0.042f, out w.OutArmPos, out w.OutArmRot, out w.OutArmScale, out w.OutAxleDeg);
                    if (w.OutAxleDeg > maxAxleDeg)
                    {
                        maxAxleDeg = w.OutAxleDeg;
                    }
                }

                if (w.Travel > maxComp)
                {
                    maxComp = w.Travel;
                }
                else if (-w.Travel > maxExt)
                {
                    maxExt = -w.Travel;
                }

                wheels[i] = w;
            }

            residualByte = residual ? (byte)1 : (byte)0;
        }

        [BurstCompile(CompileSynchronously = true)]
        public static void StepTracked(
            float dt,
            byte isFlatByte,
            byte useExternalHeights,
            float* extWheelGroundY,
            float4* extBeltRawDeltas,
            in MicroReliefSurfaceSampler sampler,
            in float3 fwdXZ,
            byte allShareParent,
            in float4x4 sharedParentL2W,
            ChassisDeformationRig.WheelSim* wheels,
            float4x4* perWheelL2W,
            int wheelCount,
            ChassisDeformationRig.BogieSim* bogies,
            int bogieCount,
            ChassisDeformationRig.BeltSim* belts,
            int beltCount,
            out float maxComp,
            out float maxExt,
            out float maxBeltDef,
            out byte residualByte)
        {
            maxComp = 0f;
            maxExt = 0f;
            maxBeltDef = 0f;
            bool residual = false;
            bool isFlat = isFlatByte != 0;

            float3 sharedUp = float3.zero;
            float sharedUpY = 1f;
            if (!isFlat && allShareParent != 0)
            {
                sharedUp = math.normalizesafe(sharedParentL2W.c1.xyz, new float3(0f, 1f, 0f));
                sharedUpY = math.max(sharedUp.y, 0.5f);
            }

            for (int i = 0; i < wheelCount; i++)
            {
                ChassisDeformationRig.WheelSim w = wheels[i];
                if (w.Valid == 0)
                {
                    continue;
                }

                float target = 0f;
                if (!isFlat)
                {
                    float4x4 pL2W = allShareParent != 0 ? sharedParentL2W : perWheelL2W[i];
                    float3 parentUp = allShareParent != 0
                        ? sharedUp
                        : math.normalizesafe(pL2W.c1.xyz, new float3(0f, 1f, 0f));
                    float parentUpY = allShareParent != 0 ? sharedUpY : math.max(parentUp.y, 0.5f);
                    float3 restCenterWorld = math.transform(pL2W, w.RestLocalPos);
                    float3 restContactWorld = restCenterWorld - parentUp * w.Radius;

                    float hGround;
                    if (useExternalHeights != 0)
                    {
                        hGround = extWheelGroundY[i];
                    }
                    else
                    {
                        float span = w.Radius * 0.45f;
                        float2 baseXZ = restContactWorld.xz;
                        float2 stepXZ = fwdXZ.xz * span;

                        float h0 = sampler.SampleHeight(baseXZ);
                        float hF = sampler.SampleHeight(baseXZ + stepXZ);
                        float hR = sampler.SampleHeight(baseXZ - stepXZ);
                        hGround = math.max(h0, math.max(hF, hR));
                    }
                    target = math.clamp((hGround - restContactWorld.y) / parentUpY, -w.DroopMax, w.JounceMax);
                }

                float omega = target > w.Travel ? OmegaCompress : OmegaRebound;
                if (dt > 0f)
                {
                    Spring(ref w.Travel, ref w.TravelVel, target, omega, dt);
                }
                else
                {
                    w.Travel = target;
                    w.TravelVel = 0f;
                }
                w.Travel = math.clamp(w.Travel, -w.DroopMax, w.JounceMax);

                if (isFlat && math.abs(w.Travel) < SettleEps && math.abs(w.TravelVel) < SettleEps)
                {
                    w.Travel = 0f;
                    w.TravelVel = 0f;
                }
                else if (math.abs(w.Travel) >= SettleEps || math.abs(w.TravelVel) >= SettleEps)
                {
                    residual = true;
                }

                w.OutLocalPos = w.RestLocalPos + new float3(0f, w.Travel, 0f);
                if (w.Travel > maxComp)
                {
                    maxComp = w.Travel;
                }
                else if (-w.Travel > maxExt)
                {
                    maxExt = -w.Travel;
                }

                wheels[i] = w;
            }

            // 存在独立刚体平衡摇臂（p_bogie_*）时：基于同组负重轮位移拟合刚体 Lift + Pitch，并将摇臂与正圆轮子同步刚体旋转平移
            if (bogieCount > 0)
            {
                for (int bi = 0; bi < bogieCount; bi++)
                {
                    ChassisDeformationRig.BogieSim bg = bogies[bi];
                    if (bg.Valid == 0 || bg.WheelCount <= 0)
                    {
                        continue;
                    }
                    int start = bg.WheelStart;
                    int count = bg.WheelCount;
                    float sumD = 0f;
                    for (int k = 0; k < count; k++)
                    {
                        sumD += wheels[start + k].Travel;
                    }
                    float targetLift = sumD / count;
                    float targetPitch = 0f;
                    if (!isFlat && count >= 2)
                    {
                        float dFirst = wheels[start].Travel;
                        float dLast = wheels[start + count - 1].Travel;
                        float xFirst = wheels[start].RestLocalPos.x;
                        float xLast = wheels[start + count - 1].RestLocalPos.x;
                        targetPitch = math.clamp(
                            math.atan2(dLast - dFirst, math.max(xLast - xFirst, 0.1f)),
                            -MaxBogiePitchRad,
                            MaxBogiePitchRad);

                        // 校验两端轮位严格落在 [-DroopMax, +JounceMax] 净空内，超限同步收敛倾角与垂移
                        float rx0 = xFirst - bg.PivotX;
                        float rx1 = xLast - bg.PivotX;
                        float maxArmX = math.max(math.abs(rx0), math.abs(rx1));
                        if (maxArmX > 1e-4f)
                        {
                            float halfBudget = 0.5f * (bg.JounceMax + bg.DroopMax);
                            float sinP = math.sin(targetPitch);
                            float dy0 = targetLift + rx0 * sinP;
                            float dy1 = targetLift + rx1 * sinP;
                            if (dy0 > bg.JounceMax || dy0 < -bg.DroopMax || dy1 > bg.JounceMax || dy1 < -bg.DroopMax)
                            {
                                float maxAllowedSin = math.clamp(
                                    math.min(bg.JounceMax - targetLift, targetLift + bg.DroopMax) / maxArmX,
                                    0f,
                                    math.min(halfBudget / maxArmX, 1f));
                                if (maxAllowedSin < math.abs(sinP))
                                {
                                    targetPitch = (targetPitch >= 0f ? 1f : -1f) * math.asin(maxAllowedSin);
                                }
                                sinP = math.sin(targetPitch);
                                float loLift = -bg.DroopMax - math.min(rx0 * sinP, rx1 * sinP);
                                float hiLift = bg.JounceMax - math.max(rx0 * sinP, rx1 * sinP);
                                targetLift = loLift <= hiLift ? math.clamp(targetLift, loLift, hiLift) : 0f;
                            }
                        }
                    }

                    if (isFlat)
                    {
                        targetLift = 0f;
                        targetPitch = 0f;
                    }

                    if (dt > 0f)
                    {
                        float omegaLift = targetLift > bg.Lift ? OmegaCompress : OmegaRebound;
                        Spring(ref bg.Lift, ref bg.LiftVel, targetLift, omegaLift, dt);
                        Spring(ref bg.PitchRad, ref bg.PitchVel, targetPitch, 30f, dt);
                    }
                    else
                    {
                        bg.Lift = targetLift;
                        bg.PitchRad = targetPitch;
                        bg.LiftVel = 0f;
                        bg.PitchVel = 0f;
                    }
                    bg.PitchRad = math.clamp(bg.PitchRad, -MaxBogiePitchRad, MaxBogiePitchRad);
                    bg.Lift = math.clamp(bg.Lift, -bg.DroopMax, bg.JounceMax);

                    if (isFlat && math.abs(bg.Lift) < SettleEps && math.abs(bg.LiftVel) < SettleEps
                        && math.abs(bg.PitchRad) < SettleEps && math.abs(bg.PitchVel) < SettleEps)
                    {
                        bg.Lift = 0f;
                        bg.LiftVel = 0f;
                        bg.PitchRad = 0f;
                        bg.PitchVel = 0f;
                    }
                    else if (math.abs(bg.Lift) >= SettleEps || math.abs(bg.PitchRad) >= SettleEps)
                    {
                        residual = true;
                    }

                    bg.OutLocalPos = bg.RestLocalPos + new float3(0f, bg.Lift, 0f);
                    bg.OutLocalRot = math.mul(quaternion.RotateZ(bg.PitchRad), bg.RestLocalRot);

                    math.sincos(bg.PitchRad, out float sinA, out float cosA);
                    for (int k = 0; k < count; k++)
                    {
                        ChassisDeformationRig.WheelSim w = wheels[start + k];
                        if (w.Valid == 0)
                        {
                            continue;
                        }
                        float3 rel = w.RestLocalPos - bg.RestLocalPos;
                        float3 moved = bg.RestLocalPos + new float3(
                            rel.x * cosA - rel.y * sinA,
                            rel.x * sinA + rel.y * cosA + bg.Lift,
                            rel.z);
                        w.OutLocalPos = moved;
                        w.Travel = moved.y - w.RestLocalPos.y;
                        wheels[start + k] = w;
                    }

                    bogies[bi] = bg;
                }

                // 以刚体摇臂驱动后的最终圆轮位重算遥测峰值
                maxComp = 0f;
                maxExt = 0f;
                for (int i = 0; i < wheelCount; i++)
                {
                    float tr = wheels[i].Travel;
                    if (tr > maxComp)
                    {
                        maxComp = tr;
                    }
                    else if (-tr > maxExt)
                    {
                        maxExt = -tr;
                    }
                }
            }

            for (int bIdx = 0; bIdx < beltCount; bIdx++)
            {
                ChassisDeformationRig.BeltSim b = belts[bIdx];
                if (b.Valid == 0)
                {
                    continue;
                }

                float t0 = 0f, t1 = 0f, t2 = 0f, t3 = 0f;
                if (!isFlat)
                {
                    if (useExternalHeights != 0)
                    {
                        float4 raw = extBeltRawDeltas[bIdx];
                        t0 = BlendBeltStationRawDelta(in b, raw.x, 0f, wheels);
                        t1 = BlendBeltStationRawDelta(in b, raw.y, 1f / 3f, wheels);
                        t2 = BlendBeltStationRawDelta(in b, raw.z, 2f / 3f, wheels);
                        t3 = BlendBeltStationRawDelta(in b, raw.w, 1f, wheels);
                    }
                    else
                    {
                        float beltUpY = math.max(math.normalizesafe(b.BeltL2W.c1.xyz, new float3(0f, 1f, 0f)).y, 0.5f);
                        float3 origin = math.transform(b.BeltL2W, new float3(0f, b.BottomY, b.CenterZ));
                        float3 axisX = b.BeltL2W.c0.xyz;
                        t0 = ComputeBeltStationTarget(in b, origin, axisX, 0f, beltUpY, wheels, in sampler);
                        t1 = ComputeBeltStationTarget(in b, origin, axisX, 1f / 3f, beltUpY, wheels, in sampler);
                        t2 = ComputeBeltStationTarget(in b, origin, axisX, 2f / 3f, beltUpY, wheels, in sampler);
                        t3 = ComputeBeltStationTarget(in b, origin, axisX, 1f, beltUpY, wheels, in sampler);
                    }
                }

                StepBeltStation(ref b.S0, ref b.V0, t0, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S1, ref b.V1, t1, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S2, ref b.V2, t2, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S3, ref b.V3, t3, dt, b.JounceMax, b.DroopMax);

                // 钢链相邻站限差，避免相邻站反相拉断履带块
                float maxAdjDiff = math.clamp((b.XMax - b.XMin) * 0.36f / 3f, 0.095f, 0.145f);
                LimitAdjacentStationDelta(ref b.S0, ref b.S1, maxAdjDiff, b.DroopMax, b.JounceMax);
                LimitAdjacentStationDelta(ref b.S1, ref b.S2, maxAdjDiff, b.DroopMax, b.JounceMax);
                LimitAdjacentStationDelta(ref b.S2, ref b.S3, maxAdjDiff, b.DroopMax, b.JounceMax);

                float peak = math.max(
                    math.max(math.abs(b.S0), math.abs(b.S1)),
                    math.max(math.abs(b.S2), math.abs(b.S3)));
                if (peak > maxBeltDef)
                {
                    maxBeltDef = peak;
                }

                b.OutShouldWriteMpb = 0;
                b.OutClearedMpb = 0;

                if (isFlat && peak < SettleEps
                    && math.abs(b.V0) < SettleEps && math.abs(b.V1) < SettleEps
                    && math.abs(b.V2) < SettleEps && math.abs(b.V3) < SettleEps)
                {
                    b.S0 = b.S1 = b.S2 = b.S3 = 0f;
                    b.V0 = b.V1 = b.V2 = b.V3 = 0f;
                    b.OutOffsets = float4.zero;
                    if (b.HasWrittenMpb != 0)
                    {
                        b.OutClearedMpb = 1;
                    }
                }
                else
                {
                    residual = true;
                    b.OutOffsets = new float4(b.S0, b.S1, b.S2, b.S3);
                    b.OutShouldWriteMpb = 1;
                }

                belts[bIdx] = b;
            }

            residualByte = residual ? (byte)1 : (byte)0;
        }

        [BurstCompile(CompileSynchronously = true)]
        public static void StepHover(
            float dt,
            byte isFlatByte,
            byte useExternalHeights,
            in float4 extHoverDeltas,
            in MicroReliefSurfaceSampler sampler,
            in float4x4 hoverParentL2W,
            ref ChassisDeformationRig.HoverSim h)
        {
            bool isFlat = isFlatByte != 0;
            float targetLift = 0f;
            float targetPitchDeg = 0f;
            float targetRollDeg = 0f;

            if (!isFlat)
            {
                float lx = h.HalfLength * 0.72f;
                float lz = h.HalfWidth * 0.72f;
                float dF, dR, dL, dRi;
                if (useExternalHeights != 0)
                {
                    dF = extHoverDeltas.x;
                    dR = extHoverDeltas.y;
                    dL = extHoverDeltas.z;
                    dRi = extHoverDeltas.w;
                }
                else
                {
                    float3 restWorld = math.transform(hoverParentL2W, h.RestPos);
                    float3 dx = hoverParentL2W.c0.xyz * lx;
                    float3 dz = hoverParentL2W.c2.xyz * lz;
                    float3 fwdPt = restWorld + dx;
                    float3 rearPt = restWorld - dx;
                    float3 leftPt = restWorld + dz;
                    float3 rightPt = restWorld - dz;

                    dF = sampler.SampleHeight(fwdPt.xz) - fwdPt.y;
                    dR = sampler.SampleHeight(rearPt.xz) - rearPt.y;
                    dL = sampler.SampleHeight(leftPt.xz) - leftPt.y;
                    dRi = sampler.SampleHeight(rightPt.xz) - rightPt.y;
                }

                float maxPush = math.max(0f, math.max(math.max(dF, dR), math.max(dL, dRi)));
                targetLift = math.clamp(maxPush, 0f, HoverMaxLift);
                // 模型轴向：+X 前、+Y 上、+Z 左；Unity 左手系下前高抬头绕 +Z 正旋，左高左抬绕 -X 负旋
                targetPitchDeg = math.clamp(math.atan2(dF - dR, 2f * lx) * Rad2Deg, -HoverMaxTiltDeg, HoverMaxTiltDeg);
                targetRollDeg = math.clamp(-math.atan2(dL - dRi, 2f * lz) * Rad2Deg, -HoverMaxTiltDeg, HoverMaxTiltDeg);
            }

            if (dt > 0f)
            {
                Spring(ref h.Lift, ref h.LiftVel, targetLift, targetLift > h.Lift ? 34f : 20f, dt);
                Spring(ref h.PitchDeg, ref h.PitchVel, targetPitchDeg, 26f, dt);
                Spring(ref h.RollDeg, ref h.RollVel, targetRollDeg, 26f, dt);
            }
            else
            {
                h.Lift = targetLift;
                h.PitchDeg = targetPitchDeg;
                h.RollDeg = targetRollDeg;
                h.LiftVel = h.PitchVel = h.RollVel = 0f;
            }

            if (isFlat && math.abs(h.Lift) < SettleEps && math.abs(h.PitchDeg) < 0.02f && math.abs(h.RollDeg) < 0.02f)
            {
                h.Lift = h.PitchDeg = h.RollDeg = 0f;
                h.LiftVel = h.PitchVel = h.RollVel = 0f;
                h.OutPos = h.RestPos;
                h.OutScale = h.RestScale;
                h.OutRot = h.RestRot;
                h.OutSettledReset = 1;
                h.OutResidual = 0;
                h.OutMaxComp = 0f;
                h.OutMaxAxleDeg = 0f;
                return;
            }

            float ratio = math.saturate(h.Lift / HoverMaxLift);
            float scaleY = math.lerp(1f, HoverMinScaleY, ratio);
            float scaleXZ = math.lerp(1f, HoverMaxScaleXZ, ratio);
            h.OutPos = h.RestPos + new float3(0f, h.Lift, 0f);
            h.OutScale = new float3(h.RestScale.x * scaleXZ, h.RestScale.y * scaleY, h.RestScale.z * scaleXZ);
            quaternion tilt = math.mul(quaternion.RotateX(math.radians(h.RollDeg)), quaternion.RotateZ(math.radians(h.PitchDeg)));
            h.OutRot = math.mul(tilt, h.RestRot);
            h.OutSettledReset = 0;
            h.OutResidual = 1;
            h.OutMaxComp = h.Lift;
            h.OutMaxAxleDeg = math.max(math.abs(h.PitchDeg), math.abs(h.RollDeg));
        }

        [BurstCompile(CompileSynchronously = true)]
        public static void StepLeggedVat(
            float dt,
            byte isFlatByte,
            byte useExternalHeights,
            in float4 extLeggedDeltas,
            in MicroReliefSurfaceSampler sampler,
            in float4x4 modelRootL2W,
            ref ChassisDeformationRig.LeggedSim l)
        {
            bool isFlat = isFlatByte != 0;
            float tFL = 0f, tFR = 0f, tRL = 0f, tRR = 0f;
            if (!isFlat)
            {
                if (useExternalHeights != 0)
                {
                    tFL = math.clamp(extLeggedDeltas.x, -LeggedMaxTravel, LeggedMaxTravel);
                    tFR = math.clamp(extLeggedDeltas.y, -LeggedMaxTravel, LeggedMaxTravel);
                    tRL = math.clamp(extLeggedDeltas.z, -LeggedMaxTravel, LeggedMaxTravel);
                    tRR = math.clamp(extLeggedDeltas.w, -LeggedMaxTravel, LeggedMaxTravel);
                }
                else
                {
                    float lx = l.HalfLength * 0.72f;
                    float lz = l.HalfWidth * 0.72f;
                    float3 origin = modelRootL2W.c3.xyz;
                    float3 dx = modelRootL2W.c0.xyz * lx;
                    float3 dz = modelRootL2W.c2.xyz * lz;
                    float3 pFL = origin + dx + dz;
                    float3 pFR = origin + dx - dz;
                    float3 pRL = origin - dx + dz;
                    float3 pRR = origin - dx - dz;

                    tFL = math.clamp(sampler.SampleHeight(pFL.xz) - pFL.y, -LeggedMaxTravel, LeggedMaxTravel);
                    tFR = math.clamp(sampler.SampleHeight(pFR.xz) - pFR.y, -LeggedMaxTravel, LeggedMaxTravel);
                    tRL = math.clamp(sampler.SampleHeight(pRL.xz) - pRL.y, -LeggedMaxTravel, LeggedMaxTravel);
                    tRR = math.clamp(sampler.SampleHeight(pRR.xz) - pRR.y, -LeggedMaxTravel, LeggedMaxTravel);
                }
            }

            StepFootStation(ref l.FL, ref l.FLVel, tFL, dt);
            StepFootStation(ref l.FR, ref l.FRVel, tFR, dt);
            StepFootStation(ref l.RL, ref l.RLVel, tRL, dt);
            StepFootStation(ref l.RR, ref l.RRVel, tRR, dt);

            float maxComp = math.max(0f, math.max(math.max(l.FL, l.FR), math.max(l.RL, l.RR)));
            float maxExt = math.max(0f, math.max(math.max(-l.FL, -l.FR), math.max(-l.RL, -l.RR)));

            if (isFlat && maxComp < SettleEps && maxExt < SettleEps
                && math.abs(l.FLVel) < SettleEps && math.abs(l.FRVel) < SettleEps
                && math.abs(l.RLVel) < SettleEps && math.abs(l.RRVel) < SettleEps)
            {
                l.FL = l.FR = l.RL = l.RR = 0f;
                l.FLVel = l.FRVel = l.RLVel = l.RRVel = 0f;
                l.OutHeights = float4.zero;
                l.OutConformParams = float4.zero;
                l.OutAction = l.HasWrittenMpb != 0 ? (byte)2 : (byte)0;
                l.OutResidual = 0;
                l.OutMaxComp = 0f;
                l.OutMaxExt = 0f;
                return;
            }

            l.OutHeights = new float4(l.FL, l.FR, l.RL, l.RR);
            l.OutConformParams = new float4(l.HalfLength, l.HalfWidth, LeggedBodySafeY, LeggedMaxTravel);
            l.OutAction = 1;
            l.OutResidual = 1;
            l.OutMaxComp = maxComp;
            l.OutMaxExt = maxExt;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ComputeControlArm(
            float3 a,
            float3 b,
            float diameter,
            out float3 pos,
            out quaternion rot,
            out float3 scale,
            out float axleDeg)
        {
            float3 delta = b - a;
            float lenSq = math.lengthsq(delta);
            if (lenSq < 1e-8f)
            {
                pos = a;
                rot = quaternion.identity;
                scale = float3.zero;
            }
            else
            {
                float len = math.sqrt(lenSq);
                float3 dir = delta / len;
                pos = 0.5f * (a + b);
                if (dir.y > 0.999999f)
                {
                    rot = quaternion.identity;
                }
                else if (dir.y < -0.999999f)
                {
                    rot = quaternion.RotateX(math.PI);
                }
                else
                {
                    rot = math.normalize(new quaternion(dir.z, 0f, -dir.x, 1f + dir.y));
                }
                scale = new float3(diameter, len, diameter);
            }

            float horiz = math.sqrt(delta.x * delta.x + delta.z * delta.z);
            axleDeg = horiz > 1e-4f ? math.abs(math.atan2(delta.y, horiz) * Rad2Deg) : 0f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ComputeBeltStationTarget(
            in ChassisDeformationRig.BeltSim b,
            float3 origin,
            float3 axisX,
            float u,
            float beltUpY,
            ChassisDeformationRig.WheelSim* wheels,
            in MicroReliefSurfaceSampler sampler)
        {
            // 缩紧小窗到 8% 接地跨度：兼顾防漏采与防邻近石头削峰填沟
            float halfSpan = (b.XMax - b.XMin) * 0.08f;
            float xLocal = math.lerp(b.XMin, b.XMax, u);
            float xA = math.max(b.XMin, xLocal - halfSpan);
            float xB = math.min(b.XMax, xLocal + halfSpan);

            float3 p0 = origin + axisX * xLocal;
            float3 pA = origin + axisX * xA;
            float3 pB = origin + axisX * xB;

            float d0 = (sampler.SampleHeight(p0.xz) - p0.y) / beltUpY;
            float dA = (sampler.SampleHeight(pA.xz) - pA.y) / beltUpY;
            float dB = (sampler.SampleHeight(pB.xz) - pB.y) / beltUpY;

            float dPeak = math.max(d0, math.max(dA, dB));
            float dTrough = math.min(d0, math.min(dA, dB));
            float rawDelta;
            if (d0 < -0.015f)
            {
                rawDelta = math.min(d0, 0.5f * (d0 + dTrough));
            }
            else if (dPeak > 0.015f)
            {
                rawDelta = dPeak;
            }
            else
            {
                rawDelta = d0;
            }
            return BlendBeltStationRawDelta(in b, rawDelta, u, wheels);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float BlendBeltStationRawDelta(
            in ChassisDeformationRig.BeltSim b,
            float rawDelta,
            float u,
            ChassisDeformationRig.WheelSim* wheels)
        {
            float groundDelta = math.clamp(rawDelta, -b.DroopMax, b.JounceMax);
            if (b.WheelCount <= 0)
            {
                return groundDelta;
            }

            float wheelTravel = SampleSideWheelTravel(wheels, b.WheelStart, b.WheelCount, u);
            float blended = rawDelta >= 0f
                ? math.lerp(wheelTravel, math.max(wheelTravel, groundDelta), 0.85f)
                : math.lerp(wheelTravel, groundDelta, 0.70f);
            return math.clamp(blended, -b.DroopMax, b.JounceMax);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float SampleSideWheelTravel(ChassisDeformationRig.WheelSim* wheels, int start, int count, float u)
        {
            if (count == 1)
            {
                return wheels[start].Travel;
            }
            float pos = math.saturate(u) * (count - 1);
            int idx0 = math.min((int)math.floor(pos), count - 2);
            float frac = pos - idx0;
            return math.lerp(wheels[start + idx0].Travel, wheels[start + idx0 + 1].Travel, frac);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LimitAdjacentStationDelta(ref float a, ref float b, float maxDiff, float droopMax, float jounceMax)
        {
            float diff = b - a;
            if (math.abs(diff) <= maxDiff)
            {
                return;
            }
            float excess = math.abs(diff) - maxDiff;
            float adjust = 0.5f * excess * (diff >= 0f ? 1f : -1f);
            a = math.clamp(a + adjust, -droopMax, jounceMax);
            b = math.clamp(b - adjust, -droopMax, jounceMax);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StepBeltStation(ref float x, ref float v, float target, float dt, float jounceMax, float droopMax)
        {
            float omega = target > x ? OmegaBeltCompress : OmegaBeltRebound;
            if (dt > 0f)
            {
                Spring(ref x, ref v, target, omega, dt);
            }
            else
            {
                x = target;
                v = 0f;
            }
            x = math.clamp(x, -droopMax, jounceMax);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StepFootStation(ref float x, ref float v, float target, float dt)
        {
            float omega = target > x ? 34f : 24f;
            if (dt > 0f)
            {
                Spring(ref x, ref v, target, omega, dt);
            }
            else
            {
                x = target;
                v = 0f;
            }
            x = math.clamp(x, -LeggedMaxTravel, LeggedMaxTravel);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Spring(ref float x, ref float v, float target, float omega, float dt)
        {
            float y = x - target;
            float e = math.exp(-omega * dt);
            float c = v + omega * y;
            x = target + (y + c * dt) * e;
            v = (v - omega * c * dt) * e;
        }
    }
}
