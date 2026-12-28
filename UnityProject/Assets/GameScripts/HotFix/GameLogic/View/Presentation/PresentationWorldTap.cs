// PL-VFX-06 → production/design/presentation-track/handoff/PL-VFX-06.md
using System;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// 表现层世界事件只读旁路（默认全为 null，不改变任何模拟状态）。
    /// </summary>
    public static class PresentationWorldTap
    {
        /// <summary>S-32：建筑被摧毁时发出 (buildingId, worldPos)，供 PL-VFX-06 分段倒塌。</summary>
        public static Action<string, Vector3> BuildingDestroyed;
    }
}
