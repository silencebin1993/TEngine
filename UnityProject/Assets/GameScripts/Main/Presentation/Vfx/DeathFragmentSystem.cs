// PL-VFX-06 → production/design/presentation-track/handoff/PL-VFX-06.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum DeathSourceKind : byte
    {
        Enemy = 0,
        Machine = 1,
        Building = 2,
        SolidMatter = 3,
    }

    public struct DeathFragment
    {
        public float3 StartPos;
        public float3 StartVel;
        public float3 CurrentPos;
        public float3 RotAxis;
        public float RotSpeed;
        public float Angle;
        public float Age;
        public float Life;
        public float Scale;
        public int FormId;
        public DeathSourceKind Kind;
        public byte Bounced;
        public byte Settled;
        public byte Active;
    }

    /// <summary>
    /// PL-VFX-06 消灭瞬间碎片解析抛射器（AOT，零 PhysX、零 GC）。
    /// 轨迹 p = p0 + v*t + 0.5*g*t²，落地弹一次后静止并交接残骸，保证 y >= 0 且 1.5s 内落地静止。
    /// </summary>
    public sealed class DeathFragmentSystem : IDisposable
    {
        public const int MaxFragments = 512;
        public const int MaxEnemyShards = 6;
        public const int MaxMachineShards = 12;
        public const float Gravity = -14.0f;
        public const float SettleLifeSeconds = 1.5f;
        public const float BuildingCollapseSeconds = 1.6f;

        private NativeArray<DeathFragment> _fragments;
        private int _activeCount;
        private int _droppedCount;
        private int _sequenceCount;
        private int _seed;

        public int ActiveCount => _activeCount;
        public int DroppedCount => _droppedCount;
        public int SequenceCount => _sequenceCount;

        public DeathFragmentSystem(int seed = 42)
        {
            _seed = seed;
            _fragments = new NativeArray<DeathFragment>(MaxFragments, Allocator.Persistent);
        }

        public void SetSeed(int seed) => _seed = seed;

        public void Clear()
        {
            for (int i = 0; i < MaxFragments; i++)
            {
                _fragments[i] = default;
            }
            _activeCount = 0;
            _droppedCount = 0;
            _sequenceCount = 0;
        }

        public int SpawnSequence(DeathSourceKind kind, int entityId, int formId, float3 pos, int requestedShards)
        {
            int cap = kind == DeathSourceKind.Enemy ? MaxEnemyShards
                : (kind == DeathSourceKind.Machine ? MaxMachineShards : 8);
            int count = math.clamp(requestedShards, 1, cap);
            _sequenceCount++;
            int spawned = 0;
            for (int s = 0; s < count; s++)
            {
                int slot = FindFreeSlot();
                if (slot < 0)
                {
                    _droppedCount += (count - s);
                    break;
                }
                uint h = math.hash(new int3(_seed, entityId, s + 1));
                float angle = (h & 0xFFFF) / 65535f * (math.PI * 2f);
                float speed = 1.5f + ((h >> 16) & 0xFF) / 255f * 3.0f;
                float up = kind == DeathSourceKind.Building ? 0.8f : (3.2f + ((h >> 24) & 0xFF) / 255f * 2.5f);
                float startY = kind == DeathSourceKind.Building ? (0.4f + s * 0.25f) : math.max(0.25f, pos.y);
                var p0 = new float3(pos.x, startY, pos.z);
                float3 v0 = kind == DeathSourceKind.Building
                    ? new float3(math.cos(angle) * 0.35f, -0.6f, math.sin(angle) * 0.35f)
                    : new float3(math.cos(angle) * speed, up, math.sin(angle) * speed);

                _fragments[slot] = new DeathFragment
                {
                    StartPos = p0,
                    StartVel = v0,
                    CurrentPos = p0,
                    RotAxis = math.normalizesafe(new float3(((h & 7) - 3.5f), 2f, (((h >> 3) & 7) - 3.5f)), new float3(0, 1, 0)),
                    RotSpeed = 2.0f + ((h >> 6) & 0xF) * 0.25f,
                    Angle = 0f,
                    Age = 0f,
                    Life = kind == DeathSourceKind.Building ? BuildingCollapseSeconds : SettleLifeSeconds,
                    Scale = kind == DeathSourceKind.Building ? 0.55f : 0.25f,
                    FormId = formId,
                    Kind = kind,
                    Bounced = 0,
                    Settled = 0,
                    Active = 1,
                };
                spawned++;
            }
            RecountActive();
            return spawned;
        }

        public void Step(float dt)
        {
            if (dt <= 0f || _activeCount == 0) return;
            int alive = 0;
            for (int i = 0; i < MaxFragments; i++)
            {
                DeathFragment f = _fragments[i];
                if (f.Active == 0) continue;
                f.Age += dt;
                if (f.Age >= f.Life)
                {
                    f.Active = 0;
                    _fragments[i] = f;
                    continue;
                }
                if (f.Settled == 0)
                {
                    float t = f.Age;
                    float3 p = f.StartPos + f.StartVel * t + new float3(0f, 0.5f * Gravity * t * t, 0f);
                    if (p.y <= 0f)
                    {
                        p.y = 0f;
                        if (f.Bounced == 0 && f.Kind != DeathSourceKind.Building)
                        {
                            // 单次低弹后落定
                            float3 curV = f.StartVel + new float3(0f, Gravity * t, 0f);
                            f.StartPos = p;
                            f.StartVel = new float3(curV.x * 0.35f, math.min(2.2f, math.abs(curV.y) * 0.3f), curV.z * 0.35f);
                            f.Age = math.min(f.Age, f.Life - 0.05f);
                            f.Bounced = 1;
                        }
                        else
                        {
                            f.Settled = 1;
                        }
                    }
                    f.CurrentPos = p;
                    f.Angle += f.RotSpeed * dt;
                }
                else
                {
                    f.CurrentPos.y = math.max(0f, f.CurrentPos.y);
                }
                _fragments[i] = f;
                alive++;
            }
            _activeCount = alive;
        }

        public bool TryGetFragment(int index, out DeathFragment f)
        {
            if (index >= 0 && index < MaxFragments && _fragments[index].Active != 0)
            {
                f = _fragments[index];
                return true;
            }
            f = default;
            return false;
        }

        private int FindFreeSlot()
        {
            for (int i = 0; i < MaxFragments; i++)
            {
                if (_fragments[i].Active == 0) return i;
            }
            return -1;
        }

        private void RecountActive()
        {
            int c = 0;
            for (int i = 0; i < MaxFragments; i++)
            {
                if (_fragments[i].Active != 0) c++;
            }
            _activeCount = c;
        }

        public void Dispose()
        {
            if (_fragments.IsCreated) _fragments.Dispose();
        }
    }
}
