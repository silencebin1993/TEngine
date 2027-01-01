using System;
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation.Vehicle
{
    public enum LocomotionKind
    {
        Wheeled = 0,
        Tracked = 1,
        LeggedVat = 2,
        HoverBurrow = 3,
        LeggedIk = 4,
        Quadruped = 5,
    }

    /// <summary>
    /// 四大类通用行走机构驱动协调模块（归属 pl.vehground 开关）：
    /// 可挂入 PresentationHostBridge.GameModulesTable 随帧统一驱动登记机器/敌方车辆，
    /// 也可由 VehicleDynamicsLab 直接调用 UpdateAll(dt)。支持复合底盘（履带+钻头）、O(1) RebindKey
    /// 与面向敌方单位的零 GC Transform 差分速度/转向估算器；无登记车辆时严格零 GC。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class LocomotionDriverModule : IPresentationModule
    {
        private const float TeleportSpeedLimit = 25f;
        private const float EstimatorWheelbase = 1.1f;

        private sealed class VehicleEntry
        {
            public int Key;
            public Transform Root;
            public Transform PoseTransform;
            public Transform ModelTransform;
            public LocomotionKind Kind;
            public WheeledLocomotionDriver Wheeled;
            public TrackedLocomotionDriver Tracked;
            public LeggedVatDriver Legged;
            public HoverBurrowLocomotionDriver HoverBurrow;
            public QuadrupedLegLocomotionDriver Quadruped;
            public ChassisDeformationRig DeformRig;
            public bool HasSyntheticSignals;
            public VehicleRigSignals SyntheticSignals;
            public bool HasLastPose;
            public Vector3 LastWorldPos;
            public Vector3 LastForwardXZ;
            public float SmoothedSpeed;
            public float SmoothedTurnRate;
        }

        private readonly List<VehicleEntry> _entries = new List<VehicleEntry>(32);
        private readonly Dictionary<int, int> _indexOfKey = new Dictionary<int, int>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private bool _hasFrustum;
        private double _lastTime = double.NaN;

        public static LocomotionDriverModule ActiveInstance { get; private set; }

        public string Id => PresentationFeatureRegistry.VehGroundId;
        public int Count => _entries.Count;

        public bool ContainsKey(int key) => _indexOfKey.ContainsKey(key);

        public bool TryGetTrackedDriver(int key, out TrackedLocomotionDriver driver)
        {
            if (_indexOfKey.TryGetValue(key, out int idx) && _entries[idx].Tracked != null)
            {
                driver = _entries[idx].Tracked;
                return true;
            }

            driver = null;
            return false;
        }

        public bool TryGetWheeledDriver(int key, out WheeledLocomotionDriver driver)
        {
            if (_indexOfKey.TryGetValue(key, out int idx) && _entries[idx].Wheeled != null)
            {
                driver = _entries[idx].Wheeled;
                return true;
            }

            driver = null;
            return false;
        }

        public bool TryGetHoverBurrowDriver(int key, out HoverBurrowLocomotionDriver driver)
        {
            if (_indexOfKey.TryGetValue(key, out int idx) && _entries[idx].HoverBurrow != null)
            {
                driver = _entries[idx].HoverBurrow;
                return true;
            }

            driver = null;
            return false;
        }

        public bool TryGetQuadrupedDriver(int key, out QuadrupedLegLocomotionDriver driver)
        {
            if (_indexOfKey.TryGetValue(key, out int idx) && _entries[idx].Quadruped != null)
            {
                driver = _entries[idx].Quadruped;
                return true;
            }

            driver = null;
            return false;
        }

        public void RegisterWheeled(
            int key,
            Transform root,
            float wheelRadius = WheeledLocomotionDriver.DefaultWheelRadius,
            float halfLength = 1.0f,
            float halfWidth = 0.75f)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            Transform modelRoot = ResolveModelTransform(root);
            var driver = new WheeledLocomotionDriver();
            driver.Bind(modelRoot, wheelRadius);
            var deform = new ChassisDeformationRig();
            deform.Bind(modelRoot, ChassisDeformKind.Wheeled, createWheeledAxleLinks: true, halfLength: halfLength, halfWidth: halfWidth);
            AddEntry(CreateEntry(key, root, LocomotionKind.Wheeled, wheeled: driver, deform: deform));
        }

        public void RegisterTracked(
            int key,
            Transform root,
            float wheelRadius = TrackedLocomotionDriver.DefaultWheelRadius,
            float trackHalfWidth = TrackedLocomotionDriver.DefaultTrackHalfWidth,
            float halfLength = 1.0f,
            float halfWidth = 0.75f)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            Transform modelRoot = ResolveModelTransform(root);
            var driver = new TrackedLocomotionDriver();
            driver.Bind(modelRoot, wheelRadius, trackHalfWidth);
            var deform = new ChassisDeformationRig();
            deform.Bind(modelRoot, ChassisDeformKind.Tracked, createWheeledAxleLinks: true, halfLength: halfLength, halfWidth: halfWidth);
            AddEntry(CreateEntry(key, root, LocomotionKind.Tracked, tracked: driver, deform: deform));
        }

        public void RegisterLeggedVat(
            int key,
            Renderer targetRenderer,
            float phase,
            bool usingMergedVat = true,
            float nominalWalkSpeed = LeggedVatDriver.DefaultNominalWalkSpeed,
            float halfLength = 1.395f,
            float halfWidth = 1.64f)
        {
            Unregister(key);
            if (targetRenderer == null)
            {
                return;
            }

            var driver = new LeggedVatDriver();
            driver.Bind(targetRenderer, phase, usingMergedVat, nominalWalkSpeed);
            var deform = new ChassisDeformationRig();
            deform.Bind(ResolveModelTransform(targetRenderer.transform), ChassisDeformKind.LeggedVat, createWheeledAxleLinks: true, leggedVatRenderer: targetRenderer, halfLength: halfLength, halfWidth: halfWidth);
            AddEntry(CreateEntry(key, targetRenderer.transform, LocomotionKind.LeggedVat, legged: driver, deform: deform));
        }

        /// <summary>
        /// 登记实战真锁脚六足（保留原生 18 关节与 19 个共享材质节点，走 LeggedIkGaitSystem Burst 2-Link IK，不挂接 ChassisDeformationRig VAT 偏移）。
        /// </summary>
        public bool RegisterLeggedIk(int key, Transform root, Transform modelNode = null)
        {
            Unregister(key);
            if (root == null)
            {
                return false;
            }

            Transform resolvedModel = modelNode != null ? modelNode : ResolveModelTransform(root);
            if (!LeggedIkGaitSystem.Register(key, root, resolvedModel, this))
            {
                return false;
            }

            AddEntry(CreateEntry(key, root, LocomotionKind.LeggedIk, deform: null));
            return true;
        }

        public void RegisterHoverBurrow(
            int key,
            Transform root,
            Transform bodyNode = null,
            bool enableHoverMotion = true,
            float phaseOffsetRad = 0f,
            float bobAmplitude = HoverBurrowLocomotionDriver.DefaultBobAmplitude,
            float bobHz = HoverBurrowLocomotionDriver.DefaultBobHz,
            float idleSpinDegPerSec = HoverBurrowLocomotionDriver.DefaultIdleSpinDegPerSec,
            float spinDegPerMeter = HoverBurrowLocomotionDriver.DefaultSpinDegPerMeter,
            float halfLength = 1.575f,
            float halfWidth = 1.24f)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            Transform modelRoot = ResolveModelTransform(root);
            var driver = new HoverBurrowLocomotionDriver();
            driver.Bind(modelRoot, bodyNode ?? modelRoot, enableHoverMotion, phaseOffsetRad, bobAmplitude, bobHz, idleSpinDegPerSec, spinDegPerMeter);
            var deform = new ChassisDeformationRig();
            deform.Bind(modelRoot, ChassisDeformKind.Hover, createWheeledAxleLinks: true, halfLength: halfLength, halfWidth: halfWidth);
            AddEntry(CreateEntry(key, root, LocomotionKind.HoverBurrow, hoverBurrow: driver, deform: deform));
        }

        /// <summary>
        /// 登记四足/多足步行敌军（对角交替步态，按移速相位摆腿，停步平滑归位，零 GC）。
        /// </summary>
        public QuadrupedLegLocomotionDriver RegisterQuadruped(
            int key,
            Transform root,
            float strideRadPerMeter = QuadrupedLegLocomotionDriver.DefaultStrideRadPerMeter,
            float maxSwingDeg = QuadrupedLegLocomotionDriver.DefaultMaxSwingDeg)
        {
            Unregister(key);
            if (root == null)
            {
                return null;
            }

            var driver = new QuadrupedLegLocomotionDriver();
            driver.Bind(root, strideRadPerMeter, maxSwingDeg);
            if (driver.LegCount == 0)
            {
                return null;
            }

            AddEntry(CreateEntry(key, root, LocomotionKind.Quadruped, quadruped: driver, deform: null));
            return driver;
        }

        /// <summary>
        /// 为已登记底盘（如掘进车 mch_player_burrow_base）叠加前钻头/刀盘自旋驱动器，与履带驱动并行更新；
        /// 若该键尚未登记，则退化为常规 RegisterHoverBurrow。
        /// </summary>
        public void AttachHoverBurrowSpinner(
            int key,
            Transform root,
            Transform bodyNode = null,
            bool enableHoverMotion = false,
            float phaseOffsetRad = 0f,
            float bobAmplitude = HoverBurrowLocomotionDriver.DefaultBobAmplitude,
            float bobHz = HoverBurrowLocomotionDriver.DefaultBobHz,
            float idleSpinDegPerSec = HoverBurrowLocomotionDriver.DefaultIdleSpinDegPerSec,
            float spinDegPerMeter = HoverBurrowLocomotionDriver.DefaultSpinDegPerMeter)
        {
            if (root == null)
            {
                return;
            }

            if (!_indexOfKey.TryGetValue(key, out int idx))
            {
                RegisterHoverBurrow(key, root, bodyNode, enableHoverMotion, phaseOffsetRad, bobAmplitude, bobHz, idleSpinDegPerSec, spinDegPerMeter);
                return;
            }

            VehicleEntry entry = _entries[idx];
            entry.HoverBurrow?.Reset();
            Transform modelRoot = ResolveModelTransform(root);
            var driver = new HoverBurrowLocomotionDriver();
            driver.Bind(modelRoot, bodyNode ?? modelRoot, enableHoverMotion, phaseOffsetRad, bobAmplitude, bobHz, idleSpinDegPerSec, spinDegPerMeter);
            entry.HoverBurrow = driver;
        }

        /// <summary>
        /// O(1) 零 GC 重绑登记键（用于缓存命中导致 OnArtDressed 先于 AttachView 触发时，把临时 InstanceID 切到真实 LogicId）。
        /// 完整保留已绑定驱动实例，不重新扫描节点。
        /// </summary>
        public bool RebindKey(int oldKey, int newKey)
        {
            if (oldKey == newKey || !_indexOfKey.TryGetValue(oldKey, out int idx))
            {
                return false;
            }

            if (_indexOfKey.ContainsKey(newKey))
            {
                Unregister(newKey);
                if (!_indexOfKey.TryGetValue(oldKey, out idx))
                {
                    return false;
                }
            }

            VehicleEntry entry = _entries[idx];
            if (entry.Kind == LocomotionKind.LeggedIk)
            {
                LeggedIkGaitSystem.RebindKey(oldKey, newKey);
            }
            _indexOfKey.Remove(oldKey);
            entry.Key = newKey;
            _indexOfKey[newKey] = idx;
            return true;
        }

        public bool SetSyntheticSignals(int key, in VehicleRigSignals signals)
        {
            if (!_indexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            VehicleEntry entry = _entries[idx];
            entry.HasSyntheticSignals = true;
            entry.SyntheticSignals = signals;
            return true;
        }

        public bool ClearSyntheticSignals(int key)
        {
            if (!_indexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            _entries[idx].HasSyntheticSignals = false;
            return true;
        }

        public bool Unregister(int key)
        {
            if (!_indexOfKey.TryGetValue(key, out int idx))
            {
                return false;
            }

            VehicleEntry removed = _entries[idx];
            ResetEntry(removed);
            if (removed.Kind == LocomotionKind.LeggedIk)
            {
                LeggedIkGaitSystem.Unregister(removed.Key, this);
            }
            removed.DeformRig?.Dispose();
            removed.DeformRig = null;
            _indexOfKey.Remove(key);

            int last = _entries.Count - 1;
            if (idx != last)
            {
                VehicleEntry moved = _entries[last];
                _entries[idx] = moved;
                _indexOfKey[moved.Key] = idx;
            }

            _entries.RemoveAt(last);
            return true;
        }

        public void Clear()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                VehicleEntry entry = _entries[i];
                ResetEntry(entry);
                if (entry.Kind == LocomotionKind.LeggedIk)
                {
                    LeggedIkGaitSystem.Unregister(entry.Key, this);
                }
                entry.DeformRig?.Dispose();
                entry.DeformRig = null;
            }

            _entries.Clear();
            _indexOfKey.Clear();
            _lastTime = double.NaN;
        }

        public void OnEnable()
        {
            _lastTime = double.NaN;
            ActiveInstance = this;
        }

        public void OnDisable()
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                ResetEntry(_entries[i]);
            }

            _lastTime = double.NaN;
            if (ReferenceEquals(ActiveInstance, this))
            {
                ActiveInstance = null;
            }
        }

        public void Rebuild(RebuildReason reason)
        {
            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                PurgeDestroyed();
                for (int i = 0; i < _entries.Count; i++)
                {
                    ResetEntry(_entries[i]);
                }
                _lastTime = double.NaN;
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_entries.Count == 0)
            {
                _lastTime = frame.SmoothGameSeconds;
                return;
            }

            double now = frame.SmoothGameSeconds;
            float dt = double.IsNaN(_lastTime) ? 0f : Mathf.Max(0f, (float)(now - _lastTime));
            _lastTime = now;

            if (dt <= 0f)
            {
                return;
            }

            if (frame.Camera != null)
            {
                GeometryUtility.CalculateFrustumPlanes(frame.Camera, _frustumPlanes);
                _hasFrustum = true;
            }
            else
            {
                _hasFrustum = false;
            }
            UpdateAll(dt);
            _hasFrustum = false;
        }

        private bool IsVisible(Vector3 worldPos, float radius)
        {
            if (!_hasFrustum)
            {
                return true;
            }
            for (int p = 0; p < 6; p++)
            {
                if (_frustumPlanes[p].GetDistanceToPoint(worldPos) < -radius)
                {
                    return false;
                }
            }
            return true;
        }

        public bool TryGetDeformationRig(int key, out ChassisDeformationRig rig)
        {
            if (_indexOfKey.TryGetValue(key, out int idx) && _entries[idx].DeformRig != null)
            {
                rig = _entries[idx].DeformRig;
                return true;
            }

            rig = null;
            return false;
        }

        public void UpdateAll(float dt)
        {
            VehicleGroundModule ground = VehicleGroundModule.Owner;
            Func<float, float, float> extGroundSampler = VehicleGroundModule.GlobalExternalHeightSampler;
            bool hasExternalGround = extGroundSampler != null;
            bool hasNonFlatGround = !hasExternalGround && ground != null && !ground.ActiveSampler.IsFlat;
            MicroReliefSurfaceSampler sampler = hasNonFlatGround ? ground.ActiveSampler : MicroReliefSurfaceSampler.Flat;
            bool anyLeggedIk = false;

            for (int i = 0; i < _entries.Count; i++)
            {
                VehicleEntry entry = _entries[i];
                if (entry.Root == null)
                {
                    continue;
                }

                if (entry.Kind == LocomotionKind.LeggedIk)
                {
                    anyLeggedIk = true;
                    if (entry.HasSyntheticSignals)
                    {
                        LeggedIkGaitSystem.SetBodySignals(entry.Key, entry.SyntheticSignals.MoveSpeed, entry.SyntheticSignals.TurnRate);
                    }
                    else if (VehicleRigSystem.TryGetSignals(entry.Key, out VehicleRigSignals rigSignals))
                    {
                        LeggedIkGaitSystem.SetBodySignals(entry.Key, rigSignals.MoveSpeed, rigSignals.TurnRate);
                    }
                    else
                    {
                        // 无 Rig 信号时交由 LeggedIkGaitSystem 基于真实 Transform 做零延迟差分
                        LeggedIkGaitSystem.ClearKinematicInput(entry.Key);
                    }
                    continue;
                }

                VehicleRigSignals signals;
                if (entry.HasSyntheticSignals)
                {
                    signals = entry.SyntheticSignals;
                }
                else if (VehicleRigSystem.TryGetSignals(entry.Key, out signals))
                {
                    entry.HasLastPose = false;
                }
                else
                {
                    signals = EstimateSignalsFromTransform(entry, dt);
                }

                bool visible = !_hasFrustum || IsVisible((entry.PoseTransform != null ? entry.PoseTransform : entry.Root).position, 4.5f);
                entry.Wheeled?.Update(dt, in signals, visible);
                entry.Tracked?.Update(dt, in signals, visible);
                entry.Legged?.Update(dt, in signals);
                entry.HoverBurrow?.Update(dt, in signals, visible);
                entry.Quadruped?.Update(dt, in signals, visible);

                if (visible && entry.DeformRig != null)
                {
                    if (hasExternalGround)
                    {
                        entry.DeformRig.Update(dt, extGroundSampler);
                    }
                    else if (hasNonFlatGround || entry.DeformRig.HasResidual)
                    {
                        entry.DeformRig.Update(dt, in sampler);
                    }
                }
            }

            if (anyLeggedIk && !LeggedIkGaitModule.IsOwnerActive)
            {
                LeggedIkGaitSystem.StepAll(dt);
            }
        }

        private static VehicleRigSignals EstimateSignalsFromTransform(VehicleEntry entry, float dt)
        {
            Transform poseTf = entry.PoseTransform != null ? entry.PoseTransform : entry.Root;
            Transform modelTf = entry.ModelTransform != null ? entry.ModelTransform : entry.Root;
            Vector3 pos = poseTf.position;
            Vector3 fwd = modelTf.right;
            fwd.y = 0f;
            float fwdLenSq = fwd.sqrMagnitude;
            if (fwdLenSq > 1e-6f)
            {
                fwd /= Mathf.Sqrt(fwdLenSq);
            }
            else
            {
                fwd = Vector3.forward;
            }

            if (!entry.HasLastPose || dt <= 1e-5f)
            {
                entry.HasLastPose = true;
                entry.LastWorldPos = pos;
                entry.LastForwardXZ = fwd;
                entry.SmoothedSpeed = 0f;
                entry.SmoothedTurnRate = 0f;
                return default;
            }

            Vector3 delta = pos - entry.LastWorldPos;
            delta.y = 0f;
            float dist = delta.magnitude;
            float planarSpeed = dist / dt;
            float rawYawRate = Vector3.SignedAngle(entry.LastForwardXZ, fwd, Vector3.up) / dt;

            entry.LastWorldPos = pos;
            entry.LastForwardXZ = fwd;

            if (planarSpeed > TeleportSpeedLimit || dt > 0.5f)
            {
                entry.SmoothedSpeed = 0f;
                entry.SmoothedTurnRate = 0f;
                return default;
            }

            float signedProj = Vector3.Dot(delta, fwd) / dt;
            bool isTurning = Mathf.Abs(rawYawRate) > 1f;
            float rawSpeed;
            if (!isTurning && (Mathf.Abs(signedProj) < planarSpeed * 0.85f
                               || (signedProj < 0f && Quaternion.Angle(poseTf.rotation, Quaternion.identity) < 0.5f)))
            {
                // 未驱动旋转的敌军（仅 _combat.BindView 改写位置）按平移速率提供正向前进线速
                rawSpeed = planarSpeed;
            }
            else
            {
                rawSpeed = signedProj;
            }

            float alpha = 1f - Mathf.Exp(-dt * 12f);
            entry.SmoothedSpeed += (rawSpeed - entry.SmoothedSpeed) * alpha;
            entry.SmoothedTurnRate += (rawYawRate - entry.SmoothedTurnRate) * alpha;

            float steer = Mathf.Rad2Deg * Mathf.Atan2(
                entry.SmoothedTurnRate * Mathf.Deg2Rad * EstimatorWheelbase,
                Mathf.Max(Mathf.Abs(entry.SmoothedSpeed), 0.5f));
            return new VehicleRigSignals
            {
                MoveSpeed = entry.SmoothedSpeed,
                TurnRate = entry.SmoothedTurnRate,
                SteerAngle = Mathf.Clamp(steer, -35f, 35f),
            };
        }

        private static VehicleEntry CreateEntry(
            int key,
            Transform root,
            LocomotionKind kind,
            WheeledLocomotionDriver wheeled = null,
            TrackedLocomotionDriver tracked = null,
            LeggedVatDriver legged = null,
            HoverBurrowLocomotionDriver hoverBurrow = null,
            QuadrupedLegLocomotionDriver quadruped = null,
            ChassisDeformationRig deform = null)
        {
            Transform poseTf = root.parent != null ? root.parent : root;
            Transform modelTf = ResolveModelTransform(root);
            return new VehicleEntry
            {
                Key = key,
                Root = root,
                PoseTransform = poseTf,
                ModelTransform = modelTf,
                Kind = kind,
                Wheeled = wheeled,
                Tracked = tracked,
                Legged = legged,
                HoverBurrow = hoverBurrow,
                Quadruped = quadruped,
                DeformRig = deform,
            };
        }

        private static Transform ResolveModelTransform(Transform root)
        {
            if (root != null && string.Equals(root.name, "ArtAnchor", StringComparison.Ordinal) && root.childCount > 0)
            {
                return root.GetChild(0);
            }

            return root;
        }

        private void AddEntry(VehicleEntry entry)
        {
            _indexOfKey[entry.Key] = _entries.Count;
            _entries.Add(entry);
        }

        private void PurgeDestroyed()
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Root == null)
                {
                    Unregister(_entries[i].Key);
                }
            }
        }

        private static void ResetEntry(VehicleEntry entry)
        {
            entry.HasLastPose = false;
            entry.SmoothedSpeed = 0f;
            entry.SmoothedTurnRate = 0f;
            entry.Wheeled?.Reset();
            entry.Tracked?.Reset();
            entry.Legged?.Reset();
            entry.HoverBurrow?.Reset();
            entry.Quadruped?.Reset();
            entry.DeformRig?.Reset();
            if (entry.Kind == LocomotionKind.LeggedIk)
            {
                LeggedIkGaitSystem.ClearKinematicInput(entry.Key);
            }
        }
    }
}
