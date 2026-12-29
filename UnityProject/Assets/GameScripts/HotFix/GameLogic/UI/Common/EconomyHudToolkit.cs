using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Regions;
using GameLogic.Stage;
using TEngine;
using UnityEngine;
using UnityEngine.UIElements;
using GameLogic.Localization;

namespace GameLogic.UI.Common
{
    /// <summary>
    /// ER3-ECO-01 AC-ECO-009："玩家能从 HUD 追溯资源来源、预留、消费和阻塞；无静默数值变化"——
    /// 本类是 <see cref="CampaignEconomyLedger.GetSummary"/>（纯数据查询 API）的唯一 UI 消费方。
    ///
    /// 全代码构建视觉树，不依赖 UXML/USS 资产，写法与 <see cref="StrategyClockHudToolkit"/> 同构
    /// （同一个 <c>_hudHost</c> 常驻挂载点，同一份 "BattleHudPanelSettings"）；两者一左一右分布，
    /// 不互相遮挡。常驻单例，只在归还谷地激活时可见（当前只有归还谷地接入了经济账本——ER5-EXP-01/
    /// ER6/ER7 等区域接入后再扩展 <see cref="Update"/> 里的可见性判断）。
    ///
    /// 只读固定 3 条最近流水的 Label 做轻量对象复用，不逐帧新增/销毁 VisualElement——账本变更
    /// 频率低（修复/拆解完工才变），但仍遵守"UI 层不逐帧分配 GC"的习惯写法。
    ///
    /// ER3-PWR-01 起额外挂了一个"电网"分区，展示 <see cref="HomeValleyPowerGrid.GetSummary"/>
    /// 的供给/需求/差额/被停建筑（STORY-EXECUTION-CARDS.md #ER3-PWR-01"显示供给/需求/差额/
    /// 被停建筑"要求的展示部分）。改优先级/主动关停的正式 UI 交互入口留给 ER5-INT-01/UI-04——
    /// 那部分依赖尚未实现的 E 交互系统，本类只做只读展示，不新增按钮。</summary>
    public sealed class EconomyHudToolkit : MonoBehaviour
    {
        private const int RecentCount = 3;

        private UIDocument _document;
        private PanelSettings _panelSettings;
        private VisualElement _root;
        private VisualElement _panel;
        private ScrollView _details;
        private Button _detailsButton;
        private bool _detailsOpen;
        private Label _titleLabel;
        private Label _availableLabel;
        private Label _reservedLabel;
        private readonly Label[] _recentLabels = new Label[RecentCount];
        private Label _powerLabel;
        private Label _brownoutLabel;
        private Label _signalLabel;
        private Label _storageLabel;
        private Label _groundItemsLabel;
        private readonly ResourceTransactionRecord[] _recentBuffer = new ResourceTransactionRecord[RecentCount];
        private IPanel _registeredPanel;
        private bool _panelVisible;
        private int _ledgerDrawnRevision = -1;
        private CampaignState _ledgerDrawnState;
        private int _ledgerDrawnScrap = int.MinValue;
        private ResourceTransactionRecord[] _ledgerDrawnTxs;
        private Localization.GameLanguage _ledgerDrawnLanguage;
        private bool _ledgerHasDrawn;
        private int _powerDrawnVersion = -1;
        private CampaignState _powerDrawnState;
        private Localization.GameLanguage _powerDrawnLanguage;
        private bool _signalHasDrawn;
        private float _signalDrawnBandwidth = float.NaN;
        private bool _signalDrawnTower;
        private bool _signalDrawnUnlocked;
        private Localization.GameLanguage _signalDrawnLanguage;
        private bool _storageHasDrawn;
        private int _storageDrawnUsed = int.MinValue;
        private int _storageDrawnCap = int.MinValue;
        private Localization.GameLanguage _storageDrawnLanguage;
        private bool _groundHasDrawn;
        private int _groundDrawnCount = -1;
        private Localization.GameLanguage _groundDrawnLanguage;
        private Localization.GameLanguage _chromeDrawnLanguage;
        private bool _chromeHasDrawn;

        /// <summary>电力读数真正重拼的次数（自检读：稳态下不逐帧重拼）。</summary>
        public int PowerHudRebuilds { get; private set; }

        public static EconomyHudToolkit Instance { get; private set; }

