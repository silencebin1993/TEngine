using System;
using System.Linq;
using UnityEngine;

namespace GameLogic.Campaign
{
    /// <summary>ER1-SAVE-01：ERD-DAT-001 CampaignState 版本化骨架。全 public 字段（非属性）以兼容
    /// <see cref="JsonUtility"/>，与仓库既有的 <c>ControlHandoffSaveData</c>/<c>BlueprintSaveData</c>
    /// 同一约定。字段集合严格对齐 DEMO-IMPLEMENTATION-SPEC.md ERD-DAT-001 必须字段表，额外只加了
    /// <see cref="ObjectiveRecords"/>（STORY-EXECUTION-CARDS.md 明确点名要求，ERD-DAT-001 本身只列出
    /// 派生的 <see cref="CompletedObjectiveIds"/>）。教学显示历史不写入本类型。
    ///
    /// 本 Story 只交付骨架：大多数集合字段（BuildingRecords/MachineRecords/WorkOrders/FactoryQueues/
    /// RegionRecords 等）在新局时为空数组，真实产出数据由 ER3/ER4/ER5 各自 Story 负责写入，不在本 Story
    /// 范围内伪造。</summary>
    [Serializable]
    public sealed class CampaignState
    {
        static CampaignState()
        {
            WorldEventExtraStateStore.StateProvider = s => s == null ? null : (s.WorldEventExtra ??= new WorldEventExtraState());
        }

        /// <summary>存档 payload 内容自身的 schema 版本，与外层 <c>CampaignSaveEnvelope.SchemaVersion</c>
        /// 保持同步写入（两处都存是为了在 envelope 头损坏时仍能从 payload 侧核对，见
        /// <see cref="CampaignSaveService"/> 的读档校验顺序）。</summary>
        public int SchemaVersion = CampaignSaveService.CurrentSchemaVersion;

        public string CampaignId;
        public int ContentVersion = CampaignSaveService.CurrentContentVersion;
        public string DifficultyId = "Standard";
        public int RandomSeed;
        public float PlaySeconds;
        /// <summary>FG15-SYS-01（FG-GAP-019）：按真实时间累计的游玩时长（世界运行且未暂停时累计，不受倍速影响；<see cref="PlaySeconds"/> 是游戏时间）。旧档缺省 0 = 未记录。</summary>
        public double RealPlaySeconds;
        public string CurrentRegionId;
        public CampaignPhase CampaignPhase = CampaignPhase.Landing;

        public int Scrap;
        public int TechData;
        public float PowerCapacity;
        public float PowerDemand;
        public float SignalBandwidth;
        public float SignalExposure;
        /// <summary>ER7-BEACON-01：信标启动二次确认后进入10秒不可取消演出的起始 PlaySeconds，
        /// <c>-1</c>＝当前未在演出中（**不能用 0 当"未开始"哨兵**——新战役极早期就把信标造好并启动是
        /// 合法边界情况，此时 <see cref="CampaignState.PlaySeconds"/> 可能恰好还是 0，用 0 当哨兵会
        /// 把"刚在0秒启动"误判成"从未启动"，本 Story 实测踩过这个坑）。唯一写入口
        /// <see cref="Regions.HomeValleyBeacon.TryStartLaunch"/>，演出结束
        /// （<see cref="Regions.HomeValleyBeacon.Tick"/> 判定）后授予
        /// <see cref="CampaignObjectiveTracker.BeaconLaunchEventId"/> 一次性事件，不重置本字段
        /// （已启动过是永久事实，同其余一次性标记同一纪律，用 EventLedger 判"是否已授予"而不是靠
        /// 这个时间戳本身的值域推断状态）。</summary>
        public float BeaconLaunchStartedAtPlaySeconds = -1f;
        /// <summary>ER7-CREDITS-01：玩家主动接管机器的累计次数（"接管次数"结算统计项）。唯一写入口
        /// <see cref="Regions.RegionControlSystem.TrySwitchControlledUnit"/> 成功分支——与该类既有的
        /// 纯内存 <see cref="Regions.RegionControlSystem.SwitchCount"/>（每个区域控制器各自一份、
        /// 切场即清零，此前没有任何调用方消费）是两件独立的事：那个字段留给调试/单区域内瞬时计数，
        /// 这个字段才是跨区域、跨读档累加、真正落盘的战役级统计。死亡回弹自动重指向（
        /// <see cref="Regions.RegionControlSystem"/> 内部的"受控机阵亡……自动切换"分支）不计入——
        /// 不是玩家主动发起的接管。</summary>
        public int TotalControlTakeovers;

