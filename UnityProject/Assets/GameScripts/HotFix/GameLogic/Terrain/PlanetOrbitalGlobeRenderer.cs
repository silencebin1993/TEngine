using System;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 3D 卫星地球轨道球体与 2K 后台 Burst 异步烘焙渲染器（总计 <= 3 DrawCalls，零主线程卡顿、零常驻泄漏）：
    /// - 3 层高细分程序化 UV 球（本体 96×64 / 高悬稀疏气旋云壳 64×48 / 瑞利大气辉光壳 64×48）；
    /// - 后台双阶段 Burst 异步烘焙 2048×1024 AlbedoAndWater + ReliefAndDetail（零高斯模糊，主线程调度 < 1ms）；
    /// - 球体顶点约定 (u=0.5, v=0.5) 直接朝向 +Y（相机俯视正下方），+u 对应 +X（东）、+v 对应 +Z（北）；
    /// - 屏幕空间四元数拨地球仪拖拽（全角度符合“指哪拉哪”直觉）；
    /// - 严格遵守 FGR-GEN-041 防剧透硬锁：whiteTideRevealed == false 时 whiteTidePixelCount 严格为 0。
    /// </summary>
    public sealed class PlanetOrbitalGlobeRenderer : IDisposable
    {
        public const string GlobeShaderName = "BinGames/Terrain/PlanetOrbitalGlobeV6";

        private const float DefaultGlobeRadius = 420f;
        private const float DefaultCloudAltRatio = 0.036f;
        private const float DefaultAtmoThickness = 0.068f;
        private const float WorldMetersPerRad = TerrainV6OrbitalBakeHandle.WorldMetersPerRad;
        private const float PlayableHalfSpanM = 1350f;
        private const int RuntimeBakeWidth = 2048;
        private const int RuntimeBakeHeight = 1024;

        private static readonly int PropMainTex = Shader.PropertyToID("_MainTex");
        private static readonly int PropReliefTex = Shader.PropertyToID("_ReliefTex");
        private static readonly int PropHasBakedTex = Shader.PropertyToID("_HasBakedTex");
        private static readonly int PropGlobeVisibility = Shader.PropertyToID("_GlobeVisibility");
        private static readonly int PropCloudAltRatio = Shader.PropertyToID("_CloudAltRatio");
        private static readonly int PropLayerMode = Shader.PropertyToID("_LayerMode");
        private static readonly int PropSunDir = Shader.PropertyToID("_SunDir");
        private static readonly int PropSunColor = Shader.PropertyToID("_SunColor");
        private static readonly int PropDayFactor = Shader.PropertyToID("_DayFactor");
        private static readonly int PropSrcBlend = Shader.PropertyToID("_SrcBlend");
        private static readonly int PropDstBlend = Shader.PropertyToID("_DstBlend");
        private static readonly int PropZWrite = Shader.PropertyToID("_ZWrite");
        private static readonly int PropCull = Shader.PropertyToID("_Cull");
        private static readonly int PropEcoOrbitalCloudParams = Shader.PropertyToID("_EcoOrbitalCloudParams");
        private static readonly int PropEcoOrbitalSurfaceParamsB = Shader.PropertyToID("_EcoOrbitalSurfaceParamsB");

        private readonly GameObject _root;
        private readonly GameObject _surfaceGo;
        private readonly GameObject _cloudGo;
        private readonly GameObject _atmoGo;
        private readonly Mesh _surfaceMesh;
        private readonly Mesh _cloudMesh;
        private readonly Mesh _atmoMesh;
        private readonly Material _surfaceMat;
        private readonly Material _cloudMat;
        private readonly Material _atmoMat;

        private Texture2D _bakedMacroTex;
        private Texture2D _bakedReliefTex;
        private TerrainV6OrbitalBakeHandle _activeBake;

        private uint _bakedSeed;
        private int _bakedCoreX;
        private int _bakedCoreY;
        private bool _bakedWhiteTide;
        private bool _hasHighResBaked;

        private uint _pendingSeed;
        private int _pendingCoreX;
        private int _pendingCoreY;
        private bool _pendingWhiteTide;

        private float _orbitYawDeg;
        private float _orbitPitchDeg;
        private Quaternion _globeRotation = Quaternion.identity;
        private Vector3 _globeCenterWS;
        private bool _surfaceInTransitionBlend;
        private bool _visible;
        private bool _disposed;

        public bool Visible => _visible && _root != null && _root.activeSelf;
        public float GlobeRadius => DefaultGlobeRadius;
        public int DrawMeshCount => (_surfaceGo != null ? 1 : 0) + (_cloudGo != null ? 1 : 0) + (_atmoGo != null ? 1 : 0);
        public bool IsAsyncBaking => !_disposed && _activeBake != null;
        public bool HasHighResBaked => !_disposed && _hasHighResBaked && _bakedMacroTex != null && _bakedReliefTex != null;
        public Quaternion GlobeRotation => _globeRotation;

        public PlanetOrbitalGlobeRenderer(Transform parent = null)
        {
            _root = new GameObject("TerrainV6_OrbitalGlobe")
            {
                hideFlags = HideFlags.DontSave,
            };
            if (parent != null)
            {
                _root.transform.SetParent(parent, false);
            }
            _root.SetActive(false);

            Shader sh = Shader.Find(GlobeShaderName) ?? Shader.Find("Universal Render Pipeline/Lit");
            if (sh != null)
            {
                // 层 0：星球地表（96×64 高细分不透明球体，异步烘焙就绪前默认走程序化地球兜底）
                _surfaceMesh = BuildTopFacingUvSphere(96, 64, DefaultGlobeRadius, "PlanetOrbitalSurfaceMesh");
                _surfaceMat = CreateLayerMaterial(sh, "PlanetOrbitalSurfaceMat", 0f, BlendMode.One, BlendMode.Zero, zWrite: 1f, CullMode.Back, (int)RenderQueue.Geometry);
                _surfaceMat.SetFloat(PropHasBakedTex, 0f);
                _surfaceMat.SetFloat(PropGlobeVisibility, 1f);
                _surfaceMat.SetFloat(PropCloudAltRatio, DefaultCloudAltRatio);
                _surfaceGo = CreateMeshChild(_root.transform, "GlobeSurface", _surfaceMesh, _surfaceMat);

                // 层 1：高悬稀疏气旋云壳（64×48，以基础半径 R 建模，运行期按 1 + cloudAltRatio 动态缩放悬浮间距）
                _cloudMesh = BuildTopFacingUvSphere(64, 48, DefaultGlobeRadius, "PlanetOrbitalCloudMesh");
                _cloudMat = CreateLayerMaterial(sh, "PlanetOrbitalCloudMat", 1f, BlendMode.SrcAlpha, BlendMode.OneMinusSrcAlpha, zWrite: 0f, CullMode.Back, (int)RenderQueue.Transparent);
                _cloudMat.SetFloat(PropGlobeVisibility, 1f);
                _cloudMat.SetFloat(PropCloudAltRatio, DefaultCloudAltRatio);
                _cloudGo = CreateMeshChild(_root.transform, "GlobeClouds", _cloudMesh, _cloudMat);
                _cloudGo.transform.localScale = Vector3.one * (1f + DefaultCloudAltRatio);

                // 层 2：外层瑞利天蓝大气壳（64×48，以基础半径 R 建模，运行期按 1 + atmoThickness 动态缩放）
                _atmoMesh = BuildTopFacingUvSphere(64, 48, DefaultGlobeRadius, "PlanetOrbitalAtmoMesh");
                _atmoMat = CreateLayerMaterial(sh, "PlanetOrbitalAtmoMat", 2f, BlendMode.One, BlendMode.One, zWrite: 0f, CullMode.Back, (int)RenderQueue.Transparent + 10);
                _atmoMat.SetFloat(PropGlobeVisibility, 1f);
                _atmoGo = CreateMeshChild(_root.transform, "GlobeAtmosphere", _atmoMesh, _atmoMat);
                _atmoGo.transform.localScale = Vector3.one * (1f + DefaultAtmoThickness);
            }
        }

        /// <summary>
        /// 启动后台 2K Burst 异步星球烘焙（主线程 < 1ms，零卡顿）。
        /// 烘焙快照与 MacroPlan 生命周期完全解耦，且启动前会安全完成并回收上一个未完 Job。
        /// </summary>
        public void StartAsyncBake(TerrainV6MacroPlan plan, bool whiteTideRevealed)
        {
            if (_disposed || plan == null || !plan.IsCreated)
            {
                return;
            }

            if (HasHighResBaked &&
                _bakedSeed == plan.PlanetSeed &&
                _bakedCoreX == plan.Planet.CoreX &&
                _bakedCoreY == plan.Planet.CoreY &&
                _bakedWhiteTide == whiteTideRevealed)
            {
                return;
            }

            if (_activeBake != null &&
                _pendingSeed == plan.PlanetSeed &&
                _pendingCoreX == plan.Planet.CoreX &&
                _pendingCoreY == plan.Planet.CoreY &&
                _pendingWhiteTide == whiteTideRevealed)
            {
                return;
            }

            CancelActiveBake();

            // 立即更新核心坐标供射线拾取使用，即使异步烘焙尚在进行中也能精确定位
            _bakedCoreX = plan.Planet.CoreX;
            _bakedCoreY = plan.Planet.CoreY;
            _pendingSeed = plan.PlanetSeed;
            _pendingCoreX = plan.Planet.CoreX;
            _pendingCoreY = plan.Planet.CoreY;
            _pendingWhiteTide = whiteTideRevealed;

            _activeBake = TerrainV6OrbitalBakeHandle.ScheduleAsync(
                plan,
                whiteTideRevealed,
                RuntimeBakeWidth,
                RuntimeBakeHeight);
        }

        /// <summary>
        /// 每帧轻量轮询后台 2K 烘焙状态；一旦完成立即上传双贴图并释放全部临时 NativeArray。
        /// </summary>
        public bool PollAsyncBakeComplete()
        {
            if (_disposed || _activeBake == null)
            {
                return false;
            }
            if (!_activeBake.IsCompleted)
            {
                return false;
            }
            return CompleteAndUploadActiveBake();
        }

        /// <summary>
        /// 同步确保 2K 双贴图烘焙完成并上传（供离线探针/自动化自检立即取图，复用同一 Burst 管线）。
        /// </summary>
        public void EnsureBaked(TerrainV6MacroPlan plan, bool whiteTideRevealed)
        {
            if (_disposed || plan == null || !plan.IsCreated)
            {
                return;
            }
            if (HasHighResBaked &&
                _bakedSeed == plan.PlanetSeed &&
                _bakedCoreX == plan.Planet.CoreX &&
                _bakedCoreY == plan.Planet.CoreY &&
                _bakedWhiteTide == whiteTideRevealed)
            {
                return;
            }

            StartAsyncBake(plan, whiteTideRevealed);
            CompleteAndUploadActiveBake();
        }

        public void SetVisible(bool visible)
        {
            if (_disposed)
            {
                return;
            }
            _visible = visible;
            if (_root != null && _root.activeSelf != visible)
            {
                _root.SetActive(visible);
            }
        }

        /// <summary>
        /// 屏幕空间四元数拨地球仪拖拽：绕相机局部 Up / Right 轴增量左乘，任何俯仰角都严格符合“指哪拉哪”直觉。
        /// </summary>
        public void AddScreenSpaceOrbitDrag(Vector2 screenDeltaPx, Camera cam, float sensitivity = 0.28f)
        {
            if (_disposed || cam == null || screenDeltaPx.sqrMagnitude < 1e-6f)
            {
                return;
            }
            Transform ct = cam.transform;
            Quaternion qHoriz = Quaternion.AngleAxis(-screenDeltaPx.x * sensitivity, ct.up);
            Quaternion qVert = Quaternion.AngleAxis(screenDeltaPx.y * sensitivity, ct.right);
            _globeRotation = (qHoriz * qVert * _globeRotation).normalized;
            ApplyGlobeRotation();
        }

        public void ResetOrbitRotation()
        {
            _orbitYawDeg = 0f;
            _orbitPitchDeg = 0f;
            _globeRotation = Quaternion.identity;
            ApplyGlobeRotation();
        }

        public void SetOrbitAngles(float yawDeg, float pitchDeg)
        {
            _orbitYawDeg = Mathf.Repeat(yawDeg + 180f, 360f) - 180f;
            _orbitPitchDeg = Mathf.Clamp(pitchDeg, -78f, 78f);
            _globeRotation = Quaternion.Euler(_orbitPitchDeg, _orbitYawDeg, 0f).normalized;
            ApplyGlobeRotation();
        }

        public void AddOrbitDrag(float deltaYawDeg, float deltaPitchDeg)
        {
            SetOrbitAngles(_orbitYawDeg + deltaYawDeg, _orbitPitchDeg + deltaPitchDeg);
        }

        public void UpdateOrbitalView(Camera cam, Vector3 anchorWorldPos, float dayFactor01, float dt, float globeBlend01 = 1f)
        {
            if (_disposed)
            {
                return;
            }

            // 即使调用方尚未显式轮询，就绪后也能即时无缝切换至 2K 高清双贴图
            if (_activeBake != null && _activeBake.IsCompleted)
            {
                CompleteAndUploadActiveBake();
            }

            if (!Visible || _root == null)
            {
                return;
            }

            float vis = Mathf.Clamp01(globeBlend01);

            // 读取实时云壳悬浮高度比例与大气壳厚度比例（优先全球 Uniform，安全回退配置与默认值）
            TerrainSeamlessRuntimeConfig cfg = TerrainSeamlessRuntimeConfig.Current.IsInitialized
                ? TerrainSeamlessRuntimeConfig.Current
                : TerrainSeamlessRuntimeConfig.Default;

            Vector4 cloudParams = Shader.GetGlobalVector(PropEcoOrbitalCloudParams);
            float rawCloudAlt = cloudParams.x > 0.0001f ? cloudParams.x : cfg.OrbitalCloudAltitudeRatio;
            float cloudAltRatio = Mathf.Clamp(IsFinitePositive(rawCloudAlt) ? rawCloudAlt : DefaultCloudAltRatio, 0.015f, 0.12f);

            Vector4 surfParamsB = Shader.GetGlobalVector(PropEcoOrbitalSurfaceParamsB);
            float rawAtmoThick = surfParamsB.y > 0.0001f ? surfParamsB.y : cfg.OrbitalAtmoThickness;
            float atmoThick = Mathf.Clamp(IsFinitePositive(rawAtmoThick) ? rawAtmoThick : DefaultAtmoThickness, 0.025f, 0.18f);

            // 动态悬浮壳缩放（云壳相对基础半径 R 高悬、大气壳外扩形成清透边缘晕）
            if (_cloudGo != null)
            {
                _cloudGo.transform.localScale = Vector3.one * (1f + cloudAltRatio);
            }
            if (_atmoGo != null)
            {
                _atmoGo.transform.localScale = Vector3.one * (1f + atmoThick);
            }

            // 过渡期间（globeBlend01 < 1）球心轻微下沉，与弯曲地表通过互补 Bayer 丝滑融接、零 Z-fighting
            float transitionSinkY = -(1f - vis) * 4.5f;
            _globeCenterWS = new Vector3(anchorWorldPos.x, anchorWorldPos.y - DefaultGlobeRadius + transitionSinkY, anchorWorldPos.z);
            _root.transform.position = _globeCenterWS;
            ApplyGlobeRotation();

            // 过渡期间（vis < 0.995）切换至 Transparent-20 + SrcAlpha/OneMinusSrcAlpha + ZWrite On：
            // 严守在弯曲地面/天空盒之后、水面/云壳/大气之前绘制，无 4×4 棋盘格洞、无地平线突兀跳出；满轨道回切纯不透明 Geometry
            if (_surfaceMat != null)
            {
                bool wantTransitionBlend = vis < 0.995f;
                if (wantTransitionBlend != _surfaceInTransitionBlend)
                {
                    _surfaceInTransitionBlend = wantTransitionBlend;
                    if (wantTransitionBlend)
                    {
                        _surfaceMat.SetFloat(PropSrcBlend, (float)BlendMode.SrcAlpha);
                        _surfaceMat.SetFloat(PropDstBlend, (float)BlendMode.OneMinusSrcAlpha);
                        _surfaceMat.renderQueue = (int)RenderQueue.Transparent - 20;
                    }
                    else
                    {
                        _surfaceMat.SetFloat(PropSrcBlend, (float)BlendMode.One);
                        _surfaceMat.SetFloat(PropDstBlend, (float)BlendMode.Zero);
                        _surfaceMat.renderQueue = (int)RenderQueue.Geometry;
                    }
                }
            }

            // 同步主太阳方向与色温（轨道视角适度抬升太阳仰角，避免低斜阳把半个星球压入死黑同时保留山脉侧光立体感）
            Vector3 sunDir = new Vector3(-0.42f, 0.62f, 0.66f).normalized;
            Color sunCol = new Color(1.0f, 0.98f, 0.95f, 1.0f);
            if (RenderSettings.sun != null)
            {
                Vector3 d = -RenderSettings.sun.transform.forward;
                if (d.sqrMagnitude > 1e-4f)
                {
                    d.Normalize();
                    if (d.y < 0.56f)
                    {
                        Vector3 lifted = new Vector3(d.x, Mathf.Max(d.y, 0.25f) + 0.42f, d.z).normalized;
                        d = Vector3.Slerp(d, lifted, 0.48f);
                    }
                    sunDir = d;
                }
                sunCol = RenderSettings.sun.color;
            }
            float dayClamped = Mathf.Clamp01(dayFactor01);

            ApplyLayerUniforms(_surfaceMat, sunDir, sunCol, dayClamped, vis, cloudAltRatio);
            ApplyLayerUniforms(_cloudMat, sunDir, sunCol, dayClamped, vis, cloudAltRatio);
            ApplyLayerUniforms(_atmoMat, sunDir, sunCol, dayClamped, vis, cloudAltRatio);

            if (_surfaceMat != null)
            {
                _surfaceMat.SetFloat(PropHasBakedTex, HasHighResBaked ? 1f : 0f);
            }
        }

        /// <summary>
        /// 射线与 3D 星球球体求交，并逆投影为精确世界地面坐标 XZ（全角度四元数旋转精确逆解）。
        /// </summary>
        public bool TryPickSurfaceXZ(Ray screenRay, out Vector2 worldXZ)
        {
            worldXZ = Vector2.zero;
            if (_disposed || !Visible || _root == null)
            {
                return false;
            }

            Vector3 oc = screenRay.origin - _globeCenterWS;
            Vector3 dir = screenRay.direction.normalized;
            float b = Vector3.Dot(oc, dir);
            float c = Vector3.Dot(oc, oc) - DefaultGlobeRadius * DefaultGlobeRadius;
            float disc = b * b - c;
            if (disc < 0f)
            {
                return false;
            }

            float sqrtD = Mathf.Sqrt(disc);
            float t = -b - sqrtD;
            if (t <= 0f)
            {
                t = -b + sqrtD;
                if (t <= 0f)
                {
                    return false;
                }
            }

            Vector3 hitWS = screenRay.origin + dir * t;
            Vector3 localNormal = Quaternion.Inverse(_root.transform.rotation) * ((hitWS - _globeCenterWS) / DefaultGlobeRadius);
            localNormal.Normalize();

            // 逆解 BuildTopFacingUvSphere 映射：x = cos(lat)*sin(lon), y = cos(lat)*cos(lon), z = sin(lat)
            float lat = Mathf.Asin(Mathf.Clamp(localNormal.z, -1f, 1f));
            float lon = Mathf.Atan2(localNormal.x, localNormal.y);
            float wx = Mathf.Clamp(_bakedCoreX + lon * WorldMetersPerRad, _bakedCoreX - PlayableHalfSpanM, _bakedCoreX + PlayableHalfSpanM);
            float wz = Mathf.Clamp(_bakedCoreY + lat * WorldMetersPerRad, _bakedCoreY - PlayableHalfSpanM, _bakedCoreY + PlayableHalfSpanM);
            worldXZ = new Vector2(wx, wz);
            return true;
        }

        /// <summary>
        /// 静态可测星球 Macro Atlas 烘焙器（EditMode 无渲染节点可直接调用，复用同一高清无模糊 Burst 管线）：
        /// 严格遵守 FGR-GEN-041 防剧透硬锁：
        /// - whiteTideRevealed == false：whiteTidePixelCount 严格为 0；
        /// - whiteTideRevealed == true ：显色白潮苍白雾化滩头并累加 whiteTidePixelCount > 0。
        /// </summary>
        public static Texture2D BakePlanetMacroTextureForTest(
            TerrainV6MacroPlan plan,
            bool whiteTideRevealed,
            out int whiteTidePixelCount,
            int width = 512,
            int height = 256)
        {
            whiteTidePixelCount = 0;
            int w = Mathf.Clamp(width, 32, 2048);
            int h = Mathf.Clamp(height, 16, 1024);

            var tex = CreateOrbitalTexture(w, h, linear: false, "PlanetOrbitalMacroAtlas_Test");
            if (plan == null || !plan.IsCreated)
            {
                var fallback = new Color32[w * h];
                Color32 sea = new Color32(48, 92, 138, 255);
                for (int i = 0; i < fallback.Length; i++) fallback[i] = sea;
                tex.SetPixels32(fallback);
                tex.Apply(true, false);
                return tex;
            }

            using (TerrainV6OrbitalBakeHandle handle = TerrainV6OrbitalBakeHandle.ScheduleAsync(plan, whiteTideRevealed, w, h))
            {
                if (handle == null)
                {
                    return tex;
                }
                handle.Complete(out whiteTidePixelCount);
                tex.SetPixelData(handle.OutAlbedoAndWater, 0);
                tex.Apply(true, false);
            }
            return tex;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _visible = false;
            _hasHighResBaked = false;

            CancelActiveBake();

            SafeDestroy(_bakedMacroTex);
            _bakedMacroTex = null;
            SafeDestroy(_bakedReliefTex);
            _bakedReliefTex = null;
            SafeDestroy(_surfaceMat);
            SafeDestroy(_cloudMat);
            SafeDestroy(_atmoMat);
            SafeDestroy(_surfaceMesh);
            SafeDestroy(_cloudMesh);
            SafeDestroy(_atmoMesh);
            SafeDestroy(_root);
        }

        private bool CompleteAndUploadActiveBake()
        {
            if (_activeBake == null)
            {
                return false;
            }

            TerrainV6OrbitalBakeHandle handle = _activeBake;
            _activeBake = null;

            try
            {
                handle.Complete(out _);
                if (_disposed)
                {
                    return false;
                }

                EnsureTexturesAllocated(handle.Width, handle.Height);
                _bakedMacroTex.SetPixelData(handle.OutAlbedoAndWater, 0);
                _bakedMacroTex.Apply(true, false);

                _bakedReliefTex.SetPixelData(handle.OutReliefAndDetail, 0);
                _bakedReliefTex.Apply(true, false);

                _bakedSeed = _pendingSeed;
                _bakedCoreX = _pendingCoreX;
                _bakedCoreY = _pendingCoreY;
                _bakedWhiteTide = _pendingWhiteTide;
                _hasHighResBaked = true;

                if (_surfaceMat != null)
                {
                    _surfaceMat.SetTexture(PropMainTex, _bakedMacroTex);
                    _surfaceMat.SetTexture(PropReliefTex, _bakedReliefTex);
                    _surfaceMat.SetFloat(PropHasBakedTex, 1f);
                }
                return true;
            }
            finally
            {
                handle.Dispose();
            }
        }

        private void EnsureTexturesAllocated(int width, int height)
        {
            if (_bakedMacroTex == null || _bakedMacroTex.width != width || _bakedMacroTex.height != height)
            {
                SafeDestroy(_bakedMacroTex);
                _bakedMacroTex = CreateOrbitalTexture(width, height, linear: false, "PlanetOrbitalAlbedoAndWater_2K");
            }
            if (_bakedReliefTex == null || _bakedReliefTex.width != width || _bakedReliefTex.height != height)
            {
                SafeDestroy(_bakedReliefTex);
                _bakedReliefTex = CreateOrbitalTexture(width, height, linear: true, "PlanetOrbitalReliefAndDetail_2K");
            }
        }

        private void CancelActiveBake()
        {
            if (_activeBake != null)
            {
                _activeBake.Dispose();
                _activeBake = null;
            }
        }

        private void ApplyGlobeRotation()
        {
            if (_root != null)
            {
                _root.transform.rotation = _globeRotation;
            }
        }

        private static Texture2D CreateOrbitalTexture(int width, int height, bool linear, string texName)
        {
            return new Texture2D(width, height, TextureFormat.RGBA32, mipChain: true, linear: linear)
            {
                name = texName,
                wrapModeU = TextureWrapMode.Repeat,
                wrapModeV = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                anisoLevel = 4,
                hideFlags = HideFlags.DontSave,
            };
        }

        private static void ApplyLayerUniforms(Material mat, Vector3 sunDir, Color sunCol, float dayFactor, float globeVisibility, float cloudAltRatio)
        {
            if (mat == null) return;
            mat.SetVector(PropSunDir, new Vector4(sunDir.x, sunDir.y, sunDir.z, 0f));
            mat.SetColor(PropSunColor, sunCol);
            mat.SetFloat(PropDayFactor, dayFactor);
            mat.SetFloat(PropGlobeVisibility, globeVisibility);
            mat.SetFloat(PropCloudAltRatio, cloudAltRatio);
        }

        private static Material CreateLayerMaterial(
            Shader shader,
            string matName,
            float layerMode,
            BlendMode srcBlend,
            BlendMode dstBlend,
            float zWrite,
            CullMode cull,
            int renderQueue)
        {
            var mat = new Material(shader)
            {
                name = matName,
                renderQueue = renderQueue,
                hideFlags = HideFlags.DontSave,
            };
            mat.SetFloat(PropLayerMode, layerMode);
            mat.SetFloat(PropSrcBlend, (float)srcBlend);
            mat.SetFloat(PropDstBlend, (float)dstBlend);
            mat.SetFloat(PropZWrite, zWrite);
            mat.SetFloat(PropCull, (float)cull);
            return mat;
        }

        private static GameObject CreateMeshChild(Transform parent, string childName, Mesh mesh, Material mat)
        {
            var go = new GameObject(childName)
            {
                hideFlags = HideFlags.DontSave,
            };
            go.transform.SetParent(parent, false);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = LightProbeUsage.Off;
            mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return go;
        }

        /// <summary>
        /// 构建顶心对齐 (+Y) 的高细分 UV 球：u=0.5,v=0.5 -> (0,+R,0)，+u -> +X，+v -> +Z，零极点拉伸。
        /// </summary>
        private static Mesh BuildTopFacingUvSphere(int lonSegs, int latSegs, float radius, string meshName)
        {
            int cols = lonSegs + 1;
            int rows = latSegs + 1;
            int vertCount = cols * rows;
            var verts = new Vector3[vertCount];
            var norms = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var tris = new int[lonSegs * latSegs * 6];

            int vi = 0;
            for (int y = 0; y < rows; y++)
            {
                float v = y / (float)latSegs;
                float lat = (v - 0.5f) * Mathf.PI;
                float cosLat = Mathf.Cos(lat);
                float sinLat = Mathf.Sin(lat);

                for (int x = 0; x < cols; x++)
                {
                    float u = x / (float)lonSegs;
                    float lon = (u - 0.5f) * (Mathf.PI * 2f);
                    float nx = cosLat * Mathf.Sin(lon);
                    float ny = cosLat * Mathf.Cos(lon);
                    float nz = sinLat;

                    Vector3 n = new Vector3(nx, ny, nz);
                    norms[vi] = n;
                    verts[vi] = n * radius;
                    uvs[vi] = new Vector2(u, v);
                    vi++;
                }
            }

            int ti = 0;
            for (int y = 0; y < latSegs; y++)
            {
                int row0 = y * cols;
                int row1 = (y + 1) * cols;
                for (int x = 0; x < lonSegs; x++)
                {
                    int v00 = row0 + x;
                    int v10 = row0 + x + 1;
                    int v01 = row1 + x;
                    int v11 = row1 + x + 1;

                    // Unity 左手系外法线顺时针缠绕：Cross(v01-v00, v10-v00) = Cross(+Z, +X) = +Y（朝外）
                    tris[ti++] = v00;
                    tris[ti++] = v01;
                    tris[ti++] = v11;
                    tris[ti++] = v00;
                    tris[ti++] = v11;
                    tris[ti++] = v10;
                }
            }

            var mesh = new Mesh
            {
                name = meshName,
                hideFlags = HideFlags.DontSave,
            };
            mesh.vertices = verts;
            mesh.normals = norms;
            mesh.uv = uvs;
            mesh.triangles = tris;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static bool IsFinitePositive(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v) && v > 0.0001f;
        }

        private static void SafeDestroy(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) UnityEngine.Object.Destroy(obj);
            else UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
