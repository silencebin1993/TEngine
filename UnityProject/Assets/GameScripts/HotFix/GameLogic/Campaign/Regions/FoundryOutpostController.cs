using System;
using System.Collections.Generic;
using System.Linq;
using GameLogic.UI.Common;
using BinGames.Sim.Combat;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Content;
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
    /// <summary>ER6-FOUNDRY-01：铸造前哨外围（第 2 次出击）空间/持久化流程，与
    /// <see cref="FracturedCityController"/> 同一"director 之外的常驻子系统"处理方式，由
    /// <see cref="GameLogic.Stage.GameRoot"/> 直接持有并驱动。
    ///
    /// ── 范围边界（见 <see cref="FoundryOutpostLayout"/> 类注释的完整裁剪说明）──
    /// 核心区门禁/三灯显示/撤离确认 UI 属于 ER6-REGION-01；本类的 <see cref="Exit"/> 只做数据层结算
    /// （同 <see cref="FracturedCityController.Exit"/> 在 ER5-RETURN-01 补 UI 之前的裸实现先例），
    /// 供未来 Story 挂 UI。远征出发/往返事务的正式编排属于 ER6-REGION-01 对 <see cref="ExpeditionDepartureService"/>
    /// 的扩展（目前该服务硬编码目标破碎都市），本类的 <see cref="Enter"/> 是它将要调用的最小可用
    /// 切场入口，与 ER5-REGION-01 对 <see cref="FracturedCityController.Enter"/> 的定位完全对称。</summary>
    public sealed class FoundryOutpostController : IWorldSite
    {
        /// <summary>FG0-ARCH-01：本地点已载入、正在被世界模拟推进（与镜头在不在这里无关；派遣不再退出家园）。</summary>
        public bool IsLoaded { get; private set; }

        /// <summary>已载入**并且**镜头正在观察这里（界面面板、输入据此判断）。模拟推进不看它（FGR-BASE-021）。</summary>
        public bool IsActive => IsLoaded && WorldView.IsObserved(SiteId);

        /// <summary>FG0-ARCH-01：暂停属于整个世界（<see cref="GameClock"/>）。</summary>
        public bool IsPaused => GameClock.Paused;
        public bool IsWiped => _wipeResolved;
        /// <summary>ER6-REGION-01：撤离确认面板开关——与 <see cref="FracturedCityController.IsEvacPanelOpen"/>
        /// 同一定位。</summary>
        public bool IsEvacPanelOpen { get; private set; }
        public void SetEvacPanelOpen(bool open) => IsEvacPanelOpen = open;

        private GameObject _root;
        private readonly GameLogic.View.GroundLootVisuals _lootVisuals = new GameLogic.View.GroundLootVisuals();

        /// <summary>FG8-LOOT-03：地上战利品的地面外观（自检读点）。</summary>
        public GameLogic.View.GroundLootVisuals LootVisuals => _lootVisuals;
        private Camera _camera;
        /// <summary>FG0-ARCH-01：镜头归全局镜头管理器（<see cref="WorldView"/>）；本地点被观察时借用。</summary>
        private CameraDirector _cameraDirector => IsActive && WorldView.Director.IsBound ? WorldView.Director : null;
        private WorldCameraProfile _cameraProfile;

        /// <summary>FG0-UX-01：通知“定位”要让当前区域的镜头飞到事件位置（只读访问，不改所有权）。</summary>
        public CameraDirector CameraDirector => _cameraDirector;
        /// <summary>本地点机器的逻辑句柄（战斗内核单位的门面，不是表现对象；FG0-ARCH-03）。</summary>
        private readonly List<HomeValleyMachineMarker> _machineMarkers = new List<HomeValleyMachineMarker>(5);
        /// <summary>FG0-ARCH-03：本地点的战斗内核（机器、敌人、首领主核心的逐单位逻辑都在里面）。</summary>
        private CombatSite _combat;
        private Nav.LocalSiteNavAdapter _localNav;
        private readonly List<float4> _baseStaticBlockers = new List<float4>(64);
        private readonly List<(Vector2 Position, float Radius)> _baseObstacles = new List<(Vector2, float)>(64);
        private readonly List<(Vector2 Position, float Radius)> _baseAnchorObstacles = new List<(Vector2, float)>(32);
        private int _coreGateAppliedState = -1;
        private int _localNavMinX = -40;
        private int _localNavMaxX = 40;
        private FoundryOutpostCombatRules _combatRules;
        private RegionSquadCommandContext _squadCtx;
        /// <summary>上一次与内核对账时的敌人记录数组（首领初始化 / 召唤会替换数组；引用变了才对账，O(1) 判定）。</summary>
        private RegionEnemyRecord[] _lastRoster;
        public CombatSite Combat => _combat;
        private HomeValleyMachineMarker _selected;
        private HomeValleyMachineMarker _possessed;
        private bool _wipeResolved;
        /// <summary>FG0-ARCH-03：全灭检测里“记录侧还有存活机器”的缓存，按 <see cref="MachineRegistry.RosterRevision"/> 失效
        /// （名册没变的步不再逐台扫描记录，O(1)）。</summary>
        private int _wipeRosterRevision = int.MinValue;
        private bool _wipeRecordAlive;

        // FG0-ARCH-03：核心门三灯的输入快照。三灯要逐台机器解析当前蓝图（O(机器数)，还有分配），只在输入变化时重算：
        // 机器名册版本号（存活 / 地点 / 改造）、解锁表、事件账本（熔穿过载充能）、蓝图表、地点记录表都是整体替换的数组，按引用比较即可。
        private int _gateRosterRevision = int.MinValue;
        private object _gateStateRef;
        private object _gateUnlockRef;
        private object _gateLedgerRef;
        private object _gateBlueprintsRef;
        private object _gateRegionsRef;

        /// <summary>自检用：核心门三灯真正重算（O(机器数)）的次数；输入没变的步不增加。</summary>
        public int CoreGateRecomputeCount { get; private set; }

        public const float InteractRange = 3f;

        /// <summary>暂停 / 继续整个世界（FG0-ARCH-01：统一时钟）。</summary>
        public void SetPaused(bool paused) => GameClock.SetPaused(paused);

        public readonly RegionSquadCommandSystem SquadCommands = new RegionSquadCommandSystem();
        public readonly RegionControlSystem Control = new RegionControlSystem();
        public readonly RegionInteractionSystem Interact = new RegionInteractionSystem();
        private Vector2 _lastFacing = new Vector2(1f, 0f);
        private const float AttackRange = 7f;

        private List<(Vector2 Position, float Radius)> _obstacles;
        /// <summary>FG9-ACT1-01（DEBT-FG0ARCH01-01）：本地点的生成内容（星球真实地形的障碍、领地驻军、熔渣热区）；旧世界为 null（Demo 原样）。</summary>
        private SiteGenContent _siteGen;
        public SiteGenContent SiteGen => _siteGen;

        public void Enter(IEnumerable<int> expeditionLogicIds, bool resume)
        {
            if (IsLoaded)
            {
                Log.Warning("[FoundryOutpostController] Enter 被重复调用，忽略（已处于激活状态）。");
                return;
            }

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                Log.Error("[FoundryOutpostController] 没有活动战役（CampaignSession.Current 为空），拒绝进入铸造前哨。");
                return;
            }

            FoundryOutpostRegion.EnsureRegionRecordSeeded(state);
            RegionRecord region = FoundryOutpostRegion.Find(state);
            if (region == null || region.State == RegionState.Locked)
            {
                Log.Error("[FoundryOutpostController] 铸造前哨尚未解锁（跨派系蓝图未保存/ERC-003 未改造），拒绝进入。");
                return;
            }

            FoundryOutpostRegion.EnsureEnemiesSeeded(state);
            // FG9-ACT1-01（DEBT-FG0ARCH01-01）：领地驻军据点按当前驻军播种成本地点的敌人（读档续玩时已在存档里，不重复）。
            SiteGarrisonService.SeedOnEnter(state, FoundryOutpostLayout.RegionId);
            if (region.State == RegionState.Available)
            {
                region.State = RegionState.Active;
            }
            FoundryOutpostRegion.RecoveryLockerCheck(state);
            FoundryOutpostRegion.RecomputeCoreGate(state);

            TransportMachinesIn(state, expeditionLogicIds);
            RegisterAllRegionMachineLoadouts(state);
            state.CurrentRegionId = FoundryOutpostLayout.RegionId;

            _baseAnchorObstacles.Clear();
            foreach (FoundryOutpostLayout.Anchor anchor in FoundryOutpostLayout.AllAnchors())
            {
                if (!IsSolidObstacleAnchor(anchor.Id)) continue;
                _baseAnchorObstacles.Add((anchor.Position, anchor.ClearanceRadius));
            }
            _obstacles = new List<(Vector2 Position, float Radius)>(_baseAnchorObstacles);
            // FG9-ACT1-01：地点外圈是星球上这片领地的真实地形——悬崖 / 水面成为障碍（挡路、挡视线，与 Demo 锚点的净空同一套避障）。
            _siteGen = SiteGenLayout.For(state, FoundryOutpostLayout.RegionId);
            if (_siteGen != null)
            {
                foreach (Vector3 o in _siteGen.Obstacles)
                {
                    _obstacles.Add((new Vector2(o.x, o.y), o.z));
                }
            }

            // FG0-ARCH-03：机器与敌人进本地点的战斗内核（读档时从快照恢复；新派遣按记录建）。表现对象只在被观察时建（SetObserved）。
            OpenCombat(state, resume);
            SetupCameraProfile();
            SetupSquadCommands();
            SetupControlSystem();
            SetupInteraction();

            IsLoaded = true;
            // FG0-UX-01（FGR-UX-020 定位）：机器实时位置由 WorldSimulation.LivePosition 统一向各地点查询。
            _wipeResolved = false;
            _wipeRosterRevision = int.MinValue;
            _gateRosterRevision = int.MinValue;
            _gateStateRef = null;

            SaveResult saveResult = CampaignAutoSaveService.SaveAuto(SaveReason.ExpeditionDepartConfirm);
            if (!saveResult.Success)
            {
                Log.Warning($"[FoundryOutpostController] ExpeditionDepartConfirm 自动存档未成功：" +
                    $"{saveResult.Outcome} {saveResult.Message}");
            }

            Log.Info($"[FoundryOutpostController] 已进入铸造前哨外围（resume={resume}），机器 {_machineMarkers.Count} 台。");
        }

        private static void TransportMachinesIn(CampaignState state, IEnumerable<int> logicIds)
        {
            if (logicIds == null)
            {
                return;
            }
            Vector2 spawnBase = FoundryOutpostLayout.EntryEvac.Position;
            int i = 0;
            foreach (int logicId in logicIds)
            {
                if (!MachineRegistry.TryGetRecord(logicId, out MachineRecord record) || !record.IsAlive)
                {
                    continue;
                }
                if (record.RegionId == FoundryOutpostLayout.RegionId)
                {
                    i++;
                    continue;
                }
                CombatSites.ExportMachine(logicId); // FG0-ARCH-03：热量 / 冷却随机器走，不因换地点清零。
                MachineRegistry.MoveToRegion(record, FoundryOutpostLayout.RegionId);
                Vector2 offset = new Vector2((i % 3 - 1) * 2.5f, -1f - (i / 3) * 2.5f);
                record.WorldPosition = spawnBase + offset;
                i++;
            }
        }

        private static void RegisterAllRegionMachineLoadouts(CampaignState state)
        {
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null || !m.IsAlive || m.RegionId != FoundryOutpostLayout.RegionId || string.IsNullOrEmpty(m.BlueprintId))
                {
                    continue;
                }
                CircuitOpResult result = MachineLoadoutRegistry.Register(state, m.LogicId, m.BlueprintId, m.BlueprintVersion);
                if (!result.Success)
                {
                    Log.Warning($"[FoundryOutpostController] 机器 {m.LogicId} 装配登记失败：{result.Message}");
                }
            }
        }

        // ── FG0-ARCH-01：世界地点（IWorldSite）──────────────────────────────────

        public string SiteId => FoundryOutpostLayout.RegionId;
        public WorldSurfaceKind SurfaceKind => WorldSurfaceKind.LegacyRegion;
        public WorldCameraProfile CameraProfile => _cameraProfile;
        public Vector2? LivePosition(int logicId) => FindMachineMarkerPosition(logicId);

        public int LiveMachineCount => _combat != null ? _combat.CountAliveMachines() : 0;

        /// <summary>“飞到远征地点”的落点：存活机器的中心（内核位置）；全灭时取镜头起始点。</summary>
        public Vector2 DefaultFocus =>
            _combat != null && _combat.TryMachineCentroid(out Vector2 c)
                ? c
                : FoundryOutpostLayout.CameraFocusStart;

        /// <summary>FG0-ARCH-01：镜头观察 / 离开本地点。离开时释放接入、收起撤离确认；表现对象隐藏不销毁，模拟照常推进。</summary>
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
                IsEvacPanelOpen = false;
                // FG0-ARCH-03（DEBT-FG0ARCH01-03）：不被观察时不保留任何表现对象，模拟照常在内核里跑。
                DestroyVisuals();
                SquadCommands.ReleaseVisuals();
                _combat?.ReleaseRender();
                return;
            }
            if (_root == null && state != null)
            {
                BuildVisuals(state);
            }
            if (state != null)
            {
                SyncWorldVisuals(state);
            }
        }

        /// <summary>FG0-ARCH-01：镜头在这里时每帧——玩家输入（选择、下令、接入、交互）与画面对账。</summary>
        public void FrameUpdate(float realDt, float frameScaledDt)
        {
            if (!IsLoaded)
            {
                return;
            }
            bool paused = GameClock.Paused;
            // ER5-CTL-01：经 Control.ReleaseToStrategy 统一处理（取消 Move/Attack 残留命令、发布 RegionControlledUnitChangedSignal）。
            if (_cameraDirector != null && _cameraDirector.Mode == ViewMode.Strategy && _possessed != null)
            {
                Control.ReleaseToStrategy();
            }
            // ER5-CMD-01：战略暂停下仍要能选人/排队命令。
            SquadCommands.TickInput(paused);
            HandleSelectionClick();
            HandleDirectControl(frameScaledDt);
            Interact.Tick(GameClock.FrameStepSeconds); // FG3-LOG-09（DEBT-FG0ARCH01-09）：按本帧实际模拟的步推进，与帧率无关；ER5-INT-01：候选/进度推进——暂停时为 0，进度天然冻结。

            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            if (!paused)
            {
                // FG1-SIG-06（FGR-SIG-070）：接入本身与接入时长不再计入暴露（Demo“远征直控每 30 秒 +5”已删除）。
                // ER5-CTL-01：干扰宽限与受控机死亡回弹（在本帧全部模拟步之后，敌人本帧打死受控机能在同一帧被侦测到）。
                Control.Tick(GameClock.FrameStepSeconds); // FG3-LOG-09：失联宽限按模拟步推进（与帧率无关）
            }
            // FG0-ARCH-03：表现对象按内核位置插值（一次 Burst 作业）+ 实例化绘制（常数次调用，与单位数无关）。
            GameLogic.View.SeizeViews.FrameUpdate(_combat, _root != null ? _root.transform : null); // FG12-EVT-03：被夺控机器的故障特效与红色信号标记（O(夺控数)）
            _combat?.FrameRender(_camera, GameClock.StepAlpha);
            ApplyPlanetGroundPostRender();
            SyncWorldVisuals(state);
        }

        /// <summary>FG0-ARCH-01：一个固定模拟步。由 <see cref="WorldSimulation"/> 调用——**无论镜头在不在这里都执行**
        /// （玩家看着家园时，远征队照样在打仗、敌人照样在巡逻；FGR-BASE-021）。本方法不得读取观察状态。</summary>
        public void SimStep(float dt)
        {
            if (!IsLoaded)
            {
                return;
            }
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return;
            }
            SquadCommands.TickSim(dt);
            Env.SlagHeatService.SiteStep(state, _siteGen); // FG9-ACT1-01：信号所在的机器第一次进入某片地点熔渣热区时提示一次
            RecomputeCoreGateIfInputsChanged(state);
            TickCoreZoneEntry(state);
            FoundryOutpostCoreBoss.Tick(state, dt); // 首领阶段状态机（O(1)）；主核心开火在内核里。
            // FG9-FAC-02（FGR-FAC-006 场地边界）：机器全部离开核心区超过 20 秒 → 主核心复位并恢复本阶段耐久（内核 O(机器) 查询，Burst 外两次常数调用）。
            if (_combat != null && FoundryOutpostCoreBoss.TickArena(state, dt, _combat.CountAliveMachines() > 0,
                    _combat.AnyMachineBeyondY(FoundryOutpostLayout.CoreGateBlockLineY)))
            {
                foreach (string id in new[] { FoundryOutpostLayout.CoreNode1Id, FoundryOutpostLayout.CoreNode2Id, FoundryOutpostLayout.MainCoreId })
                {
                    RegionEnemyRecord rec = FoundryOutpostRegion.FindEnemy(state, id);
                    if (rec != null)
                    {
                        _combat.SyncEnemyFromRecord(rec);
                    }
                }
            }
            SyncEnemyRosterIfChanged(state);          // 首领初始化 / 召唤替换了记录数组时才对账。
            CombatDemoContent.SyncBossFlags(_combat, state); // 阶段 → 内核标志（O(3)）。
            FoundryOutpostRegion.TickEnemies(state, dt); // 警戒值衰减（O(1)）。
            // FG0-ARCH-03：机器移动与编队命令、重炮散热、护甲机 / 步进炮 / 维修机 / 干扰支援 / 主核心的 AI 与攻击、兴趣点发现——全部在战斗内核的一步里（Burst）。
            _localNav?.Step(_combat);
            _combat?.Step(dt, GameClock.GameSeconds);
            TickWipeDetection(state);
        }

        /// <summary>ER7-CORE-01："进入前存安全档"——首次有任意区域机器越过核心分区封锁线（门已解锁，
        /// Boss 尚未初始化）时触发一次 <see cref="SaveReason.BossEngageEnter"/> 自动档，再
        /// <see cref="FoundryOutpostCoreBoss.EnsureInitialized"/>。不限直控，编队 Move 命令把机器带
        /// 进去同样触发——两条穿越路径（直控 WASD/编队 Move）都要能触发首次进场，不只认直控。</summary>
        /// <summary>FG0-ARCH-03：每步刷新 <see cref="RegionRecord.CoreGateUnlocked"/>（Demo 每帧整套重算）——输入没变时 O(1) 跳过，
        /// 结果与每步重算相同（自检“核心门三灯按输入变化重算”对照）。进场时仍整套重算一次。</summary>
        private void RecomputeCoreGateIfInputsChanged(CampaignState state)
        {
            if (_gateRosterRevision == MachineRegistry.RosterRevision && ReferenceEquals(_gateStateRef, state)
                && ReferenceEquals(_gateUnlockRef, state.UnlockedContentIds) && ReferenceEquals(_gateLedgerRef, state.EventLedger)
                && ReferenceEquals(_gateBlueprintsRef, state.BlueprintRecords) && ReferenceEquals(_gateRegionsRef, state.RegionRecords))
            {
                return;
            }
            _gateRosterRevision = MachineRegistry.RosterRevision;
            _gateStateRef = state;
            _gateUnlockRef = state.UnlockedContentIds;
            _gateLedgerRef = state.EventLedger;
            _gateBlueprintsRef = state.BlueprintRecords;
            _gateRegionsRef = state.RegionRecords;
            CoreGateRecomputeCount++;
            FoundryOutpostRegion.RecomputeCoreGate(state);
            RegionRecord region = FoundryOutpostRegion.Find(state);
            if (region != null)
            {
                SyncCoreGateBlocking(region.CoreGateUnlocked);
            }
        }

        private void SyncCoreGateBlocking(bool unlocked)
        {
            int want = unlocked ? 1 : 0;
            if (_coreGateAppliedState == want) return;
            _coreGateAppliedState = want;

            _obstacles.Clear();
            _obstacles.AddRange(_baseObstacles);
            var blockers = new List<float4>(_baseStaticBlockers.Count + 1);
            blockers.AddRange(_baseStaticBlockers);
            if (!unlocked)
            {
                Vector2 gp = FoundryOutpostLayout.CoreGate.Position;
                float gr = FoundryOutpostLayout.CoreGate.ClearanceRadius;
                _obstacles.Add((gp, gr));
                blockers.Add(new float4(gp.x, gp.y, gr, 0f));
            }
            _combat?.SetObstacles(CombatDemoContent.Obstacles(_obstacles));
            _combat?.SetStaticBlockers(blockers);
            // 锁门时封锁整条 CoreGateBlockLineY 横带防从两侧绕门撞钳制线；解锁后立即整条清空
            _localNav?.SetHorizontalGateBand(
                _localNavMinX,
                _localNavMaxX,
                FoundryOutpostLayout.CoreGateBlockLineY + 1.0f,
                halfThickness: 1.0f,
                blocked: !unlocked);
        }

        private void TickCoreZoneEntry(CampaignState state)
        {
            RegionRecord region = FoundryOutpostRegion.Find(state);
            if (region == null || !region.CoreGateUnlocked || FoundryOutpostCoreBoss.IsInitialized(region))
            {
                return;
            }
            bool anyCrossed = _combat != null && _combat.AnyMachineBeyondY(FoundryOutpostLayout.CoreGateBlockLineY);
            if (!anyCrossed)
            {
                return;
            }
            if (_bossEngagePending)
            {
                return;
            }
            // FG0-ARCH-01 修复（ERD-SAV-002“自动档不得在事务半提交中写入”）：本方法在模拟步中途执行（家园已推进本步、
            // 队伍与时钟还没推进）。存档 + Boss 初始化一起排到本步整步提交之后，存档里的时钟与各地点状态落在同一步；
            // Boss 从下一步开始计时（晚 1 个固定步），读档后越线检测会同样再触发一次，行为一致。
            _bossEngagePending = true;
            WorldSim.WorldSimulation.RunAfterStep(() =>
            {
                _bossEngagePending = false;
                CampaignState current = CampaignSession.Current;
                RegionRecord currentRegion = current != null ? FoundryOutpostRegion.Find(current) : null;
                if (!IsLoaded || currentRegion == null || FoundryOutpostCoreBoss.IsInitialized(currentRegion))
                {
                    return;
                }
                SaveResult saveResult = CampaignAutoSaveService.SaveAuto(SaveReason.BossEngageEnter);
                if (!saveResult.Success)
                {
                    Log.Warning($"[FoundryOutpostController] BossEngageEnter 自动存档未成功（{saveResult.Outcome} " +
                        $"{saveResult.Message}），仍继续初始化 Boss 战（不因存档失败卡住玩家，下次自然存档点会补上）。");
                }
                FoundryOutpostCoreBoss.EnsureInitialized(current, currentRegion);
            });
        }

        private bool _bossEngagePending;

        private void TickWipeDetection(CampaignState state)
        {
            if (_wipeResolved || _machineMarkers.Count == 0)
            {
                return;
            }
            // 内核存活计数（AOT）+ 记录侧存活（只在机器名册版本号变化后重扫一次，平时 O(1)）。
            bool kernelAlive = _combat != null && _combat.CountAliveMachines() > 0;
            if (kernelAlive && _wipeRosterRevision != MachineRegistry.RosterRevision)
            {
                _wipeRosterRevision = MachineRegistry.RosterRevision;
                _wipeRecordAlive = MachineRegistry.AllRecords.Any(m => m != null && m.RegionId == FoundryOutpostLayout.RegionId && m.IsAlive);
            }
            bool anyAlive = kernelAlive && _wipeRecordAlive;
            if (anyAlive)
            {
                return;
            }
            int carriedLost = Economy.BlackBoxService.CarriedNonBoxItems(state); // FG5-RND-06：结算前数一下会遗失的关键物（黑匣子不算，它掉在原地）
            FoundryOutpostRegion.ResolveExtraction(state, Array.Empty<int>());
            _wipeResolved = true;
            Log.Info("[FoundryOutpostController] 全灭：区域内所有机器阵亡，已结算携带中的关键物为 Lost（黑匣子掉在原地）。");
            // ER8-CONTENT-01 AC-AUD-001 失败 & DEBT-FG0UX01-12：全灭结算的唯一一次性边沿（_wipeResolved），定位到阵亡成员或地点入口。
            // FG5-RND-06：字幕区分“携带中的关键物遗失”与“黑匣子留在原地、下次远征可以再取”（文本键，两样都没有时只显示默认正文）。
            Vector2 wipePos = FoundryOutpostLayout.EntryEvac.Position;
            MachineRecord fallen = MachineRegistry.AllRecords.LastOrDefault(m => m != null && m.RegionId == FoundryOutpostLayout.RegionId);
            if (fallen != null)
            {
                wipePos = fallen.WorldPosition;
            }
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.ExpeditionWiped, wipePos,
                Economy.BlackBoxService.WipeDetail(state, FoundryOutpostLayout.RegionId, carriedLost));
        }

        /// <summary>撤离结算数据层——同 <see cref="FracturedCityController.Exit"/> 在 ER5-RETURN-01 补 UI
        /// 之前的裸实现（ER6-REGION-01 将在此之上加撤离确认面板/封锁门三灯）。</summary>
        public void Exit(bool evacuateSuccess)
        {
            if (!IsLoaded)
            {
                return;
            }
            _localNav?.Dispose();
            _localNav = null;
            _coreGateAppliedState = -1;

            CampaignState state = CampaignSession.Current;
            if (state != null)
            {
                // FG0-ARCH-03：内核随后释放——积压的玩法事件（大量同时阵亡时跨步排队的阵亡、掉落、反馈）先全部结算，不随队列丢掉。
                _combat?.FlushPendingEvents();
                SyncLiveStateBackToRecords();
                if (evacuateSuccess && !_wipeResolved)
                {
                    List<int> survivors = MachineRegistry.AllRecords
                        .Where(m => m != null && m.RegionId == FoundryOutpostLayout.RegionId && m.IsAlive)
                        .Select(m => m.LogicId).OrderBy(id => id).ToList();
                    // FG8-EXP-05（FGR-EXP-031 / 050）：幸存者携带的关键物跟着机器走回家园、到家才带回（deliverSurvivors: false）；没能撤离的按 D-13 掉在原地。
                    FoundryOutpostRegion.ResolveExtraction(state, survivors, deliverSurvivors: false);
                    foreach (int logicId in survivors)
                    {
                        if (MachineRegistry.TryGetRecord(logicId, out MachineRecord record))
                        {
                            MachineRegistry.MoveToRegion(record, HomeValleyLayout.RegionId);
                            // FG8-EXP-05：出现在星球上的地点入口（锚点旁三台一排），随后沿地形走回家园（ExpeditionMarchService.BeginReturnFromSite）。
                            record.WorldPosition = ExpeditionMarchService.ExitPosition(state, SiteId, survivors.IndexOf(logicId));
                        }
                    }
                }
            }

            if (state != null && evacuateSuccess && state.CurrentRegionId == FoundryOutpostLayout.RegionId)
            {
                // FG0-ARCH-01：远征结束，世界的“当前远征地点”回到家园（读档恢复按它决定观察哪里）。
                state.CurrentRegionId = HomeValleyLayout.RegionId;
            }
            DestroyVisuals();
            SquadCommands.ReleaseVisuals();
            // FG0-ARCH-03：远征结束（或整个世界卸载），本地点的战斗内核释放；存档里的快照随之删除（记录已写回）。
            CombatSites.Close(SiteId, state, dropRecord: true);
            _combat = null;
            _lastRoster = null;
            _machineMarkers.Clear();
            // FG0-ARCH-01：镜头归全局镜头管理器；观察中的地点被卸载时它会自动回到家园（WorldView.FrameEnd）。
            _possessed = null;
            _selected = null;
            SquadCommands.Unbind();
            Control.Unbind();
            Interact.Unbind();
            IsLoaded = false;
            Log.Info($"[FoundryOutpostController] 已退出铸造前哨外围（evacuateSuccess={evacuateSuccess}）。");
        }

        /// <summary>FG0-UX-01：暂停菜单“保存并返回主菜单”存档前调用——只写回实时状态，不卸载区域。</summary>
        private Vector2? FindMachineMarkerPosition(int logicId) =>
            _combat != null && _combat.TryGetMachinePosition(logicId, out Vector2 p) ? p : (Vector2?)null;

        public void SyncLiveStateForSave()
        {
            if (IsLoaded)
            {
                SyncLiveStateBackToRecords();
            }
        }

        /// <summary>内核实时状态写回记录（机器位置 / 热量 / 冷却、敌人位置 / 血量 / 计时、标记）。内核快照本身由 CombatSites.WriteTo 写。</summary>
        private void SyncLiveStateBackToRecords()
        {
            CampaignState state = CampaignSession.Current;
            if (_combat == null || _combat.IsDisposed || state == null)
            {
                return;
            }
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker != null)
                {
                    _combat.ExportMachine(marker.LogicId, includePosition: true);
                }
            }
            _combat.ExportEnemies(state);
            _combat.ExportMarks(FoundryOutpostRegion.Find(state), GameClock.GameSeconds);
        }

        // ── 交互挂载点 ────────────────────────────────────────────────────

        private bool TryFindNearbyMachine(Vector2 anchorPosition, out int logicId)
        {
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker == null)
                {
                    continue;
                }
                if (Vector2.Distance(marker.Position, anchorPosition) <= InteractRange)
                {
                    logicId = marker.LogicId;
                    return true;
                }
            }
            logicId = 0;
            return false;
        }

        public FoundryOutpostRegion.ActionResult TryInteractCrate(string crateId)
        {
            Vector2 position = crateId switch
            {
                FoundryOutpostLayout.Crate1Id => FoundryOutpostLayout.Crate1.Position,
                FoundryOutpostLayout.Crate2Id => FoundryOutpostLayout.Crate2.Position,
                FoundryOutpostLayout.Crate3Id => FoundryOutpostLayout.Crate3.Position,
                _ => Vector2.zero,
            };
            if (!TryFindNearbyMachine(position, out _))
            {
                return FoundryOutpostRegion.ActionResult.Fail(GameText.Get("foundry.ctl.no_machine_is_in"));
            }
            return FoundryOutpostRegion.TryOpenCrate(CampaignSession.Current, crateId);
        }

        public FoundryOutpostRegion.ActionResult TryInteractTechCache(string cacheId)
        {
            Vector2 position = cacheId switch
            {
                FoundryOutpostLayout.ArmorCacheId => FoundryOutpostLayout.ArmorCache.Position,
                FoundryOutpostLayout.HeatSinkCacheId => FoundryOutpostLayout.HeatSinkCache.Position,
                FoundryOutpostLayout.ArmorPierceCacheId => FoundryOutpostLayout.ArmorPierceCache.Position,
                _ => Vector2.zero,
            };
            if (!TryFindNearbyMachine(position, out _))
            {
                return FoundryOutpostRegion.ActionResult.Fail(GameText.Get("foundry.ctl.no_machine_is_in_2"));
            }
            return FoundryOutpostRegion.TryOpenTechCache(CampaignSession.Current, cacheId);
        }

        public FoundryOutpostRegion.ActionResult TryCollectNearestQuestItem(string salvageInstanceId)
        {
            CampaignState state = CampaignSession.Current;
            RegionQuestItemRecord item = FoundryOutpostRegion.FindQuestItem(state, salvageInstanceId);
            if (item == null || item.State != RegionQuestItemState.OnGround)
            {
                return FoundryOutpostRegion.ActionResult.Fail(GameText.Get("foundry.ctl.that_item_is_not"));
            }
            if (!TryFindNearbyMachine(item.Position, out int logicId))
            {
                return FoundryOutpostRegion.ActionResult.Fail(GameText.Get("foundry.ctl.no_machine_is_in_3"));
            }
            return FoundryOutpostRegion.TryCollectQuestItem(state, salvageInstanceId, logicId);
        }

        // ── 选中/直控 ─────────────────────────────────────────────────────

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

        public bool IsMachineDirectControlled(int logicId) => _possessed != null && _possessed.LogicId == logicId;
        public int? PossessedMachineLogicId => _possessed != null ? _possessed.LogicId : (int?)null;
        public bool RequestDirectView() => _cameraDirector != null && _cameraDirector.RequestDirect();

        private void HandleSelectionClick()
        {
            if (_camera == null || SquadCommands.ConsumedClickThisFrame || !InputRouter.GetMouseButtonUp(0, InputScope.Strategy))
            {
                return;
            }
            if (!InputRouter.TryGetPointer(InputScope.Strategy, out Vector3 pointer))
            {
                return;
            }
            // 常规 RTS 手感：左键点机器＝选中（Shift＝加选 / 减选），左键点空地＝取消选中；移动 / 攻击在右键上（SquadCommands）。
            bool additive = InputRouter.Reader.GetKey(KeyCode.LeftShift) || InputRouter.Reader.GetKey(KeyCode.RightShift);
            Ray ray = _camera.ScreenPointToRay(pointer);
            HomeValleyMachineMarker marker = Physics.Raycast(ray, out RaycastHit hit, 500f)
                ? hit.collider.GetComponent<MachineView>()?.Marker
                : null;
            if (marker != null)
            {
                _selected?.SetSelected(false);
                _selected = marker;
                _selected.SetSelected(true);
                SquadCommands.SelectSingle(marker.LogicId, additive);
            }
            else if (!additive)
            {
                _selected?.SetSelected(false);
                _selected = null;
                SquadCommands.ClearSelection();
            }
        }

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

            float x = 0f, z = 0f;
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
                _lastFacing = new Vector2(x, z).normalized;
            }
            // FG0-ARCH-03：直控输入交给内核（模拟步里按机器速度移动并按封锁线钳制；暂停时不走步）。
            _possessed.SetDirectInput(new Vector2(x, z));
            UpdateDirectClamp();

            if (InputRouter.GetMouseButtonDown(0, InputScope.Direct) &&
                InputRouter.TryGetPointer(InputScope.Direct, out Vector3 aimPointer))
            {
                TryDirectAttackEnemy(aimPointer);
            }
        }

        /// <summary>ER6-REGION-01 / ER7-CORE-01：直控的两重物理钳制（门锁定挡“进”：y 上限 = 封锁线；Phase2 区域封锁挡“出”：y 下限 = 封锁线）。
        /// 钳制在内核的直控移动里做（同一步内生效，不产生可感知的“穿模一下”），这里每帧只写两个数（O(1)）。</summary>
        private void UpdateDirectClamp()
        {
            CampaignState state = CampaignSession.Current;
            RegionRecord region = state != null ? FoundryOutpostRegion.Find(state) : null;
            double maxY = region != null && !region.CoreGateUnlocked ? FoundryOutpostLayout.CoreGateBlockLineY : CombatConst.NoClamp;
            double minY = region != null && region.CoreLockoutActive ? FoundryOutpostLayout.CoreLockoutLineY : -CombatConst.NoClamp;
            // FG9-ACT1-01 修复轮：直控的机器在外圈（Demo 核心区宽度之外、外圈上沿以下）时，y 上限 = 外圈上沿（核心区两侧的禁区开不进去）。
            if (_siteGen != null && _possessed != null)
            {
                Vector3 at = _possessed.Position3;
                if (Mathf.Abs(at.x) > _siteGen.Row.DemoHalfX && at.z <= _siteGen.OuterMaxY + 0.05f)
                {
                    maxY = Math.Min(maxY, _siteGen.OuterMaxY);
                }
            }
            _combat?.SetDirectClamp(minY, maxY);
        }

        private void TryDirectAttackEnemy(Vector3 screenPointer)
        {
            if (_camera == null || _possessed == null)
            {
                return;
            }

            Ray ray = BinGames.Sim.ViewOrigin.WorldRay(_camera, screenPointer);
            if (!GameLogic.View.Presentation.Art.PlanetGroundSampler.TryWorldRayToPlanetGround(ray, out Vector3 worldPoint))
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

            string target = FoundryOutpostRegion.TryFindEnemyInAim(state, origin, aimDir);
            if (target == null)
            {
                Log.Info("[FoundryOutpostController] 直控攻击：瞄准方向/射程内没有可命中的敌人。");
                return;
            }

            FoundryOutpostRegion.TryAttackEnemy(state, _possessed.LogicId, target, state.RandomSeed,
                isAiSource: false, attackerPosition: origin);
        }

        // ── 敌人 AI 传感器数据 / 视线判定 ─────────────────────────────────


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

        private void OnControlPossessCommitted(int logicId)
        {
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

        private void SetupControlSystem()
        {
            Control.Bind(new RegionControlContext
            {
                RegionId = FoundryOutpostLayout.RegionId,
                Markers = _machineMarkers,
                GetPossessed = () => _possessed,
                SetPossessed = SetPossessedMarker,
                IsCameraTransitioning = () => _cameraDirector != null && _cameraDirector.Mode == ViewMode.Transition,
                // FG9-DATA-01（FG-GAP-049）：干扰机按职能自带干扰场（反制“干扰支援”调来的那台在这里真的干扰信号）。
                IsPositionJammed = pos => EnemyJamFields.IsJammed(CampaignSession.Current, FoundryOutpostLayout.RegionId, pos),
                SquadCommands = SquadCommands,
                OnPossessCommitted = OnControlPossessCommitted,
                OnReleased = null,
                FallbackAnchor = () => FoundryOutpostLayout.EntryEvac.Position,
                JamGraceSeconds = 2f,
            });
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

        private void SetupInteraction()
        {
            Interact.Bind(new RegionInteractContext
            {
                GetPossessed = () => _possessed,
                GateCheck = () => InputRouter.ModalUiOpen ? RegionInteractFailure.ModalBlocked : RegionInteractFailure.None,
                BuildCandidates = BuildInteractCandidates,
                GetFacing = () => _lastFacing,
                Obstacles = _obstacles,
            });
        }

        private List<RegionInteractCandidate> BuildInteractCandidates()
        {
            var list = new List<RegionInteractCandidate>(8);
            CampaignState state = CampaignSession.Current;
            if (state == null || _possessed == null)
            {
                return list;
            }
            RegionRecord region = FoundryOutpostRegion.Find(state);

            AddCrateCandidate(list, region, FoundryOutpostLayout.Crate1Id, FoundryOutpostLayout.Crate1.Position);
            AddCrateCandidate(list, region, FoundryOutpostLayout.Crate2Id, FoundryOutpostLayout.Crate2.Position);
            AddCrateCandidate(list, region, FoundryOutpostLayout.Crate3Id, FoundryOutpostLayout.Crate3.Position);
            AddTechCacheCandidate(list, region, FoundryOutpostLayout.ArmorCacheId, FoundryOutpostLayout.ArmorCache.Position, GameText.Get("foundry.ctl.heavy_armor"));
            AddTechCacheCandidate(list, region, FoundryOutpostLayout.HeatSinkCacheId, FoundryOutpostLayout.HeatSinkCache.Position, GameText.Get("foundry.ctl.cooling_fins"));
            AddTechCacheCandidate(list, region, FoundryOutpostLayout.ArmorPierceCacheId, FoundryOutpostLayout.ArmorPierceCache.Position, GameText.Get("foundry.ctl.armor_piercing"));

            if (state.RegionQuestItems != null)
            {
                foreach (RegionQuestItemRecord item in state.RegionQuestItems)
                {
                    if (item.RegionId != FoundryOutpostLayout.RegionId || item.State != RegionQuestItemState.OnGround)
                    {
                        continue;
                    }
                    string salvageInstanceId = item.SalvageInstanceId;
                    bool isKeyItem = item.ContentId == FoundryOutpostLayout.CannonModuleContentId;
                    list.Add(new RegionInteractCandidate
                    {
                        Id = "quest:" + salvageInstanceId,
                        Category = RegionInteractCategory.LootLoad,
                        Position = item.Position,
                        HoldSeconds = 0.5f,
                        Priority = isKeyItem ? 25 : 18,
                        ActionVerb = GameText.Get("foundry.ctl.load"),
                        Validate = () =>
                        {
                            RegionQuestItemRecord q = FoundryOutpostRegion.FindQuestItem(CampaignSession.Current, salvageInstanceId);
                            return q == null || q.State != RegionQuestItemState.OnGround
                                ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("foundry.ctl.that_item_is_not"))
                                : RegionInteractResult.Ok();
                        },
                        Complete = () => ToInteractResult(TryCollectNearestQuestItem(salvageInstanceId), GameText.Get("foundry.ctl.item_loaded_into_the")),
                    });
                }
            }

            if (state.GroundItems != null)
            {
                foreach (GroundItemRecord item in state.GroundItems)
                {
                    if (item.RegionId != FoundryOutpostLayout.RegionId)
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
                        ActionVerb = GameText.Get("foundry.ctl.load"),
                        Validate = () =>
                        {
                            GroundItemRecord g = HomeValleyCargo.FindGroundItem(CampaignSession.Current, groundItemId);
                            return g == null
                                ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("foundry.ctl.the_ground_item_no"))
                                : RegionInteractResult.Ok();
                        },
                        Complete = () => CompleteLootLoad(groundItemId),
                    });
                }
            }

            // ER6-REGION-01：撤离确认——按住 E 只打开确认面板，真正的回城结算只在玩家在面板内点击
            // "确认撤离"后由 ExpeditionReturnService 执行，同 FracturedCityController 同一先例
            // （ER5-RETURN-01 类注释）。外围撤离点一直可用（DEMO-CONTENT-LOCK.md §4.2第3条）。
            if (!IsEvacPanelOpen)
            {
                list.Add(new RegionInteractCandidate
                {
                    Id = "evac:" + FoundryOutpostLayout.EntryEvacId,
                    Category = RegionInteractCategory.EvacConfirm,
                    Position = FoundryOutpostLayout.EntryEvac.Position,
                    HoldSeconds = 1f,
                    Priority = -10,
                    ActionVerb = GameText.Get("foundry.ctl.view_evacuation_list"),
                    Validate = () => RegionInteractResult.Ok(),
                    Complete = () =>
                    {
                        SetEvacPanelOpen(true);
                        return RegionInteractResult.Ok(GameText.Get("foundry.ctl.evacuation_list_opened"));
                    },
                });
            }

            // ER6-REGION-01：封锁门状态查看——"交互拒绝"这一重控制。锁定时给出缺项原因；解锁后仅
            // 确认状态（核心分区战斗内容属于 ER7-CORE-01，本 Story 不切场，见
            // FoundryOutpostRegion.CanEnterCoreZone 类注释）。
            list.Add(new RegionInteractCandidate
            {
                Id = "coregate:" + FoundryOutpostLayout.CoreGateId,
                Category = RegionInteractCategory.GateCheck,
                Position = FoundryOutpostLayout.CoreGate.Position,
                HoldSeconds = 0.5f,
                Priority = 5,
                ActionVerb = GameText.Get("foundry.ctl.view"),
                Validate = () =>
                {
                    FoundryOutpostRegion.ActionResult gate = FoundryOutpostRegion.CanEnterCoreZone(CampaignSession.Current);
                    return gate.Success
                        ? RegionInteractResult.Ok()
                        : RegionInteractResult.Fail(RegionInteractFailure.GateLocked, gate.FailureReason);
                },
                Complete = () =>
                {
                    FoundryOutpostRegion.ActionResult gate = FoundryOutpostRegion.CanEnterCoreZone(CampaignSession.Current);
                    return gate.Success
                        ? RegionInteractResult.Ok(GameText.Get("foundry.ctl.the_core_zone_blast"))
                        : RegionInteractResult.Fail(RegionInteractFailure.GateLocked, gate.FailureReason);
                },
            });

            return list;
        }

        private void AddCrateCandidate(List<RegionInteractCandidate> list, RegionRecord region, string crateId, Vector2 position)
        {
            bool looted = region?.LootedContainerIds != null && region.LootedContainerIds.Contains(crateId);
            if (looted)
            {
                return;
            }
            list.Add(new RegionInteractCandidate
            {
                Id = "crate:" + crateId,
                Category = RegionInteractCategory.LootLoad,
                Position = position,
                HoldSeconds = 1f,
                Priority = 12,
                ActionVerb = GameText.Get("ui.notify.open"),
                Validate = () =>
                {
                    RegionRecord r = FoundryOutpostRegion.Find(CampaignSession.Current);
                    return r?.LootedContainerIds != null && r.LootedContainerIds.Contains(crateId)
                        ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("foundry.ctl.this_crate_has_already"))
                        : RegionInteractResult.Ok();
                },
                Complete = () => ToInteractResult(TryInteractCrate(crateId),
                    GameText.Format("foundry.ctl.crate_opened_0_scrap", FoundryOutpostLayout.CrateScrapAmount)),
            });
        }

        private void AddTechCacheCandidate(List<RegionInteractCandidate> list, RegionRecord region, string cacheId, Vector2 position, string displayName)
        {
            bool looted = region?.LootedContainerIds != null && region.LootedContainerIds.Contains(cacheId);
            if (looted)
            {
                return;
            }
            list.Add(new RegionInteractCandidate
            {
                Id = "cache:" + cacheId,
                Category = RegionInteractCategory.WreckageSalvage,
                Position = position,
                HoldSeconds = 1.5f,
                Priority = 14,
                ActionVerb = GameText.Get("foundry.ctl.collect"),
                Validate = () =>
                {
                    RegionRecord r = FoundryOutpostRegion.Find(CampaignSession.Current);
                    return r?.LootedContainerIds != null && r.LootedContainerIds.Contains(cacheId)
                        ? RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("foundry.ctl.this_tech_cache_has"))
                        : RegionInteractResult.Ok();
                },
                Complete = () => ToInteractResult(TryInteractTechCache(cacheId), GameText.Format("foundry.ctl.0_tech_cache_collected", displayName)),
            });
        }

        private RegionInteractResult CompleteLootLoad(string groundItemId)
        {
            CampaignState state = CampaignSession.Current;
            if (state == null)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.NoControlledUnit, GameText.Get("foundry.ctl.no_active_foundry_outpost"));
            }
            HomeValleyCargo.HaulTicket ticket = HomeValleyCargo.TryReserveHaul(state, groundItemId);
            if (ticket == null)
            {
                return RegionInteractResult.Fail(RegionInteractFailure.TargetGone, GameText.Get("foundry.ctl.the_ground_item_no"));
            }
            HomeValleyCargo.StoreResult store = HomeValleyCargo.CommitHaul(state, ticket);
            if (!store.Success)
            {
                RegionInteractFailure failure = store.FailureReason != null && store.FailureReason.StartsWith("storage-full")
                    ? RegionInteractFailure.CargoFull
                    : RegionInteractFailure.TargetGone;
                return RegionInteractResult.Fail(failure, GameText.Get("foundry.ctl.load_failed") + store.FailureReason);
            }
            return RegionInteractResult.Ok(GameText.Get("foundry.ctl.loaded"));
        }

        private static RegionInteractResult ToInteractResult(FoundryOutpostRegion.ActionResult result, string successText)
        {
            return result.Success
                ? RegionInteractResult.Ok(successText)
                : RegionInteractResult.Fail(RegionInteractFailure.TargetGone, result.FailureReason);
        }

        private HomeValleyMachineMarker FindMarker(int logicId)
        {
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker.LogicId == logicId)
                {
                    return marker;
                }
            }
            return null;
        }

        // ── 相机 ──────────────────────────────────────────────────────────

        /// <summary>FG0-ARCH-01：本地点的镜头配置（与 Demo 逐值一致）；镜头本身由 <see cref="WorldView"/> 持有。
        /// 本地点仍是 Demo 的手工地图（独立表面、局部坐标），平移范围沿用方形边界（DEBT-FG0ARCH01-01）。</summary>
        private void SetupCameraProfile()
        {
            _camera = WorldView.EnsureCamera();
            _cameraProfile = new WorldCameraProfile
            {
                DirectAnchor = TryGetPossessedAnchor,
                EnsureDirectTarget = EnsureDirectTarget,
                // FG9-ACT1-01：有生成内容时方形平移范围放大到覆盖整个地点窗口（领地的这一块）；不用 DynamicBounds——跨地点飞跃（Tab）时会被它钳住。
                ArenaHalfExtent = _siteGen != null ? Mathf.Max(_siteGen.HalfX, Mathf.Max(Mathf.Abs(_siteGen.Center.y - _siteGen.HalfY), Mathf.Abs(_siteGen.Center.y + _siteGen.HalfY))) : FoundryOutpostLayout.CameraBoundsHalfExtentX,
                FollowOffset = new Vector3(0f, 40f, 0f),
                InitialStrategyOrthographicSize = FoundryOutpostLayout.CameraBoundsHalfExtentZ,
                InitialDirectOrthographicSize = 14f,
                StartFocus = FoundryOutpostLayout.CameraFocusStart,
                Background = new Color(0.09f, 0.08f, 0.06f),
            };
        }

        // ── 战略命令 ──────────────────────────────────────────────────────

        private void SetupSquadCommands()
        {
            _squadCtx = new RegionSquadCommandContext
            {
                Camera = _camera,
                Markers = _machineMarkers,
                VisualRoot = _root,
                IsDirectControlled = IsMachineDirectControlled,
                IsEligible = logicId => MachineRegistry.TryGetRecord(logicId, out MachineRecord rec) &&
                    rec.IsAlive && rec.RegionId == FoundryOutpostLayout.RegionId,
                CancelWorkIfAny = null,
                SafePoint = FoundryOutpostLayout.EntryEvac.Position,
                Obstacles = _obstacles,
                FindHostileNear = FindEnemyHostileNear,
                ResolveHostile = ResolveEnemyHostile,
                Site = _combat,
                // FG8-EXP-01（FG13）：连按两次编组键 → 镜头飞到编组中心。
                FlyCameraTo = p => { _cameraDirector?.FlyStrategyTo(new float2(p.x, p.y), GameLogic.View.CameraDirector.TransitionSeconds); },
                HostileUnit = id => _combat != null && _combat.TryGetEnemyUnit(id, out int u) ? u : 0,
                AttackRange = AttackRange,
                AttackCooldownSeconds = CombatSite.MachineAttackInterval, // fg.TbHomeTuning combat.machine.attack_interval（与即时命中武器的冷却同一个数）
                ClampDestination = ClampAgainstCoreGate,
            };
            SquadCommands.Bind(_squadCtx);
        }

        /// <summary>ER6-REGION-01："导航阻挡"这一重控制——编队 Move 命令的目的地不能越过核心分区
        /// 封锁线（门锁定时）。只钳制 Y 分量、保留 X（沿门前排队而不是被强行拉回中轴线），与
        /// <see cref="FoundryOutpostRegion.IsBeyondCoreGateLine"/> 同一判据。
        ///
        /// ── ER7-CORE-01 追加：Phase2 区域封锁（方向相反的第二条钳制）──
        /// 门锁定挡的是"进"（目的地 Y 上限），<see cref="RegionRecord.CoreLockoutActive"/> 挡的是
        /// "出"（目的地 Y 下限，不让编队 Move 命令把机器带出核心分区）——两条判据方向相反、互不冲突，
        /// 同一方法内先后各裁一次即可（不会同时触发，门解锁后才可能进入核心分区触发 Boss 战，此时
        /// CoreGateUnlocked 恒真，第一段判定天然不生效）。</summary>
        private Vector2 ClampAgainstCoreGate(Vector2 target)
        {
            CampaignState state = CampaignSession.Current;
            RegionRecord region = state != null ? FoundryOutpostRegion.Find(state) : null;
            // FG9-ACT1-01 修复轮（第 1 轮审查 P1）：生成内容的世界里先把目的地夹进能去的范围——核心区两侧 / 上方是要塞外墙外的禁区（SiteGenContent.OuterMaxY），
            // 这样“越过 Y 线”仍然只可能发生在核心区里，核心门 / 首领进场 / 场地边界的 Y 线判定不会被外圈机器误触发。
            if (_siteGen != null)
            {
                target = _siteGen.ClampToPlayable(target);
            }
            if (region == null)
            {
                return target;
            }
            if (!region.CoreGateUnlocked && FoundryOutpostRegion.IsBeyondCoreGateLine(target))
            {
                return new Vector2(target.x, FoundryOutpostLayout.CoreGateBlockLineY);
            }
            if (region.CoreLockoutActive && target.y < FoundryOutpostLayout.CoreLockoutLineY)
            {
                // 区域封锁：目的地留在核心区里（生成内容的世界里横向也夹进 Demo 核心区的宽度，不会被拉到禁区里）。
                float x = _siteGen != null ? Mathf.Clamp(target.x, -_siteGen.Row.DemoHalfX, _siteGen.Row.DemoHalfX) : target.x;
                return new Vector2(x, FoundryOutpostLayout.CoreLockoutLineY);
            }
            return target;
        }

        /// <summary>点选敌人：内核里离点击点最近的存活敌人（并列取靠后者，同 Demo）。</summary>
        private RegionHostileInfo? FindEnemyHostileNear(Vector2 worldPoint, float pickRadius)
        {
            if (_combat == null || _combat.IsDisposed)
            {
                return null;
            }
            RegionHostileInfo? hit = _combat.TryFindNearestEnemy(worldPoint, pickRadius, out string id) ? ResolveEnemyHostile(id) : null;
            // FG9-ACT1-01 修复轮（第 1 轮审查 P1）：核心门锁着时，门后（核心区里）的敌人不能用右键攻击点选——否则攻击追击会把机器带过封锁线
            // （移动命令有 ClampAgainstCoreGate，攻击命令没有），破坏“门锁着任何绕路都进不去”。这时右键按移动处理，目的地被夹在门前。
            if (hit != null && FoundryOutpostRegion.IsBeyondCoreGateLine(hit.Value.Position))
            {
                CampaignState state = CampaignSession.Current;
                RegionRecord region = state != null ? FoundryOutpostRegion.Find(state) : null;
                if (region != null && !region.CoreGateUnlocked)
                {
                    return null;
                }
            }
            return hit;
        }

        private RegionHostileInfo? ResolveEnemyHostile(string hostileId)
        {
            if (_combat == null || !_combat.TryGetEnemyPosition(hostileId, out Vector2 pos))
            {
                return null;
            }
            return new RegionHostileInfo(hostileId, pos, _combat.IsEnemyAlive(hostileId));
        }

        // ── 可视化（占位几何体，同 FracturedCityController 手法）───────────

        private void BuildVisuals(CampaignState state)
        {
            _root = new GameObject("[FoundryOutpostRoot]");
            _root.transform.position = BinGames.Sim.ViewOrigin.ToView(Vector3.zero); // FG15-SYS-02：根物体放在世界原点的画面位置（子物体用世界坐标作局部坐标）
            _enemyBadges.Clear();
            _enemyViews.Clear();
            _enemyYawDeg.Clear();
            _enemyPrevXZ.Clear();
            SiteGenVisuals.Build(_root.transform, state, _siteGen); // FG9-ACT1-01：生成内容的占位表现（DEBT-FG9ACT101-01）

            BuildAnchorVisual(FoundryOutpostLayout.EntryEvac, PrimitiveType.Cylinder, new Color(0.2f, 0.7f, 0.9f, 0.5f), 0.05f, true);
            BuildAnchorVisual(FoundryOutpostLayout.RecoveryLocker, PrimitiveType.Cube, new Color(0.6f, 0.5f, 0.2f), 0.8f, false);
            BuildAnchorVisual(FoundryOutpostLayout.Crate1, PrimitiveType.Cube, CrateColor(state, FoundryOutpostLayout.Crate1Id), 0.5f, false);
            BuildAnchorVisual(FoundryOutpostLayout.Crate2, PrimitiveType.Cube, CrateColor(state, FoundryOutpostLayout.Crate2Id), 0.5f, false);
            BuildAnchorVisual(FoundryOutpostLayout.Crate3, PrimitiveType.Cube, CrateColor(state, FoundryOutpostLayout.Crate3Id), 0.5f, false);
            BuildAnchorVisual(FoundryOutpostLayout.ArmorCache, PrimitiveType.Cube, CacheColor(state, FoundryOutpostLayout.ArmorCacheId), 0.6f, false);
            BuildAnchorVisual(FoundryOutpostLayout.HeatSinkCache, PrimitiveType.Cube, CacheColor(state, FoundryOutpostLayout.HeatSinkCacheId), 0.6f, false);
            BuildAnchorVisual(FoundryOutpostLayout.ArmorPierceCache, PrimitiveType.Cube, CacheColor(state, FoundryOutpostLayout.ArmorPierceCacheId), 0.6f, false);
            BuildAnchorVisual(FoundryOutpostLayout.CoreGate, PrimitiveType.Cube, GateColor(state), 1.5f, false);
            BuildEnemyVisuals(state);
            // FG9-FAC-02（FGR-FAC-008 ①“视觉 + 声音预警”）：齐射装填完成灯 / 冲锋蓄力 / 架炮驻锄 → 对应敌人闪警示色（事件驱动，不每帧扫敌人）。
            FoundryCombatFeedback.Changed -= OnFoundryCue;
            FoundryCombatFeedback.Changed += OnFoundryCue;
            _coreVisualState = (CoreBossState)(-1);

            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                if (marker != null && MachineRegistry.TryGetRecord(marker.LogicId, out MachineRecord m) && m.IsAlive)
                {
                    BuildMachineView(marker, m);
                }
            }
            if (_squadCtx != null)
            {
                _squadCtx.VisualRoot = _root;
            }
        }

        private void BuildAnchorVisual(FoundryOutpostLayout.Anchor anchor, PrimitiveType shape, Color color, float height, bool isMarkerRing)
        {
            GameObject go = GameObject.CreatePrimitive(shape);
            go.name = (isMarkerRing ? "Marker_" : "Poi_") + anchor.Id;
            go.transform.SetParent(_root.transform, false);
            go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(anchor.Position.x, height, anchor.Position.y));
            go.transform.localScale = isMarkerRing
                ? new Vector3(anchor.ClearanceRadius * 2f, 0.1f, anchor.ClearanceRadius * 2f)
                : new Vector3(1.2f, height * 2f, 1.2f);
            if (isMarkerRing)
            {
                GameLogic.View.UnityObjects.Release(go.GetComponent<Collider>());
            }
            Renderer renderer = go.GetComponent<Renderer>();
            renderer.sharedMaterial = ViewMaterials.Standard(color);
            if (!isMarkerRing) PresentationArt.DressProp(go, "poi_crate");
        }

        private static Color CrateColor(CampaignState state, string crateId)
        {
            RegionRecord region = FoundryOutpostRegion.Find(state);
            bool looted = region?.LootedContainerIds != null && region.LootedContainerIds.Contains(crateId);
            return looted ? new Color(0.3f, 0.3f, 0.3f) : new Color(0.85f, 0.75f, 0.35f);
        }

        private static Color CacheColor(CampaignState state, string cacheId)
        {
            RegionRecord region = FoundryOutpostRegion.Find(state);
            bool looted = region?.LootedContainerIds != null && region.LootedContainerIds.Contains(cacheId);
            return looted ? new Color(0.3f, 0.3f, 0.3f) : new Color(0.35f, 0.55f, 0.85f);
        }

        /// <summary>ER6-REGION-01：门色随三灯实时变化——红＝锁定，绿＝已开启（不切场，核心分区内容
        /// 留 ER7-CORE-01）。</summary>
        private static Color GateColor(CampaignState state)
        {
            RegionRecord region = FoundryOutpostRegion.Find(state);
            return region != null && region.CoreGateUnlocked
                ? new Color(0.2f, 0.65f, 0.25f)
                : new Color(0.5f, 0.15f, 0.15f);
        }

        private void BuildEnemyVisuals(CampaignState state)
        {
            if (state.RegionEnemies == null)
            {
                return;
            }
            foreach (RegionEnemyRecord enemy in state.RegionEnemies)
            {
                if (enemy.RegionId != FoundryOutpostLayout.RegionId || _enemyBadges.ContainsKey(enemy.EnemyInstanceId))
                {
                    continue;
                }
                Vector2 at = _combat != null && _combat.TryGetEnemyPosition(enemy.EnemyInstanceId, out Vector2 live) ? live : enemy.Position;
                GameObject go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                go.name = "Enemy_" + enemy.EnemyInstanceId;
                go.transform.SetParent(_root.transform, false);
                float gy = PlanetGroundSampler.IsActiveForSite(SiteId) ? PlanetGroundSampler.SampleY(at.x, at.y) : 0f;
                go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(at.x, gy + 1f, at.y));
                _enemyViews[enemy.EnemyInstanceId] = go;
                if (_combat != null && _combat.TryGetEnemyUnit(enemy.EnemyInstanceId, out int enemyUnit))
                {
                    _combat.BindView(enemyUnit, go.transform, 1f); // 位置每帧由内核插值写入（FrameRender）。
                }
                Renderer renderer = go.GetComponent<Renderer>();
                Color baseColor = EnemyBaseColor(enemy.EnemyTypeId);
                renderer.sharedMaterial = ViewMaterials.Standard(enemy.IsAlive ? baseColor : new Color(0.25f, 0.25f, 0.25f));
                // AC-THEME-002：铸造阵营方正厚重剪影；供能节点/主核心是大块结构（胶囊只留作命中盒）。
                PlaceholderSilhouette.ApplyEnemy(go, renderer, enemy.EnemyTypeId);
                PresentationArt.DressEnemy(go, enemy.EnemyTypeId);
                // FG9-DATA-01（FG-GAP-049）：干扰场读法的敌人画出干扰范围（半径 = 表 effectRange），阵亡时隐藏（B05/B07 状态可见）。
                AttachJamFieldRing(go, enemy);

                // ER8-CONTENT-01 AC-ACC-002：敌人头顶的类型标记（倒三角＝敌方，角标圆点/方块＝静默/铸造阵营），
                // 敌我不再只靠胶囊体颜色区分。胶囊体等比缩放，标记直接挂在它下面随之移动。
                WorldBadge enemyBadge = WorldBadge.Create(go.transform, "Badge", go.transform.position + Vector3.up * 1.9f, 1.1f);
                enemyBadge.SetIcon(EnemyBadgeIcon(enemy.EnemyTypeId));
                enemyBadge.SetVisible(enemy.IsAlive);
                _enemyBadges[enemy.EnemyInstanceId] = enemyBadge;
            }
        }

        /// <summary>干扰范围圈的子物体名（自检按它找）。</summary>
        public const string JamFieldRingName = "JamField";

        private static void AttachJamFieldRing(GameObject enemyView, RegionEnemyRecord enemy)
        {
            if (!EnemyDefs.TryGet(enemy.EnemyTypeId, out GameConfig.fg.MechEnemy row) || row.Behavior != EnemyDefs.BehaviorJamField
                || !(row.EffectRange > 0f) || RegionEnemySites.For(enemy.RegionId).AnchoredJamField)
            {
                return;
            }
            GameObject ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = JamFieldRingName;
            GameLogic.View.UnityObjects.Release(ring.GetComponent<Collider>());
            ring.transform.SetParent(enemyView.transform, false);
            ring.transform.localPosition = new Vector3(0f, -0.97f, 0f);
            ring.transform.localScale = new Vector3(row.EffectRange * 2f, 0.01f, row.EffectRange * 2f);
            ring.GetComponent<Renderer>().sharedMaterial = ViewMaterials.Standard(new Color(0.6f, 0.15f, 0.55f, 0.25f));
            ring.SetActive(enemy.IsAlive);
        }

        /// <summary>FG9-DATA-01：占位颜色来自敌人表 viewColor（厚甲暗黄铜、重炮橙红、维修机青绿……）。</summary>
        private static Color EnemyBaseColor(string enemyTypeId) =>
            EnemyDefs.TryGet(enemyTypeId, out GameConfig.fg.MechEnemy row) ? EnemyDefs.ViewColor(row) : Color.magenta;

        private void BuildMachineView(HomeValleyMachineMarker marker, MachineRecord machine)
        {
            Vector2 at = marker.Position;
            GameObject go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "Machine_" + machine.ChassisId + "_" + machine.LogicId;
            go.transform.SetParent(_root.transform, false);
            float gy = PlanetGroundSampler.IsActiveForSite(SiteId) ? PlanetGroundSampler.SampleY(at.x, at.y) : 0f;
            go.transform.position = BinGames.Sim.ViewOrigin.ToView(new Vector3(at.x, gy + 1f, at.y));
            Renderer renderer = go.GetComponent<Renderer>();
            Color baseColor = new Color(0.75f, 0.8f, 0.9f); // 与另两区域机器配色区分（偏冷灰蓝）。
            renderer.sharedMaterial = ViewMaterials.Standard(baseColor);
            PlaceholderSilhouette.ApplyMachine(go, renderer, machine.ChassisId); // AC-THEME-002 车辆剪影。
            PresentationArt.DressMachine(go, machine);

            MachineView view = go.AddComponent<MachineView>();
            view.Initialize(renderer, baseColor);
            marker.AttachView(view);
            _combat?.BindView(marker.UnitId, go.transform, 1f);
        }

        private static bool IsSolidObstacleAnchor(string id)
        {
            return id != FoundryOutpostLayout.EntryEvacId
                && id != FoundryOutpostLayout.ArmorBotLeftSpawnId
                && id != FoundryOutpostLayout.ArmorBotRightSpawnId
                && id != FoundryOutpostLayout.StriderSpawnId
                && id != FoundryOutpostLayout.RepairBotSpawnId
                && id != FoundryOutpostLayout.CoreZoneEntryId
                && id != FoundryOutpostLayout.FlankerSpawnId
                && id != FoundryOutpostLayout.JammerSupportSpawnId
                && id != FoundryOutpostLayout.CoreRepairBotSummonId
                && id != FoundryOutpostLayout.CoreReinforcementSpawnId
                && id != FoundryOutpostLayout.CoreGateId; // 动态门禁由 SyncCoreGateBlocking 管理
        }

        /// <summary>FG0-ARCH-03：进场 / 读档时建立本地点的战斗内核：障碍、兴趣点、机器、敌人、标记、首领阶段标志。</summary>
        private void OpenCombat(CampaignState state, bool resume)
        {
            _combatRules = new FoundryOutpostCombatRules { OnEnemyVisualChanged = RefreshEnemyView };
            _combat = CombatSites.Open(SiteId, state, resume, _combatRules, out bool restored);
            _combat.Squad = SquadCommands;
            _baseObstacles.Clear();
            _baseObstacles.AddRange(_baseAnchorObstacles);
            _baseStaticBlockers.Clear();
            var artificialBlockers = new List<float4>(_baseAnchorObstacles.Count + 64);
            for (int i = 0; i < _baseAnchorObstacles.Count; i++)
            {
                if (_baseAnchorObstacles[i].Radius > 0.01f)
                {
                    var b = new float4(_baseAnchorObstacles[i].Position.x, _baseAnchorObstacles[i].Position.y, _baseAnchorObstacles[i].Radius, 0f);
                    artificialBlockers.Add(b);
                    _baseStaticBlockers.Add(b);
                }
            }
            var naturalCircles = new List<float3>(_siteGen != null ? _siteGen.Obstacles.Count : 0);
            if (_siteGen != null)
            {
                for (int i = 0; i < _siteGen.Obstacles.Count; i++)
                {
                    Vector3 o = _siteGen.Obstacles[i];
                    naturalCircles.Add(new float3(o.x, o.y, o.z));
                    _baseStaticBlockers.Add(new float4(o.x, o.y, o.z, 0f));
                    _baseObstacles.Add((new Vector2(o.x, o.y), o.z));
                }
                for (int i = 0; i < _siteGen.Garrisons.Count; i++)
                {
                    SiteGarrisonPoint g = _siteGen.Garrisons[i];
                    OutpostRecord outpost = WorldOutpostSystem.Find(state, g.OutpostId);
                    if (outpost != null && outpost.Destroyed) continue;
                    var b = new float4(g.Local.x, g.Local.y, SiteGenLayout.GarrisonColliderRadius, 0f);
                    artificialBlockers.Add(b);
                    _baseStaticBlockers.Add(b);
                    _baseObstacles.Add((g.Local, SiteGenLayout.GarrisonColliderRadius));
                }
                Vector2 evac = FoundryOutpostLayout.EntryEvac.Position;
                for (int i = 0; i < _siteGen.Rubble.Count; i++)
                {
                    Vector2 rPos = _siteGen.Rubble[i];
                    if ((rPos - evac).sqrMagnitude < 4.5f * 4.5f) continue;
                    var b = new float4(rPos.x, rPos.y, SiteGenLayout.RubbleColliderRadius, 0f);
                    artificialBlockers.Add(b);
                    _baseStaticBlockers.Add(b);
                    _baseObstacles.Add((rPos, SiteGenLayout.RubbleColliderRadius));
                }
            }

            _localNav?.Dispose();
            int minX = -(int)Math.Ceiling(FoundryOutpostLayout.CameraBoundsHalfExtentX) - 16;
            int maxX = (int)Math.Ceiling(FoundryOutpostLayout.CameraBoundsHalfExtentX) + 16;
            int minY = -(int)Math.Ceiling(FoundryOutpostLayout.CameraBoundsHalfExtentZ) - 16;
            int maxY = (int)Math.Ceiling(FoundryOutpostLayout.CameraBoundsHalfExtentZ) + 16;
            if (_siteGen != null)
            {
                minX = Math.Min(minX, (int)Math.Floor(_siteGen.Center.x - _siteGen.HalfX) - 8);
                maxX = Math.Max(maxX, (int)Math.Ceiling(_siteGen.Center.x + _siteGen.HalfX) + 8);
                minY = Math.Min(minY, (int)Math.Floor(_siteGen.Center.y - _siteGen.HalfY) - 8);
                maxY = Math.Max(maxY, (int)Math.Ceiling(_siteGen.Center.y + _siteGen.HalfY) + 8);
            }
            _localNavMinX = minX;
            _localNavMaxX = maxX;
            _localNav = new Nav.LocalSiteNavAdapter(minX, minY, maxX, maxY);
            _localNav.BakeAndBind(
                _combat,
                artificialBlockers,
                naturalCircles,
                new[] { new float3(FoundryOutpostLayout.EntryEvac.Position.x, FoundryOutpostLayout.EntryEvac.Position.y, 3.0f) });

            RegionRecord gateRegion = FoundryOutpostRegion.Find(state);
            _coreGateAppliedState = -1;
            SyncCoreGateBlocking(gateRegion != null && gateRegion.CoreGateUnlocked);

            // FG9-ACT1-01（ADR-FAC-003 第 9 节第 13 条的承接）：前哨外圈的熔渣热区——区内武器散热变慢，敌我同一规则（派生量，进场 / 读档都重写一次）。
            Env.SlagHeatService.ApplySiteZones(_combat, _siteGen);
            _combat.SetMeltGround(_siteGen?.MeltCircles()); // EMG4-TER-01：可熔地面（派生量，进场 / 读档都重写一次）
            RegionRecord region = FoundryOutpostRegion.Find(state);
            if (!restored)
            {
                var pois = new List<float3>();
                var reached = new List<bool>();
                foreach (FoundryOutpostLayout.Anchor a in _combatRules.Pois)
                {
                    pois.Add(new float3(a.Position.x, a.Position.y, FoundryOutpostLayout.PoiDiscoveryRadius));
                    reached.Add(region?.DiscoveredNodes != null && region.DiscoveredNodes.Contains(a.Id));
                }
                _combat.SetPois(pois, reached);
            }
            SyncCombatMachines(state);
            CombatDemoContent.ReconcileEnemies(_combat, state, FoundryOutpostLayout.RegionId);
            _lastRoster = state.RegionEnemies;
            if (!restored)
            {
                _combat.ImportMarks(region);
            }
            CombatDemoContent.SyncBossFlags(_combat, state);
            _combat.RefreshAllMachineWeapons(state);
        }

        /// <summary>本区域存活机器 ↔ 内核单位对账（进场、读档）；逻辑句柄按记录顺序排列。</summary>
        private void SyncCombatMachines(CampaignState state)
        {
            _machineMarkers.Clear();
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null || !m.IsAlive || m.RegionId != FoundryOutpostLayout.RegionId)
                {
                    continue;
                }
                HomeValleyMachineMarker marker = _combat.SpawnMachine(state, m, m.WorldPosition, autoEngage: false);
                if (marker != null)
                {
                    _machineMarkers.Add(marker);
                }
            }
            foreach (int stale in _combat.MachinesNotIn(id => MachineRegistry.TryGetRecord(id, out MachineRecord r) && r.IsAlive && r.RegionId == FoundryOutpostLayout.RegionId))
            {
                _combat.RemoveMachine(stale, export: false);
            }
        }

        /// <summary>首领初始化 / 过渡召唤 / 反制增援会替换敌人记录数组：引用变了才对账（O(1) 判定），被观察时补建新敌人的表现对象。</summary>
        private void SyncEnemyRosterIfChanged(CampaignState state)
        {
            if (_combat == null || ReferenceEquals(state.RegionEnemies, _lastRoster))
            {
                return;
            }
            CombatDemoContent.ReconcileEnemies(_combat, state, FoundryOutpostLayout.RegionId);
            _lastRoster = state.RegionEnemies;
            if (_root != null)
            {
                BuildEnemyVisuals(state);
            }
        }

        /// <summary>敌人阵亡等状态变化时刷新它的表现（事件驱动，不每帧扫全部敌人）。</summary>
        private void RefreshEnemyView(string enemyInstanceId)
        {
            RegionEnemyRecord enemy = FoundryOutpostRegion.FindEnemy(CampaignSession.Current, enemyInstanceId);
            if (_root == null || enemy == null)
            {
                return;
            }
            RefreshColor("Enemy_" + enemy.EnemyInstanceId, enemy.IsAlive ? EnemyBaseColor(enemy.EnemyTypeId) : new Color(0.25f, 0.25f, 0.25f));
            if (_enemyBadges.TryGetValue(enemy.EnemyInstanceId, out WorldBadge badge) && badge != null)
            {
                badge.SetVisible(enemy.IsAlive);
            }
            Transform ring = _root.transform.Find("Enemy_" + enemy.EnemyInstanceId + "/" + JamFieldRingName);
            if (ring != null)
            {
                ring.gameObject.SetActive(enemy.IsAlive);
            }
        }

        private void SyncWorldVisuals(CampaignState state)
        {
            if (_root == null)
            {
                return;
            }
            // FG8-LOOT-03（FG-GAP-104）：地上的数据包 / 黑匣子/ 地面物的地面外观（版本变了才对账）。
            _lootVisuals.Sync(state, FoundryOutpostLayout.RegionId, _root.transform, includeGround: true);
            SiteGenVisuals.SyncGarrisonMarkers(_root.transform, state, _siteGen); // FG9-ACT1-01 修复轮：摧毁的驻军标记当场消失
            RegionRecord region = FoundryOutpostRegion.Find(state);

            RefreshColor("Poi_" + FoundryOutpostLayout.Crate1Id, CrateColor(state, FoundryOutpostLayout.Crate1Id));
            RefreshColor("Poi_" + FoundryOutpostLayout.Crate2Id, CrateColor(state, FoundryOutpostLayout.Crate2Id));
            RefreshColor("Poi_" + FoundryOutpostLayout.Crate3Id, CrateColor(state, FoundryOutpostLayout.Crate3Id));
            RefreshColor("Poi_" + FoundryOutpostLayout.ArmorCacheId, CacheColor(state, FoundryOutpostLayout.ArmorCacheId));
            RefreshColor("Poi_" + FoundryOutpostLayout.HeatSinkCacheId, CacheColor(state, FoundryOutpostLayout.HeatSinkCacheId));
            RefreshColor("Poi_" + FoundryOutpostLayout.ArmorPierceCacheId, CacheColor(state, FoundryOutpostLayout.ArmorPierceCacheId));
            RefreshColor("Poi_" + FoundryOutpostLayout.CoreGateId, GateColor(state));

            // FG0-ARCH-03：敌人位置由内核每帧插值写入（FrameRender）；颜色 / 头顶标记在阵亡事件时刷新（RefreshEnemyView），不每帧扫全部敌人。
            TickFoundryVisuals(state);
        }

        /// <summary>ER8-CONTENT-01：敌人类型 → 头顶标记图标（FG9-DATA-01 起来自敌人表 iconId，供能节点的表行也写主核心图标）。</summary>
        private static string EnemyBadgeIcon(string enemyTypeId) => ContentIcons.IconIdFor(enemyTypeId);

        /// <summary>ER8-CONTENT-01：敌人头顶标记，按 EnemyInstanceId 索引。</summary>
        private readonly Dictionary<string, WorldBadge> _enemyBadges = new Dictionary<string, WorldBadge>();
        private readonly Dictionary<string, GameObject> _enemyViews = new Dictionary<string, GameObject>();
        private readonly Dictionary<string, float> _enemyYawDeg = new Dictionary<string, float>();
        private readonly Dictionary<string, Vector2> _enemyPrevXZ = new Dictionary<string, Vector2>();

        private void ApplyPlanetGroundPostRender()
        {
            if (!PlanetGroundSampler.IsActiveForSite(SiteId))
            {
                return;
            }
            for (int i = 0; i < _machineMarkers.Count; i++)
            {
                HomeValleyMachineMarker m = _machineMarkers[i];
                if (m?.View == null || !m.View.gameObject.activeInHierarchy)
                {
                    continue;
                }
                Vector3 vp = m.View.transform.position;
                Vector3 wp = BinGames.Sim.ViewOrigin.ToWorld(vp);
                if (PlanetGroundSampler.SampleHeightAndNormal(wp.x, wp.z, out float gy, out _))
                {
                    vp.y = gy + 1.0f;
                    m.View.transform.position = vp;
                }
                // 契约 F：玩家机器父根严禁写倾斜旋转
                if (m.View.transform.rotation != Quaternion.identity)
                {
                    m.View.transform.rotation = Quaternion.identity;
                }
            }
            float maxTurn = 360f * Mathf.Max(0.001f, Time.deltaTime);
            foreach (KeyValuePair<string, GameObject> kv in _enemyViews)
            {
                GameObject ego = kv.Value;
                if (ego == null || !ego.activeInHierarchy)
                {
                    continue;
                }
                Vector3 vp = ego.transform.position;
                Vector3 wp = BinGames.Sim.ViewOrigin.ToWorld(vp);
                Vector2 curXZ = new Vector2(wp.x, wp.z);
                float yawDeg = _enemyYawDeg.TryGetValue(kv.Key, out float prevYaw) ? prevYaw : 0f;
                if (_enemyPrevXZ.TryGetValue(kv.Key, out Vector2 prevXZ))
                {
                    float dx = curXZ.x - prevXZ.x;
                    float dz = curXZ.y - prevXZ.y;
                    if (dx * dx + dz * dz > 1e-4f)
                    {
                        float targetYaw = Mathf.Atan2(dx, dz) * Mathf.Rad2Deg;
                        yawDeg = Mathf.MoveTowardsAngle(yawDeg, targetYaw, maxTurn);
                    }
                }
                _enemyPrevXZ[kv.Key] = curXZ;
                _enemyYawDeg[kv.Key] = yawDeg;
                if (PlanetGroundSampler.SampleHeightAndNormal(wp.x, wp.z, out float gy, out Vector3 normal))
                {
                    vp.y = gy + 1.0f;
                    ego.transform.position = vp;
                    ego.transform.rotation = PlanetGroundSampler.AlignYawToNormal(yawDeg, normal, 20f);
                }
            }
        }

        private void RefreshColor(string childName, Color color)
        {
            Transform t = _root.transform.Find(childName);
            Renderer r = t != null ? t.GetComponent<Renderer>() : null;
            if (r != null)
            {
                ViewMaterials.Recolor(r, color);
            }
        }

        // ── FG9-FAC-02 铸造专属语法的画面预警 ──

        /// <summary>警示闪色：敌人实例 ID → 到期的真实时间。</summary>
        private readonly Dictionary<string, float> _warnFlashes = new Dictionary<string, float>();
        private readonly List<string> _flashScratch = new List<string>();
        private CoreBossState _coreVisualState = (CoreBossState)(-1);
        private static readonly Color WarnFlashColor = new Color(1f, 0.85f, 0.2f);
        private static readonly Color AntiAirCoreColor = new Color(0.45f, 0.75f, 1f);

        /// <summary>自检读：当前在闪警示色的敌人数。</summary>
        public int WarnFlashCount => _warnFlashes.Count;

        private void OnFoundryCue(CombatSite site, int unit, byte code)
        {
            if (_root == null || !ReferenceEquals(site, _combat))
            {
                return;
            }
            if (code != FoundryCombatFeedback.CodeSalvoWarn && code != FoundryCombatFeedback.CodeChargeWindup && code != FoundryCombatFeedback.CodeDeploy)
            {
                return;
            }
            if (_combat.TryGetEnemyOfUnit(unit, out string id))
            {
                RefreshColor("Enemy_" + id, WarnFlashColor);
                _warnFlashes[id] = Time.unscaledTime + 1.2f;
            }
        }

        private void TickFoundryVisuals(CampaignState state)
        {
            if (_warnFlashes.Count > 0)
            {
                _flashScratch.Clear();
                foreach (KeyValuePair<string, float> kv in _warnFlashes)
                {
                    if (Time.unscaledTime >= kv.Value)
                    {
                        _flashScratch.Add(kv.Key);
                    }
                }
                foreach (string id in _flashScratch)
                {
                    _warnFlashes.Remove(id);
                    RefreshEnemyView(id);
                }
            }
            // 阶段三·对空形态：主核心换成天蓝色（所有炮口朝天）；阶段变了才刷新。
            CoreBossState cs = FoundryOutpostCoreBoss.GetState(FoundryOutpostRegion.Find(state));
            if (cs != _coreVisualState)
            {
                _coreVisualState = cs;
                if (cs == CoreBossState.AntiAir)
                {
                    RefreshColor("Enemy_" + FoundryOutpostLayout.MainCoreId, AntiAirCoreColor);
                }
                else
                {
                    RefreshEnemyView(FoundryOutpostLayout.MainCoreId);
                }
            }
        }

        private void DestroyVisuals()
        {
            FoundryCombatFeedback.Changed -= OnFoundryCue;
            _warnFlashes.Clear();
            foreach (HomeValleyMachineMarker marker in _machineMarkers)
            {
                marker?.DetachView();
            }
            _combat?.ClearViews();
            _enemyBadges.Clear();
            _enemyViews.Clear();
            _enemyYawDeg.Clear();
            _enemyPrevXZ.Clear();
            if (_squadCtx != null)
            {
                _squadCtx.VisualRoot = null;
            }
            if (_root != null)
            {
                _lootVisuals.Clear();
                GameLogic.View.UnityObjects.Release(_root);
                _root = null;
            }
        }
    }
}
