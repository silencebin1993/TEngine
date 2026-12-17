using System;
using System.Collections.Generic;
using System.Linq;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Regions;
using GameLogic.Localization;

namespace GameLogic.Campaign.Primitive
{
    /// <summary>ER4-PRIM-03 STORY-EXECUTION-CARDS.md 第1条：战役唯一 <c>PrimitiveInventory</c>——
    /// <see cref="CampaignState.PrimitiveChips"/>（<see cref="PrimitiveChipRecord"/> 数组）的唯一写
    /// 入口，包装既有 <c>GameLogic.MetabolicSlice.Bag.BagInventory</c>/<c>PartInstance</c>/
    /// <c>TransferService</c> 表达的"囊/装卸"语义，但改用战役存档层的 <see cref="PrimitiveChipRecord"/>
    /// 落盘（后者只读属性无法被 <c>JsonUtility</c> 序列化）。
    ///
    /// 三态恰一：<see cref="PrimitiveChipState.Bag"/>（在仓）/<see cref="PrimitiveChipState.Draft"/>
    /// （装在某蓝图电路草稿的 1～7 号槽）/<see cref="PrimitiveChipState.Pending"/>（仓满时的待领取
    /// 队列）——任一实例任一时刻恰好处于其中之一，本类的每个写方法都保证转移是原子的（要么完整转移
    /// 状态+归属，要么整体失败不留下半个中间态）。</summary>
    public static class PrimitiveInventory
    {
        /// <summary>Demo 的“有限仓 8 格”：现在只是没有调参表时的基础格数兜底。实际容量见 <see cref="CapacityOf"/>
        /// （FG2-FW-05，FGR-FW-060：取消 8 格硬上限，改为受仓库约束——基础格数 + 每座运转中的仓库追加格数）。</summary>
        public const int Capacity = 8;

        /// <summary>芯片来源（<see cref="PrimitiveChipRecord.Origin"/>）。</summary>
        public const string OriginSeed = "seed";
        public const string OriginPrint = "print";
        public const string OriginSalvage = "salvage";
        public const string OriginEncrypted = "encrypted";
        public const string OriginCraft = "craft";
        /// <summary>FG4-ECO-03：固件刻录台刻出来的（FGR-FW-060 的正式来源）。</summary>
        public const string OriginBurn = "burn";
        /// <summary>FG8-EXP-04：人类遗产里的预制固件（人类协议，带回即可用）。</summary>
        public const string OriginHeritage = "heritage";
        /// <summary>FG9-FAC-01（FGR-FAC-006“奖励：固定的核心固件”）：首领战利品。</summary>
        public const string OriginBoss = "boss";

        /// <summary>任何实例的“锁定 / 移除 / 新增”都会让它加一（固件库面板据此立即刷新；存档不记）。</summary>
        public static int Revision { get; private set; } = 1;

        /// <summary>新实例入账（任何来源：开局播种 / 刻印 / 拆解 / 加密固件 / 合成）。参数：战役、内容 ID。
        /// 本类只发事件、不认识固件目录和图鉴；<see cref="Signal.FirmwareLibrary.Install"/> 订阅它，第一次拿到某条固件时解锁图鉴条目（FGR-UX-051）。</summary>
        public static event Action<CampaignState, string> ChipAcquired;

        /// <summary>
        /// FG2-FW-05（FGR-FW-060）：芯片存放的实际格数 = 基础格数（fg.TbHomeTuning firmware.storage.base_slots，初值沿用 Demo 的 8）
        /// + 每座运转中的仓库 × firmware.storage.per_warehouse。仓库损毁 / 停用后容量回落，已经放着的芯片不丢（只是再放新的会进待领取）。
        /// 只在装卸 / 入账 / 界面按间隔刷新时调用，O(建筑数)；不按帧。
        /// </summary>
        public static int CapacityOf(CampaignState state)
        {
            int baseSlots = Math.Max(1, TuningInt("firmware.storage.base_slots", Capacity));
            int per = Math.Max(0, TuningInt("firmware.storage.per_warehouse", 16));
            return baseSlots + per * OperationalWarehouses(state);
        }

