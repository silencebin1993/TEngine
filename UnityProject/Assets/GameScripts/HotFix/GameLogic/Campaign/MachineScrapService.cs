using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Primitive;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign
{
    /// <summary>
    /// FG-GAP-100：主动报废/拆解家园机器的唯一业务入口。
    /// - 校验机器状态：未知/已阵亡/应急保护（紧急救援机）/信号接入中/远征或投送途中/装配站出口内/家园最后一台可用机器，均拒绝并返回明确文本键原因（零副作用）。
    /// - 按装配材料表（<see cref="AssemblyMaterials.For"/>）与调参比例（<c>eco.machine.scrap_refund_ratio</c>，缺省 0.5）回收材料入仓（仓库满时由
    ///   <see cref="HomeValleyConstruction.ReturnMaterials"/> 自动落地并生成系统返还搬运单，安全不丢件）。
    /// - 若该蓝图不再被其他存活机器或未终结工厂队列占用，将蓝图草稿上绑定的物理固件芯片经 <see cref="PrimitiveInventory.ReturnDraftChipSafe"/> 安全返还至固件库（仓满转待领取，不丢件）。
    /// - 清理在办工单、改造队列、携带货舱/黑匣子/遗产/数据包、信号安全模式与最近接入历史、装配登记与战斗内核单位，最后从 <see cref="MachineRegistry"/> 移除并立即同步至
    ///   <see cref="CampaignState.MachineRecords"/>，释放信号带宽且确保存读档一致。
    /// </summary>
    public static class MachineScrapService
    {
        public const string TuningRefundRatioKey = "eco.machine.scrap_refund_ratio";
        public const float DefaultRefundRatio = 0.5f;

        public const string CodeOk = "ok";
        public const string CodeUnknown = "unknown";
        public const string CodeDead = "dead";
        public const string CodeProtected = "protected";
        public const string CodeUplinked = "uplinked";
        public const string CodeOnExpedition = "on_expedition";
        public const string CodeInFactory = "in_factory";
        public const string CodeLastMachine = "last_machine";

        public readonly struct ScrapCheckResult
        {
            public readonly bool CanScrap;
            public readonly string Code;
            public readonly string Reason;

            private ScrapCheckResult(bool canScrap, string code, string reason)
            {
                CanScrap = canScrap;
                Code = code;
                Reason = reason;
            }

            public static ScrapCheckResult Ok() => new ScrapCheckResult(true, CodeOk, string.Empty);
            public static ScrapCheckResult Deny(string code, string reason) => new ScrapCheckResult(false, code, reason ?? string.Empty);
        }

        public sealed class ScrapPreview
        {
            public int MachineLogicId;
            public string MachineName;
            public float RefundRatio;
            public ItemStackRecord[] Materials = Array.Empty<ItemStackRecord>();
            public int FallbackScrap;
            public readonly List<string> ReturnChipPartIds = new List<string>();
            public float FreedBandwidth;
        }

        public readonly struct ScrapResult
        {
            public readonly bool Success;
            public readonly string Code;
            public readonly string Message;
            public readonly ItemStackRecord[] RecycledMaterials;
            public readonly int FallbackScrap;
            public readonly int ReturnedChipsToBag;
            public readonly int ReturnedChipsToPending;
            public readonly int GroundedMaterialsTotal;
            public readonly float FreedBandwidth;

            public ScrapResult(bool success, string code, string message, ItemStackRecord[] recycledMaterials = null,
                int fallbackScrap = 0, int returnedChipsToBag = 0, int returnedChipsToPending = 0,
                int groundedMaterialsTotal = 0, float freedBandwidth = 0f)
            {
                Success = success;
                Code = code;
                Message = message ?? string.Empty;
                RecycledMaterials = recycledMaterials ?? Array.Empty<ItemStackRecord>();
                FallbackScrap = fallbackScrap;
                ReturnedChipsToBag = returnedChipsToBag;
                ReturnedChipsToPending = returnedChipsToPending;
                GroundedMaterialsTotal = groundedMaterialsTotal;
                FreedBandwidth = freedBandwidth;
            }

            public static ScrapResult Fail(string code, string message) => new ScrapResult(false, code, message);
        }

        /// <summary>报废材料回收比例（默认 0.5，限制在 [0.1, 1.0]）。</summary>
        public static float RefundRatio
        {
            get
            {
                float v = GridContent.TryGetTuning(TuningRefundRatioKey, out float t) ? t : DefaultRefundRatio;
                return Mathf.Clamp(v, 0.1f, 1f);
            }
        }

        /// <summary>这台机器占用的信号带宽（机型基础带宽 + 蓝图版本额外带宽，如信号中继模块）。</summary>
        public static float BandwidthCostOf(CampaignState state, MachineRecord m)
        {
            if (m == null)
            {
                return 0f;
            }
            HomeValleyLayout.MachineBandwidthCost.TryGetValue(m.ChassisId ?? string.Empty, out float baseCost);
            BlueprintVersionRecord ver = ResolveBlueprintVersion(state, m);
            float extra = ver != null ? Math.Max(0, ver.BandwidthCost) : 0f;
            return baseCost + extra;
        }

        /// <summary>当前家园全部存活机器的信号带宽占用总和（供名册/自检验证释放带宽）。</summary>
        public static float TotalAliveBandwidth(CampaignState state)
        {
            float sum = 0f;
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m != null && m.IsAlive)
                {
                    sum += BandwidthCostOf(state, m);
                }
            }
            return sum;
        }

        /// <summary>判定一台机器是否受“不可报废保护”（目前为应急救援机）。</summary>
        public static bool IsProtected(MachineRecord m) =>
            m != null && m.ChassisId == HomeValleyLayout.ErcRescueChassisId;

        /// <summary>判定机器当前是否处于“接入中 / 过渡接入中 / 直控中”。</summary>
        public static bool IsMachineUplinked(CampaignState state, int logicId)
        {
            if (logicId <= 0)
            {
                return false;
            }
            if (SignalUplinkService.IsUplinked(state, logicId) || SignalUplinkService.PendingTargetLogicId == logicId)
            {
                return true;
            }
            return state?.ControlHandoff != null && state.ControlHandoff.ControlledLogicId == logicId;
        }

        /// <summary>校验机器是否允许主动报废（零副作用；UI 按钮、确认前检查与执行入口共用同一套规则）。</summary>
        public static ScrapCheckResult CheckCanScrap(CampaignState state, int logicId)
        {
            if (state == null || logicId <= 0 || !MachineRegistry.TryGetRecord(logicId, out MachineRecord m) || m == null)
            {
                return ScrapCheckResult.Deny(CodeUnknown, GameText.Get("roster.scrap.err.unknown"));
            }
            string who = MachineNaming.Short(m);
            if (!m.IsAlive)
            {
                return ScrapCheckResult.Deny(CodeDead, GameText.Format("roster.scrap.err.dead", who));
            }
            if (IsProtected(m))
            {
                return ScrapCheckResult.Deny(CodeProtected, GameText.Format("roster.scrap.err.protected", who));
            }
            if (IsMachineUplinked(state, logicId))
            {
                return ScrapCheckResult.Deny(CodeUplinked, GameText.Format("roster.scrap.err.uplinked", who));
            }
            if (MachineRoster.IsAway(m) || DropPodService.PodCarrying(state, logicId) != null)
            {
                return ScrapCheckResult.Deny(CodeOnExpedition, GameText.Format("roster.scrap.err.on_expedition", who));
            }
            if (m.IsInFactory)
            {
                return ScrapCheckResult.Deny(CodeInFactory, GameText.Format("roster.scrap.err.in_factory", who));
            }
            // 家园至少保留一台可用（存活且非救援机）机器，防止玩家主动拆空家园导致软锁。
            int usableHome = 0;
            foreach (MachineRecord r in MachineRegistry.AllRecords)
            {
                if (r != null && r.IsAlive && !IsProtected(r) && MachineRoster.IsHome(r) && DropPodService.PodCarrying(state, r.LogicId) == null)
                {
                    usableHome++;
                }
            }
            if (usableHome <= 1)
            {
                return ScrapCheckResult.Deny(CodeLastMachine, GameText.Get("roster.scrap.err.last_machine"));
            }
            return ScrapCheckResult.Ok();
        }

        /// <summary>预估报废回收清单（供二次确认框与执行复用同一算法，保证预览与实收一致）。</summary>
        public static ScrapPreview PreviewScrap(CampaignState state, int logicId)
        {
            var preview = new ScrapPreview
            {
                MachineLogicId = logicId,
                RefundRatio = RefundRatio,
            };
            if (state == null || !MachineRegistry.TryGetRecord(logicId, out MachineRecord m) || m == null)
            {
                return preview;
            }
            preview.MachineName = MachineNaming.Short(m);
            preview.FreedBandwidth = BandwidthCostOf(state, m);

            BlueprintVersionRecord version = ResolveBlueprintVersion(state, m);
            ItemStackRecord[] fullMats = version != null ? AssemblyMaterials.For(version) : Array.Empty<ItemStackRecord>();
            if (fullMats.Length > 0)
            {
                var recycled = new List<ItemStackRecord>(fullMats.Length);
                foreach (ItemStackRecord s in fullMats)
                {
                    if (s == null || string.IsNullOrEmpty(s.ItemId) || s.Amount <= 0)
                    {
                        continue;
                    }
                    int qty = Math.Max(1, Math.Min(s.Amount, (int)Math.Floor(s.Amount * preview.RefundRatio + 1e-6f)));
                    recycled.Add(new ItemStackRecord { ItemId = s.ItemId, Amount = qty });
                }
                preview.Materials = recycled.ToArray();
            }
            else
            {
                int baseScrap = version != null && version.ScrapCost > 0
                    ? version.ScrapCost
                    : ResolveFallbackScrapCost(m);
                if (baseScrap > 0)
                {
                    preview.FallbackScrap = Math.Max(1, (int)Math.Floor(baseScrap * preview.RefundRatio + 1e-6f));
                }
            }

            CollectReturnableDraftChips(state, m, version, preview.ReturnChipPartIds);
            return preview;
        }

        /// <summary>执行主动报废/拆解（简化签名，供名册/UI 调用）。</summary>
        public static bool TryScrap(CampaignState state, int logicId, out string message)
        {
            bool ok = TryScrap(state, logicId, out ScrapResult res);
            message = res.Message;
            return ok;
        }

        /// <summary>执行主动报废/拆解：完整校验、回收材料、返还固件芯片、清理在办工单与内核单位、释放带宽并写回存档记录。</summary>
        public static bool TryScrap(CampaignState state, int logicId, out ScrapResult result)
        {
            ScrapCheckResult check = CheckCanScrap(state, logicId);
            if (!check.CanScrap)
            {
                result = ScrapResult.Fail(check.Code, check.Reason);
                return false;
            }
            if (!MachineRegistry.TryGetRecord(logicId, out MachineRecord m) || m == null)
            {
                result = ScrapResult.Fail(CodeUnknown, GameText.Get("roster.scrap.err.unknown"));
                return false;
            }

            ScrapPreview preview = PreviewScrap(state, logicId);
            string who = MachineNaming.Short(m);
            Vector2 at = MachineRegistry.TryGetLivePosition(logicId, out Vector2 live) ? live : m.WorldPosition;
            if (float.IsNaN(at.x) || float.IsNaN(at.y))
            {
                at = HomeValleyLayout.Core.Position;
            }

            // 1. 清理这台机器手上的工单与等待改造的工厂队列项，避免残留孤儿记录。
            HomeValleyWorkOrders.ReleaseForScrap(state, logicId, at);
            CancelRetrofitQueuesForMachine(state, logicId);

            // 2. 妥善返还机器携带的货舱物资、数据包、人类遗产与代携黑匣子（绝不静默丢件）。
            int groundedTotal = 0;
            if (m.Cargo != null && m.Cargo.Length > 0)
            {
                for (int i = 0; i < m.Cargo.Length; i++)
                {
                    CargoEntry entry = m.Cargo[i];
                    if (entry != null && entry.Amount > 0 && !string.IsNullOrEmpty(entry.ResourceType))
                    {
                        HomeValleyConstruction.ReturnMaterials(state, at, entry.ResourceType, entry.Amount,
                            $"scrap:{logicId}:cargo:{i}");
                        groundedTotal += HomeValleyConstruction.LastReturnedGrounded;
                    }
                }
                m.Cargo = Array.Empty<CargoEntry>();
            }
            LootPickService.OnMachineDied(state, m, at);
            HeritageService.OnMachineDied(state, m, at);
            DropCarriedQuestItems(state, logicId);

            // 3. 按装配材料表比例回收材料入仓（仓库满时由 ReturnMaterials 自动落地并排搬运单）。
            if (preview.Materials.Length > 0)
            {
                foreach (ItemStackRecord s in preview.Materials)
                {
                    if (s == null || s.Amount <= 0 || string.IsNullOrEmpty(s.ItemId))
                    {
                        continue;
                    }
                    string resourceType = ItemCatalog.ResourceTypeOf(s.ItemId);
                    HomeValleyConstruction.ReturnMaterials(state, at, resourceType, s.Amount,
                        $"scrap:{logicId}:mat:{s.ItemId}");
                    groundedTotal += HomeValleyConstruction.LastReturnedGrounded;
                    if (ItemCatalog.TryGet(s.ItemId, out ItemDef def))
                    {
                        ProductionStats.RecordUnits(state, def, s.Amount, produced: true);
                    }
                }
            }
            else if (preview.FallbackScrap > 0)
            {
                HomeValleyConstruction.ReturnMaterials(state, at, CampaignEconomyLedger.ResourceScrap, preview.FallbackScrap,
                    $"scrap:{logicId}:scrap");
                groundedTotal += HomeValleyConstruction.LastReturnedGrounded;
                ProductionStats.RecordResource(state, CampaignEconomyLedger.ResourceScrap, preview.FallbackScrap, produced: true);
            }

            // 4. 安全返还独占蓝图草稿上绑定的物理固件芯片（仓满转待领取，不丢件）。
            int chipsBag = 0;
            int chipsPending = 0;
            if (preview.ReturnChipPartIds.Count > 0)
            {
                BlueprintVersionRecord version = ResolveBlueprintVersion(state, m);
                foreach (string partId in preview.ReturnChipPartIds)
                {
                    if (PrimitiveInventory.ReturnDraftChipSafe(state, partId, out bool wentPending))
                    {
                        if (wentPending)
                        {
                            chipsPending++;
                        }
                        else
                        {
                            chipsBag++;
                        }
                        ClearSlotPartReference(version, partId);
                    }
                }
            }

            // 5. 解除装配登记、清理信号安全模式/最近接入历史，从所有战斗内核移除单位。
            MachineLoadoutRegistry.Unregister(logicId);
            CleanupSignalReferences(state, logicId);
            foreach (CombatSite site in CombatSites.All)
            {
                if (site != null && !site.IsDisposed)
                {
                    site.RemoveMachine(logicId, export: false);
                }
            }

            // 6. 从名册移除并立即写回 CampaignState（保证存读档一致、释放信号带宽）。
            MachineRegistry.RemoveScrappedMachine(logicId);
            MachineRoster.Touch();
            MachineRegistry.ExportToCampaignState(state);

            string yieldText = FormatYieldSummary(preview);
            string bwText = preview.FreedBandwidth.ToString("0.#", CultureInfo.InvariantCulture);
            int totalChips = chipsBag + chipsPending;
            string msg = totalChips > 0
                ? GameText.Format("roster.scrap.ok_chips", who, yieldText, totalChips.ToString(CultureInfo.InvariantCulture), bwText)
                : GameText.Format("roster.scrap.ok", who, yieldText, bwText);
            FeedbackCues.RaiseLocated(FeedbackCueId.CommandAck, at, msg);

            result = new ScrapResult(true, CodeOk, msg, preview.Materials, preview.FallbackScrap,
                chipsBag, chipsPending, groundedTotal, preview.FreedBandwidth);
            return true;
        }

        /// <summary>格式化预估回收材料文本（如“基础结构件 ×2、控制电路 ×1”），供确认框与成功提示共用。</summary>
        public static string FormatYieldSummary(ScrapPreview preview)
        {
            if (preview == null)
            {
                return GameText.Get("roster.scrap.yield_none");
            }
            if (preview.Materials != null && preview.Materials.Length > 0)
            {
                var parts = new List<string>(preview.Materials.Length);
                foreach (ItemStackRecord s in preview.Materials)
                {
                    if (s == null || s.Amount <= 0)
                    {
                        continue;
                    }
                    string name = ItemCatalog.TryGet(s.ItemId, out ItemDef def) && !string.IsNullOrEmpty(def.Name)
                        ? def.Name
                        : HomeValleyConstruction.MaterialName(ItemCatalog.ResourceTypeOf(s.ItemId));
                    parts.Add(GameText.Format("roster.scrap.yield_item", name, s.Amount.ToString(CultureInfo.InvariantCulture)));
                }
                if (parts.Count > 0)
                {
                    return string.Join(GameText.Get("rules.sep_dot"), parts);
                }
            }
            if (preview.FallbackScrap > 0)
            {
                return GameText.Format("roster.scrap.yield_item",
                    HomeValleyConstruction.MaterialName(CampaignEconomyLedger.ResourceScrap),
                    preview.FallbackScrap.ToString(CultureInfo.InvariantCulture));
            }
            return GameText.Get("roster.scrap.yield_none");
        }

        private static BlueprintVersionRecord ResolveBlueprintVersion(CampaignState state, MachineRecord m)
        {
            if (state == null || m == null || string.IsNullOrEmpty(m.BlueprintId))
            {
                return null;
            }
            BlueprintRecord bp = BlueprintEditorService.Find(state, m.BlueprintId);
            if (bp?.Versions == null || bp.Versions.Length == 0)
            {
                return null;
            }
            foreach (BlueprintVersionRecord v in bp.Versions)
            {
                if (v != null && v.Version == m.BlueprintVersion)
                {
                    return v;
                }
            }
            foreach (BlueprintVersionRecord v in bp.Versions)
            {
                if (v != null && v.Version == bp.ActiveVersion)
                {
                    return v;
                }
            }
            return bp.Versions[bp.Versions.Length - 1];
        }

        private static int ResolveFallbackScrapCost(MachineRecord m)
        {
            if (m == null)
            {
                return 0;
            }
            if (!string.IsNullOrEmpty(m.BlueprintId)
                && HomeValleyLayout.FactoryProduceDefaults.TryGetValue(m.BlueprintId, out HomeValleyLayout.ProduceBlueprintDefault def))
            {
                return def.ScrapCost;
            }
            if (m.ChassisId == HomeValleyLayout.Erc003ChassisId)
            {
                return 60;
            }
            if (m.ChassisId == Content.ChassisCatalog.ChassisHoverId)
            {
                return 55;
            }
            return 35;
        }

        private static void CollectReturnableDraftChips(CampaignState state, MachineRecord m, BlueprintVersionRecord version, List<string> into)
        {
            into.Clear();
            if (state?.PrimitiveChips == null || m == null || string.IsNullOrEmpty(m.BlueprintId) || version?.CircuitSlotPartIds == null)
            {
                return;
            }
            // 若仍有其他存活机器或未终结工厂队列项共用同一蓝图，则蓝图草稿上的芯片仍在使用中，不可拆走。
            foreach (MachineRecord other in MachineRegistry.AllRecords)
            {
                if (other != null && other.IsAlive && other.LogicId != m.LogicId && other.BlueprintId == m.BlueprintId)
                {
                    return;
                }
            }
            foreach (FactoryQueueItemRecord q in state.FactoryQueues ?? Array.Empty<FactoryQueueItemRecord>())
            {
                if (q != null && q.BlueprintId == m.BlueprintId
                    && q.State != FactoryQueueState.Completed && q.State != FactoryQueueState.Cancelled && q.State != FactoryQueueState.Failed)
                {
                    return;
                }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string partId in version.CircuitSlotPartIds)
            {
                if (string.IsNullOrEmpty(partId) || !seen.Add(partId))
                {
                    continue;
                }
                PrimitiveChipRecord chip = PrimitiveInventory.Find(state, partId);
                if (chip != null && chip.State == PrimitiveChipState.Draft
                    && chip.DraftBlueprintId == m.BlueprintId
                    && string.IsNullOrEmpty(chip.ReservedByTransactionId))
                {
                    into.Add(partId);
                }
            }
        }

        private static void ClearSlotPartReference(BlueprintVersionRecord version, string partId)
        {
            if (version?.CircuitSlotPartIds == null || string.IsNullOrEmpty(partId))
            {
                return;
            }
            for (int i = 0; i < version.CircuitSlotPartIds.Length; i++)
            {
                if (version.CircuitSlotPartIds[i] == partId)
                {
                    version.CircuitSlotPartIds[i] = null;
                }
            }
        }

        private static void CancelRetrofitQueuesForMachine(CampaignState state, int logicId)
        {
            if (state?.FactoryQueues == null)
            {
                return;
            }
            foreach (FactoryQueueItemRecord q in state.FactoryQueues)
            {
                if (q != null && q.Kind == FactoryQueueKind.Retrofit && q.TargetMachineLogicId == logicId
                    && q.State != FactoryQueueState.Completed && q.State != FactoryQueueState.Cancelled && q.State != FactoryQueueState.Failed)
                {
                    HomeValleyFactory.TryCancel(state, q.QueueItemId);
                }
            }
        }

        private static void DropCarriedQuestItems(CampaignState state, int logicId)
        {
            if (state?.RegionQuestItems == null)
            {
                return;
            }
            foreach (RegionQuestItemRecord q in state.RegionQuestItems)
            {
                if (q != null && q.State == RegionQuestItemState.Carried && q.CarrierLogicId == logicId)
                {
                    BlackBoxService.DropFromCarrier(state, q);
                }
            }
        }

        private static void CleanupSignalReferences(CampaignState state, int logicId)
        {
            if (state?.SignalCore == null)
            {
                return;
            }
            if (state.SignalCore.SafeModes != null && state.SignalCore.SafeModes.Length > 0)
            {
                state.SignalCore.SafeModes = state.SignalCore.SafeModes.Where(e => e != null && e.LogicId != logicId).ToArray();
            }
            if (state.SignalCore.RecentUplinks != null && state.SignalCore.RecentUplinks.Length > 0)
            {
                state.SignalCore.RecentUplinks = state.SignalCore.RecentUplinks.Where(id => id != logicId).ToArray();
            }
        }
    }
}