        public string[] CompletedObjectiveIds = Array.Empty<string>();
        public string[] UnlockedContentIds = Array.Empty<string>();
        /// <summary>FG2-FW-03（FG02 FGR-FW-042）：旧存档里已开放命名的具名反应批次。EMG2-DISC-01（FGR-EMG-190 / 212）起不再写入，字段保留：
        /// 只读来判断“这批的名字已经通知过”（<see cref="Content.NamedReactionCatalog.WasAnnouncedByOldBatch"/>），首次结算不再弹“新发现”。</summary>
        public string[] OpenReactionBatches = Array.Empty<string>();
        /// <summary>FG2-FW-04（FG02 FGR-FW-043 / 第 6 节“每个存档里各反应的首次触发记录，以及图鉴解锁状态”）：本存档里每条具名反应第一次报出名字的触发
        /// （唯一写入口 <see cref="Combat.ReactionFeedback"/>）。有记录 = 反应图鉴条目已解锁；慢放与镜头推动只在记录新写入的那一次发生。</summary>
        public ReactionFirstTriggerRecord[] ReactionFirstTriggers = Array.Empty<ReactionFirstTriggerRecord>();
        /// <summary>EMG2-DISC-01（FG19 FGR-EMG-190 / 183 / 212）：语法发现记录（第一次组成某代子弹药、第一次触发某种事件；阶段 3 起另有元程序）。新增字段缺省为空，不升 schema；图鉴界面归 EMG4-CODEX-01。</summary>
        public GrammarDiscoveryRecord[] GrammarDiscoveries = Array.Empty<GrammarDiscoveryRecord>();

        public BuildingRecord[] BuildingRecords = Array.Empty<BuildingRecord>();
        public MachineRecord[] MachineRecords = Array.Empty<MachineRecord>();
        public BlueprintRecord[] BlueprintRecords = Array.Empty<BlueprintRecord>();
        public WorkOrderRecord[] WorkOrders = Array.Empty<WorkOrderRecord>();
        public FactoryQueueItemRecord[] FactoryQueues = Array.Empty<FactoryQueueItemRecord>();
        public RegionRecord[] RegionRecords = Array.Empty<RegionRecord>();
        public EventLedgerEntry[] EventLedger = Array.Empty<EventLedgerEntry>();

        /// <summary>ER3-ECO-01：ERD-DAT-005 资源事务账本。骨架字段本身随 ER1-SAVE-01 落地
        /// （<see cref="ResourceTransactionRecord"/> 定义在 CampaignRecords.cs），本 Story 起
        /// 由 <see cref="CampaignEconomyLedger"/> 唯一写入口写入真实数据；建造/生产/维修/改造/
        /// 解析奖励一律经该类而非直接改 <see cref="Scrap"/>/<see cref="TechData"/>/
        /// <see cref="PowerCapacity"/> 字段。</summary>
        public ResourceTransactionRecord[] ResourceTransactions = Array.Empty<ResourceTransactionRecord>();

        /// <summary>ER3-STO-01：ERD-ECO-003 地面物——不属于任何仓库/机器货舱的第三类存放位置，
        /// 见 <see cref="GroundItemRecord"/> 类注释。真实读写入口是
        /// <see cref="GameLogic.Campaign.Regions.HomeValleyCargo"/>，不在别处直接改本数组。</summary>
        public GroundItemRecord[] GroundItems = Array.Empty<GroundItemRecord>();