        private void Awake()
        {
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        private async void Start()
        {
            _panelSettings = await GameModule.Resource.LoadAssetAsync<PanelSettings>("BattleHudPanelSettings");
            if (this == null)
            {
                return;
            }

            _document = gameObject.AddComponent<UIDocument>();
            _document.panelSettings = _panelSettings;
            _document.sortingOrder = 4; // StrategyClockHudToolkit 用 3（右上角），本面板左上角，不重叠。

            for (int guard = 0; guard < 10 && _document.rootVisualElement == null; guard++)
            {
                await UniTask.Yield();
            }

            _root = _document.rootVisualElement;
            if (_root == null)
            {
                Debug.LogError("[EconomyHudToolkit] rootVisualElement 等待超时，经济账本 HUD 未初始化。");
                return;
            }

            BuildUi();
            _registeredPanel = _root.panel;
            UiWindowFocus.RegisterPanel(_registeredPanel);
        }

        private void BuildUi()
        {
            _panel = new VisualElement();
            _panel.style.position = Position.Absolute;
            _panel.style.top = 8;
            _panel.style.left = 8;
            _panel.style.backgroundColor = new Color(0f, 0f, 0f, 0.45f);
            _panel.style.paddingLeft = 8;
            _panel.style.paddingRight = 8;
            _panel.style.paddingTop = 4;
            _panel.style.paddingBottom = 4;
            _panel.style.minWidth = 220;
            _panel.style.display = DisplayStyle.None; // 默认隐藏，Update() 按当前是否在归还谷地决定。
            _root.Add(_panel);

            _detailsButton = new Button(() => SetDetailsOpen(!_detailsOpen)) { text = GameText.Get("hud.economy.resource_ledger_show_details") };
            _detailsButton.style.color = Color.white;
            _detailsButton.style.backgroundColor = new Color(0.11f, 0.18f, 0.22f, 0.9f);
            _detailsButton.style.fontSize = 14;
            _detailsButton.style.minHeight = 28;
            _panel.Add(_detailsButton);
            _details = new ScrollView();
            _details.style.maxHeight = 180;
            _details.style.display = DisplayStyle.None;
            _panel.Add(_details);

            _titleLabel = new Label(GameText.Get("hud.economy.scrap_ledger"));
            _titleLabel.style.color = Color.white;
            _titleLabel.style.unityFontStyleAndWeight = FontStyle.Bold;
            _details.Add(_titleLabel);

            _availableLabel = new Label();
            _availableLabel.style.color = Color.white;
            _details.Add(_availableLabel);

            _reservedLabel = new Label();
            _reservedLabel.style.color = new Color(0.85f, 0.85f, 0.6f);
            _details.Add(_reservedLabel);

            for (int i = 0; i < RecentCount; i++)
            {
                var label = new Label();
                label.style.color = new Color(0.75f, 0.75f, 0.75f);
                label.style.fontSize = 11;
                label.style.display = DisplayStyle.None;
                _recentLabels[i] = label;
                _details.Add(label);
            }

            _powerLabel = new Label();
            _powerLabel.style.color = Color.white;
            _powerLabel.style.marginTop = 4;
            _details.Add(_powerLabel);

            _brownoutLabel = new Label();
            _brownoutLabel.style.color = new Color(0.95f, 0.4f, 0.35f);
            _brownoutLabel.style.fontSize = 11;
            _brownoutLabel.style.display = DisplayStyle.None;
            _details.Add(_brownoutLabel);

            // ER5-SIG-01：信号带宽此前只有数据（HomeValleyPowerGrid.Recompute 正确计算），
            // 从未在任何 HUD 展示——"塔停电时带宽回落"缺一个真实可见的地方。
            _signalLabel = new Label();
            _signalLabel.style.color = Color.white;
            _signalLabel.style.marginTop = 4;
            _details.Add(_signalLabel);

            _storageLabel = new Label();
            _storageLabel.style.color = Color.white;
            _storageLabel.style.marginTop = 4;
            _details.Add(_storageLabel);

            // FG0-UX-01（FGR-UX-030 / FG-GAP-003）：电力与信号带宽是复合数值，悬停展开来源（与电网仲裁同一份数据）。
            Kit.UiTooltip.Attach(_powerLabel, () => HomeValueBreakdown.Power(CampaignSession.Current));
            // FG3-LOG-06：点电力读数打开电网面板（与 Alt+G 同一路径；鼠标玩家不用记快捷键）。
            _powerLabel.RegisterCallback<ClickEvent>(_ => Kit.PowerPanelUIToolkit.Toggle());
            Kit.UiTooltip.Attach(_signalLabel, () => HomeValueBreakdown.Signal(CampaignSession.Current));

            _groundItemsLabel = new Label();
            _groundItemsLabel.style.color = new Color(0.95f, 0.75f, 0.35f);
            _groundItemsLabel.style.fontSize = 11;
            _groundItemsLabel.style.display = DisplayStyle.None;
            _details.Add(_groundItemsLabel);
        }

        public void SetDetailsOpen(bool open)
        {
            if (_details == null || open == _detailsOpen) return;
            _detailsOpen = open;
            _details.style.display = open ? DisplayStyle.Flex : DisplayStyle.None;
            _detailsButton.text = open ? GameText.Get("hud.economy.resource_ledger_hide_details") : GameText.Get("hud.economy.resource_ledger_show_details");
            if (open) Kit.UiEscapeStack.Push(this, () => SetDetailsOpen(false));
            else Kit.UiEscapeStack.Remove(this);
        }

        private void Update()
        {
            if (_panel == null)
            {
                return;
            }

            bool active = GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive;
            if (active != _panelVisible)
            {
                _panelVisible = active;
                _panel.style.display = active ? DisplayStyle.Flex : DisplayStyle.None;
            }
            if (!active || HomeValleyBuildMode.Current?.IsOpen == true) SetDetailsOpen(false);
            if (!active)
            {
                return;
            }

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }

            Localization.GameLanguage lang = Localization.GameText.Language;
            if (!_chromeHasDrawn || lang != _chromeDrawnLanguage)
            {
                _chromeHasDrawn = true;
                _chromeDrawnLanguage = lang;
                _titleLabel.text = GameText.Get("hud.economy.scrap_ledger");
                _detailsButton.text = _detailsOpen
                    ? GameText.Get("hud.economy.resource_ledger_hide_details")
                    : GameText.Get("hud.economy.resource_ledger_show_details");
            }

            int ledgerRev = CampaignEconomyLedger.Revision;
            if (!_ledgerHasDrawn || ledgerRev != _ledgerDrawnRevision || !ReferenceEquals(state, _ledgerDrawnState)
                || state.Scrap != _ledgerDrawnScrap || !ReferenceEquals(state.ResourceTransactions, _ledgerDrawnTxs)
                || lang != _ledgerDrawnLanguage)
            {
                _ledgerHasDrawn = true;
                _ledgerDrawnRevision = ledgerRev;
                _ledgerDrawnState = state;
                _ledgerDrawnScrap = state.Scrap;
                _ledgerDrawnTxs = state.ResourceTransactions;
                _ledgerDrawnLanguage = lang;

                int recentCount = CampaignEconomyLedger.FillSummary(state, CampaignEconomyLedger.ResourceScrap,
                    out float available, out float openReserved, _recentBuffer, RecentCount);

                _availableLabel.text = GameText.Format("hud.economy.available_0_0", available);
                _reservedLabel.text = openReserved > 0f
                    ? GameText.Format("hud.economy.reserved_0_0", openReserved)
                    : GameText.Get("hud.economy.reserved_0");

                for (int i = 0; i < RecentCount; i++)
                {
                    Label label = _recentLabels[i];
                    if (i >= recentCount)
                    {
                        label.style.display = DisplayStyle.None;
                        continue;
                    }

                    label.text = FormatEntry(_recentBuffer[i]);
                    label.style.display = DisplayStyle.Flex;
                }
            }

            // FG3-LOG-06：电网汇总读结算缓存（O(1)），只在结算版本 / 战役 / 语言变化时重拼文本——不再每帧遍历全部建筑。
            bool cached = HomeValleyPowerGrid.TryGetCachedSummary(state, out HomeValleyPowerGrid.GridSummary power);
            int powerVersion = HomeValleyPowerGrid.SummaryVersion;
            if (!cached || powerVersion != _powerDrawnVersion || !ReferenceEquals(state, _powerDrawnState) || lang != _powerDrawnLanguage)
            {
                if (!cached)
                {
                    power = HomeValleyPowerGrid.GetSummary(state);
                }
                _powerDrawnVersion = cached ? powerVersion : -1;
                _powerDrawnState = state;
                _powerDrawnLanguage = lang;
                PowerHudRebuilds++;
                _powerLabel.text = power.Shortfall > 0f
                    ? GameText.Format("hud.economy.power_supply_0_0", power.TotalSupply, power.TotalDemand, power.Shortfall)
                    : GameText.Format("hud.economy.power_supply_0_0_2", power.TotalSupply, power.TotalDemand);

                // FG3-LOG-06：多个电网 / 有建筑没接入电网时补一行（文本键，点读数打开电网面板）。
                if (power.SubnetCount > 1 || power.UnconnectedBuildingIds.Length > 0)
                {
                    _powerLabel.text += "\n" + Localization.GameText.Format("power.panel.summary", power.SubnetCount, HomeValleyPowerGrid.Num(power.TotalSupply),
                        HomeValleyPowerGrid.Num(power.TotalSupply - power.Shortfall), HomeValleyPowerGrid.Num(power.TotalDemand), power.UnconnectedBuildingIds.Length);
                }

                if (power.BrownoutBuildingIds.Length > 0)
                {
                    // ER8-CONTENT-01 AC-THEME-001：此前直接拼接 BuildingId（“home_valley:signal_tower”），
                    // 把内部 ID 显示给了玩家；改为内容目录展示名。
                    _brownoutLabel.text = GameText.Get("hud.economy.unpowered") + string.Join(GameText.Get("signal.core.summary_sep"),
                        System.Array.ConvertAll(power.BrownoutBuildingIds, MechanicalContentFacade.ResolveWorkOrderTargetLabel));
                    _brownoutLabel.style.display = DisplayStyle.Flex;
                }
                else
                {
                    _brownoutLabel.style.display = DisplayStyle.None;
                }
            }

            float bandwidth = HomeValleySignal.BandwidthCapacity(state);
            bool towerContrib = HomeValleySignal.TowerContributing(state);
            RegionRecord silentRuins = HomeValleySignal.Find(state);
            bool ruinsUnlocked = silentRuins != null && silentRuins.State != RegionState.Locked;
            if (!_signalHasDrawn || !Mathf.Approximately(bandwidth, _signalDrawnBandwidth)
                || towerContrib != _signalDrawnTower || ruinsUnlocked != _signalDrawnUnlocked || lang != _signalDrawnLanguage)
            {
                _signalHasDrawn = true;
                _signalDrawnBandwidth = bandwidth;
                _signalDrawnTower = towerContrib;
                _signalDrawnUnlocked = ruinsUnlocked;
                _signalDrawnLanguage = lang;
                string bandwidthSource = towerContrib ? GameText.Get("hud.economy.base_3_tower_5") : GameText.Get("hud.economy.base_3_tower_unpowered");
                string unlockNote = ruinsUnlocked ? GameText.Get("hud.economy.fractured_city_unlocked") : string.Empty;
                _signalLabel.text = GameText.Format("hud.economy.signal_bandwidth_0_0", bandwidth, bandwidthSource, unlockNote);
            }

            int capacity = HomeValleyCargo.GetStorageCapacity(state, CampaignEconomyLedger.ResourceScrap);
            int used = HomeValleyCargo.GetStorageUsed(state, CampaignEconomyLedger.ResourceScrap);
            if (!_storageHasDrawn || used != _storageDrawnUsed || capacity != _storageDrawnCap || lang != _storageDrawnLanguage)
            {
                _storageHasDrawn = true;
                _storageDrawnUsed = used;
                _storageDrawnCap = capacity;
                _storageDrawnLanguage = lang;
                _storageLabel.text = GameText.Format("hud.economy.storage_0_1", used, capacity);
            }

            int groundCount = state.GroundItems?.Length ?? 0;
            if (!_groundHasDrawn || groundCount != _groundDrawnCount || lang != _groundDrawnLanguage)
            {
                _groundHasDrawn = true;
                _groundDrawnCount = groundCount;
                _groundDrawnLanguage = lang;
                if (groundCount > 0)
                {
                    _groundItemsLabel.text = GameText.Format("hud.economy.awaiting_pickup_0_spots", groundCount);
                    _groundItemsLabel.style.display = DisplayStyle.Flex;
                }
                else
                {
                    _groundItemsLabel.style.display = DisplayStyle.None;
                }
            }
        }