        /// <summary>家园里运转中的仓库座数（施工完成且没有停用 / 损毁）。</summary>
        public static int OperationalWarehouses(CampaignState state)
        {
            BuildingRecord[] all = state?.BuildingRecords;
            if (all == null)
            {
                return 0;
            }
            int n = 0;
            foreach (BuildingRecord b in all)
            {
                if (b != null && b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == HomeValleyLayout.BuildingTypeWarehouse
                    && b.ConstructionState == BuildingConstructionState.Operational)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>存放已满（再入账的芯片进待领取，卸下 / 领取被拒绝）。</summary>
        public static bool IsFull(CampaignState state) => BagCount(state) >= CapacityOf(state);

        private static readonly HashSet<string> WarnedTuning = new HashSet<string>(StringComparer.Ordinal);

        private static int TuningInt(string id, int fallback)
        {
            if (Grid.GridContent.TryGetTuning(id, out float v))
            {
                return (int)Math.Round(v);
            }
            if (WarnedTuning.Add(id))
            {
                TEngine.Log.Error($"[PrimitiveInventory] fg.TbHomeTuning 缺少 {id}，暂用初值 {fallback}（改 tools/cell_tables/fgdata_fwlib.py 后重新生成）。");
            }
            return fallback;
        }

        private static long NowTick(CampaignState state) => (long)((state?.PlaySeconds ?? 0f) * 1000f);

        private static void Acquired(CampaignState state, string contentId)
        {
            Revision++;
            ChipAcquired?.Invoke(state, contentId);
        }

        /// <summary>FG2-FW-05（FGR-FW-061）：锁定 / 解除锁定一枚芯片（任何状态都可以锁：锁定只影响批量分解）。返回 false = 找不到实例。</summary>
        public static bool TrySetLocked(CampaignState state, string partId, bool locked)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return false;
            }
            if (record.Locked != locked)
            {
                record.Locked = locked;
                Revision++;
            }
            return true;
        }

