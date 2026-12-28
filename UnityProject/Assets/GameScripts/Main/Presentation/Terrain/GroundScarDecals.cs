// PL-TER-09 → production/design/presentation-track/handoff/PL-TER-09.md
using System;
using System.Collections.Generic;
using UnityEngine;

namespace BinGames.Presentation
{
    public enum GroundScarKind : byte
    {
        Scorched = 1,
        Glazed = 2,
        Frozen = 3,
        MeltPit = 4,
    }

    public struct GroundScarEntry
    {
        public int Id;
        public GroundScarKind Kind;
        public Vector3 Position;
        public float Radius;
        public int Hits;
        public float FadeOutAlpha; // 1 = active, fades to 0 in 0.6s after removal
        public float BornTime;
        public byte IsKernelPit;
    }

    /// <summary>
    /// PL-TER-09 战痕地面管理与去重（焦土/玻化/冻土/熔坑，每地点 ≤64 处 + ≤8 个内核熔坑）。
    /// 同圆格网熔坑与内核熔坑只计 1 份；清除后 0.6s 淡出。
    /// </summary>
    public sealed class GroundScarDecals
    {
        public const int MaxGridScars = 64;
        public const int MaxKernelPits = 8;
        public const float FadeOutSeconds = 0.6f;

        private readonly List<GroundScarEntry> _entries = new List<GroundScarEntry>(MaxGridScars + MaxKernelPits);
        private readonly HashSet<int> _liveIds = new HashSet<int>();

        public int ActiveCount => _entries.Count;
        public int Count => _entries.Count;

        public void Clear()
        {
            _entries.Clear();
            _liveIds.Clear();
        }

        public void BeginSync() => _liveIds.Clear();

        public void UpsertScar(int id, GroundScarKind kind, Vector3 pos, float radius, int hits, float bornTime, bool isKernelPit)
        {
            // 同圆熔坑去重：若已存在同圆内核熔坑或格网熔坑则合并只留 1 份
            if (kind == GroundScarKind.MeltPit)
            {
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Kind == GroundScarKind.MeltPit
                        && (_entries[i].Position - pos).sqrMagnitude <= 0.25f
                        && Mathf.Abs(_entries[i].Radius - radius) <= 0.25f
                        && _entries[i].Id != id)
                    {
                        _liveIds.Add(_entries[i].Id);
                        return;
                    }
                }
            }

            _liveIds.Add(id);
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Id == id)
                {
                    var e = _entries[i];
                    e.Kind = kind;
                    e.Position = pos;
                    e.Radius = radius;
                    e.Hits = hits;
                    e.FadeOutAlpha = 1f;
                    e.IsKernelPit = isKernelPit ? (byte)1 : (byte)0;
                    _entries[i] = e;
                    return;
                }
            }

            if (_entries.Count >= MaxGridScars + MaxKernelPits) return;
            _entries.Add(new GroundScarEntry
            {
                Id = id,
                Kind = kind,
                Position = pos,
                Radius = radius,
                Hits = hits,
                FadeOutAlpha = 1f,
                BornTime = bornTime,
                IsKernelPit = isKernelPit ? (byte)1 : (byte)0,
            });
        }

        public void TickFade(float dt)
        {
            float step = FadeOutSeconds > 0f ? Mathf.Max(0f, dt) / FadeOutSeconds : 1f;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                if (_liveIds.Contains(e.Id))
                {
                    e.FadeOutAlpha = 1f;
                    _entries[i] = e;
                }
                else
                {
                    e.FadeOutAlpha -= step;
                    if (e.FadeOutAlpha <= 0f)
                    {
                        _entries.RemoveAt(i);
                    }
                    else
                    {
                        _entries[i] = e;
                    }
                }
            }
        }

        public bool TryGetEntry(int index, out GroundScarEntry entry)
        {
            if (index >= 0 && index < _entries.Count)
            {
                entry = _entries[index];
                return true;
            }
            entry = default;
            return false;
        }
    }
}
