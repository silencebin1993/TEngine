using Unity.Mathematics;

namespace BinGames.Sim.Combat
{
    /// <summary>
    /// EMG1-BUS-01 战斗事件总线（FG19 FGR-EMG-060～068；ADR-EMG-001 ④）：生产点只入队、不内联执行；一步里“5d 涌现总线”按 Seq 先进先出每步处理
    /// emg.bus.per_step（512）条，处理中新产生的追加到队尾、预算有剩本步继续，超出顺延到下一步（队列进快照，不丢）。
    /// 按需：地点级监听掩码（<see cref="CombatData.EmgListen"/>）一条比较判空，再按宿主节点的读端行过滤——没有程序读的事件不入队，近炸不求值。
    /// 分派：事件自带 (Prog, Node) → 该节点读这个事件端口的指令行，按槽位序最多唤起 8 条（多的计 FanoutCut）；链深已到 3 的事件不再生成后代（计 DepthCut）。
    /// 唤起触发读端之后的子载荷生成归 EMG1-TRIG-01、条件 / 感知读端之后的效果归 EMG1-FW-01 / FW-02（都经 <see cref="EmgTryEmitChild"/> 一类入口，受同一套链深约束）。
    /// 术语只用“战斗事件总线”（内核侧一律 Emg 前缀），与 FG10“事件导演”无关（FGR-EMG-068）。
    /// </summary>
    public static partial class CombatLogic
    {
        // ─────────────────────────────── 掩码与宿主 ───────────────────────────────

        private static uint EmgBit(EmgEventKind k) => 1u << (int)k;

        internal static bool EmgSiteListens(ref CombatData d, EmgEventKind k) => (d.EmgListen & EmgBit(k)) != 0;

        private static int EmgUnitProg(ref CombatData d, int slot)
        {
            int w = d.Weapon[slot];
            return w >= 0 && w < d.Weapons.Length ? d.Weapons[w].Program : -1;
        }

        /// <summary>宿主 (程序, 节点) 读事件 <paramref name="k"/> 的第一条读端行，在本节点“事件读端行”里的序号（每宿主 2 比特计数的位置）；没有这样的行返回 −1（= 没有监听，不入队）。
        /// O(本节点指令行数，≤ 128，通常个位数)。</summary>
        internal static int EmgReadSlot(ref CombatData d, int prog, int node, EmgEventKind k)
        {
            if (prog < 0 || prog >= d.EmgPrograms.Length || (d.EmgPrograms[prog].ListenMask & EmgBit(k)) == 0)
            {
                return -1;
            }
            EmgProgram p = d.EmgPrograms[prog];
            int ni = p.FirstNode + node;
            if (node < 0 || node >= p.NodeCount || ni >= d.EmgNodes.Length)
            {
                return -1;
            }
            EmgNode n = d.EmgNodes[ni];
            ushort port = (ushort)(EmgConst.EventPortBase + (int)k);
            int slot = 0;
            int end = math.min(n.FirstInstr + n.InstrCount, d.EmgInstrs.Length);
            for (int i = n.FirstInstr; i < end; i++)
            {
                EmgInstr x = d.EmgInstrs[i];
                if (x.Role < EmgConst.RoleTrigger || x.Role > EmgConst.RoleLastRead || x.Port <= EmgConst.EventPortBase || x.Port > EmgConst.EventPortBase + EmgConst.EventKinds)
                {
                    continue;
                }
                if (x.Port == port)
                {
                    return slot;
                }
                slot++;
            }
            return -1;
        }

        /// <summary>读端参数（定时秒 / 近炸半径）：本节点读 <paramref name="k"/> 的读端行 Param2 取大；都是 0 时取该事件触发的子节点的 TrigParam（编译器把触发写端的参数落在那里）。</summary>
        private static float EmgReadParam(ref CombatData d, int prog, int node, EmgEventKind k)
        {
            EmgProgram p = d.EmgPrograms[prog];
            EmgNode n = d.EmgNodes[p.FirstNode + node];
            ushort port = (ushort)(EmgConst.EventPortBase + (int)k);
            float best = 0f;
            int end = math.min(n.FirstInstr + n.InstrCount, d.EmgInstrs.Length);
            for (int i = n.FirstInstr; i < end; i++)
            {
                EmgInstr x = d.EmgInstrs[i];
                if (x.Port == port && x.Role >= EmgConst.RoleTrigger && x.Role <= EmgConst.RoleLastRead)
                {
                    best = math.max(best, x.Param2);
                }
            }
            if (best > 0f)
            {
                return best;
            }
            for (int j = 0; j < p.NodeCount && p.FirstNode + j < d.EmgNodes.Length; j++)
            {
                EmgNode c = d.EmgNodes[p.FirstNode + j];
                if (c.Parent == node && c.TrigEvent == k)
                {
                    best = math.max(best, c.TrigParam);
                }
            }
            return best;
        }

        // ─────────────────────────────── 入队 ───────────────────────────────

        /// <summary>入队一条事件：总线发 Seq；Chain = 0 时开一条新因果链。积压到 BusCapacity − 32 起先合并（<see cref="EmgConst.MergeHeadroom"/>），计数不丢。</summary>
        internal static void EmgEmit(ref CombatData d, EmgEvent e)
        {
            EmgScalars es = d.EmgS[0];
            EmgBusStats st = d.EmgStats[0];
            int pending = d.EmgBus.Length - es.BusHead;
            if (pending >= EmgConst.BusCapacity - EmgConst.MergeHeadroom && EmgTryMerge(ref d, es, e))
            {
                st.Merged++;
                d.EmgStats[0] = st;
                d.EmgPortCount[(int)e.Kind] = d.EmgPortCount[(int)e.Kind] + 1; // 合并的计数不丢（EMG1-CHAIN-01 端口计数同口径）
                return;
            }
            if (pending >= EmgConst.BusCapacity)
            {
                st.Lost++;
                d.EmgStats[0] = st;
                return;
            }
            bool opened = e.Chain == 0;
            if (opened)
            {
                e.Chain = es.NextChain++;
            }
            e.Seq = es.EmgSeq;
            es.EmgSeq = unchecked(es.EmgSeq + 1);
            d.EmgS[0] = es;
            d.EmgBus.Add(e);
            st.Enqueued++;
            st.MaxPending = math.max(st.MaxPending, pending + 1);
            d.EmgStats[0] = st;
            d.EmgKindEnq[(int)e.Kind] = d.EmgKindEnq[(int)e.Kind] + 1;
            d.EmgPortCount[(int)e.Kind] = d.EmgPortCount[(int)e.Kind] + 1; // EMG1-CHAIN-01：按端口的可靠计数（进快照）
            if (opened)
            {
                EmgChainLog(ref d, EmgChainNode.Inject, e.Chain, e.Depth, (int)e.Kind, e.EntKind == EmgEntKind.Unit ? e.Ent : 0, e.Pos); // 不在任何出手里的事件开新链
            }
        }

