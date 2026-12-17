using System;
using System.Collections.Generic;
using GameConfig.fg;
using GameLogic.Campaign.Content;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using TEngine;
using UnityEngine;

namespace GameLogic.Campaign.Grid
{
    /// <summary>一个端口在世界格网里的位置与朝向（随建筑旋转）。</summary>
    public readonly struct PortPlacement
    {
        public readonly string PortId;
        public readonly GridCell Cell;
        public readonly GridDir Dir;
        public readonly bool IsOutput;

        public PortPlacement(string portId, GridCell cell, GridDir dir, bool isOutput)
        {
            PortId = portId;
            Cell = cell;
            Dir = dir;
            IsOutput = isOutput;
        }
    }

    /// <summary>
    /// FG0-ARCH-04（FGR-ARC-001；FGR-LOG-001、003、012、013；FG-GAP-006）：家园格网的**唯一写入口**与查询入口。
    ///
    /// 真相：建筑的空间真相只有 <see cref="BuildingRecord"/> 的枢轴格（GridX / GridY）与朝向（Rotation）；占地、中心位置、端口
    /// 都由它和 fg.TbBuildingGrid / fg.TbBuildingPort 推导。<see cref="HomeGridMap"/> 的占用层是派生缓存：建筑记录数组被替换
    /// （新建 / 拆除 / 读档都会换数组）时整体重建，旋转时增量改写——任何时刻“占用 == 按记录重建”，自检逐格比对。
    ///
    /// 规划类操作（放置、旋转、拆除标记）只改战役状态，不依赖镜头或可视化对象：玩家在不在家园、画面有没有生成，结果都一样
    /// （FGR-BASE-021）；战略暂停下也可以规划，施工在恢复后才推进（施工由工作单驱动，暂停时不 Tick）。
    ///
    /// 性能：每次查询 O(1)（区块字典 + 数组下标）；放置校验 O(占地格数)；占用重建只在建筑记录变化时发生，O(建筑数 × 占地)，
    /// 不在每帧发生。同类数量用计数表维护，校验“数量上限”O(1)。
    /// </summary>
    public static partial class HomeGridService
    {
        /// <summary>当前开局布局 / 迁移版本。写入 GridState.LayoutVersion。</summary>
        public const int LayoutVersion = 1;

        /// <summary>家园所在的表面（FGR-ARC-014：家园、各阵营领地、白潮滩头都在同一个星球表面上）。</summary>
        public const string SurfaceId = WorldGenContent.EarthSurfaceId;

        private static CampaignState _state;
        private static HomeGridMap _map;
        private static BuildingRecord[] _recordsRef;
        private static int _contentRevision;
        private static int _worldRevision;
        private static WorldChunkStreamer _streamer;
        // 生成身份缓存（逐字段比较，查询热路径上不拼字符串）。
        private static string _keySourceId;
        private static int _keySeed;
        private static int _keyVersion;
        private static string _keySettings;
        private static int _keyCoreX;
        private static int _keyCoreY;
        private static int _occupancyRebuilds;
        private static readonly Dictionary<string, int> TypeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private static readonly Dictionary<string, BuildingRecord> ById = new Dictionary<string, BuildingRecord>(StringComparer.Ordinal);
        /// <summary>FG3-LOG-09：取料点候选（归还核心 + 仓库，不论状态；按记录数组顺序），与 <see cref="ById"/> 同时重建。</summary>
        private static readonly List<BuildingRecord> StorageCandidates = new List<BuildingRecord>(8);
        private static readonly List<GridCell> Scratch = new List<GridCell>(64);
        private static bool _hasCore;
        private static GridCell _coreMin;
        private static GridCell _coreMax;

        /// <summary>占用层整体重建的次数（自检用：证明重建只在记录变化时发生）。</summary>
        public static int OccupancyRebuildCount => _occupancyRebuilds;

        public static string Prefix => HomeValleyLayout.RegionId + ":";

        // ── 绑定与同步 ───────────────────────────────────────────────────────────

        /// <summary>取与该战役同步的格网（必要时迁移旧档、生成新图、重建占用）。</summary>
        public static HomeGridMap MapFor(CampaignState state)
        {
            if (state == null)
            {
                throw new ArgumentNullException(nameof(state));
            }
            if (state.Grid == null || state.Grid.Explored == null)
            {
                CampaignFgStateDomains.EnsureAll(state);
            }
            EnsureMigrated(state);
            if (!ReferenceEquals(state, _state) || _map == null || _contentRevision != GridContent.Revision || _worldRevision != WorldGenContent.Revision
                || !SameGenerationKey(state))
            {
                DisposeStreamer();
                _state = state;
                _contentRevision = GridContent.Revision;
                _worldRevision = WorldGenContent.Revision;
                _map = new HomeGridMap(GridContent.TuningInt("grid.chunk_size"), CreateTerrainSource(state), SurfaceId);
                // FG0-ARCH-05（FGR-GEN-060）：读档后被修改过的区块在生成时套上存档里的差异。
                _map.SetSavedDiffs(state.World?.ChunkDiffs);
                _map.SetExplored(state.Grid.Explored);
                RememberGenerationKey(state);
                _recordsRef = null;
                // FG0-ARCH-02：传送带层是派生缓存（真相在传送带内核），新图建好就套回去——否则换图后建筑能压到带上、有带的区块会被回收。
                Logistics.BeltNetworkService.ApplyGridLayer(state, _map);
                Logistics.PipeNetworkService.ApplyGridLayer(state, _map);
                // FG3-LOG-02：规划中的传送带（虚影）同样占着传送带层（标记值带“规划”位），换图后一并套回。
                HomeValleyConstruction.ApplyPlannedBelts(state, _map);
            }
            if (!ReferenceEquals(_recordsRef, state.BuildingRecords))
            {
                RebuildOccupancy(state);
            }
            return _map;
        }

        /// <summary>丢掉缓存（测试注入表、换战役后调用；下次查询重新生成）。在飞的生成任务一并释放。</summary>
        public static void Invalidate()
        {
            DisposeStreamer();
            _state = null;
            _map = null;
            _recordsRef = null;
            WorldGenService.Invalidate();
        }

        /// <summary>与 <paramref name="state"/> 绑定的格网（本次会话已为它建过图）；没绑定返回 null，不会新建。存档时收集区块差异用。</summary>
        public static HomeGridMap BoundMap(CampaignState state) => state != null && ReferenceEquals(state, _state) ? _map : null;

        /// <summary>家园表面（地球）的区块流式加载器（FGR-GEN-050）。区域每帧用镜头焦点驱动它；换战役 / 换地形来源时自动重建。</summary>
        public static WorldChunkStreamer Streamer(CampaignState state)
        {
            HomeGridMap map = MapFor(state);
            if (_streamer == null || _streamer.IsDisposed || !ReferenceEquals(_streamer.Map, map))
            {
                _streamer?.Dispose();
                _streamer = new WorldChunkStreamer(map);
            }
            return _streamer;
        }

        /// <summary>区域卸载时调用：释放在飞生成任务的原生内存（格网本身保留，回家时继续用）。</summary>
        public static void ShutdownStreaming() => DisposeStreamer();

        private static void DisposeStreamer()
        {
            _streamer?.Dispose();
            _streamer = null;
        }

        private static bool SameGenerationKey(CampaignState state)
        {
            WorldGenState w = state.World;
            GridCell core = CorePivot(state);
            return string.Equals(_keySourceId, state.Grid.TerrainSourceId, StringComparison.Ordinal)
                   && _keySeed == (w?.WorldSeed ?? state.RandomSeed) && _keyVersion == (w?.GeneratorVersion ?? 0)
                   && string.Equals(_keySettings, w?.WorldSettingsId, StringComparison.Ordinal) && _keyCoreX == core.X && _keyCoreY == core.Y;
        }

        private static void RememberGenerationKey(CampaignState state)
        {
            WorldGenState w = state.World;
            GridCell core = CorePivot(state);
            _keySourceId = state.Grid.TerrainSourceId;
            _keySeed = w?.WorldSeed ?? state.RandomSeed;
            _keyVersion = w?.GeneratorVersion ?? 0;
            _keySettings = w?.WorldSettingsId;
            _keyCoreX = core.X;
            _keyCoreY = core.Y;
        }

        private static IGridTerrainSource CreateTerrainSource(CampaignState state)
        {
            if (Terrain.TerrainV6CampaignBridge.ShouldUseGenV6Terrain(state))
            {
                if (string.IsNullOrEmpty(state.Grid.TerrainSourceId))
                {
                    state.Grid.TerrainSourceId = Terrain.TerrainV6GridSource.Id;
                }
                GridCell core = CorePivot(state);
                bool startGuarantee = state.World == null || !state.World.NoStartGuarantee;
                return Terrain.TerrainV6CampaignBridge.CreateSourceForPlanet(
                    SurfaceId,
                    state.World != null ? state.World.WorldSeed : state.RandomSeed,
                    core.X,
                    core.Y,
                    startGuarantee);
            }
            // FG0-ARCH-05（FGR-GEN-061）：按存档记录的来源选择——worldgen = 世界生成器（按 WorldGenState.GeneratorVersion 的参数行）；
            // prototype-v1 = FG0-ARCH-05 之前存档的原型地形（生成器版本 0 的旧路径，保留不改）。
            if (string.IsNullOrEmpty(state.Grid.TerrainSourceId))
            {
                state.Grid.TerrainSourceId = state.World != null && state.World.GeneratorVersion >= 1 ? WorldTerrainSource.Id : GridTerrainPrototype.Id;
            }
            if (state.Grid.TerrainSourceId == WorldTerrainSource.Id && state.World != null && state.World.GeneratorVersion >= 1)
            {
                return WorldGenService.CreateSource(state, SurfaceId);
            }
            return new GridTerrainPrototype(state.World != null ? state.World.WorldSeed : state.RandomSeed, CorePivot(state));
        }

