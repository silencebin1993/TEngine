// PL-CMB-01 → production/design/presentation-track/handoff/PL-CMB-01.md
using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    /// <summary>PL-CMB-01 内核单位立体化实例状态（值类型，零 GC）。</summary>
    public struct FormInstance
    {
        public int UnitId;
        public int FormId;
        public int Faction;
        public float3 Position;
        public float3 PrevPosition;
        public float YawRad;
        public float TargetYawRad;
        public float Scale;
        public float HealthRatio;
        public float FlashTimer;
        public float SpawnRiseTimer;
        public float MineRadius;
        public byte ActionState; // PL-VEH-08 动作态
        public byte IsMine;
    }

    /// <summary>PL-CMB-01 消失事件（供 PL-VFX-06 消灭瞬间消费）。</summary>
    public struct CombatFormDeathEvent
    {
        public int UnitId;
        public int FormId;
        public int Faction;
        public float3 Position;
        public float YawRad;
    }

    /// <summary>
    /// PL-CMB-01 内核实例化单位与弹体立体化渲染器（AOT + Burst，稳态 0 GC）。
    /// 支持与 CombatRenderer.PresentationHideUnits / PresentationHideProjectiles 成对切换。
    /// </summary>
    public sealed class CombatFormRenderer : IDisposable
    {
        public const int MaxUnits = 512;
        public const int MaxDeathEvents = 128;
        public const float MaxYawRateRad = 540f * Mathf.Deg2Rad;
        public const float FlashDurationSeconds = 0.12f;
        public const float RiseDurationSeconds = 0.25f;

        private NativeArray<FormInstance> _instances;
        private NativeArray<Matrix4x4> _matrices;
        private NativeArray<CombatFormDeathEvent> _deathEvents;
        private int _count;
        private int _deathHead;
        private int _deathCount;
        private bool _disposed;

        public int InstanceCount => _count;
        public int DeathEventCount => _deathCount;

        public CombatFormRenderer()
        {
            _instances = new NativeArray<FormInstance>(MaxUnits, Allocator.Persistent);
            _matrices = new NativeArray<Matrix4x4>(MaxUnits, Allocator.Persistent);
            _deathEvents = new NativeArray<CombatFormDeathEvent>(MaxDeathEvents, Allocator.Persistent);
        }

        public void Clear()
        {
            _count = 0;
            _deathHead = 0;
            _deathCount = 0;
        }

        public void BeginFrame() => _count = 0;

        public void SetInstance(in FormInstance inst)
        {
            if (_count >= MaxUnits) return;
            _instances[_count++] = inst;
        }

        public bool TryGetInstance(int index, out FormInstance inst)
        {
            if (index >= 0 && index < _count)
            {
                inst = _instances[index];
                return true;
            }
            inst = default;
            return false;
        }

        public void PushDeathEvent(in CombatFormDeathEvent evt)
        {
            _deathEvents[_deathHead] = evt;
            _deathHead = (_deathHead + 1) % MaxDeathEvents;
            if (_deathCount < MaxDeathEvents) _deathCount++;
        }

        public int DrainDeathEvents(CombatFormDeathEvent[] buffer)
        {
            if (buffer == null || buffer.Length == 0 || _deathCount == 0) return 0;
            int n = math.min(_deathCount, buffer.Length);
            int start = (_deathHead - _deathCount + MaxDeathEvents) % MaxDeathEvents;
            for (int i = 0; i < n; i++)
            {
                buffer[i] = _deathEvents[(start + i) % MaxDeathEvents];
            }
            _deathCount -= n;
            return n;
        }

        public void StepAndBuildMatrices(float dt, float alpha)
        {
            if (_count <= 0) return;
            var job = new UpdateFormMatricesJob
            {
                Instances = _instances,
                Matrices = _matrices,
                Dt = math.max(0f, dt),
                Alpha = math.clamp(alpha, 0f, 1f),
                MaxYawStep = MaxYawRateRad * math.max(0f, dt),
                RiseDuration = RiseDurationSeconds,
            };
            job.Schedule(_count, 32).Complete();
        }

        public Matrix4x4 GetMatrix(int index) => index >= 0 && index < _count ? _matrices[index] : Matrix4x4.identity;

        public static float ClampYawStep(float current, float target, float maxStep)
        {
            float delta = math.atan2(math.sin(target - current), math.cos(target - current));
            if (math.abs(delta) <= maxStep) return target;
            return current + math.sign(delta) * maxStep;
        }

        [BurstCompile]
        private struct UpdateFormMatricesJob : IJobParallelFor
        {
            public NativeArray<FormInstance> Instances;
            [WriteOnly] public NativeArray<Matrix4x4> Matrices;
            public float Dt;
            public float Alpha;
            public float MaxYawStep;
            public float RiseDuration;

            public void Execute(int i)
            {
                FormInstance f = Instances[i];
                float3 pos = math.lerp(f.PrevPosition, f.Position, Alpha);
                f.YawRad = ClampYawStep(f.YawRad, f.TargetYawRad, MaxYawStep);
                if (f.FlashTimer > 0f) f.FlashTimer = math.max(0f, f.FlashTimer - Dt);
                float riseY = 0f;
                if (f.SpawnRiseTimer > 0f)
                {
                    f.SpawnRiseTimer = math.max(0f, f.SpawnRiseTimer - Dt);
                    float t = f.SpawnRiseTimer / RiseDuration;
                    riseY = -t * 0.85f;
                }
                Instances[i] = f;
                float s = math.max(0.1f, f.Scale);
                quaternion rot = quaternion.RotateY(f.YawRad);
                Matrices[i] = float4x4.TRS(new float3(pos.x, pos.y + riseY, pos.z), rot, new float3(s, s, s));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_instances.IsCreated) _instances.Dispose();
            if (_matrices.IsCreated) _matrices.Dispose();
            if (_deathEvents.IsCreated) _deathEvents.Dispose();
        }
    }
}