        /// <summary>积压保护（ADR ④）：先找同一步、同类同源（宿主程序 / 节点 / 实体 / Code 相同）的一条，找不到再找队尾 MergeScan 条里同类的一条；Value 累加、Code2 记合并数。
        /// 两轮都只看队尾 MergeScan 条：O(1) / 条，且只是队列内容的函数（连续跑与存读档后续跑合并到同一条）。</summary>
        private static bool EmgTryMerge(ref CombatData d, in EmgScalars es, in EmgEvent e)
        {
            int head = es.BusHead;
            int last = d.EmgBus.Length - 1;
            int add = 1 + e.Code2;
            int found = -1;
            for (int i = last, n = 0; i >= head && n < EmgConst.MergeScan; i--, n++)
            {
                EmgEvent x = d.EmgBus[i];
                if (unchecked(x.Seq - es.StepFirstSeq) < 0)
                {
                    break;
                }
                if (x.Kind == e.Kind && x.EntKind == e.EntKind && x.Ent == e.Ent && x.Prog == e.Prog && x.Node == e.Node && x.Code == e.Code && x.Code2 + add <= ushort.MaxValue)
                {
                    found = i;
                    break;
                }
            }
            for (int i = last, n = 0; found < 0 && i >= head && n < EmgConst.MergeScan; i--, n++)
            {
                EmgEvent x = d.EmgBus[i];
                if (x.Kind == e.Kind && x.Code2 + add <= ushort.MaxValue)
                {
                    found = i;
                }
            }
            if (found < 0)
            {
                return false;
            }
            EmgEvent t = d.EmgBus[found];
            t.Value += e.Value;
            t.Code2 = (ushort)(t.Code2 + add);
            d.EmgBus[found] = t;
            return true;
        }

        /// <summary>单位级事件（阵亡 / 被击 / 过热 / 冷却完成……）与“单位做宿主”的事件：宿主 = 单位武器的程序根节点。在一次出手 / 载荷结算里发生的继承它的链与链深。</summary>
        internal static void EmgUnitEvent(ref CombatData d, EmgEventKind k, int slot, int other, float value, float value2, ushort code, double2 pos,
            EmgEntKind otherKind = EmgEntKind.Unit)
        {
            if (!EmgSiteListens(ref d, k) || slot < 0 || slot >= d.Count)
            {
                return;
            }
            int prog = EmgUnitProg(ref d, slot);
            bool inCtx = d.EmgCtx.Prog >= 0;
            byte depth = inCtx ? d.EmgCtx.Depth : (byte)0;
            int chain = inCtx ? d.EmgCtx.Chain : 0;
            if (EmgReadSlot(ref d, prog, 0, k) >= 0)
            {
                // EMG1-TRIG-01：单位级事件的触发子载荷在本单位处放出；被击朝向攻击者（FGR-EMG-034 表）。
                int os = k == EmgEventKind.Hurt && other != 0 ? d.SlotOf(other) : -1;
                float2 dir = os >= 0 ? EmgDir(d.Pos[os] - d.Pos[slot]) : float2.zero;
                EmgEmitHosted(ref d, new EmgEvent
                {
                    Kind = k, Depth = depth, EntKind = EmgEntKind.Unit, Ent = d.Id[slot],
                    OtherKind = other != 0 ? otherKind : EmgEntKind.None, Other = other, Prog = prog, Node = 0,
                    Chain = chain, Code = code, Value = value, Value2 = value2, Pos = pos,
                }, EmgUnitHost(ref d, slot), dir);
            }
            if (d.Relays.Length > 0)
            {
                EmgRelayOut(ref d, k, slot, depth, chain, other, otherKind, value, value2, code, pos); // EMG3-SQD-01：被击 / 击杀 / 标记由中继转发给范围内装中继的友机
            }
        }

        /// <summary>当前宿主（出手单位 / 弹体命中结算 / 无人机）做宿主的事件；与弹体宿主同一条“每宿主同一事件码 ≤ 3 次”（计数在上下文里，出手结束即丢，弹体宿主拷回弹体）。</summary>
        internal static void EmgShotEvent(ref CombatData d, EmgEventKind k, int other, float value, float value2, ushort code, double2 pos,
            EmgEntKind otherKind = EmgEntKind.Unit)
        {
            EmgCtx c = d.EmgCtx;
            if (k == EmgEventKind.Pierce || k == EmgEventKind.Bounce)
            {
                // EMG3-FUSE-01（FG19A 第 4.2 节）：穿透点 / 反弹点是落点（不论程序有没有读这个事件；没有接线的程序 O(1) 返回）
                EmgAnchorAt(ref d, k == EmgEventKind.Pierce ? EmgAnchorConst.Pierce : EmgAnchorConst.Bounce, c, pos, other != 0 && otherKind == EmgEntKind.Unit ? d.SlotOf(other) : -1);
            }
            if (!EmgSiteListens(ref d, k))
            {
                return;
            }
            int slot = c.Prog >= 0 ? EmgReadSlot(ref d, c.Prog, c.Node, k) : -1;
            if (slot >= 0 && EmgHostCap(ref d, ref c.TrigUsed, slot))
            {
                d.EmgCtx.TrigUsed = c.TrigUsed;
                // EMG1-TRIG-01：触发子载荷的方向 = 出手者 → 结算点（命中触发另按“5 米内其他敌对单位”取向）。
                float2 dir = c.Owner >= 0 && c.Owner < d.Count ? EmgDir(pos - d.Pos[c.Owner]) : float2.zero;
                EmgEmitHosted(ref d, new EmgEvent
                {
                    Kind = k, Depth = c.Depth, EntKind = c.EntKind, Ent = c.Ent, OtherKind = other != 0 ? otherKind : EmgEntKind.None, Other = other,
                    Prog = c.Prog, Node = c.Node, Chain = c.Chain, Code = code, Value = value, Value2 = value2, Pos = pos,
                }, c, dir);
            }
            if (d.Relays.Length > 0 && c.EntKind != EmgEntKind.None)
            {
                // EMG3-SQD-01（FGR-EMG-132）：出手者的命中 / 击杀 / 标记由中继转发（不论出手者自己有没有程序读它）
                EmgRelayOut(ref d, k, c.Owner, c.Depth, c.Prog >= 0 ? c.Chain : 0, other, otherKind, value, value2, code, pos);
            }
        }

        /// <summary>每宿主同一事件码 ≤ emg.trig.max_per_host 次（FGR-EMG-065）：<paramref name="used"/> 每条事件读端 2 比特；到上限计 PerHostCut、返回 false。
        /// 读端序号 &lt; HostCounterSlots 由登记 / 读档校验保证（ProgramShapeValid）。</summary>
        private static bool EmgHostCap(ref CombatData d, ref uint used, int slot)
        {
            int cap = d.Config.EmgMaxPerHost > 0 ? math.min(d.Config.EmgMaxPerHost, EmgConst.DefaultMaxPerHost) : EmgConst.DefaultMaxPerHost;
            int shift = slot * 2;
            if (((used >> shift) & 3u) >= (uint)cap)
            {
                EmgBusStats st = d.EmgStats[0];
                st.PerHostCut++;
                d.EmgStats[0] = st;
                return false;
            }
            used += 1u << shift;
            return true;
        }

