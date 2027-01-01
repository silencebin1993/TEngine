#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Collections.Generic;
using BinGames.TerrainVisual.GenV6;
using GameConfig.fg;
using GameLogic.Campaign;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Core;
using GameLogic.GM;
using GameLogic.Localization;
using GameLogic.Narrative;
using GameLogic.Stage;
using GameLogic.UI.Common;
using GameLogic.UI.Kit;
using GameLogic.View;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.GM
{
    /// <summary>
    /// 全流程无门槛体验控制台（UI Toolkit，非模态可拖拽/左右停靠，Order = 30095）。
    /// - 仅在 Editor / Development Build / BINGAMES_GM_ENABLED 下挂载；
    /// - 右上角低调常驻胶囊「体验工具 [F12]」或按 F12 / Ctrl+Shift+G 随时展开收起；
    /// - 严禁调用 InputRouter.PushModal，保证开着控制台也能正常框选指挥、放置建筑与转动镜头；
    /// - 全部 8 个中文分区页签直连 GmCommands / GmSessionService 真实系统入口。
    /// </summary>
    public sealed class GmConsoleUIToolkit : UiKitPanelHost
    {
        public const int Order = 30095;
        private const int TabCount = 8;

        public static GmConsoleUIToolkit Instance { get; private set; }
        public static bool IsOpen { get; private set; }
        private static bool _pendingOpen;

        /// <summary>自检覆盖：编辑模式下未载入世界时也允许展示与驱动控制台。</summary>
        public static bool InWorldOverrideForTests;

        protected override string UxmlLocation => "GmConsolePanel";
        protected override int SortingOrder => Order;
        protected override bool LazyLoad => false; // 常驻极简右上角胶囊入口，进世界即可见

        private VisualElement _root;
        private Button _capsule;
        private VisualElement _window;
        private VisualElement _header;
        private Label _statusBadge;
        private Label _feedback;
        private readonly Button[] _tabButtons = new Button[TabCount];
        private readonly VisualElement[] _pages = new VisualElement[TabCount];
        private int _activeTab;
        private int _lastRevision = -1;
        private bool _builtPages;

        // 动态状态开关按钮引用（用于高亮当前开关状态）
        private Button _btnProtectSave;
        private Button _btnRestoreBackup;
        private Button _btnGodMode;
        private Button _btnFreeCreative;
        private Button _btnZeroCd;
        private Button _btnInfPower;
        private Button _btnAllSlots;
        private Button _btnBypassUplink;
        private Button _btnWhitebox;
        private Button _btnGrass;
        private Button _btnWater;
        private Button _btnEcoProps;
        private Button _btnWind;
        private Button _btnRoofs;
        private Toggle _chkBringMachine;
        private Toggle _chkImmediateRaid;
        private Slider _timeSlider;
        private Label _timeLabel;

        // 数据驱动下拉框与映射表
        private DropdownField _ddPhase;
        private DropdownField _ddQuest;
        private readonly List<string> _questIds = new List<string>();
        private DropdownField _ddNarrative;
        private readonly List<string> _narrativeIds = new List<string>();
        private DropdownField _ddItem;
        private readonly List<string> _itemIds = new List<string>();
        private DropdownField _ddBranch;
        private readonly List<string> _branchIds = new List<string>();
        private DropdownField _ddChassis;
        private readonly List<string> _chassisIds = new List<string>();
        private DropdownField _ddFirmware;
        private readonly List<string> _firmwareIds = new List<string>();
        private DropdownField _ddBuilding;
        private readonly List<string> _buildingIds = new List<string>();
        private DropdownField _ddEnemy;
        private readonly List<string> _enemyIds = new List<string>();
        private DropdownField _ddRaidFaction;
        private readonly List<string> _raidFactionIds = new List<string> { "silent", "foundry", "clarity", "overclock", "fleet" };
        private DropdownField _ddRaidLevel;
        private DropdownField _ddBoss;
        private readonly List<string> _bossIds = new List<string> { "foundry_core", "silent_mind", "baptism_tower", "ember_host", "flagship" };

        private bool _catalogsPopulated;

        public bool PanelVisible => _window != null && !_window.ClassListContains("uk-hidden");
        public bool CapsuleVisible => _capsule != null && !_capsule.ClassListContains("uk-hidden");
        public int ActiveTabIndex => _activeTab;
        public string FeedbackText => _feedback?.text ?? string.Empty;

        private void Awake()
        {
            Instance = this;
        }

        protected override void OnDestroy()
        {
            if (IsOpen && Instance == this)
            {
                SetOpen(false);
            }
            if (Instance == this)
            {
                Instance = null;
            }
            base.OnDestroy();
        }

        public static void Toggle()
        {
            if (IsOpen)
            {
                Close();
            }
            else
            {
                Open();
            }
        }

        public static void Open()
        {
            if (Instance == null || Instance._window == null)
            {
                _pendingOpen = true;
                Instance?.EnsureLoaded();
                return;
            }
            Instance.SetOpen(true);
        }

        public static void Close()
        {
            _pendingOpen = false;
            if (Instance != null && IsOpen)
            {
                Instance.SetOpen(false);
            }
        }

        protected override void OnReady(VisualElement root)
        {
            BindView(root);
            if (_pendingOpen)
            {
                _pendingOpen = false;
                SetOpen(true);
            }
        }

        public void BindView(VisualElement root)
        {
            Instance = this;
            _root = root.Q<VisualElement>("GmConsoleRoot");
            _capsule = root.Q<Button>("GmToggleCapsule");
            _window = root.Q<VisualElement>("GmWindow");
            _header = root.Q<VisualElement>("GmHeader");
            _statusBadge = root.Q<Label>("GmStatusBadge");
            _feedback = root.Q<Label>("GmFeedback");

            if (_capsule != null)
            {
                _capsule.clicked += Toggle;
            }
            Button dockLeft = root.Q<Button>("GmDockLeftBtn");
            if (dockLeft != null)
            {
                dockLeft.clicked += () => Dock(left: true);
            }
            Button dockRight = root.Q<Button>("GmDockRightBtn");
            if (dockRight != null)
            {
                dockRight.clicked += () => Dock(left: false);
            }
            Button closeBtn = root.Q<Button>("GmCloseBtn");
            if (closeBtn != null)
            {
                closeBtn.clicked += () => SetOpen(false);
            }

            for (int i = 0; i < TabCount; i++)
            {
                int idx = i;
                _tabButtons[i] = root.Q<Button>("GmTab" + i);
                _pages[i] = root.Q<VisualElement>("GmPage" + i);
                if (_tabButtons[i] != null)
                {
                    _tabButtons[i].clicked += () => SwitchTab(idx);
                }
            }

            if (Document != null && _window != null)
            {
                UiWindowFocus.Attach(Document, _window, _header, "gm_console_pos");
            }

            if (!_builtPages)
            {
                _builtPages = true;
                BuildPage0_General(_pages[0]);
                BuildPage1_Flow(_pages[1]);
                BuildPage2_Economy(_pages[2]);
                BuildPage3_Units(_pages[3]);
                BuildPage4_Buildings(_pages[4]);
                BuildPage5_Combat(_pages[5]);
                BuildPage6_Terrain(_pages[6]);
                BuildPage7_UiLauncher(_pages[7]);
            }

            SwitchTab(0);
            RefreshDynamicChoices();
            RefreshStatusUi();
        }

        private void Dock(bool left)
        {
            if (_window == null)
            {
                return;
            }
            _window.style.left = StyleKeyword.Null;
            _window.style.right = StyleKeyword.Null;
            _window.style.top = StyleKeyword.Null;
            _window.style.bottom = StyleKeyword.Null;
            _window.EnableInClassList("gm-dock-left", left);
            _window.EnableInClassList("gm-dock-right", !left);
            GmSessionService.SetFeedback(left ? "体验工具已停靠到画面左侧。" : "体验工具已停靠到画面右侧。");
        }

        public void SwitchTab(int index)
        {
            if (index < 0 || index >= TabCount)
            {
                return;
            }
            _activeTab = index;
            for (int i = 0; i < TabCount; i++)
            {
                _tabButtons[i]?.EnableInClassList("gm-tab-active", i == index);
                _pages[i]?.EnableInClassList("uk-hidden", i != index);
            }
            if (!_catalogsPopulated)
            {
                RefreshDynamicChoices();
            }
        }

        public void SetOpen(bool open)
        {
            if (_window == null || open == IsOpen)
            {
                return;
            }
            IsOpen = open;
            _window.EnableInClassList("uk-hidden", !open);
            _capsule?.EnableInClassList("gm-capsule-active", open);
            if (open)
            {
                if (!_catalogsPopulated)
                {
                    RefreshDynamicChoices();
                }
                if (Document != null)
                {
                    Document.sortingOrder = Order;
                }
                RefreshStatusUi();
            }
        }

        private void Update()
        {
            bool inWorld = InWorldOverrideForTests || (CampaignSession.Current != null && GameRoot.AnyRegionActive);
            if (_capsule != null)
            {
                _capsule.EnableInClassList("uk-hidden", !inWorld);
            }
            if (!inWorld)
            {
                if (IsOpen)
                {
                    SetOpen(false);
                }
                return;
            }

            GmSessionService.TickRuntimeOverrides(CampaignSession.Current);

            if (IsOpen && _lastRevision != GmSessionService.Revision)
            {
                RefreshStatusUi();
            }
        }

        private void RefreshStatusUi()
        {
            _lastRevision = GmSessionService.Revision;
            if (_statusBadge != null)
            {
                string protect = GmSessionService.ProtectSave ? "存档保护中" : "允许覆写原档";
                string dirty = GmSessionService.DirtyThisSession ? " · 已魔改(禁成就)" : " · 未修改";
                _statusBadge.text = protect + dirty;
                _statusBadge.EnableInClassList("gm-badge-warn", !GmSessionService.ProtectSave || GmSessionService.DirtyThisSession);
            }
            if (_feedback != null)
            {
                _feedback.text = GmSessionService.LastFeedback;
            }
            SetToggleStyle(_btnProtectSave, GmSessionService.ProtectSave, "存档保护：已开启", "存档保护：已关闭");
            if (_btnRestoreBackup != null)
            {
                _btnRestoreBackup.SetEnabled(GmSessionService.HasBackup());
            }
            SetToggleStyle(_btnGodMode, GmSessionService.PlayerGodMode, "己方全体无敌：开", "己方全体无敌：关");
            SetToggleStyle(_btnFreeCreative, GmSessionService.FreeCreativeOverride, "免费建造无限料：开", "免费建造无限料：关");
            SetToggleStyle(_btnZeroCd, GmSessionService.ZeroCooldown, "武器与信号零冷却：开", "武器与信号零冷却：关");
            SetToggleStyle(_btnInfPower, GmSessionService.InfinitePower, "基地无限电力：开", "基地无限电力：关");
            SetToggleStyle(_btnAllSlots, GmSessionService.UnlockAllSignalSlots, "信号核 5 槽全开：开", "信号核 5 槽全开：关");
            SetToggleStyle(_btnBypassUplink, GmSessionService.BypassUplinkLimits, "无视限制强接入：开", "无视限制强接入：关");
            SetToggleStyle(_btnWhitebox, GmSessionService.WhiteboxTerrain, "地形白盒对比：开", "地形白盒对比：关");
            SetToggleStyle(_btnGrass, GmSessionService.GrassVisible, "草海：显示", "草海：隐藏");
            SetToggleStyle(_btnWater, GmSessionService.WaterInteractVisible, "浅水波：显示", "浅水波：隐藏");
            SetToggleStyle(_btnEcoProps, GmSessionService.EcoPropsVisible, "树木岩石：显示", "树木岩石：隐藏");
            SetToggleStyle(_btnWind, GmSessionService.WindFxVisible, "风沙粒子：显示", "风沙粒子：隐藏");
            SetToggleStyle(_btnRoofs, GmSessionService.RoofsVisible, "建筑顶棚：显示", "建筑顶棚：隐藏");
        }

        private static void SetToggleStyle(Button btn, bool on, string onText, string offText)
        {
            if (btn == null)
            {
                return;
            }
            btn.text = on ? onText : offText;
            btn.EnableInClassList("gm-toggle-on", on);
        }

        // ── 动态刷新配置表下拉框（全走 DropdownChoices.Apply，零硬编码编造）──────

        public void RefreshDynamicChoices()
        {
            if (_ddPhase != null)
            {
                var phaseNames = new List<string>();
                foreach (CampaignPhase p in Enum.GetValues(typeof(CampaignPhase)))
                {
                    phaseNames.Add(GmCommands.DescribeCampaignPhase(p));
                }
                DropdownChoices.Apply(_ddPhase, phaseNames, "无阶段");
            }

            if (_ddQuest != null)
            {
                _questIds.Clear();
                var choices = new List<string>();
                foreach (Quest q in QuestCatalog.Rows)
                {
                    if (q != null && !string.IsNullOrEmpty(q.Id))
                    {
                        _questIds.Add(q.Id);
                        choices.Add($"[{QuestCatalog.CategoryName(q.Category)}] {QuestCatalog.Title(q)}");
                    }
                }
                DropdownChoices.Apply(_ddQuest, choices, "配置表未就绪");
            }

            if (_ddNarrative != null)
            {
                _narrativeIds.Clear();
                var choices = new List<string>();
                foreach (NarrativeEntryDef def in NarrativeCatalog.All)
                {
                    if (def != null && !string.IsNullOrEmpty(def.Id))
                    {
                        _narrativeIds.Add(def.Id);
                        string tag = def.IsCutscene ? "过场演出" : NarrativeService.SourceName(def.Source);
                        choices.Add($"第{def.Act}幕 · {tag} · {NarrativeService.TitleOf(def)}");
                    }
                }
                DropdownChoices.Apply(_ddNarrative, choices, "无剧情条目");
            }

            if (_ddItem != null)
            {
                _itemIds.Clear();
                var choices = new List<string>();
                foreach (ItemDef def in ItemCatalog.Items)
                {
                    if (def != null && HomeInventory.IsStorable(def))
                    {
                        _itemIds.Add(def.Id);
                        choices.Add(def.Name);
                    }
                }
                DropdownChoices.Apply(_ddItem, choices, "无库存物品");
            }

            if (_ddBranch != null)
            {
                _branchIds.Clear();
                var choices = new List<string>();
                foreach (ResearchBranchDef b in ResearchCatalog.Branches)
                {
                    if (b != null)
                    {
                        _branchIds.Add(b.Id);
                        choices.Add(b.Name);
                    }
                }
                DropdownChoices.Apply(_ddBranch, choices, "无研发分支");
            }

            if (_ddChassis != null)
            {
                _chassisIds.Clear();
                var choices = new List<string>();
                var table = ConfigSystem.Instance.Tables?.TbChassis;
                if (table != null)
                {
                    foreach (Chassis row in table.DataList)
                    {
                        if (row != null && !string.IsNullOrEmpty(row.Id))
                        {
                            _chassisIds.Add(row.Id);
                            choices.Add(GameText.Get(row.NameKey));
                        }
                    }
                }
                DropdownChoices.Apply(_ddChassis, choices, "无底盘配置");
            }

            if (_ddFirmware != null)
            {
                _firmwareIds.Clear();
                var choices = new List<string>();
                foreach (GameConfig.fg.FirmwareKind row in FirmwareKinds.Rows)
                {
                    if (row != null && !string.IsNullOrEmpty(row.Id))
                    {
                        _firmwareIds.Add(row.Id);
                        string kind = FirmwareKinds.IsCore(row.Id) ? "核心" : FirmwareKinds.IsMixed(row.Id) ? "熔合" : "常规";
                        choices.Add($"[{kind}] {FirmwareKinds.DisplayName(row.Id)}");
                    }
                }
                DropdownChoices.Apply(_ddFirmware, choices, "无固件配置");
            }

            if (_ddBuilding != null)
            {
                _buildingIds.Clear();
                var choices = new List<string>();
                foreach (BuildEntry e in BuildCatalog.All)
                {
                    if (e != null && !e.IsTool)
                    {
                        _buildingIds.Add(e.Id);
                        choices.Add(e.Name);
                    }
                }
                DropdownChoices.Apply(_ddBuilding, choices, "无可建建筑");
            }

            if (_ddEnemy != null)
            {
                _enemyIds.Clear();
                var choices = new List<string>();
                foreach (MechEnemy row in EnemyDefs.Rows)
                {
                    if (row != null && !string.IsNullOrEmpty(row.Id))
                    {
                        _enemyIds.Add(row.Id);
                        choices.Add($"[{row.Faction}] {EnemyDefs.NameOf(row.Id)}");
                    }
                }
                DropdownChoices.Apply(_ddEnemy, choices, "无敌人配置");
            }

            if (_ddRaidFaction != null)
            {
                DropdownChoices.Apply(_ddRaidFaction, new List<string> { "静默阵营", "铸造阵营", "澄净阵营", "超频阵营", "白潮舰队" }, "无阵营");
            }

            if (_ddRaidLevel != null)
            {
                DropdownChoices.Apply(_ddRaidLevel, new List<string> { "1 级（小规模）", "2 级（标准）", "3 级（重装）", "4 级（决战规模）" }, "1 级");
            }

            if (_ddBoss != null)
            {
                DropdownChoices.Apply(_ddBoss, new List<string>
                {
                    "铸造前哨主核心（铸造前哨）",
                    "寂听主脑（地下中继大厅）",
                    "澄净洗礼塔（沉淀湖）",
                    "超频余烬主机（数据中心）",
                    "先遣旗舰「归乡号」（白潮终局）",
                }, "无首领");
            }

            _catalogsPopulated = _chassisIds.Count > 0 || _itemIds.Count > 0;
        }

        // ── 8 大页签构建器 ────────────────────────────────────────────────────────

        private void BuildPage0_General(VisualElement page)
        {
            VisualElement secSave = AddSection(page, "存档安全与一键还原");
            VisualElement r0 = AddRow(secSave);
            _btnProtectSave = AddButton(r0, "存档保护：已开启", () => GmSessionService.SetProtectSave(!GmSessionService.ProtectSave));
            _btnRestoreBackup = AddButton(r0, "恢复开工具前原档", () => GmSessionService.TryRestoreBackup(out _), "gm-btn-warn");
            AddNote(secSave, "说明：首次修改会自动热备原档；动用体验工具后本局自动停用成就解锁，绝不破坏正式进度。");

            VisualElement secCore = AddSection(page, "无门槛核心体验开关");
            VisualElement r1 = AddRow(secCore);
            _btnGodMode = AddButton(r1, "己方全体无敌：关", () => GmSessionService.SetPlayerGodMode(!GmSessionService.PlayerGodMode));
            _btnFreeCreative = AddButton(r1, "免费建造无限料：关", () => GmSessionService.SetFreeCreative(!GmSessionService.FreeCreativeOverride));

            VisualElement r2 = AddRow(secCore);
            _btnZeroCd = AddButton(r2, "武器与信号零冷却：关", () => GmSessionService.SetZeroCooldown(!GmSessionService.ZeroCooldown));
            _btnInfPower = AddButton(r2, "基地无限电力：关", () => GmSessionService.SetInfinitePower(!GmSessionService.InfinitePower));

            VisualElement r3 = AddRow(secCore);
            _btnAllSlots = AddButton(r3, "信号核 5 槽全开：关", () => GmSessionService.SetUnlockAllSignalSlots(!GmSessionService.UnlockAllSignalSlots));
            _btnBypassUplink = AddButton(r3, "无视限制强接入：关", () => GmSessionService.SetBypassUplinkLimits(!GmSessionService.BypassUplinkLimits));

            VisualElement secMacro = AddSection(page, "一键全通与即时恢复");
            VisualElement r4 = AddRow(secMacro);
            AddButton(r4, "一键解锁全部内容与科技", () => GmCommands.UnlockEverythingAllInOne(), "mw-btn-primary");
            AddButton(r4, "全员满血满电 & 建筑全修", () => GmCommands.HealAllMachinesAndBuildings());

            VisualElement r5 = AddRow(secMacro);
            AddButton(r5, "瞬间完工全部在建虚影", () => GmCommands.CompleteAllPendingConstruction());
            AddButton(r5, "驱散全地球战争迷雾", () => GmCommands.RevealAllFogOfWar());

            VisualElement secTime = AddSection(page, "游戏时间流速与快进");
            VisualElement r6 = AddRow(secTime);
            AddButton(r6, "暂停/继续", () => { GameRoot.ToggleWorldPause(); GmSessionService.SetFeedback(GameRoot.IsWorldPaused ? "已暂停世界时间。" : "已恢复世界运行。"); });
            AddButton(r6, "0.5 倍速", () => SetSpeedFeedback(0.5f));
            AddButton(r6, "1 倍速", () => SetSpeedFeedback(1f));
            AddButton(r6, "3 倍速", () => SetSpeedFeedback(3f));
            AddButton(r6, "5 倍速", () => SetSpeedFeedback(5f));
            AddButton(r6, "10 倍速", () => SetSpeedFeedback(10f));

            VisualElement r7 = AddRow(secTime);
            AddButton(r7, "快进 +1 游戏小时", () => GmCommands.AdvanceGameHours(1.0));
            AddButton(r7, "快进 +6 游戏小时", () => GmCommands.AdvanceGameHours(6.0));
            AddButton(r7, "快进 +1 游戏日", () => GmCommands.AdvanceGameHours(24.0));
        }

        private static void SetSpeedFeedback(float speed)
        {
            GameClock.SetPaused(false);
            GameClock.SetSpeed(speed);
            GmSessionService.SetFeedback($"已切换游戏流速为 {GameClock.Speed:0.#} 倍速。");
        }

        private void BuildPage1_Flow(VisualElement page)
        {
            VisualElement secAct = AddSection(page, "战役幕数、宏观阶段与地点切换");
            VisualElement r0 = AddRow(secAct);
            AddButton(r0, "切至第 1 幕", () => GmCommands.SetAct(1));
            AddButton(r0, "切至第 2 幕", () => GmCommands.SetAct(2));
            AddButton(r0, "切至第 3 幕", () => GmCommands.SetAct(3));
            AddButton(r0, "开放全部领地", () => GmCommands.UnlockAllRegionsAndTerritories());

            VisualElement r1 = AddRow(secAct);
            _ddPhase = AddDropdown(r1, "宏观阶段");
            AddFixedButton(r1, "切换阶段", () =>
            {
                int idx = Math.Max(0, _ddPhase.index);
                var vals = (CampaignPhase[])Enum.GetValues(typeof(CampaignPhase));
                if (idx < vals.Length) GmCommands.SetCampaignPhase(vals[idx]);
            });

            VisualElement gridSites = AddWrapGrid(secAct);
            AddGridButton(gridSites, "回到归还谷地", () => GmCommands.EnterSite(HomeValleyLayout.RegionId));
            AddGridButton(gridSites, "进入破碎都市", () => GmCommands.EnterSite(FracturedCityLayout.RegionId));
            AddGridButton(gridSites, "进入铸造前哨", () => GmCommands.EnterSite(FoundryOutpostLayout.RegionId));
            AddGridButton(gridSites, "进入地下中继大厅", () => GmCommands.EnterSite("relay_hall"));
            AddGridButton(gridSites, "进入数据中心", () => GmCommands.EnterSite("data_center"));

            VisualElement secQuest = AddSection(page, "主线 / 引导 / 支线任务控制");
            VisualElement r2 = AddRow(secQuest);
            _ddQuest = AddDropdown(r2, "选择任务");
            VisualElement r3 = AddRow(secQuest);
            AddButton(r3, "激活该任务", () => { if (TrySelectedId(_ddQuest, _questIds, out string id)) GmCommands.SetQuestState(id, ObjectiveState.Active); });
            AddButton(r3, "立即完成该任务", () => { if (TrySelectedId(_ddQuest, _questIds, out string id)) GmCommands.SetQuestState(id, ObjectiveState.Completed); });
            AddButton(r3, "完成全部进行中", () => GmCommands.CompleteAllActiveQuests());

            VisualElement secEnd = AddSection(page, "返航巨构与终局全流程直达");
            VisualElement r4 = AddRow(secEnd);
            AddButton(r4, "补建返航工地", () => GmCommands.EnsureMegastructureSiteBuilt(out _));
            AddButton(r4, "巨构推进 1 阶段", () => GmCommands.AdvanceMegastructureStage(false));
            AddButton(r4, "巨构 5 阶段全成", () => GmCommands.AdvanceMegastructureStage(true));

            VisualElement gridEnd = AddWrapGrid(secEnd);
            AddGridButton(gridEnd, "点亮信标 · 揭示", () => GmCommands.TriggerRevealEndgame());
            AddGridButton(gridEnd, "发动轨道清洗波", () => GmCommands.TriggerPurgeWaves(false));
            AddGridButton(gridEnd, "结算全部清洗波", () => GmCommands.TriggerPurgeWaves(true));
            AddGridButton(gridEnd, "白潮滩头着陆", () => GmCommands.TriggerBeachhead(false));
            AddGridButton(gridEnd, "切断白潮滩头", () => GmCommands.TriggerBeachhead(true));
            AddGridButton(gridEnd, "开打先遣旗舰", () => GmCommands.TriggerFlagship(1, false));
            AddGridButton(gridEnd, "击败旗舰看结局", () => GmCommands.TriggerFlagship(4, true));
            AddGridButton(gridEnd, "打开结局结算页", () => GmCommands.TriggerEndingSettlement());
            AddGridButton(gridEnd, "直接进后日谈", () => GmCommands.EnterPostgameMode());
            AddGridButton(gridEnd, "经典信标胜利页", () => GmCommands.TriggerDemoBeaconVictory());
            AddGridButton(gridEnd, "体验核心被毁失败", () => GmCommands.TriggerCoreDestroyedFailure(), "gm-btn-warn");

            VisualElement secNar = AddSection(page, "全部 55 条剧情资料与过场演出");
            VisualElement r5 = AddRow(secNar);
            _ddNarrative = AddDropdown(r5, "剧情条目");
            AddFixedButton(r5, "立即播放", () => { if (TrySelectedId(_ddNarrative, _narrativeIds, out string id)) GmCommands.PlayNarrativeCutscene(id); });
            VisualElement r6 = AddRow(secNar);
            AddButton(r6, "一键解锁全部资料库与演出", () => GmCommands.UnlockAllNarrativeEntries());
        }

        private void BuildPage2_Economy(VisualElement page)
        {
            VisualElement secRes = AddSection(page, "核心货币、研究点与信号暴露");
            VisualElement r0 = AddRow(secRes);
            AddButton(r0, "废料 +1000", () => GmCommands.AddScrap(1000));
            AddButton(r0, "废料 +10000", () => GmCommands.AddScrap(10000));
            AddButton(r0, "技术数据 +500", () => GmCommands.AddTechData(500));
            AddButton(r0, "研究点 +500", () => GmCommands.AddResearchPoints(500));

            VisualElement r1 = AddRow(secRes);
            AddButton(r1, "暴露度清零 (0)", () => GmCommands.SetSignalExposure(0f));
            AddButton(r1, "暴露度设 30", () => GmCommands.SetSignalExposure(30f));
            AddButton(r1, "暴露度设 60", () => GmCommands.SetSignalExposure(60f));
            AddButton(r1, "暴露度拉满 (100)", () => GmCommands.SetSignalExposure(100f));

            VisualElement secItem = AddSection(page, "全部物资与主线关键材料");
            VisualElement r2 = AddRow(secItem);
            _ddItem = AddDropdown(r2, "选择物品");
            AddFixedButton(r2, "发放 +100", () => { if (TrySelectedId(_ddItem, _itemIds, out string id)) GmCommands.AddItem(id, 100); });
            VisualElement r3 = AddRow(secItem);
            AddButton(r3, "全部固体物资各 +200", () => GmCommands.FillAllSolidItems(200));
            AddButton(r3, "发放全部 5 件关键材料与蓝图", () => GmCommands.GrantAllKeyMaterials(), "mw-btn-primary");

            VisualElement secTech = AddSection(page, "科技树、熔合配方、遗产与归还净化");
            VisualElement r4 = AddRow(secTech);
            _ddBranch = AddDropdown(r4, "研发分支");
            AddFixedButton(r4, "解锁此分支", () => { if (TrySelectedId(_ddBranch, _branchIds, out string id)) GmCommands.UnlockResearchBranch(id); });
            VisualElement r5 = AddRow(secTech);
            AddButton(r5, "一键解锁全科技树 (62项)", () => GmCommands.UnlockAllResearch());
            AddButton(r5, "全熔合配方 + 反应图鉴 + 4靶", () => GmCommands.UnlockAllFusionAndReactionsAndRange());

            VisualElement r6 = AddRow(secTech);
            AddButton(r6, "一键收藏全部人类遗产", () => GmCommands.GrantAllHeritage());
            AddButton(r6, "发 1 个铸造三选一数据包", () => GmCommands.SpawnLootPickPacket("foundry"));
            AddButton(r6, "净化镜头周边 60 格", () => GmCommands.PurifyAroundFocus(60));
        }

        private void BuildPage3_Units(VisualElement page)
        {
            VisualElement secSpawn = AddSection(page, "刷出全部 8 种底盘机体（真实 3D 模型与操作）");
            VisualElement r0 = AddRow(secSpawn);
            _ddChassis = AddDropdown(r0, "选择底盘");
            AddFixedButton(r0, "原地刷 1 台", () => { if (TrySelectedId(_ddChassis, _chassisIds, out string id)) GmCommands.SpawnPlayerMachine(id, null, null); });

            VisualElement r1 = AddRow(secSpawn);
            AddButton(r1, "一键摆齐 7 种可移动底盘编队", () => GmCommands.SpawnAllMobileChassisShowcase(), "mw-btn-primary");
            AddButton(r1, "解锁全部 24 种组件与底盘", () => GmCommands.UnlockAllComponentsAndChassis());

            VisualElement secFw = AddSection(page, "100 种固件芯片发放与信号核满配");
            VisualElement r2 = AddRow(secFw);
            _ddFirmware = AddDropdown(r2, "选择固件");
            AddFixedButton(r2, "发 2 枚芯片", () => { if (TrySelectedId(_ddFirmware, _firmwareIds, out string id)) GmCommands.GrantFirmwareChip(id, 2); });

            VisualElement r3 = AddRow(secFw);
            AddButton(r3, "发齐 6 枚核心固件", () => GmCommands.GrantAllCoreFirmwares());
            AddButton(r3, "发静默固件套", () => GmCommands.GrantFactionFirmwares("silent"));
            AddButton(r3, "发铸造固件套", () => GmCommands.GrantFactionFirmwares("foundry"));

            VisualElement r4 = AddRow(secFw);
            AddButton(r4, "发澄净固件套", () => GmCommands.GrantFactionFirmwares("clarity"));
            AddButton(r4, "发超频固件套", () => GmCommands.GrantFactionFirmwares("overclock"));
            AddButton(r4, "发全部 100 固件", () => GmCommands.GrantFactionFirmwares(null));

            VisualElement secCtrl = AddSection(page, "选中机体快捷操作");
            VisualElement r5 = AddRow(secCtrl);
            AddButton(r5, "选中机瞬移至镜头", () => GmCommands.TeleportSelectedMachineToFocus());
            AddButton(r5, "强制信号接入直控", () => GmCommands.ForceUplinkSelectedOrFirst());
            AddButton(r5, "全员满血满电", () => GmCommands.HealAllMachinesAndBuildings());
        }

        private void BuildPage4_Buildings(VisualElement page)
        {
            VisualElement secPlace = AddSection(page, "一键补建任意建筑（自动寻位并瞬间竣工）");
            VisualElement r0 = AddRow(secPlace);
            _ddBuilding = AddDropdown(r0, "选择建筑");
            AddFixedButton(r0, "原地补建", () => { if (TrySelectedId(_ddBuilding, _buildingIds, out string id)) GmCommands.QuickPlaceBuildingNearCore(id, out _); });

            VisualElement secQuick = AddSection(page, "常用核心功能建筑一键补齐");
            VisualElement grid = AddWrapGrid(secQuick);
            AddGridButton(grid, "补建装配站", () => GmCommands.QuickPlaceBuildingNearCore("assembly_station", out _));
            AddGridButton(grid, "补建解析台", () => GmCommands.QuickPlaceBuildingNearCore("analysis_bench", out _));
            AddGridButton(grid, "补建仿真实验室", () => GmCommands.QuickPlaceBuildingNearCore("sim_lab", out _));
            AddGridButton(grid, "补建仿真靶场", () => GmCommands.QuickPlaceBuildingNearCore("test_range", out _));
            AddGridButton(grid, "补建电路合成台", () => GmCommands.QuickPlaceBuildingNearCore("circuit_synth", out _));
            AddGridButton(grid, "补建监听站", () => GmCommands.QuickPlaceBuildingNearCore("listening_post", out _));
            AddGridButton(grid, "补建黑匣子陈列馆", () => GmCommands.QuickPlaceBuildingNearCore("blackbox_gallery", out _));
            AddGridButton(grid, "补建投送站", () => GmCommands.QuickPlaceBuildingNearCore("drop_station", out _));
            AddGridButton(grid, "补建净化塔", () => GmCommands.QuickPlaceBuildingNearCore("purifier", out _));
            AddGridButton(grid, "补建超控阵列", () => GmCommands.QuickPlaceBuildingNearCore("override_array", out _));
            AddGridButton(grid, "补建燃油发电机", () => GmCommands.QuickPlaceBuildingNearCore("fuel_generator", out _));
            AddGridButton(grid, "补建返航工地", () => GmCommands.EnsureMegastructureSiteBuilt(out _));

            VisualElement secMaint = AddSection(page, "基地施工、维修与环境清理");
            VisualElement r1 = AddRow(secMaint);
            AddButton(r1, "瞬间竣工全部虚影", () => GmCommands.CompleteAllPendingConstruction(), "mw-btn-primary");
            AddButton(r1, "全部建筑满血修复", () => GmCommands.HealAllMachinesAndBuildings());
            VisualElement r2 = AddRow(secMaint);
            AddButton(r2, "清理全部漏油/酸洼与场地残骸", () => GmCommands.ClearAllLeaksAndSiteDebris());
        }

        private void BuildPage5_Combat(VisualElement page)
        {
            VisualElement secSpawn = AddSection(page, "刷出全部 52 种机械敌军（镜头焦点）");
            VisualElement r0 = AddRow(secSpawn);
            _ddEnemy = AddDropdown(r0, "选择敌军");
            VisualElement r1 = AddRow(secSpawn);
            AddButton(r1, "刷出 1 台", () => { if (TrySelectedId(_ddEnemy, _enemyIds, out string id)) GmCommands.SpawnEnemyAtFocus(id, 1); });
            AddButton(r1, "刷出 3 台", () => { if (TrySelectedId(_ddEnemy, _enemyIds, out string id)) GmCommands.SpawnEnemyAtFocus(id, 3); });
            AddButton(r1, "刷出 5 台", () => { if (TrySelectedId(_ddEnemy, _enemyIds, out string id)) GmCommands.SpawnEnemyAtFocus(id, 5); });

            VisualElement secRaid = AddSection(page, "召唤阵营突袭波次与轨道打击");
            VisualElement r2 = AddRow(secRaid);
            _ddRaidFaction = AddDropdown(r2, "突袭阵营");
            _ddRaidLevel = AddDropdown(r2, "规模等级");
            VisualElement r3 = AddRow(secRaid);
            _chkImmediateRaid = new Toggle("跳过预警直接兵临城下") { value = true };
            _chkImmediateRaid.AddToClassList("gm-field");
            r3.Add(_chkImmediateRaid);
            AddFixedButton(r3, "发动突袭", () =>
            {
                string fac = TrySelectedId(_ddRaidFaction, _raidFactionIds, out string f) ? f : "foundry";
                int lv = Math.Max(1, (_ddRaidLevel?.index ?? 0) + 1);
                GmCommands.TriggerRaidWave(fac, lv, _chkImmediateRaid.value);
            });
            VisualElement r4 = AddRow(secRaid);
            AddButton(r4, "镜头点演练轨道打击", () => GmCommands.TriggerOrbitalStrikeAtFocus());
            AddButton(r4, "清空敌军(掉落)", () => GmCommands.ClearAllEnemiesInCurrentSite(true));
            AddButton(r4, "静默清敌", () => GmCommands.ClearAllEnemiesInCurrentSite(false));
            AddButton(r4, "击退当前突袭", () => GmCommands.RepelAllActiveRaids());

            VisualElement secBoss = AddSection(page, "五大首领战直达（开战 / 跳阶段 / 击毁）");
            VisualElement r5 = AddRow(secBoss);
            _ddBoss = AddDropdown(r5, "选择首领");
            VisualElement r6 = AddRow(secBoss);
            AddButton(r6, "传送并开战", () => { if (TrySelectedId(_ddBoss, _bossIds, out string id)) GmCommands.BossAction(id, "engage"); }, "mw-btn-primary");
            AddButton(r6, "切换下一阶段", () => { if (TrySelectedId(_ddBoss, _bossIds, out string id)) GmCommands.BossAction(id, "next_phase"); });
            AddButton(r6, "直接击毁首领", () => { if (TrySelectedId(_ddBoss, _bossIds, out string id)) GmCommands.BossAction(id, "kill"); }, "gm-btn-warn");

            VisualElement secEvt = AddSection(page, "一键触发全部 7 种世界事件");
            VisualElement gridEvt = AddWrapGrid(secEvt);
            AddGridButton(gridEvt, "掘进蠕虫", () => GmCommands.TriggerWorldEvent("worm"));
            AddGridButton(gridEvt, "信号幽灵", () => GmCommands.TriggerWorldEvent("signal_ghost"));
            AddGridButton(gridEvt, "轨道坠落", () => GmCommands.TriggerWorldEvent("orbital_drop"));
            AddGridButton(gridEvt, "诱饵终端", () => GmCommands.TriggerWorldEvent("decoy_terminal"));
            AddGridButton(gridEvt, "流浪商队", () => GmCommands.TriggerWorldEvent("caravan"));
            AddGridButton(gridEvt, "阵营交战", () => GmCommands.TriggerWorldEvent("faction_clash"));
            AddGridButton(gridEvt, "遗迹苏醒", () => GmCommands.TriggerWorldEvent("relic_awaken"));
        }

        private void BuildPage6_Terrain(VisualElement page)
        {
            VisualElement secLoc = AddSection(page, "一键飞跃地球生态群系与英雄地标");
            VisualElement rOpt = AddRow(secLoc);
            _chkBringMachine = new Toggle("传送镜头时把当前选中的机体一起带过去") { value = false };
            _chkBringMachine.AddToClassList("gm-field");
            rOpt.Add(_chkBringMachine);

            VisualElement gridLoc = AddWrapGrid(secLoc);
            AddGridButton(gridLoc, "归还谷地", () => GmCommands.TeleportToEarthLocation("return_valley", _chkBringMachine.value));
            AddGridButton(gridLoc, "静默·破碎都市", () => GmCommands.TeleportToEarthLocation("silent", _chkBringMachine.value));
            AddGridButton(gridLoc, "铸造·铸造前哨", () => GmCommands.TeleportToEarthLocation("foundry", _chkBringMachine.value));
            AddGridButton(gridLoc, "澄净·沉淀湖", () => GmCommands.TeleportToEarthLocation("clarity", _chkBringMachine.value));
            AddGridButton(gridLoc, "超频·热寂数据城", () => GmCommands.TeleportToEarthLocation("overclock", _chkBringMachine.value));
            AddGridButton(gridLoc, "白潮滩头(激活)", () => GmCommands.TeleportToEarthLocation("white_tide", _chkBringMachine.value));
            AddGridButton(gridLoc, "荒原外延带", () => GmCommands.TeleportToEarthLocation("biome_wasteland", _chkBringMachine.value));
            AddGridButton(gridLoc, "外海陆架沙滩", () => GmCommands.TeleportToEarthLocation("biome_ocean", _chkBringMachine.value));
            AddGridButton(gridLoc, "自然丛林斑块", () => GmCommands.TeleportToEarthLocation("biome_jungle", _chkBringMachine.value));
            AddGridButton(gridLoc, "温带河谷草原", () => GmCommands.TeleportToEarthLocation("biome_valley", _chkBringMachine.value));
            AddGridButton(gridLoc, "地标·石拱桥", () => GmCommands.TeleportToEarthLocation("lm_bridge", _chkBringMachine.value));
            AddGridButton(gridLoc, "地标·废墟城镇", () => GmCommands.TeleportToEarthLocation("lm_town", _chkBringMachine.value));
            AddGridButton(gridLoc, "地标·城市高架", () => GmCommands.TeleportToEarthLocation("lm_viaduct", _chkBringMachine.value));
            AddGridButton(gridLoc, "地标·工业龙门吊", () => GmCommands.TeleportToEarthLocation("lm_crane", _chkBringMachine.value));

            VisualElement secAtmo = AddSection(page, "天气、昼夜时刻与静默夜");
            VisualElement rW = AddRow(secAtmo);
            AddButton(rW, "晴朗", () => GmCommands.SetWeatherNow("clear"));
            AddButton(rW, "酸雨", () => GmCommands.SetWeatherNow("acid_rain"));
            AddButton(rW, "沙暴", () => GmCommands.SetWeatherNow("sandstorm"));
            AddButton(rW, "寒潮", () => GmCommands.SetWeatherNow("cold_snap"));

            VisualElement rT = AddRow(secAtmo);
            _timeLabel = new Label("时刻 12:00");
            _timeLabel.AddToClassList("gm-slider-label");
            _timeSlider = new Slider(0f, 23.5f) { value = 12f };
            _timeSlider.AddToClassList("gm-slider");
            _timeSlider.RegisterValueChangedCallback(evt =>
            {
                int h = Mathf.FloorToInt(evt.newValue);
                int m = Mathf.RoundToInt((evt.newValue - h) * 60f);
                _timeLabel.text = $"时刻 {h:00}:{m:00}";
            });
            rT.Add(_timeLabel);
            rT.Add(_timeSlider);
            AddFixedButton(rT, "应用时刻", () => GmCommands.SetTimeOfDayHour(_timeSlider.value));

            VisualElement rT2 = AddRow(secAtmo);
            AddButton(rT2, "清晨 06:30", () => GmCommands.SetTimeOfDayHour(6.5f));
            AddButton(rT2, "正午 12:00", () => GmCommands.SetTimeOfDayHour(12f));
            AddButton(rT2, "斜阳 17:15", () => GmCommands.SetTimeOfDayHour(17.25f));
            AddButton(rT2, "午夜 00:00", () => GmCommands.SetTimeOfDayHour(0f));
            AddButton(rT2, "开静默夜", () => GmCommands.SetSilentNightNow(true));
            AddButton(rT2, "关静默夜", () => GmCommands.SetSilentNightNow(false));

            VisualElement secCam = AddSection(page, "主相机缩放高度、穿云、3D 星球与水体模式");
            VisualElement rCam = AddRow(secCam);
            AddButton(rCam, "贴地微距(6m)", () => GmCommands.SetCameraAltitudePreset(6f, 26f, "贴地微距"));
            AddButton(rCam, "战术默认(34m)", () => GmCommands.SetCameraAltitudePreset(34f, 52f, "战术视角"));
            AddButton(rCam, "高空宏观(130m)", () => GmCommands.SetCameraAltitudePreset(130f, 68f, "高空宏观"));
            AddButton(rCam, "穿云过渡(320m)", () => GmCommands.SetCameraAltitudePreset(320f, 76f, "穿云高度"));
            AddButton(rCam, "3D 星球(680m)", () => GmCommands.SetCameraAltitudePreset(680f, 82f, "3D 轨道星球"));

            VisualElement rWater = AddRow(secCam);
            AddButton(rWater, "水体:物理写实", () => GmCommands.SetWaterStyleMode(WaterStyleMode.PhysicalRealisticStream, "物理写实溪流"));
            AddButton(rWater, "水体:清澈新版", () => GmCommands.SetWaterStyleMode(WaterStyleMode.CrystalClearNew, "清澈新版"));
            AddButton(rWater, "水体:经典强化", () => GmCommands.SetWaterStyleMode(WaterStyleMode.LegacyRiverEnhanced, "经典强化"));
            AddButton(rWater, "水体:经典原版", () => GmCommands.SetWaterStyleMode(WaterStyleMode.LegacyRiverOriginal, "经典原版"));

            VisualElement rRad = AddRow(secCam);
            AddButton(rRad, "视野 2 圈", () => GmCommands.SetViewRadiusChunks(2));
            AddButton(rRad, "视野 4 圈", () => GmCommands.SetViewRadiusChunks(4));
            AddButton(rRad, "视野 6 圈", () => GmCommands.SetViewRadiusChunks(6));
            AddButton(rRad, "恢复默认视野", () => GmCommands.SetViewRadiusChunks(null));

            VisualElement secVis = AddSection(page, "地貌表现元素显隐与数据叠加层");
            VisualElement gridVis = AddWrapGrid(secVis);
            _btnWhitebox = AddGridButton(gridVis, "地形白盒对比：关", () => GmCommands.SetTerrainWhitebox(!GmSessionService.WhiteboxTerrain));
            _btnGrass = AddGridButton(gridVis, "草海：显示", () => GmCommands.SetFeatureVisibility(!GmSessionService.GrassVisible, null, null, null, null));
            _btnWater = AddGridButton(gridVis, "浅水波：显示", () => GmCommands.SetFeatureVisibility(null, !GmSessionService.WaterInteractVisible, null, null, null));
            _btnEcoProps = AddGridButton(gridVis, "树木岩石：显示", () => GmCommands.SetFeatureVisibility(null, null, !GmSessionService.EcoPropsVisible, null, null));
            _btnWind = AddGridButton(gridVis, "风沙粒子：显示", () => GmCommands.SetFeatureVisibility(null, null, null, !GmSessionService.WindFxVisible, null));
            _btnRoofs = AddGridButton(gridVis, "建筑顶棚：显示", () => GmCommands.SetFeatureVisibility(null, null, null, null, !GmSessionService.RoofsVisible));

            VisualElement gridOv = AddWrapGrid(secVis);
            AddGridButton(gridOv, "关闭叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.None, "无"));
            AddGridButton(gridOv, "流向叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Flow, "物品流向"));
            AddGridButton(gridOv, "电力叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Power, "电力覆盖"));
            AddGridButton(gridOv, "流体叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Fluid, "流体网络"));
            AddGridButton(gridOv, "污染叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Pollution, "污染分布"));
            AddGridButton(gridOv, "信号叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Signal, "信号覆盖"));
            AddGridButton(gridOv, "突袭叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Raid, "突袭路径"));
            AddGridButton(gridOv, "施工叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Construction, "施工状态"));
            AddGridButton(gridOv, "顶棚叠加层", () => GmCommands.SetStrategicOverlay(OverlayKind.Roof, "顶棚覆盖"));
        }

        private void BuildPage7_UiLauncher(VisualElement page)
        {
            AddNote(page, "提示：即使当前基地尚未建造靶场、熔合台、投送站或炮塔，点击下方入口也会自动就近补建并立即打开！");

            AddLauncherGroup(page, "建造、电力与生产", new[]
            {
                ("装配站生产", "factory"),
                ("基地电网", "power"),
                ("施工队列", "construction_queue"),
                ("通用布局库", "layout_library"),
                ("停工诊断", "diagnosis"),
                ("基地物资总览", "items"),
            });

            AddLauncherGroup(page, "科研、蓝图与信号装配", new[]
            {
                ("科技研发树", "research"),
                ("3×3 电路蓝图", "circuit_board"),
                ("基元合成台", "craft_station"),
                ("异派解析台", "analysis"),
                ("固件芯片库", "firmware"),
                ("信号核配置", "signal_core"),
                ("信号暴露监控", "exposure"),
                ("仿真靶场", "test_range"),
                ("电路熔合配方", "fusion"),
            });

            AddLauncherGroup(page, "指挥、远征与防御", new[]
            {
                ("战略大地图", "strategic_map"),
                ("远征准备面板", "expedition_prep"),
                ("轨道投送站", "drop_station"),
                ("己方前哨总览", "outpost_overview"),
                ("机器名册", "roster"),
                ("远征货舱", "cargo"),
                ("待分拣数据包", "loot_pick"),
                ("基地防御总览", "defense_overview"),
                ("炮塔配置面板", "turret"),
                ("护盾陷阱面板", "defense"),
            });

            AddLauncherGroup(page, "世界情报、历史与图鉴系统", new[]
            {
                ("世界日历天气", "calendar"),
                ("敌军情报站", "intel"),
                ("流浪商队交易", "caravan"),
                ("人类遗产库", "heritage_vault"),
                ("黑匣子纪念墙", "blackbox"),
                ("世界事件历史", "event_history"),
                ("突袭历史结算", "raid_history"),
                ("机制图鉴", "codex"),
                ("剧情资料库", "narrative"),
                ("战斗产线统计", "stats"),
                ("元素反应日志", "reaction_log"),
                ("离家报告", "away_report"),
                ("常驻自动化规则", "rules"),
                ("难度设置", "difficulty"),
                ("沙盒设置", "sandbox"),
                ("后日谈记录", "postgame"),
                ("成就列表", "achievements"),
                ("引导与帮助", "guidance"),
                ("游戏设置", "settings"),
                ("快捷键设置", "keybinds"),
                ("信标点亮确认", "reveal_confirm"),
            });
        }

        private void AddLauncherGroup(VisualElement page, string title, (string Label, string Key)[] entries)
        {
            VisualElement sec = AddSection(page, title);
            VisualElement grid = AddWrapGrid(sec);
            for (int i = 0; i < entries.Length; i++)
            {
                string key = entries[i].Key;
                AddGridButton(grid, entries[i].Label, () => GmCommands.OpenUiModule(key, autoBuildIfMissing: true));
            }
        }

        // ── UI 辅助构造器 ─────────────────────────────────────────────────────────

        private static VisualElement AddSection(VisualElement parent, string title)
        {
            var sec = new VisualElement();
            sec.AddToClassList("gm-section");
            var lbl = new Label(title);
            lbl.AddToClassList("gm-section-title");
            sec.Add(lbl);
            parent.Add(sec);
            return sec;
        }

        private static VisualElement AddRow(VisualElement parent)
        {
            var row = new VisualElement();
            row.AddToClassList("gm-row");
            parent.Add(row);
            return row;
        }

        private static VisualElement AddWrapGrid(VisualElement parent)
        {
            var grid = new VisualElement();
            grid.AddToClassList("gm-wrap-grid");
            parent.Add(grid);
            return grid;
        }

        private static void AddNote(VisualElement parent, string text)
        {
            var lbl = new Label(text);
            lbl.AddToClassList("gm-note");
            parent.Add(lbl);
        }

        private static Button AddButton(VisualElement row, string text, Action onClick, string extraClass = null)
        {
            var btn = new Button(onClick) { text = text };
            btn.AddToClassList("mw-btn");
            btn.AddToClassList("gm-btn");
            if (!string.IsNullOrEmpty(extraClass))
            {
                btn.AddToClassList(extraClass);
            }
            row.Add(btn);
            return btn;
        }

        private static Button AddFixedButton(VisualElement row, string text, Action onClick)
        {
            var btn = new Button(onClick) { text = text };
            btn.AddToClassList("mw-btn");
            btn.AddToClassList("gm-action-fixed");
            row.Add(btn);
            return btn;
        }

        private static Button AddGridButton(VisualElement grid, string text, Action onClick, string extraClass = null)
        {
            var btn = new Button(onClick) { text = text };
            btn.AddToClassList("mw-btn");
            btn.AddToClassList("gm-grid-btn");
            if (!string.IsNullOrEmpty(extraClass))
            {
                btn.AddToClassList(extraClass);
            }
            grid.Add(btn);
            return btn;
        }

        private static DropdownField AddDropdown(VisualElement row, string label)
        {
            var dd = new DropdownField(label);
            dd.AddToClassList("mw-field");
            dd.AddToClassList("gm-field");
            row.Add(dd);
            return dd;
        }

        private static bool TrySelectedId(DropdownField dd, List<string> ids, out string id)
        {
            id = null;
            if (dd == null || ids == null || dd.index < 0 || dd.index >= ids.Count)
            {
                GmSessionService.SetFeedback("请先从下拉列表选择一项有效内容。");
                return false;
            }
            id = ids[dd.index];
            return true;
        }
    }
}
#endif
