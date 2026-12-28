// PL-VFX-05 → production/design/presentation-track/handoff/PL-VFX-05.md
using System.Collections.Generic;
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public enum EventTimelineStage : byte
    {
        Warn = 0,
        Impact = 1,
        Aftermath = 2,
        Done = 3,
    }

    public sealed class EventTimelineEntry
    {
        public int Key;
        public string Kind;
        public Vector3 Position;
        public float Radius;
        public float WarnDuration;
        public float AftermathDuration;
        public float Elapsed;
        public EventTimelineStage Stage;
        public float PulseHz;
        public float PeakAlpha;
    }

    /// <summary>
    /// PL-VFX-05 世界事件三段规范（预警 >= 0.8s -> 冲击 -> 余波 <= 6s 淡出）。
    /// 遵循表现时钟（暂停冻结、2 倍速减半）与 FlashReduction（脉动 <= 3 Hz、峰值透明度 <= 45%）。
    /// </summary>
    public sealed class WorldEventTimeline
    {
        public const float MinWarnSeconds = 0.8f;
        public const float MaxAftermathSeconds = 6.0f;
        public const float MaxPulseHz = 3.0f;
        public const float CalmMaxAlpha = 0.45f;

        private readonly Dictionary<int, EventTimelineEntry> _entries = new Dictionary<int, EventTimelineEntry>(16);
        private readonly List<int> _removeBuffer = new List<int>(16);

        public int ActiveCount => _entries.Count;

        public void Clear() => _entries.Clear();

        public void BeginWarn(int key, string kind, Vector3 pos, float radius, float warnSeconds = MinWarnSeconds, float aftermathSeconds = MaxAftermathSeconds)
        {
            _entries[key] = new EventTimelineEntry
            {
                Key = key,
                Kind = kind,
                Position = pos,
                Radius = Mathf.Max(0.5f, radius),
                WarnDuration = Mathf.Max(MinWarnSeconds, warnSeconds),
                AftermathDuration = Mathf.Clamp(aftermathSeconds, 0.5f, MaxAftermathSeconds),
                Elapsed = 0f,
                Stage = EventTimelineStage.Warn,
                PulseHz = 1f,
                PeakAlpha = PresentationAccess.FlashReduction ? CalmMaxAlpha : 1f,
            };
        }

        public void TriggerImpact(int key)
        {
            if (_entries.TryGetValue(key, out EventTimelineEntry e) && e.Stage == EventTimelineStage.Warn)
            {
                e.Stage = EventTimelineStage.Impact;
                e.Elapsed = 0f;
            }
        }

        public bool TryGet(int key, out EventTimelineEntry entry) => _entries.TryGetValue(key, out entry);

        public void Step(float gameDt)
        {
            if (gameDt <= 0f || _entries.Count == 0) return;
            _removeBuffer.Clear();
            bool calm = PresentationAccess.FlashReduction;
            foreach (KeyValuePair<int, EventTimelineEntry> kv in _entries)
            {
                EventTimelineEntry e = kv.Value;
                e.Elapsed += gameDt;
                e.PeakAlpha = calm ? CalmMaxAlpha : 1f;
                if (e.Stage == EventTimelineStage.Warn)
                {
                    float p = Mathf.Clamp01(e.Elapsed / e.WarnDuration);
                    e.PulseHz = Mathf.Lerp(1f, MaxPulseHz, p);
                    if (e.Elapsed >= e.WarnDuration)
                    {
                        e.Stage = EventTimelineStage.Impact;
                        e.Elapsed = 0f;
                    }
                }
                else if (e.Stage == EventTimelineStage.Impact)
                {
                    if (e.Elapsed >= 0.25f)
                    {
                        e.Stage = EventTimelineStage.Aftermath;
                        e.Elapsed = 0f;
                    }
                }
                else if (e.Stage == EventTimelineStage.Aftermath)
                {
                    if (e.Elapsed >= e.AftermathDuration)
                    {
                        e.Stage = EventTimelineStage.Done;
                        _removeBuffer.Add(kv.Key);
                    }
                }
            }
            for (int i = 0; i < _removeBuffer.Count; i++)
            {
                _entries.Remove(_removeBuffer[i]);
            }
        }
    }
}
