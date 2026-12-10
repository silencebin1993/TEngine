using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Signal;
using GameLogic.Localization;
using GameLogic.MetabolicSlice.Bag;
using GameLogic.MetabolicSlice.CardDefs;
using GameLogic.MetabolicSlice.Grid;
using GameLogic.MetabolicSlice.Graph;

namespace GameLogic.Campaign.Blueprint
{
    /// <summary>通用装/卸/画边结果，镜像仓库既有 <c>FactoryOpResult</c>/<c>MachineOpResult</c> 写法
    /// （Success + 稳定 Code + 人读 Message），不静默失败（IC-REQ-013 Reject-to-safe 也要可见）。</summary>
    public readonly struct CircuitOpResult
    {
        public readonly bool Success;
        public readonly string Code;
        public readonly string Message;

        private CircuitOpResult(bool success, string code, string message)
        {
            Success = success;
            Code = code;
            Message = message;
        }

        public static CircuitOpResult Ok() => new CircuitOpResult(true, null, null);
        public static CircuitOpResult Fail(string code, string message) => new CircuitOpResult(false, code, message);
    }

    /// <summary>PRIMITIVE-FULL-DEMO-SPEC.md §3.4/§3.5 点名的保存期校验问题，供 UI 逐项高亮。</summary>
    public enum CircuitIssueCode
    {
        HasCycle,
        NoValidPath,
        TooManyPaths,
        IsolatedChip,
        LoadExceeded,
        FirmwareTooMany,
        FirmwareUnknown,
        UnknownOrIllegalChip,
        /// <summary>FG1-SIG-01（FGR-SIG-012）：机器电路里装了核心固件——核心固件只能由信号携带。</summary>
        FirmwareCoreSignalOnly,
        /// <summary>FG1-SIG-06（FGR-SIG-060）：机器电路里装了未破解的敌方固件——破解前只能由信号裸跑。</summary>
        FirmwareRawSignalOnly,
        /// <summary>FG1-SIG-06 修复轮：机器电路里装了没有机器电路实现的固件——只能放进信号核（FG2-FW-02 起装甲击穿有原生读法，已可装）。</summary>
        FirmwareNoMachineImpl,
        /// <summary>FG2-FW-02（FGR-FW-012）：固定底盘（炮塔）上装了不兼容的作战组件（冲刺器：依赖机体位移）。</summary>
        ComponentNotOnFixedChassis,
        /// <summary>EMG1-FW-01（FGR-EMG-193 第 2 条）：同一台机器装了两件同名部件（旧存档 / 外部改动）——库存不动，蓝图标红、拒绝再保存（文本 emg.compile.part_duplicate）。</summary>
        PartDuplicate,
        /// <summary>EMG4-LOOT-01（FGR-FAC-009）：一台机器装的阵营标志组件超过上限 emg.flag.max_per_machine。</summary>
        FlagLimit,
    }

    public sealed class CircuitIssue
    {
        public CircuitIssueCode Code;
        public string Message;
        public int[] Slots;
    }

    public sealed class CircuitValidationResult
    {
        public readonly List<CircuitIssue> Issues = new List<CircuitIssue>();
        public int PathCount;
        public bool IsValid => Issues.Count == 0;

        public void Add(CircuitIssueCode code, string message, params int[] slots)
        {
            Issues.Add(new CircuitIssue { Code = code, Message = message, Slots = slots });
        }
    }

    /// <summary>ER4-PRIM-02 STORY-EXECUTION-CARDS.md 第1/2条：正式 3×3 电路板的可变草稿——装/卸芯片、
    /// 画/删有向边、有序固件槽、撤销/重做、校验、签名、与既有 <see cref="SlotGrid"/>/<see cref="PathCompiler"/>
    /// 的投影互转。
    ///
    /// 这是 UI 层（<c>CircuitBoardPanelUIToolkit</c>）与自动化测试共用的唯一编辑模型；UI 不得绕过本类
    /// 直接改 <see cref="BlueprintVersionRecord"/> 字段。编辑的只是草稿——<see cref="ToVersion"/>
    /// 显式调用才落成新版本，不改场上机器（PRIMITIVE-FULL-DEMO-SPEC.md §3.2 第2条）。</summary>
    public sealed class BlueprintCircuitBoard
    {
        /// <summary>FG1-SIG-01：核心固件被拒绝放进机器电路时的原因码（文本 signal.reason.core_signal_only）。</summary>
        public const string CoreSignalOnlyCode = "core_signal_only";

        /// <summary>FG1-SIG-06：未破解的敌方固件被拒绝放进机器电路时的原因码（文本 signal.reason.raw_signal_only）。</summary>
        public const string RawSignalOnlyCode = "raw_signal_only";

        /// <summary>FG1-SIG-06 修复轮：没有机器电路可编译实现的固件（破解后的装甲击穿）被固件槽拒绝时的原因码（文本 signal.reason.no_machine_impl）。</summary>
        public const string NoMachineImplCode = "firmware_no_machine_impl";

        public string ChassisId;
        public string PrimaryId;
        public string UtilityId;
        public string StructureId;

        /// <summary>EMG1-FW-01（FGR-EMG-193 第 2 条）：同名部件每台机器限装 1 件（原因码 / 文本键）。判定只比部件 ID 是否相同，不认具体部件。</summary>
        public const string PartDuplicateCode = "part_duplicate";
        public const string PartDuplicateKey = "emg.compile.part_duplicate";

        /// <summary>候选部件是否与本机其它部件位上已装的同名（<paramref name="ownSlot"/>：0 主组件 / 1 功能组件 / 2 结构，自身位不算）。</summary>
        public bool IsPartDuplicate(string candidate, int ownSlot)
        {
            string[] parts = { PrimaryId, UtilityId, StructureId };
            for (int i = 0; i < parts.Length; i++)
            {
                if (i != ownSlot && !string.IsNullOrEmpty(candidate) && parts[i] == candidate)
                {
                    return true;
                }
            }
            return false;
        }

        public const string FlagLimitKey = "emg.compile.flag_limit";

        /// <summary>EMG4-LOOT-01（FGR-FAC-009“一台机器可以混装不同阵营的标志组件，数量上限与兼容代价”）：每台机器最多装几件阵营标志组件（初值 2）。
        /// 兼容代价沿用跨阵营蓝图的“异派技术”暴露（<see cref="CampaignExposureLedger"/>，FactionTags ≥ 2）。</summary>
        public static int MaxFlagParts => Grid.GridContent.TryGetTuning("emg.flag.max_per_machine", out float v) ? Math.Max(0, (int)Math.Round(v)) : 2;

        /// <summary>本机部件位里的阵营标志组件件数（内容定义带阵营的部件）。</summary>
        public int FlagPartCount()
        {
            int n = 0;
            foreach (string id in new[] { PrimaryId, UtilityId, StructureId })
            {
                n += !string.IsNullOrEmpty(id) && MechanicalContentFacade.TryGet(id, out MechanicalContentDef d) && !string.IsNullOrEmpty(d.Faction) ? 1 : 0;
            }
            return n;
        }

        /// <summary>本机部件位里重复的同名部件数（0 = 没有重复）。读档后蓝图校验用。</summary>
        public int DuplicatePartCount()
        {
            string[] parts = { PrimaryId, UtilityId, StructureId };
            int n = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                for (int j = i + 1; j < parts.Length; j++)
                {
                    n += !string.IsNullOrEmpty(parts[i]) && parts[i] == parts[j] ? 1 : 0;
                }
            }
            return n;
        }

        /// <summary>机器固件槽数（FGR-EMG-039：阶段 1～2 不改）；程序根节点容量 C0 = 本值 + 接入口配额（FGR-EMG-032）。</summary>
        public const int FirmwareSlotCount = 2;

        /// <summary>固定长度 2，index0/1 对应两个独立有序固件槽；null/空串＝空槽。</summary>
        public string[] FirmwareSlots = new string[FirmwareSlotCount];

        /// <summary>固定长度 9，index0/8 由 <see cref="SyncFixedSlots"/> 自动维护，玩家不可直接改。</summary>
        public string[] SlotContentIds = new string[BlueprintCircuitLayout.SlotCount];

