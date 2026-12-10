using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;

namespace BinGames.Sim.Combat
{
    /// <summary>
    /// EMG1-KRN-01（FG19 FGR-EMG-045、061、202、211、213；ADR-EMG-001 ②④⑦⑨⑩）：内核门面的涌现部分——程序表登记（按完整字节去重、只追加）、
    /// 热更注入事件、残骸登记、每单位涌现段、状态哈希与快照格式 16 的 Emg 段。
    /// 内核只认整数码与值类型表，不认内容 ID（FGR-EMG-013）。执行（编译器 / 总线消费 / 触发器 / 动词 / 残骸生成）由后续 EMG1 卡接上。
    /// </summary>
    public sealed partial class CombatKernel
    {
        /// <summary>程序完整字节键 → 程序下标（派生量：不进快照，读档后按程序表懒重建）。</summary>
        private Dictionary<string, int> _programIndex;

        // ─────────────────────────────── 程序表 ───────────────────────────────

        public int ProgramCount => _d.EmgPrograms.Length;
        public int EmgNodeCount => _d.EmgNodes.Length;
        public int EmgInstrCount => _d.EmgInstrs.Length;
        public EmgScalars EmgScalars => _d.EmgS[0];

        /// <summary>
        /// 登记一个程序（ADR ②）：<paramref name="nodes"/> 的 FirstInstr 是相对 <paramref name="instrs"/> 的下标，<paramref name="program"/> 的 FirstNode / NodeCount / InstrTotal 由本方法填。
        /// 按完整字节去重（<see cref="ProgramKey"/>，与 <see cref="WeaponKey"/> 同一做法）：同样的程序返回已有下标；不同的追加到表尾——表只追加、不改写、不压实，
        /// 在飞载荷持有的旧下标一直有效（FGR-EMG-037）。形状不合法或表满（<see cref="EmgConst.MaxPrograms"/>）返回 −1，表不变。
        /// </summary>
        public int AddProgram(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs)
        {
            if (!ProgramShapeValid(program, nodes, instrs) || (program.Flags & (EmgProgramFlags.HasReverse | EmgProgramFlags.IsReverse)) != 0)
            {
                return -1; // EMG3-META-01：带逆序树的程序只能成对登记（AddProgramPair），保证逆序树就在下一行
            }
            EnsureProgramIndex();
            string key = ProgramKey(program, nodes, instrs);
            if (_programIndex.TryGetValue(key, out int at))
            {
                return at;
            }
            if (_d.EmgPrograms.Length >= EmgConst.MaxPrograms)
            {
                return -1;
            }
            int index = AppendProgram(program, nodes, instrs);
            _programIndex[key] = index;
            Touch();
            SyncInstrActivation(); // EMG1-FUZZ-01：计数开着时新程序的指令行从 0 计
            return index;
        }

        /// <summary>
        /// EMG3-META-01（FGR-EMG-040 反转）：成对登记正序树与逆序树——正序树带 <see cref="EmgProgramFlags.HasReverse"/>，逆序树紧随其后（下标 + 1）、带 <see cref="EmgProgramFlags.IsReverse"/>。
        /// 按两棵树合起来的完整字节去重（两棵树都计入签名）；返回正序树下标，形状不合法或表满（需 2 行）返回 −1、表不变。
        /// </summary>
        public int AddProgramPair(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs, in EmgProgram reverse, IReadOnlyList<EmgNode> revNodes, IReadOnlyList<EmgInstr> revInstrs)
        {
            EmgProgram fwd = program, rev = reverse;
            fwd.Flags = (fwd.Flags | EmgProgramFlags.HasReverse) & ~EmgProgramFlags.IsReverse;
            rev.Flags = (rev.Flags | EmgProgramFlags.IsReverse) & ~EmgProgramFlags.HasReverse;
            if (!ProgramShapeValid(fwd, nodes, instrs) || !ProgramShapeValid(rev, revNodes, revInstrs))
            {
                return -1;
            }
            EnsureProgramIndex();
            string key = ProgramKey(fwd, nodes, instrs) + "|" + ProgramKey(rev, revNodes, revInstrs);
            if (_programIndex.TryGetValue(key, out int at))
            {
                return at;
            }
            if (_d.EmgPrograms.Length + 2 > EmgConst.MaxPrograms)
            {
                return -1;
            }
            int index = AppendProgram(fwd, nodes, instrs);
            AppendProgram(rev, revNodes, revInstrs);
            _programIndex[key] = index;
            Touch();
            SyncInstrActivation();
            return index;
        }

        private int AppendProgram(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs)
        {
            _d.EmgListen |= program.ListenMask; // EMG1-BUS-01（FGR-EMG-062）：地点级监听掩码在程序表变化时并上，不按帧
            EmgProgram p = program;
            p.FirstNode = _d.EmgNodes.Length;
            p.NodeCount = (byte)nodes.Count;
            p.InstrTotal = (byte)instrs.Count;
            int instrBase = _d.EmgInstrs.Length;
            for (int j = 0; j < nodes.Count; j++)
            {
                EmgNode n = nodes[j];
                n.FirstInstr += instrBase;
                _d.EmgNodes.Add(n);
            }
            for (int j = 0; j < instrs.Count; j++)
            {
                _d.EmgInstrs.Add(instrs[j]);
            }
            _d.EmgPrograms.Add(p);
            return _d.EmgPrograms.Length - 1;
        }

        /// <summary>EMG3-META-01：元程序运行态（循环计数、延后 / 复制队列）第 <paramref name="i"/> 条（自检、悬停用）。</summary>
        public bool TryGetMetaRun(int i, out EmgMetaRun run)
        {
            bool ok = i >= 0 && i < _d.MetaRun.Length;
            run = ok ? _d.MetaRun[i] : default;
            return ok;
        }

        /// <summary>EMG3-META-01（DEBT-EMG2DISC01-03）：本内核真的作用过的元程序种类（位 k = EmgMetaConst 种类 k；语法发现“第一次用到某种元程序”）。</summary>
        public int EmgMetaSeenMask => _d.EmgStats[0].MetaSeen;

        /// <summary>EMG3-FUSE-01（FGR-EMG-044）：熔合线索有新增同现的配方位（热更层逐位 <see cref="EmgClueTake"/> 后 <see cref="EmgClueClearDirty"/>；O(1) 判空）。</summary>
        public uint EmgClueDirty => _d.EmgS[0].ClueDirty;

        /// <summary>取走配方位 <paramref name="i"/> 的同现次数并清零（可靠计数：不丢、不重复）。</summary>
        public int EmgClueTake(int i)
        {
            if (!_d.EmgClue.IsCreated || i < 0 || i >= 32 || i >= _d.EmgClue.Length)
            {
                return 0;
            }
            int n = _d.EmgClue[i];
            _d.EmgClue[i] = 0;
            return n;
        }

        public void EmgClueClearDirty()
        {
            EmgScalars es = _d.EmgS[0];
            es.ClueDirty = 0;
            _d.EmgS[0] = es;
        }

        /// <summary>EMGR-FUSE-01：配方 <paramref name="recipe"/> 的在途登记格数（O(128)，自检 / 调试用）。</summary>
        public int EmgClueHalfLive(int recipe)
        {
            int n = 0;
            for (int s = 0; recipe >= 0 && recipe < EmgConst.ClueSlots && s < EmgConst.ClueHalfRing; s++)
            {
                n += _d.EmgClueHalf[recipe * EmgConst.ClueHalfRing + s].x != 0 ? 1 : 0;
            }
            return n;
        }

        /// <summary>EMGR-FUSE-01：配方行内第 <paramref name="slot"/> 格（x = 链号、y = 已出现的侧位）。</summary>
        public Unity.Mathematics.int2 EmgClueHalfAt(int recipe, int slot) =>
            recipe >= 0 && recipe < EmgConst.ClueSlots && slot >= 0 && slot < EmgConst.ClueHalfRing ? _d.EmgClueHalf[recipe * EmgConst.ClueHalfRing + slot] : default;

        /// <summary>EMGR-FUSE-01：链号在配方行内的起始格（探测窗口从这里起 <see cref="EmgConst.ClueHalfWindow"/> 格）。</summary>
        public static int EmgClueHomeOf(int chain) => CombatLogic.EmgClueHome(chain);

        /// <summary>EMGR-FUSE-01 测试用：直接走出手登记 / 写端记侧位（与 EmgHostBegin、各写端同一实现）。</summary>
        public void EmgClueArmForTests(uint mask, int chain) => CombatLogic.EmgClueArm(ref _d, mask, chain);

        public void EmgClueSeenForTests(int chain, int port) => CombatLogic.EmgClueSeen(ref _d, chain, port);

        /// <summary>EMGR-FUSE-01 测试用：直接写一格（造“格号不在链的探测窗口里”的坏档）。</summary>
        public void EmgClueHalfSetForTests(int recipe, int slot, int chain, int side) => _d.EmgClueHalf[recipe * EmgConst.ClueHalfRing + slot] = new Unity.Mathematics.int2(chain, side);

        /// <summary>EMGR-FUSE-01 测试用：段 32 按 EMGR-FUSE-01 之前的 8 格全长布局写（3 字段、含空格，下标 = 配方 × 8 + 格，每配方最多 8 条、和旧代码一样从第 7 格往前填），模拟旧提交写出的档。</summary>
        public byte[] SerializeClueHalfLegacyForTests()
        {
            _legacyClueHalfForTests = true;
            try
            {
                return Serialize();
            }
            finally
            {
                _legacyClueHalfForTests = false;
            }
        }

        private bool _legacyClueHalfForTests;

        private void WriteClueHalfLegacy(BinaryWriter w, EmgSegmentWriter sw)
        {
            var old = new Unity.Mathematics.int2[EmgConst.ClueSlots * EmgConst.ClueHalfLegacyRing];
            for (int i = 0; i < EmgConst.ClueSlots; i++)
            {
                int j = EmgConst.ClueHalfLegacyRing - 1;
                for (int s = 0; s < EmgConst.ClueHalfRing && j >= 0; s++)
                {
                    Unity.Mathematics.int2 h = _d.EmgClueHalf[i * EmgConst.ClueHalfRing + s];
                    if (h.x != 0)
                    {
                        old[i * EmgConst.ClueHalfLegacyRing + j--] = h;
                    }
                }
            }
            sw.Begin(EmgConst.SegClueHalf, 3, old.Length);
            for (int i = 0; i < old.Length; i++)
            {
                if (sw.F()) w.Write(i);
                if (sw.F()) w.Write(old[i].x);
                if (sw.F()) w.Write(old[i].y);
                sw.EndRecord();
            }
            sw.End();
        }

        public bool TryGetProgram(int index, out EmgProgram p)
        {
            bool ok = index >= 0 && index < _d.EmgPrograms.Length;
            p = ok ? _d.EmgPrograms[index] : default;
            return ok;
        }

        // ─────────────────────────────── EMG1-FLASH-01 刷写带宽（FGR-EMG-036 / 037；ADR ③）───────────────────────────────

        /// <summary>
        /// 给一把会放无人机 / 哨戒桩的武器挂刷写变体表（热更层桥接在武器结算时登记）：<paramref name="full"/>[k] = 只刷前 k 条（全长列表）时无人机开火用的武器下标，
        /// <paramref name="soft"/>[k] = 剥离核心后只剩前 k 条（去核心列表）时的武器，<paramref name="strip"/>[k] = 全长列表上持有 k 条的无人机剥离核心后在去核心列表上持有几条。
        /// full[L0] 应当是武器自己。变体武器的程序与读法都已按截断重算（热更层），内核只按条数查表，不认内容 ID（FGR-EMG-013）。
        /// 同一把武器已登记过（武器按完整字节去重，同一武器 = 同一程序 = 同一变体表）时不改、返回 true。参数不合法返回 false、表不变。O(L)。
        /// </summary>
        public bool SetFlashVariants(int weapon, int[] full, int[] soft, int[] strip)
        {
            if (weapon < 0 || weapon >= _d.Weapons.Length || full == null || soft == null || strip == null
                || full.Length < 1 || full.Length > EmgConst.MaxFlashLen + 1 || soft.Length < 1 || soft.Length > full.Length || strip.Length != full.Length)
            {
                return false;
            }
            if (weapon < _d.FlashHead.Length && _d.FlashHead[weapon].x >= 0)
            {
                return true;
            }
            int l0 = full.Length - 1, l1 = soft.Length - 1;
            for (int k = 0; k <= l0; k++)
            {
                if (full[k] < 0 || full[k] >= _d.Weapons.Length || strip[k] < 0 || strip[k] > l1)
                {
                    return false;
                }
            }
            for (int k = 0; k <= l1; k++)
            {
                if (soft[k] < 0 || soft[k] >= _d.Weapons.Length)
                {
                    return false;
                }
            }
            while (_d.FlashHead.Length <= weapon)
            {
                _d.FlashHead.Add(new Unity.Mathematics.int4(-1, 0, 0, 0));
            }
            _d.FlashHead[weapon] = new Unity.Mathematics.int4(_d.FlashMap.Length, l0, l1, 0);
            foreach (int x in full) _d.FlashMap.Add(x);
            foreach (int x in soft) _d.FlashMap.Add(x);
            foreach (int x in strip) _d.FlashMap.Add(x);
            Touch();
            return true;
        }

        /// <summary>这把武器的刷写变体表表头（x &lt; 0 = 没有；y = 全长 L0，z = 去核心长度 L1）。</summary>
        public Unity.Mathematics.int4 FlashHeadOf(int weapon) => CombatLogic.FlashHeadOf(ref _d, weapon);

        /// <summary>变体表的一格：<paramref name="k"/> 条（<paramref name="noCore"/> = 去核心列表）时的执行武器；没有表或越界返回 −1。</summary>
        public int FlashVariantOf(int weapon, int k, bool noCore)
        {
            Unity.Mathematics.int4 h = CombatLogic.FlashHeadOf(ref _d, weapon);
            int len = noCore ? h.z : h.y;
            return h.x < 0 || k < 0 || k > len ? -1 : _d.FlashMap[h.x + (noCore ? h.y + 1 : 0) + k];
        }

        /// <summary>剥离换算：全长列表上持有 <paramref name="k"/> 条的实体剥离核心后持有几条；没有表或越界返回 −1。</summary>
        public int FlashStripOf(int weapon, int k)
        {
            Unity.Mathematics.int4 h = CombatLogic.FlashHeadOf(ref _d, weapon);
            return h.x < 0 || k < 0 || k > h.y ? -1 : _d.FlashMap[h.x + h.y + 1 + h.z + 1 + k];
        }

        /// <summary>每台母机的刷写带宽（条，配置值；≤ 0 取初值 8）。</summary>
        public int FlashBandwidth => CombatLogic.FlashBandwidthOf(ref _d);

        /// <summary>这台母机（单位 ID）此刻的刷写占用 = 它存活的无人机 / 哨戒桩各自持有的指令条数之和（每步由存活实体派生，不另存计数）。O(无人机数)。
        /// FG11-FAC-01 的镜像复制品、EMG4 的被劫持敌机按同一口径汇总到各自母机。</summary>
        public int FlashUsed(int ownerId) => CombatLogic.FlashUsedBy(ref _d, ownerId, -1);

        /// <summary>信号离开母机 <paramref name="ownerId"/>（单位 ID）：它已放出的无人机 / 哨戒桩剥离核心指令、不再续命（FGR-EMG-037）。返回处理了几架。O(无人机数)。
        /// 机器经 evt.unlink 注入调用；炮塔接入离开（TurretUplink）没有 evt.unlink，直接调这里。</summary>
        public int FlashStrip(int ownerId)
        {
            int n = CombatLogic.EmgFlashStrip(ref _d, ownerId);
            if (n > 0)
            {
                Touch();
            }
            return n;
        }

        /// <summary>稳定 Id → 无人机下标（没有 −1）。O(无人机数)，只在悬停刷新 / 自检时调用。</summary>
        public int DroneIndexOf(int droneId)
        {
            for (int q = 0; q < _d.Drones.Length; q++)
            {
                if (_d.Drones[q].Id == droneId)
                {
                    return q;
                }
            }
            return -1;
        }

        /// <summary>一架无人机此刻的刷写读数（悬停 / 自检）。没有这架或它的武器没有变体表时返回 false。</summary>
        public bool TryGetDroneFlash(int index, out CombatDroneFlash f)
        {
            f = default;
            if (index < 0 || index >= _d.Drones.Length)
            {
                return false;
            }
            CombatDrone dr = _d.Drones[index];
            Unity.Mathematics.int4 h = CombatLogic.FlashHeadOf(ref _d, dr.Weapon);
            if (h.x < 0)
            {
                return false;
            }
            int len = dr.Strip != 0 ? h.z : h.y;
            int held = Math.Min(dr.Active, len);
            int exec = CombatLogic.FlashExecWeapon(ref _d, dr);
            f = new CombatDroneFlash
            {
                Id = dr.Id, Owner = dr.Owner, Weapon = dr.Weapon, ExecWeapon = exec, Program = _d.Weapons[exec].Program,
                Held = held, Length = len, FullLength = h.y, Pause = Math.Min(dr.Pause, held), Stripped = dr.Strip != 0, Anchored = dr.Anchored != 0,
            };
            return true;
        }

        /// <summary>光标拾取：离 <paramref name="at"/> 最近、在 <paramref name="radius"/> 米内、持有刷写程序（武器有变体表）的无人机 / 哨戒桩下标（没有 −1）。
        /// 没有程序的无人机不挡住旁边有程序的那架。O(无人机数)，悬停每帧一次。</summary>
        public int PickDrone(Unity.Mathematics.double2 at, float radius)
        {
            int best = -1;
            double bestD = radius;
            for (int q = 0; q < _d.Drones.Length; q++)
            {
                if (CombatLogic.FlashHeadOf(ref _d, _d.Drones[q].Weapon).x < 0)
                {
                    continue;
                }
                double dist = Unity.Mathematics.math.distance(_d.Drones[q].Pos, at);
                if (dist <= bestD)
                {
                    bestD = dist;
                    best = q;
                }
            }
            return best;
        }

        /// <summary>读档：武器表头与变体表一起核对后落进 staging（表头指向的整段都在表内、变体武器在武器表内、剥离换算不超过去核心长度）。</summary>
        private static bool LoadFlash(ref CombatData staging, EmgLoadBuffer buf)
        {
            int[] map = buf?.FlashMap ?? Array.Empty<int>();
            Unity.Mathematics.int4[] heads = buf?.FlashHead;
            int weapons = staging.Weapons.Length;
            for (int i = 0; heads != null && i < heads.Length && i < weapons; i++)
            {
                Unity.Mathematics.int4 h = heads[i];
                if (h.x < 0)
                {
                    staging.FlashHead.Add(new Unity.Mathematics.int4(-1, 0, 0, 0));
                    continue;
                }
                int l0 = h.y, l1 = h.z;
                if (l1 > l0 || l0 > EmgConst.MaxFlashLen || (long)h.x + (l0 + 1) * 2 + l1 + 1 > map.Length)
                {
                    return false;
                }
                for (int k = 0; k <= l0 + l1 + 1; k++)
                {
                    if (map[h.x + k] < 0 || map[h.x + k] >= weapons)
                    {
                        return false;
                    }
                }
                for (int k = 0; k <= l0; k++)
                {
                    int sk = map[h.x + l0 + 1 + l1 + 1 + k];
                    if (sk < 0 || sk > l1)
                    {
                        return false;
                    }
                }
                staging.FlashHead.Add(h);
            }
            foreach (int x in map)
            {
                staging.FlashMap.Add(x);
            }
            return true;
        }

        /// <summary>EMG1-TRIG-01：写一行子形态参数（下标 = fg.TbSubPayload 的 code 1～5；数值必须有限且非负，否则拒绝）。</summary>
        public bool SetEmgSubForm(int code, in EmgSubForm f)
        {
            bool ok = code >= 1 && code <= 5 && Finite(f.Speed) && Finite(f.Life) && Finite(f.LifeRatio) && Finite(f.Radius) && Finite(f.RadiusRatio)
                      && f.Speed >= 0f && f.Life >= 0f && f.LifeRatio >= 0f && f.Radius >= 0f && f.RadiusRatio >= 0f;
            if (ok)
            {
                _d.EmgSubForms[code] = f;
            }
            return ok;
        }

        public EmgSubForm EmgSubFormOf(int code) => code >= 1 && code <= 5 ? _d.EmgSubForms[code] : default;

        /// <summary>EMG1-TRIG-01：待生成表（子载荷 / 定时 / 顺延的根弹体）。</summary>
        public int EmgPendingCount => _d.EmgPending.Length;

        public bool TryGetEmgPending(int index, out EmgSpawn s)
        {
            bool ok = index >= 0 && index < _d.EmgPending.Length;
            s = ok ? _d.EmgPending[index] : default;
            return ok;
        }

