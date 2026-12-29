// M5 / PL-EVT-01 主战役 8 项世界事件只读状态实时轮询同步器（零改动 FG 模拟 Service，常态帧严格零 GC）
using System;
using System.Collections.Generic;
using GameLogic.Campaign;
using GameLogic.Campaign.Endgame;
using GameLogic.Campaign.Env;
using UnityEngine;

namespace GameLogic.View.Presentation.Events
{
    /// <summary>
    /// 只读轮询 <see cref="CampaignSession.Current"/>，当 8 项世界事件在真实战役中自然发生或阶段跃迁时，
    /// 自动驱动 <see cref="WorldEventsPresentationModule"/> 内对应的正式 3D 事件演出：
    /// 1) 掘进蠕虫 2) 信号幽灵 3) 轨道坠落 4) 流浪商队 5) 诱饵终端 6) 白潮天降 7) 先遣旗舰 8) 阵营首领与五阶段返航巨构。
    /// 绝不写任何模拟字段；无活跃事件变化时零堆分配。
    /// </summary>
    internal sealed class CampaignWorldEventsSync
    {
        private const int MaxTrackedSerials = 32;

        private readonly Dictionary<int, int> _wormStates = new Dictionary<int, int>(8);
        private readonly HashSet<int> _seenOrbitalSerials = new HashSet<int>();
        private readonly Dictionary<int, int> _decoyStates = new Dictionary<int, int>(8);
        private readonly List<Vector3> _scratchDropPoints = new List<Vector3>(4);

        private int _activeGhostSerial = -1;
        private int _activeGhostTargetId;
        private int _activeCaravanSerial = -1;
        private Vector3 _lastCaravanDockPos;
        private Vector3 _lastCaravanExitPos;

        private int _lastPurgeStrikeCount = -1;
        private int _lastBeachheadDropCount = -1;
        private int _lastFlagshipPhase = -1;
        private int _lastFlagshipBombCount = -1;
        private int _lastMegaStage = -1;
        private int _lastSilentBossPhase = -1;
        private int _lastClarityBossPhase = -1;
        private int _lastEmberBossPhase = -1;

        private DecoyTerminalVisual _cachedDecoy;
        private WhiteTideDropVisual _cachedWhiteTide;
        private FlagshipEventVisual _cachedFlagship;
        private BossMegaEventVisual _cachedBossMega;

        private BuildingRecord[] _cachedBuildingRecordsRef;
        private int _cachedBuildingRecordsLen = -1;
        private bool _cachedHasMegaSite;
        private Vector3 _cachedMegaPos;

        public void Reset()
        {
            _wormStates.Clear();
            _seenOrbitalSerials.Clear();
            _decoyStates.Clear();
            _scratchDropPoints.Clear();
            _activeGhostSerial = -1;
            _activeGhostTargetId = 0;
            _activeCaravanSerial = -1;
            _lastCaravanDockPos = Vector3.zero;
            _lastCaravanExitPos = Vector3.zero;
            _lastPurgeStrikeCount = -1;
            _lastBeachheadDropCount = -1;
            _lastFlagshipPhase = -1;
            _lastFlagshipBombCount = -1;
            _lastMegaStage = -1;
            _lastSilentBossPhase = -1;
            _lastClarityBossPhase = -1;
            _lastEmberBossPhase = -1;
            _cachedDecoy = null;
            _cachedWhiteTide = null;
            _cachedFlagship = null;
            _cachedBossMega = null;
            _cachedBuildingRecordsRef = null;
            _cachedBuildingRecordsLen = -1;
            _cachedHasMegaSite = false;
            _cachedMegaPos = Vector3.zero;
        }

        public void Sync(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            if (mod == null || state == null)
            {
                return;
            }

            SyncWorms(mod, state, nowSeconds);
            SyncDirectorEvents(mod, state, nowSeconds);
            SyncWhiteTide(mod, state, nowSeconds);
            SyncFlagship(mod, state, nowSeconds);
            SyncBossesAndMegastructure(mod, state, nowSeconds);
        }

