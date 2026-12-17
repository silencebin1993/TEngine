using System;
using System.Collections.Generic;
using BinGames.Sim.WorldGen;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Feedback;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using UnityEngine;

namespace GameLogic.Campaign.Env
{
    /// <summary>
    /// FG-GAP-272（FG10 FGR-EVT-060 阵营交战）：两阵营在领地交界处爆发交战的事件处理器。
    /// - 选址：从当前幕可见的阵营领地中按确定性种子挑选一对相邻领地，在其交界处选取可通行地面作为战区中心。
    /// - 交战：在战区两侧分别通过 <see cref="SiegeService.SpawnOne"/> 生成两阵营的游斗小队（独立攻城组键 [215120, 215199]），
    ///   按整数世界步节拍进行确定性阵营互耗（走内核 <c>Kernel.Kill</c>，不直接写血量、不每帧遍历敌人）；玩家可旁观等待其决出胜负，
    ///   也可派机器介入击杀（通过 <see cref="OnGroupLoss"/> 区分玩家击杀与阵营互耗）。
    /// - 结算：任一方全灭或玩家介入结束时，向玩家发放来自两个参战阵营的三选一数据包（<see cref="LootPickService.GrantEventPacket"/>）；
    ///   玩家介入击杀额外经经济账本发放技术数据。
    /// - 存读档：全部交战状态存入 <see cref="WorldEventExtraState.FactionClashes"/>，读档时经 <see cref="RestoreAfterLoad"/> 补齐内核实体。
    /// </summary>
    public static class FactionClashService
    {
        /// <summary>fg.TbWorldEvent 行 ID（遵 FGR-EMG-068 不带 evt 前缀；对应规划文档中的 evt_faction_clash）。</summary>
        public const string EventId = "faction_clash";

        /// <summary>交战攻城组键区间 [KeyBase, KeyBase + KeyCount)：位于迎战键 [200000, 215000)、洗礼塔 215100 与诱饵终端 [215200, 215268) 之外。</summary>
        public const int KeyBase = 215120;
        public const int KeyCount = 80;

        public const string BlockFactions = "faction_clash.block.factions";
        public const string BlockNoSite = "faction_clash.block.no_site";
        public const string BlockBorder = "faction_clash.block.border";

        private const uint SaltPair = 0x46434C31u;     // "FCL1"
        private const uint SaltSpot = 0x46434C32u;     // "FCL2"
        private const uint SaltUnits = 0x46434C33u;    // "FCL3"
        private const uint SaltSkirmish = 0x46434C34u; // "FCL4"

        /// <summary>状态变化版本号（战略地图 / 小地图据此刷新战区标记）。</summary>
        public static int Revision { get; private set; } = 1;

        // ── 会话读数（自检 / 诊断） ──
        public static int StartedCount { get; private set; }
        public static int CompletedCount { get; private set; }
        public static int SkirmishTicks { get; private set; }
        public static int PlayerInterventions { get; private set; }
        public static int PacketsGranted { get; private set; }
        public static int RespawnedUnits { get; private set; }

        /// <summary>自检夹具：覆盖调参值；正式运行恒为 null。</summary>
        public static Func<string, float?> TuningOverrideForTests;

        /// <summary>互斥标志：当前是否正在执行阵营互耗击杀（避免把互耗误记为玩家介入）。</summary>
        private static bool _applyingMutualAttrition;

        public sealed class Handler : EventDirectorHandler
        {
            public override string EventId => FactionClashService.EventId;

            public override bool CanStart(CampaignState s, EventDirectorDef def, out string reasonKey)
                => FactionClashService.CanStart(s, out reasonKey);

            public override bool Prepare(CampaignState s, EventDirectorInstanceRecord r, out string reasonKey)
                => FactionClashService.Prepare(s, r, out reasonKey);

            public override void OnStart(CampaignState s, EventDirectorInstanceRecord r)
                => FactionClashService.OnStart(s, r);

            public override string FinalOutcome(CampaignState s, EventDirectorInstanceRecord r, string outcome)
                => FactionClashService.FinalOutcome(s, r, outcome);

