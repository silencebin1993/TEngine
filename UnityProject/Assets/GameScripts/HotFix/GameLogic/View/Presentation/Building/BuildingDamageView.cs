// PL-MAT-02 → production/design/presentation-track/handoff/PL-MAT-02.md
using BinGames.Presentation;

namespace GameLogic.View.Presentation
{
    public sealed class BuildingDamageView
    {
        private readonly DamageTierDriver _driver = new DamageTierDriver();
        public DamageTierDriver Driver => _driver;
        public int ActiveSmokeSources { get; private set; }

        public int EvaluateBuilding(int buildingKey, float durability, float maxDurability)
        {
            float ratio = maxDurability > 0f ? durability / maxDurability : 1f;
            int tier = _driver.Evaluate(buildingKey, ratio);
            if (tier >= 2 && ActiveSmokeSources < DamageTierDriver.MaxTier2SmokeSources)
            {
                ActiveSmokeSources++;
            }
            return tier;
        }

        public void ResetSmokeCounter() => ActiveSmokeSources = 0;
    }
}
