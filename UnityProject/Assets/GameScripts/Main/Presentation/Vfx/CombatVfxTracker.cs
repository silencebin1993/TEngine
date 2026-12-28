// PL-VFX-02 → production/design/presentation-track/handoff/PL-VFX-02.md
using System;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Presentation
{
    public enum CombatVfxTier : byte
    {
        T0_Light = 0,
        T1_Medium = 1,
        T2_Heavy = 2,
        T3_Siege = 3,
    }

    public struct CombatVfxEvent
    {
        public byte Kind; // 1=Muzzle, 2=Impact, 3=Expire, 4=HitFlash
        public CombatVfxTier Tier;
        public int EntityId;
        public float3 Position;
        public float Damage;
        public float Radius;
    }

    /// <summary>
    /// PL-VFX-02 战斗特效追踪器（AOT，按弹体 Id 与单位血量做差，稳态 0 GC）。
    /// 提供开火炮口焰、命中火花、T0~T3 分档爆炸、防同点 0.1s 双震节流与每秒震屏上限 0.3。
    /// </summary>
    public static class CombatVfxTracker
    {
        public const int MaxTrackedProjectiles = 1536;
        public const int MaxEvents = 512;
        public const float MaxTraumaPerSecond = 0.3f;
        public const float SameSpotShakeWindow = 0.1f;

        private struct ProjRecord
        {
            public int Id;
            public float3 PrevPos;
            public float3 Pos;
            public float Damage;
            public float Radius;
            public float RemainingLife;
            public byte Seen;
        }

        private static readonly ProjRecord[] Tracked = new ProjRecord[MaxTrackedProjectiles];
        private static readonly CombatVfxEvent[] Events = new CombatVfxEvent[MaxEvents];
        private static int _trackedCount;
        private static int _eventCount;
        private static float _traumaWindowTimer;
        private static float _traumaUsedInWindow;
        private static Vector3 _lastShakePos;
        private static float _lastShakeAge = 999f;

        public static int TrackedProjectileCount => _trackedCount;
        public static int LastEventCount => _eventCount;
        public static int MuzzleSpawnCount { get; private set; }
        public static int ImpactCount { get; private set; }
        public static int DroppedEventCount { get; private set; }
        public static float TraumaInjectedTotal { get; private set; }

        public static void Reset()
        {
            _trackedCount = 0;
            _eventCount = 0;
            _traumaWindowTimer = 0f;
            _traumaUsedInWindow = 0f;
            _lastShakeAge = 999f;
            MuzzleSpawnCount = 0;
            ImpactCount = 0;
            DroppedEventCount = 0;
            TraumaInjectedTotal = 0f;
        }

        public static CombatVfxTier ClassifyTier(float damage)
        {
            if (damage < 15f) return CombatVfxTier.T0_Light;
            if (damage < 50f) return CombatVfxTier.T1_Medium;
            if (damage <= 120f) return CombatVfxTier.T2_Heavy;
            return CombatVfxTier.T3_Siege;
        }

        public static float TraumaForTier(CombatVfxTier tier)
        {
            return tier switch
            {
                CombatVfxTier.T2_Heavy => 0.06f,
                CombatVfxTier.T3_Siege => 0.12f,
                _ => 0f,
            };
        }

        public static void BeginStep(float dt)
        {
            _eventCount = 0;
            _lastShakeAge += Mathf.Max(0f, dt);
            _traumaWindowTimer += Mathf.Max(0f, dt);
            if (_traumaWindowTimer >= 1f)
            {
                _traumaWindowTimer -= 1f;
                _traumaUsedInWindow = 0f;
            }
            for (int i = 0; i < _trackedCount; i++)
            {
                Tracked[i].Seen = 0;
            }
        }

        public static void ObserveProjectile(int id, float3 prevPos, float3 pos, float damage, float radius, float remainingLife)
        {
            for (int i = 0; i < _trackedCount; i++)
            {
                if (Tracked[i].Id == id)
                {
                    Tracked[i].PrevPos = prevPos;
                    Tracked[i].Pos = pos;
                    Tracked[i].Damage = damage;
                    Tracked[i].Radius = radius;
                    Tracked[i].RemainingLife = remainingLife;
                    Tracked[i].Seen = 1;
                    return;
                }
            }
            if (_trackedCount < MaxTrackedProjectiles)
            {
                Tracked[_trackedCount++] = new ProjRecord
                {
                    Id = id,
                    PrevPos = prevPos,
                    Pos = pos,
                    Damage = damage,
                    Radius = radius,
                    RemainingLife = remainingLife,
                    Seen = 1,
                };
            }
            MuzzleSpawnCount++;
            EmitEvent(new CombatVfxEvent
            {
                Kind = 1,
                Tier = ClassifyTier(damage),
                EntityId = id,
                Position = pos,
                Damage = damage,
                Radius = radius,
            });
        }

        public static void EndStep()
        {
            for (int i = _trackedCount - 1; i >= 0; i--)
            {
                if (Tracked[i].Seen != 0) continue;
                ProjRecord gone = Tracked[i];
                bool isHit = gone.RemainingLife > 0.01f;
                if (isHit)
                {
                    ImpactCount++;
                }
                EmitEvent(new CombatVfxEvent
                {
                    Kind = isHit ? (byte)2 : (byte)3,
                    Tier = ClassifyTier(gone.Damage),
                    EntityId = gone.Id,
                    Position = gone.Pos,
                    Damage = gone.Damage,
                    Radius = gone.Radius,
                });
                int last = --_trackedCount;
                if (i != last) Tracked[i] = Tracked[last];
            }
        }

        public static bool TryConsumeTrauma(Vector3 pos, CombatVfxTier tier, float distanceScale, out float grantedTrauma)
        {
            grantedTrauma = 0f;
            if (!PresentationAccess.ShakeAllowed)
            {
                return false;
            }
            float raw = TraumaForTier(tier) * Mathf.Clamp01(distanceScale);
            if (raw <= 0f)
            {
                return false;
            }
            if (_lastShakeAge < SameSpotShakeWindow && (pos - _lastShakePos).sqrMagnitude <= 4f)
            {
                return false;
            }
            float budget = MaxTraumaPerSecond - _traumaUsedInWindow;
            if (budget <= 0f)
            {
                return false;
            }
            grantedTrauma = Mathf.Min(raw, budget);
            _traumaUsedInWindow += grantedTrauma;
            _lastShakePos = pos;
            _lastShakeAge = 0f;
            TraumaInjectedTotal += grantedTrauma;
            return true;
        }

        public static bool TryGetEvent(int index, out CombatVfxEvent evt)
        {
            if (index >= 0 && index < _eventCount)
            {
                evt = Events[index];
                return true;
            }
            evt = default;
            return false;
        }

        private static void EmitEvent(in CombatVfxEvent evt)
        {
            if (_eventCount >= MaxEvents)
            {
                DroppedEventCount++;
                return;
            }
            Events[_eventCount++] = evt;
        }
    }
}