        /// <summary>消费型（Requested&gt;=0）显示为负收支，生产型（Requested&lt;0）显示为正收支——
        /// 与 <see cref="CampaignEconomyLedger"/> 的符号约定一致，见该类注释。</summary>
        private static string FormatEntry(ResourceTransactionRecord entry)
        {
            // ER8-CONTENT-01 AC-THEME-001：此前显示“OwnerId ±n [Committed]”——内部 ID 与英文枚举名
            // 直接漏给了玩家。改为资源展示名 + 数量 + 中文状态。
            float delta = -entry.Requested;
            string sign = delta >= 0f ? "+" : "";
            return GameText.Format("hud.economy.0_1_2_0", CampaignEconomyLedger.ResourceDisplayName(entry.ResourceType), sign, delta, CampaignEconomyLedger.StateDisplayName(entry.State));
        }

        private void OnDestroy()
        {
            Kit.UiEscapeStack.Remove(this);
            if (_registeredPanel != null)
            {
                UiWindowFocus.UnregisterPanel(_registeredPanel);
                _registeredPanel = null;
            }
            if (_panelSettings != null)
            {
                GameModule.Resource.UnloadAsset(_panelSettings);
                _panelSettings = null;
            }
            if (Instance == this)
            {
                Instance = null;
            }
        }
    }
}