        /// <summary>弹体做宿主的事件（穿透 / 反弹 / 终结 / 近炸 / 定时 / 吸收；命中与击杀在命中结算的上下文里经 <see cref="EmgOnDamage"/> / <see cref="EmgOnKill"/> 发）：
        /// 每个载荷节点同一事件码 ≤ emg.trig.max_per_host 次（TrigUsed 每条事件读端 2 比特）。穿透与“撞单位 / 障碍反弹”的发生处随 EMG1-GRM-01 的真实穿透 / 反弹接入，调的就是这里。</summary>
        internal static void EmgProjEvent(ref CombatData d, ref CombatProjectile pr, EmgEventKind k, int other, EmgEntKind otherKind, float value, float value2, ushort code, double2 pos)
        {
            if (k == EmgEventKind.Expire && d.MetaRun.Length > 0)
            {
                EmgMetaHostEnd(ref d, EmgEntKind.Projectile, pr.Id, pos); // EMG3-META-01：跟随这发弹体的延后改在结束点执行
            }
            if ((k == EmgEventKind.Pierce || k == EmgEventKind.Bounce) && EmgProgAnchored(ref d, pr.Prog))
            {
                EmgAnchorAt(ref d, k == EmgEventKind.Pierce ? EmgAnchorConst.Pierce : EmgAnchorConst.Bounce, EmgProjHost(ref d, pr), pos, other != 0 && otherKind == EmgEntKind.Unit ? d.SlotOf(other) : -1); // EMG3-FUSE-01
            }
            if (!EmgSiteListens(ref d, k))
            {
                return;
            }
            int slot = pr.Prog >= 0 ? EmgReadSlot(ref d, pr.Prog, pr.Node, k) : -1;
            if (slot >= 0 && EmgHostCap(ref d, ref pr.TrigUsed, slot))
            {
                EmgEmitHosted(ref d, new EmgEvent
                {
                    Kind = k, Depth = pr.Depth, EntKind = EmgEntKind.Projectile, Ent = pr.Id, OtherKind = otherKind, Other = other,
                    Prog = pr.Prog, Node = pr.Node, Chain = pr.Chain, Code = code, Value = value, Value2 = value2, Pos = pos,
                }, EmgProjHost(ref d, pr), EmgDir((double2)pr.Vel));
            }
            if (d.Relays.Length > 0)
            {
                EmgRelayOut(ref d, k, d.SlotOf(pr.Owner), pr.Depth, pr.Prog >= 0 ? pr.Chain : 0, other, otherKind, value, value2, code, pos); // EMG3-SQD-01：反弹 / 穿透
            }
        }

        /// <summary>
        /// 事件触发的生成（子载荷、事件驱动的规则产物、破片、写事件端口的固件发出的新事件）一律经这里：链深已到 3 的事件不再生成后代，计 DepthCut 并记下这条链
        /// （因果链末端的“链深已达上限”由 EMG1-CHAIN-01 读它显示）。原地转化 / 热交换 / 传导 / 合并不走这里（不加链深，FGR-EMG-061）。
        /// </summary>
        internal static bool EmgCanGenerate(ref CombatData d, in EmgEvent parent)
        {
            if (parent.Depth < EmgConst.MaxDepth)
            {
                return true;
            }
            EmgBusStats st = d.EmgStats[0];
            st.DepthCut++;
            st.LastDepthCutChain = parent.Chain;
            d.EmgStats[0] = st;
            EmgChainLog(ref d, EmgChainNode.DepthCut, parent.Chain, parent.Depth, (int)parent.Kind, parent.EntKind == EmgEntKind.Unit ? parent.Ent : 0, parent.Pos); // EMG1-CHAIN-01：链尾“链深已达上限”
            return false;
        }

        /// <summary>由 <paramref name="parent"/> 引起的一条新事件：链深 + 1、继承因果链；链深已到 3 时不入队（返回 false）。</summary>
        internal static bool EmgTryEmitChild(ref CombatData d, in EmgEvent parent, EmgEvent child)
        {
            if (!EmgCanGenerate(ref d, parent))
            {
                return false;
            }
            child.Depth = (byte)(parent.Depth + 1);
            child.Chain = parent.Chain;
            EmgEmit(ref d, child);
            return true;
        }

        // ─────────────────────────────── 出手 / 载荷上下文 ───────────────────────────────

        /// <summary>
        /// 一次出手（任何开火方式真的开了火）：带程序的武器开一条新因果链并成为本次出手的宿主（0 代根节点、链深 0），发 evt.fire；
        /// 即时类载体（格斗 / 力场 / 布区 / 即时射弹）的近炸按“出手瞬间目标在读端半径内”求值一次。
        /// 没有程序的武器只记伤害来源（evt.hurt 的来源码按载体算，不看攻击者有没有程序），不开链、不发事件（与旧行为逐字相同）。
        /// 必须与 <see cref="EmgShotEnd"/> 成对（UnitAttack / FireAt 的外层负责）。
        /// </summary>
        internal static void EmgShotBegin(ref CombatData d, int a, int t, in CombatWeapon wp)
        {
            CombatCarrier carrier = wp.Reading.Carrier;
            byte src = wp.Mode == CombatWeaponMode.Projectile || carrier == CombatCarrier.Projectile ? (byte)EmgCode.SrcProjectile
                : carrier == CombatCarrier.Melee ? (byte)EmgCode.SrcMelee
                : carrier == CombatCarrier.Field ? (byte)EmgCode.SrcZone
                : carrier == CombatCarrier.Aura ? (byte)EmgCode.SrcField : (byte)EmgCode.SrcOther;
            int prog = wp.Program;
            EmgHostBegin(ref d, prog, a, d.Id[a], EmgEntKind.Unit, src, d.Pos[a], armClue: true);
            EmgFillShot(ref d, a, t, wp); // EMG1-TRIG-01：母载荷参数（触发子载荷用）
            EmgHostFire(ref d, d.Pos[a], t);
            if (prog < 0 || d.EmgListen == 0u)
            {
                return;
            }
            // EMG1-FUZZ-01（FGR-EMG-060 第 6 行“射格无场布”、FG19A 申请 A8）：当场结算的载荷在出手结束时终结（EmgShotEnd 发 evt.expire）；
            // 飞行弹体 / 布区 / 召唤各自在弹体、区域、无人机结束时发，不在这里重复。
            if (wp.Mode != CombatWeaponMode.Projectile && !EmgFlightOn(wp)
                && (carrier == CombatCarrier.Projectile || carrier == CombatCarrier.Melee || carrier == CombatCarrier.Aura))
            {
                d.EmgCtx.Instant = 1;
            }
            EmgQueueShotTimer(ref d, a, wp); // EMG1-TRIG-01：格斗 / 力场的定时从出手起算（DEBT-EMG1BUS01-03）
            prog = EmgShotProg(ref d, prog); // EMG3-META-01：本次出手按积热选了逆序树时，近炸读的也是那棵树
            if (wp.Mode != CombatWeaponMode.Projectile && EmgSiteListens(ref d, EmgEventKind.Prox) && EmgReadSlot(ref d, prog, 0, EmgEventKind.Prox) >= 0)
            {
                EmgCountProx(ref d);
                float radius = EmgReadParam(ref d, prog, 0, EmgEventKind.Prox);
                float dist = (float)math.distance(d.Pos[a], d.Pos[t]);
                if (radius > 0f && dist <= radius)
                {
                    EmgShotEvent(ref d, EmgEventKind.Prox, d.Id[t], dist, 0f, 0, d.Pos[t]);
                }
            }
        }

        internal static void EmgShotEnd(ref CombatData d)
        {
            EmgCtx c = d.EmgCtx;
            if (c.Instant != 0 && c.Prog >= 0)
            {
                // 当场结算的载荷到此终结：命中过 = Code 命中、位置 = 主目标；没命中（被反弹 / 被残骸吸收）= Code 寿命、位置 = 出手者。
                int ts = c.Hits > 0 && c.MainTarget > 0 ? d.SlotOf(c.MainTarget) : -1;
                double2 at = ts >= 0 ? d.Pos[ts] : c.Owner >= 0 && c.Owner < d.Count ? d.Pos[c.Owner] : double2.zero;
                EmgShotEvent(ref d, EmgEventKind.Expire, ts >= 0 ? c.MainTarget : 0, 0f, 0f, ts >= 0 ? EmgCode.ExpireHit : EmgCode.ExpireLife, at);
            }
            d.EmgCtx = EmgCtx.None;
        }

        // ─────────────────────────────── EMG1-FUZZ-01：按指令行的激活计数（ADR-EMG-001 ⑫）───────────────────────────────
        // 只在模糊测试器打开计数时 EmgAct 的长度 = 指令表行数，否则长度 0：每个计数点只多一条长度比较。不进快照、不进状态哈希。

