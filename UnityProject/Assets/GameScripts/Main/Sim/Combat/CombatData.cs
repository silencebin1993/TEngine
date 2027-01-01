using System;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Mathematics;
using BinGames.Sim.Nav;

namespace BinGames.Sim.Combat
{
    /// <summary>编队命令的运行状态（与 Demo RegionSquadCommandSystem.ActiveCommand 逐字段对应，另加工作赶路与接战参数）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CombatCommand
    {
        public CombatCommandKind Kind;
        public byte HasLast;
        public byte Stuck;
        public byte Pad;
        /// <summary>攻击目标（单位 ID，不是槽位）。</summary>
        public int Target;
        public double2 Pos;
        public float Arrive;
        public float AttackRange;
        public float AttackCooldown;
        public float AtkCd;
        public float ProgTimer;
        public float LastDist;
    }

    /// <summary>一枚飞行中的弹体。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CombatProjectile
    {
        public double2 Pos;
        public double2 Prev;
        public float2 Vel;
        /// <summary>开火者单位 ID（开火者阵亡后弹体照常飞，击杀归属仍记它）。</summary>
        public int Owner;
        public int Weapon;
        public float Damage;
        public float Radius;
        public float Life;
        public CombatFaction Faction;
        // EMG1-GRM-01：原 Pad0 / Pad1 的 3 个空字节改放弹道修饰的 3 个字节字段（结构仍 112 字节，ADR-EMG-001 ⑬ +48 ≤ +52）。
        public EmgProjMods Mods;
        /// <summary>剩余“障碍面”反弹次数（壁撞；单位面用 <see cref="BounceLeft"/>，FGR-EMG-017 面过滤分开计）。</summary>
        public byte BounceObs;
        /// <summary>本圈已拦下的敌方弹体数（绕轨每圈 ≤ 2 发）。</summary>
        public byte Intercepts;
        // ── EMG1-KRN-01（ADR-EMG-001 ③ / ⑩，快照格式 16 的弹体段）：宿主五元组（程序、节点、代、链、链深）与弹道 / 物质字段。
        // 弹体下标每步压实会变，跨步引用一律用 Id（每地点单调，EmgScalars.NextProjId）。Prog = −1 = 没有程序（按旧逻辑飞完）。
        public int Id;
        public int Prog;
        public int Chain;
        /// <summary>沾染位（独立于单位 Status 的物质沾染，FGR-EMG-020 第 5 条后备）。</summary>
        public uint Coat;
        /// <summary>上一步所在物质掩码（evt.enter / evt.leave 做差，ADR ④）：位 1～17 物质码（EmgProjMatter 写），位 18～23 场（EmgProjFields 写，EMGR-FIELD-01）。</summary>
        public uint PrevMatterMask;
        /// <summary>每条触发指令 2 比特的已触发计数（emg.trig.max_per_host）。</summary>
        public uint TrigUsed;
        /// <summary>寻的目标（单位 ID；0 = 没有）。</summary>
        public int HomingTarget;
        public float Mass;
        /// <summary>已飞行秒数（定时触发用）。</summary>
        public float Age;
        public byte Node;
        public byte Gen;
        public byte PierceLeft;
        public byte BounceLeft;
        public byte Depth;
        public EmgProjFlags Flags;
        /// <summary>
        /// EMG1-GRM-01：弹道修饰的定点状态（占 Flags 后的 2 字节对齐空位）。绕行中（<see cref="EmgProjMods.Orbit"/>）= 已转弧度 × 1024；
        /// 否则 = 寻的剩余可修正角 × 100（度）。绕行时不转向，绕完圈数后由内核改写为寻的额度，两者不同时使用。用 <see cref="ModT"/> / <see cref="SteerLeft"/> 读写。
        /// </summary>
        public ushort ModQ;
        /// <summary>EMG2-REACT-02（fieldrule_polymer_payload）：穿过聚合胶减速剩余毫秒；归零时速度恢复。放在 ModQ 后的对齐空位，不增大弹体记录（ADR ⑬ 上限 120 字节）。</summary>
        public ushort SlowQ;
        /// <summary>EMG1-TRIG-01：子弹药不打的单位 Id（命中触发放出的子弹药指向“其他”单位，不再打母载荷刚命中的那个；0 = 没有）。Emg 弹体段第 16 个字段。</summary>
        public int IgnoreUnit;

        /// <summary>寻的剩余可修正角（度，精度 0.01°；初值 = 修正上限，FG19A 寻的 30°）。与 <see cref="ModT"/> 共用 <see cref="ModQ"/>。</summary>
        public float SteerLeft
        {
            get => ModQ / 100f;
            set => ModQ = (ushort)math.clamp((int)math.round(value * 100f), 0, 65535);
        }

        /// <summary>绕行已转过的弧度（精度 1/1024；绕完 圈数 × 2π 后飞向目标，上限约 10 圈）。与 <see cref="SteerLeft"/> 共用 <see cref="ModQ"/>。</summary>
        public float ModT
        {
            get => ModQ / 1024f;
            set => ModQ = (ushort)math.clamp((int)math.round(value * 1024f), 0, 65535);
        }
        /// <summary>EMG2-FLD-01（FGR-EMG-120）：寻的失效剩余毫秒（穿过烟 0.5 秒 / 蒸汽 0.3 秒）；&gt; 0 时不转向。Emg 弹体段尾部追加。</summary>
        public ushort LockQ;
        /// <summary>EMG2-FLD-01：每发弹体每种场 / 斑块改写只记一次的位（EmgFieldConst.Once*：带电 / 被场反射 / 烟 / 蒸汽 / 玻化层 / 冰面 / 拖尾）。</summary>
        public byte FieldOnce;
        /// <summary>EMG2-FLD-01：带油的弹体穿过明火后还要拖出的明火块数（每 2 米一块）。</summary>
        public byte TrailLeft;
    }

    /// <summary>内核的标量状态（NativeArray 长度 1，作业与托管调用共用）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CombatScalars
    {
        public long Steps;
        public double Time;
        public int NextId;
        public int Tombstones;
        public double DirectMinY;
        public double DirectMaxY;
        /// <summary>本步已经写进提示事件的条数（每步清零）。</summary>
        public int CuesThisStep;
        /// <summary>训练靶自动交战：目标单位 ID（0 = 没有）、射程、间隔。</summary>
        public int EngageTarget;
        public float EngageRange;
        public float EngageInterval;
        /// <summary>内核状态修订号（任何状态变化后 +1，渲染缓冲据此判断要不要重填）。</summary>
        public int Revision;
        /// <summary>事件序号计数。</summary>
        public int EventSeq;
        /// <summary>FG0-ARCH-06：下一条寻路请求的序号（单位只认领序号与自己在等的那条一致的结果）。</summary>
        public int NextNavSerial;
        /// <summary>FG0-ARCH-06：路线池里已作废的路点数（过半时整理）。</summary>
        public int RouteGarbage;
        /// <summary>FG5-RND-03：场地边界（1 = 开）。开着时每步末尾把全部单位与无人机钳进矩形、飞出矩形的弹体作废（靶场投影“不出靶场”，FGR-RND-031）。
        /// 只在运行时设置、不进存档（靶场地点本身不存档）。</summary>
        public byte ArenaOn;
        public double2 ArenaMin;
        public double2 ArenaMax;
    }

