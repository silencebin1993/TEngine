// PL-LOOK-01 → production/design/presentation-track/handoff/PL-LOOK-01.md
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public sealed class LookDirector
    {
        public LookPresetData Current => LookPresetRegistry.Active;
        public void ApplyPreset(string id) => LookPresetRegistry.Select(id);

        public float ClampNightBrightness(float computed, float userFloor) =>
            Mathf.Max(computed, userFloor);
    }
}