        /// <summary>ER4-PRIM-03：ERD-PRM-003 战役唯一基元芯片实例账（8 格仓+草稿+待领取三态），
        /// 唯一写入口 <see cref="GameLogic.Campaign.Primitive.PrimitiveInventory"/>。新战役为空数组，
        /// 由 <c>PrimitiveInventory.EnsureSeeded</c> 首次进入归还谷地时播种（开局8格+1件聚焦镜），
        /// 不在 <see cref="CreateNew"/> 里直接写死初始内容——与 <see cref="BlueprintRecords"/> 的既有
        /// "骨架 vs 播种"分工一致（播种入口幂等，可重复调用不重复生成）。</summary>
        public PrimitiveChipRecord[] PrimitiveChips = Array.Empty<PrimitiveChipRecord>();

        /// <summary>ER4-PRIM-04：ERD-PRM-004 合成台唯一队列，唯一写入口
        /// <see cref="GameLogic.Campaign.Primitive.PrimitiveCraftStation"/>，与 <see cref="FactoryQueues"/>
        /// 同一"单 Running 工位 FIFO"结构模式。新战役为空数组，不预先生成任何队列项。</summary>
        public CraftQueueItemRecord[] CraftQueues = Array.Empty<CraftQueueItemRecord>();

        /// <summary>ER4-PRIM-05：归还谷地范围内的低威胁残骸靶（<see cref="CombatTargetRecord"/>），
        /// 唯一写入口 <see cref="GameLogic.Campaign.Regions.HomeValleyCombatTargets"/>。新战役为空数组，
        /// 由该类 <c>EnsureSeeded</c> 首次进入归还谷地时播种，与 <see cref="PrimitiveChips"/> 同一
        /// "骨架 vs 播种"分工。</summary>
        public CombatTargetRecord[] CombatTargets = Array.Empty<CombatTargetRecord>();

        /// <summary>ER5-REGION-01：远征区域敌方/节点实例（<see cref="RegionEnemyRecord"/>），
        /// 唯一写入口 <see cref="GameLogic.Campaign.Regions.FracturedCityRegion"/>。新战役为空数组，
        /// 由该类 <c>EnsureSeeded</c> 首次进入破碎都市时播种，与 <see cref="CombatTargets"/> 同一
        /// "骨架 vs 播种"分工。</summary>
        public RegionEnemyRecord[] RegionEnemies = Array.Empty<RegionEnemyRecord>();

        /// <summary>ER5-REGION-01：远征区域关键任务物实例（<see cref="RegionQuestItemRecord"/>），
        /// 唯一写入口同上。新战役为空数组，只在节点摧毁/终端读取那一刻才真正生成第一条记录，不预先
        /// 播种（与 <see cref="RegionEnemies"/> 不同——关键物"是否存在"本身就是玩家行为的产物）。</summary>
        public RegionQuestItemRecord[] RegionQuestItems = Array.Empty<RegionQuestItemRecord>();

        /// <summary>ER6-ANA-01：解析台队列（<see cref="AnalysisQueueItemRecord"/>），唯一写入口
        /// <see cref="GameLogic.Campaign.Regions.HomeValleyAnalysis"/>。新战役为空数组，只在玩家真正
        /// 把一件已带回的模块送去解析台那一刻才生成第一条记录，同 <see cref="RegionQuestItems"/> 一样
        /// 不预先播种。</summary>
        public AnalysisQueueItemRecord[] AnalysisQueues = Array.Empty<AnalysisQueueItemRecord>();

        /// <summary>ER6-EXPOSE-01：信号暴露事件明细（HUD"来源"展示唯一权威来源），唯一写入口
        /// <see cref="CampaignExposureLedger"/>。每笔一次性事件（幂等经 <see cref="CampaignEventLedger"/>），
        /// 不循环覆盖、不合并——"净值−7但不合并成神秘数值"（摧毁监听节点同时产生两笔）是这个数组
        /// 存在的直接原因。新战役为空数组。</summary>
        public SignalExposureEventRecord[] SignalExposureEvents = Array.Empty<SignalExposureEventRecord>();

