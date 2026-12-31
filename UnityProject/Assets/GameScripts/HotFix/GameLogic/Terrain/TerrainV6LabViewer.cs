using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 地球新地形自由飞图验收场漫游组件（仅挂载于 TerrainLab.unity 开发验收场景）。
    /// 已升级为真 3D 球面动态细分星球（默认半径 1200m 可实时调整）：从 10m 贴地草木到 3500m 太空全貌 100% 同体对齐，
    /// 支持无战争迷雾贴地/环绕飞行、拨地球仪 360° 公转、单击任意大洲弧线俯冲落地、8 大地貌机位、昼夜与白盒对比。
    /// </summary>
    public sealed class TerrainV6LabViewer : MonoBehaviour
    {
        public const string DefaultEarthArtPackPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_artpack.asset";
        public const string DefaultEarthWaterProfilePath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset";
        public const string RealisticVolumePath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_realistic_volume.asset";

        [Header("资源与场景绑定")]
        public PlanetArtPack EarthArtPack;
        public PlanetEcoPackV6 EarthEcoPack;
        public TerrainEcologyProfile EcologyProfile;
        public TerrainWaterProfile WaterProfile;
        public Light SunLight;

        [Header("初始参数")]
        public int InitialSeed = 20261228;
        [Range(3, 6)]
        public int ViewRadiusChunks = 4;

        private struct AnchorPlacement
        {
            public Transform Transform;
            public float WorldX;
            public float WorldZ;
            public float LocalCenterY;
            public float GroundOffsetX;
            public float GroundOffsetZ;
        }

        private PlanetRuntimeContext _context;
        private TerrainV6WorldPresenter _presenter;
        private TerrainV6ZoomLodController _zoomLod;
        private PlanetSphereQuadtreeTerrain _sphereTerrain;
        private PlanetRealSphereAtmoCloudRig _atmoCloudRig;
        private TerrainV6CameraGrassStreamer _grassStreamer;
        private TerrainV6EcoPropStreamer _ecoPropStreamer;
        private TerrainV6AmbientDust _ambientDust;
        private float _activePlanetRadiusM = PlanetSphereMath.DefaultRadiusM;
        private float _activeLodDetail = 1.0f;
        private float _activeCloudAltitudeM = 190f;
        private float _pendingRadiusM = -1f;
        private float _radiusDebounceTimer;
        private bool _orbitDragActive;
        private Vector3 _orbitMouseDownPos;
        private Vector3 _orbitLastMousePos;
        private bool _orbitDiveActive;
        private float _orbitDiveElapsed;
        private float _orbitDiveDuration = 1.6f;
        private Vector3 _orbitDiveStartDir = Vector3.up;
        private Vector3 _orbitDiveEndDir = Vector3.up;
        private float _orbitDiveStartAgl = 3400f;
        private float _orbitDiveEndAgl = 45f;
        private Vector3 _camSphereUp = Vector3.up;
        private Vector3 _camLocalForward = new Vector3(0.70710677f, 0f, 0.70710677f);
        private float _camPitchDeg = 55f;
        private float _camAgl = 45f;
        private bool _hasSavedCamOrbitDefaults;
        private CameraClearFlags _origCamClearFlags = CameraClearFlags.Skybox;
        private Color _origCamBgColor;
        private float _origCamFarClip = 1250f;
        private float _origCamNearClip = 0.5f;
        private bool _hasSavedFogBaseline;
        private bool _savedFogEnabled;
        private float _savedFogDensity;
        private float _savedFogStart;
        private float _savedFogEnd;
        private Color _savedFogColor;
        private static readonly Color SpaceBgColor = new Color(0.012f, 0.020f, 0.045f, 1f);
        private const float OrbitModeMinAglM = 650f;
        private const float MaxSphereCamAglM = 4200f;
        private const float MinSphereCamAglM = 3f;
        private const float PresenterMaxAglM = 420f;
        private const float PresenterMaxArcM = 1220f;
        private GameObject _runtimeRoot;
        private GameObject _terrainRoot;
        private GameObject _baseAnchorRoot;
        private GameObject _volumeGo;
        private VolumeProfile _volumeProfile;
        private bool _ownsVolumeProfile;
        private ColorAdjustments _colorAdjustments;
        private Bloom _bloom;
        private Vignette _vignette;
        private readonly List<Material> _ownedMaterials = new List<Material>();
        private readonly List<AnchorPlacement> _anchorPlacements = new List<AnchorPlacement>(8);
        private Camera _cam;

        private int _seed;
        private string _seedInput = "";
        private float _timeOfDay01 = 0.72f; // 默认 18° 暖金下午斜阳长投影
        private bool _useFormalArt = true;
        private bool _showDust = true;
        private bool _showBaseAnchors = false; // 白天画质验收默认隐藏白色测试大盒（需要验夜光可手动勾选）
        private bool _showUi = true;
        private bool _initialized;

        private Vector3 _town0Pos = new Vector3(68f, 0f, 12f);
        private Vector3 _town1Pos = new Vector3(-24f, 0f, 76f);
        private Vector3 _lakeCurvePos = new Vector3(0f, 0f, 18f);
        private Vector3 _lakeCurveCamOffset = new Vector3(-26f, 22f, -24f);
        private Vector3 _mountainCliffPos = new Vector3(135f, 12f, -95f);
        private Vector3 _mountainCliffCamOffset = new Vector3(-36f, 18f, -34f);
        private Vector3 _grasslandPos = new Vector3(-130f, 1f, -95f);
        private Vector3 _grasslandCamOffset = new Vector3(-36f, 24f, -38f);
        private Vector3 _oceanBayPos = new Vector3(190f, -0.45f, 140f);
        private Vector3 _oceanBayCamOffset = new Vector3(-30f, 22f, -26f);
        private Vector3 _currentFocusPos = Vector3.zero;

        private float _smoothedFrame = 1f / 60f;
        private int _lastViewRadius = -1;
        private bool _atmosphereDirty = true;
        private Vector3 _lastAtmoCamPos;
        private Quaternion _lastAtmoCamRot = Quaternion.identity;
        private float _lastAtmoTime = -1f;
        private const float AtmoMoveThresholdSqr = 0.1f * 0.1f;
        private const float AtmoRotThresholdDeg = 0.2f;
        private float _nextHudRefreshTime;
        private bool _hudDirty = true;
        private float _cachedHudTimeOfDay = -1f;
        private int _cachedHudRadius = -1;
        private string _cachedTimeLabel = "当前时刻：00:00";
        private string _cachedRadiusLabel = "显示视野范围：4 圈";
        private string _cachedBiomeLine = string.Empty;
        private string _cachedTerrainLine = string.Empty;
        private string _cachedChunkLine = string.Empty;
        private string _cachedDecalLine = string.Empty;
        private string _cachedSphereLine = string.Empty;

        private Font _font;
        private Texture2D _panelBgTex;
        private GUIStyle _panelStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _toggleStyle;

        public bool HasFakeOrbitalGlobe => false;
        public int ActiveQuadtreeLeafCount => _sphereTerrain != null ? _sphereTerrain.ActiveLeafCount : 0;
        public int ActiveWaterLeafCount => _sphereTerrain != null ? _sphereTerrain.ActiveWaterLeafCount : 0;
        public int MaxActiveQuadtreeLod => _sphereTerrain != null ? _sphereTerrain.MaxActiveLod : 0;
        public float RealPlanetRadiusM => _activePlanetRadiusM;
        public int ActiveChunkCount => _presenter != null ? _presenter.ActiveChunkCount : 0;
        public int ActiveBucketCount => _presenter != null ? _presenter.Renderer.ActiveBucketCount : 0;
        public int TrimCount => _presenter != null ? _presenter.LastTrimInstanceCount : 0;
        public int DecalCount => _presenter != null ? _presenter.LastDecalInstanceCount : 0;
        public int ScatterCount => _presenter != null ? _presenter.LastScatterInstanceCount : 0;
        public int RuinCount => _presenter != null ? _presenter.LastRuinInstanceCount : 0;
        public Vector3 Town0Pos => _town0Pos;
        public Vector3 Town1Pos => _town1Pos;
        public Vector3 LakeCurvePos => _lakeCurvePos;
        public Vector3 MountainCliffPos => _mountainCliffPos;
        public Vector3 MountainCliffCamOffset => _mountainCliffCamOffset;
        public Vector3 GrasslandPos => _grasslandPos;
        public Vector3 GrasslandCamOffset => _grasslandCamOffset;
        public Vector3 OceanBayPos => _oceanBayPos;
        public Vector3 OceanBayCamOffset => _oceanBayCamOffset;

        private void Start()
        {
            Application.runInBackground = true;
            Application.targetFrameRate = 120;
            QualitySettings.vSyncCount = 0;

            EnsureVisualRig();
            _seed = InitialSeed;
            _seedInput = _seed.ToString();
            _lastViewRadius = Mathf.Clamp(ViewRadiusChunks, 3, 6);
            ViewRadiusChunks = _lastViewRadius;
            RebuildWorld(_seed, resetCamera: true);
            _initialized = true;
        }

        /// <summary>供编辑器离屏验收脚本调用：初始化运行时地形与氛围（不依赖进入 Play）。</summary>
        public void InitializeForPreview()
        {
            DisposeRuntime();
            EnsureVisualRig();
            _seed = InitialSeed;
            _seedInput = _seed.ToString();
            _lastViewRadius = Mathf.Clamp(ViewRadiusChunks, 3, 6);
            ViewRadiusChunks = _lastViewRadius;
            RebuildWorld(_seed, resetCamera: true);
            _initialized = true;
        }

        private void OnEnable()
        {
            TerrainEcologyProfile.OnLiveParamsChanged += HandleLiveEcoParamsChanged;
            TerrainEcologyProfile.OnTileParamsChanged += HandleTileEcoParamsChanged;
            TerrainEcologyProfile.OnRegenerateTerrainRequested += HandleRegenerateEcoTerrain;
        }

        private void OnDisable()
        {
            TerrainEcologyProfile.OnLiveParamsChanged -= HandleLiveEcoParamsChanged;
            TerrainEcologyProfile.OnTileParamsChanged -= HandleTileEcoParamsChanged;
            TerrainEcologyProfile.OnRegenerateTerrainRequested -= HandleRegenerateEcoTerrain;
            _zoomLod?.Restore();
            RestoreCamOrbitDefaults();
        }

        private void HandleLiveEcoParamsChanged(TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                EcologyProfile = profile;
                TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            SyncPostProcessingFromEcology(applyPostFromProfile: true);
            ApplyAtmosphereToScene();
        }

        private void HandleTileEcoParamsChanged(TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                EcologyProfile = profile;
                TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            _grassStreamer?.InvalidateAllTiles();
            _ecoPropStreamer?.InvalidateAllTiles();
            SyncPostProcessingFromEcology(applyPostFromProfile: true);
        }

        private void HandleRegenerateEcoTerrain(TerrainEcologyProfile profile)
        {
            if (profile != null)
            {
                EcologyProfile = profile;
                TerrainEcologyProfileBridge.SyncToRuntime(profile);
            }
            if (!_initialized) return;
            RebuildWorld(_seed, resetCamera: false);
        }

        private void SyncPostProcessingFromEcology(bool applyPostFromProfile = false)
        {
            TerrainEcologyParamsBlittable eco = EcologyProfile != null
                ? TerrainEcologyProfileBridge.ToBlittable(EcologyProfile)
                : TerrainEcologySharedParams.Get();
            // 启动/重建时保留 ter_earth_realistic_volume.asset 精心调校的电影级后期参数，
            // 仅在用户于实时调参台主动拖动滑条时才用 Profile 数值实时覆盖。
            if (applyPostFromProfile)
            {
                if (_colorAdjustments != null)
                {
                    _colorAdjustments.postExposure.Override(eco.PostExposure);
                    _colorAdjustments.contrast.Override(eco.PostContrast);
                    _colorAdjustments.saturation.Override(eco.PostSaturation);
                }
                if (_bloom != null)
                {
                    _bloom.intensity.Override(eco.PostBloomIntensity);
                }
                if (_vignette != null)
                {
                    _vignette.intensity.Override(eco.PostVignetteIntensity);
                }
            }
            if (_presenter?.AmbientWindFx != null)
            {
                _presenter.AmbientWindFx.LeafCount = Mathf.RoundToInt(TerrainV6AmbientWindFx.DefaultLeafCount * Mathf.Clamp01(eco.AmbientLeavesDensity));
                _presenter.AmbientWindFx.TumbleweedCount = Mathf.RoundToInt(TerrainV6AmbientWindFx.DefaultTumbleweedCount * Mathf.Clamp01(eco.AmbientTumbleweedDensity));
                _presenter.AmbientWindFx.EnableLeaves = eco.AmbientLeavesDensity > 0.01f;
                _presenter.AmbientWindFx.EnableTumbleweeds = eco.AmbientTumbleweedDensity > 0.01f;
            }
            if (SunLight != null && GetDayFactor() > 0.25f)
            {
                SunLight.intensity = eco.SunIntensity;
            }
        }

        /// <summary>向指定相机提交全部间接合批绘制桶（仅限编辑器离屏截图或自定义相机回调使用）。</summary>
        public void SubmitIndirectForCamera(Camera targetCamera)
        {
            _presenter?.Renderer.SubmitAllIndirectBuckets(targetCamera);
            _presenter?.SubmitAquaticForCamera(targetCamera, 0);
            _ecoPropStreamer?.SubmitForCamera(targetCamera, 0);
            _grassStreamer?.SubmitForCamera(targetCamera, 0);
        }

        /// <summary>
        /// 切换 8 大镜头预设（全部投影至真 3D 球面精确坐标）：
        /// 0=开局原野 (55°)，1=荒漠废墟镇，2=丛林废墟镇，3=自然湖泊与弯道，
        /// 4=阿尔卑斯雪峰全景，5=河谷三段式全景，6=蔚蓝海湾与沙滩，7=河岸冲蚀内凹特写 (55°)。
        /// </summary>
        public void FocusPreset(int presetIndex)
        {
            _orbitDiveActive = false;
            _orbitDragActive = false;
            _presenter?.SetGroundRenderingSuspended(false);
            _presenter?.SetTerrainMeshHiddenForRealSphere(true);
            RestoreCamOrbitDefaults();

            Vector3 lookAt;
            Vector3 camOffset;
            bool preserveLookAtY = false;

            switch (presetIndex)
            {
                case 1:
                    lookAt = _town0Pos;
                    camOffset = new Vector3(-28f, 26f, -30f);
                    break;
                case 2:
                    lookAt = _town1Pos;
                    camOffset = new Vector3(-34f, 30f, -36f);
                    break;
                case 3:
                    lookAt = _lakeCurvePos;
                    camOffset = _lakeCurveCamOffset;
                    break;
                case 4:
                    lookAt = _mountainCliffPos;
                    camOffset = _mountainCliffCamOffset;
                    preserveLookAtY = true;
                    break;
                case 5:
                    lookAt = _grasslandPos;
                    camOffset = _grasslandCamOffset;
                    preserveLookAtY = true;
                    break;
                case 6:
                    lookAt = _oceanBayPos;
                    camOffset = _oceanBayCamOffset;
                    break;
                case 7:
                    lookAt = _grasslandPos;
                    Vector2 hDir = new Vector2(_grasslandCamOffset.x, _grasslandCamOffset.z);
                    if (hDir.sqrMagnitude < 1e-4f) hDir = new Vector2(-0.707f, -0.707f);
                    hDir.Normalize();
                    camOffset = new Vector3(hDir.x * 20f, 20f * 1.428148f, hDir.y * 20f);
                    break;
                default:
                    float h0 = SampleGroundHeight(0f, 0f);
                    lookAt = new Vector3(0f, h0, 0f);
                    camOffset = new Vector3(-22.5f, 45.4f, -22.5f);
                    break;
            }

            float groundAtLook = SampleGroundHeight(lookAt.x, lookAt.z);
            lookAt.y = preserveLookAtY
                ? Mathf.Max(lookAt.y, groundAtLook)
                : Mathf.Max(groundAtLook, TerrainV6Const.DefaultWaterLevelY);

            Vector3 flatCamPos = lookAt + camOffset;
            float camGround = SampleGroundHeight(flatCamPos.x, flatCamPos.z);
            flatCamPos.y = Mathf.Max(flatCamPos.y, Mathf.Max(camGround, TerrainV6Const.DefaultWaterLevelY) + 8f);

            _currentFocusPos = lookAt;

            Vector3 camSpherePos = FlatToSphereVec3(flatCamPos.x, flatCamPos.y, flatCamPos.z, out Vector3 camDir);
            Vector3 lookSpherePos = FlatToSphereVec3(lookAt.x, lookAt.y, lookAt.z, out _);

            _camSphereUp = camDir;
            transform.position = camSpherePos;
            Vector3 viewFwd = (lookSpherePos - camSpherePos);
            if (viewFwd.sqrMagnitude < 1e-5f) viewFwd = -camDir;
            viewFwd.Normalize();
            Vector3 tangentFwd = Vector3.ProjectOnPlane(viewFwd, camDir);
            if (tangentFwd.sqrMagnitude < 1e-5f) tangentFwd = ComputeFallbackTangent(camDir);
            _camLocalForward = tangentFwd.normalized;
            float sinPitch = Mathf.Clamp(-Vector3.Dot(viewFwd, camDir), -1f, 1f);
            _camPitchDeg = Mathf.Clamp(Mathf.Asin(sinPitch) * Mathf.Rad2Deg, 8f, 90f);
            ApplySphereCameraRotation();

            float surfaceAtCam = SampleSphereSurfaceHeightAtDir(camDir, out _);
            _camAgl = Mathf.Max(MinSphereCamAglM, Vector3.Distance(camSpherePos, SphereCenterWS) - (_activePlanetRadiusM + surfaceAtCam));

            SyncFrameAfterPoseChange(buildAllImmediate: true, convergeSteps: 16);
        }

        /// <summary>兼容旧接口：转发至真 3D 球面垂直/高空定位探针。</summary>
        public void SetCameraAltitudeInstantForProbe(float agl)
        {
            SetSphereCameraAltitudeForProbe(agl, _currentFocusPos.x, _currentFocusPos.z);
        }

        /// <summary>
        /// 自动化探针：将相机精确停靠在主大陆平面坐标 (worldX, worldZ) 对应的真 3D 球面法线上方 agl 米，
        /// 垂直俯视该地标并立即收敛四叉树细分，确保 30m→3500m 连续拉升零偏移。
        /// </summary>
        public void SetSphereCameraAltitudeForProbe(float agl, float worldX, float worldZ)
        {
            if (!_initialized || _context == null || _cam == null) return;
            _orbitDiveActive = false;
            _orbitDragActive = false;

            float targetAgl = Mathf.Clamp(agl, MinSphereCamAglM, MaxSphereCamAglM);
            float groundY = SampleGroundHeight(worldX, worldZ);
            float refY = Mathf.Max(groundY, TerrainV6Const.DefaultWaterLevelY);
            _currentFocusPos = new Vector3(worldX, refY, worldZ);

            Vector3 surfaceWS = FlatToSphereVec3(worldX, refY, worldZ, out Vector3 u);
            _camSphereUp = u;
            _camLocalForward = OrthonormalizeTangent(_camLocalForward, u);
            _camPitchDeg = 90f;
            _camAgl = targetAgl;
            transform.position = surfaceWS + u * targetAgl;
            ApplySphereCameraRotation();

            SyncFrameAfterPoseChange(buildAllImmediate: true, convergeSteps: 28);
        }

        /// <summary>自动化探针：驱动球面四叉树立即步进收敛指定轮数。</summary>
        public void StepQuadtreeForProbe(int steps = 24)
        {
            if (_sphereTerrain == null || _cam == null) return;
            _sphereTerrain.StepConvergenceForProbe(_cam, _activeLodDetail, Mathf.Max(1, steps));
        }

        /// <summary>自动化探针：将相机直接移动至星球任意单位方向 sphereDir 上方 agl 米（如背面新大陆）。</summary>
        public void OrbitToDirectionForProbe(Vector3 sphereDir, float agl)
        {
            if (!_initialized || _context == null || _cam == null) return;
            _orbitDiveActive = false;
            _orbitDragActive = false;

            Vector3 u = sphereDir.sqrMagnitude > 1e-6f ? sphereDir.normalized : Vector3.up;
            float targetAgl = Mathf.Clamp(agl, MinSphereCamAglM, MaxSphereCamAglM);
            float elev = SampleSphereSurfaceHeightAtDir(u, out Vector3 surfaceWS);
            float baseRadius = _activePlanetRadiusM + Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY);

            _camSphereUp = u;
            _camLocalForward = OrthonormalizeTangent(ComputeFallbackTangent(u), u);
            _camPitchDeg = 90f;
            _camAgl = targetAgl;
            transform.position = SphereCenterWS + u * (baseRadius + targetAgl);
            ApplySphereCameraRotation();

            PlanetSphereMath.SphereDirToFlat(ToFloat3(u), 0f, 0f, _activePlanetRadiusM, out float wx, out float wz, out _);
            _currentFocusPos = new Vector3(wx, Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY), wz);

            SyncFrameAfterPoseChange(buildAllImmediate: true, convergeSteps: 28);
        }

        /// <summary>自动化探针：将平面世界地标坐标经真 3D 球面映射后投射至相机视口 (u, v, depth)。</summary>
        public Vector3 ProjectWorldLandmarkToViewport(float wx, float wz)
        {
            if (_cam == null) return Vector3.zero;
            float gy = Mathf.Max(SampleGroundHeight(wx, wz), TerrainV6Const.DefaultWaterLevelY);
            Vector3 spherePos = FlatToSphereVec3(wx, gy, wz, out _);
            return _cam.WorldToViewportPoint(spherePos);
        }

        /// <summary>自动化探针：模拟拨地球仪屏幕空间左键拖拽（验证“指哪拉哪”方向）。</summary>
        public void SimulateOrbitDragForProbe(Vector2 screenDeltaPx)
        {
            if (_cam == null) return;
            ApplyOrbitDragDelta(screenDeltaPx, 0.18f);
            UpdateSphereVisualsOnly(Time.unscaledDeltaTime);
        }

        private Vector3 SphereCenterWS => _sphereTerrain != null
            ? _sphereTerrain.SphereCenterWS
            : new Vector3(0f, -_activePlanetRadiusM, 0f);

        private Vector3 FlatToSphereVec3(float wx, float y, float wz, out Vector3 sphereDir)
        {
            Unity.Mathematics.float3 p = PlanetSphereMath.FlatToSpherePos(
                wx, y, wz, 0f, 0f, _activePlanetRadiusM, out Unity.Mathematics.float3 u);
            sphereDir = new Vector3(u.x, u.y, u.z);
            return new Vector3(p.x, p.y, p.z);
        }

        private static Unity.Mathematics.float3 ToFloat3(Vector3 v) => new Unity.Mathematics.float3(v.x, v.y, v.z);

        private float SampleSphereSurfaceHeightAtDir(Vector3 u, out Vector3 surfaceWS)
        {
            if (_sphereTerrain != null && _sphereTerrain.SampleSurfaceAtDir(u, out float elev, out surfaceWS))
            {
                return elev;
            }
            surfaceWS = SphereCenterWS + u.normalized * _activePlanetRadiusM;
            return 0f;
        }

        private static Vector3 ComputeFallbackTangent(Vector3 up)
        {
            Vector3 refAxis = Mathf.Abs(up.z) < 0.9f ? Vector3.forward : Vector3.right;
            Vector3 t = Vector3.ProjectOnPlane(refAxis, up);
            return t.sqrMagnitude > 1e-6f ? t.normalized : Vector3.forward;
        }

        private static Vector3 OrthonormalizeTangent(Vector3 forward, Vector3 up)
        {
            Vector3 t = Vector3.ProjectOnPlane(forward, up);
            if (t.sqrMagnitude < 1e-6f) return ComputeFallbackTangent(up);
            return t.normalized;
        }

        private void ApplySphereCameraRotation()
        {
            Vector3 up = _camSphereUp.sqrMagnitude > 1e-6f ? _camSphereUp.normalized : Vector3.up;
            Vector3 fwd = OrthonormalizeTangent(_camLocalForward, up);
            _camSphereUp = up;
            _camLocalForward = fwd;

            if (_camPitchDeg >= 89.5f)
            {
                transform.rotation = Quaternion.LookRotation(-up, fwd);
                return;
            }
            Vector3 right = Vector3.Cross(up, fwd).normalized;
            Vector3 viewFwd = (Quaternion.AngleAxis(_camPitchDeg, right) * fwd).normalized;
            Vector3 viewUp = Vector3.Cross(viewFwd, right).normalized;
            transform.rotation = Quaternion.LookRotation(viewFwd, viewUp);
        }

        private void ApplyOrbitDragDelta(Vector2 deltaPx, float sensitivity)
        {
            if (_cam == null || deltaPx.sqrMagnitude < 1e-6f) return;
            Vector3 center = SphereCenterWS;
            Vector3 rel = transform.position - center;
            float dist = rel.magnitude;
            if (dist < 1e-3f) return;

            // 向右拖 -> 相机绕 cam.up 正向向左绕球 -> 星球表面在屏幕上向右转；
            // 向上拖 -> 相机绕 cam.right 负向向下绕球 -> 星球表面在屏幕上向上移。
            Quaternion dq = Quaternion.AngleAxis(deltaPx.x * sensitivity, _cam.transform.up)
                          * Quaternion.AngleAxis(-deltaPx.y * sensitivity, _cam.transform.right);

            Vector3 newRel = (dq * rel).normalized * dist;
            _camSphereUp = newRel.normalized;
            _camLocalForward = OrthonormalizeTangent(dq * _camLocalForward, _camSphereUp);
            transform.position = center + newRel;
            transform.rotation = dq * transform.rotation;

            float elev = SampleSphereSurfaceHeightAtDir(_camSphereUp, out _);
            _camAgl = Mathf.Max(MinSphereCamAglM, dist - (_activePlanetRadiusM + Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY)));
            PlanetSphereMath.SphereDirToFlat(ToFloat3(_camSphereUp), 0f, 0f, _activePlanetRadiusM, out float wx, out float wz, out _);
            _currentFocusPos = new Vector3(wx, Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY), wz);
        }

        private void ReadSphereConfig(out float radiusM, out float lodDetail, out float cloudAltM)
        {
            TerrainSeamlessRuntimeConfig cfg = TerrainSeamlessRuntimeConfig.Current;
            if (!cfg.IsInitialized)
            {
                cfg = TerrainSeamlessRuntimeConfig.Default;
            }
            radiusM = (!float.IsNaN(cfg.RealPlanetRadiusM) && !float.IsInfinity(cfg.RealPlanetRadiusM) && cfg.RealPlanetRadiusM > 1f)
                ? Mathf.Clamp(cfg.RealPlanetRadiusM, 600f, 3000f)
                : PlanetSphereMath.DefaultRadiusM;
            lodDetail = (!float.IsNaN(cfg.RealPlanetLodDetail) && !float.IsInfinity(cfg.RealPlanetLodDetail) && cfg.RealPlanetLodDetail > 0.01f)
                ? Mathf.Clamp(cfg.RealPlanetLodDetail, 0.6f, 1.6f)
                : 1.0f;
            cloudAltM = (!float.IsNaN(cfg.RealPlanetCloudAltitudeM) && !float.IsInfinity(cfg.RealPlanetCloudAltitudeM) && cfg.RealPlanetCloudAltitudeM > 1f)
                ? Mathf.Clamp(cfg.RealPlanetCloudAltitudeM, 80f, 420f)
                : 190f;
        }

        private void EnsureSphereRig()
        {
            if (_runtimeRoot == null) return;
            if (_sphereTerrain == null)
            {
                _sphereTerrain = new PlanetSphereQuadtreeTerrain(_runtimeRoot.transform);
            }
            if (_atmoCloudRig == null)
            {
                _atmoCloudRig = new PlanetRealSphereAtmoCloudRig(_runtimeRoot.transform);
            }
        }

        private void SyncFrameAfterPoseChange(bool buildAllImmediate, int convergeSteps)
        {
            EnsureSphereRig();
            ReadSphereConfig(out _, out float lodDetail, out float cloudAltM);
            _activeLodDetail = lodDetail;
            _activeCloudAltitudeM = cloudAltM;

            UpdateCameraClipPlanesForAltitude(_camAgl);

            _zoomLod ??= new TerrainV6ZoomLodController();
            TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                _cam,
                _currentFocusPos,
                _currentFocusPos.y,
                0.016f,
                Vector3.zero,
                isTeleport: true,
                applyCameraOverrides: false);

            // 强制清除旧平面弯曲参数（真 3D 球面零二次下弯）
            Shader.SetGlobalVector("_TerrainCurvatureParams", new Vector4(0f, 0f, 0f, Mathf.Max(120f, _activePlanetRadiusM)));

            bool nearPlayableCore = IsNearPlayableCore(_camSphereUp, _camAgl);
            if (_presenter != null)
            {
                _presenter.SetTerrainMeshHiddenForRealSphere(true);
                if (nearPlayableCore)
                {
                    _presenter.SetGroundRenderingSuspended(false);
                    _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: buildAllImmediate, SunLight);
                    _presenter.UpdateAquaticForCamera(_cam, _currentFocusPos, buildAllImmediate: buildAllImmediate, submitImmediate: true, layer: 0);
                    _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: buildAllImmediate, submitImmediate: true);
                    _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: buildAllImmediate, submitImmediate: true);
                }
                else
                {
                    _presenter.SetGroundRenderingSuspended(true);
                }
            }

            ApplyAtmosphereToScene();
            _zoomLod.ApplyCameraOverrides(_cam);
            ApplyContinuousBackdropAndFx(snap, _camAgl);
            Shader.SetGlobalVector("_TerrainCurvatureParams", new Vector4(0f, 0f, 0f, Mathf.Max(120f, _activePlanetRadiusM)));

            if (_sphereTerrain != null)
            {
                _sphereTerrain.SetCloudAltitudeM(_activeCloudAltitudeM);
                if (convergeSteps > 0)
                {
                    _sphereTerrain.StepConvergenceForProbe(_cam, _activeLodDetail, convergeSteps);
                }
                else
                {
                    _sphereTerrain.UpdateForCamera(_cam, _activeLodDetail);
                }
            }
            UpdateAtmoCloudRig();
        }

        private void UpdateSphereVisualsOnly(float dt)
        {
            UpdateCameraClipPlanesForAltitude(_camAgl);
            Shader.SetGlobalVector("_TerrainCurvatureParams", new Vector4(0f, 0f, 0f, Mathf.Max(120f, _activePlanetRadiusM)));
            _sphereTerrain?.SetCloudAltitudeM(_activeCloudAltitudeM);
            _sphereTerrain?.UpdateForCamera(_cam, _activeLodDetail);
            UpdateAtmoCloudRig();
            ApplyContinuousBackdropAndFx(_zoomLod != null ? _zoomLod.CurrentSnapshot : default, _camAgl);
        }

        private void UpdateAtmoCloudRig()
        {
            if (_atmoCloudRig == null || _cam == null) return;
            Vector3 sunDir = SunLight != null ? -SunLight.transform.forward.normalized : new Vector3(-0.52f, 0.48f, 0.70f).normalized;
            Color sunColor = SunLight != null ? SunLight.color : new Color(1.0f, 0.96f, 0.89f, 1.0f);
            float dayFactor = GetDayFactor();
            _atmoCloudRig.UpdateForView(_cam, SphereCenterWS, _activePlanetRadiusM, _activeCloudAltitudeM, dayFactor, sunDir, sunColor, 1f);
        }

        private bool IsNearPlayableCore(Vector3 sphereDir, float agl)
        {
            if (agl >= PresenterMaxAglM) return false;
            float horizLen = Mathf.Sqrt(sphereDir.x * sphereDir.x + sphereDir.z * sphereDir.z);
            float polarAngle = Mathf.Atan2(horizLen, sphereDir.y);
            float arcDistM = polarAngle * _activePlanetRadiusM;
            return arcDistM <= PresenterMaxArcM;
        }

        private void CaptureCamOrbitDefaultsIfNeeded()
        {
            if (_cam == null || _hasSavedCamOrbitDefaults) return;
            _origCamClearFlags = _cam.clearFlags;
            _origCamBgColor = _cam.backgroundColor;
            _origCamFarClip = _cam.farClipPlane;
            _origCamNearClip = _cam.nearClipPlane;
            _hasSavedCamOrbitDefaults = true;
        }

        private void RestoreCamOrbitDefaults()
        {
            RestoreFogDefaults();
            if (_cam == null || !_hasSavedCamOrbitDefaults) return;
            _cam.clearFlags = _origCamClearFlags;
            _cam.backgroundColor = _origCamBgColor;
            _cam.farClipPlane = _origCamFarClip;
            _cam.nearClipPlane = _origCamNearClip;
        }

        private void CaptureFogBaseline()
        {
            _savedFogEnabled = RenderSettings.fog;
            _savedFogDensity = RenderSettings.fogDensity;
            _savedFogStart = RenderSettings.fogStartDistance;
            _savedFogEnd = RenderSettings.fogEndDistance;
            _savedFogColor = RenderSettings.fogColor;
            _hasSavedFogBaseline = true;
        }

        private void RestoreFogDefaults()
        {
            if (!_hasSavedFogBaseline) return;
            RenderSettings.fog = _savedFogEnabled;
            RenderSettings.fogDensity = _savedFogDensity;
            RenderSettings.fogStartDistance = _savedFogStart;
            RenderSettings.fogEndDistance = _savedFogEnd;
            RenderSettings.fogColor = _savedFogColor;
            _hasSavedFogBaseline = false;
        }

        private void UpdateCameraClipPlanesForAltitude(float agl)
        {
            if (_cam == null) return;
            CaptureCamOrbitDefaultsIfNeeded();
            float wantNear = Mathf.Lerp(0.35f, 8.0f, Mathf.Clamp01((agl - 30f) / 1500f));
            float wantFar = Mathf.Clamp(agl + _activePlanetRadiusM * 2.5f + 1200f, 2000f, 9500f);
            if (Mathf.Abs(_cam.nearClipPlane - wantNear) > 0.02f) _cam.nearClipPlane = wantNear;
            if (Mathf.Abs(_cam.farClipPlane - wantFar) > 5f) _cam.farClipPlane = wantFar;
        }

        private void StartDiveToSphereDir(Vector3 targetSphereDir)
        {
            _orbitDiveActive = true;
            _orbitDiveElapsed = 0f;
            _orbitDiveDuration = 1.65f;
            _orbitDiveStartDir = _camSphereUp.sqrMagnitude > 1e-6f ? _camSphereUp.normalized : Vector3.up;
            _orbitDiveEndDir = targetSphereDir.sqrMagnitude > 1e-6f ? targetSphereDir.normalized : Vector3.up;
            _orbitDiveStartAgl = _camAgl;
            _orbitDiveEndAgl = 45f;
        }

        private void EnsureVisualRig()
        {
            _cam = GetComponent<Camera>();
            if (_cam == null) _cam = Camera.main;
            if (_cam != null)
            {
                CaptureCamOrbitDefaultsIfNeeded();
                _cam.clearFlags = CameraClearFlags.Skybox;
                _cam.fieldOfView = 40f;
                _cam.nearClipPlane = 0.5f;
                _cam.farClipPlane = 1250f;
                var uacd = _cam.GetUniversalAdditionalCameraData();
                if (uacd != null)
                {
                    uacd.renderPostProcessing = true;
                    uacd.renderShadows = true;
                    uacd.requiresDepthOption = CameraOverrideOption.On;
                    uacd.requiresColorOption = CameraOverrideOption.On;
                    uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.Medium;
                }
            }

            if (SunLight == null)
            {
                SunLight = RenderSettings.sun;
            }
            if (SunLight == null)
            {
                var lights = FindObjectsByType<Light>(FindObjectsSortMode.None);
                for (int i = 0; i < lights.Length; i++)
                {
                    if (lights[i].type == LightType.Directional)
                    {
                        SunLight = lights[i];
                        break;
                    }
                }
            }
            if (SunLight != null)
            {
                SunLight.shadows = LightShadows.Soft;
                SunLight.shadowStrength = 0.72f;
                SunLight.shadowBias = 0.025f;
                SunLight.shadowNormalBias = 0.30f;
                RenderSettings.sun = SunLight;
            }

#if UNITY_EDITOR
            if (EarthArtPack == null)
            {
                EarthArtPack = UnityEditor.AssetDatabase.LoadAssetAtPath<PlanetArtPack>(DefaultEarthArtPackPath);
            }
            if (EarthEcoPack == null)
            {
                EarthEcoPack = UnityEditor.AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            }
            if (EcologyProfile == null)
            {
                EcologyProfile = EarthEcoPack != null && EarthEcoPack.DefaultProfile != null
                    ? EarthEcoPack.DefaultProfile
                    : UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
            }
            if (WaterProfile == null)
            {
                WaterProfile = UnityEditor.AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>(DefaultEarthWaterProfilePath);
            }
#endif
            if (WaterProfile != null)
            {
                WaterProfile.ApplyLiveShaderGlobals();
            }
            TerrainWaterInteractSystem.WaterLevelY = TerrainV6Const.DefaultWaterLevelY;
            TerrainWaterInteractSystem.EnsureInstance();

            if (EcologyProfile != null)
            {
                EcologyProfile.ApplyToRuntime(notifyLive: false, notifyTiles: false);
                TerrainEcologyProfileBridge.SyncToRuntime(EcologyProfile);
            }
            else
            {
                TerrainEcologyParamsBlittable defEco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
                TerrainEcologySharedParams.Set(in defEco);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in defEco);
            }

            if (_runtimeRoot == null)
            {
                _runtimeRoot = new GameObject("_TerrainV6LabRuntime");
            }

            if (_volumeGo == null)
            {
                // 优先复用场景内已挂或磁盘正式写实后期配置（priority=10 高于 PostProcessView 默认 0）
                Volume existingVol = null;
                var existingGo = GameObject.Find("TerrainLab_GlobalVolume");
                if (existingGo != null) existingVol = existingGo.GetComponent<Volume>();

                VolumeProfile loadedAsset = null;
#if UNITY_EDITOR
                loadedAsset = UnityEditor.AssetDatabase.LoadAssetAtPath<VolumeProfile>(RealisticVolumePath);
#endif
                if (existingVol != null && existingVol.sharedProfile != null)
                {
                    _volumeGo = existingGo;
                    _volumeProfile = Instantiate(existingVol.sharedProfile);
                    _volumeProfile.name = "TerrainLab_VolumeProfile_Runtime";
                    _ownsVolumeProfile = true;
                    existingVol.priority = 10f;
                    existingVol.profile = _volumeProfile;
                }
                else if (loadedAsset != null)
                {
                    _volumeProfile = Instantiate(loadedAsset);
                    _volumeProfile.name = "TerrainLab_VolumeProfile_Runtime";
                    _ownsVolumeProfile = true;
                    _volumeGo = new GameObject("TerrainLab_GlobalVolume_Runtime");
                    _volumeGo.transform.SetParent(_runtimeRoot.transform, false);
                    var vol = _volumeGo.AddComponent<Volume>();
                    vol.isGlobal = true;
                    vol.priority = 10f;
                    vol.profile = _volumeProfile;
                }
                else
                {
                    _volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                    _volumeProfile.name = "TerrainLab_VolumeProfile_Fallback";
                    _ownsVolumeProfile = true;
                    var tm = _volumeProfile.Add<Tonemapping>(true);
                    tm.mode.Override(TonemappingMode.ACES);
                    var ca = _volumeProfile.Add<ColorAdjustments>(true);
                    ca.postExposure.Override(0.16f);
                    ca.contrast.Override(22.0f);
                    ca.saturation.Override(6.0f);
                    ca.colorFilter.Override(new Color(1.01f, 0.992f, 0.955f, 1f));
                    var wb = _volumeProfile.Add<WhiteBalance>(true);
                    wb.temperature.Override(7.0f);
                    wb.tint.Override(-2.0f);
                    var st = _volumeProfile.Add<SplitToning>(true);
                    st.shadows.Override(new Color(0.32f, 0.44f, 0.60f, 1f));
                    st.highlights.Override(new Color(0.66f, 0.57f, 0.42f, 1f));
                    st.balance.Override(-16f);
                    var smh = _volumeProfile.Add<ShadowsMidtonesHighlights>(true);
                    smh.shadows.Override(new Vector4(0.88f, 0.92f, 0.98f, -0.08f));
                    smh.midtones.Override(new Vector4(1.00f, 1.00f, 0.98f, 0.02f));
                    smh.highlights.Override(new Vector4(1.06f, 1.02f, 0.94f, 0.05f));
                    var bl = _volumeProfile.Add<Bloom>(true);
                    bl.threshold.Override(0.76f);
                    bl.intensity.Override(0.46f);
                    bl.scatter.Override(0.68f);
                    bl.clamp.Override(6.5f);
                    bl.highQualityFiltering.Override(true);
                    var vig = _volumeProfile.Add<Vignette>(true);
                    vig.intensity.Override(0.24f);
                    vig.smoothness.Override(0.52f);

                    _volumeGo = new GameObject("TerrainLab_GlobalVolume_Runtime");
                    _volumeGo.transform.SetParent(_runtimeRoot.transform, false);
                    var vol = _volumeGo.AddComponent<Volume>();
                    vol.isGlobal = true;
                    vol.priority = 10f;
                    vol.sharedProfile = _volumeProfile;
                }

                _volumeProfile.TryGet(out _colorAdjustments);
                _volumeProfile.TryGet(out _bloom);
                _volumeProfile.TryGet(out _vignette);
            }

            if (_baseAnchorRoot == null)
            {
                _baseAnchorRoot = new GameObject("TerrainLab_BaseEmissiveAnchors");
                _baseAnchorRoot.transform.SetParent(_runtimeRoot.transform, false);
                BuildBaseEmissiveAnchors(_baseAnchorRoot.transform);
            }
            _baseAnchorRoot.SetActive(_showBaseAnchors);

            if (_ambientDust == null)
            {
                _ambientDust = new TerrainV6AmbientDust(_runtimeRoot.transform);
            }
            _ambientDust.SetVisible(_showDust);

            if (_font == null && Application.isPlaying)
            {
                _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 15);
            }
        }

        private void RebuildWorld(int seed, bool resetCamera)
        {
            _seed = seed;
            _seedInput = _seed.ToString();

            _grassStreamer?.Dispose();
            _grassStreamer = null;
            _ecoPropStreamer?.Dispose();
            _ecoPropStreamer = null;
            _presenter?.Dispose();
            _presenter = null;
            _context?.Dispose();
            _context = null;

            if (_terrainRoot != null)
            {
                SafeDestroy(_terrainRoot);
                _terrainRoot = null;
            }

            _terrainRoot = new GameObject($"TerrainLab_World_{_seed}");
            _terrainRoot.transform.SetParent(_runtimeRoot.transform, false);

            CompiledPlanetGenData data = TerrainV6Config.LoadOrBuildDefault("earth", unchecked((uint)_seed), 0, 0, true);
            _context = new PlanetRuntimeContext(data);

            bool useFormal = _useFormalArt && EarthArtPack != null;
            if (useFormal)
            {
                _context.BindVisualTheme(new TerrainVisualThemeResolver("earth", EarthArtPack, TerrainVisualMode.Formal));
            }
            else
            {
                _context.BindVisualTheme(new TerrainVisualThemeResolver("earth", null, TerrainVisualMode.Whitebox));
            }

            ReadSphereConfig(out float cfgRadius, out float cfgLod, out float cfgCloudAlt);
            _activePlanetRadiusM = cfgRadius;
            _activeLodDetail = cfgLod;
            _activeCloudAltitudeM = cfgCloudAlt;
            _pendingRadiusM = -1f;
            _radiusDebounceTimer = 0f;

            _presenter = new TerrainV6WorldPresenter(_context, _terrainRoot.transform, 256);
            _presenter.SetTerrainMeshHiddenForRealSphere(true);
            _presenter.SetSphereProjection(true, _activePlanetRadiusM, 0f, 0f);
            if (useFormal)
            {
                _presenter.ConfigureEcologyExtensions(EarthArtPack, EarthEcoPack, _cam != null ? _cam.transform : transform);
                _grassStreamer = new TerrainV6CameraGrassStreamer(_context, EarthArtPack, EarthEcoPack, _presenter.Renderer.OriginOffset);
                _grassStreamer.SetSphereProjection(true, _activePlanetRadiusM, 0f, 0f);
                _ecoPropStreamer = new TerrainV6EcoPropStreamer(_context, EarthArtPack, EarthEcoPack, _presenter.Renderer.OriginOffset);
                _ecoPropStreamer.SetSphereProjection(true, _activePlanetRadiusM, 0f, 0f);
            }
            EnsureSphereRig();
            _sphereTerrain.Rebuild(_context.Source.Plan, _activePlanetRadiusM, _context.WhiteTideActivated, EarthArtPack, useFormal);
            _sphereTerrain.SetCloudAltitudeM(_activeCloudAltitudeM);
            SyncPostProcessingFromEcology();
            LocateSamplePoints();
            AlignBaseAnchorsToGround();

            if (resetCamera)
            {
                FocusPreset(0);
            }
            else
            {
                float elev = SampleSphereSurfaceHeightAtDir(_camSphereUp, out Vector3 surfaceWS);
                float baseR = _activePlanetRadiusM + Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY);
                transform.position = SphereCenterWS + _camSphereUp * (baseR + _camAgl);
                ApplySphereCameraRotation();
                SyncFrameAfterPoseChange(buildAllImmediate: true, convergeSteps: 16);
            }
        }

        private void LocateSamplePoints()
        {
            _town0Pos = new Vector3(68f, 0f, 12f);
            _town1Pos = new Vector3(-24f, 0f, 76f);
            _lakeCurvePos = new Vector3(-0.5f, 0f, 16.5f);
            _lakeCurveCamOffset = new Vector3(-26f, 22f, -24f);
            _mountainCliffPos = new Vector3(135f, 12f, -95f);
            _mountainCliffCamOffset = new Vector3(-36f, 18f, -34f);
            _grasslandPos = new Vector3(-130f, 1f, -95f);
            _grasslandCamOffset = new Vector3(-36f, 24f, -38f);
            _oceanBayPos = new Vector3(190f, TerrainV6Const.DefaultWaterLevelY, 140f);
            _oceanBayCamOffset = new Vector3(-30f, 22f, -26f);

            if (_context?.Source == null) return;
            TerrainV6MacroPlan plan = _context.Source.Plan;

            // 1~2. 两座废墟城镇
            var lms = plan.Landmarks;
            if (lms.IsCreated)
            {
                for (int i = 0; i < lms.Length; i++)
                {
                    if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter)
                    {
                        float gy = SampleGroundHeight(lms[i].OriginX, lms[i].OriginY);
                        if (lms[i].ParentTownId == 0) _town0Pos = new Vector3(lms[i].OriginX, gy, lms[i].OriginY);
                        else if (lms[i].ParentTownId == 1) _town1Pos = new Vector3(lms[i].OriginX, gy, lms[i].OriginY);
                    }
                }
            }

            // 3. 自然湖泊与弯道
            float bestLakeScore = -1f;
            Vector3 bestLakePt = new Vector3(-0.5f, SampleGroundHeight(-0.5f, 16.5f), 16.5f);
            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.LakeBasin && z.Kind != MacroZoneKind.RiverChannel) continue;
                    float cx = (z.Ax + z.Bx) * 0.5f;
                    float cz = (z.Ay + z.By) * 0.5f;
                    float dist = Mathf.Sqrt(cx * cx + cz * cz);
                    if (dist > 150f) continue;

                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, cx, cz);
                    if (s.WaterDepth < 0.15f) continue;

                    float score = (z.Kind == MacroZoneKind.LakeBasin ? 3.0f : 2.0f) + Mathf.Clamp01(s.WaterDepth) * 2.0f - dist * 0.012f;
                    for (int k = 0; k < 8; k++)
                    {
                        float ang = k * (Mathf.PI * 0.25f);
                        float px = cx + Mathf.Cos(ang) * Mathf.Max(8f, z.Radius * 0.85f);
                        float pz = cz + Mathf.Sin(ang) * Mathf.Max(8f, z.Radius * 0.85f);
                        ContinuousTerrainSample edgeS = TerrainV6ContinuousField.Sample(plan, px, pz);
                        if (edgeS.RoadMask > 0.25f)
                        {
                            score += 4.0f;
                            cx = (cx + px) * 0.5f;
                            cz = (cz + pz) * 0.5f;
                            break;
                        }
                    }

                    if (score > bestLakeScore)
                    {
                        bestLakeScore = score;
                        bestLakePt = new Vector3(cx, Mathf.Max(SampleGroundHeight(cx, cz), TerrainV6Const.DefaultWaterLevelY), cz);
                    }
                }
            }
            _lakeCurvePos = bestLakePt;

            // 4. 高山与大悬崖（检索 distCore >= 78m 的 16~26m 最高峰 + 迎阳陡峭岩壁机位）
            LocateMountainCliff(plan, out _mountainCliffPos, out _mountainCliffCamOffset);

            // 5. 广袤大草原（优先锁定近中景 90~220m 内的 TemperateValley 宽阔草甸斑块）
            LocateGrassland(plan, out _grasslandPos, out _grasslandCamOffset);

            // 6. 蔚蓝海湾与沙滩（沿 OceanSector 方位自动贴海陆交界金沙滩）
            LocateOceanBay(plan, out _oceanBayPos, out _oceanBayCamOffset);
        }

        private void LocateMountainCliff(TerrainV6MacroPlan plan, out Vector3 lookAt, out Vector3 camOffset)
        {
            Vector3 sunToLight = -(Quaternion.Euler(26f, 138f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;

            float bestPeakScore = -1e6f;
            float peakX = 135f, peakZ = -95f, peakH = 22f;

            // 直接锁定活跃场景内的棱角硬岩雪山（19~31m），不再指向远景 FarRing 背景板
            for (int gz = -220; gz <= 220; gz += 12)
            {
                for (int gx = -220; gx <= 220; gx += 12)
                {
                    float dist = Mathf.Sqrt(gx * gx + gz * gz);
                    if (dist < 72f || dist > 220f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                    if (s.IsOcean != 0 || s.Height < 10.0f) continue;

                    float score = s.Height * 1.90f + Mathf.Min(s.SlopeGrade, 1.4f) * 9.0f - Mathf.Abs(dist - 140f) * 0.03f;
                    if (score > bestPeakScore)
                    {
                        bestPeakScore = score;
                        peakX = gx;
                        peakZ = gz;
                        peakH = s.Height;
                    }
                }
            }

            // 朝核心侧/向阳面选取低仰近中景机位，看清场景内硬朗岩面折角与山顶积雪
            Vector2 toCore = new Vector2(-peakX, -peakZ);
            if (toCore.sqrMagnitude < 1e-4f) toCore = new Vector2(-0.72f, -0.69f);
            toCore.Normalize();
            Vector2 bestOutDir = (toCore * 0.65f + sunXZ * 0.35f).normalized;

            float aimY = Mathf.Max(6f, peakH * 0.56f);
            lookAt = new Vector3(peakX, aimY, peakZ);
            float viewDist = Mathf.Clamp(peakH * 2.15f, 44f, 78f);
            float camRise = Mathf.Clamp(peakH * 0.25f - aimY + 12f, -6f, 14f);
            camOffset = new Vector3(bestOutDir.x * viewDist, camRise, bestOutDir.y * viewDist);
        }

        private void LocateGrassland(TerrainV6MacroPlan plan, out Vector3 lookAt, out Vector3 camOffset)
        {
            Vector3 sunToLight = -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;

            float bestScore = -1e6f;
            Vector3 bestLook = new Vector3(-60f, TerrainV6Const.DefaultWaterLevelY + 0.4f, -40f);
            Vector2 bestCamDirXZ = new Vector2(-0.707f, -0.707f);
            bool foundValley = false;

            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.RiverChannel || z.Radius < 8) continue;
                    float mx = (z.Ax + z.Bx) * 0.5f;
                    float mz = (z.Ay + z.By) * 0.5f;
                    float distCore = Mathf.Sqrt(mx * mx + mz * mz);
                    if (distCore < 48f || distCore > 128f) continue;

                    Vector2 segDir = new Vector2(z.Bx - z.Ax, z.By - z.Ay);
                    if (segDir.sqrMagnitude < 1f) continue;
                    segDir.Normalize();
                    Vector2 perp = new Vector2(-segDir.y, segDir.x);

                    ContinuousTerrainSample cS = TerrainV6ContinuousField.Sample(plan, mx, mz);
                    if (cS.IsOcean != 0 || (cS.DominantBiome != BiomeIdV6.TemperateValley && cS.DominantBiome != BiomeIdV6.ReturnValley)) continue;

                    float maxBankH = -10f;
                    float minBedH = 10f;
                    float maxSunlitSlope = 0f;
                    Vector2 sunlitBankDir = perp;
                    int waterSamples = 0;
                    int barSamples = 0;
                    bool hitRoad = false;

                    for (int step = -18; step <= 18; step += 2)
                    {
                        float px = mx + perp.x * step;
                        float pz = mz + perp.y * step;
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, px, pz);
                        if (s.Height > maxBankH) maxBankH = s.Height;
                        if (s.Height < minBedH) minBedH = s.Height;
                        if (Mathf.Abs(step) <= 10)
                        {
                            if (s.WaterDepth > 0.08f) waterSamples++;
                            else if (s.WaterDepth >= -0.38f) barSamples++;
                            if (s.RoadMask > 0.35f) hitRoad = true;
                        }
                        if (s.SlopeGrade > 0.52f)
                        {
                            Vector2 nXZ = new Vector2(s.Normal.x, s.Normal.z);
                            if (nXZ.sqrMagnitude > 1e-4f)
                            {
                                nXZ.Normalize();
                                float lit = Vector2.Dot(nXZ, sunXZ);
                                float bankMetric = Mathf.Min(s.SlopeGrade, 1.30f) * (0.65f + 0.55f * Mathf.Clamp01(lit + 0.25f));
                                if (bankMetric > maxSunlitSlope)
                                {
                                    maxSunlitSlope = bankMetric;
                                    sunlitBankDir = nXZ;
                                }
                            }
                        }
                    }

                    float relief = maxBankH - minBedH;
                    if (relief < 2.4f || waterSamples == 0) continue;

                    float score = Mathf.Clamp(relief, 0f, 4.6f) * 8.5f
                                  + maxSunlitSlope * 18.0f
                                  + Mathf.Min(waterSamples, 4) * 3.0f
                                  + Mathf.Min(barSamples, 4) * 3.5f
                                  - (hitRoad ? 25f : 0f)
                                  - Mathf.Abs(distCore - 88f) * 0.10f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestLook = new Vector3(mx, Mathf.Max(SampleGroundHeight(mx, mz), TerrainV6Const.DefaultWaterLevelY) + 0.4f, mz);
                        // 镜头置于迎向受光黄土陡坎的斜后侧，沿 S 型河谷对角掠望
                        Vector2 viewDir = (sunlitBankDir * 0.78f - segDir * 0.62f).normalized;
                        bestCamDirXZ = viewDir;
                        foundValley = true;
                    }
                }
            }

            if (foundValley)
            {
                // 三段式黄金全景构图：俯角 ~20°、距 82m（前景冲蚀河岸与活水 → 中景起伏小山包/高草/树团 → 远景阿尔卑斯雪峰天际线）
                const float horizR = 82.0f;
                lookAt = new Vector3(bestLook.x, bestLook.y + 2.2f, bestLook.z);
                camOffset = new Vector3(bestCamDirXZ.x * horizR, 30.0f, bestCamDirXZ.y * horizR);
                return;
            }

            camOffset = new Vector3(-58.0f, 30.0f, -58.0f);
            float gx = -130f, gz = -95f;
            if (plan.Zones.IsCreated)
            {
                float patchBest = -1e6f;
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.NaturalBiomePatch || z.BiomeId != BiomeIdV6.TemperateValley) continue;
                    float dist = Mathf.Sqrt((float)z.Ax * z.Ax + (float)z.Ay * z.Ay);
                    float score = (z.Radius >= 65 ? 120f : 0f) + z.Radius * 1.2f - Mathf.Abs(dist - 155f) * 0.35f;
                    if (score > patchBest)
                    {
                        patchBest = score;
                        gx = z.Ax;
                        gz = z.Ay;
                    }
                }
            }
            lookAt = new Vector3(gx, SampleGroundHeight(gx, gz), gz);
        }

        private void LocateOceanBay(TerrainV6MacroPlan plan, out Vector3 lookAt, out Vector3 camOffset)
        {
            float oceanMidDeg = 42f;
            float coastDist = 210f;
            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind == MacroZoneKind.OceanSector)
                    {
                        oceanMidDeg = (int)z.SubSeed;
                        coastDist = Mathf.Max(130f, z.Radius);
                        break;
                    }
                }
            }

            float bestScore = -1e6f;
            Vector2 bestShore = new Vector2(Mathf.Cos(oceanMidDeg * Mathf.Deg2Rad), Mathf.Sin(oceanMidDeg * Mathf.Deg2Rad)) * coastDist;
            Vector2 bestOutDir = bestShore.normalized;

            float[] degOffsets = { 0f, -10f, 10f, -20f, 20f };
            for (int a = 0; a < degOffsets.Length; a++)
            {
                float rad = (oceanMidDeg + degOffsets[a]) * Mathf.Deg2Rad;
                Vector2 dir = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
                float prevH = 10f;
                for (float r = Mathf.Max(90f, coastDist - 75f); r <= coastDist + 95f; r += 4f)
                {
                    Vector2 p = dir * r;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, p.x, p.y);
                    if (prevH > TerrainV6Const.DefaultWaterLevelY && s.Height <= TerrainV6Const.DefaultWaterLevelY)
                    {
                        ContinuousTerrainSample dryS = TerrainV6ContinuousField.Sample(plan, p.x - dir.x * 10f, p.y - dir.y * 10f);
                        float score = 15f - dryS.SlopeGrade * 18f - Mathf.Abs(degOffsets[a]) * 0.15f;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestShore = p + dir * 6f;
                            bestOutDir = dir;
                        }
                        break;
                    }
                    prevH = s.Height;
                }
            }

            Vector2 sideDir = new Vector2(-bestOutDir.y, bestOutDir.x);
            lookAt = new Vector3(bestShore.x, TerrainV6Const.DefaultWaterLevelY, bestShore.y);
            Vector2 camXZ = -bestOutDir * 32f + sideDir * 24f;
            camOffset = new Vector3(camXZ.x, 22f, camXZ.y);
        }

        private void AlignBaseAnchorsToGround()
        {
            for (int i = 0; i < _anchorPlacements.Count; i++)
            {
                AnchorPlacement ap = _anchorPlacements[i];
                if (ap.Transform == null) continue;
                float groundY = SampleGroundHeight(ap.GroundOffsetX, ap.GroundOffsetZ);
                Vector3 pos = FlatToSphereVec3(ap.WorldX, groundY + ap.LocalCenterY, ap.WorldZ, out Vector3 u);
                ap.Transform.position = pos;
                Unity.Mathematics.quaternion q = PlanetSphereMath.SphereUpRotation(ToFloat3(u));
                ap.Transform.rotation = new Quaternion(q.value.x, q.value.y, q.value.z, q.value.w);
            }
        }

        private void Update()
        {
            if (!_initialized || _presenter == null || _context == null) return;

            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            _smoothedFrame = Mathf.Lerp(_smoothedFrame, dt, 0.05f);

            // 调参台实时联动：精细度与云壳高度逐帧生效，半径变化防抖 0.25s 后重建整颗球体
            ReadSphereConfig(out float cfgRadius, out float cfgLod, out float cfgCloudAlt);
            _activeLodDetail = cfgLod;
            _activeCloudAltitudeM = cfgCloudAlt;
            if (Mathf.Abs(cfgRadius - _activePlanetRadiusM) > 1.0f)
            {
                if (Mathf.Abs(cfgRadius - _pendingRadiusM) > 1.0f)
                {
                    _pendingRadiusM = cfgRadius;
                    _radiusDebounceTimer = 0.25f;
                }
                else
                {
                    _radiusDebounceTimer -= dt;
                    if (_radiusDebounceTimer <= 0f)
                    {
                        RebuildWorld(_seed, resetCamera: false);
                        return;
                    }
                }
            }
            else
            {
                _pendingRadiusM = -1f;
            }

            if (Input.GetKeyDown(KeyCode.Tab)) _showUi = !_showUi;
            if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Alpha1)) FocusPreset(0);
            if (Input.GetKeyDown(KeyCode.Alpha2)) FocusPreset(1);
            if (Input.GetKeyDown(KeyCode.Alpha3)) FocusPreset(2);
            if (Input.GetKeyDown(KeyCode.Alpha4)) FocusPreset(3);
            if (Input.GetKeyDown(KeyCode.Alpha5)) FocusPreset(4);
            if (Input.GetKeyDown(KeyCode.Alpha6)) FocusPreset(5);
            if (Input.GetKeyDown(KeyCode.Alpha7)) FocusPreset(6);
            if (Input.GetKeyDown(KeyCode.Alpha8)) FocusPreset(7);
            if (Input.GetKeyDown(KeyCode.Alpha9))
            {
                if (_camAgl >= OrbitModeMinAglM) FocusPreset(0);
                else SetSphereCameraAltitudeForProbe(3400f, _currentFocusPos.x, _currentFocusPos.z);
                return;
            }

            EnsureSphereRig();

            if (_orbitDiveActive)
            {
                _orbitDiveElapsed += dt;
                float t = Mathf.Clamp01(_orbitDiveElapsed / Mathf.Max(0.1f, _orbitDiveDuration));
                float eased = t * t * (3f - 2f * t);
                Vector3 nextDir = Vector3.Slerp(_orbitDiveStartDir, _orbitDiveEndDir, eased).normalized;
                float nextAgl = Mathf.Lerp(_orbitDiveStartAgl, _orbitDiveEndAgl, eased);
                float elev = SampleSphereSurfaceHeightAtDir(nextDir, out _);
                float baseR = _activePlanetRadiusM + Mathf.Max(elev, TerrainV6Const.DefaultWaterLevelY);
                _camSphereUp = nextDir;
                _camLocalForward = OrthonormalizeTangent(_camLocalForward, nextDir);
                _camPitchDeg = Mathf.Lerp(90f, 55f, eased);
                _camAgl = nextAgl;
                transform.position = SphereCenterWS + nextDir * (baseR + nextAgl);
                ApplySphereCameraRotation();
                if (t >= 1f) _orbitDiveActive = false;
            }
            else
            {
                bool allowOrbitControls = _camAgl >= OrbitModeMinAglM && _sphereTerrain != null;
                if (allowOrbitControls)
                {
                    if (Input.GetMouseButtonDown(0))
                    {
                        _orbitDragActive = true;
                        _orbitMouseDownPos = Input.mousePosition;
                        _orbitLastMousePos = Input.mousePosition;
                    }
                    else if (_orbitDragActive && Input.GetMouseButton(0))
                    {
                        Vector3 delta = Input.mousePosition - _orbitLastMousePos;
                        _orbitLastMousePos = Input.mousePosition;
                        ApplyOrbitDragDelta(new Vector2(delta.x, delta.y), 0.18f);
                    }
                    else if (_orbitDragActive && Input.GetMouseButtonUp(0))
                    {
                        _orbitDragActive = false;
                        if ((Input.mousePosition - _orbitMouseDownPos).sqrMagnitude <= 36f && _cam != null)
                        {
                            if (_sphereTerrain.TryRaycastSurface(_cam.ScreenPointToRay(Input.mousePosition), 15000f, out _, out Vector3 hitDir, out _))
                            {
                                StartDiveToSphereDir(hitDir);
                            }
                        }
                    }
                }
                else
                {
                    _orbitDragActive = false;
                }

                if (Input.GetMouseButton(1))
                {
                    float dYaw = Input.GetAxisRaw("Mouse X") * 2.2f;
                    float dPitch = Input.GetAxisRaw("Mouse Y") * 2.2f;
                    _camLocalForward = OrthonormalizeTangent(Quaternion.AngleAxis(dYaw, _camSphereUp) * _camLocalForward, _camSphereUp);
                    _camPitchDeg = Mathf.Clamp(_camPitchDeg - dPitch, 8f, 90f);
                    ApplySphereCameraRotation();
                }

                // 球面切平面移动与对数平滑滚轮缩放
                float altBoost = Mathf.Lerp(1f, 9f, Mathf.Clamp01((_camAgl - 30f) / 1400f));
                float speed = (Input.GetKey(KeyCode.LeftShift) ? 95f : 36f) * altBoost * dt;
                Vector3 tanFwd = _camLocalForward;
                Vector3 tanRight = Vector3.Cross(_camSphereUp, tanFwd).normalized;
                Vector3 move = Vector3.zero;
                if (Input.GetKey(KeyCode.W)) move += tanFwd;
                if (Input.GetKey(KeyCode.S)) move -= tanFwd;
                if (Input.GetKey(KeyCode.D)) move += tanRight;
                if (Input.GetKey(KeyCode.A)) move -= tanRight;

                float vertDelta = 0f;
                if (Input.GetKey(KeyCode.E)) vertDelta += speed;
                if (Input.GetKey(KeyCode.Q)) vertDelta -= speed;

                float scroll = Input.mouseScrollDelta.y;
                if (Mathf.Abs(scroll) > 1e-4f)
                {
                    float scaleFactor = Mathf.Exp(-scroll * 0.16f);
                    _camAgl = Mathf.Clamp(_camAgl * scaleFactor, MinSphereCamAglM, MaxSphereCamAglM);
                }
                _camAgl = Mathf.Clamp(_camAgl + vertDelta, MinSphereCamAglM, MaxSphereCamAglM);

                if (move.sqrMagnitude > 1e-6f)
                {
                    move.Normalize();
                    Vector3 oldUp = _camSphereUp;
                    float arcStep = speed / Mathf.Max(100f, _activePlanetRadiusM);
                    Vector3 newUp = (oldUp + move * arcStep).normalized;
                    Quaternion transport = Quaternion.FromToRotation(oldUp, newUp);
                    _camSphereUp = newUp;
                    _camLocalForward = OrthonormalizeTangent(transport * _camLocalForward, newUp);
                }

                float groundElev = SampleSphereSurfaceHeightAtDir(_camSphereUp, out _);
                float baseR = _activePlanetRadiusM + Mathf.Max(groundElev, TerrainV6Const.DefaultWaterLevelY);
                transform.position = SphereCenterWS + _camSphereUp * (baseR + _camAgl);
                ApplySphereCameraRotation();
            }

            PlanetSphereMath.SphereDirToFlat(ToFloat3(_camSphereUp), 0f, 0f, _activePlanetRadiusM, out float fx, out float fz, out _);
            float focusGroundY = SampleGroundHeight(fx, fz);
            _currentFocusPos = new Vector3(fx, Mathf.Max(focusGroundY, TerrainV6Const.DefaultWaterLevelY), fz);

            bool radiusChanged = ViewRadiusChunks != _lastViewRadius;
            if (radiusChanged) _lastViewRadius = ViewRadiusChunks;

            UpdateCameraClipPlanesForAltitude(_camAgl);

            _zoomLod ??= new TerrainV6ZoomLodController();
            TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                _cam,
                _currentFocusPos,
                focusGroundY,
                dt,
                Vector3.zero,
                isTeleport: false,
                applyCameraOverrides: false);

            Shader.SetGlobalVector("_TerrainCurvatureParams", new Vector4(0f, 0f, 0f, Mathf.Max(120f, _activePlanetRadiusM)));

            bool nearPlayableCore = IsNearPlayableCore(_camSphereUp, _camAgl);
            if (nearPlayableCore)
            {
                _presenter.SetTerrainMeshHiddenForRealSphere(true);
                _presenter.SetGroundRenderingSuspended(false);
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, dt, buildAllImmediate: radiusChanged, SunLight);
                _presenter.UpdateAquaticForCamera(_cam, _currentFocusPos, buildAllImmediate: radiusChanged, submitImmediate: true, layer: 0);
                _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: radiusChanged, submitImmediate: true);
                _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: radiusChanged, submitImmediate: true);
                ApplyAtmosphereIfDirty();
            }
            else
            {
                _presenter.SetGroundRenderingSuspended(true);
            }

            _zoomLod.ApplyCameraOverrides(_cam);
            ApplyContinuousBackdropAndFx(snap, _camAgl);
            Shader.SetGlobalVector("_TerrainCurvatureParams", new Vector4(0f, 0f, 0f, Mathf.Max(120f, _activePlanetRadiusM)));

            _sphereTerrain.SetCloudAltitudeM(_activeCloudAltitudeM);
            _sphereTerrain.UpdateForCamera(_cam, _activeLodDetail);
            UpdateAtmoCloudRig();
        }

        private void ApplyContinuousBackdropAndFx(in TerrainV6ZoomLodSnapshot snap, float agl)
        {
            float skyFadeT = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((agl - 160f) / 590f));
            bool useSolidBackdrop = agl >= 160f || (snap.IsValid && (snap.DisableSkybox || snap.Tier >= 3));

            if (_cam != null)
            {
                CaptureCamOrbitDefaultsIfNeeded();
                if (useSolidBackdrop)
                {
                    if (_cam.clearFlags != CameraClearFlags.SolidColor)
                    {
                        _cam.clearFlags = CameraClearFlags.SolidColor;
                    }
                    _cam.backgroundColor = Color.Lerp(_origCamBgColor, SpaceBgColor, skyFadeT);
                }
                else
                {
                    _cam.backgroundColor = _origCamBgColor;
                }
            }

            if (skyFadeT > 0.01f)
            {
                if (!_hasSavedFogBaseline)
                {
                    CaptureFogBaseline();
                }
                float fogKeep = 1f - skyFadeT;
                RenderSettings.fog = _savedFogEnabled && fogKeep > 0.01f;
                RenderSettings.fogDensity = _savedFogDensity * fogKeep;
                RenderSettings.fogStartDistance = Mathf.Lerp(_savedFogStart, _savedFogStart + 1600f, skyFadeT);
                RenderSettings.fogEndDistance = Mathf.Lerp(_savedFogEnd, _savedFogEnd + 3400f, skyFadeT);
                RenderSettings.fogColor = Color.Lerp(_savedFogColor, SpaceBgColor, skyFadeT);
            }
            else if (_hasSavedFogBaseline)
            {
                RestoreFogDefaults();
            }

            float ambientFade = snap.IsValid ? snap.AmbientFxFade01 : (1f - Mathf.Clamp01((agl - 35f) / 40f));
            float dustFade = _showDust ? ambientFade : 0f;
            _ambientDust?.SetFade01(dustFade);
            if (_presenter?.AmbientWindFx != null)
            {
                bool windActive = dustFade > 0.01f;
                if (_presenter.AmbientWindFx.enabled != windActive)
                {
                    _presenter.AmbientWindFx.enabled = windActive;
                }
            }
        }

        private void ApplyAtmosphereIfDirty()
        {
            bool moved = (transform.position - _lastAtmoCamPos).sqrMagnitude > AtmoMoveThresholdSqr;
            bool rotated = Quaternion.Angle(transform.rotation, _lastAtmoCamRot) > AtmoRotThresholdDeg;
            bool timeChanged = Mathf.Abs(_timeOfDay01 - _lastAtmoTime) > 0.0001f;
            if (!_atmosphereDirty && !moved && !rotated && !timeChanged) return;
            ApplyAtmosphereToScene();
        }

        private float GetDayFactor()
        {
            float t = Mathf.Repeat(_timeOfDay01, 1f);
            return Mathf.Clamp01(Mathf.Sin(t * Mathf.PI));
        }

        private void ApplyAtmosphereToScene()
        {
            if (_presenter != null)
            {
                byte focusBiome = 0;
                if (_context?.Source?.Plan != null)
                {
                    focusBiome = TerrainV6ContinuousField.Sample(_context.Source.Plan, _currentFocusPos.x, _currentFocusPos.z).DominantBiome;
                }
                _presenter.Atmosphere.Update(_context.VisualTheme.Atmosphere, _context.VisualTheme, focusBiome, _timeOfDay01, 0f, SunLight);
                _presenter.Atmosphere.ApplyToScene(SunLight, _cam, overrideFog: true, overrideSun: true, ambientScale: 1.0f);
                CaptureFogBaseline();
            }

            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_PL_Wetness", 0f);
            Shader.SetGlobalFloat("_PL_Frost", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
            Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
            _ambientDust?.Follow(_currentFocusPos, GetDayFactor());
            _lastAtmoCamPos = transform.position;
            _lastAtmoCamRot = transform.rotation;
            _lastAtmoTime = _timeOfDay01;
            _atmosphereDirty = false;
            _hudDirty = true;
        }

        /// <summary>从连续自然高度场实时采样精确渲染地表高度（对齐网格 OriginOffset.y，0 悬空 0 半埋）。</summary>
        private float SampleGroundHeight(float wx, float wz)
        {
            if (_context?.Source == null) return 0f;
            float offsetY = _presenter != null ? _presenter.Renderer.OriginOffset.y : -0.04f;
            return TerrainV6ContinuousField.SampleHeight(_context.Source.Plan, wx, wz) + offsetY;
        }

        private void BuildBaseEmissiveAnchors(Transform parent)
        {
            _anchorPlacements.Clear();
            Shader lit = BinGames.Presentation.PresentationMaterials.FindShader(BinGames.Presentation.PresentationMaterialUse.Lit);
            if (lit == null) return;

            var hullMat = new Material(lit) { color = new Color(0.84f, 0.86f, 0.88f, 1f) };
            hullMat.SetFloat("_Smoothness", 0.32f);
            _ownedMaterials.Add(hullMat);

            var blueEm = new Material(lit) { color = new Color(0.15f, 0.78f, 1.0f, 1f) };
            blueEm.EnableKeyword("_EMISSION");
            blueEm.SetColor("_EmissionColor", new Color(0.18f, 1.45f, 2.2f, 1f));
            _ownedMaterials.Add(blueEm);

            var orangeEm = new Material(lit) { color = new Color(1.0f, 0.45f, 0.10f, 1f) };
            orangeEm.EnableKeyword("_EMISSION");
            orangeEm.SetColor("_EmissionColor", new Color(2.2f, 0.85f, 0.18f, 1f));
            _ownedMaterials.Add(orangeEm);

            CreateAnchorBox(parent, "BaseCore", 0f, 2.6f, 0f, 0f, 0f, new Vector3(3.8f, 5.2f, 3.8f), hullMat);
            CreateAnchorBox(parent, "BaseCoreGlow", 0f, 4.1f, 0f, 0f, 0f, new Vector3(4.0f, 1.2f, 1.4f), blueEm);
            CreateAnchorBox(parent, "SmelterHull", -7.5f, 1.5f, 2.0f, -7.5f, 2.0f, new Vector3(4.2f, 3.0f, 3.4f), hullMat);
            CreateAnchorBox(parent, "SmelterFurnaceGlow", -7.5f, 0.8f, 0.25f, -7.5f, 2.0f, new Vector3(2.4f, 1.0f, 0.35f), orangeEm);
        }

        private void CreateAnchorBox(
            Transform parent,
            string objName,
            float wx,
            float localCenterY,
            float wz,
            float groundRefX,
            float groundRefZ,
            Vector3 scale,
            Material mat)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = objName;
            go.transform.SetParent(parent, false);
            go.transform.position = new Vector3(wx, localCenterY, wz);
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = mat;
            Collider col = go.GetComponent<Collider>();
            if (col != null) SafeDestroy(col);

            _anchorPlacements.Add(new AnchorPlacement
            {
                Transform = go.transform,
                WorldX = wx,
                WorldZ = wz,
                LocalCenterY = localCenterY,
                GroundOffsetX = groundRefX,
                GroundOffsetZ = groundRefZ,
            });
        }

        private void EnsureGuiStyles()
        {
            if (_panelStyle != null) return;
            _panelBgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _panelBgTex.SetPixel(0, 0, new Color(0.08f, 0.09f, 0.11f, 0.80f));
            _panelBgTex.Apply();

            GUI.skin.font = _font;
            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                normal = { background = _panelBgTex },
                padding = new RectOffset(12, 12, 10, 10),
            };
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(1.0f, 0.90f, 0.72f, 1f) },
            };
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _font,
                fontSize = 13,
                wordWrap = true,
                normal = { textColor = new Color(0.92f, 0.93f, 0.94f, 1f) },
            };
            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                font = _font,
                fontSize = 13,
            };
            _toggleStyle = new GUIStyle(GUI.skin.toggle)
            {
                font = _font,
                fontSize = 13,
                normal = { textColor = new Color(0.92f, 0.93f, 0.94f, 1f) },
                onNormal = { textColor = new Color(1.0f, 0.90f, 0.72f, 1f) },
            };
        }

        private void OnGUI()
        {
            if (!_initialized || _presenter == null) return;
            EnsureGuiStyles();

            if (!_showUi)
            {
                if (GUI.Button(new Rect(14, 14, 138, 30), "展开调试栏 (Tab)", _buttonStyle))
                {
                    _showUi = true;
                }
                return;
            }

            GUILayout.BeginArea(new Rect(18, 18, 404, 598), _panelStyle);
            GUILayout.BeginHorizontal();
            GUILayout.Label("真 3D 球面星球 · 自由飞图验收场", _titleStyle);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("收起 (Tab)", _buttonStyle, GUILayout.Width(86), GUILayout.Height(24)))
            {
                _showUi = false;
            }
            GUILayout.EndHorizontal();
            GUILayout.Label("WASD 沿球面飞行 · 右键转向 · 滚轮拉升/俯冲 · Q/E 升降\n650m+ 左键拨地球仪公转 / 单击俯冲落地 · 9 太空全景 · Tab 收起", _labelStyle);
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("种子", _labelStyle, GUILayout.Width(36));
            _seedInput = GUILayout.TextField(_seedInput, GUILayout.Width(144));
            if (GUILayout.Button("生成", _buttonStyle, GUILayout.Width(76)) && int.TryParse(_seedInput, out int parsed))
            {
                RebuildWorld(parsed, resetCamera: false);
            }
            if (GUILayout.Button("换一张", _buttonStyle, GUILayout.Width(86)))
            {
                RebuildWorld(unchecked(_seed + 104729), resetCamera: false);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            GUILayout.Label("一键飞到 7 大地貌区域：", _labelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1 开局原野", _buttonStyle)) FocusPreset(0);
            if (GUILayout.Button("2 荒漠废墟镇", _buttonStyle)) FocusPreset(1);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("3 丛林废墟镇", _buttonStyle)) FocusPreset(2);
            if (GUILayout.Button("4 自然湖泊与弯道", _buttonStyle)) FocusPreset(3);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("5 高山雪峰全景", _buttonStyle)) FocusPreset(4);
            if (GUILayout.Button("6 河谷三段全景", _buttonStyle)) FocusPreset(5);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("7 蔚蓝海湾与沙滩", _buttonStyle)) FocusPreset(6);
            if (GUILayout.Button("8 河岸冲蚀 (55°)", _buttonStyle)) FocusPreset(7);
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            if (Mathf.Abs(_timeOfDay01 - _cachedHudTimeOfDay) > 0.0005f)
            {
                _cachedHudTimeOfDay = _timeOfDay01;
                int totalMinutes = Mathf.RoundToInt(Mathf.Repeat(_timeOfDay01, 1f) * 1440f) % 1440;
                _cachedTimeLabel = $"当前时刻：{totalMinutes / 60:00}:{totalMinutes % 60:00}";
            }
            GUILayout.Label(_cachedTimeLabel, _labelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("明快暖金", _buttonStyle)) { _timeOfDay01 = 0.72f; ApplyAtmosphereToScene(); }
            if (GUILayout.Button("晴朗正午", _buttonStyle)) { _timeOfDay01 = 0.50f; ApplyAtmosphereToScene(); }
            if (GUILayout.Button("冷蓝深夜", _buttonStyle)) { _timeOfDay01 = 0.02f; ApplyAtmosphereToScene(); }
            GUILayout.EndHorizontal();
            float nextTime = GUILayout.HorizontalSlider(_timeOfDay01, 0f, 1f);
            if (Mathf.Abs(nextTime - _timeOfDay01) > 0.0005f)
            {
                _timeOfDay01 = nextTime;
                ApplyAtmosphereToScene();
            }

            GUILayout.Space(6);
            bool nextFormal = GUILayout.Toggle(_useFormalArt, " 使用正式高清贴图与废墟（取消可看白盒对比）", _toggleStyle);
            if (nextFormal != _useFormalArt)
            {
                _useFormalArt = nextFormal;
                RebuildWorld(_seed, resetCamera: false);
            }

            bool nextDust = GUILayout.Toggle(_showDust, " 开启低空飘动风沙", _toggleStyle);
            if (nextDust != _showDust)
            {
                _showDust = nextDust;
                float fade = (_zoomLod != null && _zoomLod.CurrentSnapshot.IsValid)
                    ? _zoomLod.CurrentSnapshot.AmbientFxFade01
                    : 1f;
                _ambientDust?.SetFade01(_showDust ? fade : 0f);
            }

            bool nextAnchors = GUILayout.Toggle(_showBaseAnchors, " 显示起点基地发光参照建筑", _toggleStyle);
            if (nextAnchors != _showBaseAnchors)
            {
                _showBaseAnchors = nextAnchors;
                if (_baseAnchorRoot != null) _baseAnchorRoot.SetActive(_showBaseAnchors);
            }

            GUILayout.Space(4);
            if (_cachedHudRadius != ViewRadiusChunks)
            {
                _cachedHudRadius = ViewRadiusChunks;
                _cachedRadiusLabel = $"显示视野范围：{ViewRadiusChunks} 圈";
            }
            GUILayout.Label(_cachedRadiusLabel, _labelStyle);
            ViewRadiusChunks = Mathf.RoundToInt(GUILayout.HorizontalSlider(ViewRadiusChunks, 3f, 6f));

            GUILayout.Space(6);
            if (_hudDirty || Time.unscaledTime >= _nextHudRefreshTime)
            {
                _hudDirty = false;
                _nextHudRefreshTime = Time.unscaledTime + 0.25f;
                float fx = _currentFocusPos.x;
                float fz = _currentFocusPos.z;
                ContinuousTerrainSample cs = _context != null
                    ? TerrainV6ContinuousField.Sample(_context.Source.Plan, fx, fz)
                    : default;
                float slopeDeg = Mathf.Atan(cs.SlopeGrade) * Mathf.Rad2Deg;
                string extraTag = cs.WaterDepth > 0.05f
                    ? $"水深 {cs.WaterDepth:F2}m"
                    : (cs.RoadMask > 0.35f ? "弯曲公路" : "自然地表");
                float fps = 1f / Mathf.Max(0.001f, _smoothedFrame);
                _cachedBiomeLine = $"当前生态：{BiomeDisplayName(cs.DominantBiome)} | 坐标 ({fx:F0}, {fz:F0}) | {fps:F0} 帧/秒";
                _cachedTerrainLine = $"连续海拔：{cs.Height:F2}m · 坡度 {slopeDeg:F1}° · {extraTag}";
                _cachedChunkLine = $"已加载 {ActiveChunkCount} 块细节 · 风化巨岩 {TrimCount} 块 · 废墟 {RuinCount} 组";
                _cachedDecalLine = $"贴地印花 {DecalCount} 处 · 植物与散件 {ScatterCount} 处";
                _cachedSphereLine = $"真 3D 球面四叉树：叶节点 {ActiveQuadtreeLeafCount}（水体 {ActiveWaterLeafCount}）· 最高细分 {MaxActiveQuadtreeLod} 阶 · 半径 {_activePlanetRadiusM:F0}m · 海拔 {_camAgl:F0}m";
            }
            GUILayout.Label(_cachedBiomeLine, _labelStyle);
            GUILayout.Label(_cachedTerrainLine, _labelStyle);
            GUILayout.Label(_cachedChunkLine, _labelStyle);
            GUILayout.Label(_cachedDecalLine, _labelStyle);
            GUILayout.Label(_cachedSphereLine, _labelStyle);
            if (EarthArtPack == null)
            {
                GUILayout.Label("提示：未找到正式地形美术包，当前显示简易底色。", _labelStyle);
            }

            GUILayout.EndArea();
        }

        private static string BiomeDisplayName(byte id)
        {
            switch (id)
            {
                case BiomeIdV6.ReturnValley: return "归还河谷";
                case BiomeIdV6.ShatteredCity: return "碎城荒漠";
                case BiomeIdV6.FoundryOutpost: return "废弃铸造工区";
                case BiomeIdV6.SedimentLake: return "干涸盐湖盆地";
                case BiomeIdV6.HeatDeathDatacity: return "灼热数据遗迹";
                case BiomeIdV6.WhiteTideBeachhead: return "白潮前线带";
                case BiomeIdV6.WastelandFringe: return "荒原外缘带";
                case BiomeIdV6.OceanShelf: return "海岸与外海";
                case BiomeIdV6.OvergrownJungle: return "蔓生废土丛林";
                case BiomeIdV6.TemperateValley: return "温带大草原";
                default: return "未知野地";
            }
        }

        private static void SafeDestroy(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }

        public void DisposeRuntime()
        {
            _initialized = false;
            _orbitDiveActive = false;
            _orbitDragActive = false;
            _atmoCloudRig?.Dispose();
            _atmoCloudRig = null;
            _sphereTerrain?.Dispose();
            _sphereTerrain = null;
            _zoomLod?.Dispose();
            _zoomLod = null;
            RestoreCamOrbitDefaults();
            _hasSavedCamOrbitDefaults = false;
            _grassStreamer?.Dispose();
            _grassStreamer = null;
            _ecoPropStreamer?.Dispose();
            _ecoPropStreamer = null;
            _ambientDust?.Dispose();
            _ambientDust = null;

            _presenter?.Dispose();
            _presenter = null;

            _context?.Dispose();
            _context = null;

            _anchorPlacements.Clear();
            for (int i = 0; i < _ownedMaterials.Count; i++)
            {
                SafeDestroy(_ownedMaterials[i]);
            }
            _ownedMaterials.Clear();

            if (_volumeProfile != null && _ownsVolumeProfile)
            {
                SafeDestroy(_volumeProfile);
                _volumeProfile = null;
                _ownsVolumeProfile = false;
            }
            if (_terrainRoot != null)
            {
                SafeDestroy(_terrainRoot);
                _terrainRoot = null;
            }
            if (_baseAnchorRoot != null)
            {
                SafeDestroy(_baseAnchorRoot);
                _baseAnchorRoot = null;
            }
            if (_volumeGo != null && _volumeGo.name.EndsWith("_Runtime"))
            {
                SafeDestroy(_volumeGo);
            }
            _volumeGo = null;
            if (_runtimeRoot != null)
            {
                SafeDestroy(_runtimeRoot);
                _runtimeRoot = null;
            }
            if (_panelBgTex != null)
            {
                SafeDestroy(_panelBgTex);
                _panelBgTex = null;
            }
            if (_font != null)
            {
                SafeDestroy(_font);
                _font = null;
            }
            _panelStyle = null;
            _titleStyle = null;
            _labelStyle = null;
            _buttonStyle = null;
            _toggleStyle = null;
        }

        private void OnDestroy()
        {
            DisposeRuntime();
        }
    }
}
