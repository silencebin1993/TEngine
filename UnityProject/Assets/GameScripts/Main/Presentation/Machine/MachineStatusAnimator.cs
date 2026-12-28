// PL-LOG-02 → production/design/presentation-track/handoff/PL-LOG-02.md
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>PL-LOG-02 建筑 11 态映射参数（对齐 BuildingStatusKind 枚举 0..10）。</summary>
    public struct BuildingStatusVisualSpec
    {
        public float RotorSpeedMul;
        public float LampMode; // 0=灭, 1=常亮, 2=慢闪(0.5Hz), 3=快闪(2Hz)
        public float BaseIntensity;
        public byte SteamOn;
        public float JitterAmp;
    }

    public struct BuildingAnimItem
    {
        public int StatusKind;
        public float ElapsedInState;
        public float RotorAngleRad;
        public float LampBrightness;
        public float TargetBrightness;
    }

    /// <summary>
    /// PL-LOG-02 建筑/机器工作状态动画器（AOT + Burst，稳态 0 GC）。
    /// 支持 11 态映射与远景降级（超出远景阈值时活动转子数 = 0）。
    /// </summary>
    public sealed class MachineStatusAnimator : System.IDisposable
    {
        public const int StatusCount = 11;
        public const float FarLodOrthoThreshold = 38f;
        public const float LampEaseSeconds = 0.25f;

        private NativeArray<BuildingStatusVisualSpec> _specs;
        private NativeArray<BuildingAnimItem> _items;
        private int _count;
        private bool _disposed;

        public int Count => _count;
        public int ActiveRotorCount { get; private set; }

        public MachineStatusAnimator(int capacity = 1024)
        {
            _specs = new NativeArray<BuildingStatusVisualSpec>(StatusCount, Allocator.Persistent);
            _items = new NativeArray<BuildingAnimItem>(math.max(16, capacity), Allocator.Persistent);
            InitDefaultSpecs();
        }

        private void InitDefaultSpecs()
        {
            for (int i = 0; i < StatusCount; i++)
            {
                _specs[i] = new BuildingStatusVisualSpec
                {
                    RotorSpeedMul = 0f,
                    LampMode = 1f,
                    BaseIntensity = 0.4f,
                    SteamOn = 0,
                    JitterAmp = 0f,
                };
            }
            // Working (0)
            _specs[0] = new BuildingStatusVisualSpec { RotorSpeedMul = 1.0f, LampMode = 1f, BaseIntensity = 1.0f, SteamOn = 1, JitterAmp = 0f };
            // Idle (1)
            _specs[1] = new BuildingStatusVisualSpec { RotorSpeedMul = 0.2f, LampMode = 1f, BaseIntensity = 0.5f, SteamOn = 0, JitterAmp = 0f };
            // NoInput (2)
            _specs[2] = new BuildingStatusVisualSpec { RotorSpeedMul = 0f, LampMode = 2f, BaseIntensity = 0.8f, SteamOn = 0, JitterAmp = 0f };
            // NoPower (3)
            _specs[3] = new BuildingStatusVisualSpec { RotorSpeedMul = 0f, LampMode = 0f, BaseIntensity = 0.0f, SteamOn = 0, JitterAmp = 0f };
            // NoFluid (4)
            _specs[4] = new BuildingStatusVisualSpec { RotorSpeedMul = 0f, LampMode = 2f, BaseIntensity = 0.75f, SteamOn = 0, JitterAmp = 0f };
            // Blocked (5)
            _specs[5] = new BuildingStatusVisualSpec { RotorSpeedMul = 0.1f, LampMode = 3f, BaseIntensity = 0.9f, SteamOn = 0, JitterAmp = 0.06f };
            // Disabled (6)
            _specs[6] = new BuildingStatusVisualSpec { RotorSpeedMul = 0f, LampMode = 0f, BaseIntensity = 0.08f, SteamOn = 0, JitterAmp = 0f };
            // Damaged (7)
            _specs[7] = new BuildingStatusVisualSpec { RotorSpeedMul = 0.7f, LampMode = 3f, BaseIntensity = 0.85f, SteamOn = 1, JitterAmp = 0.04f };
            // Destroyed (8)
            _specs[8] = new BuildingStatusVisualSpec { RotorSpeedMul = 0f, LampMode = 0f, BaseIntensity = 0f, SteamOn = 0, JitterAmp = 0f };
            // Constructing (9)
            _specs[9] = new BuildingStatusVisualSpec { RotorSpeedMul = 0.15f, LampMode = 2f, BaseIntensity = 0.6f, SteamOn = 0, JitterAmp = 0f };
            // Upgrading (10)
            _specs[10] = new BuildingStatusVisualSpec { RotorSpeedMul = 0.4f, LampMode = 2f, BaseIntensity = 0.7f, SteamOn = 1, JitterAmp = 0f };
        }

        public BuildingStatusVisualSpec GetSpec(int kind)
        {
            int idx = math.clamp(kind, 0, StatusCount - 1);
            return _specs[idx];
        }

        public void Clear()
        {
            _count = 0;
            ActiveRotorCount = 0;
        }

        public int AddOrSet(int index, int statusKind)
        {
            if (index >= 0 && index < _count)
            {
                BuildingAnimItem item = _items[index];
                if (item.StatusKind != statusKind)
                {
                    item.StatusKind = math.clamp(statusKind, 0, StatusCount - 1);
                    item.ElapsedInState = 0f;
                    _items[index] = item;
                }
                return index;
            }
            if (_count >= _items.Length) return -1;
            int id = _count++;
            _items[id] = new BuildingAnimItem
            {
                StatusKind = math.clamp(statusKind, 0, StatusCount - 1),
                ElapsedInState = 0f,
                RotorAngleRad = 0f,
                LampBrightness = 0f,
            };
            return id;
        }

        public bool TryGetItem(int index, out BuildingAnimItem item)
        {
            if (index >= 0 && index < _count)
            {
                item = _items[index];
                return true;
            }
            item = default;
            return false;
        }

        public void Tick(float gameDt, float cameraOrthoSize, bool paused)
        {
            if (_count <= 0)
            {
                ActiveRotorCount = 0;
                return;
            }
            bool farLod = cameraOrthoSize > FarLodOrthoThreshold;
            float dt = paused ? 0f : math.max(0f, gameDt);

            var job = new AnimateJob
            {
                Specs = _specs,
                Items = _items,
                Dt = dt,
                FarLod = farLod ? (byte)1 : (byte)0,
            };
            job.Schedule(_count, 64).Complete();

            int active = 0;
            if (!farLod)
            {
                for (int i = 0; i < _count; i++)
                {
                    if (_specs[_items[i].StatusKind].RotorSpeedMul > 0.01f) active++;
                }
            }
            ActiveRotorCount = active;
        }

        [BurstCompile]
        private struct AnimateJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<BuildingStatusVisualSpec> Specs;
            public NativeArray<BuildingAnimItem> Items;
            public float Dt;
            public byte FarLod;

            public void Execute(int i)
            {
                BuildingAnimItem item = Items[i];
                BuildingStatusVisualSpec spec = Specs[math.clamp(item.StatusKind, 0, StatusCount - 1)];
                item.ElapsedInState += Dt;

                if (FarLod == 0 && spec.RotorSpeedMul > 0f && Dt > 0f)
                {
                    float jitter = spec.JitterAmp > 0f ? math.sin(item.ElapsedInState * 28f) * spec.JitterAmp : 0f;
                    item.RotorAngleRad += (spec.RotorSpeedMul * 3.1415926f + jitter) * Dt;
                }

                float target = spec.BaseIntensity;
                if (spec.LampMode == 0f) target = 0f;
                else if (spec.LampMode == 2f) target *= 0.5f + 0.5f * math.sin(item.ElapsedInState * math.PI);
                else if (spec.LampMode == 3f) target *= 0.5f + 0.5f * math.sin(item.ElapsedInState * math.PI * 4f);

                item.TargetBrightness = target;
                float step = Dt > 0f ? math.min(0.2f, Dt / LampEaseSeconds) : 0f;
                if (Dt > 0f)
                {
                    item.LampBrightness = item.LampBrightness + math.clamp(target - item.LampBrightness, -step, step);
                }
                Items[i] = item;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_specs.IsCreated) _specs.Dispose();
            if (_items.IsCreated) _items.Dispose();
        }
    }
}
