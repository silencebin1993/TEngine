using System;
using System.Runtime.InteropServices;
using Unity.Mathematics;

namespace BinGames.Sim.Combat
{
    /// <summary>
    /// EMG1-KRN-01（FG19 FGR-EMG-045、061、202、211、213；ADR-EMG-001 ②③④⑦⑨⑩）：涌现通道阶段 1 的内核常量。
    /// 内核只认整数码与值类型表（程序 / 节点 / 指令），不认任何内容 ID（FGR-EMG-013）；数值由热更层给出，内核不读表。
    /// 本卡只铺结构、发号与快照（格式 16）：程序表为空、总线为空、没有残骸时，行为与 <see cref="CombatKernel.StateHash"/> 与 M10 基线逐字不变；
    /// 执行（编译器 / 总线消费 / 触发器 / 动词 / 残骸生成）由 EMG1-PRG-01、BUS-01、TRIG-01、GRM-01、ENT-01 接上。
    /// </summary>
    /// <summary>
    /// EMG3-FUSE-01（FG19A 第 4.2 节，ADR ② 枚举 EmgAnchorKind）：落点接线的落点种类——编译器按 A 的写端口种类记在 A 的写端行与 B 的 Anchored 复制行（<see cref="EmgInstr.AnchorKind"/>），
    /// 内核在对应落点处执行同种类的 Anchored 行。0 = 不接线。<see cref="KernelMask"/> = 内核已有落点执行者的种类（其余种类编译期写原因、不复制、不计热量）。
    /// </summary>
    public static class EmgAnchorConst
    {
        public const byte None = 0, Chain = 1, Bounce = 2, Pierce = 3, Return = 4, Orbit = 5, Trail = 6, Spread = 7, Field = 8, Inject = 9, Follow = 10, Drone = 11,
            Wreck = 12, Execute = 13, Wire = 14, Marked = 15;
        /// <summary>
        /// 内核已接通的落点（EMG4-FUSE-02 起 FG19A 第 4.2 节 15 种全部接通，FG-GAP-205 / DEBT-EMG3FUSE01-01 关闭）：连锁跳点、反弹点、穿透点、折返点与回程终点、绕行每 90°、
        /// 沿途段点（CombatLogic.EmgTrailEmit）、扩散斑块中心、场生成点 + 场内受力单位 + 被反射的弹体、注能目标 + 被加热 / 充电的斑块、追射弹（改打 5 米内另一目标）、伴飞、
        /// 被拆解的残骸、被处决的目标、导线两端、被标记的目标。
        /// </summary>
        public const uint KernelMask = (1u << Chain) | (1u << Bounce) | (1u << Pierce) | (1u << Return) | (1u << Orbit) | (1u << Trail) | (1u << Spread) | (1u << Field)
                                       | (1u << Inject) | (1u << Follow) | (1u << Drone) | (1u << Wreck) | (1u << Execute) | (1u << Wire) | (1u << Marked);
        public static bool InKernel(byte kind) => kind != None && kind < 32 && (KernelMask & (1u << kind)) != 0;

        /// <summary>
        /// 一条 B 的效果写端在落点上有没有执行者（与 CombatLogic.EmgAnchorExec 同一口径）：场、蔓延、导线、追射弹、注热 / 注电 / 注磁 / 注腐蚀、排放；
        /// EMG4-FUSE-02 起另有动能注入（余震）、数据链标记 evt.marked、频道广播 evt.ping、处决 prop.integrity、破片 ent.fragment、伴飞 ent.drone（与子弹药落点同一实现 EmgTargetWrite）。
        /// 其余（属性修饰 prop.mass / prop.heat 等）编译期写原因、不复制、不计热量，避免静默死指令。
        /// </summary>
        public static bool Executable(byte verb, ushort port, int emitVerb) =>
            verb == (byte)EmgVerb.Field || verb == (byte)EmgVerb.Spread || verb == (byte)EmgVerb.Link
            || (verb == (byte)EmgVerb.Spawn && port == EmgConst.PortProjectile) || port == EmgRuleConst.PortFragment || port == EmgRuleConst.PortDrone
            || (verb == (byte)EmgVerb.Inject && (port == EmgConst.PortHeat || port == EmgConst.PortElec || port == EmgConst.PortMag || port == EmgRuleConst.PortCorrode || port == EmgConst.PortKinetic))
            || port == EmgRuleConst.PortMarked || port == EmgRuleConst.PortIntegrity || port == EmgConst.EventPortBase + (int)EmgEventKind.Ping
            || (emitVerb != 0 && verb == emitVerb && port >= EmgMatterConst.PortBase && port < EmgMatterConst.PortBase + 100);
    }

    public static class EmgConst
    {
        /// <summary>每个程序最多几个节点 / 几条指令行（ADR ②：理论最大 4 槽 × 混合 2 条 = 8 条自有指令 + 继承副本、节点 ≤ 13，留余量）。
        /// EMG1-PRG-01：内核指令行是“一条声明一行”（读端、写端各一行，同一条程序指令的行共用 Ordinal），一条固件 2～4 行，
        /// 满树 ≤ 20 个指令位 × 每位 ≤ 5 行，所以上限按行数取 128（InstrTotal / InstrCount 仍是 byte）；只放宽读档与登记的校验上界，不改任何字段。</summary>
        public const int MaxNodes = 16;
        public const int MaxInstr = 128;
        /// <summary>每地点程序表上限（只追加、不压实；ADR ②：阶段 1 实测超过再做“程序 / 弹体 / 无人机 / 区域统一重映射”的压实）。满了拒绝登记。</summary>
        public const int MaxPrograms = 4096;
        /// <summary>子载荷代 ≤ 2（编译期保证，FGR-EMG-031）；链深 ≤ 3（出队处截断，FGR-EMG-064）。</summary>
        public const int MaxGen = 2;
        public const int MaxDepth = 3;
        /// <summary>事件队列容量 <c>emg.bus.capacity</c>（FGR-EMG-063 / 202）。</summary>
        public const int BusCapacity = 16384;
        /// <summary>残骸容量 <c>emg.wreck.capacity</c>（FGR-EMG-202；满了的崩解归 EMG1-ENT-01）。</summary>
        public const int DefaultWreckCapacity = 256;
        /// <summary>事件端口码 = 300 + 事件码（FGR-EMG-060）。</summary>
        public const int EventPortBase = 300;
        /// <summary>EMG1-FW-01（DEBT-EMG1GRM01-03）：感知 / 条件读端改变行为的三个世界量端口码（fg.TbChannelPort.code）：弹体、偏折场、掩体。</summary>
        public const ushort PortProjectile = 601, PortDeflect = 705, PortCover = 1103;
        /// <summary>EMG1-FIX-01（FG19A 第 1.1 节第 16 行 壁撞）：动能写端、障碍条件读端的端口码——“写 en.kinetic 且同一条读 ter.obstacle”= 撞障碍面时在撞击点放冲击（按端口，不按固件 ID）。</summary>
        public const ushort PortKinetic = 504, PortObstacle = 1101;
        /// <summary>EMG2-RULE-01：能量端口码（FG19 第 2.5 节）。</summary>
        public const ushort PortHeat = 501, PortElec = 502, PortMag = 503;
        public const int EventKinds = 29;

        // ── EMG1-BUS-01（FGR-EMG-063～065）：每步处理条数 / 扇出 / 每宿主上限 / 冷却完成比例的初值（运行时取 CombatConfig 里热更层按 fg.TbHomeTuning emg.* 写的值，≤ 0 用这里）──
        public const int DefaultBusPerStep = 512;
        public const int DefaultMaxFanout = 8;
        /// <summary>每宿主同一事件码上限（弹体 TrigUsed 每条事件读端 2 比特，所以最多 3）。</summary>
        public const int DefaultMaxPerHost = 3;
        public const float DefaultCoolRatio = 0.5f;
        /// <summary>积压保护（ADR ④）：未处理条数到 BusCapacity − MergeHeadroom 起，新事件先合并进同一步同类同源的事件（Value 累加、Code2 记合并数），找不到再合并进队尾 <see cref="MergeScan"/> 条里同类的一条。
        /// 余量 32 &gt; 事件种类 29：只有“队尾 64 条里还没有这一类”时才追加，追加的又都在队尾，所以这段时间里追加的条数 ≤ 29，未处理条数 ≤ BusCapacity − 32 + 29，不会到容量。</summary>
        public const int MergeHeadroom = 32;
        /// <summary>两轮合并查找都从队尾往前最多看几条（逼近容量时每条事件 O(1)，不随队列长度变）。</summary>
        public const int MergeScan = 64;
        /// <summary>指令行角色（与热更层 EmgRole 同值）：1 = 触发读端；1～4 = 读端（触发 / 条件 / 感知 / 作用域），5 起是写端。</summary>
        public const byte RoleTrigger = 1;
        public const byte RoleLastRead = 4;
        /// <summary>每宿主计数（弹体 TrigUsed / 出手上下文）能记几条事件读端（32 位 / 每条 2 比特）；一个节点的事件读端行超过这个数的程序登记 / 读档时拒绝。</summary>
        public const int HostCounterSlots = 16;

