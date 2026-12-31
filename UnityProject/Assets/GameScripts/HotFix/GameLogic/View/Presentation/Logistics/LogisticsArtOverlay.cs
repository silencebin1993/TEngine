using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using BinGames.Sim.Logistics;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign.Logistics;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.View.Presentation.Art
{
    /// <summary>
    /// 12 种正式 3D 物流模型（传送带 T1~T3、拐角、分流器、合流器、地下入口/出口、管线、泵、阀门、储罐）运行时 GPU 实例化叠层。
    /// 由 <see cref="PresentationArtModule"/> 生命周期驱动（受 pl.host &amp;&amp; pl.art 控制）。
    /// - 严格通过 <see cref="ArtViewFactory.ActiveSource"/> 加载并维护成对引用计数，禁用/切区/销毁归零；
    /// - 通过 <see cref="ArtMeshParts.TryGetParts"/> 抽取共享 Mesh/PBR 材质/局部矩阵，零材质克隆泄漏；
    /// - 仅在 BeltKernel.Revision / PipeKernel.Revision 或地形模式（GenV6）变化时重建 Matrix4x4 桶（稳态零重建、零 GC）；
    /// - 每帧按 1023 分批 + 视锥剔除调用 Graphics.RenderMeshInstanced；
    /// - 全部 8 种传送带模型加载完成前保持 BeltRenderer.SkipCells == false；全部 4 种管线模型加载完成前保持 PipeRenderer.SkipCells == false。
    /// - 阀门手轮（j_valve_spin）开启时随游戏时间轻转，关闭时垂直锁止。
    /// </summary>
    public sealed class LogisticsArtOverlay
    {
        public const int KindCount = 12;
        public const int BeltKindCount = 8;
        private const int MaxBatchSize = 1023;
        private const string ValveSpinJointName = "j_valve_spin";
        private static readonly Vector3 DefaultValvePivot = new Vector3(0f, 0.4f, 0f);
        private const float ValveSpinDegPerSec = 60f;
        private const float ValveClosedAngleDeg = 90f;
        // bld_player_tank_base 原始尺寸 2.00m × 1.63m × 2.00m；PipePieceKind.Tank 占 1×1 格，缩放到 0.96 格宽防穿邻格。
        private const float PipeTankUnitFootprintMeters = 2.0f;
        private const float PipeTankCellFillRatio = 0.96f;

        public enum LogisticsKind
        {
            BeltT1 = 0,
            BeltT2 = 1,
            BeltT3 = 2,
            BeltCorner = 3,
            Splitter = 4,
            Merger = 5,
            UndergroundIn = 6,
            UndergroundOut = 7,
            Pipe = 8,
            Pump = 9,
            Valve = 10,
            PipeTank = 11,
        }

        private static readonly string[] ContentIds =
        {
            "belt_t1",         // 0: lgs_player_belt_t1
            "belt_t2",         // 1: lgs_player_belt_t2
            "belt_t3",         // 2: lgs_player_belt_t3
            "belt_corner",     // 3: lgs_player_corner_base
            "splitter",        // 4: lgs_player_splitter
            "merger",          // 5: lgs_player_merger
            "underground_in",  // 6: lgs_player_underground_entry
            "underground_out", // 7: lgs_player_underground_exit
            "pipe",            // 8: lgs_player_pipe_base
            "pump",            // 9: lgs_player_pump
            "valve",           // 10: lgs_player_valve
            "tank",            // 11: bld_player_tank_base
        };

        private static readonly Quaternion[] DirRotations =
        {
            Quaternion.Euler(0f, 0f, 0f) * ArtViewFactory.ModelForwardAlignment,   // North (+Z)
            Quaternion.Euler(0f, 90f, 0f) * ArtViewFactory.ModelForwardAlignment,  // East (+X)
            Quaternion.Euler(0f, 180f, 0f) * ArtViewFactory.ModelForwardAlignment, // South (-Z)
            Quaternion.Euler(0f, 270f, 0f) * ArtViewFactory.ModelForwardAlignment, // West (-X)
        };

        private sealed class PartDrawInfo
        {
            public Mesh Mesh;
            public Material[] Materials;
            public Matrix4x4 RootLocalMatrix;
            public Bounds LocalBounds;
            public bool IsValveSpinPart;
        }

        private readonly GameObject[] _loadedPrefabs = new GameObject[KindCount];
        private readonly ArtMeshParts[] _meshParts = new ArtMeshParts[KindCount];
        private readonly PartDrawInfo[][] _partDraws = new PartDrawInfo[KindCount][];
        private readonly Quaternion[] _kindYawOffsets = new Quaternion[KindCount];
        private readonly List<Matrix4x4>[] _buckets = new List<Matrix4x4>[KindCount];
        private readonly List<bool> _valveOpenFlags = new List<bool>(64);
        private readonly List<int3> _beltCellScratch = new List<int3>(256);
        private readonly Dictionary<long, int> _beltCellDirs = new Dictionary<long, int>(256);
        private readonly Matrix4x4[] _batchMatrices = new Matrix4x4[MaxBatchSize];
        private readonly Plane[] _frustumPlanes = new Plane[6];

        private IArtAssetSource _boundSource;
        private BeltKernel _seenBeltKernel;
        private PipeKernel _seenPipeKernel;
        private BeltRenderer _lastBeltRenderer;
        private PipeRenderer _lastPipeRenderer;
        private int _seenBeltRevision = int.MinValue;
        private int _seenPipeRevision = int.MinValue;
        private bool _lastGenV6Active;
        private int _loadGeneration;
        private bool _enabled;
        private bool _loadStarted;
        private bool _loading;
        private float _valveSpinAngleDeg;

        public int LoadedKindCount { get; private set; }
        public int LoadedBeltKindCount { get; private set; }
        public int LoadedPipeKindCount { get; private set; }
        public bool AllBeltsLoaded => LoadedBeltKindCount == BeltKindCount;
        public bool AllPipesLoaded => LoadedPipeKindCount == (KindCount - BeltKindCount);
        public bool AllKindsLoaded => LoadedKindCount == KindCount;
        public bool IsEnabled => _enabled;
        public bool IsLoading => _loading;

        public int ActiveBeltInstanceCount { get; private set; }
        public int ActivePipeInstanceCount { get; private set; }
        public int BeltRebuildCount { get; private set; }
        public int PipeRebuildCount { get; private set; }
        public int LastDrawBatchCount { get; private set; }
        public int LastDrawnInstanceCount { get; private set; }

        public bool BeltSkipCellsActive =>
            (_lastBeltRenderer != null && _lastBeltRenderer.SkipCells)
            || (BeltNetworkService.Renderer != null && BeltNetworkService.Renderer.SkipCells);

        public bool PipeSkipCellsActive =>
            (_lastPipeRenderer != null && _lastPipeRenderer.SkipCells)
            || (PipeNetworkService.Renderer != null && PipeNetworkService.Renderer.SkipCells);

        public bool SkipCellsActive => BeltSkipCellsActive || PipeSkipCellsActive;

        public LogisticsArtOverlay()
        {
            for (int i = 0; i < KindCount; i++)
            {
                _buckets[i] = new List<Matrix4x4>(64);
                _kindYawOffsets[i] = Quaternion.identity;
            }
        }

        public static string GetContentId(int index) =>
            index >= 0 && index < KindCount ? ContentIds[index] : string.Empty;

        public int GetBucketCount(int index) =>
            index >= 0 && index < KindCount ? _buckets[index].Count : 0;

        public void OnEnable()
        {
            _enabled = true;
            _seenBeltRevision = int.MinValue;
            _seenPipeRevision = int.MinValue;
            _lastGenV6Active = false;
            _seenBeltKernel = null;
            _seenPipeKernel = null;
            _valveSpinAngleDeg = 0f;
            if (!_loadStarted && !AllKindsLoaded)
            {
                BeginLoadAll();
            }
        }

        public void OnDisable()
        {
            _enabled = false;
            ResetSkipCells();
            ReleaseAllAssets();
            _valveSpinAngleDeg = 0f;
        }

        public void Rebuild(RebuildReason reason)
        {
            if (reason == RebuildReason.OriginShift)
            {
                // 桶内存储世界坐标，提交时减去 ViewOrigin.Cells，原点平移无需重建桶。
                return;
            }

            if (reason == RebuildReason.Reload || reason == RebuildReason.SiteSwitch)
            {
                ResetSkipCells();
                ClearBuckets();
                _seenBeltKernel = null;
                _seenPipeKernel = null;
                _seenBeltRevision = int.MinValue;
                _seenPipeRevision = int.MinValue;
                _lastGenV6Active = false;
                _valveSpinAngleDeg = 0f;
                ReleaseAllAssets();
            }
        }

        /// <summary>非阻塞启动 11 种物流模型异步加载（不重复并发）。</summary>
        public void BeginLoadAll()
        {
            if (!_enabled || _loading || AllKindsLoaded)
            {
                return;
            }

            LoadAllAsync().Forget();
        }

        /// <summary>异步加载全部 11 种物流模型（可供自动化验证 await）。严格维护引用计数与世代号防复活。</summary>
        public async UniTask LoadAllAsync()
        {
            if (!_enabled)
            {
                return;
            }

            if (_loading)
            {
                int genWait = _loadGeneration;
                await UniTask.WaitUntil(() => !_loading || genWait != _loadGeneration);
                return;
            }

            if (AllKindsLoaded)
            {
                return;
            }

            IArtAssetSource source = ArtViewFactory.ActiveSource;
            if (_boundSource != null && !ReferenceEquals(_boundSource, source))
            {
                ReleaseAllAssets();
            }

            _boundSource = source;
            _loadStarted = true;
            _loading = true;
            int generation = _loadGeneration;

            try
            {
                ArtContentMap map = await ArtViewFactory.EnsureContentMapAsync();
                if (!_enabled || generation != _loadGeneration || map == null || !map.IsValid)
                {
                    return;
                }

                for (int i = 0; i < KindCount; i++)
                {
                    if (_loadedPrefabs[i] != null)
                    {
                        continue;
                    }

                    string contentId = ContentIds[i];
                    if (!map.TryResolveCatalogKey(contentId, out string location, out _))
                    {
                        continue;
                    }

                    GameObject prefab = null;
                    try
                    {
                        prefab = await source.LoadPrefabAsync(location);
                    }
                    catch (Exception)
                    {
                        prefab = null;
                    }

                    if (!_enabled || generation != _loadGeneration || !ReferenceEquals(source, _boundSource))
                    {
                        if (prefab != null)
                        {
                            source.Release(prefab);
                        }
                        return;
                    }

                    if (prefab == null)
                    {
                        continue;
                    }

                    if (!ArtMeshParts.TryGetParts(location, prefab, out ArtMeshParts parts, out _))
                    {
                        source.Release(prefab);
                        continue;
                    }

                    _loadedPrefabs[i] = prefab;
                    _meshParts[i] = parts;
                    _partDraws[i] = BuildPartDrawInfos(parts, i == (int)LogisticsKind.Valve);
                    float yawOffsetDeg = map.TryGet(contentId, out ArtContentMapEntry entry)
                        ? entry.visualYawOffsetDeg
                        : 0f;
                    _kindYawOffsets[i] = Mathf.Abs(yawOffsetDeg) > 1e-2f
                        ? Quaternion.Euler(0f, yawOffsetDeg, 0f)
                        : Quaternion.identity;
                    if (i < BeltKindCount)
                    {
                        _seenBeltRevision = int.MinValue;
                    }
                    else
                    {
                        _seenPipeRevision = int.MinValue;
                    }
                    RecountLoaded();
                }
            }
            finally
            {
                if (generation == _loadGeneration)
                {
                    _loading = false;
                }
            }
        }

        public void Tick(in PresentationFrame frame)
        {
            LastDrawBatchCount = 0;
            LastDrawnInstanceCount = 0;

            if (!_enabled || !frame.InWorld)
            {
                ResetSkipCells();
                return;
            }

            if (!_loadStarted && !_loading && !AllKindsLoaded)
            {
                BeginLoadAll();
            }

            if (!frame.Paused && frame.GameDt > 0f)
            {
                _valveSpinAngleDeg = Mathf.Repeat(_valveSpinAngleDeg + frame.GameDt * ValveSpinDegPerSec, 360f);
            }

            // 地形起伏模式（GenV6）切换时强制重采全部物流格高程。
            bool genV6Active = PlanetGroundSampler.IsActiveForObserved();
            if (genV6Active != _lastGenV6Active)
            {
                _lastGenV6Active = genV6Active;
                _seenBeltRevision = int.MinValue;
                _seenPipeRevision = int.MinValue;
            }

            // 1) 同步传送带桶（仅在 Revision 或内核实例变化时重建，稳态零重建）
            BeltKernel beltKernel = BeltNetworkService.IsRunning ? BeltNetworkService.Kernel : null;
            if (beltKernel != null)
            {
                if (!ReferenceEquals(beltKernel, _seenBeltKernel) || beltKernel.Revision != _seenBeltRevision)
                {
                    RebuildBeltBuckets(beltKernel);
                    _seenBeltKernel = beltKernel;
                    _seenBeltRevision = beltKernel.Revision;
                }
            }
            else if (_seenBeltKernel != null)
            {
                ClearBeltBuckets();
                _seenBeltKernel = null;
                _seenBeltRevision = int.MinValue;
            }

            // 2) 同步管线桶（仅在 Revision 或内核实例变化时重建，稳态零重建）
            PipeKernel pipeKernel = PipeNetworkService.IsRunning ? PipeNetworkService.Kernel : null;
            if (pipeKernel != null)
            {
                if (!ReferenceEquals(pipeKernel, _seenPipeKernel) || pipeKernel.Revision != _seenPipeRevision)
                {
                    RebuildPipeBuckets(pipeKernel);
                    _seenPipeKernel = pipeKernel;
                    _seenPipeRevision = pipeKernel.Revision;
                }
            }
            else if (_seenPipeKernel != null)
            {
                ClearPipeBuckets();
                _seenPipeKernel = null;
                _seenPipeRevision = int.MinValue;
            }

            // 3) 仅在对应类别全部模型就绪时接管并隐藏原 2D 底格（避免缺模时变空）
            UpdateSkipCells(beltKernel != null, pipeKernel != null);

            // 4) 提交 GPU 实例化绘制（无图形设备或无相机时跳过 GPU 调用，保留统计供 headless 自检）
            if (frame.Camera != null && SystemInfo.graphicsDeviceType != GraphicsDeviceType.Null)
            {
                SubmitDraw(frame.Camera);
            }
        }

        /// <summary>供自动化验证在构造测试内核后直接同步并提交一次渲染桶。</summary>
        public void SyncNow(BeltKernel beltKernel, PipeKernel pipeKernel, float beltCellSize = 1f, float pipeCellSize = 1f)
        {
            if (!_enabled)
            {
                return;
            }

            _lastGenV6Active = PlanetGroundSampler.IsActiveForObserved();

            if (beltKernel != null && !beltKernel.IsDisposed)
            {
                RebuildBeltBuckets(beltKernel, beltCellSize);
                _seenBeltKernel = beltKernel;
                _seenBeltRevision = beltKernel.Revision;
            }
            else
            {
                ClearBeltBuckets();
                _seenBeltKernel = null;
                _seenBeltRevision = int.MinValue;
            }

            if (pipeKernel != null)
            {
                RebuildPipeBuckets(pipeKernel, pipeCellSize);
                _seenPipeKernel = pipeKernel;
                _seenPipeRevision = pipeKernel.Revision;
            }
            else
            {
                ClearPipeBuckets();
                _seenPipeKernel = null;
                _seenPipeRevision = int.MinValue;
            }

            UpdateSkipCells(beltKernel != null && !beltKernel.IsDisposed, pipeKernel != null);
        }

        public void ResetSkipCells()
        {
            if (_lastBeltRenderer != null)
            {
                _lastBeltRenderer.SkipCells = false;
                _lastBeltRenderer = null;
            }

            if (BeltNetworkService.Renderer != null)
            {
                BeltNetworkService.Renderer.SkipCells = false;
            }

            if (_lastPipeRenderer != null)
            {
                _lastPipeRenderer.SkipCells = false;
                _lastPipeRenderer = null;
            }

            if (PipeNetworkService.Renderer != null)
            {
                PipeNetworkService.Renderer.SkipCells = false;
            }
        }

        public void ReleaseAllAssets()
        {
            _loadGeneration++;
            _loading = false;
            _loadStarted = false;

            ResetSkipCells();
            ClearBuckets();
            _seenBeltKernel = null;
            _seenPipeKernel = null;
            _seenBeltRevision = int.MinValue;
            _seenPipeRevision = int.MinValue;
            _lastGenV6Active = false;

            IArtAssetSource source = _boundSource;
            for (int i = 0; i < KindCount; i++)
            {
                GameObject prefab = _loadedPrefabs[i];
                if (prefab != null && source != null)
                {
                    source.Release(prefab);
                }

                _loadedPrefabs[i] = null;
                _meshParts[i] = null;
                _partDraws[i] = null;
                _kindYawOffsets[i] = Quaternion.identity;
            }

            _boundSource = null;
            LoadedKindCount = 0;
            LoadedBeltKindCount = 0;
            LoadedPipeKindCount = 0;
        }

        private void UpdateSkipCells(bool hasBeltKernel, bool hasPipeKernel)
        {
            BeltRenderer beltRenderer = BeltNetworkService.Renderer;
            if (!ReferenceEquals(_lastBeltRenderer, beltRenderer))
            {
                if (_lastBeltRenderer != null)
                {
                    _lastBeltRenderer.SkipCells = false;
                }
                _lastBeltRenderer = beltRenderer;
            }
            if (beltRenderer != null)
            {
                beltRenderer.SkipCells = _enabled && hasBeltKernel && AllBeltsLoaded;
            }

            PipeRenderer pipeRenderer = PipeNetworkService.Renderer;
            if (!ReferenceEquals(_lastPipeRenderer, pipeRenderer))
            {
                if (_lastPipeRenderer != null)
                {
                    _lastPipeRenderer.SkipCells = false;
                }
                _lastPipeRenderer = pipeRenderer;
            }
            if (pipeRenderer != null)
            {
                pipeRenderer.SkipCells = _enabled && hasPipeKernel && AllPipesLoaded;
            }
        }

        private void RebuildBeltBuckets(BeltKernel kernel, float cellSizeOverride = -1f)
        {
            ClearBeltBuckets();
            _beltCellDirs.Clear();
            _beltCellScratch.Clear();

            float cellSize = cellSizeOverride > 0f
                ? cellSizeOverride
                : BeltNetworkService.RenderSettings.CellSize;
            if (cellSize <= 0f)
            {
                cellSize = 1f;
            }

            kernel.CollectCells(_beltCellScratch, includeUnderground: false);
            int n = _beltCellScratch.Count;

            if (n <= 0)
            {
                BeltRebuildCount++;
                return;
            }

            // 第一遍：登记地面传送带格朝向，供拐角检测 O(1) 查邻格。
            for (int i = 0; i < n; i++)
            {
                int3 c = _beltCellScratch[i];
                int dir = c.z & 0xFF;
                _beltCellDirs[BeltDirs.Key(c.x, c.y)] = dir;
            }

            int emitted = 0;
            bool sampleGround = PlanetGroundSampler.IsActiveForObserved();
            for (int i = 0; i < n; i++)
            {
                int3 c = _beltCellScratch[i];
                int gx = c.x;
                int gy = c.y;
                int dir = c.z & 0xFF;
                int tier = Mathf.Clamp((c.z >> 8) & 0xFF, 0, 2);
                var kind = (BeltNodeKind)((c.z >> 16) & 0xFF);
                float wx = gx * cellSize;
                float wz = gy * cellSize;
                float wy = sampleGround ? PlanetGroundSampler.SampleY(wx, wz) : 0f;
                var pos = new Vector3(wx, wy, wz);

                switch (kind)
                {
                    case BeltNodeKind.Splitter:
                        _buckets[(int)LogisticsKind.Splitter].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Splitter, dir), Vector3.one));
                        emitted++;
                        break;

                    case BeltNodeKind.Merger:
                        _buckets[(int)LogisticsKind.Merger].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Merger, dir), Vector3.one));
                        emitted++;
                        break;

                    case BeltNodeKind.UndergroundIn:
                        _buckets[(int)LogisticsKind.UndergroundIn].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.UndergroundIn, dir), Vector3.one));
                        emitted++;
                        break;

                    case BeltNodeKind.UndergroundOut:
                        _buckets[(int)LogisticsKind.UndergroundOut].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.UndergroundOut, dir), Vector3.one));
                        emitted++;
                        break;

                    case BeltNodeKind.Underground:
                        break;

                    default:
                        if (TryDetectCorner(gx, gy, dir, out int entryEdge))
                        {
                            Quaternion cornerRot = CornerRotation(entryEdge, dir) * _kindYawOffsets[(int)LogisticsKind.BeltCorner];
                            _buckets[(int)LogisticsKind.BeltCorner].Add(Matrix4x4.TRS(pos, cornerRot, Vector3.one));
                        }
                        else
                        {
                            _buckets[tier].Add(Matrix4x4.TRS(pos, GetKindRotation(tier, dir), Vector3.one));
                        }
                        emitted++;
                        break;
                }
            }

            ActiveBeltInstanceCount = emitted;
            BeltRebuildCount++;
        }

        private bool TryDetectCorner(int gx, int gy, int dir, out int entryEdge)
        {
            entryEdge = 0;
            int backEdge = BeltDirs.Opposite(dir);
            if (HasNeighborPointingIn(gx, gy, backEdge))
            {
                return false;
            }

            int leftEdge = BeltDirs.Left(dir);
            int rightEdge = BeltDirs.Right(dir);
            bool hasLeft = HasNeighborPointingIn(gx, gy, leftEdge);
            bool hasRight = HasNeighborPointingIn(gx, gy, rightEdge);

            if (hasLeft == hasRight)
            {
                return false;
            }

            entryEdge = hasLeft ? leftEdge : rightEdge;
            return true;
        }

        private bool HasNeighborPointingIn(int gx, int gy, int edge)
        {
            int nx = gx + BeltDirs.Dx(edge);
            int ny = gy + BeltDirs.Dy(edge);
            if (!_beltCellDirs.TryGetValue(BeltDirs.Key(nx, ny), out int nDir))
            {
                return false;
            }

            return nDir == BeltDirs.Opposite(edge);
        }

        /// <summary>
        /// 实查 lgs_player_corner_base_src.fbx 水平截面：经 ModelForwardAlignment（-90° Y）后默认连接 {South(2), West(3)}。
        /// 对无序相邻边对显式映射绕 Y 旋转，避免左右转混淆。
        /// </summary>
        private static Quaternion CornerRotation(int edgeA, int edgeB)
        {
            int lo = edgeA < edgeB ? edgeA : edgeB;
            int hi = edgeA < edgeB ? edgeB : edgeA;
            if (lo == 2 && hi == 3)
            {
                return DirRotations[0]; // {S, W} -> 0°
            }
            if (lo == 0 && hi == 3)
            {
                return DirRotations[1]; // {N, W} -> 90°
            }
            if (lo == 0 && hi == 1)
            {
                return DirRotations[2]; // {N, E} -> 180°
            }
            // {E(1), S(2)} -> 270°
            return DirRotations[3];
        }

        private void RebuildPipeBuckets(PipeKernel kernel, float cellSizeOverride = -1f)
        {
            ClearPipeBuckets();

            float cellSize = cellSizeOverride > 0f
                ? cellSizeOverride
                : PipeNetworkService.RenderSettings.CellSize;
            if (cellSize <= 0f)
            {
                cellSize = 1f;
            }

            int iconEvery = Math.Max(1, PipeNetworkService.RenderSettings.IconEvery);
            PipeInstance[] data = kernel.PrepareRender(iconEvery, out int count, out _);
            if (data == null || count <= 0)
            {
                PipeRebuildCount++;
                return;
            }

            int n = Math.Min(count, data.Length);
            int emitted = 0;
            bool sampleGround = PlanetGroundSampler.IsActiveForObserved();
            float tankScaleVal = (cellSize * PipeTankCellFillRatio) / PipeTankUnitFootprintMeters;
            var tankScale = new Vector3(tankScaleVal, tankScaleVal, tankScaleVal);

            for (int i = 0; i < n; i++)
            {
                PipeInstance it = data[i];
                int kindDir = Mathf.RoundToInt(it.Az);
                int dir = (kindDir >> 3) & 3;
                var kind = (PipePieceKind)(kindDir & 7);
                int mask = Mathf.RoundToInt(it.Aw);
                int flags = Mathf.RoundToInt(it.Bw);
                float wx = it.Ax * cellSize;
                float wz = it.Ay * cellSize;
                float wy = sampleGround ? PlanetGroundSampler.SampleY(wx, wz) : 0f;
                var pos = new Vector3(wx, wy, wz);

                bool ns = (mask & (1 | 4)) != 0;
                bool ew = (mask & (2 | 8)) != 0;

                switch (kind)
                {
                    case PipePieceKind.Pump:
                        _buckets[(int)LogisticsKind.Pump].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Pump, ew && !ns ? 1 : 0), Vector3.one));
                        emitted++;
                        break;

                    case PipePieceKind.Tank:
                        _buckets[(int)LogisticsKind.PipeTank].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.PipeTank, ew && !ns ? 1 : 0), tankScale));
                        emitted++;
                        break;

                    case PipePieceKind.Valve:
                        _buckets[(int)LogisticsKind.Valve].Add(
                            Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Valve, dir), Vector3.one));
                        _valveOpenFlags.Add((flags & 2) == 0);
                        emitted++;
                        break;

                    default:
                        // Pipe（及暂无独立 3D 地下管线口模型的 Underground）按连接轴铺直段；十字/T型/弯头叠加双轴保证不断口。
                        if (ns && ew)
                        {
                            _buckets[(int)LogisticsKind.Pipe].Add(
                                Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Pipe, 0), Vector3.one));
                            _buckets[(int)LogisticsKind.Pipe].Add(
                                Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Pipe, 1), Vector3.one));
                            emitted += 2;
                        }
                        else if (ew)
                        {
                            _buckets[(int)LogisticsKind.Pipe].Add(
                                Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Pipe, 1), Vector3.one));
                            emitted++;
                        }
                        else
                        {
                            _buckets[(int)LogisticsKind.Pipe].Add(
                                Matrix4x4.TRS(pos, GetKindRotation((int)LogisticsKind.Pipe, 0), Vector3.one));
                            emitted++;
                        }
                        break;
                }
            }

            ActivePipeInstanceCount = emitted;
            PipeRebuildCount++;
        }

        private void SubmitDraw(Camera camera)
        {
            GeometryUtility.CalculateFrustumPlanes(camera, _frustumPlanes);
            float originX = ViewOrigin.X;
            float originZ = ViewOrigin.Z;
            var worldBounds = new Bounds(camera.transform.position, new Vector3(1e5f, 1e3f, 1e5f));

            int totalBatches = 0;
            int totalInstances = 0;

            Matrix4x4 openSpinLocal = Matrix4x4.Translate(DefaultValvePivot)
                                      * Matrix4x4.Rotate(Quaternion.Euler(0f, _valveSpinAngleDeg, 0f))
                                      * Matrix4x4.Translate(-DefaultValvePivot);
            Matrix4x4 closedSpinLocal = Matrix4x4.Translate(DefaultValvePivot)
                                        * Matrix4x4.Rotate(Quaternion.Euler(0f, ValveClosedAngleDeg, 0f))
                                        * Matrix4x4.Translate(-DefaultValvePivot);

            for (int k = 0; k < KindCount; k++)
            {
                List<Matrix4x4> bucket = _buckets[k];
                PartDrawInfo[] parts = _partDraws[k];
                if (bucket.Count == 0 || parts == null || parts.Length == 0)
                {
                    continue;
                }

                bool isValve = k == (int)LogisticsKind.Valve;

                for (int p = 0; p < parts.Length; p++)
                {
                    PartDrawInfo part = parts[p];
                    if (part.Mesh == null || part.Materials == null || part.Materials.Length == 0)
                    {
                        continue;
                    }

                    int subMeshCount = Math.Min(part.Mesh.subMeshCount, part.Materials.Length);
                    Vector3 boundsExtents = part.LocalBounds.extents;
                    float radius = Mathf.Max(0.75f, boundsExtents.magnitude);
                    var cullSize = new Vector3(radius * 2f, radius * 2f, radius * 2f);
                    Vector3 boundsCenterLocal = part.LocalBounds.center;

                    Matrix4x4 staticPartMat = part.RootLocalMatrix;
                    Matrix4x4 openPartMat = part.IsValveSpinPart ? openSpinLocal * staticPartMat : staticPartMat;
                    Matrix4x4 closedPartMat = part.IsValveSpinPart ? closedSpinLocal * staticPartMat : staticPartMat;

                    int batchCount = 0;
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        Matrix4x4 cellMat = bucket[i];
                        cellMat.m03 -= originX;
                        cellMat.m23 -= originZ;

                        Matrix4x4 partMat = isValve && part.IsValveSpinPart && i < _valveOpenFlags.Count
                            ? (_valveOpenFlags[i] ? openPartMat : closedPartMat)
                            : staticPartMat;

                        Matrix4x4 drawMat = cellMat * partMat;
                        Vector3 center = drawMat.MultiplyPoint3x4(boundsCenterLocal);
                        if (!GeometryUtility.TestPlanesAABB(_frustumPlanes, new Bounds(center, cullSize)))
                        {
                            continue;
                        }

                        _batchMatrices[batchCount++] = drawMat;
                        if (batchCount == MaxBatchSize)
                        {
                            FlushBatch(part.Mesh, part.Materials, subMeshCount, worldBounds, camera, batchCount);
                            totalBatches += subMeshCount;
                            totalInstances += batchCount;
                            batchCount = 0;
                        }
                    }

                    if (batchCount > 0)
                    {
                        FlushBatch(part.Mesh, part.Materials, subMeshCount, worldBounds, camera, batchCount);
                        totalBatches += subMeshCount;
                        totalInstances += batchCount;
                    }
                }
            }

            LastDrawBatchCount = totalBatches;
            LastDrawnInstanceCount = totalInstances;
        }

        private void FlushBatch(
            Mesh mesh,
            Material[] materials,
            int subMeshCount,
            Bounds worldBounds,
            Camera camera,
            int count)
        {
            for (int s = 0; s < subMeshCount; s++)
            {
                Material mat = materials[s];
                if (mat == null)
                {
                    continue;
                }

                var rp = new RenderParams(mat)
                {
                    worldBounds = worldBounds,
                    camera = camera,
                    shadowCastingMode = ShadowCastingMode.On,
                    receiveShadows = true,
                };
                Graphics.RenderMeshInstanced(rp, mesh, s, _batchMatrices, count);
            }
        }

        private static PartDrawInfo[] BuildPartDrawInfos(ArtMeshParts parts, bool isValve)
        {
            var result = new PartDrawInfo[parts.Count];
            for (int i = 0; i < parts.Count; i++)
            {
                ArtMeshPart p = parts.Parts[i];
                bool isSpin = isValve && string.Equals(p.JointName, ValveSpinJointName, StringComparison.Ordinal);
                result[i] = new PartDrawInfo
                {
                    Mesh = p.Mesh,
                    Materials = p.Materials,
                    RootLocalMatrix = p.RootLocalMatrix,
                    LocalBounds = p.Mesh != null ? p.Mesh.bounds : new Bounds(Vector3.zero, Vector3.one),
                    IsValveSpinPart = isSpin,
                };
            }
            return result;
        }

        private Quaternion GetKindRotation(int kindIndex, int dir) =>
            DirRotations[dir] * _kindYawOffsets[kindIndex];

        private void RecountLoaded()
        {
            int belts = 0;
            int pipes = 0;
            for (int i = 0; i < KindCount; i++)
            {
                if (_loadedPrefabs[i] != null)
                {
                    if (i < BeltKindCount)
                    {
                        belts++;
                    }
                    else
                    {
                        pipes++;
                    }
                }
            }
            LoadedBeltKindCount = belts;
            LoadedPipeKindCount = pipes;
            LoadedKindCount = belts + pipes;
        }

        private void ClearBeltBuckets()
        {
            for (int i = 0; i < BeltKindCount; i++)
            {
                _buckets[i].Clear();
            }
            _beltCellScratch.Clear();
            _beltCellDirs.Clear();
            ActiveBeltInstanceCount = 0;
        }

        private void ClearPipeBuckets()
        {
            for (int i = BeltKindCount; i < KindCount; i++)
            {
                _buckets[i].Clear();
            }
            _valveOpenFlags.Clear();
            ActivePipeInstanceCount = 0;
        }

        private void ClearBuckets()
        {
            ClearBeltBuckets();
            ClearPipeBuckets();
        }
    }
}
