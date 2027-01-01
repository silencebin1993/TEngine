using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using BinGames.Sim.Nav;

namespace BinGames.Sim.Combat
{
    /// <summary>一个固定步（Burst，单线程：规范顺序 + 确定性，与线程数 / 调度时机无关）。</summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct CombatStepJob : IJob
    {
        // FG-GAP-186：只用 Run() 在主线程同步执行、内核数据不与别的作业共用——编辑器里调度时逐个登记 ~140 个容器的安全句柄每步约 4.5 µs，没有可防的并发；关掉安全句柄后只剩越界检查，用已释放容器的检测没有了。
        [Unity.Collections.LowLevel.Unsafe.NativeDisableContainerSafetyRestriction]
        public CombatData D;
        public float Dt;
        public double Time;

        public void Execute()
        {
            CombatLogic.Step(ref D, Dt, Time);
        }
    }

    /// <summary>
    /// 战斗内核的全部规则。Burst 作业（<see cref="CombatStepJob"/>）与托管的即时调用（直控点击开火、编队命令下达）共用这一份代码。
    ///
    /// 一个固定步的顺序（与 Demo 各区域 SimStep 的调用顺序一致）：
    /// 1. 墓碑过多时压实（保持相对顺序）；记下上一步位置（渲染插值）；建空间网格。
    /// 2. 己方单位（槽位升序）：直控移动 / 工作赶路 / 编队命令（移动、攻击、守备、撤退）/ 训练靶自动交战 / 炮塔驻守开火。
    /// 3. 散热（重炮热量）。
    /// 4. 敌方单位：先优先级 0（主核心）再优先级 1，各自槽位升序：驻守开火、瞄准线、侦察、干扰、维修、突袭者。
    /// 5. 重建网格；弹体飞行与碰撞（弹体下标升序，命中取最早的交点、同时取槽位小者）。
    /// 6. 兴趣点发现；计数。
    /// Demo 的即时命中按执行顺序立刻生效（先打死的目标，同一步后面的单位就看不到它），与 Demo 逐调用结算一致。
    /// </summary>
    public static partial class CombatLogic
    {
        /// <summary>网格查询的额外余量（米）：覆盖步内移动造成的“格子过期”。</summary>
        private const double GridSlack = 2.0;

        // ─────────────────────────────── 步 ───────────────────────────────

        public static void Step(ref CombatData d, float dt, double time)
        {
            CombatScalars s = d.Scalars[0];
            s.Time = time;
            s.Revision++;
            d.Scalars[0] = s;
            EmgScalars emgS = d.EmgS[0];
            emgS.StepFirstSeq = emgS.EmgSeq; // EMG1-BUS-01：积压保护只合并本步入队的
            emgS.PatchSpawnedStep = 0; // EMG2-MAT-01：每步生成额度（emg.patch.spawn_per_step）
            d.EmgS[0] = emgS;
            if (d.EmgPending.Length > 0 && EmgPatchesOn(ref d))
            {
                StepPendingPatches(ref d); // EMG2-MAT-01：顺延斑块先于本步新请求占生成额度（先进先出）
            }

            MaybeCompact(ref d);
            MaybeCompactRoutes(ref d);
            RebuildDeflectActive(ref d, edges: true); // FG9-FAC-01：压实可能挪了槽位（EMGR-FIELD-01：步间场源被移除也补发 leave）

            int n = d.Count;
            for (int i = 0; i < n; i++)
            {
                d.Prev[i] = d.Pos[i];
            }

            var grid = new CombatGrid(d.Config.GridCell);
            grid.Build(ref d);

            // 2. 己方
            for (int i = 0; i < n; i++)
            {
                if (!d.IsAlive(i) || d.Faction[i] != (byte)CombatFaction.Player)
                {
                    continue;
                }
                // EMG4-LOOT-01 修复轮 1（FGR-FAC-009 驻锄曲射炮，规则与敌方架炮驻锄一致）：带架设参数的己方单位——收炮中这一步不执行命令（命令保留），
                // 架设中 / 已架设时本步的位移撤回（架设中不能移动），玩家要它走时先收炮。没有行为参数的单位 O(1) 跳过。
                if (d.BProfile[i] >= 0 && StepPlayerDeploy(ref d, i, dt))
                {
                    continue;
                }
                double2 before = d.Pos[i];
                StepPlayerUnit(ref d, ref grid, i, dt);
                if (d.BProfile[i] >= 0)
                {
                    PlayerDeployMoveLock(ref d, i, before);
                }
                if (d.Armor[i].x > 0f && d.Kind[i] == (byte)CombatUnitKind.Machine)
                {
                    FaceMotion(ref d, i); // EMG4-LOOT-01（FGR-FAC-009 装甲裙板）：带正面装甲的己方机器朝移动方向推进（正面减伤按朝向结算）
                }
            }

            StepHijacks(ref d, dt); // EMG4-HIJ-01：期满 / 劫持者阵亡 → 自毁（空表一次比较）

            // 3. 散热
            for (int i = 0; i < n; i++)
            {
                if (d.Heat[i] > 0f && d.IsAlive(i))
                {
                    Dissipate(ref d, i, dt);
                }
            }
            // 3b. EMG1-FW-01（FGR-EMG-233 第 4 条）：爆炸反应装甲补块（块数机制开着时；只碰缺块的存活单位，宿主阵亡后不补）
            if (d.Config.EmgEraBlocks > 0)
            {
                for (int i = 0; i < n; i++)
                {
                    if (d.EmgUnit[i].EraMiss != 0 && d.IsAlive(i))
                    {
                        EmgEraRefill(ref d, i, dt);
                    }
                }
            }

            // 4. 敌方（优先级 0 先于 1）
            for (int pass = 0; pass < 2; pass++)
            {
                for (int i = 0; i < n; i++)
                {
                    if (!d.IsAlive(i) || d.Faction[i] != (byte)CombatFaction.Hostile || d.Priority[i] != pass)
                    {
                        continue;
                    }
                    StepHostileUnit(ref d, ref grid, i, dt);
                }
            }
            // 4a. FG9-FAC-01：静默专属语法（潜伏 / 偏折场 / 断链束）。
            StepSilent(ref d, ref grid, dt);
            // 4b. FG9-FAC-02：铸造专属语法里与行为无关的部分（装填光环、铺雷、对空形态的齐射）。
            StepFoundry(ref d, ref grid, dt);
            // 4c. FG10-FAC-01：澄净专属语法（死亡效果、受寒、喷淋 / 枢轴 / 自爆、喷淋池冲洗、酸沼、分裂液接触）。
            StepClarity(ref d, ref grid, dt);
            if (d.Worms.Length > 0)
            {
                StepWorms(ref d, dt); // FG12-EVT-02：掘进蠕虫各节就位、地上 / 地下交替（各节的咬在上面敌方步里按 HoldFire 结算）
            }
            StepOverclock(ref d, dt); // FG11-FAC-01：超频专属语法（停机 / 排气 / 熔断 / 死亡泄爆 / 前倾加速 / 超频状态循环）；空表 O(1)
            StepFleet(ref d, dt); // FG13-FAC-01：白潮专属语法（编队 / 护盾回充 / 登陆舱落地 / 轨道打击倒计时 / 灭活焦土恢复）；三张表都空 O(1)
            StepMagnetized(ref d, dt); // EMG2-PHS-01：磁化单位是弱磁源，弹体转向
            RebuildDeflectActive(ref d, edges: true);
            grid.Dispose();

            // 5. 弹体
            if (d.Projectiles.Length > 0)
            {
                var grid2 = new CombatGrid(d.Config.GridCell);
                grid2.Build(ref d);
                StepProjectiles(ref d, ref grid2, dt);
                grid2.Dispose();
            }

            // 5a. FG6-DEF-02：护盾回复（热更层按状态机写的每秒回复量；展开与否由内核 / 热更层的状态决定）。
            if (d.Shields.Length > 0)
            {
                StepShields(ref d, dt);
            }

            // 5b. FG2-FW-02：读法生成的无人机、区域、回波与状态标签（统一时钟，暂停不走、倍速按游戏时间）。
            StepReadings(ref d, dt);

            // 5e. EMG2-FLD-01（FGR-EMG-112 / 121）：活跃场到期与对单位 / 残骸 / 无人机的作用（残骸滑行之前，本步被场带动的残骸本步滑）。没有场时 O(1)。
            if (d.Fields.Length > 0 || d.DeflectActive.Length > 0) // EMGR-FIELD-01：静默偏折场（不在场表里）展开时也要记单位 / 无人机的进出
            {
                StepFields(ref d, dt);
            }
            // 5f. EMG1-ENT-01：残骸滑行 / 撞击、被打掉、到期崩解（总线之前，本步的撞击 / 位移事件本步处理）。
            if (d.Wrecks.Length > 0)
            {
                StepWrecks(ref d, dt);
            }
            // 5h. EMG2-RECL-01：桥接导线到期 / 一端消失即断开（传导之前）。没有导线时 O(1)。
            if (d.Wires.Length > 0)
            {
                StepWires(ref d);
            }
            // 5c. EMG2-MAT-01（FGR-EMG-081～083）：物质斑块节拍（错相、每步 ≤ emg.patch.per_step 块）与单位接触（沾染 / 接触伤害 / evt.enter · evt.leave，本步总线处理）。没有斑块时 O(1)。
            StepMatter(ref d, dt);
            // 5c'. EMG3-CHS-01（FGR-EMG-140）：碾压拖带 / 拖挂（接触之后：本步站到的斑块已知；总线之前）。没有这两种特性的单位时 O(1)。
            StepChassis(ref d, dt);
            if (d.Drones.Length > 0)
            {
                StepDroneCharge(ref d, dt); // DEBT-EMG2REACT02-04：哨戒桩电荷衰减
            }

            // 5c''. EMG3-TMP-01（FGR-EMG-170～172）：全局节拍（拍序号 = ⌊模拟时间 ÷ emg.tempo.beat⌋，越过拍界时对读 evt.beat 的宿主出拍，本步总线处理）。没有程序读 evt.beat 时 O(1)。
            StepEmgBeat(ref d);
            // 5d. EMG1-BUS-01：战斗事件总线（ADR-EMG-001 ④：StepReadings 之后、场地边界钳制之前；按 Seq 先进先出，每步 emg.bus.per_step 条，超出顺延不丢）。
            if (d.EmgBus.Length > 0)
            {
                StepEmgBus(ref d);
            }
            // 5e'. EMG3-META-01：元程序运行态（复制 / 延后到点再结算、循环周期执行；放出的子载荷在紧接着的 5e 生成）。表空时 O(1)。
            if (d.MetaRun.Length > 0)
            {
                StepEmgMeta(ref d);
            }
            // 5e. EMG1-TRIG-01：待生成的子载荷 / 定时 / 根弹体（总线唤起之后、先进先出；池满 / 区域满 / 同链存活满顺延不丢）。
            if (d.EmgPending.Length > 0)
            {
                StepEmgPending(ref d);
            }

            // 5g. EMG1-ENT-01（ADR ⑦ 第 5 条）：本步合并的外部血量单位持续伤害，每单位一条伤害请求。
            if (d.EmgMerge.Length > 0)
            {
                EmgMergeFlush(ref d);
            }

            // 5c. FG5-RND-03：场地边界（靶场）。放在全部位移（移动、击退、牵引、无人机）之后，一处钳住所有来源。
            if (d.Scalars[0].ArenaOn != 0)
            {
                ClampToArena(ref d);
            }

            // 6. 兴趣点
            StepPois(ref d);

            // 6b. EMG2-MAT-02（ADR ⑤）：本步聚合的设施受击条目，每步最多发布 64 条（超出留到下一步，不丢）
            if (d.EmgStructPending.Length > 0)
            {
                FlushStructHits(ref d);
            }

            s = d.Scalars[0];
            s.Steps++;
            d.Scalars[0] = s;
            CombatCounters c = d.Counters[0];
            c.Steps++;
            d.Counters[0] = c;
        }

        /// <summary>FG5-RND-03：把单位（按半径）与无人机钳进场地矩形；弹体出了矩形就作废（记“过期”）。O(单位 + 弹体 + 无人机)。</summary>
        internal static void ClampToArena(ref CombatData d)
        {
            CombatScalars s = d.Scalars[0];
            double2 lo = s.ArenaMin;
            double2 hi = s.ArenaMax;
            int n = d.Count;
            for (int i = 0; i < n; i++)
            {
                if (!d.IsAlive(i))
                {
                    continue;
                }
                d.Pos[i] = ClampInto(d.Pos[i], lo, hi, d.Radius[i]); d.PosEpoch++;
            }
            for (int k = 0; k < d.Drones.Length; k++)
            {
                CombatDrone dr = d.Drones[k];
                double2 c = ClampInto(dr.Pos, lo, hi, 0.0);
                if (c.x != dr.Pos.x || c.y != dr.Pos.y)
                {
                    dr.Pos = c;
                    d.Drones[k] = dr;
                }
            }
            int m = d.Projectiles.Length;
            int write = 0;
            long expired = 0;
            for (int p = 0; p < m; p++)
            {
                CombatProjectile pr = d.Projectiles[p];
                if (pr.Pos.x < lo.x || pr.Pos.x > hi.x || pr.Pos.y < lo.y || pr.Pos.y > hi.y)
                {
                    EmgProjEvent(ref d, ref pr, EmgEventKind.Expire, 0, EmgEntKind.None, 0f, 0f, EmgCode.ExpireBounds, pr.Pos); // EMG1-BUS-01
                    expired++;
                    continue;
                }
                d.Projectiles[write++] = pr;
            }
            if (expired > 0)
            {
                d.Projectiles.ResizeUninitialized(write);
                CombatCounters c = d.Counters[0];
                c.ProjectilesExpired += expired;
                d.Counters[0] = c;
            }
        }

        private static double2 ClampInto(double2 p, double2 lo, double2 hi, double radius)
        {
            // 半径比半宽还大时退到中线（不让上下界交叉）。
            double rx = math.min(radius, (hi.x - lo.x) * 0.5);
            double ry = math.min(radius, (hi.y - lo.y) * 0.5);
            return new double2(math.clamp(p.x, lo.x + rx, hi.x - rx), math.clamp(p.y, lo.y + ry, hi.y - ry));
        }

        // ─────────────────────────────── 己方 ───────────────────────────────