        // ── 快照 Emg 段的段标记（格式 16 起；永不复用，新段取未用过的下一个号，不分阶段——阶段 1 后续卡要加的快照内容（CHAIN-01 规则计数槽位、TRIG-01 区域宿主字段）同样另开新段，不改 WriteReadings）──
        public const int SegScalars = 1;
        public const int SegPrograms = 2;
        public const int SegNodes = 3;
        public const int SegInstrs = 4;
        public const int SegWeapons = 5;
        public const int SegUnits = 6;
        public const int SegProjectiles = 7;
        public const int SegDrones = 8;
        public const int SegBus = 9;
        public const int SegWrecks = 10;
        /// <summary>EMG1-TRIG-01：待生成的子载荷 / 根弹体与即时宿主的定时（顺延不丢，ADR ③）；区域、回波的宿主五元组（随读法表的区域 / 回波逐条，读档中转同无人机 Id）。</summary>
        public const int SegPending = 11;
        public const int SegZones = 12;
        public const int SegEchoes = 13;
        /// <summary>EMG1-FLASH-01（FGR-EMG-036；ADR ③）：刷写变体表（每把无人机武器 “截到 k 条 / 剥离核心后截到 k 条” 的执行武器下标 + 剥离换算），一条记录一个 int。</summary>
        public const int SegFlash = 14;
        /// <summary>EMG1-CHAIN-01（FGR-EMG-067 / 180；ADR ⑨）：可靠计数——按稳定键的规则计数槽（一条记录 = 键 + 次数）与按事件端口的入队计数（一条记录 = 次数，下标 = 事件码）。</summary>
        public const int SegRuleCounts = 15;
        public const int SegPortCounts = 16;
        /// <summary>EMG2-MAT-01（快照格式 17，ADR ⑩）：物质斑块（扩展字段的 CombatZone 全记录）、活跃场、实体档案稳定键（读档按键把单位 / 残骸的档案下标挪到当前表，DEBT-EMG1ENT01-07）。</summary>
        public const int SegPatches = 17;
        public const int SegFields = 18;
        public const int SegProfileKeys = 19;
        /// <summary>EMG2-RECL-01（格式 17 内新增段，ADR ⑩“只追加”）：桥接导线（传导图的临时边）。</summary>
        public const int SegWires = 20;
        /// <summary>EMG2-REACT-02：段 21 单位身上正在走的 C05 / C07 计时（同版本 17 追加，短档 / 旧档没有这段 = 空表）。</summary>
        public const int SegCoatFx = 21;
        /// <summary>EMG3-CHS-01（快照格式 18，ADR ⑩：阶段 3 全部内核状态段一次铺好）：底盘特性运行态（拖带里程 / 拖挂随车斑块，段 22）、元程序运行态（循环计数、延后队列，段 23，执行者归元程序卡）、
        /// 节拍计数（段 24）。读 ≤ 17 版：段不存在 = 空表 / 0。</summary>
        public const int SegTraits = 22;
        public const int SegMeta = 23;
        public const int SegTempo = 24;
        /// <summary>EMG3-SQD-01（FGR-EMG-132）：段 25 信号中继（装中继的机器 + 每秒限流计窗 + 转发 / 限流计数）。格式 18 内追加（ADR ⑩ 自描述段），短档 / 旧档没有这段 = 空表。</summary>
        public const int SegRelay = 25;
        /// <summary>EMG3-FUSE-01（格式 19 内追加，自描述段）：段 26 熔合线索去重状态（32 条记录 = 每条配方：环头 + 最近计过的 <see cref="ClueRing"/> 个链号），同链只计一次随档接续。旧档没有这段 = 空。</summary>
        public const int SegClue = 26;
        /// <summary>EMG4-HIJ-01（快照格式 20，ADR ⑩ ⑰）：段 27 信号劫持（<see cref="EmgHijack"/>，按劫持先后）。读 ≤ 19 版：段不存在 = 没有劫持。</summary>
        public const int SegHijack = 27;
        /// <summary>EMG4-TER-01（格式 20 内追加，自描述段；DEBT-EMG4HIJ01-03）：段 28 熔坑、段 29 熔坑累计点、段 30 熔坑计数。只在有熔坑状态时写（没有时快照与哈希逐字不变）；读不含这些段的 20 版快照 = 没有熔坑。</summary>
        public const int SegPit = 28;
        public const int SegPitAcc = 29;
        public const int SegPitStats = 30;
        /// <summary>EMG4-TER-02（格式 20 内追加，自描述段）：段 31 焦土“同一位置”累计点（x, y, 累计燃烧秒, 最大火势半径）。与段 28～30 一起只在有地形状态时写；读不含这段的快照 = 没有累计。</summary>
        public const int SegScorchAcc = 31;
        /// <summary>EMG4-FUSE-02（格式 20 内追加，自描述段；FG-GAP-206 / DEBT-EMG3FUSE01-02）：段 32 熔合线索“出手已登记、两侧端口还没都出现”的链。
        /// 只在有登记时写（没有时快照与哈希逐字不变）；读不含这段的快照 = 没有在途登记。EMGR-FUSE-01：≥ 4 字段 = 只写非空格（旧布局下标 = 配方 × 8 + 格号低 3 位、链号、侧位、配方行内格号）；
        /// ≤ 3 字段 = EMGR-FUSE-01 之前的 8 格全长布局（下标 = 配方 × 8 + 格），读时按 下标 / 8 取配方号重新插入。</summary>
        public const int SegClueHalf = 32;
        /// <summary>EMGR-TALLY-01（格式 20 内追加，自描述段；FGR-EMG-194、FG00 B10）：段 33“极限”按根出手的计数表，只写非零行（链号、规则结算次数、最大链深 | 已记极限位、最近一条有条目的规则稳定键，每行 16 B），
        /// 读档按链号落回同一格。只在有计数时写；不进状态哈希（<c>EmgStateHash</c> 不写这段，也不写标量段第 28 字段 <see cref="EmgScalars.TallyFloor"/>）。读不含这段的快照 = 空表。</summary>
        public const int SegChainTally = 33;
        /// <summary>FG11-FAC-01（格式 21，自描述段）：段 34 超频运行状态（单位 ID、状态、超频状态、预警位、热量、前倾秒数、到期时刻、换状态时刻、方向、待泄爆位置与参数行）。只在有记录时写，读不含这段的快照 = 空表。</summary>
        public const int SegOverclock = 34;
        /// <summary>FG11-REACT-01（格式 22，自描述段；FG-GAP-228）：段 35 酸沼上次电解时刻（每条：形状 x / y / 内半径 / 外半径、时刻）。只在登记过时写，读不含这段的快照 = 空表。</summary>
        public const int SegMarshElec = 35;
        /// <summary>FG11-ATTR-01（格式 23）：段 36 每单位来源（状态位来源 + 相态来源，只写有非零值的单位）、段 37 沾染来源、段 38 持久链归属；都只在非空时写。</summary>
        public const int SegUnitSrc = 36;
        public const int SegCoatAttr = 37;
        public const int SegChainOwn = 38;
        /// <summary>FG12-EVT-02（格式 24）：掘进蠕虫（只在有蠕虫时写）。</summary>
        public const int SegWorm = 39;
        /// <summary>FG13-FAC-01（格式 25）：段 40 白潮单位运行状态、段 41 轨道打击、段 42 灭活焦土（都只在非空时写；读不含这些段的快照 = 空表）。</summary>
        public const int SegFleet = 40;
        public const int SegFleetStrike = 41;
        public const int SegFleetMark = 42;
        /// <summary>FG15-SYS-01（DEBT-EMG2MAT02-06 / perf-cut-audit P19；格式 26 内追加的自描述段，不升 FormatVersion，FGR-EMG-211）：段 43 斑块蚀设施的待发布条目
        /// （已发布未取走的 <see cref="CombatData.EmgStructOut"/> 在前、待发布的 <see cref="CombatData.EmgStructPending"/> 在后；每条 9 个字段：位置 x / y、半径、伤害、键、物质、标记、归属单位、是否已发布）。只在非空时写；读不含这段的快照 = 空表（没有时快照与哈希逐字不变）。</summary>
        public const int SegStructPending = 43;
        /// <summary>EMGR-FUSE-01（DEBT-EMG4FUSE02-01）：每条配方的在途登记格数（2 的幂，按链号哈希开放寻址）与探测窗口；旧布局每配方 8 格；线索侧位表按端口码下标的长度（端口码 &lt; 本值）。
        /// shortcut: 16 格探测窗口全满时挤掉窗口里链号最小（最早）的登记并计数 EmgScalars.ClueHalfEvicted（少计不多计；DEBT-EMGRFUSE01-01 交 FG15-SYS-02 按实测再定）。</summary>
        public const int ClueHalfBits = 7, ClueHalfRing = 1 << ClueHalfBits, ClueHalfWindow = 16, ClueHalfLegacyRing = 8, ClueSidePorts = 1400;
        /// <summary>EMG4-FUSE-02（DEBT-EMG3EXIT-01）：线索专用伪端口码“液体扩散”（地面液体端口的 modify 写端 = 蔓延真的扩开了斑块）。真端口码按族从 100 起（fg.TbChannelPort），99 不冲突。</summary>
        public const ushort PortClueSpread = 99;
        /// <summary>EMG3-FUSE-01：熔合线索配方位数与每条配方记住的最近计过的链数（CombatData.EmgClue：[0, 32) 待取走次数、[32, 64) 环头、其后 32 × 8 链号环、规则路径上一次计数的链号与步号低 32 位）。</summary>
        public const int ClueSlots = 32, ClueRing = 8, ClueRuleChain = ClueSlots * 2 + ClueSlots * ClueRing, ClueRuleStep = ClueRuleChain + ClueSlots, ClueLen = ClueRuleStep + ClueSlots;
        /// <summary>EMG3-CHS-01（FG19 第 2.7 节）：底盘状态端口码 chs.ground / airborne / moving / water / buried（读端只作 condition / sense，FGR-EMG-141）。</summary>
        public const ushort PortChsGround = 1001, PortChsAirborne = 1002, PortChsMoving = 1003, PortChsWater = 1004, PortChsBuried = 1005;
        public const byte RoleCondition = 2;
        /// <summary>EMG3-META-01（FG19 第 2.4 节）：元程序写端端口码 200～205（复制 / 循环 / 条件 / 随机 / 反转 / 延后，码 − 200 = <see cref="EmgMetaConst"/> 种类）；条件读端常用的属性端口码。</summary>
        public const ushort PortMetaBase = 200, PortPropHeat = 624, PortPropIntegrity = 626, PortPhsBase = 901;
        /// <summary>EMG3-FW-02（FG19A N30）：ent.wreck 端口码（作 condition：事件处留下 / 有残骸）。</summary>
        public const ushort PortEntWreck = 605;
        /// <summary>EMG4-HIJ-01（FG19 2.7 节）：hij.hack 写端口码（role = inject：命中给目标加入侵度 phs.hack，FGR-EMG-163）。</summary>
        public const ushort PortHack = 1201;
        /// <summary>EMG4-FW-01（FG19 2.7 节、FG19A N40 / N41）：hij.hijacked / hij.seized 状态端口码（只作 condition：目标处于被劫持 / 本机被夺控或信号核槽位被封锁）。</summary>
        public const ushort PortHijacked = 1202, PortSeized = 1203;
        public const byte RoleSense = 3;
        /// <summary>EMG1-CHAIN-01：每地点因果链环形记录条数 emg.chain.ring（2 的幂，按位与取下标）与规则计数槽数（按稳定键开放寻址，槽位一经分配本场不挪）。</summary>
        public const int ChainRing = 256;
        public const int RuleSlots = 256;
        /// <summary>EMG4-CODEX-01（FGR-EMG-194）：“极限”按根出手计数的表长（2 的幂；下标 = 链号 &amp; (ChainTally − 1)，链号单调递增，最近 4096 条链互不冲突）与缺省门槛（emg.codex.extreme_count）。
        /// EMGR-TALLY-01（DEBT-EMG4CODEX01-01）：同格已是更新的链时较早那条链停计（不清新链的计数与封印位，不会误发），计 <see cref="EmgScalars.TallyEvicted"/>；计数表进快照段 <see cref="SegChainTally"/>（B10）。
        /// shortcut: 4096 格直映射、冲突保新链——同时在途超过 4096 条链时较早的链可能少记一次极限（不误发）；要精确得按链号开放寻址并在链结束时回收（DEBT-EMGRTALLY01-01，承接 FG15-SYS-02）。</summary>
        public const int ChainTally = 4096;
        /// <summary>FG15-SYS-02（DEBT-EMGRTALLY01-01）：被挤出格的旧链溢出表容量（满了丢链号较小的一半；涌现满载 / 加满实测见 FgEmergenceFuzzSelfCheck 容量探针）。</summary>
        public const int ChainTallyOverflow = 8192;
        /// <summary>FG11-ATTR-01 ④：持久链归属表长（2 的幂，直映射；512 条链 ≥ 因果链环 256 条记录能覆盖的链数，环里还在的链一定在表里；每条 40 B，共 20 KB / 地点）。</summary>
        public const int ChainOwnSlots = 512;
        public const int DefaultExtremeCount = 12;
        public const int TallyExtremeBit = 0x100;
        // ── EMG1-FLASH-01（FGR-EMG-036；fg.TbHomeTuning emg.flash.*）：刷写带宽初值（运行时取 CombatConfig 里热更层写的值，≤ 0 用这里）──
        public const int DefaultFlashBandwidth = 8;
        public const float DefaultFlashRange = 8f;
        public const float DefaultFlashStep = 4f;
        /// <summary>距离衰减的重算节拍（游戏秒；按模拟时间对齐，暂停不走、倍速同步，ADR ③“每 0.25 秒重算一次”）。</summary>
        public const double FlashInterval = 0.25;
        /// <summary>一个程序能参与刷写的指令条数上限（Active / Pause 是 byte；变体表每把武器 ≤ 3 × 256 条）。</summary>
        public const int MaxFlashLen = 250;
        // ── EMG1-TRIG-01（FGR-EMG-034 / 035；FG19A 第 2.1.1 节）：触发与子载荷的初值（运行时取 CombatConfig / 子形态表里热更层按 fg.TbHomeTuning、fg.TbSubPayload 写的值，≤ 0 用这里）──
        public const float DefaultSubDmgRatio = 0.5f;
        public const int DefaultMaxChildren = 4;
        public const int DefaultMaxPayloads = 16;
        /// <summary>命中触发的子弹药指向“5 米内其他敌对单位”（FGR-EMG-034 表第 1 行）。</summary>
        public const float ChildSeekRadius = 5f;
        /// <summary>待生成队列容量（满了拒绝并计数 SpawnLost，正常为 0；与总线同一口径，模糊测试器报告）。</summary>
        public const int PendingCapacity = 4096;
        /// <summary>子形态码 1～5（fg.TbSubPayload code 列）：子弹 / 短射程余波 / 无人机子弹（进弹体池），子区（小场脉冲）/ 子区（子区域）（进区域）。</summary>
        public const byte SubBullet = 1, SubWave = 2, SubDroneBullet = 3, SubPulse = 4, SubZone = 5;
        /// <summary>待生成种类：子载荷 / 即时宿主（格斗、力场）的定时 / 根载荷（SpawnFlight 弹体池满时顺延）/ 破片顺延 /
        /// EMG1-FIX-01 追射（根节点写 ent.projectile：命中后到点从发射者补射 1 发，FG19A 第 1.2 节第 26 行）。</summary>
        public const byte PendSub = 0, PendTimer = 1, PendRoot = 2, PendFrag = 3, PendFollow = 4;
        /// <summary>EMG2-MAT-01（FG19B §8.3 产物生成每步 ≤ 32 块）：本步生成额度用完的斑块顺延（SubForm = 物质码、Damage = 份量、ZoneRadius / ZoneLife = 半径 / 秒数、
        /// Owner = 排放者 ID、Count = 1、Gen = 斑块标志；生成时才计寿命）。</summary>
        public const byte PendPatch = 5;
        /// <summary>EMG1-FIX-01（FG19A 第 1.1 节第 6 行“向前扇形放出”）：飞行中定时空爆的子弹药扇角（度，与霰射缺省扇角同值）。shortcut: 临时值，FG15-BAL-01 调参时如需可调再进 fg.TbSubPayload。</summary>
        public const float TimerFanDeg = 30f;

        /// <summary>一份快照最多几个 Emg 段（读档防坏值）。</summary>
        public const int MaxSegments = 256;