        /// <summary>ER4-PRIM-03：与 <see cref="SlotContentIds"/> 平行的 9 槽 <c>PrimitiveChipRecord.PartId</c>
        /// 对应表——记录"这个槽具体是仓里哪一个物理实例"，与"槽里装的是什么内容"分开。0/8 固定槽与空闲槽
        /// 恒为 null。本类不直接维护实例账本身（不引用 <c>PrimitiveInventory</c>，避免电路板模型反向依赖
        /// 仓储层）——<see cref="TryPlaceChip"/>/<see cref="TryRemoveChip"/> 只负责"内容变了就清空旧的实例
        /// 关联"这一自愈规则，真正把某实例绑定到某槽是调用方（<c>PrimitiveInventory.TryMoveToDraft</c>）
        /// 在装/卸成功后显式赋值的职责。</summary>
        public string[] SlotPartIds = new string[BlueprintCircuitLayout.SlotCount];

        /// <summary>FG1-SIG-02（FGR-SIG-020）：接入口所在的格（1～7）；<see cref="BlueprintCircuitLayout.NoUplink"/>（0）= 没有接入口。
        /// 接入口是一个**空格**：AI 驾驶时按空槽处理（照样传导、不产生芯片效果，FGR-SIG-021）；
        /// 你接入时信号核的固件插在这一格（<see cref="UplinkCompiler"/>）。只经 <see cref="TrySetUplink"/> / <see cref="TryClearUplink"/> 改，参与撤销重做。</summary>
        public int UplinkSlot = BlueprintCircuitLayout.NoUplink;

        public bool HasUplink => BlueprintCircuitLayout.IsUplinkCandidate(UplinkSlot);

        private readonly List<(int From, int To)> _edges = new List<(int, int)>();
        public IReadOnlyList<(int From, int To)> Edges => _edges;

        private readonly Stack<Snapshot> _undo = new Stack<Snapshot>();
        private readonly Stack<Snapshot> _redo = new Stack<Snapshot>();

        public int UndoDepth => _undo.Count;
        public int RedoDepth => _redo.Count;

        // ── 构造 ─────────────────────────────────────────────────────────────────

        public static BlueprintCircuitBoard CreateDefault(string chassisId, string primaryId, string utilityId,
            string structureId, IReadOnlyList<string> orderedFirmwareIds)
        {
            var board = new BlueprintCircuitBoard
            {
                ChassisId = chassisId,
                PrimaryId = primaryId,
                UtilityId = utilityId,
                StructureId = structureId,
            };
            if (orderedFirmwareIds != null)
            {
                for (int i = 0; i < orderedFirmwareIds.Count && i < 2; i++)
                {
                    if (!string.IsNullOrEmpty(orderedFirmwareIds[i]))
                    {
                        board.FirmwareSlots[i] = orderedFirmwareIds[i];
                    }
                }
            }
            board.SyncFixedSlots();
            foreach ((int from, int to) in BlueprintCircuitLayout.DefaultLine)
            {
                board._edges.Add((from, to));
            }
            return board;
        }

        /// <summary>从已保存版本还原草稿。旧 schema（<see cref="BlueprintVersionRecord.CircuitSlotContentIds"/>
        /// 为空）时按 <see cref="CreateDefault"/> 迁入默认合法板——迁移入口见
        /// <see cref="BlueprintCircuitDefaults.EnsureCircuitDataSeeded"/>，本方法本身只做"给定完整数据就还原、
        /// 数据缺失就退回默认"这一件事，不做落盘。</summary>
        public static BlueprintCircuitBoard FromVersion(BlueprintVersionRecord version)
        {
            if (version == null)
            {
                return CreateDefault(null, null, null, null, Array.Empty<string>());
            }

            if (version.CircuitSlotContentIds == null || version.CircuitSlotContentIds.Length != BlueprintCircuitLayout.SlotCount)
            {
                return CreateDefault(version.ChassisId, version.PrimaryId, version.UtilityId, version.StructureId,
                    version.OrderedFirmwareIds);
            }

            var board = new BlueprintCircuitBoard
            {
                ChassisId = version.ChassisId,
                PrimaryId = version.PrimaryId,
                UtilityId = version.UtilityId,
                StructureId = version.StructureId,
            };
            // JsonUtility 对 string[] 里的 null 元素落盘/读回后会变成 ""（无法表达数组内 null 的既有
            // 局限），必须在读入时立即把 "" 规整回 null，否则 ComputeSignature 等处的 `?? "_"` 判断
            // 会把序列化前(null)与序列化后(空串)当成两种不同状态，导致签名在"第一次存读档"后就漂移
            // （execute_code 20 次往返回归测得的真实 bug，已修复）。
            for (int i = 0; i < BlueprintCircuitLayout.SlotCount; i++)
            {
                string raw = version.CircuitSlotContentIds[i];
                board.SlotContentIds[i] = string.IsNullOrEmpty(raw) ? null : raw;
            }

            string[] fw = version.OrderedFirmwareIds ?? Array.Empty<string>();
            for (int i = 0; i < fw.Length && i < 2; i++)
            {
                board.FirmwareSlots[i] = string.IsNullOrEmpty(fw[i]) ? null : fw[i];
            }

            if (version.CircuitEdges != null)
            {
                foreach (BlueprintCircuitEdgeRecord e in version.CircuitEdges)
                {
                    board._edges.Add((e.From, e.To));
                }
            }

            // ER4-PRIM-03：同样的 JsonUtility null→"" 规整问题，且旧档（本字段落地前保存的版本）该
            // 数组本身可能是 null——两种情况都保持全 null（board.SlotPartIds 字段初始值），不臆造实例。
            if (version.CircuitSlotPartIds != null && version.CircuitSlotPartIds.Length == BlueprintCircuitLayout.SlotCount)
            {
                for (int i = 0; i < BlueprintCircuitLayout.SlotCount; i++)
                {
                    string raw = version.CircuitSlotPartIds[i];
                    board.SlotPartIds[i] = string.IsNullOrEmpty(raw) ? null : raw;
                }
            }

            // FG1-SIG-02：接入口只能在空的 1～7 号格；存档被改坏（指向 0/8、越界或已装芯片的格）时按“没有接入口”读，不臆造。
            int uplink = version.CircuitUplinkSlot;
            board.UplinkSlot = BlueprintCircuitLayout.IsUplinkCandidate(uplink) && string.IsNullOrEmpty(board.SlotContentIds[uplink])
                ? uplink
                : BlueprintCircuitLayout.NoUplink;

            board.SyncFixedSlots();
            return board;
        }

        /// <summary>把草稿写成一条新版本记录（追加语义，version 号由调用方决定，通常是
        /// <c>BlueprintRecord.Versions.Length+1</c>）。不做校验——调用方（UI 的"保存"按钮）必须先
        /// <see cref="Validate"/> 通过才允许调用本方法，这里只负责忠实序列化当前草稿状态。</summary>
        public BlueprintVersionRecord ToVersion(int version, float createdAtPlaySeconds)
        {
            SyncFixedSlots();
            var sortedEdges = _edges.OrderBy(e => e.From).ThenBy(e => e.To)
                .Select(e => new BlueprintCircuitEdgeRecord(e.From, e.To)).ToArray();

            return new BlueprintVersionRecord
            {
                Version = version,
                ChassisId = ChassisId,
                PrimaryId = PrimaryId,
                UtilityId = UtilityId,
                StructureId = StructureId,
                OrderedFirmwareIds = new[] { FirmwareSlots[0] ?? string.Empty, FirmwareSlots[1] ?? string.Empty },
                WorkPriorityTemplate = null,
                DoctrineId = null,
                ScrapCost = ComputeScrapCost(),
                PowerCost = ComputePowerCost(FirmwareKinds.AiUsable(FirmwareSlots)), // FG2-FW-01（FG-GAP-028）：AI 驾驶时生效固件的每发耗电之和
                BandwidthCost = ComputeBandwidthCost(),
                HeatBudget = ComputeHeatBudget(),
                FactionTags = ComputeFactionTags(),
                CircuitSlotTypes = BlueprintCircuitLayout.BuildSlotTypes(),
                CircuitSlotContentIds = (string[])SlotContentIds.Clone(),
                CircuitSlotPartIds = (string[])SlotPartIds.Clone(),
                CircuitEdges = sortedEdges,
                CircuitUplinkSlot = HasUplink ? UplinkSlot : BlueprintCircuitLayout.NoUplink,
                ContentVersionAtCompile = CampaignSaveService.CurrentContentVersion,
                CompileSignature = ComputeSignature(),
                CreatedAtPlaySeconds = createdAtPlaySeconds,
            };
        }

