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
    /// 支持无战争迷雾自由飞行、切换种子、一键瞬移 7 大地貌机位（原野 / 荒漠废墟镇 / 丛林废墟镇 /
    /// 自然湖泊与弯道 / 高山与大悬崖 / 广袤大草原 / 蔚蓝海湾与沙滩）、切换昼夜时刻、对比正式高清贴图与白盒、
    /// 以及开关低空风沙和贴合连续起伏地表的起点基地发光参照建筑。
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

        [Header("远景 3D 草保真与加粗参数")]
        [Range(45f, 160f)]
        public float GrassFadeStartAglM = TerrainV6ZoomLodController.DefaultGrassFadeStartAglM;
        [Range(60f, 200f)]
        public float GrassFadeEndAglM = TerrainV6ZoomLodController.DefaultGrassFadeEndAglM;
        [Range(0f, 3.5f)]
        public float GrassTargetScreenWidthPx = TerrainV6ZoomLodController.DefaultGrassTargetScreenWidthPx;
        [Range(1f, 8f)]
        public float GrassMaxWidthScale = TerrainV6ZoomLodController.DefaultGrassMaxWidthScale;
        [Range(1f, 1.6f)]
        public float GrassFarHeightBoost = TerrainV6ZoomLodController.DefaultGrassFarHeightBoost;
        public bool GrassEnableMotionVectors = TerrainV6ZoomLodController.DefaultGrassEnableMotionVectors;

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
        private PlanetCloudVeilTransition _cloudVeil;
        private PlanetOrbitalGlobeRenderer _orbitalGlobe;
        private TerrainV6CameraGrassStreamer _grassStreamer;
        private TerrainV6EcoPropStreamer _ecoPropStreamer;
        private TerrainV6AmbientDust _ambientDust;
        private bool _orbitDragActive;
        private Vector3 _orbitMouseDownPos;
        private Vector3 _orbitLastMousePos;
        private bool _orbitDiveActive;
        private float _orbitDiveElapsed;
        private float _orbitDiveDuration = 1.6f;
        private Vector3 _orbitDiveStartPos;
        private Vector3 _orbitDiveEndPos;
        private Vector3 _orbitDiveTargetFocus;
        private Quaternion _orbitDiveStartRot = Quaternion.identity;
        private Quaternion _orbitDiveEndRot = Quaternion.identity;
        private bool _hasSavedCamOrbitDefaults;
        private Color _origCamBgColor;
        private float _origCamFarClip = 1250f;
        private static readonly Color SpaceBgColor = new Color(0.012f, 0.020f, 0.045f, 1f);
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
        private bool _showGrassFarParams = false;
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

        private float _yaw;
        private float _pitch;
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

        private Font _font;
        private Texture2D _panelBgTex;
        private GUIStyle _panelStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _toggleStyle;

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
            SyncGrassFarParamsToController();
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
        /// 切换 8 大镜头预设：
        /// 0=开局原野 (55°)，1=荒漠废墟镇，2=丛林废墟镇，3=自然湖泊与弯道，
        /// 4=阿尔卑斯雪峰全景，5=河谷三段式全景，6=蔚蓝海湾与沙滩，7=河岸冲蚀内凹特写 (55°)。
        /// </summary>
        public void FocusPreset(int presetIndex)
        {
            _orbitDiveActive = false;
            _orbitDragActive = false;
            if (_cloudVeil != null && _cloudVeil.IsInOrbitSpace)
            {
                _cloudVeil.ResetToGround();
                HandleOpaqueCloudSwitch(false);
            }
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
                    // 55° 俯视角开局草原机位（无测试白盒遮挡）
                    camOffset = new Vector3(-22.5f, 45.4f, -22.5f);
                    break;
            }

            float groundAtLook = SampleGroundHeight(lookAt.x, lookAt.z);
            lookAt.y = preserveLookAtY
                ? Mathf.Max(lookAt.y, groundAtLook)
                : Mathf.Max(groundAtLook, TerrainV6Const.DefaultWaterLevelY);

            Vector3 camPos = lookAt + camOffset;
            float camGround = SampleGroundHeight(camPos.x, camPos.z);
            camPos.y = Mathf.Max(camPos.y, Mathf.Max(camGround, TerrainV6Const.DefaultWaterLevelY) + 8f);

            _currentFocusPos = lookAt;
            transform.position = camPos;
            transform.LookAt(lookAt);
            Vector3 euler = transform.eulerAngles;
            _pitch = NormalizePitch(euler.x);
            _yaw = euler.y;

            if (_presenter != null)
            {
                _zoomLod ??= new TerrainV6ZoomLodController();
                TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                    _cam,
                    _currentFocusPos,
                    _currentFocusPos.y,
                    0.016f,
                    Vector3.zero,
                    isTeleport: true,
                    applyCameraOverrides: false);
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true, SunLight);
                _presenter.UpdateAquaticForCamera(_cam, _currentFocusPos, buildAllImmediate: true, submitImmediate: true, layer: 0);
                _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                ApplyAtmosphereToScene();
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyLowAltitudeFxGate(snap);
            }
        }

        /// <summary>
        /// 供自动化实测探针精确停靠指定高度（例如 430m 穿云云海与 1500m 3D 星球轨道），
        /// 同步触发满遮原子切换并立即渲染对应状态（零需额外 Update 帧）。
        /// </summary>
        public void SetCameraAltitudeInstantForProbe(float agl)
        {
            if (!_initialized || _presenter == null || _context == null || _cam == null) return;
            _orbitDiveActive = false;
            _orbitDragActive = false;

            float targetAgl = Mathf.Clamp(agl, 4f, 2500f);
            float groundY = SampleGroundHeight(_currentFocusPos.x, _currentFocusPos.z);
            _currentFocusPos.y = Mathf.Max(groundY, TerrainV6Const.DefaultWaterLevelY);

            float pitchDeg = targetAgl >= 350f ? 88f : (targetAgl >= 100f ? 78f : 55f);
            float rad = pitchDeg * Mathf.Deg2Rad;
            float horizDist = targetAgl / Mathf.Max(0.05f, Mathf.Tan(rad));
            Vector3 camPos = new Vector3(_currentFocusPos.x - horizDist * 0.7071f, _currentFocusPos.y + targetAgl, _currentFocusPos.z - horizDist * 0.7071f);
            transform.position = camPos;
            transform.LookAt(_currentFocusPos);
            Vector3 euler = transform.eulerAngles;
            _pitch = NormalizePitch(euler.x);
            _yaw = euler.y;

            EnsureOrbitalRig();
            float dayFactor = GetDayFactor();
            // 跨窗瞬移先穿过 430m/400m 满遮窗，保证原子切换事件 100% 触发
            if (targetAgl > 560f && !_cloudVeil.IsInOrbitSpace)
            {
                _cloudVeil.UpdateForAltitude(430f, _currentFocusPos, _cam, dayFactor, 0.016f);
            }
            else if (targetAgl < 340f && _cloudVeil.IsInOrbitSpace)
            {
                _cloudVeil.UpdateForAltitude(580f, _currentFocusPos, _cam, dayFactor, 0.016f);
                _cloudVeil.UpdateForAltitude(400f, _currentFocusPos, _cam, dayFactor, 0.016f);
            }

            UpdateCameraFarClipForAltitude(targetAgl);

            _zoomLod ??= new TerrainV6ZoomLodController();
            TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                _cam,
                _currentFocusPos,
                _currentFocusPos.y,
                0.016f,
                Vector3.zero,
                isTeleport: true,
                applyCameraOverrides: false);

            _cloudVeil.UpdateForAltitude(targetAgl, _currentFocusPos, _cam, dayFactor, 0.016f);

            if (_cloudVeil.IsInOrbitSpace)
            {
                _orbitalGlobe.EnsureBaked(_context.Source.Plan, _context.WhiteTideActivated);
                _orbitalGlobe.SetVisible(true);
                _orbitalGlobe.UpdateOrbitalView(_cam, _currentFocusPos, dayFactor, 0.016f);
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyOrbitalSpaceCameraBackdrop();
            }
            else
            {
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true, SunLight);
                _presenter.UpdateAquaticForCamera(_cam, _currentFocusPos, buildAllImmediate: true, submitImmediate: true, layer: 0);
                _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                ApplyAtmosphereToScene();
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyLowAltitudeFxGate(snap);
            }
        }

        private void EnsureOrbitalRig()
        {
            if (_runtimeRoot == null) return;
            if (_cloudVeil == null)
            {
                _cloudVeil = new PlanetCloudVeilTransition(_runtimeRoot.transform);
                _cloudVeil.OnOpaqueCloudSwitch += HandleOpaqueCloudSwitch;
                _cloudVeil.OnDescentPrewarmRequested += HandleDescentPrewarm;
            }
            if (_orbitalGlobe == null)
            {
                _orbitalGlobe = new PlanetOrbitalGlobeRenderer(_runtimeRoot.transform);
            }
        }

        private void HandleOpaqueCloudSwitch(bool toOrbit)
        {
            if (toOrbit)
            {
                _presenter?.SetGroundWorldVisible(false);
                _ambientDust?.SetVisible(false);
                TerrainWaterInteractSystem.ExternalSuspended = true;
                TerrainGrassTrampleSystem.ExternalSuspended = true;
                if (_context?.Source?.Plan != null)
                {
                    _orbitalGlobe?.EnsureBaked(_context.Source.Plan, _context.WhiteTideActivated);
                }
                _orbitalGlobe?.SetVisible(true);
            }
            else
            {
                _orbitalGlobe?.SetVisible(false);
                _presenter?.SetGroundWorldVisible(true);
                RestoreCamOrbitDefaults();
                _atmosphereDirty = true;
            }
        }

        private void HandleDescentPrewarm(Vector2 landingXZ)
        {
            TerrainV6GridSource src = _context?.Source;
            if (src == null) return;
            int cx = TerrainV6Math.FloorDiv(Mathf.FloorToInt(landingXZ.x), TerrainV6Const.ChunkSize);
            int cy = TerrainV6Math.FloorDiv(Mathf.FloorToInt(landingXZ.y), TerrainV6Const.ChunkSize);
            bool scheduled = false;
            for (int dy = -1; dy <= 1; dy++)
            {
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (src.TryPrefetchChunk(cx + dx, cy + dy))
                    {
                        scheduled = true;
                    }
                }
            }
            if (scheduled)
            {
                src.KickPrefetch();
            }
        }

        private void CaptureCamOrbitDefaultsIfNeeded()
        {
            if (_cam == null || _hasSavedCamOrbitDefaults) return;
            _origCamBgColor = _cam.backgroundColor;
            _origCamFarClip = _cam.farClipPlane;
            _hasSavedCamOrbitDefaults = true;
        }

        private void RestoreCamOrbitDefaults()
        {
            if (_cam == null || !_hasSavedCamOrbitDefaults) return;
            _cam.backgroundColor = _origCamBgColor;
            _cam.farClipPlane = _origCamFarClip;
        }

        private void UpdateCameraFarClipForAltitude(float agl)
        {
            if (_cam == null) return;
            CaptureCamOrbitDefaultsIfNeeded();
            bool highOrOrbit = agl > 350f || (_cloudVeil != null && _cloudVeil.IsInOrbitSpace);
            float radius = _orbitalGlobe != null ? _orbitalGlobe.GlobeRadius : 420f;
            float baseFar = _origCamFarClip > 10f ? _origCamFarClip : 1250f;
            float wantFar = highOrOrbit ? Mathf.Max(baseFar, agl + radius * 3f + 500f) : baseFar;
            if (Mathf.Abs(_cam.farClipPlane - wantFar) > 10f)
            {
                _cam.farClipPlane = wantFar;
            }
        }

        private void ApplyOrbitalSpaceCameraBackdrop()
        {
            if (_cam == null) return;
            CaptureCamOrbitDefaultsIfNeeded();
            if (_cam.clearFlags != CameraClearFlags.SolidColor)
            {
                _cam.clearFlags = CameraClearFlags.SolidColor;
            }
            _cam.backgroundColor = SpaceBgColor;
        }

        private void StartDiveToLandingXZ(Vector2 landingXZ)
        {
            float groundY = SampleGroundHeight(landingXZ.x, landingXZ.y);
            Vector3 targetFocus = new Vector3(landingXZ.x, Mathf.Max(groundY, TerrainV6Const.DefaultWaterLevelY), landingXZ.y);
            Vector3 endOffset = new Vector3(-22.5f, 45.4f, -22.5f);
            Vector3 endPos = targetFocus + endOffset;
            float endCamGround = SampleGroundHeight(endPos.x, endPos.z);
            endPos.y = Mathf.Max(endPos.y, Mathf.Max(endCamGround, TerrainV6Const.DefaultWaterLevelY) + 8f);

            _orbitDiveActive = true;
            _orbitDiveElapsed = 0f;
            _orbitDiveDuration = 1.6f;
            _orbitDiveStartPos = transform.position;
            _orbitDiveEndPos = endPos;
            _orbitDiveTargetFocus = targetFocus;
            _orbitDiveStartRot = transform.rotation;
            _orbitDiveEndRot = Quaternion.LookRotation((targetFocus - endPos).normalized, Vector3.up);
            _currentFocusPos = targetFocus;
            HandleDescentPrewarm(landingXZ);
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
                    uacd.antialiasing = AntialiasingMode.TemporalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.Medium;
                    var taa = uacd.taaSettings;
                    taa.quality = TemporalAAQuality.Medium;
                    taa.baseBlendFactor = 0.80f;
                    taa.jitterScale = 1.0f;
                    taa.varianceClampScale = 0.90f;
                    taa.contrastAdaptiveSharpening = 0.0f;
                    uacd.taaSettings = taa;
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

            _presenter = new TerrainV6WorldPresenter(_context, _terrainRoot.transform, 256);
            if (useFormal)
            {
                _presenter.ConfigureEcologyExtensions(EarthArtPack, EarthEcoPack, _cam != null ? _cam.transform : transform);
                _grassStreamer = new TerrainV6CameraGrassStreamer(_context, EarthArtPack, EarthEcoPack, _presenter.Renderer.OriginOffset);
                _ecoPropStreamer = new TerrainV6EcoPropStreamer(_context, EarthArtPack, EarthEcoPack, _presenter.Renderer.OriginOffset);
            }
            EnsureOrbitalRig();
            _cloudVeil?.ResetToGround();
            _orbitalGlobe?.SetVisible(false);
            SyncPostProcessingFromEcology();
            LocateSamplePoints();
            AlignBaseAnchorsToGround();

            if (resetCamera)
            {
                FocusPreset(0);
            }
            else
            {
                _currentFocusPos = ComputeCameraGroundFocus();
                _zoomLod ??= new TerrainV6ZoomLodController();
                TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                    _cam,
                    _currentFocusPos,
                    _currentFocusPos.y,
                    0.016f,
                    Vector3.zero,
                    isTeleport: true,
                    applyCameraOverrides: false);
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true, SunLight);
                _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: true, submitImmediate: true);
                ApplyAtmosphereToScene();
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyLowAltitudeFxGate(snap);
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
                ap.Transform.position = new Vector3(ap.WorldX, groundY + ap.LocalCenterY, ap.WorldZ);
            }
        }

        private void Update()
        {
            if (!_initialized || _presenter == null || _context == null) return;

            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            _smoothedFrame = Mathf.Lerp(_smoothedFrame, dt, 0.05f);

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
                if (_cloudVeil != null && _cloudVeil.IsInOrbitSpace) FocusPreset(0);
                else SetCameraAltitudeInstantForProbe(1500f);
                return;
            }

            EnsureOrbitalRig();

            if (_orbitDiveActive)
            {
                _orbitDiveElapsed += dt;
                float t = Mathf.Clamp01(_orbitDiveElapsed / Mathf.Max(0.1f, _orbitDiveDuration));
                float eased = t * t * (3f - 2f * t);
                transform.position = Vector3.Lerp(_orbitDiveStartPos, _orbitDiveEndPos, eased);
                transform.rotation = Quaternion.Slerp(_orbitDiveStartRot, _orbitDiveEndRot, eased);
                Vector3 diveEuler = transform.eulerAngles;
                _pitch = NormalizePitch(diveEuler.x);
                _yaw = diveEuler.y;
                _currentFocusPos = _orbitDiveTargetFocus;
                if (t >= 1f)
                {
                    _orbitDiveActive = false;
                }
            }
            else
            {
                bool inOrbit = _cloudVeil != null && _cloudVeil.IsInOrbitSpace;
                if (inOrbit && _orbitalGlobe != null)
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
                        _orbitalGlobe.AddOrbitDrag(-delta.x * 0.35f, delta.y * 0.35f);
                    }
                    else if (_orbitDragActive && Input.GetMouseButtonUp(0))
                    {
                        _orbitDragActive = false;
                        if ((Input.mousePosition - _orbitMouseDownPos).sqrMagnitude <= 36f && _cam != null)
                        {
                            if (_orbitalGlobe.TryPickSurfaceXZ(_cam.ScreenPointToRay(Input.mousePosition), out Vector2 landXZ))
                            {
                                StartDiveToLandingXZ(landXZ);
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
                    _yaw += Input.GetAxisRaw("Mouse X") * 2.2f;
                    _pitch = Mathf.Clamp(_pitch - Input.GetAxisRaw("Mouse Y") * 2.2f, 8f, 89f);
                    transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
                }

                float altBoost = Mathf.Lerp(1f, 8f, Mathf.Clamp01((transform.position.y - 30f) / 1000f));
                float speed = (Input.GetKey(KeyCode.LeftShift) ? 90f : 34f) * altBoost * dt;
                Vector3 forward = Vector3.ProjectOnPlane(transform.forward, Vector3.up);
                if (forward.sqrMagnitude > 1e-4f) forward.Normalize();
                Vector3 right = Vector3.ProjectOnPlane(transform.right, Vector3.up);
                if (right.sqrMagnitude > 1e-4f) right.Normalize();

                Vector3 move = Vector3.zero;
                if (Input.GetKey(KeyCode.W)) move += forward;
                if (Input.GetKey(KeyCode.S)) move -= forward;
                if (Input.GetKey(KeyCode.D)) move += right;
                if (Input.GetKey(KeyCode.A)) move -= right;
                if (Input.GetKey(KeyCode.E)) move += Vector3.up;
                if (Input.GetKey(KeyCode.Q)) move -= Vector3.up;

                float scrollScale = Mathf.Lerp(6.5f, 140f, Mathf.Clamp01((transform.position.y - 20f) / 1000f));
                Vector3 pos = transform.position + move * speed + transform.forward * (Input.mouseScrollDelta.y * scrollScale);
                float groundH = SampleGroundHeight(pos.x, pos.z);
                float minCamY = Mathf.Max(groundH, TerrainV6Const.DefaultWaterLevelY) + 2.5f;
                pos.y = Mathf.Clamp(pos.y, minCamY, 2500f);
                transform.position = pos;

                if (!inOrbit)
                {
                    _currentFocusPos = ComputeCameraGroundFocus();
                }
            }

            bool radiusChanged = ViewRadiusChunks != _lastViewRadius;
            if (radiusChanged) _lastViewRadius = ViewRadiusChunks;

            float focusGroundY = SampleGroundHeight(_currentFocusPos.x, _currentFocusPos.z);
            float rawAgl = Mathf.Max(0.5f, transform.position.y - focusGroundY);
            UpdateCameraFarClipForAltitude(rawAgl);

            _zoomLod ??= new TerrainV6ZoomLodController();
            TerrainV6ZoomLodSnapshot snap = _zoomLod.UpdateForCamera(
                _cam,
                _currentFocusPos,
                focusGroundY,
                dt,
                Vector3.zero,
                isTeleport: false,
                applyCameraOverrides: false);

            float dayFactor = GetDayFactor();
            _cloudVeil?.UpdateForAltitude(snap.IsValid ? snap.AltitudeAGL : rawAgl, _currentFocusPos, _cam, dayFactor, dt);

            if (_cloudVeil != null && _cloudVeil.IsInOrbitSpace)
            {
                _orbitalGlobe?.UpdateOrbitalView(_cam, _currentFocusPos, dayFactor, dt);
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyOrbitalSpaceCameraBackdrop();
            }
            else
            {
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, dt, buildAllImmediate: radiusChanged, SunLight);
                _ecoPropStreamer?.UpdateWindow(_cam, _currentFocusPos, ViewRadiusChunks, Vector3.zero, buildAllImmediate: radiusChanged, submitImmediate: true);
                _grassStreamer?.UpdateForCamera(_cam, _currentFocusPos, Vector3.zero, buildAllImmediate: radiusChanged, submitImmediate: true);
                ApplyAtmosphereIfDirty();
                _zoomLod.ApplyCameraOverrides(_cam);
                ApplyLowAltitudeFxGate(snap);
            }
        }

        private void ApplyLowAltitudeFxGate(in TerrainV6ZoomLodSnapshot snap)
        {
            bool lowAlt = !snap.IsValid || snap.AltitudeAGL < 50f;
            _ambientDust?.SetVisible(_showDust && lowAlt);
            if (_presenter?.AmbientWindFx != null && _presenter.AmbientWindFx.enabled != lowAlt)
            {
                _presenter.AmbientWindFx.enabled = lowAlt;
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

        private Vector3 ComputeCameraGroundFocus()
        {
            Vector3 origin = transform.position;
            Vector3 fwd = transform.forward;
            if (fwd.y < -0.05f)
            {
                float estY = SampleGroundHeight(origin.x, origin.z);
                float dist = Mathf.Clamp((estY - origin.y) / fwd.y, 4f, 80f);
                for (int iter = 0; iter < 3; iter++)
                {
                    Vector3 p = origin + fwd * dist;
                    float gh = SampleGroundHeight(p.x, p.z);
                    dist = Mathf.Clamp((gh - origin.y) / fwd.y, 4f, 90f);
                }
                Vector3 hit = origin + fwd * dist;
                hit.y = SampleGroundHeight(hit.x, hit.z);
                return hit;
            }
            Vector3 flatFwd = Vector3.ProjectOnPlane(fwd, Vector3.up).normalized;
            float fx = origin.x + flatFwd.x * 32f;
            float fz = origin.z + flatFwd.z * 32f;
            return new Vector3(fx, SampleGroundHeight(fx, fz), fz);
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
            if (!_showUi || !_initialized || _presenter == null) return;
            EnsureGuiStyles();

            GUILayout.BeginArea(new Rect(18, 18, 404, 576), _panelStyle);
            GUILayout.Label("地球新地形 · 自由飞图验收场", _titleStyle);
            GUILayout.Label("WASD 移动 · 右键转动视角 · 滚轮推拉 · Q/E 升降\nShift 加速 · 1~7 快速切机位 · 空格回起点 · Tab 隐藏面板", _labelStyle);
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
                _ambientDust?.SetVisible(_showDust);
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

            GUILayout.Space(4);
            string grassFoldLabel = _showGrassFarParams ? "▼ 远景 3D 草海参数（点击收起）" : "▶ 远景 3D 草海参数（点击展开）";
            if (GUILayout.Button(grassFoldLabel, _buttonStyle))
            {
                _showGrassFarParams = !_showGrassFarParams;
            }
            if (_showGrassFarParams)
            {
                bool changed = false;
                GUILayout.Label($"3D 草退场起始高度：{GrassFadeStartAglM:F0} 米", _labelStyle);
                float nextStart = GUILayout.HorizontalSlider(GrassFadeStartAglM, 45f, 160f);
                if (Mathf.Abs(nextStart - GrassFadeStartAglM) > 0.1f) { GrassFadeStartAglM = nextStart; changed = true; }

                GUILayout.Label($"3D 草完全退场高度：{GrassFadeEndAglM:F0} 米", _labelStyle);
                float nextEnd = GUILayout.HorizontalSlider(GrassFadeEndAglM, 60f, 200f);
                if (Mathf.Abs(nextEnd - GrassFadeEndAglM) > 0.1f) { GrassFadeEndAglM = nextEnd; changed = true; }
                if (GrassFadeEndAglM < GrassFadeStartAglM + 15f) { GrassFadeEndAglM = Mathf.Min(200f, GrassFadeStartAglM + 15f); changed = true; }

                GUILayout.Label($"远景草叶保底宽度：{GrassTargetScreenWidthPx:F2} 像素", _labelStyle);
                float nextW = GUILayout.HorizontalSlider(GrassTargetScreenWidthPx, 0f, 3.5f);
                if (Mathf.Abs(nextW - GrassTargetScreenWidthPx) > 0.01f) { GrassTargetScreenWidthPx = nextW; changed = true; }

                GUILayout.Label($"远景草浪高度增强：{GrassFarHeightBoost:F2} 倍", _labelStyle);
                float nextH = GUILayout.HorizontalSlider(GrassFarHeightBoost, 1f, 1.6f);
                if (Mathf.Abs(nextH - GrassFarHeightBoost) > 0.01f) { GrassFarHeightBoost = nextH; changed = true; }

                bool nextMv = GUILayout.Toggle(GrassEnableMotionVectors, " 开启草海风动抗锯齿追踪 (MotionVectors)", _toggleStyle);
                if (nextMv != GrassEnableMotionVectors) { GrassEnableMotionVectors = nextMv; changed = true; }

                if (GUILayout.Button("恢复默认参数", _buttonStyle))
                {
                    TerrainV6ZoomLodController.ResetGrassFarDefaults();
                    GrassFadeStartAglM = TerrainV6ZoomLodController.DefaultGrassFadeStartAglM;
                    GrassFadeEndAglM = TerrainV6ZoomLodController.DefaultGrassFadeEndAglM;
                    GrassTargetScreenWidthPx = TerrainV6ZoomLodController.DefaultGrassTargetScreenWidthPx;
                    GrassMaxWidthScale = TerrainV6ZoomLodController.DefaultGrassMaxWidthScale;
                    GrassFarHeightBoost = TerrainV6ZoomLodController.DefaultGrassFarHeightBoost;
                    GrassEnableMotionVectors = TerrainV6ZoomLodController.DefaultGrassEnableMotionVectors;
                    changed = false;
                }

                if (changed)
                {
                    SyncGrassFarParamsToController();
                }
            }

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
                _cachedChunkLine = $"已加载 {ActiveChunkCount} 块地形 · 风化巨岩 {TrimCount} 块 · 废墟 {RuinCount} 组";
                _cachedDecalLine = $"贴地印花 {DecalCount} 处 · 植物与散件 {ScatterCount} 处";
            }
            GUILayout.Label(_cachedBiomeLine, _labelStyle);
            GUILayout.Label(_cachedTerrainLine, _labelStyle);
            GUILayout.Label(_cachedChunkLine, _labelStyle);
            GUILayout.Label(_cachedDecalLine, _labelStyle);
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

        private static float NormalizePitch(float eulerX)
        {
            float p = eulerX > 180f ? eulerX - 360f : eulerX;
            return Mathf.Clamp(p, 8f, 84f);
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
            if (_cloudVeil != null)
            {
                _cloudVeil.OnOpaqueCloudSwitch -= HandleOpaqueCloudSwitch;
                _cloudVeil.OnDescentPrewarmRequested -= HandleDescentPrewarm;
                _cloudVeil.Dispose();
                _cloudVeil = null;
            }
            _orbitalGlobe?.Dispose();
            _orbitalGlobe = null;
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

        private void SyncGrassFarParamsToController()
        {
            TerrainV6ZoomLodController.GrassFadeStartAglM = Mathf.Clamp(GrassFadeStartAglM, 45f, 160f);
            TerrainV6ZoomLodController.GrassFadeEndAglM = Mathf.Clamp(Mathf.Max(GrassFadeEndAglM, TerrainV6ZoomLodController.GrassFadeStartAglM + 15f), 60f, 200f);
            TerrainV6ZoomLodController.GrassTargetScreenWidthPx = Mathf.Clamp(GrassTargetScreenWidthPx, 0f, 3.5f);
            TerrainV6ZoomLodController.GrassMaxWidthScale = Mathf.Clamp(GrassMaxWidthScale, 1f, 8f);
            TerrainV6ZoomLodController.GrassFarHeightBoost = Mathf.Clamp(GrassFarHeightBoost, 1f, 1.6f);
            TerrainV6ZoomLodController.GrassEnableMotionVectors = GrassEnableMotionVectors;
        }

        private void OnValidate()
        {
            GrassFadeStartAglM = Mathf.Clamp(GrassFadeStartAglM, 45f, 160f);
            GrassFadeEndAglM = Mathf.Clamp(Mathf.Max(GrassFadeEndAglM, GrassFadeStartAglM + 15f), 60f, 200f);
            if (Application.isPlaying)
            {
                SyncGrassFarParamsToController();
            }
        }

        private void OnDestroy()
        {
            DisposeRuntime();
        }
    }
}