        // ── EMG1-ENT-01（FG19 FGR-EMG-110～114；FG19B 第 6 节；fg.TbHomeTuning emg.wreck.* / emg.impact.v_min / emg.push.*）：初值（运行时取 CombatConfig 里热更层写的值，≤ 0 用这里）──
        public const float DefaultWreckSeconds = 90f;
        public const float DefaultWreckHpRatio = 0.5f;
        public const float DefaultWreckSlow = 0.5f;
        /// <summary>残骸点燃（FGR-EMG-113 作用 3，fg.TbHomeTuning emg.wreck.*）：燃点（度）、算“可燃材质”的可燃下限、每秒掉耐久比例（再 × 可燃）。</summary>
        public const float DefaultWreckIgniteTemp = 180f, DefaultWreckFlammableMin = 0.3f, DefaultWreckBurnRate = 0.2f;
        public const float DefaultImpactVMin = 4f;
        public const float DefaultPushDMin = 0.5f;
        public const float DefaultKnockSeconds = 0.2f;
        public const float DefaultShoveRefMass = 10f;
        /// <summary>残骸半径 = 原单位半径 × 本值（FGR-EMG-113）。</summary>
        public const float WreckRadiusRatio = 0.9f;
        /// <summary>实体档案种类默认的槽位（fg.TbEntityProfile 的 entity.* 行按此顺序写在档案表最前面；热更层 EmgEntityProfiles.SlotIds 同序）。</summary>
        public const short SlotProjectile = 0, SlotHeavy = 1, SlotDrone = 2, SlotSentry = 3, SlotFragment = 4, SlotMachine = 5, SlotEnemy = 6,
            SlotBoss = 7, SlotTurret = 8, SlotStructure = 9, SlotWreck = 10;
        public const int ProfileSlots = 11;
        /// <summary>材质码（evt.kill Code = 阵亡者材质；0 = 未知）。</summary>
        public const byte MatSteel = 1, MatAlloy = 2, MatComposite = 3, MatCeramic = 4, MatGlass = 5;
        /// <summary>阵亡标志：直接击毁（碎裂 / 湮灭 / 处决等不留残骸，ADR ⑦ 第 3 条）。</summary>
        public const byte DeathNoWreck = 1;
        /// <summary>evt.push 的原因端口码：击退 / 推铲（grm.mod.bounce 的击退读法）、牵引读法（fld.pull）。</summary>
        public const ushort PushCauseKnock = 112, PushCausePull = 701;
        /// <summary>残骸滑行速度低于本值视为停住（米 / 秒）。</summary>
        public const float WreckRestSpeed = 0.05f;
    }

    /// <summary>FG19 FGR-EMG-060 事件清单（封闭 29 条；码 = 端口码 − 300）。与 <see cref="CombatEventKind"/> 完全分开，不占玩法段也不占提示段。</summary>
    public enum EmgEventKind : byte
    {
        None = 0,
        Fire = 1,
        Hit = 2,
        Pierce = 3,
        Bounce = 4,
        Split = 5,
        Expire = 6,
        Prox = 7,
        Timer = 8,
        Kill = 9,
        Death = 10,
        Hurt = 11,
        Overheat = 12,
        Cooled = 13,
        Enter = 14,
        Leave = 15,
        Marked = 16,
        Uplink = 17,
        Unlink = 18,
        Pickup = 19,
        Impact = 20,
        Push = 21,
        React = 22,
        Phase = 23,
        Absorb = 24,
        Hijack = 25,
        Seize = 26,
        Release = 27,
        Beat = 28,
        Ping = 29,
    }

    /// <summary>
    /// EMG1-BUS-01：事件 Code 的取值（FGR-EMG-060 “带的数据”列；内核只认这些整数）。
    /// 载荷宿主的事件（发射 / 命中 / 穿透 / 反弹 / 终结 / 近炸 / 定时 / 击杀 / 被标记 / 吸收）：EntKind / Ent = 宿主载荷（弹体 Id 或即时出手的单位 Id），Other = 被作用的单位；
    /// 单位级事件（阵亡 / 被击 / 过热 / 冷却完成 / 接入 / 断开 / 拾取 / 夺控 / 归还）：Ent = 单位自己，Other = 对方（击杀者 / 攻击者）。
    /// Code2 平时为 0；积压保护合并时记“又合并进来几条”（ADR ④）。
    /// </summary>
    public static class EmgCode
    {
        // evt.hit：命中种类
        public const ushort HitDirect = 0, HitAfterPierce = 1, HitAfterBounce = 2, HitZoneTick = 3, HitPatch = 4, HitEcho = 5, HitChain = 6, HitHeal = 7;
        // evt.expire：原因（含“命中”，FG19A 申请 A8）
        public const ushort ExpireLife = 1, ExpireGround = 2, ExpireAbsorbed = 3, ExpireHit = 4, ExpireBounds = 5;
        /// <summary>EMG1-TRIG-01：SpawnFlight 弹体 / 子弹药撞上障碍圆（经 EmgHash 线段检测；还有障碍面反弹次数时改为反弹，EMG1-GRM-01）。</summary>
        public const ushort ExpireObstacle = 6;
        /// <summary>EMG1-GRM-01：折返的弹体回到发射者身边终结（FG19A 第 1.4 节第 41 行“在发射者身边终结”）。</summary>
        public const ushort ExpireReturn = 7;
        // evt.bounce：面
        public const ushort FaceUnit = 1, FaceObstacle = 2, FaceWreck = 3, FaceMatter = 4, FaceField = 5;
        // evt.hurt：来源
        public const ushort SrcOther = 0, SrcMelee = 1, SrcProjectile = 2, SrcZone = 3, SrcPatch = 4, SrcField = 5, SrcImpact = 6;
        // evt.unlink：原因（主动 / 切换 / 阵亡 / 断链 / 静默夜 / 区域卸载）
        public const ushort UnlinkOther = 0, UnlinkLeave = 1, UnlinkSwitch = 2, UnlinkDeath = 3, UnlinkSevered = 4, UnlinkSilentNight = 5, UnlinkUnload = 6;
        // evt.pickup：物品类
        public const ushort PickupDrop = 1, PickupScrap = 2, PickupDebris = 3;
    }

    /// <summary>EMG1-BUS-01（FGR-EMG-066）：热更层注入一条单位事件的结果。</summary>
    public enum EmgInjectResult : byte
    {
        Enqueued = 0,
        /// <summary>按需：这台单位的程序不读这个事件码，不入队（不是错误）。</summary>
        NoListener = 1,
        NoUnit = 2,
        /// <summary>只有接入 / 断开 / 拾取 / 夺控 / 归还可由热更层注入。</summary>
        NotInjectable = 3,
        /// <summary>队列已到容量且没有可合并的同类事件（不该发生，模糊测试器报告）。</summary>
        Full = 4,
    }

    /// <summary>
    /// EMG1-BUS-01：战斗事件总线的调试计数（调试层可见：<see cref="CombatKernel.EmgBusStats"/>）。不进快照、不进状态哈希，读档后从 0 计；
    /// 进存档的可靠计数（按规则 StableKey / 端口 / 实体种类）归 EMG1-CHAIN-01。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgBusStats
    {
        /// <summary>EMG2-DISC-01：本步（及上一步之后的即时调用）因果链记录的最大链深，交出后归零。</summary>
        public int DepthWork;
        /// <summary>EMG2-DISC-01：本内核生成过的子载荷代（位 n = 第 n 代）；语法发现只比“新出现的位”，读档清空后重新置位也不会重复记录。</summary>
        public int GenSeen;
        /// <summary>EMG3-META-01（DEBT-EMG2DISC01-03）：真的作用过的元程序种类（位 k = <see cref="EmgMetaConst"/> 种类 k）；语法发现“第一次用到某种元程序”，口径同 <see cref="GenSeen"/>。</summary>
        public int MetaSeen;
        public long Enqueued;
        public long Processed;
        /// <summary>积压保护合并掉的条数（计数在被合并事件的 Code2 里，不丢）。</summary>
        public long Merged;
        /// <summary>到容量仍无处合并而没入队的条数（正常为 0；不为 0 = 设计缺陷，FGR-EMG-221）。</summary>
        public long Lost;
        /// <summary>链深已到 3、不再生成后代的次数（FGR-EMG-064 EmgDepthCut）。</summary>
        public long DepthCut;
        /// <summary>一条事件唤起的监听超过 8 条被截掉的条数（FGR-EMG-065）。</summary>
        public long FanoutCut;
        /// <summary>同一载荷节点同一事件码到 3 次后不再入队的次数（FGR-EMG-065）。</summary>
        public long PerHostCut;
        /// <summary>EMG1-TRIG-01：触发器放出子载荷的次数（= evt.split 次数，不论有没有程序读 evt.split）、生成了几份子载荷、因弹体池 / 区域满或同链存活已满而顺延的步次、
        /// 未被唤起（链深截断 / 事件被合并）而作废的待生成请求、队列满没入队的请求（应为 0）、即时命中被残骸挡下的次数、SpawnFlight 弹体 / 子弹药撞障碍的次数、根弹体实体化次数。</summary>
        public long Splits;
        public long SubSpawned;
        public long SpawnDeferred;
        public long SpawnDropped;
        public long SpawnLost;
        public long CoverAbsorbed;
        public long ObstacleHits;
        public long FlightShots;
        /// <summary>唤起的触发读端（子载荷生成归 EMG1-TRIG-01）与条件 / 感知读端（效果执行归 EMG1-FW-01 / FW-02）。</summary>
        public long TriggerWakes;
        public long ListenWakes;
        /// <summary>近炸求值次数（没有程序读 evt.prox 时应为 0）。</summary>
        public long ProxEvals;
        /// <summary>出队顺序不是 Seq 递增的次数（应为 0）。</summary>
        public long OrderErrors;
        /// <summary>处理完一步仍有剩余（顺延到下一步）的步数。</summary>
        public long StepsDeferred;
        /// <summary>EMG1-ENT-01：飞行弹体被残骸吸收 / 撞残骸反弹的次数、生成的破片、弹体池满没放出的破片（正常为 0，模糊测试器报告）、撞击与位移次数（不论有没有程序读）。</summary>
        public long WreckAbsorbs;
        public long WreckBounces;
        public long FragSpawned;
        public long FragLost;
        public long Impacts;
        public long Pushes;
        /// <summary>EMG3-TMP-01（调试计数，不进快照）：出拍时发出的 evt.beat 条数、用掉 tmp.sync 的次数（每机器每拍 ≤ 1）、节拍余振次数（en.kinetic × evt.beat）。</summary>
        public long BeatsEmitted;
        public long BeatSyncs;
        public long BeatPulses;
        /// <summary>EMG3-SQD-01（调试计数，不进快照；逐台的转发 / 限流计数在 <see cref="EmgRelay"/>，进快照）：中继转发触发、限流未转发、信号脉冲广播、脉冲送达次数。</summary>
        public long RelayForwarded;
        public long RelayCapped;
        public long PingsSent;
        public long PingsDelivered;
        public int LastSeq;
        public int HasLast;
        public int LastDepthCutChain;
        public int LastFanoutCutChain;
        public int MaxPending;
        public int LastStepProcessed;
    }