    /// <summary>
    /// 战斗内核的全部数据（SoA）。一个结构体装下全部原生容器，Burst 作业（<see cref="CombatStepJob"/>）与托管的即时调用
    /// （<see cref="CombatKernel.FireAt"/> 等）共用同一份数据、同一套 <see cref="CombatLogic"/> 代码。
    /// </summary>
    public partial struct CombatData
    {
        public CombatConfig Config;
        /// <summary>FG7-ENV-03（FGR-ENV-020“寒潮：散热 +30%”）：本地点所有武器散热额外加成（0 = 正常，0.3 = +30%）。
        /// 派生量（热更层天气系统每游戏秒按存档里的天气写入），不进快照、不进状态哈希；读档后同一步重新写入。</summary>
        public float DissipationBonus;
        /// <summary>FG9-FAC-02（熔渣热区“区内散热 -30%”）：熔渣热区的圆（x, y, 半径）与区内散热倍率。派生量（热更层按规划层的危害区写入），不进快照、不进状态哈希。</summary>
        public NativeList<float3> SlagZones;
        public float SlagMult;
        /// <summary>FG9-FAC-02：本地点同时存在的子母雷上限（派生量，热更层按调参写；0 = 默认 12）。</summary>
        public int MineCap;
        /// <summary>FG10-FAC-01（酸沼“每秒 2% 耐久”，DEBT-FG7ENV05-01 / DEBT-FG8EXP02-03）：酸沼的圆环（x, y, 内半径, 外半径；危害区内半径 = 0，外圈酸沼带内半径 = 领地半径）、
        /// 每游戏秒扣最大耐久的比例、身上湿润（或站在带湿润标签的区域里）时的伤害倍率（冷却液冲淡）。派生量（热更层按规划层写入），不进快照、不进状态哈希；读档后沿用。</summary>
        public NativeList<float4> AcidShapes;
        public float AcidPct;
        public float AcidDilute;
        /// <summary>FG10-REG-01：玩家机器的酸蚀抗性下限（防腐涂层，派生量；0 = 没有涂层）。</summary>
        public float PlayerAcidResist;
        /// <summary>FG11-REACT-01（FG-GAP-228，FG19B E16“每块每秒最多 1 次”）：每块酸沼（按形状值登记）上次电解的游戏时刻，形状与时刻成对、同下标。
        /// 内核状态：进快照段 35 与状态哈希；只登记电解过的形状（≤ 形状数），热更层改写酸沼时去掉不再存在的形状。</summary>
        public NativeList<float4> MarshElecShape;
        public NativeList<double> MarshElecAt;
        /// <summary>FG10-FAC-01：内核不认识标签名——酸蚀 / 湿润 / 油 / 燃烧在本地点的状态位（热更层按 fg.TbStatusTag 写；0 = 没有这个标签，相关规则不生效）。派生量。</summary>
        public uint AcidBit;
        public uint WetBit;
        public uint OilBit;
        public uint FireBit;
        /// <summary>EMG2-REACT-01：区域整片反应残留（液洼 / 油迹遇火、爬行者爆燃留的燃烧区；热更层按 fg.TbReaction 规则行写入，派生量、读档后沿用）。</summary>
        public uint ResiduePair, ResidueBit;
        public float ResidueSeconds, ResidueRadius;
        public int ResidueKey;
        /// <summary>FG10-FAC-01（灭活无人机“飞向净化塔”）：投放目标（x, y, 半径）。派生量（热更层按净化塔写入），不进快照。</summary>
        public NativeList<float3> PolluteTargets;
        /// <summary>FG10-RAID-01：1 = 只有攻城中的单位（<see cref="CombatSiegeLogic.UsesSiege"/>）读投放目标（家园 / 星球内核：别处的澄净无人机——据点驻军、首领波次、被拦截就地交战的——不被吸去投放）；
        /// 0 = 全部空中投放单位都读（靶场 / 自检）。派生量，与投放目标一起由热更层写入，不进快照。</summary>
        public byte PolluteSiegeOnly;

        // ── 单位（按槽位；槽位顺序 = 生成顺序，压实时保持相对顺序）──
        public NativeList<int> Id;
        public NativeList<int> ExtKey;
        public NativeList<byte> Kind;
        public NativeList<byte> Faction;
        public NativeList<byte> NavClass;
        public NativeList<byte> Behavior;
        public NativeList<byte> Priority;
        public NativeList<uint> Flags;
        public NativeList<double2> Pos;
        public NativeList<double2> Prev;
        public NativeList<double2> Home;
        public NativeList<float> Radius;
        public NativeList<float> Speed;
        public NativeList<float> Hp;
        public NativeList<float> MaxHp;
        public NativeList<int> Weapon;
        public NativeList<int> BProfile;
        /// <summary>(正面减伤比例, 正面锥角半角余弦, 朝向 x, 朝向 y)。</summary>
        public NativeList<float4> Armor;
        public NativeList<float> BackHit;
        public NativeList<float> Heat;
        public NativeList<double> AimReadyAt;
        public NativeList<double> NextFireAt;
        public NativeList<float> Cycle;
        public NativeList<float> Secondary;
        public NativeList<double> MarkedUntil;
        /// <summary>FG2-FW-02：状态标签（固件读法挂上的）——标签位掩码、统一到期时间、持续伤害（每秒）、减速比例、易伤比例、最后挂上的单位 ID（持续伤害归属）。
        /// 到期后整组清掉；同类效果取大、到期取晚（不叠层，叠层与反应归 FG2-FW-03）。</summary>
        public NativeList<uint> Status;
        public NativeList<double> StatusUntil;
        public NativeList<float> StatusDps;
        public NativeList<float> StatusSlow;
        public NativeList<float> StatusVuln;
        public NativeList<int> StatusSource;
        /// <summary>FG2-FW-03：每个状态位的叠层数（2 位一格，位 i 的层数 = (StatusStacks &gt;&gt; 2i) &amp; 3；上限 <see cref="CombatConfig.StatusStackCap"/>，最多 3）。</summary>
        public NativeList<ulong> StatusStacks;
        /// <summary>FG2-FW-04（DEBT-FG2FW03-02，格式 5）：每个状态位自己的到期时间（每单位 <see cref="CombatConst.StatusBitStride"/> 格，槽位 i 的位 b 在 i × 32 + b）。
        /// <see cref="StatusUntil"/> 仍是这些时间里最晚的一个（“这个单位还有没有标签”的快速判断）；先挂的标签先到期，到期只清那一位并按剩下的位重算效果。</summary>
        public NativeList<double> StatusBitUntil;
        /// <summary>FG11-ATTR-01 ③（DEBT-EMG2DISC01-02）：每个状态位最后由哪个单位挂上（单位 Id；不进 EmgUnitState）。位到期 / 被清 / 被消耗时归 0；进快照段 36。
        /// FG15-SYS-02（DEBT-FG11ATTR01-01）：稀疏存——每单位一个 32 位“这一位有来源”掩码，来源 Id 放 <see cref="StatusSrc"/>（键 = 槽位 × 32 + 位，即原逐位布局的下标）；
        /// 每单位固定 4 B（原 32 格 128 B），只给有来源的位占一行。读写只走 <see cref="BitSrc"/> / <see cref="SetBitSrc"/>（掩码位 ⇔ 有行 ⇔ 来源非 0）。</summary>
        public NativeList<uint> StatusSrcMask;
        public NativeParallelHashMap<int, int> StatusSrc;
        /// <summary>FG2-FW-04 修复（格式 6）：区域减速位（<see cref="CombatConst.StatusBitZoneSlow"/>）自己的减速值。<see cref="StatusSlow"/> 是所有来源取大后的结果；
        /// 减速标签逐位到期后按剩下的位重算时，区域减速从这里取起点，不再沿用混合最大值（否则已到期的减速标签的数值会残留到区域减速位到期）。</summary>
        public NativeList<float> StatusZoneSlow;
        /// <summary>FG6-DEF-01（格式 9）：补给存量（按发计；只有武器 AmmoPerShot &gt; 0 的单位用它）。</summary>
        public NativeList<float> Ammo;
        /// <summary>FG6-DEF-05（格式 11）：攻城属性（突袭单位的职能 / 撤退 / 队伍 / 对建筑倍率 / 随队维修计时 / 破墙目标；结构单位的目标类别 / 占地）。</summary>
        public NativeList<CombatSiegeUnit> Siege;
        /// <summary>FG9-FAC-01（格式 13）：静默专属语法的每单位状态（潜伏 / 偏折场 / 断链束）。</summary>
        public NativeList<CombatSilentUnit> Silent;
        /// <summary>FG9-FAC-02：每单位的铸造专属语法状态（齐射 / 架炮驻锄 / 冲锋 / 地雷 / 装填；随快照进存档，格式 14）。</summary>
        public NativeList<CombatFoundryUnit> Foundry;
        /// <summary>FG10-FAC-01：每单位的澄净专属语法状态与受寒 / 抗性（随快照进存档，格式 15）。</summary>
        public NativeList<CombatClarityUnit> Clarity;
        /// <summary>FG10-FAC-01：待结算的死亡效果（分裂 / 爆燃；随快照进存档，格式 15）。</summary>
        public NativeList<CombatClarityPending> ClarityPending;
        public NativeList<CombatCommand> Cmd;
        public NativeList<float2> Direct;

