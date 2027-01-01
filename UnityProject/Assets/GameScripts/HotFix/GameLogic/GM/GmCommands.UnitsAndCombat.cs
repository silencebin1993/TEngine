#if UNITY_EDITOR || DEVELOPMENT_BUILD || BINGAMES_GM_ENABLED
using System;
using System.Collections.Generic;
using System.Linq;
using BinGames.Sim.Combat;
using GameConfig.fg;
using GameLogic.Campaign;
using GameLogic.Campaign.Blueprint;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Endgame;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Primitive;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.Signal;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Stage;
using UnityEngine;

namespace GameLogic.GM
{
    /// <summary>
    /// GM 指令集 — 8 底盘刷机、组件固件发放、满血全修、信号接入、52 种敌军、突袭波次、5 大首领战与 7 大世界事件。
    /// 全部走真实 MachineRegistry / CombatSite / EnemySpawnBuilder / RaidDirectorService / EventDirectorService 入口。
    /// </summary>
    public static partial class GmCommands
    {
        private static int _enemySerial;

        private sealed class GmEnemySiteContext : IEnemySiteContext
        {
            private readonly string _regionId;
            private readonly Vector2 _anchor;

            public GmEnemySiteContext(string regionId, Vector2 anchor)
            {
                _regionId = regionId;
                _anchor = anchor;
            }

            public string RegionId => _regionId;
            public bool TryAnchor(string anchorId, out Vector2 position)
            {
                position = _anchor;
                return true;
            }
            public string AdaptationIdFor(CampaignState state) => null;
            public bool AnchoredJamField => false;
        }

        private static string CurrentObservedSiteId()
        {
            string id = WorldView.ObservedSiteId;
            if (!string.IsNullOrEmpty(id) && WorldSimulation.IsSiteLoaded(id))
            {
                return id;
            }
            return HomeValleyLayout.RegionId;
        }

        private static CombatSite CurrentCombatSite()
        {
            string siteId = CurrentObservedSiteId();
            return CombatSites.Get(siteId) ?? CombatSites.Get(HomeValleyLayout.RegionId);
        }

        // ── 机体刷出、解锁与装配 ──────────────────────────────────────────────────

        public static bool UnlockAllComponentsAndChassis()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            var unlocked = new HashSet<string>(s.UnlockedContentIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            int added = 0;
            foreach (KeyValuePair<string, MechanicalContentDef> kv in MechanicalContentFacade.All)
            {
                if (!string.IsNullOrEmpty(kv.Key) && unlocked.Add(kv.Key))
                {
                    added++;
                }
            }
            s.UnlockedContentIds = unlocked.ToArray();
            GmSessionService.MarkDone($"已解锁全部底盘、24 种作战组件与机械部件目录（本次新增 {added} 项，总计 {unlocked.Count} 项）。");
            return true;
        }

        private static BlueprintRecord EnsureBlueprintForChassis(CampaignState s, string chassisId, string preferredBlueprintId)
        {
            HomeValleyFactory.EnsureBlueprintsSeeded(s);
            if (!string.IsNullOrEmpty(preferredBlueprintId))
            {
                BlueprintRecord existing = BlueprintEditorService.Find(s, preferredBlueprintId);
                if (existing != null && existing.ActiveVersion > 0)
                {
                    return existing;
                }
            }
            // 优先复用已有同底盘蓝图
            if (s.BlueprintRecords != null)
            {
                for (int i = 0; i < s.BlueprintRecords.Length; i++)
                {
                    BlueprintRecord bp = s.BlueprintRecords[i];
                    BlueprintVersionRecord v = bp != null ? BlueprintEditorService.FindActiveVersion(s, bp.BlueprintId) : null;
                    if (v != null && string.Equals(v.ChassisId, chassisId, StringComparison.Ordinal))
                    {
                        return bp;
                    }
                }
            }

            // 为新底盘（如六足/飞行/巨像/掘进/船体）自动创建一份合法基础蓝图，走真实 BlueprintCircuitBoard.ToVersion
            string primary = chassisId == "chassis_hover" ? "comp_repairbeam"
                : chassisId == "chassis_colossus" ? "comp_cannon"
                : chassisId == "chassis_burrow" ? "comp_ram"
                : "comp_beam";
            string utility = "func_dash";
            string label = ChassisCatalog.TryGetRow(chassisId, out Chassis row, includeReserved: true)
                ? Localization.GameText.Get(row.NameKey)
                : chassisId;
            BlueprintRecord created = BlueprintEditorService.CreateNew(s, $"体验机 · {label}");
            BlueprintCircuitBoard board = BlueprintCircuitBoard.CreateDefault(chassisId, primary, utility, string.Empty, Array.Empty<string>());
            BlueprintVersionRecord ver = board.ToVersion(1, s.PlaySeconds);
            created.Versions = new[] { ver };
            created.ActiveVersion = 1;
            return created;
        }