    /// <summary>
    /// EMG1-BUS-01：当前正在结算的出手 / 载荷（宿主五元组的运行时副本）。只在一次出手（<c>EmgShotBegin</c> → <c>EmgShotEnd</c>）或一发弹体的命中结算期间有效，
    /// 让统一扣血入口 DamageUnit / Kill 知道这次伤害归哪个载荷（evt.hit / evt.kill 的宿主、evt.hurt 的来源与链）。瞬时量：不进快照、不进哈希。
    /// </summary>
    public struct EmgCtx
    {
        /// <summary>宿主程序（−1 = 不在载荷结算里）。</summary>
        public int Prog;
        public int Chain;
        /// <summary>宿主实体的稳定 ID（弹体 Id / 出手单位 Id）。</summary>
        public int Ent;
        /// <summary>出手单位的槽位（−1 = 不明）：只有它造成的伤害算本载荷的命中 / 击杀（反伤、别人的伤害不算）。</summary>
        public int Owner;
        public byte Node;
        public byte Depth;
        public EmgEntKind EntKind;
        public byte HurtSrc;
        public ushort HitCode;
        /// <summary>本次出手已命中几个单位（evt.hit 的 HitIdx 放在 Value2）。</summary>
        public ushort Hits;
        /// <summary>EMG2-REACT-02：宿主是区域时，区域的落下时刻与节拍长度（布区“只在落点弹一次”）。</summary>
        public double ZoneBorn;
        public float ZoneTick;
        /// <summary>DamageUnit → Kill 的溢出伤害（evt.kill Value）。</summary>
        public float Overflow;
        /// <summary>本宿主每条事件读端已入队几次（2 比特一条，与弹体 TrigUsed 同口径；弹体宿主进出时与弹体互相拷贝）。</summary>
        public uint TrigUsed;
        // ── EMG1-TRIG-01：本载荷的“母载荷参数”（触发器放子载荷时用，生产点随事件记进待生成队列；瞬时量）──
        /// <summary>母载荷伤害（子载荷 = × emg.sub.dmg_ratio）。</summary>
        public float Damage;
        /// <summary>EMG1-FIX-01 审查修复：这一击的伤害（区域 = 一个节拍 Dps × 节拍；0 = 同 <see cref="Damage"/>）。追射按它 × param2，不把每秒伤害当一击。</summary>
        public float Strike;
        /// <summary>母载荷所属武器下标（子弹药的外观与归属；−1 = 没有）。</summary>
        public int Weapon;
        /// <summary>出手单位 Id（出手者已不在时 0）。</summary>
        public int OwnerId;
        public byte Faction;
        /// <summary>载体（CombatCarrier）：格斗 / 力场的触发只按主目标一次。</summary>
        public byte Carrier;
        /// <summary>主目标单位 Id（格斗 / 力场按它只触发一次）。</summary>
        public int MainTarget;
        /// <summary>母落区半径 / 存续（布区子区按比例）。</summary>
        public float ZoneRadius;
        public float ZoneLife;
        /// <summary>要带给子弹药的弹体标志（治疗 / 无人机出手）。</summary>
        public EmgProjFlags PFlags;
        /// <summary>1 = 本宿主是 SpawnFlight 根弹体（击毁改由命中致死回报）。</summary>
        public byte Flight;
        /// <summary>EMG1-FUZZ-01（FGR-EMG-060 第 6 行、FG19A 申请 A8）：1 = 本次出手是当场结算的载荷（即时射弹 / 重炮 / 格斗 / 力场 / 即时修复），出手结束 = 载荷终结，发 evt.expire。
        /// 飞行弹体、布区、无人机各自在弹体 / 区域 / 无人机结束时发，不置位。</summary>
        public byte Instant;

        public static EmgCtx None => new EmgCtx { Prog = -1, Owner = -1 };

        /// <summary>
        /// 只记伤害来源、不做宿主（Prog = −1）：区域节拍等由 <paramref name="owner"/> 的载体造成的伤害据此给 evt.hurt 填来源码。
        /// EntKind 非 None 表示“这段结算里出手者 = owner 的伤害来自这个载体”，owner 可以是 −1（出手者已不在）。
        /// </summary>
        public static EmgCtx Source(int owner, EmgEntKind kind, byte src) => new EmgCtx { Prog = -1, Owner = owner, EntKind = kind, HurtSrc = src };
    }

    /// <summary>事件里实体的种类（ADR ④：实体用稳定 ID，不用下标）。</summary>
    public enum EmgEntKind : byte
    {
        None = 0,
        Unit = 1,
        Projectile = 2,
        Drone = 3,
        Zone = 4,
        Patch = 5,
        Wreck = 6,
        Field = 7,
    }

    /// <summary>
    /// 一条涌现事件（FGR-EMG-061；ADR ④ 布局，固定 56 字节）：
    /// 0 Kind / Depth / EntKind / OtherKind；4 Code / Code2（ushort，放得下规则下标与端口码）；8 Ent / Other / Prog / Chain / Seq；28 Node + 3 字节填充；32 Value / Value2；40 Pos。
    /// <see cref="Seq"/> 是总线自己的计数器（<see cref="EmgScalars.EmgSeq"/>，不与 CombatEvent.Seq 共用，FGR-EMG-213），只在总线内比先后（回绕安全的差值比较）。
    /// </summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgEvent
    {
        public EmgEventKind Kind;
        public byte Depth;
        public EmgEntKind EntKind;
        public EmgEntKind OtherKind;
        public ushort Code;
        public ushort Code2;
        public int Ent;
        public int Other;
        /// <summary>宿主程序下标（−1 = 没有程序）。</summary>
        public int Prog;
        public int Chain;
        public int Seq;
        public byte Node;
        public byte Pad0;
        public short Pad1;
        public float Value;
        public float Value2;
        public double2 Pos;
    }

    [Flags]
    public enum EmgProgramFlags : ushort
    {
        None = 0,
        /// <summary>根节点需要飞行（ADR ③：武器置 SpawnFlight）。</summary>
        NeedsFlight = 1,
        /// <summary>含接入固件的核心指令（FGR-EMG-037：信号离开时剥离）。</summary>
        HasCore = 2,
        /// <summary>EMG3-META-01：节点里有元程序（meta.* 写端）——没有本位的程序不走任何元程序判定（O(1) 早退出，金标准逐字不变）。</summary>
        HasMeta = 4,
        /// <summary>EMG3-META-01（FGR-EMG-040 反转）：程序表里紧随其后（下标 + 1）是逆序树；开火时按 meta.reverse 的条件读端（本机积热 ≥ 幅度）选用。</summary>
        HasReverse = 8,
        /// <summary>本行是前一行的逆序树（只经 CombatKernel.AddProgramPair 登记，不参与去重）。</summary>
        IsReverse = 16,
        /// <summary>EMG3-FUSE-01（ADR ② 落点接线）：程序有接线复制出的 <see cref="EmgInstrFlags.Anchored"/> 指令（在全部节点指令之后的尾段）——没有本位的程序不走任何落点判定（O(1) 早退出）。</summary>
        HasAnchor = 32,
        /// <summary>EMG4-HIJ-02（FG19 FGR-EMG-164）：镜像复制品（1 代程序，根节点代号 1）——不能再被复制；持有它的单位按程序条数占自己的刷写带宽。</summary>
        IsCopy = 64,
        /// <summary>EMG4-FW-01（FG19A N40 劫持中继）：程序里有“读 hij.hijacked condition、写 grm.inherit”的指令——它劫持的敌机改刷本程序（去核心列表，按带宽截断，FGR-EMG-036 / 163）。</summary>
        HijackFlash = 128,
    }

    [Flags]
    public enum EmgInstrFlags : ushort
    {
        None = 0,
        /// <summary>编译期继承来的副本（FGR-EMG-033）。</summary>
        Inherited = 1,
        /// <summary>接入固件的核心指令。</summary>
        Core = 2,
        /// <summary>容量溢出（预览可见、不执行）。</summary>
        Overflow = 4,
        /// <summary>落点接线复制来的效果写端（ADR ②，阶段 3）。</summary>
        Anchored = 8,
        // ── 目标偏好（FGR-EMG-017 / FG19A A5）：只在 grm.mod.homing / grm.mod.chain 写端行上，由编译器按“写同键的各条指令的读端”按位并好；
        //    内核挑目标按固定顺序：homing 已标记 > 热信号 > 最近；chain 已标记 > 导电 > 最近（chain 只有“已标记”一种偏好时只跳已标记目标）。执行归 EMG1-GRM-01。
        /// <summary>偏好已标记目标（读 evt.marked）。</summary>
        PreferMarked = 16,
        /// <summary>寻的偏好热信号（读 prop.heat）。</summary>
        PreferHeat = 32,
        /// <summary>连锁偏好导电目标（读 prop.conductive）。</summary>
        PreferConductive = 64,
        // ── EMG1-FW-01（DEBT-EMG1GRM01-05）：子节点上的旧读法动词行，fg.TbPortCarrier 的 mag 列（哪个参数乘声明幅度）由编译器写成这三位；
        //    三位都没有 = 参数已是最终值（数值端口按固件旧字段解析好的行）。根节点上的旧动词行由热更层折进读法，内核不读这三位。
        MagA = 128,
        MagB = 256,
        MagC = 512,
        /// <summary>EMG1-FW-02：只走声明的固件（没有旧读法轨）在根节点上的效果写端——阶段 1 由内核在这条指令的生效事件处直接执行
        /// （<see cref="CombatLogic"/>.EmgRootGated：排放 / 注电 → 驻留区 + 状态位，A 半径、B 秒数、C 状态位 + 1，Mag 位指明哪个参数乘幅度）。
        /// 有旧读法轨的固件根节点效果仍由热更层折进读法（不带本位，内核不执行，避免两轨同时结算）。</summary>
        RootKernel = 1024,
        /// <summary>
        /// EMG4-CLEAN-01（FG-GAP-207 / 208、DEBT-EMG3META01-01）：程序尾段的“根节点读法行”——根节点上位于条件 / 随机元程序下游（正序或逆序树任一棵）的那几条固件，
        /// 读法贡献不折进武器静态读法，由热更层逐条记成本行（Verb = 旧读法动作码 1～25，A / B / C 已乘幅度，Param2 = 落位 0 命中 / 1 中点 / 2 自身，Ordinal = 来源指令序号），
        /// 内核在出手 / 命中处按本次放行位补到读法副本上（<see cref="CombatLogic"/>.EmgGatedReading）。只在尾段、只读不写端口；不进快照（程序是内容）。
        /// </summary>
        LegacyRoot = 2048,
    }

    [Flags]
    /// <remarks>EMG2-MAT-01（格式 17，DEBT-EMG1TRIG01-05）：8 位用满后扩到 16 位；快照里低 8 位留在原字段，高 8 位作为段尾追加字段（短段读到取 0）。</remarks>
    public enum EmgProjFlags : ushort
    {
        None = 0,
        /// <summary>子弹药：跳过根读法，只执行自己节点的指令（ADR ③）。</summary>
        Sub = 1,
        /// <summary>破片：2 代、没有程序（FGR-EMG-114）。</summary>
        Fragment = 2,
        /// <summary>抛射弹道。</summary>
        Lob = 4,
        /// <summary>EMG1-BUS-01：在近炸读端半径内（进入时发一次 evt.prox，离开后清掉；重复进入受每宿主上限约束）。</summary>
        ProxIn = 8,
        /// <summary>EMG1-TRIG-01：根载荷实体化（武器 SpawnFlight）——命中时按原“当场结算”那一下结算（读法、标记、标记跳转、重炮读法），撞障碍即止。</summary>
        Flight = 16,
        /// <summary>EMG1-TRIG-01：治疗载荷（维修命中放出的子载荷）：碰己方单位，命中 = 修复（evt.hit Code = 修复）。</summary>
        Heal = 32,
        /// <summary>EMG1-TRIG-01：重炮熔穿过载的这一发（开火时已积热 / 发反应，命中时加穿甲）。</summary>
        Overload = 64,
        /// <summary>EMG1-TRIG-01：无人机开火实体化的弹体（命中按无人机读法：伤害基数是无人机伤害、以无人机为锚）。</summary>
        ViaDrone = 128,
        /// <summary>EMG2-MAT-01（DEBT-EMG1TRIG01-05）：入口 = 驻守开火 / 炮塔自动开火（原即时命中 DeliverInstant(…, namedReactions: false)）实体化的弹体——
        /// 命中照原入口不发具名反应（标记跳转），与不需要飞行时逐字一致；编队攻击 / 直控（FireAtCore）的弹体不带此位。</summary>
        NoNamed = 256,
        /// <summary>EMG4-FUZZ-01（#390，FG19A 第 1.1 节第 12 行）：本载荷节点有 prop.mass 写端（质量已 × 幅度写进 <see cref="CombatProjectile.Mass"/>）——命中比它轻的单位撞退。
        /// 出手时由 EmgInitFlight 按节点判一次，命中处 O(1) 查本位（高 8 位，随快照记号段尾字段持久）。</summary>
        Massive = 512,
        /// <summary>EMG4-FUSE-02（FG19A 第 4.2 节追射行）：接线的追射弹（改打 5 米内第二目标）——命中点是 A 的落点，执行 B（CombatLogic.EmgAnchorHit）。随快照记号段尾字段持久。</summary>
        AnchorFollow = 1024,
        /// <summary>EMG4-FUSE-02（FG19A 第 4.2 节 fld.* 行“被反射的弹体”）：被带场落点接线的偏折场反射的弹体——命中点以场主人的武器程序执行 B。随快照记号段尾字段持久。</summary>
        AnchorReflect = 2048,
    }

