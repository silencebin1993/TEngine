using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    /// <summary>
    /// 履带式行走机构驱动器：按 MoveSpeed 与 TurnRate 计算左右履带差速滚速，
    /// 同步驱动两侧负重轮/主动轮/诱导轮节点滚动（不做昂贵逐片履带网格形变）。
    /// 遵循正式 Prefab 轴向：+X 为车头前向、+Z 为左、-Z 为右、+Y 为上。
    /// </summary>
    public sealed class TrackedLocomotionDriver
    {
        public const float DefaultWheelRadius = 0.22f;
        public const float DefaultTrackHalfWidth = 0.56f;

        private struct RollerSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
            public Vector3 BaseLocalPosition;
            public bool IsLeft;
            public bool IsTrackShell;
        }

        private readonly List<RollerSlot> _rollers = new List<RollerSlot>(12);
        private float _wheelRadius = DefaultWheelRadius;
        private float _trackHalfWidth = DefaultTrackHalfWidth;
        private float _leftRollDeg;
        private float _rightRollDeg;
        private float _leftSpeed;
        private float _rightSpeed;
        private int _trackAssemblyCount;

        public int RollerCount => _rollers.Count;
        public int TrackAssemblyCount => _trackAssemblyCount;
        public float LeftSpeed => _leftSpeed;
        public float RightSpeed => _rightSpeed;
        public float LeftRollAngleDeg => _leftRollDeg;
        public float RightRollAngleDeg => _rightRollDeg;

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
            _rollers.Clear();
            _trackAssemblyCount = 0;
            _leftRollDeg = 0f;
            _rightRollDeg = 0f;
            _leftSpeed = 0f;
            _rightSpeed = 0f;
            _wheelRadius = Mathf.Max(0.05f, wheelRadius);
            _trackHalfWidth = Mathf.Max(0.1f, trackHalfWidth);

            if (root == null)
            {
                return;
            }

            var candidates = new List<Transform>(12);
            Transform[] all = root.GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < all.Length; i++)
            {
                Transform t = all[i];
                if (t == null || t == root)
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                if (lower.StartsWith("skt_", StringComparison.Ordinal))
                {
                    continue;
                }

                if (lower.Contains("p_track"))
                {
                    _trackAssemblyCount++;
                    continue;
                }

                if (lower.StartsWith("j_track", StringComparison.Ordinal))
                {
                    _trackAssemblyCount++;
                    candidates.Add(t);
                    continue;
                }

                if (IsRollerName(lower))
                {
                    candidates.Add(t);
                }
            }

            var candidateSet = new HashSet<Transform>(candidates);
            var parentsWithSpinChild = new HashSet<Transform>();
            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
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

            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                if (parentsWithSpinChild.Contains(t))
                {
                    continue;
                }

                string lower = t.name.ToLowerInvariant();
                bool isTrackShell = lower.StartsWith("j_track", StringComparison.Ordinal);
                bool isLeft = InferIsLeft(lower, root.InverseTransformPoint(t.position).z);
                _rollers.Add(new RollerSlot
                {
                    Node = t,
                    BaseLocalRotation = t.localRotation,
                    BaseLocalPosition = t.localPosition,
                    IsLeft = isLeft,
                    IsTrackShell = isTrackShell,
                });
            }
        }

        public void Update(float dt, in VehicleRigSignals signals)
        {
            Update(dt, signals.MoveSpeed, signals.TurnRate);
        }

        public void Update(float dt, float moveSpeed, float turnRateDegPerSec)
        {
            ComputeDifferentialSpeeds(moveSpeed, turnRateDegPerSec, _trackHalfWidth, out _leftSpeed, out _rightSpeed);

            if (dt > 0f)
            {
                float radToDegInvR = Mathf.Rad2Deg / _wheelRadius;
                // 前进 +X 对应绕 +Z 负向滚动
                _leftRollDeg = Mathf.Repeat(_leftRollDeg - _leftSpeed * dt * radToDegInvR, 360f);
                _rightRollDeg = Mathf.Repeat(_rightRollDeg - _rightSpeed * dt * radToDegInvR, 360f);
            }

            if (_rollers.Count == 0)
            {
                return;
            }

            Quaternion leftRot = Quaternion.AngleAxis(_leftRollDeg, Vector3.forward);
            Quaternion rightRot = Quaternion.AngleAxis(_rightRollDeg, Vector3.forward);

            for (int i = 0; i < _rollers.Count; i++)
            {
                RollerSlot slot = _rollers[i];
                if (slot.Node == null)
                {
                    continue;
                }
                if (slot.IsTrackShell)
                {
                    // 整体履带总成节点（如 mch_player_tracked_base 的 j_track_l/r）：按该侧履带线速度输出细微履带节拍机械微振（≤ 4mm）
                    float sideSpeed = slot.IsLeft ? _leftSpeed : _rightSpeed;
                    float sidePhase = (slot.IsLeft ? _leftRollDeg : _rightRollDeg) * Mathf.Deg2Rad * 2f;
                    float vib = Mathf.Abs(sideSpeed) > 0.05f ? Mathf.Sin(sidePhase) * 0.004f * Mathf.Clamp01(Mathf.Abs(sideSpeed) / 1.5f) : 0f;
                    slot.Node.localPosition = slot.BaseLocalPosition + new Vector3(0f, vib, 0f);
                }
                else
                {
                    slot.Node.localRotation = (slot.IsLeft ? leftRot : rightRot) * slot.BaseLocalRotation;
                }
            }
        }

        public void Reset()
        {
            _leftRollDeg = 0f;
            _rightRollDeg = 0f;
            _leftSpeed = 0f;
            _rightSpeed = 0f;
            for (int i = 0; i < _rollers.Count; i++)
            {
                RollerSlot slot = _rollers[i];
                if (slot.Node != null)
                {
                    slot.Node.localRotation = slot.BaseLocalRotation;
                    if (slot.IsTrackShell)
                    {
                        slot.Node.localPosition = slot.BaseLocalPosition;
                    }
                }
            }
        }

        private static bool IsRollerName(string lower)
        {
            return lower.Contains("wheel")
                   || lower.Contains("roller")
                   || lower.Contains("sprocket")
                   || lower.Contains("idler");
        }

        private static bool InferIsLeft(string lower, float localZ)
        {
            if (lower.Contains("_fl") || lower.Contains("_ml") || lower.Contains("_rl") || lower.Contains("_l") || lower.Contains("left"))
            {
                return true;
            }
            if (lower.Contains("_fr") || lower.Contains("_mr") || lower.Contains("_rr") || lower.Contains("_r") || lower.Contains("right"))
            {
                return false;
            }
            return localZ >= 0f;
        }
    }
}