        // ── 固定槽同步 ───────────────────────────────────────────────────────────

        /// <summary>0 号源槽保持玩家最后一次选择（默认 <see cref="BlueprintCircuitChipCatalog.DefaultSourceContentId"/>，
        /// 非法/为空时回退默认，不留空）；8 号汇槽永远由 <see cref="PrimaryId"/> 派生，玩家装/卸操作
        /// 完全不影响它——每次改动后调用本方法保持两者与外层装配一致。</summary>
        public void SyncFixedSlots()
        {
            if (!BlueprintCircuitChipCatalog.IsValidSourceContent(SlotContentIds[BlueprintCircuitLayout.SourceSlot]))
            {
                SlotContentIds[BlueprintCircuitLayout.SourceSlot] = BlueprintCircuitChipCatalog.DefaultSourceContentId;
            }
            SlotContentIds[BlueprintCircuitLayout.SinkSlot] = BlueprintCircuitChipCatalog.ResolveSinkContentId(PrimaryId);
            // ER4-PRIM-03：0/8 号固定槽由底盘电源/主组件派生，从不占用基元仓实例——防御性清空，
            // 避免旧数据或调用方误写留下的悬空 PartId 关联。
            SlotPartIds[BlueprintCircuitLayout.SourceSlot] = null;
            SlotPartIds[BlueprintCircuitLayout.SinkSlot] = null;
        }