        public bool TryGetEmgNode(int index, out EmgNode n)
        {
            bool ok = index >= 0 && index < _d.EmgNodes.Length;
            n = ok ? _d.EmgNodes[index] : default;
            return ok;
        }

        public bool TryGetEmgInstr(int index, out EmgInstr x)
        {
            bool ok = index >= 0 && index < _d.EmgInstrs.Length;
            x = ok ? _d.EmgInstrs[index] : default;
            return ok;
        }

        /// <summary>程序的完整字节键（FirstNode 归零、节点的 FirstInstr 取相对值，所以与它落在表里哪一行无关）。</summary>
        public static string ProgramKey(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs)
        {
            using var ms = new MemoryStream(64 + nodes.Count * 16 + instrs.Count * 28);
            using var bw = new BinaryWriter(ms);
            EmgProgram p = program;
            p.FirstNode = 0;
            p.NodeCount = (byte)nodes.Count;
            p.InstrTotal = (byte)instrs.Count;
            WriteProgramRec(bw, p, null);
            for (int j = 0; j < nodes.Count; j++)
            {
                WriteNodeRec(bw, nodes[j], null);
            }
            for (int j = 0; j < instrs.Count; j++)
            {
                WriteInstrRec(bw, instrs[j], null);
            }
            bw.Flush();
            return Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
        }

        /// <summary>程序形状：1～16 个节点、≤ EmgConst.MaxInstr（128）条指令；根节点 Parent = −1、Gen = 0；其余节点的父节点在它之前且 Gen = 父 Gen + 1 ≤ 2；
        /// 触发事件码 ≤ 29；节点按序拥有连续的指令段、恰好铺满指令列表（继承在编译期做完，每个节点自带完整指令，FGR-EMG-033）；数值有限。</summary>
        public static bool ProgramShapeValid(in EmgProgram program, IReadOnlyList<EmgNode> nodes, IReadOnlyList<EmgInstr> instrs)
        {
            if (nodes == null || instrs == null || nodes.Count < 1 || nodes.Count > EmgConst.MaxNodes || instrs.Count > EmgConst.MaxInstr
                || !Finite(program.HeatPerShot) || program.HeatPerShot < 0f)
            {
                return false;
            }
            int next = 0;
            for (int j = 0; j < nodes.Count; j++)
            {
                EmgNode n = nodes[j];
                bool shape = j == 0 ? n.Parent == -1 && (n.Gen == 0 || (n.Gen == 1 && (program.Flags & EmgProgramFlags.IsCopy) != 0)) : n.Parent >= 0 && n.Parent < j && n.Gen == nodes[n.Parent].Gen + 1;
                if (!shape || n.Gen > EmgConst.MaxGen || (byte)n.TrigEvent > EmgConst.EventKinds || !Finite(n.TrigParam) || n.FirstInstr != next)
                {
                    return false;
                }
                next += n.InstrCount;
            }
            // EMG3-FUSE-01（ADR ②）：节点指令之后可以有落点接线的 Anchored 尾段（只在带 HasAnchor 的程序上；尾段每行都必须带 Anchored 与内核已接通的落点种类）
            for (int i = next; i < instrs.Count; i++)
            {
                if ((instrs[i].Flags & EmgInstrFlags.LegacyRoot) != 0)
                {
                    if ((instrs[i].Flags & EmgInstrFlags.Anchored) != 0 || instrs[i].Verb < 1 || instrs[i].Verb > CombatReadingVerbs.LastVerb)
                    {
                        return false; // EMG4-CLEAN-01：根节点读法行只认旧读法动作码 1～25
                    }
                    continue;
                }
                if ((program.Flags & EmgProgramFlags.HasAnchor) == 0 || (instrs[i].Flags & EmgInstrFlags.Anchored) == 0 || !EmgAnchorConst.InKernel(instrs[i].AnchorKind))
                {
                    return false;
                }
            }
            if (next > instrs.Count)
            {
                return false;
            }
            // 节点恰好铺满指令列表（上面已核），按节点走一遍就是全部指令。
            for (int j = 0; j < nodes.Count; j++)
            {
                int eventReads = 0;
                for (int i = nodes[j].FirstInstr; i < nodes[j].FirstInstr + nodes[j].InstrCount; i++)
                {
                    EmgInstr x = instrs[i];
                    if (!Finite(x.Amount) || !Finite(x.Param2) || !Finite(x.A) || !Finite(x.B) || !Finite(x.C))
                    {
                        return false;
                    }
                    // EMG1-BUS-01（FGR-EMG-065）：每宿主计数每条事件读端 2 比特、共 16 条；超过的读端行会让“同一事件 ≤ 3 次”失效，所以不收。
                    if (x.Role >= EmgConst.RoleTrigger && x.Role <= EmgConst.RoleLastRead && x.Port > EmgConst.EventPortBase && x.Port <= EmgConst.EventPortBase + EmgConst.EventKinds
                        && ++eventReads > EmgConst.HostCounterSlots)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private void EnsureProgramIndex()
        {
            if (_programIndex != null)
            {
                return;
            }
            _programIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < _d.EmgPrograms.Length; i++)
            {
                ProgramLists(ref _d, i, out EmgProgram p, out List<EmgNode> nodes, out List<EmgInstr> instrs);
                if ((p.Flags & EmgProgramFlags.IsReverse) != 0)
                {
                    continue; // EMG3-META-01：逆序树随前一行的正序树成对去重
                }
                string key = ProgramKey(p, nodes, instrs);
                if ((p.Flags & EmgProgramFlags.HasReverse) != 0 && i + 1 < _d.EmgPrograms.Length)
                {
                    ProgramLists(ref _d, i + 1, out EmgProgram rp, out List<EmgNode> rn, out List<EmgInstr> ri);
                    key += "|" + ProgramKey(rp, rn, ri);
                }
                _programIndex[key] = i; // 同键取后者不会发生：登记时已去重；读档来的表也逐行校验过
            }
        }

        /// <summary>把表里第 <paramref name="index"/> 个程序还原成“相对下标”的节点 / 指令列表（去重键与读档校验用）。</summary>
        private static void ProgramLists(ref CombatData d, int index, out EmgProgram p, out List<EmgNode> nodes, out List<EmgInstr> instrs)
        {
            p = d.EmgPrograms[index];
            nodes = new List<EmgNode>(p.NodeCount);
            instrs = new List<EmgInstr>(p.InstrTotal);
            // 节点按序铺满本程序的指令段（ProgramShapeValid），所以根节点的 FirstInstr 就是本程序指令段的起点。
            int baseInstr = p.NodeCount > 0 && p.FirstNode >= 0 && p.FirstNode < d.EmgNodes.Length ? d.EmgNodes[p.FirstNode].FirstInstr : 0;
            for (int j = 0; j < p.NodeCount && p.FirstNode + j < d.EmgNodes.Length; j++)
            {
                EmgNode n = d.EmgNodes[p.FirstNode + j];
                n.FirstInstr -= baseInstr;
                nodes.Add(n);
            }
            for (int k = 0; k < p.InstrTotal && baseInstr >= 0 && baseInstr + k < d.EmgInstrs.Length; k++)
            {
                instrs.Add(d.EmgInstrs[baseInstr + k]);
            }
        }

        /// <summary>武器表的程序下标要么 −1，要么指向已登记的程序，SpawnFlight 只能是 0 / 1；违反是调用方的编程错误（不悄悄改成“没有程序”）。
        /// 与读档用同一份校验（<see cref="WeaponEmgValid"/>）：写得进去的值存档后一定读得回来。</summary>
        private void RequireProgram(in CombatWeapon w)
        {
            if (!WeaponEmgValid(w, _d.EmgPrograms.Length))
            {
                throw new ArgumentOutOfRangeException(nameof(w), $"武器的程序下标 {w.Program}（程序表 {_d.EmgPrograms.Length} 行）或 SpawnFlight {w.SpawnFlight} 不合法");
            }
        }

        /// <summary>调用方给的因果链只能是 0（没有）或已经发过的号：给一个没发过的号，读档会把发号器推到它之后，“连续跑”和“存读档后续跑”发出的链就分叉了（FGT-EMG-042）。</summary>
        private bool ChainIssued(int chain) => chain < _d.EmgS[0].NextChain;

        // ─────────────────────────────── 总线、残骸、单位段 ───────────────────────────────

        /// <summary>未处理的涌现事件条数。</summary>
        public int EmgBusPending => _d.EmgBusPending;

        /// <summary>第 <paramref name="i"/> 条未处理的事件（按 Seq 先后）。</summary>
        public bool TryGetEmgEvent(int i, out EmgEvent e)
        {
            int at = _d.EmgS[0].BusHead + i;
            bool ok = i >= 0 && at < _d.EmgBus.Length;
            e = ok ? _d.EmgBus[at] : default;
            return ok;
        }

        /// <summary>EMG1-BUS-01：地点级监听掩码按读进来的程序表重算（O(程序数)；读档后调用）。</summary>
        private void RecomputeEmgListen()
        {
            uint m = 0u;
            for (int i = 0; i < _d.EmgPrograms.Length; i++)
            {
                m |= _d.EmgPrograms[i].ListenMask;
            }
            _d.EmgListen = m;
        }

        /// <summary>地点级监听掩码（位 k = 事件码 k 可能有程序读；0 = 本地点没有程序）。</summary>
        public uint EmgListenMask => _d.EmgListen;

        /// <summary>战斗事件总线的调试计数（调试层：处理 / 合并 / 链深截断 / 扇出截断 / 每宿主截断 / 近炸求值……；不进快照）。</summary>
        public EmgBusStats EmgBusStats => _d.EmgStats[0];

        private bool _actOn;

        /// <summary>
        /// EMG1-FUZZ-01（ADR-EMG-001 ⑫“死指令”）：按指令行的激活计数开关——只给模糊测试器用，正式流程不开。
        /// 开着时每步前把计数数组补到指令表行数（新登记的程序从 0 计）；关掉时数组清空、计数点只剩一条长度比较。计数不进快照、不进状态哈希，读档后从 0 计。
        /// </summary>
        public bool InstrActivationCounting
        {
            get => _actOn;
            set
            {
                _actOn = value;
                SyncInstrActivation();
            }
        }

        /// <summary>第 <paramref name="instr"/> 行指令（指令表绝对下标）累计被执行 / 唤起的次数（计数关着时恒 0）。</summary>
        public int InstrActivations(int instr) => instr >= 0 && instr < _d.EmgAct.Length ? _d.EmgAct[instr] : 0;

        /// <summary>EMG4-FUZZ-01：本行 id 稳定键（<see cref="EmgRule.IdKey"/>）的规则行累计成立次数（计数关着时恒 0）。同一计数键的多行分开计。</summary>
        public int EmgRuleRowActivations(int idKey)
        {
            for (int i = 0; idKey != 0 && i < _d.EmgRowAct.Length && i < _d.EmgRules.Length; i++)
            {
                if (_d.EmgRules[i].IdKey == idKey)
                {
                    return _d.EmgRowAct[i];
                }
            }
            return 0;
        }

        private void SyncInstrActivation()
        {
            int n = _actOn ? _d.EmgInstrs.Length : 0;
            if (_d.EmgAct.Length != n)
            {
                _d.EmgAct.Resize(n, NativeArrayOptions.ClearMemory);
            }
            int rows = _actOn ? _d.EmgRules.Length : 0;
            if (_d.EmgRowAct.Length != rows)
            {
                _d.EmgRowAct.Resize(rows, NativeArrayOptions.ClearMemory);
            }
        }

        /// <summary>某种事件累计入队条数（调试层；不进快照）。</summary>
        public long EmgEnqueuedOf(EmgEventKind kind) => (int)kind > 0 && (int)kind < _d.EmgKindEnq.Length ? _d.EmgKindEnq[(int)kind] : 0;

        /// <summary>某种事件最后处理的一条（调试层 / 自检看字段；没处理过返回 false）。</summary>
        public bool TryGetLastEmgEvent(EmgEventKind kind, out EmgEvent e)
        {
            bool ok = (int)kind > 0 && (int)kind < _d.EmgLastByKind.Length && _d.EmgLastByKind[(int)kind].Kind == kind;
            e = ok ? _d.EmgLastByKind[(int)kind] : default;
            return ok;
        }

        /// <summary>
        /// EMG1-BUS-01（FGR-EMG-066）：热更层在两步之间注入一条单位事件——接入 / 断开 / 拾取 / 夺控 / 归还（O(本单位程序根节点的指令行数)）。
        /// 宿主 = 单位武器的程序根节点；按需：程序不读这个事件码时不入队（返回 <see cref="EmgInjectResult.NoListener"/>）。每次注入开一条新因果链（ADR ⑨）。
        /// 与内核生产点走同一个入队口（同一套 Seq、积压保护），在下一步的 5d 段按 Seq 处理。
        /// </summary>
        public EmgInjectResult InjectEmgUnitEvent(EmgEventKind kind, int unitId, ushort code, int other = 0)
        {
            if (kind != EmgEventKind.Uplink && kind != EmgEventKind.Unlink && kind != EmgEventKind.Pickup && kind != EmgEventKind.Seize && kind != EmgEventKind.Release)
            {
                return EmgInjectResult.NotInjectable;
            }
            int slot = _d.SlotOf(unitId);
            if (slot < 0)
            {
                return EmgInjectResult.NoUnit;
            }
            if (kind == EmgEventKind.Unlink)
            {
                FlashStrip(unitId); // EMG1-FLASH-01（FGR-EMG-037）：信号离开即剥离，不看程序有没有监听 evt.unlink
            }
            long before = _d.EmgStats[0].Enqueued + _d.EmgStats[0].Merged;
            long lost = _d.EmgStats[0].Lost;
            EmgCtx saved = _d.EmgCtx;
            _d.EmgCtx = EmgCtx.None; // 注入不在任何出手里：新链、链深 0
            CombatLogic.EmgUnitEvent(ref _d, kind, slot, other, 0f, 0f, code, _d.Pos[slot]);
            _d.EmgCtx = saved;
            if (_d.EmgStats[0].Lost > lost)
            {
                return EmgInjectResult.Full;
            }
            if (_d.EmgStats[0].Enqueued + _d.EmgStats[0].Merged == before)
            {
                return EmgInjectResult.NoListener;
            }
            Touch();
            return EmgInjectResult.Enqueued;
        }

        /// <summary>测试 / 调试：以未处理队列里第 <paramref name="i"/> 条为父事件，按“事件触发的生成”入队一条子事件（链深 + 1、继承链；父事件链深已到 3 时不入队并计 DepthCut）。
        /// 子载荷 / 规则产物的真实生成在 EMG1-TRIG-01 / EMG2-RULE-01 走同一个内核入口。</summary>
        public bool EmgEmitChildForTests(int i, EmgEventKind kind)
        {
            if (!TryGetEmgEvent(i, out EmgEvent parent) || kind < EmgEventKind.Fire || (byte)kind > EmgConst.EventKinds)
            {
                return false;
            }
            bool ok = CombatLogic.EmgTryEmitChild(ref _d, parent, new EmgEvent { Kind = kind, EntKind = parent.EntKind, Ent = parent.Ent, Prog = parent.Prog, Node = parent.Node, Pos = parent.Pos });
            Touch();
            return ok;
        }

        /// <summary>测试 / 调试：对在飞的第 <paramref name="slot"/> 发弹体走一次弹体宿主事件的生产（与内核生产点同一段代码：按需过滤、每宿主上限、入队）。
        /// 穿透 / 撞单位与障碍的反弹在 EMG1-GRM-01 的真实弹道里调同一个生产点；这里让自检在那之前就能验证它的入队口径。</summary>
        public bool EmgProjectileEventForTests(int slot, EmgEventKind kind, int otherUnit, float value, float value2, ushort code)
        {
            if (slot < 0 || slot >= _d.Projectiles.Length || kind < EmgEventKind.Fire || (byte)kind > EmgConst.EventKinds)
            {
                return false;
            }
            CombatProjectile pr = _d.Projectiles[slot];
            long before = _d.EmgStats[0].Enqueued + _d.EmgStats[0].Merged;
            CombatLogic.EmgProjEvent(ref _d, ref pr, kind, otherUnit, otherUnit != 0 ? EmgEntKind.Unit : EmgEntKind.None, value, value2, code, pr.Pos);
            _d.Projectiles[slot] = pr;
            Touch();
            return _d.EmgStats[0].Enqueued + _d.EmgStats[0].Merged > before;
        }

        /// <summary>
        /// 原始注入一条事件（KRN-01 的底层入口，自检与读档对拍用；热更层的接入 / 断开 / 拾取 / 夺控 / 归还走 <see cref="InjectEmgUnitEvent"/>）。内核发 Seq（总线自己的计数器）；
        /// Chain = 0 时分配一条新的因果链（ADR ⑨“热更注入分配一个”）。事件码不在 1～29、链深 &gt; 3、程序下标越界、节点不在该程序里、链为负或没发过、数值不是有限数、
        /// 队列已满（16384）时拒绝（返回 false，队列不变）。校验与读档共用 <see cref="EventValid"/>。不经积压合并；入队的事件由下一步 5d 段（CombatLogic.StepEmgBus）处理。
        /// </summary>
        public bool InjectEmgEvent(in EmgEvent e)
        {
            if (!EventValid(e, ref _d) || !ChainIssued(e.Chain) || _d.EmgBusPending >= EmgConst.BusCapacity)
            {
                return false;
            }
            EmgScalars es = _d.EmgS[0];
            EmgEvent x = e;
            x.Seq = es.EmgSeq;
            es.EmgSeq = unchecked(es.EmgSeq + 1);
            bool opened = x.Chain == 0;
            if (opened)
            {
                x.Chain = es.NextChain++;
            }
            _d.EmgS[0] = es;
            _d.EmgBus.Add(x);
            if (opened)
            {
                CombatLogic.EmgChainLog(ref _d, EmgChainNode.Inject, x.Chain, x.Depth, (int)x.Kind, x.EntKind == EmgEntKind.Unit ? x.Ent : 0, x.Pos); // EMG1-CHAIN-01
            }
            _d.EmgPortCount[(int)x.Kind] = _d.EmgPortCount[(int)x.Kind] + 1;
            // EMG1-BUS-01：调试计数与内核生产点同一口径（入队数 / 峰值 / 每种入队数）。
            EmgBusStats st = _d.EmgStats[0];
            st.Enqueued++;
            st.MaxPending = Math.Max(st.MaxPending, _d.EmgBusPending);
            _d.EmgStats[0] = st;
            _d.EmgKindEnq[(int)x.Kind] = _d.EmgKindEnq[(int)x.Kind] + 1;
            Touch();
            return true;
        }

        public int WreckCount => _d.Wrecks.Length;

        // ─────────────────────────────── EMG1-ENT-01：实体档案、公共属性、阵亡与残骸计数 ───────────────────────────────

        /// <summary>写实体档案表（前 <see cref="EmgConst.ProfileSlots"/> 行是种类默认，其后组合行）与动能 / 破片参数。行数不足、数值不在 0～1 / 为负时整份拒绝（保留原表）。</summary>
        public bool SetEntityProfiles(System.Collections.Generic.IReadOnlyList<EmgProfile> rows, in EmgEntityParams p)
        {
            if (rows == null || rows.Count < EmgConst.ProfileSlots || rows.Count > short.MaxValue || p.FragCount < 0 || p.FragCount > 16
                || !(Finite(p.FragDamage) && Finite(p.FragSpeed) && Finite(p.FragRange) && Finite(p.FragThreshold) && Finite(p.KineticImpact))
                || p.EraFragCount < 0 || p.EraFragCount > 16 || !(Finite(p.EraFragDamage) && Finite(p.EraFragSpeed) && Finite(p.EraFragRange)))
            {
                return false;
            }
            foreach (EmgProfile r in rows)
            {
                if (!(Finite(r.Mass) && r.Mass >= 0f && In01(r.Conductive) && In01(r.Flammable) && In01(r.Magnetic) && In01(r.ResistCold) && In01(r.ResistHeat)
                      && In01(r.ResistElec) && In01(r.ResistCorrode) && In01(r.ResistMag) && In01(r.ResistHack) && Finite(r.Brittle) && r.Displace <= 1))
                {
                    return false;
                }
            }
            _d.EmgProfiles.Clear();
            foreach (EmgProfile r in rows)
            {
                _d.EmgProfiles.Add(r);
            }
            _d.EmgEntParams[0] = p;
            return true;
        }

        private static bool In01(float v) => v >= 0f && v <= 1f;

        public int EntityProfileCount => _d.EmgProfiles.Length;

        public EmgProfile EntityProfileAt(int index) => CombatLogic.EmgProfileAt(ref _d, index);

        public EmgEntityParams EntityParams => _d.EmgEntParams[0];

        /// <summary>写单位的实体档案下标（机器按底盘、敌人按材质）与质量（0 = 按档案推算）；不碰涌现状态的其余字段。</summary>
        public bool SetUnitProfile(int unitId, short profile, float mass)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || profile < -1 || profile >= _d.EmgProfiles.Length || !Finite(mass) || mass < 0f)
            {
                return false;
            }
            _d.EProfile[i] = profile;
            EmgUnitState u = _d.EmgUnit[i];
            u.Mass = mass;
            _d.EmgUnit[i] = u;
            Touch();
            return true;
        }