    /// <summary>
    /// EMG1-GRM-01（FG19A 第 3.1 节；ADR-EMG-001 ②）：内核动词码 = 指令行 <see cref="EmgInstr.Verb"/>（热更层 EmgCatalog.Verbs 下标 + 1，按武器载体解析好）。
    /// 1～25 是旧读法动词（CarrierReadingVerb 同值，不改）：根节点上的由热更层折进武器读法，内核在根节点只认其中的 <see cref="Chain"/>（连锁按目标偏好挑目标）；
    /// 子节点（子弹药 / 子区 / 小脉冲）上的旧动词由子载荷自己执行（EMG1-FW-01，DEBT-EMG1GRM01-05：下面列出的几个，其余旧动词编译不到子节点）。
    /// 26 起是新动词，内核按动词执行，不认端口名以外的任何内容 ID（FGR-EMG-013）。
    /// </summary>
    public enum EmgVerb : byte
    {
        None = 0,
        /// <summary>旧读法“伤害”：子节点上 a = 子载荷伤害倍率。</summary>
        Dmg = 1,
        /// <summary>旧读法“余击”：子弹药命中后再打 a 个 c 米内的其他目标，各 b 倍。</summary>
        Extra = 3,
        /// <summary>旧读法“连锁”（= CarrierReadingVerb.Chain）。</summary>
        Chain = 5,
        /// <summary>旧读法“爆圈”：子弹药命中处 a 米内的其他目标各吃 b 倍。</summary>
        Blast = 6,
        /// <summary>旧读法“环扫”：子区落下时 a 米内的目标各吃一次 b 倍。</summary>
        Sweep = 7,
        /// <summary>旧读法“回响”：子区收回（到期）时再结算一次，c 倍。</summary>
        Echo = 8,
        /// <summary>旧读法“牵引”：子区落下时把 b 米内的目标拉近 a 米。</summary>
        Pull = 9,
        /// <summary>旧读法“击退”：子区落下时把区内目标推开 a 米。</summary>
        Knock = 10,
        /// <summary>旧读法“破甲”：子载荷对正面装甲的减伤少 a（0～1）。</summary>
        Armor = 12,
        /// <summary>旧读法“触及”：子区半径 + a 米。</summary>
        Reach = 24,
        Steer = 26,
        PassThrough = 27,
        Ricochet = 28,
        Multi = 29,
        Return = 30,
        Orbit = 31,
        Lob = 32,
        Drift = 33,
        SubPayload = 34,
        Mark = 35,
        Emit = 36,
        Spread = 37,
        Inject = 38,
        Spawn = 39,
        Fragment = 40,
        Salvage = 41,
        Mass = 42,
        Link = 43,
        Field = 44,
        /// <summary>grm.inherit：编译期扩大继承（FGR-EMG-033），内核不执行。</summary>
        Inherit = 45,
    }

    /// <summary>EMG1-GRM-01：在飞弹体的弹道修饰状态（进快照：Emg 弹体段尾部追加）。</summary>
    [Flags]
    public enum EmgProjMods : byte
    {
        None = 0,
        /// <summary>寻的转向中（剩余修正角 <see cref="CombatProjectile.SteerLeft"/>）。</summary>
        Steer = 1,
        /// <summary>命中后会折返。</summary>
        Return = 2,
        /// <summary>正在折返（飞回发射者）。</summary>
        Returning = 4,
        /// <summary>正在绕发射者转圈（<see cref="CombatProjectile.ModT"/> = 已转弧度）。</summary>
        Orbit = 8,
        /// <summary>侧偏过（穿过偏折场时按概率不被反射）。</summary>
        Drift = 16,
        /// <summary>穿透过（之后的命中 evt.hit Code = 穿透后）。</summary>
        Pierced = 32,
        /// <summary>反弹过（之后的命中 evt.hit Code = 反弹后）。</summary>
        Bounced = 64,
        /// <summary>折返途中已命中过 1 次（之后只飞回发射者，不再碰单位）；或已回到发射者身边。</summary>
        ReturnHit = 128,
    }

    /// <summary>程序表一行（ADR ②，16 字节）。<see cref="FirstNode"/> 是节点表里的绝对下标；表只追加、不改写、不压实。</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgProgram
    {
        public int FirstNode;
        public byte NodeCount;
        public byte InstrTotal;
        public EmgProgramFlags Flags;
        /// <summary>本程序监听的事件码（位 k = 事件码 k，1～29）。</summary>
        public uint ListenMask;
        /// <summary>每次出手的热量（编译期算好，FGR-EMG-016）。</summary>
        public float HeatPerShot;
        /// <summary>EMG3-FUSE-01（FGR-EMG-044 熔合线索）：本程序一次出手（= 一条因果链）里同现的熔合配方端口对（位 i = 配方书第 i 条，编译期按端口算好；格式 19 起进快照）。</summary>
        public uint ClueMask;
    }

    /// <summary>程序树的一个节点（ADR ②，16 字节）。<see cref="FirstInstr"/> 是指令表里的绝对下标；根节点 Parent = −1、Gen = 0。</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgNode
    {
        /// <summary>父节点（程序内序号；根 = −1）。</summary>
        public sbyte Parent;
        /// <summary>代号 0～2（FGR-EMG-031）。</summary>
        public byte Gen;
        public EmgEventKind TrigEvent;
        /// <summary>份数（子载荷个数）。</summary>
        public byte TrigCount;
        /// <summary>触发参数（定时秒 / 近炸半径）。</summary>
        public float TrigParam;
        public int FirstInstr;
        /// <summary>子形态（fg.TbSubPayload 行码）。</summary>
        public byte SubForm;
        public byte InstrCount;
        /// <summary>继承掩码（FGR-EMG-045：位 g = 从第 g 代祖先继承了修饰）。</summary>
        public byte InheritMask;
        /// <summary>元程序位（阶段 3，EMG3-META-01）：子节点 = 放出它的触发器的程序序号 + 1（元程序按序号判“下游段”，FGR-EMG-040；0 = 程序没有元程序）；根节点恒 0。</summary>
        public byte MetaMask;
    }

    /// <summary>一条指令（ADR ②，28 字节）：内核按 <see cref="Verb"/> 分派，端口码只用于监听掩码与规则匹配。</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgInstr
    {
        public ushort Port;
        public byte Role;
        /// <summary>A 的落点种类（落点接线，阶段 3；与 Role 共用填充）。</summary>
        public byte AnchorKind;
        /// <summary>fg.TbPortCarrier 按本武器载体解析好的内核动词（EmgCatalog.Verbs 下标）。</summary>
        public byte Verb;
        /// <summary>程序序号（刷写带宽从末尾截断用，FGR-EMG-036）。</summary>
        public byte Ordinal;
        public EmgInstrFlags Flags;
        public float Amount;
        public float Param2;
        public float A;
        public float B;
        public float C;
    }

    /// <summary>
    /// 每单位的涌现状态“基本段”（ADR ⑦ / ⑩ 格式 16）。阶段 2 起在段尾追加温度、电荷、累积量、相态、抗性覆盖；
    /// 爆炸反应装甲 EraMask / EraRefillT 由 EMG1-FW-01 追加在段尾（短段读到时按满块、计时 0，ADR ⑩）。
    /// </summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgUnitState
    {
        /// <summary>上一个接触节拍所在物质的掩码（evt.enter / evt.leave 做差用，ADR ④）：位 1～17 物质码（接触节拍写），位 18～23 场（StepFields 写，EMGR-FIELD-01），见 <see cref="EmgFieldConst.MatterBits"/>。</summary>
        public uint PrevMatterMask;
        /// <summary>外部血量单位最后一次受击的攻击者单位 ID 与链 ID（击杀归属，ADR ⑦ 第 2 条）。</summary>
        public int LastHitBy;
        public int LastHitChain;
        /// <summary>EMG1-BUS-01（FGR-EMG-060 第 13 行）：1 = 过热过、还没回落到阈值 × emg.heat.cool_ratio 以下（回落时发 evt.cooled 并清 0）。
        /// 只在地点有程序读 evt.cooled 时才置位（没有程序的地点逐字不变）。格式 16 单位段尾部追加的第 5 个字段，短段读到取 0。</summary>
        public byte HeatLatch;
        /// <summary>EMG2-RECL-01：最近一次回收修复的结果（<see cref="EmgReclaimConst"/>.Note*；悬停写原因）。放在 HeatLatch 后的对齐空位里，不增大单位记录。快照 17 单位段尾追加（短段取 0 = 没有记录）。</summary>
        public byte ReclaimNote;
        /// <summary>EMG3-CHS-01（FGR-EMG-140 / 141，ADR ⑧）：底盘特性机制（<see cref="EmgTraitConst"/>，0 = 没有）。热更层按 fg.TbChassisTrait 在生成 / 装配变化时写，内核只认机制、不认底盘 ID。
        /// 放在 ReclaimNote 后的对齐空位里，不增大单位记录（ADR ⑬）。快照 18 单位段尾追加（短段 / 读 ≤ 17 版取 0）。</summary>
        public byte Trait;
        /// <summary>EMG1-ENT-01：本单位质量（0 = 按档案 / 种类推算，见 CombatLogic.EmgUnitMass）。单位段第 6 个字段，短段读到取 0。</summary>
        public float Mass;
        /// <summary>EMG1-ENT-01：待处理的阵亡标志（外部血量单位收到“直接击毁”致死请求时置 <see cref="EmgConst.DeathNoWreck"/>，热更层判死回到阵亡入口时读走）。单位段第 7 个字段。</summary>
        public byte DeathFlags;
        /// <summary>EMG1-FW-01（FGR-EMG-233）：爆炸反应装甲“缺块掩码”（位 b = 1 表示第 b 块已起爆、还没补回；低 N/2 位 = 左裙从前到后，其后 N/2 位 = 右裙从前到后）。
        /// 存缺块而不存完整块：0 = 满块，短段读到取 0 自然满块（FGR-EMG-211 只追加）。单位段第 8 个字段。</summary>
        public ushort EraMiss;
        /// <summary>EMG1-FW-01：补块计时（秒，满块时归零；再次被击不重置）。单位段第 9 个字段，短段读到取 0。</summary>
        public float EraRefillT;
        // ── EMG2-MAT-01（ADR ⑥ ⑦ ⑩ 版本 17：阶段 2 状态段一次铺好，单位段第 10～31 个字段，短段 / 读 ≤ 16 版取 0）。累积与相态的结算归 EMG2-PHS-01，传导归 EMG2-RULE-01。
        /// <summary>单位温度（度，0 = 常温未记）。</summary>
        public float Temp;
        /// <summary>7 个累积量（FGR-EMG-100）：AccA = 寒量、结构积热、电荷、腐蚀度；AccB = 磁化度、着火度、入侵度。</summary>
        public float4 AccA;
        public float3 AccB;
        /// <summary>相态位（位 k = 第 k 个累积量的相态已进入）。</summary>
        public ushort PhaseMask;
        /// <summary>
        /// EMG2-RECL-01（FGR-EMG-115“每秒最多一次”）：最近一次回收修复拆解残骸的时刻，与 <see cref="FieldCdQ"/> 同一刻度（0.1 秒取模 65535 再 +1，0 = 从没拆过）；按模拟时钟，暂停不走、倍速同比。
        /// 放在 PhaseMask 后的对齐空位里，不增大单位记录（ADR ⑬ 每单位 ≤ 108 字节；结构字段顺序与快照顺序无关，快照按字段逐个写）。
        /// shortcut: 刻度每 1.8 小时回绕一次，回绕点前后 1 秒内可能误判冷却中、少修一次；要精确就改成 double 并先改 ADR ⑬ 预算。快照 17 单位段尾追加（短段取 0）。
        /// </summary>
        public ushort ReclaimCdQ;
        /// <summary>每量一个计时（同 AccA / AccB 的顺序；EMG2-PHS-01 定为剩余秒倒计时，按游戏秒推进）：在相态中 = 剩余最短停留 / 定时相态剩余时长；不在相态中 = 免疫窗剩余秒（ADR ⑥ guard）。0 = 没有。</summary>
        public float4 PhsTA;
        public float3 PhsTB;
        /// <summary>6 个运行时抗性覆盖（ADR ⑦，0～255 映射 0～1；有效抗性 = max(档案值, 覆盖值)），按 EmgProfile 抗性列顺序：寒、热、电、腐蚀、磁、入侵（劫持）。</summary>
        public byte Res0, Res1, Res2, Res3, Res4, Res5;
        /// <summary>
        /// EMG2-FLD-01 修复轮（FG19A 第 1.4 节第 43 行“偏折内置冷却 3 秒”）：被击门控的偏折场最近一次展开的时刻，按 0.1 秒刻度取模 65535 再 +1（0 = 从没展开过）。
        /// 放在 Res5 后的对齐空位里，不增大单位记录（ADR ⑬ 每单位 ≤ 108 字节）。shortcut: 刻度每 1.8 小时回绕一次，回绕点前后 3 秒内挨打可能误判冷却中、少展开一次；要精确就改成 double 并先改 ADR ⑬ 预算。快照 17 单位段尾追加（短段取 0）。
        /// </summary>
        public ushort FieldCdQ;
        /// <summary>EMG2-REACT-01（FG19B C06 bhv.stick）：被胶膜固化粘住的剩余秒（&gt; 0 = 能开火、不能移动、不受推动；归零时清掉胶膜沾染）。快照 17 单位段尾追加（短段取 0）。</summary>
        public float StickT;

        /// <summary>阶段 2 状态段是否全为缺省（EmgActive 与 StateHash 金标准用：没有物质 / 相态时哈希逐字不变）。</summary>
        public bool Stage2Default => Temp == 0f && math.all(AccA == 0f) && math.all(AccB == 0f) && PhaseMask == 0 && math.all(PhsTA == 0f) && math.all(PhsTB == 0f)
                                     && (Res0 | Res1 | Res2 | Res3 | Res4 | Res5) == 0 && StickT == 0f && FieldCdQ == 0 && ReclaimCdQ == 0 && ReclaimNote == 0;
    }

