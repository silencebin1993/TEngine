// PL-MAT-02 → production/design/presentation-track/handoff/PL-MAT-02.md
using System.Collections.Generic;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-MAT-02 受损 2 级迟滞驱动器（100%->0, <=60%->1, <=30%->2，5% 迟滞防抖；
    /// 仅跨阈值时写入 _PaletteLayer；mat.weathering 默认关闭等待 art-rules 修订批准）。
    /// </summary>
    public sealed class DamageTierDriver
    {
        public const float Tier1Enter = 0.60f;
        public const float Tier2Enter = 0.30f;
        public const float Hysteresis = 0.05f;
        public const int MaxTier2SmokeSources = 24;

        private readonly Dictionary<int, int> _tiers = new Dictionary<int, int>(128);
        public int WriteCount { get; private set; }
        public bool WeatheringEnabled { get; set; } // 默认 false（D30）

        public int Evaluate(int entityId, float hpRatio)
        {
            int cur = _tiers.TryGetValue(entityId, out int t) ? t : 0;
            int next = cur;
            if (cur == 0)
            {
                if (hpRatio <= Tier2Enter) next = 2;
                else if (hpRatio <= Tier1Enter) next = 1;
            }
            else if (cur == 1)
            {
                if (hpRatio <= Tier2Enter) next = 2;
                else if (hpRatio > Tier1Enter + Hysteresis) next = 0;
            }
            else
            {
                if (hpRatio > Tier1Enter + Hysteresis) next = 0;
                else if (hpRatio > Tier2Enter + Hysteresis) next = 1;
            }

            if (next != cur)
            {
                _tiers[entityId] = next;
                WriteCount++;
            }
            return next;
        }

        public void Clear()
        {
            _tiers.Clear();
            WriteCount = 0;
        }
    }
}
