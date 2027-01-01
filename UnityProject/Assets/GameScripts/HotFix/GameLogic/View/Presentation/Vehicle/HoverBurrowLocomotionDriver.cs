using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    /// <summary>
    /// 悬浮与掘进通用行走机构驱动器：
    /// 1) 悬浮机体：低频正弦柔和起伏 + 加减速俯仰倾角；
    /// 2) 掘进机体：识别 cutter / drill / auger / rotary_cutter_head 节点并持续绕前向轴 (+X) 自旋（怠速 + 移速联动）。
    /// </summary>
    public sealed class HoverBurrowLocomotionDriver
    {
        public const float DefaultBobAmplitude = 0.08f;
        public const float DefaultBobHz = 0.65f;
        public const float DefaultPitchGainDegPerAccel = 1.6f;
        public const float DefaultMaxPitchDeg = 7f;
        public const float DefaultIdleSpinDegPerSec = 140f;
        public const float DefaultSpinDegPerMeter = 180f;

        private struct SpinnerSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
            public Vector3 LocalSpinAxis;
        }

        private struct ThrusterSlot
        {
            public Transform Node;
            public Quaternion BaseLocalRotation;
        }

        private readonly List<SpinnerSlot> _spinners = new List<SpinnerSlot>(4);
        private readonly List<ThrusterSlot> _thrusters = new List<ThrusterSlot>(4);
        private Transform _bodyNode;
        private Vector3 _baseBodyLocalPos;
        private Quaternion _baseBodyLocalRot;
        private bool _enableHoverMotion;
        private float _bobAmplitude = DefaultBobAmplitude;
        private float _bobHz = DefaultBobHz;
        private float _phase;
        private float _prevSpeed;
        private float _smoothedPitchDeg;
        private float _spinAngleDeg;
        private float _lastBobOffsetY;
        private float _lastAppliedBobY = float.NaN;
        private float _lastAppliedPitchDeg = float.NaN;
        private float _lastAppliedThrusterTilt = float.NaN;
        private float _lastAppliedSpinDeg = float.NaN;
        private float _idleSpinDegPerSec = DefaultIdleSpinDegPerSec;
        private float _spinDegPerMeter = DefaultSpinDegPerMeter;

        public int SpinnerCount => _spinners.Count;
        public int ThrusterCount => _thrusters.Count;
        public bool HoverMotionEnabled => _enableHoverMotion;
        public float CurrentBobOffsetY => _lastBobOffsetY;
        public float CurrentPitchDeg => _smoothedPitchDeg;
        public float CurrentSpinAngleDeg => _spinAngleDeg;

        public void Bind(
            Transform root,
            Transform bodyNode = null,
            bool enableHoverMotion = true,
            float phaseOffsetRad = 0f,
            float bobAmplitude = DefaultBobAmplitude,
            float bobHz = DefaultBobHz,
            float idleSpinDegPerSec = DefaultIdleSpinDegPerSec,
            float spinDegPerMeter = DefaultSpinDegPerMeter)
        {
            _spinners.Clear();
            _thrusters.Clear();
            _bodyNode = bodyNode != null ? bodyNode : root;
            _baseBodyLocalPos = _bodyNode != null ? _bodyNode.localPosition : Vector3.zero;
            _baseBodyLocalRot = _bodyNode != null ? _bodyNode.localRotation : Quaternion.identity;
            _enableHoverMotion = enableHoverMotion && _bodyNode != null;
            _bobAmplitude = Mathf.Max(0f, bobAmplitude);
            _bobHz = Mathf.Max(0f, bobHz);
            _phase = phaseOffsetRad;
            _prevSpeed = 0f;
            _smoothedPitchDeg = 0f;
            _spinAngleDeg = 0f;
            _lastBobOffsetY = 0f;
            _lastAppliedBobY = float.NaN;
            _lastAppliedPitchDeg = float.NaN;
            _lastAppliedThrusterTilt = float.NaN;
            _lastAppliedSpinDeg = float.NaN;
            _idleSpinDegPerSec = Mathf.Max(0f, idleSpinDegPerSec);
            _spinDegPerMeter = Mathf.Max(0f, spinDegPerMeter);

            if (root == null)
            {
                return;
            }

            Transform modelSpace = (string.Equals(root.name, "ArtAnchor", StringComparison.Ordinal) && root.childCount > 0)
                ? root.GetChild(0)
                : root;
            var candidates = new List<Transform>(4);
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

                if (IsRotaryHeadName(lower))
                {
                    candidates.Add(t);
                }
                // 外置涵道喷口外壳（j_thruster_l/r）保持静态贴合机身，仅旋转内部风扇叶片（j_thruster_fan_*）
            }

            // 若存在 j_drill_spin -> p_drill 等父子嵌套，只旋父关节，避免双倍自旋
            var candidateSet = new HashSet<Transform>(candidates);
            for (int i = 0; i < candidates.Count; i++)
            {
                Transform t = candidates[i];
                bool hasSpinnerAncestor = false;
                Transform p = t.parent;
                while (p != null && p != root)
                {
                    if (candidateSet.Contains(p))
                    {
                        hasSpinnerAncestor = true;
                        break;
                    }
                    p = p.parent;
                }

                if (hasSpinnerAncestor)
                {
                    continue;
                }

                string lowerName = t.name.ToLowerInvariant();
                _spinners.Add(new SpinnerSlot
                {
                    Node = t,
                    BaseLocalRotation = t.localRotation,
                    // 钻头/刀盘绕前向轴 +X 自旋；旋翼 j_rotor_* 与竖直涵道升力扇 j_thruster_fan_* 绕竖轴 +Y 自旋
                    LocalSpinAxis = (lowerName.Contains("rotor") || lowerName.Contains("thruster_fan")) ? Vector3.up : Vector3.right,
                });
            }
        }

        public void Update(float dt, in VehicleRigSignals signals, bool applyTransforms = true)
        {
            Update(dt, signals.MoveSpeed, applyTransforms);
        }

        public void Update(float dt, float moveSpeed, bool applyTransforms = true)
        {
            if (dt > 0f)
            {
                if (_enableHoverMotion && _bodyNode != null)
                {
                    _phase = Mathf.Repeat(_phase + dt * _bobHz * Mathf.PI * 2f, Mathf.PI * 2f);
                    _lastBobOffsetY = Mathf.Sin(_phase) * _bobAmplitude;

                    float rawAccel = (moveSpeed - _prevSpeed) / dt;
                    _prevSpeed = moveSpeed;
                    float targetPitchDeg = Mathf.Clamp(-rawAccel * DefaultPitchGainDegPerAccel, -DefaultMaxPitchDeg, DefaultMaxPitchDeg);
                    float smooth = 1f - Mathf.Exp(-dt * 6f);
                    _smoothedPitchDeg += (targetPitchDeg - _smoothedPitchDeg) * smooth;

                    if (applyTransforms)
                    {
                        if (float.IsNaN(_lastAppliedBobY) || Mathf.Abs(_lastBobOffsetY - _lastAppliedBobY) > 1e-4f)
                        {
                            _lastAppliedBobY = _lastBobOffsetY;
                            _bodyNode.localPosition = _baseBodyLocalPos + new Vector3(0f, _lastBobOffsetY, 0f);
                        }
                        if (float.IsNaN(_lastAppliedPitchDeg) || Mathf.Abs(_smoothedPitchDeg - _lastAppliedPitchDeg) > 1e-3f)
                        {
                            _lastAppliedPitchDeg = _smoothedPitchDeg;
                            // 右乘绕模型局部左轴 +Z 倾斜俯仰（车头 +X 抬头/低头），杜绝在 ModelForwardAlignment=Euler(0,-90,0) 下左乘变成绕前进轴侧滚
                            _bodyNode.localRotation = _baseBodyLocalRot * Quaternion.AngleAxis(_smoothedPitchDeg, Vector3.forward);
                        }

                        if (_thrusters.Count > 0)
                        {
                            float thrusterTilt = Mathf.Clamp(moveSpeed * 3.2f, -15f, 15f);
                            if (float.IsNaN(_lastAppliedThrusterTilt) || Mathf.Abs(thrusterTilt - _lastAppliedThrusterTilt) > 1e-2f)
                            {
                                _lastAppliedThrusterTilt = thrusterTilt;
                                Quaternion tRot = Quaternion.AngleAxis(thrusterTilt, Vector3.forward);
                                for (int i = 0; i < _thrusters.Count; i++)
                                {
                                    ThrusterSlot ts = _thrusters[i];
                                    if (ts.Node != null)
                                    {
                                        ts.Node.localRotation = tRot * ts.BaseLocalRotation;
                                    }
                                }
                            }
                        }
                    }
                }

                if (_spinners.Count > 0)
                {
                    float spinSpeed = _idleSpinDegPerSec + Mathf.Abs(moveSpeed) * _spinDegPerMeter;
                    _spinAngleDeg = Mathf.Repeat(_spinAngleDeg + spinSpeed * dt, 360f);
                }
            }

            if (applyTransforms && _spinners.Count > 0
                && (float.IsNaN(_lastAppliedSpinDeg) || Mathf.Abs(_spinAngleDeg - _lastAppliedSpinDeg) > 1e-3f))
            {
                _lastAppliedSpinDeg = _spinAngleDeg;
                for (int i = 0; i < _spinners.Count; i++)
                {
                    SpinnerSlot slot = _spinners[i];
                    if (slot.Node != null)
                    {
                        slot.Node.localRotation = Quaternion.AngleAxis(_spinAngleDeg, slot.LocalSpinAxis) * slot.BaseLocalRotation;
                    }
                }
            }
        }

        public void Reset()
        {
            _prevSpeed = 0f;
            _smoothedPitchDeg = 0f;
            _spinAngleDeg = 0f;
            _lastBobOffsetY = 0f;
            _lastAppliedBobY = float.NaN;
            _lastAppliedPitchDeg = float.NaN;
            _lastAppliedThrusterTilt = float.NaN;
            _lastAppliedSpinDeg = float.NaN;

            if (_enableHoverMotion && _bodyNode != null)
            {
                _bodyNode.localPosition = _baseBodyLocalPos;
                _bodyNode.localRotation = _baseBodyLocalRot;
            }

            for (int i = 0; i < _thrusters.Count; i++)
            {
                ThrusterSlot ts = _thrusters[i];
                if (ts.Node != null)
                {
                    ts.Node.localRotation = ts.BaseLocalRotation;
                }
            }

            for (int i = 0; i < _spinners.Count; i++)
            {
                SpinnerSlot slot = _spinners[i];
                if (slot.Node != null)
                {
                    slot.Node.localRotation = slot.BaseLocalRotation;
                }
            }
        }

        public static bool IsRotaryHeadName(string lowerName)
        {
            if (string.IsNullOrEmpty(lowerName)
                || lowerName.EndsWith("_base", StringComparison.Ordinal)
                || lowerName.StartsWith("mch_", StringComparison.Ordinal)
                || lowerName.StartsWith("enm_", StringComparison.Ordinal)
                || lowerName.StartsWith("bos_", StringComparison.Ordinal)
                || lowerName.StartsWith("tur_", StringComparison.Ordinal)
                || lowerName.StartsWith("bld_", StringComparison.Ordinal)
                || lowerName.StartsWith("lgs_", StringComparison.Ordinal)
                || lowerName.StartsWith("env_", StringComparison.Ordinal)
                || lowerName.StartsWith("itm_", StringComparison.Ordinal))
            {
                return false;
            }
            return lowerName.Contains("cutter")
                   || lowerName.Contains("drill")
                   || lowerName.Contains("auger")
                   || lowerName.Contains("rotary_cutter_head")
                   || lowerName.Contains("j_rotor")
                   || lowerName.Contains("thruster_fan");
        }
    }
}