        // ── FG0-ARCH-06 寻路（每单位；只在 Config.NavEnabled 的地点使用）──
        public NativeList<byte> NavSt;
        public NativeList<int> NavSerial;
        public NativeList<byte> NavFail;
        public NativeList<int> RouteOff;
        public NativeList<int> RouteLen;
        public NativeList<int> RouteIdx;
        /// <summary>路线终点的精确位置（目标格可走时 = 命令目标点；目标被占时 = 就近可达格的格心）。</summary>
        public NativeList<double2> RouteEnd;
        /// <summary>路线路点池（格坐标）。</summary>
        public NativeList<int2> RoutePts;
        /// <summary>本步新发出、还没交给寻路内核的请求（热更层每步整体转交）。</summary>
        public NativeList<CombatNavRequest> NavOut;
        /// <summary>通行格网镜像（归寻路内核所有，内核只读 / 按需生成纯地形区块；没有寻路的地点是一张空格网）。不随本结构释放。</summary>
        public NavGrid Nav;

        /// <summary>单位 ID → 槽位（-1 = 不存在）。ID 单调递增、永不复用。</summary>
        public NativeList<int> SlotOfId;

        public NativeList<CombatWeapon> Weapons;
        public NativeList<CombatBehaviorProfile> Profiles;
        /// <summary>圆形障碍（x, y, 半径）：视线遮挡与编队局部避障（Demo 锚点净空圈）。</summary>
        public NativeList<float3> Obstacles;
        /// <summary>3D 地形/悬崖/巨石装饰精确连续碰撞圆（x, y, 半径）：仅用于 MoveCollide 圆角硬阻挡，独立于建筑 Steering。</summary>
        public NativeList<float3> TerrainCircles;
        /// <summary>区域控制器独占的静态硬阻挡集合（建筑精确 AABB 或残骸/立柱/墙圆）：w &gt; 0 时表示 AABB(中心=xy, 半宽=zw)；w == 0 时表示圆(中心=xy, 半径=z)。不进快照，与 WorldPlanetView 独占的 TerrainCircles 解耦。</summary>
        public NativeList<float4> StaticBlockers;
        /// <summary>TerrainCircles 的 16m 空间哈希索引（key = 打包格坐标，value = (起始下标, 数量)），仅在 SetTerrainCircles 时重建。</summary>
        public NativeHashMap<int, int2> TerrainCircleGrid;
        public NativeList<int> TerrainCircleGridIndices;
        /// <summary>兴趣点（x, y, 发现半径）与是否已被发现。</summary>
        public NativeList<float3> Pois;
        public NativeList<byte> PoiReached;

        public NativeList<CombatProjectile> Projectiles;
        /// <summary>FG2-FW-02：读法生成的区域、待结算回波、无人机（都随快照进存档）。</summary>
        public NativeList<CombatZone> Zones;
        /// <summary>FG6-LOG-10：本步液洼整片反应的记录（x = 液洼编号，y = 反应规则下标）。热更层每步取走；不进快照（液洼区域本身的阶段在快照里，读档后热更层按阶段对账）。</summary>
        public NativeList<int2> LeakReactions;
        public NativeList<CombatEcho> Echoes;
        /// <summary>FG2-E2E-01（FG-GAP-043）：引信弹迹（表现数据，按游戏时间到期；不进快照与哈希）。</summary>
        public NativeList<CombatShotTrace> Traces;
        public NativeList<CombatDrone> Drones;
        /// <summary>FG6-DEF-02：护盾（随快照进存档，格式 10）。</summary>
        public NativeList<CombatShield> Shields;
        /// <summary>FG9-FAC-01：本步展开中的偏折场（敌方单位槽位；每步末尾重算，不进快照——由每单位的 <see cref="Silent"/> 状态派生）。</summary>
        public NativeList<int> DeflectActive;
        /// <summary>FG6-DEF-05：攻城剧场（流场、格子缓存、溅射命中）。流场不进快照（纯函数，读档重算）；溅射命中进快照（格式 11）。</summary>
        public CombatSiegeData SiegeState;

        /// <summary>FG2-FW-03：具名标签反应规则（热更层按 fg.TbReaction 在建地点时写入，按 priority 排好序；不进存档——规则是内容，不是状态）。</summary>
        public NativeList<CombatReactionRule> Reactions;
        /// <summary>EMG2-REACT-02：当前这次 DamageUnit 来自破片（瞬时量，不进快照）。</summary>
        public byte EmgFragmentHit;
        /// <summary>FG2-FW-03：每个状态位的效果（反应附加 / 残留区域挂标签时用；按 fg.TbStatusTag 的 effect / amount 写入，32 格）。</summary>
        public NativeArray<CombatStatusFx> StatusFx;
        /// <summary>FG2-FW-03：每条反应（规则下标）累计触发次数与反应额外伤害（随快照进存档；伤害归因与统计面板由 FG2-FW-04 读）。</summary>
        public NativeArray<int> ReactionCount;
        public NativeArray<float> ReactionDamage;
        /// <summary>FG2-FW-03：计数槽 i 属于哪条反应（<see cref="CombatReactionRule.Key"/>；0 = 无键 / 空槽）。登记规则与读档时按键把计数挪到新下标。</summary>
        public NativeArray<int> ReactionKey;

