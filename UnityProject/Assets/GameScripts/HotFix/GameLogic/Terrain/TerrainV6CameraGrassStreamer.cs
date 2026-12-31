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
        private const int MaxInFlightAsyncJobs = 6;
        private const float TileSizeM = TerrainV6CameraGrassConst.TileSizeM;

        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private static readonly int PropViewOriginOffset = Shader.PropertyToID("_TerrainViewOriginOffset");
        private static readonly int PropAlphaToMaskOn = Shader.PropertyToID("_AlphaToMaskOn");
        private static readonly int PropGrassWindNoiseTex = Shader.PropertyToID("_TerrainGrassWindNoiseTex");
        private static readonly int PropGrassWindNoiseReady = Shader.PropertyToID("_TerrainGrassWindNoiseReady");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";
        private const string SolidBladeKeyword = "_GRASS_SOLID_BLADE";

        private static readonly int[] BucketHardCaps = { 14336, 7168, 4096, 4096, 4096, 4096 };
        private static int _activeStreamerCount;
        private static Texture2D _sharedWindNoiseTex;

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
        private readonly TerrainV6CameraGrassAsyncSlot[] _asyncSlots = new TerrainV6CameraGrassAsyncSlot[MaxInFlightAsyncJobs];
        private readonly HashSet<long> _inFlightKeys = new HashSet<long>(MaxInFlightAsyncJobs);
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
        private int _lastDensityQuantized = 20;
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
            _lastVisibleHash = 0UL;
        }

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
            for (int i = 0; i < MaxInFlightAsyncJobs; i++)
            {
                _asyncSlots[i] = new TerrainV6CameraGrassAsyncSlot();
            }

            _activeStreamerCount++;
            TerrainEcologySharedParams.IsCameraGrassStreamerActive = true;
            EnsureSharedWindNoiseTexture();
        }

        private static readonly float[] GradCos16 = InitGradTable(useSin: false);
        private static readonly float[] GradSin16 = InitGradTable(useSin: true);

        private static float[] InitGradTable(bool useSin)
        {
            var arr = new float[16];
            for (int i = 0; i < 16; i++)
            {
                float a = i * (Mathf.PI * 2f / 16f);
                arr[i] = useSin ? Mathf.Sin(a) : Mathf.Cos(a);
            }
            return arr;
        }

        private static void EnsureSharedWindNoiseTexture()
        {
            if (_sharedWindNoiseTex == null)
            {
                const int size = 256;
                var tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: false, linear: true)
                {
                    name = "TerrainV6_SharedGrassWindNoise",
                    wrapMode = TextureWrapMode.Repeat,
                    filterMode = FilterMode.Bilinear,
                    anisoLevel = 0,
                    hideFlags = HideFlags.DontSave,
                };

                var rBuf = new float[size * size];
                var gBuf = new float[size * size];
                var bBuf = new float[size * size];
                var warpedFlow = new float[size * size];
                var pixels = new Color32[size * size];

                float rMin = float.MaxValue, rMax = float.MinValue;
                float gMin = float.MaxValue, gMax = float.MinValue;
                float bMin = float.MaxValue, bMax = float.MinValue;

                for (int y = 0; y < size; y++)
                {
                    float v = (y + 0.5f) / size;
                    int row = y * size;
                    for (int x = 0; x < size; x++)
                    {
                        float u = (x + 0.5f) / size;
                        int idx = row + x;
                        // 多八度整数矩阵旋转周期 2D 梯度噪声（零轴对齐晶格、严格周期无缝）
                        float rv = 0.60f * PeriodicGradNoiseRotated(u, v, 6, 2, 1013) + 0.40f * PeriodicGradNoiseRotated(u, v, 9, -7, 1021);
                        float gv = 0.60f * PeriodicGradNoiseRotated(u, v, 5, -3, 1019) + 0.40f * PeriodicGradNoiseRotated(u, v, 8, 7, 1033);
                        float bv = 0.65f * PeriodicGradNoiseRotated(u, v, 11, 5, 1031) + 0.35f * PeriodicGradNoiseRotated(u, v, 15, -11, 1049);
                        rBuf[idx] = rv;
                        gBuf[idx] = gv;
                        bBuf[idx] = bv;
                        if (rv < rMin) rMin = rv; if (rv > rMax) rMax = rv;
                        if (gv < gMin) gMin = gv; if (gv > gMax) gMax = gv;
                        if (bv < bMin) bMin = bv; if (bv > bMax) bMax = bv;
                    }
                }

                float rInv = 1f / Mathf.Max(rMax - rMin, 1e-5f);
                float gInv = 1f / Mathf.Max(gMax - gMin, 1e-5f);
                float bInv = 1f / Mathf.Max(bMax - bMin, 1e-5f);
                for (int i = 0; i < rBuf.Length; i++)
                {
                    rBuf[i] = Mathf.Clamp01((rBuf[i] - rMin) * rInv);
                    gBuf[i] = Mathf.Clamp01((gBuf[i] - gMin) * gInv);
                    bBuf[i] = Mathf.Clamp01((bBuf[i] - bMin) * bInv);
                }

                // 先用 (gBuf-0.5, rBuf-0.5) 对 rBuf 做一次周期双线性域扭曲，拉弯流场彻底打散任何残留方向感
                for (int y = 0; y < size; y++)
                {
                    float v = (y + 0.5f) / size;
                    int row = y * size;
                    for (int x = 0; x < size; x++)
                    {
                        float u = (x + 0.5f) / size;
                        int idx = row + x;
                        float wu = u + (gBuf[idx] - 0.5f) * 0.14f;
                        float wv = v + (rBuf[idx] - 0.5f) * 0.14f;
                        warpedFlow[idx] = SamplePeriodicBilinear(rBuf, size, wu, wv);
                    }
                }

                // A 通道存扭曲流场的大步长(step=8)方向散度，饱和映射至 [0,1] 呈现柔和连绵亮脊/暗缝
                const int step = 8;
                for (int y = 0; y < size; y++)
                {
                    int row = y * size;
                    int rowU = ((y + step) & (size - 1)) * size;
                    int rowD = ((y - step + size) & (size - 1)) * size;
                    for (int x = 0; x < size; x++)
                    {
                        int xR = (x + step) & (size - 1);
                        int xL = (x - step + size) & (size - 1);
                        int idx = row + x;

                        float angL = (warpedFlow[row + xL] * 2f - 1f) * 1.0123f;
                        float angR = (warpedFlow[row + xR] * 2f - 1f) * 1.0123f;
                        float angD = (warpedFlow[rowD + x] * 2f - 1f) * 1.0123f;
                        float angU = (warpedFlow[rowU + x] * 2f - 1f) * 1.0123f;

                        float conv = -((Mathf.Cos(angR) - Mathf.Cos(angL)) + (Mathf.Sin(angU) - Mathf.Sin(angD))) * 3.05f;
                        float satConv = Mathf.Clamp(conv / (1.0f + Mathf.Abs(conv) * 0.30f), -1.0f, 1.0f);
                        float ridge = satConv * 0.5f + 0.5f;
                        pixels[idx] = new Color32(
                            (byte)Mathf.Clamp(Mathf.RoundToInt(rBuf[idx] * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(gBuf[idx] * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(bBuf[idx] * 255f), 0, 255),
                            (byte)Mathf.Clamp(Mathf.RoundToInt(ridge * 255f), 0, 255));
                    }
                }

                tex.SetPixels32(pixels);
                tex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
                _sharedWindNoiseTex = tex;
            }

            Shader.SetGlobalTexture(PropGrassWindNoiseTex, _sharedWindNoiseTex);
            Shader.SetGlobalFloat(PropGrassWindNoiseReady, 1.0f);
        }

        private static void ReleaseSharedWindNoiseTexture()
        {
            Shader.SetGlobalFloat(PropGrassWindNoiseReady, 0.0f);
            Shader.SetGlobalTexture(PropGrassWindNoiseTex, null);
            if (_sharedWindNoiseTex != null)
            {
                if (Application.isPlaying) UnityEngine.Object.Destroy(_sharedWindNoiseTex);
                else UnityEngine.Object.DestroyImmediate(_sharedWindNoiseTex);
                _sharedWindNoiseTex = null;
            }
        }

        private static float SamplePeriodicBilinear(float[] buf, int size, float u, float v)
        {
            int mask = size - 1;
            float px = u * size - 0.5f;
            float py = v * size - 0.5f;
            int x0 = Mathf.FloorToInt(px);
            int y0 = Mathf.FloorToInt(py);
            float fx = px - x0;
            float fy = py - y0;
            int ix0 = x0 & mask;
            int ix1 = (x0 + 1) & mask;
            int iy0 = (y0 & mask) * size;
            int iy1 = ((y0 + 1) & mask) * size;
            float s0 = Mathf.Lerp(buf[iy0 + ix0], buf[iy0 + ix1], fx);
            float s1 = Mathf.Lerp(buf[iy1 + ix0], buf[iy1 + ix1], fx);
            return Mathf.Lerp(s0, s1, fy);
        }

        private static float QuinticFade(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);

        private static float RotGradDot(int ix, int iy, float dx, float dy, int a, int b, int periodN, int seed)
        {
            int rx = ((a * ix - b * iy) % periodN + periodN) % periodN;
            int ry = ((b * ix + a * iy) % periodN + periodN) % periodN;
            unchecked
            {
                uint h = (uint)(rx * 374761393 + ry * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                int g = (int)(h & 15u);
                return GradCos16[g] * dx + GradSin16[g] * dy;
            }
        }

        private static float PeriodicGradNoiseRotated(float u, float v, int a, int b, int seed)
        {
            int periodN = a * a + b * b;
            float px = a * u + b * v;
            float py = -b * u + a * v;
            int x0 = Mathf.FloorToInt(px);
            int y0 = Mathf.FloorToInt(py);
            float fx = px - x0;
            float fy = py - y0;
            float ux = QuinticFade(fx);
            float uy = QuinticFade(fy);

            float d00 = RotGradDot(x0, y0, fx, fy, a, b, periodN, seed);
            float d10 = RotGradDot(x0 + 1, y0, fx - 1f, fy, a, b, periodN, seed);
            float d01 = RotGradDot(x0, y0 + 1, fx, fy - 1f, a, b, periodN, seed);
            float d11 = RotGradDot(x0 + 1, y0 + 1, fx - 1f, fy - 1f, a, b, periodN, seed);
            return Mathf.Lerp(Mathf.Lerp(d00, d10, ux), Mathf.Lerp(d01, d11, ux), uy);
        }

        public void InvalidateAllTiles()
        {
            CancelAllAsync();
            foreach (var kv in _cache)
            {
                _tilePool.Push(kv.Value);
            }
            _cache.Clear();
            _lastVisibleHash = 0UL;
            _forceReupload = true;
        }

        private void CancelAllAsync()
        {
            for (int i = 0; i < _asyncSlots.Length; i++)
            {
                _asyncSlots[i]?.CompleteAndCancel();
            }
            _inFlightKeys.Clear();
        }

        private int HarvestCompletedAsync(bool forceComplete)
        {
            int harvested = 0;
            for (int i = 0; i < _asyncSlots.Length; i++)
            {
                TerrainV6CameraGrassAsyncSlot slot = _asyncSlots[i];
                if (slot == null || !slot.InFlight) continue;
                if (!forceComplete && !slot.IsReady) continue;
                CachedTile tile = AcquireTile();
                if (slot.TryCompleteManaged(tile.Meadow, tile.WildWheat, tile.RiparianSedge, tile.Wildflower, tile.Counts, forceComplete))
                {
                    _inFlightKeys.Remove(slot.Key);
                    tile.Key = slot.Key;
                    tile.TileX = slot.TileX;
                    tile.TileZ = slot.TileZ;
                    tile.RingTier = slot.RingTier;
                    tile.LastUsedFrame = _frameTick;
                    if (_cache.TryGetValue(slot.Key, out CachedTile oldTile))
                    {
                        _tilePool.Push(oldTile);
                    }
                    _cache[slot.Key] = tile;
                    harvested++;
                }
                else
                {
                    _tilePool.Push(tile);
                }
            }
            return harvested;
        }

        private TerrainV6CameraGrassAsyncSlot FindFreeAsyncSlot()
        {
            for (int i = 0; i < _asyncSlots.Length; i++)
            {
                if (_asyncSlots[i] != null && !_asyncSlots[i].InFlight) return _asyncSlots[i];
            }
            return null;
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

            // 统一五档高度缩放总线契约（IsValid == false 时回退原正交门禁，保障离线单测 100% 兼容）
            TerrainV6ZoomLodSnapshot zoom = TerrainV6ZoomLodBus.Current;
            bool hasZoom = zoom.IsValid;
            float effDensity = 1.0f;
            if (hasZoom)
            {
                // 视觉渐稀压低融地由 Shader 按确定性哈希逐根平滑完成；CPU 仅在视觉完全隐没后静默停发（保留 _cache LRU 缓存，回落 0 重建）
                effDensity = Mathf.Clamp(zoom.AdaptiveBudgetScale, 0.25f, 1.0f);
                if (zoom.GrassDisabled)
                {
                    CancelAllAsync();
                    for (int i = 0; i < BucketCount; i++) _buckets[i].ActiveCount = 0;
                    _forceReupload = true;
                    _lastVisibleHash = 0UL;
                    LastVisibleTileCount = 0;
                    LastCacheRebuiltCount = 0;
                    LastBuildMs = (Time.realtimeSinceStartupAsDouble - t0) * 1000.0;
                    return;
                }
            }
            else if (cam.orthographic && cam.orthographicSize > 38f)
            {
                // 兼容未启动 ZoomLodController 的旧正交路径
                CancelAllAsync();
                for (int i = 0; i < BucketCount; i++) _buckets[i].ActiveCount = 0;
                _forceReupload = true;
                _lastVisibleHash = 0UL;
                LastVisibleTileCount = 0;
                LastCacheRebuiltCount = 0;
                LastBuildMs = (Time.realtimeSinceStartupAsDouble - t0) * 1000.0;
                return;
            }

            // 优先收割已完成的异步 Burst 瓦片（buildAllImmediate 时强制收齐防并发访问）
            int harvested = HarvestCompletedAsync(forceComplete: buildAllImmediate);

            float r0 = eco.GrassRing0RadiusM;
            float r1 = eco.GrassRing1RadiusM;
            float r2 = Mathf.Max(r1 + 36f, 118f);
            // 中高俯视将 Ring0 半径扩至 56m，消除屏幕中部 16m 草瓦片 Ring0 -> Ring1 直角硬切阶梯
            if (hasZoom && zoom.AltitudeAGL >= 28f)
            {
                r0 = Mathf.Max(r0, 56f);
            }

            // 视锥裁剪参数（兼容透视 6 平面、正交视口 AABB 与 ZoomLod 地面梯形投影）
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

            // 扫描覆盖最大草海半径 r2 的世界对齐 16x16m 瓦片（有地面梯形时直接收缩包围盒）
            float scanMinX = focusWorldPos.x - r2;
            float scanMaxX = focusWorldPos.x + r2;
            float scanMinZ = focusWorldPos.z - r2;
            float scanMaxZ = focusWorldPos.z + r2;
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
            int rebuilt = harvested;
            int scheduled = 0;
            int maxRebuild = buildAllImmediate ? 128 : MaxRebuildsPerFrame;
            bool freezeNewTiles = hasZoom && zoom.IsFastZooming && !buildAllImmediate;
            float baseGroundY = focusWorldPos.y;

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
                    float distXZ = Mathf.Sqrt(dx * dx + dz * dz);
                    if (distXZ > r2 + TileSizeM * 0.75f) continue;

                    // 地面视锥梯形严格裁剪（砍掉俯视 60%~75% 视野外废草瓦片！）
                    if (useTrapezoid && !zoom.IntersectsAabbXZ(
                        tileMinX + _originOffset.x,
                        tileMinZ + _originOffset.z,
                        tileMinX + TileSizeM + _originOffset.x,
                        tileMinZ + TileSizeM + _originOffset.z))
                    {
                        continue;
                    }

                    // 瓦片包围盒视锥 6 平面严格裁剪（0 视锥外废草；球面模式下先投影瓦片中心防误裁）
                    Vector3 tileCenterWS = _sphereProjectionEnabled
                        ? ToVector3(PlanetSphereMath.FlatToSpherePos(tileCx + _originOffset.x, baseGroundY + 1.5f, tileCz + _originOffset.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM)) + viewOriginOffset
                        : new Vector3(tileCx + _originOffset.x + viewOriginOffset.x, baseGroundY + 1.5f + viewOriginOffset.y, tileCz + _originOffset.z + viewOriginOffset.z);
                    Bounds tileBounds = new Bounds(
                        tileCenterWS,
                        _sphereProjectionEnabled
                            ? new Vector3(TileSizeM * 1.5f, TileSizeM * 1.5f, TileSizeM * 1.5f)
                            : new Vector3(TileSizeM + 2.5f, 18.0f, TileSizeM + 2.5f));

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

                    // 平滑保持原环层级（淡出期间由 Shader 按确定性哈希逐根渐稀压低融地，消除硬阶梯跳环突变）
                    if (!hasZoom && useOrthoBox && cam.orthographicSize > 24f && ringTier == 0)
                    {
                        ringTier = 1;
                    }

                    long key = PackTileKey(tx, tz, ringTier);
                    if (!_cache.TryGetValue(key, out CachedTile tile))
                    {
                        if (buildAllImmediate)
                        {
                            tile = AcquireTile();
                            tile.Key = key;
                            tile.TileX = tx;
                            tile.TileZ = tz;
                            tile.RingTier = ringTier;
                            BuildTileBurst(plan, in eco, tile);
                            _cache[key] = tile;
                            rebuilt++;
                        }
                        else
                        {
                            if (!freezeNewTiles && scheduled < maxRebuild && !_inFlightKeys.Contains(key))
                            {
                                TerrainV6CameraGrassAsyncSlot slot = FindFreeAsyncSlot();
                                if (slot != null)
                                {
                                    slot.BeginSchedule(plan, in eco, _originOffset, tx, tz, ringTier, key);
                                    if (slot.InFlight)
                                    {
                                        _inFlightKeys.Add(key);
                                        scheduled++;
                                    }
                                }
                            }
                            // 异步构建中或快速缩放冻结时暂借已有高一档缓存防闪烁
                            long fallbackKey = PackTileKey(tx, tz, (byte)Mathf.Min(2, ringTier + 1));
                            if (_cache.TryGetValue(fallbackKey, out CachedTile fbTile))
                            {
                                fbTile.LastUsedFrame = _frameTick;
                                _visibleTiles.Add(fbTile);
                                visibleHash = (visibleHash ^ unchecked((ulong)fallbackKey)) * 1099511628211UL;
                            }
                            continue;
                        }
                    }

                    tile.LastUsedFrame = _frameTick;
                    _visibleTiles.Add(tile);
                    visibleHash = (visibleHash ^ unchecked((ulong)key)) * 1099511628211UL;
                }
            }

            EvictLruIfNeeded();
            LastVisibleTileCount = _visibleTiles.Count;
            LastCacheRebuiltCount = rebuilt;

            // 仅当可见瓦片集合、密度档位变化或参数更新时重传 GPU 缓冲（静止相机 0 GPU 上传！）
            int densityQuantized = Mathf.RoundToInt(effDensity * 20f);
            if (_forceReupload || harvested > 0 || (buildAllImmediate && rebuilt > 0) || visibleHash != _lastVisibleHash || densityQuantized != _lastDensityQuantized)
            {
                _lastVisibleHash = visibleHash;
                _lastDensityQuantized = densityQuantized;
                _forceReupload = false;
                UploadVisibleBuckets(focusWorldPos + viewOriginOffset, r2 + 24f, effDensity);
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

        private void UploadVisibleBuckets(Vector3 worldCenter, float boundsRadius, float effDensity)
        {
            Material grassMat = ResolveGrassMaterial();
            if (grassMat == null) return;

            Vector3 boundsCenter = _sphereProjectionEnabled
                ? ToVector3(PlanetSphereMath.FlatToSpherePos(worldCenter.x - _lastViewOriginOffset.x, worldCenter.y - _lastViewOriginOffset.y, worldCenter.z - _lastViewOriginOffset.z, _sphereCoreX, _sphereCoreZ, _sphereRadiusM)) + _lastViewOriginOffset
                : worldCenter;
            float boundsExtent = _sphereProjectionEnabled ? Mathf.Max(boundsRadius * 2f + 128f, 256f) : boundsRadius * 2f;
            Bounds drawBounds = new Bounds(boundsCenter, new Vector3(boundsExtent, _sphereProjectionEnabled ? boundsExtent : 96f, boundsExtent));
            for (int i = 0; i < BucketCount; i++) _bucketCounts[i] = 0;
            float dScale = Mathf.Clamp01(effDensity);

            for (int i = 0; i < _visibleTiles.Count; i++)
            {
                CachedTile t = _visibleTiles[i];
                int meadowBucket = t.RingTier == 0 ? 0 : (t.RingTier == 1 ? 1 : 2);
                int mLen = t.Counts[0];
                _bucketCounts[meadowBucket] += dScale >= 0.995f ? mLen : Mathf.RoundToInt(mLen * dScale);
                _bucketCounts[3] += dScale >= 0.995f ? t.Counts[1] : Mathf.RoundToInt(t.Counts[1] * dScale);
                _bucketCounts[4] += dScale >= 0.995f ? t.Counts[2] : Mathf.RoundToInt(t.Counts[2] * dScale);
                _bucketCounts[5] += dScale >= 0.995f ? t.Counts[3] : Mathf.RoundToInt(t.Counts[3] * dScale);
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
                    // R2 黄金比例准随机序列支持前缀均匀截断，缩放密度零斑块/零游泳！
                    int scaledLen = dScale >= 0.995f ? len : Mathf.Clamp(Mathf.RoundToInt(len * dScale), 0, len);
                    if (scaledLen <= 0) continue;
                    int toCopy = Mathf.Min(scaledLen, cap - cursor);
                    Array.Copy(src, 0, dst, cursor, toCopy);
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
                ReleaseSharedWindNoiseTexture();
            }

            CancelAllAsync();
            for (int i = 0; i < _asyncSlots.Length; i++)
            {
                _asyncSlots[i]?.Dispose();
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
