// TerrainV6EcoPropStreamer — Zero-GC, zero-MPB GPU indirect streamer for Phase 2 ecological 3D kits:
// - 4 natural temperate tree species with native LOD0/LOD1/LOD2 + dedicated <=450-tri ShadowProxy
// - Old-growth deadwood (StandingSnag, FallenNurseLog, WeatheredStump)
// - 4 concave outer-bend cut-bank modules (Straight6m, CurveOut6m, End3m, SlumpFan)
// - 4 scree & graded river cobble clusters (ScreeA/B, CobbleCoarse/Fine; ShadowCastingMode.Off)
// Zero edits to TerrainV6WorldPresenter.cs or TerrainV6ChunkRenderer.cs.

using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    public sealed class TerrainV6EcoPropStreamer : IDisposable
    {
        private const float TileSizeM = TerrainV6EcoPropConst.TileSizeM; // 32m
        private const int MaxCachedTiles = 144;
        private const int MaxRebuildsPerFrame = 4;
        private const float TreeLod0DistM = 58.0f;
        private const float TreeLod1DistM = 115.0f;
        private const float TreeShadowMaxDistM = 90.0f;

        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";
        private const string ImpostorKeyword = "_FOLIAGE_IMPOSTOR";

        private sealed class IndirectBucket : IDisposable
        {
            public Mesh Mesh;
            public Material OwnedMaterial;
            public Material SourceMaterial;
            public GraphicsBuffer InstanceBuffer;
            public GraphicsBuffer IndirectArgsBuffer;
            public TerrainPropInstance[] Staging;
            public readonly uint[] IndirectArgs = new uint[5];
            public int Capacity;
            public int ActiveCount;
            public ShadowCastingMode ShadowMode;
            public bool ReceiveShadows;
            public Bounds WorldBounds;

            public void EnsureReady(int required, int hardCap, Material srcMat)
            {
                int target = Mathf.Clamp(Mathf.Max(64, Mathf.NextPowerOfTwo(Mathf.Max(1, required))), 64, hardCap);
                if (InstanceBuffer == null || Capacity < target)
                {
                    InstanceBuffer?.Release();
                    InstanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, target, 32);
                    Staging = new TerrainPropInstance[target];
                    Capacity = target;
                    if (OwnedMaterial != null) OwnedMaterial.SetBuffer(PropPropInstances, InstanceBuffer);
                }
                if (IndirectArgsBuffer == null)
                {
                    IndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
                }
                if (srcMat != null && (OwnedMaterial == null || SourceMaterial != srcMat))
                {
                    if (OwnedMaterial != null)
                    {
                        if (Application.isPlaying) UnityEngine.Object.Destroy(OwnedMaterial);
                        else UnityEngine.Object.DestroyImmediate(OwnedMaterial);
                    }
                    SourceMaterial = srcMat;
                    OwnedMaterial = new Material(srcMat)
                    {
                        name = srcMat.name + "_EcoIndirect",
                        enableInstancing = false,
                    };
                    OwnedMaterial.EnableKeyword(IndirectKeyword);
                    OwnedMaterial.SetBuffer(PropPropInstances, InstanceBuffer);
                }
            }

            public void Upload(int count, Mesh mesh, Bounds bounds, ShadowCastingMode shadowMode, bool receiveShadows)
            {
                Mesh = mesh;
                WorldBounds = bounds;
                ShadowMode = shadowMode;
                ReceiveShadows = receiveShadows;
                int clamped = Mathf.Clamp(count, 0, Capacity);
                ActiveCount = clamped;
                if (clamped <= 0 || mesh == null || OwnedMaterial == null || InstanceBuffer == null || IndirectArgsBuffer == null)
                {
                    ActiveCount = 0;
                    return;
                }
                InstanceBuffer.SetData(Staging, 0, 0, clamped);
                IndirectArgs[0] = mesh.GetIndexCount(0);
                IndirectArgs[1] = (uint)clamped;
                IndirectArgs[2] = mesh.GetIndexStart(0);
                IndirectArgs[3] = mesh.GetBaseVertex(0);
                IndirectArgs[4] = 0u;
                IndirectArgsBuffer.SetData(IndirectArgs);
            }

            public void Submit(Camera targetCamera, int layer)
            {
                if (ActiveCount <= 0 || Mesh == null || OwnedMaterial == null || IndirectArgsBuffer == null) return;
                var rp = new RenderParams(OwnedMaterial)
                {
                    worldBounds = WorldBounds,
                    shadowCastingMode = ShadowMode,
                    receiveShadows = ReceiveShadows,
                    matProps = null, // 严格 0 MaterialPropertyBlock
                    camera = targetCamera,
                    layer = layer,
                };
                Graphics.RenderMeshIndirect(rp, Mesh, IndirectArgsBuffer);
            }

            public void Dispose()
            {
                ActiveCount = 0;
                Mesh = null;
                SourceMaterial = null;
                if (OwnedMaterial != null)
                {
                    if (Application.isPlaying) UnityEngine.Object.Destroy(OwnedMaterial);
                    else UnityEngine.Object.DestroyImmediate(OwnedMaterial);
                    OwnedMaterial = null;
                }
                InstanceBuffer?.Release();
                InstanceBuffer = null;
                IndirectArgsBuffer?.Release();
                IndirectArgsBuffer = null;
                Staging = null;
                Capacity = 0;
            }
        }

        private sealed class CachedEcoTile
        {
            public long Key;
            public int TileX;
            public int TileZ;
            public int LastUsedFrame;

            public readonly TerrainPropInstance[][] Slots = new TerrainPropInstance[TerrainV6EcoPropConst.CountSlots][];
            public readonly int[] Counts = new int[TerrainV6EcoPropConst.CountSlots];

            public CachedEcoTile()
            {
                Slots[0] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                Slots[1] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                Slots[2] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                Slots[3] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                Slots[4] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                Slots[5] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                Slots[6] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                Slots[7] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                Slots[8] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                Slots[9] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                Slots[10] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                Slots[11] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                Slots[12] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                Slots[13] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                Slots[14] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                Slots[15] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                Slots[16] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                Slots[17] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                Slots[18] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                Slots[19] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
                Slots[20] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
                Slots[21] = new TerrainPropInstance[TerrainV6EcoPropConst.CapVinePerTile];
                Slots[22] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[23] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[24] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[25] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                Slots[26] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                Slots[27] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                Slots[28] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                Slots[29] = new TerrainPropInstance[TerrainV6EcoPropConst.CapBasaltHexPerTile];
                Slots[30] = new TerrainPropInstance[TerrainV6EcoPropConst.CapQuartzPerTile];
                Slots[31] = new TerrainPropInstance[TerrainV6EcoPropConst.CapIceCliffPerTile];
                Slots[32] = new TerrainPropInstance[TerrainV6EcoPropConst.CapIciclePerTile];
                Slots[33] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCommTowerPerTile];
                Slots[34] = new TerrainPropInstance[TerrainV6EcoPropConst.CapBrokenViaductPerTile];
                Slots[35] = new TerrainPropInstance[TerrainV6EcoPropConst.CapMegapipePerTile];
                Slots[36] = new TerrainPropInstance[TerrainV6EcoPropConst.CapSiloBasePerTile];
                Slots[37] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShaleOutcropPerTile];
                Slots[38] = new TerrainPropInstance[TerrainV6EcoPropConst.CapSulfurVentPerTile];
                Slots[39] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[40] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[41] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[42] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                Slots[43] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
            }

            public TerrainPropInstance[] GetSlotArray(int slotIdx) => Slots[slotIdx];
        }

        private readonly PlanetRuntimeContext _context;
        private readonly PlanetArtPack _artPack;
        private readonly PlanetEcoPackV6 _ecoPack;
        private readonly Vector3 _originOffset;
        private readonly TerrainV6EcoPropScratch _aotScratch = new TerrainV6EcoPropScratch();

        // 4 树种 × (LOD0, LOD1, LOD2, ShadowProxy) = 16 桶
        private readonly IndirectBucket[,] _treeBuckets = new IndirectBucket[4, 4];
        // 4 多样树形（宽冠伞树 / 高挑细干疏枝 / 花树 / 半枯枝老树）× 4 LOD = 16 桶
        private readonly IndirectBucket[,] _diverseTreeBuckets = new IndirectBucket[4, 4];
        // 2 态灌木 (ShrubLush, ShrubDry) + 悬垂藤蔓 (VineHanging)
        private readonly IndirectBucket[] _shrubBuckets = new IndirectBucket[2];
        private readonly IndirectBucket _vineBucket = new IndirectBucket();
        // 3 死木桶 (Snag, NurseLog, Stump)
        private readonly IndirectBucket[] _deadwoodBuckets = new IndirectBucket[3];
        // 4 内凹断层桶 (Straight, CurveOut, End, SlumpFan)
        private readonly IndirectBucket[] _cutbankBuckets = new IndirectBucket[4];
        // 4 碎石/卵石簇桶 (ScreeA, ScreeB, CobbleCoarse, CobbleFine)
        private readonly IndirectBucket[] _rockClusterBuckets = new IndirectBucket[4];
        // 8 套硬朗多态复合山体岩块桶 (3 旧: PeakA, PeakB, RidgeSpur + 5 新: SteppedTerrace, TiltedSlab, TwinSpire, ErodedPillar, FracturedButtress)
        private readonly IndirectBucket[] _cragBuckets = new IndirectBucket[8];
        // 4 路弯/桥头/坡缘故事引导点缀桶 (ECO-R19: WoodFence, StoneWall, Signpost, BridgeBollard)
        private readonly IndirectBucket[] _storyBuckets = new IndirectBucket[4];
        // 10 专属生态结构套件桶 (槽位 29..38：玄武岩六棱柱/石英晶簇/蓝冰断崖/冰瀑/倾倒通信塔/断桥/荒漠巨管/圆形基座/页岩露头/硫磺喷气锥)
        private readonly IndirectBucket[] _biomeKitBuckets = new IndirectBucket[10];
        // 远树交叉 3 面片代理统一桶（AGL >= 85m 将全部 32 树桶收敛为 1 次绘制，每树仅 6 三角面！）
        private readonly IndirectBucket _treeImpostorBucket = new IndirectBucket();
        private Mesh _treeImpostorMesh;
        private readonly Mesh[] _biomeKitMeshes = new Mesh[10];
        private bool _biomeKitMeshesLoaded;

        private readonly Dictionary<long, CachedEcoTile> _cache = new Dictionary<long, CachedEcoTile>(MaxCachedTiles);
        private readonly Stack<CachedEcoTile> _tilePool = new Stack<CachedEcoTile>(MaxCachedTiles);
        private readonly List<CachedEcoTile> _activeTiles = new List<CachedEcoTile>(96);
        private readonly List<long> _evictKeys = new List<long>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];

        private int _frameTick;
        private int _lastEcoVersion = -1;
        private uint _lastSeed;
        private Vector3 _lastLodCamPos;
        private int _lastFocusTx = int.MinValue;
        private int _lastFocusTz = int.MinValue;
        private int _lastViewRadius = -1;
        private ulong _lastVisibleHash;
        private int _lastZoomFlags = -1;
        private Vector3 _lastViewOriginOffset;
        private bool _forceReupload = true;
        private bool _sphereProjectionEnabled;
        private float _sphereRadiusM = PlanetSphereMath.DefaultRadiusM;
        private float _sphereCoreX;
        private float _sphereCoreZ;
        private bool _disposed;

        /// <summary>启用/关闭真 3D 球面实例投影（默认关闭，平面模式逐比特不变）。</summary>
        public void SetSphereProjection(bool enabled, float radiusM, float coreX = 0f, float coreZ = 0f)
        {
            float clampedR = PlanetSphereMath.ClampRadius(radiusM);
            if (_sphereProjectionEnabled == enabled &&
                Mathf.Abs(_sphereRadiusM - clampedR) < 0.01f &&
                Mathf.Abs(_sphereCoreX - coreX) < 0.01f &&
                Mathf.Abs(_sphereCoreZ - coreZ) < 0.01f)
            {
                return;
            }
            _sphereProjectionEnabled = enabled;
            _sphereRadiusM = clampedR;
            _sphereCoreX = coreX;
            _sphereCoreZ = coreZ;
            _forceReupload = true;
            _lastZoomFlags = -1;
            _lastVisibleHash = 0UL;
        }

        public int LastTreeCount { get; private set; }
        public int LastDiverseTreeCount { get; private set; }
        public int LastShrubCount { get; private set; }
        public int LastVineCount { get; private set; }
        public int LastDeadwoodCount { get; private set; }
        public int LastCutbankCount { get; private set; }
        public int LastScreeCount { get; private set; }
        public int LastCobbleCount { get; private set; }
        public int LastCragCount { get; private set; }
        public int LastStoryPropCount { get; private set; }
        /// <summary>生态瓦片实体碰撞圆集合版本号（瓦片重建或缓存失效时递增，供外部零开销脏同步）。</summary>
        public int SolidCircleRevision { get; private set; }

        public TerrainV6EcoPropStreamer(
            PlanetRuntimeContext context,
            PlanetArtPack artPack,
            PlanetEcoPackV6 ecoPack,
            Vector3 originOffset)
        {
            _context = context;
            _artPack = artPack;
            _ecoPack = ecoPack;
            _originOffset = originOffset;

            for (int s = 0; s < 4; s++)
            {
                for (int l = 0; l < 4; l++)
                {
                    _treeBuckets[s, l] = new IndirectBucket();
                    _diverseTreeBuckets[s, l] = new IndirectBucket();
                }
            }
            for (int i = 0; i < 2; i++) _shrubBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 3; i++) _deadwoodBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 4; i++) _cutbankBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 4; i++) _rockClusterBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 8; i++) _cragBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 4; i++) _storyBuckets[i] = new IndirectBucket();
            for (int i = 0; i < 10; i++) _biomeKitBuckets[i] = new IndirectBucket();
            _treeImpostorMesh = BuildTreeImpostorMesh();
        }

        private static Mesh BuildTreeImpostorMesh()
        {
            // 3 片交叉代理（双垂直正交片 + 1 顶部水平片），兼顾斜俯视与 75°~85° 顶视，仅 12 顶点 / 6 三角面！
            // 严格映射至 env_earth_foliage_atlas 的 OAK_LEAF 区域 (u=[0.012,0.242], v=[0.012,0.488])，
            // 并遵守 @mesh-assets 冠层顶点色契约 (R=1.0, G=暴露度, B=AO, A=1.0)。
            const float u0 = 0.012f, u1 = 0.242f, v0 = 0.012f, v1 = 0.488f;
            const float hw = 3.2f, hTop = 6.4f, hBase = 0.3f, hCap = 4.3f, capHw = 3.0f;

            var verts = new Vector3[]
            {
                // Quad 0 (XY 垂直片)
                new Vector3(-hw, hBase, 0f), new Vector3(hw, hBase, 0f), new Vector3(hw, hTop, 0f), new Vector3(-hw, hTop, 0f),
                // Quad 1 (YZ 垂直片)
                new Vector3(0f, hBase, -hw), new Vector3(0f, hBase, hw), new Vector3(0f, hTop, hw), new Vector3(0f, hTop, -hw),
                // Quad 2 (XZ 顶部水平冠盖片，防顶视变细十字线)
                new Vector3(-capHw, hCap, -capHw), new Vector3(capHw, hCap, -capHw), new Vector3(capHw, hCap, capHw), new Vector3(-capHw, hCap, capHw),
            };
            var nrms = new Vector3[]
            {
                new Vector3(0f, 0.72f, 0.69f), new Vector3(0f, 0.72f, 0.69f), Vector3.up, Vector3.up,
                new Vector3(0.69f, 0.72f, 0f), new Vector3(0.69f, 0.72f, 0f), Vector3.up, Vector3.up,
                Vector3.up, Vector3.up, Vector3.up, Vector3.up,
            };
            var uvs = new Vector2[]
            {
                new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1), new Vector2(u0, v1),
                new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1), new Vector2(u0, v1),
                new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1), new Vector2(u0, v1),
            };
            var cols = new Color[]
            {
                new Color(1f, 0.35f, 0.72f, 1f), new Color(1f, 0.35f, 0.72f, 1f), new Color(1f, 0.96f, 0.95f, 1f), new Color(1f, 0.96f, 0.95f, 1f),
                new Color(1f, 0.35f, 0.72f, 1f), new Color(1f, 0.35f, 0.72f, 1f), new Color(1f, 0.96f, 0.95f, 1f), new Color(1f, 0.96f, 0.95f, 1f),
                new Color(1f, 0.90f, 0.92f, 1f), new Color(1f, 0.90f, 0.92f, 1f), new Color(1f, 0.90f, 0.92f, 1f), new Color(1f, 0.90f, 0.92f, 1f),
            };
            var tris = new int[]
            {
                0, 2, 1, 0, 3, 2,
                4, 6, 5, 4, 7, 6,
                8, 10, 9, 8, 11, 10,
            };
            var mesh = new Mesh { name = "TerrainV6_TreeImpostorCrossCard", hideFlags = HideFlags.DontSave };
            mesh.SetVertices(verts);
            mesh.SetNormals(nrms);
            mesh.SetUVs(0, uvs);
            mesh.SetColors(cols);
            mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private void ClearAllBuckets()
        {
            for (int s = 0; s < 4; s++)
            {
                for (int l = 0; l < 4; l++)
                {
                    _treeBuckets[s, l].ActiveCount = 0;
                    _diverseTreeBuckets[s, l].ActiveCount = 0;
                }
            }
            _treeImpostorBucket.ActiveCount = 0;
            for (int i = 0; i < 2; i++) _shrubBuckets[i].ActiveCount = 0;
            _vineBucket.ActiveCount = 0;
            for (int i = 0; i < 3; i++) _deadwoodBuckets[i].ActiveCount = 0;
            for (int i = 0; i < 4; i++) _cutbankBuckets[i].ActiveCount = 0;
            for (int i = 0; i < 4; i++) _rockClusterBuckets[i].ActiveCount = 0;
            for (int i = 0; i < 8; i++) _cragBuckets[i].ActiveCount = 0;
            for (int i = 0; i < 4; i++) _storyBuckets[i].ActiveCount = 0;
            for (int i = 0; i < 10; i++) _biomeKitBuckets[i].ActiveCount = 0;
        }

        public void InvalidateAllTiles()
        {
            foreach (var kv in _cache) _tilePool.Push(kv.Value);
            _cache.Clear();
            _forceReupload = true;
            SolidCircleRevision++;
        }

        /// <summary>
        /// 契约 E：零 GC 收集焦点半径内已缓存生态瓦片的实体障碍圆（树干/枯木/河岸断层/复合山岩/路边石墙栅栏/生态巨构），
        /// 自动排除灌木/藤蔓/碎石卵石簇等可通行装饰物；扫描 _cache 而非仅视锥 _activeTiles，避免倒车或视野外单位穿树。
        /// </summary>
        public void CollectActiveSolidCircles(
            float focusX,
            float focusZ,
            float radiusMeters,
            List<TerrainPropColliderCircle> dest,
            int maxCount = 1024)
        {
            if (dest == null) return;
            dest.Clear();
            if (_disposed || radiusMeters <= 0.1f || maxCount <= 0) return;

            float rSq = radiusMeters * radiusMeters;
            float tileHalfDiag = TileSizeM * 0.72f;
            float tileCullDist = radiusMeters + tileHalfDiag;
            float tileCullSq = tileCullDist * tileCullDist;

            foreach (var kv in _cache)
            {
                if (dest.Count >= maxCount) break;
                CachedEcoTile tile = kv.Value;
                float tCx = (tile.TileX + 0.5f) * TileSizeM + _originOffset.x;
                float tCz = (tile.TileZ + 0.5f) * TileSizeM + _originOffset.z;
                float tdx = tCx - focusX;
                float tdz = tCz - focusZ;
                if (tdx * tdx + tdz * tdz > tileCullSq) continue;

                for (int slot = 0; slot < TerrainV6EcoPropConst.CountSlots && dest.Count < maxCount; slot++)
                {
                    float baseR = GetSolidRadiusForSlot(slot, out float minR, out float maxR);
                    if (baseR <= 0f) continue;

                    int count = tile.Counts[slot];
                    if (count <= 0) continue;
                    TerrainPropInstance[] arr = tile.Slots[slot];
                    for (int i = 0; i < count && dest.Count < maxCount; i++)
                    {
                        TerrainPropInstance inst = arr[i];
                        float wx = inst.PositionWS.x;
                        float wz = inst.PositionWS.z;
                        float dx = wx - focusX;
                        float dz = wz - focusZ;
                        if (dx * dx + dz * dz > rSq) continue;

                        float sx = Mathf.Abs(Mathf.HalfToFloat((ushort)(inst.ScaleXY_F16x2 & 0xFFFFu)));
                        float sz = Mathf.Abs(Mathf.HalfToFloat((ushort)(inst.ScaleZ_SliceFlags & 0xFFFFu)));
                        float sXZ = Mathf.Max(0.2f, (sx + sz) * 0.5f);
                        float rad = Mathf.Clamp(baseR * sXZ, minR, maxR);
                        dest.Add(new TerrainPropColliderCircle(wx, wz, rad));
                    }
                }
            }
        }

        private static float GetSolidRadiusForSlot(int slot, out float minR, out float maxR)
        {
            // 0..3: 4 温带树种（树干半径）
            if (slot <= 3) { minR = 0.25f; maxR = 1.25f; return 0.38f; }
            // 4..6: 死木（枯立木/倒木/树桩）
            if (slot == 4) { minR = 0.22f; maxR = 1.1f; return 0.35f; }
            if (slot == 5) { minR = 0.45f; maxR = 1.8f; return 0.85f; }
            if (slot == 6) { minR = 0.28f; maxR = 1.1f; return 0.42f; }
            // 7..10: 内凹河岸断层
            if (slot <= 10) { minR = 0.6f; maxR = 3.0f; return 1.15f; }
            // 11..14: 碎石/卵石簇（可通行装饰）
            if (slot <= 14) { minR = 0f; maxR = 0f; return 0f; }
            // 15..18: 4 多样树形（树干半径）
            if (slot <= 18) { minR = 0.24f; maxR = 1.2f; return 0.36f; }
            // 19..21: 灌木与悬垂藤蔓（可通行装饰）
            if (slot <= 21) { minR = 0f; maxR = 0f; return 0f; }
            // 22..24: 复合山体岩块
            if (slot <= 24) { minR = 1.0f; maxR = 5.5f; return 2.0f; }
            // 25..28: 故事引导点缀（栅栏/石墙/路标/桥墩）
            if (slot == 25) { minR = 0.35f; maxR = 1.4f; return 0.65f; }
            if (slot == 26) { minR = 0.45f; maxR = 1.8f; return 0.85f; }
            if (slot == 27) { minR = 0.18f; maxR = 0.55f; return 0.25f; }
            if (slot == 28) { minR = 0.25f; maxR = 0.75f; return 0.35f; }
            // 29..38: 专属生态结构套件
            switch (slot)
            {
                case 29: minR = 0.8f; maxR = 4.2f; return 1.6f;  // 玄武岩六棱柱
                case 30: minR = 0.6f; maxR = 3.2f; return 1.1f;  // 石英晶簇
                case 31: minR = 1.1f; maxR = 5.5f; return 2.2f;  // 蓝冰断崖
                case 32: minR = 0.6f; maxR = 3.2f; return 1.2f;  // 冰瀑
                case 33: minR = 0.8f; maxR = 3.5f; return 1.4f;  // 倾倒通信塔
                case 34: minR = 1.2f; maxR = 6.0f; return 2.4f;  // 断桥
                case 35: minR = 0.9f; maxR = 4.5f; return 1.8f;  // 荒漠巨管
                case 36: minR = 1.3f; maxR = 6.0f; return 2.6f;  // 圆形基座
                case 37: minR = 0.7f; maxR = 3.8f; return 1.4f;  // 页岩露头
                case 38: minR = 0.6f; maxR = 3.2f; return 1.2f;  // 硫磺喷气锥
            }
            // 39..43: 5 新复合山体岩块
            if (slot <= 43) { minR = 1.0f; maxR = 5.8f; return 2.1f; }
            minR = 0f; maxR = 0f; return 0f;
        }

        public void UpdateWindow(
            Camera cam,
            Vector3 focusWorldPos,
            int viewRadiusChunks,
            Vector3 viewOriginOffset,
            bool buildAllImmediate = false,
            bool submitImmediate = true,
            int submitLayer = 0)
        {
            if (_disposed || _context?.Source?.Plan == null || !_context.Source.Plan.IsCreated) return;
            _frameTick++;

            TerrainV6MacroPlan plan = _context.Source.Plan;
            int ecoVer = TerrainEcologySharedParams.Version;
            if (ecoVer != _lastEcoVersion || plan.PlanetSeed != _lastSeed)
            {
                _lastEcoVersion = ecoVer;
                _lastSeed = plan.PlanetSeed;
                InvalidateAllTiles();
            }

            TerrainV6ZoomLodSnapshot zoom = TerrainV6ZoomLodBus.Current;
            bool hasZoom = zoom.IsValid;
            float treeImpostorBlend = hasZoom ? Mathf.Clamp01(zoom.TreeImpostorBlend01) : 0f;
            bool hideAllEcoProps = hasZoom && zoom.HideAllEcoProps;
            bool hideAllTrees = hasZoom && (zoom.HideAllTrees || hideAllEcoProps);
            bool hideMinorProps = hasZoom && (zoom.HideMinorProps || hideAllEcoProps);
            bool hideMajorProps = hasZoom && (zoom.MajorPropFade01 <= 0.005f || hideAllEcoProps);
            // 3D 树与远景 Impostor 在 (0.01, 0.99) 区间同时提交，由 PlanetFoliageV6 执行互补 4×4 Bayer 交叉溶解
            bool use3DTrees = !hideAllTrees && (!hasZoom || treeImpostorBlend < 0.99f);
            bool useImpostor = !hideAllTrees && hasZoom && treeImpostorBlend > 0.01f;

            if (hideAllEcoProps)
            {
                // 仅静默清空绘制计数，绝不销毁 _cache LRU 瓦片缓存（上下拉镜头零重建卡顿）
                ClearAllBuckets();
                _forceReupload = true;
                _lastZoomFlags = -1;
                LastTreeCount = 0;
                LastDiverseTreeCount = 0;
                LastShrubCount = 0;
                LastVineCount = 0;
                LastDeadwoodCount = 0;
                LastCutbankCount = 0;
                LastScreeCount = 0;
                LastCobbleCount = 0;
                LastCragCount = 0;
                LastStoryPropCount = 0;
                return;
            }

            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            int radius = Mathf.Clamp(viewRadiusChunks, 2, 6);
            int fTx = Mathf.FloorToInt(focusWorldPos.x / TileSizeM);
            int fTz = Mathf.FloorToInt(focusWorldPos.z / TileSizeM);
            Vector3 lodRefPos = cam != null ? (cam.transform.position - viewOriginOffset) : (focusWorldPos + new Vector3(0f, 35f, 0f));
            if (_sphereProjectionEnabled && cam != null)
            {
                PlanetSphereMath.SpherePosToFlat(
                    new Unity.Mathematics.float3(lodRefPos.x, lodRefPos.y, lodRefPos.z),
                    _sphereCoreX, _sphereCoreZ, _sphereRadiusM,
                    out float flatX, out float flatZ, out float elevY, out _, out _);
                lodRefPos = new Vector3(flatX, elevY, flatZ);
            }

            bool useTrapezoid = !_sphereProjectionEnabled && hasZoom && zoom.HasGroundFrustum;
            bool freezeNewTiles = hasZoom && zoom.IsFastZooming && !buildAllImmediate;
            if (cam != null)
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            _activeTiles.Clear();
            ulong visibleHash = 14695981039346656037UL;
            int rebuilt = 0;
            int maxRebuild = buildAllImmediate ? 144 : MaxRebuildsPerFrame;
            for (int tz = fTz - radius; tz <= fTz + radius; tz++)
            {
                float tMinZ = tz * TileSizeM + _originOffset.z;
                float tMaxZ = tMinZ + TileSizeM;
                float tCz = (tMinZ + tMaxZ) * 0.5f;
                for (int tx = fTx - radius; tx <= fTx + radius; tx++)
                {
                    float tMinX = tx * TileSizeM + _originOffset.x;
                    float tMaxX = tMinX + TileSizeM;
                    float tCx = (tMinX + tMaxX) * 0.5f;

                    // 地面视锥梯形裁剪 + 6 平面视锥严格裁剪（彻底终止 360° 全向盲提交 68 桶！）
                    if (useTrapezoid && !zoom.IntersectsAabbXZ(tMinX, tMinZ, tMaxX, tMaxZ)) continue;
                    if (cam != null)
                    {
                        Vector3 tileCenterWS = _sphereProjectionEnabled
                            ? ToVector3(PlanetSphereMath.FlatToSpherePos(tCx, focusWorldPos.y + 18f, tCz, _sphereCoreX, _sphereCoreZ, _sphereRadiusM)) + viewOriginOffset
                            : new Vector3(tCx + viewOriginOffset.x, focusWorldPos.y + 18f + viewOriginOffset.y, tCz + viewOriginOffset.z);
                        float extent = _sphereProjectionEnabled ? Mathf.Max(TileSizeM * 1.6f, 64f) : (TileSizeM + 10f);
                        Bounds tileBounds = new Bounds(tileCenterWS, new Vector3(extent, _sphereProjectionEnabled ? extent : 110f, extent));
                        if (!GeometryUtility.TestPlanesAABB(_frustumPlanes, tileBounds)) continue;
                    }

                    long key = TerrainV6Math.PackChunkKey(tx, tz);
                    if (!_cache.TryGetValue(key, out CachedEcoTile tile))
                    {
                        if (freezeNewTiles || rebuilt >= maxRebuild) continue;
                        tile = _tilePool.Count > 0 ? _tilePool.Pop() : new CachedEcoTile();
                        tile.Key = key;
                        tile.TileX = tx;
                        tile.TileZ = tz;
                        BuildTileBurst(plan, in eco, tile);
                        _cache[key] = tile;
                        rebuilt++;
                        SolidCircleRevision++;
                    }
                    tile.LastUsedFrame = _frameTick;
                    _activeTiles.Add(tile);
                    visibleHash = (visibleHash ^ unchecked((ulong)key)) * 1099511628211UL;
                }
            }

            EvictLruIfNeeded();

            int zoomFlags = (hideMinorProps ? 1 : 0) | (hideMajorProps ? 2 : 0) | (use3DTrees ? 4 : 0) | (useImpostor ? 8 : 0);
            bool originMoved = (viewOriginOffset - _lastViewOriginOffset).sqrMagnitude > 1e-6f;
            bool windowChanged = originMoved || fTx != _lastFocusTx || fTz != _lastFocusTz || radius != _lastViewRadius || visibleHash != _lastVisibleHash || zoomFlags != _lastZoomFlags;
            bool lodCamMoved = use3DTrees && (lodRefPos - _lastLodCamPos).sqrMagnitude > 36.0f; // 每移动 >6m 重算一次树 3D 距离 LOD0/1/2
            if (_forceReupload || rebuilt > 0 || windowChanged || lodCamMoved)
            {
                _forceReupload = false;
                _lastViewOriginOffset = viewOriginOffset;
                _lastFocusTx = fTx;
                _lastFocusTz = fTz;
                _lastViewRadius = radius;
                _lastVisibleHash = visibleHash;
                _lastZoomFlags = zoomFlags;
                _lastLodCamPos = lodRefPos;
                UploadAllBuckets(lodRefPos, focusWorldPos + viewOriginOffset, viewOriginOffset, (radius + 2) * TileSizeM, hideMinorProps, hideMajorProps, use3DTrees, useImpostor);
            }

            if (submitImmediate)
            {
                SubmitForCamera(null, submitLayer);
            }
        }

        public void SubmitForCamera(Camera targetCamera, int layer = 0)
        {
            if (_disposed) return;
            for (int s = 0; s < 4; s++)
            {
                for (int l = 0; l < 4; l++)
                {
                    _treeBuckets[s, l].Submit(targetCamera, layer);
                    _diverseTreeBuckets[s, l].Submit(targetCamera, layer);
                }
            }
            _treeImpostorBucket.Submit(targetCamera, layer);
            for (int i = 0; i < 2; i++) _shrubBuckets[i].Submit(targetCamera, layer);
            _vineBucket.Submit(targetCamera, layer);
            for (int i = 0; i < 3; i++) _deadwoodBuckets[i].Submit(targetCamera, layer);
            for (int i = 0; i < 4; i++) _cutbankBuckets[i].Submit(targetCamera, layer);
            for (int i = 0; i < 4; i++) _rockClusterBuckets[i].Submit(targetCamera, layer);
            for (int i = 0; i < 8; i++) _cragBuckets[i].Submit(targetCamera, layer);
            for (int i = 0; i < 4; i++) _storyBuckets[i].Submit(targetCamera, layer);
            for (int i = 0; i < 10; i++) _biomeKitBuckets[i].Submit(targetCamera, layer);
        }

        private void BuildTileBurst(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            CachedEcoTile tile)
        {
            TerrainV6EcoPropRunner.RunTileManaged(
                plan,
                in eco,
                _originOffset,
                tile.TileX,
                tile.TileZ,
                _aotScratch,
                tile.Slots,
                tile.Counts);
        }

        private void UploadAllBuckets(Vector3 lodCamPos, Vector3 worldCenter, Vector3 viewOriginOffset, float boundsRadius, bool hideMinorProps, bool hideMajorProps, bool use3DTrees, bool useImpostor)
        {
            Vector3 boundsCenter = _sphereProjectionEnabled
                ? ToVector3(PlanetSphereMath.FlatToSpherePos(worldCenter.x - viewOriginOffset.x, worldCenter.y - viewOriginOffset.y, worldCenter.z - viewOriginOffset.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM)) + viewOriginOffset
                : worldCenter;
            float boundsExtent = _sphereProjectionEnabled ? Mathf.Max(boundsRadius * 2f + 160f, 320f) : boundsRadius * 2f;
            Bounds drawBounds = new Bounds(boundsCenter, new Vector3(boundsExtent, _sphereProjectionEnabled ? boundsExtent : 110f, boundsExtent));
            float lod0Sq = TreeLod0DistM * TreeLod0DistM;
            float lod1Sq = TreeLod1DistM * TreeLod1DistM;
            float shSq = TreeShadowMaxDistM * TreeShadowMaxDistM;

            Material sharedTreeMat = ResolveTreeMaterial();
            Mesh fallbackTreeMesh = ResolveFallbackTreeMesh();
            int totalTrees = 0;
            int diverseTotal = 0;
            int impTotalTrees = 0;
            int impDiverseTotal = 0;

            if (!useImpostor)
            {
                _treeImpostorBucket.ActiveCount = 0;
            }
            else
            {
                // 远景树交叉 3 面片 Impostor 桶（交叉溶解区间与 3D 树并存提交；纯远树区间独占 1 次绘制，每树 6 tris）
                int impTotal = 0;
                for (int ti = 0; ti < _activeTiles.Count; ti++)
                {
                    CachedEcoTile tile = _activeTiles[ti];
                    for (int s = 0; s < 4; s++) impTotal += tile.Counts[s];
                    for (int d = 0; d < 4; d++) impTotal += tile.Counts[15 + d];
                }
                if (impTotal > 0 && sharedTreeMat != null && _treeImpostorMesh != null)
                {
                    _treeImpostorBucket.EnsureReady(impTotal, 8192, sharedTreeMat);
                    if (_treeImpostorBucket.OwnedMaterial != null) _treeImpostorBucket.OwnedMaterial.EnableKeyword(ImpostorKeyword);
                    int cursor = 0;
                    int cap = _treeImpostorBucket.Capacity;
                    for (int ti = 0; ti < _activeTiles.Count && cursor < cap; ti++)
                    {
                        CachedEcoTile tile = _activeTiles[ti];
                        for (int s = 0; s < 4 && cursor < cap; s++)
                        {
                            int len = tile.Counts[s];
                            if (len <= 0) continue;
                            int toCopy = Mathf.Min(len, cap - cursor);
                            Array.Copy(tile.GetSlotArray(s), 0, _treeImpostorBucket.Staging, cursor, toCopy);
                            cursor += toCopy;
                            impTotalTrees += toCopy;
                        }
                        for (int d = 0; d < 4 && cursor < cap; d++)
                        {
                            int slotIdx = 15 + d;
                            int len = tile.Counts[slotIdx];
                            if (len <= 0) continue;
                            int toCopy = Mathf.Min(len, cap - cursor);
                            Array.Copy(tile.GetSlotArray(slotIdx), 0, _treeImpostorBucket.Staging, cursor, toCopy);
                            cursor += toCopy;
                            impDiverseTotal += toCopy;
                        }
                    }
                    ProjectStagingIfSphere(_treeImpostorBucket.Staging, cursor);
                    Bounds impBounds = ComputeTightBounds(_treeImpostorBucket.Staging, cursor, viewOriginOffset, drawBounds, 10f);
                    _treeImpostorBucket.Upload(cursor, _treeImpostorMesh, impBounds, ShadowCastingMode.Off, false);
                }
                else
                {
                    _treeImpostorBucket.ActiveCount = 0;
                }
            }

            if (!use3DTrees)
            {
                for (int s = 0; s < 4; s++)
                {
                    for (int l = 0; l < 4; l++)
                    {
                        _treeBuckets[s, l].ActiveCount = 0;
                        _diverseTreeBuckets[s, l].ActiveCount = 0;
                    }
                }
                LastTreeCount = impTotalTrees;
                LastDiverseTreeCount = impDiverseTotal;
            }
            else
            {
                // 1. 4 树种多级 LOD0/1/2 + 专用 ShadowProxy（真实 3D 距离，修复高空 142m 误判 LOD0！）
                for (int s = 0; s < 4; s++)
                {
                    TreeSpeciesVisualSlot slot = _ecoPack != null ? _ecoPack.GetTreeSlot(s) : default;
                    Material mat = slot.FoliageMaterial != null ? slot.FoliageMaterial : sharedTreeMat;
                    Mesh mLod0 = slot.PickRenderMesh(0) ?? fallbackTreeMesh;
                    Mesh mLod1 = slot.PickRenderMesh(1) ?? mLod0;
                    Mesh mLod2 = slot.PickRenderMesh(2) ?? mLod1;
                    Mesh mShadow = slot.PickShadowMesh();

                    if (mat == null || mLod0 == null)
                    {
                        for (int l = 0; l < 4; l++) _treeBuckets[s, l].ActiveCount = 0;
                        continue;
                    }

                    int speciesTotal = 0;
                    for (int ti = 0; ti < _activeTiles.Count; ti++) speciesTotal += _activeTiles[ti].Counts[s];
                    totalTrees += speciesTotal;
                    if (speciesTotal <= 0)
                    {
                        for (int l = 0; l < 4; l++) _treeBuckets[s, l].ActiveCount = 0;
                        continue;
                    }

                    bool hasDedicatedShadowProxy = mShadow != null && mShadow != mLod0;
                    ShadowCastingMode renderCast = hasDedicatedShadowProxy ? ShadowCastingMode.Off : ShadowCastingMode.On;

                    _treeBuckets[s, 0].EnsureReady(speciesTotal, 2048, mat);
                    _treeBuckets[s, 1].EnsureReady(speciesTotal, 2048, mat);
                    _treeBuckets[s, 2].EnsureReady(speciesTotal, 2048, mat);
                    if (hasDedicatedShadowProxy) _treeBuckets[s, 3].EnsureReady(speciesTotal, 2048, mat);

                    int c0 = 0, c1 = 0, c2 = 0, cSh = 0;
                    for (int ti = 0; ti < _activeTiles.Count; ti++)
                    {
                        CachedEcoTile tile = _activeTiles[ti];
                        int len = tile.Counts[s];
                        if (len <= 0) continue;
                        TerrainPropInstance[] src = tile.GetSlotArray(s);
                        for (int k = 0; k < len; k++)
                        {
                            TerrainPropInstance inst = src[k];
                            float dx = inst.PositionWS.x - lodCamPos.x;
                            float dy = inst.PositionWS.y - lodCamPos.y;
                            float dz = inst.PositionWS.z - lodCamPos.z;
                            float dSq = dx * dx + dy * dy + dz * dz;

                            if (dSq <= lod0Sq)
                            {
                                if (c0 < _treeBuckets[s, 0].Capacity) _treeBuckets[s, 0].Staging[c0++] = inst;
                            }
                            else if (dSq <= lod1Sq)
                            {
                                if (c1 < _treeBuckets[s, 1].Capacity) _treeBuckets[s, 1].Staging[c1++] = inst;
                            }
                            else
                            {
                                if (c2 < _treeBuckets[s, 2].Capacity) _treeBuckets[s, 2].Staging[c2++] = inst;
                            }

                            if (hasDedicatedShadowProxy && dSq <= shSq && cSh < _treeBuckets[s, 3].Capacity)
                            {
                                _treeBuckets[s, 3].Staging[cSh++] = inst;
                            }
                        }
                    }

                    ProjectStagingIfSphere(_treeBuckets[s, 0].Staging, c0);
                    ProjectStagingIfSphere(_treeBuckets[s, 1].Staging, c1);
                    ProjectStagingIfSphere(_treeBuckets[s, 2].Staging, c2);
                    _treeBuckets[s, 0].Upload(c0, mLod0, ComputeTightBounds(_treeBuckets[s, 0].Staging, c0, viewOriginOffset, drawBounds, 12f), renderCast, true);
                    _treeBuckets[s, 1].Upload(c1, mLod1, ComputeTightBounds(_treeBuckets[s, 1].Staging, c1, viewOriginOffset, drawBounds, 12f), renderCast, true);
                    _treeBuckets[s, 2].Upload(c2, mLod2, ComputeTightBounds(_treeBuckets[s, 2].Staging, c2, viewOriginOffset, drawBounds, 12f), ShadowCastingMode.Off, true);
                    if (hasDedicatedShadowProxy)
                    {
                        ProjectStagingIfSphere(_treeBuckets[s, 3].Staging, cSh);
                        _treeBuckets[s, 3].Upload(cSh, mShadow, ComputeTightBounds(_treeBuckets[s, 3].Staging, cSh, viewOriginOffset, drawBounds, 12f), ShadowCastingMode.ShadowsOnly, false);
                    }
                    else
                    {
                        _treeBuckets[s, 3].ActiveCount = 0;
                    }
                }
                LastTreeCount = totalTrees;

                // 1.5. 4 种多样树形（宽冠伞树 / 高挑细干 / 花树 / 半枯枝老树，槽位 15..18）
                for (int d = 0; d < 4; d++)
                {
                    int slotIdx = 15 + d;
                    TreeSpeciesVisualSlot dSlot = _ecoPack != null ? _ecoPack.GetTreeSlot(4 + d) : default;
                    Material dMat = dSlot.FoliageMaterial != null ? dSlot.FoliageMaterial : sharedTreeMat;
                    Mesh dFallback = _ecoPack != null ? _ecoPack.GetTreeSlot(d == 1 ? 1 : 0).PickRenderMesh(0) : fallbackTreeMesh;
                    Mesh dm0 = dSlot.PickRenderMesh(0) ?? dFallback ?? fallbackTreeMesh;
                    Mesh dm1 = dSlot.PickRenderMesh(1) ?? dm0;
                    Mesh dm2 = dSlot.PickRenderMesh(2) ?? dm1;
                    Mesh dmSh = dSlot.PickShadowMesh();

                    if (dMat == null || dm0 == null)
                    {
                        for (int l = 0; l < 4; l++) _diverseTreeBuckets[d, l].ActiveCount = 0;
                        continue;
                    }

                    int dSpeciesTotal = 0;
                    for (int ti = 0; ti < _activeTiles.Count; ti++) dSpeciesTotal += _activeTiles[ti].Counts[slotIdx];
                    diverseTotal += dSpeciesTotal;
                    if (dSpeciesTotal <= 0)
                    {
                        for (int l = 0; l < 4; l++) _diverseTreeBuckets[d, l].ActiveCount = 0;
                        continue;
                    }

                    bool dHasShProxy = dmSh != null && dmSh != dm0;
                    ShadowCastingMode dCast = dHasShProxy ? ShadowCastingMode.Off : ShadowCastingMode.On;
                    _diverseTreeBuckets[d, 0].EnsureReady(dSpeciesTotal, 2048, dMat);
                    _diverseTreeBuckets[d, 1].EnsureReady(dSpeciesTotal, 2048, dMat);
                    _diverseTreeBuckets[d, 2].EnsureReady(dSpeciesTotal, 2048, dMat);
                    if (dHasShProxy) _diverseTreeBuckets[d, 3].EnsureReady(dSpeciesTotal, 2048, dMat);

                    int dc0 = 0, dc1 = 0, dc2 = 0, dcSh = 0;
                    for (int ti = 0; ti < _activeTiles.Count; ti++)
                    {
                        CachedEcoTile tile = _activeTiles[ti];
                        int len = tile.Counts[slotIdx];
                        if (len <= 0) continue;
                        TerrainPropInstance[] src = tile.GetSlotArray(slotIdx);
                        for (int k = 0; k < len; k++)
                        {
                            TerrainPropInstance inst = src[k];
                            float dx = inst.PositionWS.x - lodCamPos.x;
                            float dy = inst.PositionWS.y - lodCamPos.y;
                            float dz = inst.PositionWS.z - lodCamPos.z;
                            float dSq = dx * dx + dy * dy + dz * dz;
                            if (dSq <= lod0Sq) { if (dc0 < _diverseTreeBuckets[d, 0].Capacity) _diverseTreeBuckets[d, 0].Staging[dc0++] = inst; }
                            else if (dSq <= lod1Sq) { if (dc1 < _diverseTreeBuckets[d, 1].Capacity) _diverseTreeBuckets[d, 1].Staging[dc1++] = inst; }
                            else { if (dc2 < _diverseTreeBuckets[d, 2].Capacity) _diverseTreeBuckets[d, 2].Staging[dc2++] = inst; }
                            if (dHasShProxy && dSq <= shSq && dcSh < _diverseTreeBuckets[d, 3].Capacity) _diverseTreeBuckets[d, 3].Staging[dcSh++] = inst;
                        }
                    }
                    ProjectStagingIfSphere(_diverseTreeBuckets[d, 0].Staging, dc0);
                    ProjectStagingIfSphere(_diverseTreeBuckets[d, 1].Staging, dc1);
                    ProjectStagingIfSphere(_diverseTreeBuckets[d, 2].Staging, dc2);
                    _diverseTreeBuckets[d, 0].Upload(dc0, dm0, ComputeTightBounds(_diverseTreeBuckets[d, 0].Staging, dc0, viewOriginOffset, drawBounds, 12f), dCast, true);
                    _diverseTreeBuckets[d, 1].Upload(dc1, dm1, ComputeTightBounds(_diverseTreeBuckets[d, 1].Staging, dc1, viewOriginOffset, drawBounds, 12f), dCast, true);
                    _diverseTreeBuckets[d, 2].Upload(dc2, dm2, ComputeTightBounds(_diverseTreeBuckets[d, 2].Staging, dc2, viewOriginOffset, drawBounds, 12f), ShadowCastingMode.Off, true);
                    if (dHasShProxy)
                    {
                        ProjectStagingIfSphere(_diverseTreeBuckets[d, 3].Staging, dcSh);
                        _diverseTreeBuckets[d, 3].Upload(dcSh, dmSh, ComputeTightBounds(_diverseTreeBuckets[d, 3].Staging, dcSh, viewOriginOffset, drawBounds, 12f), ShadowCastingMode.ShadowsOnly, false);
                    }
                    else _diverseTreeBuckets[d, 3].ActiveCount = 0;
                }
                LastDiverseTreeCount = diverseTotal;
            }

            Material rockMat = ResolveRockPropMaterial();
            if (hideMinorProps)
            {
                for (int i = 0; i < 2; i++) _shrubBuckets[i].ActiveCount = 0;
                _vineBucket.ActiveCount = 0;
                for (int i = 0; i < 3; i++) _deadwoodBuckets[i].ActiveCount = 0;
                for (int i = 0; i < 4; i++) _cutbankBuckets[i].ActiveCount = 0;
                for (int i = 0; i < 4; i++) _rockClusterBuckets[i].ActiveCount = 0;
                for (int i = 0; i < 4; i++) _storyBuckets[i].ActiveCount = 0;
                LastShrubCount = 0;
                LastVineCount = 0;
                LastDeadwoodCount = 0;
                LastCutbankCount = 0;
                LastScreeCount = 0;
                LastCobbleCount = 0;
                LastStoryPropCount = 0;
            }
            else
            {
                // 1.6. 多态灌木与悬垂藤蔓（槽位 19..21；关闭小灌木阴影降耗）
                int shrubTotal = 0;
                shrubTotal += UploadSimpleBucket(_shrubBuckets[0], _ecoPack?.ShrubLush, sharedTreeMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 19, 1024);
                shrubTotal += UploadSimpleBucket(_shrubBuckets[1], _ecoPack?.ShrubDry, sharedTreeMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 20, 1024);
                LastShrubCount = shrubTotal;
                LastVineCount = UploadSimpleBucket(_vineBucket, _ecoPack?.VineHanging, sharedTreeMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 21, 1024);

                // 2. 老林倒木 / 枯立木 / 残桩（关闭阴影投射降耗）
                Material deadMat = (_ecoPack != null && _ecoPack.DeadwoodMaterial != null)
                    ? _ecoPack.DeadwoodMaterial
                    : ResolveTreeMaterial();
                int deadTotal = 0;
                deadTotal += UploadSimpleBucket(_deadwoodBuckets[0], _ecoPack?.DeadSnagMesh, deadMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 4, 512);
                deadTotal += UploadSimpleBucket(_deadwoodBuckets[1], _ecoPack?.FallenNurseLogMesh, deadMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 5, 512);
                deadTotal += UploadSimpleBucket(_deadwoodBuckets[2], _ecoPack?.StumpMesh, deadMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 6, 512);
                LastDeadwoodCount = deadTotal;

                // 3. 4 件内凹悬挑裸根断层 3D 模块（关闭阴影投射降耗）
                Material cutbankMat = _ecoPack != null ? _ecoPack.CutbankMaterial : null;
                int cbTotal = 0;
                cbTotal += UploadSimpleBucket(_cutbankBuckets[0], _ecoPack?.CutbankStraight6mMesh, cutbankMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 7, 1024);
                cbTotal += UploadSimpleBucket(_cutbankBuckets[1], _ecoPack?.CutbankCurveOut6mMesh, cutbankMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 8, 1024);
                cbTotal += UploadSimpleBucket(_cutbankBuckets[2], _ecoPack?.CutbankEnd3mMesh, cutbankMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 9, 1024);
                cbTotal += UploadSimpleBucket(_cutbankBuckets[3], _ecoPack?.CutbankSlumpFanMesh, cutbankMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 10, 1024);
                LastCutbankCount = cbTotal;

                // 4. 4 件重力碎石与分级鹅卵石簇（严格关闭 CastShadow 保 120+ FPS）
                int screeTotal = 0;
                screeTotal += UploadSimpleBucket(_rockClusterBuckets[0], _ecoPack?.ScreeClusterAMesh, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 11, 2048);
                screeTotal += UploadSimpleBucket(_rockClusterBuckets[1], _ecoPack?.ScreeClusterBMesh, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 12, 2048);
                LastScreeCount = screeTotal;

                int cobbleTotal = 0;
                cobbleTotal += UploadSimpleBucket(_rockClusterBuckets[2], _ecoPack?.CobbleClusterCoarseMesh, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 13, 2048);
                cobbleTotal += UploadSimpleBucket(_rockClusterBuckets[3], _ecoPack?.CobbleClusterFineMesh, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 14, 2048);
                LastCobbleCount = cobbleTotal;

                // 6. ECO-R19 路弯/桥头/坡缘故事引导点缀（槽位 25..28；关闭阴影投射降耗）
                Material storyMat = (_ecoPack != null && _ecoPack.SharedStoryPropMaterial != null)
                    ? _ecoPack.SharedStoryPropMaterial
                    : (_artPack != null ? _artPack.PropIndirectMaterial : rockMat);
                int storyTotal = 0;
                storyTotal += UploadSimpleBucket(_storyBuckets[0], _ecoPack?.StoryWoodFenceMesh, storyMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 25, 256);
                storyTotal += UploadSimpleBucket(_storyBuckets[1], _ecoPack?.StoryStoneWallMesh, storyMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 26, 256);
                storyTotal += UploadSimpleBucket(_storyBuckets[2], _ecoPack?.StorySignpostMesh, storyMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 27, 256);
                storyTotal += UploadSimpleBucket(_storyBuckets[3], _ecoPack?.StoryBridgeBollardMesh, storyMat, viewOriginOffset, drawBounds, ShadowCastingMode.Off, true, 28, 256);
                LastStoryPropCount = storyTotal;
            }

            // 5. 场景内多态复合山体岩群套件（3 旧槽 22..24 + 5 新增槽 39..43）与 10 专属生态结构套件（槽位 29..38）
            if (hideMajorProps)
            {
                for (int i = 0; i < 8; i++) _cragBuckets[i].ActiveCount = 0;
                for (int i = 0; i < 10; i++) _biomeKitBuckets[i].ActiveCount = 0;
                LastCragCount = 0;
            }
            else
            {
                Mesh cragFallback = _ecoPack?.CragRidgeSpur ?? _ecoPack?.CragPeakA;
                int cragTotal = 0;
                cragTotal += UploadSimpleBucket(_cragBuckets[0], _ecoPack?.CragPeakA ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 22, 256);
                cragTotal += UploadSimpleBucket(_cragBuckets[1], _ecoPack?.CragPeakB ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 23, 256);
                cragTotal += UploadSimpleBucket(_cragBuckets[2], _ecoPack?.CragRidgeSpur ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 24, 384);
                cragTotal += UploadSimpleBucket(_cragBuckets[3], _ecoPack?.CragSteppedTerrace ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 39, 384);
                cragTotal += UploadSimpleBucket(_cragBuckets[4], _ecoPack?.CragTiltedSlab ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 40, 384);
                cragTotal += UploadSimpleBucket(_cragBuckets[5], _ecoPack?.CragTwinSpire ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 41, 384);
                cragTotal += UploadSimpleBucket(_cragBuckets[6], _ecoPack?.CragErodedPillar ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 42, 384);
                cragTotal += UploadSimpleBucket(_cragBuckets[7], _ecoPack?.CragFracturedButtress ?? cragFallback, rockMat, viewOriginOffset, drawBounds, ShadowCastingMode.On, true, 43, 384);
                LastCragCount = cragTotal;

                // 7. 10 专属生态结构套件（槽位 29..38，走 RenderMeshIndirect + PlanetPropIndirectV6，0 MPB，缺省回退既有岩/高架桥）
                EnsureBiomeKitMeshesLoaded();
                for (int bi = 0; bi < 10; bi++)
                {
                    ShadowCastingMode shMode = (bi == 1 || bi == 3) ? ShadowCastingMode.Off : ShadowCastingMode.On;
                    int hardCap = (bi == 4 || bi == 7) ? 128 : 1024;
                    UploadSimpleBucket(_biomeKitBuckets[bi], _biomeKitMeshes[bi], rockMat, viewOriginOffset, drawBounds, shMode, true, 29 + bi, hardCap);
                }
            }
        }

        private static Bounds ComputeTightBounds(TerrainPropInstance[] src, int count, Vector3 viewOriginOffset, Bounds fallback, float pad)
        {
            if (src == null || count <= 0) return fallback;
            float minX = float.MaxValue, minY = float.MaxValue, minZ = float.MaxValue;
            float maxX = float.MinValue, maxY = float.MinValue, maxZ = float.MinValue;
            for (int i = 0; i < count; i++)
            {
                var p = src[i].PositionWS;
                if (p.x < minX) minX = p.x;
                if (p.y < minY) minY = p.y;
                if (p.z < minZ) minZ = p.z;
                if (p.x > maxX) maxX = p.x;
                if (p.y > maxY) maxY = p.y;
                if (p.z > maxZ) maxZ = p.z;
            }
            var b = new Bounds();
            b.SetMinMax(
                new Vector3(minX + viewOriginOffset.x - pad, minY + viewOriginOffset.y - pad, minZ + viewOriginOffset.z - pad),
                new Vector3(maxX + viewOriginOffset.x + pad, maxY + viewOriginOffset.y + pad * 2f, maxZ + viewOriginOffset.z + pad));
            return b;
        }

        private void EnsureBiomeKitMeshesLoaded()
        {
            if (_biomeKitMeshesLoaded) return;
            _biomeKitMeshesLoaded = true;
            Mesh fallbackRock = _ecoPack != null ? _ecoPack.CragPeakA : null;
#if UNITY_EDITOR
            const string BiomeRoot = "Assets/GameRes/Raw/Terrain/Planets/earth/Biomes/";
            string[] paths =
            {
                BiomeRoot + "env_earth_basalt_hex_cluster.fbx",
                BiomeRoot + "env_earth_quartz_crystal_cluster.fbx",
                BiomeRoot + "env_earth_ice_cliff_wall.fbx",
                BiomeRoot + "env_earth_icicle_cascade.fbx",
                BiomeRoot + "env_earth_tilted_comm_tower.fbx",
                "Assets/GameRes/Raw/Terrain/Planets/earth/Ruins/env_earth_urban_viaduct_span.fbx",
                BiomeRoot + "env_earth_desert_megapipe_span.fbx",
                BiomeRoot + "env_earth_desert_silo_base.fbx",
                BiomeRoot + "env_earth_shale_outcrop.fbx",
                BiomeRoot + "env_earth_sulfur_vent_cone.fbx",
            };
            for (int i = 0; i < 10; i++)
            {
                Mesh loaded = UnityEditor.AssetDatabase.LoadAssetAtPath<Mesh>(paths[i]);
                if (loaded == null)
                {
                    var all = UnityEditor.AssetDatabase.LoadAllAssetsAtPath(paths[i]);
                    if (all != null)
                    {
                        for (int k = 0; k < all.Length; k++)
                        {
                            if (all[k] is Mesh m) { loaded = m; break; }
                        }
                    }
                }
                _biomeKitMeshes[i] = loaded != null ? loaded : fallbackRock;
            }
#else
            for (int i = 0; i < 10; i++) _biomeKitMeshes[i] = fallbackRock;
#endif
        }

        private int UploadSimpleBucket(
            IndirectBucket bucket,
            Mesh mesh,
            Material mat,
            Vector3 viewOriginOffset,
            Bounds drawBounds,
            ShadowCastingMode shadowMode,
            bool receiveShadows,
            int slotIdx,
            int hardCap)
        {
            if (mesh == null || mat == null)
            {
                bucket.ActiveCount = 0;
                return 0;
            }

            int total = 0;
            for (int ti = 0; ti < _activeTiles.Count; ti++) total += _activeTiles[ti].Counts[slotIdx];
            if (total <= 0)
            {
                bucket.ActiveCount = 0;
                return 0;
            }

            bucket.EnsureReady(total, hardCap, mat);
            int cursor = 0;
            int cap = bucket.Capacity;
            for (int ti = 0; ti < _activeTiles.Count && cursor < cap; ti++)
            {
                CachedEcoTile tile = _activeTiles[ti];
                int len = tile.Counts[slotIdx];
                if (len <= 0) continue;
                TerrainPropInstance[] src = tile.GetSlotArray(slotIdx);
                int toCopy = Mathf.Min(len, cap - cursor);
                Array.Copy(src, 0, bucket.Staging, cursor, toCopy);
                cursor += toCopy;
            }
            ProjectStagingIfSphere(bucket.Staging, cursor);
            bucket.Upload(cursor, mesh, ComputeTightBounds(bucket.Staging, cursor, viewOriginOffset, drawBounds, 10f), shadowMode, receiveShadows);
            return cursor;
        }

        private void ProjectStagingIfSphere(TerrainPropInstance[] staging, int count)
        {
            if (!_sphereProjectionEnabled || staging == null || count <= 0) return;
            var offF = new Unity.Mathematics.float3(_originOffset.x, _originOffset.y, _originOffset.z);
            for (int k = 0; k < count; k++)
            {
                staging[k] = PlanetSphereMath.ProjectPropInstanceToSphere(in staging[k], _sphereCoreX, _sphereCoreZ, _sphereRadiusM, offF);
            }
        }

        private static Vector3 ToVector3(Unity.Mathematics.float3 v) => new Vector3(v.x, v.y, v.z);

        private Material ResolveTreeMaterial()
        {
            if (_ecoPack != null && _ecoPack.SharedTreeMaterial != null) return _ecoPack.SharedTreeMaterial;
            if (_artPack != null && _artPack.FoliageAlphaMaterial != null) return _artPack.FoliageAlphaMaterial;
            return _artPack != null ? _artPack.FoliageIndirectMaterial : null;
        }

        private Mesh ResolveFallbackTreeMesh()
        {
            if (_artPack != null && _artPack.ScatterArchetypeMeshes != null && _artPack.ScatterArchetypeMeshes.Length > 7)
            {
                return _artPack.ScatterArchetypeMeshes[7];
            }
            return null;
        }

        private Material ResolveRockPropMaterial()
        {
            if (_ecoPack != null && _ecoPack.SharedRockPropMaterial != null) return _ecoPack.SharedRockPropMaterial;
            if (_artPack != null && _artPack.CliffTrimMaterial != null) return _artPack.CliffTrimMaterial;
            return _artPack != null ? _artPack.PropIndirectMaterial : null;
        }

        private void EvictLruIfNeeded()
        {
            if (_cache.Count <= MaxCachedTiles) return;
            _evictKeys.Clear();
            int cutoff = _frameTick - 4;
            foreach (var kv in _cache)
            {
                if (kv.Value.LastUsedFrame < cutoff) _evictKeys.Add(kv.Key);
            }
            for (int i = 0; i < _evictKeys.Count && _cache.Count > MaxCachedTiles; i++)
            {
                if (_cache.TryGetValue(_evictKeys[i], out CachedEcoTile tile))
                {
                    _cache.Remove(_evictKeys[i]);
                    _tilePool.Push(tile);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cache.Clear();
            _tilePool.Clear();
            _aotScratch.Dispose();

            for (int s = 0; s < 4; s++)
            {
                for (int l = 0; l < 4; l++)
                {
                    _treeBuckets[s, l]?.Dispose();
                    _diverseTreeBuckets[s, l]?.Dispose();
                }
            }
            for (int i = 0; i < 2; i++) _shrubBuckets[i]?.Dispose();
            _vineBucket?.Dispose();
            for (int i = 0; i < 3; i++) _deadwoodBuckets[i]?.Dispose();
            for (int i = 0; i < 4; i++) _cutbankBuckets[i]?.Dispose();
            for (int i = 0; i < 4; i++) _rockClusterBuckets[i]?.Dispose();
            for (int i = 0; i < 8; i++) _cragBuckets[i]?.Dispose();
            for (int i = 0; i < 4; i++) _storyBuckets[i]?.Dispose();
            for (int i = 0; i < 10; i++) _biomeKitBuckets[i]?.Dispose();
            _treeImpostorBucket?.Dispose();
            if (_treeImpostorMesh != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_treeImpostorMesh);
                else UnityEngine.Object.DestroyImmediate(_treeImpostorMesh);
                _treeImpostorMesh = null;
            }
        }
    }
}