            public override void OnEnd(CampaignState s, EventDirectorInstanceRecord r, string outcome)
                => FactionClashService.OnEnd(s, r, outcome);
        }

        public static void ResetSessionState()
        {
            StartedCount = CompletedCount = SkirmishTicks = PlayerInterventions = PacketsGranted = RespawnedUnits = 0;
            _applyingMutualAttrition = false;
            TuningOverrideForTests = null;
            Revision++;
        }

        private static float T(string id, float fallback) =>
            TuningOverrideForTests?.Invoke(id) is float o ? o : GridContent.TryGetTuning(id, out float v) ? v : fallback;

        public static int SquadSize => Mathf.Clamp(Mathf.RoundToInt(T("event.faction_clash.squad_size", 4f)), 1, 10);
        public static float SideOffset => Mathf.Max(2f, T("event.faction_clash.side_offset", 6f));
        public static float ZoneRadius => Mathf.Max(4f, T("event.faction_clash.zone_radius", 14f));
        public static float SkirmishIntervalSeconds => Mathf.Max(1f, T("event.faction_clash.skirmish_interval", 8f));
        public static int InterveneBonusTech => Mathf.Max(0, Mathf.RoundToInt(T("event.faction_clash.intervene_tech", 15f)));

        private static CombatSite HomeSite => WorldSimulation.Home != null && WorldSimulation.Home.IsLoaded ? WorldSimulation.Home.Combat : null;
        private static uint Seed(CampaignState s) => unchecked((uint)(s?.World?.WorldSeed ?? s?.RandomSeed ?? 1));
        private static WorldEventExtraState Extra(CampaignState s) => WorldEventExtraStateStore.Get(s);

        /// <summary>所有进行中的阵营交战记录（只读视图）。</summary>
        public static IReadOnlyList<FactionClashRecord> Active(CampaignState s) =>
            Extra(s)?.FactionClashes ?? Array.Empty<FactionClashRecord>();

        public static FactionClashRecord Find(CampaignState s, int serial)
        {
            foreach (FactionClashRecord c in Active(s))
            {
                if (c != null && c.Serial == serial)
                {
                    return c;
                }
            }
            return null;
        }

        /// <summary>供 <see cref="SiegeService.GroupOwnerOf"/> 识别交战攻城组，防止无主清理误删。</summary>
        public static bool OwnsKey(CampaignState s, int key)
        {
            if (key < KeyBase || key >= KeyBase + KeyCount)
            {
                return false;
            }
            foreach (FactionClashRecord c in Active(s))
            {
                if (c != null && (c.KeyA == key || c.KeyB == key))
                {
                    return true;
                }
            }
            return false;
        }

        // ── 条件与选址 ─────────────────────────────────────────────────────────

        private static List<PlannedTerritory> EligibleTerritories(CampaignState s)
        {
            var list = new List<PlannedTerritory>(6);
            WorldPlan plan = WorldGenService.PlanFor(s);
            if (plan == null)
            {
                return list;
            }
            int act = SandboxService.EffectiveAct(s);
            bool whiteTideReady = Endgame.BeachheadService.Landed(s);
            foreach (PlannedTerritory t in plan.Territories)
            {
                if (t == null || !t.IsFaction || t.Act > act)
                {
                    continue;
                }
                if (t.Id == "white_tide" && !whiteTideReady)
                {
                    continue;
                }
                list.Add(t);
            }
            return list;
        }

        public static bool CanStart(CampaignState s, out string reasonKey)
        {
            if (s == null || EligibleTerritories(s).Count < 2)
            {
                reasonKey = BlockFactions;
                return false;
            }
            reasonKey = null;
            return true;
        }

