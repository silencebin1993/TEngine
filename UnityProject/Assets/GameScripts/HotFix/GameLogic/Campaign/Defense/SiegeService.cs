using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BinGames.Sim.Combat;
using BinGames.Sim.Nav;
using GameLogic.Campaign.Combat;
using GameLogic.Campaign.Economy;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Nav;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.Core;
using GameLogic.Localization;
using GameLogic.Notifications;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.Campaign.Defense
{
    /// <summary>
    /// FG6-DEF-05（FG06 FGR-DEF-030～032；FGT-DEF-005）：攻城行为的唯一业务入口（热更层）。
    ///
    /// - <b>到达展开</b>（DEBT-FG6DEF04-02 / DEBT-FG0ARCH03-01）：突袭队伍到达家园（或前哨站）后，按编成（fg.TbRaidUnit：单位种类 × 数量、其中精英、职能）
    ///   在集结点附近按确定性的螺旋排布生成战斗内核单位（攻城参数 fg.TbSiegeUnit、耐久 fg.TbMechEnemy、精英 ×siege.elite_*），置 <c>Engaged</c>，
    ///   开反应归因的突袭场次（FG-GAP-056）、发“突袭部队展开”通知。聚合体本身停在集结点。
    /// - <b>攻城剧场</b>：目标点周围 siege.theater_radius_cells 内的己方建筑外接矩形（含集结点）+ 边距，截到 siege.theater_max_cells；
    ///   职能表（fg.TbSiegeTarget）与集结点交给内核。剧场开着时，炮塔 / 防御建筑之外的建筑进内核当攻城目标（<see cref="SyncStructures"/>），
    ///   炮塔 / 防御结构单位标上类别与占地；耐久与建筑记录双向对账（受伤 = 内核 → 建筑，维修 = 建筑 → 内核）；阵亡 = 建筑被摧毁（留虚影、电网重算、废墟不再挡路）。
    /// - <b>按职能选目标、流场、破墙、撤退的逐单位逻辑全部在内核</b>（Main/Sim/Combat/CombatSiege.cs，Burst）。
    /// - <b>撤退</b>（FGR-DEF-032）：到达后超过 raid.time_limit_hours，或损失超过 siege.loss_retreat_ratio，全队改走撤退流场回集结点；走到的离场
    ///   （内核事件 SiegeExited）；全部离场 / 阵亡后：有幸存者 → 并回行进队伍、沿原路回据点（途中照常可被发现 / 拦截）；没有 → 被全歼（计划记 destroyed，队伍移除）。
    /// - <b>溅射</b>（承接 DEBT-FG3LOG03-04 / DEBT-FG3LOG02-03 / DEBT-FG3LOG05-12）：敌人打中建筑时，内核在被打的那一侧记命中格；每步取至多 N 格，
    ///   命中格附近的传送带 / 管线挨打、施工中的虚影累计伤害（打满 = 施工中被摧毁）。
    /// 推进只看步序号，与观察无关（FGR-BASE-021）；热更层每步 O(队伍数 + 溅射格数上限)，每 siege.sync_seconds O(剧场里的建筑数)；逐单位 / 逐格在 AOT。
    /// </summary>
    public static partial class SiegeService
    {
        public const string ReasonTime = "time";
        public const string ReasonLosses = "losses";

        /// <summary>本会话统计（自检 / 性能证据）。</summary>
        public static int UnfoldCount { get; private set; }
        public static int RetreatOrders { get; private set; }
        public static int Regroups { get; private set; }
        public static int Annihilations { get; private set; }
        /// <summary>撤退兜底触发的次数（下撤退令满 siege.retreat_max_seconds 还有单位走不回集结点 → 就地离场）。</summary>
        public static int RetreatTimeouts { get; private set; }
        public static int SyncCount { get; private set; }
        public static double LastUnfoldMs { get; private set; }
        public static double LastSyncMs { get; private set; }
        public static double MaxSyncMs { get; private set; }
        public static string LastProblem { get; private set; } = string.Empty;

        private static readonly HashSet<string> HookedOnce = new HashSet<string>(StringComparer.Ordinal);
        private static readonly int[] RoleScratch = new int[4];
        private static readonly List<int2> ExitScratch = new List<int2>(4);

        public static SiegeState StateOf(CampaignState s) => s?.Raids?.Siege;

        public static void EnsureState(CampaignState s)
        {
            if (s?.Raids == null)
            {
                return;
            }
            SiegeState st = s.Raids.Siege ??= new SiegeState();
            st.Structures ??= Array.Empty<SiegeStructureRecord>();
            st.SiteDamage ??= Array.Empty<SiegeSiteDamageRecord>();
            st.NotifiedBreaches ??= Array.Empty<string>();
            if (st.NextSerial < 1)
            {
                st.NextSerial = 1;
            }
            foreach (SiegeStructureRecord r in st.Structures)
            {
                if (r != null)
                {
                    r.BuildingId ??= string.Empty;
                }
            }
        }

        /// <summary>新会话（新建 / 读档 / 回主菜单）：运行时缓存清空（存档数据不动）。</summary>
        public static void ResetSessionState()
        {
            Rt.Clear();
            HookedOnce.Clear();
            UnfoldCount = 0;
            RetreatOrders = 0;
            Regroups = 0;
            Annihilations = 0;
            RetreatTimeouts = 0;
            SyncCount = 0;
            LastSyncMs = 0;
            MaxSyncMs = 0;
            LastProblem = string.Empty;
            CombatSite.SiegeRoleVisuals = SiegeCatalog.BuildRoleVisuals();
        }

        private static CombatSite HomeSite => WorldSimulation.Home != null && WorldSimulation.Home.IsLoaded ? WorldSimulation.Home.Combat : null;

        private static void Hook(string id)
        {
            if (HookedOnce.Add(id))
            {
                GuidanceHooks.Raise(id);
            }
        }

        private static void BindEvents()
        {
            CombatSite.SiegeStructEvent ??= OnStructKilled;
            CombatSite.SiegeExitEvent ??= OnUnitExited;
            CombatSite.SiegeKillEvent ??= RaidResultService.OnKilled; // FG6-DEF-08：攻城 / 拦截单位被击毁 → 结算、残骸、贡献、靶场解锁
            if (CombatSite.SiegeRoleVisuals == null)
            {
                CombatSite.SiegeRoleVisuals = SiegeCatalog.BuildRoleVisuals();
            }
        }

        public static int KeyOf(TransitGroupRecord g)
        {
            if (g == null)
            {
                return 0;
            }
            if (g.NavKey > 0)
            {
                return g.NavKey;
            }
            if (g.GroupId != null && g.GroupId.StartsWith("transit-", StringComparison.Ordinal)
                && int.TryParse(g.GroupId.Substring("transit-".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            {
                g.NavKey = n;
            }
            return g.NavKey;
        }

        /// <summary>到达家园 / 前哨站、已展开攻城、还没走完的队伍（不含拦截交战）。</summary>
        public static bool IsSieging(TransitGroupRecord g) =>
            g != null && g.Kind == TransitGroupKind.Raid && g.State == TransitGroupState.Arrived && g.Engaged && !g.Intercepted;

        public static IEnumerable<TransitGroupRecord> SiegingGroups(CampaignState state)
        {
            foreach (TransitGroupRecord g in WorldTransitSystem.Groups(state))
            {
                if (IsSieging(g))
                {
                    yield return g;
                }
            }
        }

        // ─────────────────────────────── 每步 ───────────────────────────────

        /// <summary>
        /// 世界模拟的每个固定步（家园载入时，在防御 / 维修无人机之后）：到达的队伍展开；溅射命中每步结算至多 N 格；
        /// 每 siege.sync_seconds 对账一次（建筑结构单位、撤退条件、全歼 / 收拢、破墙通知、剧场开关）。暂停不走，与观察无关。
        /// </summary>
        public static void WorldStep(CampaignState state, long ticksBefore, int worldHz)
        {
            if (state == null || worldHz <= 0)
            {
                return;
            }
            CombatSite site = HomeSite;
            if (site == null || site.IsDisposed)
            {
                return;
            }
            EnsureState(state);
            BindEvents();
            TransitGroupRecord[] groups = state.Raids?.InTransit;
            if (groups != null)
            {
                for (int i = 0; i < groups.Length; i++)
                {
                    TransitGroupRecord g = groups[i];
                    if (g != null && g.Kind == TransitGroupKind.Raid && g.State == TransitGroupState.Arrived && !g.Engaged && !g.Intercepted && g.UnitCount > 0)
                    {
                        Unfold(state, site, g);
                    }
                }
            }
            StepIntercepts(state, site, ticksBefore, worldHz);
            if (StateOf(state).TheaterActive)
            {
                // FG10-RAID-01：净化塔建成 / 拆除当步就更新投放目标；每步按当前建筑重算并与上次比较，O(净化塔数 + 攻城队伍数)，没变不写内核。
                ClarityRaidService.ApplyPolluteTargets(state, site, AnyClaritySieging(state), false);
            }
            DrainCollateral(state, site);
            long every = Math.Max(1, (long)Math.Round(SiegeCatalog.SyncSeconds * worldHz));
            if (ticksBefore % every == 0)
            {
                Sync(state, site);
            }
        }

        /// <summary>对账（每 siege.sync_seconds）：剧场开关、建筑结构单位、撤退条件、全歼 / 收拢、破墙通知。</summary>
        public static void Sync(CampaignState state, CombatSite site)
        {
            if (state == null || site == null || site.IsDisposed)
            {
                return;
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            SyncCount++;
            SiegeState st = StateOf(state);
            // FG6-DEF-08（FGR-DEF-053）：归还核心在内核里的耐久到下限 = 被摧毁（战役失败；家园随即冻结，之后的对账不再有意义）。
            if (st.TheaterActive && RaidResultService.CheckCore(state, site))
            {
                return;
            }
            CheckGroups(state, site);
            DespawnOrphans(state, site);
            bool any = false;
            foreach (TransitGroupRecord g in SiegingGroups(state))
            {
                any = true;
                break;
            }
            if (st.TheaterActive && !any)
            {
                EndTheater(state, site);
            }
            if (st.TheaterActive)
            {
                ApplyRoles(state, site, false); // FG10-RAID-01：澄净队伍到场 / 走光时换职能表（表没变内核不重建）
                SyncStructures(state, site);
                NotifyBreaches(state, site);
            }
            StepGuards(state, site);
            LastSyncMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            MaxSyncMs = Math.Max(MaxSyncMs, LastSyncMs);
        }

        // ─────────────────────────────── 展开 ───────────────────────────────

        private static readonly List<(RaidUnitDef Def, bool Elite)> UnitScratch = new List<(RaidUnitDef, bool)>(64);

        /// <summary>
        /// 一支到达的队伍展开成战斗内核单位：集结点 = 队伍位置附近第一个敌方可走格；剧场覆盖目标与集结点；按编成逐台生成（职能、精英、攻城参数）。
        /// 返回生成的台数。编成为空（测试 / 调试派出的老队伍）时按人数生成该阵营编成表里第一种单位。
        /// </summary>
        public static int Unfold(CampaignState state, CombatSite site, TransitGroupRecord g)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int key = KeyOf(g);
            if (key <= 0 || site == null || site.IsDisposed)
            {
                return 0;
            }
            GridCell gather = NearestPassable(NavService.CellOf(g.PosX, g.PosY), 12);
            g.GatherX = gather.X;
            g.GatherY = gather.Y;
            var target = new Vector2((float)g.TargetX, (float)g.TargetY);
            ExtendTheater(state, site, new GridCell(gather.X, gather.Y), NavService.CellOf(g.TargetX, g.TargetY));
            BuildUnitList(g);
            // FG6-DEF-09（FG16 第 3 节“敌人耐久和伤害”）：按当前难度的突袭敌人倍率生成（建造者 ×0.8 / 标准 ×1 / 严酷 ×1.2；难度说明里公开写出）。
            float str = StrengthOf(state, g); // FG14-SBX-01：后日谈高等级清洗的单位强度
            int n = SpawnUnits(site, key, gather, target, g.Faction, DifficultyService.EnemyHealthMul(state) * str, DifficultyService.EnemyDamageMul(state) * str, InsulateOf(state, g));
            g.Engaged = true;
            // FG10-RAID-01 复核 #1：ExtendTheater 写职能表时这支队伍还没 Engaged；展开当步就按“澄净在场”重写（不等对账，读档与不读档一致）。
            ApplyRoles(state, site, false);
            g.UnfoldedCount = n;
            g.ExitedCount = 0;
            g.SiegeRetreat = false;
            g.SiegeRetreatReason = string.Empty;
            g.SiegeRetreatTick = -1;
            StateOf(state).TotalUnfolded += n;
            ApplyExits(state, site);
            SyncStructures(state, site);
            ReactionAttribution.BeginRaid(state, g.GroupId);
            RaidResultService.Begin(state, g, site); // FG6-DEF-08（FGR-DEF-050）：开这支队伍的结算（记下伤害读数、预警 / 到达 / 展开的过程）
            UnfoldCount++;
            TEngine.Log.Info($"[SiegeService] 突袭 {g.GroupId}（{g.Faction}）在 ({gather.X},{gather.Y}) 展开 {n} 台，第 {GameClock.Ticks} 步");
            Hook(GuidanceHooks.SiegeFirstUnfold);
            int a = 0, b = 0, c = 0;
            foreach ((RaidUnitDef def, bool _) in UnitScratch)
            {
                CombatSiegeRole r = SiegeCatalog.RoleOf(def?.Role);
                if (r == CombatSiegeRole.Sabotage)
                {
                    b++;
                }
                else if (r == CombatSiegeRole.Siege)
                {
                    c++;
                }
                else
                {
                    a++;
                }
            }
            string where = GameText.Get(g.TargetKind == RaidDirectorService.TargetOutpost ? "siege.notify.unfold_outpost" : "siege.notify.unfold_home");
            NotificationCenter.Post("raid_siege", GameText.Format("siege.notify.unfold", n, where, a, b, c), new Vector3(gather.X, 0f, gather.Y));
            LastUnfoldMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return n;
        }

        private static void BuildUnitList(TransitGroupRecord g)
        {
            UnitScratch.Clear();
            int kinds = Math.Min(g.UnitIds?.Length ?? 0, Math.Min(g.UnitCounts?.Length ?? 0, g.EliteCounts?.Length ?? 0));
            for (int k = 0; k < kinds; k++)
            {
                if (!RaidCatalog.TryGetUnit(g.UnitIds[k], out RaidUnitDef def))
                {
                    continue;
                }
                int count = Math.Max(0, g.UnitCounts[k]);
                int elites = Math.Max(0, Math.Min(count, g.EliteCounts[k]));
                for (int j = 0; j < count; j++)
                {
                    UnitScratch.Add((def, j < elites));
                }
            }
            if (UnitScratch.Count > 0)
            {
                return;
            }
            RaidUnitDef fallback = null;
            foreach (RaidUnitDef u in RaidCatalog.Units)
            {
                if (fallback == null || (!string.IsNullOrEmpty(g.Faction) && u.Faction == g.Faction && fallback.Faction != g.Faction))
                {
                    fallback = u;
                }
            }
            for (int j = 0; j < Math.Max(1, g.UnitCount); j++)
            {
                UnitScratch.Add((fallback, false));
            }
        }

        /// <summary>
        /// FG14-SBX-01（FG12 第 4 节“清洗等级非常高：通过精英化和单位强度体现难度”）：队伍所属计划的单位强度（名额满、全部精英后剩余预算换成的耐久 / 伤害倍率，
        /// <see cref="RaidPlanRecord.Strength"/>）；没有计划 / 不是后日谈清洗 = 1。攻城投放、野外遭遇、登陆舱落地投放都乘它。
        /// </summary>
        public static float StrengthOf(CampaignState state, TransitGroupRecord g)
        {
            RaidPlanRecord p = g != null && !string.IsNullOrEmpty(g.PlanId) ? RaidDirectorService.FindPlan(state, g.PlanId) : null;
            return p != null && p.Strength > 1f ? p.Strength : 1f;
        }

        /// <summary>
        /// FG10-FAC-01（审查修复，FGR-FAC-004“突袭在出发时按当天的状态生成” / FGT-DEF-004 情报与实际一致）：突袭队伍的绝缘涂层取所属计划排定时选的反制
        /// （计划的反制 = clarity.em 才挂），与预警 / 情报 / 编成同一个值，不在到达那一刻重读当天的锁定；没有计划的队伍（领地骚扰）返回 null = 按当天锁定。
        /// </summary>
        public static bool? InsulateOf(CampaignState state, TransitGroupRecord g)
        {
            RaidPlanRecord p = g != null && !string.IsNullOrEmpty(g.PlanId) ? RaidDirectorService.FindPlan(state, g.PlanId) : null;
            return p != null ? p.Counter == "clarity.em" : (bool?)null;
        }

        private static int SpawnUnits(CombatSite site, int key, GridCell gather, Vector2 target, string faction, float hpMul, float dmgMul, bool? insulate)
        {
            int step = Math.Max(1, Mathf.RoundToInt(SiegeCatalog.SpawnSpacing));
            int placed = 0;
            int next = 0;
            int ring = 0;
            int want = UnitScratch.Count;
            var used = new HashSet<long>();
            while (next < want && ring <= 48)
            {
                for (int dy = -ring; dy <= ring && next < want; dy++)
                {
                    for (int dx = -ring; dx <= ring && next < want; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != ring)
                        {
                            continue;
                        }
                        int x = gather.X + dx * step;
                        int y = gather.Y + dy * step;
                        long k = ((long)x << 32) ^ (uint)y;
                        if (used.Contains(k) || !NavService.PassableNow(x, y, NavConst.ClassHostile))
                        {
                            continue;
                        }
                        used.Add(k);
                        // 复审修复（P2）：编成下标与成功台数分开记——生成失败（内核满）丢的是这一台本身、下标照样前进，不再缩短编成、总丢掉表尾那台（精英 / 维修机）。
                        (RaidUnitDef def, bool elite) = UnitScratch[next++];
                        if (SpawnOne(site, key, new Vector2(x, y), target, def, elite, hpMul, dmgMul, insulate) > 0)
                        {
                            placed++;
                            // FG9-UX-01（FGR-FAC-005）：突袭攻城单位来到家园 = 遭遇（家园观察与否结果一致，FGR-BASE-021）。
                            Progression.MechanicCodex.OnEnemyEncountered(def?.EnemyTypeId);
                        }
                        else
                        {
                            LastProblem = "攻城单位生成失败（战斗内核已满？）：" + (def?.EnemyTypeId ?? "(无编成)"); // loc-ignore: 开发者自检 / 诊断文本
                        }
                    }
                }
                ring++;
            }
            return placed;
        }

        /// <summary>生成一台攻城单位（按 fg.TbSiegeUnit；表里没有这种敌人时按原型参数，并记问题）。</summary>
        /// <remarks><paramref name="hpMul"/> / <paramref name="dmgMul"/> = 难度的突袭敌人耐久 / 伤害倍率（FG6-DEF-09，<see cref="DifficultyService.EnemyHealthMul"/>）。
        /// <paramref name="insulate"/> = 澄净绝缘涂层（null = 按澄净当天的锁定；突袭队伍传所属计划的反制，见 <see cref="InsulateOf"/>）。</remarks>
        public static int SpawnOne(CombatSite site, int key, Vector2 at, Vector2 target, RaidUnitDef def, bool elite, float hpMul = 1f, float dmgMul = 1f,
            bool? insulate = null)
        {
            CombatSiegeRole role = SiegeCatalog.RoleOf(def?.Role);
            if (role == CombatSiegeRole.None)
            {
                role = CombatSiegeRole.Assault;
            }
            float hpScale = SiegeCatalog.HpScale * (elite ? SiegeCatalog.EliteHpScale : 1f) * Math.Max(0.05f, hpMul);
            float dmgScale = (elite ? SiegeCatalog.EliteDamageScale : 1f) * Math.Max(0.05f, dmgMul);
            if (def == null || !SiegeCatalog.TryGetUnit(def.EnemyTypeId, out SiegeUnitDef u))
            {
                CombatBench.Spec s = CombatBench.FromTuning();
                u = new SiegeUnitDef
                {
                    Hp = s.RaiderHp, Speed = s.RaiderSpeed, Radius = s.RaiderRadius, Range = s.RaiderRange, Damage = s.RaiderDamage, Cooldown = s.RaiderCooldown,
                    ProjectileSpeed = s.RaiderProjectileSpeed, ProjectileRadius = s.RaiderProjectileRadius, StructureMult = 1f,
                };
                LastProblem = "fg.TbSiegeUnit 缺 " + (def?.EnemyTypeId ?? "(无编成)"); // loc-ignore: 开发者自检 / 诊断文本
            }
            int weapon = site.WeaponIndex(new CombatWeapon
            {
                Mode = CombatWeaponMode.Projectile,
                HasOutput = 1,
                TargetMode = CombatTargetMode.Nearest,
                Range = u.Range,
                Damage = u.Damage * dmgScale,
                Cooldown = u.Cooldown,
                ProjectileSpeed = u.ProjectileSpeed,
                ProjectileRadius = u.ProjectileRadius,
            });
            var bp = new CombatBehaviorProfile
            {
                Speed = u.Speed,
                SenseRange = u.Range,
                EffectAmount = u.HealAmount,
                EffectRange = u.HealRange,
                CycleSeconds = u.HealCooldown,
            };
            // FG9-FAC-01（DEBT-FG6DEF05-04 的静默部分）：攻城中的静默单位照样带专属语法——偏折场（磁暴棱柱）、静默潜伏（回声猎手）的参数取敌人表（同一份读法），
            // 内核按行为参数在攻城单位身上结算（与区域里同一套规则，FGR-FAC-003）。
            bool deflect = false;
            bool jam = false;
            float rear = 0f;
            bool eliteTier = false;
            if (def != null && Content.EnemyDefs.TryGet(def.EnemyTypeId, out GameConfig.fg.MechEnemy row))
            {
                // FG9-FAC-02（攻城中的铸造专属语法）：布雷车照样铺雷、装填机照样给攻城火炮加速装填（参数取敌人表，与区域同一份；齐射只在区域与地点里）；
                // 攻城重甲的背部弱点照常结算；敌人表层级是精英的单位本身就带精英标记（FG6-DEF-01“精英优先”有真目标）。
                // FG10-RAID-01（DEBT-FG9FAC02-03）：攻城重甲在攻城里也蓄力冲锋（参数同一份；内核 CombatSiegeLogic.StepSiegeCharge：冲向职能目标 / 挡路的墙，撞墙即停）。
                if (row.MaxPlaced > 0f || row.Behavior == Content.EnemyDefs.BehaviorReload || row.Behavior == Content.EnemyDefs.BehaviorCharge)
                {
                    var fp = new CombatBehaviorProfile();
                    EnemyFoundryParams.Apply(row, ref fp);
                    bp.ChargeSpeed = fp.ChargeSpeed;
                    bp.ChargeWarn = fp.ChargeWarn;
                    bp.ChargeSeconds = fp.ChargeSeconds;
                    bp.ChargeCooldown = fp.ChargeCooldown;
                    bp.ChargeKnock = fp.ChargeKnock;
                    bp.MineMax = fp.MineMax;
                    bp.MineCycle = fp.MineCycle;
                    bp.MineRadius = fp.MineRadius;
                    bp.MineDamage = fp.MineDamage * dmgScale;
                    bp.MineFuse = fp.MineFuse;
                    bp.MineLife = fp.MineLife;
                    bp.ReloadRange = fp.ReloadRange;
                    bp.ReloadRate = fp.ReloadRate;
                }
                rear = Math.Max(0f, row.RearBonus);
                eliteTier = Content.EnemyDefs.IsElite(row);
                if (row.Behavior == Content.EnemyDefs.BehaviorJamField && row.EffectRange > 0f && u.HealRange <= 0f)
                {
                    bp.EffectRange = row.EffectRange; // 干扰场半径（敌人表；与区域里的干扰机同一个数）
                    jam = true;
                }
                if (row.Behavior == Content.EnemyDefs.BehaviorDeflect)
                {
                    if (EnemyBehaviorReadings.TryGet(row.Behavior, out IEnemyBehaviorReading reading))
                    {
                        reading.FillProfile(row, ref bp);
                        deflect = true;
                    }
                }
                EnemySilentParams.ApplyLurk(row, ref bp);
                // FG10-FAC-01（攻城与据点展开中的澄净专属语法）：喷淋布区 / 枢轴喷灌 / 自爆与油迹 / 分裂 / 飞行与投放 / 抗性 / 建筑偏好的参数取敌人表（与区域同一份翻译），
                // 伤害类参数乘难度与精英倍率；带 adapt_insulate 的单位在澄净反制锁定为“绝缘涂层”的那天挂不上电击类标签（当天的锁定，FGR-FAC-004）。
                if (EnemyClarityParams.Has(row))
                {
                    bool ins = EnemyClarityParams.Insulates(row) && (insulate ?? Regions.ClarityCounterService.InsulateToday(CampaignSession.Current));
                    EnemyClarityParams.Apply(row, ref bp, dmgScale, ins, hpScale); // 分裂液耐久与本体同吃难度 / 精英耐久倍率
                }
                EnemyOverclockParams.Apply(row, ref bp, dmgScale); // FG11-FAC-01：超频专属语法（与区域同一份翻译；泄爆伤害乘难度与精英倍率）
                EnemyFleetParams.Apply(row, ref bp, dmgScale); // FG13-FAC-01：白潮专属语法（与区域同一份翻译；打击伤害乘难度与精英倍率）
            }
            int profile = site.ProfileIndex(bp);
            int unit = site.SpawnSiegeRaider(key, at, target, u.Radius, u.Speed, u.Hp * hpScale, u.FrontalReduction, weapon, profile, role, elite, u.StructureMult,
                RaidCatalog.KindOf(def), def?.EnemyTypeId);
            if (deflect && unit > 0)
            {
                site.SetUnitFlag(unit, CombatUnitFlags.DeflectArmed, true);
            }
            if (jam && unit > 0)
            {
                site.SetUnitFlag(unit, CombatUnitFlags.JamEmitter, true); // 干扰机压制信号塔一带：场内炮塔 / 机器接入被拒（FG09 第 4 章“突袭特点”）
            }
            if (rear > 0f && unit > 0)
            {
                site.SetBackHitBonus(unit, rear);
            }
            if (eliteTier && !elite && unit > 0)
            {
                site.SetUnitFlag(unit, CombatUnitFlags.Elite, true);
            }
            return unit;
        }

        /// <summary>离 <paramref name="from"/> 最近的敌方可走格（按切比雪夫环、固定顺序；找不到 = 原格）。</summary>
        public static GridCell NearestPassable(GridCell from, int radius)
        {
            for (int r = 0; r <= radius; r++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
                        {
                            continue;
                        }
                        if (NavService.PassableNow(from.X + dx, from.Y + dy, NavConst.ClassHostile))
                        {
                            return new GridCell(from.X + dx, from.Y + dy);
                        }
                    }
                }
            }
            return from;
        }

        // ─────────────────────────────── 剧场 ───────────────────────────────

        private static readonly List<GridCell> FootScratch = new List<GridCell>(32);

        /// <summary>剧场覆盖 <paramref name="gather"/> 与目标 <paramref name="target"/> 周围的己方建筑（已开着时取并集），截到最大边长；写进内核与存档。</summary>
        public static void ExtendTheater(CampaignState state, CombatSite site, GridCell gather, GridCell target)
        {
            SiegeState st = StateOf(state);
            int minX = Math.Min(gather.X, target.X), minY = Math.Min(gather.Y, target.Y);
            int maxX = Math.Max(gather.X, target.X), maxY = Math.Max(gather.Y, target.Y);
            float r = SiegeCatalog.TheaterRadius;
            float r2 = r * r;
            foreach (BuildingRecord b in state.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (b == null || b.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                float dx = b.Position.x - target.X;
                float dy = b.Position.y - target.Y;
                if (dx * dx + dy * dy > r2)
                {
                    continue;
                }
                FootScratch.Clear();
                HomeGridService.FootprintOf(b, FootScratch);
                foreach (GridCell c in FootScratch)
                {
                    minX = Math.Min(minX, c.X);
                    minY = Math.Min(minY, c.Y);
                    maxX = Math.Max(maxX, c.X);
                    maxY = Math.Max(maxY, c.Y);
                }
            }
            int m = SiegeCatalog.TheaterMargin;
            minX -= m;
            minY -= m;
            maxX += m;
            maxY += m;
            if (st.TheaterActive)
            {
                minX = Math.Min(minX, st.MinX);
                minY = Math.Min(minY, st.MinY);
                maxX = Math.Max(maxX, st.MaxX);
                maxY = Math.Max(maxY, st.MaxY);
            }
            int cap = SiegeCatalog.TheaterMaxCells;
            Clamp(ref minX, ref maxX, target.X, cap);
            Clamp(ref minY, ref maxY, target.Y, cap);
            st.TheaterActive = true;
            st.MinX = minX;
            st.MinY = minY;
            st.MaxX = maxX;
            st.MaxY = maxY;
            ApplyTheater(state, site);
        }

        private static void Clamp(ref int lo, ref int hi, int center, int cap)
        {
            if (hi - lo + 1 <= cap)
            {
                return;
            }
            int half = cap / 2;
            int nlo = Math.Max(lo, center - half);
            int nhi = nlo + cap - 1;
            if (nhi > hi)
            {
                nhi = hi;
                nlo = nhi - cap + 1;
            }
            lo = nlo;
            hi = nhi;
        }

        /// <summary>把存档里的剧场（矩形 / 职能表 / 破墙代价）写进内核（展开时、读档后第一步之前）。</summary>
        private static void ApplyTheater(CampaignState state, CombatSite site)
        {
            SiegeState st = StateOf(state);
            if (site == null || site.IsDisposed)
            {
                return;
            }
            ApplyRoles(state, site);
            site.SetSiegeTheater(st.TheaterActive, new int2(st.MinX, st.MinY), new int2(st.MaxX, st.MaxY), SiegeCatalog.BreachBaseCost,
                SiegeCatalog.BreachCostPerBand, SiegeCatalog.BreachHpBand, SiegeCatalog.RetargetSeconds, SiegeCatalog.ExitRadius);
        }

        /// <summary>FG10-RAID-01：有澄净队伍在攻城 → 净化塔提成主目标的那张职能表（<see cref="SiegeCatalog.RoleBiasFor"/>）；表没变内核不重建。展开 / 读档 / 每次对账调用，O(队伍 + 类别)。</summary>
        private static void ApplyRoles(CampaignState state, CombatSite site, bool force = true)
        {
            bool clarity = AnyClaritySieging(state);
            // FG11-RAID-01：有超频队伍在攻城 → 破坏职能（猎犬）以发电设施为主目标（SiegeCatalog.RoleBiasFor 的超频表）。
            site.SetSiegeRoles(SiegeCatalog.RoleMasksFor(clarity), SiegeCatalog.RoleBiasFor(clarity, AnyFactionSieging(state, Content.EnemyDefs.FactionOverclock)));
            ClarityRaidService.ApplyPolluteTargets(state, site, clarity, force); // 灭活无人机的投放目标（净化塔；只在澄净攻城时）
        }

        /// <summary>正在攻城的队伍里有没有澄净的（队伍的阵营；旧档没记时按所属计划）。</summary>
        public static bool AnyClaritySieging(CampaignState state) => AnyFactionSieging(state, RaidCatalog.FactionChemical);

        /// <summary>正在攻城的队伍里有没有 <paramref name="faction"/> 的（队伍的阵营；旧档没记时按所属计划）。O(队伍数)。</summary>
        public static bool AnyFactionSieging(CampaignState state, string faction)
        {
            foreach (TransitGroupRecord g in SiegingGroups(state))
            {
                string f = !string.IsNullOrEmpty(g.Faction) ? g.Faction : RaidDirectorService.FindPlan(state, g.PlanId)?.Faction;
                if (f == faction)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>集结点（撤退流场的终点）= 正在攻城的队伍的集结点（按队伍顺序）。</summary>
        private static void ApplyExits(CampaignState state, CombatSite site)
        {
            ExitScratch.Clear();
            foreach (TransitGroupRecord g in SiegingGroups(state))
            {
                ExitScratch.Add(new int2(g.GatherX, g.GatherY));
            }
            site.SetSiegeExits(ExitScratch);
        }

        /// <summary>没有队伍在攻城了：建筑结构单位的耐久写回建筑、移出内核；炮塔 / 防御结构单位清掉攻城类别；关剧场；结束反应归因的突袭场次。</summary>
        private static void EndTheater(CampaignState state, CombatSite site)
        {
            SiegeState st = StateOf(state);
            WriteTo(state);
            foreach (SiegeStructureRecord r in st.Structures)
            {
                if (r != null)
                {
                    site.RemoveSiegeStructure(r.Serial);
                    Rt.Remove(r.Serial);
                }
            }
            st.Structures = Array.Empty<SiegeStructureRecord>();
            ClearDefenseTargets(state, site);
            st.TheaterActive = false;
            st.SiteDamage = Array.Empty<SiegeSiteDamageRecord>();
            st.NotifiedBreaches = Array.Empty<string>();
            site.SetSiegeExits(null);
            ApplyTheater(state, site);
            ReactionAttribution.EndRaid(state);
        }

        private static readonly List<int> OrphanScratch = new List<int>(8);

        /// <summary>本会话清掉的无主攻城单位队伍数（自检读）。</summary>
        public static int OrphansRemoved { get; private set; }

        /// <summary>内核里还有单位、但行进队伍已经不在（被别的流程移除）的攻城 / 拦截单位：一并移除，不留无主的敌人（它们没有队伍就永远不会撤退或收拢）。</summary>
        private static void DespawnOrphans(CampaignState state, CombatSite site)
        {
            if (site.CollectSiegeGroups(OrphanScratch) == 0)
            {
                return;
            }
            foreach (int key in OrphanScratch)
            {
                if (GroupOwnerOf(state, key) == null)
                {
                    site.DespawnSiegeGroup(key);
                    OrphansRemoved++;
                }
            }
        }

        public const string OwnerRaid = "raid";
        public const string OwnerTerritory = "territory";
        public const string OwnerBoss = "boss";
        /// <summary>FG12-EVT-05：事件导演的事件召来的攻城组（诱饵终端的伏击）。</summary>
        public const string OwnerEvent = "event";

        /// <summary>
        /// 内核攻城组（队伍键）的主人：<see cref="OwnerRaid"/> = 突袭行进队伍（交战 / 拦截中）；<see cref="OwnerTerritory"/> = 正在迎战的据点 / 巡逻（FG8-EXP-03）；
        /// <see cref="OwnerBoss"/> = 洗礼塔战斗中召来的那一波（FG10-BOSS-01）；null = 无主（对账时收回）。无主收回与伤害来源码（FG-GAP-185）共用这一个判定。O(行进队伍数)。
        /// </summary>
        public static string GroupOwnerOf(CampaignState state, int key)
        {
            if (state == null || key <= 0)
            {
                return null;
            }
            foreach (TransitGroupRecord g in state.Raids?.InTransit ?? Array.Empty<TransitGroupRecord>())
            {
                if (g != null && (g.Engaged || g.Intercepted) && KeyOf(g) == key)
                {
                    return OwnerRaid;
                }
            }
            return TerritoryControlService.OwnsKey(state, key) ? OwnerTerritory : Regions.BaptismTowerBoss.OwnsKey(state, key) ? OwnerBoss
                : (Env.DecoyTerminalService.OwnsKey(state, key) || Env.FactionClashService.OwnsKey(state, key)) ? OwnerEvent : null;
        }
        // ─────────────────────────────── 撤退、收拢、全歼 ───────────────────────────────

        private static readonly List<TransitGroupRecord> FinishScratch = new List<TransitGroupRecord>(4);

        private static void CheckGroups(CampaignState state, CombatSite site)
        {
            FinishScratch.Clear();
            long limit = WorldTransitSystem.TimeLimitTicks;
            float ratio = SiegeCatalog.LossRetreatRatio;
            foreach (TransitGroupRecord g in SiegingGroups(state))
            {
                int key = KeyOf(g);
                int alive = site.CountSiegeGroup(key, RoleScratch);
                int lost = Math.Max(0, g.UnfoldedCount - alive - g.ExitedCount);
                if (!g.SiegeRetreat && alive > 0)
                {
                    if (limit > 0 && g.ArrivedAtTick >= 0 && GameClock.Ticks - g.ArrivedAtTick >= limit
                        && GameClock.Ticks - g.ArrivedAtTick >= WorldTransitSystem.TimeLimitTicksFor(state, g, limit)) // FG15-BAL-01（FG-GAP-254）：清洗波次按自己的时限
                    {
                        OrderRetreat(state, site, g, ReasonTime, alive, lost);
                    }
                    else if (g.UnfoldedCount > 0 && lost * 1000L > (long)Mathf.RoundToInt(ratio * 1000f) * g.UnfoldedCount) // 整数比较（千分比），0.7f × 10 不会因浮点误差在恰好 70% 时触发
                    {
                        OrderRetreat(state, site, g, ReasonLosses, alive, lost);
                    }
                }
                else if (g.SiegeRetreat && alive > 0)
                {
                    alive -= RetreatFallback(state, site, g, alive);
                }
                if (alive == 0 && site.CountHijackedInGroup(key) == 0) // EMG4-HIJ-01：还有被劫持的成员时等它期满（那次 SiegeKilled 进本次突袭结算）再收尾
                {
                    FinishScratch.Add(g);
                }
            }
            foreach (TransitGroupRecord g in FinishScratch)
            {
                Finish(state, site, g);
            }
            if (FinishScratch.Count > 0)
            {
                ApplyExits(state, site);
                StandingRuleService.NotifyRaidArrived(state);
            }
        }

        /// <summary>FGR-DEF-032：全队改走撤退流场回集结点（重选目标立即生效）。</summary>
        public static void OrderRetreat(CampaignState state, CombatSite site, TransitGroupRecord g, string reason, int alive, int lost)
        {
            if (g == null || g.SiegeRetreat)
            {
                return;
            }
            site.SetSiegeGroupRetreat(KeyOf(g));
            g.SiegeRetreat = true;
            g.SiegeRetreatReason = reason ?? string.Empty;
            g.SiegeRetreatTick = GameClock.Ticks;
            RetreatOrders++;
            Hook(GuidanceHooks.SiegeFirstRetreat);
            RaidResultService.OnRetreatOrdered(state, g, reason); // FG6-DEF-08：结算的过程时间线
            int pct = g.UnfoldedCount > 0 ? Mathf.RoundToInt(100f * lost / g.UnfoldedCount) : 0;
            double stayed = g.ArrivedAtTick >= 0 ? Math.Max(0, GameClock.Ticks - g.ArrivedAtTick) / (double)GameClock.StepHz : 0;
            string text = reason == ReasonLosses
                ? GameText.Format("siege.notify.retreat_losses", g.UnfoldedCount, pct, alive)
                : GameText.Format("siege.notify.retreat_time", g.UnfoldedCount, GameClock.FormatGameDuration(stayed), alive);
            NotificationCenter.Post("raid_withdrawn", text, new Vector3(g.GatherX, 0f, g.GatherY));
        }

        /// <summary>
        /// 复审修复（P1，B11 软锁保底 / FGR-DEF-032）：撤退的兜底。正常情况下撤退单位沿撤退流场走回集结点，路被重新堵死时沿撤退破墙场拆出去（内核）；
        /// 只有连墙都拆不出去（例如被地形困住）时，下撤退令满 siege.retreat_max_seconds 后还在家园里的单位就地离场（算离场、不算阵亡），队伍随即并回行进队伍原路返回——
        /// 撤退一定能收尾，剧场 / 战时预案 / 反应归因场次不会因为几台卡住的敌人永远开着。返回离场的台数。
        /// </summary>
        private static int RetreatFallback(CampaignState state, CombatSite site, TransitGroupRecord g, int alive)
        {
            if (g.SiegeRetreatTick <= 0)
            {
                g.SiegeRetreatTick = GameClock.Ticks; // 旧档没有这一项：从现在起算
                return 0;
            }
            if (GameClock.Ticks - g.SiegeRetreatTick < GameClock.TicksFor(SiegeCatalog.RetreatMaxSeconds))
            {
                return 0;
            }
            site.DespawnSiegeGroup(KeyOf(g));
            g.ExitedCount += alive;
            StateOf(state).TotalExited += alive;
            RetreatTimeouts++;
            TEngine.Log.Info($"[SiegeService] 突袭 {g.GroupId} 撤退 {SiegeCatalog.RetreatMaxSeconds:F0} 游戏秒仍有 {alive} 台走不回集结点（被困住、拆不出去），按离场处理，第 {GameClock.Ticks} 步");
            return alive;
        }

        /// <summary>内核里这支队伍没有单位了：有离场的 → 并回行进队伍沿原路回据点；没有 → 被全歼。</summary>
        private static void Finish(CampaignState state, CombatSite site, TransitGroupRecord g)
        {
            RaidResultService.End(state, g); // FG6-DEF-08（FGR-DEF-050“结束条件：敌人全灭或撤退”）：在队伍并回行进 / 被移除之前结算
            if (g.ExitedCount > 0)
            {
                g.UnitCount = g.ExitedCount;
                g.PosX = g.GatherX;
                g.PosY = g.GatherY;
                Regroups++;
                string where = WorldTransitSystem.OriginName(g.OriginId);
                WorldTransitSystem.BeginRetreat(state, g, GameText.Format("siege.notify.regrouped", g.ExitedCount,
                    string.IsNullOrEmpty(where) ? GameText.Get("raid.withdrawn.home") : where));
                return;
            }
            RaidPlanRecord p = RaidDirectorService.FindPlan(state, g.PlanId);
            if (p != null)
            {
                p.EndReason = RaidDirectorService.EndDestroyed;
            }
            Annihilations++;
            Hook(GuidanceHooks.SiegeFirstDestroyed);
            NotificationCenter.Post("raid_destroyed", GameText.Format("siege.notify.destroyed", g.UnfoldedCount), new Vector3(g.GatherX, 0f, g.GatherY));
            WorldTransitSystem.RemoveDestroyed(state, g);
        }

        // ─────────────────────────────── 内核事件 ───────────────────────────────

        /// <summary>攻城单位走到集结点离场：记一台（全部离场 / 阵亡后在对账里收拢）。</summary>
        private static void OnUnitExited(CombatSite site, int groupKey, CombatEvent e)
        {
            CampaignState state = CampaignSession.Current;
            foreach (TransitGroupRecord g in WorldTransitSystem.Groups(state))
            {
                if (g != null && KeyOf(g) == groupKey)
                {
                    g.ExitedCount++;
                    StateOf(state).TotalExited++;
                    return;
                }
            }
        }

        // ─────────────────────────────── 存档与读档 ───────────────────────────────

        /// <summary>家园战斗内核刚建好 / 从快照恢复之后（第一步之前）：绑定事件，按存档重设剧场、职能表、集结点（内核快照不存这些配置）。</summary>
        public static void RestoreAfterLoad(CampaignState state, CombatSite site)
        {
            EnsureState(state);
            BindEvents();
            SiegeState st = StateOf(state);
            if (site == null || site.IsDisposed)
            {
                return;
            }
            ApplyTheater(state, site);
            ApplyExits(state, site);
            if (!st.TheaterActive)
            {
                return;
            }
            // FG6-DEF-08（FGT-DEF-009 修复）：耐久对账的“上次推给内核的值”按存档里的建筑记录补回（存档不改写记录，任何时刻推送值 = 记录）。
            // 不补的话读档后第一次对账一律按“内核 → 记录”拉回：读档后才发生的维修（记录变了）在不存档连续跑里会推给内核，读档后却被内核的旧耐久盖掉——两条路分叉。
            foreach (SiegeStructureRecord r in st.Structures)
            {
                BuildingRecord b = r != null ? HomeGridService.FindBuilding(state, r.BuildingId) : null;
                if (b != null)
                {
                    RuntimeOf(r.Serial).LastPushedHp = BuildingOps.Durability(b);
                }
            }
            // 读档时内核快照里没有的建筑结构单位（例如旧快照）：下一次对账补上；记录在案、内核里没有的单位不在这里补，免得改变读档那一刻的内核状态。
        }

        /// <summary>
        /// 存档前。FG6-DEF-08 复修（FGT-DEF-009）：不再把内核耐久写回建筑——建筑结构单位连同耐久随内核快照，记录保持上一次对账的值
        /// （被别处改过时已立即推给内核，<see cref="CommitRecord"/>），存档对模拟没有副作用；读档按记录补回“上次推送值”（<see cref="RestoreAfterLoad"/>）。
        /// 原来在这里写回：存档那一刻改了记录和推送值，存在哪一步（随倍速 / 帧率变）就会改变之后的对账与维修推送。
        /// </summary>
        public static void WriteTo(CampaignState state)
        {
        }

        /// <summary>自检 / 确定性对照：攻城域与正在攻城的队伍的规范化快照。</summary>
        public static string Snapshot(CampaignState state)
        {
            SiegeState st = StateOf(state);
            if (st == null)
            {
                return string.Empty;
            }
            var sb = new StringBuilder(256);
            sb.Append(st.TheaterActive ? 'T' : 'F').Append(st.MinX).Append(',').Append(st.MinY).Append(',').Append(st.MaxX).Append(',').Append(st.MaxY)
              .Append('|').Append(st.NextSerial).Append('|').Append(st.TotalUnfolded).Append('|').Append(st.TotalExited).Append('|').Append(st.TotalDestroyedBuildings);
            foreach (SiegeStructureRecord r in st.Structures)
            {
                sb.Append("|S").Append(r.Serial).Append(':').Append(r.BuildingId);
            }
            foreach (SiegeSiteDamageRecord r in st.SiteDamage)
            {
                sb.Append("|D").Append(r.BuildingId).Append(':').Append(r.Damage.ToString("R", CultureInfo.InvariantCulture));
            }
            foreach (TransitGroupRecord g in WorldTransitSystem.Groups(state))
            {
                if (g == null)
                {
                    continue;
                }
                sb.Append("|G").Append(g.GroupId).Append(':').Append((int)g.State).Append(g.Engaged ? 'E' : '-').Append(g.Intercepted ? 'I' : '-').Append(g.SiegeRetreat ? 'R' : '-')
                  .Append(g.UnfoldedCount).Append('/').Append(g.ExitedCount).Append('/').Append(g.UnitCount).Append('@').Append(g.GatherX).Append(',').Append(g.GatherY)
                  .Append(':').Append(g.SiegeRetreatReason).Append('#').Append(g.SiegeRetreatTick);
            }
            return sb.ToString();
        }

        /// <summary>状态行（突袭 HUD / 自检）：正在攻城的总台数、各职能、已损失比例。</summary>
        public static string StatusLine(CampaignState state)
        {
            CombatSite site = HomeSite;
            if (site == null)
            {
                return string.Empty;
            }
            int total = 0, a = 0, b = 0, c = 0, unfolded = 0, lost = 0;
            foreach (TransitGroupRecord g in SiegingGroups(state))
            {
                int alive = site.CountSiegeGroup(KeyOf(g), RoleScratch);
                total += alive;
                a += RoleScratch[1];
                b += RoleScratch[2];
                c += RoleScratch[3];
                unfolded += g.UnfoldedCount;
                lost += Math.Max(0, g.UnfoldedCount - alive - g.ExitedCount);
            }
            if (unfolded == 0)
            {
                return string.Empty;
            }
            return GameText.Format("siege.status.active", total, a, b, c, Mathf.RoundToInt(100f * lost / unfolded));
        }

        private static bool IsBuilt(BuildingRecord b) =>
            b != null && (b.ConstructionState == BuildingConstructionState.Operational || b.ConstructionState == BuildingConstructionState.Disabled)
                      && !HomeGridService.IsRelocationGhost(b);
    }
}
