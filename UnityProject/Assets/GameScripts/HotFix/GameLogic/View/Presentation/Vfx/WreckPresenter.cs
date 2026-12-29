// PL-VFX-04 → production/design/presentation-track/handoff/PL-VFX-04.md
using BinGames.Presentation;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Env;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-VFX-04 残骸持续表现热更适配器（只读内核残骸 + OrbitalDropService.LastWreckId）。
    /// </summary>
    [PresentationTime(TimeDomain.Game)]
    public sealed class WreckPresenter : IPresentationModule
    {
        public string Id => PresentationFeatureRegistry.VfxId;

        private WreckSnapshot _snapshot;
        private int _lastOrbitalWreckId;

        public int ActiveWrecks => _snapshot != null ? _snapshot.ActiveCount : 0;
        public int SmolderingWrecks => _snapshot != null ? _snapshot.SmolderCount : 0;

        public void OnEnable()
        {
            _snapshot = new WreckSnapshot(42);
            _lastOrbitalWreckId = OrbitalDropService.LastWreckId;
        }

        public void OnDisable()
        {
            _snapshot?.Dispose();
            _snapshot = null;
        }

        public void Rebuild(RebuildReason reason)
        {
            _snapshot?.Clear();
            _lastOrbitalWreckId = OrbitalDropService.LastWreckId;
        }

        public void Tick(in PresentationFrame frame)
        {
            if (_snapshot == null) return;
            if (!PresentationCombatBridge.TryGetObservedCombatView(out ObservedCombatView combat))
            {
                _snapshot.Clear();
                return;
            }
            int orbitalId = OrbitalDropService.LastWreckId;
            _lastOrbitalWreckId = orbitalId;
            _snapshot.BeginFrame();
            int count = combat.WreckCount;
            double now = combat.Time;
            for (int i = 0; i < count; i++)
            {
                if (combat.TryGetWreck(i, out EmgWreck w))
                {
                    _snapshot.PushWreck(
                        w.Id,
                        w.SrcExtKey,
                        new float3((float)w.Pos.x, 0f, (float)w.Pos.y),
                        w.Radius,
                        w.Hp,
                        w.MaxHp,
                        w.Temp,
                        w.Charge,
                        w.Coat,
                        w.Born,
                        w.Until,
                        now,
                        w.Id == orbitalId && orbitalId != 0);
                }
            }
            _snapshot.EndFrame(now);
        }
    }
}
