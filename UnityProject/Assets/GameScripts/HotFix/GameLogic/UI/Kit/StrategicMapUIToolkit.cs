using System;
using System.Collections.Generic;
using System.Globalization;
using GameLogic.Campaign;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Settings;
using GameLogic.Stage;
using GameLogic.View;
using TEngine;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.UI.Kit
{
    /// <summary>
    /// FG3-GEN-01（FGR-GEN-080 连续缩放的战略地图；FG17 第 4 节“战略地图支持玩家自定义标记和备注”；DEBT-FG0ARCH01-08）：战略地图（UI Toolkit）。
    ///
    /// - 打开：战略视角已经缩到最远（camera.zoom_max_ortho）后再拉远（<see cref="CameraDirector.ZoomOutOverflowEvent"/>），或按地图键（默认 M）。
    ///   打开时以镜头焦点为中心，比例（每个屏幕像素多少格）= 镜头最远缩放时的比例 × map.open_view_scale（约多拉远一格滚轮）；
    ///   地图最近的比例 = 镜头最远时的比例，再拉近就关掉回到镜头——从镜头到地图的比例是连续的（没有镜头的编辑模式自检用 map.cells_per_pixel_min 兜底）。
    /// - 底图：已探索区域的地形与污染（生成器采样，Burst 工作线程画）；未探索是迷雾（暗色棋盘纹）。
    /// - 矢量层：阵营领地圈（按幕显示）与危害带、信号覆盖圈（断开的红色）、突袭路线（已探索区域里的）、镜头视野框。
    /// - 图标（按类型筛选，筛选与小地图共用）：归还核心、己方建筑群 / 前哨站（<see cref="WorldMapOwnClusters"/>）、据点（已探索）、遗迹点（已探索）、
    ///   起始区资源点、突袭（已探索区域里的）、玩家标记；
    ///   远征队目前是独立地点（Demo 远征，DEBT-FG0ARCH01-01），任务点属于 FG8——见 DEBT-FG3GEN01-06。
    /// - 操作：滚轮缩放（以光标为中心）、左键拖动平移、左键单击飞过去（镜头过渡 camera.fly_seconds = 0.5 秒）并关地图、点标记选中编辑备注、
    ///   右键加标记（上限 map.marker_max），Esc / 地图键 / 关闭按钮关掉。
    /// 模态（地图盖住世界，但世界照常运行、不暂停）。开着时每帧 O(图标数)（上限 map.max_icons），模型按真实时间 5 次 / 秒刷新；关着时 O(1)。
    /// </summary>
    public sealed class StrategicMapUIToolkit : UiKitPanelHost
    {
        public const int Order = 30050;
        private const float ModelRefreshSeconds = 0.2f;
        private const float DragThresholdPx = 5f;

        public static StrategicMapUIToolkit Instance { get; private set; }
        public static bool IsOpen { get; private set; }
        private static bool _pendingOpen;

        private VisualElement _root;
        private Label _title;
        private Label _scale;
        private Button _close;
        /// <summary>FG8-EXP-01 修复轮（卡片结果“从战略地图编成远征队”）：标题栏“编成远征队”按钮。</summary>
        private Button _composeExpedition;
        private Button _outposts;
        private readonly Button[] _filters = new Button[9]; // FG8-LOOT-03：第 9 个 = 地上的战利品
        private VisualElement _canvas;
        private VisualElement _textureLayer;
        private VisualElement _vector;
        private VisualElement _iconLayer;
        private Label _iconCount;
        private VisualElement _markerEditor;
        private Label _markerTitle;
        private TextField _markerNote;
        private Button _markerDelete;
        private Label _feedback;
        private Label _hint;
        // FG7-ENV-05：遗迹面板、悬停说明、危害图例。
        private VisualElement _relicEditor;
        private Label _relicTitle;
        private Label _relicBody;
        private Button _relicRecover;
        private Button _relicRecoverAll;
        private Label _hover;
        private Label _legendTitle;
        private Label _legendHint;
        private readonly VisualElement[] _legendRows = new VisualElement[4];
        private readonly VisualElement[] _legendSwatches = new VisualElement[4];
        private readonly Label[] _legendNames = new Label[4];
        private string _selectedRelic;

        private WorldMapIconPool _icons;
        private readonly WorldMapModel _model = new WorldMapModel();
        private WorldMapTexture _texture;
        private WorldMapView _view;
        private float _nextModel;
        private int _modelKey;
        // FG7-ENV-05 审查修复（P2，帧率下限 120）：平移 / 缩放时模型每帧重建，可回收遗迹数（O(已发现遗迹 ×（已探索圆 + 已回收 + 工单）)）不跟着每帧重算——
        // 按探索域版本号缓存，最多每 ModelRefreshSeconds 重算一次（工单被取消 / 完工这类不改版本号的变化在一个节流周期内跟上）；打开地图、点按钮时强制重算。
        private CampaignState _recoverableState;
        private int _recoverableRevision = int.MinValue;
        private float _recoverableAt = float.NegativeInfinity;
        private int _recoverableCount;
        // 图例跟着探索域版本号刷新：第二幕领地在地图开着时被揭开，图例行马上补上领地名。
        private int _legendRevision = int.MinValue;
        private string _selectedMarker;
        private readonly Vector2[] _cameraQuad = new Vector2[4];
        private readonly Vector2[] _farCameraQuad = new Vector2[4];
        private bool _hasCameraQuad;
        /// <summary>本次打开时算出的“地图最近”比例（每个画布像素多少格）= 镜头最远缩放时的比例；0 = 没有镜头，用表里的兜底值。</summary>
        private double _minCellsPerCanvasPixel;

        private bool _pointerDown;
        private int _pointerButton;
        private Vector2 _pointerStart;
        private bool _dragging;
        // FG15-UX-01（DEBT-FG8EXP01-10）：Shift + 左键拖动 = 框选家园里的机器，“编成远征队”带入派遣准备面板。
        private bool _boxSelecting;
        private VisualElement _selectBox;
        private readonly List<int> _mapSelection = new List<int>(16);

        /// <summary>地图上框选中的机器（LogicId 升序；关地图 / 编成后清空）。</summary>
        public IReadOnlyList<int> MapSelection => _mapSelection;
        private double _dragCenterX;
        private double _dragCenterY;

        protected override string UxmlLocation => "StrategicMap";
        protected override int SortingOrder => Order;
        protected override bool LazyLoad => true;

        // ── 自检读点 ──
        public bool PanelVisible => _root != null && !_root.ClassListContains("uk-hidden");
        public WorldMapView View => _view;
        public WorldMapModel Model => _model;
        public WorldMapTexture MapTexture => _texture;
        public int VisibleIconCount => _icons?.VisibleCount ?? 0;
        public VisualElement IconAt(int i) => _icons?.IconAt(i);
        public string SelectedMarker => _selectedMarker;
        public string FeedbackText => _feedback?.text ?? string.Empty;
        public Button FilterButton(WorldMapLayer layer) => _filters[(int)layer];
        public VisualElement Canvas => _canvas;
        public TextField MarkerNoteField => _markerNote;
        public Button MarkerDeleteButton => _markerDelete;
        public string SelectedRelic => _selectedRelic;
        public bool RelicPanelVisible => _relicEditor != null && !_relicEditor.ClassListContains("uk-hidden");
        public string RelicPanelText => (_relicTitle?.text ?? string.Empty) + "\n" + (_relicBody?.text ?? string.Empty);
        public Button RelicRecoverButton => _relicRecover;
        public Button RelicRecoverAllButton => _relicRecoverAll;
        public string HoverText => _hover?.text ?? string.Empty;
        public int LegendRowsVisible
        {
            get
            {
                int n = 0;
                foreach (VisualElement r in _legendRows)
                {
                    n += r != null && !r.ClassListContains("uk-hidden") ? 1 : 0;
                }
                return n;
            }
        }
        public string LegendText(int i) => i >= 0 && i < _legendNames.Length && _legendNames[i] != null ? _legendNames[i].text : string.Empty;
        public Color LegendColor(int i) => i >= 0 && i < _legendSwatches.Length && _legendSwatches[i] != null ? _legendSwatches[i].style.backgroundColor.value : Color.clear;
        public static int OpenCount { get; private set; }
        public static int FlyCount { get; private set; }

        /// <summary>自检：编辑模式下没有载入的地点，打开后不自动收起。</summary>
        public static bool InWorldOverrideForTests;

        [NonSerialized] private bool _listening;

        private void Awake()
        {
            Instance = this;
            if (!_listening)
            {
                _listening = true;
                GameEvent.AddEventListener(CameraDirector.ZoomOutOverflowEvent, OnZoomOverflow);
            }
        }

        protected override void OnDestroy()
        {
            if (_listening)
            {
                _listening = false;
                GameEvent.RemoveEventListener(CameraDirector.ZoomOutOverflowEvent, OnZoomOverflow);
            }
            if (IsOpen && Instance == this)
            {
                SetOpen(false);
            }
            _texture?.Dispose();
            _texture = null;
            if (Instance == this)
            {
                Instance = null;
            }
            base.OnDestroy();
        }

        private void OnZoomOverflow()
        {
            WorldCameraProfile camProfile = WorldView.ObservedSite?.CameraProfile;
            if (camProfile != null && camProfile.UseTrueAltitudeZoom && camProfile.EnableOrbitalZoom)
            {
                return; // 启用全尺度真高度穿云轨道缩放时，不让战略图抢占滚轮溢出事件（保留快捷键 M 与按钮打开）
            }
            if (!IsOpen && CanOpen())
            {
                Open();
            }
        }

        public static void Open()
        {
            if (Instance == null || Instance._root == null)
            {
                _pendingOpen = true;
                Instance?.EnsureLoaded();
                return;
            }
            Instance.SetOpen(true);
        }

        private static bool _hasPendingCenter;
        private static double _pendingCenterX;
        private static double _pendingCenterY;

        /// <summary>FG5-RND-05（情报面板“在地图上查看”）：打开地图并以 (<paramref name="x"/>, <paramref name="y"/>)（格）为中心；已开着就移过去。
        /// 视野至少放得下 <paramref name="minHalfWidth"/> 格（突袭预报箭头整支都看得到）。</summary>
        public static void OpenCentered(double x, double y, double minHalfWidth)
        {
            _hasPendingCenter = true;
            _pendingCenterX = x;
            _pendingCenterY = y;
            _pendingMinHalf = minHalfWidth;
            if (IsOpen && Instance != null)
            {
                Instance.ApplyPendingCenter();
                return;
            }
            Open();
        }

        private static double _pendingMinHalf;

        private void ApplyPendingCenter()
        {
            if (!_hasPendingCenter)
            {
                return;
            }
            _hasPendingCenter = false;
            _view.CenterX = _pendingCenterX;
            _view.CenterY = _pendingCenterY;
            _view.HalfWidth = Math.Max(_view.HalfWidth, _pendingMinHalf);
            ClampZoom();
            _modelKey = 0;
        }

        /// <summary>自检读点：当前视图中心与半宽（格）。</summary>
        public double ViewCenterX => _view.CenterX;
        public double ViewCenterY => _view.CenterY;
        public double ViewHalfWidth => _view.HalfWidth;

        public static void Close()
        {
            _pendingOpen = false;
            _hasPendingCenter = false;
            if (Instance != null)
            {
                Instance.ClearPendingChildParent();
                if (IsOpen || Instance.IsReady)
                {
                    Instance.SetOpen(false);
                }
            }
        }

        // ── FG8-DROP-01（FGU-46 目标选择）：选点模式——投送站面板“在地图上选落点 / 回收点…”打开地图，悬停写预览（距离 / 飞行时间 / 燃油 / 能不能降落），
        // 左键选定（回到面板），右键 / Esc / 关闭取消（也回到面板）。选点模式下不飞镜头、不加标记。──
        private static string _pickHintKey;
        private static Func<Vector2, string> _pickPreview;
        private static Action<Vector2> _pickDone;
        private static Action _pickCancel;
        private static Vector2Int _pickHoverCell = new Vector2Int(int.MinValue, int.MinValue);

        /// <summary>选点模式进行中（自检读）。</summary>
        public static bool PickActive => _pickDone != null;
        public static int PickCount { get; private set; }

        /// <summary>打开地图进入选点模式，以 <paramref name="center"/> 为中心（视野放得下大半个投送距离）。</summary>
        public static void BeginPick(string hintKey, Vector2 center, Func<Vector2, string> preview, Action<Vector2> onPick, Action onCancel)
        {
            _pickHintKey = hintKey;
            _pickPreview = preview;
            _pickDone = onPick;
            _pickCancel = onCancel;
            _pickHoverCell = new Vector2Int(int.MinValue, int.MinValue);
            OpenCentered(center.x, center.y, Math.Max(200.0, Campaign.Regions.DropPodService.RangeCells * 0.6));
            if (Instance != null && IsOpen)
            {
                Instance.RefreshTexts();
            }
            else if (Instance != null && Instance._root != null)
            {
                EndPick(cancelled: true); // 地图打不开（没有星球世界 / 不在世界里）：直接回到面板
            }
        }

        /// <summary>整体收起世界界面（回主菜单 / 读档 / 失败页）时调：清掉选点状态、不执行取消回调（不会在拆场途中把投送站面板重新打开）。</summary>
        public static void ClearPick() => EndPick(cancelled: false);

        private static void EndPick(bool cancelled)
        {
            Action cancel = _pickCancel;
            _pickHintKey = null;
            _pickPreview = null;
            _pickDone = null;
            _pickCancel = null;
            if (cancelled)
            {
                cancel?.Invoke();
            }
        }

        /// <summary>选点模式下点了画布上一点：退出选点、关地图、把这一格交给面板。自检与指针同一入口。</summary>
        public void PickAt(Vector2 canvasPoint)
        {
            Action<Vector2> done = _pickDone;
            if (done == null)
            {
                return;
            }
            Vector2 cell = _view.ToCell(canvasPoint);
            _pickDone = null;
            _pickCancel = null;
            _pickPreview = null;
            _pickHintKey = null;
            PickCount++;
            SetOpen(false);
            done(cell);
        }

        /// <summary>自检：某一格在画布上的坐标（选点 / 悬停按格算）。</summary>
        public Vector2 CanvasOf(Vector2 cell) => _view.ToCanvas(cell.x, cell.y);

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
            _root = root.Q<VisualElement>("MapRoot");
            _title = root.Q<Label>("MapTitle");
            _scale = root.Q<Label>("MapScale");
            _close = root.Q<Button>("MapClose");
            for (int i = 0; i < _filters.Length; i++)
            {
                _filters[i] = root.Q<Button>("MapFilter" + i.ToString(CultureInfo.InvariantCulture));
                WorldMapLayer layer = (WorldMapLayer)i;
                _filters[i].clicked += () => ToggleFilter(layer);
            }
            _canvas = root.Q<VisualElement>("MapCanvas");
            _textureLayer = root.Q<VisualElement>("MapTexture");
            _vector = root.Q<VisualElement>("MapVector");
            _iconLayer = root.Q<VisualElement>("MapIcons");
            _iconCount = root.Q<Label>("MapIconCount");
            _markerEditor = root.Q<VisualElement>("MarkerEditor");
            _markerTitle = root.Q<Label>("MarkerTitle");
            _markerNote = root.Q<TextField>("MarkerNote");
            _markerNote.maxLength = WorldMapMarkers.NoteMaxLength; // 输入上限与存档一致（超长部分不会“打了却存不进去”）
            _markerDelete = root.Q<Button>("MarkerDelete");
            _feedback = root.Q<Label>("MapFeedback");
            _hint = root.Q<Label>("MapHint");
            _relicEditor = root.Q<VisualElement>("RelicEditor");
            _relicTitle = root.Q<Label>("RelicTitle");
            _relicBody = root.Q<Label>("RelicBody");
            _relicRecover = root.Q<Button>("RelicRecover");
            _hover = root.Q<Label>("MapHover");
            _legendTitle = root.Q<Label>("HazardLegendTitle");
            _legendHint = root.Q<Label>("HazardLegendHint");
            for (int i = 0; i < _legendRows.Length; i++)
            {
                string n = i.ToString(CultureInfo.InvariantCulture);
                _legendRows[i] = root.Q<VisualElement>("HazardRow" + n);
                _legendSwatches[i] = root.Q<VisualElement>("HazardSwatch" + n);
                _legendNames[i] = root.Q<Label>("HazardName" + n);
            }
            _relicRecover.clicked += () => RecoverSelectedRelic();
            _relicRecoverAll = root.Q<Button>("RelicRecoverAll");
            _relicRecoverAll.clicked += () => RecoverAllRelics();
            _icons = new WorldMapIconPool(_iconLayer, labels: true);
            _texture ??= new WorldMapTexture(Mathf.Max(64, (int)GridContent.Tuning("map.texture_size")));
            _close.clicked += () => SetOpen(false);
            _composeExpedition = root.Q<Button>("MapComposeExpedition");
            _selectBox = root.Q<VisualElement>("MapSelectBox");
            _composeExpedition.clicked += ComposeExpedition;
            _composeExpedition.tooltip = GameText.Get("ui.map.select_hint"); // 告诉玩家地图上能框选机器
            _outposts = root.Q<Button>("MapOutposts");
            if (_outposts != null)
            {
                _outposts.clicked += OpenOutposts;
            }
            _markerDelete.clicked += DeleteSelectedMarker;
            _markerNote.RegisterValueChangedCallback(evt => SetSelectedMarkerNote(evt.newValue));
            _vector.generateVisualContent += ctx => WorldMapVectorLayer.Draw(ctx, _model, _view, _hasCameraQuad ? _cameraQuad : null);
            _canvas.RegisterCallback<WheelEvent>(OnWheel);
            _canvas.RegisterCallback<PointerDownEvent>(OnPointerDown);
            _canvas.RegisterCallback<PointerMoveEvent>(OnPointerMove);
            _canvas.RegisterCallback<PointerUpEvent>(OnPointerUp);
            _canvas.RegisterCallback<GeometryChangedEvent>(_ => SyncCanvasSize());
        }

        /// <summary>有没有可以显示的星球世界（战役在跑、生成器世界）。</summary>
        private static bool CanOpen()
        {
            CampaignState s = CampaignSession.Current;
            return HasWorldMap(s) && (GameRoot.AnyRegionActive || InWorldOverrideForTests);
        }

        /// <summary>这份战役有没有战略地图：生成器世界（v1 起）有；旧版本原型地形（生成器版本 0）没有——地图键回退打开任务日志（兼战役地图）。</summary>
        public static bool HasWorldMap(CampaignState state) => state != null && WorldGenService.ContextFor(state) != null;

        /// <summary>FG8-EXP-01 修复轮（卡片结果“从战略地图编成远征队”）：打开派遣准备面板（目的地在面板里指定），并收起地图。
        /// 派遣准备面板只在家园里可开；不在家园时按钮显示“回家园后可用”（原因写在按钮上，B06）。</summary>
        /// <summary>FG8-OUT-01（FGU-47）：地图上的“前哨站”按钮——收起地图（整页）再打开前哨站总览。</summary>
        public void OpenOutposts()
        {
            SetOpen(false);
            OutpostOverviewPanelUIToolkit.Open();
        }

        private void ComposeExpedition()
        {
            HomeValleyController hv = GameRoot.HomeValley;
            if (hv == null || !hv.IsActive)
            {
                return;
            }
            // FG8-EXP-01 Opus 返工：地图上没有机器选中（DEBT-FG8EXP01-10），交空名单＝按常规预选；面板已开时不动当前勾选。
            // 返工第 2 轮：先收起地图（整页）再打开派遣准备面板（同名册入口，派遣准备面板收到请求时当即入 Esc 栈）。
            SetOpen(false);
            hv.SetExpeditionPrepPanelOpen(true);
            // FG15-UX-01（DEBT-FG8EXP01-10）：地图上框选了机器 → 带入这份名单（面板照常先过滤、写明被略过的）；没框选 = 按常规预选。
            ExpeditionTeamService.RequestCompose(_mapSelection.Count > 0 ? new List<int>(_mapSelection) : null);
            _mapSelection.Clear();
        }

        /// <summary>
        /// FG15-UX-01（DEBT-FG8EXP01-10）：框选画布上 <paramref name="a"/>～<paramref name="b"/> 矩形里的家园机器（存活、在家园所在星球表面、不在工厂里），替换当前地图选择。
        /// 返回选中台数；一台都没框到时写明原因。指针与自检同一入口。O(机器数)，只在松开鼠标时跑一次。
        /// </summary>
        public int BoxSelectMachines(Vector2 a, Vector2 b)
        {
            _mapSelection.Clear();
            Vector2 c0 = _view.ToCell(a);
            Vector2 c1 = _view.ToCell(b);
            float minX = Mathf.Min(c0.x, c1.x), maxX = Mathf.Max(c0.x, c1.x), minY = Mathf.Min(c0.y, c1.y), maxY = Mathf.Max(c0.y, c1.y);
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null || !m.IsAlive || m.IsInFactory || !MachineRoster.IsHome(m))
                {
                    continue;
                }
                Vector2 p = MachineRegistry.TryGetLivePosition(m.LogicId, out Vector2 live) ? live : m.WorldPosition;
                if (p.x >= minX && p.x <= maxX && p.y >= minY && p.y <= maxY)
                {
                    _mapSelection.Add(m.LogicId);
                }
            }
            _mapSelection.Sort();
            _feedback.text = _mapSelection.Count > 0
                ? GameText.Format("ui.map.select_machines", _mapSelection.Count)
                : GameText.Get("ui.map.select_none");
            Campaign.Feedback.FeedbackCues.Raise(_mapSelection.Count > 0 ? Campaign.Feedback.FeedbackCueId.CommandAck : Campaign.Feedback.FeedbackCueId.Denied);
            RefreshTexts(); // 按钮写已选台数
            return _mapSelection.Count;
        }

        private void ShowSelectBox(Vector2 a, Vector2 b)
        {
            if (_selectBox == null)
            {
                return;
            }
            _selectBox.RemoveFromClassList("uk-hidden");
            _selectBox.style.left = Mathf.Min(a.x, b.x); // 数据驱动：拖动矩形
            _selectBox.style.top = Mathf.Min(a.y, b.y);
            _selectBox.style.width = Mathf.Abs(a.x - b.x);
            _selectBox.style.height = Mathf.Abs(a.y - b.y);
        }

        public void SetOpen(bool open)
        {
            if (_root == null || open == IsOpen)
            {
                return;
            }
            if (open && !CanOpen())
            {
                return;
            }
            IsOpen = open;
            _root.EnableInClassList("uk-hidden", !open);
            if (open)
            {
                OpenCount++;
                GuidanceHooks.Raise(GuidanceHooks.StrategicMapFirstOpen);
                InputRouter.PushModal(this);
                UiEscapeStack.Push(this, () => SetOpen(false));
                _mapSelection.Clear(); // FG15-UX-01：每次打开重新框选（不跨次残留）
                _selectedMarker = null;
                _selectedRelic = null;
                _feedback.text = string.Empty;
                _hover.text = string.Empty;
                RefreshRelicPanel(forceCount: true);
                CenterOnCamera();
                ApplyPendingCenter();
                _modelKey = 0;
                _nextModel = 0f;
                RefreshTexts();
            }
            else
            {
                InputRouter.PopModal(this);
                UiEscapeStack.Remove(this);
                _pointerDown = false;
                _dragging = false;
                if (PickActive)
                {
                    EndPick(cancelled: true); // FG8-DROP-01：选点中关掉地图 = 取消，回到投送站面板
                }
            }
        }

        /// <summary>
        /// 以镜头焦点为中心打开（FGR-GEN-080 连续缩放）：地图最近的比例 = 镜头最远缩放时每个屏幕像素看到的格数（换算到画布像素），
        /// 打开时再拉远 map.open_view_scale 倍（约一格滚轮）。于是镜头最远 → 再拉远一下 → 地图，地图里拉近一下 → 回到最远的镜头，
        /// 两边的比例首尾相接，不会跳。
        /// </summary>
        private void CenterOnCamera()
        {
            GridCell c = WorldView.PlanetFocusCell;
            SyncCanvasSize();
            WorldVectorQuad(out _);
            _minCellsPerCanvasPixel = CameraFarCellsPerCanvasPixel();
            _view.CenterX = c.X;
            _view.CenterY = c.Y;
            _view.HalfWidth = MinHalfWidth * Math.Max(1.0, GridContent.Tuning("map.open_view_scale"));
            ClampZoom();
        }

        /// <summary>
        /// 镜头最远缩放时每个画布像素对应多少格，正交与透视都按最远视口射线与地面的交点计算。
        /// 屏幕像素 → 画布像素按面板根节点宽度换算；算不出时返回 0，使用表中兜底值。
        /// </summary>
        private double CameraFarCellsPerCanvasPixel()
        {
            Camera cam = WorldView.Camera;
            if (!_hasCameraQuad || cam == null || cam.orthographicSize <= 0.01f || cam.pixelWidth < 1
                || !WorldMapVectorLayer.CameraGroundQuad(cam, _farCameraQuad, CameraDirector.MaxStrategyOrthographicSize))
            {
                return 0.0;
            }
            float panelWidth = _canvas?.panel?.visualTree?.layout.width ?? 0f;
            if (!(panelWidth > 1f))
            {
                return 0.0;
            }
            double farWidth = Vector2.Distance(_farCameraQuad[0], _farCameraQuad[1]);
            double cellsPerScreenPixel = farWidth / cam.pixelWidth;
            double screenPixelsPerCanvasPixel = cam.pixelWidth / (double)panelWidth;
            return cellsPerScreenPixel * screenPixelsPerCanvasPixel;
        }

        /// <summary>自检 / 冒烟读点：本次打开时的“地图最近”比例（每个画布像素多少格），0 = 用表里的兜底值。</summary>
        public double MinCellsPerCanvasPixel => _minCellsPerCanvasPixel;

        private bool WorldVectorQuad(out float halfWidth)
        {
            halfWidth = 0f;
            _hasCameraQuad = WorldMapVectorLayer.CameraGroundQuad(WorldView.Camera, _cameraQuad);
            if (!_hasCameraQuad)
            {
                return false;
            }
            float minX = float.MaxValue, maxX = float.MinValue;
            foreach (Vector2 p in _cameraQuad)
            {
                minX = Mathf.Min(minX, p.x);
                maxX = Mathf.Max(maxX, p.x);
            }
            halfWidth = (maxX - minX) * 0.5f;
            return halfWidth > 0f;
        }

        private void SyncCanvasSize()
        {
            if (_canvas == null)
            {
                return;
            }
            Rect r = _canvas.contentRect;
            if (r.width > 1f && r.height > 1f)
            {
                // 画布尺寸变了（第一次打开时布局晚一帧、改分辨率）：按比例调半宽，保持“每个画布像素多少格”不变——比例不因布局而跳。
                if (_view.CanvasWidth > 1f && Math.Abs(r.width - _view.CanvasWidth) > 0.5f)
                {
                    _view.HalfWidth *= r.width / _view.CanvasWidth;
                }
                _view.CanvasWidth = r.width;
                _view.CanvasHeight = r.height;
            }
            else if (_view.CanvasWidth < 1f)
            {
                _view.CanvasWidth = 800f;
                _view.CanvasHeight = 600f;
            }
        }

        private double MinHalfWidth => (_minCellsPerCanvasPixel > 0.0 ? _minCellsPerCanvasPixel : GridContent.Tuning("map.cells_per_pixel_min")) * Math.Max(1f, _view.CanvasWidth) * 0.5;
        private double MaxHalfWidth => GridContent.Tuning("map.cells_per_pixel_max") * Math.Max(1f, _view.CanvasWidth) * 0.5;

        private void ClampZoom()
        {
            _view.HalfWidth = Math.Max(MinHalfWidth, Math.Min(MaxHalfWidth, _view.HalfWidth));
        }

        private void RefreshTexts()
        {
            _title.text = GameText.Get("ui.map.title");
            _close.text = GameText.Get("ui.map.close");
            _markerDelete.text = GameText.Get("ui.map.marker_delete");
            _hint.text = PickActive && !string.IsNullOrEmpty(_pickHintKey) ? GameText.Get(_pickHintKey) : InputDisplay.ExpandActionTokens(GameText.Get("ui.map.hint"));
            if (_outposts != null)
            {
                _outposts.text = InputDisplay.ExpandActionTokens(GameText.Get("outpost.map.button")); // FG8-OUT-01
            }
            if (_composeExpedition != null)
            {
                // 派遣准备面板只在家园可开：不在家园时按钮置灰，并在按钮文字上写明原因（B06“不能做要给原因”）。
                HomeValleyController hv = GameRoot.HomeValley;
                bool atHome = hv != null && hv.IsActive;
                _composeExpedition.text = !atHome ? GameText.Get("exp.compose.button_home_only")
                    : _mapSelection.Count > 0 ? GameText.Format("exp.compose.button_selected", _mapSelection.Count) : GameText.Get("exp.compose.button");
                _composeExpedition.SetEnabled(atHome);
            }
            for (int i = 0; i < _filters.Length; i++)
            {
                WorldMapLayer layer = (WorldMapLayer)i;
                bool on = WorldMapFilters.IsOn(layer);
                string name = GameText.Get(WorldMapFilters.TextKey(layer));
                _filters[i].text = on ? "▸ " + name : name;
                _filters[i].EnableInClassList("wg-filter-off", !on);
            }
            RefreshLegend();
        }

        /// <summary>FG7-ENV-05（FGR-ENV-060“危害区在地图上有明确标记和图例”）：每种危害一行——颜色块 + “名称（所在领地）”；颜色之外写名称（B15）。
        /// 审查修复（P2，FGR-GEN-022 不剧透）：地图上还不显示的领地（后幕、玩家没亲自探索到）只写危害名，不写领地名——与地图圈、悬停的隐藏规则同一个判定。</summary>
        private void RefreshLegend()
        {
            _legendTitle.text = GameText.Get("ui.map.legend.title");
            _legendHint.text = GameText.Get("ui.map.legend.hint");
            _legendRevision = Campaign.Env.HomeExplorationService.Revision;
            IReadOnlyList<GameConfig.fg.Hazard> rows = Campaign.Env.HomeExplorationService.Hazards;
            CampaignState state = CampaignSession.Current;
            WorldPlan plan = state != null ? WorldGenService.PlanFor(state) : null;
            for (int i = 0; i < _legendRows.Length; i++)
            {
                bool show = i < rows.Count;
                _legendRows[i].EnableInClassList("uk-hidden", !show);
                if (!show)
                {
                    continue;
                }
                GameConfig.fg.Hazard h = rows[i];
                PlannedTerritory t = plan?.Find(h.TerritoryId);
                _legendSwatches[i].style.backgroundColor = Campaign.Env.HomeExplorationService.HazardColor(h); // 数据驱动的运行时颜色（表里的图例色）
                _legendNames[i].text = t != null && Campaign.Env.HomeExplorationService.TerritoryVisible(state, t)
                    ? Campaign.Env.HomeExplorationService.HazardTitleZone(h, t)
                    : GameText.Get(h.NameKey);
            }
        }

        public void ToggleFilter(WorldMapLayer layer)
        {
            WorldMapFilters.Toggle(layer);
            _modelKey = 0;
            RefreshTexts();
        }

        private void Update()
        {
            bool inWorld = CampaignSession.Current != null && (GameRoot.AnyRegionActive || InWorldOverrideForTests);
            if (!IsOpen)
            {
                // 地图键（默认 M）在世界里打开地图；上面盖着更高层的模态面板时不在它下面开一个看不见的。
                // 旧版本原型地形的存档没有战略地图：不读地图键，留给任务日志（MissionLogUIToolkit 回退打开任务日志）。
                if (inWorld && !AnyModalAbove(Order) && HasWorldMap(CampaignSession.Current) && InputRouter.ConsumeGlobalAction(GameActionId.OpenMap))
                {
                    Open();
                }
                return;
            }
            if (!inWorld)
            {
                SetOpen(false);
                return;
            }
            // 地图自己是模态：开着时地图键要允许在模态期间读取（上面再盖着别的面板时不关）。
            if (!AnyModalAbove(Order) && InputRouter.ConsumeGlobalAction(GameActionId.OpenMap, allowDuringModal: true))
            {
                SetOpen(false);
                return;
            }
            Tick(force: false);
        }

        /// <summary>每帧：同步画布尺寸、底图、模型（节流）、图标与矢量层。自检可直接调用（<paramref name="force"/> = 不节流）。</summary>
        public void Tick(bool force)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            SyncCanvasSize();
            _texture.Tick(state, _view, force || !_texture.Painted);
            PlaceTexture();
            float now = Time.realtimeSinceStartup;
            int key = HashCode.Combine(Math.Round(_view.CenterX, 1), Math.Round(_view.CenterY, 1), Math.Round(_view.HalfWidth, 1), _view.CanvasWidth, _view.CanvasHeight,
                WorldMapFilters.Revision, HashCode.Combine(WorldMapMarkers.Revision, (int)GameText.Language, Campaign.Economy.IntelService.Revision, Campaign.Env.HomeExplorationService.Revision,
                    Campaign.Regions.DropPodService.Revision, PickActive,
                    HashCode.Combine(Campaign.CampaignObjectiveTracker.QuestRevision, Campaign.Env.CaravanService.Revision, Campaign.Env.FactionClashService.Revision, Campaign.Env.RelicAwakenService.Revision)));
            if (force || key != _modelKey || now >= _nextModel)
            {
                _modelKey = key;
                _nextModel = now + ModelRefreshSeconds;
                WorldVectorQuad(out _);
                _model.Collect(state, _view, Mathf.Max(8, (int)GridContent.Tuning("map.max_icons")));
                _icons.Layout(_model, _view, _selectedMarker);
                _vector.MarkDirtyRepaint();
                _iconCount.text = GameText.Format("ui.map.icon_count", _icons.VisibleCount);
                double cpp = _view.CellsPerCanvasPixel;
                _scale.text = GameText.Format("ui.map.scale", cpp.ToString(cpp < 10 ? "0.0" : "0", CultureInfo.InvariantCulture));
                RefreshMarkerEditor();
                RefreshRelicPanel(forceCount: force);
                if (_legendRevision != Campaign.Env.HomeExplorationService.Revision)
                {
                    RefreshLegend();
                }
            }
        }

        /// <summary>底图按它画出来时的视图摆放（视图变了、新图还没画完时不错位）。</summary>
        private void PlaceTexture()
        {
            if (_texture.Texture == null || !_texture.Painted)
            {
                _textureLayer.style.backgroundImage = StyleKeyword.None;
                return;
            }
            WorldMapView p = _texture.PaintedView;
            Vector2 a = _view.ToCanvas(p.MinX, p.MaxY);
            Vector2 b = _view.ToCanvas(p.MaxX, p.MinY);
            _textureLayer.style.left = a.x;
            _textureLayer.style.top = a.y;
            _textureLayer.style.width = Mathf.Max(1f, b.x - a.x);
            _textureLayer.style.height = Mathf.Max(1f, b.y - a.y);
            _textureLayer.style.backgroundImage = new StyleBackground(_texture.Texture);
        }

        // ── 输入 ──

        private void OnWheel(WheelEvent evt)
        {
            ZoomAt(evt.localMousePosition, evt.delta.y > 0f ? 1 : -1);
            evt.StopPropagation();
        }

        /// <summary>以画布上一点为中心缩放一次（<paramref name="direction"/> &gt; 0 拉远）。拉近到最小比例以下 = 关地图回到镜头（连续缩放）。</summary>
        public void ZoomAt(Vector2 canvasPoint, int direction)
        {
            float factor = Mathf.Max(1.05f, GridContent.Tuning("map.zoom_factor"));
            Vector2 anchor = _view.ToCell(canvasPoint);
            double before = _view.HalfWidth;
            double target = direction > 0 ? before * factor : before / factor;
            if (direction < 0 && target < MinHalfWidth - 1e-6)
            {
                SetOpen(false); // 拉近到底：回到镜头（镜头仍在最远缩放，衔接连续）。
                return;
            }
            _view.HalfWidth = target;
            ClampZoom();
            double k = _view.HalfWidth / before;
            _view.CenterX = anchor.x + (_view.CenterX - anchor.x) * k;
            _view.CenterY = anchor.y + (_view.CenterY - anchor.y) * k;
            _modelKey = 0;
        }

        private void OnPointerDown(PointerDownEvent evt)
        {
            _pointerDown = true;
            _pointerButton = evt.button;
            _pointerStart = evt.localPosition;
            _dragging = false;
            _boxSelecting = evt.button == 0 && evt.shiftKey && !PickActive;
            _dragCenterX = _view.CenterX;
            _dragCenterY = _view.CenterY;
            _canvas.CapturePointer(evt.pointerId);
            evt.StopPropagation();
        }

        private void OnPointerMove(PointerMoveEvent evt)
        {
            if (!_pointerDown)
            {
                HoverAt(evt.localPosition); // FG7-ENV-05：没按键时指着哪里就说明哪里（危害区 / 遗迹点）。
                return;
            }
            if (_pointerButton != 0)
            {
                return;
            }
            if (_boxSelecting)
            {
                ShowSelectBox(_pointerStart, evt.localPosition);
                return;
            }
            Vector2 d = (Vector2)evt.localPosition - _pointerStart;
            if (!_dragging && d.magnitude < DragThresholdPx)
            {
                return;
            }
            _dragging = true;
            double cpp = _view.CellsPerCanvasPixel;
            _view.CenterX = _dragCenterX - d.x * cpp;
            _view.CenterY = _dragCenterY + d.y * cpp;
            _modelKey = 0;
        }

        private void OnPointerUp(PointerUpEvent evt)
        {
            if (!_pointerDown)
            {
                return;
            }
            _pointerDown = false;
            if (_canvas.HasPointerCapture(evt.pointerId))
            {
                _canvas.ReleasePointer(evt.pointerId);
            }
            if (_boxSelecting)
            {
                _boxSelecting = false;
                _selectBox?.AddToClassList("uk-hidden");
                BoxSelectMachines(_pointerStart, evt.localPosition);
                evt.StopPropagation();
                return;
            }
            if (_dragging)
            {
                _dragging = false;
                return;
            }
            if (evt.button == 1 && PickActive)
            {
                SetOpen(false); // FG8-DROP-01：选点模式下右键 = 取消
            }
            else if (evt.button == 1)
            {
                AddMarkerAt(evt.localPosition);
            }
            else if (evt.button == 0)
            {
                ClickAt(evt.localPosition);
            }
            evt.StopPropagation();
        }

        /// <summary>左键单击：点在标记上 = 选中编辑备注；否则镜头飞过去（0.5 秒）并关地图。自检与指针同一入口。</summary>
        public void ClickAt(Vector2 canvasPoint)
        {
            if (PickActive)
            {
                PickAt(canvasPoint);
                return;
            }
            string marker = MarkerNear(canvasPoint, 10f);
            if (marker != null)
            {
                _selectedMarker = marker;
                _selectedRelic = null;
                _modelKey = 0;
                RefreshMarkerEditor();
                RefreshRelicPanel();
                return;
            }
            // FG7-ENV-05（FGR-ENV-051）：点在遗迹点上 = 选中它（右侧面板写距离环、状态，可以派空闲机器回收），不飞过去、不关地图。
            string relic = ItemNear(canvasPoint, 10f, WorldMapItemKind.Relic);
            if (relic != null)
            {
                _selectedRelic = relic;
                _selectedMarker = null;
                _modelKey = 0;
                RefreshMarkerEditor();
                RefreshRelicPanel();
                return;
            }
            // FG-GAP-247：左键点在中立商队标记上 = 镜头直接定位到商队精确坐标并关闭地图。
            if (TryItemNear(canvasPoint, 12f, WorldMapItemKind.Neutral, out WorldMapItem neutral))
            {
                IWorldSite homeSite = WorldSimulation.Home;
                string siteId = homeSite != null ? homeSite.SiteId : HomeValleyLayout.RegionId;
                if (WorldView.FlyTo(siteId, new Vector2((float)neutral.X, (float)neutral.Y)))
                {
                    FlyCount++;
                }
                SetOpen(false);
                return;
            }
            Vector2 cell = _view.ToCell(canvasPoint);
            IWorldSite home = WorldSimulation.Home;
            string site = home != null ? home.SiteId : HomeValleyLayout.RegionId;
            if (WorldView.FlyTo(site, cell))
            {
                FlyCount++;
            }
            SetOpen(false);
        }

        /// <summary>右键：在这一点加一个玩家标记并选中（上限时说明原因）。</summary>
        public MapMarkerRecord AddMarkerAt(Vector2 canvasPoint)
        {
            Vector2 cell = _view.ToCell(canvasPoint);
            MapMarkerRecord m = WorldMapMarkers.Add(CampaignSession.Current, WorldGenContent.EarthSurfaceId, Mathf.RoundToInt(cell.x), Mathf.RoundToInt(cell.y));
            if (m == null)
            {
                _feedback.text = GameText.Format("ui.map.marker_limit", WorldMapMarkers.Limit);
                Campaign.Feedback.FeedbackCues.Raise(Campaign.Feedback.FeedbackCueId.Denied); // FG00 B07：拒绝音 + 原因文字
                return null;
            }
            Campaign.Feedback.FeedbackCues.Raise(Campaign.Feedback.FeedbackCueId.CommandAck);
            GuidanceHooks.Raise(GuidanceHooks.MapMarkerFirstAdded);
            _selectedMarker = m.MarkerId;
            _feedback.text = GameText.Format("ui.map.marker_added", GameText.Format("ui.map.marker_default", m.Serial));
            _modelKey = 0;
            RefreshMarkerEditor();
            return m;
        }

        /// <summary>FG7-ENV-05：画布上离 <paramref name="canvasPoint"/> 最近、<paramref name="radius"/> 像素内的某类图标。</summary>
        private string ItemNear(Vector2 canvasPoint, float radius, WorldMapItemKind kind)
            => TryItemNear(canvasPoint, radius, kind, out WorldMapItem item) ? item.Id : null;

        private bool TryItemNear(Vector2 canvasPoint, float radius, WorldMapItemKind kind, out WorldMapItem found)
        {
            found = default;
            bool any = false;
            float bestD = radius;
            foreach (WorldMapItem item in _model.Items)
            {
                if (item.Kind != kind)
                {
                    continue;
                }
                float d = Vector2.Distance(_view.ToCanvas(item.X, item.Y), canvasPoint);
                if (d <= bestD)
                {
                    bestD = d;
                    found = item;
                    any = true;
                }
            }
            return any;
        }

        /// <summary>
        /// FG7-ENV-05（FGR-ENV-060“悬停说明效果和应对办法”）：指针在画布上 <paramref name="canvasPoint"/>——指着遗迹点图标写遗迹说明，
        /// 否则指着地图上显示的危害区（领地 / 外圈危害带）写名称、效果、应对办法；都不是就清空。指针事件与自检同一入口。
        /// </summary>
        public void HoverAt(Vector2 canvasPoint)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || _hover == null)
            {
                return;
            }
            if (PickActive && _pickPreview != null)
            {
                // FG8-DROP-01：选点模式下悬停写投送 / 回收预览（按格缓存：同一格不重算着陆条件）。
                Vector2 pc = _view.ToCell(canvasPoint);
                var key = new Vector2Int(Mathf.RoundToInt(pc.x), Mathf.RoundToInt(pc.y));
                if (key != _pickHoverCell)
                {
                    _pickHoverCell = key;
                    _hover.text = _pickPreview(new Vector2(key.x, key.y));
                }
                return;
            }
            string relic = ItemNear(canvasPoint, 10f, WorldMapItemKind.Relic);
            if (relic != null && Campaign.Env.HomeExplorationService.TryDescribeRelic(state, relic, out string rt, out string rb))
            {
                _hover.text = rt + "\n" + rb;
                return;
            }
            if (TryItemNear(canvasPoint, 12f, WorldMapItemKind.Neutral, out WorldMapItem neutralItem))
            {
                EventDirectorInstanceRecord caravan = Campaign.Env.CaravanService.Present(state);
                _hover.text = caravan != null
                    ? GameText.Format("ui.map.caravan_hover", Mathf.RoundToInt((float)neutralItem.X), Mathf.RoundToInt((float)neutralItem.Y),
                        Campaign.Env.CalendarService.ShortDuration(Campaign.Env.CaravanService.SecondsLeft(caravan)))
                    : neutralItem.Label;
                return;
            }
            Vector2 cell = _view.ToCell(canvasPoint);
            // FG8-DROP-01：指着敌方防空覆盖（红色区域，与 WorldMapModel 画圈同一口径：已探明的防空）写是哪个据点（迷雾里的据点不写名字）、投送舱不能在这里着陆。
            if (WorldMapFilters.IsOn(WorldMapLayer.Outposts) && Campaign.Regions.DropPodService.AntiAirAt(state, cell.x, cell.y) is OutpostRecord aa
                && Campaign.Regions.DropPodService.IsAntiAirKnown(state, aa))
            {
                _hover.text = GameText.Format("ui.map.antiair_hover", Campaign.Regions.DropPodService.OutpostLabel(state, aa));
                return;
            }
            if (WorldMapFilters.IsOn(WorldMapLayer.Territory)
                && Campaign.Env.HomeExplorationService.TryDescribeHazard(state, Mathf.RoundToInt(cell.x), Mathf.RoundToInt(cell.y), out string title, out string body))
            {
                _hover.text = title + "\n" + body;
                return;
            }
            _hover.text = string.Empty;
        }

        /// <summary>FG7-ENV-05：右侧遗迹面板——选中的遗迹点的说明与“派空闲机器回收”按钮（能回收且没人在回收时可点）。</summary>
        private void RefreshRelicPanel(bool forceCount = false)
        {
            if (_relicEditor == null)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            // 批量：全部已发现、还没回收、也没人在回收的遗迹点（没有时按钮变灰，文字写 0 处）。
            int recoverable = RecoverableCount(state, forceCount);
            _relicRecoverAll.text = GameText.Format("ui.map.relic.recover_all", recoverable);
            _relicRecoverAll.SetEnabled(recoverable > 0);
            string title = null;
            string body = null;
            bool show = _selectedRelic != null && state != null && Campaign.Env.HomeExplorationService.TryDescribeRelic(state, _selectedRelic, out title, out body);
            _relicEditor.EnableInClassList("uk-hidden", !show);
            if (!show)
            {
                return;
            }
            _relicTitle.text = title;
            _relicBody.text = body;
            _relicRecover.text = GameText.Get("ui.map.relic.recover");
            // FG8-EXP-04：已回收、但还留着人类遗产的遗迹点 = 派空闲机器去取（目标换成那件遗产）。
            string target = Campaign.Env.HomeExplorationService.ResolveTarget(state, _selectedRelic);
            bool pickup = Campaign.Env.HeritageService.IsInstanceId(target);
            bool can = (pickup ? Campaign.Env.HeritageService.CheckPickup(state, target, out _) == null
                               : Campaign.Env.HomeExplorationService.CheckRecoverable(state, target, out _) == null)
                       && Campaign.Env.HomeExplorationService.ActiveOrder(state, target) == null;
            _relicRecover.SetEnabled(can);
        }

        /// <summary>可回收遗迹数（缓存见 <see cref="_recoverableRevision"/>）。</summary>
        private int RecoverableCount(CampaignState state, bool force)
        {
            if (state == null)
            {
                return 0;
            }
            float now = Time.realtimeSinceStartup;
            if (force || !ReferenceEquals(state, _recoverableState) || _recoverableRevision != Campaign.Env.HomeExplorationService.Revision
                || now - _recoverableAt >= ModelRefreshSeconds)
            {
                _recoverableCount = Campaign.Env.HomeExplorationService.RecoverableRelics(state).Count;
                _recoverableState = state;
                _recoverableRevision = Campaign.Env.HomeExplorationService.Revision; // 补登会推进版本号：取算完之后的
                _recoverableAt = now;
                RecoverableRecounts++;
            }
            return _recoverableCount;
        }

        /// <summary>自检读：可回收遗迹数实际重算了几次（平移 / 缩放不应每帧重算）。</summary>
        public int RecoverableRecounts { get; private set; }

        /// <summary>FG7-ENV-05：“派空闲机器回收”（按钮与自检同一入口）：进待分配池；拒绝时拒绝音 + 原因，成功时写在反馈行。</summary>
        public bool RecoverSelectedRelic()
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || _selectedRelic == null)
            {
                return false;
            }
            HomeValleyWorkOrders.WorkOrderOpResult r = Campaign.Env.HomeExplorationService.OrderRecovery(state, _selectedRelic, 0);
            if (!r.Success)
            {
                string why = HomeValleyWorkOrders.DescribeCommandFailure(r.FailureReason);
                _feedback.text = why;
                Campaign.Feedback.FeedbackCues.Raise(Campaign.Feedback.FeedbackCueId.Denied, why);
            }
            else
            {
                Campaign.Env.HomeExplorationService.TryGetRelic(state, _selectedRelic, out Campaign.Env.HomeExplorationService.RelicInfo info);
                _feedback.text = GameText.Format("relic.order.pool", Campaign.Env.HomeExplorationService.RingName(info.Ring));
            }
            _modelKey = 0;
            RefreshRelicPanel(forceCount: true);
            return r.Success;
        }

        /// <summary>FG7-ENV-05（B02 批量）：“派机器回收全部已发现的遗迹”（按钮与自检同一入口）。返回下了几张回收单。</summary>
        public int RecoverAllRelics()
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return 0;
            }
            int n = Campaign.Env.HomeExplorationService.OrderAllRecoveries(state);
            _feedback.text = n > 0 ? GameText.Format("relic.order.pool_all", n) : GameText.Get("relic.reason.none_recoverable");
            if (n == 0)
            {
                Campaign.Feedback.FeedbackCues.Raise(Campaign.Feedback.FeedbackCueId.Denied, _feedback.text);
            }
            _modelKey = 0;
            RefreshRelicPanel(forceCount: true);
            return n;
        }

        private string MarkerNear(Vector2 canvasPoint, float radius)
        {
            string best = null;
            float bestD = radius;
            foreach (WorldMapItem item in _model.Items)
            {
                if (item.Kind != WorldMapItemKind.Marker)
                {
                    continue;
                }
                float d = Vector2.Distance(_view.ToCanvas(item.X, item.Y), canvasPoint);
                if (d <= bestD)
                {
                    bestD = d;
                    best = item.Id;
                }
            }
            return best;
        }

        /// <summary>改选中标记的备注（备注输入框的值变化回调与自检同一入口）。</summary>
        public void SetSelectedMarkerNote(string note)
        {
            if (_selectedMarker != null)
            {
                WorldMapMarkers.SetNote(CampaignSession.Current, _selectedMarker, note);
                _modelKey = 0;
            }
        }

        public bool MarkerEditorVisible => _markerEditor != null && !_markerEditor.ClassListContains("uk-hidden");

        public void DeleteSelectedMarker()
        {
            if (_selectedMarker != null && WorldMapMarkers.Remove(CampaignSession.Current, _selectedMarker))
            {
                _selectedMarker = null;
                _modelKey = 0;
                RefreshMarkerEditor();
            }
        }

        private void RefreshMarkerEditor()
        {
            MapMarkerRecord m = _selectedMarker != null ? WorldMapMarkers.Find(CampaignSession.Current, _selectedMarker) : null;
            if (m == null)
            {
                _selectedMarker = null;
                _markerEditor.EnableInClassList("uk-hidden", true);
                return;
            }
            _markerEditor.EnableInClassList("uk-hidden", false);
            _markerTitle.text = GameText.Format("ui.map.marker_default", m.Serial) + " · " + GameText.Get("ui.map.marker_note");
            // 只在输入框的内容与存档“规范形式不同”时回写（换了选中标记、被别处改了）：正在输入的“iron ”规范后就是存档里的“iron”，
            // 不回写——否则末尾空格每帧被删掉，多词备注打不出来（B16 英文界面）。
            if (WorldMapMarkers.NormalizeNote(_markerNote.value) != m.Note)
            {
                _markerNote.SetValueWithoutNotify(m.Note);
            }
        }

        /// <summary>自检：把视图设到指定中心与半宽（格），画布尺寸取 <paramref name="w"/>×<paramref name="h"/>（编辑模式没有布局时用）。</summary>
        public void SetViewForTests(double cx, double cy, double halfWidth, float w, float h)
        {
            _view.CenterX = cx;
            _view.CenterY = cy;
            _view.HalfWidth = halfWidth;
            _view.CanvasWidth = w;
            _view.CanvasHeight = h;
            _modelKey = 0;
        }
    }
}
