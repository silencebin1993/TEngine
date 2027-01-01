#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Collections.Generic;
using GameConfig.fg;
using GameLogic.Campaign;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using TEngine;
using UnityEngine;

namespace GameLogic.GM
{
    /// <summary>
    /// GM 指令集 — 资源、物品、关键材料、研发科技、熔合图鉴、人类遗产与归还净化。
    /// 全部走正式账本 / 仓库 / 研发 / 净化公开入口，不制造假数据。
    /// </summary>
    public static partial class GmCommands
    {
        private static int _txSeq;

        private static bool TryState(out CampaignState state)
        {
            state = CampaignSession.Current;
            if (state == null)
            {
                GmSessionService.SetFeedback("当前尚未进入战役世界，请先新建或读取存档。");
                return false;
            }
            CampaignFgStateDomains.EnsureAll(state);
            return true;
        }

        private static Vector2 CurrentFocusWorldXZ(CampaignState state)
        {
            if (WorldView.Director.IsBound)
            {
                var f = WorldView.Director.StrategyFocus;
                return new Vector2(f.x, f.y);
            }
            return SignalUplinkService.CorePosition(state);
        }

        private static bool TryProduceViaLedger(CampaignState s, string txId, string resourceType, int amount, out string failReason)
        {
            var proposed = CampaignEconomyLedger.ProposeProduce(s, txId, "gm_console", resourceType, amount);
            if (!proposed.Success)
            {
                failReason = $"Propose:{proposed.FailureReason}";
                return false;
            }
            var reserved = CampaignEconomyLedger.Reserve(s, txId);
            if (!reserved.Success)
            {
                failReason = $"Reserve:{reserved.FailureReason}";
                return false;
            }
            var committed = CampaignEconomyLedger.Commit(s, txId);
            if (!committed.Success)
            {
                failReason = $"Commit:{committed.FailureReason}";
                return false;
            }
            failReason = null;
            return true;
        }

        public static bool AddScrap(int amount)
        {
            if (!TryState(out CampaignState s) || amount <= 0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            string txId = $"gm_scrap_{GameClock.Ticks}_{++_txSeq}";
            if (!TryProduceViaLedger(s, txId, CampaignEconomyLedger.ResourceScrap, amount, out string failReason))
            {
                Log.Warning($"[GM] 废料经账本入账失败（{failReason}），已回退直接加值。");
                s.Scrap += amount;
            }
            GmSessionService.MarkDone($"已发放废料 +{amount}（当前可用 {s.Scrap}）。");
            return true;
        }

        public static bool AddTechData(int amount)
        {
            if (!TryState(out CampaignState s) || amount <= 0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            string txId = $"gm_tech_{GameClock.Ticks}_{++_txSeq}";
            if (!TryProduceViaLedger(s, txId, CampaignEconomyLedger.ResourceTechData, amount, out string failReason))
            {
                Log.Warning($"[GM] 技术数据经账本入账失败（{failReason}），已回退直接加值。");
                s.TechData += amount;
            }
            GmSessionService.MarkDone($"已发放技术数据 +{amount}（当前可用 {s.TechData}）。");
            return true;
        }

        public static bool AddResearchPoints(int amount)
        {
            if (!TryState(out CampaignState s) || amount <= 0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            s.Research.Points += amount;
            ResearchService.Touch();
            GmSessionService.MarkDone($"已发放研究点 +{amount}（当前 {s.Research.Points} 点）。");
            return true;
        }

        public static bool SetSignalExposure(float target)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            float before = s.SignalExposure;
            float clamped = Mathf.Clamp(target, 0f, CampaignExposureLedger.MaxExposure);
            s.SignalExposure = clamped;
            RaidDirectorService.OnExposureChanged(s, before, clamped);
            GmSessionService.MarkDone($"已将信号暴露度调整为 {clamped:0}（原 {before:0}）。");
            return true;
        }

        public static bool AddItem(string itemId, int amount)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(itemId) || amount <= 0)
            {
                return false;
            }
            if (!ItemCatalog.TryGet(itemId, out ItemDef def))
            {
                GmSessionService.SetFeedback($"未在物品表找到物品：{itemId}");
                return false;
            }
            GmSessionService.BeginMutation();
            if (def.Id == "tech_data")
            {
                return AddTechData(amount);
            }
            if (def.Id == "research_points")
            {
                return AddResearchPoints(amount);
            }
            if (HomeInventory.IsStorable(def))
            {
                HomeInventory.Add(s, def, amount, clampToSpace: false);
                GmSessionService.MarkDone($"已向仓库发放【{def.Name}】×{amount}（当前库存 {HomeInventory.Stock(s, def)}）。");
                return true;
            }
            GmSessionService.SetFeedback($"【{def.Name}】属于实体或流体类别，请在对应页签（机体/建筑）操作。");
            return false;
        }