        private static void StepPlayerUnit(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            if (IsImmobile(ref d, i))
            {
                // FG10-FAC-01（液氮“冻结”）/ EMG2-PHS-01（麻痹）：冻住 / 麻痹的机器这一步什么都不做（命令保留、计时暂停，恢复后接着执行）。
                // EMGR-E2E-01 修复轮 2 唯一例外：攻击命令的目标已死 / 不可选中时当步结束（与 TickCommand 同一判据、同一结束事件），
                // 不让被麻痹的机器挂着“攻击一个已经没了的目标”直到恢复（FGR-BASE-020 / B02：目标没了命令就结束，不自己另找目标）。
                CombatCommand held = d.Cmd[i];
                if (held.Kind == CombatCommandKind.Attack && AttackTargetLost(ref d, held.Target))
                {
                    d.Set(i, CombatUnitFlags.PendingCommand, false);
                    EndCommand(ref d, i, held, CombatEndReason.TargetLost);
                }
                return;
            }
            if (d.Behavior[i] == (byte)CombatBehavior.Hijacked)
            {
                CombatSiegeLogic.ClearSelfDefenseEngaged(ref d, i); // EMGR-CMD-01：被劫持 / 被接入的这一步起不再算“教义自卫交战”
                StepHijackedUnit(ref d, ref grid, i, dt); // EMG4-HIJ-01：劫持体按 AI 教义行动，不读编队命令
                return;
            }
            if (d.Has(i, CombatUnitFlags.Possessed))
            {
                CombatSiegeLogic.ClearSelfDefenseEngaged(ref d, i);
                // Demo：受控机排除在编队接管之外（命令保留，释放后恢复）；位移来自直控输入。
                float2 dir = d.Direct[i];
                if (math.lengthsq(dir) > 0.0001f)
                {
                    double2 step = (double2)(math.normalize(dir) * (ChillSpeed(ref d, i, d.Speed[i]) * dt));
                    double2 p0 = d.Pos[i];
                    double2 p = p0 + step;
                    CombatScalars s = d.Scalars[0];
                    p.y = math.clamp(p.y, s.DirectMinY, s.DirectMaxY);
                    // FG0-ARCH-06：星球格网上直控也不能穿过悬崖、水和建筑（贴着边滑动）。
                    d.Pos[i] = MoveCollide(ref d, i, p0, p); d.PosEpoch++;
                }
                if (d.Config.CrossFactionSeparation != 0 || d.Config.HardObstaclePush != 0)
                {
                    Separate(ref d, ref grid, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                }
                return;
            }

            CombatCommand cmd = d.Cmd[i];
            if (cmd.Kind != CombatCommandKind.None)
            {
                d.Set(i, CombatUnitFlags.PendingCommand, false);
                bool done = TickCommand(ref d, i, ref cmd, dt, out CombatEndReason reason);
                if (done)
                {
                    EndCommand(ref d, i, cmd, reason);
                }
                else
                {
                    d.Cmd[i] = cmd;
                }
            }

            CombatCommandKind ck = d.Cmd[i].Kind;
            if (ck == CombatCommandKind.Move || ck == CombatCommandKind.Retreat || ck == CombatCommandKind.Guard || ck == CombatCommandKind.Attack
                || ((d.Config.CrossFactionSeparation != 0 || d.Config.HardObstaclePush != 0) && d.Kind[i] == (byte)CombatUnitKind.Machine))
            {
                Separate(ref d, ref grid, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
            }

            // FG6-DEF-05（DEBT-FG4ECO07-02）：空闲的驻防机器守点交战（有命令时听命令：工单赶路、玩家命令优先）。
            // EMGR-CMD-01（FG-GAP-142）：否则带“教义自卫”标记、命令为 None / Move / WorkMove 的机器原地还手（fireOnly：不追击、不动命令与工单）；
            // 攻击 / 守备 / 撤退等其它命令不叠开火（玩家命令优先）。else-if：同一步同一台只走一条，不会两次开火。
            CombatSiegeUnit gsu = d.Siege[i];
            CombatCommandKind gk = d.Cmd[i].Kind;
            if (d.Kind[i] == (byte)CombatUnitKind.Machine)
            {
                if (gsu.GuardRadius > 0f && gk == CombatCommandKind.None)
                {
                    CombatSiegeLogic.StepGuard(ref d, ref grid, i, dt);
                }
                // 修复轮 1：潜伏中的己方机器（吸波伪装罩）不因教义自卫自己现形——被打 / 移动 / 被侦测现形后才还手（FGR-BASE-020 不替玩家做决定）；
                // 驻锄曲射炮只在停着时架炮自卫：移动途中架炮会撤回这一步位移再收炮，走走停停、一发也打不出（违反“不离开命令”）。
                else if ((gsu.SelfDefense & CombatSiegeConst.SelfDefenseOn) != 0 && !d.Has(i, CombatUnitFlags.EngageHold) // 厂内机器不参与自动交战（与 StepAutoEngage 同一口径）
                         && !d.Has(i, CombatUnitFlags.Stealthed)
                         && (gk == CombatCommandKind.None || ((gk == CombatCommandKind.Move || gk == CombatCommandKind.WorkMove) && !HasDeploy(ref d, i))))
                {
                    CombatSiegeLogic.StepGuard(ref d, ref grid, i, dt, fireOnly: true);
                }
                else
                {
                    CombatSiegeLogic.ClearSelfDefenseEngaged(ref d, i);
                }
            }

            CombatBehavior b = (CombatBehavior)d.Behavior[i];
            if (b == CombatBehavior.AutoEngage)
            {
                StepAutoEngage(ref d, i, dt);
            }
            else if (b == CombatBehavior.HoldFire)
            {
                StepHoldFire(ref d, ref grid, i, dt);
            }
        }

        /// <summary>命令结束：清命令与路线，按种类发 WorkArrived / WorkBlocked / CommandEnded（原因与位置口径同 Demo）。</summary>
        private static void EndCommand(ref CombatData d, int i, in CombatCommand cmd, CombatEndReason reason)
        {
            int target = cmd.Target;
            CombatCommandKind kind = cmd.Kind;
            double2 targetPos = cmd.Pos;
            d.Cmd[i] = default;
            byte navFail = d.NavFail[i];
            DropRoute(ref d, i);
            d.NavSt[i] = (byte)CombatNavState.None;
            if (kind == CombatCommandKind.WorkMove)
            {
                if (reason == CombatEndReason.Unreachable)
                {
                    // FG0-ARCH-06：目标无法到达——不原地发呆，把原因交给热更层（工单转等待并通知）。
                    // 事件位置 = 赶路目标点（没有工单的直接移动命令靠它把通知定位到玩家想去的地方）。
                    Gameplay(ref d, CombatEventKind.WorkBlocked, i, 0, navFail, 0f, targetPos, navFail, (byte)kind);
                }
                else
                {
                    Gameplay(ref d, CombatEventKind.WorkArrived, i, 0, 0f, 0f, d.Pos[i], 0, 0);
                }
            }
            else
            {
                // 无法到达时事件位置 = 命令目标点（通知定位到玩家想去的地方）；其余 = 执行者位置（与 Demo 一致）。
                Gameplay(ref d, CombatEventKind.CommandEnded, i, target, navFail, 0f,
                    reason == CombatEndReason.Unreachable ? targetPos : d.Pos[i], (byte)reason, (byte)kind);
            }
        }

        /// <summary>攻击命令的目标没了：不存在 / 已死 / 不可选中 / 潜伏（FG9-FAC-01）/ 只能范围伤害（FG9-FAC-02 子母雷不能被单体锁定）。</summary>
        private static bool AttackTargetLost(ref CombatData d, int targetId)
        {
            int t = d.SlotOf(targetId);
            return t < 0 || !d.IsAlive(t) || !IsTargetableForFoe(ref d, t) || d.Has(t, CombatUnitFlags.Stealthed) || d.Has(t, CombatUnitFlags.AreaOnly);
        }

        /// <summary>安全判断：站点开启寻路且 NavGrid 已真实绑定创建（防止无 Controller 绑定的无头调用崩溃）。</summary>
        private static bool HasActiveNav(ref CombatData d) => d.Config.NavEnabled != 0 && d.Nav.IsCreated;

        /// <summary>返回 true = 命令结束（成功或失败都算），<paramref name="reason"/> 为原因。</summary>
        private static bool TickCommand(ref CombatData d, int i, ref CombatCommand cmd, float dt, out CombatEndReason reason)
        {
            reason = CombatEndReason.None;
            double2 pos = d.Pos[i];

            if (HasActiveNav(ref d) && !IsAir(ref d, i) && cmd.Kind != CombatCommandKind.Attack)
            {
                return TickNavMove(ref d, i, ref cmd, dt, out reason);
            }

            if (cmd.Kind == CombatCommandKind.WorkMove)
            {
                // Demo HomeValleyMachineMarker.Tick：先判到达（进入到达半径即对齐到目标点），否则直线走一步（不越过目标）。
                double2 to = cmd.Pos - pos;
                if (math.lengthsq(to) <= (double)cmd.Arrive * cmd.Arrive)
                {
                    d.Pos[i] = cmd.Pos; d.PosEpoch++;
                    reason = CombatEndReason.Arrived;
                    return true;
                }
                double2 stepW = math.normalize(to) * (ChillSpeed(ref d, i, d.Speed[i]) * dt);
                if (math.lengthsq(stepW) > math.lengthsq(to))
                {
                    stepW = to;
                }
                d.Pos[i] = MoveCollide(ref d, i, pos, pos + stepW); d.PosEpoch++;
                return false;
            }

            if (cmd.Kind == CombatCommandKind.Attack)
            {
                if (AttackTargetLost(ref d, cmd.Target))
                {
                    reason = CombatEndReason.TargetLost; // FG9-FAC-01：目标潜伏 = 不能再远程锁定；FG9-FAC-02：子母雷不能被单体锁定
                    return true;
                }
                int t = d.SlotOf(cmd.Target);
                cmd.Pos = d.Pos[t];
                double distA = math.distance(pos, cmd.Pos);
                float attackRange = AttackRangeOf(ref d, i, t, cmd.AttackRange, out float cdScale);
                bool inRangeA = distA <= attackRange;
                if (!inRangeA)
                {
                    // EMGR-NAV-01（FG-GAP-140）：直线不通才寻路——开阔地（直线通）照旧直线逼近、行为与哈希不变；被墙角 / 高差挡住时走层级寻路绕到射程内
                    if (d.NavSt[i] != (byte)CombatNavState.None || AttackNeedsRoute(ref d, i, pos, cmd.Pos, attackRange))
                    {
                        if (TickAttackRoute(ref d, i, ref cmd, pos, attackRange, dt, out reason))
                        {
                            return true;
                        }
                    }
                    else
                    {
                        StepTowards(ref d, i, pos, cmd.Pos, dt);
                    }
                }
                else if (d.NavSt[i] != (byte)CombatNavState.None)
                {
                    // 进了射程：放下路线（目标再跑出射程时重新判断直线通不通）；在飞的寻路结果按状态作废
                    DropRoute(ref d, i);
                    d.NavSt[i] = (byte)CombatNavState.None;
                }
                cmd.AtkCd -= dt;
                if (inRangeA && cmd.AtkCd <= 0f)
                {
                    // EMGR-TRIG-01（DEBT-EMG1TRIG01-04，FG19A 第 2.1.1 节）：光束武器按自己的切段间隔出手（每段伤害已按段长缩放），不按命令带的机器出手间隔——
                    // 攻击间隔的唯一消费点，所有下达入口（编队 / 远征 / 区域控制器 / 靶场）一并生效，命令期间换了武器也按当前武器
                    int wi = d.Weapon[i];
                    cmd.AtkCd = (wi >= 0 && wi < d.Weapons.Length && d.Weapons[wi].BeamHit != 0 ? d.Weapons[wi].Cooldown : cmd.AttackCooldown) * cdScale * OcCooldownFactor(ref d, i);
                    CombatFireResult r = FireAt(ref d, i, t);
                    bool destroyed = r == CombatFireResult.Ok && !d.IsAlive(t);
                    Gameplay(ref d, CombatEventKind.AttackOutcome, i, cmd.Target, 0f, 0f, d.Pos[t], (byte)r, (byte)(destroyed ? 1 : 0));
                    if (destroyed)
                    {
                        reason = CombatEndReason.TargetDestroyed;
                        return true;
                    }
                }
                return false;
            }

            double dist = math.distance(pos, cmd.Pos);
            if (dist <= cmd.Arrive)
            {
                if (cmd.Kind == CombatCommandKind.Guard)
                {
                    return false; // 持久命令：到位后一直守到取消。
                }
                reason = CombatEndReason.Arrived;
                return true;
            }
            bool blocked = StepTowards(ref d, i, pos, cmd.Pos, dt);
            // 路径受阻判定（Demo TrackProgressAndMaybeGiveUp）：用推进前的坐标每隔 ProgressInterval 秒核对一次。
            cmd.ProgTimer -= dt;
            if (cmd.ProgTimer > 0f)
            {
                return false;
            }
            cmd.ProgTimer = d.Config.ProgressInterval;
            float distNow = (float)math.distance(pos, cmd.Pos);
            bool progressed = cmd.HasLast == 0 || (cmd.LastDist - distNow) >= d.Config.MinProgress;
            cmd.LastDist = distNow;
            cmd.HasLast = 1;
            _ = blocked;
            if (progressed)
            {
                cmd.Stuck = 0;
                return false;
            }
            // 直线移动没有路线可重要（不套重寻）；次数按低 7 位读（EMGR-NAV-01）
            int strikes = StuckCount(cmd) + 1;
            cmd.Stuck = (byte)((cmd.Stuck & StuckRetryBit) | strikes);
            if (strikes < d.Config.MaxStuckStrikes)
            {
                Gameplay(ref d, CombatEventKind.CommandStuckStrike, i, 0, strikes, d.Config.MaxStuckStrikes, pos, 0, (byte)cmd.Kind);
                return false;
            }
            reason = CombatEndReason.Stuck;
            return true;
        }

        /// <summary>攻击命令的有效射程：格斗 / 力场这类要贴近的载体按武器的接近距离收紧命令射程（目标半径算进去，FG2-FW-02）；
        /// <paramref name="cdScale"/> = 固件读法的出手间隔倍率（电容蓄力），乘在冷却上。</summary>
        private static float AttackRangeOf(ref CombatData d, int i, int t, float baseRange, out float cdScale)
        {
            float attackRange = baseRange;
            int wi = d.Weapon[i];
            cdScale = 1f;
            if (wi >= 0 && wi < d.Weapons.Length)
            {
                CombatReading rd = d.Weapons[wi].Reading;
                if (rd.Approach > 0f)
                {
                    attackRange = math.min(attackRange, rd.Approach + d.Radius[t]);
                }
                if (rd.CooldownScale > 0f)
                {
                    cdScale = rd.CooldownScale;
                }
            }
            return attackRange;
        }

        /// <summary>
        /// EMGR-NAV-01（FG-GAP-140）：射程外的攻击命令要不要走寻路——寻路地点、地面单位、本机所在格可走，且从本机格到“离目标正好一个射程”的逼近点直线不通。
        /// 判逼近点而不是目标格：目标压在建筑 / 不可走格上时开阔地照旧直线逼近（只要走到射程内，不必走进目标格）。
        /// </summary>
        private static bool AttackNeedsRoute(ref CombatData d, int i, double2 pos, double2 target, float range)
        {
            if (!HasActiveNav(ref d) || IsAir(ref d, i))
            {
                return false; // 不寻路的地点 / 空中单位（不受格网，FG10-FAC-01）：照旧直线
            }
            int cls = ClassOf(ref d, i);
            int2 from = CellOf(pos);
            if (!Walkable(ref d, from, cls))
            {
                return false; // 本机压在不可走格里（被新建筑压住）：照旧直线走出来（格网碰撞放行）
            }
            double dist = math.distance(pos, target);
            double2 aim = dist > range && dist > 1e-9 ? target + (pos - target) * (range / dist) : pos;
            return !NavSearch.LineClear(ref d.Nav, from, CellOf(aim), cls);
        }

        /// <summary>
        /// EMGR-NAV-01（FG-GAP-140）：射程外、直线被地形挡住的攻击命令沿寻路路线逼近（就近路线：目标压在建筑上也能走到旁边）。
        /// 目标偏离路线（完整路线：终点离目标当前格超过 2 格；就近路线：终点打不到目标）时从当前位置重新要路线（等待时沿旧路线继续走）；
        /// 寻路失败 / 就近点打不到 → 无法到达（原因随事件交给热更层）；走不动（与移动命令共用看门狗，先重寻一次）→ 受阻。
        /// </summary>
        private static bool TickAttackRoute(ref CombatData d, int i, ref CombatCommand cmd, double2 pos, float range, float dt, out CombatEndReason reason)
        {
            reason = CombatEndReason.None;
            var st = (CombatNavState)d.NavSt[i];
            if (st == CombatNavState.None || st == CombatNavState.NeedRoute)
            {
                RequestAttackRoute(ref d, i, ref cmd);
                st = CombatNavState.Awaiting;
            }
            if (st == CombatNavState.Awaiting)
            {
                if (d.RouteLen[i] > 0)
                {
                    FollowRoute(ref d, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                }
                return false;
            }
            if (st == CombatNavState.Failed)
            {
                reason = CombatEndReason.Unreachable;
                return true;
            }
            if (d.RouteIdx[i] >= d.RouteLen[i] - 1 && math.distancesq(pos, d.RouteEnd[i]) <= 0.25)
            {
                // 走到路线终点仍在射程外（目标走开了）：直线通就改回直线逼近，否则从这里重新要路线
                if (AttackNeedsRoute(ref d, i, pos, cmd.Pos, range))
                {
                    RequestAttackRoute(ref d, i, ref cmd);
                }
                else
                {
                    DropRoute(ref d, i);
                    d.NavSt[i] = (byte)CombatNavState.None;
                    StepTowards(ref d, i, pos, cmd.Pos, dt);
                }
                return false;
            }
            FollowRoute(ref d, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
            cmd.ProgTimer -= dt;
            if (cmd.ProgTimer > 0f)
            {
                return false;
            }
            cmd.ProgTimer = d.Config.ProgressInterval;
            if (AttackRouteStale(ref d, i, cmd.Pos, range))
            {
                RequestAttackRoute(ref d, i, ref cmd); // 目标移动超过 2 格：从当前位置重新要路线（节拍 = ProgressInterval，一台最多每拍一条）
                return false;
            }
            if (NavStuckStrike(ref d, i, ref cmd, pos))
            {
                reason = CombatEndReason.Stuck;
                return true;
            }
            return false;
        }

        private static void RequestAttackRoute(ref CombatData d, int i, ref CombatCommand cmd)
        {
            EmitNavRequest(ref d, i, CellOf(cmd.Pos), (byte)NavRequestFlags.AllowPartial);
            cmd.HasLast = 0; // 新路线的剩余长度不和旧路线比
        }

        /// <summary>攻击路线是否已跟不上目标：完整路线终点离目标当前格超过 2 格；就近路线（目标走不到）终点到目标超出射程（超出搜索范围的就近路线走到头再要）。</summary>
        private static bool AttackRouteStale(ref CombatData d, int i, double2 target, float range)
        {
            double2 end = d.RouteEnd[i];
            var fail = (NavFailReason)d.NavFail[i];
            if (fail == NavFailReason.None)
            {
                int2 a = CellOf(end);
                int2 b = CellOf(target);
                return math.max(math.abs(a.x - b.x), math.abs(a.y - b.y)) > 2;
            }
            return fail != NavFailReason.SearchLimit && math.distance(end, target) > range;
        }

        /// <summary>寻路内核交回攻击命令的就近路线时用（<see cref="CombatKernel.ApplyRoute"/>）：终点打不到目标 = 无法到达。目标已不在时交给命令推进判“目标丢失”。</summary>
        internal static bool AttackRouteOutOfReach(ref CombatData d, int i, double2 end)
        {
            int t = d.SlotOf(d.Cmd[i].Target);
            if (t < 0 || !d.IsAlive(t))
            {
                return false;
            }
            return math.distance(end, d.Pos[t]) > AttackRangeOf(ref d, i, t, d.Cmd[i].AttackRange, out _);
        }

        /// <summary>朝目标推进一步，带最小局部避障（Demo RegionSquadCommandSystem.StepTowards 逐行对应）。返回这一步是否在绕障。</summary>
        private static bool StepTowards(ref CombatData d, int i, double2 pos, double2 target, float dt)
        {
            double2 toTarget = target - pos;
            if (math.lengthsq(toTarget) < 0.0001)
            {
                return false;
            }
            float2 desired = (float2)math.normalize(toTarget);
            bool blocked = FindBlockingObstacle(ref d, pos, desired, out double2 obstacle);
            if (!blocked && !ChsAirborne(ref d, i)) // EMG3-CHS-01：离地不绕地面固态斑块
            {
                blocked = EmgBlockAhead(ref d, pos, desired, d.Config.Lookahead, d.Config.AvoidRadius, out obstacle); // EMG2-REACT-01：阻路斑块与障碍圆同一套绕行
            }
            float2 moveDir = desired;
            if (blocked)
            {
                float2 toObstacle = (float2)(obstacle - pos);
                float2 perp = new float2(-desired.y, desired.x);
                float side = math.dot(perp, toObstacle) >= 0f ? -1f : 1f;
                moveDir = math.normalize(desired + perp * (side * d.Config.AvoidWeight));
            }
            double2 step = (double2)(moveDir * (ChillSpeed(ref d, i, d.Speed[i]) * dt)); // FG10-FAC-01：受寒减速
            if (math.lengthsq(step) > math.lengthsq(toTarget))
            {
                step = toTarget;
            }
            d.Pos[i] = MoveCollide(ref d, i, pos, pos + step); d.PosEpoch++;
            return blocked;
        }

        private static bool FindBlockingObstacle(ref CombatData d, double2 pos, float2 dir, out double2 obstaclePos)
        {
            obstaclePos = default;
            float best = float.MaxValue;
            bool found = false;
            float look = d.Config.Lookahead;
            float me = d.Config.AvoidRadius;

            // 1) 传统圆形障碍 Obstacles
            for (int k = 0; k < d.Obstacles.Length; k++)
            {
                TestCircleAhead(d.Obstacles[k], pos, dir, look, me, ref best, ref obstaclePos, ref found);
            }

            // 2) 区域静态硬阻挡 StaticBlockers（圆与 AABB 投影）
            if (d.StaticBlockers.IsCreated && d.StaticBlockers.Length > 0)
            {
                for (int b = 0; b < d.StaticBlockers.Length; b++)
                {
                    float4 blk = d.StaticBlockers[b];
                    if (blk.w > 0f)
                    {
                        double minX = blk.x - blk.z;
                        double maxX = blk.x + blk.z;
                        double minY = blk.y - blk.w;
                        double maxY = blk.y + blk.w;
                        double2 closestPt = new double2(math.clamp(pos.x, minX, maxX), math.clamp(pos.y, minY, maxY));
                        float2 toC = (float2)(closestPt - pos);
                        float along = math.dot(toC, dir);
                        if (along <= 0f || along > look) continue;
                        float2 proj = dir * along;
                        if (math.distance(proj, toC) > me + 0.15f) continue;
                        if (along < best)
                        {
                            best = along;
                            obstaclePos = closestPt;
                            found = true;
                        }
                    }
                    else if (blk.z > 0.01f)
                    {
                        TestCircleAhead(new float3(blk.x, blk.y, blk.z), pos, dir, look, me, ref best, ref obstaclePos, ref found);
                    }
                }
            }

            // 3) GenV6 地形/废墟/桥墩/生态树岩连续圆 TerrainCircles（优先走 16m 空间哈希）
            if (d.TerrainCircles.IsCreated && d.TerrainCircles.Length > 0)
            {
                if (d.TerrainCircleGrid.IsCreated && d.TerrainCircleGrid.Count > 0 && d.TerrainCircleGridIndices.IsCreated)
                {
                    const float invCell = 1f / 16f;
                    int gx = (int)math.floor(pos.x * invCell);
                    int gz = (int)math.floor(pos.y * invCell);
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int key = (((gx + dx) & 0xFFFF) << 16) | ((gz + dz) & 0xFFFF);
                            if (!d.TerrainCircleGrid.TryGetValue(key, out int2 span)) continue;
                            int end = span.x + span.y;
                            for (int k = span.x; k < end; k++)
                            {
                                TestCircleAhead(d.TerrainCircles[d.TerrainCircleGridIndices[k]], pos, dir, look, me, ref best, ref obstaclePos, ref found);
                            }
                        }
                    }
                }
                else
                {
                    for (int k = 0; k < d.TerrainCircles.Length; k++)
                    {
                        TestCircleAhead(d.TerrainCircles[k], pos, dir, look, me, ref best, ref obstaclePos, ref found);
                    }
                }
            }

            return found;
        }

        private static void TestCircleAhead(float3 o, double2 pos, float2 dir, float look, float me, ref float best, ref double2 obstaclePos, ref bool found)
        {
            if (o.z <= 0.01f) return;
            float2 toO = (float2)(new double2(o.x, o.y) - pos);
            float along = math.dot(toO, dir);
            if (along <= 0f || along > look) return;
            float2 closest = dir * along;
            if (math.distance(closest, toO) > o.z + me) return;
            if (along < best)
            {
                best = along;
                obstaclePos = new double2(o.x, o.y);
                found = true;
            }
        }

        private static void StepAutoEngage(ref CombatData d, int i, float dt)
        {
            CombatScalars s = d.Scalars[0];
            if (s.EngageTarget <= 0)
            {
                return;
            }
            float remaining = d.Cycle[i] - dt;
            if (remaining > 0f)
            {
                d.Cycle[i] = remaining;
                return;
            }
            d.Cycle[i] = remaining;
            if (d.Has(i, CombatUnitFlags.EngageHold))
            {
                return; // 厂内机器：不参与自动交战、不消耗冷却（Demo TickAutoEngage 的 IsInFactory 跳过）。驶出工厂后冷却已就绪。
            }
            int t = d.SlotOf(s.EngageTarget);
            if (t < 0 || !d.IsAlive(t) || d.Hp[t] <= 0f || math.distance(d.Pos[i], d.Pos[t]) > s.EngageRange)
            {
                return; // 不在射程内不算尝试，不消耗冷却（Demo TickAutoEngage）。
            }
            Gameplay(ref d, CombatEventKind.EngageRequest, i, d.Id[t], 0f, 0f, d.Pos[t], 0, 0);
            d.Cycle[i] = s.EngageInterval;
        }

        private static void Dissipate(ref CombatData d, int i, float dt)
        {
            int w = d.Weapon[i];
            if (w < 0 || w >= d.Weapons.Length)
            {
                d.Heat[i] = 0f;
                EmgOnCool(ref d, i, 0f, 0f); // EMG1-BUS-01：没有武器 = 不再“过热过”，清记号
                return;
            }
            CombatWeapon wp = d.Weapons[w];
            float rate = (wp.Dissipation + (d.Has(i, CombatUnitFlags.HeatSink) ? wp.HeatSinkBonus * (d.Heat[i] > 0f ? EmgFinWetFactor(ref d, i) : 1f) : 0f)) * (1f + math.max(0f, d.DissipationBonus)); // FG7-ENV-03 寒潮散热加成
            rate *= SlagFactor(ref d, i) * RadDissFactor(ref d, i); // FG9-FAC-02：熔渣热区内散热 -30%；FG11-FAC-01：高温辐射区内散热 -20%
            if (HullDrawing(ref d, i))
            {
                rate *= TraitParam(ref d, EmgTraitConst.HullDraw, 1, EmgTraitConst.DefaultHullCool); // Task 3.3：船体水上泵水直冷自然散热 ×2.5
            }
            float h = math.max(0f, d.Heat[i] - rate * dt);
            d.Heat[i] = h;
            if (d.Has(i, CombatUnitFlags.Overheated) && h < wp.RecoverBelow)
            {
                d.Set(i, CombatUnitFlags.Overheated, false);
            }
            EmgOnCool(ref d, i, h, wp.OverheatAt); // EMG1-BUS-01：evt.cooled
        }

        // ─────────────────────────────── 敌方 ───────────────────────────────

        private static void StepHostileUnit(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            // FG10-FAC-01：冻住的敌人这一步什么都不做（架设到一半的步进炮回到未架设）；空中单位按空中规则行动；
            // 喷嘴蓄压 / 枢轴喷灌 / 自爆引信把单位定在原地（这一步不移动、不用武器，专属行为在澄净阶段推进）。
            if (IsImmobile(ref d, i))
            {
                InterruptFrozen(ref d, i);
                return;
            }
            if (IsAir(ref d, i))
            {
                StepAirUnit(ref d, ref grid, i, dt);
                return;
            }
            if (ClarityHolds(ref d, i) || OcHolds(ref d, i)) // FG11-FAC-01：停机 / 排气中不移动、不开火
            {
                return;
            }
            switch ((CombatBehavior)d.Behavior[i])
            {
                case CombatBehavior.Hijacked:
                    StepHijackedUnit(ref d, ref grid, i, dt); // EMG4-HIJ-02：被夺控的己方机器按同一教义攻击原来的同伴
                    break;
                case CombatBehavior.HoldFire:
                    StepHoldFire(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.Telegraph:
                    StepTelegraph(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.Scout:
                    StepScout(ref d, ref grid, i, dt);
                    if (d.Config.CrossFactionSeparation != 0 && d.Speed[i] > 0f)
                    {
                        Separate(ref d, ref grid, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                    }
                    break;
                case CombatBehavior.Jammer:
                    StepJammer(ref d, i);
                    StepHoldFire(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.Repair:
                    StepRepair(ref d, ref grid, i, dt);
                    if (d.Config.CrossFactionSeparation != 0 && d.Speed[i] > 0f)
                    {
                        Separate(ref d, ref grid, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                    }
                    break;
                case CombatBehavior.Raider:
                    StepRaider(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.Stalker:
                    StepStalker(ref d, ref grid, i, dt);
                    break;
                // FG9-FAC-02 铸造专属语法（CombatLogic.Foundry.cs）
                case CombatBehavior.Salvo:
                    StepSalvoUnit(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.MineLayer:
                case CombatBehavior.Loader:
                    StepSupportMove(ref d, ref grid, i, dt);
                    break;
                case CombatBehavior.Mine:
                    StepMine(ref d, i, dt);
                    break;
                case CombatBehavior.Charger:
                    StepCharger(ref d, ref grid, i, dt);
                    break;
                // FG10-FAC-01 澄净（CombatLogic.Clarity.cs）
                case CombatBehavior.Puddle:
                    StepPuddle(ref d, i, dt);
                    break;
            }
        }

        /// <summary>驻守开火（Demo 护甲机 / 干扰机自卫 / 主核心；炮塔同一规则）：冷却到点才找目标；没有目标不重置冷却。</summary>
        private static void StepHoldFire(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            int w = d.Weapon[i];
            if (w < 0 || w >= d.Weapons.Length || !d.Has(i, CombatUnitFlags.WeaponEnabled))
            {
                return;
            }
            CombatWeapon wp = d.Weapons[w];
            float c = d.Cycle[i] - dt;
            d.Cycle[i] = c;
            if (c > 0f)
            {
                return;
            }
            // FG6-DEF-01（FGR-DEF-004）：补给不够一发——不找目标、不重置冷却（补给一到就能开火；停火原因由热更层写明缺哪种流体）。
            if (!HasAmmoFor(ref d, i, wp))
            {
                return;
            }
            int t = FindTarget(ref d, ref grid, i, EngageRange(ref d, i, wp), d.Has(i, CombatUnitFlags.NeedsLos), wp.TargetMode);
            if (t < 0)
            {
                return;
            }
            if (SilentHold(ref d, i))
            {
                return; // FG9-FAC-01：潜伏中先现形（展桅预警），预警结束才开火
            }
            // FG6-DEF-01（FGR-DEF-002）：有转速的炮塔先转向目标，炮口对准（夹角在容差内）才开火；没对准时冷却保持就绪，下一步接着转（目标按模式重新选）。
            if (wp.TurnRate > 0f && !TurnToward(ref d, i, d.Pos[t], wp.TurnRate * dt))
            {
                return;
            }
            d.Cycle[i] = UnitCooldown(ref d, i, wp);
            UnitAttack(ref d, i, t, wp);
        }

        /// <summary>EMG4-LOOT-01：这一步移动了就把朝向（装甲朝向）对准移动方向。O(1)。</summary>
        private static void FaceMotion(ref CombatData d, int i)
        {
            double2 mv = d.Pos[i] - d.Prev[i];
            if (math.lengthsq(mv) <= 1e-8)
            {
                return;
            }
            float2 f = (float2)math.normalize(mv);
            float4 a = d.Armor[i];
            d.Armor[i] = new float4(a.x, a.y, f.x, f.y);
        }

        /// <summary>己方机器装配定向正面装甲（半角 &lt; 180°，区别于全向重甲）时，在瞄准/交火时刻朝向目标。O(1)。</summary>
        private static void FaceAttack(ref CombatData d, int i, double2 target)
        {
            if (i < 0 || i >= d.Count || d.Kind[i] != (byte)CombatUnitKind.Machine)
            {
                return;
            }
            float4 a = d.Armor[i];
            if (a.x <= 0f || a.y <= -1.5f)
            {
                return;
            }
            double2 to = target - d.Pos[i];
            if (math.lengthsq(to) <= 1e-8)
            {
                return;
            }
            float2 f = (float2)math.normalize(to);
            d.Armor[i] = new float4(a.x, a.y, f.x, f.y);
        }

        /// <summary>
        /// FG6-DEF-01（FGR-DEF-002“默认 360° 旋转，转速由组件决定”）：把单位的朝向（装甲朝向）朝 <paramref name="target"/> 转至多 <paramref name="maxDeg"/> 度。
        /// 返回转完后夹角是否在 <see cref="CombatConfig.TurretAimToleranceDeg"/> 以内（对准了）。O(1)，确定性（只用单精度向量旋转）。
        /// </summary>
        internal static bool TurnToward(ref CombatData d, int i, double2 target, float maxDeg)
        {
            double2 to = target - d.Pos[i];
            if (math.lengthsq(to) < 1e-12)
            {
                return true;
            }
            float2 want = math.normalize((float2)to);
            float4 a = d.Armor[i];
            float2 f = math.lengthsq(a.zw) > 1e-12f ? math.normalize(a.zw) : want;
            float cos = math.clamp(math.dot(f, want), -1f, 1f);
            float angle = math.degrees(math.acos(cos));
            float tol = d.Config.TurretAimToleranceDeg > 0f ? d.Config.TurretAimToleranceDeg : 6f;
            if (angle <= maxDeg || angle <= 1e-3f)
            {
                f = want;
                angle = 0f;
            }
            else
            {
                float side = f.x * want.y - f.y * want.x >= 0f ? 1f : -1f;
                float r = math.radians(maxDeg) * side;
                float cr = math.cos(r);
                float sr = math.sin(r);
                f = math.normalize(new float2(f.x * cr - f.y * sr, f.x * sr + f.y * cr));
                angle -= maxDeg;
            }
            d.Armor[i] = new float4(a.x, a.y, f.x, f.y);
            return angle <= tol;
        }

        /// <summary>瞄准线两段式（Demo 步进炮）。</summary>
        private static void StepTelegraph(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            int w = d.Weapon[i];
            if (w < 0 || w >= d.Weapons.Length || !d.Has(i, CombatUnitFlags.WeaponEnabled))
            {
                return;
            }
            CombatWeapon wp = d.Weapons[w];
            bool los = d.Has(i, CombatUnitFlags.NeedsLos);
            // FG9-FAC-02（FGR-FAC-008“架炮驻锄”）：开火前先放下驻锄；架设中被击退 / 冻结就回到未架设、重新计时（FG09 第 10 节负向）。
            if (DeployHold(ref d, ref grid, i, dt, wp, los))
            {
                return;
            }
            if (d.Secondary[i] > 0f)
            {
                float sec = d.Secondary[i] - dt;
                d.Secondary[i] = sec;
                if (sec > 0f)
                {
                    return;
                }
                int locked = FindTarget(ref d, ref grid, i, EngageRange(ref d, i, wp), los, wp.TargetMode);
                d.Cycle[i] = UnitCooldown(ref d, i, wp);
                if (locked >= 0 && InBlindSpot(ref d, i, locked))
                {
                    locked = -1; // FG9-FAC-02（“高抛曲射”）：目标贴进近距盲区，这一发打不到（瞄准线白亮）
                }
                if (locked >= 0)
                {
                    Cue(ref d, CombatEventKind.Telegraph, i, d.Id[locked], 0f, d.Pos[i], 2);
                    UnitAttack(ref d, i, locked, wp);
                }
                else
                {
                    Cue(ref d, CombatEventKind.Telegraph, i, 0, 0f, d.Pos[i], 1);
                }
                return;
            }
            float c = d.Cycle[i] - dt;
            d.Cycle[i] = c;
            if (c > 0f)
            {
                return;
            }
            int t = FindTarget(ref d, ref grid, i, EngageRange(ref d, i, wp), los, wp.TargetMode);
            if (t < 0 || InBlindSpot(ref d, i, t))
            {
                return; // FG9-FAC-02：最近的目标在近距盲区里——不瞄准（贴身就是应对）
            }
            if (SilentHold(ref d, i))
            {
                return; // FG9-FAC-01
            }
            d.Secondary[i] = wp.AimSeconds;
            Cue(ref d, CombatEventKind.Telegraph, i, d.Id[t], 0f, d.Pos[i], 0);
        }

        /// <summary>侦察（Demo 静默侦察机）：受威胁后撤 / 出生点附近摆动巡逻；按周期标记视线内最近的机器。</summary>
        private static void StepScout(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            int bp = d.BProfile[i];
            if (bp < 0 || bp >= d.Profiles.Length)
            {
                return;
            }
            CombatBehaviorProfile p = d.Profiles[bp];
            double2 pos = d.Pos[i];
            int nearest = FindTarget(ref d, ref grid, i, p.SenseRange, true, CombatTargetMode.Nearest);
            bool threat = nearest >= 0 && math.distance(pos, d.Pos[nearest]) <= p.FleeTrigger;
            double2 spawn = d.Home[i];
            if (threat)
            {
                double2 away = pos - d.Pos[nearest];
                if (math.lengthsq(away) > 0.0001)
                {
                    double2 proposed = pos + math.normalize(away) * (SlowedSpeed(ref d, i, p.Speed) * dt);
                    if (math.distance(proposed, spawn) <= p.Leash)
                    {
                        d.Pos[i] = MoveCollide(ref d, i, pos, proposed); d.PosEpoch++;
                    }
                }
            }
            else
            {
                CombatScalars s = d.Scalars[0];
                float phase = math.sin((float)s.Time * p.PatrolFreq);
                double2 patrol = spawn + new double2(phase * p.PatrolRadius, 0);
                double2 to = patrol - pos;
                if (math.lengthsq(to) > 0.01)
                {
                    double len = math.length(to);
                    d.Pos[i] = MoveCollide(ref d, i, pos, pos + to / len * math.min(SlowedSpeed(ref d, i, p.Speed) * dt, len)); d.PosEpoch++;
                }
            }

            float c = d.Cycle[i] - dt;
            d.Cycle[i] = c;
            if (c > 0f)
            {
                return;
            }
            d.Cycle[i] = p.CycleSeconds;
            if (nearest >= 0)
            {
                CombatScalars s2 = d.Scalars[0];
                d.MarkedUntil[nearest] = s2.Time + p.EffectSeconds;
                Gameplay(ref d, CombatEventKind.MachineMarked, nearest, d.Id[i], p.EffectSeconds, 0f, d.Pos[nearest], 0, 0);
                // EMG1-BUS-01：evt.marked 的宿主是标记器（侦察单位）自己的程序（阶段 1 敌人没有程序，读法 / 敌方程序在 FG19 第 7.5 节接上）。
                EmgUnitEvent(ref d, EmgEventKind.Marked, i, d.Id[nearest], p.EffectSeconds, 0f, 0, d.Pos[nearest]);
            }
            else
            {
                Gameplay(ref d, CombatEventKind.MarkMissed, i, 0, 0f, 0f, d.Pos[i], 0, 0);
            }
        }

        /// <summary>干扰（Demo 静默干扰机）：清掉半径内己方机器与友军身上的标记（不看视线）。开火另走驻守开火。</summary>
        private static void StepJammer(ref CombatData d, int i)
        {
            int bp = d.BProfile[i];
            if (bp < 0 || bp >= d.Profiles.Length)
            {
                return;
            }
            float r = d.Profiles[bp].EffectRange;
            double2 pos = d.Pos[i];
            double now = d.Scalars[0].Time;
            int n = d.Count;
            for (int k = 0; k < n; k++)
            {
                if (k == i || !d.IsAlive(k) || d.MarkedUntil[k] <= 0)
                {
                    continue;
                }
                if (math.distance(pos, d.Pos[k]) > r)
                {
                    continue;
                }
                bool wasActive = d.MarkedUntil[k] > now;
                d.MarkedUntil[k] = 0;
                if (d.Faction[k] == (byte)CombatFaction.Player && wasActive)
                {
                    Gameplay(ref d, CombatEventKind.MarkCleared, k, d.Id[i], 0f, 0f, d.Pos[k], 0, 0);
                }
            }
        }

        /// <summary>维修（Demo 铸造维修机）。</summary>
        private static void StepRepair(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            int bp = d.BProfile[i];
            if (bp < 0 || bp >= d.Profiles.Length)
            {
                return;
            }
            CombatBehaviorProfile p = d.Profiles[bp];
            p.Speed = SlowedSpeed(ref d, i, p.Speed); // FG2-FW-02：减速状态
            double2 pos = d.Pos[i];
            // 威胁：最近的敌对单位（不看视线），进入触发距离就后撤，本步不救援。
            int threat = FindTarget(ref d, ref grid, i, p.FleeTrigger, false, CombatTargetMode.Nearest);
            if (threat >= 0)
            {
                double2 away = pos - d.Pos[threat];
                if (math.lengthsq(away) > 0.0001)
                {
                    double2 proposed = pos + math.normalize(away) * (p.Speed * dt);
                    if (math.distance(proposed, d.Home[i]) <= p.Leash)
                    {
                        d.Pos[i] = MoveCollide(ref d, i, pos, proposed); d.PosEpoch++;
                    }
                }
                return;
            }
            // 救援目标：同阵营（含自己）血量百分比最低的存活单位；并列取先出现的（Demo 严格小于）。
            int lowest = -1;
            float lowestPct = float.MaxValue;
            int n = d.Count;
            byte myFaction = d.Faction[i];
            for (int k = 0; k < n; k++)
            {
                if (!d.IsAlive(k) || d.Faction[k] != myFaction || d.MaxHp[k] <= 0f)
                {
                    continue;
                }
                float pct = d.Hp[k] / d.MaxHp[k];
                if (pct < lowestPct)
                {
                    lowestPct = pct;
                    lowest = k;
                }
            }
            if (lowest < 0 || lowestPct >= 1f)
            {
                return;
            }
            double dist = math.distance(pos, d.Pos[lowest]);
            if (dist > p.EffectRange)
            {
                if (lowest != i)
                {
                    double2 to = d.Pos[lowest] - pos;
                    if (math.lengthsq(to) > 0.0001)
                    {
                        double len = math.length(to);
                        d.Pos[i] = MoveCollide(ref d, i, pos, pos + to / len * math.min(p.Speed * dt, len)); d.PosEpoch++;
                    }
                }
                return;
            }
            float c = d.Cycle[i] - dt;
            d.Cycle[i] = c;
            if (c > 0f)
            {
                return;
            }
            d.Cycle[i] = p.CycleSeconds;
            EmgRepairBegin(ref d, i, lowest, p.EffectAmount); // EMG1-TRIG-01：带程序的维修单位每次修复 = 一次出手（修复命中 evt.hit Code = 修复）
            Heal(ref d, lowest, p.EffectAmount, i);
            EmgShotEnd(ref d);
        }

        /// <summary>突袭者（FG06 原型）：扑向感知范围内的目标，进入射程开火；没有目标时朝目标点前进。每 0.5 游戏秒重选一次目标。</summary>
        private static void StepRaider(ref CombatData d, ref CombatGrid grid, int i, float dt)
        {
            // FG6-DEF-05：有攻城属性的突袭单位在攻城剧场里按职能 / 流场 / 破墙 / 撤退行动（原型突袭者照旧走下面的规则）。
            if (CombatSiegeLogic.UsesSiege(ref d, i))
            {
                CombatSiegeLogic.StepSiegeRaider(ref d, ref grid, i, dt);
                return;
            }
            int w = d.Weapon[i];
            int bp = d.BProfile[i];
            if (w < 0 || w >= d.Weapons.Length || bp < 0 || bp >= d.Profiles.Length)
            {
                if (d.Config.CrossFactionSeparation != 0 && d.Speed[i] > 0f)
                {
                    Separate(ref d, ref grid, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                }
                return;
            }
            CombatWeapon wp = d.Weapons[w];
            CombatBehaviorProfile p = d.Profiles[bp];
            p.Speed = SlowedSpeed(ref d, i, p.Speed); // FG2-FW-02：减速状态（FG11-FAC-01：含冲刺 / 前倾加速 / 极速态 / 停机）
            CombatCommand cmd = d.Cmd[i];
            int t = d.SlotOf(cmd.Target);
            float retarget = d.Secondary[i] - dt;
            // FG-GAP-223 审查修复：放弃追击（OcGiveUpChase 记 HasLast = RaiderGaveUp）后真等半秒再重选，不在下一步就选回同一个够不着的目标、再发一次寻路
            bool giveUpWait = cmd.Target == 0 && cmd.HasLast == RaiderGaveUp && retarget > 0f;
            if (!giveUpWait && (t < 0 || !d.IsAlive(t) || !IsTargetableForFoe(ref d, t) || retarget <= 0f))
            {
                if (cmd.HasLast == RaiderGaveUp)
                {
                    cmd.HasLast = 0;
                }
                // FG10-FAC-01（腐蚀蜂群“专门腐蚀建筑”）：带建筑偏好的单位先找感知范围内的己方建筑 / 炮塔，没有再按武器的选目标模式。
                t = p.StructPref > 0f ? FindStructureTarget(ref d, ref grid, i, p.SenseRange) : -1;
                if (t < 0)
                {
                    t = FindTarget(ref d, ref grid, i, p.SenseRange, false, wp.TargetMode);
                }
                if (t < 0 && cmd.Target != 0 && HasActiveNav(ref d) && d.NavSt[i] != (byte)CombatNavState.None)
                {
                    DropRoute(ref d, i); // FG-GAP-223：丢了目标——追击路线作废，从当前位置重要回目标点的路线
                    d.NavSt[i] = (byte)CombatNavState.NeedRoute;
                }
                cmd.Target = t >= 0 ? d.Id[t] : 0;
                retarget = 0.5f;
            }
            d.Secondary[i] = retarget;
            d.Cmd[i] = cmd;
            double2 pos = d.Pos[i];
            float c = d.Cycle[i] - dt;
            d.Cycle[i] = c;
            if (t < 0)
            {
                if (HasActiveNav(ref d))
                {
                    // FG0-ARCH-06：没有目标时沿寻路路线朝目标点前进（允许部分路线：堵死时走到最近处，攻城在 FG6-DEF-05）。
                    RaiderRouteMove(ref d, i, p.Speed, dt);
                }
                else
                {
                    MoveToward(ref d, i, pos, d.Home[i], p.Speed * dt, 0.5);
                }
                Separate(ref d, ref grid, i, p.Speed, dt);
                return;
            }
            double dist = math.distance(pos, d.Pos[t]);
            float engage = EngageRange(ref d, i, wp);
            // FG-GAP-223（FG11-FAC-01，照 EMGR-NAV-01 的攻击分支）：射程外、直线被地形挡住才寻路追击（路线跟目标、受阻看门狗）；直线通照旧直线逼近。
            if (dist > engage && HasActiveNav(ref d) && AttackNeedsRoute(ref d, i, pos, d.Pos[t], engage))
            {
                RaiderChaseRoute(ref d, i, ref cmd, pos, d.Pos[t], engage, p.Speed, dt);
                d.Cmd[i] = cmd;
                Separate(ref d, ref grid, i, p.Speed, dt);
                return;
            }
            if (HasActiveNav(ref d) && d.NavSt[i] != (byte)CombatNavState.None)
            {
                // 直线能打 / 能走：丢掉朝目标点或追击的旧路线（在等的结果按序号作废）；目标丢失后从当前位置重新要回目标点的路线。
                DropRoute(ref d, i);
                d.NavSt[i] = (byte)CombatNavState.NeedRoute;
            }
            if (dist > engage)
            {
                MoveToward(ref d, i, pos, d.Pos[t], p.Speed * dt, engage * 0.9);
                Separate(ref d, ref grid, i, p.Speed, dt);
                return;
            }
            if (d.Config.CrossFactionSeparation != 0)
            {
                Separate(ref d, ref grid, i, p.Speed, dt);
            }
            if (c > 0f)
            {
                return;
            }
            d.Cycle[i] = UnitCooldown(ref d, i, wp);
            UnitAttack(ref d, i, t, wp);
        }

        /// <summary>
        /// FG-GAP-223：敌方追击射程外、直线不通的目标——沿寻路路线逼近（终点 = 目标当前格，允许就近路线）；目标移出路线终点 2 格外或走到头仍不通就从当前位置重要；
        /// 受阻看门狗与移动命令共用（<see cref="NavStuckStrike"/>：先重寻一次，再受阻判“走不过去”→ 放弃这个目标、半秒后重新选）；寻路失败同样放弃这个目标（不贴墙发呆）。
        /// 路线状态与命令字段（HasLast / Stuck / ProgTimer / LastDist）都在快照里，不新增内核状态。
        /// </summary>
        private static void RaiderChaseRoute(ref CombatData d, int i, ref CombatCommand cmd, double2 pos, double2 target, float range, float speed, float dt)
        {
            var st = (CombatNavState)d.NavSt[i];
            bool fresh = st == CombatNavState.None || st == CombatNavState.NeedRoute;
            if (!fresh && st == CombatNavState.Following && AttackRouteStale(ref d, i, target, range))
            {
                fresh = true; // 沿着的是朝目标点的旧路线，或目标已离开路线终点
            }
            if (fresh)
            {
                cmd.Pos = target;
                EmitNavRequest(ref d, i, CellOf(target), (byte)NavRequestFlags.AllowPartial);
                cmd.HasLast = 0;
                cmd.Stuck = 0;
                cmd.ProgTimer = d.Config.ProgressInterval;
                if (d.RouteLen[i] > 0)
                {
                    FollowRoute(ref d, i, speed, dt);
                }
                return;
            }
            if (st == CombatNavState.Awaiting)
            {
                if (d.RouteLen[i] > 0)
                {
                    FollowRoute(ref d, i, speed, dt);
                }
                return;
            }
            if (st == CombatNavState.Failed)
            {
                OcGiveUpChase(ref d, i, ref cmd); // 寻路失败：放弃这个目标，不贴墙站桩
                return;
            }
            if (d.RouteIdx[i] >= d.RouteLen[i] - 1 && math.distancesq(pos, d.RouteEnd[i]) <= 0.25)
            {
                d.NavSt[i] = (byte)CombatNavState.NeedRoute; // 走到头仍在射程外且直线不通：下一步从这里重要
                return;
            }
            FollowRoute(ref d, i, speed, dt);
            cmd.Pos = target;
            cmd.ProgTimer -= dt;
            if (cmd.ProgTimer > 0f)
            {
                return;
            }
            cmd.ProgTimer = d.Config.ProgressInterval;
            if (NavStuckStrike(ref d, i, ref cmd, pos))
            {
                OcGiveUpChase(ref d, i, ref cmd);
            }
        }

        /// <summary>突袭者放弃追击后的等待记号（<see cref="CombatCommand.HasLast"/> 在没有目标时不用作进展记号；快照里已有这个字节，不升 FormatVersion）。</summary>
        internal const byte RaiderGaveUp = 2;

        private static void OcGiveUpChase(ref CombatData d, int i, ref CombatCommand cmd)
        {
            DropRoute(ref d, i);
            d.NavSt[i] = (byte)CombatNavState.NeedRoute;
            cmd.Target = 0;
            cmd.HasLast = RaiderGaveUp;
            cmd.Stuck = 0;
            d.Secondary[i] = 0.5f; // 半秒后重新选目标（够不着的同一个目标会被重新选中，再走一遍寻路）
        }

        private static void MoveToward(ref CombatData d, int i, double2 pos, double2 target, double stepLen, double stopAt)
        {
            double2 to = target - pos;
            double len = math.length(to);
            if (len <= stopAt || len < 1e-6)
            {
                return;
            }
            d.Pos[i] = MoveCollide(ref d, i, pos, pos + to / len * math.min(stepLen, len - stopAt)); d.PosEpoch++;
        }

        /// <summary>单位主动攻击（驻守开火 / 瞄准线 / 突袭者 / 炮塔）：弹体武器生成弹体，其余即时命中。</summary>
        internal static void UnitAttack(ref CombatData d, int i, int t, in CombatWeapon wp)
        {
            UnitAttackCore(ref d, i, t, wp);
            EmgShotEnd(ref d); // EMG1-BUS-01：本次出手的宿主上下文到此为止
        }

        private static void UnitAttackCore(ref CombatData d, int i, int t, in CombatWeapon wp)
        {
            // FG9-FAC-01（FGR-FAC-008“移动或开火时展开现形”、① 专属行为 ≥ 0.8 秒预警）：带潜伏参数的敌方单位不会从潜伏里直接出手——
            // 潜伏中要开火 → 这一次只现形（开始展桅预警），预警（RevealSeconds）没结束之前也不出手。伏击 / 驻守 / 瞄准线三条路径选定目标时已经先查过；
            // 突袭者（含行进拦截的就地交战）与攻城单位走到这里才第一次查（调用方已重置冷却：预警结束后的下一个冷却点再出手）。没有潜伏参数的单位 O(1) 直接放行。
            // EMG4-LOOT-01 修复轮 1：带潜伏参数的己方单位（吸波伪装罩 / 被劫持的潜伏型敌机）同一道门槛（规则与敌方一致）；没有行为参数 O(1) 放行
            if (d.BProfile[i] >= 0 && SilentHold(ref d, i))
            {
                return;
            }
            // FG10-FAC-01：喷淋 / 枢轴喷灌 / 自爆单位的武器列描述的是专属攻击（澄净阶段结算，有预警），普通开火路径不出手（否则会在预警之外多打一发）。
            // EMG4-LOOT-01 修复轮 1：己方炮塔装环形喷淋架（枢轴喷灌）同样由澄净阶段结算，普通开火不出手
            if (d.BProfile[i] >= 0 && ClarityOwnsAttackFor(ref d, i))
            {
                return;
            }
            // FG2-FW-02：与编队攻击 / 直控同一道开火门槛（格斗 / 力场的触及、过热迟滞）与同一份积热——驻守开火的炮塔也不例外。
            // FG13-FAC-01（FGR-FAC-008 ① 灭活光束预瞄线 ≥ 0.8 秒）：带光束参数的单位第一次瞄上这个目标只拉预瞄线，到点后的下一次出手才放光束；没有白潮记录 O(1)
            if (d.Fleets.Length > 0 && FlHoldBeam(ref d, i, t))
            {
                return;
            }
            if (PreFireGate(ref d, i, t, wp) != CombatFireResult.Ok)
            {
                return;
            }
            FaceAttack(ref d, i, d.Pos[t]);
            EmgShotBegin(ref d, i, t, wp); // EMG1-BUS-01：一次出手（evt.fire；带程序的武器开一条因果链）
            OcOnFired(ref d, i); // FG11-FAC-01：蓄热连射积热（没有超频记录 O(1)）
            FlOnFired(ref d, i, t); // FG13-FAC-01：灭活光束扫过的格变成灭活焦土（没有白潮记录 O(1)）
            SilentNoteFired(ref d, i); // FG9-FAC-01：开火即暴露（EMG4-LOOT-01：己方潜伏单位同样；没有行为参数 O(1) 返回）
            if (d.Faction[i] != (byte)CombatFaction.Hostile && wp.Mode != CombatWeaponMode.Projectile && !EmgFlightOn(wp) && TryReflectInstant(ref d, i, t, wp.Damage, wp))
            {
                CombatCounters rc = d.Counters[0];
                rc.ShotsFired++;
                d.Counters[0] = rc;
                AddShotHeat(ref d, i, wp);
                return; // FG9-FAC-01：炮塔的射弹打进偏折场，被反弹
            }
            if (d.Faction[i] == (byte)CombatFaction.Hostile)
            {
                // FG6-DEF-01（FGR-DEF-003“正在破坏建筑的敌人”）：敌方单位这一发打的是己方建筑（炮塔 / 结构单位）就置位，打别的就清掉。
                byte tk = d.Kind[t];
                d.Set(i, CombatUnitFlags.SiegeAttack, d.Faction[t] == (byte)CombatFaction.Player
                                                       && (tk == (byte)CombatUnitKind.Turret || tk == (byte)CombatUnitKind.Structure));
            }
            CombatCounters c = d.Counters[0];
            c.ShotsFired++;
            d.Counters[0] = c;
            AddShotHeat(ref d, i, wp);
            if (wp.FieldPort != 0)
            {
                EmgWeaponField(ref d, i, t, wp); // EMG2-FLD-01 修复轮：部件场与机器同一入口（任何投送方式都续期，电晕炮塔同样展开）
            }
            if (wp.Mode == CombatWeaponMode.Projectile)
            {
                SpawnProjectile(ref d, i, t, d.Weapon[i], wp);
                return;
            }
            if (EmgFlightOn(wp))
            {
                // EMG1-TRIG-01（ADR ③）：程序需要飞行——原来“当场结算”的这一下改为生成一发弹体（命中时按同一套结算），不改 Mode。
                if (!d.Has(i, CombatUnitFlags.SilentFire))
                {
                    Cue(ref d, d.Faction[i] == (byte)CombatFaction.Hostile ? CombatEventKind.EnemyFired : CombatEventKind.Fired, i, d.Id[t], 0f, d.Pos[i], 0);
                }
                EmgFireFlight(ref d, i, t, d.Weapon[i], wp, EmgProjFlags.NoNamed); // DEBT-EMG1TRIG01-05：驻守 / 炮塔入口，命中不发具名反应（同下面 DeliverInstant(…, false)）
                if (wp.Reading.EscortDrones > 0)
                {
                    LaunchDrones(ref d, i, wp, wp.Reading.EscortDrones);
                }
                return;
            }
            if (EmgInstantCovered(ref d, i, t, wp, d.EmgEntParams[0].KineticProjectile))
            {
                // EMG1-TRIG-01：残骸挡在线段上，这一击被吸收（地点没有残骸时 O(1) 跳过）；开火提示照常。
                if (!d.Has(i, CombatUnitFlags.SilentFire))
                {
                    Cue(ref d, d.Faction[i] == (byte)CombatFaction.Hostile ? CombatEventKind.EnemyFired : CombatEventKind.Fired, i, d.Id[t], 0f, d.Pos[i], 0);
                }
                return;
            }
            if (wp.Reading.Carrier != CombatCarrier.Projectile || wp.Reading.HasFirmwareReading)
            {
                // FG2-FW-02：带载体 / 读法的即时武器（炮塔用的推铲、带固件的炮塔）走与机器开火同一套投送。
                DeliverInstant(ref d, i, t, wp, false);
                return;
            }
            if (!d.Has(i, CombatUnitFlags.SilentFire))
            {
                Cue(ref d, d.Faction[i] == (byte)CombatFaction.Hostile ? CombatEventKind.EnemyFired : CombatEventKind.Fired, i, d.Id[t], 0f, d.Pos[i], 0);
            }
            if (DamageUnit(ref d, t, wp.Damage, i))
            {
                // FG2-VFX-02：敌人（或任何没有载体读法的即时武器）贴身打到装着尖刺外装的单位——反伤（远处的即时命中不算近战，ReflectMelee 按触及判定）。
                ReflectMelee(ref d, i, t, wp.Damage);
            }
        }

        private static void SpawnProjectile(ref CombatData d, int i, int t, int weapon, in CombatWeapon wp)
        {
            if (d.Projectiles.Length >= d.Config.ProjectileCapacity)
            {
                CombatCounters cr = d.Counters[0];
                cr.ProjectilesRefused++;
                d.Counters[0] = cr;
                return;
            }
            double2 from = d.Pos[i];
            double2 to = d.Pos[t] - from;
            float2 dir = math.lengthsq(to) > 1e-12 ? (float2)math.normalize(to) : new float2(0f, 1f);
            // 起点放在开火者半径外，免得刚出膛就擦到自己一侧的单位。
            double2 start = from + (double2)(dir * (d.Radius[i] + wp.ProjectileRadius));
            // EMG1-KRN-01（ADR ③ / ⑨）：稳定 Id；带程序的武器发出的是 0 代根载荷（根节点），并开一条新的因果链。程序表为空时只多发一个号（不进状态哈希）。
            EmgScalars es = d.EmgS[0];
            int prog = EmgShotProg(ref d, wp.Program); // EMG3-META-01：反转选中的树
            int id = es.NextProjId++;
            // EMG1-BUS-01：这一发的链就是本次出手开的那条（EmgShotBegin 已发号，evt.fire 与弹体同链）；不在出手上下文里生成的才另开。
            bool opened = prog >= 0 && !(d.EmgCtx.Prog == prog && d.EmgCtx.Chain > 0);
            int chain = prog < 0 ? 0 : opened ? es.NextChain++ : d.EmgCtx.Chain;
            d.EmgS[0] = es;
            if (opened)
            {
                EmgChainLog(ref d, EmgChainNode.Shot, chain, 0, 0, d.Id[i], from); // EMG1-CHAIN-01
            }
            var pr = new CombatProjectile
            {
                Id = id,
                Prog = prog,
                Chain = chain,
                Pos = start,
                Prev = start,
                Vel = dir * wp.ProjectileSpeed,
                Owner = d.Id[i],
                Weapon = weapon,
                Damage = wp.Damage,
                Radius = wp.ProjectileRadius,
                Life = wp.ProjectileLife > 0f ? wp.ProjectileLife : (wp.Range * 1.25f) / math.max(0.01f, wp.ProjectileSpeed),
                Faction = (CombatFaction)d.Faction[i],
            };
            if (prog >= 0)
            {
                // EMG4-CLEAN-01（FGR-EMG-019 第 3 点）：弹体武器（炮塔 / 重炮）同样按根节点的弹道修饰写弹体（与 EmgTrySpawnFlight 同一入口），读法换声明轨、不再读 readFields
                EmgInitFlight(ref d, ref pr, d.Pos[t], d.Id[t], true);
            }
            d.Projectiles.Add(pr);
            CombatCounters c = d.Counters[0];
            c.ProjectilesSpawned++;
            d.Counters[0] = c;
        }

        // ─────────────────────────────── 开火与结算 ───────────────────────────────

        /// <summary>
        /// 直控点击的开火入口：非重炮武器一次点击一发（Demo 语义，没有出手间隔）；带蓄力读法（出手间隔倍率 &gt; 1，电容蓄力）的武器
        /// 要等上一发之后蓄满（基础出手间隔 × 倍率）才能再点出——否则直控会白拿“单发伤害 ×”而不付“出手间隔 ×”。重炮的冷却在 <see cref="FireCannon"/>。
        /// </summary>
        public static CombatFireResult FireDirect(ref CombatData d, int a, int t)
        {
            if (a >= 0 && a < d.Count && d.IsAlive(a))
            {
                int w = d.Weapon[a];
                if (w >= 0 && w < d.Weapons.Length)
                {
                    CombatWeapon wp = d.Weapons[w];
                    if (wp.Mode != CombatWeaponMode.Cannon && IsCharged(wp) && d.Scalars[0].Time < d.NextFireAt[a])
                    {
                        return CombatFireResult.Cooldown;
                    }
                }
            }
            return FireAt(ref d, a, t);
        }

        /// <summary>
        /// 己方一次开火尝试（编队攻击命令与直控点击的唯一结算入口；Demo FracturedCityRegion / FoundryOutpostRegion.TryAttackEnemy + CannonCombat.TryFire 逐条翻译）：
        /// 目标检查 → 重炮两段式（过热迟滞、冷却、1 秒瞄准线、积热、熔穿过载穿甲）或普通武器（正面装甲减伤、侧后加成、标记、标记跳转）。
        /// </summary>
        public static CombatFireResult FireAt(ref CombatData d, int a, int t)
        {
            CombatFireResult r = FireAtCore(ref d, a, t);
            EmgShotEnd(ref d); // EMG1-BUS-01：本次出手的宿主上下文到此为止（含重炮）
            if ((r == CombatFireResult.Ok || r == CombatFireResult.Launched || r == CombatFireResult.Covered) && d.BProfile[a] >= 0)
            {
                SilentNoteFired(ref d, a); // EMG4-LOOT-01 修复轮 1（FGR-FAC-008“开火即现形”）：己方潜伏单位开火后静止计时清零
            }
            return r;
        }

        /// <summary>
        /// EMG1-FW-01（DEBT-EMG1TRIG01-03；FG19A comp_repairbeam：prop.integrity modify 修复友军）：修复出口的一次出手——目标是己方单位（不是自己）、在射程内：
        /// 出手宿主 PFlags = Heal、HitCode = 修复（与内核维修行为同一个 <see cref="EmgRepairBegin"/>），修复量 = 武器伤害字段（热更层按 emg.repair.hp_per_shot × 声明幅度写）；
        /// 程序需要飞行（SpawnFlight）时发一发治疗根弹体（只碰己方），否则当场修复。修复命中发 evt.hit Code = 修复，触发器放出的子载荷是治疗子弹药。
        /// 节奏由攻击命令的出手间隔给（与普通即时武器一样，直控点击一次一发）。
        /// </summary>
        private static CombatFireResult RepairFire(ref CombatData d, int a, int t, int w)
        {
            if (w < 0 || w >= d.Weapons.Length)
            {
                return CombatFireResult.NoWeapon;
            }
            CombatWeapon wp = d.Weapons[w];
            if (IsImmobile(ref d, a))
            {
                return ImmobileFire(ref d, a); // 审查修复（第 1 轮）：与普通武器同一门槛，冻住时不能修复出手
            }
            if (t == a || d.Faction[t] != d.Faction[a] || d.MaxHp[t] <= 0f)
            {
                return CombatFireResult.NotFriendly;
            }
            if (math.distance(d.Pos[a], d.Pos[t]) > wp.Range + d.Radius[a] + d.Radius[t])
            {
                return CombatFireResult.OutOfRange;
            }
            float amount = math.max(0f, wp.Damage);
            CombatCounters c = d.Counters[0];
            c.ShotsFired++;
            d.Counters[0] = c;
            EmgRepairBegin(ref d, a, t, amount);
            if (EmgFlightOn(wp))
            {
                EmgFireFlight(ref d, a, t, w, wp, EmgProjFlags.Heal);
                EmgShotEnd(ref d);
                return CombatFireResult.Launched;
            }
            Heal(ref d, t, amount, a);
            EmgShotEnd(ref d);
            return CombatFireResult.Ok;
        }

        private static CombatFireResult FireAtCore(ref CombatData d, int a, int t)
        {
            if (a < 0 || a >= d.Count)
            {
                return CombatFireResult.NoAttacker;
            }
            if (!d.IsAlive(a))
            {
                return CombatFireResult.AttackerDead;
            }
            if (t < 0 || t >= d.Count)
            {
                return CombatFireResult.TargetMissing;
            }
            if (!d.IsAlive(t))
            {
                return CombatFireResult.TargetDead;
            }
            int wr = d.Weapon[a];
            if (wr >= 0 && wr < d.Weapons.Length && d.Weapons[wr].HasOutput == CombatConst.OutputRepair && d.Weapons[wr].Mode != CombatWeaponMode.Cannon)
            {
                return RepairFire(ref d, a, t, wr); // EMG1-FW-01（DEBT-EMG1TRIG01-03）：修复出口对友军出手
            }
            if (!d.Has(t, CombatUnitFlags.Targetable) || d.Faction[t] == d.Faction[a])
            {
                return CombatFireResult.NotHostile;
            }
            if (d.Has(t, CombatUnitFlags.Stealthed) || IsUnitBuried(ref d, t))
            {
                return CombatFireResult.Hidden; // FG9-FAC-01 / 掘进潜地：不能被敌方单体锁定
            }
            if (d.Has(t, CombatUnitFlags.AreaOnly))
            {
                return CombatFireResult.AreaOnly; // FG9-FAC-02：子母雷只能被范围伤害 / 牵引引爆
            }
            int w = d.Weapon[a];
            if (w < 0 || w >= d.Weapons.Length)
            {
                return CombatFireResult.NoWeapon;
            }
            if ((IsAir(ref d, t) && !CanHitAir(ref d, a)) || (IsAir(ref d, a) && !IsAir(ref d, t) && !CanHitGroundFromAir(ref d, a)))
            {
                return CombatFireResult.CannotHitAir; // FG10-FAC-01 / 飞行车体：格斗/力场/布区打不到空中；飞行装近战格斗也打不到地面
            }
            if (d.BProfile[a] >= 0)
            {
                // EMG4-LOOT-01 修复轮 1（FGR-FAC-008 / 009，规则与敌方版本一致）：带行为参数的单位（装吸波伪装罩 / 驻锄曲射炮的己方机器）出手前的同一道门槛——
                // 潜伏中开火先现形、预警满 RevealSeconds 才出手；带架设参数的先放下驻锄（架设中报“瞄准中”），目标贴进高抛近距盲区打不到。没有行为参数 O(1) 跳过。
                if (SilentHold(ref d, a))
                {
                    return CombatFireResult.StillAiming;
                }
                CombatFireResult deploy = PlayerDeployGate(ref d, a, t);
                if (deploy != CombatFireResult.Ok)
                {
                    return deploy;
                }
            }
            CombatWeapon wp = d.Weapons[w];
            if (wp.Mode == CombatWeaponMode.Cannon)
            {
                return FireCannon(ref d, a, t, wp);
            }
            if (wp.HasOutput == 0)
            {
                return CombatFireResult.NoCombatOutput;
            }

            CombatFireResult gate = PreFireGate(ref d, a, t, wp);
            if (gate != CombatFireResult.Ok)
            {
                return gate;
            }

            CombatCounters c = d.Counters[0];
            c.ShotsFired++;
            d.Counters[0] = c;
            RawFired(ref d, a, t);
            EmgShotBegin(ref d, a, t, wp); // EMG1-BUS-01：一次出手（evt.fire；过热事件随后继承这条链）
            OcOnFired(ref d, a); // FG11-FAC-01：蓄热连射（玩家装蓄热连射枪同一规则）
            AddShotHeat(ref d, a, wp);
            if (wp.Mode != CombatWeaponMode.Projectile && !EmgFlightOn(wp) && TryReflectInstant(ref d, a, t, wp.Damage, wp))
            {
                if (IsCharged(wp))
                {
                    d.NextFireAt[a] = d.Scalars[0].Time + UnitCooldown(ref d, a, wp);
                }
                return CombatFireResult.Ok; // FG9-FAC-01：射弹载体打进偏折场，被反弹回开火者
            }
            if (d.Kind[a] == (byte)CombatUnitKind.Turret)
            {
                // FG6-DEF-01（FGR-DEF-005）：被接入的炮塔由玩家亲自瞄准开火——炮口朝向跟着这一发转过去（画面读它）。
                TurnToward(ref d, a, d.Pos[t], 360f);
            }
            else
            {
                FaceAttack(ref d, a, d.Pos[t]);
            }
            // FG2-E2E-01（FG-GAP-043）：引信类固件的弹迹与炮口装定闪光（弹体武器只闪光，弹体自己飞）。
            PushTrace(ref d, a, t, wp, wp.Mode == CombatWeaponMode.Projectile || EmgFlightOn(wp));
            if (IsCharged(wp))
            {
                // FG2-FW-02：蓄力读法（出手间隔倍率 > 1）记下这一发之后多久才蓄满；直控点击按它拦（FireDirect），编队攻击的冷却本身已乘同一倍率。
                d.NextFireAt[a] = d.Scalars[0].Time + UnitCooldown(ref d, a, wp);
            }

            if (wp.FieldPort != 0)
            {
                EmgWeaponField(ref d, a, t, wp); // EMG2-FLD-01：部件声明的场（电晕场 fld.corona）随每次出手续期——放在投送分支之前，弹体 / 飞行武器同样生效
            }
            if (wp.Mode == CombatWeaponMode.Projectile)
            {
                // 弹体武器：护甲 / 侧后在命中那一刻按飞行方向结算（弹道唯一真相在内核）；读法在命中时结算。
                SpawnProjectile(ref d, a, t, w, wp);
                if (wp.Reading.EscortDrones > 0)
                {
                    LaunchDrones(ref d, a, wp, wp.Reading.EscortDrones);
                }
                return CombatFireResult.Ok;
            }

            if (EmgFlightOn(wp))
            {
                // EMG1-TRIG-01（ADR ③）：SpawnFlight——这一下生成飞行弹体，开火结果报“已发射”，击毁在命中致死时回报。
                Cue(ref d, CombatEventKind.Fired, a, d.Id[t], 0f, d.Pos[t], 0);
                EmgFireFlight(ref d, a, t, w, wp, EmgProjFlags.None);
                if (wp.Reading.EscortDrones > 0)
                {
                    LaunchDrones(ref d, a, wp, wp.Reading.EscortDrones);
                }
                return CombatFireResult.Launched;
            }
            if (EmgInstantCovered(ref d, a, t, wp, d.EmgEntParams[0].KineticProjectile))
            {
                // EMG1-TRIG-01：开了火（照常有开火提示），被残骸挡下；EMG1-ENT-01（DEBT-EMG1TRIG01-02）：结果码 = 被掩体挡下，热更层写“被掩体挡下”而不是“命中”。
                Cue(ref d, CombatEventKind.Fired, a, d.Id[t], 0f, d.Pos[t], 0);
                return CombatFireResult.Covered;
            }
            // FG2-FW-02：载体投送 + 读法（射弹 / 格斗 / 无人机 / 力场 / 布区）；没有读法的射弹载体与 Demo 逐字同一结算（正面装甲、侧后、标记、标记跳转）。
            return DeliverInstant(ref d, a, t, wp, true);
        }

        private static CombatFireResult FireCannon(ref CombatData d, int a, int t, in CombatWeapon wp)
        {
            double now = d.Scalars[0].Time;
            if (IsImmobile(ref d, a))
            {
                d.AimReadyAt[a] = 0;
                return ImmobileFire(ref d, a); // FG10-FAC-01：冻住时不能瞄准 / 开火
            }
            if (d.Has(a, CombatUnitFlags.Overheated))
            {
                if (d.Heat[a] > wp.RecoverBelow)
                {
                    return CombatFireResult.Overheated;
                }
                d.Set(a, CombatUnitFlags.Overheated, false);
            }
            if (now < d.NextFireAt[a])
            {
                return CombatFireResult.Cooldown;
            }
            // FG6-DEF-01 审查修复（FGR-DEF-004 / FGT-DEF-001“补给不足停火”）：每发要补给的重炮（接入的重型炮塔装了流体类固件，保留两段式）
            // 与非重炮同一道补给门槛——存量不够一发时不瞄准、不开火、不积热（瞄准到一半断供也作废这次瞄准）。机器的重炮每发补给 = 0，不受影响。
            if (!HasAmmoFor(ref d, a, wp))
            {
                d.AimReadyAt[a] = 0;
                return CombatFireResult.NoAmmo;
            }
            if (d.AimReadyAt[a] <= 0)
            {
                FaceAttack(ref d, a, d.Pos[t]);
                d.AimReadyAt[a] = now + wp.AimSeconds;
                Cue(ref d, CombatEventKind.CannonCharge, a, d.Id[t], 0f, d.Pos[a], 0);
                return CombatFireResult.StillAiming;
            }
            if (now < d.AimReadyAt[a])
            {
                FaceAttack(ref d, a, d.Pos[t]);
                return CombatFireResult.StillAiming;
            }
            if (!d.IsAlive(t))
            {
                d.AimReadyAt[a] = 0;
                return CombatFireResult.TargetDead;
            }
            FaceAttack(ref d, a, d.Pos[t]);
            d.AimReadyAt[a] = 0;
            d.NextFireAt[a] = now + UnitCooldown(ref d, a, wp);
            ConsumeShotAmmo(ref d, a, wp); // FG6-DEF-01 审查修复：真的开火这一刻扣一发补给（与 AddShotHeat 同一口径）
            EmgShotBegin(ref d, a, t, wp); // EMG1-BUS-01：重炮真的开火这一刻（瞄准阶段不算出手）
            OcOnFired(ref d, a); // FG11-FAC-01
            // FG1-SIG-03：门控反应（信号带进来的核心固件）发动过一次后就被压住，直到热更层按冷却重新下发武器参数。
            bool overload = wp.Reaction == CombatReaction.MeltOverload && !d.Has(a, CombatUnitFlags.ReactionSpent);
            float heat = d.Heat[a] + ShotHeat(ref d, a, wp) + (overload ? wp.OverloadExtraHeat : 0f); // EMG3-CHS-02：取水不计写水 / 冷却液的那份
            d.Heat[a] = heat;
            CombatCounters c = d.Counters[0];
            c.ShotsFired++;
            d.Counters[0] = c;
            RawFired(ref d, a, t);
            Cue(ref d, CombatEventKind.CannonFire, a, d.Id[t], 0f, d.Pos[t], 0);
            PushTrace(ref d, a, t, wp, EmgFlightOn(wp)); // FG2-E2E-01（FG-GAP-043）；EMG1-TRIG-01：SpawnFlight 重炮只闪光，弹体自己飞
            // EMG2-REACT-01（FG19B §4.1 A2）：开火这一刻只计开火者代价 cost.heat（OverloadExtraHeat = cost − 被取代的指令表值热量）；
            // 熔穿过载本身是 P03 命中规则（溅出熔融金属 + 目标熔穿），在命中时结算、计数与发动（EmgMeltOverloadHit），开火时不再发反应事件。
            if (heat >= OverheatAtOf(ref d, a, wp)) // FG11-FAC-01：高温辐射区内热量上限 -25%
            {
                d.Set(a, CombatUnitFlags.Overheated, true);
                Cue(ref d, CombatEventKind.Overheat, a, 0, heat, d.Pos[a], 0);
                EmgOnOverheat(ref d, a, heat); // EMG1-BUS-01：evt.overheat
            }
            // EMG4-CLEAN-01 修复轮 2（审查 P1，FG-GAP-207 / 208）：当场结算的重炮同样按出手放行位把根节点条件 / 随机下游的读法行补到读法副本上（与 DeliverInstant 同口径；没有元程序 O(1)）
            CombatWeapon gw = wp;
            int cprog = EmgShotProg(ref d, wp.Program);
            if (cprog >= 0)
            {
                EmgGatedReading(ref d, cprog, EmgCondAllow(ref d, cprog, 0, EmgEventKind.Fire, a, t, d.EmgCtx.Chain, -1), ref gw.Reading);
            }
            if (EmgFlightOn(wp))
            {
                // EMG1-TRIG-01（ADR ③）：重炮 + 需要飞行的程序：瞄准阶段与熔穿过载（积热 / 反应）照常，真开火这一下生成重型弹体，过载的穿甲在命中时加。
                EmgFireFlight(ref d, a, t, d.Weapon[a], wp, overload ? EmgProjFlags.Overload : EmgProjFlags.None); // 弹体命中时另按命中那一刻放行（EmgFlightHit）
                if (gw.Reading.EscortDrones > 0)
                {
                    LaunchDrones(ref d, a, gw, gw.Reading.EscortDrones);
                }
                return CombatFireResult.Launched;
            }
            if (TryReflectInstant(ref d, a, t, wp.Damage, wp))
            {
                return CombatFireResult.Ok; // FG9-FAC-01：重炮打进偏折场，被反弹回开火者
            }
            if (EmgInstantCovered(ref d, a, t, wp, d.EmgEntParams[0].KineticHeavy))
            {
                return CombatFireResult.Covered; // EMG1-TRIG-01：残骸挡下（EMG1-ENT-01：重炮单次动能按重型系数，够了崩出破片）
            }
            // 基础伤害不受过载影响；过载只改积热与穿甲（Demo CannonCombat 类注释）。FG2-FW-02：固件读法（穿甲、伤害倍率、增幅……）同一处结算。
            float pierce = 0f; // EMG2-REACT-01：熔穿过载旧“本发额外穿甲 +30%”退役（FG19B P03，预期差异）；PierceBonus 字段保留只为快照不变
            bool wasMarked = d.MarkedUntil[t] > now;
            double2 hitPos = d.Pos[t];
            float damage = StrikeDamage(ref d, a, t, gw.Damage, gw.Reading, d.Pos[a], true, pierce);
            if (!DamageUnit(ref d, t, damage, a))
            {
                return CombatFireResult.Invulnerable;
            }
            CannonReadingHit(ref d, a, t, hitPos, damage, gw, wasMarked);
            if (gw.Reading.EscortDrones > 0)
            {
                LaunchDrones(ref d, a, gw, gw.Reading.EscortDrones);
            }
            return CombatFireResult.Ok;
        }

        /// <summary>命中方向是否落在目标的正面装甲锥内（Demo FoundryOutpostRegion.IsFrontalHit；贴脸算正面）。</summary>
        public static bool IsFrontalArmored(ref CombatData d, int t, double2 attackerPos)
        {
            float4 ar = d.Armor[t];
            if (ar.x <= 0f || ArmorOf(ref d, t) <= 0f) // EMG2-PHS-01：破甲 / 熔穿期间装甲失效
            {
                return false;
            }
            double2 toA = attackerPos - d.Pos[t];
            if (math.lengthsq(toA) < 1e-6)
            {
                return true;
            }
            float cos = math.dot(new float2(ar.z, ar.w), (float2)math.normalize(toA));
            return cos >= ar.y;
        }

        /// <summary>侧后命中加成（Demo 主核心阶段二“侧后 +20%”：不在正面锥内 = 侧后；贴脸算正面）。</summary>
        public static float BackMultiplier(ref CombatData d, int t, double2 attackerPos)
        {
            float bonus = d.BackHit[t];
            if (bonus <= 0f)
            {
                return 1f;
            }
            float4 ar = d.Armor[t];
            double2 toA = attackerPos - d.Pos[t];
            if (math.lengthsq(toA) < 1e-6)
            {
                return 1f;
            }
            float cos = math.dot(new float2(ar.z, ar.w), (float2)math.normalize(toA));
            return cos < ar.y ? 1f + bonus : 1f;
        }

        /// <summary>
        /// FG1-SIG-03（FGR-SIG-033）：具名反应真正发动了一次。发不丢的玩法事件（核心固件冷却、暴露按它结算，不受提示事件每步上限影响）；
        /// 这台单位的反应若来自信号带进来的核心固件（<see cref="CombatUnitFlags.ReactionGated"/>），当场压住（<see cref="CombatUnitFlags.ReactionSpent"/>），
        /// 事件被顺延处理的那几步里也不会再发动。
        /// </summary>
        private static void ReactionFired(ref CombatData d, int a, int t, CombatReaction reaction)
        {
            bool gated = d.Has(a, CombatUnitFlags.ReactionGated);
            if (gated)
            {
                d.Set(a, CombatUnitFlags.ReactionSpent, true);
            }
            Gameplay(ref d, CombatEventKind.ReactionFired, a, d.Id[t], 0f, 0f, d.Pos[t], (byte)reaction, (byte)(gated ? 1 : 0));
        }

        /// <summary>
        /// FG1-SIG-06（FGR-SIG-061）：开火的单位带 <see cref="CombatUnitFlags.RawGated"/>（接入口里插着信号裸跑的未破解常规固件、计次间隔已过）时，
        /// 这一发算一次“发动”：当场置 <see cref="CombatUnitFlags.RawSpent"/>（等热更层按间隔重新下发之前不再计），发不丢的玩法事件。O(1)，只有被接入的那一台可能带这个标志。
        /// </summary>
        private static void RawFired(ref CombatData d, int a, int t)
        {
            if (!d.Has(a, CombatUnitFlags.RawGated) || d.Has(a, CombatUnitFlags.RawSpent))
            {
                return;
            }
            d.Set(a, CombatUnitFlags.RawSpent, true);
            Gameplay(ref d, CombatEventKind.RawFirmwareFired, a, d.Id[t], 0f, 0f, d.Pos[t], 0, 0);
        }

        /// <summary>唯一扣血入口。血量在热更层的单位只发伤害请求（护甲 / 加成已算好），其余在内核扣血、按需报告、归零即阵亡。</summary>
        public static bool DamageUnit(ref CombatData d, int t, float damage, int attacker)
        {
            if (!d.IsAlive(t) || d.Has(t, CombatUnitFlags.Invulnerable))
            {
                return false;
            }
            if (d.Has(t, CombatUnitFlags.Stealthed))
            {
                RevealSlot(ref d, t); // FG9-FAC-01：潜伏中被范围伤害命中——立即现形，并照常结算伤害
            }
            // FG2-FW-02：易伤状态（冻结等）统一在这里乘上——任何来源的伤害都吃。
            damage = math.max(0f, damage) * VulnMultiplier(ref d, t) * OcDamageFactor(ref d, t); // FG11-FAC-01：停机 / 排气弱点窗口、护盾态
            damage = FlAbsorb(ref d, t, damage); // FG13-FAC-01：护卫护盾先吸收（带电荷时 × 电磁倍率、不回充）；没有白潮记录 O(1)
            // FG6-DEF-05：攻城单位打带攻城类别的结构单位（建筑 / 炮塔 / 屏障）乘对建筑倍率，并在被打的那一侧记一次溅射命中（传送带 / 管线 / 施工虚影受波及）。
            byte siegeCat = d.Siege[t].Cat;
            if (siegeCat != 0 && attacker >= 0 && attacker < d.Count && d.Faction[attacker] != d.Faction[t])
            {
                float mult = d.Siege[attacker].StructMult;
                if (mult > 0f)
                {
                    damage *= mult;
                }
                if (d.Faction[attacker] == (byte)CombatFaction.Hostile)
                {
                    CombatSiegeLogic.RecordImpact(ref d, t, attacker, damage);
                }
            }
            CombatCounters c = d.Counters[0];
            if (d.Faction[t] == (byte)CombatFaction.Player)
            {
                c.DamageToPlayer += (long)math.round(damage);
            }
            else
            {
                c.DamageToHostile += (long)math.round(damage);
                d.DamageDealtHostile[0] = d.DamageDealtHostile[0] + damage; // FG2-FW-04：伤害归因的分母（精确值，不进快照）。
            }
            d.Counters[0] = c;
            int attackerId = attacker >= 0 && attacker < d.Count ? d.Id[attacker] : 0;
            EmgOnDamage(ref d, t, damage, attacker, attackerId); // EMG1-BUS-01：evt.hit（当前宿主：出手 / 弹体 / 无人机）、evt.hurt（受击者，来源按载体）
            if (!d.IsAlive(t))
            {
                return true; // EMG2-RULE-01：壁撞推动途中撞击已把目标撞死（EmgHitInject → 实体层撞击），这次伤害不再重复扣血 / 报伤
            }
            if (d.Has(t, CombatUnitFlags.ExternalHealth))
            {
                EmgNoteExternalHit(ref d, t, attackerId); // EMG1-ENT-01（ADR ⑦ 第 2 条）：击杀归属 = 最后一次伤害请求的攻击者
                if (d.EmgMergeCont != 0 && EmgEntOn(ref d))
                {
                    EmgMergeAdd(ref d, t, damage, attackerId); // EMG1-ENT-01（ADR ⑦ 第 5 条）：持续类伤害一步合成一条请求（步末发）
                    return true;
                }
                Gameplay(ref d, CombatEventKind.DamageRequest, t, attackerId, damage, d.Hp[t], d.Pos[t], 0, 0);
                return true;
            }
            d.EmgCtx.Overflow = math.max(0f, damage - d.Hp[t]); // EMG1-BUS-01：evt.kill 的溢出伤害（只在下面真的阵亡时被读走）
            float hp = math.max(0f, d.Hp[t] - damage);
            if (hp <= 0f && d.Has(t, CombatUnitFlags.HealthFloor))
            {
                hp = CombatSiegeConst.HealthFloor; // FG6-DEF-05：归还核心不在内核里阵亡（被打空的后果在 FG6-DEF-08）
            }
            d.Hp[t] = hp;
            if (d.Has(t, CombatUnitFlags.Report))
            {
                Gameplay(ref d, CombatEventKind.Damaged, t, attackerId, damage, hp, d.Pos[t], 0, 0);
            }
            if (hp <= 0f)
            {
                Kill(ref d, t, attackerId);
            }
            return true;
        }

        public static void Kill(ref CombatData d, int t, int killerId)
        {
            if (!d.IsAlive(t))
            {
                return;
            }
            killerId = EmgResolveKiller(ref d, t, killerId); // EMG1-ENT-01：热更层判死传 0 的外部血量单位，击杀者取最后一次伤害请求的攻击者
            // EMG4-HIJ-01（ADR ⑰）：发击杀类事件之前——被劫持单位阵亡先还原原阵营（击杀者 = 劫持者，掉落与击杀在这里结算一次）；入侵度满的敌机改为重启为己方
            if (d.Behavior[t] == (byte)CombatBehavior.Hijacked)
            {
                if (EmgSeizeDown(ref d, t, killerId))
                {
                    return; // EMG4-HIJ-02（DEBT-EMG1FW02-03）：被夺控的己方机器被击倒 = 瘫痪，不阵亡、不发 Killed / evt.death、自毁装药不起爆
                }
                killerId = EmgHijackRelease(ref d, t, killerId);
            }
            else if (EmgTryHijack(ref d, t, killerId))
            {
                return;
            }
            d.Set(t, CombatUnitFlags.Alive, false);
            d.Set(t, CombatUnitFlags.Targetable, false);
            d.Hp[t] = 0f;
            d.Cmd[t] = default;
            CombatCounters c = d.Counters[0];
            if (d.Faction[t] == (byte)CombatFaction.Player)
            {
                c.KillsPlayer++;
            }
            else
            {
                c.KillsHostile++;
            }
            d.Counters[0] = c;
            if (d.Has(t, CombatUnitFlags.Report) || d.Has(t, CombatUnitFlags.ExternalHealth) || d.Has(t, CombatUnitFlags.ReportDeath))
            {
                Gameplay(ref d, CombatEventKind.Killed, t, killerId, 0f, 0f, d.Pos[t], 0, 0);
            }
            // FG6-DEF-01（击杀数）：击杀者带 CountKills（炮塔）、阵亡者与它敌对——记一次击杀（玩法事件，不丢；O(1)）。
            int ks = d.SlotOf(killerId);
            if (d.EmgCtx.Flight != 0 && ks >= 0 && ks != t && ks == d.EmgCtx.Owner)
            {
                EmgFlightKillReport(ref d, ks, t); // EMG1-TRIG-01（ADR ③）：SpawnFlight 弹体命中致死才回报击毁
            }
            if (ks >= 0 && ks != t && d.Has(ks, CombatUnitFlags.CountKills) && d.Faction[ks] != d.Faction[t])
            {
                Gameplay(ref d, CombatEventKind.TurretKill, ks, d.Id[t], 0f, 0f, d.Pos[t], d.Has(t, CombatUnitFlags.Elite) ? (byte)1 : (byte)0, 0);
            }
            // FG6-DEF-08（突袭结算 / 残骸 / 贡献）：攻城或拦截的敌方单位被击毁——一条不丢的玩法事件（O(1)；匿名单位本身仍按 RemoveOnDeath 移除）。
            if (d.Siege[t].Role != 0 && d.Faction[t] != (byte)CombatFaction.Player)
            {
                Gameplay(ref d, CombatEventKind.SiegeKilled, t, killerId, d.Siege[t].Group, -(float)d.ExtKey[t], d.Pos[t], d.Siege[t].Role,
                    d.Has(t, CombatUnitFlags.Elite) ? (byte)1 : (byte)0);
            }
            if (d.Has(t, CombatUnitFlags.RemoveOnDeath))
            {
                CombatScalars s = d.Scalars[0];
                s.Tombstones++;
                d.Scalars[0] = s;
            }
            // FG10-FAC-01：分裂 / 自爆单位的死亡效果（O(1) 记一条，下一个澄净阶段结算）。
            ClarityOnKill(ref d, t, killerId);
            OcOnKill(ref d, t); // FG11-FAC-01：死亡泄爆（下一个超频阶段结算）/ 熔断中被击毁 = 熔断中止
            EmgOnDeath(ref d, t, killerId, 0); // EMG1-ENT-01：阵亡统一入口——残骸，再 evt.death（阵亡者）、evt.kill（击杀者 / 致死载荷，EMG1-BUS-01）
        }

        /// <summary>
        /// FG10-FAC-01（审查修复）：自毁（油污爬行者自爆、灭活无人机投放后）——单位移除，但不是被谁击毁：不计击杀数、不发炮塔击杀；
        /// 逐次报告的单位与攻城单位照常发阵亡 / 攻城击毁事件（热更层要把记录标为阵亡、把攻城队伍减员），但 Code2 带 <see cref="CombatConst.KillSelfDestructBit"/>，
        /// 热更层据此跳过击毁数、贡献、残骸、掉落与靶场解锁。没有死亡效果（自爆单位的爆炸已经结算过）。
        /// </summary>
        internal static void SelfDestruct(ref CombatData d, int t)
        {
            if (!d.IsAlive(t))
            {
                return;
            }
            d.Set(t, CombatUnitFlags.Alive, false);
            d.Set(t, CombatUnitFlags.Targetable, false);
            d.Hp[t] = 0f;
            d.Cmd[t] = default;
            if (d.Has(t, CombatUnitFlags.Report) || d.Has(t, CombatUnitFlags.ExternalHealth) || d.Has(t, CombatUnitFlags.ReportDeath))
            {
                Gameplay(ref d, CombatEventKind.Killed, t, 0, 0f, 0f, d.Pos[t], 0, CombatConst.KillSelfDestructBit);
            }
            if (d.Siege[t].Role != 0 && d.Faction[t] != (byte)CombatFaction.Player)
            {
                byte flags = (byte)((d.Has(t, CombatUnitFlags.Elite) ? 1 : 0) | CombatConst.KillSelfDestructBit);
                Gameplay(ref d, CombatEventKind.SiegeKilled, t, 0, d.Siege[t].Group, -(float)d.ExtKey[t], d.Pos[t], d.Siege[t].Role, flags);
            }
            EmgOnKill(ref d, t, 0); // EMG1-BUS-01：自毁也是阵亡（evt.death，没有击杀者 → 不发 evt.kill）
            if (d.Has(t, CombatUnitFlags.RemoveOnDeath))
            {
                CombatScalars s = d.Scalars[0];
                s.Tombstones++;
                d.Scalars[0] = s;
            }
        }

        public static void Heal(ref CombatData d, int t, float amount, int healer)
        {
            if (!d.IsAlive(t))
            {
                return;
            }
            int healerId = healer >= 0 && healer < d.Count ? d.Id[healer] : 0;
            EmgOnHeal(ref d, t, amount, healer); // EMG1-TRIG-01：载荷修复友军 = evt.hit（Code = 修复）
            if (d.Has(t, CombatUnitFlags.ExternalHealth))
            {
                Gameplay(ref d, CombatEventKind.HealRequest, t, healerId, amount, d.Hp[t], d.Pos[t], 0, 0);
                return;
            }
            if (d.Hp[t] >= d.MaxHp[t])
            {
                return;
            }
            float hp = math.min(d.MaxHp[t], d.Hp[t] + math.max(0f, amount));
            float healed = hp - d.Hp[t];
            d.Hp[t] = hp;
            if (d.Has(t, CombatUnitFlags.Report))
            {
                Gameplay(ref d, CombatEventKind.Healed, t, healerId, healed, hp, d.Pos[t], 0, 0);
            }
        }

        // ─────────────────────────────── 目标选择与视线 ───────────────────────────────

        /// <summary>
        /// 找射程内的敌对目标：己方找敌方、敌方找己方（中立单位不会被自动选中）。<paramref name="needsLos"/> 时过滤掉视线被障碍挡住的。
        /// 最近模式：距离最小，并列取槽位大者（与 Demo“按列表顺序扫描、距离 ≤ 当前最佳就替换”一致）；最低耐久模式：血量比例最小，并列取距离近者。
        /// FG6-DEF-01：最高威胁（<see cref="ThreatOf"/> 最大）、精英优先、优先攻击正在破坏建筑的敌人（带对应标志的先，同类里按最近），并列一律取距离近者、再取槽位大者。
        /// </summary>
        public static int FindTarget(ref CombatData d, ref CombatGrid grid, int i, float range, bool needsLos, CombatTargetMode mode, bool groundOnly = false)
        {
            if (range <= 0f || !grid.HasUnits)
            {
                return -1;
            }
            // FG10-FAC-01（FGR-AIR-010）：格斗 / 力场 / 布区（以及地面专属行为，groundOnly）不选空中目标。
            bool hitsAir = !groundOnly && CanHitAir(ref d, i);
            bool blockGround = IsAir(ref d, i) && !CanHitGroundFromAir(ref d, i);
            byte want = d.Faction[i] == (byte)CombatFaction.Player ? (byte)CombatFaction.Hostile : (byte)CombatFaction.Player;
            double2 pos = d.Pos[i];
            int best = -1;
            double bestDist = range;
            float bestPct = float.MaxValue;
            // 网格在步首按当时的位置建好；同一步里单位还会移动（每步至多零点几米），查询范围多放 GridSlack 米，结果仍按真实距离过滤。
            // 夹到网格已有单位的外接格范围 [MinCx..MaxCx] × [MinCy..MaxCy]：框外格子在 grid 里必为空（TryGetCell 恒 false），100% 逐位等价。
            double reach = range + GridSlack;
            int cx0 = math.max(grid.CellOf(pos.x - reach), grid.MinCx);
            int cx1 = math.min(grid.CellOf(pos.x + reach), grid.MaxCx);
            int cy0 = math.max(grid.CellOf(pos.y - reach), grid.MinCy);
            int cy1 = math.min(grid.CellOf(pos.y + reach), grid.MaxCy);
            if (cx0 > cx1 || cy0 > cy1)
            {
                return -1;
            }
            bool obscureOn = false;
            float obscureSmokeDist = 0f, obscureSteamDist = 0f;
            if (d.EmgS.IsCreated && d.EmgS[0].PatchLive > 0) // EMG2-REACT-02（fieldrule_obscure_unit）：没有斑块时一条比较，规则参数外提一次读
            {
                EmgFieldRule obsRule = FieldRule(ref d, EmgFieldConst.ObscureUnit);
                if (FieldLive(obsRule))
                {
                    obscureOn = true;
                    obscureSmokeDist = obsRule.Amount;
                    obscureSteamDist = obsRule.Param;
                }
            }
            double rangeSqLimit = ((double)range + 1e-9) * ((double)range + 1e-9);
            if (mode == CombatTargetMode.Nearest)
            {
                // 最近模式：(dist 升序, k 降序) 是严格全序，与格子遍历顺序无关；从自身所在格逐环向外扫，尽早收窄 bestDistSqLimit，用一次 distancesq 挡掉绝大多数远距候选（跳过 sqrt / IsTargetableForFoe / IsAir / 遮蔽）
                double bestDistSqLimit = rangeSqLimit;
                int pcx = math.clamp(grid.CellOf(pos.x), cx0, cx1);
                int pcy = math.clamp(grid.CellOf(pos.y), cy0, cy1);
                int maxRing = math.max(math.max(pcx - cx0, cx1 - pcx), math.max(pcy - cy0, cy1 - pcy));
                for (int r = 0; r <= maxRing; r++)
                {
                    if (r == 0)
                    {
                        ScanNearestCell(ref d, ref grid, i, pcx, pcy, want, hitsAir, blockGround, pos, range, needsLos, obscureOn, obscureSmokeDist, obscureSteamDist, ref best, ref bestDist, ref bestDistSqLimit);
                        continue;
                    }
                    int rx0 = math.max(cx0, pcx - r), rx1 = math.min(cx1, pcx + r);
                    int topY = pcy - r;
                    if (topY >= cy0)
                    {
                        for (int cx = rx0; cx <= rx1; cx++)
                        {
                            ScanNearestCell(ref d, ref grid, i, cx, topY, want, hitsAir, blockGround, pos, range, needsLos, obscureOn, obscureSmokeDist, obscureSteamDist, ref best, ref bestDist, ref bestDistSqLimit);
                        }
                    }
                    int botY = pcy + r;
                    if (botY <= cy1)
                    {
                        for (int cx = rx0; cx <= rx1; cx++)
                        {
                            ScanNearestCell(ref d, ref grid, i, cx, botY, want, hitsAir, blockGround, pos, range, needsLos, obscureOn, obscureSmokeDist, obscureSteamDist, ref best, ref bestDist, ref bestDistSqLimit);
                        }
                    }
                    int sy0 = math.max(cy0, pcy - r + 1), sy1 = math.min(cy1, pcy + r - 1);
                    int leftX = pcx - r;
                    if (leftX >= cx0)
                    {
                        for (int cy = sy0; cy <= sy1; cy++)
                        {
                            ScanNearestCell(ref d, ref grid, i, leftX, cy, want, hitsAir, blockGround, pos, range, needsLos, obscureOn, obscureSmokeDist, obscureSteamDist, ref best, ref bestDist, ref bestDistSqLimit);
                        }
                    }
                    int rightX = pcx + r;
                    if (rightX <= cx1)
                    {
                        for (int cy = sy0; cy <= sy1; cy++)
                        {
                            ScanNearestCell(ref d, ref grid, i, rightX, cy, want, hitsAir, blockGround, pos, range, needsLos, obscureOn, obscureSmokeDist, obscureSteamDist, ref best, ref bestDist, ref bestDistSqLimit);
                        }
                    }
                }
                return best;
            }
            const uint obscureMask = (1u << EmgMatterConst.Smoke) | (1u << EmgMatterConst.Steam);
            for (int cy = cy0; cy <= cy1; cy++)
            {
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    if (!grid.TryGetCell(cx, cy, out int start, out int count))
                    {
                        continue;
                    }
                    for (int e = start; e < start + count; e++)
                    {
                        int k = grid.Slots[e];
                        if (d.Faction[k] != want || k == i)
                        {
                            continue;
                        }
                        if (math.distancesq(pos, d.Pos[k]) > rangeSqLimit)
                        {
                            continue;
                        }
                        if (!d.IsAlive(k) || !IsTargetableForFoe(ref d, k) || d.Has(k, CombatUnitFlags.Stealthed)
                            || d.Has(k, CombatUnitFlags.AreaOnly) || (!hitsAir && IsAir(ref d, k)) || (blockGround && !IsAir(ref d, k)))
                        {
                            continue;
                        }
                        double dist = math.distance(pos, d.Pos[k]);
                        if (dist > range)
                        {
                            continue;
                        }
                        if (obscureOn)
                        {
                            uint mm = d.EmgUnit[k].PrevMatterMask;
                            if ((mm & obscureMask) != 0u && ((mm & (1u << EmgMatterConst.Smoke)) != 0u ? dist > obscureSmokeDist : dist > obscureSteamDist))
                            {
                                continue;
                            }
                        }
                        if (mode == CombatTargetMode.LowestHealth)
                        {
                            float pct = d.MaxHp[k] > 0f ? d.Hp[k] / d.MaxHp[k] : 1f;
                            bool better = pct < bestPct || (pct == bestPct && (dist < bestDist || (dist == bestDist && k > best)));
                            if (!better)
                            {
                                continue;
                            }
                            if (needsLos && !LineOfSight(ref d, pos, d.Pos[k]))
                            {
                                continue;
                            }
                            bestPct = pct;
                            bestDist = dist;
                            best = k;
                        }
                        else if (mode == CombatTargetMode.HighestThreat)
                        {
                            // FG6-DEF-01：威胁 = 目标武器每秒基础伤害；越大越优先（bestPct 存“负威胁”，与最低耐久同一套“越小越好”的比较）。
                            float neg = -ThreatOf(ref d, k);
                            bool better = best < 0 || neg < bestPct || (neg == bestPct && (dist < bestDist || (dist == bestDist && k > best)));
                            if (!better)
                            {
                                continue;
                            }
                            if (needsLos && !LineOfSight(ref d, pos, d.Pos[k]))
                            {
                                continue;
                            }
                            bestPct = neg;
                            bestDist = dist;
                            best = k;
                        }
                        else
                        {
                            // FG6-DEF-01：带标志（精英 / 正在破坏建筑）的目标排在前面；同一类里按“最近”（bestPct 存 0 = 带标志、1 = 不带）。
                            CombatUnitFlags pref = mode == CombatTargetMode.EliteFirst ? CombatUnitFlags.Elite : CombatUnitFlags.SiegeAttack;
                            float rank = d.Has(k, pref) ? 0f : 1f;
                            bool better = best < 0 || rank < bestPct || (rank == bestPct && (dist < bestDist || (dist == bestDist && k > best)));
                            if (!better)
                            {
                                continue;
                            }
                            if (needsLos && !LineOfSight(ref d, pos, d.Pos[k]))
                            {
                                continue;
                            }
                            bestPct = rank;
                            bestDist = dist;
                            best = k;
                        }
                    }
                }
            }
            return best;
        }

        private static void ScanNearestCell(ref CombatData d, ref CombatGrid grid, int i, int cx, int cy, byte want, bool hitsAir, bool blockGround,
            double2 pos, float range, bool needsLos, bool obscureOn, float obscureSmokeDist, float obscureSteamDist,
            ref int best, ref double bestDist, ref double bestDistSqLimit)
        {
            if (!grid.TryGetCell(cx, cy, out int start, out int count))
            {
                return;
            }
            const uint obscureMask = (1u << EmgMatterConst.Smoke) | (1u << EmgMatterConst.Steam);
            for (int e = start; e < start + count; e++)
            {
                int k = grid.Slots[e];
                if (d.Faction[k] != want || k == i)
                {
                    continue;
                }
                if (math.distancesq(pos, d.Pos[k]) > bestDistSqLimit)
                {
                    continue;
                }
                if (!d.IsAlive(k) || !IsTargetableForFoe(ref d, k) || d.Has(k, CombatUnitFlags.Stealthed)
                    || d.Has(k, CombatUnitFlags.AreaOnly) || (!hitsAir && IsAir(ref d, k)) || (blockGround && !IsAir(ref d, k)))
                {
                    continue;
                }
                double dist = math.distance(pos, d.Pos[k]);
                if (dist > range)
                {
                    continue;
                }
                if (obscureOn)
                {
                    uint mm = d.EmgUnit[k].PrevMatterMask;
                    if ((mm & obscureMask) != 0u && ((mm & (1u << EmgMatterConst.Smoke)) != 0u ? dist > obscureSmokeDist : dist > obscureSteamDist))
                    {
                        continue;
                    }
                }
                bool better = best < 0 ? dist <= bestDist : (dist < bestDist || (dist == bestDist && k > best));
                if (!better)
                {
                    continue;
                }
                if (needsLos && !LineOfSight(ref d, pos, d.Pos[k]))
                {
                    continue;
                }
                bestDist = dist;
                bestDistSqLimit = (dist + 1e-9) * (dist + 1e-9);
                best = k;
            }
        }

        /// <summary>
        /// FG6-DEF-01（FGR-DEF-003“最高威胁”）：单位的威胁 = 它的武器每秒能打出的基础伤害（伤害 × 读法伤害倍率 ÷ 实际出手间隔；出手间隔没填按 1 秒）。
        /// 没有武器 = 0。只读武器参数，O(1)；面板 / 自检用同一个数（<see cref="CombatKernel.ThreatOfUnit"/>）。
        /// </summary>
        internal static float ThreatOf(ref CombatData d, int k)
        {
            int w = d.Weapon[k];
            if (w < 0 || w >= d.Weapons.Length)
            {
                return 0f;
            }
            CombatWeapon wp = d.Weapons[w];
            float scale = wp.Reading.DamageScale > 0f ? wp.Reading.DamageScale : 1f;
            float cd = EffectiveCooldown(wp);
            return math.max(0f, wp.Damage) * scale / (cd > 0.05f ? cd : 1f);
        }

        /// <summary>视线（Demo IsLineOfSightClear）：线段与障碍圆相交即被挡；起点、终点自己所在的障碍不算。</summary>
        public static bool LineOfSight(ref CombatData d, double2 from, double2 to)
        {
            for (int k = 0; k < d.Obstacles.Length; k++)
            {
                float3 o = d.Obstacles[k];
                double2 c = new double2(o.x, o.y);
                if (math.distance(c, to) <= o.z + 0.1)
                {
                    continue;
                }
                if (math.distance(c, from) <= o.z + 0.1)
                {
                    continue;
                }
                if (SegmentIntersectsCircle(from, to, c, o.z))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool SegmentIntersectsCircle(double2 a, double2 b, double2 center, double radius)
        {
            double2 ab = b - a;
            double lenSq = math.lengthsq(ab);
            if (lenSq <= 0.0001)
            {
                return math.distance(a, center) <= radius;
            }
            double t = math.saturate(math.dot(center - a, ab) / lenSq);
            double2 closest = a + ab * t;
            return math.distance(closest, center) <= radius;
        }

        // ─────────────────────────────── 弹体 ───────────────────────────────

        private static void StepProjectiles(ref CombatData d, ref CombatGrid grid, float dt)
        {
            if (d.Fields.Length > 0)
            {
                EmgRebuildFieldMasks(ref d);
            }
            int m = d.Projectiles.Length;
            int write = 0;
            float maxR = grid.MaxRadius;
            bool orbiting = false;
            for (int p = 0; p < m; p++)
            {
                CombatProjectile pr = d.Projectiles[p];
                // EMG1-GRM-01：弹道修饰（寻的转向 / 折返 / 绕行）在移动前改速度或给出本步终点；没有修饰的弹体（Mods = 0）逐字走旧逻辑。
                double2 orbitNext = default;
                bool moved = pr.Mods != EmgProjMods.None && EmgMoveStep(ref d, ref pr, dt, out orbitNext);
                pr.Prev = pr.Pos;
                double2 next = moved ? orbitNext : pr.Pos + (double2)(pr.Vel * dt);
                pr.Life -= dt;
                orbiting |= (pr.Mods & EmgProjMods.Orbit) != 0;
                // EMG1-GRM-01：抛射弹体在空中不碰单位 / 障碍 / 护盾 / 偏折场，落地那一步才结算（落到目标脚下，FG19A 第 1.1 节第 11 行）。
                bool airborne = (pr.Flags & EmgProjFlags.Lob) != 0 && pr.Life > 0f;
                if (d.EmgS[0].PatchLive > 0 || (pr.PrevMatterMask & EmgFieldConst.MatterBits) != 0u) // EMGR-FIELD-01：只看物质位（场位由 EmgProjFields 管）
                {
                    EmgProjMatter(ref d, ref pr, next, airborne); // EMG2-MAT-01（FGR-EMG-083）：穿过斑块沾染、进 / 离发 evt.enter / evt.leave；地点没有斑块且弹体不在斑块里时不查（最后一块消失后补发 leave、清掩码）
                }
                if (pr.SlowQ > 0)
                {
                    pr.SlowQ = (ushort)math.max(0, pr.SlowQ - (int)math.round(dt * 1000f));
                    if (pr.SlowQ == 0)
                    {
                        float keep = FieldRule(ref d, EmgFieldConst.PolymerPayload).Amount;
                        pr.Vel /= keep > 0f && keep < 1f ? keep : 1f; // EMG2-REACT-02：聚合胶减速到时恢复
                    }
                }
                if (pr.LockQ > 0)
                {
                    pr.LockQ = (ushort)math.max(0, pr.LockQ - (int)math.round(dt * 1000f)); // EMG2-FLD-01：寻的失效倒计时（本步的转向已按失效前判过）
                }
                if (pr.TrailLeft > 0)
                {
                    EmgProjTrail(ref d, ref pr, next); // EMG2-FLD-01：带油带火的弹体沿途拖出明火
                }
                if ((d.Fields.Length > 0 || d.DeflectActive.Length > 0 || (pr.PrevMatterMask & EmgFieldConst.FieldBits) != 0u) && EmgProjFields(ref d, ref pr, next, airborne, dt)) // EMGR-FIELD-01：最后一个场消失后补发 leave；静默偏折场的进场在反射之前发
                {
                    d.Projectiles[write++] = pr; // EMG2-FLD-01：被偏折场反射，下一步起按场方阵营飞回去
                    continue;
                }
                if (pr.Faction == CombatFaction.Player && d.DeflectActive.Length > 0 && !airborne && !EmgEvadesDeflect(ref d, pr) && TryReflectProjectile(ref d, ref pr, next))
                {
                    d.Projectiles[write++] = pr; // FG9-FAC-01：被偏折场反弹，下一步起按敌方弹体飞回去
                    continue;
                }
                // EMG1-TRIG-01：治疗子弹药碰己方单位；子弹药不打母载荷刚命中的那个（IgnoreUnit）。旧弹体两项都是缺省，逐字不变。
                bool heal = (pr.Flags & EmgProjFlags.Heal) != 0;
                byte want = heal ? (byte)pr.Faction : pr.Faction == CombatFaction.Player ? (byte)CombatFaction.Hostile : (byte)CombatFaction.Player;
                // EMG1-FW-01（FGR-EMG-184 / 233 第 3 条、第 14 节第 6 条“完全中立”）：破片不分阵营，同阵营的也打（放出它的单位除外，IgnoreUnit），伤到同阵营发友伤
                bool neutral = (pr.Flags & EmgProjFlags.Fragment) != 0;
                // EMG1-E2E-01（阶段 1 出口：emg.stage = 1 后带寻的等飞行修饰的机器开火改为飞行弹体）：己方弹体也打中立单位（家园训练靶是唯一的中立单位）——
                // 即时命中一直能打训练靶，飞行弹体原先只认敌方阵营，装寻的的机器对训练靶出手全部穿过去（FgEnergySelfCheck F11）。
                // 只认涌现载荷（根载荷实体化 / 子弹药，emg.stage ≥ 1 才会出现）：旧弹体（炮塔射弹等）逐字不变，stage 0 一键回滚仍是旧行为（ADR-EMG-002 第 1、2 条）。
                bool hitsNeutral = !heal && pr.Faction == CombatFaction.Player && (pr.Flags & (EmgProjFlags.Flight | EmgProjFlags.Sub)) != 0;
                // 线段 prev→next 与单位圆（半径 = 单位半径 + 弹体半径）求最早交点。
                double reach = pr.Radius + maxR;
                int cx0 = math.max(grid.CellOf(math.min(pr.Prev.x, next.x) - reach), grid.MinCx);
                int cx1 = math.min(grid.CellOf(math.max(pr.Prev.x, next.x) + reach), grid.MaxCx);
                int cy0 = math.max(grid.CellOf(math.min(pr.Prev.y, next.y) - reach), grid.MinCy);
                int cy1 = math.min(grid.CellOf(math.max(pr.Prev.y, next.y) + reach), grid.MaxCy);
                int hit = -1;
                double hitT = 2.0;
                int ignoreUnit = pr.IgnoreUnit;
                bool plainScan = !neutral && !hitsNeutral && ignoreUnit == 0;
                // 线段外接框外扩 1 毫米（远大于 SegmentCircleT 的舍入误差）；逐候选用到的弹体字段先取到本地
                double2 a0 = pr.Prev;
                float prR = pr.Radius;
                double2 segLo = math.min(a0, next) - 1e-3, segHi = math.max(a0, next) + 1e-3;
                if (!grid.HasUnits || airborne || EmgSkipUnits(pr) || cx0 > cx1)
                {
                    cy1 = cy0 - 1; // EMG1-GRM-01：空中的抛射弹 / 回程已命中过的折返弹不碰单位
                }
                for (int cy = cy0; cy <= cy1; cy++)
                {
                    for (int cx = cx0; cx <= cx1; cx++)
                    {
                        if (!grid.TryGetCell(cx, cy, out int start, out int count))
                        {
                            continue;
                        }
                        for (int e = start; e < start + count; e++)
                        {
                            int k = grid.Slots[e];
                            if (plainScan && d.Faction[k] != want)
                            {
                                continue; // FG-GAP-186：旧弹体（不中立、不打中立、无忽略单位）下式第一项化简为阵营不符
                            }
                            double2 uc = d.Pos[k];
                            float ur = d.Radius[k] + prR;
                            if (uc.x + ur < segLo.x || uc.x - ur > segHi.x || uc.y + ur < segLo.y || uc.y - ur > segHi.y)
                            {
                                continue; // FG-GAP-186：圆的外接框不碰线段外接框 → SegmentCircleT 必为 −1（先排除，少算二次方程与两次状态读）
                            }
                            if ((!plainScan && ((!neutral && d.Faction[k] != want && !(hitsNeutral && d.Faction[k] == (byte)CombatFaction.Neutral)) || (ignoreUnit != 0 && d.Id[k] == ignoreUnit)))
                                || !d.IsAlive(k) || !d.Has(k, CombatUnitFlags.Targetable))
                            {
                                continue;
                            }
                            double tHit = SegmentCircleT(a0, next, uc, ur);
                            if (tHit < 0)
                            {
                                continue;
                            }
                            if (tHit < hitT || (tHit == hitT && k < hit))
                            {
                                hitT = tHit;
                                hit = k;
                            }
                        }
                    }
                }
                // FG6-DEF-02（FGR-DEF-012）：从圈外飞进展开的护盾（不同阵营）就被吸收——比任何单位的交点更早时，弹体在入圈点作废、扣护盾值。
                // 起点已在圈内的（圈内开火）不挡。O(护盾数)，护盾数有上限 CombatConst.MaxShields。
                if (d.Shields.Length > 0 && !airborne && TryAbsorbByShield(ref d, ref pr, next, hitT))
                {
                    continue;
                }
                // EMG1-TRIG-01（ADR ③）：SpawnFlight 弹体与子弹药按本步线段查 EmgHash 里的障碍圆，先于单位交点撞上就在撞点结束；炮塔 / 突袭者弹体不查。
                // EMG1-GRM-01：还有障碍面反弹次数（壁撞）时按撞点法线反弹继续飞；抛射弹（越障）与绕发射者转圈的弹体不查障碍（子弹药自绕照常查）。
                if ((pr.Flags & EmgProjFlags.Lob) == 0 && ((pr.Mods & EmgProjMods.Orbit) == 0 || (pr.Flags & EmgProjFlags.Sub) != 0)
                    && EmgObstacleBefore(ref d, pr, next, hit >= 0 ? hitT : 1.0, out double2 obstacleAt, out int obstacleIdx))
                {
                    if (obstacleIdx >= 0 && EmgBounceFace(ref d, ref pr, obstacleAt, new double2(d.Obstacles[obstacleIdx].x, d.Obstacles[obstacleIdx].y), EmgCode.FaceObstacle))
                    {
                        d.Projectiles[write++] = pr;
                        continue;
                    }
                    if ((pr.Flags & EmgProjFlags.Sub) != 0)
                    {
                        EmgNodeEffects(ref d, pr.Prog, pr.Node, obstacleAt, d.SlotOf(pr.Owner), pr.Faction, pr.Chain, pr.Depth,
                            EmgMetaAllowNow(ref d, pr.Prog, pr.Node, EmgEventKind.Expire, d.SlotOf(pr.Owner), -1, pr.Chain, pr.Id));
                    }
                    EmgProjEvent(ref d, ref pr, EmgEventKind.Expire, 0, EmgEntKind.None, 0f, 0f, EmgCode.ExpireObstacle, obstacleAt);
                    CombatCounters co = d.Counters[0];
                    co.ProjectilesExpired++;
                    d.Counters[0] = co;
                    continue;
                }
                // EMG1-ENT-01（FGR-EMG-113 挡弹；FGT-EMG-016“反弹撞残骸”）：先于单位交点撞上残骸——有障碍面反弹次数就按残骸圆法线反弹，否则被吸收；
                // 空中的抛射弹、绕发射者转圈的弹体、还有穿透次数的弹体（贯穿越过残骸）不查。地点没有残骸时一条比较跳过。
                // EMG2-PERSIST-01（fieldrule_solid_absorb）：固化胶块 / 冷渣挡弹与残骸同一口径；两者都在线段上时先碰到的挡。
                int solidHit = -1;
                double solidT = 2.0;
                if (d.EmgS[0].PatchLive > 0 && (d.EmgS[0].AbsorbLive > 0 || d.EmgS[0].HashDirty != 0) && !airborne && pr.PierceLeft == 0 && ((pr.Mods & EmgProjMods.Orbit) == 0 || (pr.Flags & EmgProjFlags.Sub) != 0))
                {
                    solidHit = EmgSolidOnProjectile(ref d, pr, next, hit >= 0 ? hitT : 1.0, out solidT);
                }
                if (d.Wrecks.Length > 0 && EmgEntOn(ref d) && !airborne && pr.PierceLeft == 0 && ((pr.Mods & EmgProjMods.Orbit) == 0 || (pr.Flags & EmgProjFlags.Sub) != 0)
                    && EmgWreckNear(ref d, pr.Prev, next)) // FG-GAP-186：线段外接框的 1 米细格里没有残骸时不进 EmgWreckHit（结果同为 0）
                {
                    int wr = EmgWreckHit(ref d, ref pr, next, solidHit >= 0 ? solidT : hit >= 0 ? hitT : 1.0);
                    if (wr == 1)
                    {
                        d.Projectiles[write++] = pr;
                        continue;
                    }
                    if (wr == 2)
                    {
                        continue;
                    }
                }
                if (solidHit >= 0)
                {
                    if (EmgSolidHit(ref d, ref pr, solidHit, next, solidT))
                    {
                        d.Projectiles[write++] = pr; // 壁撞反弹：继续飞
                    }
                    continue;
                }
                if (hit >= 0)
                {
                    int owner = d.SlotOf(pr.Owner);
                    double2 hitPos = pr.Prev + (next - pr.Prev) * hitT;
                    // 命中方向：沿飞行方向反推“攻击者在哪一侧”（装甲 / 侧后判定用）。
                    double2 fromSide = d.Pos[hit] - (double2)(math.normalizesafe(pr.Vel) * 10f);
                    // EMG1-BUS-01：这一发命中结算期间以它为宿主——evt.hit（含读法的次级命中，与即时出手同一口径）、evt.hurt 的来源与链、evt.kill 的宿主都在 DamageUnit / Kill 里发。
                    EmgProjCtxBegin(ref d, pr);
                    if ((pr.Mods & (EmgProjMods.Pierced | EmgProjMods.Bounced)) != 0)
                    {
                        d.EmgCtx.HitCode = (pr.Mods & EmgProjMods.Pierced) != 0 ? EmgCode.HitAfterPierce : EmgCode.HitAfterBounce; // EMG1-GRM-01
                    }
                    int hitId = d.Id[hit];
                    // EMG3-E2E-01（DEBT-EMG3META01-03）：子弹药节点上条件 / 随机下游的无状态修饰（伤害倍率、破甲、爆圈、余击、连锁）按命中这一刻的条件判；没有元程序 = 0 / 1，逐字不变
                    bool subHit = (pr.Flags & EmgProjFlags.Sub) != 0;
                    ulong subSkip = subHit ? EmgSubHitSkip(ref d, pr, owner, hit) : 0UL;
                    float subMul = subHit ? EmgSubCondDmg(ref d, pr, subSkip) : 1f;
                    if ((pr.Coat != 0u || (pr.FieldOnce & EmgFieldConst.OnceCharged) != 0) && !heal)
                    {
                        EmgCoatOnHit(ref d, hit, pr); // EMG2-MAT-01：命中时把沾上的物质带给目标
                    }
                    if (heal)
                    {
                        d.EmgCtx.HitCode = EmgCode.HitHeal; // EMG1-TRIG-01：治疗子弹药命中 = 修复（evt.hit Code = 修复）
                        Heal(ref d, hit, pr.Damage * subMul, owner);
                    }
                    else if ((pr.Flags & EmgProjFlags.Flight) != 0)
                    {
                        Cue(ref d, CombatEventKind.ProjectileHit, hit, pr.Owner, pr.Damage, hitPos, 0);
                        EmgFlightHit(ref d, pr, owner, hit, hitPos, fromSide); // EMG1-TRIG-01：根弹体按原“当场结算”那一下结算
                    }
                    else
                    {
                        float dmg = pr.Damage * subMul;
                        // EMG4-CLEAN-01（FG-GAP-207 / 208）：根弹体的读法行里根节点条件 / 随机下游的那几行按本次命中的放行位补到读法副本上，与 EmgFlightHit 同一口径（无元程序 O(1)）；
                        // 修复轮 2（审查 P1）：弹体武器的伤害倍率已折进单发伤害（TurretService.BuildWeapon），门后放行的伤害倍率行（电容蓄力）在这里乘上
                        bool rootRead = (pr.Flags & EmgProjFlags.Sub) == 0 && pr.Weapon >= 0 && pr.Weapon < d.Weapons.Length;
                        CombatWeapon pw = rootRead ? d.Weapons[pr.Weapon] : default;
                        if (rootRead && pr.Prog >= 0)
                        {
                            float s0 = pw.Reading.DamageScale > 0f ? pw.Reading.DamageScale : 1f;
                            if (EmgGatedReading(ref d, pr.Prog, EmgCondAllow(ref d, pr.Prog, 0, EmgEventKind.Hit, owner, hit, pr.Chain, pr.Id), ref pw.Reading) && pw.Mode == CombatWeaponMode.Projectile)
                            {
                                dmg *= (pw.Reading.DamageScale > 0f ? pw.Reading.DamageScale : 1f) / s0;
                            }
                        }
                        if (IsFrontalArmored(ref d, hit, fromSide))
                        {
                            // EMG1-FW-01（DEBT-EMG1GRM01-05）：子弹药节点上的破甲由子弹药自己结算
                            dmg *= (pr.Flags & EmgProjFlags.Sub) != 0 ? EmgSubArmorFactor(ref d, pr, hit, subSkip) : math.max(0f, 1f - ArmorOf(ref d, hit));
                        }
                        dmg *= BackMultiplier(ref d, hit, fromSide);
                        if ((pr.Flags & EmgProjFlags.Fragment) != 0 && IsFrozen(ref d, hit))
                        {
                            // EMG2-REACT-02（DEBT-EMG2PHS01-01，FG19B §2.9）：破片按自己的动能（每片伤害 × 2.5）判碎裂，链深 = 破片的链深；锈蚀破片 15 碎不动，碎裂破片 25 能接着碎
                            EmgCtx saved0 = d.EmgCtx;
                            d.EmgCtx.Chain = pr.Chain;
                            d.EmgCtx.Depth = pr.Depth;
                            PhaseKinetic(ref d, hit, dmg * EmgProjKinetic(ref d, pr), owner);
                            d.EmgCtx = saved0;
                        }
                        d.EmgFragmentHit = (byte)((pr.Flags & EmgProjFlags.Fragment) != 0 ? 1 : 0); // 破片的“出手者”只是放出它的单位，不按那台单位的武器算动能（EmgOnDamage）
                        if (d.EmgFragmentHit != 0)
                        {
                            EmgAttrFragment(ref d, pr); // EMG2-DISC-01（FGR-EMG-182 / 184）
                        }
                        if (d.Config.EmgEraBlocks > 0 && d.EmgFragmentHit == 0 && (owner < 0 || owner >= d.Count || d.Faction[owner] != d.Faction[hit]))
                        {
                            int tw = d.Weapon[hit];
                            if (tw >= 0 && tw < d.Weapons.Length)
                            {
                                ref CombatWeapon targetWp = ref d.Weapons.ElementAt(tw);
                                if (targetWp.Reading.Thorns > 0f || targetWp.Reading.ThornsFlat > 0f)
                                {
                                    EmgEraIntercept(ref d, hit, owner, fromSide, ref dmg, isProjectile: true);
                                }
                            }
                        }
                        bool landed = DamageUnit(ref d, hit, dmg, owner);
                        d.EmgAttr.On = 0;
                        d.EmgFragmentHit = 0;
                        Cue(ref d, CombatEventKind.ProjectileHit, hit, pr.Owner, dmg, hitPos, 0);
                        if (landed && (pr.Flags & EmgProjFlags.Fragment) != 0)
                        {
                            EmgFragmentHit(ref d, pr, hitId, dmg, hitPos); // EMG1-ENT-01（FGR-EMG-114）：破片命中发 evt.hit（链深 = 破片的链深）
                            if (d.Faction[hit] == (byte)pr.Faction)
                            {
                                EmgFriendlyHit(ref d, pr, hitId, hitPos); // EMG1-FW-01（FGR-EMG-184）：友伤
                            }
                        }
                        // EMG1-TRIG-01：子弹药不读根读法，只执行自己节点的指令（下面）。
                        if (landed && rootRead)
                        {
                            // FG2-FW-02：弹体武器的读法在命中那一刻结算（开火者阵亡后照常，回收修复 / 跃击跳过）；读法副本已在上面按放行位补好。
                            ProjectileReadingHit(ref d, owner, hit, hitPos, dmg, pw, fromSide);
                        }
                    }
                    if (!heal && (pr.Flags & EmgProjFlags.Massive) != 0)
                    {
                        EmgMassKnock(ref d, pr, owner, hit); // EMG4-FUZZ-01（#390）：扩口加重的载荷把比它轻的目标撞退
                    }
                    if (!heal && pr.Prog >= 0 && d.EmgListen != 0u)
                    {
                        // EMG3-E2E-01（DEBT-EMG3TMP01-01）：射弹命中点留 2 拍谐振点（按机器各一个，最近一次命中点）；节点没有谐振 / 没人读 evt.beat 时立即返回
                        // EMG4-CLEAN-01（FG-GAP-209）：子弹药节点上的谐振同样在子弹药最近一次命中点留谐振点（按机器 × 节点各一个），放出点锚点不再带谐振位（EmgBeatAnchorSub）
                        EmgResonanceHit(ref d, pr.Prog, pr.Node, pr.Owner, pr.Owner, EmgEntKind.Unit, hitPos, hitId, pr.Damage, (byte)pr.Faction, pr.Weapon,
                            (byte)CombatCarrier.Projectile, pr.Depth, pr.Chain);
                    }
                    if ((pr.Flags & EmgProjFlags.Sub) != 0)
                    {
                        EmgNodeEffects(ref d, pr.Prog, pr.Node, hitPos, owner, pr.Faction, pr.Chain, pr.Depth,
                            EmgMetaAllowNow(ref d, pr.Prog, pr.Node, EmgEventKind.Hit, owner, hit, pr.Chain, pr.Id)); // EMG3-META-01：与这次命中入队的判定同一函数
                        if (!heal)
                        {
                            EmgSubChain(ref d, pr, owner, hit, hitPos, subMul); // EMG1-GRM-01：子弹药节点上的连锁
                            EmgSubSplash(ref d, pr, owner, hit, hitPos, pr.Damage * subMul, subSkip); // EMG1-FW-01（DEBT-EMG1GRM01-05）：子弹药节点上的爆圈 / 余击
                        }
                    }
                    EmgProjCtxEnd(ref d, ref pr);
                    // EMG1-GRM-01：绕行 / 折返 / 穿透 / 反弹的弹体命中后继续飞（不终结、不发终结事件）。
                    // EMG1-FUZZ-01（模糊测试器发现的死指令：维修束 + 穿透类固件）：修复弹体还有穿透次数时同样穿过友军继续飞、发 evt.pierce（修完一个接着修身后那个）；
                    // 反弹 / 绕行 / 折返对修复弹体仍不生效（反弹按敌对阵营挑目标）：修复弹体只走穿透分支（pierceOnly）。
                    if ((!heal || pr.PierceLeft > 0) && pr.Prog >= 0 && EmgAfterUnitHit(ref d, ref pr, hit, hitId, hitPos, heal))
                    {
                        d.Projectiles[write++] = pr;
                        continue;
                    }
                    // FG19A 申请 A8：命中即结束的载荷在命中同一步也发终结（Code = 命中）。
                    EmgProjEvent(ref d, ref pr, EmgEventKind.Expire, hitId, EmgEntKind.Unit, 0f, 0f, EmgCode.ExpireHit, hitPos);
                    CombatCounters c = d.Counters[0];
                    c.ProjectilesHit++;
                    d.Counters[0] = c;
                    continue;
                }
                if (pr.Life <= 0f)
                {
                    if ((pr.Flags & EmgProjFlags.Lob) != 0 && d.EmgS[0].PatchLive > 0 && EmgLobRebound(ref d, ref pr, next, dt))
                    {
                        pr.Pos = next;
                        d.Projectiles[write++] = pr; // EMG2-PERSIST-01（FG19B 第 5 节）：落在玻化层 / 冰面再弹一段，落点结算留到最后一段
                        continue;
                    }
                    if ((pr.Flags & EmgProjFlags.Sub) != 0)
                    {
                        EmgNodeEffects(ref d, pr.Prog, pr.Node, next, d.SlotOf(pr.Owner), pr.Faction, pr.Chain, pr.Depth,
                            EmgMetaAllowNow(ref d, pr.Prog, pr.Node, EmgEventKind.Expire, d.SlotOf(pr.Owner), -1, pr.Chain, pr.Id)); // EMG1-TRIG-01：子弹药落点（寿命到）结算一次
                    }
                    // EMG1-BUS-01：寿命到；EMG1-GRM-01：抛射弹落地（Code = 落地）、折返弹回到发射者身边（Code = 折返）。
                    ushort why = (pr.Flags & EmgProjFlags.Lob) != 0 ? EmgCode.ExpireGround
                        : EmgReturnedHome(ref d, pr) ? EmgCode.ExpireReturn : EmgCode.ExpireLife;
                    if (d.EmgS[0].PatchLive > 0 && pr.Damage > 0f && why != EmgCode.ExpireReturn)
                    {
                        EmgKineticAt(ref d, next, pr.Damage * EmgProjKinetic(ref d, pr)); // EMG2-RULE-01（FG19B 1.4 #7）：抛射弹落地 / 破片落点的动能落到固态斑块
                    }
                    EmgProjEvent(ref d, ref pr, EmgEventKind.Expire, 0, EmgEntKind.None, 0f, 0f, why, next);
                    CombatCounters c = d.Counters[0];
                    c.ProjectilesExpired++;
                    d.Counters[0] = c;
                    continue;
                }
                pr.Pos = next;
                if (pr.Prog >= 0)
                {
                    EmgProjTick(ref d, ref grid, ref pr, dt); // EMG1-BUS-01：带程序的弹体累计飞行秒数、按需求值定时 / 近炸
                }
                d.Projectiles[write++] = pr;
            }
            // 本步里直接加进池的弹体（撞残骸崩出的破片）排在 m 之后：搬到存活段末尾，下一步才开始飞（不在本步截掉）
            for (int p = m, n = d.Projectiles.Length; p < n; p++)
            {
                d.Projectiles[write++] = d.Projectiles[p];
            }
            d.Projectiles.ResizeUninitialized(write);
            if (orbiting)
            {
                EmgOrbitIntercept(ref d); // EMG1-GRM-01：绕行中的弹体拦下撞上的敌方弹体
            }
        }

        /// <summary>FG6-DEF-02：这一步弹体的线段 prev→next 先于单位交点（参数 <paramref name="unitT"/>）进入哪座展开的、不同阵营的护盾；进入了就吸收（返回 true，弹体作废）。</summary>
        private static bool TryAbsorbByShield(ref CombatData d, ref CombatProjectile pr, double2 next, double unitT)
        {
            int best = -1;
            double bestT = unitT;
            for (int s = 0; s < d.Shields.Length; s++)
            {
                CombatShield sh = d.Shields[s];
                if (sh.Active == 0 || sh.Faction == pr.Faction || !(sh.Radius > 0f))
                {
                    continue;
                }
                double r = sh.Radius;
                if (math.lengthsq(pr.Prev - sh.Pos) <= r * r)
                {
                    continue;
                }
                double t = SegmentCircleT(pr.Prev, next, sh.Pos, r);
                if (t >= 0 && (t < bestT || (t == bestT && best < 0)))
                {
                    bestT = t;
                    best = s;
                }
            }
            if (best < 0)
            {
                return false;
            }
            CombatShield hitShield = d.Shields[best];
            float dmg = math.max(0f, pr.Damage);
            hitShield.Hp -= dmg;
            hitShield.Absorbed += dmg;
            hitShield.Hits++;
            byte emptied = 0;
            if (hitShield.Hp <= 0f)
            {
                hitShield.Hp = 0f;
                hitShield.Active = 0;
                hitShield.Depletions++;
                emptied = 1;
            }
            d.Shields[best] = hitShield;
            double2 at = pr.Prev + (next - pr.Prev) * bestT;
            Cue(ref d, CombatEventKind.ShieldAbsorb, -1, hitShield.ExtKey, dmg, at, emptied);
            // EMG1-BUS-01：evt.absorb（Other = 护盾外部键，不是单位）与终结（Code = 被吸收）；残骸 / 固态斑块吸收随 EMG1-ENT-01 / EMG2-MAT-01。
            EmgProjEvent(ref d, ref pr, EmgEventKind.Absorb, hitShield.ExtKey, EmgEntKind.None, dmg, 0f, 0, at);
            EmgProjEvent(ref d, ref pr, EmgEventKind.Expire, 0, EmgEntKind.None, 0f, 0f, EmgCode.ExpireAbsorbed, at);
            return true;
        }

        /// <summary>FG6-DEF-02：护盾每步回复 RegenPerSec × dt（不超过上限）。展开与否不在这里改（耗尽在吸收时收起，重新展开由热更层状态机写）。</summary>
        private static void StepShields(ref CombatData d, float dt)
        {
            for (int s = 0; s < d.Shields.Length; s++)
            {
                CombatShield sh = d.Shields[s];
                if (sh.RegenPerSec > 0f && sh.Hp < sh.MaxHp)
                {
                    sh.Hp = math.min(sh.MaxHp, sh.Hp + sh.RegenPerSec * dt);
                    d.Shields[s] = sh;
                }
            }
        }

        /// <summary>线段 a→b 与圆的最早交点参数 t∈[0,1]；不相交返回 -1。起点已在圆内返回 0。</summary>
        private static double SegmentCircleT(double2 a, double2 b, double2 c, double r)
        {
            double2 f = a - c;
            if (math.lengthsq(f) <= r * r)
            {
                return 0;
            }
            double2 dv = b - a;
            double A = math.lengthsq(dv);
            if (A < 1e-12)
            {
                return -1;
            }
            double B = 2 * math.dot(f, dv);
            double C = math.lengthsq(f) - r * r;
            double disc = B * B - 4 * A * C;
            if (disc < 0)
            {
                return -1;
            }
            double t = (-B - math.sqrt(disc)) / (2 * A);
            return t >= 0 && t <= 1 ? t : -1;
        }

        // ─────────────────────────────── 兴趣点 ───────────────────────────────

        private static void StepPois(ref CombatData d)
        {
            for (int q = 0; q < d.Pois.Length; q++)
            {
                if (d.PoiReached[q] != 0)
                {
                    continue;
                }
                float3 poi = d.Pois[q];
                double2 c = new double2(poi.x, poi.y);
                for (int k = 0; k < d.Count; k++)
                {
                    if (!d.IsAlive(k) || d.Faction[k] != (byte)CombatFaction.Player || d.Kind[k] != (byte)CombatUnitKind.Machine)
                    {
                        continue;
                    }
                    if (math.distance(d.Pos[k], c) <= poi.z)
                    {
                        d.PoiReached[q] = 1;
                        Gameplay(ref d, CombatEventKind.PoiReached, k, q, 0f, 0f, c, 0, 0);
                        break;
                    }
                }
            }
        }

        // ─────────────────────────────── 寻路（FG0-ARCH-06）───────────────────────────────

        // shortcut: CombatCommand.Stuck 低 7 位是受阻次数、最高位是“已从当前位置重新要过一次路线”的重试记号（EMGR-NAV-01，不改快照布局）；要记更多状态时拆字段并升 FormatVersion
        public const byte StuckRetryBit = 0x80;

        /// <summary>命令的受阻次数（<see cref="CombatCommand.Stuck"/> 低 7 位；读次数的地方一律用它）。</summary>
        public static int StuckCount(in CombatCommand cmd) => cmd.Stuck & 0x7F;

        /// <summary>世界坐标 → 格子（格心在整数处，四舍五入到最近格心）。与寻路内核、热更层的换算一致。</summary>
        public static int2 CellOf(double2 p) => new int2((int)math.floor(p.x + 0.5), (int)math.floor(p.y + 0.5));

        public static byte ClassOf(ref CombatData d, int i) =>
            d.Faction[i] == (byte)CombatFaction.Player
                ? (d.NavClass.IsCreated && i >= 0 && i < d.Count ? d.NavClass[i] : NavConst.ClassPlayer)
                : NavConst.ClassHostile;

        private static bool Walkable(ref CombatData d, int2 cell, int cls) => NavGridOps.Passable(ref d.Nav, cell, cls);

        /// <summary>
        /// 一步移动的格网碰撞（只在 <see cref="CombatConfig.NavEnabled"/> 的地点）：目标格走不了时先试只沿 x、再试只沿 y（贴边滑动），都不行就不动；
        /// 斜着跨格时两侧都被挡也算撞上（不从两个障碍之间的缝里挤过去）。单位本身站在不可走的格子里（被新建筑压住）时放行，让它走出来。
        /// </summary>
        public static double2 MoveCollide(ref CombatData d, int i, double2 from, double2 to) =>
            MoveCollideCore(ref d, i, from, to, out _);

        /// <summary>
        /// 格网离散碰撞 + 连续半径推挤核心：
        /// <paramref name="cellBlocked"/> 仅在离散格跃迁未直接采纳目标 <paramref name="to"/>（撞入不可走格或斜角双侧夹挡）时置 true；
        /// 后续 <see cref="ResolveTerrainRadiusPush"/> 在可行格内执行的连续贴墙切向滑移不置 <paramref name="cellBlocked"/>，
        /// 避免 <see cref="FollowRoute"/> 将正常擦边滑移误判为离线阻挡而触发路点回退乒乓死循环。
        /// </summary>
        private static double2 MoveCollideCore(ref CombatData d, int i, double2 from, double2 to, out bool cellBlocked)
        {
            cellBlocked = false;
            if (IsStuck(ref d, i))
            {
                return from; // EMG2-REACT-01（C06 bhv.stick）：粘住期间不能移动、不受推动
            }
            to = EmgBlockClamp(ref d, i, from, to); // EMG2-REACT-01（ADR ⑯）：阻路斑块不可进入（离地单位不受阻）
            bool isAir = i >= 0 && i < d.Count && IsAir(ref d, i);
            if (!HasActiveNav(ref d))
            {
                if (d.Config.HardObstaclePush != 0 && !isAir)
                {
                    return PushOutOfHardCirclesAndBlockers(ref d, i, from, to);
                }
                return to;
            }
            if (isAir)
            {
                if (d.Nav.IsCreated && d.Nav.S[0].CoordLimit > 0)
                {
                    int lim = d.Nav.S[0].CoordLimit;
                    to = new double2(math.clamp(to.x, -lim, lim), math.clamp(to.y, -lim, lim));
                }
                return to; // 空中单位不受地面/水域地形格阻挡，仅钳制在世界坐标边界内
            }
            int cls = ClassOf(ref d, i);
            int2 cf = CellOf(from);
            int2 ct = CellOf(to);
            if (!Walkable(ref d, cf, cls))
            {
                // 已误入不可走格时：只允许向更易脱困的方向移动，同时若开启 HardObstaclePush 仍推出静态实体边界，禁止自由横穿整栋建筑
                if (d.Config.HardObstaclePush != 0 && !Walkable(ref d, ct, cls))
                {
                    return PushOutOfHardCirclesAndBlockers(ref d, i, from, to);
                }
                return to;
            }

            double2 cand = from;
            if (ct.x == cf.x && ct.y == cf.y)
            {
                cand = to;
            }
            else
            {
                bool diag = ct.x != cf.x && ct.y != cf.y;
                if (Walkable(ref d, ct, cls) && (!diag || (Walkable(ref d, new int2(ct.x, cf.y), cls) && Walkable(ref d, new int2(cf.x, ct.y), cls))))
                {
                    cand = to;
                }
                else
                {
                    cellBlocked = true;
                    var ax = new double2(to.x, from.y);
                    if (Walkable(ref d, CellOf(ax), cls))
                    {
                        cand = ax;
                    }
                    else
                    {
                        var ay = new double2(from.x, to.y);
                        if (Walkable(ref d, CellOf(ay), cls))
                        {
                            cand = ay;
                        }
                    }
                }
            }

            return ResolveTerrainRadiusPush(ref d, i, cls, from, cand);
        }

        /// <summary>
        /// 精细化无极地形碰撞推挤（Burst 零分配）：
        /// - 建筑/围墙格维持 gridR <= 0.44m（夹壁/门洞 <= 0.36m），保证 1 格门洞与贴墙工位 100% 可达；
        /// - 自然山体/水域格启用全尺寸自然障碍推挤 naturalGridR <= 0.68m（仅夹壁/门洞降径 <= 0.36m），防车体 Visual 穿山、穿水；
        /// - 独立 3D 岩石/悬崖碰撞圆 d.TerrainCircles 执行全半径 circleR <= 0.72m 圆弧滑移；
        /// - 贴墙初态按 distFrom 自适应收口，避免弹飞或把老测试单位推入不可走格。
        /// </summary>
        private static double2 ResolveTerrainRadiusPush(ref CombatData d, int i, int cls, double2 from, double2 cand)
        {
            float unitR = (i >= 0 && i < d.Count && d.Radius.IsCreated) ? d.Radius[i] : 0f;
            if (unitR <= 0.05f)
            {
                return cand;
            }

            double buildGridR = math.clamp(unitR * 0.44, 0.25, 0.44);
            double naturalGridR = math.clamp(unitR * 0.68, 0.32, 0.68); // 开放自然崖壁防穿山；夹壁/门洞已在下方按 oppBlockedX/Y 降径 <= 0.36
            double circleR = math.clamp(unitR * 0.68, 0.32, 0.72);
            double2 cur = cand;
            int2 cc = CellOf(cur);

            bool pinchX = !Walkable(ref d, new int2(cc.x - 1, cc.y), cls) && !Walkable(ref d, new int2(cc.x + 1, cc.y), cls);
            bool pinchY = !Walkable(ref d, new int2(cc.x, cc.y - 1), cls) && !Walkable(ref d, new int2(cc.x, cc.y + 1), cls);
            double effBuildRX = pinchX ? math.min(buildGridR, 0.36) : buildGridR;
            double effBuildRY = pinchY ? math.min(buildGridR, 0.36) : buildGridR;
            double effBuildCorner = (pinchX || pinchY) ? math.min(buildGridR, 0.36) : buildGridR;

            for (int iter = 0; iter < 2; iter++)
            {
                int2 center = CellOf(cur);
                for (int dy = -1; dy <= 1; dy++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0)
                        {
                            continue;
                        }
                        int gx = center.x + dx;
                        int gy = center.y + dy;
                        ushort nbCell = NavGridOps.CellAt(ref d.Nav, gx, gy);
                        if (!NavGridOps.IsBlockedClass(nbCell, cls))
                        {
                            continue;
                        }

                        double minX = gx - 0.5;
                        double maxX = gx + 0.5;
                        double minY = gy - 0.5;
                        double maxY = gy + 0.5;

                        double2 fromClamped = new double2(math.clamp(from.x, minX, maxX), math.clamp(from.y, minY, maxY));
                        double distFrom = math.distance(from, fromClamped);
                        double axisR = (dx != 0 && dy == 0) ? effBuildRX : ((dy != 0 && dx == 0) ? effBuildRY : effBuildCorner);

                        if (NavGridOps.IsNaturalObstacle(nbCell) && !pinchX && !pinchY)
                        {
                            bool oppBlockedX = !Walkable(ref d, new int2(center.x - dx, center.y), cls);
                            bool oppBlockedY = !Walkable(ref d, new int2(center.x, center.y - dy), cls);
                            if (!oppBlockedX && !oppBlockedY)
                            {
                                axisR = naturalGridR;
                            }
                        }

                        if (dx != 0 && dy != 0)
                        {
                            // 若门洞口正对斜角对侧存在不可走格，自动降径避免大车被门框角点卡在入口外
                            bool cornerPinch = !Walkable(ref d, new int2(center.x - dx, center.y + dy), cls) ||
                                               !Walkable(ref d, new int2(center.x + dx, center.y - dy), cls);
                            if (cornerPinch)
                            {
                                axisR = math.min(axisR, 0.36);
                            }
                        }
                        double stepR = math.min(axisR, math.max(distFrom, 0.05));

                        double2 curClamped = new double2(math.clamp(cur.x, minX, maxX), math.clamp(cur.y, minY, maxY));
                        double2 delta = cur - curClamped;
                        double dist = math.length(delta);
                        if (dist < stepR)
                        {
                            if (dist > 1e-6)
                            {
                                cur = curClamped + (delta / dist) * stepR;
                            }
                            else
                            {
                                cur = from;
                            }
                        }
                    }
                }
            }

            // 连续地形障碍圆推挤（16m 空间哈希 O(1) 查询）+ 区域静态硬阻挡集合（建筑 AABB / 残骸 / 墙体 / 立柱圆）
            cur = PushOutOfHardCirclesAndBlockers(ref d, i, from, cur);

            return Walkable(ref d, CellOf(cur), cls) ? cur : cand;
        }

        private static double2 PushOutOfHardCirclesAndBlockers(ref CombatData d, int i, double2 from, double2 cand)
        {
            float unitR = (i >= 0 && i < d.Count && d.Radius.IsCreated) ? d.Radius[i] : 0f;
            if (unitR <= 0.05f || (i >= 0 && i < d.Count && ChsAirborne(ref d, i)))
            {
                return cand;
            }

            double circleR = math.clamp(unitR * 0.68, 0.32, 0.72);
            double2 cur = cand;

            // 1) 静态硬阻挡集合（建筑精确 AABB 或残骸/立柱/墙圆；数量通常几十到数百，零分配）
            if (d.StaticBlockers.IsCreated && d.StaticBlockers.Length > 0)
            {
                for (int iter = 0; iter < 2; iter++)
                {
                    for (int b = 0; b < d.StaticBlockers.Length; b++)
                    {
                        float4 blk = d.StaticBlockers[b];
                        if (blk.w > 0f)
                        {
                            // AABB: center = (blk.x, blk.y), half = (blk.z, blk.w)
                            double minX = blk.x - blk.z;
                            double maxX = blk.x + blk.z;
                            double minY = blk.y - blk.w;
                            double maxY = blk.y + blk.w;
                            double2 fromClamped = new double2(math.clamp(from.x, minX, maxX), math.clamp(from.y, minY, maxY));
                            double distFrom = math.distance(from, fromClamped);
                            double stepR = math.min(circleR, math.max(distFrom, 0.05));

                            double2 curClamped = new double2(math.clamp(cur.x, minX, maxX), math.clamp(cur.y, minY, maxY));
                            double2 delta = cur - curClamped;
                            double dist = math.length(delta);
                            if (dist < stepR)
                            {
                                if (dist > 1e-6)
                                {
                                    cur = curClamped + (delta / dist) * stepR;
                                }
                                else
                                {
                                    cur = PushOutFromAabbCenter(from, minX, maxX, minY, maxY, stepR, cur);
                                }
                            }
                        }
                        else if (blk.z > 0.01f)
                        {
                            // Circle: center = (blk.x, blk.y), radius = blk.z
                            double2 c = new double2(blk.x, blk.y);
                            double distFrom = math.distance(from, c);
                            double stepCircleR = math.min((double)blk.z + circleR, math.max(distFrom, (double)blk.z));
                            double2 delta = cur - c;
                            double dist = math.length(delta);
                            if (dist < stepCircleR)
                            {
                                if (dist > 1e-6)
                                {
                                    cur = c + (delta / dist) * stepCircleR;
                                }
                                else
                                {
                                    double2 back = from - c;
                                    double blen = math.length(back);
                                    cur = blen > 1e-6 ? c + (back / blen) * stepCircleR : from;
                                }
                            }
                        }
                    }
                }
            }

            // 2) GenV6 地形/废墟/桥墩/生态树岩连续圆（16m 空间哈希 3x3 邻格 O(1) 查询）
            if (d.TerrainCircles.IsCreated && d.TerrainCircles.Length > 0)
            {
                if (d.TerrainCircleGrid.IsCreated && d.TerrainCircleGrid.Count > 0 && d.TerrainCircleGridIndices.IsCreated)
                {
                    const float invCell = 1f / 16f;
                    int gx = (int)math.floor(cur.x * invCell);
                    int gz = (int)math.floor(cur.y * invCell);
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int key = (((gx + dx) & 0xFFFF) << 16) | ((gz + dz) & 0xFFFF);
                            if (!d.TerrainCircleGrid.TryGetValue(key, out int2 span))
                            {
                                continue;
                            }
                            int end = span.x + span.y;
                            for (int k = span.x; k < end; k++)
                            {
                                PushOutSingleTerrainCircle(ref d, d.TerrainCircleGridIndices[k], from, circleR, ref cur);
                            }
                        }
                    }
                }
                else
                {
                    for (int o = 0; o < d.TerrainCircles.Length; o++)
                    {
                        PushOutSingleTerrainCircle(ref d, o, from, circleR, ref cur);
                    }
                }
            }

            return cur;
        }

        private static void PushOutSingleTerrainCircle(ref CombatData d, int o, double2 from, double circleR, ref double2 cur)
        {
            float3 ob = d.TerrainCircles[o];
            if (ob.z <= 0.01f)
            {
                return;
            }
            double maxRange = ob.z + circleR + 1.0;
            if (math.abs(cur.x - ob.x) > maxRange || math.abs(cur.y - ob.y) > maxRange)
            {
                return;
            }
            double2 c = new double2(ob.x, ob.y);
            double distFrom = math.distance(from, c);
            double stepCircleR = math.min((double)ob.z + circleR, math.max(distFrom, (double)ob.z));
            double2 delta = cur - c;
            double dist = math.length(delta);
            if (dist < stepCircleR)
            {
                if (dist > 1e-6)
                {
                    cur = c + (delta / dist) * stepCircleR;
                }
                else
                {
                    cur = from;
                }
            }
        }

        private static double2 PushOutFromAabbCenter(double2 from, double minX, double maxX, double minY, double maxY, double stepR, double2 fallback)
        {
            double dl = math.abs(from.x - minX);
            double dr = math.abs(maxX - from.x);
            double db = math.abs(from.y - minY);
            double dt = math.abs(maxY - from.y);
            double m = math.min(math.min(dl, dr), math.min(db, dt));
            if (m == dl) return new double2(minX - stepR, from.y);
            if (m == dr) return new double2(maxX + stepR, from.y);
            if (m == db) return new double2(from.x, minY - stepR);
            if (m == dt) return new double2(from.x, maxY + stepR);
            return fallback;
        }

        private static bool HasAdjacentNaturalObstacle(ref CombatData d, int2 cell, int cls)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    ushort nbCell = NavGridOps.CellAt(ref d.Nav, cell.x + dx, cell.y + dy);
                    if (NavGridOps.IsBlockedClass(nbCell, cls) && NavGridOps.IsNaturalObstacle(nbCell))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static void DropRoute(ref CombatData d, int i)
        {
            CombatScalars s = d.Scalars[0];
            s.RouteGarbage += d.RouteLen[i];
            d.Scalars[0] = s;
            d.RouteLen[i] = 0;
            d.RouteIdx[i] = 0;
        }

        /// <summary>发出一条寻路请求（序号递增；等固定延迟后的结果，有旧路线时继续沿它移动）。</summary>
        private static void EmitNavRequest(ref CombatData d, int i, int2 goal, byte flags)
        {
            CombatScalars s = d.Scalars[0];
            s.NextNavSerial++;
            d.Scalars[0] = s;
            d.NavSerial[i] = s.NextNavSerial;
            d.NavSt[i] = (byte)CombatNavState.Awaiting;
            d.NavFail[i] = 0;
            d.NavOut.Add(new CombatNavRequest
            {
                UnitId = d.Id[i],
                Serial = s.NextNavSerial,
                Start = CellOf(d.Pos[i]),
                Goal = goal,
                Class = ClassOf(ref d, i),
                Flags = flags,
            });
        }

        /// <summary>当前要走向的点：路线的下一个路点；最后一段走向精确终点。</summary>
        private static double2 RouteTarget(ref CombatData d, int i, int idx)
        {
            int len = d.RouteLen[i];
            if (idx >= len - 1)
            {
                return d.RouteEnd[i];
            }
            int2 c = d.RoutePts[d.RouteOff[i] + idx];
            return new double2(c.x, c.y);
        }

        /// <summary>沿路线走 speed × dt（一步里可以连续越过几个路点），终点处停住；最后按格网碰撞落位。</summary>
        private static void FollowRoute(ref CombatData d, int i, float speed, float dt)
        {
            double remaining = speed * dt;
            double2 p0 = d.Pos[i];
            double2 p = p0;
            int idx = d.RouteIdx[i];
            int len = d.RouteLen[i];
            int cls = ClassOf(ref d, i);
            for (int guard = 0; guard < 8 && remaining > 1e-12; guard++)
            {
                double2 target = RouteTarget(ref d, i, idx);
                double2 to = target - p;
                double dist = math.length(to);
                if (idx < len - 1 && HasAdjacentNaturalObstacle(ref d, CellOf(target), cls))
                {
                    double reachDist = math.max(remaining, 0.36);
                    if (dist <= reachDist)
                    {
                        idx++;
                        continue;
                    }
                }
                if (dist <= remaining)
                {
                    p = target;
                    remaining -= dist;
                    if (idx < len)
                    {
                        idx++;
                    }
                    else
                    {
                        break;
                    }
                }
                else
                {
                    p += to / dist * remaining;
                    remaining = 0;
                }
            }
            d.RouteIdx[i] = idx;
            double2 moved = MoveCollideCore(ref d, i, p0, p, out bool cellBlocked);
            double want2 = math.distancesq(p0, p);
            double moved2 = math.distancesq(p0, moved);
            // 轻量圆形障碍切向滑绕：单步位移被圆形障碍（TerrainCircles/StaticBlockers）削减 >50%（moved2 < 0.25*want2）时沿切线偏转 1 步
            if (!cellBlocked && want2 > 1e-8 && moved2 < 0.25 * want2 && idx < len)
            {
                double wantLen = math.sqrt(want2);
                float2 wantDir = (float2)((p - p0) / wantLen);
                if (FindBlockingObstacle(ref d, p0, wantDir, out double2 obsPos))
                {
                    double2 toObs = obsPos - p0;
                    double2 perp = new double2(-wantDir.y, wantDir.x);
                    double side = math.dot(perp, toObs) >= 0.0 ? -1.0 : 1.0;
                    double2 slideDir = math.normalizesafe((double2)wantDir * 0.45 + perp * (side * 0.90), perp * side);
                    double2 slideCand = p0 + slideDir * wantLen;
                    double2 slideMoved = MoveCollideCore(ref d, i, p0, slideCand, out bool slideCellBlocked);
                    if (!slideCellBlocked && math.distancesq(p0, slideMoved) > moved2 + 1e-6)
                    {
                        moved = slideMoved;
                        moved2 = math.distancesq(p0, moved);
                    }
                }
            }
            d.Pos[i] = moved; d.PosEpoch++;
            // EMGR-NAV-01 ③（FG-GAP-136，种子 42 实测）：被分离推开 / 贴边滑动离开规划的直线段后，从实际位置直奔下一个路点会穿过不可走格，
            // 动作正好顺着格边时贴边滑动也滑不动 → 原地站桩。仅在真正发生离散格阻挡（cellBlocked）且走出不到一半、或净位移几乎为零（顶死墙面）时回退 RouteIdx；
            // 绝不对 ResolveTerrainRadiusPush 正常的擦边切向滑移误回退（否则与拉直线段构成无限乒乓活锁）。
            if (idx > 0 && idx < len && HasActiveNav(ref d) && !IsStuck(ref d, i) && want2 > 1e-12
                && (cellBlocked ? moved2 < 0.25 * want2 : moved2 < 1e-6 * want2))
            {
                int2 cur = CellOf(moved);
                if (!NavSearch.LineClear(ref d.Nav, cur, CellOf(RouteTarget(ref d, i, idx)), cls))
                {
                    for (int k = idx - 1; k >= 0; k--)
                    {
                        if (NavSearch.LineClear(ref d.Nav, cur, CellOf(RouteTarget(ref d, i, k)), cls))
                        {
                            d.RouteIdx[i] = k;
                            break;
                        }
                    }
                }
            }
        }

        /// <summary>沿路线剩余的长度（受阻判定、热更层赶路看门狗用）。</summary>
        public static double RemainingRouteLength(ref CombatData d, int i)
        {
            double2 p = d.Pos[i];
            int len = d.RouteLen[i];
            int idx = d.RouteIdx[i];
            double sum = 0;
            for (int k = idx; ; k++)
            {
                double2 t = RouteTarget(ref d, i, k);
                sum += math.distance(p, t);
                p = t;
                if (k >= len - 1)
                {
                    break;
                }
            }
            return sum;
        }

        /// <summary>
        /// 寻路地点的移动命令（移动 / 守备 / 撤退 / 工作赶路）：需要路线时发请求，有旧路线则继续走；拿到新路线替换；失败以“无法到达”结束。
        /// 到达判定与 Demo 一致（进入到达半径；工作赶路对齐到目标点），但只在最后一段（直线可见终点）上判，不会隔着墙“到达”。
        /// </summary>
        private static bool TickNavMove(ref CombatData d, int i, ref CombatCommand cmd, float dt, out CombatEndReason reason)
        {
            reason = CombatEndReason.None;
            double2 pos = d.Pos[i];
            double arrive2 = (double)cmd.Arrive * cmd.Arrive;
            var st = (CombatNavState)d.NavSt[i];
            if (st == CombatNavState.None || st == CombatNavState.NeedRoute)
            {
                if (math.distancesq(pos, cmd.Pos) <= arrive2 && NavSearch.LineClear(ref d.Nav, CellOf(pos), CellOf(cmd.Pos), ClassOf(ref d, i)))
                {
                    if (cmd.Kind == CombatCommandKind.Guard)
                    {
                        DropRoute(ref d, i);
                        return false;
                    }
                    if (cmd.Kind == CombatCommandKind.WorkMove)
                    {
                        d.Pos[i] = cmd.Pos; d.PosEpoch++;
                    }
                    reason = CombatEndReason.Arrived;
                    return true;
                }
                EmitNavRequest(ref d, i, CellOf(cmd.Pos), 0);
                cmd.HasLast = 0; // 新路线（含新障碍绕路）的历史最小剩余路程重新起算，不拿旧路线的短距离比对新绕路
                st = CombatNavState.Awaiting;
            }
            if (st == CombatNavState.Awaiting)
            {
                if (d.RouteLen[i] > 0)
                {
                    // 不以旧终点判定新命令完成，也不把寻路延迟计入停滞看门狗。
                    FollowRoute(ref d, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
                }
                return false;
            }
            if (st == CombatNavState.Failed)
            {
                reason = CombatEndReason.Unreachable;
                return true;
            }
            int len = d.RouteLen[i];
            int idx = d.RouteIdx[i];
            double2 end = d.RouteEnd[i];
            int moveCls = ClassOf(ref d, i);
            int2 endCell = CellOf(end);
            double effArrive2 = arrive2;
            if (idx >= len - 1 && HasAdjacentNaturalObstacle(ref d, endCell, moveCls))
            {
                effArrive2 = math.max(arrive2, 0.36 * 0.36);
            }
            bool arrivedEnd = idx >= len - 1 && math.distancesq(pos, end) <= effArrive2
                              && (effArrive2 <= arrive2 || NavSearch.LineClear(ref d.Nav, CellOf(pos), endCell, moveCls));
            if (arrivedEnd)
            {
                if (cmd.Kind == CombatCommandKind.Guard)
                {
                    return false; // 持久命令：到位后一直守到取消。
                }
                if (cmd.Kind == CombatCommandKind.WorkMove && Walkable(ref d, endCell, moveCls))
                {
                    d.Pos[i] = end; d.PosEpoch++;
                }
                reason = CombatEndReason.Arrived;
                return true;
            }
            FollowRoute(ref d, i, ChillSpeed(ref d, i, d.Speed[i]), dt);
            if (cmd.Kind == CombatCommandKind.WorkMove)
            {
                return false; // 工作赶路的停滞看门狗在热更层（按剩余路线长度）。
            }
            // 路径受阻判定（Demo TrackProgressAndMaybeGiveUp）：按剩余路线长度每隔 ProgressInterval 秒核对一次。
            cmd.ProgTimer -= dt;
            if (cmd.ProgTimer > 0f)
            {
                return false;
            }
            cmd.ProgTimer = d.Config.ProgressInterval;
            if (NavStuckStrike(ref d, i, ref cmd, pos))
            {
                reason = CombatEndReason.Stuck;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 寻路命令的受阻看门狗（移动类命令与攻击绕障共用；调用方按 ProgressInterval 节拍调用）：按剩余路线长度核对进度。
        /// 无进展累计到 MaxStuckStrikes 时，第一次先从当前位置重新要一次路线（重寻记号置位、清进度记录，FG-GAP-136），
        /// 重寻后仍无进展才返回 true（以“受阻”结束）；有进展连记号一起清零（之后再卡住可再重寻一次）。
        /// </summary>
        private static bool NavStuckStrike(ref CombatData d, int i, ref CombatCommand cmd, double2 pos)
        {
            float distNow = (float)RemainingRouteLength(ref d, i);
            if (cmd.HasLast == 0)
            {
                // 第一次核对（新命令 / 重寻后的新路线）只记历史最小剩余路程，不算进展、不清计数与重寻记号
                cmd.LastDist = distNow;
                cmd.HasLast = 1;
                return false;
            }
            bool progressed = (cmd.LastDist - distNow) >= d.Config.MinProgress || distNow <= cmd.Arrive;
            if (progressed)
            {
                cmd.LastDist = math.min(cmd.LastDist, distNow);
                cmd.Stuck = 0;
                return false;
            }
            // 未创历史新低（含路点回退导致 distNow > cmd.LastDist）时绝不把 LastDist 改大，防止乒乓振荡清零看门狗。
            int strikes = StuckCount(cmd) + 1;
            if (strikes < d.Config.MaxStuckStrikes)
            {
                cmd.Stuck = (byte)((cmd.Stuck & StuckRetryBit) | strikes);
                Gameplay(ref d, CombatEventKind.CommandStuckStrike, i, 0, strikes, d.Config.MaxStuckStrikes, pos, 0, (byte)cmd.Kind);
                return false;
            }
            if ((cmd.Stuck & StuckRetryBit) == 0)
            {
                cmd.Stuck = StuckRetryBit;
                cmd.HasLast = 0;
                d.NavSt[i] = (byte)CombatNavState.NeedRoute;
                return false;
            }
            return true;
        }

        /// <summary>突袭者没有目标时沿路线走向目标点（到了就停；路线失败则原地待命，计数由寻路内核给出）。</summary>
        internal static void RaiderRouteMove(ref CombatData d, int i, float speed, float dt)
        {
            double2 pos = d.Pos[i];
            double2 home = d.Home[i];
            var st = (CombatNavState)d.NavSt[i];
            if (st == CombatNavState.None || st == CombatNavState.NeedRoute)
            {
                if (math.distancesq(pos, home) <= 0.25)
                {
                    return;
                }
                EmitNavRequest(ref d, i, CellOf(home), (byte)NavRequestFlags.AllowPartial);
                return;
            }
            if (st != CombatNavState.Following)
            {
                return;
            }
            if (d.RouteIdx[i] >= d.RouteLen[i] && math.distancesq(pos, d.RouteEnd[i]) <= 0.25)
            {
                return;
            }
            FollowRoute(ref d, i, speed, dt);
        }

        /// <summary>
        /// 分离（DEBT-FG0ARCH03-03）：同阵营、会移动的单位互相重叠时各自推开一半重叠量，每步至多 移动速度 × dt × SeparationFactor。
        /// 只看这一步开始时的位置（Prev），与遍历顺序无关；完全重合时按两者 ID 派生的固定方向推开。推开也受格网碰撞约束。
        /// </summary>
        internal static void Separate(ref CombatData d, ref CombatGrid grid, int i, float speed, float dt)
        {
            bool active = (d.Config.NavEnabled != 0 || d.Config.HardObstaclePush != 0);
            if (!active || d.Config.SeparationFactor <= 0f || !grid.HasUnits)
            {
                return;
            }
            if (d.Behavior[i] == (byte)CombatBehavior.None)
            {
                return;
            }
            bool possessed = d.Has(i, CombatUnitFlags.Possessed);
            if (possessed && d.Config.CrossFactionSeparation == 0)
            {
                return;
            }
            bool crossFaction = d.Config.CrossFactionSeparation != 0;
            double2 pi = d.Prev[i];
            float ri = d.Radius[i];
            double reach = ri + grid.MaxRadius;
            int x0 = math.max(grid.CellOf(pi.x - reach), grid.MinCx);
            int x1 = math.min(grid.CellOf(pi.x + reach), grid.MaxCx);
            int y0 = math.max(grid.CellOf(pi.y - reach), grid.MinCy);
            int y1 = math.min(grid.CellOf(pi.y + reach), grid.MaxCy);
            if (x0 > x1 || y0 > y1)
            {
                return;
            }
            byte faction = d.Faction[i];
            bool myAir = IsAir(ref d, i);
            double2 push = double2.zero;
            for (int cy = y0; cy <= y1; cy++)
            {
                for (int cx = x0; cx <= x1; cx++)
                {
                    if (!grid.TryGetCell(cx, cy, out int start, out int count))
                    {
                        continue;
                    }
                    for (int k = start; k < start + count; k++)
                    {
                        int j = grid.Slots[k];
                        if (j == i)
                        {
                            continue;
                        }
                        byte bj = d.Behavior[j];
                        bool jIsStaticStruct = bj == (byte)CombatBehavior.None && d.Radius[j] > 0.25f;
                        if (!jIsStaticStruct && bj != (byte)CombatBehavior.Raider && bj != (byte)CombatBehavior.Commanded && bj != (byte)CombatBehavior.AutoEngage)
                        {
                            continue;
                        }
                        if (!jIsStaticStruct && !crossFaction && d.Faction[j] != faction)
                        {
                            continue;
                        }
                        double2 dv = pi - d.Prev[j];
                        double min = ri + d.Radius[j];
                        double d2 = math.lengthsq(dv);
                        if (d2 >= min * min)
                        {
                            continue;
                        }
                        if (!d.IsAlive(j) || IsAir(ref d, j) != myAir)
                        {
                            continue; // FG10-FAC-01（审查修复）：只和同一层的单位分离（空中单位不挤地面单位）
                        }
                        double dist = math.sqrt(d2);
                        if (dist >= min)
                        {
                            continue;
                        }
                        double2 dir;
                        if (dist > 1e-6)
                        {
                            dir = dv / dist;
                        }
                        else
                        {
                            int a = math.min(d.Id[i], d.Id[j]);
                            int b = math.max(d.Id[i], d.Id[j]);
                            double ang = (math.hash(new int2(a, b)) & 0xFFFF) / 65536.0 * 6.283185307179586;
                            dir = new double2(math.cos(ang), math.sin(ang)) * (d.Id[i] < d.Id[j] ? 1.0 : -1.0);
                        }
                        // 对静止结构/冷却塔/噪声塔（Behavior.None）执行单向推开移动单位（全额重叠），避免机甲穿塔穿核
                        push += dir * ((min - dist) * (jIsStaticStruct ? 1.0 : 0.5));
                    }
                }
            }
            double len = math.length(push);
            if (len < 1e-9)
            {
                return;
            }
            double maxStep = speed * dt * d.Config.SeparationFactor;
            if (len > maxStep)
            {
                push *= maxStep / len;
            }
            double2 from = d.Pos[i];
            d.Pos[i] = MoveCollide(ref d, i, from, from + push); d.PosEpoch++;
        }

        /// <summary>路线池里作废的路点过半时按槽位顺序整理（确定性）。</summary>
        public static void MaybeCompactRoutes(ref CombatData d)
        {
            CombatScalars s = d.Scalars[0];
            if (s.RouteGarbage < 1024 || s.RouteGarbage * 2 < d.RoutePts.Length)
            {
                return;
            }
            var live = new NativeList<int2>(math.max(16, d.RoutePts.Length - s.RouteGarbage), Allocator.Temp);
            for (int i = 0; i < d.Count; i++)
            {
                int off = d.RouteOff[i];
                int len = d.RouteLen[i];
                d.RouteOff[i] = live.Length;
                for (int k = 0; k < len; k++)
                {
                    live.Add(d.RoutePts[off + k]);
                }
            }
            d.RoutePts.Clear();
            for (int k = 0; k < live.Length; k++)
            {
                d.RoutePts.Add(live[k]);
            }
            live.Dispose();
            s.RouteGarbage = 0;
            d.Scalars[0] = s;
        }

        /// <summary>地形变化后：剩余路线被挡时丢弃；正在等新路线的请求保留，其余重新要路线。返回失效的单位数。</summary>
        public static int InvalidateBlockedRoutes(ref CombatData d)
        {
            int n = 0;
            for (int i = 0; i < d.Count; i++)
            {
                var st = (CombatNavState)d.NavSt[i];
                if (!d.IsAlive(i) || d.RouteLen[i] == 0 || (st != CombatNavState.Following && st != CombatNavState.Awaiting))
                {
                    continue;
                }
                int len = d.RouteLen[i];
                int idx = d.RouteIdx[i];
                int cls = ClassOf(ref d, i);
                int2 prev = CellOf(d.Pos[i]);
                bool clear = true;
                bool inside = !Walkable(ref d, prev, cls);
                for (int k = idx; k < len && clear; k++)
                {
                    int2 q = d.RoutePts[d.RouteOff[i] + k];
                    if (!(inside && k == idx) && !NavSearch.LineClear(ref d.Nav, prev, q, cls))
                    {
                        clear = false;
                    }
                    prev = q;
                }
                if (clear)
                {
                    continue;
                }
                DropRoute(ref d, i);
                if (st != CombatNavState.Awaiting)
                {
                    d.NavSt[i] = (byte)CombatNavState.NeedRoute;
                }
                n++;
            }
            return n;
        }

        // ─────────────────────────────── 压实 ───────────────────────────────

        /// <summary>“阵亡即移除”的单位积累到一定比例时压实：保持存活单位的相对顺序（规范顺序不变），ID 不变，只改槽位映射。</summary>
        public static void MaybeCompact(ref CombatData d)
        {
            CombatScalars s = d.Scalars[0];
            int n = d.Count;
            if (s.Tombstones <= 0 || s.Tombstones < math.max(16, (int)(n * d.Config.CompactRatio)))
            {
                return;
            }
            Compact(ref d);
        }

        public static void Compact(ref CombatData d)
        {
            int n = d.Count;
            int write = 0;
            for (int r = 0; r < n; r++)
            {
                bool drop = !d.IsAlive(r) && d.Has(r, CombatUnitFlags.RemoveOnDeath);
                int id = d.Id[r];
                if (drop || id <= 0)
                {
                    if (id > 0 && id < d.SlotOfId.Length)
                    {
                        d.SlotOfId[id] = -1;
                    }
                    continue;
                }
                if (write != r)
                {
                    d.MoveSlot(r, write);
                }
                d.SlotOfId[id] = write;
                write++;
            }
            d.Truncate(write);
            CombatScalars s = d.Scalars[0];
            s.Tombstones = 0;
            s.Revision++;
            d.Scalars[0] = s;
            CombatCounters c = d.Counters[0];
            c.Compactions++;
            d.Counters[0] = c;
        }

        // ─────────────────────────────── 事件 ───────────────────────────────

        public static void Gameplay(ref CombatData d, CombatEventKind kind, int slot, int other, float v, float v2, double2 pos, byte code, byte code2)
        {
            d.Gameplay.Add(new CombatEvent
            {
                Kind = kind,
                Seq = NextSeq(ref d),
                Code = code,
                Code2 = code2,
                Unit = slot >= 0 && slot < d.Count ? d.Id[slot] : 0,
                Other = other,
                Value = v,
                Value2 = v2,
                Pos = pos,
            });
        }

        private static int NextSeq(ref CombatData d)
        {
            CombatScalars s = d.Scalars[0];
            int seq = ++s.EventSeq;
            d.Scalars[0] = s;
            return seq;
        }

        public static void Cue(ref CombatData d, CombatEventKind kind, int slot, int other, float v, double2 pos, byte code)
        {
            CombatScalars s = d.Scalars[0];
            if (s.CuesThisStep >= d.Config.MaxCueEventsPerStep)
            {
                CombatCounters c = d.Counters[0];
                c.CuesDropped++;
                d.Counters[0] = c;
                return;
            }
            s.CuesThisStep++;
            d.Scalars[0] = s;
            d.Cues.Add(new CombatEvent
            {
                Kind = kind,
                Seq = NextSeq(ref d),
                Code = code,
                Unit = slot >= 0 && slot < d.Count ? d.Id[slot] : 0,
                Other = other,
                Value = v,
                Pos = pos,
            });
        }
    }

    /// <summary>
    /// 每步重建的均匀空间网格（Allocator.Temp）：可被选中的存活单位按 (格键, 槽位) 排序，格键 → (起点, 个数)。
    /// 查询结果只由“比较规则”决定（最小距离、并列取槽位），与遍历顺序无关，所以是确定性的。
    /// </summary>
    public struct CombatGrid : IDisposable
    {
        public NativeArray<int> Slots;
        // FG-GAP-186：格 → (起点, 个数) 用开放寻址表（2 的幂、线性探测、个数 0 = 空位），代替 NativeParallelHashMap——
        // 上千发弹体每步要查几千次格，通用哈希表的 long 散列（cx ^ cy）在对角线上大量撞桶。表里存的 (起点, 个数) 与原来逐字相同。
        private NativeArray<long> _keys;
        private NativeArray<int2> _vals;
        private int _mask;
        private readonly float _cell;
        private readonly double _inv;
        public float MaxRadius;
        public int MinCx, MaxCx, MinCy, MaxCy;
        private bool _built;

        public bool HasUnits => _built && MinCx <= MaxCx;

        public CombatGrid(float cell)
        {
            _cell = math.max(CombatConst.MinGridCell, cell);
            _inv = 1.0 / _cell;
            Slots = default;
            _keys = default;
            _vals = default;
            _mask = 0;
            MaxRadius = 0f;
            MinCx = int.MaxValue;
            MaxCx = int.MinValue;
            MinCy = int.MaxValue;
            MaxCy = int.MinValue;
            _built = false;
        }

        public int CellOf(double v) => (int)math.floor(v * _inv);

        private static long Key(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

        private int Probe(long key) => (int)(((ulong)key * 11400714819323198485ul) >> 40) & _mask;

        public void Build(ref CombatData d)
        {
            // FG-GAP-186：计数分桶代替排序（O(n)）：按槽位升序逐个放进所属格，每格里的槽位顺序与原来“按 (格键, 槽位) 排序”逐字相同；
            // 各格在 Slots 里的先后不同，但所有调用方都只按 (起点, 个数) 读一格。
            int n = d.Count;
            var cellOf = new NativeArray<int>(math.max(1, n), Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            int size = math.ceilpow2(math.max(4, n * 2)); // 格数 ≤ 单位数，装载率 ≤ 1/2
            _mask = size - 1;
            _keys = new NativeArray<long>(size, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            _vals = new NativeArray<int2>(size, Allocator.Temp); // 清零：个数 0 = 空位
            MinCx = int.MaxValue;
            MaxCx = int.MinValue;
            MinCy = int.MaxValue;
            MaxCy = int.MinValue;
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                if (!d.IsAlive(i) || !d.Has(i, CombatUnitFlags.Targetable))
                {
                    cellOf[i] = -1;
                    continue;
                }
                double2 p = d.Pos[i];
                int gcx = CellOf(p.x);
                int gcy = CellOf(p.y);
                if (gcx < MinCx) MinCx = gcx;
                if (gcx > MaxCx) MaxCx = gcx;
                if (gcy < MinCy) MinCy = gcy;
                if (gcy > MaxCy) MaxCy = gcy;
                long key = Key(gcx, gcy);
                int h = Probe(key);
                while (_vals[h].y != 0 && _keys[h] != key)
                {
                    h = (h + 1) & _mask;
                }
                _keys[h] = key;
                _vals[h] = new int2(0, _vals[h].y + 1);
                cellOf[i] = h;
                m++;
                MaxRadius = math.max(MaxRadius, d.Radius[i]);
            }
            var fill = new NativeArray<int>(size, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            int run = 0;
            for (int h = 0; h < size; h++)
            {
                int c = _vals[h].y;
                if (c != 0)
                {
                    _vals[h] = new int2(run, c);
                    fill[h] = run;
                    run += c;
                }
            }
            Slots = new NativeArray<int>(math.max(1, m), Allocator.Temp);
            for (int i = 0; i < n; i++)
            {
                int h = cellOf[i];
                if (h >= 0)
                {
                    Slots[fill[h]++] = i;
                }
            }
            cellOf.Dispose();
            fill.Dispose();
            _built = true;
        }

        public bool TryGetCell(int cx, int cy, out int start, out int count)
        {
            if (_built)
            {
                long key = Key(cx, cy);
                for (int h = Probe(key); ; h = (h + 1) & _mask)
                {
                    int2 v = _vals[h];
                    if (v.y == 0)
                    {
                        break;
                    }
                    if (_keys[h] == key)
                    {
                        start = v.x;
                        count = v.y;
                        return true;
                    }
                }
            }
            start = 0;
            count = 0;
            return false;
        }

        public void Dispose()
        {
            if (!_built)
            {
                return;
            }
            Slots.Dispose();
            _keys.Dispose();
            _vals.Dispose();
            _built = false;
        }
    }
}