        /// <summary>
        /// FG2-FW-05（FGR-FW-061 批量分解）：把已经确认要分解的实例移出战役。只移除“在仓或待领取、没有锁定、没有被合成台预留”的；
        /// 装在信号核 / 蓝图电路里的、锁定的一律保留（调用方已经跳过，这里是第二道防线）。返回实际移除的实例（调用方按件数返还废料）。
        /// </summary>
        public static List<PrimitiveChipRecord> RemoveForDisassembly(CampaignState state, IEnumerable<string> partIds)
        {
            var removed = new List<PrimitiveChipRecord>();
            if (state?.PrimitiveChips == null || partIds == null)
            {
                return removed;
            }
            var targets = new HashSet<string>(partIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
            var keep = new List<PrimitiveChipRecord>(state.PrimitiveChips.Length);
            foreach (PrimitiveChipRecord p in state.PrimitiveChips)
            {
                if (p != null && targets.Contains(p.PartId) && IsDisassemblable(p))
                {
                    removed.Add(p);
                    continue;
                }
                keep.Add(p);
            }
            if (removed.Count > 0)
            {
                state.PrimitiveChips = keep.ToArray();
                Revision++;
                foreach (PrimitiveChipRecord p in removed)
                {
                    AppendLedger(state, "FirmwareChipDisassemble", p.PartId, p.CardDefId);
                }
            }
            return removed;
        }

        /// <summary>这枚芯片现在能不能被分解：在仓或待领取、没锁、没被合成台预留。</summary>
        public static bool IsDisassemblable(PrimitiveChipRecord p) =>
            p != null && !p.Locked && string.IsNullOrEmpty(p.ReservedByTransactionId)
            && (p.State == PrimitiveChipState.Bag || p.State == PrimitiveChipState.Pending);

        /// <summary>Demo 唯一开局基础芯片——CardCatalog "organ_focus"="聚焦镜"
        /// （PRIMITIVE-FULL-DEMO-SPEC.md §4.1 点名的两镜之一）。</summary>
        public const string DefaultChipContentId = "organ_focus";

        public const int PrintScrapCost = 5;

        /// <summary>可从"解析/补印"渠道生成基元原型的内容 id 白名单——STORY-EXECUTION-CARDS.md 第1条
        /// "静默标记器/协议/重炮仍只解锁原定组件/固件，不被误转芯片"的具体落点：不在这张白名单里的内容
        /// 一律拒绝生成基元芯片实例，不管调用方传了什么 id。"organ_focus_plus"（精校镜）是 ER4-PRIM-04
        /// 的合成台产物，不通过解析/补印获得，故意不在此列——由合成台调用 <see cref="GrantCrafted"/>
        /// 单独写入。</summary>
        private static readonly HashSet<string> PrimitiveChipSourceIds = new HashSet<string> { DefaultChipContentId };

        public static bool IsPrimitiveChipSource(string contentId) =>
            !string.IsNullOrEmpty(contentId) && PrimitiveChipSourceIds.Contains(contentId);

        private static string NewPartId() => "pchip_" + Guid.NewGuid().ToString("N");

        // ── 只读查询 ─────────────────────────────────────────────────────────────

        public static int BagCount(CampaignState state) =>
            state?.PrimitiveChips?.Count(p => p.State == PrimitiveChipState.Bag) ?? 0;

        public static IReadOnlyList<PrimitiveChipRecord> BagItems(CampaignState state) =>
            (state?.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>())
            .Where(p => p.State == PrimitiveChipState.Bag).ToList();

        public static IReadOnlyList<PrimitiveChipRecord> PendingItems(CampaignState state) =>
            (state?.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>())
            .Where(p => p.State == PrimitiveChipState.Pending).ToList();

        public static PrimitiveChipRecord Find(CampaignState state, string partId) =>
            state?.PrimitiveChips?.FirstOrDefault(p => p.PartId == partId);

        // ── 播种 ─────────────────────────────────────────────────────────────────

        /// <summary>幂等；供 <see cref="Regions.HomeValleyController.Enter"/> 尾部调用（同
        /// <see cref="Blueprint.BlueprintCircuitDefaults.EnsureCircuitDataSeeded"/> 先例）。只在
        /// <see cref="CampaignState.PrimitiveChips"/> 真正为空（数组长度0，代表"从未播种过"）时才生成
        /// 开局 8 格仓+1 件聚焦镜；已播种过（哪怕玩家后来把仓清空到 0 件）绝不重新生成，避免读档/重复
        /// 调用凭空补货。</summary>
        public static void EnsureSeeded(CampaignState state)
        {
            if (state == null)
            {
                return;
            }
            state.PrimitiveChips ??= Array.Empty<PrimitiveChipRecord>();
            if (state.PrimitiveChips.Length > 0)
            {
                return;
            }
            var seed = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = DefaultChipContentId,
                State = PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginSeed,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = new[] { seed };
            Acquired(state, seed.CardDefId);
        }

        // ── 解析发放 / 补印 ──────────────────────────────────────────────────────

        /// <summary>解析（远征战利品）产出基元芯片的唯一入口。同一 <paramref name="salvageInstanceId"/>
        /// 只生成一次（幂等重放安全，AC-PRM-005"同一 salvageInstanceId 只生成一次"）；仓满时生成的实例
        /// 进入 <see cref="PrimitiveChipState.Pending"/> 待领取队列而不是拒绝/丢弃（同一 AC 原文"仓满不
        /// 软锁、不静默丢件"）。真实解析触发源（区域出征结算）尚未落地（属 ER5/ER6-REGION-01+
        /// ER6-ANA-01 范围），本方法结构完整、可独立测试，供那些 Story 落地后直接调用，不需要改签名——
        /// 与 ER3-STO-01 `TryCollectWreckageDrop` 先于真实触发源落地的处理方式一致。</summary>
        public static CircuitOpResult TryGrantFromSalvage(CampaignState state, string salvageInstanceId, string contentId)
        {
            if (state == null)
            {
                return CircuitOpResult.Fail("no-campaign", GameText.Get("prim.inv.no_active_campaign"));
            }
            if (string.IsNullOrEmpty(salvageInstanceId))
            {
                return CircuitOpResult.Fail("invalid-salvage-id", GameText.Get("prim.inv.missing_the_analysis_source"));
            }
            if (!IsPrimitiveChipSource(contentId))
            {
                return CircuitOpResult.Fail("not-chip-source",
                    GameText.Format("prim.inv.0_cannot_become_a", contentId));
            }

            state.PrimitiveChips ??= Array.Empty<PrimitiveChipRecord>();
            if (state.PrimitiveChips.Any(p => p.SourceSalvageId == salvageInstanceId))
            {
                return CircuitOpResult.Ok(); // 幂等：同一来源已发放过，不重复生成第二个实例
            }

            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = contentId,
                SourceSalvageId = salvageInstanceId,
                DraftSlot = -1,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                Origin = OriginSalvage,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = state.PrimitiveChips.Append(record).ToArray();
            AppendLedger(state, "PrimitiveChipGrant", record.PartId, contentId);
            Acquired(state, contentId);
            return CircuitOpResult.Ok();
        }

        /// <summary>供电装配站补印基础聚焦镜，5 废料/件。缺电/缺料/仓满/未解锁均在扣款前拒绝且零扣款
        /// （AC-PRM-007"零扣款"），任一失败码互斥、不静默吞失败。</summary>
        public static CircuitOpResult TryPrintChip(CampaignState state, string contentId)
        {
            if (state == null)
            {
                return CircuitOpResult.Fail("no-campaign", GameText.Get("prim.inv.no_active_campaign"));
            }
            bool unlocked = contentId == DefaultChipContentId
                || (state.UnlockedContentIds?.Contains(contentId) ?? false);
            if (!unlocked)
            {
                return CircuitOpResult.Fail("not-unlocked", GameText.Format("prim.inv.0_is_locked_cannot", contentId));
            }
            if (IsFull(state))
            {
                return CircuitOpResult.Fail("bag-full", GameText.Get("prim.inv.primitive_storage_is_full"));
            }

            BuildingRecord station = state.BuildingRecords?.FirstOrDefault(b =>
                b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == HomeValleyLayout.BuildingTypeAssemblyStation);
            bool stationReady = station != null
                && station.ConstructionState == BuildingConstructionState.Operational
                && station.PowerState == BuildingPowerState.Powered;
            if (!stationReady)
            {
                return CircuitOpResult.Fail("no-power", GameText.Get("prim.inv.the_assembly_station_is"));
            }

            string txId = "primitive-print:" + Guid.NewGuid().ToString("N");
            CampaignEconomyLedger.LedgerResult propose = CampaignEconomyLedger.ProposeConsume(
                state, txId, "PrimitiveInventory", CampaignEconomyLedger.ResourceScrap, PrintScrapCost);
            if (!propose.Success)
            {
                return CircuitOpResult.Fail("propose-failed", propose.FailureReason);
            }
            CampaignEconomyLedger.LedgerResult reserve = CampaignEconomyLedger.Reserve(state, txId);
            if (!reserve.Success)
            {
                CampaignEconomyLedger.Fail(state, txId, reserve.FailureReason);
                return CircuitOpResult.Fail("insufficient-scrap", GameText.Get("prim.inv.not_enough_scrap_to"));
            }
            CampaignEconomyLedger.Commit(state, txId);

            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = contentId,
                State = PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginPrint,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = (state.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>()).Append(record).ToArray();
            AppendLedger(state, "PrimitiveChipPrint", record.PartId, contentId);
            Acquired(state, contentId);
            return CircuitOpResult.Ok();
        }

        /// <summary>把 <see cref="PrimitiveChipState.Pending"/> 实例领取进仓（需要有空位）。</summary>
        public static CircuitOpResult TryClaimPending(CampaignState state, string partId)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found", partId));
            }
            if (record.State != PrimitiveChipState.Pending)
            {
                return CircuitOpResult.Fail("not-pending", GameText.Get("prim.inv.this_instance_is_not"));
            }
            // Pending 实例结构上不可能被合成台预留（预留只发生在 Bag 态实例上，见
            // TryReserveForCraft），此处不需要额外校验 ReservedByTransactionId。
            if (IsFull(state))
            {
                return CircuitOpResult.Fail("bag-full", GameText.Get("prim.inv.primitive_storage_is_full_2"));
            }
            record.State = PrimitiveChipState.Bag;
            Revision++;
            return CircuitOpResult.Ok();
        }

