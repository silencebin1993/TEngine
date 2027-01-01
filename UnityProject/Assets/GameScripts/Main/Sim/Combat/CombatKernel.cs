using System;
using System.Collections.Generic;
using System.IO;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using BinGames.Sim.Nav;

namespace BinGames.Sim.Combat
{
    /// <summary>快照读回的结果（热更层映射成文本键；内核里没有玩家可见文本，B16）。</summary>
    public enum CombatLoadResult : byte
    {
        Ok = 0,
        Empty = 1,
        BadMagic = 2,
        /// <summary>不认识的格式版本：内核不读。热更层通知玩家、按机器与敌人记录重建这个地点的内核；
        /// 下一次存档用重建后内核的快照覆盖该地点，原快照不保留（覆盖前的整份存档由存档服务的 .bak 轮换保留一代）。</summary>
        UnknownFormat = 3,
        BadChecksum = 4,
        Truncated = 5,
        InvalidValue = 6,
        /// <summary>EMG3-CHS-02（FGR-EMG-142 负向）：快照里有单位带着未登记为正式内容的底盘特性（只存在于自检数据的测试底盘行）。拒绝读入，热更层报错并按记录重建。</summary>
        ReservedTrait = 7,
    }

    /// <summary>
    /// FG0-ARCH-03 战斗内核（FG14 FGR-ARC-003）：一个地点（表面）一份。逐单位、逐弹体的 O(N) 逻辑全部在这里（AOT + Burst），
    /// 热更层只下发命令、读取汇总与事件（每步事件数有上限，与单位数无关）。
    ///
    /// - 固定步：<see cref="Step"/> 由世界模拟按统一时钟调用（60 Hz），单线程 Burst 作业，规范顺序，结果与线程 / 帧率 / 倍速 / 是否被观察无关。
    /// - 即时调用（直控点击开火、编队命令下达、查询）是托管调用同一份 <see cref="CombatLogic"/>，只在两步之间发生。
    /// - 快照：<see cref="Serialize"/> / <see cref="Load"/>，二进制 + 校验和；状态哈希 <see cref="StateHash"/> 用于确定性与存读档逐位比对。
    /// 原生容器成对释放：<see cref="Dispose"/>。
    /// </summary>
    public sealed partial class CombatKernel : IDisposable
    {
        private CombatData _d;

        /// <summary>FG7-ENV-03（寒潮散热 +30%）：本地点武器散热额外加成（0 = 正常）。派生量，热更层天气系统写；不进快照与状态哈希。</summary>
        public float DissipationBonus
        {
            get => _d.DissipationBonus;
            set => _d.DissipationBonus = value > 0f ? value : 0f;
        }

        private CombatEvent[] _drainBuffer = new CombatEvent[64];
        /// <summary>没有绑定寻路镜像时用的空格网（Burst 作业要求原生容器都已创建）。</summary>
        private NavGrid _dummyNav;
        private bool _navBound;

        public CombatKernel(in CombatConfig config, int capacity = 64)
        {
            CombatConfig c = config;
            if (c.GridCell < CombatConst.MinGridCell)
            {
                c.GridCell = CombatConfig.Default.GridCell;
            }
            if (c.MaxGameplayEventsPerStep <= 0)
            {
                c.MaxGameplayEventsPerStep = CombatConfig.Default.MaxGameplayEventsPerStep;
            }
            if (c.MaxCueEventsPerStep < 0)
            {
                c.MaxCueEventsPerStep = CombatConfig.Default.MaxCueEventsPerStep;
            }
            if (c.ProjectileCapacity <= 0)
            {
                c.ProjectileCapacity = CombatConfig.Default.ProjectileCapacity;
            }
            if (c.ProgressInterval <= 0f)
            {
                c.ProgressInterval = 1f;
            }
            if (c.MaxStuckStrikes <= 0)
            {
                c.MaxStuckStrikes = 3;
            }
            c.MaxStuckStrikes = Math.Min(c.MaxStuckStrikes, 127); // EMGR-NAV-01：CombatCommand.Stuck 低 7 位是次数、最高位是重寻记号
            c.StatusStackCap = Math.Max(0, Math.Min(CombatConst.MaxStatusStacks, c.StatusStackCap));
            _d = CombatData.Create(c, capacity);
            _dummyNav = NavGrid.Create(8, null, false, default, null, null, 0, 1);
            _d.Nav = _dummyNav;
            LiveKernels++;
        }

        /// <summary>当前存活的内核实例数（自检用：区域切换后不泄漏）。</summary>
        public static int LiveKernels { get; private set; }

        public bool IsDisposed => !_d.IsCreated;
        public CombatConfig Config => _d.Config;
        public long Steps => _d.Scalars[0].Steps;
        public double Time => _d.Scalars[0].Time;
        public int Revision => _d.Scalars[0].Revision;
        public int SlotCount => _d.Count;
        public int ProjectileCount => _d.Projectiles.Length;
        /// <summary>FG2-FW-02：读法生成的区域 / 待结算回波 / 无人机的当前数量。</summary>
        /// <summary>区域数（EMG2-MAT-02：含迁入斑块——下标 ≥ Zones 长度的是第 k 块活着的迁入斑块，见 <see cref="TryGetZone"/>；只给热更层查询 / 自检用，O(斑块)）。</summary>
        /// <summary>EMG2-MAT-02：上一次读档（≤ 16 版快照）转成迁入斑块的旧区域数（自检 / 调试）。</summary>
        public int LastLegacyMigrated { get; private set; }

        public int ZoneCount => _d.Zones.Length + LegacyPatchCount;