        /// <summary>在镜头中心或指定位置刷出一台真实可操控 3D 机体（自动登记装配并触发正式 3D 模型加载）。</summary>
        public static bool SpawnPlayerMachine(string chassisId, string blueprintId, Vector2? position)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            if (string.IsNullOrEmpty(chassisId))
            {
                chassisId = "chassis_wheel";
            }
            GmSessionService.BeginMutation();
            UnlockAllComponentsAndChassis();

            // 远征/室内站点不会自动创建家园 MachineView/_machineMarkers，且室内站点与 SyncCombatMachines 冲突；
            // 若当前不在归还谷地，先自动切回归还谷地再原地刷机，保证 100% 即刻呈现真实可操控 3D 模型。
            bool switchedHome = false;
            if (CurrentObservedSiteId() != HomeValleyLayout.RegionId)
            {
                if (!EnterSite(HomeValleyLayout.RegionId))
                {
                    GmSessionService.SetFeedback("未能切回归还谷地，刷出机体已取消。请先回到【归还谷地】后再刷出机体。");
                    return false;
                }
                switchedHome = true;
            }

            string siteId = HomeValleyLayout.RegionId;
            Vector2 pos = position ?? CurrentFocusWorldXZ(s);
            BlueprintRecord bp = EnsureBlueprintForChassis(s, chassisId, blueprintId);
            BlueprintVersionRecord ver = bp != null ? BlueprintEditorService.FindActiveVersion(s, bp.BlueprintId) : null;
            float hp = HomeValleyFactory.ShippedHealthOf(chassisId);

            MachineOpResult spawn = MachineRegistry.SpawnMachine(
                chassisId: chassisId,
                blueprintId: bp?.BlueprintId ?? string.Empty,
                regionId: siteId,
                position: pos,
                health: hp,
                maxHealth: hp,
                blueprintVersion: ver?.Version ?? 1,
                loadoutSignature: ver?.CompileSignature);
            if (!spawn.Success)
            {
                GmSessionService.SetFeedback($"刷出机体失败：{spawn.Message}");
                return false;
            }

            if (bp != null && ver != null)
            {
                MachineLoadoutRegistry.Register(s, spawn.LogicId, bp.BlueprintId, ver.Version);
            }

            if (GmSessionService.PlayerGodMode)
            {
                GmSessionService.TickRuntimeOverrides(s);
            }

            string chassisName = ChassisCatalog.TryGetRow(chassisId, out Chassis row, includeReserved: true)
                ? Localization.GameText.Get(row.NameKey)
                : chassisId;
            GmSessionService.MarkDone(switchedHome
                ? $"已自动切回归还谷地并原地刷出【{chassisName}】机体（编号 #{spawn.LogicId}），可框选指挥或按 V 信号接入！"
                : $"已原地刷出【{chassisName}】机体（编号 #{spawn.LogicId}），可框选指挥或按 V 信号接入！");
            return true;
        }