        /// <summary>FG1-SIG-06：暴露来源规则版本。0 = Demo 规则（直控时长、重型机生产、首次异派固件计暴露）；1 = 正式版（FGR-SIG-070）。
        /// 读档时 <see cref="CampaignExposureLedger.MigrateLegacy"/> 把 0 迁到 1（暴露值原样保留、旧明细补来源种类、直控累计停用）。</summary>
        public int ExposureRulesVersion;

        /// <summary>FG1-SIG-06：暴露明细的登记序号（单调递增，<see cref="SignalExposureEventRecord.Seq"/>）。</summary>
        public int ExposureEventSeq;

        /// <summary>FG1-SIG-06（FGU-44）：按（来源种类，阵营）累计的暴露增减——“各阵营贡献”读这里，明细截断不影响。唯一写入口 <see cref="CampaignExposureLedger"/>。</summary>
        public SignalExposureTotalRecord[] SignalExposureTotals = Array.Empty<SignalExposureTotalRecord>();

        /// <summary>旧档字段（FG1-SIG-06 起存游戏秒）：只在读档迁移时读一次，换成 <see cref="HighPowerElapsedTicks"/> 后清零；新代码不读写。</summary>
        public double HighPowerElapsedSeconds;
        /// <summary>FG1-SIG-06：高功率生产——本结算窗口已累计的统一时钟步（按游戏时间，与观察无关；每满一个游戏小时记一笔来源）。
        /// FG1-E2E-01 起存整数步（DEBT-FG1SIG07-05：浮点累计经 JsonUtility 读回会差 1 ulp）。</summary>
        public long HighPowerElapsedTicks;
        public float HighPowerAccrued;
        /// <summary>FG1-SIG-06：本结算窗口里的最高用电需求（来源名里显示“用电 N”）。</summary>
        public float HighPowerPeakDemand;
        /// <summary>FG15-BAL-01（FG-GAP-151 / 111）：总用电里防御建筑（攻城类别 defense：炮塔、屏障、闸门、护盾、陷阱、维修无人机站）那部分。
        /// FG16“高功率生产”只按生产用电换算暴露，防御不计；电网重算时写，进存档（读档后第一步与连续运行同一值）。</summary>
        public float DefensePowerDemand;

        /// <summary>ER6-EXPOSE-01：家园信号塔"主动关闭广播"玩家开关（与断电/未修复的
        /// <see cref="BuildingConstructionState"/>/<see cref="BuildingPowerState"/> 是完全独立的另一维度——
        /// 塔本身可以是 Operational+Powered，玩家仍可以主动选择不广播换取暴露下降）。唯一写入口
        /// <see cref="CampaignExposureLedger.SetTowerBroadcastOff"/>。</summary>
        public bool SignalTowerBroadcastOff;

        /// <summary>ER6-EXPOSE-01："家园关闭信号塔主动广播时每10秒-2"的累计计时器——达到10秒重置
        /// 为0并结算一笔暴露事件，唯一写入口 <see cref="CampaignExposureLedger.TickTowerBroadcastOff"/>。</summary>
        public float TowerBroadcastOffElapsedSeconds;

        /// <summary>ER6-EXPOSE-01 旧字段（Demo“远征直控每 30 秒 +5”的事件序号）。FG1-SIG-06 起直控不再计入暴露，只为旧档兼容保留、不再递增。</summary>
        public int DirectControlExposureGrantCount;

        /// <summary>ER6-EXPOSE-01：暴露30阈值"静默侦察提示"允许重复触发（降到阈值下再升高可再次
        /// 触发），单调递增供每次穿越生成不重复的 eventId。</summary>
        public int ScoutTipCrossCount;

        public ControlHandoffRecord ControlHandoff = new ControlHandoffRecord();
        public SaveReason LastSaveReason = SaveReason.NewCampaign;

        /// <summary>额外字段（非 ERD-DAT-001 必须表原文，见类注释）。</summary>
        public ObjectiveRecord[] ObjectiveRecords = Array.Empty<ObjectiveRecord>();