        /// <summary>按确定性种子选出两个相邻阵营领地，并在交界中点附近找到可走地面。</summary>
        public static bool PickBorder(CampaignState s, int serial, out PlannedTerritory a, out PlannedTerritory b, out Vector2 spot)
        {
            a = null;
            b = null;
            spot = default;
            List<PlannedTerritory> list = EligibleTerritories(s);
            if (list.Count < 2)
            {
                return false;
            }
            // 按领地中心距升序构造候选对，优先选取真正接壤/临近的两阵营。
            var pairs = new List<(PlannedTerritory A, PlannedTerritory B, double Dist)>(list.Count * list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    double dx = list[j].CenterX - list[i].CenterX;
                    double dy = list[j].CenterY - list[i].CenterY;
                    pairs.Add((list[i], list[j], Math.Sqrt(dx * dx + dy * dy)));
                }
            }
            pairs.Sort((p, q) =>
            {
                int cmp = p.Dist.CompareTo(q.Dist);
                return cmp != 0 ? cmp : string.CompareOrdinal(p.A.Id + ":" + p.B.Id, q.A.Id + ":" + q.B.Id);
            });
            int poolCount = Math.Min(pairs.Count, 3);
            int idx = (int)(WorldGenMath.Hash(Seed(s), serial, 0, SaltPair) % (uint)poolCount);
            a = pairs[idx].A;
            b = pairs[idx].B;

            double vx = b.CenterX - a.CenterX;
            double vy = b.CenterY - a.CenterY;
            double len = Math.Max(1.0, Math.Sqrt(vx * vx + vy * vy));
            double weightA = a.OuterRadius > 0 && b.OuterRadius > 0
                ? a.OuterRadius / (double)(a.OuterRadius + b.OuterRadius)
                : 0.5;
            var mid = new Vector2((float)(a.CenterX + vx * weightA), (float)(a.CenterY + vy * weightA));

            // 在中点周围按确定性螺旋找可通行地面。
            for (int k = 0; k < 24; k++)
            {
                float radius = k == 0 ? 0f : 4f + k * 2f;
                double ang = WorldGenMath.Hash(Seed(s), serial, k, SaltSpot) / 4294967296.0 * Math.PI * 2.0;
                var candidate = new Vector2(mid.x + (float)(Math.Cos(ang) * radius), mid.y + (float)(Math.Sin(ang) * radius));
                if (WorldGenQuery.IsWalkableGenerated(s, Mathf.FloorToInt(candidate.x), Mathf.FloorToInt(candidate.y)))
                {
                    spot = candidate;
                    return true;
                }
            }
            // 兜底：若生成器未启用或周边不可走，回退中点本身（交战生成时会经 NearestPassable 落位）。
            spot = mid;
            return true;
        }

        private static bool Prepare(CampaignState s, EventDirectorInstanceRecord r, out string reasonKey)
        {
            WorldEventExtraState extra = Extra(s);
            if (extra == null || !PickBorder(s, r.Serial, out PlannedTerritory a, out PlannedTerritory b, out Vector2 spot))
            {
                reasonKey = BlockBorder;
                return false;
            }
            if (!TryAllocateKeyPair(extra, out int keyA, out int keyB))
            {
                reasonKey = EventDirectorService.BlockGroup;
                return false;
            }
            r.X = spot.x;
            r.Y = spot.y;
            r.RegionId = HomeValleyLayout.RegionId;
            var rec = new FactionClashRecord
            {
                Serial = r.Serial,
                FactionA = a.Id,
                FactionB = b.Id,
                KeyA = keyA,
                KeyB = keyB,
                X = spot.x,
                Y = spot.y,
            };
            var list = new List<FactionClashRecord>(extra.FactionClashes) { rec };
            extra.FactionClashes = list.ToArray();
            Revision++;
            reasonKey = null;
            return true;
        }

        private static bool TryAllocateKeyPair(WorldEventExtraState extra, out int keyA, out int keyB)
        {
            keyA = 0;
            keyB = 0;
            for (int i = 0; i + 1 < KeyCount; i += 2)
            {
                int ka = KeyBase + i;
                int kb = KeyBase + i + 1;
                bool used = false;
                foreach (FactionClashRecord c in extra.FactionClashes)
                {
                    if (c != null && (c.KeyA == ka || c.KeyB == ka || c.KeyA == kb || c.KeyB == kb))
                    {
                        used = true;
                        break;
                    }
                }
                if (!used)
                {
                    keyA = ka;
                    keyB = kb;
                    return true;
                }
            }
            return false;
        }