        public static bool FillAllSolidItems(int amountEach)
        {
            if (!TryState(out CampaignState s) || amountEach <= 0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int kinds = 0;
            foreach (ItemDef def in ItemCatalog.Items)
            {
                if (def != null && def.Form == ItemForm.Solid)
                {
                    HomeInventory.Add(s, def, amountEach, clampToSpace: false);
                    kinds++;
                }
            }
            GmSessionService.MarkDone($"已将全部 {kinds} 种固体材料/产物各补满 +{amountEach} 件。");
            return true;
        }

        public static bool GrantAllKeyMaterials()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int granted = 0;
            foreach (KeyMaterial k in QuestCatalog.KeyMaterials)
            {
                if (k == null)
                {
                    continue;
                }
                if (string.Equals(k.Kind, "blueprint", StringComparison.Ordinal))
                {
                    CampaignEventLedger.TryGrant(s, CampaignObjectiveTracker.BlueprintEventId(k.Id), "GmKeyMaterial", s.PlaySeconds, k.Id);
                    granted++;
                }
                else if (ItemCatalog.TryGet(k.Id, out ItemDef def))
                {
                    if (HomeInventory.Stock(s, def) < 2)
                    {
                        HomeInventory.Add(s, def, 2 - HomeInventory.Stock(s, def), clampToSpace: false);
                    }
                    granted++;
                }
            }
            CampaignObjectiveTracker.Recompute(s);
            GmSessionService.MarkDone($"已发放全部 {granted} 件主线关键材料与核心蓝图（熔炉心、防腐涂层蓝图、反应核、超算残核、巨构蓝图）。");
            return true;
        }

        public static bool UnlockAllResearch()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int ready = ResearchService.CompleteAllReady(s);
            var allIds = new List<string>(ResearchCatalog.Nodes.Count);
            foreach (ResearchNodeDef n in ResearchCatalog.Nodes)
            {
                if (n != null && !ResearchService.IsCompleted(s, n.Id))
                {
                    allIds.Add(n.Id);
                }
            }
            if (allIds.Count > 0)
            {
                ResearchService.CompleteForTests(s, allIds.ToArray());
            }
            GmSessionService.MarkDone($"已解锁全部科技树研究节点（本次新增 {ready + allIds.Count} 项，总计 {ResearchCatalog.Nodes.Count} 项）。");
            return true;
        }