        /// <summary>EMG4-FUZZ-01：规则行成立一次（按 id 稳定键找行；只在模糊测试器开启计数时，O(规则数 ≤ 256)）。</summary>
        internal static void EmgActRule(ref CombatData d, in EmgRule r)
        {
            for (int i = 0; i < d.EmgRowAct.Length && i < d.EmgRules.Length; i++)
            {
                if (d.EmgRules[i].IdKey == r.IdKey)
                {
                    d.EmgRowAct[i] = d.EmgRowAct[i] + 1;
                    return;
                }
            }
        }

        /// <summary>第 <paramref name="i"/> 行指令被事件唤起一次。</summary>
        private static void EmgActRow(ref CombatData d, int i)
        {
            if (i < d.EmgAct.Length)
            {
                d.EmgAct[i] = d.EmgAct[i] + 1;
            }
        }

        /// <summary>
        /// 节点执行一次（根出手 / 维修出手 / 无人机出手 / 子载荷生成）：节点里“没有事件触发读端”的指令（无条件修饰、效果、条件 / 感知读端）各 +1；
        /// 有事件触发读端的那条指令（同一程序序号的行）只在被唤起时计（<see cref="EmgDispatch"/>）。容量溢出行不执行、不计。
        /// </summary>
        internal static void EmgActNode(ref CombatData d, int prog, int node)
        {
            if (d.EmgAct.Length == 0 || prog < 0 || prog >= d.EmgPrograms.Length)
            {
                return;
            }
            EmgProgram p = d.EmgPrograms[prog];
            if (node < 0 || node >= p.NodeCount || p.FirstNode + node >= d.EmgNodes.Length)
            {
                return;
            }
            EmgNode n = d.EmgNodes[p.FirstNode + node];
            int end = math.min(n.FirstInstr + n.InstrCount, math.min(d.EmgInstrs.Length, d.EmgAct.Length));
            for (int i = n.FirstInstr; i < end; i++)
            {
                EmgInstr x = d.EmgInstrs[i];
                if ((x.Flags & EmgInstrFlags.Overflow) != 0 || EmgOrdinalTriggered(ref d, n, x.Ordinal, node > 0))
                {
                    continue;
                }
                d.EmgAct[i] = d.EmgAct[i] + 1;
            }
        }

