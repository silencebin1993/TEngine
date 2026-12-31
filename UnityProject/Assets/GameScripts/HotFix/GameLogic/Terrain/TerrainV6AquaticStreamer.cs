// TerrainV6AquaticStreamer — Zero-GC, zero-MPB camera-frustum 3-layer aquatic flora streamer.
// Renders 5 indirect GPU buckets on top of the existing 32-byte TerrainPropInstance format:
//   0 = SubmergedWeed  (RenderQueue=2010 Geometry+10, BEFORE water Transparent-5 -> auto URP OpaqueTexture refraction + caustics!)
//   1 = FloatingLilyPad (RenderQueue=2998 Transparent-2, AFTER water -> sits on water surface with gentle bob)
//   2 = TallReed       (RenderQueue=2450 AlphaTest, emergent dense reed plumes standing in shallow water & moist shore)
//   3 = Cattail        (RenderQueue=2450 AlphaTest, emergent dark-brown spikes in calm inner bends & oxbows)
//   4 = RiparianSedge  (RenderQueue=2450 AlphaTest, 3x-5x denser moist-bank sedge belt; cutbank toes left open)
// Safely discovers @flora-assets optional slots on PlanetEcoPackV6 via cached reflection
// (AquaticSubmergedWeed, WaterLilyPad, AquaticTallReed, AquaticCattail, RiparianSedgeMesh)
// and synthesizes lightweight procedural fallback meshes with matching VC contracts if any slot is null.

