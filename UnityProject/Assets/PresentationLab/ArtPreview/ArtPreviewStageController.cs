#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.PresentationLab.ArtPreview
{
    public enum PreviewMode
    {
        SingleInspect = 0,
        SwarmBenchmark = 1
    }

    public enum SwarmRenderPath
    {
        PrefabInstances = 0,
        GpuInstancingDirect = 1
    }

    public enum LightingPreset
    {
        StudioThreePoint = 0,
        Battlefield55 = 1,
        NormalCheck = 2
    }

    public enum CameraPreset
    {
        Iso45 = 0,
        Gameplay55 = 1,
        Front = 2,
        Side = 3,
        Top = 4,
        Closeup = 5,
        FrameSwarm = 6
    }

    public enum AssetFilterTab
    {
        All = 0,
        Mechs = 1,
        WeaponModules = 2,
        Buildings = 3,
        Enemies = 4,
        Bosses = 5,
        LogisticsItems = 6,
        EnvironmentLandmarks = 7,
        StepPreviews = 8
    }

    public enum ShadingInspectMode
    {
        StandardPbr = 0,
        ClayGrey = 1,
        WhiteWithNormal = 2
    }

    public enum DetailCompareMode
    {
        LowPolyOnly = 0,
        HighPolyOnly = 1,
        SideBySide = 2
    }

    /// <summary>
    /// Unity 美术资源单机细看与大规模群体渲染性能测试舞台控制器。
    /// 支持资产热切换、挂点自动装配、部件爆炸拆检、三点光/实战光照与 Prefab vs GPU Instancing 同屏压测。
    /// </summary>
    [ExecuteAlways]
    public sealed class ArtPreviewStageController : MonoBehaviour
    {
        private const int MaxBatchCount = 1023;
        private const string SearchFieldControlName = "ArtPreviewSearchField";
        private const string ReviewNoteControlName = "ArtPreviewReviewNote";
        private static readonly int[] SwarmCountPresets = { 1, 10, 50, 100, 250, 500, 1000 };

        [Header("模式与资产")]
        public PreviewMode Mode = PreviewMode.SingleInspect;
        public int SelectedAssetIndex;
        public bool MountDefaultTurret = true;
        public AssetFilterTab FilterTab = AssetFilterTab.All;
        public ShadingInspectMode ShadingMode = ShadingInspectMode.StandardPbr;
        public int SelectedTurretIndex = -1; // -1 表示按 MountDefaultTurret 自动，0 表示不装，>=1 表示对应武器

        [Header("单机检视控制")]
        public DetailCompareMode DetailMode = DetailCompareMode.LowPolyOnly;
        [Range(1.2f, 5.0f)] public float CompareSpacing = 2.1f;
        public bool AutoTurntable;
        public float TurntableSpeed = 22f;
        public bool AnimateParts = true;
        [Range(0f, 1f)] public float ExplodeFactor;
        public bool ShowSockets = true;
        public bool ShowGrid = true;
        public LightingPreset Lighting = LightingPreset.StudioThreePoint;
        [Range(-180f, 180f)] public float SunYaw = -35f;
        [Range(10f, 85f)] public float SunPitch = 50f;
        [Range(0.2f, 3f)] public float SunIntensity = 1.6f;
        public bool CastShadows = true;
        [Tooltip("单机近景检视时是否让模型自身接收实时阴影（关闭可避免大地图 ShadowMap 在近景车身产生锯齿黑纹，同时保留地面投影）")]
        public bool SelfReceiveShadows = false;

        [Header("群体性能压测")]
        public SwarmRenderPath RenderPath = SwarmRenderPath.GpuInstancingDirect;
        [Range(1, 2000)] public int SwarmCount = 100;
        [Range(1.2f, 6f)] public float SwarmSpacing = 2.2f;
        public bool SwarmAnimate = true;
        public bool SwarmMountTurret = true;

        private readonly List<ArtPreviewEntry> _entries = new List<ArtPreviewEntry>();
        private readonly List<ArtTurretOption> _turretOptions = new List<ArtTurretOption>();
        private readonly List<int> _filteredIndices = new List<int>();
        private readonly ArtPreviewPerfMonitor _perf = new ArtPreviewPerfMonitor();
        private readonly ArtPreviewReviewStore _reviewStore = new ArtPreviewReviewStore();
        private string _searchQuery = string.Empty;
        private string _reviewNoteDraft = string.Empty;
        private string _reviewNoteAssetPath = string.Empty;
        private bool _isTextInputFocused;

        private Transform _stageContent;
        private Transform _groundPlane;
        private Mesh _gridMesh;
        private GameObject _gridObject;
        private Light _sunLight;
        private Light _fillLight;
        private Light _rimLight;

        private GameObject _singleRoot;
        private GameObject _singleLowRoot;
        private GameObject _singleHighRoot;
        private readonly List<PartRestPose> _singleParts = new List<PartRestPose>();
        private readonly List<Transform> _singleSockets = new List<Transform>();
        private readonly List<PreviewRotPart> _singleTurretYaws = new List<PreviewRotPart>();
        private readonly List<PreviewRotPart> _singleTurretPitches = new List<PreviewRotPart>();
        private readonly List<PreviewWheelPart> _singleWheels = new List<PreviewWheelPart>();
        private readonly List<PreviewBeltPart> _singleBelts = new List<PreviewBeltPart>();
        private readonly List<PreviewTrackShellPart> _singleTrackShells = new List<PreviewTrackShellPart>();
        private readonly List<Transform> _singleTrackParents = new List<Transform>();
        private readonly List<PreviewSpinnerPart> _singleSpinners = new List<PreviewSpinnerPart>();
        private readonly List<PreviewRotPart> _singleThrusters = new List<PreviewRotPart>();
        private readonly List<PreviewHexapodPart> _singleHexapodJoints = new List<PreviewHexapodPart>();
        private readonly List<QuadrupedLegLocomotionDriver> _singleQuadrupedDrivers = new List<QuadrupedLegLocomotionDriver>();
        private readonly ArtSecondaryJointRig _singleSecondaryRig = new ArtSecondaryJointRig();
        private string _singleAnimatedJointSummary = string.Empty;
        private MaterialPropertyBlock _previewMpb;
        private MaterialPropertyBlock PreviewMpb => _previewMpb ??= new MaterialPropertyBlock();
        private bool _previewAnimWasActive;
        private ArtMeshStats _currentStats;
        private ArtMeshStats _lowPolyStats;
        private ArtMeshStats _highPolyStats;

        private readonly Dictionary<MeshRenderer, Material[]> _originalMaterials = new Dictionary<MeshRenderer, Material[]>();
        private readonly List<Material> _inspectTempMaterials = new List<Material>();
        private ShadingInspectMode _lastAppliedShading = ShadingInspectMode.StandardPbr;

        private Transform _swarmRoot;
        private readonly List<SwarmPrefabUnit> _swarmPrefabUnits = new List<SwarmPrefabUnit>();
        private readonly List<InstancedDrawPart> _instancedParts = new List<InstancedDrawPart>();
        private readonly List<Material> _runtimeTempMaterials = new List<Material>();
        private Matrix4x4[][] _batchMatrixBuffers = Array.Empty<Matrix4x4[]>();
        private Vector3[] _swarmBasePositions = Array.Empty<Vector3>();
        private int _instancedOverrideCount;

        private Camera _stageCamera;
        private float _orbitYaw = -42f;
        private float _orbitPitch = 32f;
        private float _orbitDistance = 2.6f;
        private Vector3 _orbitTarget = new Vector3(0f, 0.35f, 0f);
        private float _turntableAngle;

        private bool _panelCollapsed;
        private bool _dirtyModel = true;
        private bool _dirtyLighting = true;
        private bool _dirtyGrid = true;
        private PreviewMode _lastBuiltMode;
        private int _lastBuiltAssetIndex = -1;
        private bool _lastBuiltMountTurret;
        private int _lastBuiltTurretIndex = -1;
        private DetailCompareMode _lastBuiltDetailMode;
        private float _lastBuiltCompareSpacing = -1f;
        private SwarmRenderPath _lastBuiltRenderPath;
        private int _lastBuiltSwarmCount = -1;
        private float _lastBuiltSwarmSpacing = -1f;
        private bool _lastBuiltSwarmMountTurret;

        private Vector2 _assetScroll;
        private float _uiScale = 1f;
        private string _lastSnapshotText = "";
        private Rect _leftPanelRect = new Rect(12f, 12f, 360f, 760f);
        private Rect _rightPanelRect;

        private struct PartRestPose
        {
            public Transform Node;
            public Vector3 BaseLocalPos;
            public Vector3 ExplodeDir;
        }

        private struct PreviewWheelPart
        {
            public Transform Node;
            public Quaternion BaseLocalRot;
            public float Radius;
            public float RollDeg;
        }

        private struct PreviewRotPart
        {
            public Transform Node;
            public Quaternion BaseLocalRot;
            public float MinPitchDeg;
            public float MaxPitchDeg;
            public bool HasPitchLimits;
        }

        private struct PreviewTrackShellPart
        {
            public Transform Node;
            public Vector3 BaseLocalPos;
            public float Phase;
        }

        private struct PreviewSpinnerPart
        {
            public Transform Node;
            public Quaternion BaseLocalRot;
            public Vector3 Axis;
            public float DegPerSec;
            public float AngleDeg;
        }

        private struct PreviewHexapodPart
        {
            public Transform Node;
            public Quaternion BaseLocalRot;
            public int SegmentKind; // 0 = hip, 1 = knee, 2 = ankle
            public float PhaseOffsetRad;
            public float SideSign;
        }

        private struct PreviewBeltPart
        {
            public Renderer Renderer;
            public float TileLength;
            public float Scroll;
        }

        private struct SwarmPrefabUnit
        {
            public Transform Root;
            public Transform TurretYaw;
            public Quaternion TurretBaseRot;
            public Vector3 BasePos;
            public float Phase;
        }

        private sealed class InstancedDrawPart
        {
            public Mesh Mesh;
            public int SubMeshIndex;
            public Material Material;
            public Matrix4x4 LocalToUnit;
            public bool IsTurretPart;
            public Vector3 TurretPivotInUnit;
            public Matrix4x4 LocalToTurretPivot;
        }

        private void OnEnable()
        {
            RefreshCatalog();
            _perf.Start();
            BuildStageIfNeeded();
            _dirtyModel = true;
            _dirtyLighting = true;
            _dirtyGrid = true;
            SyncStageNow();
        }

        private void OnDisable()
        {
            _perf.Dispose();
            CleanupStage();
        }

        private void OnDestroy()
        {
            _perf.Dispose();
            CleanupStage();
        }

        private void OnValidate()
        {
            _dirtyModel = true;
            _dirtyLighting = true;
            _dirtyGrid = true;
        }

        /// <summary>
        /// 重新扫描工程内的全部可预览 Actor 资产与可用炮塔。
        /// </summary>
        public void RefreshCatalog()
        {
            string prevAssetPath = (_entries.Count > 0 && SelectedAssetIndex >= 0 && SelectedAssetIndex < _entries.Count)
                ? _entries[SelectedAssetIndex].AssetPath
                : null;

            _reviewStore.Load();

            _entries.Clear();
            _entries.AddRange(ArtPreviewAssetCatalog.ScanAll());

            _turretOptions.Clear();
            _turretOptions.AddRange(ArtPreviewAssetCatalog.ScanTurretPrefabs());
            if (_turretOptions.Count == 0)
            {
                SelectedTurretIndex = 0;
            }
            else if (SelectedTurretIndex > _turretOptions.Count)
            {
                SelectedTurretIndex = 1;
            }

            RebuildFilteredIndices();

            if (!string.IsNullOrEmpty(prevAssetPath))
            {
                int foundIdx = _entries.FindIndex(e => string.Equals(e.AssetPath, prevAssetPath, StringComparison.OrdinalIgnoreCase));
                if (foundIdx >= 0)
                {
                    SelectedAssetIndex = foundIdx;
                    SyncReviewDraftForCurrentAsset(force: true);
                    return;
                }
            }

            if (_entries.Count > 0)
            {
                SelectedAssetIndex = Mathf.Clamp(SelectedAssetIndex, 0, _entries.Count - 1);
            }
            else
            {
                SelectedAssetIndex = 0;
            }
            SyncReviewDraftForCurrentAsset(force: true);
        }

        /// <summary>
        /// 判断条目是否属于指定分类页签（全部 / 机体 / 武器模块 / 建筑 / 敌人 / 首领 / 物流道具 / 环境地标 / 步骤对比）。
        /// </summary>
        public static bool MatchesFilterTab(ArtPreviewEntry entry, AssetFilterTab tab)
        {
            if (entry == null)
            {
                return false;
            }

            var cat = entry.Category;
            switch (tab)
            {
                case AssetFilterTab.All:
                    return true;
                case AssetFilterTab.Mechs:
                    return cat == ArtAssetCategory.Combined || cat == ArtAssetCategory.Machine;
                case AssetFilterTab.WeaponModules:
                    return cat == ArtAssetCategory.WeaponModule;
                case AssetFilterTab.Buildings:
                    return cat == ArtAssetCategory.Building;
                case AssetFilterTab.Enemies:
                    return cat == ArtAssetCategory.Enemy;
                case AssetFilterTab.Bosses:
                    return cat == ArtAssetCategory.Boss;
                case AssetFilterTab.LogisticsItems:
                    return cat == ArtAssetCategory.LogisticsItem;
                case AssetFilterTab.EnvironmentLandmarks:
                    return cat == ArtAssetCategory.EnvironmentLandmark;
                case AssetFilterTab.StepPreviews:
                    return cat == ArtAssetCategory.StepPreview;
                default:
                    return false;
            }
        }

        private void RebuildFilteredIndices()
        {
            _filteredIndices.Clear();
            for (int i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (MatchesFilterTab(entry, FilterTab) &&
                    ArtPreviewAssetCatalog.MatchesSearch(entry, _searchQuery))
                {
                    _filteredIndices.Add(i);
                }
            }
        }

        private void SyncReviewDraftForCurrentAsset(bool force = false)
        {
            string assetPath = (_entries.Count > 0 && SelectedAssetIndex >= 0 && SelectedAssetIndex < _entries.Count)
                ? (_entries[SelectedAssetIndex]?.AssetPath ?? string.Empty)
                : string.Empty;

            if (!force && string.Equals(_reviewNoteAssetPath, assetPath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _reviewNoteAssetPath = assetPath;
            _reviewNoteDraft = string.IsNullOrEmpty(assetPath) ? string.Empty : _reviewStore.GetNote(assetPath);
        }

        private void SelectEntryIndex(int entryIdx, bool reframeCamera = true)
        {
            if (_entries.Count == 0)
            {
                return;
            }

            SelectedAssetIndex = Mathf.Clamp(entryIdx, 0, _entries.Count - 1);
            SyncReviewDraftForCurrentAsset(force: true);
            _dirtyModel = true;
            SyncStageNow();
            if (reframeCamera)
            {
                ApplyCameraPreset(Mode == PreviewMode.SwarmBenchmark ? CameraPreset.FrameSwarm : CameraPreset.Iso45);
            }
        }

        private void StepFilteredAsset(int delta)
        {
            if (_filteredIndices.Count == 0)
            {
                if (_entries.Count == 0) return;
                SelectEntryIndex((SelectedAssetIndex + delta + _entries.Count) % _entries.Count);
                return;
            }

            int pos = _filteredIndices.IndexOf(SelectedAssetIndex);
            if (pos < 0)
            {
                SelectEntryIndex(_filteredIndices[0]);
                return;
            }

            int nextPos = (pos + delta + _filteredIndices.Count) % _filteredIndices.Count;
            SelectEntryIndex(_filteredIndices[nextPos]);
        }

        /// <summary>
        /// 热刷新资产目录并原地切换到指定 Prefab 路径（保留当前观察视角以便同角度对比各步骤差异）。
        /// </summary>
        public bool RefreshCatalogAndSelect(string prefabAssetPath, bool reframeCamera = false)
        {
            RefreshCatalog();
            if (string.IsNullOrEmpty(prefabAssetPath))
            {
                _dirtyModel = true;
                SyncStageNow();
                return false;
            }

            string normalized = prefabAssetPath.Replace('\\', '/');
            int foundIdx = _entries.FindIndex(e => string.Equals(e.AssetPath, normalized, StringComparison.OrdinalIgnoreCase));
            if (foundIdx < 0)
            {
                _dirtyModel = true;
                SyncStageNow();
                return false;
            }

            if (FilterTab != AssetFilterTab.All && !MatchesFilterTab(_entries[foundIdx], FilterTab))
            {
                FilterTab = AssetFilterTab.All;
            }
            if (!string.IsNullOrEmpty(_searchQuery) && !ArtPreviewAssetCatalog.MatchesSearch(_entries[foundIdx], _searchQuery))
            {
                _searchQuery = string.Empty;
            }

            RebuildFilteredIndices();
            SelectEntryIndex(foundIdx, reframeCamera);
            return true;
        }

        /// <summary>
        /// 根据关键字选中首个匹配的资产并重建显示。
        /// </summary>
        public bool SelectAssetByKeyword(string keyword)
        {
            if (string.IsNullOrEmpty(keyword))
            {
                return false;
            }
            if (_entries.Count == 0)
            {
                RefreshCatalog();
            }

            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].DisplayName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    _entries[i].AssetPath.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    SelectedAssetIndex = i;
                    _dirtyModel = true;
                    SyncStageNow();
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 切换预览模式并立即刷新舞台。
        /// </summary>
        public void SetMode(PreviewMode mode)
        {
            Mode = mode;
            _dirtyModel = true;
            _dirtyGrid = true;
            _perf.ResetHistory();
            SyncStageNow();
            if (mode == PreviewMode.SwarmBenchmark)
            {
                ApplyCameraPreset(CameraPreset.FrameSwarm);
            }
            else
            {
                ApplyCameraPreset(CameraPreset.Iso45);
            }
        }

        /// <summary>
        /// 配置群体压测参数并重建阵列。
        /// </summary>
        public void SetSwarm(int count, SwarmRenderPath path, bool mountTurret)
        {
            Mode = PreviewMode.SwarmBenchmark;
            SwarmCount = Mathf.Clamp(count, 1, 2000);
            RenderPath = path;
            SwarmMountTurret = mountTurret;
            _dirtyModel = true;
            _dirtyGrid = true;
            _perf.ResetHistory();
            SyncStageNow();
            ApplyCameraPreset(CameraPreset.FrameSwarm);
        }

        /// <summary>
        /// 设置单机部件爆炸拆检进度（0~1）。
        /// </summary>
        public void SetExplode(float factor)
        {
            ExplodeFactor = Mathf.Clamp01(factor);
            ApplyExplodePose();
        }

        /// <summary>
        /// 应用预设观察视角。
        /// </summary>
        public void ApplyCameraPreset(CameraPreset preset)
        {
            float baseRadius = ComputeCurrentUnitRadius();
            switch (preset)
            {
                case CameraPreset.Iso45:
                    _orbitTarget = new Vector3(0f, baseRadius * 0.35f, 0f);
                    _orbitYaw = -42f;
                    _orbitPitch = 30f;
                    _orbitDistance = Mathf.Max(1.8f, baseRadius * 2.5f);
                    break;
                case CameraPreset.Gameplay55:
                    _orbitTarget = Vector3.zero;
                    _orbitYaw = 0f;
                    _orbitPitch = 55f;
                    _orbitDistance = Mathf.Max(3.2f, baseRadius * 4.2f);
                    break;
                case CameraPreset.Front:
                    _orbitTarget = new Vector3(0f, baseRadius * 0.3f, 0f);
                    _orbitYaw = 90f;
                    _orbitPitch = 14f;
                    _orbitDistance = Mathf.Max(1.8f, baseRadius * 2.3f);
                    break;
                case CameraPreset.Side:
                    _orbitTarget = new Vector3(0f, baseRadius * 0.3f, 0f);
                    _orbitYaw = 0f;
                    _orbitPitch = 12f;
                    _orbitDistance = Mathf.Max(1.8f, baseRadius * 2.3f);
                    break;
                case CameraPreset.Top:
                    _orbitTarget = Vector3.zero;
                    _orbitYaw = 0f;
                    _orbitPitch = 85f;
                    _orbitDistance = Mathf.Max(2.0f, baseRadius * 2.6f);
                    break;
                case CameraPreset.Closeup:
                    _orbitTarget = new Vector3(0.05f, baseRadius * 0.48f, 0f);
                    _orbitYaw = -35f;
                    _orbitPitch = 24f;
                    _orbitDistance = Mathf.Max(1.05f, baseRadius * 1.45f);
                    break;
                case CameraPreset.FrameSwarm:
                    int cols = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(SwarmCount)));
                    int rows = Mathf.Max(1, Mathf.CeilToInt((float)SwarmCount / cols));
                    float span = Mathf.Max(cols, rows) * SwarmSpacing;
                    _orbitTarget = Vector3.zero;
                    _orbitYaw = -32f;
                    _orbitPitch = 48f;
                    _orbitDistance = Mathf.Clamp(span * 1.05f + 4f, 6f, 220f);
                    break;
            }
            UpdateCameraTransform();
        }

        /// <summary>
        /// 返回当前可读性能快照字符串（可供外部脚本与测试采样）。
        /// </summary>
        public string GetPerfSummary()
        {
            string entryName = _entries.Count > 0 ? _entries[SelectedAssetIndex].DisplayName : "None";
            string tag = Mode == PreviewMode.SingleInspect
                ? $"Single | {entryName} | Tris={_currentStats.TriangleCount:N0}"
                : $"Swarm({SwarmCount}, {RenderPath}, Turret={SwarmMountTurret}) | {entryName}";
            _lastSnapshotText = _perf.BuildSnapshotReport(tag);
            return _lastSnapshotText;
        }

        private void Update()
        {
            BuildStageIfNeeded();

            if (NeedsRebuildModel())
            {
                _dirtyModel = true;
            }
            if (_dirtyModel || _dirtyLighting || _dirtyGrid)
            {
                SyncStageNow();
            }

            if (Application.isPlaying)
            {
                _perf.Sample(Time.unscaledDeltaTime);
                HandleOrbitCameraInput();
                HandleHotkeys();
            }

            TickAnimations();
            UpdateCameraTransform();

            if (Mode == PreviewMode.SwarmBenchmark && RenderPath == SwarmRenderPath.GpuInstancingDirect)
            {
                RenderSwarmGpuInstanced();
            }
        }

        private void SyncStageNow()
        {
            BuildStageIfNeeded();
            if (_dirtyLighting)
            {
                ApplyLightingPreset();
                _dirtyLighting = false;
            }
            if (_dirtyGrid)
            {
                RebuildGroundAndGrid();
                _dirtyGrid = false;
            }
            if (_dirtyModel)
            {
                RebuildDisplayedContent();
                _dirtyModel = false;
            }
        }

        private bool NeedsRebuildModel()
        {
            if (_lastBuiltMode != Mode) return true;
            if (_lastBuiltAssetIndex != SelectedAssetIndex) return true;
            if (Mode == PreviewMode.SingleInspect)
            {
                if (_lastBuiltMountTurret != MountDefaultTurret) return true;
                if (_lastBuiltTurretIndex != SelectedTurretIndex) return true;
                if (_lastBuiltDetailMode != DetailMode) return true;
                if (DetailMode == DetailCompareMode.SideBySide && !Mathf.Approximately(_lastBuiltCompareSpacing, CompareSpacing)) return true;
            }
            if (Mode == PreviewMode.SwarmBenchmark)
            {
                if (_lastBuiltRenderPath != RenderPath) return true;
                if (_lastBuiltSwarmCount != SwarmCount) return true;
                if (!Mathf.Approximately(_lastBuiltSwarmSpacing, SwarmSpacing)) return true;
                if (_lastBuiltSwarmMountTurret != SwarmMountTurret) return true;
            }
            return false;
        }

        private void HandleHotkeys()
        {
            if (GUIUtility.keyboardControl != 0 || _isTextInputFocused)
            {
                return;
            }

            if (Input.GetKeyDown(KeyCode.LeftBracket) || Input.GetKeyDown(KeyCode.LeftArrow))
            {
                StepFilteredAsset(-1);
            }
            else if (Input.GetKeyDown(KeyCode.RightBracket) || Input.GetKeyDown(KeyCode.RightArrow))
            {
                StepFilteredAsset(1);
            }
            else if (Input.GetKeyDown(KeyCode.H))
            {
                CycleDetailCompareMode();
            }
            else if (Input.GetKeyDown(KeyCode.F))
            {
                ApplyCameraPreset(Mode == PreviewMode.SwarmBenchmark ? CameraPreset.FrameSwarm : CameraPreset.Iso45);
            }
            else if (Input.GetKeyDown(KeyCode.R))
            {
                _turntableAngle = 0f;
                SunYaw = -35f;
                _dirtyLighting = true;
                ApplyCameraPreset(Mode == PreviewMode.SwarmBenchmark ? CameraPreset.FrameSwarm : CameraPreset.Iso45);
            }
        }

        private void BuildStageIfNeeded()
        {
            if (_stageContent == null)
            {
                var existing = transform.Find("[StageContent]");
                if (existing != null)
                {
                    KillObject(existing.gameObject);
                }

                var root = new GameObject("[StageContent]");
                root.transform.SetParent(transform, false);
                root.hideFlags = HideFlags.DontSave;
                _stageContent = root.transform;

                CreateLights();
                EnsureStageCamera();
            }
            else if (_stageCamera == null)
            {
                EnsureStageCamera();
            }
        }

        private void CreateLights()
        {
            _sunLight = CreateDirectionalLight("KeyLight", new Color(1.0f, 0.98f, 0.94f), 1.6f, LightShadows.Soft);
            _fillLight = CreateDirectionalLight("FillLight", new Color(0.74f, 0.85f, 1.0f), 0.55f, LightShadows.None);
            _rimLight = CreateDirectionalLight("RimLight", new Color(0.95f, 0.96f, 1.0f), 0.45f, LightShadows.None);
        }

        private Light CreateDirectionalLight(string name, Color color, float intensity, LightShadows shadows)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_stageContent, false);
            go.hideFlags = HideFlags.DontSave;
            var l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.color = color;
            l.intensity = intensity;
            l.shadows = shadows;
            l.shadowBias = 0.02f;
            l.shadowNormalBias = 0.2f;
            return l;
        }

        private void EnsureStageCamera()
        {
            _stageCamera = Camera.main;
            if (_stageCamera == null)
            {
                var camGo = GameObject.Find("Main Camera");
                if (camGo != null)
                {
                    _stageCamera = camGo.GetComponent<Camera>();
                }
            }

            if (_stageCamera == null)
            {
                var camGo = new GameObject("PreviewCamera");
                camGo.transform.SetParent(_stageContent, false);
                camGo.hideFlags = HideFlags.DontSave;
                camGo.tag = "MainCamera";
                _stageCamera = camGo.AddComponent<Camera>();
            }

            _stageCamera.orthographic = false;
            _stageCamera.fieldOfView = 38f;
            _stageCamera.nearClipPlane = 0.02f;
            _stageCamera.farClipPlane = 600f;
            _stageCamera.clearFlags = CameraClearFlags.SolidColor;
            _stageCamera.backgroundColor = new Color(0.14f, 0.155f, 0.175f, 1f);
            UpdateCameraTransform();
        }

        private void ApplyLightingPreset()
        {
            if (_sunLight == null || _fillLight == null || _rimLight == null)
            {
                return;
            }

            switch (Lighting)
            {
                case LightingPreset.StudioThreePoint:
                    _sunLight.color = new Color(1.0f, 0.97f, 0.93f);
                    _sunLight.intensity = SunIntensity;
                    _sunLight.transform.rotation = Quaternion.Euler(SunPitch, SunYaw, 0f);
                    _fillLight.enabled = true;
                    _fillLight.color = new Color(0.72f, 0.84f, 1.0f);
                    _fillLight.intensity = 0.58f;
                    _fillLight.transform.rotation = Quaternion.Euler(28f, SunYaw + 135f, 0f);
                    _rimLight.enabled = true;
                    _rimLight.color = new Color(0.95f, 0.97f, 1.0f);
                    _rimLight.intensity = 0.45f;
                    _rimLight.transform.rotation = Quaternion.Euler(22f, SunYaw + 180f, 0f);
                    break;

                case LightingPreset.Battlefield55:
                    _sunLight.color = new Color(1.0f, 0.94f, 0.84f);
                    _sunLight.intensity = SunIntensity * 1.1f;
                    _sunLight.transform.rotation = Quaternion.Euler(SunPitch, SunYaw, 0f);
                    _fillLight.enabled = true;
                    _fillLight.color = new Color(0.65f, 0.78f, 0.92f);
                    _fillLight.intensity = 0.35f;
                    _fillLight.transform.rotation = Quaternion.Euler(40f, SunYaw + 160f, 0f);
                    _rimLight.enabled = false;
                    break;

                case LightingPreset.NormalCheck:
                    _sunLight.color = Color.white;
                    _sunLight.intensity = 1.9f;
                    _sunLight.transform.rotation = Quaternion.Euler(35f, SunYaw, 0f);
                    _fillLight.enabled = true;
                    _fillLight.color = new Color(0.85f, 0.9f, 1f);
                    _fillLight.intensity = 0.7f;
                    _fillLight.transform.rotation = Quaternion.Euler(20f, SunYaw + 110f, 0f);
                    _rimLight.enabled = true;
                    _rimLight.color = new Color(1f, 0.94f, 0.88f);
                    _rimLight.intensity = 0.65f;
                    _rimLight.transform.rotation = Quaternion.Euler(15f, SunYaw - 120f, 0f);
                    break;
            }

            _sunLight.shadows = CastShadows ? LightShadows.Soft : LightShadows.None;
            UpdateShadowSettings();
        }

        private void UpdateShadowSettings()
        {
            var shadowMode = CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            var receiveSelf = CastShadows && SelfReceiveShadows;
            if (_singleRoot != null)
            {
                foreach (var mr in _singleRoot.GetComponentsInChildren<MeshRenderer>(true))
                {
                    mr.shadowCastingMode = shadowMode;
                    mr.receiveShadows = receiveSelf;
                }
            }
            if (_swarmRoot != null)
            {
                foreach (var mr in _swarmRoot.GetComponentsInChildren<MeshRenderer>(true))
                {
                    mr.shadowCastingMode = shadowMode;
                    mr.receiveShadows = receiveSelf;
                }
            }
        }

        private void RebuildGroundAndGrid()
        {
            if (_groundPlane != null)
            {
                KillObject(_groundPlane.gameObject);
                _groundPlane = null;
            }
            if (_gridObject != null)
            {
                KillObject(_gridObject);
                _gridObject = null;
            }
            if (_gridMesh != null)
            {
                KillObject(_gridMesh);
                _gridMesh = null;
            }

            float halfSize = 12f;
            if (Mode == PreviewMode.SwarmBenchmark)
            {
                int cols = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(SwarmCount)));
                halfSize = Mathf.Max(16f, cols * SwarmSpacing * 0.65f + 6f);
            }

            var groundGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            groundGo.name = "ReferenceGround";
            groundGo.transform.SetParent(_stageContent, false);
            groundGo.transform.localPosition = new Vector3(0f, -0.05f, 0f);
            groundGo.transform.localScale = new Vector3(halfSize * 2f, 0.1f, halfSize * 2f);
            groundGo.hideFlags = HideFlags.DontSave;
            var col = groundGo.GetComponent<Collider>();
            if (col != null)
            {
                KillObject(col);
            }

            var groundRenderer = groundGo.GetComponent<MeshRenderer>();
            if (groundRenderer != null)
            {
                var mat = CreateSolidStageMaterial(new Color(0.20f, 0.215f, 0.235f, 1f), 0.15f);
                _runtimeTempMaterials.Add(mat);
                groundRenderer.sharedMaterial = mat;
                groundRenderer.receiveShadows = true;
                groundRenderer.shadowCastingMode = ShadowCastingMode.Off;
            }
            _groundPlane = groundGo.transform;

            if (!ShowGrid)
            {
                return;
            }

            int gridHalf = Mathf.Clamp(Mathf.CeilToInt(halfSize), 8, 120);
            int step = gridHalf > 40 ? 5 : 1;
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            int idx = 0;

            for (int x = -gridHalf; x <= gridHalf; x += step)
            {
                vertices.Add(new Vector3(x, 0.002f, -gridHalf));
                vertices.Add(new Vector3(x, 0.002f, gridHalf));
                indices.Add(idx++);
                indices.Add(idx++);
            }
            for (int z = -gridHalf; z <= gridHalf; z += step)
            {
                vertices.Add(new Vector3(-gridHalf, 0.002f, z));
                vertices.Add(new Vector3(gridHalf, 0.002f, z));
                indices.Add(idx++);
                indices.Add(idx++);
            }

            _gridMesh = new Mesh { name = "ArtPreviewGridMesh" };
            _gridMesh.SetVertices(vertices);
            _gridMesh.SetIndices(indices, MeshTopology.Lines, 0);
            _gridMesh.RecalculateBounds();
            _gridMesh.hideFlags = HideFlags.DontSave;

            _gridObject = new GameObject("ReferenceGridLines");
            _gridObject.transform.SetParent(_stageContent, false);
            _gridObject.hideFlags = HideFlags.DontSave;
            _gridObject.AddComponent<MeshFilter>().sharedMesh = _gridMesh;
            var mr = _gridObject.AddComponent<MeshRenderer>();
            var lineMat = CreateUnlitLineMaterial(new Color(0.36f, 0.39f, 0.43f, 0.85f));
            _runtimeTempMaterials.Add(lineMat);
            mr.sharedMaterial = lineMat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private void RebuildDisplayedContent()
        {
            ClearDisplayedModels();

            if (_entries.Count == 0)
            {
                RefreshCatalog();
            }
            if (_entries.Count == 0)
            {
                return;
            }

            SelectedAssetIndex = Mathf.Clamp(SelectedAssetIndex, 0, _entries.Count - 1);
            var entry = _entries[SelectedAssetIndex];

            if (Mode == PreviewMode.SingleInspect)
            {
                BuildSingleUnit(entry);
            }
            else
            {
                BuildSwarm(entry);
            }

            _lastBuiltMode = Mode;
            _lastBuiltAssetIndex = SelectedAssetIndex;
            _lastBuiltMountTurret = MountDefaultTurret;
            _lastBuiltTurretIndex = SelectedTurretIndex;
            _lastBuiltDetailMode = DetailMode;
            _lastBuiltCompareSpacing = CompareSpacing;
            _lastBuiltRenderPath = RenderPath;
            _lastBuiltSwarmCount = SwarmCount;
            _lastBuiltSwarmSpacing = SwarmSpacing;
            _lastBuiltSwarmMountTurret = SwarmMountTurret;
        }

        private void CycleDetailCompareMode()
        {
            if (Mode != PreviewMode.SingleInspect || _entries.Count == 0)
            {
                return;
            }
            var cur = _entries[Mathf.Clamp(SelectedAssetIndex, 0, _entries.Count - 1)];
            if (cur == null || !cur.HasHighPoly)
            {
                return;
            }
            var next = (DetailCompareMode)(((int)DetailMode + 1) % 3);
            SetDetailCompareMode(next);
        }

        /// <summary>
        /// 切换单机高/低模检视模式（原地切换高低模时保持相机位姿方便贴脸闪切对比）。
        /// </summary>
        public void SetDetailCompareMode(DetailCompareMode mode)
        {
            if (DetailMode == mode)
            {
                return;
            }
            var prev = DetailMode;
            DetailMode = mode;
            _dirtyModel = true;
            SyncStageNow();
            if (mode == DetailCompareMode.SideBySide && prev != DetailCompareMode.SideBySide)
            {
                float minDist = Mathf.Max(3.6f, CompareSpacing * 1.9f);
                if (_orbitDistance < minDist)
                {
                    _orbitDistance = minDist;
                    UpdateCameraTransform();
                }
            }
        }

        private void BuildSingleUnit(ArtPreviewEntry entry)
        {
            bool attachTurret = ShouldAttachTurret(entry);
            var effectiveMode = entry.HasHighPoly ? DetailMode : DetailCompareMode.LowPolyOnly;
            _singleLowRoot = null;
            _singleHighRoot = null;
            _lowPolyStats = default;
            _highPolyStats = default;

            if (effectiveMode == DetailCompareMode.LowPolyOnly)
            {
                _singleRoot = InstantiatePreviewUnit(entry, attachTurret, _stageContent);
                _singleRoot.name = $"Preview_{(entry.Prefab != null ? entry.Prefab.name : "Unit")}";
                _singleRoot.transform.localPosition = Vector3.zero;
                _singleRoot.transform.localRotation = Quaternion.Euler(0f, _turntableAngle, 0f);
                _singleLowRoot = _singleRoot;
            }
            else if (effectiveMode == DetailCompareMode.HighPolyOnly)
            {
                _singleRoot = InstantiatePrefabWithOptionalTurret(entry.HighPolyPrefab, entry, attachTurret, _stageContent);
                _singleRoot.name = $"Preview_HiPoly_{(entry.HighPolyPrefab != null ? entry.HighPolyPrefab.name : "Unit")}";
                _singleRoot.transform.localPosition = Vector3.zero;
                _singleRoot.transform.localRotation = Quaternion.Euler(0f, _turntableAngle, 0f);
                _singleHighRoot = _singleRoot;
            }
            else
            {
                var container = new GameObject($"Preview_SideBySide_{(entry.Prefab != null ? entry.Prefab.name : "Unit")}");
                container.transform.SetParent(_stageContent, false);
                container.transform.localPosition = Vector3.zero;
                container.transform.localRotation = Quaternion.identity;
                container.hideFlags = HideFlags.DontSave;

                float half = CompareSpacing * 0.5f;
                _singleLowRoot = InstantiatePreviewUnit(entry, attachTurret, container.transform);
                _singleLowRoot.name = "Side_LowPoly";
                _singleLowRoot.transform.localPosition = new Vector3(-half, 0f, 0f);
                _singleLowRoot.transform.localRotation = Quaternion.Euler(0f, _turntableAngle, 0f);

                _singleHighRoot = InstantiatePrefabWithOptionalTurret(entry.HighPolyPrefab, entry, attachTurret, container.transform);
                _singleHighRoot.name = "Side_HighPoly";
                _singleHighRoot.transform.localPosition = new Vector3(half, 0f, 0f);
                _singleHighRoot.transform.localRotation = Quaternion.Euler(0f, _turntableAngle, 0f);

                _singleRoot = container;
            }

            FinalizeSingleRootSetup();
            if (effectiveMode == DetailCompareMode.LowPolyOnly)
            {
                _lowPolyStats = _currentStats;
            }
            else if (effectiveMode == DetailCompareMode.HighPolyOnly)
            {
                _highPolyStats = _currentStats;
            }
            else
            {
                _lowPolyStats = ArtPreviewAssetCatalog.MeasureRoot(_singleLowRoot);
                _highPolyStats = ArtPreviewAssetCatalog.MeasureRoot(_singleHighRoot);
            }
        }

        private bool ShouldAttachTurret(ArtPreviewEntry entry)
        {
            if (SelectedTurretIndex == 0)
            {
                return false;
            }
            if (SelectedTurretIndex > 0 && SelectedTurretIndex <= _turretOptions.Count)
            {
                return true;
            }
            return entry.IsCombinedMechPreset || MountDefaultTurret;
        }

        private GameObject ResolveSelectedTurretPrefab(ArtPreviewEntry entry)
        {
            if (SelectedTurretIndex > 0 && SelectedTurretIndex <= _turretOptions.Count)
            {
                return _turretOptions[SelectedTurretIndex - 1].Prefab;
            }
            return entry.DefaultTurretPrefab != null
                ? entry.DefaultTurretPrefab
                : ArtPreviewAssetCatalog.LoadDefaultTurretPrefab();
        }

        private void FinalizeSingleRootSetup()
        {
            if (_singleRoot == null)
            {
                return;
            }

            _currentStats = ArtPreviewAssetCatalog.MeasureRoot(_singleRoot);

            _singleParts.Clear();
            _singleSockets.Clear();
            _singleTurretYaws.Clear();
            _singleTurretPitches.Clear();
            _singleWheels.Clear();
            _singleBelts.Clear();
            _singleTrackShells.Clear();
            _singleTrackParents.Clear();
            _singleSpinners.Clear();
            _singleThrusters.Clear();
            _singleHexapodJoints.Clear();
            _singleQuadrupedDrivers.Clear();
            _singleSecondaryRig.Reset();
            _previewAnimWasActive = false;

            var curEntry = (_entries.Count > 0 && SelectedAssetIndex >= 0 && SelectedAssetIndex < _entries.Count)
                ? _entries[SelectedAssetIndex]
                : null;
            string rootHint = ((curEntry != null ? curEntry.AssetPath : string.Empty) + "_" + _singleRoot.name).ToLowerInvariant();
            bool isBuildingRoot = (curEntry != null && (curEntry.Category == ArtAssetCategory.Building || curEntry.Category == ArtAssetCategory.LogisticsItem))
                                  || rootHint.Contains("bld_") || rootHint.Contains("lgs_");
            bool isDropPod = rootHint.Contains("drop_pod");

            foreach (var mf in _singleRoot.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf == null)
                {
                    continue;
                }

                var t = mf.transform;
                Vector3 dir = CalculateExplodeDirection(t, _singleRoot.transform);
                _singleParts.Add(new PartRestPose
                {
                    Node = t,
                    BaseLocalPos = t.localPosition,
                    ExplodeDir = dir
                });
            }

            var claimed = new HashSet<Transform>();
            var wheelCandidates = new List<Transform>();
            var trackShellCandidates = new List<Transform>();

            // 1. 四足/多足步行敌军（排除投送舱着陆支脚与六足 18 关节 IK）
            if (!isDropPod)
            {
                void TryBindQuadruped(GameObject unitRoot)
                {
                    if (unitRoot == null) return;
                    var qd = new QuadrupedLegLocomotionDriver();
                    qd.Bind(unitRoot.transform);
                    if (qd.LegCount > 0)
                    {
                        qd.CollectClaimedTransforms(claimed);
                        _singleQuadrupedDrivers.Add(qd);
                    }
                }

                if (_lastBuiltDetailMode == DetailCompareMode.SideBySide && _singleLowRoot != null && _singleHighRoot != null)
                {
                    TryBindQuadruped(_singleLowRoot);
                    TryBindQuadruped(_singleHighRoot);
                }
                else
                {
                    TryBindQuadruped(_singleRoot);
                }
            }

            foreach (var t in _singleRoot.GetComponentsInChildren<Transform>(true))
            {
                if (t == null || t == _singleRoot.transform)
                {
                    continue;
                }

                if (t.name.StartsWith("skt_", StringComparison.OrdinalIgnoreCase))
                {
                    _singleSockets.Add(t);
                    continue;
                }

                string lower = t.name.ToLowerInvariant();

                // 2. 炮塔偏航与俯仰（兼容旧 p_turret/p_barrels 与正式 j_turret_yaw/j_turret_pitch/j_gun_pitch）
                if (string.Equals(lower, "p_turret", StringComparison.Ordinal)
                    || string.Equals(lower, "j_turret_yaw", StringComparison.Ordinal))
                {
                    _singleTurretYaws.Add(new PreviewRotPart { Node = t, BaseLocalRot = t.localRotation });
                    claimed.Add(t);
                    continue;
                }
                if (string.Equals(lower, "p_barrels", StringComparison.Ordinal)
                    || string.Equals(lower, "p_gun", StringComparison.Ordinal)
                    || string.Equals(lower, "j_turret_pitch", StringComparison.Ordinal)
                    || string.Equals(lower, "j_gun_pitch", StringComparison.Ordinal))
                {
                    string pitchAssetId = ArtJointAnimProfile.ResolveAssetIdForJoint(t, _singleRoot.transform);
                    bool hasLimits = ArtJointAnimProfile.TryGetTurretPitchLimits(pitchAssetId, out ArtTurretPitchLimits limits);
                    _singleTurretPitches.Add(new PreviewRotPart
                    {
                        Node = t,
                        BaseLocalRot = t.localRotation,
                        MinPitchDeg = hasLimits ? limits.MinDeg : 0f,
                        MaxPitchDeg = hasLimits ? limits.MaxDeg : 0f,
                        HasPitchLimits = hasLimits,
                    });
                    claimed.Add(t);
                    continue;
                }

                // 3. 六足 18 关节三角步态示范（j_leg_{fl,fr,ml,mr,rl,rr}_{hip,knee,ankle}）
                if (lower.StartsWith("j_leg_", StringComparison.Ordinal)
                    && (lower.Contains("_hip") || lower.Contains("_knee") || lower.Contains("_ankle")))
                {
                    int segKind = lower.Contains("_hip") ? 0 : (lower.Contains("_knee") ? 1 : 2);
                    bool groupA = lower.Contains("_fl_") || lower.Contains("_mr_") || lower.Contains("_rl_");
                    bool isLeft = lower.Contains("_fl_") || lower.Contains("_ml_") || lower.Contains("_rl_");
                    _singleHexapodJoints.Add(new PreviewHexapodPart
                    {
                        Node = t,
                        BaseLocalRot = t.localRotation,
                        SegmentKind = segKind,
                        PhaseOffsetRad = groupA ? 0f : Mathf.PI,
                        SideSign = isLeft ? 1f : -1f,
                    });
                    claimed.Add(t);
                    continue;
                }

                // 4. 履带带面 UV 滚动
                Renderer r = t.GetComponent<Renderer>();
                if (r != null && (lower.Contains("p_track_belt") || HasTrackScrollProperty(r)))
                {
                    _singleBelts.Add(new PreviewBeltPart
                    {
                        Renderer = r,
                        TileLength = ResolveTrackTileLength(r),
                        Scroll = 0f,
                    });
                    MaterialPropertyBlock mpb = PreviewMpb;
                    r.GetPropertyBlock(mpb);
                    mpb.SetFloat(PresentationMaterials.TrackScrollPropId, 0f);
                    r.SetPropertyBlock(mpb);
                    continue;
                }

                // 5. 履带总成节点（认领防重复驱动；无正式带面/负重轮时退化为微振）
                if (lower.StartsWith("j_track", StringComparison.Ordinal))
                {
                    trackShellCandidates.Add(t);
                    claimed.Add(t);
                    continue;
                }

                // 6. 无人机旋翼 / 掘进钻头 / 蠕虫刀盘 / 悬浮竖直涵道升力扇（外置喷口外壳 j_thruster_l/r 保持静态不摇摆）
                if (!isBuildingRoot && lower.StartsWith("j_", StringComparison.Ordinal))
                {
                    if (lower.Contains("rotor") || lower.Contains("thruster_fan"))
                    {
                        _singleSpinners.Add(new PreviewSpinnerPart
                        {
                            Node = t,
                            BaseLocalRot = t.localRotation,
                            Axis = Vector3.up,
                            DegPerSec = 540f,
                            AngleDeg = 0f,
                        });
                        claimed.Add(t);
                        continue;
                    }
                    if (lower.Contains("drill") || lower.Contains("cutter") || lower.Contains("auger"))
                    {
                        _singleSpinners.Add(new PreviewSpinnerPart
                        {
                            Node = t,
                            BaseLocalRot = t.localRotation,
                            Axis = Vector3.right,
                            DegPerSec = 320f,
                            AngleDeg = 0f,
                        });
                        claimed.Add(t);
                        continue;
                    }
                    if (lower.Contains("thruster"))
                    {
                        // 旧版外置涵道外壳节点仅声明占位防次级驱动器误摇摆，不再对整个涵道外壳做 Z 轴倾斜
                        claimed.Add(t);
                        continue;
                    }
                }

                // 7. 载具轮组与履带负重轮（跳过建筑粉碎滚筒 j_roller_*_spin）
                bool isBuildingRoller = isBuildingRoot && lower.StartsWith("j_roller", StringComparison.Ordinal);
                if (!isBuildingRoller
                    && !lower.Contains("fender") && !lower.Contains("frame") && !lower.Contains("belt") && !lower.Contains("bogie")
                    && (lower.Contains("sprocket") || lower.Contains("idler") || lower.Contains("wheel") || lower.Contains("roller")))
                {
                    wheelCandidates.Add(t);
                }
            }

            var wheelSet = new HashSet<Transform>(wheelCandidates);
            for (int i = 0; i < wheelCandidates.Count; i++)
            {
                Transform wt = wheelCandidates[i];
                bool hasWheelParent = false;
                Transform p = wt.parent;
                while (p != null && p != _singleRoot.transform)
                {
                    if (wheelSet.Contains(p))
                    {
                        hasWheelParent = true;
                        break;
                    }
                    p = p.parent;
                }

                if (hasWheelParent && !wt.name.ToLowerInvariant().Contains("spin"))
                {
                    continue;
                }

                float radius = 0.22f;
                MeshFilter wmf = wt.GetComponent<MeshFilter>();
                if (wmf != null && wmf.sharedMesh != null && wmf.sharedMesh.bounds.extents.y > 1e-4f)
                {
                    radius = Mathf.Clamp(wmf.sharedMesh.bounds.extents.y, 0.06f, 0.45f);
                }

                _singleWheels.Add(new PreviewWheelPart
                {
                    Node = wt,
                    BaseLocalRot = wt.localRotation,
                    Radius = radius,
                    RollDeg = 0f,
                });
                claimed.Add(wt);
            }

            if (_singleBelts.Count == 0 && _singleWheels.Count == 0)
            {
                for (int i = 0; i < trackShellCandidates.Count; i++)
                {
                    Transform tt = trackShellCandidates[i];
                    _singleTrackShells.Add(new PreviewTrackShellPart
                    {
                        Node = tt,
                        BaseLocalPos = tt.localPosition,
                        Phase = i * 1.1f,
                    });
                }
            }
            else
            {
                _singleTrackParents.AddRange(trackShellCandidates);
            }

            // 8. 全库剩余 j_* 关节统一接入 ArtSecondaryJointRig（覆盖全部建筑/物流阀门/13 Boss/30 敌军/13 玩家附属件，严防重复写同一 Transform）
            // 投送舱着陆支脚在接地待机预览保持静止不穿地（allowLandingLegJoints: false）
            _singleSecondaryRig.Bind(
                _singleRoot.transform,
                excludedTransforms: claimed,
                allowLandingLegJoints: false,
                includeBuildingJoints: true,
                isBuildingRoot: isBuildingRoot);

            _singleAnimatedJointSummary = BuildAnimatedJointSummary();

            CacheOriginalMaterials();
            ApplyShadingInspectMode(force: true);
            ApplyExplodePose();
            UpdateShadowSettings();
        }

        private string BuildAnimatedJointSummary()
        {
            var parts = new List<string>(6);
            int total = 0;

            int turretCnt = _singleTurretYaws.Count + _singleTurretPitches.Count;
            if (turretCnt > 0) { parts.Add($"炮塔 {turretCnt}"); total += turretCnt; }
            if (_singleHexapodJoints.Count > 0) { parts.Add($"六足示范 {_singleHexapodJoints.Count}"); total += _singleHexapodJoints.Count; }

            int quadLegs = 0;
            for (int i = 0; i < _singleQuadrupedDrivers.Count; i++) quadLegs += _singleQuadrupedDrivers[i].LegCount;
            if (quadLegs > 0) { parts.Add($"四足步态 {quadLegs}"); total += quadLegs; }

            int trackWheelCnt = _singleBelts.Count + _singleWheels.Count + _singleTrackShells.Count;
            if (trackWheelCnt > 0) { parts.Add($"履带/轮 {trackWheelCnt}"); total += trackWheelCnt; }

            int hoverCnt = _singleSpinners.Count + _singleThrusters.Count;
            if (hoverCnt > 0) { parts.Add($"旋翼/钻头/喷口 {hoverCnt}"); total += hoverCnt; }

            if (_singleSecondaryRig.JointCount > 0) { parts.Add($"功能关节 {_singleSecondaryRig.JointCount}"); total += _singleSecondaryRig.JointCount; }

            return total > 0
                ? $"活动件 {total}（{string.Join(" / ", parts)}）"
                : "无活动关节（静态资产）";
        }

        private void CacheOriginalMaterials()
        {
            _originalMaterials.Clear();
            ClearInspectTempMaterials();
            if (_singleRoot == null)
            {
                return;
            }

            foreach (var mr in _singleRoot.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (mr != null)
                {
                    _originalMaterials[mr] = mr.sharedMaterials;
                }
            }
        }

        private void ApplyShadingInspectMode(bool force = false)
        {
            if (!force && _lastAppliedShading == ShadingMode)
            {
                return;
            }
            _lastAppliedShading = ShadingMode;

            if (_singleRoot == null)
            {
                return;
            }

            if (ShadingMode == ShadingInspectMode.StandardPbr)
            {
                foreach (var kv in _originalMaterials)
                {
                    if (kv.Key != null)
                    {
                        kv.Key.sharedMaterials = kv.Value;
                    }
                }
                ClearInspectTempMaterials();
                return;
            }

            ClearInspectTempMaterials();
            Shader urpLit = PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
            foreach (var kv in _originalMaterials)
            {
                var mr = kv.Key;
                var origMats = kv.Value;
                if (mr == null || origMats == null) continue;

                var swapped = new Material[origMats.Length];
                for (int i = 0; i < origMats.Length; i++)
                {
                    var src = origMats[i];
                    var temp = new Material(urpLit) { hideFlags = HideFlags.DontSave };
                    if (ShadingMode == ShadingInspectMode.ClayGrey)
                    {
                        var col = new Color(0.56f, 0.58f, 0.61f, 1f);
                        if (temp.HasProperty("_BaseColor")) temp.SetColor("_BaseColor", col);
                        if (temp.HasProperty("_Color")) temp.SetColor("_Color", col);
                        if (temp.HasProperty("_Metallic")) temp.SetFloat("_Metallic", 0.05f);
                        if (temp.HasProperty("_Smoothness")) temp.SetFloat("_Smoothness", 0.35f);
                    }
                    else
                    {
                        var col = new Color(0.88f, 0.89f, 0.91f, 1f);
                        if (temp.HasProperty("_BaseColor")) temp.SetColor("_BaseColor", col);
                        if (temp.HasProperty("_Color")) temp.SetColor("_Color", col);
                        if (temp.HasProperty("_Metallic")) temp.SetFloat("_Metallic", 0.0f);
                        if (temp.HasProperty("_Smoothness")) temp.SetFloat("_Smoothness", 0.45f);
                        Texture bump = null;
                        if (src != null && src.HasProperty("_BumpMap"))
                        {
                            bump = src.GetTexture("_BumpMap");
                        }
                        if (bump != null && temp.HasProperty("_BumpMap"))
                        {
                            temp.SetTexture("_BumpMap", bump);
                            temp.EnableKeyword("_NORMALMAP");
                        }
                    }
                    _inspectTempMaterials.Add(temp);
                    swapped[i] = temp;
                }
                mr.sharedMaterials = swapped;
            }
        }

        private void ClearInspectTempMaterials()
        {
            for (int i = 0; i < _inspectTempMaterials.Count; i++)
            {
                if (_inspectTempMaterials[i] != null)
                {
                    KillObject(_inspectTempMaterials[i]);
                }
            }
            _inspectTempMaterials.Clear();
        }

        private void BuildSwarm(ArtPreviewEntry entry)
        {
            bool attachTurret = entry.IsCombinedMechPreset || SwarmMountTurret;
            var template = InstantiatePreviewUnit(entry, attachTurret, _stageContent);
            template.name = "SwarmTemplate";
            _currentStats = ArtPreviewAssetCatalog.MeasureRoot(template);

            int count = Mathf.Clamp(SwarmCount, 1, 2000);
            int cols = Mathf.Max(1, Mathf.CeilToInt(Mathf.Sqrt(count)));
            int rows = Mathf.Max(1, Mathf.CeilToInt((float)count / cols));
            float halfW = (cols - 1) * SwarmSpacing * 0.5f;
            float halfD = (rows - 1) * SwarmSpacing * 0.5f;

            _swarmBasePositions = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                _swarmBasePositions[i] = new Vector3(c * SwarmSpacing - halfW, 0f, r * SwarmSpacing - halfD);
            }

            if (RenderPath == SwarmRenderPath.PrefabInstances)
            {
                var swarmGo = new GameObject("[SwarmInstances]");
                swarmGo.transform.SetParent(_stageContent, false);
                swarmGo.hideFlags = HideFlags.DontSave;
                _swarmRoot = swarmGo.transform;
                _swarmPrefabUnits.Clear();

                for (int i = 0; i < count; i++)
                {
                    var inst = Instantiate(template, _swarmRoot, false);
                    inst.name = $"Unit_{i:D4}";
                    inst.transform.localPosition = _swarmBasePositions[i];
                    inst.transform.localRotation = Quaternion.identity;
                    SetHideFlagsRecursive(inst, HideFlags.DontSave);

                    Transform turretYaw = null;
                    Quaternion turretRot = Quaternion.identity;
                    foreach (var t in inst.GetComponentsInChildren<Transform>(true))
                    {
                        if (string.Equals(t.name, "p_turret", StringComparison.OrdinalIgnoreCase))
                        {
                            turretYaw = t;
                            turretRot = t.localRotation;
                            break;
                        }
                    }

                    _swarmPrefabUnits.Add(new SwarmPrefabUnit
                    {
                        Root = inst.transform,
                        TurretYaw = turretYaw,
                        TurretBaseRot = turretRot,
                        BasePos = _swarmBasePositions[i],
                        Phase = (i % 37) * 0.35f
                    });
                }

                KillObject(template);
                UpdateShadowSettings();
            }
            else
            {
                ExtractInstancedPartsFromTemplate(template);
                KillObject(template);
                AllocateBatchBuffers(count);
            }
        }

        private GameObject InstantiatePreviewUnit(ArtPreviewEntry entry, bool attachTurret, Transform parent)
        {
            return InstantiatePrefabWithOptionalTurret(entry.Prefab, entry, attachTurret, parent);
        }

        private GameObject InstantiatePrefabWithOptionalTurret(GameObject targetPrefab, ArtPreviewEntry entry, bool attachTurret, Transform parent)
        {
            var root = Instantiate(targetPrefab, parent, false);
            SetHideFlagsRecursive(root, HideFlags.DontSave);

            if (attachTurret)
            {
                var turretPrefab = ResolveSelectedTurretPrefab(entry);

                if (turretPrefab != null)
                {
                    Transform socket = FindChildRecursive(root.transform, "skt_weapon");
                    if (socket != null)
                    {
                        var turretGo = Instantiate(turretPrefab, socket, false);
                        turretGo.name = turretPrefab.name;
                        turretGo.transform.localPosition = Vector3.zero;
                        turretGo.transform.localRotation = Quaternion.identity;
                        turretGo.transform.localScale = Vector3.one;
                        SetHideFlagsRecursive(turretGo, HideFlags.DontSave);
                    }
                }
            }

            return root;
        }

        private void ExtractInstancedPartsFromTemplate(GameObject template)
        {
            _instancedParts.Clear();
            _instancedOverrideCount = 0;

            var matCache = new Dictionary<Material, Material>();
            Transform sktWeapon = FindChildRecursive(template.transform, "skt_weapon");
            Vector3 turretPivotInUnit = sktWeapon != null
                ? template.transform.InverseTransformPoint(sktWeapon.position)
                : Vector3.zero;

            var mfs = template.GetComponentsInChildren<MeshFilter>(true);
            foreach (var mf in mfs)
            {
                if (mf == null || mf.sharedMesh == null)
                {
                    continue;
                }
                var mr = mf.GetComponent<MeshRenderer>();
                if (mr == null || !mr.enabled)
                {
                    continue;
                }

                bool isTurretPart = sktWeapon != null && IsDescendantOf(mf.transform, sktWeapon)
                                    && IsTurretRotatingNode(mf.transform);

                Matrix4x4 localToUnit = template.transform.worldToLocalMatrix * mf.transform.localToWorldMatrix;
                Matrix4x4 localToPivot = Matrix4x4.Translate(-turretPivotInUnit) * localToUnit;

                var mats = mr.sharedMaterials;
                int subCount = Mathf.Min(mf.sharedMesh.subMeshCount, mats.Length);
                for (int s = 0; s < subCount; s++)
                {
                    var srcMat = mats[s];
                    if (srcMat == null)
                    {
                        continue;
                    }

                    Material renderMat = srcMat;
                    if (!srcMat.enableInstancing)
                    {
                        if (!matCache.TryGetValue(srcMat, out renderMat))
                        {
                            renderMat = new Material(srcMat)
                            {
                                name = srcMat.name + "_InstRuntime",
                                enableInstancing = true,
                                hideFlags = HideFlags.DontSave
                            };
                            matCache[srcMat] = renderMat;
                            _runtimeTempMaterials.Add(renderMat);
                            _instancedOverrideCount++;
                        }
                    }

                    _instancedParts.Add(new InstancedDrawPart
                    {
                        Mesh = mf.sharedMesh,
                        SubMeshIndex = s,
                        Material = renderMat,
                        LocalToUnit = localToUnit,
                        IsTurretPart = isTurretPart,
                        TurretPivotInUnit = turretPivotInUnit,
                        LocalToTurretPivot = localToPivot
                    });
                }
            }
        }

        private void AllocateBatchBuffers(int totalCount)
        {
            int numBatches = Mathf.CeilToInt((float)totalCount / MaxBatchCount);
            _batchMatrixBuffers = new Matrix4x4[numBatches][];
            for (int b = 0; b < numBatches; b++)
            {
                int size = b == numBatches - 1 ? totalCount - b * MaxBatchCount : MaxBatchCount;
                _batchMatrixBuffers[b] = new Matrix4x4[size];
            }
        }

        private void RenderSwarmGpuInstanced()
        {
            if (_instancedParts.Count == 0 || _swarmBasePositions.Length == 0 || _batchMatrixBuffers.Length == 0)
            {
                return;
            }

            float time = Application.isPlaying ? Time.time : 0f;
            int total = _swarmBasePositions.Length;
            ShadowCastingMode shadowMode = CastShadows ? ShadowCastingMode.On : ShadowCastingMode.Off;
            var worldBounds = new Bounds(Vector3.zero, new Vector3(1000f, 100f, 1000f));

            for (int p = 0; p < _instancedParts.Count; p++)
            {
                var part = _instancedParts[p];
                var rp = new RenderParams(part.Material)
                {
                    shadowCastingMode = shadowMode,
                    receiveShadows = true,
                    worldBounds = worldBounds,
                    layer = 0
                };

                int globalIdx = 0;
                for (int b = 0; b < _batchMatrixBuffers.Length; b++)
                {
                    var batch = _batchMatrixBuffers[b];
                    int batchLen = batch.Length;
                    for (int i = 0; i < batchLen && globalIdx < total; i++, globalIdx++)
                    {
                        Vector3 basePos = _swarmBasePositions[globalIdx];
                        if (SwarmAnimate && Application.isPlaying)
                        {
                            float phase = (globalIdx % 37) * 0.35f;
                            float bob = Mathf.Sin(time * 2.2f + phase) * 0.015f;
                            Vector3 pos = new Vector3(basePos.x, basePos.y + bob, basePos.z);

                            if (part.IsTurretPart)
                            {
                                float yaw = Mathf.Sin(time * 1.4f + phase) * 32f;
                                Matrix4x4 turretMat = Matrix4x4.Translate(pos + part.TurretPivotInUnit)
                                                      * Matrix4x4.Rotate(Quaternion.Euler(0f, yaw, 0f))
                                                      * part.LocalToTurretPivot;
                                batch[i] = turretMat;
                            }
                            else
                            {
                                batch[i] = Matrix4x4.Translate(pos) * part.LocalToUnit;
                            }
                        }
                        else
                        {
                            batch[i] = Matrix4x4.Translate(basePos) * part.LocalToUnit;
                        }
                    }

                    Graphics.RenderMeshInstanced(rp, part.Mesh, part.SubMeshIndex, batch, batchLen);
                }
            }
        }

        /// <summary>
        /// 供无头动画审查拍图器调用：按显式 (t, dt) 推进单机预览动画并立即更新全部关节。
        /// </summary>
        public void StepSingleInspectAnimationForAudit(float t, float dt)
        {
            if (Mode != PreviewMode.SingleInspect || _singleRoot == null)
            {
                return;
            }
            TickSingleInspectAnimations(t, dt, forceActive: AnimateParts);
        }

        /// <summary>
        /// 供无头动画审查拍图器调用：将单机全部动画关节归零复位至初始静止姿势。
        /// </summary>
        public void ResetSingleInspectAnimationsForAudit()
        {
            ResetSingleInspectAnimations();
        }

        /// <summary>
        /// 供无头动画审查拍图器调用：获取当前单机根节点的只读引用。
        /// </summary>
        public GameObject SingleRootForAudit => _singleRoot;

        /// <summary>
        /// 供无头动画审查拍图器调用：查询单个 Transform 在预览台实际被哪个驱动器认领及运动类型/轴向。
        /// </summary>
        public void DescribeAnimatedJointForAudit(Transform t, out string driverName, out string motionKind, out string axisSummary, out int driverHitCount)
        {
            driverName = "UNDRIVEN";
            motionKind = "None";
            axisSummary = "-";
            driverHitCount = 0;
            if (t == null)
            {
                return;
            }

            var hits = new List<string>(2);
            string firstMotion = "None";
            string firstAxis = "-";

            for (int i = 0; i < _singleTurretYaws.Count; i++)
            {
                if (ReferenceEquals(_singleTurretYaws[i].Node, t))
                {
                    hits.Add("PreviewTurretYaw");
                    if (firstMotion == "None") { firstMotion = "SwingYaw"; firstAxis = "Y(local)"; }
                }
            }
            for (int i = 0; i < _singleTurretPitches.Count; i++)
            {
                if (ReferenceEquals(_singleTurretPitches[i].Node, t))
                {
                    hits.Add("PreviewTurretPitch");
                    if (firstMotion == "None") { firstMotion = "SwingPitch"; firstAxis = "Z(local)"; }
                }
            }
            for (int i = 0; i < _singleWheels.Count; i++)
            {
                if (ReferenceEquals(_singleWheels[i].Node, t))
                {
                    hits.Add("PreviewWheel");
                    if (firstMotion == "None") { firstMotion = "WheelRoll"; firstAxis = "Z(local)"; }
                }
            }
            for (int i = 0; i < _singleTrackShells.Count; i++)
            {
                if (ReferenceEquals(_singleTrackShells[i].Node, t))
                {
                    hits.Add("PreviewTrackShell");
                    if (firstMotion == "None") { firstMotion = "TrackVib"; firstAxis = "Y(pos)"; }
                }
            }
            for (int i = 0; i < _singleTrackParents.Count; i++)
            {
                if (ReferenceEquals(_singleTrackParents[i], t))
                {
                    hits.Add("PreviewTrackParent(BeltUV+Rollers)");
                    if (firstMotion == "None") { firstMotion = "TrackCarrier"; firstAxis = "UV+Rollers"; }
                }
            }
            for (int i = 0; i < _singleSpinners.Count; i++)
            {
                if (ReferenceEquals(_singleSpinners[i].Node, t))
                {
                    hits.Add("PreviewSpinner");
                    if (firstMotion == "None")
                    {
                        firstMotion = "Spin";
                        firstAxis = FormatAxisVec(_singleSpinners[i].Axis);
                    }
                }
            }
            for (int i = 0; i < _singleThrusters.Count; i++)
            {
                if (ReferenceEquals(_singleThrusters[i].Node, t))
                {
                    hits.Add("PreviewThruster");
                    if (firstMotion == "None") { firstMotion = "TiltZ"; firstAxis = "Z(local)"; }
                }
            }
            for (int i = 0; i < _singleHexapodJoints.Count; i++)
            {
                if (ReferenceEquals(_singleHexapodJoints[i].Node, t))
                {
                    hits.Add("PreviewHexapod");
                    if (firstMotion == "None")
                    {
                        int k = _singleHexapodJoints[i].SegmentKind;
                        firstMotion = k == 0 ? "HipYaw" : (k == 1 ? "KneeLift" : "AnkleLevel");
                        firstAxis = k == 0 ? "Y(local)" : "Z(local)";
                    }
                }
            }
            for (int i = 0; i < _singleQuadrupedDrivers.Count; i++)
            {
                var claimed = new HashSet<Transform>();
                _singleQuadrupedDrivers[i].CollectClaimedTransforms(claimed);
                if (claimed.Contains(t))
                {
                    hits.Add("QuadrupedLegLocomotionDriver");
                    if (firstMotion == "None") { firstMotion = "QuadrupedTrot"; firstAxis = "Z+X(local)"; }
                }
            }
            for (int i = 0; i < _singleSecondaryRig.JointCount; i++)
            {
                if (ReferenceEquals(_singleSecondaryRig.GetJointTransform(i), t))
                {
                    hits.Add("ArtSecondaryJointRig");
                    if (firstMotion == "None")
                    {
                        SecondaryJointMotionKind sk = _singleSecondaryRig.GetJointKind(i);
                        firstMotion = sk.ToString();
                        firstAxis = DescribeSecondaryAxis(sk, _singleSecondaryRig.GetJointAxis(i), _singleSecondaryRig.GetJointWritesPosition(i));
                    }
                }
            }

            driverHitCount = hits.Count;
            if (hits.Count > 0)
            {
                driverName = string.Join("+", hits);
                motionKind = firstMotion;
                axisSummary = firstAxis;
            }
            else if (_singleRoot != null && ArtJointAnimProfile.IsIntentionalStatic(t, _singleRoot.transform))
            {
                driverName = "STATIC_INTENTIONAL";
                motionKind = "StaticIntentional";
                axisSummary = "Static";
            }
        }

        /// <summary>
        /// 供无头动画审查拍图器调用：按指定相机参数刷新预览舞台并返回相机引用。
        /// </summary>
        public Camera ConfigureCameraForAudit(Vector3 target, float yawDeg, float pitchDeg, float distance, float fovDeg = 38f)
        {
            BuildStageIfNeeded();
            if (_stageCamera != null)
            {
                _stageCamera.fieldOfView = fovDeg;
            }
            _orbitTarget = target;
            _orbitYaw = yawDeg;
            _orbitPitch = pitchDeg;
            _orbitDistance = distance;
            UpdateCameraTransform();
            return _stageCamera;
        }

        /// <summary>
        /// 供无头动画审查拍图器调用：直接加载指定资产进入单机舞台（支持强制关闭或挂载指定炮塔 Prefab）。
        /// </summary>
        public GameObject LoadEntryForAudit(ArtPreviewEntry entry, GameObject explicitTurretPrefab = null)
        {
            BuildStageIfNeeded();
            Mode = PreviewMode.SingleInspect;
            DetailMode = DetailCompareMode.LowPolyOnly;
            AutoTurntable = false;
            _turntableAngle = 0f;
            ShowSockets = false;
            MountDefaultTurret = false;
            SelectedTurretIndex = 0;
            _dirtyLighting = true;
            _dirtyGrid = true;

            ApplyLightingPreset();
            _dirtyLighting = false;
            RebuildGroundAndGrid();
            _dirtyGrid = false;

            ClearDisplayedModels();
            if (entry == null || entry.Prefab == null)
            {
                return null;
            }

            int foundIdx = _entries.FindIndex(e => string.Equals(e.AssetPath, entry.AssetPath, StringComparison.OrdinalIgnoreCase));
            if (foundIdx >= 0)
            {
                SelectedAssetIndex = foundIdx;
            }

            var root = Instantiate(entry.Prefab, _stageContent, false);
            root.name = $"Audit_{entry.Prefab.name}";
            root.transform.localPosition = Vector3.zero;
            root.transform.localRotation = Quaternion.identity;
            root.transform.localScale = Vector3.one;
            SetHideFlagsRecursive(root, HideFlags.DontSave);

            if (explicitTurretPrefab != null)
            {
                Transform socket = FindChildRecursive(root.transform, "skt_weapon");
                if (socket != null)
                {
                    var turretGo = Instantiate(explicitTurretPrefab, socket, false);
                    turretGo.name = explicitTurretPrefab.name;
                    turretGo.transform.localPosition = Vector3.zero;
                    turretGo.transform.localRotation = Quaternion.identity;
                    turretGo.transform.localScale = Vector3.one;
                    SetHideFlagsRecursive(turretGo, HideFlags.DontSave);
                }
            }

            _singleRoot = root;
            _singleLowRoot = root;
            _singleHighRoot = null;
            FinalizeSingleRootSetup();
            _lowPolyStats = _currentStats;
            _dirtyModel = false;
            return root;
        }

        private static string FormatAxisVec(Vector3 axis)
        {
            if (Mathf.Abs(axis.x) > 0.9f) return "X(local)";
            if (Mathf.Abs(axis.y) > 0.9f) return "Y(local)";
            if (Mathf.Abs(axis.z) > 0.9f) return "Z(local)";
            return $"({axis.x:F2},{axis.y:F2},{axis.z:F2})";
        }

        private static string DescribeSecondaryAxis(SecondaryJointMotionKind kind, Vector3 axis, bool writesPos)
        {
            if (kind == SecondaryJointMotionKind.PunchDownY)
            {
                return "-Y(down-punch)";
            }

            if (axis.sqrMagnitude > 1e-4f)
            {
                string suffix = writesPos ? "(pos)" : "(local)";
                if (Mathf.Abs(axis.x) > 0.9f) return (axis.x < 0f ? "-X" : "X") + suffix;
                if (Mathf.Abs(axis.y) > 0.9f) return (axis.y < 0f ? "-Y" : "Y") + suffix;
                if (Mathf.Abs(axis.z) > 0.9f) return (axis.z < 0f ? "-Z" : "Z") + suffix;
                return kind == SecondaryJointMotionKind.HingeRadial
                    ? $"Radial({axis.x:F2},{axis.z:F2})"
                    : $"({axis.x:F2},{axis.y:F2},{axis.z:F2}){suffix}";
            }

            switch (kind)
            {
                case SecondaryJointMotionKind.SpinY:
                case SecondaryJointMotionKind.SwingYaw:
                    return "Y(local)";
                case SecondaryJointMotionKind.SpinX:
                    return "X(local)";
                case SecondaryJointMotionKind.SpinZ:
                case SecondaryJointMotionKind.HingePitch:
                case SecondaryJointMotionKind.SwingPitch:
                    return "Z(local)";
                case SecondaryJointMotionKind.HingeRadial:
                    return "RadialTangent(local)";
                case SecondaryJointMotionKind.ReciprocateX:
                    return "X(pos)";
                case SecondaryJointMotionKind.ReciprocateY:
                    return "Y(pos)";
                case SecondaryJointMotionKind.ReciprocateZ:
                    return "Z(pos)";
                case SecondaryJointMotionKind.SlideOutward:
                    return "Outward(pos)";
                default:
                    return "-";
            }
        }

        private void TickAnimations()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            float t = Time.time;
            if (Mode == PreviewMode.SingleInspect && _singleRoot != null)
            {
                if (AutoTurntable)
                {
                    _turntableAngle = (_turntableAngle + TurntableSpeed * Time.unscaledDeltaTime) % 360f;
                    var rot = Quaternion.Euler(0f, _turntableAngle, 0f);
                    if (_lastBuiltDetailMode == DetailCompareMode.SideBySide && _singleLowRoot != null && _singleHighRoot != null)
                    {
                        _singleLowRoot.transform.localRotation = rot;
                        _singleHighRoot.transform.localRotation = rot;
                    }
                    else
                    {
                        _singleRoot.transform.localRotation = rot;
                    }
                }

                TickSingleInspectAnimations(t, Time.unscaledDeltaTime, forceActive: AnimateParts);
            }
            else if (Mode == PreviewMode.SwarmBenchmark && RenderPath == SwarmRenderPath.PrefabInstances)
            {
                for (int i = 0; i < _swarmPrefabUnits.Count; i++)
                {
                    var u = _swarmPrefabUnits[i];
                    if (u.Root == null)
                    {
                        continue;
                    }

                    if (SwarmAnimate)
                    {
                        float bob = Mathf.Sin(t * 2.2f + u.Phase) * 0.015f;
                        u.Root.localPosition = new Vector3(u.BasePos.x, u.BasePos.y + bob, u.BasePos.z);
                        if (u.TurretYaw != null)
                        {
                            float yaw = Mathf.Sin(t * 1.4f + u.Phase) * 32f;
                            u.TurretYaw.localRotation = u.TurretBaseRot * Quaternion.Euler(0f, yaw, 0f);
                        }
                    }
                    else
                    {
                        u.Root.localPosition = u.BasePos;
                        if (u.TurretYaw != null)
                        {
                            u.TurretYaw.localRotation = u.TurretBaseRot;
                        }
                    }
                }
            }
        }

        private void TickSingleInspectAnimations(float t, float dt, bool forceActive)
        {
            if (forceActive)
            {
                const float previewCruiseSpeed = 1.8f;

                float turretYaw = Mathf.Sin(t * 1.15f) * 35f;
                for (int i = 0; i < _singleTurretYaws.Count; i++)
                {
                    PreviewRotPart part = _singleTurretYaws[i];
                    if (part.Node != null)
                    {
                        part.Node.localRotation = part.BaseLocalRot * Quaternion.Euler(0f, turretYaw, 0f);
                    }
                }

                float defaultTurretPitch = Mathf.Clamp(4f + Mathf.Sin(t * 2.1f) * 8f, -6f, 25f);
                float pitchWave01 = 0.5f - 0.5f * Mathf.Cos(t * 2.2f);
                for (int i = 0; i < _singleTurretPitches.Count; i++)
                {
                    PreviewRotPart part = _singleTurretPitches[i];
                    if (part.Node != null)
                    {
                        float pDeg = part.HasPitchLimits
                            ? Mathf.Lerp(part.MinPitchDeg, part.MaxPitchDeg, pitchWave01)
                            : defaultTurretPitch;
                        part.Node.localRotation = part.BaseLocalRot * Quaternion.Euler(0f, 0f, pDeg);
                    }
                }

                for (int i = 0; i < _singleBelts.Count; i++)
                {
                    PreviewBeltPart belt = _singleBelts[i];
                    if (belt.Renderer == null)
                    {
                        continue;
                    }
                    belt.Scroll = Mathf.Repeat(belt.Scroll + (previewCruiseSpeed * dt) / belt.TileLength, 1f);
                    _singleBelts[i] = belt;
                    MaterialPropertyBlock mpb = PreviewMpb;
                    belt.Renderer.GetPropertyBlock(mpb);
                    mpb.SetFloat(PresentationMaterials.TrackScrollPropId, belt.Scroll);
                    belt.Renderer.SetPropertyBlock(mpb);
                }

                for (int i = 0; i < _singleWheels.Count; i++)
                {
                    PreviewWheelPart wheel = _singleWheels[i];
                    if (wheel.Node == null)
                    {
                        continue;
                    }
                    wheel.RollDeg = Mathf.Repeat(wheel.RollDeg - (previewCruiseSpeed * dt / wheel.Radius) * Mathf.Rad2Deg, 360f);
                    _singleWheels[i] = wheel;
                    wheel.Node.localRotation = Quaternion.AngleAxis(wheel.RollDeg, Vector3.forward) * wheel.BaseLocalRot;
                }

                for (int i = 0; i < _singleTrackShells.Count; i++)
                {
                    PreviewTrackShellPart shell = _singleTrackShells[i];
                    if (shell.Node == null)
                    {
                        continue;
                    }
                    float vib = Mathf.Sin(t * 18f + shell.Phase) * 0.004f;
                    shell.Node.localPosition = shell.BaseLocalPos + new Vector3(0f, vib, 0f);
                }

                for (int i = 0; i < _singleSpinners.Count; i++)
                {
                    PreviewSpinnerPart spin = _singleSpinners[i];
                    if (spin.Node == null)
                    {
                        continue;
                    }
                    spin.AngleDeg = Mathf.Repeat(spin.AngleDeg + spin.DegPerSec * dt, 360f);
                    _singleSpinners[i] = spin;
                    spin.Node.localRotation = Quaternion.AngleAxis(spin.AngleDeg, spin.Axis) * spin.BaseLocalRot;
                }

                float thrusterTilt = Mathf.Sin(t * 2.2f) * 12f;
                for (int i = 0; i < _singleThrusters.Count; i++)
                {
                    PreviewRotPart thr = _singleThrusters[i];
                    if (thr.Node != null)
                    {
                        thr.Node.localRotation = Quaternion.AngleAxis(thrusterTilt, Vector3.forward) * thr.BaseLocalRot;
                    }
                }

                // 六足 18 关节三角步态演示（髋摆 + 膝抬 + 踝平）
                if (_singleHexapodJoints.Count > 0)
                {
                    float gaitPhase = t * 4.2f;
                    for (int i = 0; i < _singleHexapodJoints.Count; i++)
                    {
                        PreviewHexapodPart hp = _singleHexapodJoints[i];
                        if (hp.Node == null)
                        {
                            continue;
                        }
                        float lp = gaitPhase + hp.PhaseOffsetRad;
                        if (hp.SegmentKind == 0)
                        {
                            float hipYaw = Mathf.Sin(lp) * 14f * hp.SideSign;
                            hp.Node.localRotation = Quaternion.AngleAxis(hipYaw, Vector3.up) * hp.BaseLocalRot;
                        }
                        else if (hp.SegmentKind == 1)
                        {
                            float kneeLift = Mathf.Max(0f, Mathf.Cos(lp)) * 18f;
                            hp.Node.localRotation = hp.BaseLocalRot * Quaternion.AngleAxis(kneeLift, Vector3.forward);
                        }
                        else
                        {
                            float ankleLevel = -Mathf.Max(0f, Mathf.Cos(lp)) * 13f;
                            hp.Node.localRotation = hp.BaseLocalRot * Quaternion.AngleAxis(ankleLevel, Vector3.forward);
                        }
                    }
                }

                // 四足敌军对角交替步态
                for (int i = 0; i < _singleQuadrupedDrivers.Count; i++)
                {
                    _singleQuadrupedDrivers[i].Update(dt, previewCruiseSpeed, 0f, applyTransforms: true);
                }

                // 全部建筑/物流/Boss/敌军/玩家附属功能关节
                _singleSecondaryRig.Update(dt, applyTransforms: true);

                _previewAnimWasActive = true;
            }
            else if (_previewAnimWasActive)
            {
                ResetSingleInspectAnimations();
            }
        }

        private void ResetSingleInspectAnimations()
        {
            for (int i = 0; i < _singleTurretYaws.Count; i++)
            {
                if (_singleTurretYaws[i].Node != null) _singleTurretYaws[i].Node.localRotation = _singleTurretYaws[i].BaseLocalRot;
            }
            for (int i = 0; i < _singleTurretPitches.Count; i++)
            {
                if (_singleTurretPitches[i].Node != null) _singleTurretPitches[i].Node.localRotation = _singleTurretPitches[i].BaseLocalRot;
            }
            for (int i = 0; i < _singleBelts.Count; i++)
            {
                PreviewBeltPart belt = _singleBelts[i];
                belt.Scroll = 0f;
                _singleBelts[i] = belt;
                if (belt.Renderer != null)
                {
                    MaterialPropertyBlock mpb = PreviewMpb;
                    belt.Renderer.GetPropertyBlock(mpb);
                    mpb.SetFloat(PresentationMaterials.TrackScrollPropId, 0f);
                    belt.Renderer.SetPropertyBlock(mpb);
                }
            }
            for (int i = 0; i < _singleWheels.Count; i++)
            {
                PreviewWheelPart wheel = _singleWheels[i];
                wheel.RollDeg = 0f;
                _singleWheels[i] = wheel;
                if (wheel.Node != null)
                {
                    wheel.Node.localRotation = wheel.BaseLocalRot;
                }
            }
            for (int i = 0; i < _singleTrackShells.Count; i++)
            {
                if (_singleTrackShells[i].Node != null) _singleTrackShells[i].Node.localPosition = _singleTrackShells[i].BaseLocalPos;
            }
            for (int i = 0; i < _singleSpinners.Count; i++)
            {
                PreviewSpinnerPart spin = _singleSpinners[i];
                spin.AngleDeg = 0f;
                _singleSpinners[i] = spin;
                if (spin.Node != null) spin.Node.localRotation = spin.BaseLocalRot;
            }
            for (int i = 0; i < _singleThrusters.Count; i++)
            {
                if (_singleThrusters[i].Node != null) _singleThrusters[i].Node.localRotation = _singleThrusters[i].BaseLocalRot;
            }
            for (int i = 0; i < _singleHexapodJoints.Count; i++)
            {
                if (_singleHexapodJoints[i].Node != null) _singleHexapodJoints[i].Node.localRotation = _singleHexapodJoints[i].BaseLocalRot;
            }
            for (int i = 0; i < _singleQuadrupedDrivers.Count; i++)
            {
                _singleQuadrupedDrivers[i].Reset();
            }
            _singleSecondaryRig.Reset();
            _previewAnimWasActive = false;
        }

        private void ApplyExplodePose()
        {
            for (int i = 0; i < _singleParts.Count; i++)
            {
                var p = _singleParts[i];
                if (p.Node != null)
                {
                    p.Node.localPosition = p.BaseLocalPos + p.ExplodeDir * ExplodeFactor;
                }
            }
        }

        private static Vector3 CalculateExplodeDirection(Transform part, Transform root)
        {
            string name = part.name.ToLowerInvariant();
            if (name.Contains("barrel")) return new Vector3(0.32f, 0.45f, 0f);
            if (name.Contains("turret")) return new Vector3(0f, 0.38f, 0f);
            if (name.Contains("p_base")) return new Vector3(0f, 0.24f, 0f);
            if (name.Contains("_l")) return new Vector3(0f, 0.06f, 0.35f);
            if (name.Contains("_r")) return new Vector3(0f, 0.06f, -0.35f);

            Vector3 rel = root.InverseTransformPoint(part.position);
            if (rel.sqrMagnitude < 0.0001f)
            {
                return Vector3.up * 0.08f;
            }
            return (rel.normalized + Vector3.up * 0.3f) * 0.28f;
        }

        private void HandleOrbitCameraInput()
        {
            if (_stageCamera == null)
            {
                return;
            }

            float scale = _uiScale > 0.01f ? _uiScale : 1f;
            Vector2 guiMouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y) / scale;
            if (_leftPanelRect.Contains(guiMouse) || _rightPanelRect.Contains(guiMouse))
            {
                return;
            }

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.001f)
            {
                _orbitDistance = Mathf.Clamp(_orbitDistance * Mathf.Pow(0.88f, scroll), 0.20f, 250f);
            }

            bool altDown = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);
            if (Input.GetMouseButton(0) && !altDown)
            {
                _orbitYaw += Input.GetAxis("Mouse X") * 4.2f;
                _orbitPitch = Mathf.Clamp(_orbitPitch - Input.GetAxis("Mouse Y") * 3.6f, 4f, 88f);
            }
            else if (Input.GetMouseButton(2) || (Input.GetMouseButton(0) && altDown) || Input.GetMouseButton(1))
            {
                float panScale = _orbitDistance * 0.0022f;
                Vector3 right = _stageCamera.transform.right;
                Vector3 up = _stageCamera.transform.up;
                _orbitTarget -= right * (Input.GetAxis("Mouse X") * panScale);
                _orbitTarget -= up * (Input.GetAxis("Mouse Y") * panScale);
            }
        }

        private void UpdateCameraTransform()
        {
            if (_stageCamera == null)
            {
                return;
            }

            Quaternion rot = Quaternion.Euler(_orbitPitch, _orbitYaw, 0f);
            Vector3 offset = rot * new Vector3(0f, 0f, -_orbitDistance);
            _stageCamera.transform.position = _orbitTarget + offset;
            _stageCamera.transform.rotation = rot;
        }

        private float ComputeCurrentUnitRadius()
        {
            Vector3 s = _currentStats.BoundsSize;
            float maxDim = Mathf.Max(s.x, Mathf.Max(s.y, s.z));
            return maxDim > 0.01f ? maxDim * 0.55f : 0.9f;
        }

        private void ClearDisplayedModels()
        {
            _originalMaterials.Clear();
            ClearInspectTempMaterials();
            if (_singleRoot != null)
            {
                KillObject(_singleRoot);
                _singleRoot = null;
            }
            _singleLowRoot = null;
            _singleHighRoot = null;
            _lowPolyStats = default;
            _highPolyStats = default;
            if (_swarmRoot != null)
            {
                KillObject(_swarmRoot.gameObject);
                _swarmRoot = null;
            }
            _singleParts.Clear();
            _singleSockets.Clear();
            _singleTurretYaws.Clear();
            _singleTurretPitches.Clear();
            _singleWheels.Clear();
            _singleBelts.Clear();
            _singleTrackShells.Clear();
            _singleTrackParents.Clear();
            _singleSpinners.Clear();
            _singleThrusters.Clear();
            _singleHexapodJoints.Clear();
            _singleQuadrupedDrivers.Clear();
            _singleSecondaryRig.Reset();
            _singleAnimatedJointSummary = string.Empty;
            _previewAnimWasActive = false;
            _swarmPrefabUnits.Clear();
            _instancedParts.Clear();
            _instancedOverrideCount = 0;
        }

        private static bool HasTrackScrollProperty(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            for (int i = 0; mats != null && i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].HasProperty(PresentationMaterials.TrackScrollPropId))
                {
                    return true;
                }
            }
            return false;
        }

        private static float ResolveTrackTileLength(Renderer renderer)
        {
            Material[] mats = renderer.sharedMaterials;
            for (int i = 0; mats != null && i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].HasProperty(PresentationMaterials.TrackTileLengthPropId))
                {
                    float v = mats[i].GetFloat(PresentationMaterials.TrackTileLengthPropId);
                    if (v > 0.01f)
                    {
                        return Mathf.Clamp(v, 0.05f, 4f);
                    }
                }
            }
            return 0.36f;
        }

        private void CleanupStage()
        {
            ClearDisplayedModels();
            if (_gridObject != null)
            {
                KillObject(_gridObject);
                _gridObject = null;
            }
            if (_gridMesh != null)
            {
                KillObject(_gridMesh);
                _gridMesh = null;
            }
            for (int i = 0; i < _runtimeTempMaterials.Count; i++)
            {
                if (_runtimeTempMaterials[i] != null)
                {
                    KillObject(_runtimeTempMaterials[i]);
                }
            }
            _runtimeTempMaterials.Clear();
            ClearInspectTempMaterials();

            if (_stageContent != null)
            {
                KillObject(_stageContent.gameObject);
                _stageContent = null;
            }
        }

        private void OnGUI()
        {
            if (!Application.isPlaying)
            {
                return;
            }

            _uiScale = Mathf.Clamp(Screen.height / 900f, 1f, 1.75f);
            Matrix4x4 prevMatrix = GUI.matrix;
            GUIUtility.ScaleAroundPivot(new Vector2(_uiScale, _uiScale), Vector2.zero);
            try
            {
                if (Mode == PreviewMode.SingleInspect && ShowSockets && _stageCamera != null)
                {
                    DrawSocketMarkers();
                }
                if (Mode == PreviewMode.SingleInspect && _lastBuiltDetailMode == DetailCompareMode.SideBySide && _stageCamera != null)
                {
                    DrawCompareLabels();
                }

                DrawLeftControlPanel();
                DrawRightPerfPanel();

                string focusedControl = GUI.GetNameOfFocusedControl();
                _isTextInputFocused =
                    string.Equals(focusedControl, SearchFieldControlName, StringComparison.Ordinal) ||
                    string.Equals(focusedControl, ReviewNoteControlName, StringComparison.Ordinal);
            }
            finally
            {
                GUI.matrix = prevMatrix;
            }
        }

        private void DrawSocketMarkers()
        {
            float scale = _uiScale > 0.01f ? _uiScale : 1f;
            Color prevColor = GUI.color;
            for (int i = 0; i < _singleSockets.Count; i++)
            {
                var t = _singleSockets[i];
                if (t == null)
                {
                    continue;
                }

                Vector3 sp = _stageCamera.WorldToScreenPoint(t.position);
                if (sp.z <= 0.01f)
                {
                    continue;
                }

                float gx = sp.x / scale;
                float gy = (Screen.height - sp.y) / scale;
                GUI.color = new Color(0.25f, 0.95f, 0.72f, 0.92f);
                GUI.Box(new Rect(gx - 3f, gy - 3f, 6f, 6f), GUIContent.none);
                GUI.Label(new Rect(gx + 6f, gy - 10f, 150f, 20f), t.name);
            }
            GUI.color = prevColor;
        }

        private void DrawCompareLabels()
        {
            DrawWorldHeaderTag(_singleLowRoot, $"低模 ({_lowPolyStats.TriangleCount:N0} tris)", new Color(0.24f, 0.78f, 0.96f, 0.95f));
            DrawWorldHeaderTag(_singleHighRoot, $"高模 ({_highPolyStats.TriangleCount:N0} tris)", new Color(0.96f, 0.70f, 0.24f, 0.95f));
        }

        private void DrawWorldHeaderTag(GameObject root, string text, Color tint)
        {
            if (root == null || _stageCamera == null)
            {
                return;
            }
            float scale = _uiScale > 0.01f ? _uiScale : 1f;
            Vector3 sp = _stageCamera.WorldToScreenPoint(root.transform.position + new Vector3(0f, 1.05f, 0f));
            if (sp.z <= 0.01f)
            {
                return;
            }
            float gx = sp.x / scale;
            float gy = (Screen.height - sp.y) / scale;
            Color prev = GUI.color;
            GUI.color = new Color(0.08f, 0.10f, 0.13f, 0.85f);
            GUI.Box(new Rect(gx - 88f, gy - 14f, 176f, 24f), GUIContent.none);
            GUI.color = tint;
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
            GUI.Label(new Rect(gx - 88f, gy - 14f, 176f, 24f), text, style);
            GUI.color = prev;
        }

        private void DrawLeftControlPanel()
        {
            float logicalW = Screen.width / Mathf.Max(0.5f, _uiScale);
            float logicalH = Screen.height / Mathf.Max(0.5f, _uiScale);
            float panelWidth = Mathf.Min(368f, logicalW * 0.42f);
            float panelHeight = _panelCollapsed ? 38f : Mathf.Min(logicalH - 24f, 840f);
            _leftPanelRect = new Rect(12f, 12f, panelWidth, panelHeight);
            GUI.Box(_leftPanelRect, GUIContent.none);

            GUILayout.BeginArea(new Rect(_leftPanelRect.x + 10f, _leftPanelRect.y + 8f, _leftPanelRect.width - 20f, _leftPanelRect.height - 16f));

            GUILayout.BeginHorizontal();
            GUILayout.Label("<b>美术资源预览与细节检视台</b>");
            if (GUILayout.Button(_panelCollapsed ? "展开" : "折叠", GUILayout.Width(52f)))
            {
                _panelCollapsed = !_panelCollapsed;
            }
            GUILayout.EndHorizontal();

            if (_panelCollapsed)
            {
                GUILayout.EndArea();
                return;
            }

            GUILayout.Space(4f);

            var curEntry = (_entries.Count > 0 && SelectedAssetIndex >= 0 && SelectedAssetIndex < _entries.Count)
                ? _entries[SelectedAssetIndex]
                : null;

            // 模式切换
            GUILayout.BeginHorizontal();
            if (ToggleButton("单机精细检视", Mode == PreviewMode.SingleInspect))
            {
                SetMode(PreviewMode.SingleInspect);
            }
            if (ToggleButton("群体性能压测", Mode == PreviewMode.SwarmBenchmark))
            {
                SetMode(PreviewMode.SwarmBenchmark);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            // 分类筛选标签页（两行排布：5 + 4，覆盖全部 9 项）
            GUILayout.BeginHorizontal();
            if (ToggleButton("全部", FilterTab == AssetFilterTab.All)) { FilterTab = AssetFilterTab.All; RebuildFilteredIndices(); }
            if (ToggleButton("机体", FilterTab == AssetFilterTab.Mechs)) { FilterTab = AssetFilterTab.Mechs; RebuildFilteredIndices(); }
            if (ToggleButton("武器模块", FilterTab == AssetFilterTab.WeaponModules)) { FilterTab = AssetFilterTab.WeaponModules; RebuildFilteredIndices(); }
            if (ToggleButton("建筑", FilterTab == AssetFilterTab.Buildings)) { FilterTab = AssetFilterTab.Buildings; RebuildFilteredIndices(); }
            if (ToggleButton("敌人", FilterTab == AssetFilterTab.Enemies)) { FilterTab = AssetFilterTab.Enemies; RebuildFilteredIndices(); }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (ToggleButton("首领", FilterTab == AssetFilterTab.Bosses)) { FilterTab = AssetFilterTab.Bosses; RebuildFilteredIndices(); }
            if (ToggleButton("物流道具", FilterTab == AssetFilterTab.LogisticsItems)) { FilterTab = AssetFilterTab.LogisticsItems; RebuildFilteredIndices(); }
            if (ToggleButton("环境地标", FilterTab == AssetFilterTab.EnvironmentLandmarks)) { FilterTab = AssetFilterTab.EnvironmentLandmarks; RebuildFilteredIndices(); }
            if (ToggleButton("步骤对比", FilterTab == AssetFilterTab.StepPreviews)) { FilterTab = AssetFilterTab.StepPreviews; RebuildFilteredIndices(); }
            GUILayout.EndHorizontal();

            // 实时关键字搜索框 + 清空按钮
            GUILayout.BeginHorizontal();
            GUILayout.Label("搜索", GUILayout.Width(30f));
            GUI.SetNextControlName(SearchFieldControlName);
            string nextSearch = GUILayout.TextField(_searchQuery ?? string.Empty, GUILayout.ExpandWidth(true));
            if (!string.Equals(nextSearch, _searchQuery, StringComparison.Ordinal))
            {
                _searchQuery = nextSearch;
                RebuildFilteredIndices();
            }
            if (GUILayout.Button("×", GUILayout.Width(24f)))
            {
                _searchQuery = string.Empty;
                GUI.FocusControl(null);
                GUIUtility.keyboardControl = 0;
                _isTextInputFocused = false;
                RebuildFilteredIndices();
            }
            GUILayout.EndHorizontal();

            // 快捷切机 + 刷新
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("◀ [", GUILayout.Width(42f))) StepFilteredAsset(-1);
            if (GUILayout.Button("] ▶", GUILayout.Width(42f))) StepFilteredAsset(1);
            if (GUILayout.Button("刷新列表", GUILayout.ExpandWidth(true)))
            {
                RefreshCatalog();
                _dirtyModel = true;
            }
            GUILayout.EndHorizontal();

            // 常驻直接可见的可滚动机体选择列表（运行态点哪台秒切哪台）
            GUILayout.Label($"切换机体 / 资产 (共 {_filteredIndices.Count} 项，快捷键 [ ] 或 ← →)：");
            _assetScroll = GUILayout.BeginScrollView(_assetScroll, GUI.skin.box, GUILayout.Height(148f));
            for (int k = 0; k < _filteredIndices.Count; k++)
            {
                int idx = _filteredIndices[k];
                var item = _entries[idx];
                bool selected = idx == SelectedAssetIndex;
                string badge = _reviewStore.GetBadge(item.AssetPath);
                string displayLabel = string.IsNullOrEmpty(badge) ? item.DisplayName : $"{badge} {item.DisplayName}";
                string label = selected ? $"▶ {displayLabel}" : displayLabel;
                if (ToggleButton(label, selected) && !selected)
                {
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                    SelectEntryIndex(idx);
                }
            }
            if (_filteredIndices.Count == 0)
            {
                GUILayout.Label("（当前筛选/搜索下暂无模型，可清空搜索或点「刷新列表」）");
            }
            GUILayout.EndScrollView();

            // 一键审查标记与简短备注（独立写入 art_review_decisions.json，不修改 hub/index.json）
            if (curEntry != null && !string.IsNullOrEmpty(curEntry.AssetPath))
            {
                SyncReviewDraftForCurrentAsset();
                ArtReviewStatus curStatus = _reviewStore.GetStatus(curEntry.AssetPath);
                string curBadge = ArtPreviewReviewStore.StatusBadge(curStatus);
                string statusText = string.IsNullOrEmpty(curBadge) ? "未标记" : curBadge;
                GUILayout.Label($"<b>当前审查</b>: {statusText}  <size=11>{Path.GetFileNameWithoutExtension(curEntry.AssetPath)}</size>");

                GUILayout.BeginHorizontal();
                if (ToggleButtonColored("通过", curStatus == ArtReviewStatus.Pass, new Color(0.28f, 0.78f, 0.42f, 1f)))
                {
                    _reviewStore.SetDecision(curEntry.AssetPath, ArtReviewStatus.Pass, _reviewNoteDraft);
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                }
                if (ToggleButtonColored("小修", curStatus == ArtReviewStatus.MinorFix, new Color(0.92f, 0.68f, 0.22f, 1f)))
                {
                    _reviewStore.SetDecision(curEntry.AssetPath, ArtReviewStatus.MinorFix, _reviewNoteDraft);
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                }
                if (ToggleButtonColored("待重拼", curStatus == ArtReviewStatus.Rebake, new Color(0.88f, 0.34f, 0.32f, 1f)))
                {
                    _reviewStore.SetDecision(curEntry.AssetPath, ArtReviewStatus.Rebake, _reviewNoteDraft);
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                }
                if (GUILayout.Button("清除", GUILayout.Width(44f)))
                {
                    _reviewStore.Clear(curEntry.AssetPath);
                    _reviewNoteDraft = string.Empty;
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label("备注", GUILayout.Width(30f));
                GUI.SetNextControlName(ReviewNoteControlName);
                _reviewNoteDraft = GUILayout.TextField(_reviewNoteDraft ?? string.Empty, GUILayout.ExpandWidth(true));
                if (GUILayout.Button("保存", GUILayout.Width(44f)))
                {
                    _reviewStore.SetDecision(curEntry.AssetPath, curStatus, _reviewNoteDraft);
                    GUI.FocusControl(null);
                    GUIUtility.keyboardControl = 0;
                    _isTextInputFocused = false;
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.Space(4f);
            GUILayout.Label("视角快捷切换（F 聚焦 / R 重置 / 滚轮可 0.2m 贴脸微距）：");
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("45°展示")) ApplyCameraPreset(CameraPreset.Iso45);
            if (GUILayout.Button("55°实战")) ApplyCameraPreset(CameraPreset.Gameplay55);
            if (GUILayout.Button("正")) ApplyCameraPreset(CameraPreset.Front);
            if (GUILayout.Button("侧")) ApplyCameraPreset(CameraPreset.Side);
            if (GUILayout.Button("顶")) ApplyCameraPreset(CameraPreset.Top);
            if (GUILayout.Button("特写")) ApplyCameraPreset(CameraPreset.Closeup);
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.Label("表面与法线检视模式（不改磁盘源文件）：");
            GUILayout.BeginHorizontal();
            if (ToggleButton("标准 PBR", ShadingMode == ShadingInspectMode.StandardPbr))
            {
                ShadingMode = ShadingInspectMode.StandardPbr;
                ApplyShadingInspectMode();
            }
            if (ToggleButton("灰泥白模", ShadingMode == ShadingInspectMode.ClayGrey))
            {
                ShadingMode = ShadingInspectMode.ClayGrey;
                ApplyShadingInspectMode();
            }
            if (ToggleButton("白底法线光", ShadingMode == ShadingInspectMode.WhiteWithNormal))
            {
                ShadingMode = ShadingInspectMode.WhiteWithNormal;
                ApplyShadingInspectMode();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);
            GUILayout.Label("光照预设与参考环境：");
            GUILayout.BeginHorizontal();
            if (ToggleButton("棚拍三点", Lighting == LightingPreset.StudioThreePoint)) { Lighting = LightingPreset.StudioThreePoint; _dirtyLighting = true; }
            if (ToggleButton("战地日光", Lighting == LightingPreset.Battlefield55)) { Lighting = LightingPreset.Battlefield55; _dirtyLighting = true; }
            if (ToggleButton("法线检查", Lighting == LightingPreset.NormalCheck)) { Lighting = LightingPreset.NormalCheck; _dirtyLighting = true; }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label($"光向 {SunYaw:F0}°", GUILayout.Width(72f));
            float newYaw = GUILayout.HorizontalSlider(SunYaw, -180f, 180f);
            if (!Mathf.Approximately(newYaw, SunYaw)) { SunYaw = newYaw; _dirtyLighting = true; }
            bool newShadow = GUILayout.Toggle(CastShadows, "阴影", GUILayout.Width(50f));
            if (newShadow != CastShadows) { CastShadows = newShadow; _dirtyLighting = true; }
            bool newGrid = GUILayout.Toggle(ShowGrid, "网格", GUILayout.Width(50f));
            if (newGrid != ShowGrid) { ShowGrid = newGrid; _dirtyGrid = true; }
            GUILayout.EndHorizontal();

            GUILayout.Space(4f);

            if (Mode == PreviewMode.SingleInspect)
            {
                GUILayout.Label("<b>单机检视工具</b>");
                GUILayout.Label("高/低模检视对照 (快捷键 H)：");
                if (curEntry != null && curEntry.HasHighPoly)
                {
                    GUILayout.BeginHorizontal();
                    if (ToggleButton("低模", DetailMode == DetailCompareMode.LowPolyOnly)) SetDetailCompareMode(DetailCompareMode.LowPolyOnly);
                    if (ToggleButton("高模", DetailMode == DetailCompareMode.HighPolyOnly)) SetDetailCompareMode(DetailCompareMode.HighPolyOnly);
                    if (ToggleButton("高低并排", DetailMode == DetailCompareMode.SideBySide)) SetDetailCompareMode(DetailCompareMode.SideBySide);
                    GUILayout.EndHorizontal();

                    if (DetailMode == DetailCompareMode.SideBySide)
                    {
                        GUILayout.BeginHorizontal();
                        GUILayout.Label($"并排间距: {CompareSpacing:F1}m", GUILayout.Width(104f));
                        CompareSpacing = GUILayout.HorizontalSlider(CompareSpacing, 1.2f, 5.0f);
                        GUILayout.EndHorizontal();
                    }
                }
                else
                {
                    GUILayout.Label("<size=11>当前资产未配置高模（可将 *_hipoly 放入 ArtPreview/_HighPoly/）</size>");
                }

                if (_singleSockets.Exists(s => s != null && string.Equals(s.name, "skt_weapon", StringComparison.OrdinalIgnoreCase)))
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("炮塔换装:", GUILayout.Width(64f));
                    bool noTurret = SelectedTurretIndex == 0 || (SelectedTurretIndex < 0 && curEntry != null && !curEntry.IsCombinedMechPreset && !MountDefaultTurret);
                    if (ToggleButton("不装", noTurret))
                    {
                        SelectedTurretIndex = 0;
                        MountDefaultTurret = false;
                        _dirtyModel = true;
                    }
                    for (int t = 0; t < _turretOptions.Count; t++)
                    {
                        bool active = SelectedTurretIndex == t + 1 || (SelectedTurretIndex < 0 && !noTurret && t == 0);
                        string shortTitle = _turretOptions[t].Prefab != null ? _turretOptions[t].Prefab.name : _turretOptions[t].DisplayName;
                        if (ToggleButton(shortTitle, active))
                        {
                            SelectedTurretIndex = t + 1;
                            MountDefaultTurret = true;
                            _dirtyModel = true;
                        }
                    }
                    GUILayout.EndHorizontal();
                }

                GUILayout.BeginHorizontal();
                AutoTurntable = GUILayout.Toggle(AutoTurntable, "转台旋转");
                AnimateParts = GUILayout.Toggle(AnimateParts, "部件动画");
                ShowSockets = GUILayout.Toggle(ShowSockets, "skt_* 挂点");
                GUILayout.EndHorizontal();

                if (_singleParts.Count > 1)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label($"部件爆炸拆检: {ExplodeFactor:P0}", GUILayout.Width(135f));
                    float newExplode = GUILayout.HorizontalSlider(ExplodeFactor, 0f, 1f);
                    if (!Mathf.Approximately(newExplode, ExplodeFactor))
                    {
                        SetExplode(newExplode);
                    }
                    if (GUILayout.Button("归位", GUILayout.Width(44f)))
                    {
                        SetExplode(0f);
                    }
                    GUILayout.EndHorizontal();
                }
            }
            else
            {
                GUILayout.Label("<b>群体渲染性能压测</b>");
                GUILayout.BeginHorizontal();
                if (ToggleButton("Prefab 实例", RenderPath == SwarmRenderPath.PrefabInstances))
                {
                    RenderPath = SwarmRenderPath.PrefabInstances;
                    _dirtyModel = true;
                    _perf.ResetHistory();
                }
                if (ToggleButton("GPU Instancing 直绘", RenderPath == SwarmRenderPath.GpuInstancingDirect))
                {
                    RenderPath = SwarmRenderPath.GpuInstancingDirect;
                    _dirtyModel = true;
                    _perf.ResetHistory();
                }
                GUILayout.EndHorizontal();

                GUILayout.Space(4f);
                GUILayout.BeginHorizontal();
                for (int i = 0; i < SwarmCountPresets.Length; i++)
                {
                    int c = SwarmCountPresets[i];
                    if (ToggleButton(c.ToString(), SwarmCount == c))
                    {
                        SwarmCount = c;
                        _dirtyModel = true;
                        _dirtyGrid = true;
                        _perf.ResetHistory();
                        ApplyCameraPreset(CameraPreset.FrameSwarm);
                    }
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"单位数量: {SwarmCount}", GUILayout.Width(96f));
                int newCount = Mathf.RoundToInt(GUILayout.HorizontalSlider(SwarmCount, 1f, 1000f));
                if (newCount != SwarmCount)
                {
                    SwarmCount = newCount;
                    _dirtyModel = true;
                    _dirtyGrid = true;
                }
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                GUILayout.Label($"阵型间距: {SwarmSpacing:F1}m", GUILayout.Width(96f));
                SwarmSpacing = GUILayout.HorizontalSlider(SwarmSpacing, 1.2f, 5.0f);
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                SwarmMountTurret = GUILayout.Toggle(SwarmMountTurret, "整机含炮台");
                SwarmAnimate = GUILayout.Toggle(SwarmAnimate, "动态摇摆/炮塔旋转");
                GUILayout.EndHorizontal();

                GUILayout.BeginHorizontal();
                if (GUILayout.Button("框选全阵")) ApplyCameraPreset(CameraPreset.FrameSwarm);
                if (GUILayout.Button("记录性能快照到 Console"))
                {
                    Debug.Log(GetPerfSummary());
                }
                GUILayout.EndHorizontal();
            }

            GUILayout.EndArea();
        }

        private void DrawRightPerfPanel()
        {
            float logicalW = Screen.width / Mathf.Max(0.5f, _uiScale);
            float width = 336f;
            float height = 350f;
            _rightPanelRect = new Rect(logicalW - width - 12f, 12f, width, height);
            GUI.Box(_rightPanelRect, GUIContent.none);

            GUILayout.BeginArea(new Rect(_rightPanelRect.x + 10f, _rightPanelRect.y + 8f, _rightPanelRect.width - 20f, _rightPanelRect.height - 16f));
            GUILayout.Label("<b>实时渲染性能与资产体检</b>");
            GUILayout.Label($"FPS: <b>{_perf.CurrentFps:F1}</b>   平均: {_perf.AvgFps:F1}   1% Low: {_perf.OnePercentLowFps:F1}");
            GUILayout.Label($"帧耗时: {_perf.FrameTimeMs:F2} ms   主线程: {_perf.MainThreadMs:F2} ms");
            GUILayout.Label($"DrawCalls: {_perf.DrawCalls:N0}   Batches: {_perf.Batches:N0}   SetPass: {_perf.SetPassCalls:N0}");
            GUILayout.Label($"渲染三角面: {_perf.Triangles:N0}   顶点: {_perf.Vertices:N0}");
            GUILayout.Label($"Shadow Casters: {_perf.ShadowCasters:N0}");

            if (Mode == PreviewMode.SwarmBenchmark)
            {
                long theoreticalTris = (long)_currentStats.TriangleCount * SwarmCount;
                string modeTag = RenderPath == SwarmRenderPath.GpuInstancingDirect
                    ? $"GPU Instancing ({_instancedParts.Count} submesh/单位, 临时开启={_instancedOverrideCount})"
                    : $"Prefab 独立实例化 ({SwarmCount} GameObject)";
                GUILayout.Label($"压测路径: {modeTag}");
                GUILayout.Label($"理论单帧总面数: {theoreticalTris:N0} tris");
            }

            GUILayout.Space(6f);
            GUILayout.Label("<b>单机模型规格核查</b>");
            var rightCur = (_entries.Count > 0 && SelectedAssetIndex >= 0 && SelectedAssetIndex < _entries.Count)
                ? _entries[SelectedAssetIndex]
                : null;
            if (Mode == PreviewMode.SingleInspect && rightCur != null && rightCur.HasHighPoly)
            {
                string modeName = DetailMode == DetailCompareMode.LowPolyOnly
                    ? "低模"
                    : (DetailMode == DetailCompareMode.HighPolyOnly ? "高模" : "左低右高并排");
                GUILayout.Label($"当前检视版本: <b>{modeName}</b>");
                if (DetailMode == DetailCompareMode.SideBySide && _lowPolyStats.TriangleCount > 0 && _highPolyStats.TriangleCount > 0)
                {
                    float ratio = (float)_highPolyStats.TriangleCount / _lowPolyStats.TriangleCount;
                    GUILayout.Label($"低模: {_lowPolyStats.TriangleCount:N0} tris   高模: {_highPolyStats.TriangleCount:N0} tris   比值: {ratio:F1}x");
                }
            }
            GUILayout.Label($"子网格数: {_currentStats.MeshFilterCount}   三角面: {_currentStats.TriangleCount:N0}   顶点: {_currentStats.VertexCount:N0}");
            GUILayout.Label($"材质数: {_currentStats.MaterialCount} (Instancing开启: {_currentStats.InstancedMaterialCount}/{_currentStats.MaterialCount})");
            GUILayout.Label($"Shader: {_currentStats.ShadersSummary}   最大贴图: {_currentStats.MaxTextureSize}px");
            GUILayout.Label($"尺寸(m): {_currentStats.BoundsSize.x:F3} × {_currentStats.BoundsSize.y:F3} × {_currentStats.BoundsSize.z:F3}   接地 minY: {_currentStats.GroundMinY:F4}");
            GUILayout.Label($"挂点数: {(_currentStats.SocketNames != null ? _currentStats.SocketNames.Count : 0)}");
            if (Mode == PreviewMode.SingleInspect && !string.IsNullOrEmpty(_singleAnimatedJointSummary))
            {
                GUILayout.Label($"预览动画: {_singleAnimatedJointSummary}");
            }

            if (!string.IsNullOrEmpty(_lastSnapshotText))
            {
                GUILayout.Space(4f);
                GUILayout.Label($"<size=11>{_lastSnapshotText}</size>");
            }

            GUILayout.EndArea();
        }

        private static bool ToggleButton(string text, bool active)
        {
            return ToggleButtonColored(text, active, new Color(0.28f, 0.72f, 0.92f, 1f));
        }

        private static bool ToggleButtonColored(string text, bool active, Color activeColor)
        {
            Color prev = GUI.backgroundColor;
            if (active)
            {
                GUI.backgroundColor = activeColor;
            }
            bool clicked = GUILayout.Button(text);
            GUI.backgroundColor = prev;
            return clicked;
        }

        private static Material CreateSolidStageMaterial(Color color, float smoothness)
        {
            Shader shader = PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
            var mat = new Material(shader) { hideFlags = HideFlags.DontSave };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", smoothness);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.05f);
            return mat;
        }

        private static Material CreateUnlitLineMaterial(Color color)
        {
            Shader shader = PresentationMaterials.FindShader(PresentationMaterialUse.Unlit);
            var mat = new Material(shader) { hideFlags = HideFlags.DontSave };
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            return mat;
        }

        private static Transform FindChildRecursive(Transform root, string targetName)
        {
            if (root == null) return null;
            if (string.Equals(root.name, targetName, StringComparison.OrdinalIgnoreCase)) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                var hit = FindChildRecursive(root.GetChild(i), targetName);
                if (hit != null) return hit;
            }
            return null;
        }

        private static bool IsDescendantOf(Transform child, Transform ancestor)
        {
            var cur = child;
            while (cur != null)
            {
                if (cur == ancestor) return true;
                cur = cur.parent;
            }
            return false;
        }

        private static bool IsTurretRotatingNode(Transform node)
        {
            var cur = node;
            while (cur != null)
            {
                string n = cur.name.ToLowerInvariant();
                if (n == "p_turret" || n == "p_barrels")
                {
                    return true;
                }
                if (n == "p_base" || n == "skt_weapon")
                {
                    return false;
                }
                cur = cur.parent;
            }
            return false;
        }

        private static void SetHideFlagsRecursive(GameObject go, HideFlags flags)
        {
            foreach (var t in go.GetComponentsInChildren<Transform>(true))
            {
                t.gameObject.hideFlags = flags;
            }
        }

        private static void KillObject(UnityEngine.Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying)
            {
                Destroy(obj);
            }
            else
            {
                DestroyImmediate(obj);
            }
        }
    }
}
#endif