    /// <summary>残骸（ADR ⑦；独立小结构，不是单位，不被索敌 / 编队 / 攻城当目标）。生成与挡弹归 EMG1-ENT-01。</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgWreck
    {
        public double2 Pos;
        public double Born;
        /// <summary>到期时刻（野外 90 秒；家园 / 前哨长期 = 正无穷）。</summary>
        public double Until;
        /// <summary>驻留物质开始时刻（W01 / W02“在斑块里 ≥ 2 / 3 秒”）。</summary>
        public double DwellSince;
        public float Radius;
        public float Hp;
        public float MaxHp;
        public float Mass;
        public float Temp;
        public float Charge;
        /// <summary>稳定 ID（每地点单调，<see cref="EmgScalars.NextWreckId"/>）。</summary>
        public int Id;
        public int Chain;
        /// <summary>来源单位的外部键（回收与对账用）。</summary>
        public int SrcExtKey;
        public uint Coat;
        // EMGR-FIELD-01（ADR-EMG-001 ④ 改写）：原 PrevMatterMask 已删——残骸不发 evt.enter / leave（没有程序读残骸的进出事件），快照段 10 第 16 个字段保留为 0 占位
        /// <summary>实体档案下标 + 1（0 = 种类默认）。与 <see cref="CombatWeapon.ProgramRef"/> 同一做法：结构默认值就是“种类默认”，生成残骸时漏写不会误指第 0 号档案；读写一律用 <see cref="Profile"/>。</summary>
        public short ProfileRef;
        /// <summary>来源单位种类（<see cref="CombatUnitKind"/>）。</summary>
        public byte SrcKind;
        public byte DwellMatter;
        /// <summary>1 = 不可拆解回收（己方机器的残骸，ADR ⑦ T5 核实前一律带）。</summary>
        public byte NoSalvage;
        public byte Pad0;
        public short Pad1;
        // ── EMG1-ENT-01：被推动（推铲 / 击退）的滑行状态（残骸段尾部追加，短段读到取 0 = 静止）──
        /// <summary>当前速度（米 / 秒）与匀减速度（米 / 秒²）；速度降到 <see cref="EmgConst.WreckRestSpeed"/> 以下停住。</summary>
        public float2 Vel;
        public float Decel;
        /// <summary>本次推动已滑行的距离（停住时 ≥ emg.push.d_min 发 evt.push）。</summary>
        public float PushDist;
        /// <summary>推动它的单位 ID（撞击伤害的攻击者）与原因端口码。</summary>
        public int PushBy;
        public ushort PushCause;
        /// <summary>EMG1-CHAIN-01（ADR ⑨ 产物归属，修复轮）：击毁者单位 ID（持久，进残骸段第 27 个字段；占 PushCause 后的对齐空位，结构仍 120 字节）。环被覆盖 / 读档后悬停“谁造成的”至少还有它。0 = 不明。</summary>
        public int Killer;
        /// <summary>EMG4-CODEX-01（DEBT-EMG1CHAIN01-02，ADR ⑨ 归属，FG11-ATTR-01 起 8 格）：持久归属——击毁者 + 之后打碎它的单位（满格先挤在场的非己方机器、再挤最早的己方），环被覆盖 / 读档后仍完整。
        /// 残骸段尾部追加第 28～31 个字段，短段（本卡之前的快照）读到取 0 = 回落“击毁者 + 环”的旧读法。结构 120 → 136 字节；FG11-ATTR-01 扩到 8 格后 152 字节（256 块 ≈ 38 KB，ADR ⑬ 已同步）。</summary>
        public EmgOwners Owners;

        /// <summary>实体档案下标（继承原单位；−1 = 种类默认）。不钳位：−2 这类坏值照原样留着，由校验拒绝。</summary>
        public short Profile
        {
            get => (short)(ProfileRef - 1);
            set => ProfileRef = (short)(value + 1);
        }
    }

    /// <summary>EMG1-CHAIN-01（FGR-EMG-180；ADR ⑨）：因果链节点种类。ADR 列的出手 / 触发 / 规则 / 相变 / 转发 / 合并 / 教义之外，阶段 1 还记热更注入、残骸、破片与链深截断（因果链末端“链深已达上限”）。</summary>
    public enum EmgChainNode : byte
    {
        None = 0,
        Shot = 1,
        Trigger = 2,
        Rule = 3,
        Phase = 4,
        Relay = 5,
        Merge = 6,
        Doctrine = 7,
        Inject = 8,
        Wreck = 9,
        Fragment = 10,
        DepthCut = 11,
        /// <summary>EMG1-FW-01（FGR-EMG-233）：爆炸反应装甲起爆——evt.hurt 链上的“触发”节点（SrcUnit = 宿主，Other = 攻击者，Key = 端口 ent.fragment 的事件码位 = Hurt，Aux = 块位 + 1）。</summary>
        Era = 12,
        /// <summary>EMG1-FW-01（FGR-EMG-184）：友伤——破片伤到同阵营单位（SrcUnit = 受伤单位，Other = 破片归属单位）。</summary>
        Friendly = 13,
    }

    /// <summary>
    /// EMG1-CHAIN-01（FGR-EMG-180；ADR ⑨）：一条因果链记录，48 字节、只含值类型。每地点 <see cref="EmgConst.ChainRing"/> 条环形缓冲，满了覆盖最旧的；
    /// <b>不进快照、不进 StateHash</b>（与“反应日志不存档”一致），读档后从空环开始。热更层只在打开因果链叠加 / 悬停时读（O(环长)）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgChainRec
    {
        public int Chain;
        /// <summary>引起它的另一条链（跨链：破片的链是打击者的，Parent = 残骸的链；没有 0）。</summary>
        public int Parent;
        public EmgChainNode Kind;
        public byte Depth;
        /// <summary>1 字节附加码（触发：子代号；破片：片数；反应装甲块位，ADR ⑨ 2026-10-26）。</summary>
        public byte Aux;
        public byte Pad0;
        /// <summary>端口码或规则稳定键（出手 0；触发 = 唤起的事件码；规则 = 稳定键；残骸 = 来源单位种类；注入 = 事件码）。</summary>
        public int Key;
        /// <summary>源单位 ID（出手者 / 打击者 / 被击毁者；0 = 不明）。</summary>
        public int SrcUnit;
        /// <summary>第二个单位 ID（规则：目标；残骸：击毁者；其余 0）。</summary>
        public int Other;
        public double2 Pos;
        public double Time;
    }

    /// <summary>EMG1-CHAIN-01：规则计数槽的反馈进给（最后一次的位置 / 来源 / 目标；不进快照，热更层弹字与日志用）。</summary>
    public struct EmgRuleFeed
    {
        public double2 Pos;
        public int Src;
        public int Target;
    }

    /// <summary>EMG1-ENT-01（ADR ⑦ 第 5 条“合并请求”）：一步内某个外部血量单位累计的持续类伤害（区域节拍 / 状态持续伤害 / 斑块接触），步末合成一条伤害请求。瞬时量，不进快照。</summary>
    public struct EmgMergeReq
    {
        public int Slot;
        public float Damage;
        /// <summary>伤害最大的那一份的攻击者单位 ID 与它的伤害。</summary>
        public int By;
        public float ByDamage;
    }

    /// <summary>
    /// EMG1-ENT-01（FG19 FGR-EMG-111；ADR ⑦“静态属性走档案表”）：一行实体档案（热更层按 fg.TbEntityProfile 编好：实体 / 底盘行的 −1 已换成材质值）。
    /// 前 <see cref="EmgConst.ProfileSlots"/> 行是种类默认（槽位见 EmgConst.Slot*），其后是“种类 × 材质 / 底盘”的组合行，单位的 EProfile 指向它们。不进快照（表数据，读档沿用当前的）。
    /// </summary>
    public struct EmgProfile
    {
        /// <summary>质量（0 = 按规则推算：敌人 8 × 半径²，限 1～80）。</summary>
        public float Mass;
        public float Conductive;
        public float Flammable;
        public float Magnetic;
        /// <summary>寒、热、电、腐蚀、磁、入侵六列抗性（相变累积速度读，阶段 2）。</summary>
        public float ResistCold, ResistHeat, ResistElec, ResistCorrode, ResistMag, ResistHack;
        public float Brittle;
        /// <summary>材质码（EmgConst.Mat*）。</summary>
        public byte Material;
        /// <summary>1 = 可被击退 / 推铲 / 场推动。</summary>
        public byte Displace;

        /// <summary>FG19B 第 6 节钢材质初值（没有表的自检夹具用；热更层载入表后整份覆盖）。</summary>
        public static EmgProfile Steel(float mass, float cond = 0.9f, float flam = 0.1f, float mag = 0.9f, byte displace = 1) => new EmgProfile
        {
            Mass = mass, Conductive = cond, Flammable = flam, Magnetic = mag, ResistHeat = 0.1f, Brittle = 1f, Material = EmgConst.MatSteel, Displace = displace,
        };
    }

    /// <summary>EMG1-ENT-01（FG19B 第 6.3 节、第 2.9 节）：载体动能系数与“残骸重击”破片参数（fg.TbEntityProfile 的 kinetic.* / fragment.wreck_heavy 行）。表数据，不进快照。</summary>
    public struct EmgEntityParams
    {
        public float KineticProjectile, KineticHeavy, KineticBeam, KineticMelee, KineticDrone, KineticAura, KineticField, KineticFragment;
        /// <summary>撞击动能 = 质量 × 速度² × 本值。</summary>
        public float KineticImpact;
        public int FragCount;
        public float FragDamage, FragSpeed, FragRange, FragThreshold;
        /// <summary>EMG1-FW-01（FG19B 第 2.9 节“爆炸反应装甲起爆”行，fg.TbEntityProfile fragment.era）：片数 / 每片伤害 / 速度 / 射程。</summary>
        public int EraFragCount;
        public float EraFragDamage, EraFragSpeed, EraFragRange;

        public static EmgEntityParams Default => new EmgEntityParams
        {
            KineticProjectile = 1f, KineticHeavy = 2f, KineticBeam = 0f, KineticMelee = 2.2f, KineticDrone = 0.5f, KineticAura = 0.2f, KineticField = 0.3f,
            KineticFragment = 2.5f, KineticImpact = 0.05f, FragCount = 2, FragDamage = 5f, FragSpeed = 16f, FragRange = 5f, FragThreshold = 40f,
            EraFragCount = 3, EraFragDamage = 4f, EraFragSpeed = 16f, EraFragRange = 4f,
        };
    }

    /// <summary>
    /// EMG1-ENT-01（FGR-EMG-110 / 111：“不合并数据结构，只统一公共属性语义”）：任一实体（弹体 / 无人机 / 哨戒桩 / 单位 / 残骸 / 破片）的公共属性块，
    /// 由 <see cref="CombatKernel.TryGetEntityProps"/> 按实体种类从各自的结构 + 档案表拼出来。热量：单位取武器积热、残骸取自带；电荷阶段 2 起（现为残骸自带 / 0）。
    /// </summary>
    public struct EmgEntityProps
    {
        public EmgEntKind Kind;
        /// <summary>0 = 本种类；1 = 哨戒桩（无人机结构里插地的那种）；2 = 破片（弹体池里的 Fragment）。</summary>
        public byte Sub;
        public float Mass;
        public float Conductive;
        public float Flammable;
        public float Magnetic;
        public float Heat;
        public float Charge;
        /// <summary>结构完整度 = 剩余耐久比例（单位、残骸；弹体 / 无人机 / 破片恒 1）。</summary>
        public float Integrity;
        public byte Material;
        public byte Displace;
        public float ResistCold, ResistHeat, ResistElec, ResistCorrode, ResistMag, ResistHack;
    }

    /// <summary>EMG1-FLASH-01：一架无人机 / 哨戒桩的刷写读数（悬停“刷写 3 / 4 条（带宽已满）”“离母机过远，暂停 1 条”与自检）。</summary>
    public struct CombatDroneFlash
    {
        public int Id;
        public int Owner;
        /// <summary>放出它的武器（变体表挂在这把武器上）。</summary>
        public int Weapon;
        /// <summary>此刻开火用的武器（变体表里“前 Held − Pause 条”那一行）与它的程序（−1 = 只有基础攻击）。</summary>
        public int ExecWeapon;
        public int Program;
        /// <summary>持有的条数（带宽截断后；剥离后按去核心列表）。</summary>
        public int Held;
        /// <summary>当前列表的全长（剥离后 = 去核心长度）；Length − Held = 被带宽截掉的条数。</summary>
        public int Length;
        /// <summary>程序全长（含核心）。</summary>
        public int FullLength;
        /// <summary>离母机过远暂停的末尾条数。</summary>
        public int Pause;
        public bool Stripped;
        public bool Anchored;
        public int Truncated => Length - Held;
        public int Effective => Held - Pause;
    }