        /// <summary>节点里同一程序序号有没有事件触发读端行（有 = 这条指令由事件门控）。</summary>
        /// <remarks>EMG4-FUZZ-01（DEBT-EMG4FUZZ01-02）：子节点（<paramref name="child"/>）上的 evt.fire 恒真触发不算事件门控——子载荷没有“出手”事件，放出这一下就是它的出手，
        /// 其修饰在放出时按节点整体结算（<see cref="EmgModsOf"/> 不看触发读端），原来漏计成 0 次激活。只改模糊测试器的计数，不改状态。</remarks>
        private static bool EmgOrdinalTriggered(ref CombatData d, in EmgNode n, byte ordinal, bool child = false)
        {
            int end = math.min(n.FirstInstr + n.InstrCount, d.EmgInstrs.Length);
            ushort fire = (ushort)(EmgConst.EventPortBase + (int)EmgEventKind.Fire);
            for (int j = n.FirstInstr; j < end; j++)
            {
                EmgInstr y = d.EmgInstrs[j];
                if (y.Ordinal == ordinal && y.Role == EmgConst.RoleTrigger && y.Port > EmgConst.EventPortBase && y.Port <= EmgConst.EventPortBase + EmgConst.EventKinds && !(child && y.Port == fire))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 不经过 UnitAttack / FireAt 的派系专属攻击（齐射空爆、地雷、冲撞 / 攻城冲撞、喷淋、横扫、自爆、爆燃、分裂液、酸沼）走这里扣血：
        /// 先记“来源 + 出手者”再进统一入口，evt.hurt 的来源码按载体给（FGR-EMG-060 第 11 行）；结算完恢复原上下文。<paramref name="attacker"/> 可为 −1（酸沼、己方挨的爆燃）。
        /// </summary>
        internal static bool DamageFrom(ref CombatData d, int t, float damage, int attacker, ushort src)
        {
            if (d.EmgListen == 0u)
            {
                d.EmgMergeCont = (byte)(src == EmgCode.SrcZone || src == EmgCode.SrcPatch ? 1 : 0);
                bool hit = DamageUnit(ref d, t, damage, attacker);
                d.EmgMergeCont = 0;
                return hit;
            }
            EmgCtx saved = d.EmgCtx;
            d.EmgCtx = EmgCtx.Source(attacker, EmgEntKind.Unit, (byte)src);
            bool cont = src == EmgCode.SrcZone || src == EmgCode.SrcPatch; // EMG1-ENT-01：区域 / 斑块类持续伤害对外部血量单位按步合并
            d.EmgMergeCont = (byte)(cont ? 1 : 0);
            bool landed = DamageUnit(ref d, t, damage, attacker);
            d.EmgMergeCont = 0;
            d.EmgCtx = saved;
            return landed;
        }

        /// <summary>
        /// 一个宿主开始结算：先记伤害来源与出手者（没有程序也记，evt.hurt 的来源码用）；带程序时开一条新因果链、成为宿主（0 代根节点、链深 0）。
        /// evt.fire 由调用方填好母载荷参数后用 <see cref="EmgHostFire"/> 发（修复第 3 轮①）。
        /// </summary>
        private static void EmgHostBegin(ref CombatData d, int prog, int owner, int ent, EmgEntKind kind, byte src, double2 from, bool armClue = false)
        {
            d.EmgCtx = EmgCtx.Source(owner, kind, src);
            if (prog < 0)
            {
                return;
            }
            prog = EmgTreeOf(ref d, prog, owner); // EMG3-META-01（FGR-EMG-040 反转）：带逆序树的程序按本机积热选树，本次出手的子载荷 / 弹体都用选中的那棵（EmgShotProg）
            EmgScalars es = d.EmgS[0];
            int chain = es.NextChain++;
            d.EmgS[0] = es;
            EmgChainLog(ref d, EmgChainNode.Shot, chain, 0, 0, EmgIdOf(ref d, owner), from); // EMG1-CHAIN-01：一次出手开一条链
            EmgActNode(ref d, prog, 0); // EMG1-FUZZ-01：根节点执行一次（只在模糊测试器开启计数时）
            d.EmgCtx = new EmgCtx { Prog = prog, Chain = chain, Ent = ent, Owner = owner, Node = 0, Depth = 0, EntKind = kind, HurtSrc = src, HitCode = EmgCode.HitDirect };
            if (armClue && prog < d.EmgPrograms.Length && d.EmgPrograms[prog].ClueMask != 0u)
            {
                // EMG4-FUSE-02（FG-GAP-206 ①）：出手只登记，链上两侧端口真的都出现了才计（EmgClueSeen；脱靶 / 没结算的不计）。
                // 修复轮：登记必须在发 evt.fire 之前——读 evt.fire 的写端（燃迹沿途排放等）当场结算，晚登记会漏掉这一侧
                EmgClueArm(ref d, d.EmgPrograms[prog].ClueMask, chain);
            }
        }

        /// <summary>
        /// 发本次出手的 evt.fire（Value / Value2 = 从 <paramref name="from"/> 指向目标的方向）。调用方先把宿主的 Faction / Carrier / MainTarget 等母载荷参数填进 d.EmgCtx 再调：
        /// 读 evt.fire 的写端（燃迹沿途排放、事件门控的场 / 落点）当场结算，要用这些字段（EMG4-FUSE-02 修复第 3 轮①：原来在 EmgHostBegin 里先发、后填，敌方出手按 Faction 0 = 玩家判敌我）。
        /// </summary>
        private static void EmgHostFire(ref CombatData d, double2 from, int t)
        {
            if (d.EmgCtx.Prog < 0 || d.EmgListen == 0u)
            {
                return;
            }
            double2 to = d.Pos[t] - from;
            float2 dir = math.lengthsq(to) > 1e-12 ? (float2)math.normalize(to) : new float2(0f, 1f);
            EmgShotEvent(ref d, EmgEventKind.Fire, d.Id[t], dir.x, dir.y, 0, from);
        }

        // ── EMG1-FLASH-01（FG19 FGR-EMG-036 / 037；ADR ③）：持续实体的刷写带宽、距离衰减与信号离开时剥离核心指令 ──
        // 变体表（CombatData.FlashHead / FlashMap）由热更层在武器结算时登记：无人机开火查“前 k 条”那一行的武器，程序与读法一起截，
        // 子载荷、触发、evt.expire 都随那一行的程序走（在飞载荷持有发射时的程序，FGR-EMG-037）。全部 O(无人机数)，只在内核。

        internal static int4 FlashHeadOf(ref CombatData d, int weapon) => weapon >= 0 && weapon < d.FlashHead.Length ? d.FlashHead[weapon] : new int4(-1, 0, 0, 0);

        internal static int FlashBandwidthOf(ref CombatData d) => d.Config.EmgFlashBandwidth > 0 ? d.Config.EmgFlashBandwidth : EmgConst.DefaultFlashBandwidth;

        /// <summary>这架持有几条（读档短段的 255 = 全长；武器没有变体表 = 0，不占带宽）。</summary>
        internal static int FlashHeld(ref CombatData d, in CombatDrone dr)
        {
            int4 h = FlashHeadOf(ref d, dr.Weapon);
            return h.x < 0 ? 0 : math.min(dr.Active, dr.Strip != 0 ? h.z : h.y);
        }

        /// <summary>母机 <paramref name="ownerId"/> 的刷写占用：存活（未到期）实体持有条数之和，跳过下标 <paramref name="skip"/>。</summary>
        internal static int FlashUsedBy(ref CombatData d, int ownerId, int skip)
        {
            double now = d.Scalars[0].Time;
            int used = 0;
            for (int q = 0; q < d.Drones.Length; q++)
            {
                CombatDrone dr = d.Drones[q];
                if (q != skip && dr.Owner == ownerId && dr.Until > now)
                {
                    used += FlashHeld(ref d, dr);
                }
            }
            for (int h = 0; h < d.Hijacks.Length; h++)
            {
                if (d.Hijacks[h].Hijacker == ownerId)
                {
                    used += d.Hijacks[h].Held; // EMG4-HIJ-01（FGR-EMG-163 / 036）：被劫持的敌机占劫持者的刷写带宽
                }
            }
            return used + FlashSelfCopy(ref d, ownerId);
        }

        /// <summary>EMG4-HIJ-02（FGR-EMG-164）：母机自己正在用镜像复制品（程序带 IsCopy）时，复制品按它的程序条数占母机自己的刷写带宽。不是 = 0（一次查表）。</summary>
        internal static int FlashSelfCopy(ref CombatData d, int ownerId)
        {
            int s = d.SlotOf(ownerId);
            if (s < 0 || !d.IsAlive(s))
            {
                return 0;
            }
            int w = d.Weapon[s];
            int p = w >= 0 && w < d.Weapons.Length ? d.Weapons[w].Program : -1;
            return p >= 0 && p < d.EmgPrograms.Length && (d.EmgPrograms[p].Flags & EmgProgramFlags.IsCopy) != 0 ? math.max(0, FlashHeadOf(ref d, w).y) : 0;
        }

        /// <summary>这架此刻开火用的武器：没有变体表 = 放出它的武器（旧行为逐字不变）；有 = 变体表里“前 (持有 − 暂停) 条”那一行。</summary>
        internal static int FlashExecWeapon(ref CombatData d, in CombatDrone dr)
        {
            int4 h = FlashHeadOf(ref d, dr.Weapon);
            if (h.x < 0)
            {
                return dr.Weapon;
            }
            int len = dr.Strip != 0 ? h.z : h.y;
            int k = math.clamp(math.min(dr.Active, len) - dr.Pause, 0, len);
            int at = h.x + (dr.Strip != 0 ? h.y + 1 : 0) + k;
            return at < d.FlashMap.Length ? d.FlashMap[at] : dr.Weapon;
        }

        /// <summary>新放出的一架该刷几条：min(程序全长, 带宽 − 已占用)，可到 0（= 只有基础攻击）。已存在的实体不受影响（FGR-EMG-036）。</summary>
        internal static byte FlashGrant(ref CombatData d, int weapon, int used)
        {
            int4 h = FlashHeadOf(ref d, weapon);
            return h.x < 0 ? (byte)0 : (byte)math.clamp(FlashBandwidthOf(ref d) - used, 0, h.y);
        }

        /// <summary>本步是否跨过一个 0.25 游戏秒的刷写节拍（按模拟时间对齐：暂停 dt = 0 不跨，倍速按游戏秒同样每 0.25 秒一次；不存状态，读档后照样对齐）。</summary>
        internal static bool FlashTick(double now, float dt) =>
            dt > 0f && CrossedTick(now, dt, EmgConst.FlashInterval);

        /// <summary>距离衰减：离母机超过 emg.flash.range 后，每再远 emg.flash.step（不足一档按一档）暂停末尾 1 条，最多暂停到 0 条；回到范围内为 0。</summary>
        internal static byte FlashPauseOf(ref CombatData d, in CombatDrone dr, int ownerSlot) => FlashPauseAt(ref d, FlashHeld(ref d, dr), dr.Pos, d.Pos[ownerSlot]);

        /// <summary>同上，按持有条数与两点位置（无人机与 EMG4-FW-01 改刷的被劫持敌机共用，FGR-EMG-036“适用”含 FGR-EMG-163）。</summary>
        internal static byte FlashPauseAt(ref CombatData d, int held, double2 pos, double2 ownerPos)
        {
            if (held <= 0)
            {
                return 0;
            }
            float range = d.Config.EmgFlashRange > 0f ? d.Config.EmgFlashRange : EmgConst.DefaultFlashRange;
            float step = d.Config.EmgFlashStep > 0f ? d.Config.EmgFlashStep : EmgConst.DefaultFlashStep;
            double over = math.distance(pos, ownerPos) - range;
            return over <= 0.0 ? (byte)0 : (byte)math.min(held, (int)math.ceil(over / step));
        }

        /// <summary>信号离开母机（evt.unlink 注入 / 炮塔离开）：它已放出、持有刷写程序的无人机 / 哨戒桩剥离核心指令（按剥离换算改持有条数），常规指令留到实体到期。
        /// 程序里没有核心指令的持有条数不变（剥离换算是恒等），但同样标记、不再被母机开火续命——母机已回到本地程序，接入时那份不能永远续下去。返回处理了几架。O(无人机数)。</summary>
        internal static int EmgFlashStrip(ref CombatData d, int ownerId)
        {
            int n = 0;
            for (int q = 0; q < d.Drones.Length; q++)
            {
                CombatDrone dr = d.Drones[q];
                int4 h = FlashHeadOf(ref d, dr.Weapon);
                if (dr.Owner != ownerId || dr.Strip != 0 || h.x < 0)
                {
                    continue;
                }
                int held = math.min(dr.Active, h.y);
                dr.Active = (byte)d.FlashMap[h.x + h.y + 1 + h.z + 1 + held];
                dr.Strip = 1;
                dr.Pause = (byte)math.min((int)dr.Pause, dr.Active);
                d.Drones[q] = dr;
                n++;
            }
            return n;
        }

        /// <summary>一架无人机（含哨戒桩）对 <paramref name="t"/> 开火一次：宿主 = 无人机（稳定 Id），程序 = 它所属武器的程序根节点；每次开火发 evt.fire（FGR-EMG-060 第 1 行“每架每次开火”），
        /// 随后的伤害发 evt.hit / evt.kill、被击者 evt.hurt 的来源 = 弹体（无人机是射击）。与 <see cref="EmgShotEnd"/> 成对。</summary>
        internal static void EmgDroneBegin(ref CombatData d, in CombatDrone dr, int owner, int t, int prog)
        {
            EmgHostBegin(ref d, prog, owner, dr.Id, EmgEntKind.Drone, (byte)EmgCode.SrcProjectile, dr.Pos);
            EmgCtx c = d.EmgCtx; // EMG1-TRIG-01：母载荷参数（无人机子弹）
            c.Damage = dr.Damage;
            c.Weapon = dr.Weapon;
            c.OwnerId = dr.Owner;
            c.Faction = (byte)dr.Faction;
            c.Carrier = (byte)CombatCarrier.Summon;
            c.MainTarget = d.Id[t];
            d.EmgCtx = c;
            EmgHostFire(ref d, dr.Pos, t);
        }

        /// <summary>无人机 / 哨戒桩到期或母机没了、从列表移除：evt.expire（Code = 寿命；宿主 = 无人机，程序 = 它此刻持有的那份，EMG1-FLASH-01）。</summary>
        internal static void EmgDroneExpire(ref CombatData d, in CombatDrone dr)
        {
            if (d.MetaRun.Length > 0)
            {
                EmgMetaHostEnd(ref d, EmgEntKind.Drone, dr.Id, dr.Pos); // EMG3-META-01：跟随这架无人机的延后改在结束点执行
            }
            if (d.EmgListen == 0u || dr.Weapon < 0 || dr.Weapon >= d.Weapons.Length)
            {
                return;
            }
            int prog = d.Weapons[FlashExecWeapon(ref d, dr)].Program;
            if (prog < 0)
            {
                return;
            }
            d.EmgCtx = new EmgCtx { Prog = prog, Ent = dr.Id, Owner = -1, EntKind = EmgEntKind.Drone };
            EmgShotEvent(ref d, EmgEventKind.Expire, 0, 0f, 0f, EmgCode.ExpireLife, dr.Pos);
            d.EmgCtx = EmgCtx.None;
        }

        /// <summary>
        /// EMGR-FIELD-01（FGR-EMG-060 第 14、15 行，无人机机身按单位算）：无人机 / 哨戒桩做宿主的 evt.enter / evt.leave——程序 = 它此刻执行的那份（EMG1-FLASH-01），根节点；
        /// 母载荷参数（伤害 / 武器 / 阵营 / 召唤载体）同节拍宿主，触发的子载荷在事件位置放出。地点没人读时 O(1) 返回（FGR-EMG-062）。
        /// </summary>
        internal static void EmgDroneEvent(ref CombatData d, in CombatDrone dr, EmgEventKind k, int other, EmgEntKind otherKind, ushort code, double2 pos)
        {
            if (!EmgSiteListens(ref d, k) || dr.Weapon < 0 || dr.Weapon >= d.Weapons.Length)
            {
                return;
            }
            int prog = d.Weapons[FlashExecWeapon(ref d, dr)].Program;
            if (prog < 0)
            {
                return;
            }
            EmgCtx saved = d.EmgCtx;
            d.EmgCtx = new EmgCtx
            {
                Prog = prog, Ent = dr.Id, EntKind = EmgEntKind.Drone, Owner = d.SlotOf(dr.Owner), Damage = dr.Damage, Weapon = dr.Weapon, OwnerId = dr.Owner,
                Faction = (byte)dr.Faction, Carrier = (byte)CombatCarrier.Summon, HurtSrc = (byte)EmgCode.SrcProjectile, HitCode = EmgCode.HitDirect,
            };
            EmgShotEvent(ref d, k, other, 0f, 0f, code, pos, otherKind);
            d.EmgCtx = saved;
        }

        /// <summary>一发弹体命中结算期间以它为宿主（DamageUnit / Kill 据此发 evt.hit、evt.hurt 的来源与链、evt.kill 的宿主）；没有程序也记来源。
        /// 每宿主计数从弹体拷进上下文，<see cref="EmgProjCtxEnd"/> 拷回。</summary>
        private static void EmgProjCtxBegin(ref CombatData d, in CombatProjectile pr) => d.EmgCtx = EmgProjHost(ref d, pr); // EMG1-TRIG-01：连同母载荷参数

        private static void EmgProjCtxEnd(ref CombatData d, ref CombatProjectile pr)
        {
            pr.TrigUsed = d.EmgCtx.TrigUsed;
            d.EmgCtx = EmgCtx.None;
        }

        private static void EmgCountProx(ref CombatData d)
        {
            EmgBusStats st = d.EmgStats[0];
            st.ProxEvals++;
            d.EmgStats[0] = st;
        }

        // ─────────────────────────────── 生产点（扣血 / 阵亡 / 积热 / 标记）───────────────────────────────

        /// <summary>DamageUnit 里（伤害已乘完易伤 / 攻城倍率）：本宿主（出手 / 弹体 / 无人机）造成的 evt.hit，受击单位的 evt.hurt。在扣血之前调用（目标此刻还活着），
        /// 所以同一次伤害的 evt.hit 一定排在 Kill 里的 evt.kill 之前。</summary>
        internal static void EmgOnDamage(ref CombatData d, int t, float damage, int attacker, int attackerId)
        {
            EmgAttrTake(ref d, t, damage); // EMG2-DISC-01（FGR-EMG-182 / 184）：这次伤害若来自规则产物，记交互伤害 / 友伤（先取走，下面的连带伤害各算各的）
            EmgCtx c0 = d.EmgCtx;
            EmgAnchorHit(ref d, t, c0); // EMG4-FUSE-02：追射弹 / 被反射弹体的命中点是 A 的落点（没有记号 O(1) 返回）
            if (c0.Prog >= 0 && c0.EntKind != EmgEntKind.None && attacker == c0.Owner)
            {
                float2 inj = EmgHitInject(ref d, t, c0); // EMG2-RULE-01：命中注能（en.heat / en.elec / en.mag 写端）与壁撞推动；不依赖总线监听
                if (math.any(inj > 0f))
                {
                    EmgMeltOverloadHit(ref d, t, attacker, inj.x, damage); // EMG2-REACT-01（P03）：同一次命中注热 ≥ 45 且动能 ≥ 40 → 熔穿过载
                    EmgCoatReact(ref d, t, 0u, inj.x, inj.y, attacker); // EMG2-REACT-01（C01～C03）：沾油 / 浸湿的单位这一次命中受热 / 通电
                }
            }
            if (damage > 0f && attacker >= 0 && attacker < d.Count && c0.EntKind != EmgEntKind.Zone && c0.EntKind != EmgEntKind.Patch && d.EmgFragmentHit == 0 && IsFrozen(ref d, t))
            {
                PhaseKinetic(ref d, t, damage * HitKineticOf(ref d, attacker), attacker); // EMG2-PHS-01（P01）：冻结中受单次动能 → 碎裂（区域 / 斑块节拍不算一次冲击）
            }
            if (d.EmgListen == 0u)
            {
                return;
            }
            EmgCtx c = d.EmgCtx;
            // 这次伤害出自当前载体：出手者对得上（弹体 / 区域的出手者可能已不在，记为 −1，也算）；反伤、别人的伤害不算。
            bool ours = c.EntKind != EmgEntKind.None && attacker == c.Owner;
            if (ours && c.Prog >= 0)
            {
                c.Hits++;
                d.EmgCtx = c;
                EmgShotEvent(ref d, EmgEventKind.Hit, d.Id[t], damage, c.Hits, c.HitCode, d.Pos[t]);
                c = d.EmgCtx;
            }
            else if (ours && d.Relays.Length > 0)
            {
                EmgRelayOut(ref d, EmgEventKind.Hit, c.Owner, c.Depth, 0, d.Id[t], EmgEntKind.Unit, damage, 0f, c.HitCode, d.Pos[t]); // EMG3-SQD-01：没有程序的出手命中也能被中继转发
            }
            if (EmgSiteListens(ref d, EmgEventKind.Hurt))
            {
                float dir = 0f;
                if (attacker >= 0 && attacker < d.Count)
                {
                    double2 v = d.Pos[t] - d.Pos[attacker];
                    dir = math.lengthsq(v) > 1e-12 ? (float)math.atan2(v.y, v.x) : 0f;
                }
                EmgUnitEvent(ref d, EmgEventKind.Hurt, t, attackerId, damage, dir, ours ? c.HurtSrc : EmgCode.SrcOther, d.Pos[t]);
            }
        }

        /// <summary>Kill 里：阵亡者自己的 evt.death（Value = 阵亡时积热）；击杀者的 evt.kill（Value = 溢出伤害；宿主 = 造成这次致死伤害的载荷，不在载荷结算里时 = 击杀者武器程序的根节点）。
        /// Code = 阵亡者材质（实体档案材质随 EMG1-ENT-01 接上，现为 0）；Value2 = 1 表示这次阵亡生成了残骸（EMG3-FW-02 修复轮，击杀回传的 ent.wreck condition 读它）。</summary>
        internal static void EmgOnKill(ref CombatData d, int t, int killerId, bool wreck = false)
        {
            if (d.EmgListen == 0u)
            {
                return;
            }
            float overflow = d.EmgCtx.Overflow;
            d.EmgCtx.Overflow = 0f;
            EmgUnitEvent(ref d, EmgEventKind.Death, t, killerId, d.Heat[t], 0f, 0, d.Pos[t]);
            if (!EmgSiteListens(ref d, EmgEventKind.Kill) || killerId == 0)
            {
                return;
            }
            int ks = d.SlotOf(killerId);
            ushort mat = EmgUnitMaterial(ref d, t); // EMG1-ENT-01：evt.kill Code = 阵亡者材质（实体档案）
            if (d.EmgCtx.Prog >= 0 && ks >= 0 && ks == d.EmgCtx.Owner)
            {
                EmgShotEvent(ref d, EmgEventKind.Kill, d.Id[t], overflow, wreck ? 1f : 0f, mat, d.Pos[t]);
            }
            else if (ks >= 0 && ks != t)
            {
                EmgUnitEvent(ref d, EmgEventKind.Kill, ks, d.Id[t], overflow, wreck ? 1f : 0f, mat, d.Pos[t]);
            }
        }

        /// <summary>积热首次越过过热阈值：evt.overheat（Value = 积热）；地点有程序读 evt.cooled 时记下“过热过”，回落时 <see cref="EmgOnCool"/> 发 evt.cooled。</summary>
        internal static void EmgOnOverheat(ref CombatData d, int a, float heat)
        {
            EmgOverheatRules(ref d, a); // EMG2-RULE-01：event_matter（evt.overheat × 冷却液 / 水：V04 / V05）在生产点内联求值，不依赖总线监听（DEBT-EMG1BUS01-02）
            if (a >= 0 && a < d.Count && d.Has(a, CombatUnitFlags.HeatSink) && EmgPatchesOn(ref d))
            {
                EmgRequestPatch(ref d, EmgMatterConst.Coolant, d.Pos[a], 1.8f, 1.0f, 0f, d.Id[a], 0, 0); // Task 4.3：过载液冷排（HeatSink）过热触顶自动向脚下排放冷却液（次拍生效）
            }
            if (d.EmgListen == 0u)
            {
                return;
            }
            EmgUnitEvent(ref d, EmgEventKind.Overheat, a, 0, heat, 0f, 0, d.Pos[a]);
            if (EmgSiteListens(ref d, EmgEventKind.Cooled))
            {
                EmgUnitState u = d.EmgUnit[a];
                u.HeatLatch = 1;
                d.EmgUnit[a] = u;
            }
        }

        /// <summary>散热之后：过热过、且积热回落到阈值 × emg.heat.cool_ratio 以下 → evt.cooled 一次。
        /// 过热之后换成了不会过热的武器（阈值 ≤ 0）或没有武器（<paramref name="overheatAt"/> 传 0）：“过热过”不再成立，静默清掉记号、不发 evt.cooled（新程序没见过这次过热）。</summary>
        internal static void EmgOnCool(ref CombatData d, int i, float heat, float overheatAt)
        {
            EmgUnitState u = d.EmgUnit[i];
            if (u.HeatLatch == 0)
            {
                return;
            }
            bool canHeat = overheatAt > 0f;
            float ratio = d.Config.EmgCoolRatio > 0f ? d.Config.EmgCoolRatio : EmgConst.DefaultCoolRatio;
            if (canHeat && heat >= overheatAt * ratio)
            {
                return;
            }
            u.HeatLatch = 0;
            d.EmgUnit[i] = u;
            if (canHeat)
            {
                EmgUnitEvent(ref d, EmgEventKind.Cooled, i, 0, heat, 0f, 0, d.Pos[i]);
            }
        }

        // ─────────────────────────────── 弹体每步（定时 / 近炸）───────────────────────────────

        /// <summary>带程序的在飞弹体：累计飞行秒数，越过定时读端的秒数时发 evt.timer；读 evt.prox 的弹体求最近敌对单位距离，进入半径时发 evt.prox（离开后可再进，受每宿主上限）。
        /// 没有程序读这两个事件码时不求值（FGR-EMG-062）。O(带程序的弹体 × 半径内格子)，只在内核。</summary>
        private static void EmgProjTick(ref CombatData d, ref CombatGrid grid, ref CombatProjectile pr, float dt)
        {
            float prevAge = pr.Age;
            pr.Age += dt;
            if (d.EmgListen == 0u || pr.Prog < 0 || pr.Prog >= d.EmgPrograms.Length)
            {
                return;
            }
            uint progMask = d.EmgPrograms[pr.Prog].ListenMask;
            if ((progMask & (EmgBit(EmgEventKind.Timer) | EmgBit(EmgEventKind.Prox))) == 0u)
            {
                return;
            }
            if ((progMask & EmgBit(EmgEventKind.Timer)) != 0u && EmgSiteListens(ref d, EmgEventKind.Timer) && EmgReadSlot(ref d, pr.Prog, pr.Node, EmgEventKind.Timer) >= 0)
            {
                float secs = EmgReadParam(ref d, pr.Prog, pr.Node, EmgEventKind.Timer);
                if (secs > 0f && prevAge < secs && pr.Age >= secs)
                {
                    EmgProjEvent(ref d, ref pr, EmgEventKind.Timer, 0, EmgEntKind.None, secs, 0f, 0, pr.Pos);
                }
            }
            if (!EmgSiteListens(ref d, EmgEventKind.Prox) || EmgReadSlot(ref d, pr.Prog, pr.Node, EmgEventKind.Prox) < 0)
            {
                return;
            }
            float radius = EmgReadParam(ref d, pr.Prog, pr.Node, EmgEventKind.Prox);
            if (!(radius > 0f))
            {
                return;
            }
            EmgCountProx(ref d);
            byte want = pr.Faction == CombatFaction.Player ? (byte)CombatFaction.Hostile : (byte)CombatFaction.Player;
            int cx0 = grid.CellOf(pr.Pos.x - radius), cx1 = grid.CellOf(pr.Pos.x + radius);
            int cy0 = grid.CellOf(pr.Pos.y - radius), cy1 = grid.CellOf(pr.Pos.y + radius);
            int nearest = -1;
            double best = double.MaxValue;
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
                        if (d.Faction[k] != want || !d.IsAlive(k) || !d.Has(k, CombatUnitFlags.Targetable))
                        {
                            continue;
                        }
                        double dist = math.distance(pr.Pos, d.Pos[k]);
                        if (dist < best || (dist == best && k < nearest))
                        {
                            best = dist;
                            nearest = k;
                        }
                    }
                }
            }
            bool inside = nearest >= 0 && best <= radius;
            bool wasIn = (pr.Flags & EmgProjFlags.ProxIn) != 0;
            if (inside && !wasIn)
            {
                pr.Flags |= EmgProjFlags.ProxIn;
                EmgProjEvent(ref d, ref pr, EmgEventKind.Prox, d.Id[nearest], EmgEntKind.Unit, (float)best, 0f, 0, pr.Pos);
            }
            else if (!inside && wasIn)
            {
                pr.Flags &= ~EmgProjFlags.ProxIn;
            }
        }

