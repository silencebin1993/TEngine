using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    /// <summary>
    /// 履带式行走机构驱动器：按 MoveSpeed 与 TurnRate 计算左右履带差速线速度，
    /// 1) 通过单个复用 MaterialPropertyBlock 零克隆/零 GC 写入每实例 _TrackScroll 驱动左右闭环履带带面 UV 滚动；
    /// 2) 按各独立主动轮/诱导轮/负重轮自身包围盒半径同步差速滚动（保证大小轮与带面线速度一致）；
    /// 3) 仅当无正式带面且无独立轮子时，对整体履带盒 j_track* 保留 ≤ 4mm 微振兜底。
    /// 遵循正式 Prefab 轴向：+X 为车头前向、+Z 为左、-Z 为右、+Y 为上。
    /// </summary>
    public sealed class TrackedLocomotionDriver
    {
        public const float DefaultWheelRadius = 0.22f;
        public const float DefaultTrackHalfWidth = 0.56f;
        public const float DefaultTrackTileLength = 0.36f;
        public const float MinWheelRadius = 0.06f;
        public const float MaxWheelRadius = 0.45f;

        private struct TrackBeltSlot
        {
            public Renderer Renderer;
            public bool IsLeft;
            public float TileLengthMeters;
            public float Scroll;
            public float LastAppliedScroll;
        }

        private struct RollerSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
            public float Radius;
            public float RollDeg;
            public float LastAppliedRollDeg;
            public bool IsLeft;
        }

        private struct TrackShellSlot
        {
            public Transform Node;
            public Vector3 BaseLocalPosition;
            public float LastAppliedVib;
            public bool IsLeft;
        }

        private static readonly MaterialPropertyBlock SharedMpb = new MaterialPropertyBlock();

        private readonly List<TrackBeltSlot> _belts = new List<TrackBeltSlot>(4);
        private readonly List<RollerSlot> _rollers = new List<RollerSlot>(16);
        private readonly List<TrackShellSlot> _trackShells = new List<TrackShellSlot>(4);

        private float _wheelRadius = DefaultWheelRadius;
        private float _trackHalfWidth = DefaultTrackHalfWidth;
        private float _leftBeltTileLen = DefaultTrackTileLength;
        private float _rightBeltTileLen = DefaultTrackTileLength;
        private float _leftRollDeg;
        private float _rightRollDeg;
        private float _leftBeltScroll;
        private float _rightBeltScroll;
        private float _leftSpeed;
        private float _rightSpeed;
        private int _trackAssemblyCount;

        public int BeltCount => _belts.Count;
        public int RollerCount => _rollers.Count;
        public int TrackAssemblyCount => _trackAssemblyCount;
        public float LeftSpeed => _leftSpeed;
        public float RightSpeed => _rightSpeed;
        public float LeftRollAngleDeg => _leftRollDeg;
        public float RightRollAngleDeg => _rightRollDeg;
        public float LeftBeltScroll => _leftBeltScroll;
        public float RightBeltScroll => _rightBeltScroll;

        /// <summary>
        /// 差速公式：俯视顺时针为右转（TurnRate &gt; 0），外侧左履带加速、内侧右履带减速。
        /// </summary>
        public static void ComputeDifferentialSpeeds(
            float moveSpeed,
            float turnRateDegPerSec,
            float trackHalfWidth,
            out float leftSpeed,
            out float rightSpeed)
        {
            float omegaRad = turnRateDegPerSec * Mathf.Deg2Rad;
            float delta = omegaRad * Mathf.Max(0.1f, trackHalfWidth);
            leftSpeed = moveSpeed + delta;
            rightSpeed = moveSpeed - delta;
        }

        public void Bind(
            Transform root,
            float wheelRadius = DefaultWheelRadius,
            float trackHalfWidth = DefaultTrackHalfWidth)
        {
            _belts.Clear();
            _rollers.Clear();
            _trackShells.Clear();
            _trackAssemblyCount = 0;
            _leftRollDeg = 0f;
            _rightRollDeg = 0f;
            _leftBeltScroll = 0f;
            _rightBeltScroll = 0f;
            _leftSpeed = 0f;
            _rightSpeed = 0f;
            _leftBeltTileLen = DefaultTrackTileLength;
            _rightBeltTileLen = DefaultTrackTileLength;
            _wheelRadius = Mathf.Max(0.05f, wheelRadius);
            _trackHalfWidth = Mathf.Max(0.1f, trackHalfWidth);

            if (root == null)
            {
                return;
            }

            Transform modelSpace = ResolveModelSpaceRoot(root);
            var rollerCandidates = new List<Transform>(16);
            var trackShellCandidates = new List<Transform>(4);
            bool hasLeftBeltTile = false;
            bool hasRightBeltTile = false;

            Transform[] all = modelSpace.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root || t == modelSpace)
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                if (lower.StartsWith("skt_", StringComparison.Ordinal))
                {
                    continue;
                }

                Renderer renderer = t.GetComponent<Renderer>();
                bool isBelt = renderer != null && (lower.Contains("p_track_belt") || (!lower.Contains("shell") && HasTrackScrollProperty(renderer)));
                if (isBelt)
                {
                    _trackAssemblyCount++;
                    bool isLeft = InferIsLeft(lower, modelSpace.InverseTransformPoint(t.position).z);
                    float tileLen = ResolveTileLength(renderer);
                    if (isLeft && !hasLeftBeltTile)
                    {
                        _leftBeltTileLen = tileLen;
                        hasLeftBeltTile = true;
                    }
                    else if (!isLeft && !hasRightBeltTile)
                    {
                        _rightBeltTileLen = tileLen;
                        hasRightBeltTile = true;
                    }

                    _belts.Add(new TrackBeltSlot
                    {
                        Renderer = renderer,
                        IsLeft = isLeft,
                        TileLengthMeters = tileLen,
                        Scroll = 0f,
                        LastAppliedScroll = 0f,
                    });
                    ApplyBeltScroll(renderer, 0f);
                    continue;
                }

                if (lower.StartsWith("j_track", StringComparison.Ordinal))
                {
                    _trackAssemblyCount++;
                    trackShellCandidates.Add(t);
                    continue;
                }

                if (lower.Contains("p_track"))
                {
                    _trackAssemblyCount++;
                    continue;
                }

                if (IsRollerName(lower))
                {
                    rollerCandidates.Add(t);
                }
            }

            var candidateSet = new HashSet<Transform>(rollerCandidates);
            var parentsWithSpinChild = new HashSet<Transform>();
            for (int i = 0; i < rollerCandidates.Count; i++)
            {
                Transform t = rollerCandidates[i];
                if (t.name.ToLowerInvariant().Contains("spin"))
                {
                    Transform p = t.parent;
                    while (p != null && p != root)
                    {
                        if (candidateSet.Contains(p))
                        {
                            parentsWithSpinChild.Add(p);
                            break;
                        }
                        p = p.parent;
                    }
                }
            }

            for (int i = 0; i < rollerCandidates.Count; i++)
            {
                Transform t = rollerCandidates[i];
                if (parentsWithSpinChild.Contains(t))
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                bool hasRollerAncestor = false;
                Transform p = t.parent;
                while (p != null && p != root)
                {
                    if (candidateSet.Contains(p))
                    {
                        hasRollerAncestor = true;
                        break;
                    }
                    p = p.parent;
                }

                if (hasRollerAncestor && !lower.Contains("spin"))
                {
                    continue;
                }

                bool isLeft = InferIsLeft(lower, modelSpace.InverseTransformPoint(t.position).z);
                float radius = ResolveRollerRadius(t, _wheelRadius);
                _rollers.Add(new RollerSlot
                {
                    Node = t,
                    BaseLocalRotation = t.localRotation,
                    Radius = radius,
                    RollDeg = 0f,
                    IsLeft = isLeft,
                });
            }

            // 仅在既无正式带面又无独立负重轮时，保留旧整体履带盒 j_track* 的 ≤4mm 微振兜底
            if (_belts.Count == 0 && _rollers.Count == 0)
            {
                for (int i = 0; i < trackShellCandidates.Count; i++)
                {
                    Transform t = trackShellCandidates[i];
                    string lower = t.name.ToLowerInvariant();
                    bool isLeft = InferIsLeft(lower, modelSpace.InverseTransformPoint(t.position).z);
                    _trackShells.Add(new TrackShellSlot
                    {
                        Node = t,
                        BaseLocalPosition = t.localPosition,
                        IsLeft = isLeft,
                    });
                }
            }
        }

        public void Update(float dt, in VehicleRigSignals signals, bool applyTransforms = true)
        {
            Update(dt, signals.MoveSpeed, signals.TurnRate, applyTransforms);
        }

        public void Update(float dt, float moveSpeed, float turnRateDegPerSec, bool applyTransforms = true)
        {
            ComputeDifferentialSpeeds(moveSpeed, turnRateDegPerSec, _trackHalfWidth, out _leftSpeed, out _rightSpeed);

            bool moving = Mathf.Abs(_leftSpeed) > 1e-4f || Mathf.Abs(_rightSpeed) > 1e-4f;
            if (dt > 0f && moving)
            {
                float radToDegInvR = Mathf.Rad2Deg / _wheelRadius;
                // 前进 +X 对应绕 +Z 负向滚动
                _leftRollDeg = Mathf.Repeat(_leftRollDeg - _leftSpeed * dt * radToDegInvR, 360f);
                _rightRollDeg = Mathf.Repeat(_rightRollDeg - _rightSpeed * dt * radToDegInvR, 360f);

                _leftBeltScroll = Mathf.Repeat(_leftBeltScroll + (_leftSpeed * dt) / _leftBeltTileLen, 1f);
                _rightBeltScroll = Mathf.Repeat(_rightBeltScroll + (_rightSpeed * dt) / _rightBeltTileLen, 1f);
            }

            int beltCount = _belts.Count;
            if (beltCount > 0)
            {
                for (int i = 0; i < beltCount; i++)
                {
                    TrackBeltSlot belt = _belts[i];
                    if (belt.Renderer == null)
                    {
                        continue;
                    }

                    bool changed = false;
                    if (dt > 0f)
                    {
                        float sideSpeed = belt.IsLeft ? _leftSpeed : _rightSpeed;
                        if (Mathf.Abs(sideSpeed) > 1e-4f)
                        {
                            belt.Scroll = Mathf.Repeat(belt.Scroll + (sideSpeed * dt) / belt.TileLengthMeters, 1f);
                            changed = true;
                        }
                    }

                    if (applyTransforms && Mathf.Abs(belt.Scroll - belt.LastAppliedScroll) > 1e-4f)
                    {
                        belt.LastAppliedScroll = belt.Scroll;
                        ApplyBeltScroll(belt.Renderer, belt.Scroll);
                        changed = true;
                    }

                    if (changed)
                    {
                        _belts[i] = belt;
                    }
                }
            }

            int rollerCount = _rollers.Count;
            if (rollerCount > 0)
            {
                for (int i = 0; i < rollerCount; i++)
                {
                    RollerSlot slot = _rollers[i];
                    if (slot.Node == null)
                    {
                        continue;
                    }

                    bool changed = false;
                    if (dt > 0f)
                    {
                        float sideSpeed = slot.IsLeft ? _leftSpeed : _rightSpeed;
                        if (Mathf.Abs(sideSpeed) > 1e-4f)
                        {
                            slot.RollDeg = Mathf.Repeat(slot.RollDeg - (sideSpeed * dt * Mathf.Rad2Deg) / slot.Radius, 360f);
                            changed = true;
                        }
                    }

                    if (applyTransforms && Mathf.Abs(slot.RollDeg - slot.LastAppliedRollDeg) > 1e-3f)
                    {
                        slot.LastAppliedRollDeg = slot.RollDeg;
                        slot.Node.localRotation = Quaternion.AngleAxis(slot.RollDeg, Vector3.forward) * slot.BaseLocalRotation;
                        changed = true;
                    }

                    if (changed)
                    {
                        _rollers[i] = slot;
                    }
                }
            }
            else if (beltCount == 0 && _trackShells.Count > 0 && applyTransforms)
            {
                // 兜底：无带面且无轮子节点时，对整体履带总成节点输出细微履带节拍机械微振（≤ 4mm）
                for (int i = 0; i < _trackShells.Count; i++)
                {
                    TrackShellSlot shell = _trackShells[i];
                    if (shell.Node == null)
                    {
                        continue;
                    }

                    float sideSpeed = shell.IsLeft ? _leftSpeed : _rightSpeed;
                    float sidePhase = (shell.IsLeft ? _leftRollDeg : _rightRollDeg) * Mathf.Deg2Rad * 2f;
                    float vib = Mathf.Abs(sideSpeed) > 0.05f
                        ? Mathf.Sin(sidePhase) * 0.004f * Mathf.Clamp01(Mathf.Abs(sideSpeed) / 1.5f)
                        : 0f;
                    if (Mathf.Abs(vib - shell.LastAppliedVib) > 1e-5f)
                    {
                        shell.LastAppliedVib = vib;
                        shell.Node.localPosition = shell.BaseLocalPosition + new Vector3(0f, vib, 0f);
                        _trackShells[i] = shell;
                    }
                }
            }
        }

        public void Reset()
        {
            _leftRollDeg = 0f;
            _rightRollDeg = 0f;
            _leftBeltScroll = 0f;
            _rightBeltScroll = 0f;
            _leftSpeed = 0f;
            _rightSpeed = 0f;

            for (int i = 0; i < _belts.Count; i++)
            {
                TrackBeltSlot belt = _belts[i];
                belt.Scroll = 0f;
                belt.LastAppliedScroll = 0f;
                _belts[i] = belt;
                if (belt.Renderer != null)
                {
                    ApplyBeltScroll(belt.Renderer, 0f);
                }
            }

            for (int i = 0; i < _rollers.Count; i++)
            {
                RollerSlot slot = _rollers[i];
                slot.RollDeg = 0f;
                slot.LastAppliedRollDeg = 0f;
                _rollers[i] = slot;
                if (slot.Node != null)
                {
                    slot.Node.localRotation = slot.BaseLocalRotation;
                }
            }

            for (int i = 0; i < _trackShells.Count; i++)
            {
                TrackShellSlot shell = _trackShells[i];
                shell.LastAppliedVib = 0f;
                _trackShells[i] = shell;
                if (shell.Node != null)
                {
                    shell.Node.localPosition = shell.BaseLocalPosition;
                }
            }
        }

        private static void ApplyBeltScroll(Renderer renderer, float scroll)
        {
            SharedMpb.Clear();
            SharedMpb.SetFloat(PresentationMaterials.TrackScrollPropId, scroll);
            renderer.SetPropertyBlock(SharedMpb);
        }

        private static bool HasTrackScrollProperty(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            if (mats == null)
            {
                return false;
            }

            for (int i = 0; i < mats.Length; i++)
            {
                Material m = mats[i];
                if (m != null && m.HasProperty(PresentationMaterials.TrackScrollPropId))
                {
                    return true;
                }
            }

            return false;
        }

        private static float ResolveTileLength(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            if (mats != null)
            {
                for (int i = 0; i < mats.Length; i++)
                {
                    Material m = mats[i];
                    if (m != null && m.HasProperty(PresentationMaterials.TrackTileLengthPropId))
                    {
                        float v = m.GetFloat(PresentationMaterials.TrackTileLengthPropId);
                        if (v > 0.01f)
                        {
                            return Mathf.Clamp(v, 0.05f, 4f);
                        }
                    }
                }
            }

            return DefaultTrackTileLength;
        }

        private static float ResolveRollerRadius(Transform node, float fallbackRadius)
        {
            MeshFilter mf = node.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                float extY = mf.sharedMesh.bounds.extents.y;
                if (extY > 1e-4f)
                {
                    return Mathf.Clamp(extY, MinWheelRadius, MaxWheelRadius);
                }
            }

            return fallbackRadius;
        }

        private static Transform ResolveModelSpaceRoot(Transform root)
        {
            if (root != null && string.Equals(root.name, "ArtAnchor", StringComparison.Ordinal) && root.childCount > 0)
            {
                return root.GetChild(0);
            }

            return root;
        }

        private static bool IsRollerName(string lower)
        {
            if (string.IsNullOrEmpty(lower)
                || lower.Contains("fender")
                || lower.Contains("frame")
                || lower.Contains("belt")
                || lower.Contains("bogie")
                || lower.EndsWith("_base", StringComparison.Ordinal)
                || lower.StartsWith("mch_", StringComparison.Ordinal)
                || lower.StartsWith("enm_", StringComparison.Ordinal)
                || lower.StartsWith("bos_", StringComparison.Ordinal)
                || lower.StartsWith("tur_", StringComparison.Ordinal)
                || lower.StartsWith("bld_", StringComparison.Ordinal)
                || lower.StartsWith("lgs_", StringComparison.Ordinal)
                || lower.StartsWith("env_", StringComparison.Ordinal)
                || lower.StartsWith("itm_", StringComparison.Ordinal))
            {
                return false;
            }

            return lower.Contains("sprocket")
                   || lower.Contains("idler")
                   || lower.Contains("wheel")
                   || lower.Contains("roller");
        }

        private static bool InferIsLeft(string lower, float localZ)
        {
            if (lower.EndsWith("_l", StringComparison.Ordinal)
                || lower.EndsWith("_fl", StringComparison.Ordinal)
                || lower.EndsWith("_ml", StringComparison.Ordinal)
                || lower.EndsWith("_rl", StringComparison.Ordinal)
                || lower.Contains("_fl_")
                || lower.Contains("_ml_")
                || lower.Contains("_rl_")
                || lower.Contains("_l_")
                || lower.Contains("left"))
            {
                return true;
            }

            if (lower.EndsWith("_r", StringComparison.Ordinal)
                || lower.EndsWith("_fr", StringComparison.Ordinal)
                || lower.EndsWith("_mr", StringComparison.Ordinal)
                || lower.EndsWith("_rr", StringComparison.Ordinal)
                || lower.Contains("_fr_")
                || lower.Contains("_mr_")
                || lower.Contains("_rr_")
                || lower.Contains("_r_")
                || lower.Contains("right"))
            {
                return false;
            }

            return localZ >= 0f;
        }
    }
}