        private static void RebuildOccupancy(CampaignState state)
        {
            _occupancyRebuilds++;
            _map.ClearOccupancy();
            TypeCounts.Clear();
            ById.Clear();
            StorageCandidates.Clear();
            _hasCore = false;
            BuildingRecord[] records = state.BuildingRecords ?? Array.Empty<BuildingRecord>();
            foreach (BuildingRecord b in records)
            {
                if (b == null || b.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                ById[b.BuildingId] = b;
                if (b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore || b.BuildingTypeId == HomeValleyLayout.BuildingTypeWarehouse)
                {
                    StorageCandidates.Add(b);
                }
                if (string.IsNullOrEmpty(b.RelocateFromId))
                {
                    // 搬迁目标虚影不是新建筑（完工时换掉原建筑，总数不变）：不计入“已有 N”与数量上限。
                    TypeCounts[b.BuildingTypeId] = (TypeCounts.TryGetValue(b.BuildingTypeId, out int n) ? n : 0) + 1;
                }
                if (!GridContent.TryGetBuilding(b.BuildingTypeId, out BuildingGrid g))
                {
                    // 已从内容里移除的建筑类型（DEBT-FG0SAVE01-07）：记录保留、不占格（不报错，读档不失败）。
                    continue;
                }
                int rot = GridMath.NormalizeRotation(b.Rotation);
                GridMath.FootprintCells(new GridCell(b.GridX, b.GridY), g.FootprintW, g.FootprintH, rot, Scratch);
                if (!string.IsNullOrEmpty(b.RelocateFromId))
                {
                    // FG3-LOG-01：搬迁目标虚影与原建筑重叠的格子让给原建筑（原建筑在完工前照常运转、实实在在地占着）。
                    RemoveCellsOccupiedBy(b.RelocateFromId, Scratch);
                }
                _map.Occupy(b.BuildingId, Scratch);
                if (b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore && !_hasCore)
                {
                    GridMath.FootprintBounds(new GridCell(b.GridX, b.GridY), g.FootprintW, g.FootprintH, rot, out _coreMin, out _coreMax);
                    _hasCore = true;
                }
            }
            IndexRelocationGhosts(records); // FG3-LOG-01：搬迁中的原建筑 → 目标虚影（O(1) 查询）。
            _recordsRef = state.BuildingRecords;
        }

        // ── 开局布局与迁移（FGR-ARC-001“迁移”）───────────────────────────────────────

        /// <summary>归还核心的枢轴格。开局布局所有坐标都相对它（FG00 B25）。</summary>
        public static GridCell CorePivot(CampaignState state) =>
            state?.Grid != null ? new GridCell(state.Grid.CorePivotX, state.Grid.CorePivotY) : new GridCell(0, 0);

        /// <summary>开局布局里一个锚点的世界格（核心枢轴格 + 偏移）。</summary>
        public static GridCell AnchorCell(CampaignState state, string anchorId)
        {
            StartLayout row = GridContent.Layout(anchorId);
            GridCell core = CorePivot(state);
            return new GridCell(core.X + row.OffsetX, core.Y + row.OffsetY);
        }

        /// <summary>新战役：写入格网域的初始状态（核心枢轴格、开局已探索区域、地形来源、布局版本）。幂等。</summary>
        public static void InitializeNewGrid(CampaignState state)
        {
            CampaignFgStateDomains.EnsureAll(state);
            if (state.Grid.LayoutVersion >= LayoutVersion)
            {
                return;
            }
            // 核心落点来自世界生成的起始区（FG3-GEN-01）；在那之前 = 原点。
            state.Grid.CorePivotX = 0;
            state.Grid.CorePivotY = 0;
            EnsureStartExplored(state);
            // FG0-ARCH-05：新战役（WorldGenState.GeneratorVersion >= 1）的地形来自世界生成器；版本 0 的战役沿用原型来源；GenV6 保留源标识。
            if (string.Equals(state.Grid.TerrainSourceId, Terrain.TerrainV6GridSource.Id, StringComparison.Ordinal))
            {
                WorldGenService.SettingsFor(state);
            }
            else if (state.World != null && state.World.GeneratorVersion >= 1)
            {
                WorldGenService.SettingsFor(state); // 世界设置不存在时回退 default（只可能发生在从没生成过地形的战役上）
                state.Grid.TerrainSourceId = WorldTerrainSource.Id;
            }
            else
            {
                state.Grid.TerrainSourceId = GridTerrainPrototype.Id;
            }
            state.Grid.LayoutVersion = LayoutVersion;
            // FG3-GEN-01（FGR-GEN-030、034）：家园区的零散侦察巢登记成据点（v2 世界；幂等）。
            WorldGenService.SeedHomeZoneOutposts(state);
            WorldGenService.SeedTerritoryOutposts(state); // FG8-GEN-02：阵营领地据点与零散前哨（v3 世界；幂等）
            // FG7-ENV-05：开局探索圆里的遗迹点 / 危害不在这里补登（此刻世界状态可能还没写完）——第一次揭开新区域前由 RevealArea 静默补登。
        }

        /// <summary>
        /// FG1-SIG-07（FG03 FGR-LOG-013“探索靠信号塔覆盖范围扩张”；DEBT-FG0ARCH04-06 的信号覆盖部分）：把一个圆记为已探索（只增不减，进存档）。
        /// 已经有一个完全罩住它的已探索圆时什么也不做（返回 false）。开销 O(已探索圆数)，只在覆盖源新接上网络时调用。
        /// </summary>
        public static bool RevealArea(CampaignState state, Vector2 center, float radius)
        {
            if (state == null || radius <= 0f)
            {
                return false;
            }
            CampaignFgStateDomains.EnsureAll(state);
            int cx = Mathf.RoundToInt(center.x);
            int cy = Mathf.RoundToInt(center.y);
            int r = Mathf.FloorToInt(radius);
            // FG7-ENV-05：先按已有的已探索圆补登遗迹 / 危害（新战役开局圆、旧档；不发通知），再追加新圆——只有新揭开的才发通知。
            Env.HomeExplorationService.EnsureBaseline(state);
            ExploredAreaRecord[] areas = state.Grid.Explored ?? Array.Empty<ExploredAreaRecord>();
            foreach (ExploredAreaRecord a in areas)
            {
                if (a == null)
                {
                    continue;
                }
                long dx = cx - a.CenterX;
                long dy = cy - a.CenterY;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d + r <= a.Radius)
                {
                    return false;
                }
            }
            var next = new ExploredAreaRecord[areas.Length + 1];
            Array.Copy(areas, next, areas.Length);
            next[areas.Length] = new ExploredAreaRecord { CenterX = cx, CenterY = cy, Radius = r };
            state.Grid.Explored = next;
            if (ReferenceEquals(state, _state) && _map != null)
            {
                _map.SetExplored(state.Grid.Explored);
            }
            RevealCount++;
            // FG7-ENV-05（FGR-ENV-051 / 060）：新揭开的遗迹点 / 危害记进存档并发通知。
            Env.HomeExplorationService.OnAreaRevealed(state, cx, cy, r);
            return true;
        }

        /// <summary>FG1-SIG-07：信号覆盖扩张探索的次数（自检读取）。</summary>
        public static int RevealCount { get; private set; }

        private static void EnsureStartExplored(CampaignState state)
        {
            if (state.Grid.Explored != null && state.Grid.Explored.Length > 0)
            {
                return;
            }
            GridCell core = CorePivot(state);
            state.Grid.Explored = new[]
            {
                new ExploredAreaRecord { CenterX = core.X, CenterY = core.Y, Radius = GridContent.TuningInt("grid.explored_radius_start") },
            };
        }

