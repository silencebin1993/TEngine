using System;
using System.Collections.Generic;
using BinGames.Presentation;
using BinGames.Sim;
using Cysharp.Threading.Tasks;
using GameLogic.Campaign;
using GameLogic.Campaign.Env;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldSim;
using GameLogic.View.Presentation.Art;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GameLogic.View
{
    /// <summary>
    /// FG7-ENV-03（FGR-ENV-030“建造视图下顶棚半透明，玩家可以看到并操作下面的东西；可以用快捷键隐藏顶棚”）：顶棚画面——占位表现（B22，DEBT-FG7ENV03-01）+ 正式 3D 顶棚真模（bld_player_roof_base）。
    /// - 每块顶棚一张 4×4 的平板（离地 <see cref="Height"/>），全部合成一个网格、一次绘制；顶棚建成 / 拆除 / 规划变化时才重建（O(块数)），平时每帧 O(1)。
    /// - 开启 pl.art 后异步加载正式 3D 顶棚 "roof"（bld_player_roof_base），用 ArtMeshParts + RenderMeshInstanced 渲染并隐藏旧平板（保留 Visible == true）；关闭 pl.art 或 Clear 时严格 Release。
    /// - 普通视角 PBR 不透明（顶棚盖住下面）；建造模式里半透明（<see cref="BuildAlpha"/>），下面的东西看得见；施工中的顶棚是共享工程蓝青虚影色。
    /// - 隐藏（Ctrl+H，存档里的开关）时不画。没有碰撞体：鼠标点地面的格子照常穿过顶棚（建造、选中、右键命令都不受影响）。
    /// - 建造模式拖顶棚时另画一层预览格：新铺 = 绿、已有（跳过）= 灰、不能铺 = 红（颜色之外不能铺的块画得更矮更小，B15）。
    /// - 建造参考线只在建造模式出现（由建造模式自己画）；顶棚本身不画地格线（用户方向：非建造状态没有地格表现）。
    /// </summary>
    public static class RoofView
    {
        public const float Height = 3.4f;
        public const float NormalAlpha = 0.92f;
        public const float BuildAlpha = 0.32f;
        private const string RoofContentId = "roof";
        private const int MaxBatchSize = 1023;

        private static readonly Color BuildTintColor = new Color(0.76f, 0.86f, 0.94f, BuildAlpha);
        private static readonly Color GhostNormalColor = new Color(0.24f, 0.68f, 0.96f, 0.42f);
        private static readonly Color GhostBuildColor = new Color(0.28f, 0.78f, 1.0f, 0.24f);
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");

        private static GameObject _go;
        private static Mesh _mesh;
        private static MeshRenderer _renderer;
        private static GameObject _previewGo;
        private static Mesh _previewMesh;
        private static MeshRenderer _previewRenderer;
        private static int _builtRevision = -1;
        private static CampaignState _builtFor;
        private static bool _lastGenV6Active;
        private static object _previewRef;
        private static int _previewCount = -1;
        private static readonly List<RoofPlanBlock> Blocks = new List<RoofPlanBlock>(64);
        private static readonly List<Vector3> Verts = new List<Vector3>(256);
        private static readonly List<Color> Colors = new List<Color>(256);
        private static readonly List<int> Tris = new List<int>(384);

        // 正式 3D 顶棚实例化渲染状态
        private static IArtAssetSource _loadedSource;
        private static GameObject _loadedPrefab;
        private static ArtMeshParts _roofParts;
        private static float _roofScaleY = 1f;
        private static bool _loadingFormal;
        private static bool _formalReady;
        private static int _loadGeneration;
        private static bool _formalMatsDirty;
        private static readonly List<Matrix4x4> BuiltWorldMatrices = new List<Matrix4x4>(64);
        private static readonly List<Matrix4x4> GhostWorldMatrices = new List<Matrix4x4>(64);
        private static readonly Matrix4x4[] BatchScratch = new Matrix4x4[MaxBatchSize];
        private static Material _buildSharedMat;
        private static Material _ghostNormalSharedMat;
        private static Material _ghostBuildSharedMat;

        /// <summary>顶棚此刻画在屏幕上（家园被观察、有顶棚、没隐藏）。自检读。</summary>
        public static bool Visible { get; private set; }
        /// <summary>当前透明度（建造模式 = <see cref="BuildAlpha"/>，否则 <see cref="NormalAlpha"/>）。自检读。</summary>
        public static float Alpha { get; private set; } = NormalAlpha;
        /// <summary>网格里的顶棚块数（已建成 + 施工中）。</summary>
        public static int Quads { get; private set; }
        public static int RebuildCount { get; private set; }
        public static int PreviewQuads { get; private set; }
        /// <summary>正式 3D 顶棚模型是否已加载就绪。</summary>
        public static bool FormalArtReady => _formalReady;
        /// <summary>最近一帧通过 RenderMeshInstanced 提交的正式 3D 顶棚块数。</summary>
        public static int FormalDrawnCount { get; private set; }

        public static void Tick(bool inWorld)
        {
            CampaignState s = CampaignSession.Current;
            HomeValleyController home = WorldSimulation.Home;
            bool observed = inWorld && s != null && home != null && home.IsLoaded && WorldView.IsObserved(HomeValleyLayout.RegionId);
            HomeValleyBuildMode mode = HomeValleyBuildMode.Current;
            bool build = mode != null && mode.IsOpen;
            Refresh(s, observed, build);
            RefreshPreview(observed && build ? mode.RoofPreview : null);
            DrawFormalRoofs(s, observed, build);
        }

        private static bool IsHiddenEffective(CampaignState s)
        {
            bool? gmRoofs = WorldPlanetView.GmRoofsVisibilityOverride;
            return gmRoofs.HasValue ? !gmRoofs.Value : RoofService.Hidden(s);
        }

        /// <summary>按存档里的顶棚与当前视角刷新（自检直接调）。</summary>
        public static void Refresh(CampaignState s, bool observed, bool buildMode)
        {
            bool hidden = IsHiddenEffective(s);
            if (!observed || s == null)
            {
                SetVisible(false);
                FormalDrawnCount = 0;
                if (!PresentationArt.IsEnabled && (_formalReady || _loadedPrefab != null))
                {
                    ReleaseFormalArt();
                }
                return;
            }

            if (PresentationArt.IsEnabled)
            {
                if (!_formalReady && !_loadingFormal)
                {
                    LoadFormalArtAsync(_loadGeneration).Forget();
                }
            }
            else if (_formalReady || _loadingFormal || _loadedPrefab != null)
            {
                ReleaseFormalArt();
            }

            bool genV6 = WorldPlanetView.GenV6Active;
            if (!ReferenceEquals(s, _builtFor) || _builtRevision != RoofService.Revision || genV6 != _lastGenV6Active || _formalMatsDirty)
            {
                _formalMatsDirty = false;
                Rebuild(s);
            }

            Alpha = buildMode ? BuildAlpha : NormalAlpha;
            if (_renderer != null)
            {
                _renderer.sharedMaterial = ViewMaterials.Get("Sprites/Default", new Color(1f, 1f, 1f, Alpha));
                _renderer.enabled = !_formalReady;
            }
            SetVisible(!hidden && Quads > 0);
        }

        private static void SetVisible(bool on)
        {
            Visible = on;
            if (_go != null && _go.activeSelf != on)
            {
                _go.SetActive(on);
            }
        }

        private static void Ensure()
        {
            if (_go != null)
            {
                return;
            }
            _go = new GameObject("Roofs");
            if (Application.isPlaying)
            {
                Object.DontDestroyOnLoad(_go);
            }
            _mesh = new Mesh { name = "RoofMesh", indexFormat = IndexFormat.UInt32 };
            _go.AddComponent<MeshFilter>().sharedMesh = _mesh;
            _renderer = _go.AddComponent<MeshRenderer>();
            _renderer.shadowCastingMode = ShadowCastingMode.Off;
            _renderer.receiveShadows = false;
        }

        private static void Rebuild(CampaignState s)
        {
            Ensure();
            _builtFor = s;
            _builtRevision = RoofService.Revision;
            _lastGenV6Active = WorldPlanetView.GenV6Active;
            RebuildCount++;
            RoofService.CollectBlocks(s, Blocks);
            Verts.Clear();
            Colors.Clear();
            Tris.Clear();
            BuiltWorldMatrices.Clear();
            GhostWorldMatrices.Clear();

            int n = RoofService.BlockCells;
            float scaleXZ = n / 3f;
            float scaleY = _roofScaleY;
            Vector3 blockScale = new Vector3(scaleXZ, scaleY, scaleXZ);

            foreach (RoofPlanBlock b in Blocks)
            {
                float x0 = b.Bx * n - 0.5f;
                float z0 = b.By * n - 0.5f;
                float cx = x0 + n * 0.5f;
                float cz = z0 + n * 0.5f;
                float gy = PlanetGroundSampler.SampleY(cx, cz, true);

                Color c = b.State == 0 ? new Color(0.42f, 0.47f, 0.52f, 1f) : new Color(0.62f, 0.78f, 0.86f, 0.55f);
                AddQuad(x0 + 0.04f, z0 + 0.04f, n - 0.08f, gy + Height, c);

                Matrix4x4 worldMat;
                if (PlanetGroundSampler.TryProjectToPlanetSurface(cx, 0f, cz, out Vector3 spherePos, out Quaternion upRot))
                {
                    worldMat = Matrix4x4.TRS(BinGames.Sim.ViewOrigin.ToWorld(spherePos), upRot * ArtViewFactory.ModelForwardAlignment, blockScale);
                }
                else
                {
                    worldMat = Matrix4x4.TRS(new Vector3(cx, gy, cz), ArtViewFactory.ModelForwardAlignment, blockScale);
                }
                if (b.State == 0)
                {
                    BuiltWorldMatrices.Add(worldMat);
                }
                else
                {
                    GhostWorldMatrices.Add(worldMat);
                }
            }
            _mesh.Clear();
            _mesh.SetVertices(Verts);
            _mesh.SetColors(Colors);
            _mesh.SetTriangles(Tris, 0);
            _mesh.RecalculateBounds();
            Quads = Blocks.Count;
        }

        private static void DrawFormalRoofs(CampaignState s, bool observed, bool buildMode)
        {
            if (!observed || s == null || !PresentationArt.IsEnabled || !_formalReady || _roofParts == null || !Visible || IsHiddenEffective(s))
            {
                FormalDrawnCount = 0;
                return;
            }

            Vector3 originShift = new Vector3(-ViewOrigin.X, 0f, -ViewOrigin.Z);
            int drawn = 0;

            if (BuiltWorldMatrices.Count > 0)
            {
                Material overrideMat = buildMode ? EnsureSharedMat(ref _buildSharedMat, "PL_RoofBuildTransparent", BuildTintColor) : null;
                SubmitBucket(BuiltWorldMatrices, overrideMat, originShift, castShadows: !buildMode);
                drawn += BuiltWorldMatrices.Count;
            }

            if (GhostWorldMatrices.Count > 0)
            {
                Material ghostMat = buildMode
                    ? EnsureSharedMat(ref _ghostBuildSharedMat, "PL_RoofGhostBuild", GhostBuildColor)
                    : EnsureSharedMat(ref _ghostNormalSharedMat, "PL_RoofGhostNormal", GhostNormalColor);
                SubmitBucket(GhostWorldMatrices, ghostMat, originShift, castShadows: false);
                drawn += GhostWorldMatrices.Count;
            }

            FormalDrawnCount = drawn;
        }

        private static void SubmitBucket(List<Matrix4x4> worldMatrices, Material overrideMat, Vector3 originShift, bool castShadows)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                return;
            }
            ArtMeshPart[] parts = _roofParts.Parts;
            int total = worldMatrices.Count;
            for (int p = 0; p < parts.Length; p++)
            {
                ArtMeshPart part = parts[p];
                if (part?.Mesh == null)
                {
                    continue;
                }

                int subCount = Math.Max(1, part.Mesh.subMeshCount);
                for (int offset = 0; offset < total; offset += MaxBatchSize)
                {
                    int batchCount = Math.Min(MaxBatchSize, total - offset);
                    for (int i = 0; i < batchCount; i++)
                    {
                        Matrix4x4 wm = worldMatrices[offset + i];
                        wm.m03 += originShift.x;
                        wm.m23 += originShift.z;
                        BatchScratch[i] = wm * part.RootLocalMatrix;
                    }

                    for (int sub = 0; sub < subCount; sub++)
                    {
                        Material mat = overrideMat;
                        if (mat == null)
                        {
                            mat = part.Materials != null && sub < part.Materials.Length ? part.Materials[sub] : null;
                        }
                        if (mat == null)
                        {
                            continue;
                        }

                        var rp = new RenderParams(mat)
                        {
                            shadowCastingMode = castShadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                            receiveShadows = castShadows,
                        };
                        Graphics.RenderMeshInstanced(rp, part.Mesh, sub, BatchScratch, batchCount);
                    }
                }
            }
        }

        private static async UniTaskVoid LoadFormalArtAsync(int generation)
        {
            IArtAssetSource source = ArtViewFactory.ActiveSource;
            if (source == null)
            {
                return;
            }

            _loadingFormal = true;
            GameObject prefab = null;
            try
            {
                ArtContentMap map = await ArtViewFactory.EnsureContentMapAsync();
                if (generation != _loadGeneration || !PresentationArt.IsEnabled)
                {
                    return;
                }

                if (map == null || !map.IsValid || !map.TryResolveCatalogKey(RoofContentId, out string location, out _))
                {
                    return;
                }

                prefab = await source.LoadPrefabAsync(location);
                if (generation != _loadGeneration || !PresentationArt.IsEnabled)
                {
                    if (prefab != null)
                    {
                        source.Release(prefab);
                    }
                    return;
                }

                if (prefab == null || !ArtMeshParts.TryGetParts(location, prefab, out ArtMeshParts parts, out _))
                {
                    if (prefab != null)
                    {
                        source.Release(prefab);
                    }
                    return;
                }

                _loadedSource = source;
                _loadedPrefab = prefab;
                _roofParts = parts;
                _roofScaleY = ComputeScaleY(parts);
                _formalReady = true;
                _formalMatsDirty = true;
                if (_renderer != null)
                {
                    _renderer.enabled = false;
                }
            }
            catch (Exception)
            {
                if (prefab != null)
                {
                    source.Release(prefab);
                }
            }
            finally
            {
                if (generation == _loadGeneration)
                {
                    _loadingFormal = false;
                }
            }
        }

        private static float ComputeScaleY(ArtMeshParts parts)
        {
            float maxY = 0f;
            if (parts?.Parts != null)
            {
                for (int i = 0; i < parts.Parts.Length; i++)
                {
                    ArtMeshPart part = parts.Parts[i];
                    if (part?.Mesh == null)
                    {
                        continue;
                    }
                    Bounds b = part.Mesh.bounds;
                    Vector3 ext = b.extents;
                    Vector3 cen = b.center;
                    for (int sx = -1; sx <= 1; sx += 2)
                    {
                        for (int sy = -1; sy <= 1; sy += 2)
                        {
                            for (int sz = -1; sz <= 1; sz += 2)
                            {
                                Vector3 corner = cen + new Vector3(ext.x * sx, ext.y * sy, ext.z * sz);
                                float wy = part.RootLocalMatrix.MultiplyPoint3x4(corner).y;
                                if (wy > maxY)
                                {
                                    maxY = wy;
                                }
                            }
                        }
                    }
                }
            }

            float referenceHeight = maxY > 0.5f ? maxY : 2.2f;
            return Height / referenceHeight;
        }

        private static Material EnsureSharedMat(ref Material slot, string name, Color color)
        {
            if (slot != null)
            {
                return slot;
            }

            Shader shader = PresentationMaterials.FindSoftParticleShader();
            var mat = new Material(shader)
            {
                name = name,
                hideFlags = HideFlags.DontSave,
                enableInstancing = true,
                renderQueue = (int)RenderQueue.Transparent + 1,
            };
            if (mat.HasProperty(BaseMapId))
            {
                mat.SetTexture(BaseMapId, Texture2D.whiteTexture);
            }
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, color);
            }
            if (mat.HasProperty(ColorId))
            {
                mat.SetColor(ColorId, color);
            }
            if (mat.HasProperty(SrcBlendId))
            {
                mat.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
            }
            if (mat.HasProperty(DstBlendId))
            {
                mat.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
            }

            slot = mat;
            return slot;
        }

        private static void ReleaseFormalArt()
        {
            _loadGeneration++;
            _loadingFormal = false;
            _formalReady = false;
            _formalMatsDirty = false;
            _roofParts = null;
            _roofScaleY = 1f;
            FormalDrawnCount = 0;

            if (_loadedSource != null && _loadedPrefab != null)
            {
                _loadedSource.Release(_loadedPrefab);
            }
            _loadedSource = null;
            _loadedPrefab = null;

            DestroySafe(ref _buildSharedMat);
            DestroySafe(ref _ghostNormalSharedMat);
            DestroySafe(ref _ghostBuildSharedMat);

            if (_renderer != null)
            {
                _renderer.enabled = true;
            }
        }

        private static void DestroySafe(ref Material mat)
        {
            if (mat == null)
            {
                return;
            }
            if (Application.isPlaying)
            {
                Object.Destroy(mat);
            }
            else
            {
                Object.DestroyImmediate(mat);
            }
            mat = null;
        }

        public static void Clear()
        {
            ReleaseFormalArt();
            BuiltWorldMatrices.Clear();
            GhostWorldMatrices.Clear();
        }

        private static void AddQuad(float x, float z, float size, float y, Color c)
        {
            int i = Verts.Count;
            Verts.Add(new Vector3(x, y, z));
            Verts.Add(new Vector3(x, y, z + size));
            Verts.Add(new Vector3(x + size, y, z + size));
            Verts.Add(new Vector3(x + size, y, z));
            for (int k = 0; k < 4; k++)
            {
                Colors.Add(c);
            }
            Tris.Add(i);
            Tris.Add(i + 1);
            Tris.Add(i + 2);
            Tris.Add(i);
            Tris.Add(i + 2);
            Tris.Add(i + 3);
        }

        private static void RefreshPreview(RoofPlan plan)
        {
            if (plan == null || plan.Blocks.Count == 0)
            {
                PreviewQuads = 0;
                if (_previewGo != null && _previewGo.activeSelf)
                {
                    _previewGo.SetActive(false);
                }
                _previewRef = null;
                return;
            }
            if (_previewGo == null)
            {
                _previewGo = new GameObject("RoofPreview");
                if (Application.isPlaying)
                {
                    Object.DontDestroyOnLoad(_previewGo);
                }
                _previewMesh = new Mesh { name = "RoofPreviewMesh", indexFormat = IndexFormat.UInt32 };
                _previewGo.AddComponent<MeshFilter>().sharedMesh = _previewMesh;
                _previewRenderer = _previewGo.AddComponent<MeshRenderer>();
                _previewRenderer.shadowCastingMode = ShadowCastingMode.Off;
                _previewRenderer.receiveShadows = false;
                _previewRenderer.sharedMaterial = ViewMaterials.Get("Sprites/Default", new Color(1f, 1f, 1f, 0.45f));
            }
            int key = plan.Blocks.Count * 31 + plan.Min.X * 7 + plan.Min.Y * 13 + plan.Max.X * 17 + plan.Max.Y * 19 + plan.New;
            bool genV6 = WorldPlanetView.GenV6Active;
            if (genV6)
            {
                key ^= 0x5A5A5A;
            }
            if (!ReferenceEquals(plan, _previewRef) || key != _previewCount)
            {
                Verts.Clear();
                Colors.Clear();
                Tris.Clear();
                int n = RoofService.BlockCells;
                foreach (RoofPlanBlock b in plan.Blocks)
                {
                    float x0 = b.Bx * n - 0.5f;
                    float z0 = b.By * n - 0.5f;
                    float gy = PlanetGroundSampler.SampleY(x0 + n * 0.5f, z0 + n * 0.5f, true);
                    Color c = b.State == 0 ? new Color(0.3f, 0.95f, 0.4f, 1f) : b.State == 1 ? new Color(0.6f, 0.6f, 0.65f, 1f) : new Color(0.95f, 0.25f, 0.2f, 1f);
                    float inset = b.State == 2 ? 0.8f : 0.1f;
                    AddQuad(x0 + inset, z0 + inset, n - inset * 2f, gy + (b.State == 2 ? Height - 0.6f : Height + 0.05f), c);
                }
                _previewMesh.Clear();
                _previewMesh.SetVertices(Verts);
                _previewMesh.SetColors(Colors);
                _previewMesh.SetTriangles(Tris, 0);
                _previewMesh.RecalculateBounds();
                _previewRef = plan;
                _previewCount = key;
            }
            PreviewQuads = plan.Blocks.Count;
            if (!_previewGo.activeSelf)
            {
                _previewGo.SetActive(true);
            }
        }

        public static void ResetForTests()
        {
            Clear();
            if (_go != null)
            {
                Object.DestroyImmediate(_go);
            }
            if (_previewGo != null)
            {
                Object.DestroyImmediate(_previewGo);
            }
            _go = null;
            _previewGo = null;
            _mesh = null;
            _renderer = null;
            _previewMesh = null;
            _previewRenderer = null;
            _builtFor = null;
            _builtRevision = -1;
            _lastGenV6Active = false;
            _previewRef = null;
            Visible = false;
            Quads = PreviewQuads = RebuildCount = 0;
        }
    }
}