        // ── FG2-FW-04 反馈与伤害归因的“进给”（不进快照、不进状态哈希：只给热更层按步读增量；读档 / 重新登记规则后热更层重取基线）──
        /// <summary>每条反应最后一次触发的位置、出手者单位 ID、目标单位 ID（弹字定位、反应日志的触发者与目标）。</summary>
        public NativeArray<double2> ReactionLastPos;
        public NativeArray<int> ReactionLastSource;
        public NativeArray<int> ReactionLastTarget;
        /// <summary>每条反应打在敌对阵营单位身上的额外伤害（伤害归因：玩家这一边的反应伤害；克制类的返还不计）。</summary>
        public NativeArray<double> ReactionHostileDamage;
        /// <summary>[0] = 敌对阵营单位累计受到的伤害（精确值，<see cref="CombatCounters.DamageToHostile"/> 是逐次四舍五入的整数）。</summary>
        public NativeArray<double> DamageDealtHostile;
        /// <summary>读法生成的区域 / 回波 / 无人机（下标见 <see cref="CombatConst.ReadingFeedZone"/> 等）：累计次数、最后的位置与出手者（读法弹字与音效）。</summary>
        public NativeArray<long> ReadingFeedCount;
        public NativeArray<double2> ReadingFeedPos;
        public NativeArray<int> ReadingFeedOwner;

        /// <summary>玩法事件队列（永不丢弃；热更层每步至多取 MaxGameplayEventsPerStep 条，剩下的留到下一步，进存档）。</summary>
        public NativeList<CombatEvent> Gameplay;
        /// <summary>提示事件（每步清空；超出上限的丢弃计数）。</summary>
        public NativeList<CombatEvent> Cues;

        public NativeArray<CombatScalars> Scalars;
        public NativeArray<CombatCounters> Counters;

        // ── EMG1-KRN-01（ADR-EMG-001 ② / ④ / ⑦ / ⑨，快照格式 16；容器的建、放、增删见 CombatData.Emergence.cs）──
        /// <summary>涌现发号器与总线计数（长度 1）。</summary>
        public NativeArray<EmgScalars> EmgS;
        /// <summary>程序 / 节点 / 指令三张表（只追加、不改写、不压实；快照写全表）。</summary>
        public NativeList<EmgProgram> EmgPrograms;
        public NativeList<EmgNode> EmgNodes;
        public NativeList<EmgInstr> EmgInstrs;
        /// <summary>EMG1-FLASH-01：刷写变体表的表头（下标 = 武器下标；x = 在 <see cref="FlashMap"/> 的起点（−1 = 没有），y = 全长 L0，z = 去核心后的长度 L1）。随快照（Emg 段 5 尾部）。</summary>
        public NativeList<Unity.Mathematics.int4> FlashHead;
        /// <summary>EMG1-FLASH-01：每把武器一段 [截到 0..L0 条的执行武器][去核心后截到 0..L1 条的执行武器][剥离换算：全长列表上持有 k 条 → 去核心列表上 k′ 条]。只追加。随快照（Emg 段 14）。</summary>
        public NativeList<int> FlashMap;
        /// <summary>涌现事件队列（头指针在 EmgS.BusHead；进快照、不丢）。</summary>
        public NativeList<EmgEvent> EmgBus;
        /// <summary>残骸（容量 EmgConst.DefaultWreckCapacity；进快照）。</summary>
        public NativeList<EmgWreck> Wrecks;
        /// <summary>每单位：实体档案下标（−1 = 单位种类默认）与涌现状态基本段（按槽位，随单位一起追加 / 搬移 / 截断）。</summary>
        public NativeList<short> EProfile;
        public NativeList<EmgUnitState> EmgUnit;
        // ── EMG1-BUS-01（FGR-EMG-062～065）：总线的调试计数与派生量（都不进快照、不进状态哈希）──
        /// <summary>调试计数（长度 1）、每种事件累计入队条数（下标 = 事件码，长度 30）、每种事件最后处理的一条（调试层 / 自检读）。读档后从 0 计。</summary>
        public NativeArray<EmgBusStats> EmgStats;
        public NativeArray<long> EmgKindEnq;
        public NativeArray<EmgEvent> EmgLastByKind;
        /// <summary>EMG1-FUZZ-01（ADR-EMG-001 ⑫）：按指令行下标的激活计数。只在模糊测试器打开计数（<see cref="CombatKernel.InstrActivationCounting"/>）时长度 = 指令表行数，
        /// 否则长度 0（计数点只多一条长度比较）。不进快照、不进状态哈希，读档后从 0 计。</summary>
        public NativeList<int> EmgAct;
        /// <summary>EMG4-FUZZ-01（DEBT-EMG2REACT02-02，FGR-EMG-015 规则四“每行都触发过”）：按规则行（<see cref="EmgRules"/> 下标）的成立计数。与 <see cref="EmgAct"/> 同开同关、长度 = 规则表行数，不进快照、不进状态哈希。</summary>
        public NativeList<int> EmgRowAct;
        /// <summary>地点级监听掩码（FGR-EMG-062）：程序表里全部程序 ListenMask 的并集（表只追加，登记程序时并上、读档后重算，不按帧）。只作“整类事件有没有可能有人读”的快速判空；
        /// 真正入队前再按宿主节点的读端行过滤。0 = 本地点没有程序，所有生产点一条比较就返回。</summary>
        public uint EmgListen;
        /// <summary>当前正在结算的出手 / 载荷（瞬时量，见 <see cref="EmgCtx"/>）。</summary>
        public EmgCtx EmgCtx;
        /// <summary>EMG1-TRIG-01：待生成的子载荷 / 定时 / 根弹体（进快照，见 <see cref="EmgSpawn"/>）。</summary>
        public NativeList<EmgSpawn> EmgPending;
        /// <summary>EMG1-TRIG-01：子形态参数（下标 = 子形态码 1～5；热更层按 fg.TbSubPayload 写，缺省 FG19A 初值）。表数据，不进快照。</summary>
        public NativeArray<EmgSubForm> EmgSubForms;
        /// <summary>EMG1-ENT-01：实体档案表（前 EmgConst.ProfileSlots 行是种类默认；热更层按 fg.TbEntityProfile 写，缺省 FG19B 初值）与动能 / 破片参数（长度 1）。表数据，不进快照。</summary>
        public NativeList<EmgProfile> EmgProfiles;
        public NativeArray<EmgEntityParams> EmgEntParams;
        /// <summary>EMG1-ENT-01（ADR ⑦ 第 5 条）：本步待合并的外部血量单位持续伤害（步末清空，不进快照）；EmgMergeCont = 1 时 DamageUnit 的外部血量分支往这里记而不是逐条发请求。</summary>
        public NativeList<EmgMergeReq> EmgMerge;
        public byte EmgMergeCont;
        /// <summary>EMG1-TRIG-01（ADR ③ / ⑤）：EmgHash——障碍圆与残骸圆的派生空间哈希（不进快照；障碍 / 残骸变化时置脏 <see cref="EmgScalars.HashDirty"/>，下次查询时重建）。</summary>
        public EmgHash EmgHash;
        // ── EMG1-CHAIN-01（FGR-EMG-067 / 180；ADR ⑨）──
        /// <summary>因果链环形记录（<see cref="EmgConst.ChainRing"/> 条）与环头（[0] = 下一条写到哪、[1] = 已有几条）。不进快照、不进状态哈希；读档换一份新数据时天然为空。</summary>
        public NativeArray<EmgChainRec> EmgRing;
        public NativeArray<int> EmgRingHead;
        /// <summary>可靠计数（进快照，Emg 段 15 / 16）：规则计数槽（按稳定键开放寻址，槽位本场不挪）与按事件码的入队计数（下标 = 事件码）。</summary>
        public NativeArray<int> EmgRuleKey;
        public NativeArray<int> EmgRuleCount;
        public NativeArray<long> EmgPortCount;
        /// <summary>规则计数槽的进给（不进快照）、本步有变化的槽（脏列表；热更层每步只读它）与去重标记。脏列表在下一步开始时去掉上一步已交出去的部分（两步之间的即时调用留到下一步一起交）。</summary>
        public NativeArray<EmgRuleFeed> EmgRuleFeed;
        public NativeList<short> EmgDirty;
        public NativeArray<byte> EmgDirtyMark;
        /// <summary>EMG1-FW-01（FGR-EMG-233 第 6 条）：本步爆炸反应装甲块数有变化（起爆 / 补块 / 拆装清零）的单位 ID（同一步同一单位只进一次；热更层只在变化时更新）。不进快照。</summary>
        public NativeList<int> EmgEraDirty;
        /// <summary>脏列表前多少条已在上一步交出（下一步开始时去掉）；去重只看其后未交出的部分（两步之间又变化的单位要能再进下一步）。</summary>
        public int EmgEraDirtyPublished;
        /// <summary>EMG1-FW-01（FGR-EMG-184 / 233 第 3 条）：本步破片误伤同阵营单位的命中（x = 受伤单位 ID，y = 破片归属单位 ID）；热更层只读它发友伤通知。不进快照。</summary>
        public NativeList<int3> EmgFriendly;
        public int EmgFriendlyPublished;
        /// <summary>EMG4-CODEX-01（FGR-EMG-194）：本步记“极限”的规则稳定键（一次根出手链深达 3 或结算满 emg.codex.extreme_count 次交互，每条链只记一次；同一交出口径）。不进快照。</summary>
        public NativeList<int> EmgExtreme;
        public int EmgExtremePublished;
        /// <summary>EMG4-CODEX-01：按链号直接映射的计数表（下标 = 链号 &amp; (ChainTally − 1)；x = 链号，y = 规则结算次数，z = 最大链深 | 已记极限位 0x100，w = 最近一条规则的稳定键）。EMGR-TALLY-01：进快照段 33（只写非零行），不进哈希。</summary>
        public NativeArray<int4> EmgChainTally;
        /// <summary>FG15-SYS-02（DEBT-EMGRTALLY01-01）：被更新的链挤出直映射格、还有计数 / 封印的旧链（链号 → 计数行，容量 <see cref="EmgConst.ChainTallyOverflow"/>）；
        /// 格被新链占着的旧链也在这里新开一行。满了丢掉链号较小的一半并把丢掉的最大链号记进 <see cref="EmgTallyDropMax"/>（这些链再来才算丢弃计数）。进快照段 33（格式 27）。</summary>
        public NativeParallelHashMap<int, int4> EmgTallyOver;
        /// <summary>[0] = 溢出表丢弃下限。原生容器：内核一步在 CombatStepJob 的副本上跑，值字段的修改带不回主线程（同 CoatIndexValid）。</summary>
        public NativeArray<int> EmgTallyDropMax;
        // ── EMG2-DISC-01（FGR-EMG-182 / 184）：交互伤害记账（全部不进快照、不进状态哈希；热更层每步读一次已合并的结果，读档后从空开始）──
        /// <summary>本步的交互伤害（按“规则键 + 归属”合并；脏列表同一交出口径）。</summary>
        public NativeList<EmgAttrRow> EmgAttrRows;
        public int EmgAttrPublished;
        /// <summary>下一次 DamageUnit 属于哪条交互（瞬时量）。</summary>
        public EmgAttrScope EmgAttr;
        /// <summary>FG11-ATTR-01 ② / ③：这一次 ApplyStatus 的沾染来自哪块斑块（EmgPatchTouch 开、ApplyStatus 后关；瞬时量）。</summary>
        public EmgAttrScope EmgCoatIn;
        /// <summary>正在结算的规则（瞬时量）：这段时间生成 / 转化的斑块继承它的键与归属。</summary>
        public int EmgRuleKeyNow;
        public EmgOwners EmgRuleOwnersNow;
        /// <summary>上一步交出的最大链深（工作值在 EmgBusStats.DepthWork：步进跑在作业里，CombatData 是值拷贝，跨步状态要放原生数组）。</summary>
        public int EmgDepthPublished;

