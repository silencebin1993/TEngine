#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Collections.Generic;
using System.Linq;
using GameConfig.fg;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Endgame;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Narrative;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using TEngine;
using UnityEngine;

namespace GameLogic.GM
{
    /// <summary>
    /// GM 指令集 — 流程、幕数、阶段、任务、地点切换、室内副本、返航巨构、终局全链路与剧情演出。
    /// </summary>
    public static partial class GmCommands
    {
        public static bool SetAct(int act)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int clamped = Mathf.Clamp(act, 1, 3);
            s.Progress.Act = clamped;
            if (clamped >= 2)
            {
                foreach (ActPacing row in Act1PacingService.AllRows())
                {
                    if (row != null && !string.IsNullOrEmpty(row.Id))
                    {
                        Act1PacingService.MarkReachedForTests(s, row.Id);
                    }
                }
            }
            CampaignObjectiveTracker.Recompute(s);
            GmSessionService.MarkDone($"已切换当前战役到第 {clamped} 幕（已同步第一幕节奏门禁与目标追踪）。");
            return true;
        }

        public static bool SetCampaignPhase(CampaignPhase phase)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            s.CampaignPhase = phase;
            CampaignObjectiveTracker.Recompute(s);
            GmSessionService.MarkDone($"已将宏观战役阶段设为：{DescribeCampaignPhase(phase)}。");
            return true;
        }

        public static string DescribeCampaignPhase(CampaignPhase phase)
        {
            switch (phase)
            {
                case CampaignPhase.Landing: return "着陆起步";
                case CampaignPhase.Rooted: return "站稳脚跟";
                case CampaignPhase.FirstExpedition: return "首次远征";
                case CampaignPhase.CrossCompiled: return "首次跨阵营编译";
                case CampaignPhase.FoundryScouting: return "铸造外围侦察";
                case CampaignPhase.SecondCrossCompiled: return "二次编译就绪";
                case CampaignPhase.CoreAssault: return "主核心进攻";
                case CampaignPhase.BeaconReady: return "信标就绪";
                case CampaignPhase.Completed: return "战役通关";
                case CampaignPhase.Failed: return "战役失败";
                default: return phase.ToString();
            }
        }

        public static bool UnlockAllRegionsAndTerritories()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            FracturedCityRegion.EnsureRegionRecordSeeded(s);
            FoundryOutpostRegion.EnsureRegionRecordSeeded(s);
            if (s.RegionRecords != null)
            {
                for (int i = 0; i < s.RegionRecords.Length; i++)
                {
                    RegionRecord r = s.RegionRecords[i];
                    if (r != null && r.State == RegionState.Locked)
                    {
                        r.State = RegionState.Available;
                    }
                }
            }
            if (s.Progress.Act < 3)
            {
                s.Progress.Act = 3;
            }
            foreach (ActPacing row in Act1PacingService.AllRows())
            {
                if (row != null && !string.IsNullOrEmpty(row.Id))
                {
                    Act1PacingService.MarkReachedForTests(s, row.Id);
                }
            }
            GmSessionService.MarkDone("已开放全部远征地点、五大阵营领地与室内入口权限。");
            return true;
        }

        /// <summary>无视前置条件一键进入指定地点（家园 / 破碎都市 / 铸造前哨 / 地下中继大厅 / 数据中心）。</summary>
        public static bool EnterSite(string siteId)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(siteId))
            {
                return false;
            }
            if (Application.isPlaying && !WorldLoadingPipeline.IsLoading)
            {
                Cysharp.Threading.Tasks.UniTaskExtensions.Forget(
                    GameRoot.TransitionToSiteAsync(siteId, () => EnterSiteCore(s, siteId)));
                return true;
            }
            return EnterSiteCore(s, siteId);
        }

        private static bool EnterSiteCore(CampaignState s, string siteId)
        {
            GmSessionService.BeginMutation();

            if (siteId == HomeValleyLayout.RegionId)
            {
                if (WorldSimulation.Home == null || !WorldSimulation.Home.IsLoaded)
                {
                    GameRoot.StartHomeValley();
                }
                else
                {
                    WorldView.Observe(HomeValleyLayout.RegionId);
                }
                GmSessionService.MarkDone("已切换至【归还谷地（家园）】。");
                return true;
            }

            UnlockAllRegionsAndTerritories();

            // 找出现有存活机体带进目标地点；如果没有存活机则自动先刷 1 台轮式机
            List<int> squad = CollectAliveMachineIds(s, 3);
            if (squad.Count == 0)
            {
                SpawnPlayerMachine("chassis_wheel", null, null);
                squad = CollectAliveMachineIds(s, 1);
            }

            if (siteId == FracturedCityLayout.RegionId)
            {
                if (WorldSimulation.FracturedCity != null && WorldSimulation.FracturedCity.IsLoaded)
                {
                    WorldView.Observe(FracturedCityLayout.RegionId);
                }
                else
                {
                    GameRoot.StartFracturedCity(squad);
                }
                GmSessionService.MarkDone($"已进入远征地点【破碎都市】（随行机体 {squad.Count} 台）。");
                return true;
            }

            if (siteId == FoundryOutpostLayout.RegionId)
            {
                if (WorldSimulation.FoundryOutpost != null && WorldSimulation.FoundryOutpost.IsLoaded)
                {
                    WorldView.Observe(FoundryOutpostLayout.RegionId);
                }
                else
                {
                    GameRoot.StartFoundryOutpost(squad);
                }
                GmSessionService.MarkDone($"已进入远征地点【铸造前哨外围】（随行机体 {squad.Count} 台）。");
                return true;
            }

            if (InteriorSiteService.IsInteriorSurface(siteId))
            {
                InteriorSiteController existing = WorldSimulation.Interior(siteId);
                if (existing != null && existing.IsLoaded)
                {
                    WorldView.Observe(siteId);
                }
                else
                {
                    InteriorSiteController loaded = WorldSimulation.LoadInterior(siteId, squad, resume: false);
                    if (loaded != null && loaded.IsLoaded)
                    {
                        WorldView.Observe(siteId);
                    }
                    else
                    {
                        GmSessionService.SetFeedback($"载入室内副本【{InteriorSiteService.SurfaceName(siteId)}】失败。");
                        return false;
                    }
                }
                GmSessionService.MarkDone($"已进入室内副本【{InteriorSiteService.SurfaceName(siteId)}】（随行机体 {squad.Count} 台）。");
                return true;
            }

            GmSessionService.SetFeedback($"未知地点标识：{siteId}");
            return false;
        }

        private static List<int> CollectAliveMachineIds(CampaignState s, int maxCount)
        {
            var ids = new List<int>(maxCount);
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m != null && m.IsAlive && !DropPodService.IsInPod(s, m.LogicId))
                {
                    ids.Add(m.LogicId);
                    if (ids.Count >= maxCount)
                    {
                        break;
                    }
                }
            }
            return ids;
        }

        public static bool SetQuestState(string questId, ObjectiveState targetState)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(questId))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            Quest q = QuestCatalog.Get(questId);
            s.ObjectiveRecords ??= Array.Empty<ObjectiveRecord>();
            ObjectiveRecord rec = s.ObjectiveRecords.FirstOrDefault(r =>
                r != null && (string.Equals(r.ObjectiveId, questId, StringComparison.Ordinal) || string.Equals(r.DefId, questId, StringComparison.Ordinal)));
            if (rec == null)
            {
                rec = new ObjectiveRecord
                {
                    ObjectiveId = questId,
                    DefId = q != null ? q.Id : string.Empty,
                    State = targetState,
                    StartedAtPlaySeconds = s.PlaySeconds,
                };
                s.ObjectiveRecords = s.ObjectiveRecords.Append(rec).ToArray();
            }
            else
            {
                rec.State = targetState;
            }
            if (targetState == ObjectiveState.Completed)
            {
                rec.CompletedAtPlaySeconds = s.PlaySeconds;
                if (q != null && !string.IsNullOrEmpty(q.Param) && string.Equals(q.Kind, "event", StringComparison.Ordinal))
                {
                    CampaignEventLedger.TryGrant(s, q.Param, "GmQuest", s.PlaySeconds, questId);
                }
            }
            CampaignObjectiveTracker.Recompute(s);
            string title = q != null ? QuestCatalog.Title(q) : questId;
            string verb = targetState == ObjectiveState.Completed ? "已完成" : targetState == ObjectiveState.Active ? "已激活" : "已重置";
            GmSessionService.MarkDone($"任务【{title}】{verb}。");
            return true;
        }

        public static bool CompleteAllActiveQuests()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int count = 0;
            if (s.ObjectiveRecords != null)
            {
                for (int i = 0; i < s.ObjectiveRecords.Length; i++)
                {
                    ObjectiveRecord r = s.ObjectiveRecords[i];
                    if (r != null && (r.State == ObjectiveState.Active || r.State == ObjectiveState.Available))
                    {
                        r.State = ObjectiveState.Completed;
                        r.CompletedAtPlaySeconds = s.PlaySeconds;
                        count++;
                    }
                }
            }
            CampaignObjectiveTracker.Recompute(s);
            GmSessionService.MarkDone($"已将当前全部进行中任务标记为完成（共 {count} 条）。");
            return true;
        }

        // ── 返航巨构 & 终局全流程 ────────────────────────────────────────────────

        public static bool EnsureMegastructureSiteBuilt(out BuildingRecord site)
        {
            site = null;
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            CampaignEventLedger.TryGrant(s, CampaignObjectiveTracker.BlueprintEventId(MegastructureService.BlueprintId), "GmMega", s.PlaySeconds, MegastructureService.BlueprintId);
            site = RevealService.Site(s);
            if (site != null)
            {
                if (site.ConstructionState != BuildingConstructionState.Operational)
                {
                    bool prev = GmSessionService.FreeCreativeOverride;
                    GmSessionService.SetFreeCreative(true);
                    CreativeModeService.CompleteBuildingInstantly(s, site.BuildingId);
                    GmSessionService.SetFreeCreative(prev);
                }
                return true;
            }
            if (!QuickPlaceBuildingNearCore(MegastructureService.TypeId, out string buildingId))
            {
                GmSessionService.SetFeedback("未能为返航工地找到足够空地，请把镜头移到开阔平地后再试。");
                return false;
            }
            site = RevealService.Site(s);
            return site != null;
        }

        public static bool AdvanceMegastructureStage(bool allStages)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            if (!EnsureMegastructureSiteBuilt(out BuildingRecord site))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int finished = 0;
            int guard = allStages ? 10 : 1;
            while (guard-- > 0 && !MegastructureService.AllDone(s))
            {
                MegaStageDef cur = MegastructureService.Current(s);
                if (cur == null)
                {
                    break;
                }
                long powerTicks = MegastructureService.PowerTicksFor(cur) + 10;
                if (MegastructureService.Accrue(s, site, cur.SolidAmount, cur.FluidMl, powerTicks, 1))
                {
                    finished++;
                }
                else
                {
                    break;
                }
            }
            CampaignObjectiveTracker.Recompute(s);
            string msg = MegastructureService.AllDone(s)
                ? $"返航巨构全部 5 个阶段已竣工（本次推进 {finished} 阶段），现在可以点亮信标触发揭示！"
                : $"已推进返航巨构 {finished} 个阶段，当前阶段：【{MegastructureService.Current(s)?.Name ?? "全部完成"}】。";
            GmSessionService.MarkDone(msg);
            return finished > 0 || MegastructureService.AllDone(s);
        }

        public static bool TriggerRevealEndgame()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            if (SandboxService.StoryOff(s))
            {
                s.Progress.IsSandbox = false;
            }
            AdvanceMegastructureStage(allStages: true);
            RevealService.EnsureListening();
            if (RevealService.Confirm(s, out string reason))
            {
                GmSessionService.MarkDone("已确认点亮信标：即将播放揭示演出并激活轨道威胁！");
                return true;
            }
            // 若演出已看过或被拦，直接落定揭示状态并触发清洗波次监听
            CampaignEventLedger.TryGrant(s, RevealService.RevealedEventId, "GmEndgame", s.PlaySeconds, "reveal");
            GameEvent.Send(RevealService.RevealedEvent);
            CampaignObjectiveTracker.Recompute(s);
            GmSessionService.MarkDone($"已强制进入【揭示与轨道威胁】阶段（原拦截原因：{RevealService.DenyText(reason)}）。");
            return true;
        }

        public static bool TriggerPurgeWaves(bool completeAll)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            if (!RevealService.Revealed(s))
            {
                CampaignEventLedger.TryGrant(s, RevealService.RevealedEventId, "GmEndgame", s.PlaySeconds, "reveal");
            }
            if (completeAll)
            {
                PurgeWaveState st = PurgeWaveService.StateOf(s);
                if (st != null)
                {
                    if (st.StartTick < 0)
                    {
                        st.StartTick = GameClock.Ticks;
                    }
                    st.Launched = PurgeWaveService.WaveCount;
                    st.Cleared = PurgeWaveService.WaveCount;
                }
                CampaignEventLedger.TryGrant(s, PurgeWaveService.ClearedEventId, "GmEndgame", s.PlaySeconds, "purge_cleared");
                GameEvent.Send(PurgeWaveService.ClearedEvent);
                CampaignObjectiveTracker.Recompute(s);
                GmSessionService.MarkDone("已结算全部 3 波轨道清洗，白潮滩头即将着陆！");
                return true;
            }

            PurgeWaveService.WorldStep(s, GameClock.Ticks);
            if (!PurgeWaveService.Active(s))
            {
                PurgeWaveState st = PurgeWaveService.StateOf(s);
                if (st != null)
                {
                    st.StartTick = GameClock.Ticks;
                }
            }
            RaidDirectorService.RequestPurgeWave(s, "fleet", 2, PurgeWaveService.WaveId(1));
            FastForwardPendingRaids(s);
            GmSessionService.MarkDone("已立即发动轨道清洗波次（白潮登陆舱正在逼近家园）！");
            return true;
        }

        public static bool TriggerBeachhead(bool completeAll)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            if (!PurgeWaveService.Done(s))
            {
                CampaignEventLedger.TryGrant(s, RevealService.RevealedEventId, "GmEndgame", s.PlaySeconds, "reveal");
                CampaignEventLedger.TryGrant(s, PurgeWaveService.ClearedEventId, "GmEndgame", s.PlaySeconds, "purge_cleared");
            }
            // 激活地球 GenV6 白潮滩头地貌
            var ctx = Terrain.TerrainV6CampaignBridge.GetOrCreateCampaignContext(s);
            ctx?.ActivateWhiteTideBeachhead();

            if (!BeachheadService.Landed(s))
            {
                BeachheadService.WorldStep(s, GameClock.Ticks);
            }
            if (completeAll)
            {
                BeachheadState st = BeachheadService.StateOf(s);
                if (st != null)
                {
                    if (st.LandedTick < 0)
                    {
                        st.LandedTick = GameClock.Ticks;
                    }
                    st.DoneTick = GameClock.Ticks;
                }
                CampaignEventLedger.TryGrant(s, BeachheadService.ClearedEventId, "GmEndgame", s.PlaySeconds, "beachhead_cleared");
                GameEvent.Send(BeachheadService.ClearedEvent);
                CampaignObjectiveTracker.Recompute(s);
                GmSessionService.MarkDone("已切断白潮滩头全部轨道锚点与登陆信标，先遣旗舰即将降临！");
                return true;
            }

            if (BeachheadService.TryPoint(s, BeachheadService.BeaconPoint, out Vector2 spot))
            {
                HomeGridService.RevealArea(s, spot, 100f);
                WorldView.FlyTo(HomeValleyLayout.RegionId, spot);
            }
            GmSessionService.MarkDone("已触发【白潮滩头着陆】并将镜头飞往滩头区域！");
            return true;
        }

        public static bool TriggerFlagship(int targetPhase, bool defeatNow)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            if (!BeachheadService.Done(s))
            {
                TriggerBeachhead(completeAll: true);
            }
            FlagshipService.WorldStep(s, GameClock.Ticks);
            FlagshipState st = FlagshipService.StateOf(s);
            if (st != null && targetPhase >= FlagshipService.PhaseOrbital && targetPhase <= FlagshipService.PhaseBurst)
            {
                st.Phase = targetPhase;
                st.PhaseTick = GameClock.Ticks;
                GameEvent.Send(FlagshipService.PhaseEvent);
            }
            if (defeatNow)
            {
                if (st != null)
                {
                    st.Phase = FlagshipService.PhaseDone;
                    st.DoneTick = GameClock.Ticks;
                }
                CampaignEventLedger.TryGrant(s, FlagshipService.DefeatedEventId, "GmEndgame", s.PlaySeconds, "flagship_defeated");
                GameEvent.Send(FlagshipService.DefeatedEvent);
                CampaignObjectiveTracker.Recompute(s);
                GmSessionService.MarkDone("已击退先遣旗舰【归乡号】，即将触发结局演出与结算！");
                return true;
            }
            if (FlagshipService.TryZone(s, out Vector2 zone))
            {
                HomeGridService.RevealArea(s, zone, 120f);
                WorldView.FlyTo(HomeValleyLayout.RegionId, zone);
            }
            GmSessionService.MarkDone($"已激活先遣旗舰【归乡号】战斗（当前阶段：{FlagshipService.PhaseName(FlagshipService.PhaseOf(s))}）并定位至战区。");
            return true;
        }

        public static bool TriggerEndingSettlement()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            EndingService.EnsureListening();
            CampaignEventLedger.TryGrant(s, EndingService.EndingEventId, "GmEndgame", s.PlaySeconds, "ending");
            if (s.Progress != null)
            {
                s.Progress.IsPostgame = false;
            }
            bool opened = EndingService.OpenSettlement(s);
            GmSessionService.MarkDone(opened
                ? "已打开【结局结算与纪念】画面。"
                : "结局标记已写入，可直接从主界面/演出结束后进入结算。");
            return true;
        }

        public static bool EnterPostgameMode()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            CampaignEventLedger.TryGrant(s, EndingService.EndingEventId, "GmEndgame", s.PlaySeconds, "ending");
            if (s.Progress != null)
            {
                s.Progress.IsPostgame = true;
            }
            PostgameService.OnStarted(s);
            PostgamePanelUIToolkit.OpenIntro();
            GmSessionService.MarkDone("已直接进入【后日谈无尽坚守】模式并打开说明页。");
            return true;
        }

        public static bool TriggerDemoBeaconVictory()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            SetQuestState(CampaignObjectiveTracker.Obj09, ObjectiveState.Completed);
            if (!HomeValleyBeacon.Exists(s))
            {
                QuickPlaceBuildingNearCore(HomeValleyLayout.BuildingTypeBeacon, out _);
            }
            BuildingRecord beacon = HomeValleyBeacon.FindBuilding(s);
            if (beacon != null)
            {
                beacon.ConstructionState = BuildingConstructionState.Operational;
                beacon.PowerState = BuildingPowerState.Powered;
            }
            var res = HomeValleyBeacon.TryStartLaunch(s);
            GmSessionService.MarkDone(res.Success
                ? "已启动经典导航信标发射（10 秒后自动进入胜利页）！"
                : $"启动信标未成功：{res.FailureReason}");
            return res.Success;
        }

        public static bool TriggerCoreDestroyedFailure()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            HomeValleySoftlockGuard.DebugDestroyCore(s);
            GmSessionService.MarkDone("已触发【归还核心被摧毁】失败流程（可体验失败结算与读档重试）。");
            return true;
        }

        // ── 叙事资料库与演出重播 ──────────────────────────────────────────────────

        public static bool UnlockAllNarrativeEntries()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int added = 0;
            foreach (NarrativeEntryDef def in NarrativeCatalog.All)
            {
                if (def != null && !NarrativeService.Has(s, def.Id))
                {
                    if (NarrativeService.Deliver(s, def))
                    {
                        added++;
                    }
                }
            }
            if (s.Progress != null)
            {
                s.Progress.PendingCutscene = string.Empty;
            }
            GmSessionService.MarkDone($"已解锁全部剧情资料库与过场条目（本次新增 {added} 条，总计 {NarrativeCatalog.All.Count} 条）。");
            return true;
        }

        public static bool PlayNarrativeCutscene(string entryId)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(entryId))
            {
                return false;
            }
            NarrativeEntryDef def = NarrativeCatalog.Find(entryId);
            if (def == null)
            {
                GmSessionService.SetFeedback($"未找到剧情条目：{entryId}");
                return false;
            }
            GmSessionService.BeginMutation();
            if (!NarrativeService.Has(s, entryId))
            {
                NarrativeService.Deliver(s, def);
                if (s.Progress != null && s.Progress.PendingCutscene == entryId)
                {
                    s.Progress.PendingCutscene = string.Empty;
                }
            }
            if (def.IsCutscene)
            {
                NarrativeCutscene cutscene = NarrativeService.BeginReplay(s, entryId);
                if (cutscene != null && NarrativeCutscenePlayerUIToolkit.Instance != null)
                {
                    NarrativeCutscenePlayerUIToolkit.Instance.Show(cutscene);
                    GmSessionService.MarkDone($"正在播放过场演出：【{NarrativeService.TitleOf(def)}】。");
                    return true;
                }
            }
            NarrativeService.Open(entryId);
            GmSessionService.MarkDone($"已打开资料条目：【{NarrativeService.TitleOf(def)}】。");
            return true;
        }
    }
}
#endif