        /// <summary>按开局布局表生成开局预置建筑记录（Demo 的固定锚点建筑 → 格网建筑）。只生成、不写回状态。</summary>
        public static List<BuildingRecord> CreateStartBuildings(CampaignState state)
        {
            InitializeNewGrid(state);
            GridCell core = CorePivot(state);
            var list = new List<BuildingRecord>();
            foreach (StartLayout row in GridContent.StartLayout)
            {
                if (row.Kind != "building")
                {
                    continue;
                }
                BuildingGrid g = GridContent.Building(row.TypeId);
                int rot = GridMath.NormalizeRotation(row.Rotation);
                var pivot = new GridCell(core.X + row.OffsetX, core.Y + row.OffsetY);
                HomeValleyLayout.PowerProfile.TryGetValue(row.TypeId, out (float PowerDemand, int PowerPriority) profile);
                list.Add(new BuildingRecord
                {
                    BuildingId = Prefix + row.AnchorId,
                    BuildingTypeId = row.TypeId,
                    RegionId = HomeValleyLayout.RegionId,
                    Position = GridMath.FootprintCenter(pivot, g.FootprintW, g.FootprintH, rot),
                    Rotation = rot,
                    GridX = pivot.X,
                    GridY = pivot.Y,
                    Health = row.Health,
                    ConstructionState = row.State == "damaged" ? BuildingConstructionState.Damaged : BuildingConstructionState.Operational,
                    PowerPriority = profile.PowerPriority,
                    // 核心永远有电；其余先占位，进入家园时 HomeValleyPowerGrid.Recompute 按容量 / 优先级重新仲裁。
                    PowerState = row.TypeId == HomeValleyLayout.BuildingTypeCore ? BuildingPowerState.Powered : BuildingPowerState.NotApplicable,
                    Inventory = Array.Empty<CargoEntry>(),
                    QueueIds = Array.Empty<string>(),
                    BlockedReason = null,
                    InvestedScrap = 0,
                });
            }
            return list;
        }

        /// <summary>
        /// 旧档迁移：FG0-ARCH-04 之前的 v2 存档里建筑没有格网字段（GridState.LayoutVersion = 0）。按 Position 四舍五入得到枢轴格、
        /// 朝向规整到 90° 的倍数、按占地重算中心，再补开局已探索区域与地形来源。幂等；新战役不会走到这里（布局版本已写）。
        /// 迁移不删除任何记录：即使（理论上）两座建筑迁移后重叠，也只记 Warning，由自检发现，不让读档失败。
        /// </summary>
        public static void EnsureMigrated(CampaignState state)
        {
            if (state?.Grid == null || state.Grid.LayoutVersion >= LayoutVersion)
            {
                return;
            }
            bool any = false;
            foreach (BuildingRecord b in state.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (b == null || b.RegionId != HomeValleyLayout.RegionId)
                {
                    continue;
                }
                any = true;
                int rot = GridMath.NormalizeRotation(b.Rotation);
                GridCell pivot = GridCell.FromWorld(b.Position);
                b.GridX = pivot.X;
                b.GridY = pivot.Y;
                b.Rotation = rot;
                if (GridContent.TryGetBuilding(b.BuildingTypeId, out BuildingGrid g))
                {
                    b.Position = GridMath.FootprintCenter(pivot, g.FootprintW, g.FootprintH, rot);
                }
            }
            EnsureStartExplored(state);
            if (string.IsNullOrEmpty(state.Grid.TerrainSourceId))
            {
                // FG0-ARCH-05：FG0-ARCH-04 之前的存档生成器版本都是 0 → 原型地形；版本 >= 1 的战役（还没进过家园）→ 世界生成器。
                state.Grid.TerrainSourceId = state.World != null && state.World.GeneratorVersion >= 1 ? WorldTerrainSource.Id : GridTerrainPrototype.Id;
            }
            state.Grid.LayoutVersion = LayoutVersion;
            if (any)
            {
                Log.Info("[HomeGridService] 旧存档的家园建筑已迁移到格网（按位置取枢轴格，朝向规整到 90°）。");
            }
        }

        // ── 查询 ─────────────────────────────────────────────────────────────────

        /// <summary>归还核心的占地范围（叠加层画核心通道用）；没有核心返回 false。</summary>
        public static bool TryGetCoreBounds(CampaignState state, out GridCell min, out GridCell max)
        {
            MapFor(state);
            min = _coreMin;
            max = _coreMax;
            return _hasCore;
        }

        /// <summary>
        /// FG3-LOG-09（FGR-SYS-042 热更层与建筑数无关）：只在“索引已经为这份战役、这份建筑记录数组建好”时用 ID 索引查（O(1)），
        /// 否则返回 false 让调用方自己线性查——查询里不顺带换绑格网或重建索引（调用方可能拿着克隆 / 刚读出来还没绑定的战役）。
        /// 索引只含家园的建筑记录；返回 true 但 <paramref name="building"/> 为 null = 家园里没有这个 ID。
        /// </summary>
        public static bool TryFindIndexed(CampaignState state, string buildingId, out BuildingRecord building)
        {
            building = null;
            if (!IndexBoundTo(state))
            {
                return false;
            }
            if (buildingId != null)
            {
                ById.TryGetValue(buildingId, out building);
            }
            return true;
        }

        /// <summary>FG3-LOG-09：取料点候选（归还核心 + 所有仓库，调用方自己判断是否运转中）。索引没绑到这份战役时返回 null。</summary>
        public static IReadOnlyList<BuildingRecord> IndexedStorageCandidates(CampaignState state) => IndexBoundTo(state) ? StorageCandidates : null;

        private static bool IndexBoundTo(CampaignState state) =>
            state != null && _map != null && ReferenceEquals(state, _state) && ReferenceEquals(_recordsRef, state.BuildingRecords);

        public static BuildingRecord FindBuilding(CampaignState state, string buildingId)
        {
            MapFor(state);
            return buildingId != null && ById.TryGetValue(buildingId, out BuildingRecord b) ? b : null;
        }

        /// <summary>格子上的建筑；空格返回 null。</summary>
        public static BuildingRecord BuildingAt(CampaignState state, GridCell cell)
        {
            string id = MapFor(state).OccupantAt(cell);
            return id != null && ById.TryGetValue(id, out BuildingRecord b) ? b : null;
        }

        /// <summary>某类建筑的现有数量（含规划中、施工中的）。O(1)。</summary>
        public static int CountOfType(CampaignState state, string typeId)
        {
            MapFor(state);
            return typeId != null && TypeCounts.TryGetValue(typeId, out int n) ? n : 0;
        }

        public static bool IsUnlocked(CampaignState state, BuildingGrid row) => BuildCatalog.IsUnlocked(state, row.UnlockRule);

        /// <summary>玩家可以在建造模式里选的建筑（按表顺序）。</summary>
        public static void PlaceableTypes(List<BuildingGrid> into)
        {
            into.Clear();
            foreach (BuildingGrid g in GridContent.Buildings)
            {
                if (g.Placeable == 1)
                {
                    into.Add(g);
                }
            }
        }

        /// <summary>建筑占地格（当前朝向）。</summary>
        public static void FootprintOf(BuildingRecord b, List<GridCell> into)
        {
            BuildingGrid g = GridContent.Building(b.BuildingTypeId);
            GridMath.FootprintCells(new GridCell(b.GridX, b.GridY), g.FootprintW, g.FootprintH, GridMath.NormalizeRotation(b.Rotation), into);
        }

        /// <summary>某类建筑放在（枢轴格, 朝向）时的端口世界格与朝向。</summary>
        public static void PortsFor(string typeId, GridCell pivot, int rotation, List<PortPlacement> into)
        {
            into.Clear();
            foreach (BuildingPort p in GridContent.PortsOf(typeId))
            {
                GridMath.TryParseDir(p.Dir, out GridDir dir);
                into.Add(new PortPlacement(p.Id, GridMath.PortCell(pivot, p.LocalX, p.LocalY, rotation), GridMath.RotateDir(dir, rotation), p.Kind == "out"));
            }
        }

        public static void PortsOf(BuildingRecord b, List<PortPlacement> into) =>
            PortsFor(b.BuildingTypeId, new GridCell(b.GridX, b.GridY), GridMath.NormalizeRotation(b.Rotation), into);

        /// <summary>建筑名（当前语言）。</summary>
        public static string DisplayName(string typeId) =>
            FgContentTables.TryGetBuilding(typeId, out GameConfig.fg.Building row) ? Localization.GameText.Get(row.NameKey) : typeId ?? string.Empty;

        // ── 放置校验（FGR-LOG-003、012、013）──────────────────────────────────────────

        /// <summary>FG4-ECO-02：requiredTerrain（“a|b”）→ 地形编码位掩码（编码 0～31）。</summary>
        public static int RequiredTerrainMask(string required)
        {
            int mask = 0;
            if (string.IsNullOrEmpty(required) || required == "any")
            {
                return 0;
            }
            foreach (string part in required.Split('|'))
            {
                if (GridContent.TryTerrainCode(part.Trim(), out byte code) && code < 32)
                {
                    mask |= 1 << code;
                }
            }
            return mask;
        }

        /// <summary>FG4-ECO-02：requiredTerrain 的地形名（当前语言，“金属矿脉或稀土矿脉”）。</summary>
        public static string RequiredTerrainNames(string required)
        {
            var parts = new List<string>(2);
            foreach (string part in (required ?? string.Empty).Split('|'))
            {
                if (GridContent.TryTerrainCode(part.Trim(), out byte code) && GridContent.TerrainByCode(code) is GridTerrain t)
                {
                    parts.Add(Localization.GameText.Get(t.NameKey));
                }
                else if (!string.IsNullOrEmpty(part))
                {
                    parts.Add(part);
                }
            }
            return string.Join(Localization.GameText.Get("grid.terrain.or"), parts);
        }