        public bool IsCreated => Id.IsCreated;

        public static CombatData Create(in CombatConfig config, int capacity)
        {
            capacity = math.max(8, capacity);
            var d = new CombatData
            {
                Config = config,
                Id = new NativeList<int>(capacity, Allocator.Persistent),
                ExtKey = new NativeList<int>(capacity, Allocator.Persistent),
                Kind = new NativeList<byte>(capacity, Allocator.Persistent),
                Faction = new NativeList<byte>(capacity, Allocator.Persistent),
                NavClass = new NativeList<byte>(capacity, Allocator.Persistent),
                Behavior = new NativeList<byte>(capacity, Allocator.Persistent),
                Priority = new NativeList<byte>(capacity, Allocator.Persistent),
                Flags = new NativeList<uint>(capacity, Allocator.Persistent),
                Pos = new NativeList<double2>(capacity, Allocator.Persistent),
                Prev = new NativeList<double2>(capacity, Allocator.Persistent),
                Home = new NativeList<double2>(capacity, Allocator.Persistent),
                Radius = new NativeList<float>(capacity, Allocator.Persistent),
                Speed = new NativeList<float>(capacity, Allocator.Persistent),
                Hp = new NativeList<float>(capacity, Allocator.Persistent),
                MaxHp = new NativeList<float>(capacity, Allocator.Persistent),
                Weapon = new NativeList<int>(capacity, Allocator.Persistent),
                BProfile = new NativeList<int>(capacity, Allocator.Persistent),
                Armor = new NativeList<float4>(capacity, Allocator.Persistent),
                BackHit = new NativeList<float>(capacity, Allocator.Persistent),
                Heat = new NativeList<float>(capacity, Allocator.Persistent),
                AimReadyAt = new NativeList<double>(capacity, Allocator.Persistent),
                NextFireAt = new NativeList<double>(capacity, Allocator.Persistent),
                Cycle = new NativeList<float>(capacity, Allocator.Persistent),
                Secondary = new NativeList<float>(capacity, Allocator.Persistent),
                MarkedUntil = new NativeList<double>(capacity, Allocator.Persistent),
                Status = new NativeList<uint>(capacity, Allocator.Persistent),
                StatusUntil = new NativeList<double>(capacity, Allocator.Persistent),
                StatusDps = new NativeList<float>(capacity, Allocator.Persistent),
                StatusSlow = new NativeList<float>(capacity, Allocator.Persistent),
                StatusVuln = new NativeList<float>(capacity, Allocator.Persistent),
                StatusSource = new NativeList<int>(capacity, Allocator.Persistent),
                StatusStacks = new NativeList<ulong>(capacity, Allocator.Persistent),
                StatusBitUntil = new NativeList<double>(capacity * CombatConst.StatusBitStride, Allocator.Persistent),
                StatusSrcMask = new NativeList<uint>(capacity, Allocator.Persistent),
                StatusSrc = new NativeParallelHashMap<int, int>(64, Allocator.Persistent),
                StatusZoneSlow = new NativeList<float>(capacity, Allocator.Persistent),
                Ammo = new NativeList<float>(capacity, Allocator.Persistent),
                Siege = new NativeList<CombatSiegeUnit>(capacity, Allocator.Persistent),
                Silent = new NativeList<CombatSilentUnit>(capacity, Allocator.Persistent),
                Foundry = new NativeList<CombatFoundryUnit>(capacity, Allocator.Persistent),
                Clarity = new NativeList<CombatClarityUnit>(capacity, Allocator.Persistent),
                ClarityPending = new NativeList<CombatClarityPending>(4, Allocator.Persistent),
                SlagZones = new NativeList<float3>(4, Allocator.Persistent),
                AcidShapes = new NativeList<float4>(4, Allocator.Persistent),
                MarshElecShape = new NativeList<float4>(4, Allocator.Persistent),
                MarshElecAt = new NativeList<double>(4, Allocator.Persistent),
                PolluteTargets = new NativeList<float3>(4, Allocator.Persistent),
                SiegeState = CombatSiegeData.Create(),
                Cmd = new NativeList<CombatCommand>(capacity, Allocator.Persistent),
                Direct = new NativeList<float2>(capacity, Allocator.Persistent),
                NavSt = new NativeList<byte>(capacity, Allocator.Persistent),
                NavSerial = new NativeList<int>(capacity, Allocator.Persistent),
                NavFail = new NativeList<byte>(capacity, Allocator.Persistent),
                RouteOff = new NativeList<int>(capacity, Allocator.Persistent),
                RouteLen = new NativeList<int>(capacity, Allocator.Persistent),
                RouteIdx = new NativeList<int>(capacity, Allocator.Persistent),
                RouteEnd = new NativeList<double2>(capacity, Allocator.Persistent),
                RoutePts = new NativeList<int2>(64, Allocator.Persistent),
                NavOut = new NativeList<CombatNavRequest>(8, Allocator.Persistent),
                SlotOfId = new NativeList<int>(capacity + 1, Allocator.Persistent),
                Weapons = new NativeList<CombatWeapon>(16, Allocator.Persistent),
                Profiles = new NativeList<CombatBehaviorProfile>(16, Allocator.Persistent),
                Obstacles = new NativeList<float3>(16, Allocator.Persistent),
                TerrainCircles = new NativeList<float3>(4, Allocator.Persistent),
                StaticBlockers = new NativeList<float4>(16, Allocator.Persistent),
                TerrainCircleGrid = new NativeHashMap<int, int2>(16, Allocator.Persistent),
                TerrainCircleGridIndices = new NativeList<int>(16, Allocator.Persistent),
                Pois = new NativeList<float3>(8, Allocator.Persistent),
                PoiReached = new NativeList<byte>(8, Allocator.Persistent),
                Projectiles = new NativeList<CombatProjectile>(math.max(16, config.ProjectileCapacity), Allocator.Persistent),
                Zones = new NativeList<CombatZone>(16, Allocator.Persistent),
                LeakReactions = new NativeList<int2>(4, Allocator.Persistent),
                Echoes = new NativeList<CombatEcho>(16, Allocator.Persistent),
                Traces = new NativeList<CombatShotTrace>(16, Allocator.Persistent),
                Drones = new NativeList<CombatDrone>(16, Allocator.Persistent),
                Shields = new NativeList<CombatShield>(4, Allocator.Persistent),
                DeflectActive = new NativeList<int>(4, Allocator.Persistent),
                Reactions = new NativeList<CombatReactionRule>(CombatConst.MaxReactions, Allocator.Persistent),
                StatusFx = new NativeArray<CombatStatusFx>(32, Allocator.Persistent),
                ReactionCount = new NativeArray<int>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionDamage = new NativeArray<float>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionKey = new NativeArray<int>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionLastPos = new NativeArray<double2>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionLastSource = new NativeArray<int>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionLastTarget = new NativeArray<int>(CombatConst.MaxReactions, Allocator.Persistent),
                ReactionHostileDamage = new NativeArray<double>(CombatConst.MaxReactions, Allocator.Persistent),
                DamageDealtHostile = new NativeArray<double>(1, Allocator.Persistent),
                ReadingFeedCount = new NativeArray<long>(CombatConst.ReadingFeedKinds, Allocator.Persistent),
                ReadingFeedPos = new NativeArray<double2>(CombatConst.ReadingFeedKinds, Allocator.Persistent),
                ReadingFeedOwner = new NativeArray<int>(CombatConst.ReadingFeedKinds, Allocator.Persistent),
                Gameplay = new NativeList<CombatEvent>(64, Allocator.Persistent),
                Cues = new NativeList<CombatEvent>(64, Allocator.Persistent),
                Scalars = new NativeArray<CombatScalars>(1, Allocator.Persistent),
                Counters = new NativeArray<CombatCounters>(1, Allocator.Persistent),
            };
            d.EmgCreate(capacity);
            d.SlotOfId.Add(-1); // ID 0 = 没有
            d.Scalars[0] = new CombatScalars
            {
                NextId = 1,
                DirectMinY = -CombatConst.NoClamp,
                DirectMaxY = CombatConst.NoClamp,
            };
            return d;
        }

