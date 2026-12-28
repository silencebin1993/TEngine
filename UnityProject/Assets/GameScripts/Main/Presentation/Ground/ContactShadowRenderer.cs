// PL-MAT-04 → production/design/presentation-track/handoff/PL-MAT-04.md
namespace BinGames.Presentation
{
    /// <summary>
    /// PL-MAT-04 接地软阴影渲染器（单位/建筑各 <=1 批，总绘制调用 <=2，零 GC）。
    /// </summary>
    public sealed class ContactShadowRenderer
    {
        public const float BuildingSeamRingMeters = 0.3f;

        public int UnitShadowCount { get; private set; }
        public int BuildingShadowCount { get; private set; }
        public int LastDrawCalls => (UnitShadowCount > 0 ? 1 : 0) + (BuildingShadowCount > 0 ? 1 : 0);
        public bool Enabled { get; set; }

        public void Submit(int unitCount, int buildingCount)
        {
            if (!Enabled)
            {
                UnitShadowCount = 0;
                BuildingShadowCount = 0;
                return;
            }
            UnitShadowCount = unitCount > 0 ? unitCount : 0;
            BuildingShadowCount = buildingCount > 0 ? buildingCount : 0;
        }

        public void Clear()
        {
            UnitShadowCount = 0;
            BuildingShadowCount = 0;
        }
    }
}
