// PL-LOG-01b → production/design/presentation-track/handoff/PL-LOG-01b.md
using BinGames.Presentation;

namespace GameLogic.View.Presentation
{
    [PresentationTime(TimeDomain.Game)]
    public sealed class PipeFlowAdapter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.PipeFlowId;
        public PipeFlowOverlay Overlay { get; } = new PipeFlowOverlay();

        public void OnEnable() => Overlay.Enabled = true;
        public void OnDisable()
        {
            Overlay.Enabled = false;
            Overlay.Reset();
        }
        public void Rebuild(RebuildReason reason) => Overlay.Reset();
        public void Tick(in PresentationFrame frame) => Overlay.Step(frame.GameDt);
    }
}
