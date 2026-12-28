// M3 / 独立底盘悬挂与地表柔顺形变驱动器（轮式独立随动+可见连杆 / 履带负重轮+带面MPB波纹 / 气垫压缩 / 步足VAT接地合规）
using System;
using System.Collections.Generic;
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
        private const float WheeledJounceMax = 0.18f;
        private const float WheeledDroopMax = 0.18f;
        private const float WheeledMaxCamberDeg = 7.5f;
        private const float TrackedFallbackJounce = 0.155f;
        private const float TrackedFallbackDroop = 0.140f;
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

        private static readonly MaterialPropertyBlock s_mpb = new MaterialPropertyBlock();
        private static readonly Color ControlArmColor = new Color(0.36f, 0.39f, 0.44f, 1f);
        private static readonly Color ShockRodColor = new Color(0.84f, 0.87f, 0.90f, 1f);

        private static Mesh s_sharedCylinderMesh;

        private struct WheelElement
        {
            public Transform Transform;
            public Transform Parent;
            public Vector3 RestLocalPos;
            public Quaternion RestLocalRot;
            public Quaternion AppliedCamber;
            public Quaternion LastWrittenLocalRot;
            public float Radius;
            public float SideSign;
            public float JounceMax;
            public float DroopMax;
            public float Travel;
            public float TravelVel;
            public int SideIndex;
            public Transform ControlArm;
            public Transform ShockAbsorber;
            public Vector3 InnerHingeLocal;
            public Vector3 UpperShockLocal;
            public Transform Fender;
            public Vector3 FenderRestLocalPos;
            public Vector3 FenderTravelAxis;
        }

        private struct TrackBeltSide
        {
            public Renderer Renderer;
            public Transform Transform;
            public Renderer ShellRenderer;
            public Vector4 ShellDeformParams;
            public float BottomY;
            public float HeightSpan;
            public float XMin;
            public float XMax;
            public float CenterZ;
            public Vector4 DeformParams;
            public float JounceMax;
            public float DroopMax;
            public int WheelStart;
            public int WheelCount;
            public float S0, S1, S2, S3;
            public float V0, V1, V2, V3;
            public bool HasWrittenMpb;
        }

        private Transform _modelRoot;
        private ChassisDeformKind _kind;
        private ChassisDeformTelemetry _telemetry;
        private float _halfLength = 1.0f;
        private float _halfWidth = 0.75f;
        private bool _hasResidual;

        // Wheeled & Tracked 共用
        private WheelElement[] _wheels = Array.Empty<WheelElement>();
        private readonly List<GameObject> _ownedLinks = new List<GameObject>(8);

        // Tracked
        private TrackBeltSide[] _belts = Array.Empty<TrackBeltSide>();

        // Hover
        private Transform _hoverSkirt;
        private Transform _hoverParent;
        private Vector3 _hoverRestPos;
        private Vector3 _hoverRestScale;
        private Quaternion _hoverRestRot;
        private float _hoverLift, _hoverLiftVel;
        private float _hoverPitchDeg, _hoverPitchVel;
        private float _hoverRollDeg, _hoverRollVel;

        // LeggedVat
        private Renderer _leggedRenderer;
        private float _legFL, _legFR, _legRL, _legRR;
        private float _legFLVel, _legFRVel, _legRLVel, _legRRVel;
        private bool _legHasWrittenMpb;

        // 绑定阶段复用缓冲（不在 Update 中分配）
        private static readonly List<Transform> s_scanTransforms = new List<Transform>(64);
        private static readonly List<Transform> s_fenderScan = new List<Transform>(8);
        private static readonly List<WheelElement> s_leftWheels = new List<WheelElement>(8);
        private static readonly List<WheelElement> s_rightWheels = new List<WheelElement>(8);

        public ChassisDeformKind Kind => _kind;
        public ChassisDeformTelemetry Telemetry => _telemetry;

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
                    _legFL = _legFR = _legRL = _legRR = 0f;
                    _legFLVel = _legFRVel = _legRLVel = _legRRVel = 0f;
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
                    UpdateWheeled(safeDt, isFlat, in sampler);
                    break;
                case ChassisDeformKind.Tracked:
                    UpdateTracked(safeDt, isFlat, in sampler);
                    break;
                case ChassisDeformKind.Hover:
                    UpdateHover(safeDt, isFlat, in sampler);
                    break;
                case ChassisDeformKind.LeggedVat:
                    UpdateLeggedVat(safeDt, isFlat, in sampler);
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

            for (int i = 0; i < _wheels.Length; i++)
            {
                ref WheelElement w = ref _wheels[i];
                w.Travel = 0f;
                w.TravelVel = 0f;
                if (w.Transform != null)
                {
                    w.Transform.localPosition = w.RestLocalPos;
                    if (w.AppliedCamber != Quaternion.identity)
                    {
                        Quaternion cur = w.Transform.localRotation;
                        Quaternion baseRot = Quaternion.Angle(cur, w.LastWrittenLocalRot) > 0.01f
                            ? cur
                            : Quaternion.Inverse(w.AppliedCamber) * cur;
                        w.Transform.localRotation = baseRot;
                        w.AppliedCamber = Quaternion.identity;
                        w.LastWrittenLocalRot = baseRot;
                    }
                    else
                    {
                        w.Transform.localRotation = w.RestLocalRot;
                        w.LastWrittenLocalRot = w.RestLocalRot;
                    }
                }
                if (w.Fender != null)
                {
                    w.Fender.localPosition = w.FenderRestLocalPos;
                }
                if (w.ControlArm != null || w.ShockAbsorber != null)
                {
                    UpdateWheeledLinkTransforms(ref w);
                }
            }

            for (int i = 0; i < _belts.Length; i++)
            {
                ref TrackBeltSide b = ref _belts[i];
                b.S0 = b.S1 = b.S2 = b.S3 = 0f;
                b.V0 = b.V1 = b.V2 = b.V3 = 0f;
                if (b.Renderer != null && b.HasWrittenMpb)
                {
                    WriteTrackBeltMpb(b.Renderer, Vector4.zero, b.DeformParams);
                    if (b.ShellRenderer != null)
                    {
                        WriteTrackBeltMpb(b.ShellRenderer, Vector4.zero, b.ShellDeformParams);
                    }
                    b.HasWrittenMpb = false;
                }
            }

            if (_hoverSkirt != null)
            {
                _hoverLift = 0f;
                _hoverLiftVel = 0f;
                _hoverPitchDeg = 0f;
                _hoverPitchVel = 0f;
                _hoverRollDeg = 0f;
                _hoverRollVel = 0f;
                _hoverSkirt.localPosition = _hoverRestPos;
                _hoverSkirt.localScale = _hoverRestScale;
                _hoverSkirt.localRotation = _hoverRestRot;
            }

            _legFL = _legFR = _legRL = _legRR = 0f;
            _legFLVel = _legFRVel = _legRLVel = _legRRVel = 0f;
            if (_leggedRenderer != null && _legHasWrittenMpb)
            {
                WriteLeggedVatMpb(_leggedRenderer, Vector4.zero, Vector4.zero);
                _legHasWrittenMpb = false;
            }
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
            _wheels = Array.Empty<WheelElement>();
            _belts = Array.Empty<TrackBeltSide>();
            _hoverSkirt = null;
            _hoverParent = null;
            _leggedRenderer = null;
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
            Material shockMat = null;
            Mesh cylMesh = null;
            if (createAxleLinks)
            {
                cylMesh = GetOrCreateCylinderMesh();
                armMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, ControlArmColor);
                shockMat = PresentationMaterials.Get(PresentationMaterialUse.Lit, ShockRodColor);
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
                var elem = new WheelElement
                {
                    Transform = t,
                    Parent = t.parent,
                    RestLocalPos = localPos,
                    RestLocalRot = t.localRotation,
                    AppliedCamber = Quaternion.identity,
                    LastWrittenLocalRot = t.localRotation,
                    Radius = radius,
                    SideSign = sideSign,
                    JounceMax = WheeledJounceMax,
                    DroopMax = WheeledDroopMax,
                    SideIndex = sideSign >= 0f ? 0 : 1,
                    Fender = fender,
                    FenderRestLocalPos = fender != null ? fender.localPosition : Vector3.zero,
                    FenderTravelAxis = (fender != null && fender.parent != null && t.parent != null)
                        ? fender.parent.InverseTransformDirection(t.parent.up)
                        : Vector3.up,
                };

                if (createAxleLinks && cylMesh != null)
                {
                    Vector3 wheelInRoot = root.InverseTransformPoint(t.position);
                    float absZ = Mathf.Abs(wheelInRoot.z);
                    elem.InnerHingeLocal = new Vector3(wheelInRoot.x, wheelInRoot.y - 0.02f, sideSign * Mathf.Min(absZ * 0.42f, 0.28f));
                    elem.UpperShockLocal = new Vector3(wheelInRoot.x, wheelInRoot.y + 0.26f, sideSign * Mathf.Min(absZ * 0.64f, 0.43f));
                    elem.ControlArm = CreateLinkObject(root, name + "_arm", cylMesh, armMat);
                    elem.ShockAbsorber = CreateLinkObject(root, name + "_shock", cylMesh, shockMat);
                    _ownedLinks.Add(elem.ControlArm.gameObject);
                    _ownedLinks.Add(elem.ShockAbsorber.gameObject);
                    UpdateWheeledLinkTransforms(ref elem);
                }

                s_leftWheels.Add(elem);
            }

            _wheels = s_leftWheels.ToArray();
            s_leftWheels.Clear();
            s_fenderScan.Clear();
            s_scanTransforms.Clear();
            _telemetry.ActiveElementCount = _wheels.Length;
        }

        private void BindTracked(Transform root)
        {
            s_scanTransforms.Clear();
            root.GetComponentsInChildren(true, s_scanTransforms);
            s_leftWheels.Clear();
            s_rightWheels.Clear();

            TrackBeltSide leftBelt = default;
            TrackBeltSide rightBelt = default;
            Renderer leftShell = null;
            Renderer rightShell = null;
            bool hasLeftBelt = false;
            bool hasRightBelt = false;

            for (int i = 0; i < s_scanTransforms.Count; i++)
            {
                Transform t = s_scanTransforms[i];
                if (t == root || t.parent == null)
                {
                    continue;
                }
                string name = t.name;
                if (StartsWithIgnoreCase(name, "p_track_shell_"))
                {
                    Renderer sr = t.GetComponent<Renderer>();
                    if (sr != null && sr.sharedMaterial != null && sr.sharedMaterial.HasProperty(PresentationMaterials.TrackDeformOffsetPropId))
                    {
                        Vector3 sPosInRoot = root.InverseTransformPoint(t.position);
                        if (ClassifyIsLeft(name, sPosInRoot.z))
                        {
                            leftShell = sr;
                        }
                        else
                        {
                            rightShell = sr;
                        }
                    }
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
                    var belt = new TrackBeltSide
                    {
                        Renderer = r,
                        Transform = t,
                        BottomY = b.min.y,
                        HeightSpan = Mathf.Max(b.size.y, 1e-3f),
                        XMin = b.min.x,
                        XMax = b.max.x,
                        CenterZ = b.center.z,
                        DeformParams = new Vector4(b.min.y, Mathf.Max(b.size.y, 1e-3f), b.min.x, b.max.x),
                    };
                    if (isLeft)
                    {
                        leftBelt = belt;
                        hasLeftBelt = true;
                    }
                    else
                    {
                        rightBelt = belt;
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
                var elem = new WheelElement
                {
                    Transform = t,
                    Parent = t.parent,
                    RestLocalPos = t.localPosition,
                    RestLocalRot = t.localRotation,
                    AppliedCamber = Quaternion.identity,
                    LastWrittenLocalRot = t.localRotation,
                    Radius = radius,
                    SideSign = wLeft ? 1f : -1f,
                    SideIndex = wLeft ? 0 : 1,
                };
                if (wLeft)
                {
                    s_leftWheels.Add(elem);
                }
                else
                {
                    s_rightWheels.Add(elem);
                }
            }

            SortWheelsByLocalX(s_leftWheels);
            SortWheelsByLocalX(s_rightWheels);

            // 按同侧履带高度自适应净空上限（巨像级 vs 中型履带），防穿透上链
            ComputeTrackedTravelLimits(hasLeftBelt, leftBelt.HeightSpan, out float jounceL, out float droopL);
            ComputeTrackedTravelLimits(hasRightBelt, rightBelt.HeightSpan, out float jounceR, out float droopR);

            // 将 4 站接地锚定精准对齐首尾负重轮心（钳制在原 mesh.bounds X 范围内），避免带端收口吃掉接地变形幅度
            if (hasLeftBelt)
            {
                AnchorBeltGroundSpan(ref leftBelt, s_leftWheels);
                if (leftShell != null)
                {
                    leftBelt.ShellRenderer = leftShell;
                    leftBelt.ShellDeformParams = new Vector4(leftBelt.BottomY + 0.22f, 0.30f, leftBelt.XMin, leftBelt.XMax);
                }
            }
            if (hasRightBelt)
            {
                AnchorBeltGroundSpan(ref rightBelt, s_rightWheels);
                if (rightShell != null)
                {
                    rightBelt.ShellRenderer = rightShell;
                    rightBelt.ShellDeformParams = new Vector4(rightBelt.BottomY + 0.22f, 0.30f, rightBelt.XMin, rightBelt.XMax);
                }
            }

            float leftBeltBottomInRootY = hasLeftBelt
                ? root.InverseTransformPoint(leftBelt.Transform.TransformPoint(new Vector3(0.5f * (leftBelt.XMin + leftBelt.XMax), leftBelt.BottomY, leftBelt.CenterZ))).y
                : 0f;
            float rightBeltBottomInRootY = hasRightBelt
                ? root.InverseTransformPoint(rightBelt.Transform.TransformPoint(new Vector3(0.5f * (rightBelt.XMin + rightBelt.XMax), rightBelt.BottomY, rightBelt.CenterZ))).y
                : 0f;

            int totalWheels = s_leftWheels.Count + s_rightWheels.Count;
            _wheels = new WheelElement[totalWheels];
            int idx = 0;
            for (int i = 0; i < s_leftWheels.Count; i++)
            {
                WheelElement w = s_leftWheels[i];
                // 负重轮下压着履带带体/齿板（如 tracked_base 轮心 0.152m、轮半径 0.10m、履带底厚 0.052m），必须把静息触地半径补齐到同侧履带底面，杜绝平地虚垂
                float wheelCenterY = root.InverseTransformPoint(w.Transform.position).y;
                float effRadius = Mathf.Clamp(Mathf.Max(w.Radius, wheelCenterY - leftBeltBottomInRootY), w.Radius, 0.35f);
                w.Radius = effRadius;
                w.JounceMax = jounceL;
                w.DroopMax = droopL;
                _wheels[idx++] = w;
            }
            for (int i = 0; i < s_rightWheels.Count; i++)
            {
                WheelElement w = s_rightWheels[i];
                float wheelCenterY = root.InverseTransformPoint(w.Transform.position).y;
                float effRadius = Mathf.Clamp(Mathf.Max(w.Radius, wheelCenterY - rightBeltBottomInRootY), w.Radius, 0.35f);
                w.Radius = effRadius;
                w.JounceMax = jounceR;
                w.DroopMax = droopR;
                _wheels[idx++] = w;
            }

            int beltCount = (hasLeftBelt ? 1 : 0) + (hasRightBelt ? 1 : 0);
            _belts = new TrackBeltSide[beltCount];
            int bIdx = 0;
            if (hasLeftBelt)
            {
                leftBelt.JounceMax = jounceL;
                leftBelt.DroopMax = droopL;
                leftBelt.WheelStart = 0;
                leftBelt.WheelCount = s_leftWheels.Count;
                _belts[bIdx++] = leftBelt;
            }
            if (hasRightBelt)
            {
                rightBelt.JounceMax = jounceR;
                rightBelt.DroopMax = droopR;
                rightBelt.WheelStart = s_leftWheels.Count;
                rightBelt.WheelCount = s_rightWheels.Count;
                _belts[bIdx++] = rightBelt;
            }

            s_leftWheels.Clear();
            s_rightWheels.Clear();
            s_scanTransforms.Clear();
            _telemetry.ActiveElementCount = totalWheels + beltCount;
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
                    _hoverRestPos = t.localPosition;
                    _hoverRestScale = t.localScale;
                    _hoverRestRot = t.localRotation;
                    break;
                }
            }
            s_scanTransforms.Clear();
            _hoverLift = _hoverLiftVel = 0f;
            _hoverPitchDeg = _hoverPitchVel = 0f;
            _hoverRollDeg = _hoverRollVel = 0f;
            _telemetry.ActiveElementCount = _hoverSkirt != null ? 1 : 0;
        }

        private void UpdateWheeled(float dt, bool isFlat, in MicroReliefSurfaceSampler sampler)
        {
            float maxComp = 0f;
            float maxExt = 0f;
            float maxAxleDeg = 0f;
            bool residual = false;

            for (int i = 0; i < _wheels.Length; i++)
            {
                ref WheelElement w = ref _wheels[i];
                if (w.Transform == null || w.Parent == null)
                {
                    continue;
                }

                float target = 0f;
                if (!isFlat)
                {
                    Vector3 parentUp = w.Parent.up;
                    float parentUpY = Mathf.Max(parentUp.y, 0.5f);
                    Vector3 restCenterWorld = w.Parent.TransformPoint(w.RestLocalPos);
                    Vector3 restContactWorld = restCenterWorld - parentUp * w.Radius;
                    Vector3 fwdXZ = GetForwardXZ(_modelRoot);
                    float span = w.Radius * 0.45f;

                    float h0 = SampleGroundHeight(restContactWorld, in sampler);
                    float hF = SampleGroundHeight(restContactWorld + fwdXZ * span, in sampler);
                    float hR = SampleGroundHeight(restContactWorld - fwdXZ * span, in sampler);
                    float hGround = Mathf.Max(h0, Mathf.Max(hF, hR));

                    target = Mathf.Clamp((hGround - restContactWorld.y) / parentUpY, -w.DroopMax, w.JounceMax);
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
                w.Travel = Mathf.Clamp(w.Travel, -w.DroopMax, w.JounceMax);

                if (isFlat && Mathf.Abs(w.Travel) < SettleEps && Mathf.Abs(w.TravelVel) < SettleEps)
                {
                    w.Travel = 0f;
                    w.TravelVel = 0f;
                }
                else if (Mathf.Abs(w.Travel) >= SettleEps || Mathf.Abs(w.TravelVel) >= SettleEps)
                {
                    residual = true;
                }

                w.Transform.localPosition = w.RestLocalPos + new Vector3(0f, w.Travel, 0f);
                if (w.Fender != null)
                {
                    w.Fender.localPosition = w.FenderRestLocalPos + w.FenderTravelAxis * w.Travel;
                }

                // 非累乘外倾角：检测外部是否已更新轮转，未更新则先剥离上一帧施加的外倾再叠加
                Quaternion cur = w.Transform.localRotation;
                Quaternion baseRot = Quaternion.Angle(cur, w.LastWrittenLocalRot) > 0.01f
                    ? cur
                    : Quaternion.Inverse(w.AppliedCamber) * cur;
                float normTravel = w.Travel / Mathf.Max(w.JounceMax, 0.05f);
                float camberDeg = -w.SideSign * Mathf.Clamp(normTravel, -1.2f, 1.0f) * WheeledMaxCamberDeg;
                Quaternion camber = Quaternion.AngleAxis(camberDeg, Vector3.right);
                Quaternion written = camber * baseRot;
                w.Transform.localRotation = written;
                w.AppliedCamber = camber;
                w.LastWrittenLocalRot = written;

                if (w.ControlArm != null || w.ShockAbsorber != null)
                {
                    float axleDeg = UpdateWheeledLinkTransforms(ref w);
                    if (axleDeg > maxAxleDeg)
                    {
                        maxAxleDeg = axleDeg;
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
            }

            _hasResidual = residual;
            _telemetry.MaxCompressionMeters = maxComp;
            _telemetry.MaxExtensionMeters = maxExt;
            _telemetry.MaxAxleAngleDeg = maxAxleDeg;
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private void UpdateTracked(float dt, bool isFlat, in MicroReliefSurfaceSampler sampler)
        {
            float maxComp = 0f;
            float maxExt = 0f;
            float maxBeltDef = 0f;
            bool residual = false;
            Vector3 fwdXZ = GetForwardXZ(_modelRoot);

            for (int i = 0; i < _wheels.Length; i++)
            {
                ref WheelElement w = ref _wheels[i];
                if (w.Transform == null || w.Parent == null)
                {
                    continue;
                }

                float target = 0f;
                if (!isFlat)
                {
                    Vector3 parentUp = w.Parent.up;
                    float parentUpY = Mathf.Max(parentUp.y, 0.5f);
                    Vector3 restCenterWorld = w.Parent.TransformPoint(w.RestLocalPos);
                    Vector3 restContactWorld = restCenterWorld - parentUp * w.Radius;
                    float span = w.Radius * 0.45f;

                    float h0 = SampleGroundHeight(restContactWorld, in sampler);
                    float hF = SampleGroundHeight(restContactWorld + fwdXZ * span, in sampler);
                    float hR = SampleGroundHeight(restContactWorld - fwdXZ * span, in sampler);
                    float hGround = Mathf.Max(h0, Mathf.Max(hF, hR));
                    target = Mathf.Clamp((hGround - restContactWorld.y) / parentUpY, -w.DroopMax, w.JounceMax);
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
                w.Travel = Mathf.Clamp(w.Travel, -w.DroopMax, w.JounceMax);

                if (isFlat && Mathf.Abs(w.Travel) < SettleEps && Mathf.Abs(w.TravelVel) < SettleEps)
                {
                    w.Travel = 0f;
                    w.TravelVel = 0f;
                }
                else if (Mathf.Abs(w.Travel) >= SettleEps || Mathf.Abs(w.TravelVel) >= SettleEps)
                {
                    residual = true;
                }

                w.Transform.localPosition = w.RestLocalPos + new Vector3(0f, w.Travel, 0f);
                if (w.Travel > maxComp)
                {
                    maxComp = w.Travel;
                }
                else if (-w.Travel > maxExt)
                {
                    maxExt = -w.Travel;
                }
            }

            for (int bIdx = 0; bIdx < _belts.Length; bIdx++)
            {
                ref TrackBeltSide b = ref _belts[bIdx];
                if (b.Renderer == null || b.Transform == null)
                {
                    continue;
                }

                float t0 = 0f, t1 = 0f, t2 = 0f, t3 = 0f;
                if (!isFlat)
                {
                    float beltUpY = Mathf.Max(b.Transform.up.y, 0.5f);
                    t0 = ComputeBeltStationTarget(ref b, 0f, beltUpY, in sampler);
                    t1 = ComputeBeltStationTarget(ref b, 1f / 3f, beltUpY, in sampler);
                    t2 = ComputeBeltStationTarget(ref b, 2f / 3f, beltUpY, in sampler);
                    t3 = ComputeBeltStationTarget(ref b, 1f, beltUpY, in sampler);
                }

                StepBeltStation(ref b.S0, ref b.V0, t0, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S1, ref b.V1, t1, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S2, ref b.V2, t2, dt, b.JounceMax, b.DroopMax);
                StepBeltStation(ref b.S3, ref b.V3, t3, dt, b.JounceMax, b.DroopMax);

                // 钢链相邻站限差，避免相邻站反相拉断履带块
                float maxAdjDiff = Mathf.Clamp((b.XMax - b.XMin) * 0.44f / 3f, 0.135f, 0.210f);
                LimitAdjacentStationDelta(ref b.S0, ref b.S1, maxAdjDiff, b.DroopMax, b.JounceMax);
                LimitAdjacentStationDelta(ref b.S1, ref b.S2, maxAdjDiff, b.DroopMax, b.JounceMax);
                LimitAdjacentStationDelta(ref b.S2, ref b.S3, maxAdjDiff, b.DroopMax, b.JounceMax);

                // 当同侧存在可随动的摇臂壳时，将负重轮严格咬合到与履带/摇臂完全同源的 4 站曲线上，消除空心圆环脱节穿模
                if (b.ShellRenderer != null && b.WheelCount > 0)
                {
                    float spanX = Mathf.Max(b.XMax - b.XMin, 1e-4f);
                    int endW = b.WheelStart + b.WheelCount;
                    for (int wi = b.WheelStart; wi < endW; wi++)
                    {
                        ref WheelElement w = ref _wheels[wi];
                        if (w.Transform == null || w.Parent == null)
                        {
                            continue;
                        }
                        float xInBelt = b.Transform.InverseTransformPoint(w.Parent.TransformPoint(w.RestLocalPos)).x;
                        float tNorm = Mathf.Clamp01((xInBelt - b.XMin) / spanX);
                        float snapped = EvalBelt4Station(tNorm, b.S0, b.S1, b.S2, b.S3);
                        w.Travel = snapped;
                        w.Transform.localPosition = w.RestLocalPos + new Vector3(0f, snapped, 0f);
                    }
                }

                float peak = Mathf.Max(
                    Mathf.Max(Mathf.Abs(b.S0), Mathf.Abs(b.S1)),
                    Mathf.Max(Mathf.Abs(b.S2), Mathf.Abs(b.S3)));
                if (peak > maxBeltDef)
                {
                    maxBeltDef = peak;
                }

                if (isFlat && peak < SettleEps
                    && Mathf.Abs(b.V0) < SettleEps && Mathf.Abs(b.V1) < SettleEps
                    && Mathf.Abs(b.V2) < SettleEps && Mathf.Abs(b.V3) < SettleEps)
                {
                    b.S0 = b.S1 = b.S2 = b.S3 = 0f;
                    b.V0 = b.V1 = b.V2 = b.V3 = 0f;
                    if (b.HasWrittenMpb)
                    {
                        WriteTrackBeltMpb(b.Renderer, Vector4.zero, b.DeformParams);
                        if (b.ShellRenderer != null)
                        {
                            WriteTrackBeltMpb(b.ShellRenderer, Vector4.zero, b.ShellDeformParams);
                        }
                        b.HasWrittenMpb = false;
                    }
                }
                else
                {
                    residual = true;
                    var offsets = new Vector4(b.S0, b.S1, b.S2, b.S3);
                    WriteTrackBeltMpb(b.Renderer, offsets, b.DeformParams);
                    if (b.ShellRenderer != null)
                    {
                        WriteTrackBeltMpb(b.ShellRenderer, offsets, b.ShellDeformParams);
                    }
                    b.HasWrittenMpb = true;
                }
            }

            // 存在随动摇臂壳时，以最终轮位重算遥测峰值，确保与实机轮毂位移 100% 一致
            maxComp = 0f;
            maxExt = 0f;
            for (int i = 0; i < _wheels.Length; i++)
            {
                float tr = _wheels[i].Travel;
                if (tr > maxComp)
                {
                    maxComp = tr;
                }
                else if (-tr > maxExt)
                {
                    maxExt = -tr;
                }
            }

            _hasResidual = residual;
            _telemetry.MaxCompressionMeters = maxComp;
            _telemetry.MaxExtensionMeters = maxExt;
            _telemetry.MaxAxleAngleDeg = 0f;
            _telemetry.MaxTrackBeltDeformMeters = maxBeltDef;
        }

        private float ComputeBeltStationTarget(ref TrackBeltSide b, float u, float beltUpY, in MicroReliefSurfaceSampler sampler)
        {
            // 缩紧小窗到 8% 接地跨度：兼顾防漏采与防邻近石头削峰填沟
            float halfSpan = (b.XMax - b.XMin) * 0.08f;
            float xLocal = Mathf.Lerp(b.XMin, b.XMax, u);
            float xA = Mathf.Max(b.XMin, xLocal - halfSpan);
            float xB = Mathf.Min(b.XMax, xLocal + halfSpan);

            Vector3 p0 = b.Transform.TransformPoint(new Vector3(xLocal, b.BottomY, b.CenterZ));
            Vector3 pA = b.Transform.TransformPoint(new Vector3(xA, b.BottomY, b.CenterZ));
            Vector3 pB = b.Transform.TransformPoint(new Vector3(xB, b.BottomY, b.CenterZ));

            float d0 = (SampleGroundHeight(p0, in sampler) - p0.y) / beltUpY;
            float dA = (SampleGroundHeight(pA, in sampler) - pA.y) / beltUpY;
            float dB = (SampleGroundHeight(pB, in sampler) - pB.y) / beltUpY;

            float dPeak = Mathf.Max(d0, Mathf.Max(dA, dB));
            float dTrough = Mathf.Min(d0, Mathf.Min(dA, dB));
            float rawDelta;
            if (d0 < -0.015f)
            {
                rawDelta = Mathf.Min(d0, 0.5f * (d0 + dTrough));
            }
            else if (dPeak > 0.015f)
            {
                rawDelta = dPeak;
            }
            else
            {
                rawDelta = d0;
            }
            float groundDelta = Mathf.Clamp(rawDelta, -b.DroopMax, b.JounceMax);

            if (b.WheelCount <= 0)
            {
                return groundDelta;
            }

            float wheelTravel = SampleSideWheelTravel(b.WheelStart, b.WheelCount, u);
            float blended = rawDelta >= 0f
                ? Mathf.Lerp(wheelTravel, Mathf.Max(wheelTravel, groundDelta), 0.85f)
                : Mathf.Lerp(wheelTravel, groundDelta, 0.70f);
            return Mathf.Clamp(blended, -b.DroopMax, b.JounceMax);
        }

        private float SampleSideWheelTravel(int start, int count, float u)
        {
            if (count == 1)
            {
                return _wheels[start].Travel;
            }
            float pos = Mathf.Clamp01(u) * (count - 1);
            int idx0 = Mathf.Min(Mathf.FloorToInt(pos), count - 2);
            float frac = pos - idx0;
            return Mathf.Lerp(_wheels[start + idx0].Travel, _wheels[start + idx0 + 1].Travel, frac);
        }

        private void UpdateHover(float dt, bool isFlat, in MicroReliefSurfaceSampler sampler)
        {
            if (_hoverSkirt == null || _hoverParent == null)
            {
                _hasResidual = false;
                return;
            }

            float targetLift = 0f;
            float targetPitchDeg = 0f;
            float targetRollDeg = 0f;

            if (!isFlat)
            {
                Vector3 fwdPt = _hoverParent.TransformPoint(_hoverRestPos + new Vector3(_halfLength * 0.72f, 0f, 0f));
                Vector3 rearPt = _hoverParent.TransformPoint(_hoverRestPos + new Vector3(-_halfLength * 0.72f, 0f, 0f));
                Vector3 leftPt = _hoverParent.TransformPoint(_hoverRestPos + new Vector3(0f, 0f, _halfWidth * 0.72f));
                Vector3 rightPt = _hoverParent.TransformPoint(_hoverRestPos + new Vector3(0f, 0f, -_halfWidth * 0.72f));

                float dF = SampleGroundHeight(fwdPt, in sampler) - fwdPt.y;
                float dR = SampleGroundHeight(rearPt, in sampler) - rearPt.y;
                float dL = SampleGroundHeight(leftPt, in sampler) - leftPt.y;
                float dRi = SampleGroundHeight(rightPt, in sampler) - rightPt.y;

                float maxPush = Mathf.Max(0f, Mathf.Max(Mathf.Max(dF, dR), Mathf.Max(dL, dRi)));
                targetLift = Mathf.Clamp(maxPush, 0f, HoverMaxLift);
                // 模型轴向：+X 前、+Y 上、+Z 左；Unity 左手系下前高抬头绕 +Z 正旋，左高左抬绕 -X 负旋
                targetPitchDeg = Mathf.Clamp(Mathf.Atan2(dF - dR, 2f * _halfLength * 0.72f) * Mathf.Rad2Deg, -HoverMaxTiltDeg, HoverMaxTiltDeg);
                targetRollDeg = Mathf.Clamp(-Mathf.Atan2(dL - dRi, 2f * _halfWidth * 0.72f) * Mathf.Rad2Deg, -HoverMaxTiltDeg, HoverMaxTiltDeg);
            }

            if (dt > 0f)
            {
                Spring(ref _hoverLift, ref _hoverLiftVel, targetLift, targetLift > _hoverLift ? 34f : 20f, dt);
                Spring(ref _hoverPitchDeg, ref _hoverPitchVel, targetPitchDeg, 26f, dt);
                Spring(ref _hoverRollDeg, ref _hoverRollVel, targetRollDeg, 26f, dt);
            }
            else
            {
                _hoverLift = targetLift;
                _hoverPitchDeg = targetPitchDeg;
                _hoverRollDeg = targetRollDeg;
                _hoverLiftVel = _hoverPitchVel = _hoverRollVel = 0f;
            }

            if (isFlat && Mathf.Abs(_hoverLift) < SettleEps && Mathf.Abs(_hoverPitchDeg) < 0.02f && Mathf.Abs(_hoverRollDeg) < 0.02f)
            {
                _hoverLift = _hoverPitchDeg = _hoverRollDeg = 0f;
                _hoverLiftVel = _hoverPitchVel = _hoverRollVel = 0f;
                _hoverSkirt.localPosition = _hoverRestPos;
                _hoverSkirt.localScale = _hoverRestScale;
                _hoverSkirt.localRotation = _hoverRestRot;
                _hasResidual = false;
                _telemetry.MaxCompressionMeters = 0f;
                _telemetry.MaxExtensionMeters = 0f;
                return;
            }

            float ratio = Mathf.Clamp01(_hoverLift / HoverMaxLift);
            float scaleY = Mathf.Lerp(1f, HoverMinScaleY, ratio);
            float scaleXZ = Mathf.Lerp(1f, HoverMaxScaleXZ, ratio);
            _hoverSkirt.localPosition = _hoverRestPos + new Vector3(0f, _hoverLift, 0f);
            _hoverSkirt.localScale = new Vector3(_hoverRestScale.x * scaleXZ, _hoverRestScale.y * scaleY, _hoverRestScale.z * scaleXZ);
            _hoverSkirt.localRotation = Quaternion.Euler(_hoverRollDeg, 0f, _hoverPitchDeg) * _hoverRestRot;

            _hasResidual = true;
            _telemetry.MaxCompressionMeters = _hoverLift;
            _telemetry.MaxExtensionMeters = 0f;
            _telemetry.MaxAxleAngleDeg = Mathf.Max(Mathf.Abs(_hoverPitchDeg), Mathf.Abs(_hoverRollDeg));
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private void UpdateLeggedVat(float dt, bool isFlat, in MicroReliefSurfaceSampler sampler)
        {
            if (_leggedRenderer == null)
            {
                _hasResidual = false;
                return;
            }

            float tFL = 0f, tFR = 0f, tRL = 0f, tRR = 0f;
            if (!isFlat)
            {
                float lx = _halfLength * 0.72f;
                float lz = _halfWidth * 0.72f;
                tFL = SampleFootConformTarget(new Vector3(lx, 0f, lz), in sampler);
                tFR = SampleFootConformTarget(new Vector3(lx, 0f, -lz), in sampler);
                tRL = SampleFootConformTarget(new Vector3(-lx, 0f, lz), in sampler);
                tRR = SampleFootConformTarget(new Vector3(-lx, 0f, -lz), in sampler);
            }

            StepFootStation(ref _legFL, ref _legFLVel, tFL, dt);
            StepFootStation(ref _legFR, ref _legFRVel, tFR, dt);
            StepFootStation(ref _legRL, ref _legRLVel, tRL, dt);
            StepFootStation(ref _legRR, ref _legRRVel, tRR, dt);

            float maxComp = Mathf.Max(0f, Mathf.Max(Mathf.Max(_legFL, _legFR), Mathf.Max(_legRL, _legRR)));
            float maxExt = Mathf.Max(0f, Mathf.Max(Mathf.Max(-_legFL, -_legFR), Mathf.Max(-_legRL, -_legRR)));

            if (isFlat && maxComp < SettleEps && maxExt < SettleEps
                && Mathf.Abs(_legFLVel) < SettleEps && Mathf.Abs(_legFRVel) < SettleEps
                && Mathf.Abs(_legRLVel) < SettleEps && Mathf.Abs(_legRRVel) < SettleEps)
            {
                _legFL = _legFR = _legRL = _legRR = 0f;
                _legFLVel = _legFRVel = _legRLVel = _legRRVel = 0f;
                if (_legHasWrittenMpb)
                {
                    WriteLeggedVatMpb(_leggedRenderer, Vector4.zero, Vector4.zero);
                    _legHasWrittenMpb = false;
                }
                _hasResidual = false;
                _telemetry.MaxCompressionMeters = 0f;
                _telemetry.MaxExtensionMeters = 0f;
                return;
            }

            var heights = new Vector4(_legFL, _legFR, _legRL, _legRR);
            var conformParams = new Vector4(_halfLength, _halfWidth, LeggedBodySafeY, LeggedMaxTravel);
            WriteLeggedVatMpb(_leggedRenderer, heights, conformParams);
            _legHasWrittenMpb = true;
            _hasResidual = true;
            _telemetry.MaxCompressionMeters = maxComp;
            _telemetry.MaxExtensionMeters = maxExt;
            _telemetry.MaxAxleAngleDeg = 0f;
            _telemetry.MaxTrackBeltDeformMeters = 0f;
        }

        private float SampleFootConformTarget(Vector3 localPt, in MicroReliefSurfaceSampler sampler)
        {
            Vector3 worldPt = _modelRoot.TransformPoint(localPt);
            float hGround = SampleGroundHeight(worldPt, in sampler);
            return Mathf.Clamp(hGround - worldPt.y, -LeggedMaxTravel, LeggedMaxTravel);
        }

        private float UpdateWheeledLinkTransforms(ref WheelElement w)
        {
            if (_modelRoot == null || w.Transform == null)
            {
                return 0f;
            }
            Vector3 hubInRoot = _modelRoot.InverseTransformPoint(w.Transform.position);
            if (w.ControlArm != null)
            {
                PositionLinkBetween(w.ControlArm, w.InnerHingeLocal, hubInRoot, 0.056f);
            }
            if (w.ShockAbsorber != null)
            {
                PositionLinkBetween(w.ShockAbsorber, w.UpperShockLocal, hubInRoot + new Vector3(0f, 0.02f, 0f), 0.038f);
            }
            Vector3 armVec = hubInRoot - w.InnerHingeLocal;
            float horiz = Mathf.Sqrt(armVec.x * armVec.x + armVec.z * armVec.z);
            return horiz > 1e-4f ? Mathf.Abs(Mathf.Atan2(armVec.y, horiz) * Mathf.Rad2Deg) : 0f;
        }

        private static void PositionLinkBetween(Transform link, Vector3 a, Vector3 b, float diameter)
        {
            Vector3 delta = b - a;
            float len = delta.magnitude;
            if (len < 1e-4f)
            {
                link.localPosition = a;
                link.localScale = Vector3.zero;
                return;
            }
            link.localPosition = 0.5f * (a + b);
            link.localRotation = Quaternion.FromToRotation(Vector3.up, delta / len);
            link.localScale = new Vector3(diameter, len, diameter);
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

        private static float SampleGroundHeight(Vector3 worldPos, in MicroReliefSurfaceSampler sampler)
        {
            sampler.SampleSurface(new float2(worldPos.x, worldPos.z), out float h, out _);
            return h;
        }

        private static Vector3 GetForwardXZ(Transform root)
        {
            Vector3 fwd = root.right; // 游戏车体 prefab 统一约定：+X 车头、+Y 上、+Z 左
            fwd.y = 0f;
            float sq = fwd.sqrMagnitude;
            if (sq > 1e-6f)
            {
                return fwd * (1f / Mathf.Sqrt(sq));
            }
            return Vector3.right;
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

        private static void SortWheelsByLocalX(List<WheelElement> list)
        {
            for (int i = 1; i < list.Count; i++)
            {
                WheelElement key = list[i];
                float kx = key.RestLocalPos.x;
                int j = i - 1;
                while (j >= 0 && list[j].RestLocalPos.x > kx)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = key;
            }
        }

        private static void ComputeTrackedTravelLimits(bool hasBelt, float heightSpan, out float jounce, out float droop)
        {
            if (!hasBelt)
            {
                jounce = TrackedFallbackJounce;
                droop = TrackedFallbackDroop;
                return;
            }
            if (heightSpan >= 0.50f)
            {
                jounce = Mathf.Clamp(heightSpan * 0.34f, 0.155f, 0.175f);
                droop = Mathf.Clamp(heightSpan * 0.29f, 0.130f, 0.150f);
                return;
            }
            jounce = Mathf.Clamp(heightSpan * 0.33f, 0.125f, 0.145f);
            droop = Mathf.Clamp(heightSpan * 0.29f, 0.110f, 0.130f);
        }

        private static float EvalBelt4Station(float t, float s0, float s1, float s2, float s3)
        {
            float u = Mathf.Clamp01(t) * 3f;
            float a, b, f;
            if (u < 1f)
            {
                a = s0;
                b = s1;
                f = u;
            }
            else if (u < 2f)
            {
                a = s1;
                b = s2;
                f = u - 1f;
            }
            else
            {
                a = s2;
                b = s3;
                f = u - 2f;
            }
            float s = f * f * (3f - 2f * f);
            return Mathf.Lerp(a, b, s);
        }

        private static void AnchorBeltGroundSpan(ref TrackBeltSide belt, List<WheelElement> sortedWheels)
        {
            float rawMin = belt.XMin;
            float rawMax = belt.XMax;
            if (sortedWheels.Count >= 2 && belt.Transform != null)
            {
                float xFirst = belt.Transform.InverseTransformPoint(sortedWheels[0].Transform.position).x;
                float xLast = belt.Transform.InverseTransformPoint(sortedWheels[sortedWheels.Count - 1].Transform.position).x;
                float lo = Mathf.Clamp(Mathf.Min(xFirst, xLast), rawMin, rawMax);
                float hi = Mathf.Clamp(Mathf.Max(xFirst, xLast), rawMin, rawMax);
                if (hi - lo > 0.10f)
                {
                    belt.XMin = lo;
                    belt.XMax = hi;
                    belt.DeformParams = new Vector4(belt.BottomY, belt.HeightSpan, belt.XMin, belt.XMax);
                    return;
                }
            }
            belt.XMin = Mathf.Lerp(rawMin, rawMax, 0.16f);
            belt.XMax = Mathf.Lerp(rawMin, rawMax, 0.84f);
            belt.DeformParams = new Vector4(belt.BottomY, belt.HeightSpan, belt.XMin, belt.XMax);
        }

        private static void LimitAdjacentStationDelta(ref float a, ref float b, float maxDiff, float droopMax, float jounceMax)
        {
            float diff = b - a;
            if (Mathf.Abs(diff) <= maxDiff)
            {
                return;
            }
            float excess = Mathf.Abs(diff) - maxDiff;
            float adjust = 0.5f * excess * Mathf.Sign(diff);
            a = Mathf.Clamp(a + adjust, -droopMax, jounceMax);
            b = Mathf.Clamp(b - adjust, -droopMax, jounceMax);
        }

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
            x = Mathf.Clamp(x, -droopMax, jounceMax);
        }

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
            x = Mathf.Clamp(x, -LeggedMaxTravel, LeggedMaxTravel);
        }

        private static void Spring(ref float x, ref float v, float target, float omega, float dt)
        {
            float y = x - target;
            float e = Mathf.Exp(-omega * dt);
            float c = v + omega * y;
            x = target + (y + c * dt) * e;
            v = (v - omega * c * dt) * e;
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
}