        public void Dispose()
        {
            if (!IsCreated)
            {
                return;
            }
            Id.Dispose();
            ExtKey.Dispose();
            Kind.Dispose();
            Faction.Dispose();
            NavClass.Dispose();
            Behavior.Dispose();
            Priority.Dispose();
            Flags.Dispose();
            Pos.Dispose();
            Prev.Dispose();
            Home.Dispose();
            Radius.Dispose();
            Speed.Dispose();
            Hp.Dispose();
            MaxHp.Dispose();
            Weapon.Dispose();
            BProfile.Dispose();
            Armor.Dispose();
            BackHit.Dispose();
            Heat.Dispose();
            AimReadyAt.Dispose();
            NextFireAt.Dispose();
            Cycle.Dispose();
            Secondary.Dispose();
            MarkedUntil.Dispose();
            Status.Dispose();
            StatusUntil.Dispose();
            StatusDps.Dispose();
            StatusSlow.Dispose();
            StatusVuln.Dispose();
            StatusSource.Dispose();
            StatusStacks.Dispose();
            StatusBitUntil.Dispose();
            StatusSrcMask.Dispose();
            StatusSrc.Dispose();
            StatusZoneSlow.Dispose();
            Ammo.Dispose();
            Siege.Dispose();
            Silent.Dispose();
            Foundry.Dispose();
            Clarity.Dispose();
            ClarityPending.Dispose();
            SlagZones.Dispose();
            AcidShapes.Dispose();
            MarshElecShape.Dispose();
            MarshElecAt.Dispose();
            PolluteTargets.Dispose();
            SiegeState.Dispose();
            Cmd.Dispose();
            Direct.Dispose();
            NavSt.Dispose();
            NavSerial.Dispose();
            NavFail.Dispose();
            RouteOff.Dispose();
            RouteLen.Dispose();
            RouteIdx.Dispose();
            RouteEnd.Dispose();
            RoutePts.Dispose();
            NavOut.Dispose();
            SlotOfId.Dispose();
            Weapons.Dispose();
            Profiles.Dispose();
            Obstacles.Dispose();
            if (TerrainCircles.IsCreated) TerrainCircles.Dispose();
            if (StaticBlockers.IsCreated) StaticBlockers.Dispose();
            if (TerrainCircleGrid.IsCreated) TerrainCircleGrid.Dispose();
            if (TerrainCircleGridIndices.IsCreated) TerrainCircleGridIndices.Dispose();
            Pois.Dispose();
            PoiReached.Dispose();
            Projectiles.Dispose();
            Zones.Dispose();
            LeakReactions.Dispose();
            Echoes.Dispose();
            Traces.Dispose();
            Drones.Dispose();
            Shields.Dispose();
            DeflectActive.Dispose();
            Reactions.Dispose();
            StatusFx.Dispose();
            ReactionCount.Dispose();
            ReactionDamage.Dispose();
            ReactionKey.Dispose();
            ReactionLastPos.Dispose();
            ReactionLastSource.Dispose();
            ReactionLastTarget.Dispose();
            ReactionHostileDamage.Dispose();
            DamageDealtHostile.Dispose();
            ReadingFeedCount.Dispose();
            ReadingFeedPos.Dispose();
            ReadingFeedOwner.Dispose();
            Gameplay.Dispose();
            Cues.Dispose();
            Scalars.Dispose();
            Counters.Dispose();
            EmgDispose();
        }