        private void SyncWorms(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            WormRecord[] worms = state.Vibration?.Worms;
            if (worms == null || worms.Length == 0)
            {
                if (_wormStates.Count > 0)
                {
                    _wormStates.Clear();
                }
                return;
            }

            for (int i = 0; i < worms.Length; i++)
            {
                WormRecord w = worms[i];
                if (w == null)
                {
                    continue;
                }

                if (!_wormStates.TryGetValue(w.Serial, out int prevState))
                {
                    _wormStates[w.Serial] = w.State;
                    if (w.State == WormEventService.StateWarned || w.State == WormEventService.StateActive)
                    {
                        mod.Worm.TriggerBreach(new Vector3(w.HotX, 0f, w.HotY), nowSeconds);
                    }
                    else if (w.State == WormEventService.StateLeaving)
                    {
                        mod.Worm.TriggerDive(new Vector3(w.HotX, 0f, w.HotY), nowSeconds);
                    }
                }
                else if (prevState != w.State)
                {
                    _wormStates[w.Serial] = w.State;
                    if (w.State == WormEventService.StateLeaving)
                    {
                        mod.Worm.TriggerDive(new Vector3(w.HotX, 0f, w.HotY), nowSeconds);
                    }
                    else if (w.State == WormEventService.StateWarned)
                    {
                        mod.Worm.TriggerBreach(new Vector3(w.HotX, 0f, w.HotY), nowSeconds);
                    }
                }
            }
        }

        private void SyncDirectorEvents(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            EventDirectorInstanceRecord[] active = state.DirectorEvents?.Active;
            bool sawGhost = false;
            bool sawCaravan = false;

            if (active != null && active.Length > 0)
            {
                for (int i = 0; i < active.Length; i++)
                {
                    EventDirectorInstanceRecord r = active[i];
                    if (r == null || string.IsNullOrEmpty(r.EventId))
                    {
                        continue;
                    }

                    if (string.Equals(r.EventId, OrbitalDropService.EventId, StringComparison.Ordinal))
                    {
                        if (_seenOrbitalSerials.Add(r.Serial))
                        {
                            if (_seenOrbitalSerials.Count > MaxTrackedSerials)
                            {
                                _seenOrbitalSerials.Clear();
                                _seenOrbitalSerials.Add(r.Serial);
                            }
                            mod.Orbital.TriggerDrop(new Vector3(r.X, 0f, r.Y), nowSeconds);
                        }
                    }
                    else if (string.Equals(r.EventId, SignalGhostService.EventId, StringComparison.Ordinal))
                    {
                        sawGhost = true;
                        if (_activeGhostSerial != r.Serial || _activeGhostTargetId != r.Target)
                        {
                            if (_activeGhostTargetId != 0)
                            {
                                mod.Ghost.EndPossess(_activeGhostTargetId);
                            }
                            _activeGhostSerial = r.Serial;
                            _activeGhostTargetId = r.Target;
                            if (r.Target != 0 && VehicleRigAdapter.TryGetBodyRoot(r.Target, out Transform bodyRoot) && bodyRoot != null)
                            {
                                mod.Ghost.TriggerPossess(r.Target, bodyRoot, 12f, nowSeconds);
                            }
                        }
                    }
                    else if (string.Equals(r.EventId, CaravanService.EventId, StringComparison.Ordinal))
                    {
                        sawCaravan = true;
                        if (_activeCaravanSerial != r.Serial)
                        {
                            _activeCaravanSerial = r.Serial;
                            Vector2 entry = CaravanService.EntryPoint(state, r);
                            Vector3 startPos = new Vector3(entry.x, 0f, entry.y);
                            Vector3 dockPos = new Vector3(r.X, 0f, r.Y);
                            _lastCaravanDockPos = dockPos;
                            _lastCaravanExitPos = startPos;
                            mod.Caravan.TriggerArrive(startPos, dockPos, nowSeconds);
                        }
                    }
                    else if (string.Equals(r.EventId, DecoyTerminalService.EventId, StringComparison.Ordinal))
                    {
                        var decoy = _cachedDecoy ??= mod.FindVisual<DecoyTerminalVisual>();
                        if (decoy != null)
                        {
                            if (!_decoyStates.TryGetValue(r.Serial, out int prevState))
                            {
                                _decoyStates[r.Serial] = r.State;
                                Vector3 pos = new Vector3(r.X, 0f, r.Y);
                                if (r.State <= 1)
                                {
                                    decoy.TriggerDecoy(pos, nowSeconds);
                                }
                                else
                                {
                                    decoy.TriggerAmbush(pos, nowSeconds);
                                }
                            }
                            else if (prevState != r.State)
                            {
                                _decoyStates[r.Serial] = r.State;
                                if (r.State >= 2)
                                {
                                    decoy.TriggerAmbush(new Vector3(r.X, 0f, r.Y), nowSeconds);
                                }
                            }
                            else if (r.State <= 1 && decoy.DecoyCount == 0)
                            {
                                // 诱饵终端仍在场等待触发：平滑续期微闪与终端本体，防止默认时长到期后凭空消失
                                decoy.RefreshDecoy(new Vector3(r.X, 0f, r.Y), nowSeconds);
                            }
                        }
                    }
                }
            }

            if (!sawGhost && _activeGhostSerial != -1)
            {
                if (_activeGhostTargetId != 0)
                {
                    mod.Ghost.EndPossess(_activeGhostTargetId);
                }
                _activeGhostSerial = -1;
                _activeGhostTargetId = 0;
            }

            if (!sawCaravan && _activeCaravanSerial != -1)
            {
                mod.Caravan.TriggerDepart(_lastCaravanDockPos, _lastCaravanExitPos, nowSeconds);
                _activeCaravanSerial = -1;
            }
        }

