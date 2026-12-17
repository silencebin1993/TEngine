using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GenV6 区块池化渲染器与 GPU 间接实例化管线：
    /// - 0 逐块 Texture2D、0 CombineMeshes、0 MeshCollider；
    /// - 400 片 34x34 控制图 Texture2DArray 池 + SRP Batcher MaterialPropertyBlock(_ChunkControlParams)；
    /// - 纯 4B 对齐 32B GraphicsBuffer + Graphics.RenderMeshIndirect 提交通道。
    /// </summary>
    public sealed class TerrainV6ChunkRenderer : IDisposable
    {
        private static readonly int PropChunkControlParams = Shader.PropertyToID("_ChunkControlParams");
        private static readonly int PropPropInstances = Shader.PropertyToID("_TerrainPropInstances");

        public const string GroundShaderName = "BinGames/Terrain/PlanetGroundV6";
        public const string WaterShaderName = "BinGames/Terrain/PlanetWaterV6";
        public const int MaxIndirectInstances = 16384;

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

        private readonly Transform _parent;
        private readonly TerrainV6ControlTexPool _controlPool;
        private readonly TerrainV6PaletteBinder _paletteBinder;
        private readonly Dictionary<long, RenderSlot> _active = new Dictionary<long, RenderSlot>();
        private readonly Stack<RenderSlot> _pool = new Stack<RenderSlot>();
        private readonly MaterialPropertyBlock _mpb = new MaterialPropertyBlock();

        private Material _ownedGroundMat;
        private Material _ownedWaterMat;
        private Material _activeGroundMat;
        private Material _activeWaterMat;
        private ITerrainVisualTheme _theme;
        private string _planetId = "earth";
        private bool _whiteTideRevealed;

        // GPU 间接实例化缓冲（32B stride）
        private GraphicsBuffer _propInstanceBuffer;
        private GraphicsBuffer _indirectArgsBuffer;
        private readonly uint[] _indirectArgs = { 0u, 0u, 0u, 0u, 0u };
        private int _activePropCount;
        private Mesh _activePropMesh;
        private Material _activePropMat;
        private Bounds _propBounds = new Bounds(Vector3.zero, new Vector3(4096f, 128f, 4096f));
        private bool _disposed;

        // 现成细节贴图与悬崖 3D 岩石实例化资源
        private Texture _detailSoilTex;
        private Texture _detailSoilNormal;
        private Texture _detailCliffTex;
        private Mesh _legacyRockMesh;
        private Mesh _legacyRockVariantMesh;
        private Material _legacyRockMaterial;
        private readonly Matrix4x4[] _rockBatchScratch = new Matrix4x4[1023];

        /// <summary>区块原点相对格心整数坐标的全局对齐偏移（与现网格角 ±0.5m 及地表基准略低于 y=0 对齐）。</summary>
        public Vector3 OriginOffset { get; set; } = new Vector3(-0.5f, -0.04f, -0.5f);

        public int ActiveChunkCount => _active.Count;
        public int ActivePropCount => _activePropCount;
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
            EnsureSharedMaterials();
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

            _paletteBinder.BindToMaterials(_activeGroundMat, _controlPool.ControlArray, theme, _planetId, _whiteTideRevealed);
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

            if (_controlPool.TryAcquireOrUpdate(chunkKey, controlPixels34, out int slice))
            {
                slot.ControlSlice = slice;
            }

            ApplyChunkControlProperty(slot);
            groundMesh = slot.GroundMesh;
            waterMesh = slot.WaterMesh;
            return slot;
        }

        public void SetSlotWaterVisible(RenderSlot slot, bool visible)
        {
            if (slot == null) return;
            slot.HasWater = visible;
            if (slot.WaterGo != null && slot.WaterGo.activeSelf != visible)
            {
                slot.WaterGo.SetActive(visible);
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

        public void UploadIndirectInstances(byte[] packed32BInstances, int count, Mesh propMesh, Material propMat, Bounds bounds)
        {
            _activePropCount = Mathf.Clamp(count, 0, MaxIndirectInstances);
            _activePropMesh = propMesh;
            _activePropMat = propMat;
            _propBounds = bounds;
            if (_activePropCount <= 0 || propMesh == null || propMat == null || packed32BInstances == null)
            {
                return;
            }

            EnsureIndirectBuffers();
            int byteCount = Mathf.Min(_activePropCount * 32, packed32BInstances.Length);
            _propInstanceBuffer.SetData(packed32BInstances, 0, 0, byteCount);
            _indirectArgs[0] = propMesh.GetIndexCount(0);
            _indirectArgs[1] = (uint)_activePropCount;
            _indirectArgs[2] = propMesh.GetIndexStart(0);
            _indirectArgs[3] = propMesh.GetBaseVertex(0);
            _indirectArgs[4] = 0u;
            _indirectArgsBuffer.SetData(_indirectArgs);
        }

        public void SubmitIndirectDraws()
        {
            if (_disposed || _activePropCount <= 0 || _activePropMesh == null || _activePropMat == null) return;
            if (_propInstanceBuffer == null || _indirectArgsBuffer == null) return;

            _activePropMat.SetBuffer(PropPropInstances, _propInstanceBuffer);
            var rp = new RenderParams(_activePropMat)
            {
                worldBounds = _propBounds,
                shadowCastingMode = ShadowCastingMode.On,
                receiveShadows = true,
            };
            Graphics.RenderMeshIndirect(rp, _activePropMesh, _indirectArgsBuffer);
        }

        /// <summary>当父节点因 ViewOrigin 浮动原点重置位置时，刷新全部活跃区块的控制图世界坐标参数。</summary>
        public void RefreshAllChunkControlParams()
        {
            if (_disposed) return;
            foreach (var kv in _active)
            {
                ApplyChunkControlProperty(kv.Value);
            }
        }

        private void ApplyChunkControlProperty(RenderSlot slot)
        {
            if (slot.GroundRenderer == null) return;
            _mpb.Clear();
            Vector3 worldPos = slot.RootGo != null
                ? slot.RootGo.transform.position
                : new Vector3(slot.ChunkX * 32f + OriginOffset.x, OriginOffset.y, slot.ChunkY * 32f + OriginOffset.z);
            _mpb.SetVector(PropChunkControlParams, new Vector4(worldPos.x, worldPos.z, 1f / 32f, slot.ControlSlice));
            slot.GroundRenderer.SetPropertyBlock(_mpb);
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

        private void EnsureIndirectBuffers()
        {
            if (_propInstanceBuffer == null)
            {
                _propInstanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, MaxIndirectInstances, 32);
            }
            if (_indirectArgsBuffer == null)
            {
                _indirectArgsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments, 1, GraphicsBuffer.IndirectDrawIndexedArgs.size);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            foreach (var kv in _active) DestroySlot(kv.Value);
            _active.Clear();
            while (_pool.Count > 0) DestroySlot(_pool.Pop());

            _propInstanceBuffer?.Release();
            _propInstanceBuffer = null;
            _indirectArgsBuffer?.Release();
            _indirectArgsBuffer = null;

            DestroyObj(_ownedGroundMat);
            DestroyObj(_ownedWaterMat);
            _ownedGroundMat = null;
            _ownedWaterMat = null;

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
