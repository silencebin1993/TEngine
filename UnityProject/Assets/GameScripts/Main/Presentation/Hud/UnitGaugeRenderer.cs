// PL-HUD-01c → production/design/presentation-track/handoff/PL-HUD-01c.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public enum GaugeShapeKind : byte
    {
        CooldownSolidRing = 0, // 实线环
        StatusDashedRing = 1,  // 虚线环
        StackPips = 2,         // 1..3 刻度点
        ProgressBar = 3,       // 横条
    }

    public struct UnitGaugeEntry
    {
        public int UnitId;
        public float CooldownProgress; // 0..1
        public bool DrawCooldown;
        public int StackCount;         // 0..3
        public float StatusRemaining01;
    }

    /// <summary>
    /// PL-HUD-01c 读条、冷却环与叠层计数渲染器（AOT，零 GC，色盲形状冗余：实线环/虚线环/点/横条）。
    /// 仅当冷却 > 1.5s 时绘制冷却环，避免机枪高频闪烁。
    /// </summary>
    public sealed class UnitGaugeRenderer : IDisposable
    {
        public const float MinCooldownSecondsToShow = 1.5f;
        public const int MaxStacks = 3;

        private NativeArray<UnitGaugeEntry> _entries;
        private int _count;

        public int Count => _count;
        public int LastDrawCalls => _count > 0 ? 1 : 0;

        public UnitGaugeRenderer(int capacity = 256)
        {
            _entries = new NativeArray<UnitGaugeEntry>(math.max(16, capacity), Allocator.Persistent);
        }

        public void BeginFrame() => _count = 0;

        public void Submit(int unitId, double now, double nextFireAt, float cooldownSeconds, int stacks, float statusRemaining01)
        {
            if (_count >= _entries.Length) return;
            bool showCd = cooldownSeconds > MinCooldownSecondsToShow && nextFireAt > now;
            float cdProg = showCd ? math.clamp((float)((nextFireAt - now) / cooldownSeconds), 0f, 1f) : 0f;
            int clampedStacks = math.clamp(stacks, 0, MaxStacks);
            if (!showCd && clampedStacks == 0 && statusRemaining01 <= 0f) return;

            _entries[_count++] = new UnitGaugeEntry
            {
                UnitId = unitId,
                CooldownProgress = cdProg,
                DrawCooldown = showCd,
                StackCount = clampedStacks,
                StatusRemaining01 = math.clamp(statusRemaining01, 0f, 1f),
            };
        }

        public bool TryGet(int index, out UnitGaugeEntry entry)
        {
            if (index >= 0 && index < _count)
            {
                entry = _entries[index];
                return true;
            }
            entry = default;
            return false;
        }

        public void Dispose()
        {
            if (_entries.IsCreated) _entries.Dispose();
        }
    }
}
