using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GenV6 区块池化渲染器与多桶 GPU 间接实例化管线：
    /// - 0 逐块 Texture2D、0 CombineMeshes、0 MeshCollider、稳态 0 B/帧 GC；
    /// - 400 片 34x34 控制图 Texture2DArray 池 + 顶点 TEXCOORD0.z 传切片（0 MPB 保 SRP Batcher）；
    /// - 固定池化 IndirectMeshBucket[24]：统一以 32B GraphicsBuffer + Graphics.RenderMeshIndirect 提交
    ///   断崖 Trim / 废墟印章 / 贴地印花 Decal / 生态与崖脚散点，共享材质多桶独立绑定不串缓冲。
    /// </summary>
    public sealed class TerrainV6ChunkRenderer : IDisposable
    {
        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");
        private static readonly int PropViewOriginOffset = Shader.PropertyToID("_TerrainViewOriginOffset");
        private static readonly int PropCloudNoiseTex = Shader.PropertyToID("_TerrainCloudNoiseTex");
        private static readonly int PropCloudNoiseReady = Shader.PropertyToID("_TerrainCloudNoiseReady");
        private const string IndirectKeyword = "_TERRAIN_INDIRECT_BUFFER";

        public const string GroundShaderName = "BinGames/Terrain/PlanetGroundV6";
        public const string WaterShaderName = "BinGames/Terrain/PlanetWaterV6";
        public const string PropIndirectShaderName = "BinGames/Terrain/PlanetPropIndirectV6";
        public const string DecalShaderName = "BinGames/Terrain/PlanetDecalV6";

        public const int MaxIndirectInstances = 32768;
        public const int MaxIndirectBuckets = 40;
        private const int DefaultBucketInitialCapacity = 256;

        public sealed class RenderSlot
        {
            public long ChunkKey;
            public int ChunkX;
            public int ChunkY;
            public int ControlSlice = -1;
            public byte LodLevel;
            public GameObject RootGo;
            public Mesh GroundMesh;
            public MeshFilter GroundFilter;
            public MeshRenderer GroundRenderer;
            public GameObject WaterGo;
            public Mesh WaterMesh;
            public MeshFilter WaterFilter;
            public MeshRenderer WaterRenderer;
            public bool HasWater;
            public readonly List<Matrix4x4> PrimaryRockLocal = new List<Matrix4x4>(16);
            public readonly List<Matrix4x4> VariantRockLocal = new List<Matrix4x4>(16);
        }

        private sealed class IndirectMeshBucket : IDisposable
        {
            public GraphicsBuffer InstanceBuffer;
            public GraphicsBuffer IndirectArgsBuffer;
            public int InstanceCapacity;
            public readonly uint[] IndirectArgs = { 0u, 0u, 0u, 0u, 0u };
            public readonly MaterialPropertyBlock Mpb = new MaterialPropertyBlock();
            public int ActiveCount;
            public Mesh Mesh;
            public Material Material;
            public Bounds Bounds = new Bounds(Vector3.zero, new Vector3(4096f, 128f, 4096f));
            public ShadowCastingMode ShadowMode = ShadowCastingMode.On;
            public bool ReceiveShadows = true;

            public void EnsureBuffers(int requiredCount)
            {
                int targetCap = Mathf.Clamp(Mathf.NextPowerOfTwo(Mathf.Max(requiredCount, DefaultBucketInitialCapacity)),
                    DefaultBucketInitialCapacity, MaxIndirectInstances);
                if (InstanceBuffer == null || InstanceCapacity < targetCap)
                {
                    InstanceBuffer?.Release();
                    InstanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, targetCap, 32);
                    InstanceCapacity = targetCap;
                    Mpb.SetBuffer(PropPropInstances, InstanceBuffer);
                }
                if (IndirectArgsBuffer == null)
                {
                    IndirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
                }
            }

            public void Clear()
            {
                ActiveCount = 0;
            }

            public void Dispose()
            {
                ActiveCount = 0;
                Mesh = null;
                Material = null;
                InstanceBuffer?.Release();
                InstanceBuffer = null;
                InstanceCapacity = 0;
                IndirectArgsBuffer?.Release();
                IndirectArgsBuffer = null;
            }
        }

        private readonly Transform _parent;
        private readonly TerrainV6ControlTexPool _controlPool;
        private readonly TerrainV6PaletteBinder _paletteBinder;
        private readonly Dictionary<long, RenderSlot> _active = new Dictionary<long, RenderSlot>();
        private readonly Stack<RenderSlot> _pool = new Stack<RenderSlot>();
        private readonly IndirectMeshBucket[] _buckets = new IndirectMeshBucket[MaxIndirectBuckets];

        private Material _ownedGroundMat;
        private Material _ownedWaterMat;
        private Material _activeGroundMat;
        private Material _activeWaterMat;
        private Texture2D _cloudNoiseTex;
        private ITerrainVisualTheme _theme;
        private string _planetId = "earth";
        private bool _whiteTideRevealed;
        private Vector3 _viewOriginOffset;
        private bool _disposed;

        // 现成细节贴图与悬崖 3D 岩石实例化资源（向后兼容旧链路）
        private Texture _detailSoilTex;
        private Texture _detailSoilNormal;
        private Texture _detailCliffTex;
        private Mesh _legacyRockMesh;
        private Mesh _legacyRockVariantMesh;
        private Material _legacyRockMaterial;
        private readonly Matrix4x4[] _rockBatchScratch = new Matrix4x4[1023];

        /// <summary>区块原点相对格心整数坐标的全局对齐偏移（与现网格角 ±0.5m 及地表基准略低于 y=0 对齐）。</summary>
        public Vector3 OriginOffset { get; set; } = new Vector3(-0.5f, -0.04f, -0.5f);
        public Vector3 ViewOriginOffset => _viewOriginOffset;

        public int ActiveChunkCount => _active.Count;
        public int ActivePropCount => _buckets[0].ActiveCount;
        public int ActiveBucketCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < MaxIndirectBuckets; i++)
                {
                    if (_buckets[i].ActiveCount > 0 && _buckets[i].Mesh != null && _buckets[i].Material != null) n++;
                }
                return n;
            }
        }
        public int TotalActiveBucketInstances
        {
            get
            {
                int sum = 0;
                for (int i = 0; i < MaxIndirectBuckets; i++) sum += _buckets[i].ActiveCount;
                return sum;
            }
        }
        public TerrainV6ControlTexPool ControlPool => _controlPool;
        public Material ActiveGroundMaterial => _activeGroundMat;
        public Material ActiveWaterMaterial => _activeWaterMat;
        public string GroundShaderNameLoaded => _activeGroundMat != null && _activeGroundMat.shader != null ? _activeGroundMat.shader.name : string.Empty;
        public string WaterShaderNameLoaded => _activeWaterMat != null && _activeWaterMat.shader != null ? _activeWaterMat.shader.name : string.Empty;

        public TerrainV6ChunkRenderer(Transform parent, int controlPoolCapacity = TerrainV6ControlTexPool.DefaultSliceCapacity)
        {
            _parent = parent;
            _controlPool = new TerrainV6ControlTexPool(controlPoolCapacity);
            _paletteBinder = new TerrainV6PaletteBinder();
            for (int i = 0; i < MaxIndirectBuckets; i++)
            {
                _buckets[i] = new IndirectMeshBucket();
            }
            Shader.SetGlobalVector(PropViewOriginOffset, Vector4.zero);
            EnsureSharedCloudNoiseTexture();
            EnsureSharedMaterials();
        }

        private void EnsureSharedCloudNoiseTexture()
        {
            if (_cloudNoiseTex != null) return;
            const int size = 256;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false, true)
            {
                name = "TerrainV6_SharedCloudNoise",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 0,
                hideFlags = HideFlags.DontSave,
            };

            int total = size * size;
            var rawR = new float[total];
            var rawG = new float[total];
            var rawB = new float[total];
            float minR = float.MaxValue, maxR = float.MinValue;
            float minG = float.MaxValue, maxG = float.MinValue;
            float minB = float.MaxValue, maxB = float.MinValue;

            for (int y = 0; y < size; y++)
            {
                float v = y / (float)size;
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    float u = x / (float)size;
                    int idx = row + x;

                    // R: 4 八度域扭曲不规则絮状积云主体
                    float wx = SamplePeriodicFbm(u, v, 4, 2, 11) - 0.5f;
                    float wy = SamplePeriodicFbm(u, v, 4, 2, 23) - 0.5f;
                    float rVal = SamplePeriodicFbm(u + wx * 0.26f, v + wy * 0.22f, 4, 4, 37);

                    // G: 3 八度正交域扭曲撕裂边缘细节
                    float gx = SamplePeriodicFbm(u, v, 4, 2, 71) - 0.5f;
                    float gy = SamplePeriodicFbm(u, v, 4, 2, 97) - 0.5f;
                    float gVal = SamplePeriodicFbm(u + gx * 0.24f, v - gy * 0.16f, 8, 3, 113);

                    // B: 2 八度大尺度稀疏晴空包络
                    float bVal = SamplePeriodicFbm(u + wy * 0.18f, v - wx * 0.14f, 2, 2, 151);

                    rawR[idx] = rVal;
                    rawG[idx] = gVal;
                    rawB[idx] = bVal;
                    if (rVal < minR) minR = rVal; if (rVal > maxR) maxR = rVal;
                    if (gVal < minG) minG = gVal; if (gVal > maxG) maxG = gVal;
                    if (bVal < minB) minB = bVal; if (bVal > maxB) maxB = bVal;
                }
            }

            float invR = 1f / Mathf.Max(maxR - minR, 1e-5f);
            float invG = 1f / Mathf.Max(maxG - minG, 1e-5f);
            float invB = 1f / Mathf.Max(maxB - minB, 1e-5f);
            var px = new Color32[total];
            for (int i = 0; i < total; i++)
            {
                byte r = (byte)Mathf.Clamp(Mathf.RoundToInt((rawR[i] - minR) * invR * 255f), 0, 255);
                byte g = (byte)Mathf.Clamp(Mathf.RoundToInt((rawG[i] - minG) * invG * 255f), 0, 255);
                byte b = (byte)Mathf.Clamp(Mathf.RoundToInt((rawB[i] - minB) * invB * 255f), 0, 255);
                px[i] = new Color32(r, g, b, 255);
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            _cloudNoiseTex = tex;
            Shader.SetGlobalTexture(PropCloudNoiseTex, _cloudNoiseTex);
            Shader.SetGlobalFloat(PropCloudNoiseReady, 1.0f);
        }

        private static float SamplePeriodicFbm(float u, float v, int basePeriod, int octaves, int seed)
        {
            float amp = 0.5f;
            int freq = basePeriod;
            float sum = 0f;
            float weightSum = 0f;
            for (int i = 0; i < octaves; i++)
            {
                sum += SamplePeriodicValueNoise(u * freq, v * freq, freq, seed + i * 31) * amp;
                weightSum += amp;
                amp *= 0.5f;
                freq *= 2;
            }
            return sum / weightSum;
        }

        private static float SamplePeriodicValueNoise(float x, float y, int period, int seed)
        {
            int ix = Mathf.FloorToInt(x);
            int iy = Mathf.FloorToInt(y);
            float fx = x - ix;
            float fy = y - iy;
            float ux = fx * fx * (3f - 2f * fx);
            float uy = fy * fy * (3f - 2f * fy);
            int x0 = ((ix % period) + period) % period;
            int y0 = ((iy % period) + period) % period;
            int x1 = (x0 + 1) % period;
            int y1 = (y0 + 1) % period;
            float a = PeriodicIntHash(x0, y0, seed);
            float b = PeriodicIntHash(x1, y0, seed);
            float c = PeriodicIntHash(x0, y1, seed);
            float d = PeriodicIntHash(x1, y1, seed);
            return Mathf.Lerp(Mathf.Lerp(a, b, ux), Mathf.Lerp(c, d, ux), uy);
        }

        private static float PeriodicIntHash(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) * (1f / 16777215f);
            }
        }

        public void ApplyVisualTheme(string planetId, ITerrainVisualTheme theme, bool whiteTideRevealed)
        {
            if (_disposed) return;
            _planetId = string.IsNullOrEmpty(planetId) ? "earth" : planetId;
            _theme = theme;
            _whiteTideRevealed = whiteTideRevealed;

            EnsureSharedMaterials();
            GroundSplatRuntimeData splat = theme != null ? theme.GroundSplat : default;
            _activeGroundMat = splat.GroundMaterial != null ? splat.GroundMaterial : _ownedGroundMat;
            _activeWaterMat = splat.WaterMaterial != null ? splat.WaterMaterial : _ownedWaterMat;

            _paletteBinder.BindToMaterials(_activeGroundMat, _controlPool.ControlArray, _controlPool.BlendArray, theme, _planetId, _whiteTideRevealed);
            if (_detailSoilTex != null || _detailCliffTex != null)
            {
                _paletteBinder.BindLegacyDetailTextures(_activeGroundMat, _detailSoilTex, _detailSoilNormal, _detailCliffTex);
            }

            foreach (var kv in _active)
            {
                RenderSlot slot = kv.Value;
                if (slot.GroundRenderer != null && _activeGroundMat != null)
                {
                    slot.GroundRenderer.sharedMaterial = _activeGroundMat;
                    ApplyChunkControlProperty(slot);
                }
                if (slot.WaterRenderer != null && _activeWaterMat != null)
                {
                    slot.WaterRenderer.sharedMaterial = _activeWaterMat;
                }
            }
        }

        public RenderSlot AcquireOrUpdateSlot(
            long chunkKey,
            int cx,
            int cy,
            byte lodLevel,
            Color32[] controlPixels34,
            out Mesh groundMesh,
            out Mesh waterMesh)
        {
            return AcquireOrUpdateSlot(chunkKey, cx, cy, lodLevel, controlPixels34, null, out groundMesh, out waterMesh);
        }

        public RenderSlot AcquireOrUpdateSlot(
            long chunkKey,
            int cx,
            int cy,
            byte lodLevel,
            Color32[] controlPixels34,
            Color32[] blendPixels34,
            out Mesh groundMesh,
            out Mesh waterMesh)
        {
            if (!_active.TryGetValue(chunkKey, out RenderSlot slot))
            {
                slot = PopOrCreateSlot();
                slot.ChunkKey = chunkKey;
                slot.ChunkX = cx;
                slot.ChunkY = cy;
                _active[chunkKey] = slot;
            }

            slot.LodLevel = lodLevel;
            if (slot.RootGo != null)
            {
                slot.RootGo.name = $"TerrainV6_{cx}_{cy}_LOD{lodLevel}";
                slot.RootGo.transform.localPosition = new Vector3(cx * 32f + OriginOffset.x, OriginOffset.y, cy * 32f + OriginOffset.z);
                if (!slot.RootGo.activeSelf) slot.RootGo.SetActive(true);
            }

            if (_controlPool.TryAcquireOrUpdate(chunkKey, controlPixels34, blendPixels34, out int slice))
            {
                slot.ControlSlice = slice;
            }

            ApplyChunkControlProperty(slot);
            groundMesh = slot.GroundMesh;
            waterMesh = slot.WaterMesh;
            return slot;
        }

        /// <summary>开启控制图池批上传作用域（与 FlushControlBatch 成对使用，每帧最多触发 1 次 Texture2DArray.Apply）。</summary>
        public void BeginControlBatch() => _controlPool.BeginBatch();

        /// <summary>提交本帧所有已变更切片的控制图与权重图至 GPU。</summary>
        public void FlushControlBatch() => _controlPool.FlushDirty();

        public void SetSlotWaterVisible(RenderSlot slot, bool visible)
        {
            if (slot == null) return;
            slot.HasWater = visible;
            if (slot.WaterGo != null && slot.WaterGo.activeSelf != visible)
            {
                slot.WaterGo.SetActive(visible);
            }
        }

        /// <summary>按区块是否含陡崖/高地障碍动态切换地表投射阴影（平地纯平面免除冗余 ShadowCaster Pass）。</summary>
        public void SetSlotGroundShadowCasting(RenderSlot slot, bool castShadows)
        {
            if (slot?.GroundRenderer == null) return;
            ShadowCastingMode want = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            if (slot.GroundRenderer.shadowCastingMode != want)
            {
                slot.GroundRenderer.shadowCastingMode = want;
            }
        }

        public void ReleaseSlot(long chunkKey)
        {
            if (!_active.TryGetValue(chunkKey, out RenderSlot slot)) return;
            _active.Remove(chunkKey);
            _controlPool.Release(chunkKey);
            slot.PrimaryRockLocal.Clear();
            slot.VariantRockLocal.Clear();
            if (slot.RootGo != null) slot.RootGo.SetActive(false);
            _pool.Push(slot);
        }

        /// <summary>每帧 O(1) 同步浮动原点偏移至所有间接实例化 Shader（避免 ViewOrigin 漂移重传 GPU 缓冲）。</summary>
        public void SetViewOriginOffset(Vector3 viewOriginOffset)
        {
            _viewOriginOffset = viewOriginOffset;
            Shader.SetGlobalVector(PropViewOriginOffset, new Vector4(viewOriginOffset.x, viewOriginOffset.y, viewOriginOffset.z, 0f));
        }

        /// <summary>挂接现成地表/岩壁贴图及 3D 悬崖岩石资源（零 Collider GPU 实例化绘制）。</summary>
        public void SetLegacyDetailProfile(Texture soilTex, Texture soilNormal, Texture cliffTex, Mesh rockMesh, Mesh rockVariantMesh, Material propMat)
        {
            if (_disposed) return;
            _detailSoilTex = soilTex;
            _detailSoilNormal = soilNormal;
            _detailCliffTex = cliffTex;
            _legacyRockMesh = rockMesh;
            _legacyRockVariantMesh = rockVariantMesh != null ? rockVariantMesh : rockMesh;
            _legacyRockMaterial = propMat;
            if (_legacyRockMaterial != null && !_legacyRockMaterial.enableInstancing)
            {
                _legacyRockMaterial.enableInstancing = true;
            }
            _paletteBinder.BindLegacyDetailTextures(_activeGroundMat, _detailSoilTex, _detailSoilNormal, _detailCliffTex);
        }

        public void SetSlotRocks(RenderSlot slot, List<Matrix4x4> primaryLocal, List<Matrix4x4> variantLocal)
        {
            if (slot == null) return;
            slot.PrimaryRockLocal.Clear();
            if (primaryLocal != null && primaryLocal.Count > 0) slot.PrimaryRockLocal.AddRange(primaryLocal);
            slot.VariantRockLocal.Clear();
            if (variantLocal != null && variantLocal.Count > 0) slot.VariantRockLocal.AddRange(variantLocal);
        }

        public void DrawInstancedRocks()
        {
            if (_disposed || _legacyRockMaterial == null || _legacyRockMesh == null || _active.Count == 0) return;
            Matrix4x4 parentMtx = _parent != null ? _parent.localToWorldMatrix : Matrix4x4.identity;
            DrawRockBatchList(parentMtx, _legacyRockMesh, useVariant: false);
            if (_legacyRockVariantMesh != null && _legacyRockVariantMesh != _legacyRockMesh)
            {
                DrawRockBatchList(parentMtx, _legacyRockVariantMesh, useVariant: true);
            }
        }

        private void DrawRockBatchList(Matrix4x4 parentMtx, Mesh mesh, bool useVariant)
        {
            int count = 0;
            foreach (var kv in _active)
            {
                List<Matrix4x4> list = useVariant ? kv.Value.VariantRockLocal : kv.Value.PrimaryRockLocal;
                for (int i = 0; i < list.Count; i++)
                {
                    _rockBatchScratch[count++] = parentMtx * list[i];
                    if (count == _rockBatchScratch.Length)
                    {
                        Graphics.DrawMeshInstanced(mesh, 0, _legacyRockMaterial, _rockBatchScratch, count, null, ShadowCastingMode.On, true);
                        count = 0;
                    }
                }
            }
            if (count > 0)
            {
                Graphics.DrawMeshInstanced(mesh, 0, _legacyRockMaterial, _rockBatchScratch, count, null, ShadowCastingMode.On, true);
            }
        }

        /// <summary>向指定池化间接桶（0..23）上传 32B 打包实例数组，稳态零托管 GC。</summary>
        public void UploadBucketInstances(
            int bucketIndex,
            byte[] packed32BInstances,
            int count,
            Mesh mesh,
            Material material,
            Bounds bounds,
            ShadowCastingMode shadowMode = ShadowCastingMode.On,
            bool receiveShadows = true)
        {
            if (_disposed || bucketIndex < 0 || bucketIndex >= MaxIndirectBuckets) return;
            IndirectMeshBucket b = _buckets[bucketIndex];
            int clamped = Mathf.Clamp(count, 0, MaxIndirectInstances);
            b.ActiveCount = clamped;
            b.Mesh = mesh;
            b.Material = material;
            b.Bounds = bounds;
            b.ShadowMode = shadowMode;
            b.ReceiveShadows = receiveShadows;

            if (clamped <= 0 || mesh == null || material == null || packed32BInstances == null)
            {
                b.ActiveCount = 0;
                return;
            }

            if (!material.IsKeywordEnabled(IndirectKeyword))
            {
                material.EnableKeyword(IndirectKeyword);
            }

            b.EnsureBuffers(clamped);
            int byteCount = Mathf.Min(clamped * 32, packed32BInstances.Length);
            b.InstanceBuffer.SetData(packed32BInstances, 0, 0, byteCount);
            b.Mpb.SetBuffer(PropPropInstances, b.InstanceBuffer);

            b.IndirectArgs[0] = mesh.GetIndexCount(0);
            b.IndirectArgs[1] = (uint)clamped;
            b.IndirectArgs[2] = mesh.GetIndexStart(0);
            b.IndirectArgs[3] = mesh.GetBaseVertex(0);
            b.IndirectArgs[4] = 0u;
            b.IndirectArgsBuffer.SetData(b.IndirectArgs);
        }

        /// <summary>确保指定间接桶已扩容至 requiredCapacity（增量拷贝前调用，避免扩容丢旧槽位）。</summary>
        public bool EnsureBucketCapacity(int bucketIndex, int requiredCapacity, Mesh mesh, Material material, Bounds bounds, ShadowCastingMode shadowMode, bool receiveShadows, out int currentCapacity)
        {
            currentCapacity = 0;
            if (_disposed || bucketIndex < 0 || bucketIndex >= MaxIndirectBuckets || mesh == null || material == null) return false;
            IndirectMeshBucket b = _buckets[bucketIndex];
            bool reallocated = b.InstanceBuffer == null || b.InstanceCapacity < Mathf.Min(requiredCapacity, MaxIndirectInstances);
            if (!material.IsKeywordEnabled(IndirectKeyword))
            {
                material.EnableKeyword(IndirectKeyword);
            }
            b.Mesh = mesh;
            b.Material = material;
            b.Bounds = bounds;
            b.ShadowMode = shadowMode;
            b.ReceiveShadows = receiveShadows;
            b.EnsureBuffers(requiredCapacity);
            currentCapacity = b.InstanceCapacity;
            return reallocated;
        }

        /// <summary>向指定池化间接桶增量写入一段 32B 实例子区间（消除单块变动重传整块 1MB 缓冲尖刺）。</summary>
        public void UploadBucketSubRange(
            int bucketIndex,
            byte[] srcBuffer,
            int srcByteOffset,
            int dstByteOffset,
            int byteCount,
            int highWaterInstanceCount,
            Mesh mesh,
            Material material,
            Bounds bounds,
            ShadowCastingMode shadowMode,
            bool receiveShadows,
            bool updateArgs = true)
        {
            if (_disposed || bucketIndex < 0 || bucketIndex >= MaxIndirectBuckets || mesh == null || material == null) return;
            IndirectMeshBucket b = _buckets[bucketIndex];
            b.Mesh = mesh;
            b.Material = material;
            b.Bounds = bounds;
            b.ShadowMode = shadowMode;
            b.ReceiveShadows = receiveShadows;

            if (byteCount > 0 && srcBuffer != null && b.InstanceBuffer != null)
            {
                b.InstanceBuffer.SetData(srcBuffer, srcByteOffset, dstByteOffset, byteCount);
            }

            if (updateArgs)
            {
                int clamped = Mathf.Clamp(highWaterInstanceCount, 0, b.InstanceCapacity);
                b.ActiveCount = clamped;
                if (clamped > 0 && b.IndirectArgsBuffer != null)
                {
                    b.IndirectArgs[0] = mesh.GetIndexCount(0);
                    b.IndirectArgs[1] = (uint)clamped;
                    b.IndirectArgs[2] = mesh.GetIndexStart(0);
                    b.IndirectArgs[3] = mesh.GetBaseVertex(0);
                    b.IndirectArgs[4] = 0u;
                    b.IndirectArgsBuffer.SetData(b.IndirectArgs);
                }
            }
        }

        public void SetBucketActiveInstanceCount(int bucketIndex, int highWaterInstanceCount, bool forceUploadArgs = false)
        {
            if (_disposed || bucketIndex < 0 || bucketIndex >= MaxIndirectBuckets) return;
            IndirectMeshBucket b = _buckets[bucketIndex];
            if (b.Mesh == null || b.IndirectArgsBuffer == null) return;
            int clamped = Mathf.Clamp(highWaterInstanceCount, 0, b.InstanceCapacity);
            if (!forceUploadArgs && b.ActiveCount == clamped) return;
            b.ActiveCount = clamped;
            if (clamped > 0)
            {
                b.IndirectArgs[0] = b.Mesh.GetIndexCount(0);
                b.IndirectArgs[1] = (uint)clamped;
                b.IndirectArgs[2] = b.Mesh.GetIndexStart(0);
                b.IndirectArgs[3] = b.Mesh.GetBaseVertex(0);
                b.IndirectArgs[4] = 0u;
                b.IndirectArgsBuffer.SetData(b.IndirectArgs);
            }
        }

        public void ClearBucket(int bucketIndex)
        {
            if (bucketIndex < 0 || bucketIndex >= MaxIndirectBuckets) return;
            _buckets[bucketIndex].Clear();
        }

        public void ClearAllBuckets()
        {
            for (int i = 0; i < MaxIndirectBuckets; i++)
            {
                _buckets[i].Clear();
            }
        }

        /// <summary>仅刷新所有活跃间接桶的视锥包围盒（零 GPU SetData 上传，适配相机/ViewOrigin 平移）。</summary>
        public void UpdateAllActiveBucketBounds(Bounds bounds)
        {
            if (_disposed) return;
            for (int i = 0; i < MaxIndirectBuckets; i++)
            {
                if (_buckets[i].ActiveCount > 0)
                {
                    _buckets[i].Bounds = bounds;
                }
            }
        }

        /// <summary>向后兼容单桶上传入口（直接映射到 Bucket 0）。</summary>
        public void UploadIndirectInstances(byte[] packed32BInstances, int count, Mesh propMesh, Material propMat, Bounds bounds)
        {
            UploadBucketInstances(0, packed32BInstances, count, propMesh, propMat, bounds, ShadowCastingMode.On, true);
        }

        /// <summary>每帧提交全部活跃间接合批桶（Trim / Landmark / Decal / Scatter），0 B/帧 GC。</summary>
        public void SubmitAllIndirectBuckets(Camera targetCamera = null)
        {
            if (_disposed) return;
            for (int i = 0; i < MaxIndirectBuckets; i++)
            {
                IndirectMeshBucket b = _buckets[i];
                if (b.ActiveCount <= 0 || b.Mesh == null || b.Material == null ||
                    b.InstanceBuffer == null || b.IndirectArgsBuffer == null)
                {
                    continue;
                }

                var rp = new RenderParams(b.Material)
                {
                    worldBounds = b.Bounds,
                    shadowCastingMode = b.ShadowMode,
                    receiveShadows = b.ReceiveShadows,
                    matProps = b.Mpb,
                    camera = targetCamera,
                };
                Graphics.RenderMeshIndirect(rp, b.Mesh, b.IndirectArgsBuffer);
            }
        }

        /// <summary>向后兼容提交入口（统一提交全部活跃间接桶）。</summary>
        public void SubmitIndirectDraws()
        {
            SubmitAllIndirectBuckets(null);
        }

        /// <summary>控制图切片索引已通过顶点 TEXCOORD0.z 传入，彻底免疫 ViewOrigin 漂移并保持 SRP Batcher 零 MPB 合批。</summary>
        public void RefreshAllChunkControlParams()
        {
            if (_parent != null)
            {
                SetViewOriginOffset(_parent.position);
            }
        }

        private static void ApplyChunkControlProperty(RenderSlot slot)
        {
            if (slot?.GroundRenderer == null) return;
            // 严禁在 URP 17 Forward+ 地表网格上挂载 MaterialPropertyBlock（会破坏 SRP Batcher 导致主方向光丢失）
            slot.GroundRenderer.SetPropertyBlock(null);
        }

        private RenderSlot PopOrCreateSlot()
        {
            if (_pool.Count > 0) return _pool.Pop();

            var go = new GameObject("TerrainV6_Chunk");
            if (_parent != null) go.transform.SetParent(_parent, false);
            var gf = go.AddComponent<MeshFilter>();
            var gr = go.AddComponent<MeshRenderer>();
            gr.shadowCastingMode = ShadowCastingMode.On;
            gr.receiveShadows = true;
            if (_activeGroundMat != null) gr.sharedMaterial = _activeGroundMat;

            var gMesh = new Mesh { name = "TerrainV6_GroundMesh" };
            gMesh.MarkDynamic();
            gf.sharedMesh = gMesh;

            var wGo = new GameObject("Water");
            wGo.transform.SetParent(go.transform, false);
            var wf = wGo.AddComponent<MeshFilter>();
            var wr = wGo.AddComponent<MeshRenderer>();
            wr.shadowCastingMode = ShadowCastingMode.Off;
            wr.receiveShadows = true;
            if (_activeWaterMat != null) wr.sharedMaterial = _activeWaterMat;

            var wMesh = new Mesh { name = "TerrainV6_WaterMesh" };
            wMesh.MarkDynamic();
            wf.sharedMesh = wMesh;
            wGo.SetActive(false);

            return new RenderSlot
            {
                RootGo = go,
                GroundMesh = gMesh,
                GroundFilter = gf,
                GroundRenderer = gr,
                WaterGo = wGo,
                WaterMesh = wMesh,
                WaterFilter = wf,
                WaterRenderer = wr,
            };
        }

        private void EnsureSharedMaterials()
        {
            if (_ownedGroundMat == null)
            {
                Shader gs = Shader.Find(GroundShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
                if (gs != null)
                {
                    _ownedGroundMat = new Material(gs)
                    {
                        name = "TerrainV6_SharedGroundMat",
                        enableInstancing = true,
                    };
                }
            }
            if (_ownedWaterMat == null)
            {
                Shader ws = Shader.Find(WaterShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
                if (ws != null)
                {
                    _ownedWaterMat = new Material(ws)
                    {
                        name = "TerrainV6_SharedWaterMat",
                        enableInstancing = true,
                    };
                }
            }
            if (_activeGroundMat == null) _activeGroundMat = _ownedGroundMat;
            if (_activeWaterMat == null) _activeWaterMat = _ownedWaterMat;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var kv in _active) DestroySlot(kv.Value);
            _active.Clear();
            while (_pool.Count > 0) DestroySlot(_pool.Pop());

            for (int i = 0; i < MaxIndirectBuckets; i++)
            {
                _buckets[i]?.Dispose();
            }

            DestroyObj(_ownedGroundMat);
            DestroyObj(_ownedWaterMat);
            _ownedGroundMat = null;
            _ownedWaterMat = null;
            if (_cloudNoiseTex != null)
            {
                Shader.SetGlobalFloat(PropCloudNoiseReady, 0.0f);
                Shader.SetGlobalTexture(PropCloudNoiseTex, null);
                DestroyObj(_cloudNoiseTex);
                _cloudNoiseTex = null;
            }

            _controlPool.Dispose();
            _paletteBinder.Dispose();
        }

        private static void DestroySlot(RenderSlot slot)
        {
            if (slot == null) return;
            DestroyObj(slot.GroundMesh);
            DestroyObj(slot.WaterMesh);
            DestroyObj(slot.RootGo);
        }

        private static void DestroyObj(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