        // ── 装/卸/跨草稿 ─────────────────────────────────────────────────────────

        /// <summary>把仓内实例装入指定蓝图草稿的指定槽——先落 <paramref name="board"/>.TryPlaceChip
        /// 校验合法性（槽类型/是否已解锁/是否非法内容全部复用既有 <see cref="BlueprintCircuitBoard"/>
        /// 规则，本方法不重复实现），成功后才把实例转 Draft；board 拒绝则整体失败、仓状态不变
        /// （原子性——不会出现"实例已转 Draft 但槽位其实没装上"的中间态）。</summary>
        public static CircuitOpResult TryMoveToDraft(CampaignState state, BlueprintCircuitBoard board,
            string blueprintId, int slot, string partId)
        {
            if (state == null || board == null)
            {
                return CircuitOpResult.Fail("no-context", GameText.Get("prim.inv.no_active_campaign_or"));
            }
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found", partId));
            }
            if (record.State != PrimitiveChipState.Bag)
            {
                return CircuitOpResult.Fail("not-in-bag", GameText.Get("prim.inv.this_instance_is_not_2"));
            }
            if (!string.IsNullOrEmpty(record.ReservedByTransactionId))
            {
                // ER4-PRIM-04：该实例已被合成台预留为材料，装/卸/领取三条既有通道必须统一拒绝
                // （PRIMITIVE-FULL-DEMO-SPEC.md §4.2"未被其他事务预留……UI 显示已预留/不可装拆"）。
                return CircuitOpResult.Fail("reserved-for-craft", GameText.Get("prim.inv.this_instance_is_reserved"));
            }

            CircuitOpResult placed = board.TryPlaceChip(slot, record.CardDefId);
            if (!placed.Success)
            {
                return placed;
            }

