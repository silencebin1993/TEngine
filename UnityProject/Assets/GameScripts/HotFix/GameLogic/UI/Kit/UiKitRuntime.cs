using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// FG0-UX-01：UI 基础件的挂载入口（由 <c>GameRoot.Startup</c> 调用，进程内只挂一次）。
    /// 每个面板一个 DontDestroyOnLoad 宿主、按需或常驻挂一个 UIDocument；分层（sortingOrder）见各面板的 Order 常量与
    /// UI_WORKFLOW_GUIDE.md 第 4 节：反应弹字 -1（所有 HUD 之下）&lt; 建造栏 30030 &lt; 信号核 30035 &lt; 通知 30040 &lt; 施工队列 30045 &lt; 端口面板 30046 &lt; 节点面板 30047 &lt; 暂停菜单 30070 &lt; 固件库 30072 &lt; 物资 30074 &lt; 图鉴 30075 &lt; 统计 30076 &lt; 反应记录 30077 &lt; 按键面板 30080 &lt; 样例页 30090 &lt; 浮层 30200。
    /// </summary>
    public static class UiKitRuntime
    {
        private static bool _mounted;
        private static readonly List<UiKitPanelHost> RegisteredHosts = new List<UiKitPanelHost>(64);

        public static bool Mounted => _mounted;

        public static void Mount()
        {
            if (_mounted)
            {
                return;
            }
            _mounted = true;
            GameObject overlay = Create<UiKitOverlayUIToolkit>("[UiKitOverlayHost]");
            overlay.AddComponent<UiKitInputPump>();
            Create<ReactionPopupHudUIToolkit>("[ReactionPopupHost]"); // FG2-FW-04：反应 / 读法弹字（-1，所有 HUD 与面板之下，不拦截点击）。
            Create<NotificationHudUIToolkit>("[NotificationHudHost]");
            Create<BuildModeHudUIToolkit>("[BuildModeHudHost]"); // FG0-ARCH-04：家园建造模式入口与建造栏（30030，低于通知）。
            Create<WorldBarHudUIToolkit>("[WorldBarHost]"); // FG0-ARCH-01：世界时间条（游戏日、0.5x～3x、暂停、关注点），右上角 HUD 层 3。
            Create<RaidWarningHudUIToolkit>("[RaidWarningHost]"); // FG6-DEF-04：突袭预警条（倒计时、方向、编成），左上角 HUD 层 3。
            Create<SignalCore.SignalCoreHudUIToolkit>("[SignalCoreHost]"); // FG1-SIG-01：信号位置 HUD（顶部居中）与信号核面板（30035）。
            Create<PauseMenuUIToolkit>("[PauseMenuHost]");
            Create<FirmwareLibraryPanelUIToolkit>("[FirmwareLibraryHost]"); // FG2-FW-05：固件库（30072，暂停菜单之上、图鉴之下）。
            Create<MechanicCodexPanelUIToolkit>("[MechanicCodexHost]"); // FG1-HUD-01：机制图鉴（30075，暂停菜单之上、按键面板之下）。
            Create<NarrativeLibraryPanelUIToolkit>("[NarrativeLibraryHost]"); // FG9-NAR-01：资料库（30084，暂停菜单与货舱之上——从暂停菜单打开，关掉回到暂停菜单；“?”打开的图鉴在它下面，先关资料库再看）。
            Create<EndingSettlementPanelUIToolkit>("[EndingSettlementHost]"); // FG13-END-06：结局结算与纪念（30185，所有面板之上、演出播放器 30190 之下：结算里“重看结局演出”盖在它上面）。
            Create<NarrativeCutscenePlayerUIToolkit>("[NarrativeCutsceneHost]"); // FG9-NAR-01：演出播放器（30190，所有面板之上、浮层 30200 之下：跳过确认框盖在演出上面）。
            Create<ItemsPanelUIToolkit>("[ItemsPanelHost]");
            Create<RulesPanelUIToolkit>("[RulesPanelHost]"); // FG4-ECO-06：常驻规则（30073，固件库之上、物资与图鉴之下：“?”打开的图鉴盖在它上面）。 // FG4-ECO-01：物资面板（30074，暂停菜单与固件库之上、图鉴之下：点图标打开的图鉴盖在它上面）。
            Create<RosterPanelUIToolkit>("[RosterPanelHost]"); // FG4-ECO-07：机器名册（30071，暂停菜单之上、固件库之下：“?”打开的图鉴盖在它上面）。
            Create<TestRangePanelUIToolkit>("[TestRangeHost]"); // FG5-RND-03：靶场（30068，暂停菜单之下：从靶场“?”打开的图鉴盖在它上面）。
            Create<CalendarPanelUIToolkit>("[CalendarHost]"); // FG7-ENV-01：日历（FGU-26，30061，HUD 之上、防御总览与暂停菜单之下）。
            Create<DefenseOverviewPanelUIToolkit>("[DefenseOverviewHost]"); // FG6-DEF-06：防御总览（30062，炮塔面板 30063 / 防御面板 30064 之下：从总览点开的面板盖在它上面）。
            Create<TurretPanelUIToolkit>("[TurretPanelHost]");
            Create<DefensePanelUIToolkit>("[DefensePanelHost]"); // FG6-DEF-02：护盾 / 陷阱 / 屏障面板（30064，炮塔面板之上、暂停菜单之下：“?”打开的图鉴盖在它上面）。 // FG6-DEF-01：炮塔（30063，建筑面板 30042 之上、暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<OutpostOverviewPanelUIToolkit>("[OutpostOverviewHost]"); // FG8-OUT-01：前哨站总览（30059，投送站 30058 之上、日历 30061 与暂停菜单之下：“?”打开的图鉴、“派驻机器”打开的名册盖在它上面）。
            Create<DropStationPanelUIToolkit>("[DropStationHost]"); // FG8-DROP-01：投送站（30058，战略地图 30050 / 地点提示 30052 之上、日历与暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<CargoPanelUIToolkit>("[CargoPanelHost]"); // FG8-LOOT-03：货舱（30083，暂停菜单之上——从暂停菜单“货舱”打开，关掉回到暂停菜单；“?”打开的图鉴、“自动拾取设置…”回到暂停菜单前先关掉本面板）。
            Create<LootPickPanelUIToolkit>("[LootPickPanelHost]"); // FG8-LOOT-02：待分拣数据包（30060，投送站 / 前哨站总览之上、日历与暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<HeritageVaultPanelUIToolkit>("[HeritageVaultHost]"); // FG8-EXP-04：核心保管库（30056，建筑面板 30042 之上、投送站 30058 与暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<BlackBoxPanelUIToolkit>("[BlackBoxPanelHost]"); // FG5-RND-06：黑匣子陈列馆 / 纪念墙（30065，情报之下、暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<IntelPanelUIToolkit>("[IntelPanelHost]"); // FG5-RND-05：情报面板（30066，合成台之下、暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<FusionPanelUIToolkit>("[FusionPanelHost]"); // FG5-RND-04：电路合成台 / 配方书（30067，靶场之下、暂停菜单之下：“?”打开的图鉴盖在它上面）。
            Create<ResearchTreePanelUIToolkit>("[ResearchTreeHost]"); // FG5-RND-01：研发树（30069，暂停菜单之下：从研发树“?”打开的图鉴盖在它上面）。
            Create<GuidanceHelpPanelUIToolkit>("[GuidanceHelpHost]"); // FG15-UX-04：引导与帮助（30085，暂停菜单与设置之上；引导卡片盖在它上面）。
            Create<GuidanceCardHudUIToolkit>("[GuidanceCardHost]"); // FG15-UX-04：引导卡片（30195，所有面板与结算 / 演出之上、浮层之下；非阻塞，一次一条、其余排队）。
            Create<PostgamePanelUIToolkit>("[PostgameHost]"); // FG14-SBX-01：坚守记录 / 后日谈说明（30079，暂停菜单的子面板；进入后日谈时自动打开说明）。
            Create<SandboxPanelUIToolkit>("[SandboxHost]"); // FG14-SBX-02：沙盒设置 / 修改记录 / 关键材料换取（30079，暂停菜单与研发树的子面板）。
            Create<EventHistoryPanelUIToolkit>("[EventHistoryHost]"); // FG12-EVT-01：事件历史（30079，与突袭历史同层，都是暂停菜单的子面板）。
            Create<CaravanTradePanelUIToolkit>("[CaravanTradeHost]"); // FG12-EVT-06：流浪商队交易（30079，与事件历史同层；也可从商队通知 / 主视图点商队打开）。
            Create<RaidResultPanelUIToolkit>("[RaidResultHost]"); // FG6-DEF-08：突袭历史与结算（30079，离家报告之上、按键面板之下）。
            Create<AwayReportPanelUIToolkit>("[AwayReportHost]"); // FG4-ECO-09：离家报告（30078，统计 / 反应记录之上、按键面板之下）。
            Create<StatsPanelUIToolkit>("[StatsPanelHost]"); // FG2-FW-04：统计面板（战斗 · 反应伤害归因；FG4-ECO-08 加生产段，30076，暂停菜单之上）。
            Create<ReactionLogPanelUIToolkit>("[ReactionLogHost]"); // FG2-FW-04：反应记录（日志 / 伤害归因 / 反应图鉴，30077，暂停菜单之上）。
            Create<SettingsPanelUIToolkit>("[SettingsHost]"); // FG15-UX-01：设置全集（30079，暂停菜单之上、按键面板 30080 / 难度面板 30081 之下：从设置打开的这两个盖在它上面）。
            Create<KeyBindingsPanelUIToolkit>("[KeyBindingsHost]");
            Create<DifficultyPanelUIToolkit>("[DifficultyHost]"); // FG6-DEF-09：难度与突袭强度（30081，暂停菜单与按键面板之上、新游戏设置之下）。
            Create<NewGamePanelUIToolkit>("[NewGameHost]"); // FG3-GEN-01：新游戏设置（30082，主菜单“新建”选好存档槽后打开）。
            Create<AchievementPanelUIToolkit>("[AchievementHost]"); // FG15-SYS-04：成就（30087，主菜单“成就”与暂停菜单“成就”打开）。
            Create<SavePanelUIToolkit>("[SaveHost]"); // FG15-SYS-01：存档管理 / 云存档冲突（30086，主菜单存档卡“管理”与打开主菜单时的云存档对账）。
            Create<StrategicMapUIToolkit>("[StrategicMapHost]"); // FG3-GEN-01：战略地图（30050，HUD 之上、暂停菜单之下）。
            Create<WorldPlacesHudUIToolkit>("[WorldPlacesHost]"); // FG8-GEN-02：领地名称提示、室内进出过渡、室内入口 / 出口面板（30052，战略地图之上、暂停菜单之下）。
            Create<MinimapHudUIToolkit>("[MinimapHost]"); // FG3-GEN-01：小地图（右下角 HUD，-2 层，不挡面板）。
            Create<ConstructionQueuePanelUIToolkit>("[ConstructionQueueHost]"); // FG3-LOG-02：施工队列（30045，通知之上、字幕之下）。
            Create<BeltPortPanelUIToolkit>("[BeltPortHost]"); // FG3-LOG-03：建筑端口面板（30046，施工队列之上、字幕之下）。
            Create<BeltNodePanelUIToolkit>("[BeltNodeHost]"); // FG3-LOG-04：物流节点面板（分流器 / 合流器 / 地下传送带，30047，端口面板之上、字幕之下）。
            Create<PipePanelUIToolkit>("[PipePanelHost]"); // FG3-LOG-05：管线面板（网络读数、储罐、阀门、冲洗，30048，节点面板之上、字幕之下）。
            Create<PowerPanelUIToolkit>("[PowerPanelHost]"); // FG3-LOG-06：电网面板（每个电网的曲线、优先级、关停，30049，管线面板之上、字幕之下）。
            Create<LayoutLibraryPanelUIToolkit>("[LayoutLibraryHost]"); // FG3-LOG-07：布局库（30044，通知之上、施工队列之下；跨存档）。
            Create<OverlayHudUIToolkit>("[OverlayHudHost]"); // FG3-LOG-08：叠加层停靠条 / 选择器（FGU-12）/ 世界标签（HUD 4）。
            Create<DiagnosisPanelUIToolkit>("[DiagnosisPanelHost]"); // FG3-LOG-08：“为什么不工作”（30043，非模态停靠左侧）。
            Create<ProductionPanelUIToolkit>("[ProductionPanelHost]"); // FG4-ECO-02：生产建筑通用面板（状态与原因、配方、进度、缓存，30042，通知之上、诊断面板之下）。
            Create<SceneLoadingScreenUIToolkit>("[SceneLoadingScreenHost]"); // 正式开局与切区异步加载进度屏（30250，常驻预热，盖住全部游戏与演出层）。
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            Create<UiKitGalleryUIToolkit>("[UiKitGalleryHost]");
#endif
#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
            Create<GM.GmConsoleUIToolkit>("[GmConsoleHost]");
#endif
        }

        /// <summary>离开游戏世界（回主菜单）时统一收起世界里的界面基础件并清空 Esc 栈。
        /// 由 <c>GameRoot.EndRun</c>（唯一回菜单出口）调用；主菜单自己的按键面板在回菜单之后才会再打开，不受影响。</summary>
        public static void CloseWorldUi()
        {
            // FG8-DROP-01：先清掉战略地图的选点状态（不执行取消回调），否则后面关地图时取消回调会把投送站面板重新打开。
            StrategicMapUIToolkit.ClearPick();
            if (UiDragDrop.IsDragging)
            {
                UiDragDrop.Cancel();
            }
            UiContextMenu.Close();
            UiTooltip.Hide();
            UiConfirmDialog.DiscardAll();
            KeyBindingsPanelUIToolkit.Close();
            MechanicCodexPanelUIToolkit.Close();
            GuidanceHelpPanelUIToolkit.Close(); // FG15-UX-04
            GameLogic.Core.GuidanceQueue.SkipAll(); // FG15-UX-04：离开世界清掉排队与当前卡（都已记为看过，可在“引导与帮助”重看），不带到主菜单 / 下一局。
            FirmwareLibraryPanelUIToolkit.Close();
            ReactionLogPanelUIToolkit.Close();
            EventHistoryPanelUIToolkit.Close();
            CaravanTradePanelUIToolkit.Close();
            StatsPanelUIToolkit.Close();
            ItemsPanelUIToolkit.Close();
            RulesPanelUIToolkit.Close();
            RosterPanelUIToolkit.Close();
            AwayReportPanelUIToolkit.Close();
            RaidResultPanelUIToolkit.Close(); // FG6-DEF-08
            DifficultyPanelUIToolkit.Close(); // FG6-DEF-09
            ResearchTreePanelUIToolkit.Close();
            TestRangePanelUIToolkit.Close();
            TurretPanelUIToolkit.Close();
            DefensePanelUIToolkit.Close();
            DefenseOverviewPanelUIToolkit.Close();
            CalendarPanelUIToolkit.Close(); // FG7-ENV-01
            GameLogic.Campaign.Defense.RaidSpectateService.ResetSession(); // FG6-DEF-06：离开世界时结束观战（不恢复速度：统一时钟随会话重置）
            FusionPanelUIToolkit.Close();
            IntelPanelUIToolkit.Close();
            BlackBoxPanelUIToolkit.Close();
            HeritageVaultPanelUIToolkit.Close(); // FG8-EXP-04
            LootPickPanelUIToolkit.Close(); // FG8-LOOT-02
            CargoPanelUIToolkit.Close(); // FG8-LOOT-03
            DropStationPanelUIToolkit.Close();
            OutpostOverviewPanelUIToolkit.Close(); // FG8-OUT-01
            ConstructionQueuePanelUIToolkit.Close();
            BeltPortPanelUIToolkit.Close();
            BeltNodePanelUIToolkit.Close();
            PipePanelUIToolkit.Close();
            PowerPanelUIToolkit.Close();
            LayoutLibraryPanelUIToolkit.Close();
            DiagnosisPanelUIToolkit.Close();
            ProductionPanelUIToolkit.Close();
            OverlayHudUIToolkit.CloseSelector();
            StrategicMapUIToolkit.Close();
            WorldPlacesHudUIToolkit.Instance?.SetPanel(null, false); // FG8-GEN-02
            NewGamePanelUIToolkit.Close();
            SavePanelUIToolkit.Close();
            GameLogic.Campaign.Feedback.ReactionPopups.Clear();
            GameLogic.Campaign.Feedback.CameraNudge.Reset();
            SignalCore.SignalCoreHudUIToolkit.Close();
            UiKitGalleryUIToolkit.Close();
#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
            GM.GmConsoleUIToolkit.Close();
#endif
            NotificationHudUIToolkit.CloseCenter();
            PauseMenuUIToolkit.CloseForExit();
            if (!Stage.WorldLoadingPipeline.IsLoading)
            {
                SceneLoadingScreenUIToolkit.HideImmediate();
            }
            UiEscapeStack.Clear();
        }

        /// <summary>FG15-SYS-03（FG-GAP-012）：配置表损坏时只挂最上层浮层（确认框），不挂会读表的 HUD / 面板。之后不能再 <see cref="Mount"/>（进程会退出）。返回新宿主（已经挂过 = null）。</summary>
        public static GameObject MountOverlayOnly()
        {
            if (_mounted || UiKitOverlayUIToolkit.Instance != null)
            {
                return null;
            }
            _mounted = true;
            return Create<UiKitOverlayUIToolkit>("[UiKitOverlayHost]");
        }

        /// <summary>自检专用（编辑模式走 <see cref="MountOverlayOnly"/> 真实路径前后）：改写“已挂载”标记，返回原值。</summary>
        public static bool SetMountedForTests(bool mounted)
        {
            bool was = _mounted;
            _mounted = mounted;
            return was;
        }

        /// <summary>自检专用：预热加载全部已挂载的懒加载 <see cref="UiKitPanelHost"/>（供需要扫描全量视觉树的测试调用）。</summary>
        public static async UniTask WarmupAllPanelsForTestsAsync()
        {
            for (int i = RegisteredHosts.Count - 1; i >= 0; i--)
            {
                if (RegisteredHosts[i] == null)
                {
                    RegisteredHosts.RemoveAt(i);
                }
            }
            for (int i = 0; i < RegisteredHosts.Count; i++)
            {
                UiKitPanelHost host = RegisteredHosts[i];
                if (host != null && !host.IsReady)
                {
                    await host.EnsureLoadedAsync();
                }
            }
        }

        /// <summary>自检专用：同步尝试预热加载全部已挂载的 <see cref="UiKitPanelHost"/>。</summary>
        public static void WarmupAllPanelsForTests()
        {
            for (int i = RegisteredHosts.Count - 1; i >= 0; i--)
            {
                if (RegisteredHosts[i] == null)
                {
                    RegisteredHosts.RemoveAt(i);
                }
            }
            for (int i = 0; i < RegisteredHosts.Count; i++)
            {
                UiKitPanelHost host = RegisteredHosts[i];
                if (host != null && !host.IsReady)
                {
                    host.EnsureLoaded();
                }
            }
        }

        private static GameObject Create<T>(string name) where T : Component
        {
            var go = new GameObject(name);
            if (Application.isPlaying)
            {
                Object.DontDestroyOnLoad(go); // 编辑模式（自检）下不能调，否则抛异常
            }
            T component = go.AddComponent<T>();
            if (component is UiKitPanelHost host)
            {
                RegisteredHosts.Add(host);
            }
            return go;
        }
    }
}