    /// <summary>涌现发号器与总线计数（独立的长度 1 数组，不并进 <see cref="CombatScalars"/>：那里有多处“读出—改—写回”的局部副本，混在一起会把中途发的号写丢）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgScalars
    {
        /// <summary>下一个弹体 / 无人机 / 残骸 / 斑块 / 场的稳定 ID（从 1 起；0 = 没有）。读档后接着发号。</summary>
        public int NextProjId;
        public int NextDroneId;
        public int NextWreckId;
        public int NextPatchId;
        public int NextFieldId;
        /// <summary>下一个因果链 ID（ADR ⑨：每次根出手 / 世界源排放 / 热更注入分配一个；从 1 起，0 = 没有链）。</summary>
        public int NextChain;
        /// <summary>EMGR-TALLY-01（标量段第 28 字段：进快照、不进哈希）：链号低于它的链不再计“极限”。读不含这个字段的旧档时取读档时的 NextChain——旧档没有计数表（敌方链的封印位也丢了），
        /// 读档那一刻在途的链宁少记不误发（D7，DEBT-EMGRTALLY01-02）；新开战场 / 新档为 0。</summary>
        public int TallyFloor;
        /// <summary>总线序号（下一条事件的 Seq）。</summary>
        public int EmgSeq;
        /// <summary>总线头指针（已处理到哪；运行时量——快照只写未处理的事件，读档后为 0）。</summary>
        public int BusHead;
        /// <summary>EMG1-BUS-01：本步开始时的 EmgSeq（Seq ≥ 它的事件是本步入队的；积压保护只合并同一步的）。运行时量，不进快照。</summary>
        public int StepFirstSeq;
        /// <summary>EMG1-TRIG-01：下一个区域的稳定 ID（只有带程序的区域发号，做事件宿主；Emg 标量段第 8 个字段，短段读到取 1）。</summary>
        public int NextZoneId;
        /// <summary>EMG1-TRIG-01：待生成表里第一条“未决”请求的位置（运行时游标，不进快照；取 0 总是正确，只是多扫几条）。
        /// 和 <see cref="HashDirty"/> 一样放在 EmgS 里：内核一步在 CombatStepJob 的 CombatData 副本上跑，值字段的修改带不回主线程。</summary>
        public int ArmCursor;
        /// <summary>EMG1-TRIG-01：EmgHash 要重建（障碍 / 残骸变了；读档、清战斗后为 1）。运行时量，不进快照。</summary>
        public byte HashDirty;
        /// <summary>EMG1-ENT-01：本地点生成过的残骸、到期崩解、满容量时最早的崩解、被打掉的残骸（可靠计数，Emg 标量段尾部追加，短段读到取 0；崩解“计数可见、不静默”）。</summary>
        public int WrecksBorn;
        public int WrecksAged;
        public int WrecksCapped;
        public int WrecksDestroyed;
        // ── EMG2-MAT-01（FGR-EMG-082“降级都计数、在调试层可见，不静默”；标量段尾部追加，短段读到取 0）──
        public int PatchesBorn;
        /// <summary>节拍里同物质同层重叠合并的次数。</summary>
        public int PatchesMerged;
        /// <summary>到期 / 燃尽 / 稀释消失的块数。</summary>
        public int PatchesExpired;
        /// <summary>软上限（同种到上限）：就近并入 / 同种最早提前到期。</summary>
        public int PatchSoftMerged;
        public int PatchSoftExpired;
        /// <summary>总上限（战斗斑块 = 容量 − 世界源保留额）：并入最近同物质 / 同层最早提前到期。</summary>
        public int PatchCapMerged;
        public int PatchCapExpired;
        /// <summary>同层没有可让位的斑块、或世界源保留额已满：新斑块不生成（计数，不静默）。</summary>
        public int PatchDropped;
        /// <summary>本步生成额度用完顺延到下一步的次数。</summary>
        public int PatchDeferred;
        /// <summary>残骸崩解成碎屑斑块的次数（DEBT-EMG1ENT01-01）。</summary>
        public int WrecksToDebris;
        /// <summary>本步已生成的斑块数（不进快照：每步开头清 0）。</summary>
        public int PatchSpawnedStep;
        /// <summary>活着的斑块数（不进快照：快照只写活斑块，读档后 = 斑块表长度；没有斑块时斑块步 O(1) 跳过）。</summary>
        public int PatchLive;
        /// <summary>FG15-UX-02（DEBT-EMG2MAT01-07 音效钩子）：单位踏进物质斑块的累计次数（表现计数：不进快照、不进状态哈希，读档后从 0 起；热更层只比较增量出声）。</summary>
        public int MatterEnters;
        /// <summary>
        /// EMGR-E2E-01（DEBT-EMGRFIELD01-01；进快照：标量段第 29 字段，不进状态哈希，旧档读不到取 0）：最后一块斑块被 KillPatch 清掉（节拍外：碾压 / 规则转化 / 长期留存清理……）后，
        /// 下一次斑块步要补一次 FlushMatterLeave（单位 / 无人机身上还记着的物质位当场发 evt.leave），补完清 0；之后斑块步照旧 O(1) 跳过。
        /// </summary>
        public byte MatterFlushPending;
        /// <summary>EMG2-MAT-02（不进快照，调试计数）：迁入斑块生成数 / 斑块层满照旧落区域数 / 读 ≤ 16 版快照转成斑块数 / 设施受击条目顺延的步数。</summary>
        public int LegacyBorn;
        public int LegacyKeptZone;
        /// <summary>EMGR-MAT-01（不进快照，调试计数）：喷淋池 / 油迹照旧落区域时撞上 clarity.pool.cap 没生成的次数（斑块层关着、或斑块层满退回区域时）。</summary>
        public int PoolRefused;
        public int LegacyMigrated;
        public int StructHitsDeferred;
        /// <summary>待发布表满（没有消费者的地点）丢掉的最旧条目数。</summary>
        public int StructHitsDropped;
        // ── EMG2-RULE-01（不进快照，调试 / 自检计数）──
        /// <summary>规则结算次数 / 本节拍还有别的规则成立、按优先级留到下一节拍的次数（FGR-EMG-084 同一宿主一个节拍只结算一条）。</summary>
        public int RulesSettled;
        public int RulesDeferred;
        /// <summary>EMGR-FUSE-01（不进快照，调试 / 自检计数）：熔合线索在途登记的探测窗口满、挤掉最早一格的次数（那条链少计，计数可见、不静默）。</summary>
        public int ClueHalfEvicted;
        /// <summary>EMGR-TALLY-01（不进快照，调试 / 自检计数）：“极限”计数表同格已是更新的链、较早那条链这次没计的次数（少记不误发，计数可见、不静默；DEBT-EMGRTALLY01-01）。</summary>
        public int TallyEvicted;
        /// <summary>EMG2-PHS-01（不进快照，调试 / 自检计数）：进入相态次数。</summary>
        public int PhaseEnters;
        /// <summary>传导节拍数 / 累计节点访问 / 因访问上限把剩余能量顺延到下一节拍的次数 / 最近一个传导节拍的访问数。</summary>
        public int ConductTicks;
        public int ConductVisits;
        public int ConductCarried;
        public int ConductLastVisits;
        /// <summary>AI 避险施加排斥的单位步数（FGR-EMG-088）；玩家显式命令穿过危险斑块的警告次数。</summary>
        public int AvoidPushes;
        public int AvoidWarnings;
        /// <summary>落到固态斑块上的动能次数（FGR-EMG-093）。</summary>
        public int KineticDeposits;
        /// <summary>同一次出手（链 + 节点 + 步）对斑块只注一次能量（不进快照，只在同一步内有效）：最近一次注能的链 / 节点 / 步、本步已注的指令位。</summary>
        public int InjChain;
        public int InjNode;
        public long InjStep;
        public ulong InjMask;
        /// <summary>EMG2-REACT-01：单位层沾染行结算中（C03 电弧给别的单位注电时不再重入沾染行；不进快照）。</summary>
        public byte CoatBusy;
        /// <summary>EMG2-REACT-01：活着的阻路斑块数（重建哈希时统计；0 时移动不查阻路）、生成时被推出圈的单位累计（自检 / 调试层）。不进快照。</summary>
        public int BlockLive;
        public int BlockPushed;
        /// <summary>EMG2-FLD-01（不进快照，调试 / 自检计数）：场生成 / 满 64 没生效 / 到期、场推动实体次数；弹体带电 / 被磁场转向 / 被场推 / 被场反射 / 失锁 / 撞斑块反弹、拖尾明火块。</summary>
        public int FieldsBorn, FieldsCapped, FieldsExpired, FieldPushes, GasPushed;
        public int ProjCharged, ProjRedirected, ProjPushed, ProjReflected, ProjLockLoss, ProjPatchBounce, TrailPatches, MagSweeps;
        /// <summary>EMG2-RECL-01（不进快照，调试 / 自检计数）：回收修复拆解残骸次数、导线生成 / 一端消失断开 / 到期 / 满额没生效、蔓延启动的斑块数。</summary>
        public int Salvages, WiresBorn, WiresCut, WiresExpired, WiresCapped, SpreadStarts;

        /// <summary>EMG2-RECL-01：下一条导线的稳定 ID（从 1 起；进快照：标量段尾部追加，短段读到取导线表最大 Id + 1）。</summary>
        public int NextWireId;

        /// <summary>EMG2-PERSIST-01（进快照：标量段尾部追加，短段取 0）：长期留存固态斑块满额 / 超软上限崩解为碎屑的次数；玩家工作单清除残骸与固态斑块的次数；固态斑块吸收弹体 / 即时命中的次数。</summary>
        public int PersistCapped, PersistCleared, SolidAbsorbs, WreckFires;
        /// <summary>EMG2-PERSIST-01（不进快照）：活着的阻路斑块集合的签名（重建哈希时算，没有阻路斑块 = 0）；热更层发现变了才把覆盖格推进寻路镜像。</summary>
        public uint BlockSig;
        /// <summary>EMG2-PERSIST-01（不进快照）：活着的挡弹固态斑块数（重建哈希时算）；0 时弹体 / 即时命中一条比较跳过，不查哈希。</summary>
        public int AbsorbLive;

        /// <summary>EMG3-CHS-01（ADR ⑩ 版本 18 一次铺好阶段 3 状态段）：全局节拍计数（FGR-EMG-170～172，节拍执行者归 EMG3-TMP 卡；本卡只铺段 24，读 ≤ 17 版取 0）。</summary>
        public long BeatCount;

        /// <summary>EMG3-FUSE-01（ADR ② 落点接线）：本次结算（链 + 节点 + 步）已执行的接线落点数（到 emg.fuse.anchor_max 就停；不进快照，只在同一步内有效）与累计执行 / 截断次数（自检）。</summary>
        public int AnchorChain;
        public int AnchorNode;
        public long AnchorStep;
        public int AnchorUsed;
        public int AnchorFired;
        public int AnchorCut;
        /// <summary>EMG3-FUSE-01：熔合线索计数的脏位（位 i = 配方 i 有新增同现；热更层取走后清零，不进快照）。</summary>
        public uint ClueDirty;
        /// <summary>EMG3-FUSE-01：正在执行 Anchored 行（Anchored 指令不再挂接线，不递归；不进快照）。</summary>
        public byte AnchorBusy;

        public static EmgScalars Initial => new EmgScalars { NextProjId = 1, NextDroneId = 1, NextWreckId = 1, NextPatchId = 1, NextFieldId = 1, NextChain = 1, NextZoneId = 1, NextWireId = 1, HashDirty = 1 };
    }