            record.State = PrimitiveChipState.Draft;
            Revision++;
            record.DraftBlueprintId = blueprintId;
            record.DraftSlot = slot;
            board.SlotPartIds[slot] = partId;
            return CircuitOpResult.Ok();
        }

        /// <summary>把某槽当前占用的实例卸回仓（不管它属于哪个蓝图）。AC-PRM-006 明文"仓满卸下拒绝且
        /// 保留原槽"——仓容量 8 是硬上限，卸回是把一个 Draft 态实例真正转成占一个仓格的 Bag 态实例，
        /// 仓已经满时physically 没有格子可放，必须在改动 <paramref name="board"/> 之前就拒绝，原槽内容
        /// 保持不动（不是先卸下再发现放不进去那种半途而废的失败）。只有该槽确实绑定着一个仓内实例
        /// （<c>board.SlotPartIds[slot]</c> 非空）才受这条容量闸门约束——非实例背书的板面内容（如测试
        /// 直接调用 <c>board.TryPlaceChip</c> 写入、没有对应仓实例）走普通移除，不涉及仓容量。</summary>
        public static CircuitOpResult TryMoveToBag(CampaignState state, BlueprintCircuitBoard board, int slot)
        {
            if (state == null || board == null)
            {
                return CircuitOpResult.Fail("no-context", GameText.Get("prim.inv.no_active_campaign_or"));
            }
            string partId = (slot >= 0 && slot < board.SlotPartIds.Length) ? board.SlotPartIds[slot] : null;

            if (!string.IsNullOrEmpty(partId) && IsFull(state))
            {
                return CircuitOpResult.Fail("bag-full", GameText.Get("prim.inv.primitive_storage_is_full_3"));
            }

            CircuitOpResult removed = board.TryRemoveChip(slot);
            if (!removed.Success)
            {
                return removed;
            }

            if (!string.IsNullOrEmpty(partId))
            {
                PrimitiveChipRecord record = Find(state, partId);
                if (record != null)
                {
                    record.State = PrimitiveChipState.Bag;
                    Revision++;
                    record.DraftBlueprintId = null;
                    record.DraftSlot = -1;
                }
            }
            return CircuitOpResult.Ok();
        }

        /// <summary>切换正在编辑的蓝图草稿（或关闭面板）前调用：把仍标记为"装在
        /// <paramref name="blueprintId"/>"但不在 <paramref name="savedSlotPartIds"/>（该蓝图最后一次
        /// 真正保存的 <c>BlueprintVersionRecord.CircuitSlotPartIds</c>）里的实例释放回仓——对应
        /// "编辑的只是草稿，未保存的改动离开编辑会话时应该撤销"这条既有 ER4-PRIM-02 哲学在实例层面的
        /// 延伸：草稿里临时装上又没保存的芯片不该继续占着"已装备"状态却又查无所属。<paramref
        /// name="savedSlotPartIds"/> 传 null（该蓝图从未真正保存过电路数据，如骨架/尚未播种）时视为
        /// "没有任何已保存实例"，本方法会把该蓝图名下全部 Draft 实例释放。幂等：重复调用不产生副作用。</summary>
        public static void ReconcileBlueprintDrafts(CampaignState state, string blueprintId, string[] savedSlotPartIds)
        {
            if (state?.PrimitiveChips == null || string.IsNullOrEmpty(blueprintId))
            {
                return;
            }
            var savedSet = new HashSet<string>((savedSlotPartIds ?? Array.Empty<string>())
                .Where(id => !string.IsNullOrEmpty(id)));

            foreach (PrimitiveChipRecord record in state.PrimitiveChips)
            {
                if (record.State != PrimitiveChipState.Draft || record.DraftBlueprintId != blueprintId)
                {
                    continue;
                }
                if (savedSet.Contains(record.PartId))
                {
                    continue; // 这是已保存版本真实持有的实例，保留 Draft 态。
                }
                record.State = PrimitiveChipState.Bag;
                Revision++;
                record.DraftBlueprintId = null;
                record.DraftSlot = -1;
            }
        }

        /// <summary>FG-GAP-100：机器报废时把装在蓝图草稿里的物理芯片安全返还到固件库——仓有空位入仓（Bag），
        /// 仓满转入待领取队列（Pending），确保任何情况下都不丢件。返回是否实际迁移了该实例。</summary>
        public static bool ReturnDraftChipSafe(CampaignState state, string partId, out bool wentPending)
        {
            wentPending = false;
            if (state == null || string.IsNullOrEmpty(partId))
            {
                return false;
            }
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null || record.State != PrimitiveChipState.Draft || !string.IsNullOrEmpty(record.ReservedByTransactionId))
            {
                return false;
            }
            wentPending = IsFull(state);
            record.State = wentPending ? PrimitiveChipState.Pending : PrimitiveChipState.Bag;
            record.DraftBlueprintId = null;
            record.DraftSlot = -1;
            Revision++;
            return true;
        }

        // ── FG1-SIG-01：信号核（FGR-SIG-011 原子装卸）──────────────────────────────
        // 信号核槽位的真相在 SignalCoreState.SlotPartIds（唯一写入口 Signal.SignalCoreService）；这里只做实例状态的
        // 原子转移，保证“仓 / 草稿 / 待领取 / 信号核”四态恰一，实例不复制、不丢失。

        /// <summary>仓内实例 → 信号核。只校验实例本身（在仓、未被合成预留）；是不是固件、槽位与远征锁由调用方
        /// <c>Signal.SignalCoreService</c> 在调用前校验。</summary>
        public static CircuitOpResult TryMoveToSignalCore(CampaignState state, string partId)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found", partId));
            }
            if (record.State != PrimitiveChipState.Bag)
            {
                return CircuitOpResult.Fail("not-in-bag", GameText.Get("prim.inv.this_instance_is_not_2"));
            }
            if (!string.IsNullOrEmpty(record.ReservedByTransactionId))
            {
                return CircuitOpResult.Fail("reserved-for-craft", GameText.Get("prim.inv.this_instance_is_reserved"));
            }
            record.State = PrimitiveChipState.SignalCore;
            Revision++;
            record.DraftBlueprintId = null;
            record.DraftSlot = -1;
            return CircuitOpResult.Ok();
        }

        /// <summary>信号核 → 仓。仓满时拒绝（AC-PRM-006 同一纪律：卸下前先查容量，原槽保持不动），
        /// 除非 <paramref name="pendingIfFull"/>（只给读档修复用：宁可进待领取也不能丢）。</summary>
        public static CircuitOpResult TryReturnFromSignalCore(CampaignState state, string partId, bool pendingIfFull = false)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found", partId));
            }
            if (record.State != PrimitiveChipState.SignalCore)
            {
                return CircuitOpResult.Fail("not-in-signal-core", GameText.Get("prim.inv.this_instance_is_not_3"));
            }
            if (IsFull(state))
            {
                if (!pendingIfFull)
                {
                    return CircuitOpResult.Fail("bag-full", GameText.Get("prim.inv.primitive_storage_is_full_4"));
                }
                record.State = PrimitiveChipState.Pending;
                Revision++;
                return CircuitOpResult.Ok();
            }
            record.State = PrimitiveChipState.Bag;
            Revision++;
            return CircuitOpResult.Ok();
        }

        /// <summary>FG1-SIG-01 过渡渠道：供电装配站刻印一枚固件芯片（已解锁的固件，<paramref name="scrapCost"/> 废料 / 枚，
        /// 数值在 fg.TbHomeTuning signal.firmware_chip.print_scrap）。正式的“固件刻录台”（FG04）落地前由装配站承担，
        /// 见 DEBT-FG1SIG01-02。与 <see cref="TryPrintChip"/> 同一纪律：未解锁 / 仓满 / 装配站没电 / 废料不足都在扣款前拒绝、
        /// 零扣款；失败码互斥。<paramref name="isFirmware"/> 由调用方传入（固件目录在 Content 层，本类不反向依赖）。</summary>
        public static CircuitOpResult TryPrintFirmwareChip(CampaignState state, string firmwareId, bool isFirmware, bool unlocked,
            int scrapCost, out string partId)
        {
            partId = null;
            if (state == null)
            {
                return CircuitOpResult.Fail("no-campaign", GameText.Get("prim.inv.no_active_campaign"));
            }
            if (!isFirmware)
            {
                return CircuitOpResult.Fail("not-firmware", GameText.Format("prim.inv.0_is_not_firmware", firmwareId));
            }
            if (!unlocked)
            {
                return CircuitOpResult.Fail("not-unlocked", GameText.Format("prim.inv.0_is_locked_cannot_2", firmwareId));
            }
            if (IsFull(state))
            {
                return CircuitOpResult.Fail("bag-full", GameText.Get("prim.inv.primitive_storage_is_full_5"));
            }
            if (!AssemblyStationReady(state))
            {
                return CircuitOpResult.Fail("no-power", GameText.Get("prim.inv.the_assembly_station_is_2"));
            }
            string txId = "firmware-print:" + Guid.NewGuid().ToString("N");
            CampaignEconomyLedger.LedgerResult propose = CampaignEconomyLedger.ProposeConsume(
                state, txId, "PrimitiveInventory", CampaignEconomyLedger.ResourceScrap, Math.Max(0, scrapCost));
            if (!propose.Success)
            {
                return CircuitOpResult.Fail("propose-failed", propose.FailureReason);
            }
            CampaignEconomyLedger.LedgerResult reserve = CampaignEconomyLedger.Reserve(state, txId);
            if (!reserve.Success)
            {
                CampaignEconomyLedger.Fail(state, txId, reserve.FailureReason);
                return CircuitOpResult.Fail("insufficient-scrap", GameText.Get("prim.inv.not_enough_scrap_to_2"));
            }
            CampaignEconomyLedger.Commit(state, txId);

            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = firmwareId,
                State = PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginPrint,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = (state.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>()).Append(record).ToArray();
            AppendLedger(state, "FirmwareChipPrint", record.PartId, firmwareId);
            Acquired(state, firmwareId);
            partId = record.PartId;
            return CircuitOpResult.Ok();
        }

        /// <summary>
        /// FG4-ECO-03：固件刻录台刻好一枚固件芯片（芯片基板已在开工时扣掉，ProductionService 开工前已确认存放没满）。
        /// 存放满了（开工后被别的来源占满）就进“待领取”，不丢。返回新芯片的实例 ID。
        /// </summary>
        public static string AddBurnedChip(CampaignState state, string firmwareId)
        {
            if (state == null || string.IsNullOrEmpty(firmwareId))
            {
                return null;
            }
            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = firmwareId,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginBurn,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = (state.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>()).Append(record).ToArray();
            AppendLedger(state, "FirmwareChipBurn", record.PartId, firmwareId);
            Acquired(state, firmwareId);
            return record.PartId;
        }

        /// <summary>
        /// FG8-EXP-04（FGR-EXP-040“预制固件：人类协议的固件，可以直接使用”）：人类遗产入库时放一枚固件芯片进存放（满了进“待领取”，不丢）。
        /// 按来源实例幂等（同一件遗产只发一枚）。返回芯片实例 ID（已发过返回原来那枚）。
        /// </summary>
        public static string GrantHeritageFirmware(CampaignState state, string sourceId, string firmwareId)
        {
            if (state == null || string.IsNullOrEmpty(firmwareId) || string.IsNullOrEmpty(sourceId))
            {
                return null;
            }
            state.PrimitiveChips ??= Array.Empty<PrimitiveChipRecord>();
            PrimitiveChipRecord existing = state.PrimitiveChips.FirstOrDefault(p => p != null && p.SourceSalvageId == sourceId);
            if (existing != null)
            {
                return existing.PartId;
            }
            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = firmwareId,
                SourceSalvageId = sourceId,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginHeritage,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = state.PrimitiveChips.Append(record).ToArray();
            AppendLedger(state, "FirmwareChipHeritage", record.PartId, firmwareId);
            Acquired(state, firmwareId);
            return record.PartId;
        }

        /// <summary>
        /// FG9-FAC-01（FGR-FAC-006）：首领被击败时放一枚固定的固件芯片进存放（满了进“待领取”，不丢）。按来源实例幂等（同一首领的同一件奖励只发一枚）。
        /// 返回芯片实例 ID（已发过返回原来那枚）。
        /// </summary>
        public static string GrantBossFirmware(CampaignState state, string sourceId, string firmwareId)
        {
            if (state == null || string.IsNullOrEmpty(firmwareId) || string.IsNullOrEmpty(sourceId))
            {
                return null;
            }
            state.PrimitiveChips ??= Array.Empty<PrimitiveChipRecord>();
            PrimitiveChipRecord existing = state.PrimitiveChips.FirstOrDefault(p => p != null && p.SourceSalvageId == sourceId);
            if (existing != null)
            {
                return existing.PartId;
            }
            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = firmwareId,
                SourceSalvageId = sourceId,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                DraftSlot = -1,
                Origin = OriginBoss,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = state.PrimitiveChips.Append(record).ToArray();
            AppendLedger(state, "FirmwareChipBoss", record.PartId, firmwareId);
            Acquired(state, firmwareId);
            return record.PartId;
        }

        /// <summary>装配站已完工且有电（补印基元芯片与刻印固件芯片共用的前提）。</summary>
        public static bool AssemblyStationReady(CampaignState state)
        {
            BuildingRecord station = state?.BuildingRecords?.FirstOrDefault(b =>
                b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == HomeValleyLayout.BuildingTypeAssemblyStation);
            return station != null
                   && station.ConstructionState == BuildingConstructionState.Operational
                   && station.PowerState == BuildingPowerState.Powered;
        }

        // ── ER4-PRIM-04：合成台材料预留 ──────────────────────────────────────────

        /// <summary>把一个 Bag 态实例预留给某个合成/拆解事务（<paramref name="transactionId"/> 即
        /// <c>CraftQueueItemRecord.QueueItemId</c>）。预留期间实例仍是 Bag 态、仍占仓格（"仓占用暂不
        /// 下降"），但 <see cref="TryMoveToDraft"/> 会拒绝对它的装卸——由 <c>PrimitiveCraftStation</c>
        /// 在入队时对每个材料调用一次，两个材料任一预留失败则整体回滚（调用方负责，本方法本身单实例
        /// 原子）。</summary>
        public static CircuitOpResult TryReserveForCraft(CampaignState state, string partId, string transactionId)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found", partId));
            }
            if (record.State != PrimitiveChipState.Bag)
            {
                return CircuitOpResult.Fail("not-in-bag", GameText.Get("prim.inv.the_material_must_be"));
            }
            if (!string.IsNullOrEmpty(record.ReservedByTransactionId) && record.ReservedByTransactionId != transactionId)
            {
                return CircuitOpResult.Fail("already-reserved", GameText.Get("prim.inv.this_instance_is_reserved_2"));
            }
            record.ReservedByTransactionId = transactionId;
            Revision++;
            return CircuitOpResult.Ok();
        }

        /// <summary>取消/失败时释放材料预留（实例本身不受影响，仍在仓中）。找不到实例或未被该事务预留
        /// 均安全 no-op——供 <c>PrimitiveCraftStation.TryCancel</c> 无条件调用，不必先查状态。</summary>
        public static void ReleaseCraftReservation(CampaignState state, string partId, string transactionId)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record != null && record.ReservedByTransactionId == transactionId)
            {
                record.ReservedByTransactionId = null;
                Revision++;
            }
        }

        /// <summary>合成/拆解真正提交时消耗一件材料——实例整体从 <see cref="CampaignState.PrimitiveChips"/>
        /// 移除（不是转到别的 State；材料被真正消耗掉，不再是"某处的一个实例"）。只允许消耗仍处于 Bag
        /// 态且确实被该事务预留的实例，防止提交时序错乱下误删无关实例。</summary>
        public static CircuitOpResult ConsumeReservedMaterial(CampaignState state, string partId, string transactionId)
        {
            PrimitiveChipRecord record = Find(state, partId);
            if (record == null)
            {
                return CircuitOpResult.Fail("part-not-found", GameText.Format("prim.inv.instance_0_not_found_2", partId));
            }
            if (record.State != PrimitiveChipState.Bag || record.ReservedByTransactionId != transactionId)
            {
                return CircuitOpResult.Fail("material-mismatch", GameText.Format("prim.inv.instance_0_does_not", partId));
            }
            state.PrimitiveChips = state.PrimitiveChips.Where(p => p.PartId != partId).ToArray();
            Revision++;
            return CircuitOpResult.Ok();
        }

        /// <summary>FG0-SAVE-01：读档时"内容已被游戏移除"的实例整体移出基元仓（由 <see cref="SaveContentReconciler"/>
        /// 在废料入账成功后调用，是本类之外唯一的移除路径）。只移除 Bag / Pending 且未被预留的实例；装进蓝图的
        /// （Draft）与仍被合成预留的实例一律保留，防止调用方时序错乱误删。返回实际移除的件数。</summary>
        public static int RemoveForContentMigration(CampaignState state, IEnumerable<string> partIds)
        {
            if (state?.PrimitiveChips == null || partIds == null)
            {
                return 0;
            }
            var targets = new HashSet<string>(partIds.Where(id => !string.IsNullOrEmpty(id)), StringComparer.Ordinal);
            int before = state.PrimitiveChips.Length;
            // FG1-SIG-01：装在信号核里的与装进蓝图的一样属于“已装载”，一律保留（槽位还指着它，删掉会留下悬空引用）。
            state.PrimitiveChips = state.PrimitiveChips.Where(p => !(targets.Contains(p.PartId)
                                                                     && p.State != PrimitiveChipState.Draft
                                                                     && p.State != PrimitiveChipState.SignalCore
                                                                     && string.IsNullOrEmpty(p.ReservedByTransactionId))).ToArray();
            if (before != state.PrimitiveChips.Length)
            {
                Revision++;
            }
            return before - state.PrimitiveChips.Length;
        }

        // ── 事件账本（审计用，不是核心正确性依据——核心依据是 SourceSalvageId 去重与状态机本身）──

        private static void AppendLedger(CampaignState state, string category, string partId, string contentId)
        {
            state.EventLedger ??= Array.Empty<EventLedgerEntry>();
            var entry = new EventLedgerEntry
            {
                EventId = category + ":" + partId,
                Category = category,
                GrantedAtPlaySeconds = state.PlaySeconds,
                Payload = contentId,
            };
            if (state.EventLedger.Any(e => e.EventId == entry.EventId))
            {
                return; // 幂等：同一实例同一类事件只记一条
            }
            state.EventLedger = state.EventLedger.Append(entry).ToArray();
        }

        /// <summary>
        /// FG1-SIG-06（FGR-SIG-060，FG05“加密固件解析后不被消耗”）：带回的敌方加密固件变成一枚固件芯片（未破解，只能放进信号核裸跑）。
        /// 同一 <paramref name="salvageInstanceId"/> 只生成一次（幂等：读档补发、重复结算都安全）；仓满进待领取，不静默丢件。
        /// 返回新实例的 PartId；已经发过返回 null。
        /// </summary>
        public static string TryGrantEncryptedFirmware(CampaignState state, string salvageInstanceId, string firmwareId, out bool pending)
        {
            pending = false;
            if (state == null || string.IsNullOrEmpty(salvageInstanceId) || string.IsNullOrEmpty(firmwareId))
            {
                return null;
            }
            state.PrimitiveChips ??= Array.Empty<PrimitiveChipRecord>();
            if (state.PrimitiveChips.Any(p => p.SourceSalvageId == salvageInstanceId))
            {
                return null;
            }
            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = firmwareId,
                SourceSalvageId = salvageInstanceId,
                DraftSlot = -1,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                Origin = OriginEncrypted,
                AcquiredTick = NowTick(state),
            };
            pending = record.State == PrimitiveChipState.Pending;
            state.PrimitiveChips = state.PrimitiveChips.Append(record).ToArray();
            AppendLedger(state, "EncryptedFirmwareGrant", record.PartId, firmwareId);
            Acquired(state, firmwareId);
            return record.PartId;
        }

        /// <summary>ER4-PRIM-04：合成台升级配方产物（"精校聚焦镜"等）直接进仓的唯一入口，不经解析/
        /// 补印两条既有渠道（后两者都要求内容在 <see cref="PrimitiveChipSourceIds"/> 白名单里，合成
        /// 产物故意不在白名单——只有合成台自己能创造它）。仓满时自动落 Pending，行为与
        /// <see cref="TryGrantFromSalvage"/>/<see cref="TryPrintChip"/> 一致，返回新实例的 PartId 供
        /// 调用方（<c>PrimitiveCraftStation</c>）写入 <c>CraftQueueItemRecord.OutputPartId</c>。</summary>
        public static string GrantCrafted(CampaignState state, string contentId)
        {
            if (state == null)
            {
                return null;
            }
            var record = new PrimitiveChipRecord
            {
                PartId = NewPartId(),
                CardDefId = contentId,
                DraftSlot = -1,
                State = IsFull(state) ? PrimitiveChipState.Pending : PrimitiveChipState.Bag,
                Origin = OriginCraft,
                AcquiredTick = NowTick(state),
            };
            state.PrimitiveChips = (state.PrimitiveChips ?? Array.Empty<PrimitiveChipRecord>()).Append(record).ToArray();
            AppendLedger(state, "PrimitiveChipCraft", record.PartId, contentId);
            Acquired(state, contentId);
            return record.PartId;
        }
    }
}
