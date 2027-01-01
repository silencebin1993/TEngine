#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Linq;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Regions;
using GameLogic.Progression;
using GameLogic.Stage;
using GameLogic.UI.Beacon;
using GameLogic.UI.Kit;
using GameLogic.UI.SignalCore;

namespace GameLogic.GM
{
    /// <summary>
    /// GM 指令集 — 全游戏业务功能模块面板一键直达（无视前置建筑与解锁条件）。
    /// 对强依赖特定建筑 ID 的面板，自动查找现成建筑；若当前尚未建造，则自动在核心旁补建并瞬建后再打开，杜绝空引用。
    /// </summary>
    public static partial class GmCommands
    {
        public static bool OpenUiModule(string key, bool autoBuildIfMissing = true)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }

            switch (key)
            {
                // ── 家园 6 大经典核心业务面板 ──
                case "factory":
                    return OpenHomePanel(() => GameRoot.HomeValley.SetFactoryPanelOpen(true), "装配站生产面板");
                case "expedition_prep":
                    UnlockAllRegionsAndTerritories();
                    return OpenHomePanel(() => GameRoot.HomeValley.SetExpeditionPrepPanelOpen(true), "远征准备面板");
                case "beacon":
                    return OpenHomePanel(() =>
                    {
                        if (!HomeValleyBeacon.Exists(s) && autoBuildIfMissing)
                        {
                            QuickPlaceBuildingNearCore(HomeValleyLayout.BuildingTypeBeacon, out _);
                        }
                        GameRoot.HomeValley.SetBeaconLaunchPanelOpen(true);
                    }, "导航信标启动面板");
                case "circuit_board":
                    return OpenHomePanel(() => GameRoot.HomeValley.SetCircuitBoardPanelOpen(true), "3×3 电路板与蓝图编辑器");
                case "craft_station":
                    return OpenHomePanel(() => GameRoot.HomeValley.SetCraftStationPanelOpen(true), "基元合成台面板");
                case "analysis":
                    return OpenHomePanel(() => GameRoot.HomeValley.SetAnalysisPanelOpen(true), "异派模块解析台");

                // ── 建造、电力与物流诊断 ──
                case "construction_queue":
                    ConstructionQueuePanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【施工队列】面板。");
                    return true;
                case "layout_library":
                    LayoutLibraryPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【通用布局库】面板。");
                    return true;
                case "power":
                    PowerPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【基地电网】面板。");
                    return true;
                case "diagnosis":
                    DiagnosisPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【停工诊断（为什么不工作）】面板。");
                    return true;

                // ── 科研、固件、信号与装配 ──
                case "research":
                    ResearchTreePanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【科技研发树】面板。");
                    return true;
                case "firmware":
                    FirmwareLibraryPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【固件芯片库】面板。");
                    return true;
                case "signal_core":
                    SignalCoreHudUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【信号核配置】面板。");
                    return true;
                case "exposure":
                    SignalCoreHudUIToolkit.OpenExposure();
                    GmSessionService.MarkDone("已打开【信号暴露监控】面板。");
                    return true;
                case "test_range":
                    return OpenBuildingBoundPanel(s, TestRangeCatalog.TypeId, "仿真靶场", autoBuildIfMissing, TestRangePanelUIToolkit.Open);
                case "fusion":
                    return OpenBuildingBoundPanel(s, "circuit_synth", "电路合成台 / 熔合配方书", autoBuildIfMissing, FusionPanelUIToolkit.Open);

                // ── 指挥、地图、远征与战利品 ──
                case "strategic_map":
                    StrategicMapUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【战略大地图】。");
                    return true;
                case "roster":
                    RosterPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【机器名册与岗位】面板。");
                    return true;
                case "items":
                    ItemsPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【基地物资总览】面板。");
                    return true;
                case "cargo":
                    CargoPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【远征货舱】面板。");
                    return true;
                case "loot_pick":
                    LootPickPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【待分拣战利品数据包】面板。");
                    return true;
                case "drop_station":
                    return OpenBuildingBoundPanel(s, "drop_station", "轨道投送站", autoBuildIfMissing, DropStationPanelUIToolkit.Open);
                case "outpost_overview":
                    OutpostOverviewPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【己方前哨站总览】面板。");
                    return true;
                case "turret":
                    return OpenBuildingBoundPanel(s, "turret_light", "炮塔配置面板", autoBuildIfMissing, TurretPanelUIToolkit.Open);
                case "defense":
                    return OpenBuildingBoundPanel(s, "shield_gen", "护盾 / 陷阱防御面板", autoBuildIfMissing, DefensePanelUIToolkit.Open);

                // ── 世界、情报、遗产与历史 ──
                case "defense_overview":
                    DefenseOverviewPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【基地防御总览】面板。");
                    return true;
                case "calendar":
                    CalendarPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【世界日历与天气预报】面板。");
                    return true;
                case "intel":
                    IntelPanelUIToolkit.Open(null);
                    GmSessionService.MarkDone("已打开【敌军情报监听站】面板。");
                    return true;
                case "caravan":
                    CaravanTradePanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【流浪商队交易】面板。");
                    return true;
                case "heritage_vault":
                    HeritageVaultPanelUIToolkit.Open(0);
                    GmSessionService.MarkDone("已打开【人类遗产核心保管库】面板。");
                    return true;
                case "blackbox":
                    BlackBoxPanelUIToolkit.Open(0);
                    GmSessionService.MarkDone("已打开【黑匣子陈列馆与纪念墙】面板。");
                    return true;
                case "event_history":
                    EventHistoryPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【世界事件历史】面板。");
                    return true;
                case "raid_history":
                    RaidResultPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【突袭历史与结算】面板。");
                    return true;

                // ── 图鉴、资料、统计与系统 ──
                case "codex":
                    MechanicCodex.Open(null, unlock: false);
                    GmSessionService.MarkDone("已打开【机制图鉴】面板。");
                    return true;
                case "narrative":
                    NarrativeLibraryPanelUIToolkit.OpenFromMenu();
                    GmSessionService.MarkDone("已打开【剧情资料库】面板。");
                    return true;
                case "stats":
                    StatsPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【战斗与产线统计】面板。");
                    return true;
                case "reaction_log":
                    ReactionLogPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【元素反应日志】面板。");
                    return true;
                case "away_report":
                    AwayReportPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【离家报告】面板。");
                    return true;
                case "rules":
                    RulesPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【基地常驻自动化规则】面板。");
                    return true;
                case "difficulty":
                    DifficultyPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【难度与突袭倍率】面板。");
                    return true;
                case "sandbox":
                    if (!SandboxService.IsSandbox(s))
                    {
                        GmSessionService.SetFeedback("沙盒面板仅在沙盒存档中显示；在当前剧情档中可直接用本体验工具调整所有规则。");
                        return false;
                    }
                    SandboxPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【沙盒设置】面板。");
                    return true;
                case "postgame":
                    PostgamePanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【后日谈坚守记录】面板。");
                    return true;
                case "achievements":
                    AchievementPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【成就列表】面板。");
                    return true;
                case "guidance":
                    GuidanceHelpPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【新手引导与帮助】面板。");
                    return true;
                case "settings":
                    SettingsPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【游戏设置】面板。");
                    return true;
                case "keybinds":
                    KeyBindingsPanelUIToolkit.Open();
                    GmSessionService.MarkDone("已打开【快捷键设置】面板。");
                    return true;
                case "reveal_confirm":
                    BeaconLaunchPanelUIToolkit.OpenReveal();
                    GmSessionService.MarkDone("已打开【点亮返航信标确认】面板。");
                    return true;
                default:
                    GmSessionService.SetFeedback($"未识别的界面入口：{key}");
                    return false;
            }
        }

        private static bool OpenHomePanel(Action openAction, string displayName)
        {
            if (GameRoot.HomeValley == null || !GameRoot.HomeValley.IsLoaded)
            {
                EnterSite(HomeValleyLayout.RegionId);
            }
            if (GameRoot.HomeValley == null)
            {
                GmSessionService.SetFeedback($"当前未载入家园，无法打开【{displayName}】。");
                return false;
            }
            openAction();
            GmSessionService.MarkDone($"已打开【{displayName}】。");
            return true;
        }

        private static bool OpenBuildingBoundPanel(CampaignState s, string buildingTypeId, string displayName,
            bool autoBuildIfMissing, Action<string> openWithId)
        {
            BuildingRecord found = s.BuildingRecords?.FirstOrDefault(b =>
                b != null && b.BuildingTypeId == buildingTypeId && b.ConstructionState == BuildingConstructionState.Operational);
            if (found == null && autoBuildIfMissing)
            {
                if (QuickPlaceBuildingNearCore(buildingTypeId, out string newId))
                {
                    found = s.BuildingRecords?.FirstOrDefault(b => b != null && b.BuildingId == newId);
                }
            }
            if (found == null)
            {
                GmSessionService.SetFeedback($"基地尚未建成【{displayName}】且未能自动补建，请在「建筑与基地」页签先放下该建筑。");
                return false;
            }
            openWithId(found.BuildingId);
            GmSessionService.MarkDone($"已打开【{displayName}】（绑定建筑 {found.BuildingId}）。");
            return true;
        }
    }
}
#endif
