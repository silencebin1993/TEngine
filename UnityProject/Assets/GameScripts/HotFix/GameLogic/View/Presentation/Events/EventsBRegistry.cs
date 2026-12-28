// M5 / PL-EVT-01 Registration bridge for world event visuals 5..8.
namespace GameLogic.View.Presentation.Events
{
    /// <summary>Registers the second half (events 5..8) of world event visuals into <see cref="WorldEventsPresentationModule"/>.</summary>
    public static class EventsBRegistry
    {
        public static void RegisterAll(WorldEventsPresentationModule module)
        {
            if (module == null)
            {
                return;
            }

            module.RegisterVisual(new DecoyTerminalVisual());
            module.RegisterVisual(new WhiteTideDropVisual());
            module.RegisterVisual(new FlagshipEventVisual());
            module.RegisterVisual(new BossMegaEventVisual());
        }
    }
}
