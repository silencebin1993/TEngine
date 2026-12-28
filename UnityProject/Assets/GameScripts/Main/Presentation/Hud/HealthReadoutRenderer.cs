// PL-HUD-01a → production/design/presentation-track/handoff/PL-HUD-01a.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct HealthReadoutItem
    {
        public int UnitId;
        public float3 Position;
        public float FillRatio;
        public float Alpha;
        public float Priority;
    }

    /// <summary>
    /// PL-HUD-01a 血量读数渲染器（A+B 混合口径：地面环 + 受伤后 3s / 选中单位头顶短条，满血闲置单位 0 实例）。
    /// AOT + 预分配数组，稳态 0 GC。
    /// </summary>
    public sealed class HealthReadoutRenderer : IDisposable
    {
        public const float HurtHoldSeconds = 3.0f;
        public const int DefaultMaxVisible = 128;

        private struct TrackedUnit
        {
            public int UnitId;
            public float LastHp;
            public float HurtTimer;
        }

        private NativeArray<TrackedUnit> _tracked;
        private NativeArray<HealthReadoutItem> _visible;
        private int _trackedCount;
        private int _visibleCount;
        private readonly int _maxVisible;

        public int VisibleCount => _visibleCount;
        public int LastDrawCalls => _visibleCount > 0 ? 1 : 0;

        public HealthReadoutRenderer(int maxVisible = DefaultMaxVisible)
        {
            _maxVisible = math.max(16, maxVisible);
            _tracked = new NativeArray<TrackedUnit>(512, Allocator.Persistent);
            _visible = new NativeArray<HealthReadoutItem>(_maxVisible, Allocator.Persistent);
        }

        public void Clear()
        {
            _trackedCount = 0;
            _visibleCount = 0;
        }

        public void BeginFrame() => _visibleCount = 0;

        public void SubmitUnit(int unitId, float3 pos, float hp, float maxHp, bool selected, float dt, float distToFocus)
        {
            if (hp <= 0f || maxHp <= 0f)
            {
                RemoveTracked(unitId);
                return;
            }
            float fill = math.clamp(hp / maxHp, 0f, 1f);
            bool damagedNow = false;
            int idx = FindTracked(unitId);
            if (idx < 0)
            {
                if (_trackedCount < _tracked.Length)
                {
                    idx = _trackedCount++;
                    _tracked[idx] = new TrackedUnit { UnitId = unitId, LastHp = hp, HurtTimer = fill < 0.999f ? HurtHoldSeconds : 0f };
                }
            }
            else
            {
                TrackedUnit t = _tracked[idx];
                if (hp < t.LastHp - 0.01f)
                {
                    t.HurtTimer = HurtHoldSeconds;
                    damagedNow = true;
                }
                else if (fill >= 0.999f && t.HurtTimer > 0f)
                {
                    t.HurtTimer = math.max(0f, t.HurtTimer - dt);
                }
                else if (t.HurtTimer > 0f)
                {
                    t.HurtTimer = math.max(0f, t.HurtTimer - dt);
                }
                t.LastHp = hp;
                _tracked[idx] = t;
            }

            float hurtTimer = idx >= 0 ? _tracked[idx].HurtTimer : 0f;
            if (!selected && !damagedNow && fill >= 0.999f && hurtTimer <= 0f)
            {
                return; // 满血闲置单位不绘制
            }
            float alpha = selected || fill < 0.999f ? 1f : math.clamp(hurtTimer / 0.5f, 0f, 1f);
            if (_visibleCount < _maxVisible)
            {
                _visible[_visibleCount++] = new HealthReadoutItem
                {
                    UnitId = unitId,
                    Position = pos,
                    FillRatio = fill,
                    Alpha = alpha,
                    Priority = (1f - fill) * 10f - distToFocus * 0.01f + (selected ? 5f : 0f),
                };
            }
        }

        public bool TryGetVisible(int index, out HealthReadoutItem item)
        {
            if (index >= 0 && index < _visibleCount)
            {
                item = _visible[index];
                return true;
            }
            item = default;
            return false;
        }

        private int FindTracked(int unitId)
        {
            for (int i = 0; i < _trackedCount; i++)
            {
                if (_tracked[i].UnitId == unitId) return i;
            }
            return -1;
        }

        private void RemoveTracked(int unitId)
        {
            int idx = FindTracked(unitId);
            if (idx >= 0)
            {
                _tracked[idx] = _tracked[--_trackedCount];
            }
        }

        public void Dispose()
        {
            if (_tracked.IsCreated) _tracked.Dispose();
            if (_visible.IsCreated) _visible.Dispose();
        }
    }
}