        private void SyncWhiteTide(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            CampaignProgressState prog = state.Progress;
            if (prog == null)
            {
                return;
            }

            PurgeWaveState purge = prog.Purge;
            BeachheadState beach = prog.Beachhead;
            bool revealed = (purge != null && purge.StartTick >= 0) || (beach != null && beach.LandedTick >= 0);
            if (!revealed)
            {
                return;
            }

            var whiteTide = _cachedWhiteTide ??= mod.FindVisual<WhiteTideDropVisual>();
            if (whiteTide == null)
            {
                return;
            }

            if (purge != null)
            {
                if (_lastPurgeStrikeCount < 0)
                {
                    _lastPurgeStrikeCount = purge.StrikeCount;
                }
                else if (purge.StrikeCount > _lastPurgeStrikeCount)
                {
                    _lastPurgeStrikeCount = purge.StrikeCount;
                    _scratchDropPoints.Clear();
                    _scratchDropPoints.Add(new Vector3(purge.LastStrikeX, 0f, purge.LastStrikeY));
                    whiteTide.TriggerInvasion(_scratchDropPoints, nowSeconds, revealed: true);
                }
            }

            if (beach != null)
            {
                if (_lastBeachheadDropCount < 0)
                {
                    _lastBeachheadDropCount = beach.DropCount;
                }
                else if (beach.DropCount > _lastBeachheadDropCount)
                {
                    _lastBeachheadDropCount = beach.DropCount;
                    Vector2 zone = Vector2.zero;
                    FlagshipService.TryZone(state, out zone);
                    _scratchDropPoints.Clear();
                    _scratchDropPoints.Add(new Vector3(zone.x, 0f, zone.y));
                    whiteTide.TriggerInvasion(_scratchDropPoints, nowSeconds, revealed: true);
                }
            }
        }

        private void SyncFlagship(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            FlagshipState fs = state.Progress?.Flagship;
            if (fs == null)
            {
                return;
            }

            var flagship = _cachedFlagship ??= mod.FindVisual<FlagshipEventVisual>();
            if (flagship == null)
            {
                return;
            }

            int phase = fs.Phase;
            if (_lastFlagshipPhase != phase)
            {
                int prev = _lastFlagshipPhase;
                _lastFlagshipPhase = phase;
                Vector2 zone = Vector2.zero;
                FlagshipService.TryZone(state, out zone);
                Vector3 pos = new Vector3(zone.x, 0f, zone.y);

                if (phase >= FlagshipService.PhaseOrbital && phase <= FlagshipService.PhaseBurst)
                {
                    flagship.SetPhase(phase, pos, nowSeconds);
                }
                else if (phase == FlagshipService.PhaseDone && prev >= FlagshipService.PhaseOrbital && prev <= FlagshipService.PhaseBurst)
                {
                    flagship.TriggerRetreatDisintegrate(pos, nowSeconds);
                }
                else if (phase == FlagshipService.PhaseNone && prev > 0)
                {
                    flagship.SetPhase(0, pos, nowSeconds);
                }
            }

            if (_lastFlagshipBombCount < 0)
            {
                _lastFlagshipBombCount = fs.BombCount;
            }
            else if (fs.BombCount > _lastFlagshipBombCount && phase >= FlagshipService.PhaseOrbital && phase <= FlagshipService.PhaseBurst)
            {
                _lastFlagshipBombCount = fs.BombCount;
                Vector2 zone = Vector2.zero;
                FlagshipService.TryZone(state, out zone);
                float angle = fs.BombCount * 1.618f;
                Vector3 target = new Vector3(zone.x + Mathf.Cos(angle) * 4.5f, 0f, zone.y + Mathf.Sin(angle) * 4.5f);
                flagship.TriggerBombardment(target, nowSeconds);
            }
        }