        // ── 生命周期 ───────────────────────────────────────────────────────────

        private static void OnStart(CampaignState s, EventDirectorInstanceRecord r)
        {
            FactionClashRecord c = Find(s, r.Serial);
            CombatSite site = HomeSite;
            if (c == null || site == null)
            {
                EventDirectorService.Retract(s, r.Serial, BlockNoSite);
                return;
            }
            var center = new Vector2(c.X, c.Y);
            Vector2 axis = BorderAxis(s, c.FactionA, c.FactionB);
            int size = SquadSize;
            c.InitialA = SpawnFactionSquad(s, site, c, c.FactionA, c.KeyA, center - axis * SideOffset, center, size, 0);
            c.InitialB = SpawnFactionSquad(s, site, c, c.FactionB, c.KeyB, center + axis * SideOffset, center, size, 1);
            c.AliveA = c.InitialA;
            c.AliveB = c.InitialB;
            c.Spawned = true;
            c.NextSkirmishTick = GameClock.Ticks + Math.Max(1L, GameClock.TicksFor(SkirmishIntervalSeconds));
            c.SkirmishStep = 0;
            StartedCount++;
            Revision++;

            FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, center,
                GameText.Format("faction_clash.notify.start", FactionName(c.FactionA), FactionName(c.FactionB),
                    Mathf.RoundToInt(c.X), Mathf.RoundToInt(c.Y), c.AliveA, c.AliveB));

