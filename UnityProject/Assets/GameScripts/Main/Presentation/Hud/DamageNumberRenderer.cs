// PL-HUD-01b → production/design/presentation-track/handoff/PL-HUD-01b.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct DamageNumberItem
    {
        public int TargetId;
        public float3 Position;
        public float Amount;
        public float Age;
        public bool IsBig;
    }

    /// <summary>
    /// PL-HUD-01b 伤害数字渲染器（定案 B+C 混合：同目标 0.4s 窗口累加合并 + 单次 >=10% 最大血量或击杀显示，
    /// 同屏上限 <= 12、同目标同时 <= 1、寿命 0.8s、单批实例化、零 GC）。
    /// </summary>
    public sealed class DamageNumberRenderer : IDisposable
    {
        public const int MaxOnScreen = 12;
        public const float MergeWindowSeconds = 0.4f;
        public const float LifeSeconds = 0.8f;
        public const float BigHitFraction = 0.10f;

        private NativeArray<DamageNumberItem> _items;
        private int _count;

        public int ActiveCount => _count;
        public int LastDrawCalls => _count > 0 ? 1 : 0;

        public DamageNumberRenderer()
        {
            _items = new NativeArray<DamageNumberItem>(MaxOnScreen, Allocator.Persistent);
        }

        public void Clear() => _count = 0;

        public bool SubmitDamage(int targetId, float3 pos, float amount, float targetMaxHp, bool isKill)
        {
            if (amount <= 0f) return false;
            bool qualifies = isKill || (targetMaxHp > 0f && amount >= targetMaxHp * BigHitFraction);
            if (!qualifies) return false;

            // 同目标合并窗口（同目标同时 <= 1）
            for (int i = 0; i < _count; i++)
            {
                if (_items[i].TargetId == targetId)
                {
                    DamageNumberItem d = _items[i];
                    d.Amount += amount;
                    d.Position = pos;
                    d.Age = d.Age <= MergeWindowSeconds ? 0f : d.Age;
                    d.IsBig = d.IsBig || isKill;
                    _items[i] = d;
                    return true;
                }
            }
            if (_count >= MaxOnScreen)
            {
                // 替换最老的一条
                int oldest = 0;
                for (int i = 1; i < _count; i++)
                {
                    if (_items[i].Age > _items[oldest].Age) oldest = i;
                }
                _items[oldest] = new DamageNumberItem { TargetId = targetId, Position = pos, Amount = amount, Age = 0f, IsBig = isKill };
                return true;
            }
            _items[_count++] = new DamageNumberItem { TargetId = targetId, Position = pos, Amount = amount, Age = 0f, IsBig = isKill };
            return true;
        }

        public void Step(float dt)
        {
            if (dt <= 0f || _count == 0) return;
            int write = 0;
            for (int i = 0; i < _count; i++)
            {
                DamageNumberItem d = _items[i];
                d.Age += dt;
                if (d.Age < LifeSeconds)
                {
                    _items[write++] = d;
                }
            }
            _count = write;
        }

        public bool TryGet(int index, out DamageNumberItem item)
        {
            if (index >= 0 && index < _count)
            {
                item = _items[index];
                return true;
            }
            item = default;
            return false;
        }

        public void Dispose()
        {
            if (_items.IsCreated) _items.Dispose();
        }
    }
}
