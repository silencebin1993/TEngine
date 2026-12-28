// PL-LOG-02 / PL-LOG-03 → production/design/presentation-track/handoff/PL-LOG-02.md
using System;
using GameLogic.Campaign;
using UnityEngine;

namespace GameLogic.View.Presentation.Building
{
    /// <summary>PL-LOG-02 / PL-LOG-03：HomeValleyController 建筑生命周期轻接缝事件（默认空，零开销）。</summary>
    public static class PresentationBuildingHooks
    {
        public static Action Reset;
        public static Action<BuildingRecord, GameObject> Placed;
        public static Action<BuildingRecord, GameObject> VisualChanged;
        public static Action<string, Vector3> Removed;
    }
}