        // ─────────────────────────────── 消费（一步里的 5d）───────────────────────────────

        /// <summary>按 Seq 先进先出处理本步预算内的事件；处理中新入队的追加在队尾，预算有剩本步继续。头指针过半时整体前移。</summary>
        internal static void StepEmgBus(ref CombatData d)
        {
            EmgScalars es = d.EmgS[0];
            EmgBusStats st = d.EmgStats[0];
            int head = es.BusHead;
            int budget = d.Config.EmgBusPerStep > 0 ? d.Config.EmgBusPerStep : EmgConst.DefaultBusPerStep;
            int maxFan = d.Config.EmgMaxFanout > 0 ? d.Config.EmgMaxFanout : EmgConst.DefaultMaxFanout;
            int done = 0;
            while (done < budget && head < d.EmgBus.Length)
            {
                EmgEvent e = d.EmgBus[head++];
                es.BusHead = head;
                if (st.HasLast != 0 && unchecked(e.Seq - st.LastSeq) <= 0)
                {
                    st.OrderErrors++;
                }
                st.LastSeq = e.Seq;
                st.HasLast = 1;
                EmgDispatch(ref d, e, maxFan, ref es, ref st);
                done++;
            }
            if (head >= d.EmgBus.Length)
            {
                d.EmgBus.Clear();
                head = 0;
            }
            else if (head >= 1024 && head * 2 >= d.EmgBus.Length)
            {
                d.EmgBus.RemoveRange(0, head);
                head = 0;
            }
            es.BusHead = head;
            d.EmgS[0] = es;
            st.Processed += done;
            st.LastStepProcessed = done;
            if (d.EmgBus.Length > head)
            {
                st.StepsDeferred++;
            }
            d.EmgStats[0] = st;
        }

