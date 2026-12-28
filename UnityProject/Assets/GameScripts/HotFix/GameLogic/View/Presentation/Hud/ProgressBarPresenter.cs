// PL-HUD-01c → production/design/presentation-track/handoff/PL-HUD-01c.md
using System.Collections.Generic;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public enum WorldProgressKind : byte
    {
        Build = 0,
        Upgrade = 1,
        Uplink = 2,
    }

    /// <summary>PL-HUD-01c 建造/升级/接入读条呈现器（O(进行中数)，零硬编码中文）。</summary>
    public sealed class ProgressBarPresenter
    {
        private readonly Dictionary<int, float> _bars = new Dictionary<int, float>(32);

        public int ActiveCount => _bars.Count;

        public void SetProgress(int key, float progress01)
        {
            float clamped = Mathf.Clamp01(progress01);
            if (clamped >= 1f)
            {
                _bars.Remove(key);
                return;
            }
            if (_bars.TryGetValue(key, out float prev) && clamped < prev)
            {
                clamped = prev; // 读条单调不减
            }
            _bars[key] = clamped;
        }

        public bool TryGet(int key, out float progress01) => _bars.TryGetValue(key, out progress01);

        public void Remove(int key) => _bars.Remove(key);

        public void Clear() => _bars.Clear();
    }
}