        /// <summary>ER1-ID-01：<see cref="GameLogic.Campaign.MachineRegistry"/> 的 LogicId 分配器状态。
        /// 与"死亡机器记录永久保留在 <see cref="MachineRecords"/> 里"配合，理论上光靠扫描现有记录的
        /// 最大 LogicId 也能重建分配器起点，但显式持久化这两个值更稳妥：不依赖"记录永不被物理删除"
        /// 这条隐含假设，未来若有存档瘦身/裁剪也不会让 LogicId 出现复用。</summary>
        public int NextMachineLogicId = 1;

        /// <summary>同上，DisplayNumber 分配器状态。DisplayNumber 是给玩家看的编号，允许未来被
        /// 重新编排（不像 LogicId 那样有"永不复用"的硬约束），这里先按同样单调递增的口径落盘。</summary>
        public int NextMachineDisplayNumber = 1;

        // ── FG0-SAVE-01：存档 v2 新增状态域（FGR-ARC-008）。类型与承接 Story 见 CampaignFgStateDomains.cs。──
        public WorldGenState World = new WorldGenState();
        public CampaignProgressState Progress = new CampaignProgressState();
        public GameClockState Clock = new GameClockState();
        public GridState Grid = new GridState();
        public BeltItemState Belts = new BeltItemState();
        /// <summary>FG0-ARCH-03：战斗内核快照（每个已载入地点一份）。唯一写入口是 <c>Combat.CombatSites.WriteTo</c>。</summary>
        public CombatState Combat = new CombatState();
        public PipeFluidState Pipes = new PipeFluidState();
        /// <summary>FG3-LOG-06：电网编号、曲线与储能存量。唯一写入口是 <c>Regions.HomeValleyPowerGrid.WriteTo</c>。</summary>
        public PowerGridState Power = new PowerGridState();
        public ResearchState Research = new ResearchState();
        public WeatherState Weather = new WeatherState();
        public RaidState Raids = new RaidState();
        /// <summary>FG9-FAC-01：阵营扩充（寂听主脑首领战、电磁噪声发射器、阵营反制的每日锁定、室内伏笔地点）。</summary>
        public FactionState Factions = new FactionState();
        public DirectorEventState DirectorEvents = new DirectorEventState();
        /// <summary>FG-GAP-272：可选世界事件（阵营交战 / 遗迹苏醒）的持久化状态域。旧档缺省补齐为空数组。</summary>
        public WorldEventExtraState WorldEventExtra = new WorldEventExtraState();
        /// <summary>FG12-EVT-02：震动值按地点统计与掘进蠕虫。</summary>
        public VibrationState Vibration = new VibrationState();
        public QuestState Quests = new QuestState();
        public StandingRuleState StandingRules = new StandingRuleState();
        public SignalCoreState SignalCore = new SignalCoreState();
        public LootPacketState LootPackets = new LootPacketState();
        public StatsState Stats = new StatsState();
        public SaveHistoryState SaveHistory = new SaveHistoryState();
        /// <summary>FG0-UX-01：通知中心历史（FGR-UX-020）。唯一写入口是 <c>GameLogic.Notifications.NotificationCenter</c>。</summary>
        public NotificationHistoryState Notifications = new NotificationHistoryState();
        /// <summary>FG0-ARCH-06：星球表面寻路内核的待处理状态。唯一写入口是 <c>Nav.NavService.WriteTo</c>。</summary>
        public NavState Nav = new NavState();
        /// <summary>FG4-ECO-01：家园物资（废料以外的固体、核心保管库、净速率采样）。唯一写入口是 <c>Economy.HomeInventory</c> / <c>Economy.ItemFlowStats</c>。</summary>
        public EconomyState Economy = new EconomyState();
        /// <summary>FG15-SYS-04：成就系统本战役里的少量计数与判定（第一幕阵亡、反向接入、远征期间击退突袭、产线无人介入等）。唯一写入口 <c>Platform.AchievementService</c>。旧档没有 = 新对象，第一次判定时按存档事实补齐。</summary>
        public AchievementCampaignState Achievements = new AchievementCampaignState();