        public int Count => Id.Length;

        public int ZoneCap => Config.ZoneCapacity > 0 ? Config.ZoneCapacity : CombatConst.DefaultZoneCapacity;
        public int FieldZoneCap => Config.FieldZoneCapacity > 0 ? Config.FieldZoneCapacity : CombatConst.DefaultFieldZoneCapacity;
        public int EchoCap => Config.EchoCapacity > 0 ? Config.EchoCapacity : CombatConst.DefaultEchoCapacity;
        public int DroneCap => Config.DroneCapacity > 0 ? Config.DroneCapacity : CombatConst.DefaultDroneCapacity;
        public int PoolZoneCap => Config.PoolZoneCapacity > 0 ? Config.PoolZoneCapacity : CombatConst.DefaultPoolZoneCapacity;

        /// <summary>FG2-FW-02：这个单位此刻身上的状态标签（已到期的算没有）。</summary>
        public bool StatusActive(int slot, double now) => Status[slot] != 0u && StatusUntil[slot] > now;

        public int SlotOf(int id) => id > 0 && id < SlotOfId.Length ? SlotOfId[id] : -1;

        public bool IsAlive(int slot) => slot >= 0 && (Flags[slot] & (uint)CombatUnitFlags.Alive) != 0;

        public bool Has(int slot, CombatUnitFlags f) => (Flags[slot] & (uint)f) != 0;

        public void Set(int slot, CombatUnitFlags f, bool on)
        {
            uint v = Flags[slot];
            Flags[slot] = on ? (v | (uint)f) : (v & ~(uint)f);
        }

        /// <summary>追加一个单位（全部 SoA 同步增长）。返回槽位。</summary>
        public int Append(in CombatSpawn s, int id)
        {
            int slot = Id.Length;
            Id.Add(id);
            ExtKey.Add(s.ExtKey);
            Kind.Add((byte)s.Kind);
            Faction.Add((byte)s.Faction);
            NavClass.Add(s.Faction == CombatFaction.Hostile && s.NavClass == 0 ? BinGames.Sim.Nav.NavConst.ClassHostile : s.NavClass);
            Behavior.Add((byte)s.Behavior);
            Priority.Add(s.Priority);
            Flags.Add((uint)s.Flags);
            Pos.Add(s.Position);
            Prev.Add(s.Position);
            Home.Add(s.Home);
            Radius.Add(s.Radius);
            Speed.Add(s.Speed);
            Hp.Add(s.Health);
            MaxHp.Add(s.MaxHealth);
            Weapon.Add(s.Weapon);
            BProfile.Add(s.BehaviorProfile);
            // 半角 ≥ 180° = 全方位（取 -2，避免正对背面时单精度点积略小于 -1 漏判；FG6-DEF-01 炮塔座等级装甲、靶场护盾靶都是全方位）。
            float cosHalf = s.ArmorHalfAngleDeg >= 180f ? -2f : math.cos(math.radians(s.ArmorHalfAngleDeg));
            float2 facing = math.lengthsq(s.ArmorFacing) > 1e-12f ? math.normalize(s.ArmorFacing) : new float2(0f, -1f);
            Armor.Add(new float4(s.ArmorFraction, cosHalf, facing.x, facing.y));
            BackHit.Add(s.BackHitBonus);
            Heat.Add(s.Heat);
            AimReadyAt.Add(s.AimReadyAt);
            NextFireAt.Add(s.NextFireAt);
            Cycle.Add(s.Cycle);
            Secondary.Add(s.Secondary);
            MarkedUntil.Add(0);
            Status.Add(0u);
            StatusUntil.Add(0);
            StatusDps.Add(0f);
            StatusSlow.Add(0f);
            StatusVuln.Add(0f);
            StatusSource.Add(0);
            StatusStacks.Add(0UL);
            for (int b = 0; b < CombatConst.StatusBitStride; b++)
            {
                StatusBitUntil.Add(0);
            }
            StatusSrcMask.Add(0u);
            StatusZoneSlow.Add(0f);
            Ammo.Add(math.max(0f, s.Ammo));
            Siege.Add(s.Siege);
            Silent.Add(default);
            Foundry.Add(default);
            Clarity.Add(default);
            Cmd.Add(default);
            Direct.Add(float2.zero);
            NavSt.Add(0);
            NavSerial.Add(0);
            NavFail.Add(0);
            RouteOff.Add(0);
            RouteLen.Add(0);
            RouteIdx.Add(0);
            RouteEnd.Add(s.Position);
            EmgAppend();
            while (SlotOfId.Length <= id)
            {
                SlotOfId.Add(-1);
            }
            SlotOfId[id] = slot;
            return slot;
        }

        /// <summary>FG15-SYS-02（DEBT-FG11ATTR01-01）：槽位 <paramref name="slot"/> 状态位 <paramref name="bit"/> 的来源单位 Id（0 = 没有）。O(1)。</summary>
        public int BitSrc(int slot, int bit) =>
            (StatusSrcMask[slot] & (1u << bit)) != 0u && StatusSrc.TryGetValue(slot * CombatConst.StatusBitStride + bit, out int v) ? v : 0;

        /// <summary>写一位的来源（0 = 清掉：删行、清掩码位）。</summary>
        public void SetBitSrc(int slot, int bit, int source)
        {
            uint m = 1u << bit;
            int key = slot * CombatConst.StatusBitStride + bit;
            if (source != 0)
            {
                StatusSrc[key] = source;
                StatusSrcMask[slot] |= m;
            }
            else if ((StatusSrcMask[slot] & m) != 0u)
            {
                StatusSrc.Remove(key);
                StatusSrcMask[slot] &= ~m;
            }
        }

