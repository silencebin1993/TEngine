using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GameLogic.Campaign;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Primitive;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Notifications;
using GameLogic.Settings;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// FG-GAP-272（FG10 FGR-EVT-060 阵营交战 / FGR-EVT-070 遗迹苏醒）、FG-GAP-247（流浪商队地图标记与死键收口）与
    /// DEBT-FG0UX01-12（远征类 / 合成失败通知定位补全）的独立自动验收。
    /// D1 数据表与钩子；E1 阵营交战旁观捡便宜；E2 阵营交战玩家介入；R1 遗迹苏醒供电增益与退场；
    /// M1 商队战略地图 / 小地图标记与 Prepare 失败带原因；N1 远征与合成失败通知定位；S1 存读档恢复。
    /// </summary>
    public static class FgWorldEventsAndMapSelfCheck
    {
        private const string SettingsPrefsKey = "BinGames.GameSettings.v1";
        private static StringBuilder _report;
        private static int _fail;
        private static int _pass;
        private static string _dir;

        [MenuItem("QA/自检/FG 世界事件与地图导航")]
        public static void RunFromMenu()
        {
            var report = new StringBuilder();
            int fail = Run(report);
            report.AppendLine(fail == 0 ? "全部通过" : $"失败 {fail} 项");
            Debug.Log(report.ToString());
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(fail == 0 ? 0 : 1);
            }
        }

        public static int Run(StringBuilder report)
        {
            _report = report;
            _fail = 0;
            _pass = 0;
            Line("\n[世界事件与地图导航] 阵营交战、遗迹苏醒、流浪商队地图标记与 Prepare 原因、远征/合成失败通知定位、存读档（FG-GAP-272 / FG-GAP-247 / DEBT-FG0UX01-12）");
            if (Application.isPlaying)
            {
                Line("  - Play 模式下跳过（会改写存档目录与世界）");
                return 0;
            }
            GameLanguage originalLanguage = GameSettings.Language;
            CampaignState originalSession = CampaignSession.Current;
            int originalSlot = CampaignSession.ActiveSlotIndex;
            string savedPrefs = PlayerPrefs.GetString(SettingsPrefsKey, null);
            bool hadPrefs = PlayerPrefs.HasKey(SettingsPrefsKey);
            Func<bool> originalAutoPause = NotificationCenter.AutoPauseHandler;
            NotificationCenter.LocateDelegate originalLocate = NotificationCenter.LocateHandler;
            Func<string> originalRegionProvider = NotificationCenter.RegionProvider;
            _dir = Path.Combine(Path.GetTempPath(), "bingames-fgeventsmap-selfcheck-" + Guid.NewGuid().ToString("N"));
            try
            {
                ConfigSystem.Instance.Load();
                GameText.Reload();
                GridContent.Reload();
                WorldGenContent.Reload();
                FgContentTables.Reload();
                ItemCatalog.Reload();
                ProducerCatalog.Reload();
                ResearchCatalog.Reload();
                GameClock.ReloadTuning();
                CaravanService.Reload();
                HeritageService.Reload();
                NotificationCatalog.Reload();
                PlayerPrefs.DeleteKey(SettingsPrefsKey);
                GameSettings.Load();
                GameSettings.SetLanguage(GameLanguage.ZhCn);
                CampaignSaveService.SaveDirectoryOverrideForTests = _dir;
                Directory.CreateDirectory(_dir);
                NotificationCenter.AutoPauseHandler = () => false;
                GameRoot.BindWorldProviders();

                Step(CheckData);
                Step(CheckFactionClashScavenge);
                Step(CheckFactionClashIntervene);
                Step(CheckRelicAwakenLifecycle);
                Step(CheckCaravanMapAndBlockReason);
                Step(CheckNotificationLocations);
                Step(CheckSaveLoad);

                Line($"  小计：{_pass} 通过，{_fail} 失败");
            }
            catch (Exception e)
            {
                Fail("未捕获异常：" + e);
            }
            finally
            {
                FactionClashService.ResetSessionState();
                RelicAwakenService.ResetSessionState();
                CaravanService.ResetSessionState();
                WorldSimulation.UnloadAll();
                EventDirectorService.ResetForTests();
                WorldMapFilters.ResetAll();
                NotificationCenter.LocateHandler = originalLocate;
                NotificationCenter.RegionProvider = originalRegionProvider;
                NotificationCenter.AutoPauseHandler = originalAutoPause;
                NotificationCenter.ResetForTests();
                GameClock.ResetSession();
                StrategyClock.Reset();
                HomeValleyPowerGrid.ResetForTests();
                HomeGridService.Invalidate();
                BinGames.Sim.WorldGen.WorldGenKernel.ReleaseAll();
                CampaignSaveService.SaveDirectoryOverrideForTests = null;
                if (originalSession != null)
                {
                    CampaignSession.Set(originalSlot, originalSession);
                }
                else
                {
                    CampaignSession.Clear();
                }
                if (hadPrefs)
                {
                    PlayerPrefs.SetString(SettingsPrefsKey, savedPrefs);
                }
                else
                {
                    PlayerPrefs.DeleteKey(SettingsPrefsKey);
                }
                GameSettings.Load();
                GameSettings.SetLanguage(originalLanguage);
                TryDelete(_dir);
            }
            return _fail;
        }

        // ── 辅助 ────────────────────────────────────────────────────────────────

        private static long Sec(double s) => GameClock.TicksFor(s);
        private static void StepSec(double s) => WorldSimulation.StepMany((int)Sec(s));

        private static CampaignState NewWorld(int seed, int act = 2)
        {
            WorldSimulation.UnloadAll();
            EventDirectorService.ResetForTests();
            FactionClashService.ResetSessionState();
            RelicAwakenService.ResetSessionState();
            CaravanService.ResetSessionState();
            NotificationCenter.ResetForTests();
            WorldMapFilters.ResetAll();
            GameClock.ResetSession();
            StrategyClock.Reset();
            HomeValleyPowerGrid.ResetForTests();
            CampaignState s = FgProductionSelfCheck.NewWorld(seed, observe: false, scrap: 500);
            s.Progress.Act = act;
            s.Progress.Pacing = (s.Progress.Pacing ?? Array.Empty<ActPaceRecord>())
                .Concat(new[] { new ActPaceRecord { Id = CaravanService.Act1EndPace, Tick = GameClock.Ticks } }).ToArray();
            EventDirectorService.Install();
            EventDirectorService.Register(new FactionClashService.Handler());
            EventDirectorService.Register(new RelicAwakenService.Handler());
            EventDirectorService.Register(new CaravanService.Handler());
            return s;
        }

        private static WorldMapModel CollectMap(CampaignState s, Vector2 center, double halfWidth, float canvas = 400f)
        {
            var view = new WorldMapView { CenterX = center.x, CenterY = center.y, HalfWidth = halfWidth, CanvasWidth = canvas, CanvasHeight = canvas };
            var model = new WorldMapModel();
            model.Collect(s, view, 64);
            return model;
        }

        private static EventDirectorInstanceRecord ActiveEvent(CampaignState s, string eventId) =>
            EventDirectorService.Active(s).FirstOrDefault(r => r != null && r.EventId == eventId);

        private static int PacketCount(CampaignState s) =>
            LootPickService.StateOf(s)?.Packets?.Length ?? 0;

        private static bool HasPacketFromFaction(CampaignState s, string faction) =>
            LootPickService.StateOf(s)?.Packets?.Any(p => p != null && p.Source == LootPickService.SourceEvent && p.Faction == faction) ?? false;

        // ── D1 数据表与登记 ─────────────────────────────────────────────────────

        private static void CheckData()
        {
            EventDirectorService.ResetForTests();
            EventDirectorService.ReloadDefs();
            EventDirectorDef clash = EventDirectorService.Def(FactionClashService.EventId);
            EventDirectorDef relic = EventDirectorService.Def(RelicAwakenService.EventId);
            bool clashRow = clash != null && !clash.Id.StartsWith("evt", StringComparison.Ordinal) && !clash.Major && clash.DurationSeconds >= 60;
            bool relicRow = relic != null && !relic.Id.StartsWith("evt", StringComparison.Ordinal) && !relic.Threat && !relic.Major
                            && Math.Abs(relic.DurationSeconds - GameClock.DaySeconds) < 1e-3;
            bool hooks = GuidanceHooks.Known.Contains("event_director.first.faction_clash")
                         && GuidanceHooks.Known.Contains("event_director.first.relic_awaken");
            string rootSrc = File.ReadAllText("Assets/GameScripts/HotFix/GameLogic/Stage/GameRoot.cs");
            bool registered = rootSrc.Contains("FactionClashService.Handler()") && rootSrc.Contains("RelicAwakenService.Handler()");
            bool texts = GameText.Has("event_director.name.faction_clash") && GameText.Has("event_director.name.relic_awaken")
                         && GameText.Has("ui.map.caravan") && GameText.Has(CaravanService.BlockPlace);
            Expect(clashRow && relicRow && hooks && registered && texts,
                $"D1 数据与登记：fg.TbWorldEvent 含 faction_clash（{clashRow}）与 relic_awaken（{relicRow}，时长 = 1 游戏日）、首次钩子（{hooks}）、GameRoot 登记（{registered}）、核心文本键齐（{texts}）");
        }

        // ── E1 阵营交战：旁观捡便宜 ─────────────────────────────────────────────

        private static void CheckFactionClashScavenge()
        {
            CampaignState s = NewWorld(9101, act: 2);
            FactionClashService.TuningOverrideForTests = k => k == "event.faction_clash.skirmish_interval" ? 4f : (float?)null;
            int packets0 = PacketCount(s);
            bool req = EventDirectorService.Request(s, FactionClashService.EventId);
            StepSec(1); // Request 已将 NextCheckTick 设到当前步，1 秒内事件已激活且尚未互耗完毕
            EventDirectorInstanceRecord inst = ActiveEvent(s, FactionClashService.EventId);
            FactionClashRecord clash = inst != null ? FactionClashService.Find(s, inst.Serial) : null;
            CombatSite site = WorldSimulation.Home?.Combat;
            int spawnedA = clash != null && site != null ? site.CountSiegeGroup(clash.KeyA) : 0;
            int spawnedB = clash != null && site != null ? site.CountSiegeGroup(clash.KeyB) : 0;
            bool mapMarked = false;
            if (clash != null)
            {
                WorldMapModel m = CollectMap(s, new Vector2(clash.X, clash.Y), 80);
                mapMarked = m.Items.Any(i => i.Kind == WorldMapItemKind.FactionClash && i.Id == "clash:" + clash.Serial)
                            && m.Circles.Any(c => c.ClashZone && Math.Abs(c.X - clash.X) < 1e-2);
            }
            string fa = clash?.FactionA ?? string.Empty;
            string fb = clash?.FactionB ?? string.Empty;
            // 旁观等待两方互耗自然分出胜负
            for (int i = 0; i < 40 && ActiveEvent(s, FactionClashService.EventId) != null; i++)
            {
                StepSec(2);
            }
            bool ended = ActiveEvent(s, FactionClashService.EventId) == null && FactionClashService.Active(s).Count == 0;
            int packetsAfter = PacketCount(s);
            bool twoFactions = packetsAfter >= packets0 + 2 && HasPacketFromFaction(s, fa) && HasPacketFromFaction(s, fb);
            bool cleaned = clash != null && site != null && site.CountSiegeGroup(clash.KeyA) == 0 && site.CountSiegeGroup(clash.KeyB) == 0;
            FactionClashService.TuningOverrideForTests = null;
            Expect(req && clash != null && spawnedA > 0 && spawnedB > 0 && mapMarked && ended && twoFactions && cleaned,
                $"E1 FGR-EVT-060 阵营交战（旁观捡便宜）：双阵营实体入内核（{spawnedA} vs {spawnedB}）、地图战区标记（{mapMarked}）、互耗自然收尾（{ended}）、发放两阵营三选一（{packetsAfter - packets0} 个，{twoFactions}）、残余清理（{cleaned}）");
        }

        // ── E2 阵营交战：玩家介入击杀 ───────────────────────────────────────────

        private static void CheckFactionClashIntervene()
        {
            CampaignState s = NewWorld(9102, act: 2);
            FactionClashService.TuningOverrideForTests = k => k == "event.faction_clash.skirmish_interval" ? 60f : (float?)null;
            int tech0 = s.TechData;
            int packets0 = PacketCount(s);
            EventDirectorService.Request(s, FactionClashService.EventId);
            StepSec(12);
            EventDirectorInstanceRecord inst = ActiveEvent(s, FactionClashService.EventId);
            FactionClashRecord clash = inst != null ? FactionClashService.Find(s, inst.Serial) : null;
            string fa = clash?.FactionA ?? string.Empty;
            string fb = clash?.FactionB ?? string.Empty;
            int aliveA = clash?.AliveA ?? 0;
            // 模拟玩家击杀阵营 A 全部交战单位
            for (int i = 0; i < aliveA && clash != null; i++)
            {
                FactionClashService.OnGroupLoss(s, clash.KeyA, killerUnitId: 999);
            }
            bool ended = ActiveEvent(s, FactionClashService.EventId) == null;
            bool intervened = clash != null && clash.PlayerIntervened && clash.PlayerKillsA == aliveA;
            bool bonusTech = s.TechData > tech0;
            bool twoPackets = PacketCount(s) >= packets0 + 2 && HasPacketFromFaction(s, fa) && HasPacketFromFaction(s, fb);
            FactionClashService.TuningOverrideForTests = null;
            Expect(clash != null && aliveA > 0 && ended && intervened && bonusTech && twoPackets,
                $"E2 FGR-EVT-060 阵营交战（玩家介入）：玩家击杀 {aliveA} 台提前收尾（{ended}）、记录介入（{intervened}）、发放双阵营三选一（{twoPackets}）+ 额外技术数据（+{s.TechData - tech0}）");
        }

        // ── R1 遗迹苏醒：供电判定、研究速度 +50%、技术数据产出、1 日退场 ───────

        private static void CheckRelicAwakenLifecycle()
        {
            CampaignState s = NewWorld(9103, act: 1);
            // 建造 1 座仿真实验室用于实测 LabEfficiency 增益
            var lab = new BuildingRecord
            {
                BuildingId = "sc_lab_1",
                BuildingTypeId = ResearchService.TypeId,
                RegionId = HomeValleyLayout.RegionId,
                ConstructionState = BuildingConstructionState.Operational,
                PowerState = BuildingPowerState.Powered,
            };
            double baseEff = ResearchService.LabEfficiency(s, lab);

            RelicAwakenService.TuningOverrideForTests = k => k == "event.relic_awaken.pulse_seconds" ? 10f : (float?)null;
            bool poweredFlag = false;
            RelicAwakenService.PowerOverrideForTests = (_, _) => poweredFlag;

            bool req = EventDirectorService.Request(s, RelicAwakenService.EventId);
            StepSec(12);
            EventDirectorInstanceRecord inst = ActiveEvent(s, RelicAwakenService.EventId);
            RelicAwakenRecord rec = inst != null ? RelicAwakenService.Find(s, inst.Serial) : null;
            bool unpoweredOk = rec != null && !rec.Powered && Math.Abs(RelicAwakenService.ResearchSpeedBonus(s)) < 1e-6;
            WorldMapModel mapOff = rec != null ? CollectMap(s, new Vector2(rec.X, rec.Y), 60) : null;
            bool mapOffOk = mapOff != null && mapOff.Items.Any(i => i.Kind == WorldMapItemKind.RelicAwakened && i.Id == "relic-awaken:" + rec.Serial)
                            && mapOff.Circles.Any(c => c.RelicAwaken && !c.Connected);

            // 接通供电：验证研究速度 +50% 与技术数据周期产出
            int techBefore = s.TechData;
            poweredFlag = true;
            StepSec(25);
            double boostedEff = ResearchService.LabEfficiency(s, lab);
            bool poweredOk = rec != null && rec.Powered && rec.EverPowered
                             && Math.Abs(RelicAwakenService.ResearchSpeedBonus(s) - 0.5) < 1e-6
                             && Math.Abs(boostedEff - (baseEff + 0.5)) < 1e-3;
            bool techYielded = rec != null && rec.TechAwarded > 0 && s.TechData >= techBefore + rec.TechAwarded;
            WorldMapModel mapOn = rec != null ? CollectMap(s, new Vector2(rec.X, rec.Y), 60) : null;
            bool mapOnOk = mapOn != null && mapOn.Circles.Any(c => c.RelicAwaken && c.Connected);

            // 推进完 1 个游戏日，验证安全退场与增益归零
            StepSec(GameClock.DaySeconds);
            bool ended = ActiveEvent(s, RelicAwakenService.EventId) == null && RelicAwakenService.Active(s).Count == 0;
            bool buffCleared = Math.Abs(RelicAwakenService.ResearchSpeedBonus(s)) < 1e-6
                               && Math.Abs(ResearchService.LabEfficiency(s, lab) - baseEff) < 1e-6;
            EventDirectorHistoryRecord hist = EventDirectorService.History(s).LastOrDefault(h => h.EventId == RelicAwakenService.EventId);
            bool histOk = hist != null && hist.Outcome == EventDirectorService.OutcomeSuccess && hist.RewardTech > 0;

            RelicAwakenService.PowerOverrideForTests = null;
            RelicAwakenService.TuningOverrideForTests = null;
            Expect(req && unpoweredOk && mapOffOk && poweredOk && techYielded && mapOnOk && ended && buffCleared && histOk,
                $"R1 FGR-EVT-070 遗迹苏醒：未供电 0 增益且地图标待供电（{unpoweredOk}/{mapOffOk}）、供电后研究效率 {baseEff:F2}→{boostedEff:F2}（{poweredOk}）+ 产出技术数据 +{rec?.TechAwarded ?? 0}（{techYielded}）、地图亮环（{mapOnOk}）、1 日后安全退场且增益归零（{ended}/{buffCleared}/{histOk}）");
        }

        // ── M1 流浪商队地图标记与 Prepare 阻塞原因（FG-GAP-247）───────────────

        private static void CheckCaravanMapAndBlockReason()
        {
            CampaignState s = NewWorld(9104, act: 2);
            EventDirectorService.Request(s, CaravanService.EventId);
            StepSec(12);
            EventDirectorInstanceRecord caravan = CaravanService.Present(s);
            Vector2 pos = caravan != null ? CaravanService.ViewPosition(s, caravan) : Vector2.zero;

            // 战略地图大视野 + 小地图近视野均收集到 Neutral 标记
            WorldMapModel strategic = CollectMap(s, pos, 220, 600f);
            WorldMapModel minimap = CollectMap(s, pos, 45, 172f);
            bool onStrategic = caravan != null && strategic.Items.Any(i => i.Kind == WorldMapItemKind.Neutral && i.Id == "caravan:" + caravan.Serial);
            bool onMinimap = caravan != null && minimap.Items.Any(i => i.Kind == WorldMapItemKind.Neutral && i.Id == "caravan:" + caravan.Serial);

            // 关闭 Markers 筛选后隐藏，重新打开恢复
            WorldMapFilters.Set(WorldMapLayer.Markers, false);
            bool hiddenWhenFiltered = !CollectMap(s, pos, 220, 600f).Items.Any(i => i.Kind == WorldMapItemKind.Neutral);
            WorldMapFilters.Set(WorldMapLayer.Markers, true);

            // 结束商队后标记消失
            if (caravan != null)
            {
                EventDirectorService.Complete(s, caravan.Serial, EventDirectorService.OutcomeExpired);
            }
            bool goneAfterLeave = !CollectMap(s, pos, 220, 600f).Items.Any(i => i.Kind == WorldMapItemKind.Neutral);

            // 验证 Prepare 失败带回 caravan.block.place（铺满核心周边停靠环）
            CampaignState blockedWorld = NewWorld(9105, act: 2);
            Vector2 core = SignalUplinkService.CorePosition(blockedWorld);
            int maxR = Mathf.CeilToInt(CaravanService.StopMax) + 3;
            HomeGridMap gmap = HomeGridService.MapFor(blockedWorld);
            var blockers = new List<BuildingRecord>(blockedWorld.BuildingRecords ?? Array.Empty<BuildingRecord>());
            for (int x = -maxR; x <= maxR; x += 3)
            {
                for (int y = -maxR; y <= maxR; y += 3)
                {
                    float d = Mathf.Sqrt(x * x + y * y);
                    if (d >= CaravanService.StopMin - 3f && d <= CaravanService.StopMax + 3f)
                    {
                        var b = new BuildingRecord
                        {
                            BuildingId = "blk_" + x + "_" + y,
                            BuildingTypeId = HomeValleyLayout.BuildingTypeWarehouse,
                            RegionId = HomeValleyLayout.RegionId,
                            Position = new Vector2(core.x + x, core.y + y),
                            GridX = Mathf.RoundToInt(core.x) + x,
                            GridY = Mathf.RoundToInt(core.y) + y,
                            ConstructionState = BuildingConstructionState.Operational,
                        };
                        blockers.Add(b);
                    }
                }
            }
            blockedWorld.BuildingRecords = blockers.ToArray();
            HomeGridService.Invalidate();
            HomeGridService.MapFor(blockedWorld);
            var h = new CaravanService.Handler();
            var dummy = new EventDirectorInstanceRecord { Serial = 77, EventId = CaravanService.EventId };
            bool prepFailed = !h.Prepare(blockedWorld, dummy, out string blockKey) && blockKey == CaravanService.BlockPlace;
            // 也经事件导演 TryStart 验证 BlockedKey 写入排程（在下次 10 秒评估前核对本次阻塞原因）
            EventDirectorService.Request(blockedWorld, CaravanService.EventId);
            StepSec(1);
            string schedBlock = EventDirectorService.Schedule(blockedWorld, CaravanService.EventId)?.BlockedKey;
            bool directorRecorded = schedBlock == CaravanService.BlockPlace;

            Expect(onStrategic && onMinimap && hiddenWhenFiltered && goneAfterLeave && prepFailed && directorRecorded,
                $"M1 FG-GAP-247 流浪商队地图标记与死键收口：战略地图（{onStrategic}）、小地图（{onMinimap}）、筛选隐藏（{hiddenWhenFiltered}）、离开消失（{goneAfterLeave}）、Prepare 无空地返回 caravan.block.place 并写入导演排程（{prepFailed}/{directorRecorded}）");
        }

        // ── N1 远征类 / 合成失败通知定位补全（DEBT-FG0UX01-12）────────────────

        private static void CheckNotificationLocations()
        {
            CampaignState s = NewWorld(9106, act: 2);
            int locateCalls = 0;
            Vector3 lastLocated = Vector3.zero;
            NotificationCenter.RegionProvider = () => HomeValleyLayout.RegionId;
            NotificationCenter.LocateHandler = (string _, Vector3 pos, out string failKey) =>
            {
                failKey = null;
                locateCalls++;
                lastLocated = pos;
                return true;
            };

            // 1. 合成台合成失败定位（走真实 PrimitiveCraftStation 队列失败路径）
            foreach (BuildingRecord b in s.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (b != null && b.BuildingTypeId == HomeValleyLayout.BuildingTypeAssemblyStation)
                {
                    b.ConstructionState = BuildingConstructionState.Operational;
                    b.PowerState = BuildingPowerState.Powered;
                }
            }
            s.CraftQueues = new[]
            {
                new CraftQueueItemRecord
                {
                    QueueItemId = "craft_fail_1",
                    Kind = CraftQueueKind.Upgrade,
                    State = CraftQueueState.Running,
                    Duration = 1f,
                    Progress = 1f,
                    MaterialPartIds = new[] { "missing_chip_a", "missing_chip_b" },
                },
            };
            PrimitiveCraftStation.Tick(s, 0.5f);
            NotificationEntry craftNote = NotificationCenter.History.LastOrDefault(e => e.Type?.Id == "failure");
            bool craftLoc = craftNote != null && NotificationCenter.Locate(craftNote, -1, out _);

            // 2. 远征类通知（出发 / 撤离 / 全灭 / 行军到达）均携带坐标并可定位
            Vector2 focusPos = ExpeditionMarchService.FocusPosition(s, new ExpeditionMarchState { SiteId = FracturedCityLayout.RegionId });
            FeedbackCues.RaiseLocated(FeedbackCueId.ExpeditionDepart, focusPos, GameText.Format("camera.follow.group", 2));
            FeedbackCues.RaiseLocated(FeedbackCueId.Evacuate, focusPos);
            FeedbackCues.RaiseLocated(FeedbackCueId.ExpeditionWiped, focusPos, GameText.Get("exp.cue.wiped_on_march"));
            FeedbackCues.RaiseLocated(FeedbackCueId.ExpeditionMarchArrived, focusPos, GameText.Get(ExpeditionTextKeys.SiteNameKey(FracturedCityLayout.RegionId)));

            NotificationEntry departNote = NotificationCenter.History.LastOrDefault(e => e.Type?.Id == "expedition");
            NotificationEntry wipeNote = NotificationCenter.History.LastOrDefault(e => e.Type?.Id == "expedition_wiped");
            bool expLoc = departNote != null && NotificationCenter.Locate(departNote, -1, out _)
                          && wipeNote != null && NotificationCenter.Locate(wipeNote, -1, out _);

            // 静态核对：源码中已无未定位的远征出发/撤离/全灭与原始合成失败 Raise 调用
            string craftSrc = File.ReadAllText("Assets/GameScripts/HotFix/GameLogic/Campaign/Primitive/PrimitiveCraftStation.cs");
            string depSrc = File.ReadAllText("Assets/GameScripts/HotFix/GameLogic/Campaign/Regions/ExpeditionDepartureService.cs");
            string retSrc = File.ReadAllText("Assets/GameScripts/HotFix/GameLogic/Campaign/Regions/ExpeditionReturnService.cs");
            string marchSrc = File.ReadAllText("Assets/GameScripts/HotFix/GameLogic/Campaign/Regions/ExpeditionMarchService.cs");
            bool srcClean = !craftSrc.Contains("FeedbackCues.Raise(Feedback.FeedbackCueId.Failure")
                            && !depSrc.Contains("FeedbackCues.Raise(Feedback.FeedbackCueId.ExpeditionDepart")
                            && !retSrc.Contains("FeedbackCues.Raise(Feedback.FeedbackCueId.Evacuate")
                            && !marchSrc.Contains("FeedbackCues.Raise(Feedback.FeedbackCueId.Expedition");

            Expect(craftLoc && expLoc && locateCalls >= 3 && srcClean,
                $"N1 DEBT-FG0UX01-12 远征类 / 合成失败通知定位：合成失败定位（{craftLoc}）、远征出发/全灭定位（{expLoc}，定位触发 {locateCalls} 次，最后坐标 {lastLocated}）、全部调用点已升级为 RaiseLocated（{srcClean}）");
        }

        // ── S1 存读档恢复 ───────────────────────────────────────────────────────

        private static void CheckSaveLoad()
        {
            CampaignState s = NewWorld(9107, act: 2);
            FactionClashService.TuningOverrideForTests = k => k == "event.faction_clash.skirmish_interval" ? 60f : (float?)null;
            RelicAwakenService.TuningOverrideForTests = k => k == "event.relic_awaken.pulse_seconds" ? 15f : (float?)null;
            RelicAwakenService.PowerOverrideForTests = (_, _) => true;

            EventDirectorService.Request(s, FactionClashService.EventId);
            EventDirectorService.Request(s, RelicAwakenService.EventId);
            StepSec(12);
            EventDirectorInstanceRecord clashInst = ActiveEvent(s, FactionClashService.EventId);
            EventDirectorInstanceRecord relicInst = ActiveEvent(s, RelicAwakenService.EventId);
            FactionClashRecord clash0 = clashInst != null ? FactionClashService.Find(s, clashInst.Serial) : null;
            RelicAwakenRecord relic0 = relicInst != null ? RelicAwakenService.Find(s, relicInst.Serial) : null;

            // 1. 验证 WorldEventExtraState 的 JsonUtility 完整序列化往返
            WorldEventExtraState extra0 = WorldEventExtraStateStore.Get(s);
            string extraJson = JsonUtility.ToJson(extra0);
            WorldEventExtraState roundTrip = JsonUtility.FromJson<WorldEventExtraState>(extraJson);
            bool jsonOk = roundTrip != null
                          && roundTrip.FactionClashes.Length == 1 && roundTrip.FactionClashes[0].Serial == (clash0?.Serial ?? -1)
                          && roundTrip.RelicAwakens.Length == 1 && roundTrip.RelicAwakens[0].Serial == (relic0?.Serial ?? -1)
                          && roundTrip.RelicAwakens[0].Powered;

            // 2. 验证阵营交战内核重建后 RestoreAfterLoad 按剩余台数补回双方单位
            CombatSite site = WorldSimulation.Home?.Combat;
            int beforeA = clash0?.AliveA ?? 0;
            int beforeB = clash0?.AliveB ?? 0;
            if (clash0 != null && site != null)
            {
                site.DespawnSiegeGroup(clash0.KeyA);
                site.DespawnSiegeGroup(clash0.KeyB);
            }
            int restored = site != null ? FactionClashService.RestoreAfterLoad(s, site) : 0;
            bool restoreOk = clash0 != null && site != null
                             && site.CountSiegeGroup(clash0.KeyA) == beforeA
                             && site.CountSiegeGroup(clash0.KeyB) == beforeB
                             && restored == beforeA + beforeB;

            // 3. 若 CampaignState 已挂载 WorldEventExtra，进一步验证真文件存读档往返
            bool fileSaveOk = true;
            if (WorldEventExtraStateStore.StateProvider != null)
            {
                SaveResult sr = CampaignSaveService.Save(0, s, SaveReason.Manual);
                LoadResult lr = sr.Success ? CampaignSaveService.Load(0) : default;
                WorldEventExtraState loadedExtra = sr.Success && lr.State != null ? WorldEventExtraStateStore.Get(lr.State) : null;
                fileSaveOk = loadedExtra != null && loadedExtra.FactionClashes.Length == 1 && loadedExtra.RelicAwakens.Length == 1;
            }

            RelicAwakenService.PowerOverrideForTests = null;
            RelicAwakenService.TuningOverrideForTests = null;
            FactionClashService.TuningOverrideForTests = null;
            Expect(jsonOk && restoreOk && fileSaveOk,
                $"S1 存读档状态恢复：WorldEventExtraState 序列化往返（{jsonOk}）、阵营交战内核重建恢复双方实体（{restored}/{beforeA + beforeB}，{restoreOk}）、存档文件往返（{fileSaveOk}）");
        }

        // ── 报告工具 ────────────────────────────────────────────────────────────

        private static void Step(Action check)
        {
            try
            {
                check();
            }
            catch (Exception e)
            {
                Fail(check.Method.Name + " 抛异常：" + e);
            }
        }

        private static void Expect(bool ok, string msg)
        {
            if (ok)
            {
                _pass++;
                Line("  ✓ " + msg);
            }
            else
            {
                Fail(msg);
            }
        }

        private static void Fail(string msg)
        {
            _fail++;
            Line("  ✗ " + msg);
        }

        private static void Line(string s) => _report?.AppendLine(s);

        private static void TryDelete(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch (Exception)
            {
                // 临时目录清理失败不影响结果。
            }
        }
    }
}