        public static bool UnlockResearchBranch(string branchId)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(branchId))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            var ids = new List<string>();
            foreach (ResearchNodeDef n in ResearchCatalog.Nodes)
            {
                if (n != null && n.Branch != null && string.Equals(n.Branch.Id, branchId, StringComparison.Ordinal) && !ResearchService.IsCompleted(s, n.Id))
                {
                    ids.Add(n.Id);
                }
            }
            if (ids.Count > 0)
            {
                ResearchService.CompleteForTests(s, ids.ToArray());
            }
            string branchName = ResearchCatalog.TryGetBranch(branchId, out ResearchBranchDef b) ? b.Name : branchId;
            GmSessionService.MarkDone($"已解锁【{branchName}】分支全部研究节点（新增 {ids.Count} 项）。");
            return true;
        }

        public static bool UnlockAllFusionAndReactionsAndRange()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            FusionService.EnsureState(s);
            var discovered = new List<string>(s.Research.Fusion.Discovered ?? Array.Empty<string>());
            int newFusion = 0;
            foreach (FusionRecipeDef r in FusionCatalog.Recipes)
            {
                if (r != null && !discovered.Contains(r.Id))
                {
                    discovered.Add(r.Id);
                    newFusion++;
                }
            }
            s.Research.Fusion.Discovered = discovered.ToArray();

            int reactions = 0;
            var reactionTable = ConfigSystem.Instance.Tables?.TbReaction;
            if (reactionTable != null)
            {
                foreach (Reaction row in reactionTable.DataList)
                {
                    if (row != null && !string.IsNullOrEmpty(row.Id))
                    {
                        ReactionDiscoveryService.OnReactionDiscovered(s, row.Id, HomeValleyLayout.RegionId, null);
                        reactions++;
                    }
                }
            }

            // 解锁全部 4 种靶场靶子（重甲/高速/集群/护盾）
            TestRangeService.NoteEnemyDefeated(s, "enemy_armorbot");
            TestRangeService.NoteEnemyDefeated(s, "enemy_scout");
            TestRangeService.NoteEnemyDefeated(s, "enemy_jammer");
            TestRangeService.NoteEnemyDefeated(s, "enemy_repairbot");

            GmSessionService.MarkDone($"已解锁全部熔合配方（+{newFusion}）、{reactions} 条反应图鉴及全部 4 种靶场靶子。");
            return true;
        }

        public static bool GrantAllHeritage()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int count = 0;
            var table = ConfigSystem.Instance.Tables?.TbHeritage;
            if (table != null)
            {
                foreach (Heritage h in table.DataList)
                {
                    if (h != null && !string.IsNullOrEmpty(h.Id) && !HeritageService.IsObtained(s, h.Id))
                    {
                        HeritageService.ObtainFromTrade(s, h.Id);
                        count++;
                    }
                }
            }
            GmSessionService.MarkDone($"已收集全部人类遗产（本次新增 {count} 件，含旧世重炮图纸与档案）。");
            return true;
        }

        public static bool SpawnLootPickPacket(string faction)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            string fac = string.IsNullOrEmpty(faction) ? "foundry" : faction;
            Vector2 at = CurrentFocusWorldXZ(s);
            LootPackageRecord pkt = LootPickService.GrantEventPacket(s, fac, at);
            if (pkt == null)
            {
                GmSessionService.SetFeedback("生成三选一数据包失败，请检查阵营配置。");
                return false;
            }
            GmSessionService.MarkDone($"已发放 1 份【{fac}】阵营三选一战利品数据包，可在「全界面直达→待分拣数据包」打开挑选。");
            return true;
        }

        public static bool PurifyAroundFocus(int radiusCells)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            HomeGridMap map = HomeGridService.MapFor(s);
            Vector2 focus = CurrentFocusWorldXZ(s);
            GridCell center = GridCell.FromWorld(focus);
            int r = Mathf.Clamp(radiusCells, 5, 160);
            int r2 = r * r;
            int cleaned = 0;
            for (int dy = -r; dy <= r; dy++)
            {
                for (int dx = -r; dx <= r; dx++)
                {
                    if (dx * dx + dy * dy > r2)
                    {
                        continue;
                    }
                    var cell = new GridCell(center.X + dx, center.Y + dy);
                    if (map.GetPollution(cell) > 0)
                    {
                        map.SetPollution(cell, 0);
                        cleaned++;
                    }
                }
            }
            map.RecountReturnedCells();
            PurificationService.CheckMilestones(s);
            GmSessionService.MarkDone($"已净化镜头周围半径 {r} 格区域（本次净格 {cleaned}，累计归还 {PurificationService.ReturnedArea(s)} 格）。");
            return true;
        }

        /// <summary>一键大满贯：全内容、全科技、全关键材料、全熔合与图鉴、全资料库、全遗产、全 5 槽、全迷雾 + 充足起步资源。</summary>
        public static bool UnlockEverythingAllInOne()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            AddScrap(10000);
            AddTechData(2000);
            AddResearchPoints(1000);
            FillAllSolidItems(200);
            GrantAllKeyMaterials();
            UnlockAllResearch();
            UnlockAllFusionAndReactionsAndRange();
            GrantAllHeritage();
            UnlockAllComponentsAndChassis();
            GrantAllCoreFirmwares();
            UnlockAllRegionsAndTerritories();
            UnlockAllNarrativeEntries();
            RevealAllFogOfWar();
            GmSessionService.SetUnlockAllSignalSlots(true);
            GmSessionService.MarkDone("已执行一键全解锁：全科技、全建筑、全机体组件、全核心固件、全关键材料、全图鉴资料与全图迷雾均已开启！");
            return true;
        }
    }
}
#endif
