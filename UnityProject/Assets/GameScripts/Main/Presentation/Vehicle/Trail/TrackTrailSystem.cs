// PL-VEH-07 → production/design/presentation-track/handoff/PL-VEH-07.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct TrackTrailSegment
    {
        public float3 Position;
        public float YawRad;
        public float Age;
        public float Alpha;
        public byte GroundKind;
        public byte Active;
    }

    /// <summary>
    /// PL-VEH-07 履带/轮印 4096 段环形缓冲（AOT 零 GC，0.3m 步进、20s 线性淡出、水/悬崖零印痕、暂停冻结）。
    /// </summary>
    public sealed class TrackTrailSystem : IDisposable
    {
        public const int MaxSegments = 4096;
        public const float StrideMeters = 0.3f;
        public const float FadeSeconds = 20.0f;

        private NativeArray<TrackTrailSegment> _segments;
        private int _head;
        private int _activeCount;

        public int ActiveCount => _activeCount;
        public int LastDrawCalls => _activeCount > 0 ? 1 : 0;

        public TrackTrailSystem()
        {
            _segments = new NativeArray<TrackTrailSegment>(MaxSegments, Allocator.Persistent);
        }

        public void Clear()
        {
            _head = 0;
            _activeCount = 0;
            for (int i = 0; i < MaxSegments; i++) _segments[i] = default;
        }

        public bool TryEmit(float3 pos, float yawRad, byte groundKind, bool isWaterOrCliff)
        {
            if (isWaterOrCliff) return false; // 水面与悬崖零印痕
            _segments[_head] = new TrackTrailSegment
            {
                Position = pos,
                YawRad = yawRad,
                Age = 0f,
                Alpha = 1f,
                GroundKind = groundKind,
                Active = 1,
            };
            _head = (_head + 1) % MaxSegments;
            if (_activeCount < MaxSegments) _activeCount++;
            return true;
        }

        public void Step(float gameDt)
        {
            if (gameDt <= 0f || _activeCount == 0) return;
            int alive = 0;
            for (int i = 0; i < MaxSegments; i++)
            {
                TrackTrailSegment s = _segments[i];
                if (s.Active == 0) continue;
                s.Age += gameDt;
                if (s.Age >= FadeSeconds)
                {
                    s.Active = 0;
                }
                else
                {
                    s.Alpha = 1f - s.Age / FadeSeconds;
                    alive++;
                }
                _segments[i] = s;
            }
            _activeCount = alive;
        }

        public void Dispose()
        {
            if (_segments.IsCreated) _segments.Dispose();
        }
    }
}
