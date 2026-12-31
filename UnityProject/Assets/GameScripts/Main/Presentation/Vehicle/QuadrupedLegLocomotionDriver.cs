// Four-legged / multi-legged diagonal alternating gait driver (AOT, zero GC, pure localRotation writes).
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>
    /// Quadruped / multi-leg walking gait driver for enemy walkers (<c>j_leg_fl/fr/rl/rr</c> and <c>j_leg_*_pitch</c>).
    /// Drives diagonal leg pairs (FL+RR vs FR+RL) in alternating trot phase linked to planar speed and turn rate,
    /// smoothly returning all legs to rest pose when stopped. Zero GC in <see cref="Update(float, in VehicleRigSignals, bool)"/>.
    /// Excludes hexapod 18-joint IK chains (<c>_hip</c>/<c>_knee</c>/<c>_ankle</c>) to prevent double-driving.
    /// </summary>
    public sealed class QuadrupedLegLocomotionDriver
    {
        public const float DefaultStrideRadPerMeter = 4.6f;
        public const float DefaultMaxSwingDeg = 22f;
        public const float DefaultLiftSplayDeg = 5f;
        public const float DefaultTurnCadenceScale = 0.65f;
        public const float DefaultRampUpSpeed = 10f;
        public const float DefaultReturnSpeed = 8f;
        private const float MovingSpeedThreshold = 0.05f;
        private const float SettledWeightThreshold = 1e-4f;

        private struct LegSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
            public float PhaseOffsetRad;
            public float SideSign; // +1 for left (+Z), -1 for right (-Z)
            public float LastAppliedSwingDeg;
            public float LastAppliedRollDeg;
        }

        private readonly List<LegSlot> _legs = new List<LegSlot>(4);
        private float _strideRadPerMeter = DefaultStrideRadPerMeter;
        private float _maxSwingDeg = DefaultMaxSwingDeg;
        private float _stridePhaseRad;
        private float _gaitWeight;
        private bool _wasSettled = true;

        public int LegCount => _legs.Count;
        public float CurrentPhaseRad => _stridePhaseRad;
        public float CurrentGaitWeight => _gaitWeight;

        /// <summary>
        /// Returns true if <paramref name="nodeName"/> is a quadruped single-joint leg (excluding hexapod hip/knee/ankle chains).
        /// </summary>
        public static bool IsQuadrupedLegJointName(string nodeName)
        {
            if (string.IsNullOrEmpty(nodeName)
                || !nodeName.StartsWith("j_leg_", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (nodeName.IndexOf("_hip", StringComparison.OrdinalIgnoreCase) >= 0
                || nodeName.IndexOf("_knee", StringComparison.OrdinalIgnoreCase) >= 0
                || nodeName.IndexOf("_ankle", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return true;
        }

        public void Bind(
            Transform root,
            float strideRadPerMeter = DefaultStrideRadPerMeter,
            float maxSwingDeg = DefaultMaxSwingDeg)
        {
            _legs.Clear();
            _stridePhaseRad = 0f;
            _gaitWeight = 0f;
            _wasSettled = true;
            _strideRadPerMeter = Mathf.Max(0.5f, strideRadPerMeter);
            _maxSwingDeg = Mathf.Clamp(maxSwingDeg, 2f, 45f);

            if (root == null || LeggedIkGaitSystem.HasValidHexapodRig(root))
            {
                return;
            }

            Transform modelSpace = ResolveModelSpaceRoot(root);
            var candidates = new List<Transform>(8);
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root)
                {
                    continue;
                }

                if (IsQuadrupedLegJointName(t.name))
                {
                    candidates.Add(t);
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            // Deduplicate nested leg joints: if a parent leg joint is already matched, skip its descendant.
            var candidateSet = new HashSet<Transform>(candidates);
            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                bool hasLegAncestor = false;
                Transform p = t.parent;
                while (p != null && p != root)
                {
                    if (candidateSet.Contains(p))
                    {
                        hasLegAncestor = true;
                        break;
                    }
                    p = p.parent;
                }

                if (hasLegAncestor)
                {
                    continue;
                }

                Vector3 localPos = modelSpace.InverseTransformPoint(t.position);
                bool isFront = InferIsFront(t.name, localPos.x);
                bool isLeft = InferIsLeft(t.name, localPos.z);

                // Diagonal alternating trot pairing: (FL + RR) at phase 0, (FR + RL) at phase PI.
                bool groupA = isFront == isLeft;
                _legs.Add(new LegSlot
                {
                    Node = t,
                    BaseLocalRotation = t.localRotation,
                    PhaseOffsetRad = groupA ? 0f : Mathf.PI,
                    SideSign = isLeft ? 1f : -1f,
                    LastAppliedSwingDeg = float.NaN,
                    LastAppliedRollDeg = float.NaN,
                });
            }
        }

        public void CollectClaimedTransforms(HashSet<Transform> target)
        {
            if (target == null)
            {
                return;
            }

            for (int i = 0; i < _legs.Count; i++)
            {
                if (_legs[i].Node != null)
                {
                    target.Add(_legs[i].Node);
                }
            }
        }

        public void Update(float dt, in VehicleRigSignals signals, bool applyTransforms = true)
        {
            Update(dt, signals.MoveSpeed, signals.TurnRate, applyTransforms);
        }

        public void Update(float dt, float moveSpeed, float turnRateDegPerSec, bool applyTransforms = true)
        {
            int count = _legs.Count;
            if (count == 0)
            {
                return;
            }

            if (dt > 0f)
            {
                float effectiveSpeed = Mathf.Abs(moveSpeed) + Mathf.Abs(turnRateDegPerSec) * Mathf.Deg2Rad * DefaultTurnCadenceScale;
                bool moving = effectiveSpeed > MovingSpeedThreshold;
                if (moving)
                {
                    float directionSign = moveSpeed < -MovingSpeedThreshold ? -1f : 1f;
                    float cappedSpeed = Mathf.Min(effectiveSpeed, 8f);
                    _stridePhaseRad = Mathf.Repeat(_stridePhaseRad + directionSign * cappedSpeed * _strideRadPerMeter * dt, Mathf.PI * 2f);
                    float targetWeight = Mathf.Clamp01(effectiveSpeed / 0.85f);
                    float alpha = 1f - Mathf.Exp(-dt * DefaultRampUpSpeed);
                    _gaitWeight += (targetWeight - _gaitWeight) * alpha;
                    _wasSettled = false;
                }
                else if (_gaitWeight > 0f)
                {
                    float alpha = 1f - Mathf.Exp(-dt * DefaultReturnSpeed);
                    _gaitWeight += (0f - _gaitWeight) * alpha;
                    if (_gaitWeight < SettledWeightThreshold)
                    {
                        _gaitWeight = 0f;
                    }
                }
            }

            if (!applyTransforms)
            {
                return;
            }

            if (_gaitWeight <= 0f)
            {
                if (!_wasSettled)
                {
                    for (int i = 0; i < count; i++)
                    {
                        LegSlot slot = _legs[i];
                        if (slot.Node != null)
                        {
                            slot.Node.localRotation = slot.BaseLocalRotation;
                        }
                        slot.LastAppliedSwingDeg = 0f;
                        slot.LastAppliedRollDeg = 0f;
                        _legs[i] = slot;
                    }
                    _wasSettled = true;
                }
                return;
            }

            for (int i = 0; i < count; i++)
            {
                LegSlot slot = _legs[i];
                if (slot.Node == null)
                {
                    continue;
                }

                float legPhase = _stridePhaseRad + slot.PhaseOffsetRad;
                // Forward/backward stride swing in X-Y plane around local +Z axis (+X forward, +Y up, +Z left).
                float swingDeg = Mathf.Sin(legPhase) * _maxSwingDeg * _gaitWeight;
                // Subtle outward roll during swing recovery (cos > 0) so lifting feet clear terrain cleanly.
                float lift01 = Mathf.Max(0f, Mathf.Cos(legPhase));
                float rollDeg = lift01 * DefaultLiftSplayDeg * _gaitWeight * slot.SideSign;

                if (float.IsNaN(slot.LastAppliedSwingDeg)
                    || Mathf.Abs(swingDeg - slot.LastAppliedSwingDeg) > 1e-2f
                    || Mathf.Abs(rollDeg - slot.LastAppliedRollDeg) > 1e-2f)
                {
                    slot.LastAppliedSwingDeg = swingDeg;
                    slot.LastAppliedRollDeg = rollDeg;
                    Quaternion swingRot = Quaternion.AngleAxis(swingDeg, Vector3.forward);
                    Quaternion splayRot = Quaternion.AngleAxis(rollDeg, Vector3.right);
                    slot.Node.localRotation = swingRot * splayRot * slot.BaseLocalRotation;
                    _legs[i] = slot;
                }
            }
        }

        public void Reset()
        {
            _stridePhaseRad = 0f;
            _gaitWeight = 0f;
            _wasSettled = true;
            for (int i = 0; i < _legs.Count; i++)
            {
                LegSlot slot = _legs[i];
                slot.LastAppliedSwingDeg = float.NaN;
                slot.LastAppliedRollDeg = float.NaN;
                _legs[i] = slot;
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

        private static bool InferIsFront(string name, float localX)
        {
            if (name.IndexOf("_fl", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_fr", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("front", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (name.IndexOf("_rl", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_rr", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("rear", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return localX >= 0f;
        }

        private static bool InferIsLeft(string name, float localZ)
        {
            if (name.IndexOf("_fl", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_rl", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_l_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.EndsWith("_l", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("left", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (name.IndexOf("_fr", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_rr", StringComparison.OrdinalIgnoreCase) >= 0
                || name.IndexOf("_r_", StringComparison.OrdinalIgnoreCase) >= 0
                || name.EndsWith("_r", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("right", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return localZ >= 0f;
        }
    }
}