        /// <summary>
        /// 校验把 <paramref name="typeId"/> 以（枢轴格, 朝向）放下是否合法，逐格给出原因。
        /// <paramref name="asPlayerPlacement"/>：true = 玩家新放置（要求可放置、已解锁、未到上限）；false = 移动 / 旋转已有建筑。
        /// <paramref name="ignoreBuildingId"/>：校验时忽略的建筑（旋转自己时不与自己冲突）。
        /// <paramref name="checkCost"/>：是否校验废料够不够（旋转不花钱）。
        /// </summary>
        public static GridPlacementResult ValidatePlacement(CampaignState state, string typeId, GridCell pivot, int rotation,
            bool asPlayerPlacement = true, string ignoreBuildingId = null, bool checkCost = true, GridPlacementResult into = null,
            string ignoreBuildingId2 = null)
        {
            GridPlacementResult r = into ?? new GridPlacementResult();
            r.TypeId = typeId;
            r.Pivot = pivot;
            r.Rotation = GridMath.NormalizeRotation(rotation);
            r.Cells.Clear();
            r.CellOk.Clear();
            r.Reasons.Clear();
            r.Warnings.Clear();
            r.Notes.Clear();
            r.ScrapCost = 0;
            r.BuildSeconds = 0f;

            HomeGridMap map = MapFor(state);
            if (!GridContent.TryGetBuilding(typeId, out BuildingGrid g))
            {
                r.Add(GridReason.Of(GridBlockReason.UnknownType));
                return r;
            }
            if (HomeValleyLayout.BuildProfile.TryGetValue(typeId, out (int ScrapCost, float Seconds) cost))
            {
                r.ScrapCost = cost.ScrapCost;
                r.BuildSeconds = cost.Seconds;
            }

            if (asPlayerPlacement)
            {
                if (g.Placeable != 1)
                {
                    r.Add(GridReason.Of(GridBlockReason.NotPlaceable));
                }
                else if (!IsUnlocked(state, g))
                {
                    r.Add(new GridReason(GridBlockReason.Locked, "grid.reason.locked", g.UnlockHintKey));
                }
                else if (g.MaxCount > 0 && CountOfType(state, typeId) >= g.MaxCount)
                {
                    r.Add(new GridReason(GridBlockReason.MaxCount, "grid.reason.max_count", g.MaxCount.ToString()));
                }
                else if (!Defense.TurretService.HasPlaceableBlueprint(state, typeId, out GridReason turretReason))
                {
                    r.Add(turretReason); // FG6-DEF-01：炮塔座要有能装的固定底盘蓝图（主组件决定轻型 / 重型），没有时写明怎么配一张。
                }
            }

            int blockLevel = GridContent.TuningInt("grid.pollution_block_level");
            int ring = GridContent.TuningInt("grid.core_reserve_ring");
            bool reserveApplies = typeId != HomeValleyLayout.BuildingTypeCore && _hasCore;
            // FG4-ECO-02：requiredTerrain 可以写多种资源点地形（“|”分隔，例如提取钻 ore_metal|ore_rare）——至少一格压在其中任一种上。
            bool needsTerrain = g.RequiredTerrain != "any";
            int requiredMask = needsTerrain ? RequiredTerrainMask(g.RequiredTerrain) : 0;
            bool requiredFound = false;

            CollectObstacles(state, ignoreBuildingId, ignoreBuildingId2);
            bool restoreBatch = _obstacleBatch && (ignoreBuildingId != null || ignoreBuildingId2 != null);
            GridMath.FootprintCells(pivot, g.FootprintW, g.FootprintH, r.Rotation, r.Cells);
            CollectRelicGuards(state, r.Cells);
            int worldLimit = GridContent.TuningInt("world.coord_limit");
            int warnLevel = GridContent.TuningInt("grid.pollution_warn_level");
            int lightPolluted = 0;
            int lightLevel = 0;
            // FG7-ENV-04（FGR-ENV-040 / FGR-LOG-012）：2 级及以上不能建造，只豁免净化塔（传送带走自己的逐格校验，本来就不拦）。
            bool pollutionExempt = Env.PurificationService.IsPollutionExempt(typeId);
            int exemptLevel = 0;
            // FG11-REG-01（FG-GAP-164 三选一的第 3 项，按推荐默认执行 2026-11-17，待用户确认）：有防腐涂层后，信号中继可以建在 1～2 级污染上
            // （沉淀湖湖区不再“一进湖就失联”）；3 级与其它建筑照旧。只改中继这一种建筑的阻挡等级。
            bool relay = typeId == HomeValleyLayout.BuildingTypeSignalRelay;
            int relayBlock = relay && Env.AcidMarshService.HasCoating(state) ? Math.Max(blockLevel, GridContent.TuningInt("grid.relay_coated_block_level")) : blockLevel;
            bool relayCoatedUsed = false;
            bool relayNeedsCoating = false;
            int relayTooPolluted = 0; // FG-GAP-239：涂层也压不上的污染等级（> 0 时提示中继模块）
            for (int i = 0; i < r.Cells.Count; i++)
            {
                GridCell c = r.Cells[i];
                if (!WorldCoord.WithinLimit(c, worldLimit))
                {
                    // FG0-ARCH-05（FGR-GEN-051）：超出世界坐标上限——不去生成那里的区块，直接给原因。
                    r.Add(new GridReason(GridBlockReason.WorldLimit, "grid.reason.world_limit", worldLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    r.CellOk.Add(false);
                    continue;
                }
                HomeGridMap.Chunk chunk = map.ChunkAt(c, out int idx);
                bool ok = true;
                if (chunk.Explored[idx] == 0)
                {
                    r.Add(GridReason.Of(GridBlockReason.Fog));
                    ok = false;
                }
                if (reserveApplies && c.X >= _coreMin.X - ring && c.X <= _coreMax.X + ring && c.Y >= _coreMin.Y - ring && c.Y <= _coreMax.Y + ring)
                {
                    r.Add(new GridReason(GridBlockReason.CoreReserve, "grid.reason.core_reserve", ring.ToString()));
                    ok = false;
                }
                byte t = chunk.Terrain[idx];
                GridTerrain terrain = GridContent.TerrainByCode(t);
                if (terrain == null || terrain.Buildable != 1)
                {
                    r.Add(new GridReason(GridBlockReason.Terrain, "grid.reason.terrain", terrain != null ? terrain.NameKey : t.ToString()));
                    ok = false;
                }
                if (needsTerrain && t < 32 && (requiredMask & (1 << t)) != 0)
                {
                    requiredFound = true;
                }
                byte p = chunk.Pollution[idx];
                if (p >= blockLevel && pollutionExempt)
                {
                    exemptLevel = Math.Max(exemptLevel, p);
                }
                else if (relay && p >= blockLevel && p < relayBlock)
                {
                    relayCoatedUsed = true; // 防腐涂层：中继可以压在这一格上
                }
                else if (p >= blockLevel)
                {
                    relayNeedsCoating |= relay && relayBlock == blockLevel && p < GridContent.TuningInt("grid.relay_coated_block_level");
                    relayTooPolluted = relay && p >= GridContent.TuningInt("grid.relay_coated_block_level") ? Math.Max(relayTooPolluted, p) : relayTooPolluted;
                    r.Add(new GridReason(GridBlockReason.Pollution, "grid.reason.pollution", p.ToString()));
                    ok = false;
                }
                else if (warnLevel > 0 && p >= warnLevel)
                {
                    lightPolluted++;
                    lightLevel = Math.Max(lightLevel, p);
                }
                int occ = chunk.Occupancy[idx];
                if (occ != 0)
                {
                    string other = map.OccupantId(occ);
                    if (other != ignoreBuildingId && other != ignoreBuildingId2)
                    {
                        string otherType = other != null && ById.TryGetValue(other, out BuildingRecord ob) ? ob.BuildingTypeId : null;
                        r.Add(new GridReason(GridBlockReason.Occupied, "grid.reason.occupied", otherType != null ? DisplayName(otherType) : other ?? string.Empty));
                        ok = false;
                    }
                }
                if (chunk.Belt[idx] != 0)
                {
                    r.Add(GridReason.Of(GridBlockReason.OccupiedBelt));
                    ok = false;
                }
                if (chunk.Pipe[idx] != 0)
                {
                    r.Add(GridReason.Of(GridBlockReason.OccupiedPipe));
                    ok = false;
                }
                for (int k = 0; k < Obstacles.Count; k++)
                {
                    Obstacle o = Obstacles[k];
                    if (Math.Max(Math.Abs(c.X - o.Cell.X), Math.Abs(c.Y - o.Cell.Y)) <= o.Radius)
                    {
                        r.Add(new GridReason(GridBlockReason.Obstacle, "grid.reason.obstacle", o.NameKey));
                        ok = false;
                        break;
                    }
                }
                // FG8-EXP-04（FG-GAP-127）：没回收的遗迹点 / 留着人类遗产的地方周围 relic.block_radius 格不能建造（与入口保护同一套逐格校验）。
                for (int k = 0; k < RelicGuards.Count; k++)
                {
                    GridCell rg = RelicGuards[k];
                    if (Math.Max(Math.Abs(c.X - rg.X), Math.Abs(c.Y - rg.Y)) <= _relicGuardRadius)
                    {
                        // 还没发现的遗迹点只给不带坐标的原因（审查 P2：不泄露迷雾里的点位）。
                        r.Add(k < RelicGuardKnown.Count && RelicGuardKnown[k]
                            ? new GridReason(GridBlockReason.RelicSite, "grid.reason.relic_site",
                                rg.X.ToString(System.Globalization.CultureInfo.InvariantCulture), rg.Y.ToString(System.Globalization.CultureInfo.InvariantCulture))
                            : GridReason.Of(GridBlockReason.RelicSite));
                        ok = false;
                        break;
                    }
                }
                // EMG4-TER-01（FGR-EMG-152，FG19 第 9 节“熔坑出现在建筑格”）：熔坑上的空格不能建造——新放置、搬迁、挪规划、旋转多占的格都拦；
                // 只有这座建筑（或它的规划 / 搬迁源）现在就占着的格放行：已有建筑不受影响（原地旋转 / 升级照常）。
                bool ownCell = occ != 0 && map.OccupantId(occ) is string self && (self == ignoreBuildingId || self == ignoreBuildingId2);
                if (!ownCell && Emergence.SitePersistService.PitAtCell(c.X, c.Y))
                {
                    r.Add(GridReason.Of(GridBlockReason.MeltPit));
                    ok = false;
                }
                // FG15-SYS-01（DEBT-EMG2PERSIST01-01）：残骸 / 固态斑块上的空格同样不能建造（与熔坑同一条逐格校验，已有建筑占着的格放行）。
                if (!ownCell && Emergence.SitePersistService.PersistAtCell(c.X, c.Y))
                {
                    r.Add(GridReason.Of(GridBlockReason.PersistItem));
                    ok = false;
                }
                // FG13-FAC-01（FG09 第 8 章）：灭活焦土上的空格不能建造（内核段 42 的焦土格，与熔坑同一条逐格校验；已有建筑占着的格放行）。
                if (!ownCell && Combat.CombatSite.InertHomeCell(c.X, c.Y))
                {
                    r.Add(GridReason.Of(GridBlockReason.InertGround));
                    ok = false;
                }
                // FG8-GEN-02（卡片负向“室内入口被己方建筑堵住 → 入口保护范围内禁止建造，并说明原因”）：与上面同一套逐格校验，不另写判定。
                for (int k = 0; k < EntranceGuards.Count; k++)
                {
                    EntranceGuard e = EntranceGuards[k];
                    long ex = c.X - e.X;
                    long ey = c.Y - e.Y;
                    if (ex * ex + ey * ey <= (long)e.Radius * e.Radius)
                    {
                        r.Add(new GridReason(GridBlockReason.EntranceProtect, "grid.reason.entrance_protect", e.NameKey, e.Radius.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                        ok = false;
                        break;
                    }
                }
                r.CellOk.Add(ok);
            }

            if (needsTerrain && !requiredFound)
            {
                // 卡片“采集建筑只能放在资源点上，并说明原因”：写明要放在哪种地形上，以及为什么（生产建筑表的 placeHintKey）。
                string names = RequiredTerrainNames(g.RequiredTerrain);
                if (Economy.ProducerCatalog.TryGet(typeId, out Economy.ProducerDef pd) && pd.PlaceHintKey != "prod.place.any")
                {
                    r.Add(new GridReason(GridBlockReason.NeedsTerrain, "grid.reason.needs_terrain_why", names, pd.PlaceHintKey));
                }
                else
                {
                    r.Add(new GridReason(GridBlockReason.NeedsTerrain, "grid.reason.needs_terrain", names));
                }
            }
            else if (needsTerrain || Economy.ProducerCatalog.IsProducer(typeId))
            {
                // FG4-ECO-02：放置预览写出脚下的资源（回收站：废墟格数与储量；提取钻：矿脉与产出）。
                Economy.ProductionService.AddPlacementNotes(state, typeId, r.Cells, r.Notes);
            }

            // FG3-LOG-01：装配站 / 仓库的出口通道随建筑旋转 / 搬迁——新姿态下出口不能被别的建筑压住、不能落在机器走不了的地形上。
            string exitOwner = ExitOwnerFor(typeId, ignoreBuildingId, ignoreBuildingId2);
            if (exitOwner != null)
            {
                ValidateExitAt(map, exitOwner, pivot, r.Rotation, ignoreBuildingId, ignoreBuildingId2, r);
            }

            // FGR-LOG-012：污染 1 级的格子可以建造，但建筑受天气损伤加倍——只警告，不阻止。
            if (lightPolluted > 0)
            {
                r.Warnings.Add(Localization.GameText.Format("grid.warn.pollution", lightPolluted, lightLevel));
            }
            if (relayCoatedUsed)
            {
                r.Notes.Add(Localization.GameText.Format("grid.note.relay_coated", (relayBlock - 1).ToString()));
            }
            else if (relayNeedsCoating)
            {
                r.Notes.Add(Localization.GameText.Format("grid.note.relay_needs_coating", (GridContent.TuningInt("grid.relay_coated_block_level") - 1).ToString()));
            }
            if (relayTooPolluted > 0)
            {
                // FG11-E2E-01（FG-GAP-239）：热寂数据城内部（距离 +2、领地 +1）与外圈危害带都是 3 级——中继塔进不去，正式出路是外缘有电的 T2 信号塔（500 格）或机器结构槽的信号中继模块
                r.Notes.Add(Localization.GameText.Format("grid.note.relay_module_hint", relayTooPolluted.ToString(), Signal.SignalCoverageService.TowerT2Radius.ToString("0", System.Globalization.CultureInfo.InvariantCulture)));
            }
            if (exemptLevel > 0)
            {
                r.Notes.Add(Localization.GameText.Format("purify.place.exempt", exemptLevel)); // FG7-ENV-04：净化塔压在重污染上是允许的，写明（不是警告）
            }
            if (pollutionExempt)
            {
                // 修复轮 1（FG00 B06 / B11）：塔可以压在重污染上，管线不能——冷却液口外那一格 2 级以上时警告（旋转 / 放到边缘），不让玩家照提示放进死局。
                Env.PurificationService.AddIntakeWarning(state, typeId, pivot, r.Rotation, r.Warnings);
            }

            if (restoreBatch)
            {
                CollectObstacles(state, null, null); // 批内：障碍表还原成“不忽略任何建筑”的口径
            }
            // FG3-LOG-02（FGR-LOG-003“不足也允许放置虚影”、FGR-LOG-006）：库存不够不再拦截——只警告，放下后虚影等材料，有货自动开工。
            // FG-GAP-253：创造模式资源无限，不弹缺料警告。
            if (checkCost && r.ScrapCost > 0 && state.Scrap < r.ScrapCost && !CreativeModeService.IsCreativeInfiniteResources(state))
            {
                r.Warnings.Add(Localization.GameText.Format("grid.warn.short_materials", r.ScrapCost.ToString(),
                    Mathf.FloorToInt(state.Scrap).ToString(), (r.ScrapCost - Mathf.FloorToInt(state.Scrap)).ToString()));
            }
            return r;
        }

        /// <summary>
        /// FG0-ARCH-02：一格传送带能不能放。与建筑放置同一套逐格规则：世界坐标上限、迷雾、地形可建、建筑占用、
        /// 已有传送带 / 管线、开局锚点障碍（残骸、靶、出口）。与建筑不同的两条：① 传送带**可以**放在归还核心外的保留通道上——
        /// 通道留给机器通行，地面传送带不挡路；否则核心的输入端口（在通道里）永远接不上带（FG00 B11 软锁）。
        /// ② 污染不拦传送带：FGR-LOG-012 / FGR-ENV-040 原文“2 级及以上不能建造（净化塔和传送带除外）”——带子要能穿过污染带把
        /// 远处资源运回家；1 级的“天气损伤加倍”只针对建筑，传送带没有这条警告。
        /// </summary>
        public static GridPlacementResult ValidateBeltCell(CampaignState state, GridCell cell, GridPlacementResult into = null)
        {
            GridPlacementResult r = into ?? new GridPlacementResult();
            r.TypeId = "belt";
            r.Pivot = cell;
            r.Rotation = 0;
            r.Cells.Clear();
            r.CellOk.Clear();
            r.Reasons.Clear();
            r.ScrapCost = 0;
            r.BuildSeconds = 0f;
            r.Cells.Add(cell);
            if (state == null)
            {
                r.Add(GridReason.Of(GridBlockReason.NoRegion));
                r.CellOk.Add(false);
                return r;
            }
            HomeGridMap map = MapFor(state);
            int worldLimit = GridContent.TuningInt("world.coord_limit");
            if (!WorldCoord.WithinLimit(cell, worldLimit))
            {
                r.Add(new GridReason(GridBlockReason.WorldLimit, "grid.reason.world_limit", worldLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                r.CellOk.Add(false);
                return r;
            }
            if (!_obstacleBatch)
            {
                CollectObstacles(state, null, null);
            }
            HomeGridMap.Chunk chunk = map.ChunkAt(cell, out int idx);
            bool ok = true;
            if (chunk.Explored[idx] == 0)
            {
                r.Add(GridReason.Of(GridBlockReason.Fog));
                ok = false;
            }
            byte t = chunk.Terrain[idx];
            GridTerrain terrain = GridContent.TerrainByCode(t);
            if (terrain == null || terrain.Buildable != 1)
            {
                r.Add(new GridReason(GridBlockReason.Terrain, "grid.reason.terrain", terrain != null ? terrain.NameKey : t.ToString()));
                ok = false;
            }
            // 污染不检查：传送带豁免（FGR-LOG-012，见上方说明）。
            int occ = chunk.Occupancy[idx];
            if (occ != 0)
            {
                string other = map.OccupantId(occ);
                string otherType = other != null && ById.TryGetValue(other, out BuildingRecord ob) ? ob.BuildingTypeId : null;
                r.Add(new GridReason(GridBlockReason.Occupied, "grid.reason.occupied", otherType != null ? DisplayName(otherType) : other ?? string.Empty));
                ok = false;
            }
            if (chunk.Belt[idx] != 0)
            {
                r.Add(GridReason.Of(GridBlockReason.OccupiedBelt));
                ok = false;
            }
            if (chunk.Pipe[idx] != 0)
            {
                r.Add(GridReason.Of(GridBlockReason.OccupiedPipe));
                ok = false;
            }
            for (int k = 0; k < Obstacles.Count; k++)
            {
                Obstacle o = Obstacles[k];
                if (Math.Max(Math.Abs(cell.X - o.Cell.X), Math.Abs(cell.Y - o.Cell.Y)) <= o.Radius)
                {
                    r.Add(new GridReason(GridBlockReason.Obstacle, "grid.reason.obstacle", o.NameKey));
                    ok = false;
                    break;
                }
            }
            // EMG4-TER-01 修复轮 1（FGR-EMG-152“家园上不能建造”）：熔坑格也不能铺传送带；管线 / 泵 / 储罐 / 阀门经 ValidatePipeCell 同一条。
            if (Emergence.SitePersistService.PitAtCell(cell.X, cell.Y))
            {
                r.Add(GridReason.Of(GridBlockReason.MeltPit));
                ok = false;
            }
            if (Emergence.SitePersistService.PersistAtCell(cell.X, cell.Y))
            {
                r.Add(GridReason.Of(GridBlockReason.PersistItem)); // FG15-SYS-01（DEBT-EMG2PERSIST01-01）：残骸 / 固态斑块格也不能铺传送带 / 管线
                ok = false;
            }
            if (Combat.CombatSite.InertHomeCell(cell.X, cell.Y))
            {
                r.Add(GridReason.Of(GridBlockReason.InertGround)); // FG13-FAC-01：灭活焦土也不能铺传送带
                ok = false;
            }
            r.CellOk.Add(ok);
            return r;
        }

        /// <summary>
        /// FG3-LOG-05（FGR-LOG-040～043）：一格管线件（管线 / 泵 / 储罐 / 阀门）能不能放。与传送带同一套逐格规则（世界坐标上限、迷雾、地形可建、建筑 / 传送带 / 管线占用、
        /// 开局锚点，同样可以放进核心保留通道——通道留给机器通行，地面管线不挡路），再加两条：① 污染达到不可建等级拦管线（FGR-LOG-012 只豁免净化塔和传送带）；
        /// ② 泵必须压在某种流体的来源地形上（水源 / 油井，fg.TbFluid.sourceTerrain；FGR-LOG-041）。
        /// </summary>
        public static GridPlacementResult ValidatePipeCell(CampaignState state, GridCell cell, BinGames.Sim.Logistics.PipePieceKind kind, GridPlacementResult into = null)
        {
            GridPlacementResult r = ValidateBeltCell(state, cell, into);
            r.TypeId = "pipe";
            if (state == null || r.Reasons.Count > 0 && r.Reasons[0].Code == GridBlockReason.WorldLimit)
            {
                return r;
            }
            HomeGridMap.Chunk chunk = MapFor(state).ChunkAt(cell, out int idx);
            bool ok = r.CellOk.Count > 0 && r.CellOk[0];
            int blockLevel = GridContent.TuningInt("grid.pollution_block_level");
            byte p = chunk.Pollution[idx];
            if (p >= blockLevel)
            {
                r.Add(new GridReason(GridBlockReason.Pollution, "grid.reason.pollution", p.ToString()));
                ok = false;
            }
            if (kind == BinGames.Sim.Logistics.PipePieceKind.Pump && Logistics.PipeNetworkService.SourceFluidOfTerrain(chunk.Terrain[idx]) <= 0)
            {
                GridTerrain t = GridContent.TerrainByCode(chunk.Terrain[idx]);
                r.Add(new GridReason(GridBlockReason.PumpNeedsSource, "grid.reason.pump_needs_source", t != null ? t.NameKey : chunk.Terrain[idx].ToString()));
                ok = false;
            }
            if (r.CellOk.Count > 0)
            {
                r.CellOk[0] = ok;
            }
            return r;
        }

        /// <summary>不属于建筑、但不能被建筑压住的开局锚点：还没拆的残骸（拆解要走到跟前）、低威胁残骸靶（战斗目标）、
        /// 装配站与仓库的出口（新机器从这里出来、卸货走这里）。半径 = 开局布局 clearance 向下取整（切比雪夫距离）。
        /// 机器与地面物会移动，不进格网（机器寻路绕行由 FG0-ARCH-06 处理）。</summary>
        private readonly struct Obstacle
        {
            public readonly GridCell Cell;
            public readonly int Radius;
            public readonly string NameKey;

            public Obstacle(GridCell cell, int radius, string nameKey)
            {
                Cell = cell;
                Radius = radius;
                NameKey = nameKey;
            }
        }

        private static readonly List<Obstacle> Obstacles = new List<Obstacle>(8);

        /// <summary>FG3-LOG-07：一批格子校验（粘贴预览一次上千格）期间开局锚点障碍只收集一次（它们在这期间不会变）。</summary>
        private static bool _obstacleBatch;

        /// <summary>开始一批传送带 / 管线格校验：收集一次开局锚点障碍，之后 <see cref="ValidateBeltCell"/> 不再逐格重收。必须与 <see cref="EndCellBatch"/> 成对。
        /// 批内调用 <see cref="ValidatePlacement"/>（会带忽略参数重收）后障碍表按“不忽略任何建筑”重收一次，保证后面的格子口径不变。</summary>
        public static void BeginCellBatch(CampaignState state)
        {
            if (state == null)
            {
                return;
            }
            MapFor(state);
            CollectObstacles(state, null, null);
            _obstacleBatch = true;
        }

        public static void EndCellBatch()
        {
            _obstacleBatch = false;
        }

        /// <param name="ignoreOwner">正在旋转 / 搬迁的建筑：它自己的出口不挡它自己（出口会跟着它走，新位置的出口另行校验）。</param>
        /// <summary>FG8-GEN-02：室内入口的保护圈（入口格 + 半径 + 入口名文本键）。随障碍表一起收集：规划层没变时只是几次拷贝（入口只有一两个）。</summary>
        private readonly struct EntranceGuard
        {
            public readonly int X;
            public readonly int Y;
            public readonly int Radius;
            public readonly string NameKey;

            public EntranceGuard(int x, int y, int radius, string nameKey)
            {
                X = x;
                Y = y;
                Radius = radius;
                NameKey = nameKey;
            }
        }

        private static readonly List<EntranceGuard> EntranceGuards = new List<EntranceGuard>(4);

        /// <summary>FG8-GEN-02：这一格在不在某个室内入口的保护范围里（自检 / 悬停说明用；放置校验在逐格循环里同一判定）。返回入口的锚点。</summary>
        public static WorldGen.PlannedAnchor EntranceGuardAt(CampaignState state, GridCell c)
        {
            WorldGen.WorldPlan plan = WorldGenService.PlanFor(state);
            if (plan == null)
            {
                return null;
            }
            foreach (WorldGen.PlannedAnchor a in plan.Anchors)
            {
                if (!a.IsIndoorEntrance || a.ProtectRadius <= 0)
                {
                    continue;
                }
                Vector2 at = WorldGen.TerritoryAnchorChecks.EntryOf(state, a);
                long ex = c.X - Mathf.RoundToInt(at.x);
                long ey = c.Y - Mathf.RoundToInt(at.y);
                if (ex * ex + ey * ey <= (long)a.ProtectRadius * a.ProtectRadius)
                {
                    return a;
                }
            }
            return null;
        }

        private static void CollectEntranceGuards(CampaignState state)
        {
            EntranceGuards.Clear();
            WorldGen.WorldPlan plan = WorldGenService.PlanFor(state);
            if (plan == null)
            {
                return;
            }
            foreach (WorldGen.PlannedAnchor a in plan.Anchors)
            {
                if (a.IsIndoorEntrance && a.ProtectRadius > 0)
                {
                    Vector2 at = WorldGen.TerritoryAnchorChecks.EntryOf(state, a);
                    EntranceGuards.Add(new EntranceGuard(Mathf.RoundToInt(at.x), Mathf.RoundToInt(at.y), a.ProtectRadius, a.Row.NameKey));
                }
            }
        }

        private static readonly List<GridCell> RelicGuards = new List<GridCell>(4);
        private static readonly List<bool> RelicGuardKnown = new List<bool>(4);
        private static int _relicGuardRadius = 1;

        /// <summary>FG8-EXP-04（FG-GAP-127）：这次放置的占地方框（外扩 relic.block_radius）里挡建造的遗迹点 / 地上的遗产。O(方框里的分布格 + 关键物数)。</summary>
        private static void CollectRelicGuards(CampaignState state, List<GridCell> cells)
        {
            RelicGuards.Clear();
            RelicGuardKnown.Clear();
            if (state == null || cells == null || cells.Count == 0)
            {
                return;
            }
            _relicGuardRadius = Math.Max(0, GridContent.TuningInt("relic.block_radius"));
            int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
            foreach (GridCell c in cells)
            {
                minX = Math.Min(minX, c.X);
                minY = Math.Min(minY, c.Y);
                maxX = Math.Max(maxX, c.X);
                maxY = Math.Max(maxY, c.Y);
            }
            Env.HeritageService.BlockingPointsIn(state, minX - _relicGuardRadius, minY - _relicGuardRadius, maxX + _relicGuardRadius, maxY + _relicGuardRadius, RelicGuards, RelicGuardKnown);
        }

        private static void CollectObstacles(CampaignState state, string ignoreOwner, string ignoreOwner2)
        {
            Obstacles.Clear();
            CollectEntranceGuards(state);
            RegionRecord region = null;
            if (state.RegionRecords != null)
            {
                foreach (RegionRecord rr in state.RegionRecords)
                {
                    if (rr != null && rr.RegionId == HomeValleyLayout.RegionId)
                    {
                        region = rr;
                        break;
                    }
                }
            }
            GridCell core = CorePivot(state);
            foreach (StartLayout row in GridContent.StartLayout)
            {
                string nameKey;
                switch (row.Kind)
                {
                    case "wreckage":
                        if (region?.DestroyedNodeIds != null && Array.IndexOf(region.DestroyedNodeIds, row.AnchorId) >= 0)
                        {
                            continue; // 已拆解：空地可以用了。
                        }
                        nameKey = "grid.obstacle.wreckage";
                        break;
                    case "target":
                        nameKey = "grid.obstacle.target";
                        break;
                    case "exit":
                        // FG3-LOG-01：出口挂在所属建筑上（随它旋转 / 搬迁，DEBT-FG0ARCH04-03）；搬迁中的目标位置的出口同样预留。
                        AddExitObstacles(state, row, ignoreOwner, ignoreOwner2);
                        continue;
                    default:
                        continue;
                }
                Obstacles.Add(new Obstacle(new GridCell(core.X + row.OffsetX, core.Y + row.OffsetY), Mathf.FloorToInt(row.Clearance), nameKey));
            }
        }

        // ── 规划操作 ─────────────────────────────────────────────────────────────

        /// <summary>
        /// 放置（FGR-LOG-003 原型）：校验通过后生成规划中的建筑记录（占格）与一张新建工作单。
        /// <paramref name="machineLogicId"/> = 0：工作单进入待分配池，由空闲机器自动领取（ERD-WRK-002）；
        /// 非 0：玩家点选某台机器下令（Demo 建造位点选路径），直接指派。
        /// 废料在放置时预留（沿用 Demo 的资源账本流程）；取消时全额退回。
        /// </summary>
        public static GridOpResult TryPlace(CampaignState state, string typeId, GridCell pivot, int rotation, int machineLogicId = 0)
        {
            GridPlacementResult check = ValidatePlacement(state, typeId, pivot, rotation);
            if (!check.Ok)
            {
                return GridOpResult.Fail(check.Reasons[0], check);
            }
            string buildingId = NextBuildingId(state, typeId, out bool usedSerial);
            BuildingGrid g = GridContent.Building(typeId);
            Vector2 center = GridMath.FootprintCenter(pivot, g.FootprintW, g.FootprintH, check.Rotation);
            HomeValleyWorkOrders.WorkOrderOpResult order = HomeValleyWorkOrders.TryCreateBuildAt(state, typeId, buildingId,
                pivot, check.Rotation, center, machineLogicId);
            if (!order.Success)
            {
                if (usedSerial)
                {
                    state.Grid.NextInstanceSerial--; // 没有真的用掉这个序号（下次仍从同一号开始，存档里不留空洞）。
                }
                GridReason reason = CampaignEconomyLedger.TryParseShortfall(order.FailureReason, out _, out float need, out float have)
                    ? new GridReason(GridBlockReason.InsufficientScrap, "grid.reason.insufficient_scrap", need.ToString("0"), have.ToString("0"))
                    : new GridReason(GridBlockReason.Busy, "grid.reason.busy");
                return GridOpResult.Fail(reason, check);
            }
            MapFor(state); // 记录数组已替换 → 立即重建占用（下一次查询就能看到新建筑）。
            ClaimFootprint(state, check.Cells); // FG-GAP-015：压在新建筑占地上的地面物、机器挪到最近的空格。
            if (CreativeModeService.IsCreativeInstantBuild(state))
            {
                // FG-GAP-253（FGR-SBX-012）：创造模式瞬间建造，放下即完工、不消耗材料。
                CreativeModeService.CompleteBuildingInstantly(state, buildingId, order.WorkOrderId);
            }
            Core.GuidanceHooks.Raise(Core.GuidanceHooks.FirstPlacement);
            Core.GuidanceHooks.Raise(Core.GuidanceHooks.BuildFirstGhost); // FG3-LOG-02：放下的是施工虚影。
            return new GridOpResult(GridOpResult.Kind.Placed, buildingId, check);
        }

        private static string NextBuildingId(CampaignState state, string typeId, out bool usedSerial)
        {
            usedSerial = false;
            string canonical = Prefix + typeId;
            MapFor(state);
            if (!ById.ContainsKey(canonical))
            {
                return canonical;
            }
            usedSerial = true;
            string id;
            do
            {
                id = canonical + "#" + state.Grid.NextInstanceSerial++;
            } while (ById.ContainsKey(id));
            return id;
        }

        /// <summary>
        /// 旋转一座已有建筑 90°（顺时针，FGR-LOG-003“放置前后都能旋转”）：绕枢轴格转，新占地必须合法（不与别的建筑、
        /// 地形、迷雾、核心通道冲突），端口随之转向。核心不能旋转；正在维修 / 拆除的建筑要等完成。不花材料、不改设置。
        /// </summary>
        public static GridOpResult TryRotate(CampaignState state, string buildingId)
        {
            BuildingRecord b = FindBuilding(state, buildingId);
            if (b == null)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.NoBuilding));
            }
            if (b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.CannotRotateCore));
            }
            if (HasActiveOrder(state, b.BuildingId, WorkOrderKind.Repair) || HasActiveOrder(state, b.BuildingId, WorkOrderKind.Salvage))
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.Busy));
            }
            if (FindRelocationGhost(state, b.BuildingId) is BuildingRecord moving)
            {
                return GridOpResult.Fail(GridReason.Of(IsUpgradeGhost(moving) ? GridBlockReason.Upgrading : GridBlockReason.Relocating));
            }
            int oldRot = GridMath.NormalizeRotation(b.Rotation);
            return RotateTo(state, b, oldRot, GridMath.NormalizeRotation(oldRot + 90));
        }

        /// <summary>
        /// FG3-LOG-07（撤销 / 重做原地旋转）：把一座建筑直接转到 <paramref name="rotation"/>（一次校验新姿态，不经过中间朝向）。规则同 <see cref="TryRotate"/>。
        /// </summary>
        public static GridOpResult TryRotateTo(CampaignState state, string buildingId, int rotation)
        {
            BuildingRecord b = FindBuilding(state, buildingId);
            if (b == null)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.NoBuilding));
            }
            if (b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.CannotRotateCore));
            }
            if (HasActiveOrder(state, b.BuildingId, WorkOrderKind.Repair) || HasActiveOrder(state, b.BuildingId, WorkOrderKind.Salvage))
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.Busy));
            }
            if (FindRelocationGhost(state, b.BuildingId) is BuildingRecord moving)
            {
                return GridOpResult.Fail(GridReason.Of(IsUpgradeGhost(moving) ? GridBlockReason.Upgrading : GridBlockReason.Relocating));
            }
            int oldRot = GridMath.NormalizeRotation(b.Rotation);
            int newRot = GridMath.NormalizeRotation(rotation);
            if (oldRot == newRot)
            {
                return new GridOpResult(GridOpResult.Kind.Rotated, b.BuildingId);
            }
            return RotateTo(state, b, oldRot, newRot);
        }

        private static GridOpResult RotateTo(CampaignState state, BuildingRecord b, int oldRot, int newRot)
        {
            var pivot = new GridCell(b.GridX, b.GridY);
            GridPlacementResult check = ValidatePlacement(state, b.BuildingTypeId, pivot, newRot, asPlayerPlacement: false,
                ignoreBuildingId: b.BuildingId, checkCost: false);
            if (!check.Ok)
            {
                return GridOpResult.Fail(check.Reasons[0], check);
            }
            BuildingGrid g = GridContent.Building(b.BuildingTypeId);
            GridMath.FootprintCells(pivot, g.FootprintW, g.FootprintH, oldRot, Scratch);
            _map.Release(b.BuildingId, Scratch);
            b.Rotation = newRot;
            b.Position = GridMath.FootprintCenter(pivot, g.FootprintW, g.FootprintH, newRot);
            BuildingVisualFeed.Mark(b); // FG3-LOG-09：原地旋转，画面重画这一座
            _map.Occupy(b.BuildingId, check.Cells);
            ClaimFootprint(state, check.Cells);
            if (b.ConstructionState == BuildingConstructionState.Operational && HomeValleyPowerGrid.IsPowerRelevantType(b.BuildingTypeId))
            {
                HomeValleyPowerGrid.Recompute(state); // FG3-LOG-06：非正方形建筑转向后占地变了，可能进出电力覆盖。
            }
            return new GridOpResult(GridOpResult.Kind.Rotated, b.BuildingId, check);
        }

        /// <summary>这类建筑拆掉后本局能否再造回来：placeable=0（只作开局预置）的建筑不能。核心另有规则（不能拆）。
        /// 格网表没加载（Demo 旧自检的编辑模式）时按“能重建”处理，保持旧行为。</summary>
        public static bool IsRebuildable(string typeId) =>
            !GridContent.TryGetBuilding(typeId, out BuildingGrid g) || g.Placeable == 1;

        /// <summary>
        /// 禁止拆除的建筑（FG00 B11 软锁保底）：本局无法重建（placeable=0，只作开局预置）的全部建筑——
        /// 开局发电机、仓库、信号塔、装配站、解析台、维修台。核心另有规则（<see cref="GridBlockReason.CannotDemolishCore"/>）。
        /// 理由：目标清单每次实时判定（<c>CampaignObjectiveCatalog.AllItemsDone</c>，单项达成不锁存），并按类型找开局建筑
        /// （OBJ-01 发电机、OBJ-02 仓库 + 装配站、OBJ-04 信号塔、OBJ-06 起解析台……）；拆掉任何一座本局造不回来的建筑，
        /// 引用它的目标就永远完不成，战役卡死。拆掉维修台 / 仓库还会让维修、入库永久失效。
        /// 这是原型期限制：FG3-LOG-01 / FG4 把这些建筑改成可放置后，本判定随 placeable=1 自动放开（见 DEBT-FG0ARCH04-08）。
        /// 所有拆除入口（拆除模式、Demo 的“点选机器再点建筑”）都经 <see cref="HomeValleyWorkOrders.TryCreateDemolishBuilding"/> 检查这一条。
        /// </summary>
        public static bool IsDemolishForbidden(string typeId) =>
            typeId != HomeValleyLayout.BuildingTypeCore && !IsRebuildable(typeId);

        /// <summary>拆除前是否需要二次确认（FGR-LOG-007；FG00 B04）：关键建筑（critical=1，目前可拆的只有信标），
        /// 以及 FG3-LOG-06 起“拆掉会让电网断开 / 让正在用电或发电的建筑失去电网连接”的电力节点（电塔）。
        /// 只对“真的会拆”的情况返回 true（禁止拆除的建筑直接拒绝，不弹确认）。</summary>
        public static bool DemolishNeedsConfirm(CampaignState state, string buildingId)
        {
            BuildingRecord b = FindBuilding(state, buildingId);
            if (b == null || b.ConstructionState != BuildingConstructionState.Operational
                || FindActiveDemolish(state, buildingId) != null
                || IsDemolishForbidden(b.BuildingTypeId)
                || FindRelocationGhost(state, buildingId) != null) // FG3-LOG-07：搬迁 / 升级中的建筑点拆除 = 拒绝 / 取消升级，都不是真的拆
            {
                return false;
            }
            return (GridContent.TryGetBuilding(b.BuildingTypeId, out BuildingGrid g) && g.Critical == 1)
                   || HomeValleyPowerGrid.TryGetRemovalImpact(state, buildingId, out _, out _, out _)
                   || Economy.ProductionService.HeldFluidMl(state, b, null) > 0; // FG4-ECO-05（FG-GAP-094）：流体口里有存量，拆除会排空。
        }

        /// <summary>
        /// 拆除模式点一座建筑（切换语义，可逆）：
        /// - 已标记拆除 → 取消标记（撤回拆除工作单）；
        /// - 规划中 / 施工中（还没建成）→ 取消规划，预留的废料全额退回，记录与占格一起移除；
        /// - 已建成 → 生成拆除工作单（待分配池，机器上门拆除；返还沿用 Demo 规则：实际投入的一半，FG3-LOG-02 改为全额）；
        /// - 核心不能拆；本局无法重建的开局建筑不能拆（<see cref="IsDemolishForbidden"/>，FG00 B11）；受损的建筑先修复（Demo 规则）。
        /// </summary>
        public static GridOpResult TryToggleDemolish(CampaignState state, string buildingId)
        {
            BuildingRecord b = FindBuilding(state, buildingId);
            if (b == null)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.NoBuilding));
            }
            if (b.BuildingTypeId == HomeValleyLayout.BuildingTypeCore)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.CannotDemolishCore));
            }
            WorkOrderRecord demolish = FindActiveDemolish(state, buildingId);
            if (demolish != null)
            {
                HomeValleyWorkOrders.CancelOrder(state, demolish.WorkOrderId, MachinePositionOr(demolish, b.Position));
                return new GridOpResult(GridOpResult.Kind.DemolishUnmarked, buildingId);
            }
            if (b.ConstructionState == BuildingConstructionState.Planned || b.ConstructionState == BuildingConstructionState.MaterialReserved
                || b.ConstructionState == BuildingConstructionState.Building)
            {
                WorkOrderRecord build = FindActive(state, buildingId, WorkOrderKind.Build);
                if (build == null)
                {
                    return GridOpResult.Fail(GridReason.Of(GridBlockReason.Busy));
                }
                HomeValleyWorkOrders.CancelOrder(state, build.WorkOrderId, MachinePositionOr(build, b.Position));
                MapFor(state);
                return new GridOpResult(GridOpResult.Kind.PlanCancelled, buildingId);
            }
            if (FindRelocationGhost(state, b.BuildingId) is BuildingRecord upgrading && IsUpgradeGhost(upgrading))
            {
                // FG3-LOG-07：拆除模式点一座正在升级的建筑 = 取消升级（已到的差额材料全额退回，原建筑不受影响；与“在搬迁虚影上点拆除 = 取消搬迁”同理）。
                return TryToggleDemolish(state, upgrading.BuildingId);
            }
            if (IsDemolishForbidden(b.BuildingTypeId))
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.NotRebuildable));
            }
            if (FindRelocationGhost(state, b.BuildingId) != null)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.Relocating));
            }
            if (b.ConstructionState == BuildingConstructionState.Damaged)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.DemolishDamaged));
            }
            if (b.ConstructionState != BuildingConstructionState.Operational || HasActiveOrder(state, buildingId, WorkOrderKind.Repair))
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.Busy));
            }
            HomeValleyWorkOrders.WorkOrderOpResult created = HomeValleyWorkOrders.TryCreateDemolishBuilding(state, buildingId, 0);
            if (!created.Success)
            {
                return GridOpResult.Fail(GridReason.Of(GridBlockReason.Busy));
            }
            return new GridOpResult(GridOpResult.Kind.DemolishMarked, buildingId);
        }

        /// <summary>这座建筑是否已被标记拆除（有未结束的拆除工作单）。</summary>
        public static bool IsMarkedForDemolish(CampaignState state, string buildingId) => FindActiveDemolish(state, buildingId) != null;

        private static Vector2 MachinePositionOr(WorkOrderRecord order, Vector2 fallback) =>
            order.AssignedMachineLogicId > 0 && MachineRegistry.TryGetLivePosition(order.AssignedMachineLogicId, out Vector2 p) ? p : fallback;

        private static WorkOrderRecord FindActiveDemolish(CampaignState state, string buildingId) => FindActive(state, buildingId, WorkOrderKind.Salvage);

        private static bool HasActiveOrder(CampaignState state, string buildingId, WorkOrderKind kind) => FindActive(state, buildingId, kind) != null;

        private static WorkOrderRecord FindActive(CampaignState state, string targetId, WorkOrderKind kind)
        {
            if (state.WorkOrders == null)
            {
                return null;
            }
            foreach (WorkOrderRecord o in state.WorkOrders)
            {
                if (o != null && o.Kind == kind && o.TargetId == targetId
                    && o.State != WorkOrderState.Completed && o.State != WorkOrderState.Cancelled && o.State != WorkOrderState.Failed)
                {
                    return o;
                }
            }
            return null;
        }

        // ── 自检辅助 ─────────────────────────────────────────────────────────────

        /// <summary>按当前建筑记录从零重建一份占用快照（不动缓存），与缓存逐格比对用。</summary>
        public static Dictionary<GridCell, string> RebuildSnapshotFromRecords(CampaignState state)
        {
            var snap = new Dictionary<GridCell, string>();
            var cells = new List<GridCell>(32);
            foreach (BuildingRecord b in state.BuildingRecords ?? Array.Empty<BuildingRecord>())
            {
                if (b == null || b.RegionId != HomeValleyLayout.RegionId || !GridContent.TryGetBuilding(b.BuildingTypeId, out _))
                {
                    continue;
                }
                FootprintOf(b, cells);
                foreach (GridCell c in cells)
                {
                    // FG3-LOG-01：搬迁目标虚影与原建筑重叠的格子归原建筑（与占用重建同一规则）。
                    if (!string.IsNullOrEmpty(b.RelocateFromId) && snap.TryGetValue(c, out string owner) && owner == b.RelocateFromId)
                    {
                        continue;
                    }
                    snap[c] = b.BuildingId;
                }
            }
            return snap;
        }
    }
}
