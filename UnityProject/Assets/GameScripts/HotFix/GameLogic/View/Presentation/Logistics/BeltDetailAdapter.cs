// PL-LOG-01a → production/design/presentation-track/handoff/PL-LOG-01a.md
using BinGames.Presentation;

namespace GameLogic.View.Presentation
{
    [PresentationTime(TimeDomain.Game)]
    public sealed class BeltDetailAdapter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.BeltDetailId;
        public BeltDetailOverlay Overlay { get; } = new BeltDetailOverlay();

        public void OnEnable() => Overlay.Enabled = true;
        public void OnDisable()
        {
            Overlay.Enabled = false;
            Overlay.Reset();
        }
        public void Rebuild(RebuildReason reason) => Overlay.Reset();
        public void Tick(in PresentationFrame frame) { }
    }
}