        /// <summary>
        /// FGR-EMG-110 / 111：任一实体的公共属性块（质量 / 导电 / 可燃 / 磁性 / 热量 / 电荷 / 完整度 / 材质 / 抗性）。单位按单位 ID；弹体（含破片）、无人机（含哨戒桩）、残骸按稳定 ID。
        /// O(该种实体数)，只给表现层悬停与自检用，不按帧。
        /// </summary>
        public bool TryGetEntityProps(EmgEntKind kind, int id, out EmgEntityProps props)
        {
            props = default;
            switch (kind)
            {
                case EmgEntKind.Unit:
                {
                    int i = _d.SlotOf(id);
                    if (i < 0)
                    {
                        return false;
                    }
                    props = CombatLogic.EmgUnitProps(ref _d, i);
                    return true;
                }
                case EmgEntKind.Projectile:
                    for (int i = 0; i < _d.Projectiles.Length; i++)
                    {
                        if (_d.Projectiles[i].Id == id)
                        {
                            props = CombatLogic.EmgProjProps(ref _d, _d.Projectiles[i]);
                            return true;
                        }
                    }
                    return false;
                case EmgEntKind.Drone:
                    for (int i = 0; i < _d.Drones.Length; i++)
                    {
                        if (_d.Drones[i].Id == id)
                        {
                            props = CombatLogic.EmgDroneProps(ref _d, _d.Drones[i]);
                            return true;
                        }
                    }
                    return false;
                case EmgEntKind.Wreck:
                    for (int i = 0; i < _d.Wrecks.Length; i++)
                    {
                        if (_d.Wrecks[i].Id == id)
                        {
                            props = CombatLogic.EmgWreckProps(ref _d, _d.Wrecks[i]);
                            return true;
                        }
                    }
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>
        /// ADR ⑦ 第 3 条“直接击毁”（碎裂 / 湮灭 / 处决等不留残骸）：普通单位当场阵亡且不留残骸；外部血量单位发一条致死伤害请求（伤害 = 镜像血量）并记“不留残骸”，
        /// 热更层判死后经 SetHealth / Kill 回到阵亡入口（下一次血量同步不会把它复活）。阶段 2 的碎裂 / 处决规则调同一个内核入口。
        /// </summary>
        public bool DestroyDirect(int id, int attackerId)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            bool ok = CombatLogic.EmgDestroyDirect(ref _d, i, _d.SlotOf(attackerId));
            Touch();
            return ok;
        }

        /// <summary>残骸可靠计数（进快照）：生成过的、到期崩解的、满容量时最早崩解的、被打掉的（“崩解计数可见，不静默”）。</summary>
        public (int Born, int Aged, int Capped, int Destroyed) WreckCounts
        {
            get
            {
                EmgScalars es = _d.EmgS[0];
                return (es.WrecksBorn, es.WrecksAged, es.WrecksCapped, es.WrecksDestroyed);
            }
        }

        /// <summary>测试 / 调试：给一块残骸一个滑行速度（与推铲同一套滑行 / 撞击结算），模拟“被推了一下”。</summary>
        public bool PushWreckForTests(int wreckId, Unity.Mathematics.float2 velocity, int pusherUnitId)
        {
            for (int i = 0; i < _d.Wrecks.Length; i++)
            {
                if (_d.Wrecks[i].Id != wreckId)
                {
                    continue;
                }
                EmgWreck k = _d.Wrecks[i];
                k.Vel = velocity;
                float tau = _d.Config.EmgKnockSeconds > 0f ? _d.Config.EmgKnockSeconds : EmgConst.DefaultKnockSeconds;
                k.Decel = Unity.Mathematics.math.length(velocity) / (2f * tau);
                k.PushDist = 0f;
                k.PushBy = pusherUnitId;
                k.PushCause = EmgConst.PushCauseKnock;
                _d.Wrecks[i] = k;
                Touch();
                return true;
            }
            return false;
        }

        public bool TryGetWreck(int index, out EmgWreck w)
        {
            bool ok = index >= 0 && index < _d.Wrecks.Length;
            w = ok ? _d.Wrecks[index] : default;
            return ok;
        }

        /// <summary>EMG1-TRIG-01：障碍 / 残骸变了——EmgHash 下次查询时重建（脏标记在 EmgS 里，内核一步的作业副本与主线程共用）。</summary>
        private void EmgHashDirty()
        {
            EmgScalars es = _d.EmgS[0];
            es.HashDirty = 1;
            _d.EmgS[0] = es;
        }

        /// <summary>登记一个残骸（发稳定 Id）。满了（<see cref="EmgConst.DefaultWreckCapacity"/>）、数值不合理（与读档同一份 <see cref="WreckValid"/>）或链没发过返回 false——
        /// 满了的“最早的崩解为碎屑”归 EMG1-ENT-01。</summary>
        public bool TryAddWreck(in EmgWreck wreck, out int id)
        {
            EmgHashDirty(); // EMG1-TRIG-01：残骸圆收在 EmgHash 里（即时命中掩体检测）
            id = 0;
            EmgWreck w = wreck;
            w.Id = 1; // 只为过校验；真正的号下面发
            if (_d.Wrecks.Length >= EmgConst.DefaultWreckCapacity || !WreckValid(w) || !ChainIssued(w.Chain))
            {
                return false;
            }
            EmgScalars es = _d.EmgS[0];
            w.Id = id = es.NextWreckId++;
            _d.EmgS[0] = es;
            _d.Wrecks.Add(w);
            Touch();
            return true;
        }

        /// <summary>写单位的实体档案下标（−1 = 种类默认）与涌现状态基本段。不存在的单位、档案 &lt; −1、LastHitBy / LastHitChain 为负（与读档同一份 <see cref="UnitEmgValid"/>）、链没发过时拒绝。</summary>
        public bool SetUnitEmg(int unitId, short profile, in EmgUnitState state)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || !UnitEmgValid(profile, state) || !ChainIssued(state.LastHitChain))
            {
                return false;
            }
            _d.EProfile[i] = profile;
            _d.EmgUnit[i] = state;
            Touch();
            return true;
        }

        // ─────────────────────────────── EMG3-SQD-01：信号中继（FGR-EMG-132）───────────────────────────────

        /// <summary>
        /// 装 / 卸信号中继（热更层按结构模块的 sqd.relay scope 声明在生成 / 装配变化时写，不认模块 ID）。装上时追加一行（已有就不动，保留本场计数），卸下时删掉这一行（按序删除，保持顺序）。
        /// 不存在的单位拒绝。O(中继机器数)。
        /// </summary>
        public bool SetUnitRelay(int unitId, bool on)
        {
            if (_d.SlotOf(unitId) < 0)
            {
                return false;
            }
            for (int r = 0; r < _d.Relays.Length; r++)
            {
                if (_d.Relays[r].Unit == unitId)
                {
                    if (!on)
                    {
                        _d.Relays.RemoveAt(r);
                        Touch();
                    }
                    return true;
                }
            }
            if (on)
            {
                _d.Relays.Add(new EmgRelay { Unit = unitId, WinSec = -1 });
                Touch();
            }
            return true;
        }

        /// <summary>这台机器装着信号中继时给出它的转发 / 限流计数（悬停“已转发 N 次 · 限流未转发 M 次”）。</summary>
        public bool TryGetRelay(int unitId, out EmgRelay relay)
        {
            for (int r = 0; r < _d.Relays.Length; r++)
            {
                if (_d.Relays[r].Unit == unitId)
                {
                    relay = _d.Relays[r];
                    return true;
                }
            }
            relay = default;
            return false;
        }

        public int RelayCount => _d.Relays.Length;

        /// <summary>两台单位此刻是否同在一个中继组（某台活着的中继机器的中继范围内同时有两者；FGR-EMG-133 / 172）。</summary>
        public bool SameRelayGroup(int unitA, int unitB) => CombatLogic.EmgSameRelayGroup(ref _d, _d.SlotOf(unitA), _d.SlotOf(unitB));

        // ─────────────────────────────── EMG3-CHS-01：底盘特性与 chs.* 状态端口 ───────────────────────────────