        /// <summary>新建战役：ERD-ECO-001 的 Demo 初始废料基线（180）已在设计文档给出数值，
        /// 直接采用；其余经济/工作/建筑/区域集合按 Done 定义留空，等待 ER3/ER4/ER5 写入真实数据。</summary>
        public static CampaignState CreateNew(string campaignId, string difficultyId, int randomSeed)
        {
            CampaignState s = NewState(campaignId, difficultyId, randomSeed);
            // FG6-DEF-09（FG15 FGR-SYS-081“严酷通关按难度修改记录判定”）：开局难度写进存档；自定义倍率与修改记录由 DifficultyService 写。
            s.Raids.Difficulty.StartDifficultyId = s.DifficultyId;
            return s;
        }

        private static CampaignState NewState(string campaignId, string difficultyId, int randomSeed)
        {
            return new CampaignState
            {
                SchemaVersion = CampaignSaveService.CurrentSchemaVersion,
                CampaignId = campaignId,
                ContentVersion = CampaignSaveService.CurrentContentVersion,
                DifficultyId = string.IsNullOrEmpty(difficultyId) ? "Standard" : difficultyId,
                RandomSeed = randomSeed,
                PlaySeconds = 0f,
                CurrentRegionId = null,
                CampaignPhase = CampaignPhase.Landing,
                Scrap = 180,
                TechData = 0,
                PowerCapacity = 0f,
                PowerDemand = 0f,
                SignalBandwidth = 0f,
                SignalExposure = 0f,
                CompletedObjectiveIds = Array.Empty<string>(),
                UnlockedContentIds = Array.Empty<string>(),
                BuildingRecords = Array.Empty<BuildingRecord>(),
                MachineRecords = Array.Empty<MachineRecord>(),
                BlueprintRecords = Array.Empty<BlueprintRecord>(),
                WorkOrders = Array.Empty<WorkOrderRecord>(),
                FactoryQueues = Array.Empty<FactoryQueueItemRecord>(),
                RegionRecords = Array.Empty<RegionRecord>(),
                EventLedger = Array.Empty<EventLedgerEntry>(),
                ResourceTransactions = Array.Empty<ResourceTransactionRecord>(),
                GroundItems = Array.Empty<GroundItemRecord>(),
                PrimitiveChips = Array.Empty<PrimitiveChipRecord>(),
                CraftQueues = Array.Empty<CraftQueueItemRecord>(),
                CombatTargets = Array.Empty<CombatTargetRecord>(),
                RegionEnemies = Array.Empty<RegionEnemyRecord>(),
                RegionQuestItems = Array.Empty<RegionQuestItemRecord>(),
                AnalysisQueues = Array.Empty<AnalysisQueueItemRecord>(),
                SignalExposureEvents = Array.Empty<SignalExposureEventRecord>(),
                SignalExposureTotals = Array.Empty<SignalExposureTotalRecord>(),
                ExposureRulesVersion = CampaignExposureLedger.CurrentRulesVersion,
                SignalTowerBroadcastOff = false,
                TowerBroadcastOffElapsedSeconds = 0f,
                DirectControlExposureGrantCount = 0,
                ScoutTipCrossCount = 0,
                ControlHandoff = new ControlHandoffRecord(),
                LastSaveReason = SaveReason.NewCampaign,
                ObjectiveRecords = Array.Empty<ObjectiveRecord>(),
                NextMachineLogicId = 1,
                NextMachineDisplayNumber = 1,
                // FG0-SAVE-01：世界种子在新建时确定，等于战役种子（FGR-ARC-010：玩法随机流由它派生）。
                // FG0-ARCH-05：新战役用当前生成器版本与默认世界设置（FGR-GEN-061；世界设置界面在 FG3-GEN-01）。
                World = NewWorld(randomSeed),
                Progress = new CampaignProgressState(),
                Clock = new GameClockState(),
                Grid = new GridState(),
                Belts = new BeltItemState(),
                Combat = new CombatState(),
                Pipes = new PipeFluidState(),
                Power = new PowerGridState { DomainVersion = 2 }, // FG3-LOG-06：新战役直接是新格式；旧存档没有这个域 → 字段初值 1（据此判定“旧存档”）
                Research = new ResearchState(),
                Weather = new WeatherState(),
                Raids = new RaidState(),
                DirectorEvents = new DirectorEventState(),
                WorldEventExtra = new WorldEventExtraState(),
                Vibration = new VibrationState(),
                Quests = new QuestState(),
                StandingRules = new StandingRuleState(),
                SignalCore = new SignalCoreState(),
                LootPackets = new LootPacketState(),
                Stats = new StatsState(),
                SaveHistory = new SaveHistoryState(),
                Notifications = new NotificationHistoryState(),
                Economy = new EconomyState(),
            };
        }

