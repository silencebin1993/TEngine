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
            public bool IsFront;
            public bool ApplySteer;
            public bool ApplySpin;
        }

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

            var candidates = new List<Transform>(8);
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root)
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                if (!lower.Contains("wheel") || lower.Contains("fender") || lower.StartsWith("skt_", StringComparison.Ordinal))
                {
                    continue;
                }

                candidates.Add(t);
            }

            if (candidates.Count == 0)
            {
                return;
            }

            // 计算候选轮中心 X，用于缺少显式 _fl/_fr/_rl/_rr 命名时回退判定前轮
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

                sumX += root.InverseTransformPoint(candidates[i].position).x;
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

            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                string lower = t.name.ToLowerInvariant();

                bool hasWheelAncestor = false;
                bool ancestorHasSpinChild = false;
                Transform p = t.parent;
                while (p != null && p != root)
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
                               || (!anyExplicitTag && root.InverseTransformPoint(t.position).x > avgX + 0.05f);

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

            if (dt > 0f && Mathf.Abs(moveSpeed) > 1e-4f)
            {
                // Unity 左手系下：前向 +X，绕左轴 +Z 滚动时负角把顶部 +Y 旋向 +X
                float deltaRad = (moveSpeed * dt) / _wheelRadius;
                _rollAngleDeg = Mathf.Repeat(_rollAngleDeg - deltaRad * Mathf.Rad2Deg, 360f);
            }

            if (!applyTransforms)
            {
                return;
            }

            if (Mathf.Abs(_rollAngleDeg - _lastAppliedRollDeg) < 1e-3f
                && Mathf.Abs(clampedSteer - _lastAppliedSteerDeg) < 1e-3f)
            {
                return;
            }
            _lastAppliedRollDeg = _rollAngleDeg;
            _lastAppliedSteerDeg = clampedSteer;

            Quaternion steerRot = Quaternion.AngleAxis(clampedSteer, Vector3.up);
            Quaternion spinRot = Quaternion.AngleAxis(_rollAngleDeg, Vector3.forward);
            Quaternion frontCombined = steerRot * spinRot;

            for (int i = 0; i < _wheels.Count; i++)
            {
                WheelSlot slot = _wheels[i];
                if (slot.Node == null)
                {
                    continue;
                }

                if (slot.ApplySteer && slot.ApplySpin)
                {
                    slot.Node.localRotation = frontCombined * slot.BaseLocalRotation;
                }
                else if (slot.ApplySteer)
                {
                    slot.Node.localRotation = steerRot * slot.BaseLocalRotation;
                }
                else if (slot.ApplySpin)
                {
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
                if (slot.Node != null)
                {
                    slot.Node.localRotation = slot.BaseLocalRotation;
                }
            }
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