        /// <summary>清掉一个槽位全部状态位来源。</summary>
        public void ClearBitSrc(int slot)
        {
            uint bits = StatusSrcMask[slot];
            while (bits != 0u)
            {
                int b = math.tzcnt(bits);
                bits &= bits - 1u;
                StatusSrc.Remove(slot * CombatConst.StatusBitStride + b);
            }
            StatusSrcMask[slot] = 0u;
        }

        /// <summary>压实搬槽位：先清掉目标槽位残留的行（被移除单位留下的），再把来源行改挂到新槽位，原槽位清空（之后被覆盖 / 截掉都不会误删）。</summary>
        private void MoveBitSrc(int from, int to)
        {
            ClearBitSrc(to);
            uint bits = StatusSrcMask[from];
            while (bits != 0u)
            {
                int b = math.tzcnt(bits);
                bits &= bits - 1u;
                int k0 = from * CombatConst.StatusBitStride + b;
                StatusSrc.TryGetValue(k0, out int v);
                StatusSrc.Remove(k0);
                StatusSrc[to * CombatConst.StatusBitStride + b] = v;
            }
            StatusSrcMask[to] = StatusSrcMask[from];
            StatusSrcMask[from] = 0u;
        }

        /// <summary>截断前：删掉被截掉槽位（被移除、没被覆盖的单位）的来源行。</summary>
        private void DropBitSrcFrom(int length)
        {
            for (int i = length; i < StatusSrcMask.Length; i++)
            {
                ClearBitSrc(i);
            }
        }

        /// <summary>把槽位 <paramref name="from"/> 的全部字段搬到 <paramref name="to"/>（压实用，to &lt; from）。</summary>
        public void MoveSlot(int from, int to)
        {
            Id[to] = Id[from];
            ExtKey[to] = ExtKey[from];
            Kind[to] = Kind[from];
            Faction[to] = Faction[from];
            NavClass[to] = NavClass[from];
            Behavior[to] = Behavior[from];
            Priority[to] = Priority[from];
            Flags[to] = Flags[from];
            Pos[to] = Pos[from];
            PosEpoch++; // FG15-SYS-02：区域网格按它判断单位挪没挪
            Prev[to] = Prev[from];
            Home[to] = Home[from];
            Radius[to] = Radius[from];
            Speed[to] = Speed[from];
            Hp[to] = Hp[from];
            MaxHp[to] = MaxHp[from];
            Weapon[to] = Weapon[from];
            BProfile[to] = BProfile[from];
            Armor[to] = Armor[from];
            BackHit[to] = BackHit[from];
            Heat[to] = Heat[from];
            AimReadyAt[to] = AimReadyAt[from];
            NextFireAt[to] = NextFireAt[from];
            Cycle[to] = Cycle[from];
            Secondary[to] = Secondary[from];
            MarkedUntil[to] = MarkedUntil[from];
            Status[to] = Status[from];
            StatusUntil[to] = StatusUntil[from];
            StatusDps[to] = StatusDps[from];
            StatusSlow[to] = StatusSlow[from];
            StatusVuln[to] = StatusVuln[from];
            StatusSource[to] = StatusSource[from];
            StatusStacks[to] = StatusStacks[from];
            for (int b = 0; b < CombatConst.StatusBitStride; b++)
            {
                StatusBitUntil[to * CombatConst.StatusBitStride + b] = StatusBitUntil[from * CombatConst.StatusBitStride + b];
            }
            MoveBitSrc(from, to);
            StatusZoneSlow[to] = StatusZoneSlow[from];
            Ammo[to] = Ammo[from];
            Siege[to] = Siege[from];
            Silent[to] = Silent[from];
            Foundry[to] = Foundry[from];
            Clarity[to] = Clarity[from];
            Cmd[to] = Cmd[from];
            Direct[to] = Direct[from];
            NavSt[to] = NavSt[from];
            NavSerial[to] = NavSerial[from];
            NavFail[to] = NavFail[from];
            RouteOff[to] = RouteOff[from];
            RouteLen[to] = RouteLen[from];
            RouteIdx[to] = RouteIdx[from];
            RouteEnd[to] = RouteEnd[from];
            EmgMoveSlot(from, to);
        }

        public void Truncate(int length)
        {
            Id.ResizeUninitialized(length);
            ExtKey.ResizeUninitialized(length);
            Kind.ResizeUninitialized(length);
            Faction.ResizeUninitialized(length);
            NavClass.ResizeUninitialized(length);
            Behavior.ResizeUninitialized(length);
            Priority.ResizeUninitialized(length);
            Flags.ResizeUninitialized(length);
            Pos.ResizeUninitialized(length);
            Prev.ResizeUninitialized(length);
            Home.ResizeUninitialized(length);
            Radius.ResizeUninitialized(length);
            Speed.ResizeUninitialized(length);
            Hp.ResizeUninitialized(length);
            MaxHp.ResizeUninitialized(length);
            Weapon.ResizeUninitialized(length);
            BProfile.ResizeUninitialized(length);
            Armor.ResizeUninitialized(length);
            BackHit.ResizeUninitialized(length);
            Heat.ResizeUninitialized(length);
            AimReadyAt.ResizeUninitialized(length);
            NextFireAt.ResizeUninitialized(length);
            Cycle.ResizeUninitialized(length);
            Secondary.ResizeUninitialized(length);
            MarkedUntil.ResizeUninitialized(length);
            Status.ResizeUninitialized(length);
            StatusUntil.ResizeUninitialized(length);
            StatusDps.ResizeUninitialized(length);
            StatusSlow.ResizeUninitialized(length);
            StatusVuln.ResizeUninitialized(length);
            StatusSource.ResizeUninitialized(length);
            StatusStacks.ResizeUninitialized(length);
            StatusBitUntil.ResizeUninitialized(length * CombatConst.StatusBitStride);
            DropBitSrcFrom(length);
            StatusSrcMask.ResizeUninitialized(length);
            StatusZoneSlow.ResizeUninitialized(length);
            Ammo.ResizeUninitialized(length);
            Siege.ResizeUninitialized(length);
            Silent.ResizeUninitialized(length);
            Foundry.ResizeUninitialized(length);
            Clarity.ResizeUninitialized(length);
            Cmd.ResizeUninitialized(length);
            Direct.ResizeUninitialized(length);
            NavSt.ResizeUninitialized(length);
            NavSerial.ResizeUninitialized(length);
            NavFail.ResizeUninitialized(length);
            RouteOff.ResizeUninitialized(length);
            RouteLen.ResizeUninitialized(length);
            RouteIdx.ResizeUninitialized(length);
            RouteEnd.ResizeUninitialized(length);
            EmgTruncate(length);
        }

        /// <summary>全部单位与标量清空（读档前）。武器 / 行为表、障碍、兴趣点另行覆盖。</summary>
        public void ClearUnits()
        {
            Truncate(0);
            SlotOfId.Clear();
            SlotOfId.Add(-1);
            Projectiles.Clear();
            Zones.Clear();
            LeakReactions.Clear();
            Echoes.Clear();
            Traces.Clear();
            Drones.Clear();
            Shields.Clear();
            DeflectActive.Clear();
            ClarityPending.Clear();
            SiegeState.ClearImpacts();
            Gameplay.Clear();
            Cues.Clear();
            RoutePts.Clear();
            NavOut.Clear();
            EmgClearState();
        }
    }
}
