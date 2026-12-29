using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using GameLogic.Localization;

namespace GameLogic.Campaign.Regions
{
    /// <summary>ER3-WRK-01：ERD-WRK-001/003 五类 WorkOrder（Haul/Build/Repair/Salvage/Recharge）的
    /// 唯一状态机实现，取代 ER2-SCENE-01/ER3-STO-01 遗留的"每类各自一套 _xxxRemainingSeconds 内存
    /// 字典 + 到达才补登一条几乎不参与状态机的 WorkOrderRecord"写法。
    ///
    /// ── 订单何时创建 ──
    /// 玩家点选目标那一刻（不是到达那一刻）就创建/复用订单并转 <see cref="WorkOrderState.Reserved"/>——
    /// 与旧写法（到达后才 new 一条 InProgress 记录）不同，机器在赶路途中也真实"持有"一份订单，
    /// 工作面板才有东西可显示，ERD-WRK-003"路径卡住/机器受控/机器死亡"这些中断规则在赶路阶段
    /// 才有意义去打断。消费型资源（Repair/Build）在创建那一刻立即 Reserve（真正扣款）——与
    /// ER3-ECO-01/ER2-SCENE-01 既有 UX 一致："下令那一刻就看到废料减少"，不是走到地方才扣。
    ///
    /// ── Duration/Progress 落盘 ──
    /// <see cref="WorkOrderRecord.Progress"/>/<see cref="WorkOrderRecord.Duration"/>（本 Story 新增字段）
    /// 直接持久化在订单里，真实进程重启不再需要"整段时长重新计时"的兜底（<c>RearmInterruptedWorkOrders</c>/
    /// <c>RearmInterruptedSalvage</c> 那类写法本 Story 起不再需要，读档后 <see cref="Tick"/> 直接从
    /// 上次的 Progress 续走）。
    ///
    /// ── 机器死亡/受控没有真实触发源 ──
    /// 归还谷地当前没有战斗，机器不会真的阵亡；"机器受控"只在 WASD 接管时发生。本类的死亡/受控处理
    /// 规则本身是真实、可独立单测的（<see cref="MachineRegistry.MarkDeadByLogicId"/> 已存在，只是尚无
    /// 归还谷地内的调用方），Play Mode 验收只能覆盖"受控"这一条真实可触发路径，死亡走离线单测直接调用
    /// 该 API 模拟，见 evidence 文档——这是依赖尚不存在（家园内战斗）的诚实范围裁剪，不是遗漏。</summary>
    public static class HomeValleyWorkOrders
    {
        public readonly struct WorkOrderOpResult
        {
            public readonly bool Success;
            public readonly string FailureReason;
            public readonly string WorkOrderId;

            private WorkOrderOpResult(bool success, string failureReason, string workOrderId)
            {
                Success = success;
                FailureReason = failureReason;
                WorkOrderId = workOrderId;
            }

            public static WorkOrderOpResult Ok(string workOrderId) => new WorkOrderOpResult(true, null, workOrderId);
            public static WorkOrderOpResult Fail(string reason) => new WorkOrderOpResult(false, reason, null);
        }

        private const string DestinationCore = HomeValleyLayout.RegionId + ":" + HomeValleyLayout.BuildingTypeCore;

        // ── 能力（RequiredTags 的最小落地：Demo 现存机型能力表）───────────────────────
        // ERC-001/002 是通用搬运轮式，"可搬运/建造/拆解/建筑基础维修/编队/直控"（DEMO-CONTENT-LOCK.md
        // §2.1）；ERC-003 是战斗履带，只能给自己 Recharge，不承担家园劳务——它当前不会在归还谷地出生
        // （由 ER4-FAC-01 装配站生产后驶出工厂），这里先落数据，不等它落地才补。

        private static readonly Dictionary<string, WorkOrderKind[]> ChassisCapabilities =
            new Dictionary<string, WorkOrderKind[]>
            {
                [HomeValleyLayout.Erc001ChassisId] = new[]
                {
                    WorkOrderKind.Haul, WorkOrderKind.Build, WorkOrderKind.Repair,
                    WorkOrderKind.Salvage, WorkOrderKind.Recharge, WorkOrderKind.Deliver,
                },
                [HomeValleyLayout.Erc002ChassisId] = new[]
                {
                    WorkOrderKind.Haul, WorkOrderKind.Build, WorkOrderKind.Repair,
                    WorkOrderKind.Salvage, WorkOrderKind.Recharge, WorkOrderKind.Deliver,
                },
                [HomeValleyLayout.Erc003ChassisId] = new[] { WorkOrderKind.Recharge },
                // ER3-SOFTLOCK-01：紧急救援机只能 Repair——AC-ECO-011"不能战斗、没有货舱、不能拆废料
                // 或刷生产统计"，只登记这一项能力，天然拒绝 Haul/Build/Salvage/Recharge。
                [HomeValleyLayout.ErcRescueChassisId] = new[] { WorkOrderKind.Repair },
            };

        private static string[] RequiredTagsFor(WorkOrderKind kind) => new[] { kind.ToString().ToLowerInvariant() };

        private static bool IsCapable(string chassisId, WorkOrderKind kind)
        {
            return ChassisCapabilities.TryGetValue(chassisId, out WorkOrderKind[] kinds) && kinds.Contains(kind);
        }

        // ── 查询 ─────────────────────────────────────────────────────────────────

        public static WorkOrderRecord Find(CampaignState state, string workOrderId)
        {
            return state?.WorkOrders?.FirstOrDefault(o => o.WorkOrderId == workOrderId);
        }

        private static bool IsTerminal(WorkOrderState s) =>
            s == WorkOrderState.Completed || s == WorkOrderState.Cancelled || s == WorkOrderState.Failed;

        /// <summary>工单还没结束（待分配 / 已分配 / 进行中 / 等待）。</summary>
        public static bool IsActive(WorkOrderRecord o) => o != null && !IsTerminal(o.State);

        /// <summary>这种底盘能不能做这一类工作（能力表）。</summary>
        public static bool CanDoKind(string chassisId, WorkOrderKind kind) => IsCapable(chassisId, kind);

        /// <summary>FG3-LOG-02：这个现场（建筑 ID 或 "beltplan:…"）还没结束的施工单。</summary>
        public static WorkOrderRecord FindActiveBuild(CampaignState state, string targetId) =>
            state?.WorkOrders == null ? null : FindActiveByTarget(state, WorkOrderKind.Build, targetId);

        /// <summary>还没结束的施工单数（劳动力提示用，O(工单数)）。</summary>
        public static int CountActiveConstruction(CampaignState state)
        {
            int n = 0;
            foreach (WorkOrderRecord o in state?.WorkOrders ?? Array.Empty<WorkOrderRecord>())
            {
                if (o != null && o.Kind == WorkOrderKind.Build && !IsTerminal(o.State))
                {
                    n++;
                }
            }
            return n;
        }

        public static WorkOrderRecord FindActiveByTarget(CampaignState state, WorkOrderKind kind, string targetId)
        {
            return state.WorkOrders?.LastOrDefault(o => o.Kind == kind && o.TargetId == targetId && !IsTerminal(o.State));
        }

        /// <summary>
        /// FG4-ECO-11 审查修复：正在由系统返还搬运单搬回家园的某种物品数量（地上等搬的 + 已装进搬运机器货舱的）。
        /// 施工“等待材料”时用它区分“家园里真的没有”与“掉在地上、机器正在搬回”（后者不该提示玩家再去打首领）。O(工作单数)，只在显示缺料文字时调用。
        /// </summary>
        public static int ReturningAmount(CampaignState state, string resourceType)
        {
            if (state?.WorkOrders == null || string.IsNullOrEmpty(resourceType))
            {
                return 0;
            }
            int n = 0;
            foreach (WorkOrderRecord o in state.WorkOrders)
            {
                if (o == null || o.Kind != WorkOrderKind.Haul || o.IssuerId != "return" || IsTerminal(o.State))
                {
                    continue;
                }
                GroundItemRecord item = HomeValleyCargo.FindGroundItem(state, o.SourceId);
                if (item != null)
                {
                    n += item.ResourceType == resourceType ? item.Amount : 0;
                }
                else if (o.AssignedMachineLogicId > 0 && MachineRegistry.TryGetRecord(o.AssignedMachineLogicId, out MachineRecord m) && m.Cargo != null)
                {
                    foreach (CargoEntry c in m.Cargo)
                    {
                        n += c.ResourceType == resourceType ? c.Amount : 0;
                    }
                }
            }
            return n;
        }

        public static WorkOrderRecord FindActiveOrderForMachine(CampaignState state, int machineLogicId)
        {
            if (machineLogicId <= 0)
            {
                return null;
            }
            return state.WorkOrders?.LastOrDefault(o => o.AssignedMachineLogicId == machineLogicId && !IsTerminal(o.State));
        }

        private static void Append(CampaignState state, WorkOrderRecord order)
        {
            state.WorkOrders = (state.WorkOrders ?? Array.Empty<WorkOrderRecord>()).Append(order).ToArray();
            // FG7-ENV-02（FGR-ENV-011“新的施工规划：可以放虚影，但要等静默夜结束后才开工”）：静默夜期间新开的施工单记进暂缓名单。
            Env.SilentNightService.OnBuildOrderCreated(state, order);
        }

        /// <summary>
        /// FG4-ECO-07 审查修复（P0）：工单 ID 在 <c>state.WorkOrders</c> 里必须唯一——读档遇到重复 ID 会整档拒绝恢复（CampaignRestoreOrchestrator）。
        /// <paramref name="baseId"/> 已被占用时依次追加 “~2”“~3”……，不依赖时钟（暂停中时钟不走，按时钟拼的 ID 会撞号）、不依赖数组长度（已结束工单清理后长度会回落）。
        /// 同一状态下结果确定（观察 / 不观察、存读档一致）。O(工单数 × 撞号次数)，只在开单时调用。
        /// </summary>
        public static string FreshOrderId(CampaignState state, string baseId)
        {
            if (Find(state, baseId) == null)
            {
                return baseId;
            }
            for (int n = 2; ; n++)
            {
                string id = baseId + "~" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (Find(state, id) == null)
                {
                    return id;
                }
            }
        }

        private static long NowTick(CampaignState state) => (long)(state.PlaySeconds * 1000f);

        // ── 通用创建前置校验 ─────────────────────────────────────────────────────

        private readonly struct MachineCheck
        {
            public readonly bool Ok;
            public readonly string FailureReason;
            public readonly MachineRecord Record;
            private MachineCheck(bool ok, string reason, MachineRecord record) { Ok = ok; FailureReason = reason; Record = record; }
            public static MachineCheck Pass(MachineRecord r) => new MachineCheck(true, null, r);
            public static MachineCheck Bad(string reason) => new MachineCheck(false, reason, null);
        }

        /// <summary>ER8-NEG-01：下令失败（修复/建造/拆解/拆除/充电/搬运）的玩家文字——此前只写日志，玩家点了没反应。
        /// 原因码原样留给逻辑与日志。</summary>
        public static string DescribeCommandFailure(string reason)
        {
            if (string.IsNullOrEmpty(reason))
            {
                return GameText.Get("home.wo.cannot_carry_out_this");
            }
            string shortfall = CampaignEconomyLedger.DescribeShortfall(reason);
            if (shortfall != null)
            {
                return shortfall + GameText.Get("home.wo.salvage_wreckage_and_haul");
            }
            if (reason.StartsWith("machine-not-capable:", StringComparison.Ordinal))
            {
                string kind = reason.Substring(reason.LastIndexOf(':') + 1);
                return GameText.Format("home.wo.this_machine_cannot_0", KindVerb(kind));
            }
            if (reason.StartsWith(GridFailurePrefix, StringComparison.Ordinal)) return reason.Substring(GridFailurePrefix.Length);
            // FG4-E2E-01（DEBT-FG4ECO11-06）：带当前战役状态描述——关键材料正被搬回时写“机器正在搬回”，与施工队列 / 悬停同一口径。
            if (reason.StartsWith(HomeValleyConstruction.MaterialsReasonPrefix, StringComparison.Ordinal)) return HomeValleyConstruction.DescribeMaterialsReason(CampaignSession.Current, reason);
            if (reason.StartsWith(UnsupportedResourcePrefix, StringComparison.Ordinal))
            {
                return Localization.GameText.Format("build.return.cannot_store", HomeValleyConstruction.MaterialName(reason.Substring(UnsupportedResourcePrefix.Length)));
            }
            if (reason.StartsWith("order-already-active", StringComparison.Ordinal)) return GameText.Get("home.wo.a_machine_is_already");
            if (reason == Env.SilentNightService.HoldReason) return Env.SilentNightService.HoldText(CampaignSession.Current);
            if (reason == HomeValleyConstruction.PersistBlockedReason) return GameText.Get("build.status.blocked_persist");
            if (reason.StartsWith("not-damaged", StringComparison.Ordinal)) return GameText.Get("home.wo.this_building_is_not");
            if (reason.StartsWith("no-repair-profile", StringComparison.Ordinal)) return GameText.Get("home.wo.this_building_cannot_be");
            if (reason.StartsWith("no-build-profile", StringComparison.Ordinal)) return GameText.Get("home.wo.cannot_build_here");
            if (reason.StartsWith("not-operational", StringComparison.Ordinal)) return GameText.Get("home.wo.only_operational_buildings_can");
            if (reason.StartsWith("building-not-found", StringComparison.Ordinal)
                || reason.StartsWith("ground-item-not-found", StringComparison.Ordinal)
                || reason.StartsWith("not-a-wreckage-node", StringComparison.Ordinal)
                || reason == "sitepersist-not-found"
                || reason == "region-not-found")
            {
                return GameText.Get("quest.fail.target_gone");
            }
            switch (reason)
            {
                case "machine-not-found-or-dead": return GameText.Get("home.wo.this_machine_is_no");
                case "machine-out-of-region": return GameText.Get("home.wo.this_machine_is_not");
                case "already-built": return GameText.Get("home.wo.already_built_here");
                case "already-salvaged": return GameText.Get("home.wo.this_wreckage_is_already");
                case "battery-already-full": return GameText.Get("home.wo.fully_charged_no_recharge");
                case "cannot-demolish-core": return GameText.Get("home.wo.the_reclamation_core_cannot");
                case "not-rebuildable": return Localization.GameText.Get("grid.reason.not_rebuildable");
                case "not-rescue-machine": return GameText.Get("home.wo.only_the_emergency_rescue");
                default: return GameText.Get("home.wo.cannot_carry_out_this");
            }
        }

        private static string KindVerb(string kind)
        {
            switch (kind)
            {
                case nameof(WorkOrderKind.Haul): return GameText.Get("home.wo.haul");
                case nameof(WorkOrderKind.Build): return GameText.Get("home.wo.build");
                case nameof(WorkOrderKind.Repair): return GameText.Get("home.wo.repair");
                case nameof(WorkOrderKind.Salvage): return GameText.Get("home.wo.salvage");
                case nameof(WorkOrderKind.Recharge): return GameText.Get("home.wo.recharge_other_buildings");
                case nameof(WorkOrderKind.Deliver): return Localization.GameText.Get("work.kind.deliver");
                default: return GameText.Get("home.wo.do_this_job");
            }
        }

        private static MachineCheck CheckMachine(int machineLogicId, WorkOrderKind kind)
        {
            if (!MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord record) || !record.IsAlive)
            {
                return MachineCheck.Bad("machine-not-found-or-dead");
            }
            if (record.RegionId != HomeValleyLayout.RegionId)
            {
                return MachineCheck.Bad("machine-out-of-region");
            }
            if (!IsCapable(record.ChassisId, kind))
            {
                return MachineCheck.Bad($"machine-not-capable:{record.ChassisId}:{kind}");
            }
            return MachineCheck.Pass(record);
        }

        // ── Repair ───────────────────────────────────────────────────────────────