        /// <summary>写单位的底盘特性机制（热更层按 fg.TbChassisTrait 在生成 / 装配变化时写，与 SetUnitWeapon 同时机；O(带特性单位)）。不存在的单位、越界机制拒绝。</summary>
        public bool SetUnitTrait(int unitId, byte kind)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || kind >= EmgTraitConst.Count)
            {
                return false;
            }
            if (_d.EmgUnit[i].Trait == kind)
            {
                return true;
            }
            CombatLogic.EmgSetTrait(ref _d, i, kind);
            Touch();
            return true;
        }

        /// <summary>设置单位寻路移动类别（不进战斗二进制快照，读档复挂由热更层同步写入）。</summary>
        public void SetUnitNavClass(int unitId, byte navClass)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || navClass >= BinGames.Sim.Nav.NavConst.MaxClasses)
            {
                return;
            }
            if (_d.NavClass[i] != navClass)
            {
                _d.NavClass[i] = navClass;
                Touch();
            }
        }

        /// <summary>FG-GAP-176：装 / 卸冲刺器（热更层按装配写）。不存在的单位拒绝。</summary>
        public bool SetUnitDash(int unitId, bool on)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0)
            {
                return false;
            }
            CombatLogic.EmgSetDash(ref _d, i, on);
            Touch();
            return true;
        }

        /// <summary>写一种机制的 4 个参数（fg.TbChassisTrait paramKeys 的 emg.trait.* 值；表数据，不进快照）。</summary>
        public void SetTraitParams(byte kind, Unity.Mathematics.float4 p)
        {
            if (kind < EmgTraitConst.Count && Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(p)))
            {
                _d.EmgTraitParams[kind] = p;
            }
        }

        private uint _allowedTraits = uint.MaxValue;

        /// <summary>
        /// EMG3-CHS-02（FGR-EMG-142 负向）：读档时允许出现的底盘特性机制（位 k = 机制 k；位 0“没有特性”恒允许）。热更层建地点时按 fg.TbChassisTrait 的正式行（非预留）写；
        /// 快照里有单位带着别的机制（只存在于自检数据的测试底盘行）→ <see cref="Load"/> 返回 <see cref="CombatLoadResult.ReservedTrait"/>。没写过 = 全部允许（纯内核自检）。表数据，不进快照。
        /// </summary>
        public void SetAllowedTraits(uint mask) => _allowedTraits = mask | 1u;

        /// <summary>EMG3-CHS-02 自检桩：测试水域（圆心、半径；半径 ≤ 0 = 清掉）。正式水面地形（FG18-SEA-01）落地前只有它让 chs.water 为真；不进快照，正式代码不调用。</summary>
        public void SetWaterForTests(Unity.Mathematics.double2 center, float radius) =>
            _d.WaterTest = radius > 0f && Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(center)) && float.IsFinite(radius)
                ? new Unity.Mathematics.float4((float)center.x, (float)center.y, radius, 0f) : default;

        /// <summary>单位此刻的 chs.* 状态位（<see cref="EmgTraitConst"/>.Chs*；内核派生，热更层悬停 / 自检读）。不存在的单位 = 0。</summary>
        public byte ChsOf(int unitId) => CombatLogic.ChsMask(ref _d, _d.SlotOf(unitId));

        public byte TraitOf(int unitId)
        {
            int i = _d.SlotOf(unitId);
            return i >= 0 ? _d.EmgUnit[i].Trait : EmgTraitConst.None;
        }

        /// <summary>拖带 / 拖挂运行态（悬停“车上带着一块油”、自检用）。</summary>
        public bool TryGetTraitRun(int unitId, out EmgTraitRun run)
        {
            for (int r = 0; r < _d.TraitRun.Length; r++)
            {
                if (_d.TraitRun[r].Unit == unitId)
                {
                    run = _d.TraitRun[r];
                    return true;
                }
            }
            run = default;
            return false;
        }

        public int TraitRunCount => _d.TraitRun.Length;
        public int MetaRunCount => _d.MetaRun.Length;
        public long BeatCount => _d.EmgS[0].BeatCount;

        /// <summary>第 <paramref name="index"/> 架无人机的电荷（DEBT-EMG2REACT02-04）。越界 = 0。</summary>
        public float DroneCharge(int index) => index >= 0 && index < _d.Drones.Length ? _d.Drones[index].Charge : 0f;

        public bool TryGetUnitEmg(int unitId, out short profile, out EmgUnitState state)
        {
            int i = _d.SlotOf(unitId);
            profile = i >= 0 ? _d.EProfile[i] : (short)-1;
            state = i >= 0 ? _d.EmgUnit[i] : default;
            return i >= 0;
        }

        // ─────────────────────────────── 哈希 ───────────────────────────────

        /// <summary>涌现状态的完整哈希（FNV-1a 64，覆盖格式 16 Emg 段的全部字节：发号器、三张表、武器程序、单位段、弹体 Id 与五元组、无人机 Id、未处理事件、残骸）。</summary>
        public ulong EmgStateHash()
        {
            using var ms = new MemoryStream(256 + _d.Projectiles.Length * 48);
            using var w = new BinaryWriter(ms);
            WriteEmg(w, 0, int.MaxValue, 0, CombatConst.FormatVersion, true); // EMGR-TALLY-01：计数表段 33 与标量段第 28 字段不进哈希
            w.Flush();
            ulong h = 14695981039346656037UL;
            byte[] buf = ms.GetBuffer();
            for (int i = 0; i < ms.Length; i++)
            {
                h ^= buf[i];
                h *= 1099511628211UL;
            }
            return h;
        }

        /// <summary>有涌现状态（程序表 / 未处理事件 / 残骸 / 任一单位的涌现段不是缺省）时才把 <see cref="EmgStateHash"/> 混进 <see cref="StateHash"/>：
        /// 程序表为空的现有旅程哈希与格式 15 逐字相同（卡片“程序表为空时 StateHash 逐字不变”）；弹体 / 无人机的发号只是簿记，在这之前不影响任何结算。</summary>
        private void MixEmergence(ref ulong h)
        {
            if (EmgActive())
            {
                Mix(ref h, (long)EmgStateHash());
            }
        }

        private bool EmgActive()
        {
            EmgScalars ec = _d.EmgS[0];
            if (_d.EmgPrograms.Length > 0 || _d.EmgBusPending > 0 || _d.Wrecks.Length > 0 || ec.WrecksBorn > 0 || EmgHasCounts()
                || ec.PatchLive > 0 || ec.PatchesBorn > 0 || _d.Fields.Length > 0 || _d.Wires.Length > 0 || _d.CoatFx.Length > 0
                || _d.TraitRun.Length > 0 || _d.MetaRun.Length > 0 || ec.BeatCount != 0 || _d.Relays.Length > 0 || _d.Hijacks.Length > 0 || _d.Overclocks.Length > 0 || _d.MarshElecShape.Length > 0 || _d.Worms.Length > 0 || _d.Fleets.Length > 0 || _d.FleetStrikes.Length > 0 || _d.FleetMarks.Length > 0 || _d.EmgStructPending.Length > 0 || _d.EmgStructOut.Length > 0 || PitState() || ClueHalfState()) // EMG2-MAT-01：有过斑块 / 场才进哈希（没有物质时金标准逐字不变）
            {
                return true;
            }
            for (int i = 0; i < _d.Count; i++)
            {
                EmgUnitState u = _d.EmgUnit[i];
                if (_d.EProfile[i] != -1 || u.PrevMatterMask != 0u || u.LastHitBy != 0 || u.LastHitChain != 0 || u.HeatLatch != 0 || u.Mass != 0f || u.DeathFlags != 0 || u.EraMiss != 0 || u.EraRefillT != 0f
                    || !u.Stage2Default || u.Trait != 0)
                {
                    return true;
                }
            }
            return false;
        }

        // ─────────────────────────────── 快照（格式 16 的 Emg 段）───────────────────────────────

        /// <summary>测试用：按格式 16 写快照，但段标记为 <paramref name="shortTag"/> 的 Emg 段每条记录只写前 <paramref name="fieldCap"/> 个字段（模拟本阶段较早提交写出的短段）；
        /// <paramref name="extraBytes"/> &gt; 0 时每段每条记录尾部多写这么多字节、字段数 +1，并多写一个不认识的段（模拟较晚提交写出的长段 / 新段）。</summary>
        public byte[] SerializeEmgShapeForTests(int shortTag, int fieldCap, int extraBytes) =>
            SerializeFormat(CombatConst.FormatVersion, shortTag, Math.Max(0, fieldCap), Math.Max(0, extraBytes));

        private const int UnknownSegmentTagForTests = 9999;

        /// <summary>测试用（EMG4-TER-02，ADR 短段条款）：模拟 EMG4-TER-01 写出的快照——段 30 只有前 5 个字段、没有段 31。</summary>
        public byte[] SerializeTer01ShapeForTests()
        {
            _omitScorchSegForTests = true;
            try
            {
                return SerializeFormat(CombatConst.FormatVersion, EmgConst.SegPitStats, 5, 0);
            }
            finally
            {
                _omitScorchSegForTests = false;
            }
        }

        private bool _omitScorchSegForTests;

        /// <summary>测试用（EMGR-TALLY-01）：模拟本卡之前写出的快照——标量段 27 字段（没有 TallyFloor）、没有段 33 计数表。</summary>
        public byte[] SerializePreTallyForTests()
        {
            _preTallyForTests = true;
            try
            {
                return Serialize();
            }
            finally
            {
                _preTallyForTests = false;
            }
        }

        private bool _preTallyForTests;

        private int TallyRows()
        {
            int n = 0;
            for (int i = 0; i < _d.EmgChainTally.Length; i++)
            {
                n += _d.EmgChainTally[i].x != 0 ? 1 : 0;
            }
            return n;
        }

        private void WriteEmg(BinaryWriter w, int shortTag, int fieldCap, int extraBytes, int format = CombatConst.FormatVersion, bool hash = false)
        {
            var sw = new EmgSegmentWriter(w, shortTag, fieldCap, extraBytes);
            bool v17 = format >= 17;
            bool v18 = format >= 18; // EMG3-CHS-01：段 22～24、单位段 + 特性、无人机段 + 电荷
            bool v20 = format >= 20; // EMG4-HIJ-01：段 27 信号劫持
            bool v27 = format >= 27; // 群体标记半径 MarkRadius（段 5 武器尾追加）
            // EMG1-FLASH-01：+ 段 14（刷写变体表）；EMG1-CHAIN-01：+ 段 15 / 16（可靠计数）；EMG2-MAT-01（格式 17）：+ 段 17～19（斑块 / 活跃场 / 档案稳定键）
            bool half = v20 && ClueHalfState(); // EMG4-FUSE-02：段 32 只在有在途线索登记时写
            bool tallyOut = v20 && !hash && !_preTallyForTests; // EMGR-TALLY-01：标量段第 28 字段 TallyFloor + 段 33 计数表（不进哈希；测试可模拟本卡之前的旧档）
            bool tallyOver = tallyOut && format >= 27; // FG15-SYS-02：段 33 追加溢出表行与丢弃下限行
            int tallyRows = tallyOut ? TallyRows() + (tallyOver ? _d.EmgTallyOver.Count() + (_d.EmgTallyDropMax[0] > 0 ? 1 : 0) : 0) : 0;
            bool oc = format >= 21 && _d.Overclocks.Length > 0; // FG11-FAC-01：段 34 只在有超频记录时写（没有时快照与哈希逐字不变）
            bool marshElec = format >= 22 && _d.MarshElecShape.Length > 0; // FG11-REACT-01：段 35 只在酸沼电解过时写
            bool worms = format >= 24 && _d.Worms.Length > 0; // FG12-EVT-02：段 39 只在有蠕虫时写（没有时快照与哈希逐字不变）
            bool structPend = format >= 26 && _d.EmgStructPending.Length + _d.EmgStructOut.Length > 0; // FG15-SYS-01（P19）：段 43 只在有已发布未取走 / 待发布的斑块蚀设施条目时写
            int fleetSegs = format >= 25 ? (_d.Fleets.Length > 0 ? 1 : 0) + (_d.FleetStrikes.Length > 0 ? 1 : 0) + (_d.FleetMarks.Length > 0 ? 1 : 0) : 0; // FG13-FAC-01：段 40～42 只在非空时写
            bool v23 = format >= 23; // FG11-ATTR-01：归属 8 格（斑块 / 残骸 / 顺延段尾追加 4 个）+ 段 36～38 归因
            int attrSegs = AttrSegmentCount(format, hash, out int attrUnitRows, out int attrChainRows);
            bool pits = v20 && PitState(); // EMG4-TER-01：熔坑三段（EMG4-TER-02 + 段 31 焦土累计点 = 四段）只在有地形状态时写（没有时快照与哈希逐字不变）
            w.Write(16 + (v17 ? 5 : 0) + (v18 ? 5 : 0) + (v20 ? 1 : 0) + (pits ? (_omitScorchSegForTests ? 3 : 4) : 0) + (half ? 1 : 0) + (tallyRows > 0 ? 1 : 0) + (oc ? 1 : 0) + (marshElec ? 1 : 0) + (worms ? 1 : 0) + (structPend ? 1 : 0) + fleetSegs + attrSegs + (extraBytes > 0 ? 1 : 0)); // EMG3-FUSE-01：格式 18 起 + 段 26（线索去重）// EMG3-SQD-01：格式 18 内 + 段 25（信号中继） // EMG2-RECL-01：格式 17 内 + 段 20（导线）；EMG2-REACT-02：+ 段 21（沾染行计时）
            EmgScalars es = _d.EmgS[0];
            sw.Begin(EmgConst.SegScalars, v17 ? (tallyOut ? 29 : 27) : 12, 1);
            if (sw.F()) w.Write(es.NextProjId);
            if (sw.F()) w.Write(es.NextDroneId);
            if (sw.F()) w.Write(es.NextWreckId);
            if (sw.F()) w.Write(es.NextPatchId);
            if (sw.F()) w.Write(es.NextFieldId);
            if (sw.F()) w.Write(es.NextChain);
            if (sw.F()) w.Write(es.EmgSeq);
            if (sw.F()) w.Write(es.NextZoneId); // EMG1-TRIG-01：尾部追加，短段读到取 1
            if (sw.F()) w.Write(es.WrecksBorn); // EMG1-ENT-01：尾部追加 4 个残骸可靠计数，短段读到取 0
            if (sw.F()) w.Write(es.WrecksAged);
            if (sw.F()) w.Write(es.WrecksCapped);
            if (sw.F()) w.Write(es.WrecksDestroyed);
            if (v17)
            {
                // EMG2-MAT-01：尾部追加 10 个斑块可靠计数（降级计数可见、不静默），短段读到取 0
                if (sw.F()) w.Write(es.PatchesBorn);
                if (sw.F()) w.Write(es.PatchesMerged);
                if (sw.F()) w.Write(es.PatchesExpired);
                if (sw.F()) w.Write(es.PatchSoftMerged);
                if (sw.F()) w.Write(es.PatchSoftExpired);
                if (sw.F()) w.Write(es.PatchCapMerged);
                if (sw.F()) w.Write(es.PatchCapExpired);
                if (sw.F()) w.Write(es.PatchDropped);
                if (sw.F()) w.Write(es.PatchDeferred);
                if (sw.F()) w.Write(es.WrecksToDebris);
                if (sw.F()) w.Write(es.NextWireId); // EMG2-RECL-01：尾部追加，短段读到取导线表最大 Id + 1
                if (sw.F()) w.Write(es.PersistCapped); // EMG2-PERSIST-01：尾部追加，短段读到取 0
                if (sw.F()) w.Write(es.PersistCleared);
                if (sw.F()) w.Write(es.SolidAbsorbs);
                if (sw.F()) w.Write(es.WreckFires);
                if (sw.F()) w.Write(es.TallyFloor); // EMGR-TALLY-01：尾部追加（哈希与旧档不写；读不到 = 旧档，取 NextChain）
                if (sw.F()) w.Write(es.MatterFlushPending); // EMGR-E2E-01（DEBT-EMGRFIELD01-01）：尾部追加 1 B（哈希不写；读不到 = 旧档，取 0 = 原行为）
            }
            sw.EndRecord();
            sw.End();

            sw.Begin(EmgConst.SegPrograms, ProgramFields, _d.EmgPrograms.Length);
            for (int i = 0; i < _d.EmgPrograms.Length; i++)
            {
                WriteProgramRec(w, _d.EmgPrograms[i], sw);
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegNodes, NodeFields, _d.EmgNodes.Length);
            for (int i = 0; i < _d.EmgNodes.Length; i++)
            {
                WriteNodeRec(w, _d.EmgNodes[i], sw);
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegInstrs, InstrFields, _d.EmgInstrs.Length);
            for (int i = 0; i < _d.EmgInstrs.Length; i++)
            {
                WriteInstrRec(w, _d.EmgInstrs[i], sw);
                sw.EndRecord();
            }
            sw.End();

            sw.Begin(EmgConst.SegWeapons, (v17 ? WeaponFields + 6 : WeaponFields + 3) + (v18 ? 1 : 0) + (v27 ? 1 : 0), _d.Weapons.Length);
            for (int i = 0; i < _d.Weapons.Length; i++)
            {
                WriteWeaponEmg(w, _d.Weapons[i], sw);
                // EMG1-FLASH-01：刷写变体表表头（尾部追加；不进 WriteWeaponEmg——那份字段清单也是武器去重键，表头是登记后才挂上的派生关系）
                Unity.Mathematics.int4 fh = i < _d.FlashHead.Length ? _d.FlashHead[i] : new Unity.Mathematics.int4(-1, 0, 0, 0);
                if (sw.F()) w.Write(fh.x);
                if (sw.F()) w.Write((byte)fh.y);
                if (sw.F()) w.Write((byte)fh.z);
                if (v17)
                {
                    if (sw.F()) w.Write(_d.Weapons[i].FieldPort); // EMG2-FLD-01：部件场（尾部追加，短段读到取 0 = 没有）
                    if (sw.F()) w.Write(_d.Weapons[i].FieldRadius);
                    if (sw.F()) w.Write(_d.Weapons[i].ClawSalvage); // EMG2-RECL-01：拆解钳（尾部追加，短段读到取 0 = 没有）
                }
                if (v18)
                {
                    if (sw.F()) w.Write(_d.Weapons[i].DrawHeat); // EMG3-CHS-02：取水不计的那份积热（尾部追加，短段读到取 0 = 没有）
                }
                if (v27)
                {
                    if (sw.F()) w.Write(_d.Weapons[i].MarkRadius); // 群体标记半径（尾部追加，短段读到取 0 = 仅主目标）
                }
                sw.EndRecord();
            }
            sw.End();

            sw.Begin(EmgConst.SegUnits, (v17 ? 9 + UnitStage2Fields : 9) + (v18 ? 1 : 0) + (v20 ? 1 : 0), _d.Count); // EMGR-CMD-01：版本 20 内 + 教义自卫标记
            for (int i = 0; i < _d.Count; i++)
            {
                EmgUnitState u = _d.EmgUnit[i];
                if (sw.F()) w.Write(_d.EProfile[i]);
                if (sw.F()) w.Write(u.PrevMatterMask);
                if (sw.F()) w.Write(u.LastHitBy);
                if (sw.F()) w.Write(u.LastHitChain);
                if (sw.F()) w.Write(u.HeatLatch); // EMG1-BUS-01：尾部追加（同一格式 16 内只追加，短段读到取 0）
                if (sw.F()) w.Write(u.Mass); // EMG1-ENT-01：尾部追加 2 个（质量、待处理阵亡标志），短段读到取 0
                if (sw.F()) w.Write(u.DeathFlags);
                if (sw.F()) w.Write(u.EraMiss); // EMG1-FW-01（FGR-EMG-233）：尾部追加 2 个（缺块掩码、补块计时），短段读到取 0 = 满块
                if (sw.F()) w.Write(u.EraRefillT);
                if (v17)
                {
                    WriteUnitStage2(w, u, sw); // EMG2-MAT-01：尾部追加 22 个（温度、7 个累积量、相态位、7 个计时、6 个抗性覆盖）
                }
                if (v18)
                {
                    if (sw.F()) w.Write(u.Trait); // EMG3-CHS-01：格式 18 尾部追加（短段 / ≤ 17 版取 0）
                }
                if (v20)
                {
                    if (sw.F()) w.Write(_d.Siege[i].SelfDefense); // EMGR-CMD-01（FG-GAP-142）：同版本 20 内追加（自描述段，短段读到取 0 = 没交给教义自卫）
                }
                sw.EndRecord();
            }
            sw.End();

            sw.Begin(EmgConst.SegProjectiles, v17 ? 25 : 20, _d.Projectiles.Length); // EMG1-GRM-01：16 → 20 个字段；EMG2-MAT-01（格式 17）：+ 记号高 8 位
            for (int i = 0; i < _d.Projectiles.Length; i++)
            {
                CombatProjectile p = _d.Projectiles[i];
                if (sw.F()) w.Write(p.Id);
                if (sw.F()) w.Write(p.Prog);
                if (sw.F()) w.Write(p.Chain);
                if (sw.F()) w.Write(p.Coat);
                if (sw.F()) w.Write(p.PrevMatterMask);
                if (sw.F()) w.Write(p.TrigUsed);
                if (sw.F()) w.Write(p.HomingTarget);
                if (sw.F()) w.Write(p.Mass);
                if (sw.F()) w.Write(p.Age);
                if (sw.F()) w.Write(p.Node);
                if (sw.F()) w.Write(p.Gen);
                if (sw.F()) w.Write(p.PierceLeft);
                if (sw.F()) w.Write(p.BounceLeft);
                if (sw.F()) w.Write(p.Depth);
                if (sw.F()) w.Write((byte)p.Flags);
                if (sw.F()) w.Write(p.IgnoreUnit); // EMG1-TRIG-01：尾部追加
                if (sw.F()) w.Write(p.ModQ); // EMG1-GRM-01：尾部追加 4 个（短段读到取缺省 = 没有修饰）
                if (sw.F()) w.Write((byte)p.Mods);
                if (sw.F()) w.Write(p.BounceObs);
                if (sw.F()) w.Write(p.Intercepts);
                if (v17)
                {
                    if (sw.F()) w.Write((byte)((ushort)p.Flags >> 8)); // EMG2-MAT-01：弹体记号高 8 位（NoNamed 等），短段读到取 0
                    if (sw.F()) w.Write(p.LockQ); // EMG2-FLD-01：尾部追加 3 个（短段读到取 0 = 没有失锁 / 没有记过 / 不拖尾）
                    if (sw.F()) w.Write(p.FieldOnce);
                    if (sw.F()) w.Write(p.TrailLeft);
                    if (sw.F()) w.Write(p.SlowQ); // EMG2-REACT-02：同版本 17 尾部追加（短段取 0）
                }
                sw.EndRecord();
            }
            sw.End();

            sw.Begin(EmgConst.SegDrones, (v18 ? 5 : 4) + (v20 ? 1 : 0), _d.Drones.Length);
            for (int i = 0; i < _d.Drones.Length; i++)
            {
                CombatDrone dr = _d.Drones[i];
                if (sw.F()) w.Write(dr.Id);
                if (sw.F()) w.Write(dr.Active); // EMG1-FLASH-01：尾部追加 3 个（短段读到 Active = 255 按全长、Strip / Pause = 0）
                if (sw.F()) w.Write(dr.Strip);
                if (sw.F()) w.Write(dr.Pause);
                if (v18)
                {
                    if (sw.F()) w.Write(dr.Charge); // EMG3-CHS-01（DEBT-EMG2REACT02-04）：尾部追加，短段读到取 0
                }
                if (v20)
                {
                    if (sw.F()) w.Write(dr.PrevMatterMask); // EMGR-FIELD-01：同版本 20 内尾部追加（自描述，短段取 0）；读档后不重复发 enter
                }
                sw.EndRecord();
            }
            sw.End();

            int head = es.BusHead;
            sw.Begin(EmgConst.SegBus, 16, _d.EmgBus.Length - head);
            for (int i = head; i < _d.EmgBus.Length; i++)
            {
                EmgEvent e = _d.EmgBus[i];
                if (sw.F()) w.Write((byte)e.Kind);
                if (sw.F()) w.Write(e.Depth);
                if (sw.F()) w.Write((byte)e.EntKind);
                if (sw.F()) w.Write((byte)e.OtherKind);
                if (sw.F()) w.Write(e.Code);
                if (sw.F()) w.Write(e.Code2);
                if (sw.F()) w.Write(e.Ent);
                if (sw.F()) w.Write(e.Other);
                if (sw.F()) w.Write(e.Prog);
                if (sw.F()) w.Write(e.Chain);
                if (sw.F()) w.Write(e.Seq);
                if (sw.F()) w.Write(e.Node);
                if (sw.F()) w.Write(e.Value);
                if (sw.F()) w.Write(e.Value2);
                if (sw.F()) w.Write(e.Pos.x);
                if (sw.F()) w.Write(e.Pos.y);
                sw.EndRecord();
            }
            sw.End();

            sw.Begin(EmgConst.SegWrecks, v23 ? 35 : 31, _d.Wrecks.Length);
            for (int i = 0; i < _d.Wrecks.Length; i++)
            {
                EmgWreck k = _d.Wrecks[i];
                if (sw.F()) w.Write(k.Pos.x);
                if (sw.F()) w.Write(k.Pos.y);
                if (sw.F()) w.Write(k.Born);
                if (sw.F()) w.Write(k.Until);
                if (sw.F()) w.Write(k.DwellSince);
                if (sw.F()) w.Write(k.Radius);
                if (sw.F()) w.Write(k.Hp);
                if (sw.F()) w.Write(k.MaxHp);
                if (sw.F()) w.Write(k.Mass);
                if (sw.F()) w.Write(k.Temp);
                if (sw.F()) w.Write(k.Charge);
                if (sw.F()) w.Write(k.Id);
                if (sw.F()) w.Write(k.Chain);
                if (sw.F()) w.Write(k.SrcExtKey);
                if (sw.F()) w.Write(k.Coat);
                if (sw.F()) w.Write(0u); // EMGR-FIELD-01：原残骸物质掩码（无读者已删），字段位保留占位，旧档按位读不错位
                if (sw.F()) w.Write(k.Profile);
                if (sw.F()) w.Write(k.SrcKind);
                if (sw.F()) w.Write(k.DwellMatter);
                if (sw.F()) w.Write(k.NoSalvage);
                if (sw.F()) w.Write(k.Vel.x); // EMG1-ENT-01：尾部追加 6 个（滑行速度 / 减速度 / 已滑行距离 / 推动者 / 原因），短段读到取 0 = 静止
                if (sw.F()) w.Write(k.Vel.y);
                if (sw.F()) w.Write(k.Decel);
                if (sw.F()) w.Write(k.PushDist);
                if (sw.F()) w.Write(k.PushBy);
                if (sw.F()) w.Write(k.PushCause);
                if (sw.F()) w.Write(k.Killer); // EMG1-CHAIN-01：尾部追加击毁者，短段读到取 0 = 不明
                if (sw.F()) w.Write(k.Owners.Lo.x); // EMG4-CODEX-01（DEBT-EMG1CHAIN01-02）：尾部追加 4 个持久归属，短段读到取 0
                if (sw.F()) w.Write(k.Owners.Lo.y);
                if (sw.F()) w.Write(k.Owners.Lo.z);
                if (sw.F()) w.Write(k.Owners.Lo.w);
                if (v23)
                {
                    if (sw.F()) w.Write(k.Owners.Hi.x); // FG11-ATTR-01：归属第 5～8 格（尾部追加，短段读到取 0）
                    if (sw.F()) w.Write(k.Owners.Hi.y);
                    if (sw.F()) w.Write(k.Owners.Hi.z);
                    if (sw.F()) w.Write(k.Owners.Hi.w);
                }
                sw.EndRecord();
            }
            sw.End();

            WriteTriggerSegments(w, sw, v17, v23);

            sw.Begin(EmgConst.SegFlash, 1, _d.FlashMap.Length);
            for (int i = 0; i < _d.FlashMap.Length; i++)
            {
                if (sw.F()) w.Write(_d.FlashMap[i]);
                sw.EndRecord();
            }
            sw.End();

            WriteChainSegments(w, sw);
            if (v17)
            {
                WriteMatterSegments(w, sw, v23);
            }
            if (v18)
            {
                WriteStage3Segments(w, sw);
            }
            if (v20)
            {
                WriteHijackSegment(w, sw);
            }
            if (oc)
            {
                WriteOverclockSegment(w, sw);
            }
            if (marshElec)
            {
                WriteMarshElecSegment(w, sw);
            }
            if (structPend)
            {
                WriteStructPendingSegment(w, sw);
            }
            if (worms)
            {
                WriteWormSegment(w, sw);
            }
            if (fleetSegs > 0)
            {
                WriteFleetSegments(w, sw, format); // FG13-FAC-01；FG13-END-05：格式 26 起段 40 每条 12 格
            }
            if (attrSegs > 0)
            {
                WriteAttrSegments(w, sw, attrUnitRows, attrChainRows);
            }
            if (pits)
            {
                WritePitSegments(w, sw);
            }
            if (half && _legacyClueHalfForTests)
            {
                WriteClueHalfLegacy(w, sw);
            }
            else if (half)
            {
                // EMGR-FUSE-01：只写非空格、4 字段（旧布局下标让较早提交读到也落在同一配方；按行内格号原样写回，读档后探测位置与哈希逐字一致）
                int n = 0;
                for (int i = 0; i < _d.EmgClueHalf.Length; i++)
                {
                    if (_d.EmgClueHalf[i].x != 0)
                    {
                        n++;
                    }
                }
                sw.Begin(EmgConst.SegClueHalf, 4, n);
                for (int i = 0; i < _d.EmgClueHalf.Length; i++)
                {
                    if (_d.EmgClueHalf[i].x == 0)
                    {
                        continue;
                    }
                    int slot = i % EmgConst.ClueHalfRing;
                    if (sw.F()) w.Write(i / EmgConst.ClueHalfRing * EmgConst.ClueHalfLegacyRing + slot % EmgConst.ClueHalfLegacyRing);
                    if (sw.F()) w.Write(_d.EmgClueHalf[i].x);
                    if (sw.F()) w.Write(_d.EmgClueHalf[i].y);
                    if (sw.F()) w.Write(slot);
                    sw.EndRecord();
                }
                sw.End();
            }
            if (tallyRows > 0)
            {
                // EMGR-TALLY-01：段 33 只写非零行，格位由链号决定（读档按链号原样落回同一格）
                sw.Begin(EmgConst.SegChainTally, 4, tallyRows);
                for (int i = 0; i < _d.EmgChainTally.Length; i++)
                {
                    Unity.Mathematics.int4 t = _d.EmgChainTally[i];
                    if (t.x == 0)
                    {
                        continue;
                    }
                    if (sw.F()) w.Write(t.x);
                    if (sw.F()) w.Write(t.y);
                    if (sw.F()) w.Write(t.z);
                    if (sw.F()) w.Write(t.w);
                    sw.EndRecord();
                }
                if (tallyOver)
                {
                    var keys = _d.EmgTallyOver.GetKeyArray(Unity.Collections.Allocator.Temp);
                    keys.Sort(); // 按链号升序写（哈希表遍历顺序不稳定，快照逐字确定）
                    for (int i = 0; i < keys.Length; i++)
                    {
                        Unity.Mathematics.int4 t = _d.EmgTallyOver[keys[i]];
                        if (sw.F()) w.Write(t.x);
                        if (sw.F()) w.Write(t.y);
                        if (sw.F()) w.Write(t.z);
                        if (sw.F()) w.Write(t.w);
                        sw.EndRecord();
                    }
                    keys.Dispose();
                    if (_d.EmgTallyDropMax[0] > 0)
                    {
                        if (sw.F()) w.Write(-_d.EmgTallyDropMax[0]);
                        if (sw.F()) w.Write(0);
                        if (sw.F()) w.Write(0);
                        if (sw.F()) w.Write(0);
                        sw.EndRecord();
                    }
                }
                sw.End();
            }

            if (extraBytes > 0)
            {
                sw.Begin(UnknownSegmentTagForTests, 1, 1);
                if (sw.F()) w.Write(0x5A5A5A5A);
                sw.EndRecord();
                sw.End();
            }
        }

        /// <summary>EMG1-TRIG-01：待生成表（段 11）、区域宿主字段（段 12，按区域表逐条）、回波宿主字段（段 13，按回波表逐条）。</summary>
        private void WriteTriggerSegments(BinaryWriter w, EmgSegmentWriter sw, bool v17, bool v23)
        {
            // FG11-ATTR-01：v23 = 顺延斑块的归属第 5～8 格（格式 23 起尾部追加）
            sw.Begin(EmgConst.SegPending, (v17 ? 31 : 25) + (v23 ? 4 : 0), _d.EmgPending.Length); // EMG2-MAT-01（格式 17）：+ 记号高 8 位；EMG2-DISC-01：+ 顺延斑块的规则键与归属（只追加）
            for (int i = 0; i < _d.EmgPending.Length; i++)
            {
                EmgSpawn s = _d.EmgPending[i];
                if (sw.F()) w.Write(s.At);
                if (sw.F()) w.Write(s.Pos.x);
                if (sw.F()) w.Write(s.Pos.y);
                if (sw.F()) w.Write(s.Dir.x);
                if (sw.F()) w.Write(s.Dir.y);
                if (sw.F()) w.Write(s.Damage);
                if (sw.F()) w.Write(s.ZoneRadius);
                if (sw.F()) w.Write(s.ZoneLife);
                if (sw.F()) w.Write(s.Prog);
                if (sw.F()) w.Write(s.Chain);
                if (sw.F()) w.Write(s.Owner);
                if (sw.F()) w.Write(s.Weapon);
                if (sw.F()) w.Write(s.Other);
                if (sw.F()) w.Write(s.Ent);
                if (sw.F()) w.Write(s.Seq);
                if (sw.F()) w.Write(s.Node);
                if (sw.F()) w.Write(s.Depth);
                if (sw.F()) w.Write(s.Count);
                if (sw.F()) w.Write(s.Kind);
                if (sw.F()) w.Write(s.Faction);
                if (sw.F()) w.Write((byte)s.Flags);
                if (sw.F()) w.Write((byte)s.EntKind);
                if (sw.F()) w.Write(s.Armed);
                if (sw.F()) w.Write(s.SubForm);
                if (sw.F()) w.Write((short)(s.Gen | (s.Done << 4)));
                if (v17)
                {
                    if (sw.F()) w.Write((byte)((ushort)s.Flags >> 8));
                    if (sw.F()) w.Write(s.RuleKey);
                    if (sw.F()) w.Write(s.Owners.Lo.x);
                    if (sw.F()) w.Write(s.Owners.Lo.y);
                    if (sw.F()) w.Write(s.Owners.Lo.z);
                    if (sw.F()) w.Write(s.Owners.Lo.w);
                }
                if (v23)
                {
                    if (sw.F()) w.Write(s.Owners.Hi.x);
                    if (sw.F()) w.Write(s.Owners.Hi.y);
                    if (sw.F()) w.Write(s.Owners.Hi.z);
                    if (sw.F()) w.Write(s.Owners.Hi.w);
                }
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegZones, 9, _d.Zones.Length);
            for (int i = 0; i < _d.Zones.Length; i++)
            {
                CombatZone z = _d.Zones[i];
                if (sw.F()) w.Write(z.EmgProgRef);
                if (sw.F()) w.Write(z.EmgId);
                if (sw.F()) w.Write(z.EmgChain);
                if (sw.F()) w.Write(z.EmgTrigUsed);
                if (sw.F()) w.Write(z.EmgNode);
                if (sw.F()) w.Write(z.EmgDepth);
                if (sw.F()) w.Write(z.EmgGen);
                if (sw.F()) w.Write(z.EmgSub);
                if (sw.F()) w.Write(z.EmgWeapon);
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegEchoes, 4, _d.Echoes.Length);
            for (int i = 0; i < _d.Echoes.Length; i++)
            {
                CombatEcho e = _d.Echoes[i];
                if (sw.F()) w.Write(e.EmgProgRef);
                if (sw.F()) w.Write(e.EmgChain);
                if (sw.F()) w.Write(e.EmgNode);
                if (sw.F()) w.Write(e.EmgDepth);
                sw.EndRecord();
            }
            sw.End();
        }

        private const int ProgramFields = 7; // EMG3-FUSE-01：+ ClueMask
        private const int NodeFields = 10;
        private const int InstrFields = 11;
        private const int WeaponFields = 2;

        private static bool Put(EmgSegmentWriter sw) => sw == null || sw.F();

        private static void WriteProgramRec(BinaryWriter w, in EmgProgram p, EmgSegmentWriter sw)
        {
            if (Put(sw)) w.Write(p.FirstNode);
            if (Put(sw)) w.Write(p.NodeCount);
            if (Put(sw)) w.Write(p.InstrTotal);
            if (Put(sw)) w.Write((ushort)p.Flags);
            if (Put(sw)) w.Write(p.ListenMask);
            if (Put(sw)) w.Write(p.HeatPerShot);
            if (Put(sw)) w.Write(p.ClueMask);
        }

        private static void WriteNodeRec(BinaryWriter w, in EmgNode n, EmgSegmentWriter sw)
        {
            if (Put(sw)) w.Write(n.Parent);
            if (Put(sw)) w.Write(n.Gen);
            if (Put(sw)) w.Write((byte)n.TrigEvent);
            if (Put(sw)) w.Write(n.TrigCount);
            if (Put(sw)) w.Write(n.TrigParam);
            if (Put(sw)) w.Write(n.FirstInstr);
            if (Put(sw)) w.Write(n.SubForm);
            if (Put(sw)) w.Write(n.InstrCount);
            if (Put(sw)) w.Write(n.InheritMask);
            if (Put(sw)) w.Write(n.MetaMask);
        }

        private static void WriteInstrRec(BinaryWriter w, in EmgInstr x, EmgSegmentWriter sw)
        {
            if (Put(sw)) w.Write(x.Port);
            if (Put(sw)) w.Write(x.Role);
            if (Put(sw)) w.Write(x.AnchorKind);
            if (Put(sw)) w.Write(x.Verb);
            if (Put(sw)) w.Write(x.Ordinal);
            if (Put(sw)) w.Write((ushort)x.Flags);
            if (Put(sw)) w.Write(x.Amount);
            if (Put(sw)) w.Write(x.Param2);
            if (Put(sw)) w.Write(x.A);
            if (Put(sw)) w.Write(x.B);
            if (Put(sw)) w.Write(x.C);
        }

        /// <summary>武器的涌现字段（快照段与 <see cref="WeaponKey"/> 共用同一份字段清单，新增字段两边同时生效，去重不会把不同程序的武器并成一行）。</summary>
        private static void WriteWeaponEmg(BinaryWriter w, in CombatWeapon x, EmgSegmentWriter sw)
        {
            if (Put(sw)) w.Write(x.Program);
            if (Put(sw)) w.Write(x.SpawnFlight);
        }

        /// <summary>读档中转：Emg 段在读法表（无人机）之前，无人机 Id 等读法表读完再落。</summary>
        private sealed class EmgLoadBuffer
        {
            public int[] DroneIds;
            /// <summary>EMG1-FLASH-01：无人机刷写字段（Active / Strip / Pause）、武器表头、变体表。</summary>
            public byte[] DroneFlash;
            /// <summary>EMG3-CHS-01：无人机电荷（格式 18 段 8 尾部）。</summary>
            public float[] DroneCharge;
            public uint[] DroneMask;
            public Unity.Mathematics.int4[] FlashHead;
            public int[] FlashMap;
            /// <summary>EMG1-TRIG-01：区域 / 回波的宿主字段（读法表在 Emg 段之后读，FinishEmgLoad 再落）。</summary>
            public CombatZone[] ZoneHosts;
            public CombatEcho[] EchoHosts;
            public bool HadSeq;
            /// <summary>EMGR-TALLY-01：标量段带第 28 字段 TallyFloor（没有 = 本卡之前的旧档）。</summary>
            public bool HadTallyFloor;
        }

        private static CombatLoadResult ParseEmg(BinaryReader r, ref CombatData staging, int bodyLen, out EmgLoadBuffer buf)
        {
            buf = new EmgLoadBuffer();
            int nseg = r.ReadInt32();
            if (nseg < 0 || nseg > EmgConst.MaxSegments)
            {
                return CombatLoadResult.InvalidValue;
            }
            var seen = new HashSet<int>();
            var sr = new EmgSegmentReader(r);
            for (int k = 0; k < nseg; k++)
            {
                CombatLoadResult hr = sr.Next(bodyLen);
                if (hr != CombatLoadResult.Ok)
                {
                    return hr;
                }
                if (!seen.Add(sr.Tag))
                {
                    return CombatLoadResult.InvalidValue; // 同一段出现两次
                }
                CombatLoadResult res = ParseSegment(r, sr, ref staging, buf);
                if (res != CombatLoadResult.Ok)
                {
                    return res;
                }
                sr.Skip(); // 读完已知字段后跳到段尾（长段的未知尾部 / 不认识的段整段跳过）
            }
            return CombatLoadResult.Ok;
        }

        private static CombatLoadResult ParseSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging, EmgLoadBuffer buf)
        {
            int n = sr.Count;
            switch (sr.Tag)
            {
                case EmgConst.SegScalars:
                {
                    if (n != 1)
                    {
                        return n == 0 ? CombatLoadResult.Ok : CombatLoadResult.InvalidValue;
                    }
                    sr.Record(0);
                    EmgScalars es = EmgScalars.Initial;
                    if (sr.F()) es.NextProjId = r.ReadInt32();
                    if (sr.F()) es.NextDroneId = r.ReadInt32();
                    if (sr.F()) es.NextWreckId = r.ReadInt32();
                    if (sr.F()) es.NextPatchId = r.ReadInt32();
                    if (sr.F()) es.NextFieldId = r.ReadInt32();
                    if (sr.F()) es.NextChain = r.ReadInt32();
                    buf.HadSeq = sr.F();
                    if (buf.HadSeq) es.EmgSeq = r.ReadInt32();
                    if (sr.F()) es.NextZoneId = r.ReadInt32();
                    if (sr.F()) es.WrecksBorn = r.ReadInt32();
                    if (sr.F()) es.WrecksAged = r.ReadInt32();
                    if (sr.F()) es.WrecksCapped = r.ReadInt32();
                    if (sr.F()) es.WrecksDestroyed = r.ReadInt32();
                    ReadPatchCounts(r, sr, ref es); // EMG2-MAT-01：格式 17 标量段尾部的斑块计数（短段 / 格式 16 取 0）
                    buf.HadTallyFloor = sr.F();
                    if (buf.HadTallyFloor) es.TallyFloor = r.ReadInt32(); // EMGR-TALLY-01：读不到 = 旧档，FinishEmgLoad 取 NextChain
                    if (sr.F()) es.MatterFlushPending = r.ReadByte(); // EMGR-E2E-01：读不到 = 旧档，取 0
                    if (!sr.RecordOk || es.NextProjId < 1 || es.NextDroneId < 1 || es.NextWreckId < 1 || es.NextPatchId < 1 || es.NextFieldId < 1 || es.NextChain < 1
                        || es.NextZoneId < 1 || es.WrecksBorn < 0 || es.WrecksAged < 0 || es.WrecksCapped < 0 || es.WrecksDestroyed < 0 || es.TallyFloor < 0)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    es.BusHead = 0;
                    staging.EmgS[0] = es;
                    return CombatLoadResult.Ok;
                }
                case EmgConst.SegPrograms:
                    if (n > EmgConst.MaxPrograms)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var p = new EmgProgram();
                        if (sr.F()) p.FirstNode = r.ReadInt32();
                        if (sr.F()) p.NodeCount = r.ReadByte();
                        if (sr.F()) p.InstrTotal = r.ReadByte();
                        if (sr.F()) p.Flags = (EmgProgramFlags)r.ReadUInt16();
                        if (sr.F()) p.ListenMask = r.ReadUInt32();
                        if (sr.F()) p.HeatPerShot = r.ReadSingle();
                        if (sr.F()) p.ClueMask = r.ReadUInt32(); // EMG3-FUSE-01（格式 19）：旧段没有这一列 = 0
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EmgPrograms.Add(p);
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegNodes:
                    if (n > EmgConst.MaxPrograms * EmgConst.MaxNodes)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var nd = new EmgNode { Parent = -1 };
                        if (sr.F()) nd.Parent = r.ReadSByte();
                        if (sr.F()) nd.Gen = r.ReadByte();
                        if (sr.F()) nd.TrigEvent = (EmgEventKind)r.ReadByte();
                        if (sr.F()) nd.TrigCount = r.ReadByte();
                        if (sr.F()) nd.TrigParam = r.ReadSingle();
                        if (sr.F()) nd.FirstInstr = r.ReadInt32();
                        if (sr.F()) nd.SubForm = r.ReadByte();
                        if (sr.F()) nd.InstrCount = r.ReadByte();
                        if (sr.F()) nd.InheritMask = r.ReadByte();
                        if (sr.F()) nd.MetaMask = r.ReadByte();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EmgNodes.Add(nd);
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegInstrs:
                    if (n > EmgConst.MaxPrograms * EmgConst.MaxInstr)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var x = new EmgInstr();
                        if (sr.F()) x.Port = r.ReadUInt16();
                        if (sr.F()) x.Role = r.ReadByte();
                        if (sr.F()) x.AnchorKind = r.ReadByte();
                        if (sr.F()) x.Verb = r.ReadByte();
                        if (sr.F()) x.Ordinal = r.ReadByte();
                        if (sr.F()) x.Flags = (EmgInstrFlags)r.ReadUInt16();
                        if (sr.F()) x.Amount = r.ReadSingle();
                        if (sr.F()) x.Param2 = r.ReadSingle();
                        if (sr.F()) x.A = r.ReadSingle();
                        if (sr.F()) x.B = r.ReadSingle();
                        if (sr.F()) x.C = r.ReadSingle();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EmgInstrs.Add(x);
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegWeapons:
                    if (n != staging.Weapons.Length)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        CombatWeapon cw = staging.Weapons[i];
                        int prog = cw.Program;
                        if (sr.F()) prog = r.ReadInt32();
                        if (sr.F()) cw.SpawnFlight = r.ReadByte();
                        var fh = new Unity.Mathematics.int4(-1, 0, 0, 0);
                        if (sr.F()) fh.x = r.ReadInt32();
                        if (sr.F()) fh.y = r.ReadByte();
                        if (sr.F()) fh.z = r.ReadByte();
                        if (sr.F()) cw.FieldPort = r.ReadUInt16(); // EMG2-FLD-01
                        if (sr.F()) cw.FieldRadius = r.ReadSingle();
                        if (sr.F()) cw.ClawSalvage = r.ReadByte(); // EMG2-RECL-01
                        if (sr.F()) cw.DrawHeat = r.ReadSingle(); // EMG3-CHS-02
                        if (sr.F()) cw.MarkRadius = r.ReadSingle(); // 群体标记半径
                        if (!(cw.FieldRadius >= 0f) || (cw.FieldPort != 0 && !EmgFieldConst.IsFieldPort(cw.FieldPort)) || cw.ClawSalvage > 1
                            || !(cw.DrawHeat >= 0f) || float.IsInfinity(cw.DrawHeat)
                            || !(cw.MarkRadius >= 0f) || float.IsInfinity(cw.MarkRadius))
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        buf.FlashHead ??= new Unity.Mathematics.int4[n];
                        buf.FlashHead[i] = fh; // 范围在 FinishEmgLoad 按变体表核（段 14 可能在后面）
                        if (!sr.RecordOk || prog < -1) // 先判再赋：Program 的 setter 会把任何负数折成“没有程序”，坏值得在这里拒绝
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        cw.Program = prog;
                        staging.Weapons[i] = cw; // 程序下标是否在表内、SpawnFlight 是否 0 / 1 在 FinishEmgLoad 用 WeaponEmgValid 判（程序表此时可能还没读）
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegUnits:
                    if (n != staging.Count)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        short prof = -1;
                        EmgUnitState u = default;
                        if (sr.F()) prof = r.ReadInt16();
                        if (sr.F()) u.PrevMatterMask = r.ReadUInt32();
                        if (sr.F()) u.LastHitBy = r.ReadInt32();
                        if (sr.F()) u.LastHitChain = r.ReadInt32();
                        if (sr.F()) u.HeatLatch = r.ReadByte();
                        if (sr.F()) u.Mass = r.ReadSingle();
                        if (sr.F()) u.DeathFlags = r.ReadByte();
                        if (sr.F()) u.EraMiss = r.ReadUInt16();
                        if (sr.F()) u.EraRefillT = r.ReadSingle();
                        ReadUnitStage2(r, sr, ref u); // EMG2-MAT-01：格式 17 单位段尾部（短段 / 格式 16 取 0）
                        if (sr.F()) u.Trait = r.ReadByte(); // EMG3-CHS-01：格式 18 尾部（短段 / ≤ 17 版取 0）
                        byte selfDefense = 0;
                        if (sr.F()) selfDefense = r.ReadByte(); // EMGR-CMD-01：版本 20 内追加（短段取 0）
                        if (!sr.RecordOk || !UnitEmgValid(prof, u) || (selfDefense & ~(CombatSiegeConst.SelfDefenseOn | CombatSiegeConst.SelfDefenseEngaged | CombatSiegeConst.SelfDefenseWarned)) != 0)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EProfile[i] = prof;
                        staging.EmgUnit[i] = u;
                        CombatSiegeUnit ssu = staging.Siege[i];
                        ssu.SelfDefense = selfDefense;
                        staging.Siege[i] = ssu;
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegProjectiles:
                    if (n != staging.Projectiles.Length)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        CombatProjectile p = staging.Projectiles[i];
                        if (sr.F()) p.Id = r.ReadInt32();
                        if (sr.F()) p.Prog = r.ReadInt32();
                        if (sr.F()) p.Chain = r.ReadInt32();
                        if (sr.F()) p.Coat = r.ReadUInt32();
                        if (sr.F()) p.PrevMatterMask = r.ReadUInt32();
                        if (sr.F()) p.TrigUsed = r.ReadUInt32();
                        if (sr.F()) p.HomingTarget = r.ReadInt32();
                        if (sr.F()) p.Mass = r.ReadSingle();
                        if (sr.F()) p.Age = r.ReadSingle();
                        if (sr.F()) p.Node = r.ReadByte();
                        if (sr.F()) p.Gen = r.ReadByte();
                        if (sr.F()) p.PierceLeft = r.ReadByte();
                        if (sr.F()) p.BounceLeft = r.ReadByte();
                        if (sr.F()) p.Depth = r.ReadByte();
                        if (sr.F()) p.Flags = (EmgProjFlags)r.ReadByte();
                        if (sr.F()) p.IgnoreUnit = r.ReadInt32();
                        if (sr.F()) p.ModQ = r.ReadUInt16();
                        if (sr.F()) p.Mods = (EmgProjMods)r.ReadByte();
                        if (sr.F()) p.BounceObs = r.ReadByte();
                        if (sr.F()) p.Intercepts = r.ReadByte();
                        if (sr.F()) p.Flags |= (EmgProjFlags)(r.ReadByte() << 8); // EMG2-MAT-01：记号高 8 位（≤16 版快照没有，取 0）
                        if (sr.F()) p.LockQ = r.ReadUInt16(); // EMG2-FLD-01
                        if (sr.F()) p.FieldOnce = r.ReadByte();
                        if (sr.F()) p.TrailLeft = r.ReadByte();
                        if (sr.F()) p.SlowQ = r.ReadUInt16();
                        if (!sr.RecordOk || p.IgnoreUnit < 0 || ((p.Mods & EmgProjMods.Orbit) == 0 && p.SteerLeft > 360f))
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.Projectiles[i] = p;
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegDrones:
                    if (n > 1 << 20)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    buf.DroneIds = new int[n];
                    buf.DroneFlash = new byte[n * 3];
                    buf.DroneCharge = new float[n];
                    buf.DroneMask = new uint[n];
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        if (sr.F()) buf.DroneIds[i] = r.ReadInt32();
                        buf.DroneFlash[i * 3] = sr.F() ? r.ReadByte() : (byte)255;
                        if (sr.F()) buf.DroneFlash[i * 3 + 1] = r.ReadByte();
                        if (sr.F()) buf.DroneFlash[i * 3 + 2] = r.ReadByte();
                        if (sr.F()) buf.DroneCharge[i] = r.ReadSingle(); // EMG3-CHS-01：格式 18 尾部（短段取 0）
                        if (sr.F()) buf.DroneMask[i] = r.ReadUInt32(); // EMGR-FIELD-01：版本 20 内尾部（短段取 0）
                        if (!sr.RecordOk || !(buf.DroneCharge[i] >= 0f) || float.IsInfinity(buf.DroneCharge[i]) || (buf.DroneMask[i] & ~(EmgFieldConst.MatterBits | EmgFieldConst.FieldBits)) != 0u)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegBus:
                    if (n > EmgConst.BusCapacity)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var e = new EmgEvent { Prog = -1 };
                        if (sr.F()) e.Kind = (EmgEventKind)r.ReadByte();
                        if (sr.F()) e.Depth = r.ReadByte();
                        if (sr.F()) e.EntKind = (EmgEntKind)r.ReadByte();
                        if (sr.F()) e.OtherKind = (EmgEntKind)r.ReadByte();
                        if (sr.F()) e.Code = r.ReadUInt16();
                        if (sr.F()) e.Code2 = r.ReadUInt16();
                        if (sr.F()) e.Ent = r.ReadInt32();
                        if (sr.F()) e.Other = r.ReadInt32();
                        if (sr.F()) e.Prog = r.ReadInt32();
                        if (sr.F()) e.Chain = r.ReadInt32();
                        if (sr.F()) e.Seq = r.ReadInt32();
                        if (sr.F()) e.Node = r.ReadByte();
                        if (sr.F()) e.Value = r.ReadSingle();
                        if (sr.F()) e.Value2 = r.ReadSingle();
                        if (sr.F()) e.Pos.x = r.ReadDouble();
                        if (sr.F()) e.Pos.y = r.ReadDouble();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EmgBus.Add(e);
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegWrecks:
                    if (n > EmgConst.DefaultWreckCapacity)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var k = new EmgWreck(); // 结构默认 Profile 即 −1（种类默认）
                        if (sr.F()) k.Pos.x = r.ReadDouble();
                        if (sr.F()) k.Pos.y = r.ReadDouble();
                        if (sr.F()) k.Born = r.ReadDouble();
                        if (sr.F()) k.Until = r.ReadDouble();
                        if (sr.F()) k.DwellSince = r.ReadDouble();
                        if (sr.F()) k.Radius = r.ReadSingle();
                        if (sr.F()) k.Hp = r.ReadSingle();
                        if (sr.F()) k.MaxHp = r.ReadSingle();
                        if (sr.F()) k.Mass = r.ReadSingle();
                        if (sr.F()) k.Temp = r.ReadSingle();
                        if (sr.F()) k.Charge = r.ReadSingle();
                        if (sr.F()) k.Id = r.ReadInt32();
                        if (sr.F()) k.Chain = r.ReadInt32();
                        if (sr.F()) k.SrcExtKey = r.ReadInt32();
                        if (sr.F()) k.Coat = r.ReadUInt32();
                        if (sr.F()) r.ReadUInt32(); // EMGR-FIELD-01：原残骸物质掩码占位，读过即丢（残骸不发进出事件）
                        if (sr.F()) k.Profile = r.ReadInt16();
                        if (sr.F()) k.SrcKind = r.ReadByte();
                        if (sr.F()) k.DwellMatter = r.ReadByte();
                        if (sr.F()) k.NoSalvage = r.ReadByte();
                        float vx = 0f, vy = 0f;
                        if (sr.F()) vx = r.ReadSingle();
                        if (sr.F()) vy = r.ReadSingle();
                        k.Vel = new Unity.Mathematics.float2(vx, vy);
                        if (sr.F()) k.Decel = r.ReadSingle();
                        if (sr.F()) k.PushDist = r.ReadSingle();
                        if (sr.F()) k.PushBy = r.ReadInt32();
                        if (sr.F()) k.PushCause = r.ReadUInt16();
                        if (sr.F()) k.Killer = r.ReadInt32();
                        if (sr.F()) k.Owners.Lo.x = r.ReadInt32();
                        if (sr.F()) k.Owners.Lo.y = r.ReadInt32();
                        if (sr.F()) k.Owners.Lo.z = r.ReadInt32();
                        if (sr.F()) k.Owners.Lo.w = r.ReadInt32();
                        if (sr.F()) k.Owners.Hi.x = r.ReadInt32(); // FG11-ATTR-01（格式 23 起）
                        if (sr.F()) k.Owners.Hi.y = r.ReadInt32();
                        if (sr.F()) k.Owners.Hi.z = r.ReadInt32();
                        if (sr.F()) k.Owners.Hi.w = r.ReadInt32();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.Wrecks.Add(k);
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegPending:
                    return ParsePending(r, sr, ref staging);
                case EmgConst.SegRuleCounts:
                    return ParseRuleCounts(r, sr, ref staging);
                case EmgConst.SegPortCounts:
                    return ParsePortCounts(r, sr, ref staging);
                case EmgConst.SegFlash:
                    if (n > 1 << 20)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    buf.FlashMap = new int[n];
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        buf.FlashMap[i] = sr.F() ? r.ReadInt32() : -1;
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegZones:
                    if (n > 1 << 20)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    buf.ZoneHosts = new CombatZone[n];
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var z = new CombatZone();
                        if (sr.F()) z.EmgProgRef = r.ReadInt32();
                        if (sr.F()) z.EmgId = r.ReadInt32();
                        if (sr.F()) z.EmgChain = r.ReadInt32();
                        if (sr.F()) z.EmgTrigUsed = r.ReadUInt32();
                        if (sr.F()) z.EmgNode = r.ReadByte();
                        if (sr.F()) z.EmgDepth = r.ReadByte();
                        if (sr.F()) z.EmgGen = r.ReadByte();
                        if (sr.F()) z.EmgSub = r.ReadByte();
                        if (sr.F()) z.EmgWeapon = r.ReadInt32();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        buf.ZoneHosts[i] = z;
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegEchoes:
                    if (n > 1 << 20)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    buf.EchoHosts = new CombatEcho[n];
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        var e = new CombatEcho();
                        if (sr.F()) e.EmgProgRef = r.ReadInt32();
                        if (sr.F()) e.EmgChain = r.ReadInt32();
                        if (sr.F()) e.EmgNode = r.ReadByte();
                        if (sr.F()) e.EmgDepth = r.ReadByte();
                        if (!sr.RecordOk)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        buf.EchoHosts[i] = e;
                    }
                    return CombatLoadResult.Ok;
                case EmgConst.SegPatches:
                case EmgConst.SegFields:
                case EmgConst.SegProfileKeys:
                case EmgConst.SegWires:
                case EmgConst.SegCoatFx:
                    return ParseMatterSegment(r, sr, ref staging);
                case EmgConst.SegTraits:
                case EmgConst.SegMeta:
                case EmgConst.SegTempo:
                case EmgConst.SegRelay:
                case EmgConst.SegClue:
                    return ParseStage3Segment(r, sr, ref staging);
                case EmgConst.SegHijack:
                    return ParseHijackSegment(r, sr, ref staging);
                case EmgConst.SegOverclock:
                    return ParseOverclockSegment(r, sr, ref staging);
                case EmgConst.SegMarshElec:
                    return ParseMarshElecSegment(r, sr, ref staging);
                case EmgConst.SegWorm:
                    return ParseWormSegment(r, sr, ref staging); // FG12-EVT-02
                case EmgConst.SegFleet:
                    return ParseFleetSegment(r, sr, ref staging); // FG13-FAC-01
                case EmgConst.SegFleetStrike:
                    return ParseFleetStrikeSegment(r, sr, ref staging);
                case EmgConst.SegFleetMark:
                    return ParseFleetMarkSegment(r, sr, ref staging);
                case EmgConst.SegUnitSrc:
                case EmgConst.SegCoatAttr:
                case EmgConst.SegChainOwn:
                    return ParseAttrSegment(r, sr, ref staging); // FG11-ATTR-01
                case EmgConst.SegStructPending:
                    return ParseStructPendingSegment(r, sr, ref staging); // FG15-SYS-01（P19）
                case EmgConst.SegPit:
                case EmgConst.SegPitAcc:
                case EmgConst.SegPitStats:
                case EmgConst.SegScorchAcc: // EMG4-TER-02
                    return ParsePitSegment(r, sr, ref staging);
                case EmgConst.SegChainTally: // EMGR-TALLY-01：按链号落回同一格；同一格两行 / 坏值整份拒绝
                {
                    if (n > EmgConst.ChainTally + EmgConst.ChainTallyOverflow + 1)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < n; i++)
                    {
                        sr.Record(i);
                        Unity.Mathematics.int4 t = default;
                        if (sr.F()) t.x = r.ReadInt32();
                        if (sr.F()) t.y = r.ReadInt32();
                        if (sr.F()) t.z = r.ReadInt32();
                        if (sr.F()) t.w = r.ReadInt32();
                        if (sr.RecordOk && t.x < 0 && t.x != int.MinValue && t.y == 0 && t.z == 0 && t.w == 0 && staging.EmgTallyDropMax[0] == 0)
                        {
                            staging.EmgTallyDropMax[0] = -t.x; // FG15-SYS-02（格式 27）：溢出表丢弃下限
                            continue;
                        }
                        int at = t.x & (EmgConst.ChainTally - 1);
                        if (!sr.RecordOk || t.x <= 0 || t.y < 0 || t.z < 0 || t.z > (EmgConst.TallyExtremeBit | 0xFF))
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        Unity.Mathematics.int4 cur = staging.EmgChainTally[at];
                        if (cur.x != 0)
                        {
                            // FG15-SYS-02（格式 27）：同一格的第二行 = 溢出表行——链号大的占格、小的进溢出表；同一链号两行、溢出表重复或超容量整份拒绝
                            Unity.Mathematics.int4 older = cur.x > t.x ? t : cur;
                            if (cur.x == t.x || staging.EmgTallyOver.ContainsKey(older.x) || staging.EmgTallyOver.Count() >= EmgConst.ChainTallyOverflow)
                            {
                                return CombatLoadResult.InvalidValue;
                            }
                            staging.EmgTallyOver[older.x] = older;
                            t = cur.x > t.x ? cur : t;
                        }
                        staging.EmgChainTally[at] = t;
                    }
                    return CombatLoadResult.Ok;
                }
                case EmgConst.SegClueHalf: // EMG4-FUSE-02
                {
                    // EMGR-FUSE-01：≤ 3 字段 = 旧 8 格全长布局（含空格，下标 = 配方 × 8 + 格）：按 下标 / 8 取配方号重新插入（不能按原下标写回，否则配方错位）；
                    // ≥ 4 字段 = 新布局（只有非空格）：按配方 + 行内格号原样写回，格号必须在这条链的探测窗口里、同一格不能写两次
                    bool legacy = sr.Fields < 4;
                    if (sr.Count > EmgConst.ClueSlots * (legacy ? EmgConst.ClueHalfLegacyRing : EmgConst.ClueHalfRing))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int i = 0; i < sr.Count; i++)
                    {
                        sr.Record(i);
                        int at = -1, chain = 0, side = 0, slot = -1;
                        if (sr.F()) at = r.ReadInt32();
                        if (sr.F()) chain = r.ReadInt32();
                        if (sr.F()) side = r.ReadInt32();
                        if (sr.F()) slot = r.ReadInt32();
                        int recipe = at / EmgConst.ClueHalfLegacyRing;
                        if (!sr.RecordOk || at < 0 || recipe >= EmgConst.ClueSlots || chain < 0 || side < 0 || side > 3)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        if (legacy)
                        {
                            if (chain > 0)
                            {
                                CombatLogic.EmgClueInsert(staging.EmgClueHalf, recipe, chain, side); // 旧行最多 8 条 < 窗口 16，不会挤掉
                            }
                            continue;
                        }
                        if (chain == 0 || slot < 0 || slot >= EmgConst.ClueHalfRing || slot % EmgConst.ClueHalfLegacyRing != at % EmgConst.ClueHalfLegacyRing
                            || ((slot - CombatLogic.EmgClueHome(chain)) & (EmgConst.ClueHalfRing - 1)) >= EmgConst.ClueHalfWindow
                            || staging.EmgClueHalf[recipe * EmgConst.ClueHalfRing + slot].x != 0)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                        staging.EmgClueHalf[recipe * EmgConst.ClueHalfRing + slot] = new Unity.Mathematics.int2(chain, side);
                    }
                    return CombatLoadResult.Ok;
                }
                default:
                    return CombatLoadResult.Ok; // 不认识的段（较晚提交新增的）：整段跳过
            }
        }

        // ── EMG4-TER-01：段 28 熔坑 / 29 累计点 / 30 计数（同版本 20 内追加的自描述段，DEBT-EMG4HIJ01-03）──
        private bool ClueHalfState()
        {
            for (int i = 0; i < _d.EmgClueHalf.Length; i++)
            {
                if (_d.EmgClueHalf[i].x != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private bool PitState()
        {
            if (_d.Pits.Length > 0 || _d.PitAcc.Length > 0 || _d.ScorchAcc.Length > 0)
            {
                return true;
            }
            for (int i = 0; i < _d.PitStats.Length; i++)
            {
                if (_d.PitStats[i] != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private void WritePitSegments(BinaryWriter w, EmgSegmentWriter sw)
        {
            sw.Begin(EmgConst.SegPit, EmgPitConst.PitFields, _d.Pits.Length);
            for (int i = 0; i < _d.Pits.Length; i++)
            {
                EmgPit p = _d.Pits[i];
                if (sw.F()) w.Write(p.Pos.x);
                if (sw.F()) w.Write(p.Pos.y);
                if (sw.F()) w.Write(p.Born);
                if (sw.F()) w.Write(p.Radius);
                if (sw.F()) w.Write(p.Id);
                if (sw.F()) w.Write(p.Source);
                if (sw.F()) w.Write(p.Chain);
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegPitAcc, EmgPitConst.AccFields, _d.PitAcc.Length);
            for (int i = 0; i < _d.PitAcc.Length; i++)
            {
                Unity.Mathematics.float4 a = _d.PitAcc[i];
                if (sw.F()) w.Write(a.x);
                if (sw.F()) w.Write(a.y);
                if (sw.F()) w.Write(a.z);
                if (sw.F()) w.Write(a.w);
                sw.EndRecord();
            }
            sw.End();
            sw.Begin(EmgConst.SegPitStats, EmgPitConst.StatLen, 1);
            for (int i = 0; i < EmgPitConst.StatLen; i++)
            {
                if (sw.F()) w.Write(_d.PitStats[i]);
            }
            sw.EndRecord();
            sw.End();
            if (_omitScorchSegForTests)
            {
                return;
            }
            sw.Begin(EmgConst.SegScorchAcc, EmgPitConst.AccFields, _d.ScorchAcc.Length); // EMG4-TER-02：焦土累计点
            for (int i = 0; i < _d.ScorchAcc.Length; i++)
            {
                Unity.Mathematics.float4 a = _d.ScorchAcc[i];
                if (sw.F()) w.Write(a.x);
                if (sw.F()) w.Write(a.y);
                if (sw.F()) w.Write(a.z);
                if (sw.F()) w.Write(a.w);
                sw.EndRecord();
            }
            sw.End();
        }

        private static CombatLoadResult ParsePitSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > 1024)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                if (sr.Tag == EmgConst.SegPit)
                {
                    var p = new EmgPit();
                    double x = 0, y = 0;
                    if (sr.F()) x = r.ReadDouble();
                    if (sr.F()) y = r.ReadDouble();
                    if (sr.F()) p.Born = r.ReadDouble();
                    if (sr.F()) p.Radius = r.ReadSingle();
                    if (sr.F()) p.Id = r.ReadInt32();
                    if (sr.F()) p.Source = r.ReadByte();
                    if (sr.F()) p.Chain = r.ReadInt32();
                    p.Pos = new Unity.Mathematics.double2(x, y);
                    if (!sr.RecordOk || p.Id <= 0 || !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(p.Pos)) || !double.IsFinite(p.Born) || !(p.Radius > 0f) || !float.IsFinite(p.Radius)
                        || p.Source < EmgPitConst.SourceMolten || p.Source > EmgPitConst.SourceAcid)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    staging.Pits.Add(p);
                }
                else if (sr.Tag == EmgConst.SegPitAcc)
                {
                    var a = new Unity.Mathematics.float4();
                    if (sr.F()) a.x = r.ReadSingle();
                    if (sr.F()) a.y = r.ReadSingle();
                    if (sr.F()) a.z = r.ReadSingle();
                    if (sr.F()) a.w = r.ReadSingle();
                    if (!sr.RecordOk || !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(a)) || a.z < 0f || a.w < 0f || staging.PitAcc.Length >= EmgPitConst.AccCapacity)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    staging.PitAcc.Add(a);
                }
                else if (sr.Tag == EmgConst.SegScorchAcc)
                {
                    var a = new Unity.Mathematics.float4();
                    if (sr.F()) a.x = r.ReadSingle();
                    if (sr.F()) a.y = r.ReadSingle();
                    if (sr.F()) a.z = r.ReadSingle();
                    if (sr.F()) a.w = r.ReadSingle();
                    if (!sr.RecordOk || !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(a)) || a.z < 0f || a.w < 0f || staging.ScorchAcc.Length >= EmgPitConst.AccCapacity)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    staging.ScorchAcc.Add(a);
                }
                else
                {
                    for (int k = 0; k < EmgPitConst.StatLen; k++)
                    {
                        if (sr.F()) staging.PitStats[k] = r.ReadInt32();
                    }
                    bool idsOk = true;
                    for (int k = 0; k < staging.Pits.Length; k++)
                    {
                        idsOk &= staging.Pits[k].Id <= staging.PitStats[EmgPitConst.StatNextId]; // 发号器不能落后于已有熔坑（否则读档后重号）
                    }
                    if (!sr.RecordOk || !idsOk)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
            }
            return CombatLoadResult.Ok;
        }

        // ── FG11-FAC-01：段 34 超频运行状态（按登记先后；每条 13 个字段）──
        private void WriteOverclockSegment(BinaryWriter w, EmgSegmentWriter sw)
        {
            sw.Begin(EmgConst.SegOverclock, CombatOverclockConst.Fields, _d.Overclocks.Length);
            for (int i = 0; i < _d.Overclocks.Length; i++)
            {
                CombatOverclock x = _d.Overclocks[i];
                if (sw.F()) w.Write(x.Unit);
                if (sw.F()) w.Write(x.State);
                if (sw.F()) w.Write(x.Mode);
                if (sw.F()) w.Write(x.Warned);
                if (sw.F()) w.Write(x.Heat);
                if (sw.F()) w.Write(x.Lean);
                if (sw.F()) w.Write(x.Until);
                if (sw.F()) w.Write(x.ModeAt);
                if (sw.F()) w.Write(x.Dir.x);
                if (sw.F()) w.Write(x.Dir.y);
                if (sw.F()) w.Write(x.At.x);
                if (sw.F()) w.Write(x.At.y);
                if (sw.F()) w.Write(x.Profile);
                sw.EndRecord();
            }
            sw.End();
        }

        private static CombatLoadResult ParseOverclockSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > 4096)
            {
                return CombatLoadResult.InvalidValue;
            }
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                var x = new CombatOverclock { Profile = -1 };
                if (sr.F()) x.Unit = r.ReadInt32();
                if (sr.F()) x.State = r.ReadByte();
                if (sr.F()) x.Mode = r.ReadByte();
                if (sr.F()) x.Warned = r.ReadByte();
                if (sr.F()) x.Heat = r.ReadSingle();
                if (sr.F()) x.Lean = r.ReadSingle();
                if (sr.F()) x.Until = r.ReadDouble();
                if (sr.F()) x.ModeAt = r.ReadDouble();
                if (sr.F()) x.Dir.x = r.ReadSingle();
                if (sr.F()) x.Dir.y = r.ReadSingle();
                if (sr.F()) x.At.x = r.ReadDouble();
                if (sr.F()) x.At.y = r.ReadDouble();
                if (sr.F()) x.Profile = r.ReadInt32();
                if (!sr.RecordOk || x.Unit <= 0 || !seen.Add(x.Unit) || x.State > CombatOverclockConst.StatePendingBurst || x.Mode > CombatOverclockConst.ModeShield || x.Warned > 1
                    || !(x.Heat >= 0f && x.Heat <= 1f) || !(x.Lean >= 0f) || float.IsInfinity(x.Lean) || double.IsNaN(x.Until) || double.IsInfinity(x.Until)
                    || double.IsNaN(x.ModeAt) || double.IsInfinity(x.ModeAt) || !Unity.Mathematics.math.isfinite(x.Dir.x) || !Unity.Mathematics.math.isfinite(x.Dir.y)
                    || double.IsNaN(x.At.x) || double.IsNaN(x.At.y) || double.IsInfinity(x.At.x) || double.IsInfinity(x.At.y)
                    || x.Profile < -1 || x.Profile >= staging.Profiles.Length || (x.State == CombatOverclockConst.StatePendingBurst && x.Profile < 0))
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Overclocks.Add(x);
            }
            return CombatLoadResult.Ok;
        }

        // ── FG11-REACT-01：段 35 酸沼上次电解时刻（每条 5 个字段：形状四元、时刻）──
        private void WriteMarshElecSegment(BinaryWriter w, EmgSegmentWriter sw)
        {
            sw.Begin(EmgConst.SegMarshElec, 5, _d.MarshElecShape.Length);
            for (int i = 0; i < _d.MarshElecShape.Length; i++)
            {
                Unity.Mathematics.float4 sh = _d.MarshElecShape[i];
                if (sw.F()) w.Write(sh.x);
                if (sw.F()) w.Write(sh.y);
                if (sw.F()) w.Write(sh.z);
                if (sw.F()) w.Write(sh.w);
                if (sw.F()) w.Write(_d.MarshElecAt[i]);
                sw.EndRecord();
            }
            sw.End();
        }

        private static CombatLoadResult ParseMarshElecSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > 256)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                var sh = new Unity.Mathematics.float4();
                double at = 0;
                if (sr.F()) sh.x = r.ReadSingle();
                if (sr.F()) sh.y = r.ReadSingle();
                if (sr.F()) sh.z = r.ReadSingle();
                if (sr.F()) sh.w = r.ReadSingle();
                if (sr.F()) at = r.ReadDouble();
                if (!sr.RecordOk || !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(sh)) || !(sh.w > 0f) || sh.z < 0f || sh.z > sh.w || double.IsNaN(at) || double.IsInfinity(at))
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.MarshElecShape.Add(sh);
                staging.MarshElecAt.Add(at);
            }
            return CombatLoadResult.Ok;
        }

        // ── FG15-SYS-01（DEBT-EMG2MAT02-06 / P19）：段 43 斑块蚀设施待发布条目 ──
        private void WriteStructPendingSegment(BinaryWriter w, EmgSegmentWriter sw)
        {
            // 先写已发布、还没被热更层取走的（没有消费者的地点会一直攒到上限），再写待发布的；第 9 个字段 = 1 已发布 / 0 待发布（两张表都进快照，读档后发布节奏与连续跑一致）
            int outN = _d.EmgStructOut.Length;
            sw.Begin(EmgConst.SegStructPending, 9, outN + _d.EmgStructPending.Length);
            for (int i = 0; i < outN + _d.EmgStructPending.Length; i++)
            {
                EmgStructHit h = i < outN ? _d.EmgStructOut[i] : _d.EmgStructPending[i - outN];
                if (sw.F()) w.Write(h.Pos.x);
                if (sw.F()) w.Write(h.Pos.y);
                if (sw.F()) w.Write(h.Radius);
                if (sw.F()) w.Write(h.Damage);
                if (sw.F()) w.Write(h.Key);
                if (sw.F()) w.Write(h.Matter);
                if (sw.F()) w.Write(h.Flags);
                if (sw.F()) w.Write(h.By);
                if (sw.F()) w.Write((byte)(i < outN ? 1 : 0));
                sw.EndRecord();
            }
            sw.End();
        }

        private static CombatLoadResult ParseStructPendingSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > EmgMatterConst.StructHitsPendingCap + EmgMatterConst.StructHitsOutCap)
            {
                return CombatLoadResult.InvalidValue;
            }
            staging.EmgStructPending.Clear();
            staging.EmgStructOut.Clear();
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                var h = new EmgStructHit();
                if (sr.F()) h.Pos.x = r.ReadDouble();
                if (sr.F()) h.Pos.y = r.ReadDouble();
                if (sr.F()) h.Radius = r.ReadSingle();
                if (sr.F()) h.Damage = r.ReadSingle();
                if (sr.F()) h.Key = r.ReadInt32();
                if (sr.F()) h.Matter = r.ReadByte();
                if (sr.F()) h.Flags = r.ReadByte();
                if (sr.F()) h.By = r.ReadInt32();
                byte published = 0;
                if (sr.F()) published = r.ReadByte();
                if (!sr.RecordOk || !Unity.Mathematics.math.all(Unity.Mathematics.math.isfinite(h.Pos)) || !float.IsFinite(h.Radius) || h.Radius < 0f || !float.IsFinite(h.Damage) || h.Damage < 0f)
                {
                    return CombatLoadResult.InvalidValue;
                }
                if (published != 0)
                {
                    staging.EmgStructOut.Add(h);
                }
                else
                {
                    staging.EmgStructPending.Add(h);
                }
            }
            return staging.EmgStructOut.Length <= EmgMatterConst.StructHitsOutCap && staging.EmgStructPending.Length <= EmgMatterConst.StructHitsPendingCap
                ? CombatLoadResult.Ok : CombatLoadResult.InvalidValue;
        }

        /// <summary>FG11-REACT-01：某块酸沼（形状）上次电解的时刻；没登记过返回 false（自检 / 悬停）。</summary>
        public bool TryGetMarshElecAt(Unity.Mathematics.float4 shape, out double at)
        {
            for (int i = 0; i < _d.MarshElecShape.Length; i++)
            {
                if (Unity.Mathematics.math.all(_d.MarshElecShape[i] == shape))
                {
                    at = _d.MarshElecAt[i];
                    return true;
                }
            }
            at = 0;
            return false;
        }

        public int MarshElecCount => _d.MarshElecShape.Length;

        /// <summary>FG11-FAC-01：超频记录条数（自检 / 悬停）。</summary>
        public int OverclockCount => _d.Overclocks.Length;

        /// <summary>FG11-FAC-01：某个单位的超频运行状态（悬停 / 自检 / 表现；没有记录 = false）。</summary>
        public bool TryGetOverclock(int unitId, out CombatOverclock state)
        {
            int k = CombatLogic.OcIndexOf(ref _d, unitId);
            state = k >= 0 ? _d.Overclocks[k] : default;
            return k >= 0;
        }

        /// <summary>FG11-FAC-01（高温辐射：热量上限 -25%、散热 -20%）：写入高温辐射区（x, y, 内半径, 外半径；外圈带 = 圆环）与两个倍率。派生量，不进快照；读档后由热更层重写。</summary>
        public void SetHeatRadiation(System.Collections.Generic.IReadOnlyList<Unity.Mathematics.float4> shapes, float capMult, float dissMult)
        {
            _d.RadZones.Clear();
            if (shapes != null)
            {
                for (int k = 0; k < shapes.Count; k++)
                {
                    _d.RadZones.Add(shapes[k]);
                }
            }
            _d.RadCapMult = capMult > 0f ? Unity.Mathematics.math.min(1f, capMult) : 1f;
            _d.RadDissMult = dissMult > 0f ? Unity.Mathematics.math.min(1f, dissMult) : 1f;
        }

        public int HeatRadiationZoneCount => _d.RadZones.Length;

        /// <summary>FG11-REG-01：写入运转中的冷却塔遗址（x, y, 半径）。圈内高温辐射的热量上限倍率不生效。派生量，不进快照。</summary>
        public void SetCoolingZones(System.Collections.Generic.IReadOnlyList<Unity.Mathematics.float3> circles)
        {
            _d.CoolZones.Clear();
            if (circles != null)
            {
                for (int k = 0; k < circles.Count; k++)
                {
                    _d.CoolZones.Add(circles[k]);
                }
            }
        }

        public int CoolingZoneCount => _d.CoolZones.Length;

        /// <summary>FG11-FAC-01：某单位武器此刻的过热点（高温辐射区内已乘热量上限倍率；自检 / 悬停用）。</summary>
        public float OverheatAtFor(int unitId)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || _d.Weapon[i] < 0 || _d.Weapon[i] >= _d.Weapons.Length)
            {
                return 0f;
            }
            return CombatLogic.OverheatAtOf(ref _d, i, _d.Weapons[_d.Weapon[i]]);
        }

        /// <summary>FG11-FAC-01：某单位此刻的散热倍率（高温辐射 × 熔渣热区；自检 / 悬停用）。</summary>
        public float DissipationFactorFor(int unitId)
        {
            int i = _d.SlotOf(unitId);
            return i < 0 ? 1f : CombatLogic.RadDissFactor(ref _d, i) * CombatLogic.SlagFactor(ref _d, i);
        }

        // ── EMG4-HIJ-01：段 27 信号劫持（按劫持先后；每条 11 个字段）──
        private void WriteHijackSegment(BinaryWriter w, EmgSegmentWriter sw)
        {
            sw.Begin(EmgConst.SegHijack, EmgHijackConst.Fields, _d.Hijacks.Length);
            for (int i = 0; i < _d.Hijacks.Length; i++)
            {
                EmgHijack x = _d.Hijacks[i];
                if (sw.F()) w.Write(x.Unit);
                if (sw.F()) w.Write(x.Hijacker);
                if (sw.F()) w.Write(x.Until);
                if (sw.F()) w.Write(x.OrigFaction);
                if (sw.F()) w.Write(x.OrigBehavior);
                if (sw.F()) w.Write(x.SiegeRole);
                if (sw.F()) w.Write(x.EndReason);
                if (sw.F()) w.Write(x.SiegeGroup);
                if (sw.F()) w.Write(x.Held);
                if (sw.F()) w.Write(x.OrigWeapon);
                if (sw.F()) w.Write(x.Flags); // EMG4-HIJ-02：原预留位 = 方向与状态位（夺控 / 瘫痪；旧记录读成 0 = 信号劫持）
                if (sw.F()) w.Write(x.ReleaseAt); // EMG4-HIJ-02：同版本 20 内追加（自描述段，读到短记录 = 0）
                if (sw.F()) w.Write(x.Source);
                if (sw.F()) w.Write(x.FlashWeapon); // EMG4-FW-01：同版本 20 内追加（自描述段，读到短记录 = −1 / 0）
                if (sw.F()) w.Write(x.Pause);
                sw.EndRecord();
            }
            sw.End();
        }

        private static CombatLoadResult ParseHijackSegment(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > 1024)
            {
                return CombatLoadResult.InvalidValue;
            }
            var seen = new System.Collections.Generic.HashSet<int>();
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                var x = new EmgHijack { OrigFaction = (byte)CombatFaction.Hostile, OrigWeapon = -1, FlashWeapon = -1 };
                if (sr.F()) x.Unit = r.ReadInt32();
                if (sr.F()) x.Hijacker = r.ReadInt32();
                if (sr.F()) x.Until = r.ReadDouble();
                if (sr.F()) x.OrigFaction = r.ReadByte();
                if (sr.F()) x.OrigBehavior = r.ReadByte();
                if (sr.F()) x.SiegeRole = r.ReadByte();
                if (sr.F()) x.EndReason = r.ReadByte();
                if (sr.F()) x.SiegeGroup = r.ReadInt32();
                if (sr.F()) x.Held = r.ReadInt32();
                if (sr.F()) x.OrigWeapon = r.ReadInt32();
                if (sr.F()) x.Flags = r.ReadInt32();
                if (sr.F()) x.ReleaseAt = r.ReadDouble();
                if (sr.F()) x.Source = r.ReadUInt16();
                if (sr.F()) x.FlashWeapon = r.ReadInt32();
                if (sr.F()) x.Pause = r.ReadByte();
                if (!sr.RecordOk || x.Unit <= 0 || !seen.Add(x.Unit) || double.IsNaN(x.Until) || double.IsInfinity(x.Until) || x.OrigFaction > (byte)CombatFaction.Neutral
                    || x.OrigBehavior > (byte)CombatBehavior.Hijacked || x.Held < 0 || x.EndReason > EmgHijackConst.EndReleased
                    || (x.Flags & ~(EmgHijackConst.FlagSeize | EmgHijackConst.FlagDowned | EmgHijackConst.FlagFlashed)) != 0 || (x.IsDowned && !x.IsSeize)
                    || ((x.Flags & EmgHijackConst.FlagFlashed) != 0 && x.IsSeize) // EMG4-FW-01：劫持中继只对信号劫持方向
                    || double.IsNaN(x.ReleaseAt) || double.IsInfinity(x.ReleaseAt) || x.ReleaseAt < 0.0 || x.FlashWeapon < -1 || x.Pause > x.Held)
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Hijacks.Add(x);
            }
            return CombatLoadResult.Ok;
        }

        // ── EMG4-HIJ-01 公开读数（热更层悬停 / 自检；O(劫持数)）──
        public int HijackCount => CombatLogic.EmgHijackCount(ref _d);

        /// <summary>EMG4-HIJ-02：此刻被夺控的己方机器台数（同一张表里的夺控方向，O(表长)）。</summary>
        public int SeizeCount => _d.Hijacks.Length - CombatLogic.EmgHijackCount(ref _d);

        public int HijackMax => CombatLogic.HijackMaxOf(ref _d);

        /// <summary>地点卸载 / 撤离前：还在劫持中的单位一律按期满自毁结算（HijackEnded 期满 + Killed，击杀者 = 劫持者），不随内核释放而“原样复活”。O(劫持数)。返回结算台数。</summary>
        public int ExpireAllHijacks()
        {
            int n = 0;
            for (int h = _d.Hijacks.Length - 1; h >= 0; h--)
            {
                if (h >= _d.Hijacks.Length)
                {
                    continue;
                }
                EmgHijack r = _d.Hijacks[h];
                int s = _d.SlotOf(r.Unit);
                if (s < 0 || !_d.IsAlive(s))
                {
                    _d.Hijacks.RemoveAt(h);
                    continue;
                }
                if (r.IsSeize)
                {
                    CombatLogic.EmgSeizeRelease(ref _d, h, EmgHijackConst.EndExpired); // EMG4-HIJ-02：夺控按期满归还（机器不随卸载留在敌方手里）
                    n++;
                    continue;
                }
                r.EndReason = EmgHijackConst.EndExpired;
                _d.Hijacks[h] = r;
                CombatLogic.Kill(ref _d, s, r.Hijacker);
                n++;
            }
            if (n > 0)
            {
                Touch();
            }
            return n;
        }

        /// <summary>原属攻城 / 突袭队伍 <paramref name="group"/>、此刻被劫持着的台数（O(劫持数)）：SiegeService 在它们期满结算前不收尾这支队伍（FGR-EMG-163“队伍对账不出错”）。</summary>
        public int CountHijackedInGroup(int group)
        {
            int n = 0;
            for (int h = 0; h < _d.Hijacks.Length; h++)
            {
                if (_d.Hijacks[h].SiegeGroup == group && !_d.Hijacks[h].IsSeize)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>单位 <paramref name="unitId"/> 是否被劫持：劫持者、剩余游戏秒、占用刷写条数。</summary>
        public bool TryGetHijack(int unitId, out int hijacker, out float remaining, out int held)
        {
            int h = CombatLogic.EmgHijackIndexOf(ref _d, unitId);
            h = h >= 0 && _d.Hijacks[h].IsSeize ? -1 : h; // EMG4-HIJ-02：夺控记录走 TryGetSeize
            hijacker = h >= 0 ? _d.Hijacks[h].Hijacker : 0;
            remaining = h >= 0 ? (float)System.Math.Max(0.0, _d.Hijacks[h].Until - _d.Scalars[0].Time) : 0f;
            held = h >= 0 ? _d.Hijacks[h].Held : 0;
            return h >= 0;
        }

        /// <summary>EMG4-FW-01（FG19A N40 劫持中继）：这台被劫持的敌机接受了劫持者程序刷写（武器 = 劫持者武器的去核心刷写变体）。不是被劫持单位返回 false。</summary>
        public bool HijackFlashed(int unitId)
        {
            int h = CombatLogic.EmgHijackIndexOf(ref _d, unitId);
            return h >= 0 && !_d.Hijacks[h].IsSeize && (_d.Hijacks[h].Flags & EmgHijackConst.FlagFlashed) != 0;
        }

        /// <summary>EMG4-FW-01（FGR-EMG-036）：改刷体离劫持者过远、此刻暂停的末尾条数（悬停“离母机过远，暂停 N 条”）。不是改刷体返回 0。</summary>
        public int HijackFlashPause(int unitId)
        {
            int h = CombatLogic.EmgHijackIndexOf(ref _d, unitId);
            return h >= 0 && !_d.Hijacks[h].IsSeize && (_d.Hijacks[h].Flags & EmgHijackConst.FlagFlashed) != 0 ? _d.Hijacks[h].Pause : 0;
        }

        // ── EMG4-HIJ-02 夺控（敌方 → 己方机器）：热更层在两步之间调用（O(表长)），与信号劫持同一张表、同一快照段 ──

        /// <summary>夺控单位 <paramref name="unitId"/>（seconds ≤ 0 = 直到 <see cref="ReleaseSeize"/>）；<paramref name="seizerId"/> = 来源单位（0 = 无单位来源）。</summary>
        public EmgSeizeResult Seize(int unitId, float seconds, int seizerId, ushort source)
        {
            int s = _d.SlotOf(unitId);
            if (s < 0)
            {
                return EmgSeizeResult.NoUnit;
            }
            EmgSeizeResult r = CombatLogic.EmgSeize(ref _d, s, seconds, seizerId, source);
            if (r == EmgSeizeResult.Ok)
            {
                Touch();
            }
            return r;
        }

        /// <summary>反向接入（FG10 FGR-EVT-022）：引导 <paramref name="seconds"/> 游戏秒后夺回（内核步进里到点结算，暂停不走、倍速按游戏秒，进快照）。
        /// 不是夺控中 / 已瘫痪 / 已在引导 → false。</summary>
        public bool BeginReclaim(int unitId, float seconds)
        {
            int h = CombatLogic.EmgHijackIndexOf(ref _d, unitId);
            if (h < 0 || !_d.Hijacks[h].IsSeize || _d.Hijacks[h].IsDowned || _d.Hijacks[h].ReleaseAt > 0.0)
            {
                return false;
            }
            EmgHijack x = _d.Hijacks[h];
            x.ReleaseAt = _d.Scalars[0].Time + System.Math.Max(1e-3, seconds);
            _d.Hijacks[h] = x;
            Touch();
            return true;
        }

        /// <summary>热更层判定夺控中的机器被击倒（外部血量机器的致死伤害请求）：瘫痪，不走阵亡统一入口（DEBT-EMG1FW02-03）。不是夺控记录 → false；已瘫痪 → true（幂等）。</summary>
        public bool DownSeized(int unitId, int attackerId)
        {
            int s = _d.SlotOf(unitId);
            bool ok = s >= 0 && CombatLogic.EmgSeizeDown(ref _d, s, attackerId);
            if (ok)
            {
                Touch();
            }
            return ok;
        }

        /// <summary>调用方立即解除夺控（事件结束、首领阶段结束）：瘫痪的恢复耐久、归还玩家。不是夺控记录 → false。</summary>
        public bool ReleaseSeize(int unitId, byte reason = EmgHijackConst.EndReleased)
        {
            bool ok = CombatLogic.EmgSeizeReleaseUnit(ref _d, unitId, reason);
            if (ok)
            {
                Touch();
            }
            return ok;
        }

        /// <summary>单位是否被夺控：剩余游戏秒（直到解除 = −1）、是否瘫痪、反向接入还剩几秒（没在引导 = 0）、来源码。</summary>
        public bool TryGetSeize(int unitId, out float remaining, out bool downed, out float reclaimLeft, out ushort source)
        {
            int h = CombatLogic.EmgHijackIndexOf(ref _d, unitId);
            bool ok = h >= 0 && _d.Hijacks[h].IsSeize;
            EmgHijack x = ok ? _d.Hijacks[h] : default;
            double now = _d.Scalars[0].Time;
            remaining = !ok ? 0f : x.Until > 0.0 ? (float)System.Math.Max(0.0, x.Until - now) : -1f;
            downed = ok && x.IsDowned;
            reclaimLeft = ok && x.ReleaseAt > 0.0 ? (float)System.Math.Max(0.0, x.ReleaseAt - now) : 0f;
            source = x.Source;
            return ok;
        }

        /// <summary>被夺控单位的 ID（第 i 条夺控记录；HUD / 读档后重建列表用，O(表长)）。越界返回 0。</summary>
        public int SeizedUnitAt(int i)
        {
            for (int h = 0; h < _d.Hijacks.Length; h++)
            {
                if (_d.Hijacks[h].IsSeize && i-- == 0)
                {
                    return _d.Hijacks[h].Unit;
                }
            }
            return 0;
        }

        private static CombatLoadResult ParsePending(BinaryReader r, EmgSegmentReader sr, ref CombatData staging)
        {
            int n = sr.Count;
            if (n > EmgConst.PendingCapacity)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < n; i++)
            {
                sr.Record(i);
                var s = new EmgSpawn { Prog = -1, Weapon = -1 };
                short genDone = 0;
                if (sr.F()) s.At = r.ReadDouble();
                if (sr.F()) s.Pos.x = r.ReadDouble();
                if (sr.F()) s.Pos.y = r.ReadDouble();
                if (sr.F()) s.Dir.x = r.ReadSingle();
                if (sr.F()) s.Dir.y = r.ReadSingle();
                if (sr.F()) s.Damage = r.ReadSingle();
                if (sr.F()) s.ZoneRadius = r.ReadSingle();
                if (sr.F()) s.ZoneLife = r.ReadSingle();
                if (sr.F()) s.Prog = r.ReadInt32();
                if (sr.F()) s.Chain = r.ReadInt32();
                if (sr.F()) s.Owner = r.ReadInt32();
                if (sr.F()) s.Weapon = r.ReadInt32();
                if (sr.F()) s.Other = r.ReadInt32();
                if (sr.F()) s.Ent = r.ReadInt32();
                if (sr.F()) s.Seq = r.ReadInt32();
                if (sr.F()) s.Node = r.ReadByte();
                if (sr.F()) s.Depth = r.ReadByte();
                if (sr.F()) s.Count = r.ReadByte();
                if (sr.F()) s.Kind = r.ReadByte();
                if (sr.F()) s.Faction = r.ReadByte();
                if (sr.F()) s.Flags = (EmgProjFlags)r.ReadByte();
                if (sr.F()) s.EntKind = (EmgEntKind)r.ReadByte();
                if (sr.F()) s.Armed = r.ReadByte();
                if (sr.F()) s.SubForm = r.ReadByte();
                if (sr.F()) genDone = r.ReadInt16();
                if (sr.F()) s.Flags |= (EmgProjFlags)(r.ReadByte() << 8); // EMG2-MAT-01：记号高 8 位
                if (sr.F()) s.RuleKey = r.ReadInt32();
                if (sr.F()) s.Owners.Lo.x = r.ReadInt32();
                if (sr.F()) s.Owners.Lo.y = r.ReadInt32();
                if (sr.F()) s.Owners.Lo.z = r.ReadInt32();
                if (sr.F()) s.Owners.Lo.w = r.ReadInt32();
                if (sr.F()) s.Owners.Hi.x = r.ReadInt32(); // FG11-ATTR-01（格式 23 起）
                if (sr.F()) s.Owners.Hi.y = r.ReadInt32();
                if (sr.F()) s.Owners.Hi.z = r.ReadInt32();
                if (sr.F()) s.Owners.Hi.w = r.ReadInt32();
                s.Gen = (byte)(genDone & 0xF);
                s.Done = (short)(genDone >> 4);
                if (!sr.RecordOk)
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.EmgPending.Add(s);
            }
            return CombatLoadResult.Ok;
        }

        /// <summary>
        /// 读档收尾（任何格式都走）：落无人机 Id；校验交叉引用（武器 / 弹体 / 事件的程序下标、节点、代、链深、Id 唯一）；
        /// 缺省补发——没有 Id 的弹体 / 无人机按读入顺序补发，发号器取“已用最大号 + 1”与原值的较大者（ADR ⑩：旧弹体 Prog = −1、0 代）。
        /// </summary>
        private static CombatLoadResult FinishEmgLoad(ref CombatData staging, EmgLoadBuffer buf)
        {
            int programs = staging.EmgPrograms.Length;
            for (int i = 0; i < programs; i++)
            {
                EmgProgram p = staging.EmgPrograms[i];
                if (p.FirstNode < 0 || p.NodeCount < 1 || p.FirstNode + p.NodeCount > staging.EmgNodes.Length)
                {
                    return CombatLoadResult.InvalidValue;
                }
                ProgramLists(ref staging, i, out EmgProgram rp, out List<EmgNode> nodes, out List<EmgInstr> instrs);
                if (!ProgramShapeValid(rp, nodes, instrs) || rp.InstrTotal != instrs.Count)
                {
                    return CombatLoadResult.InvalidValue;
                }
            }
            for (int i = 0; i < staging.Weapons.Length; i++)
            {
                if (!WeaponEmgValid(staging.Weapons[i], programs))
                {
                    return CombatLoadResult.InvalidValue;
                }
            }
            if (!LoadFlash(ref staging, buf))
            {
                return CombatLoadResult.InvalidValue;
            }
            EmgScalars es = staging.EmgS[0];
            int maxChain = 0;
            var ids = new HashSet<int>();
            int maxId = 0;
            for (int i = 0; i < staging.Projectiles.Length; i++)
            {
                CombatProjectile p = staging.Projectiles[i];
                bool progOk = p.Prog == -1 || (p.Prog >= 0 && p.Prog < programs && p.Node < staging.EmgPrograms[p.Prog].NodeCount);
                if (!progOk || p.Id < 0 || (p.Id > 0 && !ids.Add(p.Id)) || p.Gen > EmgConst.MaxGen || p.Depth > EmgConst.MaxDepth || p.Chain < 0
                    || !Finite(p.Mass) || !Finite(p.Age) || p.HomingTarget < 0)
                {
                    return CombatLoadResult.InvalidValue;
                }
                maxId = Math.Max(maxId, p.Id);
                maxChain = Math.Max(maxChain, p.Chain);
            }
            es.NextProjId = Math.Max(es.NextProjId, maxId + 1);
            for (int i = 0; i < staging.Projectiles.Length; i++)
            {
                CombatProjectile p = staging.Projectiles[i];
                if (p.Id == 0)
                {
                    p.Id = es.NextProjId++;
                    staging.Projectiles[i] = p;
                }
            }

            if (buf?.DroneIds != null && buf.DroneIds.Length != staging.Drones.Length)
            {
                return CombatLoadResult.InvalidValue;
            }
            ids.Clear();
            maxId = 0;
            for (int i = 0; i < staging.Drones.Length; i++)
            {
                CombatDrone dr = staging.Drones[i];
                dr.Id = buf?.DroneIds != null ? buf.DroneIds[i] : 0;
                dr.Active = buf?.DroneFlash != null ? buf.DroneFlash[i * 3] : (byte)255;
                dr.Strip = buf?.DroneFlash != null ? buf.DroneFlash[i * 3 + 1] : (byte)0;
                dr.Pause = buf?.DroneFlash != null ? buf.DroneFlash[i * 3 + 2] : (byte)0;
                dr.Charge = buf?.DroneCharge != null ? buf.DroneCharge[i] : 0f;
                dr.PrevMatterMask = buf?.DroneMask != null ? buf.DroneMask[i] : 0u;
                if (dr.Id < 0 || (dr.Id > 0 && !ids.Add(dr.Id)) || dr.Strip > 1)
                {
                    return CombatLoadResult.InvalidValue;
                }
                maxId = Math.Max(maxId, dr.Id);
                staging.Drones[i] = dr;
            }
            es.NextDroneId = Math.Max(es.NextDroneId, maxId + 1);
            for (int i = 0; i < staging.Drones.Length; i++)
            {
                CombatDrone dr = staging.Drones[i];
                if (dr.Id == 0)
                {
                    dr.Id = es.NextDroneId++;
                    staging.Drones[i] = dr;
                }
            }

            for (int i = 0; i < staging.EmgBus.Length; i++)
            {
                EmgEvent e = staging.EmgBus[i];
                if (!EventValid(e, ref staging))
                {
                    return CombatLoadResult.InvalidValue;
                }
                maxChain = Math.Max(maxChain, e.Chain);
            }
            if (staging.EmgBus.Length > 0 && (buf == null || !buf.HadSeq))
            {
                es.EmgSeq = unchecked(staging.EmgBus[staging.EmgBus.Length - 1].Seq + 1);
            }

            ids.Clear();
            maxId = 0;
            for (int i = 0; i < staging.Wrecks.Length; i++)
            {
                EmgWreck k = staging.Wrecks[i];
                if (!WreckValid(k) || !ids.Add(k.Id))
                {
                    return CombatLoadResult.InvalidValue;
                }
                maxId = Math.Max(maxId, k.Id);
                maxChain = Math.Max(maxChain, k.Chain);
            }
            es.NextWreckId = Math.Max(es.NextWreckId, maxId + 1);
            for (int i = 0; i < staging.Count; i++)
            {
                maxChain = Math.Max(maxChain, staging.EmgUnit[i].LastHitChain);
            }
            CombatLoadResult tr = FinishTriggerLoad(ref staging, buf, ref es, ref maxChain);
            if (tr != CombatLoadResult.Ok)
            {
                return tr;
            }
            es.NextChain = Math.Max(es.NextChain, maxChain + 1); // EMGR-TALLY-01：计数表行按原样读回（正式流程的链号都 < NextChain；测试直写的链号不抬发号器，保持存读档哈希一致）
            if (buf == null || !buf.HadTallyFloor)
            {
                es.TallyFloor = es.NextChain; // EMGR-TALLY-01：旧档没有计数表——读档那一刻在途的链不再计极限（宁少记不误发，DEBT-EMGRTALLY01-02）
            }
            if (es.TallyFloor > es.NextChain)
            {
                return CombatLoadResult.InvalidValue;
            }
            es.BusHead = 0;
            staging.EmgS[0] = es;
            return CombatLoadResult.Ok;
        }

        /// <summary>EMG1-TRIG-01 读档收尾：落区域 / 回波的宿主字段（条数必须与读法表一致），校验程序下标 / 节点 / 链深 / Id 唯一，待生成请求逐条校验；区域发号器接着发。</summary>
        private static CombatLoadResult FinishTriggerLoad(ref CombatData staging, EmgLoadBuffer buf, ref EmgScalars es, ref int maxChain)
        {
            int programs = staging.EmgPrograms.Length;
            if (buf?.ZoneHosts != null && buf.ZoneHosts.Length != staging.Zones.Length || buf?.EchoHosts != null && buf.EchoHosts.Length != staging.Echoes.Length)
            {
                return CombatLoadResult.InvalidValue;
            }
            var ids = new HashSet<int>();
            int maxZone = 0;
            for (int i = 0; buf?.ZoneHosts != null && i < staging.Zones.Length; i++)
            {
                CombatZone h = buf.ZoneHosts[i];
                CombatZone z = staging.Zones[i];
                if (h.EmgProgRef < 0 || h.EmgProgRef > programs || h.EmgChain < 0 || h.EmgDepth > EmgConst.MaxDepth || h.EmgGen > EmgConst.MaxGen || h.EmgSub > 1
                    || h.EmgProgRef > 0 && (h.EmgWeapon < -1 || h.EmgWeapon >= staging.Weapons.Length || h.EmgId < 1 || !ids.Add(h.EmgId) || h.EmgNode >= staging.EmgPrograms[h.EmgProgRef - 1].NodeCount))
                {
                    return CombatLoadResult.InvalidValue;
                }
                z.EmgProgRef = h.EmgProgRef;
                z.EmgId = h.EmgId;
                z.EmgChain = h.EmgChain;
                z.EmgTrigUsed = h.EmgTrigUsed;
                z.EmgNode = h.EmgNode;
                z.EmgDepth = h.EmgDepth;
                z.EmgGen = h.EmgGen;
                z.EmgSub = h.EmgSub;
                z.EmgWeapon = h.EmgWeapon;
                staging.Zones[i] = z;
                maxZone = Math.Max(maxZone, h.EmgId);
                maxChain = Math.Max(maxChain, h.EmgChain);
            }
            es.NextZoneId = Math.Max(es.NextZoneId, maxZone + 1);
            for (int i = 0; buf?.EchoHosts != null && i < staging.Echoes.Length; i++)
            {
                CombatEcho h = buf.EchoHosts[i];
                CombatEcho e = staging.Echoes[i];
                if (h.EmgProgRef < 0 || h.EmgProgRef > programs || h.EmgChain < 0 || h.EmgDepth > EmgConst.MaxDepth
                    || h.EmgProgRef > 0 && h.EmgNode >= staging.EmgPrograms[h.EmgProgRef - 1].NodeCount)
                {
                    return CombatLoadResult.InvalidValue;
                }
                e.EmgProgRef = h.EmgProgRef;
                e.EmgChain = h.EmgChain;
                e.EmgNode = h.EmgNode;
                e.EmgDepth = h.EmgDepth;
                staging.Echoes[i] = e;
                maxChain = Math.Max(maxChain, h.EmgChain);
            }
            for (int i = 0; i < staging.EmgPending.Length; i++)
            {
                EmgSpawn s = staging.EmgPending[i];
                if (!SpawnValid(s, ref staging))
                {
                    return CombatLoadResult.InvalidValue;
                }
                maxChain = Math.Max(maxChain, s.Chain);
            }
            es.ArmCursor = 0;
            es.HashDirty = 1;
            return CombatLoadResult.Ok;
        }

        /// <summary>待生成请求：种类 0～4（3 = 池满顺延的破片）、程序下标在表内且节点在程序节点数内（根弹体为 −1 也可）、链深 ≤ 3、代 ≤ 2、子形态 0～5、武器在表内、数值有限。
        /// 种类 5（顺延斑块）另走 <see cref="PendPatchValid"/>：SubForm 存物质码、Gen 存斑块标志，不套子形态与代的上限（复审 P0：物质码 &gt; 5 的顺延斑块存档后读不回）。</summary>
        private static bool SpawnValid(in EmgSpawn s, ref CombatData d) => s.Kind == EmgConst.PendPatch ? PendPatchValid(s) :
            s.Kind < EmgConst.PendPatch && s.Prog >= -1 && s.Prog < d.EmgPrograms.Length && (s.Prog < 0 || s.Node < d.EmgPrograms[s.Prog].NodeCount)
            && (s.Prog >= 0 || s.Kind >= EmgConst.PendRoot) && s.Depth <= EmgConst.MaxDepth && s.Gen <= EmgConst.MaxGen && s.SubForm <= 5 && s.Armed <= 1
            && s.Weapon >= -1 && s.Weapon < d.Weapons.Length && s.Chain >= 0 && s.Done >= 0 && (byte)s.EntKind <= (byte)EmgEntKind.Field
            && !double.IsNaN(s.At) && !double.IsInfinity(s.At) && IsFinite(s.Pos) && Finite(s.Dir.x) && Finite(s.Dir.y) && Finite(s.Damage) && Finite(s.ZoneRadius) && Finite(s.ZoneLife);

        /// <summary>顺延斑块（与 <see cref="CombatLogic.EmgRequestPatch"/> 写入口同口径）：物质码 1～17、标志只含已定义位且不含世界源（世界源不进顺延）、来源键 0～1、
        /// 无程序无武器、链深 ≤ 3、链非负、Count ≤ 1（0 = 步首已生成、待 5e 压缩）、半径 &gt; 0 且有限、份量与秒数有限、位置有限。</summary>
        private static bool PendPatchValid(in EmgSpawn s) =>
            s.SubForm >= 1 && s.SubForm <= EmgMatterConst.Count && (s.Gen & ~(EmgMatterConst.FlagOilCovered | EmgMatterConst.FlagPersist)) == 0
            && s.Faction <= EmgMatterConst.PhaseFromWreck && s.Prog == -1 && s.Weapon == -1 && s.Depth <= EmgConst.MaxDepth && s.Chain >= 0 && s.Count <= 1
            && s.Armed <= 1 && Finite(s.ZoneRadius) && s.ZoneRadius > 0f && Finite(s.Damage) && Finite(s.ZoneLife) && IsFinite(s.Pos) && !double.IsNaN(s.At) && !double.IsInfinity(s.At);

        // ── 写入口与读档共用的校验：写得进去的值存档后一定读得回来（审查 P1：三个写入口曾比读档宽）──

        /// <summary>事件：码 1～29、链深 ≤ 3、实体种类合法、程序下标 −1 或在表内、有程序时节点在该程序的节点数内（BUS-01 按 FirstNode + Node 查节点表）、链非负、数值有限。</summary>
        private static bool EventValid(in EmgEvent e, ref CombatData d) =>
            e.Kind >= EmgEventKind.Fire && (byte)e.Kind <= EmgConst.EventKinds && e.Depth <= EmgConst.MaxDepth
            && (byte)e.EntKind <= (byte)EmgEntKind.Field && (byte)e.OtherKind <= (byte)EmgEntKind.Field
            && e.Prog >= -1 && e.Prog < d.EmgPrograms.Length && (e.Prog < 0 || e.Node < d.EmgPrograms[e.Prog].NodeCount)
            && e.Chain >= 0 && Finite(e.Value) && Finite(e.Value2) && IsFinite(e.Pos);

        private static bool WeaponEmgValid(in CombatWeapon w, int programs) =>
            w.ProgramRef >= 0 && w.ProgramRef <= programs && w.SpawnFlight <= 1
            && w.MarkRadius >= 0f && !float.IsInfinity(w.MarkRadius);

        private static bool UnitEmgValid(short profile, in EmgUnitState u) => profile >= -1 && u.LastHitBy >= 0 && u.LastHitChain >= 0 && u.HeatLatch <= 1
            && Finite(u.Mass) && u.Mass >= 0f && u.DeathFlags <= EmgConst.DeathNoWreck
            && Finite(u.EraRefillT) && u.EraRefillT >= 0f && u.Trait < EmgTraitConst.Count;

        private static bool WreckValid(in EmgWreck k) =>
            k.Id > 0 && IsFinite(k.Pos) && !double.IsNaN(k.Born) && !double.IsNaN(k.Until) && !double.IsNaN(k.DwellSince)
            && Finite(k.Radius) && k.Radius >= 0f && Finite(k.MaxHp) && k.MaxHp >= 0f && Finite(k.Hp) && k.Hp >= 0f && k.Hp <= k.MaxHp
            && Finite(k.Mass) && k.Mass >= 0f && Finite(k.Temp) && Finite(k.Charge) && k.Chain >= 0 && k.Profile >= -1 && k.NoSalvage <= 1
            && Finite(k.Vel.x) && Finite(k.Vel.y) && Finite(k.Decel) && k.Decel >= 0f && Finite(k.PushDist) && k.PushDist >= 0f && k.PushBy >= 0;

    }

    /// <summary>
    /// 快照 Emg 段的自描述写入器（ADR-EMG-001 ⑩；EMG2-MAT-01、EMG3-CHS-01、EMG4-HIJ-01 复用）。一段 = 段标记（int）+ 段长度（int，其后的字节数）+ 字段数（ushort）+ 记录数（int）+ 定长记录。
    /// 同一 FormatVersion 跨阶段内多次提交：新增字段只追加到记录尾部，已提交字段的类型、顺序、语义不再改（要改就升格式）。
    /// 每条记录逐字段 <c>if (sw.F()) w.Write(...)</c>，最后 <see cref="EndRecord"/>；记录必须定长（只写定长基本类型）。
    /// </summary>
    public sealed class EmgSegmentWriter
    {
        private readonly BinaryWriter _w;
        private readonly int _shortTag;
        private readonly int _cap;
        private readonly int _extra;
        private long _lenAt;
        private int _fields;
        private int _k;

        /// <param name="shortTag">只对这一段生效 <paramref name="fieldCap"/>（0 = 不截）。</param>
        /// <param name="fieldCap">该段每条记录最多写几个字段（测试模拟较早提交的短段；正常 = int.MaxValue）。</param>
        /// <param name="extraBytes">每段每条记录尾部多写几个字节、字段数 +1（测试模拟较晚提交的长段；正常 = 0）。</param>
        public EmgSegmentWriter(BinaryWriter w, int shortTag = 0, int fieldCap = int.MaxValue, int extraBytes = 0)
        {
            _w = w;
            _shortTag = shortTag;
            _cap = Math.Max(0, fieldCap);
            _extra = Math.Max(0, extraBytes);
        }

        public void Begin(int tag, int fields, int count)
        {
            _fields = tag == _shortTag ? Math.Min(fields, _cap) : fields;
            _w.Write(tag);
            _lenAt = _w.BaseStream.Position;
            _w.Write(0);
            _w.Write((ushort)(_fields + (_extra > 0 ? 1 : 0)));
            _w.Write(count);
            _k = 0;
        }

        /// <summary>这条记录的下一个字段要不要写。</summary>
        public bool F() => _k++ < _fields;

        public void EndRecord()
        {
            for (int i = 0; i < _extra; i++)
            {
                _w.Write((byte)0xA5);
            }
            _k = 0;
        }

        public void End()
        {
            long end = _w.BaseStream.Position;
            _w.BaseStream.Position = _lenAt;
            _w.Write(checked((int)(end - _lenAt - 4)));
            _w.BaseStream.Position = end;
        }
    }

    /// <summary>
    /// 快照 Emg 段的自描述读取器（与 <see cref="EmgSegmentWriter"/> 成对）：短段（字段数少）缺的字段取缺省；长段（字段数多）按记录长度跳过未知尾部；不认识的段按段长度整段跳过。
    /// 用法：<c>Next</c> → 逐条 <c>Record(i)</c> → <c>x = sr.F() ? r.ReadXxx() : 缺省</c> → 查 <c>RecordOk</c> → <c>Skip()</c>。
    /// </summary>
    public sealed class EmgSegmentReader
    {
        private readonly BinaryReader _r;
        private long _payload;
        private long _end;
        private long _recEnd;
        private int _stride;
        private int _k;

        public int Tag { get; private set; }
        public int Fields { get; private set; }
        public int Count { get; private set; }

        public EmgSegmentReader(BinaryReader r)
        {
            _r = r;
        }

        /// <summary>读下一段的段头。<paramref name="limit"/> = 快照正文的结尾位置（段越过它 = 截断）。</summary>
        public CombatLoadResult Next(long limit)
        {
            Tag = _r.ReadInt32();
            int len = _r.ReadInt32();
            long start = _r.BaseStream.Position;
            if (len < 6)
            {
                return CombatLoadResult.InvalidValue;
            }
            if (start + len > limit)
            {
                return CombatLoadResult.Truncated;
            }
            Fields = _r.ReadUInt16();
            Count = _r.ReadInt32();
            _payload = _r.BaseStream.Position;
            _end = start + len;
            long body = _end - _payload;
            if (Count < 0 || (Count == 0 && body != 0) || (Count > 0 && body % Count != 0))
            {
                return CombatLoadResult.InvalidValue;
            }
            _stride = Count == 0 ? 0 : (int)(body / Count);
            return CombatLoadResult.Ok;
        }

        public void Record(int i)
        {
            _r.BaseStream.Position = _payload + (long)i * _stride;
            _recEnd = _r.BaseStream.Position + _stride;
            _k = 0;
        }

        /// <summary>这条记录里有没有下一个字段（没有 = 短段，取缺省）。</summary>
        public bool F() => _k++ < Fields;

        /// <summary>已知字段没有读出记录边界（字段数虚报时整份拒绝）。</summary>
        public bool RecordOk => _r.BaseStream.Position <= _recEnd;

        public void Skip() => _r.BaseStream.Position = _end;
    }
}