        private static WorldGenState NewWorld(int seed)
        {
            var w = new WorldGenState { WorldSeed = seed };
            WorldGen.WorldGenService.InitializeNewWorld(w);
            return w;
        }

        /// <summary>STORY-EXECUTION-CARDS.md #ER1-SAVE-01："序列化前对稳定 ID 排序"——
        /// Dictionary 迭代/未排序列表不得影响结算（ERD-SAV-004 确定性的前置条件）。
        /// <see cref="CampaignSaveService.Save"/> 落盘前必调用，不依赖调用方记得排序。</summary>
        /// <summary>
        /// FG15-SYS-01（FGT-SYS-003 自动存档主线程阻塞）：按字符串键升序（序数比较）。数组已经有序（上一次存档排过、之后多是末尾追加）时原样返回、不再整份重排；
        /// 否则稳定排序——结果与原来的 <c>OrderBy(key, StringComparer.Ordinal).ToArray()</c> 逐项相同（空元素同样抛错）。
        /// </summary>
        private static T[] SortedOrdinal<T>(T[] items, Func<T, string> key)
        {
            if (items == null || items.Length == 0)
            {
                return items ?? Array.Empty<T>();
            }
            string prev = key(items[0]);
            for (int i = 1; i < items.Length; i++)
            {
                string cur = key(items[i]);
                if (string.CompareOrdinal(prev, cur) > 0)
                {
                    return items.OrderBy(key, StringComparer.Ordinal).ToArray();
                }
                prev = cur;
            }
            return items;
        }

