using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Settings;
using GameLogic.Stage;
using GameLogic.UI.Kit;
using TEngine;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.RegionCommand
{
    /// <summary>ER5-CMD-01："战略点选/框选/编组显示清楚选择集；1～9 调组、Ctrl+1～9 保存组，
    /// Move/Attack/Guard/Retreat 都由正式 UI/鼠标下令且显示目标、路径、执行/失败状态"的正式 UI
    /// 落点。结构落在 UXML/USS（<c>unity-ui-toolkit.md</c> 硬规则），C# 只做数据绑定与事件——
    /// 全部命令/选择/编组逻辑都在 <see cref="RegionSquadCommandSystem"/>，本类不重新实现任何规则。
    ///
    /// 归还谷地、破碎都市、铸造前哨外围共用同一个实例（镜头同一时刻只看一个地点，看着哪个就显示哪个的
    /// <see cref="RegionSquadCommandSystem"/>），同 <c>StrategyClockHudToolkit</c> 的常驻单例写法。
    /// FG1-SIG-03：机器候选条 = 卡片“可以从机器列表直接接入”的机器列表，三个地点都有（铸造前哨原先漏接，FG-GAP-029 关闭）。</summary>
    public sealed class RegionCommandBarUIToolkit : MonoBehaviour
    {
        private const int MaxEventLines = 6;
        private static readonly string[] EmptyGroupLabels = { "1", "2", "3", "4", "5", "6", "7", "8", "9" };

        private sealed class CandidateEntry
        {
            public VisualElement Item;
            public Button Button;
            public VisualElement SafeTag;
            public Label SafeLabel;
            public Label CoverageTag;
            public Label PortTag;
            public Label HeatTag;
            public string LastCustomName;
            public bool HasRecordName;
            public bool LastCurrent;
        }

        private UIDocument _document;
        private VisualTreeAsset _visualTree;
        private PanelSettings _panelSettings;
        private IPanel _registeredPanel;

        private VisualElement _root;
        private VisualElement _panel;
        private Label _selectionLabel;
        private Label _statusLabel;
        private readonly Button[] _groupButtons = new Button[9];
        private Button _moveButton;
        private Button _attackButton;
        private Button _guardButton;
        private Button _retreatButton;
        private Button _stopButton;
        private ScrollView _eventLog;
        private readonly List<Label> _eventLabels = new List<Label>(MaxEventLines);

        // ── ER5-CTL-01：任意接管 HUD（编号/蓝图 + Tab 候选条）───────────────
        private Label _controlledUnitLabel;
        private Label _controlFeedbackLabel;
        private ScrollView _candidateStrip;
        private readonly Dictionary<int, CandidateEntry> _candidateEntries = new Dictionary<int, CandidateEntry>(8);
        private readonly List<int> _candidateScratch = new List<int>(8);
        private readonly HashSet<int> _seenCandidates = new HashSet<int>();
        private readonly List<int> _staleCandidates = new List<int>(8);
        private float _controlFeedbackRemaining;

        // ── 脏检查状态（稳态零 GC、零重复样式写）──
        private bool _hasShownState;
        private bool _lastShown;
        private int _lastSelectionCount = -1;
        private GameLanguage _lastHudLanguage;
        private bool _hasStatusState;
        private RegionCommandKind? _lastArmedKind;
        private bool _lastPaused;
        private int _lastQueuedCount = -1;
        private readonly int[] _lastGroupSizes = { -1, -1, -1, -1, -1, -1, -1, -1, -1 };
        private bool _hasSelectionFlag;
        private bool _lastHasSelection;
        private bool _hasEventLogVisible;
        private bool _lastEventLogVisible;
        private readonly string[] _lastEventTexts = new string[MaxEventLines];
        private readonly bool[] _lastEventVisible = new bool[MaxEventLines];
        private bool _hasControlledState;
        private int? _lastPossessedId;
        private RegionControlAvailability _lastAvailability;
        private string _lastControlledCustomName;
        private string _lastControlledChassisId;
        private GameLanguage _lastControlledLanguage;
        private string _lastInteractPrompt;
        private string _lastInteractSubtitle;
        private bool _hasInteractContainerVisible;
        private bool _lastInteractContainerVisible;
        private bool _hasInteractProgressVisible;
        private bool _lastInteractProgressVisible;
        private float _lastInteractProgressPct = -1f;
        private bool _hasInteractCandidateState;
        private RegionInteractCandidate _lastInteractCandidate;
        private RegionInteractFailure _lastInteractFailure;
        private string _lastInteractFailureText;
        private string _lastInteractKeyLabel;
        private KeyCode _lastInteractMouseKey;
        private GameLanguage _lastInteractLanguage;

        // FG1-SIG-03：机器列表按钮说明的缓存键（按键绑定对象 + 版本 + 语言）：重绑接入 / 切换键或切换语言后改写已有按钮。
        private InputBindingSet _tipBindings;
        private int _tipBindingsRevision = -1;
        private GameLanguage _tipLanguage;
        private string _candidateTip;

        // ── ER5-INT-01：E 交互提示 + 进度条 + 字幕 ───────────────────────────
        private Label _interactPromptLabel;
        private VisualElement _interactProgressTrack;
        private VisualElement _interactProgressFill;
        private Label _interactSubtitleLabel;

        private async void Start()
        {
            _visualTree = await GameModule.Resource.LoadAssetAsync<VisualTreeAsset>("RegionCommandBar");
            _panelSettings = await GameModule.Resource.LoadAssetAsync<PanelSettings>("BattleHudPanelSettings");
            if (this == null)
            {
                return;
            }

            _document = gameObject.AddComponent<UIDocument>();
            _document.visualTreeAsset = _visualTree;
            _document.panelSettings = _panelSettings;
            // UI_WORKFLOW_GUIDE.md 分层表：ER5-CMD-01 新增，取 HUD(0) 与运行中枢(2) 之间的 1——
            // 常驻底部条，且实读现况 6/8 两档已各被两套互斥场景面板复用，1 是真正的空档。
            _document.sortingOrder = 1;

            for (int guard = 0; guard < 10 && _document.rootVisualElement == null; guard++)
            {
                await UniTask.Yield();
            }

            _root = _document.rootVisualElement;
            GameLogic.Localization.UiText.Localize(_root); // FG15-UX-03：UXML 的 @文本键
            if (_root == null)
            {
                Log.Error("[RegionCommandBarUIToolkit] rootVisualElement 等待超时，战略命令条未初始化。");
                return;
            }

            BindElements();
            _registeredPanel = _root.panel;
            Common.UiWindowFocus.RegisterPanel(_registeredPanel);
        }

        /// <summary>自检入口：把已经载入的视觉树交给本类绑定（正式流程在 <see cref="Start"/> 里经资源系统载入后调同一个绑定）。</summary>
        public void BindView(VisualElement root)
        {
            _root = root;
            BindElements();
        }

        private void BindElements()
        {
            _panel = _root.Q<VisualElement>("RegionCommandBarRoot");
            _selectionLabel = _root.Q<Label>("SelectionLabel");
            _statusLabel = _root.Q<Label>("StatusLabel");
            _moveButton = _root.Q<Button>("MoveButton");
            _attackButton = _root.Q<Button>("AttackButton");
            _guardButton = _root.Q<Button>("GuardButton");
            _retreatButton = _root.Q<Button>("RetreatButton");
            _stopButton = _root.Q<Button>("StopButton");
            _eventLog = _root.Q<ScrollView>("EventLog");
            _controlledUnitLabel = _root.Q<Label>("ControlledUnitLabel");
            _controlFeedbackLabel = _root.Q<Label>("ControlFeedbackLabel");
            _candidateStrip = _root.Q<ScrollView>("ControlCandidateStrip");
            _interactPromptLabel = _root.Q<Label>("InteractPromptLabel");
            _interactProgressTrack = _root.Q<VisualElement>("InteractProgressTrack");
            _interactProgressFill = _root.Q<VisualElement>("InteractProgressFill");
            _interactSubtitleLabel = _root.Q<Label>("InteractSubtitleLabel");

            for (int i = 0; i < 9; i++)
            {
                int slot = i + 1;
                Button btn = _root.Q<Button>("Group" + slot);
                _groupButtons[i] = btn;
                // Ctrl+点击＝保存组，普通点击＝调组；ClickEvent 带修饰键状态，Button.clicked 不带。
                btn.RegisterCallback<ClickEvent>(evt => OnGroupButtonClicked(slot, evt.ctrlKey));
            }

            _moveButton.clicked += () => ActiveSquadCommands()?.ArmCommand(RegionCommandKind.Move);
            _attackButton.clicked += () => ActiveSquadCommands()?.ArmCommand(RegionCommandKind.Attack);
            _guardButton.clicked += () => ActiveSquadCommands()?.IssueGuardHere(ActivePaused());
            _retreatButton.clicked += () => ActiveSquadCommands()?.IssueRetreat(ActivePaused());
            _stopButton.clicked += () => ActiveSquadCommands()?.Stop();

            _eventLabels.Clear();
            _candidateEntries.Clear();
            _safeTagKeys.Clear();
            _covTagKeys.Clear();
            _portTagKeys.Clear();
            ResetDirtyCaches();
            for (int i = 0; i < MaxEventLines; i++)
            {
                var label = new Label { text = string.Empty };
                label.AddToClassList("cmd-event-line");
                _eventLog.Add(label);
                _eventLabels.Add(label);
            }
        }

        private void ResetDirtyCaches()
        {
            _hasShownState = false;
            _lastSelectionCount = -1;
            _hasStatusState = false;
            _lastArmedKind = null;
            _lastQueuedCount = -1;
            for (int i = 0; i < _lastGroupSizes.Length; i++)
            {
                _lastGroupSizes[i] = -1;
            }
            _hasSelectionFlag = false;
            _hasEventLogVisible = false;
            for (int i = 0; i < MaxEventLines; i++)
            {
                _lastEventTexts[i] = null;
                _lastEventVisible[i] = false;
            }
            _hasControlledState = false;
            _lastPossessedId = null;
            _lastControlledCustomName = null;
            _lastControlledChassisId = null;
            _lastInteractPrompt = null;
            _lastInteractSubtitle = null;
            _hasInteractContainerVisible = false;
            _hasInteractProgressVisible = false;
            _lastInteractProgressPct = -1f;
            _hasInteractCandidateState = false;
            _lastInteractCandidate = null;
            _lastInteractFailure = RegionInteractFailure.None;
            _lastInteractFailureText = null;
            _lastInteractKeyLabel = null;
        }

        private void OnGroupButtonClicked(int slot, bool ctrl)
        {
            RegionSquadCommandSystem cmd = ActiveSquadCommands();
            if (cmd == null)
            {
                return;
            }
            if (ctrl)
            {
                cmd.AssignGroup(slot);
            }
            else
            {
                cmd.RecallGroup(slot);
            }
        }

        /// <summary>镜头看着哪个地点，就读它的 <see cref="RegionSquadCommandSystem"/>——IsActive = 已载入且被观察，
        /// 同一时刻只有一个地点被观察（归还谷地、破碎都市、铸造前哨外围）。</summary>
        private static RegionSquadCommandSystem ActiveSquadCommands()
        {
            if (GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive)
            {
                return GameRoot.HomeValley.SquadCommands;
            }
            if (GameRoot.FracturedCity != null && GameRoot.FracturedCity.IsActive)
            {
                return GameRoot.FracturedCity.SquadCommands;
            }
            if (GameRoot.FoundryOutpost != null && GameRoot.FoundryOutpost.IsActive)
            {
                return GameRoot.FoundryOutpost.SquadCommands;
            }
            return null;
        }

        private static bool ActivePaused()
        {
            if (GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive)
            {
                return GameRoot.HomeValley.IsPaused;
            }
            if (GameRoot.FracturedCity != null && GameRoot.FracturedCity.IsActive)
            {
                return GameRoot.FracturedCity.IsPaused;
            }
            if (GameRoot.FoundryOutpost != null && GameRoot.FoundryOutpost.IsActive)
            {
                return GameRoot.FoundryOutpost.IsPaused;
            }
            return false;
        }

        // ── ER5-CTL-01：当前哪个区域在跑，就读它的 RegionControlSystem/接管状态 ──────

        private static RegionControlSystem ActiveControl()
        {
            if (GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive)
            {
                return GameRoot.HomeValley.Control;
            }
            if (GameRoot.FracturedCity != null && GameRoot.FracturedCity.IsActive)
            {
                return GameRoot.FracturedCity.Control;
            }
            if (GameRoot.FoundryOutpost != null && GameRoot.FoundryOutpost.IsActive)
            {
                return GameRoot.FoundryOutpost.Control;
            }
            return null;
        }

        /// <summary>ER5-INT-01：当前哪个区域在跑，就读它的 RegionInteractionSystem——与
        /// <see cref="ActiveControl"/> 同一模式。</summary>
        private static RegionInteractionSystem ActiveInteraction()
        {
            if (GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive)
            {
                return GameRoot.HomeValley.Interact;
            }
            if (GameRoot.FracturedCity != null && GameRoot.FracturedCity.IsActive)
            {
                return GameRoot.FracturedCity.Interact;
            }
            if (GameRoot.FoundryOutpost != null && GameRoot.FoundryOutpost.IsActive)
            {
                return GameRoot.FoundryOutpost.Interact;
            }
            return null;
        }

        private static int? ActivePossessedLogicId()
        {
            if (GameRoot.HomeValley != null && GameRoot.HomeValley.IsActive)
            {
                return GameRoot.HomeValley.PossessedMachineLogicId;
            }
            if (GameRoot.FracturedCity != null && GameRoot.FracturedCity.IsActive)
            {
                return GameRoot.FracturedCity.PossessedMachineLogicId;
            }
            if (GameRoot.FoundryOutpost != null && GameRoot.FoundryOutpost.IsActive)
            {
                return GameRoot.FoundryOutpost.PossessedMachineLogicId;
            }
            return null;
        }

        /// <summary>FG1-SIG-03（FG01 第 4 章“从机器列表可以直接接入”）：点一下 = 发起接入（与选中后按接入键同一个入口：逐条校验、0.35 秒过渡、
        /// 过渡结束才插入固件）。战略视角下镜头随之过渡到直控；战略暂停中点击 = 目标已确认，恢复运行后完成。拒绝时这里与 HUD 状态行都写原因。</summary>
        private void OnCandidateButtonClicked(int logicId)
        {
            UplinkRequestResult result = SignalUplinkService.Request(logicId, UplinkSource.MachineList);
            if (result.Accepted)
            {
                _controlFeedbackLabel.text = string.Empty;
            }
            else
            {
                _controlFeedbackLabel.text = result.Text;
                _controlFeedbackRemaining = 3f;
            }
        }

        private void Update() => Refresh();

        /// <summary>每帧刷新（自检直接调用，与 <see cref="Update"/> 同一段）。</summary>
        public void Refresh()
        {
            if (_panel == null)
            {
                return;
            }

            RegionSquadCommandSystem cmd = ActiveSquadCommands();
            bool shown = cmd != null && HomeValleyBuildMode.Current?.IsOpen != true && !InputRouter.PanelModalOpen;
            if (!_hasShownState || shown != _lastShown)
            {
                _hasShownState = true;
                _lastShown = shown;
                _panel.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            }
            if (!shown)
            {
                return;
            }

            GameLanguage lang = GameText.Language;
            int selCount = cmd.Selection.Count;
            if (selCount != _lastSelectionCount || lang != _lastHudLanguage)
            {
                _lastSelectionCount = selCount;
                _selectionLabel.text = selCount == 0
                    ? GameText.Get("region.cmd.no_machine_selected")
                    : GameText.Format("region.cmd.0_selected", selCount);
            }

            RegionCommandKind? armed = cmd.ArmedKind;
            bool paused = ActivePaused();
            int queued = paused ? cmd.QueuedCommandCount : 0;
            if (!_hasStatusState || armed != _lastArmedKind || paused != _lastPaused || queued != _lastQueuedCount || lang != _lastHudLanguage)
            {
                if (!_hasStatusState || armed != _lastArmedKind)
                {
                    _moveButton.EnableInClassList("cmd-btn-armed", armed == RegionCommandKind.Move);
                    _attackButton.EnableInClassList("cmd-btn-armed", armed == RegionCommandKind.Attack);
                }
                _hasStatusState = true;
                _lastArmedKind = armed;
                _lastPaused = paused;
                _lastQueuedCount = queued;
                _statusLabel.text = armed.HasValue
                    ? (armed.Value == RegionCommandKind.Move ? GameText.Get("region.cmd.move_armed_click_a") : GameText.Get("region.cmd.attack_armed_click_an"))
                    : paused && queued > 0
                        ? GameText.Format("region.cmd.strategic_pause_0_commands", queued)
                        : string.Empty;
            }
            _lastHudLanguage = lang;

            for (int i = 0; i < 9; i++)
            {
                int size = cmd.GroupSize(i + 1);
                if (size != _lastGroupSizes[i])
                {
                    _lastGroupSizes[i] = size;
                    Button btn = _groupButtons[i];
                    btn.text = size > 0 ? $"{i + 1}({size})" : EmptyGroupLabels[i];
                    btn.EnableInClassList("cmd-group-btn-filled", size > 0);
                }
            }

            bool hasSelection = selCount > 0;
            if (!_hasSelectionFlag || hasSelection != _lastHasSelection)
            {
                _hasSelectionFlag = true;
                _lastHasSelection = hasSelection;
                _moveButton.SetEnabled(hasSelection);
                _attackButton.SetEnabled(hasSelection);
                _guardButton.SetEnabled(hasSelection);
                _retreatButton.SetEnabled(hasSelection);
                _stopButton.SetEnabled(hasSelection);
                _moveButton.parent.style.display = hasSelection ? DisplayStyle.Flex : DisplayStyle.None;
            }

            IReadOnlyList<string> events = cmd.RecentEvents;
            int total = events.Count;
            bool showLog = total > 0;
            if (!_hasEventLogVisible || showLog != _lastEventLogVisible)
            {
                _hasEventLogVisible = true;
                _lastEventLogVisible = showLog;
                _eventLog.style.display = showLog ? DisplayStyle.Flex : DisplayStyle.None;
            }
            for (int i = 0; i < MaxEventLines; i++)
            {
                int sourceIndex = total - MaxEventLines + i;
                bool visible = sourceIndex >= 0;
                string line = visible ? events[sourceIndex] : string.Empty;
                if (!string.Equals(_lastEventTexts[i], line, System.StringComparison.Ordinal))
                {
                    _lastEventTexts[i] = line;
                    _eventLabels[i].text = line;
                }
                if (_lastEventVisible[i] != visible || !_hasEventLogVisible)
                {
                    _lastEventVisible[i] = visible;
                    _eventLabels[i].style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
                }
            }

            RefreshControlHud();
            RefreshInteractHud();
            bool showInteractBox = !string.IsNullOrEmpty(_interactPromptLabel.text)
                || !string.IsNullOrEmpty(_interactSubtitleLabel.text);
            if (!_hasInteractContainerVisible || showInteractBox != _lastInteractContainerVisible)
            {
                _hasInteractContainerVisible = true;
                _lastInteractContainerVisible = showInteractBox;
                _interactPromptLabel.parent.style.display = showInteractBox ? DisplayStyle.Flex : DisplayStyle.None;
            }
        }

        /// <summary>ER5-CTL-01：受控机 编号/蓝图 显示 + 失联宽限（Suspended）提示 + Tab 候选条。</summary>
        private void RefreshControlHud()
        {
            RegionControlSystem control = ActiveControl();
            if (control == null || _controlledUnitLabel == null)
            {
                return;
            }

            int? possessedId = ActivePossessedLogicId();
            RegionControlAvailability avail = control.Availability;
            GameLanguage lang = GameText.Language;
            MachineRecord rec = null;
            bool hasRec = possessedId.HasValue && MachineRegistry.TryGetRecord(possessedId.Value, out rec) && rec != null;
            string customName = hasRec ? rec.CustomName : null;
            string chassisId = hasRec ? rec.ChassisId : null;
            if (!_hasControlledState || possessedId != _lastPossessedId || avail != _lastAvailability
                || lang != _lastControlledLanguage
                || !string.Equals(customName, _lastControlledCustomName, System.StringComparison.Ordinal)
                || !string.Equals(chassisId, _lastControlledChassisId, System.StringComparison.Ordinal))
            {
                _hasControlledState = true;
                _lastPossessedId = possessedId;
                _lastAvailability = avail;
                _lastControlledLanguage = lang;
                _lastControlledCustomName = customName;
                _lastControlledChassisId = chassisId;
                if (hasRec)
                {
                    // FG1-HUD-01（FG-GAP-011）：0.2 的玩家动作叫“接入”，文案走文本键；机器标识与 HUD 同一口径（型号 + 编号）。
                    _controlledUnitLabel.text = GameText.Format(avail == RegionControlAvailability.Suspended ? "signal.cmd.reconnecting" : "signal.cmd.uplinked",
                        SignalPresence.MachineLabel(rec.LogicId));
                }
                else
                {
                    _controlledUnitLabel.text = GameText.Get("signal.cmd.strategy");
                }
            }

            if (_controlFeedbackRemaining > 0f)
            {
                _controlFeedbackRemaining -= Time.unscaledDeltaTime;
                if (_controlFeedbackRemaining <= 0f)
                {
                    _controlFeedbackLabel.text = string.Empty;
                }
            }

            RefreshCandidateStrip(control, possessedId);
        }

        /// <summary>FG1-SIG-03：机器列表按钮说明（“点一下直接接入；选中后按 V 也可以；接入后按 Tab 切换”）。按键绑定或语言变了才重建文本，
        /// 返回 true = 变了（已有按钮要改写）。每帧 O(1)：只比较引用、版本号与语言。</summary>
        private bool RefreshCandidateTooltip()
        {
            InputBindingSet bindings = GameSettings.KeyBindings;
            int revision = bindings != null ? bindings.Revision : -1;
            GameLanguage language = GameText.Language;
            if (_candidateTip != null && ReferenceEquals(bindings, _tipBindings) && revision == _tipBindingsRevision && language == _tipLanguage)
            {
                return false;
            }
            _tipBindings = bindings;
            _tipBindingsRevision = revision;
            _tipLanguage = language;
            _candidateTip = GameText.Format("signal.uplink.list_tip",
                InputDisplay.ForAction(GameActionId.ToggleCameraView),
                InputDisplay.ForAction(GameActionId.CycleControlTarget));
            return true;
        }

        /// <summary>候选条按钮数量随机器存活/在场情况变化，按钮集合与 <see cref="RegionControlSystem.GetCandidateLogicIds"/>
        /// 对账（新增补建、消失移除），复用现有按钮避免每帧重建 VisualElement。
        /// 每台机器一行：<c>cmd-candidate-item</c>（行容器，挂悬停提示）= 编号按钮 + 按钮外侧的安全模式标记。
        /// 标记放在按钮外面：Button 本身是 TextElement，文字居中绘制、不参与 flex 排布，塞子元素会和“#N”压在一起。</summary>
        private void RefreshCandidateStrip(RegionControlSystem control, int? possessedId)
        {
            if (_candidateStrip == null)
            {
                return;
            }

            control.FillCandidateLogicIds(_candidateScratch);
            // 按钮说明的文字在提示显示时现取（UiTooltip 的 provider），这里只保持按键名 / 语言缓存最新。
            RefreshCandidateTooltip();
            // FG1-SIG-04：安全模式标记的变化键（安全模式版本 + 语言）每帧算一次，按钮逐个只比较整数。
            int safeKey = System.HashCode.Combine(Campaign.Signal.SignalLinkService.SafeModeRevision, (int)GameText.Language);
            // FG1-SIG-07：覆盖外标记的变化键（步首定期评估的次数 + 语言）：每 0.5 游戏秒最多改写一次，读内核标志 O(1)。
            int covKey = System.HashCode.Combine(Campaign.Signal.SignalCoverageService.EvaluateCount, (int)GameText.Language);
            // FG1-HUD-01（FGR-SIG-081 带接入口的机器在机器列表上有专门标记；DEBT-FG1SIG05-03 交还后仍过热常驻显示）：
            // 接入口标记按装配登记版本 + 语言变化改写；过热标记每 0.25 真实秒读一次内核标志（O(列表行数)，与敌人 / 弹体数无关）。
            int portKey = System.HashCode.Combine(Campaign.Signal.UplinkHudModel.PortRevision, (int)GameText.Language);
            float nowReal = Time.realtimeSinceStartup;
            bool heatTick = nowReal >= _nextHeatAt || _heatKeyLanguage != (int)GameText.Language;
            if (heatTick)
            {
                _nextHeatAt = nowReal + 0.25f;
                _heatKeyLanguage = (int)GameText.Language;
            }
            _seenCandidates.Clear();
            for (int ci = 0; ci < _candidateScratch.Count; ci++)
            {
                int logicId = _candidateScratch[ci];
                _seenCandidates.Add(logicId);
                if (!_candidateEntries.TryGetValue(logicId, out CandidateEntry entry))
                {
                    var item = new VisualElement();
                    item.AddToClassList("cmd-candidate-item");
                    var btn = new Button { text = MachineNaming.Short(logicId) }; // FG4-ECO-07：名字同源（下面按记录再刷新）
                    btn.AddToClassList("cmd-candidate-btn");
                    int capturedId = logicId;
                    btn.clicked += () => OnCandidateButtonClicked(capturedId);
                    item.Add(btn);
                    // FG1-SIG-03 / FG1-SIG-04：机器列表的说明走运行时悬停提示（VisualElement.tooltip 只在编辑器界面生效）。
                    // 挂在整行上：鼠标在编号按钮或安全模式标记上都能看到“这台为什么进安全模式、什么时候恢复 + 怎么接入”。
                    UiTooltip.Attach(item, () => CandidateTooltipContent(capturedId));
                    _candidateStrip.Add(item);
                    entry = new CandidateEntry { Item = item, Button = btn };
                    _candidateEntries[logicId] = entry;
                }

                if (MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) && rec != null)
                {
                    if (!entry.HasRecordName || !string.Equals(entry.LastCustomName, rec.CustomName, System.StringComparison.Ordinal))
                    {
                        entry.HasRecordName = true;
                        entry.LastCustomName = rec.CustomName;
                        entry.Button.text = MachineNaming.Short(rec); // FG4-ECO-07：名字同源
                    }
                }
                RefreshSafeModeTag(entry, logicId, safeKey);
                RefreshCoverageTag(entry, logicId, covKey);
                RefreshPortAndHeatTags(entry, logicId, portKey, heatTick);
                bool isCurrent = possessedId.HasValue && possessedId.Value == logicId;
                if (isCurrent != entry.LastCurrent)
                {
                    entry.LastCurrent = isCurrent;
                    entry.Button.EnableInClassList("cmd-candidate-btn-current", isCurrent);
                }
            }

            if (_candidateEntries.Count > _seenCandidates.Count)
            {
                _staleCandidates.Clear();
                foreach (KeyValuePair<int, CandidateEntry> kv in _candidateEntries)
                {
                    if (!_seenCandidates.Contains(kv.Key))
                    {
                        _staleCandidates.Add(kv.Key);
                    }
                }
                for (int si = 0; si < _staleCandidates.Count; si++)
                {
                    int logicId = _staleCandidates[si];
                    VisualElement item = _candidateEntries[logicId].Item;
                    UiTooltip.Detach(item);
                    item.RemoveFromHierarchy();
                    _candidateEntries.Remove(logicId);
                    _safeTagKeys.Remove(logicId);
                    _covTagKeys.Remove(logicId);
                    _portTagKeys.Remove(logicId);
                }
            }
        }

        /// <summary>机器列表一行的悬停提示（显示那一刻现取）：标题 = 机器名；正文 = 安全模式时先写进入原因、行为与恢复条件，再写怎么接入（按键名随重绑、随语言）。</summary>
        private TooltipContent CandidateTooltipContent(int logicId)
        {
            RefreshCandidateTooltip();
            CampaignState s = CampaignSession.Current;
            string body = _candidateTip ?? string.Empty;
            // FG1-SIG-07：在覆盖外时，“收不到命令、怎么恢复”排在接入说明前面（安全模式那一段仍排最前）。
            if (Campaign.Signal.SignalCoverageService.IsMachineOutOfCoverage(logicId))
            {
                body = GameText.Format("signal.coverage.list_tooltip", SignalPresence.MachineLabel(logicId)) + "\n" + body;
            }
            if (Campaign.Signal.SignalLinkService.IsInSafeMode(s, logicId))
            {
                body = Campaign.Signal.SignalLinkService.SafeModeTooltip(s, logicId) + "\n" + body;
            }
            // FG1-HUD-01：带不带接入口、过热、机身状态与来源（FG-GAP-045）、与信号同行的经历——显示那一刻现取（O(1) 次装配解析）。
            var extra = new System.Text.StringBuilder();
            extra.Append(GameText.Get(Campaign.Signal.UplinkHudModel.HasUplinkPort(s, logicId) ? "signal.list.port_line" : "signal.list.no_port_line"));
            if (TryGetHeat(logicId, out float heat, out bool over) && over)
            {
                extra.Append('\n').Append(GameText.Format("signal.list.overheat_line", Mathf.RoundToInt(heat),
                    Mathf.RoundToInt(FracturedCityLayout.WeaponHeatRecoverThreshold)));
            }
            extra.Append('\n').Append(GameText.Format("signal.list.morph_line", Campaign.Signal.UplinkHudModel.MorphText(s, logicId)));
            if (MachineRegistry.TryGetRecord(logicId, out MachineRecord expRec))
            {
                extra.Append('\n').Append(MachineSignalExperience.Describe(s, expRec, "signal.list.experience_line"));
            }
            body = body + "\n" + extra;
            return new TooltipContent
            {
                Title = SignalPresence.MachineLabel(logicId),
                Body = body,
            };
        }

        /// <summary>FG1-SIG-04（FGR-SIG-041“机器列表中也有标记”）：安全模式的机器在列表里带盾形图标 + “安全”字样（放在编号按钮外侧），悬停提示写明原因与恢复条件。
        /// 只在这台机器的安全模式状态 / 语言变化时改写（每帧 O(1) 查询：比较安全模式版本号）。</summary>
        private void RefreshSafeModeTag(CandidateEntry entry, int logicId, int key)
        {
            if (_safeTagKeys.TryGetValue(logicId, out int seen) && seen == key)
            {
                return;
            }
            _safeTagKeys[logicId] = key;
            bool safe = Campaign.Signal.SignalLinkService.IsInSafeMode(CampaignSession.Current, logicId);
            if (entry.SafeTag == null)
            {
                var tag = new VisualElement { pickingMode = PickingMode.Ignore };
                tag.AddToClassList("cmd-candidate-safe-tag");
                var icon = new VisualElement { pickingMode = PickingMode.Ignore };
                icon.AddToClassList("cmd-candidate-safe-icon");
                GameLogic.UI.Common.ContentIcons.ApplyIcon(icon, GameLogic.UI.Common.ContentIcons.StateSafeMode);
                var label = new Label { pickingMode = PickingMode.Ignore };
                label.AddToClassList("cmd-candidate-safe-label");
                tag.Add(icon);
                tag.Add(label);
                entry.Item.Add(tag);
                entry.SafeTag = tag;
                entry.SafeLabel = label;
            }
            entry.SafeLabel.text = GameText.Get("signal.safe_mode.list_tag");
            entry.Button.EnableInClassList("cmd-candidate-btn-safe", safe);
            entry.Item.EnableInClassList("cmd-candidate-item-safe", safe);
        }

        /// <summary>FG1-SIG-07（FGR-SIG-053）：在信号覆盖外的机器在列表里带“覆盖外”字样（按钮外侧）与橙色边框，悬停提示写明收不到命令、怎么恢复。</summary>
        private void RefreshCoverageTag(CandidateEntry entry, int logicId, int key)
        {
            if (_covTagKeys.TryGetValue(logicId, out int seen) && seen == key)
            {
                return;
            }
            _covTagKeys[logicId] = key;
            bool outside = Campaign.Signal.SignalCoverageService.IsMachineOutOfCoverage(logicId);
            if (entry.CoverageTag == null)
            {
                var tag = new Label { pickingMode = PickingMode.Ignore };
                tag.AddToClassList("cmd-candidate-nolink-tag");
                entry.Item.Add(tag);
                entry.CoverageTag = tag;
            }
            entry.CoverageTag.text = GameText.Get("signal.coverage.list_tag");
            entry.Button.EnableInClassList("cmd-candidate-btn-nolink", outside);
            entry.Item.EnableInClassList("cmd-candidate-item-nolink", outside);
        }

        private readonly Dictionary<int, int> _covTagKeys = new Dictionary<int, int>(8);
        private readonly Dictionary<int, int> _portTagKeys = new Dictionary<int, int>(8);
        private float _nextHeatAt;
        private int _heatKeyLanguage = -1;

        /// <summary>FG1-HUD-01：机器列表一行的“◇口”（带接入口，FGR-SIG-081）与“过热”（DEBT-FG1SIG05-03）标记（按钮外侧，文字 + 边框，不只靠颜色）。</summary>
        private void RefreshPortAndHeatTags(CandidateEntry entry, int logicId, int portKey, bool heatTick)
        {
            if (!_portTagKeys.TryGetValue(logicId, out int seen) || seen != portKey)
            {
                _portTagKeys[logicId] = portKey;
                bool port = Campaign.Signal.UplinkHudModel.HasUplinkPort(CampaignSession.Current, logicId);
                if (entry.PortTag == null)
                {
                    var tag = new Label { pickingMode = PickingMode.Ignore };
                    tag.AddToClassList("cmd-candidate-port-tag");
                    entry.Item.Add(tag);
                    entry.PortTag = tag;
                }
                entry.PortTag.text = GameText.Get("signal.list.port_tag");
                entry.Item.EnableInClassList("cmd-candidate-item-port", port);
                entry.Button.EnableInClassList("cmd-candidate-btn-port", port);
            }
            if (heatTick || entry.HeatTag == null)
            {
                bool over = TryGetHeat(logicId, out _, out bool o) && o;
                if (entry.HeatTag == null)
                {
                    var heatTag = new Label { pickingMode = PickingMode.Ignore };
                    heatTag.AddToClassList("cmd-candidate-heat-tag");
                    entry.Item.Add(heatTag);
                    entry.HeatTag = heatTag;
                }
                entry.HeatTag.text = GameText.Get("signal.list.overheat_tag");
                entry.Item.EnableInClassList("cmd-candidate-item-hot", over);
                entry.Button.EnableInClassList("cmd-candidate-btn-hot", over);
            }
        }

        private static bool TryGetHeat(int logicId, out float heat, out bool overheated)
        {
            heat = 0f;
            overheated = false;
            if (!MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) || rec == null)
            {
                return false;
            }
            Campaign.Combat.CombatSite site = Campaign.Combat.CombatSites.Get(rec.RegionId);
            if (site != null && site.TryGetMachineHeat(logicId, out heat, out overheated))
            {
                return true;
            }
            heat = rec.WeaponHeat;
            overheated = rec.IsWeaponOverheated;
            return true;
        }

        /// <summary>自检：机器列表里这台机器是否带“◇口”（带接入口）标记。</summary>
        public bool CandidateShowsPort(int logicId) =>
            _candidateEntries.TryGetValue(logicId, out CandidateEntry e) && e.Button != null && e.Button.ClassListContains("cmd-candidate-btn-port");

        /// <summary>自检：机器列表里这台机器是否带“过热”标记。</summary>
        public bool CandidateShowsOverheat(int logicId) =>
            _candidateEntries.TryGetValue(logicId, out CandidateEntry e) && e.Button != null && e.Button.ClassListContains("cmd-candidate-btn-hot");

        /// <summary>自检：受控标签文字（“接入：ERC-003 #5”/“战略视角”）。</summary>
        public string ControlledLabelText => _controlledUnitLabel?.text ?? string.Empty;

        /// <summary>自检：机器列表里这台机器是否带“覆盖外”标记。</summary>
        public bool CandidateShowsOutOfCoverage(int logicId) =>
            _candidateEntries.TryGetValue(logicId, out CandidateEntry e) && e.Button != null && e.Button.ClassListContains("cmd-candidate-btn-nolink");

        /// <summary>候选按钮上次刷新安全模式标记时的状态键（LogicId → 键）。</summary>
        private readonly Dictionary<int, int> _safeTagKeys = new Dictionary<int, int>(8);

        /// <summary>自检：机器列表里这台机器的按钮是否带安全模式标记。</summary>
        public bool CandidateShowsSafeMode(int logicId) =>
            _candidateEntries.TryGetValue(logicId, out CandidateEntry e) && e.Button != null && e.Button.ClassListContains("cmd-candidate-btn-safe");

        /// <summary>自检 / 冒烟：机器列表里这台机器那一行（挂着悬停提示的元素；模拟悬停对它派发指针进入）。</summary>
        public VisualElement CandidateTooltipTarget(int logicId) =>
            _candidateEntries.TryGetValue(logicId, out CandidateEntry e) ? e.Item : null;

        /// <summary>ER5-INT-01：E 交互主候选提示（动词 + 当前按键名，随重绑动态拼接，不写死"按 E"）+
        /// 按住/点击进度条 + 完成/拒绝字幕。没有主候选或没有受控机时整块隐藏——不占战略视角的屏幕。</summary>
        private void RefreshInteractHud()
        {
            RegionInteractionSystem interact = ActiveInteraction();
            if (_interactPromptLabel == null)
            {
                return;
            }

            if (interact == null)
            {
                if (!string.Equals(_lastInteractPrompt, string.Empty, System.StringComparison.Ordinal))
                {
                    _lastInteractPrompt = string.Empty;
                    _interactPromptLabel.text = string.Empty;
                }
                if (_interactProgressTrack != null && (!_hasInteractProgressVisible || _lastInteractProgressVisible))
                {
                    _hasInteractProgressVisible = true;
                    _lastInteractProgressVisible = false;
                    _interactProgressTrack.style.display = DisplayStyle.None;
                }
                if (!string.Equals(_lastInteractSubtitle, string.Empty, System.StringComparison.Ordinal))
                {
                    _lastInteractSubtitle = string.Empty;
                    _interactSubtitleLabel.text = string.Empty;
                }
                _hasInteractCandidateState = false;
                return;
            }

            RegionInteractCandidate candidate = interact.PrimaryCandidate;
            RegionInteractFailure failure = interact.LastFailure;
            string failureText = interact.LastFailureText;
            string keyLabel = candidate != null ? RegionInteractionSystem.InteractKeyLabel : null;
            KeyCode mouseKey = candidate != null ? InputRouter.InteractMouseKey : KeyCode.None;
            GameLanguage lang = GameText.Language;

            if (!_hasInteractCandidateState
                || !ReferenceEquals(candidate, _lastInteractCandidate)
                || failure != _lastInteractFailure
                || !string.Equals(failureText, _lastInteractFailureText, System.StringComparison.Ordinal)
                || !string.Equals(keyLabel, _lastInteractKeyLabel, System.StringComparison.Ordinal)
                || mouseKey != _lastInteractMouseKey
                || lang != _lastInteractLanguage)
            {
                _hasInteractCandidateState = true;
                _lastInteractCandidate = candidate;
                _lastInteractFailure = failure;
                _lastInteractFailureText = failureText;
                _lastInteractKeyLabel = keyLabel;
                _lastInteractMouseKey = mouseKey;
                _lastInteractLanguage = lang;

                string nextPrompt;
                if (candidate != null)
                {
                    string verb = candidate.HoldSeconds > 0.0001f ? GameText.Get("region.cmd.hold") : GameText.Get("region.cmd.press");
                    // FG15-UX-02（FGT-UX-008）：鼠标中键与交互键等价，提示里一并写出。
                    nextPrompt = $"{verb} {keyLabel} / {InputDisplay.Key(mouseKey)} {candidate.ActionVerb}";
                }
                else if (failure != RegionInteractFailure.None && failure != RegionInteractFailure.NoControlledUnit)
                {
                    nextPrompt = InteractFailureText(failure, failureText);
                }
                else
                {
                    nextPrompt = string.Empty;
                }
                if (!string.Equals(_lastInteractPrompt, nextPrompt, System.StringComparison.Ordinal))
                {
                    _lastInteractPrompt = nextPrompt;
                    _interactPromptLabel.text = nextPrompt;
                }
            }

            if (_interactProgressTrack != null)
            {
                bool showProgress = candidate != null && candidate.HoldSeconds > 0.0001f && interact.Progress01 > 0f;
                if (!_hasInteractProgressVisible || showProgress != _lastInteractProgressVisible)
                {
                    _hasInteractProgressVisible = true;
                    _lastInteractProgressVisible = showProgress;
                    _interactProgressTrack.style.display = showProgress ? DisplayStyle.Flex : DisplayStyle.None;
                }
                if (showProgress && _interactProgressFill != null)
                {
                    float pct = interact.Progress01 * 100f;
                    if (Mathf.Abs(pct - _lastInteractProgressPct) > 0.1f)
                    {
                        _lastInteractProgressPct = pct;
                        _interactProgressFill.style.width = new Length(pct, LengthUnit.Percent);
                    }
                }
            }

            string subtitle = interact.LastSubtitle ?? string.Empty;
            if (!string.Equals(_lastInteractSubtitle, subtitle, System.StringComparison.Ordinal))
            {
                _lastInteractSubtitle = subtitle;
                _interactSubtitleLabel.text = subtitle;
            }
        }

        private static string InteractFailureText(RegionInteractFailure failure, string detail)
        {
            switch (failure)
            {
                case RegionInteractFailure.OutOfRange: return GameText.Get("region.cmd.too_far_away_to");
                case RegionInteractFailure.Occluded: return GameText.Get("region.cmd.line_of_sight_blocked");
                case RegionInteractFailure.CargoFull: return detail ?? GameText.Get("region.cmd.cargo_hold_or_storage");
                case RegionInteractFailure.MachineLostControl: return GameText.Get("region.cmd.signal_lost_the_machine");
                case RegionInteractFailure.ModalBlocked: return string.Empty; // 模态打开时不必再提示世界交互。
                case RegionInteractFailure.TargetGone: return detail ?? GameText.Get("region.cmd.the_target_is_no");
                default: return string.Empty;
            }
        }

        private void OnDestroy()
        {
            if (_registeredPanel != null)
            {
                Common.UiWindowFocus.UnregisterPanel(_registeredPanel);
                _registeredPanel = null;
            }
            if (_visualTree != null)
            {
                GameModule.Resource.UnloadAsset(_visualTree);
                _visualTree = null;
            }
            if (_panelSettings != null)
            {
                GameModule.Resource.UnloadAsset(_panelSettings);
                _panelSettings = null;
            }
        }
    }
}
