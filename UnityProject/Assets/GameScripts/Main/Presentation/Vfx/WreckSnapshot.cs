// PL-VFX-04 → production/design/presentation-track/handoff/PL-VFX-04.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum WreckFinishKind : byte
    {
        None = 0,
        Shattered = 1,
        Expired = 2,
        Dissolved = 3,
    }

    public struct WreckVisualState
    {
        public int Id;
        public int SrcExtKey;
        public float3 Position;
        public float Radius;
        public float HpRatio;
        public float Temp;
        public float Charge;
        public uint Coat;
        public float TiltDeg;
        public float YawDeg;
        public float AgeSeconds;
        public byte CollapseTier; // 0 完整残骸, 1 轻塌, 2 重塌
        public byte IsSmoldering;
        public byte IsSparking;
        public byte IsOrbital;
    }

    public struct WreckFinishEvent
    {
        public int Id;
        public float3 Position;
        public float Radius;
        public WreckFinishKind Kind;
    }

    /// <summary>
    /// PL-VFX-04 残骸快照差分与持续表现状态机（AOT，稳态 0 GC）。
    /// 按稳定 Id 追踪新增/存续/消失；消失时按 Hp<=0 / Until<=now / 其他分为打碎/到期/溶解三种收尾。
    /// </summary>
    public sealed class WreckSnapshot : IDisposable
    {
        public const int MaxWrecks = 256;
        public const int MaxSmolder = 32;
        public const float FireballSeconds = 0.3f;
        public const float SmokeColumnSeconds = 1.5f;
        public const float ExpireSinkSeconds = 1.5f;
        public const float SmolderTempThreshold = 80f;

        private struct PrevEntry
        {
            public int Id;
            public float3 Position;
            public float Radius;
            public float Hp;
            public double Until;
            public byte Seen;
        }

        private NativeArray<PrevEntry> _prev;
        private NativeArray<WreckVisualState> _active;
        private NativeArray<WreckFinishEvent> _finishes;
        private int _prevCount;
        private int _activeCount;
        private int _finishCount;
        private int _smolderCount;
        private int _seed;

        public int ActiveCount => _activeCount;
        public int FinishCount => _finishCount;
        public int SmolderCount => _smolderCount;

        public WreckSnapshot(int seed = 42)
        {
            _seed = seed;
            _prev = new NativeArray<PrevEntry>(MaxWrecks, Allocator.Persistent);
            _active = new NativeArray<WreckVisualState>(MaxWrecks, Allocator.Persistent);
            _finishes = new NativeArray<WreckFinishEvent>(MaxWrecks, Allocator.Persistent);
        }

        public void SetSeed(int seed) => _seed = seed;

        public void Clear()
        {
            _prevCount = 0;
            _activeCount = 0;
            _finishCount = 0;
            _smolderCount = 0;
        }

        public void BeginFrame()
        {
            _activeCount = 0;
            _finishCount = 0;
            _smolderCount = 0;
            for (int i = 0; i < _prevCount; i++)
            {
                PrevEntry p = _prev[i];
                p.Seen = 0;
                _prev[i] = p;
            }
        }

        public void PushWreck(int id, int srcExtKey, float3 pos, float radius, float hp, float maxHp,
            float temp, float charge, uint coat, double born, double until, double now, bool isOrbital)
        {
            if (_activeCount >= MaxWrecks) return;
            float hpRatio = maxHp > 0f ? math.clamp(hp / maxHp, 0f, 1f) : 1f;
            byte collapse = hpRatio <= 0.35f ? (byte)2 : (hpRatio <= 0.7f ? (byte)1 : (byte)0);
            uint h = math.hash(new int2(_seed, id));
            float tiltDeg = 12f + (h & 0xFF) / 255f * 13f;
            float yawDeg = ((h >> 8) & 0xFFFF) / 65535f * 360f;
            bool smolder = temp >= SmolderTempThreshold && _smolderCount < MaxSmolder;
            if (smolder) _smolderCount++;

            _active[_activeCount++] = new WreckVisualState
            {
                Id = id,
                SrcExtKey = srcExtKey,
                Position = pos,
                Radius = math.max(0.25f, radius),
                HpRatio = hpRatio,
                Temp = temp,
                Charge = charge,
                Coat = coat,
                TiltDeg = tiltDeg,
                YawDeg = yawDeg,
                AgeSeconds = (float)math.max(0.0, now - born),
                CollapseTier = collapse,
                IsSmoldering = smolder ? (byte)1 : (byte)0,
                IsSparking = charge > 0.01f ? (byte)1 : (byte)0,
                IsOrbital = isOrbital ? (byte)1 : (byte)0,
            };

            for (int i = 0; i < _prevCount; i++)
            {
                if (_prev[i].Id == id)
                {
                    PrevEntry p = _prev[i];
                    p.Position = pos;
                    p.Radius = radius;
                    p.Hp = hp;
                    p.Until = until;
                    p.Seen = 1;
                    _prev[i] = p;
                    return;
                }
            }
            if (_prevCount < MaxWrecks)
            {
                _prev[_prevCount++] = new PrevEntry
                {
                    Id = id,
                    Position = pos,
                    Radius = radius,
                    Hp = hp,
                    Until = until,
                    Seen = 1,
                };
            }
        }

        public void EndFrame(double now)
        {
            int write = 0;
            for (int i = 0; i < _prevCount; i++)
            {
                PrevEntry p = _prev[i];
                if (p.Seen == 1)
                {
                    _prev[write++] = p;
                }
                else if (_finishCount < MaxWrecks)
                {
                    WreckFinishKind kind;
                    if (p.Hp <= 0.01f) kind = WreckFinishKind.Shattered;
                    else if (!double.IsInfinity(p.Until) && now >= p.Until - 0.05) kind = WreckFinishKind.Expired;
                    else kind = WreckFinishKind.Dissolved;

                    _finishes[_finishCount++] = new WreckFinishEvent
                    {
                        Id = p.Id,
                        Position = p.Position,
                        Radius = p.Radius,
                        Kind = kind,
                    };
                }
            }
            _prevCount = write;
        }

        public bool TryGetActive(int index, out WreckVisualState state)
        {
            if (index >= 0 && index < _activeCount)
            {
                state = _active[index];
                return true;
            }
            state = default;
            return false;
        }

        public bool TryGetFinish(int index, out WreckFinishEvent evt)
        {
            if (index >= 0 && index < _finishCount)
            {
                evt = _finishes[index];
                return true;
            }
            evt = default;
            return false;
        }

        public static int GenericTierOf(float radius) => radius < 0.7f ? 0 : (radius < 1.3f ? 1 : 2);

        public void Dispose()
        {
            if (_prev.IsCreated) _prev.Dispose();
            if (_active.IsCreated) _active.Dispose();
            if (_finishes.IsCreated) _finishes.Dispose();
        }
    }
}