using System;
using System.Collections.Generic;
using System.Reflection;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    public sealed class TerrainV6AquaticStreamer : IDisposable
    {
        public const string AquaticShaderName = "BinGames/Terrain/PlanetAquaticV6";
        private const int BucketCount = TerrainV6AquaticConst.CountSlots; // 5
        private const int MaxCachedTiles = 128;
        private const int MaxRebuildsPerFrame = 6;
        private const float TileSizeM = TerrainV6AquaticConst.TileSizeM;
        private const float MaxStreamRadiusM = 112.0f;

        private static readonly int PropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private static readonly int PropAquaticMode = Shader.PropertyToID("_AquaticMode");
        private static readonly int PropUseBaseMap = Shader.PropertyToID("_UseBaseMap");
        private static readonly int PropBaseMap = Shader.PropertyToID("_BaseMap");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";

        private static readonly int[] BucketHardCaps = { 8192, 4096, 8192, 4096, 8192 };

        private sealed class IndirectAquaticBucket : IDisposable
        {
            public Mesh Mesh;
            public Material OwnedMaterial;
            public GraphicsBuffer InstanceBuffer;
            public GraphicsBuffer IndirectArgsBuffer;
            public TerrainPropInstance[] Staging;
            public readonly uint[] IndirectArgs = new uint[5];
            public int Capacity;
            public int ActiveCount;
            public Bounds WorldBounds;

            public void EnsureReady(int required, int hardCap, Shader shader, float aquaticMode, int renderQueue, Texture baseTex, bool useBaseMap)
            {
                int target = Mathf.Clamp(Mathf.Max(128, Mathf.NextPowerOfTwo(Mathf.Max(1, required))), 128, hardCap);
                if (InstanceBuffer == null || Capacity < target)
                {
                    InstanceBuffer?.Release();
                    InstanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, target, 32);
                    Staging = new TerrainPropInstance[target];
                    Capacity = target;
                    if (OwnedMaterial != null) OwnedMaterial.SetBuffer(PropInstances, InstanceBuffer);
                }
                if (IndirectArgsBuffer == null)
                {
                    IndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
                }
                if (OwnedMaterial == null && shader != null)
                {
                    OwnedMaterial = new Material(shader)
                    {
                        name = $"PlanetAquaticV6_BucketMode{aquaticMode:0}",
                        enableInstancing = false,
                        renderQueue = renderQueue,
                    };
                    OwnedMaterial.EnableKeyword(IndirectKeyword);
                    OwnedMaterial.SetFloat(PropAquaticMode, aquaticMode);
                    OwnedMaterial.SetFloat(PropUseBaseMap, (useBaseMap && baseTex != null) ? 1.0f : 0.0f);
                    if (baseTex != null) OwnedMaterial.SetTexture(PropBaseMap, baseTex);
                    OwnedMaterial.SetBuffer(PropInstances, InstanceBuffer);
                }
                else if (OwnedMaterial != null)
                {
                    OwnedMaterial.renderQueue = renderQueue;
                    OwnedMaterial.SetFloat(PropUseBaseMap, (useBaseMap && baseTex != null) ? 1.0f : 0.0f);
                    if (baseTex != null) OwnedMaterial.SetTexture(PropBaseMap, baseTex);
                }
            }

            public void Upload(int count, Mesh mesh, Bounds bounds)
            {
                Mesh = mesh;
                WorldBounds = bounds;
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

            public void Submit(Camera targetCamera, int layer, ShadowCastingMode shadowMode, bool receiveShadows)
            {
                if (ActiveCount <= 0 || Mesh == null || OwnedMaterial == null || IndirectArgsBuffer == null) return;
                var rp = new RenderParams(OwnedMaterial)
                {
                    worldBounds = WorldBounds,
                    shadowCastingMode = shadowMode,
                    receiveShadows = receiveShadows,
                    matProps = null, // 严守 0 MaterialPropertyBlock
                    camera = targetCamera,
                    layer = layer,
                };
                Graphics.RenderMeshIndirect(rp, Mesh, IndirectArgsBuffer);
            }

            public void Dispose()
            {
                ActiveCount = 0;
                Mesh = null;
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

        private sealed class CachedAquaticTile
        {
            public long Key;
            public int TileX;
            public int TileZ;
            public int LastUsedFrame;
            public readonly TerrainPropInstance[][] Slots = new TerrainPropInstance[BucketCount][];
            public readonly int[] Counts = new int[BucketCount];

            public CachedAquaticTile()
            {
                Slots[0] = new TerrainPropInstance[TerrainV6AquaticConst.CapSubmergedPerTile];
                Slots[1] = new TerrainPropInstance[TerrainV6AquaticConst.CapFloatingPerTile];
                Slots[2] = new TerrainPropInstance[TerrainV6AquaticConst.CapTallReedPerTile];
                Slots[3] = new TerrainPropInstance[TerrainV6AquaticConst.CapCattailPerTile];
                Slots[4] = new TerrainPropInstance[TerrainV6AquaticConst.CapRiparianSedgePerTile];
            }
        }

        private readonly PlanetRuntimeContext _context;
        private readonly PlanetArtPack _artPack;
        private readonly PlanetEcoPackV6 _ecoPack;
        private readonly Vector3 _originOffset;
        private readonly TerrainV6AquaticScratch _aotScratch = new TerrainV6AquaticScratch();
        private readonly IndirectAquaticBucket[] _buckets = new IndirectAquaticBucket[BucketCount];
        private readonly int[] _bucketCounts = new int[BucketCount];
        private readonly Dictionary<long, CachedAquaticTile> _cache = new Dictionary<long, CachedAquaticTile>(MaxCachedTiles);
        private readonly Stack<CachedAquaticTile> _tilePool = new Stack<CachedAquaticTile>(MaxCachedTiles);
        private readonly List<CachedAquaticTile> _visibleTiles = new List<CachedAquaticTile>(96);
        private readonly List<long> _evictKeys = new List<long>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];

        private readonly Mesh[] _resolvedMeshes = new Mesh[BucketCount];
        private readonly bool[] _meshUsesAtlasTex = new bool[BucketCount];
        private readonly List<Mesh> _ownedProceduralMeshes = new List<Mesh>(BucketCount);
        private Shader _aquaticShader;
        private Texture _atlasTex;

        private int _frameTick;
        private int _lastEcoVersion = -1;
        private uint _lastSeed;
        private ulong _lastVisibleHash;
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
            _lastVisibleHash = 0UL;
        }

        public int LastSubmergedCount => _buckets[0]?.ActiveCount ?? 0;
        public int LastFloatingCount => _buckets[1]?.ActiveCount ?? 0;
        public int LastTallReedCount => _buckets[2]?.ActiveCount ?? 0;
        public int LastCattailCount => _buckets[3]?.ActiveCount ?? 0;
        public int LastSedgeCount => _buckets[4]?.ActiveCount ?? 0;
        public int LastTotalCount => LastSubmergedCount + LastFloatingCount + LastTallReedCount + LastCattailCount + LastSedgeCount;

        public TerrainV6AquaticStreamer(
            PlanetRuntimeContext context,
            PlanetArtPack artPack,
            PlanetEcoPackV6 ecoPack,
            Vector3 originOffset)
        {
            _context = context;
            _artPack = artPack;
            _ecoPack = ecoPack;
            _originOffset = originOffset;

            for (int i = 0; i < BucketCount; i++)
            {
                _buckets[i] = new IndirectAquaticBucket();
            }

            _aquaticShader = Shader.Find(AquaticShaderName);
            _atlasTex = ResolveAtlasTexture(artPack, ecoPack);
            ResolveOrBuildMeshes();
        }

        /// <summary>显式覆盖水生网格与贴图（供运行时编辑器/测试热切换）。</summary>
        public void SetMeshOverrides(Mesh submerged, Mesh lilyPad, Mesh tallReed, Mesh cattail, Mesh sedge, Texture atlasTex = null)
        {
            if (submerged != null) { _resolvedMeshes[0] = submerged; _meshUsesAtlasTex[0] = false; }
            if (lilyPad != null) { _resolvedMeshes[1] = lilyPad; _meshUsesAtlasTex[1] = false; }
            if (tallReed != null) { _resolvedMeshes[2] = tallReed; _meshUsesAtlasTex[2] = false; }
            if (cattail != null) { _resolvedMeshes[3] = cattail; _meshUsesAtlasTex[3] = false; }
            if (sedge != null) { _resolvedMeshes[4] = sedge; _meshUsesAtlasTex[4] = false; }
            if (atlasTex != null) _atlasTex = atlasTex;
            _forceReupload = true;
        }

        public void InvalidateAllTiles()
        {
            foreach (var kv in _cache) _tilePool.Push(kv.Value);
            _cache.Clear();
            _lastVisibleHash = 0UL;
            _forceReupload = true;
        }

        public void UpdateForCamera(
            Camera cam,
            Vector3 focusWorldPos,
            Vector3 viewOriginOffset,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY,
            bool buildAllImmediate = false,
            bool submitImmediate = true,
            int submitLayer = 0)
        {
            if (_disposed || cam == null || _context?.Source?.Plan == null || !_context.Source.Plan.IsCreated) return;
            if (_aquaticShader == null) _aquaticShader = Shader.Find(AquaticShaderName);
            if (_aquaticShader == null) return;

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
            if (hasZoom)
            {
                if (zoom.AquaticDisabled)
                {
                    for (int i = 0; i < BucketCount; i++) _buckets[i].ActiveCount = 0;
                    _forceReupload = true;
                    _lastVisibleHash = 0UL;
                    return;
                }
            }
            else if (cam.orthographic && cam.orthographicSize > 38f)
            {
                for (int i = 0; i < BucketCount; i++) _buckets[i].ActiveCount = 0;
                _forceReupload = true;
                _lastVisibleHash = 0UL;
                return;
            }

            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();
            float streamR = MaxStreamRadiusM;
            bool useOrthoBox = cam.orthographic;
            Bounds orthoBounds = default;
            if (useOrthoBox)
            {
                float halfH = cam.orthographicSize * 1.45f + 12f;
                float halfW = halfH * Mathf.Max(1.0f, cam.aspect) + 12f;
                orthoBounds = new Bounds(focusWorldPos + viewOriginOffset, new Vector3(halfW * 2f, 64f, halfH * 2f));
                streamR = Mathf.Min(streamR, Mathf.Max(halfW, halfH) + TileSizeM);
            }
            else
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            float scanMinX = focusWorldPos.x - streamR;
            float scanMaxX = focusWorldPos.x + streamR;
            float scanMinZ = focusWorldPos.z - streamR;
            float scanMaxZ = focusWorldPos.z + streamR;
            bool useTrapezoid = !_sphereProjectionEnabled && hasZoom && zoom.HasGroundFrustum;
            if (useTrapezoid)
            {
                scanMinX = Mathf.Max(scanMinX, zoom.QuadMinXZ.x - _originOffset.x);
                scanMaxX = Mathf.Min(scanMaxX, zoom.QuadMaxXZ.x - _originOffset.x);
                scanMinZ = Mathf.Max(scanMinZ, zoom.QuadMinXZ.y - _originOffset.z);
                scanMaxZ = Mathf.Min(scanMaxZ, zoom.QuadMaxXZ.y - _originOffset.z);
            }
            int minTx = Mathf.FloorToInt(scanMinX / TileSizeM);
            int maxTx = Mathf.FloorToInt(scanMaxX / TileSizeM);
            int minTz = Mathf.FloorToInt(scanMinZ / TileSizeM);
            int maxTz = Mathf.FloorToInt(scanMaxZ / TileSizeM);

            _visibleTiles.Clear();
            ulong visibleHash = 14695981039346656037UL;
            int rebuilt = 0;
            int maxRebuild = buildAllImmediate ? 128 : MaxRebuildsPerFrame;
            bool freezeNewTiles = hasZoom && zoom.IsFastZooming && !buildAllImmediate;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                float tileMinZ = tz * TileSizeM;
                float tileCz = tileMinZ + TileSizeM * 0.5f;
                float dz = tileCz - focusWorldPos.z;
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    float tileMinX = tx * TileSizeM;
                    float tileCx = tileMinX + TileSizeM * 0.5f;
                    float dx = tileCx - focusWorldPos.x;
                    if (dx * dx + dz * dz > (streamR + TileSizeM * 0.75f) * (streamR + TileSizeM * 0.75f)) continue;

                    if (useTrapezoid && !zoom.IntersectsAabbXZ(
                        tileMinX + _originOffset.x,
                        tileMinZ + _originOffset.z,
                        tileMinX + TileSizeM + _originOffset.x,
                        tileMinZ + TileSizeM + _originOffset.z))
                    {
                        continue;
                    }

                    Vector3 tileCenterWS = _sphereProjectionEnabled
                        ? ToVector3(PlanetSphereMath.FlatToSpherePos(tileCx + _originOffset.x, waterLevelY + 0.5f, tileCz + _originOffset.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM)) + viewOriginOffset
                        : new Vector3(tileCx + _originOffset.x + viewOriginOffset.x, waterLevelY + 0.5f + viewOriginOffset.y, tileCz + _originOffset.z + viewOriginOffset.z);
                    Bounds tileBounds = new Bounds(
                        tileCenterWS,
                        _sphereProjectionEnabled
                            ? new Vector3(TileSizeM * 1.5f, TileSizeM * 1.5f, TileSizeM * 1.5f)
                            : new Vector3(TileSizeM + 2.5f, 12.0f, TileSizeM + 2.5f));
                    if (useOrthoBox)
                    {
                        if (!orthoBounds.Intersects(tileBounds)) continue;
                    }
                    else
                    {
                        if (!GeometryUtility.TestPlanesAABB(_frustumPlanes, tileBounds)) continue;
                    }

                    long key = TerrainV6Math.PackChunkKey(tx, tz);
                    if (!_cache.TryGetValue(key, out CachedAquaticTile tile))
                    {
                        if (freezeNewTiles || rebuilt >= maxRebuild) continue;
                        tile = _tilePool.Count > 0 ? _tilePool.Pop() : new CachedAquaticTile();
                        tile.Key = key;
                        tile.TileX = tx;
                        tile.TileZ = tz;
                        TerrainV6AquaticRunner.RunTileManaged(
                            plan, in eco, _originOffset, tx, tz, waterLevelY, _aotScratch, tile.Slots, tile.Counts);
                        _cache[key] = tile;
                        rebuilt++;
                    }
                    tile.LastUsedFrame = _frameTick;
                    _visibleTiles.Add(tile);
                    visibleHash = (visibleHash ^ unchecked((ulong)key)) * 1099511628211UL;
                }
            }

            EvictLruIfNeeded();

            if (_forceReupload || rebuilt > 0 || visibleHash != _lastVisibleHash)
            {
                _lastVisibleHash = visibleHash;
                _forceReupload = false;
                UploadVisibleBuckets(focusWorldPos + viewOriginOffset, streamR + 24f);
            }

            if (submitImmediate)
            {
                SubmitForCamera(null, submitLayer);
            }
        }

        public void SubmitForCamera(Camera targetCamera, int layer = 0)
        {
            if (_disposed) return;
            // 0 = 沉水 (Geometry+10, 不投阴影), 1 = 浮叶 (Transparent-2, 不投阴影), 2..4 = 挺水 (AlphaTest, 接收阴影)
            for (int i = 0; i < BucketCount; i++)
            {
                _buckets[i].Submit(targetCamera, layer, ShadowCastingMode.Off, i >= 2);
            }
        }

        private void UploadVisibleBuckets(Vector3 worldCenter, float boundsRadius)
        {
            Vector3 boundsCenter = _sphereProjectionEnabled
                ? ToVector3(PlanetSphereMath.FlatToSpherePos(worldCenter.x, worldCenter.y, worldCenter.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM))
                : worldCenter;
            float boundsExtent = _sphereProjectionEnabled ? Mathf.Max(boundsRadius * 2f + 128f, 256f) : boundsRadius * 2f;
            Bounds drawBounds = new Bounds(boundsCenter, new Vector3(boundsExtent, _sphereProjectionEnabled ? boundsExtent : 64f, boundsExtent));
            for (int bi = 0; bi < BucketCount; bi++) _bucketCounts[bi] = 0;

            for (int i = 0; i < _visibleTiles.Count; i++)
            {
                CachedAquaticTile t = _visibleTiles[i];
                for (int bi = 0; bi < BucketCount; bi++) _bucketCounts[bi] += t.Counts[bi];
            }

            for (int bi = 0; bi < BucketCount; bi++)
            {
                Mesh mesh = _resolvedMeshes[bi];
                int total = Mathf.Min(_bucketCounts[bi], BucketHardCaps[bi]);
                if (mesh == null || total <= 0)
                {
                    _buckets[bi].ActiveCount = 0;
                    continue;
                }

                float mode = bi == 0 ? 0f : (bi == 1 ? 1f : 2f);
                // 关键渲染顺序：沉水 2010 (<2995 OpaqueTexture 捕获折射)、浮叶 2998 (>2995 贴水面)、挺水 2450
                int queue = bi == 0 ? (int)RenderQueue.Geometry + 10
                          : bi == 1 ? (int)RenderQueue.Transparent - 2
                          : (int)RenderQueue.AlphaTest;

                _buckets[bi].EnsureReady(total, BucketHardCaps[bi], _aquaticShader, mode, queue, _atlasTex, _meshUsesAtlasTex[bi]);
                int cursor = 0;
                int cap = _buckets[bi].Capacity;
                TerrainPropInstance[] dst = _buckets[bi].Staging;

                for (int ti = 0; ti < _visibleTiles.Count && cursor < cap; ti++)
                {
                    CachedAquaticTile tile = _visibleTiles[ti];
                    int len = tile.Counts[bi];
                    if (len <= 0) continue;
                    int toCopy = Mathf.Min(len, cap - cursor);
                    Array.Copy(tile.Slots[bi], 0, dst, cursor, toCopy);
                    cursor += toCopy;
                }
                if (_sphereProjectionEnabled && cursor > 0)
                {
                    var offF = new Unity.Mathematics.float3(_originOffset.x, _originOffset.y, _originOffset.z);
                    for (int k = 0; k < cursor; k++)
                    {
                        dst[k] = PlanetSphereMath.ProjectPropInstanceToSphere(in dst[k], _sphereCoreX, _sphereCoreZ, _sphereRadiusM, offF);
                    }
                }
                _buckets[bi].Upload(cursor, mesh, drawBounds);
            }
        }

        private static Vector3 ToVector3(Unity.Mathematics.float3 v) => new Vector3(v.x, v.y, v.z);

        private void ResolveOrBuildMeshes()
        {
            // 按 @flora-assets 统一约定通过缓存反射安全读取可选字段（零跨工位编译顺序耦合）
            Mesh sub = TryGetEcoPackMesh(_ecoPack, "AquaticSubmergedWeed");
            Mesh lily = TryGetEcoPackMesh(_ecoPack, "WaterLilyPad");
            Mesh reed = TryGetEcoPackMesh(_ecoPack, "AquaticTallReed");
            Mesh cattail = TryGetEcoPackMesh(_ecoPack, "AquaticCattail");
            Mesh sedge = _ecoPack != null ? _ecoPack.RiparianSedgeMesh : null;

            _resolvedMeshes[0] = sub != null ? sub : TrackProcedural(BuildProceduralSubmergedWeed());
            _meshUsesAtlasTex[0] = false; // 水下细带以程序化渐变绿+深度暗化为主，避免旧树图集镂空失真

            _resolvedMeshes[1] = lily != null ? lily : TrackProcedural(BuildProceduralLilyPadCluster());
            _meshUsesAtlasTex[1] = false; // 浮叶与花瓣依赖顶点色 R=0.2/1.0 精确着色

            _resolvedMeshes[2] = reed != null ? reed : TrackProcedural(BuildProceduralTallReed());
            _meshUsesAtlasTex[2] = false;

            _resolvedMeshes[3] = cattail != null ? cattail : TrackProcedural(BuildProceduralCattail());
            _meshUsesAtlasTex[3] = false;

            _resolvedMeshes[4] = sedge != null ? sedge : TrackProcedural(BuildProceduralTallReed());
            _meshUsesAtlasTex[4] = sedge != null && _atlasTex != null;
        }

        private Mesh TrackProcedural(Mesh m)
        {
            _ownedProceduralMeshes.Add(m);
            return m;
        }

        private static Mesh TryGetEcoPackMesh(PlanetEcoPackV6 pack, string fieldName)
        {
            if (pack == null) return null;
            FieldInfo fi = typeof(PlanetEcoPackV6).GetField(fieldName, BindingFlags.Public | BindingFlags.Instance);
            if (fi != null && fi.FieldType == typeof(Mesh))
            {
                return fi.GetValue(pack) as Mesh;
            }
            return null;
        }

        private static Texture ResolveAtlasTexture(PlanetArtPack artPack, PlanetEcoPackV6 ecoPack)
        {
            if (ecoPack != null && ecoPack.GrassSeaMaterial != null && ecoPack.GrassSeaMaterial.HasProperty(PropBaseMap))
                return ecoPack.GrassSeaMaterial.GetTexture(PropBaseMap);
            if (artPack != null && artPack.FoliageAlphaMaterial != null && artPack.FoliageAlphaMaterial.HasProperty(PropBaseMap))
                return artPack.FoliageAlphaMaterial.GetTexture(PropBaseMap);
            return null;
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
                if (_cache.TryGetValue(_evictKeys[i], out CachedAquaticTile tile))
                {
                    _cache.Remove(_evictKeys[i]);
                    _tilePool.Push(tile);
                }
            }
        }

        // ── 轻量化程序化兜底网格（严格遵守 @flora-assets #19 VC 契约，任意外部槽位为空时自动保底） ──

        private static Mesh BuildProceduralSubmergedWeed()
        {
            var verts = new List<Vector3>(160);
            var nrms = new List<Vector3>(160);
            var uvs = new List<Vector2>(160);
            var cols = new List<Color>(160);
            var tris = new List<int>(240);

            const int blades = 7;
            const int segs = 3;
            for (int b = 0; b < blades; b++)
            {
                float ang = b * (6.2831853f / blades) + 0.31f;
                float r0 = (b == 0) ? 0.0f : 0.14f + (b % 3) * 0.08f;
                float cx = Mathf.Cos(ang) * r0;
                float cz = Mathf.Sin(ang) * r0;
                float wBase = 0.045f;
                float hBlade = 0.65f + (b % 3) * 0.16f;
                float randG = (b + 0.5f) / blades;
                Vector3 side = new Vector3(-Mathf.Sin(ang), 0f, Mathf.Cos(ang));

                int baseIdx = verts.Count;
                for (int s = 0; s <= segs; s++)
                {
                    float t = s / (float)segs;
                    float w = wBase * (1.0f - t * 0.85f);
                    float arch = Mathf.Sin(t * Mathf.PI * 0.6f) * 0.12f;
                    Vector3 center = new Vector3(cx + Mathf.Cos(ang) * arch, t * hBlade, cz + Mathf.Sin(ang) * arch);
                    Color vc = new Color(t, randG, Mathf.Lerp(0.45f, 1.0f, t), 0f);
                    verts.Add(center - side * w);
                    verts.Add(center + side * w);
                    nrms.Add(Vector3.up);
                    nrms.Add(Vector3.up);
                    uvs.Add(new Vector2(0f, t));
                    uvs.Add(new Vector2(1f, t));
                    cols.Add(vc);
                    cols.Add(vc);
                }
                for (int s = 0; s < segs; s++)
                {
                    int i0 = baseIdx + s * 2;
                    tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                    tris.Add(i0 + 1); tris.Add(i0 + 2); tris.Add(i0 + 3);
                }
            }

            var mesh = new Mesh { name = "Procedural_SubmergedWeed" };
            mesh.SetVertices(verts); mesh.SetNormals(nrms); mesh.SetUVs(0, uvs); mesh.SetColors(cols); mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildProceduralLilyPadCluster()
        {
            var verts = new List<Vector3>(128);
            var nrms = new List<Vector3>(128);
            var uvs = new List<Vector2>(128);
            var cols = new List<Color>(128);
            var tris = new List<int>(192);

            Vector3[] centers =
            {
                new Vector3(0.0f, 0.002f, 0.0f),
                new Vector3(0.36f, 0.004f, 0.22f),
                new Vector3(-0.30f, 0.003f, 0.28f),
                new Vector3(-0.18f, 0.001f, -0.34f),
            };
            float[] radii = { 0.30f, 0.22f, 0.19f, 0.16f };

            for (int p = 0; p < centers.Length; p++)
            {
                Vector3 c = centers[p];
                float r = radii[p];
                float rot = p * 1.45f;
                int cIdx = verts.Count;
                Color padCol = new Color(0.2f, p / (float)centers.Length, 0.85f, 0f);
                verts.Add(c); nrms.Add(Vector3.up); uvs.Add(new Vector2(0.5f, 0.5f)); cols.Add(padCol);

                const int segs = 10;
                for (int s = 0; s <= segs; s++)
                {
                    // 留出经典睡莲缺口
                    float a = rot + Mathf.Lerp(0.22f, Mathf.PI * 2f - 0.22f, s / (float)segs);
                    verts.Add(c + new Vector3(Mathf.Cos(a) * r, 0.004f, Mathf.Sin(a) * r));
                    nrms.Add(Vector3.up);
                    uvs.Add(new Vector2(Mathf.Cos(a) * 0.5f + 0.5f, Mathf.Sin(a) * 0.5f + 0.5f));
                    cols.Add(padCol);
                }
                for (int s = 0; s < segs; s++)
                {
                    tris.Add(cIdx); tris.Add(cIdx + 1 + s); tris.Add(cIdx + 2 + s);
                }
            }

            // 1 朵睡莲小花（VC.r = 1.0 花瓣标记）
            Vector3 fc = new Vector3(0.14f, 0.025f, -0.10f);
            Color flCol = new Color(1.0f, 0.8f, 1.0f, 0f);
            for (int k = 0; k < 6; k++)
            {
                float a = k * (Mathf.PI * 2f / 6f);
                Vector3 dir = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
                Vector3 side = new Vector3(-dir.z, 0f, dir.x);
                int i0 = verts.Count;
                verts.Add(fc);
                verts.Add(fc + dir * 0.08f + side * 0.025f + Vector3.up * 0.04f);
                verts.Add(fc + dir * 0.12f + Vector3.up * 0.055f);
                verts.Add(fc + dir * 0.08f - side * 0.025f + Vector3.up * 0.04f);
                for (int q = 0; q < 4; q++) { nrms.Add(Vector3.up); uvs.Add(Vector2.zero); cols.Add(flCol); }
                tris.Add(i0); tris.Add(i0 + 1); tris.Add(i0 + 2);
                tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 3);
            }

            var mesh = new Mesh { name = "Procedural_LilyPadCluster" };
            mesh.SetVertices(verts); mesh.SetNormals(nrms); mesh.SetUVs(0, uvs); mesh.SetColors(cols); mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildProceduralTallReed()
        {
            var verts = new List<Vector3>(180);
            var nrms = new List<Vector3>(180);
            var uvs = new List<Vector2>(180);
            var cols = new List<Color>(180);
            var tris = new List<int>(240);

            const int stalks = 8;
            for (int b = 0; b < stalks; b++)
            {
                float ang = b * (6.2831853f / stalks) + 0.19f;
                float r0 = (b == 0) ? 0.02f : 0.10f + (b % 3) * 0.08f;
                float cx = Mathf.Cos(ang) * r0;
                float cz = Mathf.Sin(ang) * r0;
                float h = 1.25f + (b % 4) * 0.24f;
                float wBase = 0.030f;
                Vector3 side = new Vector3(-Mathf.Sin(ang), 0f, Mathf.Cos(ang));

                int baseIdx = verts.Count;
                for (int s = 0; s <= 3; s++)
                {
                    float t = s / 3.0f;
                    bool isPlume = s == 3;
                    float w = isPlume ? 0.048f : wBase * (1.0f - t * 0.55f);
                    float lean = t * t * 0.16f;
                    Vector3 pos = new Vector3(cx + Mathf.Cos(ang) * lean, t * h, cz + Mathf.Sin(ang) * lean);
                    // VC: R=height01, G=0.25 茎叶 / 0.92 羽穗, B=AO, A=0
                    Color vc = new Color(t, isPlume ? 0.92f : 0.25f, Mathf.Lerp(0.45f, 1.0f, t), 0f);
                    verts.Add(pos - side * w); verts.Add(pos + side * w);
                    nrms.Add(Vector3.up); nrms.Add(Vector3.up);
                    uvs.Add(new Vector2(0f, t)); uvs.Add(new Vector2(1f, t));
                    cols.Add(vc); cols.Add(vc);
                }
                for (int s = 0; s < 3; s++)
                {
                    int i0 = baseIdx + s * 2;
                    tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                    tris.Add(i0 + 1); tris.Add(i0 + 2); tris.Add(i0 + 3);
                }
            }

            var mesh = new Mesh { name = "Procedural_TallReed" };
            mesh.SetVertices(verts); mesh.SetNormals(nrms); mesh.SetUVs(0, uvs); mesh.SetColors(cols); mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Mesh BuildProceduralCattail()
        {
            var verts = new List<Vector3>(180);
            var nrms = new List<Vector3>(180);
            var uvs = new List<Vector2>(180);
            var cols = new List<Color>(180);
            var tris = new List<int>(240);

            // 5 片剑叶 + 3 根带褐色香蒲棒茎
            for (int b = 0; b < 5; b++)
            {
                float ang = b * (6.2831853f / 5f);
                float cx = Mathf.Cos(ang) * 0.14f;
                float cz = Mathf.Sin(ang) * 0.14f;
                float h = 1.15f + (b % 2) * 0.22f;
                Vector3 side = new Vector3(-Mathf.Sin(ang), 0f, Mathf.Cos(ang));
                int i0 = verts.Count;
                for (int s = 0; s <= 2; s++)
                {
                    float t = s * 0.5f;
                    float w = 0.036f * (1.0f - t * 0.75f);
                    Vector3 p = new Vector3(cx + Mathf.Cos(ang) * t * 0.22f, t * h, cz + Mathf.Sin(ang) * t * 0.22f);
                    Color vc = new Color(t, 0.22f, Mathf.Lerp(0.45f, 1.0f, t), 0f);
                    verts.Add(p - side * w); verts.Add(p + side * w);
                    nrms.Add(Vector3.up); nrms.Add(Vector3.up);
                    uvs.Add(new Vector2(0f, t)); uvs.Add(new Vector2(1f, t));
                    cols.Add(vc); cols.Add(vc);
                }
                tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                tris.Add(i0 + 1); tris.Add(i0 + 2); tris.Add(i0 + 3);
                tris.Add(i0 + 2); tris.Add(i0 + 4); tris.Add(i0 + 3);
                tris.Add(i0 + 3); tris.Add(i0 + 4); tris.Add(i0 + 5);
            }

            for (int k = 0; k < 3; k++)
            {
                float ang = k * 2.094f + 0.4f;
                Vector3 bPos = new Vector3(Mathf.Cos(ang) * 0.09f, 0f, Mathf.Sin(ang) * 0.09f);
                Vector3 side = new Vector3(-Mathf.Sin(ang), 0f, Mathf.Cos(ang));
                float hSpike0 = 1.10f + k * 0.14f;
                float hSpike1 = hSpike0 + 0.22f;
                // 茎
                int i0 = verts.Count;
                Color stemC = new Color(0.25f, 0.18f, 0.65f, 0f);
                verts.Add(bPos - side * 0.014f); verts.Add(bPos + side * 0.014f);
                verts.Add(bPos + Vector3.up * hSpike0 - side * 0.012f); verts.Add(bPos + Vector3.up * hSpike0 + side * 0.012f);
                for (int q = 0; q < 4; q++) { nrms.Add(Vector3.up); uvs.Add(Vector2.zero); cols.Add(stemC); }
                tris.Add(i0); tris.Add(i0 + 2); tris.Add(i0 + 1);
                tris.Add(i0 + 1); tris.Add(i0 + 2); tris.Add(i0 + 3);

                // 交叉双片棒穗（VC.g = 0.96 香蒲棒穗标记）
                Color spikeC = new Color(0.88f, 0.96f, 0.90f, 0f);
                for (int plane = 0; plane < 2; plane++)
                {
                    Vector3 sDir = plane == 0 ? side : new Vector3(side.z, 0f, -side.x);
                    int s0 = verts.Count;
                    verts.Add(bPos + Vector3.up * hSpike0 - sDir * 0.036f);
                    verts.Add(bPos + Vector3.up * hSpike0 + sDir * 0.036f);
                    verts.Add(bPos + Vector3.up * hSpike1 - sDir * 0.032f);
                    verts.Add(bPos + Vector3.up * hSpike1 + sDir * 0.032f);
                    for (int q = 0; q < 4; q++) { nrms.Add(Vector3.up); uvs.Add(Vector2.zero); cols.Add(spikeC); }
                    tris.Add(s0); tris.Add(s0 + 2); tris.Add(s0 + 1);
                    tris.Add(s0 + 1); tris.Add(s0 + 2); tris.Add(s0 + 3);
                }
            }

            var mesh = new Mesh { name = "Procedural_Cattail" };
            mesh.SetVertices(verts); mesh.SetNormals(nrms); mesh.SetUVs(0, uvs); mesh.SetColors(cols); mesh.SetTriangles(tris, 0);
            mesh.RecalculateBounds();
            return mesh;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cache.Clear();
            _tilePool.Clear();
            _aotScratch.Dispose();

            for (int i = 0; i < BucketCount; i++) _buckets[i]?.Dispose();
            for (int i = 0; i < _ownedProceduralMeshes.Count; i++)
            {
                Mesh m = _ownedProceduralMeshes[i];
                if (m == null) continue;
                if (Application.isPlaying) UnityEngine.Object.Destroy(m);
                else UnityEngine.Object.DestroyImmediate(m);
            }
            _ownedProceduralMeshes.Clear();
        }
    }
}
