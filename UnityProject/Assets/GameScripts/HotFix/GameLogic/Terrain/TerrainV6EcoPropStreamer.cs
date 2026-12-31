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
        private const float TreeShadowMaxDistM = 135.0f;

        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";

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
        private readonly Mesh[] _biomeKitMeshes = new Mesh[10];
        private bool _biomeKitMeshesLoaded;

        private readonly Dictionary<long, CachedEcoTile> _cache = new Dictionary<long, CachedEcoTile>(MaxCachedTiles);
        private readonly Stack<CachedEcoTile> _tilePool = new Stack<CachedEcoTile>(MaxCachedTiles);
        private readonly List<CachedEcoTile> _activeTiles = new List<CachedEcoTile>(96);
        private readonly List<long> _evictKeys = new List<long>(32);

        private int _frameTick;
        private int _lastEcoVersion = -1;
        private uint _lastSeed;
        private Vector3 _lastLodCamPos;
        private int _lastFocusTx = int.MinValue;
        private int _lastFocusTz = int.MinValue;
        private int _lastViewRadius = -1;
        private bool _forceReupload = true;
        private bool _disposed;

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
        }

        public void InvalidateAllTiles()
        {
            foreach (var kv in _cache) _tilePool.Push(kv.Value);
            _cache.Clear();
            _forceReupload = true;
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

            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            int radius = Mathf.Clamp(viewRadiusChunks, 2, 6);
            int fTx = Mathf.FloorToInt(focusWorldPos.x / TileSizeM);
            int fTz = Mathf.FloorToInt(focusWorldPos.z / TileSizeM);
            Vector3 lodRefPos = cam != null ? (cam.transform.position - viewOriginOffset) : (focusWorldPos + new Vector3(0f, 35f, 0f));

            _activeTiles.Clear();

            int rebuilt = 0;
            int maxRebuild = buildAllImmediate ? 144 : MaxRebuildsPerFrame;
            for (int tz = fTz - radius; tz <= fTz + radius; tz++)
            {
                for (int tx = fTx - radius; tx <= fTx + radius; tx++)
                {
                    long key = TerrainV6Math.PackChunkKey(tx, tz);
                    if (!_cache.TryGetValue(key, out CachedEcoTile tile))
                    {
                        if (rebuilt >= maxRebuild) continue;
                        tile = _tilePool.Count > 0 ? _tilePool.Pop() : new CachedEcoTile();
                        tile.Key = key;
                        tile.TileX = tx;
                        tile.TileZ = tz;
                        BuildTileBurst(plan, in eco, tile);
                        _cache[key] = tile;
                        rebuilt++;
                    }
                    tile.LastUsedFrame = _frameTick;
                    _activeTiles.Add(tile);
                }
            }

            EvictLruIfNeeded();

            bool windowChanged = fTx != _lastFocusTx || fTz != _lastFocusTz || radius != _lastViewRadius;
            bool lodCamMoved = (lodRefPos - _lastLodCamPos).sqrMagnitude > 36.0f; // 每移动 >6m 重算一次树 LOD0/1/2
            if (_forceReupload || rebuilt > 0 || windowChanged || lodCamMoved)
            {
                _forceReupload = false;
                _lastFocusTx = fTx;
                _lastFocusTz = fTz;
                _lastViewRadius = radius;
                _lastLodCamPos = lodRefPos;
                UploadAllBuckets(lodRefPos, focusWorldPos + viewOriginOffset, (radius + 2) * TileSizeM);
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

        private void UploadAllBuckets(Vector3 lodCamPos, Vector3 worldCenter, float boundsRadius)
        {
            Bounds drawBounds = new Bounds(worldCenter, new Vector3(boundsRadius * 2f, 110f, boundsRadius * 2f));
            float lod0Sq = TreeLod0DistM * TreeLod0DistM;
            float lod1Sq = TreeLod1DistM * TreeLod1DistM;
            float shSq = TreeShadowMaxDistM * TreeShadowMaxDistM;

            // 1. 4 树种多级 LOD0/1/2 + 专用 ShadowProxy
            Material sharedTreeMat = ResolveTreeMaterial();
            Mesh fallbackTreeMesh = ResolveFallbackTreeMesh();
            int totalTrees = 0;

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
                        float dz = inst.PositionWS.z - lodCamPos.z;
                        float dSq = dx * dx + dz * dz;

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

                _treeBuckets[s, 0].Upload(c0, mLod0, drawBounds, renderCast, true);
                _treeBuckets[s, 1].Upload(c1, mLod1, drawBounds, renderCast, true);
                _treeBuckets[s, 2].Upload(c2, mLod2, drawBounds, ShadowCastingMode.Off, true);
                if (hasDedicatedShadowProxy)
                {
                    _treeBuckets[s, 3].Upload(cSh, mShadow, drawBounds, ShadowCastingMode.ShadowsOnly, false);
                }
                else
                {
                    _treeBuckets[s, 3].ActiveCount = 0;
                }
            }
            LastTreeCount = totalTrees;

            // 1.5. 4 种多样树形（宽冠伞树 / 高挑细干 / 花树 / 半枯枝老树，槽位 15..18，缺省自动回退基础 4 树种）
            int diverseTotal = 0;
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
                        float dz = inst.PositionWS.z - lodCamPos.z;
                        float dSq = dx * dx + dz * dz;
                        if (dSq <= lod0Sq) { if (dc0 < _diverseTreeBuckets[d, 0].Capacity) _diverseTreeBuckets[d, 0].Staging[dc0++] = inst; }
                        else if (dSq <= lod1Sq) { if (dc1 < _diverseTreeBuckets[d, 1].Capacity) _diverseTreeBuckets[d, 1].Staging[dc1++] = inst; }
                        else { if (dc2 < _diverseTreeBuckets[d, 2].Capacity) _diverseTreeBuckets[d, 2].Staging[dc2++] = inst; }
                        if (dHasShProxy && dSq <= shSq && dcSh < _diverseTreeBuckets[d, 3].Capacity) _diverseTreeBuckets[d, 3].Staging[dcSh++] = inst;
                    }
                }
                _diverseTreeBuckets[d, 0].Upload(dc0, dm0, drawBounds, dCast, true);
                _diverseTreeBuckets[d, 1].Upload(dc1, dm1, drawBounds, dCast, true);
                _diverseTreeBuckets[d, 2].Upload(dc2, dm2, drawBounds, ShadowCastingMode.Off, true);
                if (dHasShProxy) _diverseTreeBuckets[d, 3].Upload(dcSh, dmSh, drawBounds, ShadowCastingMode.ShadowsOnly, false);
                else _diverseTreeBuckets[d, 3].ActiveCount = 0;
            }
            LastDiverseTreeCount = diverseTotal;

            // 1.6. 多态灌木与悬垂藤蔓（槽位 19..21）
            int shrubTotal = 0;
            shrubTotal += UploadSimpleBucket(_shrubBuckets[0], _ecoPack?.ShrubLush, sharedTreeMat, drawBounds, ShadowCastingMode.On, true, 19, 1024);
            shrubTotal += UploadSimpleBucket(_shrubBuckets[1], _ecoPack?.ShrubDry, sharedTreeMat, drawBounds, ShadowCastingMode.Off, true, 20, 1024);
            LastShrubCount = shrubTotal;
            LastVineCount = UploadSimpleBucket(_vineBucket, _ecoPack?.VineHanging, sharedTreeMat, drawBounds, ShadowCastingMode.Off, true, 21, 1024);

            // 2. 老林倒木 / 枯立木 / 残桩（复用 env_earth_foliage_atlas Q2 树皮条，未单独配材质时安全回退 SharedTreeMaterial）
            Material deadMat = (_ecoPack != null && _ecoPack.DeadwoodMaterial != null)
                ? _ecoPack.DeadwoodMaterial
                : ResolveTreeMaterial();
            int deadTotal = 0;
            deadTotal += UploadSimpleBucket(_deadwoodBuckets[0], _ecoPack?.DeadSnagMesh, deadMat, drawBounds, ShadowCastingMode.On, true, 4, 512);
            deadTotal += UploadSimpleBucket(_deadwoodBuckets[1], _ecoPack?.FallenNurseLogMesh, deadMat, drawBounds, ShadowCastingMode.On, true, 5, 512);
            deadTotal += UploadSimpleBucket(_deadwoodBuckets[2], _ecoPack?.StumpMesh, deadMat, drawBounds, ShadowCastingMode.Off, true, 6, 512);
            LastDeadwoodCount = deadTotal;

            // 3. 4 件内凹悬挑裸根断层 3D 模块（仅在 EcoPack 挂载真实内凹模块时投放，绝不回退旧绿海绵！）
            Material cutbankMat = _ecoPack != null ? _ecoPack.CutbankMaterial : null;
            int cbTotal = 0;
            cbTotal += UploadSimpleBucket(_cutbankBuckets[0], _ecoPack?.CutbankStraight6mMesh, cutbankMat, drawBounds, ShadowCastingMode.On, true, 7, 1024);
            cbTotal += UploadSimpleBucket(_cutbankBuckets[1], _ecoPack?.CutbankCurveOut6mMesh, cutbankMat, drawBounds, ShadowCastingMode.On, true, 8, 1024);
            cbTotal += UploadSimpleBucket(_cutbankBuckets[2], _ecoPack?.CutbankEnd3mMesh, cutbankMat, drawBounds, ShadowCastingMode.On, true, 9, 1024);
            cbTotal += UploadSimpleBucket(_cutbankBuckets[3], _ecoPack?.CutbankSlumpFanMesh, cutbankMat, drawBounds, ShadowCastingMode.On, true, 10, 1024);
            LastCutbankCount = cbTotal;

            // 4. 4 件重力碎石与分级鹅卵石簇（严格关闭 CastShadow 保 120+ FPS）
            Material rockMat = ResolveRockPropMaterial();
            int screeTotal = 0;
            screeTotal += UploadSimpleBucket(_rockClusterBuckets[0], _ecoPack?.ScreeClusterAMesh, rockMat, drawBounds, ShadowCastingMode.Off, true, 11, 2048);
            screeTotal += UploadSimpleBucket(_rockClusterBuckets[1], _ecoPack?.ScreeClusterBMesh, rockMat, drawBounds, ShadowCastingMode.Off, true, 12, 2048);
            LastScreeCount = screeTotal;

            int cobbleTotal = 0;
            cobbleTotal += UploadSimpleBucket(_rockClusterBuckets[2], _ecoPack?.CobbleClusterCoarseMesh, rockMat, drawBounds, ShadowCastingMode.Off, true, 13, 2048);
            cobbleTotal += UploadSimpleBucket(_rockClusterBuckets[3], _ecoPack?.CobbleClusterFineMesh, rockMat, drawBounds, ShadowCastingMode.Off, true, 14, 2048);
            LastCobbleCount = cobbleTotal;

            // 5. 场景内多态复合山体岩群套件（3 旧槽 22..24 + 5 新增槽 39..43，缺省安全降级到 RidgeSpur/PeakA，开启真实阴影投射）
            Mesh cragFallback = _ecoPack?.CragRidgeSpur ?? _ecoPack?.CragPeakA;
            int cragTotal = 0;
            cragTotal += UploadSimpleBucket(_cragBuckets[0], _ecoPack?.CragPeakA ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 22, 256);
            cragTotal += UploadSimpleBucket(_cragBuckets[1], _ecoPack?.CragPeakB ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 23, 256);
            cragTotal += UploadSimpleBucket(_cragBuckets[2], _ecoPack?.CragRidgeSpur ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 24, 384);
            cragTotal += UploadSimpleBucket(_cragBuckets[3], _ecoPack?.CragSteppedTerrace ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 39, 384);
            cragTotal += UploadSimpleBucket(_cragBuckets[4], _ecoPack?.CragTiltedSlab ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 40, 384);
            cragTotal += UploadSimpleBucket(_cragBuckets[5], _ecoPack?.CragTwinSpire ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 41, 384);
            cragTotal += UploadSimpleBucket(_cragBuckets[6], _ecoPack?.CragErodedPillar ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 42, 384);
            cragTotal += UploadSimpleBucket(_cragBuckets[7], _ecoPack?.CragFracturedButtress ?? cragFallback, rockMat, drawBounds, ShadowCastingMode.On, true, 43, 384);
            LastCragCount = cragTotal;

            // 6. ECO-R19 路弯/桥头/坡缘故事引导点缀（槽位 25..28）
            Material storyMat = (_ecoPack != null && _ecoPack.SharedStoryPropMaterial != null)
                ? _ecoPack.SharedStoryPropMaterial
                : (_artPack != null ? _artPack.PropIndirectMaterial : rockMat);
            int storyTotal = 0;
            storyTotal += UploadSimpleBucket(_storyBuckets[0], _ecoPack?.StoryWoodFenceMesh, storyMat, drawBounds, ShadowCastingMode.On, true, 25, 256);
            storyTotal += UploadSimpleBucket(_storyBuckets[1], _ecoPack?.StoryStoneWallMesh, storyMat, drawBounds, ShadowCastingMode.On, true, 26, 256);
            storyTotal += UploadSimpleBucket(_storyBuckets[2], _ecoPack?.StorySignpostMesh, storyMat, drawBounds, ShadowCastingMode.On, true, 27, 256);
            storyTotal += UploadSimpleBucket(_storyBuckets[3], _ecoPack?.StoryBridgeBollardMesh, storyMat, drawBounds, ShadowCastingMode.On, true, 28, 256);
            LastStoryPropCount = storyTotal;

            // 7. 10 专属生态结构套件（槽位 29..38，走 RenderMeshIndirect + PlanetPropIndirectV6，0 MPB，缺省回退既有岩/高架桥）
            EnsureBiomeKitMeshesLoaded();
            for (int bi = 0; bi < 10; bi++)
            {
                ShadowCastingMode shMode = (bi == 1 || bi == 3) ? ShadowCastingMode.Off : ShadowCastingMode.On; // 石英/冰棱关阴影防噪点，大结构开真实长阴影
                int hardCap = (bi == 4 || bi == 7) ? 128 : 1024;
                UploadSimpleBucket(_biomeKitBuckets[bi], _biomeKitMeshes[bi], rockMat, drawBounds, shMode, true, 29 + bi, hardCap);
            }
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
            bucket.Upload(cursor, mesh, drawBounds, shadowMode, receiveShadows);
            return cursor;
        }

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
        }
    }
}