        /// <summary>一次性在镜头前排开全部 7 种可移动底盘（轮式/悬浮/六足/飞行/巨像/掘进/船体），方便同屏验收 3D 模型与贴地表现。</summary>
        public static bool SpawnAllMobileChassisShowcase()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            if (CurrentObservedSiteId() != HomeValleyLayout.RegionId && !EnterSite(HomeValleyLayout.RegionId))
            {
                GmSessionService.SetFeedback("未能切回归还谷地，请先回到【归还谷地】后再摆开展示编队。");
                return false;
            }
            string[] mobileChassis =
            {
                "chassis_wheel",
                "chassis_hover",
                "chassis_legged",
                "chassis_air",
                "chassis_colossus",
                "chassis_burrow",
                "chassis_hull",
            };
            Vector2 center = CurrentFocusWorldXZ(s);
            int spawned = 0;
            for (int i = 0; i < mobileChassis.Length; i++)
            {
                float offsetX = (i - 3) * 3.5f;
                Vector2 at = new Vector2(center.x + offsetX, center.y);
                if (SpawnPlayerMachine(mobileChassis[i], null, at))
                {
                    spawned++;
                }
            }
            GmSessionService.MarkDone($"已在镜头前排开全部 {spawned} 种可移动底盘展示编队（轮式/悬浮/六足/飞行/巨像/掘进/船体）。");
            return spawned > 0;
        }

        public static bool GrantFirmwareChip(string firmwareId, int count)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(firmwareId) || count <= 0)
            {
                return false;
            }
            GmSessionService.BeginMutation();
            var unlocked = new HashSet<string>(s.UnlockedContentIds ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (unlocked.Add(firmwareId))
            {
                s.UnlockedContentIds = unlocked.ToArray();
            }
            int added = 0;
            for (int i = 0; i < count; i++)
            {
                string partId = FirmwareKinds.IsCore(firmwareId)
                    ? PrimitiveInventory.GrantBossFirmware(s, $"gm_fw_{GameClock.Ticks}_{i}", firmwareId)
                    : PrimitiveInventory.GrantCrafted(s, firmwareId);
                if (!string.IsNullOrEmpty(partId))
                {
                    added++;
                }
            }
            GmSessionService.MarkDone($"已发放固件芯片【{FirmwareKinds.DisplayName(firmwareId)}】×{added}（已同步解锁可复印）。");
            return added > 0;
        }

        public static bool GrantAllCoreFirmwares()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int count = 0;
            foreach (string id in FirmwareKinds.CoreRosterIds)
            {
                if (!string.IsNullOrEmpty(id))
                {
                    if (GrantFirmwareChip(id, 1))
                    {
                        count++;
                    }
                }
            }
            GmSessionService.MarkDone($"已发放全套 {count} 枚核心固件芯片至基元仓（可直接装入信号核）。");
            return count > 0;
        }

        public static bool GrantFactionFirmwares(string faction)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int count = 0;
            foreach (GameConfig.fg.FirmwareKind row in FirmwareKinds.Rows)
            {
                if (row == null || string.IsNullOrEmpty(row.Id))
                {
                    continue;
                }
                if (string.IsNullOrEmpty(faction) || string.Equals(row.Faction, faction, StringComparison.OrdinalIgnoreCase))
                {
                    if (GrantFirmwareChip(row.Id, 1))
                    {
                        count++;
                    }
                }
            }
            string label = string.IsNullOrEmpty(faction) ? "全部" : faction;
            GmSessionService.MarkDone($"已发放【{label}】固件芯片各 1 枚（共 {count} 枚）。");
            return count > 0;
        }

        public static bool HealAllMachinesAndBuildings()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int machines = 0;
            foreach (MachineRecord m in MachineRegistry.AllRecords)
            {
                if (m != null && m.IsAlive)
                {
                    float delta = Math.Max(0f, m.MaxHealth - m.Health);
                    if (delta > 0f)
                    {
                        MachineRegistry.ApplyRepair(m.LogicId, delta + 1f);
                    }
                    m.Battery = 100f;
                    CombatSites.Get(m.RegionId)?.SyncMachineHealth(m);
                    machines++;
                }
            }
            int buildings = 0;
            if (s.BuildingRecords != null)
            {
                for (int i = 0; i < s.BuildingRecords.Length; i++)
                {
                    BuildingRecord b = s.BuildingRecords[i];
                    if (b == null)
                    {
                        continue;
                    }
                    if (b.ConstructionState == BuildingConstructionState.Damaged
                        || b.ConstructionState == BuildingConstructionState.Destroyed
                        || b.ConstructionState == BuildingConstructionState.Operational)
                    {
                        b.ConstructionState = BuildingConstructionState.Operational;
                        b.Health = BuildingOps.MaxDurability(b.BuildingTypeId);
                        BuildingVisualFeed.Mark(b);
                        buildings++;
                    }
                }
            }
            HomeValleyPowerGrid.Recompute(s);
            GmSessionService.MarkDone($"已将全部 {machines} 台存活机体满血满电，并修复全部 {buildings} 座建筑至满耐久。");
            return true;
        }

        public static bool TeleportSelectedMachineToFocus()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            if (CurrentObservedSiteId() != HomeValleyLayout.RegionId)
            {
                GmSessionService.SetFeedback("瞬移选中机体仅支持在【归还谷地（家园）】内使用，请先切回归还谷地。");
                return false;
            }
            int? selected = GameRoot.HomeValley?.SelectedMachineLogicId;
            if (!selected.HasValue)
            {
                GmSessionService.SetFeedback("请先在画面中左键选中一台己方机体，再点击瞬移。");
                return false;
            }
            if (!MachineRegistry.TryGetRecord(selected.Value, out MachineRecord rec) || rec == null || !rec.IsAlive)
            {
                GmSessionService.SetFeedback("当前选中的机体已失效，请重新选中一台存活机体。");
                return false;
            }
            if (rec.RegionId != HomeValleyLayout.RegionId)
            {
                GmSessionService.SetFeedback("选中的机体当前正在远征或室内站点，请先回到归还谷地选中本地机体。");
                return false;
            }
            GmSessionService.BeginMutation();
            Vector2 target = CurrentFocusWorldXZ(s);
            CombatSite site = CombatSites.Get(HomeValleyLayout.RegionId);
            if (site != null && site.TryGetMachineUnit(selected.Value, out int unitId))
            {
                site.SetUnitPosition(unitId, target);
            }
            rec.WorldPosition = target;
            GmSessionService.MarkDone($"已将机体 #{selected.Value} 瞬移至镜头焦点 ({target.x:0.#}, {target.y:0.#})。");
            return true;
        }

        public static bool ForceUplinkSelectedOrFirst()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int targetId = GameRoot.HomeValley?.SelectedMachineLogicId ?? 0;
            if (targetId <= 0)
            {
                string siteId = CurrentObservedSiteId();
                MachineRecord first = MachineRegistry.AllRecords.FirstOrDefault(m => m != null && m.IsAlive && m.RegionId == siteId)
                    ?? MachineRegistry.AllRecords.FirstOrDefault(m => m != null && m.IsAlive);
                targetId = first?.LogicId ?? 0;
            }
            if (targetId <= 0)
            {
                GmSessionService.SetFeedback("当前没有存活的己方机体可供接入，请先刷出一台机体。");
                return false;
            }
            bool prevBypass = GmSessionService.BypassUplinkLimits;
            GmSessionService.SetBypassUplinkLimits(true);
            UplinkRequestResult res = SignalUplinkService.Request(targetId, UplinkSource.MachineList, startCamera: true);
            if (!prevBypass)
            {
                GmSessionService.SetBypassUplinkLimits(false);
            }
            GmSessionService.MarkDone(res.Accepted
                ? $"已发起强制信号接入 → 机体 #{targetId}！"
                : $"信号接入未接受：{res.Text}");
            return res.Accepted;
        }

        // ── 敌军刷出、突袭、首领战与世界事件 ──────────────────────────────────────

        public static bool SpawnEnemyAtFocus(string enemyTypeId, int count)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(enemyTypeId))
            {
                return false;
            }
            if (!EnemyDefs.TryGet(enemyTypeId, out MechEnemy row) || row == null)
            {
                GmSessionService.SetFeedback($"未在敌人配置表找到：{enemyTypeId}");
                return false;
            }
            CombatSite site = CurrentCombatSite();
            if (site == null || site.IsDisposed)
            {
                GmSessionService.SetFeedback("当前地点战斗内核未就绪，请先进入家园或远征地点。");
                return false;
            }
            GmSessionService.BeginMutation();
            Vector2 center = CurrentFocusWorldXZ(s);
            int n = Mathf.Clamp(count, 1, 10);
            int ok = 0;
            var ctx = new GmEnemySiteContext(site.SiteId, center);
            var list = new List<RegionEnemyRecord>(s.RegionEnemies ?? Array.Empty<RegionEnemyRecord>());
            for (int i = 0; i < n; i++)
            {
                float angle = (i / (float)Math.Max(1, n)) * Mathf.PI * 2f;
                float radius = n == 1 ? 0f : 3.2f;
                Vector2 at = center + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * radius;
                float hp = EnemyDefs.SeedHealth(s, row);
                var rec = new RegionEnemyRecord
                {
                    EnemyInstanceId = $"gm_enemy_{GameClock.Ticks}_{++_enemySerial}",
                    RegionId = site.SiteId,
                    EnemyTypeId = enemyTypeId,
                    Position = at,
                    Health = hp,
                    MaxHealth = hp,
                    IsAlive = true,
                };
                if (EnemySpawnBuilder.TryBuild(site, s, rec, ctx, out CombatSpawn template))
                {
                    int unitId = site.SpawnEnemy(rec, template);
                    if (unitId > 0)
                    {
                        list.Add(rec);
                        ok++;
                    }
                }
            }
            s.RegionEnemies = list.ToArray();
            GmSessionService.MarkDone(ok > 0
                ? $"已在镜头焦点刷出【{EnemyDefs.NameOf(enemyTypeId)}】×{ok}。"
                : $"刷出【{EnemyDefs.NameOf(enemyTypeId)}】失败，该敌种可能缺少行为原型。");
            return ok > 0;
        }

        public static bool TriggerRaidWave(string faction, int level, bool immediateArrival)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            int lv = Mathf.Clamp(level, 1, 4);
            string fac = string.IsNullOrEmpty(faction) ? "foundry" : faction;
            bool ok = fac == "fleet"
                ? RaidDirectorService.RequestPurgeWave(s, fac, lv, $"gm.purge.{GameClock.Ticks}")
                : RaidDirectorService.RequestStoryRaid(s, fac, lv);
            if (immediateArrival)
            {
                FastForwardPendingRaids(s);
            }
            GmSessionService.MarkDone(ok
                ? (immediateArrival
                    ? $"已立即召唤 {lv} 级【{fac}】阵营突袭并跳过等待，敌军即将抵达！"
                    : $"已向突袭导演排入 {lv} 级【{fac}】阵营突袭（将按流程发出预警与行军）。")
                : "突袭排入失败（若在沙盒关闭了突袭，请先开启突袭设置）。");
            return ok;
        }

        private static void FastForwardPendingRaids(CampaignState s)
        {
            RaidDirectorService.WorldStep(s, GameClock.Ticks);
            IReadOnlyList<RaidPlanRecord> plans = RaidDirectorService.Plans(s);
            long now = GameClock.Ticks;
            for (int i = 0; i < plans.Count; i++)
            {
                RaidPlanRecord p = plans[i];
                if (p == null || p.State >= 3)
                {
                    continue;
                }
                if (p.WarnTick > now)
                {
                    p.WarnTick = now;
                }
                if (p.DepartTick > now)
                {
                    p.DepartTick = now;
                }
                if (p.ArrivalTick > now + GameClock.StepHz * 5)
                {
                    p.ArrivalTick = now + GameClock.StepHz * 5;
                }
            }
            RaidDirectorService.WorldStep(s, now);
        }

        public static bool ClearAllEnemiesInCurrentSite(bool normalKillWithDrops)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            CombatSite site = CurrentCombatSite();
            if (site == null || site.IsDisposed)
            {
                GmSessionService.SetFeedback("当前地点没有活动战斗内核。");
                return false;
            }
            GmSessionService.BeginMutation();
            int removed = 0;
            CombatKernel k = site.Kernel;
            var targets = new List<int>(64);
            for (int slot = 0; slot < k.SlotCount; slot++)
            {
                CombatUnitView v = k.ViewAt(slot);
                if (v.Id > 0 && v.Faction == CombatFaction.Hostile && k.IsAlive(v.Id))
                {
                    targets.Add(v.Id);
                }
            }
            for (int i = 0; i < targets.Count; i++)
            {
                bool done = normalKillWithDrops ? site.KillUnit(targets[i], 0) : k.Despawn(targets[i]);
                if (done)
                {
                    removed++;
                }
            }
            GmSessionService.MarkDone(normalKillWithDrops
                ? $"已按正常击杀清空当前地点全部 {removed} 个敌方单位（会结算正常战利品与统计）。"
                : $"已静默移除当前地点全部 {removed} 个敌方单位（不触发掉落）。");
            return true;
        }

        public static bool RepelAllActiveRaids()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            CombatSite homeSite = CombatSites.Get(HomeValleyLayout.RegionId);
            int repelled = 0;
            var groups = new List<TransitGroupRecord>(WorldTransitSystem.Groups(s));
            for (int i = 0; i < groups.Count; i++)
            {
                TransitGroupRecord g = groups[i];
                if (g == null)
                {
                    continue;
                }
                if (homeSite != null && SiegeService.IsSieging(g))
                {
                    SiegeService.OrderRetreat(s, homeSite, g, "repelled", 0, 1);
                    homeSite.DespawnSiegeGroup(SiegeService.KeyOf(g));
                    RaidResultService.End(s, g);
                    repelled++;
                }
                else if (WorldTransitSystem.RemoveDestroyed(s, g))
                {
                    repelled++;
                }
            }
            GmSessionService.MarkDone($"已立即击退并结算全部进行中的突袭波次（共处理 {repelled} 支敌方部队）。");
            return true;
        }

        public static bool TriggerOrbitalStrikeAtFocus()
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            CombatSite site = CurrentCombatSite();
            if (site == null || site.IsDisposed)
            {
                GmSessionService.SetFeedback("当前地点没有活动战斗内核。");
                return false;
            }
            GmSessionService.BeginMutation();
            Vector2 at = CurrentFocusWorldXZ(s);
            int id = site.ScheduleOrbitalStrike(at, 7f, 160f, 3f, 0.3f);
            GmSessionService.MarkDone(id > 0
                ? $"已在镜头焦点 ({at.x:0.#}, {at.y:0.#}) 标记轨道打击，3 秒后落地！"
                : "排入轨道打击失败。");
            return id > 0;
        }

        /// <summary>一键体验五大首领战：开战 / 切阶段 / 秒杀。</summary>
        public static bool BossAction(string bossId, string action)
        {
            if (!TryState(out CampaignState s))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            switch (bossId)
            {
                case "foundry_core":
                {
                    EnterSite(FoundryOutpostLayout.RegionId);
                    RegionRecord reg = FoundryOutpostRegion.Find(s);
                    FoundryOutpostCoreBoss.EnsureInitialized(s, reg);
                    RegionEnemyRecord core = s.RegionEnemies?.FirstOrDefault(e => e != null && e.EnemyTypeId == "enemy_core_boss");
                    if (action == "engage")
                    {
                        FoundryOutpostCoreBoss.TryTransition(s, reg, CoreBossState.Phase1);
                        GmSessionService.MarkDone("已进入铸造前哨并激活【铸造前哨主核心】阶段一！");
                        return true;
                    }
                    if (action == "next_phase")
                    {
                        CoreBossState cur = FoundryOutpostCoreBoss.GetState(reg);
                        CoreBossState next = cur == CoreBossState.Shielded ? CoreBossState.Phase1
                            : cur == CoreBossState.Phase1 ? CoreBossState.Phase2
                            : cur == CoreBossState.Phase2 ? CoreBossState.AntiAir
                            : CoreBossState.Berserk;
                        FoundryOutpostCoreBoss.TryTransition(s, reg, next);
                        GmSessionService.MarkDone($"【铸造主核心】已切换至：{FoundryOutpostCoreBoss.PhaseName(next)}。");
                        return true;
                    }
                    if (action == "kill" && core != null)
                    {
                        FoundryOutpostCoreBoss.TryTransition(s, reg, CoreBossState.Phase1);
                        FoundryOutpostCoreBoss.ApplyDamage(s, core, 99999f);
                        GmSessionService.MarkDone("已击毁【铸造前哨主核心】并结算全部首领奖励！");
                        return true;
                    }
                    break;
                }
                case "silent_mind":
                {
                    EnterSite("relay_hall");
                    if (action == "engage")
                    {
                        SilentMindBoss.Engage(s);
                        GmSessionService.MarkDone("已进入地下中继大厅并开启【寂听主脑】首领战！");
                        return true;
                    }
                    if (action == "next_phase")
                    {
                        SilentMindPhase cur = SilentMindBoss.PhaseOf(s);
                        SilentMindPhase next = cur <= SilentMindPhase.Hiding ? SilentMindPhase.Magnetic
                            : cur == SilentMindPhase.Magnetic ? SilentMindPhase.Silence
                            : SilentMindPhase.Exposed;
                        SilentMindBoss.TryTransition(s, next);
                        GmSessionService.MarkDone($"【寂听主脑】已切换至：{SilentMindBoss.PhaseName(next)}。");
                        return true;
                    }
                    if (action == "kill")
                    {
                        SilentMindBoss.Engage(s);
                        SilentMindBoss.TryTransition(s, SilentMindPhase.Exposed);
                        RegionEnemyRecord core = SilentMindBoss.Core(s);
                        if (core != null)
                        {
                            SilentMindBoss.ApplyDamage(s, core, 99999f);
                        }
                        GmSessionService.MarkDone("已击毁【寂听主脑】！");
                        return true;
                    }
                    break;
                }
                case "baptism_tower":
                {
                    EnterSite(HomeValleyLayout.RegionId);
                    if (BaptismTowerBoss.TryArena(s, out Vector2 arena))
                    {
                        HomeGridService.RevealArea(s, arena, 100f);
                        WorldView.FlyTo(HomeValleyLayout.RegionId, arena);
                    }
                    if (action == "engage")
                    {
                        BaptismTowerBoss.Engage(s);
                        GmSessionService.MarkDone("已定位沉淀湖并开启【澄净洗礼塔】首领战！");
                        return true;
                    }
                    if (action == "next_phase")
                    {
                        BaptismPhase cur = BaptismTowerBoss.PhaseOf(s);
                        BaptismPhase next = cur <= BaptismPhase.Fill ? BaptismPhase.React : BaptismPhase.Vent;
                        BaptismTowerBoss.TryTransition(s, next);
                        GmSessionService.MarkDone($"【澄净洗礼塔】已切换至：{BaptismTowerBoss.PhaseName(next)}。");
                        return true;
                    }
                    if (action == "kill")
                    {
                        BaptismTowerBoss.Engage(s);
                        BaptismTowerBoss.TryTransition(s, BaptismPhase.Vent);
                        RegionEnemyRecord tower = BaptismTowerBoss.Tower(s);
                        if (tower != null)
                        {
                            BaptismTowerBoss.ApplyDamage(s, tower, 99999f);
                        }
                        GmSessionService.MarkDone("已击毁【澄净洗礼塔】！");
                        return true;
                    }
                    break;
                }
                case "ember_host":
                {
                    EnterSite("data_center");
                    if (action == "engage")
                    {
                        EmberHostBoss.Engage(s);
                        GmSessionService.MarkDone("已进入数据中心并开启【超频余烬主机】首领战！");
                        return true;
                    }
                    if (action == "next_phase")
                    {
                        EmberPhase cur = EmberHostBoss.PhaseOf(s);
                        EmberPhase next = cur <= EmberPhase.Upclock ? EmberPhase.Lockout : EmberPhase.Meltdown;
                        EmberHostBoss.TryTransition(s, next);
                        GmSessionService.MarkDone($"【超频余烬主机】已切换至：{EmberHostBoss.PhaseName(next)}。");
                        return true;
                    }
                    if (action == "kill")
                    {
                        EmberHostBoss.Engage(s);
                        EmberHostBoss.TryTransition(s, EmberPhase.Meltdown);
                        RegionEnemyRecord core = EmberHostBoss.Core(s);
                        if (core != null)
                        {
                            EmberHostBoss.ApplyDamage(s, core, 99999f);
                        }
                        GmSessionService.MarkDone("已击毁【超频余烬主机】！");
                        return true;
                    }
                    break;
                }
                case "flagship":
                {
                    if (action == "engage")
                    {
                        return TriggerFlagship(FlagshipService.PhaseOrbital, defeatNow: false);
                    }
                    if (action == "next_phase")
                    {
                        int cur = Math.Max(1, FlagshipService.PhaseOf(s));
                        return TriggerFlagship(Math.Min(FlagshipService.PhaseBurst, cur + 1), defeatNow: false);
                    }
                    if (action == "kill")
                    {
                        return TriggerFlagship(FlagshipService.PhaseBurst, defeatNow: true);
                    }
                    break;
                }
            }
            GmSessionService.SetFeedback("未找到对应的首领目标或首领尚未完成生成，请先点击「开战」。");
            return false;
        }

        public static bool TriggerWorldEvent(string eventId)
        {
            if (!TryState(out CampaignState s) || string.IsNullOrEmpty(eventId))
            {
                return false;
            }
            GmSessionService.BeginMutation();
            // 确保事件频率不为关闭
            if (EventDirectorService.Frequency(s) == EventDirectorService.FrequencyOff)
            {
                EventDirectorService.SetFrequency(s, EventDirectorService.FrequencyStandard);
            }
            Vector2 at = CurrentFocusWorldXZ(s);
            bool ok = EventDirectorService.Request(s, eventId, story: true, at: at);
            if (ok)
            {
                EventDirectorService.WorldStep(s, GameClock.Ticks);
            }
            EventDirectorDef def = EventDirectorService.Def(eventId);
            string name = def != null ? EventDirectorService.Name(def) : eventId;
            GmSessionService.MarkDone(ok
                ? $"已立即触发世界事件：【{name}】！"
                : $"世界事件【{name}】当前已有同类进行中或条件不满足（例如需在地球表面）。");
            return ok;
        }
    }
}
#endif
