using System;
using System.Collections.Generic;
using System.Globalization;
using BinGames.Sim.Logistics;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Core;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign.Regions
{
    /// <summary>
    /// FG3-LOG-02（FG03 FGR-LOG-006 虚影施工、FGR-LOG-007 全额返还；FG04 FGR-ECO-040 劳动岗接活）：施工现场（建筑虚影、传送带规划）的材料与进度规则。
    ///
    /// 状态机本身仍是 <see cref="HomeValleyWorkOrders"/> 的施工单（Build）：本类只回答“这个现场还要多少材料、材料到了多少、能施工到哪、
    /// 取消 / 被摧毁时材料去哪”，并提供施工队列、优先级、“优先建造这一片”、劳动力提示与传送带规划。
    ///
    /// 材料的去向（守恒：任何时刻一份材料只在一处——仓库、机器货舱、现场、地面物、已建成的建筑）：
    /// - 放置虚影不扣材料（库存不够也能放，FGR-LOG-003）；施工单进入待分配池，第一腿是“去仓库取料”。
    /// - 机器到了仓库（归还核心或运转中的仓库，离现场最近的那个）才从库存里取——一趟最多 build.carry_per_trip，库存有多少取多少；
    ///   取料经资源账本（消费型事务，一趟一笔）。所以材料在被取走之前可以被别的任务用掉（维修、生产），机器到了仓库发现没货就把
    ///   施工单转为“等待材料”，不重复扣料（FG03 负向“施工途中材料被别的任务用掉”）。
    /// - 运到现场后材料进虚影（<see cref="BuildingRecord.ConstructionDelivered"/> / <see cref="PlannedBeltRecord.Delivered"/>），施工进度不能超过已到的材料；
    ///   材料不够就回仓库再取一趟（同一台机器），库存为 0 则等待材料并放掉机器，有货后回到待分配池。
    /// - 取消虚影：已到现场的材料和机器货舱里的材料全额退回（<see cref="ReturnMaterials"/>：仓库有空间就入库，放不下的变成地面物，
    ///   并生成搬运单等仓库有空间时由机器搬走）。
    /// - 施工中被摧毁（<see cref="OnSiteDestroyed"/>）：已消耗的材料按进度比例掉落为地面物，没消耗的留在现场，虚影保留，进度归零。
    ///
    /// 不做玩家没要求的事（FGR-BASE-020）：机器只做玩家放下的虚影；优先级只由玩家改（队列里的↑↓、“优先建造这一片”），系统从不自动调整；
    /// 没货就等，不会自己去拆别的东西凑材料。全部状态在存档里（虚影的所需 / 已到材料、施工单的腿与进度、传送带规划），
    /// 由 <see cref="HomeValleyController.SimStep"/> 推进，与镜头在不在家园无关（FGR-BASE-021）。
    /// </summary>
    public static class HomeValleyConstruction
    {
        /// <summary>传送带规划施工单的目标 ID 前缀（"beltplan:&lt;planId&gt;"）。</summary>
        public const string BeltPlanPrefix = "beltplan:";

        /// <summary>FG7-ENV-03：顶棚规划施工单的目标 ID 前缀（"roofplan:&lt;planId&gt;"）。顶棚规划与传送带规划同一种记录、同一条施工流程（取料、逐块建成、取消全额退回），存在天气域里。</summary>
        public const string RoofPlanPrefix = "roofplan:";

        /// <summary>格网传送带层里“规划中”的标记位（值 = 标记位 | 等级 + 1）。已建成的传送带层值是 1～3，不会与它相交。</summary>
        public const ushort PlannedBeltFlag = 0x80;

        /// <summary>“等待材料”的原因码：materials:&lt;还差&gt;:&lt;库存&gt;。</summary>
        public const string MaterialsReasonPrefix = "materials:";

        /// <summary>EMG-R 出口补缺口第 4 轮（DEBT-EMGREXIT-06）：自动重建派出的单那里后来起火——施工挂起（机器撤出、已送到的材料留在现场仍记在这张单名下），火灭后自动续做。</summary>
        public const string FireHoldReason = "fire-hold";

        /// <summary>FG-GAP-270：传送带 / 管线规划格后来落了残骸、固态斑块或熔坑——不再静默作废该格，挂起施工单并写明“先清除场地物”，清除后自动恢复施工。</summary>
        public const string PersistBlockedReason = "persist-blocked";

        /// <summary>FG-GAP-270：规划格被场地物阻塞时，是否自动联动为该格场地物排队清除工作单（默认开启；自检可切换覆盖手动清除与自动联动两条路径）。</summary>
        public static bool AutoQueueClearOnBeltBlocked { get; set; } = true;

        /// <summary>返还物搬运单等仓库腾出空间时的原因码（机器没有被占用）。</summary>
        public const string ReturnWaitReason = "return-waiting-space";
        /// <summary>FG15-BAL-01（FG-GAP-244）：同一堆返还物连续阵亡达上限，暂停重开（只有玩家手动点搬运才恢复）。</summary>
        public const string ReturnPausedReason = "return-paused-danger";
        /// <summary>FG15-BAL-01（FG-GAP-244）：突袭进行中或返还物在危险斑块里，暂缓派单（危险解除后自动回待分配池）。</summary>
        public const string ReturnDeferReason = "return-deferred-danger";

        public static int CarryPerTrip => Math.Max(1, GridContent.TuningInt("build.carry_per_trip"));

        /// <summary>FG4-ECO-07（承接 DEBT-FG3LOG02-08）：这台机器每趟取料上限——按机型查 build.carry_per_trip.&lt;机型&gt;（fg.TbHomeTuning，表驱动），
        /// 表里没有这一机型时用统一值 <see cref="CarryPerTrip"/>。初值都是 40（与原统一值相同），按货位的平衡在 FG15-BAL-01。</summary>
        public static int CarryFor(MachineRecord machine)
        {
            if (machine != null && !string.IsNullOrEmpty(machine.ChassisId) && GridContent.TryGetTuning("build.carry_per_trip." + machine.ChassisId, out float v))
            {
                return Math.Max(1, (int)Math.Round(v));
            }
            return CarryPerTrip;
        }
        public static float BeltSecondsPerCell => Math.Max(0.05f, GridContent.Tuning("build.belt_seconds_per_cell"));
        public static int PriorityMin => -1;
        public static int PriorityMax => 2;

        /// <summary>看得见的施工状态（规划增删、格子建成、优先级）变化时 +1：传送带规划的虚影网格与施工队列按它刷新。</summary>
        public static int Revision { get; private set; }

        /// <summary>家园里能接施工单的机器数（劳动岗，<see cref="TickLabor"/> 每游戏秒数一次）。</summary>
        public static int LaborCount { get; private set; } = -1;

        /// <summary>有施工单却没有任何机器能接（远征 / 全部禁用施工 / 覆盖外）：队列、悬停与通知都写明。</summary>
        public static bool NoLabor { get; private set; }

        private static float _laborTimer;
        private static readonly List<string> NoticeScratch = new List<string>(4);

        public static void Touch() => Revision++;

        /// <summary>FG0-ARCH-01：接到一个战役时清空瞬态（劳动力计数与计时，读档后第一秒重新数）。</summary>
        public static void ResetSessionState()
        {
            LaborCount = -1;
            NoLabor = false;
            _laborTimer = 0f;
            Revision++;
        }

        // ── 现场 ─────────────────────────────────────────────────────────────────

        /// <summary>施工材料 / 返还物的玩家名（文本键）：废料；FG4-ECO-01 起按物品表取名，表里没有的传送带编号按“物品 #编号”显示。</summary>
        public static string MaterialName(string resourceType)
        {
            if (resourceType == CampaignEconomyLedger.ResourceScrap)
            {
                return GameText.Get("build.material.scrap");
            }
            if (Economy.ItemCatalog.TryGetByResource(resourceType, out Economy.ItemDef def))
            {
                return def.Name;
            }
            if (resourceType != null && resourceType.StartsWith("item:", StringComparison.Ordinal))
            {
                return GameText.Format("build.material.item", resourceType.Substring(5));
            }
            return GameText.Get("build.material.other");
        }

        public static bool IsBeltPlan(string targetId) => targetId != null && (targetId.StartsWith(BeltPlanPrefix, StringComparison.Ordinal) || IsRoofPlan(targetId));

        /// <summary>FG7-ENV-03：施工单目标是不是顶棚规划（也算传送带式规划：同一套逐格施工）。</summary>
        public static bool IsRoofPlan(string targetId) => targetId != null && targetId.StartsWith(RoofPlanPrefix, StringComparison.Ordinal);

        public static PlannedBeltRecord FindPlan(CampaignState state, string targetId)
        {
            if (IsRoofPlan(targetId))
            {
                string rid = targetId.Substring(RoofPlanPrefix.Length);
                foreach (PlannedBeltRecord rp in state?.Weather?.Roofs?.Plans ?? Array.Empty<PlannedBeltRecord>())
                {
                    if (rp != null && rp.PlanId == rid)
                    {
                        return rp;
                    }
                }
                return null;
            }
            PlannedBeltRecord[] plans = state?.Grid?.PlannedBelts;
            if (plans == null || targetId == null)
            {
                return null;
            }
            string id = IsBeltPlan(targetId) ? targetId.Substring(BeltPlanPrefix.Length) : targetId;
            foreach (PlannedBeltRecord p in plans)
            {
                if (p != null && p.PlanId == id)
                {
                    return p;
                }
            }
            return null;
        }

        private static BuildingRecord FindSiteBuilding(CampaignState state, string targetId) => FindBuildingFast(state, targetId);

        /// <summary>
        /// FG3-LOG-09（FGR-SYS-042 热更层与建筑数无关）：施工、派工、赶路每步都要按 ID 找建筑。先查格网服务的建筑 ID 索引（O(1)），
        /// 索引没绑到这份战役、或家园里没有这个 ID 时才线性查（现场刚被拆掉的那一步、还没绑定的战役）。
        /// 改前每步按建筑数线性查：800 座建筑时 28 座虚影同时施工，每步平均 2.2 ms、最慢 6.4 ms（117 座时 0.55 ms）。
        /// </summary>
        internal static BuildingRecord FindBuildingFast(CampaignState state, string buildingId)
        {
            if (state?.BuildingRecords == null || buildingId == null)
            {
                return null;
            }
            if (HomeGridService.TryFindIndexed(state, buildingId, out BuildingRecord hit) && hit != null)
            {
                return hit;
            }
            foreach (BuildingRecord b in state.BuildingRecords)
            {
                if (b != null && b.BuildingId == buildingId)
                {
                    return b;
                }
            }
            return null;
        }

        /// <summary>传送带规划还没建成（且没取消）的格数。</summary>
        public static int UnbuiltCells(PlannedBeltRecord p)
        {
            int n = 0;
            if (p?.CellState != null)
            {
                foreach (int s in p.CellState)
                {
                    if (s == 0)
                    {
                        n++;
                    }
                }
            }
            return n;
        }

        public static int BuiltCells(PlannedBeltRecord p)
        {
            int n = 0;
            if (p?.CellState != null)
            {
                foreach (int s in p.CellState)
                {
                    if (s == 1)
                    {
                        n++;
                    }
                }
            }
            return n;
        }

        /// <summary>这个现场还缺多少材料没运到（不含正在机器货舱里的那一趟）。</summary>
        public static int MaterialsStillNeeded(CampaignState state, WorkOrderRecord order)
        {
            if (order == null)
            {
                return 0;
            }
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                return p == null ? 0 : Math.Max(0, UnbuiltCells(p) * p.ScrapPerCell - p.Delivered);
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            return b == null ? 0 : Math.Max(0, b.ConstructionRequired - b.ConstructionDelivered) + ExtraStillNeeded(b);
        }

        // ── FG4-ECO-11（DEBT-FG3LOG02-02 多材料造价）：废料之外的材料 ─────────────────────────────

        /// <summary>这座虚影在废料之外还缺多少件（各种材料合计，不含货舱里那一趟）。</summary>
        public static int ExtraStillNeeded(BuildingRecord b)
        {
            int n = Economy.BuildMaterials.SiteCount(b);
            int sum = 0;
            for (int i = 0; i < n; i++)
            {
                sum += Math.Max(0, b.ExtraRequired[i] - b.ExtraDelivered[i]);
            }
            return sum;
        }

        /// <summary>这座虚影是否要废料之外的材料。</summary>
        public static bool HasExtras(BuildingRecord b) => Economy.BuildMaterials.SiteCount(b) > 0;

        /// <summary>家园里这种施工材料的库存（废料 = <see cref="CampaignState.Scrap"/>；其余按物品库存，核心保管库也算）。</summary>
        public static int StockOf(CampaignState state, string resourceType)
        {
            if (state == null || string.IsNullOrEmpty(resourceType))
            {
                return 0;
            }
            return resourceType == CampaignEconomyLedger.ResourceScrap
                ? Math.Max(0, Mathf.FloorToInt(state.Scrap))
                : Math.Max(0, HomeValleyCargo.GetStorageUsed(state, resourceType));
        }

        /// <summary>这个现场还缺的某一种材料（不含货舱里那一趟）。</summary>
        public static int NeedOf(CampaignState state, WorkOrderRecord order, string resourceType)
        {
            if (order == null || string.IsNullOrEmpty(resourceType))
            {
                return 0;
            }
            if (IsBeltPlan(order.TargetId))
            {
                return resourceType == CampaignEconomyLedger.ResourceScrap ? MaterialsStillNeeded(state, order) : 0;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            if (b == null)
            {
                return 0;
            }
            if (resourceType == CampaignEconomyLedger.ResourceScrap)
            {
                return Math.Max(0, b.ConstructionRequired - b.ConstructionDelivered);
            }
            int n = Economy.BuildMaterials.SiteCount(b);
            int need = 0;
            for (int i = 0; i < n; i++)
            {
                if (string.Equals(b.ExtraMaterialIds[i], resourceType, StringComparison.Ordinal))
                {
                    need += Math.Max(0, b.ExtraRequired[i] - b.ExtraDelivered[i]);
                }
            }
            return need;
        }

        /// <summary>FG8-OUT-01：一座建筑虚影还缺多少这种材料（不看施工单；施工包 / 传送带施工现场输入口直接往现场里送时用）。</summary>
        public static int SiteNeed(BuildingRecord b, string resourceType)
        {
            if (b == null || string.IsNullOrEmpty(resourceType))
            {
                return 0;
            }
            if (resourceType == CampaignEconomyLedger.ResourceScrap)
            {
                return Math.Max(0, b.ConstructionRequired - b.ConstructionDelivered);
            }
            int n = Economy.BuildMaterials.SiteCount(b);
            int need = 0;
            for (int i = 0; i < n; i++)
            {
                if (string.Equals(b.ExtraMaterialIds[i], resourceType, StringComparison.Ordinal))
                {
                    need += Math.Max(0, b.ExtraRequired[i] - b.ExtraDelivered[i]);
                }
            }
            return need;
        }

        /// <summary>
        /// FG8-OUT-01（FGR-EXP-018“材料可以由机器走过去运，也可以用传送带铺过去，或者用投送舱送施工包”）：不经机器，直接把材料送进建筑虚影（施工包着陆 / 传送带施工现场输入口）。
        /// 最多送到还缺的量为止，返回实际送进的数量。送进的材料与机器运到的同一笔“现场材料”：取消虚影全额退回、被摧毁按进度掉落（守恒不变）。等料的施工单下一次分配时回池。
        /// </summary>
        public static int DeliverToSite(CampaignState state, BuildingRecord b, string resourceType, int amount)
        {
            int need = SiteNeed(b, resourceType);
            int put = Math.Min(Math.Max(0, amount), need);
            if (put <= 0)
            {
                return 0;
            }
            if (resourceType == CampaignEconomyLedger.ResourceScrap)
            {
                b.ConstructionDelivered += put;
            }
            else
            {
                int left = put;
                int n = Economy.BuildMaterials.SiteCount(b);
                for (int i = 0; i < n && left > 0; i++)
                {
                    if (string.Equals(b.ExtraMaterialIds[i], resourceType, StringComparison.Ordinal))
                    {
                        int k = Math.Min(left, Math.Max(0, b.ExtraRequired[i] - b.ExtraDelivered[i]));
                        b.ExtraDelivered[i] += k;
                        left -= k;
                    }
                }
            }
            // FG8-OUT-01 审查修复：与机器送到的第一笔材料一样，虚影收到材料就从“规划”转为“施工中”，并刷新可视（否则画面仍显示“规划”）。
            if (b.ConstructionState == BuildingConstructionState.Planned)
            {
                b.ConstructionState = BuildingConstructionState.Building;
                BuildingVisualFeed.Mark(b);
            }
            DirectDelivered += put;
            Revision++;
            HomeValleyWorkOrders.MarkAssignmentDirty();
            return put;
        }

        /// <summary>FG8-OUT-01：不经机器直接送进现场的材料累计（自检读）。</summary>
        public static long DirectDelivered { get; private set; }

        /// <summary>这个现场还缺的材料种类，按取料顺序（废料在前，其余按表顺序）写进 <paramref name="into"/>（资源类型）。O(材料种类)，调用方复用列表。</summary>
        public static void NeededMaterials(CampaignState state, WorkOrderRecord order, List<string> into)
        {
            into.Clear();
            if (order == null)
            {
                return;
            }
            if (NeedOf(state, order, CampaignEconomyLedger.ResourceScrap) > 0)
            {
                into.Add(CampaignEconomyLedger.ResourceScrap);
            }
            if (IsBeltPlan(order.TargetId))
            {
                return;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            int n = Economy.BuildMaterials.SiteCount(b);
            for (int i = 0; i < n; i++)
            {
                string rt = b.ExtraMaterialIds[i];
                if (b.ExtraRequired[i] > b.ExtraDelivered[i] && !into.Contains(rt))
                {
                    into.Add(rt);
                }
            }
        }

        private static readonly List<string> NeedScratch = new List<string>(4);

        /// <summary>下一趟该取哪种材料：还缺、且家园里有货的第一种（废料优先）；都没货返回 null。</summary>
        public static string NextFetchMaterial(CampaignState state, WorkOrderRecord order)
        {
            NeededMaterials(state, order, NeedScratch);
            for (int i = 0; i < NeedScratch.Count; i++)
            {
                if (FetchableStock(state, order, NeedScratch[i]) > 0)
                {
                    return NeedScratch[i];
                }
            }
            return null;
        }

        /// <summary>
        /// 这张施工单这一趟能取用的库存。EMG-R 出口补缺口第 4 轮（FG-GAP-189，按推荐默认执行 2026-11-17，待用户确认）：自动重建派出的传送带虚影单
        /// 废料要先扣掉还在等一次凑齐、攒得齐的建筑重建费（不看摧毁先后，FG-GAP-243）（<see cref="Economy.StandingRuleService.ReservedScrapFor"/>）；别的单、别的材料 = 库存本身。
        /// </summary>
        public static int FetchableStock(CampaignState state, WorkOrderRecord order, string resourceType)
        {
            int stock = StockOf(state, resourceType);
            return resourceType == CampaignEconomyLedger.ResourceScrap && order != null && order.RuleQueueTick > 0 && stock > 0
                ? Math.Max(0, stock - Economy.StandingRuleService.ReservedScrapFor(state, order, out _))
                : stock;
        }

        /// <summary>还缺的材料里有没有家园里有货的（施工单能不能派机器去取）。</summary>
        public static bool HasFetchableStock(CampaignState state, WorkOrderRecord order) => NextFetchMaterial(state, order) != null;

        /// <summary>
        /// 卡住施工的那种材料（等待材料时写进原因码、队列与悬停）：还缺且库存为 0 的第一种；都有货（只是被别的施工单排在前面）时取还缺的第一种。
        /// 不缺料返回 null。
        /// </summary>
        public static string BlockingMaterial(CampaignState state, WorkOrderRecord order, out int need, out int stock)
        {
            NeededMaterials(state, order, NeedScratch);
            string first = null;
            for (int i = 0; i < NeedScratch.Count; i++)
            {
                string rt = NeedScratch[i];
                first ??= rt;
                if (StockOf(state, rt) <= 0)
                {
                    need = NeedOf(state, order, rt);
                    stock = 0;
                    return rt;
                }
            }
            need = first != null ? NeedOf(state, order, first) : 0;
            stock = first != null ? StockOf(state, first) : 0;
            return first;
        }

        /// <summary>“等待材料”的原因码：materials:&lt;还差&gt;:&lt;库存&gt;:&lt;资源类型&gt;（旧存档只有前两段 = 废料）。
        /// “还差”只算原因码里这一种材料（FG4-ECO-11 审查修复 P2：废料原来用全部材料合计，超控阵列缺 120 废料 + 1 件关键材料时写成“废料 ×121”；
        /// 其余材料逐种写在悬停 <see cref="ExtraHoverLines"/> 里）。</summary>
        public static string MaterialsReason(CampaignState state, WorkOrderRecord order)
        {
            string rt = BlockingMaterial(state, order, out int need, out int stock) ?? CampaignEconomyLedger.ResourceScrap;
            if (rt == CampaignEconomyLedger.ResourceScrap)
            {
                need = NeedOf(state, order, rt);
                stock = StockOf(state, rt);
            }
            return MaterialsReasonPrefix + need.ToString(CultureInfo.InvariantCulture) + ":" + stock.ToString(CultureInfo.InvariantCulture) + ":" + rt;
        }

        /// <summary>施工现场的额外材料条目：资源类型、已到、所需（悬停 / 面板逐种列出用）。</summary>
        public static int ExtraLines(BuildingRecord b, List<(string ResourceType, int Delivered, int Required)> into)
        {
            into.Clear();
            int n = Economy.BuildMaterials.SiteCount(b);
            for (int i = 0; i < n; i++)
            {
                into.Add((b.ExtraMaterialIds[i], Math.Min(b.ExtraDelivered[i], b.ExtraRequired[i]), b.ExtraRequired[i]));
            }
            return n;
        }

        /// <summary>这个现场一共要多少材料（传送带：没建成的格子；建筑：整座）与已经到了多少（显示用）。</summary>
        public static void SiteMaterials(CampaignState state, WorkOrderRecord order, out int required, out int delivered)
        {
            required = 0;
            delivered = 0;
            if (order == null)
            {
                return;
            }
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p != null)
                {
                    required = UnbuiltCells(p) * p.ScrapPerCell;
                    delivered = Math.Min(required, p.Delivered);
                }
                return;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            if (b != null)
            {
                required = b.ConstructionRequired;
                delivered = b.ConstructionDelivered;
            }
        }

        /// <summary>现场位置（机器走过去施工的点）：建筑 = 占地中心；传送带规划 = 下一格还没建成的格子。</summary>
        public static Vector2 SitePosition(CampaignState state, WorkOrderRecord order)
        {
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p != null)
                {
                    for (int i = 0; i < p.CellState.Length; i++)
                    {
                        if (p.CellState[i] == 0)
                        {
                            return new Vector2(p.Xs[i], p.Ys[i]);
                        }
                    }
                    if (p.Xs.Length > 0)
                    {
                        return new Vector2(p.Xs[p.Xs.Length - 1], p.Ys[p.Ys.Length - 1]);
                    }
                }
                return HomeValleyLayout.Core.Position;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            return b?.Position ?? HomeValleyLayout.Core.Position;
        }

        /// <summary>取料点：归还核心与运转中的仓库里离 <paramref name="near"/> 最近的一个（库存是两者共用的，取料点只决定机器走多远）。</summary>
        public static Vector2 StoragePosition(CampaignState state, Vector2 near)
        {
            Vector2 best = HomeValleyLayout.Core.Position;
            float bestD = float.MaxValue;
            // FG3-LOG-09：取料点只在核心与仓库里挑——索引已绑定时只看这几座（按记录数组顺序，结果与线性查完全相同），否则线性查。
            IReadOnlyList<BuildingRecord> indexed = state != null ? HomeGridService.IndexedStorageCandidates(state) : null;
            if (indexed != null)
            {
                for (int i = 0; i < indexed.Count; i++)
                {
                    ConsiderStorage(indexed[i], near, ref best, ref bestD);
                }
            }
            else if (state?.BuildingRecords != null)
            {
                foreach (BuildingRecord b in state.BuildingRecords)
                {
                    ConsiderStorage(b, near, ref best, ref bestD);
                }
            }
            return best;
        }

        /// <summary>
        /// 施工单取料腿的目的地：按这一趟要取的材料决定（FG4-ECO-11 审查修复 P2）。核心保管库里的物品（关键材料）只存在归还核心，
        /// 一律走核心；废料与其余固体照旧去离现场最近的仓库或核心（<see cref="StoragePosition"/>）。O(材料种类)。
        /// </summary>
        public static Vector2 FetchPosition(CampaignState state, WorkOrderRecord order, Vector2 site)
        {
            string material = NextFetchMaterial(state, order);
            if (material != null && material != CampaignEconomyLedger.ResourceScrap
                && Economy.ItemCatalog.TryGetByResource(material, out Economy.ItemDef item) && item.Form == Economy.ItemForm.Vault)
            {
                return HomeValleyLayout.Core.Position;
            }
            return StoragePosition(state, site);
        }

        private static void ConsiderStorage(BuildingRecord b, Vector2 near, ref Vector2 best, ref float bestD)
        {
            if (b == null || b.RegionId != HomeValleyLayout.RegionId)
            {
                return;
            }
            bool storage = b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore
                           || (b.BuildingTypeId == HomeValleyLayout.BuildingTypeWarehouse && b.ConstructionState == BuildingConstructionState.Operational);
            if (!storage)
            {
                return;
            }
            float d = (b.Position - near).sqrMagnitude;
            if (d < bestD || (Mathf.Approximately(d, bestD) && string.CompareOrdinal(b.BuildingTypeId, HomeValleyLayout.BuildingTypeCore) == 0))
            {
                bestD = d;
                best = b.Position;
            }
        }

        // ── 取料与卸料（由施工单的到达回调调用）──────────────────────────────────────

        /// <summary>
        /// 机器到了仓库：从库存取这一趟的材料（还差多少、一趟上限、库存有多少，取三者最小）进货舱。经资源账本扣库存（一趟一笔消费事务，不会重复扣）。
        /// 返回取到的数量；0 = 仓库里没有货（材料被别的任务用掉了 / 本来就不够），调用方把施工单转为等待材料。
        /// </summary>
        internal static int TryFetch(CampaignState state, WorkOrderRecord order, MachineRecord machine)
        {
            if (machine == null)
            {
                return 0;
            }
            // FG4-ECO-11：多材料——这一趟取还缺、且有货的第一种（废料优先）；一趟只装一种。
            string material = NextFetchMaterial(state, order);
            if (material == null)
            {
                return 0;
            }
            if (material != CampaignEconomyLedger.ResourceScrap)
            {
                return TryFetchItem(state, order, machine, material);
            }
            int need = NeedOf(state, order, material);
            int stock = FetchableStock(state, order, material); // FG-GAP-189：自动重建的虚影单不取用预留给前面那座的废料
            int load = Math.Min(need, Math.Min(CarryFor(machine), stock));
            if (load <= 0)
            {
                return 0;
            }
            string tx = order.WorkOrderId + ":fetch:" + order.FetchCount.ToString(CultureInfo.InvariantCulture);
            CampaignEconomyLedger.ProposeConsume(state, tx, order.TargetId, CampaignEconomyLedger.ResourceScrap, load);
            if (!CampaignEconomyLedger.Reserve(state, tx).Success)
            {
                CampaignEconomyLedger.Cancel(state, tx);
                return 0;
            }
            // FG4-ECO-08 审查修复：装上货舱只是搬运（不计入生产统计）；材料在建成时才算消耗（见 RecordBuilt）。
            CampaignEconomyLedger.CommitTransfer(state, tx);
            order.FetchCount++;
            machine.Cargo = new[] { new CargoEntry { ResourceType = CampaignEconomyLedger.ResourceScrap, Amount = load } };
            Revision++;
            return load;
        }

        /// <summary>FG4-ECO-11：取一趟废料以外的材料（仓库 / 核心保管库直接出库，只是搬运、不计生产统计；建成时才算消耗）。</summary>
        private static int TryFetchItem(CampaignState state, WorkOrderRecord order, MachineRecord machine, string material)
        {
            if (!Economy.ItemCatalog.TryGetByResource(material, out Economy.ItemDef item))
            {
                return 0;
            }
            int need = NeedOf(state, order, material);
            int load = Math.Min(need, Math.Min(CarryFor(machine), Economy.HomeInventory.Stock(state, item)));
            if (load <= 0)
            {
                return 0;
            }
            int got = Economy.HomeInventory.RemoveUpTo(state, item, load);
            if (got <= 0)
            {
                return 0;
            }
            order.FetchCount++;
            machine.Cargo = new[] { new CargoEntry { ResourceType = material, Amount = got } };
            Revision++;
            return got;
        }

        /// <summary>这种资源算不算施工材料（废料，或家园能存的物品）。</summary>
        private static bool IsBuildMaterial(string resourceType) =>
            !string.IsNullOrEmpty(resourceType) && (resourceType == CampaignEconomyLedger.ResourceScrap || HomeValleyCargo.CanStore(resourceType));

        /// <summary>机器货舱里的施工材料合计（废料 + 其余材料；自检与旅程读）。</summary>
        public static int CargoMaterials(MachineRecord machine)
        {
            if (machine?.Cargo == null)
            {
                return 0;
            }
            int n = 0;
            foreach (CargoEntry c in machine.Cargo)
            {
                if (IsBuildMaterial(c.ResourceType))
                {
                    n += c.Amount;
                }
            }
            return n;
        }

        /// <summary>机器到了现场：货舱里的施工材料放进虚影（建筑第一次收到材料时转为“施工中”）。FG4-ECO-11：废料以外的材料逐种放进对应的位置。</summary>
        internal static void Deposit(CampaignState state, WorkOrderRecord order, MachineRecord machine)
        {
            if (machine?.Cargo == null || machine.Cargo.Length == 0)
            {
                return;
            }
            foreach (CargoEntry c in machine.Cargo)
            {
                if (c.Amount > 0 && c.ResourceType != CampaignEconomyLedger.ResourceScrap && IsBuildMaterial(c.ResourceType))
                {
                    DepositItems(state, order, machine, machine.Cargo);
                    return;
                }
            }
            int amount = CargoScrap(machine);
            if (amount <= 0)
            {
                return;
            }
            machine.Cargo = Array.Empty<CargoEntry>();
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p == null)
                {
                    ReturnMaterials(state, machine.WorldPosition, CampaignEconomyLedger.ResourceScrap, amount, order.WorkOrderId + ":orphan:" + order.FetchCount);
                    return;
                }
                p.Delivered += amount;
            }
            else
            {
                BuildingRecord b = FindSiteBuilding(state, order.TargetId);
                if (b == null)
                {
                    ReturnMaterials(state, machine.WorldPosition, CampaignEconomyLedger.ResourceScrap, amount, order.WorkOrderId + ":orphan:" + order.FetchCount);
                    return;
                }
                // FG8-OUT-01 审查修复（守恒）：机器在路上时，施工包 / 传送带施工现场输入口可能已经把现场补满（DeliverToSite 只看现场缺口，不扣在途货舱）。
                // 放进去的最多到还缺的量，多出来的退回仓库（放不下的落地加搬运单），与额外材料分支同一做法；否则建成时 RecordBuilt 会把超出部分记成消耗、凭空消失。
                int put = Math.Min(amount, Math.Max(0, b.ConstructionRequired - b.ConstructionDelivered));
                b.ConstructionDelivered += put;
                if (amount > put)
                {
                    ReturnMaterials(state, machine.WorldPosition, CampaignEconomyLedger.ResourceScrap, amount - put,
                        order.WorkOrderId + ":surplus:" + order.FetchCount.ToString(CultureInfo.InvariantCulture));
                }
                if (put > 0 && b.ConstructionState == BuildingConstructionState.Planned)
                {
                    b.ConstructionState = BuildingConstructionState.Building;
                    BuildingVisualFeed.Mark(b);
                }
            }
            Revision++;
        }

        /// <summary>FG4-ECO-11：货舱里有废料以外的施工材料时逐种放进虚影（只有建筑虚影收；放不进 / 现场没了的退回仓库）。</summary>
        private static void DepositItems(CampaignState state, WorkOrderRecord order, MachineRecord machine, CargoEntry[] cargo)
        {
            machine.Cargo = Array.Empty<CargoEntry>();
            BuildingRecord b = IsBeltPlan(order.TargetId) ? null : FindSiteBuilding(state, order.TargetId);
            int n = Economy.BuildMaterials.SiteCount(b);
            for (int k = 0; k < cargo.Length; k++)
            {
                CargoEntry c = cargo[k];
                if (c.Amount <= 0 || !IsBuildMaterial(c.ResourceType))
                {
                    continue;
                }
                int left = c.Amount;
                if (b != null && c.ResourceType == CampaignEconomyLedger.ResourceScrap)
                {
                    // FG8-OUT-01 审查修复（守恒）：同 Deposit——最多放到还缺的量，多出来的走下面的退回。
                    int put0 = Math.Min(left, Math.Max(0, b.ConstructionRequired - b.ConstructionDelivered));
                    b.ConstructionDelivered += put0;
                    left -= put0;
                }
                for (int i = 0; i < n && left > 0; i++)
                {
                    if (!string.Equals(b.ExtraMaterialIds[i], c.ResourceType, StringComparison.Ordinal))
                    {
                        continue;
                    }
                    int put = Math.Min(left, Math.Max(0, b.ExtraRequired[i] - b.ExtraDelivered[i]));
                    b.ExtraDelivered[i] += put;
                    left -= put;
                }
                if (left > 0)
                {
                    ReturnMaterials(state, machine.WorldPosition, c.ResourceType, left,
                        order.WorkOrderId + ":orphan:" + order.FetchCount.ToString(CultureInfo.InvariantCulture) + ":" + k.ToString(CultureInfo.InvariantCulture));
                }
            }
            if (b != null && b.ConstructionState == BuildingConstructionState.Planned)
            {
                b.ConstructionState = BuildingConstructionState.Building;
                BuildingVisualFeed.Mark(b);
            }
            Revision++;
        }

        /// <summary>机器货舱里装着的施工材料（废料）。</summary>
        public static int CargoScrap(MachineRecord machine)
        {
            if (machine?.Cargo == null)
            {
                return 0;
            }
            int n = 0;
            foreach (CargoEntry c in machine.Cargo)
            {
                if (c.ResourceType == CampaignEconomyLedger.ResourceScrap)
                {
                    n += c.Amount;
                }
            }
            return n;
        }

        /// <summary>
        /// 施工单放掉机器（路径受阻、无法到达、被玩家接入、规划被挪走、取消、机器阵亡）时，机器货舱里这一趟的材料不能跟着机器走：
        /// <paramref name="dropOnly"/> = true（机器阵亡）时就地变成地面物；否则退回仓库（放不下的变地面物）。
        /// </summary>
        internal static void ReleaseCargo(CampaignState state, WorkOrderRecord order, MachineRecord machine, bool dropOnly)
        {
            if (CargoMaterials(machine) <= 0)
            {
                return;
            }
            CargoEntry[] cargo = machine.Cargo;
            machine.Cargo = Array.Empty<CargoEntry>();
            Vector2 at = MachineRegistry.TryGetLivePosition(machine.LogicId, out Vector2 live) ? live : machine.WorldPosition;
            string dropId = order.WorkOrderId + ":cargo:" + order.FetchCount.ToString(CultureInfo.InvariantCulture) + ":" + order.RetryCount.ToString(CultureInfo.InvariantCulture);
            // FG4-ECO-11：货舱里每一种施工材料按同一规则退回（废料与原来逐字相同：用原标识）。
            for (int k = 0; k < cargo.Length; k++)
            {
                CargoEntry c = cargo[k];
                if (c.Amount <= 0 || !IsBuildMaterial(c.ResourceType))
                {
                    continue;
                }
                string id = c.ResourceType == CampaignEconomyLedger.ResourceScrap ? dropId : dropId + ":" + c.ResourceType;
                if (dropOnly)
                {
                    DropForHaul(state, at, c.ResourceType, c.Amount, id);
                }
                else
                {
                    ReturnMaterials(state, at, c.ResourceType, c.Amount, id);
                }
            }
            Revision++;
        }

        /// <summary>返还 / 掉落的地面物标识：<paramref name="baseId"/> 还没被地上的物品占用就原样使用（旧存档与自检按它找得到），
        /// 否则追加 “#2、#3…” 直到不重复。地面物按标识去重（<see cref="HomeValleyCargo.SpawnGroundItem"/>），标识撞上时第二份会被吞掉。
        /// O(地面物数 × 撞号次数)，只在返还发生时。</summary>
        public static string FreshDropId(CampaignState state, string baseId)
        {
            string id = baseId;
            for (int n = 2; Taken(state, id); n++)
            {
                id = baseId + "#" + n.ToString(CultureInfo.InvariantCulture);
            }
            return id;
        }

        private static bool Taken(CampaignState state, string id)
        {
            GroundItemRecord[] items = state?.GroundItems;
            if (items == null)
            {
                return false;
            }
            for (int i = 0; i < items.Length; i++)
            {
                string sid = items[i]?.SalvageInstanceId;
                if (sid != null && sid.StartsWith(id, StringComparison.Ordinal)
                    && (sid.Length == id.Length || sid[id.Length] == ':' || sid[id.Length] == '/'))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 把 <paramref name="amount"/> 放到地上等机器搬（FGR-LOG-007“仓库满时变地面物，由机器之后搬运”）：废料按每趟搬运量
        /// （<see cref="CarryPerTrip"/>）拆成几份，每份生成一张返还搬运单——整份一次搬的话，超过仓库总容量的一大份永远等不到空位。
        /// 家园存不了的物品（流体 / 实体 / 表里没有的编号）整份落地、不生成搬运单；FG4-ECO-01 起物品表里的固体都能搬进仓库。返回实际落地的数量。
        /// </summary>
        public static int DropForHaul(CampaignState state, Vector2 at, string resourceType, int amount, string dropId)
        {
            if (state == null || amount <= 0)
            {
                return 0;
            }
            string baseId = FreshDropId(state, dropId);
            bool haulable = HomeValleyCargo.CanStore(resourceType);
            int chunk = haulable ? CarryPerTrip : amount;
            int left = amount;
            int dropped = 0;
            for (int part = 0; left > 0; part++)
            {
                int n = Math.Min(chunk, left);
                string id = part == 0 ? baseId : baseId + "/" + part.ToString(CultureInfo.InvariantCulture);
                GroundItemRecord drop = HomeValleyCargo.SpawnGroundItem(state, HomeValleyLayout.RegionId, at, resourceType, n, id);
                if (drop != null)
                {
                    dropped += n;
                    if (haulable)
                    {
                        HomeValleyWorkOrders.TryCreateHaulPool(state, drop.GroundItemId);
                    }
                }
                left -= n;
            }
            return dropped;
        }

        /// <summary>FG7-ENV-03 审查修复（P1）：一份要落地的物品（<see cref="DropForHaulBatch"/>）。</summary>
        public readonly struct HaulDrop
        {
            public readonly Vector2 At;
            public readonly string Resource;
            public readonly int Amount;
            public readonly string DropId;

            public HaulDrop(Vector2 at, string resource, int amount, string dropId)
            {
                At = at;
                Resource = resource;
                Amount = amount;
                DropId = dropId;
            }
        }

        /// <summary>
        /// FG7-ENV-03 审查修复（P1）：一批 <see cref="DropForHaul"/>（酸雨同一分钟摧毁多格传送带时用）。每份的结果与逐个调用相同——ID 撞号规则同 <see cref="FreshDropId"/>、
        /// 每趟一份、可入库的开系统返还搬运单；但 ID 查重用一张集合、地面物数组只追加一次、搬运单整批开一次（逐个调用每份都扫全部地面物与工单，几百份同时落地是平方级）。
        /// 返回落地的总件数。
        /// </summary>
        public static int DropForHaulBatch(CampaignState state, IReadOnlyList<HaulDrop> drops)
        {
            if (state == null || drops == null || drops.Count == 0)
            {
                return 0;
            }
            // FG11-E2E-01 修复轮 4：已有地面物的占用表改由地面物索引就地维护（原来每批按全部地面物重建、每个前缀分配子串，大批归零时每批 O(地面物总数)）；
            // 本批新占的另记一张小表，两张合起来与原先的整表同一结论。
            var taken = new HashSet<string>(StringComparer.Ordinal);
            var spawned = new List<GroundItemRecord>(drops.Count);
            var haul = new List<string>(drops.Count);
            int dropped = 0;
            int carry = CarryPerTrip;
            foreach (HaulDrop d in drops)
            {
                if (d.Amount <= 0 || string.IsNullOrEmpty(d.DropId))
                {
                    continue;
                }
                string baseId = d.DropId;
                for (int n = 2; taken.Contains(baseId) || HomeValleyCargo.IsDropIdTaken(state, baseId); n++)
                {
                    baseId = d.DropId + "#" + n.ToString(CultureInfo.InvariantCulture);
                }
                bool haulable = HomeValleyCargo.CanStore(d.Resource);
                int chunk = haulable ? carry : d.Amount;
                int left = d.Amount;
                for (int part = 0; left > 0; part++)
                {
                    int n = Math.Min(chunk, left);
                    string id = part == 0 ? baseId : baseId + "/" + part.ToString(CultureInfo.InvariantCulture);
                    var item = new GroundItemRecord
                    {
                        GroundItemId = "ground:" + id,
                        RegionId = HomeValleyLayout.RegionId,
                        Position = d.At,
                        ResourceType = d.Resource,
                        Amount = n,
                        SalvageInstanceId = id,
                    };
                    spawned.Add(item);
                    AddTakenPrefixes(taken, id);
                    dropped += n;
                    if (haulable)
                    {
                        haul.Add(item.GroundItemId);
                    }
                    left -= n;
                }
            }
            if (spawned.Count == 0)
            {
                return 0;
            }
            HomeValleyCargo.AppendGroundItems(state, spawned); // EMGR-GL-01：同一次整体换数组，顺带就地同步地面物索引
            HomeValleyWorkOrders.TryCreateHaulPools(state, haul);
            return dropped;
        }

        /// <summary>与 <see cref="Taken"/> 同一口径：已有 ID 本身与它在 ':' / '/' 前的每个前缀都算占用。</summary>
        private static void AddTakenPrefixes(HashSet<string> taken, string sid)
        {
            if (string.IsNullOrEmpty(sid))
            {
                return;
            }
            taken.Add(sid);
            for (int j = 0; j < sid.Length; j++)
            {
                if (sid[j] == ':' || sid[j] == '/')
                {
                    taken.Add(sid.Substring(0, j));
                }
            }
        }

        /// <summary>“缺料”原因码（materials:缺:库存）→ 玩家文字（右键虚影被拒时显示，与施工状态同一写法）。</summary>
        public static string DescribeMaterialsReason(string reason)
        {
            int need = 0;
            int stock = 0;
            string[] parts = reason != null ? reason.Substring(MaterialsReasonPrefix.Length).Split(':') : Array.Empty<string>();
            if (parts.Length > 0)
            {
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out need);
            }
            if (parts.Length > 1)
            {
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out stock);
            }
            string rt = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : CampaignEconomyLedger.ResourceScrap;
            return WaitingText(rt, need, stock);
        }

        /// <summary>
        /// FG4-E2E-01（DEBT-FG4ECO11-06）：带状态的版本。卡住的是废料以外的材料、库存为 0、但有一份正被系统返还搬运单搬回家园时
        /// （例如取着关键材料的机器途中阵亡、货掉在地上），写“机器正在搬回”（与 <see cref="DescribeStatus(CampaignState, WorkOrderRecord)"/> 同一文本键），
        /// 不再提示“去打首领”。工单面板、右键被拒的说明都走这里，与施工队列、悬停同一口径。O(工作单数)，只在显示原因时调用。
        /// </summary>
        public static string DescribeMaterialsReason(CampaignState state, string reason)
        {
            int need = 0;
            int stock = 0;
            string[] parts = reason != null && reason.StartsWith(MaterialsReasonPrefix, StringComparison.Ordinal) ? reason.Substring(MaterialsReasonPrefix.Length).Split(':') : Array.Empty<string>();
            if (parts.Length > 0)
            {
                int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out need);
            }
            if (parts.Length > 1)
            {
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out stock);
            }
            string rt = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : CampaignEconomyLedger.ResourceScrap;
            if (state != null && stock <= 0 && rt != CampaignEconomyLedger.ResourceScrap)
            {
                int returning = HomeValleyWorkOrders.ReturningAmount(state, rt);
                if (returning > 0 && Economy.ItemCatalog.TryGetByResource(rt, out Economy.ItemDef item))
                {
                    return GameText.Format("build.status.waiting_item_returning", item.Name, need.ToString(CultureInfo.InvariantCulture),
                        returning.ToString(CultureInfo.InvariantCulture));
                }
            }
            return WaitingText(rt, need, stock);
        }

        /// <summary>“等待材料”的玩家文字：废料沿用原写法；其余材料写明从哪儿来（物品表的来源，关键材料写哪个首领给出，B06）。</summary>
        public static string WaitingText(string resourceType, int need, int stock)
        {
            if (resourceType == CampaignEconomyLedger.ResourceScrap || !Economy.ItemCatalog.TryGetByResource(resourceType, out Economy.ItemDef item))
            {
                return GameText.Format("build.status.waiting_materials", MaterialName(CampaignEconomyLedger.ResourceScrap),
                    need.ToString(CultureInfo.InvariantCulture), stock.ToString(CultureInfo.InvariantCulture));
            }
            return GameText.Format("build.status.waiting_item", item.Name, need.ToString(CultureInfo.InvariantCulture), stock.ToString(CultureInfo.InvariantCulture),
                Economy.BuildMaterials.SourceOf(item));
        }

        /// <summary>最近一次返还里入库 / 留在地上的数量（自检与状态行读）。</summary>
        public static int LastReturnedStored { get; private set; }
        public static int LastReturnedGrounded { get; private set; }

        /// <summary>
        /// 全额返还（FGR-LOG-007）：先入库（仓库有多少空间放多少），放不下的在 <paramref name="at"/> 变成地面物，并生成搬运单——
        /// 仓库腾出空间后由空闲机器搬走（仓满时搬运单等待，不占机器）。FG4-ECO-01 起物品表里的固体按各自的容量入库；
        /// 家园存不了的（表里没有的编号）一律留在地上（不消失）。<paramref name="dropId"/> 是这一份返还的唯一标识（同一标识只生成一次地面物）。
        /// </summary>
        public static void ReturnMaterials(CampaignState state, Vector2 at, string resourceType, int amount, string dropId)
        {
            LastReturnedStored = 0;
            LastReturnedGrounded = 0;
            if (state == null || amount <= 0)
            {
                return;
            }
            // 审查修复（FGR-LOG-006 / 007）：返还标识必须在地面上唯一——地面物按标识去重，同一标识的第二份会被当成“已经生成过”吞掉
            // （战略暂停中连续两次逐格取消传送带虚影、仓库满时就会发生）。标识已被占用时追加序号，不依赖时钟。
            dropId = FreshDropId(state, dropId);
            int fit = HomeValleyCargo.CanStore(resourceType)
                ? Math.Min(amount, HomeValleyCargo.GetAvailableSpace(state, resourceType))
                : 0;
            if (fit > 0)
            {
                GroundItemRecord stored = HomeValleyCargo.SpawnGroundItem(state, HomeValleyLayout.RegionId, at, resourceType, fit, dropId + ":in");
                HomeValleyCargo.HaulTicket ticket = stored != null ? HomeValleyCargo.TryReserveHaul(state, stored.GroundItemId) : null;
                if (ticket != null && HomeValleyCargo.CommitHaul(state, ticket).Success)
                {
                    LastReturnedStored = fit;
                }
                else
                {
                    // 不应发生（容量刚查过）：CommitHaul 失败时已把这一份放回地面（同一标识），按地面物处理。
                    GroundItemRecord back = HomeValleyCargo.FindGroundItemBySalvageId(state, dropId + ":in");
                    if (back != null)
                    {
                        LastReturnedGrounded += back.Amount;
                        HomeValleyWorkOrders.TryCreateHaulPool(state, back.GroundItemId);
                    }
                }
            }
            int rest = amount - fit;
            if (rest > 0)
            {
                LastReturnedGrounded += DropForHaul(state, at, resourceType, rest, dropId);
            }
            if (LastReturnedGrounded <= 0)
            {
                return;
            }
            int grounded = LastReturnedGrounded;
            string what = MaterialName(resourceType);
            GameLogic.Notifications.NotificationCenter.Post("storage_full",
                GameText.Format("build.return.grounded", what, grounded.ToString(CultureInfo.InvariantCulture)), new Vector3(at.x, 0f, at.y));
        }

        // ── 施工进度（由 HomeValleyWorkOrders.TickTimedWork 调用）──────────────────────

        public enum ProgressResult : byte
        {
            Working,
            /// <summary>已到的材料用完了，还没建完：回仓库再取一趟（库存为 0 就等待材料）。</summary>
            NeedMaterials,
            Complete,
            /// <summary>现场已经不在了（规划被取消）。</summary>
            SiteGone,
            /// <summary>传送带：身边的格子建完了，下一格离得远——机器带着这张施工单走到下一格（已到现场的材料留在规划里）。</summary>
            MoveOn,
            /// <summary>FG-GAP-270：规划格被固态斑块 / 残骸 / 熔坑占据，挂起该格与施工单（不静默作废），待清除后恢复施工。</summary>
            BlockedByPersist,
        }

        /// <summary>推进一个施工单 <paramref name="dt"/> 游戏秒：进度不超过已到材料允许的上限；传送带按路径顺序一格一格建成、进内核。</summary>
        internal static ProgressResult TickProgress(CampaignState state, WorkOrderRecord order, float dt)
        {
            if (IsBeltPlan(order.TargetId))
            {
                return TickBeltPlan(state, order, dt);
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            if (b == null)
            {
                return ProgressResult.SiteGone;
            }
            float duration = Mathf.Max(0.01f, order.Duration);
            // FG4-ECO-11：进度按每种材料“已到 / 所需”里最小的那个封顶（缺哪种都建不完；只要废料的建筑与原来逐字相同）。
            float cap = duration * DeliveredFraction(b);
            order.Progress = Mathf.Min(order.Progress + dt, cap);
            if (order.Progress >= duration - 1e-4f)
            {
                return ProgressResult.Complete;
            }
            if (order.Progress >= cap - 1e-4f && (b.ConstructionDelivered < b.ConstructionRequired || ExtraStillNeeded(b) > 0))
            {
                return ProgressResult.NeedMaterials;
            }
            return ProgressResult.Working;
        }

        /// <summary>建筑虚影的材料完成度：废料与每种额外材料“已到 / 所需”的最小值（都不要材料 = 1）。</summary>
        public static float DeliveredFraction(BuildingRecord b)
        {
            if (b == null)
            {
                return 0f;
            }
            float f = b.ConstructionRequired <= 0 ? 1f : Mathf.Clamp01((float)b.ConstructionDelivered / b.ConstructionRequired);
            int n = Economy.BuildMaterials.SiteCount(b);
            for (int i = 0; i < n; i++)
            {
                if (b.ExtraRequired[i] > 0)
                {
                    f = Mathf.Min(f, Mathf.Clamp01((float)b.ExtraDelivered[i] / b.ExtraRequired[i]));
                }
            }
            return f;
        }

        private static ProgressResult TickBeltPlan(CampaignState state, WorkOrderRecord order, float dt)
        {
            PlannedBeltRecord p = FindPlan(state, order.TargetId);
            if (p == null)
            {
                return ProgressResult.SiteGone;
            }
            // FG3-LOG-04：地下传送带两端一起建成——一次施工单位 = 两端的材料与两格的工时；其余每格一个单位。
            int unitCells = IsUnderground(p) ? 2 : 1;
            int unitCost = p.ScrapPerCell * unitCells;
            float sec = (p.Roof ? Env.RoofService.SecondsPerBlock : BeltSecondsPerCell) * unitCells;
            order.Duration = sec;
            int next = NextUnbuilt(p);
            if (next < 0)
            {
                return ProgressResult.Complete;
            }
            if (p.Delivered < unitCost)
            {
                return ProgressResult.NeedMaterials;
            }
            order.Progress += dt;
            bool builtOne = false;
            while (next >= 0 && order.Progress >= sec - 1e-4f && p.Delivered >= unitCost)
            {
                // 审查修复：机器只在身边施工——下一格离它超过交互距离，就先走过去（已到现场的材料跟着这张施工单，不重新取料）。
                // 每次到达至少建一格，保证即使位置查不到（服务层自检的瞬时到达）也一定有进展。
                if (builtOne && !WithinBuildReach(order, p, next))
                {
                    return ProgressResult.MoveOn;
                }
                // FG-GAP-270：规划格上后来落了固态斑块 / 残骸 / 熔坑时不静默作废——保持规划格与现场材料原样，挂起施工单并可选联动清除工作单。
                if (IsBeltCellBlockedByPersist(p, next, unitCells, out GridCell preBlocked))
                {
                    order.Progress = Mathf.Min(order.Progress, sec);
                    QueueLinkedSiteClear(state, preBlocked);
                    return ProgressResult.BlockedByPersist;
                }
                order.Progress = Mathf.Max(0f, order.Progress - sec);
                if (!CommitBeltCell(state, p, next, out bool blockedByPersist, out GridCell commitBlocked))
                {
                    if (blockedByPersist)
                    {
                        order.Progress = sec;
                        QueueLinkedSiteClear(state, commitBlocked);
                        return ProgressResult.BlockedByPersist;
                    }
                    // 非场地物原因（如管线流体冲突、升级目标已被拆除）无法铺设——这一格（地下传送带是两端）作废，它的材料留在现场给下一格用。
                    for (int k = 0; k < unitCells && next + k < p.CellState.Length; k++)
                    {
                        p.CellState[next + k] = 2;
                        if (!p.Roof) // FG7-ENV-03：顶棚规划不占格网，不能清别人的规划标记
                        {
                            ClearPlannedMarker(HomeGridService.MapFor(state), new GridCell(p.Xs[next + k], p.Ys[next + k]));
                        }
                    }
                }
                else
                {
                    p.Delivered -= unitCost;
                    RecordBuilt(state, unitCost);
                    builtOne = true;
                }
                next = NextUnbuilt(p);
            }
            if (next < 0)
            {
                return ProgressResult.Complete;
            }
            if (builtOne && p.Delivered >= unitCost && !WithinBuildReach(order, p, next))
            {
                return ProgressResult.MoveOn;
            }
            if (p.Delivered < unitCost)
            {
                order.Progress = Mathf.Min(order.Progress, sec);
                return ProgressResult.NeedMaterials;
            }
            return ProgressResult.Working;
        }

        /// <summary>传送带施工的“身边”：机器与这一格的距离不超过交互距离（<see cref="RegionInteractionSystem.InteractRange"/>）。
        /// 查不到机器位置时按“在身边”处理（不因为缺位置卡住施工）。</summary>
        private static bool WithinBuildReach(WorkOrderRecord order, PlannedBeltRecord p, int cell)
        {
            if (order.AssignedMachineLogicId <= 0 || !MachineRegistry.TryGetRecord(order.AssignedMachineLogicId, out MachineRecord m))
            {
                return true;
            }
            Vector2 at = MachineRegistry.TryGetLivePosition(m.LogicId, out Vector2 live) ? live : m.WorldPosition;
            Vector2 site = new Vector2(p.Xs[cell], p.Ys[cell]);
            return (at - site).sqrMagnitude <= RegionInteractionSystem.InteractRange * RegionInteractionSystem.InteractRange;
        }

        private static int NextUnbuilt(PlannedBeltRecord p)
        {
            for (int i = 0; i < p.CellState.Length; i++)
            {
                if (p.CellState[i] == 0)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>FG-GAP-270：检查传送带 / 管线规划的第 <paramref name="index"/> 个施工单位是否被残骸 / 固态斑块 / 熔坑占据。</summary>
        private static bool IsBeltCellBlockedByPersist(PlannedBeltRecord p, int index, int unitCells, out GridCell blockedCell)
        {
            blockedCell = default;
            if (p == null || p.Roof || p.Upgrade || p.Xs == null || p.Ys == null)
            {
                return false;
            }
            for (int k = 0; k < unitCells && index + k < p.Xs.Length; k++)
            {
                int x = p.Xs[index + k];
                int y = p.Ys[index + k];
                if (Emergence.SitePersistService.PersistAtCell(x, y) || Emergence.SitePersistService.PitAtCell(x, y))
                {
                    blockedCell = new GridCell(x, y);
                    return true;
                }
            }
            return false;
        }

        /// <summary>FG-GAP-270：检查一张传送带 / 管线施工单的下一个待建格是否仍被场地物占据（供等待恢复与手动指派复检）。</summary>
        public static bool IsNextBeltCellBlockedByPersist(CampaignState state, WorkOrderRecord order, out GridCell blockedCell)
        {
            blockedCell = default;
            if (state == null || order == null || !IsBeltPlan(order.TargetId))
            {
                return false;
            }
            PlannedBeltRecord p = FindPlan(state, order.TargetId);
            if (p == null)
            {
                return false;
            }
            int next = NextUnbuilt(p);
            if (next < 0)
            {
                return false;
            }
            return IsBeltCellBlockedByPersist(p, next, IsUnderground(p) ? 2 : 1, out blockedCell);
        }

        /// <summary>FG-GAP-270：可选自动联动——若开启 <see cref="AutoQueueClearOnBeltBlocked"/>，为阻塞格上的残骸 / 固态斑块 / 熔坑排队清除工作单（已有单不重复下）。</summary>
        private static void QueueLinkedSiteClear(CampaignState state, GridCell blockedCell)
        {
            if (!AutoQueueClearOnBeltBlocked || state == null)
            {
                return;
            }
            var items = new List<BinGames.Sim.Combat.EmgPersistItem>(4);
            Emergence.SitePersistService.CollectInBox(state, blockedCell, blockedCell, items);
            foreach (BinGames.Sim.Combat.EmgPersistItem it in items)
            {
                string target = Emergence.SitePersistService.TargetOf(it.Kind, it.Id);
                if (Emergence.SitePersistService.ActiveOrder(state, target) == null)
                {
                    Emergence.SitePersistService.OrderClear(state, target);
                }
            }
        }

        /// <summary>FG-GAP-270：规划格因场地物阻塞挂起时发送一条可定位通知。</summary>
        internal static void NotifyBlockedByPersist(CampaignState state, WorkOrderRecord order, GridCell cell)
        {
            GameLogic.Notifications.NotificationCenter.Post("construction_waiting",
                GameText.Format("build.notify.blocked_persist", HomeValleyWorkOrders.DescribeTarget(state, order),
                    cell.X.ToString(CultureInfo.InvariantCulture), cell.Y.ToString(CultureInfo.InvariantCulture)),
                new Vector3(cell.X, 0f, cell.Y));
            Revision++;
        }

        private static bool CommitBeltCell(CampaignState state, PlannedBeltRecord p, int i, out bool blockedByPersist, out GridCell blockedCell)
        {
            blockedByPersist = false;
            blockedCell = default;
            if (p.Upgrade)
            {
                return CommitUpgradeCell(state, p, i);
            }
            if (p.PipePiece > 0)
            {
                return CommitPipeCell(state, p, i, out blockedByPersist, out blockedCell);
            }
            if (p.Roof)
            {
                return Env.RoofService.CommitBlock(state, p, i); // FG7-ENV-03：一块顶棚建成
            }
            var cell = new GridCell(p.Xs[i], p.Ys[i]);
            HomeGridMap map = HomeGridService.MapFor(state);
            ushort marker = map.GetBelt(cell);
            map.SetBelt(cell, 0);
            BeltOpResult r;
            switch ((BeltNodeKind)p.NodeKind)
            {
                case BeltNodeKind.Splitter:
                case BeltNodeKind.Merger:
                    // FG3-LOG-04：分流器 / 合流器建成后按规划里的设置（新放 = 默认；被摧毁的虚影 = 原设置）。
                    r = BeltNetworkService.TryPlaceNode(state, cell, (BeltDir)p.Dirs[i], p.Tier, (BeltNodeKind)p.NodeKind);
                    if (r.Ok)
                    {
                        ApplyNodeSettings(state, p, cell);
                    }
                    break;
                case BeltNodeKind.UndergroundIn:
                {
                    // FG3-LOG-04：地下传送带两端一起建成（Xs / Ys = [入口, 出口]）；出口格的规划标记也先放开。
                    if (p.Xs.Length < 2 || i != 0)
                    {
                        r = BeltOpResult.Kernel(BeltResult.InvalidArgument);
                        break;
                    }
                    var exit = new GridCell(p.Xs[1], p.Ys[1]);
                    ushort exitMarker = map.GetBelt(exit);
                    map.SetBelt(exit, 0);
                    int distance = Math.Abs(p.Xs[1] - p.Xs[0]) + Math.Abs(p.Ys[1] - p.Ys[0]);
                    r = BeltNetworkService.TryPlaceUnderground(state, cell, (BeltDir)p.Dirs[0], p.Tier, distance);
                    if (!r.Ok)
                    {
                        map.SetBelt(exit, exitMarker);
                    }
                    else
                    {
                        p.CellState[1] = 1;
                    }
                    break;
                }
                default:
                    r = BeltNetworkService.TryPlace(state, cell, (BeltDir)p.Dirs[i], p.Tier);
                    break;
            }
            if (!r.Ok)
            {
                map.SetBelt(cell, marker);
                if (r.Grid != null && (r.Grid.Has(GridBlockReason.PersistItem) || r.Grid.Has(GridBlockReason.MeltPit)))
                {
                    blockedByPersist = true;
                    blockedCell = IsBeltCellBlockedByPersist(p, i, IsUnderground(p) ? 2 : 1, out GridCell exact) ? exact : cell;
                }
                return false;
            }
            p.CellState[i] = 1;
            Revision++;
            return true;
        }

        /// <summary>
        /// FG3-LOG-05：管线层的规划一格建成——放开规划标记后走正式入口 <see cref="PipeNetworkService.TryPlace"/>（格网规则 + 流体规则）。
        /// 规划到建成之间别处的网络可能已经换了流体（例如这段管线两头各接上了水与原油）：这时这一格建不成，发“失败”通知写明是哪两种流体，
        /// 这一格作废（它的材料留在现场给下一格，最后多出来的全额退回，见 <see cref="OnSiteCompleted"/>）。
        /// </summary>
        private static bool CommitPipeCell(CampaignState state, PlannedBeltRecord p, int i, out bool blockedByPersist, out GridCell blockedCell)
        {
            blockedByPersist = false;
            blockedCell = default;
            var cell = new GridCell(p.Xs[i], p.Ys[i]);
            HomeGridMap map = HomeGridService.MapFor(state);
            ushort marker = map.GetPipe(cell);
            map.SetPipe(cell, 0);
            var kind = (PipePieceKind)Math.Max(0, Math.Min((int)PipePieceKind.Underground, p.PipePiece - 1));
            PipeOpResult r = PipeNetworkService.TryPlace(state, cell, kind, p.Tier, p.Dirs[i]);
            if (!r.Ok)
            {
                map.SetPipe(cell, marker);
                if (r.Grid != null && (r.Grid.Has(GridBlockReason.PersistItem) || r.Grid.Has(GridBlockReason.MeltPit)))
                {
                    blockedByPersist = true;
                    blockedCell = cell;
                    return false;
                }
                if (r.Code == PipeResult.FluidConflict)
                {
                    GameLogic.Notifications.NotificationCenter.Post("failure",
                        GameText.Format("logistics.pipe.commit_conflict", cell.X, cell.Y, r.Args.Length > 0 ? r.Args[0] : string.Empty, r.Args.Length > 1 ? r.Args[1] : string.Empty),
                        new Vector3(cell.X, 0f, cell.Y));
                }
                else if (r.Code == PipeResult.ValveChained)
                {
                    GameLogic.Notifications.NotificationCenter.Post("failure",
                        GameText.Format("logistics.pipe.commit_failed", cell.X, cell.Y, r.Describe()), new Vector3(cell.X, 0f, cell.Y));
                }
                LastPipeCommitFailure = r.Describe();
                return false;
            }
            if (p.PipeSettings != 0 && (kind == PipePieceKind.Tank || kind == PipePieceKind.Valve))
            {
                // FG3-LOG-07：粘贴 / 吸管带过来的储罐模式、优先级、阀门开关，建成那一刻生效。
                Grid.PlanSettings.ApplyToPiece(state, cell, kind == PipePieceKind.Tank ? Grid.PlanEntryKind.Tank : Grid.PlanEntryKind.Valve, p.PipeSettings, 0, 0);
            }
            p.CellState[i] = 1;
            Revision++;
            return true;
        }

        /// <summary>
        /// FG3-LOG-07：升级规划的一格（地下传送带是整条）改成新等级。格子上已经不是升级前的那件（被拆了、换了别的、已经是新等级）时建不成：
        /// 这一格作废，它的差额材料留在现场给下一格，最后多出来的全额退回（<see cref="OnSiteCompleted"/>）。
        /// </summary>
        private static bool CommitUpgradeCell(CampaignState state, PlannedBeltRecord p, int i)
        {
            var cell = new GridCell(p.Xs[i], p.Ys[i]);
            if (p.PipePiece > 0)
            {
                if (IsPipeUndergroundPlan(p))
                {
                    // FG4-ECO-10（DEBT-FG4ECO04-05）：地下管线一对一份（[这一口, 配对的那一口]），在第一口一起改等级；配对已经变了（另一口被拆 / 换了）就建不成。
                    if (i != 0 || p.Xs.Length < 2 || !PipeNetworkService.TryGetPiece(cell, out PipePieceKind uk, out int ut) || uk != PipePieceKind.Underground || ut != p.FromTier
                        || !PipeNetworkService.Kernel.TryGetCellInfo(cell.X, cell.Y, out PipeCellInfo ui) || !ui.UndergroundLinked
                        || ui.PartnerX != p.Xs[1] || ui.PartnerY != p.Ys[1]
                        || !PipeNetworkService.TrySetUndergroundTier(state, cell, p.Tier).Ok)
                    {
                        return false;
                    }
                    p.CellState[0] = 1;
                    p.CellState[1] = 1;
                    Revision++;
                    return true;
                }
                if (!PipeNetworkService.TryGetPiece(cell, out PipePieceKind pk, out int pt) || pk != PipePieceKind.Pipe || pt != p.FromTier
                    || !PipeNetworkService.TrySetTier(state, cell, p.Tier).Ok)
                {
                    return false;
                }
                p.CellState[i] = 1;
                Revision++;
                return true;
            }
            if (!BeltNetworkService.TryGetPiece(cell, out BeltNodeKind kind, out int tier) || tier != p.FromTier)
            {
                return false;
            }
            bool under = IsUnderground(p);
            if (under ? kind != BeltNodeKind.UndergroundIn || i != 0 || p.Xs.Length < 2 : kind != BeltNodeKind.Belt)
            {
                return false;
            }
            if (!BeltNetworkService.TrySetTier(state, cell, p.Tier).Ok)
            {
                return false;
            }
            if (under)
            {
                HomeGridService.MapFor(state).SetBelt(new GridCell(p.Xs[1], p.Ys[1]), (ushort)(p.Tier + 1)); // 出口格的格网层也换成新等级
                p.CellState[1] = 1;
            }
            p.CellState[i] = 1;
            Revision++;
            return true;
        }

        /// <summary>FG3-LOG-05：最近一次管线虚影建不成的原因（自检读）。</summary>
        public static string LastPipeCommitFailure { get; private set; }

        /// <summary>这份规划占的是管线层（FG3-LOG-05）还是传送带层。</summary>
        public static bool IsPipePlan(PlannedBeltRecord p) => p != null && p.PipePiece > 0;

        private static ushort PlannedMarker(PlannedBeltRecord p) => (ushort)(PlannedBeltFlag | (p.Tier + 1));

        private static void SetPlannedMarker(HomeGridMap map, PlannedBeltRecord p, GridCell cell)
        {
            if (IsPipePlan(p))
            {
                map.SetPipe(cell, PlannedMarker(p));
            }
            else
            {
                map.SetBelt(cell, PlannedMarker(p));
            }
        }

        /// <summary>FG3-LOG-04：这份规划是不是地下传送带（两端一起建、一起取消）。</summary>
        public static bool IsUnderground(PlannedBeltRecord p) => p != null && p.NodeKind == (int)BeltNodeKind.UndergroundIn;

        /// <summary>FG4-ECO-10：一对地下管线口的升级规划（施工单按两口算时长）。</summary>
        public static bool IsPipeUndergroundPlan(PlannedBeltRecord p) => p != null && p.PipePiece == (int)PipePieceKind.Underground + 1;

        /// <summary>FG3-LOG-04：把规划里记的节点设置写进刚建成的分流器 / 合流器（0 = 默认）。</summary>
        private static void ApplyNodeSettings(CampaignState state, PlannedBeltRecord p, GridCell cell)
        {
            if (p.NodeKind == (int)BeltNodeKind.Splitter)
            {
                int rl = Math.Max(1, Math.Min(BeltConst.RatioMax, p.RatioL));
                int rr = Math.Max(1, Math.Min(BeltConst.RatioMax, p.RatioR));
                BeltNetworkService.TrySetSplitter(state, cell, rl, rr, (BeltSide)Math.Max(0, Math.Min(2, p.PriorityOut)),
                    (ushort)Math.Max(0, Math.Min(ushort.MaxValue, p.FilterL)), (ushort)Math.Max(0, Math.Min(ushort.MaxValue, p.FilterR)));
            }
            else if (p.NodeKind == (int)BeltNodeKind.Merger && p.PriorityIn != 0)
            {
                BeltNetworkService.TrySetMergerPriority(state, cell, (BeltSide)Math.Max(0, Math.Min(2, p.PriorityIn)));
            }
        }

        /// <summary>
        /// FG4-ECO-08 审查修复（FGR-ECO-050“统计只计创造与销毁”）：施工材料真正变成建筑 / 传送带格 / 管线件的那一刻记为消耗。
        /// 取料、运到现场、取消 / 撤销 / 现场被毁时退回都只是搬运，不计。O(1)，与建筑数无关。
        /// </summary>
        public static void RecordBuilt(CampaignState state, int scrapUsed)
        {
            if (scrapUsed > 0)
            {
                Economy.ProductionStats.RecordResource(state, CampaignEconomyLedger.ResourceScrap, scrapUsed, produced: false);
            }
        }

        /// <summary>FG4-ECO-08 审查修复：拆除全额返还的造价记为产出（与 <see cref="RecordBuilt"/> 对称：建成算消耗、拆回算产出）。
        /// 建筑内部缓存的物品退回仓库只是搬运，不走这里。</summary>
        public static void RecordDemolishRefund(CampaignState state, int scrapRefunded)
        {
            if (scrapRefunded > 0)
            {
                Economy.ProductionStats.RecordResource(state, CampaignEconomyLedger.ResourceScrap, scrapRefunded, produced: true);
            }
        }

        /// <summary>现场建完：建筑记下投入并清掉施工字段；传送带规划从存档移除。</summary>
        internal static void OnSiteCompleted(CampaignState state, WorkOrderRecord order, BuildingRecord building)
        {
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p != null)
                {
                    if (p.Delivered > 0)
                    {
                        // 有格子作废（不应发生）时多出来的材料退回，不丢。
                        ReturnMaterials(state, SitePosition(state, order), CampaignEconomyLedger.ResourceScrap, p.Delivered, order.WorkOrderId + ":leftover");
                        p.Delivered = 0;
                    }
                    RemovePlan(state, p);
                }
                return;
            }
            if (building != null)
            {
                RecordBuilt(state, building.ConstructionDelivered);
                building.InvestedScrap = Math.Max(building.InvestedScrap, building.ConstructionRequired);
                building.ConstructionRequired = 0;
                building.ConstructionDelivered = 0;
                InvestExtras(state, building, building);
            }
            Revision++;
        }

        /// <summary>
        /// FG4-ECO-11：虚影 <paramref name="site"/> 已到的额外材料真正建进 <paramref name="into"/>（新建 = 同一条记录；升级 = 原建筑）：记为消耗（统计），
        /// 并进投入账（拆除全额退回）；虚影的额外材料字段清空。
        /// </summary>
        internal static void InvestExtras(CampaignState state, BuildingRecord site, BuildingRecord into)
        {
            int n = Economy.BuildMaterials.SiteCount(site);
            for (int i = 0; i < n; i++)
            {
                int amount = site.ExtraDelivered[i];
                if (amount <= 0)
                {
                    continue;
                }
                if (Economy.ItemCatalog.TryGetByResource(site.ExtraMaterialIds[i], out Economy.ItemDef item))
                {
                    Economy.ProductionStats.RecordUnits(state, item, amount, produced: false);
                }
                Economy.BuildMaterials.AddInvested(into, site.ExtraMaterialIds[i], amount);
            }
            site.ExtraMaterialIds = null;
            site.ExtraRequired = null;
            site.ExtraDelivered = null;
        }

        /// <summary>FG4-ECO-11：虚影已到的额外材料全额退回（取消 / 原建筑没了），已到清零。</summary>
        internal static void RefundExtras(CampaignState state, BuildingRecord site, Vector2 at, string dropId)
        {
            int n = Economy.BuildMaterials.SiteCount(site);
            for (int i = 0; i < n; i++)
            {
                if (site.ExtraDelivered[i] > 0)
                {
                    ReturnMaterials(state, at, site.ExtraMaterialIds[i], site.ExtraDelivered[i], dropId + ":" + site.ExtraMaterialIds[i]);
                    site.ExtraDelivered[i] = 0;
                }
            }
        }

        // ── 取消与摧毁 ───────────────────────────────────────────────────────────

        /// <summary>
        /// 取消施工（玩家在拆除模式里取消规划 / 施工单被取消）：已运到现场的材料全额退回（FGR-LOG-006“已经预留的材料全额退回”），
        /// 传送带规划里还没建成的格子一并取消（已经建成的格子是真正的传送带，留着）。机器货舱里的那一趟由调用方先退。
        /// </summary>
        internal static void OnSiteCancelled(CampaignState state, WorkOrderRecord order)
        {
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p == null)
                {
                    return;
                }
                HomeGridMap map = HomeGridService.MapFor(state);
                Vector2 at = SitePosition(state, order);
                for (int i = 0; i < p.CellState.Length; i++)
                {
                    if (p.CellState[i] == 0)
                    {
                        p.CellState[i] = 2;
                        if (!p.Roof)
                        {
                            ClearPlannedMarker(map, new GridCell(p.Xs[i], p.Ys[i]));
                        }
                    }
                }
                if (p.Delivered > 0)
                {
                    ReturnMaterials(state, at, CampaignEconomyLedger.ResourceScrap, p.Delivered, order.WorkOrderId + ":refund");
                    p.Delivered = 0;
                }
                RemovePlan(state, p);
                return;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            if (b != null && b.ConstructionDelivered > 0)
            {
                ReturnMaterials(state, b.Position, CampaignEconomyLedger.ResourceScrap, b.ConstructionDelivered, order.WorkOrderId + ":refund");
                b.ConstructionDelivered = 0;
            }
            if (b != null)
            {
                RefundExtras(state, b, b.Position, order.WorkOrderId + ":refund"); // FG4-ECO-11：额外材料（关键材料回核心保管库）同样全额退回。
            }
            Revision++;
        }

        /// <summary>最近一次施工现场被摧毁时掉落 / 留在现场的材料（自检读）。</summary>
        public static int LastDestroyedDropped { get; private set; }
        public static int LastDestroyedKept { get; private set; }

        /// <summary>
        /// FG03 负向“施工中的建筑被突袭摧毁”：已消耗的材料按进度比例掉落为地面物（机器之后搬回仓库），没消耗的留在现场，虚影保留、进度归零，
        /// 施工单回到待分配池（正在干活的机器放下这单，货舱里的材料退回）。返回 false = 不是施工中的虚影。
        /// 家园突袭的伤害结算（FG6-DEF-05）打到虚影时调用本入口；目前家园还没有会打虚影的敌人，由自检直接驱动（见 ADR-LOG-002）。
        /// </summary>
        public static bool OnSiteDestroyed(CampaignState state, string buildingId)
        {
            LastDestroyedDropped = 0;
            LastDestroyedKept = 0;
            BuildingRecord b = FindSiteBuilding(state, buildingId);
            if (b == null || !HomeValleyController.IsPlannedGhost(b) || HomeGridService.IsRelocationGhost(b))
            {
                return false;
            }
            WorkOrderRecord order = HomeValleyWorkOrders.FindActiveBuild(state, buildingId);
            float fraction = order != null && order.Duration > 0f ? Mathf.Clamp01(order.Progress / order.Duration) : 0f;
            int consumed = Math.Min(b.ConstructionDelivered, Mathf.FloorToInt(b.ConstructionRequired * fraction));
            if (consumed > 0)
            {
                string dropId = buildingId + ":wreck:" + (order?.WorkOrderId ?? "none") + ":" + (order?.FetchCount ?? 0).ToString(CultureInfo.InvariantCulture);
                DropForHaul(state, b.Position, CampaignEconomyLedger.ResourceScrap, consumed, dropId);
            }
            b.ConstructionDelivered -= consumed;
            // FG4-ECO-11：额外材料同一比例——已消耗的掉落为地面物（机器之后搬回；关键材料不会消失），没消耗的留在现场。
            int extraKept = 0;
            int en = Economy.BuildMaterials.SiteCount(b);
            for (int i = 0; i < en; i++)
            {
                int used = Math.Min(b.ExtraDelivered[i], Mathf.FloorToInt(b.ExtraRequired[i] * fraction));
                if (used > 0)
                {
                    DropForHaul(state, b.Position, b.ExtraMaterialIds[i], used,
                        buildingId + ":wreck:" + (order?.WorkOrderId ?? "none") + ":" + (order?.FetchCount ?? 0).ToString(CultureInfo.InvariantCulture) + ":" + b.ExtraMaterialIds[i]);
                    b.ExtraDelivered[i] -= used;
                    consumed += used;
                }
                extraKept += b.ExtraDelivered[i];
            }
            b.ConstructionState = b.ConstructionDelivered > 0 || extraKept > 0 ? BuildingConstructionState.Building : BuildingConstructionState.Planned;
            BuildingVisualFeed.Mark(b);
            LastDestroyedDropped = consumed;
            LastDestroyedKept = b.ConstructionDelivered + extraKept;
            if (order != null)
            {
                HomeValleyWorkOrders.ResetForRebuild(state, order);
            }
            GameLogic.Notifications.NotificationCenter.Post("failure",
                GameText.Format("build.site.destroyed", HomeGridService.DisplayName(b.BuildingTypeId), consumed.ToString(CultureInfo.InvariantCulture)),
                new Vector3(b.Position.x, 0f, b.Position.y));
            Revision++;
            return true;
        }

        // ── 传送带规划（DEBT-FG3LOG01-01）──────────────────────────────────────────

        /// <summary>
        /// 按已校验过的拖拽规划放下传送带虚影：记一份规划（格、朝向、等级、单价），占住格网传送带层（标记位），生成一张施工单（先去仓库取料）。
        /// 不扣材料；材料不够也能放（虚影等材料）。调用方已经保证逐格合法、没超长、已解锁。
        /// </summary>
        public static string PlanBelts(CampaignState state, BeltPathPlan plan)
        {
            GridState grid = state.Grid;
            string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
            grid.NextBeltPlanSerial++;
            int n = plan.Cells.Count;
            var rec = new PlannedBeltRecord
            {
                PlanId = planId,
                Tier = plan.Tier,
                ScrapPerCell = Math.Max(0, plan.ScrapPerCell),
                Xs = new int[n],
                Ys = new int[n],
                Dirs = new int[n],
                CellState = new int[n],
                Delivered = 0,
                // FG3-LOG-04：放的是什么（传送带 / 分流器 / 合流器 / 地下传送带）；节点的设置取默认（1:1、不设优先口、全部物品）。
                NodeKind = plan.IsPipe ? 0 : (int)plan.Kind,
                RatioL = 1,
                RatioR = 1,
                // FG3-LOG-05：管线层的规划（管线 / 泵 / 储罐 / 阀门）占格网管线层。
                PipePiece = plan.IsPipe ? (int)plan.Pipe + 1 : 0,
                PipeFluid = plan.IsPipe ? plan.PipeFluid : 0,
            };
            HomeGridMap map = HomeGridService.MapFor(state);
            for (int i = 0; i < n; i++)
            {
                rec.Xs[i] = plan.Cells[i].X;
                rec.Ys[i] = plan.Cells[i].Y;
                rec.Dirs[i] = (int)plan.Dirs[i];
                SetPlannedMarker(map, rec, plan.Cells[i]);
            }
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            grid.PlannedBelts = next;
            HomeValleyWorkOrders.CreateConstructionOrder(state, BeltPlanPrefix + planId, rec.ScrapPerCell * n, BeltSecondsPerCell * (IsUnderground(rec) ? 2 : 1));
            Revision++;
            return planId;
        }

        private static void RemovePlan(CampaignState state, PlannedBeltRecord p)
        {
            if (p != null && p.Roof)
            {
                Env.RoofService.RemovePlan(state, p); // FG7-ENV-03：顶棚规划存在天气域里
                Revision++;
                return;
            }
            PlannedBeltRecord[] old = state.Grid?.PlannedBelts;
            if (old == null)
            {
                return;
            }
            var list = new List<PlannedBeltRecord>(old.Length);
            foreach (PlannedBeltRecord r in old)
            {
                if (r != null && !ReferenceEquals(r, p))
                {
                    list.Add(r);
                }
            }
            state.Grid.PlannedBelts = list.ToArray();
            Revision++;
        }

        /// <summary>这一格是不是规划中（还没建成）的传送带。</summary>
        public static bool TryFindPlannedCell(CampaignState state, GridCell cell, out PlannedBeltRecord plan, out int index)
        {
            plan = null;
            index = -1;
            PlannedBeltRecord[] plans = state?.Grid?.PlannedBelts;
            if (plans == null)
            {
                return false;
            }
            foreach (PlannedBeltRecord p in plans)
            {
                if (p?.Xs == null || p.Upgrade)
                {
                    continue; // FG3-LOG-07：升级规划的格子上是建成的真件，不是“规划中的传送带”。
                }
                for (int i = 0; i < p.Xs.Length; i++)
                {
                    if (p.CellState[i] == 0 && p.Xs[i] == cell.X && p.Ys[i] == cell.Y)
                    {
                        plan = p;
                        index = i;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>FG3-LOG-07（FGR-LOG-010）：这一格是不是在一份还没做完的升级规划里（格子上是建成的件，正在等机器来升级）。</summary>
        public static bool TryFindUpgradeCell(CampaignState state, GridCell cell, out PlannedBeltRecord plan, out int index)
        {
            plan = null;
            index = -1;
            foreach (PlannedBeltRecord p in state?.Grid?.PlannedBelts ?? Array.Empty<PlannedBeltRecord>())
            {
                if (p?.Xs == null || !p.Upgrade)
                {
                    continue;
                }
                for (int i = 0; i < p.Xs.Length; i++)
                {
                    if (p.CellState[i] == 0 && p.Xs[i] == cell.X && p.Ys[i] == cell.Y)
                    {
                        plan = p;
                        index = i;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// FG3-LOG-07（FGR-LOG-010“原地升级，保留设置；生成施工任务，按新旧材料的差额收费”）：给一组已建成的同种物流件放一份升级规划——
        /// 格子上的件照常运转（不占“规划”标记），一张施工单：机器从仓库取差额材料、走到现场，一格一格改成新等级（物品、流体、设置都不动）。
        /// 地下传送带一条一份（<paramref name="cells"/> = [入口, 出口]，<paramref name="diffPerUnit"/> 是每端差额）。调用方已经保证每一格都是建成的、还是旧等级。
        /// </summary>
        public static string PlanUpgrade(CampaignState state, IReadOnlyList<GridCell> cells, IReadOnlyList<int> dirs, BeltNodeKind nodeKind, bool pipe,
            int fromTier, int toTier, int diffPerUnit, PipePieceKind pipeKind = PipePieceKind.Pipe)
        {
            GridState grid = state.Grid;
            string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
            grid.NextBeltPlanSerial++;
            int n = cells.Count;
            var rec = new PlannedBeltRecord
            {
                PlanId = planId,
                Tier = toTier,
                FromTier = fromTier,
                Upgrade = true,
                ScrapPerCell = Math.Max(0, diffPerUnit),
                Xs = new int[n],
                Ys = new int[n],
                Dirs = new int[n],
                CellState = new int[n],
                NodeKind = pipe ? 0 : (int)nodeKind,
                RatioL = 1,
                RatioR = 1,
                PipePiece = pipe ? (int)pipeKind + 1 : 0,
            };
            for (int i = 0; i < n; i++)
            {
                rec.Xs[i] = cells[i].X;
                rec.Ys[i] = cells[i].Y;
                rec.Dirs[i] = i < dirs.Count ? dirs[i] : 0;
            }
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            grid.PlannedBelts = next;
            HomeValleyWorkOrders.CreateConstructionOrder(state, BeltPlanPrefix + planId, rec.ScrapPerCell * n, BeltSecondsPerCell * (IsUnderground(rec) ? 2 : 1));
            Revision++;
            return planId;
        }

        public static bool IsPlannedMarker(ushort beltLayerValue) => (beltLayerValue & PlannedBeltFlag) != 0;

        private static void ClearPlannedMarker(HomeGridMap map, GridCell cell)
        {
            if (IsPlannedMarker(map.GetBelt(cell)))
            {
                map.SetBelt(cell, 0);
            }
            if (IsPlannedMarker(map.GetPipe(cell)))
            {
                map.SetPipe(cell, 0); // FG3-LOG-05：管线层的虚影
            }
        }

        /// <summary>
        /// 取消规划中的传送带格（拆除模式点 / 框选到虚影格）。每份规划：这些格子作废、放开格网；运到现场的材料超过剩下格子需要的部分退回；
        /// 格子全取消了，施工单一并取消（已到材料全额退回）。返回取消的格数。
        /// </summary>
        public static int CancelPlannedCells(CampaignState state, List<GridCell> cells)
        {
            if (state == null || cells == null || cells.Count == 0)
            {
                return 0;
            }
            HomeGridMap map = HomeGridService.MapFor(state);
            int cancelled = 0;
            var touched = new List<PlannedBeltRecord>(2);
            foreach (GridCell c in cells)
            {
                if (!TryFindPlannedCell(state, c, out PlannedBeltRecord p, out int i))
                {
                    continue;
                }
                // FG3-LOG-04：地下传送带的规划两端一起取消（不会只剩半条）。
                int from = IsUnderground(p) ? 0 : i;
                int to = IsUnderground(p) ? p.CellState.Length - 1 : i;
                for (int k = from; k <= to; k++)
                {
                    if (p.CellState[k] != 0)
                    {
                        continue;
                    }
                    p.CellState[k] = 2;
                    ClearPlannedMarker(map, new GridCell(p.Xs[k], p.Ys[k]));
                    cancelled++;
                }
                if (!touched.Contains(p))
                {
                    touched.Add(p);
                }
            }
            foreach (PlannedBeltRecord p in touched)
            {
                string target = BeltPlanPrefix + p.PlanId;
                WorkOrderRecord order = HomeValleyWorkOrders.FindActiveBuild(state, target);
                if (UnbuiltCells(p) == 0)
                {
                    if (order != null)
                    {
                        HomeValleyWorkOrders.CancelOrder(state, order.WorkOrderId, SitePosition(state, order));
                    }
                    else
                    {
                        RemovePlan(state, p);
                    }
                    continue;
                }
                int need = UnbuiltCells(p) * p.ScrapPerCell;
                if (p.Delivered > need)
                {
                    int excess = p.Delivered - need;
                    p.Delivered = need;
                    ReturnMaterials(state, new Vector2(cells[0].X, cells[0].Y), CampaignEconomyLedger.ResourceScrap, excess, target + ":trim");
                }
            }
            Revision++;
            return cancelled;
        }

        /// <summary>换图后把规划中的传送带重新标进格网传送带层（与“传送带层由内核推导”同一纪律：真相在存档的规划里）。O(规划格数)，只在建图时。</summary>
        public static void ApplyPlannedBelts(CampaignState state, HomeGridMap map)
        {
            PlannedBeltRecord[] plans = state?.Grid?.PlannedBelts;
            if (plans == null || map == null)
            {
                return;
            }
            foreach (PlannedBeltRecord p in plans)
            {
                if (p?.Xs == null || p.Upgrade)
                {
                    continue; // FG3-LOG-07：升级规划不占“规划”标记（格子上是建成的真件）。
                }
                for (int i = 0; i < p.Xs.Length; i++)
                {
                    if (p.CellState[i] == 0)
                    {
                        SetPlannedMarker(map, p, new GridCell(p.Xs[i], p.Ys[i]));
                    }
                }
            }
        }

        /// <summary>全部规划中（未建成）的传送带格数（HUD / 自检）。</summary>
        public static int PlannedCellCount(CampaignState state)
        {
            int n = 0;
            foreach (PlannedBeltRecord p in state?.Grid?.PlannedBelts ?? Array.Empty<PlannedBeltRecord>())
            {
                if (p != null && !p.Upgrade)
                {
                    n += UnbuiltCells(p);
                }
            }
            return n;
        }

        // ── 旧存档迁移 ───────────────────────────────────────────────────────────

        /// <summary>
        /// FG3-LOG-01 之前的存档里，放置时就把全部废料预留进了施工单的资源事务（Reserved / Running）。读到这样的施工单：
        /// 预留的废料算作“已运到现场”（事务确认消费，材料在虚影里），所需材料按建造表补齐，施工单按现场继续（第 0 腿）。
        /// 守恒：库存不变、材料不丢不重复。施工单上的事务 ID 清掉，之后不再走旧的“完工确认 / 取消退款”。每张施工单只迁移一次。
        /// </summary>
        public static void MigrateLegacyBuildOrder(CampaignState state, WorkOrderRecord order)
        {
            if (order == null || order.Kind != WorkOrderKind.Build || string.IsNullOrEmpty(order.ResourceTransactionId) || IsBeltPlan(order.TargetId))
            {
                return;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            ResourceTransactionRecord tx = CampaignEconomyLedger.Find(state, order.ResourceTransactionId);
            if (b != null && string.IsNullOrEmpty(b.RelocateFromId) && tx != null
                && (tx.State == ResourceTransactionState.Reserved || tx.State == ResourceTransactionState.Running))
            {
                int reserved = Mathf.RoundToInt(tx.Reserved);
                CampaignEconomyLedger.CommitTransfer(state, order.ResourceTransactionId); // 预留转为现场材料：只是搬运，建成时才计消耗
                int required = HomeValleyLayout.BuildProfile.TryGetValue(b.BuildingTypeId, out (int ScrapCost, float Seconds) p) ? p.ScrapCost : reserved;
                b.ConstructionRequired = Math.Max(required, reserved);
                b.ConstructionDelivered = reserved;
                order.Leg = b.ConstructionDelivered < b.ConstructionRequired ? 1 : 0;
            }
            order.ResourceTransactionId = null;
            MigratedLegacyOrders++;
        }

        /// <summary>本进程迁移过的旧施工单数（自检读）。</summary>
        public static int MigratedLegacyOrders { get; private set; }

        // ── 劳动力 ───────────────────────────────────────────────────────────────

        /// <summary>
        /// 每游戏秒数一次家园里能接施工单的机器（活着、在家园、不在厂内、没被接入、施工偏好 &gt; 0、在信号覆盖内、底盘能施工），O(机器数)。
        /// 有施工单但一台都没有 → <see cref="NoLabor"/>，并发一条可定位的警告（只在从有到没有的那一刻发，不刷屏）。
        /// </summary>
        public static void TickLabor(CampaignState state, float dt, Func<int, bool> isDirectControlled)
        {
            _laborTimer -= dt;
            if (_laborTimer > 0f && LaborCount >= 0)
            {
                return;
            }
            _laborTimer = 1f;
            int labor = 0;
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m == null || !m.IsAlive || m.RegionId != HomeValleyLayout.RegionId || m.IsInFactory)
                {
                    continue;
                }
                if (isDirectControlled != null && isDirectControlled(m.LogicId))
                {
                    continue;
                }
                if (!HomeValleyWorkOrders.CanDoKind(m.ChassisId, WorkOrderKind.Build) || (m.WorkPriorities?.Get(WorkOrderKind.Build) ?? 0) <= 0)
                {
                    continue;
                }
                if (Signal.SignalCoverageService.IsMachineOutOfCoverage(m.LogicId))
                {
                    continue;
                }
                labor++;
            }
            LaborCount = labor;
            bool pending = HomeValleyWorkOrders.CountActiveConstruction(state) > 0;
            bool noLabor = pending && labor == 0;
            if (noLabor && !NoLabor)
            {
                Vector2 at = FirstConstructionPosition(state);
                GameLogic.Notifications.NotificationCenter.Post("construction_no_labor", GameText.Get("build.status.no_labor"), new Vector3(at.x, 0f, at.y));
                Core.GuidanceHooks.Raise(Core.GuidanceHooks.BuildFirstNoLabor);
            }
            if (noLabor != NoLabor)
            {
                Revision++;
            }
            NoLabor = noLabor;
        }

        private static Vector2 FirstConstructionPosition(CampaignState state)
        {
            foreach (WorkOrderRecord o in state?.WorkOrders ?? Array.Empty<WorkOrderRecord>())
            {
                if (o != null && o.Kind == WorkOrderKind.Build && HomeValleyWorkOrders.IsActive(o))
                {
                    return SitePosition(state, o);
                }
            }
            return HomeValleyLayout.Core.Position;
        }

        /// <summary>施工单转为“等待材料”那一刻调用：发一条可定位的警告（同类聚合，B08）与首次引导钩子。</summary>
        internal static void NotifyWaitingMaterials(CampaignState state, WorkOrderRecord order, int need)
        {
            Vector2 at = SitePosition(state, order);
            // FG4-ECO-11：通知写卡住的那种材料（废料以外的写它的名字）。
            string blocking = BlockingMaterial(state, order, out int blockNeed, out _) ?? CampaignEconomyLedger.ResourceScrap;
            int shown = blocking == CampaignEconomyLedger.ResourceScrap ? need : blockNeed;
            GameLogic.Notifications.NotificationCenter.Post("construction_waiting",
                GameText.Format("build.notify.waiting", HomeValleyWorkOrders.DescribeTarget(state, order),
                    MaterialName(blocking), shown.ToString(CultureInfo.InvariantCulture)),
                new Vector3(at.x, 0f, at.y));
            Core.GuidanceHooks.Raise(Core.GuidanceHooks.BuildFirstWaitingMaterials);
            Revision++;
        }

        // ── 施工队列与优先级（FGR-LOG-006“施工队列可以查看、可以调整优先级”；FG03 第 4 节“优先建造这一片”）─────────────

        public readonly struct QueueEntry
        {
            /// <summary>施工单；被摧毁、等待确认重建的传送带虚影没有施工单（为 null，见 <see cref="DestroyedPlanId"/>）。</summary>
            public readonly WorkOrderRecord Order;
            public readonly string Name;
            public readonly string Status;
            public readonly float Fraction;
            public readonly Vector2 Position;
            /// <summary>FG3-LOG-03（FGR-LOG-027）：被摧毁、等待确认重建的传送带虚影的规划 ID（普通施工行为 null）。</summary>
            public readonly string DestroyedPlanId;

            public QueueEntry(WorkOrderRecord order, string name, string status, float fraction, Vector2 position, string destroyedPlanId = null)
            {
                Order = order;
                Name = name;
                Status = status;
                Fraction = fraction;
                Position = position;
                DestroyedPlanId = destroyedPlanId;
            }

            public bool IsDestroyedGhost => DestroyedPlanId != null;
        }

        /// <summary>
        /// 施工队列：全部未完成的施工单（新建、传送带规划、搬迁），优先级高的在前、同级先放的在前（机器领单时另按自己的工作偏好与距离，ERD-WRK-002）。O(工单数 log 工单数)，
        /// 只在队列面板打开时按 <see cref="Revision"/> 刷新。
        /// </summary>
        public static void CollectQueue(CampaignState state, List<QueueEntry> into)
        {
            into.Clear();
            if (state?.WorkOrders == null)
            {
                return;
            }
            var orders = new List<(WorkOrderRecord Order, int Index)>();
            for (int i = 0; i < state.WorkOrders.Length; i++)
            {
                WorkOrderRecord o = state.WorkOrders[i];
                if (o != null && o.Kind == WorkOrderKind.Build && HomeValleyWorkOrders.IsActive(o))
                {
                    orders.Add((o, i));
                }
            }
            // 优先级高的在前；同级按放下的先后（工单数组是追加顺序，同一游戏时刻放下的几座也分得出先后，不按随机的工单 ID）。
            orders.Sort((a, b) =>
            {
                if (a.Order.Priority != b.Order.Priority)
                {
                    return b.Order.Priority.CompareTo(a.Order.Priority);
                }
                if (a.Order.CreatedTick != b.Order.CreatedTick)
                {
                    return a.Order.CreatedTick.CompareTo(b.Order.CreatedTick);
                }
                return a.Index.CompareTo(b.Index);
            });
            int onBelts = -1; // 在途件数：一次刷新只算一次（第一张“等待材料”的施工单用到时才算）
            foreach ((WorkOrderRecord o, int _) in orders)
            {
                into.Add(new QueueEntry(o, HomeValleyWorkOrders.DescribeTarget(state, o), DescribeStatus(state, o, ref onBelts), Fraction(state, o), SitePosition(state, o)));
            }
            // FG3-LOG-03：被摧毁的传送带留下的虚影排在最后（没有施工单，等玩家点“重建”）。
            HashSet<string> fire = null;
            bool fireRead = false;
            foreach (PlannedBeltRecord p in state.Grid?.PlannedBelts ?? Array.Empty<PlannedBeltRecord>())
            {
                if (p != null && p.Destroyed && UnbuiltCells(p) > 0)
                {
                    if (!fireRead)
                    {
                        fire = Economy.StandingRuleService.FireWaitIds(state); // EMG-R 出口补缺口（FG-GAP-224）：自动重建等火灭的虚影写明
                        fireRead = true;
                    }
                    int i = NextUnbuilt(p);
                    string status = DestroyedStatus(p, i);
                    if (fire != null && fire.Contains(p.PlanId))
                    {
                        status = GameText.Format("build.queue.destroyed_fire", status);
                    }
                    into.Add(new QueueEntry(null, DestroyedName(p, i), status, 0f, new Vector2(p.Xs[i], p.Ys[i]), p.PlanId));
                }
            }
        }

        // ── 被摧毁的传送带（FGR-LOG-027）──────────────────────────────────────────────

        private static string DestroyedName(PlannedBeltRecord p, int i) =>
            GameText.Format("build.queue.destroyed_name", PieceName(p), p.Xs[i].ToString(CultureInfo.InvariantCulture), p.Ys[i].ToString(CultureInfo.InvariantCulture));

        /// <summary>FG3-LOG-04：规划里放的物流件的玩家名（传送带 T1 / 分流器 / 合流器 / 地下传送带 T1）。</summary>
        public static string PieceName(PlannedBeltRecord p) => p == null ? string.Empty
            : p.Upgrade ? GameText.Format("plan.upgrade.piece_name", BaseName(p, p.FromTier), BaseName(p, p.Tier)) // FG3-LOG-07：“传送带 T1 → 传送带 T2”
            : BaseName(p, p.Tier);

        private static string BaseName(PlannedBeltRecord p, int tier) =>
            p.Roof ? GameText.Get("env.roof.name")
            : IsPipePlan(p) ? PipeNetworkService.PieceName((PipePieceKind)Math.Max(0, Math.Min((int)PipePieceKind.Underground, p.PipePiece - 1)), tier)
            : BeltNetworkService.PieceName((BeltNodeKind)p.NodeKind, tier);

        private static string DestroyedStatus(PlannedBeltRecord p, int i) =>
            GameText.Format("build.queue.destroyed_status", GameText.Get(GridMath.DirTextKey((GridDir)p.Dirs[i])));

        /// <summary>
        /// FG3-LOG-03（FGR-LOG-027“被摧毁时原位置留下虚影”）：在 <paramref name="cell"/> 放一份“被摧毁”的传送带虚影（一格，保留朝向与等级、每格造价按当前菜单），
        /// 占住格网（别的东西放不上去）。没有施工单：玩家在施工队列里点“重建”（或 FG6-DEF-03 的区域自动重建规则）才开工；拆除模式点它 = 移除虚影。
        /// 返回规划 ID。
        /// </summary>
        public static string AddDestroyedBeltGhost(CampaignState state, GridCell cell, BeltDir dir, int tier)
        {
            GridState grid = state.Grid;
            string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
            grid.NextBeltPlanSerial++;
            var rec = new PlannedBeltRecord
            {
                PlanId = planId,
                Tier = tier,
                ScrapPerCell = Math.Max(0, HomeGridService.BeltCostPerCell(tier)),
                Xs = new[] { cell.X },
                Ys = new[] { cell.Y },
                Dirs = new[] { (int)dir },
                CellState = new[] { 0 },
                Delivered = 0,
                Destroyed = true,
            };
            HomeGridService.MapFor(state).SetBelt(cell, (ushort)(PlannedBeltFlag | (tier + 1)));
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            grid.PlannedBelts = next;
            Revision++;
            return planId;
        }

        /// <summary>
        /// FG7-ENV-03 审查修复（P1）：一批 <see cref="AddDestroyedBeltGhost"/>（每格一份“被摧毁”的虚影，保留朝向与等级），规划数组只追加一次（逐格调用每次都复制整份规划表）。
        /// 规划 ID 按传入顺序依次编号，写进 <paramref name="ids"/>。
        /// </summary>
        public static void AddDestroyedBeltGhosts(CampaignState state, IReadOnlyList<GridCell> cells, IReadOnlyList<BeltDir> dirs, IReadOnlyList<int> tiers, List<string> ids)
        {
            if (state?.Grid == null || cells == null || cells.Count == 0)
            {
                return;
            }
            GridState grid = state.Grid;
            HomeGridMap map = HomeGridService.MapFor(state);
            int[] cost = { Math.Max(0, HomeGridService.BeltCostPerCell(0)), Math.Max(0, HomeGridService.BeltCostPerCell(1)), Math.Max(0, HomeGridService.BeltCostPerCell(2)) };
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + cells.Count];
            Array.Copy(old, next, old.Length);
            for (int i = 0; i < cells.Count; i++)
            {
                GridCell cell = cells[i];
                int tier = tiers[i];
                string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
                grid.NextBeltPlanSerial++;
                next[old.Length + i] = new PlannedBeltRecord
                {
                    PlanId = planId,
                    Tier = tier,
                    ScrapPerCell = tier >= 0 && tier < cost.Length ? cost[tier] : Math.Max(0, HomeGridService.BeltCostPerCell(tier)),
                    Xs = new[] { cell.X },
                    Ys = new[] { cell.Y },
                    Dirs = new[] { (int)dirs[i] },
                    CellState = new[] { 0 },
                    Delivered = 0,
                    Destroyed = true,
                };
                map.SetBelt(cell, (ushort)(PlannedBeltFlag | (tier + 1)));
                ids?.Add(planId);
            }
            grid.PlannedBelts = next;
            Revision++;
        }

        /// <summary>
        /// FG3-LOG-04（FGR-LOG-027 的节点版）：分流器 / 合流器 / 地下传送带被摧毁后留下保留原设置的虚影——分流器记比例、优先口、过滤，合流器记优先口，
        /// 地下传送带两端一份（[入口, 出口]，两端一起重建）。没有施工单：玩家在施工队列里点“重建”才开工（自动重建规则在 FG6-DEF-03）。返回规划 ID。
        /// </summary>
        public static string AddDestroyedNodeGhost(CampaignState state, BeltNodeInfo node)
        {
            GridState grid = state.Grid;
            string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
            grid.NextBeltPlanSerial++;
            bool under = node.Kind == BeltNodeKind.UndergroundIn || node.Kind == BeltNodeKind.UndergroundOut;
            BeltNodeKind kind = under ? BeltNodeKind.UndergroundIn : node.Kind;
            var rec = new PlannedBeltRecord
            {
                PlanId = planId,
                Tier = node.Tier,
                ScrapPerCell = Math.Max(0, HomeGridService.PieceCost(kind, node.Tier)),
                Xs = under ? new[] { node.EntranceX, node.ExitX } : new[] { node.X },
                Ys = under ? new[] { node.EntranceY, node.ExitY } : new[] { node.Y },
                Dirs = under ? new[] { (int)node.Dir, (int)node.Dir } : new[] { (int)node.Dir },
                CellState = under ? new[] { 0, 0 } : new[] { 0 },
                Delivered = 0,
                Destroyed = true,
                NodeKind = (int)kind,
                RatioL = Math.Max(1, node.RatioL),
                RatioR = Math.Max(1, node.RatioR),
                PriorityOut = (int)node.PriorityOut,
                FilterL = node.FilterL,
                FilterR = node.FilterR,
                PriorityIn = (int)node.PriorityIn,
            };
            HomeGridMap map = HomeGridService.MapFor(state);
            for (int i = 0; i < rec.Xs.Length; i++)
            {
                map.SetBelt(new GridCell(rec.Xs[i], rec.Ys[i]), (ushort)(PlannedBeltFlag | (node.Tier + 1)));
            }
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            grid.PlannedBelts = next;
            Revision++;
            return planId;
        }

        /// <summary>
        /// FG6-DEF-05（承接 DEBT-FG3LOG05-12 / DEBT-FG6DEF03-02，FGR-DEF-015“被摧毁的……管线原地留下带设置的虚影”）：管线件被摧毁后留下保留原设置的虚影
        /// （种类、等级、朝向、储罐模式 / 优先级、阀门开关、流体）。与传送带虚影同一份规划记录（PipePiece &gt; 0），占格网管线层；没有施工单：
        /// 玩家在施工队列里点“重建”或自动重建规则（“传送带与物流节点”范围）才开工，建成时按原设置写回。返回规划 ID。
        /// </summary>
        public static string AddDestroyedPipeGhost(CampaignState state, GridCell cell, PipePieceKind kind, int tier, int dir, int settings, int fluid)
        {
            GridState grid = state.Grid;
            string planId = "b" + grid.NextBeltPlanSerial.ToString(CultureInfo.InvariantCulture);
            grid.NextBeltPlanSerial++;
            var rec = new PlannedBeltRecord
            {
                PlanId = planId,
                Tier = tier,
                ScrapPerCell = Math.Max(0, HomeGridService.PipePieceCost(kind, tier)),
                Xs = new[] { cell.X },
                Ys = new[] { cell.Y },
                Dirs = new[] { dir },
                CellState = new[] { 0 },
                Delivered = 0,
                Destroyed = true,
                RatioL = 1,
                RatioR = 1,
                PipePiece = (int)kind + 1,
                PipeFluid = fluid,
                PipeSettings = settings,
            };
            SetPlannedMarker(HomeGridService.MapFor(state), rec, cell);
            PlannedBeltRecord[] old = grid.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            var next = new PlannedBeltRecord[old.Length + 1];
            Array.Copy(old, next, old.Length);
            next[old.Length] = rec;
            grid.PlannedBelts = next;
            Revision++;
            return planId;
        }

        /// <summary>被摧毁、等待确认重建的传送带虚影格数（施工队列“全部重建（N）”）。</summary>
        public static int DestroyedGhostCount(CampaignState state)
        {
            int n = 0;
            foreach (PlannedBeltRecord p in state?.Grid?.PlannedBelts ?? Array.Empty<PlannedBeltRecord>())
            {
                if (p != null && p.Destroyed)
                {
                    n += UnbuiltCells(p);
                }
            }
            return n;
        }

        /// <summary>
        /// 玩家确认重建一份被摧毁的传送带虚影：按原设置（朝向、等级）生成施工单，之后与普通传送带虚影相同（机器取料、一格一格建成进内核）。
        /// 返回是否安排了。
        /// </summary>
        public static bool RebuildDestroyed(CampaignState state, string planId)
        {
            PlannedBeltRecord p = FindPlan(state, planId);
            if (p == null || !p.Destroyed || UnbuiltCells(p) == 0)
            {
                return false;
            }
            p.Destroyed = false;
            HomeValleyWorkOrders.CreateConstructionOrder(state, BeltPlanPrefix + p.PlanId, p.ScrapPerCell * UnbuiltCells(p), BeltSecondsPerCell * (IsUnderground(p) ? 2 : 1));
            Revision++;
            return true;
        }

        /// <summary>“全部重建”：每一份被摧毁的传送带虚影都生成施工单（按被摧毁的先后）。返回安排了几份。</summary>
        public static int RebuildAllDestroyed(CampaignState state)
        {
            int n = 0;
            PlannedBeltRecord[] plans = state?.Grid?.PlannedBelts ?? Array.Empty<PlannedBeltRecord>();
            foreach (PlannedBeltRecord p in plans)
            {
                if (p != null && p.Destroyed && RebuildDestroyed(state, p.PlanId))
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>移除一份被摧毁的传送带虚影（施工队列“取消”；与拆除模式点它同一结果：放开格网，没有材料要退）。</summary>
        public static bool RemoveDestroyedGhost(CampaignState state, string planId)
        {
            PlannedBeltRecord p = FindPlan(state, planId);
            if (p == null || !p.Destroyed)
            {
                return false;
            }
            var cells = new List<GridCell>(p.Xs.Length);
            for (int i = 0; i < p.Xs.Length; i++)
            {
                if (p.CellState[i] == 0)
                {
                    cells.Add(new GridCell(p.Xs[i], p.Ys[i]));
                }
            }
            return CancelPlannedCells(state, cells) > 0;
        }

        /// <summary>现场完成度（0～1）：建筑按施工进度；传送带按已建格数。</summary>
        public static float Fraction(CampaignState state, WorkOrderRecord order)
        {
            if (order == null)
            {
                return 0f;
            }
            if (IsBeltPlan(order.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, order.TargetId);
                if (p == null)
                {
                    return 0f;
                }
                int built = BuiltCells(p);
                int total = built + UnbuiltCells(p);
                // FG7-ENV-03 审查修复（P2）：当前这一份的工时与 TickBeltPlan 同一口径（顶棚一块 = RoofService.SecondsPerBlock；地下传送带一份两格、工时 ×2）。
                int unitCells = IsUnderground(p) ? 2 : 1;
                float sec = (p.Roof ? Env.RoofService.SecondsPerBlock : BeltSecondsPerCell) * unitCells;
                return total == 0 ? 1f : Mathf.Clamp01((built + Mathf.Clamp01(order.Progress / Mathf.Max(0.01f, sec)) * unitCells) / total);
            }
            return order.Duration <= 0f ? 0f : Mathf.Clamp01(order.Progress / order.Duration);
        }

        /// <summary>施工状态的玩家文字（队列、悬停、建造栏共用同一写法，B06：写明原因与办法）。</summary>
        public static string DescribeStatus(CampaignState state, WorkOrderRecord order)
        {
            int onBelts = -1;
            return DescribeStatus(state, order, ref onBelts);
        }

        /// <summary>同上；<paramref name="onBeltsCache"/> &lt; 0 时用到才算在途件数并记下（施工队列一次刷新共用一次结果）。</summary>
        private static string DescribeStatus(CampaignState state, WorkOrderRecord order, ref int onBeltsCache)
        {
            if (order == null)
            {
                return string.Empty;
            }
            string reason = order.FailureReason;
            if (order.State == WorkOrderState.Waiting && reason == Env.SilentNightService.HoldReason)
            {
                return Env.SilentNightService.HoldText(state); // FG7-ENV-02：静默夜期间新放的规划，等结束后开工。
            }
            if (order.State == WorkOrderState.Waiting && reason == FireHoldReason)
            {
                return GameText.Format("build.status.fire_hold", GameText.Format("rules.label", order.RuleSerial)); // DEBT-EMGREXIT-06：等火灭，火灭了自动继续
            }
            if (order.State == WorkOrderState.Waiting && reason != null && reason.StartsWith(MaterialsReasonPrefix, StringComparison.Ordinal))
            {
                // FG4-ECO-11：卡住的是废料以外的材料（例如关键材料）时写明是哪种、从哪儿来。
                string blocking = BlockingMaterial(state, order, out int itemNeed, out int itemStock);
                if (blocking != null && blocking != CampaignEconomyLedger.ResourceScrap)
                {
                    // 审查修复（P1 关联）：库存为 0 但有一份正被系统搬回（例如取料的机器阵亡、货舱里的关键材料掉在地上）——写“机器正在搬回”，不写“去哪里获得”。
                    int returning = itemStock <= 0 ? HomeValleyWorkOrders.ReturningAmount(state, blocking) : 0;
                    if (returning > 0 && Economy.ItemCatalog.TryGetByResource(blocking, out Economy.ItemDef rItem))
                    {
                        return GameText.Format("build.status.waiting_item_returning", rItem.Name, itemNeed.ToString(CultureInfo.InvariantCulture),
                            returning.ToString(CultureInfo.InvariantCulture));
                    }
                    return WaitingText(blocking, itemNeed, itemStock);
                }
                // FG4-ECO-11 审查修复（P2）：只写废料自己的缺口（额外材料逐种在悬停里列出），不与关键材料件数相加。
                int need = NeedOf(state, order, CampaignEconomyLedger.ResourceScrap);
                int scrapStock = StockOf(state, CampaignEconomyLedger.ResourceScrap);
                string holder = null;
                int held = order.RuleQueueTick > 0 && scrapStock > 0 ? Economy.StandingRuleService.ReservedScrapFor(state, order, out holder) : 0;
                if (held > 0)
                {
                    // FG-GAP-189：仓库里有废料，但先留给在等一次凑齐材料、攒得齐的那座（不看摧毁先后，FG-GAP-243）——写明“等材料（预留给 X）”。
                    return GameText.Format("build.status.waiting_reserved", Economy.StandingRuleService.ReserveHolderName(state, holder), MaterialName(CampaignEconomyLedger.ResourceScrap),
                        need.ToString(CultureInfo.InvariantCulture), scrapStock.ToString(CultureInfo.InvariantCulture), Math.Min(held, scrapStock).ToString(CultureInfo.InvariantCulture));
                }
                // FG3-E2E-01：仓库输出口把库存推上了传送带（在途不算库存）——写明在带上的件数与办法（端口面板“停止输出”），B06。
                if (onBeltsCache < 0)
                {
                    onBeltsCache = Logistics.BeltPortService.StoreItemsOnBelts(state);
                }
                int onBelts = onBeltsCache;
                if (onBelts > 0)
                {
                    return GameText.Format("build.status.waiting_materials_belts", MaterialName(CampaignEconomyLedger.ResourceScrap),
                        need.ToString(CultureInfo.InvariantCulture), Mathf.FloorToInt(state.Scrap).ToString(CultureInfo.InvariantCulture),
                        onBelts.ToString(CultureInfo.InvariantCulture));
                }
                return GameText.Format("build.status.waiting_materials", MaterialName(CampaignEconomyLedger.ResourceScrap),
                    need.ToString(CultureInfo.InvariantCulture), Mathf.FloorToInt(state.Scrap).ToString(CultureInfo.InvariantCulture));
            }
            if (order.State == WorkOrderState.Waiting && reason == PersistBlockedReason)
            {
                return GameText.Get("build.status.blocked_persist");
            }
            if (order.State == WorkOrderState.Waiting && reason == "path-blocked")
            {
                return GameText.Get("build.status.path_blocked");
            }
            if (HomeValleyWorkOrders.IsUnreachableReason(reason))
            {
                return GameText.Format("nav.work.reason", GameText.Get(Nav.NavService.FailKey(HomeValleyWorkOrders.ParseUnreachable(reason))));
            }
            if ((order.State == WorkOrderState.Ready || order.State == WorkOrderState.Waiting) && NoLabor)
            {
                return GameText.Get("build.status.no_labor");
            }
            if (order.State == WorkOrderState.Ready)
            {
                return GameText.Get("build.status.queued");
            }
            string machine = order.AssignedMachineLogicId > 0 ? Feedback.FeedbackCues.MachineLabel(order.AssignedMachineLogicId) : string.Empty;
            if (order.State == WorkOrderState.Reserved)
            {
                return GameText.Format(order.Leg == 1 ? "build.status.fetching" : "build.status.delivering", machine);
            }
            if (order.State == WorkOrderState.InProgress)
            {
                return GameText.Format("build.status.building", machine, Mathf.RoundToInt(Fraction(state, order) * 100f).ToString(CultureInfo.InvariantCulture));
            }
            return string.Empty;
        }

        public static string PriorityName(int priority)
        {
            switch (Mathf.Clamp(priority, PriorityMin, PriorityMax))
            {
                case -1: return GameText.Get("build.priority.low");
                case 1: return GameText.Get("build.priority.high");
                case 2: return GameText.Get("build.priority.top");
                default: return GameText.Get("build.priority.normal");
            }
        }

        /// <summary>玩家改一张施工单的优先级（低 / 普通 / 高 / 最高）。机器领单时先按机器自己的工作偏好、再按这里、再按先后（ERD-WRK-002）。</summary>
        public static bool SetPriority(CampaignState state, string workOrderId, int priority)
        {
            if (Env.SilentNightService.PriorityLocked(state, out _)) // FG7-ENV-02：静默夜期间不能改优先级（拒绝音 + 字幕写明原因）
            {
                return false;
            }
            WorkOrderRecord o = HomeValleyWorkOrders.Find(state, workOrderId);
            if (o == null || o.Kind != WorkOrderKind.Build || !HomeValleyWorkOrders.IsActive(o))
            {
                return false;
            }
            int p = Mathf.Clamp(priority, PriorityMin, PriorityMax);
            if (o.Priority == p)
            {
                return false;
            }
            o.Priority = p;
            HomeValleyWorkOrders.MarkAssignmentDirty();
            Core.GuidanceHooks.Raise(Core.GuidanceHooks.BuildFirstPrioritize);
            Revision++;
            return true;
        }

        /// <summary>
        /// “优先建造这一片”：框（闭区间，任意两角）里的施工现场（建筑虚影占地与框相交、传送带规划有未建成的格子在框里）全部改为最高优先级，
        /// 其余不动（不替玩家降低别处）。返回改动的施工单数。O(施工单数 × 规划格数)，只在玩家操作时。
        /// </summary>
        public static int PrioritizeArea(CampaignState state, GridCell a, GridCell b)
        {
            if (Env.SilentNightService.PriorityLocked(state, out _)) // FG7-ENV-02：静默夜期间不能改优先级（拒绝音 + 字幕写明原因）
            {
                return 0;
            }
            if (state?.WorkOrders == null)
            {
                return 0;
            }
            int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X), minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
            int changed = 0;
            foreach (WorkOrderRecord o in state.WorkOrders)
            {
                if (o == null || o.Kind != WorkOrderKind.Build || !HomeValleyWorkOrders.IsActive(o) || o.Priority >= PriorityMax)
                {
                    continue;
                }
                if (!SiteInBox(state, o, minX, maxX, minY, maxY))
                {
                    continue;
                }
                o.Priority = PriorityMax;
                changed++;
            }
            if (changed > 0)
            {
                HomeValleyWorkOrders.MarkAssignmentDirty();
                Core.GuidanceHooks.Raise(Core.GuidanceHooks.BuildFirstPrioritize);
                Revision++;
            }
            LastPrioritized = changed;
            return changed;
        }

        /// <summary>
        /// 从施工队列取消一处施工（与拆除模式点虚影同一套规则）：建筑虚影 = 取消规划、已到材料全额退回、占格放开；搬迁虚影 = 取消搬迁；
        /// 传送带规划 = 没建成的格子全部取消、已到材料退回（已经建成的格子是真正的传送带，留着）。返回是否取消了。
        /// </summary>
        public static bool CancelSite(CampaignState state, WorkOrderRecord order)
        {
            if (state == null || order == null || order.Kind != WorkOrderKind.Build || !HomeValleyWorkOrders.IsActive(order))
            {
                return false;
            }
            if (IsBeltPlan(order.TargetId))
            {
                HomeValleyWorkOrders.CancelOrder(state, order.WorkOrderId, SitePosition(state, order));
                return true;
            }
            GridOpResult r = HomeGridService.TryToggleDemolish(state, order.TargetId);
            return r.Outcome == GridOpResult.Kind.PlanCancelled;
        }

        /// <summary>最近一次“优先建造这一片”改动的施工单数。</summary>
        public static int LastPrioritized { get; private set; }

        /// <summary>框里有几个施工现场（拉框时 HUD 显示）。</summary>
        public static int CountSitesInBox(CampaignState state, GridCell a, GridCell b)
        {
            int minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X), minY = Math.Min(a.Y, b.Y), maxY = Math.Max(a.Y, b.Y);
            int n = 0;
            foreach (WorkOrderRecord o in state?.WorkOrders ?? Array.Empty<WorkOrderRecord>())
            {
                if (o != null && o.Kind == WorkOrderKind.Build && HomeValleyWorkOrders.IsActive(o) && SiteInBox(state, o, minX, maxX, minY, maxY))
                {
                    n++;
                }
            }
            return n;
        }

        private static bool SiteInBox(CampaignState state, WorkOrderRecord o, int minX, int maxX, int minY, int maxY)
        {
            if (IsBeltPlan(o.TargetId))
            {
                PlannedBeltRecord p = FindPlan(state, o.TargetId);
                if (p == null)
                {
                    return false;
                }
                for (int i = 0; i < p.Xs.Length; i++)
                {
                    if (p.CellState[i] == 0 && p.Xs[i] >= minX && p.Xs[i] <= maxX && p.Ys[i] >= minY && p.Ys[i] <= maxY)
                    {
                        return true;
                    }
                }
                return false;
            }
            BuildingRecord b = FindSiteBuilding(state, o.TargetId);
            if (b == null || !GridContent.TryGetBuilding(b.BuildingTypeId, out GameConfig.fg.BuildingGrid g))
            {
                return false;
            }
            GridMath.FootprintBounds(new GridCell(b.GridX, b.GridY), g.FootprintW, g.FootprintH, GridMath.NormalizeRotation(b.Rotation),
                out GridCell bMin, out GridCell bMax);
            return !(bMax.X < minX || bMin.X > maxX || bMax.Y < minY || bMin.Y > maxY);
        }

        /// <summary>悬停在虚影 / 规划中的传送带格上时的读数（标题 + 状态 + 材料 + 优先级）；不是施工现场返回 false。</summary>
        public static bool TryDescribeSite(CampaignState state, GridCell cell, out string title, out string body)
        {
            title = null;
            body = null;
            if (state == null)
            {
                return false;
            }
            WorkOrderRecord order = null;
            if (TryFindPlannedCell(state, cell, out PlannedBeltRecord p, out int pi))
            {
                if (p.Destroyed)
                {
                    // FG3-LOG-03：被摧毁的传送带虚影——写明保留的设置与怎么重建 / 移除。
                    title = DestroyedName(p, pi);
                    body = GameText.Format("build.hover.destroyed", PieceName(p), GameText.Get(GridMath.DirTextKey((GridDir)p.Dirs[pi])),
                        InputDisplay.ForAction(GameActionId.ConstructionQueue));
                    return true;
                }
                order = HomeValleyWorkOrders.FindActiveBuild(state, BeltPlanPrefix + p.PlanId);
            }
            else if (TryFindUpgradeCell(state, cell, out PlannedBeltRecord up, out _))
            {
                order = HomeValleyWorkOrders.FindActiveBuild(state, BeltPlanPrefix + up.PlanId); // FG3-LOG-07：升级中的件。
            }
            else
            {
                BuildingRecord b = HomeGridService.BuildingAt(state, cell);
                if (b != null && HomeValleyController.IsPlannedGhost(b))
                {
                    order = HomeValleyWorkOrders.FindActiveBuild(state, b.BuildingId);
                }
            }
            if (order == null)
            {
                return false;
            }
            SiteMaterials(state, order, out int required, out int delivered);
            title = GameText.Format("build.hover.title", HomeValleyWorkOrders.DescribeTarget(state, order));
            body = DescribeStatus(state, order) + "\n"
                   + GameText.Format("build.hover.materials", MaterialName(CampaignEconomyLedger.ResourceScrap),
                       delivered.ToString(CultureInfo.InvariantCulture), required.ToString(CultureInfo.InvariantCulture),
                       Mathf.RoundToInt(Fraction(state, order) * 100f).ToString(CultureInfo.InvariantCulture)) + "\n"
                   + ExtraHoverLines(state, order)
                   + GameText.Format("build.hover.priority", PriorityName(order.Priority));
            return true;
        }

        private static readonly List<(string ResourceType, int Delivered, int Required)> ExtraLineScratch = new List<(string, int, int)>(4);

        /// <summary>FG4-ECO-11：悬停 / 队列里逐种列出废料以外的材料（“监听阵列核 已到 0 / 1”），缺货的写明获取途径；没有额外材料返回空串。</summary>
        public static string ExtraHoverLines(CampaignState state, WorkOrderRecord order)
        {
            if (order == null || IsBeltPlan(order.TargetId))
            {
                return string.Empty;
            }
            BuildingRecord b = FindSiteBuilding(state, order.TargetId);
            if (ExtraLines(b, ExtraLineScratch) == 0)
            {
                return string.Empty;
            }
            var sb = new System.Text.StringBuilder();
            foreach ((string rt, int delivered, int required) in ExtraLineScratch)
            {
                sb.Append(GameText.Format("build.hover.materials_extra", MaterialName(rt), delivered.ToString(CultureInfo.InvariantCulture),
                    required.ToString(CultureInfo.InvariantCulture))).Append('\n');
                if (delivered < required && StockOf(state, rt) <= 0 && Economy.ItemCatalog.TryGetByResource(rt, out Economy.ItemDef item))
                {
                    sb.Append(GameText.Format("build.cost.extra_short", item.Name, (required - delivered).ToString(CultureInfo.InvariantCulture),
                        Economy.BuildMaterials.SourceOf(item))).Append('\n');
                }
            }
            return sb.ToString();
        }
    }
}
