// TerrainV6CameraGrassStreamer — Zero-GC, zero-MPB camera-frustum 3-ring high-density grass streamer.
// Supports both Perspective (TerrainV6LabViewer / ShowcaseCapture) and Orthographic (WorldPlanetView),
// world-grid-snapped 16x16m 96-tile Burst LRU cache (zero grass swimming), 4 indirect grass buckets
// (Meadow + WildWheatTall + RiparianSedge + WildflowerHerb), and CaptureLayer=30 showcase isolation.

using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    public sealed class TerrainV6CameraGrassStreamer : IDisposable
    {
        // 6 桶布局：0=MeadowLod0[Ring0], 1=MeadowLod1[Ring1], 2=MeadowLod2[Ring2], 3=WildWheat, 4=RiparianSedge, 5=Wildflower
        private const int BucketCount = 6;
        private const int MaxCachedTiles = 128;
        private const int MaxRebuildsPerFrame = 6;
        private const float TileSizeM = TerrainV6CameraGrassConst.TileSizeM;

        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private static readonly int PropViewOriginOffset = Shader.PropertyToID("_TerrainViewOriginOffset");
        private static readonly int PropAlphaToMaskOn = Shader.PropertyToID("_AlphaToMaskOn");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";
        private const string SolidBladeKeyword = "_GRASS_SOLID_BLADE";

        private static readonly int[] BucketHardCaps = { 10240, 6144, 4096, 4096, 4096, 4096 };
        private static int _activeStreamerCount;

        private sealed class IndirectGrassBucket : IDisposable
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
            public Bounds WorldBounds;
            private bool _solidEarlyZConfigured;
            private bool _solidEarlyZState;
            private Mesh _cachedSolidCheckMesh;
            private bool _cachedSolidCheckResult;

            public bool ResolveIsSolid3DMesh(Mesh mesh)
            {
                if (mesh == null) return false;
                if (mesh == _cachedSolidCheckMesh) return _cachedSolidCheckResult;
                _cachedSolidCheckMesh = mesh;
                // 旧镂空芦苇卡（shore_reeds）严禁启用实体 Early-Z，保持 AlphaToMask + clip 向下兼容
                if (mesh.name.IndexOf("shore_reeds", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _cachedSolidCheckResult = false;
                    return false;
                }
                if (mesh.isReadable)
                {
                    Color32[] cols = mesh.colors32;
                    if (cols != null && cols.Length > 0)
                    {
                        _cachedSolidCheckResult = cols[0].a < 128;
                        return _cachedSolidCheckResult;
                    }
                }
                // 默认新管线 6 类草均为纯 3D 实体草叶（除非显式回退至 shore_reeds）
                _cachedSolidCheckResult = true;
                return true;
            }

            public void EnsureCapacity(int required, int hardCap, Material srcMat, bool enableSolidEarlyZ)
            {
                int target = Mathf.Clamp(Mathf.Max(256, Mathf.NextPowerOfTwo(Mathf.Max(1, required))), 256, hardCap);
                if (InstanceBuffer == null || Capacity < target)
                {
                    InstanceBuffer?.Release();
                    InstanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, target, 32);
                    Staging = new TerrainPropInstance[target];
                    Capacity = target;
                    if (OwnedMaterial != null)
                    {
                        OwnedMaterial.SetBuffer(PropPropInstances, InstanceBuffer);
                    }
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
                        name = srcMat.name + "_CamGrassIndirect",
                        enableInstancing = false,
                    };
                    OwnedMaterial.EnableKeyword(IndirectKeyword);
                    OwnedMaterial.SetBuffer(PropPropInstances, InstanceBuffer);
                    _solidEarlyZConfigured = false;
                }
                if (OwnedMaterial != null && (!_solidEarlyZConfigured || _solidEarlyZState != enableSolidEarlyZ))
                {
                    _solidEarlyZConfigured = true;
                    _solidEarlyZState = enableSolidEarlyZ;
                    if (enableSolidEarlyZ)
                    {
                        // 纯 3D 实体草通道：关闭 AlphaToMask + 切 Geometry 队列 + 编译期剔除 clip()，恢复硬件 Early-Z！
                        OwnedMaterial.EnableKeyword(SolidBladeKeyword);
                        if (OwnedMaterial.HasProperty(PropAlphaToMaskOn))
                            OwnedMaterial.SetFloat(PropAlphaToMaskOn, 0.0f);
                        OwnedMaterial.renderQueue = (int)RenderQueue.Geometry;
                    }
                    else
                    {
                        OwnedMaterial.DisableKeyword(SolidBladeKeyword);
                        if (OwnedMaterial.HasProperty(PropAlphaToMaskOn))
                            OwnedMaterial.SetFloat(PropAlphaToMaskOn, 1.0f);
                        OwnedMaterial.renderQueue = (int)RenderQueue.AlphaTest;
                    }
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

            public void Submit(Camera targetCamera, int layer)
            {
                if (ActiveCount <= 0 || Mesh == null || OwnedMaterial == null || IndirectArgsBuffer == null) return;
                var rp = new RenderParams(OwnedMaterial)
                {
                    worldBounds = WorldBounds,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = true,
                    matProps = null, // 严格 0 MaterialPropertyBlock！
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

        private sealed class CachedTile
        {
            public long Key;
            public int TileX;
            public int TileZ;
            public byte RingTier;
            public int LastUsedFrame;
            public readonly TerrainPropInstance[] Meadow = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
            public readonly TerrainPropInstance[] WildWheat = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
            public readonly TerrainPropInstance[] RiparianSedge = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
            public readonly TerrainPropInstance[] Wildflower = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
            public readonly int[] Counts = new int[TerrainV6CameraGrassConst.CountSlots];
        }

        private readonly PlanetRuntimeContext _context;
        private readonly PlanetArtPack _artPack;
        private readonly PlanetEcoPackV6 _ecoPack;
        private readonly Vector3 _originOffset;
        private readonly TerrainV6CameraGrassScratch _aotScratch = new TerrainV6CameraGrassScratch();
        private readonly IndirectGrassBucket[] _buckets = new IndirectGrassBucket[BucketCount];
        private readonly int[] _bucketCounts = new int[BucketCount];
        private readonly Dictionary<long, CachedTile> _cache = new Dictionary<long, CachedTile>(MaxCachedTiles);
        private readonly Stack<CachedTile> _tilePool = new Stack<CachedTile>(MaxCachedTiles);
        private readonly List<CachedTile> _visibleTiles = new List<CachedTile>(96);
        private readonly List<long> _evictKeys = new List<long>(32);
        private readonly Plane[] _frustumPlanes = new Plane[6];

        private int _frameTick;
        private int _lastEcoVersion = -1;
        private uint _lastSeed;
        private ulong _lastVisibleHash;
        private Vector3 _lastViewOriginOffset;
        private bool _forceReupload = true;
        private bool _disposed;

        public int LastMeadowLod0Count => _buckets[0]?.ActiveCount ?? 0;
        public int LastMeadowLod1Count => _buckets[1]?.ActiveCount ?? 0;
        public int LastMeadowLod2Count => _buckets[2]?.ActiveCount ?? 0;
        public int LastMeadowCount => LastMeadowLod0Count + LastMeadowLod1Count + LastMeadowLod2Count;
        public int LastWildWheatCount => _buckets[3]?.ActiveCount ?? 0;
        public int LastRiparianSedgeCount => _buckets[4]?.ActiveCount ?? 0;
        public int LastWildflowerCount => _buckets[5]?.ActiveCount ?? 0;
        public int LastTotalGrassCount => LastMeadowCount + LastWildWheatCount + LastRiparianSedgeCount + LastWildflowerCount;
        public int LastVisibleTileCount { get; private set; }
        public int LastCacheRebuiltCount { get; private set; }
        public double LastBuildMs { get; private set; }

        public TerrainV6CameraGrassStreamer(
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
                _buckets[i] = new IndirectGrassBucket();
            }

            _activeStreamerCount++;
            TerrainEcologySharedParams.IsCameraGrassStreamerActive = true;
        }

        public void InvalidateAllTiles()
        {
            foreach (var kv in _cache)
            {
                _tilePool.Push(kv.Value);
            }
            _cache.Clear();
            _lastVisibleHash = 0UL;
            _forceReupload = true;
        }

        /// <summary>
        /// 按目标相机视锥更新并可选立即提交 4 桶草海间接绘制。
        /// 在多机位离线截图时传 submitImmediate=false 再对每个临时 shotCam 调 SubmitForCamera(shotCam, CaptureLayer)。
        /// </summary>
        public void UpdateForCamera(
            Camera cam,
            Vector3 focusWorldPos,
            Vector3 viewOriginOffset,
            bool buildAllImmediate = false,
            bool submitImmediate = true,
            int submitLayer = 0)
        {
            if (_disposed || cam == null || _context?.Source?.Plan == null || !_context.Source.Plan.IsCreated) return;

            double t0 = Time.realtimeSinceStartupAsDouble;
            _frameTick++;

            TerrainV6MacroPlan plan = _context.Source.Plan;
            int ecoVer = TerrainEcologySharedParams.Version;
            if (ecoVer != _lastEcoVersion || plan.PlanetSeed != _lastSeed)
            {
                _lastEcoVersion = ecoVer;
                _lastSeed = plan.PlanetSeed;
                InvalidateAllTiles();
            }

            if ((viewOriginOffset - _lastViewOriginOffset).sqrMagnitude > 1e-6f)
            {
                _lastViewOriginOffset = viewOriginOffset;
                Shader.SetGlobalVector(PropViewOriginOffset, viewOriginOffset);
                _forceReupload = true;
            }

            TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();

            // 正交相机拉远至宏观战略缩放（orthoSize > 34m）时平滑收拢零浪费
            if (cam.orthographic && cam.orthographicSize > 38f)
            {
                for (int i = 0; i < BucketCount; i++) _buckets[i].ActiveCount = 0;
                LastVisibleTileCount = 0;
                LastCacheRebuiltCount = 0;
                LastBuildMs = (Time.realtimeSinceStartupAsDouble - t0) * 1000.0;
                return;
            }

            float r0 = eco.GrassRing0RadiusM;
            float r1 = eco.GrassRing1RadiusM;
            float r2 = Mathf.Max(r1 + 36f, 118f);

            // 视锥裁剪参数（兼容透视 6 平面与正交视口 AABB）
            bool useOrthoBox = cam.orthographic;
            Bounds orthoBounds = default;
            if (useOrthoBox)
            {
                float halfH = cam.orthographicSize * 1.45f + 12f;
                float halfW = halfH * Mathf.Max(1.0f, cam.aspect) + 12f;
                orthoBounds = new Bounds(focusWorldPos + viewOriginOffset, new Vector3(halfW * 2f, 80f, halfH * 2f));
                r2 = Mathf.Min(r2, Mathf.Max(halfW, halfH) + TileSizeM);
            }
            else
            {
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            // 扫描覆盖最大草海半径 r2 的世界对齐 16x16m 瓦片
            int minTx = Mathf.FloorToInt((focusWorldPos.x - r2) / TileSizeM);
            int maxTx = Mathf.FloorToInt((focusWorldPos.x + r2) / TileSizeM);
            int minTz = Mathf.FloorToInt((focusWorldPos.z - r2) / TileSizeM);
            int maxTz = Mathf.FloorToInt((focusWorldPos.z + r2) / TileSizeM);

            _visibleTiles.Clear();

            ulong visibleHash = 14695981039346656037UL;
            int rebuilt = 0;
            int maxRebuild = buildAllImmediate ? 128 : MaxRebuildsPerFrame;
            float baseGroundY = focusWorldPos.y;

            for (int tz = minTz; tz <= maxTz; tz++)
            {
                float tileCz = (tz + 0.5f) * TileSizeM;
                float dz = tileCz - focusWorldPos.z;
                for (int tx = minTx; tx <= maxTx; tx++)
                {
                    float tileCx = (tx + 0.5f) * TileSizeM;
                    float dx = tileCx - focusWorldPos.x;
                    float distXZ = Mathf.Sqrt(dx * dx + dz * dz);
                    if (distXZ > r2 + TileSizeM * 0.75f) continue;

                    // 瓦片包围盒视锥 6 平面严格裁剪（0 视锥外废草！）
                    Bounds tileBounds = new Bounds(
                        new Vector3(tileCx + _originOffset.x + viewOriginOffset.x, baseGroundY + 1.5f + viewOriginOffset.y, tileCz + _originOffset.z + viewOriginOffset.z),
                        new Vector3(TileSizeM + 2.5f, 18.0f, TileSizeM + 2.5f));

                    if (useOrthoBox)
                    {
                        if (!orthoBounds.Intersects(tileBounds)) continue;
                    }
                    else
                    {
                        if (!GeometryUtility.TestPlanesAABB(_frustumPlanes, tileBounds)) continue;
                    }

                    byte ringTier;
                    if (distXZ <= r0) ringTier = 0;
                    else if (distXZ <= r1) ringTier = 1;
                    else ringTier = 2;

                    // 正交模式中距自动略降档保帧率
                    if (useOrthoBox && cam.orthographicSize > 24f && ringTier == 0) ringTier = 1;

                    long key = PackTileKey(tx, tz, ringTier);
                    if (!_cache.TryGetValue(key, out CachedTile tile))
                    {
                        if (rebuilt >= maxRebuild)
                        {
                            // 若高一档已缓存则暂借旧档防闪烁，下帧补建
                            long fallbackKey = PackTileKey(tx, tz, (byte)Mathf.Min(2, ringTier + 1));
                            if (_cache.TryGetValue(fallbackKey, out CachedTile fbTile))
                            {
                                fbTile.LastUsedFrame = _frameTick;
                                _visibleTiles.Add(fbTile);
                                visibleHash = (visibleHash ^ unchecked((ulong)fallbackKey)) * 1099511628211UL;
                            }
                            continue;
                        }

                        tile = AcquireTile();
                        tile.Key = key;
                        tile.TileX = tx;
                        tile.TileZ = tz;
                        tile.RingTier = ringTier;
                        BuildTileBurst(plan, in eco, tile);
                        _cache[key] = tile;
                        rebuilt++;
                    }

                    tile.LastUsedFrame = _frameTick;
                    _visibleTiles.Add(tile);
                    visibleHash = (visibleHash ^ unchecked((ulong)key)) * 1099511628211UL;
                }
            }

            EvictLruIfNeeded();
            LastVisibleTileCount = _visibleTiles.Count;
            LastCacheRebuiltCount = rebuilt;

            // 仅当可见瓦片集合发生变化或参数更新时重传 GPU 缓冲（静止相机 0 GPU 上传！）
            if (_forceReupload || rebuilt > 0 || visibleHash != _lastVisibleHash)
            {
                _lastVisibleHash = visibleHash;
                _forceReupload = false;
                UploadVisibleBuckets(focusWorldPos + viewOriginOffset, r2 + 24f);
            }

            if (submitImmediate)
            {
                SubmitForCamera(null, submitLayer);
            }

            LastBuildMs = (Time.realtimeSinceStartupAsDouble - t0) * 1000.0;
        }

        public void SubmitForCamera(Camera targetCamera, int layer = 0)
        {
            if (_disposed) return;
            for (int i = 0; i < BucketCount; i++)
            {
                _buckets[i].Submit(targetCamera, layer);
            }
        }

        private void BuildTileBurst(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            CachedTile tile)
        {
            TerrainV6CameraGrassRunner.RunTileManaged(
                plan,
                in eco,
                _originOffset,
                tile.TileX,
                tile.TileZ,
                tile.RingTier,
                _aotScratch,
                tile.Meadow,
                tile.WildWheat,
                tile.RiparianSedge,
                tile.Wildflower,
                tile.Counts);
        }

        private void UploadVisibleBuckets(Vector3 worldCenter, float boundsRadius)
        {
            Material grassMat = ResolveGrassMaterial();
            if (grassMat == null) return;

            Bounds drawBounds = new Bounds(worldCenter, new Vector3(boundsRadius * 2f, 96f, boundsRadius * 2f));
            for (int i = 0; i < BucketCount; i++) _bucketCounts[i] = 0;

            for (int i = 0; i < _visibleTiles.Count; i++)
            {
                CachedTile t = _visibleTiles[i];
                int meadowBucket = t.RingTier == 0 ? 0 : (t.RingTier == 1 ? 1 : 2);
                _bucketCounts[meadowBucket] += t.Counts[0];
                _bucketCounts[3] += t.Counts[1];
                _bucketCounts[4] += t.Counts[2];
                _bucketCounts[5] += t.Counts[3];
            }

            Mesh fallbackMeadow = ResolveGrassMesh(2);
            for (int bi = 0; bi < BucketCount; bi++)
            {
                Mesh mesh = ResolveGrassMesh(bi) ?? fallbackMeadow;
                int total = Mathf.Min(_bucketCounts[bi], BucketHardCaps[bi]);
                if (mesh == null || total <= 0)
                {
                    _buckets[bi].ActiveCount = 0;
                    continue;
                }

                bool solidEarlyZ = _buckets[bi].ResolveIsSolid3DMesh(mesh);
                _buckets[bi].EnsureCapacity(total, BucketHardCaps[bi], grassMat, solidEarlyZ);
                int cursor = 0;
                int cap = _buckets[bi].Capacity;
                TerrainPropInstance[] dst = _buckets[bi].Staging;

                for (int ti = 0; ti < _visibleTiles.Count && cursor < cap; ti++)
                {
                    CachedTile tile = _visibleTiles[ti];
                    int len;
                    TerrainPropInstance[] src;
                    if (bi <= 2)
                    {
                        int tileMeadowBucket = tile.RingTier == 0 ? 0 : (tile.RingTier == 1 ? 1 : 2);
                        if (tileMeadowBucket != bi) continue;
                        len = tile.Counts[0];
                        src = tile.Meadow;
                    }
                    else
                    {
                        int slot = bi - 2; // bi=3->slot 1(WildWheat), bi=4->slot 2(RiparianSedge), bi=5->slot 3(Wildflower)
                        len = tile.Counts[slot];
                        src = GetTileArray(tile, slot);
                    }
                    if (len <= 0) continue;
                    int toCopy = Mathf.Min(len, cap - cursor);
                    Array.Copy(src, 0, dst, cursor, toCopy);
                    cursor += toCopy;
                }

                _buckets[bi].Upload(cursor, mesh, drawBounds);
            }
        }

        private static TerrainPropInstance[] GetTileArray(CachedTile t, int slotIdx)
        {
            switch (slotIdx)
            {
                case 1: return t.WildWheat;
                case 2: return t.RiparianSedge;
                case 3: return t.Wildflower;
                default: return t.Meadow;
            }
        }

        private Material ResolveGrassMaterial()
        {
            if (_ecoPack != null && _ecoPack.GrassSeaMaterial != null) return _ecoPack.GrassSeaMaterial;
            if (_artPack != null && _artPack.GrassSeaMaterial != null) return _artPack.GrassSeaMaterial;
            if (_artPack != null && _artPack.FoliageAlphaMaterial != null) return _artPack.FoliageAlphaMaterial;
            return _artPack != null ? _artPack.FoliageIndirectMaterial : null;
        }

        private Mesh ResolveGrassMesh(int bucketIdx)
        {
            if (_ecoPack != null)
            {
                switch (bucketIdx)
                {
                    case 0:
                        if (_ecoPack.MeadowGrassLod0Mesh != null) return _ecoPack.MeadowGrassLod0Mesh;
                        if (_ecoPack.MeadowGrassLod1Mesh != null) return _ecoPack.MeadowGrassLod1Mesh;
                        if (_ecoPack.MeadowGrassMesh != null) return _ecoPack.MeadowGrassMesh;
                        break;
                    case 1:
                        if (_ecoPack.MeadowGrassLod1Mesh != null) return _ecoPack.MeadowGrassLod1Mesh;
                        if (_ecoPack.MeadowGrassMesh != null) return _ecoPack.MeadowGrassMesh;
                        break;
                    case 2:
                        if (_ecoPack.MeadowGrassMesh != null) return _ecoPack.MeadowGrassMesh;
                        break;
                    case 3:
                        if (_ecoPack.WildWheatTallMesh != null) return _ecoPack.WildWheatTallMesh;
                        break;
                    case 4:
                        if (_ecoPack.RiparianSedgeMesh != null) return _ecoPack.RiparianSedgeMesh;
                        break;
                    case 5:
                        if (_ecoPack.WildflowerHerbMesh != null) return _ecoPack.WildflowerHerbMesh;
                        break;
                }
            }
            if (_artPack != null && _artPack.GrassArchetypeMeshes != null && _artPack.GrassArchetypeMeshes.Length > 0)
            {
                return _artPack.GrassArchetypeMeshes[0];
            }
            return null;
        }

        private CachedTile AcquireTile()
        {
            return _tilePool.Count > 0 ? _tilePool.Pop() : new CachedTile();
        }

        private void EvictLruIfNeeded()
        {
            if (_cache.Count <= MaxCachedTiles) return;
            _evictKeys.Clear();
            int cutoff = _frameTick - 4;
            foreach (var kv in _cache)
            {
                if (kv.Value.LastUsedFrame < cutoff)
                {
                    _evictKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < _evictKeys.Count && _cache.Count > MaxCachedTiles; i++)
            {
                long k = _evictKeys[i];
                if (_cache.TryGetValue(k, out CachedTile tile))
                {
                    _cache.Remove(k);
                    _tilePool.Push(tile);
                }
            }
        }

        private static long PackTileKey(int tx, int tz, byte ringTier)
        {
            long lx = (long)(tx & 0x3FFFFFF);
            long lz = (long)(tz & 0x3FFFFFF);
            return (lx << 30) | (lz << 4) | (ringTier & 0x0FL);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _activeStreamerCount = Mathf.Max(0, _activeStreamerCount - 1);
            if (_activeStreamerCount == 0)
            {
                TerrainEcologySharedParams.IsCameraGrassStreamerActive = false;
            }

            _cache.Clear();
            _tilePool.Clear();
            _aotScratch.Dispose();

            for (int i = 0; i < BucketCount; i++)
            {
                _buckets[i]?.Dispose();
            }
        }
    }
}