        public void NormalizeForSave()
        {
            CompletedObjectiveIds = SortedOrdinal(CompletedObjectiveIds, id => id);
            UnlockedContentIds = SortedOrdinal(UnlockedContentIds, id => id);
            OpenReactionBatches = (OpenReactionBatches ?? Array.Empty<string>())
                .Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
            ReactionFirstTriggers = (ReactionFirstTriggers ?? Array.Empty<ReactionFirstTriggerRecord>())
                .Where(r => r != null && !string.IsNullOrEmpty(r.ReactionId))
                .GroupBy(r => r.ReactionId, StringComparer.Ordinal).Select(g => g.OrderBy(r => r.Tick).First())
                .OrderBy(r => r.ReactionId, StringComparer.Ordinal).ToArray();
            GrammarDiscoveries = (GrammarDiscoveries ?? Array.Empty<GrammarDiscoveryRecord>())
                .Where(r => r != null && !string.IsNullOrEmpty(r.EntryId))
                .GroupBy(r => r.EntryId, StringComparer.Ordinal).Select(g => g.OrderBy(r => r.Tick).First())
                .OrderBy(r => r.EntryId, StringComparer.Ordinal).ToArray();
            BuildingRecords = SortedOrdinal(BuildingRecords, r => r.BuildingId);
            MachineRecords = (MachineRecords ?? Array.Empty<MachineRecord>())
                .OrderBy(r => r.LogicId).ToArray();
            BlueprintRecords = SortedOrdinal(BlueprintRecords, r => r.BlueprintId);
            WorkOrders = SortedOrdinal(WorkOrders, r => r.WorkOrderId);
            FactoryQueues = SortedOrdinal(FactoryQueues, r => r.QueueItemId);
            RegionRecords = SortedOrdinal(RegionRecords, r => r.RegionId);
            EventLedger = SortedOrdinal(EventLedger, r => r.EventId);
            ResourceTransactions = SortedOrdinal(ResourceTransactions, r => r.TransactionId);
            GroundItems = SortedOrdinal(GroundItems, r => r.GroundItemId);
            ObjectiveRecords = SortedOrdinal(ObjectiveRecords, r => r.ObjectiveId);
            PrimitiveChips = SortedOrdinal(PrimitiveChips, r => r.PartId);
            CraftQueues = SortedOrdinal(CraftQueues, r => r.QueueItemId);
            CombatTargets = SortedOrdinal(CombatTargets, r => r.TargetId);
            RegionEnemies = SortedOrdinal(RegionEnemies, r => r.EnemyInstanceId);
            RegionQuestItems = SortedOrdinal(RegionQuestItems, r => r.SalvageInstanceId);
            AnalysisQueues = SortedOrdinal(AnalysisQueues, r => r.QueueItemId);
            SignalExposureEvents = SortedOrdinal(SignalExposureEvents, r => r.EventId);
            SignalExposureTotals = (SignalExposureTotals ?? Array.Empty<SignalExposureTotalRecord>())
                .OrderBy(r => r.Kind, StringComparer.Ordinal).ThenBy(r => r.Faction, StringComparer.Ordinal).ToArray();

            // FG0-SAVE-01：新状态域不得为 null；区块差异与读档通知按稳定键排序。
            CampaignFgStateDomains.EnsureAll(this);
            // FG-GAP-272：可选世界事件状态域补齐与绑定。
            WorldEventExtra ??= new WorldEventExtraState();
            WorldEventExtra.FactionClashes ??= Array.Empty<FactionClashRecord>();
            WorldEventExtra.RelicAwakens ??= Array.Empty<RelicAwakenRecord>();
            WorldEventExtraStateStore.StateProvider ??= s => s == null ? null : (s.WorldEventExtra ??= new WorldEventExtraState());
            // FG4-ECO-01：物资按物品 ID 排序、去掉 0 件与空 ID（同一状态同一字节）。
            Economy.Items = Economy.Items.Where(r => r != null && r.Amount > 0 && !string.IsNullOrEmpty(r.ItemId))
                .OrderBy(r => r.ItemId, StringComparer.Ordinal).ToArray();
            Economy.Vault = Economy.Vault.Where(r => r != null && r.Amount > 0 && !string.IsNullOrEmpty(r.ItemId))
                .OrderBy(r => r.ItemId, StringComparer.Ordinal).ToArray();
            // FG4-ECO-02：生产建筑按建筑 ID、拆到一半的废墟格按坐标排序（同一状态同一字节）。
            Economy.Producers = Economy.Producers.Where(r => r != null && !string.IsNullOrEmpty(r.BuildingId))
                .OrderBy(r => r.BuildingId, StringComparer.Ordinal).ToArray();
            Economy.RuinCells = Economy.RuinCells.Where(r => r != null)
                .OrderBy(r => r.X).ThenBy(r => r.Y).ToArray();
            World.ChunkDiffs = World.ChunkDiffs
                .OrderBy(r => r.SurfaceId, StringComparer.Ordinal).ThenBy(r => r.ChunkX).ThenBy(r => r.ChunkY).ToArray();
            World.GroundMarks = World.GroundMarks.Where(r => r != null && r.Id > 0).OrderBy(r => r.Id).ToArray(); // EMG4-TER-02
            Notifications.Entries = Notifications.Entries
                .OrderBy(r => r.Id).ToArray();
            // FG9-NAR-01：资料库按收到的先后排序、去掉空记录（同一状态同一字节）。
            Progress.Narrative = Progress.Narrative.Where(r => r != null && !string.IsNullOrEmpty(r.Id))
                .OrderBy(r => r.Serial).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
            Combat.Sites = Combat.Sites
                .Where(r => r != null).OrderBy(r => r.SiteId, StringComparer.Ordinal).ToArray();
            SaveHistory.Notices = SaveHistory.Notices
                .OrderBy(r => r.CreatedAtUtc, StringComparer.Ordinal).ThenBy(r => r.NoticeId, StringComparer.Ordinal).ToArray();
        }
    }
}
