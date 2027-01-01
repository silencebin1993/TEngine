using System;
using System.Collections.Generic;
using BinGames.Sim.Combat;
using BinGames.Sim.Nav;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Core;
using GameLogic.Localization;
using TEngine;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.Campaign.Combat
{
    /// <summary>
    /// 地点的战斗规则挂点（热更层，事件驱动）：内核把逐单位的循环跑完，只把“需要玩法层结算”的事情作为事件交回来——
    /// 具名敌人阵亡（掉落、目标、反馈）、对血量在热更层的单位（机器、首领）的伤害 / 治疗请求、标记、兴趣点、训练靶交战。
    /// 每步事件数有上限（combat.events.gameplay_per_step），与单位数无关。各地点按自己的 Demo 规则实现子类。
    /// </summary>
    public abstract class CombatSiteRules
    {
        public virtual void OnEnemyDamaged(CombatSite site, RegionEnemyRecord enemy, float damage) { }
        public virtual void OnEnemyKilled(CombatSite site, RegionEnemyRecord enemy) { }
        /// <summary>FG10-FAC-01（复核修复）：具名敌人自毁（爬行者自爆 / 无人机投放后），不是被击毁——不掉落、不记击杀、不解锁靶子、不放击毁音，
        /// 但“场上已清除”、驻军全灭 → 据点摧毁、视图刷新照做（否则最后一台驻军自爆时据点永远不倒）。默认只做驻军簿记。</summary>
        public virtual void OnEnemySelfDestructed(CombatSite site, RegionEnemyRecord enemy) => SiteGarrisonService.OnEnemyKilled(CampaignSession.Current, enemy);
        /// <summary>血量在热更层的敌人（首领）受到伤害。返回 false = 结算被拒（阶段不可伤等）。</summary>
        public virtual bool ApplyExternalEnemyDamage(CombatSite site, RegionEnemyRecord enemy, float damage) => false;
        public virtual bool ApplyExternalEnemyHeal(CombatSite site, RegionEnemyRecord enemy, float amount) => false;
        /// <summary>血量在热更层、但不是区域敌人记录的目标（家园训练靶）受到编队攻击。<paramref name="attackerLogicId"/> 0 = 不是机器。</summary>
        public virtual void ApplyExternalDamageByKey(CombatSite site, string key, float damage, int attackerLogicId) { }
        /// <summary>FG6-DEF-01（DEBT-FG2FW02-07）：血量在内核、不是区域敌人记录的具名目标（家园训练靶）受了伤 / 被打空——内核结算完（载体投送与固件读法都生效）交回记录。
        /// <paramref name="attackerLogicId"/> 0 = 不是机器（持续伤害等没有来源时）。</summary>
        public virtual void OnKeyedTargetDamaged(CombatSite site, string key, float damage, float healthAfter, int attackerLogicId, bool killed) { }
        public virtual void OnMachineMarked(CombatSite site, int logicId, float seconds, RegionEnemyRecord scout) { }
        public virtual void OnMarkCleared(CombatSite site, int logicId, RegionEnemyRecord jammer) { }
        public virtual void OnMarkMissed(CombatSite site, RegionEnemyRecord scout) { }
        public virtual void OnPoiReached(CombatSite site, int poiIndex, int logicId, Vector2 machinePosition) { }
        public virtual void OnEngageRequest(CombatSite site, int logicId) { }
        /// <summary>FG0-ARCH-06：工作赶路寻路失败（目标无法到达）。<paramref name="at"/> = 机器所在位置。</summary>
        public virtual void OnWorkBlocked(CombatSite site, int logicId, NavFailReason reason, Vector2 at) { }
        /// <summary>目标“当前不可伤”时给玩家看的原因（阶段名）。</summary>
        public virtual string InvulnerableDetail(RegionEnemyRecord enemy) => string.Empty;
    }

    /// <summary>机器武器参数的来源信息（开火提示音按主武器区分；装配解析失败时的原因）。</summary>
    public struct MachineWeaponInfo
    {
        public string PrimaryId;
        public string FailureReason;
        public int WeaponIndex;
        /// <summary>FG1-SIG-03：这组参数是按“信号接入”结算的（插入了信号核固件）。</summary>
        public bool Uplinked;
        /// <summary>FG1-SIG-03：核心固件冷却中，本该有的反应暂不发动。</summary>
        public bool ReactionSuppressed;
        /// <summary>FG1-SIG-03：这组参数的具名反应来自信号带进来的核心固件（冷却 &gt; 0）——内核发动一次后当场压住（<see cref="CombatUnitFlags.ReactionGated"/>）。</summary>
        public bool ReactionGated;
        /// <summary>FG1-SIG-06（FGR-SIG-061）：接入口里插着信号裸跑的未破解常规固件、信号上的计次间隔已过——下一发算一次“发动”（<see cref="CombatUnitFlags.RawGated"/>）。</summary>
        public bool RawGated;
        /// <summary>FG1-VFX-01：功能组件（func_dash / func_marker，没有为 null）——机身形变挑形变部件用。</summary>
        public string UtilityId;
        /// <summary>FG1-VFX-01（FGR-FW-021）：这组参数的编译结果里生效固件的类别集合 → 机身状态（<see cref="Blueprint.MachineMorph.MaskOf(Blueprint.BlueprintCircuitPreview)"/>）。
        /// 与武器参数同一次解析得出，表现层（<c>MachineMorphView</c>）只读这里，不另算。</summary>
        public Blueprint.MorphMask Morph;
        /// <summary>FG2-FW-04：这组参数的编译结果里生效的固件（反应日志“参与的固件”从这里按反应配料筛）。</summary>
        public string[] FirmwareIds;
        /// <summary>EMG1-PRG-01：这组参数编出的程序（树、原因、热量分项；空程序 = 只有基础攻击）。程序树预览只读这里与编译器，不另算（IC-REQ-010）。</summary>
        public Emergence.EmgProgramResult Program;
        /// <summary>EMG1-FW-01（FGR-EMG-193 第 3 条）：机器质量加成（功能组件 + 结构模块写 prop.mass 的 modify 相加，封顶 emg.part.prop_sum_cap），0 = 按底盘。</summary>
        public float MassBonus;
        /// <summary>EMG3-SQD-01：结构模块（struct_*，没有为 null）——它声明了 sqd.relay scope 时这台车是中继机器（<see cref="CombatSite.ApplyRelay"/>，按声明判，不认模块 ID）。</summary>
        public string StructureId;
        /// <summary>EMG1-FW-01：底盘的实体档案下标 + 1（装配刷新时按它重写质量；0 = 解析失败 / 没有档案）。</summary>
        public short ChassisProfileRef;
        /// <summary>EMG1-PRG-01：程序没能登记进内核时的原因文本键（表满 <c>emg.compile.table_full</c>，武器退回只有基础攻击 + 旧读法），正常为 null。</summary>
        public string ProgramNoteKey;
    }

    /// <summary>
    /// FG0-ARCH-03（FG14 FGR-ARC-003）：一个地点的战斗内核门面（热更层）。一个地点一份，与地点同生命周期（载入即建、卸载即释放）。
    ///
    /// - 己方机器、具名敌人、首领、训练靶、突袭者、炮塔都是内核单位；本类只维护“LogicId / 敌人实例 ID ↔ 单位 ID”的映射。
    /// - 真相划分：位置、移动、编队命令、冷却、热量、标记、弹体 → 内核；机器与首领的血量、存在性 → 记录（内核是镜像，事件结算后回写）；
    ///   具名普通敌人的血量 → 内核（受伤 / 阵亡事件同步到记录）；突袭规模的匿名单位 → 只在内核。
    /// - 每个模拟步：<see cref="Step"/> = 内核一步（Burst）+ 排空至多 N 条事件（玩法事件与提示事件按序号合并，保持 Demo 的先后顺序）。
    /// - 存档：<see cref="Snapshot"/> / <see cref="TryRestore"/>（CombatState 域）；另把位置、热量、冷却写回记录（其它系统仍读记录）。
    /// 热更层每步开销 = 常数次内核调用 + 至多 N 条事件（FGR-SYS-042）。
    /// </summary>
    public sealed partial class CombatSite : IDisposable
    {
        public string SiteId { get; }

        private static float DamageNumberHeight => GameLogic.Core.UiTuningValues.TryGet("reaction.popup_height", out float h) ? h : 1.6f;

        /// <summary>本地点的内核。**只给桥接层（Campaign/Combat/）与 Editor 自检 / 性能探针用**：热更层玩法代码一律经本类的门面方法碰内核
        /// （FG14 §5 硬约束 3），“战斗内核”自检的扫描段断言 Campaign/Combat/ 以外的热更代码没有直接访问它。</summary>
        public CombatKernel Kernel { get; private set; }

        /// <summary>FG7-ENV-03（FGR-LOG-045 寒潮）：武器散热加成门面。天气服务每步开头调用；与内核当前值一致时不写（O(1)），
        /// 内核重建（读档 / 进出家园）后第一次调用即对齐。热更玩法代码经此门面写内核，不直接碰 <see cref="Kernel"/>（FG14 §5 硬约束 3）。</summary>
        public void SyncDissipationBonus(float bonus)
        {
            if (Kernel != null && !Mathf.Approximately(Kernel.DissipationBonus, bonus))
            {
                Kernel.DissipationBonus = bonus;
            }
        }

        public CombatSiteRules Rules { get; set; }
        public RegionSquadCommandSystem Squad { get; set; }
        public CombatTransformSync Sync { get; private set; }
        public CombatRenderer Renderer { get; private set; }

        /// <summary>FG5-RND-03：全息画法（靶场的仿真投影与投影靶，FGR-RND-031）。在第一次绘制前设置；渲染器按它画扫描线全息。</summary>
        public bool HologramRender { get; set; }

        /// <summary>FG5-RND-03：本地点自己的事件旁听者（靶场读数：开火、过热、阵亡、装配反应）。在 <see cref="ProcessEvents"/> 里逐条先于结算调用，
        /// O(本步事件数)；不改变结算本身。普通地点为空。</summary>
        public Action<CombatSite, CombatEvent> EventObserver { get; set; }

        // FG5-RND-03（FG-GAP-061）：不登记成机器 / 敌人的内核单位（训练靶、靶场投影与投影靶）在反应日志里的名字（文本键 + 参数）与参与的固件。
        private readonly Dictionary<int, (string Key, string Arg, bool ArgIsKey, string[] Firmware)> _unitLabels = new Dictionary<int, (string, string, bool, string[])>();

        /// <summary>FG5-RND-03（FG-GAP-061）：给一个内核单位起日志里的名字（例如“训练靶”“投影靶·重甲靶”“投影·突击型”）；<paramref name="firmware"/> = 它生效的固件（反应日志“参与的固件”）。</summary>
        /// <paramref name="argIsTextKey"/> = true 时参数本身也是文本键（例如靶子名），日志显示时再翻译，切语言后旧日志跟着换。
        public void SetUnitLabel(int unitId, string textKey, string arg = null, string[] firmware = null, bool argIsTextKey = false)
        {
            if (unitId <= 0 || string.IsNullOrEmpty(textKey))
            {
                return;
            }
            _unitLabels[unitId] = (textKey, arg, argIsTextKey, firmware);
        }

        public void ClearUnitLabel(int unitId) => _unitLabels.Remove(unitId);

        public bool TryGetUnitLabel(int unitId, out string textKey, out string arg, out string[] firmware) =>
            TryGetUnitLabel(unitId, out textKey, out arg, out _, out firmware);

        public bool TryGetUnitLabel(int unitId, out string textKey, out string arg, out bool argIsTextKey, out string[] firmware)
        {
            if (_unitLabels.TryGetValue(unitId, out (string Key, string Arg, bool ArgIsKey, string[] Firmware) v))
            {
                textKey = v.Key;
                arg = v.Arg;
                argIsTextKey = v.ArgIsKey;
                firmware = v.Firmware;
                return true;
            }
            textKey = null;
            arg = null;
            argIsTextKey = false;
            firmware = null;
            return false;
        }

        /// <summary>玩家机器记录的阵营标识（MachineRecord.FactionId；Demo 敌人命中机器入口的阵营校验）。</summary>
        public const string MachinePlayerFaction = "Player";

        /// <summary>每步处理的玩法事件上限、提示事件上限（来自 combat.events.*）。</summary>
        public int MaxEventsPerStep { get; }

        /// <summary>最近一步的耗时（内核 / 事件处理，毫秒）与本步处理的事件数（性能证据）。</summary>
        public double LastKernelMs => Kernel?.LastStepMs ?? 0;
        public double LastEventsMs { get; private set; }
        public int LastEventsProcessed { get; private set; }
        public long TotalEventsProcessed { get; private set; }

        private readonly Dictionary<int, int> _machineUnit = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _unitMachine = new Dictionary<int, int>();
        /// <summary>EMGR-GL-01（DEBT-EMG2DISC01-04 前半）：已从本地点注销（撤离 / 阵亡后清理 / 派遣）的单位 → 机器，只给交互伤害归因用（<see cref="TryGetCreditMachine"/>）。
        /// 内核单位 ID 单调递增、同一内核里不复用；换内核（Dispose / 读档 TryRestore）时清空——读档后仍能分到归 FG15-SYS-01。
        /// FG15-SYS-01（DEBT-EMG2DISC01-04 后半）：随地点快照进存档（<see cref="CombatSiteRecord.DepartedUnits"/>），读档后仍能分到；
        /// 存档时与表涨到上次清理后的 2 倍（至少 64 条）时，删掉已不在任何在途归属里的单位（<see cref="CombatKernel.CollectAttributedUnits"/>）——条目数 = 还挂在在途归属里的已注销单位数。</summary>
        private readonly Dictionary<int, int> _departedUnitMachine = new Dictionary<int, int>();
        private readonly HashSet<int> _attributedScratch = new HashSet<int>();
        private readonly List<int> _departedScratch = new List<int>();
        private int _departedPruneAt = 64;

        /// <summary>自检读点：“已注销单位 → 机器”表的条目数。</summary>
        public int DepartedCreditCount => _departedUnitMachine.Count;

        /// <summary>删掉已不在任何在途归属里的已注销单位（存档时、表变大时；O(内核归属表 + 本表)）。</summary>
        public void PruneDepartedCredits()
        {
            if (_departedUnitMachine.Count > 0 && !IsDisposed)
            {
                Kernel.CollectAttributedUnits(_attributedScratch);
                _departedScratch.Clear();
                foreach (int unit in _departedUnitMachine.Keys)
                {
                    if (!_attributedScratch.Contains(unit))
                    {
                        _departedScratch.Add(unit);
                    }
                }
                foreach (int unit in _departedScratch)
                {
                    _departedUnitMachine.Remove(unit);
                }
            }
            _departedPruneAt = Math.Max(64, _departedUnitMachine.Count * 2);
        }
        private readonly Dictionary<string, int> _enemyUnit = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _unitEnemy = new Dictionary<int, string>();
        private readonly List<string> _keys = new List<string>();
        private readonly Dictionary<string, int> _keyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, HomeValleyMachineMarker> _markerByUnit = new Dictionary<int, HomeValleyMachineMarker>();
        private readonly Dictionary<string, int> _weaponIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, MachineWeaponInfo> _machineWeapons = new Dictionary<int, MachineWeaponInfo>();
        /// <summary>EMG1-UX-01（DEBT-EMG1PRG01-01）：登记进程序表时因表满被拒的程序签名——电路编辑器的程序树据此显示 emg.compile.table_full。
        /// 阶段 1 程序表只追加不压实（DEBT-EMG1KRN01-01），被拒的签名此后不会再登记成功；地点重开（读档）时随武器重编重建。</summary>
        private readonly HashSet<string> _rejectedPrograms = new HashSet<string>(System.StringComparer.Ordinal);
        private bool _emgTriggerHookRaised;

        /// <summary>这个程序（编译签名）在本地点登记时被拒（程序表已满）。O(1)。</summary>
        public bool IsProgramRejected(string signature) => !string.IsNullOrEmpty(signature) && _rejectedPrograms.Contains(signature);
        private readonly List<CombatEvent> _merge = new List<CombatEvent>(64);
        private static readonly Comparison<CombatEvent> BySeq = (a, b) => a.Seq.CompareTo(b.Seq);
        private readonly System.Diagnostics.Stopwatch _watch = new System.Diagnostics.Stopwatch();

        public CombatSite(string siteId, in CombatConfig config)
        {
            SiteId = siteId;
            Kernel = new CombatKernel(config, 64);
            ApplyEmgSubForms(Kernel); // EMG1-TRIG-01：子形态参数按 fg.TbSubPayload 写进内核
            ApplyEntityProfiles(Kernel); // EMG1-ENT-01：实体档案按 fg.TbEntityProfile 写进内核
            ApplyMatters(Kernel); // EMG2-MAT-01：17 种物质按 fg.TbMatter 写进内核（斑块层开不开看 emg.stage）
            ApplyTraitParams(Kernel); // EMG3-CHS-01：底盘特性参数按 fg.TbChassisTrait 的 emg.trait.* 写进内核（哪台车用哪条特性见 ApplyChassisTrait）
            ApplyRules(Kernel); // EMG2-RULE-01：通道规则 fg.TbChannelRule 编成内核规则（≤ 256）
            ApplyPhaseRules(Kernel); // EMG2-PHS-01：相态规则 fg.TbPhaseRule（7 个累积量的阈值 / 衰减 / 免疫窗 / 抗性列）
            ApplyFieldRules(Kernel); // EMG2-FLD-01：场 × 载体规则 fg.TbFieldCarrierRule（20 行）
            _emgEntity = config.EmgEntity != 0;
            ConfigureReactions();
            Sync = new CombatTransformSync(16);
            MaxEventsPerStep = Math.Max(1, config.MaxGameplayEventsPerStep);
            _unitHeight = Tuning("combat.render.unit_height", 0.6f);
        }

        private readonly float _unitHeight;

        /// <summary>FG2-FW-03：把具名标签反应规则（fg.TbReaction，按 priority）与状态位效果（fg.TbStatusTag）登记进内核。
        /// 规则是内容：建地点时登记一次；表重载（<see cref="NamedReactionCatalog.Revision"/> 变了）后由 <see cref="Step"/> 自动重新登记（计数按反应的稳定键保留）；读档沿用。</summary>
        public void ConfigureReactions()
        {
            if (IsDisposed)
            {
                return;
            }
            ApplyReactionTables(Kernel);
            ReactionRevision = NamedReactionCatalog.Revision;
            // FG2-FW-04：规则下标变了（纪元 +1）→ 当场重取反馈基线，下一步起的反应照常进日志 / 归因（不把第一步吞成基线）。
            ReactionFeedback.Prime(Kernel, FeedCursor);
        }

        /// <summary>
        /// 具名标签反应表、整片反应残留与状态位（<see cref="ConfigureReactions"/> 的内核部分；自检的独立内核同一入口）。
        /// FG10-FAC-01：澄净专属语法认的状态位（酸蚀免疫 / 湿润冲淡酸液 / 油迹 / 燃烧引爆与解冻）；EMG2-MAT-02 冻结位 → 液氮迁入斑块 mat.cryo；
        /// EMG2-PHS-01 电击位 → 读旧档时免疫位映射电抗覆盖；EMG2-REACT-01 燃烧 / 电击位也是单位层沾染行（C01～C03）的“标签式”受热 / 通电。
        /// </summary>
        public static void ApplyReactionTables(CombatKernel k)
        {
            k.SetReactionRules(NamedReactionCatalog.BuildKernelRules());
            ApplyLegacyResidue(k); // EMG2-REACT-01：爆燃撤出旧表后，液洼 / 油迹 / 爬行者整片反应的残留参数
            k.SetStatusFx(NamedReactionCatalog.BuildStatusFx());
            k.SetClarityBits(NamedReactionCatalog.BitOf("Acid"), NamedReactionCatalog.BitOf("Wet"), NamedReactionCatalog.BitOf("Oil"), NamedReactionCatalog.BitOf("Fire"),
                NamedReactionCatalog.BitOf("Frozen"), NamedReactionCatalog.BitOf("Shock"));
        }

        /// <summary>自检 / 独立内核：与地点构造同一套内容登记（子形态、实体档案、物质、通道规则、相态规则，再加 <see cref="ApplyReactionTables"/>）。</summary>
        public static void ApplyContent(CombatKernel k)
        {
            ApplyEmgSubForms(k);
            ApplyEntityProfiles(k);
            ApplyMatters(k);
            ApplyRules(k);
            ApplyPhaseRules(k);
            ApplyFieldRules(k);
            ApplyReactionTables(k);
            ApplyTraitParams(k); // EMG3-CHS-01
        }

        /// <summary>EMG2-REACT-01：把 <see cref="NamedReactionCatalog.LegacyResidueRow"/>（液洼 / 油迹 / 爬行者整片反应的残留参数，爆燃撤出旧表后从这一行取）写进内核；
        /// 没有这一行时写 0（不参与）。热更层只经 Campaign/Combat 碰内核（FG14 §5 硬约束 3）。</summary>
        public static void ApplyLegacyResidue(CombatKernel k)
        {
            var row = NamedReactionCatalog.LegacyResidueRow();
            uint a = row == null ? 0u : NamedReactionCatalog.BitOf(row.TagA), b = row == null ? 0u : NamedReactionCatalog.BitOf(row.TagB);
            k.SetLegacyResidue(a != 0u && b != 0u ? a | b : 0u, row == null ? 0u : NamedReactionCatalog.BitOf(row.Residue), row == null ? 0f : Math.Max(0f, row.ResidueSeconds),
                row == null ? 0f : Math.Max(0f, row.ResidueRadius), row == null ? 0 : NamedReactionCatalog.StableKey(row.Id));
        }

        /// <summary>
        /// EMG2-REACT-01：一条具名反应在内核里的累计次数 = 旧标签反应表（kind = tag）按表下标的次数 + 按稳定键的涌现可靠计数。
        /// 已端口化的（rule）只有后者；还在旧表的也可能已有相态 / 通道行按同一稳定键结算（如热震：EMG2-PHS-01 的 P02 冻结 × 注热先解冻结算，旧行留给 EMG2-REACT-02 撤），
        /// 同一次冻结只会走其中一轨，两项相加不重计。O(表行数)。
        /// </summary>
        public static int ReactionCountOf(CombatKernel k, string reactionId)
        {
            if (k == null || string.IsNullOrEmpty(reactionId))
            {
                return 0;
            }
            int legacy = 0;
            var tags = NamedReactionCatalog.TagRules;
            for (int i = 0; i < tags.Count; i++)
            {
                if (tags[i].Id == reactionId)
                {
                    legacy = k.ReactionCountOf(i);
                    break;
                }
            }
            return legacy + k.EmgRuleCountOfKey(NamedReactionCatalog.StableKey(reactionId));
        }

        /// <summary>最近一次登记时反应表的版本号（与 <see cref="NamedReactionCatalog.Revision"/> 不同 = 表重载过，下一步重新登记）。</summary>
        public int ReactionRevision { get; private set; }

        private bool _statusTagHookRaised;

        /// <summary>FG2-FW-03：最近一次具名标签反应（自检 / 冒烟读）：反应 ID、是否报出了名字、累计处理的次数（提示事件，超上限会丢）。</summary>
        public string LastTagReactionId { get; private set; }
        public bool LastTagReactionNamed { get; private set; }
        public int TagReactionCuesHandled { get; private set; }

        public bool IsDisposed => Kernel == null || Kernel.IsDisposed;

        /// <summary>B22：原型单位（突袭者 / 炮塔）的画面是占位（按阵营着色的圆片 + 血量环，弹体是发光短线）。
        /// 第一次有原型单位生成到本地点时，在调试层标记一次（文本键 combat.placeholder；正式模型随 FG6 替换）。</summary>
        public bool PlaceholderMarked { get; private set; }

        public void MarkPlaceholderVisuals()
        {
            if (PlaceholderMarked)
            {
                return;
            }
            PlaceholderMarked = true;
            Log.Info($"[CombatSite] {SiteId}：{GameText.Get("combat.placeholder")}");
        }

        public void Dispose()
        {
            StatusTagHover.Leave(this);
            UI.Kit.CausalChainOverlay.CloseFor(this);
            Renderer?.Dispose();
            Renderer = null;
            Sync?.Dispose();
            Sync = null;
            Kernel?.Dispose();
            Kernel = null;
            _machineUnit.Clear();
            _selfDefenseLogged.Clear(); // EMGR-CMD-01
            _unitMachine.Clear();
            _departedUnitMachine.Clear();
            _enemyUnit.Clear();
            _unitEnemy.Clear();
            MarkMirrorsDirty();
            _mirrorBase.Clear(); // FG11-FAC-01：读档后复制前武器按敌人行重编（MirrorCopy）
            _markerByUnit.Clear();
            _enemyIndex.Clear();
            _enemyIndexArray = null;
            _unitLabels.Clear();
            ClearTurretMaps();
            ClearDefenseMaps();
            ClearDroneMaps();
            EventObserver = null;
        }

        // ─────────────────────────────── 配置 ───────────────────────────────

        public static CombatConfig ConfigFromTuning()
        {
            CombatConfig c = CombatConfig.Default;
            c.GridCell = Tuning("combat.grid_cell_m", c.GridCell);
            c.MaxGameplayEventsPerStep = (int)Math.Round(Tuning("combat.events.gameplay_per_step", c.MaxGameplayEventsPerStep));
            c.MaxCueEventsPerStep = (int)Math.Round(Tuning("combat.events.cues_per_step", c.MaxCueEventsPerStep));
            c.ProjectileCapacity = (int)Math.Round(Tuning("combat.projectile_capacity", c.ProjectileCapacity));
            c.CompactRatio = Tuning("combat.compact_ratio", c.CompactRatio);
            // FG2-FW-02：读法生成的区域 / 回波 / 无人机容量与节拍（fg.TbHomeTuning reading.*）。
            c.ZoneCapacity = (int)Math.Round(Tuning("reading.capacity.zones", CombatConst.DefaultZoneCapacity));
            // FG6-DEF-02 复审修复：陷阱场地自己的上限（与读法区域分开计数，互不挤占）。
            c.FieldZoneCapacity = (int)Math.Round(Tuning("trap.capacity.fields", CombatConst.DefaultFieldZoneCapacity));
            c.EchoCapacity = (int)Math.Round(Tuning("reading.capacity.echoes", CombatConst.DefaultEchoCapacity));
            c.DroneCapacity = (int)Math.Round(Tuning("reading.capacity.drones", CombatConst.DefaultDroneCapacity));
            c.DroneSpeed = Tuning("reading.drone.speed", 9f);
            c.DroneReach = Tuning("reading.drone.reach", 1.2f);
            c.StatusTick = Tuning("reading.tick.status", 0.5f);
            c.ZoneTick = Tuning("reading.tick.zone", 0.5f);
            c.ZoneStatusSeconds = Tuning("reading.zone.status_seconds", 2f);
            c.WeaveMargin = Tuning("reading.weave.margin", 0.6f);
            // FG2-FW-03：状态标签叠层上限（fg.TbHomeTuning status.stack_cap）。
            c.StatusStackCap = (int)Math.Round(Tuning("status.stack_cap", 3f));
            // FG2-E2E-01（FG-GAP-043）：引信弹迹 / 炮口装定闪光停留的游戏秒。
            c.FuseTraceSeconds = Math.Max(0f, Tuning("combat.fuse_trace_seconds", c.FuseTraceSeconds));
            // FG6-DEF-01（FGR-DEF-002）：有转速的炮塔对准到这个夹角以内才开火。
            c.TurretAimToleranceDeg = Math.Max(0.5f, Tuning("turret.aim_tolerance_deg", 6f));
            // FG6-LOG-10（FGR-LOG-046）：管线泄漏的液洼整片反应（燃油遇火成燃烧区）后至少烧多少游戏秒。
            c.LeakReactSeconds = Math.Max(0f, Tuning("logistics.leak.react_seconds", 12f));
            // FG10-FAC-01：受寒与冻结（液氮“先减速再冻结”）、喷淋池 + 油迹的共用上限（fg.TbHomeTuning clarity.*）。
            c.PoolZoneCapacity = (int)Math.Round(Tuning("clarity.pool.cap", CombatConst.DefaultPoolZoneCapacity));
            // EMG1-BUS-01（FG19 第 18 节 emg.*）：战斗事件总线每步处理条数、扇出上限、每宿主同一事件码上限（2 比特计数，钳到 1～3）、冷却完成比例。
            // 容量 emg.bus.capacity 是内核常量 EmgConst.BusCapacity（快照读档按它防坏值），表里的值由 FgEmgBusSelfCheck 核对一致。
            c.EmgBusPerStep = Math.Max(1, (int)Math.Round(Tuning("emg.bus.per_step", EmgConst.DefaultBusPerStep)));
            c.EmgMaxFanout = Math.Max(1, (int)Math.Round(Tuning("emg.bus.max_fanout", EmgConst.DefaultMaxFanout)));
            c.EmgMaxPerHost = Mathf.Clamp((int)Math.Round(Tuning("emg.trig.max_per_host", EmgConst.DefaultMaxPerHost)), 1, EmgConst.DefaultMaxPerHost);
            c.EmgAnchorMax = Mathf.Clamp((int)Math.Round(Tuning("emg.fuse.anchor_max", 4f)), 1, 16); // EMG3-FUSE-01（ADR ②）
            c.EmgCoolRatio = Mathf.Clamp(Tuning("emg.heat.cool_ratio", EmgConst.DefaultCoolRatio), 0.01f, 1f);
            (c.EmgFinWetMul, c.EmgFinWetMatters) = Emergence.EmgCatalog.HeatSinkWet(); // EMG3-FW-01：散热件泡在冷却液 / 水里的倍率（按声明）
            // EMG1-TRIG-01（FG19 FGR-EMG-034）：子载荷伤害比例、每次触发份数上限、同链同时存活上限；排放动词码（阶段 1 映射到读法驻留区）。
            c.EmgSubDmgRatio = Mathf.Max(0f, Tuning("emg.sub.dmg_ratio", EmgConst.DefaultSubDmgRatio));
            c.EmgMaxChildren = Math.Max(1, (int)Math.Round(Tuning("emg.trig.max_children", EmgConst.DefaultMaxChildren)));
            c.EmgMaxPayloads = Math.Max(1, (int)Math.Round(Tuning("emg.tree.max_payloads", EmgConst.DefaultMaxPayloads)));
            c.EmgVerbEmit = Emergence.EmgCatalog.VerbCode("emit");
            // EMG1-GRM-01：掩体规则（力场脉冲 / 布区投放受障碍、残骸阻挡，曲射 / 贯穿越过）；EMG4-CLEAN-01：emg.stage 只保留 4，恒开（旧轨分支已删）。
            c.EmgCover = 1;
            // EMG1-FLASH-01（FG19 FGR-EMG-036）：每台母机的刷写带宽、刷写距离、超出后每再远多少米失效末尾 1 条。
            c.EmgFlashBandwidth = Math.Max(1, (int)Math.Round(Tuning("emg.flash.bandwidth", EmgConst.DefaultFlashBandwidth)));
            // EMG4-HIJ-01（FGR-EMG-163）：劫持时长 / 重启耐久 / 同时台数 / 精英与首领入侵抗性下限（1 = 不可劫持，FG19 第 14 节 #8 推荐默认）
            c.EmgHijackSeconds = Tuning("emg.hijack.seconds", EmgHijackConst.DefaultSeconds);
            c.EmgHijackHpRatio = Tuning("emg.hijack.hp_ratio", EmgHijackConst.DefaultHpRatio);
            c.EmgHijackMax = Math.Max(1, (int)Math.Round(Tuning("emg.hijack.max", EmgHijackConst.DefaultMax)));
            c.EmgHijackEliteResist = Tuning("emg.hijack.elite_resist", 1f);
            c.EmgSeizeRecoverRatio = Tuning("emg.seize.recover_ratio", EmgHijackConst.DefaultRecoverRatio); // EMG4-HIJ-02
            // FG13-END-05（FGR-EMG-161）：护盾节点（端口闸门）的削减口径
            c.FlGateAccScale = Tuning("flagship.gate.acc_scale", CombatFleetConst.DefaultGateAccScale);
            c.FlGateFieldRate = Tuning("flagship.gate.field_rate", CombatFleetConst.DefaultGateFieldRate);
            c.FlGateMatterRate = Tuning("flagship.gate.matter_rate", CombatFleetConst.DefaultGateMatterRate);
            c.FlGatePhaseRate = Tuning("flagship.gate.phase_rate", CombatFleetConst.DefaultGatePhaseRate);
            c.FlGateHitScale = Tuning("flagship.gate.hit_scale", CombatFleetConst.DefaultGateHitScale);
            c.EmgFlashRange = Mathf.Max(0.5f, Tuning("emg.flash.range", EmgConst.DefaultFlashRange));
            c.EmgFlashStep = Mathf.Max(0.1f, Tuning("emg.flash.step", EmgConst.DefaultFlashStep));
            // EMG3-META-01（FG19 FGR-EMG-040～042）：元程序的复制间隔、循环周期 / 次数 / 锚点、延后秒数 / 链累计上限、每次结算最多执行次数。
            c.EmgMetaGap = Mathf.Max(0.01f, Tuning("emg.meta.repeat_gap", EmgMetaConst.DefaultGap));
            c.EmgMetaMaxExec = Math.Max(1, (int)Math.Round(Tuning("emg.meta.max_exec", EmgMetaConst.DefaultMaxExec)));
            c.EmgMetaLoopPeriod = Mathf.Max(0.05f, Tuning("emg.meta.loop_period", EmgMetaConst.DefaultLoopPeriod));
            c.EmgMetaLoopMax = Math.Max(1, (int)Math.Round(Tuning("emg.meta.loop_max", EmgMetaConst.DefaultLoopMax)));
            c.EmgMetaAnchor = Mathf.Max(0.05f, Tuning("emg.meta.loop_anchor_seconds", EmgMetaConst.DefaultAnchor));
            c.EmgMetaDefer = Mathf.Max(0.01f, Tuning("emg.meta.defer_seconds", EmgMetaConst.DefaultDefer));
            c.EmgMetaDeferMax = Mathf.Max(0f, Tuning("emg.meta.defer_total_max", EmgMetaConst.DefaultDeferMax));
            c.EmgBeatSeconds = Mathf.Max(0.05f, Tuning("emg.tempo.beat", EmgTempoConst.DefaultBeat)); // EMG3-TMP-01（FGR-EMG-170）：全局节拍
            c.EmgRelayRange = Mathf.Max(0.5f, Tuning("emg.relay.range", EmgSquadConst.DefaultRange)); // EMG3-SQD-01（FGR-EMG-132）：中继范围与每秒转发上限
            c.EmgRelayPerSecond = Mathf.Max(1, Mathf.RoundToInt(Tuning("emg.relay.per_second", EmgSquadConst.DefaultPerSecond)));
            // EMG1-ENT-01（FG19 FGR-EMG-110～114）：实体层（残骸 / 破片 / 撞击 / 位移）；EMG4-CLEAN-01：恒开。
            c.EmgEntity = 1;
            c.EmgWreckSeconds = Mathf.Max(1f, Tuning("emg.wreck.seconds", EmgConst.DefaultWreckSeconds));
            c.EmgWreckHpRatio = Mathf.Clamp(Tuning("emg.wreck.hp_ratio", EmgConst.DefaultWreckHpRatio), 0.01f, 1f);
            c.EmgWreckSlow = Mathf.Clamp(Tuning("emg.wreck.slow", EmgConst.DefaultWreckSlow), 0.05f, 1f);
            c.EmgWreckIgniteTemp = Mathf.Max(1f, Tuning("emg.wreck.ignite_temp", EmgConst.DefaultWreckIgniteTemp)); // EMG2-PERSIST-01（FGR-EMG-113 作用 3）
            c.EmgWreckFlammableMin = Mathf.Clamp(Tuning("emg.wreck.flammable_min", EmgConst.DefaultWreckFlammableMin), 0.01f, 1f);
            c.EmgWreckBurnRate = Mathf.Max(0.001f, Tuning("emg.wreck.burn_rate", EmgConst.DefaultWreckBurnRate));
            c.EmgPersistPatchMax = Mathf.Max(1, (int)Math.Round(Tuning("emg.persist.patch_max", 128f))); // EMG2-PERSIST-01（EmgPersist 由 CombatSites.Open 按地点写）
            // EMG4-TER-01（FGR-EMG-152）：熔坑上限 / 半径 / 同一位置合并半径；可熔地面 = fg.TbGridTerrain meltable = 1 的地形码（生成规则标记，任意种子成立）
            c.EmgPitMax = Mathf.Max(1, (int)Math.Round(Tuning("emg.terrain.pit_max", EmgPitConst.DefaultMax)));
            c.EmgPitRadius = Mathf.Max(0.3f, Tuning("emg.terrain.pit_radius", EmgPitConst.DefaultRadius));
            c.EmgPitGather = Mathf.Max(0.5f, Tuning("emg.terrain.pit_gather", EmgPitConst.DefaultGather));
            c.EmgMeltCodes = MeltCodes();
            c.EmgScorchIgnite = Mathf.Max(0f, Tuning("emg.terrain.scorch_ignite", EmgGroundMarkConst.DefaultScorchIgnite)); // EMG4-TER-02（V03）：焦土上点燃阈值下调
            c.EmgReclaimMaxRatio = Mathf.Clamp(Tuning("emg.reclaim.max_ratio", EmgReclaimConst.DefaultMaxRatio), 0f, 1f); // EMG2-RECL-01（FGR-EMG-115）
            c.EmgReclaimHpPerMass = Mathf.Max(0f, Tuning("emg.reclaim.hp_per_mass", EmgReclaimConst.DefaultHpPerMass));
            c.EmgReclaimInterval = Mathf.Max(0.1f, Tuning("emg.reclaim.interval", EmgReclaimConst.DefaultInterval));
            c.EmgWireRopeHalfWidth = Mathf.Max(0.01f, Tuning("emg.wire.rope_half_width", EmgWireConst.RopeHalfWidth));
            c.EmgWireHeatDelta = Mathf.Max(0.01f, Tuning("emg.wire.heat_delta", EmgWireConst.HeatDelta));
            c.EmgImpactVMin = Mathf.Max(0.1f, Tuning("emg.impact.v_min", EmgConst.DefaultImpactVMin));
            c.EmgPushDMin = Mathf.Max(0.01f, Tuning("emg.push.d_min", EmgConst.DefaultPushDMin));
            // EMG2-MAT-01（FG19 FGR-EMG-081～083；FG19B 第 8、10 节）：物质斑块层；EMG4-CLEAN-01：恒开——“像物质的区域”不再按阶段退回旧区域（映射不出 / 斑块层满仍落区域，FGR-EMG-087）。
            c.EmgPatchOn = 1;
            c.EmgPatchCapacity = Mathf.Clamp((int)Math.Round(Tuning("emg.patch.capacity", EmgMatterConst.DefaultCapacity)), 1, EmgMatterConst.DefaultCapacity);
            c.EmgPatchReserve = Mathf.Clamp((int)Math.Round(Tuning("emg.patch.reserve_world", EmgMatterConst.DefaultReserveWorld)), 0, c.EmgPatchCapacity);
            c.EmgPatchPerStep = Math.Max(1, (int)Math.Round(Tuning("emg.patch.per_step", EmgMatterConst.DefaultPerStep)));
            c.EmgPatchSpawnPerStep = Math.Max(1, (int)Math.Round(Tuning("emg.patch.spawn_per_step", EmgMatterConst.DefaultSpawnPerStep)));
            c.EmgPatchNeighbors = Math.Max(1, (int)Math.Round(Tuning("emg.patch.max_neighbors", EmgMatterConst.DefaultMaxNeighbors)));
            c.EmgPatchTick = Mathf.Max(0.05f, Tuning("emg.patch.tick", EmgMatterConst.DefaultTick));
            c.EmgPatchMaxRadius = Mathf.Max(0.5f, Tuning("emg.patch.max_radius", EmgMatterConst.DefaultMaxRadius));
            c.EmgPatchSoftMerge = Mathf.Max(0f, Tuning("emg.patch.soft_merge_radius", EmgMatterConst.DefaultSoftMergeRadius));
            c.EmgGasMinConc = Mathf.Clamp(Tuning("emg.gas.min_conc", EmgMatterConst.DefaultMinConc), 0.01f, 1f);
            c.EmgFriendlyScale = Mathf.Clamp(Tuning("emg.matter.friendly_scale", 1f), 0f, 1f);
            // EMG2-RULE-01（FG19 FGR-EMG-091 / 092、FG19B 第 1.4 / 10 节）：传导与热交换参数
            c.EmgConductTick = Mathf.Max(0.05f, Tuning("emg.conduct.tick", EmgMatterConst.DefaultTick));
            c.EmgConductFalloff = Mathf.Clamp(Tuning("emg.conduct.falloff", EmgRuleConst.DefaultFalloff), 0.05f, 0.99f);
            c.EmgConductHops = Mathf.Clamp((int)Math.Round(Tuning("emg.conduct.max_hops", EmgRuleConst.DefaultMaxHops)), 1, 16);
            c.EmgConductQMin = Mathf.Max(0.001f, Tuning("emg.conduct.q_min", EmgRuleConst.DefaultQMin));
            c.EmgConductVisits = Mathf.Clamp((int)Math.Round(Tuning("emg.conduct.max_visits", EmgRuleConst.DefaultMaxVisits)), 1, 4096);
            c.EmgConductShare = Mathf.Clamp(Tuning("emg.conduct.unit_share", EmgRuleConst.DefaultUnitShare), 0f, 1f);
            c.EmgConductDecay = Mathf.Clamp(Tuning("emg.conduct.patch_decay", EmgRuleConst.DefaultPatchDecay), 0.01f, 1f);
            c.EmgConductBigR = Mathf.Max(1f, Tuning("emg.conduct.big_patch_radius", EmgRuleConst.DefaultBigRadius));
            c.EmgHeatAmbient = Tuning("emg.heat.ambient", EmgRuleConst.DefaultAmbient);
            c.EmgHeatExchange = Mathf.Clamp(Tuning("emg.heat.exchange", EmgRuleConst.DefaultExchange), 0.01f, 1f);
            c.EmgHeatGain = Mathf.Max(0.01f, Tuning("emg.heat.patch_gain", EmgRuleConst.DefaultPatchGain));
            c.EmgHeatCool = Mathf.Max(0f, Tuning("emg.heat.cool_rate", EmgRuleConst.DefaultCoolRate));
            c.EmgHeatUnitScale = Mathf.Max(1f, Tuning("emg.heat.unit_overheat_scale", EmgRuleConst.DefaultUnitOverheatScale));
            c.EmgHeatUnitGain = Mathf.Max(0f, Tuning("emg.heat.unit_gain", EmgRuleConst.DefaultUnitGain));
            c.EmgAvoidMargin = Mathf.Max(0.1f, Tuning("emg.avoid.margin", EmgRuleConst.DefaultAvoidMargin));
            c.EmgWallSlamSeek = Mathf.Max(0.1f, Tuning("emg.field.wallslam_seek", EmgRuleConst.DefaultWallSlamSeek)); // EMG2-REACT-02（DEBT-EMG2RULE01-10）
            c.EmgAvoidWeight = Mathf.Max(0f, Tuning("emg.avoid.weight", EmgRuleConst.DefaultAvoidWeight));
            c.EmgKnockSeconds = Mathf.Max(0.02f, Tuning("emg.push.knock_seconds", EmgConst.DefaultKnockSeconds));
            c.EmgShoveRefMass = Mathf.Max(0.1f, Tuning("emg.push.ref_mass", EmgConst.DefaultShoveRefMass));
            // EMG1-CHAIN-01（FGR-EMG-084 阶段 1 计数路径）：连锁“只跳已标记”确实跳到已标记目标时记在哪个图鉴条目上（按稳定键；内核不认内容 ID）。
            c.EmgMarkTagKey = NamedReactionCatalog.StableKey(MechanicalReactionCatalog.ReactionMarkJumpId);
            // EMG4-CODEX-01（FGR-EMG-194）：一次根出手结算多少次交互记“极限”（链深达 3 另算）。
            c.EmgExtremeCount = Math.Max(1, (int)Math.Round(Tuning("emg.codex.extreme_count", EmgConst.DefaultExtremeCount)));
            // EMG1-FW-01（FGR-EMG-233）：爆炸反应装甲块数机制（EMG4-CLEAN-01：旧轨“块数 0 = 反伤不限次数”删掉）。
            c.EmgEraBlocks = (byte)Mathf.Clamp((int)Math.Round(Tuning("emg.era.blocks", 12f)) & ~1, 2, 16);
            c.EmgEraRefill = Mathf.Max(0.1f, Tuning("emg.era.refill_seconds", 3f));
            return c;
        }

        /// <summary>FG15-SYS-02（DEBT-EMG2MAT01-05，FGR-EMG-202 / ADR-EMG-001 ⑬）：地点在世界级分摊里的角色。</summary>
        public const int EmgRoleHome = 0, EmgRoleExpedition = 1, EmgRoleMinor = 2;

        /// <summary>
        /// 按 ADR-EMG-001 ⑬ 分摊表给已载入地点下发斑块容量与每步总线额度：家园 emg.patch.site_home / emg.bus.site_home，远征地点 emg.patch.capacity / emg.bus.per_step，
        /// 室内场地 emg.patch.site_minor / emg.bus.site_minor；合计超过世界级总上限（emg.patch.world_capacity / emg.bus.world_per_step）时按 <paramref name="sites"/> 的顺序
        /// （家园 → 远征地点 → 室内，调用方排好）扣减后者，最少各留 1。只在地点载入 / 卸载时调（O(地点数)），各地点额度未用完不转让（确定性）。
        /// </summary>
        public static void ApplyEmgWorldBudgets(IReadOnlyList<CombatSite> sites, IReadOnlyList<int> roles)
        {
            int patchLeft = Math.Max(0, (int)Math.Round(Tuning("emg.patch.world_capacity", 2048f)));
            int busLeft = Math.Max(0, (int)Math.Round(Tuning("emg.bus.world_per_step", 768f)));
            int reserve = (int)Math.Round(Tuning("emg.patch.reserve_world", EmgMatterConst.DefaultReserveWorld));
            for (int i = 0; i < sites.Count; i++)
            {
                int role = roles[i];
                int wantPatch = (int)Math.Round(role == EmgRoleHome ? Tuning("emg.patch.site_home", 512f) : role == EmgRoleExpedition ? Tuning("emg.patch.capacity", EmgMatterConst.DefaultCapacity) : Tuning("emg.patch.site_minor", 256f));
                int wantBus = (int)Math.Round(role == EmgRoleHome ? Tuning("emg.bus.site_home", 128f) : role == EmgRoleExpedition ? Tuning("emg.bus.per_step", EmgConst.DefaultBusPerStep) : Tuning("emg.bus.site_minor", 64f));
                int patch = Math.Max(1, Math.Min(wantPatch, patchLeft));
                int bus = Math.Max(1, Math.Min(wantBus, busLeft));
                patchLeft = Math.Max(0, patchLeft - patch);
                busLeft = Math.Max(0, busLeft - bus);
                sites[i].Kernel.SetEmgBudget(patch, reserve, bus);
            }
        }

        public static float Tuning(string id, float fallback)
        {
            if (GridContent.TryGetTuning(id, out float v))
            {
                return v;
            }
            Log.Error($"[CombatSite] fg.TbHomeTuning 缺少 {id}，暂用规格初值 {fallback}（改 tools/cell_tables/fgdata_combat.py 后重新生成）。");
            return fallback;
        }

        // ─────────────────────────────── 机器 ───────────────────────────────

        /// <summary>把一台机器放进本地点的内核（出生 / 进场 / 读档重建）。已在内核里时返回原句柄。</summary>
        public HomeValleyMachineMarker SpawnMachine(CampaignState state, MachineRecord rec, Vector2 position, bool autoEngage)
        {
            if (rec == null || IsDisposed)
            {
                return null;
            }
            if (_machineUnit.TryGetValue(rec.LogicId, out int existing) && _markerByUnit.TryGetValue(existing, out HomeValleyMachineMarker m))
            {
                return m;
            }
            MachineWeaponInfo info = ResolveMachineWeapon(state, rec.LogicId);
            CombatUnitFlags flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable | CombatUnitFlags.ExternalHealth | CombatUnitFlags.WeaponEnabled;
            if (rec.IsWeaponOverheated)
            {
                flags |= CombatUnitFlags.Overheated;
            }
            if (HasHeatSink(state, rec.LogicId))
            {
                flags |= CombatUnitFlags.HeatSink;
            }
            if (rec.IsInFactory)
            {
                flags |= CombatUnitFlags.EngageHold;
            }
            if (info.ReactionGated)
            {
                flags |= CombatUnitFlags.ReactionGated;
            }
            if (info.RawGated)
            {
                flags |= CombatUnitFlags.RawGated;
            }
            if (!rec.IsAlive)
            {
                flags &= ~(CombatUnitFlags.Alive | CombatUnitFlags.Targetable);
            }
            // EMG4-LOOT-01（FGR-FAC-009）：阵营标志组件 / 结构模块的专属行为给内核参数——与敌方同一套潜伏 / 正面装甲 / 架炮驻锄结算（改造时 RefreshMachineWeapon 同一个函数重算）
            int flagProfile = FlagBehaviorProfile(info.PrimaryId, info.StructureId);
            FlagFrontalArmor(info.StructureId, out float frontal, out float frontalHalf);
            int unit = Kernel.Spawn(new CombatSpawn
            {
                ExtKey = rec.LogicId,
                Kind = CombatUnitKind.Machine,
                Faction = CombatFaction.Player,
                Behavior = autoEngage ? CombatBehavior.AutoEngage : CombatBehavior.Commanded,
                Flags = flags,
                Position = new double2(position.x, position.y),
                Home = new double2(position.x, position.y),
                Radius = Content.ChassisCatalog.GetSimRadius(rec.ChassisId),
                Speed = Math.Max(0f, Content.ChassisCatalog.GetCombatSpeed(rec.ChassisId)),
                Health = rec.Health,
                MaxHealth = rec.MaxHealth,
                NavClass = Content.ChassisCatalog.GetNavClass(rec.ChassisId),
                Weapon = info.WeaponIndex,
                BehaviorProfile = flagProfile,
                ArmorFraction = frontal,
                ArmorHalfAngleDeg = frontalHalf,
                ArmorFacing = frontal > 0f ? new float2(0f, 1f) : default, // 修复轮 1（P2）：没装裙板的机器保持内核默认朝向（反应装甲选块 / 破片方向与旧版逐字一致）
                Priority = 1,
                Heat = rec.WeaponHeat,
                AimReadyAt = rec.CannonAimReadyAtPlaySeconds,
                NextFireAt = rec.NextCannonActionAtPlaySeconds,
            });
            AssignProfile(unit, Emergence.EmgEntityProfiles.ForChassis(rec.ChassisId), info.MassBonus); // EMG1-ENT-01：机器质量按底盘；EMG1-FW-01：× (1 + 部件加成)
            ApplyDash(unit, info.UtilityId);
            ApplyRelay(unit, info.StructureId);
            return AttachMachine(rec, unit);
        }

        private HomeValleyMachineMarker AttachMachine(MachineRecord rec, int unit)
        {
            _machineUnit[rec.LogicId] = unit;
            _unitMachine[unit] = rec.LogicId;
            ApplyChassisTrait(unit, rec.ChassisId);
            Kernel.SetUnitNavClass(unit, Content.ChassisCatalog.GetNavClass(rec.ChassisId));
            Kernel.SetHazardAvoid(unit, !rec.NoHazardAvoid); // DEBT-EMG2RULE01-04：名册教义开关随机器进任何地点（读档复挂同样按记录）
            var marker = new HomeValleyMachineMarker(rec.LogicId, rec.ChassisId, this, unit);
            _markerByUnit[unit] = marker;
            return marker;
        }

        /// <summary>从内核移除一台机器（离开本地点 / 被派遣 / 卸载）。<paramref name="export"/> 时先把位置、热量、冷却写回记录。</summary>
        public void RemoveMachine(int logicId, bool export)
        {
            if (!_machineUnit.TryGetValue(logicId, out int unit))
            {
                return;
            }
            if (export)
            {
                ExportMachine(logicId, includePosition: true);
            }
            ReleaseSeizeBeforeLeave(unit); // FG12-EVT-03 修复轮 1：夺控 / 瘫痪中的机器离开本地点先归还结算，不随离场丢掉记录
            Sync?.Unbind(unit);
            Kernel?.Despawn(unit);
            _machineUnit.Remove(logicId);
            _selfDefenseLogged.Remove(logicId); // EMGR-CMD-01：机器离开本地点不留残记
            _unitMachine.Remove(unit);
            _departedUnitMachine[unit] = logicId; // EMGR-GL-01：它留下的斑块之后造成的伤害仍分给它
            if (_departedUnitMachine.Count >= _departedPruneAt)
            {
                PruneDepartedCredits(); // FG15-SYS-01：长驻地点反复进出时表不无限长
            }
            _markerByUnit.Remove(unit);
            _machineWeapons.Remove(logicId);
        }

        /// <summary>把内核里的实时状态写回机器记录（位置、武器热量与冷却；血量真相本来就在记录里）。</summary>
        public void ExportMachine(int logicId, bool includePosition)
        {
            if (!_machineUnit.TryGetValue(logicId, out int unit) || !MachineRegistry.TryGetRecord(logicId, out MachineRecord rec)
                || !Kernel.TryGetUnit(unit, out CombatUnitView v))
            {
                return;
            }
            if (includePosition && rec.IsAlive)
            {
                rec.WorldPosition = new Vector2((float)v.Position.x, (float)v.Position.y);
            }
            rec.WeaponHeat = v.Heat;
            rec.IsWeaponOverheated = (v.Flags & CombatUnitFlags.Overheated) != 0;
            rec.CannonAimReadyAtPlaySeconds = (float)v.AimReadyAt;
            rec.NextCannonActionAtPlaySeconds = (float)v.NextFireAt;
        }

        public bool TryGetMachineUnit(int logicId, out int unitId) => _machineUnit.TryGetValue(logicId, out unitId);

        /// <summary>
        /// EMG4-LOOT-01 修复轮 1（FGR-FAC-009“规则与敌方版本一致”，承接 FG-GAP-150）：标志组件 / 结构模块带来的内核行为参数行（没有 = −1）。
        /// 结构模块按声明（端口 × 角色）读：读 chs.moving condition 的幅度 = 静止多少秒潜伏、参数 2 = 现形预警秒（吸波伪装罩）；
        /// 主组件按作战组件表 behaviorOf 指向的敌人行读两组参数（同一套内核结算、同一组数）：架炮驻锄 / 高抛近距盲区（驻锄曲射炮 ← 铸造步进炮）、
        /// 枢轴喷灌（环形喷淋架 ← 沉淀巨罐）；敌人行的移动 / 巡逻 / 血量等列不读。只在出生 / 装配变化时调用，O(1)。
        /// </summary>
        public int FlagBehaviorProfile(string primaryId, string structureId)
        {
            var p = new CombatBehaviorProfile();
            bool any = false;
            if (Emergence.EmgCatalog.PartDeclAmount(structureId, "chs.moving", Emergence.EmgDirs.Read, Emergence.EmgRole.Condition, out float lurk, out float reveal) && lurk > 0f)
            {
                p.LurkSeconds = lurk;
                p.RevealSeconds = Mathf.Max(0.8f, reveal);
                any = true;
            }
            // FG11-FAC-01（承接 FG-GAP-150 超频部分）：结构模块读 chs.moving condition（幅度 = 冲刺速度倍率、参数 2 = 每秒积热）与 prop.heat sense（幅度 = 满热停机秒、参数 2 = 停机受伤 +比例）
            // = 冲刺—过热—停机（全开散热鳍冠），与超频猎犬同一套内核结算。按端口 × 角色读，不认部件 ID；吸波伪装罩的 chs.moving 是潜伏（幅度 = 静止秒），没有 prop.heat sense，不会误判。
            if (Emergence.EmgCatalog.PartDeclAmount(structureId, "prop.heat", Emergence.EmgDirs.Read, Emergence.EmgRole.Sense, out float shutdown, out float vuln) && shutdown > 0f
                && Emergence.EmgCatalog.PartDeclAmount(structureId, "chs.moving", Emergence.EmgDirs.Read, Emergence.EmgRole.Condition, out float dash, out float heatRate) && heatRate > 0f)
            {
                p.OcDashSpeed = Mathf.Max(1f, dash);
                p.OcDashHeat = heatRate;
                p.OcCool = heatRate * 1.25f;
                p.OcShutdown = Mathf.Max(0.8f, shutdown);
                p.OcVuln = Mathf.Max(0f, vuln);
                p.LurkSeconds = 0f; // chs.moving 在这里表达冲刺，不是潜伏
                p.RevealSeconds = 0f;
                any = true;
            }
            if (!string.IsNullOrEmpty(primaryId) && Content.CarrierReadings.TryGetComponent(primaryId, out GameConfig.fg.CombatComponent comp)
                && !string.IsNullOrEmpty(comp.BehaviorOf) && comp.BehaviorOf != "none" && Content.EnemyDefs.TryGet(comp.BehaviorOf, out GameConfig.fg.MechEnemy row))
            {
                if (row.DeploySeconds > 0f || row.MinRange > 0f)
                {
                    p.DeploySeconds = row.DeploySeconds;
                    p.MinRange = row.MinRange;
                    any = true;
                }
                if (row.Behavior == Content.EnemyDefs.BehaviorPivot || row.Behavior == Content.EnemyDefs.BehaviorRingSpray)
                {
                    var e = new CombatBehaviorProfile();
                    EnemyClarityParams.Apply(row, ref e, 1f, false);
                    p.PivotRadius = e.PivotRadius;
                    p.PivotWidth = e.PivotWidth;
                    p.PivotSpeed = e.PivotSpeed;
                    p.PivotWarn = e.PivotWarn;
                    p.PivotDps = e.PivotDps;
                    p.SprayStatus = e.SprayStatus;
                    p.SprayStatusSeconds = e.SprayStatusSeconds;
                    if (Emergence.EmgCatalog.PartWriteAmount("mat.water", Emergence.EmgRole.Emit, primaryId) > 0f
                        && Content.CarrierReadings.TryGetTagEffect("Wet", out uint wetBit, out _, out _))
                    {
                        p.SprayStatus = wetBit;
                    }
                    any = e.PivotRadius > 0f || any;
                }
                if (row.OcRampHeat > 0f)
                {
                    EnemyOverclockParams.ApplyRamp(row, ref p); // FG11-FAC-01：蓄热连射枪 ← 过热炮台（每发积热 / 满热射速 / 排气 / 弱点，同一组数）
                    any = true;
                }
            }
            return any && Kernel != null ? ProfileIndex(p) : -1;
        }

        /// <summary>EMG4-LOOT-01：结构模块的正面装甲（读 evt.hurt trigger 的幅度 = 正面减伤比例、参数 2 = 正面锥半角度；装甲裙板）。没有 = 0。</summary>
        public static void FlagFrontalArmor(string structureId, out float fraction, out float halfAngleDeg)
        {
            Emergence.EmgCatalog.PartDeclAmount(structureId, "evt.hurt", Emergence.EmgDirs.Read, Emergence.EmgRole.Trigger, out float f, out float half);
            fraction = Mathf.Clamp(f, 0f, 0.95f);
            halfAngleDeg = fraction > 0f ? Mathf.Max(0f, half) : 0f;
        }

        /// <summary>EMG4-LOOT-01 修复轮 1：炮塔的标志组件行为（环形喷淋架只能装固定底盘）——建成 / 换主组件后由 TurretService 调用。</summary>
        public void ApplyTurretFlagBehavior(int serial, string primaryId)
        {
            if (Kernel != null && _turretUnit.TryGetValue(serial, out int unit))
            {
                Kernel.SetBehaviorProfile(unit, FlagBehaviorProfile(primaryId, null));
            }
        }

        /// <summary>这个内核单位是不是己方（查不到单位时按“是不是机器”判）。桥接层外的系统用它，不直接碰内核（FG14 §5 硬约束 3）。</summary>
        public bool IsPlayerUnit(int unitId) => Kernel != null && Kernel.TryGetUnit(unitId, out CombatUnitView v) ? v.Faction == CombatFaction.Player : TryGetMachineOfUnit(unitId, out _);

        /// <summary>
        /// EMG1-BUS-01（FGR-EMG-066）：热更层来源的战斗事件（接入 / 断开 / 拾取 / 夺控 / 归还）在两步之间注入本地点内核（内核一步是同步执行完的，这里调用时不在步内）。
        /// O(1)；按需：机器的程序不读这个事件码时不入队。机器不在本地点返回 NoUnit。
        /// </summary>
        public EmgInjectResult InjectEmgMachineEvent(int logicId, EmgEventKind kind, ushort code, int otherUnit = 0)
        {
            if (IsDisposed || !_machineUnit.TryGetValue(logicId, out int unitId))
            {
                return EmgInjectResult.NoUnit;
            }
            return Kernel.InjectEmgUnitEvent(kind, unitId, code, otherUnit);
        }

        /// <summary>EMG1-BUS-01：战斗事件总线的调试计数（调试层：链深截断 / 扇出截断 / 合并 / 顺延……）。</summary>
        public EmgBusStats EmgBusStats => IsDisposed ? default : Kernel.EmgBusStats;

        private long _emgDepthCutSeen, _emgFanoutCutSeen, _emgLostSeen;
        private bool _emgMatterHookRaised;
        private int _matterBornSeen = -1;
        private int _matterEntersSeen = -1;

        /// <summary>FG15-UX-02（DEBT-EMG2MAT01-07）：斑块生成 / 单位踏进斑块的音效钩子。只比较内核两个计数的增量（O(1)）；
        /// 只在镜头所在地点出声（后台地点照常结算、不出声）。计数变小（读档 / 重建内核）时以新值为起点。</summary>
        private void RaiseMatterCues(bool observed)
        {
            EmgScalars s = Kernel.PatchStats;
            if (_matterBornSeen >= 0 && s.PatchesBorn > _matterBornSeen && observed)
            {
                FeedbackCues.Raise(FeedbackCueId.MatterSpawn);
            }
            if (_matterEntersSeen >= 0 && s.MatterEnters > _matterEntersSeen && observed)
            {
                FeedbackCues.Raise(FeedbackCueId.MatterEnter);
            }
            _matterBornSeen = s.PatchesBorn;
            _matterEntersSeen = s.MatterEnters;
        }

        /// <summary>自检用：按给定的“是否被观察”跑一次斑块音效钩子（正式路径在 ProcessEvents 里按 WorldView.IsObserved 调）。</summary>
        public void DebugRaiseMatterCues(bool observed) => RaiseMatterCues(observed);

        /// <summary>自检用：斑块音效钩子的已见计数。</summary>
        public (int Born, int Enters) DebugMatterCueSeen => (_matterBornSeen, _matterEntersSeen);
        private bool _emgRelayHookRaised;

        /// <summary>调试层：链深截断、扇出截断第一次出现时各记一行（之后计数照常累加、可随时读 <see cref="EmgBusDebugLine"/>）；队列满仍无处合并（丢失）每次出现都报警。O(1) / 步。</summary>
        private void WatchEmgBus()
        {
            EmgBusStats s = Kernel.EmgBusStats;
            if (s.DepthCut > 0 && _emgDepthCutSeen == 0 || s.FanoutCut > 0 && _emgFanoutCutSeen == 0)
            {
                Log.Info(EmgBusDebugLine());
            }
            if (s.Lost > _emgLostSeen)
            {
                Log.Warning($"{EmgBusDebugLine()}（队列到容量仍无同类可合并：设计缺陷，FGR-EMG-221）");
            }
            _emgDepthCutSeen = s.DepthCut;
            _emgFanoutCutSeen = s.FanoutCut;
            _emgLostSeen = s.Lost;
        }

        /// <summary>EMG1-ENT-01：调试层一行——本地点残骸数与可靠计数（生成 / 到期崩解 / 满容量崩解 / 被打掉）、破片与撞击（崩解“计数可见、不静默”；不用文本键：只给开发调试看）。</summary>
        public string EmgWreckDebugLine()
        {
            if (IsDisposed)
            {
                return $"[EmgWreck] {SiteId} 已卸载"; // loc-ignore: 开发者自检 / 诊断文本
            }
            var (born, aged, capped, destroyed) = Kernel.WreckCounts;
            EmgBusStats s = Kernel.EmgBusStats;
            return $"[EmgWreck] {SiteId} 残骸 {Kernel.WreckCount}/{EmgConst.DefaultWreckCapacity} · 生成 {born} · 到期崩解 {aged} · 满容量崩解 {capped} · 被打掉 {destroyed} · " // loc-ignore: 开发者自检 / 诊断文本
                   + $"挡弹 {s.WreckAbsorbs + s.CoverAbsorbed} · 反弹 {s.WreckBounces} · 破片 {s.FragSpawned}（池满未放 {s.FragLost}）· 撞击 {s.Impacts} · 位移 {s.Pushes}"; // loc-ignore: 开发者自检 / 诊断文本
        }

        private int _wreckCappedSeen, _wreckAgedSeen;

        /// <summary>FNV-1a 32 位（存档稳定，不用随进程变化的 string.GetHashCode）。</summary>
        internal static int StableKey(string id)
        {
            unchecked
            {
                uint h = 2166136261;
                foreach (char ch in id ?? string.Empty)
                {
                    h = (h ^ ch) * 16777619;
                }
                return (int)(h == 0 ? 1 : h);
            }
        }

        /// <summary>EMG2-MAT-01（FGR-EMG-082“降级都计数、在调试层可见，不静默”）：调试层一行——本地点斑块数与可靠计数（不用文本键：只给开发调试看）。</summary>
        public string EmgPatchDebugLine()
        {
            if (IsDisposed)
            {
                return $"[EmgPatch] {SiteId} 已卸载"; // loc-ignore: 开发者自检 / 诊断文本
            }
            EmgScalars s = Kernel.PatchStats;
            return $"[EmgPatch] {SiteId} 斑块 {Kernel.PatchCount}/{Kernel.Config.EmgPatchCapacity}（世界源保留 {Kernel.Config.EmgPatchReserve}）· 生成 {s.PatchesBorn} · 合并 {s.PatchesMerged} · 到期 {s.PatchesExpired} · " // loc-ignore: 开发者自检 / 诊断文本
                   + $"软上限并入 {s.PatchSoftMerged} / 提前到期 {s.PatchSoftExpired} · 总上限并入 {s.PatchCapMerged} / 提前到期 {s.PatchCapExpired} · 丢弃 {s.PatchDropped} · 顺延 {s.PatchDeferred} · 残骸成碎屑 {s.WrecksToDebris} · " // loc-ignore: 开发者自检 / 诊断文本
                   + $"区域 {Kernel.ZoneCount - Kernel.LegacyPatchCount}/{Kernel.Config.ZoneCapacity}（迁入斑块 {Kernel.LegacyPatchCount}）· 读法被拒 {Kernel.Counters.ReadingRefused} · 斑块满落区域 {s.LegacyKeptZone} · 喷淋池 / 油迹被拒 {s.PoolRefused} · 线索登记挤掉 {s.ClueHalfEvicted} · 极限计数冲突丢弃 {s.TallyEvicted}"; // EMGR-MAT-01：拒绝可见；EMGR-FUSE-01：线索窗口满可见；EMGR-TALLY-01：极限计数冲突可见 // loc-ignore: 开发者自检 / 诊断文本
        }

        private int _patchDegradeSeen;

        /// <summary>EMG2-RULE-01：本进程发出的“路线穿过危险物质”警告条数（自检）。</summary>
        public static long HazardWarningsPosted { get; private set; }

        /// <summary>FG11-FAC-01（FG-GAP-225）：教义自卫因排放会落在自己路上 / 己方建筑上而不开火、发出的警告条数（自检用）。</summary>
        public static long SelfDefenseHeldWarnings { get; private set; }

        /// <summary>FG11-FAC-01：最近一条“自卫不开火”警告的原因码（1 = 落在自己路上，2 = 落在己方建筑上）。</summary>
        public static byte LastSelfDefenseHeldCode { get; private set; }

        /// <summary>斑块降级（软 / 总上限、丢弃）每次增加时记一行（调试层；O(1) / 步）。</summary>
        private void WatchPatches()
        {
            EmgScalars s = Kernel.PatchStats;
            int degrade = s.PatchSoftMerged + s.PatchSoftExpired + s.PatchCapMerged + s.PatchCapExpired + s.PatchDropped + s.PoolRefused + (int)Kernel.Counters.ReadingRefused + s.ClueHalfEvicted + s.TallyEvicted; // EMGR-MAT-01：区域被拒同样记一行；EMGR-FUSE-01：线索登记挤掉同样记一行；EMGR-TALLY-01：极限计数冲突同样记一行
            if (degrade > _patchDegradeSeen && Kernel.Time >= _patchLogAt)
            {
                Log.Info(EmgPatchDebugLine()); // 调试行要扫斑块表：满载持续降级时每秒最多一行
                _patchDegradeSeen = degrade;
                _patchLogAt = Kernel.Time + 1.0;
            }
            else if (degrade < _patchDegradeSeen)
            {
                _patchDegradeSeen = degrade; // 读档后计数变小
            }
        }

        private double _patchLogAt = double.MinValue;

        /// <summary>EMG2-FLD-01（FG19 第 18 节降级表“活跃场 emg.field.capacity 64：新场不生效，预览与调试层可见”）：调试层一行——活跃场数 / 容量与满额未生效计数（只给开发调试看，不用文本键）。</summary>
        public string EmgFieldDebugLine()
        {
            if (IsDisposed)
            {
                return $"[EmgField] {SiteId} 已卸载"; // loc-ignore: 开发者自检 / 诊断文本
            }
            EmgScalars s = Kernel.EmgScalars;
            return $"[EmgField] {SiteId} 活跃场 {Kernel.FieldCount}/{EmgMatterConst.FieldCapacity} · 生成 {s.FieldsBorn} · 到期 {s.FieldsExpired} · 满额未生效 {s.FieldsCapped} · 推动 {s.FieldPushes}"; // loc-ignore: 开发者自检 / 诊断文本
        }

        private int _fieldCappedSeen;

        /// <summary>场满额（新场不生效）每次增加时记一行（调试层；O(1) / 步，同 WatchWrecks）。</summary>
        private void WatchFields()
        {
            int capped = Kernel.EmgScalars.FieldsCapped;
            if (capped > _fieldCappedSeen)
            {
                Log.Info(EmgFieldDebugLine());
            }
            _fieldCappedSeen = capped;
        }

        /// <summary>EMG4-TER-01：可熔地面的地形码位（fg.TbGridTerrain meltable = 1；码 ≥ 64 的地形不参与）。</summary>
        public static ulong MeltCodes()
        {
            ulong codes = 0ul;
            IReadOnlyList<GameConfig.fg.GridTerrain> rows = GridContent.Terrains;
            for (int i = 0; rows != null && i < rows.Count; i++)
            {
                if (rows[i] != null && rows[i].Meltable == 1 && rows[i].Code >= 0 && rows[i].Code < 64)
                {
                    codes |= 1ul << rows[i].Code;
                }
            }
            return codes;
        }

        private int _pitCappedSeen = -1;

        /// <summary>EMG4-TER-01（卡片负向“熔坑上限满：不生效并提示”）：上限满未生效的计数涨了就发一条信息级通知（位置 = 这次被挡掉的那一处，DEBT-EMG4TER01-04；O(1) / 步）。</summary>
        private void WatchPits()
        {
            int capped = Kernel.PitCounts.Capped;
            if (_pitCappedSeen >= 0 && capped > _pitCappedSeen && Kernel.PitCount > 0)
            {
                double2 at = Kernel.PitLastCappedPos;
                Notifications.NotificationCenter.Post("pit_capped", GameText.Format("emg.pit.capped", Kernel.PitCount), new Vector3((float)at.x, 0f, (float)at.y));
            }
            _pitCappedSeen = capped;
        }

        /// <summary>崩解第一次出现、以及满容量崩解每次增加时记一行（调试层；O(1) / 步）。</summary>
        private void WatchWrecks()
        {
            var (_, aged, capped, _) = Kernel.WreckCounts;
            if (capped > _wreckCappedSeen || (aged > 0 && _wreckAgedSeen == 0))
            {
                Log.Info(EmgWreckDebugLine());
            }
            _wreckCappedSeen = capped;
            _wreckAgedSeen = aged;
        }

        /// <summary>调试层一行：本地点战斗事件总线的处理量与截断计数（不用文本键：只给开发调试看，不进玩家界面）。</summary>
        public string EmgBusDebugLine()
        {
            EmgBusStats s = EmgBusStats;
            return $"[EmgBus] {SiteId} 待处理 {(IsDisposed ? 0 : Kernel.EmgBusPending)} · 入队 {s.Enqueued} · 处理 {s.Processed} · 顺延步 {s.StepsDeferred} · 合并 {s.Merged} · " // loc-ignore: 开发者自检 / 诊断文本
                   + $"链深截断 {s.DepthCut}（链 {s.LastDepthCutChain}）· 扇出截断 {s.FanoutCut}（链 {s.LastFanoutCutChain}）· 每宿主截断 {s.PerHostCut} · 近炸求值 {s.ProxEvals} · 丢失 {s.Lost}"; // loc-ignore: 开发者自检 / 诊断文本
        }

        /// <summary>FG1-SIG-05：这台机器此刻的武器热量与是否过热（内核实时状态）。过热是机体状态——谁在开都一样，
        /// 交还 AI 时照样要等散热到恢复线以下才能开火（原 Demo OverloadSuppressionMirror 的“按身体归属”规则在正式版的落点）。</summary>
        public bool TryGetMachineHeat(int logicId, out float heat, out bool overheated)
        {
            heat = 0f;
            overheated = false;
            if (!_machineUnit.TryGetValue(logicId, out int unit) || !Kernel.TryGetUnit(unit, out CombatUnitView v))
            {
                return false;
            }
            heat = v.Heat;
            overheated = (v.Flags & CombatUnitFlags.Overheated) != 0;
            return true;
        }

        /// <summary>FG11-REG-01：机器武器此刻的过热点（热量上限；高温辐射区内已乘倍率、运转中的冷却塔圈内恢复）。没有武器 / 不在内核 = false。</summary>
        public bool TryGetMachineOverheatAt(int logicId, out float cap)
        {
            cap = 0f;
            if (!_machineUnit.TryGetValue(logicId, out int unit))
            {
                return false;
            }
            cap = Kernel.OverheatAtFor(unit);
            return cap > 0f;
        }

        public bool TryGetMachineMarker(int logicId, out HomeValleyMachineMarker marker)
        {
            marker = null;
            return _machineUnit.TryGetValue(logicId, out int unit) && _markerByUnit.TryGetValue(unit, out marker);
        }

        public bool TryGetMachineOfUnit(int unitId, out int logicId) => _unitMachine.TryGetValue(unitId, out logicId);

        /// <summary>EMGR-GL-01：交互伤害归因用的“单位 → 机器”——在场的优先，已注销（撤离 / 阵亡）的兜底。只给归因用：
        /// 是否玩家单位、悬停、反馈等仍走 <see cref="TryGetMachineOfUnit"/>（已撤离的单位不算在场）。</summary>
        public bool TryGetCreditMachine(int unitId, out int logicId) =>
            _unitMachine.TryGetValue(unitId, out logicId) || _departedUnitMachine.TryGetValue(unitId, out logicId);

        private readonly List<int2> _coverageChanges = new List<int2>(8);

        /// <summary>
        /// FG1-SIG-07（FGR-SIG-053）：按“与归还核心连通的覆盖圆”评估本地点每台己方机器在不在覆盖里（逐单位在内核 Burst 作业里做），
        /// 把状态变了的机器（LogicId，true = 回到覆盖）追加到 <paramref name="changes"/>。世界模拟按游戏时间定期调用，与是否被观察无关。
        /// </summary>
        public int EvaluateCoverage(IReadOnlyList<float3> sources, List<(int LogicId, bool Covered)> changes) => EvaluateCoverage(sources, changes, null, 1f);

        /// <summary>FG9-FAC-01：同上，带电磁噪声圆（噪声区内覆盖半径 × <paramref name="noiseMult"/>）。</summary>
        public int EvaluateCoverage(IReadOnlyList<float3> sources, List<(int LogicId, bool Covered)> changes, IReadOnlyList<float3> noise, float noiseMult)
        {
            if (IsDisposed)
            {
                return 0;
            }
            Kernel.EvaluateCoverage(sources, _coverageChanges, noise, noiseMult);
            int n = 0;
            for (int i = 0; i < _coverageChanges.Count; i++)
            {
                int2 c = _coverageChanges[i];
                if (_unitMachine.TryGetValue(c.x, out int logicId))
                {
                    changes?.Add((logicId, c.y != 0));
                    n++;
                }
            }
            return n;
        }

        /// <summary>FG1-SIG-07：这台机器是否被标为在信号覆盖之外（最近一次定期评估的结果；O(1)，机器列表与冒烟读取）。</summary>
        public bool IsMachineOutOfCoverage(int logicId) =>
            !IsDisposed && _machineUnit.TryGetValue(logicId, out int unit) && Kernel.IsOutOfCoverage(unit);

        public IEnumerable<int> MachineLogicIds => _machineUnit.Keys;
        public int MachineCount => _machineUnit.Count;

        public bool TryGetMachinePosition(int logicId, out Vector2 position)
        {
            if (_machineUnit.TryGetValue(logicId, out int unit) && Kernel.TryGetPosition(unit, out double2 p))
            {
                position = new Vector2((float)p.x, (float)p.y);
                return true;
            }
            position = default;
            return false;
        }

        public bool TryGetUnitPosition(int unitId, out double2 position)
        {
            if (Kernel == null || Kernel.IsDisposed)
            {
                position = default;
                return false;
            }
            return Kernel.TryGetPosition(unitId, out position);
        }

        /// <summary>FG8-E2E-01：按内核单位号查询是否存活（桥接层查询，Campaign/Combat/ 以外不直接碰内核，FG14 §5 硬约束 3）。</summary>
        public bool IsUnitAlive(int unitId) => unitId > 0 && Kernel != null && !Kernel.IsDisposed && Kernel.IsAlive(unitId);

        /// <summary>
        /// FG8-E2E-01 复审修复（P1）：这台机器当前装配能不能打出伤害——重炮，或主武器有攻击出口（与内核 FireAt 的 NoWeapon / NoCombatOutput 判定同源）。
        /// AI 教义的自卫交战只交给能开火的成员（没有攻击出口的搬运机不被派去追敌）。机器不在本地点返回 false。
        /// </summary>
        public bool CanMachineAttack(int logicId)
        {
            if (IsDisposed || !_machineUnit.TryGetValue(logicId, out int unit) || !Kernel.TryGetUnit(unit, out CombatUnitView v)
                || !Kernel.TryGetWeapon(v.Weapon, out CombatWeapon w))
            {
                return false;
            }
            return w.Mode == CombatWeaponMode.Cannon || (w.HasOutput != 0 && w.HasOutput != CombatConst.OutputRepair); // 修复出口（维修束）打不出伤害，不派去追敌
        }

        /// <summary>FG-GAP-175：这台机器的主武器是不是修复出口（维修束）。右键受伤友军时只派这种机器。</summary>
        public bool CanMachineRepair(int logicId) =>
            !IsDisposed && _machineUnit.TryGetValue(logicId, out int unit) && Kernel.TryGetUnit(unit, out CombatUnitView v)
            && Kernel.TryGetWeapon(v.Weapon, out CombatWeapon w) && w.HasOutput == CombatConst.OutputRepair;

        /// <summary>FG-GAP-175：世界坐标附近点中的受伤己方单位（内核单位号；没有返回 0）。右键修复经此桥接碰内核（FG14 §5 硬约束 3）。</summary>
        public int PickInjuredPlayerUnit(Vector2 world, float radius)
        {
            int unit = IsDisposed ? 0 : Kernel.PickUnit(new double2(world.x, world.y), radius, false, true);
            return unit != 0 && Kernel.TryGetUnit(unit, out CombatUnitView v) && v.Faction == CombatFaction.Player && v.Health < v.MaxHealth ? unit : 0;
        }

        /// <summary>FG8-E2E-01 复审修复：这台机器此刻是否被接入（直控）——内核 Possessed 标志（受控机不执行编队命令，也不交给教义）。</summary>
        public bool IsMachinePossessed(int logicId) =>
            !IsDisposed && _machineUnit.TryGetValue(logicId, out int unit) && Kernel.TryGetUnit(unit, out CombatUnitView v) && (v.Flags & CombatUnitFlags.Possessed) != 0;

        /// <summary>FG8-E2E-01 复审修复：机器当前的驻防点与守点半径（半径 0 = 不守点；内核守点教义 StepGuard 用它）。机器不在本地点返回 false。</summary>
        public bool TryGetMachineGuard(int logicId, out Vector2 post, out float radius)
        {
            post = default;
            radius = 0f;
            if (IsDisposed || !_machineUnit.TryGetValue(logicId, out int unit) || !Kernel.TryGetSiegeUnit(unit, out CombatSiegeUnit su))
            {
                return false;
            }
            post = new Vector2((float)su.GuardPost.x, (float)su.GuardPost.y);
            radius = su.GuardRadius;
            return true;
        }

        public void SetUnitPosition(int unitId, Vector2 position) => Kernel?.SetPosition(unitId, new double2(position.x, position.y));

        /// <summary>工作赶路命令的“目标”字段在内核里不参与规则（WorkMove 只看目标点），用来记“这条赶路带到达回调”：
        /// 回调本身只在内存里，读档后家园据此按在办的工作订单重挂（否则机器走到了却不开工，只能等停滞看门狗）。</summary>
        public const int WorkMoveArrivalTag = 1;

        public void IssueWorkMove(int unitId, Vector2 target, bool hasArrivalAction)
        {
            Kernel?.IssueCommand(unitId, CombatCommandKind.WorkMove, new double2(target.x, target.y), hasArrivalAction ? WorkMoveArrivalTag : 0,
                HomeValleyMachineMarker.ArrivalDistance, 0f, 0f, false);
        }

        /// <summary>接入状态：受控机不执行编队命令，位移来自直控输入。</summary>
        public void SetPossessed(int logicId, bool possessed)
        {
            if (!_machineUnit.TryGetValue(logicId, out int unit))
            {
                return;
            }
            Kernel.SetFlag(unit, CombatUnitFlags.Possessed, possessed);
            if (!possessed)
            {
                Kernel.SetDirectInput(unit, float2.zero);
            }
        }

        /// <summary>机器进出工厂（MachineRecord.IsInFactory 变化）：厂内机器不参与自动交战、不消耗交战冷却。</summary>
        public void SetMachineInFactory(int logicId, bool inFactory)
        {
            if (!IsDisposed && _machineUnit.TryGetValue(logicId, out int unit))
            {
                Kernel.SetFlag(unit, CombatUnitFlags.EngageHold, inFactory);
            }
        }

        /// <summary>机器阵亡（记录已经翻转）：内核单位标为阵亡、清命令、不再可被选中。</summary>
        public void OnMachineDied(int logicId)
        {
            if (_machineUnit.TryGetValue(logicId, out int unit))
            {
                Kernel.Kill(unit, 0);
                if (_markerByUnit.TryGetValue(unit, out HomeValleyMachineMarker marker) && marker.View != null)
                {
                    marker.View.SetPickable(false); // 机身留在原地，但不再挡住站在它上面的活机器的点选
                }
            }
        }

        /// <summary>血量在记录里的机器被维修 / 改造后回写镜像。</summary>
        public void SyncMachineHealth(MachineRecord rec)
        {
            if (rec != null && _machineUnit.TryGetValue(rec.LogicId, out int unit))
            {
                Kernel.SetHealth(unit, rec.Health, rec.MaxHealth, rec.IsAlive);
            }
        }

        // ── 武器（装配变化时才解析，不在每次开火时编译装配）──

        public bool TryGetMachineWeapon(int logicId, out MachineWeaponInfo info) => _machineWeapons.TryGetValue(logicId, out info);

        /// <summary>装配登记变了：重算这台机器的武器参数（O(1) 次装配解析）。</summary>
        public void RefreshMachineWeapon(CampaignState state, int logicId)
        {
            if (!_machineUnit.TryGetValue(logicId, out int unit))
            {
                return;
            }
            MachineWeaponInfo info = ResolveMachineWeapon(state, logicId);
            Kernel.SetUnitWeapon(unit, info.WeaponIndex);
            ApplyDash(unit, info.UtilityId);
            ApplyRelay(unit, info.StructureId);
            // EMG4-LOOT-01 修复轮 1（FGR-FAC-009；B10）：改造装上 / 卸下标志组件后专属行为跟着变（潜伏档位、架炮驻锄、正面装甲），与出生时同一个函数
            Kernel.SetBehaviorProfile(unit, FlagBehaviorProfile(info.PrimaryId, info.StructureId));
            FlagFrontalArmor(info.StructureId, out float frontal, out float frontalHalf);
            if (frontal > 0f && Kernel.ArmorOf(unit) <= 0f)
            {
                Kernel.SetFacing(unit, new float2(0f, 1f)); // 修复轮 2（P2）：改造新装上裙板 = 与出生同一个初始朝向；已有装甲（含读档）不动朝向
            }
            Kernel.SetArmor(unit, frontal, frontalHalf);
            // EMG1-FW-01：装配变化后机器质量随部件加成重算（换下重甲即回到底盘质量）
            if (info.ChassisProfileRef > 0)
            {
                AssignProfile(unit, (short)(info.ChassisProfileRef - 1), info.MassBonus);
            }
            Kernel.SetFlag(unit, CombatUnitFlags.HeatSink, HasHeatSink(state, logicId));
            // FG9-FAC-01：装着信号中继模块的机器——回声猎手优先刺杀它，潜伏单位在它附近现形。
            Kernel.SetFlag(unit, CombatUnitFlags.SignalRelay, Signal.SignalCoverageService.IsRelayMachine(logicId));
            // FG1-SIG-03：门控只跟着“信号带进来的核心固件反应”走。新参数不带门控反应（冷却中压住的行、离开后的本地配置）时，
            // 内核里“已发动、等冷却下发”的标记一并清掉；仍是门控行时保留（发动事件还没被处理的那几步里不能再发动）。
            Kernel.SetFlag(unit, CombatUnitFlags.ReactionGated, info.ReactionGated);
            if (!info.ReactionGated)
            {
                Kernel.SetFlag(unit, CombatUnitFlags.ReactionSpent, false);
            }
            // FG1-SIG-06：裸跑计次同一套“门控 / 已发动”：计次间隔内下发不带门控的参数时清掉“已发动”，间隔到了重新带上门控。
            Kernel.SetFlag(unit, CombatUnitFlags.RawGated, info.RawGated);
            if (!info.RawGated)
            {
                Kernel.SetFlag(unit, CombatUnitFlags.RawSpent, false);
            }
            MachineWeaponRefreshed?.Invoke(this, logicId);
        }

        /// <summary>FG1-VFX-01：某台机器按新的编译结果重算了武器参数（接入 / 离开 / 装配变更 / 冷却起止）之后触发——参数是地点与 LogicId，
        /// 新的 <see cref="MachineWeaponInfo.Morph"/> 已写好。机身形变表现订阅它（O(1)，不按帧、不扫机器表）。</summary>
        public static event Action<CombatSite, int> MachineWeaponRefreshed;

        private MachineWeaponInfo ResolveMachineWeapon(CampaignState state, int logicId)
        {
            var info = new MachineWeaponInfo { WeaponIndex = -1 };
            if (state == null)
            {
                info.FailureReason = GameText.Get("combat.fire.no_weapon");
                _machineWeapons[logicId] = info;
                return info;
            }
            // FG1-SIG-03：信号接入这台机器时按接入结算（信号核固件插进接入口），否则是 AI 驾驶的本地配置——离开时自动回到本地配置。
            MachineCombatResolution resolution = MachineLoadoutRegistry.ResolveForPilot(state, logicId, state.RandomSeed);
            if (!resolution.Success)
            {
                info.FailureReason = resolution.FailureReason;
                _machineWeapons[logicId] = info;
                return info;
            }
            BlueprintCircuitPreview p = resolution.Preview;
            info.PrimaryId = p.PrimaryId;
            info.UtilityId = p.UtilityId;
            info.StructureId = p.StructureId;
            info.MassBonus = Emergence.EmgCatalog.PartPropModify("prop.mass", p.UtilityId, p.StructureId, null, out _);
            info.ChassisProfileRef = (short)(Emergence.EmgEntityProfiles.ForChassis(p.ChassisId) + 1);
            info.Morph = MachineMorph.MaskOf(p); // FG1-VFX-01：机身状态 = 本次编译结果里生效固件的类别集合。
            info.FirmwareIds = p.FirmwareIds ?? Array.Empty<string>();
            info.Uplinked = SignalUplinkService.IsUplinked(state, logicId);
            // FGR-SIG-033：信号带进来的核心固件正在冷却（冷却属于信号）时，这条反应暂不发动；固件照样插着。
            info.ReactionSuppressed = SignalUplinkService.IsReactionSuppressed(state, logicId, p.ReactionId);
            info.ReactionGated = !info.ReactionSuppressed && info.Uplinked
                                 && SignalUplinkService.IsCoreGatedReaction(p.ReactionId, p.UplinkFirmwareIds);
            // FG1-SIG-06（FGR-SIG-061）：接入口里有信号裸跑的未破解常规固件、且信号上的计次间隔已过——下一发计一次暴露。
            info.RawGated = info.Uplinked && RawFirmwareService.ShouldArmCharge(state, p.RawFirmwareIds);
            CombatWeapon w = WithProgram(p, MachineWeaponFrom(p, info.ReactionSuppressed), state, out info.Program, out info.ProgramNoteKey);
            info.WeaponIndex = WeaponIndex(w);
            _machineWeapons[logicId] = info;
            return info;
        }

        /// <summary>
        /// EMG1-PRG-01（FGR-EMG-030～033、045；ADR ②）：把这套装配编成程序、登记进本地点内核的程序表（按完整字节去重，读档带回的同一程序返回原下标），
        /// 写回武器的程序下标，并把新热量分项（声明热量、触发节点、子载荷份数，扣回溢出指令）加到每发积热上（裸跑 ×1.5 同乘）。
        /// 只在装配结算时调用（装配变化 / 接入 / 离开 / 冷却起止 / 读档后，都经 MachineLoadoutRegistry.Changed → RefreshMachineWeapon），O(程序长度)。
        /// 空程序（没有生效声明，含 emg.stage = 0）原样返回武器：行为与 StateHash 逐字不变。表满时退回无程序并给原因键。
        /// </summary>
        public CombatWeapon WithProgram(BlueprintCircuitPreview p, CombatWeapon w, CampaignState state, out Emergence.EmgProgramResult program, out string noteKey)
        {
            noteKey = null;
            // EMG1-E2E-01 修复轮：冷却中的核心固件（标记跳转等）不进程序——冷却起止都经 MachineLoadoutRegistry.Changed / 炮塔重推重编，冷却中再命中不跳。
            program = Emergence.EmgProgramCompiler.Compile(p, p != null ? SignalUplinkService.CoolingUplinkCores(state, p.UplinkFirmwareIds) : null);
            if (program.IsEmpty)
            {
                return WithPartField(p?.PrimaryId, w);
            }
            CombatWeapon local = w; // EMG1-FLASH-01：变体武器从同一把本地武器出发
            // EMG1-GRM-01：机器武器的读法换成“声明轨”——写修饰端口的固件不再按旧修饰字段结算，根节点上的旧动词行按 fg.TbPortCarrier 折进读法。
            // 炮塔的弹体武器（Mode = 弹体，固定底盘）沿用 FGR-FW-012 兼容表，读法不动。
            // EMG4-CLEAN-01：先算读法（条件 / 随机下游的读法行记进 program.LegacyOps），再登记程序（这几行接在尾段）
            CombatReading programReading = ProgramReading(p, w.Reading, program); // EMG4-CLEAN-01：弹体武器（炮塔 / 重炮）也走声明轨，不再按 FGR-FW-012 兼容读法读 readFields
            float projDamage = w.Damage;
            if (w.Mode == CombatWeaponMode.Projectile && program.LegacyOps != null)
            {
                // 修复轮 2（审查 P1）：BuildWeapon 按全部固件的声明参数把伤害倍率折进了单发伤害（含条件 / 随机下游的电容蓄力）；有门控行时改按静态读法的倍率重折，门后那份由内核命中时按放行位乘（StepProjectiles）
                float folded = MachineWeaponFrom(p, false).Reading.DamageScale;
                projDamage = Mathf.Max(0f, w.Damage) / (folded > 0f ? folded : 1f) * (programReading.DamageScale > 0f ? programReading.DamageScale : 1f);
            }
            programReading.DamageScale = w.Mode == CombatWeaponMode.Projectile ? w.Reading.DamageScale : programReading.DamageScale; // 弹体武器：伤害倍率沿用传入读法（TurretService.BuildWeapon 已折进 Damage 并置 1，原 InjectTrimmedReading 同口径）
            int index = RegisterProgram(Kernel, program);
            if (index < 0)
            {
                noteKey = Emergence.EmgProgramCompiler.NoteTableFull;
                _rejectedPrograms.Add(program.Signature);
                Log.Warning($"[CombatSite] {SiteId} 程序表已满（{Kernel.ProgramCount} 行），本次装配退回只有基础攻击（DEBT-EMG1KRN01-01）。");
                return WithPartField(p.PrimaryId, w);
            }
            w.Program = index;
            w.Damage = projDamage;
            float raw = p.RawHeatMultiplier > 0f ? p.RawHeatMultiplier : 1f;
            w.HeatPerShot = Mathf.Max(0f, w.HeatPerShot + program.WeaponHeatDelta * raw);
            w.DrawHeat = Mathf.Min(w.HeatPerShot, Mathf.Max(0f, program.HeatDraw * raw)); // EMG3-CHS-02 取水：内核只在水面上的取水单位出手时扣掉这份
            w.Reading = programReading;
            noteKey = ApplySpawnFlight(ref w, program, p.PrimaryId) ?? noteKey;
            noteKey ??= program.Notes.Exists(n => n.Key == Emergence.EmgProgramCompiler.NoteLobStraight) ? Emergence.EmgProgramCompiler.NoteLobStraight : null;
            // EMG4-FW-01（FG19A N40 劫持中继）：带劫持中继的程序也登记刷写变体——它劫持的敌机按剩余带宽执行“前 k 条”（去核心列表）
            // EMG2-FLD-01 修复轮：部件场在程序出口统一写上——机器、炮塔（TurretService）、试验场（TestRangeService）同一条路径（FGR-EMG-013 规则只看端口）
            // EMG4-FW-01：先写部件场再登记刷写变体——变体表挂在单位真正用的那把武器上（电晕场这类带部件场的组件原先登记在没有部件场的那把上，查不到表），变体同样带部件场
            w = WithPartField(p.PrimaryId, w);
            RegisterFlashVariants(p, local, w, program, always: Emergence.EmgProgramCompiler.HasHijackFlash(program));
            return w;
        }

        /// <summary>
        /// EMG4-HIJ-01（FG19 FGR-EMG-160，DEBT-EMG3FW01-01）：敌方组装武器与玩家同一套编译器——“组件与固件”列编成程序、登记进本地点程序表，
        /// 读法换成声明轨（ProgramReading：程序里固件的旧 readFields 一律跳过，单轨），伤害仍取敌人表（FixedDamage）、不加热量；同时登记刷写变体表（劫持时按带宽截断）。
        /// 空程序（emg.stage = 0 / 没有固件）原样返回旧读法武器。只在敌人生成 / 首领武器参数变化时调用，O(程序长度)。
        /// </summary>
        public CombatWeapon EnemyWeapon(CampaignState state, GameConfig.fg.MechEnemy row) => EnemyWeapon(state, row, out _);

        public CombatWeapon EnemyWeapon(CampaignState state, GameConfig.fg.MechEnemy row, out Emergence.EmgProgramResult program)
        {
            CombatWeapon w = EnemySpawnBuilder.WeaponOf(state, row);
            program = null;
            if (Kernel == null || !EnemyDefs.HasTag(row, EnemyDefs.TagAssembled) || !EnemySpawnBuilder.TryAssembly(row, out string component, out List<string> firmware))
            {
                return w;
            }
            // 同一地点、同一敌人行、同一难度伤害只编一次（读档对账 / 首领重算时逐个敌人生成，避免重复编译与刷写变体登记；表 / 阶段换了按版本号失效）
            var key = (row.Id, w.Damage, Emergence.EmgCatalog.Revision);
            if (_enemyWeapons.TryGetValue(key, out (CombatWeapon W, Emergence.EmgProgramResult P) hit)
                && (hit.P == null || hit.P.IsEmpty || RegisterProgram(Kernel, hit.P) == hit.W.Program)) // 读档换过程序表：下标对不上就重编
            {
                program = hit.P;
                return hit.W;
            }
            CombatWeapon built = BuildEnemyWeapon(w, component, firmware, row.Id, out program);
            _enemyWeapons[key] = (built, program);
            return built;
        }

        private readonly Dictionary<(string, float, int), (CombatWeapon, Emergence.EmgProgramResult)> _enemyWeapons =
            new Dictionary<(string, float, int), (CombatWeapon, Emergence.EmgProgramResult)>();

        private CombatWeapon BuildEnemyWeapon(CombatWeapon w, string component, List<string> firmware, string label, out Emergence.EmgProgramResult program)
        {
            BlueprintCircuitPreview p = EnemyPreview(component, firmware);
            program = Emergence.EmgProgramCompiler.Compile(p);
            return EnemyProgramWeapon(p, w, program, component, label);
        }

        /// <summary>敌方 / 镜像复制品：编好的程序登记进程序表，读法换声明轨，登记刷写变体（总登记）。空程序 / 表满原样返回（表满写 Warning）。</summary>
        private CombatWeapon EnemyProgramWeapon(BlueprintCircuitPreview p, CombatWeapon w, Emergence.EmgProgramResult program, string component, string label)
        {
            if (program == null || program.IsEmpty)
            {
                return WithPartField(component, w);
            }
            CombatReading programReading = ProgramReading(p, w.Reading, program); // EMG4-CLEAN-01：先读法后登记；弹体武器同样走声明轨
            programReading.DamageScale = w.Mode == CombatWeaponMode.Projectile ? w.Reading.DamageScale : programReading.DamageScale;
            int index = RegisterProgram(Kernel, program);
            if (index < 0)
            {
                Log.Warning($"[CombatSite] {SiteId} 程序表已满，敌方武器 {label} 退回旧读法（DEBT-EMG1KRN01-01）。");
                return WithPartField(component, w);
            }
            CombatWeapon local = w;
            w.Program = index;
            w.Reading = programReading;
            ApplySpawnFlight(ref w, program, component);
            w = WithPartField(component, w); // EMG4-FW-01：同 WithProgram——变体表挂在带部件场的最终武器上
            RegisterFlashVariants(p, local, w, program, always: true);
            return w;
        }

        /// <summary>敌方组装的预览（只给编译器与读法用：主组件 + 机器固件，没有接入口）。</summary>
        public static BlueprintCircuitPreview EnemyPreview(string component, IReadOnlyList<string> firmware)
        {
            string[] fw = firmware != null ? new List<string>(firmware).ToArray() : Array.Empty<string>();
            return new BlueprintCircuitPreview
            {
                PrimaryId = component, HasCombatOutput = true, FixedDamage = true, HasCannonPrimary = Emergence.EmgRuleCatalog.IsHeavyProjectile(component),
                FirmwareIds = fw, LocalFirmwareIds = fw,
            };
        }

        /// <summary>
        /// EMG1-FLASH-01（FG19 FGR-EMG-036 / 037；ADR ③）：会放无人机 / 哨戒桩的武器，按“只刷前 k 条”（全长列表）与“剥离核心后只剩前 k 条”（去核心列表）各登记一把变体武器，
        /// 挂成内核的刷写变体表：无人机开火时内核按它持有的条数（带宽截断 − 距离暂停，剥离后换列表）查表换武器——程序与读法一起截，截到 0 条 = 只有基础攻击。
        /// 只在装配结算时调用（与 <see cref="WithProgram(BlueprintCircuitPreview, CombatWeapon, out Emergence.EmgProgramResult, out string)"/> 同一次），O(程序长度 × 读法重建)；
        /// 同一把武器（完整字节去重）只登记一次。不认内容 ID：条数、核心标记都来自编译结果（FGR-EMG-013）。
        /// </summary>
        private void RegisterFlashVariants(BlueprintCircuitPreview p, CombatWeapon local, CombatWeapon final, Emergence.EmgProgramResult program, bool always = false)
        {
            // EMG4-HIJ-01：敌方组装武器总登记（always）——被劫持时按劫持者剩余带宽换成“前 k 条”那一把（FGR-EMG-163 占刷写带宽）
            if (Kernel == null || (!always && final.Reading.Drones + final.Reading.EscortDrones <= 0))
            {
                return;
            }
            List<Emergence.EmgProgramStep> full = Emergence.EmgProgramCompiler.FlashSteps(program, false);
            List<Emergence.EmgProgramStep> soft = Emergence.EmgProgramCompiler.FlashSteps(program, true);
            if (full.Count == 0 || full.Count > EmgConst.MaxFlashLen)
            {
                return;
            }
            int self = WeaponIndex(final);
            if (Kernel.FlashHeadOf(self).x >= 0)
            {
                _flashPrograms[self] = program; // 读档带回的变体表：补上名字来源
                return;
            }
            var fv = new int[full.Count + 1];
            var sv = new int[soft.Count + 1];
            var strip = new int[full.Count + 1];
            for (int k = 0; k <= full.Count; k++)
            {
                fv[k] = k == full.Count ? self : FlashVariant(p, local, final, program, k, false);
                strip[k] = k == 0 ? 0 : strip[k - 1] + (full[k - 1].Core ? 0 : 1);
            }
            for (int k = 0; k <= soft.Count; k++)
            {
                sv[k] = k == soft.Count && soft.Count == full.Count ? self : FlashVariant(p, local, final, program, k, true);
            }
            _flashPrograms[self] = program;
            if (!Kernel.SetFlashVariants(self, fv, sv, strip))
            {
                Log.Error($"[CombatSite] {SiteId} 刷写变体表登记失败（武器 {self}，全长 {full.Count}、去核心 {soft.Count}）。");
            }
        }

        /// <summary>一把变体武器：程序 = 截断后的程序（没有剩下的行 = −1，只有基础攻击）；读法 = 去掉整条被截固件的旧读法字段后重折；需要飞行按截断后的程序重判。</summary>
        private int FlashVariant(BlueprintCircuitPreview p, CombatWeapon local, CombatWeapon final, Emergence.EmgProgramResult program, int k, bool noCore)
        {
            Emergence.EmgProgramResult t = Emergence.EmgProgramCompiler.Truncate(program, k, noCore);
            HashSet<string> dropped = Emergence.EmgProgramCompiler.FlashDroppedFirmware(program, k, noCore);
            CombatWeapon v = local;
            v.HeatPerShot = final.HeatPerShot;
            // EMG4-CLEAN-01：先按截断后的程序算读法（记根节点读法行），再登记；登记失败退回“只有基础攻击”的读法
            CombatReading vr = v.Mode != CombatWeaponMode.Projectile && t != null ? FlashReading(p, local.Reading, program, t, dropped) : default;
            int index = t != null ? RegisterProgram(Kernel, t) : -1;
            if (t != null && index < 0)
            {
                Log.Error($"[CombatSite] {SiteId} 刷写变体（前 {k} 条{(noCore ? "，去核心" : string.Empty)}）的程序登记失败（程序表已满），这一档退化为只有基础攻击。");
            }
            v.Program = index;
            if (v.Mode != CombatWeaponMode.Projectile)
            {
                v.Reading = index >= 0 ? vr : FlashReading(p, local.Reading, program, null, dropped);
            }
            if (index >= 0)
            {
                ApplySpawnFlight(ref v, t, p.PrimaryId);
            }
            return WeaponIndex(WithPartField(p.PrimaryId, v)); // EMG4-FW-01：变体与最终武器同样带部件场（截断程序不截组件本身的场）
        }

        /// <summary>
        /// EMG1-FLASH-01（FGR-EMG-038）：程序树预览的刷写预判——这套装配一次放出的无人机 / 哨戒桩（读法的 Drones + EscortDrones）按母机带宽（fg.TbHomeTuning emg.flash.bandwidth）
        /// 依次刷写时，后放出的会从末尾少装哪些指令，记成原因 emg.compile.flash_truncated（与悬停同一键、同一解决办法）。不放无人机的装配原样返回。只在面板刷新时运行。
        /// </summary>
        public static Emergence.EmgProgramResult WithFlashForecast(BlueprintCircuitPreview p, Emergence.EmgProgramResult r)
        {
            if (p == null || r == null || r.IsEmpty)
            {
                return r;
            }
            CombatReading reading = MachineWeaponFrom(p).Reading;
            int bandwidth = Math.Max(1, (int)Math.Round(Tuning("emg.flash.bandwidth", EmgConst.DefaultFlashBandwidth)));
            Emergence.EmgProgramCompiler.AddFlashForecast(r, reading.Drones + reading.EscortDrones, bandwidth);
            return r;
        }

        /// <summary>武器下标 → 它的编译结果（悬停读数列出被截 / 暂停指令的名字用；本次会话结算过的武器才有，读档后随装配重算补上）。</summary>
        private readonly Dictionary<int, Emergence.EmgProgramResult> _flashPrograms = new Dictionary<int, Emergence.EmgProgramResult>();

        public Emergence.EmgProgramResult FlashProgramOf(int weapon) => _flashPrograms.TryGetValue(weapon, out Emergence.EmgProgramResult r) ? r : null;

        /// <summary>变体读法：与 <see cref="ProgramReading"/> 同一做法（按原程序去掉切到声明轨的修饰字段），另外去掉整条被截固件的全部旧读法字段，再把截断后根节点的旧动词行折回。</summary>
        private static CombatReading FlashReading(BlueprintCircuitPreview p, CombatReading reading, Emergence.EmgProgramResult program, Emergence.EmgProgramResult truncated,
            HashSet<string> dropped)
        {
            bool damageFromCompile = !p.FixedDamage && !p.HasCannonPrimary && !(CarrierReadings.TryGetComponent(p.PrimaryId, out GameConfig.fg.CombatComponent comp) && comp.Damage > 0f);
            // EMG1-FW-01：变体读法的跳过规则按“截断后的程序”定（被截掉的指令不编译，它的固件旧字段与过渡字段都不结算）；截到 0 条 = 全部固件按截断前的单轨口径去掉
            Func<string, string, bool> skip = Emergence.EmgProgramCompiler.LegacySkip(truncated ?? program);
            Func<string, string, bool> s2 = (fw, field) => dropped.Contains(fw) || (skip != null && skip(fw, field));
            if (truncated == null || truncated.IsEmpty)
            {
                return CarrierReadings.Build(p.PrimaryId, p.UtilityId, p.ChassisId, ReadingFirmware(p), damageFromCompile, s2, Emergence.EmgCatalog.DeclLegacyOf); // EMG4-CLEAN-01：声明参数，不读 readFields
            }
            return GatedReading(p, truncated, ReadingFirmware(p), damageFromCompile, s2); // EMG4-CLEAN-01：变体同样按截断后的程序记根节点读法行
        }

        /// <summary>
        /// EMG1-GRM-01（FGR-EMG-018 / 019；FG19A 第 3.2 节）：程序轨的武器读法——先按旧读法重建、去掉“写修饰端口的固件”的修饰字段（不两轨同时结算），
        /// 再把根节点上解析成旧动词的修饰行（格斗 / 力场 / 布区的大多数格子，以及连锁、体积、破甲、威力）按 fg.TbPortCarrier 参数 × 声明幅度折进读法。O(程序长度 × 端口行)，只在装配结算时。
        /// </summary>
        public static CombatReading ProgramReading(BlueprintCircuitPreview p, CombatReading reading, Emergence.EmgProgramResult program)
        {
            if (program == null || program.IsEmpty)
            {
                return reading;
            }
            bool damageFromCompile = !p.FixedDamage && !p.HasCannonPrimary && !(CarrierReadings.TryGetComponent(p.PrimaryId, out GameConfig.fg.CombatComponent comp) && comp.Damage > 0f);
            // EMG1-FW-01（FGR-EMG-019 单轨）：程序里的固件旧字段 / 旧标签一律跳过，只留根节点效果写端的过渡字段（EmgProgramCompiler.LegacySkip）
            // EMG4-CLEAN-01（DEBT-EMG3META01-01）：只出现在条件 / 随机下游的固件，它的过渡字段不进静态读法、记成根节点读法行（内核按放行位补执行）
            return GatedReading(p, program, ReadingFirmware(p), damageFromCompile, Emergence.EmgProgramCompiler.LegacySkip(program));
        }

        /// <summary>
        /// EMG4-CLEAN-01（FG-GAP-207 / 208、DEBT-EMG3META01-01；FGR-EMG-019 第 3 点、FGR-EMG-040）：声明轨读法的唯一出口——按跳过规则重建读法、折根节点旧动词行；
        /// 根节点上位于条件 / 随机下游（正序或逆序树任一棵，<see cref="GatedOrdinals"/>）的指令与“只出现在这些位置的固件”的过渡字段不进静态读法，
        /// 记进 <see cref="Emergence.EmgProgramResult.LegacyOps"/>（登记程序时接在尾段，内核 EmgGatedReading 在出手 / 命中处按放行位补到读法副本上）。
        /// 没有条件 / 随机元程序时 LegacyOps = null、结果与旧做法逐字一致。
        /// </summary>
        private static CombatReading GatedReading(BlueprintCircuitPreview p, Emergence.EmgProgramResult program, IReadOnlyList<string> firmware, bool damageFromCompile,
            Func<string, string, bool> skip)
        {
            program.LegacyOps = null;
            HashSet<int> gated = GatedOrdinals(program);
            Dictionary<string, int> gatedFw = gated != null ? GatedOnlyFirmware(program, gated) : null;
            List<(string Fw, string Field)> held = null;
            Func<string, string, bool> s2 = skip;
            if (gatedFw != null && gatedFw.Count > 0)
            {
                s2 = (fw, field) =>
                {
                    if (skip != null && skip(fw, field))
                    {
                        return true;
                    }
                    if (!gatedFw.ContainsKey(fw) || field.StartsWith("#", StringComparison.Ordinal))
                    {
                        return false; // 旧标签不是读法动作，照常（声明轨固件的旧标签已由 LegacySkip 跳过）
                    }
                    (held ??= new List<(string, string)>()).Add((fw, field));
                    return true;
                };
            }
            CombatReading r = CarrierReadings.Build(p.PrimaryId, p.UtilityId, p.ChassisId, firmware, damageFromCompile, s2, Emergence.EmgCatalog.DeclLegacyOf); // EMG4-CLEAN-01：过渡字段取声明参数 legacy 列
            if (held != null)
            {
                var ops = program.LegacyOps ??= new List<EmgInstr>();
                foreach ((string fw, string field) in held)
                {
                    foreach ((string f, float mag) in Emergence.EmgCatalog.DeclLegacyOf(fw))
                    {
                        if (f == field)
                        {
                            CarrierReadings.RecordField(ref r, ops, gatedFw[fw], (FirmwareCarrier)program.Carrier, field, mag, damageFromCompile);
                        }
                    }
                }
            }
            r = FoldRoot(r, program, damageFromCompile, gated);
            r.Cone = Math.Min(180f, r.Cone);
            return r;
        }

        /// <summary>
        /// EMG4-CLEAN-01（FG-GAP-208）：根节点上位于条件 / 随机元程序下游的写端序号（正序序号）——正序树与逆序树任一棵里在下游就算（内核按当前选中的树放行，
        /// 两棵树尾段都带这几条，切树后同一条固件去留一致）。与内核 EmgGatedUnits 同口径（序号 ≥ 64 不受元程序约束）。没有返回 null。
        /// </summary>
        public static HashSet<int> GatedOrdinals(Emergence.EmgProgramResult program)
        {
            HashSet<int> g = null;
            CollectGated(program, false, ref g);
            CollectGated(program?.Reverse, true, ref g);
            return g;
        }

        private static void CollectGated(Emergence.EmgProgramResult t, bool reverse, ref HashSet<int> g)
        {
            if (t == null || t.IsEmpty || t.KernelNodes.Count == 0)
            {
                return;
            }
            EmgNode root = t.KernelNodes[0];
            int end = Math.Min(root.FirstInstr + root.InstrCount, t.KernelInstrs.Count);
            int from = int.MaxValue;
            for (int i = root.FirstInstr; i < end; i++)
            {
                EmgInstr x = t.KernelInstrs[i];
                int kind = x.Role > EmgConst.RoleLastRead && (x.Flags & EmgInstrFlags.Overflow) == 0 ? EmgMetaConst.KindOf(x.Port) : -1;
                if (kind == EmgMetaConst.If || kind == EmgMetaConst.Random)
                {
                    from = Math.Min(from, x.Ordinal);
                }
            }
            for (int i = root.FirstInstr; from != int.MaxValue && i < end; i++)
            {
                EmgInstr x = t.KernelInstrs[i];
                if (x.Role <= EmgConst.RoleLastRead || (x.Flags & EmgInstrFlags.Overflow) != 0 || EmgMetaConst.KindOf(x.Port) >= 0 || x.Ordinal <= from || x.Ordinal >= EmgMetaConst.MaxOrdinal)
                {
                    continue;
                }
                int src = !reverse ? x.Ordinal : x.Ordinal < t.Steps.Count ? t.Steps[x.Ordinal].Src : -1;
                if (src >= 0)
                {
                    (g ??= new HashSet<int>()).Add(src);
                }
            }
        }

        /// <summary>只出现在下游位置的固件 → 它（第一条）的正序序号；同一条固件另有不在下游的步骤时按不受控处理（照常折进静态读法）。</summary>
        private static Dictionary<string, int> GatedOnlyFirmware(Emergence.EmgProgramResult program, HashSet<int> gated)
        {
            var res = new Dictionary<string, int>(StringComparer.Ordinal);
            var free = new HashSet<string>(StringComparer.Ordinal);
            foreach (Emergence.EmgProgramStep s in program.Steps)
            {
                if (string.IsNullOrEmpty(s.FirmwareId) || s.Overflow)
                {
                    continue;
                }
                if (gated.Contains(s.Ordinal))
                {
                    if (!res.ContainsKey(s.FirmwareId))
                    {
                        res[s.FirmwareId] = s.Ordinal;
                    }
                }
                else
                {
                    free.Add(s.FirmwareId);
                }
            }
            foreach (string f in free)
            {
                res.Remove(f);
            }
            return res;
        }

        /// <summary>EMG1-GRM-01：根节点（0 代）上动词是旧读法动词（1～25）的写端行，逐条按 fg.TbPortCarrier 该端口 × 本载体的全部旧动词行折进读法（幅度 = 声明 amount）。</summary>
        public static CombatReading FoldProgramReadings(CombatReading r, Emergence.EmgProgramResult program, bool damageFromCompile)
        {
            if (program == null || program.IsEmpty || program.KernelNodes.Count == 0)
            {
                return r;
            }
            program.LegacyOps = null;
            r = FoldRoot(r, program, damageFromCompile, GatedOrdinals(program));
            r.Cone = Math.Min(180f, r.Cone);
            return r;
        }

        /// <summary>
        /// 根节点写端行折进读法；序号在 <paramref name="gated"/> 里的（条件 / 随机下游）不折，记进 <see cref="Emergence.EmgProgramResult.LegacyOps"/>（EMG4-CLEAN-01，
        /// 取代 EMG3-E2E-01 只挡连锁的 condFrom：全部旧动词与数值折叠字段一起交内核按放行位执行，连锁与其余读法共用同一份已命中列表，FG-GAP-208 ②）。
        /// </summary>
        private static CombatReading FoldRoot(CombatReading r, Emergence.EmgProgramResult program, bool damageFromCompile, HashSet<int> gated)
        {
            if (program == null || program.IsEmpty || program.KernelNodes.Count == 0)
            {
                return r;
            }
            Emergence.EmgCompiled c = Emergence.EmgCatalog.Current;
            var carrier = (FirmwareCarrier)program.Carrier;
            EmgNode root = program.KernelNodes[0];
            string[] mags = { "none", "a", "b", "c" };
            for (int i = root.FirstInstr; i < root.FirstInstr + root.InstrCount && i < program.KernelInstrs.Count; i++)
            {
                EmgInstr x = program.KernelInstrs[i];
                if (x.Role <= EmgConst.RoleLastRead || (x.Flags & EmgInstrFlags.Overflow) != 0)
                {
                    continue;
                }
                List<EmgInstr> ops = gated != null && gated.Contains(x.Ordinal) ? program.LegacyOps ??= new List<EmgInstr>() : null;
                if (FoldLegacyNumeric(ref r, c, program, x, carrier, damageFromCompile, ops))
                {
                    continue;
                }
                foreach (Emergence.EmgPortCarrierRow row in c.PortCarriers)
                {
                    if (row.Port != x.Port || row.Carrier != program.Carrier || row.Verb < 1 || row.Verb > 25)
                    {
                        continue;
                    }
                    string verb = Emergence.EmgCatalog.Verbs[row.Verb - 1], mag = mags[Math.Min(3, (int)row.Mag)];
                    if (ops == null || !CarrierReadings.TryRecordVerb(ops, x.Ordinal, verb, row.A, row.B, row.C, mag, x.Amount, damageFromCompile))
                    {
                        CarrierReadings.ApplyVerb(ref r, carrier, verb, row.A, row.B, row.C, mag, x.Amount, damageFromCompile);
                    }
                }
            }
            if (program.LegacyOps != null && program.LegacyOps.Count == 0)
            {
                program.LegacyOps = null;
            }
            return r;
        }

        /// <summary>numericOnly 端口 → 迁移对照里对应的旧读法字段（FG19A 第 1.5 节：flare scale、wide spread、armorpierce armor）。</summary>
        private static readonly (string Port, string[] Fields)[] NumericLegacy =
        {
            ("grm.mod.size", Emergence.EmgProgramCompiler.NumericLegacyFields("grm.mod.size")),
            ("grm.mod.armor", Emergence.EmgProgramCompiler.NumericLegacyFields("grm.mod.armor")),
            ("grm.mod.power", Emergence.EmgProgramCompiler.NumericLegacyFields("grm.mod.power")), // EMG1-FW-01：电容蓄力 capacitor（过载没有旧字段，走端口行 × 幅度 1 = 不改）
        };

        /// <summary>
        /// EMG1-GRM-01 审查修复（FG19A 第 3.2 节：numericOnly 端口“沿用现动词”）：写 numericOnly 端口的固件自己带对应旧读法字段时，按该字段的旧读法行 × 旧幅度折进读法
        /// （广角 spread:60 → 格斗扇形 +30°、力场 +2 米、布区 +1.5 米，与 FG19A 第 1.1 节第 94 行逐格一致），不再拿声明幅度（广角写的是 30°）去乘体积行。
        /// 没有对应旧字段的固件（新固件）走 fg.TbPortCarrier 行 × 声明幅度。返回 true = 已按旧字段折过。
        /// </summary>
        private static bool FoldLegacyNumeric(ref CombatReading r, Emergence.EmgCompiled c, Emergence.EmgProgramResult program, EmgInstr x, FirmwareCarrier carrier, bool damageFromCompile,
            List<EmgInstr> ops = null)
        {
            foreach ((string port, string[] fields) in NumericLegacy)
            {
                if (!c.PortIndexById.TryGetValue(port, out int pi) || c.Ports[pi].Code != x.Port)
                {
                    continue;
                }
                // 同键幂等后根节点只剩一行：按写了修饰端口的各条固件（同一条装两次只算一次）汇总旧字段幅度，再按旧读法行折一次（与 Build 同一累加）。
                var sum = new Dictionary<string, float>(StringComparer.Ordinal);
                foreach (string fw in Emergence.EmgProgramCompiler.RootWriters(program, x.Port)) // EMG1-FW-01：只汇总根节点上写这个端口的固件
                {
                    foreach ((string field, float mag) in Emergence.EmgCatalog.DeclLegacyOf(fw)) // EMG4-CLEAN-01：数值折叠幅度取声明参数 legacy 列
                    {
                        if (Array.IndexOf(fields, field) >= 0)
                        {
                            sum[field] = (sum.TryGetValue(field, out float v) ? v : 0f) + mag;
                        }
                    }
                }
                bool any = false;
                foreach (string field in fields)
                {
                    if (sum.TryGetValue(field, out float mag))
                    {
                        // EMG4-CLEAN-01：条件 / 随机下游的这一行记成根节点读法行（出手间隔仍折进静态读法）
                        any |= ops != null ? CarrierReadings.RecordField(ref r, ops, x.Ordinal, carrier, field, mag, damageFromCompile)
                            : CarrierReadings.ApplyField(ref r, carrier, field, mag, damageFromCompile);
                    }
                }
                return any;
            }
            return false;
        }

        /// <summary>EMG1-TRIG-01 缺值的原因键（预览 / 日志用）：允许实体化的组件在表里缺弹速等参数。正常由表校验 R27 与 FgChannelAdmissionSelfCheck 拦在发布前。</summary>
        public const string NoteFlightMissing = "emg.compile.flight_missing";

        /// <summary>
        /// EMG1-TRIG-01（ADR-EMG-001 ③；FG19A 第 2.1.1 节）：编译器判“需要飞行”（根节点弹道修饰或飞行中触发）且主组件允许实体化时，武器置 SpawnFlight，
        /// 弹速 / 弹体半径取作战组件表，寿命 = 射程（无人机为牵引绳）÷ 弹速 × 寿命系数（显式写，不依赖 0 值）。不改 Mode；不需要飞行的程序原样返回（逐字不变）。
        /// 允许实体化却缺值：不退回即时命中——照样置位（弹体不会动，寿命到即止），报错并给原因键，由表校验与自检在发布前拦下。
        /// </summary>
        public static string ApplySpawnFlight(ref CombatWeapon w, Emergence.EmgProgramResult program, string primaryId)
        {
            // 审查修复：弹体武器（炮塔的射弹载体）本来就飞，现有弹体不变；没有攻击出口的非重炮武器（内核 FireAtCore 报 NoCombatOutput，如维修束，
            // 战场友军修复出手见 DEBT-EMG1TRIG01-03）根本不出手，也不实体化——两种都原样返回，武器键不变。
            if (w.Mode == CombatWeaponMode.Projectile || (w.HasOutput == 0 && w.Mode != CombatWeaponMode.Cannon))
            {
                return null;
            }
            if (program == null || (program.Program.Flags & EmgProgramFlags.NeedsFlight) == 0
                || !CarrierReadings.TryGetComponent(primaryId, out GameConfig.fg.CombatComponent comp) || comp.Flight != "yes")
            {
                return null;
            }
            string note = ApplySpawnFlight(ref w, comp.FlightSpeed, comp.FlightRadius, comp.FlightLifeScale);
            if (note != null)
            {
                Log.Error($"[CombatSite] 组件 {primaryId} 允许实体化但弹速 / 半径 / 寿命系数缺值（FG19A 第 2.1.1 节）；不退回即时命中。");
            }
            return note;
        }

        /// <summary>按给定参数置 SpawnFlight（表行已判“允许实体化”）；缺值照样置位、返回 <see cref="NoteFlightMissing"/>（自检直接用它验“不退回即时命中”）。</summary>
        public static string ApplySpawnFlight(ref CombatWeapon w, float speed, float radius, float lifeScale)
        {
            w.SpawnFlight = 1;
            w.ProjectileSpeed = Mathf.Max(0f, speed);
            w.ProjectileRadius = Mathf.Max(0f, radius);
            float range = w.Reading.Carrier == CombatCarrier.Summon && w.Reading.DroneLeash > 0f ? w.Reading.DroneLeash : w.Range;
            w.ProjectileLife = speed > 0f ? range / speed * Mathf.Max(0f, lifeScale) : 0.05f;
            return FlightProblem("yes", speed, radius, lifeScale) == null ? null : NoteFlightMissing;
        }

        /// <summary>
        /// EMG1-TRIG-01（FG19A 第 2.1.1 节；与 check_luban R27 同一口径）：作战组件的实体化列是否成立——flight 只能 yes / no；yes 时弹速、弹体半径、寿命系数都要 &gt; 0
        /// （缺值 = 0 / 未填）；no 时弹速必须为 0（0 只对不实体化的行合法）。成立返回 null，否则返回原因。ApplySpawnFlight 与 FgChannelAdmissionSelfCheck 共用。
        /// </summary>
        public static string FlightProblem(string flight, float speed, float radius, float lifeScale)
        {
            if (flight == "no")
            {
                return speed == 0f ? null : "不实体化的组件弹速必须为 0"; // loc-ignore: 开发者自检 / 诊断文本
            }
            if (flight != "yes")
            {
                return $"flight = {flight ?? "空"}，只能是 yes / no"; // loc-ignore: 开发者自检 / 诊断文本
            }
            return speed > 0f && radius > 0f && lifeScale > 0f ? null : $"允许实体化但缺值（弹速 {speed}、半径 {radius}、寿命系数 {lifeScale}）"; // loc-ignore: 开发者自检 / 诊断文本
        }

        private readonly bool _emgEntity;

        /// <summary>EMG2-MAT-01：把编好的物质表（<see cref="Emergence.EmgMatterCatalog"/>，fg.TbMatter）写进内核（地点创建 / 表重载）。
        /// 表不合法时报错并保持内核原表（斑块层因此不生效，不静默：Log.Error）。放在 Campaign/Combat 下：只有这里碰内核（FG14 §5 硬约束 3）。</summary>
        public static bool ApplyRules(CombatKernel kernel)
        {
            Emergence.EmgRuleCatalog.Compiled c = Emergence.EmgRuleCatalog.Current;
            if (kernel == null || !c.Ok)
            {
                foreach (string p in c.Problems)
                {
                    Log.Error("[EmgRuleCatalog] " + p);
                }
                return false;
            }
            for (int i = 0; i < c.Rules.Count; i++)
            {
                EmgRule r = c.Rules[i];
                r.ClueMask = Emergence.EmgRuleCatalog.ClueMaskOfPair(r.A, r.B); // EMG3-FUSE-01：规则成立的线索计数在内核里按链去重；EMG4-FUSE-02：按这一行自己的两端口匹配配方（FG-GAP-206 ③）
                c.Rules[i] = r;
            }
            kernel.SetEmgClueSides(Emergence.EmgRuleCatalog.ClueSides()); // EMG4-FUSE-02：线索按链上两侧端口实际出现计数
            if (!kernel.SetEmgRules(c.Rules))
            {
                Log.Error("[EmgRuleCatalog] 内核拒绝了规则表（码越界或超容量）");
                return false;
            }
            return true;
        }

        /// <summary>EMG2-FLD-01：把编好的场 × 载体规则（fg.TbFieldCarrierRule）写进内核。表不合法时报错并保持内核缺省表（数值同 FG19B 第 5 节，不静默）。</summary>
        public static bool ApplyFieldRules(CombatKernel kernel)
        {
            Emergence.EmgFieldCatalog.Compiled c = Emergence.EmgFieldCatalog.Current;
            if (kernel == null || !c.Ok)
            {
                foreach (string p in c.Problems)
                {
                    Log.Error("[EmgFieldCatalog] " + p);
                }
                return false;
            }
            if (!kernel.SetFieldRules(c.Rules))
            {
                Log.Error("[EmgFieldCatalog] 内核拒绝了场 × 载体规则表（幅度 / 阵营 / 执行者不合法）");
                return false;
            }
            return true;
        }

        /// <summary>
        /// EMG2-FLD-01（FG19A 第 2.1 节部件声明；FGR-EMG-112）：主部件声明里已生效的 fld.* spawn 写端 → 武器的部件场（端口码 + 半径 = 声明幅度），每次出手由内核续期一个持续场。
        /// 按声明与端口判，不按部件 ID（FGR-EMG-013）。推斥 / 牵引与武器已有的击退 / 牵引读法是同一个效果（FG19A 第 3.2 节“现动词”列：fld.push = Knock、fld.pull = Pull），
        /// 读法已经在做的不再另开一个场（否则同一下推两次；推铲 / 震荡脉冲器的推残骸由击退读法 EmgShoveWrecks 执行）。
        /// </summary>
        public static CombatWeapon WithPartField(string partId, CombatWeapon w)
        {
            if (string.IsNullOrEmpty(partId))
            {
                return w;
            }
            // EMG2-RECL-01（FG19A comp_claw 行）：部件声明写 ent.wreck（拆解钳）：击毁后拆走残骸（只拆不修，内核 EmgPartSalvage），与回收修复共用同一条拆解规则
            w.ClawSalvage = (byte)(Emergence.EmgCatalog.PartWriteAmount("ent.wreck", Emergence.EmgRole.Modify, partId) > 0f ? 1 : 0);
            Emergence.EmgCompiled c = Emergence.EmgCatalog.Current;
            foreach (string port in FieldPorts)
            {
                float a = Emergence.EmgCatalog.PartWriteAmount(port, Emergence.EmgRole.Spawn, partId);
                if (!(a > 0f) || !c.PortIndexById.TryGetValue(port, out int pi))
                {
                    continue;
                }
                if ((port == "fld.push" && w.Reading.Knockback > 0f) || (port == "fld.pull" && w.Reading.PullStrength > 0f))
                {
                    continue;
                }
                w.FieldPort = (ushort)c.Ports[pi].Code;
                w.FieldRadius = a;
                return w;
            }
            return w;
        }

        private static readonly string[] FieldPorts = { "fld.corona", "fld.magnet", "fld.vortex", "fld.deflect", "fld.pull", "fld.push" };

        /// <summary>EMG2-PHS-01：把编好的相态规则（fg.TbPhaseRule）写进内核。表不合法时报错并保持内核缺省表（数值同 FG19B §3.3，不静默：Log.Error）。</summary>
        public static bool ApplyPhaseRules(CombatKernel kernel)
        {
            Emergence.EmgPhaseCatalog.Compiled c = Emergence.EmgPhaseCatalog.Current;
            if (kernel == null || !c.Ok)
            {
                foreach (string p in c.Problems)
                {
                    Log.Error("[EmgPhaseCatalog] " + p);
                }
                return false;
            }
            if (!kernel.SetPhaseRules(c.Rules))
            {
                Log.Error("[EmgPhaseCatalog] 内核拒绝了相态规则表（阈值 / 上限 / 退出不合法）");
                return false;
            }
            return true;
        }

        /// <summary>EMG2-RULE-01（FGR-EMG-088）：机器的“避开危险物质”教义开关（缺省开）。机器不在本地点返回 false。</summary>
        public bool SetMachineHazardAvoid(int logicId, bool on) =>
            !IsDisposed && _machineUnit.TryGetValue(logicId, out int unit) && Kernel.SetHazardAvoid(unit, on);

        public static bool ApplyMatters(CombatKernel kernel)
        {
            Emergence.EmgMatterCatalog.Compiled c = Emergence.EmgMatterCatalog.Current;
            if (kernel == null || !c.Ok)
            {
                foreach (string p in c.Problems)
                {
                    Log.Error("[EmgMatterCatalog] " + p);
                }
                return false;
            }
            if (!kernel.SetMatters(c.Rows))
            {
                Log.Error("[EmgMatterCatalog] 内核拒绝了物质表（数值越界）");
                return false;
            }
            return true;
        }

        /// <summary>
        /// EMG1-ENT-01（FGR-EMG-111）：把编好的实体档案（<see cref="Emergence.EmgEntityProfiles"/>）与动能 / 破片参数写进内核。表缺失或不合法时内核保留 FG19B 初值（已报错）。
        /// </summary>
        public static bool ApplyEntityProfiles(CombatKernel kernel)
        {
            Emergence.EmgEntityProfiles.Compiled c = Emergence.EmgEntityProfiles.Current;
            if (kernel == null || !c.Ok)
            {
                foreach (string p in c.Problems)
                {
                    Log.Error("[EmgEntityProfiles] " + p);
                }
                return false;
            }
            var rows = new List<EmgProfile>(c.Rows.Count);
            foreach (Emergence.EmgProfileRow r in c.Rows)
            {
                rows.Add(new EmgProfile
                {
                    Mass = r.Mass, Conductive = r.Conductive, Flammable = r.Flammable, Magnetic = r.Magnetic, ResistCold = r.ResistCold, ResistHeat = r.ResistHeat,
                    ResistElec = r.ResistElec, ResistCorrode = r.ResistCorrode, ResistMag = r.ResistMag, ResistHack = r.ResistHack, Brittle = r.Brittle,
                    Material = r.Material, Displace = r.Displace,
                });
            }
            EmgEntityParams d = EmgEntityParams.Default;
            var p0 = new EmgEntityParams
            {
                KineticProjectile = Emergence.EmgEntityProfiles.KineticOf("kinetic.projectile", d.KineticProjectile),
                KineticHeavy = Emergence.EmgEntityProfiles.KineticOf("kinetic.heavy", d.KineticHeavy),
                KineticBeam = Emergence.EmgEntityProfiles.KineticOf("kinetic.beam", d.KineticBeam),
                KineticMelee = Emergence.EmgEntityProfiles.KineticOf("kinetic.melee", d.KineticMelee),
                KineticDrone = Emergence.EmgEntityProfiles.KineticOf("kinetic.dronebullet", d.KineticDrone),
                KineticAura = Emergence.EmgEntityProfiles.KineticOf("kinetic.aura", d.KineticAura),
                KineticField = Emergence.EmgEntityProfiles.KineticOf("kinetic.field", d.KineticField),
                KineticFragment = Emergence.EmgEntityProfiles.KineticOf("kinetic.fragment", d.KineticFragment),
                KineticImpact = Emergence.EmgEntityProfiles.KineticOf("kinetic.impact", d.KineticImpact),
                FragCount = c.FragCount, FragDamage = c.FragDamage, FragSpeed = c.FragSpeed, FragRange = c.FragRange, FragThreshold = c.FragThreshold,
                EraFragCount = c.EraFragCount, EraFragDamage = c.EraFragDamage, EraFragSpeed = c.EraFragSpeed, EraFragRange = c.EraFragRange,
            };
            bool ok = kernel.SetEntityProfiles(rows, p0);
            if (ok)
            {
                // EMG2-MAT-01（DEBT-EMG1ENT01-07）：档案行稳定键（行 ID 的 FNV 哈希），快照 17 段 19 按它把旧档的档案下标挪到当前表
                var keys = new List<int>(c.Rows.Count);
                foreach (Emergence.EmgProfileRow r in c.Rows)
                {
                    keys.Add(StableKey(r.Id));
                }
                kernel.SetEntityProfileKeys(keys);
            }
            if (!ok)
            {
                Log.Error("[EmgEntityProfiles] 内核拒绝了实体档案（行数不足或数值越界），保留 FG19B 初值");
            }
            return ok;
        }

        /// <summary>EMG1-ENT-01：实体层开时给单位挂档案行（机器按底盘、敌人按材质；首领另一组）。实体层关时不写（EProfile 保持 −1，快照与哈希逐字不变）。</summary>
        private void AssignProfile(int unit, short profile, float massBonus = 0f)
        {
            if (_emgEntity && unit > 0 && profile >= 0)
            {
                Kernel.SetUnitProfile(unit, profile, MachineMass(Kernel, profile, massBonus));
            }
        }

        /// <summary>EMG1-FW-01（FGR-EMG-193 第 3 条）：机器质量 = 底盘档案质量 × (1 + 部件加成)；加成为 0 时返回 0（= 内核按档案推算，与 EMG1-ENT-01 逐字相同）。</summary>
        public static float MachineMass(CombatKernel kernel, short profile, float massBonus) =>
            massBonus > 0f && profile >= 0 ? kernel.EntityProfileAt(profile).Mass * (1f + massBonus) : 0f;

        /// <summary>EMG1-TRIG-01：把 fg.TbSubPayload 的 5 行写进内核（子形态码 = 下标）。没有表（自检夹具）时内核保留 FG19A 初值。</summary>
        public static void ApplyEmgSubForms(CombatKernel kernel)
        {
            foreach (Emergence.EmgSubFormRow s in Emergence.EmgCatalog.Current.SubForms)
            {
                kernel.SetEmgSubForm(s.Code, new EmgSubForm { Speed = s.Speed, Life = s.Life, LifeRatio = s.LifeRatio, Radius = s.Radius, RadiusRatio = s.RadiusRatio });
            }
        }

        public CombatWeapon WithProgram(BlueprintCircuitPreview p, CombatWeapon w) => WithProgram(p, w, null, out _, out _);

        /// <summary>同上；<paramref name="state"/> 给出时，接入口里正在冷却的核心固件不编进程序（FGR-SIG-033 声明轨：冷却中这条反应不发动）。</summary>
        public CombatWeapon WithProgram(BlueprintCircuitPreview p, CombatWeapon w, CampaignState state) => WithProgram(p, w, state, out _, out _);

        public CombatWeapon WithProgram(BlueprintCircuitPreview p, CombatWeapon w, out Emergence.EmgProgramResult program, out string noteKey) =>
            WithProgram(p, w, null, out program, out noteKey);

        /// <summary>登记进内核程序表（按完整字节去重，已有的返回原下标）。空程序返回 −1；表满 / 形状不合法也返回 −1（调用方给原因 <see cref="Emergence.EmgProgramCompiler.NoteTableFull"/>）。
        /// 放在桥接层：FG14 §5 硬约束 3，热更层只有 Campaign/Combat/ 能点名内核。</summary>
        public static int RegisterProgram(CombatKernel kernel, Emergence.EmgProgramResult r) =>
            r?.LegacyOps != null && r.LegacyOps.Count > 0 && kernel != null ? RegisterWithOps(kernel, r) : RegisterPlain(kernel, r);

        /// <summary>
        /// EMG4-CLEAN-01（FG-GAP-207 / 208）：带根节点读法行的程序——正序树尾段接 <see cref="Emergence.EmgProgramResult.LegacyOps"/>（正序序号），
        /// 逆序树尾段接同一组行、序号换成逆序后的位置（<see cref="Emergence.EmgProgramStep.Src"/>）。内核按完整字节去重，读法行不同的两套装配不会合并。
        /// </summary>
        private static int RegisterWithOps(CombatKernel kernel, Emergence.EmgProgramResult r)
        {
            var fwd = new List<EmgInstr>(r.KernelInstrs);
            fwd.AddRange(r.LegacyOps);
            if (r.Reverse == null || r.Reverse.IsEmpty)
            {
                return kernel.AddProgram(r.Program, r.KernelNodes, fwd);
            }
            var revOf = new Dictionary<int, int>();
            foreach (Emergence.EmgProgramStep s in r.Reverse.Steps)
            {
                if (s.Src >= 0)
                {
                    revOf[s.Src] = s.Ordinal;
                }
            }
            var rev = new List<EmgInstr>(r.Reverse.KernelInstrs);
            foreach (EmgInstr op in r.LegacyOps)
            {
                EmgInstr y = op;
                y.Ordinal = (byte)(revOf.TryGetValue(op.Ordinal, out int ro) ? ro : op.Ordinal);
                rev.Add(y);
            }
            return kernel.AddProgramPair(r.Program, r.KernelNodes, fwd, r.Reverse.Program, r.Reverse.KernelNodes, rev);
        }

        private static int RegisterPlain(CombatKernel kernel, Emergence.EmgProgramResult r) =>
            kernel == null || r == null || r.IsEmpty ? -1
            : r.Reverse != null && !r.Reverse.IsEmpty // EMG3-META-01（FGR-EMG-040 反转）：正序 / 逆序两棵树成对登记，逆序树在下一行
                ? kernel.AddProgramPair(r.Program, r.KernelNodes, r.KernelInstrs, r.Reverse.Program, r.Reverse.KernelNodes, r.Reverse.KernelInstrs)
                : kernel.AddProgram(r.Program, r.KernelNodes, r.KernelInstrs);

        /// <summary>程序的完整字节键（转发内核纯函数，与程序表去重同一把键；编译器拿它算程序签名）。</summary>
        public static string ProgramKey(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs) =>
            CombatKernel.ProgramKey(program, nodes, instrs);

        private static bool HasHeatSink(CampaignState state, int logicId)
        {
            if (state == null || !MachineLoadoutRegistry.IsRegistered(logicId))
            {
                return false;
            }
            MachineCombatResolution r = MachineLoadoutRegistry.ResolveForPilot(state, logicId, state.RandomSeed);
            return r.Success && r.Preview.HasHeatSinkStructure;
        }

        /// <summary>
        /// 装配预览 → 内核武器参数（Demo 规则的唯一翻译处）：
        /// 铸造重炮 = 两段式（1 秒瞄准线、3 秒冷却、55 基础伤害、积热 40、熔穿过载 +25 积热与 30% 穿甲、100 过热 / 60 恢复、散热 10（散热鳍 +5））；
        /// 其余 = 即时命中，伤害 = 装配编译出的 TotalNormalizedDamage；装了标记器命中打 10 秒标记；标记跳转 8 米内至多 2 个、每跳 ×0.6。
        /// FG2-FW-02：载体与固件读法由 <see cref="CarrierReadings.Build"/> 按“主组件的载体 × 生效固件的读法字段”查表翻译（<see cref="CombatWeapon.Reading"/>）；
        /// FG2-FW-02 新建的作战组件（格斗 / 无人机 / 力场 / 布区）用表里的基础伤害；即时命中武器也按固件积热（DEBT-FG1SIG06-02）。
        /// </summary>
        public static CombatWeapon MachineWeaponFrom(BlueprintCircuitPreview p) => MachineWeaponFrom(p, false, null);

        /// <summary>EMG4-CLEAN-01（FGR-EMG-019 阶段 4 结束口径）：战斗入口（机器装配、炮塔、试验场）——固件只按声明参数（fg.TbChannelDecl legacy 列）进基础读法，战斗不读 readFields；
        /// 有程序时读法由 <see cref="WithProgram(BlueprintCircuitPreview, CombatWeapon, CampaignState, out Emergence.EmgProgramResult, out string)"/> 按声明轨整套重建。
        /// 单参数重载保留旧 readFields 口径，只给装配预览（每发伤害 / 刷写预判）与 FgReadingMatrixSelfCheck 的旧读法对照用。</summary>
        public static CombatWeapon MachineWeaponFrom(BlueprintCircuitPreview p, bool suppressReaction) => MachineWeaponFrom(p, suppressReaction, Emergence.EmgCatalog.DeclLegacyOf);

        /// <summary>FG2-FW-02：机器的基础出手间隔（游戏秒，fg.TbHomeTuning combat.machine.attack_interval）——编队攻击命令的攻击间隔与即时命中武器的冷却同一个数
        /// （驻守开火的炮塔、直控蓄力门槛都按它 × 读法的出手间隔倍率）。</summary>
        public static float MachineAttackInterval => Tuning("combat.machine.attack_interval", 1.2f);

        /// <summary>EMGR-TRIG-01（DEBT-EMG1TRIG01-04，FG19A 第 2.1.1 节“每 0.5 秒一段作为一枚载荷”）：光束切段间隔（游戏秒，fg.TbEmgTuning emg.trig.beam_interval）。</summary>
        public static float BeamInterval => Mathf.Max(0.05f, Tuning("emg.trig.beam_interval", 0.5f));

        /// <summary>光束每段占一次机器出手的份额（段长 ÷ 机器出手间隔，0.5 / 1.2）：每段伤害、自身积热按它缩放，秒伤与每秒自身积热不变。
        /// FG15-BAL-01（FG-GAP-230）：补给炮塔的每段补给也按它缩（一段 = 一发的 0.42 份，每秒补给消耗与切段前相同，TurretService.BuildWeapon）。</summary>
        public static float BeamSegmentShare => BeamInterval / Mathf.Max(0.05f, MachineAttackInterval);

        /// <summary>FG2-FW-02（B13）：这套装配每发实际打出的基础伤害（与 <see cref="MachineWeaponFrom(BlueprintCircuitPreview)"/> 同源：新作战组件用表里的伤害、
        /// 重炮 55、连射器 / 切割束按电路编译伤害，再乘读法的伤害倍率；不含装甲 / 侧后 / 状态这些按目标结算的部分）。
        /// 电路编辑器、双态预览、远征预测、家园低威胁靶都读它，玩家看到的数就是内核打出的数。没有攻击出口为 0。</summary>
        public static float MachineHitDamage(BlueprintCircuitPreview p)
        {
            // 重炮不看电路出口（内核 FireCannon 也不看 HasOutput，与 Demo 一致）；其余武器没有攻击出口就打不出伤害。
            if (p == null || (!p.HasCannonPrimary && !p.HasCombatOutput))
            {
                return 0f;
            }
            CombatWeapon w = MachineWeaponFrom(p);
            float scale = w.Reading.DamageScale > 0f ? w.Reading.DamageScale : 1f;
            return Mathf.Max(0f, w.Damage) * scale;
        }

        /// <summary>FG15-BAL-01（FG-GAP-230）：这套装配是不是切段的光束（一次出手 = 一段，每 <see cref="BeamInterval"/> 秒一段）。</summary>
        public static bool IsBeamPreview(BlueprintCircuitPreview p) => p != null && !p.HasCannonPrimary && Emergence.EmgRuleCatalog.IsBeam(p.PrimaryId);

        /// <summary>FG15-BAL-01（FG-GAP-230，B13）：每次出手的积热，与 <see cref="MachineHitDamage(BlueprintCircuitPreview)"/> 同一口径——光束按段（热量预算 × 段份额，
        /// 与内核 <see cref="MachineWeaponFrom(BlueprintCircuitPreview)"/> 的 HeatPerShot 缩放同源），其余 = 热量预算。电路板、接入预览、双态差异都写它。</summary>
        public static float MachineHitHeat(BlueprintCircuitPreview p) => p == null ? 0f : IsBeamPreview(p) ? p.HeatBudget * BeamSegmentShare : p.HeatBudget;

        /// <summary>EMGR-TRIG-01：一次机器出手（<see cref="MachineAttackInterval"/>）折算的伤害——光束按段长缩过的每段伤害折回（÷ <see cref="BeamSegmentShare"/>），
        /// 其余武器 = <see cref="MachineHitDamage(BlueprintCircuitPreview)"/>。远征火力预测这类“按出手次数合计”的口径用它，不因切段把切割束算小。</summary>
        public static float MachineIntervalDamage(BlueprintCircuitPreview p)
        {
            float hit = MachineHitDamage(p);
            return p != null && !p.HasCannonPrimary && Emergence.EmgRuleCatalog.IsBeam(p.PrimaryId) ? hit / BeamSegmentShare : hit;
        }

        /// <summary><paramref name="suppressReaction"/>：FG1-SIG-03 核心固件冷却中——反应不发动（熔穿过载不额外积热、不穿甲；标记跳转不跳），其余参数不变。</summary>
        private static CombatWeapon MachineWeaponFrom(BlueprintCircuitPreview p, bool suppressReaction, Func<string, IReadOnlyList<(string Field, float Magnitude)>> fieldsOf)
        {
            var w = new CombatWeapon
            {
                Dissipation = FracturedCityLayout.WeaponHeatDissipationPerSecond,
                HeatSinkBonus = Emergence.EmgCatalog.HeatSinkBonus(p.StructureId, FracturedCityLayout.HeatSinkBonusDissipationPerSecond),
                OverheatAt = FracturedCityLayout.WeaponHeatOverheatThreshold,
                RecoverBelow = FracturedCityLayout.WeaponHeatRecoverThreshold,
                HasOutput = (byte)(p.HasCombatOutput ? 1 : 0),
                TargetMode = CombatTargetMode.Nearest,
            };
            if (p.HasCannonPrimary)
            {
                w.Mode = CombatWeaponMode.Cannon;
                w.Range = FracturedCityLayout.CannonRange;
                bool hasHeavy = CarrierReadings.TryGetComponent(p.PrimaryId, out GameConfig.fg.CombatComponent heavyComp);
                w.Damage = hasHeavy && heavyComp.Damage > 0f ? heavyComp.Damage : FracturedCityLayout.CannonBaseDamage;
                w.Cooldown = FracturedCityLayout.CannonCooldownSeconds;
                w.AimSeconds = FracturedCityLayout.CannonAimSeconds;
                ApplyMarkerSpec(p, ref w);
                // FG1-SIG-06（FGR-SIG-061）：信号裸跑未破解固件时积热 ×1.5（编译结果里的倍率，与双态预览的热量预算同一个数）。
                float rawHeat = p.RawHeatMultiplier > 0f ? p.RawHeatMultiplier : 1f;
                // FG2-FW-01（FGR-FW-001“热量”）：生效固件自己的每发积热（表 heat 列）叠在基础积热上，与热量预算同一规则。
                w.HeatPerShot = (FracturedCityLayout.CannonBaseHeatPerShot + Mathf.Max(0f, p.FirmwareHeatPerShot)) * rawHeat;
                // EMG2-REACT-01（FG19B §4.1 A2）：P03 开火时成立 → 开火者代价 cost.heat 取代写 en.heat 固件的表值热量（OverloadExtraHeat = 代价 − 被取代的表值，内核只在反应未被压住时加）；
                // 被压住（冷却中 / 已发动）时回到表值。旧“额外穿甲 +30%”退役（PierceBonus = 0）。
                w.OverloadExtraHeat = Emergence.EmgRuleCatalog.CostRuleApplies(p.PrimaryId, p.FirmwareIds, out float replacedHeat, out float costHeat)
                    ? (costHeat - replacedHeat) * rawHeat : 0f;
                w.PierceBonus = 0f;
                w.Reaction = !suppressReaction && p.ReactionId == MechanicalReactionCatalog.ReactionMeltOverloadId ? CombatReaction.MeltOverload : CombatReaction.None;
                // FG2-FW-02：重炮是射弹载体；基础伤害按组件表（表值为 0 则沿用重炮默认 55，不经电路编译），“伤害倍率”读法（电容蓄力）按表乘上。
                w.BeamHit = (byte)(Emergence.EmgRuleCatalog.IsBeam(p.PrimaryId) ? 1 : 0);
                w.Reading = CarrierReadings.Build(p.PrimaryId, p.UtilityId, p.ChassisId, ReadingFirmware(p), false, null, fieldsOf);
                w.FuseTrace = FuseTraceOf(p);
                return w;
            }
            w.Mode = CombatWeaponMode.Instant;
            // FG2-FW-02：新建作战组件用表里的基础伤害；Demo 的连射器 / 切割束仍按电路编译伤害（固件的能量改动已经算在里面）。
            bool fixedDamage = CarrierReadings.TryGetComponent(p.PrimaryId, out GameConfig.fg.CombatComponent comp) && comp.Damage > 0f;
            w.Damage = fixedDamage ? comp.Damage : Mathf.Max(0f, p.TotalNormalizedDamage);
            w.Range = FracturedCityLayout.DirectAttackRange;
            // FG2-FW-02：即时命中武器也有自己的冷却（与编队攻击间隔同一个数）——驻守开火的炮塔按它出手，蓄力读法（电容蓄力）按它 × 倍率蓄满。
            w.Cooldown = MachineAttackInterval;
            ApplyMarkerSpec(p, ref w);
            // DEBT-FG1SIG06-02：即时命中武器也按生效固件积热（与热量预算同一个数；裸跑 ×1.5），过热停火、降到恢复线以下再开火。
            float rawHeatI = p.RawHeatMultiplier > 0f ? p.RawHeatMultiplier : 1f;
            w.HeatPerShot = Mathf.Max(0f, p.FirmwareHeatPerShot) * rawHeatI;
            w.BeamHit = (byte)(Emergence.EmgRuleCatalog.IsBeam(p.PrimaryId) ? 1 : 0);
            w.Reading = CarrierReadings.Build(p.PrimaryId, p.UtilityId, p.ChassisId, ReadingFirmware(p), !fixedDamage, null, fieldsOf);
            // EMG1-CHAIN-01（FGR-EMG-084 / 019 同一 owner 单轨）：触发这条装配反应的固件已走声明轨（它的 grm.mod.chain“只跳已标记”在程序里跳、在内核计数），
            // 旧装配反应对同一武器不再结算跳转与计数——同一次跳转不计两次。没走声明轨（emg.stage = 0 的正式流程）逐字同旧。
            // EMG2-REACT-01（FGR-EMG-021 豁免撤销）：标记跳转只由固件“以 evt.marked 为条件写 grm.mod.chain”的只跳已标记连锁产生（内核 EmgMarkJumpReact 计数），
            // 武器上不再挂旧装配反应 MarkJump（旧 DetectMarkJump 配对已删）。
            // EMG1-FW-01（DEBT-EMG1TRIG01-03）：没有攻击出口、主组件声明了 prop.integrity modify（修复友军，FG19A comp_repairbeam 行）→ 修复出口：只对己方出手、命中 = 修复。
            // 按声明（端口 + 角色 + 幅度，声明已生效）判，不按组件 ID；emg.stage = 0 时声明不生效，逐字同旧（没有出口）。
            if (!p.HasCombatOutput && !string.IsNullOrEmpty(p.PrimaryId))
            {
                Emergence.EmgCatalog.PartPropModify("prop.integrity", p.PrimaryId, null, null, out float heal); // 取未封顶的声明幅度（prop.* 合计上限只管装配加成，不截修复量）
                if (heal > 0f)
                {
                    w.HasOutput = CombatConst.OutputRepair;
                    w.Damage = Mathf.Max(0f, Tuning("emg.repair.hp_per_shot", 10f)) * heal;
                    w.Range = Mathf.Max(0.5f, Tuning("emg.repair.range", 8f));
                }
            }
            if (w.BeamHit != 0)
            {
                // EMGR-TRIG-01（DEBT-EMG1TRIG01-04，FG19A:348 / :371）：光束每 emg.trig.beam_interval 一段，一段 = 一次出手 = 一枚载荷（命中注热每段照表 20）；
                // 每段伤害与自身积热按段长 ÷ 机器出手间隔缩放，秒伤与每秒自身积热不变。重型射弹分支不可能是光束（细分 heavy ≠ beam），只在这里切段
                float share = BeamSegmentShare;
                w.Cooldown = BeamInterval;
                w.Damage *= share;
                w.HeatPerShot *= share;
            }
            w.FuseTrace = FuseTraceOf(p);
            return w;
        }

        /// <summary>按功能组件写 <c>evt.marked emit</c> 声明配置标记时长与群体半径（param2）；声明未生效（emg.stage = 0）时回退旧轨。</summary>
        private static void ApplyMarkerSpec(BlueprintCircuitPreview p, ref CombatWeapon w)
        {
            if (Emergence.EmgCatalog.PartDeclAmount(p.UtilityId, "evt.marked", Emergence.EmgDirs.Write, Emergence.EmgRole.Emit, out float markDecl, out float markRadius)
                && markDecl > 0f)
            {
                w.MarkSeconds = markDecl;
                w.MarkRadius = Mathf.Max(0f, markRadius);
                return;
            }
            if (p.HasMarkerFunction && !Emergence.EmgCatalog.IsOwnerOnDeclTrack(p.UtilityId))
            {
                w.MarkSeconds = FracturedCityLayout.EnemyMarkDurationSeconds;
                w.MarkRadius = 0f;
            }
        }

        /// <summary>FG2-E2E-01（FG-GAP-043）：这套装配的生效固件里有引信类（按表 category 列，不按 ID 写特例）→ 开火带引信弹迹与炮口装定闪光。
        /// 与机身形变同一个“生效固件”集合（<see cref="BlueprintCircuitPreview.FirmwareIds"/>：AI 本地配置或接入时插进接入口的都算）。</summary>
        public static byte FuseTraceOf(BlueprintCircuitPreview p)
        {
            if (p?.FirmwareIds == null)
            {
                return 0;
            }
            foreach (string fw in p.FirmwareIds)
            {
                if (!string.IsNullOrEmpty(fw) && FirmwareKinds.CategoryOf(fw) == FirmwareCategory.Fuse)
                {
                    return 1;
                }
            }
            return 0;
        }

        /// <summary>FG2-FW-02：参与普通读法的固件——具名反应的触发固件（熔穿过载 ← 过载、标记跳转 ← 标记跳转）在这套装配上由反应取代它的普通读法
        /// （反应冷却中也不回退成普通读法，与“冷却中不发动”一致）。</summary>
        public static IReadOnlyList<string> ReadingFirmware(BlueprintCircuitPreview p)
        {
            string trigger = MechanicalReactionCatalog.TriggerFirmwareOf(p.ReactionId, p.FirmwareIds);
            if (trigger == null || p.FirmwareIds == null)
            {
                return p.FirmwareIds;
            }
            var list = new List<string>(p.FirmwareIds.Length);
            foreach (string f in p.FirmwareIds)
            {
                if (f != trigger)
                {
                    list.Add(f);
                }
            }
            return list;
        }

        /// <summary>武器表去重：同样的参数只占一行（机器反复进出、装配反复刷新不会让表无限增长）。</summary>
        public int WeaponIndex(in CombatWeapon w)
        {
            // FG2-FW-02：键取武器参数的完整字节（含读法），新增字段自动算进去——不会把两套不同读法的武器并成一行。
            string key = CombatKernel.WeaponKey(w);
            if (_weaponIndex.TryGetValue(key, out int idx) && Kernel.TryGetWeapon(idx, out CombatWeapon existing) && existing.Equals(w))
            {
                return idx;
            }
            idx = Kernel.AddWeapon(w);
            _weaponIndex[key] = idx;
            return idx;
        }

        private readonly Dictionary<string, int> _profileIndex = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>行为参数表去重。</summary>
        public int ProfileIndex(in CombatBehaviorProfile p)
        {
            // FG10-FAC-01（审查修复）：键取行为参数的完整字节（与武器表同一做法）——此前逐字段拼键，FG10 的澄净参数（喷淋 / 枢轴 / 自爆 / 分裂 / 飞行 / 抗性 / 免疫位）
            // 全不在键里，同一种单位的绝缘 / 不绝缘、精英 / 普通、不同难度会并成一行。命中后再比一次整行，防内核表被重建后下标错位。
            string key = CombatKernel.ProfileKey(p);
            if (_profileIndex.TryGetValue(key, out int idx) && Kernel.TryGetProfile(idx, out CombatBehaviorProfile existing) && existing.Equals(p))
            {
                return idx;
            }
            idx = Kernel.AddProfile(p);
            _profileIndex[key] = idx;
            return idx;
        }

        // ─────────────────────────────── 敌人 ───────────────────────────────

        /// <summary>把一个具名敌人记录放进内核（进场 / 首领初始化 / 召唤 / 读档重建）。<paramref name="template"/> 由地点的 Demo 内容翻译给出。</summary>
        public int SpawnEnemy(RegionEnemyRecord rec, CombatSpawn template)
        {
            if (rec == null || IsDisposed)
            {
                return 0;
            }
            if (_enemyUnit.TryGetValue(rec.EnemyInstanceId, out int existing) && Kernel.Exists(existing))
            {
                return existing;
            }
            template.ExtKey = KeyIndex(rec.EnemyInstanceId);
            template.Position = new double2(rec.Position.x, rec.Position.y);
            template.Health = rec.Health;
            template.MaxHealth = rec.MaxHealth;
            template.Cycle = rec.CycleCooldownRemaining;
            template.Secondary = rec.SecondaryTimer;
            if (!rec.IsAlive)
            {
                template.Flags &= ~(CombatUnitFlags.Alive | CombatUnitFlags.Targetable);
            }
            int unit = Kernel.Spawn(template);
            if (_emgEntity && Content.EnemyDefs.TryGet(rec.EnemyTypeId, out GameConfig.fg.MechEnemy def))
            {
                // EMG1-ENT-01（FGR-EMG-111）：敌人按表里的 material 列取档案行；外部血量单位（首领）用首领组（质量 200、不位移）。
                AssignProfile(unit, Emergence.EmgEntityProfiles.ForEnemy(def.Material, (template.Flags & CombatUnitFlags.ExternalHealth) != 0));
            }
            _enemyUnit[rec.EnemyInstanceId] = unit;
            _unitEnemy[unit] = rec.EnemyInstanceId;
            MarkMirrorsDirty(); // FG11-FAC-01：镜像体名单
            return unit;
        }

        public void RemoveEnemy(string enemyInstanceId)
        {
            if (enemyInstanceId == null || !_enemyUnit.TryGetValue(enemyInstanceId, out int unit))
            {
                return;
            }
            Sync?.Unbind(unit);
            Kernel?.Despawn(unit);
            _enemyUnit.Remove(enemyInstanceId);
            _unitEnemy.Remove(unit);
            MarkMirrorsDirty();
        }

        private int KeyIndex(string key)
        {
            if (_keyIndex.TryGetValue(key, out int i))
            {
                return i;
            }
            i = _keys.Count;
            _keys.Add(key);
            _keyIndex[key] = i;
            return i;
        }

        public bool TryGetEnemyUnit(string enemyInstanceId, out int unitId)
        {
            unitId = 0;
            return enemyInstanceId != null && (_enemyUnit.TryGetValue(enemyInstanceId, out unitId) || TryGetSeizedHostileUnit(enemyInstanceId, out unitId));
        }

        public bool TryGetEnemyOfUnit(int unitId, out string enemyInstanceId) => _unitEnemy.TryGetValue(unitId, out enemyInstanceId);

        public IEnumerable<string> EnemyIds => _enemyUnit.Keys;

        public bool TryGetEnemyPosition(string enemyInstanceId, out Vector2 position)
        {
            if (TryGetEnemyUnit(enemyInstanceId, out int unit) && Kernel.TryGetPosition(unit, out double2 p))
            {
                position = new Vector2((float)p.x, (float)p.y);
                return true;
            }
            position = default;
            return false;
        }

        public bool IsEnemyAlive(string enemyInstanceId) => TryGetEnemyUnit(enemyInstanceId, out int unit) && Kernel.IsAlive(unit);

        /// <summary>血量真相在记录里的敌人（首领）结算后回写镜像；也用于首领重置、记录被其它系统改写后。</summary>
        public void SyncEnemyFromRecord(RegionEnemyRecord rec)
        {
            if (rec != null && TryGetEnemyUnit(rec.EnemyInstanceId, out int unit))
            {
                Kernel.SetHealth(unit, rec.Health, rec.MaxHealth, rec.IsAlive);
            }
        }

        /// <summary>把内核里的敌人实时状态写回记录（位置、行为计时；内核扣血、仍存活的敌人还有血量）。
        ///
        /// 记录的“存活 → 阵亡”只由 Killed 事件翻转（<see cref="CombatSiteRules.OnEnemyKilled"/>：清除、掉落、击毁反馈），这里不翻：
        /// 每步玩法事件有上限（combat.events.gameplay_per_step），大量同时阵亡时一部分 Killed 还在队列里；若在存档写回时先把记录写成阵亡，
        /// 这些事件稍后（或读档后）结算时会被当成重复而跳过，掉落与反馈就丢了。队列随内核快照进存档，读档后照常结算；
        /// 地点卸载 / 撤离前由 <see cref="FlushPendingEvents"/> 排空。</summary>
        public void ExportEnemies(CampaignState state)
        {
            if (state?.RegionEnemies == null || IsDisposed)
            {
                return;
            }
            foreach (RegionEnemyRecord rec in state.RegionEnemies)
            {
                if (rec == null || !TryGetEnemyUnit(rec.EnemyInstanceId, out int unit) || !Kernel.TryGetUnit(unit, out CombatUnitView v))
                {
                    continue;
                }
                rec.Position = new Vector2((float)v.Position.x, (float)v.Position.y);
                rec.CycleCooldownRemaining = v.Cycle;
                rec.SecondaryTimer = v.Secondary;
                if ((v.Flags & CombatUnitFlags.ExternalHealth) == 0 && rec.IsAlive && v.Alive)
                {
                    rec.Health = v.Health;
                }
            }
        }

        /// <summary>内核队列里还没结算的玩法事件条数（大量同时阵亡时可能跨几步）。</summary>
        public int PendingGameplayEvents => IsDisposed ? 0 : Kernel.GameplayPending;

        /// <summary>
        /// 把积压的玩法事件全部结算（地点卸载 / 撤离前调用：内核随后释放，队列不能跟着丢）。每轮至多 <see cref="MaxEventsPerStep"/> 条，
        /// 与步内结算同一条路径；结算里产生的新事件也一并排空。只在卸载时发生，O(积压数)。返回处理的轮数。
        /// 存档时不调用：队列随快照进存档，保证“存档不改变结果”。
        /// </summary>
        public int FlushPendingEvents()
        {
            int rounds = 0;
            if (!IsDisposed)
            {
                Kernel.ExpireAllHijacks(); // EMG4-HIJ-01：劫持中的单位按期满结算（掉落 / 击杀只结算一次），不随卸载原样复活
            }
            while (!IsDisposed && Kernel.GameplayPending > 0 && rounds < 100000)
            {
                ProcessEvents();
                rounds++;
            }
            return rounds;
        }

        /// <summary>敌人标记（Demo 的 MarkedEnemies / MarkedMachines 记录）写回：内核是真相，记录是存档与离线查询用的镜像。</summary>
        public void ExportMarks(RegionRecord region, double now)
        {
            if (region == null || IsDisposed)
            {
                return;
            }
            var enemyMarks = new List<MarkedEnemyRecord>();
            foreach (KeyValuePair<string, int> kv in _enemyUnit)
            {
                if (Kernel.TryGetUnit(kv.Value, out CombatUnitView v) && v.MarkedUntil > now && v.Alive)
                {
                    enemyMarks.Add(new MarkedEnemyRecord { EnemyInstanceId = kv.Key, ExpireAtPlaySeconds = (float)v.MarkedUntil });
                }
            }
            enemyMarks.Sort((a, b) => string.CompareOrdinal(a.EnemyInstanceId, b.EnemyInstanceId));
            region.MarkedEnemies = enemyMarks.ToArray();
            var machineMarks = new List<MarkedMachineRecord>();
            foreach (KeyValuePair<int, int> kv in _machineUnit)
            {
                if (Kernel.TryGetUnit(kv.Value, out CombatUnitView v) && v.MarkedUntil > now && v.Alive)
                {
                    machineMarks.Add(new MarkedMachineRecord { MachineLogicId = kv.Key, ExpireAtPlaySeconds = (float)v.MarkedUntil });
                }
            }
            machineMarks.Sort((a, b) => a.MachineLogicId.CompareTo(b.MachineLogicId));
            region.MarkedMachines = machineMarks.ToArray();
        }

        /// <summary>从记录导入标记（没有内核快照、按记录重建时）。</summary>
        public void ImportMarks(RegionRecord region)
        {
            if (region == null || IsDisposed)
            {
                return;
            }
            if (region.MarkedEnemies != null)
            {
                foreach (MarkedEnemyRecord m in region.MarkedEnemies)
                {
                    if (m != null && TryGetEnemyUnit(m.EnemyInstanceId, out int unit))
                    {
                        Kernel.SetMarkedUntil(unit, m.ExpireAtPlaySeconds);
                    }
                }
            }
            if (region.MarkedMachines != null)
            {
                foreach (MarkedMachineRecord m in region.MarkedMachines)
                {
                    if (m != null && _machineUnit.TryGetValue(m.MachineLogicId, out int unit))
                    {
                        Kernel.SetMarkedUntil(unit, m.ExpireAtPlaySeconds);
                    }
                }
            }
        }

        // ─────────────────────────────── 寻路（FG0-ARCH-06）───────────────────────────────

        /// <summary>本地点在星球格网上、移动走层级寻路（家园）。</summary>
        public bool NavEnabled => !IsDisposed && Kernel.Config.NavEnabled != 0;
        public bool NavBound => !IsDisposed && Kernel.NavBound;

        /// <summary>绑定寻路内核的镜像（碰撞、路线失效检查读它）。</summary>
        public void BindNav(NavKernel nav)
        {
            if (!IsDisposed && nav != null && !nav.IsDisposed)
            {
                Kernel.BindNav(nav.Mirror);
                _navBlockSig = 0u; // 新镜像没有覆盖格：有阻路斑块时下一步重放（读档后同一路径）
            }
        }

        private uint _navBlockSig;
        private readonly System.Collections.Generic.List<Unity.Mathematics.float3> _navBlockCircles = new System.Collections.Generic.List<Unity.Mathematics.float3>(8);

        /// <summary>
        /// EMG2-PERSIST-01（FG19 第 5.3 节，ADR ⑯，DEBT-EMG2MAT01-06 / DEBT-EMG2REACT01-07）：阻路斑块集合变了才把覆盖格推进寻路镜像（每步一次 O(1) 比较，只在长期留存且有镜像的地点）。
        /// 覆盖格不进存档：快照里的阻路斑块读回来后，这里第一步就重放。
        /// </summary>
        private void SyncNavBlocks()
        {
            if (!Kernel.PersistSite || !Nav.NavService.IsBound || Kernel.BlockSig == _navBlockSig)
            {
                return;
            }
            _navBlockSig = Kernel.BlockSig;
            Kernel.CollectBlockCircles(_navBlockCircles);
            Nav.NavService.SyncDynamicBlocks(_navBlockCircles);
        }

        private CampaignState _scorchState;
        private int _scorchRevision = -1;
        private readonly System.Collections.Generic.List<Unity.Mathematics.float3> _scorchCircles = new System.Collections.Generic.List<Unity.Mathematics.float3>(8);

        /// <summary>
        /// EMG4-TER-02（FG19B V03，FGR-EMG-153“下一场战斗载入时转为长期标记”）：家园内核的焦土圈跟战役存档里的焦土战痕走——每步一次 O(1) 版本号比较，
        /// 战痕变了（新写、合并、清除、读档换了一局）才 O(战痕数 ≤ 64) 重写。远征 / 室内地点没有家园格网，不写。
        /// </summary>
        private void SyncScorchGround()
        {
            if (!Kernel.PersistSite)
            {
                return;
            }
            CampaignState state = Nav.NavService.BoundState;
            if (ReferenceEquals(state, _scorchState) && Emergence.GroundMarkService.Revision == _scorchRevision)
            {
                return;
            }
            _scorchState = state;
            _scorchRevision = Emergence.GroundMarkService.Revision;
            Emergence.GroundMarkService.CollectScorch(state, _scorchCircles);
            Kernel.SetScorchGround(_scorchCircles);
        }

        private Grid.HomeGridMap _meltMap;
        private int _meltEdit = -1;
        private readonly System.Collections.Generic.List<Unity.Mathematics.int4> _meltEdits = new System.Collections.Generic.List<Unity.Mathematics.int4>(16);
        private readonly System.Collections.Generic.List<Unity.Mathematics.float3> _meltCells = new System.Collections.Generic.List<Unity.Mathematics.float3>(16);

        /// <summary>
        /// EMG4-TER-01 修复轮 1（FGR-EMG-152 / B25）：家园的可熔判断跟当前地形走——玩家改过地形的格（拆完的废墟变空地等）作为逐格覆盖写进内核，
        /// 内核先查覆盖再回退生成采样。每步一次 O(1) 版本号比较；地形真的改了才 O(已修改区块格数) 重收集（与底图重画同一个入口）。
        /// </summary>
        private void SyncMeltOverrides()
        {
            if (!Kernel.PersistSite || Kernel.Config.EmgMeltCodes == 0ul)
            {
                return;
            }
            Grid.HomeGridMap map = Grid.HomeGridService.BoundMap(Nav.NavService.BoundState);
            if (map == null || (ReferenceEquals(map, _meltMap) && map.TerrainEditRevision == _meltEdit))
            {
                return;
            }
            _meltMap = map;
            _meltEdit = map.TerrainEditRevision;
            map.CollectCellOverrides(_meltEdits);
            _meltCells.Clear();
            ulong codes = Kernel.Config.EmgMeltCodes;
            foreach (Unity.Mathematics.int4 e in _meltEdits)
            {
                if (e.z >= 0 && e.z < 64) // 255 = 只改了污染，地形沿用生成采样
                {
                    bool melt = (codes & (1ul << e.z)) != 0ul;
                    // EMG4-TER-02：可熔性与生成基线相同的格不写覆盖（空地上的焦土 / 玻化地面 / 冻土），内核覆盖表不随战痕膨胀
                    if (map.TryGetBaseTerrain(new Grid.GridCell(e.x, e.y), out byte baseCode) && baseCode < 64 && melt == ((codes & (1ul << baseCode)) != 0ul))
                    {
                        continue;
                    }
                    _meltCells.Add(new Unity.Mathematics.float3(e.x, e.y, melt ? EmgPitConst.CellMeltable : EmgPitConst.CellNotMeltable));
                }
            }
            Kernel.SetMeltGround(_meltCells);
        }

        public void UnbindNav()
        {
            if (!IsDisposed)
            {
                Kernel.UnbindNav();
            }
        }

        /// <summary>寻路内核把本批结果交给本地点的单位（AOT，O(1) 次调用）。</summary>
        public int DeliverRoutes(NavKernel nav, int ownerTag) => IsDisposed || nav == null ? 0 : nav.DeliverCombat(Kernel, ownerTag);

        /// <summary>本步新发出的寻路请求整体转交寻路内核（AOT，O(1) 次调用）。</summary>
        public int CollectNavRequests(NavKernel nav, int ownerTag, long tick) => IsDisposed || nav == null ? 0 : nav.CollectFromCombat(Kernel, ownerTag, tick);

        /// <summary>只读拷贝本步待发寻路请求的起终点格（x=startX, y=startY, z=goalX, w=goalY），供 NavService 预推 GenV6 走廊区块。</summary>
        public int PeekNavRequestEndpoints(System.Collections.Generic.List<Unity.Mathematics.int4> outPairs) =>
            IsDisposed ? 0 : Kernel.PeekNavRequestEndpoints(outPairs);

        /// <summary>只读收集全部存活的地面可移动单位位置，供 TerrainV6ObstacleBridge 解耦相机视锥同步障碍圆。</summary>
        public int CollectActiveGroundUnitPositions(System.Collections.Generic.List<Unity.Mathematics.float2> outPositions) =>
            IsDisposed ? 0 : Kernel.CollectActiveGroundUnitPositions(outPositions);

        /// <summary>地形变化后：剩余路线被挡的单位重新要路线。</summary>
        public int InvalidateBlockedRoutes() => IsDisposed ? 0 : Kernel.InvalidateBlockedRoutes();

        /// <summary>寻路快照读不了时：所有在等路线的单位重新发请求（不会永远等下去）。</summary>
        public int ReissueAwaitingRoutes() => IsDisposed ? 0 : Kernel.ReissueAwaiting();

        public bool TryGetNavState(int unitId, out CombatNavState state, out NavFailReason fail)
        {
            state = CombatNavState.None;
            fail = NavFailReason.None;
            return !IsDisposed && Kernel.TryGetNavState(unitId, out state, out fail);
        }

        /// <summary>沿路线剩余的长度（米）；不在沿路线走返回 -1（赶路看门狗按它判断“有没有在推进”，绕路时直线距离会变大）。</summary>
        public double RemainingRoute(int unitId) => IsDisposed ? -1 : Kernel.RemainingRoute(unitId);

        /// <summary>剩余路线（从下一个路点起，末项 = 终点），画路线指示用。</summary>
        public int CopyRoute(int unitId, List<double2> into)
        {
            if (IsDisposed)
            {
                into.Clear();
                return 0;
            }
            return Kernel.CopyRoute(unitId, into);
        }

        // ─────────────────────────────── 步与事件 ───────────────────────────────

        /// <summary>一个模拟步：内核一步 + 排空事件。<paramref name="time"/> = 这一步开始时的游戏秒。</summary>
        public void Step(float dt, double time)
        {
            if (IsDisposed)
            {
                return;
            }
            if (ReactionRevision != NamedReactionCatalog.Revision)
            {
                ConfigureReactions();
            }
            if (_emgEntity)
            {
                SyncMeltOverrides(); // EMG4-TER-01 修复轮 1：本步结算前同步家园改过的地形
                SyncScorchGround(); // EMG4-TER-02：存档里的焦土战痕 → 内核焦土圈（O(1) 版本比较）
            }
            Kernel.Step(dt, time);
            WatchEmgBus();
            if (_emgEntity)
            {
                WatchWrecks(); // EMG1-ENT-01
                WatchPatches(); // EMG2-MAT-01
                SyncNavBlocks(); // EMG2-PERSIST-01
                WatchPits(); // EMG4-TER-01
            }
            WatchFields(); // EMG2-FLD-01
            ProcessEvents();
            // FG2-FW-04：反应反馈与伤害归因（按内核累计计数的增量，O(反应条数)；与是否观察无关的部分照常结算）。
            ReactionFeedback.Process(this, CampaignSession.Current);
        }

        /// <summary>FG2-FW-04：反馈进给的基线（<see cref="ReactionFeedback"/> 专用）。</summary>
        public ReactionFeedCursor FeedCursor { get; } = new ReactionFeedCursor();

        /// <summary>FG2-FW-04：具名敌人的类型内容 ID（反应日志显示敌人名）；查不到返回 null。</summary>
        public string EnemyTypeOf(CampaignState state, string enemyInstanceId)
        {
            if (!TryGetEnemyUnit(enemyInstanceId, out int unit))
            {
                return null;
            }
            return FindEnemyRecord(state, unit)?.EnemyTypeId;
        }

        /// <summary>
        /// 排空至多 <see cref="MaxEventsPerStep"/> 条玩法事件与本批提示事件，按序号合并后逐条结算。即时开火之后也调用。
        /// FG6-DEF-01 审查修复（P0：玩法事件永不丢弃，CombatTypes 玩法事件约定）：事件结算里的规则回调可能再触发一次即时开火 / 伤害
        /// （<see cref="TryFireAtEnemy"/> / <see cref="TryDamageEnemy"/> / 炮塔开火都会接着调本方法）。重入时不再在这里排空——
        /// 那会清掉外层正在遍历的同一批（<see cref="_merge"/>），外层后面的事件丢失、内层的事件被处理两次；改为记下“还有新事件”，
        /// 由外层这一批处理完后再排一遍（至多 <see cref="MaxDrainPasses"/> 遍）。自动交战请求（<see cref="CombatEventKind.EngageRequest"/>）
        /// 本身要同步开火并当场拿到命中结果，所以延后到这一轮全部处理完、不在遍历中时再交给规则（<see cref="RunDeferredEngage"/>）。
        /// </summary>
        public void ProcessEvents()
        {
            if (IsDisposed)
            {
                return;
            }
            // EMG1-TRIG-01：第一次有触发器放出子载荷（内核计数，O(1)；引导内容归 FG15-UX-04）。
            if (!_emgTriggerHookRaised && Kernel.EmgBusStats.Splits > 0)
            {
                _emgTriggerHookRaised = true;
                GuidanceHooks.Raise(GuidanceHooks.EmgFirstTrigger);
            }
            // EMG2-MAT-01：第一次出现物质斑块（内核计数，O(1)；引导内容归 FG15-UX-04）。
            // EMG3-SQD-01：第一次有中继转发 / 信号脉冲送达（内核计数，O(1)；引导内容归 FG15-UX-04）。
            if (!_emgRelayHookRaised && (Kernel.EmgBusStats.RelayForwarded > 0 || Kernel.EmgBusStats.PingsDelivered > 0))
            {
                _emgRelayHookRaised = true;
                GuidanceHooks.Raise(GuidanceHooks.EmgFirstRelay);
            }
            if (!_emgMatterHookRaised && Kernel.PatchStats.PatchesBorn > 0)
            {
                _emgMatterHookRaised = true;
                GuidanceHooks.Raise(GuidanceHooks.EmgFirstMatter);
            }
            RaiseMatterCues(GameLogic.Campaign.WorldSim.WorldView.IsObserved(SiteId));
            if (_processing)
            {
                _drainAgain = true;
                return;
            }
            _processing = true;
            LastEventsProcessed = 0;
            LastEventsMs = 0;
            try
            {
                int passes = 0;
                do
                {
                    _drainAgain = false;
                    ProcessBatch();
                    passes++;
                }
                while (_drainAgain && !IsDisposed && passes < MaxDrainPasses);
                LastDrainPasses = passes;
            }
            finally
            {
                _processing = false;
            }
            RunDeferredEngage();
        }

        /// <summary>一次排空里最多再排几遍（重入记下的新事件；超过的留给下一次排空，不丢）。</summary>
        private const int MaxDrainPasses = 4;

        private bool _processing;
        private bool _drainAgain;
        private bool _runningDeferred;
        private readonly List<int> _deferredEngage = new List<int>(4);
        private readonly List<int> _engageScratch = new List<int>(4);

        /// <summary>自检读：最近一次排空走了几遍（重入时 &gt; 1）。</summary>
        public int LastDrainPasses { get; private set; }

        /// <summary>自检读：累计延后结算的自动交战请求数。</summary>
        public long DeferredEngageCount { get; private set; }

        /// <summary>
        /// 延后的自动交战请求：这一轮事件全部处理完后逐条交给规则（规则里同步开火 → 本方法外的 <see cref="ProcessEvents"/> 正常排空、拿到命中结果）。
        /// 结算中又产生的请求（极少）接着处理，至多 <see cref="MaxDrainPasses"/> 轮，剩下的留到下一次排空。O(请求数)。
        /// </summary>
        private void RunDeferredEngage()
        {
            if (_runningDeferred || _deferredEngage.Count == 0)
            {
                return;
            }
            _runningDeferred = true;
            try
            {
                int rounds = 0;
                while (_deferredEngage.Count > 0 && !IsDisposed && rounds++ < MaxDrainPasses)
                {
                    _engageScratch.Clear();
                    _engageScratch.AddRange(_deferredEngage);
                    _deferredEngage.Clear();
                    for (int i = 0; i < _engageScratch.Count; i++)
                    {
                        try
                        {
                            Rules?.OnEngageRequest(this, _engageScratch[i]);
                        }
                        catch (Exception e)
                        {
                            Log.Error($"[CombatSite] {SiteId} 结算自动交战（机器 {_engageScratch[i]}）异常：{e}");
                        }
                    }
                }
            }
            finally
            {
                _runningDeferred = false;
            }
        }

        private void ProcessBatch()
        {
            _watch.Restart();
            CombatEvent[] drained = Kernel.DrainGameplay(MaxEventsPerStep, out int count);
            _merge.Clear();
            for (int i = 0; i < count; i++)
            {
                _merge.Add(drained[i]);
            }
            Unity.Collections.NativeArray<CombatEvent> cues = Kernel.Cues;
            for (int i = 0; i < cues.Length; i++)
            {
                _merge.Add(cues[i]);
            }
            Kernel.ClearCues();
            if (_merge.Count > 1)
            {
                _merge.Sort(BySeq);
            }
            CampaignState state = CampaignSession.Current;
            Action<CombatSite, CombatEvent> observer = EventObserver;
            for (int i = 0; i < _merge.Count; i++)
            {
                try
                {
                    observer?.Invoke(this, _merge[i]);
                    Handle(state, _merge[i]);
                }
                catch (Exception e)
                {
                    Log.Error($"[CombatSite] {SiteId} 处理内核事件 {_merge[i].Kind} 异常：{e}");
                }
            }
            LastEventsProcessed += _merge.Count;
            TotalEventsProcessed += _merge.Count;
            _watch.Stop();
            LastEventsMs += _watch.Elapsed.TotalMilliseconds;
        }

        // 敌人实例 ID → 记录数组下标。记录数组整体替换（首领初始化、召唤、读档）时按引用失效重建；
        // 命中时再核对该下标上的对象确实是这个 ID（数组被原位改写也不会读到旧对象）。
        private RegionEnemyRecord[] _enemyIndexArray;
        private readonly Dictionary<string, int> _enemyIndex = new Dictionary<string, int>();

        /// <summary>FG15-UX-01（FG-GAP-141）：右键攻击血量在内核里的敌对单位（驻军 / 精英残部 / 巡逻：不在具名敌人表 _unitEnemy 里、没有 Demo 敌人记录）时，
        /// 命令栏的命中 / 击毁行按内核单位的“阵营 + 种类”取名（如“敌对 · 敌方单位”），不再留空（“#6 命中 。”）；内核里已查不到（已移除）时退回“敌对单位”。
        /// 只对攻击结果与攻击命令的结束事件取名（其它命令结束没有目标，仍为 null）。O(1)（Kernel.TryGetUnit）。</summary>
        public static string KernelHostileName(in CombatEvent e, CombatKernel kernel = null)
        {
            if (e.Kind != CombatEventKind.AttackOutcome && e.Code2 != (byte)CombatCommandKind.Attack)
            {
                return null;
            }
            if (kernel == null || !kernel.TryGetUnit(e.Other, out CombatUnitView v))
            {
                return GameText.Get("squad.target.hostile_unit");
            }
            string faction = GameText.Get(v.Faction == CombatFaction.Player ? "squad.faction.player" : v.Faction == CombatFaction.Neutral ? "squad.faction.neutral" : "squad.faction.hostile");
            string kind = GameText.Get(v.Kind == CombatUnitKind.Machine ? "squad.unitkind.machine" : v.Kind == CombatUnitKind.Turret ? "squad.unitkind.turret"
                : v.Kind == CombatUnitKind.Structure ? "squad.unitkind.structure" : "squad.unitkind.enemy");
            return GameText.Format("squad.target.kernel_unit", faction, kind);
        }

        /// <summary>内核单位 → 敌人记录。每条事件 O(1)（FG0-ARCH-03：热更层开销与敌人数无关，只在记录数组变化后重建一次索引）。</summary>
        private RegionEnemyRecord FindEnemyRecord(CampaignState state, int unitId)
        {
            RegionEnemyRecord[] all = state?.RegionEnemies;
            if (all == null || !_unitEnemy.TryGetValue(unitId, out string id))
            {
                return null;
            }
            if (!ReferenceEquals(_enemyIndexArray, all))
            {
                RebuildEnemyIndex(all);
            }
            if (TryIndexedEnemy(all, id, out RegionEnemyRecord found))
            {
                return found;
            }
            RebuildEnemyIndex(all); // 数组被原位改写过：重建一次再查。
            return TryIndexedEnemy(all, id, out found) ? found : null;
        }

        private bool TryIndexedEnemy(RegionEnemyRecord[] all, string id, out RegionEnemyRecord record)
        {
            record = null;
            if (!_enemyIndex.TryGetValue(id, out int i) || i < 0 || i >= all.Length)
            {
                return false;
            }
            RegionEnemyRecord r = all[i];
            if (r == null || r.EnemyInstanceId != id)
            {
                return false;
            }
            record = r;
            return true;
        }

        private void RebuildEnemyIndex(RegionEnemyRecord[] all)
        {
            _enemyIndex.Clear();
            for (int i = 0; i < all.Length; i++)
            {
                RegionEnemyRecord r = all[i];
                if (r != null && !string.IsNullOrEmpty(r.EnemyInstanceId) && !_enemyIndex.ContainsKey(r.EnemyInstanceId))
                {
                    _enemyIndex.Add(r.EnemyInstanceId, i); // 与原线性扫描一致：重复 ID 取第一个。
                }
            }
            _enemyIndexArray = all;
        }

        private void Handle(CampaignState state, in CombatEvent e)
        {
            // FG6-DEF-01：炮塔的阵亡 / 击毁 / 具名反应发动交给炮塔服务（CombatSite.Turrets）。
            if (TryHandleTurretEvent(e))
            {
                return;
            }
            // FG6-DEF-02：防御建筑（屏障 / 闸门 / 护盾 / 陷阱）的结构单位阵亡 = 建筑被摧毁，交给防御服务（CombatSite.Defense）。
            if (TryHandleDefenseEvent(e))
            {
                return;
            }
            // FG6-DEF-03：维修无人机阵亡 = 被击落，交给维修无人机服务（CombatSite.Drones）。
            if (TryHandleDroneEvent(e))
            {
                return;
            }
            // FG6-DEF-05：建筑结构单位阵亡 = 建筑被摧毁、攻城单位走到集结点离场，交给攻城服务（CombatSite.Siege）。
            if (TryHandleSiegeEvent(e))
            {
                return;
            }
            switch (e.Kind)
            {
                case CombatEventKind.Killed:
                {
                    if (_unitMachine.ContainsKey(e.Unit))
                    {
                        return; // 机器阵亡由记录（MachineRegistry.MarkDeadByLogicId）驱动，这里只是内核的回声。
                    }
                    // 记录的 IsAlive = “阵亡是否已结算”（只有这里与未载入时的记录路径会翻它），据此保证每个敌人的阵亡副作用恰好一次。
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    if (rec == null && _unitEnemy.TryGetValue(e.Unit, out string killedKey)
                        && Kernel.TryGetUnit(e.Unit, out CombatUnitView kv) && (kv.Flags & CombatUnitFlags.ExternalHealth) == 0)
                    {
                        // FG6-DEF-01（DEBT-FG2FW02-07）：血量在内核的具名目标（家园训练靶）被打空。
                        Rules?.OnKeyedTargetDamaged(this, killedKey, 0f, 0f, _unitMachine.TryGetValue(e.Other, out int keyedKiller) ? keyedKiller : 0, true);
                        return;
                    }
                    // FG9-UX-01（FGR-FAC-005）：被击毁 = 遭遇，首次遭遇解锁图鉴，O(1)。放在首领（血量在热更层，ExternalHealth）的提前返回之前：首领级被打空同样解锁。
                    Progression.MechanicCodex.OnEnemyEncountered(rec?.EnemyTypeId);
                    if (rec == null || !rec.IsAlive || !Kernel.TryGetUnit(e.Unit, out CombatUnitView v) || (v.Flags & CombatUnitFlags.ExternalHealth) != 0)
                    {
                        return;
                    }
                    rec.Health = 0f;
                    rec.IsAlive = false;
                    rec.Position = new Vector2((float)e.Pos.x, (float)e.Pos.y);
                    // FG10-FAC-01（审查修复）：自毁（自爆 / 投放后 / 蒸发）不是被谁击毁——不记击杀、不走地点规则的击杀结算（掉落 / 靶子 / 击毁音），只做清除与驻军簿记。
                    if ((e.Code2 & CombatConst.KillSelfDestructBit) != 0)
                    {
                        Rules?.OnEnemySelfDestructed(this, rec);
                        return;
                    }
                    // FG4-ECO-07（FGR-ECO-041 机器详情“击杀”）：内核的阵亡事件带着致命一击的来源单位（Other）；来源是己方机器时记一次击杀。O(1)。
                    if (_unitMachine.TryGetValue(e.Other, out int killerLogicId))
                    {
                        MachineRegistry.RecordKill(killerLogicId);
                    }
                    Rules?.OnEnemyKilled(this, rec);
                    return;
                }
                case CombatEventKind.Damaged:
                {
                    // FG15-UX-01（FGR-SYS-020“伤害数字”）：只给镜头正在看的地点飘字（设置关着时 Push 直接拒收），O(条数上限)。
                    if (GameLogic.Settings.GameSettings.DamageNumbersEnabled && FeedbackCues.IsInObservedSite(SiteId))
                    {
                        DamageNumbers.Push(e.Unit, e.Value, new Vector3((float)e.Pos.x, DamageNumberHeight, (float)e.Pos.y), ReactionFeedback.RealTime());
                    }
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    if (rec == null)
                    {
                        if (_unitEnemy.TryGetValue(e.Unit, out string damagedKey))
                        {
                            // FG6-DEF-01（DEBT-FG2FW02-07）：血量在内核的具名目标（家园训练靶）受伤——伤害已按载体与读法结算，交回记录。
                            Rules?.OnKeyedTargetDamaged(this, damagedKey, e.Value, e.Value2, _unitMachine.TryGetValue(e.Other, out int keyedAttacker) ? keyedAttacker : 0, false);
                        }
                        return;
                    }
                    rec.Health = e.Value2;
                    Progression.MechanicCodex.OnEnemyEncountered(rec.EnemyTypeId); // FG9-UX-01（FGR-FAC-005）：交上火 = 遭遇，O(1)
                    if (e.Value2 > 0f)
                    {
                        rec.Position = new Vector2((float)e.Pos.x, (float)e.Pos.y);
                        Rules?.OnEnemyDamaged(this, rec, e.Value);
                    }
                    return;
                }
                case CombatEventKind.Hijacked:
                case CombatEventKind.HijackEnded:
                case CombatEventKind.HijackRefused:
                    HandleHijackEvent(state, e); // EMG4-HIJ-01（ADR ⑰）：劫持开始 / 结束 / 被拒，O(1)
                    return;
                case CombatEventKind.GroundMark:
                    // EMG4-TER-02（FGR-EMG-153）：家园 / 前哨战痕按格写进格网（O(本次标记覆盖的格数 + 战痕数 ≤ 64)；内核只在长期留存地点发）
                    if (PersistSite && state != null)
                    {
                        Emergence.GroundMarkService.Apply(state, Grid.HomeGridService.MapFor(state), e.Code, e.Pos, e.Value);
                    }
                    return;
                case CombatEventKind.FleetEvent:
                    HandleFleetEvent(state, e); // FG13-FAC-01：轨道打击伤建筑 / 登陆舱落地投放（CombatSite.Fleet），O(1) / O(投放台数)
                    return;
                case CombatEventKind.Seized:
                case CombatEventKind.SeizeEnded:
                case CombatEventKind.SeizeDowned:
                    HandleSeizeEvent(e); // EMG4-HIJ-02（FGR-EMG-165）：夺控开始 / 瘫痪 / 归还，O(1)
                    return;
                case CombatEventKind.Healed:
                {
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    if (rec != null)
                    {
                        rec.Health = e.Value2;
                    }
                    return;
                }
                case CombatEventKind.DamageRequest:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        // Demo TryEnemyAttackMachine 的校验照旧：只结算仍在本地点、玩家阵营的存活机器（已被派走 / 已切场的旧单位不许“隔空打击”）。
                        if (MachineRegistry.TryGetRecord(logicId, out MachineRecord mrec) && mrec.IsAlive && mrec.RegionId == SiteId
                            && mrec.FactionId == MachinePlayerFaction)
                        {
                            // FG9-UX-01（FGR-FAC-005）：敌人打中己方机器 = 遭遇（攻击者的敌人记录走同一个索引，O(1)）。
                            Progression.MechanicCodex.OnEnemyEncountered(FindEnemyRecord(state, e.Other)?.EnemyTypeId);
                            if (mrec.Health - e.Value <= 0f && TryDownSeized(mrec, e.Unit, e.Other))
                            {
                                return; // EMG4-HIJ-02（DEBT-EMG1FW02-03）：夺控中的机器被击倒 = 瘫痪，不走 MarkDeadByLogicId（不阵亡、自毁装药不起爆）
                            }
                            // FG11-RAID-01（FG-GAP-185）：这一下打死机器时损失记来源（只记攻击者 ID，阵亡时才解析成来源码，不为每次命中分配字符串）
                            Defense.RaidResultService.PendingSite = this;
                            Defense.RaidResultService.PendingAttacker = e.Other;
                            try
                            {
                                MachineRegistry.ApplyDamage(logicId, e.Value);
                            }
                            finally
                            {
                                Defense.RaidResultService.PendingSite = null;
                            }
                            SyncMachineHealth(mrec);
                        }
                        return;
                    }
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    // FG9-UX-01（FGR-FAC-005）：首领级敌人（ExternalHealth）受伤只走伤害请求、不发 Damaged——交上火同样算遭遇，O(1)。
                    Progression.MechanicCodex.OnEnemyEncountered(rec?.EnemyTypeId);
                    if (rec != null && Rules != null)
                    {
                        Rules.ApplyExternalEnemyDamage(this, rec, e.Value);
                        SyncEnemyFromRecord(rec);
                    }
                    else if (rec == null && Rules != null && _unitEnemy.TryGetValue(e.Unit, out string key))
                    {
                        Rules.ApplyExternalDamageByKey(this, key, e.Value, _unitMachine.TryGetValue(e.Other, out int attackerLogicId) ? attackerLogicId : 0);
                    }
                    return;
                }
                case CombatEventKind.HealRequest:
                {
                    // EMG2-RECL-01（ADR-EMG-001 ⑦ 第 4 条）：己方机器（外部血量单位）的修复请求——改记录血量，再同步回内核镜像（下一次 SyncMachineHealth 不会冲掉修复量）
                    if (_unitMachine.TryGetValue(e.Unit, out int healLogic))
                    {
                        if (MachineRegistry.TryGetRecord(healLogic, out MachineRecord hrec) && hrec.IsAlive && hrec.RegionId == SiteId && MachineRegistry.ApplyRepair(healLogic, e.Value) > 0f)
                        {
                            SyncMachineHealth(hrec);
                        }
                        return;
                    }
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    if (rec != null && Rules != null)
                    {
                        Rules.ApplyExternalEnemyHeal(this, rec, e.Value);
                        SyncEnemyFromRecord(rec);
                    }
                    return;
                }
                case CombatEventKind.Salvaged:
                    // EMG2-RECL-01（B19）：回收修复的维修量进统计面板（只记己方拆解者：机器与炮塔；拆解钳只拆不修复，Value = 0 时不计维修）
                    if ((_unitMachine.ContainsKey(e.Unit) || _unitTurret.ContainsKey(e.Unit)) && state?.Stats != null)
                    {
                        state.Stats.ReclaimSalvages++;
                        state.Stats.ReclaimRepaired += Math.Max(0f, e.Value);
                    }
                    return;
                case CombatEventKind.CommandEnded:
                case CombatEventKind.CommandStuckStrike:
                case CombatEventKind.AttackOutcome:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        string hostile = e.Kind == CombatEventKind.AttackOutcome || e.Kind == CombatEventKind.CommandEnded
                            ? (_unitEnemy.TryGetValue(e.Other, out string h) ? h : KernelHostileName(e, Kernel))
                            : null;
                        Squad?.OnKernelEvent(e, logicId, hostile, this);
                    }
                    return;
                }
                case CombatEventKind.WorkArrived:
                {
                    if (_markerByUnit.TryGetValue(e.Unit, out HomeValleyMachineMarker marker))
                    {
                        marker.OnWorkArrived();
                    }
                    return;
                }
                case CombatEventKind.HazardPath:
                {
                    // EMG2-RULE-01（FGR-EMG-088 / B08）：玩家显式路线穿过危险物质——警告级通知、可定位；路线不改写（内核下令时判一次）
                    string who = EmgChainView.PartyName(this, state, e.Unit);
                    string what = Emergence.EmgMatterCatalog.NameOf(e.Code) ?? GameText.Get("emg.tree.unknown");
                    // FG11-FAC-01（FG-GAP-225）：Code2 = 1 / 2 = 教义自卫没开火——这一发的排放会落在它自己前进的路上 / 己方建筑上
                    string key = e.Code2 == 1 ? "emg.avoid.selfdefense.path" : e.Code2 == 2 ? "emg.avoid.selfdefense.building" : "emg.avoid.warn.body";
                    Notifications.NotificationCenter.Post("hazard_path", GameText.Format(key, who, what), new Vector3((float)e.Pos.x, 0f, (float)e.Pos.y));
                    HazardWarningsPosted++;
                    if (e.Code2 != 0)
                    {
                        SelfDefenseHeldWarnings++;
                        LastSelfDefenseHeldCode = e.Code2;
                    }
                    return;
                }
                case CombatEventKind.WorkBlocked:
                {
                    // FG0-ARCH-06：工作地点无法到达——到达回调作废，交给地点规则（工单转等待 + 带原因的通知），机器不会原地发呆等看门狗。
                    if (_markerByUnit.TryGetValue(e.Unit, out HomeValleyMachineMarker marker))
                    {
                        marker.OnWorkBlocked();
                    }
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        Rules?.OnWorkBlocked(this, logicId, (NavFailReason)e.Code, new Vector2((float)e.Pos.x, (float)e.Pos.y));
                    }
                    return;
                }
                case CombatEventKind.MachineMarked:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        Rules?.OnMachineMarked(this, logicId, e.Value, FindEnemyRecord(state, e.Other));
                    }
                    return;
                }
                case CombatEventKind.MarkCleared:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        Rules?.OnMarkCleared(this, logicId, FindEnemyRecord(state, e.Other));
                    }
                    return;
                }
                case CombatEventKind.MarkMissed:
                    Rules?.OnMarkMissed(this, FindEnemyRecord(state, e.Unit));
                    return;
                case CombatEventKind.PoiReached:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId))
                    {
                        Vector2 p = TryGetMachinePosition(logicId, out Vector2 mp) ? mp : Vector2.zero;
                        Rules?.OnPoiReached(this, e.Other, logicId, p);
                    }
                    return;
                }
                case CombatEventKind.EngageRequest:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId) && Rules != null)
                    {
                        // FG6-DEF-01 审查修复（P0）：规则会同步开火（训练靶走内核开火入口）——延后到这一轮事件处理完再结算，不在遍历中重入排空。
                        _deferredEngage.Add(logicId);
                        DeferredEngageCount++;
                    }
                    return;
                }
                case CombatEventKind.LinkSevered:
                {
                    // FG9-FAC-01（寂听者“断链束”）：照射满时长——被接入的机器强制断链（不丢的玩法事件）。
                    if (_unitMachine.TryGetValue(e.Unit, out int severedLogicId))
                    {
                        SilentCombatFeedback.OnLinkSevered(this, state, severedLogicId, new Vector2((float)e.Pos.x, (float)e.Pos.y));
                    }
                    return;
                }
                case CombatEventKind.RawFirmwareFired:
                {
                    // FG1-SIG-06（FGR-SIG-061）：信号裸跑的未破解常规固件发动一次——暴露按它结算（不丢的玩法事件）。
                    if (_unitMachine.TryGetValue(e.Unit, out int rawLogicId) && state != null)
                    {
                        RawFirmwareService.OnRawFired(state, rawLogicId);
                    }
                    return;
                }
                case CombatEventKind.ReactionFired:
                {
                    // FG1-SIG-03：反应发动走不丢的玩法事件（同名提示事件只管声音 / 特效，打满每步上限时可以丢，冷却不能跟着丢）。
                    string reactionId = ReactionIdOf((CombatReaction)e.Code);
                    if (reactionId != null)
                    {
                        NotifyReactionFired(state, e.Unit, reactionId, e.Code2 != 0);
                        if (e.Code2 != 0)
                        {
                            MirrorOnCoreFired(state, e.Unit, reactionId); // FG11-FAC-01（FGR-EMG-164）：核心固件发动 → 附近镜像体复制
                        }
                        // FG2-FW-04：装配反应（标记跳转 / 熔穿过载）同样进反应日志、伤害归因的次数与首次触发（慢放 / 图鉴 / 弹字）。
                        ReactionFeedback.OnAssemblyReaction(this, state, reactionId, e.Unit, e.Other, new Vector2((float)e.Pos.x, (float)e.Pos.y));
                    }
                    return;
                }
                default:
                    HandleCue(state, e);
                    return;
            }
        }

        /// <summary>提示事件 → 反馈（声音 / 字幕 / 特效）。映射与 Demo 各结算点原来的 FeedbackCues 调用一一对应。</summary>
        private void HandleCue(CampaignState state, in CombatEvent e)
        {
            var at = new Vector2((float)e.Pos.x, (float)e.Pos.y);
            switch (e.Kind)
            {
                case CombatEventKind.Fired:
                {
                    string primary = _unitMachine.TryGetValue(e.Unit, out int logicId) && _machineWeapons.TryGetValue(logicId, out MachineWeaponInfo info)
                        ? info.PrimaryId : null;
                    FeedbackCues.RaiseAt(FeedbackCueId.WeaponFire, at, null, primary != null ? FeedbackCues.ContentSfx(primary) : null);
                    return;
                }
                case CombatEventKind.CannonCharge:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId) && MachineRegistry.TryGetRecord(logicId, out MachineRecord rec))
                    {
                        FeedbackCues.Raise(FeedbackCueId.CannonCharge, MachineNaming.Short(rec));
                    }
                    return;
                }
                case CombatEventKind.CannonFire:
                {
                    string primary = _unitMachine.TryGetValue(e.Unit, out int logicId) && _machineWeapons.TryGetValue(logicId, out MachineWeaponInfo info)
                        ? info.PrimaryId : null;
                    FeedbackCues.RaiseAt(FeedbackCueId.CannonFire, at, null, primary != null ? FeedbackCues.ContentSfx(primary) : null);
                    return;
                }
                case CombatEventKind.MeltOverload:
                    FeedbackCues.RaiseAt(FeedbackCueId.ReactionMeltOverload, at, GameText.Get("reaction.meltoverload.cue"),
                        FeedbackCues.ContentSfx(MechanicalReactionCatalog.ReactionMeltOverloadId));
                    return;
                case CombatEventKind.Overheat:
                {
                    if (_unitMachine.TryGetValue(e.Unit, out int logicId) && MachineRegistry.TryGetRecord(logicId, out MachineRecord rec))
                    {
                        Log.Info($"[CombatSite] 机器 {logicId} 武器过热（{e.Value:F0}），停火直到降到 {FracturedCityLayout.WeaponHeatRecoverThreshold:F0} 以下。");
                        // DEBT-FG1SIG06-02：即时命中武器也会过热，提示不再写死“重炮”，走文本键。
                        FeedbackCues.Raise(FeedbackCueId.WeaponOverheat, GameText.Format("combat.overheat.notice", MachineNaming.Short(rec),
                            FracturedCityLayout.WeaponHeatRecoverThreshold.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
                    }
                    return;
                }
                case CombatEventKind.ArmorHit:
                    FeedbackCues.RaiseAt(FeedbackCueId.ArmorHit, at);
                    return;
                case CombatEventKind.ShieldAbsorb:
                    // FG6-DEF-02（B07）：护盾吸收一发弹体——占位沿用“命中装甲”的音效与命中点特效（提示事件有每步上限，B17）；打空那一发的过载通知由防御服务发。
                    FeedbackCues.RaiseAt(FeedbackCueId.ArmorHit, at);
                    return;
                case CombatEventKind.StealthChanged:
                case CombatEventKind.DeflectPhase:
                case CombatEventKind.Reflected:
                    // FG9-FAC-01（FGR-FAC-008 ①）：潜伏现形 / 偏折场预警 / 反弹——声音 + 字幕 + 画面（画面由地点表现订阅 SilentCombatFeedback.Changed 刷新）。
                    SilentCombatFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.FoundryCue:
                    // FG9-FAC-02（FGR-FAC-008 ①）：齐射预警 / 对空拦截 / 空爆 / 雷区 / 冲锋蓄力 / 架炮驻锄——声音 + 字幕 + 画面。
                    FoundryCombatFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.PhaseCue:
                    // EMG2-PHS-01（FGR-EMG-101，B07）：相态进入 / 被打断——声音 + 字幕；画面是头顶相态图标（内核图标作业）。
                    EmgPhaseFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.OverclockCue:
                    // FG11-FAC-01（FGR-FAC-008 ①）：停机 / 排气 / 熔断预警 / 泄爆 / 三态切换预警——声音 + 字幕 + 画面。
                    OverclockCombatFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.FleetCue:
                    // FG13-FAC-01（FGR-FAC-008 ①）：光束预瞄 / 打击标记与倒计时 / 取消 / 落下 / 登陆舱预警 / 编队打散 / 护盾被打掉——声音 + 字幕 + 画面。
                    FleetCombatFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.ClarityCue:
                    // FG10-FAC-01（FGR-FAC-008 ①）：喷嘴蓄压 / 枢轴喷灌蓄压 / 自爆引信 / 投放预警（≥ 0.8 秒）与喷出 / 爆燃 / 冻结 / 分裂 / 冲洗 / 酸沼腐蚀——声音 + 字幕 + 画面。
                    if (state?.Stats != null && (e.Code == ClarityCombatFeedback.CodeFreeze || e.Code == ClarityCombatFeedback.CodeAcid)
                        && Kernel.TryGetUnit(e.Unit, out CombatUnitView fx) && fx.Faction == CombatFaction.Player)
                    {
                        // FG-GAP-162：己方单位被冻结 / 酸沼腐蚀进统计面板（内核计数 Freezes / AcidTicks 不分阵营；冻结提示两边都发，这里只记己方）。O(1)。
                        // shortcut: 提示事件每步有上限（满了记 CuesDropped），极端混战一步内超上限时会少记；要逐次精确就在内核按阵营计数（升 FormatVersion）。
                        if (e.Code == ClarityCombatFeedback.CodeFreeze)
                        {
                            state.Stats.PlayerFrozen++;
                        }
                        else
                        {
                            state.Stats.PlayerAcidTicks++;
                            state.Stats.PlayerAcidDamage += Math.Max(0f, e.Value);
                        }
                    }
                    ClarityCombatFeedback.OnCue(this, e, at);
                    return;
                case CombatEventKind.Repolluted:
                    // FG10-FAC-01：灭活无人机投放完成（不丢的玩法事件）。目标点周围再污染由 ClarityCombatFeedback.OnRepolluted 直调 FG10-RAID-01（ClarityRaidService.OnRepolluted）落地。
                    ClarityCombatFeedback.OnRepolluted(this, e, at);
                    return;
                case CombatEventKind.TagReaction:
                {
                    // FG2-FW-03（FGR-FW-041 / 042）：开放命名的反应报出机械名；未开放的照样生效，只是不显示名字。
                    string rid = NamedReactionCatalog.IdOfRule(e.Code);
                    bool named = rid != null && NamedReactionCatalog.IsNamed(state, rid);
                    LastTagReactionId = rid;
                    LastTagReactionNamed = named;
                    TagReactionCuesHandled++;
                    if (named)
                    {
                        // FG2-FW-04：音效 / 声音字幕 / 弹字改由 ReactionFeedback 按内核计数的增量每步聚合发出（提示事件超上限会丢，计数不会）；这里只留引导钩子。
                        GuidanceHooks.Raise(GuidanceHooks.ReactionFirstNamed);
                    }
                    return;
                }
                case CombatEventKind.MarkJump:
                    FeedbackCues.RaiseAt(FeedbackCueId.ReactionMarkJump, at, GameText.Format("combat.site.jumped_to_0_targets", (int)e.Value),
                        FeedbackCues.ContentSfx(MechanicalReactionCatalog.ReactionMarkJumpId));
                    return;
                case CombatEventKind.EnemyFired:
                {
                    RegionEnemyRecord rec = FindEnemyRecord(state, e.Unit);
                    if (rec != null)
                    {
                        FeedbackCues.RaiseAt(FeedbackCueId.EnemyAttack, at, null, FeedbackCues.ContentSfx(rec.EnemyTypeId));
                    }
                    return;
                }
                case CombatEventKind.Telegraph:
                {
                    string who = _unitEnemy.TryGetValue(e.Unit, out string id) ? id : e.Unit.ToString();
                    Log.Info(e.Code == 0 ? $"[CombatSite] {who} 发现目标，进入瞄准线。"
                        : e.Code == 1 ? $"[CombatSite] {who} 瞄准线结束，但目标已脱离射程 / 视线，本次落空。"
                        : $"[CombatSite] {who} 瞄准线结束，开火。");
                    return;
                }
            }
        }

        /// <summary>FG1-SIG-03（FGR-SIG-033）：己方机器打出了一条反应（玩法事件 <see cref="CombatEventKind.ReactionFired"/>）——交给信号接入服务判断是不是
        /// 信号带进来的核心固件发动（是就开始冷却，冷却记在信号上）。<paramref name="gatedAtFire"/> = 发动那一刻内核认定它是门控反应。O(1)。</summary>
        private void NotifyReactionFired(CampaignState state, int unit, string reactionId, bool gatedAtFire)
        {
            if (state != null && _unitMachine.TryGetValue(unit, out int logicId))
            {
                SignalUplinkService.OnReactionFired(state, logicId, reactionId, gatedAtFire);
            }
        }

        /// <summary>
        /// EMG1-E2E-01（DEBT-EMG1CHAIN01-06）：声明轨上的核心固件反应（emg.stage ≥ 1 时 fw_marktag 的标记跳转由程序执行，不再发装配反应事件）按涌现可靠计数报上来——
        /// 与旧轨 <see cref="CombatEventKind.ReactionFired"/> 同一结算：信号带进来的核心固件开始冷却并按裸跑 / 核心计暴露，标记跳转照旧出“跳转 N 个目标”的声音与字幕。
        /// 不是核心固件触发的反应（TriggerFirmwareOf = null）什么都不做。O(1)。
        /// </summary>
        public void OnDeclCoreReaction(CampaignState state, int unit, string reactionId, int count, Vector2 at)
        {
            if (MechanicalReactionCatalog.TriggerFirmwareOf(reactionId) == null)
            {
                return;
            }
            MirrorOnCoreFired(state, unit, reactionId); // FG11-FAC-01（FGR-EMG-164）：核心固件发动 → 附近镜像体复制
            // 声明轨上核心固件的指令只可能来自信号带进来的接入口（核心固件放不进机器 / 炮塔电路，FGR-SIG-012），程序又是开火那一刻编进弹体的——
            // 所以这次发动按“开火时门控”结算：在飞弹体等信号离开后才命中也照样记冷却（不给“打完立刻切走”留空子，与旧轨 gatedAtFire 同口径）。
            if (_unitTurret.TryGetValue(unit, out int serial))
            {
                TurretRecord tr = Defense.TurretService.FindBySerial(state, serial);
                if (tr != null)
                {
                    Defense.TurretUplink.OnCoreReaction(state, tr, reactionId, true);
                }
            }
            else
            {
                NotifyReactionFired(state, unit, reactionId, true);
            }
            if (reactionId == MechanicalReactionCatalog.ReactionMarkJumpId)
            {
                FeedbackCues.RaiseAt(FeedbackCueId.ReactionMarkJump, at, GameText.Format("combat.site.jumped_to_0_targets", count), FeedbackCues.ContentSfx(MechanicalReactionCatalog.ReactionMarkJumpId));
            }
            else if (reactionId == MechanicalReactionCatalog.ReactionMeltOverloadId)
            {
                // EMG2-REACT-01：熔穿过载改在命中时结算（P03），声音与字幕跟着挪到这里
                FeedbackCues.RaiseAt(FeedbackCueId.ReactionMeltOverload, at, GameText.Get("reaction.meltoverload.cue"), FeedbackCues.ContentSfx(MechanicalReactionCatalog.ReactionMeltOverloadId));
            }
        }

        /// <summary>内核反应码 → 反应内容 ID（与 <see cref="MachineWeaponFrom(BlueprintCircuitPreview, bool)"/> 的翻译互逆）。</summary>
        public static string ReactionIdOf(CombatReaction r) => r switch
        {
            CombatReaction.MeltOverload => MechanicalReactionCatalog.ReactionMeltOverloadId,
            CombatReaction.MarkJump => MechanicalReactionCatalog.ReactionMarkJumpId,
            _ => null,
        };

        // ─────────────────────────────── 开火 ───────────────────────────────

        /// <summary>己方机器对具名敌人开一次火（直控点击的正式入口；编队攻击命令在内核里走同一段规则）。
        /// 返回 Demo 语义：Success（含“仍在瞄准”）/ 失败原因文本。</summary>
        public bool TryFireAtEnemy(int attackerLogicId, string enemyInstanceId, out CombatFireResult result, out string reason)
        {
            reason = null;
            if (IsDisposed || !_machineUnit.TryGetValue(attackerLogicId, out int attacker))
            {
                result = CombatFireResult.NoAttacker;
                reason = FireReason(result, attackerLogicId, enemyInstanceId);
                return false;
            }
            if (!TryGetEnemyUnit(enemyInstanceId, out int target))
            {
                result = CombatFireResult.TargetMissing;
                reason = FireReason(result, attackerLogicId, enemyInstanceId);
                return false;
            }
            result = Kernel.FireAt(attacker, target, GameClock.GameSeconds);
            ProcessEvents();
            ReactionFeedback.Process(this, CampaignSession.Current, countsOnly: true); // EMG2-REACT-01：熔穿过载等改在命中结算——即时命中的反应计数 / 核心固件冷却在这次开火里落账（与旧轨开火时发动同一时点）
            bool ok = result == CombatFireResult.Ok || result == CombatFireResult.StillAiming || result == CombatFireResult.Launched; // EMG1-TRIG-01：已发射也是开了火
            if (result == CombatFireResult.Covered)
            {
                reason = FireReason(result, attackerLogicId, enemyInstanceId); // EMG1-ENT-01：开了火但被残骸挡下——不是失败（冷却照走），但要告诉玩家为什么没打中
                return true;
            }
            if (!ok)
            {
                reason = FireReason(result, attackerLogicId, enemyInstanceId);
            }
            return ok;
        }

        /// <summary>
        /// EMG1-E2E-01：己方机器对一个敌方内核单位开一次火（家园直控点中据点驻军 / 突袭者——它们没有具名敌人记录）。规则与 <see cref="TryFireAtEnemy"/> 相同。
        /// </summary>
        public bool TryFireAtUnit(int attackerLogicId, int targetUnit, out CombatFireResult result, out string reason)
        {
            reason = null;
            if (IsDisposed || !_machineUnit.TryGetValue(attackerLogicId, out int attacker))
            {
                result = CombatFireResult.NoAttacker;
                reason = FireReason(result, attackerLogicId, null);
                return false;
            }
            result = Kernel.FireAt(attacker, targetUnit, GameClock.GameSeconds);
            ProcessEvents();
            ReactionFeedback.Process(this, CampaignSession.Current, countsOnly: true); // EMG2-REACT-01：熔穿过载等改在命中结算——即时命中的反应计数 / 核心固件冷却在这次开火里落账（与旧轨开火时发动同一时点）
            bool ok = result == CombatFireResult.Ok || result == CombatFireResult.StillAiming || result == CombatFireResult.Launched || result == CombatFireResult.Covered;
            if (!ok || result == CombatFireResult.Covered)
            {
                reason = FireReason(result, attackerLogicId, null);
            }
            return ok;
        }

        /// <summary>开火结果 → 玩家可读原因（文本键；装配解析失败沿用解析器给出的原因）。</summary>
        public string FireReason(CombatFireResult r, int attackerLogicId, string enemyInstanceId)
        {
            switch (r)
            {
                case CombatFireResult.NoAttacker:
                case CombatFireResult.AttackerDead:
                    return GameText.Get("combat.fire.no_attacker");
                case CombatFireResult.NoWeapon:
                    return _machineWeapons.TryGetValue(attackerLogicId, out MachineWeaponInfo info) && !string.IsNullOrEmpty(info.FailureReason)
                        ? info.FailureReason : GameText.Get("combat.fire.no_weapon");
                case CombatFireResult.NoCombatOutput:
                    return GameText.Get("combat.fire.no_output");
                case CombatFireResult.NotFriendly:
                    return GameText.Get("combat.fire.not_friendly");
                case CombatFireResult.Overheated:
                    return GameText.Format("combat.fire.overheated", FracturedCityLayout.WeaponHeatRecoverThreshold.ToString("0"));
                case CombatFireResult.Cooldown:
                    return GameText.Get("combat.fire.cooldown");
                case CombatFireResult.TargetDead:
                    return GameText.Get("combat.fire.target_dead");
                case CombatFireResult.TargetMissing:
                    return GameText.Get("combat.fire.target_missing");
                case CombatFireResult.OutOfRange:
                    return GameText.Get("combat.fire.out_of_range");
                case CombatFireResult.NotHostile:
                    return GameText.Get("combat.fire.not_hostile");
                case CombatFireResult.Invulnerable:
                {
                    RegionEnemyRecord rec = null;
                    CampaignState state = CampaignSession.Current;
                    if (state?.RegionEnemies != null)
                    {
                        foreach (RegionEnemyRecord x in state.RegionEnemies)
                        {
                            if (x != null && x.EnemyInstanceId == enemyInstanceId)
                            {
                                rec = x;
                                break;
                            }
                        }
                    }
                    return GameText.Format("combat.fire.invulnerable", Rules != null && rec != null ? Rules.InvulnerableDetail(rec) : string.Empty);
                }
                case CombatFireResult.NoAmmo:
                    return GameText.Get("turret.fire.no_ammo"); // FG6-DEF-01：每发要补给的武器（炮塔的流体类固件）补给不够一发
                case CombatFireResult.Hidden:
                    return GameText.Get("combat.fire.hidden"); // FG9-FAC-01：目标潜伏中，不能远程锁定
                case CombatFireResult.AreaOnly:
                    return GameText.Get("combat.fire.area_only"); // FG9-FAC-02：子母雷只能用范围伤害 / 牵引引爆
                case CombatFireResult.Frozen:
                    return GameText.Get("combat.fire.frozen"); // FG10-FAC-01：被液氮冻住，解冻前不能开火
                case CombatFireResult.Stunned:
                    return GameText.Get("combat.fire.stunned"); // EMG2-PHS-01：电荷满被麻痹，1 秒内不能开火
                case CombatFireResult.CannotHitAir:
                    return GameText.Get("combat.fire.cannot_hit_air"); // FG10-FAC-01（FGR-AIR-010）：格斗 / 力场 / 布区打不到空中目标
                case CombatFireResult.Covered:
                    return GameText.Get("combat.fire.covered"); // EMG1-ENT-01（DEBT-EMG1TRIG01-02）：目标在残骸后面
                default:
                    return string.Empty;
            }
        }

        // ─────────────────────────────── 门面：热更层玩法代码只经这里碰内核 ───────────────────────────────
        // FG14 §5 硬约束 3：热更层碰内核的唯一入口是桥接层——战斗内核的桥接层就是 Campaign/Combat/（CombatSite / CombatSites / CombatBench），
        // 对应细胞阶段的 SimBridge、传送带的 BeltNetworkService。控制器、区域规则、编队命令、机器句柄只调下面这些方法；
        // Kernel 属性只留给 Editor 自检与性能探针做白盒断言，“战斗内核”自检的扫描段守护这条边界。

        /// <summary>FG9-FAC-01：单位的静默状态与行为参数（潜伏 / 偏折场 / 断链束；表现层与 HUD 读）。没有该单位 = false。</summary>
        public bool TryGetUnitSilent(int unitId, out CombatSilentUnit silent, out CombatBehaviorProfile profile)
        {
            silent = default;
            profile = default;
            if (IsDisposed || !Kernel.TryGetSilent(unitId, out silent))
            {
                return false;
            }
            Kernel.TryGetProfileOf(unitId, out profile);
            return true;
        }

        /// <summary>FG9-FAC-01（DEBT-FG6DEF05-04）：某点是否在攻城干扰机的干扰场里（逐单位扫描在内核）。</summary>
        public bool AnyJamFieldAt(Vector2 point) => !IsDisposed && Kernel.AnyJamFieldAt(new double2(point.x, point.y));

        /// <summary>FG9-FAC-01：单位此刻是否带着己方标记器打上的标记（首领节点的“信号波形”只对被标记的节点显示）。</summary>
        public bool IsUnitMarked(int unitId) =>
            !IsDisposed && Kernel.TryGetUnit(unitId, out CombatUnitView v) && v.MarkedUntil > Kernel.Time;

        /// <summary>FG9-FAC-01（自检 / 首领对账）：把单位的偏折场拨到某一阶段与剩余秒数。</summary>
        public bool SetDeflectPhase(int unitId, byte phase, float seconds) => !IsDisposed && Kernel.SetDeflectPhase(unitId, phase, seconds);

        /// <summary>FG9-FAC-01：被偏折场反弹的己方射弹累计次数（内核计数，随快照）。</summary>
        public long ShotsReflected => IsDisposed ? 0 : Kernel.Counters.ShotsReflected;

        /// <summary>本地点内核里存活的己方机器数（全灭检测、画面对账；O(1) 次调用）。</summary>
        public int CountAliveMachines() => IsDisposed ? 0 : Kernel.CountAlive(CombatFaction.Player, CombatUnitKind.Machine);

        /// <summary>存活己方机器的中心（“飞到远征地点”的落点）。</summary>
        public bool TryMachineCentroid(out Vector2 centroid)
        {
            if (!IsDisposed && Kernel.TryCentroid(CombatFaction.Player, CombatUnitKind.Machine, out double2 c))
            {
                centroid = new Vector2((float)c.x, (float)c.y);
                return true;
            }
            centroid = default;
            return false;
        }

        /// <summary>是否有存活的己方机器越过 y 线（铸造前哨核心分区封锁线）。</summary>
        public bool AnyMachineBeyondY(double y) => !IsDisposed && Kernel.AnyAliveBeyondY(CombatFaction.Player, CombatUnitKind.Machine, y);

        /// <summary>直控移动的钳制线（铸造前哨两条封锁线；每帧写两个数）。</summary>
        public void SetDirectClamp(double minY, double maxY)
        {
            if (!IsDisposed)
            {
                Kernel.SetDirectClamp(minY, maxY);
            }
        }

        /// <summary>点选：离点击点最近的存活敌方单位对应的具名敌人（并列取靠后者，同 Demo）。</summary>
        public bool TryFindNearestEnemy(Vector2 point, float radius, out string enemyInstanceId)
        {
            enemyInstanceId = null;
            if (IsDisposed)
            {
                return false;
            }
            int unit = Kernel.FindNearest(new double2(point.x, point.y), radius, CombatFaction.Hostile);
            return unit > 0 && (_unitEnemy.TryGetValue(unit, out enemyInstanceId) || TrySeizedHostileId(unit, out enemyInstanceId)); // EMG4-HIJ-02：被夺控的机器也能右键攻击
        }

        /// <summary>直控瞄准：锥形范围内第一个存活敌方单位对应的具名敌人（逐单位扫描在内核）。</summary>
        public bool TryFindEnemyInCone(Vector2 origin, Vector2 aimDirection, float range, float halfAngleDeg, out string enemyInstanceId)
        {
            enemyInstanceId = null;
            if (IsDisposed)
            {
                return false;
            }
            int unit = Kernel.FindFirstInCone(new double2(origin.x, origin.y), new float2(aimDirection.x, aimDirection.y), range, halfAngleDeg,
                CombatFaction.Hostile);
            return unit > 0 && (_unitEnemy.TryGetValue(unit, out enemyInstanceId) || TrySeizedHostileId(unit, out enemyInstanceId)); // EMG4-HIJ-02：直控也能瞄准被夺控的机器
        }

        /// <summary>障碍（锚点净空圈：x, y, 半径）。进场时写一次。</summary>
        public void SetObstacles(IReadOnlyList<float3> obstacles)
        {
            if (!IsDisposed)
            {
                Kernel.SetObstacles(obstacles);
            }
        }

        /// <summary>连续地形/废墟印章/独立巨岩/生态树岩碰撞圆（x, y, 半径），独立于建筑 Steering Obstacles 与 StaticBlockers。</summary>
        public void SetTerrainCircles(IReadOnlyList<float3> circles)
        {
            if (!IsDisposed)
            {
                Kernel.SetTerrainCircles(circles);
            }
        }

        /// <summary>区域控制器独占的静态硬阻挡集合（建筑精确 AABB 或残骸/墙体/立柱圆）：w &gt; 0 为 AABB(中心=xy, 半宽=zw)，w == 0 为圆(中心=xy, 半径=z)。</summary>
        public void SetStaticBlockers(IReadOnlyList<float4> blockers)
        {
            if (!IsDisposed)
            {
                Kernel.SetStaticBlockers(blockers);
            }
        }

        /// <summary>兴趣点（x, y, 发现半径）与已发现标记。进场时写一次（读档从快照恢复）。</summary>
        public void SetPois(IReadOnlyList<float3> pois, IReadOnlyList<bool> alreadyReached)
        {
            if (!IsDisposed)
            {
                Kernel.SetPois(pois, alreadyReached);
            }
        }

        /// <summary>对内核扣血的具名敌人造成伤害并立即结算事件（受伤 / 阵亡 → 记录、掉落、反馈）。
        /// 返回 false = 这个敌人不在本地点的内核里（调用方走记录路径）。</summary>
        public bool TryDamageEnemy(string enemyInstanceId, float damage)
        {
            if (IsDisposed || !TryGetEnemyUnit(enemyInstanceId, out int unit))
            {
                return false;
            }
            Kernel.Damage(unit, Mathf.Max(0f, damage), 0);
            ProcessEvents();
            return true;
        }

        /// <summary>FG11-E2E-01（桥接边界）：按最大耐久比例伤害本地点一台活着的己方机器（不立即结算事件，调用方批量后 ProcessEvents）。返回 false = 不在内核或已倒下。</summary>
        public bool TryDamageMachineByMaxFraction(int logicId, float fraction)
        {
            if (IsDisposed || !TryGetMachineUnit(logicId, out int unit) || !Kernel.TryGetUnit(unit, out CombatUnitView v) || v.Health <= 0f)
            {
                return false;
            }
            Kernel.Damage(unit, Mathf.Max(0f, v.MaxHealth * fraction), 0);
            return true;
        }

        /// <summary>自动交战的目标、射程与间隔（家园训练靶）。</summary>
        public void SetEngage(int targetUnitId, float range, float interval)
        {
            if (!IsDisposed)
            {
                Kernel.SetEngage(targetUnitId, range, interval);
            }
        }

        /// <summary>血量真相在热更层的单位（训练靶）回写镜像。</summary>
        public void SetUnitHealth(int unitId, float health, float maxHealth, bool alive)
        {
            if (!IsDisposed)
            {
                Kernel.SetHealth(unitId, health, maxHealth, alive);
            }
        }

        public bool UnitExists(int unitId) => !IsDisposed && Kernel.Exists(unitId);

        public bool UnitHasFlag(int unitId, CombatUnitFlags flag) =>
            !IsDisposed && Kernel.TryGetUnit(unitId, out CombatUnitView v) && (v.Flags & flag) == flag;

        public void SetUnitFlag(int unitId, CombatUnitFlags flag, bool on)
        {
            if (!IsDisposed)
            {
                Kernel.SetFlag(unitId, flag, on);
            }
        }

        /// <summary>侧后命中加成（主核心阶段二 +20%）。</summary>
        public void SetBackHitBonus(int unitId, float bonus)
        {
            if (!IsDisposed)
            {
                Kernel.SetBackHitBonus(unitId, bonus);
            }
        }

        // ── FG9-FAC-02 铸造专属语法 ──

        /// <summary>主核心阶段三·对空形态：按行为参数的齐射只打空中目标（首领状态机写）。</summary>
        public bool SetAirMode(int unitId, bool on) => !IsDisposed && Kernel.SetAirMode(unitId, on);

        /// <summary>EMG3-CHS-01（FGR-EMG-140 / 141，ADR ⑧）：各机制的 4 个参数（表数据，建地点时写一次）。</summary>
        private static void ApplyTraitParams(CombatKernel k)
        {
            // 下标 0（机制 None）借来放冲刺器参数（emg.dash.speed / seconds / cooldown，FG-GAP-176）
            k.SetTraitParams(EmgTraitConst.None, new Unity.Mathematics.float4(Tuning("emg.dash.speed", EmgTraitConst.DefaultDashSpeed),
                Tuning("emg.dash.seconds", EmgTraitConst.DefaultDashSeconds), Tuning("emg.dash.cooldown", EmgTraitConst.DefaultDashCooldown), 0f));
            uint allowed = 1u;
            foreach (Emergence.EmgTraitRow t in Emergence.EmgCatalog.Current.Traits)
            {
                if ((byte)t.Kind >= EmgTraitConst.Count)
                {
                    Log.Error($"[CombatSite] 底盘特性机制枚举 {(byte)t.Kind} ({t.Kind}) 超出内核 EmgTraitConst.Count={EmgTraitConst.Count}。");
                    continue;
                }
                k.SetTraitParams((byte)t.Kind, new Unity.Mathematics.float4(t.P0, t.P1, t.P2, t.P3));
                allowed |= t.Reserved ? 0u : 1u << (int)t.Kind; // 不看阶段：emg.stage 回滚对照时阶段 3 的旧档照常能读
            }
            k.SetAllowedTraits(allowed); // EMG3-CHS-02（FGR-EMG-142 负向）：只存在于自检数据的测试底盘行混进存档 → 读档拒绝并报错
        }

        /// <summary>
        /// EMG3-CHS-01：按 fg.TbChassisTrait 把这台车的特性机制写进内核（O(1)，生成时；读档的单位已带着快照里的机制，这里重写同值是空操作）。
        /// 阶段 3 没开 / 预留底盘 / 没有特性行 → 0（逐字同旧）。只查表，不按底盘 ID 分支（FGR-EMG-013）。
        /// </summary>
        public void ApplyChassisTrait(int unit, string chassisId)
        {
            byte kind = Emergence.EmgCatalog.TryGetActiveTrait(chassisId, out Emergence.EmgTraitRow row) ? (byte)row.Kind : EmgTraitConst.None;
            if (!IsDisposed && (kind != EmgTraitConst.None || Kernel.TraitOf(unit) != EmgTraitConst.None))
            {
                if (!Kernel.SetUnitTrait(unit, kind))
                {
                    Log.Error($"[CombatSite] SetUnitTrait 失败：unit={unit}, kind={kind}, chassis={chassisId}。");
                }
            }
        }

        /// <summary>
        /// FG-GAP-176（EMG3-CHS-01）：功能槽部件声明“写 en.kinetic”（冲刺器）→ 内核给这台车开冲刺（执行攻击命令、目标在射程外冲刺距离内时冲上去，撞击结算 evt.impact）。
        /// 按声明判、不按部件 ID（FGR-EMG-013）；阶段 3 没开时关（逐字同旧）。O(声明数)，只在生成 / 装配变化时。
        /// </summary>
        /// <summary>
        /// EMG3-SQD-01（FGR-EMG-132）：结构模块生效声明里有 sqd.relay scope（struct_relay）→ 内核把这台车登记为中继机器（中继范围内友机的白名单事件也触发它的 trigger 读端）。
        /// 按声明判、不按模块 ID（FGR-EMG-013）；阶段 3 没开时声明不生效 = 不登记（逐字同旧）。O(声明数)，只在生成 / 装配变化时。
        /// </summary>
        public void ApplyRelay(int unit, string structureId)
        {
            bool on = Emergence.EmgCatalog.IsRelayStructure(structureId, respectStageGate: true);
            if (!IsDisposed && (on || Kernel.TryGetRelay(unit, out _)))
            {
                Kernel.SetUnitRelay(unit, on);
            }
        }

        private void ApplyDash(int unit, string utilityId)
        {
            bool on = Emergence.EmgCatalog.OwnerDeclaresWrite(utilityId, "en.kinetic");
            if (!IsDisposed && (on || Kernel.TryGetTraitRun(unit, out _)))
            {
                Kernel.SetUnitDash(unit, on);
            }
        }

        /// <summary>换一个单位的武器（狂暴：开火间隔缩短）。</summary>
        public bool SetUnitWeapon(int unitId, in CombatWeapon weapon) => !IsDisposed && Kernel.SetUnitWeapon(unitId, WeaponIndex(weapon));

        public bool TryGetUnitWeapon(int unitId, out CombatWeapon weapon)
        {
            weapon = default;
            return !IsDisposed && Kernel.TryGetUnitWeapon(unitId, out weapon);
        }

        public bool TryGetFoundry(int unitId, out CombatFoundryUnit foundry)
        {
            foundry = default;
            return !IsDisposed && Kernel.TryGetFoundry(unitId, out foundry);
        }

        /// <summary>EMG4-TER-01：远征地点的可熔地面圆（按生成内容里的可熔格写；家园由 <see cref="SyncMeltOverrides"/> 写改过地形的逐格覆盖，其余按寻路镜像的生成规则逐格判断）。</summary>
        public void SetMeltGround(IReadOnlyList<float3> circles)
        {
            if (!IsDisposed)
            {
                Kernel.SetMeltGround(circles);
            }
        }

        /// <summary>熔渣热区（派生量；家园 / 星球内核按规划层的危害区写入）。</summary>
        /// <summary>FG11-FAC-01：写入高温辐射区（派生量，读档后由 HeatRadiationService 重写）。</summary>
        public void SetHeatRadiation(IReadOnlyList<float4> shapes, float capMult, float dissMult)
        {
            if (!IsDisposed)
            {
                Kernel.SetHeatRadiation(shapes, capMult, dissMult);
            }
        }

        /// <summary>FG11-REG-01：写入运转中的冷却塔遗址圈（派生量，CoolingTowerService 打开 / 读档 / 塔被摧毁时重写）。</summary>
        public void SetCoolingZones(IReadOnlyList<float3> circles)
        {
            if (!IsDisposed)
            {
                Kernel.SetCoolingZones(circles);
            }
        }

        public void SetSlagZones(IReadOnlyList<float3> circles, float mult)
        {
            if (!IsDisposed)
            {
                Kernel.SetSlagZones(circles, mult);
            }
        }

        public int MineCount => IsDisposed ? 0 : Kernel.CountMines();

        public int MineAt(int k) => IsDisposed ? 0 : Kernel.MineAt(k);

        public void SetMineCap(int cap)
        {
            if (!IsDisposed)
            {
                Kernel.MineCap = cap;
            }
        }

        /// <summary>下达编队命令（移动 / 攻击 / 守备 / 撤退；守备传 NaN 位置 = 守在当前位置）。</summary>
        public bool IssueCommand(int unitId, CombatCommandKind kind, Vector2 position, int targetUnitId, float arrive, float attackRange,
            float attackCooldown, bool pending) =>
            !IsDisposed && Kernel.IssueCommand(unitId, kind, new double2(position.x, position.y), targetUnitId, arrive, attackRange, attackCooldown, pending);

        public bool TryGetCommand(int unitId, out CombatCommand command)
        {
            command = default;
            return !IsDisposed && Kernel.TryGetCommand(unitId, out command);
        }

        public bool ClearCommand(int unitId) => !IsDisposed && Kernel.ClearCommand(unitId);

        /// <summary>FG8-EXP-02：改单位移动速度（行军时整队按最慢的那台走；随内核快照存档）。</summary>
        public bool SetUnitSpeed(int unitId, float speed) => !IsDisposed && Kernel.SetSpeed(unitId, speed);

        /// <summary>单位当前移动速度（格/秒；单位不存在为 0）。</summary>
        public float UnitSpeed(int unitId) => IsDisposed ? 0f : Kernel.SpeedOf(unitId);

        /// <summary>FG8-EXP-02：某点半径内有没有存活、可被瞄准的敌对单位（远征队“交战中”判定；逐单位扫描在内核里）。</summary>
        public bool HostileNear(Vector2 position, float radius) =>
            !IsDisposed && Kernel.FindNearest(new double2(position.x, position.y), radius, CombatFaction.Hostile) != 0;

        /// <summary>直控移动输入（每帧由被观察的地点写入；零向量 = 停）。</summary>
        public void SetDirectInput(int unitId, Vector2 direction)
        {
            if (!IsDisposed)
            {
                Kernel.SetDirectInput(unitId, new float2(direction.x, direction.y));
            }
        }

        // ─────────────────────────────── 画面（只在被观察时）───────────────────────────────

        public void BindView(int unitId, Transform transform, float height)
        {
            Sync?.Bind(unitId, transform, height);
        }

        /// <summary>FG6-DEF-01 审查修复：绑定一个按内核朝向转动的表现对象（炮塔头：位置 + 炮口朝向都由 <see cref="FrameRender"/> 的 Burst 作业写入）。</summary>
        public void BindOrientedView(int unitId, Transform transform, float height)
        {
            Sync?.Bind(unitId, transform, height, true);
        }

        /// <summary>画面同步里绑定了几个表现对象（炮塔头据此发现“绑定被整体清掉了”需要重绑；O(1)）。</summary>
        public int ViewBindingCount => Sync?.Count ?? 0;

        public void UnbindView(int unitId) => Sync?.Unbind(unitId);

        public void ClearViews() => Sync?.Clear();

        /// <summary>每帧（被观察时）：插值同步表现对象，实例化绘制突袭者 / 炮塔 / 弹体。两次常数调用。</summary>
        public void FrameRender(Camera camera, float alpha)
        {
            if (IsDisposed)
            {
                return;
            }
            Sync?.Apply(Kernel, alpha, BinGames.Sim.ViewOrigin.Cells); // FG15-SYS-02：浮动画面原点
            if (Renderer == null)
            {
                Renderer = new CombatRenderer();
                Renderer.Hologram = HologramRender;
                // FG2-FW-03（FGR-FW-031）：头顶状态标签图标的形状 / 颜色来自 fg.TbStatusTag。
                Renderer.SetStatusVisuals(NamedReactionCatalog.BuildStatusVisuals());
                // EMG2-PHS-01（FGR-EMG-101 / B15）：头顶相态 / 累积量图标的形状 / 颜色来自 fg.TbPhaseRule。
                Renderer.SetPhaseVisuals(EmgPhaseFeedback.BuildVisuals());
                // FG15-UX-02（FGT-UX-007）：场心字形来自 fg.TbChannelPort fld.*（区域中心字形取状态标签的形状，内核按区域状态位挑）。
                Renderer.SetFieldVisuals(NamedReactionCatalog.BuildFieldVisuals());
                // FG6-DEF-05（FGR-DEF-030）：头顶职能图标的形状 / 颜色来自 fg.TbSiegeRole（攻城服务写入）。
                Renderer.SetSiegeVisuals(SiegeRoleVisuals);
            }
            Renderer.Draw(Kernel, camera, alpha, BinGames.Sim.ViewOrigin.Cells, _unitHeight); // FG15-SYS-02：浮动画面原点
            if (!_statusTagHookRaised && Renderer.LastIconInstances > 0)
            {
                _statusTagHookRaised = true;
                GuidanceHooks.Raise(GuidanceHooks.StatusTagFirstSeen);
            }
            // FG2-FW-03（FGR-FW-031）：光标下带标签的单位 → 悬停读数（名称 / 剩余时间 / 叠层）。
            StatusTagHover.Tick(this, camera);
            // EMG1-CHAIN-01（FGR-EMG-181）：“因果链”键开 / 关光标附近的因果链叠加（只在打开时读环）。
            UI.Kit.CausalChainOverlay.Tick(this, camera);
        }

        /// <summary>离开观察：释放 GPU 资源（表现对象由地点自己销毁）。</summary>
        public void ReleaseRender()
        {
            StatusTagHover.Leave(this);
            UI.Kit.CausalChainOverlay.CloseFor(this);
            Sync?.Clear();
            Renderer?.Dispose();
            Renderer = null;
        }

        // ─────────────────────────────── 存档 ───────────────────────────────

        public CombatSiteRecord Snapshot()
        {
            if (IsDisposed)
            {
                return null;
            }
            byte[] bytes = Kernel.Serialize();
            PruneDepartedCredits();
            var departed = new List<int>(_departedUnitMachine.Keys);
            departed.Sort();
            var departedMachines = new int[departed.Count];
            for (int i = 0; i < departed.Count; i++)
            {
                departedMachines[i] = _departedUnitMachine[departed[i]];
            }
            return new CombatSiteRecord
            {
                DepartedUnits = departed.ToArray(),
                DepartedMachines = departedMachines,
                SiteId = SiteId,
                FormatVersion = CombatConst.FormatVersion,
                KernelSteps = Kernel.Steps,
                Units = Kernel.SlotCount,
                Projectiles = Kernel.ProjectileCount,
                Payload = Convert.ToBase64String(bytes),
                Keys = _keys.ToArray(),
            };
        }

        /// <summary>从快照恢复内核与映射。失败时内核保持空，返回原因文本键（调用方按记录重建并发通知）。
        /// 恢复后调用方负责与记录对账（记录是机器 / 敌人存在性的真相）。</summary>
        public bool TryRestore(CampaignState state, CombatSiteRecord rec, out string reasonKey)
        {
            reasonKey = null;
            if (rec == null || string.IsNullOrEmpty(rec.Payload))
            {
                reasonKey = "combat.load.reason.bad_payload";
                return false;
            }
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(rec.Payload);
            }
            catch (FormatException)
            {
                reasonKey = "combat.load.reason.bad_payload";
                return false;
            }
            int loadedFormat = CombatKernel.PeekFormat(bytes);
            CombatLoadResult r = Kernel.Load(bytes);
            _matterBornSeen = _matterEntersSeen = -1; // 读档后内核计数换了基线：下一次以读进来的值为起点，不拿旧计数比
            if (r != CombatLoadResult.Ok)
            {
                reasonKey = r switch
                {
                    CombatLoadResult.BadMagic => "combat.load.reason.bad_magic",
                    CombatLoadResult.UnknownFormat => "combat.load.reason.unknown_format",
                    CombatLoadResult.BadChecksum => "combat.load.reason.bad_checksum",
                    CombatLoadResult.Truncated => "combat.load.reason.truncated",
                    CombatLoadResult.ReservedTrait => "combat.load.reason.reserved_trait",
                    _ => "combat.load.reason.invalid_value",
                };
                if (r == CombatLoadResult.ReservedTrait)
                {
                    Log.Error($"[CombatSite] {SiteId} 战斗快照里有单位带着未登记为正式内容的底盘特性（自检测试底盘行混进了存档），拒绝读入，按记录重建。");
                }
                return false;
            }
            _keys.Clear();
            _keyIndex.Clear();
            if (rec.Keys != null)
            {
                for (int i = 0; i < rec.Keys.Length; i++)
                {
                    string k = rec.Keys[i] ?? string.Empty;
                    _keys.Add(k);
                    _keyIndex[k] = i;
                }
            }
            _machineUnit.Clear();
            _selfDefenseLogged.Clear(); // EMGR-CMD-01
            _unitMachine.Clear();
            _departedUnitMachine.Clear();
            int departedRows = Math.Min(rec.DepartedUnits?.Length ?? 0, rec.DepartedMachines?.Length ?? 0);
            for (int i = 0; i < departedRows; i++)
            {
                _departedUnitMachine[rec.DepartedUnits[i]] = rec.DepartedMachines[i]; // FG15-SYS-01：读档后已撤离机器仍能分到
            }
            _departedPruneAt = Math.Max(64, departedRows * 2);
            _enemyUnit.Clear();
            _unitEnemy.Clear();
            MarkMirrorsDirty();
            _mirrorBase.Clear(); // FG11-FAC-01：读档后复制前武器按敌人行重编（MirrorCopy）
            _markerByUnit.Clear();
            _unitLabels.Clear();
            _weaponIndex.Clear();
            ClearTurretMaps();
            ClearDefenseMaps();
            ClearDroneMaps();
            ClearSiegeMaps();
            for (int w = 0; w < Kernel.WeaponCount; w++)
            {
                if (Kernel.TryGetWeapon(w, out CombatWeapon cw))
                {
                    // FG2-FW-02：与 WeaponIndex 同一把键（武器参数的完整字节，含读法）——两边不一致时读档后会给同一把武器再开一行，单位的武器下标跟着变。
                    _weaponIndex[CombatKernel.WeaponKey(cw)] = w;
                }
            }
            _profileIndex.Clear();
            // EMG4-LOOT-01 修复轮 2（B10 / FGR-BASE-021）：行为参数表与武器表同样按快照重建去重键——不重建的话读档后 RefreshMachineWeapon / 炮塔重推
            // 查不到旧行、追加一行新下标，SetBehaviorProfile 把它当成“换了行”清掉潜伏 / 架设 / 喷灌臂状态，参数表还随每次读档变长。重复键取最小下标（= 连续跑时第一次登记的那行）。
            for (int p = 0; p < Kernel.ProfileCount; p++)
            {
                if (Kernel.TryGetProfile(p, out CombatBehaviorProfile cp))
                {
                    string pk = CombatKernel.ProfileKey(cp);
                    if (!_profileIndex.ContainsKey(pk))
                    {
                        _profileIndex[pk] = p;
                    }
                }
            }
            var orphans = new List<int>();
            for (int slot = 0; slot < Kernel.SlotCount; slot++)
            {
                CombatUnitView v = Kernel.ViewAt(slot);
                if (v.Kind == CombatUnitKind.Machine)
                {
                    if (v.ExtKey > 0 && MachineRegistry.TryGetRecord(v.ExtKey, out MachineRecord mrec) && !_machineUnit.ContainsKey(v.ExtKey))
                    {
                        AttachMachine(mrec, v.Id);
                        _machineWeapons[v.ExtKey] = new MachineWeaponInfo { WeaponIndex = v.Weapon };
                    }
                    else
                    {
                        orphans.Add(v.Id); // 记录已不存在的机器：内核单位移除（记录是存在性的真相）。
                    }
                }
                else if (v.Kind == CombatUnitKind.Structure && v.Faction == CombatFaction.Player)
                {
                    if (!RestoreSiegeMap(v) && !RestoreDroneMap(v)) // FG6-DEF-05：攻城建筑结构单位区间；FG6-DEF-03：外部键落在无人机区间的是维修无人机
                    {
                        RestoreDefenseMap(v);
                    }
                    // FG6-DEF-02：己方结构单位 = 防御建筑（外部键 = 防御序号）；敌方 / 中立的结构单位照旧按字符串键。
                }
                else if (v.Kind == CombatUnitKind.Enemy || v.Kind == CombatUnitKind.Structure)
                {
                    if (v.ExtKey >= 0 && v.ExtKey < _keys.Count && !string.IsNullOrEmpty(_keys[v.ExtKey]))
                    {
                        _enemyUnit[_keys[v.ExtKey]] = v.Id;
                        _unitEnemy[v.Id] = _keys[v.ExtKey];
                    }
                }
                else if (v.Kind == CombatUnitKind.Turret)
                {
                    RestoreTurretMap(v); // FG6-DEF-01：记录在案的炮塔（外部键 > 0）；原型炮塔（-1）照旧是匿名单位。
                }
            }
            foreach (int id in orphans)
            {
                Kernel.Despawn(id);
            }
            if (loadedFormat > 0 && loadedFormat < CombatConst.FormatVersion)
            {
                RefreshLegacyEnemyProfiles(state);
            }
            // FG2-FW-04：读档后内核的累计值换了一份（纪元 +1）→ 当场重取反馈基线：读档前后的差不算新触发，读档后的第一步照常结算。
            ReactionFeedback.Prime(Kernel, FeedCursor);
            return true;
        }

        /// <summary>
        /// FG15-SYS-01（DEBT-FG9FAC02-06，B10）：读进来的是旧格式快照（写快照时还没有之后加的行为参数族：铸造 14、澄净 15、超频 21、白潮 25……，那些参数读成 0）——
        /// 已存在的敌人按敌人表（同一个出生入口 <see cref="EnemySpawnBuilder.TryBuild"/>）重算行为参数，与快照里的不同才换行（运行状态不清）。
        /// 当前格式的快照不走这里（新档读档逐位一致）。O(本地点敌人数)，只在读档时一次。
        /// </summary>
        private void RefreshLegacyEnemyProfiles(CampaignState state)
        {
            if (state?.RegionEnemies == null || _unitEnemy.Count == 0)
            {
                return;
            }
            var byId = new Dictionary<string, RegionEnemyRecord>(StringComparer.Ordinal);
            foreach (RegionEnemyRecord e in state.RegionEnemies)
            {
                if (e != null && !string.IsNullOrEmpty(e.EnemyInstanceId))
                {
                    byId[e.EnemyInstanceId] = e;
                }
            }
            var units = new List<KeyValuePair<int, string>>(_unitEnemy);
            units.Sort((a, b) => a.Key.CompareTo(b.Key)); // 确定性：按单位 ID
            foreach (KeyValuePair<int, string> ue in units)
            {
                if (!byId.TryGetValue(ue.Value, out RegionEnemyRecord rec)
                    || !EnemySpawnBuilder.TryBuild(this, state, rec, RegionEnemySites.For(rec.RegionId), out CombatSpawn fresh) || fresh.BehaviorProfile < 0)
                {
                    continue;
                }
                if (!Kernel.TryGetProfileOf(ue.Key, out CombatBehaviorProfile old) || CombatKernel.ProfileKey(old) != CombatKernel.ProfileKey(Kernel.TryGetProfile(fresh.BehaviorProfile, out CombatBehaviorProfile np) ? np : default))
                {
                    Kernel.RefreshBehaviorProfile(ue.Key, fresh.BehaviorProfile);
                    LegacyProfilesRefreshed++;
                }
            }
        }

        /// <summary>自检读点：读旧格式快照时按敌人表刷新了行为参数的敌人数（本进程累计）。</summary>
        public static int LegacyProfilesRefreshed { get; private set; }

        /// <summary>内核里有、但记录说“已不在本地点 / 不存在”的机器（读档对账用）。</summary>
        public List<int> MachinesNotIn(Func<int, bool> belongsHere)
        {
            var list = new List<int>();
            foreach (int logicId in _machineUnit.Keys)
            {
                if (!belongsHere(logicId))
                {
                    list.Add(logicId);
                }
            }
            return list;
        }

        /// <summary>读档对账后刷新全部机器的武器参数（装配可能在存档后版本迁移过）。</summary>
        public void RefreshAllMachineWeapons(CampaignState state)
        {
            foreach (int logicId in new List<int>(_machineUnit.Keys))
            {
                RefreshMachineWeapon(state, logicId);
            }
        }
    }
}