            if (c.AliveA == 0 || c.AliveB == 0)
            {
                EventDirectorService.Complete(s, r.Serial, EventDirectorService.OutcomeCancelled);
            }
        }

        /// <summary>由 <see cref="EventDirectorService.WorldStep"/> 每步调用：只在到达整数步节拍时推进阵营互耗，O(进行中交战数)。</summary>
        public static void WorldStep(CampaignState s, long tick)
        {
            WorldEventExtraState extra = Extra(s);
            if (extra == null || extra.FactionClashes.Length == 0)
            {
                return;
            }
            CombatSite site = HomeSite;
            if (site == null || site.IsDisposed)
            {
                return;
            }
            for (int i = extra.FactionClashes.Length - 1; i >= 0; i--)
            {
                if (i >= extra.FactionClashes.Length)
                {
                    continue;
                }
                FactionClashRecord c = extra.FactionClashes[i];
                if (c == null || !c.Spawned)
                {
                    continue;
                }
                if (c.AliveA <= 0 || c.AliveB <= 0)
                {
                    c.WinnerFaction = c.AliveA > c.AliveB ? c.FactionA : c.AliveB > c.AliveA ? c.FactionB : string.Empty;
                    EventDirectorService.Complete(s, c.Serial, EventDirectorService.OutcomeSuccess);
                    continue;
                }
                if (tick < c.NextSkirmishTick)
                {
                    continue;
                }
                c.NextSkirmishTick = tick + Math.Max(1L, GameClock.TicksFor(SkirmishIntervalSeconds));
                StepMutualSkirmish(s, site, c);
            }
        }

        /// <summary>阵营交战的一轮互耗：按确定性哈希决定本轮受损方，经战斗内核击毁 1 台单位（留正常残骸与掉落，不直接写血量）。</summary>
        private static void StepMutualSkirmish(CampaignState s, CombatSite site, FactionClashRecord c)
        {
            SkirmishTicks++;
            uint roll = WorldGenMath.Hash(Seed(s), c.Serial, c.SkirmishStep++, SaltSkirmish) % 100u;
            bool hitA = roll < 40u || roll >= 80u;
            bool hitB = roll >= 40u;

            _applyingMutualAttrition = true;
            try
            {
                if (hitA && c.AliveA > 0)
                {
                    EliminateOneInGroup(s, site, c, isSideA: true);
                }
                if (hitB && c.AliveB > 0)
                {
                    EliminateOneInGroup(s, site, c, isSideA: false);
                }
            }
            finally
            {
                _applyingMutualAttrition = false;
            }
            Revision++;

            if (c.AliveA <= 0 || c.AliveB <= 0)
            {
                c.WinnerFaction = c.AliveA > c.AliveB ? c.FactionA : c.AliveB > c.AliveA ? c.FactionB : string.Empty;
                EventDirectorService.Complete(s, c.Serial, EventDirectorService.OutcomeSuccess);
            }
        }

        private static void EliminateOneInGroup(CampaignState s, CombatSite site, FactionClashRecord c, bool isSideA)
        {
            int key = isSideA ? c.KeyA : c.KeyB;
            if (site.SiegeGroupCentroid(key, out Vector2 centroid) <= 0)
            {
                // 内核中该组已无存活实体，同步计数即可。
                if (isSideA)
                {
                    c.AliveA = 0;
                }
                else
                {
                    c.AliveB = 0;
                }
                return;
            }
            int unitId = site.FindNearestHostile(centroid, ZoneRadius * 2f);
            if (unitId > 0 && site.Kernel.Kill(unitId, 0))
            {
                // 冲刷内核事件队列，让 SiegeKilled 立即落账到 OnGroupLoss，确保步内计数完全同步。
                site.FlushPendingEvents();
                return;
            }
            // 兜底：未能命中单个单位时直接记减员。
            if (isSideA)
            {
                c.AliveA = Math.Max(0, c.AliveA - 1);
                c.ClashAttritionA++;
            }
            else
            {
                c.AliveB = Math.Max(0, c.AliveB - 1);
                c.ClashAttritionB++;
            }
        }

        /// <summary>
        /// 攻城组单位被击毁（由 <see cref="RaidResultService.OnKilled"/> 调用）：区分阵营互耗与玩家介入击杀。
        /// 任一方全灭时立即以 <see cref="EventDirectorService.OutcomeSuccess"/> 收尾。
        /// </summary>
        public static void OnGroupLoss(CampaignState s, int key, int killerUnitId)
        {
            if (s == null || key < KeyBase || key >= KeyBase + KeyCount)
            {
                return;
            }
            FactionClashRecord hit = null;
            bool isSideA = false;
            foreach (FactionClashRecord c in Active(s))
            {
                if (c == null || !c.Spawned)
                {
                    continue;
                }
                if (c.KeyA == key)
                {
                    hit = c;
                    isSideA = true;
                    break;
                }
                if (c.KeyB == key)
                {
                    hit = c;
                    isSideA = false;
                    break;
                }
            }
            if (hit == null)
            {
                return;
            }
            bool byPlayer = !_applyingMutualAttrition && killerUnitId > 0;
            if (isSideA)
            {
                hit.AliveA = Math.Max(0, hit.AliveA - 1);
                if (byPlayer)
                {
                    hit.PlayerKillsA++;
                }
                else
                {
                    hit.ClashAttritionA++;
                }
            }
            else
            {
                hit.AliveB = Math.Max(0, hit.AliveB - 1);
                if (byPlayer)
                {
                    hit.PlayerKillsB++;
                }
                else
                {
                    hit.ClashAttritionB++;
                }
            }
            if (byPlayer && !hit.PlayerIntervened)
            {
                hit.PlayerIntervened = true;
                PlayerInterventions++;
            }
            Revision++;

            if (!_applyingMutualAttrition && (hit.AliveA <= 0 || hit.AliveB <= 0))
            {
                hit.WinnerFaction = hit.AliveA > hit.AliveB ? hit.FactionA : hit.AliveB > hit.AliveA ? hit.FactionB : string.Empty;
                EventDirectorService.Complete(s, hit.Serial, EventDirectorService.OutcomeSuccess);
            }
        }

        private static string FinalOutcome(CampaignState s, EventDirectorInstanceRecord r, string outcome)
        {
            FactionClashRecord c = Find(s, r.Serial);
            if (c != null && outcome == EventDirectorService.OutcomeExpired && (c.PlayerIntervened || c.AliveA <= 0 || c.AliveB <= 0))
            {
                return EventDirectorService.OutcomeSuccess;
            }
            return outcome;
        }

        private static void OnEnd(CampaignState s, EventDirectorInstanceRecord r, string outcome)
        {
            WorldEventExtraState extra = Extra(s);
            FactionClashRecord c = Find(s, r.Serial);
            if (extra == null || c == null)
            {
                return;
            }
            extra.FactionClashes = Array.FindAll(extra.FactionClashes, x => x != null && x.Serial != r.Serial);
            CombatSite site = HomeSite;
            int leftA = site?.DespawnSiegeGroup(c.KeyA) ?? 0;
            int leftB = site?.DespawnSiegeGroup(c.KeyB) ?? 0;
            var pos = new Vector2(c.X, c.Y);

            if (outcome == EventDirectorService.OutcomeSuccess)
            {
                // FGR-EVT-060：结束后发放来自两个阵营的三选一数据包（接入现有 LootPickService 管线）。
                LootPackageRecord pA = LootPickService.GrantEventPacket(s, c.FactionA, pos);
                LootPackageRecord pB = LootPickService.GrantEventPacket(s, c.FactionB, pos);
                c.PacketIdA = pA?.PacketId ?? string.Empty;
                c.PacketIdB = pB?.PacketId ?? string.Empty;
                if (pA != null)
                {
                    PacketsGranted++;
                }
                if (pB != null)
                {
                    PacketsGranted++;
                }
                int bonusTech = 0;
                if (c.PlayerIntervened && InterveneBonusTech > 0)
                {
                    bonusTech = GrantInterveneTech(s, c.Serial, InterveneBonusTech);
                }
                EventDirectorService.SetHistoryReward(s, r.Serial, bonusTech, string.Empty);
                extra.FactionClashCompleted++;
                CompletedCount++;

                int playerKills = c.PlayerKillsA + c.PlayerKillsB;
                FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, pos,
                    c.PlayerIntervened
                        ? GameText.Format("faction_clash.notify.end_intervened", FactionName(c.FactionA), FactionName(c.FactionB), playerKills, bonusTech)
                        : GameText.Format("faction_clash.notify.end_scavenge", FactionName(c.FactionA), FactionName(c.FactionB)));
            }
            else if (outcome == EventDirectorService.OutcomeExpired && leftA + leftB > 0)
            {
                FeedbackCues.RaiseLocated(FeedbackCueId.WorldEventNotice, pos,
                    GameText.Format("faction_clash.notify.withdrew", FactionName(c.FactionA), FactionName(c.FactionB), leftA + leftB));
            }
            Revision++;
        }

        private static int GrantInterveneTech(CampaignState s, int serial, int amount)
        {
            string tx = "faction-clash-tech:" + serial.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (CampaignEconomyLedger.Find(s, tx) != null)
            {
                return 0;
            }
            CampaignEconomyLedger.ProposeProduce(s, tx, EventId, CampaignEconomyLedger.ResourceTechData, amount);
            CampaignEconomyLedger.Reserve(s, tx);
            CampaignEconomyLedger.MarkRunning(s, tx);
            if (CampaignEconomyLedger.Commit(s, tx).Success)
            {
                HomeInventory.Touch();
                return amount;
            }
            return 0;
        }

        // ── 单位生成与读档恢复 ─────────────────────────────────────────────────

        private static int SpawnFactionSquad(CampaignState s, CombatSite site, FactionClashRecord c, string faction, int key,
            Vector2 sideCenter, Vector2 battleCenter, int count, int sideSalt)
        {
            int act = SandboxService.EffectiveAct(s);
            var defs = new List<RaidUnitDef>(4);
            RaidUnitDef fallback = null;
            foreach (RaidUnitDef u in RaidCatalog.Units)
            {
                if (u == null || u.Faction != faction)
                {
                    continue;
                }
                fallback ??= u;
                if (u.MinLevel <= act)
                {
                    defs.Add(u);
                }
            }
            if (defs.Count == 0 && fallback != null)
            {
                defs.Add(fallback);
            }
            if (defs.Count == 0 && RaidCatalog.Units.Count > 0)
            {
                defs.Add(RaidCatalog.Units[0]);
            }
            if (defs.Count == 0 || count <= 0)
            {
                return 0;
            }
            uint seed = Seed(s);
            int offset = (int)(WorldGenMath.Hash(seed, c.Serial, sideSalt * 17, SaltUnits) % (uint)defs.Count);
            float hp = DifficultyService.EnemyHealthMul(s);
            float dmg = DifficultyService.EnemyDamageMul(s);
            int placed = 0;
            for (int i = 0; i < count; i++)
            {
                float ang = (i * 360f / count + (WorldGenMath.Hash(seed, c.Serial, sideSalt * 17 + i + 1, SaltUnits) % 360u)) * Mathf.Deg2Rad;
                Vector2 p = sideCenter + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * 3f;
                GridCell cell = SiegeService.NearestPassable(new GridCell(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.y)), 6);
                RaidUnitDef unitDef = defs[(offset + i) % defs.Count];
                int unit = SiegeService.SpawnOne(site, key, new Vector2(cell.X + 0.5f, cell.Y + 0.5f), battleCenter, unitDef, false, hp, dmg);
                if (unit > 0)
                {
                    site.SetSiegeUnitMode(unit, BinGames.Sim.Combat.CombatSiegeMode.Skirmish);
                    Progression.MechanicCodex.OnEnemyEncountered(unitDef.EnemyTypeId);
                    placed++;
                }
            }
            return placed;
        }

        /// <summary>读档对账（家园战斗内核重建且交战仍在进行中）：按剩余台数补回双方实体，确保存读档前后一致。</summary>
        public static int RestoreAfterLoad(CampaignState s, CombatSite site)
        {
            if (s == null || site == null || site.IsDisposed)
            {
                return 0;
            }
            int restored = 0;
            foreach (FactionClashRecord c in Active(s))
            {
                if (c == null || !c.Spawned)
                {
                    continue;
                }
                var center = new Vector2(c.X, c.Y);
                Vector2 axis = BorderAxis(s, c.FactionA, c.FactionB);
                if (c.AliveA > 0 && site.CountSiegeGroup(c.KeyA) + site.CountHijackedInGroup(c.KeyA) == 0)
                {
                    int n = SpawnFactionSquad(s, site, c, c.FactionA, c.KeyA, center - axis * SideOffset, center, c.AliveA, 10);
                    c.AliveA = n;
                    restored += n;
                }
                if (c.AliveB > 0 && site.CountSiegeGroup(c.KeyB) + site.CountHijackedInGroup(c.KeyB) == 0)
                {
                    int n = SpawnFactionSquad(s, site, c, c.FactionB, c.KeyB, center + axis * SideOffset, center, c.AliveB, 11);
                    c.AliveB = n;
                    restored += n;
                }
            }
            RespawnedUnits += restored;
            if (restored > 0)
            {
                Revision++;
            }
            return restored;
        }

        private static Vector2 BorderAxis(CampaignState s, string factionA, string factionB)
        {
            WorldPlan plan = WorldGenService.PlanFor(s);
            PlannedTerritory ta = plan?.Find(factionA);
            PlannedTerritory tb = plan?.Find(factionB);
            if (ta != null && tb != null)
            {
                var d = new Vector2(tb.CenterX - ta.CenterX, tb.CenterY - ta.CenterY);
                if (d.sqrMagnitude > 1e-4f)
                {
                    return d.normalized;
                }
            }
            return Vector2.right;
        }

        /// <summary>阵营展示名（复用突袭 / 领地展示名）。</summary>
        public static string FactionName(string factionId) =>
            string.IsNullOrEmpty(factionId) ? string.Empty : WorldTransitSystem.OriginName(factionId);

        /// <summary>战略地图战区标签：“阵营交战：A（3）vs B（2）”。</summary>
        public static string MapLabel(FactionClashRecord c) => c == null
            ? string.Empty
            : GameText.Format("ui.map.faction_clash", FactionName(c.FactionA), c.AliveA, FactionName(c.FactionB), c.AliveB);
    }
}