        /// <summary>EMG2-MAT-02：活着的迁入斑块数（从现有区域等价迁入、带区域载荷的斑块）。O(斑块)。</summary>
        public int LegacyPatchCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < _d.Patches.Length; i++)
                {
                    if (CombatLogic.IsLegacy(_d.Patches[i]))
                    {
                        n++;
                    }
                }
                return n;
            }
        }
        public int EchoCount => _d.Echoes.Length;

        /// <summary>FG2-E2E-01（FG-GAP-043）：当前留在画面上的引信弹迹条数与第 <paramref name="index"/> 条（自检核对）。</summary>
        public int TraceCount => _d.Traces.Length;

        public bool TryGetTrace(int index, out CombatShotTrace trace)
        {
            if (index < 0 || index >= _d.Traces.Length)
            {
                trace = default;
                return false;
            }
            trace = _d.Traces[index];
            return true;
        }
        public int DroneCount => _d.Drones.Length;
        public int GameplayPending => _d.Gameplay.Length;
        public int WeaponCount => _d.Weapons.Length;
        public int ProfileCount => _d.Profiles.Length;
        public CombatCounters Counters => _d.Counters[0];
        public double LastStepMs { get; private set; }

        internal ref CombatData Data => ref _d;

        public void Dispose()
        {
            if (_d.IsCreated)
            {
                _d.Dispose();
                LiveKernels--;
            }
            if (_dummyNav.IsCreated)
            {
                _dummyNav.Dispose();
            }
            DisposeCoverage();
            _navBound = false;
        }

        // ─────────────────────────────── 寻路（FG0-ARCH-06）───────────────────────────────

        /// <summary>是否绑定了寻路镜像（家园）。</summary>
        public bool NavBound => _navBound;

        /// <summary>绑定寻路内核的通行格网镜像（归寻路内核所有；解绑或寻路内核释放前必须先解绑）。</summary>
        public void BindNav(NavGrid mirror)
        {
            _d.Nav = mirror;
            _navBound = mirror.IsCreated;
        }

        public void UnbindNav()
        {
            _d.Nav = _dummyNav;
            _navBound = false;
        }

        /// <summary>待交给寻路内核的请求数（本步新发出）。</summary>
        public int NavPendingCount => _d.NavOut.Length;

        private void ResetNav(int i, bool keepRoute = false)
        {
            if (!keepRoute)
            {
                CombatScalars s = _d.Scalars[0];
                s.RouteGarbage += _d.RouteLen[i];
                _d.Scalars[0] = s;
                _d.RouteLen[i] = 0;
                _d.RouteIdx[i] = 0;
            }
            _d.NavSt[i] = (byte)CombatNavState.None;
            _d.NavFail[i] = 0;
        }

        /// <summary>
        /// 寻路内核交回一条结果：单位还在、还在等这条（序号一致）才采纳；否则丢弃（命令已换、单位已死、结果过期）。
        /// 路线终点：终点格就是目标所在格时用目标点本身（工作赶路对齐到精确位置），否则用就近可达格的格心。
        /// </summary>
        public bool ApplyRoute(int unitId, int serial, NavStatus status, NavFailReason reason, NativeArray<int2> pts, int from, int count, int2 end)
        {
            int i = _d.SlotOf(unitId);
            if (i < 0 || !_d.IsAlive(i) || _d.NavSt[i] != (byte)CombatNavState.Awaiting || _d.NavSerial[i] != serial)
            {
                return false;
            }
            if (status == NavStatus.Ok || status == NavStatus.Partial)
            {
                CombatScalars s = _d.Scalars[0];
                s.RouteGarbage += _d.RouteLen[i];
                s.Revision++;
                _d.Scalars[0] = s;
                _d.RouteOff[i] = _d.RoutePts.Length;
                for (int k = 0; k < count; k++)
                {
                    _d.RoutePts.Add(pts[from + k]);
                }
                _d.RouteLen[i] = count;
                _d.RouteIdx[i] = 0;
                double2 target = _d.Behavior[i] == (byte)CombatBehavior.Raider && _d.Cmd[i].Target == 0 ? _d.Home[i] : _d.Cmd[i].Pos; // FG-GAP-223：追击路线的终点是目标
                int2 tc = CombatLogic.CellOf(target);
                _d.RouteEnd[i] = tc.x == end.x && tc.y == end.y ? target : new double2(end.x, end.y);
                _d.NavSt[i] = (byte)CombatNavState.Following;
                _d.NavFail[i] = (byte)(status == NavStatus.Partial ? reason : NavFailReason.None);
                // EMGR-NAV-01（FG-GAP-140）：攻击命令的就近路线（目标走不到）终点仍打不到目标 = 无法到达（不走过去发呆）；
                // 超出搜索范围的就近路线照走、到头再要——但从这里要的就近路线终点还在本格（再要也不会更近）同样判无法到达，不原地反复要路线
                int2 endCell = CombatLogic.CellOf(_d.RouteEnd[i]);
                int2 hereCell = CombatLogic.CellOf(_d.Pos[i]);
                if (status == NavStatus.Partial && _d.Cmd[i].Kind == CombatCommandKind.Attack
                    && (reason != NavFailReason.SearchLimit || (endCell.x == hereCell.x && endCell.y == hereCell.y))
                    && CombatLogic.AttackRouteOutOfReach(ref _d, i, _d.RouteEnd[i]))
                {
                    _d.NavSt[i] = (byte)CombatNavState.Failed;
                }
            }
            else
            {
                _d.NavSt[i] = (byte)CombatNavState.Failed;
                _d.NavFail[i] = (byte)reason;
            }
            return true;
        }

        /// <summary>寻路快照读不了时：所有“等路线”的单位改为重新要路线（下一次推进时发新请求，旧序号作废）。返回单位数。</summary>
        public int ReissueAwaiting()
        {
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.NavSt[i] == (byte)CombatNavState.Awaiting)
                {
                    _d.NavSt[i] = (byte)CombatNavState.NeedRoute;
                    n++;
                }
            }
            return n;
        }

        /// <summary>地形变化后检查全部“沿路线走”的单位：剩余路线被挡的改为重新要路线。返回失效数。</summary>
        public int InvalidateBlockedRoutes()
        {
            if (!_navBound)
            {
                return 0;
            }
            var result = new NativeArray<int>(1, Allocator.TempJob);
            try
            {
                new CombatNavInvalidateJob { D = _d, Out = result }.Run();
                return result[0];
            }
            finally
            {
                result.Dispose();
            }
        }

        public bool TryGetNavState(int id, out CombatNavState state, out NavFailReason fail)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                state = CombatNavState.None;
                fail = NavFailReason.None;
                return false;
            }
            state = (CombatNavState)_d.NavSt[i];
            fail = (NavFailReason)_d.NavFail[i];
            return true;
        }

        /// <summary>只读拷贝本步待发寻路请求的起终点格（x=startX, y=startY, z=goalX, w=goalY），供 NavService 在收集前预推 GenV6 走廊区块。</summary>
        public int PeekNavRequestEndpoints(List<int4> outPairs)
        {
            if (outPairs == null) return 0;
            outPairs.Clear();
            if (IsDisposed || !_d.NavOut.IsCreated) return 0;
            int n = _d.NavOut.Length;
            for (int i = 0; i < n; i++)
            {
                CombatNavRequest r = _d.NavOut[i];
                outPairs.Add(new int4(r.Start.x, r.Start.y, r.Goal.x, r.Goal.y));
            }
            return n;
        }

        /// <summary>只读收集全部存活的地面可移动单位位置（不含静态结构/空中单位），供 TerrainV6ObstacleBridge 围绕活跃单位同步确定性障碍圆。</summary>
        public int CollectActiveGroundUnitPositions(List<float2> outPositions)
        {
            if (outPositions == null) return 0;
            outPositions.Clear();
            if (IsDisposed || !_d.Id.IsCreated) return 0;
            int n = _d.Count;
            for (int i = 0; i < n; i++)
            {
                if (!_d.IsAlive(i)) continue;
                if (_d.Behavior[i] == (byte)CombatBehavior.None) continue;
                if (CombatLogic.IsAir(ref _d, i)) continue;
                double2 p = _d.Pos[i];
                outPositions.Add(new float2((float)p.x, (float)p.y));
            }
            return outPositions.Count;
        }

        /// <summary>沿路线剩余的长度（米）；没有在沿路线走时返回 -1。</summary>
        public double RemainingRoute(int id)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || _d.NavSt[i] != (byte)CombatNavState.Following)
            {
                return -1;
            }
            return CombatLogic.RemainingRouteLength(ref _d, i);
        }

        /// <summary>复制单位剩余的路线（从当前要走向的路点起，末项 = 精确终点）。没有路线返回 0。</summary>
        public int CopyRoute(int id, List<double2> into)
        {
            into.Clear();
            int i = _d.SlotOf(id);
            if (i < 0 || _d.NavSt[i] != (byte)CombatNavState.Following)
            {
                return 0;
            }
            int len = _d.RouteLen[i];
            for (int k = _d.RouteIdx[i]; k < len - 1; k++)
            {
                int2 c = _d.RoutePts[_d.RouteOff[i] + k];
                into.Add(new double2(c.x, c.y));
            }
            into.Add(_d.RouteEnd[i]);
            return into.Count;
        }

        // ─────────────────────────────── 表 ───────────────────────────────

        public int AddWeapon(in CombatWeapon w)
        {
            RequireProgram(w);
            _d.Weapons.Add(w);
            return _d.Weapons.Length - 1;
        }

        public void SetWeaponTable(int index, in CombatWeapon w)
        {
            if (index >= 0 && index < _d.Weapons.Length)
            {
                RequireProgram(w);
                _d.Weapons[index] = w;
            }
        }

        public bool TryGetWeapon(int index, out CombatWeapon w)
        {
            if (index >= 0 && index < _d.Weapons.Length)
            {
                w = _d.Weapons[index];
                return true;
            }
            w = default;
            return false;
        }

        public int AddProfile(in CombatBehaviorProfile p)
        {
            _d.Profiles.Add(p);
            return _d.Profiles.Length - 1;
        }

        public void SetObstacles(IReadOnlyList<float3> obstacles)
        {
            EmgHashDirty(); // EMG1-TRIG-01：障碍圆收在 EmgHash 里，下次查询时重建
            _d.Obstacles.Clear();
            if (obstacles == null)
            {
                return;
            }
            for (int i = 0; i < obstacles.Count; i++)
            {
                _d.Obstacles.Add(obstacles[i]);
            }
        }

        /// <summary>设置 3D 地形/悬崖/巨石/生态实体精确连续碰撞圆（独立于建筑 Steering 的 Obstacles 与 StaticBlockers，上限 2048，建 16m 空间哈希实现 O(1) 碰撞查表）。</summary>
        public void SetTerrainCircles(IReadOnlyList<float3> circles)
        {
            _d.TerrainCircles.Clear();
            _d.TerrainCircleGrid.Clear();
            _d.TerrainCircleGridIndices.Clear();
            if (circles == null || circles.Count == 0)
            {
                return;
            }
            const int maxCircles = 2048;
            for (int i = 0; i < circles.Count && _d.TerrainCircles.Length < maxCircles; i++)
            {
                if (circles[i].z > 0.01f)
                {
                    _d.TerrainCircles.Add(circles[i]);
                }
            }
            RebuildTerrainCircleGrid();
        }

        /// <summary>设置区域控制器独占的静态硬阻挡集合（建筑 AABB 或残骸/墙体/立柱圆）：w &gt; 0 为 AABB(中心=xy, 半宽=zw)，w == 0 为圆(中心=xy, 半径=z)。</summary>
        public void SetStaticBlockers(IReadOnlyList<float4> blockers)
        {
            _d.StaticBlockers.Clear();
            if (blockers == null)
            {
                return;
            }
            for (int i = 0; i < blockers.Count; i++)
            {
                float4 b = blockers[i];
                if (b.z > 0.01f && (b.w <= 0f || b.w > 0.01f))
                {
                    _d.StaticBlockers.Add(b);
                }
            }
        }

        private void RebuildTerrainCircleGrid()
        {
            int n = _d.TerrainCircles.Length;
            if (n == 0) return;

            const float invCell = 1f / 16f;
            var counts = new NativeHashMap<int, int>(math.max(16, n / 2), Allocator.Temp);
            var keys = new NativeArray<int>(n, Allocator.Temp);
            for (int i = 0; i < n; i++)
            {
                float3 ob = _d.TerrainCircles[i];
                int cx = (int)math.floor(ob.x * invCell);
                int cz = (int)math.floor(ob.y * invCell);
                int key = ((cx & 0xFFFF) << 16) | (cz & 0xFFFF);
                keys[i] = key;
                counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            _d.TerrainCircleGridIndices.ResizeUninitialized(n);
            var cursors = new NativeHashMap<int, int>(counts.Count, Allocator.Temp);
            int offset = 0;
            using (var kv = counts.GetEnumerator())
            {
                while (kv.MoveNext())
                {
                    int key = kv.Current.Key;
                    int cnt = kv.Current.Value;
                    _d.TerrainCircleGrid.TryAdd(key, new int2(offset, cnt));
                    cursors.TryAdd(key, offset);
                    offset += cnt;
                }
            }
            for (int i = 0; i < n; i++)
            {
                int key = keys[i];
                int pos = cursors[key];
                _d.TerrainCircleGridIndices[pos] = i;
                cursors[key] = pos + 1;
            }
            counts.Dispose();
            keys.Dispose();
            cursors.Dispose();
        }

        /// <summary>设置兴趣点（x, y, 发现半径）。已发现标记保留长度相同的前缀（读档后重设不会重复发现）。</summary>
        public void SetPois(IReadOnlyList<float3> pois, IReadOnlyList<bool> alreadyReached = null)
        {
            _d.Pois.Clear();
            _d.PoiReached.Clear();
            if (pois == null)
            {
                return;
            }
            for (int i = 0; i < pois.Count; i++)
            {
                _d.Pois.Add(pois[i]);
                _d.PoiReached.Add((byte)(alreadyReached != null && i < alreadyReached.Count && alreadyReached[i] ? 1 : 0));
            }
        }

        public bool IsPoiReached(int index) => index >= 0 && index < _d.PoiReached.Length && _d.PoiReached[index] != 0;

        public void SetEngage(int targetId, float range, float interval)
        {
            CombatScalars s = _d.Scalars[0];
            s.EngageTarget = targetId;
            s.EngageRange = range;
            s.EngageInterval = interval;
            _d.Scalars[0] = s;
        }

        public void SetDirectClamp(double minY, double maxY)
        {
            CombatScalars s = _d.Scalars[0];
            s.DirectMinY = minY;
            s.DirectMaxY = maxY;
            _d.Scalars[0] = s;
        }

        /// <summary>FG5-RND-03：场地边界（世界 XZ 轴对齐矩形）。开着时每步末尾：单位与无人机按自身半径钳进矩形（击退、牵引、追击、
        /// 巡逻都出不去），飞出矩形的弹体作废。O(单位 + 弹体 + 无人机)，只在 AOT 内核里。运行时设置，不进存档。</summary>
        public void SetArena(double2 min, double2 max)
        {
            CombatScalars s = _d.Scalars[0];
            s.ArenaOn = 1;
            s.ArenaMin = math.min(min, max);
            s.ArenaMax = math.max(min, max);
            _d.Scalars[0] = s;
        }

        public void ClearArena()
        {
            CombatScalars s = _d.Scalars[0];
            s.ArenaOn = 0;
            _d.Scalars[0] = s;
        }

        public bool TryGetArena(out double2 min, out double2 max)
        {
            CombatScalars s = _d.Scalars[0];
            min = s.ArenaMin;
            max = s.ArenaMax;
            return s.ArenaOn != 0;
        }

        // ─────────────────────────────── 单位 ───────────────────────────────

        public int Spawn(in CombatSpawn spawn)
        {
            CombatScalars s = _d.Scalars[0];
            int id = s.NextId++;
            s.Revision++;
            _d.Scalars[0] = s;
            int slot = _d.Append(spawn, id);
            // FG9-FAC-01：带偏折场的单位从“间隙”起算（刚生成、刚上电都要先走满一段间隙，再预警、再展开）。
            int bp = spawn.BehaviorProfile;
            if (bp >= 0 && bp < _d.Profiles.Length && _d.Profiles[bp].DeflectRadius > 0f)
            {
                CombatSilentUnit sl = _d.Silent[slot];
                sl.DeflectT = _d.Profiles[bp].DeflectGap;
                _d.Silent[slot] = sl;
            }
            // FG9-FAC-02：齐射单位的第一次装填 = 出生时的初始周期（编成表 initialCycle）；布雷车的第一颗雷在半个间隔后。
            if (bp >= 0 && bp < _d.Profiles.Length && (_d.Profiles[bp].SalvoCount > 0f || _d.Profiles[bp].MineMax > 0f))
            {
                CombatFoundryUnit fu = _d.Foundry[slot];
                fu.SalvoT = math.max(0f, spawn.Cycle);
                fu.LayT = _d.Profiles[bp].MineCycle * 0.5f;
                _d.Foundry[slot] = fu;
            }
            // FG10-FAC-01：飞行、酸蚀抗性与免疫的状态位写进单位自己的状态（读档后沿用单位的值，不随参数表变化）；第一次喷淋按初始周期，油迹从出生点起算。
            if (bp >= 0 && bp < _d.Profiles.Length)
            {
                CombatBehaviorProfile cp = _d.Profiles[bp];
                if (cp.Airborne > 0f || cp.AcidResist > 0f || cp.ImmuneMask != 0u || cp.SprayRange > 0f || cp.BurstRadius > 0f)
                {
                    CombatClarityUnit cu = _d.Clarity[slot];
                    cu.Air = cp.Airborne > 0f ? (byte)1 : (byte)0;
                    cu.AcidResist = math.saturate(cp.AcidResist);
                    cu.ImmuneMask = cp.ImmuneMask;
                    cu.SprayT = math.max(0f, spawn.Cycle);
                    cu.TrailLast = spawn.Position;
                    cu.TrailT = cp.TrailInterval;
                    _d.Clarity[slot] = cu;
                    CombatLogic.SyncImmuneResist(ref _d, slot); // EMG2-PHS-01（ADR ⑭ #9）：免疫位同时表达为抗性覆盖
                }
                if (cp.HasOverclock)
                {
                    CombatLogic.OcRegister(ref _d, slot); // FG11-FAC-01：超频运行状态（稀疏表）
                }
                if (cp.HasFleet)
                {
                    CombatLogic.FlRegister(ref _d, slot); // FG13-FAC-01：白潮运行状态（稀疏表；登陆舱从这一刻开始下落）
                }
            }
            return id;
        }

        /// <summary>移除一个单位（保持其余单位的相对顺序）。它发出的弹体照常飞。</summary>
        public bool Despawn(int id)
        {
            int slot = _d.SlotOf(id);
            if (slot < 0)
            {
                return false;
            }
            _d.Id[slot] = 0;
            _d.Flags[slot] = 0;
            _d.SlotOfId[id] = -1;
            CombatLogic.Compact(ref _d);
            return true;
        }

        /// <summary>一次移除全部匿名单位（外部键 -1：突袭者、炮塔原型），一次压实。返回移除个数。</summary>
        public int DespawnAnonymous()
        {
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.ExtKey[i] == -1 && _d.Id[i] > 0)
                {
                    _d.SlotOfId[_d.Id[i]] = -1;
                    _d.Id[i] = 0;
                    _d.Flags[i] = 0;
                    n++;
                }
            }
            if (n > 0)
            {
                CombatLogic.Compact(ref _d);
            }
            return n;
        }

        public bool Exists(int id) => _d.SlotOf(id) >= 0;

        public bool IsAlive(int id)
        {
            int slot = _d.SlotOf(id);
            return slot >= 0 && _d.IsAlive(slot);
        }

        public bool TryGetUnit(int id, out CombatUnitView v)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                v = default;
                return false;
            }
            v = View(i);
            return true;
        }

        public CombatUnitView ViewAt(int slot) => View(slot);

        private CombatUnitView View(int i)
        {
            CombatCommand cmd = _d.Cmd[i];
            return new CombatUnitView
            {
                Id = _d.Id[i],
                ExtKey = _d.ExtKey[i],
                Kind = (CombatUnitKind)_d.Kind[i],
                Faction = (CombatFaction)_d.Faction[i],
                Behavior = (CombatBehavior)_d.Behavior[i],
                Flags = (CombatUnitFlags)_d.Flags[i],
                Position = _d.Pos[i],
                PrevPosition = _d.Prev[i],
                Health = _d.Hp[i],
                MaxHealth = _d.MaxHp[i],
                Heat = _d.Heat[i],
                AimReadyAt = _d.AimReadyAt[i],
                NextFireAt = _d.NextFireAt[i],
                Cycle = _d.Cycle[i],
                Secondary = _d.Secondary[i],
                Command = cmd.Kind,
                CommandTarget = cmd.Target,
                CommandPos = cmd.Pos,
                MarkedUntil = _d.MarkedUntil[i],
                Weapon = _d.Weapon[i],
                Ammo = _d.Ammo[i],
                Facing = _d.Armor[i].zw,
                Siege = _d.Siege[i],
                Silent = _d.Silent[i],
                Clarity = _d.Clarity[i],
            };
        }

        // ─────────────────────────────── FG9-FAC-01 静默专属语法 ───────────────────────────────

        /// <summary>
        /// FG9-FAC-01（DEBT-FG6DEF05-04）：某点是否在任一存活的敌方干扰源（<see cref="CombatUnitFlags.JamEmitter"/>，半径 = 行为参数 EffectRange）的干扰场里。
        /// O(单位数)，逐单位扫描在 AOT；热更层只在接入判定 / 被接入的那一台每帧问一次。
        /// </summary>
        public bool AnyJamFieldAt(double2 point)
        {
            for (int i = 0; i < _d.Count; i++)
            {
                if (!_d.IsAlive(i) || _d.Faction[i] != (byte)CombatFaction.Hostile || !_d.Has(i, CombatUnitFlags.JamEmitter))
                {
                    continue;
                }
                int bp = _d.BProfile[i];
                float r = bp >= 0 && bp < _d.Profiles.Length ? _d.Profiles[bp].EffectRange : 0f;
                if (r > 0f && math.distancesq(_d.Pos[i], point) <= (double)r * r)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>FG9-FAC-01：单位的静默状态（不存在 = false）。</summary>
        public bool TryGetSilent(int id, out CombatSilentUnit silent)
        {
            int i = _d.SlotOf(id);
            silent = i >= 0 ? _d.Silent[i] : default;
            return i >= 0;
        }

        /// <summary>FG9-FAC-01：单位的行为参数（没有 = false）。</summary>
        public bool TryGetProfileOf(int id, out CombatBehaviorProfile profile)
        {
            int i = _d.SlotOf(id);
            int bp = i >= 0 ? _d.BProfile[i] : -1;
            bool ok = bp >= 0 && bp < _d.Profiles.Length;
            profile = ok ? _d.Profiles[bp] : default;
            return ok;
        }

        /// <summary>FG9-FAC-01：上一步末尾展开中的偏折场个数与第 k 个（单位 ID）。</summary>
        public int ActiveDeflectCount => _d.DeflectActive.Length;

        public int ActiveDeflectUnit(int k) => k >= 0 && k < _d.DeflectActive.Length && _d.DeflectActive[k] < _d.Count ? _d.Id[_d.DeflectActive[k]] : 0;

        /// <summary>FG9-FAC-01（首领状态机对账 / 测试夹具）：把单位的偏折场拨到某一阶段与剩余秒数。</summary>
        public bool SetDeflectPhase(int id, byte phase, float seconds)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || phase > 2 || !(seconds >= 0f))
            {
                return false;
            }
            CombatSilentUnit sl = _d.Silent[i];
            sl.Deflect = phase;
            sl.DeflectT = seconds;
            _d.Silent[i] = sl;
            CombatLogic.RebuildDeflectActive(ref _d, edges: true); // EMGR-FIELD-01：拨到收起时场里的单位 / 无人机补发 evt.leave
            Touch();
            return true;
        }

        // ─────────────────────────────── FG9-FAC-02 铸造专属语法 ───────────────────────────────

        /// <summary>FG9-FAC-02：单位的铸造状态（不存在 = false）。</summary>
        public bool TryGetFoundry(int id, out CombatFoundryUnit foundry)
        {
            int i = _d.SlotOf(id);
            foundry = i >= 0 ? _d.Foundry[i] : default;
            return i >= 0;
        }

        /// <summary>FG9-FAC-02（铸造主核心阶段三·对空形态）：打开 / 关闭单位的对空模式（按行为参数的齐射只打空中目标）。首领状态机在阶段变化时写。</summary>
        public bool SetAirMode(int id, bool on)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            CombatFoundryUnit f = _d.Foundry[i];
            byte v = on ? (byte)1 : (byte)0;
            if (f.AirMode == v)
            {
                return true;
            }
            f.AirMode = v;
            if (!on)
            {
                f.Salvo = 0;
                f.SalvoLeft = 0;
                f.SalvoTarget = 0;
            }
            _d.Foundry[i] = f;
            Touch();
            return true;
        }

        /// <summary>FG9-FAC-02（熔渣热区“区内散热 -30%”）：写入熔渣热区的圆（x, y, 半径）与区内散热倍率。派生量，不进快照；读档后沿用。</summary>
        public void SetSlagZones(IReadOnlyList<float3> circles, float mult)
        {
            _d.SlagZones.Clear();
            if (circles != null)
            {
                for (int k = 0; k < circles.Count; k++)
                {
                    _d.SlagZones.Add(circles[k]);
                }
            }
            _d.SlagMult = mult > 0f ? math.min(1f, mult) : 1f;
        }

        public int SlagZoneCount => _d.SlagZones.Length;

        /// <summary>FG9-FAC-02：本地点子母雷上限（0 = 默认 12）。</summary>
        public int MineCap
        {
            get => _d.MineCap > 0 ? _d.MineCap : CombatLogic.DefaultMineCap;
            set => _d.MineCap = math.max(0, value);
        }

        // ─────────────────────────────── FG10-FAC-01 澄净专属语法 ───────────────────────────────

        /// <summary>FG10-FAC-01：单位的澄净状态（不存在 = false）。</summary>
        public bool TryGetClarity(int id, out CombatClarityUnit clarity)
        {
            int i = _d.SlotOf(id);
            clarity = i >= 0 ? _d.Clarity[i] : default;
            return i >= 0;
        }

        /// <summary>
        /// FG10-FAC-01（酸沼，DEBT-FG7ENV05-01 / DEBT-FG8EXP02-03）：写入酸沼的圆环（x, y, 内半径, 外半径）、每游戏秒扣最大耐久的比例、湿润时的伤害倍率（冷却液冲淡）。
        /// 派生量，不进快照；读档后沿用。热更层（AcidMarshService）在内核打开 / 读档时按规划层写一次。
        /// </summary>
        /// <param name="playerResist">FG10-REG-01：玩家机器的酸蚀抗性下限（防腐涂层蓝图到手后由热更层写；0 = 没有涂层）。只作用于玩家阵营的机器，炮塔与建筑不涂。</param>
        public void SetAcidMarsh(IReadOnlyList<float4> shapes, float pctPerSecond, float wetMult, float playerResist = 0f)
        {
            _d.AcidShapes.Clear();
            if (shapes != null)
            {
                for (int k = 0; k < shapes.Count; k++)
                {
                    float4 sh = shapes[k];
                    if (sh.w > 0f && sh.w >= sh.z && sh.z >= 0f)
                    {
                        _d.AcidShapes.Add(sh);
                    }
                }
            }
            // FG11-REACT-01：按形状值保留每块沼的上次电解时刻（读档前后改写同一组形状时冷却照旧），去掉不再存在的形状
            for (int j = _d.MarshElecShape.Length - 1; j >= 0; j--)
            {
                bool kept = false;
                for (int k = 0; k < _d.AcidShapes.Length && !kept; k++)
                {
                    kept = math.all(_d.AcidShapes[k] == _d.MarshElecShape[j]);
                }
                if (!kept)
                {
                    _d.MarshElecShape.RemoveAt(j);
                    _d.MarshElecAt.RemoveAt(j);
                }
            }
            _d.AcidPct = pctPerSecond > 0f ? math.min(1f, pctPerSecond) : 0f;
            _d.AcidDilute = wetMult > 0f ? math.min(1f, wetMult) : 1f;
            _d.PlayerAcidResist = playerResist > 0f ? math.saturate(playerResist) : 0f;
        }

        public float PlayerAcidResist => _d.PlayerAcidResist;

        public int AcidShapeCount => _d.AcidShapes.Length;

        /// <summary>FG10-FAC-01：某点在不在酸沼里（悬停 / 自检用，O(形状)）。</summary>
        public bool InAcidMarsh(double2 point) => CombatLogic.InAcid(ref _d, point);

        /// <summary>EMG2-REACT-01：区域整片反应残留（旧标签反应表撤下爆燃后，液洼 / 油迹 / 爬行者爆燃的残留参数与计数键）。key = 0 = 不参与。</summary>
        public void SetLegacyResidue(uint pair, uint bit, float seconds, float radius, int key)
        {
            _d.ResiduePair = pair;
            _d.ResidueBit = bit;
            _d.ResidueSeconds = seconds;
            _d.ResidueRadius = radius;
            _d.ResidueKey = key;
        }

        /// <summary>FG10-FAC-01：本地点酸蚀 / 湿润 / 油 / 燃烧的状态位（热更层按 fg.TbStatusTag 写；0 = 没有）。派生量，读档后沿用。</summary>
        public void SetClarityBits(uint acid, uint wet, uint oil, uint fire, uint frozen = 0u, uint shock = 0u)
        {
            _d.ShockBit = shock; // EMG2-PHS-01：读旧档时 ImmuneMask 电击位 → 电抗覆盖
            _d.AcidBit = acid;
            _d.WetBit = wet;
            _d.OilBit = oil;
            _d.FireBit = fire;
            _d.FrozenBit = frozen; // EMG2-MAT-02：液氮驻留区 / 液氮池迁入斑块时映射 mat.cryo
        }

        /// <summary>
        /// EMG2-MAT-02（ADR ⑤）：取走已发布的设施受击条目（每步 ≤ 64 条进表；热更层每世界步调用一次，只处理这些条目，不遍历斑块）。
        /// 键 &gt; 0 = 斑块 Id（伤害 = structDps × 节拍秒）；键 &lt; 0 = 燃烧中的液洼残留（液洼号的相反数，伤害由热更层按 logistics.leak.fire_dps 结算）。
        /// </summary>
        public int DrainStructHits(List<EmgStructHit> into)
        {
            int n = _d.EmgStructOut.Length;
            for (int i = 0; i < n; i++)
            {
                into?.Add(_d.EmgStructOut[i]);
            }
            _d.EmgStructOut.Clear();
            return n;
        }

        /// <summary>待发布（还没进已发布表）的设施受击条目数（自检：没有消费者时不丢、按键合并）。</summary>
        public int StructHitsPending => _d.EmgStructPending.Length;

        /// <summary>FG15-SYS-01（P19，自检）：往斑块蚀设施待发布表里塞一条 / 读第 i 条（验证段 43 往返）。</summary>
        public void AddStructHitForTests(EmgStructHit h) => _d.EmgStructPending.Add(h);
        public EmgStructHit StructHitPendingAt(int i) => _d.EmgStructPending[i];

        /// <summary>FG10-FAC-01（灭活无人机“飞向净化塔”）：投放目标（x, y, 半径）。派生量，不进快照；热更层按净化塔定期写入。
        /// FG10-RAID-01：<paramref name="siegeOnly"/> = 只有攻城中的单位读它（家园内核）。</summary>
        public void SetPolluteTargets(IReadOnlyList<float3> targets, bool siegeOnly = false)
        {
            _d.PolluteSiegeOnly = (byte)(siegeOnly ? 1 : 0);
            _d.PolluteTargets.Clear();
            if (targets == null)
            {
                return;
            }
            for (int k = 0; k < targets.Count; k++)
            {
                _d.PolluteTargets.Add(targets[k]);
            }
        }

        public int PolluteTargetCount => _d.PolluteTargets.Length;

        public bool PolluteSiegeOnly => _d.PolluteSiegeOnly != 0;

        /// <summary>第 <paramref name="k"/> 个投放目标（x, y, 半径；自检读点）。</summary>
        public float3 PolluteTargetAt(int k) => _d.PolluteTargets[k];

        /// <summary>FG10-FAC-01（防腐涂层等）：改单位的酸蚀抗性（0～1）。</summary>
        public bool SetAcidResist(int id, float resist)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || float.IsNaN(resist))
            {
                return false;
            }
            CombatClarityUnit c = _d.Clarity[i];
            c.AcidResist = math.saturate(resist);
            _d.Clarity[i] = c;
            Touch();
            return true;
        }

        /// <summary>FG10-BOSS-01（洗礼塔泄压）：改单位的免疫状态位（挂不上的标签）。状态随快照。</summary>
        public bool SetImmuneMask(int id, uint mask)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            CombatClarityUnit c = _d.Clarity[i];
            if (c.ImmuneMask == mask)
            {
                return true;
            }
            uint before = c.ImmuneMask;
            c.ImmuneMask = mask;
            _d.Clarity[i] = c;
            CombatLogic.SyncImmuneResist(ref _d, i, before); // EMG2-PHS-01：免疫位 → 抗性覆盖（累积量、传导读有效抗性）
            Touch();
            return true;
        }

        /// <summary>EMG2-BOSS-01：全部单位摘掉这些免疫位（绝缘涂层次日恢复；电抗覆盖随之清回档案值）。O(单位数)，只在日切换对策时。</summary>
        public void ClearImmuneBits(uint bits)
        {
            for (int i = 0; i < _d.Count; i++)
            {
                CombatClarityUnit c = _d.Clarity[i];
                if ((c.ImmuneMask & bits) != 0u)
                {
                    uint before = c.ImmuneMask;
                    c.ImmuneMask &= ~bits;
                    _d.Clarity[i] = c;
                    CombatLogic.SyncImmuneResist(ref _d, i, before);
                }
            }
            Touch();
        }

        /// <summary>
        /// EMG2-PHS-01（ADR ⑦ 运行时抗性覆盖，FGR-EMG-103）：改单位某一列抗性的运行时覆盖（0 寒、1 热、2 电、3 腐蚀、4 磁、5 入侵；0～1）。有效抗性 = max(档案值, 覆盖值)，
        /// 累积量、传导分电、沾染换算都读它；覆盖清回 0 = 回到档案值。状态随快照（单位段 Res0～5）。O(1)。
        /// </summary>
        public bool SetResist(int id, int kind, float value)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || kind < 0 || kind > 5)
            {
                return false;
            }
            CombatLogic.SetResistOverride(ref _d, i, kind, value);
            Touch();
            return true;
        }

        /// <summary>EMG2-PHS-01：单位某一列的有效抗性（档案值、覆盖值、防腐涂层下限取大）。找不到单位返回 0。</summary>
        public float EffectiveResist(int id, int kind)
        {
            int i = _d.SlotOf(id);
            return i < 0 || kind < 0 || kind > 5 ? 0f : CombatLogic.EmgResist(ref _d, i, kind);
        }

        /// <summary>
        /// EMG2-PHS-01（FG19 FGR-EMG-100）：写相态规则（fg.TbPhaseRule 7 行，下标 = 累积量下标）。行数不对、进入阈值 ≤ 0、上限 &lt; 进入、阈值退出的退出 ≥ 进入时整表拒绝（返回 false，保留原表）。
        /// </summary>
        public bool SetPhaseRules(IReadOnlyList<EmgPhaseRule> rules)
        {
            if (rules == null || rules.Count != EmgPhaseConst.Count)
            {
                return false;
            }
            for (int k = 0; k < rules.Count; k++)
            {
                EmgPhaseRule r = rules[k];
                if (!(r.Enter > 0f) || r.Cap < r.Enter || r.Decay < 0f || r.MinDwell < 0f || r.Guard < 0f || r.Resist > 5 || r.ExitMode > EmgPhaseConst.ExitDeath
                    || (r.ExitMode == EmgPhaseConst.ExitThreshold && !(r.Exit < r.Enter)))
                {
                    return false;
                }
            }
            for (int k = 0; k < rules.Count; k++)
            {
                _d.EmgPhases[k] = rules[k];
            }
            Touch();
            return true;
        }

        public EmgPhaseRule PhaseRuleAt(int k) => k >= 0 && k < EmgPhaseConst.Count ? _d.EmgPhases[k] : default;

        /// <summary>EMG2-FLD-01（FGR-EMG-122）：写场 × 载体规则（fg.TbFieldCarrierRule 20 行，下标 = EmgFieldConst 行号）。行数不对、幅度非数 / 负、阵营 / 执行者码越界时整表拒绝（保留原表）。</summary>
        public bool SetFieldRules(IReadOnlyList<EmgFieldRule> rules)
        {
            if (rules == null || rules.Count != EmgFieldConst.RuleCount)
            {
                return false;
            }
            foreach (EmgFieldRule r in rules)
            {
                if (!(r.Amount >= 0f) || !(r.Param >= 0f) || float.IsInfinity(r.Amount) || float.IsInfinity(r.Param) || r.Faction > EmgFieldConst.FacHostile
                    || r.FactionAlt > EmgFieldConst.FacHostile || r.Impl > EmgFieldConst.ImplCoat || r.Once > 1)
                {
                    return false;
                }
            }
            for (int k = 0; k < rules.Count; k++)
            {
                _d.EmgFieldRules[k] = rules[k];
            }
            Touch();
            return true;
        }

        /// <summary>EMG4-FUSE-02（FG-GAP-206）：写入线索侧位表（下标 = 端口码，见 <see cref="CombatData.EmgClueSides"/>）；长度不对拒绝。</summary>
        public bool SetEmgClueSides(ulong[] sides)
        {
            if (sides == null || sides.Length != EmgConst.ClueSidePorts)
            {
                return false;
            }
            _d.EmgClueSides.CopyFrom(sides);
            Touch();
            return true;
        }

        public EmgFieldRule FieldRuleAt(int k) => k >= 0 && k < EmgFieldConst.RuleCount ? _d.EmgFieldRules[k] : default;

        /// <summary>EMG2-FLD-01：在 (x, y) 展开一个场（自检 / 调试入口；正式路径由声明轨 fld.* 写端与部件场生成）。返回是否生效（满 64 不生效、计数可见）。</summary>
        public bool SpawnField(ushort port, double x, double y, float radius, float seconds, int ownerId, CombatFaction faction)
        {
            bool ok = CombatLogic.EmgSpawnField(ref _d, port, new double2(x, y), radius, seconds, ownerId, faction, 0, 0, false);
            Touch();
            return ok;
        }

        public EmgField FieldAt(int i) => i >= 0 && i < _d.Fields.Length ? _d.Fields[i] : default;

        /// <summary>EMG2-E2E-01 自检入口：(x, y) 所在格的场下标掩码（弹体穿场预筛用；场全部到期后应为 0，任何位都不得指向表外）。</summary>
        public ulong FieldMaskAtForTests(double x, double y) => _d.EmgHash.FieldMaskOnSegment(new double2(x, y), new double2(x, y), 0.0);

        /// <summary>EMG2-FLD-01 自检入口：放一片普通破片（FGR-EMG-114，2 代、不执行程序），走与碎裂 / 爆炸反应装甲同一个 EmgSpawnFragment。</summary>
        public bool SpawnFragmentForTests(double2 at, float2 dir, int ownerId, CombatFaction faction, float damage, float speed, float range, int chain = 0)
        {
            bool ok = CombatLogic.EmgSpawnFragment(ref _d, at, dir, ownerId, faction, 1, math.max(0, chain), damage, speed, range); // FG11-ATTR-01：可指定所在链（环外仍带规则键的用例）
            Touch();
            return ok;
        }

        /// <summary>EMG2-FLD-01 自检入口：在 pos 放一架无人机（anchored = 插地的哨戒桩），归属 ownerId（须是活着的单位）；不打人（NextHit 远在以后）。返回下标。</summary>
        /// <summary>测试用：放一架无人机 / 哨戒桩（<paramref name="weapon"/> = 它所属武器下标，EMGR-FIELD-01 用来带程序；−1 = 没有程序）。</summary>
        public int AddDroneForTests(double2 pos, int ownerId, CombatFaction faction, bool anchored, float leash = 30f, int weapon = -1)
        {
            EmgScalars es = _d.EmgS[0];
            int id = math.max(1, es.NextDroneId);
            es.NextDroneId = id + 1;
            _d.EmgS[0] = es;
            double now = _d.Scalars[0].Time;
            _d.Drones.Add(new CombatDrone
            {
                Pos = pos, Prev = pos, Until = now + 600.0, NextHit = now + 600.0, Owner = ownerId, Weapon = weapon, Leash = leash, Cooldown = 1f, Faction = faction,
                Anchored = (byte)(anchored ? 1 : 0), Anchor = pos, Id = id, Active = 255,
            });
            Touch();
            return _d.Drones.Length - 1;
        }

        /// <summary>EMG2-PHS-01：单位是否在第 k 个相态里（0 冻结、1 熔穿、2 麻痹、3 破甲、4 磁化、5 燃烧）。</summary>
        public bool InPhase(int id, int k)
        {
            int i = _d.SlotOf(id);
            return i >= 0 && k >= 0 && k < EmgPhaseConst.Count && CombatLogic.InPhase(ref _d, i, k);
        }

        /// <summary>EMG2-PHS-01：第 k 个累积量（找不到 = 0）。</summary>
        public float AccumOf(int id, int k)
        {
            int i = _d.SlotOf(id);
            return i < 0 || k < 0 || k >= EmgPhaseConst.Count ? 0f : CombatLogic.AccOf(_d.EmgUnit[i], k);
        }

        /// <summary>EMG2-PHS-01：给单位第 k 个累积量加 amount（按抗性 / 免疫窗 / 上限；自检与热更注入用，与内核来源同一个入口）。返回实际增加量。</summary>
        public float AddAccum(int id, int k, float amount, int sourceId = 0)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return 0f;
            }
            float got = CombatLogic.EmgAddAcc(ref _d, i, k, amount, sourceId); // FG11-ATTR-01：可带来源（相态来源用例）
            Touch();
            return got;
        }

        /// <summary>EMG2-PHS-01：给单位注热（与命中注热 / 站在热斑块里同一个入口：武器积热 + 结构积热累积量 + 冻结热震判定；按热抗折减）。自检 / 热更注入用。</summary>
        public bool InjectUnitHeat(int id, float q)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            CombatLogic.EmgAddUnitHeat(ref _d, i, q);
            Touch();
            return true;
        }

        /// <summary>EMG2-PHS-01：单位此刻生效的装甲减伤比例（破甲 / 熔穿期间 = 0）。</summary>
        public float EffectiveArmorOf(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : CombatLogic.ArmorOf(ref _d, i);
        }

        /// <summary>EMG2-PHS-01：单位此刻的质量（破甲期间 × 0.6）。</summary>
        public float UnitMassOf(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : CombatLogic.EmgUnitMass(ref _d, i);
        }

        /// <summary>EMG2-PHS-01：本地点进入相态的累计次数（不进快照；自检用）。</summary>
        public int PhaseEnters => _d.EmgS[0].PhaseEnters;

        /// <summary>FG10-FAC-01（液氮）：给单位加受寒（测试夹具 / 将来玩家侧的液氮来源；与内核里的喷淋同一个入口）。</summary>
        public bool ChillUnit(int id, float amount, int sourceId = 0)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            CombatLogic.ApplyChill(ref _d, i, amount, sourceId);
            Touch();
            return true;
        }

        /// <summary>FG10-FAC-01：某一种区域此刻有几块（喷淋池 / 油迹 / ……；O(区域)，只给自检 / 表现用）。</summary>
        public int CountZonesOfKind(byte kind)
        {
            int n = 0;
            for (int z = 0; z < _d.Zones.Length; z++)
            {
                if (_d.Zones[z].Kind == kind)
                {
                    n++;
                }
            }
            for (int i = 0; i < _d.Patches.Length; i++)
            {
                if (CombatLogic.IsLegacy(_d.Patches[i]) && _d.Patches[i].Kind == kind)
                {
                    n++; // EMG2-MAT-02：迁入斑块照旧按来源种类计
                }
            }
            return n;
        }

        /// <summary>EMG2-MAT-02 自检：按澄净单位同一条路径落一块喷淋池 / 一摊油迹（斑块层开着时是迁入斑块，否则是区域）。</summary>
        public bool SpawnPoolForTests(int ownerId, double2 pos, float radius, float seconds, float dps, uint mask, float statusSeconds, float chill)
        {
            bool ok = CombatLogic.SpawnPoolForTests(ref _d, ownerId, pos, radius, seconds, dps, mask, statusSeconds, chill);
            Touch();
            return ok;
        }

        public bool SpawnSlickForTests(int ownerId, double2 pos, float radius, float seconds, uint mask, float statusSeconds)
        {
            bool ok = CombatLogic.SpawnSlickForTests(ref _d, ownerId, pos, radius, seconds, mask, statusSeconds);
            Touch();
            return ok;
        }

        /// <summary>FG10-FAC-01：存活的分裂液数（O(单位)，自检 / 表现用）。</summary>
        public int CountPuddles()
        {
            int c = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Behavior[i] == (byte)CombatBehavior.Puddle)
                {
                    c++;
                }
            }
            return c;
        }

        public int PendingClarityCount => _d.ClarityPending.Length;

        /// <summary>FG9-FAC-02：本地点存活的子母雷数（O(单位)，只给自检 / 表现对账用）。</summary>
        public int CountMines()
        {
            int c = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Behavior[i] == (byte)CombatBehavior.Mine)
                {
                    c++;
                }
            }
            return c;
        }

        /// <summary>FG9-FAC-02：第 k 颗存活子母雷的单位 ID（顺序 = 槽位顺序；不存在 = 0）。</summary>
        public int MineAt(int k)
        {
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Behavior[i] == (byte)CombatBehavior.Mine && k-- == 0)
                {
                    return _d.Id[i];
                }
            }
            return 0;
        }

        // ─────────────────────────────── FG6-DEF-01 炮塔 ───────────────────────────────

        /// <summary>FG6-DEF-01（FGR-DEF-004）：设置单位的补给存量（按发；热更层从管线消费者的缓存装填）。返回 false = 单位不存在或值不合法。</summary>
        public bool SetAmmo(int id, float ammo)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !(ammo >= 0f) || float.IsInfinity(ammo))
            {
                return false;
            }
            _d.Ammo[i] = ammo;
            Touch();
            return true;
        }

        /// <summary>FG6-DEF-01：单位当前补给存量（不存在 = 0）。</summary>
        public float AmmoOf(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : _d.Ammo[i];
        }

        /// <summary>FG6-DEF-01（FGR-DEF-003“最高威胁”）：单位的威胁（与选目标同一个数，面板 / 自检读）。不存在 = 0。</summary>
        public float ThreatOfUnit(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : CombatLogic.ThreatOf(ref _d, i);
        }

        /// <summary>FG6-DEF-01：设置单位的装甲（减伤比例、覆盖半角；炮塔座等级的“更结实”= 半角 180° 的全方位减伤）。朝向不变。</summary>
        public bool SetArmor(int id, float fraction, float halfAngleDeg)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !(fraction >= 0f) || fraction >= 1f || !(halfAngleDeg >= 0f))
            {
                return false;
            }
            float4 a = _d.Armor[i];
            _d.Armor[i] = new float4(fraction, halfAngleDeg >= 180f ? -2f : math.cos(math.radians(halfAngleDeg)), a.z, a.w);
            Touch();
            return true;
        }

        /// <summary>
        /// EMG4-LOOT-01 修复轮 1（FGR-FAC-009；B10）：装配变化后改单位的行为参数行（标志组件带来的潜伏 / 架炮驻锄 / 枢轴喷灌；-1 = 没有）。
        /// 换了行就清掉旧行为留下的状态（潜伏 / 现形预警、架设、喷灌臂），卸下的部件不再生效、新装的从头开始。
        /// </summary>
        public bool SetBehaviorProfile(int id, int profile)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || profile < -1 || profile >= _d.Profiles.Length)
            {
                return false;
            }
            if (_d.BProfile[i] == profile)
            {
                return true;
            }
            _d.BProfile[i] = profile;
            CombatLogic.OcRegister(ref _d, i); // FG11-FAC-01：标志组件装卸 → 超频记录随之登记 / 删除
            CombatLogic.FlRegister(ref _d, i); // FG13-FAC-01：同上（白潮参数）
            CombatSilentUnit sl = _d.Silent[i];
            sl.Still = 0f;
            sl.Reveal = 0f;
            _d.Silent[i] = sl;
            _d.Set(i, CombatUnitFlags.Stealthed, false);
            CombatFoundryUnit f = _d.Foundry[i];
            f.Deploy = 0;
            f.DeployT = 0f;
            _d.Foundry[i] = f;
            CombatClarityUnit c = _d.Clarity[i];
            c.Pivot = 0;
            c.PivotT = 0f;
            _d.Clarity[i] = c;
            Touch();
            return true;
        }

        /// <summary>
        /// FG15-SYS-01（DEBT-FG9FAC02-06）：读旧格式快照后按敌人表换上新的行为参数行——只换参数（旧格式没有的新参数族从 0 变成表里的值），
        /// 不清潜伏 / 架设 / 喷灌臂等运行状态（与 <see cref="SetBehaviorProfile"/> 的“装配变化”不同）；超频 / 白潮记录照新参数登记。
        /// </summary>
        public bool RefreshBehaviorProfile(int id, int profile)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || profile < -1 || profile >= _d.Profiles.Length)
            {
                return false;
            }
            if (_d.BProfile[i] != profile)
            {
                _d.BProfile[i] = profile;
                CombatLogic.OcRegister(ref _d, i);
                CombatLogic.FlRegister(ref _d, i);
                Touch();
            }
            return true;
        }

        /// <summary>FG6-DEF-01：单位当前的装甲减伤比例（不存在 = 0）。</summary>
        public float ArmorOf(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : _d.Armor[i].x;
        }

        /// <summary>FG6-DEF-01：设置单位朝向（炮塔建成时的初始炮口朝向；装甲朝向同一个量）。</summary>
        public bool SetFacing(int id, float2 facing)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || math.lengthsq(facing) < 1e-12f)
            {
                return false;
            }
            float2 f = math.normalize(facing);
            float4 a = _d.Armor[i];
            _d.Armor[i] = new float4(a.x, a.y, f.x, f.y);
            Touch();
            return true;
        }

        public bool TryGetPosition(int id, out double2 pos)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                pos = default;
                return false;
            }
            pos = _d.Pos[i];
            return true;
        }

        /// <summary>直接放置（传送、出生、读档修正）。<paramref name="resetPrev"/> 时插值起点也跳过去（不画“滑过去”）。</summary>
        public bool SetPosition(int id, double2 pos, bool resetPrev = true)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Pos[i] = pos;
            if (resetPrev)
            {
                _d.Prev[i] = pos;
            }
            if (_d.NavSt[i] == (byte)CombatNavState.Following || _d.NavSt[i] == (byte)CombatNavState.Awaiting || _d.RouteLen[i] > 0)
            {
                // 传送后原路线不再从脚下开始：下一次推进时从新位置重新要路线。
                ResetNav(i);
                _d.NavSt[i] = (byte)CombatNavState.NeedRoute;
            }
            Touch();
            return true;
        }

        /// <summary>血量在热更层的单位结算后回写镜像（也用于首领重置、训练靶再生）。</summary>
        public bool SetHealth(int id, float health, float maxHealth, bool alive)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Hp[i] = health;
            _d.MaxHp[i] = maxHealth;
            bool wasAlive = _d.IsAlive(i);
            _d.Set(i, CombatUnitFlags.Alive, alive);
            if (alive && !wasAlive)
            {
                _d.Set(i, CombatUnitFlags.Targetable, true);
            }
            if (!alive)
            {
                _d.Set(i, CombatUnitFlags.Targetable, false);
                _d.Cmd[i] = default;
            }
            if (CombatLogic.EmgEntOn(ref _d))
            {
                if (wasAlive && !alive)
                {
                    // EMG1-ENT-01（ADR ⑦ 第 1 条）：热更层同步血量判死（SyncMachineHealth / SyncEnemyFromRecord）也走阵亡统一入口：残骸 + evt.death / evt.kill，
                    // 击杀者 = 最后一次伤害请求的攻击者；随后的 Kill(unit, 0) 看到 Alive 已翻转直接返回，不重复生成。
                    CombatLogic.EmgOnDeath(ref _d, i, CombatLogic.EmgResolveKiller(ref _d, i, 0), 0);
                }
                else if (alive && _d.EmgUnit[i].DeathFlags != 0)
                {
                    // 致死请求没把它打死（首领阶段免伤等）：撤掉“不留残骸”，下一次真正阵亡照常留残骸。
                    EmgUnitState u = _d.EmgUnit[i];
                    u.DeathFlags = 0;
                    _d.EmgUnit[i] = u;
                }
            }
            Touch();
            return true;
        }

        public bool SetFlag(int id, CombatUnitFlags flag, bool on)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Set(i, flag, on);
            return true;
        }

        /// <summary>FG8-EXP-02（FGR-EXP-010“行进速度取决于最慢的那台”）：改单位的移动速度（格/秒；随内核快照存档）。单位不存在或速度不合法返回 false。</summary>
        public bool SetSpeed(int id, float speed)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !(speed > 0f) || float.IsInfinity(speed))
            {
                return false;
            }
            _d.Speed[i] = speed;
            return true;
        }

        /// <summary>单位当前的移动速度（格/秒）；单位不存在返回 0。</summary>
        public float SpeedOf(int id)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 0f : _d.Speed[i];
        }

        /// <summary>FG9-FAC-02：单位当前武器的参数（没有武器 = false）。</summary>
        public bool TryGetUnitWeapon(int id, out CombatWeapon weapon)
        {
            int i = _d.SlotOf(id);
            int w = i >= 0 ? _d.Weapon[i] : -1;
            bool ok = w >= 0 && w < _d.Weapons.Length;
            weapon = ok ? _d.Weapons[w] : default;
            return ok;
        }

        public bool SetUnitWeapon(int id, int weapon)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Weapon[i] = weapon;
            return true;
        }

        public bool SetBackHitBonus(int id, float bonus)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.BackHit[i] = bonus;
            return true;
        }

        /// <summary>只读：内核结算侧后加成时对这个单位用的倍率（弹体 / 读法命中同一个函数）。不存在 = 1。</summary>
        public float BackMultiplierOf(int id, double2 attackerPos)
        {
            int i = _d.SlotOf(id);
            return i < 0 ? 1f : CombatLogic.BackMultiplier(ref _d, i, attackerPos);
        }

        public bool SetDirectInput(int id, float2 dir)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Direct[i] = dir;
            return true;
        }

        public bool SetMarkedUntil(int id, double until)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.MarkedUntil[i] = until;
            return true;
        }

        /// <summary>写回重炮 / 热量状态（机器跨地点移交时从记录导入）。</summary>
        public bool SetWeaponState(int id, float heat, bool overheated, double aimReadyAt, double nextFireAt)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Heat[i] = heat;
            _d.Set(i, CombatUnitFlags.Overheated, overheated);
            _d.AimReadyAt[i] = aimReadyAt;
            _d.NextFireAt[i] = nextFireAt;
            return true;
        }

        public bool SetCycle(int id, float cycle, float secondary)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            _d.Cycle[i] = cycle;
            _d.Secondary[i] = secondary;
            return true;
        }

        public bool Kill(int id, int killerId)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !_d.IsAlive(i))
            {
                return false;
            }
            CombatLogic.Kill(ref _d, i, killerId);
            Touch();
            return true;
        }

        /// <summary>直接扣血（热更层的正式伤害入口：例如地点已载入时其它系统对具名敌人造成的伤害）。事件照常产生。</summary>
        public bool Damage(int id, float amount, int attackerId)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !_d.IsAlive(i))
            {
                return false;
            }
            CombatLogic.DamageUnit(ref _d, i, amount, _d.SlotOf(attackerId));
            Touch();
            return true;
        }

        public bool Heal(int id, float amount, int healerId)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !_d.IsAlive(i))
            {
                return false;
            }
            CombatLogic.Heal(ref _d, i, amount, _d.SlotOf(healerId));
            return true;
        }

        // ─────────────────────────────── 命令 ───────────────────────────────

        /// <summary>下达命令。Guard 传 NaN 位置表示“守在当前位置”。<paramref name="pending"/>：暂停中下达（UI 显示“已排队”，第一次执行时清掉）。</summary>
        public bool IssueCommand(int id, CombatCommandKind kind, double2 pos, int targetId, float arrive, float attackRange, float attackCooldown, bool pending)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || !_d.IsAlive(i))
            {
                return false;
            }
            if (kind == CombatCommandKind.Guard && (double.IsNaN(pos.x) || double.IsNaN(pos.y)))
            {
                pos = _d.Pos[i];
            }
            // 移动中改目的地：新请求仍按固定步采纳，等待时沿旧路线继续走。
            bool keepRoute = _d.Config.NavEnabled != 0 && _d.RouteLen[i] > 0
                && IsNavMove(_d.Cmd[i].Kind) && IsNavMove(kind);
            _d.Cmd[i] = new CombatCommand
            {
                Kind = kind,
                Target = targetId,
                Pos = pos,
                Arrive = arrive,
                AttackRange = attackRange,
                AttackCooldown = attackCooldown,
                AtkCd = 0f,
                ProgTimer = _d.Config.ProgressInterval,
                HasLast = 0,
                Stuck = 0,
            };
            _d.Set(i, CombatUnitFlags.PendingCommand, pending);
            ResetNav(i, keepRoute);
            // EMG2-RULE-01（FGR-EMG-088 / B08）：玩家显式的移动 / 攻击移动路线穿过对这台机器有害的斑块——路线不改写，下令时发一次警告级事件（不做智能延续）
            if ((kind == CombatCommandKind.Move || kind == CombatCommandKind.Attack) && _d.Faction[i] == (byte)CombatFaction.Player)
            {
                double2 to = kind == CombatCommandKind.Attack && _d.SlotOf(targetId) >= 0 ? _d.Pos[_d.SlotOf(targetId)] : pos;
                double len = math.distance(_d.Pos[i], to);
                if (kind == CombatCommandKind.Attack && attackRange > 0f && len > 1e-6)
                {
                    // 攻击移动走到射程就停：只判断“本机 → 离目标还差一个射程”那一段，目标站在火后面但已在射程内时不误报
                    to = _d.Pos[i] + (to - _d.Pos[i]) * (math.max(0.0, len - attackRange) / len);
                }
                int hz = math.distance(_d.Pos[i], to) > 1e-6 ? CombatLogic.EmgPathHazard(ref _d, i, _d.Pos[i], to) : -1;
                if (hz >= 0)
                {
                    CombatZone z = _d.Patches[hz];
                    EmgScalars es = _d.EmgS[0];
                    es.AvoidWarnings++;
                    _d.EmgS[0] = es;
                    CombatLogic.Gameplay(ref _d, CombatEventKind.HazardPath, i, 0, z.Radius, 0f, z.Pos, z.Matter, 0);
                }
            }
            return true;
        }

        private static bool IsNavMove(CombatCommandKind kind) => kind == CombatCommandKind.Move
            || kind == CombatCommandKind.WorkMove || kind == CombatCommandKind.Retreat || kind == CombatCommandKind.Guard;

        public bool ClearCommand(int id)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return false;
            }
            bool had = _d.Cmd[i].Kind != CombatCommandKind.None;
            _d.Cmd[i] = default;
            if (_d.Behavior[i] != (byte)CombatBehavior.Raider)
            {
                ResetNav(i);
            }
            _d.Set(i, CombatUnitFlags.PendingCommand, false);
            return had;
        }

        public bool TryGetCommand(int id, out CombatCommand cmd)
        {
            int i = _d.SlotOf(id);
            if (i < 0 || _d.Cmd[i].Kind == CombatCommandKind.None)
            {
                cmd = default;
                return false;
            }
            cmd = _d.Cmd[i];
            return true;
        }

        // ─────────────────────────────── 即时开火与查询 ───────────────────────────────

        /// <summary>一次开火尝试（编队攻击以外的正式入口：直控点击；蓄力读法要等蓄满，见 <see cref="CombatLogic.FireDirect"/>）。<paramref name="now"/> = 当前游戏秒。</summary>
        public CombatFireResult FireAt(int attackerId, int targetId, double now)
        {
            CombatScalars s = _d.Scalars[0];
            s.Time = now;
            s.Revision++;
            _d.Scalars[0] = s;
            return CombatLogic.FireDirect(ref _d, _d.SlotOf(attackerId), _d.SlotOf(targetId));
        }

        /// <summary>瞄准锥内按槽位顺序第一个存活的指定阵营单位（Demo TryFindEnemyInAim：返回第一个满足条件的，不是最近的）。</summary>
        public int FindFirstInCone(double2 origin, float2 aimDir, float range, float halfAngleDeg, CombatFaction faction)
        {
            if (math.lengthsq(aimDir) < 1e-6f)
            {
                return 0;
            }
            float2 dir = math.normalize(aimDir);
            float cosHalf = math.cos(math.radians(halfAngleDeg));
            for (int i = 0; i < _d.Count; i++)
            {
                if (!_d.IsAlive(i) || _d.Faction[i] != (byte)faction || !CombatLogic.IsTargetableForFoe(ref _d, i) || _d.Has(i, CombatUnitFlags.Stealthed) || _d.Has(i, CombatUnitFlags.AreaOnly))
                {
                    continue;
                }
                double2 to = _d.Pos[i] - origin;
                double dist = math.length(to);
                if (dist > range || dist < 0.01)
                {
                    continue;
                }
                if (math.dot(dir, (float2)(to / dist)) >= cosHalf)
                {
                    return _d.Id[i];
                }
            }
            return 0;
        }

        /// <summary>离某点最近的存活指定阵营单位（半径内；并列取槽位靠后者，同 Demo 点选）。0 = 没有。</summary>
        public int FindNearest(double2 point, float radius, CombatFaction faction)
        {
            int best = -1;
            double bestDist = radius;
            for (int i = 0; i < _d.Count; i++)
            {
                if (!_d.IsAlive(i) || _d.Faction[i] != (byte)faction || !CombatLogic.IsTargetableForFoe(ref _d, i) || _d.Has(i, CombatUnitFlags.Stealthed) || _d.Has(i, CombatUnitFlags.AreaOnly))
                {
                    continue;
                }
                double dist = math.distance(point, _d.Pos[i]);
                if (dist <= bestDist)
                {
                    bestDist = dist;
                    best = i;
                }
            }
            return best >= 0 ? _d.Id[best] : 0;
        }

        public int CountAlive(CombatFaction faction)
        {
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Faction[i] == (byte)faction)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>FG5-RND-03（FGR-RND-032“各标签的覆盖率”）：指定阵营的存活、可选中单位里，身上挂着每个状态位的各有几个（<paramref name="perBit"/> 长度 ≥ 32，先清零）。
        /// 返回参与统计的单位数。逐单位扫描只在内核（AOT）里做，热更层按采样间隔调用一次。</summary>
        public int CountStatusBits(CombatFaction faction, int[] perBit)
        {
            if (perBit == null || perBit.Length < 32)
            {
                return 0;
            }
            System.Array.Clear(perBit, 0, 32);
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (!_d.IsAlive(i) || _d.Faction[i] != (byte)faction || !_d.Has(i, CombatUnitFlags.Targetable))
                {
                    continue;
                }
                n++;
                uint m = _d.Status[i];
                while (m != 0u)
                {
                    int b = math.tzcnt(m);
                    m &= m - 1u;
                    perBit[b]++;
                }
            }
            return n;
        }

        public int CountAlive(CombatFaction faction, CombatUnitKind kind)
        {
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Faction[i] == (byte)faction && _d.Kind[i] == (byte)kind)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>是否有存活的指定阵营、种类的单位越过了 y 线（铸造前哨“越线触发首领战”）。</summary>
        public bool AnyAliveBeyondY(CombatFaction faction, CombatUnitKind kind, double y)
        {
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Faction[i] == (byte)faction && _d.Kind[i] == (byte)kind && _d.Pos[i].y > y)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>指定阵营、种类的存活单位的位置重心（没有返回 false）。</summary>
        public bool TryCentroid(CombatFaction faction, CombatUnitKind kind, out double2 centroid)
        {
            double2 sum = double2.zero;
            int n = 0;
            for (int i = 0; i < _d.Count; i++)
            {
                if (_d.IsAlive(i) && _d.Faction[i] == (byte)faction && _d.Kind[i] == (byte)kind)
                {
                    sum += _d.Pos[i];
                    n++;
                }
            }
            centroid = n > 0 ? sum / n : double2.zero;
            return n > 0;
        }

        public bool LineOfSight(double2 from, double2 to) => CombatLogic.LineOfSight(ref _d, from, to);

        /// <summary>按模拟步里同一套规则（空间网格 + 比较规则）为单位 <paramref name="id"/> 选目标（自检用来与暴力扫描对照）。返回目标单位 ID，0 = 没有。</summary>
        public int QueryTarget(int id, float range, bool needsLos, CombatTargetMode mode)
        {
            int i = _d.SlotOf(id);
            if (i < 0)
            {
                return 0;
            }
            var grid = new CombatGrid(_d.Config.GridCell);
            grid.Build(ref _d);
            int t = CombatLogic.FindTarget(ref _d, ref grid, i, range, needsLos, mode);
            grid.Dispose();
            return t >= 0 ? _d.Id[t] : 0;
        }

        // ─────────────────────────────── 步 ───────────────────────────────

        private static readonly System.Diagnostics.Stopwatch Watch = new System.Diagnostics.Stopwatch();

        /// <summary>一个固定步。<paramref name="time"/> = 这一步开始时的游戏秒（统一时钟）。</summary>
        public void Step(float dt, double time)
        {
            if (!_d.IsCreated || dt <= 0f)
            {
                return;
            }
            long t0 = Watch.ElapsedTicks;
            Watch.Start();
            // FG6-DEF-05：攻城剧场维护（格子缓存与流场按本步之前的变化增量更新、补算需要的流场）在内核一步之前，单独计时（流场更新 ≤ 4 ms 的证据）。
            MaintainSiege();
            EmgDirtyRetire(); // EMG1-CHAIN-01：脏列表只含本步（及上一步之后的即时调用）的变化
            if (_actOn)
            {
                SyncInstrActivation(); // EMG1-FUZZ-01：只在模糊测试器打开计数时
            }
            var job = new CombatStepJob { D = _d, Dt = dt, Time = time };
            job.Run();
            EmgDirtyPublish();
            Watch.Stop();
            LastStepMs = (Watch.ElapsedTicks - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        // ─────────────────────────────── 信号覆盖（FG1-SIG-07）───────────────────────────────

        private NativeList<float3> _coverageSources;
        private NativeList<int2> _coverageChanges;
        private NativeList<float3> _coverageNoise;

        /// <summary>
        /// FG1-SIG-07（FGR-SIG-053）：按热更层给出的“与归还核心连通的覆盖圆”（x, y = 圆心格坐标，z = 半径格数）评估每台己方机器在不在覆盖里，
        /// 写 <see cref="CombatUnitFlags.OutOfCoverage"/>；状态变了的机器追加到 <paramref name="changes"/>（x = 单位 ID，y = 1 回到覆盖 / 0 走出覆盖）。
        /// 逐单位 O(机器数 × 覆盖源数) 在 Burst 作业里做（CLAUDE.md 架构 4：逐单位 O(N) 只在 AOT）；世界模拟按游戏时间定期调用，与是否被观察无关。
        /// 已阵亡的单位不评估（保持原标志）。返回变化条数。
        /// </summary>
        public int EvaluateCoverage(IReadOnlyList<float3> sources, List<int2> changes) => EvaluateCoverage(sources, changes, null, 1f);

        /// <summary>
        /// FG9-FAC-01（静默危害“电磁噪声”：噪声区内信号覆盖 -30%）：同上，另给噪声圆（x, y, 半径）——机器在任一噪声圆里时，每个覆盖源的有效半径 × <paramref name="noiseMult"/>。
        /// 与热更层的单点采样同一口径（SignalCoverageService.Sample）。
        /// </summary>
        public int EvaluateCoverage(IReadOnlyList<float3> sources, List<int2> changes, IReadOnlyList<float3> noise, float noiseMult)
        {
            changes?.Clear();
            if (!_d.IsCreated)
            {
                return 0;
            }
            if (!_coverageSources.IsCreated)
            {
                _coverageSources = new NativeList<float3>(16, Allocator.Persistent);
                _coverageChanges = new NativeList<int2>(16, Allocator.Persistent);
                _coverageNoise = new NativeList<float3>(8, Allocator.Persistent);
            }
            _coverageNoise.Clear();
            if (noise != null)
            {
                for (int i = 0; i < noise.Count; i++)
                {
                    _coverageNoise.Add(noise[i]);
                }
            }
            _coverageSources.Clear();
            if (sources != null)
            {
                for (int i = 0; i < sources.Count; i++)
                {
                    _coverageSources.Add(sources[i]);
                }
            }
            _coverageChanges.Clear();
            var job = new CombatCoverageJob { D = _d, Sources = _coverageSources, Changes = _coverageChanges, Noise = _coverageNoise, NoiseMult = noiseMult };
            job.Run();
            int n = _coverageChanges.Length;
            if (changes != null)
            {
                for (int i = 0; i < n; i++)
                {
                    changes.Add(_coverageChanges[i]);
                }
            }
            return n;
        }

        /// <summary>FG1-SIG-07：这台单位是否被标为在信号覆盖之外（最近一次 <see cref="EvaluateCoverage"/> 的结果）。</summary>
        public bool IsOutOfCoverage(int id)
        {
            int slot = _d.SlotOf(id);
            return slot >= 0 && _d.Has(slot, CombatUnitFlags.OutOfCoverage);
        }

        private void DisposeCoverage()
        {
            if (_coverageSources.IsCreated)
            {
                _coverageSources.Dispose();
            }
            if (_coverageChanges.IsCreated)
            {
                _coverageChanges.Dispose();
            }
            if (_coverageNoise.IsCreated)
            {
                _coverageNoise.Dispose();
            }
        }

        // ─────────────────────────────── 事件 ───────────────────────────────

        /// <summary>取走至多 <paramref name="max"/> 条玩法事件（按发生顺序）。剩下的留在队列里（下一步再取；进存档）。
        /// 返回的数组是内部缓冲，只在下一次调用前有效。</summary>
        public CombatEvent[] DrainGameplay(int max, out int count)
        {
            int n = math.min(math.max(0, max), _d.Gameplay.Length);
            if (_drainBuffer.Length < n)
            {
                _drainBuffer = new CombatEvent[math.max(n, _drainBuffer.Length * 2)];
            }
            for (int i = 0; i < n; i++)
            {
                _drainBuffer[i] = _d.Gameplay[i];
            }
            if (n > 0)
            {
                _d.Gameplay.RemoveRange(0, n);
            }
            if (_d.Gameplay.Length > 0)
            {
                CombatCounters c = _d.Counters[0];
                c.GameplayEventsDeferred += _d.Gameplay.Length;
                _d.Counters[0] = c;
            }
            count = n;
            return _drainBuffer;
        }

        /// <summary>本批提示事件（只读视图，<see cref="ClearCues"/> 前有效）。</summary>
        public NativeArray<CombatEvent> Cues => _d.Cues.AsArray();

        public void ClearCues()
        {
            _d.Cues.Clear();
            CombatScalars s = _d.Scalars[0];
            s.CuesThisStep = 0;
            _d.Scalars[0] = s;
        }

        private void Touch()
        {
            CombatScalars s = _d.Scalars[0];
            s.Revision++;
            _d.Scalars[0] = s;
        }

        // ─────────────────────────────── FG2-FW-02 读法查询 ───────────────────────────────

        public bool TryGetZone(int index, out CombatZone zone)
        {
            if (index >= 0 && index < _d.Zones.Length)
            {
                zone = _d.Zones[index];
                return true;
            }
            // EMG2-MAT-02：下标落在区域之后 = 第 (index − 区域数) 块活着的迁入斑块（按槽位顺序；带着区域载荷，读法与区域相同）
            int k = index - _d.Zones.Length;
            for (int i = 0; k >= 0 && i < _d.Patches.Length; i++)
            {
                if (CombatLogic.IsLegacy(_d.Patches[i]) && k-- == 0)
                {
                    zone = _d.Patches[i];
                    return true;
                }
            }
            zone = default;
            return false;
        }

        public bool TryGetDrone(int index, out CombatDrone drone)
        {
            if (index < 0 || index >= _d.Drones.Length)
            {
                drone = default;
                return false;
            }
            drone = _d.Drones[index];
            return true;
        }

        /// <summary>FG5-RND-03：只读取一发在飞弹体（自检核对场地边界）。</summary>
        public bool TryGetProjectile(int index, out CombatProjectile projectile)
        {
            if (index < 0 || index >= _d.Projectiles.Length)
            {
                projectile = default;
                return false;
            }
            projectile = _d.Projectiles[index];
            return true;
        }

        // ─────────────────────────────── FG6-DEF-02 护盾与场地 ───────────────────────────────

        public int ShieldCount => _d.Shields.Length;

        /// <summary>登记或更新一座护盾（按 <paramref name="extKey"/> 找；没有就追加，满了返回 false）。不改累计读数（吸收量 / 次数 / 耗尽次数）。</summary>
        public bool SetShield(int extKey, CombatFaction faction, double2 pos, float radius, float hp, float maxHp, bool active, float regenPerSec)
        {
            if (extKey <= 0 || !IsFinite(pos) || !(radius >= 0f) || float.IsNaN(hp) || !(maxHp > 0f))
            {
                return false;
            }
            int at = ShieldIndexOf(extKey);
            CombatShield sh = at >= 0 ? _d.Shields[at] : new CombatShield { ExtKey = extKey };
            sh.Faction = faction;
            sh.Pos = pos;
            sh.Radius = radius;
            sh.MaxHp = maxHp;
            sh.Hp = math.clamp(hp, 0f, maxHp);
            sh.Active = (byte)(active ? 1 : 0);
            sh.RegenPerSec = math.max(0f, regenPerSec);
            if (at >= 0)
            {
                _d.Shields[at] = sh;
            }
            else
            {
                if (_d.Shields.Length >= CombatConst.MaxShields)
                {
                    return false;
                }
                _d.Shields.Add(sh);
            }
            Touch();
            return true;
        }

        public bool RemoveShield(int extKey)
        {
            int at = ShieldIndexOf(extKey);
            if (at < 0)
            {
                return false;
            }
            _d.Shields.RemoveAt(at); // 保持其余顺序（确定性）
            Touch();
            return true;
        }

        public bool TryGetShield(int extKey, out CombatShield shield)
        {
            int at = ShieldIndexOf(extKey);
            shield = at >= 0 ? _d.Shields[at] : default;
            return at >= 0;
        }

        public CombatShield ShieldAt(int index) => index >= 0 && index < _d.Shields.Length ? _d.Shields[index] : default;

        private int ShieldIndexOf(int extKey)
        {
            for (int i = 0; i < _d.Shields.Length; i++)
            {
                if (_d.Shields[i].ExtKey == extKey)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>FG6-DEF-02（FGR-DEF-013）：铺一块不属于任何单位的场地（陷阱发射器）。与读法区域同一套结算与上限。</summary>
        public bool SpawnFieldZone(CombatFaction faction, double2 pos, float radius, float seconds, float dps, uint statusMask, float statusSeconds,
            float statusDps, float slow, float vuln, CombatZoneLook look = CombatZoneLook.Pool)
        {
            if (!IsFinite(pos))
            {
                return false;
            }
            bool ok = CombatLogic.SpawnFieldZone(ref _d, faction, pos, radius, seconds, dps, statusMask, statusSeconds, statusDps, slow, vuln, look);
            if (ok)
            {
                Touch();
            }
            return ok;
        }

        // ─────────────────────────────── FG6-LOG-10 管线泄漏液洼 ───────────────────────────────

        /// <summary>FG6-LOG-10（FGR-LOG-046）：登记或更新一块液洼（热更层的液洼记录 → 内核区域；还没反应的那块就地改位置 / 半径 / 标签，节拍相位不变）。
        /// 同编号已经反应成残留区域时不动并返回 false。</summary>
        public bool UpsertLeakZone(int leakId, double2 pos, float radius, uint statusMask, byte matter = 0)
        {
            if (!IsFinite(pos) || float.IsNaN(radius) || float.IsInfinity(radius))
            {
                return false;
            }
            // EMG2-MAT-02：matter = 流体对应的物质码（水 / 油 / 冷却液 / 酸，FG19B §1.5；0 = 按标签映射）；斑块层开着时液洼是世界源斑块
            bool ok = CombatLogic.UpsertLeakZone(ref _d, leakId, pos, radius, statusMask, matter);
            if (ok)
            {
                Touch();
            }
            return ok;
        }

        /// <summary>移除一块液洼（含已反应的残留区域）。返回移除的区域数。</summary>
        public int RemoveLeakZone(int leakId)
        {
            int n = leakId > 0 ? CombatLogic.RemoveLeakZone(ref _d, leakId) : 0;
            if (n > 0)
            {
                Touch();
            }
            return n;
        }

        /// <summary>编号为 <paramref name="leakId"/> 的液洼区域（还没反应或已反应、未到期）。</summary>
        public bool TryGetLeakZone(int leakId, out CombatZone zone)
        {
            int owner = -leakId;
            for (int i = 0; leakId > 0 && i < _d.Patches.Length; i++)
            {
                CombatZone pz = _d.Patches[i];
                if (CombatLogic.IsLegacy(pz) && pz.Kind == CombatConst.ZoneKindLeak && pz.Owner == owner)
                {
                    zone = pz; // EMG2-MAT-02：迁入斑块的液洼
                    return true;
                }
            }
            for (int z = 0; leakId > 0 && z < _d.Zones.Length; z++)
            {
                CombatZone zn = _d.Zones[z];
                if (zn.Kind == CombatConst.ZoneKindLeak && zn.Owner == owner)
                {
                    zone = zn;
                    return true;
                }
            }
            zone = default;
            return false;
        }

        /// <summary>此刻内核里的液洼区域数（含已反应的残留）。</summary>
        public int LeakZoneCount
        {
            get
            {
                int n = CountZonesOfKind(CombatConst.ZoneKindLeak); // EMG2-MAT-02：含迁入斑块
                return n;
            }
        }

        /// <summary>取走液洼整片反应的记录（x = 液洼编号，y = 反应规则下标），按发生先后。热更层每步调用。</summary>
        public int DrainLeakReactions(List<int2> into)
        {
            into?.Clear();
            int n = _d.LeakReactions.Length;
            for (int k = 0; k < n; k++)
            {
                into?.Add(_d.LeakReactions[k]);
            }
            _d.LeakReactions.Clear();
            return n;
        }

        public bool TryGetEcho(int index, out CombatEcho echo)
        {
            if (index < 0 || index >= _d.Echoes.Length)
            {
                echo = default;
                return false;
            }
            echo = _d.Echoes[index];
            return true;
        }

        /// <summary>单位此刻身上的状态标签（已到期的返回 0）与各效果。</summary>
        public bool TryGetStatus(int id, out uint mask, out double until, out float dps, out float slow, out float vuln)
        {
            int slot = _d.SlotOf(id);
            mask = 0u;
            until = 0;
            dps = slow = vuln = 0f;
            if (slot < 0)
            {
                return false;
            }
            if (_d.StatusActive(slot, _d.Scalars[0].Time))
            {
                mask = _d.Status[slot];
                until = _d.StatusUntil[slot];
                dps = _d.StatusDps[slot];
                slow = _d.StatusSlow[slot];
                vuln = _d.StatusVuln[slot];
            }
            return true;
        }

        /// <summary>测试 / 读档修复用：直接给单位挂状态（与读法挂的是同一条规则）。<paramref name="hit"/> = 带这些标签的这一击伤害
        /// （默认 0 = 纯挂状态：只靠倍率的反应不结算，见 CombatLogic.ApplyStatus；本身不扣血）。</summary>
        public bool ApplyStatus(int id, uint mask, float seconds, float dps, float slow, float vuln, int sourceId, float hit = 0f)
        {
            int slot = _d.SlotOf(id);
            if (slot < 0)
            {
                return false;
            }
            CombatLogic.ApplyStatus(ref _d, slot, mask, seconds, dps, slow, vuln, _d.SlotOf(sourceId), hit);
            return true;
        }

        // ─────────────────────────────── FG2-FW-03 反应与叠层 ───────────────────────────────

        /// <summary>登记本地点的具名标签反应规则（热更层按 fg.TbReaction 的 priority 排好序；最多 <see cref="CombatConst.MaxReactions"/> 条，多出的丢弃并返回 false）。
        /// 规则是内容不是状态：不进快照，读档后沿用当前登记的。</summary>
        public bool SetReactionRules(CombatReactionRule[] rules)
        {
            // 已有的触发次数 / 伤害按反应的稳定键挪到新下标（表里 priority 顺序改了、表重载了，计数仍记在同一条反应上）。
            int n = CombatConst.MaxReactions;
            var keys = new int[n];
            var counts = new int[n];
            var dmgs = new float[n];
            for (int i = 0; i < n; i++)
            {
                keys[i] = _d.ReactionKey[i];
                counts[i] = _d.ReactionCount[i];
                dmgs[i] = _d.ReactionDamage[i];
            }
            _d.Reactions.Clear();
            if (rules != null)
            {
                for (int i = 0; i < rules.Length && i < CombatConst.MaxReactions; i++)
                {
                    _d.Reactions.Add(rules[i]);
                }
            }
            RemapReactionCounters(ref _d, keys, counts, dmgs, n);
            MergeOrphanCounts(ref _d);
            // FG2-FW-04：规则下标变了，按下标记的进给（最后位置 / 出手者 / 目标 / 敌方身上的反应伤害）清零，热更层按新的纪元重取基线。
            for (int i = 0; i < n; i++)
            {
                _d.ReactionLastPos[i] = double2.zero;
                _d.ReactionLastSource[i] = 0;
                _d.ReactionLastTarget[i] = 0;
                _d.ReactionHostileDamage[i] = 0;
            }
            FeedEpoch++;
            return rules == null || rules.Length <= CombatConst.MaxReactions;
        }

        // ─────────────────────────────── FG2-FW-04 反馈与伤害归因进给 ───────────────────────────────

        /// <summary>进给纪元：读档成功、重新登记反应规则时 +1。进给数组不进快照，热更层看到纪元变了就把当前值当新基线（不把读档前后的差当成新触发）。</summary>
        public int FeedEpoch { get; private set; }

        /// <summary>第 <paramref name="index"/> 条反应最后一次触发的位置 / 出手者单位 ID / 目标单位 ID。</summary>
        public double2 ReactionLastPosOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionLastPos[index] : double2.zero;

        public int ReactionLastSourceOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionLastSource[index] : 0;

        public int ReactionLastTargetOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionLastTarget[index] : 0;

        /// <summary>第 <paramref name="index"/> 条反应打在敌对阵营身上的累计额外伤害（伤害归因的分子；不进快照）。</summary>
        public double ReactionHostileDamageOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionHostileDamage[index] : 0;

        /// <summary>敌对阵营累计受到的伤害（精确值；伤害归因的分母；不进快照）。</summary>
        public double DamageDealtToHostile => _d.DamageDealtHostile[0];

        /// <summary>读法进给（<see cref="CombatConst.ReadingFeedZone"/> / Echo / Drone）：累计次数、最后的位置与出手者单位 ID。</summary>
        public long ReadingFeedCountOf(int kind) => kind >= 0 && kind < CombatConst.ReadingFeedKinds ? _d.ReadingFeedCount[kind] : 0;

        public double2 ReadingFeedPosOf(int kind) => kind >= 0 && kind < CombatConst.ReadingFeedKinds ? _d.ReadingFeedPos[kind] : double2.zero;

        public int ReadingFeedOwnerOf(int kind) => kind >= 0 && kind < CombatConst.ReadingFeedKinds ? _d.ReadingFeedOwner[kind] : 0;

        /// <summary>FG2-FW-04（DEBT-FG2FW03-02）：单位身上某个状态位还剩多少游戏秒（没挂 / 已到期 = 0）。悬停读数逐标签显示。</summary>
        public double StatusBitSecondsLeft(int id, int bit)
        {
            int slot = _d.SlotOf(id);
            double now = _d.Scalars[0].Time;
            if (slot < 0 || bit < 0 || bit > 31 || !_d.StatusActive(slot, now) || (_d.Status[slot] & (1u << bit)) == 0u)
            {
                return 0;
            }
            return math.max(0, _d.StatusBitUntil[slot * CombatConst.StatusBitStride + bit] - now);
        }

        /// <summary>快照里每条反应计数占的字节数（稳定键 int + 次数 int + 伤害 float；自检改坏值时按它算偏移）。</summary>
        public const int ReactionCounterEntryBytes = 12;

        /// <summary>快照反应计数块条数的合理上限（超出视为坏值）。</summary>
        private const int MaxSnapshotReactionEntries = 4096;

        /// <summary>把一组（键, 次数, 伤害）按 <paramref name="d"/> 当前登记的规则放进计数槽：有键的按键找，无键（0）的按同一下标；
        /// 没有登记规则时原样放（规则稍后登记时再按键挪）。当前规则里没有的反应，计数丢弃。</summary>
        private static void RemapReactionCounters(ref CombatData d, int[] keys, int[] counts, float[] dmgs, int n)
        {
            OrphanCounts.Clear(); // 上一次读档中途失败留下的暂存不带进这一次
            int max = CombatConst.MaxReactions;
            for (int i = 0; i < max; i++)
            {
                d.ReactionKey[i] = 0;
                d.ReactionCount[i] = 0;
                d.ReactionDamage[i] = 0f;
            }
            int rules = d.Reactions.Length;
            if (rules == 0)
            {
                for (int j = 0; j < n && j < max; j++)
                {
                    d.ReactionKey[j] = keys[j];
                    d.ReactionCount[j] = counts[j];
                    d.ReactionDamage[j] = dmgs[j];
                    if (keys[j] != 0 && counts[j] > 0)
                    {
                        OrphanCounts.Add(new int2(keys[j], counts[j])); // EMG2-REACT-02：16 条撤完后表恒为空，旧档计数同样按键并进涌现计数（MergeOrphanCounts 并入后清槽）
                    }
                }
                return;
            }
            for (int i = 0; i < rules && i < max; i++)
            {
                int key = d.Reactions[i].Key;
                d.ReactionKey[i] = key;
                int src = -1;
                if (key != 0)
                {
                    for (int j = 0; j < n; j++)
                    {
                        if (keys[j] == key)
                        {
                            src = j;
                            break;
                        }
                    }
                }
                else if (i < n && keys[i] == 0)
                {
                    src = i;
                }
                if (src >= 0)
                {
                    d.ReactionCount[i] = counts[src];
                    d.ReactionDamage[i] = dmgs[src];
                }
            }
            // EMG2-REACT-01（ADR ⑥“计数数组 32 → 256 按 Key 挪位”）：已从旧标签反应表撤下、改走通道规则的反应（同一 StableKey），旧计数记下来并进涌现可靠计数（按键，见 MergeOrphanCounts）。
            for (int j = 0; j < n; j++)
            {
                if (keys[j] == 0 || counts[j] <= 0)
                {
                    continue;
                }
                bool kept = false;
                for (int i = 0; i < rules && i < max && !kept; i++)
                {
                    kept = d.Reactions[i].Key == keys[j];
                }
                if (!kept)
                {
                    OrphanCounts.Add(new int2(keys[j], counts[j]));
                }
            }
        }

        /// <summary>EMG2-REACT-01：旧表里有、新旧表都没有登记的键的计数（读档 / 换表时暂存，提交时并进 <see cref="CombatData.EmgRuleCount"/>）。只在主线程读档 / 登记规则时用。</summary>
        private static readonly System.Collections.Generic.List<int2> OrphanCounts = new System.Collections.Generic.List<int2>();

        /// <summary>把暂存的旧计数按稳定键加进涌现可靠计数槽（256 槽，按键开放寻址；与规则结算同一个槽位函数），然后清空。</summary>
        private static void MergeOrphanCounts(ref CombatData d)
        {
            foreach (int2 o in OrphanCounts)
            {
                int slot = CombatLogic.EmgRuleSlot(ref d, o.x);
                if (slot >= 0)
                {
                    d.EmgRuleCount[slot] = d.EmgRuleCount[slot] + o.y;
                    for (int i = 0; i < CombatConst.MaxReactions; i++)
                    {
                        if (d.ReactionKey[i] == o.x)
                        {
                            d.ReactionKey[i] = 0; // 空表时计数暂留在这一格：并入后清掉，再次换表不重复并入
                            d.ReactionCount[i] = 0;
                            d.ReactionDamage[i] = 0f;
                        }
                    }
                }
            }
            OrphanCounts.Clear();
        }

        /// <summary>登记每个状态位的效果（32 格，fg.TbStatusTag 的 effect / amount）。</summary>
        public void SetStatusFx(CombatStatusFx[] fx)
        {
            for (int b = 0; b < 32; b++)
            {
                _d.StatusFx[b] = fx != null && b < fx.Length ? fx[b] : default;
            }
        }

        public int ReactionRuleCount => _d.Reactions.Length;

        public CombatReactionRule ReactionRule(int index) => index >= 0 && index < _d.Reactions.Length ? _d.Reactions[index] : default;

        public CombatStatusFx StatusFxOf(int bit) => bit >= 0 && bit < 32 ? _d.StatusFx[bit] : default;

        /// <summary>第 <paramref name="index"/> 条反应累计触发次数 / 反应额外伤害（进存档）。</summary>
        public int ReactionCountOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionCount[index] : 0;

        public float ReactionDamageOf(int index) => index >= 0 && index < CombatConst.MaxReactions ? _d.ReactionDamage[index] : 0f;

        /// <summary>单位身上某个状态位此刻的叠层数（没有 / 已到期 = 0）。</summary>
        public int StatusStacksOf(int id, int bit)
        {
            int slot = _d.SlotOf(id);
            if (slot < 0 || bit < 0 || bit > 30 || !_d.StatusActive(slot, _d.Scalars[0].Time) || (_d.Status[slot] & (1u << bit)) == 0u)
            {
                return 0;
            }
            return (int)((_d.StatusStacks[slot] >> (bit * 2)) & 3UL);
        }

        /// <summary>离 <paramref name="pos"/> 最近、在 <paramref name="radius"/>（另加单位半径）内的活单位 ID（悬停读数用）；<paramref name="withStatus"/> 时只找身上有标签的。没有返回 0。O(单位数)，在 AOT 内核里。</summary>
        public int PickUnit(double2 pos, float radius, bool withStatus) => PickUnit(pos, radius, withStatus, false);

        /// <summary>
        /// 同上；<paramref name="skipHidden"/> 时跳过玩家看不见的非己方单位：静默潜伏（<see cref="CombatUnitFlags.Stealthed"/>，“直控点击都选不中”）
        /// 与不可选中（没有 <see cref="CombatUnitFlags.Targetable"/>，例如藏身 / 休眠阶段的首领本体）。悬停读数用（FG9-UX-01：看到它才算遭遇）。
        /// </summary>
        public int PickUnit(double2 pos, float radius, bool withStatus, bool skipHidden)
        {
            double now = _d.Scalars[0].Time;
            int best = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < _d.Count; i++)
            {
                if (!_d.IsAlive(i))
                {
                    continue;
                }
                if (skipHidden && _d.Faction[i] != (byte)CombatFaction.Player
                    && (_d.Has(i, CombatUnitFlags.Stealthed) || !_d.Has(i, CombatUnitFlags.Targetable)))
                {
                    continue;
                }
                if (withStatus && (!_d.StatusActive(i, now) || (_d.Status[i] & ~CombatConst.StatusBitZoneSlow) == 0u))
                {
                    continue;
                }
                double dist = math.distance(_d.Pos[i], pos);
                if (dist > radius + _d.Radius[i] || dist >= bestDist)
                {
                    continue;
                }
                bestDist = dist;
                best = _d.Id[i];
            }
            return best;
        }

        /// <summary>FGR-FW-031 头顶状态标签图标的实例化缓冲（Burst）：每个带标签的活单位按位序排出前 <paramref name="maxPerUnit"/> 个图标，
        /// 摆在单位上方一排。<paramref name="visuals"/> 32 格：x = 形状序号（&lt;0 = 这一位不画），y = 打包颜色 0xRRGGBB。</summary>
        public void PrepareStatusIcons(NativeList<CombatInstance> icons, NativeArray<float2> visuals, double2 origin, int maxPerUnit, float iconSize)
        {
            var job = new CombatStatusIconJob { D = _d, Icons = icons, Visuals = visuals, Origin = origin, MaxPerUnit = math.max(1, maxPerUnit), Size = iconSize };
            job.Run();
        }

        /// <summary>这台单位当前挂着几架无人机。</summary>
        public int DronesOf(int ownerId)
        {
            int n = 0;
            for (int q = 0; q < _d.Drones.Length; q++)
            {
                if (_d.Drones[q].Owner == ownerId)
                {
                    n++;
                }
            }
            return n;
        }

        /// <summary>FG2-FW-02：区域与无人机的实例化渲染缓冲（Burst）：区域 = 半径圆片（外圈是剩余时间），无人机 = 小圆片。</summary>
        public void PrepareEffects(NativeList<CombatInstance> effects, double2 origin)
        {
            var none = new NativeArray<float2>(0, Allocator.TempJob);
            try
            {
                PrepareEffects(effects, origin, none);
            }
            finally
            {
                none.Dispose();
            }
        }

        /// <summary>FG2-VFX-02（DEBT-FG2FW02-02）：区域与无人机的实例（Burst）。<paramref name="statusVisuals"/> = 每个状态位的（图标形状, 打包颜色），
        /// 区域颜色取它挂的第一个有外观的状态位的颜色（与头顶图标同源，fg.TbStatusTag）；空数组 = 一律用阵营色。</summary>
        public void PrepareEffects(NativeList<CombatInstance> effects, double2 origin, NativeArray<float2> statusVisuals)
        {
            var job = new CombatEffectsRenderJob
            {
                D = _d,
                Effects = effects,
                Origin = origin,
                Visuals = statusVisuals,
                HidePitDiscs = CombatKernelPresentationFlags.PlHidePitDiscs ? (byte)1 : (byte)0,
                HideGroundPatches = CombatKernelPresentationFlags.PlHideGroundPatches ? (byte)1 : (byte)0,
            };
            job.Run();
        }

        // ─────────────────────────────── 渲染缓冲 ───────────────────────────────

        /// <summary>重填实例化渲染缓冲（Burst）：带 <see cref="CombatUnitFlags.Instanced"/> 的存活单位与全部弹体，坐标相对 <paramref name="origin"/>。</summary>
        public void PrepareRender(NativeList<CombatInstance> units, NativeList<CombatInstance> projectiles, double2 origin)
        {
            var job = new CombatRenderJob { D = _d, Units = units, Projectiles = projectiles, Origin = origin };
            job.Run();
        }

        // ─────────────────────────────── 哈希 ───────────────────────────────

        /// <summary>状态哈希（FNV-1a 64）：步数、每个单位的全部模拟状态、弹体、兴趣点、玩法事件队列。不含渲染插值起点与提示事件。</summary>
        public ulong StateHash()
        {
            ulong h = 14695981039346656037UL;
            CombatScalars s = _d.Scalars[0];
            Mix(ref h, s.Steps);
            Mix(ref h, s.NextId);
            for (int i = 0; i < _d.Count; i++)
            {
                Mix(ref h, _d.Id[i]);
                Mix(ref h, _d.ExtKey[i]);
                Mix(ref h, _d.Flags[i] & ~(uint)CombatUnitFlags.PendingCommand);
                Mix(ref h, _d.Behavior[i]);
                Mix(ref h, _d.Pos[i].x);
                Mix(ref h, _d.Pos[i].y);
                Mix(ref h, _d.Hp[i]);
                Mix(ref h, _d.MaxHp[i]);
                Mix(ref h, _d.Weapon[i]);
                Mix(ref h, _d.Heat[i]);
                Mix(ref h, _d.AimReadyAt[i]);
                Mix(ref h, _d.NextFireAt[i]);
                Mix(ref h, _d.Cycle[i]);
                Mix(ref h, _d.Secondary[i]);
                Mix(ref h, _d.MarkedUntil[i]);
                Mix(ref h, _d.BackHit[i]);
                Mix(ref h, _d.Status[i]);
                Mix(ref h, _d.StatusUntil[i]);
                Mix(ref h, _d.StatusDps[i]);
                Mix(ref h, _d.StatusSlow[i]);
                Mix(ref h, _d.StatusVuln[i]);
                Mix(ref h, (long)_d.StatusStacks[i]);
                // FG2-FW-04（格式 5）：已挂各位自己的到期时间（没挂的位不参与，残留的旧值不影响哈希）。
                uint hb = _d.Status[i];
                while (hb != 0u)
                {
                    int b = math.tzcnt(hb);
                    hb &= hb - 1u;
                    Mix(ref h, _d.StatusBitUntil[i * CombatConst.StatusBitStride + b]);
                }
                Mix(ref h, _d.StatusZoneSlow[i]); // FG2-FW-04 修复（格式 6）
                Mix(ref h, _d.Ammo[i]); // FG6-DEF-01（格式 9）
                Mix(ref h, _d.Armor[i].z); // FG6-DEF-01：炮塔朝向（转速转出来的，属于模拟状态）
                Mix(ref h, _d.Armor[i].w);
                CombatSilentUnit hsl = _d.Silent[i]; // FG9-FAC-01（格式 13）
                Mix(ref h, hsl.Deflect);
                Mix(ref h, hsl.Still);
                Mix(ref h, hsl.Reveal);
                Mix(ref h, hsl.DeflectT);
                Mix(ref h, hsl.SeverTarget);
                Mix(ref h, hsl.SeverT);
                CombatFoundryUnit hfu = _d.Foundry[i]; // FG9-FAC-02（格式 14）
                Mix(ref h, hfu.Salvo);
                Mix(ref h, hfu.Deploy);
                Mix(ref h, hfu.Charge);
                Mix(ref h, hfu.AirMode);
                Mix(ref h, hfu.MineState);
                Mix(ref h, hfu.SalvoT);
                Mix(ref h, hfu.SalvoLeft);
                Mix(ref h, hfu.SalvoTarget);
                Mix(ref h, hfu.DeployT);
                Mix(ref h, hfu.ChargeT);
                Mix(ref h, hfu.ChargeDir.x);
                Mix(ref h, hfu.ChargeDir.y);
                Mix(ref h, hfu.ChargeSeq);
                Mix(ref h, hfu.MineT);
                Mix(ref h, hfu.MineLife);
                Mix(ref h, hfu.LayT);
                // 修复轮：同样写进快照、会改变结算的字段（架炮锚点、一次冲锋只撞一次、每个布雷者的雷数上限、装填光环同步不叠加）。
                Mix(ref h, hfu.AnchorPos.x);
                Mix(ref h, hfu.AnchorPos.y);
                Mix(ref h, hfu.RamBy);
                Mix(ref h, hfu.RamSeq);
                Mix(ref h, hfu.MineOwner);
                Mix(ref h, hfu.BoostStep);
                CombatClarityUnit hcu = _d.Clarity[i]; // FG10-FAC-01（格式 15）
                Mix(ref h, hcu.Spray);
                Mix(ref h, hcu.Pivot);
                Mix(ref h, hcu.Fuse);
                Mix(ref h, hcu.Air);
                Mix(ref h, hcu.Pollute);
                Mix(ref h, hcu.SprayT);
                Mix(ref h, hcu.SprayDir.x);
                Mix(ref h, hcu.SprayDir.y);
                Mix(ref h, hcu.Anchor.x);
                Mix(ref h, hcu.Anchor.y);
                Mix(ref h, hcu.PivotAngle);
                Mix(ref h, hcu.PivotT);
                Mix(ref h, hcu.FuseT);
                Mix(ref h, hcu.TrailT);
                Mix(ref h, hcu.TrailLast.x);
                Mix(ref h, hcu.TrailLast.y);
                Mix(ref h, hcu.PolluteT);
                Mix(ref h, hcu.PolluteAt.x);
                Mix(ref h, hcu.PolluteAt.y);
                Mix(ref h, hcu.Chill);
                Mix(ref h, hcu.FrozenT);
                Mix(ref h, hcu.ThawGuardT);
                Mix(ref h, hcu.AcidResist);
                Mix(ref h, hcu.ImmuneMask);
                Mix(ref h, hcu.Life);
                Mix(ref h, hcu.PuddleTick);
                Mix(ref h, hcu.SprayAt.x);
                Mix(ref h, hcu.SprayAt.y);
                Mix(ref h, hcu.PivotPrev);
                CombatSiegeUnit hsu = _d.Siege[i]; // FG6-DEF-05（格式 11）
                Mix(ref h, hsu.Role);
                Mix(ref h, hsu.Mode);
                Mix(ref h, hsu.Cat);
                Mix(ref h, hsu.Hold);
                Mix(ref h, hsu.Group);
                Mix(ref h, hsu.FootMin.x);
                Mix(ref h, hsu.FootMin.y);
                Mix(ref h, hsu.FootMax.x);
                Mix(ref h, hsu.FootMax.y);
                Mix(ref h, hsu.StructMult);
                Mix(ref h, hsu.HealCd);
                Mix(ref h, hsu.Breach);
                Mix(ref h, hsu.GuardPost.x);
                Mix(ref h, hsu.GuardPost.y);
                Mix(ref h, hsu.GuardRadius);
                if (hsu.SelfDefense != 0)
                {
                    Mix(ref h, hsu.SelfDefense); // EMGR-CMD-01：只在设了标记时混入（没有标记的状态哈希逐字不变）
                }
                CombatCommand c = _d.Cmd[i];
                Mix(ref h, (int)c.Kind);
                Mix(ref h, c.Target);
                Mix(ref h, c.Pos.x);
                Mix(ref h, c.Pos.y);
                Mix(ref h, c.AtkCd);
                Mix(ref h, c.ProgTimer);
                Mix(ref h, c.LastDist);
                Mix(ref h, c.Stuck);
                Mix(ref h, _d.NavSt[i]);
                Mix(ref h, _d.NavSerial[i]);
                Mix(ref h, _d.NavFail[i]);
                Mix(ref h, _d.RouteIdx[i]);
                Mix(ref h, _d.RouteLen[i]);
                Mix(ref h, _d.RouteEnd[i].x);
                Mix(ref h, _d.RouteEnd[i].y);
                for (int k = 0; k < _d.RouteLen[i]; k++)
                {
                    int2 rp = _d.RoutePts[_d.RouteOff[i] + k];
                    Mix(ref h, rp.x);
                    Mix(ref h, rp.y);
                }
            }
            for (int p = 0; p < _d.Projectiles.Length; p++)
            {
                CombatProjectile pr = _d.Projectiles[p];
                Mix(ref h, pr.Pos.x);
                Mix(ref h, pr.Pos.y);
                Mix(ref h, pr.Vel.x);
                Mix(ref h, pr.Vel.y);
                Mix(ref h, pr.Owner);
                Mix(ref h, pr.Damage);
                Mix(ref h, pr.Life);
            }
            for (int q = 0; q < _d.PoiReached.Length; q++)
            {
                Mix(ref h, _d.PoiReached[q]);
            }
            for (int z = 0; z < _d.Zones.Length; z++)
            {
                CombatZone zn = _d.Zones[z];
                Mix(ref h, zn.Pos.x);
                Mix(ref h, zn.Pos.y);
                Mix(ref h, zn.Radius);
                Mix(ref h, zn.Until);
                Mix(ref h, zn.NextTick);
                Mix(ref h, zn.Owner);
                if (zn.Kind == CombatConst.ZoneKindLeak || zn.Kind == CombatConst.ZoneKindSlick || zn.Kind == CombatConst.ZoneKindPool)
                {
                    Mix(ref h, zn.StatusMask); // FG6-LOG-10：液洼的标签与阶段（反应前后标签不同）；FG10-FAC-01：油迹 / 喷淋池同理（另含种类与受寒）
                    Mix(ref h, (int)zn.Phase);
                    Mix(ref h, (int)zn.Kind);
                    Mix(ref h, zn.Chill);
                }
            }
            for (int q = 0; q < _d.ClarityPending.Length; q++)
            {
                CombatClarityPending cp = _d.ClarityPending[q]; // FG10-FAC-01（格式 15）：待结算的死亡效果
                Mix(ref h, cp.Kind);
                Mix(ref h, cp.Profile);
                Mix(ref h, cp.Source);
                Mix(ref h, cp.Mult);
                Mix(ref h, cp.Pos.x);
                Mix(ref h, cp.Pos.y);
            }
            for (int e = 0; e < _d.Echoes.Length; e++)
            {
                CombatEcho ec = _d.Echoes[e];
                Mix(ref h, ec.At);
                Mix(ref h, ec.Target);
                Mix(ref h, ec.Damage);
            }
            for (int q = 0; q < _d.Drones.Length; q++)
            {
                CombatDrone dr = _d.Drones[q];
                Mix(ref h, dr.Pos.x);
                Mix(ref h, dr.Pos.y);
                Mix(ref h, dr.Until);
                Mix(ref h, dr.NextHit);
                Mix(ref h, dr.Owner);
                Mix(ref h, (int)dr.Anchored); // FG2-VFX-02（格式 7）：定点无人机的锚点
                Mix(ref h, dr.Anchor.x);
                Mix(ref h, dr.Anchor.y);
            }
            for (int i = 0; i < CombatConst.MaxReactions; i++)
            {
                Mix(ref h, _d.ReactionCount[i]);
                Mix(ref h, _d.ReactionDamage[i]);
            }
            for (int q = 0; q < _d.Shields.Length; q++)
            {
                CombatShield sh = _d.Shields[q]; // FG6-DEF-02（格式 10）
                Mix(ref h, sh.ExtKey);
                Mix(ref h, sh.Active);
                Mix(ref h, sh.Pos.x);
                Mix(ref h, sh.Pos.y);
                Mix(ref h, sh.Radius);
                Mix(ref h, sh.Hp);
                Mix(ref h, sh.MaxHp);
                Mix(ref h, sh.RegenPerSec);
                Mix(ref h, sh.Absorbed);
                Mix(ref h, sh.Hits);
                Mix(ref h, sh.Depletions);
            }
            for (int q = 0; q < _d.SiegeState.Impacts.Length; q++)
            {
                CombatSiegeImpact im = _d.SiegeState.Impacts[q]; // FG6-DEF-05（格式 11）：还没结算的溅射命中
                Mix(ref h, im.Cell.x);
                Mix(ref h, im.Cell.y);
                Mix(ref h, im.Damage);
            }
            Mix(ref h, _d.Gameplay.Length);
            Mix(ref h, s.NextNavSerial);
            Mix(ref h, _d.NavOut.Length);
            for (int q = 0; q < _d.NavOut.Length; q++)
            {
                CombatNavRequest nr = _d.NavOut[q];
                Mix(ref h, nr.UnitId);
                Mix(ref h, nr.Serial);
                Mix(ref h, nr.Goal.x);
                Mix(ref h, nr.Goal.y);
            }
            MixEmergence(ref h); // EMG1-KRN-01：只在有涌现状态时混入（程序表 / 总线 / 残骸 / 单位涌现段全空时与格式 15 的哈希逐字相同）
            return h;
        }

        private static void Mix(ref ulong h, long v)
        {
            for (int b = 0; b < 8; b++)
            {
                h ^= (byte)(v >> (b * 8));
                h *= 1099511628211UL;
            }
        }

        private static void Mix(ref ulong h, int v) => Mix(ref h, (long)v);
        private static void Mix(ref ulong h, uint v) => Mix(ref h, (long)v);
        private static void Mix(ref ulong h, byte v) => Mix(ref h, (long)v);
        private static void Mix(ref ulong h, double v) => Mix(ref h, BitConverter.DoubleToInt64Bits(v));
        private static void Mix(ref ulong h, float v) => Mix(ref h, (long)BitConverter.SingleToInt32Bits(v));

        // ─────────────────────────────── 快照 ───────────────────────────────

        /// <summary>整份内核状态的二进制快照（格式版本 <see cref="CombatConst.FormatVersion"/>，末尾 FNV-1a 32 校验和）。</summary>
        public byte[] Serialize() => SerializeFormat(CombatConst.FormatVersion);

        /// <summary>测试用：按较老的格式写快照（2 = FG2-FW-02 之前：没有读法、状态、区域 / 回波 / 无人机），用来验证旧档能读。</summary>
        public byte[] SerializeFormatForTests(int format) => SerializeFormat(Math.Max(2, Math.Min(format, CombatConst.FormatVersion)));

        private byte[] SerializeFormat(int format, int emgShortTag = 0, int emgFieldCap = int.MaxValue, int emgExtraBytes = 0)
        {
            using var ms = new MemoryStream(256 + _d.Count * 220 + _d.Projectiles.Length * 64);
            using var w = new BinaryWriter(ms);
            CombatScalars s = _d.Scalars[0];
            w.Write(CombatConst.Magic);
            w.Write(format);
            w.Write(s.Steps);
            w.Write(s.Time);
            w.Write(s.NextId);
            // 直控的钳制线、直控输入、“正在被接入”都是玩家本帧的实时操作（只在被观察时存在），不进快照：
            // 读档后没有任何机器处于接入状态（与 Demo 读档回战略视角一致），也保证“观察不改变存档结果”。
            w.Write(-CombatConst.NoClamp);
            w.Write(CombatConst.NoClamp);
            w.Write(s.EngageTarget);
            w.Write(s.EngageRange);
            w.Write(s.EngageInterval);
            w.Write(s.EventSeq);
            WriteCounters(w, _d.Counters[0], format);

            w.Write(_d.Weapons.Length);
            for (int i = 0; i < _d.Weapons.Length; i++)
            {
                WriteWeapon(w, _d.Weapons[i], format);
            }
            w.Write(_d.Profiles.Length);
            for (int i = 0; i < _d.Profiles.Length; i++)
            {
                WriteProfile(w, _d.Profiles[i], format);
            }
            w.Write(_d.Pois.Length);
            for (int i = 0; i < _d.Pois.Length; i++)
            {
                float3 p = _d.Pois[i];
                w.Write(p.x);
                w.Write(p.y);
                w.Write(p.z);
                w.Write(_d.PoiReached[i]);
            }

            w.Write(_d.Count);
            for (int i = 0; i < _d.Count; i++)
            {
                w.Write(_d.Id[i]);
                w.Write(_d.ExtKey[i]);
                w.Write(_d.Kind[i]);
                w.Write(_d.Faction[i]);
                w.Write(_d.Behavior[i]);
                w.Write(_d.Priority[i]);
                w.Write(_d.Flags[i] & ~(uint)CombatUnitFlags.Possessed);
                w.Write(_d.Pos[i].x);
                w.Write(_d.Pos[i].y);
                w.Write(_d.Home[i].x);
                w.Write(_d.Home[i].y);
                w.Write(_d.Radius[i]);
                w.Write(_d.Speed[i]);
                w.Write(_d.Hp[i]);
                w.Write(_d.MaxHp[i]);
                w.Write(_d.Weapon[i]);
                w.Write(_d.BProfile[i]);
                float4 a = _d.Armor[i];
                w.Write(a.x);
                w.Write(a.y);
                w.Write(a.z);
                w.Write(a.w);
                w.Write(_d.BackHit[i]);
                w.Write(_d.Heat[i]);
                w.Write(_d.AimReadyAt[i]);
                w.Write(_d.NextFireAt[i]);
                w.Write(_d.Cycle[i]);
                w.Write(_d.Secondary[i]);
                w.Write(_d.MarkedUntil[i]);
                CombatCommand c = _d.Cmd[i];
                w.Write((byte)c.Kind);
                w.Write(c.HasLast);
                w.Write(c.Stuck);
                w.Write(c.Target);
                w.Write(c.Pos.x);
                w.Write(c.Pos.y);
                w.Write(c.Arrive);
                w.Write(c.AttackRange);
                w.Write(c.AttackCooldown);
                w.Write(c.AtkCd);
                w.Write(c.ProgTimer);
                w.Write(c.LastDist);
                w.Write(0f);
                w.Write(0f);
                // FG0-ARCH-06（格式 2）：寻路状态与剩余路线。
                w.Write(_d.NavSt[i]);
                w.Write(_d.NavSerial[i]);
                w.Write(_d.NavFail[i]);
                w.Write(_d.RouteIdx[i]);
                w.Write(_d.RouteEnd[i].x);
                w.Write(_d.RouteEnd[i].y);
                w.Write(_d.RouteLen[i]);
                for (int k = 0; k < _d.RouteLen[i]; k++)
                {
                    int2 rp = _d.RoutePts[_d.RouteOff[i] + k];
                    w.Write(rp.x);
                    w.Write(rp.y);
                }
                // FG2-FW-02（格式 3）：状态标签。
                if (format >= 3)
                {
                    w.Write(_d.Status[i]);
                    w.Write(_d.StatusUntil[i]);
                    w.Write(_d.StatusDps[i]);
                    w.Write(_d.StatusSlow[i]);
                    w.Write(_d.StatusVuln[i]);
                    w.Write(_d.StatusSource[i]);
                }
                // FG2-FW-03（格式 4）：状态标签叠层。
                if (format >= 4)
                {
                    w.Write(_d.StatusStacks[i]);
                }
                // FG2-FW-04（格式 5）：每个已挂状态位自己的到期时间（按位序，条数 = 掩码里的位数）。
                if (format >= 5)
                {
                    uint wb = _d.Status[i];
                    while (wb != 0u)
                    {
                        int b = math.tzcnt(wb);
                        wb &= wb - 1u;
                        w.Write(_d.StatusBitUntil[i * CombatConst.StatusBitStride + b]);
                    }
                }
                // FG2-FW-04 修复（格式 6）：区域减速位自己的减速值。
                if (format >= 6)
                {
                    w.Write(_d.StatusZoneSlow[i]);
                }
                // FG6-DEF-01（格式 9）：补给存量。
                if (format >= 9)
                {
                    w.Write(_d.Ammo[i]);
                }
                // FG6-DEF-05（格式 11）：攻城属性。
                if (format >= 11)
                {
                    CombatSiegeUnit su = _d.Siege[i];
                    w.Write(su.Role);
                    w.Write(su.Mode);
                    w.Write(su.Cat);
                    w.Write(su.Hold);
                    w.Write(su.Group);
                    w.Write(su.FootMin.x);
                    w.Write(su.FootMin.y);
                    w.Write(su.FootMax.x);
                    w.Write(su.FootMax.y);
                    w.Write(su.StructMult);
                    w.Write(su.HealCd);
                    w.Write(su.Breach);
                    w.Write(su.GuardPost.x);
                    w.Write(su.GuardPost.y);
                    w.Write(su.GuardRadius);
                }
                // FG9-FAC-01（格式 13）：静默状态。
                if (format >= 13)
                {
                    CombatSilentUnit sl = _d.Silent[i];
                    w.Write(sl.Deflect);
                    w.Write(sl.Still);
                    w.Write(sl.Reveal);
                    w.Write(sl.DeflectT);
                    w.Write(sl.SeverTarget);
                    w.Write(sl.SeverT);
                }
                // FG9-FAC-02（格式 14）：铸造状态。
                if (format >= 14)
                {
                    WriteFoundry(w, _d.Foundry[i]);
                }
                // FG10-FAC-01（格式 15）：澄净状态。
                if (format >= 15)
                {
                    // EMG2-PHS-01：写 15 / 16 版（只给自检造旧档）时把寒量 / 冻结 / 免疫窗折回云端字段；17 版里它们在单位涌现段，云端字段恒 0
                    WriteClarity(w, format < 17 ? CombatLogic.ClarityForOldFormat(ref _d, i) : _d.Clarity[i]);
                }
            }

            w.Write(_d.Projectiles.Length);
            for (int p = 0; p < _d.Projectiles.Length; p++)
            {
                CombatProjectile pr = _d.Projectiles[p];
                w.Write(pr.Pos.x);
                w.Write(pr.Pos.y);
                w.Write(pr.Vel.x);
                w.Write(pr.Vel.y);
                w.Write(pr.Owner);
                w.Write(pr.Weapon);
                w.Write(pr.Damage);
                w.Write(pr.Radius);
                w.Write(pr.Life);
                w.Write((byte)pr.Faction);
            }

            w.Write(_d.Gameplay.Length);
            for (int e = 0; e < _d.Gameplay.Length; e++)
            {
                CombatEvent ev = _d.Gameplay[e];
                w.Write((byte)ev.Kind);
                w.Write(ev.Seq);
                w.Write(ev.Code);
                w.Write(ev.Code2);
                w.Write(ev.Unit);
                w.Write(ev.Other);
                w.Write(ev.Value);
                w.Write(ev.Value2);
                w.Write(ev.Pos.x);
                w.Write(ev.Pos.y);
            }
            // FG0-ARCH-06（格式 2）：请求序号计数与本步还没交给寻路内核的请求。
            w.Write(s.NextNavSerial);
            w.Write(_d.NavOut.Length);
            for (int q = 0; q < _d.NavOut.Length; q++)
            {
                CombatNavRequest nr = _d.NavOut[q];
                w.Write(nr.UnitId);
                w.Write(nr.Serial);
                w.Write(nr.Start.x);
                w.Write(nr.Start.y);
                w.Write(nr.Goal.x);
                w.Write(nr.Goal.y);
                w.Write(nr.Class);
                w.Write(nr.Flags);
            }
            // FG6-DEF-02（格式 10）：护盾（放在读法表之前：区域 / 回波 / 无人机与反应计数块仍是快照正文的最后两段，旧的篡改 / 截断测试按尾部定位照常成立）。
            if (format >= 10)
            {
                w.Write(_d.Shields.Length);
                for (int q = 0; q < _d.Shields.Length; q++)
                {
                    CombatShield sh = _d.Shields[q];
                    w.Write(sh.ExtKey);
                    w.Write((byte)sh.Faction);
                    w.Write(sh.Active);
                    w.Write(sh.Pos.x);
                    w.Write(sh.Pos.y);
                    w.Write(sh.Radius);
                    w.Write(sh.Hp);
                    w.Write(sh.MaxHp);
                    w.Write(sh.RegenPerSec);
                    w.Write(sh.Absorbed);
                    w.Write(sh.Hits);
                    w.Write(sh.Depletions);
                }
            }
            // FG6-DEF-05（格式 11）：还没结算的溅射命中（同样放在读法表之前）。
            if (format >= 11)
            {
                w.Write(_d.SiegeState.Impacts.Length);
                for (int q = 0; q < _d.SiegeState.Impacts.Length; q++)
                {
                    CombatSiegeImpact im = _d.SiegeState.Impacts[q];
                    w.Write(im.Cell.x);
                    w.Write(im.Cell.y);
                    w.Write(im.Damage);
                }
            }
            // FG10-FAC-01（格式 15）：待结算的死亡效果（同样放在读法表之前）。
            if (format >= 15)
            {
                w.Write(_d.ClarityPending.Length);
                for (int q = 0; q < _d.ClarityPending.Length; q++)
                {
                    CombatClarityPending cp = _d.ClarityPending[q];
                    w.Write(cp.Kind);
                    w.Write(cp.Profile);
                    w.Write(cp.Source);
                    w.Write(cp.Mult);
                    w.Write(cp.Pos.x);
                    w.Write(cp.Pos.y);
                }
            }
            // EMG1-KRN-01（格式 16）：自描述的 Emg 段（同样放在读法表之前；CombatKernel.Emergence.cs）。
            if (format >= 16)
            {
                WriteEmg(w, emgShortTag, emgFieldCap, emgExtraBytes, format);
            }
            // FG2-FW-02（格式 3）：区域、回波、无人机。
            if (format >= 3)
            {
                WriteReadings(w, format);
            }
            // FG2-FW-03（格式 4）：每条反应的稳定键、触发次数与反应额外伤害（条数 + 每条 ReactionCounterEntryBytes 字节；读档按键对应，不按下标）。
            if (format >= 4)
            {
                w.Write(CombatConst.MaxReactions);
                for (int i = 0; i < CombatConst.MaxReactions; i++)
                {
                    w.Write(_d.ReactionKey[i]);
                    w.Write(_d.ReactionCount[i]);
                    w.Write(_d.ReactionDamage[i]);
                }
            }
            w.Flush();
            byte[] body = ms.ToArray();
            uint sum = Fnv32(body, body.Length);
            var result = new byte[body.Length + 4];
            Buffer.BlockCopy(body, 0, result, 0, body.Length);
            result[body.Length] = (byte)sum;
            result[body.Length + 1] = (byte)(sum >> 8);
            result[body.Length + 2] = (byte)(sum >> 16);
            result[body.Length + 3] = (byte)(sum >> 24);
            return result;
        }

        private void WriteReadings(BinaryWriter w, int format)
        {
            // FG6-LOG-10（格式 12）：液洼区域只写进认识它的格式（写更老的格式时略过：旧格式没有这个区域种类，液洼由热更层按记录重新登记）。
            bool leaks = format >= 12;
            // FG10-FAC-01（格式 15）：喷淋池与油迹只写进认识它们的格式（写更老的格式时略过）。
            bool clarity = format >= 15;
            int zoneCount = 0;
            for (int z = 0; z < _d.Zones.Length; z++)
            {
                if (ZoneWritable(_d.Zones[z].Kind, leaks, clarity))
                {
                    zoneCount++;
                }
            }
            w.Write(zoneCount);
            for (int z = 0; z < _d.Zones.Length; z++)
            {
                CombatZone zn = _d.Zones[z];
                if (!ZoneWritable(zn.Kind, leaks, clarity))
                {
                    continue;
                }
                w.Write(zn.Pos.x);
                w.Write(zn.Pos.y);
                w.Write(zn.Radius);
                w.Write(zn.Growth);
                w.Write(zn.Born);
                w.Write(zn.Until);
                w.Write(zn.NextTick);
                w.Write(zn.TickInterval);
                w.Write(zn.Dps);
                w.Write(zn.StatusMask);
                w.Write(zn.StatusSeconds);
                w.Write(zn.StatusDps);
                w.Write(zn.StatusSlow);
                w.Write(zn.StatusVuln);
                w.Write(zn.Owner);
                w.Write((byte)zn.Faction);
                if (format >= 7)
                {
                    w.Write((byte)zn.Look);
                }
                if (format >= 10)
                {
                    w.Write(zn.Kind); // FG6-DEF-02（格式 10）：读法区域 / 陷阱场地（各自的上限）
                }
                if (leaks)
                {
                    w.Write(zn.Phase); // FG6-LOG-10（格式 12）：液洼阶段（液洼 / 已反应）
                }
                if (clarity)
                {
                    w.Write(zn.Chill); // FG10-FAC-01（格式 15）：液氮池的受寒量
                }
            }
            w.Write(_d.Echoes.Length);
            for (int e = 0; e < _d.Echoes.Length; e++)
            {
                CombatEcho ec = _d.Echoes[e];
                w.Write(ec.At);
                w.Write(ec.Target);
                w.Write(ec.Owner);
                w.Write(ec.Damage);
                w.Write(ec.StatusMask);
                w.Write(ec.StatusSeconds);
                w.Write(ec.StatusDps);
                w.Write(ec.StatusSlow);
                w.Write(ec.StatusVuln);
            }
            w.Write(_d.Drones.Length);
            for (int q = 0; q < _d.Drones.Length; q++)
            {
                CombatDrone dr = _d.Drones[q];
                w.Write(dr.Pos.x);
                w.Write(dr.Pos.y);
                w.Write(dr.Until);
                w.Write(dr.NextHit);
                w.Write(dr.Owner);
                w.Write(dr.Weapon);
                w.Write(dr.Damage);
                w.Write(dr.Leash);
                w.Write(dr.Cooldown);
                w.Write((byte)dr.Faction);
                if (format >= 7)
                {
                    w.Write(dr.Anchored);
                    w.Write(dr.Anchor.x);
                    w.Write(dr.Anchor.y);
                }
            }
        }

        private static bool ZoneWritable(byte kind, bool leaks, bool clarity) =>
            kind == CombatConst.ZoneKindLeak ? leaks : (kind == CombatConst.ZoneKindPool || kind == CombatConst.ZoneKindSlick) ? clarity : true;

        /// <summary>读格式版本（不校验其余部分）：-1 = 不是内核快照。</summary>
        public static int PeekFormat(byte[] data)
        {
            if (data == null || data.Length < 8 || BitConverter.ToUInt32(data, 0) != CombatConst.Magic)
            {
                return -1;
            }
            return BitConverter.ToInt32(data, 4);
        }

        /// <summary>从快照恢复。失败时内核保持原样不变（先完整解析到临时结构，全部通过才替换）。</summary>
        /// <summary>
        /// FG15-SYS-02（L14 发现）：待压实计数不进快照，读档后原来从 0 计，压实（槽位顺序）晚于连续运行，之后逐单位结算顺序不同、结果分叉。
        /// 快照里留着的“阵亡即移除”单位正好是上次压实以来计过的那些（压实全部移走、主动移除当场压实），按它们重数一次即与连续运行一致。
        /// </summary>
        private static void RecountTombstones(ref CombatData d)
        {
            int n = 0;
            for (int i = 0; i < d.Count; i++)
            {
                n += d.Id[i] > 0 && !d.IsAlive(i) && d.Has(i, CombatUnitFlags.RemoveOnDeath) ? 1 : 0;
            }
            CombatScalars s = d.Scalars[0];
            s.Tombstones = n;
            d.Scalars[0] = s;
        }

        public CombatLoadResult Load(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return CombatLoadResult.Empty;
            }
            if (data.Length < 12 || BitConverter.ToUInt32(data, 0) != CombatConst.Magic)
            {
                return CombatLoadResult.BadMagic;
            }
            int format = BitConverter.ToInt32(data, 4);
            if (format < CombatConst.MinReadableFormat || format > CombatConst.FormatVersion)
            {
                return CombatLoadResult.UnknownFormat;
            }
            int bodyLen = data.Length - 4;
            uint expect = (uint)(data[bodyLen] | (data[bodyLen + 1] << 8) | (data[bodyLen + 2] << 16) | (data[bodyLen + 3] << 24));
            if (Fnv32(data, bodyLen) != expect)
            {
                return CombatLoadResult.BadChecksum;
            }
            var staging = CombatData.Create(_d.Config, 16);
            // FG2-FW-03：反应规则与状态位效果是内容（热更层建地点时按表写入），读档沿用当前的；先放进 staging，反应计数按当前规则的键对应。
            for (int i = 0; i < _d.Reactions.Length; i++)
            {
                staging.Reactions.Add(_d.Reactions[i]);
            }
            staging.StatusFx.CopyFrom(_d.StatusFx);
            CombatLoadResult result;
            try
            {
                result = Parse(data, bodyLen, format, ref staging);
            }
            catch (EndOfStreamException)
            {
                result = CombatLoadResult.Truncated;
            }
            catch (Exception)
            {
                result = CombatLoadResult.InvalidValue;
            }
            if (result != CombatLoadResult.Ok)
            {
                staging.Dispose();
                return result;
            }
            if (format < 4)
            {
                // 格式 3 及更早没有反应计数：计数为 0，计数槽的键对齐当前登记的规则（之后触发的次数按键进存档）。
                RemapReactionCounters(ref staging, Array.Empty<int>(), Array.Empty<int>(), Array.Empty<float>(), 0);
            }
            // 成功：替换内核数据（障碍来自布局，由热更层随后重设，这里沿用当前的；寻路镜像属于寻路内核，沿用当前绑定）。
            staging.Nav = _d.Nav;
            for (int i = 0; i < _d.Obstacles.Length; i++)
            {
                staging.Obstacles.Add(_d.Obstacles[i]);
            }
            // FG6-DEF-05：攻城剧场配置是热更层写的（读档后热更层还会按存档重设一次）；格子缓存与流场在第一步维护时按读进来的状态重建。
            staging.SiegeState.CopyConfigFrom(ref _d.SiegeState);
            // FG9-FAC-02：熔渣热区与地雷上限是派生量（热更层写），读档沿用当前的。
            for (int i = 0; i < _d.SlagZones.Length; i++)
            {
                staging.SlagZones.Add(_d.SlagZones[i]);
            }
            staging.SlagMult = _d.SlagMult;
            for (int i = 0; i < _d.RadZones.Length; i++)
            {
                staging.RadZones.Add(_d.RadZones[i]); // FG11-FAC-01：高温辐射区是派生量（热更层写），读档沿用当前的
            }
            for (int i = 0; i < _d.CoolZones.Length; i++)
            {
                staging.CoolZones.Add(_d.CoolZones[i]); // FG11-REG-01：冷却塔圈同为派生量
            }
            staging.RadCapMult = _d.RadCapMult;
            staging.RadDissMult = _d.RadDissMult;
            for (int i = 0; i < _d.MeltGround.Length; i++)
            {
                staging.MeltGround.Add(_d.MeltGround[i]); // EMG4-TER-01：可熔地面圆是派生量（热更层按生成规则写），读档沿用当前的
            }
            for (int i = 0; i < _d.ScorchGround.Length; i++)
            {
                staging.ScorchGround.Add(_d.ScorchGround[i]); // EMG4-TER-02：焦土圈是派生量（热更层按存档战痕写），读档沿用当前的
            }
            staging.MineCap = _d.MineCap;
            // FG10-FAC-01：酸沼、标签状态位、投放目标是派生量（热更层写），读档沿用当前的。
            for (int i = 0; i < _d.AcidShapes.Length; i++)
            {
                staging.AcidShapes.Add(_d.AcidShapes[i]);
            }
            staging.AcidPct = _d.AcidPct;
            staging.AcidDilute = _d.AcidDilute;
            staging.PlayerAcidResist = _d.PlayerAcidResist;
            staging.AcidBit = _d.AcidBit;
            staging.WetBit = _d.WetBit;
            staging.OilBit = _d.OilBit;
            staging.ResiduePair = _d.ResiduePair;
            staging.ResidueBit = _d.ResidueBit;
            staging.ResidueSeconds = _d.ResidueSeconds;
            staging.ResidueRadius = _d.ResidueRadius;
            staging.ResidueKey = _d.ResidueKey;
            staging.FireBit = _d.FireBit;
            staging.FrozenBit = _d.FrozenBit;
            staging.PolluteSiegeOnly = _d.PolluteSiegeOnly;
            for (int i = 0; i < _d.PolluteTargets.Length; i++)
            {
                staging.PolluteTargets.Add(_d.PolluteTargets[i]);
            }
            // EMG1-TRIG-01：子形态参数是表数据（热更层按 fg.TbSubPayload 写），读档沿用当前的。
            for (int i = 0; i < _d.EmgSubForms.Length; i++)
            {
                staging.EmgSubForms[i] = _d.EmgSubForms[i];
            }
            // EMG1-ENT-01：实体档案与动能 / 破片参数同是表数据（热更层按 fg.TbEntityProfile 写），读档沿用当前的。
            staging.EmgProfiles.Clear();
            for (int i = 0; i < _d.EmgProfiles.Length; i++)
            {
                staging.EmgProfiles.Add(_d.EmgProfiles[i]);
            }
            staging.EmgEntParams[0] = _d.EmgEntParams[0];
            // EMG2-MAT-01：物质数值表是表数据（热更层按 fg.TbMatter 写），读档沿用当前的；实体档案稳定键：快照里存的是写档时的表（段 19），按键把下标挪到当前表（DEBT-EMG1ENT01-07）。
            staging.EmgMatters.CopyFrom(_d.EmgMatters);
            // EMG2-RULE-01：通道规则同是表数据（热更层按 fg.TbChannelRule 写），读档沿用当前的。
            staging.EmgRules.CopyFrom(_d.EmgRules);
            staging.EmgRuleIdx.CopyFrom(_d.EmgRuleIdx);
            staging.EmgRuleOrder.CopyFrom(_d.EmgRuleOrder);
            staging.EmgPhases.CopyFrom(_d.EmgPhases); // EMG2-PHS-01：相态规则同是表数据
            staging.EmgFieldRules.CopyFrom(_d.EmgFieldRules); // EMG2-FLD-01：场 × 载体规则同是表数据
            staging.EmgClueSides.CopyFrom(_d.EmgClueSides); // EMG4-FUSE-02：线索侧位表同是表数据
            staging.EmgTraitParams.CopyFrom(_d.EmgTraitParams); // EMG3-CHS-01：底盘特性 / 冲刺参数同是表数据（emg.trait.* / emg.dash.*）
            staging.WaterTest = _d.WaterTest; // EMG3-CHS-02：测试水域不进快照（自检桩）
            staging.ShockBit = _d.ShockBit;
            CombatLogic.MigrateClarityPhase(ref staging); // EMG2-PHS-01（ADR ⑭ #5 #9、⑩ 15 → 17）：云端受寒 / 冻结 / 免疫窗 → 寒量与冻结相态；免疫位 → 抗性覆盖
            RemapProfiles(ref staging, _d.EmgProfileKeys);
            MergeOrphanCounts(ref staging); // EMG2-REACT-01：旧档里撤下反应的计数按键并进涌现可靠计数（在规则计数段读完之后，不占它的槽）
            RecountTombstones(ref staging);
            _d.Dispose();
            _d = staging;
            SyncInstrActivation(); // EMG1-FUZZ-01：激活计数不进快照，读档后从 0 计
            _dirtyPublished = 0; // EMG1-CHAIN-01：新数据的环与脏列表都是空的
            _programIndex = null; // EMG1-KRN-01：程序去重索引是派生量，按读进来的程序表重建
            RecomputeEmgListen(); // EMG1-BUS-01：地点级监听掩码同是派生量
            CombatLogic.RebuildDeflectActive(ref _d); // FG9-FAC-01：展开中的偏折场由每单位状态派生，读档后重算。
            if (format < 17)
            {
                // EMG2-MAT-02（FGR-EMG-211 / ADR ⑩）：读 ≤ 16 版快照——像物质的旧区域转成迁入斑块，映射不了的保留为旧区域直到到期
                LastLegacyMigrated = CombatLogic.MigrateLegacyZones(ref _d);
            }
            else
            {
                LastLegacyMigrated = 0;
            }
            FeedEpoch++;
            return CombatLoadResult.Ok;
        }

        private CombatLoadResult Parse(byte[] data, int bodyLen, int format, ref CombatData staging)
        {
            using var ms = new MemoryStream(data, 0, bodyLen, false);
            using var r = new BinaryReader(ms);
            r.ReadUInt32();
            r.ReadInt32();
            CombatScalars s = staging.Scalars[0];
            s.Steps = r.ReadInt64();
            s.Time = r.ReadDouble();
            s.NextId = r.ReadInt32();
            s.DirectMinY = r.ReadDouble();
            s.DirectMaxY = r.ReadDouble();
            s.EngageTarget = r.ReadInt32();
            s.EngageRange = r.ReadSingle();
            s.EngageInterval = r.ReadSingle();
            s.EventSeq = r.ReadInt32();
            if (s.NextId < 1 || s.Steps < 0 || double.IsNaN(s.Time))
            {
                return CombatLoadResult.InvalidValue;
            }
            staging.Counters[0] = ReadCounters(r, format);

            int wn = r.ReadInt32();
            if (wn < 0 || wn > 1 << 16)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < wn; i++)
            {
                CombatWeapon rw = ReadWeapon(r, format);
                // FG2-VFX-02（格式 7）：布区落点 / 定点 / 反伤的取值不合理整份拒绝。
                CombatReading rr7 = rw.Reading;
                if ((byte)rr7.FieldPlacement > (byte)CombatZonePlacement.Attacker || rr7.DroneAnchored > 1
                    || !(rr7.Thorns >= 0f) || !(rr7.ThornsFlat >= 0f) || !(rr7.ThornsReach >= 0f)
                    || float.IsInfinity(rr7.Thorns) || float.IsInfinity(rr7.ThornsFlat) || float.IsInfinity(rr7.ThornsReach))
                {
                    return CombatLoadResult.InvalidValue;
                }
                // FG6-DEF-01（格式 9）：目标模式只认已定义的五种；转速 / 每发补给不能是负数或不是数。
                if ((byte)rw.TargetMode > (byte)CombatTargetMode.SiegeFirst || !(rw.TurnRate >= 0f) || float.IsInfinity(rw.TurnRate)
                    || !(rw.AmmoPerShot >= 0f) || float.IsInfinity(rw.AmmoPerShot))
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Weapons.Add(rw);
            }
            int pn = r.ReadInt32();
            if (pn < 0 || pn > 1 << 16)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < pn; i++)
            {
                CombatBehaviorProfile rp = ReadProfile(r, format);
                if (!ProfileValid(rp))
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Profiles.Add(rp);
            }
            int qn = r.ReadInt32();
            if (qn < 0 || qn > 1 << 16)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int i = 0; i < qn; i++)
            {
                staging.Pois.Add(new float3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
                staging.PoiReached.Add(r.ReadByte());
            }

            int un = r.ReadInt32();
            if (un < 0 || un > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            var bitUntil = new System.Collections.Generic.List<double>(CombatConst.StatusBitStride);
            for (int i = 0; i < un; i++)
            {
                var sp = new CombatSpawn();
                int id = r.ReadInt32();
                sp.ExtKey = r.ReadInt32();
                sp.Kind = (CombatUnitKind)r.ReadByte();
                sp.Faction = (CombatFaction)r.ReadByte();
                sp.Behavior = (CombatBehavior)r.ReadByte();
                sp.Priority = r.ReadByte();
                sp.Flags = (CombatUnitFlags)r.ReadUInt32();
                sp.Position = new double2(r.ReadDouble(), r.ReadDouble());
                sp.Home = new double2(r.ReadDouble(), r.ReadDouble());
                sp.Radius = r.ReadSingle();
                sp.Speed = r.ReadSingle();
                sp.Health = r.ReadSingle();
                sp.MaxHealth = r.ReadSingle();
                sp.Weapon = r.ReadInt32();
                sp.BehaviorProfile = r.ReadInt32();
                float4 armor = new float4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                sp.BackHitBonus = r.ReadSingle();
                sp.Heat = r.ReadSingle();
                sp.AimReadyAt = r.ReadDouble();
                sp.NextFireAt = r.ReadDouble();
                sp.Cycle = r.ReadSingle();
                sp.Secondary = r.ReadSingle();
                double marked = r.ReadDouble();
                var cmd = new CombatCommand
                {
                    Kind = (CombatCommandKind)r.ReadByte(),
                    HasLast = r.ReadByte(),
                    Stuck = r.ReadByte(),
                    Target = r.ReadInt32(),
                    Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                    Arrive = r.ReadSingle(),
                    AttackRange = r.ReadSingle(),
                    AttackCooldown = r.ReadSingle(),
                    AtkCd = r.ReadSingle(),
                    ProgTimer = r.ReadSingle(),
                    LastDist = r.ReadSingle(),
                };
                float2 dir = new float2(r.ReadSingle(), r.ReadSingle());
                byte navSt = 0;
                int navSerial = 0;
                byte navFail = 0;
                int routeIdx = 0;
                double2 routeEnd = sp.Position;
                int routeOff = staging.RoutePts.Length;
                int routeLen = 0;
                if (format >= 2)
                {
                    navSt = r.ReadByte();
                    navSerial = r.ReadInt32();
                    navFail = r.ReadByte();
                    routeIdx = r.ReadInt32();
                    routeEnd = new double2(r.ReadDouble(), r.ReadDouble());
                    routeLen = r.ReadInt32();
                    if (navSt > (byte)CombatNavState.Failed || routeLen < 0 || routeLen > 1 << 20 || routeIdx < 0 || routeIdx > routeLen || !IsFinite(routeEnd))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int k = 0; k < routeLen; k++)
                    {
                        staging.RoutePts.Add(new int2(r.ReadInt32(), r.ReadInt32()));
                    }
                }
                uint status = 0u;
                double statusUntil = 0;
                float statusDps = 0f, statusSlow = 0f, statusVuln = 0f;
                int statusSource = 0;
                if (format >= 3)
                {
                    status = r.ReadUInt32();
                    statusUntil = r.ReadDouble();
                    statusDps = r.ReadSingle();
                    statusSlow = r.ReadSingle();
                    statusVuln = r.ReadSingle();
                    statusSource = r.ReadInt32();
                    if (double.IsNaN(statusUntil) || float.IsNaN(statusDps) || statusDps < 0f || float.IsNaN(statusSlow) || statusSlow < 0f || statusSlow > 1f
                        || float.IsNaN(statusVuln) || statusVuln < 0f)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
                // FG2-FW-03（格式 4）：叠层；更老的快照按已有标签各 1 层。
                ulong stacks = format >= 4 ? r.ReadUInt64() : OneStackPerBit(status);
                if ((stacks & ~StackMaskOf(status)) != 0UL)
                {
                    return CombatLoadResult.InvalidValue;
                }
                // FG2-FW-04（格式 5）：各位自己的到期；更老的快照各位 = 整组到期。任何一位晚于整组到期（整组 = 最晚的一位）或不是数都拒绝。
                bitUntil.Clear();
                uint rb = status;
                while (rb != 0u)
                {
                    int b = math.tzcnt(rb);
                    rb &= rb - 1u;
                    double bu = format >= 5 ? r.ReadDouble() : statusUntil;
                    if (double.IsNaN(bu) || double.IsInfinity(bu) || bu > statusUntil)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    bitUntil.Add(bu);
                }
                // FG2-FW-04 修复（格式 6）：区域减速位自己的减速值；更老的快照按原来的算法取 StatusSlow（没有区域减速位 = 0）。
                bool hasZoneSlow = (status & CombatConst.StatusBitZoneSlow) != 0u;
                float zoneSlow = format >= 6 ? r.ReadSingle() : hasZoneSlow ? statusSlow : 0f;
                if (float.IsNaN(zoneSlow) || zoneSlow < 0f || zoneSlow > 1f || (!hasZoneSlow && zoneSlow != 0f))
                {
                    return CombatLoadResult.InvalidValue;
                }
                // FG6-DEF-01（格式 9）：补给存量；更老的快照没有 = 0。
                float ammo = format >= 9 ? r.ReadSingle() : 0f;
                if (!(ammo >= 0f) || float.IsInfinity(ammo))
                {
                    return CombatLoadResult.InvalidValue;
                }
                sp.Ammo = ammo;
                // FG6-DEF-05（格式 11）：攻城属性；更老的快照没有 = 不参与攻城。
                if (format >= 11)
                {
                    var su = new CombatSiegeUnit
                    {
                        Role = r.ReadByte(),
                        Mode = r.ReadByte(),
                        Cat = r.ReadByte(),
                        Hold = r.ReadByte(),
                        Group = r.ReadInt32(),
                        FootMin = new int2(r.ReadInt32(), r.ReadInt32()),
                        FootMax = new int2(r.ReadInt32(), r.ReadInt32()),
                        StructMult = r.ReadSingle(),
                        HealCd = r.ReadSingle(),
                        Breach = r.ReadInt32(),
                        GuardPost = new double2(r.ReadDouble(), r.ReadDouble()),
                        GuardRadius = r.ReadSingle(),
                    };
                    if (su.Role > (byte)CombatSiegeRole.Siege || su.Mode > (byte)CombatSiegeMode.Skirmish || su.Hold > 1 || (su.Cat & ~CombatSiegeConst.CatMask) != 0
                        || !(su.StructMult >= 0f) || float.IsInfinity(su.StructMult) || float.IsNaN(su.HealCd) || float.IsInfinity(su.HealCd) || su.Breach < 0
                        || !IsFinite(su.GuardPost) || !(su.GuardRadius >= 0f) || float.IsInfinity(su.GuardRadius))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    sp.Siege = su;
                }
                // FG9-FAC-01（格式 13）：静默状态；更老的快照没有 = 全 0（没有静默行为）。
                CombatSilentUnit silent = default;
                if (format >= 13)
                {
                    silent.Deflect = r.ReadByte();
                    silent.Still = r.ReadSingle();
                    silent.Reveal = r.ReadSingle();
                    silent.DeflectT = r.ReadSingle();
                    silent.SeverTarget = r.ReadInt32();
                    silent.SeverT = r.ReadSingle();
                    if (silent.Deflect > 2 || !NonNeg(silent.Still) || !NonNeg(silent.Reveal) || float.IsNaN(silent.DeflectT) || float.IsInfinity(silent.DeflectT)
                        || silent.SeverTarget < 0 || float.IsNaN(silent.SeverT) || float.IsInfinity(silent.SeverT))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
                // FG9-FAC-02（格式 14）：铸造状态；更老的快照没有 = 全 0（没有铸造行为）。
                CombatFoundryUnit foundry = default;
                if (format >= 14)
                {
                    foundry = ReadFoundry(r);
                    if (!FoundryValid(foundry))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
                // FG10-FAC-01（格式 15）：澄净状态；更老的快照没有 = 全 0（没有澄净行为、没有受寒）。
                CombatClarityUnit clarity = default;
                if (format >= 15)
                {
                    clarity = ReadClarity(r);
                    if (!ClarityValid(clarity))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
                if (id <= 0 || id >= s.NextId || !IsFinite(sp.Position) || !IsFinite(sp.Home) || float.IsNaN(sp.Health)
                    || sp.Weapon >= wn || sp.BehaviorProfile >= pn || staging.SlotOf(id) >= 0)
                {
                    return CombatLoadResult.InvalidValue;
                }
                int slot = staging.Append(sp, id);
                staging.Armor[slot] = armor;
                staging.MarkedUntil[slot] = marked;
                staging.Cmd[slot] = cmd;
                staging.Direct[slot] = dir;
                staging.NavSt[slot] = navSt;
                staging.NavSerial[slot] = navSerial;
                staging.NavFail[slot] = navFail;
                staging.RouteOff[slot] = routeOff;
                staging.RouteLen[slot] = routeLen;
                staging.RouteIdx[slot] = routeIdx;
                staging.RouteEnd[slot] = routeEnd;
                staging.Status[slot] = status;
                staging.StatusUntil[slot] = statusUntil;
                staging.StatusDps[slot] = statusDps;
                staging.StatusSlow[slot] = statusSlow;
                staging.StatusVuln[slot] = statusVuln;
                staging.StatusSource[slot] = statusSource;
                staging.StatusStacks[slot] = stacks;
                staging.StatusZoneSlow[slot] = zoneSlow;
                staging.Silent[slot] = silent;
                staging.Foundry[slot] = foundry;
                staging.Clarity[slot] = clarity;
                uint sb = status;
                int bi = 0;
                while (sb != 0u)
                {
                    int b = math.tzcnt(sb);
                    sb &= sb - 1u;
                    staging.StatusBitUntil[slot * CombatConst.StatusBitStride + b] = bitUntil[bi++];
                }
            }

            int prn = r.ReadInt32();
            if (prn < 0 || prn > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int p = 0; p < prn; p++)
            {
                var pr = new CombatProjectile
                {
                    Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                    Vel = new float2(r.ReadSingle(), r.ReadSingle()),
                    Owner = r.ReadInt32(),
                    Weapon = r.ReadInt32(),
                    Damage = r.ReadSingle(),
                    Radius = r.ReadSingle(),
                    Life = r.ReadSingle(),
                    Faction = (CombatFaction)r.ReadByte(),
                    Prog = -1, // EMG1-KRN-01：格式 16 的 Emg 段再覆盖；更老的快照 = 没有程序
                };
                pr.Prev = pr.Pos;
                if (!IsFinite(pr.Pos))
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Projectiles.Add(pr);
            }

            int en = r.ReadInt32();
            if (en < 0 || en > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int e = 0; e < en; e++)
            {
                staging.Gameplay.Add(new CombatEvent
                {
                    Kind = (CombatEventKind)r.ReadByte(),
                    Seq = r.ReadInt32(),
                    Code = r.ReadByte(),
                    Code2 = r.ReadByte(),
                    Unit = r.ReadInt32(),
                    Other = r.ReadInt32(),
                    Value = r.ReadSingle(),
                    Value2 = r.ReadSingle(),
                    Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                });
            }
            if (format >= 2)
            {
                s.NextNavSerial = r.ReadInt32();
                int nn = r.ReadInt32();
                if (nn < 0 || nn > 1 << 20)
                {
                    return CombatLoadResult.InvalidValue;
                }
                for (int q = 0; q < nn; q++)
                {
                    staging.NavOut.Add(new CombatNavRequest
                    {
                        UnitId = r.ReadInt32(),
                        Serial = r.ReadInt32(),
                        Start = new int2(r.ReadInt32(), r.ReadInt32()),
                        Goal = new int2(r.ReadInt32(), r.ReadInt32()),
                        Class = r.ReadByte(),
                        Flags = r.ReadByte(),
                    });
                }
            }
            // FG6-DEF-02（格式 10）：护盾；更老的快照没有（热更层按护盾记录重新登记）。
            if (format >= 10)
            {
                int shn = r.ReadInt32();
                if (shn < 0 || shn > CombatConst.MaxShields)
                {
                    return CombatLoadResult.InvalidValue;
                }
                for (int q = 0; q < shn; q++)
                {
                    var sh = new CombatShield
                    {
                        ExtKey = r.ReadInt32(),
                        Faction = (CombatFaction)r.ReadByte(),
                        Active = r.ReadByte(),
                        Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                        Radius = r.ReadSingle(),
                        Hp = r.ReadSingle(),
                        MaxHp = r.ReadSingle(),
                        RegenPerSec = r.ReadSingle(),
                        Absorbed = r.ReadDouble(),
                        Hits = r.ReadInt32(),
                        Depletions = r.ReadInt32(),
                    };
                    if (sh.ExtKey <= 0 || sh.Active > 1 || (byte)sh.Faction > (byte)CombatFaction.Neutral || !IsFinite(sh.Pos) || !(sh.Radius >= 0f) || float.IsInfinity(sh.Radius)
                        || !(sh.MaxHp > 0f) || float.IsInfinity(sh.MaxHp) || !(sh.Hp >= 0f) || sh.Hp > sh.MaxHp || !(sh.RegenPerSec >= 0f) || float.IsInfinity(sh.RegenPerSec)
                        || double.IsNaN(sh.Absorbed) || sh.Absorbed < 0 || sh.Hits < 0 || sh.Depletions < 0)
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    for (int k = 0; k < staging.Shields.Length; k++)
                    {
                        if (staging.Shields[k].ExtKey == sh.ExtKey)
                        {
                            return CombatLoadResult.InvalidValue;
                        }
                    }
                    staging.Shields.Add(sh);
                }
            }
            // FG6-DEF-05（格式 11）：还没结算的溅射命中（同格合并、上限 ImpactCap）。
            if (format >= 11)
            {
                int imn = r.ReadInt32();
                if (imn < 0 || imn > CombatSiegeConst.ImpactCap)
                {
                    return CombatLoadResult.InvalidValue;
                }
                for (int q = 0; q < imn; q++)
                {
                    var im = new CombatSiegeImpact { Cell = new int2(r.ReadInt32(), r.ReadInt32()), Damage = r.ReadSingle() };
                    long key = ((long)im.Cell.x << 32) ^ (uint)im.Cell.y;
                    if (!(im.Damage > 0f) || float.IsInfinity(im.Damage) || !staging.SiegeState.ImpactIndex.TryAdd(key, staging.SiegeState.Impacts.Length))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    staging.SiegeState.Impacts.Add(im);
                }
            }
            // FG10-FAC-01（格式 15）：待结算的死亡效果。
            if (format >= 15)
            {
                int cpn = r.ReadInt32();
                if (cpn < 0 || cpn > 1 << 16)
                {
                    return CombatLoadResult.InvalidValue;
                }
                for (int q = 0; q < cpn; q++)
                {
                    var cp = new CombatClarityPending
                    {
                        Kind = r.ReadByte(),
                        Profile = r.ReadInt32(),
                        Source = r.ReadInt32(),
                        Mult = r.ReadSingle(),
                        Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                    };
                    if (cp.Kind < 1 || cp.Kind > 2 || cp.Profile < 0 || cp.Profile >= pn || cp.Source < 0 || !NonNeg(cp.Mult) || !IsFinite(cp.Pos))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    staging.ClarityPending.Add(cp);
                }
            }
            // EMG1-KRN-01（格式 16）：Emg 段；无人机 Id 等读法表读完再落（FinishEmgLoad）。更老的快照全部取缺省。
            EmgLoadBuffer emg = null;
            if (format >= 16)
            {
                CombatLoadResult er = ParseEmg(r, ref staging, bodyLen, out emg);
                if (er != CombatLoadResult.Ok)
                {
                    return er;
                }
            }
            if (format >= 3)
            {
                CombatLoadResult rr = ParseReadings(r, ref staging, wn, format);
                if (rr != CombatLoadResult.Ok)
                {
                    return rr;
                }
            }
            CombatLoadResult fr = FinishEmgLoad(ref staging, emg);
            if (fr != CombatLoadResult.Ok)
            {
                return fr;
            }
            if (_allowedTraits != uint.MaxValue)
            {
                for (int i = 0; i < staging.Count; i++)
                {
                    if ((_allowedTraits & (1u << staging.EmgUnit[i].Trait)) == 0u)
                    {
                        return CombatLoadResult.ReservedTrait; // EMG3-CHS-02：测试底盘行混进正式存档
                    }
                }
            }
            if (format >= 4)
            {
                // 条数不必等于当前的 MaxReactions（以后调大 / 调小都能读）：全部读进来，按键放进当前登记的规则，多出的丢弃。
                int rn = r.ReadInt32();
                if (rn < 0 || rn > MaxSnapshotReactionEntries)
                {
                    return CombatLoadResult.InvalidValue;
                }
                var keys = new int[rn];
                var counts = new int[rn];
                var dmgs = new float[rn];
                for (int i = 0; i < rn; i++)
                {
                    int key = r.ReadInt32();
                    int count = r.ReadInt32();
                    float dmg = r.ReadSingle();
                    if (count < 0 || float.IsNaN(dmg) || float.IsInfinity(dmg))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                    keys[i] = key;
                    counts[i] = count;
                    dmgs[i] = dmg;
                }
                RemapReactionCounters(ref staging, keys, counts, dmgs, rn);
            }
            if (ms.Position != bodyLen)
            {
                return CombatLoadResult.Truncated;
            }
            s.Revision = _d.Scalars[0].Revision + 1;
            staging.Scalars[0] = s;
            return CombatLoadResult.Ok;
        }

        /// <summary>FG2-FW-02（格式 3）：区域、回波、无人机三张表。任何数值不合理整份拒绝（内核保持原样）。</summary>
        private static CombatLoadResult ParseReadings(BinaryReader r, ref CombatData staging, int weaponCount, int format)
        {
            int zn = r.ReadInt32();
            if (zn < 0 || zn > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int z = 0; z < zn; z++)
            {
                var zone = new CombatZone
                {
                    Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                    Radius = r.ReadSingle(),
                    Growth = r.ReadSingle(),
                    Born = r.ReadDouble(),
                    Until = r.ReadDouble(),
                    NextTick = r.ReadDouble(),
                    TickInterval = r.ReadSingle(),
                    Dps = r.ReadSingle(),
                    StatusMask = r.ReadUInt32(),
                    StatusSeconds = r.ReadSingle(),
                    StatusDps = r.ReadSingle(),
                    StatusSlow = r.ReadSingle(),
                    StatusVuln = r.ReadSingle(),
                    Owner = r.ReadInt32(),
                    Faction = (CombatFaction)r.ReadByte(),
                };
                // FG2-VFX-02（格式 7）：区域外观（旧格式 = 液池）。
                zone.Look = format >= 7 ? (CombatZoneLook)r.ReadByte() : CombatZoneLook.Pool;
                if ((byte)zone.Look > (byte)CombatZoneLook.Residue)
                {
                    return CombatLoadResult.InvalidValue;
                }
                // FG6-DEF-02（格式 10）：区域种类（更老的快照没有陷阱场地 = 全是读法区域）。
                zone.Kind = format >= 10 ? r.ReadByte() : CombatConst.ZoneKindReading;
                // FG6-LOG-10（格式 12）：液洼区域与它的阶段（更老的快照没有液洼，阶段 0）。液洼不归属任何单位：Owner = 液洼编号的相反数（< 0）。
                zone.Phase = format >= 12 ? r.ReadByte() : (byte)0;
                // FG10-FAC-01（格式 15）：喷淋池 / 油迹与液氮池的受寒量（更老的快照没有这两种区域，受寒 0）。
                zone.Chill = format >= 15 ? r.ReadSingle() : 0f;
                byte maxKind = format >= 15 ? CombatConst.ZoneKindSlick : format >= 12 ? CombatConst.ZoneKindLeak : CombatConst.ZoneKindField;
                bool phased = zone.Kind == CombatConst.ZoneKindLeak || zone.Kind == CombatConst.ZoneKindSlick || zone.Kind == CombatConst.ZoneKindPool;
                if (zone.Kind > maxKind || zone.Phase > CombatConst.LeakPhaseReacted
                    || (!phased && zone.Phase != 0) || (zone.Kind == CombatConst.ZoneKindLeak && zone.Owner >= 0) || !NonNeg(zone.Chill))
                {
                    return CombatLoadResult.InvalidValue;
                }
                if (!IsFinite(zone.Pos) || !(zone.Radius >= 0f) || float.IsInfinity(zone.Radius) || !(zone.TickInterval > 0f) || float.IsNaN(zone.Dps)
                    || double.IsNaN(zone.Until) || double.IsNaN(zone.NextTick) || double.IsNaN(zone.Born) || zone.Born > zone.Until || (byte)zone.Faction > (byte)CombatFaction.Neutral)
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Zones.Add(zone);
            }
            int en = r.ReadInt32();
            if (en < 0 || en > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int e = 0; e < en; e++)
            {
                var echo = new CombatEcho
                {
                    At = r.ReadDouble(),
                    Target = r.ReadInt32(),
                    Owner = r.ReadInt32(),
                    Damage = r.ReadSingle(),
                    StatusMask = r.ReadUInt32(),
                    StatusSeconds = r.ReadSingle(),
                    StatusDps = r.ReadSingle(),
                    StatusSlow = r.ReadSingle(),
                    StatusVuln = r.ReadSingle(),
                };
                if (double.IsNaN(echo.At) || float.IsNaN(echo.Damage) || echo.Damage < 0f)
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Echoes.Add(echo);
            }
            int dn = r.ReadInt32();
            if (dn < 0 || dn > 1 << 20)
            {
                return CombatLoadResult.InvalidValue;
            }
            for (int q = 0; q < dn; q++)
            {
                var drone = new CombatDrone
                {
                    Pos = new double2(r.ReadDouble(), r.ReadDouble()),
                    Until = r.ReadDouble(),
                    NextHit = r.ReadDouble(),
                    Owner = r.ReadInt32(),
                    Weapon = r.ReadInt32(),
                    Damage = r.ReadSingle(),
                    Leash = r.ReadSingle(),
                    Cooldown = r.ReadSingle(),
                    Faction = (CombatFaction)r.ReadByte(),
                };
                drone.Prev = drone.Pos;
                // FG2-VFX-02（格式 7）：定点无人机（哨戒桩）的锚点（旧格式 = 伴飞、无锚点）。
                if (format >= 7)
                {
                    drone.Anchored = r.ReadByte();
                    drone.Anchor = new double2(r.ReadDouble(), r.ReadDouble());
                    if (drone.Anchored > 1 || !IsFinite(drone.Anchor))
                    {
                        return CombatLoadResult.InvalidValue;
                    }
                }
                if (!IsFinite(drone.Pos) || double.IsNaN(drone.Until) || drone.Weapon >= weaponCount || float.IsNaN(drone.Damage) || drone.Damage < 0f
                    || !(drone.Cooldown > 0f) || (byte)drone.Faction > (byte)CombatFaction.Neutral)
                {
                    return CombatLoadResult.InvalidValue;
                }
                staging.Drones.Add(drone);
            }
            return CombatLoadResult.Ok;
        }

        /// <summary>每个已挂标签 1 层（读格式 1～3 的旧快照）。</summary>
        private static ulong OneStackPerBit(uint status)
        {
            ulong st = 0UL;
            for (int b = 0; b < 31; b++)
            {
                if ((status & (1u << b)) != 0u)
                {
                    st |= 1UL << (b * 2);
                }
            }
            return st;
        }

        /// <summary>这组标签允许出现叠层的比特位（每个已挂标签两位）。</summary>
        private static ulong StackMaskOf(uint status)
        {
            ulong m = 0UL;
            for (int b = 0; b < 31; b++)
            {
                if ((status & (1u << b)) != 0u)
                {
                    m |= 3UL << (b * 2);
                }
            }
            return m;
        }

        /// <summary>
        /// 仅读零 GC 采集近镜头活跃地面单位（供 GPU 持久压草倒伏与涉水尾迹同步使用；严格不改写任何内核状态）。
        /// 优先写入玩家单位，剩余名额填充近距离其他地面单位；自动跳过死亡与飞行单位。
        /// </summary>
        public int CollectNearbyUnitsForTerrainInteract(
            double2 focusXZ,
            float maxDistM,
            float invStepDt,
            TerrainInteractUnitSample[] dst,
            int dstOffset,
            int maxWrite)
        {
            if (dst == null || maxWrite <= 0 || dstOffset < 0 || dstOffset >= dst.Length || !_d.Id.IsCreated)
            {
                return 0;
            }
            int limit = math.min(maxWrite, dst.Length - dstOffset);
            float maxDistSq = maxDistM * maxDistM;
            float safeInvDt = invStepDt > 0.01f ? invStepDt : 20f;
            int n = _d.Count;
            int written = 0;

            // 先写玩家地面单位，确保关键操作单位永远抢到压草/涉水名额
            for (int pass = 0; pass < 2 && written < limit; pass++)
            {
                bool wantPlayer = pass == 0;
                for (int i = 0; i < n && written < limit; i++)
                {
                    if (_d.Id[i] <= 0 || !_d.IsAlive(i) || CombatLogic.IsAir(ref _d, i))
                    {
                        continue;
                    }
                    bool isPlayer = _d.Faction[i] == (byte)CombatFaction.Player;
                    if (isPlayer != wantPlayer)
                    {
                        continue;
                    }
                    double2 pos = _d.Pos[i];
                    double dx = pos.x - focusXZ.x;
                    double dz = pos.y - focusXZ.y;
                    if (dx * dx + dz * dz > maxDistSq)
                    {
                        continue;
                    }
                    double2 prev = _d.Prev[i];
                    float2 vel = new float2((float)((pos.x - prev.x) * safeInvDt), (float)((pos.y - prev.y) * safeInvDt));
                    float spdSq = math.lengthsq(vel);
                    if (spdSq > 25f * 25f)
                    {
                        vel *= 25f / math.sqrt(spdSq);
                    }
                    dst[dstOffset + written] = new TerrainInteractUnitSample
                    {
                        PosXZ = new float2((float)pos.x, (float)pos.y),
                        VelXZ = vel,
                        RadiusM = math.max(0.45f, _d.Radius[i]),
                        IsPlayer = (byte)(isPlayer ? 1 : 0),
                    };
                    written++;
                }
            }
            return written;
        }

        private static bool IsFinite(double2 v) => !(double.IsNaN(v.x) || double.IsNaN(v.y) || double.IsInfinity(v.x) || double.IsInfinity(v.y));

        private static uint Fnv32(byte[] data, int length)
        {
            uint h = 2166136261u;
            for (int i = 0; i < length; i++)
            {
                h ^= data[i];
                h *= 16777619u;
            }
            return h;
        }

        private static void WriteCounters(BinaryWriter w, in CombatCounters c, int format)
        {
            w.Write(c.Steps);
            w.Write(c.ShotsFired);
            w.Write(c.ProjectilesSpawned);
            w.Write(c.ProjectilesHit);
            w.Write(c.ProjectilesExpired);
            w.Write(c.ProjectilesRefused);
            w.Write(c.KillsPlayer);
            w.Write(c.KillsHostile);
            w.Write(c.DamageToPlayer);
            w.Write(c.DamageToHostile);
            w.Write(c.CuesDropped);
            w.Write(c.GameplayEventsDeferred);
            w.Write(c.Compactions);
            if (format >= 3)
            {
                w.Write(c.ZonesSpawned);
                w.Write(c.EchoesQueued);
                w.Write(c.DronesLaunched);
                w.Write(c.ReadingRefused);
            }
            if (format >= 4)
            {
                w.Write(c.ReactionsFired);
            }
            if (format >= 13)
            {
                w.Write(c.ShotsReflected);
            }
            if (format >= 14)
            {
                w.Write(c.Salvos);
                w.Write(c.AirIntercepts);
                w.Write(c.MinesLaid);
                w.Write(c.MinesDetonated);
                w.Write(c.Charges);
            }
            if (format >= 15)
            {
                w.Write(c.Sprays);
                w.Write(c.Freezes);
                w.Write(c.Bursts);
                w.Write(c.Deflagrations);
                w.Write(c.SlicksIgnited);
                w.Write(c.Splits);
                w.Write(c.Repollutions);
                w.Write(c.AcidTicks);
                w.Write(c.PoolsWashed);
                w.Write(c.PivotHits);
            }
        }

        private static CombatCounters ReadCounters(BinaryReader r, int format)
        {
            CombatCounters c = ReadCountersV1(r);
            if (format >= 3)
            {
                c.ZonesSpawned = r.ReadInt64();
                c.EchoesQueued = r.ReadInt64();
                c.DronesLaunched = r.ReadInt64();
                c.ReadingRefused = r.ReadInt64();
            }
            if (format >= 4)
            {
                c.ReactionsFired = r.ReadInt64();
            }
            if (format >= 13)
            {
                c.ShotsReflected = r.ReadInt64();
            }
            if (format >= 14)
            {
                c.Salvos = r.ReadInt64();
                c.AirIntercepts = r.ReadInt64();
                c.MinesLaid = r.ReadInt64();
                c.MinesDetonated = r.ReadInt64();
                c.Charges = r.ReadInt64();
            }
            if (format >= 15)
            {
                c.Sprays = r.ReadInt64();
                c.Freezes = r.ReadInt64();
                c.Bursts = r.ReadInt64();
                c.Deflagrations = r.ReadInt64();
                c.SlicksIgnited = r.ReadInt64();
                c.Splits = r.ReadInt64();
                c.Repollutions = r.ReadInt64();
                c.AcidTicks = r.ReadInt64();
                c.PoolsWashed = r.ReadInt64();
                c.PivotHits = r.ReadInt64();
            }
            return c;
        }

        private static CombatCounters ReadCountersV1(BinaryReader r) => new CombatCounters
        {
            Steps = r.ReadInt64(),
            ShotsFired = r.ReadInt64(),
            ProjectilesSpawned = r.ReadInt64(),
            ProjectilesHit = r.ReadInt64(),
            ProjectilesExpired = r.ReadInt64(),
            ProjectilesRefused = r.ReadInt64(),
            KillsPlayer = r.ReadInt64(),
            KillsHostile = r.ReadInt64(),
            DamageToPlayer = r.ReadInt64(),
            DamageToHostile = r.ReadInt64(),
            CuesDropped = r.ReadInt64(),
            GameplayEventsDeferred = r.ReadInt64(),
            Compactions = r.ReadInt64(),
        };

        private static void WriteWeapon(BinaryWriter w, in CombatWeapon x, int format = CombatConst.FormatVersion)
        {
            w.Write((byte)x.Mode);
            w.Write((byte)((byte)x.Reaction | (x.BeamHit != 0 ? 0x80 : 0)));
            w.Write(x.HasOutput);
            w.Write((byte)x.TargetMode);
            w.Write(x.Range);
            w.Write(x.Damage);
            w.Write(x.Cooldown);
            w.Write(x.AimSeconds);
            w.Write(x.ProjectileSpeed);
            w.Write(x.ProjectileRadius);
            w.Write(x.ProjectileLife);
            w.Write(x.HeatPerShot);
            w.Write(x.OverloadExtraHeat);
            w.Write(x.OverheatAt);
            w.Write(x.RecoverBelow);
            w.Write(x.Dissipation);
            w.Write(x.HeatSinkBonus);
            w.Write(x.PierceBonus);
            w.Write(x.MarkSeconds);
            w.Write(x.JumpRange);
            w.Write(x.JumpFalloff);
            w.Write(x.JumpMax);
            if (format >= 3)
            {
                WriteReading(w, x.Reading);
            }
            // FG2-VFX-02（格式 7）：布区落点、无人机定点、反伤。
            if (format >= 7)
            {
                w.Write((byte)x.Reading.FieldPlacement);
                w.Write(x.Reading.DroneAnchored);
                w.Write(x.Reading.Thorns);
                w.Write(x.Reading.ThornsFlat);
                w.Write(x.Reading.ThornsReach);
            }
            // FG2-E2E-01（格式 8，FG-GAP-043）：引信弹迹标记。
            if (format >= 8)
            {
                w.Write(x.FuseTrace);
            }
            // FG6-DEF-01（格式 9）：炮塔转速、每发补给。
            if (format >= 9)
            {
                w.Write(x.TurnRate);
                w.Write(x.AmmoPerShot);
            }
        }

        /// <summary>FG2-FW-02：武器的读法参数（格式 3；逐字段，顺序即格式）。</summary>
        private static void WriteReading(BinaryWriter w, in CombatReading x)
        {
            w.Write((byte)x.Carrier);
            w.Write((byte)x.ZonePlacement);
            w.Write(x.Approach);
            w.Write(x.Cone);
            w.Write(x.Area);
            w.Write(x.FieldSeconds);
            w.Write(x.FieldDpsRatio);
            w.Write(x.Drones);
            w.Write(x.DroneSeconds);
            w.Write(x.DroneRatio);
            w.Write(x.DroneCooldown);
            w.Write(x.DroneLeash);
            w.Write(x.DamageScale);
            w.Write(x.CooldownScale);
            w.Write(x.ExtraHits);
            w.Write(x.ExtraRatio);
            w.Write(x.ExtraRadius);
            w.Write(x.PierceHits);
            w.Write(x.PierceRange);
            w.Write(x.PierceRatio);
            w.Write(x.ChainHits);
            w.Write(x.ChainRange);
            w.Write(x.ChainFalloff);
            w.Write(x.BlastRadius);
            w.Write(x.BlastRatio);
            w.Write(x.SweepRadius);
            w.Write(x.SweepRatio);
            w.Write(x.EchoCount);
            w.Write(x.EchoDelay);
            w.Write(x.EchoRatio);
            w.Write(x.PullStrength);
            w.Write(x.PullRadius);
            w.Write(x.PullToAttacker);
            w.Write(x.Knockback);
            w.Write(x.Lunge);
            w.Write(x.ArmorPierce);
            w.Write(x.ExecuteBelow);
            w.Write(x.Lifesteal);
            w.Write(x.StatusAmp);
            w.Write(x.StatusMask);
            w.Write(x.StatusSeconds);
            w.Write(x.StatusDps);
            w.Write(x.StatusSlow);
            w.Write(x.StatusVuln);
            w.Write(x.ZoneRadius);
            w.Write(x.ZoneSeconds);
            w.Write(x.ZoneDps);
            w.Write(x.ZoneGrowth);
            w.Write(x.ZoneTickScale);
            w.Write(x.WeaveRadius);
            w.Write(x.WeaveSeconds);
            w.Write(x.WeaveSlow);
            w.Write(x.WeaveDpsRatio);
            w.Write(x.EscortDrones);
            w.Write(x.HeatBurstAt);
            w.Write(x.HeatBurstRadius);
            w.Write(x.HeatBurstRatio);
            w.Write(x.JumpRange);
            w.Write(x.JumpFalloff);
            w.Write(x.JumpMax);
        }

        private static CombatReading ReadReading(BinaryReader r) => new CombatReading
        {
            Carrier = (CombatCarrier)r.ReadByte(),
            ZonePlacement = (CombatZonePlacement)r.ReadByte(),
            Approach = r.ReadSingle(),
            Cone = r.ReadSingle(),
            Area = r.ReadSingle(),
            FieldSeconds = r.ReadSingle(),
            FieldDpsRatio = r.ReadSingle(),
            Drones = r.ReadInt32(),
            DroneSeconds = r.ReadSingle(),
            DroneRatio = r.ReadSingle(),
            DroneCooldown = r.ReadSingle(),
            DroneLeash = r.ReadSingle(),
            DamageScale = r.ReadSingle(),
            CooldownScale = r.ReadSingle(),
            ExtraHits = r.ReadInt32(),
            ExtraRatio = r.ReadSingle(),
            ExtraRadius = r.ReadSingle(),
            PierceHits = r.ReadInt32(),
            PierceRange = r.ReadSingle(),
            PierceRatio = r.ReadSingle(),
            ChainHits = r.ReadInt32(),
            ChainRange = r.ReadSingle(),
            ChainFalloff = r.ReadSingle(),
            BlastRadius = r.ReadSingle(),
            BlastRatio = r.ReadSingle(),
            SweepRadius = r.ReadSingle(),
            SweepRatio = r.ReadSingle(),
            EchoCount = r.ReadInt32(),
            EchoDelay = r.ReadSingle(),
            EchoRatio = r.ReadSingle(),
            PullStrength = r.ReadSingle(),
            PullRadius = r.ReadSingle(),
            PullToAttacker = r.ReadByte(),
            Knockback = r.ReadSingle(),
            Lunge = r.ReadSingle(),
            ArmorPierce = r.ReadSingle(),
            ExecuteBelow = r.ReadSingle(),
            Lifesteal = r.ReadSingle(),
            StatusAmp = r.ReadSingle(),
            StatusMask = r.ReadUInt32(),
            StatusSeconds = r.ReadSingle(),
            StatusDps = r.ReadSingle(),
            StatusSlow = r.ReadSingle(),
            StatusVuln = r.ReadSingle(),
            ZoneRadius = r.ReadSingle(),
            ZoneSeconds = r.ReadSingle(),
            ZoneDps = r.ReadSingle(),
            ZoneGrowth = r.ReadSingle(),
            ZoneTickScale = r.ReadSingle(),
            WeaveRadius = r.ReadSingle(),
            WeaveSeconds = r.ReadSingle(),
            WeaveSlow = r.ReadSingle(),
            WeaveDpsRatio = r.ReadSingle(),
            EscortDrones = r.ReadInt32(),
            HeatBurstAt = r.ReadSingle(),
            HeatBurstRadius = r.ReadSingle(),
            HeatBurstRatio = r.ReadSingle(),
            JumpRange = r.ReadSingle(),
            JumpFalloff = r.ReadSingle(),
            JumpMax = r.ReadInt32(),
        };

        /// <summary>
        /// FG10-FAC-01（审查修复）：行为参数的完整字节键（按当前快照格式写出全部字段）——参数表去重用，与 <see cref="WeaponKey"/> 同一做法：
        /// 新增字段自动算进去，不会再因为漏写某个字段把两套不同的行为参数（例如同一种单位的绝缘 / 不绝缘、精英 / 普通）并成一行。
        /// </summary>
        public static string ProfileKey(in CombatBehaviorProfile p)
        {
            using var ms = new MemoryStream(512);
            using var bw = new BinaryWriter(ms);
            WriteProfile(bw, p, CombatConst.FormatVersion);
            bw.Flush();
            return Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
        }

        /// <summary>按下标取一行行为参数（去重比对用）。</summary>
        public bool TryGetProfile(int index, out CombatBehaviorProfile profile)
        {
            if (index < 0 || index >= _d.Profiles.Length)
            {
                profile = default;
                return false;
            }
            profile = _d.Profiles[index];
            return true;
        }

        /// <summary>FG2-FW-02：武器参数的完整字节键（武器表去重用：新增字段自动算进去，不会因为漏写某个字段把两套不同的读法并成一行）。</summary>
        public static string WeaponKey(in CombatWeapon w)
        {
            using var ms = new MemoryStream(256);
            using var bw = new BinaryWriter(ms);
            WriteWeapon(bw, w);
            // EMG1-KRN-01：程序下标与 SpawnFlight 只在不是缺省时追加——没有程序的武器键与格式 15 逐字相同，带程序的武器各自成行。
            if (w.ProgramRef != 0 || w.SpawnFlight != 0)
            {
                WriteWeaponEmg(bw, w, null);
            }
            if (w.FieldPort != 0)
            {
                bw.Write(w.FieldPort); // EMG2-FLD-01：带部件场的武器各自成行
                bw.Write(w.FieldRadius);
            }
            if (w.ClawSalvage != 0)
            {
                bw.Write(w.ClawSalvage); // EMG2-RECL-01：带拆解钳的武器各自成行
            }
            if (w.DrawHeat != 0f)
            {
                bw.Write(w.DrawHeat); // EMG3-CHS-02：取水不计的那份积热不同的武器各自成行（没有时键逐字同旧）
            }
            if (w.MarkRadius != 0f)
            {
                bw.Write(w.MarkRadius); // 群体标记半径不同的武器各自成行（0 时键逐字同旧）
            }
            bw.Flush();
            return Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
        }

        private static CombatWeapon ReadWeapon(BinaryReader r, int format)
        {
            CombatWeapon w = ReadWeaponV1(r);
            w.BeamHit = (byte)((byte)w.Reaction >> 7); // EMG2-REACT-02：光束标记放在 Reaction 字节最高位
            w.Reaction = (CombatReaction)((byte)w.Reaction & 0x7F);
            if (format >= 3)
            {
                w.Reading = ReadReading(r);
            }
            if (format >= 7)
            {
                w.Reading.FieldPlacement = (CombatZonePlacement)r.ReadByte();
                w.Reading.DroneAnchored = r.ReadByte();
                w.Reading.Thorns = r.ReadSingle();
                w.Reading.ThornsFlat = r.ReadSingle();
                w.Reading.ThornsReach = r.ReadSingle();
            }
            if (format >= 8)
            {
                w.FuseTrace = r.ReadByte();
            }
            if (format >= 9)
            {
                w.TurnRate = r.ReadSingle();
                w.AmmoPerShot = r.ReadSingle();
            }
            return w;
        }

        private static CombatWeapon ReadWeaponV1(BinaryReader r) => new CombatWeapon
        {
            Mode = (CombatWeaponMode)r.ReadByte(),
            Reaction = (CombatReaction)r.ReadByte(),
            HasOutput = r.ReadByte(),
            TargetMode = (CombatTargetMode)r.ReadByte(),
            Range = r.ReadSingle(),
            Damage = r.ReadSingle(),
            Cooldown = r.ReadSingle(),
            AimSeconds = r.ReadSingle(),
            ProjectileSpeed = r.ReadSingle(),
            ProjectileRadius = r.ReadSingle(),
            ProjectileLife = r.ReadSingle(),
            HeatPerShot = r.ReadSingle(),
            OverloadExtraHeat = r.ReadSingle(),
            OverheatAt = r.ReadSingle(),
            RecoverBelow = r.ReadSingle(),
            Dissipation = r.ReadSingle(),
            HeatSinkBonus = r.ReadSingle(),
            PierceBonus = r.ReadSingle(),
            MarkSeconds = r.ReadSingle(),
            JumpRange = r.ReadSingle(),
            JumpFalloff = r.ReadSingle(),
            JumpMax = r.ReadInt32(),
        };

        private static void WriteProfile(BinaryWriter w, in CombatBehaviorProfile p, int format)
        {
            w.Write(p.Speed);
            w.Write(p.FleeTrigger);
            w.Write(p.Leash);
            w.Write(p.PatrolRadius);
            w.Write(p.PatrolFreq);
            w.Write(p.SenseRange);
            w.Write(p.CycleSeconds);
            w.Write(p.EffectSeconds);
            w.Write(p.EffectAmount);
            w.Write(p.EffectRange);
            if (format >= 13)
            {
                // FG9-FAC-01（格式 13）：静默专属语法参数。
                w.Write(p.LurkSeconds);
                w.Write(p.RevealSeconds);
                w.Write(p.RevealRange);
                w.Write(p.DeflectRadius);
                w.Write(p.DeflectWarn);
                w.Write(p.DeflectUp);
                w.Write(p.DeflectGap);
                w.Write(p.DeflectReflect);
                w.Write(p.SeverRange);
                w.Write(p.SeverSeconds);
                w.Write(p.SeverCooldown);
            }
            if (format >= 14)
            {
                // FG9-FAC-02（格式 14）：铸造专属语法参数。
                w.Write(p.SalvoCount);
                w.Write(p.SalvoGap);
                w.Write(p.SalvoReload);
                w.Write(p.SalvoWarn);
                w.Write(p.SalvoRadius);
                w.Write(p.SalvoMode);
                w.Write(p.MineMax);
                w.Write(p.MineCycle);
                w.Write(p.MineRadius);
                w.Write(p.MineDamage);
                w.Write(p.MineFuse);
                w.Write(p.MineLife);
                w.Write(p.ReloadRange);
                w.Write(p.ReloadRate);
                w.Write(p.ChargeSpeed);
                w.Write(p.ChargeWarn);
                w.Write(p.ChargeSeconds);
                w.Write(p.ChargeCooldown);
                w.Write(p.ChargeKnock);
                w.Write(p.TurnRate);
                w.Write(p.DeploySeconds);
                w.Write(p.MinRange);
            }
            if (format >= 15)
            {
                // FG10-FAC-01（格式 15）：澄净专属语法参数。
                w.Write(p.SprayRange);
                w.Write(p.SprayCone);
                w.Write(p.SprayWarn);
                w.Write(p.SprayCycle);
                w.Write(p.SprayDamage);
                w.Write(p.SprayChill);
                w.Write(p.SprayStatus);
                w.Write(p.SprayStatusSeconds);
                w.Write(p.PoolRadius);
                w.Write(p.PoolSeconds);
                w.Write(p.PoolDps);
                w.Write(p.PoolChill);
                w.Write(p.PivotRadius);
                w.Write(p.PivotWidth);
                w.Write(p.PivotSpeed);
                w.Write(p.PivotWarn);
                w.Write(p.PivotDps);
                w.Write(p.BurstRadius);
                w.Write(p.BurstDamage);
                w.Write(p.BurstFuse);
                w.Write(p.BurstTrigger);
                w.Write(p.DeflagMult);
                w.Write(p.TrailInterval);
                w.Write(p.TrailRadius);
                w.Write(p.TrailSeconds);
                w.Write(p.TrailStatus);
                w.Write(p.TrailStatusSeconds);
                w.Write(p.SplitCount);
                w.Write(p.SplitHp);
                w.Write(p.SplitSpeed);
                w.Write(p.SplitLife);
                w.Write(p.SplitDps);
                w.Write(p.SplitRadius);
                w.Write(p.Airborne);
                w.Write(p.PolluteRange);
                w.Write(p.PolluteChannel);
                w.Write(p.AcidResist);
                w.Write(p.ImmuneMask);
                w.Write(p.StructPref);
            }
            if (format >= 21)
            {
                // FG11-FAC-01（格式 21）：超频专属语法参数。
                w.Write(p.OcDashSpeed);
                w.Write(p.OcDashHeat);
                w.Write(p.OcCool);
                w.Write(p.OcShutdown);
                w.Write(p.OcVuln);
                w.Write(p.OcRampHeat);
                w.Write(p.OcRampMax);
                w.Write(p.OcAuraRange);
                w.Write(p.OcAuraRate);
                w.Write(p.OcMeltHp);
                w.Write(p.OcMeltFuse);
                w.Write(p.OcBurstRadius);
                w.Write(p.OcBurstDamage);
                w.Write(p.OcDeathBurst);
                w.Write(p.OcLeanRate);
                w.Write(p.OcLeanMax);
                w.Write(p.OcLeanTurn);
                w.Write(p.OcModeCycle);
                w.Write(p.OcModeWarn);
                w.Write(p.OcModeSpeed);
                w.Write(p.OcModeRate);
                w.Write(p.OcModeShield);
            }
            if (format >= 22)
            {
                w.Write(p.OcBurstHeat); // FG11-REACT-01：泄爆注热
            }
            if (format >= 25)
            {
                // FG13-FAC-01（格式 25）：白潮专属语法参数。
                w.Write(p.FlFormRange);
                w.Write(p.FlFormMin);
                w.Write(p.FlFormBroken);
                w.Write(p.FlBeamWarn);
                w.Write(p.FlBeamLength);
                w.Write(p.FlBeamRecover);
                w.Write(p.FlBeamStagger);
                w.Write(p.FlStrikeDelay);
                w.Write(p.FlStrikeRadius);
                w.Write(p.FlStrikeDamage);
                w.Write(p.FlStrikeBuilding);
                w.Write(p.FlStrikeRange);
                w.Write(p.FlBlockRange);
                w.Write(p.FlPodWarn);
                w.Write(p.FlShieldHp);
                w.Write(p.FlShieldRegen);
                w.Write(p.FlShieldDelay);
                w.Write(p.FlShieldElec);
            }
            if (format >= 26)
            {
                w.Write(p.FlGateFamily); // FG13-END-05：端口闸门
                w.Write(p.FlGateHp);
            }
        }

        /// <summary>FG9-FAC-01：读回的静默参数不得为负 / 非数（偏折场有半径时三段计时必须为正，否则状态机会原地打转）。</summary>
        private static bool ProfileValid(in CombatBehaviorProfile p)
        {
            // FG13-FAC-01：白潮参数不得为负 / 非数（比例字段另有上限）。
            if (!NonNeg(p.FlFormRange) || !NonNeg(p.FlFormMin) || !NonNeg(p.FlFormBroken) || p.FlFormBroken > 1f || !NonNeg(p.FlBeamWarn) || !NonNeg(p.FlBeamLength)
                || !NonNeg(p.FlBeamRecover) || !NonNeg(p.FlBeamStagger) || !NonNeg(p.FlStrikeDelay) || !NonNeg(p.FlStrikeRadius) || !NonNeg(p.FlStrikeDamage)
                || !NonNeg(p.FlStrikeBuilding) || p.FlStrikeBuilding > 1f || !NonNeg(p.FlStrikeRange) || !NonNeg(p.FlBlockRange) || !NonNeg(p.FlPodWarn)
                || !NonNeg(p.FlShieldHp) || !NonNeg(p.FlShieldRegen) || !NonNeg(p.FlShieldDelay) || !NonNeg(p.FlShieldElec)
                || !NonNeg(p.FlGateFamily) || p.FlGateFamily > CombatFleetConst.GateLimiter || !NonNeg(p.FlGateHp))
            {
                return false;
            }
            // FG11-FAC-01：超频参数不得为负 / 非数（热量与比例字段另有上限）。
            if (!NonNeg(p.OcDashSpeed) || !NonNeg(p.OcDashHeat) || !NonNeg(p.OcCool) || !NonNeg(p.OcShutdown) || !NonNeg(p.OcVuln) || !NonNeg(p.OcRampHeat)
                || !NonNeg(p.OcRampMax) || !NonNeg(p.OcAuraRange) || !NonNeg(p.OcAuraRate) || !NonNeg(p.OcMeltHp) || p.OcMeltHp > 1f || !NonNeg(p.OcMeltFuse)
                || !NonNeg(p.OcBurstRadius) || !NonNeg(p.OcBurstDamage) || !NonNeg(p.OcDeathBurst) || !NonNeg(p.OcLeanRate) || !NonNeg(p.OcLeanMax) || !NonNeg(p.OcLeanTurn)
                || !NonNeg(p.OcModeCycle) || !NonNeg(p.OcModeWarn) || !NonNeg(p.OcModeSpeed) || !NonNeg(p.OcModeRate) || !NonNeg(p.OcModeShield) || p.OcModeShield > 1f || !NonNeg(p.OcBurstHeat))
            {
                return false;
            }
            if (!NonNeg(p.LurkSeconds) || !NonNeg(p.RevealSeconds) || !NonNeg(p.RevealRange) || !NonNeg(p.DeflectRadius) || !NonNeg(p.DeflectWarn)
                || !NonNeg(p.DeflectUp) || !NonNeg(p.DeflectGap) || !NonNeg(p.DeflectReflect) || !NonNeg(p.SeverRange) || !NonNeg(p.SeverSeconds)
                || !NonNeg(p.SeverCooldown))
            {
                return false;
            }
            // FG9-FAC-02：铸造参数同样不得为负；齐射有发数时间隔与装填必须为正（否则一步里无限连发）。
            if (!NonNeg(p.SalvoCount) || !NonNeg(p.SalvoGap) || !NonNeg(p.SalvoReload) || !NonNeg(p.SalvoWarn) || !NonNeg(p.SalvoRadius) || !NonNeg(p.SalvoMode) || !NonNeg(p.MineMax) || !NonNeg(p.MineCycle) || !NonNeg(p.MineRadius) || !NonNeg(p.MineDamage) || !NonNeg(p.MineFuse) || !NonNeg(p.MineLife) || !NonNeg(p.ReloadRange) || !NonNeg(p.ReloadRate) || !NonNeg(p.ChargeSpeed) || !NonNeg(p.ChargeWarn) || !NonNeg(p.ChargeSeconds) || !NonNeg(p.ChargeCooldown) || !NonNeg(p.ChargeKnock) || !NonNeg(p.TurnRate) || !NonNeg(p.DeploySeconds) || !NonNeg(p.MinRange))
            {
                return false;
            }
            if (p.SalvoCount > 0f && (p.SalvoGap <= 0f || p.SalvoReload <= 0f))
            {
                return false;
            }
            // FG10-FAC-01：澄净参数同样不得为负 / 非数；酸蚀抗性 ≤ 1、分裂最多 8 滩。
            if (!NonNeg(p.SprayRange) || !NonNeg(p.SprayCone) || !NonNeg(p.SprayWarn) || !NonNeg(p.SprayCycle) || !NonNeg(p.SprayDamage) || !NonNeg(p.SprayChill)
                || !NonNeg(p.SprayStatusSeconds) || !NonNeg(p.PoolRadius) || !NonNeg(p.PoolSeconds) || !NonNeg(p.PoolDps) || !NonNeg(p.PoolChill)
                || !NonNeg(p.PivotRadius) || !NonNeg(p.PivotWidth) || !NonNeg(p.PivotSpeed) || !NonNeg(p.PivotWarn) || !NonNeg(p.PivotDps)
                || !NonNeg(p.BurstRadius) || !NonNeg(p.BurstDamage) || !NonNeg(p.BurstFuse) || !NonNeg(p.BurstTrigger) || !NonNeg(p.DeflagMult)
                || !NonNeg(p.TrailInterval) || !NonNeg(p.TrailRadius) || !NonNeg(p.TrailSeconds) || !NonNeg(p.TrailStatusSeconds) || !NonNeg(p.SplitCount) || p.SplitCount > 8f || !NonNeg(p.SplitHp)
                || !NonNeg(p.SplitSpeed) || !NonNeg(p.SplitLife) || !NonNeg(p.SplitDps) || !NonNeg(p.SplitRadius) || !NonNeg(p.Airborne) || !NonNeg(p.PolluteRange)
                || !NonNeg(p.PolluteChannel) || !NonNeg(p.AcidResist) || p.AcidResist > 1f || !NonNeg(p.StructPref))
            {
                return false;
            }
            return p.DeflectRadius <= 0f || (p.DeflectWarn > 0f && p.DeflectUp > 0f && p.DeflectGap > 0f);
        }

        private static bool NonNeg(float f) => f >= 0f && !float.IsInfinity(f);

        private static bool Finite(float f) => !float.IsNaN(f) && !float.IsInfinity(f);

        private static void WriteFoundry(BinaryWriter w, in CombatFoundryUnit f)
        {
            w.Write(f.Salvo);
            w.Write(f.Deploy);
            w.Write(f.Charge);
            w.Write(f.AirMode);
            w.Write(f.MineState);
            w.Write(f.SalvoT);
            w.Write(f.SalvoLeft);
            w.Write(f.SalvoTarget);
            w.Write(f.DeployT);
            w.Write(f.AnchorPos.x);
            w.Write(f.AnchorPos.y);
            w.Write(f.ChargeT);
            w.Write(f.ChargeDir.x);
            w.Write(f.ChargeDir.y);
            w.Write(f.ChargeSeq);
            w.Write(f.RamBy);
            w.Write(f.RamSeq);
            w.Write(f.MineT);
            w.Write(f.MineLife);
            w.Write(f.MineOwner);
            w.Write(f.LayT);
            w.Write(f.BoostStep);
        }

        private static CombatFoundryUnit ReadFoundry(BinaryReader r) => new CombatFoundryUnit
        {
            Salvo = r.ReadByte(),
            Deploy = r.ReadByte(),
            Charge = r.ReadByte(),
            AirMode = r.ReadByte(),
            MineState = r.ReadByte(),
            SalvoT = r.ReadSingle(),
            SalvoLeft = r.ReadInt32(),
            SalvoTarget = r.ReadInt32(),
            DeployT = r.ReadSingle(),
            AnchorPos = new double2(r.ReadDouble(), r.ReadDouble()),
            ChargeT = r.ReadSingle(),
            ChargeDir = new float2(r.ReadSingle(), r.ReadSingle()),
            ChargeSeq = r.ReadInt32(),
            RamBy = r.ReadInt32(),
            RamSeq = r.ReadInt32(),
            MineT = r.ReadSingle(),
            MineLife = r.ReadSingle(),
            MineOwner = r.ReadInt32(),
            LayT = r.ReadSingle(),
            BoostStep = r.ReadInt64(),
        };

        /// <summary>FG9-FAC-02：读回的铸造状态必须在取值范围内（阶段字节、发数非负、计时有限）。</summary>
        private static bool FoundryValid(in CombatFoundryUnit f) =>
            f.Salvo <= 2 && f.Deploy <= 3 && f.Charge <= 2 && f.AirMode <= 1 && f.MineState <= 1 && f.SalvoLeft >= 0 && f.SalvoLeft <= 64
            && f.SalvoTarget >= 0 && f.ChargeSeq >= 0 && f.RamBy >= 0 && f.RamSeq >= 0 && f.MineOwner >= 0
            && Finite(f.SalvoT) && Finite(f.DeployT) && Finite(f.ChargeT) && Finite(f.ChargeDir.x) && Finite(f.ChargeDir.y) && Finite(f.MineT)
            && Finite(f.MineLife) && Finite(f.LayT) && !double.IsNaN(f.AnchorPos.x) && !double.IsNaN(f.AnchorPos.y)
            && !double.IsInfinity(f.AnchorPos.x) && !double.IsInfinity(f.AnchorPos.y);

        private static void WriteClarity(BinaryWriter w, in CombatClarityUnit c)
        {
            w.Write(c.Spray);
            w.Write(c.Pivot);
            w.Write(c.Fuse);
            w.Write(c.Air);
            w.Write(c.Pollute);
            w.Write(c.SprayT);
            w.Write(c.SprayDir.x);
            w.Write(c.SprayDir.y);
            w.Write(c.Anchor.x);
            w.Write(c.Anchor.y);
            w.Write(c.PivotAngle);
            w.Write(c.PivotT);
            w.Write(c.FuseT);
            w.Write(c.TrailT);
            w.Write(c.TrailLast.x);
            w.Write(c.TrailLast.y);
            w.Write(c.PolluteT);
            w.Write(c.PolluteAt.x);
            w.Write(c.PolluteAt.y);
            w.Write(c.Chill);
            w.Write(c.FrozenT);
            w.Write(c.ThawGuardT);
            w.Write(c.AcidResist);
            w.Write(c.ImmuneMask);
            w.Write(c.Life);
            w.Write(c.PuddleTick);
            w.Write(c.SprayAt.x);
            w.Write(c.SprayAt.y);
            w.Write(c.PivotPrev);
        }

        private static CombatClarityUnit ReadClarity(BinaryReader r) => new CombatClarityUnit
        {
            Spray = r.ReadByte(),
            Pivot = r.ReadByte(),
            Fuse = r.ReadByte(),
            Air = r.ReadByte(),
            Pollute = r.ReadByte(),
            SprayT = r.ReadSingle(),
            SprayDir = new float2(r.ReadSingle(), r.ReadSingle()),
            Anchor = new double2(r.ReadDouble(), r.ReadDouble()),
            PivotAngle = r.ReadSingle(),
            PivotT = r.ReadSingle(),
            FuseT = r.ReadSingle(),
            TrailT = r.ReadSingle(),
            TrailLast = new double2(r.ReadDouble(), r.ReadDouble()),
            PolluteT = r.ReadSingle(),
            PolluteAt = new double2(r.ReadDouble(), r.ReadDouble()),
            Chill = r.ReadSingle(),
            FrozenT = r.ReadSingle(),
            ThawGuardT = r.ReadSingle(),
            AcidResist = r.ReadSingle(),
            ImmuneMask = r.ReadUInt32(),
            Life = r.ReadSingle(),
            PuddleTick = r.ReadInt64(),
            SprayAt = new double2(r.ReadDouble(), r.ReadDouble()),
            PivotPrev = r.ReadSingle(),
        };

        /// <summary>FG10-FAC-01：读回的澄净状态必须在取值范围内（阶段字节、受寒 0～1、抗性 0～1、计时有限）。</summary>
        private static bool ClarityValid(in CombatClarityUnit c) =>
            c.Spray <= 1 && c.Pivot <= 2 && c.Fuse <= 2 && c.Air <= 1 && c.Pollute <= 1
            && Finite(c.SprayT) && Finite(c.SprayDir.x) && Finite(c.SprayDir.y) && IsFinite(c.Anchor) && Finite(c.PivotAngle) && Finite(c.PivotT)
            && Finite(c.FuseT) && Finite(c.TrailT) && IsFinite(c.TrailLast) && Finite(c.PolluteT) && IsFinite(c.PolluteAt)
            && c.Chill >= 0f && c.Chill <= 1f && NonNeg(c.FrozenT) && NonNeg(c.ThawGuardT) && c.AcidResist >= 0f && c.AcidResist <= 1f && Finite(c.Life)
            && IsFinite(c.SprayAt) && Finite(c.PivotPrev);

        private static CombatBehaviorProfile ReadProfile(BinaryReader r, int format)
        {
            var p = new CombatBehaviorProfile
            {
                Speed = r.ReadSingle(),
                FleeTrigger = r.ReadSingle(),
                Leash = r.ReadSingle(),
                PatrolRadius = r.ReadSingle(),
                PatrolFreq = r.ReadSingle(),
                SenseRange = r.ReadSingle(),
                CycleSeconds = r.ReadSingle(),
                EffectSeconds = r.ReadSingle(),
                EffectAmount = r.ReadSingle(),
                EffectRange = r.ReadSingle(),
            };
            if (format >= 13)
            {
                p.LurkSeconds = r.ReadSingle();
                p.RevealSeconds = r.ReadSingle();
                p.RevealRange = r.ReadSingle();
                p.DeflectRadius = r.ReadSingle();
                p.DeflectWarn = r.ReadSingle();
                p.DeflectUp = r.ReadSingle();
                p.DeflectGap = r.ReadSingle();
                p.DeflectReflect = r.ReadSingle();
                p.SeverRange = r.ReadSingle();
                p.SeverSeconds = r.ReadSingle();
                p.SeverCooldown = r.ReadSingle();
            }
            if (format >= 14)
            {
                p.SalvoCount = r.ReadSingle();
                p.SalvoGap = r.ReadSingle();
                p.SalvoReload = r.ReadSingle();
                p.SalvoWarn = r.ReadSingle();
                p.SalvoRadius = r.ReadSingle();
                p.SalvoMode = r.ReadSingle();
                p.MineMax = r.ReadSingle();
                p.MineCycle = r.ReadSingle();
                p.MineRadius = r.ReadSingle();
                p.MineDamage = r.ReadSingle();
                p.MineFuse = r.ReadSingle();
                p.MineLife = r.ReadSingle();
                p.ReloadRange = r.ReadSingle();
                p.ReloadRate = r.ReadSingle();
                p.ChargeSpeed = r.ReadSingle();
                p.ChargeWarn = r.ReadSingle();
                p.ChargeSeconds = r.ReadSingle();
                p.ChargeCooldown = r.ReadSingle();
                p.ChargeKnock = r.ReadSingle();
                p.TurnRate = r.ReadSingle();
                p.DeploySeconds = r.ReadSingle();
                p.MinRange = r.ReadSingle();
            }
            if (format >= 15)
            {
                p.SprayRange = r.ReadSingle();
                p.SprayCone = r.ReadSingle();
                p.SprayWarn = r.ReadSingle();
                p.SprayCycle = r.ReadSingle();
                p.SprayDamage = r.ReadSingle();
                p.SprayChill = r.ReadSingle();
                p.SprayStatus = r.ReadUInt32();
                p.SprayStatusSeconds = r.ReadSingle();
                p.PoolRadius = r.ReadSingle();
                p.PoolSeconds = r.ReadSingle();
                p.PoolDps = r.ReadSingle();
                p.PoolChill = r.ReadSingle();
                p.PivotRadius = r.ReadSingle();
                p.PivotWidth = r.ReadSingle();
                p.PivotSpeed = r.ReadSingle();
                p.PivotWarn = r.ReadSingle();
                p.PivotDps = r.ReadSingle();
                p.BurstRadius = r.ReadSingle();
                p.BurstDamage = r.ReadSingle();
                p.BurstFuse = r.ReadSingle();
                p.BurstTrigger = r.ReadSingle();
                p.DeflagMult = r.ReadSingle();
                p.TrailInterval = r.ReadSingle();
                p.TrailRadius = r.ReadSingle();
                p.TrailSeconds = r.ReadSingle();
                p.TrailStatus = r.ReadUInt32();
                p.TrailStatusSeconds = r.ReadSingle();
                p.SplitCount = r.ReadSingle();
                p.SplitHp = r.ReadSingle();
                p.SplitSpeed = r.ReadSingle();
                p.SplitLife = r.ReadSingle();
                p.SplitDps = r.ReadSingle();
                p.SplitRadius = r.ReadSingle();
                p.Airborne = r.ReadSingle();
                p.PolluteRange = r.ReadSingle();
                p.PolluteChannel = r.ReadSingle();
                p.AcidResist = r.ReadSingle();
                p.ImmuneMask = r.ReadUInt32();
                p.StructPref = r.ReadSingle();
            }
            if (format >= 21)
            {
                p.OcDashSpeed = r.ReadSingle();
                p.OcDashHeat = r.ReadSingle();
                p.OcCool = r.ReadSingle();
                p.OcShutdown = r.ReadSingle();
                p.OcVuln = r.ReadSingle();
                p.OcRampHeat = r.ReadSingle();
                p.OcRampMax = r.ReadSingle();
                p.OcAuraRange = r.ReadSingle();
                p.OcAuraRate = r.ReadSingle();
                p.OcMeltHp = r.ReadSingle();
                p.OcMeltFuse = r.ReadSingle();
                p.OcBurstRadius = r.ReadSingle();
                p.OcBurstDamage = r.ReadSingle();
                p.OcDeathBurst = r.ReadSingle();
                p.OcLeanRate = r.ReadSingle();
                p.OcLeanMax = r.ReadSingle();
                p.OcLeanTurn = r.ReadSingle();
                p.OcModeCycle = r.ReadSingle();
                p.OcModeWarn = r.ReadSingle();
                p.OcModeSpeed = r.ReadSingle();
                p.OcModeRate = r.ReadSingle();
                p.OcModeShield = r.ReadSingle();
            }
            if (format >= 22)
            {
                p.OcBurstHeat = r.ReadSingle(); // FG11-REACT-01；≤ 21 版 = 0（不注热）
            }
            if (format >= 25)
            {
                p.FlFormRange = r.ReadSingle(); // FG13-FAC-01；≤ 24 版 = 0（没有白潮参数）
                p.FlFormMin = r.ReadSingle();
                p.FlFormBroken = r.ReadSingle();
                p.FlBeamWarn = r.ReadSingle();
                p.FlBeamLength = r.ReadSingle();
                p.FlBeamRecover = r.ReadSingle();
                p.FlBeamStagger = r.ReadSingle();
                p.FlStrikeDelay = r.ReadSingle();
                p.FlStrikeRadius = r.ReadSingle();
                p.FlStrikeDamage = r.ReadSingle();
                p.FlStrikeBuilding = r.ReadSingle();
                p.FlStrikeRange = r.ReadSingle();
                p.FlBlockRange = r.ReadSingle();
                p.FlPodWarn = r.ReadSingle();
                p.FlShieldHp = r.ReadSingle();
                p.FlShieldRegen = r.ReadSingle();
                p.FlShieldDelay = r.ReadSingle();
                p.FlShieldElec = r.ReadSingle();
            }
            if (format >= 26)
            {
                p.FlGateFamily = r.ReadSingle(); // FG13-END-05；≤ 25 版 = 0（没有端口闸门）
                p.FlGateHp = r.ReadSingle();
            }
            return p;
        }
    }

    /// <summary>渲染缓冲（Burst）：实例化单位与弹体。</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct CombatRenderJob : IJob
    {
        public CombatData D;
        public NativeList<CombatInstance> Units;
        public NativeList<CombatInstance> Projectiles;
        public double2 Origin;

        public void Execute()
        {
            Units.Clear();
            for (int i = 0; i < D.Count; i++)
            {
                if (!D.IsAlive(i) || !D.Has(i, CombatUnitFlags.Instanced))
                {
                    continue;
                }
                double2 p = D.Pos[i] - Origin;
                double2 q = D.Prev[i] - Origin;
                float hp = D.MaxHp[i] > 0f ? math.saturate(D.Hp[i] / D.MaxHp[i]) : 1f;
                float r = D.Radius[i];
                if (D.Behavior[i] == (byte)CombatBehavior.Mine)
                {
                    // FG9-FAC-02（“雷区有标记”）：子母雷按爆炸半径画（雷区范围一眼可见；引信燃烧时血量比例画成 0 = 闪烁色）。
                    int bp = D.BProfile[i];
                    r = bp >= 0 && bp < D.Profiles.Length && D.Profiles[bp].MineRadius > 0f ? D.Profiles[bp].MineRadius : r;
                    hp = D.Foundry[i].MineState != 0 ? 0f : 1f;
                }
                Units.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)q.x, (float)q.y),
                    B = new float4(r, hp, D.Faction[i], D.Kind[i]),
                });
            }
            Projectiles.Clear();
            for (int k = 0; k < D.Projectiles.Length; k++)
            {
                CombatProjectile pr = D.Projectiles[k];
                double2 p = pr.Pos - Origin;
                double2 q = pr.Prev - Origin;
                Projectiles.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)q.x, (float)q.y),
                    B = new float4(pr.Radius, 1f, (float)pr.Faction, 9f),
                });
            }
            // FG2-E2E-01（FG-GAP-043）：引信弹迹 = 弹体这一路里 B.w = 10 的实例：A = (命中点, 炮口)，着色器按两端画一条不插值的亮线；
            // B.y = 剩余比例（按游戏时间淡出）。只闪光的（两端重合）不画线，由区域那一路的炮口闪光画。
            double now = D.Scalars[0].Time;
            float life = math.max(1e-3f, D.Config.FuseTraceSeconds);
            for (int k = 0; k < D.Traces.Length; k++)
            {
                CombatShotTrace tr = D.Traces[k];
                if (tr.Line == 0 || math.lengthsq(tr.To - tr.From) < 1e-6)
                {
                    continue;
                }
                double2 to = tr.To - Origin;
                double2 from = tr.From - Origin;
                float left = math.saturate((float)(1.0 - (now - tr.Born) / life));
                Projectiles.Add(new CombatInstance
                {
                    A = new float4((float)to.x, (float)to.y, (float)from.x, (float)from.y),
                    B = new float4(0.08f, left, tr.Faction, CombatConst.TraceInstanceKind),
                });
            }
        }
    }

    /// <summary>PL-TER-09 / PL-LIQ-03a 表现层渲染过滤开关（由托管侧调度 Job 时透传进 Burst Job，禁止在 Burst 内直接读取非 readonly 静态字段）。</summary>
    public static class CombatKernelPresentationFlags
    {
        /// <summary>PL-TER-09：隐藏内核熔坑圆片（默认 false）。</summary>
        public static bool PlHidePitDiscs;
        /// <summary>PL-LIQ-03a：隐藏内核地面层物质斑块（默认 false）。</summary>
        public static bool PlHideGroundPatches;
    }

    /// <summary>FG2-FW-02：区域与无人机的渲染缓冲（Burst）。B = (半径, 剩余比例, 阵营, 种类 20 = 区域 / 21 = 无人机)。</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct CombatEffectsRenderJob : IJob
    {
        public CombatData D;
        public NativeList<CombatInstance> Effects;
        public double2 Origin;
        [ReadOnly] public NativeArray<float2> Visuals;
        public byte HidePitDiscs;
        public byte HideGroundPatches;

        private static int FactionColor(CombatFaction f) =>
            f == CombatFaction.Player ? CombatConst.EffectFriendColor : f == CombatFaction.Hostile ? CombatConst.EffectFoeColor : CombatConst.EffectNeutralColor;

        public void Execute()
        {
            Effects.Clear();
            double now = D.Scalars[0].Time;
            for (int z = 0; z < D.Zones.Length; z++)
            {
                CombatZone zn = D.Zones[z];
                double2 p = zn.Pos - Origin;
                float left = (float)math.saturate((zn.Until - now) / math.max(0.001, zn.Until - zn.Born));
                // 颜色：区域挂的第一个有外观的状态位（燃烧 = 火色、腐蚀 = 酸绿……与头顶图标同源）；没有就用阵营色。
                int color = FactionColor(zn.Faction);
                uint bits = zn.StatusMask;
                while (bits != 0u)
                {
                    int b = math.tzcnt(bits);
                    bits &= bits - 1u;
                    if (b < Visuals.Length && Visuals[b].x >= 0f)
                    {
                        color = (int)Visuals[b].y;
                        break;
                    }
                }
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                    B = new float4(zn.Radius, left, color, CombatConst.EffectKindZone + (float)zn.Look),
                });
            }
            // EMG1-ENT-01（FGR-EMG-113）：残骸——深灰斑点圆片，外圈 = 剩余耐久（占位外观，美术阶段替换；与区域同一次绘制调用，不另加 Draw Call）。
            for (int w = 0; w < D.Wrecks.Length; w++)
            {
                EmgWreck k = D.Wrecks[w];
                double2 p = k.Pos - Origin;
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                    B = new float4(k.Radius, k.MaxHp > 0f ? math.saturate(k.Hp / k.MaxHp) : 0f, CombatConst.EffectWreckColor, CombatConst.EffectKindZone + (float)CombatZoneLook.Residue),
                });
            }
            // EMG2-RECL-01：桥接导线——两端之间一串 6 个小斑点（占位外观，美术阶段替换；与区域同一次绘制调用），外圈 = 剩余存续。
            for (int k = 0; k < D.Wires.Length; k++)
            {
                EmgWire wr = D.Wires[k];
                int ia = CombatLogic.WireEndIndex(ref D, wr.KindA, wr.A, wr.IdxA), ib = CombatLogic.WireEndIndex(ref D, wr.KindB, wr.B, wr.IdxB);
                if (ia < 0 || ib < 0)
                {
                    continue;
                }
                double2 wa = CombatLogic.WireEndPos(ref D, wr.KindA, ia) - Origin, wb = CombatLogic.WireEndPos(ref D, wr.KindB, ib) - Origin;
                float wleft = (float)math.saturate((wr.Until - D.Scalars[0].Time) / math.max(0.1, wr.Until - wr.Born));
                for (int s = 0; s < 6; s++)
                {
                    double2 q = math.lerp(wa, wb, (s + 0.5) / 6.0);
                    Effects.Add(new CombatInstance
                    {
                        A = new float4((float)q.x, (float)q.y, (float)q.x, (float)q.y),
                        B = new float4(0.18f, wleft, 0x7FD4FF, CombatConst.EffectKindZone + (float)CombatZoneLook.Residue),
                    });
                }
            }
            // EMG4-TER-01（FGR-EMG-152）：熔坑——近黑网格圆片（占位外观，美术阶段替换；与区域同一次绘制调用），外圈满 = 长期存在。
            if (HidePitDiscs == 0)
            for (int p = 0; p < D.Pits.Length; p++)
            {
                EmgPit pit = D.Pits[p];
                double2 pp = pit.Pos - Origin;
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)pp.x, (float)pp.y, (float)pp.x, (float)pp.y),
                    B = new float4(pit.Radius, 1f, CombatConst.EffectPitColor, CombatConst.EffectKindZone + (float)CombatZoneLook.Web),
                });
            }
            // EMG2-FLD-01（FGR-EMG-112）：活跃场——“冲击环”外观（外扩环 = 场在起作用），颜色按场端口区分（推斥环随时间扩到全半径），外圈 = 剩余存续。占位外观，美术阶段替换。
            // 场的种类靠场心的字形图标区分（FG15-UX-02，CombatStatusIconJob，按 fg.TbChannelPort fld.* 的形状），颜色为辅。
            for (int f = 0; f < D.Fields.Length; f++)
            {
                EmgField fd = D.Fields[f];
                double2 p = fd.Pos - Origin;
                double flife = math.max(0.001, fd.Until - fd.Born);
                float r = fd.Port == EmgFieldConst.PortPush ? fd.Radius * (float)math.clamp((now - fd.Born) / flife, 0.25, 1.0) : fd.Radius;
                int color = fd.Port switch
                {
                    EmgFieldConst.PortPull => 0x6090F0, EmgFieldConst.PortPush => 0xF0A060, EmgFieldConst.PortVortex => 0x60D0C0,
                    EmgFieldConst.PortMagnet => 0x8A8AFF, EmgFieldConst.PortDeflect => 0xE0E0FF, _ => 0xC78BFF,
                };
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                    B = new float4(r, (float)math.saturate((fd.Until - now) / flife), color, CombatConst.EffectKindZone + (float)CombatZoneLook.Pulse),
                });
            }
            // EMG2-MAT-01（B15：形状纹样为主、颜色为辅）：物质斑块——种类 40 + 纹样码（CombatInstanced.shader 17 种纹样），颜色取 fg.TbMatter；外圈 = 剩余存续（世界源恒满）。占位外观，美术阶段替换。
            for (int q = 0; q < D.Patches.Length; q++)
            {
                CombatZone pz = D.Patches[q];
                if (pz.Matter == 0 || pz.Matter > EmgMatterConst.Count)
                {
                    continue;
                }
                EmgMatter mt = D.EmgMatters[pz.Matter];
                if (HideGroundPatches != 0 && mt.Layer == 0) continue;
                double2 p = pz.Pos - Origin;
                float leftP = (pz.PFlags & EmgMatterConst.FlagWorld) != 0 ? 1f : (float)math.saturate((pz.Until - now) / math.max(0.001, pz.Until - pz.Born));
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                    B = new float4(pz.Radius, leftP, mt.Color, EmgMatterConst.EffectKindPatch + mt.Pattern),
                });
            }
            // FG10-FAC-01（FGR-FAC-008 ①“每条专属行为都有不少于 0.8 秒的视觉预警”）：澄净专属行为的预警画面——全部读内核状态（不靠可丢的提示事件），
            // 用现有的“冲击环 / 斑点”外观画（占位，正式美术阶段替换）：喷嘴蓄压 = 落点圈；枢轴蓄压 = 整圈；扫臂 = 臂上一串斑点 + 臂前方预警扇区一串琥珀斑点；
            // 自爆引信 = 爆炸半径圈；投放预警 = 落点圈。
            for (int i = 0; i < D.Count; i++)
            {
                if (!D.IsAlive(i))
                {
                    continue;
                }
                CombatClarityUnit c = D.Clarity[i];
                if (c.Spray == 0 && c.Pivot == 0 && c.Fuse != 1 && c.Pollute == 0)
                {
                    continue;
                }
                int bp = D.BProfile[i];
                if (bp < 0 || bp >= D.Profiles.Length)
                {
                    continue;
                }
                CombatBehaviorProfile pf = D.Profiles[bp];
                double2 at = D.Pos[i];
                if (c.Spray == 1)
                {
                    double2 land = CombatLogic.PoolLanding(at, c, pf.SprayRange); // 与正式结算同一个落点（IC-REQ-010）
                    float lr = pf.PoolRadius > 0f ? pf.PoolRadius : pf.SprayRange * 0.3f;
                    AddWarn(land, lr, c.SprayT / math.max(0.8f, pf.SprayWarn), CombatZoneLook.Pulse);
                }
                if (c.Pivot == 1)
                {
                    AddWarn(at, pf.PivotRadius, c.PivotT / math.max(0.8f, pf.PivotWarn), CombatZoneLook.Pulse);
                }
                else if (c.Pivot == 2)
                {
                    float rad = math.radians(c.PivotAngle);
                    for (int k = 1; k <= 4; k++)
                    {
                        double2 dot = at + new double2(math.cos(rad), math.sin(rad)) * (pf.PivotRadius * k / 4.0);
                        AddDot(dot, 0.45f, CombatConst.EffectFoeColor);
                    }
                    float ahead = pf.PivotSpeed * math.max(0.8f, pf.PivotWarn);
                    float startDeg = c.PivotAngle + pf.PivotWidth * 0.5f;
                    for (int k = 0; k <= 4; k++)
                    {
                        float a = math.radians(startDeg + ahead * k / 4f);
                        double2 dot = at + new double2(math.cos(a), math.sin(a)) * (pf.PivotRadius * 0.75);
                        AddDot(dot, 0.4f, CombatConst.EffectWarnColor);
                    }
                }
                if (c.Fuse == 1)
                {
                    AddWarn(at, pf.BurstRadius, c.FuseT / math.max(0.8f, pf.BurstFuse), CombatZoneLook.Pulse);
                }
                if (c.Pollute == 1)
                {
                    AddWarn(c.PolluteAt, 2.5f, c.PolluteT / math.max(0.8f, pf.PolluteChannel), CombatZoneLook.Pulse);
                }
            }
            for (int q = 0; q < D.Drones.Length; q++)
            {
                CombatDrone dr = D.Drones[q];
                double2 p = dr.Pos - Origin;
                double2 pv = dr.Prev - Origin;
                bool post = dr.Anchored != 0;
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)pv.x, (float)pv.y),
                    B = new float4(post ? 0.45f : 0.3f, (float)math.saturate((dr.Until - now) / 8.0), FactionColor(dr.Faction), post ? CombatConst.EffectKindPost : CombatConst.EffectKindDrone),
                });
            }
            // FG2-E2E-01（FG-GAP-043）：炮口装定闪光——弹迹起点朝目标前推一点（落在炮口，不被机身盖住），按游戏时间淡出。
            float life = math.max(1e-3f, D.Config.FuseTraceSeconds);
            for (int k = 0; k < D.Traces.Length; k++)
            {
                CombatShotTrace tr = D.Traces[k];
                double2 dir = tr.To - tr.From;
                double len = math.length(dir);
                double2 muzzle = len > 1e-3 ? tr.From + dir / len * math.min(0.9, len * 0.5) : tr.From;
                double2 p = muzzle - Origin;
                float left = math.saturate((float)(1.0 - (now - tr.Born) / life));
                Effects.Add(new CombatInstance
                {
                    A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                    B = new float4(0.45f, left, CombatConst.MuzzleFlashColor, CombatConst.MuzzleFlashKind),
                });
            }
        }

        /// <summary>FG10-FAC-01：一个预警圈（琥珀色；left = 预警剩余比例）。</summary>
        private void AddWarn(double2 world, float radius, float left, CombatZoneLook look)
        {
            if (!(radius > 0f))
            {
                return;
            }
            double2 p = world - Origin;
            Effects.Add(new CombatInstance
            {
                A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                B = new float4(radius, math.saturate(left), CombatConst.EffectWarnColor, CombatConst.EffectKindZone + (float)look),
            });
        }

        /// <summary>FG10-FAC-01：一个斑点（扫臂 / 预警扇区）。</summary>
        private void AddDot(double2 world, float radius, int color)
        {
            double2 p = world - Origin;
            Effects.Add(new CombatInstance
            {
                A = new float4((float)p.x, (float)p.y, (float)p.x, (float)p.y),
                B = new float4(radius, 1f, color, CombatConst.EffectKindZone + (float)CombatZoneLook.Residue),
            });
        }
    }

    /// <summary>FG2-FW-03（FGR-FW-031）：头顶状态标签图标（Burst）。B = (边长, 形状序号, 打包颜色, 30 + 叠层)；A = 图标中心（当前 / 上一步，已按单位头顶偏移）。</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct CombatStatusIconJob : IJob
    {
        public CombatData D;
        public NativeList<CombatInstance> Icons;
        [ReadOnly] public NativeArray<float2> Visuals;
        public double2 Origin;
        public int MaxPerUnit;
        public float Size;

        public void Execute()
        {
            Icons.Clear();
            double now = D.Scalars[0].Time;
            bool phaseVis = Visuals.Length >= CombatRenderer.PhaseVisualBase + EmgPhaseConst.Count;
            for (int i = 0; i < D.Count; i++)
            {
                if (!D.IsAlive(i))
                {
                    continue;
                }
                // EMG2-PHS-01（FGR-EMG-101 / B05）：先画相态（满层 = 3 点），再画累积中的量（进度 1～2 点，≥ 1/3 进入阈值才画），最后是状态标签；合计 ≤ MaxPerUnit。
                EmgUnitState es = D.EmgUnit[i];
                int phaseRow = 0;
                int accRow = 0;
                if (phaseVis)
                {
                    for (int k = 0; k < EmgPhaseConst.Hack; k++)
                    {
                        if ((es.PhaseMask & (1 << k)) != 0)
                        {
                            phaseRow++;
                        }
                        else if (CombatLogic.AccOf(es, k) >= D.EmgPhases[k].Enter / 3f)
                        {
                            accRow++;
                        }
                    }
                }
                bool tags = D.StatusActive(i, now);
                uint bits = tags ? D.Status[i] & ~CombatConst.StatusBitZoneSlow : 0u;
                int total = phaseRow + accRow + math.countbits(bits);
                if (total == 0)
                {
                    continue;
                }
                int shown = 0;
                int row = math.min(total, MaxPerUnit);
                double2 p = D.Pos[i] - Origin;
                double2 q = D.Prev[i] - Origin;
                float lift = D.Radius[i] + Size * 0.9f;
                float left = -(row - 1) * Size * 0.55f;
                for (int pass = 0; pass < 2 && phaseVis; pass++)
                {
                    for (int k = 0; k < EmgPhaseConst.Hack && shown < MaxPerUnit; k++)
                    {
                        bool inPhase = (es.PhaseMask & (1 << k)) != 0;
                        float acc = CombatLogic.AccOf(es, k);
                        float enter = math.max(0.01f, D.EmgPhases[k].Enter);
                        if (pass == 0 ? !inPhase : inPhase || acc < enter / 3f)
                        {
                            continue;
                        }
                        float2 v = Visuals[CombatRenderer.PhaseVisualBase + k];
                        if (v.x < 0f)
                        {
                            continue;
                        }
                        int pips = inPhase ? 3 : acc >= enter * 2f / 3f ? 2 : 1;
                        float dx = left + shown * Size * 1.1f;
                        Icons.Add(new CombatInstance
                        {
                            A = new float4((float)p.x + dx, (float)p.y + lift, (float)q.x + dx, (float)q.y + lift),
                            B = new float4(Size, v.x, v.y, 30f + pips),
                        });
                        shown++;
                    }
                }
                while (bits != 0u && shown < MaxPerUnit)
                {
                    int b = math.tzcnt(bits);
                    bits &= bits - 1u;
                    float2 v = Visuals[b];
                    if (v.x < 0f)
                    {
                        continue;
                    }
                    int stacks = (int)((D.StatusStacks[i] >> (b * 2)) & 3UL);
                    float dx = left + shown * Size * 1.1f;
                    Icons.Add(new CombatInstance
                    {
                        A = new float4((float)p.x + dx, (float)p.y + lift, (float)q.x + dx, (float)q.y + lift),
                        B = new float4(Size, v.x, v.y, 30f + math.max(1, stacks)),
                    });
                    shown++;
                }
            }
            // FG15-UX-02（FGT-UX-007 / B15）：场与带状态的区域在中心叠一个字形图标，色盲 / 全色盲模式下不靠颜色也分得开
            // （6 种场的环外观相同、区域的波纹只按放置方式分，原先只靠颜色区分）。区域 = 它第一个有外观的状态位（与区域颜色同源），场 = 场端口的字形。
            float zoneSize = Size * 1.4f;
            for (int z = 0; z < D.Zones.Length; z++)
            {
                CombatZone zn = D.Zones[z];
                uint zb = zn.StatusMask;
                while (zb != 0u)
                {
                    int b = math.tzcnt(zb);
                    zb &= zb - 1u;
                    if (b < 32 && b < Visuals.Length && Visuals[b].x >= 0f)
                    {
                        double2 zp = zn.Pos - Origin;
                        Icons.Add(new CombatInstance
                        {
                            A = new float4((float)zp.x, (float)zp.y, (float)zp.x, (float)zp.y),
                            B = new float4(zoneSize, Visuals[b].x, Visuals[b].y, 30f),
                        });
                        break;
                    }
                }
            }
            if (Visuals.Length >= CombatRenderer.FieldVisualBase + CombatRenderer.FieldVisualCount)
            {
                for (int f = 0; f < D.Fields.Length; f++)
                {
                    EmgField fd = D.Fields[f];
                    int k = fd.Port - EmgFieldConst.PortPull;
                    if (k < 0 || k >= CombatRenderer.FieldVisualCount || Visuals[CombatRenderer.FieldVisualBase + k].x < 0f)
                    {
                        continue;
                    }
                    float2 v = Visuals[CombatRenderer.FieldVisualBase + k];
                    double2 fp = fd.Pos - Origin;
                    Icons.Add(new CombatInstance
                    {
                        A = new float4((float)fp.x, (float)fp.y, (float)fp.x, (float)fp.y),
                        B = new float4(zoneSize, v.x, v.y, 30f),
                    });
                }
            }
        }
    }

    /// <summary>FG1-SIG-07：己方机器在不在信号覆盖里（Burst，Run）。只写 <see cref="CombatUnitFlags.OutOfCoverage"/>，状态变了才记一条。</summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct CombatCoverageJob : IJob
    {
        public CombatData D;
        [ReadOnly] public NativeList<float3> Sources;
        public NativeList<int2> Changes;
        /// <summary>FG9-FAC-01：电磁噪声圆（x, y, 半径）与噪声区内的覆盖半径倍率。</summary>
        [ReadOnly] public NativeList<float3> Noise;
        public float NoiseMult;

        public void Execute()
        {
            int n = Sources.Length;
            int nn = Noise.IsCreated ? Noise.Length : 0;
            for (int i = 0; i < D.Count; i++)
            {
                if (!D.IsAlive(i) || D.Faction[i] != (byte)CombatFaction.Player || D.Kind[i] != (byte)CombatUnitKind.Machine)
                {
                    continue;
                }
                double2 p = D.Pos[i];
                bool covered = false;
                double mult = 1.0;
                for (int q = 0; q < nn; q++)
                {
                    float3 z = Noise[q];
                    double ndx = p.x - z.x;
                    double ndy = p.y - z.y;
                    if (ndx * ndx + ndy * ndy <= (double)z.z * z.z)
                    {
                        mult = NoiseMult;
                        break;
                    }
                }
                for (int k = 0; k < n; k++)
                {
                    float3 s = Sources[k];
                    double dx = p.x - s.x;
                    double dy = p.y - s.y;
                    double rr = s.z * mult;
                    if (dx * dx + dy * dy <= rr * rr)
                    {
                        covered = true;
                        break;
                    }
                }
                bool wasOut = (D.Flags[i] & (uint)CombatUnitFlags.OutOfCoverage) != 0;
                if (covered == wasOut)
                {
                    D.Flags[i] = covered ? D.Flags[i] & ~(uint)CombatUnitFlags.OutOfCoverage : D.Flags[i] | (uint)CombatUnitFlags.OutOfCoverage;
                    Changes.Add(new int2(D.Id[i], covered ? 1 : 0));
                }
            }
        }
    }

    /// <summary>供表现层 GPU 压草倒伏与涉水尾迹使用的只读单位采样（0 GC）。</summary>
    public struct TerrainInteractUnitSample
    {
        public float2 PosXZ;
        public float2 VelXZ;
        public float RadiusM;
        public byte IsPlayer;
    }

    /// <summary>FG0-ARCH-06：地形变化后检查全部路线（Burst，Run）。</summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct CombatNavInvalidateJob : IJob
    {
        public CombatData D;
        public NativeArray<int> Out;

        public void Execute()
        {
            Out[0] = CombatLogic.InvalidateBlockedRoutes(ref D);
        }
    }
}
