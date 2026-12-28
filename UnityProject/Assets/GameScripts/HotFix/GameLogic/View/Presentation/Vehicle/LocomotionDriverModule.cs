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
    }

    /// <summary>
    /// 四大类通用行走机构驱动协调模块（归属 pl.vehground 开关）：
    /// 可挂入 PresentationHostBridge.GameModulesTable 随帧统一驱动登记机器/敌方车辆，
    /// 也可由 VehicleDynamicsLab 直接调用 UpdateAll(dt)。无登记车辆时严格零 GC。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class LocomotionDriverModule : IPresentationModule
    {
        private sealed class VehicleEntry
        {
            public int Key;
            public Transform Root;
            public LocomotionKind Kind;
            public WheeledLocomotionDriver Wheeled;
            public TrackedLocomotionDriver Tracked;
            public LeggedVatDriver Legged;
            public HoverBurrowLocomotionDriver HoverBurrow;
            public bool HasSyntheticSignals;
            public VehicleRigSignals SyntheticSignals;
        }

        private readonly List<VehicleEntry> _entries = new List<VehicleEntry>(32);
        private readonly Dictionary<int, int> _indexOfKey = new Dictionary<int, int>(32);
        private double _lastTime = double.NaN;

        public static LocomotionDriverModule ActiveInstance { get; private set; }

        public string Id => PresentationFeatureRegistry.VehGroundId;
        public int Count => _entries.Count;

        public void RegisterWheeled(int key, Transform root, float wheelRadius = WheeledLocomotionDriver.DefaultWheelRadius)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            var driver = new WheeledLocomotionDriver();
            driver.Bind(root, wheelRadius);
            AddEntry(new VehicleEntry
            {
                Key = key,
                Root = root,
                Kind = LocomotionKind.Wheeled,
                Wheeled = driver,
            });
        }

        public void RegisterTracked(
            int key,
            Transform root,
            float wheelRadius = TrackedLocomotionDriver.DefaultWheelRadius,
            float trackHalfWidth = TrackedLocomotionDriver.DefaultTrackHalfWidth)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            var driver = new TrackedLocomotionDriver();
            driver.Bind(root, wheelRadius, trackHalfWidth);
            AddEntry(new VehicleEntry
            {
                Key = key,
                Root = root,
                Kind = LocomotionKind.Tracked,
                Tracked = driver,
            });
        }

        public void RegisterLeggedVat(
            int key,
            Renderer targetRenderer,
            float phase,
            bool usingMergedVat = true,
            float nominalWalkSpeed = LeggedVatDriver.DefaultNominalWalkSpeed)
        {
            Unregister(key);
            if (targetRenderer == null)
            {
                return;
            }

            var driver = new LeggedVatDriver();
            driver.Bind(targetRenderer, phase, usingMergedVat, nominalWalkSpeed);
            AddEntry(new VehicleEntry
            {
                Key = key,
                Root = targetRenderer.transform,
                Kind = LocomotionKind.LeggedVat,
                Legged = driver,
            });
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
            float spinDegPerMeter = HoverBurrowLocomotionDriver.DefaultSpinDegPerMeter)
        {
            Unregister(key);
            if (root == null)
            {
                return;
            }

            var driver = new HoverBurrowLocomotionDriver();
            driver.Bind(root, bodyNode, enableHoverMotion, phaseOffsetRad, bobAmplitude, bobHz, idleSpinDegPerSec, spinDegPerMeter);
            AddEntry(new VehicleEntry
            {
                Key = key,
                Root = root,
                Kind = LocomotionKind.HoverBurrow,
                HoverBurrow = driver,
            });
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
                ResetEntry(_entries[i]);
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

            UpdateAll(dt);
        }

        public void UpdateAll(float dt)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                VehicleEntry entry = _entries[i];
                if (entry.Root == null)
                {
                    continue;
                }

                VehicleRigSignals signals;
                if (entry.HasSyntheticSignals)
                {
                    signals = entry.SyntheticSignals;
                }
                else if (!VehicleRigSystem.TryGetSignals(entry.Key, out signals))
                {
                    signals = default;
                }

                switch (entry.Kind)
                {
                    case LocomotionKind.Wheeled:
                        entry.Wheeled?.Update(dt, in signals);
                        break;
                    case LocomotionKind.Tracked:
                        entry.Tracked?.Update(dt, in signals);
                        break;
                    case LocomotionKind.LeggedVat:
                        entry.Legged?.Update(dt, in signals);
                        break;
                    case LocomotionKind.HoverBurrow:
                        entry.HoverBurrow?.Update(dt, in signals);
                        break;
                }
            }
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
            entry.Wheeled?.Reset();
            entry.Tracked?.Reset();
            entry.Legged?.Reset();
            entry.HoverBurrow?.Reset();
        }
    }
}
