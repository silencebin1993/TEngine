// M5 / PL-EVT-01 Quantitative self-check and 55-deg campaign integration captures for all 8 world events (no [MenuItem]).
using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.Settings;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using GameLogic.View.Presentation.Events;
using GameLogic.View.Presentation.Vfx;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using static GameLogic.EditorTools.PresentationValidate;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class WorldEventsValidate
    {
        public const string EvidenceDir = "f:/Project/BinGames/production/qa/evidence/art_integration_m5";
        public const int ShotWidth = 1280;
        public const int ShotHeight = 720;
        public const float CameraPitchDeg = 55f;
        public const float MagentaMaxRatio = 0.005f;
        public const float BlackMaxRatio = 0.90f;
        public const float MinTelegraphSeconds = WorldEventVisualBase.MinThreatTelegraphSeconds;
        public const float MaxAllowedPulseHz = WorldEventVisualBase.MaxPulseHz;
        private const float FixedDt = 1f / 60f;
        private const string ArtMapPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_content_map.json";

        [Serializable]
        private sealed class ShotReport
        {
            public string name;
            public string file;
            public float pitchDeg;
            public float magentaRatio;
            public float blackRatio;
            public int activeArtCount;
            public int eventObjectCount;
            public bool passed;
            public string error;
        }

        [Serializable]
        private sealed class CaptureReport
        {
            public string device;
            public string colorSpace;
            public int width;
            public int height;
            public float cameraPitchDeg;
            public int passed;
            public int failed;
            public List<ShotReport> shots = new List<ShotReport>();
        }

        public static void Run()
        {
            Expect(PresentationFeatureRegistry.IsRegistered(PresentationFeatureRegistry.EventsId),
                "pl.events registered in PresentationFeatureRegistry");

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedEvents = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.EventsId);
            bool savedFlash = GameSettings.FlashReductionEnabled;

            var mod = new WorldEventsPresentationModule();
            var created = new List<GameObject>();

            try
            {
                GameSettings.SetFlashReductionEnabled(false);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(mod);

                Expect(mod.RegisteredVisualCount == 8 && WorldEventsPresentationModule.ActiveInstance == mod,
                    $"All 8 world event visuals registered (count={mod.RegisteredVisualCount})");

                double simT = 10.0;
                int frame = 1;

                // ── Event 1: Worm breach & dive ──
                var worm = mod.Worm;
                Expect(worm != null, "Event 1 WormEventVisual registered");
                int shakesBefore = worm.BreachShakeCount;
                worm.TriggerBreach(new Vector3(0f, 0f, 0f), simT, 0.1f);
                Expect(worm.LastTelegraphSeconds >= MinTelegraphSeconds - 1e-4f,
                    $"Worm breach telegraph clamped >= {MinTelegraphSeconds:F1}s (requested 0.1s -> {worm.LastTelegraphSeconds:F2}s)");
                Expect(worm.LastPulseHz <= MaxAllowedPulseHz + 1e-4f && worm.ActiveObjectCount > 0,
                    $"Worm breach active={worm.ActiveObjectCount}, pulse={worm.LastPulseHz:F2}Hz <= {MaxAllowedPulseHz:F1}Hz");
                simT = AdvanceFrames(simT, ref frame, 0.90f);
                Expect(worm.BreachShakeCount > shakesBefore,
                    $"Worm breach triggered shake after telegraph (count={worm.BreachShakeCount})");
                simT = AdvanceFrames(simT, ref frame, WormEventVisual.BreachBurstSeconds + 0.25f);
                Expect(worm.ActiveObjectCount == 0, $"Worm breach auto-cleaned ActiveObjectCount={worm.ActiveObjectCount}");

                worm.TriggerDive(new Vector3(2f, 0f, 1f), simT);
                Expect(worm.ActiveObjectCount > 0 && worm.LastPulseHz <= MaxAllowedPulseHz + 1e-4f,
                    $"Worm dive active={worm.ActiveObjectCount}, pulse={worm.LastPulseHz:F2}Hz");
                simT = AdvanceFrames(simT, ref frame, WormEventVisual.DiveSeconds + 0.20f);
                Expect(worm.ActiveObjectCount == 0, $"Worm dive auto-cleaned ActiveObjectCount={worm.ActiveObjectCount}");

                // ── Event 2: Signal Ghost possession (normal vs flashReduced static) ──
                var ghost = mod.Ghost;
                Expect(ghost != null, "Event 2 SignalGhostVisual registered");
                var ghostTarget = new GameObject("ghost_target_dummy");
                ghostTarget.transform.position = new Vector3(1f, 0f, 2f);
                created.Add(ghostTarget);

                // Normal mode: pulse <= 3.0 Hz and active glitch offset
                GameSettings.SetFlashReductionEnabled(false);
                ghost.TriggerPossess(701, ghostTarget.transform, 2.0f, simT);
                simT = AdvanceFrames(simT, ref frame, 0.08f);
                float normalHz = ghost.ActivePulseHz;
                float normalAmp = ghost.CurrentGlitchAmplitude;
                Expect(ghost.IsPossessing(701) && normalHz > 0f && normalHz <= MaxAllowedPulseHz + 1e-4f && normalAmp > 0f,
                    $"Signal Ghost normal mode: hz={normalHz:F2}Hz <= {MaxAllowedPulseHz:F1}Hz, glitchAmp={normalAmp:F3}m");

                // Reduced flash mode: completely static (zero pulse, zero jitter, identical transform & MPB color)
                GameSettings.SetFlashReductionEnabled(true);
                simT = AdvanceFrames(simT, ref frame, 0.05f);
                Transform shell = WorldEventVisualBase.EventsRootExists
                    ? WorldEventVisualBase.EventsRoot.Find("SignalGhostShell")
                    : null;
                Expect(shell != null, "SignalGhostShell object found under [WorldEvents]");
                Vector3 staticPos0 = shell != null ? shell.position : Vector3.zero;
                Vector3 staticScale0 = shell != null ? shell.localScale : Vector3.zero;
                var mpb = new MaterialPropertyBlock();
                Color staticCol0 = Color.clear;
                if (shell != null)
                {
                    shell.GetComponent<Renderer>().GetPropertyBlock(mpb);
                    staticCol0 = mpb.GetColor(WorldEventVisualBase.BaseColorId);
                }

                float reducedHzMax = ghost.ActivePulseHz;
                float reducedAmpMax = ghost.CurrentGlitchAmplitude;
                bool staticConsistent = shell != null;
                for (int s = 0; s < 12; s++)
                {
                    simT = AdvanceFrames(simT, ref frame, 0.05f);
                    if (ghost.ActivePulseHz > reducedHzMax) reducedHzMax = ghost.ActivePulseHz;
                    if (ghost.CurrentGlitchAmplitude > reducedAmpMax) reducedAmpMax = ghost.CurrentGlitchAmplitude;
                    if (shell != null)
                    {
                        shell.GetComponent<Renderer>().GetPropertyBlock(mpb);
                        Color c = mpb.GetColor(WorldEventVisualBase.BaseColorId);
                        if (Vector3.Distance(shell.position, staticPos0) > 1e-5f ||
                            Vector3.Distance(shell.localScale, staticScale0) > 1e-5f ||
                            Vector4.Distance(c, staticCol0) > 1e-5f)
                        {
                            staticConsistent = false;
                        }
                    }
                }
                Expect(ghost.LastFlashReduced && reducedHzMax == 0f && reducedAmpMax == 0f && staticConsistent,
                    $"Signal Ghost flashReduced=true static: maxHz={reducedHzMax:F2}, maxAmp={reducedAmpMax:F3}, consistent={staticConsistent}");

                GameSettings.SetFlashReductionEnabled(false);
                ghost.EndPossess(701);
                Expect(ghost.ActiveObjectCount == 0 && !ghost.IsPossessing(701),
                    $"Signal Ghost EndPossess cleaned ActiveObjectCount={ghost.ActiveObjectCount}");

                // ── Event 3: Orbital Drop (3 stages + telegraph clamp) ──
                var orbital = mod.Orbital;
                Expect(orbital != null, "Event 3 OrbitalDropVisual registered");
                int impactsBefore = orbital.ImpactCount;
                orbital.TriggerDrop(new Vector3(-3f, 0f, 1f), simT, 0.2f);
                Expect(orbital.LastTelegraphSeconds >= MinTelegraphSeconds - 1e-4f,
                    $"Orbital drop telegraph clamped >= {MinTelegraphSeconds:F1}s (requested 0.2s -> {orbital.LastTelegraphSeconds:F2}s)");
                Expect(orbital.LastPulseHz <= MaxAllowedPulseHz + 1e-4f && orbital.GetStage(0) == 0,
                    $"Orbital stage 0 telegraph: pulse={orbital.LastPulseHz:F2}Hz, active={orbital.ActiveObjectCount}");
                simT = AdvanceFrames(simT, ref frame, orbital.LastTelegraphSeconds + 0.15f);
                bool sawStage1 = orbital.GetStage(0) == 1;
                simT = AdvanceFrames(simT, ref frame, OrbitalDropVisual.DescentSeconds + 0.10f);
                bool sawStage2 = orbital.GetStage(0) == 2 && orbital.ImpactCount == impactsBefore + 1;
                simT = AdvanceFrames(simT, ref frame, OrbitalDropVisual.ShockwaveSeconds + 0.20f);
                Expect(sawStage1 && sawStage2 && orbital.ActiveObjectCount == 0,
                    $"Orbital stages (1={sawStage1}, 2={sawStage2}), cleaned ActiveObjectCount={orbital.ActiveObjectCount}");

                // ── Event 4: Wandering Caravan ──
                var caravan = mod.Caravan;
                Expect(caravan != null, "Event 4 CaravanEventVisual registered");
                caravan.TriggerArrive(new Vector3(-8f, 0f, 0f), new Vector3(0f, 0f, 0f), simT, 0.5f, 0.4f);
                Expect(caravan.ActiveObjectCount > 0 && caravan.LastPulseHz <= CaravanEventVisual.MaxDockPulseHz + 1e-4f &&
                       caravan.LastPulseHz <= MaxAllowedPulseHz + 1e-4f,
                    $"Caravan arrive active={caravan.ActiveObjectCount}, pulse={caravan.LastPulseHz:F2}Hz <= {CaravanEventVisual.MaxDockPulseHz:F1}Hz");
                simT = AdvanceFrames(simT, ref frame, 1.1f);
                Expect(caravan.ActiveObjectCount == 0, $"Caravan arrive auto-cleaned ActiveObjectCount={caravan.ActiveObjectCount}");

                caravan.TriggerDepart(new Vector3(0f, 0f, 0f), new Vector3(8f, 0f, 0f), simT, 0.4f);
                Expect(caravan.ActiveObjectCount > 0, $"Caravan depart active={caravan.ActiveObjectCount}");
                simT = AdvanceFrames(simT, ref frame, 0.6f);
                Expect(caravan.ActiveObjectCount == 0, $"Caravan depart auto-cleaned ActiveObjectCount={caravan.ActiveObjectCount}");

                // ── Event 5: Decoy Terminal ──
                var decoy = mod.FindVisual<DecoyTerminalVisual>();
                Expect(decoy != null, "Event 5 DecoyTerminalVisual registered");
                decoy.TriggerDecoy(new Vector3(3f, 0f, -2f), simT, 0.5f);
                Expect(decoy.DecoyCount == 1 && decoy.LastPulseHz <= DecoyTerminalVisual.MaxDecoyPulseHz + 1e-4f &&
                       decoy.LastPulseHz <= MaxAllowedPulseHz + 1e-4f,
                    $"Decoy glint active={decoy.ActiveObjectCount}, pulse={decoy.LastPulseHz:F2}Hz <= {DecoyTerminalVisual.MaxDecoyPulseHz:F1}Hz");
                int ambushShocksBefore = decoy.AmbushShockwaveCount;
                decoy.TriggerAmbush(new Vector3(3f, 0f, -2f), simT, 0.15f);
                Expect(decoy.LastTelegraphSeconds >= MinTelegraphSeconds - 1e-4f &&
                       decoy.DecoyCount == 0 && decoy.AmbushCount == 1 && decoy.ActiveObjectCount >= 3,
                    $"Decoy ambush telegraph clamped >= {MinTelegraphSeconds:F1}s & seamlessly takes over terminal model (requested 0.15s -> {decoy.LastTelegraphSeconds:F2}s, decoys={decoy.DecoyCount}, ambushes={decoy.AmbushCount}, objs={decoy.ActiveObjectCount})");
                simT = AdvanceFrames(simT, ref frame, decoy.LastTelegraphSeconds + 0.10f);
                bool ambushFired = decoy.AmbushShockwaveCount > ambushShocksBefore;
                simT = AdvanceFrames(simT, ref frame, DecoyTerminalVisual.AmbushShockwaveSeconds + 0.25f);
                Expect(ambushFired && decoy.ActiveObjectCount == 0,
                    $"Decoy ambush fired={ambushFired}, cleaned ActiveObjectCount={decoy.ActiveObjectCount}");

                // ── Event 6: White Tide Drop (revealed=false hides fleet dots) ──
                var whiteTide = mod.FindVisual<WhiteTideDropVisual>();
                Expect(whiteTide != null, "Event 6 WhiteTideDropVisual registered");
                var dropPoints = new[]
                {
                    new Vector3(-5f, 0f, 3f),
                    new Vector3(0f, 0f, 4f),
                    new Vector3(5f, 0f, 3f),
                };
                whiteTide.TriggerInvasion(dropPoints, simT, false, 0.1f);
                Expect(whiteTide.ActiveObjectCount == 0 && !whiteTide.FleetLayerVisible &&
                       whiteTide.FleetDotCount == 0 && whiteTide.DropColumnCount == 0,
                    $"WhiteTide unrevealed hides fleet dots & columns (active={whiteTide.ActiveObjectCount}, fleet={whiteTide.FleetLayerVisible})");

                int wtImpactsBefore = whiteTide.ImpactCount;
                whiteTide.TriggerInvasion(dropPoints, simT, true, 0.1f);
                Expect(whiteTide.LastTelegraphSeconds >= MinTelegraphSeconds - 1e-4f &&
                       whiteTide.LastPulseHz <= MaxAllowedPulseHz + 1e-4f &&
                       whiteTide.FleetLayerVisible &&
                       whiteTide.FleetDotCount == WhiteTideDropVisual.MaxFleetDots &&
                       whiteTide.DropColumnCount == dropPoints.Length,
                    $"WhiteTide revealed: telegraph={whiteTide.LastTelegraphSeconds:F2}s, pulse={whiteTide.LastPulseHz:F2}Hz, fleetDots={whiteTide.FleetDotCount}, cols={whiteTide.DropColumnCount}");
                simT = AdvanceFrames(simT, ref frame, whiteTide.LastTelegraphSeconds + 0.15f);
                bool wtImpacted = whiteTide.ImpactCount == wtImpactsBefore + dropPoints.Length;
                simT = AdvanceFrames(simT, ref frame, WhiteTideDropVisual.ImpactShockwaveSeconds + 0.70f);
                Expect(wtImpacted && whiteTide.ActiveObjectCount == 0 && !whiteTide.FleetLayerVisible,
                    $"WhiteTide impacted={wtImpacted}, auto-cleaned ActiveObjectCount={whiteTide.ActiveObjectCount}");

                // ── Event 7: Endgame Vanguard Flagship (Phase 1 -> 2 -> bombardment -> disintegrate) ──
                var flagship = mod.FindVisual<FlagshipEventVisual>();
                Expect(flagship != null, "Event 7 FlagshipEventVisual registered");
                int camCountBefore = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Length;
                flagship.SetPhase(1, new Vector3(0f, 0f, 0f), simT);
                Expect(flagship.CurrentPhase == 1 && Mathf.Abs(flagship.SilhouetteAltitude - FlagshipEventVisual.Phase1Altitude) < 0.1f &&
                       flagship.ActiveObjectCount > 0,
                    $"Flagship phase 1 hover: alt={flagship.SilhouetteAltitude:F2}m, active={flagship.ActiveObjectCount}");
                flagship.SetPhase(2, new Vector3(0f, 0f, 0f), simT);
                simT = AdvanceFrames(simT, ref frame, 0.8f);
                Expect(flagship.CurrentPhase == 2 && flagship.SilhouetteAltitude < FlagshipEventVisual.Phase1Altitude - 1.0f,
                    $"Flagship phase 2 descent: alt={flagship.SilhouetteAltitude:F2}m");
                flagship.TriggerBombardment(new Vector3(2f, 0f, -2f), simT, 0.05f);
                Expect(flagship.LastTelegraphSeconds >= MinTelegraphSeconds - 1e-4f &&
                       flagship.LastPulseHz <= MaxAllowedPulseHz + 1e-4f &&
                       flagship.BombardmentCount >= 1,
                    $"Flagship bombardment telegraph={flagship.LastTelegraphSeconds:F2}s, pulse={flagship.LastPulseHz:F2}Hz");
                simT = AdvanceFrames(simT, ref frame, flagship.LastTelegraphSeconds + FlagshipEventVisual.BombardmentImpactSeconds + 0.2f);
                flagship.TriggerRetreatDisintegrate(new Vector3(0f, 0f, 0f), simT);
                Expect(flagship.IsDisintegrating, "Flagship retreat disintegration started");
                simT = AdvanceFrames(simT, ref frame, FlagshipEventVisual.DisintegrateSeconds + 0.35f);
                int camCountAfter = Object.FindObjectsByType<Camera>(FindObjectsSortMode.None).Length;
                Expect(flagship.ActiveObjectCount == 0 && flagship.CurrentPhase == 0 && !flagship.IsDisintegrating && camCountAfter == camCountBefore,
                    $"Flagship disintegrated & cleaned ActiveObjectCount={flagship.ActiveObjectCount}, cameraUntouched={camCountAfter == camCountBefore}");

                // ── Event 8: Faction Boss Phase Shift & 5-Stage Return Megastructure ──
                var bossMega = mod.FindVisual<BossMegaEventVisual>();
                Expect(bossMega != null, "Event 8 BossMegaEventVisual registered");
                string[] factions = { "silent", "foundry", "clarity", "overclock", "fleet" };
                var factionColors = new Color[factions.Length];
                bool allBossTelegraphOk = true;
                bool allBossPulseOk = true;
                for (int i = 0; i < factions.Length; i++)
                {
                    bossMega.TriggerBossPhaseShift($"boss_{factions[i]}", factions[i], new Vector3(i * 2f - 4f, 0f, 0f), i + 1, simT, 0.1f);
                    factionColors[i] = bossMega.LastFactionColor;
                    if (bossMega.LastTelegraphSeconds < MinTelegraphSeconds - 1e-4f) allBossTelegraphOk = false;
                    if (bossMega.LastPulseHz > BossMegaEventVisual.MaxBossPulseHz + 1e-4f ||
                        bossMega.LastPulseHz > MaxAllowedPulseHz + 1e-4f) allBossPulseOk = false;
                }
                bool distinctFactions = factionColors[0] != factionColors[1] &&
                                        factionColors[1] != factionColors[2] &&
                                        factionColors[2] != factionColors[3] &&
                                        factionColors[3] != factionColors[4];
                Expect(allBossTelegraphOk && allBossPulseOk && distinctFactions,
                    $"Boss phase shifts (5 factions): telegraph>=0.8={allBossTelegraphOk}, pulse<=2.5={allBossPulseOk}, distinctColors={distinctFactions}");
                simT = AdvanceFrames(simT, ref frame, MinTelegraphSeconds + BossMegaEventVisual.PhaseShockwaveSeconds + 0.30f);
                Expect(bossMega.ActiveShiftCount == 0 && bossMega.ActiveObjectCount == 0,
                    $"Boss phase shifts cleaned ActiveShiftCount={bossMega.ActiveShiftCount}, ActiveObjectCount={bossMega.ActiveObjectCount}");

                // Megastructure stages 1..5 progressive elevation -> stage 0 clear
                float prevElev = -1f;
                bool monoElev = true;
                for (int stage = 1; stage <= BossMegaEventVisual.MaxMegastructureStages; stage++)
                {
                    bossMega.SetMegastructureStage(stage, Vector3.zero, simT);
                    simT = AdvanceFrames(simT, ref frame, 0.05f);
                    if (bossMega.MegastructureStage != stage || bossMega.MegastructureElevation <= prevElev)
                    {
                        monoElev = false;
                    }
                    prevElev = bossMega.MegastructureElevation;
                }
                bossMega.SetMegastructureStage(0, Vector3.zero, simT);
                Expect(monoElev && bossMega.MegastructureStage == 0 && bossMega.ActiveObjectCount == 0,
                    $"Megastructure stages 1..5 monotonic={monoElev}, stage 0 cleaned ActiveObjectCount={bossMega.ActiveObjectCount}");

                // ── Global zero residual check ──
                Expect(WorldEventsPresentationModule.TotalActiveObjectCount == 0 && WorldEventVisualBase.EventsRootChildCount == 0,
                    $"Total residual check after all 8 events: TotalActiveObjectCount={WorldEventsPresentationModule.TotalActiveObjectCount}, rootChildren={WorldEventVisualBase.EventsRootChildCount}");

                // ── Idle zero GC check ──
                bool idleZeroGc = MeasureZeroAlloc(() =>
                {
                    for (int f = 0; f < 60; f++)
                    {
                        simT += FixedDt;
                        PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, frame++, 0f, false, true, "m5evt", null, 1f, 1f, simT));
                    }
                }, out string gcDetail);
                Expect(idleZeroGc, "Idle WorldEventsPresentationModule 60 frames zero GC: " + gcDetail);

                // ── Per-event sub-switch off suppresses spawn & clears residuals ──
                VerifySubSwitchIsolation(mod, ghostTarget.transform, ref simT, ref frame);

                // ── Campaign live read-only sync triggers events automatically from CampaignState ──
                VerifyCampaignAutoSync(mod, ref simT, ref frame);

                // Full clear check
                mod.ClearAll();
                Expect(WorldEventsPresentationModule.TotalActiveObjectCount == 0 && !WorldEventVisualBase.EventsRootExists,
                    $"After ClearAll: TotalActiveObjectCount={WorldEventsPresentationModule.TotalActiveObjectCount}, rootExists={WorldEventVisualBase.EventsRootExists}");
            }
            finally
            {
                PresentationHost.Unregister(mod);
                mod.ClearAll();
                GameSettings.SetFlashReductionEnabled(savedFlash);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, savedEvents);
                PresentationHost.Reconcile();
                DestroyAll(created);
            }

            // ── Master switch pl.events ON/OFF 4-hash determinism ──
            bool hashOk = PresentationSimHash.CheckOnOff(out string hashDetail, new WorldEventsPresentationModule());
            Expect(hashOk, "pl.events ON/OFF sim hash identical: " + hashDetail);
        }

        private static void VerifySubSwitchIsolation(WorldEventsPresentationModule mod, Transform ghostTarget, ref double simT, ref int frame)
        {
            var cases = new (string Id, Action<WorldEventsPresentationModule, double> Trigger)[]
            {
                (WorldEventIds.Worm, (m, t) => m.Worm.TriggerBreach(Vector3.zero, t, 1.0f)),
                (WorldEventIds.Ghost, (m, t) => m.Ghost.TriggerPossess(901, ghostTarget, 2.0f, t)),
                (WorldEventIds.Orbital, (m, t) => m.Orbital.TriggerDrop(Vector3.zero, t, 1.0f)),
                (WorldEventIds.Caravan, (m, t) => m.Caravan.TriggerArrive(new Vector3(-4f, 0f, 0f), Vector3.zero, t)),
                (WorldEventIds.Decoy, (m, t) => m.FindVisual<DecoyTerminalVisual>().TriggerDecoy(Vector3.zero, t)),
                (WorldEventIds.WhiteTide, (m, t) => m.FindVisual<WhiteTideDropVisual>().TriggerInvasion(new[] { Vector3.zero }, t, true, 1.0f)),
                (WorldEventIds.Flagship, (m, t) => m.FindVisual<FlagshipEventVisual>().SetPhase(1, Vector3.zero, t)),
                (WorldEventIds.BossMega, (m, t) => m.FindVisual<BossMegaEventVisual>().SetMegastructureStage(2, Vector3.zero, t)),
            };

            bool allOk = true;
            var failures = new List<string>();
            for (int i = 0; i < cases.Length; i++)
            {
                string id = cases[i].Id;
                IWorldEventVisual v = mod.FindVisualById(id);

                // First trigger while enabled -> verify objects spawned, then toggle off -> verify immediate cleanup
                WorldEventsPresentationModule.SetSubEnabled(id, true);
                cases[i].Trigger(mod, simT);
                int activeWhenOn = v != null ? v.ActiveObjectCount : 0;

                WorldEventsPresentationModule.SetSubEnabled(id, false);
                int activeAfterToggleOff = v != null ? v.ActiveObjectCount : -1;

                // Trigger again while disabled -> verify zero objects spawned
                cases[i].Trigger(mod, simT);
                int activeWhileOff = v != null ? v.ActiveObjectCount : -1;

                bool disabledStateOk = !WorldEventsPresentationModule.IsSubEnabled(id) &&
                                       activeWhenOn > 0 &&
                                       activeAfterToggleOff == 0 &&
                                       activeWhileOff == 0;
                if (!disabledStateOk)
                {
                    allOk = false;
                    failures.Add($"{id}(on={activeWhenOn},afterOff={activeAfterToggleOff},whileOff={activeWhileOff})");
                }

                // Restore sub-switch cleanly
                WorldEventsPresentationModule.SetSubEnabled(id, true);
                simT = AdvanceFrames(simT, ref frame, 0.02f);
            }

            Expect(allOk && WorldEventsPresentationModule.TotalActiveObjectCount == 0,
                $"All 8 sub-switches suppress spawn & clear residuals when off (total={WorldEventsPresentationModule.TotalActiveObjectCount}{(failures.Count > 0 ? ", fails=" + string.Join(",", failures) : "")})");
        }

        private static void VerifyCampaignAutoSync(WorldEventsPresentationModule mod, ref double simT, ref int frame)
        {
            CampaignState savedSession = CampaignSession.Current;
            int savedSlot = CampaignSession.ActiveSlotIndex;
            try
            {
                mod.ClearAll();
                CampaignState state = CampaignState.CreateNew("m5_auto_sync", "Standard", 2026);
                state.Vibration.Worms = new[]
                {
                    new WormRecord { Serial = 11, State = GameLogic.Campaign.Env.WormEventService.StateWarned, HotX = 3f, HotY = -2f },
                };
                state.DirectorEvents.Active = new[]
                {
                    new EventDirectorInstanceRecord { Serial = 21, EventId = GameLogic.Campaign.Env.OrbitalDropService.EventId, State = 1, X = -4f, Y = 2f },
                    new EventDirectorInstanceRecord { Serial = 22, EventId = GameLogic.Campaign.Env.DecoyTerminalService.EventId, State = 1, X = 6f, Y = 5f },
                };
                state.Progress.Flagship.Phase = GameLogic.Campaign.Endgame.FlagshipService.PhaseOrbital;
                state.Progress.Mega.StageIndex = 2;
                state.BuildingRecords = new[]
                {
                    new BuildingRecord { BuildingId = "home:megastructure_site", BuildingTypeId = "megastructure_site", Position = new Vector2(12f, 0f) },
                };

                CampaignSession.Set(0, state);
                simT = AdvanceFrames(simT, ref frame, 0.1f);

                bool wormAuto = mod.Worm.ActiveEntryCount > 0;
                bool orbitalAuto = mod.Orbital.ActiveDropCount > 0;
                bool decoyAuto = mod.FindVisual<DecoyTerminalVisual>().DecoyCount > 0;
                bool flagshipAuto = mod.FindVisual<FlagshipEventVisual>().CurrentPhase == 1;
                bool megaAuto = mod.FindVisual<BossMegaEventVisual>().MegastructureStage == 3;
                Expect(wormAuto && orbitalAuto && decoyAuto && flagshipAuto && megaAuto,
                    $"主战役状态只读同步自动触发世界事件：worm={wormAuto}, orbital={orbitalAuto}, decoy={decoyAuto}, flagship={flagshipAuto}, mega={megaAuto}");
            }
            finally
            {
                mod.ClearAll();
                if (savedSession != null)
                {
                    CampaignSession.Set(savedSlot, savedSession);
                }
                else
                {
                    CampaignSession.Clear();
                }
            }
        }

        // ── GPU 55-deg Campaign Integration Captures (run without -nographics) ──

        public static void CaptureM5ShotsFromCommandLine()
        {
            Directory.CreateDirectory(EvidenceDir);
            var report = new CaptureReport
            {
                device = $"{SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})",
                colorSpace = QualitySettings.activeColorSpace.ToString(),
                width = ShotWidth,
                height = ShotHeight,
                cameraPitchDeg = CameraPitchDeg,
            };

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError("[WorldEventsValidate] CaptureM5Shots requires GPU (remove -nographics).");
                report.failed = 1;
                File.WriteAllText(Path.Combine(EvidenceDir, "report.json"), JsonUtility.ToJson(report, true));
                if (Application.isBatchMode) EditorApplication.Exit(2);
                return;
            }

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
            bool savedEvents = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.EventsId);
            bool savedFlash = GameSettings.FlashReductionEnabled;

            try
            {
                GameSettings.SetFlashReductionEnabled(false);
                VfxCueBinding.Bind();
                report.shots.Add(CaptureCampaignHomeScarsShot("campaign_55_home_scars", "campaign_55_home_scars.png"));
                report.shots.Add(CaptureWormOrbitalShot("event_worm_orbital", "event_worm_orbital.png"));
                report.shots.Add(CaptureGhostCaravanDecoyShot("event_ghost_caravan_decoy", "event_ghost_caravan_decoy.png"));
                report.shots.Add(CaptureWhiteTideFlagshipShot("event_whitetide_flagship", "event_whitetide_flagship.png"));
                report.shots.Add(CaptureBossMegaShot("event_boss_mega", "event_boss_mega.png"));

                for (int i = 0; i < report.shots.Count; i++)
                {
                    if (report.shots[i].passed) report.passed++;
                    else report.failed++;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError("[WorldEventsValidate] CaptureM5Shots exception: " + ex);
                report.failed++;
            }
            finally
            {
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                ArtViewFactory.ResetOverrides();
                WorldEventVisualBase.DestroyEventsRoot();
                WorldEventVisualBase.ReleaseSharedResources();
                VfxCueBinding.Unbind();
                BinGames.Presentation.VfxPool.Clear();
                GameSettings.SetFlashReductionEnabled(savedFlash);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, savedEvents);
                PresentationHost.Reconcile();
            }

            string reportPath = Path.Combine(EvidenceDir, "report.json");
            File.WriteAllText(reportPath, JsonUtility.ToJson(report, true));
            Debug.Log($"[WorldEventsValidate] CaptureM5Shots passed={report.passed} failed={report.failed} report={reportPath}");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.failed == 0 ? 0 : 1);
            }
        }

        private static ShotReport CaptureCampaignHomeScarsShot(string name, string fileName)
        {
            var shot = new ShotReport { name = name, file = fileName, pitchDeg = CameraPitchDeg };
            var created = new List<GameObject>();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, true);
                PresentationHost.Reconcile();

                SetupStageLightingAndGround(new Color(0.28f, 0.30f, 0.27f), 50f, created);
                Camera cam = CreateCaptureCamera(new Color(0.12f, 0.15f, 0.19f), 9.0f, CameraPitchDeg, new Vector3(0f, 0.8f, 0f), created);

                var source = new EditorArtAssetSource();
                ArtViewFactory.SetAssetSource(source);
                if (File.Exists(ArtMapPath))
                {
                    ArtContentMap map = ArtContentMap.LoadFromJson(File.ReadAllText(ArtMapPath), out _, out _);
                    if (map != null && map.IsValid) ArtViewFactory.SetContentMap(map);
                }

                var entities = new (string Kind, string ContentId, Vector3 Pos, Vector3 Scale, ArtAnchorLayout Layout)[]
                {
                    ("building", "reclamation_core", new Vector3(0f, 1.5f, 0f), new Vector3(4f, 3f, 4f), ArtAnchorLayout.BuildingCube),
                    ("building", "generator", new Vector3(-6.2f, 1.25f, 2.2f), new Vector3(3f, 2.5f, 3f), ArtAnchorLayout.BuildingCube),
                    ("building", "parts_workshop", new Vector3(6.2f, 1.25f, 2.2f), new Vector3(3.5f, 2.5f, 3f), ArtAnchorLayout.BuildingCube),
                    ("turret", "turret_light", new Vector3(0f, 0.5f, 5.8f), Vector3.one, ArtAnchorLayout.TurretHead),
                    ("chassis", "chassis_wheel", new Vector3(-3.8f, 1f, -4.5f), Vector3.one, ArtAnchorLayout.UnitCapsule),
                    ("chassis", "chassis_track", new Vector3(3.8f, 1f, -4.5f), Vector3.one, ArtAnchorLayout.UnitCapsule),
                };

                for (int i = 0; i < entities.Length; i++)
                {
                    var e = entities[i];
                    GameObject go;
                    if (e.Kind == "building")
                    {
                        go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        go.GetComponent<MeshRenderer>().sharedMaterial =
                            PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.55f, 0.62f, 0.68f));
                    }
                    else if (e.Kind == "turret")
                    {
                        go = new GameObject("Turret_" + e.ContentId);
                        var dome = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                        dome.transform.SetParent(go.transform, false);
                        dome.transform.localScale = new Vector3(0.9f, 0.25f, 0.9f);
                        dome.GetComponent<MeshRenderer>().sharedMaterial =
                            PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.52f, 0.58f, 0.64f));
                    }
                    else
                    {
                        go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                        go.GetComponent<MeshRenderer>().sharedMaterial =
                            PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.35f, 0.62f, 0.78f));
                    }
                    go.name = $"{e.Kind}_{e.ContentId}";
                    go.transform.position = e.Pos;
                    go.transform.localScale = e.Scale;
                    created.Add(go);

                    string weaponId = e.ContentId == "turret_light" ? "comp_gun" : null;
                    ArtInstanceHandle h = ArtViewFactory.DressAsync(go, e.Kind, e.ContentId, e.Layout, weaponId).GetAwaiter().GetResult();
                    if (h != null && h.HasActiveArt) shot.activeArtCount++;
                }

                // 3 ground scar textures: glazed (2), frozen (3), meltpit (4)
                int[] scarKinds = { 2, 3, 4 };
                Vector2[] scarCenters =
                {
                    new Vector2(-6.0f, -2.2f),
                    new Vector2(0.0f, -2.7f),
                    new Vector2(6.0f, -2.2f),
                };
                var scars = new List<GroundMarkRecord>(3);
                for (int i = 0; i < scarKinds.Length; i++)
                {
                    string key = GroundScarVisuals.ScarKindOf(scarKinds[i]);
                    if (key != null)
                    {
                        PresentationArt.PreloadGroundScarTextureAsync(key).GetAwaiter().GetResult();
                        scars.Add(new GroundMarkRecord
                        {
                            Kind = scarKinds[i],
                            X = scarCenters[i].x,
                            Y = scarCenters[i].y,
                            Radius = 2.0f,
                        });
                    }
                }
                GroundScarVisuals.SyncRecords(scars);

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot, requireActiveArt: true);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                ArtViewFactory.ResetOverrides();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureWormOrbitalShot(string name, string fileName)
        {
            var shot = new ShotReport { name = name, file = fileName, pitchDeg = CameraPitchDeg };
            var created = new List<GameObject>();
            var mod = new WorldEventsPresentationModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(mod);

                SetupStageLightingAndGround(new Color(0.27f, 0.24f, 0.21f), 50f, created);
                Camera cam = CreateCaptureCamera(new Color(0.10f, 0.11f, 0.14f), 10.5f, CameraPitchDeg, new Vector3(0f, 3.0f, 0f), created);

                double t = 20.0;
                int frame = 1;
                mod.Worm.TriggerBreach(new Vector3(-5.0f, 0f, -0.5f), t, 1.0f);
                mod.Orbital.TriggerDrop(new Vector3(4.5f, 0f, 0.8f), t, 1.0f);

                // Advance into worm erupt plume + orbital Stage 1 meteor & tail streak descent (y ~ 10.4m, fully framed)
                t = AdvanceFrames(t, ref frame, 1.34f);
                shot.eventObjectCount = WorldEventsPresentationModule.TotalActiveObjectCount;

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot, requireActiveArt: false);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(mod);
                mod.ClearAll();
                BinGames.Presentation.VfxPool.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureGhostCaravanDecoyShot(string name, string fileName)
        {
            var shot = new ShotReport { name = name, file = fileName, pitchDeg = CameraPitchDeg };
            var created = new List<GameObject>();
            var mod = new WorldEventsPresentationModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(mod);

                SetupStageLightingAndGround(new Color(0.24f, 0.25f, 0.27f), 60f, created);
                Camera cam = CreateCaptureCamera(new Color(0.08f, 0.10f, 0.14f), 9.6f, CameraPitchDeg, new Vector3(0f, 1.2f, 0f), created);

                // 左侧：正式 3D 轮式机甲遭信号幽灵（Event 2）附身劫持
                GameObject possessedUnit = WorldEventVisualBase.TryInstantiateFormalPrefab(
                    "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab",
                    "PossessedWheeledFormal");
                if (possessedUnit != null)
                {
                    possessedUnit.transform.position = new Vector3(-8.2f, 0f, 0.4f);
                    created.Add(possessedUnit);
                }

                double t = 25.0;
                int frame = 1;
                mod.Ghost.TriggerPossess(702, possessedUnit != null ? possessedUnit.transform : null, 4.0f, t);

                // 中央：流浪商队（Event 4）沿沙尘尾迹驶向软边青色停靠信标环
                mod.Caravan.TriggerArrive(new Vector3(-3.2f, 0f, -3.2f), new Vector3(1.2f, 0f, 1.4f), t, 1.6f, 4.0f);

                // 右侧：诱饵终端（Event 5）潜伏异常柔光态 + 右前伏击预警爆发态
                var decoy = mod.FindVisual<DecoyTerminalVisual>();
                decoy.TriggerDecoy(new Vector3(7.4f, 0f, 2.2f), t, 5.0f);
                decoy.TriggerAmbush(new Vector3(7.2f, 0f, -3.4f), t, 0.85f);

                // 推进 0.98s：幽灵全息扫描力场与粒子稳定可见、商队行驶约 60% 留出清晰羽化沙尘尾迹、诱饵伏击刚冲出柔光能量束
                t = AdvanceFrames(t, ref frame, 0.98f);
                shot.eventObjectCount = WorldEventsPresentationModule.TotalActiveObjectCount;

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot, requireActiveArt: false);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(mod);
                mod.ClearAll();
                BinGames.Presentation.VfxPool.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureWhiteTideFlagshipShot(string name, string fileName)
        {
            var shot = new ShotReport { name = name, file = fileName, pitchDeg = CameraPitchDeg };
            var created = new List<GameObject>();
            var mod = new WorldEventsPresentationModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(mod);

                SetupStageLightingAndGround(new Color(0.20f, 0.23f, 0.28f), 68f, created);
                Camera cam = CreateCaptureCamera(new Color(0.06f, 0.09f, 0.14f), 16.8f, CameraPitchDeg, new Vector3(0f, 6.8f, 0f), created);

                double t = 30.0;
                int frame = 1;
                var whiteTide = mod.FindVisual<WhiteTideDropVisual>();
                var flagship = mod.FindVisual<FlagshipEventVisual>();

                whiteTide.TriggerInvasion(new[]
                {
                    new Vector3(-9.5f, 0f, -2.0f),
                    new Vector3(-5.5f, 0f, 4.5f),
                    new Vector3(9.2f, 0f, 1.5f),
                }, t, true, 1.4f);

                flagship.SetPhase(1, new Vector3(0.5f, 0f, 1.5f), t);
                flagship.TriggerBombardment(new Vector3(2.8f, 0f, -6.5f), t, 1.4f);

                t = AdvanceFrames(t, ref frame, 0.70f);
                shot.eventObjectCount = WorldEventsPresentationModule.TotalActiveObjectCount;

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot, requireActiveArt: false);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(mod);
                mod.ClearAll();
                BinGames.Presentation.VfxPool.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        private static ShotReport CaptureBossMegaShot(string name, string fileName)
        {
            var shot = new ShotReport { name = name, file = fileName, pitchDeg = CameraPitchDeg };
            var created = new List<GameObject>();
            var mod = new WorldEventsPresentationModule();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.EventsId, true);
                PresentationHost.Reconcile();
                PresentationHost.Register(mod);

                SetupStageLightingAndGround(new Color(0.22f, 0.21f, 0.25f), 75f, created);
                Camera cam = CreateCaptureCamera(new Color(0.07f, 0.08f, 0.13f), 15.6f, CameraPitchDeg, new Vector3(-0.2f, 3.0f, 0.4f), created);

                double t = 40.0;
                int frame = 1;
                var bossMega = mod.FindVisual<BossMegaEventVisual>();
                // 合理拉开两座 Boss 预警/冲击环与右侧 5 阶巨构间距（中心距 > 13.7m > 外半径之和 11.0m），杜绝预警环相交重叠
                bossMega.SetMegastructureStage(5, new Vector3(10.2f, 0f, -0.5f), t);
                bossMega.TriggerBossPhaseShift("boss_foundry_cap", "foundry", new Vector3(-11.2f, 0f, -4.2f), 2, t, 0.9f);
                bossMega.TriggerBossPhaseShift("boss_silent_cap", "silent", new Vector3(-2.2f, 0f, 6.2f), 3, t, 1.3f);

                // Advance so foundry boss shows expanding shockwave + flying armor chunks while silent boss shows telegraph ring
                t = AdvanceFrames(t, ref frame, 1.05f);
                shot.eventObjectCount = WorldEventsPresentationModule.TotalActiveObjectCount;

                RenderShotAndCheck(cam, Path.Combine(EvidenceDir, fileName), shot, requireActiveArt: false);
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.ToString();
            }
            finally
            {
                PresentationHost.Unregister(mod);
                mod.ClearAll();
                BinGames.Presentation.VfxPool.Clear();
                DestroyAll(created);
            }
            return shot;
        }

        // ── Helpers ──

        private static double AdvanceFrames(double simT, ref int frame, float durationSeconds)
        {
            int steps = Mathf.Max(1, Mathf.CeilToInt(durationSeconds / FixedDt));
            for (int i = 0; i < steps; i++)
            {
                simT += FixedDt;
                PresentationHost.Tick(new PresentationFrame(FixedDt, FixedDt, simT, frame++, 0f, false, true, "m5evt", null, 1f, 1f, simT));
                if (VfxCueBinding.ActiveVisualCount > 0)
                {
                    VfxCueBinding.SimulateActiveParticles(FixedDt);
                }
            }
            return simT;
        }

        private static void SetupStageLightingAndGround(Color groundColor, float groundSize, List<GameObject> created)
        {
            var sunGo = new GameObject("Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.intensity = 1.6f;
            sun.color = new Color(1f, 0.96f, 0.90f);
            sunGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
            sun.shadows = LightShadows.Soft;
            created.Add(sunGo);

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.36f, 0.40f, 0.46f);

            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(groundSize * 0.1f, 1f, groundSize * 0.1f);
            ground.GetComponent<MeshRenderer>().sharedMaterial =
                PresentationMaterials.Get(PresentationMaterialUse.Lit, groundColor);
            created.Add(ground);
        }

        private static Camera CreateCaptureCamera(Color bg, float orthoSize, float pitchDeg, Vector3 target, List<GameObject> created)
        {
            var camGo = new GameObject("CaptureCamera");
            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = orthoSize;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 160f;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = bg;
            cam.transform.rotation = Quaternion.Euler(pitchDeg, 0f, 0f);
            cam.transform.position = target - cam.transform.forward * 42f;
            created.Add(camGo);
            return cam;
        }

        private static void RenderShotAndCheck(Camera cam, string outPath, ShotReport shot, bool requireActiveArt)
        {
            // Must be created AFTER EditorSceneManager.NewScene and marked DontSave.
            RenderTexture rt = new RenderTexture(ShotWidth, ShotHeight, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1, hideFlags = HideFlags.DontSave };
            Texture2D tex = new Texture2D(ShotWidth, ShotHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
            try
            {
                cam.targetTexture = rt;
                cam.aspect = (float)ShotWidth / ShotHeight;
                // GPU Warmup: 预渲染 4 帧确保 Unity 6 URP 2K PBR 纹理与材质 CBuffer 完整上传，彻底杜绝首帧花屏
                for (int w = 0; w < 4; w++)
                {
                    cam.Render();
                }

                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, ShotWidth, ShotHeight), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;
                cam.targetTexture = null;

                Color32[] px = tex.GetPixels32();
                int magenta = 0;
                int black = 0;
                for (int i = 0; i < px.Length; i++)
                {
                    Color32 c = px[i];
                    if (c.r > 200 && c.b > 200 && c.g < 60) magenta++;
                    if (c.r < 6 && c.g < 6 && c.b < 6) black++;
                }

                shot.magentaRatio = (float)magenta / px.Length;
                shot.blackRatio = (float)black / px.Length;
                shot.passed = shot.magentaRatio < MagentaMaxRatio &&
                              shot.blackRatio < BlackMaxRatio &&
                              (!requireActiveArt || shot.activeArtCount > 0);
                if (!shot.passed)
                {
                    shot.error = $"magenta={shot.magentaRatio:P3}, black={shot.blackRatio:P3}, activeArt={shot.activeArtCount}, eventObjs={shot.eventObjectCount}";
                }
                File.WriteAllBytes(outPath, tex.EncodeToPNG());
            }
            finally
            {
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(tex);
            }
        }

        private static void DestroyAll(List<GameObject> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null)
                {
                    Object.DestroyImmediate(list[i]);
                }
            }
            list.Clear();
        }
    }
}
