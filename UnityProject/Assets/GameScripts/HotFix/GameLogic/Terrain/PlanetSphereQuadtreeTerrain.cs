using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 真 3D 实时球面动态细分四叉树星球管理器（零黑洞原子切换、Burst 全异步调度、Mesh/GO 池化零每帧 GC）：
    /// - 管理 6 面等角 Spherified Cube 四叉树（LOD 0..7，默认根面 6 个，近景叶节点边长 ~15~30m）；
    /// - 父节点分裂/合并均采用原子切换：必须等 4 个子节点 Burst 网格全部上传完毕才同帧隐藏父节点并启用子节点；
    /// - 绑定 PlanetRealSphereGroundV6（复用 18 层 2K PBR 与 6 层微细节阵列）与 PlanetRealSphereWaterV6（同拓扑防弦高穿模）；
    /// - 同步推送全局 _PlanetSphereParams 与强制清空 _TerrainCurvatureParams.z（严禁与旧平面弯曲双重叠加）。
    /// </summary>
    public sealed class PlanetSphereQuadtreeTerrain : IDisposable
    {
        public const string GroundShaderName = "BinGames/Terrain/PlanetRealSphereGroundV6";
        public const string WaterShaderName = "BinGames/Terrain/PlanetRealSphereWaterV6";
        public const int MaxLod = 8;
        public const int MaxIntegratePerFrame = 8;
        public const int MaxInFlightJobs = 32;
        private const float SplitFactor = 3.05f;
        private const float MergeHysteresis = 1.28f;
        private const int MinMaxSubdivSafety = 1536;

        private static readonly int PropPlanetSphereParams = Shader.PropertyToID("_PlanetSphereParams");
        private static readonly int PropTerrainCurvatureParams = Shader.PropertyToID("_TerrainCurvatureParams");
        private static readonly int PropSplatAlbedoArray = Shader.PropertyToID("_SplatAlbedoArray");
        private static readonly int PropSplatNormalArray = Shader.PropertyToID("_SplatNormalArray");
        private static readonly int PropUseTextureArrays = Shader.PropertyToID("_UseTextureArrays");
        private static readonly int PropDetailAlbedoArray = Shader.PropertyToID("_DetailAlbedoArray");
        private static readonly int PropDetailNormalArray = Shader.PropertyToID("_DetailNormalArray");
        private static readonly int PropUseDetailArray = Shader.PropertyToID("_UseDetailArray");
        private static readonly int PropCloudAltM = Shader.PropertyToID("_CloudAltM");
        private static readonly int PropGlobalWhiteTideRevealed = Shader.PropertyToID("_GlobalWhiteTideRevealed");
        private static readonly int PropWaterLevelY = Shader.PropertyToID("_WaterLevelY");

        private sealed class PatchObject
        {
            public GameObject GroundGo;
            public MeshFilter GroundFilter;
            public MeshRenderer GroundRenderer;
            public Mesh GroundMesh;

            public GameObject WaterGo;
            public MeshFilter WaterFilter;
            public MeshRenderer WaterRenderer;
            public Mesh WaterMesh;
            public bool HasWater;

            public void SetVisible(bool visible)
            {
                if (GroundGo != null && GroundGo.activeSelf != visible)
                {
                    GroundGo.SetActive(visible);
                }
                bool waterVis = visible && HasWater;
                if (WaterGo != null && WaterGo.activeSelf != waterVis)
                {
                    WaterGo.SetActive(waterVis);
                }
            }
        }

        private sealed class QuadNode
        {
            public int FaceIndex;
            public int Lod;
            public float2 UvMin;
            public float2 UvMax;
            public float3 CenterDir;
            public Vector3 CenterWS;
            public float PatchArcLenM;
            public float PatchRadiusM;
            public float MinHeight;
            public float MaxHeight;
            public bool HasWater;

            public bool IsMeshReady;
            public bool IsVisible;
            public bool IsSplit;
            public bool PendingChildren;
            public bool JobQueued;

            public PatchObject PatchObj;
            public PlanetSpherePatchJobHandle InFlightHandle;
            public QuadNode[] Children;

            public void ClearState()
            {
                FaceIndex = 0;
                Lod = 0;
                UvMin = float2.zero;
                UvMax = float2.zero;
                CenterDir = new float3(0f, 1f, 0f);
                CenterWS = Vector3.zero;
                PatchArcLenM = 0f;
                PatchRadiusM = 0f;
                MinHeight = 0f;
                MaxHeight = 0f;
                HasWater = false;
                IsMeshReady = false;
                IsVisible = false;
                IsSplit = false;
                PendingChildren = false;
                JobQueued = false;
                PatchObj = null;
                InFlightHandle = null;
            }
        }

        private readonly Transform _parent;
        private readonly GameObject _rootGo;
        private readonly TerrainV6PaletteBinder _paletteBinder = new TerrainV6PaletteBinder();
        private readonly Stack<PatchObject> _patchPool = new Stack<PatchObject>(192);
        private readonly Stack<QuadNode> _nodePool = new Stack<QuadNode>(256);
        private readonly List<QuadNode> _inFlightNodes = new List<QuadNode>(32);
        private readonly List<QuadNode> _pendingQueue = new List<QuadNode>(128);
        private readonly QuadNode[] _roots = new QuadNode[PlanetSphereMath.CubeFaceCount];

        private PlanetSphereSnapshot _snapshot;
        private Material _groundMat;
        private Material _waterMat;
        private PlanetArtPack _artPack;
        private bool _useFormalArt;
        private bool _whiteTideRevealed;
        private float _radiusM = PlanetSphereMath.DefaultRadiusM;
        private float _coreX;
        private float _coreZ;
        private float _configuredCloudAltM = -1f;
        private int _totalAllocatedNodes;
        private bool _isReady;
        private bool _disposed;

        public int ActiveLeafCount { get; private set; }
        public int ActiveWaterLeafCount { get; private set; }
        public int MaxActiveLod { get; private set; }
        public int InFlightJobCount => _inFlightNodes.Count;
        public float RadiusM => _radiusM;
        public float CoreX => _coreX;
        public float CoreZ => _coreZ;
        public Vector3 SphereCenterWS => new Vector3(_coreX, -_radiusM, _coreZ);
        public bool IsReady => _isReady && !_disposed && _snapshot != null && _snapshot.IsCreated;
        public PlanetSphereSnapshot Snapshot => _snapshot;
        public Material GroundMaterial => _groundMat;
        public Material WaterMaterial => _waterMat;
        public Transform RootTransform => _rootGo != null ? _rootGo.transform : null;

        public PlanetSphereQuadtreeTerrain(Transform parent)
        {
            _parent = parent;
            _rootGo = new GameObject("TerrainV6_RealSphereQuadtree");
            if (_parent != null)
            {
                _rootGo.transform.SetParent(_parent, false);
            }
            EnsureMaterials();
        }

        /// <summary>
        /// 按给定 MacroPlan 与半径重建整颗真 3D 球面四叉树，同步完成 6 个根面构建以避免开局空白。
        /// </summary>
        public void Rebuild(
            TerrainV6MacroPlan plan,
            float radiusM,
            bool whiteTideRevealed,
            PlanetArtPack artPack,
            bool useFormalArt)
        {
            if (_disposed) return;

            ClearTree();
            _snapshot?.Dispose();

            _radiusM = PlanetSphereMath.ClampRadius(radiusM);
            _whiteTideRevealed = whiteTideRevealed;
            _artPack = artPack;
            _useFormalArt = useFormalArt;

            _snapshot = new PlanetSphereSnapshot(plan, _radiusM, _whiteTideRevealed);
            _coreX = _snapshot.CoreX;
            _coreZ = _snapshot.CoreZ;

            EnsureMaterials();
            BindMaterials();
            PushSphereGlobals();

            // 同步构建 6 个根面（仅 6 个轻作业），确保第 0 帧即呈现完整闭环真 3D 星球
            for (int f = 0; f < PlanetSphereMath.CubeFaceCount; f++)
            {
                QuadNode root = AcquireNode(f, 0, new float2(0f, 0f), new float2(1f, 1f));
                _roots[f] = root;
                PlanetSpherePatchJobHandle h = PlanetSpherePatchJobHandle.Schedule(
                    _snapshot, root.FaceIndex, root.UvMin, root.UvMax, root.Lod, kickBatch: false);
                if (h != null)
                {
                    h.Complete();
                    IntegrateNodeHandle(root, h);
                    SetNodeVisible(root, true);
                }
            }

            _isReady = true;
            RecountStats();
        }

        /// <summary>
        /// 每帧驱动动态四叉树分裂/合并、异步 Burst 作业整合与原子切换。
        /// </summary>
        public void UpdateForCamera(Camera cam, float lodDetailMult = 1.0f)
        {
            if (_disposed || !_isReady || cam == null || _snapshot == null || !_snapshot.IsCreated)
            {
                return;
            }
            UpdateForPosition(cam.transform.position, lodDetailMult, maxIntegrate: MaxIntegratePerFrame, forceSyncPending: false);
        }

        /// <summary>供自动化探针或截屏脚本快速推进若干步四叉树细分收敛。</summary>
        public void StepConvergenceForProbe(Camera cam, float lodDetailMult = 1.0f, int maxSteps = 48)
        {
            if (_disposed || !_isReady || cam == null || _snapshot == null || !_snapshot.IsCreated)
            {
                return;
            }
            Vector3 camPos = cam.transform.position;
            int steps = Mathf.Clamp(maxSteps, 1, 96);
            for (int i = 0; i < steps; i++)
            {
                bool hadActivity = UpdateForPosition(camPos, lodDetailMult, maxIntegrate: MaxInFlightJobs, forceSyncPending: true);
                if (!hadActivity)
                {
                    break;
                }
            }
        }

        private bool UpdateForPosition(Vector3 camPos, float lodDetailMult, int maxIntegrate, bool forceSyncPending)
        {
            Vector3 relCam = camPos - SphereCenterWS;
            float camDistC = relCam.magnitude;
            Vector3 camDir = camDistC > 1e-4f ? (relCam / camDistC) : Vector3.up;
            float camAlt = Mathf.Max(0f, camDistC - _radiusM);

            PushSphereGlobals(camAlt);
            float clampedLod = Mathf.Clamp(lodDetailMult, 0.4f, 2.0f);

            // 1. 优先整合已完成的异步 Burst 节点（原子切换依赖全部 4 子节点就绪）
            int integrated = 0;
            for (int i = _inFlightNodes.Count - 1; i >= 0 && integrated < maxIntegrate; i--)
            {
                QuadNode node = _inFlightNodes[i];
                if (node == null || node.InFlightHandle == null)
                {
                    _inFlightNodes.RemoveAt(i);
                    continue;
                }
                if (!forceSyncPending && !node.InFlightHandle.IsCompleted)
                {
                    continue;
                }

                PlanetSpherePatchJobHandle h = node.InFlightHandle;
                node.InFlightHandle = null;
                _inFlightNodes.RemoveAt(i);
                IntegrateNodeHandle(node, h);
                integrated++;
            }

            // 2. 递归评估 6 棵四叉树的分裂/合并状态并执行原子切换
            _pendingQueue.Clear();
            int switches = 0;
            for (int f = 0; f < PlanetSphereMath.CubeFaceCount; f++)
            {
                QuadNode root = _roots[f];
                if (root != null)
                {
                    EvaluateNode(root, camPos, camDir, camAlt, clampedLod, ref switches);
                }
            }

            // 3. 按距离相机由近到远调度待构建队列（严控后台并发上限 MaxInFlightJobs，且必须无条件清零所有项 JobQueued 防止死锁）
            if (_pendingQueue.Count > 1)
            {
                _pendingQueue.Sort((a, b) =>
                {
                    float da = (a.CenterWS - camPos).sqrMagnitude;
                    float db = (b.CenterWS - camPos).sqrMagnitude;
                    return da.CompareTo(db);
                });
            }

            int pendingCount = _pendingQueue.Count;
            bool scheduledAny = false;
            for (int i = 0; i < pendingCount; i++)
            {
                QuadNode n = _pendingQueue[i];
                // 关键修复：无论本帧是否排上队或调度成功，一律清零 JobQueued，杜绝溢出节点被 _pendingQueue.Clear() 丢弃后永久死锁！
                n.JobQueued = false;
                if (n.IsMeshReady || n.InFlightHandle != null || _inFlightNodes.Count >= MaxInFlightJobs)
                {
                    continue;
                }
                PlanetSpherePatchJobHandle h = PlanetSpherePatchJobHandle.Schedule(
                    _snapshot, n.FaceIndex, n.UvMin, n.UvMax, n.Lod, kickBatch: false);
                if (h != null)
                {
                    n.InFlightHandle = h;
                    _inFlightNodes.Add(n);
                    scheduledAny = true;
                }
            }
            if (scheduledAny)
            {
                Unity.Jobs.JobHandle.ScheduleBatchedJobs();
            }

            RecountStats();
            return integrated > 0 || switches > 0 || _inFlightNodes.Count > 0 || pendingCount > 0;
        }

        private void EvaluateNode(QuadNode node, Vector3 camPos, Vector3 camDir, float camAlt, float lodDetailMult, ref int switches)
        {
            float dist = Mathf.Max(0f, Vector3.Distance(camPos, node.CenterWS) - node.PatchRadiusM);
            float splitThreshold = node.PatchArcLenM * SplitFactor * lodDetailMult;
            float mergeThreshold = splitThreshold * MergeHysteresis;

            // 高空轨道半球最低细分底线（含角度滞回死区防抖）：消灭 2000m/3500m 轮廓与海岸粗多边形锯齿
            float faceDot = Vector3.Dot(new Vector3(node.CenterDir.x, node.CenterDir.y, node.CenterDir.z), camDir);
            bool needOrbitFloor =
                (camAlt >= 600f && faceDot > 0.12f && node.Lod < 3) ||
                (camAlt >= 600f && camAlt < 2400f && faceDot > 0.72f && node.Lod < 4);
            bool keepOrbitFloor =
                (camAlt >= 600f && faceDot > 0.02f && node.Lod < 3) ||
                (camAlt >= 600f && camAlt < 2600f && faceDot > 0.60f && node.Lod < 4);

            if (node.IsSplit)
            {
                // 判断 4 个子节点是否全部为无挂起子节点的叶子节点且已远离合并阈值
                bool canMerge = !keepOrbitFloor && dist > mergeThreshold && AllChildrenAreStableLeaves(node);
                if (canMerge)
                {
                    CollapseNodeAtomic(node);
                    switches++;
                    return;
                }

                for (int i = 0; i < 4; i++)
                {
                    QuadNode child = node.Children[i];
                    if (child != null)
                    {
                        EvaluateNode(child, camPos, camDir, camAlt, lodDetailMult, ref switches);
                    }
                }
                return;
            }

            if (node.PendingChildren)
            {
                // 若镜头已迅速远离父节点，则取消未完成分裂并回收子节点
                if (!keepOrbitFloor && dist > mergeThreshold)
                {
                    CancelAndReleaseChildren(node);
                    node.PendingChildren = false;
                    node.JobQueued = false;
                    SetNodeVisible(node, node.IsMeshReady);
                    switches++;
                    return;
                }

                bool allReady = true;
                for (int i = 0; i < 4; i++)
                {
                    QuadNode child = node.Children[i];
                    if (child == null)
                    {
                        allReady = false;
                        break;
                    }
                    if (!child.IsMeshReady)
                    {
                        allReady = false;
                        if (child.InFlightHandle == null && !child.JobQueued)
                        {
                            child.JobQueued = true;
                            _pendingQueue.Add(child);
                        }
                    }
                }

                if (allReady)
                {
                    // 原子切换：同一帧内隐藏父节点、激活 4 个已完整就绪的子节点（0 黑洞 / 0 闪切）
                    SetNodeVisible(node, false);
                    for (int i = 0; i < 4; i++)
                    {
                        SetNodeVisible(node.Children[i], true);
                    }
                    node.PendingChildren = false;
                    node.IsSplit = true;
                    switches++;
                }
                return;
            }

            // 当前为活跃叶子节点：判断是否需要触发分裂
            if (node.Lod < MaxLod && (needOrbitFloor || dist < splitThreshold) && _totalAllocatedNodes < MinMaxSubdivSafety)
            {
                BeginSplitNode(node);
                switches++;
            }
        }

        private void BeginSplitNode(QuadNode parent)
        {
            if (parent.Children == null)
            {
                parent.Children = new QuadNode[4];
            }

            float midU = (parent.UvMin.x + parent.UvMax.x) * 0.5f;
            float midV = (parent.UvMin.y + parent.UvMax.y) * 0.5f;
            int nextLod = parent.Lod + 1;

            parent.Children[0] = AcquireNode(parent.FaceIndex, nextLod, new float2(parent.UvMin.x, parent.UvMin.y), new float2(midU, midV));
            parent.Children[1] = AcquireNode(parent.FaceIndex, nextLod, new float2(midU, parent.UvMin.y), new float2(parent.UvMax.x, midV));
            parent.Children[2] = AcquireNode(parent.FaceIndex, nextLod, new float2(parent.UvMin.x, midV), new float2(midU, parent.UvMax.y));
            parent.Children[3] = AcquireNode(parent.FaceIndex, nextLod, new float2(midU, midV), new float2(parent.UvMax.x, parent.UvMax.y));

            for (int i = 0; i < 4; i++)
            {
                QuadNode c = parent.Children[i];
                c.JobQueued = true;
                _pendingQueue.Add(c);
            }
            parent.PendingChildren = true;
            // 分裂期间保持父节点显示，绝不提前隐藏造成黑洞
        }

        private void CollapseNodeAtomic(QuadNode parent)
        {
            if (!parent.IsMeshReady)
            {
                return;
            }
            SetNodeVisible(parent, true);
            CancelAndReleaseChildren(parent);
            parent.IsSplit = false;
            parent.PendingChildren = false;
            parent.JobQueued = false;
        }

        private static bool AllChildrenAreStableLeaves(QuadNode parent)
        {
            if (parent.Children == null) return false;
            for (int i = 0; i < 4; i++)
            {
                QuadNode c = parent.Children[i];
                if (c == null || c.IsSplit || c.PendingChildren)
                {
                    return false;
                }
            }
            return true;
        }

        private void IntegrateNodeHandle(QuadNode node, PlanetSpherePatchJobHandle h)
        {
            try
            {
                h.Complete();
                if (node.PatchObj == null)
                {
                    node.PatchObj = AcquirePatchObject();
                }

                PlanetSpherePatchStats st = h.Stats;
                node.PatchArcLenM = Mathf.Max(1f, st.PatchArcLenM);
                node.PatchRadiusM = node.PatchArcLenM * 0.78f;
                node.MinHeight = st.MinHeight;
                node.MaxHeight = st.MaxHeight;
                node.CenterWS = new Vector3(st.PatchCenterWS.x, st.PatchCenterWS.y, st.PatchCenterWS.z);

                node.PatchObj.GroundGo.name = $"SpherePatch_F{node.FaceIndex}_L{node.Lod}";
                node.PatchObj.GroundGo.transform.position = node.CenterWS;

                h.ApplyToGroundMesh(node.PatchObj.GroundMesh);
                bool hasWater = h.ApplyToWaterMesh(node.PatchObj.WaterMesh);
                node.HasWater = hasWater;
                node.PatchObj.HasWater = hasWater;
                node.IsMeshReady = true;
                node.PatchObj.SetVisible(node.IsVisible);
            }
            finally
            {
                h.Dispose();
            }
        }

        private void SetNodeVisible(QuadNode node, bool visible)
        {
            node.IsVisible = visible;
            if (node.PatchObj != null)
            {
                node.PatchObj.SetVisible(visible);
            }
        }

        private void CancelAndReleaseChildren(QuadNode parent)
        {
            if (parent.Children == null) return;
            for (int i = 0; i < 4; i++)
            {
                QuadNode c = parent.Children[i];
                if (c != null)
                {
                    ReleaseNodeRecursive(c);
                    parent.Children[i] = null;
                }
            }
        }

        private void ReleaseNodeRecursive(QuadNode node)
        {
            if (node == null) return;
            if (node.Children != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (node.Children[i] != null)
                    {
                        ReleaseNodeRecursive(node.Children[i]);
                        node.Children[i] = null;
                    }
                }
            }

            if (node.InFlightHandle != null)
            {
                _inFlightNodes.Remove(node);
                node.InFlightHandle.Dispose();
                node.InFlightHandle = null;
            }
            if (node.PatchObj != null)
            {
                ReleasePatchObject(node.PatchObj);
                node.PatchObj = null;
            }

            node.ClearState();
            _nodePool.Push(node);
            _totalAllocatedNodes = Mathf.Max(0, _totalAllocatedNodes - 1);
        }

        private void ClearTree()
        {
            for (int f = 0; f < PlanetSphereMath.CubeFaceCount; f++)
            {
                if (_roots[f] != null)
                {
                    ReleaseNodeRecursive(_roots[f]);
                    _roots[f] = null;
                }
            }
            _inFlightNodes.Clear();
            _pendingQueue.Clear();
            ActiveLeafCount = 0;
            ActiveWaterLeafCount = 0;
            MaxActiveLod = 0;
            _isReady = false;
        }

        private QuadNode AcquireNode(int faceIndex, int lod, float2 uvMin, float2 uvMax)
        {
            QuadNode node = _nodePool.Count > 0 ? _nodePool.Pop() : new QuadNode();
            node.ClearState();
            node.FaceIndex = faceIndex;
            node.Lod = lod;
            node.UvMin = uvMin;
            node.UvMax = uvMax;

            float2 uvMid = (uvMin + uvMax) * 0.5f;
            float3 dir = PlanetSphereMath.CubeFaceUvToSphereDir(faceIndex, uvMid);
            float3 d00 = PlanetSphereMath.CubeFaceUvToSphereDir(faceIndex, new float2(uvMin.x, uvMin.y));
            float3 d10 = PlanetSphereMath.CubeFaceUvToSphereDir(faceIndex, new float2(uvMax.x, uvMin.y));
            float3 d01 = PlanetSphereMath.CubeFaceUvToSphereDir(faceIndex, new float2(uvMin.x, uvMax.y));
            float arcU = math.acos(math.clamp(math.dot(d00, d10), -1f, 1f)) * _radiusM;
            float arcV = math.acos(math.clamp(math.dot(d00, d01), -1f, 1f)) * _radiusM;

            node.CenterDir = dir;
            node.PatchArcLenM = Mathf.Max(1f, Mathf.Max(arcU, arcV));
            node.PatchRadiusM = node.PatchArcLenM * 0.78f;
            float3 center = PlanetSphereMath.GetSphereCenter(_coreX, _coreZ, _radiusM) + dir * _radiusM;
            node.CenterWS = new Vector3(center.x, center.y, center.z);

            _totalAllocatedNodes++;
            return node;
        }

        private PatchObject AcquirePatchObject()
        {
            if (_patchPool.Count > 0)
            {
                PatchObject pooled = _patchPool.Pop();
                if (pooled.GroundRenderer != null && _groundMat != null)
                {
                    pooled.GroundRenderer.sharedMaterial = _groundMat;
                }
                if (pooled.WaterRenderer != null && _waterMat != null)
                {
                    pooled.WaterRenderer.sharedMaterial = _waterMat;
                }
                return pooled;
            }

            var go = new GameObject("SpherePatch");
            if (_rootGo != null) go.transform.SetParent(_rootGo.transform, false);
            go.SetActive(false);

            var gf = go.AddComponent<MeshFilter>();
            var gr = go.AddComponent<MeshRenderer>();
            gr.shadowCastingMode = ShadowCastingMode.On;
            gr.receiveShadows = true;
            if (_groundMat != null) gr.sharedMaterial = _groundMat;

            var gMesh = new Mesh { name = "RealSphereGroundPatch" };
            gMesh.MarkDynamic();
            gf.sharedMesh = gMesh;

            var wGo = new GameObject("Water");
            wGo.transform.SetParent(go.transform, false);
            wGo.SetActive(false);
            var wf = wGo.AddComponent<MeshFilter>();
            var wr = wGo.AddComponent<MeshRenderer>();
            wr.shadowCastingMode = ShadowCastingMode.Off;
            wr.receiveShadows = false;
            if (_waterMat != null) wr.sharedMaterial = _waterMat;

            var wMesh = new Mesh { name = "RealSphereWaterPatch" };
            wMesh.MarkDynamic();
            wf.sharedMesh = wMesh;

            return new PatchObject
            {
                GroundGo = go,
                GroundFilter = gf,
                GroundRenderer = gr,
                GroundMesh = gMesh,
                WaterGo = wGo,
                WaterFilter = wf,
                WaterRenderer = wr,
                WaterMesh = wMesh,
            };
        }

        private void ReleasePatchObject(PatchObject obj)
        {
            if (obj == null) return;
            obj.HasWater = false;
            obj.SetVisible(false);
            _patchPool.Push(obj);
        }

        private void RecountStats()
        {
            int leaves = 0;
            int waterLeaves = 0;
            int maxLod = 0;
            for (int f = 0; f < PlanetSphereMath.CubeFaceCount; f++)
            {
                if (_roots[f] != null)
                {
                    AccumulateStats(_roots[f], ref leaves, ref waterLeaves, ref maxLod);
                }
            }
            ActiveLeafCount = leaves;
            ActiveWaterLeafCount = waterLeaves;
            MaxActiveLod = maxLod;
        }

        private static void AccumulateStats(QuadNode node, ref int leaves, ref int waterLeaves, ref int maxLod)
        {
            if (node.IsSplit && node.Children != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (node.Children[i] != null)
                    {
                        AccumulateStats(node.Children[i], ref leaves, ref waterLeaves, ref maxLod);
                    }
                }
                return;
            }
            if (node.IsVisible)
            {
                leaves++;
                if (node.HasWater) waterLeaves++;
                if (node.Lod > maxLod) maxLod = node.Lod;
            }
        }

        private void EnsureMaterials()
        {
            if (_groundMat == null)
            {
                Shader gs = Shader.Find(GroundShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
                if (gs != null)
                {
                    _groundMat = new Material(gs)
                    {
                        name = "TerrainV6_RealSphereGroundMat",
                        enableInstancing = false,
                    };
                }
            }
            if (_waterMat == null)
            {
                Shader ws = Shader.Find(WaterShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
                if (ws != null)
                {
                    _waterMat = new Material(ws)
                    {
                        name = "TerrainV6_RealSphereWaterMat",
                        enableInstancing = false,
                        renderQueue = (int)RenderQueue.Transparent - 5,
                    };
                }
            }
        }

        private void BindMaterials()
        {
            if (_groundMat == null) return;

            var resolver = (_useFormalArt && _artPack != null)
                ? new TerrainVisualThemeResolver("earth", _artPack, TerrainVisualMode.Formal)
                : new TerrainVisualThemeResolver("earth", _artPack, TerrainVisualMode.Whitebox);

            _paletteBinder.BindToMaterials(_groundMat, null, null, resolver, "earth", _whiteTideRevealed);
            Shader.SetGlobalFloat(PropGlobalWhiteTideRevealed, _whiteTideRevealed ? 1.0f : 0.0f);
            Shader.SetGlobalFloat(PropWaterLevelY, TerrainV6Const.DefaultWaterLevelY);

            bool hasSplat = _useFormalArt && _artPack != null &&
                            _artPack.AlbedoHeightArray != null &&
                            _artPack.NormalSmoothAoArray != null;
            if (hasSplat)
            {
                _groundMat.SetTexture(PropSplatAlbedoArray, _artPack.AlbedoHeightArray);
                _groundMat.SetTexture(PropSplatNormalArray, _artPack.NormalSmoothAoArray);
            }
            _groundMat.SetFloat(PropUseTextureArrays, hasSplat ? 1.0f : 0.0f);

            bool hasDetail = _useFormalArt && _artPack != null &&
                             _artPack.DetailAlbedoHeightArray != null &&
                             _artPack.DetailNormalSmoothAoArray != null;
            if (hasDetail)
            {
                _groundMat.SetTexture(PropDetailAlbedoArray, _artPack.DetailAlbedoHeightArray);
                _groundMat.SetTexture(PropDetailNormalArray, _artPack.DetailNormalSmoothAoArray);
            }
            _groundMat.SetFloat(PropUseDetailArray, hasDetail ? 1.0f : 0.0f);

            float cloudAlt = Mathf.Clamp(TerrainSeamlessRuntimeConfig.Current.RealPlanetCloudAltitudeM, 80f, 420f);
            if (_groundMat.HasProperty(PropCloudAltM)) _groundMat.SetFloat(PropCloudAltM, cloudAlt);
            if (_waterMat != null && _waterMat.HasProperty(PropCloudAltM)) _waterMat.SetFloat(PropCloudAltM, cloudAlt);
        }

        private void PushSphereGlobals(float camAlt = 0f)
        {
            Shader.SetGlobalVector(PropPlanetSphereParams, new Vector4(_coreX, -_radiusM, _coreZ, _radiusM));
            // 严禁与旧平面弯曲公式二次下弯叠加
            Shader.SetGlobalVector(PropTerrainCurvatureParams, new Vector4(_coreX, _coreZ, 0f, _radiusM));

            float baseCloudAlt = _configuredCloudAltM > 0f
                ? _configuredCloudAltM
                : Mathf.Clamp(
                    TerrainSeamlessRuntimeConfig.Current.IsInitialized
                        ? TerrainSeamlessRuntimeConfig.Current.RealPlanetCloudAltitudeM
                        : 190f,
                    80f, 420f);
            float orbitCloudAlt = Mathf.Clamp(_radiusM * 0.036f, 28f, _radiusM * 0.048f);
            float effCloudAlt = Mathf.Lerp(baseCloudAlt, orbitCloudAlt, SmoothStep01(350f, 1500f, camAlt));
            Shader.SetGlobalFloat(PropCloudAltM, effCloudAlt);
            if (_groundMat != null && _groundMat.HasProperty(PropCloudAltM)) _groundMat.SetFloat(PropCloudAltM, effCloudAlt);
            if (_waterMat != null && _waterMat.HasProperty(PropCloudAltM)) _waterMat.SetFloat(PropCloudAltM, effCloudAlt);
        }

        /// <summary>同步云壳高度至地表与水面云影计算（保持单一真源对齐）。</summary>
        public void SetCloudAltitudeM(float cloudAltitudeM)
        {
            float clamped = Mathf.Clamp(cloudAltitudeM, 80f, 420f);
            _configuredCloudAltM = clamped;
            if (_groundMat != null && _groundMat.HasProperty(PropCloudAltM)) _groundMat.SetFloat(PropCloudAltM, clamped);
            if (_waterMat != null && _waterMat.HasProperty(PropCloudAltM)) _waterMat.SetFloat(PropCloudAltM, clamped);
        }

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(1e-4f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        /// <summary>按单位球面方向采样地表真实高程与 3D 世界坐标。</summary>
        public bool SampleSurfaceAtDir(Vector3 sphereDir, out float elevationY, out Vector3 surfaceWS)
        {
            if (_disposed || _snapshot == null || !_snapshot.IsCreated)
            {
                elevationY = 0f;
                surfaceWS = SphereCenterWS + sphereDir.normalized * _radiusM;
                return false;
            }
            float3 dir = new float3(sphereDir.x, sphereDir.y, sphereDir.z);
            elevationY = PlanetSphereTerrainField.SampleSphereElevation(_snapshot, dir, out float3 pos);
            surfaceWS = new Vector3(pos.x, pos.y, pos.z);
            return true;
        }

        /// <summary>按平面世界坐标 (wx, wz) 采样真 3D 球面地表真实高程、世界位置与球面单位法向。</summary>
        public float SampleSurfaceElevation(float wx, float wz, out Vector3 surfaceWS, out Vector3 sphereDir)
        {
            if (_disposed || _snapshot == null || !_snapshot.IsCreated)
            {
                float3 d = PlanetSphereMath.FlatToSphereDir(wx - _coreX, wz - _coreZ, _radiusM);
                sphereDir = new Vector3(d.x, d.y, d.z);
                surfaceWS = SphereCenterWS + sphereDir * _radiusM;
                return 0f;
            }
            float h = PlanetSphereTerrainField.SampleSphereElevation(_snapshot, wx, wz, out float3 pos, out float3 dir);
            surfaceWS = new Vector3(pos.x, pos.y, pos.z);
            sphereDir = new Vector3(dir.x, dir.y, dir.z);
            return h;
        }

        /// <summary>
        /// 精确球面地形射线求交（外包球解析粗求交 + 步进找号变 + 8 次二分收敛至真实地表高度）。
        /// </summary>
        public bool TryRaycastSurface(Ray ray, float maxDistance, out Vector3 hitWS, out Vector3 hitSphereDir, out Vector2 flatXZ)
        {
            hitWS = Vector3.zero;
            hitSphereDir = Vector3.up;
            flatXZ = Vector2.zero;

            if (_disposed || _snapshot == null || !_snapshot.IsCreated || maxDistance <= 0f)
            {
                return false;
            }

            Vector3 center = SphereCenterWS;
            Vector3 ro = ray.origin - center;
            Vector3 rd = ray.direction.normalized;

            float outerR = _radiusM + 120f;
            float b = Vector3.Dot(ro, rd);
            float c = Vector3.Dot(ro, ro) - outerR * outerR;
            float disc = b * b - c;
            if (disc < 0f)
            {
                return false;
            }
            float sqrtDisc = Mathf.Sqrt(disc);
            float tEnter = Mathf.Max(0f, -b - sqrtDisc);
            float tExit = Mathf.Min(maxDistance, -b + sqrtDisc);
            if (tEnter >= tExit)
            {
                return false;
            }

            // 沿有效区间自适应采样（若穿透海面则也允许命中海底或海面）
            const int steps = 48;
            float prevT = tEnter;
            float prevErr = EvalSignedRadiusError(ro + rd * prevT);
            if (prevErr <= 0f)
            {
                return FinalizeHit(center, ro + rd * prevT, out hitWS, out hitSphereDir, out flatXZ);
            }

            float dt = (tExit - tEnter) / steps;
            for (int i = 1; i <= steps; i++)
            {
                float curT = tEnter + dt * i;
                float curErr = EvalSignedRadiusError(ro + rd * curT);
                if (curErr <= 0f)
                {
                    float lo = prevT;
                    float hi = curT;
                    for (int k = 0; k < 8; k++)
                    {
                        float mid = (lo + hi) * 0.5f;
                        if (EvalSignedRadiusError(ro + rd * mid) <= 0f) hi = mid;
                        else lo = mid;
                    }
                    return FinalizeHit(center, ro + rd * hi, out hitWS, out hitSphereDir, out flatXZ);
                }
                prevT = curT;
                prevErr = curErr;
            }

            // 兜底：若射线擦过地球核心内球则命中球面交点
            float coreR = Mathf.Max(10f, _radiusM - 60f);
            float cCore = Vector3.Dot(ro, ro) - coreR * coreR;
            float discCore = b * b - cCore;
            if (discCore >= 0f)
            {
                float tHit = -b - Mathf.Sqrt(discCore);
                if (tHit >= 0f && tHit <= maxDistance)
                {
                    return FinalizeHit(center, ro + rd * tHit, out hitWS, out hitSphereDir, out flatXZ);
                }
            }
            return false;
        }

        private float EvalSignedRadiusError(Vector3 relPos)
        {
            float dist = relPos.magnitude;
            if (dist < 1e-4f) return -_radiusM;
            float3 dir = new float3(relPos.x / dist, relPos.y / dist, relPos.z / dist);
            float h = PlanetSphereTerrainField.SampleSphereElevation(_snapshot, dir, out _);
            float surfaceR = _radiusM + Mathf.Max(h, TerrainV6Const.DefaultWaterLevelY);
            return dist - surfaceR;
        }

        private bool FinalizeHit(Vector3 center, Vector3 relHit, out Vector3 hitWS, out Vector3 hitSphereDir, out Vector2 flatXZ)
        {
            float dist = Mathf.Max(1e-4f, relHit.magnitude);
            float3 dir = new float3(relHit.x / dist, relHit.y / dist, relHit.z / dist);
            float h = PlanetSphereTerrainField.SampleSphereElevation(_snapshot, dir, out float3 surfPos);
            float targetR = _radiusM + Mathf.Max(h, TerrainV6Const.DefaultWaterLevelY);
            hitSphereDir = new Vector3(dir.x, dir.y, dir.z);
            hitWS = h >= TerrainV6Const.DefaultWaterLevelY
                ? new Vector3(surfPos.x, surfPos.y, surfPos.z)
                : (center + hitSphereDir * targetR);

            PlanetSphereMath.SphereDirToFlat(dir, _coreX, _coreZ, _radiusM, out float wx, out float wz, out _);
            flatXZ = new Vector2(wx, wz);
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            ClearTree();

            while (_patchPool.Count > 0)
            {
                PatchObject po = _patchPool.Pop();
                DestroyObj(po.GroundMesh);
                DestroyObj(po.WaterMesh);
                DestroyObj(po.GroundGo);
            }
            _nodePool.Clear();

            _snapshot?.Dispose();
            _snapshot = null;

            DestroyObj(_groundMat);
            DestroyObj(_waterMat);
            _groundMat = null;
            _waterMat = null;

            DestroyObj(_rootGo);
            _paletteBinder.Dispose();

            // 恢复平面模式，避免污染其他场景或测试
            Shader.SetGlobalVector(PropPlanetSphereParams, Vector4.zero);
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
