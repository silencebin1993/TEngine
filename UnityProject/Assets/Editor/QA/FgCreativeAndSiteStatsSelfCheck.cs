using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BinGames.EditorTools;
using BinGames.Sim.Logistics;
using GameConfig.fg;
using GameLogic.Campaign;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Notifications;
using GameLogic.Progression;
using GameLogic.Settings;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using GameLogic.View;
using TEngine;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    /// <summary>
    /// FG-GAP-253（FGR-SBX-012 创造模式）与 DEBT-FG8OUT01-02（统计面板按前哨站/地点分维度查产量）独立自检：
    /// A 创造模式沙盒开关、短码向后兼容、普通档隔离与存读档持久化；
    /// B 创造模式无限资源（仓库 / 账本 / 装配 / 生产配方 / 研究 / 关键材料换取，不缺料不扣库存）；
    /// C 创造模式建造与虚影瞬间完工（建筑、传送带即放即建成，对比普通档保持虚影施工）；
    /// D 创造模式布局存入通用布局库并跨存档供普通档读取（普通档不受污染）；
    /// E 分地点产量统计（全局 = 家园 + 各前哨站独立计数、速率曲线隔离、存读档一致、旧存档缺省兼容不抛异常）；
    /// F 统计面板生产页地点筛选切换（全局 / 家园 / 前哨站）与布局探针。
    /// </summary>
    public static class FgCreativeAndSiteStatsSelfCheck
    {
        private const int Slot = 7;
        private const string SettingsPrefsKey = "BinGames.GameSettings.v1";
        private const string NewGameUxml = "Assets/GameRes/Raw/UI/UiKit/NewGamePanel.uxml";
        private const string StatsUxml = "Assets/GameRes/Raw/UI/UiKit/StatsPanel.uxml";

        private static StringBuilder _report;
        private static int _fail;
        private static int _pass;
        private static string _dir;
        private static int _seq = 9100;
        private static double _fakeNow = 2000;

        [MenuItem("QA/自检/FG 创造模式与分地点产量统计")]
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
            Line("\n[创造模式与分地点产量统计] FG-GAP-253（FGR-SBX-012 创造模式无限资源 / 瞬建 / 跨档布局库）与 DEBT-FG8OUT01-02（分地点产量统计与面板筛选）");
            if (Application.isPlaying)
            {
                Line("  - Play 模式下跳过（会改写临时存档与布局库目录）");
                return 0;
            }

            GameLanguage originalLanguage = GameSettings.Language;
            CampaignState originalSession = CampaignSession.Current;
            int originalSlot = CampaignSession.ActiveSlotIndex;
            string savedPrefs = PlayerPrefs.GetString(SettingsPrefsKey, null);
            bool hadPrefs = PlayerPrefs.HasKey(SettingsPrefsKey);
            Func<float> originalDelta = CameraDirector.RealDeltaTime;
            Func<bool> originalAutoPause = NotificationCenter.AutoPauseHandler;
            string originalCodexPath = MechanicCodex.FilePathOverrideForTests;
            string originalLayoutDir = LayoutLibrary.DirectoryOverrideForTests;
            _dir = Path.Combine(Path.GetTempPath(), "bingames-fgcreative-sitestats-" + Guid.NewGuid().ToString("N"));
            try
            {
                ConfigSystem.Instance.Load();
                GameText.Reload();
                GridContent.Reload();
                WorldGenContent.Reload();
                FgContentTables.Reload();
                ItemCatalog.Reload();
                ProducerCatalog.Reload();
                BuildingOps.Reload();
                BuildMaterials.Reload();
                AssemblyMaterials.Reload();
                ResearchCatalog.Reload();
                QuestCatalog.Reload();
                GameClock.ReloadTuning();
                GameSettings.SetLanguage(GameLanguage.ZhCn);
                Directory.CreateDirectory(_dir);
                CampaignSaveService.SaveDirectoryOverrideForTests = _dir;
                LayoutLibrary.DirectoryOverrideForTests = Path.Combine(_dir, "layouts");
                LayoutLibrary.Reload();
                MechanicCodex.FilePathOverrideForTests = Path.Combine(_dir, "codex.json");
                MechanicCodex.Reload();
                CameraDirector.RealDeltaTime = () => 0.05f;
                NotificationCenter.AutoPauseHandler = null;
                GameRoot.BindWorldProviders();
                SandboxService.ResetCountersForTests();
                CreativeModeService.ResetCountersForTests();

                Step(CheckCreativeOptionAndSaveIsolation);
                Step(CheckCreativeInfiniteResources);
                Step(CheckCreativeInstantBuild);
                Step(CheckCreativeLayoutCrossSave);
                Step(CheckSiteProductionStatsAndOldSaveCompat);
                Step(CheckStatsPanelSiteFilterUi);
            }
            finally
            {
                StatsPanelUIToolkit.InWorldOverrideForTests = false;
                StatsPanelUIToolkit.Close();
                StatsPanelUIToolkit.Clock = () => Time.realtimeSinceStartupAsDouble;
                UiEscapeStack.Clear();
                LayoutLibrary.DirectoryOverrideForTests = originalLayoutDir;
                LayoutLibrary.Reload();
                MechanicCodex.FilePathOverrideForTests = originalCodexPath;
                MechanicCodex.Reload();
                CameraDirector.RealDeltaTime = originalDelta;
                NotificationCenter.AutoPauseHandler = originalAutoPause;
                CampaignSaveService.SaveDirectoryOverrideForTests = null;
                try
                {
                    WorldSimulation.UnloadAll();
                }
                catch (Exception e)
                {
                    Fail("收尾卸载世界抛异常：" + e.Message);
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
                if (originalSession != null && originalSlot >= 0)
                {
                    CampaignSession.Set(originalSlot, originalSession);
                }
                else
                {
                    CampaignSession.Clear();
                }
                try
                {
                    if (Directory.Exists(_dir))
                    {
                        Directory.Delete(_dir, true);
                    }
                }
                catch (IOException)
                {
                }
            }
            Line($"  · [创造模式与分地点产量统计] 通过 {_pass} 项，失败 {_fail} 项");
            return _fail;
        }

        // ───────────────────────── A. 创造模式开关与存档隔离 ─────────────────────────

        private static void CheckCreativeOptionAndSaveIsolation()
        {
            // 1) 沙盒新游戏面板有“创造模式”开关；剧情模式没有。
            VisualElement tree = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(NewGameUxml).CloneTree();
            var go = new GameObject("__FgCreativeNewGame") { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                NewGamePanelUIToolkit panel = go.AddComponent<NewGamePanelUIToolkit>();
                panel.BindView(tree);
                SandboxSetup got = null;
                NewGamePanelUIToolkit.OpenSandbox((seed, settings, diff, sb, off) => got = sb, () => { });
                Button optOff = panel.SandboxOption(SandboxService.Creative, 0);
                Button optOn = panel.SandboxOption(SandboxService.Creative, 1);
                bool uiOk = optOff != null && optOn != null && ClickButton(optOn) && ClickButton(panel.StartButton)
                            && got != null && got.Get(SandboxService.Creative) == 1;
                Expect(uiOk, $"A1 新游戏沙盒面板包含“创造模式”开关并正确回传 creative=1（{uiOk}）");
            }
            finally
            {
                NewGamePanelUIToolkit.Close();
                UiEscapeStack.Clear();
                Object.DestroyImmediate(go);
            }

            // 2) 存档隔离、短码向后兼容、真文件存读档持久化。
            CampaignState story = NewWorld(51001, null, observe: false);
            CampaignState plainSandbox = NewWorld(51002, SandboxSetup.Defaults(), observe: false);
            CampaignState creative = NewWorld(51003, SandboxSetup.Defaults().Set(SandboxService.Creative, 1), observe: true);

            string legacyCode = "200100011"; // 旧 9 位短码：仅起始区关闭保证
            string legacyDesc = SandboxService.Describe(legacyCode);
            string creativeCode = SandboxService.Code(creative);
            string creativeDesc = SandboxService.Describe(creativeCode);

            bool flags = !SandboxService.IsCreative(story) && !CreativeModeService.IsCreative(story)
                         && !SandboxService.IsCreative(plainSandbox) && !CreativeModeService.IsCreative(plainSandbox)
                         && SandboxService.IsCreative(creative) && CreativeModeService.IsCreativeInstantBuild(creative)
                         && CreativeModeService.IsCreativeInfiniteResources(creative);
            bool codes = legacyDesc.Contains(GameText.Get("sandbox.opt.start_off")) && !legacyDesc.Contains(SandboxService.SettingName(SandboxService.Creative))
                         && creativeCode.Length == 10 && creativeCode[9] == '1'
                         && creativeDesc.Contains(SandboxService.SettingName(SandboxService.Creative))
                         && !GameText.ContainsMarker(creativeDesc);

            // 强制往普通档写入脏 SandboxState.Creative = 1，确认普通档仍不会被污染。
            story.Progress.Sandbox.Creative = 1;
            bool storyProtected = !SandboxService.IsCreative(story) && !CreativeModeService.IsCreative(story);

            SaveResult save = CampaignAutoSaveService.SaveWithExport(Slot, SaveReason.Manual);
            CampaignState loaded = RestoreSlot(out string fail);
            bool persisted = save.Success && loaded != null && SandboxService.IsSandbox(loaded)
                             && SandboxService.IsCreative(loaded) && SandboxService.Code(loaded) == creativeCode;
            Expect(flags && codes && storyProtected && persisted,
                $"A2 创造模式标记仅对创造沙盒生效（{flags}）、短码兼容旧 9 位并描述创造模式（{codes}：“{creativeDesc}”）、普通档零污染（{storyProtected}）、存读档保持一致（{persisted}{(fail != null ? "：" + fail : string.Empty)}）");
        }

        // ───────────────────────── B. 创造模式无限资源 ─────────────────────────

        private static void CheckCreativeInfiniteResources()
        {
            CampaignState s = NewWorld(51010, SandboxSetup.Defaults().Set(SandboxService.Creative, 1), observe: true);
            s.Scrap = 0;
            s.TechData = 0;
            s.Research.Points = 0;

            ItemDef scrap = ItemCatalog.Find(ItemCatalog.ScrapId);
            ItemDef tech = ItemCatalog.Find(ItemCatalog.TechDataId);

            // 1) HomeInventory 与 CampaignEconomyLedger：0 库存下消费全部成功且不扣为负、取消不凭空加库存。
            bool invOk = HomeInventory.TryRemove(s, scrap, 500) && HomeInventory.RemoveUpTo(s, tech, 25) == 25
                         && s.Scrap == 0 && s.TechData == 0;
            string txId = "creative-tx-1";
            CampaignEconomyLedger.ProposeConsume(s, txId, "test", CampaignEconomyLedger.ResourceScrap, 300f);
            bool ledgerReserve = CampaignEconomyLedger.Reserve(s, txId).Success && s.Scrap == 0;
            bool ledgerCancel = CampaignEconomyLedger.Cancel(s, txId).Success && s.Scrap == 0;

            // 2) 装配材料（AssemblyMaterials.TryTake）：0 库存、0 废料直接取料成功。
            var queueItem = new FactoryQueueItemRecord
            {
                QueueItemId = "creative-q1",
                MaterialMode = true,
                Materials = new[] { new ItemStackRecord { ItemId = "alloy", Amount = 10 } },
                ScrapPrice = 120,
            };
            bool asmOk = AssemblyMaterials.TryTake(s, queueItem, out _) == AssemblyMaterials.TakeResult.Taken
                         && queueItem.MaterialsTaken && s.Scrap == 0;

            // 3) 生产建筑配方：0 原料下精炼炉依然开工并产出合金。
            GridCell? spot = FindFreeSpot(s, "refinery_furnace");
            bool prodOk = false;
            if (spot.HasValue)
            {
                GridOpResult placed = HomeGridService.TryPlace(s, "refinery_furnace", spot.Value, 0);
                BuildingRecord furnace = placed.Success ? HomeGridService.FindBuilding(s, placed.BuildingId) : null;
                if (furnace != null)
                {
                    furnace.PowerState = BuildingPowerState.Powered;
                    ProductionService.Sync(s, force: true);
                    bool setRec = ProductionService.TrySetRecipe(s, furnace.BuildingId, "alloy_scrap", out _);
                    long beforeDone = ProductionService.TryGet(s, furnace.BuildingId, out ProductionService.Producer p0) ? p0.Rec.Completed : 0L;
                    for (int i = 0; i < 40; i++)
                    {
                        ProductionService.Step(s, GameClock.StepHz, GameClock.StepHz);
                    }
                    long afterDone = ProductionService.TryGet(s, furnace.BuildingId, out ProductionService.Producer p1) ? p1.Rec.Completed : 0L;
                    prodOk = setRec && afterDone > beforeDone;
                }
            }

            // 4) 研究与关键材料换取：0 研究点、0 实验室下入队节点直接完成，关键材料换取不缺研究点。
            ResearchNodeDef readyNode = ResearchCatalog.Nodes.FirstOrDefault(n =>
                n != null && n.IsReady && !ResearchService.IsCompleted(s, n.Id)
                && ResearchService.BranchOpen(s, n.Branch) && ResearchService.PrereqsDone(s, n));
            bool researchOk = readyNode != null
                              && ResearchService.KeyShortfall(s, readyNode) == null
                              && ResearchService.TryEnqueue(s, readyNode.Id, out _)
                              && ResearchService.IsCompleted(s, readyNode.Id)
                              && s.Research.Points == 0;
            KeyMaterial km = QuestCatalog.KeyMaterials.FirstOrDefault();
            bool exchangeOk = km != null && SandboxService.TryExchange(s, km.Id, out _) && s.Research.Points == 0;

            Expect(invOk && ledgerReserve && ledgerCancel && asmOk && prodOk && researchOk && exchangeOk,
                $"B1 创造模式无限资源：仓库({invOk}) 账本({ledgerReserve}/{ledgerCancel}) 装配({asmOk}) 制造({prodOk}) 研究({researchOk}) 关键材料换取({exchangeOk})，0 资源均不缺料不扣库存");
        }

        // ───────────────────────── C. 创造模式建造与虚影瞬间完工 ─────────────────────────

        private static void CheckCreativeInstantBuild()
        {
            CampaignState creative = NewWorld(51020, SandboxSetup.Defaults().Set(SandboxService.Creative, 1), observe: true);
            creative.Scrap = 0;
            int beforeInstant = CreativeModeService.InstantBuildCount;

            // 1) 建筑放置即 Operational（不留 Planned 虚影、不扣废料、工单已完成）。
            GridCell? buildSpot = FindFreeSpot(creative, "refinery_furnace");
            GridOpResult rBuild = buildSpot.HasValue ? HomeGridService.TryPlace(creative, "refinery_furnace", buildSpot.Value, 0) : default;
            BuildingRecord built = rBuild.Success ? HomeGridService.FindBuilding(creative, rBuild.BuildingId) : null;
            WorkOrderRecord buildWo = built != null ? creative.WorkOrders.FirstOrDefault(o => o != null && o.TargetId == built.BuildingId && o.Kind == WorkOrderKind.Build) : null;
            bool buildingInstant = rBuild.Success && built != null && built.ConstructionState == BuildingConstructionState.Operational
                                   && built.ConstructionRequired == 0 && creative.Scrap == 0
                                   && (buildWo == null || buildWo.State == WorkOrderState.Completed);

            // 2) 传送带拖拽放置即进入 BeltNetworkService 内核，不留 PlannedBelts 虚影。
            GridCell? beltStart = FindFreeBeltRun(creative, 3);
            bool beltInstant = false;
            if (beltStart.HasValue)
            {
                var to = new GridCell(beltStart.Value.X + 2, beltStart.Value.Y);
                GridOpResult rBelt = HomeGridService.TryPlaceBeltPath(creative, "belt_t1", beltStart.Value, to, BeltDir.East);
                bool allInKernel = rBelt.Success
                                   && BeltNetworkService.TryGetPiece(beltStart.Value, out _, out _)
                                   && BeltNetworkService.TryGetPiece(new GridCell(beltStart.Value.X + 1, beltStart.Value.Y), out _, out _)
                                   && BeltNetworkService.TryGetPiece(to, out _, out _);
                bool noGhosts = (creative.Grid.PlannedBelts?.Length ?? 0) == 0;
                beltInstant = allInKernel && noGhosts && creative.Scrap == 0;
            }

            // 3) 对照普通剧情档：同样 0 废料放建筑必须停在 Planned 虚影（绝不瞬间完工）。
            CampaignState normal = NewWorld(51021, null, observe: true);
            normal.Scrap = 0;
            GridCell? normalSpot = FindFreeSpot(normal, "power_pole");
            GridOpResult rNormal = normalSpot.HasValue ? HomeGridService.TryPlace(normal, "power_pole", normalSpot.Value, 0) : default;
            BuildingRecord normalGhost = rNormal.Success ? HomeGridService.FindBuilding(normal, rNormal.BuildingId) : null;
            bool normalStillGhost = rNormal.Success && normalGhost != null && normalGhost.ConstructionState == BuildingConstructionState.Planned;

            Expect(buildingInstant && beltInstant && normalStillGhost && CreativeModeService.InstantBuildCount > beforeInstant,
                $"C1 瞬间建造：创造模式建筑放即完工({buildingInstant})、传送带即入内核无虚影({beltInstant})；普通档对照仍为 Planned 虚影({normalStillGhost})");
        }

        // ───────────────────────── D. 创造模式布局跨档复用 ─────────────────────────

        private static void CheckCreativeLayoutCrossSave()
        {
            CampaignState creative = NewWorld(51030, SandboxSetup.Defaults().Set(SandboxService.Creative, 1), observe: true);
            GridCell? spot = FindFreeSpot(creative, "power_pole");
            if (!spot.HasValue)
            {
                Fail("D1 找不到空位搭建创造模式布局");
                return;
            }
            GridOpResult placed = HomeGridService.TryPlace(creative, "power_pole", spot.Value, 0);
            PlanEntryBlock captured = placed.Success
                ? PlanningService.Capture(creative, new GridCell(spot.Value.X - 2, spot.Value.Y - 2), new GridCell(spot.Value.X + 2, spot.Value.Y + 2), out _)
                : null;
            string saveWhy = null;
            bool saved = captured != null && LayoutLibrary.TrySaveFromCampaign(creative, "创造电塔模板", captured, out LayoutRecord rec, out saveWhy);

            // 模拟重启并切到普通剧情档：从通用布局库重读并校验兼容性与放置。
            LayoutLibrary.Reload();
            CampaignState normal = NewWorld(51031, null, observe: true);
            LayoutRecord reloaded = LayoutLibrary.All.FirstOrDefault(l => l != null && l.Name == "创造电塔模板");
            int unlocked = 0, locked = 0, unknown = 0;
            if (reloaded != null)
            {
                LayoutLibrary.InspectCompatibility(normal, reloaded, out unlocked, out locked, out unknown);
            }
            GridCell? pasteAt = FindFreeSpot(normal, "power_pole");
            bool pastedAsGhost = false;
            if (reloaded != null && pasteAt.HasValue)
            {
                PastePlan plan = PlanningService.PlanPaste(normal, reloaded.Entries, pasteAt.Value, 0);
                PlanApplyResult applied = PlanningService.Apply(normal, plan);
                BuildingRecord pasted = applied.BuildingIds.Count > 0 ? HomeGridService.FindBuilding(normal, applied.BuildingIds[0]) : null;
                pastedAsGhost = applied.PlacedBuildings > 0 && pasted != null && pasted.ConstructionState == BuildingConstructionState.Planned;
            }
            bool cleanNormal = !SandboxService.IsSandbox(normal) && !SandboxService.IsCreative(normal);

            Expect(saved && reloaded != null && unlocked > 0 && unknown == 0 && pastedAsGhost && cleanNormal,
                $"D1 跨档布局复用：创造模式保存进通用布局库({saved}{(saved ? string.Empty : "：" + saveWhy)})、重启后普通档读回({reloaded != null}，可用 {unlocked} / 未解锁 {locked} / 未知 {unknown})、普通档粘贴走正常虚影流程({pastedAsGhost})且普通档零污染({cleanNormal})");
        }

        // ───────────────────────── E. 分地点产量统计与旧档兼容 ─────────────────────────

        private static void CheckSiteProductionStatsAndOldSaveCompat()
        {
            CampaignState s = NewWorld(51040, null, observe: true);
            ProductionStats.ResetSessionState();
            OwnOutpostService.ResetSessionState();

            // 在离核心 > 300 格的两处远处建立两座前哨站（op-1、op-2）。
            GridCell core = HomeGridService.CorePivot(s);
            BuildingRecord homeB = AddOperationalBuilding(s, "refinery_furnace", new GridCell(core.X + 12, core.Y + 6));
            BuildingRecord op1B = AddOperationalBuilding(s, "refinery_furnace", new GridCell(core.X + 360, core.Y + 20));
            BuildingRecord op2B = AddOperationalBuilding(s, "refinery_furnace", new GridCell(core.X - 360, core.Y - 20));
            OwnOutpostService.Sync(s);

            string homeSite = ProductionStats.ResolveSiteId(s, homeB);
            string op1Site = ProductionStats.ResolveSiteId(s, op1B);
            string op2Site = ProductionStats.ResolveSiteId(s, op2B);

            ItemDef alloy = ItemCatalog.Find("alloy");
            ItemDef ore = ItemCatalog.Find("metal_ore");
            ItemDef water = ItemCatalog.Find("water");

            // 分别在家园、op-1、op-2 记账：家园产合金 20 / 耗矿 10；op-1 产合金 50 / 抽水 3000ml；op-2 产合金 30。
            ProductionStats.RecordUnitsAt(s, homeB, alloy, 20, produced: true);
            ProductionStats.RecordUnitsAt(s, homeB, ore, 10, produced: false);
            ProductionStats.RecordUnitsAt(s, op1B, alloy, 50, produced: true);
            ProductionStats.RecordFluidMlAt(s, op1B, water, 3000, produced: true);
            ProductionStats.RecordUnitsAt(s, op2B, alloy, 30, produced: true);

            ProductionStats.ItemRate rAll = ProductionStats.RateOf(s, 1, ProductionStats.SiteAll, alloy);
            ProductionStats.ItemRate rHome = ProductionStats.RateOf(s, 1, ProductionStats.SiteHome, alloy);
            ProductionStats.ItemRate rOp1 = ProductionStats.RateOf(s, 1, op1Site, alloy);
            ProductionStats.ItemRate rOp2 = ProductionStats.RateOf(s, 1, op2Site, alloy);
            ProductionStats.ItemRate rOp1Water = ProductionStats.RateOf(s, 1, op1Site, water);
            ProductionStats.ItemRate rHomeWater = ProductionStats.RateOf(s, 1, ProductionStats.SiteHome, water);

            var spAll = new float[64];
            var scAll = new float[64];
            var spOp1 = new float[64];
            var scOp1 = new float[64];
            int nAll = ProductionStats.Series(s, 1, ProductionStats.SiteAll, alloy, spAll, scAll);
            int nOp1 = ProductionStats.Series(s, 1, op1Site, alloy, spOp1, scOp1);
            float sumAll = spAll.Take(nAll).Sum();
            float sumOp1 = spOp1.Take(nOp1).Sum();

            bool siteSplitOk = homeSite == ProductionStats.SiteHome
                               && !string.IsNullOrEmpty(op1Site) && op1Site.StartsWith(OwnOutpostService.IdPrefix, StringComparison.Ordinal)
                               && !string.IsNullOrEmpty(op2Site) && op2Site != op1Site
                               && rHome.Produced == 20 && rOp1.Produced == 50 && rOp2.Produced == 30
                               && rAll.Produced == 100
                               && rOp1Water.Produced == 3000 && rHomeWater.Produced == 0
                               && Math.Abs(sumAll - 100f) < 0.01f && Math.Abs(sumOp1 - 50f) < 0.01f;

            // 存读档保持分地点统计完整。
            SaveResult save = CampaignAutoSaveService.SaveWithExport(Slot, SaveReason.Manual);
            CampaignState loaded = RestoreSlot(out string fail);
            bool saveLoadOk = save.Success && loaded != null
                              && ProductionStats.RateOf(loaded, 1, ProductionStats.SiteAll, alloy).Produced == 100
                              && ProductionStats.RateOf(loaded, 1, ProductionStats.SiteHome, alloy).Produced == 20
                              && ProductionStats.RateOf(loaded, 1, op1Site, alloy).Produced == 50
                              && ProductionStats.RateOf(loaded, 1, op2Site, alloy).Produced == 30;

            // 旧存档向后兼容：Sites == null（只有历史全局 Tiers）时不抛异常，全局与家园均读到历史数据，未知前哨站返回 0。
            CampaignState oldSave = CampaignState.CreateNew("fg-sitestats-legacy", "Standard", 51041);
            CampaignFgStateDomains.EnsureAll(oldSave);
            ProductionStats.RecordUnits(oldSave, alloy, 42, produced: true);
            oldSave.Stats.Production.Sites = null;
            ProductionStats.ResetSessionState();
            ProductionStats.ItemRate oldAll = ProductionStats.RateOf(oldSave, 1, ProductionStats.SiteAll, alloy);
            ProductionStats.ItemRate oldHome = ProductionStats.RateOf(oldSave, 1, ProductionStats.SiteHome, alloy);
            ProductionStats.ItemRate oldMissing = ProductionStats.RateOf(oldSave, 1, "op-999", alloy);
            bool compatOk = oldAll.Produced == 42 && oldHome.Produced == 42 && oldMissing.Produced == 0;

            Expect(siteSplitOk && saveLoadOk && compatOk,
                $"E1 分地点产量统计：归属判定({homeSite}/{op1Site}/{op2Site})、分维度独立计数且 全局({rAll.Produced})=家园({rHome.Produced})+op1({rOp1.Produced})+op2({rOp2.Produced})（{siteSplitOk}）；" +
                $"存读档一致（{saveLoadOk}{(fail != null ? "：" + fail : string.Empty)}）；旧档 Sites=null 兼容不抛异常（{compatOk}）");
        }

        // ───────────────────────── F. 统计面板生产页地点筛选 UI ─────────────────────────

        private static void CheckStatsPanelSiteFilterUi()
        {
            CampaignState s = NewWorld(51050, null, observe: true);
            ProductionStats.ResetSessionState();
            OwnOutpostService.ResetSessionState();
            GridCell core = HomeGridService.CorePivot(s);
            BuildingRecord homeB = AddOperationalBuilding(s, "refinery_furnace", new GridCell(core.X + 12, core.Y + 6));
            BuildingRecord op1B = AddOperationalBuilding(s, "refinery_furnace", new GridCell(core.X + 360, core.Y + 20));
            OwnOutpostService.Sync(s);
            string op1Id = ProductionStats.ResolveSiteId(s, op1B);

            ItemDef alloy = ItemCatalog.Find("alloy");
            ItemDef cable = ItemCatalog.Find("copper_wire") ?? ItemCatalog.Items.FirstOrDefault(d => d != null && d.Id != alloy.Id && d.Form == ItemForm.Solid);
            ProductionStats.RecordUnitsAt(s, homeB, alloy, 15, produced: true);
            ProductionStats.RecordUnitsAt(s, op1B, cable, 40, produced: true);

            VisualElement root = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(StatsUxml).CloneTree();
            var go = new GameObject("__FgSiteStatsPanel") { hideFlags = HideFlags.HideAndDontSave };
            StatsPanelUIToolkit.InWorldOverrideForTests = true;
            StatsPanelUIToolkit.Clock = () => _fakeNow;
            try
            {
                StatsPanelUIToolkit panel = go.AddComponent<StatsPanelUIToolkit>();
                panel.BindView(root);
                StatsPanelUIToolkit.OpenTab(StatsTab.Production);
                bool barVisible = panel.SiteBarVisible && panel.SiteButtonCount >= 3;

                // 全局：同时看到家园的合金与前哨站的物品。
                bool globalRows = panel.FindRow(alloy.Name) >= 0 && panel.FindRow(cable.Name) >= 0;

                // 切到“家园”：只看到合金，不看到只在前哨站生产的物品。
                Button homeBtn = panel.SiteButtonById(ProductionStats.SiteHome);
                bool homeClicked = ClickButton(homeBtn);
                bool homeRows = panel.CurrentSiteId == ProductionStats.SiteHome
                                && panel.FindRow(alloy.Name) >= 0 && panel.FindRow(cable.Name) < 0;

                // 切到前哨站：只看到前哨站的物品，不看到只在家园生产的合金。
                Button opBtn = panel.SiteButtonById(op1Id);
                bool opClicked = ClickButton(opBtn);
                bool opRows = panel.CurrentSiteId == op1Id
                              && panel.FindRow(cable.Name) >= 0 && panel.FindRow(alloy.Name) < 0
                              && !GameText.ContainsMarker(panel.RowText(0));

                // 切到战斗页：地点筛选栏自动隐藏。
                panel.SelectTab(StatsTab.Combat);
                bool hiddenOnCombat = !panel.SiteBarVisible;

                string probe = UiToolkitLayoutProbe.Probe(StatsUxml, "StatsPanelRoot");
                bool probeOk = probe.StartsWith("PASS", StringComparison.Ordinal);

                Expect(barVisible && globalRows && homeClicked && homeRows && opClicked && opRows && hiddenOnCombat && probeOk,
                    $"F1 统计面板地点筛选：筛选栏可见({barVisible}，{panel.SiteButtonCount} 项)、全局({globalRows})、家园({homeClicked}/{homeRows})、前哨站({opClicked}/{opRows})、非生产页隐藏({hiddenOnCombat})、布局探针({probeOk})");
            }
            finally
            {
                StatsPanelUIToolkit.Close();
                StatsPanelUIToolkit.InWorldOverrideForTests = false;
                UiEscapeStack.Clear();
                Object.DestroyImmediate(go);
            }
        }

        // ───────────────────────── 工具 ─────────────────────────

        private static CampaignState NewWorld(int seed, SandboxSetup sandbox, bool observe)
        {
            HomeValleyPowerGrid.ResetForTests();
            PowerEnvironment.ResetForTests();
            BuildingOps.ResetForTests();
            ResearchService.ResetForTests();
            ProductionService.ResetForTests();
            ProductionStats.ResetSessionState();
            OwnOutpostService.ResetSessionState();
            WorldSimulation.UnloadAll();
            GameClock.ResetSession();
            MachineRegistry.ResetForNewCampaign();
            HomeGridService.Invalidate();
            WorldGenService.Invalidate();
            HomeValleyWorkOrders.ResetSessionState();
            WorldSettings settings = WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId);
            CampaignState s = MainMenuUI.BuildNewCampaignState("fgcreative-" + seed, seed, settings,
                DifficultyService.Preset(DifficultyService.Standard), sandbox, noStartGuarantee: false);
            CampaignSession.Set(Slot, s);
            CampaignFgStateDomains.EnsureAll(s);
            HomeValleyController home = WorldSimulation.LoadHome(resume: false);
            if (observe)
            {
                WorldView.Observe(home.SiteId);
            }
            WorldSimulation.StepMany(2);
            return s;
        }

        private static CampaignState RestoreSlot(out string fail)
        {
            WorldSimulation.UnloadAll();
            GameClock.ResetSession();
            HomeValleyPowerGrid.ResetForTests();
            ProductionService.ResetForTests();
            ProductionStats.ResetSessionState();
            OwnOutpostService.ResetSessionState();
            BuildingOps.ResetForTests();
            ResearchService.ResetForTests();
            RestoreResult rr = CampaignRestoreOrchestrator.Restore(Slot);
            if (!rr.Success)
            {
                fail = rr.Message;
                return null;
            }
            fail = null;
            CampaignSession.Set(Slot, rr.State);
            HomeValleyController home = WorldSimulation.LoadHome(resume: true);
            WorldView.Observe(home.SiteId);
            return rr.State;
        }

        private static BuildingRecord AddOperationalBuilding(CampaignState s, string typeId, GridCell pivot)
        {
            BuildingGrid bg = GridContent.Building(typeId);
            var r = new BuildingRecord
            {
                BuildingId = HomeValleyLayout.RegionId + ":" + typeId + "#" + (_seq++).ToString(CultureInfo.InvariantCulture),
                BuildingTypeId = typeId,
                RegionId = HomeValleyLayout.RegionId,
                GridX = pivot.X,
                GridY = pivot.Y,
                Position = GridMath.FootprintCenter(pivot, bg.FootprintW, bg.FootprintH, 0),
                Health = BuildingOps.MaxDurability(typeId),
                ConstructionState = BuildingConstructionState.Operational,
                PowerPriority = 1,
                PowerState = BuildingPowerState.Powered,
                Inventory = Array.Empty<CargoEntry>(),
                QueueIds = Array.Empty<string>(),
            };
            s.BuildingRecords = (s.BuildingRecords ?? Array.Empty<BuildingRecord>()).Append(r).ToArray();
            HomeGridService.MapFor(s);
            return r;
        }

        private static GridCell? FindFreeSpot(CampaignState s, string typeId)
        {
            GridCell core = HomeGridService.CorePivot(s);
            for (int r = 7; r <= 32; r++)
            {
                for (int dy = -r; dy <= r; dy += 2)
                {
                    for (int dx = -r; dx <= r; dx += 2)
                    {
                        var c = new GridCell(core.X + dx, core.Y + dy);
                        if (HomeGridService.ValidatePlacement(s, typeId, c, 0, asPlayerPlacement: true, checkCost: false).Ok)
                        {
                            return c;
                        }
                    }
                }
            }
            return null;
        }

        private static GridCell? FindFreeBeltRun(CampaignState s, int length)
        {
            GridCell core = HomeGridService.CorePivot(s);
            for (int r = 7; r <= 30; r++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        var from = new GridCell(core.X + dx, core.Y + dy);
                        var to = new GridCell(from.X + length - 1, from.Y);
                        if (HomeGridService.PlanBeltPath(s, "belt_t1", from, to, BeltDir.East).Ok)
                        {
                            return from;
                        }
                    }
                }
            }
            return null;
        }

        private static bool ClickButton(Button b)
        {
            if (b?.clickable == null || !b.enabledInHierarchy)
            {
                return false;
            }
            System.Reflection.MethodInfo invoke = typeof(Clickable).GetMethod("Invoke",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public,
                null, new[] { typeof(EventBase) }, null);
            if (invoke == null)
            {
                return false;
            }
            using (ClickEvent evt = ClickEvent.GetPooled())
            {
                evt.target = b;
                invoke.Invoke(b.clickable, new object[] { evt });
            }
            return true;
        }

        private static void Step(Action check)
        {
            try
            {
                Debug.Log($"[FgCreativeAndSiteStatsSelfCheck] {DateTime.Now:HH:mm:ss} {check.Method.Name}");
                check();
            }
            catch (Exception e)
            {
                Fail($"{check.Method.Name} 抛异常：{e}");
            }
        }

        private static void Expect(bool ok, string message)
        {
            if (ok)
            {
                _pass++;
                Line("  ✓ " + message);
            }
            else
            {
                Fail(message);
            }
        }

        private static void Fail(string message)
        {
            _fail++;
            Line("  ✗ " + message);
        }

        private static void Line(string text) => _report.AppendLine(text);
    }
}
