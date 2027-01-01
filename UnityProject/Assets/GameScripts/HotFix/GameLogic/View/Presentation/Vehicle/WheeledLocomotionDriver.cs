using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    /// <summary>
    /// 轮式行走机构驱动器：按 VehicleRigSignals（MoveSpeed / SteerAngle）驱动所有轮节点滚动与前轮转向。
    /// 遵循正式 Prefab 轴向：+X 为车头前向、+Z 为左、+Y 为上；前轮绕 +Y 转向（限 ±35°），轮毂绕 +Z 滚动。
    /// </summary>
    public sealed class WheeledLocomotionDriver
    {
        public const float MaxSteerAngleDeg = 35f;
        public const float DefaultWheelRadius = 0.25f;

        private struct WheelSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
            public float Radius;
            public float RollDeg;
            public float LastAppliedRollDeg;
            public bool IsFront;
            public bool ApplySteer;
            public bool ApplySpin;
        }

        private const float MinWheelRadius = 0.06f;
        private const float MaxWheelRadius = 0.60f;

        private readonly List<WheelSlot> _wheels = new List<WheelSlot>(8);
        private float _wheelRadius = DefaultWheelRadius;
        private float _rollAngleDeg;
        private float _lastSteerAngleDeg;
        private float _lastAppliedRollDeg = float.NaN;
        private float _lastAppliedSteerDeg = float.NaN;
        private int _frontCount;

        public int WheelCount => _wheels.Count;
        public int FrontWheelCount => _frontCount;
        public float RollAngleDeg => _rollAngleDeg;
        public float LastSteerAngleDeg => _lastSteerAngleDeg;

        public void Bind(Transform root, float wheelRadius = DefaultWheelRadius)
        {
            _wheels.Clear();
            _frontCount = 0;
            _rollAngleDeg = 0f;
            _lastSteerAngleDeg = 0f;
            _lastAppliedRollDeg = float.NaN;
            _lastAppliedSteerDeg = float.NaN;
            _wheelRadius = Mathf.Max(0.05f, wheelRadius);

            if (root == null)
            {
                return;
            }

            Transform modelSpace = ResolveModelSpaceRoot(root);
            var candidates = new List<Transform>(8);
            Transform[] all = modelSpace.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root || t == modelSpace)
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                if (!IsWheelNodeName(lower))
                {
                    continue;
                }

                candidates.Add(t);
            }

            if (candidates.Count == 0)
            {
                return;
            }

            // 计算候选轮中心 X（在模型 +X 前向空间内），用于缺少显式 _fl/_fr/_rl/_rr 命名时回退判定前轮
            float sumX = 0f;
            int validPosCount = 0;
            bool anyExplicitTag = false;
            for (int i = 0; i < candidates.Count; i++)
            {
                string lower = candidates[i].name.ToLowerInvariant();
                if (HasExplicitFrontTag(lower) || HasExplicitRearTag(lower))
                {
                    anyExplicitTag = true;
                }

                sumX += modelSpace.InverseTransformPoint(candidates[i].position).x;
                validPosCount++;
            }

            float avgX = validPosCount > 0 ? sumX / validPosCount : 0f;

            // 识别嵌套父子轮节点（例如 j_wheel_fl -> j_wheel_fl_spin），避免父子同时叠加滚动造成双倍转速
            var candidateSet = new HashSet<Transform>(candidates);
            var parentsWithSpinChild = new HashSet<Transform>();
            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                string lower = t.name.ToLowerInvariant();
                if (lower.Contains("spin"))
                {
                    Transform p = t.parent;
                    while (p != null && p != root && p != modelSpace)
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

            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                string lower = t.name.ToLowerInvariant();

                bool hasWheelAncestor = false;
                bool ancestorHasSpinChild = false;
                Transform p = t.parent;
                while (p != null && p != root && p != modelSpace)
                {
                    if (candidateSet.Contains(p))
                    {
                        hasWheelAncestor = true;
                        if (parentsWithSpinChild.Contains(p))
                        {
                            ancestorHasSpinChild = true;
                        }
                        break;
                    }
                    p = p.parent;
                }

                // 若父节点是普通轮节点且子节点不是 *_spin（例如 p_wheel_fl 下挂装饰子网），跳过子网避免双转
                if (hasWheelAncestor && !lower.Contains("spin"))
                {
                    continue;
                }

                bool isFront = HasExplicitFrontTag(lower)
                               || (!anyExplicitTag && modelSpace.InverseTransformPoint(t.position).x > avgX + 0.05f);

                bool isSteerParent = parentsWithSpinChild.Contains(t);
                bool applySteer = isFront && (isSteerParent || !ancestorHasSpinChild);
                bool applySpin = !isSteerParent;

                if (applySteer)
                {
                    _frontCount++;
                }

                _wheels.Add(new WheelSlot
                {
                    Node = t,
                    BaseLocalRotation = t.localRotation,
                    Radius = ResolveWheelRadius(t, _wheelRadius),
                    RollDeg = 0f,
                    LastAppliedRollDeg = float.NaN,
                    IsFront = isFront,
                    ApplySteer = applySteer,
                    ApplySpin = applySpin,
                });
            }
        }

        public void Update(float dt, in VehicleRigSignals signals, bool applyTransforms = true)
        {
            Update(dt, signals.MoveSpeed, signals.SteerAngle, applyTransforms);
        }

        public void Update(float dt, float moveSpeed, float steerAngleDeg, bool applyTransforms = true)
        {
            if (_wheels.Count == 0)
            {
                return;
            }

            float clampedSteer = Mathf.Clamp(steerAngleDeg, -MaxSteerAngleDeg, MaxSteerAngleDeg);
            _lastSteerAngleDeg = clampedSteer;

            bool moving = dt > 0f && Mathf.Abs(moveSpeed) > 1e-4f;
            if (moving)
            {
                // Unity 左手系下：前向 +X，绕左轴 +Z 滚动时负角把顶部 +Y 旋向 +X
                float refRadius = _wheels[0].Radius > 1e-3f ? _wheels[0].Radius : _wheelRadius;
                float deltaRad = (moveSpeed * dt) / refRadius;
                _rollAngleDeg = Mathf.Repeat(_rollAngleDeg - deltaRad * Mathf.Rad2Deg, 360f);
            }

            if (!applyTransforms)
            {
                if (moving)
                {
                    for (int i = 0; i < _wheels.Count; i++)
                    {
                        WheelSlot slot = _wheels[i];
                        if (!slot.ApplySpin) continue;
                        float r = slot.Radius > 1e-3f ? slot.Radius : _wheelRadius;
                        slot.RollDeg = Mathf.Repeat(slot.RollDeg - ((moveSpeed * dt) / r) * Mathf.Rad2Deg, 360f);
                        _wheels[i] = slot;
                    }
                }
                return;
            }

            bool steerChanged = float.IsNaN(_lastAppliedSteerDeg) || Mathf.Abs(clampedSteer - _lastAppliedSteerDeg) >= 1e-3f;
            bool rollChanged = float.IsNaN(_lastAppliedRollDeg) || Mathf.Abs(_rollAngleDeg - _lastAppliedRollDeg) >= 1e-3f;
            if (!moving && !steerChanged && !rollChanged)
            {
                return;
            }
            _lastAppliedRollDeg = _rollAngleDeg;
            _lastAppliedSteerDeg = clampedSteer;

            Quaternion steerRot = Quaternion.AngleAxis(clampedSteer, Vector3.up);

            for (int i = 0; i < _wheels.Count; i++)
            {
                WheelSlot slot = _wheels[i];
                if (slot.Node == null)
                {
                    continue;
                }

                if (moving && slot.ApplySpin)
                {
                    float r = slot.Radius > 1e-3f ? slot.Radius : _wheelRadius;
                    slot.RollDeg = Mathf.Repeat(slot.RollDeg - ((moveSpeed * dt) / r) * Mathf.Rad2Deg, 360f);
                }

                bool slotDirty = steerChanged || float.IsNaN(slot.LastAppliedRollDeg) || Mathf.Abs(slot.RollDeg - slot.LastAppliedRollDeg) >= 1e-3f;
                if (!slotDirty)
                {
                    _wheels[i] = slot;
                    continue;
                }

                slot.LastAppliedRollDeg = slot.RollDeg;
                _wheels[i] = slot;

                if (slot.ApplySteer && slot.ApplySpin)
                {
                    Quaternion spinRot = Quaternion.AngleAxis(slot.RollDeg, Vector3.forward);
                    slot.Node.localRotation = (steerRot * spinRot) * slot.BaseLocalRotation;
                }
                else if (slot.ApplySteer)
                {
                    slot.Node.localRotation = steerRot * slot.BaseLocalRotation;
                }
                else if (slot.ApplySpin)
                {
                    Quaternion spinRot = Quaternion.AngleAxis(slot.RollDeg, Vector3.forward);
                    slot.Node.localRotation = spinRot * slot.BaseLocalRotation;
                }
            }
        }

        public void Reset()
        {
            _rollAngleDeg = 0f;
            _lastSteerAngleDeg = 0f;
            _lastAppliedRollDeg = float.NaN;
            _lastAppliedSteerDeg = float.NaN;
            for (int i = 0; i < _wheels.Count; i++)
            {
                WheelSlot slot = _wheels[i];
                slot.RollDeg = 0f;
                slot.LastAppliedRollDeg = float.NaN;
                _wheels[i] = slot;
                if (slot.Node != null)
                {
                    slot.Node.localRotation = slot.BaseLocalRotation;
                }
            }
        }

        private static Transform ResolveModelSpaceRoot(Transform root)
        {
            if (root != null && string.Equals(root.name, "ArtAnchor", StringComparison.Ordinal) && root.childCount > 0)
            {
                return root.GetChild(0);
            }
            return root;
        }

        private static bool IsWheelNodeName(string lower)
        {
            if (string.IsNullOrEmpty(lower)
                || lower.StartsWith("skt_", StringComparison.Ordinal)
                || lower.Contains("fender")
                || lower.EndsWith("_base", StringComparison.Ordinal)
                || IsPrefabRootPrefix(lower))
            {
                return false;
            }
            return lower.StartsWith("p_wheel", StringComparison.Ordinal)
                   || lower.StartsWith("j_wheel", StringComparison.Ordinal)
                   || lower.Contains("wheel");
        }

        private static bool IsPrefabRootPrefix(string lower)
        {
            return lower.StartsWith("mch_", StringComparison.Ordinal)
                   || lower.StartsWith("enm_", StringComparison.Ordinal)
                   || lower.StartsWith("bos_", StringComparison.Ordinal)
                   || lower.StartsWith("tur_", StringComparison.Ordinal)
                   || lower.StartsWith("bld_", StringComparison.Ordinal)
                   || lower.StartsWith("lgs_", StringComparison.Ordinal)
                   || lower.StartsWith("env_", StringComparison.Ordinal)
                   || lower.StartsWith("itm_", StringComparison.Ordinal);
        }

        private static float ResolveWheelRadius(Transform node, float fallbackRadius)
        {
            MeshFilter mf = node.GetComponent<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                Bounds b = mf.sharedMesh.bounds;
                float r = Mathf.Max(b.extents.x, b.extents.y);
                if (r > 1e-3f)
                {
                    return Mathf.Clamp(r, MinWheelRadius, MaxWheelRadius);
                }
            }
            return fallbackRadius;
        }

        private static bool HasExplicitFrontTag(string lowerName)
        {
            return lowerName.Contains("_fl")
                   || lowerName.Contains("_fr")
                   || lowerName.Contains("fl_")
                   || lowerName.Contains("fr_")
                   || lowerName.Contains("_1l")
                   || lowerName.Contains("_1r")
                   || lowerName.Contains("front");
        }

        private static bool HasExplicitRearTag(string lowerName)
        {
            return lowerName.Contains("_rl")
                   || lowerName.Contains("_rr")
                   || lowerName.Contains("rl_")
                   || lowerName.Contains("rr_")
                   || lowerName.Contains("rear")
                   || lowerName.Contains("_ml")
                   || lowerName.Contains("_mr");
        }
    }
}