        /// <summary>玩家在正式电路板 UI 里对 0 号槽做的唯一操作——从已知合法源内容中选择
        /// （当前 CardCatalog 有 organ_core/org_mito/org_chloro 三条，见 DEBT-ER4PRIM01-01 裁决）。</summary>
        public CircuitOpResult TrySetSource(string contentId)
        {
            if (!BlueprintCircuitChipCatalog.IsValidSourceContent(contentId))
            {
                return CircuitOpResult.Fail("unknown_source", GameText.Format("circuit.op.0_is_not_a", contentId));
            }
            CaptureUndo();
            SlotContentIds[BlueprintCircuitLayout.SourceSlot] = contentId;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        // ── 外层槽：底盘/主组件/功能/结构/固件（ER4-BLP-01）────────────────────────
        // PRIMITIVE-FULL-DEMO-SPEC.md §2："蓝图外层仍为 1 底盘、1 主组件、0～1 功能、0～1 结构和最多
        // 2 个有序固件"。以下五个方法是玩家在正式蓝图编辑器里改这些外层槽的唯一入口——校验已解锁
        // （<see cref="MechanicalContentUnlock"/>）、槽位类别匹配（不能把结构塞进主组件槽等"错槽"）、
        // 内容已知；不合法一律 Fail 并保留草稿，不修改任何字段。底盘/主组件变化后必须
        // <see cref="SyncFixedSlots"/>（0/8 固定槽随之联动）。

        public CircuitOpResult TrySetChassis(CampaignState state, string chassisId)
        {
            if (string.IsNullOrEmpty(chassisId))
            {
                return CircuitOpResult.Fail("chassis_required", GameText.Get("circuit.op.the_chassis_cannot_be"));
            }
            string archetype = ChassisCatalog.ResolveArchetype(chassisId) ?? chassisId;
            if (!ChassisCatalog.TryGet(archetype, out MechanicalContentDef def))
            {
                return CircuitOpResult.Fail("unknown_chassis", GameText.Format("circuit.op.0_is_not_a_2", chassisId));
            }
            if (!MechanicalContentUnlock.IsUnlocked(state, archetype))
            {
                return CircuitOpResult.Fail("chassis_locked", GameText.Format("circuit.op.chassis_0_is_locked", def.DisplayName, def.LockedHintText));
            }
            // FG2-FW-02（FGR-FW-012）：换成固定底盘（炮塔）前，已装的不兼容组件要先卸下（不偷偷替玩家拆），给出原因。
            string blocked = IncompatibleComponentNames(chassisId);
            if (blocked != null)
            {
                return CircuitOpResult.Fail(TurretIncompatibleCode, GameText.Format("component.turret.reason.chassis_switch", blocked));
            }
            CaptureUndo();
            ChassisId = chassisId;
            CommitUndo();
            SyncFixedSlots();
            return CircuitOpResult.Ok();
        }

        public CircuitOpResult TrySetPrimary(CampaignState state, string primaryId)
        {
            if (string.IsNullOrEmpty(primaryId))
            {
                return CircuitOpResult.Fail("primary_required", GameText.Get("circuit.op.the_main_component_cannot"));
            }
            if (IsPartDuplicate(primaryId, 0))
            {
                return CircuitOpResult.Fail(PartDuplicateCode, GameText.Get(PartDuplicateKey)); // FGR-EMG-193：同名部件每台限 1 件
            }
            if (!ComponentCatalog.TryGet(primaryId, out MechanicalContentDef def)
                || def.Category != MechanicalContentCategory.MainComponent)
            {
                return CircuitOpResult.Fail("wrong_slot", GameText.Format("circuit.op.0_is_not_a_3", primaryId));
            }
            if (!MechanicalContentUnlock.IsUnlocked(state, primaryId))
            {
                return CircuitOpResult.Fail("primary_locked", GameText.Format("circuit.op.main_component_0_is", def.DisplayName, def.LockedHintText));
            }
            if (!CarrierReadings.CanMount(ChassisId, primaryId, out string turretReason, out _))
            {
                return CircuitOpResult.Fail(TurretIncompatibleCode, GameText.Format(turretReason, def.DisplayName));
            }
            CaptureUndo();
            PrimaryId = primaryId;
            CommitUndo();
            SyncFixedSlots();
            return CircuitOpResult.Ok();
        }

        /// <summary>功能组件 0～1 个；<paramref name="utilityId"/> 传 null/空即卸下（卸下不需要解锁校验）。</summary>
        public CircuitOpResult TrySetUtility(CampaignState state, string utilityId)
        {
            if (string.IsNullOrEmpty(utilityId))
            {
                CaptureUndo();
                UtilityId = null;
                CommitUndo();
                return CircuitOpResult.Ok();
            }
            if (IsPartDuplicate(utilityId, 1))
            {
                return CircuitOpResult.Fail(PartDuplicateCode, GameText.Get(PartDuplicateKey)); // FGR-EMG-193：同名部件每台限 1 件
            }
            if (!ComponentCatalog.TryGet(utilityId, out MechanicalContentDef def)
                || def.Category != MechanicalContentCategory.FunctionComponent)
            {
                return CircuitOpResult.Fail("wrong_slot", GameText.Format("circuit.op.0_is_not_a_4", utilityId));
            }
            if (!MechanicalContentUnlock.IsUnlocked(state, utilityId))
            {
                return CircuitOpResult.Fail("utility_locked", GameText.Format("circuit.op.utility_component_0_is", def.DisplayName, def.LockedHintText));
            }
            if (!CarrierReadings.CanMount(ChassisId, utilityId, out string turretReason, out _))
            {
                return CircuitOpResult.Fail(TurretIncompatibleCode, GameText.Format(turretReason, def.DisplayName));
            }
            CaptureUndo();
            UtilityId = utilityId;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        /// <summary>结构 0～1 个；<paramref name="structureId"/> 传 null/空即卸下。</summary>
        public CircuitOpResult TrySetStructure(CampaignState state, string structureId)
        {
            if (string.IsNullOrEmpty(structureId))
            {
                CaptureUndo();
                StructureId = null;
                CommitUndo();
                return CircuitOpResult.Ok();
            }
            if (IsPartDuplicate(structureId, 2))
            {
                return CircuitOpResult.Fail(PartDuplicateCode, GameText.Get(PartDuplicateKey)); // FGR-EMG-193：同名部件每台限 1 件
            }
            if (!ComponentCatalog.TryGet(structureId, out MechanicalContentDef def)
                || def.Category != MechanicalContentCategory.Structure)
            {
                return CircuitOpResult.Fail("wrong_slot", GameText.Format("circuit.op.0_is_not_a_5", structureId));
            }
            if (!MechanicalContentUnlock.IsUnlocked(state, structureId))
            {
                return CircuitOpResult.Fail("structure_locked", GameText.Format("circuit.op.structure_0_is_locked", def.DisplayName, def.LockedHintText));
            }
            if (IsTopOnlyStructure(structureId) && ChassisCatalog.IsAirChassis(ChassisId))
            {
                return CircuitOpResult.Fail(TurretIncompatibleCode, GameText.Format("component.mount.no_side_func", def.DisplayName));
            }
            CaptureUndo();
            StructureId = structureId;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        // ── 装/卸芯片（1～7）─────────────────────────────────────────────────────

        public CircuitOpResult TryPlaceChip(int slot, string contentId)
        {
            if (BlueprintCircuitLayout.IsFixedSlot(slot))
            {
                return CircuitOpResult.Fail("fixed_slot", GameText.Get("circuit.op.source_slot_0_and"));
            }
            if (slot < 0 || slot >= BlueprintCircuitLayout.SlotCount)
            {
                return CircuitOpResult.Fail("slot_out_of_range", GameText.Format("circuit.op.slot_0_is_out", slot));
            }
            // FG1-SIG-02（FGR-SIG-020）：接入口必须是空格——先取消接入口才能在这一格装芯片。
            if (HasUplink && slot == UplinkSlot)
            {
                return CircuitOpResult.Fail(UplinkCellCode, GameText.Format("circuit.uplink.reason.cell_is_uplink", slot));
            }
            // FG1-SIG-01（FGR-SIG-012）：固件芯片不是 3×3 电路格的内容；核心固件给出专门原因（只能由信号携带）。
            FirmwareKind kind = FirmwareKinds.KindOf(contentId);
            if (kind == FirmwareKind.Core)
            {
                return CircuitOpResult.Fail(CoreSignalOnlyCode, GameText.Get("signal.reason.core_signal_only"));
            }
            // FG1-SIG-06（FGR-SIG-060）：未破解的敌方固件给专门原因（只能由信号裸跑），不当普通“固件不是芯片”。
            if (kind == FirmwareKind.Regular && FirmwareKinds.IsRaw(CampaignSession.Current, contentId))
            {
                return CircuitOpResult.Fail(RawSignalOnlyCode, GameText.Format("signal.reason.raw_signal_only", FirmwareKinds.DisplayName(contentId) ?? contentId));
            }
            if (kind == FirmwareKind.Regular)
            {
                return CircuitOpResult.Fail("illegal_chip", GameText.Get("signal.reason.firmware_not_chip"));
            }
            SlotType slotType = BlueprintCircuitLayout.SlotTypeAt(slot);
            if (!BlueprintCircuitChipCatalog.IsValidChipContent(contentId, slotType))
            {
                return CircuitOpResult.Fail("illegal_chip",
                    GameText.Format("circuit.op.0_cannot_go_in", contentId, slot, slotType));
            }
            // ER4-PRIM-03 execute_code 实测发现的真实缺陷：本方法此前对已占用槽位无条件覆盖写
            // SlotContentIds[slot]，不做"槽位已空"校验。ER4-PRIM-02 自身校验从未测过这个场景（当时
            // 槽内容只是字符串，覆盖不产生可观察后果），但基元仓接入真实实例账后，覆盖会让旧实例的
            // PrimitiveChipRecord 停留在 Draft/DraftSlot 却再也没有真正占着这个槽——实例账"仓/草稿/
            // 待领取恰处一地"的不变量被打破（AC-PRM-006）。必须先卸下已占用内容（TryRemoveChip）才能
            // 装新内容，与 UI 上"装/卸是两个显式动作"的既有设计一致，不是回归而是补齐一直缺失的校验。
            if (!string.IsNullOrEmpty(SlotContentIds[slot]))
            {
                return CircuitOpResult.Fail("slot_occupied", GameText.Format("circuit.op.slot_0_is_already", slot));
            }
            CaptureUndo();
            SlotContentIds[slot] = contentId;
            // ER4-PRIM-03：新内容落进这个槽，旧的实例关联（如果有）不再有效——真正把新内容绑定到某个
            // 仓内实例是调用方（PrimitiveInventory.TryMoveToDraft）在本方法返回 Success 后显式赋值
            // SlotPartIds[slot] 的职责，这里只负责不留悬空引用。
            SlotPartIds[slot] = null;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        public CircuitOpResult TryRemoveChip(int slot)
        {
            if (BlueprintCircuitLayout.IsFixedSlot(slot))
            {
                return CircuitOpResult.Fail("fixed_slot", GameText.Get("circuit.op.source_slot_0_and_2"));
            }
            if (slot < 0 || slot >= BlueprintCircuitLayout.SlotCount)
            {
                return CircuitOpResult.Fail("slot_out_of_range", GameText.Format("circuit.op.slot_0_is_out", slot));
            }
            if (string.IsNullOrEmpty(SlotContentIds[slot]))
            {
                return CircuitOpResult.Fail("slot_already_empty", GameText.Format("circuit.op.slot_0_is_already_2", slot));
            }
            CaptureUndo();
            SlotContentIds[slot] = null;
            SlotPartIds[slot] = null;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        // ── 画/删边 ──────────────────────────────────────────────────────────────

        public CircuitOpResult TryAddEdge(int from, int to)
        {
            SlotGrid probe = ToSlotGrid();
            if (!probe.TryAddEdge(from, to))
            {
                string reason = DescribeEdgeRejection(from, to, probe);
                return CircuitOpResult.Fail("illegal_edge", reason);
            }
            CaptureUndo();
            _edges.Add((from, to));
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        public CircuitOpResult TryRemoveEdge(int from, int to)
        {
            int before = _edges.Count;
            var kept = _edges.Where(e => !(e.From == from && e.To == to)).ToList();
            if (kept.Count == before)
            {
                return CircuitOpResult.Fail("edge_not_found", GameText.Format("circuit.op.there_is_no_wire", from, to));
            }
            CaptureUndo();
            _edges.Clear();
            _edges.AddRange(kept);
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        private static string DescribeEdgeRejection(int from, int to, SlotGrid grid)
        {
            if (from == to) return GameText.Get("circuit.op.a_slot_cannot_be");
            if (from < 0 || from >= BlueprintCircuitLayout.SlotCount || to < 0 || to >= BlueprintCircuitLayout.SlotCount)
                return GameText.Get("circuit.op.slot_out_of_range");
            if (!SlotGrid.IsAdjacent(from, to)) return GameText.Format("circuit.op.slots_0_and_1", from, to);
            foreach (DirectedEdge e in grid.Edges)
            {
                if (e.From == from && e.To == to) return GameText.Format("circuit.op.wire_0_1_already", from, to);
            }
            return GameText.Get("circuit.op.wire_limit_reached_2");
        }

        // ── 接入口（FG1-SIG-02，FGR-SIG-020）───────────────────────────────────────

        public const string UplinkFixedSlotCode = "uplink_fixed_slot";
        public const string UplinkOutOfRangeCode = "uplink_out_of_range";
        public const string UplinkOccupiedCode = "uplink_slot_occupied";
        public const string UplinkSecondCode = "uplink_already_marked";
        public const string UplinkSameCode = "uplink_same_slot";
        public const string UplinkNoneCode = "uplink_none";
        public const string UplinkCellCode = "uplink_cell";

        /// <summary>把 <paramref name="slot"/> 标为接入口。只能标空的 1～7 号格；每张蓝图最多 1 个（已有时拒绝并说明，
        /// 不偷偷搬走——玩家要换位置就先取消再标，两步都能撤销）。失败不改任何字段、不进撤销栈。</summary>
        public CircuitOpResult TrySetUplink(int slot)
        {
            if (BlueprintCircuitLayout.IsFixedSlot(slot))
            {
                return CircuitOpResult.Fail(UplinkFixedSlotCode, GameText.Get(slot == BlueprintCircuitLayout.SourceSlot
                    ? "circuit.uplink.reason.source_slot"
                    : "circuit.uplink.reason.sink_slot"));
            }
            if (slot < 0 || slot >= BlueprintCircuitLayout.SlotCount)
            {
                return CircuitOpResult.Fail(UplinkOutOfRangeCode, GameText.Format("circuit.uplink.reason.out_of_range", slot));
            }
            if (HasUplink && UplinkSlot == slot)
            {
                return CircuitOpResult.Fail(UplinkSameCode, GameText.Format("circuit.uplink.reason.same_slot", slot));
            }
            if (HasUplink)
            {
                return CircuitOpResult.Fail(UplinkSecondCode, GameText.Format("circuit.uplink.reason.second", UplinkSlot));
            }
            if (!string.IsNullOrEmpty(SlotContentIds[slot]))
            {
                return CircuitOpResult.Fail(UplinkOccupiedCode, GameText.Format("circuit.uplink.reason.occupied", slot));
            }
            CaptureUndo();
            UplinkSlot = slot;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        /// <summary>FG1-SIG-02：<paramref name="slot"/> 是否在某条“0 号源 → 8 号汇”的<b>简单路径</b>（不重复经过格）上——
        /// 只看导线拓扑，不看格里装了什么；口径与 <see cref="GameLogic.MetabolicSlice.Graph.PathCompiler"/> 枚举路径相同
        /// （DFS、visited 防环），所以双向回边挂出来的“可达但不在任何简单路径上”的格不算接通。
        /// 接入口不在路径上时，插进去的固件不接通、不生效。9 格电路，DFS 规模固定。</summary>
        public bool IsOnSourceSinkPath(int slot)
        {
            if (slot < 0 || slot >= BlueprintCircuitLayout.SlotCount)
            {
                return false;
            }
            var visited = new bool[BlueprintCircuitLayout.SlotCount];
            var stack = new List<int>(BlueprintCircuitLayout.SlotCount);
            visited[BlueprintCircuitLayout.SourceSlot] = true;
            stack.Add(BlueprintCircuitLayout.SourceSlot);
            return WalkSimplePaths(BlueprintCircuitLayout.SourceSlot, slot, visited, stack);
        }

        /// <summary>与 PathCompiler.Walk 同构：走到汇（且不是起点）时记一条路径，然后继续沿导线走。</summary>
        private bool WalkSimplePaths(int current, int target, bool[] visited, List<int> stack)
        {
            if (stack.Count > 1 && current == BlueprintCircuitLayout.SinkSlot && stack.Contains(target))
            {
                return true;
            }
            foreach ((int from, int to) in _edges)
            {
                if (from != current || to < 0 || to >= visited.Length || visited[to])
                {
                    continue;
                }
                visited[to] = true;
                stack.Add(to);
                bool hit = WalkSimplePaths(to, target, visited, stack);
                stack.RemoveAt(stack.Count - 1);
                visited[to] = false;
                if (hit)
                {
                    return true;
                }
            }
            return false;
        }

        public CircuitOpResult TryClearUplink()
        {
            if (!HasUplink)
            {
                return CircuitOpResult.Fail(UplinkNoneCode, GameText.Get("circuit.uplink.reason.none"));
            }
            CaptureUndo();
            UplinkSlot = BlueprintCircuitLayout.NoUplink;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        // ── 固件 ─────────────────────────────────────────────────────────────────

        public CircuitOpResult TrySetFirmware(CampaignState state, int index, string firmwareId)
        {
            if (index != 0 && index != 1)
            {
                return CircuitOpResult.Fail("firmware_index_out_of_range", GameText.Get("circuit.op.there_are_only_firmware"));
            }
            if (string.IsNullOrEmpty(firmwareId))
            {
                // UI 下拉框的"（空）"选项落到这里——语义等同显式调用 TryClearFirmware，不当非法输入报错。
                return TryClearFirmware(index);
            }
            // FG1-SIG-01（FGR-SIG-012）：核心固件放不进机器电路。种类只读 fg.TbFirmwareKind（Signal.FirmwareKinds），不按 ID 写特例。
            // FG1-SIG-05：先判核心——标记跳转这类没有 gene 等价实现的核心固件也给“只能由信号携带”，而不是“无可编译等价实现”。
            // FG6-DEF-01（FGT-SIG-003“裸跑固件放不进炮塔”、DEBT-FG1SIG06-01）：固定底盘蓝图 = 炮塔的固件槽，宿主按炮塔判定、原因写“不能装进炮塔”。
            FirmwareHost host = CarrierReadings.IsFixedChassis(ChassisId) ? FirmwareHost.Turret : FirmwareHost.MachineCircuit;
            if (FirmwareKinds.IsCore(firmwareId))
            {
                return host == FirmwareHost.Turret
                    ? CircuitOpResult.Fail(CoreSignalOnlyCode, GameText.Format("signal.reason.core_turret", FirmwareKinds.DisplayName(firmwareId) ?? firmwareId))
                    : CircuitOpResult.Fail(CoreSignalOnlyCode, GameText.Get("signal.reason.core_signal_only"));
            }
            // FG1-SIG-06（FGR-SIG-060、FGT-SIG-003）：未破解的敌方固件、没有机器电路实现的固件放不进机器电路——同一判定 FirmwareKinds.CanInstall
            // （信号核 / 机器 / 炮塔）；原因码按失败原因映射（不是固件 → firmware_unknown，未破解 → raw_signal_only，无机器实现 → firmware_no_machine_impl）。
            if (!FirmwareKinds.CanInstall(state, firmwareId, host, out string reasonKey))
            {
                if (FirmwareKinds.IsRawReason(reasonKey))
                {
                    Economy.ItemProtocol.NoteRejected(); // FG8-LOOT-01：装配未破解的敌方固件被拒 → 第一次被拒绝的引导钩子
                }
                return CircuitOpResult.Fail(FirmwareKinds.InstallFailureCode(reasonKey), GameText.Format(reasonKey, FirmwareKinds.DisplayName(firmwareId) ?? firmwareId));
            }
            if (!FirmwareCatalog.TryGet(firmwareId, out MechanicalContentDef def))
            {
                return CircuitOpResult.Fail("firmware_unknown", GameText.Format("circuit.op.0_is_not_a_6", firmwareId));
            }
            if (!MechanicalContentUnlock.IsUnlocked(state, firmwareId))
            {
                return CircuitOpResult.Fail("firmware_locked", GameText.Format("circuit.op.firmware_0_is_locked", def.DisplayName, def.LockedHintText));
            }
            CaptureUndo();
            FirmwareSlots[index] = firmwareId;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        public CircuitOpResult TryClearFirmware(int index)
        {
            if (index != 0 && index != 1)
            {
                return CircuitOpResult.Fail("firmware_index_out_of_range", GameText.Get("circuit.op.there_are_only_firmware"));
            }
            CaptureUndo();
            FirmwareSlots[index] = null;
            CommitUndo();
            return CircuitOpResult.Ok();
        }

        // ── 撤销/重做 ────────────────────────────────────────────────────────────

        private sealed class Snapshot
        {
            public string[] Slots;
            public string[] PartIds;
            public List<(int, int)> Edges;
            public string[] Firmware;
            public int Uplink;
            // FG2-FW-02：外层槽也进撤销（此前换底盘 / 主组件 / 功能 / 结构会推一条撤销，但撤销只还原内层，主组件原样不动——B03）。
            public string Chassis;
            public string Primary;
            public string Utility;
            public string Structure;
        }

        private Snapshot TakeSnapshot() => new Snapshot
        {
            Slots = (string[])SlotContentIds.Clone(),
            PartIds = (string[])SlotPartIds.Clone(),
            Edges = new List<(int, int)>(_edges),
            Firmware = (string[])FirmwareSlots.Clone(),
            Uplink = UplinkSlot,
            Chassis = ChassisId,
            Primary = PrimaryId,
            Utility = UtilityId,
            Structure = StructureId,
        };

        private Snapshot _pendingUndo;

        private void CaptureUndo()
        {
            _pendingUndo = TakeSnapshot();
        }

        private void CommitUndo()
        {
            if (_pendingUndo == null)
            {
                return;
            }
            _undo.Push(_pendingUndo);
            _pendingUndo = null;
            while (_undo.Count > BlueprintCircuitLayout.MaxUndoRedoSteps)
            {
                // Stack 没有 RemoveOldest；转数组裁剪最旧的一条（栈底）后重建，20 步以内代价可忽略。
                var arr = _undo.ToArray(); // [0]=最新...[n-1]=最旧
                _undo.Clear();
                for (int i = arr.Length - 2; i >= 0; i--) _undo.Push(arr[i]);
            }
            _redo.Clear();
        }

        public bool Undo()
        {
            if (_undo.Count == 0)
            {
                return false;
            }
            Snapshot redoSnap = TakeSnapshot();
            Snapshot prev = _undo.Pop();
            Apply(prev);
            _redo.Push(redoSnap);
            while (_redo.Count > BlueprintCircuitLayout.MaxUndoRedoSteps)
            {
                var arr = _redo.ToArray();
                _redo.Clear();
                for (int i = arr.Length - 2; i >= 0; i--) _redo.Push(arr[i]);
            }
            return true;
        }

        public bool Redo()
        {
            if (_redo.Count == 0)
            {
                return false;
            }
            Snapshot undoSnap = TakeSnapshot();
            Snapshot next = _redo.Pop();
            Apply(next);
            _undo.Push(undoSnap);
            return true;
        }

        private void Apply(Snapshot s)
        {
            SlotContentIds = (string[])s.Slots.Clone();
            SlotPartIds = (string[])s.PartIds.Clone();
            _edges.Clear();
            _edges.AddRange(s.Edges);
            FirmwareSlots = (string[])s.Firmware.Clone();
            UplinkSlot = s.Uplink;
            ChassisId = s.Chassis;
            PrimaryId = s.Primary;
            UtilityId = s.Utility;
            StructureId = s.Structure;
        }

        // ── 校验 ─────────────────────────────────────────────────────────────────

        /// <summary>PRIMITIVE-FULL-DEMO-SPEC.md §3.4/§3.5：环/不可达/>4路径/孤立芯片/负载/固件数量与合法性
        /// 全量校验，一次返回所有问题供 UI 同时高亮（不是遇到第一个就停）。</summary>
        public CircuitValidationResult Validate()
        {
            SyncFixedSlots();
            var result = new CircuitValidationResult();

            if (HasCycle(out int[] cycleSlots))
            {
                result.Add(CircuitIssueCode.HasCycle, GameText.Get("circuit.op.the_circuit_has_a"), cycleSlots);
            }

            for (int slot = 1; slot < BlueprintCircuitLayout.SlotCount - 1; slot++)
            {
                if (BlueprintCircuitLayout.IsFixedSlot(slot)) continue;
                if (string.IsNullOrEmpty(SlotContentIds[slot])) continue;
                bool touched = _edges.Any(e => e.From == slot || e.To == slot);
                if (!touched)
                {
                    result.Add(CircuitIssueCode.IsolatedChip, GameText.Format("circuit.op.slot_0_has_a", slot), slot);
                }
            }

            bool hasResolvableSink = !string.IsNullOrEmpty(SlotContentIds[BlueprintCircuitLayout.SinkSlot]);
            if (hasResolvableSink)
            {
                SlotGrid grid = ToSlotGrid();
                List<PathCompiler.CompiledPath> paths = PathCompiler.Compile(grid);
                result.PathCount = paths.Count;
                if (paths.Count == 0)
                {
                    result.Add(CircuitIssueCode.NoValidPath, GameText.Get("circuit.op.no_valid_path_from"));
                }
                else if (paths.Count > BlueprintCircuitLayout.MaxPaths)
                {
                    result.Add(CircuitIssueCode.TooManyPaths,
                        GameText.Format("circuit.op.0_valid_paths_exceed", paths.Count, BlueprintCircuitLayout.MaxPaths));
                }
            }

            if (DuplicatePartCount() > 0)
            {
                result.Add(CircuitIssueCode.PartDuplicate, GameText.Get(PartDuplicateKey));
            }
            int flags = FlagPartCount();
            if (flags > MaxFlagParts)
            {
                result.Add(CircuitIssueCode.FlagLimit, GameText.Format(FlagLimitKey, flags, MaxFlagParts));
            }
            if (!string.IsNullOrEmpty(FirmwareSlots[0]) && !FirmwareCatalog.TryGet(FirmwareSlots[0], out _))
            {
                result.Add(CircuitIssueCode.FirmwareUnknown, GameText.Format("circuit.op.firmware_slot_0_content", FirmwareSlots[0]));
            }
            if (!string.IsNullOrEmpty(FirmwareSlots[1]) && !FirmwareCatalog.TryGet(FirmwareSlots[1], out _))
            {
                result.Add(CircuitIssueCode.FirmwareUnknown, GameText.Format("circuit.op.firmware_slot_1_content", FirmwareSlots[1]));
            }

            // FG1-SIG-01（FGR-SIG-012）：保存校验兜底——草稿里残留的核心固件（例如种类表改了之后的旧草稿）不能保存进机器电路。
            // FG6-DEF-01：固定底盘蓝图（炮塔）的原因写“不能装进炮塔”（与固件槽入口同一宿主判定）。
            bool turretHost = CarrierReadings.IsFixedChassis(ChassisId);
            for (int i = 0; i < FirmwareSlots.Length; i++)
            {
                if (!string.IsNullOrEmpty(FirmwareSlots[i]) && FirmwareKinds.IsCore(FirmwareSlots[i]))
                {
                    result.Add(CircuitIssueCode.FirmwareCoreSignalOnly,
                        GameText.Format(turretHost ? "signal.reason.core_turret" : "signal.reason.core_in_circuit", FirmwareKinds.DisplayName(FirmwareSlots[i]) ?? FirmwareSlots[i]));
                }
                // FG1-SIG-06（FGR-SIG-060）：保存校验兜底——未破解的敌方固件（例如旧草稿）不能保存进机器电路。
                else if (!string.IsNullOrEmpty(FirmwareSlots[i]) && FirmwareKinds.IsRaw(FirmwareSlots[i]))
                {
                    result.Add(CircuitIssueCode.FirmwareRawSignalOnly,
                        GameText.Format(turretHost ? "signal.reason.raw_turret" : "signal.reason.raw_in_circuit", FirmwareKinds.DisplayName(FirmwareSlots[i]) ?? FirmwareSlots[i]));
                }
                // FG1-SIG-06 修复轮：与固件槽入口同一判定（FirmwareKinds.CanInstall）——没有机器电路实现的固件（旧草稿）也不能保存进机器电路。
                else if (!string.IsNullOrEmpty(FirmwareSlots[i]) && FirmwareKinds.IsFirmware(FirmwareSlots[i]) && !FirmwareKinds.HasMachineImplementation(FirmwareSlots[i]))
                {
                    result.Add(CircuitIssueCode.FirmwareNoMachineImpl,
                        GameText.Format("signal.reason.no_machine_impl", FirmwareKinds.DisplayName(FirmwareSlots[i]) ?? FirmwareSlots[i]));
                }
            }

            if (TryComputeLoad(out int totalLoad, out int? capacity) && capacity.HasValue && totalLoad > capacity.Value)
            {
                result.Add(CircuitIssueCode.LoadExceeded, GameText.Format("circuit.op.load_0_exceeds_chassis", totalLoad, capacity.Value));
            }

            // FG2-FW-02（FGR-FW-012）：保存校验兜底——固定底盘（炮塔）上的不兼容组件（旧草稿、换表后）不能保存，原因与装配入口一致。
            foreach (string comp in new[] { PrimaryId, UtilityId })
            {
                if (!string.IsNullOrEmpty(comp) && !CarrierReadings.CanMount(ChassisId, comp, out string reason, out _))
                {
                    string name = MechanicalContentFacade.TryGet(comp, out MechanicalContentDef d) ? d.DisplayName : comp;
                    result.Add(CircuitIssueCode.ComponentNotOnFixedChassis, GameText.Format(reason, name));
                }
            }

            return result;
        }

        private static bool IsTopOnlyStructure(string structureId) =>
            structureId == ComponentCatalog.StructCargoId
            || structureId == ComponentCatalog.StructRelayId
            || structureId == ComponentCatalog.StructStealthCloakId
            || structureId == ComponentCatalog.StructFinCrownId;

        /// <summary>FG2-FW-02：失败码——组件与固定底盘（炮塔）不兼容。</summary>
        public const string TurretIncompatibleCode = "turret_incompatible";

        /// <summary>把底盘换成 <paramref name="chassisId"/> 时，已装组件里与它不兼容的（名称，顿号分隔）；都兼容时 null。</summary>
        public string IncompatibleComponentNames(string chassisId)
        {
            var names = new List<string>();
            foreach (string comp in new[] { PrimaryId, UtilityId })
            {
                if (!string.IsNullOrEmpty(comp) && !CarrierReadings.CanMount(chassisId, comp, out _, out _))
                {
                    names.Add(MechanicalContentFacade.TryGet(comp, out MechanicalContentDef d) ? d.DisplayName : comp);
                }
            }
            if (!string.IsNullOrEmpty(StructureId) && IsTopOnlyStructure(StructureId) && ChassisCatalog.IsAirChassis(chassisId))
            {
                names.Add(MechanicalContentFacade.TryGet(StructureId, out MechanicalContentDef d) ? d.DisplayName : StructureId);
            }
            return names.Count > 0 ? string.Join(GameText.Get("component.turret.list_sep"), names) : null;
        }

        private bool HasCycle(out int[] cycleSlots)
        {
            var color = new int[BlueprintCircuitLayout.SlotCount]; // 0=white,1=gray,2=black
            var adjacency = new List<int>[BlueprintCircuitLayout.SlotCount];
            for (int i = 0; i < BlueprintCircuitLayout.SlotCount; i++) adjacency[i] = new List<int>();
            foreach ((int from, int to) in _edges) adjacency[from].Add(to);

            var stack = new List<int>();
            for (int start = 0; start < BlueprintCircuitLayout.SlotCount; start++)
            {
                if (color[start] != 0) continue;
                if (Visit(start))
                {
                    cycleSlots = stack.ToArray();
                    return true;
                }
            }
            cycleSlots = Array.Empty<int>();
            return false;

            bool Visit(int node)
            {
                color[node] = 1;
                stack.Add(node);
                foreach (int next in adjacency[node])
                {
                    if (color[next] == 1) return true;
                    if (color[next] == 0 && Visit(next)) return true;
                }
                stack.RemoveAt(stack.Count - 1);
                color[node] = 2;
                return false;
            }
        }

        /// <summary>公开版本供 UI 摘要实时展示"负载已用/上限"，与 <see cref="Validate"/> 内部判定同一
        /// 计算，不另起一套数字。</summary>
        public bool TryComputeLoadPreview(out int totalLoad, out int? capacity) => TryComputeLoad(out totalLoad, out capacity);

        private bool TryComputeLoad(out int totalLoad, out int? capacity)
        {
            totalLoad = 0;
            capacity = null;
            string archetype = ChassisCatalog.ResolveArchetype(ChassisId) ?? ChassisId;
            if (archetype != null && ChassisCatalog.TryGet(archetype, out MechanicalContentDef chassisDef))
            {
                capacity = chassisDef.Load;
            }
            totalLoad += SumLoad(PrimaryId) + SumLoad(UtilityId) + SumLoad(StructureId)
                + SumLoad(FirmwareSlots[0]) + SumLoad(FirmwareSlots[1]);
            return true;
        }

        private static int SumLoad(string contentId)
        {
            if (string.IsNullOrEmpty(contentId)) return 0;
            return MechanicalContentFacade.TryGet(contentId, out MechanicalContentDef def) ? def.Load : 0;
        }

        /// <summary>公开供 UI 摘要实时展示废料成本，与 <see cref="ToVersion"/> 落盘同一计算。</summary>
        public int ComputeScrapCost()
        {
            int cost = 0;
            string archetype = ChassisCatalog.ResolveArchetype(ChassisId) ?? ChassisId;
            if (archetype != null && ChassisCatalog.TryGet(archetype, out MechanicalContentDef chassisDef))
            {
                cost += chassisDef.ScrapCost;
            }
            cost += SumScrap(PrimaryId) + SumScrap(UtilityId) + SumScrap(StructureId)
                + SumScrap(FirmwareSlots[0]) + SumScrap(FirmwareSlots[1]);
            return cost;
        }

        private static int SumScrap(string contentId)
        {
            if (string.IsNullOrEmpty(contentId)) return 0;
            return MechanicalContentFacade.TryGet(contentId, out MechanicalContentDef def) ? def.ScrapCost : 0;
        }

        /// <summary>公开供 UI 摘要实时展示带宽成本，与 <see cref="ToVersion"/> 落盘同一计算。</summary>
        public int ComputeBandwidthCost()
        {
            // DEMO-CONTENT-LOCK.md §2.4："信号中继...机体带宽需求+1"。FG-GAP-169：按声明判——结构模块声明读 sqd.relay（中继作用域，FGR-EMG-132 只许结构模块提供）就 +1，不认模块 ID
            return Emergence.EmgCatalog.OwnerDeclaresRead(StructureId, "sqd.relay") ? 1 : 0;
        }

        /// <summary>DEMO-CONTENT-LOCK.md §2.4/§5 字面数字："一般主武器基础伤害+15%、额外热量+15"；
        /// "与重炮组合时改为熔穿过载：……在重炮基础热量40上再加25，不再叠加一般+15热量"。公开方法供 UI
        /// 实时预览（不落盘也复算），<see cref="ToVersion"/> 落盘同一结果——不能各算一套。
        /// FG1-SIG-05：机器电路里的核心固件 AI 不用（FGR-SIG-090），不计入 AI 驾驶时的热量。</summary>
        public float ComputeHeatBudget() => ComputeHeatBudget(PrimaryId, FirmwareKinds.AiUsable(FirmwareSlots));

        /// <summary>FG1-SIG-02：热量预算的纯函数版本——“你接入时”把插入接入口的固件并进 <paramref name="firmwareIds"/>，
        /// 与机器电路自己的固件走同一条规则（预览与正式结算同一套计算，IC-REQ-010）。
        /// FG2-FW-01（FGR-FW-001“热量”）：每条固件的每发积热来自 fg.TbFirmwareKind 的 heat 列（过载 15 = Demo“一般主武器额外热量 +15”），
        /// 规则 = 重炮基础积热 40 + 熔穿过载 25（重炮 + 过载时由反应取代过载自己那一项）+ 其余生效固件的积热之和。Demo 的 6 条除过载外都是 0，
        /// 既有数字（0 / 15 / 40 / 65）不变。</summary>
        public static float ComputeHeatBudget(string primaryId, IEnumerable<string> firmwareIds)
        {
            // FG5-RND-04：混合固件按两条父固件计。
            List<string> ids = FirmwareKinds.ExpandMixed(firmwareIds?.Where(id => !string.IsNullOrEmpty(id)));
            float heat = ComputeFirmwareHeat(primaryId, ids);
            // EMG2-REACT-01（FG19B §4.1 A2，FG-GAP-169 清零热量侧）：重型射弹载体有基础积热；带开火者代价的规则行（P03）在开火时成立时，
            // 写 en.heat 的固件表值热量由代价 cost.heat 取代（不叠加）。按载体类别与端口判定，不认组件 / 固件 ID。
            if (Emergence.EmgRuleCatalog.IsHeavyProjectile(primaryId))
            {
                heat += Regions.FracturedCityLayout.CannonBaseHeatPerShot;
            }
            if (Emergence.EmgRuleCatalog.CostRuleApplies(primaryId, ids, out float replaced, out float cost))
            {
                heat += cost - replaced;
            }
            return heat;
        }

        /// <summary>FG2-FW-01：固件自己带来的每发积热（表 heat 列之和）。重炮 + 过载时过载这一项由熔穿过载反应的积热取代，不重复计。
        /// 重炮的内核每发积热 = 基础 + 本值（CombatSite.MachineWeaponFrom），与热量预算同一套数（IC-REQ-010）。</summary>
        public static float ComputeFirmwareHeat(string primaryId, IEnumerable<string> firmwareIds)
        {
            if (firmwareIds == null)
            {
                return 0f;
            }
            float heat = 0f;
            foreach (string id in FirmwareKinds.ExpandMixed(firmwareIds)) // FG5-RND-04：混合固件 = 两条父固件的积热之和（与表 heat 列同数）
            {
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }
                heat += FirmwareKinds.HeatOf(id);
            }
            return heat;
        }

        /// <summary>FG2-FW-01（FGR-FW-001“能耗”，FG-GAP-028）：生效固件每发耗电之和（表 power 列）。双态预览与蓝图版本的 PowerCost 都读它。</summary>
        public static int ComputePowerCost(IEnumerable<string> firmwareIds)
        {
            int power = 0;
            if (firmwareIds == null)
            {
                return 0;
            }
            foreach (string id in firmwareIds)
            {
                power += FirmwareKinds.PowerOf(id);
            }
            return power;
        }

        /// <summary>装配来源派系映射：基础蓝图库＝归还（reclaim），破碎都市＝静默（silent），铸造前哨（含可选缓存）＝铸造（foundry）；
        /// 固件按表里的来源阵营（另有澄净 clarity、超频 overclock）。
        /// 两个具名跨派系反应（标记跳转＝归还+静默，熔穿过载＝归还+铸造）天然对应这里产出 2 个不同标签
        /// 的场景——"跨派系"不是独立字段，是 <c>FactionTags.Length &gt;= 2</c> 这一结果。公开方法供 UI
        /// 实时预览，<see cref="ToVersion"/> 落盘同一结果。
        /// FG2-FW-01 修复轮：标签存<b>阵营键</b>（与 <see cref="FirmwareKinds.FactionOf"/>、暴露账本的阵营同一套键），显示时走
        /// <c>faction.&lt;key&gt;</c> 文本键（<see cref="FactionDisplayName"/>）；旧存档里的中文标签由
        /// <see cref="CampaignExposureLedger.FactionKeyOfTag"/> 归一，不需要迁移。</summary>
        public string[] ComputeFactionTags()
        {
            var tags = new List<string>();
            void AddFrom(string contentId)
            {
                if (string.IsNullOrEmpty(contentId) || !MechanicalContentFacade.TryGet(contentId, out MechanicalContentDef def))
                {
                    return;
                }
                // EMG4-LOOT-01（GDD §5.4）：阵营标志组件把它的阵营写进蓝图标签
                string tag = !string.IsNullOrEmpty(def.Faction) ? def.Faction
                    : def.Category == MechanicalContentCategory.Firmware ? FactionTagForFirmware(contentId) : FactionTagFor(def.Source);
                if (tag != null && !tags.Contains(tag))
                {
                    tags.Add(tag);
                }
            }

            string chassisArchetype = ChassisCatalog.ResolveArchetype(ChassisId) ?? ChassisId;
            AddFrom(chassisArchetype);
            AddFrom(PrimaryId);
            AddFrom(UtilityId);
            AddFrom(StructureId);
            AddFrom(FirmwareSlots[0]);
            AddFrom(FirmwareSlots[1]);
            tags.Sort(StringComparer.Ordinal);
            return tags.ToArray();
        }

        /// <summary>FG2-FW-01：固件的派系按表里的来源阵营（44 条固件的来源不再只有 Demo 三种）；人类遗产（中立协议）不算派系。</summary>
        private static string FactionTagForFirmware(string contentId)
        {
            string key = CampaignExposureLedger.FactionKeyOfTag(FirmwareKinds.FactionOf(contentId));
            return key == CampaignExposureLedger.FactionNone ? null : key;
        }

        private static string FactionTagFor(MechanicalContentSource source) => source switch
        {
            MechanicalContentSource.BaseBlueprint => FirmwareKinds.FactionReclaim,
            MechanicalContentSource.SilentRuinsSalvage => CampaignExposureLedger.FactionSilent,
            MechanicalContentSource.FoundryMandatory => CampaignExposureLedger.FactionFoundry,
            MechanicalContentSource.FoundryOptionalCache => CampaignExposureLedger.FactionFoundry,
            _ => null,
        };

        /// <summary>派系标签（阵营键，或旧存档里的中文标签）的玩家可见名：<c>faction.&lt;key&gt;</c> 文本键，随语言切换。</summary>
        public static string FactionDisplayName(string tag) =>
            GameText.Get("faction." + CampaignExposureLedger.FactionKeyOfTag(tag));

        // ── 签名 ─────────────────────────────────────────────────────────────────

        /// <summary>PRIMITIVE-FULL-DEMO-SPEC.md §3.5 第5条："同一内容版本、9 槽、边方向、固件顺序和
        /// 外层装配必须得到同一签名"。按槽号/边/固件稳定排序后拼接，人读字符串即签名（不需要不透明哈希，
        /// 仓库既有 <c>CompileSignature = blueprintId + ":v1"</c> 先例同样是可读字符串）。</summary>
        public string ComputeSignature()
        {
            SyncFixedSlots();
            var sb = new StringBuilder();
            sb.Append("CS|");
            sb.Append(ChassisId).Append('|').Append(PrimaryId).Append('|').Append(UtilityId).Append('|').Append(StructureId);
            sb.Append("|FW:").Append(FirmwareSlots[0] ?? "_").Append(',').Append(FirmwareSlots[1] ?? "_");
            sb.Append("|SLOTS:");
            for (int i = 0; i < BlueprintCircuitLayout.SlotCount; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(SlotContentIds[i] ?? "_");
            }
            sb.Append("|EDGES:");
            foreach ((int from, int to) in _edges.OrderBy(e => e.From).ThenBy(e => e.To))
            {
                sb.Append(from).Append('-').Append(to).Append(';');
            }
            // FG1-SIG-02：接入口改变“你接入时”的编译结果，进签名；没有接入口的蓝图签名与以前逐字相同（旧存档不漂移）。
            if (HasUplink)
            {
                sb.Append("|UP:").Append(UplinkSlot);
            }
            sb.Append("|CV").Append(CampaignSaveService.CurrentContentVersion);
            return sb.ToString();
        }

        // ── 投影：复用既有 SlotGrid/PathCompiler ────────────────────────────────────

        /// <summary>把草稿投影成既有 <see cref="SlotGrid"/> 实例，复用其 <c>TryAddEdge</c>（邻接+软帽校验）
        /// 与 <see cref="PathCompiler"/> 的路径枚举——PRIMITIVE-FULL-DEMO-SPEC.md §2 原文"运行时投影为既有
        /// SlotGrid，不能两套图各自结算"。每次调用都重建一份新实例（校验/预览用，非共享可变状态）。</summary>
        public SlotGrid ToSlotGrid()
        {
            var grid = new SlotGrid(BlueprintCircuitLayout.SlotTypeAt(0));
            for (int i = 0; i < BlueprintCircuitLayout.SlotCount; i++)
            {
                grid.Slots[i].SlotType = BlueprintCircuitLayout.SlotTypeAt(i);
                string contentId = SlotContentIds[i];
                if (!string.IsNullOrEmpty(contentId) && CardCatalog.Get(contentId) != null)
                {
                    grid.Slots[i].Part = new PartInstance("circuit_slot_" + i, contentId, PartLocation.Slot(i));
                }
            }
            foreach ((int from, int to) in _edges)
            {
                grid.TryAddEdge(from, to);
            }
            return grid;
        }
    }
}