        /// <summary>
        /// 分派一条事件：宿主节点里读这个事件端口的指令行（按槽位序）最多唤起 emg.bus.max_fanout 条，超出的计 FanoutCut。
        /// 触发读端：链深已到 3 时不生成（DepthCut），否则唤起——子载荷生成在 EMG1-TRIG-01 接到这里（按子节点 Parent = 本节点且 TrigEvent = 本事件码）。
        /// 条件 / 感知读端：唤起，效果写端的执行在 EMG1-FW-01 / FW-02 接到这里（会生成东西的同样先过 <see cref="EmgCanGenerate"/>）。
        /// 阶段 1 没有规则表（EMG2-RULE-01）：没有宿主程序的事件（Prog = −1）只记录、不唤起。
        /// </summary>
        private static void EmgDispatch(ref CombatData d, in EmgEvent e, int maxFan, ref EmgScalars es, ref EmgBusStats st)
        {
            int kind = (int)e.Kind;
            if (kind > 0 && kind < d.EmgLastByKind.Length)
            {
                d.EmgLastByKind[kind] = e;
            }
            if (e.Prog < 0 || e.Prog >= d.EmgPrograms.Length)
            {
                return;
            }
            EmgProgram p = d.EmgPrograms[e.Prog];
            int ni = p.FirstNode + e.Node;
            if (e.Node >= p.NodeCount || ni >= d.EmgNodes.Length)
            {
                return;
            }
            EmgNode n = d.EmgNodes[ni];
            ushort port = (ushort)(EmgConst.EventPortBase + kind);
            int woken = 0, cut = 0;
            bool trigWoken = false;
            int hostSlot = -2;
            int end = math.min(n.FirstInstr + n.InstrCount, d.EmgInstrs.Length);
            for (int i = n.FirstInstr; i < end; i++)
            {
                EmgInstr x = d.EmgInstrs[i];
                if (x.Port != port || x.Role < EmgConst.RoleTrigger || x.Role > EmgConst.RoleLastRead)
                {
                    continue;
                }
                if (woken >= maxFan)
                {
                    cut++;
                    continue;
                }
                // EMG3-CHS-01（FGR-EMG-141）：同一条固件读 chs.* condition、宿主单位此刻没有这个状态 → 本次不唤起（先查 need，为 0 时不查 SlotOf / ChsMask）。
                // 子载荷放不放另在入队处按出手者、按放出它的那条触发器判（EmgQueueChildren，DEBT-EMG3CHS01-02），弹体 / 区域 / 无人机宿主同样适用
                if (e.EntKind == EmgEntKind.Unit)
                {
                    byte need = EmgChsNeed(ref d, n.FirstInstr, end, x.Ordinal);
                    if (need != 0)
                    {
                        if (hostSlot == -2)
                        {
                            hostSlot = d.SlotOf(e.Ent);
                        }
                        if (hostSlot >= 0 && hostSlot < d.Count && (ChsMask(ref d, hostSlot) & need) != need)
                        {
                            continue;
                        }
                    }
                }
                // EMG3-TMP-01（FGR-EMG-171 / 172）：不在相位上的节拍指令、本拍没对齐时读 tmp.sync 的指令不唤起（按事件带的拍序号重算）
                if (e.Kind == EmgEventKind.Beat && EmgBeatBlocked(ref d, n.FirstInstr, end, x.Ordinal, e))
                {
                    continue;
                }
                woken++;
                if (x.Role == EmgConst.RoleTrigger)
                {
                    if (e.Depth >= EmgConst.MaxDepth)
                    {
                        d.EmgS[0] = es;
                        d.EmgStats[0] = st;
                        EmgCanGenerate(ref d, e);
                        es = d.EmgS[0];
                        st = d.EmgStats[0];
                        continue;
                    }
                    st.TriggerWakes++;
                    trigWoken = true;
                }
                else
                {
                    st.ListenWakes++;
                }
                EmgActRow(ref d, i);
            }
            if (cut > 0)
            {
                st.FanoutCut += cut;
                st.LastFanoutCutChain = e.Chain;
            }
            // EMG1-TRIG-01：由这条事件记下的待生成子载荷——触发读端被唤起（链深未到 3）则唤起并发 evt.split，否则作废。
            // 子节点与触发指令按程序顺序一一对应；一个节点里读同一事件的指令 ≤ 容量 4，到不了扇出 8，所以“唤起了一条触发读端”即唤起这条事件的全部子节点。
            if (es.ArmCursor < d.EmgPending.Length)
            {
                d.EmgS[0] = es;
                d.EmgStats[0] = st;
                EmgResolvePending(ref d, e, trigWoken);
                es = d.EmgS[0];
                st = d.EmgStats[0];
            }
        }
    }
}
