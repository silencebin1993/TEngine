using System;
using System.Collections.Generic;
using System.Linq;
using GameLogic.UI.Common;
using GameLogic.Settings;
using GameLogic.Campaign;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Primitive;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using TEngine;
using Unity.Mathematics;
using UnityEngine;
using GameLogic.Localization;

namespace GameLogic.Campaign.Regions
{
    /// <summary>ER2-SCENE-01：归还谷地空间/持久化流程。不是 <see cref="GameLogic.Stage.IStageFlow"/>——
    /// <see cref="GameLogic.Stage.StageId"/> 枚举（Cell/Organ/Creature/...）是产品宏观演化阶段骨架，
    /// 归还谷地是 Cell 时代内的一个"战略基地区域"，与远征战斗（未来复用 CellStageFlow 的 SimBridge
    /// 内核）是并列关系，不应该塞进同一个枚举维度。<see cref="GameLogic.Stage.GameRoot"/> 直接持有
    /// 并驱动本类，和 HUD host 是同一种"director 之外的常驻子系统"处理方式。
    ///
    /// 范围边界（2026-09-21 用户裁决"填完再结"）：建筑修复/残骸拆解的资源事务+电网仲裁+
    /// 点选移动+到点自动干活，均在本类内实现并实测（AC-JRN-002 的"可工作"journey 端到端可玩）。
    /// 勘查确认 <c>CellPlayerController</c>（单一意识附体换人模型，`Bind` 要求 StatSheet/
    /// AbilitySystem/ResourceWallet 这类玩家进化属性）与"多台平等工作机器"语义不符，不能直接复用；
    /// 因此移动走独立的 Transform 插值（<see cref="HomeValleyMachineMarker.CommandMoveTo"/>），
    /// 不接 SimBridge——避免在没把握的情况下往共享战斗内核里加东西。统一 Direct/Strategy/
    /// Transition/Modal 输入域表、WASD 直控换乘、真正的镜头接管仍是 ER2-INPUT-01 的范围，
    /// E 交互按钮/UI 面板仍是 ER5-INT-01/UI-04 的范围（DIGEST 早已登记，不是本 Story 新开的口子）。</summary>
    public sealed class HomeValleyController : IWorldSite
    {
        /// <summary>FG0-ARCH-01：本地点已载入、正在被世界模拟推进（与镜头在不在这里无关）。</summary>
        public bool IsLoaded { get; private set; }

        /// <summary>已载入**并且**镜头正在观察这里（界面面板、输入据此判断“玩家在不在家园”）。
        /// 模拟推进不看它（FGR-BASE-021），见 <see cref="SimStep"/>。</summary>
        public bool IsActive => IsLoaded && WorldView.IsObserved(SiteId);

        private GameObject _root;
        private readonly GameLogic.View.GroundLootVisuals _lootVisuals = new GameLogic.View.GroundLootVisuals();

        /// <summary>FG8-LOOT-03：地上战利品的地面外观（自检读点）。</summary>
        public GameLogic.View.GroundLootVisuals LootVisuals => _lootVisuals;
        private Camera _camera;
        /// <summary>家园机器的逻辑句柄（战斗内核单位的门面，不是表现对象；FG0-ARCH-03）。</summary>
        private readonly List<HomeValleyMachineMarker> _machineMarkers = new List<HomeValleyMachineMarker>(4);
        /// <summary>FG0-ARCH-03：家园（星球表面）的战斗内核：机器移动（工作赶路 / 编队命令 / 直控）、训练靶自动交战，
        /// 以及家园突袭的突袭者与炮塔（FG6 接入；性能场景与测试捷径已可用）。</summary>
        private CombatSite _combat;
        private HomeValleyCombatRules _combatRules;
        private RegionSquadCommandContext _squadCtx;
        public CombatSite Combat => _combat;
        /// <summary>ER8-CONTENT-01：建筑状态悬浮标记，按 BuildingTypeId 索引。</summary>
        private readonly Dictionary<string, WorldBadge> _buildingBadges = new Dictionary<string, WorldBadge>();
        /// <summary>FG3-LOG-02：施工现场的画面（虚影随进度长高、受阻标记、规划中的传送带、悬停读数）。纯表现。</summary>
        private readonly ConstructionSiteView _siteView = new ConstructionSiteView();

        /// <summary>自检读：施工现场画面。</summary>
        public ConstructionSiteView SiteView => _siteView;
        /// <summary>FG0-ARCH-04：本帧仍存在的建筑本地键（对账时移除已拆除建筑的可视化）。复用同一个集合，不每帧分配。</summary>
        private readonly HashSet<string> _liveBuildingKeys = new HashSet<string>(StringComparer.Ordinal);
        // FG0-ARCH-04 复审：建筑占位方块按本地键缓存（替代逐帧 Transform.Find 线性扫子节点，对账从 O(N²) 降到 O(N)）；
        // “已消失的建筑”扫描只在建筑记录数组被替换（新增 / 移除都会换数组）时做，不再每帧读 child.name 分配字符串。
        private readonly Dictionary<string, Transform> _buildingVisuals = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private readonly List<string> _goneBuildingKeys = new List<string>(4);
        private BuildingRecord[] _visualsRecordsRef;
        // FG3-LOG-09（DEBT-FG0ARCH04-09）：画面对账改为变化驱动 + 分帧轮询（见 SyncWorldVisuals），下面是它的缓存（纯表现，随表现对象一起清空）。
        private readonly Dictionary<string, Renderer> _buildingRenderers = new Dictionary<string, Renderer>(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _buildingVisualSig = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _dressedMegaContentId = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _localKeyById = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, BuildingRecord> _visualRecordById = new Dictionary<string, BuildingRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, Transform> _groundVisuals = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private readonly HashSet<string> _liveGroundIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _goneGroundIds = new List<string>(4);
        private GroundItemRecord[] _groundRef;
        /// <summary>按名字缓存的固定表现对象（残骸、建议建造位、信标预留位、靶子）：不再逐帧 Transform.Find 线性扫根节点下的全部子节点。</summary>
        private readonly Dictionary<string, Transform> _namedVisuals = new Dictionary<string, Transform>(StringComparer.Ordinal);
        private int _visualCursor;
        private bool _visualCvd;
        private bool _lastGenV6Active;
        private bool _visualBeaconExists;
        private int _anchorCheckCountdown;
        /// <summary>自检读：画面真正写了几次（外观签名变了才写）、整份对账次数、最近一帧重画（含轮询）的建筑数。</summary>
        public long VisualWrites { get; private set; }
        public int VisualFullPasses { get; private set; }
        public int LastVisualRefreshCount { get; private set; }
        private float _objectiveRecomputeTimer;
        /// <summary>ER8 收尾（UI-14“世界标记使用同一目标状态”）：当前目标下一步所在位置的定位针，唯一一个。</summary>
        private WorldBadge _objectiveMarker;
        private HomeValleyMachineMarker _selected;

        /// <summary>FG0-ARCH-01：镜头归全局镜头管理器（<see cref="WorldView"/>）所有；本地点被观察时借用它，否则为 null。</summary>
        private CameraDirector _cameraDirector => IsActive && WorldView.Director.IsBound ? WorldView.Director : null;
        private WorldCameraProfile _cameraProfile;

        /// <summary>FG0-UX-01：通知“定位”要让当前区域的镜头飞到事件位置（只读访问，不改所有权）。</summary>
        public CameraDirector CameraDirector => _cameraDirector;
        /// <summary>当前被直控（WASD 亲自开）的机器。null＝没有接管，处于战略选中+下令模式。</summary>
        private HomeValleyMachineMarker _possessed;
        /// <summary>FG0-ARCH-01：暂停属于整个世界（<see cref="GameClock"/>），不再是本区域自己的字段。</summary>
        public bool IsPaused => GameClock.Paused;

        /// <summary>供 HUD 暂停按钮直接调用：暂停 / 继续整个世界。</summary>
        public void SetPaused(bool paused) => GameClock.SetPaused(paused);

        /// <summary>ER5-CMD-01：战略命令正式化——多选/编组/Move·Attack·Guard·Retreat，与
        /// <see cref="FracturedCityController"/> 共用同一套引擎（见该类自己的实例），避免两个区域
        /// 各写一套判定逻辑。UI（<c>RegionCommandBarUIToolkit</c>）与热键都通过它读写状态。</summary>
        public readonly RegionSquadCommandSystem SquadCommands = new RegionSquadCommandSystem();

        /// <summary>ER5-CTL-01：任意接管正式化——Tab 候选/候选条点击/M 键首次接管统一走
        /// <see cref="RegionControlSystem.TrySwitchControlledUnit"/>，与 <see cref="SquadCommands"/>
        /// 同一委托范式，同一实例贯穿本区域生命周期。</summary>
        public readonly RegionControlSystem Control = new RegionControlSystem();

        /// <summary>ER5-INT-01：Direct 的 E 交互唯一实现——候选排序/校验/按住进度框架，与
        /// <see cref="FracturedCityController.Interact"/> 共用同一引擎、各自一份实例。</summary>
        public readonly RegionInteractionSystem Interact = new RegionInteractionSystem();

        /// <summary>FG0-ARCH-04：家园的建造模式（放置 / 旋转 / 拆除，走正式输入）。家园激活期间经
        /// <see cref="HomeValleyBuildMode.Current"/> 暴露给 HUD 与自检。</summary>
        public readonly HomeValleyBuildMode BuildMode = new HomeValleyBuildMode();

        /// <summary>ER5-INT-01："指向"排序用——WASD 最近一次非零输入方向，供 E 交互候选排序参考
        /// （没有独立瞄准输入，直控移动方向是最自然的"朝向"近似，同 <see cref="TryDirectAttack"/>
        /// 用鼠标瞄准是两个不同的交互——世界物体交互没有理由强制玩家先拿鼠标点一下）。</summary>
        private Vector2 _lastFacing = new Vector2(1f, 0f);

        /// <summary>本类由 <see cref="GameLogic.Stage.GameRoot"/> 用 <c>??=</c> 惰性创建、跨多局
        /// 复用同一实例（同一进程内先后玩过 A、B 两局）。ER3-WRK-01 起 WorkOrder 的进度
        /// （<see cref="WorkOrderRecord.Progress"/>/<see cref="WorkOrderRecord.Duration"/>）已经落在
        /// <see cref="CampaignState"/> 本体里，不再需要本类持有按 BuildingId 做键的纯内存计时字典
        /// （ER2-SCENE-01 曾在此踩过"A 局残留计时污染 B 局同名建筑"的真实 bug，起因正是那类字典）；
        /// <see cref="HomeValleyWorkOrders"/> 内部仅有的瞬态看门狗字典按 WorkOrderId（含 GUID）做键，
        /// 天然不会跨局撞名。<c>_boundCampaignId</c> 仍保留，供将来其它运行时缓存复用同一纪律。</summary>
        private string _boundCampaignId;

        public void Enter(bool resume)
        {
            if (IsLoaded)
            {
                Log.Warning("[HomeValleyController] Enter 被重复调用，忽略（已处于激活状态）。");
                return;
            }

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                Log.Error("[HomeValleyController] 没有活动战役（CampaignSession.Current 为空），拒绝进入归还谷地。");
                return;
            }

            _boundCampaignId = state.CampaignId;

            EnsureRegionSeeded(state);
            // ER4-PRIM-02：蓝图播种必须先于机器播种——ERC-001/002 的 MachineRecord.BlueprintId 现在
            // 指向真实 BlueprintRecord（bp_erc001/bp_hauler），不再是占位字符串，见 EnsureMachinesSeeded。
            HomeValleyFactory.EnsureBlueprintsSeeded(state); // ER4-FAC-01：装配站默认三条生产蓝图 + ER4-PRIM-02 电路板数据。
            PrimitiveInventory.EnsureSeeded(state); // ER4-PRIM-03：战役唯一基元仓，开局8格+1件聚焦镜，幂等。
            Signal.SignalCoreService.EnsureInitialized(state); // FG1-SIG-01：信号核槽位数组与实例账一致性，幂等。
            HomeValleyCombatTargets.EnsureSeeded(state); // ER4-PRIM-05：低威胁残骸靶，幂等。
            HomeValleySignal.EnsureSeeded(state); // ER5-SIG-01：破碎都市 Locked 区域记录，幂等。
            FoundryOutpostRegion.EnsureRegionRecordSeeded(state); // ER6-FOUNDRY-01：铸造前哨外围 Locked 区域记录，幂等。
            EnsureMachinesSeeded(state);
            // ER4-BLP-02 STORY-EXECUTION-CARDS.md 第3条："区域卸载/重新生成……时登记/解绑装配登记表"。
            // MachineLoadoutRegistry 是本次会话内的"哪台机当前装配是什么"缓存（同 MachineRegistry 自身
            // Bind/Unbind 的既有纪律：只清映射，不清 CampaignState 里的长期记录）——EnsureMachinesSeeded
            // 只在"首次生成"那一刻单独登记新机，第二次进入（机器已存在、SpawnIfMissing 早退）不会重新
            // 登记，必须在这里对当前区域全部存活机器统一补一遍，否则读档/重进就会看到空注册表。
            RegisterAllRegionMachineLoadouts(state);
            state.CurrentRegionId = HomeValleyLayout.RegionId;
            HomeGridService.MapFor(state); // FG0-ARCH-04：旧档迁移到格网 + 占用层重建（幂等）。FG3-LOG-06：先迁移——电力覆盖按格网坐标算。
            HomeValleyPowerGrid.Recompute(state); // 幂等：新建战役刚播种、或读档恢复旧存档，都用当前数据重算一次。

            // FG0-ARCH-03：机器进家园的战斗内核（读档时从快照恢复，含编队命令；新战役按记录建）。表现对象只在被观察时建（SetObserved）。
            OpenCombat(state, resume);
            SetupCameraProfile();
            SetupSquadCommands();
            SetupControlSystem();
            SetupInteraction();

            IsLoaded = true;
            HomeValleyBuildMode.Bind(BuildMode);
            Grid.HomeGridService.FootprintClaimed -= OnFootprintClaimed;
            Grid.HomeGridService.FootprintClaimed += OnFootprintClaimed; // FG-GAP-015：新建筑压住的机器挪开。
            // FG0-UX-01（FGR-UX-020 定位）：机器实时位置由 WorldSimulation.LivePosition 统一向各地点查询。

            SaveResult saveResult = CampaignAutoSaveService.SaveAuto(SaveReason.HomeEntryComplete);
            if (!saveResult.Success)
            {
                Log.Warning($"[HomeValleyController] HomeEntryComplete 自动存档未成功：" +
                    $"{saveResult.Outcome} {saveResult.Message}");
            }

            Log.Info($"[HomeValleyController] 已进入归还谷地（resume={resume}），" +
                $"建筑 {CountRegionBuildings(state)} 项，机器 {_machineMarkers.Count} 台。");
        }

        // ── FG0-ARCH-01：世界地点（IWorldSite）──────────────────────────────────

        public string SiteId => HomeValleyLayout.RegionId;
        public WorldSurfaceKind SurfaceKind => WorldSurfaceKind.Planet;
        public bool IsWiped => false;
        public int LiveMachineCount => _combat != null ? _combat.CountAliveMachines() : 0;
        public WorldCameraProfile CameraProfile => _cameraProfile;
        public Vector2 DefaultFocus => HomeValleyLayout.Core.Position;
        public Vector2? LivePosition(int logicId) => FindMachineMarkerPosition(logicId);

        /// <summary>FG0-ARCH-01：镜头观察 / 离开家园。离开时释放接入、收起建造模式与家园面板（这些属于“玩家在看家园”的界面状态），
        /// 表现对象隐藏但不销毁——模拟照常推进（Demo 的机器位置仍记在表现对象的 Transform 上）。回来时画面对账一次。</summary>
        public void SetObserved(bool observed)
        {
            if (!IsLoaded)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            if (!observed)
            {
                if (_possessed != null)
                {
                    Control.ReleaseToStrategy();
                }
                BuildMode.Close();
                _factoryPanelOpen = false;
                _expeditionPrepPanelOpen = false;
                _beaconLaunchPanelOpen = false;
                _circuitBoardPanelOpen = false;
                _craftStationPanelOpen = false;
                _analysisPanelOpen = false;
                SquadCommands.PointerSuppressed = false;
                // FG0-ARCH-03（DEBT-FG0ARCH01-03）：不被观察时不保留表现对象（建筑方块、机器、标记都销毁），模拟照常在内核与记录里跑。
                DestroyVisuals();
                SquadCommands.ReleaseVisuals();
                _combat?.ReleaseRender();
                Economy.TestRangeService.ReleaseRender(); // FG5-RND-03：靶场全息画面同样只在观察时占 GPU 资源。
                return;
            }
            if (_root == null && state != null)
            {
                BuildVisuals(state);
            }
            if (state != null)
            {
                SyncWorldVisuals(state);
                RefreshObjectiveMarker(state);
            }
        }

        /// <summary>FG0-ARCH-01：镜头在家园时每帧——玩家输入（建造、选择、下令、接入）与画面对账。不推进任何模拟计时
        /// （接入移动与交互进度是玩家本帧的实时输入，按统一时钟缩放过的本帧时间走，暂停时为 0）。</summary>
        public void FrameUpdate(float realDt, float frameScaledDt)
        {
            if (!IsLoaded)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            bool paused = GameClock.Paused;

            // 目标定位针（纯表现）每 0.5 秒真实时间对账一次；目标本身由世界模拟按游戏时间重算。
            _objectiveRecomputeTimer -= realDt;
            if (_objectiveRecomputeTimer <= 0f)
            {
                _objectiveRecomputeTimer = 0.5f;
                RefreshObjectiveMarker(state);
            }

            if (state != null && HomeValleySoftlockGuard.IsCoreDestroyed(state))
            {
                BuildMode.Close(); // 失败页期间不能规划。
                // ER3-SOFTLOCK-01 AC-ECO-011"核心被毁只能失败界面"：不再接受选中/命令/移动（模拟侧见 SimStep 的同一判定）。
                return;
            }

            // 落回战略视角才清空接管——过渡途中不清，否则接管请求白做（ER5-CTL-01 经 Control.ReleaseToStrategy 统一处理）。
            if (_cameraDirector != null && _cameraDirector.Mode == ViewMode.Strategy && _possessed != null)
            {
                Control.ReleaseToStrategy();
            }

            // ER5-CMD-01 / FG0-ARCH-04：建造模式先拿输入（B / X / R、放置与拆除的鼠标）；开着时框选与点选下令让位。战略暂停下也能规划。
            // 本帧开始时开着、或本帧刚打开的建造模式都拥有本帧的鼠标（右键退出建造模式的那一下不能再被当成“取消工单”）。
            bool buildModeWasOpen = BuildMode.IsOpen;
            BuildMode.Tick(_camera, state, _cameraDirector != null && _cameraDirector.Mode == ViewMode.Strategy,
                _cameraDirector != null && _cameraDirector.InTransition && _cameraDirector.TransitionTarget == ViewMode.Strategy); // FG-GAP-071
            bool buildModeOwnsPointer = buildModeWasOpen || BuildMode.IsOpen;
            // FG6-DEF-01（FGR-DEF-005）：信号在炮塔里时，左键 = 亲自瞄准开火（不做框选 / 点选 / 下令）。
            bool turretAim = Defense.TurretUplink.HandleInput(_camera, state,
                buildModeOwnsPointer || _cameraDirector == null || _cameraDirector.Mode != ViewMode.Strategy);
            SquadCommands.PointerSuppressed = buildModeOwnsPointer || turretAim || PatrolPickMachine != 0; // FG15-UX-01：点巡逻点时鼠标归它
            SquadCommands.TickInput(paused);
            if (!buildModeOwnsPointer && !turretAim)
            {
                HandleSelectionClick();
            }

            HandleDirectControl(frameScaledDt);
            Interact.Tick(GameClock.FrameStepSeconds); // FG3-LOG-09（DEBT-FG0ARCH01-09）：按本帧实际模拟的步推进，与帧率无关；ER5-INT-01：候选/进度推进——暂停时为 0，进度天然冻结。
            if (!paused && state != null)
            {
                TickDirectSalvageRangeGuard(state); // ER5-INT-01：直控拆解离开3米即取消并恢复原状。
                Control.Tick(GameClock.FrameStepSeconds); // FG3-LOG-09：失联宽限按模拟步推进；ER5-CTL-01：受控机死亡回弹侦测。
            }
            if (state != null)
            {
                // 画面对账（纯表现：建筑、残骸、地面物、靶子）；暂停中规划的建筑也要立即显示。
                SyncWorldVisuals(state);
                // FG3-LOG-02：规划中的传送带虚影（规划变化时才重摆）与施工现场悬停读数（建造模式开着时由建造栏状态行显示）。
                _siteView.SyncPlannedBelts(state, _root != null ? _root.transform : null);
                _siteView.TickHover(state, _camera, !buildModeOwnsPointer && _cameraDirector != null && _cameraDirector.Mode == ViewMode.Strategy);
            }
            // FG6-DEF-01：炮塔头（朝向 + 机身状态部件）与射程圈（放置预览 / 选中炮塔）。纯表现，O(炮塔数)。
            if (state != null)
            {
                GameLogic.View.TurretViews.FrameUpdate(state, _combat, _root != null ? _root.transform : null, BuildMode);
                GameLogic.View.DefenseViews.FrameUpdate(state, _combat, _root != null ? _root.transform : null, BuildMode); // FG6-DEF-02：护盾圈、护盾 / 陷阱放置预览
                GameLogic.View.DefenseViews.PatrolRoute(state, PatrolPickMachine != 0 ? PatrolPickMachine : _selected?.LogicId ?? 0); // FG15-UX-01：巡逻路线预览
            GameLogic.View.RepairDroneViews.FrameUpdate(state, _root != null ? _root.transform : null, BuildMode); // FG6-DEF-03：修理光束、维修站覆盖范围、重建区域边框
            GameLogic.View.DropPodViews.FrameUpdate(state, _root != null ? _root.transform : null); // FG8-DROP-01：在飞的投送舱（占位方块 + 落点连线）
            GameLogic.View.OrbitalDropViews.FrameUpdate(state, _root != null ? _root.transform : null); // FG12-EVT-04：轨道坠落的火光轨迹与落点圈（O(预警中的坠落数)）
            GameLogic.View.CaravanViews.FrameUpdate(state, _root != null ? _root.transform : null); // FG12-EVT-06：停在家园的流浪商队（占位外形；左键点中由 HandleSelectionClick 打开交易）
            }
            // FG0-ARCH-03：机器表现对象按内核位置插值 + 突袭者 / 炮塔 / 弹体实例化绘制（常数次调用，与单位数无关）。
            GameLogic.View.SeizeViews.FrameUpdate(_combat, _root != null ? _root.transform : null); // FG12-EVT-03：被夺控机器的故障特效与红色信号标记（O(夺控数)）
            _combat?.FrameRender(_camera, GameClock.StepAlpha);
            if (PlanetGroundSampler.IsActiveForObserved())
            {
                bool realSphere = PlanetGroundSampler.IsRealSphereActive;
                for (int i = 0; i < _machineMarkers.Count; i++)
                {
                    HomeValleyMachineMarker m = _machineMarkers[i];
                    if (m?.View == null || !m.View.gameObject.activeInHierarchy)
                    {
                        continue;
                    }
                    Vector3 vp = m.View.transform.position;
                    Vector3 wp = BinGames.Sim.ViewOrigin.ToWorld(vp);
                    if (realSphere && PlanetGroundSampler.TryProjectToPlanetSurface(wp.x, 1.0f, wp.z, out Vector3 sphereVp, out Quaternion sphereUp))
                    {
                        m.View.transform.SetPositionAndRotation(sphereVp, sphereUp);
                    }
                    else
                    {
                        if (PlanetGroundSampler.SampleHeightAndNormal(wp.x, wp.z, out float gy, out _))
                        {
                            vp.y = gy + 1.0f;
                            m.View.transform.position = vp;
                        }
                        // 契约 F：玩家机器父根严禁写倾斜旋转，全部偏航与坡面俯仰/侧倾由子节点 ArtAnchor 走 VehicleRigSystem→VehicleGroundModule 单一权威驱动
                        if (m.View.transform.rotation != Quaternion.identity)
                        {
                            m.View.transform.rotation = Quaternion.identity;
                        }
                    }
                }
                GameLogic.View.TurretViews.ApplyPlanetGroundHeights();
            }
            // FG5-RND-03（FGR-RND-031）：靶场的仿真投影 / 投影靶 / 弹体按全息画（每座常数次绘制）。
            Economy.TestRangeService.FrameRender(_camera, GameClock.StepAlpha);
        }