        private void SyncBossesAndMegastructure(WorldEventsPresentationModule mod, CampaignState state, double nowSeconds)
        {
            var bossMega = _cachedBossMega ??= mod.FindVisual<BossMegaEventVisual>();
            if (bossMega == null)
            {
                return;
            }

            // 1) 五阶段返航巨构：仅当家园存在 megastructure_site 建筑或已进入阶段推送时同步阶段表现
            MegastructureState mega = state.Progress?.Mega;
            if (mega != null)
            {
                int desiredStage = 0;
                Vector3 megaPos = Vector3.zero;
                if (TryFindMegastructureSitePos(state, out megaPos))
                {
                    desiredStage = Mathf.Clamp(mega.StageIndex + 1, 1, BossMegaEventVisual.MaxMegastructureStages);
                }
                if (desiredStage != _lastMegaStage)
                {
                    _lastMegaStage = desiredStage;
                    bossMega.SetMegastructureStage(desiredStage, megaPos, nowSeconds);
                }
            }

            // 2) 各阵营首领阶段跃迁（不叠画第二台独立模型，围绕场上已有 Boss 爆发预警环、冲击波与脱落件）
            FactionState fac = state.Factions;
            if (fac != null)
            {
                SyncOneBossPhase(bossMega, ref _lastSilentBossPhase, fac.SilentBoss != null ? fac.SilentBoss.Phase : 0, "boss_silent", "silent", nowSeconds);
                SyncOneBossPhase(bossMega, ref _lastClarityBossPhase, fac.ClarityBoss != null ? fac.ClarityBoss.Phase : 0, "boss_clarity", "clarity", nowSeconds);
                SyncOneBossPhase(bossMega, ref _lastEmberBossPhase, fac.EmberBoss != null ? fac.EmberBoss.Phase : 0, "boss_ember", "foundry", nowSeconds);
            }
        }

        private static void SyncOneBossPhase(
            BossMegaEventVisual bossMega,
            ref int lastPhase,
            int currentPhase,
            string bossId,
            string faction,
            double nowSeconds)
        {
            if (lastPhase < 0)
            {
                lastPhase = currentPhase;
                return;
            }
            if (currentPhase > lastPhase && currentPhase > 0)
            {
                lastPhase = currentPhase;
                bossMega.TriggerBossPhaseShift(
                    bossId,
                    faction,
                    Vector3.zero,
                    currentPhase,
                    nowSeconds,
                    BossMegaEventVisual.DefaultTelegraphSeconds,
                    spawnStandaloneModel: false);
            }
            else if (currentPhase < lastPhase)
            {
                lastPhase = currentPhase;
            }
        }

        private bool TryFindMegastructureSitePos(CampaignState state, out Vector3 pos)
        {
            BuildingRecord[] blds = state.BuildingRecords;
            if (blds == null)
            {
                _cachedBuildingRecordsRef = null;
                _cachedBuildingRecordsLen = -1;
                _cachedHasMegaSite = false;
                _cachedMegaPos = Vector3.zero;
                pos = Vector3.zero;
                return false;
            }

            if (!ReferenceEquals(blds, _cachedBuildingRecordsRef) || blds.Length != _cachedBuildingRecordsLen)
            {
                _cachedBuildingRecordsRef = blds;
                _cachedBuildingRecordsLen = blds.Length;
                _cachedHasMegaSite = false;
                _cachedMegaPos = Vector3.zero;
                for (int i = 0; i < blds.Length; i++)
                {
                    BuildingRecord b = blds[i];
                    if (b != null && !string.IsNullOrEmpty(b.BuildingTypeId)
                        && b.BuildingTypeId.IndexOf("megastructure", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _cachedHasMegaSite = true;
                        _cachedMegaPos = new Vector3(b.Position.x, 0f, b.Position.y);
                        break;
                    }
                }
            }

            pos = _cachedMegaPos;
            return _cachedHasMegaSite;
        }
    }
}
