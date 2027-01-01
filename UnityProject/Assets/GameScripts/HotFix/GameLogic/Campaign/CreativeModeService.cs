using System;
using System.Collections.Generic;
using BinGames.Sim.Logistics;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Logistics;
using GameLogic.Campaign.Regions;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign
{
    /// <summary>
    /// FG-GAP-253（FG12 FGR-SBX-012 创造模式）：独立服务，统一提供创造模式判定、无限资源判据与瞬间完工提交。
    /// - 只有沙盒存档且开启“创造模式”（<see cref="SandboxService.IsCreative"/>）时生效；普通剧情档与非创造沙盒永远返回 false，不受污染。
    /// - 资源无限：供 <see cref="HomeInventory"/>、<see cref="CampaignEconomyLedger"/>、<see cref="AssemblyMaterials"/>、
    ///   <see cref="ProductionService"/>、<see cref="ResearchService"/>、<see cref="SandboxService"/> 统一读取 <see cref="IsCreativeInfiniteResources"/>。
    /// - 瞬间建造：供 <see cref="HomeGridService"/>、<see cref="PlanningService"/>（以及可选接入的施工层）统一读取 <see cref="IsCreativeInstantBuild"/>
    ///   并调用 <see cref="CompleteBuildingInstantly"/> / <see cref="CompleteBeltPlanInstantly"/> 立即把虚影与规划转为已建成状态，不消耗材料、不留未完工工单。
    /// </summary>
    public static class CreativeModeService
    {
        /// <summary>本进程内通过创造模式瞬间完工的次数（自检读点）。</summary>
        public static int InstantBuildCount { get; private set; }

        public static void ResetCountersForTests() => InstantBuildCount = 0;

        /// <summary>当前战役是否处于创造模式（沙盒创造开关，或开发/内测 GM 免费创造覆写；普通玩家存档恒为 false）。O(1)。</summary>
        public static bool IsCreative(CampaignState state) =>
            SandboxService.IsCreative(state)
#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
            || (state != null && GM.GmSessionService.FreeCreativeOverride)
#endif
            ;

        /// <summary>资源无限判定：建造 / 制造 / 装配 / 研究 / 关键材料换取不缺料、不消耗资源。O(1)。</summary>
        public static bool IsCreativeInfiniteResources(CampaignState state) => IsCreative(state);

        /// <summary>瞬间建造判定：建筑虚影、搬迁/升级虚影、传送带/管线/顶棚规划立即完工。O(1)。</summary>
        public static bool IsCreativeInstantBuild(CampaignState state) => IsCreative(state);

        /// <summary>
        /// 创造模式下把刚放下的建筑虚影（新建 / 搬迁 / 升级）立即完工：不扣材料、工单直接标完成、刷新电网 / 防御 / 生产索引与视觉标记。
        /// 非创造模式或找不到目标时返回 false。
        /// </summary>
        public static bool CompleteBuildingInstantly(CampaignState state, string buildingId, string workOrderId = null)
        {
            if (!IsCreativeInstantBuild(state) || string.IsNullOrEmpty(buildingId))
            {
                return false;
            }
            BuildingRecord building = FindBuilding(state, buildingId);
            if (building == null)
            {
                return false;
            }
            if (!string.IsNullOrEmpty(building.RelocateFromId))
            {
                return CompleteRelocationOrUpgradeInstantly(state, building, workOrderId);
            }
            if (building.ConstructionState == BuildingConstructionState.Operational)
            {
                MarkBuildOrderCompleted(state, buildingId, workOrderId);
                return false;
            }

            building.ConstructionState = BuildingConstructionState.Operational;
            building.Health = BuildingOps.MaxDurability(building.BuildingTypeId);
            building.ConstructionRequired = 0;
            building.ConstructionDelivered = 0;
            building.ExtraMaterialIds = null;
            building.ExtraRequired = null;
            building.ExtraDelivered = null;

            BuildingVisualFeed.Mark(building);
            Defense.DefenseService.OnConstructionCompleted(state, building);
            HomeGridService.ClaimCompletedFootprint(state, building);
            HomeValleyPowerGrid.Recompute(state);
            ProductionService.Sync(state, force: true);
            MarkBuildOrderCompleted(state, buildingId, workOrderId);
            HomeValleyConstruction.Touch();
            FeedbackCues.RaiseLocated(FeedbackCueId.BuildComplete, building.Position,
                FeedbackCues.BuildingLabel(building.BuildingId) + GameText.Get("home.wo.built"),
                FeedbackCues.BuildingTypeSfx(building.BuildingTypeId));
            InstantBuildCount++;
            return true;
        }

        /// <summary>创造模式下把搬迁或升级虚影立即完工，原建筑原子换位/升级并保留既有设置。</summary>
        public static bool CompleteRelocationOrUpgradeInstantly(CampaignState state, BuildingRecord ghost, string workOrderId = null)
        {
            if (!IsCreativeInstantBuild(state) || ghost == null || string.IsNullOrEmpty(ghost.RelocateFromId))
            {
                return false;
            }
            BuildingRecord[] records = state.BuildingRecords;
            if (records == null)
            {
                return false;
            }
            int sourceIndex = Array.FindIndex(records, b => b != null && b.BuildingId == ghost.RelocateFromId);
            if (sourceIndex < 0)
            {
                return false;
            }
            BuildingRecord source = records[sourceIndex];
            bool upgrade = HomeGridService.IsUpgradeGhost(ghost);
            string fromType = source.BuildingTypeId;
            var moved = new BuildingRecord
            {
                BuildingId = source.BuildingId,
                BuildingTypeId = ghost.BuildingTypeId,
                RegionId = source.RegionId,
                Position = ghost.Position,
                Rotation = ghost.Rotation,
                GridX = ghost.GridX,
                GridY = ghost.GridY,
                Health = upgrade ? BuildingOps.HealthAfterTypeChange(source.Health, fromType, ghost.BuildingTypeId) : source.Health,
                ConstructionState = source.ConstructionState == BuildingConstructionState.Damaged
                                    || source.ConstructionState == BuildingConstructionState.Disabled
                    ? source.ConstructionState
                    : BuildingConstructionState.Operational,
                PowerPriority = source.PowerPriority,
                PowerState = source.PowerState,
                Inventory = source.Inventory ?? Array.Empty<CargoEntry>(),
                QueueIds = source.QueueIds ?? Array.Empty<string>(),
                BlockedReason = source.BlockedReason,
                InvestedScrap = source.InvestedScrap,
                RelocateFromId = null,
                CustomName = source.CustomName,
                StoreFilter = source.StoreFilter,
                Tier = upgrade && ghost.Tier > 0 ? ghost.Tier : source.Tier,
                InvestedExtraIds = source.InvestedExtraIds != null ? (string[])source.InvestedExtraIds.Clone() : null,
                InvestedExtraAmounts = source.InvestedExtraAmounts != null ? (int[])source.InvestedExtraAmounts.Clone() : null,
            };

            var next = new List<BuildingRecord>(records.Length);
            for (int i = 0; i < records.Length; i++)
            {
                if (i == sourceIndex)
                {
                    next.Add(moved);
                }
                else if (records[i] != null && records[i].BuildingId != ghost.BuildingId)
                {
                    next.Add(records[i]);
                }
            }
            state.BuildingRecords = next.ToArray();
            HomeGridService.MapFor(state);
            HomeValleyPowerGrid.Recompute(state);
            MarkBuildOrderCompleted(state, ghost.BuildingId, workOrderId);
            HomeGridService.OnRelocationCompleted(state, moved);
            if (upgrade)
            {
                BuildingOps.OnUpgradeCompleted(state, moved);
            }
            ProductionService.Sync(state, force: true);
            HomeValleyConstruction.Touch();
            FeedbackCues.RaiseLocated(FeedbackCueId.BuildComplete, moved.Position,
                upgrade && ghost.Tier > 0
                    ? GameText.Format("building.upgrade.done", BuildingOps.NameOf(moved), moved.Tier)
                    : upgrade
                    ? GameText.Format("plan.upgrade.done", HomeGridService.DisplayName(fromType), HomeGridService.DisplayName(moved.BuildingTypeId))
                    : GameText.Format("ui.build.relocated_done", HomeGridService.DisplayName(moved.BuildingTypeId)),
                FeedbackCues.BuildingTypeSfx(moved.BuildingTypeId));
            InstantBuildCount++;
            return true;
        }

        /// <summary>
        /// 创造模式下把一份传送带 / 节点 / 地下传送带 / 管线 / 顶棚规划立即逐格建成入内核并移除规划虚影，不消耗材料。
        /// </summary>
        public static bool CompleteBeltPlanInstantly(CampaignState state, string planId)
        {
            if (!IsCreativeInstantBuild(state) || string.IsNullOrEmpty(planId))
            {
                return false;
            }
            string targetId = planId.StartsWith(HomeValleyConstruction.BeltPlanPrefix, StringComparison.Ordinal)
                              || planId.StartsWith(HomeValleyConstruction.RoofPlanPrefix, StringComparison.Ordinal)
                ? planId
                : HomeValleyConstruction.BeltPlanPrefix + planId;
            PlannedBeltRecord p = HomeValleyConstruction.FindPlan(state, targetId);
            if (p == null && !planId.StartsWith(HomeValleyConstruction.RoofPlanPrefix, StringComparison.Ordinal))
            {
                targetId = HomeValleyConstruction.RoofPlanPrefix + planId;
                p = HomeValleyConstruction.FindPlan(state, targetId);
            }
            if (p == null || p.CellState == null || p.Xs == null || p.Ys == null)
            {
                return false;
            }

            int built = 0;
            bool underground = !p.Roof && p.PipePiece == 0 && p.NodeKind == (int)BeltNodeKind.UndergroundIn;
            bool pipeUnderground = !p.Roof && p.Upgrade && p.PipePiece - 1 == (int)PipePieceKind.Underground;
            int step = underground || pipeUnderground ? 2 : 1;
            for (int i = 0; i < p.CellState.Length; i += step)
            {
                if (p.CellState[i] != 0)
                {
                    continue;
                }
                if (CommitPlannedCell(state, p, i))
                {
                    built += step;
                }
                else
                {
                    for (int k = 0; k < step && i + k < p.CellState.Length; k++)
                    {
                        p.CellState[i + k] = 2;
                        if (!p.Roof)
                        {
                            ClearMarker(HomeGridService.MapFor(state), new GridCell(p.Xs[i + k], p.Ys[i + k]));
                        }
                    }
                }
            }

            p.Delivered = 0;
            RemovePlanRecord(state, p);
            MarkBuildOrderCompleted(state, targetId, null);
            HomeValleyConstruction.Touch();
            if (built > 0)
            {
                InstantBuildCount++;
            }
            return built > 0;
        }

        /// <summary>
        /// 创造模式下把当前存档里所有尚未完工的建筑虚影与传送带/管线/顶棚规划一次性瞬建完成。
        /// 供非冲突入口或外部施工钩子按需调用；返回本次瞬建的对象数。
        /// </summary>
        public static int CompleteAllPendingGhosts(CampaignState state)
        {
            if (!IsCreativeInstantBuild(state) || state == null)
            {
                return 0;
            }
            int done = 0;
            BuildingRecord[] snapshot = state.BuildingRecords != null ? (BuildingRecord[])state.BuildingRecords.Clone() : Array.Empty<BuildingRecord>();
            foreach (BuildingRecord b in snapshot)
            {
                if (b != null && HomeValleyController.IsPlannedGhost(b) && CompleteBuildingInstantly(state, b.BuildingId))
                {
                    done++;
                }
            }
            PlannedBeltRecord[] plans = state.Grid?.PlannedBelts != null ? (PlannedBeltRecord[])state.Grid.PlannedBelts.Clone() : Array.Empty<PlannedBeltRecord>();
            foreach (PlannedBeltRecord p in plans)
            {
                if (p != null && !p.Destroyed && CompleteBeltPlanInstantly(state, HomeValleyConstruction.BeltPlanPrefix + p.PlanId))
                {
                    done++;
                }
            }
            PlannedBeltRecord[] roofs = state.Weather?.Roofs?.Plans != null ? (PlannedBeltRecord[])state.Weather.Roofs.Plans.Clone() : Array.Empty<PlannedBeltRecord>();
            foreach (PlannedBeltRecord rp in roofs)
            {
                if (rp != null && !rp.Destroyed && CompleteBeltPlanInstantly(state, HomeValleyConstruction.RoofPlanPrefix + rp.PlanId))
                {
                    done++;
                }
            }
            return done;
        }

        private static bool CommitPlannedCell(CampaignState state, PlannedBeltRecord p, int i)
        {
            if (p.Upgrade)
            {
                return CommitUpgradeCell(state, p, i);
            }
            if (p.Roof)
            {
                return RoofService.CommitBlock(state, p, i);
            }
            if (p.PipePiece > 0)
            {
                return CommitPipeCell(state, p, i);
            }
            if (!BeltNetworkService.IsRunning)
            {
                return false;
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
                    r = BeltNetworkService.TryPlaceNode(state, cell, (BeltDir)p.Dirs[i], p.Tier, (BeltNodeKind)p.NodeKind);
                    if (r.Ok)
                    {
                        ApplyNodeSettings(state, p, cell);
                    }
                    break;
                case BeltNodeKind.UndergroundIn:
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
                default:
                    r = BeltNetworkService.TryPlace(state, cell, (BeltDir)p.Dirs[i], p.Tier);
                    break;
            }
            if (!r.Ok)
            {
                map.SetBelt(cell, marker);
                return false;
            }
            p.CellState[i] = 1;
            return true;
        }

        private static bool CommitPipeCell(CampaignState state, PlannedBeltRecord p, int i)
        {
            if (!PipeNetworkService.IsRunning)
            {
                return false;
            }
            var cell = new GridCell(p.Xs[i], p.Ys[i]);
            HomeGridMap map = HomeGridService.MapFor(state);
            ushort marker = map.GetPipe(cell);
            map.SetPipe(cell, 0);
            var kind = (PipePieceKind)Math.Max(0, Math.Min((int)PipePieceKind.Underground, p.PipePiece - 1));
            PipeOpResult r = PipeNetworkService.TryPlace(state, cell, kind, p.Tier, p.Dirs[i]);
            if (!r.Ok)
            {
                map.SetPipe(cell, marker);
                return false;
            }
            if (p.PipeSettings != 0 && (kind == PipePieceKind.Tank || kind == PipePieceKind.Valve))
            {
                PlanSettings.ApplyToPiece(state, cell, kind == PipePieceKind.Tank ? PlanEntryKind.Tank : PlanEntryKind.Valve, p.PipeSettings, 0, 0);
            }
            p.CellState[i] = 1;
            return true;
        }

        private static bool CommitUpgradeCell(CampaignState state, PlannedBeltRecord p, int i)
        {
            var cell = new GridCell(p.Xs[i], p.Ys[i]);
            if (p.PipePiece > 0)
            {
                if (!PipeNetworkService.IsRunning)
                {
                    return false;
                }
                if (p.PipePiece - 1 == (int)PipePieceKind.Underground)
                {
                    if (i != 0 || p.Xs.Length < 2 || !PipeNetworkService.TryGetPiece(cell, out PipePieceKind uk, out int ut) || uk != PipePieceKind.Underground || ut != p.FromTier
                        || !PipeNetworkService.Kernel.TryGetCellInfo(cell.X, cell.Y, out PipeCellInfo ui) || !ui.UndergroundLinked
                        || ui.PartnerX != p.Xs[1] || ui.PartnerY != p.Ys[1]
                        || !PipeNetworkService.TrySetUndergroundTier(state, cell, p.Tier).Ok)
                    {
                        return false;
                    }
                    p.CellState[0] = 1;
                    p.CellState[1] = 1;
                    return true;
                }
                if (!PipeNetworkService.TryGetPiece(cell, out PipePieceKind pk, out int pt) || pk != PipePieceKind.Pipe || pt != p.FromTier
                    || !PipeNetworkService.TrySetTier(state, cell, p.Tier).Ok)
                {
                    return false;
                }
                p.CellState[i] = 1;
                return true;
            }
            if (!BeltNetworkService.IsRunning || !BeltNetworkService.TryGetPiece(cell, out BeltNodeKind kind, out int tier) || tier != p.FromTier)
            {
                return false;
            }
            bool under = p.NodeKind == (int)BeltNodeKind.UndergroundIn;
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
                HomeGridService.MapFor(state).SetBelt(new GridCell(p.Xs[1], p.Ys[1]), (ushort)(p.Tier + 1));
                p.CellState[1] = 1;
            }
            p.CellState[i] = 1;
            return true;
        }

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

        private static void ClearMarker(HomeGridMap map, GridCell cell)
        {
            if (HomeValleyConstruction.IsPlannedMarker(map.GetBelt(cell)))
            {
                map.SetBelt(cell, 0);
            }
            if (HomeValleyConstruction.IsPlannedMarker(map.GetPipe(cell)))
            {
                map.SetPipe(cell, 0);
            }
        }

        private static void RemovePlanRecord(CampaignState state, PlannedBeltRecord p)
        {
            if (p.Roof)
            {
                RoofService.RemovePlan(state, p);
                return;
            }
            PlannedBeltRecord[] old = state.Grid?.PlannedBelts;
            if (old == null)
            {
                return;
            }
            var keep = new List<PlannedBeltRecord>(old.Length);
            foreach (PlannedBeltRecord r in old)
            {
                if (r != null && !ReferenceEquals(r, p))
                {
                    keep.Add(r);
                }
            }
            state.Grid.PlannedBelts = keep.ToArray();
        }

        private static BuildingRecord FindBuilding(CampaignState state, string buildingId)
        {
            BuildingRecord b = HomeGridService.FindBuilding(state, buildingId);
            if (b != null)
            {
                return b;
            }
            foreach (BuildingRecord rec in state.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (rec != null && rec.BuildingId == buildingId)
                {
                    return rec;
                }
            }
            return null;
        }

        private static void MarkBuildOrderCompleted(CampaignState state, string targetId, string workOrderId)
        {
            WorkOrderRecord[] orders = state?.WorkOrders;
            if (orders == null)
            {
                return;
            }
            foreach (WorkOrderRecord o in orders)
            {
                if (o == null || o.Kind != WorkOrderKind.Build)
                {
                    continue;
                }
                bool match = !string.IsNullOrEmpty(workOrderId)
                    ? o.WorkOrderId == workOrderId
                    : o.TargetId == targetId && o.State != WorkOrderState.Completed && o.State != WorkOrderState.Cancelled && o.State != WorkOrderState.Failed;
                if (!match)
                {
                    continue;
                }
                o.State = WorkOrderState.Completed;
                o.Progress = o.Duration;
                o.AssignedMachineLogicId = 0;
                o.FailureReason = null;
            }
        }
    }
}