        /// <summary>FG0-ARCH-01：一个固定模拟步（dt = 1 / clock.sim_step_hz 游戏秒）。由 <see cref="WorldSimulation"/> 调用——
        /// **无论镜头在不在家园都执行**（FGR-BASE-021：远征时家园照常生产、施工、解析；DEBT-FG0ARCH04-14 关闭）。
        /// 本方法不得读取观察状态；自检用“观察 / 不观察”对照逐字段比较来守护这一条。</summary>
        public void SimStep(float dt)
        {
            if (!IsLoaded)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            if (state == null || HomeValleySoftlockGuard.IsCoreDestroyed(state))
            {
                return; // 核心被毁：家园冻结，只剩失败页（ER3-SOFTLOCK-01）。
            }
            SyncSimEntities(state);
            SyncStaticBlockers(state, asChange: true);
            // FGR-BASE-021：纯模拟层驱动 GenV6 确定性障碍圆同步（仅对真实 TerrainV6GridSource 生效，观察/无头 100% 一致）
            if (_combat != null && Grid.HomeGridService.BoundMap(state)?.TerrainSource is Terrain.TerrainV6GridSource v6SimSource)
            {
                Terrain.TerrainV6ObstacleBridge.SyncActiveUnitObstacles(_combat, v6SimSource);
            }
            HomeValleyCombatTargets.SyncDummy(_combat, state); // 训练靶血量镜像（O(1)）。
            SquadCommands.TickSim(dt);
            // FG0-ARCH-03：机器的工作赶路、编队命令、直控移动、训练靶自动交战（射程与间隔）、家园突袭的突袭者与炮塔、弹体——
            // 全部在家园战斗内核的一步里（Burst）；到达回调、对机器 / 训练靶的伤害结算作为事件交回，每步有上限。
            _combat?.Step(dt, GameClock.GameSeconds);
            HomeValleyWorkOrders.Tick(state, dt, GetMachinePosition, ReleaseMachineMovement,
                IsMachineTakenByPlayer, BeginAutoAssignedMovement, GetRemainingRoute, ResumeHaulDelivery);
            HomeValleyFactory.Tick(state, dt); // ER4-FAC-01：装配站生产队列。
            PrimitiveCraftStation.Tick(state, dt); // ER4-PRIM-04：合成台升级/拆解队列。
            HomeValleyAnalysis.Tick(state, dt); // ER6-ANA-01：解析台队列。
            Economy.FusionService.Tick(state, dt); // FG5-RND-04：电路合成台的正式熔合队列（被毁回滚）与待分析的战斗记录（线索）。
            HomeValleyCombatTargets.Tick(state, dt); // ER4-PRIM-05：低威胁残骸靶被动再生。
            // ER4-PRIM-05：AI 同出口自动交战——射程 / 间隔判定在内核（AutoEngage 行为），结算走 HomeValleyCombatRules.OnEngageRequest。
            HomeValleySignal.RecomputeUnlock(state); // ER5-SIG-01：破碎都市解锁判定。
            FoundryOutpostRegion.RecomputeUnlock(state); // ER6-FOUNDRY-01：铸造前哨外围解锁判定。
            CampaignExposureLedger.TickTowerBroadcastOff(state, dt); // ER6-EXPOSE-01：塔关广播每10秒-2。
            CampaignExposureLedger.SimStepHighPower(state, dt); // FG1-SIG-06：高功率生产按游戏时间累计（与观察无关），每游戏小时最多 +3。
            HomeValleyBeacon.Tick(state, dt); // ER7-BEACON-01：信标启动10秒不可取消演出计时。
            HomeValleySoftlockGuard.Tick(state, dt, BeginAutoAssignedMovement);
            // FG3-LOG-01（FGR-LOG-013）：机器走进迷雾就把周围记为已探索——每步轮流查一台（O(1)），与观察无关。
            Grid.MachineExploration.Step(state, _machineMarkers, GameClock.Ticks);
            // DEBT-FG8GEN02-10：右键入口“走过去并进入”——整步提交之后再查（进入会载入室内、做进入前存档，不能在地点遍历里做）。
            if (InteriorApproachService.HasIntent(state))
            {
                WorldSimulation.RunAfterStep(_approachStep ??= () => InteriorApproachService.Step(CampaignSession.Current,
                    id => SquadCommands.TryGetActiveCommandKind(id, out _), _possessed != null ? _possessed.LogicId : 0));
            }
        }

        private System.Action _approachStep;

        /// <summary>FG-GAP-015：新占地落定时，站在上面的家园机器挪到最近的空格（O(机器数)，只在放置 / 旋转 / 搬迁这类玩家操作时发生）。</summary>
        private void OnFootprintClaimed(CampaignState state, List<Grid.GridCell> cells)
        {
            if (state == null || cells == null || cells.Count == 0 || !ReferenceEquals(state, CampaignSession.Current))
            {
                return;
            }
            var set = new HashSet<Grid.GridCell>(cells);
            int pushed = 0;
            foreach (HomeValleyMachineMarker m in _machineMarkers)
            {
                if (m == null || !m.IsValid)
                {
                    continue;
                }
                Grid.GridCell at = Grid.GridCell.FromWorld(m.Position);
                if (set.Contains(at) && Grid.HomeGridService.TryFindFreeCellNear(state, at, set, 12, out Grid.GridCell free))
                {
                    m.SetPosition(new Vector2(free.X, free.Y));
                    pushed++;
                }
            }
            Grid.HomeGridService.LastMachinesPushed = pushed;
        }

        private readonly HashSet<int> _markerIds = new HashSet<int>();

        /// <summary>FG0-ARCH-03：上次名册对账时的 <see cref="MachineRegistry.RosterRevision"/>（int.MinValue = 下一步必须对账）。</summary>
        private int _rosterSynced = int.MinValue;

        /// <summary>自检用：名册对账真正执行（O(机器数)）的次数。名册没变的步不增加（DEBT-FG0ARCH03-06 收口的守护）。</summary>
        public int RosterSyncCount { get; private set; }

        /// <summary>FG0-ARCH-01：让“家园里有哪些机器”的战斗内核句柄与记录一致——新出厂、紧急救援、远征归来的机器补上；
        /// 被派遣出去的机器移走。属于模拟（与观察无关）。
        /// FG0-ARCH-03：只在机器名册版本号（<see cref="MachineRegistry.RosterRevision"/>：登记、读档、换地点、阵亡、改造）
        /// 变化后做一次 O(机器数)；名册没变的步 O(1)。有机器没能建出句柄时不记为已对账，下一步重试。</summary>
        private void SyncSimEntities(CampaignState state)
        {
            int revision = MachineRegistry.RosterRevision;
            if (_rosterSynced == revision)
            {
                return;
            }
            RosterSyncCount++;
            bool complete = true;
            _markerIds.Clear();
            for (int i = _machineMarkers.Count - 1; i >= 0; i--)
            {
                HomeValleyMachineMarker m = _machineMarkers[i];
                if (m == null)
                {
                    _machineMarkers.RemoveAt(i);
                    continue;
                }
                if (!MachineRegistry.TryGetRecord(m.LogicId, out MachineRecord rec) || rec.RegionId != HomeValleyLayout.RegionId)
                {
                    // 被派遣到远征地点（或记录已不存在）：这台机器不在家园了。
                    if (_possessed == m)
                    {
                        Control.ReleaseToStrategy();
                        _possessed = null;
                    }
                    if (_selected == m)
                    {
                        _selected = null;
                    }
                    // 派遣时机器状态已经由出发事务写回记录（CombatSites.ExportMachine）；这里不再导出，免得用家园位置覆盖远征落点。
                    if (m.View != null)
                    {
                        GameLogic.View.UnityObjects.Release(m.View.gameObject);
                    }
                    m.DetachView();
                    _combat?.RemoveMachine(m.LogicId, export: false);
                    _machineMarkers.RemoveAt(i);
                    continue;
                }
                _markerIds.Add(m.LogicId);
            }
            foreach (MachineRecord machine in MachineRegistry.AllRecords)
            {
                if (machine != null && machine.RegionId == HomeValleyLayout.RegionId && machine.IsAlive && !_markerIds.Contains(machine.LogicId))
                {
                    complete &= CreateMachineHandle(machine) != null;
                    _markerIds.Add(machine.LogicId);
                }
            }
            _rosterSynced = complete ? revision : int.MinValue;
        }

        /// <summary>供 <see cref="HomeValleyWorkOrders.Tick"/> 赶路阶段路径停滞看门狗查询机器实时坐标
        /// （<see cref="MachineRecord.WorldPosition"/> 只在 Exit 时才同步，赶路途中是过期值，必须读
        /// Transform 实时位置）。</summary>
        private Vector2? GetMachinePosition(int logicId)
        {
            // FG0-ARCH-03：句柄按 LogicId 在战斗地点的字典里（O(1)），不逐台扫描。
            HomeValleyMachineMarker marker = FindMarker(logicId);
            return marker != null ? marker.Position : (Vector2?)null;
        }

        /// <summary>FG0-ARCH-06：机器沿寻路路线剩余的长度（赶路看门狗按它判断推进；不在沿路线走返回 null，退回直线距离）。</summary>
        private float? GetRemainingRoute(int logicId)
        {
            HomeValleyMachineMarker marker = FindMarker(logicId);
            if (marker == null || _combat == null)
            {
                return null;
            }
            double remaining = _combat.RemainingRoute(marker.UnitId);
            return remaining >= 0 ? (float)remaining : (float?)null;
        }

        /// <summary>FG0-ARCH-06：搬运送货那一腿（核心）无法到达、等待 30 秒后，重新下达送货赶路。</summary>
        private void ResumeHaulDelivery(WorkOrderRecord order)
        {
            HomeValleyMachineMarker marker = order != null ? FindMarker(order.AssignedMachineLogicId) : null;
            if (marker == null)
            {
                return;
            }
            Vector3 corePos = new Vector3(HomeValleyLayout.Core.Position.x, 1f, HomeValleyLayout.Core.Position.y);
            marker.CommandMoveTo(corePos, HaulDestinationArrival(order.WorkOrderId));
        }

        /// <summary>PathBlocked 触发时的释放回调：让对应 marker 停止赶路，不留一个订单已经
        /// Waiting/释放但视觉上机器还在朝旧目标走的不一致状态。</summary>
        private void ReleaseMachineMovement(int logicId)
        {
            FindMarker(logicId)?.CancelCommandMove();
        }

        /// <summary>FG0-ARCH-03：按 LogicId 取家园里的机器句柄——战斗地点的字典查找（O(1)）；
        /// 句柄集合与 <see cref="_machineMarkers"/> 一致（两者只在 <see cref="CreateMachineHandle"/> / 对账 / 进出场时同步增删）。</summary>
        private HomeValleyMachineMarker FindMarker(int logicId)
        {
            return _combat != null && _combat.TryGetMachineMarker(logicId, out HomeValleyMachineMarker marker) ? marker : null;
        }

        /// <summary>ERD-WRK-002"直控机器暂不领取新单"的判定来源——<see cref="HomeValleyWorkOrders.Tick"/>
        /// 的分配引擎不下沉持有 <see cref="_possessed"/>，只能靠委托查询。ER4-RETROFIT-01：改造面板
        /// （<c>UI.Factory.FactoryPanelUIToolkit</c>）同样需要"目标机是否正被直控"这一判定，改为公开。</summary>
        public bool IsMachineDirectControlled(int logicId)
        {
            return _possessed != null && _possessed.LogicId == logicId;
        }

        /// <summary>
        /// 工单分配引擎的“不要动它”判定（FGR-BASE-020：只执行玩家显式设定的命令和规则）：直控中，或正在执行玩家下达的命令
        /// （编队的移动 / 攻击 / 守卫 / 撤退，右键地面的直接移动）。自己在办工单的机器由分配引擎另行排除；
        /// 命令做完（到达、结束）后内核里没有命令，才重新算空闲机器、按工作优先级接单。
        /// 不这样做的话，编队行军途中会有机器被自动派去施工，玩家的命令被静默覆盖（FGJ-M0 旅程实测）。
        /// </summary>
        private bool IsMachineTakenByPlayer(int logicId)
        {
            if (IsMachineDirectControlled(logicId))
            {
                return true;
            }
            // FG8-EXP-02：正在星球上行军的远征队成员听远征命令（FGR-BASE-020）：工作单分配与常驻规则都不派它，即使它此刻停着（待命 / 已走到集结点）。
            if (ExpeditionMarchService.IsMarchMember(logicId))
            {
                return true;
            }
            if (_combat == null || !_combat.TryGetMachineMarker(logicId, out HomeValleyMachineMarker m) || m.Site == null
                || !m.Site.TryGetCommand(m.UnitId, out BinGames.Sim.Combat.CombatCommand cmd) || cmd.Kind == BinGames.Sim.Combat.CombatCommandKind.None)
            {
                return false;
            }
            // 带到达回调的工作赶路是工单系统自己下的（不是玩家的命令）：工单还在办时分配引擎另行排除；工单已被撤销（例如在建造模式里撤掉规划）
            // 而机器还在往旧工地走时，要能立刻改派，不能空跑到底。右键地面的直接移动不带回调（Target = 0），算玩家的命令。
            return !(cmd.Kind == BinGames.Sim.Combat.CombatCommandKind.WorkMove && cmd.Target == CombatSite.WorkMoveArrivalTag);
        }

        /// <summary>
        /// 玩家把机器调去做别的（编队命令、右键地面移动）之前，处理它手上的工单：
        /// 搬运单 → 按取消处理（货舱里的货放回地面、资源事务退回）：搬运的货已从地面拿起、只挂在这台机器身上，交还分配池会让货没人负责；
        /// 其余工单 → 交还分配池（回 Ready、解除绑定；建造规划、已扣资源保留），不撤掉玩家的规划。
        /// </summary>
        private static void YieldWorkOrderForPlayerCommand(CampaignState state, HomeValleyMachineMarker marker)
        {
            WorkOrderRecord active = HomeValleyWorkOrders.FindActiveOrderForMachine(state, marker.LogicId);
            if (active == null)
            {
                return;
            }
            if (active.Kind == WorkOrderKind.Haul)
            {
                Vector3 pos = marker.Position3;
                HomeValleyWorkOrders.CancelOrder(state, active.WorkOrderId, new Vector2(pos.x, pos.z));
                return;
            }
            HomeValleyWorkOrders.OnMachinePossessed(state, marker.LogicId);
        }

        /// <summary>ER3-WRK-02 分配引擎选中一台空闲机器后的回调：与玩家点选下令
        /// （<see cref="CommandWork"/>/<see cref="CommandHaul"/>）共用同一条移动链
        /// （<see cref="BeginMovementForOrder"/>），只是移动指令的发起方从"玩家点击"变成
        /// "分配引擎"，目的地也相应从"鼠标射线落点"改用 <see cref="HomeValleyWorkOrders.ResolveWorkPosition"/>
        /// 的精确锚点坐标（两者在建筑/残骸/地面物上的取值本就是同一位置，行为一致）。</summary>
        private void BeginAutoAssignedMovement(WorkOrderRecord order)
        {
            HomeValleyMachineMarker marker = FindMarker(order.AssignedMachineLogicId);
            if (marker == null)
            {
                // ER3-SOFTLOCK-01：紧急救援机是本帧才登记进 MachineRegistry 的（不像开局两台机器
                // 在 Enter() 的 BuildVisuals 里就有可视化对象），当场补建一个再继续——不能指望
                // SyncWorldVisuals 的逐帧对账（那是本帧 Update 更晚才跑，等它跑到时这次移动指令
                // 已经错过），否则一台机器生成后要等到下一次真正调用它才会显形。
                if (MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord record) && record.IsAlive)
                {
                    CreateMachineHandle(record);
                    marker = FindMarker(order.AssignedMachineLogicId);
                }
            }
            if (marker == null)
            {
                // 理论上不应再发生（上面已经补建过一次）；真出现就跳过这一轮，订单已是 Reserved，
                // 下一次 0.5 秒评估会因为它一直没有实际动起来而继续留在候选池里（不会丢单）。
                Log.Warning($"[HomeValleyController] 自动分配命中订单 {order.WorkOrderId}，" +
                    $"但机器 {order.AssignedMachineLogicId} 无可视化对象且补建失败，本轮跳过移动。");
                return;
            }

            // ER5-CMD-01：分配引擎即将接管这台机器的 Transform，先取消可能正在执行的战略命令
            // （理论上分配引擎只挑选空闲机器，但受控/战略命令中的机器不参与分配——这里仍双保险一次，
            // 免得未来分配条件变化时悄悄引入两套移动系统同帧打架的问题）。
            SquadCommands.CancelCommandFor(order.AssignedMachineLogicId);

            Vector2 pos2 = HomeValleyWorkOrders.ResolveWorkPosition(CampaignSession.Current, order);
            Vector3 destination = new Vector3(pos2.x, 1f, pos2.y);
            BeginMovementForOrder(marker, destination, order);
        }

