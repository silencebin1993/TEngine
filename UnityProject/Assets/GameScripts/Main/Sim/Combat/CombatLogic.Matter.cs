using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Sim.Combat
{
    /// <summary>
    /// EMG2-MAT-01（FG19 FGR-EMG-080～083；FG19B 第 1、8 节；ADR-EMG-001 ⑤ B′）：物质斑块层——全部逐斑块 / 逐单位逻辑都在这里（Main/Sim，Burst 内核），热更层不遍历斑块。
    /// - 生成（排放写端 / 残骸崩解 / 规则产物 / 热更注入）：先并入重叠的同物质同层斑块；某物质到软上限 → 就近并入 6 米内同种，再不行同种最早提前到期；
    ///   战斗斑块到总上限（容量 − 世界源保留额）→ 并入最近同物质，再不行同层最早提前到期；世界源只占保留额、不被挤掉。每步生成 ≤ emg.patch.spawn_per_step，其余进待生成表顺延。
    ///   降级全部计数（<see cref="EmgScalars"/> Patch*），热更层调试行可见。
    /// - 节拍：每块自带 NextTick 错相，到期斑块按 (NextTick, Id) 升序每步最多结算 emg.patch.per_step 块，其余 NextTick 不变、下一步优先（不按下标分桶）；
    ///   内容 = 衰减（蒸干 / 燃尽在最后 25% 缩半径，气体扩散稀释）、明火排烟、同物质同层重叠合并（Owner 与因果链取份量大者并记“合并”）、到期。
    /// - 单位接触：单位按槽位分 0.25 秒一轮的桶（每步约 1/15），经空间哈希只查本单位所在格的斑块（≤ 4 块），不认阵营（中立）：挂沾染位、直接接触伤害走 DamageFrom（evt.hurt Code = 斑块 4）、
    ///   直接减速；离地单位不吃地面层；进 / 离物质发 evt.enter / evt.leave（Code = 物质码）。
    /// - 弹体：每步线段经空间哈希查穿过的斑块，挂沾染（命中时带给目标）；进 / 离发 evt.enter / evt.leave（宿主 = 载荷，位置 = 斑块中心，FG19A N14 入场引信）。
    /// 斑块列表不压实：被合并 / 到期的槽位记 Matter = 0（墓碑），生成时复用第一个空槽（下标稳定，空间哈希只在增删 / 外接格变大时重建）；快照只写活着的斑块。
    /// </summary>
    public static partial class CombatLogic
    {
        // ─────────────────────────────── 配置 ───────────────────────────────

        internal static bool EmgPatchesOn(ref CombatData d) => d.Config.EmgPatchOn != 0 && d.EmgMatters.IsCreated && d.EmgMatters[EmgMatterConst.Oil].Valid;

        private static int PatchCapOf(ref CombatData d) => d.Config.EmgPatchCapacity > 0 ? math.min(d.Config.EmgPatchCapacity, EmgMatterConst.DefaultCapacity) : EmgMatterConst.DefaultCapacity;

        private static int PatchReserveOf(ref CombatData d) =>
            math.min(d.Config.EmgPatchReserve > 0 ? d.Config.EmgPatchReserve : EmgMatterConst.DefaultReserveWorld, PatchCapOf(ref d));

        private static int PatchPerStepOf(ref CombatData d) => d.Config.EmgPatchPerStep > 0 ? d.Config.EmgPatchPerStep : EmgMatterConst.DefaultPerStep;

        private static int PatchSpawnPerStepOf(ref CombatData d) => d.Config.EmgPatchSpawnPerStep > 0 ? d.Config.EmgPatchSpawnPerStep : EmgMatterConst.DefaultSpawnPerStep;

        private static int PatchNeighborsOf(ref CombatData d) => d.Config.EmgPatchNeighbors > 0 ? d.Config.EmgPatchNeighbors : EmgMatterConst.DefaultMaxNeighbors;

        private static float PatchTickOf(ref CombatData d) => d.Config.EmgPatchTick > 0f ? d.Config.EmgPatchTick : EmgMatterConst.DefaultTick;

        private static float PatchMaxRadiusOf(ref CombatData d) => d.Config.EmgPatchMaxRadius > 0f ? d.Config.EmgPatchMaxRadius : EmgMatterConst.DefaultMaxRadius;

        private static float PatchSoftMergeOf(ref CombatData d) => d.Config.EmgPatchSoftMerge > 0f ? d.Config.EmgPatchSoftMerge : EmgMatterConst.DefaultSoftMergeRadius;

        private static float GasMinConcOf(ref CombatData d) => d.Config.EmgGasMinConc > 0f ? d.Config.EmgGasMinConc : EmgMatterConst.DefaultMinConc;

        internal static void EmgHashEnsurePublic(ref CombatData d) => EmgHashEnsure(ref d);

        internal static EmgMatter MatterOf(ref CombatData d, int m) => m >= 1 && m <= EmgMatterConst.Count && d.EmgMatters.IsCreated ? d.EmgMatters[m] : default;

        private static bool PatchAlive(in CombatZone z) => z.Matter != 0;

        private static bool PatchWorld(in CombatZone z) => (z.PFlags & EmgMatterConst.FlagWorld) != 0;

        /// <summary>见 <see cref="CombatKernel.StructHazardIn"/>：斑块（物质 structDps &gt; 0；迁入斑块按区域载荷只认燃烧液洼）与区域（燃烧液洼）里有没有一块盖住矩形里的某一格。</summary>
        internal static bool EmgStructHazardIn(ref CombatData d, int minX, int minY, int maxX, int maxY)
        {
            for (int i = 0; i < d.Patches.Length; i++)
            {
                CombatZone z = d.Patches[i];
                if (PatchAlive(z) && (IsLegacy(z) ? BurningLeak(z) : MatterOf(ref d, z.Matter).StructDps > 0f) && CoversCell(z, minX, minY, maxX, maxY))
                {
                    return true;
                }
            }
            for (int i = 0; i < d.Zones.Length; i++)
            {
                CombatZone z = d.Zones[i];
                if (BurningLeak(z) && CoversCell(z, minX, minY, maxX, maxY))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>见 <see cref="CombatKernel.StructHazardEscape"/>。</summary>
        internal static bool EmgStructHazardEscape(ref CombatData d, double2 pos, out double2 safe)
        {
            float margin = d.Config.EmgAvoidMargin > 0f ? d.Config.EmgAvoidMargin : EmgRuleConst.DefaultAvoidMargin;
            safe = pos;
            bool inside = false;
            for (int iter = 0; iter < 8 && StructHazardAt(ref d, safe, margin, out CombatZone z); iter++)
            {
                inside = true;
                double2 v = safe - z.Pos;
                double len = math.length(v);
                safe = z.Pos + (len > 1e-6 ? v / len : new double2(1, 0)) * (z.Radius + margin + 0.5);
            }
            return inside;
        }

        private static bool StructHazardAt(ref CombatData d, double2 p, float margin, out CombatZone hit)
        {
            for (int i = 0; i < d.Patches.Length; i++)
            {
                CombatZone z = d.Patches[i];
                if (PatchAlive(z) && (IsLegacy(z) ? BurningLeak(z) : MatterOf(ref d, z.Matter).StructDps > 0f) && z.Radius > 0f && math.distancesq(z.Pos, p) <= (z.Radius + margin) * (z.Radius + margin))
                {
                    hit = z;
                    return true;
                }
            }
            for (int i = 0; i < d.Zones.Length; i++)
            {
                CombatZone z = d.Zones[i];
                if (BurningLeak(z) && z.Radius > 0f && math.distancesq(z.Pos, p) <= (z.Radius + margin) * (z.Radius + margin))
                {
                    hit = z;
                    return true;
                }
            }
            hit = default;
            return false;
        }

        private static bool BurningLeak(in CombatZone z) => z.Kind == CombatConst.ZoneKindLeak && z.Phase == CombatConst.LeakPhaseReacted && z.StatusDps > 0f;

        private static bool CoversCell(in CombatZone z, int minX, int minY, int maxX, int maxY)
        {
            int cx = (int)math.round((float)z.Pos.x), cy = (int)math.round((float)z.Pos.y);
            int dx = math.clamp(cx, minX, maxX) - cx, dy = math.clamp(cy, minY, maxY) - cy;
            return z.Radius > 0f && dx * dx + dy * dy <= z.Radius * z.Radius;
        }

        /// <summary>占世界源保留额的斑块：常驻世界源，或首领灌注（FlagReserved）。</summary>
        private static bool PatchInReserve(in CombatZone z) => (z.PFlags & (EmgMatterConst.FlagWorld | EmgMatterConst.FlagReserved)) != 0;

        // ─────────────────────────────── 生成 ───────────────────────────────

        /// <summary>
        /// 请求生成一块斑块（排放写端 / 残骸崩解 / 规则产物 / 热更注入）。<paramref name="seconds"/> ≤ 0 = 按物质默认存续（fg.TbMatter lifetime）。
        /// 本步生成额度用完时进待生成表顺延（生成时才开始计寿命，FGR-EMG-063）；返回 true = 已生成或已顺延，false = 层没开 / 参数不合法 / 被降级丢弃（计数）。
        /// </summary>
        internal static bool EmgRequestPatch(ref CombatData d, byte matter, double2 pos, float radius, float amount, float seconds, int ownerId, int chain, byte depth,
            byte flags = 0, byte phase = 0)
        {
            // 写入口与读档（PendPatchValid）同口径：顺延记录写得进去就一定读得回来
            if (!EmgPatchesOn(ref d) || !MatterOf(ref d, matter).Valid || !(radius > 0f) || !math.isfinite(radius) || !math.isfinite(amount) || !math.isfinite(seconds)
                || !math.all(math.isfinite(pos)) || depth > EmgConst.MaxDepth || chain < 0 || phase > EmgMatterConst.PhaseFromWreck)
            {
                return false;
            }
            EmgScalars es = d.EmgS[0];
            if ((flags & (EmgMatterConst.FlagWorld | EmgMatterConst.FlagReserved)) == 0 && es.PatchSpawnedStep >= PatchSpawnPerStepOf(ref d))
            {
                if (d.EmgPending.Length >= EmgConst.PendingCapacity)
                {
                    es.PatchDropped++;
                    d.EmgS[0] = es;
                    return false;
                }
                es.PatchDeferred++;
                d.EmgS[0] = es;
                d.EmgPending.Add(new EmgSpawn
                {
                    Kind = EmgConst.PendPatch, Armed = 1, Count = 1, SubForm = matter, Pos = pos, ZoneRadius = radius, Damage = amount, ZoneLife = seconds,
                    Owner = ownerId, Chain = chain, Depth = depth, Gen = flags, Faction = phase, Prog = -1, Weapon = -1,
                    RuleKey = d.EmgRuleKeyNow, Owners = d.EmgRuleOwnersNow,
                });
                return true;
            }
            return EmgPlacePatch(ref d, matter, pos, radius, amount, seconds, ownerId, chain, depth, flags, phase) >= 0;
        }

        /// <summary>待生成表里顺延的斑块：本步还有额度就生成（返回 true = 处理完，不再留在表里）。</summary>
        private static bool EmgPendPatch(ref CombatData d, in EmgSpawn s)
        {
            if (!EmgPatchesOn(ref d))
            {
                return true; // 层被关（emg.stage 回落）：作废
            }
            if (d.EmgS[0].PatchSpawnedStep >= PatchSpawnPerStepOf(ref d))
            {
                return false;
            }
            int key0 = d.EmgRuleKeyNow;
            EmgOwners owners0 = d.EmgRuleOwnersNow;
            int spawned0 = d.EmgS[0].PatchSpawnedStep;
            d.EmgRuleKeyNow = s.RuleKey;
            d.EmgRuleOwnersNow = s.Owners;
            EmgPlacePatch(ref d, s.SubForm, s.Pos, s.ZoneRadius, s.Damage, s.ZoneLife, s.Owner, s.Chain, s.Depth, s.Gen, s.Faction);
            // 顺延请求命中合并/丢弃也消耗 1 点本步生成额度，防止单步 StepPendingPatches / StepEmgPending 对数百条软上限并入无限空转导致尖峰
            if (d.EmgS[0].PatchSpawnedStep == spawned0)
            {
                EmgScalars es = d.EmgS[0];
                es.PatchSpawnedStep++;
                d.EmgS[0] = es;
            }
            d.EmgRuleKeyNow = key0;
            d.EmgRuleOwnersNow = owners0;
            return true;
        }

        /// <summary>
        /// 步首：顺延斑块先占本步生成额度（先进先出；复审 P2：原先 5e 才处理，本步新请求先用掉额度，最早顺延的可能一直轮不到）。
        /// 处理完的只置 Count = 0 不挪位置（ArmCursor 记的是表内下标），5e 压缩时移走。O(待生成数)，只在待生成表非空时。
        /// </summary>
        internal static void StepPendingPatches(ref CombatData d)
        {
            int quota = PatchSpawnPerStepOf(ref d);
            for (int i = 0; i < d.EmgPending.Length && d.EmgS[0].PatchSpawnedStep < quota; i++)
            {
                EmgSpawn s = d.EmgPending[i];
                if (s.Kind == EmgConst.PendPatch && s.Count != 0 && EmgPendPatch(ref d, s))
                {
                    s.Count = 0;
                    d.EmgPending[i] = s;
                }
            }
        }

        /// <summary>真正落一块斑块（含合并与容量降级）。返回斑块下标（并入已有斑块时是那一块），−1 = 丢弃。一次 O(斑块数) 扫描，生成每步 ≤ 32 块。</summary>
        internal static int EmgPlacePatch(ref CombatData d, byte matter, double2 pos, float radius, float amount, float seconds, int ownerId, int chain, byte depth,
            byte flags, byte phase)
        {
            EmgMatter m = MatterOf(ref d, matter);
            bool world = (flags & EmgMatterConst.FlagWorld) != 0;
            bool inReserve = world || (flags & EmgMatterConst.FlagReserved) != 0;
            float maxR = PatchMaxRadiusOf(ref d);
            radius = inReserve ? radius : math.min(radius, maxR);
            amount = amount > 0f ? amount : 1f;
            double now = d.Scalars[0].Time;
            float life = seconds > 0f ? seconds : m.LifeFor(amount);
            EmgScalars es = d.EmgS[0];
            bool checkOverlap = m.MergeOverlap > 0f && !inReserve;
            var incoming = new CombatZone
            {
                Pos = pos, Radius = radius, R0 = radius, Amount = amount, Matter = matter, Layer = m.Layer, PFlags = flags, Phase = phase, Owner = ownerId,
                Owners = EmgOwnersOfNew(ref d, ownerId), RuleKey = d.EmgRuleKeyNow, EmgChain = chain, EmgDepth = depth, Born = now, Until = world ? double.MaxValue : now + life,
                Temp = m.TempInit, Conc = 1f, Hp = m.Solid != 0 ? m.Hp : 0f, Faction = CombatFaction.Neutral, Kind = EmgMatterConst.ZoneKindPatch,
            };

            // 快路径：哈希已干净且可重叠合并时，先经斑块格链 O(格内斑块数) 找重叠最多的同种（与全表扫同判据、同 EmgId 断平局，100% 逐位一致）；命中直接合并免 600~1024 全表扫描
            if (checkOverlap && es.HashDirty == 0 && es.PatchLive > 0)
            {
                int fastOverlap = -1;
                int fastOverlapId = int.MaxValue;
                double fastRatio = 0;
                int ox0 = EmgHash.CellOf(pos.x - radius), ox1 = EmgHash.CellOf(pos.x + radius);
                int oy0 = EmgHash.CellOf(pos.y - radius), oy1 = EmgHash.CellOf(pos.y + radius);
                for (int ocy = oy0; ocy <= oy1; ocy++)
                {
                    for (int ocx = ox0; ocx <= ox1; ocx++)
                    {
                        for (int node = d.EmgHash.PatchHead[EmgHash.PatchSlot(ocx, ocy)] - 1; node >= 0;)
                        {
                            int4 cell = d.EmgHash.PatchNodes[node];
                            node = cell.w;
                            int j = cell.z;
                            if (cell.x != ocx || cell.y != ocy || j >= d.Patches.Length)
                            {
                                continue;
                            }
                            ref CombatZone z = ref d.Patches.ElementAt(j);
                            if (z.Matter != matter || PatchInReserve(z) || IsLegacy(z))
                            {
                                continue;
                            }
                            double sumR = (double)z.Radius + radius;
                            double d2 = math.distancesq(z.Pos, pos);
                            if (d2 >= sumR * sumR)
                            {
                                continue;
                            }
                            double ratio = OverlapRatioDist(math.sqrt(d2), z.Radius, radius);
                            if (ratio >= m.MergeOverlap && (ratio > fastRatio || (ratio == fastRatio && z.EmgId < fastOverlapId)))
                            {
                                fastRatio = ratio;
                                fastOverlap = j;
                                fastOverlapId = z.EmgId;
                            }
                        }
                    }
                }
                if (fastOverlap >= 0 && EmgMergeInto(ref d, fastOverlap, incoming, false))
                {
                    return fastOverlap;
                }
            }

            // 一次扫描：同种数量 / 战斗与世界源数量 / 重叠最多的可合并同种 / 最近同种（软上限 6 米内与总上限不限距离）/ 同种最早 / 同层最早
            int sameCount = 0, combat = 0, worldN = 0, free = -1;
            int bestOverlap = -1, nearest = -1, oldestSame = -1, oldestLayer = -1;
            int nearestId = int.MaxValue, bestOverlapId = int.MaxValue, oldestSameId = int.MaxValue, oldestLayerId = int.MaxValue;
            double oldestSameBorn = double.MaxValue, oldestLayerBorn = double.MaxValue;
            double bestRatio = 0, nearD2 = double.MaxValue;
            float soft = PatchSoftMergeOf(ref d);
            bool persistOn = d.Config.EmgPersist != 0;
            for (int i = 0; i < d.Patches.Length; i++)
            {
                ref CombatZone z = ref d.Patches.ElementAt(i); // 修复轮 3（FGR-EMG-200）：生成时的全表扫只读引用（满载补斑块那一步每步 32 次）
                if (!PatchAlive(z))
                {
                    if (free < 0)
                    {
                        free = i;
                    }
                    continue;
                }
                if (PatchInReserve(z))
                {
                    worldN++;
                    continue;
                }
                combat++;
                if (z.Layer == m.Layer && (!persistOn || !PatchKept(ref d, z)) && (oldestLayer < 0 || z.Born < oldestLayerBorn || (z.Born == oldestLayerBorn && z.EmgId < oldestLayerId)))
                {
                    oldestLayer = i; // EMG2-PERSIST-01：总上限不挤长期留存固态（它们只按 emg.persist.patch_max 崩解为碎屑）
                    oldestLayerBorn = z.Born;
                    oldestLayerId = z.EmgId;
                }
                if (z.Matter != matter)
                {
                    continue;
                }
                sameCount++;
                if (oldestSame < 0 || z.Born < oldestSameBorn || (z.Born == oldestSameBorn && z.EmgId < oldestSameId))
                {
                    oldestSame = i;
                    oldestSameBorn = z.Born;
                    oldestSameId = z.EmgId;
                }
                if (IsLegacy(z))
                {
                    // EMGR-MAT-01（FG19B:221“并入物质斑块上限”）：迁入斑块计入同种 / 总上限、可被选作最早提前到期；
                    // shortcut: 迁入斑块带区域载荷、没法按份量合并，不当合并对象；迁入斑块改写成真物质后再并入合并
                    continue;
                }
                double d2 = math.distancesq(z.Pos, pos);
                if (d2 < nearD2 || (d2 == nearD2 && z.EmgId < nearestId))
                {
                    nearD2 = d2;
                    nearest = i;
                    nearestId = z.EmgId;
                }
                if (checkOverlap)
                {
                    double sumR = (double)z.Radius + radius;
                    if (d2 < sumR * sumR)
                    {
                        double ratio = OverlapRatioDist(math.sqrt(d2), z.Radius, radius);
                        if (ratio >= m.MergeOverlap && (ratio > bestRatio || (ratio == bestRatio && z.EmgId < bestOverlapId)))
                        {
                            bestRatio = ratio;
                            bestOverlap = i;
                            bestOverlapId = z.EmgId;
                        }
                    }
                }
            }
            int nearSoft = nearest >= 0 && nearD2 <= (double)soft * soft ? nearest : -1;
            bool keepNew = m.Solid != 0 && persistOn; // EMG2-PERSIST-01：长期留存固态不合并（FG19B §8.2），超软上限 / 总额由 EmgPersistCap 崩解为碎屑
            if (!inReserve)
            {
                // 1. 与重叠的同种合并（份量相加、面积守恒）
                if (bestOverlap >= 0 && EmgMergeInto(ref d, bestOverlap, incoming, false))
                {
                    return bestOverlap;
                }
                // 2. 软上限（FG19B §8.1）：就近并入 6 米内同种（不受重叠阈值限制）→ 同种最早提前到期
                if (m.Quota > 0 && sameCount >= m.Quota && !keepNew)
                {
                    if (nearSoft >= 0 && EmgMergeInto(ref d, nearSoft, incoming, true))
                    {
                        es = d.EmgS[0];
                        es.PatchSoftMerged++;
                        d.EmgS[0] = es;
                        return nearSoft;
                    }
                    if (oldestSame < 0)
                    {
                        return DropPatch(ref d);
                    }
                    KillPatch(ref d, oldestSame);
                    es = d.EmgS[0];
                    es.PatchSoftExpired++;
                    d.EmgS[0] = es;
                    combat--;
                    if (oldestLayer == oldestSame)
                    {
                        oldestLayer = -1;
                    }
                    free = free < 0 || oldestSame < free ? oldestSame : free;
                }
                // 3. 总上限（FGR-EMG-082）：并入最近同物质 → 同层最早提前到期（世界源不参与）
                if (combat >= PatchCapOf(ref d) - PatchReserveOf(ref d))
                {
                    if (!keepNew && nearest >= 0 && PatchAlive(d.Patches[nearest]) && EmgMergeInto(ref d, nearest, incoming, true))
                    {
                        es = d.EmgS[0];
                        es.PatchCapMerged++;
                        d.EmgS[0] = es;
                        return nearest;
                    }
                    if (oldestLayer < 0 || !PatchAlive(d.Patches[oldestLayer]))
                    {
                        oldestLayer = OldestOfLayer(ref d, m.Layer);
                    }
                    if (oldestLayer < 0)
                    {
                        return DropPatch(ref d);
                    }
                    KillPatch(ref d, oldestLayer);
                    es = d.EmgS[0];
                    es.PatchCapExpired++;
                    d.EmgS[0] = es;
                    free = free < 0 || oldestLayer < free ? oldestLayer : free;
                }
            }
            else if (worldN >= PatchReserveOf(ref d))
            {
                return DropPatch(ref d); // 世界源保留额满（48 摊液洼 + 8 首领灌注 + 余量，正常到不了）
            }
            es = d.EmgS[0];
            incoming.EmgId = es.NextPatchId++;
            float tick = PatchTickOf(ref d);
            incoming.TickInterval = tick;
            incoming.NextTick = now + tick;
            es.PatchesBorn++;
            es.PatchSpawnedStep++;
            es.PatchLive++;
            es.HashDirty |= 2;
            d.EmgS[0] = es;
            int at;
            if (free >= 0 && free < d.Patches.Length)
            {
                d.Patches[free] = incoming;
                at = free;
            }
            else
            {
                at = d.Patches.Length;
                d.Patches.Add(incoming);
            }
            if (m.Solid == EmgMatterConst.SolidBlock)
            {
                EmgBlockPushOut(ref d, at); // EMG2-PERSIST-01：直接生成的阻路斑块同样把圈内单位推到边缘（ADR ⑯）
            }
            if (keepNew)
            {
                EmgPersistCap(ref d, at);
            }
            return at;
        }

        private static int DropPatch(ref CombatData d)
        {
            EmgScalars es = d.EmgS[0];
            es.PatchDropped++;
            d.EmgS[0] = es;
            return -1;
        }

        private static bool Older(in CombatZone a, in CombatZone b) => a.Born < b.Born || (a.Born == b.Born && a.EmgId < b.EmgId);

        private static int OldestOfLayer(ref CombatData d, byte layer)
        {
            int best = -1;
            for (int i = 0; i < d.Patches.Length; i++)
            {
                CombatZone z = d.Patches[i];
                if (PatchAlive(z) && !PatchInReserve(z) && !PatchKept(ref d, z) && z.Layer == layer && (best < 0 || Older(z, d.Patches[best]))) // EMGR-MAT-01：迁入斑块同样可让位
                {
                    best = i;
                }
            }
            return best;
        }

        /// <summary>斑块外接空间哈希格是否超出旧外接格（未超出时旧格登记仍完整覆盖新圆，所有斑块查询均直读 live d.Patches[j] 几何，免全表重建哈希）。</summary>
        internal static bool EmgHashBoundsExpanded(double2 oldPos, float oldR, double2 newPos, float newR) =>
            EmgHash.CellOf(newPos.x - newR) < EmgHash.CellOf(oldPos.x - oldR)
            || EmgHash.CellOf(newPos.x + newR) > EmgHash.CellOf(oldPos.x + oldR)
            || EmgHash.CellOf(newPos.y - newR) < EmgHash.CellOf(oldPos.y - oldR)
            || EmgHash.CellOf(newPos.y + newR) > EmgHash.CellOf(oldPos.y + oldR);

        /// <summary>斑块消失（到期 / 被合并 / 被挤掉）：记墓碑，槽位留给下一块（下标稳定）。</summary>
        private static void KillPatch(ref CombatData d, int i)
        {
            CombatZone z = d.Patches[i];
            if (!PatchAlive(z))
            {
                return;
            }
            bool needHash = PatchBlocks(ref d, z) || IsAbsorber(z);
            z.Matter = 0;
            d.Patches[i] = z;
            EmgScalars es = d.EmgS[0];
            es.PatchLive = math.max(0, es.PatchLive - 1);
            es.MatterFlushPending = es.PatchLive == 0 ? (byte)1 : es.MatterFlushPending; // DEBT-EMGRFIELD01-01：清空最后一块（不论在不在节拍里）下一次斑块步补 leave
            // 仅当死亡斑块影响阻路/挡弹计数或斑块清空时立即重建哈希；普通斑块墓碑由所有查询按 Matter!=0 跳过，下次新分配槽位时再统一重建
            if (needHash || es.PatchLive == 0)
            {
                es.HashDirty |= 2;
            }
            d.EmgS[0] = es;
        }

        /// <summary>
        /// 把 <paramref name="b"/> 并入第 <paramref name="into"/> 块（FGR-EMG-082）：份量相加、面积守恒求新半径（超过单块半径上限就不合并，返回 false）、
        /// 中心 / 温度 / 电荷 / 浓度按份量加权（强制并入且两块相距超过半径和 + 软合并半径时中心不动）；Owner、归属与因果链取份量大者，链深取大，因果链记一条“合并”（不加链深，FGR-EMG-061）。
        /// <paramref name="force"/> = 软 / 总上限的就近并入（不受重叠阈值限制，但仍受半径上限）。
        /// </summary>
        private static bool EmgMergeInto(ref CombatData d, int into, in CombatZone b, bool force)
        {
            CombatZone a = d.Patches[into];
            double2 oldPos = a.Pos;
            float oldR = a.Radius;
            float maxR = PatchMaxRadiusOf(ref d);
            float r = math.sqrt(a.Radius * a.Radius + b.Radius * b.Radius);
            if (r > maxR + 1e-4f)
            {
                if (!force)
                {
                    return false;
                }
                r = maxR; // 就近并入时半径封顶（份量照加；FG19B §8.1“仍然不行”才让最早的到期，这里优先保住新排放）
            }
            float total = a.Amount + b.Amount;
            float wa = total > 0f ? a.Amount / total : 0.5f, wb = 1f - wa;
            bool bWins = b.Amount > a.Amount;
            int otherChain = bWins ? a.EmgChain : b.EmgChain;
            // 总上限的就近并入不限距离：两块离得远时只加份量、中心不动（复审 P2：按份量加权会让已有斑块瞬移到两边都没排放过的中点）
            if (!force || math.distance(a.Pos, b.Pos) <= a.Radius + b.Radius + PatchSoftMergeOf(ref d))
            {
                a.Pos = a.Pos * wa + b.Pos * wb;
            }
            a.Temp = a.Temp * wa + b.Temp * wb;
            a.Charge = a.Charge * wa + b.Charge * wb;
            a.Conc = a.Conc * wa + b.Conc * wb;
            a.Amount = total;
            a.Radius = r;
            a.R0 = math.max(a.R0, r);
            a.Until = math.max(a.Until, b.Until);
            a.EmgDepth = (byte)math.max((int)a.EmgDepth, (int)b.EmgDepth);
            if (bWins)
            {
                a.Owner = b.Owner;
                a.Owners = b.Owners;
                a.RuleKey = b.RuleKey;
                a.EmgChain = b.EmgChain;
                a.Phase = b.Phase;
            }
            d.Patches[into] = a;
            if (EmgHashBoundsExpanded(oldPos, oldR, a.Pos, a.Radius))
            {
                EmgScalars es = d.EmgS[0];
                es.HashDirty |= 2;
                d.EmgS[0] = es;
            }
            // EMG1-CHAIN-01 / ADR ⑨：合并记一条（Key = 斑块 Id，Other = 被并入那条链，Aux = 物质码）
            EmgChainLog(ref d, EmgChainNode.Merge, a.EmgChain, a.EmgDepth, a.EmgId, a.Owner > 0 ? a.Owner : 0, a.Pos, otherChain, a.Matter);
            return true;
        }

        /// <summary>两圆重叠面积 ÷ 较小圆面积（0～1）。</summary>
        internal static double OverlapRatio(double2 pa, float ra, double2 pb, float rb) => OverlapRatioDist(math.distance(pa, pb), ra, rb);

        /// <summary>已知圆心距 <paramref name="dd"/> 时求两圆重叠面积 ÷ 较小圆面积（0～1），避免热循环重复开方。</summary>
        internal static double OverlapRatioDist(double dd, float ra, float rb)
        {
            double r1 = ra, r2 = rb;
            if (r1 <= 0 || r2 <= 0 || dd >= r1 + r2)
            {
                return 0;
            }
            double small = math.min(r1, r2);
            if (dd <= math.abs(r1 - r2))
            {
                return 1;
            }
            double a1 = r1 * r1 * math.acos(math.clamp((dd * dd + r1 * r1 - r2 * r2) / (2 * dd * r1), -1, 1));
            double a2 = r2 * r2 * math.acos(math.clamp((dd * dd + r2 * r2 - r1 * r1) / (2 * dd * r2), -1, 1));
            double a3 = 0.5 * math.sqrt(math.max(0, (-dd + r1 + r2) * (dd + r1 - r2) * (dd - r1 + r2) * (dd + r1 + r2)));
            return math.saturate((a1 + a2 - a3) / (math.PI * small * small));
        }

        // ─────────────────────────────── 节拍 ───────────────────────────────

        private struct PatchDue : IComparable<PatchDue>
        {
            public double T;
            public int Id;
            public int Index;

            public int CompareTo(PatchDue o) => T < o.T ? -1 : T > o.T ? 1 : Id.CompareTo(o.Id);
        }

        /// <summary>5c. 斑块节拍 + 单位接触（StepReadings / StepWrecks 之后、总线之前：本步的 evt.enter / evt.leave 本步处理）。没有斑块时 O(1)。</summary>
        internal static void StepMatter(ref CombatData d, float dt)
        {
            // EMG2-MAT-02：酸沼是虚拟世界源（不占斑块槽），有酸沼时同样要走接触（evt.enter / leave 与 PrevMatterMask）
            bool marsh = d.AcidShapes.Length > 0 && EmgPatchesOn(ref d);
            if (d.Config.EmgPersist != 0 && d.EmgS[0].HashDirty != 0)
            {
                EmgHashEnsure(ref d); // EMG2-PERSIST-01：长期留存地点每步把 BlockSig 算准（最后一块阻路斑块消失那一步也算），热更层据此同步寻路镜像
            }
            StepConduct(ref d, dt); // EMG2-RULE-01：传导节拍（每 15 步一次，按步序号对齐；没有斑块也要衰减 / 传单位身上的电荷与磁化）
            if (d.EmgS[0].PatchLive <= 0 && !marsh && d.EmgS[0].MatterFlushPending == 0)
            {
                return;
            }
            if (d.EmgS[0].PatchLive > 0)
            {
                StepPatchTicks(ref d);
            }
            if (d.EmgS[0].PatchLive > 0 || marsh)
            {
                StepPatchContact(ref d, dt);
            }
            else
            {
                FlushMatterLeave(ref d);
            }
            if (d.Drones.Length > 0)
            {
                StepDroneMatter(ref d, marsh); // EMGR-FIELD-01（FGR-EMG-060 第 14、15 行，无人机按单位算）：无人机机身进 / 离气体层斑块（哨戒桩含地面层与酸沼）
            }
            if (d.EmgS[0].MatterFlushPending != 0)
            {
                EmgScalars fs = d.EmgS[0];
                fs.MatterFlushPending = 0; // 本步已走过接触或 FlushMatterLeave（单位 / 无人机掩码都已与斑块层对齐）
                d.EmgS[0] = fs;
            }
        }

        /// <summary>
        /// EMGR-FIELD-01：无人机机身（游走无人机离地，只碰气体层斑块，FG19B §1.4 第 1 条；插地的哨戒桩地面层也碰）每步按所在点算物质位，与上一步做差发 evt.enter / evt.leave（Code = 物质码，进场 Other = 斑块 Id、位置 = 斑块中心）；
        /// 写回只改物质位，场位由 StepFields 管。最后一块斑块消失的那一步掩码为 0，当场补发 leave。O(无人机)，只在有斑块（或刚清空）或有酸沼时；无人机不吃斑块的接触效果（沾染 / 伤害只对单位，FGR-EMG-083）。
        /// 酸沼是虚拟世界源、不算进 PatchLive：有酸沼时照查（与单位侧 StepPatchContact 同口径），否则插在酸沼里的哨戒桩会随别处斑块的有无反复进出（EMGR-FIELD-01 修复轮 1）。
        /// </summary>
        private static void StepDroneMatter(ref CombatData d, bool marsh)
        {
            bool live = d.EmgS[0].PatchLive > 0 || marsh;
            bool listens = EmgSiteListens(ref d, EmgEventKind.Enter) || EmgSiteListens(ref d, EmgEventKind.Leave);
            if (!listens)
            {
                // 无人监听进/离事件时只需同步物质位掩码，走零分配、零开方、零排序快路径（逐位等价）
                for (int i = 0; i < d.Drones.Length; i++)
                {
                    ref CombatDrone dr = ref d.Drones.ElementAt(i);
                    uint prev = dr.PrevMatterMask & EmgFieldConst.MatterBits;
                    uint mask = live ? PatchMaskAt(ref d, dr.Pos, dr.Anchored == 0) : 0u;
                    if (mask != prev)
                    {
                        dr.PrevMatterMask = (dr.PrevMatterMask & EmgFieldConst.FieldBits) | mask;
                    }
                }
                return;
            }
            var hits = new NativeList<int2>(EmgMatterConst.ContactPerUnit + 1, Allocator.Temp);
            for (int i = 0; i < d.Drones.Length; i++)
            {
                CombatDrone dr = d.Drones[i];
                uint prev = dr.PrevMatterMask & EmgFieldConst.MatterBits;
                hits.Clear();
                uint mask = live ? PatchesAt(ref d, dr.Pos, dr.Anchored == 0, ref hits, EmgMatterConst.ContactPerUnit, legacyInHits: false) : 0u; // 哨戒桩插地：地面层也算
                if (mask == prev)
                {
                    continue;
                }
                dr.PrevMatterMask = (dr.PrevMatterMask & EmgFieldConst.FieldBits) | mask;
                d.Drones[i] = dr;
                uint entered = mask & ~prev, left = prev & ~mask;
                while (entered != 0u)
                {
                    int b = math.tzcnt(entered);
                    entered &= entered - 1u;
                    int p = HitOfMatter(ref d, hits, b);
                    p = p >= 0 ? p : FirstPatchOfMatterAt(ref d, dr.Pos, b);
                    EmgEntityEdge(ref d, -1, i, EmgEventKind.Enter, p >= 0 ? d.Patches[p].EmgId : 0, EmgEntKind.Patch, (ushort)b, p >= 0 ? d.Patches[p].Pos : dr.Pos);
                }
                while (left != 0u)
                {
                    int b = math.tzcnt(left);
                    left &= left - 1u;
                    EmgEntityEdge(ref d, -1, i, EmgEventKind.Leave, 0, EmgEntKind.Patch, (ushort)b, dr.Pos);
                }
            }
            hits.Dispose();
        }

        /// <summary>点 <paramref name="p"/> 所在的活斑块物质位掩码（与 <see cref="PatchesAt"/> 返回值逐位相同，不含排序与开方）。</summary>
        private static uint PatchMaskAt(ref CombatData d, double2 p, bool airborne)
        {
            uint mask = !airborne && d.AcidShapes.Length > 0 && InAcid(ref d, p) ? 1u << EmgMatterConst.Acid : 0u;
            int pcx = EmgHash.CellOf(p.x), pcy = EmgHash.CellOf(p.y);
            for (int node = d.EmgHash.PatchHead[EmgHash.PatchSlot(pcx, pcy)] - 1; node >= 0;)
            {
                int4 cell = d.EmgHash.PatchNodes[node];
                node = cell.w;
                int j = cell.z;
                if (cell.x != pcx || cell.y != pcy || j >= d.Patches.Length)
                {
                    continue;
                }
                ref CombatZone z = ref d.Patches.ElementAt(j);
                if (!PatchAlive(z) || (airborne && z.Layer == EmgMatterConst.LayerGround))
                {
                    continue;
                }
                if (math.distancesq(z.Pos, p) <= (double)z.Radius * z.Radius)
                {
                    mask |= 1u << z.Matter;
                }
            }
            return mask;
        }

        /// <summary>最后一块斑块消失的那一步：还记着物质掩码的单位当场发 evt.leave 并清掩码（之后没有斑块就不再走接触，O(1)）。一次 O(单位)，只在斑块层清空时。</summary>
        private static void FlushMatterLeave(ref CombatData d)
        {
            var none = new NativeList<int2>(1, Allocator.Temp);
            for (int u = 0; u < d.Count; u++)
            {
                EmgUnitState st = d.EmgUnit[u];
                uint prev = st.PrevMatterMask & EmgFieldConst.MatterBits;
                if (prev == 0u)
                {
                    continue;
                }
                st.PrevMatterMask &= EmgFieldConst.FieldBits; // EMGR-FIELD-01：只清物质位，场位保留
                d.EmgUnit[u] = st;
                if (d.IsAlive(u))
                {
                    EmgMatterEdges(ref d, u, 0u, prev, none);
                }
            }
            none.Dispose();
        }

        private static void StepPatchTicks(ref CombatData d)
        {
            double now = d.Scalars[0].Time;
            var due = new NativeList<PatchDue>(64, Allocator.Temp);
            uint liveMask = 0u;
            for (int i = 0; i < d.Patches.Length; i++)
            {
                ref CombatZone z = ref d.Patches.ElementAt(i); // EMG2-E2E-01 修复轮 3（FGR-EMG-200）：每步全表扫只读引用，不整块拷斑块结构
                if (!PatchAlive(z))
                {
                    continue;
                }
                liveMask |= 1u << z.Matter;
                if (!IsLegacy(z) && z.NextTick <= now + 1e-9)
                {
                    due.Add(new PatchDue { T = z.NextTick, Id = z.EmgId, Index = i });
                }
            }
            if (due.Length == 0)
            {
                due.Dispose();
                return;
            }
            if (due.Length > 1)
            {
                due.Sort();
            }
            int n = math.min(due.Length, PatchPerStepOf(ref d));
            for (int k = 0; k < n; k++)
            {
                int i = due[k].Index;
                CombatZone z = d.Patches[i];
                if (!PatchAlive(z) || z.EmgId != due[k].Id)
                {
                    continue; // 本步被合并 / 挤掉
                }
                float elapsed = (float)math.clamp(now - (z.NextTick - z.TickInterval), 0.0, 4.0 * math.max(z.TickInterval, 0.01f));
                TickPatch(ref d, i, elapsed, now, ref liveMask);
                z = d.Patches[i];
                if (PatchAlive(z))
                {
                    z.NextTick += z.TickInterval;
                    if (z.NextTick <= now)
                    {
                        z.NextTick = now + z.TickInterval;
                    }
                    d.Patches[i] = z;
                }
            }
            due.Dispose();
        }

        /// <summary>这种物质“温度低于阈值就转化”的那条规则（E11）。</summary>
        private static bool EmgCoolRule(ref CombatData d, byte matter, out EmgRule rule)
        {
            int2 ix = d.EmgRuleIdx[matter];
            for (int k = ix.x; k < ix.x + ix.y; k++)
            {
                rule = d.EmgRules[d.EmgRuleOrder[k]];
                if (rule.Cond == EmgRuleConst.CondTempLt && rule.Op == EmgRuleConst.OpConvert)
                {
                    return true;
                }
            }
            rule = default;
            return false;
        }

        private static void TickPatch(ref CombatData d, int i, float elapsed, double now, ref uint liveMask)
        {
            CombatZone z = d.Patches[i];
            EmgMatter m = MatterOf(ref d, z.Matter);
            if (PatchWorld(z))
            {
                return; // 常驻世界源：不衰减、不合并（由来源控制）
            }
            double life = math.max(1e-3, z.Until - z.Born);
            double left = z.Until - now;
            bool expire = left <= 0 && !PatchKept(ref d, z); // EMG2-PERSIST-01：长期留存固态不按寿命到期（融化 / 打碎 / 清除照常）
            // EMG2-E2E-01：冷却型物质寿命到 = 凉透（FG19B §1.2“熔融金属 10 秒，冷却成冷渣”）：被反复加热、到期时还高于凝固线也按 E11 凝成冷渣，不凭空消失
            if (left <= 0 && m.Decay == EmgMatterConst.DecayCool && EmgRulesOn(ref d) && EmgCoolRule(ref d, z.Matter, out EmgRule cool))
            {
                z.Temp = math.min(z.Temp, cool.C1);
                d.Patches[i] = z;
                EmgScalars ces = d.EmgS[0];
                ces.PatchesExpired++;
                d.EmgS[0] = ces;
                EmgApplyRule(ref d, cool, i, -1, now);
                liveMask = uint.MaxValue;
                return;
            }
            float oldR = z.Radius;
            if (z.Growth > 0f && !IsLegacy(z))
            {
                // EMG2-RECL-01（蔓延）：液体斑块按节拍向四周扩到目标半径 R0（份量不变），到了就停
                z.Radius = math.min(z.R0, z.Radius + z.Growth * elapsed);
                if (z.Radius >= z.R0 - 1e-4f)
                {
                    z.Growth = 0f;
                }
            }
            switch (m.Decay)
            {
                case EmgMatterConst.DecayDilute:
                    z.Radius = math.min(PatchMaxRadiusOf(ref d), z.Radius + m.Spread * elapsed);
                    z.Conc = z.Radius > 0f ? math.min(z.Conc, (z.R0 / z.Radius) * (z.R0 / z.Radius)) : 0f;
                    expire |= z.Conc < GasMinConcOf(ref d);
                    break;
                case EmgMatterConst.DecayKeep:
                case EmgMatterConst.DecayCool:
                    break;
                default:
                    // 蒸干 / 燃尽 / 吸热 / 冷却：存续最后 25% 半径线性缩到 0（“快干了”可读，FG19B §8.2）
                    float f = (float)(left / (0.25 * life));
                    if (f < 1f)
                    {
                        if (z.Growth > 0f)
                        {
                            z.R0 = z.Radius; // 蔓延扩到一半就开始干缩：停扩，从当前半径开始缩（R0 还是目标半径的话这一拍半径会跳大）
                            z.Growth = 0f;
                        }
                        z.Radius = z.R0 * math.max(0f, f);
                    }
                    break;
            }
            if (m.Decay == EmgMatterConst.DecayBurn && m.Emit != 0 && m.EmitEvery > 0f)
            {
                z.BurnSeconds += elapsed;
                if (z.BurnSeconds >= m.EmitEvery)
                {
                    z.BurnSeconds -= m.EmitEvery;
                    d.Patches[i] = z;
                    // 燃烧排烟是物质自身属性（FG19B §1.2 明火“每 2 秒向气体层排 1 份烟”），原地产物：链深不加
                    EmgRequestPatch(ref d, m.Emit, z.Pos, math.max(z.Radius, 0.5f), 1f, 0f, z.Owner, z.EmgChain, z.EmgDepth);
                    liveMask |= 1u << m.Emit;
                    z = d.Patches[i];
                }
            }
            if (m.Solid == EmgMatterConst.SolidBlock && z.Kinetic >= z.Hp)
            {
                z.Hp = 0f; // EMG2-REACT-01（FG19B §1.4 第 7 条、§2.5“动能（E 通用）”）：阻路固态没有专属 E 行，累计动能到耐久即碎，无产物
            }
            if (m.Solid != 0 && z.Hp <= 0f)
            {
                expire = true;
            }
            if (expire || z.Radius <= 0.05f || z.Amount <= 0.01f)
            {
                d.Patches[i] = z;
                if (!(m.Solid != 0 && z.Hp <= 0f))
                {
                    EmgExpireRules(ref d, i); // EMG2-RULE-01：event_matter（evt.expire × 本物质：V01 凝结、V02 冰化）在生产点内联求值
                    liveMask = uint.MaxValue;
                }
                KillPatch(ref d, i);
                EmgScalars es = d.EmgS[0];
                es.PatchesExpired++;
                d.EmgS[0] = es;
                return;
            }
            if (EmgHash.CellOf(z.Pos.x - z.Radius) < EmgHash.CellOf(z.Pos.x - oldR) || EmgHash.CellOf(z.Pos.x + z.Radius) > EmgHash.CellOf(z.Pos.x + oldR)
                || EmgHash.CellOf(z.Pos.y - z.Radius) < EmgHash.CellOf(z.Pos.y - oldR) || EmgHash.CellOf(z.Pos.y + z.Radius) > EmgHash.CellOf(z.Pos.y + oldR))
            {
                EmgScalars es = d.EmgS[0];
                es.HashDirty |= 2; // 外接格变大才重建（缩小时旧登记仍覆盖，查询按真实几何判）
                d.EmgS[0] = es;
            }
            d.Patches[i] = z;
            if (m.StructDps > 0f)
            {
                // EMG2-MAT-02（ADR ⑤ / DEBT-EMG2MAT01-02）：建筑 / 传送带 / 管线吃斑块——按斑块聚合进设施受击脏列表（热更层按格结算，不遍历斑块）；明火另标燃烧（烧产线）
                AddStructHit(ref d, z.EmgId, z.Pos, z.Radius, m.StructDps * elapsed, z.Matter, z.Matter == EmgMatterConst.Fire ? EmgMatterConst.HitFire : (byte)0, EmgOwnSideOwner(ref d, z.Owners));
            }
            if (EmgPatchRules(ref d, i, now, ref liveMask))
            {
                return; // EMG2-RULE-01：本块被规则转化 / 消失（同一宿主一个节拍只结算一条），本拍不再合并
            }
            EmgTickNeighbors(ref d, i, m);
        }

        /// <summary>邻接（空间哈希，最多 emg.patch.max_neighbors 块最近的）：同物质同层重叠比 ≥ 阈值的并进来；液氮与温度 &gt; 0 度的斑块重叠时每节拍份量 −5%。</summary>
        private static void EmgTickNeighbors(ref CombatData d, int i, in EmgMatter m)
        {
            bool absorb = m.Decay == EmgMatterConst.DecayAbsorb;
            if (m.MergeOverlap <= 0f && !absorb)
            {
                return;
            }
            CombatZone z = d.Patches[i];
            if (!absorb && PatchInReserve(z))
            {
                return;
            }
            EmgHashEnsure(ref d);
            int cap = PatchNeighborsOf(ref d);
            var near = new NativeList<int2>(cap + 1, Allocator.Temp); // (下标, 距离 × 1000)
            int x0 = EmgHash.CellOf(z.Pos.x - z.Radius), x1 = EmgHash.CellOf(z.Pos.x + z.Radius);
            int y0 = EmgHash.CellOf(z.Pos.y - z.Radius), y1 = EmgHash.CellOf(z.Pos.y + z.Radius);
            for (int cy = y0; cy <= y1; cy++)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    // FG-EMG-3 性能回收：斑块专用格链 + 只读引用（与 Cells 同一组登记；InsertNearest 按 (距离, Id) 排序截断，与遍历顺序无关）
                    for (int node = d.EmgHash.PatchHead[EmgHash.PatchSlot(cx, cy)] - 1; node >= 0;)
                    {
                        int4 cell = d.EmgHash.PatchNodes[node];
                        node = cell.w;
                        int j = cell.z;
                        if (cell.x != cx || cell.y != cy || j == i || j >= d.Patches.Length || ContainsX(near, j))
                        {
                            continue;
                        }
                        ref CombatZone o = ref d.Patches.ElementAt(j);
                        if (!PatchAlive(o) || o.Layer != z.Layer || IsLegacy(o))
                        {
                            continue; // EMG2-MAT-02：迁入斑块不合并、不被吸收（按区域载荷与时长结算）
                        }
                        double sumR = (double)o.Radius + z.Radius;
                        double d2 = math.distancesq(o.Pos, z.Pos);
                        if (d2 >= sumR * sumR)
                        {
                            continue;
                        }
                        double dist = math.sqrt(d2);
                        InsertNearest(ref d, ref near, new int2(j, (int)math.min(dist * 1000.0, int.MaxValue)), cap);
                    }
                }
            }
            for (int k = 0; k < near.Length; k++)
            {
                int j = near[k].x;
                CombatZone o = d.Patches[j];
                z = d.Patches[i];
                if (!PatchAlive(o) || !PatchAlive(z))
                {
                    continue;
                }
                if (absorb && o.Temp > 0f)
                {
                    z.Amount *= 0.95f;
                    d.Patches[i] = z;
                }
                if (o.Matter == z.Matter && !PatchInReserve(o) && !PatchInReserve(z) && m.MergeOverlap > 0f && OverlapRatio(z.Pos, z.Radius, o.Pos, o.Radius) >= m.MergeOverlap
                    && EmgMergeInto(ref d, i, o, false))
                {
                    KillPatch(ref d, j);
                    EmgScalars es = d.EmgS[0];
                    es.PatchesMerged++;
                    d.EmgS[0] = es;
                }
            }
            near.Dispose();
        }

        private static bool ContainsX(NativeList<int2> list, int x)
        {
            for (int k = 0; k < list.Length; k++)
            {
                if (list[k].x == x)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 按 (距离, 斑块 Id) 升序插入并截到 <paramref name="cap"/> 个（确定性：与哈希遍历顺序无关）。同距离按 Id 而不按下标：
        /// 快照只写活斑块（读档后墓碑被压实、下标变了），按下标断平局会让读档续跑与连续跑选中不同的斑块（FGT-EMG-042）。
        /// </summary>
        private static void InsertNearest(ref CombatData d, ref NativeList<int2> list, int2 v, int cap)
        {
            int pos = list.Length;
            while (pos > 0 && (list[pos - 1].y > v.y || (list[pos - 1].y == v.y && d.Patches[list[pos - 1].x].EmgId > d.Patches[v.x].EmgId)))
            {
                pos--;
            }
            if (pos >= cap)
            {
                return;
            }
            list.Add(v);
            for (int k = list.Length - 1; k > pos; k--)
            {
                list[k] = list[k - 1];
            }
            list[pos] = v;
            if (list.Length > cap)
            {
                list.ResizeUninitialized(cap);
            }
        }

        // ─────────────────────────────── 单位接触 ───────────────────────────────

        /// <summary>
        /// 单位按槽位分桶（桶数 = 节拍 ÷ 步长，0.25 秒 ≈ 15 桶），每步只处理一桶；倍速只改每帧步数、不改步长，所以 0.5x～3x 结果一致（FGR-EMG-213）。
        /// 己方结构单位（家园建筑等，血量在热更层）不在这里结算——按 ADR ⑤ 聚合进受击脏列表（EMG2-MAT-02）；炮塔与敌方 / 中立结构单位直接结算（EMGR-MAT-01）。
        /// </summary>
        private static void StepPatchContact(ref CombatData d, float dt)
        {
            float tick = PatchTickOf(ref d);
            int buckets = math.max(1, (int)math.round(tick / math.max(dt, 1e-4f)));
            int bucket = (int)(d.Scalars[0].Steps % buckets);
            float elapsed = buckets * dt;
            EmgHashEnsure(ref d);
            var hits = new NativeList<int2>(EmgMatterConst.ContactPerUnit + 1, Allocator.Temp);
            for (int u = bucket; u < d.Count; u += buckets)
            {
                // EMGR-MAT-01（FG-GAP-217，FGR-EMG-083 单位含敌人）：只跳过己方结构单位（家园建筑由 PipeLeakService 按设施受击结算，不扣两遍）；
                // 敌方 / 中立结构单位照常接触，外部血量的首领 / 核心经 DamageFrom → 伤害请求走同一条外部血量路径
                if (!d.IsAlive(u) || (d.Kind[u] == (byte)CombatUnitKind.Structure && d.Faction[u] == (byte)CombatFaction.Player))
                {
                    continue;
                }
                hits.Clear();
                bool air = ChsAirborne(ref d, u); // EMG3-CHS-01：离地（悬浮 / 云端空中）不吃地面层
                // FG-GAP-238：敌方 / 中立结构单位（冷却塔、巢穴、首领核心）按占地半径接触——明火烧到塔身就算，不必盖住塔心（ADR-REG-002 §2.1“燃迹真明火打空即毁”）
                double reach = d.Kind[u] == (byte)CombatUnitKind.Structure ? d.Radius[u] : 0.0;
                uint mask = PatchesAt(ref d, d.Pos[u], air, ref hits, EmgMatterConst.ContactPerUnit, legacyInHits: false, reach: reach);
                EmgUnitState st = d.EmgUnit[u];
                uint prev = st.PrevMatterMask & EmgFieldConst.MatterBits;
                if (mask != prev)
                {
                    st.PrevMatterMask = (st.PrevMatterMask & EmgFieldConst.FieldBits) | mask; // EMGR-FIELD-01：只改物质位，场位由 StepFields 管
                    d.EmgUnit[u] = st;
                    EmgMatterEdges(ref d, u, mask, prev, hits);
                }
                for (int k = 0; k < hits.Length && d.IsAlive(u); k++)
                {
                    if (hits[k].x >= 0 && !IsLegacy(d.Patches[hits[k].x]))
                    {
                        EmgPatchTouch(ref d, u, hits[k].x, elapsed); // 迁入斑块的接触由区域节拍结算（不双算）
                    }
                }
            }
            hits.Dispose();
        }

        /// <summary>evt.enter / evt.leave（单位宿主；Code = 物质码，Other = 进入的斑块 Id，位置 = 斑块中心 / 单位处）。只有本单位程序读这两个事件码时才入队（按需发，FGR-EMG-062）。</summary>
        private static void EmgMatterEdges(ref CombatData d, int u, uint mask, uint prev, NativeList<int2> hits)
        {
            uint entered = mask & ~prev, left = prev & ~mask;
            if (entered != 0u)
            {
                EmgScalars es = d.EmgS[0];
                es.MatterEnters++;
                d.EmgS[0] = es;
            }
            while (entered != 0u)
            {
                int b = math.tzcnt(entered);
                entered &= entered - 1u;
                int p = HitOfMatter(ref d, hits, b);
                if (p < 0)
                {
                    p = FirstPatchOfMatterAt(ref d, d.Pos[u], b); // 只有迁入斑块带来的物质（不在接触名额里）：按点再查一次（只在进入的那一步）
                }
                EmgUnitEvent(ref d, EmgEventKind.Enter, u, p >= 0 ? d.Patches[p].EmgId : 0, 0f, 0f, (ushort)b, p >= 0 ? d.Patches[p].Pos : d.Pos[u], EmgEntKind.Patch);
            }
            while (left != 0u)
            {
                int b = math.tzcnt(left);
                left &= left - 1u;
                EmgUnitEvent(ref d, EmgEventKind.Leave, u, 0, 0f, 0f, (ushort)b, d.Pos[u], EmgEntKind.Patch);
            }
        }

        private static int HitOfMatter(ref CombatData d, NativeList<int2> hits, int matter)
        {
            for (int k = 0; k < hits.Length; k++)
            {
                if (d.Patches[hits[k].x].Matter == matter)
                {
                    return hits[k].x;
                }
            }
            return -1;
        }

        /// <summary>
        /// 点 <paramref name="p"/> 所在的活斑块（最多 <paramref name="cap"/> 块最近的，按 (距离, 下标) 升序写进 <paramref name="hits"/>）；返回物质掩码（位 = 物质码）。
        /// <paramref name="airborne"/> = 离地实体：地面层斑块不算（FG19B §1.4 第 1 条）。O(本格登记数)。
        /// </summary>
        internal static uint PatchesAt(ref CombatData d, double2 p, bool airborne, ref NativeList<int2> hits, int cap, bool legacyInHits = true, double reach = 0.0)
        {
            // EMG2-MAT-02（ADR ⑤ / ⑭ #13；FG19B §1.4 第 11 条）：酸沼 = 常驻 mat.acid 虚拟世界源——不实体化为斑块、不进 EmgHash、不占槽，按点是否在危害区查询；
            // 只并进物质掩码（evt.enter / leave、PrevMatterMask、规则引擎读），接触伤害仍是 StepAcidMarsh（不另挂沾染，不双算）；离地实体不吃（地面层）。
            uint mask = !airborne && d.AcidShapes.Length > 0 && InAcid(ref d, p) ? 1u << EmgMatterConst.Acid : 0u;
            // FG-EMG-3 性能回收：走斑块专用格链（与 Cells 里的斑块登记同一组，EmgHashAdd），只读引用；结果按 (距离, Id) 插入、掩码按位或，与遍历顺序无关
            // FG-GAP-238（ADR-REG-002 §2.1）：reach > 0 = 有占地的结构单位，斑块圆与占地圆相交即接触，查占地覆盖的格（同一斑块登记在多格，按下标去重）
            int x0 = EmgHash.CellOf(p.x - reach), x1 = EmgHash.CellOf(p.x + reach);
            int y0 = EmgHash.CellOf(p.y - reach), y1 = EmgHash.CellOf(p.y + reach);
            for (int pcy = y0; pcy <= y1; pcy++)
            {
                for (int pcx = x0; pcx <= x1; pcx++)
                {
                    for (int node = d.EmgHash.PatchHead[EmgHash.PatchSlot(pcx, pcy)] - 1; node >= 0;)
                    {
                        int4 cell = d.EmgHash.PatchNodes[node];
                        node = cell.w;
                        int j = cell.z;
                        if (cell.x != pcx || cell.y != pcy || j >= d.Patches.Length || (reach > 0.0 && ContainsX(hits, j)))
                        {
                            continue;
                        }
                        ref CombatZone z = ref d.Patches.ElementAt(j);
                        if (!PatchAlive(z) || (airborne && z.Layer == EmgMatterConst.LayerGround))
                        {
                            continue;
                        }
                        double lim = z.Radius + reach;
                        double d2 = math.distancesq(z.Pos, p);
                        if (d2 > lim * lim)
                        {
                            continue;
                        }
                        mask |= 1u << z.Matter;
                        if (!legacyInHits && (z.PFlags & EmgMatterConst.FlagLegacy) != 0)
                        {
                            continue; // 迁入斑块只并进掩码、不占接触名额（它们的接触由区域节拍结算，占名额会挤掉真物质斑块的沾染）
                        }
                        double dist = math.sqrt(d2);
                        InsertNearest(ref d, ref hits, new int2(j, (int)math.min(dist * 1000.0, int.MaxValue)), cap);
                    }
                }
            }
            return mask;
        }

        /// <summary>单位在一块斑块里结算一个接触节拍：沾染位（保留 coatSeconds；状态效果沿用现有标签）、直接接触伤害（DamageFrom，evt.hurt Code = 斑块 4；同阵营 × friendly_scale）、直接减速。</summary>
        private static void EmgPatchTouch(ref CombatData d, int u, int p, float elapsed)
        {
            CombatZone z = d.Patches[p];
            EmgMatter m = MatterOf(ref d, z.Matter);
            int src = z.Owner > 0 ? d.SlotOf(z.Owner) : -1;
            if (m.CoatBit >= 0 && m.CoatBit < 31)
            {
                // FG11-ATTR-01 ② / ③（取代 EMG2-DISC-01 的接触节拍估算）：这一次沾染来自这块斑块——ApplyStatus 按（单位, 位）登记斑块归因，
                // 持续伤害在 StepStatus 按位扣时计交互伤害（离开后残留的秒数照算、重叠斑块只记一次），单位层反应把这块斑块的归属算进去
                d.EmgCoatIn = new EmgAttrScope { On = 1, Key = z.RuleKey, Owners = z.Owners, Friendly = z.Matter, Chain = z.EmgChain, Share = 1f };
                ApplyStatus(ref d, u, 1u << m.CoatBit, m.CoatSeconds, 0f, 0f, 0f, src);
                d.EmgCoatIn.On = 0;
            }
            if (d.IsAlive(u))
            {
                EmgPhaseSrcFromPatch(ref d, u, z); // FG11-ATTR-01 ①：脚下斑块的放出者 = 这块物质给的累积量的来源
            }
            if (z.Matter == EmgMatterConst.Molten && d.IsAlive(u))
            {
                d.EmgCoatIn = new EmgAttrScope { On = 1, Key = z.RuleKey, Owners = z.Owners, Friendly = z.Matter, Chain = z.EmgChain, Share = 1f }; // FG11-ATTR-01 ③：点火方 = 这块熔融斑块的归属
                EmgCoatReact(ref d, u, 0u, MoltenContactHeat, 0f, src); // EMG2-REACT-02（FG19B C01 / C05“进入明火 / 熔融斑块”，DEBT-EMG2REACT01-04）：沾油 / 带酸的单位踩熔融金属
                d.EmgCoatIn.On = 0;
            }
            if (m.ContactSlow > 0f && d.IsAlive(u))
            {
                ApplyStatus(ref d, u, CombatConst.StatusBitZoneSlow, elapsed + 0.05f, 0f, m.ContactSlow, 0f, src);
            }
            if (m.ContactDps > 0f && d.IsAlive(u))
            {
                float dmg = m.ContactDps * elapsed;
                if (src >= 0 && d.Faction[src] == d.Faction[u])
                {
                    dmg *= d.Config.EmgFriendlyScale > 0f ? d.Config.EmgFriendlyScale : 1f;
                }
                if (dmg > 0f)
                {
                    EmgAttrBegin(ref d, z.RuleKey, z.Owners, z.Matter, z.EmgChain); // EMG2-DISC-01：物质接触伤害 = 交互伤害（FGR-EMG-182）；己方被己方的物质伤到 → 友伤（FGR-EMG-184）
                    DamageFrom(ref d, u, dmg, src, EmgCode.SrcPatch);
                    d.EmgAttr.On = 0;
                }
            }
        }

        // ─────────────────────────────── 弹体 ───────────────────────────────

        /// <summary>
        /// 弹体本步线段 Prev → <paramref name="next"/> 穿过的斑块（FGR-EMG-083 第 3 条“弹体同样可沾染”）：挂该物质的沾染位（每发每种只记一次：位已在就不重复）；
        /// 终点所在物质与上一步做差，发 evt.enter / evt.leave（宿主 = 这发载荷，位置 = 斑块中心）。抛射弹在空中不碰地面层。O(线段覆盖格内的斑块)。
        /// </summary>
        internal static void EmgProjMatter(ref CombatData d, ref CombatProjectile pr, double2 next, bool airborne)
        {
            EmgHashEnsure(ref d);
            double2 a = pr.Prev;
            int x0 = EmgHash.CellOf(math.min(a.x, next.x)), x1 = EmgHash.CellOf(math.max(a.x, next.x));
            int y0 = EmgHash.CellOf(math.min(a.y, next.y)), y1 = EmgHash.CellOf(math.max(a.y, next.y));
            if (x0 == x1 && y0 == y1 && d.EmgHash.PatchHead[EmgHash.PatchSlot(x0, y0)] == 0 && (pr.PrevMatterMask & EmgFieldConst.MatterBits) == 0u)
            {
                return;
            }
            uint mask = 0u;
            int enterPatch = -1;
            double seg = -1.0; // 修复轮 3（FGR-EMG-200）：格里真有斑块才算线段长（多数弹体所在格没有斑块）
            for (int cy = y0; cy <= y1; cy++)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    for (int node = d.EmgHash.PatchHead[EmgHash.PatchSlot(cx, cy)] - 1; node >= 0;)
                    {
                        int4 cell = d.EmgHash.PatchNodes[node];
                        node = cell.w;
                        int j = cell.z;
                        if (cell.x != cx || cell.y != cy || j >= d.Patches.Length)
                        {
                            continue;
                        }
                        // FG-GAP-186：先用引用判断，真穿过也直接传引用（避免 160 字节结构拷贝 + 3 次重复 distancesq）
                        ref CombatZone zr = ref d.Patches.ElementAt(j);
                        if (!PatchAlive(zr) || (airborne && zr.Layer == EmgMatterConst.LayerGround))
                        {
                            continue;
                        }
                        seg = seg < 0.0 ? math.distance(a, next) + 1e-3 : seg;
                        double r2 = (double)zr.Radius * zr.Radius;
                        double reach = zr.Radius + seg;
                        double dn2 = math.distancesq(next, zr.Pos);
                        if (dn2 > reach * reach)
                        {
                            continue;
                        }
                        bool insideNext = dn2 <= r2;
                        if (!insideNext && math.distancesq(a, zr.Pos) > r2 && SegmentCircleT(a, next, zr.Pos, zr.Radius) < 0)
                        {
                            continue;
                        }
                        EmgMatter m = MatterOf(ref d, zr.Matter);
                        if (m.CoatBit >= 0 && m.CoatBit < 31)
                        {
                            pr.Coat |= 1u << m.CoatBit; // EMG2-REACT-02（DEBT-EMG2MAT02-03）：迁入斑块同样给弹体沾染（预期差异，M10-BASELINE）
                        }
                        EmgProjPatchRules(ref d, ref pr, in zr, next); // EMG2-FLD-01：失锁 / 去火 / 拖尾 / 玻化层与冰面反射
                        if (insideNext)
                        {
                            uint bit = 1u << zr.Matter;
                            if (pr.Prog >= 0 && (mask & bit) == 0u && (pr.PrevMatterMask & bit) == 0u && (enterPatch < 0 || zr.EmgId < d.Patches[enterPatch].EmgId))
                            {
                                enterPatch = j;
                            }
                            mask |= bit;
                        }
                    }
                }
            }
            uint prev = pr.PrevMatterMask & EmgFieldConst.MatterBits;
            if (mask == prev)
            {
                return;
            }
            pr.PrevMatterMask = (pr.PrevMatterMask & EmgFieldConst.FieldBits) | mask; // EMGR-FIELD-01：只改物质位，场位由 EmgProjFields 管
            if (pr.Prog < 0)
            {
                return;
            }
            uint entered = mask & ~prev, left = prev & ~mask;
            while (entered != 0u)
            {
                int b = math.tzcnt(entered);
                entered &= entered - 1u;
                int p = enterPatch >= 0 && d.Patches[enterPatch].Matter == b ? enterPatch : FirstPatchOfMatterAt(ref d, next, b);
                EmgProjEvent(ref d, ref pr, EmgEventKind.Enter, p >= 0 ? d.Patches[p].EmgId : 0, EmgEntKind.Patch, 0f, 0f, (ushort)b, p >= 0 ? d.Patches[p].Pos : next);
            }
            while (left != 0u)
            {
                int b = math.tzcnt(left);
                left &= left - 1u;
                EmgProjEvent(ref d, ref pr, EmgEventKind.Leave, 0, EmgEntKind.Patch, 0f, 0f, (ushort)b, next);
            }
        }

        private static int FirstPatchOfMatterAt(ref CombatData d, double2 p, int matter)
        {
            var hits = new NativeList<int2>(EmgMatterConst.ContactPerUnit + 1, Allocator.Temp);
            PatchesAt(ref d, p, false, ref hits, EmgMatterConst.ContactPerUnit);
            int r = HitOfMatter(ref d, hits, matter);
            hits.Dispose();
            return r;
        }

        /// <summary>命中时把弹体沾上的物质带给目标（FGR-EMG-083 第 3 条）：按各物质的沾染保留秒挂上（不认阵营）。</summary>
        internal static void EmgCoatOnHit(ref CombatData d, int t, in CombatProjectile pr)
        {
            uint left = pr.Coat;
            int src = d.SlotOf(pr.Owner);
            if ((pr.FieldOnce & EmgFieldConst.OnceCharged) != 0)
            {
                EmgFieldRule cr = FieldRule(ref d, EmgFieldConst.CoronaPayload);
                if (FieldLive(cr) && cr.Amount > 0f)
                {
                    EmgAddAcc(ref d, t, EmgPhaseConst.Charge, cr.Amount, pr.Owner); // EMG2-FLD-01（FGR-EMG-120）：穿过己方电晕场带的电，命中注入 en.elec
                }
            }
            sbyte cryoBit = MatterOf(ref d, EmgMatterConst.Cryo).CoatBit;
            if (cryoBit >= 0 && cryoBit < 32 && (pr.Coat & (1u << cryoBit)) != 0u)
            {
                EmgFieldRule kr = FieldRule(ref d, EmgFieldConst.CryoPayload);
                if (FieldLive(kr) && kr.Amount > 0f)
                {
                    EmgAddAcc(ref d, t, EmgPhaseConst.Chill, kr.Amount, pr.Owner); // EMG2-FLD-01 修复轮（FG19B fieldrule_cryo_payload“命中 phs.chill +0.3”）：穿过液氮雾带的寒，命中注入寒量（沾染位本身不进相态累积）
                }
            }
            while (left != 0u)
            {
                int b = math.tzcnt(left);
                left &= left - 1u;
                float sec = 3f;
                for (int m = 1; m <= EmgMatterConst.Count; m++)
                {
                    EmgMatter mm = d.EmgMatters[m];
                    if (mm.CoatBit == b)
                    {
                        sec = mm.CoatSeconds > 0f ? mm.CoatSeconds : sec;
                        break;
                    }
                }
                ApplyStatus(ref d, t, 1u << b, sec, 0f, 0f, 0f, src);
            }
        }

        // ─────────────────────────────── 残骸崩解（DEBT-EMG1ENT01-01）───────────────────────────────

        /// <summary>残骸崩解（满 256 让位 / 野外到期）：在原地转成一块金属碎屑斑块（FGR-EMG-113“转化，不消失”）；斑块层没开时只计数（阶段 1 行为）。</summary>
        internal static void EmgWreckToDebris(ref CombatData d, in EmgWreck k)
        {
            if (!EmgPatchesOn(ref d))
            {
                return;
            }
            if (EmgRequestPatch(ref d, EmgMatterConst.Debris, k.Pos, math.max(k.Radius, 0.5f), 1f, 0f, 0, k.Chain, 0, 0, EmgMatterConst.PhaseFromWreck))
            {
                EmgScalars es = d.EmgS[0];
                es.WrecksToDebris++;
                d.EmgS[0] = es;
            }
        }

        // ─────────────────────────────── 排放写端（阶段 2：斑块）───────────────────────────────

        /// <summary>排放指令（mat.* 写端）在斑块层开着时生成斑块：A = 半径、B = 秒数（fg.TbPortCarrier）、份量 = 声明幅度（没写取 1）。返回 true = 已按斑块处理（调用方不再落驻留区）。</summary>
        internal static bool EmgEmitPatch(ref CombatData d, in EmgInstr x, double2 pos, float radius, float seconds, int ownerSlot, int chain, byte depth)
        {
            byte matter = EmgMatterConst.MatterOfPort(x.Port);
            if (matter == 0 || !EmgPatchesOn(ref d))
            {
                return false;
            }
            EmgClueSeen(ref d, chain, x.Port); // EMG4-FUSE-02：程序的物质排放在链上出现（规则产物走 EmgRuleSpawn，不经这里）
            int owner = ownerSlot >= 0 && ownerSlot < d.Count ? d.Id[ownerSlot] : 0;
            float amount = x.Amount > 0f ? x.Amount : 1f;
            EmgTraitEmit(ref d, ownerSlot, matter, ref radius, ref amount); // EMG3-CHS-02：空投半径 × 0.6；在水面上的取水单位排水 / 冷却液 × 1.5
            EmgRequestPatch(ref d, matter, pos, radius, amount, seconds, owner, chain, depth);
            return true;
        }
    }
}