    /// <summary>
    /// EMG1-TRIG-01（FGR-EMG-034 / 063；ADR ③“弹体池满或区域满：生成请求留在总线里顺延，生成时才开始计寿命”）：一条待生成请求。
    /// 生产点（命中 / 终结 / 定时……事件入队那一刻）按宿主节点的触发子节点记下“母载荷参数”（伤害、武器、阵营、位置、方向、母落区）；总线处理到那条事件（<see cref="Seq"/>）、
    /// 触发读端被唤起且链深未到 3 时置 <see cref="Armed"/>（同时发 evt.split）；之后每步按先进先出生成，弹体池 / 区域满或同链同时存活已满就留到下一步。
    /// 没被唤起的（链深截断 / 事件被积压保护合并）在那条事件处理过后作废（计 SpawnDropped）。同一结构也承载格斗 / 力场的定时（从出手起算，到点发 evt.timer）
    /// 与弹体池满时顺延的 SpawnFlight 根弹体。进快照（Emg 段 11）。
    /// </summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgSpawn
    {
        /// <summary>定时：到点时刻；其余 0。</summary>
        public double At;
        public double2 Pos;
        public float2 Dir;
        public float Damage;
        public float ZoneRadius;
        public float ZoneLife;
        public int Prog;
        public int Chain;
        /// <summary>出手单位 Id（0 = 已不在）。</summary>
        public int Owner;
        public int Weapon;
        /// <summary>命中触发：被命中的单位 Id（子弹药不打它、找“其他”敌对单位）；根弹体：目标单位 Id。</summary>
        public int Other;
        /// <summary>定时：宿主实体 Id。</summary>
        public int Ent;
        /// <summary>唤起它的那条事件的 Seq（定时 / 根弹体不用）。</summary>
        public int Seq;
        /// <summary>子载荷：子节点（程序内序号）；定时：宿主节点；根弹体：0。</summary>
        public byte Node;
        /// <summary>生成物的链深（子载荷 = 事件链深 + 1；定时 / 根弹体 = 宿主链深）。</summary>
        public byte Depth;
        /// <summary>还要生成几份。</summary>
        public byte Count;
        public byte Kind;
        public byte Faction;
        public EmgProjFlags Flags;
        public EmgEntKind EntKind;
        /// <summary>1 = 已被唤起（可以生成）。</summary>
        public byte Armed;
        /// <summary>子形态码（1～5）；根弹体 0。</summary>
        public byte SubForm;
        /// <summary>子载荷的代（= 子节点的 Gen）。</summary>
        public byte Gen;
        /// <summary>已生成几份（第 k 份指向第 k 近的目标 / 径向均分的第 k 个方向）。</summary>
        public short Done;
        /// <summary>EMG2-DISC-01：顺延斑块的规则键与归属（规则产物被本步额度顺延时不丢归因）；其余种类 0。</summary>
        public int RuleKey;
        public EmgOwners Owners;
    }

    /// <summary>EMG1-TRIG-01：fg.TbSubPayload 一行的内核副本（下标 = 子形态码；热更层按表写入，缺省为 FG19A 第 2.1.1 节初值）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgSubForm
    {
        public float Speed;
        public float Life;
        public float LifeRatio;
        public float Radius;
        public float RadiusRatio;

        /// <summary>FG19A 第 2.1.1 节 5 行初值（临时值，由 FG15-BAL-01 重定）。</summary>
        public static EmgSubForm Default(int code) => code switch
        {
            EmgConst.SubBullet => new EmgSubForm { Speed = 28f, Life = 0.5f, Radius = 0.1f },
            EmgConst.SubWave => new EmgSubForm { Speed = 20f, Life = 0.15f, Radius = 0.3f },
            EmgConst.SubDroneBullet => new EmgSubForm { Speed = 24f, Life = 0.2f, Radius = 0.1f },
            EmgConst.SubPulse => new EmgSubForm { Speed = 0f, Life = 0.3f, Radius = 1.2f },
            EmgConst.SubZone => new EmgSubForm { Speed = 0f, LifeRatio = 0.5f, RadiusRatio = 0.5f },
            _ => default,
        };
    }

    /// <summary>
    /// 内核随机（FGR-EMG-213；ADR ⑬“确定性”、T10）：一律用无状态哈希，不维护随机数状态、与求值顺序无关、不进快照。
    /// 核实：合并云端 M10 后 Sim/Combat/ 里没有任何随机数流（本卡开工 grep Random 无命中），所以不存在“沿用旧流”的问题。
    /// 用法：<c>EmgRng.Unit(chain, seq, salt, siteSeed)</c>；salt 区分同一事件里的不同用途（寻的 / 侧偏 / 破片方向……）。
    /// </summary>
    public static class EmgRng
    {
        public static uint Hash(uint a, uint b, uint salt, uint seed) => math.hash(new uint4(a, b, salt, seed));

        /// <summary>[0, 1) 均匀值（取哈希高 24 位）。</summary>
        public static float Unit(uint a, uint b, uint salt, uint seed) => (Hash(a, b, salt, seed) >> 8) * (1f / 16777216f);
    }

    /// <summary>EMG4-HIJ-01（FG19 FGR-EMG-163，ADR-EMG-001 ⑰）：信号劫持的初值与原因码（数值以 fg.TbHomeTuning emg.hijack.* 为准）。</summary>
    public static class EmgHijackConst
    {
        public const float DefaultSeconds = 30f;
        public const float DefaultHpRatio = 0.3f;
        public const int DefaultMax = 2;
        /// <summary>没有目标时跟随劫持者停在多远（米）。</summary>
        public const float FollowStop = 3f;
        /// <summary>HijackEnded / SeizeEnded.Code：期满（劫持 = 自毁；夺控 = 归还）/ 劫持者（夺控者）阵亡 / 被击毁（含读档后找不到单位）/
        /// EMG4-HIJ-02：反向接入夺回 / 调用方解除（事件结束、首领阶段结束）。</summary>
        public const byte EndExpired = 1, EndHijackerLost = 2, EndDestroyed = 3, EndReclaimed = 4, EndReleased = 5;
        /// <summary>HijackRefused.Code：劫持上限已满 / 入侵抗性满（精英、首领默认）。</summary>
        public const byte RefuseCap = 1, RefuseResist = 2;
        /// <summary>EMG4-HIJ-02（FG19 FGR-EMG-165）：同一张表里的方向与状态位——0 = 信号劫持（玩家 → 敌机）；FlagSeize = 夺控（敌方 → 己方机器）；FlagDowned = 夺控中被击倒（瘫痪，不阵亡）。</summary>
        public const int FlagSeize = 1, FlagDowned = 2;
        /// <summary>EMG4-FW-01（FG19A N40）：被劫持的敌机接受了母机程序刷写（武器 = 母机武器的去核心刷写变体，Held = 持有条数）。</summary>
        public const int FlagFlashed = 4;
        /// <summary>EMG4-HIJ-02（FG10 FGR-EVT-021 / 022，fg.TbHomeTuning emg.seize.*）：信号幽灵夺控 45 秒、反向接入引导 3 秒、瘫痪 / 夺回后恢复到的耐久比例。</summary>
        public const float DefaultSeizeSeconds = 45f, DefaultReclaimSeconds = 3f, DefaultRecoverRatio = 0.3f;
        public const int Fields = 15;
    }

    /// <summary>EMG4-HIJ-02：发起夺控的结果（内核只认单位属性，不认内容 ID）。</summary>
    public enum EmgSeizeResult : byte
    {
        Ok = 0,
        NoUnit,
        /// <summary>不是存活的己方非结构单位（敌机、炮塔结构、已阵亡）。</summary>
        NotMachine,
        /// <summary>玩家正接入在这台里（FG13 FGR-END-022“永远不会夺取玩家当前所在的那台机器”）。</summary>
        Uplinked,
        /// <summary>已经被夺控 / 是被劫持体（三类状态互不覆盖）。</summary>
        Controlled,
    }

    /// <summary>
    /// EMG4-TER-01（FG19 FGR-EMG-152，FG19B V06 / V07，ADR ⑯）：熔坑——可熔地面被熔融金属 / 酸烧穿的小圆坑。地面单位不可进入（离地不受影响），
    /// 家园上不能建造、可被清除工作单填平；家园寻路镜像随它增量更新（与阻路斑块同一条通道）。快照段 28。
    /// </summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgPit
    {
        public double2 Pos;
        public double Born;
        public float Radius;
        /// <summary>稳定 ID（每地点单调，<see cref="EmgPitConst.StatNextId"/>）。</summary>
        public int Id;
        /// <summary>来源（<see cref="EmgPitConst.SourceMolten"/> / <see cref="EmgPitConst.SourceAcid"/>）。</summary>
        public byte Source;
        public int Chain;
    }

    /// <summary>EMG4-TER-01：熔坑常量（初值；运行时取 CombatConfig 里热更层按 emg.terrain.* 写的值）。</summary>
    public static class EmgPitConst
    {
        public const int DefaultMax = 8;
        public const float DefaultRadius = 1.5f, DefaultGather = 3f;
        /// <summary>“同一位置”累计点上限（满了替换累计最少的那个；不是玩法数值，只防无界增长）。</summary>
        public const int AccCapacity = 32;
        public const byte SourceMolten = 1, SourceAcid = 2;
        /// <summary>MeltGround 逐格覆盖项的 z（x、y = 格坐标）：这格现在不是 / 是可熔地面（家园地形被玩家改过的格）。</summary>
        public const float CellNotMeltable = -1f, CellMeltable = -2f;
        /// <summary>CombatData.PitStats 下标：下一个 ID、形成、上限满未生效、填平、可熔地面以外的累计（不计入）；
        /// EMG4-TER-02 段尾追加：焦土形成次数、发出的地面标记玩法事件数（段 30 自描述，旧档短段缺的两项取 0）。
        /// EMG4-CLEAN-01（DEBT-EMG4TER01-04）段尾追加：最近一次被上限挡掉的那一处坐标（厘米定点 x / y；旧档短段缺省 0）。</summary>
        public const int StatNextId = 0, StatBorn = 1, StatCapped = 2, StatFilled = 3, StatOffGround = 4, StatScorchBorn = 5, StatMarks = 6, StatCapX = 7, StatCapY = 8, StatLen = 9;
        public const int PitFields = 7, AccFields = 4;
    }

    /// <summary>
    /// EMG4-TER-02（FG19 FGR-EMG-153，FG19B V03，ADR-EMG-001 ⑩）：地面标记（战痕）。内核只在长期留存地点（家园 / 前哨，<see cref="CombatConfig.EmgPersist"/>）
    /// 发 <see cref="CombatEventKind.GroundMark"/> 玩法事件（受每步 64 条、顺延不丢）；写格网、合并、上限、清除都在热更层，O(本次标记数)。
    /// 焦土圈（<see cref="CombatData.ScorchGround"/>）是热更层按存档里的战痕写回的派生量：圈里可燃斑块的点燃阈值下调 <see cref="CombatConfig.EmgScorchIgnite"/>。
    /// </summary>
    public static class EmgGroundMarkConst
    {
        /// <summary>事件 Code：焦土（V03）/ 玻化地面（长期留存的玻化层生成）/ 冻土（长期留存的冰生成）/ 熔坑（V06 / V07 成坑）。</summary>
        public const byte KindScorch = 1, KindGlazed = 2, KindFrozen = 3, KindPit = 4, KindLast = 4;
        public const float DefaultScorchIgnite = 40f;
        /// <summary>焦土圈上限（与热更层 emg.terrain.marks_max 同值；派生量，防无界增长）。</summary>
        public const int ScorchGroundCapacity = 64;
    }

    /// <summary>EMG4-HIJ-01：一台被劫持的敌机（快照段 27）。按稳定单位 ID 记，压实挪槽位不影响。</summary>
    [Serializable]
    [StructLayout(LayoutKind.Sequential)]
    public struct EmgHijack
    {
        public int Unit;
        public int Hijacker;
        public double Until;
        public byte OrigFaction;
        public byte OrigBehavior;
        public byte SiegeRole;
        /// <summary>结束原因（StepHijacks 置好再调 Kill；0 = 被击毁）。</summary>
        public byte EndReason;
        public int SiegeGroup;
        /// <summary>占用劫持者的刷写条数（= 原生程序条数，带宽不够时截到放得下，FGR-EMG-036）。</summary>
        public int Held;
        public int OrigWeapon;
        /// <summary>EMG4-HIJ-02：方向与状态位（<see cref="EmgHijackConst.FlagSeize"/> / <see cref="EmgHijackConst.FlagDowned"/>；0 = 信号劫持）。快照段 27 第 11 个字段（原预留位）。</summary>
        public int Flags;
        /// <summary>EMG4-HIJ-02：反向接入引导完成的时刻（0 = 没有在引导）。</summary>
        public double ReleaseAt;
        /// <summary>EMG4-HIJ-02：夺控来源码（热更层定义：信号幽灵 / 根权限压制……，随 evt.seize 的 Code 发出）。</summary>
        public ushort Source;
        /// <summary>EMG4-FW-01（N40 劫持中继，FGR-EMG-036 距离衰减）：改刷来源 = 劫持者当时的武器（查它的去核心变体表；−1 = 没有改刷）。同版本 20 内追加（短记录读成 −1）。</summary>
        public int FlashWeapon;
        /// <summary>EMG4-FW-01：改刷体离劫持者过远暂停的末尾条数（每 0.25 游戏秒按距离重算，与无人机同一口径）。</summary>
        public byte Pause;

        public bool IsSeize => (Flags & EmgHijackConst.FlagSeize) != 0;
        public bool IsDowned => (Flags & EmgHijackConst.FlagDowned) != 0;
    }
}