        public static WorkOrderOpResult TryCreateRepair(CampaignState state, string buildingTypeId, int machineLogicId)
        {
            // FG3-LOG-06：同类建筑有多座时（电塔）优先修受损的那一座（修复工单仍按类型下单；按实例指定修哪一座见 FG-GAP-084 → FG6-DEF-05）。
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b =>
                                          b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == buildingTypeId && b.ConstructionState == BuildingConstructionState.Damaged)
                                      ?? state.BuildingRecords?.FirstOrDefault(b =>
                                          b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == buildingTypeId);
            if (building == null)
            {
                return WorkOrderOpResult.Fail($"building-not-found:{buildingTypeId}");
            }

            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Repair, building.BuildingId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            if (building.ConstructionState != BuildingConstructionState.Damaged)
            {
                return WorkOrderOpResult.Fail($"not-damaged:{building.ConstructionState}");
            }
            if (!HomeValleyLayout.RepairProfile.TryGetValue(buildingTypeId, out (int ScrapCost, float Seconds) profile))
            {
                return WorkOrderOpResult.Fail($"no-repair-profile:{buildingTypeId}");
            }

            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Repair);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }

            string workOrderId = building.BuildingId + ":repair:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string txId = workOrderId + ":tx";
            CampaignEconomyLedger.ProposeConsume(state, txId, building.BuildingId, CampaignEconomyLedger.ResourceScrap, profile.ScrapCost);
            CampaignEconomyLedger.LedgerResult reserve = CampaignEconomyLedger.Reserve(state, txId);
            if (!reserve.Success)
            {
                CampaignEconomyLedger.Cancel(state, txId);
                return WorkOrderOpResult.Fail($"insufficient-scrap:{reserve.FailureReason}");
            }

            var order = NewOrder(state, workOrderId, WorkOrderKind.Repair, building.BuildingId, machineLogicId,
                resourceTransactionId: txId, duration: profile.Seconds);
            Append(state, order);
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>FG4-ECO-05：建筑面板“维修 / 重建”派的单（进待分配池，由能维修的机器接；机器阵亡时回到池里，不作废）。</summary>
        public const string PoolRepairIssuer = "building-panel";

        /// <summary>
        /// FG4-ECO-05（FGR-ECO-013“维修由机器执行（维修工作单），消耗维修件”）：给一座建筑派一张进待分配池的维修单。
        /// - 受损（运转 / 禁用，耐久未满）：开单时从家园库存预留 <paramref name="itemAmount"/> 件 <paramref name="itemId"/>（维修件），完工消耗、耐久回满；
        ///   取消 / 目标被摧毁或拆除时全额退回。
        /// - 已摧毁（<see cref="BuildingConstructionState.Damaged"/>）：重建——沿用 Demo 的修复造价（废料，走资源事务），完工恢复运转、耐久回满。
        /// 唯一调用方 <see cref="Economy.BuildingOps.TryOrderRepair"/>（检查与原因文本在那里）。
        /// </summary>
        public static WorkOrderOpResult TryCreateRepairPool(CampaignState state, string buildingId, string itemId, int itemAmount, float seconds)
        {
            BuildingRecord building = state?.BuildingRecords?.FirstOrDefault(b => b != null && b.BuildingId == buildingId);
            if (building == null)
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            if (FindActiveByTarget(state, WorkOrderKind.Repair, buildingId) != null)
            {
                return WorkOrderOpResult.Fail("order-already-active");
            }
            string workOrderId = buildingId + ":repair:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string txId = null;
            if (building.ConstructionState == BuildingConstructionState.Damaged)
            {
                int cost = Economy.BuildingOps.RebuildCost(building, out float rebuildSeconds);
                if (cost < 0)
                {
                    return WorkOrderOpResult.Fail("no-repair-profile");
                }
                txId = workOrderId + ":tx";
                CampaignEconomyLedger.ProposeConsume(state, txId, buildingId, CampaignEconomyLedger.ResourceScrap, cost);
                CampaignEconomyLedger.LedgerResult reserve = CampaignEconomyLedger.Reserve(state, txId);
                if (!reserve.Success)
                {
                    CampaignEconomyLedger.Cancel(state, txId);
                    return WorkOrderOpResult.Fail("insufficient-scrap");
                }
                seconds = rebuildSeconds;
                itemId = null;
                itemAmount = 0;
            }
            else if (!string.IsNullOrEmpty(itemId) && itemAmount > 0)
            {
                if (!Economy.ItemCatalog.TryGet(itemId, out Economy.ItemDef item) || Economy.HomeInventory.Stock(state, item) < itemAmount)
                {
                    return WorkOrderOpResult.Fail("insufficient-items");
                }
                if (Economy.HomeInventory.RemoveUpTo(state, item, itemAmount) != itemAmount)
                {
                    return WorkOrderOpResult.Fail("insufficient-items");
                }
            }
            var order = NewOrder(state, workOrderId, WorkOrderKind.Repair, buildingId, 0, resourceTransactionId: txId, duration: Mathf.Max(0.1f, seconds));
            order.IssuerId = PoolRepairIssuer;
            order.State = WorkOrderState.Ready;
            order.ReservedItemId = string.IsNullOrEmpty(itemId) ? null : itemId;
            order.ReservedItemAmount = Math.Max(0, itemAmount);
            Append(state, order);
            Economy.StandingRuleService.OnRepairOrderCreated(state, order); // FG4-ECO-06：战时预案执行中时，新开的维修单立刻提到最高优先级（可追溯到规则）。
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>
        /// FG4-ECO-05（RTS 右键情境命令）：选中的机器右键一座受损 / 已摧毁的建筑 = 让这台机器去修 / 重建这一座（按实例）。
        /// 还没有维修单时走与面板“维修 / 重建”相同的开单（<see cref="Economy.BuildingOps.TryOrderRepair"/>：同样的检查、预留与原因文字），
        /// 再把单子指定给这台机器；已有单子在待分配池里时直接改派给它；已经有别的机器在做时拒绝。
        /// </summary>
        public static WorkOrderOpResult TryAssignRepair(CampaignState state, string buildingId, int machineLogicId)
        {
            if (state == null || string.IsNullOrEmpty(buildingId))
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Repair);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }
            WorkOrderRecord order = FindActiveRepair(state, buildingId);
            if (order == null)
            {
                if (!Economy.BuildingOps.TryOrderRepair(state, buildingId, out string message))
                {
                    return WorkOrderOpResult.Fail(GridFailurePrefix + message);
                }
                order = FindActiveRepair(state, buildingId);
                if (order == null)
                {
                    return WorkOrderOpResult.Fail("building-not-found");
                }
            }
            if (order.AssignedMachineLogicId == machineLogicId)
            {
                return WorkOrderOpResult.Ok(order.WorkOrderId);
            }
            if (order.AssignedMachineLogicId > 0 && order.State != WorkOrderState.Ready)
            {
                return WorkOrderOpResult.Fail($"order-already-active:{order.State}");
            }
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            order.FailureReason = null;
            WorkOrderOpResult r = ReassignExisting(state, order, machineLogicId);
            if (r.Success)
            {
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
            }
            return r;
        }

        /// <summary>FG4-ECO-05：这座建筑正在进行的维修单（没有 = null）。</summary>
        public static WorkOrderRecord FindActiveRepair(CampaignState state, string buildingId) => FindActiveByTarget(state, WorkOrderKind.Repair, buildingId);

        /// <summary>FG4-ECO-05：退回维修单预留的物品（取消 / 失败时；仓库放不下的放在建筑旁边）。返回退回的件数。</summary>
        private static int RefundReservedItems(CampaignState state, WorkOrderRecord order, Vector2 at)
        {
            if (order == null || string.IsNullOrEmpty(order.ReservedItemId) || order.ReservedItemAmount <= 0)
            {
                return 0;
            }
            int n = order.ReservedItemAmount;
            HomeValleyConstruction.ReturnMaterials(state, at, Economy.ItemCatalog.ResourceTypeOf(order.ReservedItemId), n, order.WorkOrderId + ":refund-items");
            order.ReservedItemAmount = 0;
            return n;
        }

        /// <summary>ER3-SOFTLOCK-01 AC-ECO-011"核心紧急重启搬运机…执行建筑修复"——紧急救援机专属的
        /// 免费修复：不走 <see cref="CampaignEconomyLedger"/>（<c>resourceTransactionId</c> 恒为
        /// null），因为这条机制存在的唯一理由就是"玩家连废料都拿不出手"（触发阈值本身是废料&lt;35，
        /// 极端情况下是 0）——如果紧急机自己的修复还要正常收费，AC-ECO-011 描述的"核心紧急重启"
        /// 在废料归零时会变得不可能打破死锁，与卡片"从正式 UI 恢复供电和可生产状态"的意图矛盾。
        /// 只允许 <see cref="HomeValleyLayout.ErcRescueChassisId"/> 调用，避免正式搬运机也走这条
        /// 免费捷径绕过正常经济。<see cref="CompleteRepair"/> 对 null 事务 id 安全跳过 Commit。</summary>
        public static WorkOrderOpResult TryCreateEmergencyRepair(CampaignState state, string buildingTypeId, int machineLogicId)
        {
            if (!MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord record) || !record.IsAlive
                || record.ChassisId != HomeValleyLayout.ErcRescueChassisId)
            {
                return WorkOrderOpResult.Fail("not-rescue-machine");
            }

            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b =>
                b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == buildingTypeId);
            if (building == null)
            {
                return WorkOrderOpResult.Fail($"building-not-found:{buildingTypeId}");
            }

            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Repair, building.BuildingId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            if (building.ConstructionState != BuildingConstructionState.Damaged)
            {
                return WorkOrderOpResult.Fail($"not-damaged:{building.ConstructionState}");
            }
            if (!HomeValleyLayout.RepairProfile.TryGetValue(buildingTypeId, out (int ScrapCost, float Seconds) profile))
            {
                return WorkOrderOpResult.Fail($"no-repair-profile:{buildingTypeId}");
            }

            string workOrderId = building.BuildingId + ":emergency-repair:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Repair, building.BuildingId, machineLogicId,
                resourceTransactionId: null, duration: profile.Seconds);
            Append(state, order);
            return WorkOrderOpResult.Ok(workOrderId);
        }

        // ── Build（FG0-ARCH-04 起一律经格网放置：HomeGridService.TryPlace → TryCreateBuildAt）─────────────

        /// <summary>Demo 建造位点选路径（机器选中后点“建造位”）：<paramref name="siteOrTypeId"/> 是开局布局里的建造位锚点
        /// （generator_2 / beacon_slot）或建造位的建筑类型。FG0-ARCH-04 起建造位只是“建议位置”，放置照样经过格网校验
        /// （被别的建筑占了、在迷雾里……都会给出原因），不再有第二套建造入口。</summary>
        public static WorkOrderOpResult TryCreateBuild(CampaignState state, string siteOrTypeId, int machineLogicId)
        {
            if (!TryResolveSite(siteOrTypeId, out GameConfig.fg.StartLayout site))
            {
                return WorkOrderOpResult.Fail($"no-build-profile:{siteOrTypeId}");
            }
            string plannedBuildingId = HomeValleyLayout.RegionId + ":" + site.TypeId;
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Build, plannedBuildingId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }
            if (state.BuildingRecords?.Any(b => b.BuildingId == plannedBuildingId) ?? false)
            {
                return WorkOrderOpResult.Fail("already-built");
            }
            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Build);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }
            Grid.GridCell cell = Grid.HomeGridService.AnchorCell(state, site.AnchorId);
            Grid.GridOpResult placed = Grid.HomeGridService.TryPlace(state, site.TypeId, cell, site.Rotation, machineLogicId);
            if (!placed.Success)
            {
                return WorkOrderOpResult.Fail(GridFailurePrefix + placed.Describe());
            }
            WorkOrderRecord order = FindActiveByTarget(state, WorkOrderKind.Build, placed.BuildingId);
            return order != null ? WorkOrderOpResult.Ok(order.WorkOrderId) : WorkOrderOpResult.Fail("order-missing");
        }

        /// <summary>格网放置被拒时的原因码前缀；后面跟当前语言的原因文本，<see cref="DescribeCommandFailure"/> 原样显示。</summary>
        public const string GridFailurePrefix = "grid:";

        /// <summary>FG3-LOG-02：家园仓库存不了的资源类型（后面跟资源类型），搬运被拒 / 失败时的原因码前缀。</summary>
        public const string UnsupportedResourcePrefix = "unsupported-resource-type:";

        private static bool TryResolveSite(string siteOrTypeId, out GameConfig.fg.StartLayout site)
        {
            site = null;
            if (siteOrTypeId == null)
            {
                return false;
            }
            if (Grid.GridContent.TryGetLayout(siteOrTypeId, out GameConfig.fg.StartLayout row) && row.Kind == "site")
            {
                site = row;
                return true;
            }
            foreach (GameConfig.fg.StartLayout r in Grid.GridContent.StartLayout)
            {
                if (r.Kind == "site" && r.TypeId == siteOrTypeId)
                {
                    site = r;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// FG0-ARCH-04：在格网上已经校验过的位置生成“规划中”的建筑记录（虚影）与施工单（唯一调用方 <see cref="Grid.HomeGridService.TryPlace"/>）。
        /// FG3-LOG-02（FGR-LOG-006）：放置时**不扣材料**（库存不够也能放）——虚影记下所需材料，施工单第一腿是“去仓库取料”，
        /// 机器取到多少运多少，进度不超过已到的材料（<see cref="HomeValleyConstruction"/>）；取消时已到现场的材料全额退回。
        /// <paramref name="machineLogicId"/> = 0 时工作单进入待分配池（Ready），由空闲机器按 ERD-WRK-002 自动领取。
        /// </summary>
        public static WorkOrderOpResult TryCreateBuildAt(CampaignState state, string buildingTypeId, string buildingId,
            Grid.GridCell pivot, int rotation, Vector2 center, int machineLogicId)
        {
            if (!HomeValleyLayout.BuildProfile.TryGetValue(buildingTypeId, out (int ScrapCost, float Seconds) profile))
            {
                return WorkOrderOpResult.Fail($"no-build-profile:{buildingTypeId}");
            }
            if (state.BuildingRecords?.Any(b => b.BuildingId == buildingId) ?? false)
            {
                return WorkOrderOpResult.Fail("already-built");
            }
            if (machineLogicId != 0)
            {
                MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Build);
                if (!check.Ok)
                {
                    return WorkOrderOpResult.Fail(check.FailureReason);
                }
            }

            string workOrderId = buildingId + ":build:" + Guid.NewGuid().ToString("N").Substring(0, 8);

            var planned = new BuildingRecord
            {
                BuildingId = buildingId,
                BuildingTypeId = buildingTypeId,
                RegionId = HomeValleyLayout.RegionId,
                Position = center,
                Rotation = Grid.GridMath.NormalizeRotation(rotation),
                GridX = pivot.X,
                GridY = pivot.Y,
                // FG4-ECO-11 修复：新建完工 = 满耐久（按 fg.TbBuildingService；原来写死 100，耐久上限不是 100 的建筑一建成就显示“受损”）。
                Health = Economy.BuildingOps.MaxDurability(buildingTypeId),
                ConstructionState = BuildingConstructionState.Planned,
                // ER7-BEACON-01：按 PowerProfile 默认优先级接入电网仲裁，查不到则退化 1。
                PowerPriority = HomeValleyLayout.PowerProfile.TryGetValue(buildingTypeId, out (float, int) profileEntry)
                    ? profileEntry.Item2
                    : 1,
                PowerState = BuildingPowerState.NotApplicable,
                Inventory = Array.Empty<CargoEntry>(),
                QueueIds = Array.Empty<string>(),
                BlockedReason = null,
                ConstructionRequired = Math.Max(0, profile.ScrapCost),
                ConstructionDelivered = 0,
            };
            // FG4-ECO-11（DEBT-FG3LOG02-02）：废料之外的材料（fg.TbBuildMaterial 的新建行，例如超控阵列的监听阵列核）一起记进虚影。
            Economy.BuildMaterials.ApplyToSite(planned, Economy.BuildMaterials.NewBuild(buildingTypeId));
            state.BuildingRecords = (state.BuildingRecords ?? Array.Empty<BuildingRecord>()).Append(planned).ToArray();

            var order = NewOrder(state, workOrderId, WorkOrderKind.Build, buildingId, machineLogicId,
                resourceTransactionId: null, duration: profile.Seconds);
            order.Leg = planned.ConstructionRequired > 0 || HomeValleyConstruction.HasExtras(planned) ? 1 : 0;
            if (machineLogicId == 0)
            {
                order.State = WorkOrderState.Ready; // 待分配池：空闲机器 0.5 秒内领取（ERD-WRK-002）。
            }
            Append(state, order);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>FG3-LOG-02：传送带规划的施工单（<see cref="HomeValleyConstruction.PlanBelts"/> 调用）：待分配池，第一腿去仓库取料（单价为 0 时直接去现场）。</summary>
        internal static WorkOrderRecord CreateConstructionOrder(CampaignState state, string targetId, int required, float duration)
        {
            string workOrderId = targetId + ":build:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            WorkOrderRecord order = NewOrder(state, workOrderId, WorkOrderKind.Build, targetId, 0, resourceTransactionId: null, duration: duration);
            order.Leg = required > 0 ? 1 : 0;
            order.State = WorkOrderState.Ready;
            Append(state, order);
            MarkAssignmentDirty();
            return order;
        }

        /// <summary>FG3-LOG-02：施工现场被摧毁后，施工单回到待分配池、进度归零（正在干活的机器放下这单，货舱里的材料退回仓库）。</summary>
        internal static void ResetForRebuild(CampaignState state, WorkOrderRecord order)
        {
            if (order == null || IsTerminal(order.State))
            {
                return;
            }
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            ReleaseBuildMachine(state, order, dropOnly: false);
            order.Progress = 0f;
            order.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 ? 1 : 0;
            order.State = WorkOrderState.Ready;
            order.FailureReason = null;
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty();
        }

        /// <summary>FG3-LOG-02：施工单放掉机器前，把机器货舱里这一趟的施工材料退回（机器阵亡时就地落地）。</summary>
        private static void ReleaseBuildMachine(CampaignState state, WorkOrderRecord order, bool dropOnly)
        {
            if (order.Kind != WorkOrderKind.Build || order.AssignedMachineLogicId <= 0
                || !MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord m))
            {
                return;
            }
            HomeValleyConstruction.ReleaseCargo(state, order, m, dropOnly);
        }

        // ── FG3-LOG-02：返还物的搬运单（仓库满时返还变成地面物，“由机器之后搬运”，FGR-LOG-007）──────────────────

        /// <summary>
        /// 给一份返还的地面物生成搬运单，进入待分配池：仓库有空间时由空闲机器（搬运偏好 &gt; 0）领取，搬回归还核心；
        /// 仓库满时搬运单等待（<see cref="HomeValleyConstruction.ReturnWaitReason"/>，不占机器），腾出空间自动回到待分配池。
        /// 同一份地面物只生成一张。只用于本系统产生的返还（拆除、取消、被摧毁），不会替玩家去搬别的地面物（FGR-BASE-020）。
        /// </summary>
        /// <summary>
        /// FG7-ENV-03 审查修复（P1）：一批 <see cref="TryCreateHaulPool"/>（每份地面物一张系统返还搬运单，已有进行中的搬运单就不再开）。
        /// ID 规则与逐个调用相同（<see cref="FreshOrderId"/> 的 “~2”“~3”……），但已有 ID / 目标用集合查、工单数组只追加一次（逐个调用每张都扫全部工单）。
        /// 调用方保证这些地面物刚落地、确实存在。返回新开的张数。
        /// </summary>
        public static int TryCreateHaulPools(CampaignState state, IReadOnlyList<string> groundItemIds)
        {
            if (state == null || groundItemIds == null || groundItemIds.Count == 0)
            {
                return 0;
            }
            WorkOrderRecord[] old = state.WorkOrders ?? Array.Empty<WorkOrderRecord>();
            // FG11-E2E-01 修复轮 4（DEBT-EMGRGL01-01 大批归零超 2 倍的根因之一）：已有工单的 ID / 搬运目标改查随数组引用维护的索引（原来每批按全部工单现建两张集合，O(工单总数)）。
            // 搬运单是否进行中仍在查询时读工单的当前状态（状态会就地改），结论与原先整表现建一致。
            HaulPoolIndex idx = HaulPoolIndexes.GetValue(state, _ => new HaulPoolIndex());
            if (!ReferenceEquals(idx.Source, old))
            {
                idx.Rebuild(old);
            }
            var batchTargets = new HashSet<string>(StringComparer.Ordinal);
            var fresh = new List<WorkOrderRecord>(groundItemIds.Count);
            foreach (string gid in groundItemIds)
            {
                if (string.IsNullOrEmpty(gid) || idx.HasActiveHaul(gid) || !batchTargets.Add(gid))
                {
                    continue;
                }
                string baseId = gid + ":haul:auto";
                string id = baseId;
                for (int n = 2; idx.Ids.Contains(id); n++)
                {
                    id = baseId + "~" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                idx.Ids.Add(id);
                WorkOrderRecord order = NewOrder(state, id, WorkOrderKind.Haul, gid, 0, resourceTransactionId: null, duration: 0f);
                order.SourceId = gid;
                order.DestinationId = DestinationCore;
                order.IssuerId = "return";
                order.State = WorkOrderState.Ready;
                fresh.Add(order);
            }
            if (fresh.Count == 0)
            {
                return 0;
            }
            var next = new WorkOrderRecord[old.Length + fresh.Count];
            Array.Copy(old, next, old.Length);
            fresh.CopyTo(next, old.Length);
            state.WorkOrders = next;
            idx.Source = next; // 就地同步：ID 已在上面记入，补记新单的搬运目标
            foreach (WorkOrderRecord o in fresh)
            {
                idx.AddHaul(o);
            }
            foreach (WorkOrderRecord o in fresh)
            {
                Env.SilentNightService.OnBuildOrderCreated(state, o); // 与 Append 同一口径（搬运单不受静默夜暂缓，这里立即返回）
            }
            MarkAssignmentDirty();
            return fresh.Count;
        }

        /// <summary>FG11-E2E-01 修复轮 4：<see cref="TryCreateHaulPools"/> 用的工单索引（全部工单 ID；搬运单按目标分组）。挂在 state 上（弱表）；
        /// 工单数组引用变了（外部整体替换 / 追加 / 清理）就整表重建。工单的 ID、种类、目标创建后不改，状态会就地改，所以“进行中”在查询时现读。</summary>
        private sealed class HaulPoolIndex
        {
            public WorkOrderRecord[] Source;
            public readonly HashSet<string> Ids = new HashSet<string>(StringComparer.Ordinal);
            private readonly Dictionary<string, List<WorkOrderRecord>> _haulByTarget = new Dictionary<string, List<WorkOrderRecord>>(StringComparer.Ordinal);

            public void Rebuild(WorkOrderRecord[] source)
            {
                Source = source;
                Ids.Clear();
                _haulByTarget.Clear();
                foreach (WorkOrderRecord o in source)
                {
                    if (o == null)
                    {
                        continue;
                    }
                    if (o.WorkOrderId != null)
                    {
                        Ids.Add(o.WorkOrderId);
                    }
                    AddHaul(o);
                }
            }

            public void AddHaul(WorkOrderRecord o)
            {
                if (o.Kind != WorkOrderKind.Haul || o.TargetId == null)
                {
                    return;
                }
                if (!_haulByTarget.TryGetValue(o.TargetId, out List<WorkOrderRecord> list))
                {
                    _haulByTarget[o.TargetId] = list = new List<WorkOrderRecord>(1);
                }
                list.Add(o);
            }

            public bool HasActiveHaul(string target)
            {
                if (!_haulByTarget.TryGetValue(target, out List<WorkOrderRecord> list))
                {
                    return false;
                }
                foreach (WorkOrderRecord o in list)
                {
                    if (!IsTerminal(o.State))
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CampaignState, HaulPoolIndex> HaulPoolIndexes =
            new System.Runtime.CompilerServices.ConditionalWeakTable<CampaignState, HaulPoolIndex>();

        public static WorkOrderOpResult TryCreateHaulPool(CampaignState state, string groundItemId)
        {
            if (state == null || string.IsNullOrEmpty(groundItemId))
            {
                return WorkOrderOpResult.Fail("invalid-args");
            }
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Haul, groundItemId);
            if (existing != null)
            {
                return WorkOrderOpResult.Ok(existing.WorkOrderId);
            }
            if (HomeValleyCargo.FindGroundItem(state, groundItemId) == null)
            {
                return WorkOrderOpResult.Fail($"ground-item-not-found:{groundItemId}");
            }
            // FG4-ECO-07 审查修复（P2）：原来撞号时追加数组长度——已结束工单清理（PruneHistory）后长度会回落，可能撞上还没清掉的同 ID 单。
            string workOrderId = FreshOrderId(state, groundItemId + ":haul:auto");
            var order = NewOrder(state, workOrderId, WorkOrderKind.Haul, groundItemId, 0, resourceTransactionId: null, duration: 0f);
            order.SourceId = groundItemId;
            order.DestinationId = DestinationCore;
            order.IssuerId = "return";
            order.State = WorkOrderState.Ready;
            Append(state, order);
            MarkAssignmentDirty();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>
        /// FG3-LOG-01（FGR-LOG-008 搬迁）：在新位置生成“搬迁目标”虚影与一张施工工作单（唯一调用方 <see cref="Grid.HomeGridService.TryRelocate"/>）。
        /// 不花材料（材料就是原建筑本身），工期 <paramref name="seconds"/>；工作单进入待分配池，由空闲机器领取。
        /// 虚影带上原建筑的电力优先级；完工时由 <see cref="CompleteBuild"/> 把原建筑换到新位置（见 <see cref="CompleteRelocation"/>）。
        /// </summary>
        public static WorkOrderOpResult TryCreateRelocationAt(CampaignState state, BuildingRecord source, string ghostId,
            Grid.GridCell pivot, int rotation, Vector2 center, float seconds)
        {
            if (source == null)
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            if (state.BuildingRecords?.Any(b => b.BuildingId == ghostId) ?? false)
            {
                return WorkOrderOpResult.Fail("already-relocating");
            }
            var ghost = new BuildingRecord
            {
                BuildingId = ghostId,
                BuildingTypeId = source.BuildingTypeId,
                RegionId = HomeValleyLayout.RegionId,
                Position = center,
                Rotation = Grid.GridMath.NormalizeRotation(rotation),
                GridX = pivot.X,
                GridY = pivot.Y,
                Health = source.Health,
                ConstructionState = BuildingConstructionState.Planned,
                PowerPriority = source.PowerPriority,
                PowerState = BuildingPowerState.NotApplicable,
                Inventory = Array.Empty<CargoEntry>(),
                QueueIds = Array.Empty<string>(),
                BlockedReason = null,
                RelocateFromId = source.BuildingId,
            };
            state.BuildingRecords = (state.BuildingRecords ?? Array.Empty<BuildingRecord>()).Append(ghost).ToArray();
            string workOrderId = ghostId + ":build:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Build, ghostId, 0, resourceTransactionId: null, duration: Mathf.Max(0.1f, seconds));
            order.State = WorkOrderState.Ready;
            Append(state, order);
            MarkAssignmentDirty();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>
        /// FG3-LOG-07（FGR-LOG-010 升级规划）：在原位生成“升级目标”虚影（新类型、同一枢轴格与朝向）与一张施工单（唯一调用方 <see cref="Grid.HomeGridService.TryUpgrade"/>）。
        /// 沿用搬迁的“完工那一刻原子换位”：虚影与原建筑占地完全重叠（占格让给原建筑），完工前原建筑照常运转；
        /// 施工要的材料 = 新旧造价的差额（<paramref name="diff"/>），机器从仓库取料送到现场（与普通虚影同一套取料腿）；完工时原建筑换成新类型，
        /// 保留 ID、生命、运行状态、库存、队列、电力优先级，投入 = 原投入 + 差额（拆除时全额返还）。取消 = 已到的差额材料全额退回，原建筑不受影响。
        /// </summary>
        public static WorkOrderOpResult TryCreateUpgradeAt(CampaignState state, BuildingRecord source, string ghostId, string toTypeId, int diff, float seconds, int toTier = 0,
            IReadOnlyList<Economy.BuildMaterialNeed> extras = null)
        {
            if (source == null)
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            if (state.BuildingRecords?.Any(b => b.BuildingId == ghostId) ?? false)
            {
                return WorkOrderOpResult.Fail("already-upgrading");
            }
            var ghost = new BuildingRecord
            {
                BuildingId = ghostId,
                BuildingTypeId = toTypeId,
                RegionId = HomeValleyLayout.RegionId,
                Position = source.Position,
                Rotation = source.Rotation,
                GridX = source.GridX,
                GridY = source.GridY,
                Health = source.Health,
                ConstructionState = BuildingConstructionState.Planned,
                PowerPriority = source.PowerPriority,
                PowerState = BuildingPowerState.NotApplicable,
                Inventory = Array.Empty<CargoEntry>(),
                QueueIds = Array.Empty<string>(),
                BlockedReason = null,
                RelocateFromId = source.BuildingId,
                ConstructionRequired = Math.Max(0, diff),
                ConstructionDelivered = 0,
                // FG4-ECO-05：有等级的建筑（仓库 / 信号塔）升级虚影类型不变，带目标等级；名字跟着显示。
                Tier = toTier,
                CustomName = source.CustomName,
            };
            // FG4-ECO-11：升级差额里废料之外的材料（超控阵列 T2 熔炉心 / T3 超算残核），与废料同一套取料腿。
            Economy.BuildMaterials.ApplyToSite(ghost, extras);
            state.BuildingRecords = (state.BuildingRecords ?? Array.Empty<BuildingRecord>()).Append(ghost).ToArray();
            string workOrderId = ghostId + ":build:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Build, ghostId, 0, resourceTransactionId: null, duration: Mathf.Max(0.1f, seconds));
            order.Leg = ghost.ConstructionRequired > 0 || HomeValleyConstruction.HasExtras(ghost) ? 1 : 0;
            order.State = WorkOrderState.Ready;
            Append(state, order);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>FG3-LOG-01：还没开工的规划被挪到新位置——正在赶路的机器放下这单（回待分配池），按新位置重新分配；
        /// 旧的到达回调因为工单不再是“已分配”而失效（<see cref="OnArrivedAtWork"/> 只认 Reserved）。
        /// 原先领单的机器同时收到停止移动（与路径受阻放单一致）：本方法由格网服务调用、拿不到调用方的移动委托，
        /// 所以先记下机器，下一次 <see cref="Tick"/> 开头、分配之前统一发停止——免得它白跑到已经空了的旧位置。</summary>
        public static void OnPlanMoved(CampaignState state, WorkOrderRecord order)
        {
            if (order == null || order.State != WorkOrderState.Reserved)
            {
                return;
            }
            PathWatch.Remove(order.WorkOrderId);
            if (order.AssignedMachineLogicId > 0 && !PendingMovementRelease.Contains(order.AssignedMachineLogicId))
            {
                PendingMovementRelease.Add(order.AssignedMachineLogicId);
            }
            ReleaseBuildMachine(state, order, dropOnly: false); // FG3-LOG-02：货舱里正运往旧位置的材料退回仓库。
            order.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 ? 1 : 0;
            order.State = WorkOrderState.Ready;
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty();
        }

        /// <summary>规划被挪走后待停下的机器（上限 = 同一帧内被挪动的已分配规划数，个位数；每次 Tick 开头清空）。</summary>
        private static readonly List<int> PendingMovementRelease = new List<int>(4);

        /// <summary>对 <see cref="OnPlanMoved"/> 记下的机器发停止移动：只停此刻没有别的活跃工单的机器
        /// （同一帧里已被重新分配或被玩家接管的不动）。</summary>
        private static void DrainPendingMovementRelease(CampaignState state, Action<int> releaseMachineMovement)
        {
            if (PendingMovementRelease.Count == 0)
            {
                return;
            }
            for (int i = 0; i < PendingMovementRelease.Count; i++)
            {
                int id = PendingMovementRelease[i];
                if (FindActiveOrderForMachine(state, id) == null)
                {
                    releaseMachineMovement?.Invoke(id);
                }
            }
            PendingMovementRelease.Clear();
        }

        /// <summary>自检用：还有多少台机器等着被停下。</summary>
        public static int PendingMovementReleaseCount => PendingMovementRelease.Count;

        // ── Salvage（拆解残骸，保持 ER3-STO-01 已验证的落地/收货行为）────────────────

        public static WorkOrderOpResult TryCreateSalvage(CampaignState state, string nodeId, int machineLogicId)
        {
            if (nodeId != HomeValleyLayout.Wreckage1NodeId && nodeId != HomeValleyLayout.Wreckage2NodeId)
            {
                return WorkOrderOpResult.Fail($"not-a-wreckage-node:{nodeId}");
            }
            RegionRecord region = state.RegionRecords?.FirstOrDefault(r => r.RegionId == HomeValleyLayout.RegionId);
            if (region == null)
            {
                return WorkOrderOpResult.Fail("region-not-found");
            }

            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Salvage, nodeId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            if (region.DestroyedNodeIds != null && region.DestroyedNodeIds.Contains(nodeId))
            {
                return WorkOrderOpResult.Fail("already-salvaged");
            }

            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Salvage);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }

            string workOrderId = nodeId + ":salvage:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string txId = nodeId + ":salvage-tx"; // 沿用 ER3-STO-01 的固定派生 id：一个残骸只拆一次，天然幂等。
            CampaignEconomyLedger.ProposeProduce(state, txId, nodeId, CampaignEconomyLedger.ResourceScrap, HomeValleyLayout.WreckageScrapYield);
            CampaignEconomyLedger.Reserve(state, txId);

            var order = NewOrder(state, workOrderId, WorkOrderKind.Salvage, nodeId, machineLogicId,
                resourceTransactionId: txId, duration: HomeValleyLayout.WreckageDismantleSeconds);
            Append(state, order);
            return WorkOrderOpResult.Ok(workOrderId);
        }

        // ── Demolish（ER3-SOFTLOCK-01 AC-ECO-012：拆除非核心建筑，按实际投入50%返还）──────
        // 刻意复用 WorkOrderKind.Salvage 而不新增枚举值——ERD-WRK-001 把 kind 定义为"封闭"集合
        // （Haul/Build/Repair/Salvage/Recharge），"拆解"本来就是这份契约里最贴切的语义；
        // CompleteSalvage 按 TargetId 是残骸节点还是 BuildingId 分流到两套完成逻辑，工作面板/
        // 看门狗/分配引擎全部免费直接复用，不需要为一个新 kind 再铺一遍状态机。

        public static WorkOrderOpResult TryCreateDemolish(CampaignState state, string buildingTypeId, int machineLogicId)
        {
            if (buildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                return WorkOrderOpResult.Fail("cannot-demolish-core");
            }
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b =>
                b.RegionId == HomeValleyLayout.RegionId && b.BuildingTypeId == buildingTypeId);
            if (building == null)
            {
                return WorkOrderOpResult.Fail($"building-not-found:{buildingTypeId}");
            }
            return TryCreateDemolishBuilding(state, building.BuildingId, machineLogicId);
        }

        /// <summary>FG0-ARCH-04：按建筑 ID 拆除（同类建筑可以有多座，按类型找会拆错那一座）。
        /// <paramref name="machineLogicId"/> = 0：拆除模式下的“标记拆除”，工作单进入待分配池由空闲机器领取。</summary>
        public static WorkOrderOpResult TryCreateDemolishBuilding(CampaignState state, string buildingId, int machineLogicId)
        {
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b =>
                b.RegionId == HomeValleyLayout.RegionId && b.BuildingId == buildingId);
            if (building == null)
            {
                return WorkOrderOpResult.Fail($"building-not-found:{buildingId}");
            }
            if (building.BuildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                return WorkOrderOpResult.Fail("cannot-demolish-core");
            }
            if (Grid.HomeGridService.IsDemolishForbidden(building.BuildingTypeId))
            {
                // FG0-ARCH-04（FG00 B11）：本局无法重建的开局建筑（placeable=0）拆了会让引用它的目标永远完不成，战役软锁。
                // 拆除模式与 Demo 的“点选机器再点建筑”两条入口都在这里拦住。
                return WorkOrderOpResult.Fail("not-rebuildable");
            }

            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Salvage, building.BuildingId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready || machineLogicId == 0)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            if (building.ConstructionState != BuildingConstructionState.Operational)
            {
                // Damaged 建筑走 Repair（还没真的建成/修复过，谈不上"实际投入"可以拆返）；
                // Planned/Building/Disabled/Destroyed 同样不是合法拆除目标。
                return WorkOrderOpResult.Fail($"not-operational:{building.ConstructionState}");
            }

            if (machineLogicId != 0)
            {
                MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Salvage);
                if (!check.Ok)
                {
                    return WorkOrderOpResult.Fail(check.FailureReason);
                }
            }

            string workOrderId = building.BuildingId + ":demolish:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            // FG3-LOG-02（FGR-LOG-007“全额返还”；DEBT-FG0ARCH04-02 关闭）：返还在完工那一刻按建筑实际投入的全额 + 内部缓存结算
            // （<see cref="CompleteDemolish"/>），不再预登记“一半”的生产事务。开局即运转、从没花过材料的建筑投入为 0，返还 0（忠于“实际投入”）。
            var order = NewOrder(state, workOrderId, WorkOrderKind.Salvage, building.BuildingId, machineLogicId,
                resourceTransactionId: null, duration: HomeValleyLayout.DemolishSeconds);
            if (machineLogicId == 0)
            {
                order.State = WorkOrderState.Ready;
            }
            Append(state, order);
            MarkAssignmentDirty();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        // ── 遗迹回收（FG7-ENV-05，FGR-ENV-051“探索后可以派机器回收”）──────────────────
        // 与拆除同理复用 WorkOrderKind.Salvage（ERD-WRK-001 kind 是封闭集合；“到现场干 N 秒”就是拆解的语义），TargetId = 遗迹点 ID（relic:…）：
        // ResolveWorkPosition / CompleteSalvage 按前缀分流，工作面板、看门狗、分配引擎、取消、接入打断全部原样复用。
        // 校验（迷雾、已回收、已有人在回收）在 Env.HomeExplorationService.OrderRecovery；这里只建单。

        /// <summary>FG7-ENV-05：建一张遗迹回收单。<paramref name="machineLogicId"/> = 0 进待分配池（空闲的搬运机领取），否则指定这台机器。</summary>
        public static WorkOrderOpResult TryCreateRelicRecovery(CampaignState state, string relicId, int machineLogicId, float duration)
        {
            if (!Env.HomeExplorationService.IsPoiId(relicId))
            {
                return WorkOrderOpResult.Fail("relic-not-found");
            }
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Salvage, relicId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready || machineLogicId == 0)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }
            if (machineLogicId != 0)
            {
                MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Salvage);
                if (!check.Ok)
                {
                    return WorkOrderOpResult.Fail(check.FailureReason);
                }
            }
            string workOrderId = relicId + ":recover:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Salvage, relicId, machineLogicId, resourceTransactionId: null, duration: Math.Max(0.1f, duration));
            if (machineLogicId == 0)
            {
                order.State = WorkOrderState.Ready;
            }
            Append(state, order);
            MarkAssignmentDirty();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        // ── 清除长期留存物（EMG2-PERSIST-01，FGR-EMG-154）────────────────────────
        // 与遗迹回收同理复用 Salvage（“到现场干 N 秒”），TargetId = sitepersist:w / p:Id：工作面板、看门狗、分配引擎、取消、接入打断全部原样复用。
        // 校验在 Emergence.SitePersistService；这里只建单与预留。

        /// <summary>
        /// 建一张清除单（进待分配池）：开单时从家园库存预留废料（完工才消耗；取消 / 目标没了全额返还，B03）。
        /// 库存不够时有多少预留多少、照样开单——堵路时绝不能因为没料清不掉（B11 保底）。
        /// </summary>
        public static WorkOrderOpResult TryCreateSiteClear(CampaignState state, string targetId, float duration, int scrap)
        {
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Salvage, targetId);
            if (existing != null)
            {
                return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
            }
            string workOrderId = FreshOrderId(state, targetId + ":clear"); // 暂停中可以反复下单 / 取消，时钟不走，ID 不能按时钟拼（重复 ID 读档会整档拒绝）
            var order = NewOrder(state, workOrderId, WorkOrderKind.Salvage, targetId, 0, resourceTransactionId: null, duration: Math.Max(0.1f, duration));
            order.State = WorkOrderState.Ready;
            if (scrap > 0 && Economy.ItemCatalog.TryGet(Economy.ItemCatalog.ScrapId, out Economy.ItemDef item))
            {
                order.ReservedItemId = item.Id;
                order.ReservedItemAmount = Economy.HomeInventory.RemoveUpTo(state, item, scrap);
            }
            Append(state, order);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>FG-GAP-246：右键残骸 / 固态斑块直接指派某台家园机器去清除。校验机器能力，复用已有待分配清除单或新建并立即派给该机。</summary>
        public static WorkOrderOpResult TryAssignSiteClear(CampaignState state, string targetId, float duration, int scrap, int machineLogicId)
        {
            if (state == null || string.IsNullOrEmpty(targetId))
            {
                return WorkOrderOpResult.Fail("sitepersist-not-found");
            }
            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Salvage);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }
            WorkOrderRecord order = FindActiveByTarget(state, WorkOrderKind.Salvage, targetId);
            if (order == null)
            {
                WorkOrderOpResult created = TryCreateSiteClear(state, targetId, duration, scrap);
                if (!created.Success)
                {
                    return created;
                }
                order = Find(state, created.WorkOrderId);
                if (order == null)
                {
                    return WorkOrderOpResult.Fail("sitepersist-not-found");
                }
            }
            if (order.AssignedMachineLogicId == machineLogicId)
            {
                return WorkOrderOpResult.Ok(order.WorkOrderId);
            }
            if (order.AssignedMachineLogicId > 0 && order.State != WorkOrderState.Ready)
            {
                return WorkOrderOpResult.Fail($"order-already-active:{order.State}");
            }
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            order.FailureReason = null;
            WorkOrderOpResult r = ReassignExisting(state, order, machineLogicId);
            if (r.Success)
            {
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
            }
            return r;
        }

        // ── Haul（地面物两阶段搬运，复用 HomeValleyCargo 的票据 API）──────────────────

        public static WorkOrderOpResult TryCreateHaul(CampaignState state, string groundItemId, int machineLogicId)
        {
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Haul, groundItemId);
            if (existing != null)
            {
                if (IsReturnDangerHold(existing))
                {
                    // 复审 P2：先校验玩家点的机器，不合格就原样保留暂停与阵亡计数（失败的点击不清掉“连续阵亡就暂停”的保护）。
                    MachineCheck holdCheck = CheckMachine(machineLogicId, existing.Kind);
                    if (!holdCheck.Ok)
                    {
                        return WorkOrderOpResult.Fail(holdCheck.FailureReason);
                    }
                    // FG15-BAL-01（FG-GAP-244）：玩家亲手点搬运 = 明确要搬：解除暂停 / 暂缓、阵亡计数清零，按玩家命令派这台机器。
                    WaitingWatch.Remove(existing.WorkOrderId);
                    existing.State = WorkOrderState.Ready;
                    existing.FailureReason = null;
                    existing.ReturnDeaths = 0;
                }
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            GroundItemRecord item = HomeValleyCargo.FindGroundItem(state, groundItemId);
            if (item == null)
            {
                return WorkOrderOpResult.Fail($"ground-item-not-found:{groundItemId}");
            }
            if (!HomeValleyCargo.CanStore(item.ResourceType))
            {
                // FG3-LOG-02（DEBT-FG3LOG02-01）：家园仓库目前只存废料；返还落地的物品（传送带物品、建筑缓存）搬回去也放不进，
                // 不派一趟必然失败的搬运（此前交付时物品会从货舱里消失）。物品表接入（FG4-ECO-01）后这里放开。
                return WorkOrderOpResult.Fail(UnsupportedResourcePrefix + item.ResourceType);
            }

            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Haul);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }

            string workOrderId = groundItemId + ":haul:" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Haul, groundItemId, machineLogicId,
                resourceTransactionId: null, duration: 0f);
            order.SourceId = groundItemId;
            order.DestinationId = DestinationCore;
            Append(state, order);
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>第一腿到达（地面物所在位置）：拾取——移出地面、镜像进机器货舱
        /// （<see cref="MachineRecord.Cargo"/>，ER3-STO-01 预留但未强制使用的字段，本 Story 起真正
        /// 承载"搬运在途"的持久化状态，跨帧/跨进程重启都能正确复原，不再需要临时票据）。</summary>
        public static bool OnArrivedAtHaulSource(CampaignState state, string workOrderId)
        {
            WorkOrderRecord order = Find(state, workOrderId);
            if (order == null || order.Kind != WorkOrderKind.Haul || order.State != WorkOrderState.Reserved)
            {
                return false;
            }

            PathWatch.Remove(order.WorkOrderId); // 离开 Reserved（第一腿赶路结束）。

            HomeValleyCargo.HaulTicket ticket = HomeValleyCargo.TryReserveHaul(state, order.SourceId);
            if (ticket == null)
            {
                // 地面物在赶路途中消失（另一动作已收走）——目标已毁，取消订单，机器空手返回战略层。
                order.State = WorkOrderState.Cancelled;
                order.FailureReason = "source-vanished";
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty(); // 机器立即空出来，ER3-WRK-02 分配引擎不必等满 0.5 秒窗口。
                return false;
            }

            if (MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord machine))
            {
                machine.Cargo = new[] { new CargoEntry { ResourceType = ticket.ResourceType, Amount = ticket.Amount } };
            }

            order.State = WorkOrderState.InProgress; // 第二腿：搬运在途，货已在机器货舱里。
            return true;
        }

        /// <summary>第二腿到达（交付点，固定为归还核心）：交付；仓满则 Waiting/storage-full，货物
        /// 留在机器货舱（不落地、不丢失），<see cref="Tick"/> 每帧重试直到腾出空间或玩家取消。</summary>
        public static void OnArrivedAtHaulDestination(CampaignState state, string workOrderId)
        {
            WorkOrderRecord order = Find(state, workOrderId);
            if (order == null || order.Kind != WorkOrderKind.Haul || order.State != WorkOrderState.InProgress)
            {
                return;
            }
            TryDeliverHaul(state, order);
        }

        /// <summary>交付前自己先查容量——不能直接靠 <see cref="HomeValleyCargo.CommitHaul"/> 判定失败，
        /// 那个方法失败时会把物品放回地面（服务"拾取即交付"的旧单帧流程，见其文档），而这里的货物
        /// 一直稳定持有在 <see cref="MachineRecord.Cargo"/>——两边都保留会变成"货舱和地面各一份"的
        /// 真实复制 bug（实测踩到过）。仓满就地留在货舱，不调用 CommitHaul，不产生地面物副本。</summary>
        private static void TryDeliverHaul(CampaignState state, WorkOrderRecord order)
        {
            if (!MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord machine)
                || machine.Cargo == null || machine.Cargo.Length == 0)
            {
                order.State = WorkOrderState.Failed;
                order.FailureReason = "cargo-lost";
                MarkAssignmentDirty();
                return;
            }

            CargoEntry cargo = machine.Cargo[0];
            if (!HomeValleyCargo.CanStore(cargo.ResourceType))
            {
                // 仓库存不了的物品（旧存档或别的入口带进货舱的）：放回机器脚下的地面，不从货舱里凭空消失。
                HomeValleyCargo.SpawnGroundItem(state, HomeValleyLayout.RegionId, machine.WorldPosition, cargo.ResourceType, cargo.Amount,
                    order.SourceId + ":redrop:" + order.WorkOrderId);
                machine.Cargo = Array.Empty<CargoEntry>();
                order.State = WorkOrderState.Failed;
                order.FailureReason = UnsupportedResourcePrefix + cargo.ResourceType;
                MarkAssignmentDirty();
                return;
            }
            int available = HomeValleyCargo.GetAvailableSpace(state, cargo.ResourceType);
            // FG8-LOOT-03（关闭 DEBT-FG8LOOT01-06）：带身份的加密固件交付时进固件库、不占仓库，仓库满也照常交付。
            if (available < cargo.Amount && !Economy.FieldLootService.NeedsNoStorage(state, order.SourceId))
            {
                order.State = WorkOrderState.Waiting;
                order.FailureReason = $"storage-full:need={cargo.Amount}:have={available}";
                return;
            }

            var ticket = new HomeValleyCargo.HaulTicket
            {
                ResourceType = cargo.ResourceType,
                Amount = cargo.Amount,
                SalvageInstanceId = order.SourceId,
                SourcePosition = machine.WorldPosition,
            };
            HomeValleyCargo.StoreResult delivered = HomeValleyCargo.CommitHaul(state, ticket);
            if (!delivered.Success)
            {
                // 防御性兜底：容量校验和 CommitHaul 之间理论上不该出现竞态（单线程、同一帧内完成），
                // 万一未来出现，CommitHaul 已经把货放回地面——这里同步清空货舱，不留双份。
                machine.Cargo = Array.Empty<CargoEntry>();
                order.State = WorkOrderState.Waiting;
                order.FailureReason = delivered.FailureReason;
                return;
            }

            machine.Cargo = Array.Empty<CargoEntry>();
            order.State = WorkOrderState.Completed;
            order.FailureReason = null;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
            MarkAssignmentDirty();
        }

        // ── Recharge ─────────────────────────────────────────────────────────────

        public static WorkOrderOpResult TryCreateRecharge(CampaignState state, int machineLogicId)
        {
            string targetId = "recharge:" + machineLogicId;
            WorkOrderRecord existing = FindActiveByTarget(state, WorkOrderKind.Recharge, targetId);
            if (existing != null)
            {
                if (existing.State != WorkOrderState.Ready)
                {
                    return WorkOrderOpResult.Fail($"order-already-active:{existing.State}");
                }
                return ReassignExisting(state, existing, machineLogicId);
            }

            MachineCheck check = CheckMachine(machineLogicId, WorkOrderKind.Recharge);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }

            float max = HomeValleyLayout.BatteryCapacity.TryGetValue(check.Record.ChassisId, out float cap) ? cap : 100f;
            if (check.Record.Battery >= max)
            {
                return WorkOrderOpResult.Fail("battery-already-full");
            }

            string workOrderId = targetId + ":" + Guid.NewGuid().ToString("N").Substring(0, 8);
            var order = NewOrder(state, workOrderId, WorkOrderKind.Recharge, targetId, machineLogicId,
                resourceTransactionId: null, duration: 0f);
            Append(state, order);
            return WorkOrderOpResult.Ok(workOrderId);
        }

        // ── 通用：到达工作地点（Repair/Build/Salvage/Recharge 共用）────────────────────

        public static void OnArrivedAtWork(CampaignState state, string workOrderId)
        {
            WorkOrderRecord order = Find(state, workOrderId);
            if (order == null)
            {
                return;
            }
            if (order.Kind == WorkOrderKind.Haul)
            {
                // 通用到达入口也接搬运单（自检与瞬时到达的调用方统一走这里）：取货那一腿到了 → 拾取，下一次 Tick 发起送货那一腿；
                // 送货那一腿到了 → 交付。正式的家园控制器仍按两腿各自的回调走（HaulSourceArrival / HaulDestinationArrival），行为相同。
                if (order.State == WorkOrderState.Reserved)
                {
                    if (OnArrivedAtHaulSource(state, workOrderId))
                    {
                        QueueNextLeg(order);
                    }
                }
                else if (order.State == WorkOrderState.InProgress)
                {
                    OnArrivedAtHaulDestination(state, workOrderId);
                }
                return;
            }
            if (order.State != WorkOrderState.Reserved)
            {
                return;
            }
            if (Economy.StandingRuleService.IsRuleRebuild(state, order) && Economy.StandingRuleService.RebuildSiteBurning(state, order))
            {
                HoldForFire(state, order); // DEBT-EMGREXIT-06：到了仓库 / 现场那一刻那里在烧——不取料、不进场、不施工，等火灭
                return;
            }
            if (order.Kind == WorkOrderKind.Build && ArriveBuildLeg(state, order))
            {
                return;
            }
            if (order.Kind == WorkOrderKind.Salvage && Env.DecoyTerminalService.OnArrive(state, order))
            {
                return; // FG12-EVT-05：到场的是诱饵终端——带标记器的机器扫描识别 / 没带的触发陷阱，工单已作废，不进入读取
            }

            if (!string.IsNullOrEmpty(order.ResourceTransactionId))
            {
                CampaignEconomyLedger.MarkRunning(state, order.ResourceTransactionId);
            }
            PathWatch.Remove(order.WorkOrderId); // 离开 Reserved：赶路看门狗不再需要跟踪这条订单。
            order.State = WorkOrderState.InProgress;
            order.UnreachableNotified = false; // 到了工作地点：以后再次无法到达要重新通知。
            // 故意不把 Progress 清零：新订单本来就是 0（NewOrder 初始化），但机器受控中断后被重新指派
            // 续工的订单，Progress 是"已经干了多少"的真实进度（ERD-WRK-003"机器受控...保留已搬货物"
            // 同一条纪律延伸到工作进度本身，不是只保货物），这里清零会让续工的人白干一次已完成的部分。
        }

        /// <summary>
        /// FG3-LOG-02：施工单的到达。返回 true = 本方法已处理完（取料那一腿）。
        /// - 取料腿（Leg=1，机器在仓库）：取这一趟的材料进货舱，转为去现场那一腿，下一次 Tick 发起移动；仓库里没有货 → 等待材料、放掉机器（不扣料）。
        /// - 现场腿（Leg=0）：货舱里的材料放进虚影，然后由调用方转为施工中（与其它工单同一段）。
        /// </summary>
        private static bool ArriveBuildLeg(CampaignState state, WorkOrderRecord order)
        {
            MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord machine);
            if (order.Leg == 1)
            {
                PathWatch.Remove(order.WorkOrderId);
                int got = HomeValleyConstruction.TryFetch(state, order, machine);
                if (got <= 0)
                {
                    int need = HomeValleyConstruction.MaterialsStillNeeded(state, order);
                    if (need <= 0)
                    {
                        order.Leg = 0; // 已经不缺料（材料在别处被补齐 / 规划缩短）：直接去现场。
                        QueueNextLeg(order);
                        return true;
                    }
                    EnterWaitingMaterials(state, order);
                    return true;
                }
                order.Leg = 0; // “无法到达”通知的防刷屏标记只在真正到了现场时清（取料不算），否则去不了现场时每次重试都会再发一条。
                QueueNextLeg(order);
                return true;
            }
            HomeValleyConstruction.Deposit(state, order, machine);
            return false;
        }

        /// <summary>施工单转为“等待材料”：放掉机器（机器空闲，可以去做别的），原因写明还差多少；库存有货后回到待分配池。</summary>
        private static void EnterWaitingMaterials(CampaignState state, WorkOrderRecord order)
        {
            PathWatch.Remove(order.WorkOrderId);
            ReleaseBuildMachine(state, order, dropOnly: false);
            int need = HomeValleyConstruction.MaterialsStillNeeded(state, order);
            // 每张施工单只在第一次缺料时发通知（之后“有一点货 → 取完 → 又缺”的来回不刷屏；状态一直写在队列与悬停里）。
            bool first = WaitingNotified.Add(order.WorkOrderId);
            order.State = WorkOrderState.Waiting;
            order.Leg = 1;
            // FG4-ECO-11：原因码带上卡住的那种材料（materials:还差:库存:资源类型），队列 / 悬停据此写明缺什么、从哪儿来。
            order.FailureReason = HomeValleyConstruction.MaterialsReason(state, order);
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty();
            if (first)
            {
                HomeValleyConstruction.NotifyWaitingMaterials(state, order, need);
            }
            // FG-GAP-189 / 243：仓库里有废料、却预留给在等一次凑齐的那座——规则日志写一次“等材料（预留给 X）”（施工队列由 DescribeStatus 写明）。
            if (order.RuleQueueTick > 0 && HomeValleyConstruction.StockOf(state, CampaignEconomyLedger.ResourceScrap) > 0
                && Economy.StandingRuleService.ReservedScrapFor(state, order, out string holder) > 0)
            {
                Economy.StandingRuleService.NoteReservedWait(state, order, holder);
            }
        }

        // ── EMG-R 出口补缺口第 4 轮（DEBT-EMGREXIT-06）：自动重建派出的单那里后来起火 ──────────────────────

        /// <summary>
        /// 自动重建派出的单（被摧毁建筑的重建单 / 传送带虚影的施工单）派出之后那里才起火（任何 structDps &gt; 0 的斑块或燃烧液洼，按数值判）：
        /// 取料、送料、逐格施工哪一段都挂起——机器撤出（放掉机器、停下移动，不再往危险格里走；货舱里这一趟的材料退回仓库），
        /// 已送到现场的材料留在原地、仍记在这张单名下（重建单开单时预留的废料事务原样保留），单子转为“等火灭”（施工队列 / 建筑面板写明）；
        /// 火灭后回到待分配池自动续做（施工进度保留）。玩家手动取消照旧（全额退回）。
        /// 与派工评估同一节奏（≤ 每 0.5 秒，派工之前先跑：在烧的单这一轮不会被派出去），另在到达那一刻再判一次（<see cref="OnArrivedAtWork"/>）。
        /// O(在办工单数)，在烧的判断在内核里算（O(斑块 + 区域)，只对自动重建的单）。
        /// </summary>
        private static void HoldRuleRebuildsOnFire(CampaignState state)
        {
            WorkOrderRecord[] orders = state.WorkOrders;
            if (orders == null)
            {
                return;
            }
            for (int i = 0; i < orders.Length; i++)
            {
                WorkOrderRecord o = orders[i];
                if (o == null || IsTerminal(o.State) || o.RuleSerial <= 0 || (o.Kind != WorkOrderKind.Repair && o.Kind != WorkOrderKind.Build))
                {
                    continue;
                }
                bool held = IsFireHeld(o);
                if (!held && !Economy.StandingRuleService.IsRuleRebuild(state, o))
                {
                    continue; // 挂着的单即使规则后来被删了也照样等火灭后续做（不会永远挂着）
                }
                bool fire = Economy.StandingRuleService.RebuildSiteBurning(state, o);
                if (held && !fire)
                {
                    ResumeFromFire(state, o);
                }
                else if (!held && fire)
                {
                    HoldForFire(state, o);
                }
            }
        }

        /// <summary>这张单正因为那里起火挂着（等火灭）。</summary>
        public static bool IsFireHeld(WorkOrderRecord o) =>
            o != null && o.State == WorkOrderState.Waiting && o.FailureReason == HomeValleyConstruction.FireHoldReason;

        private static void HoldForFire(CampaignState state, WorkOrderRecord o)
        {
            PathWatch.Remove(o.WorkOrderId);
            WaitingWatch.Remove(o.WorkOrderId);
            int machine = o.AssignedMachineLogicId;
            ReleaseBuildMachine(state, o, dropOnly: false); // 货舱里这一趟退回仓库（不丢）；现场已有的材料不动
            // 审查 r5：机器已经站在火里（在现场施工 / 正穿过）就撤到圈外，不是原地停下；不在火里才停下移动（下一次 Tick 开头，这一轮又被派去做别的活的不停）。
            if (machine > 0 && !EvacuateFromFire(machine) && !PendingMovementRelease.Contains(machine))
            {
                PendingMovementRelease.Add(machine);
            }
            o.AssignedMachineLogicId = 0;
            o.State = WorkOrderState.Waiting;
            o.FailureReason = HomeValleyConstruction.FireHoldReason;
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            Economy.StandingRuleService.NoteFireHold(state, o, hold: true);
        }

        /// <summary>
        /// 机器此刻站在会烧蚀设施的斑块 / 燃烧液洼里：给它一条走到圈外的移动（落点由内核按斑块圆心与半径算，<see cref="Combat.CombatSite.StructHazardEscape"/>），返回 true；
        /// 不在火里、家园没载入（纯逻辑 Tick 的自检）返回 false（调用方照旧停下移动）。
        /// </summary>
        private static bool EvacuateFromFire(int machine)
        {
            Combat.CombatSite site = WorldSim.WorldSimulation.Home != null && WorldSim.WorldSimulation.Home.IsLoaded ? WorldSim.WorldSimulation.Home.Combat : null;
            if (site == null || !site.TryGetMachinePosition(machine, out Vector2 at) || !site.StructHazardEscape(at, out Vector2 safe)
                || !site.TryGetMachineMarker(machine, out HomeValleyMachineMarker marker))
            {
                return false;
            }
            marker.CommandMoveTo(new Vector3(safe.x, 1f, safe.y));
            return true;
        }

        /// <summary>FG15-BAL-01（FG-GAP-233）：这台机器此刻在熔穿相态里（家园没载入 = false）。</summary>
        public static bool InMeltdown(int machine)
        {
            Combat.CombatSite site = WorldSim.WorldSimulation.Home != null && WorldSim.WorldSimulation.Home.IsLoaded ? WorldSim.WorldSimulation.Home.Combat : null;
            return site != null && site.MachineInPhase(machine, BinGames.Sim.Combat.EmgPhaseConst.Overheat);
        }

        private static void ResumeFromFire(CampaignState state, WorkOrderRecord o)
        {
            o.State = WorkOrderState.Ready;
            o.FailureReason = null;
            if (o.Kind == WorkOrderKind.Build)
            {
                o.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, o) > 0 ? 1 : 0; // 现场材料够了直接去现场，不够先去取（已送到的不重复取）
            }
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            Economy.StandingRuleService.NoteFireHold(state, o, hold: false);
        }

        /// <summary>已经发过“等待材料”通知的施工单（瞬态；读档后同一张单最多再提醒一次）。</summary>
        private static readonly HashSet<string> WaitingNotified = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>取料 / 取货之后要发起的下一腿（下一次 <see cref="Tick"/> 开头统一调 beginAssignedMovement；上限 = 同一步到达的机器数）。</summary>
        private static readonly List<string> PendingLeg = new List<string>(4);

        private static void QueueNextLeg(WorkOrderRecord order)
        {
            if (!PendingLeg.Contains(order.WorkOrderId))
            {
                PendingLeg.Add(order.WorkOrderId);
            }
        }

        private static void DrainPendingLegs(CampaignState state, Action<WorkOrderRecord> beginAssignedMovement)
        {
            if (PendingLeg.Count == 0)
            {
                return;
            }
            var ids = PendingLeg.ToArray();
            PendingLeg.Clear();
            foreach (string id in ids)
            {
                WorkOrderRecord o = Find(state, id);
                if (o == null || o.AssignedMachineLogicId <= 0)
                {
                    continue;
                }
                bool buildLeg = o.Kind == WorkOrderKind.Build && o.State == WorkOrderState.Reserved;
                bool haulLeg = o.Kind == WorkOrderKind.Haul && o.State == WorkOrderState.InProgress;
                bool selfLeg = IsRuleSelfKind(o.Kind) && o.State == WorkOrderState.Reserved; // FG4-ECO-06：规则派给这台机器自己的送修 / 驻防
                if (buildLeg || haulLeg || selfLeg)
                {
                    beginAssignedMovement?.Invoke(o);
                }
            }
        }

        /// <summary>自检用：等着发起下一腿的工单数。</summary>
        public static int PendingLegCount => PendingLeg.Count;

        // ── 通用创建辅助 ─────────────────────────────────────────────────────────

        private static WorkOrderRecord NewOrder(CampaignState state, string workOrderId, WorkOrderKind kind,
            string targetId, int machineLogicId, string resourceTransactionId, float duration)
        {
            return new WorkOrderRecord
            {
                WorkOrderId = workOrderId,
                Kind = kind,
                IssuerId = "player",
                TargetId = targetId,
                SourceId = null,
                DestinationId = null,
                RequiredTags = RequiredTagsFor(kind),
                ResourceTransactionId = resourceTransactionId,
                Priority = 0,
                CreatedTick = NowTick(state),
                AssignedMachineLogicId = machineLogicId,
                State = WorkOrderState.Reserved,
                FailureReason = null,
                RetryCount = 0,
                Progress = 0f,
                Duration = duration,
            };
        }

        private static WorkOrderOpResult ReassignExisting(CampaignState state, WorkOrderRecord order, int machineLogicId)
        {
            MachineCheck check = CheckMachine(machineLogicId, order.Kind);
            if (!check.Ok)
            {
                return WorkOrderOpResult.Fail(check.FailureReason);
            }

            // Haul 的货物挂在"上一台"机器的 Cargo 上（若已拾取），换机重派要把货物转移过去——
            // 抽象为"另一台机器接手运货"，不是复制/凭空生成。
            if (order.Kind == WorkOrderKind.Haul && MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord prev)
                && prev.Cargo != null && prev.Cargo.Length > 0)
            {
                MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord next);
                if (next != null)
                {
                    next.Cargo = prev.Cargo;
                }
                prev.Cargo = Array.Empty<CargoEntry>();
            }

            order.AssignedMachineLogicId = machineLogicId;
            order.State = WorkOrderState.Reserved;
            order.RetryCount++;
            return WorkOrderOpResult.Ok(order.WorkOrderId);
        }

        // ── 中断：玩家取消 ───────────────────────────────────────────────────────

        public static void CancelOrder(CampaignState state, string workOrderId, Vector2 machineCurrentPosition)
        {
            WorkOrderRecord order = Find(state, workOrderId);
            if (order == null || IsTerminal(order.State))
            {
                return;
            }

            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            ReleaseResourcesAndCargo(state, order, machineCurrentPosition, refund: true);
            order.State = WorkOrderState.Cancelled;
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
        }

        // ── 中断：机器受控（WASD 接管）────────────────────────────────────────────

        /// <summary>ERD-WRK-003 第三条："机器受控：保留已搬货物，订单回 Ready，不复制物品"——资源
        /// 事务/货舱原样保留（不退款、不落地），只是暂停并解除机器绑定，等待玩家之后重新指派
        /// （可以是同一台机器，也可以是另一台——本 Story 不强制回到原机器，Ready 是"任何合格机器
        /// 都能接手"的通用等待态，与 ER3-WRK-02 的自动分配池是同一批候选）。</summary>
        public static void OnMachinePossessed(CampaignState state, int machineLogicId)
        {
            WorkOrderRecord order = FindActiveOrderForMachine(state, machineLogicId);
            if (order == null)
            {
                return;
            }
            if (IsRuleSelfKind(order.Kind))
            {
                // FG4-ECO-06：规则派给这台机器自己的送修 / 驻防只属于它——玩家接入或下了别的命令 = 玩家接管，单子取消（规则记为“你改动过”，这次不再派）。
                PathWatch.Remove(order.WorkOrderId);
                WaitingWatch.Remove(order.WorkOrderId);
                order.State = WorkOrderState.Cancelled;
                order.FailureReason = PlayerTookOverReason;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                return;
            }
            PathWatch.Remove(order.WorkOrderId);
            // FG3-LOG-02：施工单被接入打断时，货舱里这一趟的材料退回仓库（机器不带着施工材料去打仗；订单回池后别的机器重新取料）。
            ReleaseBuildMachine(state, order, dropOnly: false);
            if (order.Kind == WorkOrderKind.Build)
            {
                order.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 && order.State != WorkOrderState.InProgress ? 1 : order.Leg;
            }
            order.State = WorkOrderState.Ready;
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty(); // 订单立即回到分配池，另一台空闲机器不必等满 0.5 秒窗口。
        }

        /// <summary>FG3-LOG-02（FGR-BASE-020 / FG-GAP-063）：玩家把机器调去做别的（右键另一个工作目标、派去远征）时，
        /// 让出它手上的工单——与接入打断同一套处理（施工单：货舱材料退回仓库、回待分配池，虚影与已到现场的材料保留）。</summary>
        public static void YieldToPool(CampaignState state, int machineLogicId) => OnMachinePossessed(state, machineLogicId);

        /// <summary>
        /// FG3-LOG-02（FGR-LOG-006 / FGR-BASE-020）：玩家选中机器、右键点中还没建成的虚影 = “去建这个”。
        /// 不新建施工单、不撤销规划、不扣料：把这座虚影现有的施工单交给这台机器（按当前这一腿走：缺料先去仓库取）。
        /// 施工单已经在别的机器手上 → 拒绝（与别的工单“已有机器在做”一致）；缺料且仓库没货 → 拒绝并写明缺什么（不白跑一趟）。
        /// </summary>
        public static WorkOrderOpResult TryAssignConstruction(CampaignState state, string siteId, int machineLogicId)
        {
            WorkOrderRecord order = state == null ? null : FindActiveBuild(state, siteId);
            if (order == null)
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            if (order.AssignedMachineLogicId == machineLogicId)
            {
                return WorkOrderOpResult.Ok(order.WorkOrderId);
            }
            if (order.AssignedMachineLogicId > 0)
            {
                return WorkOrderOpResult.Fail($"order-already-active:{order.State}");
            }
            if (Env.SilentNightService.IsConstructionHeld(state, order))
            {
                return WorkOrderOpResult.Fail(Env.SilentNightService.HoldReason); // FG7-ENV-02：静默夜期间新放的规划等结束后开工。
            }
            if (HomeValleyConstruction.IsNextBeltCellBlockedByPersist(state, order, out _))
            {
                return WorkOrderOpResult.Fail(HomeValleyConstruction.PersistBlockedReason); // FG-GAP-270：规划格被场地物占据，先清除场地物。
            }
            int need = HomeValleyConstruction.MaterialsStillNeeded(state, order);
            // FG4-ECO-11：还缺的材料里有一种有货就能去取（废料以外的材料同样算）；都没货才拒绝，原因写卡住的那种。
            if (need > 0 && !HomeValleyConstruction.HasFetchableStock(state, order))
            {
                return WorkOrderOpResult.Fail(HomeValleyConstruction.MaterialsReason(state, order));
            }
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            order.Leg = need > 0 ? 1 : 0;
            order.FailureReason = null;
            WorkOrderOpResult r = ReassignExisting(state, order, machineLogicId);
            if (r.Success)
            {
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
            }
            return r;
        }

        // ── 每帧驱动 ─────────────────────────────────────────────────────────────

        /// <summary>由 <see cref="HomeValleyController.Update"/> 每帧调用一次，只遍历当前非终态订单
        /// （归还谷地量级恒定个位数，不违反"热更层每帧不得 O(建筑/敌人数)"的性能纪律——那条规则约束
        /// 的是战斗热路径，不是这种个位数量级的战略层管理循环）。
        /// <paramref name="getMachinePosition"/>：查询机器当前世界 XZ 坐标（用于赶路阶段的路径停滞
        /// 看门狗，以及 ER3-WRK-02 分配引擎估算路径距离），找不到返回 null。<paramref name="releaseMachineMovement"/>：
        /// PathBlocked 触发时让调用方对应地 <c>marker.CancelCommandMove()</c>。<paramref name="isDirectControlled"/>：
        /// ERD-WRK-002"直控机器暂不领取新单"的判定来源（<see cref="HomeValleyController"/> 的 <c>_possessed</c>
        /// 是私有字段，只能靠委托查询，不下沉到本类）。<paramref name="beginAssignedMovement"/>：分配引擎选中
        /// 一台空闲机器后，让调用方对该订单发起真实移动（复用玩家点选下令同一条移动链）。本类不直接依赖
        /// MonoBehaviour/Transform 类型。</summary>
        /// <param name="remainingPath">FG0-ARCH-06：机器沿路线剩余的长度（米；不在沿路线走返回 null）。赶路看门狗用它判断“有没有在推进”——
        /// 绕路时直线距离会暂时变大，只看直线会把正常绕行误判成路径受阻。</param>
        /// <param name="resumeDelivery">FG0-ARCH-06：搬运送货那一腿（核心）无法到达、等待 30 秒后，重新下达送货赶路。</param>
        public static void Tick(CampaignState state, float dt, Func<int, Vector2?> getMachinePosition,
            Action<int> releaseMachineMovement, Func<int, bool> isDirectControlled, Action<WorkOrderRecord> beginAssignedMovement,
            Func<int, float?> remainingPath = null, Action<WorkOrderRecord> resumeDelivery = null)
        {
            if (state == null)
            {
                return;
            }
            TakenByPlayer = isDirectControlled;
            DrainPendingMovementRelease(state, releaseMachineMovement);
            DrainPendingLegs(state, beginAssignedMovement);
            AllocateFetchStock(state, dt);

            if (state.WorkOrders != null && state.WorkOrders.Length > 0)
            {
                _spaceEpoch++;
                foreach (WorkOrderRecord order in state.WorkOrders)
                {
                    if (IsTerminal(order.State))
                    {
                        continue;
                    }
                    if (ReturnWaitStill(state, order))
                    {
                        continue; // FG15-SYS-02（DEBT-EMGRGL01-01）：等空间的返还单，判定输入都没变 → 结论仍是“等”，不再逐张重查
                    }
                    _spaceEpoch++; // 其余工单的处理可能改仓储 / 地面物：排在它后面的返还单重新取空间
                    if (order.Kind == WorkOrderKind.Build && order.ResourceTransactionId != null)
                    {
                        HomeValleyConstruction.MigrateLegacyBuildOrder(state, order); // FG3-LOG-02：旧存档“放置即预留”的施工单，只迁移一次。
                    }
                    if (order.State == WorkOrderState.Ready && order.AssignedMachineLogicId == 0)
                    {
                        // FG7-ENV-02：静默夜期间新放的施工规划不派机器，等结束（原因写进工单，施工队列 / 悬停照写）。
                        if (Env.SilentNightService.IsConstructionHeld(state, order))
                        {
                            order.State = WorkOrderState.Waiting;
                            order.FailureReason = Env.SilentNightService.HoldReason;
                            continue;
                        }
                        // FG3-LOG-02：取料腿的施工单在库存为 0 时不派机器（派过去也是空跑），转为等待材料；
                        // 返还物的搬运单在仓库放不下时同样等待，不让机器扛着货在核心门口干等。
                        if (order.Kind == WorkOrderKind.Build && order.Leg == 1 && !HomeValleyConstruction.HasFetchableStock(state, order)
                            && HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0)
                        {
                            EnterWaitingMaterials(state, order);
                            continue;
                        }
                        if (order.Kind == WorkOrderKind.Haul && order.IssuerId == "return" && !ReturnHaulHasSpace(state, order))
                        {
                            order.State = WorkOrderState.Waiting;
                            order.FailureReason = HomeValleyConstruction.ReturnWaitReason;
                            NoteReturnWait(state, order);
                            continue;
                        }
                        if (order.Kind == WorkOrderKind.Haul && order.IssuerId == "return" && ReturnHaulInDanger(state, order))
                        {
                            DeferReturnHaul(order); // FG15-BAL-01（FG-GAP-244）：突袭进行中 / 返还物在危险斑块里，不派机器去送死
                            continue;
                        }
                    }

                    // 机器死亡检查：对当前仍绑定机器的订单统一检查存活状态，覆盖 Reserved/InProgress 两态。
                    if (order.AssignedMachineLogicId > 0
                        && (!MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord assignedRecord) || !assignedRecord.IsAlive))
                    {
                        HandleMachineDeath(state, order);
                        continue;
                    }

                    switch (order.State)
                    {
                        case WorkOrderState.Reserved:
                            TickReserved(state, order, dt, getMachinePosition, releaseMachineMovement, remainingPath);
                            break;
                        case WorkOrderState.InProgress:
                            TickInProgress(state, order, dt, resumeDelivery);
                            break;
                        case WorkOrderState.Waiting:
                            TickWaiting(state, order, dt);
                            break;
                    }
                }
            }

            TickBatteryRegen(state, dt);
            TickAssignment(state, dt, getMachinePosition, isDirectControlled, beginAssignedMovement);
            HomeValleyConstruction.TickLabor(state, dt, isDirectControlled);
        }

        private static bool IsWaitingMaterials(WorkOrderRecord order) =>
            order.Kind == WorkOrderKind.Build && order.State == WorkOrderState.Waiting && order.FailureReason != null
            && order.FailureReason.StartsWith(HomeValleyConstruction.MaterialsReasonPrefix, StringComparison.Ordinal);

        /// <summary>取料库存分配的脏标记与节流计时（瞬态；读档后第一次 Tick 必跑一次）。</summary>
        private static bool _fetchDirty = true;
        private static float _fetchTimer;
        private static int _fetchLastStock = int.MinValue;
        private static readonly List<WorkOrderRecord> FetchCandidates = new List<WorkOrderRecord>(16);

        /// <summary>
        /// FG3-LOG-02（审查修复：库存不够分时多台机器空跑、优先级失效）：把仓库里的材料按“施工优先级高 → 放下得早”分给要取料的施工单。
        /// 预算 = 库存 − 正在去仓库取料的施工单这一趟要拿的量；排在前面、预算够的施工单留在 / 回到待分配池，
        /// 排不上的转为“等待材料”（放掉机器、写明缺什么，每张单只通知一次），预算腾出来后按同一顺序放回。
        /// 已经不缺料的等待单直接回池去现场。只在库存变化、工单状态变化（<see cref="MarkAssignmentDirty"/>）或每 0.5 秒时跑，
        /// O(工单数)；候选按优先级做稳定插入排序（候选 = 等料 / 待取料的虚影数）。
        /// </summary>
        private static void AllocateFetchStock(CampaignState state, float dt)
        {
            WorkOrderRecord[] orders = state.WorkOrders;
            if (orders == null || orders.Length == 0)
            {
                return;
            }
            // FG4-ECO-11：库存键 = 废料 + 物品库存版本（多材料：任何一种材料的库存变了都重新分配）。
            int stock = HashCode.Combine(Mathf.FloorToInt(state.Scrap), Economy.HomeInventory.Revision);
            bool fetchDue;
            if (!string.IsNullOrEmpty(WorldSim.WorldSimulation.CurrentSiteId) && GameLogic.Core.GameClock.StepHz > 0)
            {
                long everyTicks = Math.Max(1L, GameLogic.Core.GameClock.TicksFor(AssignIntervalSeconds));
                fetchDue = _fetchDirty || stock != _fetchLastStock || (GameLogic.Core.GameClock.Ticks % everyTicks == 0);
            }
            else
            {
                _fetchTimer += dt;
                fetchDue = _fetchDirty || stock != _fetchLastStock || _fetchTimer >= AssignIntervalSeconds;
            }
            if (!fetchDue)
            {
                return;
            }
            _fetchDirty = false;
            _fetchTimer = 0f;
            _fetchLastStock = stock;

            FetchCandidates.Clear();
            FetchBudget.Clear();
            for (int i = 0; i < orders.Length; i++)
            {
                WorkOrderRecord o = orders[i];
                if (o == null || o.Kind != WorkOrderKind.Build || IsTerminal(o.State))
                {
                    continue;
                }
                if (IsWaitingMaterials(o))
                {
                    FetchCandidates.Add(o);
                    continue;
                }
                if (o.Leg != 1)
                {
                    continue;
                }
                if (o.State == WorkOrderState.Reserved && o.AssignedMachineLogicId > 0)
                {
                    // 正在去仓库取料的那一趟按它会取的那种材料预先扣掉（多材料：每种材料各自一份预算）。
                    MachineRegistry.TryGetRecord(o.AssignedMachineLogicId, out MachineRecord carrier);
                    string m = HomeValleyConstruction.NextFetchMaterial(state, o) ?? CampaignEconomyLedger.ResourceScrap;
                    FetchBudget[m] = BudgetOf(state, m) - Math.Min(HomeValleyConstruction.CarryFor(carrier), HomeValleyConstruction.NeedOf(state, o, m));
                }
                else if (o.State == WorkOrderState.Ready && o.AssignedMachineLogicId == 0)
                {
                    FetchCandidates.Add(o);
                }
            }
            if (FetchCandidates.Count == 0)
            {
                return;
            }
            // 稳定插入排序：优先级高的在前，同优先级保持工单数组顺序（= 放下先后，与施工队列同一顺序）。
            for (int i = 1; i < FetchCandidates.Count; i++)
            {
                WorkOrderRecord cur = FetchCandidates[i];
                int j = i - 1;
                while (j >= 0 && FetchCandidates[j].Priority < cur.Priority)
                {
                    FetchCandidates[j + 1] = FetchCandidates[j];
                    j--;
                }
                FetchCandidates[j + 1] = cur;
            }

            bool changed = false;
            foreach (WorkOrderRecord o in FetchCandidates)
            {
                int need = HomeValleyConstruction.MaterialsStillNeeded(state, o);
                bool waiting = o.State == WorkOrderState.Waiting;
                if (need <= 0)
                {
                    if (waiting || o.Leg != 0)
                    {
                        o.Leg = 0; // 已经不缺料（材料在别处被补齐 / 规划缩短）：直接去现场。
                        o.State = WorkOrderState.Ready;
                        o.FailureReason = null;
                        changed = true;
                    }
                    continue;
                }
                // 还缺的材料里，按取料顺序找第一种还有预算的（废料优先）：分到了就去取，一种都分不到就等。
                // FG-GAP-189：自动重建派出的虚影单不取用预留给在等一次凑齐材料、攒得齐的那几座的废料（不看摧毁先后，FG-GAP-243）（预算先扣掉预留）。
                string pick = null;
                HomeValleyConstruction.NeededMaterials(state, o, FetchNeedScratch);
                int reservedScrap = o.RuleQueueTick > 0 ? Economy.StandingRuleService.ReservedScrapFor(state, o, out _) : 0;
                for (int k = 0; k < FetchNeedScratch.Count && pick == null; k++)
                {
                    if (BudgetOf(state, FetchNeedScratch[k]) - (FetchNeedScratch[k] == CampaignEconomyLedger.ResourceScrap ? reservedScrap : 0) > 0)
                    {
                        pick = FetchNeedScratch[k];
                    }
                }
                if (pick != null)
                {
                    FetchBudget[pick] = BudgetOf(state, pick) - Math.Min(HomeValleyConstruction.CarryPerTrip, HomeValleyConstruction.NeedOf(state, o, pick));
                    if (waiting)
                    {
                        o.Leg = 1;
                        o.State = WorkOrderState.Ready;
                        o.FailureReason = null;
                        changed = true;
                    }
                    continue;
                }
                if (!waiting)
                {
                    EnterWaitingMaterials(state, o); // 排不上：等待材料（不派机器空跑）。
                    changed = true;
                }
                else if (reservedScrap > 0 && HomeValleyConstruction.StockOf(state, CampaignEconomyLedger.ResourceScrap) > 0
                         && Economy.StandingRuleService.ReservedScrapFor(state, o, out string holder) > 0)
                {
                    Economy.StandingRuleService.NoteReservedWait(state, o, holder); // FG-GAP-189：本来就在等料、仓库来了废料却预留给前面那座——规则日志写一次“等材料（预留给 X）”
                }
            }
            FetchCandidates.Clear();
            if (changed)
            {
                _assignDirty = true;
                HomeValleyConstruction.Touch();
            }
        }

        /// <summary>FG4-ECO-11：取料分配里每种材料的剩余预算（库存 − 已经承诺给别的施工单的量）；一次分配内有效。</summary>
        private static readonly Dictionary<string, int> FetchBudget = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly List<string> FetchNeedScratch = new List<string>(4);

        private static int BudgetOf(CampaignState state, string material)
        {
            if (!FetchBudget.TryGetValue(material, out int b))
            {
                b = HomeValleyConstruction.StockOf(state, material);
                FetchBudget[material] = b;
            }
            return b;
        }

        /// <summary>返还物搬运单：地面物还在、家园放得下它（家园能存的一切物品：废料、仓库固体、核心保管库物品；
        /// 与 <see cref="HomeValleyCargo.CommitHaul"/> 的拒收条件同源）。家园存不了的（流体等）一直等。
        /// FG4-ECO-11 审查修复（P1）：原来只认废料，关键材料（保管库物品）施工途中机器阵亡落地后，返还搬运单永远停在等空间。</summary>
        private static bool ReturnHaulHasSpace(CampaignState state, WorkOrderRecord order)
        {
            GroundItemRecord item = HomeValleyCargo.FindGroundItem(state, order.SourceId);
            return item != null && HomeValleyCargo.CanStore(item.ResourceType)
                   && (HomeValleyCargo.GetAvailableSpace(state, item.ResourceType) >= item.Amount
                       || Economy.FieldLootService.NeedsNoStorage(state, item.SalvageInstanceId)); // FG8-LOOT-03：加密固件不占仓库
        }

        // ── FG15-SYS-02（DEBT-EMGRGL01-01）：等空间返还单的事件驱动判定 ─────────────────────
        // 原来每步对每张等空间的返还单重查一遍（找地面物 ×2、能否存、可用空间、是否不占仓库：约 1.2 μs / 张，3 万张 36 ms / 步）。
        // 结论只取决于：这件地面物在不在（地面物数组只整体替换，引用不变 = 还在）、它的种类与数量（记录会被原地改：部分拾取 g.Amount -= take、同地合堆 pile.Amount += n，所以另记记录本身逐项比）、这种物品此刻的可用空间与能否存、
        // 它是不是不占仓库的加密固件（战利品身份表同样只整体替换）。判“仍要等”时记下这几样（NoteReturnWait）；之后每步只比两个数组引用，
        // 可用空间按种类取一次（同一步里、两张单之间只要处理过别的工单就重新取，GetAvailableSpace 的全部输入都覆盖到），结论与逐张重查逐字相同。

        /// <summary>同一步里可用空间的有效期号：每步开始、每处理一张别的工单 +1。</summary>
        private static int _spaceEpoch = 1;
        private static readonly Dictionary<string, int> WaitTypeSlots = new Dictionary<string, int>(StringComparer.Ordinal);
        private static string[] _waitTypes = new string[8];
        private static int[] _waitSpace = new int[8];
        private static bool[] _waitCanStore = new bool[8];
        private static int[] _waitSpaceEpoch = new int[8];

        /// <summary>自检：本进程里走快路径（不重查）的次数。</summary>
        public static long ReturnWaitFastHits;
        /// <summary>自检对照组：true = 关掉快路径，每步逐张重查（原实现），用来逐步比工单状态证明逐字等价。</summary>
        public static bool ReturnWaitFastOffForTests;

        private static int WaitTypeSlot(string type)
        {
            type ??= string.Empty;
            if (!WaitTypeSlots.TryGetValue(type, out int slot))
            {
                slot = WaitTypeSlots.Count;
                WaitTypeSlots[type] = slot;
                if (slot >= _waitTypes.Length)
                {
                    int n = _waitTypes.Length * 2;
                    Array.Resize(ref _waitTypes, n);
                    Array.Resize(ref _waitSpace, n);
                    Array.Resize(ref _waitCanStore, n);
                    Array.Resize(ref _waitSpaceEpoch, n);
                }
                _waitTypes[slot] = type;
            }
            return slot;
        }

        /// <summary>判“仍要等空间”之后记下判定输入（地面物在、种类、数量、是否不占仓库）。</summary>
        private static void NoteReturnWait(CampaignState state, WorkOrderRecord order)
        {
            GroundItemRecord item = HomeValleyCargo.FindGroundItem(state, order.SourceId);
            if (item == null)
            {
                ForgetReturnWait(order);
                return;
            }
            order.WaitGround = state.GroundItems;
            order.WaitItem = item;
            order.WaitType = item.ResourceType;
            order.WaitSalvage = item.SalvageInstanceId;
            order.WaitTags = Economy.FieldLootService.StateOf(state)?.GroundTags;
            order.WaitSource = order.SourceId;
            order.WaitAmount = item.Amount;
            order.WaitTypeSlot = WaitTypeSlot(item.ResourceType);
            order.WaitNoStorage = Economy.FieldLootService.NeedsNoStorage(state, item.SalvageInstanceId);
        }

        /// <summary>这张等空间的返还单判定输入都没变、结论仍是“等”：true（跳过，不重查）。任何一项变了返回 false，走原来的逐项判定。</summary>
        private static bool ReturnWaitStill(CampaignState state, WorkOrderRecord order)
        {
            if (order.WaitGround == null)
            {
                return false;
            }
            GroundItemRecord item = order.WaitItem;
            if (ReturnWaitFastOffForTests || !ReferenceEquals(order.WaitGround, state.GroundItems) || order.State != WorkOrderState.Waiting
                || order.Kind != WorkOrderKind.Haul || order.AssignedMachineLogicId != 0 || !ReferenceEquals(order.WaitSource, order.SourceId)
                || order.FailureReason != HomeValleyConstruction.ReturnWaitReason
                || !ReferenceEquals(order.WaitTags, Economy.FieldLootService.StateOf(state)?.GroundTags)
                || item.Amount != order.WaitAmount || !ReferenceEquals(item.ResourceType, order.WaitType) || !ReferenceEquals(item.SalvageInstanceId, order.WaitSalvage)
                || !string.Equals(item.GroundItemId, order.SourceId, StringComparison.Ordinal))
            {
                ForgetReturnWait(order); // 离开等待 / 输入变了：放掉对旧数组与记录的引用，原判定仍要等时会重新记
                return false;
            }
            int slot = order.WaitTypeSlot;
            if (_waitSpaceEpoch[slot] != _spaceEpoch)
            {
                string type = _waitTypes[slot];
                _waitCanStore[slot] = HomeValleyCargo.CanStore(type);
                _waitSpace[slot] = HomeValleyCargo.GetAvailableSpace(state, type);
                _waitSpaceEpoch[slot] = _spaceEpoch;
            }
            bool hasSpace = _waitCanStore[slot] && (_waitSpace[slot] >= order.WaitAmount || order.WaitNoStorage);
            if (hasSpace)
            {
                ForgetReturnWait(order);
                return false; // 有空间了：走原判定（转待分配）
            }
            ReturnWaitFastHits++;
            return true;
        }

        private static void ForgetReturnWait(WorkOrderRecord order)
        {
            order.WaitGround = null;
            order.WaitItem = null;
            order.WaitTags = null;
            order.WaitSource = null;
            order.WaitType = null;
            order.WaitSalvage = null;
        }

        // ── ER3-WRK-02：确定性自动分配 ───────────────────────────────────────────

        /// <summary>脏事件标记——不落盘（进程重启后最坏情况是多等一次 0.5 秒窗口，不是正确性问题，
        /// 同 <see cref="PathWatch"/> 一类瞬态记忆的既定处理方式）。订单完成/取消/死亡/回 Ready 时
        /// 由本类各终止路径自行标记；玩家改动机器工作偏好由调用方（UI）在写入
        /// <see cref="MachineRegistry.TrySetWorkPriority"/> 成功后调用本方法。</summary>
        private static bool _assignDirty = true;
        private static readonly List<Vector2> ReadyPositions = new List<Vector2>(16);
        private static float _assignTimer;
        private const float AssignIntervalSeconds = 0.5f;

        public static void MarkAssignmentDirty()
        {
            _assignDirty = true;
            _fetchDirty = true;
        }

        // ── FG0-ARCH-06：工作地点无法到达 ─────────────────────────────────────────────

        /// <summary>“无法到达”的失败原因码：unreachable:<NavFailReason 数值>。</summary>
        public const string UnreachablePrefix = "unreachable:";

        /// <summary>赶路持续没有进展（路径受阻）的原因码（与 TickReserved 写入的字面值一致）。</summary>
        public const string PathBlockedReason = "path-blocked";

        public static bool IsUnreachableReason(string reason) => reason != null && reason.StartsWith(UnreachablePrefix, StringComparison.Ordinal);

        public static BinGames.Sim.Nav.NavFailReason ParseUnreachable(string reason)
        {
            if (IsUnreachableReason(reason) && int.TryParse(reason.Substring(UnreachablePrefix.Length), out int v))
            {
                return (BinGames.Sim.Nav.NavFailReason)v;
            }
            return BinGames.Sim.Nav.NavFailReason.Unreachable;
        }

        /// <summary>
        /// 内核报告机器的工作赶路寻路失败（FG0-ARCH-06：“寻路失败时给出明确原因，不让单位原地发呆”）：
        /// 赶路阶段的工单转为等待（原因 unreachable:*，30 秒后与“路径受阻”同一套重试），机器立即空出来；搬运送货那一腿保持在办、30 秒后重发送货赶路。
        /// 每张工单第一次无法到达时发一条可定位的“无法到达”通知（带原因与解决办法），之后的重试不再刷屏。
        /// </summary>
        public static void OnWorkUnreachable(CampaignState state, int logicId, BinGames.Sim.Nav.NavFailReason reason, Vector2 at)
        {
            if (state == null)
            {
                return;
            }
            WorkOrderRecord order = FindActiveOrderForMachine(state, logicId);
            if (order == null)
            {
                // 没有工单的直接移动命令（右键地面）：命令已结束，也要告诉玩家为什么没动（<paramref name="at"/> = 目标点）。
                // FG4-ECO-07 审查修复（P1，FGR-ECO-041）：通知里写机器名字（MachineNaming 唯一数据源），不再写内部 LogicId。
                string text = GameLogic.Localization.GameText.Format("nav.squad.unreachable", MachineNaming.Short(logicId),
                    Nav.NavService.FailText(reason, Nav.NavService.CellOf(at.x, at.y)));
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Denied, text);
                GameLogic.Notifications.NotificationCenter.Post("unreachable", text, new Vector3(at.x, 0f, at.y));
                return;
            }
            string code = UnreachablePrefix + ((int)reason).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Vector2 target = ResolveWorkPosition(state, order);
            if (order.State == WorkOrderState.Reserved && IsRuleSelfKind(order.Kind))
            {
                // FG4-ECO-07 审查修复（P1）：送修 / 驻防只属于这台机器，进不了待分配池（没有底盘能“接”这两类单）——转为等待会变成永远在办的孤儿单，
                // 名册岗位维持器还会每次评估补派一张。与“路径卡住”同一做法：判失败（原因 = 无法到达），机器空出来。
                // 名册驻防据此暂停（MachineRoster.GarrisonBlocked，详情页写原因）；规则的持有按“仍在执行”保留、不再补派（StandingRuleService.Status）。
                PathWatch.Remove(order.WorkOrderId);
                WaitingWatch.Remove(order.WorkOrderId);
                order.State = WorkOrderState.Failed;
                order.FailureReason = code;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
            }
            else if (order.State == WorkOrderState.Reserved)
            {
                PathWatch.Remove(order.WorkOrderId);
                ReleaseBuildMachine(state, order, dropOnly: false); // FG3-LOG-02：去不了现场，货舱里的材料退回仓库。
                if (order.Kind == WorkOrderKind.Build && HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0)
                {
                    order.Leg = 1;
                }
                order.State = WorkOrderState.Waiting;
                order.FailureReason = code;
                order.AssignedMachineLogicId = 0;
                WaitingWatch[order.WorkOrderId] = 0f;
            }
            else if (order.State == WorkOrderState.InProgress && order.Kind == WorkOrderKind.Haul)
            {
                order.FailureReason = code;
                WaitingWatch[order.WorkOrderId] = 0f;
            }
            else
            {
                return;
            }
            if (!order.UnreachableNotified)
            {
                string reasonText = Nav.NavService.FailText(reason, Nav.NavService.CellOf(target.x, target.y));
                if (order.State == WorkOrderState.Failed)
                {
                    NotifySelfTripFailed(state, order, logicId, reasonText, target);
                }
                else
                {
                    order.UnreachableNotified = true;
                    string detail = GameLogic.Localization.GameText.Format("nav.work.unreachable", Feedback.FeedbackCues.MachineLabel(logicId),
                        DescribeTarget(state, order), reasonText, GameLogic.Localization.GameText.Get("nav.fail.fix"));
                    GameLogic.Notifications.NotificationCenter.Post("unreachable", detail, new Vector3(target.x, 0f, target.y));
                }
            }
            UnityEngine.Debug.Log(order.State == WorkOrderState.Failed
                ? $"[HomeValleyWorkOrders] 工单 {order.WorkOrderId} 无法到达（{reason}），送修 / 驻防这一趟结束（不自动重试）。"
                : $"[HomeValleyWorkOrders] 工单 {order.WorkOrderId} 无法到达（{reason}），转为等待，30 秒后重试。");
        }

        /// <summary>
        /// 送修 / 驻防这一趟到不了而判失败（寻路无法到达，或赶路看门狗判定路径持续受阻）：每张单只发一次可定位通知
        /// “{机器} 去不了 {目标}：{原因}。{解决办法}。{怎么恢复}”（标记随存档保留），名册驻防写明怎么恢复，其余写“这一趟已取消，不会自动重试”。
        /// </summary>
        private static void NotifySelfTripFailed(CampaignState state, WorkOrderRecord order, int logicId, string reasonText, Vector2 target)
        {
            if (order == null || order.UnreachableNotified)
            {
                return;
            }
            order.UnreachableNotified = true;
            if (MachineRegistry.TryGetRecord(logicId, out MachineRecord patroller) && MachineRoster.IsPatrolLeg(patroller, order))
            {
                return; // FG6-DEF-06 审查修复（P1）：巡逻腿到不了 = 跳过这一点，由岗位维持器发巡逻专用的一条（每个点只发一次），不附驻防的恢复提示
            }
            string hint = order.Kind == WorkOrderKind.Garrison && order.IssuerId == RosterIssuer
                ? GameLogic.Localization.GameText.Get("roster.garrison.resume_hint")
                : GameLogic.Localization.GameText.Get("nav.work.self_cancelled");
            string detail = GameLogic.Localization.GameText.Format("nav.work.unreachable_self", Feedback.FeedbackCues.MachineLabel(logicId),
                DescribeTarget(state, order), reasonText, GameLogic.Localization.GameText.Get("nav.fail.fix"), hint);
            GameLogic.Notifications.NotificationCenter.Post("unreachable", detail, new Vector3(target.x, 0f, target.y));
        }

        /// <summary>工单目标的显示名（建筑名；其它按目标 ID）。</summary>
        public static string DescribeTarget(CampaignState state, WorkOrderRecord order)
        {
            if (Emergence.SitePersistService.IsClearTarget(order.TargetId))
            {
                return Emergence.SitePersistService.DescribeTarget(order.TargetId); // EMG2-PERSIST-01：不露内部 ID
            }
            if (HomeValleyConstruction.IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord plan = HomeValleyConstruction.FindPlan(state, order.TargetId);
                int built = HomeValleyConstruction.BuiltCells(plan);
                int total = built + HomeValleyConstruction.UnbuiltCells(plan);
                return GameLogic.Localization.GameText.Format("build.queue.belt_name",
                    HomeValleyConstruction.PieceName(plan), total.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    built.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            BuildingRecord b = state?.BuildingRecords?.FirstOrDefault(x => x.BuildingId == order.TargetId);
            if (b != null)
            {
                // FG3-LOG-01：搬迁目标虚影的施工单写明是搬迁（“维修台（搬迁）”），不与新建混淆。FG3-LOG-07：升级写“电塔 T1 → 电塔 T2”。
                if (Grid.HomeGridService.IsUpgradeGhost(b))
                {
                    BuildingRecord from = state.BuildingRecords.FirstOrDefault(x => x.BuildingId == b.RelocateFromId);
                    if (b.Tier > 0)
                    {
                        // FG4-ECO-05：等级升级写“仓库 T1 → 仓库 T2”。
                        return GameLogic.Localization.GameText.Format("plan.upgrade.order",
                            Economy.BuildingOps.TierName(b.BuildingTypeId, from != null ? Economy.BuildingOps.TierOf(from) : b.Tier - 1),
                            Economy.BuildingOps.TierName(b.BuildingTypeId, b.Tier));
                    }
                    return GameLogic.Localization.GameText.Format("plan.upgrade.order", Grid.HomeGridService.DisplayName(from?.BuildingTypeId ?? b.BuildingTypeId),
                        Grid.HomeGridService.DisplayName(b.BuildingTypeId));
                }
                return !string.IsNullOrEmpty(b.RelocateFromId)
                    ? GameLogic.Localization.GameText.Format("ui.build.relocate_order", Economy.BuildingOps.NameOf(b))
                    : Economy.BuildingOps.NameOf(b); // FG4-ECO-05：施工 / 维修队列显示玩家起的名字
            }
            if (order.Kind == WorkOrderKind.Recharge || order.Kind == WorkOrderKind.Haul || order.Kind == WorkOrderKind.Garrison)
            {
                return Grid.HomeGridService.DisplayName(HomeValleyLayout.BuildingTypeCore);
            }
            return order.TargetId ?? string.Empty;
        }

        // ── FG4-ECO-06：常驻规则派出的三类工单（补给 / 送修 / 驻防）────────────────────────────────

        /// <summary>规则派的工单的发起方。</summary>
        public const string RuleIssuer = "rule";

        /// <summary>“玩家正在用这台机器”（直控 / 正在执行玩家命令）的判定——家园控制器每次 <see cref="Tick"/> 交进来；没有家园时为 null。</summary>
        public static Func<int, bool> TakenByPlayer { get; private set; }

        /// <summary>只属于某一台机器、不进待分配池的规则工单（送修 / 驻防）。</summary>
        public static bool IsRuleSelfKind(WorkOrderKind kind) => kind == WorkOrderKind.MachineRepair || kind == WorkOrderKind.Garrison;

        /// <summary>
        /// 阈值补给：从家园库存预留 <paramref name="amount"/> 件 <paramref name="itemId"/>（与维修件同一做法：开单即预留，取消 / 失败全额退回），
        /// 开一张待分配的补给单——有空、搬运优先级大于 0 的机器去送，到了以后 rules.supply.unload_seconds 秒放进建筑的输入缓存（放不下的退回仓库）。
        /// </summary>
        public static WorkOrderOpResult TryCreateDeliverPool(CampaignState state, string workOrderId, string targetBuildingId, string itemId, int amount, float seconds, int ruleSerial)
        {
            if (state == null || HomeValleyConstruction.FindBuildingFast(state, targetBuildingId) == null)
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            if (amount <= 0 || !Economy.ItemCatalog.TryGet(itemId, out Economy.ItemDef item) || Economy.HomeInventory.Stock(state, item) < amount)
            {
                return WorkOrderOpResult.Fail("insufficient-items");
            }
            if (Economy.HomeInventory.RemoveUpTo(state, item, amount) != amount)
            {
                return WorkOrderOpResult.Fail("insufficient-items");
            }
            workOrderId = FreshOrderId(state, workOrderId); // 调用方以返回的 ID 为准（FG4-ECO-07 审查 P0：ID 唯一）
            WorkOrderRecord order = NewOrder(state, workOrderId, WorkOrderKind.Deliver, targetBuildingId, 0, resourceTransactionId: null, duration: Mathf.Max(0.1f, seconds));
            order.IssuerId = RuleIssuer;
            order.State = WorkOrderState.Ready;
            order.ReservedItemId = itemId;
            order.ReservedItemAmount = amount;
            order.RuleSerial = ruleSerial;
            Append(state, order);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>机器维修：这台机器自己去 <paramref name="bayId"/> 修理（指派给它、下一次 Tick 发起移动）。它手上原来的工单交还待分配池。</summary>
        public static WorkOrderOpResult TryCreateMachineRepair(CampaignState state, string workOrderId, int machineLogicId, string bayId, int ruleSerial,
            string issuer = RuleIssuer) =>
            CreateSelfOrder(state, workOrderId, WorkOrderKind.MachineRepair, machineLogicId, bayId, ruleSerial, issuer);

        /// <summary>静默夜预案：这台机器去驻防点（建筑 ID；空 = 归还核心）待命，直到规则收工（<see cref="EndRuleOrder"/>）。</summary>
        public static WorkOrderOpResult TryCreateGarrison(CampaignState state, string workOrderId, int machineLogicId, string pointBuildingId, int ruleSerial,
            string issuer = RuleIssuer) =>
            CreateSelfOrder(state, workOrderId, WorkOrderKind.Garrison, machineLogicId,
                string.IsNullOrEmpty(pointBuildingId) ? HomeValleyLayout.RegionId + ":" + HomeValleyLayout.BuildingTypeCore : pointBuildingId, ruleSerial, issuer);

        /// <summary>FG8-OUT-01：前哨劳动在驻点待命挂着的回驻点单（驻防同一种工单，发起方 <see cref="MachineRoster.OutpostIssuer"/>）。</summary>
        public static bool IsOutpostStation(WorkOrderRecord o) => o != null && o.Kind == WorkOrderKind.Garrison && o.IssuerId == MachineRoster.OutpostIssuer;

        /// <summary>FG8-OUT-01：回驻点单因为接了前哨里的活而收工的原因。</summary>
        public const string OutpostWorkReason = "outpost-work";

        /// <summary>FG8-OUT-01：前哨劳动的机器从派工评估领到的活（自检读）。</summary>
        public static int OutpostLaborAssignments { get; private set; }

        /// <summary>每张待派工单所属的前哨站（与 ReadyPositions 平行；没有 = null）。</summary>
        private static readonly List<string> ReadyOutposts = new List<string>(16);

        /// <summary>FG4-ECO-07：名册派的送修 / 驻防单的发起方（工单面板写“由名册送修 / 名册岗位驻防”）。</summary>
        public const string RosterIssuer = "roster";

        /// <summary>FG4-ECO-07：名册岗位驻防单被别的显式命令（规则 / 名册送修）替下时的原因——不是玩家接管：替下它的单子结束后，岗位维持器再派它回驻防点。</summary>
        public const string RoleYieldReason = "role-yield";

        /// <summary>玩家接入 / 下别的命令接管了规则或名册派的单子（名册驻防据此暂停，直到玩家在名册里再设一次）。</summary>
        public const string PlayerTookOverReason = "player-took-over";

        private static WorkOrderOpResult CreateSelfOrder(CampaignState state, string workOrderId, WorkOrderKind kind, int machineLogicId, string targetId, int ruleSerial,
            string issuer)
        {
            if (state == null)
            {
                return WorkOrderOpResult.Fail("no-campaign");
            }
            if (!MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord record) || !record.IsAlive)
            {
                return WorkOrderOpResult.Fail("machine-not-found-or-dead");
            }
            if (record.RegionId != HomeValleyLayout.RegionId)
            {
                return WorkOrderOpResult.Fail("machine-out-of-region");
            }
            if (HomeValleyConstruction.FindBuildingFast(state, targetId) == null && !(kind == WorkOrderKind.Garrison && MachineRoster.TryPatrolSpot(targetId, out _)))
            {
                return WorkOrderOpResult.Fail("building-not-found");
            }
            // FG4-ECO-07 审查修复（P0）：调用方传入的 ID 只是基础 ID（名册按“机器 + 时钟步”拼，暂停中时钟不走会重复）——撞号时追加序号，调用方以返回的 ID 为准。
            workOrderId = FreshOrderId(state, workOrderId);
            WorkOrderRecord current = FindActiveOrderForMachine(state, machineLogicId);
            if (current != null && IsRuleSelfKind(current.Kind) && (current.IssuerId == RosterIssuer || current.IssuerId == MachineRoster.OutpostIssuer))
            {
                // FG4-ECO-07：名册岗位驻防 / 送修被规则或名册新的送修替下——不算玩家接管，替下它的单子结束后岗位维持器再派它回驻防点。
                EndSelfOrder(current, RoleYieldReason);
            }
            else if (current != null && current.Kind == WorkOrderKind.Haul)
            {
                // 审查修复（P1）：搬运单与玩家命令路径（HomeValleyController.YieldWorkOrderForPlayerCommand）一致按取消处理——已拾取的货放回机器脚下的地面、资源事务退回；
                // 交还分配池会让货留在这台机器的货舱里没人负责，之后接别的搬运 / 取料时被覆盖而凭空消失（FGT-ECO-001 物品守恒）。
                // FG4-ECO-07：系统返还物的搬运单还没拾取时交还待分配池、拾取了的放下后重新生成搬运单（见 ReleaseHaulForReassign），不让返还物没人管。
                ReleaseHaulForReassign(state, current, machineLogicId, MachineAt(state, machineLogicId, current));
            }
            else if (current != null)
            {
                YieldToPool(state, machineLogicId); // 规则是玩家显式设下的命令：手上的活交还待分配池（施工材料退回、虚影保留）。
            }
            WorkOrderRecord order = NewOrder(state, workOrderId, kind, targetId, machineLogicId, resourceTransactionId: null, duration: 0f);
            order.IssuerId = string.IsNullOrEmpty(issuer) ? RuleIssuer : issuer;
            order.State = WorkOrderState.Reserved;
            order.RuleSerial = ruleSerial;
            Append(state, order);
            QueueNextLeg(order);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            return WorkOrderOpResult.Ok(workOrderId);
        }

        /// <summary>结束一张只属于某台机器的送修 / 驻防单（取消，写原因），并让机器停下（下一次 Tick 撤掉它的移动命令）。</summary>
        private static void EndSelfOrder(WorkOrderRecord order, string reason)
        {
            int machine = order.AssignedMachineLogicId;
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);
            order.State = WorkOrderState.Cancelled;
            order.FailureReason = reason;
            order.AssignedMachineLogicId = 0;
            if (machine > 0)
            {
                PendingMovementRelease.Add(machine);
            }
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
        }

        /// <summary>机器当前位置（内核实时位置优先，其次存档位置，都没有时用工单目标位置）——放下货物的落点。</summary>
        private static Vector2 MachineAt(CampaignState state, int machineLogicId, WorkOrderRecord order)
        {
            Vector2 at = MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord rec) ? rec.WorldPosition : ResolveWorkPosition(state, order);
            return MachineRegistry.TryGetLivePosition(machineLogicId, out Vector2 live) ? live : at;
        }

        /// <summary>
        /// FG4-ECO-07：让一台机器放下手上的搬运单（改岗位、规则 / 名册派它去送修驻防）。物品守恒，返还物不会没人管：
        /// - 系统返还物的搬运单（IssuerId = "return"，拆除 / 取消 / 被摧毁落地的东西）还没拾取：交还待分配池，地面物原地不动，由别的劳动机去搬；
        /// - 已经拾取（货在货舱）：按取消处理，货放回机器脚下；返还物再为放下的那一份生成搬运单（与 HomeValleyConstruction.DropForHaul 同一入口）；
        /// - 玩家亲自下的搬运：取消（玩家改了这台机器的安排，与玩家换目标的做法一致），拾取了的货放回脚下。
        /// </summary>
        private static void ReleaseHaulForReassign(CampaignState state, WorkOrderRecord order, int machineLogicId, Vector2 at)
        {
            bool carrying = MachineRegistry.TryGetRecord(machineLogicId, out MachineRecord m) && m.Cargo != null && m.Cargo.Length > 0;
            bool systemReturn = order.IssuerId == "return";
            if (systemReturn && !carrying)
            {
                YieldToPool(state, machineLogicId);
                return;
            }
            string orderId = order.WorkOrderId;
            string redropId = order.SourceId + ":redrop:" + orderId; // 与 ReleaseResourcesAndCargo 放下货物时的标识一致
            CancelOrder(state, orderId, at);
            if (systemReturn)
            {
                GroundItemRecord redrop = HomeValleyCargo.FindGroundItemBySalvageId(state, redropId);
                if (redrop != null)
                {
                    TryCreateHaulPool(state, redrop.GroundItemId);
                }
            }
        }

        /// <summary>
        /// FG4-ECO-07（FGR-ECO-040，FGR-BASE-020）：玩家在名册里改了岗位——让出这台机器手上和新岗位不符的工单，并让它停下：
        /// - 劳动工作单（新岗位不是劳动时）：补给 / 施工 / 维修 / 拆解单交还待分配池（补给单的预留物品留在单上、施工材料退回、虚影保留），由别的劳动机接着做——
        ///   不能取消：补给单背后是常驻规则的持有，取消会被规则记成“玩家改动过”而对那座建筑停供（审查 P1）；搬运单见 <see cref="ReleaseHaulForReassign"/>；
        ///   充电单只属于这台机器自己，取消；
        /// - 名册开的驻防单（新岗位不是驻防时）：取消（原因“改岗位”）；
        /// - 名册开的送修单：改选任何别的岗位都取消（玩家在名册里改主意了）；规则开的送修 / 驻防单：只有新岗位是“闲置”时取消（闲置什么都不做），其余岗位让它做完。
        /// 返回是否让出了工单。O(工单数)，只在玩家操作时调用。
        /// </summary>
        public static bool ReleaseForRoleChange(CampaignState state, int machineLogicId, MachineRole newRole)
        {
            WorkOrderRecord current = state == null ? null : FindActiveOrderForMachine(state, machineLogicId);
            if (current == null)
            {
                return false;
            }
            Vector2 at = MachineAt(state, machineLogicId, current);
            if (IsRuleSelfKind(current.Kind))
            {
                bool rosterGarrison = current.Kind == WorkOrderKind.Garrison && current.IssuerId == RosterIssuer;
                bool rosterRepair = current.Kind == WorkOrderKind.MachineRepair && current.IssuerId == RosterIssuer;
                // FG8-OUT-01：前哨劳动的回驻点单只属于这个岗位 / 这个前哨站——改任何岗位、换前哨站都结束它。
                bool outpostStation = current.Kind == WorkOrderKind.Garrison && current.IssuerId == MachineRoster.OutpostIssuer;
                // 名册送修 = 玩家在名册里选的“维修中”：玩家在名册里改选别的岗位就是不修了（取消）；规则派的送修只在改为闲置时取消。
                if (newRole == MachineRole.Idle || rosterRepair || outpostStation || (rosterGarrison && newRole != MachineRole.Garrison))
                {
                    EndSelfOrder(current, "role-changed");
                    return true;
                }
                return false;
            }
            if (newRole == MachineRole.Labor)
            {
                return false;
            }
            if (current.Kind == WorkOrderKind.Haul)
            {
                ReleaseHaulForReassign(state, current, machineLogicId, at);
            }
            else if (current.Kind == WorkOrderKind.Recharge)
            {
                CancelOrder(state, current.WorkOrderId, at); // 充电单只属于这台机器（目标 recharge:编号），交给别的机器没有意义。
            }
            else
            {
                YieldToPool(state, machineLogicId);
            }
            PendingMovementRelease.Add(machineLogicId);
            MarkAssignmentDirty();
            return true;
        }

        /// <summary>FG-GAP-100：机器主动报废前清理其手上全部未终结工单——个人单（充电/送修/驻防）直接取消，
        /// 公共劳动单（施工/搬运/维修/拆解/补给）安全退回待分配池并妥善返还/落地货舱物料，避免孤儿工单与丢料。</summary>
        public static void ReleaseForScrap(CampaignState state, int machineLogicId, Vector2 position)
        {
            if (state?.WorkOrders == null || machineLogicId <= 0)
            {
                return;
            }
            foreach (WorkOrderRecord order in state.WorkOrders)
            {
                if (order == null || order.AssignedMachineLogicId != machineLogicId || IsTerminal(order.State))
                {
                    continue;
                }
                if (IsRuleSelfKind(order.Kind))
                {
                    EndSelfOrder(order, "machine-scrapped");
                }
                else if (order.Kind == WorkOrderKind.Recharge)
                {
                    CancelOrder(state, order.WorkOrderId, position);
                }
                else if (order.Kind == WorkOrderKind.Haul)
                {
                    ReleaseHaulForReassign(state, order, machineLogicId, position);
                }
                else
                {
                    PathWatch.Remove(order.WorkOrderId);
                    WaitingWatch.Remove(order.WorkOrderId);
                    ReleaseBuildMachine(state, order, dropOnly: false);
                    if (order.Kind == WorkOrderKind.Build && HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 && order.State != WorkOrderState.InProgress)
                    {
                        order.Leg = 1;
                    }
                    order.State = WorkOrderState.Ready;
                    order.AssignedMachineLogicId = 0;
                }
            }
            PendingMovementRelease.Add(machineLogicId);
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
        }

        /// <summary>规则收工 / 撤回：驻防 = 完成（机器回到闲置）；送修 / 补给 = 取消（补给预留的物品全额退回）。已经结束的不动。</summary>
        public static void EndRuleOrder(CampaignState state, string workOrderId)
        {
            WorkOrderRecord order = Find(state, workOrderId);
            if (order == null || IsTerminal(order.State))
            {
                return;
            }
            if (order.Kind == WorkOrderKind.Garrison)
            {
                int machine = order.AssignedMachineLogicId;
                PathWatch.Remove(order.WorkOrderId);
                WaitingWatch.Remove(order.WorkOrderId);
                order.State = WorkOrderState.Completed;
                order.AssignedMachineLogicId = 0;
                if (machine > 0)
                {
                    PendingMovementRelease.Add(machine);
                }
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
                return;
            }
            Vector2 at = MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord m) ? m.WorldPosition : ResolveWorkPosition(state, order);
            int assigned = order.AssignedMachineLogicId;
            CancelOrder(state, workOrderId, at);
            if (assigned > 0)
            {
                PendingMovementRelease.Add(assigned);
            }
        }

        /// <summary>机器维修进行中：维修台运转且通电时按 rules.repair_bay.heal_fraction_per_second 回耐久（写机器记录、同步战斗内核镜像）；修满完工。
        /// 维修台没电：暂停（原因写在单子上）；维修台没了：失败（规则下一次检查另找维修台）。</summary>
        private static void TickMachineRepair(CampaignState state, WorkOrderRecord order, float dt)
        {
            BuildingRecord bay = HomeValleyConstruction.FindBuildingFast(state, order.TargetId);
            if (bay == null || bay.ConstructionState != BuildingConstructionState.Operational)
            {
                order.State = WorkOrderState.Failed;
                order.FailureReason = "target-destroyed";
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                return;
            }
            if (bay.PowerState != BuildingPowerState.Powered && bay.PowerState != BuildingPowerState.NotApplicable)
            {
                order.FailureReason = "no-power";
                return;
            }
            order.FailureReason = null;
            if (!MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord rec) || !rec.IsAlive || rec.MaxHealth <= 0f)
            {
                return; // 阵亡由 HandleMachineDeath 统一处理。
            }
            float rate = Mathf.Max(0.0001f, Economy.StandingRuleService.HealFractionPerSecond);
            rec.Health = Mathf.Min(rec.MaxHealth, rec.Health + rec.MaxHealth * rate * dt);
            order.Duration = rec.MaxHealth;
            order.Progress = rec.Health;
            Combat.CombatSites.Get(HomeValleyLayout.RegionId)?.SyncMachineHealth(rec);
            if (rec.Health >= rec.MaxHealth - 0.0001f)
            {
                rec.Health = rec.MaxHealth;
                Combat.CombatSites.Get(HomeValleyLayout.RegionId)?.SyncMachineHealth(rec);
                order.State = WorkOrderState.Completed;
                int machine = order.AssignedMachineLogicId;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
                Economy.StandingRuleService.OnMachineRepaired(state, order, machine);
            }
        }

        /// <summary>补给送到：物品放进目标建筑的输入缓存（生产建筑；放不下 / 不是生产建筑的退回仓库），单子完成。目标没了：全额退回。</summary>
        private static void CompleteDeliver(CampaignState state, WorkOrderRecord order)
        {
            BuildingRecord target = HomeValleyConstruction.FindBuildingFast(state, order.TargetId);
            int machine = order.AssignedMachineLogicId;
            if (target == null || target.ConstructionState == BuildingConstructionState.Damaged)
            {
                RefundReservedItems(state, order, ResolveWorkPosition(state, order));
                order.State = WorkOrderState.Failed;
                order.FailureReason = "target-destroyed";
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                return;
            }
            int put = Economy.StandingRuleService.DepositSupply(state, target, order.ReservedItemId, order.ReservedItemAmount, order.WorkOrderId);
            int amount = order.ReservedItemAmount;
            order.ReservedItemAmount = 0;
            order.State = WorkOrderState.Completed;
            order.AssignedMachineLogicId = 0;
            if (machine > 0)
            {
                MachineRegistry.RecordJobCompleted(machine);
            }
            MarkAssignmentDirty();
            HomeValleyConstruction.Touch();
            Economy.StandingRuleService.OnDeliverCompleted(state, order, put, amount);
        }

        /// <summary>FG0-ARCH-01：接到一个战役（新建 / 读档 / 回滚）时清空本类的瞬态记忆（分配计时、赶路与等待看门狗）。
        /// 不清的话，上一次载入残留的计时会让同一存档读两次跑出不同结果（观察 / 不观察对照自检会发现）。</summary>
        public static void ResetSessionState()
        {
            _assignDirty = true;
            _assignTimer = 0f;
            _fetchDirty = true;
            _fetchTimer = 0f;
            _fetchLastStock = int.MinValue;
            FetchCandidates.Clear();
            PathWatch.Clear();
            WaitingWatch.Clear();
            PendingMovementRelease.Clear();
            PendingLeg.Clear();
            WaitingNotified.Clear();
            HomeValleyConstruction.ResetSessionState();
            Grid.PlanHistory.ResetSession(); // FG3-LOG-07：撤销栈在存档里；这里只清“正在记录的一步”这类瞬态
        }

        /// <summary>ERD-WRK-002："空闲机器每 0.5 秒或收到脏事件时评估一次"——本方法就是那次评估，
        /// 不在每帧都跑，满足 AC-PER-003/006 对 64 机/200 单场景"无热更每帧全量扫描"的要求。</summary>
        private static void TickAssignment(CampaignState state, float dt, Func<int, Vector2?> getMachinePosition,
            Func<int, bool> isDirectControlled, Action<WorkOrderRecord> beginAssignedMovement)
        {
            bool assignDue;
            if (!string.IsNullOrEmpty(WorldSim.WorldSimulation.CurrentSiteId) && GameLogic.Core.GameClock.StepHz > 0)
            {
                long everyTicks = Math.Max(1L, GameLogic.Core.GameClock.TicksFor(AssignIntervalSeconds));
                assignDue = _assignDirty || (GameLogic.Core.GameClock.Ticks % everyTicks == 0);
            }
            else
            {
                _assignTimer += dt;
                assignDue = _assignDirty || _assignTimer >= AssignIntervalSeconds;
            }
            if (!assignDue)
            {
                return;
            }
            _assignTimer = 0f;
            _assignDirty = false;
            HoldRuleRebuildsOnFire(state); // DEBT-EMGREXIT-06：派工之前先把那里起火的自动重建单挂起 / 火灭的放回池

            // FG4-ECO-07：岗位维持（驻防岗的机器没有在办工单时派回驻防点）与已结束工单的清理（DEBT-FG3LOG02-09），都在这次评估里做，不每帧跑。
            MachineRoster.KeepRoles(state, isDirectControlled);
            PruneHistory(state);

            if (beginAssignedMovement == null || state.WorkOrders == null || state.WorkOrders.Length == 0)
            {
                return;
            }

            List<WorkOrderRecord> readyOrders = null;
            foreach (WorkOrderRecord order in state.WorkOrders)
            {
                if (order.State == WorkOrderState.Ready)
                {
                    (readyOrders ??= new List<WorkOrderRecord>()).Add(order);
                }
            }
            if (readyOrders == null)
            {
                return;
            }

            // 候选机器：存活、在归还谷地区域内、不在厂内、不在直控、当前没有在办订单——
            // 按 LogicId 升序排序，不依赖 MachineRegistry.AllRecords（Dictionary.Values）的枚举顺序。
            List<MachineRecord> idleMachines = null;
            foreach (MachineRecord machine in MachineRegistry.AllRecords)
            {
                if (machine.RegionId != HomeValleyLayout.RegionId || !machine.IsAlive || machine.IsInFactory)
                {
                    continue;
                }
                // FG4-ECO-07（FGR-ECO-040 / FGR-BASE-020）：只有“劳动”岗的机器接工作单；驻防 / 远征预备 / 闲置……一律不接（玩家直接下的命令不受影响）。
                // FG8-OUT-01：“前哨劳动”岗也接，但只接自己前哨站里的活（下面按工作地点筛）；在驻点待命挂着的回驻点单可以让出。
                bool outpostLabor = !MachineRoster.TakesLabor(machine) && MachineRoster.TakesOutpostLabor(state, machine);
                if (!MachineRoster.TakesLabor(machine) && !outpostLabor)
                {
                    continue;
                }
                if (isDirectControlled != null && isDirectControlled(machine.LogicId))
                {
                    continue;
                }
                WorkOrderRecord holding = FindActiveOrderForMachine(state, machine.LogicId);
                if (holding != null && !(outpostLabor && IsOutpostStation(holding)))
                {
                    continue;
                }
                // FG1-SIG-07（FGR-SIG-053）：覆盖外的机器收不到家园派工（远程命令）；回到覆盖后覆盖服务标脏，下一轮自动恢复。读内核标志，O(1)。
                if (Signal.SignalCoverageService.IsMachineOutOfCoverage(machine.LogicId))
                {
                    continue;
                }
                // FG15-BAL-01（FG-GAP-233 改写）：熔穿中的机器每隔几秒在脚下漏熔融金属（物质不认敌我），派去施工会把现场漏成会烧蚀设施的危险格、冷下来的熔渣还挡住施工
                // （FgRepairDroneSelfCheck D5h2）。退出熔穿前不接自动派工（下一轮评估自动恢复）；玩家直接下的命令不受影响。读内核相态位，O(1)。
                if (InMeltdown(machine.LogicId))
                {
                    continue;
                }
                (idleMachines ??= new List<MachineRecord>()).Add(machine);
            }
            if (idleMachines == null)
            {
                return;
            }
            idleMachines.Sort((a, b) => a.LogicId.CompareTo(b.LogicId));

            // FG3-LOG-09：工作地点与机器无关，每张待派工单每轮只解析一次（改前每台空闲机器 × 每张工单各解析一次）。
            ReadyPositions.Clear();
            ReadyOutposts.Clear();
            bool anyOutpostLabor = false;
            foreach (MachineRecord m in idleMachines)
            {
                anyOutpostLabor |= m.Role == MachineRole.OutpostLabor;
            }
            foreach (WorkOrderRecord order in readyOrders)
            {
                Vector2 wp = ResolveWorkPosition(state, order);
                ReadyPositions.Add(wp);
                // FG8-OUT-01：工单属于哪个前哨站（施工按现场、不按取料腿的仓库；其余按工作地点）。只有有前哨劳动的机器在候选里才算，O(1) 一张。
                ReadyOutposts.Add(anyOutpostLabor ? WorldSim.OwnOutpostService.OutpostIdAt(state, order.Kind == WorkOrderKind.Build ? HomeValleyConstruction.SitePosition(state, order) : wp) : null);
            }

            foreach (MachineRecord machine in idleMachines)
            {
                WorkOrderRecord best = null;
                int bestCategoryPriority = 0;
                float bestDistance = 0f;
                Vector2 fromPos = getMachinePosition?.Invoke(machine.LogicId) ?? machine.WorldPosition;

                for (int oi = 0; oi < readyOrders.Count; oi++)
                {
                    WorkOrderRecord order = readyOrders[oi];
                    if (order.AssignedMachineLogicId != 0)
                    {
                        continue; // 本轮已被排在前面（LogicId 更小）的机器领走。
                    }
                    if (!IsCapable(machine.ChassisId, order.Kind))
                    {
                        continue;
                    }
                    if (order.Kind == WorkOrderKind.Haul && order.IssuerId == "return" && !ReturnHaulHasSpace(state, order))
                    {
                        continue; // FG3-LOG-02：返还物搬运单在仓库放不下时不派机器（本步新生成、还没被转为等待的也在这里拦住）。
                    }
                    int categoryPriority = machine.WorkPriorities?.Get(order.Kind) ?? 0;
                    if (categoryPriority <= 0)
                    {
                        continue; // 0＝该机器对这一类工作永久禁用（不影响玩家直接点选下令）。
                    }
                    if (machine.Role == MachineRole.OutpostLabor && !MachineRoster.TakesLabor(machine) && ReadyOutposts[oi] != machine.OutpostId)
                    {
                        continue; // FG8-OUT-01：前哨劳动只接自己前哨站里的活（家园与别的前哨站的活留给劳动岗 / 那里的前哨劳动）。
                    }

                    float distance = Vector2.Distance(fromPos, ReadyPositions[oi]);
                    if (best == null || IsBetterCandidate(categoryPriority, order, distance, bestCategoryPriority, best, bestDistance))
                    {
                        best = order;
                        bestCategoryPriority = categoryPriority;
                        bestDistance = distance;
                    }
                }

                if (best == null)
                {
                    continue;
                }

                WorkOrderRecord station = FindActiveOrderForMachine(state, machine.LogicId);
                if (station != null && IsOutpostStation(station))
                {
                    EndSelfOrder(station, OutpostWorkReason); // FG8-OUT-01：在驻点待命的前哨劳动接活——回驻点单收工，干完活维持器再派回驻点。
                }
                WorkOrderOpResult assigned = ReassignExisting(state, best, machine.LogicId);
                if (assigned.Success)
                {
                    if (machine.Role == MachineRole.OutpostLabor)
                    {
                        machine.RoleOrderId = null; // 接了前哨里的活 = 回驻点的“玩家接管 / 受阻”暂停解除
                        OutpostLaborAssignments++;
                    }
                    beginAssignedMovement(best);
                }
            }
        }

        /// <summary>
        /// FG4-ECO-07（承接 DEBT-FG3LOG02-09）：已结束的工单（完成 / 取消 / 失败）超过 work.history_keep 张（再多留 32 张缓冲，避免每次评估都动数组）时，
        /// 按数组顺序清掉最早的那些，直到剩 work.history_keep 张。还被引用的不清：常驻规则的持有（持有记着它派出的单子，靠它的结局判断“玩家改动过”）、
        /// 机器记录（当前工单、名册岗位单）。在办的工单一张不动、相对顺序不变（派工平局按数组顺序，见 <see cref="IsBetterCandidate"/>）。
        /// 只在派工评估时跑（每 0.5 秒或有脏标记），O(工单数)；全部输入是存档字段，观察 / 不观察、存读档结果一致。
        /// </summary>
        public static int PruneHistory(CampaignState state)
        {
            WorkOrderRecord[] orders = state?.WorkOrders;
            if (orders == null)
            {
                return 0;
            }
            int keep = Math.Max(20, Grid.GridContent.TryGetTuning("work.history_keep", out float k) ? (int)Math.Round(k) : 200);
            int terminal = 0;
            foreach (WorkOrderRecord o in orders)
            {
                if (o != null && IsTerminal(o.State))
                {
                    terminal++;
                }
            }
            PruneLedger(state, orders);
            if (terminal <= keep + 32)
            {
                return 0;
            }
            PruneProtected.Clear();
            foreach (RuleHoldRecord h in Economy.StandingRuleService.Holds(state))
            {
                if (h != null && !string.IsNullOrEmpty(h.OrderId))
                {
                    PruneProtected.Add(h.OrderId);
                }
            }
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null)
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(m.CurrentWorkOrderId))
                {
                    PruneProtected.Add(m.CurrentWorkOrderId);
                }
                if (!string.IsNullOrEmpty(m.RoleOrderId))
                {
                    PruneProtected.Add(m.RoleOrderId);
                }
            }
            int toRemove = terminal - keep;
            if (toRemove <= 0)
            {
                return 0;
            }
            var kept = new List<WorkOrderRecord>(orders.Length);
            int removed = 0;
            foreach (WorkOrderRecord o in orders)
            {
                if (o != null && removed < toRemove && IsTerminal(o.State) && !PruneProtected.Contains(o.WorkOrderId))
                {
                    removed++;
                    continue;
                }
                kept.Add(o);
            }
            if (removed > 0)
            {
                state.WorkOrders = kept.ToArray();
                PrunedTotal += removed;
                HomeValleyConstruction.Touch();
            }
            return removed;
        }

        private static readonly HashSet<string> PruneProtected = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> LedgerProtected = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>资源事务的同一种清理（ledger.history_keep 条）：在办工单引用的事务不清。</summary>
        private static void PruneLedger(CampaignState state, WorkOrderRecord[] orders)
        {
            int total = state.ResourceTransactions?.Length ?? 0;
            int keep = Math.Max(50, Grid.GridContent.TryGetTuning("ledger.history_keep", out float k) ? (int)Math.Round(k) : 600);
            if (total <= keep + 64)
            {
                return;
            }
            LedgerProtected.Clear();
            foreach (WorkOrderRecord o in orders)
            {
                if (o != null && !IsTerminal(o.State) && !string.IsNullOrEmpty(o.ResourceTransactionId))
                {
                    LedgerProtected.Add(o.ResourceTransactionId);
                }
            }
            PrunedLedgerTotal += CampaignEconomyLedger.PruneHistory(state, keep, LedgerProtected);
        }

        /// <summary>自检读：本进程累计清掉的已结束资源事务数。</summary>
        public static int PrunedLedgerTotal { get; private set; }

        /// <summary>自检读：本进程累计清掉的已结束工单数。</summary>
        public static int PrunedTotal { get; private set; }

        /// <summary>ERD-WRK-002 排序键，从高到低：机器对该类工作的优先级(1～4) → 订单自身 Priority →
        /// createdTick 小者优先 → 估算路径短者优先 → 在工单数组里靠前者优先（最终稳定平局判定：调用方按数组顺序遍历，
        /// 完全平局时返回 false 保留先遇到的那张）。FG3-LOG-02：此前最后按 workOrderId 字典序，而施工单 ID 带随机段，
        /// 同一时刻放下的虚影谁先建每局不同、也和施工队列（同优先级按数组顺序）对不上。数组顺序随存档落盘，
        /// 全部输入都是落盘字段或本帧计算的确定值，不含墙上时间或随机数，保证 AC-WRK-001"同一订单集分配一致"。</summary>
        private static bool IsBetterCandidate(int candidateCategoryPriority, WorkOrderRecord candidate, float candidateDistance,
            int bestCategoryPriority, WorkOrderRecord best, float bestDistance)
        {
            if (candidateCategoryPriority != bestCategoryPriority)
            {
                return candidateCategoryPriority > bestCategoryPriority;
            }
            if (candidate.Priority != best.Priority)
            {
                return candidate.Priority > best.Priority;
            }
            if (candidate.CreatedTick != best.CreatedTick)
            {
                return candidate.CreatedTick < best.CreatedTick;
            }
            if (!Mathf.Approximately(candidateDistance, bestDistance))
            {
                return candidateDistance < bestDistance;
            }
            return false;
        }

        /// <summary>赶路阶段停滞看门狗的瞬态记忆——不落盘，不需要落盘：真实进程重启后最多重新起算
        /// 一次 5 秒窗口，不是正确性问题，只是"停滞计时器归零"，见类注释"死亡/受控没有真实触发源"
        /// 同一段讨论。按 WorkOrderId 建索引；订单离开 Reserved（到达/取消/死亡/PathBlocked 触发）时
        /// 由 <see cref="Tick"/> 顶部统一清理，不会无界增长（上限＝当前赶路中的机器数，个位数）。</summary>
        private static readonly Dictionary<string, (float lastDistance, float stallSeconds, bool alongRoute)> PathWatch =
            new Dictionary<string, (float, float, bool)>(4);

        /// <summary>ERD-WRK-003 第二条看门狗：赶路阶段连续 <see cref="HomeValleyLayout.PathStallSeconds"/>
        /// 秒净位移不推进即判定 PathBlocked。停滞计时存在 <see cref="PathWatch"/>（瞬态），不占用
        /// <see cref="WorkOrderRecord.Progress"/>/<see cref="WorkOrderRecord.Duration"/>——那两个字段在
        /// Reserved 阶段已经承载真实含义（Repair/Build/Salvage 创建时就写入了完工所需的工作时长，
        /// 供稍后 InProgress 阶段直接使用），复用会把这份数据在赶路途中冲掉。</summary>
        private static void TickReserved(CampaignState state, WorkOrderRecord order, float dt,
            Func<int, Vector2?> getMachinePosition, Action<int> releaseMachineMovement, Func<int, float?> remainingPath = null)
        {
            if (getMachinePosition == null || order.AssignedMachineLogicId <= 0)
            {
                return;
            }
            Vector2? pos = getMachinePosition(order.AssignedMachineLogicId);
            if (!pos.HasValue)
            {
                return;
            }

            Vector2 targetPos = ResolveWorkPosition(state, order);
            float distance = Vector2.Distance(pos.Value, targetPos);
            // FG0-ARCH-06：沿寻路路线走时按剩余路线长度判断推进（绕路时直线距离会变大）。
            float? along = remainingPath?.Invoke(order.AssignedMachineLogicId);
            if (along.HasValue)
            {
                distance = along.Value;
            }

            // FG15-SYS-01（DEBT-FG7ENV05-05）：度量换了（等路线时是直线距离，拿到路线后是剩余路线长度，绕路时更长）就重新起算——
            // 否则拿较长的路线长度去比等路线时的直线基线，机器在走也判“路径受阻”，退回等待 30 秒再派，长路程每 35 秒只走 5 秒；读档后看门狗清零又一路走完，存读档前后不一致。
            if (!PathWatch.TryGetValue(order.WorkOrderId, out (float lastDistance, float stallSeconds, bool alongRoute) watch) || watch.alongRoute != along.HasValue)
            {
                PathWatch[order.WorkOrderId] = (distance, 0f, along.HasValue);
                return;
            }

            if (distance < watch.lastDistance - HomeValleyLayout.PathStallEpsilon)
            {
                PathWatch[order.WorkOrderId] = (distance, 0f, along.HasValue);
                return;
            }

            float stallSeconds = watch.stallSeconds + dt;
            if (stallSeconds >= HomeValleyLayout.PathStallSeconds)
            {
                PathWatch.Remove(order.WorkOrderId);
                int releasedMachine = order.AssignedMachineLogicId;
                if (IsRuleSelfKind(order.Kind))
                {
                    order.State = WorkOrderState.Failed;
                    order.FailureReason = PathBlockedReason;
                    order.AssignedMachineLogicId = 0;
                    MarkAssignmentDirty();
                    // FG4-ECO-07 复审修复：与“无法到达”同样处理——名册驻防据此暂停、规则持有按“仍在执行”保留（都不再补派），
                    // 所以这里必须告诉玩家一次（此前路径持续受阻不发任何提示，机器停在半路没有说明）。
                    NotifySelfTripFailed(state, order, releasedMachine, GameLogic.Localization.GameText.Get("roster.garrison.path_blocked"), targetPos);
                    releaseMachineMovement?.Invoke(releasedMachine);
                    return;
                }
                ReleaseBuildMachine(state, order, dropOnly: false); // FG3-LOG-02：运料途中受阻，这一趟的材料退回仓库，重试时重新取。
                if (order.Kind == WorkOrderKind.Build && HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0)
                {
                    order.Leg = 1;
                }
                order.State = WorkOrderState.Waiting;
                order.FailureReason = "path-blocked";
                order.AssignedMachineLogicId = 0;
                // 注意：不碰 Progress/Duration——Repair/Build/Salvage 在 Reserved 阶段就已经写入了真实
                // 工作时长，PathBlocked 只是"赶路没走到"，那份数据要留到真正 InProgress 时使用，
                // 30 秒冷却单独存 WaitingWatch（瞬态，同 PathWatch）。
                WaitingWatch[order.WorkOrderId] = 0f;
                releaseMachineMovement?.Invoke(releasedMachine);
            }
            else
            {
                PathWatch[order.WorkOrderId] = (watch.lastDistance, stallSeconds, watch.alongRoute);
            }
        }

        /// <summary>Waiting/path-blocked 的 30 秒冷却计时——瞬态，理由同 <see cref="PathWatch"/>。</summary>
        private static readonly Dictionary<string, float> WaitingWatch = new Dictionary<string, float>(4);

        /// <summary>目标的世界 XZ 坐标——赶路看门狗（<see cref="TickReserved"/>）与 ER3-WRK-02 分配
        /// 引擎/自动分配后触发移动的调用方（<see cref="HomeValleyController"/>）共用同一份解析，
        /// 保证"看门狗判定的距离"与"实际走过去的目的地"永远一致。</summary>
        public static Vector2 ResolveWorkPosition(CampaignState state, WorkOrderRecord order)
        {
            switch (order.Kind)
            {
                case WorkOrderKind.Repair:
                    BuildingRecord repairTarget = HomeValleyConstruction.FindBuildingFast(state, order.TargetId); // FG3-LOG-09：O(1)，派工每轮每台机器都要算
                    return repairTarget?.Position ?? Vector2.zero;
                case WorkOrderKind.Build:
                    // FG0-ARCH-04：建造位由格网决定（规划中的建筑记录的占地中心）。此前恒返回发电机2 的坑位，
                    // 信标与自由放置的建筑会让机器走错地方。
                    // FG3-LOG-02：取料腿先去离现场最近的仓库（归还核心 / 运转中的仓库）；传送带规划的现场 = 下一格还没建成的格子。
                    Vector2 site = HomeValleyConstruction.SitePosition(state, order);
                    // FG4-ECO-11 审查修复：关键材料（核心保管库物品）的取料点是归还核心，不是最近的仓库。
                    return order.Leg == 1 ? HomeValleyConstruction.FetchPosition(state, order, site) : site;
                case WorkOrderKind.Salvage:
                    if (Emergence.SitePersistService.IsClearTarget(order.TargetId))
                    {
                        return Emergence.SitePersistService.WorkPosition(order.TargetId); // EMG2-PERSIST-01：站到残骸 / 固态斑块旁边
                    }
                    if (Env.HomeExplorationService.IsPoiId(order.TargetId))
                    {
                        return Env.HomeExplorationService.PositionOf(state, order.TargetId); // FG7-ENV-05：遗迹回收走到遗迹点（FG8-GEN-02：缓存 / 终端同理）。
                    }
                    if (order.TargetId == HomeValleyLayout.Wreckage1NodeId)
                    {
                        return HomeValleyLayout.Wreckage1.Position;
                    }
                    if (order.TargetId == HomeValleyLayout.Wreckage2NodeId)
                    {
                        return HomeValleyLayout.Wreckage2.Position;
                    }
                    // FG0-ARCH-04：拆除建筑走到建筑本身（此前落到残骸 2 的位置）。
                    BuildingRecord demolishTarget = HomeValleyConstruction.FindBuildingFast(state, order.TargetId);
                    return demolishTarget?.Position ?? HomeValleyLayout.Wreckage2.Position;
                case WorkOrderKind.Haul:
                    GroundItemRecord item = HomeValleyCargo.FindGroundItem(state, order.SourceId);
                    return item?.Position ?? HomeValleyLayout.Core.Position;
                case WorkOrderKind.Recharge:
                    return HomeValleyLayout.Core.Position;
                case WorkOrderKind.Deliver:
                case WorkOrderKind.MachineRepair:
                case WorkOrderKind.Garrison:
                    // FG4-ECO-06：补给对象 / 维修台 / 驻防点（建筑；驻防点没了按归还核心）。FG15-UX-01：巡逻路线上地图点的地点（格坐标）。
                    if (order.Kind == WorkOrderKind.Garrison && MachineRoster.TryPatrolSpot(order.TargetId, out Vector2 spot))
                    {
                        return spot;
                    }
                    BuildingRecord ruleTarget = HomeValleyConstruction.FindBuildingFast(state, order.TargetId);
                    return ruleTarget?.Position ?? HomeValleyLayout.Core.Position;
                default:
                    return Vector2.zero;
            }
        }

        private static void TickInProgress(CampaignState state, WorkOrderRecord order, float dt, Action<WorkOrderRecord> resumeDelivery = null)
        {
            if (order.Kind == WorkOrderKind.Haul && IsUnreachableReason(order.FailureReason))
            {
                // FG0-ARCH-06：货在货舱、核心无法到达：30 秒后重新下达送货赶路（期间原因显示在工单面板）。
                float waited = (WaitingWatch.TryGetValue(order.WorkOrderId, out float w) ? w : 0f) + dt;
                if (waited >= HomeValleyLayout.PathBlockedRetrySeconds)
                {
                    WaitingWatch.Remove(order.WorkOrderId);
                    order.FailureReason = null;
                    resumeDelivery?.Invoke(order);
                }
                else
                {
                    WaitingWatch[order.WorkOrderId] = waited;
                }
                return;
            }
            switch (order.Kind)
            {
                case WorkOrderKind.Repair:
                case WorkOrderKind.Build:
                case WorkOrderKind.Salvage:
                    TickTimedWork(state, order, dt);
                    break;
                case WorkOrderKind.Recharge:
                    TickRecharge(state, order, dt);
                    break;
                case WorkOrderKind.Deliver:
                    TickTimedWork(state, order, dt);
                    break;
                case WorkOrderKind.MachineRepair:
                    TickMachineRepair(state, order, dt);
                    break;
                case WorkOrderKind.Garrison:
                    break; // FG4-ECO-06：驻防 = 到了就待命，由规则结束时收工（EndRuleOrder）。
                case WorkOrderKind.Haul:
                    break; // Haul 的 InProgress 是"货在货舱、正走向交付点"，由到达回调驱动，Tick 不推进。
            }
        }

        /// <summary>FG15-BAL-01（FG-GAP-244）：返还搬运单因危险挂着（暂停 / 暂缓）。</summary>
        public static bool IsReturnDangerHold(WorkOrderRecord o) =>
            o != null && o.Kind == WorkOrderKind.Haul && o.IssuerId == "return" && o.State == WorkOrderState.Waiting
            && (o.FailureReason == HomeValleyConstruction.ReturnPausedReason || o.FailureReason == HomeValleyConstruction.ReturnDeferReason);

        /// <summary>FG15-BAL-01（FG-GAP-244）：系统返还物现在去搬是否危险——家园突袭进行中，或那堆东西在还在烧蚀的斑块 / 燃烧液洼里（开关入 Luban）。O(行进中队伍数)。</summary>
        public static bool ReturnHaulInDanger(CampaignState state, WorkOrderRecord order)
        {
            if (Grid.GridContent.TryGetTuning("wo.return.defer_raid", out float raid) && raid > 0f && Economy.StandingRuleService.RaidActive(state))
            {
                return true;
            }
            if (Grid.GridContent.TryGetTuning("wo.return.defer_hazard", out float hz) && hz > 0f)
            {
                GroundItemRecord g = HomeValleyCargo.FindGroundItem(state, order.SourceId);
                return g != null && HomeValleySoftlockGuard.InHazard(g.Position);
            }
            return false;
        }

        private static void DeferReturnHaul(WorkOrderRecord order)
        {
            order.State = WorkOrderState.Waiting;
            order.FailureReason = HomeValleyConstruction.ReturnDeferReason;
            order.AssignedMachineLogicId = 0;
        }

        private static void ReopenReturnHaul(CampaignState state, WorkOrderOpResult opened, int deaths)
        {
            WorkOrderRecord o = opened.Success ? Find(state, opened.WorkOrderId) : null;
            if (o == null || o.Kind != WorkOrderKind.Haul || o.State != WorkOrderState.Ready || o.AssignedMachineLogicId != 0)
            {
                return;
            }
            o.ReturnDeaths = Math.Max(o.ReturnDeaths, deaths);
            int limit = Math.Max(1, (int)Math.Round(Grid.GridContent.TryGetTuning("wo.return.pause_deaths", out float n) ? n : 3f));
            if (o.ReturnDeaths >= limit)
            {
                o.State = WorkOrderState.Waiting;
                o.FailureReason = HomeValleyConstruction.ReturnPausedReason;
            }
            else if (ReturnHaulInDanger(state, o))
            {
                DeferReturnHaul(o);
            }
        }

        /// <summary>暂停的单只等玩家手动搬运（地面物没了就取消）；暂缓的单每 wo.return.recheck_seconds 重查一次，危险解除回待分配池。</summary>
        private static void TickReturnDanger(CampaignState state, WorkOrderRecord order, float dt)
        {
            float every = Grid.GridContent.TryGetTuning("wo.return.recheck_seconds", out float r) && r > 0f ? r : 2f;
            if (!string.IsNullOrEmpty(WorldSim.WorldSimulation.CurrentSiteId) && GameLogic.Core.GameClock.StepHz > 0)
            {
                // FG15-BAL-01（FGT-DEF-009 确定性）：模拟步内按统一时钟步数节拍重查，不依赖读档会清空的瞬态 WaitingWatch，
                // 避免突袭中途任意时刻存读档后暂缓返还单的重查相位偏移、导致残骸入库早于/晚于去向检查。
                long everyTicks = Math.Max(1L, GameLogic.Core.GameClock.TicksFor(every));
                if (GameLogic.Core.GameClock.Ticks % everyTicks != 0)
                {
                    return;
                }
            }
            else
            {
                float waited = (WaitingWatch.TryGetValue(order.WorkOrderId, out float w) ? w : 0f) + dt;
                if (waited < every)
                {
                    WaitingWatch[order.WorkOrderId] = waited;
                    return;
                }
                WaitingWatch.Remove(order.WorkOrderId);
            }
            if (HomeValleyCargo.FindGroundItem(state, order.SourceId) == null)
            {
                order.State = WorkOrderState.Cancelled;
                order.FailureReason = "source-vanished";
                MarkAssignmentDirty();
                return;
            }
            if (order.FailureReason == HomeValleyConstruction.ReturnDeferReason && !ReturnHaulInDanger(state, order))
            {
                order.State = WorkOrderState.Ready;
                order.FailureReason = null;
                MarkAssignmentDirty();
            }
        }

        private static void TickWaiting(CampaignState state, WorkOrderRecord order, float dt)
        {
            if (order.Kind == WorkOrderKind.Haul && (order.FailureReason == HomeValleyConstruction.ReturnPausedReason || order.FailureReason == HomeValleyConstruction.ReturnDeferReason))
            {
                TickReturnDanger(state, order, dt);
                return;
            }
            // FG7-ENV-02：静默夜暂缓的施工单——静默夜结束（暂缓名单清空）就回到待分配池，自动开工（FG07 第 5 节“结束后自动开工”）。
            if (order.FailureReason == Env.SilentNightService.HoldReason)
            {
                if (!Env.SilentNightService.IsConstructionHeld(state, order))
                {
                    order.State = WorkOrderState.Ready;
                    order.FailureReason = null;
                    MarkAssignmentDirty();
                    HomeValleyConstruction.Touch();
                }
                return;
            }
            // FG-GAP-270：传送带 / 管线规划格因固态斑块 / 残骸 / 熔坑挂起——场地物清除后自动回到待分配池恢复施工。
            if (order.Kind == WorkOrderKind.Build && order.FailureReason == HomeValleyConstruction.PersistBlockedReason)
            {
                if (!HomeValleyConstruction.IsNextBeltCellBlockedByPersist(state, order, out _))
                {
                    order.State = WorkOrderState.Ready;
                    order.FailureReason = null;
                    order.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 ? 1 : 0;
                    MarkAssignmentDirty();
                    HomeValleyConstruction.Touch();
                }
                return;
            }
            if (order.FailureReason == "path-blocked" || IsUnreachableReason(order.FailureReason))
            {
                float waited = (WaitingWatch.TryGetValue(order.WorkOrderId, out float w) ? w : 0f) + dt;
                if (waited >= HomeValleyLayout.PathBlockedRetrySeconds)
                {
                    WaitingWatch.Remove(order.WorkOrderId);
                    order.State = WorkOrderState.Ready;
                    order.FailureReason = null;
                    MarkAssignmentDirty(); // ERD-WRK-003"30秒后重试"：立即让分配引擎重新评估这条订单。
                }
                else
                {
                    WaitingWatch[order.WorkOrderId] = waited;
                }
                return;
            }

            if (order.Kind == WorkOrderKind.Haul && order.FailureReason != null && order.FailureReason.StartsWith("storage-full"))
            {
                TryDeliverHaul(state, order); // 每帧轻量重试：仓储腾出空间即可自动完成，不需要玩家手动点collect。
                return;
            }

            // FG3-LOG-02：等待材料的施工单由 AllocateFetchStock 按“优先级 → 放下先后”在库存够用的范围内放回待分配池
            // （FGR-LOG-006“一旦有货就自动继续”；库存不够分时只放出够用的几张，不让多台机器一起空跑）。
            if (IsWaitingMaterials(order))
            {
                return;
            }

            // FG3-LOG-02：返还物搬运单等仓库腾出空间（地面物被玩家亲手搬走了就取消）。
            if (order.Kind == WorkOrderKind.Haul && order.FailureReason == HomeValleyConstruction.ReturnWaitReason)
            {
                if (HomeValleyCargo.FindGroundItem(state, order.SourceId) == null)
                {
                    order.State = WorkOrderState.Cancelled;
                    order.FailureReason = "source-vanished";
                }
                else if (ReturnHaulHasSpace(state, order))
                {
                    order.State = WorkOrderState.Ready;
                    order.FailureReason = null;
                    MarkAssignmentDirty();
                }
                else
                {
                    NoteReturnWait(state, order);
                }
                return;
            }

            // "no-power" 分支不在本 Story 落地——见 TickTimedWork 上方注释，当前没有真实触发源。
        }

        /// <summary>ERD-WRK-003 第五条"断电：建筑相关订单 Waiting/NoPower；维修发电机订单不依赖被修
        /// 目标供电"：勘查确认归还谷地当前没有 Repair/Build 会真实触发这条规则的场景——Repair/Build
        /// 的目标在完工前从不是电网消费者本身（<see cref="BuildingConstructionState.Damaged"/>/
        /// <see cref="BuildingConstructionState.Planned"/> 建筑不在 <see cref="HomeValleyPowerGrid.Recompute"/>
        /// 的 Operational 消费者集合里），"发电机例外"这句话要成立的前提（发电机本身会被断电阻塞）
        /// 也就不存在。真正会出现"Operational 建筑运行中被断电暂停"的场景是工厂队列消耗中途断电——
        /// 那是 ERD-FAC-001 自己的 <see cref="FactoryQueueState.WaitingPower"/>，属于 ER4-FAC-01，
        /// 不是本 Story 的 Repair/Build。此处不发明一个当前测不出真实分支的假状态；DEBT 已登记在
        /// evidence 文档，若未来出现"Operational 建筑上的 Repair/Build 类工作单"（当前没有），
        /// 届时补齐即可，不影响本 Story 已实现规则的正确性。</summary>
        private static void TickTimedWork(CampaignState state, WorkOrderRecord order, float dt)
        {
            if (order.Kind == WorkOrderKind.Build)
            {
                TickBuildWork(state, order, dt);
                return;
            }
            order.Progress += dt;
            if (order.Progress < order.Duration)
            {
                return;
            }

            switch (order.Kind)
            {
                case WorkOrderKind.Repair:
                    CompleteRepair(state, order);
                    break;
                case WorkOrderKind.Salvage:
                    CompleteSalvage(state, order);
                    break;
                case WorkOrderKind.Deliver:
                    CompleteDeliver(state, order);
                    break;
            }
        }

        /// <summary>
        /// FG3-LOG-02：施工单的施工进度——不超过已到现场的材料允许的上限（<see cref="HomeValleyConstruction.TickProgress"/>）。
        /// 材料用完还没建完：同一台机器回仓库再取一趟；库存为 0 就等待材料并放掉机器（“施工暂停，显示缺料，不重复扣料”）。
        /// </summary>
        private static void TickBuildWork(CampaignState state, WorkOrderRecord order, float dt)
        {
            if (order.ResourceTransactionId != null)
            {
                HomeValleyConstruction.MigrateLegacyBuildOrder(state, order);
            }
            BuildingRecord relocation = HomeValleyConstruction.FindBuildingFast(state, order.TargetId); // FG3-LOG-09：每步每张施工单，O(1)
            // FG3-LOG-07：升级虚影要材料（新旧差额），走下面的取料 / 施工进度；搬迁不花材料，按工期施工。
            if (relocation != null && !string.IsNullOrEmpty(relocation.RelocateFromId) && relocation.ConstructionRequired <= 0 && !HomeValleyConstruction.HasExtras(relocation))
            {
                order.Progress += dt; // 搬迁不花材料（材料就是原建筑本身），按工期施工。
                if (order.Progress >= order.Duration)
                {
                    CompleteBuild(state, order);
                }
                return;
            }
            switch (HomeValleyConstruction.TickProgress(state, order, dt))
            {
                case HomeValleyConstruction.ProgressResult.Complete:
                    CompleteBuild(state, order);
                    break;
                case HomeValleyConstruction.ProgressResult.SiteGone:
                    order.State = WorkOrderState.Failed;
                    order.FailureReason = "target-destroyed";
                    MarkAssignmentDirty();
                    break;
                case HomeValleyConstruction.ProgressResult.MoveOn:
                    // 传送带：身边的格子建完了，走到下一格接着建（同一台机器、同一张单，材料已在现场）。
                    order.Leg = 0;
                    order.State = WorkOrderState.Reserved;
                    PathWatch.Remove(order.WorkOrderId);
                    QueueNextLeg(order);
                    HomeValleyConstruction.Touch();
                    break;
                case HomeValleyConstruction.ProgressResult.BlockedByPersist:
                    // FG-GAP-270：规划格被固态斑块 / 残骸 / 熔坑占据——挂起该施工单并释放机器（不作废格子、不丢材料），待场地物清除后自动恢复。
                    PathWatch.Remove(order.WorkOrderId);
                    WaitingWatch.Remove(order.WorkOrderId);
                    bool newlyPersistBlocked = order.FailureReason != HomeValleyConstruction.PersistBlockedReason;
                    order.State = WorkOrderState.Waiting;
                    order.FailureReason = HomeValleyConstruction.PersistBlockedReason;
                    order.AssignedMachineLogicId = 0;
                    order.Leg = 0;
                    MarkAssignmentDirty();
                    HomeValleyConstruction.Touch();
                    if (newlyPersistBlocked && HomeValleyConstruction.IsNextBeltCellBlockedByPersist(state, order, out Grid.GridCell persistCell))
                    {
                        HomeValleyConstruction.NotifyBlockedByPersist(state, order, persistCell);
                    }
                    break;
                case HomeValleyConstruction.ProgressResult.NeedMaterials:
                    order.Leg = 1;
                    if (HomeValleyConstruction.HasFetchableStock(state, order) && order.AssignedMachineLogicId > 0)
                    {
                        order.State = WorkOrderState.Reserved; // 同一台机器回仓库再取一趟（下一次 Tick 发起移动；FG4-ECO-11：任何一种还缺的材料有货都算）。
                        QueueNextLeg(order);
                    }
                    else
                    {
                        EnterWaitingMaterials(state, order);
                    }
                    break;
            }
        }

        private static void CompleteRepair(CampaignState state, WorkOrderRecord order)
        {
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b => b.BuildingId == order.TargetId);
            if (building == null)
            {
                order.State = WorkOrderState.Failed;
                order.FailureReason = "target-destroyed";
                if (!string.IsNullOrEmpty(order.ResourceTransactionId))
                {
                    CampaignEconomyLedger.Cancel(state, order.ResourceTransactionId);
                }
                RefundReservedItems(state, order, ResolveWorkPosition(state, order)); // FG4-ECO-05：维修件全额退回。
                MarkAssignmentDirty();
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Failure, GameText.Get("home.wo.repair_order_failed_the"));
                return;
            }

            if (!string.IsNullOrEmpty(order.ReservedItemId))
            {
                // FG4-ECO-05（FGR-ECO-013）：受损建筑的维修——维修件在开单时已预留，完工即消耗、耐久回满；建筑在维修期间被摧毁则失败并全额退回。
                if (building.ConstructionState == BuildingConstructionState.Damaged)
                {
                    int back = RefundReservedItems(state, order, building.Position);
                    order.State = WorkOrderState.Failed;
                    order.FailureReason = "target-destroyed";
                    MarkAssignmentDirty();
                    Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.Failure, building.Position,
                        GameLogic.Localization.GameText.Format("bp.repair_failed_destroyed", Economy.BuildingOps.NameOf(building), back));
                    return;
                }
                // FG4-ECO-08：维修件在完工时真正消耗（取消 / 失败全额退回的不计）。
                Economy.ProductionStats.RecordUnits(state, Economy.ItemCatalog.Find(order.ReservedItemId), order.ReservedItemAmount, produced: false);
                order.ReservedItemAmount = 0;
                building.Health = Economy.BuildingOps.MaxDurability(building.BuildingTypeId);
                Defense.RepairDroneService.CommitRecordDurability(state, building); // FG6-DEF-08 复修（FGT-DEF-009）：炮塔 / 防御 / 攻城中的建筑立即推给内核，不留待推差值
                BuildingVisualFeed.Mark(building);
                Economy.BuildingOps.Touch();
                order.State = WorkOrderState.Completed;
                MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId);
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
                Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.BuildComplete, building.Position,
                    GameLogic.Localization.GameText.Format("bp.repair_done", Economy.BuildingOps.NameOf(building),
                        Mathf.RoundToInt(building.Health), Mathf.RoundToInt(Economy.BuildingOps.MaxDurability(building.BuildingTypeId))),
                    Feedback.FeedbackCues.BuildingTypeSfx(building.BuildingTypeId));
                return;
            }

            // FG4-ECO-05（FGR-BASE-020）：被摧毁前是玩家禁用的，重建完仍是禁用（设置保留，不替玩家开机）。
            building.ConstructionState = building.DisabledWhenDestroyed && Economy.BuildingOps.CanDisableType(building.BuildingTypeId)
                ? BuildingConstructionState.Disabled
                : BuildingConstructionState.Operational;
            building.DisabledWhenDestroyed = false;
            building.Health = Economy.BuildingOps.MaxDurability(building.BuildingTypeId); // FG4-ECO-05：重建 / 修复后耐久回满（摧毁时为 0）。
            Defense.DefenseService.OnConstructionCompleted(state, building); // FG6-DEF-05：废墟重建完工重新挡路（立即标脏，与读档重建的镜像一致）
            Economy.BuildingOps.Touch();
            BuildingVisualFeed.Mark(building); // FG3-LOG-09：修复完成，画面重画这一座
            // ER3-SOFTLOCK-01：紧急救援机的免费修复（见 TryCreateEmergencyRepair）没有事务 id，
            // 玩家没有真正花过废料，InvestedScrap 保持 0——日后拆这栋楼返还 0，忠于"实际投入"字面。
            if (!string.IsNullOrEmpty(order.ResourceTransactionId))
            {
                // 记下这次真正花掉的废料，供日后"拆除按实际投入50%返还"使用——从 RepairProfile
                // 按建筑类型重新查一次（与创建订单时 Reserve 的数值来源相同的常量表，不会漂移），
                // 不需要反查 ResourceTransactionRecord 本体。
                // FG4-ECO-05：Demo 修复造价，没有时按新建造价 / 表里的重建造价，另加已升等级的差额（重建被摧毁的 FG 建筑）。
                // 累加而不是覆盖（审查 P2）：之前建造 / 升级的投入仍是这座建筑的实际投入，拆除返还按总投入算。开局残骸投入是 0，累加 = 原来的写法。
                int rebuildCost = Economy.BuildingOps.RebuildCost(building, out _);
                if (rebuildCost > 0)
                {
                    building.InvestedScrap += rebuildCost;
                }
                CampaignEconomyLedger.Commit(state, order.ResourceTransactionId);
            }
            HomeValleyPowerGrid.Recompute(state);
            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
            MarkAssignmentDirty();
            // ER8-CONTENT-01：完工音按建筑区分（BuildingCatalog.SfxId 的消费点）。
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.BuildComplete, building.Position,
                Feedback.FeedbackCues.BuildingLabel(building.BuildingId) + GameText.Get("home.wo.repaired"),
                Feedback.FeedbackCues.BuildingTypeSfx(building.BuildingTypeId));
        }

        private static void CompleteBuild(CampaignState state, WorkOrderRecord order)
        {
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b => b.BuildingId == order.TargetId);
            if (building != null && !string.IsNullOrEmpty(building.RelocateFromId))
            {
                CompleteRelocation(state, order, building);
                return;
            }
            if (HomeValleyConstruction.IsBeltPlan(order.TargetId))
            {
                // FG3-LOG-02：传送带规划的格子已在施工中逐格进了内核，这里只收尾（规划从存档移除）。
                PlannedBeltRecord donePlan = HomeValleyConstruction.FindPlan(state, order.TargetId);
                int cells = HomeValleyConstruction.BuiltCells(donePlan);
                // FG3-LOG-04：分流器 / 合流器 / 地下传送带完工写它的名字，不写“传送带 N 格”。
                string doneText = donePlan != null && donePlan.Roof
                    ? GameLogic.Localization.GameText.Format("env.roof.done", cells.ToString(System.Globalization.CultureInfo.InvariantCulture)) // FG7-ENV-03
                    : donePlan != null && donePlan.NodeKind != 0
                    ? GameLogic.Localization.GameText.Format("build.piece.done", HomeValleyConstruction.PieceName(donePlan))
                    : GameLogic.Localization.GameText.Format("build.belt.done", cells.ToString(System.Globalization.CultureInfo.InvariantCulture));
                Vector2 at = HomeValleyConstruction.SitePosition(state, order);
                HomeValleyConstruction.OnSiteCompleted(state, order, null);
                order.State = WorkOrderState.Completed;
                MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId);
                MarkAssignmentDirty();
                Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.BuildComplete, at, doneText);
                return;
            }
            if (building == null)
            {
                order.State = WorkOrderState.Failed;
                order.FailureReason = "target-destroyed";
                MarkAssignmentDirty();
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Failure, GameLogic.Localization.GameText.Get("build.site.gone"));
                return;
            }

            building.ConstructionState = BuildingConstructionState.Operational;
            BuildingVisualFeed.Mark(building); // FG3-LOG-09：完工，画面重画这一座（虚影 → 建筑）
            Defense.DefenseService.OnConstructionCompleted(state, building); // FG6-DEF-02 复审修复：屏障 / 闸门完工立即开始挡路（不等整拍对账，与读档重建的镜像一致）
            // FG3-LOG-02：投入 = 运到现场、建进去的材料（= 所需材料）；拆除时全额返还这么多。
            HomeValleyConstruction.OnSiteCompleted(state, order, building);
            HomeValleyPowerGrid.Recompute(state);
            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
            MarkAssignmentDirty();
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.BuildComplete, building.Position,
                Feedback.FeedbackCues.BuildingLabel(building.BuildingId) + GameText.Get("home.wo.built"),
                Feedback.FeedbackCues.BuildingTypeSfx(building.BuildingTypeId));
        }

        /// <summary>
        /// FG3-LOG-01（FGR-LOG-008）：搬迁施工完成——原建筑从原位置移除，搬迁目标虚影接过原建筑的 ID、类型、生命、施工状态、库存、队列、
        /// 电力优先级与投入（“保留原设置”），放在原建筑在记录数组里的位置（按类型查找的旧代码拿到的仍是同一座）。
        /// 原建筑在施工期间已经不在了（被突袭摧毁等）：搬迁作废，虚影移除，工单失败并提示（没有材料要退：搬迁不花材料）。
        /// </summary>
        private static void CompleteRelocation(CampaignState state, WorkOrderRecord order, BuildingRecord ghost)
        {
            BuildingRecord[] records = state.BuildingRecords;
            int sourceIndex = Array.FindIndex(records, b => b != null && b.BuildingId == ghost.RelocateFromId);
            if (sourceIndex < 0)
            {
                if (ghost.ConstructionDelivered > 0)
                {
                    // FG3-LOG-07：升级虚影已经运到现场的差额材料全额退回（原建筑在施工期间没了）。
                    HomeValleyConstruction.ReturnMaterials(state, ghost.Position, CampaignEconomyLedger.ResourceScrap, ghost.ConstructionDelivered,
                        order.WorkOrderId + ":refund");
                    ghost.ConstructionDelivered = 0;
                }
                HomeValleyConstruction.RefundExtras(state, ghost, ghost.Position, order.WorkOrderId + ":refund"); // FG4-ECO-11：额外材料同样全额退回。
                state.BuildingRecords = records.Where(b => b.BuildingId != ghost.BuildingId).ToArray();
                order.State = WorkOrderState.Failed;
                order.FailureReason = "relocate-source-gone";
                MarkAssignmentDirty();
                Feedback.FeedbackCues.Raise(Feedback.FeedbackCueId.Failure,
                    GameLogic.Localization.GameText.Get("grid.reason.relocate_source_gone"));
                return;
            }
            BuildingRecord source = records[sourceIndex];
            bool upgrade = Grid.HomeGridService.IsUpgradeGhost(ghost);
            string fromType = source.BuildingTypeId;
            // FG4-ECO-08 复审修复（FGR-ECO-050）：升级差额材料在这一刻真正建进建筑，记为消耗；与下面 InvestedScrap 累加的差额同口径，
            // 之后拆除全额返还（RecordDemolishRefund）时“建成 + 升级 + 拆除”净值为 0。纯搬迁不花材料（Delivered = 0），不记。
            HomeValleyConstruction.RecordBuilt(state, ghost.ConstructionDelivered);
            ghost.ConstructionDelivered = 0;
            var moved = new BuildingRecord
            {
                BuildingId = source.BuildingId,
                // FG3-LOG-07：升级虚影带着新类型（搬迁虚影的类型与原建筑相同）。
                BuildingTypeId = ghost.BuildingTypeId,
                RegionId = source.RegionId,
                Position = ghost.Position,
                Rotation = ghost.Rotation,
                GridX = ghost.GridX,
                GridY = ghost.GridY,
                // FG6-DEF-02 复审修复：升级换了类型（屏障 T1 → T2）时耐久按比例换算到新上限（耐久递增）；纯搬迁原样。
                Health = upgrade ? Economy.BuildingOps.HealthAfterTypeChange(source.Health, fromType, ghost.BuildingTypeId) : source.Health,
                // 原样带过原建筑的运行状态（运转 / 玩家关停 / 受损），不替玩家重新启用（FGR-BASE-020）；
                // 其它状态（搬迁期间不该出现）按运转处理。
                ConstructionState = source.ConstructionState == BuildingConstructionState.Damaged
                                    || source.ConstructionState == BuildingConstructionState.Disabled
                    ? source.ConstructionState
                    : BuildingConstructionState.Operational,
                PowerPriority = source.PowerPriority,
                PowerState = source.PowerState,
                Inventory = source.Inventory ?? Array.Empty<CargoEntry>(),
                QueueIds = source.QueueIds ?? Array.Empty<string>(),
                BlockedReason = source.BlockedReason,
                // FG3-LOG-07：升级把差额建了进去，拆除时连同差额全额返还。
                InvestedScrap = source.InvestedScrap + Math.Max(0, ghost.ConstructionRequired),
                RelocateFromId = null,
                // FG4-ECO-05：名字、仓库只存哪些物品跟着建筑走；升级虚影带着目标等级（有等级的建筑），否则保留原等级。
                CustomName = source.CustomName,
                StoreFilter = source.StoreFilter,
                Tier = upgrade && ghost.Tier > 0 ? ghost.Tier : source.Tier,
                // FG4-ECO-11：非废料投入（关键材料）跟着建筑走；升级把差额里的额外材料并进来（下面 InvestExtras）。
                InvestedExtraIds = source.InvestedExtraIds != null ? (string[])source.InvestedExtraIds.Clone() : null,
                InvestedExtraAmounts = source.InvestedExtraAmounts != null ? (int[])source.InvestedExtraAmounts.Clone() : null,
            };
            HomeValleyConstruction.InvestExtras(state, ghost, moved);
            var next = new List<BuildingRecord>(records.Length);
            for (int i = 0; i < records.Length; i++)
            {
                if (i == sourceIndex)
                {
                    next.Add(moved);
                }
                else if (records[i] == null || records[i].BuildingId != ghost.BuildingId)
                {
                    next.Add(records[i]);
                }
            }
            state.BuildingRecords = next.ToArray();
            HomeValleyPowerGrid.Recompute(state);
            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId);
            MarkAssignmentDirty();
            Grid.HomeGridService.OnRelocationCompleted(state, moved);
            if (upgrade)
            {
                Economy.BuildingOps.OnUpgradeCompleted(state, moved); // FG4-ECO-05：容量 / 覆盖等等级效果立即生效、引导钩子。
            }
            HomeValleyConstruction.Touch();
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.BuildComplete, moved.Position,
                upgrade && ghost.Tier > 0
                    ? GameLogic.Localization.GameText.Format("building.upgrade.done", Economy.BuildingOps.NameOf(moved), moved.Tier)
                    : upgrade
                    ? GameLogic.Localization.GameText.Format("plan.upgrade.done", Grid.HomeGridService.DisplayName(fromType), Grid.HomeGridService.DisplayName(moved.BuildingTypeId))
                    : GameLogic.Localization.GameText.Format("ui.build.relocated_done", Grid.HomeGridService.DisplayName(moved.BuildingTypeId)),
                Feedback.FeedbackCues.BuildingTypeSfx(moved.BuildingTypeId));
        }

        /// <summary>Salvage 的完成分支路由：残骸节点走既有 ER3-STO-01 逻辑，建筑（ER3-SOFTLOCK-01
        /// 拆除）走新分支。两者用 TargetId 的字符串格式天然区分——残骸节点固定是
        /// <see cref="HomeValleyLayout.Wreckage1NodeId"/>/<see cref="HomeValleyLayout.Wreckage2NodeId"/>
        /// 这两个常量，建筑 ID 恒为 "region:type" 格式，两个命名空间不会碰撞，不需要在
        /// <see cref="WorkOrderRecord"/> 上加一个额外字段区分"这是哪种 Salvage"。</summary>
        private static void CompleteSalvage(CampaignState state, WorkOrderRecord order)
        {
            if (Emergence.SitePersistService.IsClearTarget(order.TargetId))
            {
                CompleteSiteClear(state, order);
                return;
            }
            if (Env.HomeExplorationService.IsPoiId(order.TargetId))
            {
                // FG7-ENV-05：遗迹回收完工（FG8-GEN-02：资源缓存 / 旧终端同一分支，按点位种类发奖励）——记为已回收、技术数据入账、背景资料通知（重复完工不重复发放）。
                Env.HomeExplorationService.CompleteRecovery(state, order);
                order.State = WorkOrderState.Completed;
                MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId);
                MarkAssignmentDirty();
                return;
            }
            if (order.TargetId == HomeValleyLayout.Wreckage1NodeId || order.TargetId == HomeValleyLayout.Wreckage2NodeId)
            {
                CompleteWreckageSalvage(state, order);
                return;
            }
            CompleteDemolish(state, order);
        }

        /// <summary>EMG2-PERSIST-01 / FG-GAP-246：清除完工——目标还在就移除、消耗预留废料，并按比例掉落可回收废料（自动排系统搬运单，仓满不丢）；目标先没了全额返还。</summary>
        private static void CompleteSiteClear(CampaignState state, WorkOrderRecord order)
        {
            Emergence.SitePersistService.ComputeSalvageYield(state, order.TargetId, out Vector2 dropPos, out int scrapYield);
            if (Emergence.SitePersistService.TryClearTarget(state, order.TargetId))
            {
                if (!string.IsNullOrEmpty(order.ReservedItemId) && order.ReservedItemAmount > 0)
                {
                    Economy.ProductionStats.RecordUnits(state, Economy.ItemCatalog.Find(order.ReservedItemId), order.ReservedItemAmount, produced: false);
                    order.ReservedItemAmount = 0;
                }
                if (scrapYield > 0)
                {
                    HomeValleyConstruction.DropForHaul(state, dropPos, CampaignEconomyLedger.ResourceScrap, scrapYield,
                        order.WorkOrderId + ":salvage-yield");
                    Economy.ProductionStats.RecordResource(state, CampaignEconomyLedger.ResourceScrap, scrapYield, produced: true);
                }
            }
            else
            {
                RefundReservedItems(state, order, HomeValleyLayout.Core.Position);
            }
            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId);
            MarkAssignmentDirty();
        }

        private static void CompleteWreckageSalvage(CampaignState state, WorkOrderRecord order)
        {
            RegionRecord region = state.RegionRecords?.FirstOrDefault(r => r.RegionId == HomeValleyLayout.RegionId);
            if (region == null || (region.DestroyedNodeIds != null && region.DestroyedNodeIds.Contains(order.TargetId)))
            {
                order.State = WorkOrderState.Completed; // 幂等：另一条路径已经拆过（不应发生，但不留幽灵订单）。
                MarkAssignmentDirty();
                return;
            }

            region.DestroyedNodeIds = (region.DestroyedNodeIds ?? Array.Empty<string>()).Append(order.TargetId).ToArray();

            Vector2 dropPosition = order.TargetId == HomeValleyLayout.Wreckage1NodeId
                ? HomeValleyLayout.Wreckage1.Position
                : HomeValleyLayout.Wreckage2.Position;
            HomeValleyCargo.SpawnGroundItem(state, HomeValleyLayout.RegionId, dropPosition,
                CampaignEconomyLedger.ResourceScrap, HomeValleyLayout.WreckageScrapYield, order.TargetId + ":salvage-drop");

            GroundItemRecord dropped = HomeValleyCargo.FindGroundItemBySalvageId(state, order.TargetId + ":salvage-drop");
            if (dropped != null)
            {
                HomeValleyCargo.HaulTicket ticket = HomeValleyCargo.TryReserveHaul(state, dropped.GroundItemId);
                HomeValleyCargo.CommitHaul(state, ticket, order.ResourceTransactionId);
            }

            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
            MarkAssignmentDirty();
        }

        /// <summary>ER3-SOFTLOCK-01 AC-ECO-012：建筑真正从 <see cref="CampaignState.BuildingRecords"/>
        /// 移除（"拆除"是永久性的，不是变回 Damaged），产出走地面物+两阶段票据——与残骸拆解同一套
        /// "仓满就留在地面待收集"的诚实处理，不强行塞进仓库。</summary>
        /// <summary>拆除返还地面物的 salvage ID（每张拆除工单唯一）。</summary>
        public static string DemolishDropId(WorkOrderRecord order) => order.WorkOrderId + ":demolish-drop"; // 工单 ID 已含目标建筑 ID

        /// <summary>最近一次拆除返还的建筑材料与内部缓存数量（自检读）。</summary>
        public static int LastDemolishRefund { get; private set; }
        public static int LastDemolishCacheReturned { get; private set; }
        /// <summary>FG4-ECO-11：最近一次拆除退回的非废料投入件数（自检读）。</summary>
        public static int LastDemolishExtraRefund { get; private set; }

        private static void CompleteDemolish(CampaignState state, WorkOrderRecord order)
        {
            BuildingRecord building = state.BuildingRecords?.FirstOrDefault(b => b.BuildingId == order.TargetId);
            if (building == null)
            {
                order.State = WorkOrderState.Failed;
                order.FailureReason = "target-destroyed";
                CampaignEconomyLedger.Cancel(state, order.ResourceTransactionId);
                MarkAssignmentDirty();
                return;
            }

            // FG4-ECO-02：生产建筑的输入 / 输出缓存（含正在做的周期里已扣的固体）退回仓库，流体口撤掉——先于建筑记录移除（否则会被当成孤儿记录退到核心旁）。
            int productionReturned = Economy.ProductionService.OnDemolished(state, building, DemolishDropId(order));
            Economy.ResearchService.OnDemolished(state, building); // FG5-RND-01：实验室本周期已取的技术数据退回
            state.BuildingRecords = state.BuildingRecords.Where(b => b.BuildingId != building.BuildingId).ToArray();

            // FG3-LOG-02（FGR-LOG-007 全额返还）：建筑本身的材料（实际投入的全额）+ 建筑内部缓存的物品，送回仓库；放不下的变成地面物，
            // 生成搬运单等仓库有空间时由机器搬走。旧存档里预登记的“一半返还”生产事务作废（空退款），按全额结算。
            if (!string.IsNullOrEmpty(order.ResourceTransactionId))
            {
                CampaignEconomyLedger.Cancel(state, order.ResourceTransactionId);
            }
            // 地面物按 salvage ID 去重：带上工单 ID，同一建筑 ID 被重建再拆时，第二份返还不会被旧的地面物吞掉。
            string dropId = DemolishDropId(order);
            HomeValleyConstruction.ReturnMaterials(state, building.Position, CampaignEconomyLedger.ResourceScrap, building.InvestedScrap, dropId);
            HomeValleyConstruction.RecordDemolishRefund(state, building.InvestedScrap); // FG4-ECO-08：拆回的造价 = 产出（建成时计过消耗）
            LastDemolishRefund = building.InvestedScrap;
            // FG4-ECO-11：非废料投入（超控阵列的关键材料）全额退回——关键材料回核心保管库（放不下就落地等机器搬，不会消失）。
            LastDemolishExtraRefund = 0;
            int investedKinds = Economy.BuildMaterials.InvestedCount(building);
            for (int i = 0; i < investedKinds; i++)
            {
                int amount = building.InvestedExtraAmounts[i];
                if (amount <= 0)
                {
                    continue;
                }
                HomeValleyConstruction.ReturnMaterials(state, building.Position, building.InvestedExtraIds[i], amount, dropId + ":" + building.InvestedExtraIds[i]);
                if (Economy.ItemCatalog.TryGetByResource(building.InvestedExtraIds[i], out Economy.ItemDef refundItem))
                {
                    Economy.ProductionStats.RecordUnits(state, refundItem, amount, produced: true);
                }
                LastDemolishExtraRefund += amount;
            }
            LastDemolishCacheReturned = productionReturned;
            if (building.Inventory != null)
            {
                for (int i = 0; i < building.Inventory.Length; i++)
                {
                    CargoEntry c = building.Inventory[i];
                    if (c.Amount <= 0 || string.IsNullOrEmpty(c.ResourceType))
                    {
                        continue;
                    }
                    HomeValleyConstruction.ReturnMaterials(state, building.Position, c.ResourceType, c.Amount,
                        dropId + ":cache:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    LastDemolishCacheReturned += c.Amount;
                }
            }

            HomeValleyPowerGrid.Recompute(state); // 拆掉一个电力消费者/供给者，电网必须重算。
            order.State = WorkOrderState.Completed;
            MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
            MarkAssignmentDirty();
        }

        private static void TickRecharge(CampaignState state, WorkOrderRecord order, float dt)
        {
            if (!MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord machine))
            {
                order.State = WorkOrderState.Cancelled;
                order.FailureReason = "machine-not-found";
                MarkAssignmentDirty();
                return;
            }

            float max = HomeValleyLayout.BatteryCapacity.TryGetValue(machine.ChassisId, out float cap) ? cap : 100f;
            machine.Battery = Mathf.Min(max, machine.Battery + HomeValleyLayout.BatteryHomeChargeRatePerSecond * dt);
            if (machine.Battery >= max)
            {
                order.State = WorkOrderState.Completed;
                MachineRegistry.RecordJobCompleted(order.AssignedMachineLogicId); // ER4-MCH-01：统计与经历唯一写入口。
                MarkAssignmentDirty();
            }
        }

        /// <summary>被动恢复（DEMO-CONTENT-LOCK.md §2.4"被动恢复每秒1"），对区域内所有存活机器生效，
        /// 正在 InProgress-Recharge 的机器跳过（那条路径已经在用更快的家园充电速率推进，不重复叠加）。</summary>
        private static void TickBatteryRegen(CampaignState state, float dt)
        {
            if (state == null)
            {
                return;
            }
            var rechargingLogicIds = new HashSet<int>(
                (state.WorkOrders ?? Array.Empty<WorkOrderRecord>())
                    .Where(o => o.Kind == WorkOrderKind.Recharge && o.State == WorkOrderState.InProgress)
                    .Select(o => o.AssignedMachineLogicId));

            foreach (MachineRecord machine in MachineRegistry.AllRecords)
            {
                if (machine.RegionId != HomeValleyLayout.RegionId || !machine.IsAlive || rechargingLogicIds.Contains(machine.LogicId))
                {
                    continue;
                }
                float max = HomeValleyLayout.BatteryCapacity.TryGetValue(machine.ChassisId, out float cap) ? cap : 100f;
                if (machine.Battery < max)
                {
                    machine.Battery = Mathf.Min(max, machine.Battery + HomeValleyLayout.BatteryPassiveRegenPerSecond * dt);
                }
            }
        }

        // ── 中断：机器死亡（ERD-WRK-003 第四条）────────────────────────────────────

        /// <summary>ERD-WRK-003 原文允许"订单回 Ready 或 Failed"两种实现选择，本类统一选 Failed——
        /// 不选 Ready 是刻意的：资源事务一旦退款（Cancel）就永久终结，不能再 Commit；如果订单回到
        /// Ready 又被重新指派，<see cref="OnArrivedAtWork"/>/<see cref="CompleteRepair"/> 等后续步骤会
        /// 对着一笔已终结的事务再次 MarkRunning/Commit——这些调用会静默失败（<see cref="CampaignEconomyLedger"/>
        /// 对终态事务的写操作直接拒绝，不抛异常），实际效果是"建筑/残骸被标记完工，但对应的废料
        /// 从未真正扣款/发放"，一个真实的账目漏洞。Failed 是终态，玩家必须重新点选目标发起全新订单
        /// （重新 Propose+Reserve 一笔干净的事务），彻底避免这类"复活旧事务"的漏洞类别，货舱掉落物/
        /// 已建 Planned 建筑的撤销仍然发生，机器没有白白损失任何已实际持有的东西。</summary>
        private static void HandleMachineDeath(CampaignState state, WorkOrderRecord order)
        {
            PathWatch.Remove(order.WorkOrderId);
            WaitingWatch.Remove(order.WorkOrderId);

            Vector2 dropPosition = MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord dead)
                ? dead.WorldPosition
                : Vector2.zero;

            if (order.Kind == WorkOrderKind.Deliver)
            {
                // FG4-ECO-06：规则派的补给单——机器阵亡不作废：预留的物品留在单子上，回待分配池由别的机器接着送。
                order.State = WorkOrderState.Ready;
                order.FailureReason = null;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                return;
            }
            if (order.Kind == WorkOrderKind.Repair && order.IssuerId == PoolRepairIssuer)
            {
                // FG4-ECO-05：建筑面板派的维修 / 重建单——机器阵亡不作废玩家的命令：预留的维修件 / 废料事务原样保留，单子回待分配池由别的机器接着修。
                order.State = WorkOrderState.Ready;
                order.FailureReason = null;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
                return;
            }
            if (order.Kind == WorkOrderKind.Build)
            {
                // FG3-LOG-02：施工的机器阵亡不作废玩家的虚影——货舱里这一趟的材料就地落地（生成搬运单），已到现场的材料与进度保留，
                // 施工单回到待分配池由别的机器接着干（施工单没有长期挂着的资源事务，不存在“复活旧事务”的漏洞）。
                ReleaseBuildMachine(state, order, dropOnly: true);
                order.Leg = HomeValleyConstruction.MaterialsStillNeeded(state, order) > 0 && order.State != WorkOrderState.InProgress ? 1 : order.Leg;
                order.State = WorkOrderState.Ready;
                order.FailureReason = null;
                order.AssignedMachineLogicId = 0;
                MarkAssignmentDirty();
                HomeValleyConstruction.Touch();
                return;
            }

            ReleaseResourcesAndCargo(state, order, dropPosition, refund: true);
            order.State = WorkOrderState.Failed;
            order.FailureReason = "machine-died";
            order.AssignedMachineLogicId = 0;
            MarkAssignmentDirty();
            if (order.Kind == WorkOrderKind.Haul && order.IssuerId == "return")
            {
                // FG11-E2E-01（FGJ-M6 实跑）：系统返还物（突袭残骸堆、被摧毁落地的东西）没有玩家会重新点——原堆还在就重开一张，机器掉下的那份另开一张
                // （全新的单与事务，不复活旧事务；与 ReleaseHaulForReassign 同口径）。否则残骸永远躺在地上、回收站没料，重建卡死（FGR-ECO-071 / B11）。
                // FG15-BAL-01（FG-GAP-244）：阵亡次数带到新单上；连续达到 wo.return.pause_deaths 就暂停（等玩家手动点搬运），没到上限但那里仍危险就暂缓派单。
                int deaths = order.ReturnDeaths + 1;
                if (HomeValleyCargo.FindGroundItem(state, order.SourceId) != null)
                {
                    ReopenReturnHaul(state, TryCreateHaulPool(state, order.SourceId), deaths);
                }
                GroundItemRecord redrop = HomeValleyCargo.FindGroundItemBySalvageId(state, order.SourceId + ":redrop:" + order.WorkOrderId);
                if (redrop != null)
                {
                    ReopenReturnHaul(state, TryCreateHaulPool(state, redrop.GroundItemId), deaths);
                }
            }
            // ER8-CONTENT-01 AC-AUD-001 失败：执行机器损失导致工单中止。
            string target = Feedback.FeedbackCues.BuildingLabel(order.TargetId);
            Feedback.FeedbackCues.RaiseLocated(Feedback.FeedbackCueId.Failure, dropPosition,
                (string.IsNullOrEmpty(target) ? GameText.Get("home.wo.work_order") : target + GameText.Get("home.wo.work_order_2")) + GameText.Get("home.wo.aborted_the_assigned_machine"));
        }

        private static void ReleaseResourcesAndCargo(CampaignState state, WorkOrderRecord order, Vector2 dropPosition, bool refund)
        {
            if (order.Kind == WorkOrderKind.Haul
                && MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord machine)
                && machine.Cargo != null && machine.Cargo.Length > 0)
            {
                CargoEntry cargo = machine.Cargo[0];
                HomeValleyCargo.SpawnGroundItem(state, HomeValleyLayout.RegionId, dropPosition,
                    cargo.ResourceType, cargo.Amount, order.SourceId + ":redrop:" + order.WorkOrderId);
                machine.Cargo = Array.Empty<CargoEntry>();
            }

            if (refund && !string.IsNullOrEmpty(order.ResourceTransactionId))
            {
                CampaignEconomyLedger.Cancel(state, order.ResourceTransactionId);
            }
            if (refund && order.Kind == WorkOrderKind.Salvage && Emergence.SitePersistService.IsClearTarget(order.TargetId))
            {
                RefundReservedItems(state, order, dropPosition); // EMG2-PERSIST-01：清除单取消全额返还（B03）
            }
            if (refund && (order.Kind == WorkOrderKind.Repair || order.Kind == WorkOrderKind.Deliver))
            {
                // FG4-ECO-05：维修单预留的维修件全额退回（仓库放得下就进仓库，放不下的放在建筑旁边）。
                BuildingRecord target = state.BuildingRecords?.FirstOrDefault(b => b != null && b.BuildingId == order.TargetId);
                RefundReservedItems(state, order, target?.Position ?? dropPosition);
            }

            if (order.Kind == WorkOrderKind.Build)
            {
                // FG3-LOG-02（FGR-LOG-006“取消虚影时，已经预留的材料全额退回”）：机器货舱里的这一趟与已运到现场的材料全部退回
                // （仓库放不下的变成地面物，机器之后搬走）；传送带规划里没建成的格子一并取消。
                ReleaseBuildMachine(state, order, dropOnly: false);
                HomeValleyConstruction.OnSiteCancelled(state, order);
                // 未建成的规划建筑一并撤销，不留"永久 Planned 幽灵建筑"。
                state.BuildingRecords = (state.BuildingRecords ?? Array.Empty<BuildingRecord>())
                    .Where(b => b.BuildingId != order.TargetId)
                    .ToArray();
            }
        }
    }
}