        /// <summary>ER2-INPUT-01：Tab 循环切换接管目标 + WASD 直控移动。仅在真正处于 Direct
        /// 视角（不含过渡中）且确有接管目标时生效；<see cref="InputRouter"/> 的域互斥已经保证
        /// 战略视角下这里的 GetActionKey/ConsumeAction 全部读不到东西，不需要再判一次 Mode。</summary>
        private void HandleDirectControl(float dt)
        {
            if (_possessed == null)
            {
                return;
            }

            if (InputRouter.ConsumeAction(GameActionId.CycleControlTarget, InputScope.Direct))
            {
                // FG1-SIG-03：Tab（可重绑）= 把信号切到下一台能接入的机器——同样走 0.35 秒过渡、离开的机器回到本地配置；
                // 被干扰等不可接入的机器跳过，全都不行时给出第一条原因。
                Signal.SignalUplinkService.RequestCycle();
            }
            if (Signal.SignalUplinkService.IsPending)
            {
                // FGR-SIG-031：接入过渡期间冻结冲突输入——当前机器原地待命，不带着上一帧的移动输入滑走，也不开火。
                _possessed.SetDirectInput(Vector2.zero);
                return;
            }

            float x = 0f;
            float z = 0f;
            if (InputRouter.GetActionKey(GameActionId.MoveLeft, InputScope.Direct)) { x -= 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveRight, InputScope.Direct)) { x += 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveBack, InputScope.Direct)) { z -= 1f; }
            if (InputRouter.GetActionKey(GameActionId.MoveForward, InputScope.Direct)) { z += 1f; }
            if (x == 0f && z == 0f)
            {
                // FG15-UX-02（FGT-UX-008 只用鼠标完成主流程）：按住右键朝指针下的地面走（键盘方向优先）。
                Vector2 mouseMove = InputRouter.DirectMouseMove(_camera, _possessed.Position3);
                x = mouseMove.x;
                z = mouseMove.y;
            }

            if (x != 0f || z != 0f)
            {
                _lastFacing = new Vector2(x, z).normalized; // ER5-INT-01：E 候选"指向"排序读这个。
            }

            // FG0-ARCH-03：直控输入交给内核（模拟步里按机器速度移动；暂停时不走步）。
            _possessed.SetDirectInput(new Vector2(x, z));

            // ER4-PRIM-05 STORY-EXECUTION-CARDS.md 第1条"鼠标瞄准+左键攻击"——归还谷地 WASD 直控此前
            // 只有移动，这是本 Story 唯一的全新玩法机制（其余都是把已有编译/装配出口接起来）。左键复用
            // 与 Strategy 域选中点击（HandleSelectionClick）同一套 InputRouter.GetMouseButtonDown 用法，
            // 只是域换成 Direct——两个域互斥，同一物理键不会被重复消费。
            if (InputRouter.GetMouseButtonDown(0, InputScope.Direct) &&
                InputRouter.TryGetPointer(InputScope.Direct, out Vector3 aimPointer))
            {
                TryDirectAttack(aimPointer);
            }
        }

        /// <summary>直控攻击：鼠标屏幕位置反投影到地面（y=0）算出瞄准方向，交给
        /// <see cref="HomeValleyCombatTargets.TryFindTargetInAim"/> 做锥形+射程判定；命中后走
        /// <see cref="HomeValleyCombatTargets.TryAttack"/> 唯一结算入口（与 AI 共用同一实现）。
        /// 瞄准落空/没有装配输出都是合法负向路径，只记日志不抛错。</summary>
        private void TryDirectAttack(Vector3 screenPointer)
        {
            if (_camera == null || _possessed == null)
            {
                return;
            }

            Ray ray = BinGames.Sim.ViewOrigin.WorldRay(_camera, screenPointer);
            if (!PlanetGroundSampler.TryWorldRayToPlanetGround(ray, out Vector3 worldPoint))
            {
                return;
            }

            Vector3 originV3 = _possessed.Position3;
            Vector2 origin = new Vector2(originV3.x, originV3.z);
            Vector2 aimDir = new Vector2(worldPoint.x, worldPoint.z) - origin;

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }

            CombatTargetRecord target = HomeValleyCombatTargets.TryFindTargetInAim(state, origin, aimDir);
            if (target == null)
            {
                // EMG1-E2E-01：点在敌方内核单位上（家园世界里的据点驻军 / 突袭者，没有训练靶记录）时按该单位开火——与远征地点直控同一内核规则
                // （CombatKernel.FireAt：射程、冷却、过热、接入程序）；此前家园直控只认训练靶，接入后打不了身边的敌人。
                int unit = _combat != null ? _combat.FindNearestHostile(new Vector2(worldPoint.x, worldPoint.z), DirectPickRadius) : 0;
                if (unit > 0)
                {
                    bool fired = _combat.TryFireAtUnit(_possessed.LogicId, unit, out CombatFireResult res, out string why);
                    if (!fired)
                    {
                        Log.Info($"[HomeValleyController] 直控攻击敌方单位 {unit} 没开火：{why}");
                    }
                    return;
                }
                Log.Info("[HomeValleyController] 直控攻击：瞄准方向/射程内没有可命中的低威胁残骸靶。");
                return;
            }

            HomeValleyCombatTargets.TryAttack(state, _possessed.LogicId, target.TargetId, state.RandomSeed, isAiSource: false);
        }

        /// <summary>ER4-PRIM-05 STORY-EXECUTION-CARDS.md 第2条"玩家/AI 各使用一次同一出口"——未被直控、空闲、在射程内的机器每隔 5 秒自动打一次训练靶。
        /// FG0-ARCH-03：逐机器的射程 / 间隔判定在家园战斗内核（AutoEngage 行为，每步 O(机器数) 在 AOT）；命中结算仍走
        /// <see cref="HomeValleyCombatTargets.TryAttack"/>（<c>isAiSource: true</c>，经 HomeValleyCombatRules.OnEngageRequest），与玩家直控同一出口。</summary>
        public const float AiEngageIntervalSeconds = 5f;

        /// <summary>EMG1-E2E-01：直控左键点地面时，离点击点多近的敌方单位算“点中了”（格）。</summary>
        public const float DirectPickRadius = 2.5f;

        public int? SelectedMachineLogicId => _selected != null ? _selected.LogicId : (int?)null;

        /// <summary>ER5-CTL-01：HUD 显示"编号/蓝图"用——当前受控机器 LogicId，没有接管返回 null。</summary>
        public int? PossessedMachineLogicId => _possessed != null ? _possessed.LogicId : (int?)null;

        /// <summary>ER5-CTL-01：候选条 UI 点击一台合法机器后，若镜头尚未处于 Direct，补一次正式的
        /// 0.35 秒过渡请求（Tab/M 键路径已经在各自域内触发，这条专供候选条这种"战略视角下点击 UI
        /// 直接接管"的新入口）。已经在 Direct 时是安全 no-op（不产生第二次过渡）。</summary>
        public bool RequestDirectView() => _cameraDirector != null && _cameraDirector.RequestDirect();

        /// <summary>ER4-FAC-01：装配站面板开关状态。点击装配站建筑切换（见 <see cref="HandleSelectionClick"/>），
        /// 独立于机器选中/移动指令——面板是管理界面，不要求玩家先选一台机器才能打开。</summary>
        private bool _factoryPanelOpen;
        public bool IsFactoryPanelOpen => _factoryPanelOpen;
        public void SetFactoryPanelOpen(bool open) => SetHomePanelOpen(ref _factoryPanelOpen, open);

        /// <summary>ER5-EXP-01：远征准备面板开关状态。点击已修复（Operational）的信号塔切换（见
        /// <see cref="HandleSelectionClick"/>）——同一栋建筑 Damaged 时点击仍走既有"修复"下令路径，
        /// 不冲突（两者按建筑当前施工状态互斥分流）。信号塔是叙事上的"往破碎都市广播/建立航线"的
        /// 那个建筑，AC-JRN-006 原文"修复信号塔；破碎都市从 Locked 变 Available；远征准备列出机器
        /// 能力和带宽"三件事本就是同一条玩家旅程的连续三步，复用它做出征准备的入口而不是另建一个
        /// 专属"远征闸门"建筑物，避免内容锁定表再加一条无预算的新建筑。</summary>
        private bool _expeditionPrepPanelOpen;
        public bool IsExpeditionPrepPanelOpen => _expeditionPrepPanelOpen;
        public void SetExpeditionPrepPanelOpen(bool open) => SetHomePanelOpen(ref _expeditionPrepPanelOpen, open);

        /// <summary>ER7-BEACON-01：信标启动确认面板开关状态——同 <see cref="IsExpeditionPrepPanelOpen"/>
        /// 先例，E 交互 `Complete` 只负责打开面板（"二次确认"的第一次确认已经是"按住E"本身，面板里的
        /// 确认按钮才是第二次），真正调用 <see cref="HomeValleyBeacon.TryStartLaunch"/> 的是面板按钮。</summary>
        private bool _beaconLaunchPanelOpen;
        public bool IsBeaconLaunchPanelOpen => _beaconLaunchPanelOpen;
        public void SetBeaconLaunchPanelOpen(bool open) => SetHomePanelOpen(ref _beaconLaunchPanelOpen, open);

        /// <summary>ER4-PRIM-02：电路板面板开关状态，由 <c>CircuitBoardPanelUIToolkit</c> 自身的常驻
        /// 切换按钮驱动（不占用建筑点选路由——正式"家园蓝图"容器入口留 ER4-BLP-01，本 Story 先提供一个
        /// 独立可达的入口，不强求等那个容器落地才能测试/使用电路板）。</summary>
        private bool _circuitBoardPanelOpen;
        public bool IsCircuitBoardPanelOpen => _circuitBoardPanelOpen;
        public void SetCircuitBoardPanelOpen(bool open) => SetHomePanelOpen(ref _circuitBoardPanelOpen, open);

        /// <summary>ER4-PRIM-04：合成台面板开关状态，同 <see cref="IsCircuitBoardPanelOpen"/> 先例——
        /// 自带常驻切换按钮，不占用建筑点选路由。</summary>
        private bool _craftStationPanelOpen;
        public bool IsCraftStationPanelOpen => _craftStationPanelOpen;
        public void SetCraftStationPanelOpen(bool open) => SetHomePanelOpen(ref _craftStationPanelOpen, open);

        /// <summary>ER6-ANA-01：解析台面板开关状态——同 <see cref="IsExpeditionPrepPanelOpen"/> 先例，
        /// 点击已修复（Operational）的解析台建筑切换（专属建筑，不像装配站要身兼三职，不需要常驻
        /// 切换按钮那一套）。</summary>
        private bool _analysisPanelOpen;
        public bool IsAnalysisPanelOpen => _analysisPanelOpen;
        public void SetAnalysisPanelOpen(bool open) => SetHomePanelOpen(ref _analysisPanelOpen, open);

        private void SetHomePanelOpen(ref bool panel, bool open)
        {
            if (open)
            {
                _factoryPanelOpen = _expeditionPrepPanelOpen = _beaconLaunchPanelOpen = false;
                _circuitBoardPanelOpen = _craftStationPanelOpen = _analysisPanelOpen = false;
            }
            panel = open;
        }

        /// <summary>供工作单面板"点击定位"（AC-UI-003）调用：把选中切到该订单当前指派的机器并高亮，
        /// 与鼠标直接点机器同一套视觉反馈。订单尚未指派机器（Ready/Waiting）时无具体对象可定位，
        /// 返回 false，调用方保持原选中不报错——完整的"打开恢复面板"仍是 ER5-INT-01/UI-04 范围。</summary>
        public bool TrySelectMachine(int logicId)
        {
            HomeValleyMachineMarker marker = FindMarker(logicId);
            if (marker == null)
            {
                return false;
            }
            _selected?.SetSelected(false);
            _selected = marker;
            _selected.SetSelected(true);
            return true;
        }

        /// <summary>供工作单面板"调整工作偏好"控件调用：写入 <see cref="MachineRecord.WorkPriorities"/>
        /// 并立即唤醒分配引擎（STORY-EXECUTION-CARDS.md"优先级变化即时更新"），不必等满 0.5 秒
        /// 轮询窗口。0＝该机器永久禁用这一类自动分配，不影响玩家直接点选下令（显式命令绕过偏好）。</summary>
        public static bool TrySetMachineWorkPriority(int logicId, WorkOrderKind kind, int priority)
        {
            if (Env.SilentNightService.PriorityLocked(CampaignSession.Current, out _)) // FG7-ENV-02：静默夜期间不能改优先级（拒绝音 + 字幕写明原因）
            {
                return false;
            }
            bool ok = MachineRegistry.TrySetWorkPriority(logicId, kind, priority);
            if (ok)
            {
                HomeValleyWorkOrders.MarkAssignmentDirty();
            }
            return ok;
        }

        /// <summary>ER2-INPUT-01：CameraDirector 请求"给我一个直控目标"时的钩子（M 键从战略切
        /// 直控那一刻触发）。用当前选中的机器；没有选中就拒绝，镜头会照常留在战略视角
        /// （与细胞阶段"没有可接管的身体"是同一失败语义）。ER5-CTL-01 起校验/提交都经
        /// <see cref="Control"/>，本方法只负责"没有显式选中直接拒绝"这条前置门槛
        /// （<see cref="RegionControlSystem.TrySwitchControlledUnit"/> 的 <c>explicitLogicId</c> 为
        /// null 时走 Tab 循环语义，不是"没选中就拒绝"，两者不能共用同一条路径）。</summary>
        private bool EnsureDirectTarget()
        {
            // FG1-SIG-03（FGR-SIG-030 / 031）：选中机器后按“接入 / 退出接入”键（默认 V，可重绑）= 发起接入——校验逐条给原因，
            // 通过后进入 0.35 秒过渡，过渡结束才插入固件、重编译。点选优先；框选时取选择集里编号最小的一台；没选中时说明怎么做（不静默）。
            return Signal.SignalUplinkService.RequestFromSelection(UplinkCandidateFromSelection());
        }

        /// <summary>FG1-SIG-03：按接入键时要接入的那台（点选的；没有点选就取框选集合里编号最小的，稳定可预测）。</summary>
        private int UplinkCandidateFromSelection()
        {
            if (_selected != null)
            {
                return _selected.LogicId;
            }
            int best = 0;
            foreach (int id in SquadCommands.Selection)
            {
                if (id > 0 && (best == 0 || id < best))
                {
                    best = id;
                }
            }
            return best;
        }

        /// <summary>ER5-CTL-01：<see cref="Control"/> 接管成功提交后的收尾——同旧
        /// EnsureDirectTarget/CycleControlTarget 的既有纪律（工作单让位 + 选中同步高亮 +
        /// MachineRegistry 统计），现在两条路径与候选条 UI 共用同一个回调。</summary>
        private void OnControlPossessCommitted(int logicId)
        {
            CampaignState state = CampaignSession.Current;
            if (state != null)
            {
                // ERD-WRK-003 第三条：接管中的机器不再持有在办订单（保留已搬货物/已扣资源，订单回
                // Ready 等待重新指派），不能一边被玩家亲自开、一边又被工作单状态机继续推进。
                HomeValleyWorkOrders.OnMachinePossessed(state, logicId);
            }
            // ER4-MCH-01：任何一次真实接管都补记统计/经历（含 Tab 循环/候选条点击，不只是首次 M 键）。
            if (!RegionControlSystem.IsRestoringUplink) // FG1-SIG-03：读档恢复“信号在这台机器里”不是一次新的接入，不补记统计。
            {
                MachineRegistry.RecordControlled(logicId);
                MachineRegistry.TryMarkExperience(logicId, MachineExperienceFlags.Controlled);
            }

            HomeValleyMachineMarker marker = FindMarker(logicId);
            if (marker != null)
            {
                _selected?.SetSelected(false);
                _selected = marker;
                _selected.SetSelected(true);
            }
        }

        /// <summary>ER5-CTL-01：<see cref="Control"/> 释放一台机器时的收尾（切换出去/回战略/死亡/
        /// 失联全部经这条口子）——"退出后重评估"：这台机器不再受玩家亲自驾驶，立即让分配引擎把它
        /// 纳入下一轮候选，不必等满 0.5 秒轮询窗口。</summary>
        private void OnControlReleased(int logicId)
        {
            HomeValleyWorkOrders.MarkAssignmentDirty();
        }

        /// <summary>把归还谷地的具体绑定接进共享的 <see cref="RegionControlSystem"/>。FG9-FAC-01 起家园也有干扰：突袭 / 迎战的静默干扰机
        /// （攻城单位带 JamEmitter）展开干扰场，<see cref="RegionControlContext.IsPositionJammed"/> 走与远征地点同一个判据
        /// <see cref="Signal.SignalLinkService.IsJammedAt"/>（没有干扰机时恒为 false，行为与此前一致）。</summary>
        private void SetupControlSystem()
        {
            Control.Bind(new RegionControlContext
            {
                RegionId = HomeValleyLayout.RegionId,
                Markers = _machineMarkers,
                GetPossessed = () => _possessed,
                SetPossessed = SetPossessedMarker,
                IsCameraTransitioning = () => _cameraDirector != null && _cameraDirector.Mode == ViewMode.Transition,
                // FG9-FAC-01（DEBT-FG6DEF05-04）：突袭来的静默干扰机带干扰场——场内的机器 / 炮塔接入被拒、被接入的按宽限断链（与远征地点同一判据）。
                IsPositionJammed = pos => Signal.SignalLinkService.IsJammedAt(CampaignSession.Current, HomeValleyLayout.RegionId, pos),
                SquadCommands = SquadCommands,
                OnPossessCommitted = OnControlPossessCommitted,
                OnReleased = OnControlReleased,
                FallbackAnchor = () => HomeValleyLayout.Core.Position,
            });
        }

        // ── ER5-INT-01：E 交互（残骸拆解/战利品装载/信标启动占位）───────────────────

        /// <summary>把归还谷地的候选来源/朝向/门槛接进共享的 <see cref="RegionInteractionSystem"/>。
        /// 可达性判定复用 <see cref="SetupSquadCommands"/> 同一份锚点净空障碍列表——两处都是"锚点当
        /// 局部静态障碍"的同一份事实，不重复建第二份。</summary>
        private void SetupInteraction()
        {
            var obstacles = new List<(Vector2 Position, float Radius)>();
            foreach (HomeValleyLayout.Anchor anchor in HomeValleyLayout.AllAnchors())
            {
                obstacles.Add((anchor.Position, anchor.ClearanceRadius));
            }

            Interact.Bind(new RegionInteractContext
            {
                GetPossessed = () => _possessed,
                GateCheck = () =>
                {
                    // 归还谷地平时没有干扰（FG9-FAC-01 起只有突袭干扰机在场时才有，判据见 SetupControlSystem），一般不会有 Suspended
                    // 态。DEBT-ER5INT01-03：MachineLostControl 判定口与 FracturedCityController 同款
                    // 理由，见该处注释——"控制彻底丢失"由 Tick() 顶部 possessed==null 分支统一处理为
                    // NoControlledUnit，效果一致。
                    return InputRouter.ModalUiOpen ? RegionInteractFailure.ModalBlocked : RegionInteractFailure.None;
                },
                BuildCandidates = BuildInteractCandidates,
                GetFacing = () => _lastFacing,
                Obstacles = obstacles,
            });
        }

        private List<RegionInteractCandidate> BuildInteractCandidates()
        {
            var list = new List<RegionInteractCandidate>(4);
            CampaignState state = CampaignSession.Current;
            if (state == null || _possessed == null)
            {
                return list;
            }

            RegionRecord region = state.RegionRecords?.FirstOrDefault(r => r.RegionId == HomeValleyLayout.RegionId);
            AddWreckageCandidate(list, region, HomeValleyLayout.Wreckage1NodeId, HomeValleyLayout.Wreckage1.Position);
            AddWreckageCandidate(list, region, HomeValleyLayout.Wreckage2NodeId, HomeValleyLayout.Wreckage2.Position);

            if (state.GroundItems != null)
            {
                foreach (GroundItemRecord item in state.GroundItems)
                {
                    if (item.RegionId != HomeValleyLayout.RegionId)
                    {
                        continue;
                    }
                    string groundItemId = item.GroundItemId;
                    Vector2 pos = item.Position;
                    list.Add(new RegionInteractCandidate
                    {
                        Id = "loot:" + groundItemId,
                        Category = RegionInteractCategory.LootLoad,
                        Position = pos,
                        HoldSeconds = 0.5f,
                        Priority = 10,
                        ActionVerb = GameText.Get("home.ctl.load"),
                        Validate = () =>
                        {
                            GroundItemRecord g = HomeValleyCargo.FindGroundItem(CampaignSession.Current, groundItemId);
                            return g == null
                                ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("home.ctl.the_ground_item_no"))
                                : RegionInteractResult.Ok();
                        },
                        Complete = () => CompleteLootLoad(groundItemId),
                    });
                }
            }

            // ER7-BEACON-01：信标启动——只在建筑真实存在时提供候选（未建成时"按E"没有意义，玩家应该
            // 去点建造位造它，不是对着预留位空按E）。真正的启动判定（Operational/Powered/是否已启动过）
            // 全部委托 HomeValleyBeacon，本候选的 Complete 只打开二次确认面板，不直接调用 TryStartLaunch
            // （"E 交互要求玩家二次确认"字面要求——按住E是第一次确认，面板里再点一次确认按钮才真正启动）。
            if (HomeValleyBeacon.Exists(state))
            {
                list.Add(new RegionInteractCandidate
                {
                    Id = "beacon:" + HomeValleyLayout.BeaconSlotId,
                    Category = RegionInteractCategory.BeaconActivate,
                    // FG0-ARCH-04：信标可以放在格网上任意合法位置，交互点跟着建筑走。
                    Position = HomeValleyBeacon.FindBuilding(state)?.Position ?? HomeValleyLayout.BeaconSlot.Position,
                    HoldSeconds = 1.5f,
                    Priority = -10,
                    ActionVerb = GameText.Get("home.ctl.launch_beacon"),
                    Validate = () =>
                    {
                        CampaignState s = CampaignSession.Current;
                        if (HomeValleyBeacon.IsLaunched(s) || HomeValleyBeacon.IsLaunching(s))
                        {
                            return RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("home.ctl.beacon_launched"));
                        }
                        return RegionInteractResult.Ok();
                    },
                    Complete = () =>
                    {
                        SetBeaconLaunchPanelOpen(true);
                        return RegionInteractResult.Ok();
                    },
                });
            }

            return list;
        }

        private void AddWreckageCandidate(List<RegionInteractCandidate> list, RegionRecord region, string nodeId, Vector2 position)
        {
            bool destroyed = region?.DestroyedNodeIds != null && region.DestroyedNodeIds.Contains(nodeId);
            if (destroyed)
            {
                return;
            }
            list.Add(new RegionInteractCandidate
            {
                Id = "wreckage:" + nodeId,
                Category = RegionInteractCategory.WreckageSalvage,
                Position = position,
                HoldSeconds = 0f, // 点击即启动/加入——真正耗时由 HomeValleyWorkOrders 的 Duration 状态机负责。
                Priority = 20,
                ActionVerb = GameText.Get("alarm.kind.salvage"),
                Validate = () =>
                {
                    CampaignState s = CampaignSession.Current;
                    RegionRecord r = s?.RegionRecords?.FirstOrDefault(x => x.RegionId == HomeValleyLayout.RegionId);
                    return r?.DestroyedNodeIds != null && r.DestroyedNodeIds.Contains(nodeId)
                        ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("home.ctl.wreckage_salvaged"))
                        : RegionInteractResult.Ok();
                },
                Complete = () => CompleteWreckageSalvageInteract(nodeId),
            });
        }

        /// <summary>E 触发的直控拆解：与点选下令同一条 <see cref="HomeValleyWorkOrders.TryCreateSalvage"/>
        /// 状态机——机器已经站在范围内，等同"已到达"，立即推进 Reserved→InProgress，不再走 CommandMoveTo
        /// 赶路那一段（不需要，也不应该：直控机器本来就不接受 CommandMoveTo 覆盖，见类注释既有纪律）。</summary>
        private RegionInteractResult CompleteWreckageSalvageInteract(string nodeId)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || _possessed == null)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.NoControlledUnit, GameText.Get("home.ctl.no_controlled_machine"));
            }
            HomeValleyWorkOrders.WorkOrderOpResult result = HomeValleyWorkOrders.TryCreateSalvage(state, nodeId, _possessed.LogicId);
            if (!result.Success)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("home.ctl.salvage_cannot_start") + result.FailureReason);
            }
            HomeValleyWorkOrders.OnArrivedAtWork(state, result.WorkOrderId);
            HomeValleyWorkOrders.MarkAssignmentDirty();
            return RegionInteractResult.Ok(GameText.Get("home.ctl.salvage_started"));
        }

        /// <summary>E 触发的战利品装载——通用地面物两阶段搬运票据一次性走完（同
        /// <see cref="TryCollectWreckageDrop"/> 先例，泛化到任意本区域地面物，不限定拆解掉落）。</summary>
        private RegionInteractResult CompleteLootLoad(string groundItemId)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.NoControlledUnit, GameText.Get("home.ctl.no_active_reclamation_valley"));
            }
            HomeValleyCargo.HaulTicket ticket = HomeValleyCargo.TryReserveHaul(state, groundItemId);
            if (ticket == null)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("home.ctl.the_ground_item_no"));
            }
            HomeValleyCargo.StoreResult store = HomeValleyCargo.CommitHaul(state, ticket);
            if (!store.Success)
            {
                RegionInteractFailure failure = store.FailureReason != null && store.FailureReason.StartsWith("storage-full")
                    ? RegionInteractFailure.CargoFull
                    : RegionInteractFailure.TargetGone;
                return RegionInteractResult.Fail(failure, GameText.Get("home.ctl.load_failed") + store.FailureReason);
            }
            return RegionInteractResult.Ok(GameText.Get("home.ctl.loaded"));
        }

        /// <summary>ER5-INT-01"离开3米时停止并恢复原物状态"——直控拆解没有独立的距离守卫（既有
        /// WorkOrder Tick 只在赶路阶段 Reserved 才看位置），玩家用 WASD 亲自把机器开走属于本 Story
        /// 引入的新场景，需要单独看住。<see cref="HomeValleyWorkOrders.CancelOrder"/> 会原样退还预留的
        /// 废料事务、不留半点产出——"恢复原物状态"字面意义上的满足（节点没被标记摧毁，没有资源变化）。</summary>
        private void TickDirectSalvageRangeGuard(CampaignState state)
        {
            if (_possessed == null)
            {
                return;
            }
            WorkOrderRecord order = HomeValleyWorkOrders.FindActiveOrderForMachine(state, _possessed.LogicId);
            if (order == null || order.Kind != WorkOrderKind.Salvage)
            {
                return;
            }
            Vector2 targetPos = HomeValleyWorkOrders.ResolveWorkPosition(state, order);
            Vector3 p = _possessed.Position3;
            if (Vector2.Distance(new Vector2(p.x, p.z), targetPos) <= RegionInteractionSystem.InteractRange)
            {
                return;
            }
            Vector2 currentPos = new Vector2(p.x, p.z);
            HomeValleyWorkOrders.CancelOrder(state, order.WorkOrderId, currentPos);
            Interact.NotifySubtitle(GameText.Get("home.ctl.left_interaction_range_salvage"));
            Log.Info($"[HomeValleyController] 直控拆解 {order.WorkOrderId} 因离开交互范围（>{RegionInteractionSystem.InteractRange}米）被取消。");
        }

        /// <summary>CameraDirector 的直控锚点来源：接管中的机器的世界 XZ 位置；没有接管返回 false。</summary>
        private bool TryGetPossessedAnchor(out float2 anchor)
        {
            // FG1-SIG-03：接入过渡中镜头飞向要接入的那台（信号还在原处，过渡结束才提交）。
            if (Signal.SignalUplinkService.TryGetPendingAnchorTarget(SiteId, out int pendingId) && FindMarker(pendingId) is HomeValleyMachineMarker pending)
            {
                Vector3 pv = pending.View != null ? pending.View.transform.position : pending.Position3;
                anchor = new float2(pv.x, pv.z);
                return true;
            }
            if (_possessed != null)
            {
                // 镜头跟随插值后的画面位置（有表现对象时），60 Hz 模拟在高帧率下镜头也不一顿一顿；没有表现对象时读内核位置。
                Vector3 v = _possessed.View != null ? _possessed.View.transform.position : _possessed.Position3;
                anchor = new float2(v.x, v.z);
                return true;
            }
            anchor = float2.zero;
            return false;
        }

        /// <summary>接入状态写进内核：受控机不执行编队命令，位移来自直控输入（释放时清零输入）。</summary>
        private void SetPossessedMarker(HomeValleyMachineMarker marker)
        {
            if (_possessed != null && _possessed != marker)
            {
                _combat?.SetPossessed(_possessed.LogicId, false);
            }
            _possessed = marker;
            if (marker != null)
            {
                _combat?.SetPossessed(marker.LogicId, true);
            }
        }

        /// <summary>退出归还谷地（进远征/回主菜单）。只清理本区域的运行时表现，
        /// <see cref="MachineRegistry"/>/<see cref="CampaignState"/> 记录原样保留——
        /// 这就是"持久化"要求：回城/再次读档要看到同一批建筑与残骸状态，不是重新生成。</summary>
        public void Exit()
        {
            if (!IsLoaded)
            {
                return;
            }

            // FG0-ARCH-03：内核随后释放——积压的玩法事件先全部结算，不随队列丢掉。
            _combat?.FlushPendingEvents();
            SyncLiveStateBackToRecords();
            // FG0-ARCH-03：家园战斗内核随家园卸载释放（整个世界卸载 = 回主菜单 / 回滚）；存档里的快照随之删除（记录已写回）。
            CombatSites.Close(SiteId, CampaignSession.Current, dropRecord: true);
            _combat = null;
            BuildMode.Shutdown(); // FG0-ARCH-04：建造模式的虚影 / 叠加层 / 输入上下文与区域成对释放。
            Grid.HomeGridService.FootprintClaimed -= OnFootprintClaimed;
            HomeGridService.ShutdownStreaming(); // FG0-ARCH-05：在飞的区块生成任务与区域成对释放（格网本身保留）。
            HomeValleyBuildMode.Unbind(BuildMode);
            SquadCommands.PointerSuppressed = false;
            DestroyVisuals();
            _machineMarkers.Clear();
            _cachedExploredFeatureCircles.Clear();
            _staticExploredRev = int.MinValue;
            _staticOutpostsRef = null;
            _staticPlanRef = null;
            _staticBlockersSig = int.MinValue;
            ClearExternalWorldMarkers();
            Terrain.TerrainV6ObstacleBridge.ResetActiveUnitSyncCache();
            _rosterSynced = int.MinValue;
            _selected = null;
            // ER4-BLP-02：区域卸载与登记表解绑成对——清空当前会话的装配登记缓存（不影响
            // CampaignState.MachineRecords 本身，机器长期记录原样保留，下次 Enter 重新登记）。
            MachineLoadoutRegistry.Clear();
            // FG0-ARCH-01：镜头归全局镜头管理器（WorldSimulation.UnloadAll → WorldView.Reset 统一解绑并复位输入）。
            _possessed = null;
            _factoryPanelOpen = false;
            _expeditionPrepPanelOpen = false;
            // ER5-CMD-01：选择集/编组/排队命令/最近事件全部清空——不跨局残留（DestroyVisuals 已经
            // 摧毁 _root，SquadCommands 内部对选中环/目的地标记的 Destroy 调用在此之后只是安全的
            // no-op，真正要紧的是清掉 C# 侧的字典/列表状态）。
            SquadCommands.Unbind();
            Control.Unbind();
            Interact.Unbind();
            IsLoaded = false;
            Log.Info("[HomeValleyController] 已退出归还谷地。");
        }

        // ── 首次进入播种 / 持久化 ────────────────────────────────────────────

        private static bool TryFindRegion(CampaignState state, out RegionRecord region)
        {
            region = state.RegionRecords?.FirstOrDefault(r => r.RegionId == HomeValleyLayout.RegionId);
            return region != null;
        }

        private static int CountRegionBuildings(CampaignState state)
        {
            return state.BuildingRecords?.Count(b => b.RegionId == HomeValleyLayout.RegionId) ?? 0;
        }

        /// <summary>首次进入才建立 RegionRecord + 7 条 BuildingRecord；已存在则原样跳过——
        /// 这是"第二次进入/读档不重复对象"负向用例的核心保证。</summary>
        private static void EnsureRegionSeeded(CampaignState state)
        {
            if (TryFindRegion(state, out _))
            {
                return;
            }

            var region = new RegionRecord
            {
                RegionId = HomeValleyLayout.RegionId,
                State = RegionState.Active,
                DiscoveredNodes = new[] { HomeValleyLayout.Wreckage1NodeId, HomeValleyLayout.Wreckage2NodeId },
                DestroyedNodeIds = Array.Empty<string>(),
                LootedContainerIds = Array.Empty<string>(),
                LostQuestSalvageIds = Array.Empty<string>(),
                EnemyAlertLevel = 0f,
                AdaptationId = null,
                ExpeditionCount = 0,
                CoreGateUnlocked = false,
                CoreState = null,
            };
            state.RegionRecords = (state.RegionRecords ?? Array.Empty<RegionRecord>())
                .Append(region).ToArray();

            // FG0-ARCH-04（FGR-ARC-001“迁移”）：Demo 的 7 座固定锚点建筑改为按开局布局表 fg.TbStartLayout 生成的格网建筑
            // （位置 = 核心枢轴格 + 偏移，朝向写在表里，占地来自 fg.TbBuildingGrid）；唯一生成入口 HomeGridService.CreateStartBuildings。
            List<BuildingRecord> buildings = HomeGridService.CreateStartBuildings(state);
            state.BuildingRecords = (state.BuildingRecords ?? Array.Empty<BuildingRecord>())
                .Concat(buildings).ToArray();

            // DEMO-CONTENT-LOCK.md §2.2：核心基础电力 20、带宽 3——只是占位显示值，Enter() 里
            // 紧接着的 HomeValleyPowerGrid.Recompute 会用同样的常量重新算一遍并覆盖（此刻发电机/
            // 信号塔都还是 Damaged，算出来的结果与这里完全一致，这两行只防御"万一 Recompute
            // 调用点被后续改动移除"的极端情况，不是第二份权威来源）。
            state.PowerCapacity = HomeValleyLayout.BaseCoreSupply;
            state.SignalBandwidth = HomeValleyLayout.BaseSignalBandwidth;

            Log.Info("[HomeValleyController] 首次进入归还谷地：已播种 RegionRecord + 7 条建筑记录。");
        }

        /// <summary>首次进入才登记 ERC-001/002；已有记录（新战役当局已生成，或读档已恢复）时
        /// 原样复用，绝不重复 SpawnMachine——否则每次回城都会多出一台机器（AC-LIFE-001/002）。
        ///
        /// ER4-PRIM-02 前：blueprintId 传的是字面 "placeholder:erc_001" 占位串，没有对应的真实
        /// <see cref="BlueprintRecord"/>——"默认机器"这个说法只停留在纸面。本 Story 起改传真实蓝图 ID
        /// （bp_erc001/bp_hauler，由 <see cref="HomeValleyFactory.EnsureBlueprintsSeeded"/> 保证在本方法
        /// 调用前已经播种好，见 <see cref="Enter"/> 调用顺序调整）。</summary>
        private static void EnsureMachinesSeeded(CampaignState state)
        {
            // FG4-ECO-10（FG00 B10 / B11）：开局两台只在战役第一次进家园时播种一次。此前每次进家园（含读档）发现 ERC-001 / 搬运机阵亡就免费补一台——
            // 存读档就能刷机器，也绕过了“每个游戏日最多一台”的应急打印。之后补机器只走 SoftlockService 的每日应急打印。
            SoftlockState softlock = Economy.SoftlockService.StateOf(state);
            if (softlock != null && softlock.StartMachinesSeeded)
            {
                return;
            }
            SpawnIfMissing(HomeValleyLayout.Erc001Spawn, HomeValleyLayout.BlueprintErc001Id);
            SpawnIfMissing(HomeValleyLayout.Erc002Spawn, HomeValleyLayout.BlueprintHaulerId);
            if (softlock != null)
            {
                softlock.StartMachinesSeeded = true;
            }

            void SpawnIfMissing(HomeValleyLayout.Anchor spawn, string blueprintId)
            {
                bool exists = MachineRegistry.AllRecords.Any(r =>
                    r.RegionId == HomeValleyLayout.RegionId && r.ChassisId == spawn.Id && r.IsAlive);
                if (exists)
                {
                    return;
                }

                // ER4-BLP-02：开局机同样是"生产"的一种（只是不经装配站队列），同样要写真实版本号+签名，
                // 不能让 ERC-001/002 这两台永远停留在 BlueprintVersion=1/LoadoutSignature="" 的假状态。
                // 装配登记表本身由调用方 Enter() 在 EnsureMachinesSeeded 之后统一跑一遍
                // RegisterAllRegionMachineLoadouts 补齐，这里不重复登记。
                BlueprintRecord bp = state.BlueprintRecords?.FirstOrDefault(b => b.BlueprintId == blueprintId);
                BlueprintVersionRecord version = bp?.Versions?.FirstOrDefault(v => v.Version == bp.ActiveVersion);

                MachineOpResult result = MachineRegistry.SpawnMachine(
                    chassisId: spawn.Id,
                    blueprintId: blueprintId,
                    regionId: HomeValleyLayout.RegionId,
                    position: spawn.Position,
                    health: HomeValleyFactory.ShippedHealthOf(spawn.Id),
                    maxHealth: HomeValleyFactory.ShippedHealthOf(spawn.Id),
                    blueprintVersion: version?.Version ?? 1,
                    loadoutSignature: version?.CompileSignature);

                if (!result.Success)
                {
                    Log.Error($"[HomeValleyController] 登记机器 {spawn.Id} 失败：{result.Error} {result.Message}");
                }
            }
        }

        /// <summary>ER4-BLP-02：把当前区域全部存活机器的 (BlueprintId, BlueprintVersion) 重新登记进
        /// <see cref="MachineLoadoutRegistry"/>——覆盖"读档/重进直接带着已存在的机器记录"这条
        /// <see cref="EnsureMachinesSeeded"/> 的"首次生成"分支不会走到的路径。版本记录解析不到时只记警告
        /// 跳过该台（"任何环节绑定失败进入可见错误并拒绝生成默认强力替身"），不阻断其余机器登记或整个
        /// Enter 流程。</summary>
        private static void RegisterAllRegionMachineLoadouts(CampaignState state)
        {
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null || !m.IsAlive || m.RegionId != HomeValleyLayout.RegionId || string.IsNullOrEmpty(m.BlueprintId))
                {
                    continue;
                }
                CircuitOpResult result = MachineLoadoutRegistry.Register(state, m.LogicId, m.BlueprintId, m.BlueprintVersion);
                if (!result.Success)
                {
                    Log.Warning($"[HomeValleyController] 机器 {m.LogicId} 装配登记失败：{result.Message}");
                }
            }
        }

        /// <summary>FG0-UX-01：暂停菜单“保存并返回主菜单”存档前调用——只写回实时状态，不卸载区域。</summary>
        private Vector2? FindMachineMarkerPosition(int logicId) =>
            _combat != null && _combat.TryGetMachinePosition(logicId, out Vector2 p) ? p : (Vector2?)null;

        public void SyncLiveStateForSave()
        {
            if (IsLoaded)
            {
                // FG3-LOG-09（FGT-LOG-010“任意时刻存读档”）：这一步刚登记 / 派走的机器（装配站出厂、紧急救援、派遣远征）要到下一步开头的
                // 名册对账才进出战斗内核。存档前先把这次对账做掉（与下一步开头要做的是同一件事），存档里的内核单位与机器记录一致——
                // 否则恰好在出厂那一步存档，读档时对账会当场补建，与不存档一直跑差一步。
                CampaignState state = CampaignSession.Current;
                if (state != null && !HomeValleySoftlockGuard.IsCoreDestroyed(state))
                {
                    SyncSimEntities(state);
                }
                SyncLiveStateBackToRecords();
            }
        }

        private void SyncLiveStateBackToRecords()
        {
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker == null)
                {
                    continue;
                }
                // FG0-ARCH-01：刚派遣出去的机器在家园下一步回收标记之前仍留有旧标记——不许用家园坐标覆盖它在远征地点的记录。
                if (MachineRegistry.TryGetRecord(marker.LogicId, out MachineRecord rec) && rec.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                // FG0-ARCH-03：位置、热量、冷却的真相在内核（血量真相在记录里，不动）。
                _combat?.ExportMachine(marker.LogicId, includePosition: true);
            }
        }

        // ── 资源事务展示 ─────────────────────────────────────────────────────────

        /// <summary>核心"应急缓存180/180"是 <see cref="CampaignState.Scrap"/> 的封顶展示，不是独立
        /// 容器——ERD-ECO-001 完整的多容器资源事务模型（核心缓存/仓库/机器货舱互相转移、总量守恒）
        /// 属于 ER3-ECO-01；本 Story 只保证"180"这个数字来源可追溯、不双记账。</summary>
        public static (int Current, int Cap) GetCoreCacheDisplay(CampaignState state)
        {
            const int cap = 180;
            return (Mathf.Clamp(state.Scrap, 0, cap), cap);
        }

        /// <summary>把一处残骸拆解产出的地面物交付进家园存量。仓满时保持在地面（不丢弃），供玩家在
        /// 腾出空间（如修复仓库）后重试；幂等——同一 nodeId 的拆解物只会被拾取/交付一次，重复调用
        /// 在已交付后找不到地面物直接返回失败，不会二次发放。</summary>
        public HomeValleyCargo.StoreResult TryCollectWreckageDrop(string nodeId)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || !IsLoaded)
            {
                return HomeValleyCargo.StoreResult.Fail(GameText.Get("home.ctl.no_active_reclamation_valley"));
            }

            string salvageInstanceId = nodeId + ":salvage-drop";
            GroundItemRecord item = HomeValleyCargo.FindGroundItemBySalvageId(state, salvageInstanceId);
            if (item == null)
            {
                return HomeValleyCargo.StoreResult.Fail(GameText.Get("home.ctl.no_salvaged_wreckage_on"));
            }

            HomeValleyCargo.HaulTicket ticket = HomeValleyCargo.TryReserveHaul(state, item.GroundItemId);
            return HomeValleyCargo.CommitHaul(state, ticket, nodeId + ":salvage-tx");
        }

        /// <summary>定位针悬在建筑状态标记（y=2.9）上方，与目标条读同一份 <see cref="CampaignObjectiveCatalog"/>；
        /// 下一步不在具体位置上（例如去蓝图编辑器保存）时隐藏，不指错地方。</summary>
        private void RefreshObjectiveMarker(CampaignState state)
        {
            if (_objectiveMarker == null)
            {
                return;
            }
            if (state == null || !CampaignObjectiveCatalog.TryGetHomeMarker(state, out Vector2 where))
            {
                _objectiveMarker.SetVisible(false);
                return;
            }
            PlaceVisualOnPlanet(_objectiveMarker.transform, where.x, ObjectiveMarkerHeight, where.y);
            _objectiveMarker.SetIcon(ContentIcons.ObjectiveMarker);
            _objectiveMarker.SetVisible(true);
        }

        private static void PlaceVisualOnPlanet(Transform t, float wx, float heightOffset, float wz)
        {
            if (PlanetGroundSampler.TryProjectToPlanetSurface(wx, heightOffset, wz, out Vector3 vp, out Quaternion upRot))
            {
                t.SetPositionAndRotation(vp, upRot);
            }
            else
            {
                t.position = vp;
            }
        }

        private const float ObjectiveMarkerHeight = 4.4f;

        private void RefreshBuildingVisual(BuildingRecord building)
        {
            if (_root == null)
            {
                return;
            }
            string key = KeyOf(building.BuildingId);
            if (!_buildingVisuals.TryGetValue(key, out Transform go) || go == null)
            {
                return;
            }
            bool ghost = IsPlannedGhost(building);
            float fraction = ghost ? _siteView.FractionOf(CampaignSession.Current, building.BuildingId) : 0f;
            string icon = ghost ? _siteView.IconOf(building) : StateIconFor(building);
            bool isMega = Endgame.MegastructureService.IsSite(building.BuildingTypeId);
            int megaSig = 0;
            if (isMega)
            {
                CampaignState megaState = CampaignSession.Current;
                MegastructureState ms = Endgame.MegastructureService.StateOf(megaState);
                megaSig = HashCode.Combine(ms?.StageIndex ?? -1, Endgame.MegastructureService.AllDone(megaState));
            }
            // FG3-LOG-09（DEBT-FG0ARCH04-09）：外观签名没变就什么都不写（颜色 / 朝向 / 位置 / 虚影高度 / 状态标记 / 色盲配色 / 巨构阶段）。
            int sig = HashCode.Combine((int)building.ConstructionState, (int)building.PowerState, building.Rotation, building.GridX, building.GridY,
                Mathf.RoundToInt(fraction * 64f), icon, HashCode.Combine(_visualCvd, IsSupplyBuilding(building) && IsSupplying(building), megaSig));
            if (_buildingVisualSig.TryGetValue(key, out int seen) && seen == sig)
            {
                return;
            }
            _buildingVisualSig[key] = sig;
            VisualWrites++;
            if (!_buildingRenderers.TryGetValue(key, out Renderer renderer) || renderer == null)
            {
                renderer = go.GetComponent<Renderer>();
                _buildingRenderers[key] = renderer;
            }
            if (renderer != null)
            {
                renderer.sharedMaterial = ViewMaterials.Standard(ColorForBuilding(building));
                PlaceBuildingTransform(go, building, fraction); // FG0-ARCH-04：旋转后占地 / 朝向跟着变（格网是唯一真相）。
                if (PresentationArt.IsEnabled)
                {
                    if (isMega)
                    {
                        string nextMegaId = PresentationArt.ResolveBuildingContentId(building, CampaignSession.Current);
                        if (!_dressedMegaContentId.TryGetValue(key, out string prevMegaId)
                            || !string.Equals(prevMegaId, nextMegaId, StringComparison.Ordinal))
                        {
                            _dressedMegaContentId[key] = nextMegaId;
                            PresentationArt.Undress(go.gameObject);
                            PresentationArt.DressBuilding(go.gameObject, building);
                        }
                    }
                    ArtViewFactory.RefreshAnchorLayout(go.gameObject);
                    GameLogic.View.Presentation.Building.BuildingArtStateHelper.ApplyBuildingState(
                        go.gameObject,
                        building,
                        ghost,
                        fraction,
                        HomeValleyLayout.PowerProfile.ContainsKey(building.BuildingTypeId));
                }
            }
            if (_buildingBadges.TryGetValue(key, out WorldBadge badge) && badge != null)
            {
                PlaceVisualOnPlanet(badge.transform, building.Position.x, 2.9f, building.Position.y);
                badge.SetIcon(icon);
            }
            GameLogic.View.Presentation.Building.PresentationBuildingHooks.VisualChanged?.Invoke(building, go.gameObject);
        }

        /// <summary>FG3-LOG-09：建筑 ID → 本地键（缓存，不在每次重画时截字符串）。</summary>
        private string KeyOf(string buildingId)
        {
            if (buildingId == null)
            {
                return null;
            }
            if (!_localKeyById.TryGetValue(buildingId, out string key))
            {
                key = LocalKey(buildingId);
                _localKeyById[buildingId] = key;
            }
            return key;
        }

        /// <summary>FG0-ARCH-04：建筑 ID → 可视化节点名里的本地键（"home_valley:generator_2#2" → "generator_2#2"）。
        /// 开局建筑与每类第一座的本地键就是建筑类型 ID，Demo 以来按 "Building_" + 类型 查节点的代码与冒烟不受影响。</summary>
        public static string LocalKey(string buildingId)
        {
            string prefix = HomeValleyLayout.RegionId + ":";
            return buildingId != null && buildingId.StartsWith(prefix, StringComparison.Ordinal) ? buildingId.Substring(prefix.Length) : buildingId;
        }

        /// <summary>占位方块按格网占地摆放：中心 = 占地中心，尺寸 = 占地格数（略缩一圈留出格线），绕 Y 轴按朝向旋转。</summary>
        private static void PlaceBuildingTransform(Transform t, BuildingRecord building, float ghostFraction = 0f)
        {
            Vector2Int size = GridContent.TryGetBuilding(building.BuildingTypeId, out GameConfig.fg.BuildingGrid g)
                ? new Vector2Int(g.FootprintW, g.FootprintH)
                : new Vector2Int(3, 3);
            // 规划中 / 施工中（还没建成）：扁平的“虚影”方块，与完工建筑明显不同（FGR-LOG-006 原型）。
            bool ghost = IsPlannedGhost(building);
            // FG3-LOG-02：虚影随施工进度从扁平长到接近完工高度（进度可见，不只靠文字）。
            float height = ghost ? Mathf.Lerp(0.5f, 1.8f, Mathf.Clamp01(ghostFraction)) : 2f;
            // FG5-RND-03：靶场是一块平场地（全息投影与投影靶在上面走动，方块会把它们挡住）。
            if (!ghost && building.BuildingTypeId == Economy.TestRangeCatalog.TypeId)
            {
                height = 0.15f;
            }
            int rotDeg = GridMath.NormalizeRotation(building.Rotation);
            PlanetGroundSampler.SampleFootprintRange(
                building.Position, size.x, size.y, rotDeg,
                out float minY, out float maxY, out float gy, out _);
            if (PlanetGroundSampler.TryProjectToPlanetSurface(building.Position.x, height * 0.5f, building.Position.y, out Vector3 bVp, out Quaternion bUp))
            {
                t.position = bVp;
                t.rotation = bUp * Quaternion.Euler(0f, rotDeg, 0f);
            }
            else
            {
                t.position = bVp;
                t.rotation = Quaternion.Euler(0f, rotDeg, 0f);
            }
            t.localScale = new Vector3(Mathf.Max(0.5f, size.x - 0.2f), height, Mathf.Max(0.5f, size.y - 0.2f));
            UpdateBuildingFoundationSkirt(t, size.x, size.y, rotDeg, gy, minY, maxY, height, ghost);
        }

        private const string FoundationSkirtName = "TerrainFoundationSkirt";
        private static Material _foundationSkirtMat;

        private static void UpdateBuildingFoundationSkirt(
            Transform buildingRoot,
            int footprintW,
            int footprintH,
            int rotationDeg,
            float centerGy,
            float minY,
            float maxY,
            float bodyHeight,
            bool isGhost)
        {
            Transform existing = buildingRoot.Find(FoundationSkirtName);
            float dropDepth = centerGy - minY;
            bool needSkirt = !isGhost && PlanetGroundSampler.IsActiveForObserved() && dropDepth > 0.06f;
            if (!needSkirt)
            {
                if (existing != null) existing.gameObject.SetActive(false);
                return;
            }

            if (existing == null)
            {
                GameObject skirt = GameObject.CreatePrimitive(PrimitiveType.Cube);
                skirt.name = FoundationSkirtName;
                GameLogic.View.UnityObjects.Release(skirt.GetComponent<Collider>());
                skirt.transform.SetParent(buildingRoot, false);
                if (_foundationSkirtMat == null)
                {
                    Shader lit = BinGames.Presentation.PresentationMaterials.FindShader(BinGames.Presentation.PresentationMaterialUse.Lit);
                    _foundationSkirtMat = new Material(lit != null ? lit : Shader.Find("Universal Render Pipeline/Lit"))
                    {
                        name = "PL_BuildingFoundationSkirt",
                        hideFlags = HideFlags.DontSave,
                        color = new Color(0.24f, 0.26f, 0.29f, 1f),
                    };
                }
                skirt.GetComponent<Renderer>().sharedMaterial = _foundationSkirtMat;
                existing = skirt.transform;
            }

            float extraBelow = dropDepth + 0.35f;
            float embedTop = Mathf.Min(0.18f, (maxY - centerGy) + 0.08f);
            float worldSkirtH = extraBelow + embedTop;
            // 父节点是非等比缩放的 Building_ Cube（高=bodyHeight），反缩放保证裙边尺寸精确贴合占地底面且不影响 ArtAnchor
            float invBodyH = Mathf.Max(0.01f, bodyHeight);
            existing.localPosition = new Vector3(0f, -0.5f + (embedTop - extraBelow) * 0.5f / invBodyH, 0f);
            existing.localRotation = Quaternion.identity;
            existing.localScale = new Vector3(1.01f, worldSkirtH / invBodyH, 1.01f);
            existing.gameObject.SetActive(true);
        }

        // ── 可视化（占位几何体）────────────────────────────────────────────

        private void BuildVisuals(CampaignState state)
        {
            _root = new GameObject("[HomeValley]");
            _root.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.zero); // FG15-SYS-02：根物体放在世界原点的画面位置（子物体用世界坐标作局部坐标）
            _buildingBadges.Clear();
            _buildingVisuals.Clear();
            _visualsRecordsRef = null;
            _lastGenV6Active = WorldPlanetView.GenV6Active;
            ClearVisualCaches();
            ArtViewFactory.OnArtDressed -= HandleArtDressed;
            ArtViewFactory.OnArtDressed += HandleArtDressed;
            GameLogic.View.Presentation.Building.PresentationBuildingHooks.Reset?.Invoke();

            foreach (BuildingRecord building in state.BuildingRecords.Where(b => b.RegionId == HomeValleyLayout.RegionId))
            {
                BuildBuildingVisual(building);
            }

            RegionRecord region = state.RegionRecords.First(r => r.RegionId == HomeValleyLayout.RegionId);
            if (!region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage1NodeId))
            {
                BuildWreckageVisual(HomeValleyLayout.Wreckage1);
            }
            if (!region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage2NodeId))
            {
                BuildWreckageVisual(HomeValleyLayout.Wreckage2);
            }

            // ER7-BEACON-01：解锁前（OBJ-09 未完成）仍是不可交互的"预留位"标记；解锁后且尚未建成时
            // 换成真正可点选建造的 BuildSite（同发电机2 同一套可视化+点击建造管线）。
            bool beaconBuilt = HomeValleyBeacon.Exists(state);
            if (!beaconBuilt)
            {
                if (HomeValleyBeacon.IsUnlocked(state))
                {
                    BuildBuildSiteVisual(HomeValleyLayout.BeaconSlot, HomeValleyLayout.BuildingTypeBeacon);
                }
                else
                {
                    BuildBeaconSlotVisual();
                }
            }
            BuildCombatTargetVisual();

            _objectiveMarker = WorldBadge.Create(_root.transform, "Badge_Objective", new Vector3(0f, ObjectiveMarkerHeight, 0f), 1.6f);
            RefreshObjectiveMarker(state);

            if (!state.BuildingRecords.Any(b => b.BuildingId == HomeValleyLayout.RegionId + ":" + HomeValleyLayout.BuildingTypeGenerator2))
            {
                BuildBuildSiteVisual(HomeValleyLayout.Generator2Site, HomeValleyLayout.BuildingTypeGenerator2);
            }

            foreach (GroundItemRecord item in state.GroundItems ?? Array.Empty<GroundItemRecord>())
            {
                if (item.RegionId == HomeValleyLayout.RegionId)
                {
                    BuildGroundItemVisual(item);
                }
            }
            _groundRef = state.GroundItems;

            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker == null || !MachineRegistry.TryGetRecord(marker.LogicId, out MachineRecord machine) || !machine.IsAlive)
                {
                    continue;
                }
                BuildMachineView(marker, machine);
            }
            if (_squadCtx != null)
            {
                _squadCtx.VisualRoot = _root;
            }
        }

        /// <summary>
        /// 家园画面对账（纯表现：建筑、残骸、建议建造位、地面物、靶子）。镜头在家园时每帧调用；暂停中规划的建筑也要立即显示。
        /// FG3-LOG-09（DEBT-FG0ARCH04-09；FGR-LOG-090 / FGR-SYS-042“热更层每帧开销与数量无关”）改为变化驱动 + 分帧轮询：
        /// - 建筑记录数组换了（新增 / 移除 / 搬迁都会换数组）或色盲配色切换 → 整份对账一次（补建、移除、全部重画）；
        /// - 模拟改了某座建筑的外观字段 → 经 <see cref="BuildingVisualFeed"/> 进变化集，这一帧只重画这些（O(变化数)）；
        /// - 施工中的现场每帧重画（虚影随进度长高；O(施工中的现场数)）；
        /// - 其余每帧轮询 home.visual_slice_buildings 座兜底（漏报的改动最迟 建筑数 ÷ 本值 帧内画出来）；外观签名没变的不写。
        /// - 地面物数组换了才对账（按 ID 缓存表现对象）；残骸 / 建议建造位 / 信标位每 30 帧与整份对账时核对一次（节点按名字缓存，不再逐帧 Find）。
        /// </summary>
        private void SyncWorldVisuals(CampaignState state)
        {
            if (_root == null)
            {
                return;
            }

            // FG8-LOOT-03（FG-GAP-104）：地上的数据包 / 黑匣子的地面外观（地面物——含阵亡 / 丢弃掉落的货——走下面已有的地面物外观）。版本变了才对账。
            _lootVisuals.Sync(state, HomeValleyLayout.RegionId, _root.transform, includeGround: false);
            _siteView.BeginFrame(state); // FG3-LOG-02：现场 → 施工单索引（工单数组或施工修订号变了才重建），下面逐座刷新虚影进度 O(1)。
            bool cvd = GameSettings.ColorblindSafeIconsEnabled;
            bool genV6 = WorldPlanetView.GenV6Active;
            bool genV6Flipped = genV6 != _lastGenV6Active;
            if (genV6Flipped)
            {
                _lastGenV6Active = genV6;
                RefreshAllStaticPlanetHeights(state);
            }
            bool recordsChanged = !ReferenceEquals(_visualsRecordsRef, state.BuildingRecords);
            if (recordsChanged || cvd != _visualCvd || genV6Flipped)
            {
                _visualCvd = cvd;
                FullBuildingPass(state, recordsChanged);
                BuildingVisualFeed.Clear();
                _anchorCheckCountdown = 0;
            }
            else
            {
                int refreshed = 0;
                if (BuildingVisualFeed.Count > 0)
                {
                    foreach (string id in BuildingVisualFeed.Pending)
                    {
                        if (_visualRecordById.TryGetValue(id, out BuildingRecord b))
                        {
                            RefreshBuildingVisual(b);
                            refreshed++;
                        }
                    }
                    BuildingVisualFeed.Clear();
                }
                foreach (string id in _siteView.ActiveSiteIds)
                {
                    if (_visualRecordById.TryGetValue(id, out BuildingRecord b))
                    {
                        RefreshBuildingVisual(b);
                        refreshed++;
                    }
                }
                BuildingRecord[] records = state.BuildingRecords;
                int n = records.Length;
                int slice = Math.Min(n, VisualSliceBuildings);
                for (int i = 0; i < slice; i++)
                {
                    _visualCursor = _visualCursor + 1 >= n ? 0 : _visualCursor + 1;
                    BuildingRecord b = records[_visualCursor];
                    if (b != null && b.RegionId == HomeValleyLayout.RegionId)
                    {
                        RefreshBuildingVisual(b);
                        refreshed++;
                    }
                }
                LastVisualRefreshCount = refreshed;
            }

            if (--_anchorCheckCountdown <= 0)
            {
                _anchorCheckCountdown = 30;
                SyncAnchorVisuals(state);
            }

            // FG0-ARCH-01：运行时新出现的机器（紧急救援、出厂、远征归来）改由 SyncSimEntities 在每个模拟步补上表现对象——
            // 机器位置记在表现对象上，属于模拟；放在画面对账里会让“有没有人在看家园”改变结果（FGR-BASE-021）。

            foreach (CombatTargetRecord target in state.CombatTargets ?? Array.Empty<CombatTargetRecord>())
            {
                if (target.RegionId == HomeValleyLayout.RegionId)
                {
                    RefreshCombatTargetVisual(target);
                }
            }

            if (!ReferenceEquals(_groundRef, state.GroundItems))
            {
                SyncGroundItemVisuals(state);
            }
        }

        private static int VisualSliceBuildings => Math.Max(8, GridContent.TuningInt("home.visual_slice_buildings"));

        /// <summary>整份对账：补建缺的、移除已消失的、全部重画（O(建筑数)，只在记录数组换了 / 配色切换时）。</summary>
        private void FullBuildingPass(CampaignState state, bool recordsChanged)
        {
            VisualFullPasses++;
            _visualsRecordsRef = state.BuildingRecords;
            if (recordsChanged)
            {
                _liveBuildingKeys.Clear();
                _visualRecordById.Clear();
                _visualBeaconExists = false;
            }
            int refreshed = 0;
            foreach (BuildingRecord building in state.BuildingRecords)
            {
                if (building == null || building.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                string key = KeyOf(building.BuildingId);
                if (recordsChanged)
                {
                    _liveBuildingKeys.Add(key);
                    _visualRecordById[building.BuildingId] = building;
                    _visualBeaconExists |= building.BuildingTypeId == HomeValleyLayout.BuildingTypeBeacon;
                }
                if (!_buildingVisuals.TryGetValue(key, out Transform go) || go == null)
                {
                    BuildBuildingVisual(building);
                    // 这一类的“建议建造位”已被真正的建筑取代（首座建成 / 规划就占用了这个本地键）。
                    if (building.BuildingId == HomeValleyLayout.RegionId + ":" + HomeValleyLayout.BuildingTypeGenerator2)
                    {
                        DestroyChild("BuildSite_" + HomeValleyLayout.Generator2Site.Id);
                    }
                    else if (building.BuildingTypeId == HomeValleyLayout.BuildingTypeBeacon)
                    {
                        DestroyChild("BuildSite_" + HomeValleyLayout.BeaconSlot.Id);
                    }
                }
                else
                {
                    RefreshBuildingVisual(building);
                }
                refreshed++;
            }
            LastVisualRefreshCount = refreshed;
            // FG0-ARCH-04：拆除完成 / 取消规划后建筑记录消失，占位方块与状态标记一并移除（此前拆掉的建筑会一直留在画面上）。
            // 只在记录数组被替换时扫描（记录的增删都会换数组；旋转 / 状态变化是原地改字段，由变化集与轮询处理）。
            if (recordsChanged)
            {
                _goneBuildingKeys.Clear();
                foreach (KeyValuePair<string, Transform> kv in _buildingVisuals)
                {
                    if (!_liveBuildingKeys.Contains(kv.Key))
                    {
                        _goneBuildingKeys.Add(kv.Key);
                    }
                }
                foreach (string gone in _goneBuildingKeys)
                {
                    if (_buildingVisuals.TryGetValue(gone, out Transform t) && t != null)
                    {
                        GameLogic.View.Presentation.Building.PresentationBuildingHooks.Removed?.Invoke(gone, t.position);
                        GameLogic.View.UnityObjects.Release(t.gameObject);
                    }
                    _buildingVisuals.Remove(gone);
                    _buildingRenderers.Remove(gone);
                    _buildingVisualSig.Remove(gone);
                    _dressedMegaContentId.Remove(gone);
                    if (_buildingBadges.TryGetValue(gone, out WorldBadge badge) && badge != null)
                    {
                        GameLogic.View.UnityObjects.Release(badge.gameObject);
                    }
                    _buildingBadges.Remove(gone);
                }
                // 取消了规划、类型又回到 0 座时，Demo 的建议建造位重新出现。
                if (!_visualRecordById.ContainsKey(HomeValleyLayout.RegionId + ":" + HomeValleyLayout.BuildingTypeGenerator2)
                    && !HasNamed("BuildSite_" + HomeValleyLayout.Generator2Site.Id))
                {
                    BuildBuildSiteVisual(HomeValleyLayout.Generator2Site, HomeValleyLayout.BuildingTypeGenerator2);
                }
            }
        }

        /// <summary>残骸拆完、信标解锁 / 建成 / 取消：每 30 帧与整份对账后核对一次（O(区域数)，节点按名字缓存）。</summary>
        private void SyncAnchorVisuals(CampaignState state)
        {
            // ER7-BEACON-01：OBJ-09 可能在玩家已经站在归还谷地期间完成（远征回城撤离那一刻）——
            // BuildVisuals 的"锁定预留位 vs 可点选建造位"判断只在 Enter 时跑一次，这里补一次对账，
            // 把还没来得及切换的锁定预留位换成真正可建造的 BuildSite。
            if (!_visualBeaconExists && HomeValleyBeacon.IsUnlocked(state))
            {
                if (HasNamed("BeaconSlot_Reserved"))
                {
                    DestroyChild("BeaconSlot_Reserved");
                    BuildBuildSiteVisual(HomeValleyLayout.BeaconSlot, HomeValleyLayout.BuildingTypeBeacon);
                }
                else if (!HasNamed("BuildSite_" + HomeValleyLayout.BeaconSlot.Id))
                {
                    BuildBuildSiteVisual(HomeValleyLayout.BeaconSlot, HomeValleyLayout.BuildingTypeBeacon); // 取消了信标规划后建造位回来。
                }
            }

            RegionRecord[] regions = state.RegionRecords ?? Array.Empty<RegionRecord>();
            for (int i = 0; i < regions.Length; i++)
            {
                RegionRecord region = regions[i];
                if (region == null || region.RegionId != HomeValleyLayout.RegionId || region.DestroyedNodeIds == null)
                {
                    continue;
                }
                if (region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage1NodeId))
                {
                    DestroyChild("Wreckage_" + HomeValleyLayout.Wreckage1NodeId);
                }
                if (region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage2NodeId))
                {
                    DestroyChild("Wreckage_" + HomeValleyLayout.Wreckage2NodeId);
                }
            }
        }

        /// <summary>地面物对账：只在地面物数组换了时（生成 / 搬走都会换数组）做，按 ID 缓存表现对象。</summary>
        private void SyncGroundItemVisuals(CampaignState state)
        {
            _groundRef = state.GroundItems;
            _liveGroundIds.Clear();
            foreach (GroundItemRecord item in state.GroundItems ?? Array.Empty<GroundItemRecord>())
            {
                if (item == null || item.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                _liveGroundIds.Add(item.GroundItemId);
                if (!_groundVisuals.TryGetValue(item.GroundItemId, out Transform t) || t == null)
                {
                    BuildGroundItemVisual(item);
                }
            }
            _goneGroundIds.Clear();
            foreach (KeyValuePair<string, Transform> kv in _groundVisuals)
            {
                if (!_liveGroundIds.Contains(kv.Key))
                {
                    _goneGroundIds.Add(kv.Key);
                }
            }
            foreach (string gone in _goneGroundIds)
            {
                if (_groundVisuals.TryGetValue(gone, out Transform t) && t != null)
                {
                    GameLogic.View.UnityObjects.Release(t.gameObject);
                }
                _groundVisuals.Remove(gone);
            }
        }

        private bool HasNamed(string childName) => _namedVisuals.TryGetValue(childName, out Transform t) && t != null;

        private void RememberNamed(GameObject go)
        {
            if (go != null)
            {
                _namedVisuals[go.name] = go.transform;
            }
        }

        /// <summary>移除一个按名字登记的固定表现对象（残骸、建议建造位、信标位）。只按缓存查，不再线性扫根节点下的全部子节点。</summary>
        private void DestroyChild(string childName)
        {
            if (!_namedVisuals.TryGetValue(childName, out Transform child))
            {
                return;
            }
            _namedVisuals.Remove(childName);
            if (child != null)
            {
                PresentationArt.Undress(child.gameObject);
                GameLogic.View.UnityObjects.Release(child.gameObject);
            }
        }

        private void BuildBuildingVisual(BuildingRecord building)
        {
            string key = LocalKey(building.BuildingId);
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "Building_" + key;
            go.transform.SetParent(_root.transform, false);
            _buildingVisuals[key] = go.transform;
            PlaceBuildingTransform(go.transform, building);
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(ColorForBuilding(building));
            _buildingRenderers[key] = renderer;
            _buildingVisualSig.Remove(key);
            VisualWrites++;

            // ER8-CONTENT-01 AC-ACC-002：状态标记挂在区域根节点、悬在建筑正上方（建筑立方体是非等比缩放，
            // 挂在它下面会把贴图拉斜）。没有碰撞体，不影响点选建筑的射线。
            float bgy = PlanetGroundSampler.SampleY(building.Position.x, building.Position.y);
            WorldBadge badge = WorldBadge.Create(_root.transform, "Badge_" + key,
                new Vector3(building.Position.x, bgy + 2.9f, building.Position.y), 1.3f);
            _buildingBadges[key] = badge;
            badge.SetIcon(StateIconFor(building));
            // FG3-LOG-09：建好就按当前状态（虚影进度、施工标记）重画一次并记下外观签名——之后状态不变的轮询一次都不写。
            _visualRecordById[building.BuildingId] = building;
            if (Endgame.MegastructureService.IsSite(building.BuildingTypeId))
            {
                _dressedMegaContentId[key] = PresentationArt.ResolveBuildingContentId(building, CampaignSession.Current);
            }
            RefreshBuildingVisual(building);
            PresentationArt.DressBuilding(go, building);
            GameLogic.View.Presentation.Building.PresentationBuildingHooks.Placed?.Invoke(building, go);
        }

        private void HandleArtDressed(GameObject hitbox, string kind, string contentId, ArtInstanceHandle handle)
        {
            if (hitbox == null || !PresentationArt.IsEnabled || !string.Equals(kind, "building", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            string key = hitbox.name.StartsWith("Building_", StringComparison.Ordinal)
                ? hitbox.name.Substring("Building_".Length)
                : null;
            if (string.IsNullOrEmpty(key))
            {
                return;
            }
            string buildingId = HomeValleyLayout.RegionId + ":" + key;
            if ((!_visualRecordById.TryGetValue(buildingId, out BuildingRecord building) || building == null)
                && (!_visualRecordById.TryGetValue(key, out building) || building == null))
            {
                return;
            }
            bool ghost = IsPlannedGhost(building);
            float fraction = ghost ? _siteView.FractionOf(CampaignSession.Current, building.BuildingId) : 0f;
            PlaceBuildingTransform(hitbox.transform, building, fraction);
            ArtViewFactory.RefreshAnchorLayout(hitbox);
            SyncBuildingBoxCollider(hitbox, building);
            GameLogic.View.Presentation.Building.BuildingArtStateHelper.ApplyBuildingState(
                hitbox,
                building,
                ghost,
                fraction,
                HomeValleyLayout.PowerProfile.ContainsKey(building.BuildingTypeId));
        }

        private static void SyncBuildingBoxCollider(GameObject hitbox, BuildingRecord building)
        {
            if (hitbox == null || building == null) return;
            BoxCollider box = hitbox.GetComponent<BoxCollider>();
            if (box == null) return;
            Transform anchor = hitbox.transform.Find(ArtViewFactory.AnchorName);
            if (anchor == null) return;

            Renderer[] renderers = anchor.GetComponentsInChildren<Renderer>(true);
            float maxLocalY = 0.5f;
            bool found = false;
            Transform rootT = hitbox.transform;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                string rn = r.name;
                if (rn.IndexOf("Shadow", StringComparison.OrdinalIgnoreCase) >= 0
                    || rn.IndexOf("Decal", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                Bounds b = r.bounds;
                Vector3 c = b.center;
                Vector3 e = b.extents;
                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 lp = rootT.InverseTransformPoint(new Vector3(c.x + sx * e.x, c.y + sy * e.y, c.z + sz * e.z));
                            if (lp.y > maxLocalY) maxLocalY = lp.y;
                            found = true;
                        }
                    }
                }
            }
            if (!found) return;
            // 保留 X/Z 为标准 1.0 占地尺寸，仅按真模实际高度向上扩展 BoxCollider（绝不缩放 ArtAnchor）
            float minLocalY = -0.5f;
            float sizeY = Mathf.Clamp(maxLocalY - minLocalY, 1.0f, 30.0f);
            box.center = new Vector3(0f, minLocalY + sizeY * 0.5f, 0f);
            box.size = new Vector3(1f, sizeY, 1f);
        }

        /// <summary>建筑状态 → 悬浮标记（外形区分：损坏✕圆 / 欠电闪电三角 / 出口堵塞横杠八边形 /
        /// 断电电源符号圆）；正常运转不显示。电源类建筑（发电机）不参与用电，不标“断电”。</summary>
        public static string StateIconFor(BuildingRecord building)
        {
            string icon = FunctionalIconFor(building);
            // FG4-ECO-05（FGR-ECO-010 不只靠颜色）：升级中（七边形箭头）优先于“正常”；功能上没有别的标记、但耐久没满时挂“受损”（直角方形裂缝）。
            if (building.ConstructionState == BuildingConstructionState.Operational || building.ConstructionState == BuildingConstructionState.Disabled)
            {
                CampaignState st = CampaignSession.Current;
                if (st != null && building.BuildingId != null && HomeGridService.FindRelocationGhost(st, building.BuildingId) is BuildingRecord g && HomeGridService.IsUpgradeGhost(g))
                {
                    return ContentIcons.StateUpgrading;
                }
                if (icon == null && Economy.BuildingOps.IsWorn(building))
                {
                    return ContentIcons.StateWorn;
                }
            }
            return icon;
        }

        private static string FunctionalIconFor(BuildingRecord building)
        {
            if (building.ConstructionState == BuildingConstructionState.Damaged)
            {
                return ContentIcons.StateDamaged;
            }
            bool consumer = HomeValleyLayout.PowerProfile.ContainsKey(building.BuildingTypeId);
            if (building.ConstructionState == BuildingConstructionState.Disabled)
            {
                return ContentIcons.StateDisabled; // FG4-ECO-05：禁用有自己的形状（五边形横杠），不再借用“断电”。
            }
            if (building.ConstructionState != BuildingConstructionState.Operational)
            {
                return null;
            }
            if (IsSupplyBuilding(building))
            {
                // FG4-ECO-04 修复轮（P2，B05 不只靠颜色）：发电建筑按发电状态挂标记——燃油发电机走生产状态（没油 = 缺料、不缺电 = 待机、未接入 = 堵塞），
                // 太阳能 / 发电机此刻发不出电（夜晚、受环境影响为 0）= 待机。
                string prod = ProductionIconFor(building);
                return prod ?? (IsSupplying(building) ? null : ContentIcons.StateIdle);
            }
            switch (building.PowerState)
            {
                case BuildingPowerState.Brownout:
                    return ContentIcons.StateBrownout;
                case BuildingPowerState.OutputBlocked:
                    return ContentIcons.StateBlocked;
                case BuildingPowerState.Powered:
                    // FG4-ECO-02（FGR-ECO-010 不只靠颜色）：有电的生产建筑按生产状态挂形状标记（输出堵塞八边形横杠 / 缺料圆角方框 / 待机六边形暂停）。
                    return ProductionIconFor(building);
                default:
                    return consumer ? ContentIcons.StateUnpowered : null;
            }
        }

        private static string ProductionIconFor(BuildingRecord building)
        {
            if (!Economy.ProductionService.TryGet(building.BuildingId, out Economy.ProductionService.Producer p))
            {
                return null;
            }
            switch (p.State)
            {
                case Economy.ProdState.OutputBlocked:
                    return ContentIcons.StateBlocked;
                case Economy.ProdState.MissingInput:
                case Economy.ProdState.MissingFluid:
                case Economy.ProdState.NoResource:
                    return ContentIcons.StateStarved;
                case Economy.ProdState.Idle:
                    return ContentIcons.StateIdle;
                default:
                    return null;
            }
        }

        private void BuildWreckageVisual(HomeValleyLayout.Anchor wreckage)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "Wreckage_" + wreckage.Id;
            go.transform.SetParent(_root.transform, false);
            RememberNamed(go);
            PlaceVisualOnPlanet(go.transform, wreckage.Position.x, 0.5f, wreckage.Position.y);
            go.transform.localScale = new Vector3(2.5f, 0.5f, 2.5f);
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(new Color(0.45f, 0.35f, 0.25f));
            // env_prop_wreck_vehicle_base 原始尺寸 1.60m × 0.62m，均匀放大至 ~3.28m × 1.27m 以匹配 2.5m 残骸占地与战车比例，赋予两处残骸自然斜停偏航
            float yawDeg = string.Equals(wreckage.Id, HomeValleyLayout.Wreckage1NodeId, StringComparison.Ordinal) ? 34f : -48f;
            PresentationArt.DressProp(go, "wreckage_home", ArtAnchorLayout.PropCylinder, 2.05f, yawDeg);
        }

        /// <summary>ER3-WRK-01 Build：尚未建成的建造位占位（半透明，与 <see cref="BuildBeaconSlotVisual"/>
        /// 同一手法），可点选发起 <see cref="HomeValleyWorkOrders.TryCreateBuild"/>。</summary>
        private void BuildBuildSiteVisual(HomeValleyLayout.Anchor site, string typeId)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "BuildSite_" + site.Id;
            go.transform.SetParent(_root.transform, false);
            RememberNamed(go);
            PlaceVisualOnPlanet(go.transform, site.Position.x, 0.1f, site.Position.y);
            Vector2Int size = GridContent.TryGetBuilding(typeId, out GameConfig.fg.BuildingGrid g) ? new Vector2Int(g.FootprintW, g.FootprintH) : new Vector2Int(3, 3);
            go.transform.localScale = new Vector3(size.x, 0.2f, size.y);
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(new Color(0.3f, 0.6f, 0.9f, 0.4f));
            PresentationArt.DressBuildSite(go, size.x, size.y);
        }

        /// <summary>ER3-WRK-01 Haul：地面待搬运物品的可视化，可点选发起
        /// <see cref="HomeValleyWorkOrders.TryCreateHaul"/>。</summary>
        private void BuildGroundItemVisual(GroundItemRecord item)
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "GroundItem_" + item.GroundItemId;
            go.transform.SetParent(_root.transform, false);
            _groundVisuals[item.GroundItemId] = go.transform;
            PlaceVisualOnPlanet(go.transform, item.Position.x, 0.35f, item.Position.y);
            go.transform.localScale = new Vector3(0.9f, 0.7f, 0.9f);
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(new Color(0.85f, 0.75f, 0.35f));
            PresentationArt.DressItem(go, item.ResourceType);
        }

        /// <summary>ER4-PRIM-05：低威胁残骸靶占位可视化（同 <see cref="BuildWreckageVisual"/> 手法，
        /// 独立颜色区分"可命中的靶"与"可拆解的残骸"两个不同概念）。<see cref="SyncWorldVisuals"/>
        /// 每帧按 HP 比例刷新颜色，是本 Story"占位 VFX"承诺的最小落地（真正的命中/聚焦差异证据仍是
        /// <see cref="HomeValleyCombatTargets.HitResult"/> 事件与日志，颜色只是补充反馈，不是唯一证据，
        /// 符合 `.claude/rules/projecta-spec-completeness.md` 第4条"占位VFX不能单独标Done"的字面要求
        /// ——这里 VFX 只是辅助，主证据在事件数据）。</summary>
        private void BuildCombatTargetVisual()
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "CombatTarget_" + HomeValleyCombatTargets.LowThreatTargetId;
            go.transform.SetParent(_root.transform, false);
            RememberNamed(go);
            Vector2 pos = HomeValleyLayout.LowThreatTargetPosition;
            PlaceVisualOnPlanet(go.transform, pos.x, 0.6f, pos.y);
            go.transform.localScale = new Vector3(1.6f, 0.6f, 1.6f);
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(new Color(0.8f, 0.2f, 0.2f));
            PresentationArt.DressProp(go, "combat_target_home", ArtAnchorLayout.PropCylinder);
        }

        /// <summary>目标 HP 比例→颜色：满血深红（危险靶标配色，与"可拆解残骸"的棕色区分），
        /// 打空后变灰（再生冷却中），复位后重新变红。</summary>
        private void RefreshCombatTargetVisual(CombatTargetRecord target)
        {
            if (_root == null)
            {
                return;
            }
            // FG3-LOG-09：按名字缓存取（不再逐帧 Find 线性扫根节点下的全部子节点）。
            _namedVisuals.TryGetValue("CombatTarget_" + target.TargetId, out Transform go);
            Renderer renderer = go != null ? go.GetComponent<Renderer>() : null;
            if (renderer == null)
            {
                return;
            }
            float fraction = target.MaxHealth > 0f ? Mathf.Clamp01(target.Health / target.MaxHealth) : 0f;
            renderer.sharedMaterial = ViewMaterials.Standard(target.Health <= 0f
                ? new Color(0.4f, 0.4f, 0.4f)
                : Color.Lerp(new Color(0.55f, 0.1f, 0.1f), new Color(0.9f, 0.25f, 0.2f), fraction));
        }

        private void BuildBeaconSlotVisual()
        {
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "BeaconSlot_Reserved";
            go.transform.SetParent(_root.transform, false);
            RememberNamed(go);
            PlaceVisualOnPlanet(go.transform, HomeValleyLayout.BeaconSlot.Position.x, 0.05f, HomeValleyLayout.BeaconSlot.Position.y);
            go.transform.localScale = new Vector3(HomeValleyLayout.BeaconSlot.ClearanceRadius * 2f, 0.1f,
                HomeValleyLayout.BeaconSlot.ClearanceRadius * 2f);
            GameLogic.View.UnityObjects.Release(go.GetComponent<Collider>());
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(new Color(0.3f, 0.5f, 0.8f, 0.4f));
            // 接入 art_content_map.json 已登记的正式重钢信标预留基座 env_beacon_pad（env_prop_slab_steel_base）
            PresentationArt.DressProp(go, "env_beacon_pad", ArtAnchorLayout.PropCylinder, 2.25f);
        }

        /// <summary>一台家园机器进内核并建立逻辑句柄；被观察时同时建表现对象。</summary>
        private HomeValleyMachineMarker CreateMachineHandle(MachineRecord machine)
        {
            if (_combat == null || machine == null)
            {
                return null;
            }
            HomeValleyMachineMarker existing = FindMarker(machine.LogicId);
            if (existing != null)
            {
                return existing;
            }
            HomeValleyMachineMarker marker = _combat.SpawnMachine(CampaignSession.Current, machine, machine.WorldPosition, autoEngage: true);
            if (marker == null)
            {
                return null;
            }
            _machineMarkers.Add(marker);
            if (_root != null)
            {
                BuildMachineView(marker, machine);
            }
            return marker;
        }

        private void BuildMachineView(HomeValleyMachineMarker marker, MachineRecord machine)
        {
            Vector2 at = marker.Position;
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "Machine_" + machine.ChassisId;
            go.transform.SetParent(_root.transform, false);
            PlaceVisualOnPlanet(go.transform, at.x, 1f, at.y);
            go.transform.localScale = new Vector3(1f, 1f, 1f);
            Renderer renderer = go.GetComponent<Renderer>();
            Color baseColor = new Color(0.7f, 0.75f, 0.8f);
            renderer.sharedMaterial = ViewMaterials.Standard(baseColor);
            // AC-THEME-002：按底盘拼车辆剪影（胶囊只留作命中盒），与静默/铸造敌人在灰度下也能分清。
            PlaceholderSilhouette.ApplyMachine(go, renderer, machine.ChassisId);
            PresentationArt.DressMachine(go, machine);

            MachineView view = go.AddComponent<MachineView>();
            view.Initialize(renderer, baseColor);
            marker.AttachView(view);
            _combat?.BindView(marker.UnitId, go.transform, 1f);
        }

        /// <summary>FG0-ARCH-03：进场 / 读档时建立家园的战斗内核（机器、训练靶；突袭者与炮塔随存档快照恢复）。</summary>
        private void OpenCombat(CampaignState state, bool resume)
        {
            _combatRules = new HomeValleyCombatRules { IsDirectControlled = IsMachineDirectControlled };
            _combat = CombatSites.Open(SiteId, state, resume, _combatRules, out _);
            _combat.Squad = SquadCommands;
            var obstacles = new List<(Vector2 Position, float Radius)>();
            foreach (HomeValleyLayout.Anchor anchor in HomeValleyLayout.AllAnchors())
            {
                obstacles.Add((anchor.Position, anchor.ClearanceRadius));
            }
            _combat.SetObstacles(CombatDemoContent.Obstacles(obstacles));
            _staticBlockersSig = int.MinValue;
            // 进场/读档恢复初始化使用 asChange=false，防止误置位 Kernel.Changed 失效刚恢复的路线
            SyncStaticBlockers(state, asChange: false);
            if (_combat != null && Grid.HomeGridService.BoundMap(state)?.TerrainSource is Terrain.TerrainV6GridSource v6OpenSource)
            {
                Terrain.TerrainV6ObstacleBridge.SyncActiveUnitObstacles(_combat, v6OpenSource);
            }
            _machineMarkers.Clear();
            _rosterSynced = int.MinValue; // 新内核：第一步做一次完整对账。
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m != null && m.IsAlive && m.RegionId == HomeValleyLayout.RegionId)
                {
                    HomeValleyMachineMarker marker = _combat.SpawnMachine(state, m, m.WorldPosition, autoEngage: true);
                    if (marker != null)
                    {
                        _machineMarkers.Add(marker);
                        _combat.SetMachineInFactory(m.LogicId, m.IsInFactory); // 读档恢复的单位按记录对齐“厂内”标志（O(1)）。
                    }
                }
            }
            foreach (int stale in _combat.MachinesNotIn(id => MachineRegistry.TryGetRecord(id, out MachineRecord r) && r.IsAlive && r.RegionId == HomeValleyLayout.RegionId))
            {
                _combat.RemoveMachine(stale, export: false);
            }
            LastResumedWorkArrivals = ResumeWorkArrivals(state, _machineMarkers);
            int dummy = HomeValleyCombatTargets.EnsureDummyUnit(_combat, state);
            _combat.SetEngage(dummy, HomeValleyCombatTargets.EngageRange, AiEngageIntervalSeconds);
            HomeValleyCombatTargets.SyncDummy(_combat, state);
            _combat.RefreshAllMachineWeapons(state);
            // FG6-DEF-01 审查修复（P2）：炮塔的接入态不进内核快照——在第一步之前补回（读档接着跑与不存档一路跑一致）。
            Defense.TurretService.RestoreAfterLoad(state, _combat);
            Defense.DefenseService.RestoreAfterLoad(state, _combat); // FG6-DEF-02：防御结构单位的阵亡事件交给防御服务（单位与护盾随快照恢复）
            Defense.SiegeService.RestoreAfterLoad(state, _combat); // FG6-DEF-05：按存档重设攻城剧场 / 职能表 / 集结点（内核快照不存这些配置），第一步之前
            Env.DecoyTerminalService.RestoreAfterLoad(state, _combat); // FG12-EVT-05：进行中的诱饵伏击（内核重建、伏击组不在了按剩余台数补回）
            Env.FactionClashService.RestoreAfterLoad(state, _combat); // FG-GAP-272：进行中的阵营交战（内核重建时按剩余台数补回两阵营实体）
            Env.EmNoiseService.RestoreAfterLoad(state, _combat); // FG9-FAC-01：静默领地的噪声发射器（没被摧毁的补上，已摧毁的移除）
            Env.SlagHeatService.RestoreAfterLoad(state, _combat); // FG9-FAC-02：铸造领地的熔渣热区（区内散热 -30%，派生量不进快照）与子母雷上限
            Env.HeatRadiationService.RestoreAfterLoad(state, _combat); // FG11-FAC-01：超频的高温辐射（热量上限 -25%、散热 -20%，派生量不进快照）
            Env.CoolingTowerService.RestoreAfterLoad(state, _combat); // FG11-REG-01：热寂数据城的冷却塔遗址（运转中的补上、已摧毁的移除；塔圈内热量上限恢复）
            Env.AcidMarshService.RestoreAfterLoad(state, _combat); // FG10-FAC-01：澄净的酸沼带与领地酸沼（每秒 2% 耐久，派生量不进快照）
        }

        private readonly List<float4> _staticBlockersScratch = new List<float4>(64);
        private readonly List<float3> _worldStaticCirclesScratch = new List<float3>(64);
        private readonly List<WorldGen.WorldFeature> _staticFeatureScratch = new List<WorldGen.WorldFeature>(32);
        private readonly HashSet<string> _staticFeatureSeen = new HashSet<string>(StringComparer.Ordinal);
        private int _staticBlockersSig = int.MinValue;
        private BuildingRecord[] _staticBlockersRecordsRef;
        private OutpostRecord[] _staticOutpostsRef;
        private WorldGen.WorldPlan _staticPlanRef;
        private int _staticExploredRev = int.MinValue;
        private readonly List<float3> _cachedExploredFeatureCircles = new List<float3>(32);
        private static readonly List<float3> _externalWorldMarkers = new List<float3>(32);
        private static int _externalWorldMarkersRevision;

        /// <summary>清空外部地表标记静态缓存（Exit / 世界卸载 / 切存档时调用，防止跨局泄漏）。</summary>
        public static void ClearExternalWorldMarkers()
        {
            _externalWorldMarkers.Clear();
            _externalWorldMarkersRevision = 0;
        }

        /// <summary>
        /// 供扩展调用导出额外非格网静态建筑/标记，自动同步进家园 StaticBlockers 与 NavService.SyncWorldStaticCircles。按版本号脏刷新。
        /// </summary>
        public static void SetExternalWorldMarkers(IReadOnlyList<float3> markers, int revision)
        {
            if (revision == _externalWorldMarkersRevision && markers != null && _externalWorldMarkers.Count == markers.Count)
            {
                return;
            }
            _externalWorldMarkersRevision = revision;
            _externalWorldMarkers.Clear();
            if (markers == null) return;
            for (int i = 0; i < markers.Count; i++)
            {
                if (markers[i].z > 0.01f)
                {
                    _externalWorldMarkers.Add(markers[i]);
                }
            }
        }

        private void SyncStaticBlockers(CampaignState state, bool asChange = true)
        {
            if (_combat == null || state == null) return;
            BuildingRecord[] records = state.BuildingRecords;
            OutpostRecord[] outposts = state.Raids?.Outposts;
            WorldGen.WorldPlan plan = WorldGen.WorldGenService.PlanFor(state);
            Grid.HomeGridMap map = Grid.HomeGridService.BoundMap(state);
            int exploredRev = map != null ? map.ExploredRevision : -1;
            RegionRecord region = state.RegionRecords?.FirstOrDefault(r => r.RegionId == HomeValleyLayout.RegionId);
            int destroyedNodes = region?.DestroyedNodeIds != null ? region.DestroyedNodeIds.Length : 0;

            int aliveOutposts = 0;
            if (outposts != null)
            {
                for (int i = 0; i < outposts.Length; i++)
                {
                    if (outposts[i] != null && !outposts[i].Destroyed) aliveOutposts++;
                }
            }

            int sig = destroyedNodes * 397;
            sig = unchecked(sig * 31 + Env.CoolingTowerService.Revision);
            sig = unchecked(sig * 31 + Env.EmNoiseService.Revision);
            sig = unchecked(sig * 31 + aliveOutposts);
            sig = unchecked(sig * 31 + exploredRev);
            sig = unchecked(sig * 31 + _externalWorldMarkersRevision);
            if (records != null)
            {
                for (int i = 0; i < records.Length; i++)
                {
                    BuildingRecord b = records[i];
                    if (b == null || b.RegionId != HomeValleyLayout.RegionId) continue;
                    sig = unchecked(((sig * 31 + (int)b.ConstructionState) * 31 + (int)b.Rotation) * 31 + b.GridX * 17 + b.GridY * 13);
                }
            }
            if (ReferenceEquals(records, _staticBlockersRecordsRef)
                && ReferenceEquals(outposts, _staticOutpostsRef)
                && ReferenceEquals(plan, _staticPlanRef)
                && sig == _staticBlockersSig)
            {
                return;
            }
            _staticBlockersRecordsRef = records;
            _staticOutpostsRef = outposts;
            _staticPlanRef = plan;
            _staticBlockersSig = sig;
            _staticBlockersScratch.Clear();
            _worldStaticCirclesScratch.Clear();

            // 1) 全部已建成普通建筑/屏障/炮塔（精确轴对齐包围盒，双保险防止任何情况下穿建筑或半身插墙）
            //    保留 IsPlannedGhost 原有跳过行为，不误伤施工逻辑
            if (records != null)
            {
                for (int i = 0; i < records.Length; i++)
                {
                    BuildingRecord b = records[i];
                    if (b == null || b.RegionId != HomeValleyLayout.RegionId) continue;
                    if (IsPlannedGhost(b) || Defense.DefenseService.IsRuin(b)) continue;
                    // 闸门对己方放行，不写入无差别静态 AABB 阻挡（仍由 NavGrid 按敌我位阻挡敌方）
                    if (Defense.DefenseCatalog.KindOf(b.BuildingTypeId) == Defense.DefenseKind.Gate) continue;
                    Vector2Int sz = GridContent.TryGetBuilding(b.BuildingTypeId, out GameConfig.fg.BuildingGrid g)
                        ? new Vector2Int(g.FootprintW, g.FootprintH)
                        : new Vector2Int(3, 3);
                    int rotDeg = GridMath.NormalizeRotation(b.Rotation);
                    Vector2Int rotSz = GridMath.RotatedSize(sz.x, sz.y, rotDeg);
                    float hx = Mathf.Max(0.25f, rotSz.x * 0.5f - 0.05f);
                    float hz = Mathf.Max(0.25f, rotSz.y * 0.5f - 0.05f);
                    _staticBlockersScratch.Add(new float4(b.Position.x, b.Position.y, hx, hz));
                }
            }

            void AddStaticCircle(float x, float z, float r)
            {
                if (r <= 0.01f) return;
                _staticBlockersScratch.Add(new float4(x, z, r, 0f));
                _worldStaticCirclesScratch.Add(new float3(x, z, r));
            }

            // 2) 未拆毁残骸与训练靶（同步写入物理硬阻挡与寻路静态圆层）
            bool w1Dead = region?.DestroyedNodeIds != null && region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage1NodeId);
            bool w2Dead = region?.DestroyedNodeIds != null && region.DestroyedNodeIds.Contains(HomeValleyLayout.Wreckage2NodeId);
            if (!w1Dead)
            {
                Vector2 p = HomeValleyLayout.Wreckage1.Position;
                AddStaticCircle(p.x, p.y, 1.25f);
            }
            if (!w2Dead)
            {
                Vector2 p = HomeValleyLayout.Wreckage2.Position;
                AddStaticCircle(p.x, p.y, 1.25f);
            }
            Vector2 tp = HomeValleyLayout.LowThreatTargetPosition;
            AddStaticCircle(tp.x, tp.y, 0.8f);

            // 3) 运转中的冷却塔遗址（r=2.5m）
            IReadOnlyList<Env.CoolingTowerService.Tower> towers = Env.CoolingTowerService.Towers(state);
            float towerR = Env.CoolingTowerService.UnitRadius;
            for (int i = 0; i < towers.Count; i++)
            {
                Env.CoolingTowerService.Tower tw = towers[i];
                if (Env.CoolingTowerService.IsDestroyed(state, tw.Id)) continue;
                AddStaticCircle(tw.X, tw.Y, towerR);
            }

            // 4) 存活的电磁噪声发射器（r=1.2m）
            IReadOnlyList<WorldGen.PlannedHazardZone> noiseZones = Env.EmNoiseService.Zones(state);
            for (int i = 0; i < noiseZones.Count; i++)
            {
                WorldGen.PlannedHazardZone nz = noiseZones[i];
                string zid = Env.EmNoiseService.ZoneId(nz);
                if (Env.EmNoiseService.IsDestroyed(state, zid)) continue;
                AddStaticCircle(nz.CenterX, nz.CenterY, 1.2f);
            }

            // 5) 纯模拟状态驱动的存活据点 / 侦察巢（r=2.0m，彻底独立于相机视野，符合 FGR-BASE-021）
            if (outposts != null)
            {
                for (int i = 0; i < outposts.Length; i++)
                {
                    OutpostRecord o = outposts[i];
                    if (o == null || o.Destroyed) continue;
                    AddStaticCircle(o.CellX, o.CellY, 2.0f);
                }
            }

            // 6) 纯模拟状态驱动的非预留手工锚点：
            //    室内入口仅阻挡两侧门柱（entry ± side * 2.2f, r=0.7f），保持正中心门洞 100% 畅通可进！
            if (plan != null && plan.Anchors != null)
            {
                foreach (WorldGen.PlannedAnchor a in plan.Anchors)
                {
                    if (a == null || a.IsReserve) continue;
                    if (a.IsIndoorEntrance)
                    {
                        Vector2 entry = WorldGen.TerritoryAnchorChecks.EntryOf(state, a);
                        float rad = a.ForwardDeg * Mathf.Deg2Rad;
                        var side = new Vector2(Mathf.Sin(rad), -Mathf.Cos(rad));
                        Vector2 pLeft = entry - side * 2.2f;
                        Vector2 pRight = entry + side * 2.2f;
                        AddStaticCircle(pLeft.x, pLeft.y, 0.7f);
                        AddStaticCircle(pRight.x, pRight.y, 0.7f);
                    }
                    if (a.Points == null) continue;
                    foreach (WorldGen.PlannedAnchorPoint p in a.Points)
                    {
                        if (p == null || p.Kind == "entry") continue;
                        float r = p.Kind == "core" ? 2.8f
                            : (p.Kind == "gate" ? 2.2f
                            : (p.Kind == "node" || p.Kind == "terminal" ? 1.1f : 2.4f));
                        AddStaticCircle(p.X, p.Y, r);
                    }
                }
            }

            // 7) 纯模拟状态驱动的全部已探索遗迹 / 缓存 / 终端（仅按 ExploredRevision 脏重算，彻底解耦相机窗）
            if (map != null && exploredRev != _staticExploredRev)
            {
                _staticExploredRev = exploredRev;
                _cachedExploredFeatureCircles.Clear();
                _staticFeatureSeen.Clear();
                ExploredAreaRecord[] areas = map.ExploredAreas;
                if (areas != null && WorldGen.WorldGenService.ContextFor(state) != null)
                {
                    for (int ai = 0; ai < areas.Length; ai++)
                    {
                        ExploredAreaRecord area = areas[ai];
                        if (area == null || area.Radius <= 0) continue;
                        _staticFeatureScratch.Clear();
                        WorldGen.WorldGenQuery.FeaturesIn(
                            state,
                            area.CenterX - area.Radius,
                            area.CenterY - area.Radius,
                            area.CenterX + area.Radius,
                            area.CenterY + area.Radius,
                            _staticFeatureScratch);
                        for (int fi = 0; fi < _staticFeatureScratch.Count; fi++)
                        {
                            WorldGen.WorldFeature f = _staticFeatureScratch[fi];
                            if (f.Kind != WorldGen.WorldFeatureKind.Relic
                                && f.Kind != WorldGen.WorldFeatureKind.Cache
                                && f.Kind != WorldGen.WorldFeatureKind.Terminal)
                            {
                                continue;
                            }
                            if (!_staticFeatureSeen.Add(f.Id)) continue;
                            if (!map.IsExploredNoLoad(new GridCell(f.X, f.Y))) continue;
                            _cachedExploredFeatureCircles.Add(new float3(f.X, f.Y, 1.1f));
                        }
                    }
                }
            }
            for (int i = 0; i < _cachedExploredFeatureCircles.Count; i++)
            {
                float3 fc = _cachedExploredFeatureCircles[i];
                AddStaticCircle(fc.x, fc.y, fc.z);
            }

            // 8) 可选外部额外标记
            for (int i = 0; i < _externalWorldMarkers.Count; i++)
            {
                float3 m = _externalWorldMarkers[i];
                AddStaticCircle(m.x, m.y, m.z);
            }

            _combat.SetStaticBlockers(_staticBlockersScratch);
            Nav.NavService.SyncWorldStaticCircles(_worldStaticCirclesScratch, asChange: asChange);
        }

        /// <summary>FG0-ARCH-04：还没建成的格网建筑（规划中 / 已预留材料 / 施工中）。</summary>
        public static bool IsPlannedGhost(BuildingRecord building) =>
            building.ConstructionState == BuildingConstructionState.Planned
            || building.ConstructionState == BuildingConstructionState.MaterialReserved
            || building.ConstructionState == BuildingConstructionState.Building;

        private static bool IsSupplyBuilding(BuildingRecord building) =>
            building.BuildingTypeId != null && HomeValleyLayout.PowerSupplyProfile.ContainsKey(building.BuildingTypeId);

        /// <summary>发电建筑此刻能不能向电网供电（燃油发电机有油、太阳能有光；电网没载入时按能供电算，不误报停机）。O(1)。</summary>
        private static bool IsSupplying(BuildingRecord building)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || building.BuildingId == null || !HomeValleyPowerGrid.TryGetBuildingPower(state, building.BuildingId, out _))
            {
                return true;
            }
            return HomeValleyPowerGrid.AvailableSupplyOf(state, building.BuildingId) > 0f;
        }

        public static Color ColorForBuilding(BuildingRecord building)
        {
            // ER8-CONTENT-01：设置“色盲安全图标”开启时换用 Okabe-Ito 色盲友好色板（红/绿对立改为
            // 朱红/蓝绿）；无论哪套颜色，状态本身都由头顶的形状标记表达（AC-ACC-002 不只靠颜色）。
            bool cvd = GameSettings.ColorblindSafeIconsEnabled;
            if (IsPlannedGhost(building))
            {
                return new Color(0.45f, 0.65f, 0.95f); // 淡蓝：规划中的虚影（形状上也是扁平方块，不只靠颜色）。
            }
            if (building.ConstructionState == BuildingConstructionState.Damaged)
            {
                return cvd ? new Color(0.84f, 0.37f, 0f) : new Color(0.75f, 0.25f, 0.2f); // 红：Damaged
            }
            // 电源类建筑（发电机）本身不用电，PowerState 恒为未接电；运转中应显示“在工作”，
            // 此前一直被涂成“未接电”的灰色，容易误读成停机。
            // FG4-ECO-04 修复轮（P2，B05）：只有此刻真在供电（可供电量 > 0）才涂“在工作”的绿；燃油耗尽停机的燃油发电机、夜里的太阳能涂灰（停机），
            // 与悬停 / 面板“没有燃油 / 夜晚不发电”一致；头顶另有形状标记（缺料 / 待机）。
            if (building.ConstructionState == BuildingConstructionState.Operational && IsSupplyBuilding(building))
            {
                return IsSupplying(building)
                    ? (cvd ? new Color(0f, 0.62f, 0.45f) : new Color(0.25f, 0.7f, 0.3f))
                    : new Color(0.5f, 0.55f, 0.6f);
            }
            switch (building.PowerState)
            {
                case BuildingPowerState.Brownout:
                    return cvd ? new Color(0.94f, 0.89f, 0.26f) : new Color(0.85f, 0.7f, 0.15f); // 黄：Brownout
                case BuildingPowerState.OutputBlocked:
                    return cvd ? new Color(0.9f, 0.62f, 0f) : new Color(0.9f, 0.45f, 0.1f); // 橙：OutputBlocked
                case BuildingPowerState.Powered:
                    return cvd ? new Color(0f, 0.62f, 0.45f) : new Color(0.25f, 0.7f, 0.3f); // 绿：Operational + Powered
                default:
                    return new Color(0.5f, 0.55f, 0.6f); // 灰：Operational 但未接电（Unpowered/NotApplicable）
            }
        }

        // ── 相机（ER2-INPUT-01：CameraDirector 驱动，Strategy 起始 + WASD 接管）───

        /// <summary>FG0-ARCH-01：本地点的镜头配置（初始朝向 / 背景 / 裁剪面与 Demo 逐值一致）。镜头本身由 <see cref="WorldView"/> 持有。
        /// 家园在星球表面上：平移范围不再钳在谷地里，而是已探索区域 + 边距（DEBT-FG0ARCH05-01），并包含行进中的队伍。</summary>
        private void SetupCameraProfile()
        {
            _camera = WorldView.EnsureCamera();
            Vector2 focus = HomeValleyLayout.ClampToBounds(HomeValleyLayout.CameraFocusStart);
            _cameraProfile = new WorldCameraProfile
            {
                DirectAnchor = TryGetPossessedAnchor,
                EnsureDirectTarget = EnsureDirectTarget,
                ArenaHalfExtent = HomeValleyLayout.CameraBoundsHalfExtentX,
                DynamicBounds = () => WorldView.PlanetBounds(CampaignSession.Current),
                FollowOffset = new Vector3(0f, 40f, 0f),
                InitialStrategyOrthographicSize = HomeValleyLayout.CameraBoundsHalfExtentZ,
                InitialDirectOrthographicSize = 14f,
                StartFocus = focus,
                Background = new Color(0.05f, 0.07f, 0.10f),
                UseTrueAltitudeZoom = true,
                InitialFarClip = 1250f,
                EnableOrbitalZoom = true,
                DefaultAltitudeAgl = 34f,
            };
        }

        // ── ER5-CMD-01：战略命令（多选/编组/Move·Attack·Guard·Retreat）────────

        /// <summary>把归还谷地的具体数据/规则接进共享的 <see cref="RegionSquadCommandSystem"/>。
        /// 障碍物用 <see cref="HomeValleyLayout.AllAnchors"/> 的既有锚点表（含 ClearanceRadius）
        /// 当最小局部避障的圆形障碍，不新造一份布局数据。</summary>
        private void SetupSquadCommands()
        {
            var obstacles = new List<(Vector2 Position, float Radius)>();
            foreach (HomeValleyLayout.Anchor anchor in HomeValleyLayout.AllAnchors())
            {
                obstacles.Add((anchor.Position, anchor.ClearanceRadius));
            }

            _squadCtx = new RegionSquadCommandContext
            {
                Camera = _camera,
                Markers = _machineMarkers,
                VisualRoot = _root,
                IsDirectControlled = IsMachineDirectControlled,
                IsEligible = logicId => MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) && rec.IsAlive && !rec.IsInFactory,
                CancelWorkIfAny = CancelActiveWorkOrderIfAny,
                SafePoint = HomeValleyLayout.Core.Position,
                Obstacles = obstacles,
                FindHostileNear = FindLowThreatHostileNear,
                FindAttackableNear = (p, r) => FindLowThreatHostileNear(p, r) ?? FindNeutralStructureNear(p, r),
                ResolveHostile = ResolveLowThreatHostile,
                Site = _combat,
                // FG8-EXP-01（FG13）：连按两次编组键 → 镜头飞到编组中心（战略视角，与远程指挥同一台镜头）。
                FlyCameraTo = p => { _cameraDirector?.FlyStrategyTo(new float2(p.x, p.y), GameLogic.View.CameraDirector.TransitionSeconds); },
                HostileUnit = id => TryParseKernelHostile(id, out int ku) ? ku : _combat != null && _combat.TryGetEnemyUnit(id, out int u) ? u : 0,
                AttackRange = HomeValleyCombatTargets.EngageRange,
                AttackCooldownSeconds = CombatSite.MachineAttackInterval, // fg.TbHomeTuning combat.machine.attack_interval（与即时命中武器的冷却同一个数）
                ContextCommand = TryContextWorkForSelection,
            };
            SquadCommands.Bind(_squadCtx);
        }

        /// <summary>
        /// ER5-CMD-01 下令前置：不能一边被战略命令牵着走、一边工作单状态机还在推进同一台机器。
        /// FG0-ARCH-06 本机验收改为“交还分配池”而不是“取消工单”（与 WASD 接管同一条规则：订单回 Ready、解除绑定、保留已搬货物与已扣资源）：
        /// FG 起工单多半是分配引擎按工作优先级自动派的，建造单还带着玩家在建造模式里规划的建筑——取消会把规划一并撤掉，
        /// 玩家只是给编队下了一道撤退 / 移动命令，建筑规划却没了（FGJ-M0 旅程实测）。工单留在池里，别的空闲机器或这台机器命令结束后再接。
        /// </summary>
        private void CancelActiveWorkOrderIfAny(int logicId)
        {
            CampaignState state = CampaignSession.Current;
            HomeValleyMachineMarker marker = FindMarker(logicId);
            if (state == null || marker == null)
            {
                return;
            }
            YieldWorkOrderForPlayerCommand(state, marker);
        }

        /// <summary>归还谷地目前只有唯一一个低威胁残骸靶可当 Attack 目标——武装攻击点击/命中判定
        /// 复用同一份 <see cref="HomeValleyCombatTargets"/> 数据，不重复定义"敌方"概念。</summary>
        private RegionHostileInfo? FindLowThreatHostileNear(Vector2 worldPoint, float pickRadius)
        {
            CampaignState state = CampaignSession.Current;
            CombatTargetRecord target = HomeValleyCombatTargets.Find(state, HomeValleyCombatTargets.LowThreatTargetId);
            if (target != null && target.Health > 0f && Vector2.Distance(worldPoint, target.Position) <= pickRadius)
            {
                return new RegionHostileInfo(target.TargetId, target.Position, true);
            }
            // FG8-E2E-01（FGJ-M8 实跑发现：右键星球上的据点驻军 / 精英残部 / 巡逻 / 拦截中的突袭只会变成“移动”）：
            // 右键敌人 = 攻击（FG-GAP-022 RTS 口径）也认家园战斗内核里的敌对单位（一次 AOT 最近点查询）。
            int unit = _combat != null ? _combat.FindNearestHostile(worldPoint, pickRadius) : 0;
            if (unit > 0 && _combat.TryGetUnitPosition(unit, out Unity.Mathematics.double2 p))
            {
                return new RegionHostileInfo(KernelHostilePrefix + unit.ToString(System.Globalization.CultureInfo.InvariantCulture), new Vector2((float)p.x, (float)p.y), true);
            }
            return null;
        }

        /// <summary>
        /// FG11-E2E-01（FG-GAP-238，ADR-REG-002 §2.1）：攻击键 + 左键可以指向的可摧毁中立建筑（冷却塔遗址：中立、可选中的结构单位）。
        /// 拾取半径加塔身半径（点在塔身上就算点中）；只在显式攻击命令里用，右键情境命令不认。一次 AOT 最近点查询。
        /// </summary>
        private RegionHostileInfo? FindNeutralStructureNear(Vector2 worldPoint, float pickRadius)
        {
            int unit = _combat != null ? _combat.FindNearestNeutral(worldPoint, pickRadius + Env.CoolingTowerService.UnitRadius) : 0;
            if (unit > 0 && _combat.TryGetUnitPosition(unit, out Unity.Mathematics.double2 p))
            {
                return new RegionHostileInfo(KernelHostilePrefix + unit.ToString(System.Globalization.CultureInfo.InvariantCulture), new Vector2((float)p.x, (float)p.y), true);
            }
            return null;
        }

        private RegionHostileInfo? ResolveLowThreatHostile(string hostileId)
        {
            if (TryParseKernelHostile(hostileId, out int unit))
            {
                bool alive = _combat != null && _combat.IsUnitAlive(unit);
                Vector2 at = alive && _combat.TryGetUnitPosition(unit, out Unity.Mathematics.double2 p) ? new Vector2((float)p.x, (float)p.y) : Vector2.zero;
                return new RegionHostileInfo(hostileId, at, alive);
            }
            CampaignState state = CampaignSession.Current;
            CombatTargetRecord target = HomeValleyCombatTargets.Find(state, hostileId);
            return target == null ? (RegionHostileInfo?)null : new RegionHostileInfo(target.TargetId, target.Position, target.Health > 0f);
        }

        /// <summary>FG8-E2E-01：右键攻击的目标是家园战斗内核里的敌对单位时，敌人 ID 写成这个前缀 + 内核单位号（只在本次命令里用，不进存档）。</summary>
        private const string KernelHostilePrefix = "unit:";

        private static bool TryParseKernelHostile(string hostileId, out int unit)
        {
            unit = 0;
            return hostileId != null && hostileId.StartsWith(KernelHostilePrefix, StringComparison.Ordinal)
                   && int.TryParse(hostileId.Substring(KernelHostilePrefix.Length), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out unit) && unit > 0;
        }

        // ── 机器选择 / 点选移动 / 到点自动干活 / WASD 接管 ────────────────────

        /// <summary>常规 RTS 手感（战略视角）：
        /// 左键点机器＝选中（Shift＝加选 / 减选）；左键点装配站 / 已修复的信号塔 / 解析台＝开关对应面板；左键点空地或其它＝取消选中。
        /// 右键＝情境命令，不需要先点按钮：有战略选择集时由 <see cref="SquadCommands"/> 本帧更早处理（右键敌人＝攻击，
        /// 右键建筑 / 残骸 / 地面物品 / 建造位＝经 <see cref="TryContextWorkForSelection"/> 派工，右键地面＝移动）；
        /// 这里只兜底“单点选中了一台还在厂内、不进战略选择集的机器”。
        /// M 键切 Direct 后改由 <see cref="HandleDirectControl"/> 的 WASD 接管——本方法走 <see cref="InputScope.Strategy"/>，
        /// Direct/Transition 期间 <see cref="InputRouter"/> 天然读不到。</summary>
        private void HandleSelectionClick()
        {
            if (_camera == null)
            {
                return;
            }
            if (PatrolPickMachine != 0 && HandlePatrolPick())
            {
                return;
            }

            if (_selected != null && SquadCommands.Selection.Count == 0 && !SquadCommands.ConsumedSecondaryThisFrame
                && InputRouter.GetMouseButtonDown(1, InputScope.Strategy)
                && InputRouter.TryGetPointer(InputScope.Strategy, out Vector3 rightPointer))
            {
                if (!TryContextWork(_selected, rightPointer) && TryPointerGround(rightPointer, out Vector3 moveTo))
                {
                    CommandMachineMove(_selected, moveTo);
                }
                return;
            }

            // ER5-CMD-01：框选/武装命令确认点击由 SquadCommands.Tick（本帧更早跑过）先处理；
            // 真发生了框选或确认了武装命令，这次释放就不再落到下面的单点选中分支。
            if (!TryReadPrimaryClick(SquadCommands.ConsumedClickThisFrame, out Vector3 pointer))
            {
                return;
            }
            Ray ray = _camera.ScreenPointToRay(pointer);
            if (!Physics.Raycast(ray, out RaycastHit hit, 500f))
            {
                // FG12-EVT-06：商队没有碰撞体，射线落在它身上同样走这里。
                if (GameLogic.View.CaravanViews.TryClick(BinGames.Sim.ViewOrigin.ToWorld(ray)) || TryClickEntrance(BinGames.Sim.ViewOrigin.ToWorld(ray)))
                {
                    return;
                }
                ClearMachineSelection();
                return;
            }

            bool additive = InputRouter.Reader.GetKey(KeyCode.LeftShift) || InputRouter.Reader.GetKey(KeyCode.RightShift);
            HomeValleyMachineMarker marker = hit.collider.GetComponent<MachineView>()?.Marker;
            if (marker != null)
            {
                _selected?.SetSelected(false);
                _selected = marker;
                _selected.SetSelected(true);
                SquadCommands.SelectSingle(marker.LogicId, additive); // 单点选中同步进战略命令的选择集。
                return;
            }
            // FG12-EVT-06（FGR-EVT-050）：左键点中停在家园的流浪商队 = 打开交易面板；机器优先（停在商队旁的机器照常点选，不会同时开面板），先于入口与建筑。
            if (GameLogic.View.CaravanViews.TryClick(BinGames.Sim.ViewOrigin.ToWorld(ray)))
            {
                return;
            }
            // FG8-GEN-02（FGR-GEN-042）：左键点室内入口（入口标记没有碰撞体，按射线与地面的交点找）= 打开进入面板；机器优先（站在入口上的机器照常点选）。
            if (TryClickEntrance(BinGames.Sim.ViewOrigin.ToWorld(ray)))
            {
                return;
            }

            // ER4-FAC-01：装配站是管理面板入口，不是工作单目标。
            string earlyBuildingTypeId = BuildingTypeIdFromHit(hit);
            if (earlyBuildingTypeId == HomeValleyLayout.BuildingTypeAssemblyStation)
            {
                SetFactoryPanelOpen(!_factoryPanelOpen);
                return;
            }

            // ER5-EXP-01：信号塔已修复（Operational）时点击切换远征准备面板。
            if (earlyBuildingTypeId == HomeValleyLayout.BuildingTypeSignalTower && IsOperational(HomeValleyLayout.BuildingTypeSignalTower))
            {
                SetExpeditionPrepPanelOpen(!_expeditionPrepPanelOpen);
                return;
            }

            // ER6-ANA-01：解析台已修复（Operational）时点击切换解析面板。
            if (earlyBuildingTypeId == HomeValleyLayout.BuildingTypeAnalysisBench && IsOperational(HomeValleyLayout.BuildingTypeAnalysisBench))
            {
                SetAnalysisPanelOpen(!_analysisPanelOpen);
                return;
            }

            // FG1-SIG-01（FGR-SIG-010“在归还核心面板能编辑槽位”）：左键点归还核心 = 开关信号核面板（跨模块事件，界面层订阅）。
            if (earlyBuildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                Signal.SignalCoreService.RequestPanelToggle();
                return;
            }

            // 左键点空地（或不带面板的建筑 / 残骸）＝取消选中；Shift 加选时不清空。派工与移动都在右键上。
            if (!additive)
            {
                ClearMachineSelection();
            }
        }

        /// <summary>FG12-EVT-06 审查修复：单点选中的唯一读法——本帧没被框选 / 武装命令确认消费、
        /// Strategy 域持有输入（直控、过渡、模态面板、文本框焦点时都不持有）、主动作按键映射换算后的物理键抬起、指针不在界面上。
        /// 商队点中与机器 / 建筑点选共用这一次读取，二者按优先级二选一（不再各读各的原始键）。</summary>
        public static bool TryReadPrimaryClick(bool consumedByCommands, out Vector3 pointer)
        {
            pointer = Vector3.zero;
            return !consumedByCommands && InputRouter.GetMouseButtonUp(0, InputScope.Strategy) && InputRouter.TryGetPointer(InputScope.Strategy, out pointer);
        }

        /// <summary>FG8-GEN-02：射线与地形表面的交点附近（interior.pick_radius 格）有室内入口 → 请求打开入口面板，返回 true。</summary>
        private static bool TryClickEntrance(Ray ray)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || !PlanetGroundSampler.TryWorldRayToPlanetGround(ray, out Vector3 g))
            {
                return false;
            }
            WorldGen.PlannedAnchor a = InteriorSiteService.EntranceAt(state, new Vector2(g.x, g.z));
            if (a == null || !HomeGridService.MapFor(state).IsExploredNoLoad(new GridCell(Mathf.RoundToInt(g.x), Mathf.RoundToInt(g.z))))
            {
                return false; // 迷雾里的入口不响应（不泄露情报）
            }
            InteriorSiteService.RequestEntrancePanel(a.Id);
            return true;
        }

        /// <summary>FG8-GEN-02：自检入口——与左键同一条路径（射线 = 镜头到地面点的连线）。</summary>
        public static bool ClickEntranceForTests(Ray ray) => TryClickEntrance(ray);

        private static bool IsOperational(string buildingTypeId)
        {
            CampaignState state = CampaignSession.Current;
            BuildingRecord b = state?.BuildingRecords?.FirstOrDefault(r =>
                r.RegionId == HomeValleyLayout.RegionId && r.BuildingTypeId == buildingTypeId);
            return b != null && b.ConstructionState == BuildingConstructionState.Operational;
        }

        private void ClearMachineSelection()
        {
            _selected?.SetSelected(false);
            _selected = null;
            SquadCommands.ClearSelection();
        }

        private bool TryPointerGround(Vector3 pointer, out Vector3 world)
        {
            world = default;
            Ray ray = _camera.ScreenPointToRay(pointer);
            if (Physics.Raycast(ray, out RaycastHit hit, 500f))
            {
                world = BinGames.Sim.ViewOrigin.ToWorld(hit.point);
                return true;
            }
            return PlanetGroundSampler.TryRayToPlanetGround(ray, out world);
        }

        /// <summary>单台机器的直接移动（厂内机器的兜底路径）：先让出它手上的工单（规则见 YieldWorkOrderForPlayerCommand）。</summary>
        private void CommandMachineMove(HomeValleyMachineMarker moving, Vector3 destination)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            SquadCommands.CancelCommandFor(moving.LogicId);
            if (MachineRegistry.TryGetRecord(moving.LogicId, out MachineRecord rec) && rec.IsInFactory)
            {
                HomeValleyFactory.ReleaseFromFactory(moving.LogicId);
            }
            YieldWorkOrderForPlayerCommand(state, moving);
            moving.CommandMoveTo(destination);
        }

        /// <summary><see cref="RegionSquadCommandContext.ContextCommand"/>：右键点中工作目标时，由选择集的主机器（单点选中的那台，
        /// 否则选择集第一台）去办；工单一次只派给一台机器，其余已选机器不动。</summary>
        private bool TryContextWorkForSelection(Vector3 pointer)
        {
            HomeValleyMachineMarker worker = _selected != null && SquadCommands.Selection.Contains(_selected.LogicId)
                ? _selected
                : (SquadCommands.Selection.Count > 0 ? FindMarker(SquadCommands.Selection[0]) : null);
            return worker != null && (TryContextWork(worker, pointer) || (_camera != null && TryContextEntrance(BinGames.Sim.ViewOrigin.WorldRay(_camera, pointer))));
        }

        /// <summary>
        /// DEBT-FG8GEN02-10：右键点中已探索的室内入口 = 选中的机器走到入口旁（普通移动命令）并登记“到了就进”的意图（进存档；下别的命令即取消）。
        /// 只带选中的机器进去（入口旁别的机器不跟进）。点不中入口返回 false，右键照常按移动处理。
        /// </summary>
        private bool TryContextEntrance(Ray ray)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null || SquadCommands.Selection.Count == 0 || !PlanetGroundSampler.TryWorldRayToPlanetGround(ray, out Vector3 g))
            {
                return false;
            }
            WorldGen.PlannedAnchor a = InteriorSiteService.EntranceAt(state, new Vector2(g.x, g.z));
            if (a == null || !HomeGridService.MapFor(state).IsExploredNoLoad(new GridCell(Mathf.RoundToInt(g.x), Mathf.RoundToInt(g.z))))
            {
                return false; // 迷雾里的入口不响应（与左键同一判定）
            }
            SquadCommands.IssueMoveTo(WorldGen.TerritoryAnchorChecks.EntryOf(state, a), GameClock.Paused);
            // 只登记真正接到移动命令的机器（酸沼软门槛第一次拒绝、覆盖外的不算）；一台都没接到时拒绝原因已由命令出口给出，不登记、不说“前往”。
            var ids = new List<int>(SquadCommands.LastStartedIds);
            if (ids.Count == 0)
            {
                return true;
            }
            InteriorApproachService.Begin(state, a.Id, ids);
            Interact.NotifySubtitle(Localization.GameText.Format("interior.approach.begin", ids.Count, InteriorSiteService.SurfaceName(a.SurfaceId)));
            return true;
        }

        // ── FG15-UX-01（DEBT-FG6DEF06-04）：在地图上点巡逻点 ─────────────────────────────

        /// <summary>正在给哪台驻防机器点巡逻点（0 = 没在点）。点的期间鼠标归它（不框选、不下令），路线预览跟着画。纯界面状态，不进存档（路线本身在机器记录里）。</summary>
        public int PatrolPickMachine { get; private set; }

        /// <summary>名册详情“在地图上点巡逻点”：只限家园里活着的驻防机器。再点一次 = 结束。</summary>
        public bool BeginPatrolPick(int logicId, out string message)
        {
            if (PatrolPickMachine == logicId && logicId != 0)
            {
                EndPatrolPick();
                message = Localization.GameText.Get("roster.patrol.pick_end");
                return true;
            }
            if (!MachineRegistry.TryGetRecord(logicId, out MachineRecord m) || m == null || !m.IsAlive || m.Role != MachineRole.Garrison || m.RegionId != HomeValleyLayout.RegionId)
            {
                message = Localization.GameText.Get("roster.err.patrol_not_garrison");
                return false;
            }
            PatrolPickMachine = logicId;
            UI.Kit.UiEscapeStack.Push(this, EndPatrolPick);
            message = Localization.GameText.Format("roster.patrol.pick_begin", MachineNaming.Short(m));
            Interact.NotifySubtitle(message);
            return true;
        }

        public void EndPatrolPick()
        {
            if (PatrolPickMachine == 0)
            {
                return;
            }
            PatrolPickMachine = 0;
            UI.Kit.UiEscapeStack.Remove(this);
            Interact.NotifySubtitle(Localization.GameText.Get("roster.patrol.pick_end"));
        }

        /// <summary>点巡逻点期间的鼠标：左键点地面 = 加一个巡逻点（可连点，到上限自动结束）；右键 = 结束。机器没了 / 不再驻防 → 自动结束。返回 true = 本帧鼠标已被占用。</summary>
        private bool HandlePatrolPick()
        {
            if (!MachineRegistry.TryGetRecord(PatrolPickMachine, out MachineRecord m) || m == null || !m.IsAlive || m.Role != MachineRole.Garrison || m.RegionId != HomeValleyLayout.RegionId)
            {
                EndPatrolPick();
                return false;
            }
            if (InputRouter.GetMouseButtonDown(1, InputScope.Strategy))
            {
                EndPatrolPick();
                return true;
            }
            if (TryReadPrimaryClick(false, out Vector3 pointer) && TryPointerGround(pointer, out Vector3 g))
            {
                PatrolPickAt(new Vector2(g.x, g.z), out _);
            }
            return true;
        }

        /// <summary>给正在点的机器在 <paramref name="ground"/> 加一个地图巡逻点（与左键同一条路径，自检也从这里进）。</summary>
        public bool PatrolPickAt(Vector2 ground, out string message)
        {
            CampaignState state = CampaignSession.Current;
            if (PatrolPickMachine == 0 || state == null)
            {
                message = Localization.GameText.Get("roster.err.patrol_not_garrison");
                return false;
            }
            int id = PatrolPickMachine;
            bool ok = MachineRoster.TryAddPatrolSpot(state, id, ground, out message);
            Interact.NotifySubtitle(message);
            if (ok && MachineRegistry.TryGetRecord(id, out MachineRecord m) && (m.PatrolPoints?.Length ?? 0) >= MachineRoster.PatrolMaxPoints)
            {
                EndPatrolPick(); // 满了：结束点选（再加会被拒）
            }
            return ok;
        }

        /// <summary>DEBT-FG8GEN02-10：自检入口——与右键同一条路径（射线 = 镜头到地面点的连线）。</summary>
        public bool ContextEntranceForTests(Ray ray) => TryContextEntrance(ray);

        /// <summary>右键点中工作目标 → 派工并返回 true：核心＝充电、受损建筑＝修复、还没建成的虚影＝把它的施工单交给这台机器（FG3-LOG-02）、
        /// 建造位＝建造、残骸＝拆解、地面物品＝搬运。
        /// 已建成的建筑不在右键上派“拆除”（右键移动时误点就会把好好的建筑拆掉）；拆除统一走建造模式的拆除工具（带确认）。
        /// 没点中工作目标返回 false，由调用方按“移动”处理。</summary>
        private bool TryContextWork(HomeValleyMachineMarker moving, Vector3 pointer)
        {
            CampaignState state = CampaignSession.Current;
            if (_camera == null || moving == null || state == null)
            {
                return false;
            }
            Ray ray = _camera.ScreenPointToRay(pointer);
            if (!Physics.Raycast(ray, out RaycastHit hit, 500f))
            {
                // FG7-ENV-05（FGR-ENV-051）：遗迹点标记没有碰撞体、远处地面也可能没有——按 0 高度平面取点，点中已探索的遗迹点 = 派这台机器回收；
                // FG-GAP-246：未点中遗迹点时，再检查是否点中内核残骸 / 固态斑块（派这台机器清除拆解）。
                Ray worldRay = BinGames.Sim.ViewOrigin.ToWorld(ray);
                return TryContextRelic(moving, state, worldRay) || TryContextSitePersistRay(moving, state, worldRay);
            }
            Vector3 destination = BinGames.Sim.ViewOrigin.ToWorld(hit.point); // FG15-SYS-02：物理命中点是画面坐标，加回原点

            // FG0-ARCH-04：点中的是哪一座（本地键 → 建筑 ID → 记录），而不是“这一类的第一座”。
            string buildingTypeIdHit = BuildingTypeIdFromHit(hit);
            BuildingRecord clicked = buildingTypeIdHit != null
                ? state.BuildingRecords?.FirstOrDefault(b => b.BuildingId == HomeValleyLayout.RegionId + ":" + buildingTypeIdHit)
                : null;
            string buildingTypeId = clicked?.BuildingTypeId ?? buildingTypeIdHit;
            string buildSiteId = buildingTypeId == null ? BuildSiteIdFromHit(hit) : null;
            string wreckageNodeId = buildingTypeId == null && buildSiteId == null ? WreckageNodeIdFromHit(hit) : null;
            string groundItemId = buildingTypeId == null && buildSiteId == null && wreckageNodeId == null ? GroundItemIdFromHit(hit) : null;
            // FG3-LOG-02：点中的是还没建成的虚影 = “去建这个”（交给这台机器现有的施工单），不是“修复”。
            bool ghostSite = clicked != null && IsPlannedGhost(clicked);
            // FG4-ECO-05（FGR-ECO-013；RTS 右键情境命令）：按实例判断——已摧毁的 = 重建，受损（运转 / 禁用、耐久未满）的 = 维修；
            // 禁用但耐久满的不是“待修”（禁用是玩家的设置，右键不替玩家开机）。点不到具体记录时沿用 Demo 的按类型修复。
            bool destroyed = clicked != null && clicked.ConstructionState == BuildingConstructionState.Damaged;
            bool repairable = buildingTypeId != null && buildingTypeId != HomeValleyLayout.BuildingTypeCore && !ghostSite
                              && (clicked == null || destroyed || Economy.BuildingOps.IsWorn(clicked));
            bool isWork = buildingTypeId == HomeValleyLayout.BuildingTypeCore || repairable || ghostSite
                          || buildSiteId != null || wreckageNodeId != null || groundItemId != null;
            if (!isWork)
            {
                // FG7-ENV-05：没点中建筑 / 残骸 / 地面物时，再看点中的是不是可回收的遗迹点或内核残骸 / 固态斑块（FG-GAP-246）。
                if (clicked != null || buildingTypeIdHit != null)
                {
                    return false;
                }
                Vector2 groundPt = new Vector2(destination.x, destination.z);
                return TryContextRelicAt(moving, state, groundPt) || TryContextSitePersistAt(moving, state, groundPt);
            }

            // FG1-SIG-07（FGR-SIG-053）：覆盖外的机器收不到派工（也是远程命令），继续执行最后的命令；点中的是工作目标所以不再按“移动”处理。
            if (!Signal.SignalCoverageService.CanReceiveCommand(moving.LogicId))
            {
                SquadCommands.ReportOutOfCoverage(new[] { moving.LogicId });
                return true;
            }

            // ER5-CMD-01：接下来的所有分支都会让"工作"移动系统接管这台机器的 Transform；先取消它可能正在执行的战略命令，
            // 避免两套移动来源同一帧争抢同一个 transform.position。
            SquadCommands.CancelCommandFor(moving.LogicId);

            // ER4-FAC-01：机器收到的第一条真实命令即视为"驶出工厂"。
            if (MachineRegistry.TryGetRecord(moving.LogicId, out MachineRecord movingRecord) && movingRecord.IsInFactory)
            {
                HomeValleyFactory.ReleaseFromFactory(moving.LogicId);
            }

            if (ghostSite)
            {
                string siteId = clicked.BuildingId;
                CommandWork(moving, destination, siteId,
                    () => HomeValleyWorkOrders.TryAssignConstruction(state, siteId, moving.LogicId), GameText.Get("home.ctl.constructing") + siteId);
                return true;
            }
            if (buildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                CommandWork(moving, destination, "recharge:" + moving.LogicId,
                    () => HomeValleyWorkOrders.TryCreateRecharge(state, moving.LogicId), GameText.Get("alarm.kind.recharge"));
                return true;
            }
            if (repairable && clicked != null && !(destroyed && HomeValleyLayout.RepairProfile.ContainsKey(clicked.BuildingTypeId)))
            {
                // 受损的维修（维修件）/ 没有 Demo 修复造价的重建（新建或表里的重建造价）：与面板“维修 / 重建”同一张单，指定这台机器去做。
                string targetId = clicked.BuildingId;
                CommandWork(moving, destination, targetId,
                    () => HomeValleyWorkOrders.TryAssignRepair(state, targetId, moving.LogicId), GameText.Get("home.ctl.repairing") + targetId);
                return true;
            }
            if (repairable)
            {
                CommandWork(moving, destination, HomeValleyLayout.RegionId + ":" + buildingTypeId,
                    () => HomeValleyWorkOrders.TryCreateRepair(state, buildingTypeId, moving.LogicId), GameText.Get("home.ctl.repairing") + buildingTypeId);
                return true;
            }
            if (buildSiteId != null)
            {
                // FG0-ARCH-04：建造位是开局布局里的“建议位置”，放置经格网校验（HomeValleyWorkOrders.TryCreateBuild → HomeGridService.TryPlace）。
                GridContent.TryGetLayout(buildSiteId, out GameConfig.fg.StartLayout siteRow);
                CommandWork(moving, destination, HomeValleyLayout.RegionId + ":" + (siteRow != null ? siteRow.TypeId : buildSiteId),
                    () => HomeValleyWorkOrders.TryCreateBuild(state, buildSiteId, moving.LogicId), GameText.Get("home.ctl.building") + buildSiteId);
                return true;
            }
            if (wreckageNodeId != null)
            {
                CommandWork(moving, destination, wreckageNodeId,
                    () => HomeValleyWorkOrders.TryCreateSalvage(state, wreckageNodeId, moving.LogicId), GameText.Get("home.ctl.salvaging") + wreckageNodeId);
                return true;
            }
            CommandHaul(moving, destination, groundItemId, state);
            return true;
        }

        /// <summary>射线没打到任何碰撞体时（远处没有地面碰撞体）：按射线与地形表面的交点找遗迹点，见 <see cref="TryContextRelicAt"/>。</summary>
        private bool TryContextRelic(HomeValleyMachineMarker moving, CampaignState state, Ray ray)
        {
            if (moving == null || state == null || !PlanetGroundSampler.TryWorldRayToPlanetGround(ray, out Vector3 p))
            {
                return false;
            }
            return TryContextRelicAt(moving, state, new Vector2(p.x, p.z));
        }

        /// <summary>
        /// FG7-ENV-05（FGR-ENV-051“探索后可以派机器回收”；RTS 右键情境命令）：<paramref name="point"/> 附近（relic.pick_radius 格）有**可回收**的遗迹点 →
        /// 派这台机器去回收（与右键残骸 = 拆解同一套下令模板：覆盖外收不到命令、先取消战略命令、出厂、换目标守卫），返回 true。
        /// 审查修复（P1，FGR-BASE-020）：不是可回收目标时返回 false，由调用方按“移动”处理，而且在动机器现有命令之前就判断——
        /// 已回收的遗迹点（灰色矮碑永远留在原地）、别的机器正在回收的遗迹点都不吞右键移动、不取消机器手上的工单；
        /// 这台机器自己已经在回收它时返回 true 但什么都不改（不打断、不重复下令）。待分配池里还没人领的回收单照常交给这台机器。
        /// </summary>
        private bool TryContextRelicAt(HomeValleyMachineMarker moving, CampaignState state, Vector2 point)
        {
            if (moving == null || state == null)
            {
                return false;
            }
            // FG8-EXP-04：留在地上的人类遗产（遗迹里装不下 / 携带者阵亡掉落）优先——右键它 = 派这台机器去取；
            // 已回收、但还留着遗产的遗迹点同样换成取回单（ResolveTarget）。
            string relicId = Env.HeritageService.GroundAt(state, point) ?? Env.HomeExplorationService.RelicAt(state, point, skipRecovered: true);
            if (relicId == null)
            {
                string recovered = Env.HomeExplorationService.RelicAt(state, point);
                string resolved = recovered != null ? Env.HomeExplorationService.ResolveTarget(state, recovered) : null;
                relicId = resolved != null && Env.HeritageService.IsInstanceId(resolved) ? resolved : null;
            }
            WorkOrderRecord existingOrder;
            if (relicId == null)
            {
                return false;
            }
            if (Env.HeritageService.IsInstanceId(relicId))
            {
                if (Env.HeritageService.CheckPickup(state, relicId, out _) != null)
                {
                    return false;
                }
                existingOrder = Env.HomeExplorationService.ActiveOrder(state, relicId);
            }
            else
            {
                if (Env.HomeExplorationService.CheckRecoverable(state, relicId, out Env.HomeExplorationService.RelicInfo info) != null)
                {
                    return false;
                }
                existingOrder = info.Order;
            }
            if (existingOrder != null)
            {
                if (existingOrder.AssignedMachineLogicId == moving.LogicId)
                {
                    return true;
                }
                if (existingOrder.State != WorkOrderState.Ready)
                {
                    return false;
                }
            }
            if (!Signal.SignalCoverageService.CanReceiveCommand(moving.LogicId))
            {
                SquadCommands.ReportOutOfCoverage(new[] { moving.LogicId });
                return true;
            }
            SquadCommands.CancelCommandFor(moving.LogicId);
            if (MachineRegistry.TryGetRecord(moving.LogicId, out MachineRecord rec) && rec.IsInFactory)
            {
                HomeValleyFactory.ReleaseFromFactory(moving.LogicId);
            }
            Vector2 at = Env.HomeExplorationService.PositionOf(state, relicId);
            CommandWork(moving, new Vector3(at.x, 0f, at.y), relicId,
                () => Env.HomeExplorationService.OrderRecovery(state, relicId, moving.LogicId), (Env.HeritageService.IsInstanceId(relicId) ? GameText.Get("home.ctl.retrieving_heritage") : GameText.Get("home.ctl.recovering_relic")) + relicId);
            return true;
        }

        /// <summary>FG7-ENV-05：自检入口——与右键同一条路径（射线 = 镜头到遗迹点的连线）。</summary>
        public bool ContextRelicForTests(HomeValleyMachineMarker moving, Ray ray) => TryContextRelic(moving, CampaignSession.Current, ray);

        /// <summary>FG-GAP-246：射线未命中物理碰撞体时，按地形表面交点检测内核残骸 / 固态斑块并派工。</summary>
        private bool TryContextSitePersistRay(HomeValleyMachineMarker moving, CampaignState state, Ray worldRay)
        {
            if (moving == null || state == null || !PlanetGroundSampler.TryWorldRayToPlanetGround(worldRay, out Vector3 p))
            {
                return false;
            }
            return TryContextSitePersistAt(moving, state, new Vector2(p.x, p.z));
        }

        /// <summary>FG-GAP-246（FGR-EMG-113 右键情境命令）：右键内核残骸 / 固态斑块 / 熔坑时，
        /// 派当前选中的机器前往清除拆解并按比例回收废料；非场地物目标不吞右键移动。</summary>
        private bool TryContextSitePersistAt(HomeValleyMachineMarker moving, CampaignState state, Vector2 point)
        {
            if (moving == null || state == null)
            {
                return false;
            }
            if (!Emergence.SitePersistService.TryPickClearableAt(state, point, out BinGames.Sim.Combat.EmgPersistItem item))
            {
                return false;
            }
            string targetId = Emergence.SitePersistService.TargetOf(item.Kind, item.Id);
            WorkOrderRecord existing = Emergence.SitePersistService.ActiveOrder(state, targetId);
            if (existing != null && existing.AssignedMachineLogicId == moving.LogicId)
            {
                return true;
            }
            if (!Signal.SignalCoverageService.CanReceiveCommand(moving.LogicId))
            {
                SquadCommands.ReportOutOfCoverage(new[] { moving.LogicId });
                return true;
            }
            SquadCommands.CancelCommandFor(moving.LogicId);
            if (MachineRegistry.TryGetRecord(moving.LogicId, out MachineRecord rec) && rec.IsInFactory)
            {
                HomeValleyFactory.ReleaseFromFactory(moving.LogicId);
            }
            Vector2 workPos = Emergence.SitePersistService.WorkPosition(targetId);
            CommandWork(moving, new Vector3(workPos.x, 0f, workPos.y), targetId,
                () => Emergence.SitePersistService.OrderClearAssigned(state, targetId, moving.LogicId),
                GameText.Get("emg.persist.work_kind"));
            return true;
        }

        /// <summary>FG-GAP-246：自检入口——与玩家右键残骸 / 固态斑块完全同一路径。</summary>
        public bool ContextSitePersistForTests(HomeValleyMachineMarker moving, Vector2 point) =>
            TryContextSitePersistAt(moving, CampaignSession.Current, point);

        /// <summary>FG7-ENV-05：自检读——家园机器句柄（与模拟步里机器探索用的是同一份）。</summary>
        public IReadOnlyList<HomeValleyMachineMarker> MachineMarkersForTests => _machineMarkers;

        /// <summary>"换目标"守卫：点选新工作前，若该机器已经在办一个指向**不同**目标的订单（还在
        /// 赶路或正在工作），先按玩家取消处理——否则旧订单会被静默丢弃在 Reserved/InProgress，货舱/
        /// 已扣资源永久悬空（ER3-STO-01"100次...换目标压力测试"同一类真实 bug，这里同样要守）。
        /// 点的是**同一个**目标（重复点同一栋楼/同一残骸）时刻意不取消——那种场景要落到各 TryCreateX
        /// 内部"按 TargetId 复用/拒绝已在办"的既有逻辑，不能在这里先取消再重新创建导致重复扣款。</summary>
        private static void EnsureMachineFree(HomeValleyMachineMarker moving, CampaignState state, string newTargetId)
        {
            WorkOrderRecord active = HomeValleyWorkOrders.FindActiveOrderForMachine(state, moving.LogicId);
            if (active == null || active.TargetId == newTargetId)
            {
                return;
            }
            if (active.Kind == WorkOrderKind.Build)
            {
                // FG3-LOG-02（FGR-BASE-020 / FG-GAP-063）：施工单背后是玩家放下的虚影——换目标只让这台机器放下这张单
                // （货舱里这一趟的材料退回仓库、施工单回到待分配池），不撤销玩家的规划、不退掉已运到现场的材料。
                HomeValleyWorkOrders.YieldToPool(state, moving.LogicId);
                return;
            }
            if (HomeValleyWorkOrders.IsRuleSelfKind(active.Kind))
            {
                // FG4-ECO-07 审查修复（P1，FGR-BASE-020）：规则 / 名册派给这台机器自己的送修、驻防被玩家右键别的工作目标替下 = 玩家接管，
                // 与接入、右键移动同一入口（取消并记“玩家接管”）：名册驻防据此暂停、不再把它拉回驻防点；规则记为“你改动过”。
                // 此前走普通取消，原因不是“玩家接管”，玩家的活干完后岗位维持器又把它拉回驻防点。
                HomeValleyWorkOrders.YieldToPool(state, moving.LogicId);
                return;
            }
            Vector3 pos = moving.Position3;
            HomeValleyWorkOrders.CancelOrder(state, active.WorkOrderId, new Vector2(pos.x, pos.z));
        }

        /// <summary>Repair/Build/Salvage/Recharge 共用的下令模板：点击那一刻立即创建/复用订单（真正
        /// 扣款/校验在这里发生，不是到达后才发生——见 <see cref="HomeValleyWorkOrders"/> 类注释
        /// "订单何时创建"），成功才真正下达移动指令；失败只记日志，机器原地不动、不白跑一趟。
        /// <paramref name="prospectiveTargetId"/> 用于 <see cref="EnsureMachineFree"/> 判断是否真的
        /// "换了目标"——必须与对应 TryCreateX 内部登记的 TargetId 完全一致（Repair/Build 传建筑
        /// BuildingId，Salvage 传 nodeId，Recharge 传 "recharge:"+LogicId），否则会误判成换目标。</summary>
        private static void CommandWork(HomeValleyMachineMarker moving, Vector3 destination, string prospectiveTargetId,
            Func<HomeValleyWorkOrders.WorkOrderOpResult> create, string label)
        {
            CampaignState state = CampaignSession.Current;
            EnsureMachineFree(moving, state, prospectiveTargetId);
            HomeValleyWorkOrders.WorkOrderOpResult r = create();
            if (!r.Success)
            {
                Log.Warning($"[HomeValleyController] 下令{label}失败：{r.FailureReason}");
                // ER8-NEG-01：此前只写日志，玩家点了没有任何反应。
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Denied, HomeValleyWorkOrders.DescribeCommandFailure(r.FailureReason));
                return;
            }
            WorkOrderRecord order = HomeValleyWorkOrders.Find(state, r.WorkOrderId);
            if (order != null)
            {
                BeginMovementForOrder(moving, destination, order);
            }
        }

        /// <summary>Haul 专属下令：先创建订单，再走与其它四类共用的 <see cref="BeginMovementForOrder"/>
        /// （两腿——拾取/交付——的分支就在那个方法内部，按 <see cref="WorkOrderKind.Haul"/> 判断）。</summary>
        private static void CommandHaul(HomeValleyMachineMarker moving, Vector3 destination, string groundItemId, CampaignState state)
        {
            EnsureMachineFree(moving, state, groundItemId);
            HomeValleyWorkOrders.WorkOrderOpResult r = HomeValleyWorkOrders.TryCreateHaul(state, groundItemId, moving.LogicId);
            if (!r.Success)
            {
                Log.Warning($"[HomeValleyController] 下令搬运 {groundItemId} 失败：{r.FailureReason}");
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Denied, HomeValleyWorkOrders.DescribeCommandFailure(r.FailureReason));
                return;
            }
            WorkOrderRecord order = HomeValleyWorkOrders.Find(state, r.WorkOrderId);
            if (order != null)
            {
                BeginMovementForOrder(moving, destination, order);
            }
        }

        /// <summary>五类工作单共用的"发起移动、到点触发对应回调"链——玩家点选下令
        /// （<see cref="CommandWork"/>/<see cref="CommandHaul"/>）与 ER3-WRK-02 自动分配
        /// （<see cref="BeginAutoAssignedMovement"/>）在订单已创建/已指派之后，都走这一条，
        /// 保证两种下令来源的移动/到达行为完全一致。Haul 是两腿（拾取→交付核心），其余四类
        /// 到点直接触发 <see cref="HomeValleyWorkOrders.OnArrivedAtWork"/>。</summary>
        private static void BeginMovementForOrder(HomeValleyMachineMarker moving, Vector3 destination, WorkOrderRecord order)
        {
            string workOrderId = order.WorkOrderId;

            if (order.Kind == WorkOrderKind.Haul)
            {
                if (order.State == WorkOrderState.InProgress)
                {
                    // 货已在货舱（通用到达入口拾取后排的下一腿）：直接送回核心。
                    Vector3 core = new Vector3(HomeValleyLayout.Core.Position.x, 1f, HomeValleyLayout.Core.Position.y);
                    moving.CommandMoveTo(core, HaulDestinationArrival(workOrderId));
                    return;
                }
                moving.CommandMoveTo(destination, HaulSourceArrival(moving, workOrderId));
                return;
            }
            if (order.Kind == WorkOrderKind.Build)
            {
                // FG3-LOG-02：施工单分两腿（先去仓库取料、再去现场），目的地按当前这一腿算，不用点击落点。
                Vector2 leg = HomeValleyWorkOrders.ResolveWorkPosition(CampaignSession.Current, order);
                moving.CommandMoveTo(new Vector3(leg.x, 1f, leg.y), WorkArrival(workOrderId));
                return;
            }

            moving.CommandMoveTo(destination, WorkArrival(workOrderId));
        }

        // 到达回调（三种）：派工时挂上；读档后按订单状态重挂（ResumeWorkArrivals）。两处用同一组构造，行为一致。
        private static Action WorkArrival(string workOrderId) =>
            () => HomeValleyWorkOrders.OnArrivedAtWork(CampaignSession.Current, workOrderId);

        private static Action HaulDestinationArrival(string workOrderId) =>
            () => HomeValleyWorkOrders.OnArrivedAtHaulDestination(CampaignSession.Current, workOrderId);

        private static Action HaulSourceArrival(HomeValleyMachineMarker moving, string workOrderId) =>
            () =>
            {
                if (!HomeValleyWorkOrders.OnArrivedAtHaulSource(CampaignSession.Current, workOrderId))
                {
                    return;
                }
                Vector3 corePos = new Vector3(HomeValleyLayout.Core.Position.x, 1f, HomeValleyLayout.Core.Position.y);
                moving.CommandMoveTo(corePos, HaulDestinationArrival(workOrderId));
            };

        /// <summary>
        /// FG0-ARCH-03：读档恢复后，给“带到达回调下达、还在赶路”的机器按它在办的工作订单重挂回调（回调只在内存里，赶路命令随内核快照进存档）。
        /// 映射与派工时一致：搬运且订单仍是 Reserved = 去取货那一腿；搬运且 InProgress = 送回核心那一腿；其余四类 Reserved = 到点开工。
        /// 对不上的（订单已终结 / 等待中）不挂，交给停滞看门狗与分配引擎（与 Demo 相同的兜底）。O(家园机器数)，只在载入时一次。
        /// </summary>
        private static int ResumeWorkArrivals(CampaignState state, IEnumerable<HomeValleyMachineMarker> markers)
        {
            int resumed = 0;
            if (state == null)
            {
                return 0;
            }
            LastResumedPendingLegs = 0;
            foreach (HomeValleyMachineMarker marker in markers)
            {
                if (marker == null)
                {
                    continue;
                }
                if (!marker.AwaitsArrivalAction)
                {
                    // FG3-LOG-02（审查修复）：“下一腿”（施工单取完料去现场 / 传送带走到下一格；搬运单拾取后送回核心）在两次 Tick 之间只记在内存里。
                    // 存档恰好落在这个空档时，读档后机器原地不动、工单却是已分配——按当前这一腿重新下达移动，而不是等停滞看门狗误报“路径受阻”。
                    WorkOrderRecord pending = HomeValleyWorkOrders.FindActiveOrderForMachine(state, marker.LogicId);
                    bool buildLeg = pending != null && pending.Kind == WorkOrderKind.Build && pending.State == WorkOrderState.Reserved;
                    bool haulLeg = pending != null && pending.Kind == WorkOrderKind.Haul && pending.State == WorkOrderState.InProgress;
                    // FG4-ECO-06（审查修复 P2）：规则在世界模拟步里刚派出的送修 / 驻防单，移动要到下一步 Tick 才发出；存档落在这个空档时同样按单子重新出发。
                    bool selfLeg = pending != null && HomeValleyWorkOrders.IsRuleSelfKind(pending.Kind) && pending.State == WorkOrderState.Reserved;
                    if (buildLeg || haulLeg || selfLeg)
                    {
                        Vector3 destination = marker.Position3; // 施工 / 搬运第二腿由 BeginMovementForOrder 自己按这一腿算目的地。
                        if (selfLeg)
                        {
                            Vector2 at = HomeValleyWorkOrders.ResolveWorkPosition(state, pending); // 维修台 / 驻防点，与派单时同一锚点。
                            destination = new Vector3(at.x, 1f, at.y);
                        }
                        BeginMovementForOrder(marker, destination, pending);
                        LastResumedPendingLegs++;
                    }
                    continue;
                }
                WorkOrderRecord order = HomeValleyWorkOrders.FindActiveOrderForMachine(state, marker.LogicId);
                Action action = null;
                if (order != null && order.Kind == WorkOrderKind.Haul)
                {
                    action = order.State == WorkOrderState.Reserved ? HaulSourceArrival(marker, order.WorkOrderId)
                        : order.State == WorkOrderState.InProgress ? HaulDestinationArrival(order.WorkOrderId)
                        : null;
                }
                else if (order != null && order.State == WorkOrderState.Reserved)
                {
                    action = WorkArrival(order.WorkOrderId);
                }
                if (action != null)
                {
                    marker.ResumeArrivalAction(action);
                    resumed++;
                }
            }
            return resumed;
        }

        /// <summary>最近一次载入时重挂的工作赶路回调数（自检读）。</summary>
        public int LastResumedWorkArrivals { get; private set; }

        /// <summary>最近一次载入时按当前这一腿重新下达移动的工单数（存档落在“取料后、下一腿发出前”的空档，自检读）。</summary>
        public static int LastResumedPendingLegs { get; private set; }

        private static string BuildingTypeIdFromHit(RaycastHit hit)
        {
            const string prefix = "Building_";
            string name = hit.collider.gameObject.name;
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : null;
        }

        private static string WreckageNodeIdFromHit(RaycastHit hit)
        {
            const string prefix = "Wreckage_";
            string name = hit.collider.gameObject.name;
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : null;
        }

        private static string BuildSiteIdFromHit(RaycastHit hit)
        {
            const string prefix = "BuildSite_";
            string name = hit.collider.gameObject.name;
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : null;
        }

        private static string GroundItemIdFromHit(RaycastHit hit)
        {
            const string prefix = "GroundItem_";
            string name = hit.collider.gameObject.name;
            return name.StartsWith(prefix, StringComparison.Ordinal) ? name.Substring(prefix.Length) : null;
        }

        /// <summary>FG3-LOG-09：画面对账的缓存（纯表现），随表现对象一起清空。</summary>
        private void RefreshAllStaticPlanetHeights(CampaignState state)
        {
            _buildingVisualSig.Clear();
            RefreshObjectiveMarker(state);

            if (_namedVisuals.TryGetValue("Wreckage_" + HomeValleyLayout.Wreckage1NodeId, out Transform w1) && w1 != null)
            {
                Vector2 p = HomeValleyLayout.Wreckage1.Position;
                PlaceVisualOnPlanet(w1, p.x, 0.5f, p.y);
            }
            if (_namedVisuals.TryGetValue("Wreckage_" + HomeValleyLayout.Wreckage2NodeId, out Transform w2) && w2 != null)
            {
                Vector2 p = HomeValleyLayout.Wreckage2.Position;
                PlaceVisualOnPlanet(w2, p.x, 0.5f, p.y);
            }
            if (_namedVisuals.TryGetValue("BuildSite_" + HomeValleyLayout.Generator2Site.Id, out Transform g2) && g2 != null)
            {
                Vector2 p = HomeValleyLayout.Generator2Site.Position;
                PlaceVisualOnPlanet(g2, p.x, 0.1f, p.y);
            }
            if (_namedVisuals.TryGetValue("BuildSite_" + HomeValleyLayout.BeaconSlot.Id, out Transform bs) && bs != null)
            {
                Vector2 p = HomeValleyLayout.BeaconSlot.Position;
                PlaceVisualOnPlanet(bs, p.x, 0.1f, p.y);
            }
            if (_namedVisuals.TryGetValue("BeaconSlot_Reserved", out Transform br) && br != null)
            {
                Vector2 p = HomeValleyLayout.BeaconSlot.Position;
                PlaceVisualOnPlanet(br, p.x, 0.05f, p.y);
            }
            if (_namedVisuals.TryGetValue("CombatTarget_" + HomeValleyCombatTargets.LowThreatTargetId, out Transform ct) && ct != null)
            {
                Vector2 p = HomeValleyLayout.LowThreatTargetPosition;
                PlaceVisualOnPlanet(ct, p.x, 0.6f, p.y);
            }
            foreach (GroundItemRecord item in state?.GroundItems ?? Array.Empty<GroundItemRecord>())
            {
                if (item != null && item.RegionId == HomeValleyLayout.RegionId
                    && _groundVisuals.TryGetValue(item.GroundItemId, out Transform gt) && gt != null)
                {
                    PlaceVisualOnPlanet(gt, item.Position.x, 0.35f, item.Position.y);
                }
            }
        }

        private void ClearVisualCaches()
        {
            _buildingRenderers.Clear();
            _buildingVisualSig.Clear();
            _dressedMegaContentId.Clear();
            _visualRecordById.Clear();
            _groundVisuals.Clear();
            _namedVisuals.Clear();
            _groundRef = null;
            _visualCursor = 0;
            _anchorCheckCountdown = 0;
            BuildingVisualFeed.Clear();
        }

        private void DestroyVisuals()
        {
            ArtViewFactory.OnArtDressed -= HandleArtDressed;
            GameLogic.View.Presentation.Building.BuildingArtStateHelper.Reset();
            if (_root != null)
            {
                _lootVisuals.Clear();
                GameLogic.View.UnityObjects.Release(_root);
                _root = null;
            }
            _objectiveMarker = null;
            // FG0-ARCH-03：机器逻辑句柄不随表现对象销毁（地点不被观察时模拟照常）；只断开画面。
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                marker?.DetachView();
            }
            _combat?.ClearViews();
            GameLogic.View.TurretViews.Clear(); // FG6-DEF-01：炮塔头随 _root 销毁，这里清登记、释放射程圈。
            GameLogic.View.DefenseViews.Clear(); // FG6-DEF-02：护盾圈与预览线随 _root 销毁，这里清登记。
            PatrolPickMachine = 0; // FG15-UX-01：离开家园 / 卸载时结束点巡逻点
            UI.Kit.UiEscapeStack.Remove(this);
            GameLogic.View.RepairDroneViews.Clear(); // FG6-DEF-03：光束 / 范围圈 / 区域边框随 _root 销毁，这里清登记。
            GameLogic.View.DropPodViews.Clear(); // FG8-DROP-01：在飞的投送舱随 _root 销毁，这里清登记。
            GameLogic.View.SeizeViews.Clear(); // FG12-EVT-03：夺控标记随 _root 销毁，这里清登记。
            GameLogic.View.OrbitalDropViews.Clear(); // FG12-EVT-04
            GameLogic.View.CaravanViews.Clear(); // FG12-EVT-06
            _buildingVisuals.Clear();
            _buildingBadges.Clear();
            _visualsRecordsRef = null;
            ClearVisualCaches();
            GameLogic.View.Presentation.Building.PresentationBuildingHooks.Reset?.Invoke();
            _siteView.Release(); // 规划传送带的表现对象挂在 _root 下（已随之销毁），这里清池、释放材质与悬停。
            if (_squadCtx != null)
            {
                _squadCtx.VisualRoot = null;
            }
            if (_foundationSkirtMat != null)
            {
                GameLogic.View.UnityObjects.Release(_foundationSkirtMat);
                _foundationSkirtMat = null;
            }
        }

        // ── 自检（ER2-SCENE-01 负向矩阵，供 execute_code / 自动化验收直接断言）───

        /// <summary>负向矩阵自检："第二次进入/读档重复对象"——建筑/机器记录数必须恰好等于
        /// 播种数量，多次 Enter/Exit 循环不产生重复条目。</summary>
        public static List<string> SelfCheckNoDuplicates(CampaignState state)
        {
            var violations = new List<string>();
            int buildingCount = CountRegionBuildings(state);
            if (buildingCount != 7)
            {
                violations.Add($"归还谷地建筑记录数应为 7，实际 {buildingCount}（疑似重复播种）。"); // loc-ignore: 开发者自检 / 诊断文本
            }

            int erc001 = MachineRegistry.AllRecords.Count(r =>
                r.RegionId == HomeValleyLayout.RegionId && r.ChassisId == HomeValleyLayout.Erc001ChassisId);
            int erc002 = MachineRegistry.AllRecords.Count(r =>
                r.RegionId == HomeValleyLayout.RegionId && r.ChassisId == HomeValleyLayout.Erc002ChassisId);
            if (erc001 != 1)
            {
                violations.Add($"ERC-001 机器记录数应为 1，实际 {erc001}。"); // loc-ignore: 开发者自检 / 诊断文本
            }
            if (erc002 != 1)
            {
                violations.Add($"ERC-002 机器记录数应为 1，实际 {erc002}。"); // loc-ignore: 开发者自检 / 诊断文本
            }

            return violations;
        }
    }
}
