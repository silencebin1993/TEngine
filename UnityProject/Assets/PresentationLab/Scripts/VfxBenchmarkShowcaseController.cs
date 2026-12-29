#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using BinGames.Presentation;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.PresentationLab
{
    public enum ShowcaseMode
    {
        CombinedCombat = 0,
        TracerStress1500 = 1,
        ArtillerySixWay = 2,
        WarningUnderSmoke = 3,
        OilDeflagration = 4,
        ShortCircuit = 5,
        CuttingBeamCloseup = 6,
        MuzzleHitCloseup = 7
    }

    /// <summary>
    /// 多向光照战火烟雾与弹道特效综合验收舞台控制器（纯 Editor 演示场景用，不依赖运行时 YooAsset）。
    /// 支持自由视角 + 3 套预设机位、实时旋转太阳光观察烟雾受光面、1500 发分批实例化曳光弹压测、
    /// 重炮弯曲烟轨 + 多向浓烟 + 瞬态暖橙火光 + 焦坑贴花 + 浓烟正下方红预警圈 + 油污连锁燃爆 + 高压亮黄白电击短路 + 降闪护眼缩放。
    /// </summary>
    public sealed class VfxBenchmarkShowcaseController : MonoBehaviour
    {
        private const int MaxBatchSize = 1023;
        private const int StressTracerCount = 1500;
        private const int StressBatchCount = 2; // 1023 + 477
        private const int MaxGroundScars = 28;
        private const float FlashReducedScale = 0.45f;
        private const float DefaultSunPitch = 33f;
        private const float DefaultSunYaw = 136f;

        private static readonly int FlashAlphaScaleId = Shader.PropertyToID("_FlashAlphaScale");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int ProgressId = Shader.PropertyToID("_Progress");
        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int ScarSeedId = Shader.PropertyToID("_ScarSeed");
        private static readonly int CoreColorId = Shader.PropertyToID("_CoreColor");
        private static readonly int EdgeColorId = Shader.PropertyToID("_EdgeColor");

        private static readonly Color PlayerCyan = new Color(0.212f, 0.839f, 0.906f, 1f);      // #36D6E7
        private static readonly Color FoundryOrange = new Color(1.0f, 0.541f, 0.165f, 1f);     // #FF8A2A
        private static readonly Color HazardRed = new Color(0.898f, 0.282f, 0.302f, 1f);       // #E5484D
        private static readonly Color ElectricYellow = new Color(1.0f, 0.949f, 0.478f, 1f);    // #FFF27A（严禁青蓝）
        private static readonly Color WarmFireLightColor = new Color(1.0f, 0.56f, 0.18f, 1f);
        private static readonly Color OilFireLightColor = new Color(1.0f, 0.44f, 0.12f, 1f);
        private static readonly Color ElectricLightColor = new Color(1.0f, 0.95f, 0.58f, 1f);
        private static readonly Color SunWarmGold = new Color(1.0f, 0.847f, 0.659f, 1f);

        private struct CameraPresetDef
        {
            public string Label;
            public Vector3 Pivot;
            public float Pitch;
            public float Yaw;
            public float Distance;
        }

        private static readonly CameraPresetDef[] CameraPresets =
        {
            new CameraPresetDef { Label = "55° 混战全景", Pivot = new Vector3(-0.4f, 0.8f, 0.0f), Pitch = 55f, Yaw = 0f, Distance = 21.5f },
            new CameraPresetDef { Label = "35° 重炮爆炸火焰特写", Pivot = new Vector3(1.5f, 1.7f, -0.4f), Pitch = 35f, Yaw = 16f, Distance = 9.2f },
            new CameraPresetDef { Label = "35° 激光发射口与烧熔特写", Pivot = new Vector3(-2.2f, 1.15f, 1.45f), Pitch = 35f, Yaw = -14f, Distance = 16.5f },
            new CameraPresetDef { Label = "35° 高压精细分叉电弧特写", Pivot = new Vector3(4.3f, 0.9f, 3.3f), Pitch = 35f, Yaw = -22f, Distance = 6.8f },
            new CameraPresetDef { Label = "俯视预警与反应对比", Pivot = new Vector3(1.8f, 0.0f, 0.0f), Pitch = 82f, Yaw = 0f, Distance = 17.5f },
        };

        private sealed class PsBackup
        {
            public ParticleSystem Ps;
            public ParticleSystem.MinMaxGradient OriginalStartColor;
        }

        private sealed class RendererBackup
        {
            public Renderer Renderer;
            public Color OriginalColor;
            public bool HasBaseColor;
            public bool HasColor;
            public bool HasFlashAlphaScale;
            public float OriginalFlashScale;
        }

        private sealed class ActiveVfxEntry
        {
            public GameObject Root;
            public float BornSimTime;
            public float Lifetime;
            public bool IsWarning;
            public readonly List<PsBackup> ParticleSystems = new List<PsBackup>(4);
            public readonly List<RendererBackup> Renderers = new List<RendererBackup>(4);
        }

        private sealed class CurvedShellEntry
        {
            public GameObject Go;
            public Vector3 P0;
            public Vector3 P1;
            public Vector3 P2;
            public float Elapsed;
            public float Duration;
            public bool SpawnWarningOnImpact;
            public bool Detonated;
            public float DetachExpire;
        }

        private sealed class OilCascadeStep
        {
            public Vector3 Position;
            public float TriggerSimTime;
            public bool Triggered;
        }

        private sealed class BeamVisualEntry
        {
            public GameObject Go;
            public LineRenderer Line;
            public float BornSimTime;
            public float Lifetime;
            public Color BaseCoreColor;
            public bool IsElectric;
            public bool IsFractalArc;
            public int FractalDepth;
            public float JitterAmp;
            public float JitterInterval;
            public Vector3 Start;
            public Vector3 End;
            public Vector3[] CachedPoints;
            public BeamVisualEntry ParentArc;
            public int ParentSegmentIndex;
            public Vector3 BranchOffset;
            public int Seed;
            public float LastJitterTime;
        }

        private sealed class CuttingBeamRigEntry
        {
            public GameObject Root;
            public Transform MuzzleFlare;
            public Transform FocusRingInner;
            public Transform FocusRingOuter;
            public Transform HitMoltenSpot;
            public Transform HitSplashRing;
            public Renderer MuzzleFlareRenderer;
            public Renderer FocusRingInnerRenderer;
            public Renderer FocusRingOuterRenderer;
            public Renderer HitMoltenRenderer;
            public Renderer HitSplashRenderer;
            public readonly List<PsBackup> ParticleSystems = new List<PsBackup>(4);
            public Vector3 BeamDir;
            public float BornSimTime;
            public float ActiveDuration;
            public float TotalLifetime;
            public float RingBaseScaleInner;
            public float RingBaseScaleOuter;
        }

        private sealed class TracerState
        {
            public Vector3 Start;
            public Vector3 End;
            public Vector3 Direction;
            public float Progress;
            public float Speed;
            public float Length;
            public float Width;
            public bool IsPlayer;
        }

        [Header("环境与相机")]
        public Camera ShowcaseCamera;
        public Light SunLight;
        public Transform GroundPlane;

        [Header("对照单位（由 Builder 自动装配）")]
        public Transform[] PlayerUnits = Array.Empty<Transform>();
        public Transform[] EnemyUnits = Array.Empty<Transform>();
        public Transform[] PlayerMuzzlePoints = Array.Empty<Transform>();
        public Transform[] EnemyHitPoints = Array.Empty<Transform>();

        [Header("正式标杆特效预制体")]
        public GameObject PrefabCarrierProjectile;
        public GameObject PrefabAttackMuzzle;
        public GameObject PrefabAttackHit;
        public GameObject PrefabCarrierHeavy;
        public GameObject PrefabAttackExplosion;
        public GameObject PrefabWarningGround;
        public GameObject PrefabReactionFuelBlast;
        public GameObject PrefabReactionDeflagrate;
        public GameObject PrefabReactionShortCircuit;
        public GameObject PrefabCarrierBeam;

        [Header("直绘材质与低模（不依赖运行时热更新）")]
        public Mesh TracerMesh;
        public Material TracerCyanMaterial;
        public Material TracerFoundryMaterial;
        public Material BeamCyanMaterial;
        public Material ArcYellowMaterial;
        public Material WarningDecalMaterial;
        public Material OilSlickMaterial;
        public Material BeamFlareCyanMaterial;
        public Material MoltenSpotMaterial;
        public Material MuzzleFlashPhysMaterial;
        public Material DustShockwaveMaterial;
        public Material SmokeTrail6WayMaterial;
        public Material SparkHotMaterial;
        public Material SparkCyanMaterial;
        public Material SparkElectricMaterial;
        public Material GroundScarMaterial;
        public Texture2D GroundScarTexture;
        public Texture2D OilSlickMask;

        [Header("启动默认参数")]
        public ShowcaseMode InitialMode = ShowcaseMode.CombinedCombat;
        public bool AutoStartLoop = true;

        // 对外只读状态（供验收脚本校验）
        public ShowcaseMode CurrentMode { get; private set; }
        public bool IsPaused { get; private set; }
        public bool FlashReduced { get; private set; }
        public bool UiVisible { get; private set; } = true;
        public bool PanelCollapsed { get; private set; }
        public int ActiveCameraPreset { get; private set; }
        public float SunPitch { get; private set; } = DefaultSunPitch;
        public float SunYaw { get; private set; } = DefaultSunYaw;
        public int ActiveTracerCount { get; private set; }
        public int TracerBatchCount { get; private set; }
        public int ActiveExplosionLightCount => TransientExplosionLightPool.ActiveCount;
        public int ActiveVfxInstanceCount => _activeVfx.Count;
        public int ActiveGroundScarCount => _groundScars.Count;
        public int ActiveWarningCount
        {
            get
            {
                int c = 0;
                for (int i = 0; i < _activeVfx.Count; i++)
                {
                    if (_activeVfx[i].IsWarning)
                    {
                        c++;
                    }
                }
                return c;
            }
        }
        public float CurrentFps { get; private set; } = 60f;

        // 运行时容器
        private Transform _dynamicRoot;
        private Transform _scarRoot;
        private Transform _oilRoot;

        // 活跃效果池
        private readonly List<ActiveVfxEntry> _activeVfx = new List<ActiveVfxEntry>(64);
        private readonly List<CurvedShellEntry> _activeShells = new List<CurvedShellEntry>(16);
        private readonly List<OilCascadeStep> _oilCascade = new List<OilCascadeStep>(16);
        private readonly List<GameObject> _groundScars = new List<GameObject>(MaxGroundScars);
        private readonly List<GameObject> _oilDecals = new List<GameObject>(8);
        private readonly List<BeamVisualEntry> _activeBeams = new List<BeamVisualEntry>(32);
        private readonly List<CuttingBeamRigEntry> _activeBeamRigs = new List<CuttingBeamRigEntry>(4);
        private MaterialPropertyBlock _mpb;

        // 1500 发曳光弹实例化压测缓冲（零 GC）
        private bool _tracerStressActive;
        private TracerState[] _tracers;
        private Matrix4x4[] _tracerBatch0Matrices;
        private Matrix4x4[] _tracerBatch1Matrices;
        private Vector4[] _tracerBatch0Colors;
        private Vector4[] _tracerBatch1Colors;
        private MaterialPropertyBlock _tracerMpb0;
        private MaterialPropertyBlock _tracerMpb1;
        private Mesh _fallbackTracerMesh;
        private Material _fallbackTracerMaterial;
        private Mesh _quadMesh;
        private Mesh _focusRingMesh;
        private Material _fallbackLineMaterial;

        // 自由相机状态
        private Vector3 _camPivot = new Vector3(-0.4f, 0.8f, 0.0f);
        private float _camPitch = 55f;
        private float _camYaw;
        private float _camDistance = 21.5f;
        private Vector3 _lastMousePos;
        private bool _draggingOrbit;
        private bool _draggingPan;

        // 内部模拟时钟（独立于 Pause）
        private float _simTime;
        private float _nextCombinedSalvoTime;
        private float _nextCombinedHeavyTime;
        private float _nextCombinedReactionTime;
        private float _nextCombinedBeamTime;
        private int _combinedReactionToggle;
        private int _combinedTracerBurstCounter;
        private float _nextModeCycleTime;
        private int _artilleryShotCounter;
        private float _fpsSmoothAccum;
        private int _fpsSmoothFrames;
        private float _lastFpsSampleTime;

        // 中文界面字体与样式（微软雅黑，严禁乱码方块）
        private Font _cjkFont;
        private GUIStyle _panelStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _buttonStyle;
        private GUIStyle _buttonActiveStyle;
        private GUIStyle _smallButtonStyle;
        private GUIStyle _toggleStyle;
        private GUIStyle _statStyle;
        private Vector2 _panelScroll;
        private Rect _panelRect = new Rect(14f, 14f, 348f, 700f);
        private Rect _collapsedBtnRect = new Rect(14f, 14f, 140f, 34f);

        private void Awake()
        {
            if (ShowcaseCamera == null)
            {
                ShowcaseCamera = Camera.main;
            }
            if (SunLight == null)
            {
                SunLight = RenderSettings.sun;
            }

            _mpb = new MaterialPropertyBlock();
            EnsureDynamicRoots();
            InitTracerBuffers();
            EnsureFallbackAssets();
            InitCjkFont();

            if (SunLight != null)
            {
                SetSunAngles(DefaultSunPitch, DefaultSunYaw);
            }
            SetCameraPreset(0);
            ApplyCameraTransform();
            TransientExplosionLightPool.SetParent(_dynamicRoot);
        }

        private void Start()
        {
            if (QualitySettings.GetQualityLevel() < TransientExplosionLightPool.MinQualityLevelForLights)
            {
                Debug.LogWarning("[VfxBenchmarkShowcase] 当前画质档位低于高档，瞬态爆炸暖橙点光池不会激活。请在画质设置中切换到 High / VeryHigh / Ultra。");
            }

            if (AutoStartLoop)
            {
                SetMode(InitialMode);
            }
        }

        private void OnDestroy()
        {
            TransientExplosionLightPool.Clear();
            if (_fallbackTracerMesh != null)
            {
                Destroy(_fallbackTracerMesh);
                _fallbackTracerMesh = null;
            }
            if (_fallbackTracerMaterial != null)
            {
                Destroy(_fallbackTracerMaterial);
                _fallbackTracerMaterial = null;
            }
            if (_fallbackLineMaterial != null)
            {
                Destroy(_fallbackLineMaterial);
                _fallbackLineMaterial = null;
            }
            if (_quadMesh != null)
            {
                Destroy(_quadMesh);
                _quadMesh = null;
            }
            if (_focusRingMesh != null)
            {
                Destroy(_focusRingMesh);
                _focusRingMesh = null;
            }
        }

        private void Update()
        {
            float unscaledDt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);
            UpdateFps(unscaledDt);
            UpdateFreeCamera(unscaledDt);
            ApplyCameraTransform();

            if (!IsPaused)
            {
                float dt = Mathf.Min(Time.deltaTime, 0.05f);
                _simTime += dt;
                UpdateModeLoops();
                UpdateCurvedShells(dt);
                UpdateOilCascade();
                UpdateActiveVfx();
                UpdateBeams();
                UpdateBeamRigs(dt);
                UpdateTracers(dt);
                TransientExplosionLightPool.Tick(dt);
            }
            else
            {
                BillboardBeamRigs();
            }

            // 暂停定格时仍每帧绘制 1500 发曳光弹，方便细看与旋转太阳检查。
            RenderTracersIfActive();
        }

        // ============================================================
        // 供验收员自动化截图与用户界面共用的公开接口
        // ============================================================

        public void SetMode(ShowcaseMode mode)
        {
            ClearAll();
            CurrentMode = mode;
            _nextModeCycleTime = _simTime + 0.15f;

            switch (mode)
            {
                case ShowcaseMode.CombinedCombat:
                    SetCameraPreset(0);
                    _nextCombinedSalvoTime = _simTime;
                    _nextCombinedHeavyTime = _simTime + 0.1f;
                    _nextCombinedReactionTime = _simTime + 0.6f;
                    _nextCombinedBeamTime = _simTime + 0.35f;
                    // 开场即呈现一轮丰富画面：重炮烟柱 + 预警圈 + 油污起火 + 短路 + 切割束
                    TriggerArtilleryExplosion(new Vector3(1.6f, 0f, -0.4f), true);
                    LaunchCurvedArtillery(GetPlayerMuzzle(0), new Vector3(6.2f, 0f, -2.0f), false);
                    TriggerOilDeflagration(new Vector3(2.8f, 0f, 3.0f));
                    TriggerCuttingBeam();
                    break;

                case ShowcaseMode.TracerStress1500:
                    SetCameraPreset(0);
                    SpawnTracerStress1500(true);
                    break;

                case ShowcaseMode.ArtillerySixWay:
                    SetCameraPreset(1);
                    TriggerArtilleryExplosion(new Vector3(1.5f, 0f, -0.4f), false);
                    LaunchCurvedArtillery(GetPlayerMuzzle(0), new Vector3(5.8f, 0f, -1.6f), false);
                    _nextModeCycleTime = _simTime + 4.4f;
                    break;

                case ShowcaseMode.WarningUnderSmoke:
                    SetCameraPreset(4);
                    TriggerArtilleryExplosion(new Vector3(1.6f, 0f, 0.0f), true);
                    _nextModeCycleTime = _simTime + 4.6f;
                    break;

                case ShowcaseMode.OilDeflagration:
                    SetCameraPreset(1);
                    TriggerOilDeflagration(new Vector3(1.6f, 0f, -0.2f));
                    _nextModeCycleTime = _simTime + 4.8f;
                    break;

                case ShowcaseMode.ShortCircuit:
                    SetCameraPreset(3);
                    TriggerShortCircuit(GetEnemySurfaceAnchor(2));
                    _nextModeCycleTime = _simTime + 2.2f;
                    break;

                case ShowcaseMode.CuttingBeamCloseup:
                    SetCameraPreset(2);
                    TriggerCuttingBeam();
                    _nextModeCycleTime = _simTime + 2.4f;
                    break;

                case ShowcaseMode.MuzzleHitCloseup:
                    FrameMuzzleHitCloseup();
                    FireLightTracerBurst(true);
                    _nextModeCycleTime = _simTime + 0.16f;
                    break;
            }
        }

        public void SetSunAngles(float pitch, float yaw)
        {
            SunPitch = Mathf.Clamp(pitch, 15f, 70f);
            SunYaw = Mathf.Repeat(yaw, 360f);
            if (SunLight != null)
            {
                SunLight.transform.rotation = Quaternion.Euler(SunPitch, SunYaw, 0f);
                SunLight.color = SunWarmGold;
            }
        }

        public void SetCameraPreset(int index)
        {
            int safe = Mathf.Clamp(index, 0, CameraPresets.Length - 1);
            ActiveCameraPreset = safe;
            CameraPresetDef p = CameraPresets[safe];
            _camPivot = p.Pivot;
            _camPitch = p.Pitch;
            _camYaw = p.Yaw;
            _camDistance = p.Distance;
            ApplyCameraTransform();
        }

        public void SetFlashReduced(bool on)
        {
            FlashReduced = on;
            float scale = CurrentFlashScale;
            for (int i = 0; i < _activeVfx.Count; i++)
            {
                ApplyFlashScaleToEntry(_activeVfx[i], scale);
            }
            for (int i = 0; i < _activeBeams.Count; i++)
            {
                ApplyBeamColor(_activeBeams[i]);
            }
            for (int i = 0; i < _activeBeamRigs.Count; i++)
            {
                ApplyFlashScaleToBeamRig(_activeBeamRigs[i], scale);
            }
            for (int i = 0; i < _oilDecals.Count; i++)
            {
                ApplyFlashScaleToStandaloneObject(_oilDecals[i], scale);
            }
            if (_tracerStressActive)
            {
                RefreshTracerBatchColors();
            }
        }

        public void SetPaused(bool paused)
        {
            IsPaused = paused;
            for (int i = 0; i < _activeVfx.Count; i++)
            {
                var list = _activeVfx[i].ParticleSystems;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j].Ps == null) continue;
                    if (paused) list[j].Ps.Pause(true);
                    else list[j].Ps.Play(true);
                }
            }
            for (int i = 0; i < _activeShells.Count; i++)
            {
                if (_activeShells[i].Go == null) continue;
                var psArr = _activeShells[i].Go.GetComponentsInChildren<ParticleSystem>(true);
                for (int j = 0; j < psArr.Length; j++)
                {
                    if (paused) psArr[j].Pause(true);
                    else psArr[j].Play(true);
                }
            }
            for (int i = 0; i < _activeBeamRigs.Count; i++)
            {
                var list = _activeBeamRigs[i].ParticleSystems;
                for (int j = 0; j < list.Count; j++)
                {
                    if (list[j].Ps == null) continue;
                    if (paused) list[j].Ps.Pause(true);
                    else list[j].Ps.Play(true);
                }
            }
        }

        public void SetUiVisible(bool visible)
        {
            UiVisible = visible;
        }

        public void ClearAll()
        {
            for (int i = 0; i < _activeVfx.Count; i++)
            {
                if (_activeVfx[i].Root != null)
                {
                    Destroy(_activeVfx[i].Root);
                }
            }
            _activeVfx.Clear();

            for (int i = 0; i < _activeShells.Count; i++)
            {
                if (_activeShells[i].Go != null)
                {
                    Destroy(_activeShells[i].Go);
                }
            }
            _activeShells.Clear();

            _oilCascade.Clear();

            for (int i = 0; i < _groundScars.Count; i++)
            {
                if (_groundScars[i] != null)
                {
                    Destroy(_groundScars[i]);
                }
            }
            _groundScars.Clear();

            for (int i = 0; i < _oilDecals.Count; i++)
            {
                if (_oilDecals[i] != null)
                {
                    Destroy(_oilDecals[i]);
                }
            }
            _oilDecals.Clear();

            for (int i = 0; i < _activeBeams.Count; i++)
            {
                if (_activeBeams[i].Go != null)
                {
                    Destroy(_activeBeams[i].Go);
                }
            }
            _activeBeams.Clear();

            for (int i = 0; i < _activeBeamRigs.Count; i++)
            {
                if (_activeBeamRigs[i].Root != null)
                {
                    Destroy(_activeBeamRigs[i].Root);
                }
            }
            _activeBeamRigs.Clear();

            SpawnTracerStress1500(false);
            TransientExplosionLightPool.Clear();
        }

        /// <summary>
        /// 在指定地面位置立即引爆重炮多向光照爆炸：6-Way 浓烟柱 + 飞溅金属碎块 + 瞬态暖橙火光 + 焦坑贴花。
        /// 若 spawnWarningUnderneath 为 true，则在浓烟正下方同步弹出警报红倒计时预警圈。
        /// </summary>
        public void TriggerArtilleryExplosion(Vector3 pos, bool spawnWarningUnderneath)
        {
            EnsureDynamicRoots();
            Vector3 groundPos = new Vector3(pos.x, 0f, pos.z);

            SpawnPrefabVfx(PrefabAttackExplosion, groundPos + Vector3.up * 0.15f, Quaternion.identity, 1.35f, 5.4f, false);
            SpawnGroundScar(groundPos, UnityEngine.Random.Range(3.2f, 4.4f));
            TransientExplosionLightPool.SpawnFlash(
                groundPos + Vector3.up * 1.45f,
                WarmFireLightColor,
                26f,
                18f,
                0.65f,
                priority: 3,
                flashScale: CurrentFlashScale);

            if (spawnWarningUnderneath)
            {
                SpawnWarningRing(groundPos, 5.2f, 3.6f);
            }
        }

        /// <summary>
        /// 触发 10 连爆压测：在右侧战区同时展开 10 发重炮多向浓烟爆炸，验证池容量与 6 盏动态点光抢占调度。
        /// </summary>
        public void TriggerArtilleryBarrage10()
        {
            Vector3[] offsets =
            {
                new Vector3(1.2f, 0f, -0.4f),
                new Vector3(4.2f, 0f, -2.4f),
                new Vector3(5.6f, 0f,  0.8f),
                new Vector3(2.8f, 0f,  2.6f),
                new Vector3(7.4f, 0f, -0.6f),
                new Vector3(-0.6f, 0f,  1.8f),
                new Vector3(3.4f, 0f, -4.0f),
                new Vector3(6.8f, 0f,  3.2f),
                new Vector3(0.4f, 0f, -3.2f),
                new Vector3(8.4f, 0f,  1.8f),
            };
            for (int i = 0; i < offsets.Length; i++)
            {
                TriggerArtilleryExplosion(offsets[i], i == 0);
            }
        }

        /// <summary>
        /// 在目标位置铺设工业油污带，并按序连锁引爆成燃爆火墙与翻滚黑烟。
        /// </summary>
        public void TriggerOilDeflagration(Vector3 pos)
        {
            EnsureDynamicRoots();
            Vector3 center = new Vector3(pos.x, 0f, pos.z);
            Vector3 dir = new Vector3(0.88f, 0f, 0.47f).normalized;

            // 首点只播燃油初爆（FuelBlast），后续节点只播连锁燃爆（Deflagrate），间隔 2.4m，严禁同点双叠过曝死白。
            for (int i = -1; i <= 2; i++)
            {
                Vector3 p = center + dir * (i * 2.4f);
                SpawnOilSlickQuad(p, UnityEngine.Random.Range(3.2f, 4.2f), UnityEngine.Random.Range(0f, 360f));
                if (i == -1)
                {
                    DetonateOilNode(p, true);
                }
                else
                {
                    _oilCascade.Add(new OilCascadeStep
                    {
                        Position = p,
                        TriggerSimTime = _simTime + (i + 1) * 0.18f,
                        Triggered = false,
                    });
                }
            }
        }

        /// <summary>
        /// 在目标点触发真实分形树状细电弧网高压短路（严禁青蓝，防与玩家信号混淆）：
        /// 2 条 20 段中点位移主弧 + 7 条二级分叉子弧 + 4 条贴甲微型爬弧 + 密集黄白焊花火星 + 臭氧灰烟。
        /// </summary>
        public void TriggerShortCircuit(Vector3 pos)
        {
            EnsureDynamicRoots();
            Vector3 groundCenter = new Vector3(pos.x, 0f, pos.z);
            Vector3 hullCenter = groundCenter + Vector3.up * 0.85f;

            SpawnPrefabVfx(PrefabReactionShortCircuit, groundCenter + Vector3.up * 0.25f, Quaternion.identity, 1.0f, 1.9f, false);
            TransientExplosionLightPool.SpawnFlash(
                hullCenter + Vector3.up * 0.2f,
                ElectricLightColor,
                14f,
                9.5f,
                0.28f,
                priority: 2,
                flashScale: CurrentFlashScale);

            int baseSeed = Mathf.FloorToInt(_simTime * 100f) + UnityEngine.Random.Range(1, 997);

            // 1) 主弧 2 条：startWidth 0.055 -> endWidth 0.032，20 段中点位移分形折线，0.045s (22Hz) 刷新
            Vector3 mainA0 = hullCenter + new Vector3(-0.78f, 0.34f, -0.35f);
            Vector3 mainA1 = groundCenter + new Vector3(0.95f, 0.08f, 0.42f);
            BeamVisualEntry mainA = SpawnFractalArc(mainA0, mainA1, segments: 20, startWidth: 0.055f, endWidth: 0.032f,
                jitterAmp: 0.28f, lifetime: 1.55f, seed: baseSeed + 11, parent: null, parentSegIdx: 0, branchOffset: Vector3.zero);

            Vector3 mainB0 = hullCenter + new Vector3(0.56f, 0.46f, 0.22f);
            Vector3 mainB1 = groundCenter + new Vector3(-0.88f, 0.06f, 0.72f);
            BeamVisualEntry mainB = SpawnFractalArc(mainB0, mainB1, segments: 20, startWidth: 0.052f, endWidth: 0.030f,
                jitterAmp: 0.26f, lifetime: 1.45f, seed: baseSeed + 29, parent: null, parentSegIdx: 0, branchOffset: Vector3.zero);

            // 2) 二级分叉子弧 7 条：startWidth 0.026 -> endWidth 0.010，从主弧随机中点向装甲/地面炸开（0.45~1.15m）
            int[] segA = { 4, 8, 12, 16 };
            Vector3[] offA =
            {
                new Vector3(-0.55f, 0.38f, -0.58f),
                new Vector3(0.32f, 0.62f, -0.74f),
                new Vector3(0.68f, -0.36f, 0.56f),
                new Vector3(-0.42f, -0.45f, 0.62f),
            };
            for (int i = 0; i < segA.Length; i++)
            {
                SpawnFractalArc(Vector3.zero, Vector3.zero, segments: 8, startWidth: 0.026f, endWidth: 0.010f,
                    jitterAmp: 0.16f, lifetime: 1.45f, seed: baseSeed + 41 + i * 17, parent: mainA, parentSegIdx: segA[i], branchOffset: offA[i]);
            }

            int[] segB = { 5, 10, 15 };
            Vector3[] offB =
            {
                new Vector3(0.62f, 0.35f, -0.48f),
                new Vector3(-0.78f, 0.28f, -0.42f),
                new Vector3(0.24f, -0.38f, 0.68f),
            };
            for (int i = 0; i < segB.Length; i++)
            {
                SpawnFractalArc(Vector3.zero, Vector3.zero, segments: 8, startWidth: 0.024f, endWidth: 0.010f,
                    jitterAmp: 0.15f, lifetime: 1.38f, seed: baseSeed + 113 + i * 19, parent: mainB, parentSegIdx: segB[i], branchOffset: offB[i]);
            }

            // 3) 贴甲微型爬弧 4 条：width 0.020，在敌机外壳表面高频跳动
            Vector3[,] crawlPairs =
            {
                { new Vector3(-0.42f, 0.12f, -0.26f), new Vector3(0.18f, 0.44f, -0.14f) },
                { new Vector3(0.22f, 0.32f, 0.28f),   new Vector3(-0.28f, -0.04f, 0.42f) },
                { new Vector3(-0.18f, -0.12f, -0.38f), new Vector3(0.38f, -0.08f, -0.16f) },
                { new Vector3(-0.36f, 0.42f, 0.12f),  new Vector3(0.28f, 0.26f, -0.34f) },
            };
            for (int i = 0; i < 4; i++)
            {
                SpawnFractalArc(hullCenter + crawlPairs[i, 0], hullCenter + crawlPairs[i, 1], segments: 6,
                    startWidth: 0.020f, endWidth: 0.012f, jitterAmp: 0.09f, lifetime: 1.35f,
                    seed: baseSeed + 211 + i * 23, parent: null, parentSegIdx: 0, branchOffset: Vector3.zero);
            }

            // 4) 金属击穿点补发一团密集细亮黄白焊花火星
            SpawnBurstSparks(hullCenter + Vector3.up * 0.1f, Vector3.up, SparkElectricMaterial, 32, 0.04f, 0.10f, 4.5f, 11.5f, 0.45f, 1.3f, 82f);
        }

        /// <summary>
        /// 触发玩家青蓝切割光束：保留直束主体，完整实装发射口 5 层（耀芒+双反向旋转聚焦环+电离火星+散热汽雾+青蓝微光）
        /// 与受击烧熔 5 层（白热→熔橙熔池+50 颗焊渣火花雨+6-Way 焦糊灰烟+熔融焦痕+反溅微环与暖橙微点光）。
        /// </summary>
        public void TriggerCuttingBeam()
        {
            EnsureDynamicRoots();
            Vector3 start = GetPlayerMuzzle(2);
            Vector3 end = GetEnemyHit(2);
            Vector3 diff = end - start;
            if (diff.sqrMagnitude < 0.01f) return;
            Vector3 dir = diff.normalized;

            const float activeDur = 1.85f;
            const float smokeTailDur = 3.2f;

            // 100% 保留原有干净直束激光主体
            SpawnArcOrBeam(start, end, PlayerCyan, false, activeDur, 7);
            if (PrefabCarrierBeam != null)
            {
                SpawnPrefabVfx(PrefabCarrierBeam, (start + end) * 0.5f, Quaternion.LookRotation(dir), 1.0f, 1.4f, false);
            }

            var rigGo = new GameObject("CuttingBeamDetailRig");
            rigGo.transform.SetParent(_dynamicRoot, false);
            var rig = new CuttingBeamRigEntry
            {
                Root = rigGo,
                BeamDir = dir,
                BornSimTime = _simTime,
                ActiveDuration = activeDur,
                TotalLifetime = smokeTailDur,
                RingBaseScaleInner = 0.42f,
                RingBaseScaleOuter = 0.68f,
            };

            // ── 发射口 5 层 ──
            Material flareMat = BeamFlareCyanMaterial != null ? BeamFlareCyanMaterial : GetFallbackLineMaterial();
            Material ringMat = BeamFlareCyanMaterial != null ? BeamFlareCyanMaterial : (BeamCyanMaterial != null ? BeamCyanMaterial : GetFallbackLineMaterial());
            Material moltenMat = MoltenSpotMaterial != null ? MoltenSpotMaterial : GetFallbackLineMaterial();

            // ① 光学十字耀芒与聚焦核
            GameObject flareGo = CreateQuadChild("MuzzleOpticalFlare", start + dir * 0.08f, Quaternion.identity, 1.15f, rigGo.transform, flareMat);
            rig.MuzzleFlare = flareGo.transform;
            rig.MuzzleFlareRenderer = flareGo.GetComponent<Renderer>();

            // ② 2 层反向高速旋转微脉动青蓝电磁聚焦环（直径 0.42m & 0.68m，紧贴炮口 0.14m & 0.40m）
            Mesh ringMesh = GetOrCreateFocusRingMesh();
            Quaternion ringBaseRot = Quaternion.LookRotation(dir);
            GameObject ringIn = CreateMeshChild("FocusRingInner", start + dir * 0.14f, ringBaseRot, rig.RingBaseScaleInner, rigGo.transform, ringMesh, ringMat);
            GameObject ringOut = CreateMeshChild("FocusRingOuter", start + dir * 0.40f, ringBaseRot, rig.RingBaseScaleOuter, rigGo.transform, ringMesh, ringMat);
            rig.FocusRingInner = ringIn.transform;
            rig.FocusRingOuter = ringOut.transform;
            rig.FocusRingInnerRenderer = ringIn.GetComponent<Renderer>();
            rig.FocusRingOuterRenderer = ringOut.GetComponent<Renderer>();

            // ③ 侧喷高速电离青白火星
            ParticleSystem muzzleSparks = CreateRuntimePs("MuzzleIonSparks", start + dir * 0.06f, Quaternion.LookRotation(dir), rigGo.transform,
                SparkCyanMaterial, activeDur - 0.1f, maxParticles: 34, rateOverTime: 26f, burst: 8,
                lifeMin: 0.14f, lifeMax: 0.34f, speedMin: 3.2f, speedMax: 7.5f, sizeMin: 0.04f, sizeMax: 0.09f,
                gravityMod: 0.25f, coneAngle: 78f, radius: 0.06f, stretched: true, lengthScale: 3.0f,
                startColor: new Color(0.75f, 0.98f, 1.0f, 1f));
            RegisterRigPs(rig, muzzleSparks);

            // ④ 微弱散热汽雾
            if (SmokeTrail6WayMaterial != null)
            {
                ParticleSystem mist = CreateRuntimeSixWayPs("MuzzleCoolingMist", start + dir * 0.18f, rigGo.transform,
                    SmokeTrail6WayMaterial, activeDur, maxParticles: 10, rateOverTime: 5.5f,
                    lifeMin: 0.45f, lifeMax: 0.85f, speedMin: 0.35f, speedMax: 0.95f, sizeMin: 0.32f, sizeMax: 0.62f,
                    gravityMod: -0.18f, startColor: new Color(0.82f, 0.90f, 0.94f, 0.40f));
                RegisterRigPs(rig, mist);
            }

            // ⑤ 轻柔青蓝炮口瞬态点光（照亮冷雾白甲前端）
            TransientExplosionLightPool.SpawnFlash(start + dir * 0.18f, PlayerCyan, 9.5f, 6.5f, activeDur, priority: 2, flashScale: CurrentFlashScale);

            // ── 受击烧熔点 5 层 ──
            // ① 贴合敌机表面的持续白热→熔橙高温熔池核心
            Quaternion hitAlign = Quaternion.LookRotation(-dir);
            GameObject moltenGo = CreateQuadChild("HitMoltenSpot", end - dir * 0.08f, hitAlign, 0.88f, rigGo.transform, moltenMat);
            rig.HitMoltenSpot = moltenGo.transform;
            rig.HitMoltenRenderer = moltenGo.GetComponent<Renderer>();

            // ② 50 颗密集持续喷射金属焊渣火花雨（扇形反弹 + 重力下坠）
            ParticleSystem slagSparks = CreateRuntimePs("HitSlagSparkRain", end - dir * 0.06f, hitAlign, rigGo.transform,
                SparkHotMaterial, activeDur - 0.05f, maxParticles: 60, rateOverTime: 38f, burst: 22,
                lifeMin: 0.32f, lifeMax: 0.85f, speedMin: 4.5f, speedMax: 11.5f, sizeMin: 0.045f, sizeMax: 0.105f,
                gravityMod: 1.75f, coneAngle: 64f, radius: 0.08f, stretched: true, lengthScale: 3.2f,
                startColor: new Color(1.0f, 0.86f, 0.48f, 1f));
            RegisterRigPs(rig, slagSparks);

            // ③ 持续缓慢上飘的细缕 6-Way 焦糊灰烟（吃太阳斜光）
            if (SmokeTrail6WayMaterial != null)
            {
                ParticleSystem scorchSmoke = CreateRuntimeSixWayPs("HitScorchSmoke6Way", end + Vector3.up * 0.15f, rigGo.transform,
                    SmokeTrail6WayMaterial, activeDur, maxParticles: 14, rateOverTime: 4.8f,
                    lifeMin: 1.4f, lifeMax: 2.3f, speedMin: 0.25f, speedMax: 0.65f, sizeMin: 0.55f, sizeMax: 1.05f,
                    gravityMod: -0.22f, startColor: new Color(0.46f, 0.44f, 0.43f, 0.72f));
                RegisterRigPs(rig, scorchSmoke);
            }

            // ④ 渐暗熔融焦痕（地面贴花）
            SpawnGroundScar(new Vector3(end.x, 0f, end.z), 1.9f);

            // ⑤ 克制蓝白反溅微环 + 暖橙受击微点光
            GameObject splashGo = CreateQuadChild("HitCyanMicroSplash", end - dir * 0.10f, hitAlign, 0.56f, rigGo.transform, flareMat);
            rig.HitSplashRing = splashGo.transform;
            rig.HitSplashRenderer = splashGo.GetComponent<Renderer>();
            TransientExplosionLightPool.SpawnFlash(end - dir * 0.22f, OilFireLightColor, 14f, 8.5f, activeDur, priority: 3, flashScale: CurrentFlashScale);

            ApplyFlashScaleToBeamRig(rig, CurrentFlashScale);
            BillboardBeamRig(rig);
            _activeBeamRigs.Add(rig);
        }

        /// <summary>
        /// 开关 1500 发连射曳光弹 GPU 实例化压测（按 Unity 单批 1023 上限拆成 2 批：1023 + 477）。
        /// </summary>
        public void SpawnTracerStress1500(bool enabled)
        {
            _tracerStressActive = enabled;
            if (!enabled)
            {
                ActiveTracerCount = 0;
                TracerBatchCount = 0;
                return;
            }

            InitTracerBuffers();
            SeedAll1500Tracers();
            ActiveTracerCount = StressTracerCount;
            TracerBatchCount = StressBatchCount;
            RefreshTracerBatchColors();
        }

        // ============================================================
        // 内部模拟与循环逻辑
        // ============================================================

        private float CurrentFlashScale => FlashReduced ? FlashReducedScale : 1.0f;

        private void UpdateModeLoops()
        {
            switch (CurrentMode)
            {
                case ShowcaseMode.CombinedCombat:
                    if (_simTime >= _nextCombinedSalvoTime)
                    {
                        _nextCombinedSalvoTime = _simTime + 0.16f;
                        FireLightTracerBurst();
                    }
                    if (_simTime >= _nextCombinedHeavyTime)
                    {
                        _nextCombinedHeavyTime = _simTime + 3.2f;
                        _artilleryShotCounter++;
                        Vector3 muzzle = GetPlayerMuzzle(_artilleryShotCounter % 2);
                        Vector3 target = new Vector3(
                            UnityEngine.Random.Range(0.8f, 6.6f),
                            0f,
                            UnityEngine.Random.Range(-2.8f, 2.2f));
                        LaunchCurvedArtillery(muzzle, target, (_artilleryShotCounter % 2) == 0);
                    }
                    if (_simTime >= _nextCombinedReactionTime)
                    {
                        _nextCombinedReactionTime = _simTime + 4.5f;
                        _combinedReactionToggle++;
                        if ((_combinedReactionToggle % 2) == 0)
                        {
                            TriggerOilDeflagration(new Vector3(3.2f, 0f, 2.8f));
                        }
                        else
                        {
                            TriggerShortCircuit(new Vector3(4.5f, 0f, 2.4f));
                        }
                    }
                    if (_simTime >= _nextCombinedBeamTime)
                    {
                        _nextCombinedBeamTime = _simTime + 3.4f;
                        TriggerCuttingBeam();
                    }
                    break;

                case ShowcaseMode.ArtillerySixWay:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 4.2f;
                        LaunchCurvedArtillery(GetPlayerMuzzle(0), new Vector3(1.5f + UnityEngine.Random.Range(-1.1f, 1.4f), 0f, UnityEngine.Random.Range(-1.2f, 1.0f)), false);
                    }
                    break;

                case ShowcaseMode.WarningUnderSmoke:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 4.4f;
                        TriggerArtilleryExplosion(new Vector3(1.6f, 0f, 0.0f), true);
                    }
                    break;

                case ShowcaseMode.OilDeflagration:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 4.8f;
                        ClearOilDecals();
                        TriggerOilDeflagration(new Vector3(1.6f, 0f, -0.2f));
                    }
                    break;

                case ShowcaseMode.ShortCircuit:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 1.9f;
                        TriggerShortCircuit(GetEnemySurfaceAnchor(2));
                    }
                    break;

                case ShowcaseMode.CuttingBeamCloseup:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 2.4f;
                        TriggerCuttingBeam();
                    }
                    break;

                case ShowcaseMode.MuzzleHitCloseup:
                    if (_simTime >= _nextModeCycleTime)
                    {
                        _nextModeCycleTime = _simTime + 0.16f;
                        FireLightTracerBurst(true);
                    }
                    break;
            }
        }

        private Vector3 GetEnemySurfaceAnchor(int index)
        {
            Vector3 hit = GetEnemyHit(index);
            return new Vector3(hit.x, 0f, hit.z);
        }

        private void FrameMuzzleHitCloseup()
        {
            ActiveCameraPreset = 1;
            Vector3 muzzle = GetPlayerMuzzle(1);
            Vector3 hit = GetEnemyHit(2);
            _camPivot = Vector3.Lerp(muzzle, hit, 0.28f) + Vector3.up * 0.2f;
            _camPitch = 34f;
            _camYaw = 12f;
            _camDistance = 9.4f;
            ApplyCameraTransform();
        }

        private void FireLightTracerBurst(bool pinnedCloseup = false)
        {
            _combinedTracerBurstCounter++;
            Vector3 muzzle = pinnedCloseup ? GetPlayerMuzzle(1) : GetPlayerMuzzle(_combinedTracerBurstCounter % 2);
            Vector3 target = pinnedCloseup ? GetEnemyHit(2) : GetEnemyHit(_combinedTracerBurstCounter % Mathf.Max(1, EnemyHitPoints.Length));
            float spread = pinnedCloseup ? 0.25f : 0.9f;
            target += new Vector3(UnityEngine.Random.Range(-spread, spread), UnityEngine.Random.Range(-0.15f, 0.20f), UnityEngine.Random.Range(-spread, spread));
            Vector3 dir = (target - muzzle).normalized;

            SpawnPrefabVfx(PrefabAttackMuzzle, muzzle, Quaternion.LookRotation(dir), pinnedCloseup ? 1.05f : 0.72f, 0.55f, false);
            SpawnPrefabVfx(PrefabCarrierProjectile, muzzle + dir * 0.45f, Quaternion.LookRotation(dir), 1.0f, 0.65f, false);
            SpawnPrefabVfx(PrefabAttackHit, target, Quaternion.LookRotation(-dir), pinnedCloseup ? 1.0f : 0.78f, 0.60f, false);
        }

        private void LaunchCurvedArtillery(Vector3 start, Vector3 target, bool spawnWarning)
        {
            EnsureDynamicRoots();
            Vector3 groundTarget = new Vector3(target.x, 0f, target.z);
            Vector3 mid = Vector3.Lerp(start, groundTarget, 0.5f);
            mid.y += UnityEngine.Random.Range(5.2f, 7.0f);

            GameObject shellGo = null;
            if (PrefabCarrierHeavy != null)
            {
                shellGo = Instantiate(PrefabCarrierHeavy, start, Quaternion.LookRotation((mid - start).normalized), _dynamicRoot);
                ApplyFlashScaleToStandaloneObject(shellGo, CurrentFlashScale);
            }
            else
            {
                shellGo = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                shellGo.name = "FallbackHeavyShell";
                shellGo.transform.SetParent(_dynamicRoot, false);
                shellGo.transform.position = start;
                shellGo.transform.localScale = new Vector3(0.24f, 0.55f, 0.24f);
                Destroy(shellGo.GetComponent<Collider>());
                var r = shellGo.GetComponent<Renderer>();
                if (r != null && TracerFoundryMaterial != null)
                {
                    r.sharedMaterial = TracerFoundryMaterial;
                }
            }

            if (PrefabAttackMuzzle != null)
            {
                SpawnPrefabVfx(PrefabAttackMuzzle, start, Quaternion.LookRotation((mid - start).normalized), 1.2f, 0.7f, false);
            }

            _activeShells.Add(new CurvedShellEntry
            {
                Go = shellGo,
                P0 = start,
                P1 = mid,
                P2 = groundTarget + Vector3.up * 0.15f,
                Elapsed = 0f,
                Duration = 0.88f,
                SpawnWarningOnImpact = spawnWarning,
                Detonated = false,
                DetachExpire = 0f,
            });
        }

        private void UpdateCurvedShells(float dt)
        {
            for (int i = _activeShells.Count - 1; i >= 0; i--)
            {
                CurvedShellEntry s = _activeShells[i];
                if (s.Go == null)
                {
                    _activeShells.RemoveAt(i);
                    continue;
                }

                if (!s.Detonated)
                {
                    s.Elapsed += dt;
                    float t = Mathf.Clamp01(s.Elapsed / s.Duration);
                    Vector3 pos = EvalQuadraticBezier(s.P0, s.P1, s.P2, t);
                    Vector3 tan = EvalQuadraticBezierTangent(s.P0, s.P1, s.P2, t);
                    s.Go.transform.position = pos;
                    if (tan.sqrMagnitude > 0.0001f)
                    {
                        s.Go.transform.rotation = Quaternion.LookRotation(tan.normalized);
                    }

                    if (t >= 1f)
                    {
                        s.Detonated = true;
                        s.DetachExpire = _simTime + 3.6f; // 留出弯曲烟轨自然消散时间
                        StopEmissionKeepTrail(s.Go);
                        TriggerArtilleryExplosion(s.P2, s.SpawnWarningOnImpact);
                    }
                }
                else if (_simTime >= s.DetachExpire)
                {
                    Destroy(s.Go);
                    _activeShells.RemoveAt(i);
                }
            }
        }

        private static void StopEmissionKeepTrail(GameObject go)
        {
            var renderers = go.GetComponentsInChildren<MeshRenderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                renderers[i].enabled = false;
            }
            var psArr = go.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < psArr.Length; i++)
            {
                var emission = psArr[i].emission;
                emission.enabled = false;
            }
        }

        private void UpdateOilCascade()
        {
            for (int i = _oilCascade.Count - 1; i >= 0; i--)
            {
                OilCascadeStep step = _oilCascade[i];
                if (!step.Triggered && _simTime >= step.TriggerSimTime)
                {
                    step.Triggered = true;
                    DetonateOilNode(step.Position, false);
                    _oilCascade.RemoveAt(i);
                }
            }
        }

        private void DetonateOilNode(Vector3 pos, bool isFuelBlast)
        {
            if (isFuelBlast && PrefabReactionFuelBlast != null)
            {
                SpawnPrefabVfx(PrefabReactionFuelBlast, pos + Vector3.up * 0.1f, Quaternion.identity, 1.15f, 4.4f, false);
            }
            else
            {
                SpawnPrefabVfx(PrefabReactionDeflagrate, pos + Vector3.up * 0.1f, Quaternion.Euler(0f, UnityEngine.Random.Range(0f, 360f), 0f), 1.1f, 4.5f, false);
            }
            SpawnGroundScar(pos, UnityEngine.Random.Range(2.4f, 3.2f));
            TransientExplosionLightPool.SpawnFlash(
                pos + Vector3.up * 1.15f,
                OilFireLightColor,
                20f,
                14f,
                0.55f,
                priority: 2,
                flashScale: CurrentFlashScale);
        }

        private void SpawnWarningRing(Vector3 groundPos, float diameter, float lifetime)
        {
            if (PrefabWarningGround != null)
            {
                ActiveVfxEntry entry = SpawnPrefabVfx(PrefabWarningGround, groundPos + Vector3.up * 0.08f, Quaternion.identity, diameter / 4.0f, lifetime, true);
                if (entry != null)
                {
                    entry.IsWarning = true;
                }
            }
            else
            {
                GameObject quad = CreateGroundQuad("FallbackWarningRing", groundPos + Vector3.up * 0.08f, diameter, 0f, _oilRoot);
                var r = quad.GetComponent<Renderer>();
                if (r != null)
                {
                    r.sharedMaterial = WarningDecalMaterial != null ? WarningDecalMaterial : GetFallbackLineMaterial();
                    if (WarningDecalMaterial == null)
                    {
                        _mpb.Clear();
                        _mpb.SetColor(ColorId, new Color(HazardRed.r, HazardRed.g, HazardRed.b, 0.85f * CurrentFlashScale));
                        r.SetPropertyBlock(_mpb);
                    }
                }
                var entry = new ActiveVfxEntry { Root = quad, BornSimTime = _simTime, Lifetime = lifetime, IsWarning = true };
                CaptureEntryVisuals(entry);
                ApplyFlashScaleToEntry(entry, CurrentFlashScale);
                _activeVfx.Add(entry);
            }
        }

        private void SpawnOilSlickQuad(Vector3 groundPos, float diameter, float yawDeg)
        {
            while (_oilDecals.Count >= 16)
            {
                if (_oilDecals[0] != null) Destroy(_oilDecals[0]);
                _oilDecals.RemoveAt(0);
            }
            GameObject quad = CreateGroundQuad("OilSlickDecal", groundPos + Vector3.up * 0.03f, diameter, yawDeg, _oilRoot);
            var r = quad.GetComponent<Renderer>();
            if (r != null)
            {
                r.sharedMaterial = OilSlickMaterial != null ? OilSlickMaterial : GetFallbackOilMaterial();
                _mpb.Clear();
                if (OilSlickMask != null)
                {
                    _mpb.SetTexture(BaseMapId, OilSlickMask);
                    _mpb.SetTexture(MainTexId, OilSlickMask);
                }
                _mpb.SetFloat(FlashAlphaScaleId, CurrentFlashScale);
                r.SetPropertyBlock(_mpb);
            }
            _oilDecals.Add(quad);
        }

        private void ClearOilDecals()
        {
            for (int i = 0; i < _oilDecals.Count; i++)
            {
                if (_oilDecals[i] != null) Destroy(_oilDecals[i]);
            }
            _oilDecals.Clear();
        }

        private void SpawnGroundScar(Vector3 groundPos, float diameter)
        {
            while (_groundScars.Count >= MaxGroundScars)
            {
                if (_groundScars[0] != null) Destroy(_groundScars[0]);
                _groundScars.RemoveAt(0);
            }
            GameObject quad = CreateGroundQuad("GroundScarDecal", groundPos + Vector3.up * 0.045f, diameter, UnityEngine.Random.Range(0f, 360f), _scarRoot);
            var r = quad.GetComponent<Renderer>();
            if (r != null)
            {
                r.sharedMaterial = GroundScarMaterial != null ? GroundScarMaterial : GetFallbackOilMaterial();
                _mpb.Clear();
                if (GroundScarTexture != null)
                {
                    _mpb.SetTexture(BaseMapId, GroundScarTexture);
                    _mpb.SetTexture(MainTexId, GroundScarTexture);
                }
                _mpb.SetFloat(ScarSeedId, _simTime * 1.37f + groundPos.x * 0.71f - groundPos.z * 0.43f);
                r.SetPropertyBlock(_mpb);
            }
            _groundScars.Add(quad);
        }

        private BeamVisualEntry SpawnFractalArc(
            Vector3 start,
            Vector3 end,
            int segments,
            float startWidth,
            float endWidth,
            float jitterAmp,
            float lifetime,
            int seed,
            BeamVisualEntry parent,
            int parentSegIdx,
            Vector3 branchOffset)
        {
            int count = Mathf.Max(2, segments + 1);
            var go = new GameObject(parent == null ? "FractalMainArc" : "FractalSubArc");
            go.transform.SetParent(_dynamicRoot, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = count;
            lr.startWidth = startWidth;
            lr.endWidth = endWidth;
            lr.numCapVertices = 2;
            lr.numCornerVertices = 1;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = ArcYellowMaterial != null ? ArcYellowMaterial : GetFallbackLineMaterial();

            var entry = new BeamVisualEntry
            {
                Go = go,
                Line = lr,
                BornSimTime = _simTime,
                Lifetime = lifetime,
                BaseCoreColor = ElectricYellow,
                IsElectric = true,
                IsFractalArc = true,
                JitterAmp = jitterAmp,
                JitterInterval = 0.045f,
                Start = start,
                End = end,
                CachedPoints = new Vector3[count],
                ParentArc = parent,
                ParentSegmentIndex = parentSegIdx,
                BranchOffset = branchOffset,
                Seed = seed,
                LastJitterTime = -10f,
            };
            UpdateBeamGeometry(entry);
            ApplyBeamColor(entry);
            _activeBeams.Add(entry);
            return entry;
        }

        private void SpawnArcOrBeam(Vector3 start, Vector3 end, Color coreColor, bool isElectric, float lifetime, int seed)
        {
            var go = new GameObject(isElectric ? "ElectricArcLine" : "CuttingBeamLine");
            go.transform.SetParent(_dynamicRoot, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = isElectric ? 21 : 2;
            lr.startWidth = isElectric ? 0.055f : 0.22f;
            lr.endWidth = isElectric ? 0.032f : 0.16f;
            lr.numCapVertices = isElectric ? 2 : 4;
            lr.numCornerVertices = isElectric ? 1 : 2;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            Material mat = isElectric ? ArcYellowMaterial : BeamCyanMaterial;
            lr.sharedMaterial = mat != null ? mat : GetFallbackLineMaterial();

            var entry = new BeamVisualEntry
            {
                Go = go,
                Line = lr,
                BornSimTime = _simTime,
                Lifetime = lifetime,
                BaseCoreColor = coreColor,
                IsElectric = isElectric,
                IsFractalArc = isElectric,
                JitterAmp = isElectric ? 0.26f : 0f,
                JitterInterval = 0.045f,
                Start = start,
                End = end,
                CachedPoints = new Vector3[lr.positionCount],
                Seed = seed,
                LastJitterTime = -10f,
            };
            UpdateBeamGeometry(entry);
            ApplyBeamColor(entry);
            _activeBeams.Add(entry);
        }

        private void UpdateBeams()
        {
            for (int i = _activeBeams.Count - 1; i >= 0; i--)
            {
                BeamVisualEntry b = _activeBeams[i];
                if (b.Go == null || _simTime - b.BornSimTime >= b.Lifetime)
                {
                    if (b.Go != null) Destroy(b.Go);
                    _activeBeams.RemoveAt(i);
                    continue;
                }
                if (b.IsElectric && _simTime - b.LastJitterTime >= b.JitterInterval)
                {
                    UpdateBeamGeometry(b);
                }
                ApplyBeamColor(b);
            }
        }

        private void UpdateBeamGeometry(BeamVisualEntry b)
        {
            if (b.Line == null) return;
            b.LastJitterTime = _simTime;
            if (!b.IsElectric)
            {
                b.Line.SetPosition(0, b.Start);
                b.Line.SetPosition(1, b.End);
                return;
            }

            Vector3 start = b.Start;
            Vector3 end = b.End;
            if (b.ParentArc != null && b.ParentArc.CachedPoints != null && b.ParentArc.CachedPoints.Length > 0)
            {
                int idx = Mathf.Clamp(b.ParentSegmentIndex, 0, b.ParentArc.CachedPoints.Length - 1);
                start = b.ParentArc.CachedPoints[idx];
                end = start + b.BranchOffset;
            }

            int n = b.Line.positionCount;
            if (b.CachedPoints == null || b.CachedPoints.Length != n)
            {
                b.CachedPoints = new Vector3[n];
            }

            Vector3 diff = end - start;
            float len = diff.magnitude;
            if (len < 0.001f)
            {
                for (int i = 0; i < n; i++)
                {
                    b.CachedPoints[i] = start;
                    b.Line.SetPosition(i, start);
                }
                return;
            }

            Vector3 dir = diff / len;
            Vector3 side = Vector3.Cross(dir, Vector3.up);
            if (side.sqrMagnitude < 0.001f) side = Vector3.Cross(dir, Vector3.right);
            side.Normalize();
            Vector3 up = Vector3.Cross(side, dir).normalized;

            // 中点位移递归分形折线（确定性时间步进 22Hz）
            b.CachedPoints[0] = start;
            b.CachedPoints[n - 1] = end;
            uint state = (uint)(b.Seed * 73856093 ^ Mathf.FloorToInt(_simTime / Mathf.Max(0.02f, b.JitterInterval)) * 19349663);
            if (state == 0u) state = 1337u;
            var rng = new Unity.Mathematics.Random(state);
            FillMidpointFractal(b.CachedPoints, 0, n - 1, b.JitterAmp, side, up, ref rng);

            for (int i = 0; i < n; i++)
            {
                b.Line.SetPosition(i, b.CachedPoints[i]);
            }
        }

        private static void FillMidpointFractal(
            Vector3[] pts,
            int lo,
            int hi,
            float amp,
            Vector3 side,
            Vector3 up,
            ref Unity.Mathematics.Random rng)
        {
            if (hi - lo <= 1) return;
            int mid = (lo + hi) >> 1;
            Vector3 p = (pts[lo] + pts[hi]) * 0.5f;
            float rx = rng.NextFloat(-1f, 1f);
            float ry = rng.NextFloat(-1f, 1f);
            pts[mid] = p + (side * rx + up * ry * 0.72f) * amp;
            FillMidpointFractal(pts, lo, mid, amp * 0.56f, side, up, ref rng);
            FillMidpointFractal(pts, mid, hi, amp * 0.56f, side, up, ref rng);
        }

        private void ApplyBeamColor(BeamVisualEntry b)
        {
            if (b.Line == null) return;
            float age = Mathf.Clamp01((_simTime - b.BornSimTime) / Mathf.Max(0.05f, b.Lifetime));
            float fade = 1f - Mathf.SmoothStep(0.62f, 1f, age);
            float flicker = b.IsElectric ? (0.68f + 0.32f * Mathf.Abs(Mathf.Sin(_simTime * 54f + b.Seed))) : 1f;
            float scale = CurrentFlashScale * fade * flicker;
            // 电弧严格亮黄白 #FFF27A，严禁青蓝！
            Color core = b.IsElectric ? new Color(1.0f, 0.96f, 0.54f, 1f) * 2.5f : new Color(0.28f, 0.90f, 0.98f, 1f) * 1.45f;
            core.a = 1f;
            Color edge = b.IsElectric ? new Color(1.0f, 0.90f, 0.30f, 1f) * 1.15f : new Color(0.18f, 0.72f, 0.88f, 1f);
            edge.a = 1f;

            b.Line.startColor = Color.white;
            b.Line.endColor = Color.white;
            _mpb.Clear();
            _mpb.SetColor(CoreColorId, core);
            _mpb.SetColor(EdgeColorId, edge);
            _mpb.SetColor(BaseColorId, core);
            _mpb.SetFloat(FlashAlphaScaleId, scale);
            b.Line.SetPropertyBlock(_mpb);
        }

        private void UpdateBeamRigs(float dt)
        {
            for (int i = _activeBeamRigs.Count - 1; i >= 0; i--)
            {
                CuttingBeamRigEntry rig = _activeBeamRigs[i];
                if (rig.Root == null || _simTime - rig.BornSimTime >= rig.TotalLifetime)
                {
                    if (rig.Root != null) Destroy(rig.Root);
                    _activeBeamRigs.RemoveAt(i);
                    continue;
                }

                float elapsed = _simTime - rig.BornSimTime;
                bool active = elapsed <= rig.ActiveDuration;
                float activeFade = active ? (1f - Mathf.SmoothStep(rig.ActiveDuration * 0.78f, rig.ActiveDuration, elapsed)) : 0f;

                if (rig.FocusRingInner != null)
                {
                    rig.FocusRingInner.Rotate(0f, 0f, 440f * dt, Space.Self);
                    float pulse = 1f + 0.08f * Mathf.Sin(elapsed * 26f);
                    rig.FocusRingInner.localScale = Vector3.one * (rig.RingBaseScaleInner * pulse * Mathf.Max(0.01f, activeFade));
                }
                if (rig.FocusRingOuter != null)
                {
                    rig.FocusRingOuter.Rotate(0f, 0f, -580f * dt, Space.Self);
                    float pulse = 1f + 0.07f * Mathf.Sin(elapsed * 20f + 1.3f);
                    rig.FocusRingOuter.localScale = Vector3.one * (rig.RingBaseScaleOuter * pulse * Mathf.Max(0.01f, activeFade));
                }
                if (rig.MuzzleFlare != null)
                {
                    float pulse = 0.92f + 0.14f * Mathf.Sin(elapsed * 32f);
                    rig.MuzzleFlare.localScale = Vector3.one * (1.15f * pulse * Mathf.Max(0.01f, activeFade));
                }
                if (rig.HitMoltenSpot != null)
                {
                    float moltenFade = elapsed <= rig.ActiveDuration
                        ? 1f
                        : (1f - Mathf.SmoothStep(rig.ActiveDuration, rig.TotalLifetime, elapsed));
                    float pulse = 0.92f + 0.10f * Mathf.Sin(elapsed * 18f);
                    rig.HitMoltenSpot.localScale = Vector3.one * (0.88f * pulse * Mathf.Max(0.01f, moltenFade));
                }
                if (rig.HitSplashRing != null)
                {
                    float pulse = 0.85f + 0.25f * Mathf.Abs(Mathf.Sin(elapsed * 22f));
                    rig.HitSplashRing.localScale = Vector3.one * (0.56f * pulse * Mathf.Max(0.01f, activeFade));
                }

                BillboardBeamRig(rig);
                ApplyFlashScaleToBeamRig(rig, CurrentFlashScale);
            }
        }

        private void BillboardBeamRigs()
        {
            for (int i = 0; i < _activeBeamRigs.Count; i++)
            {
                BillboardBeamRig(_activeBeamRigs[i]);
            }
        }

        private void BillboardBeamRig(CuttingBeamRigEntry rig)
        {
            if (rig.MuzzleFlare != null && ShowcaseCamera != null)
            {
                rig.MuzzleFlare.rotation = ShowcaseCamera.transform.rotation;
            }
        }

        private void ApplyFlashScaleToBeamRig(CuttingBeamRigEntry rig, float scale)
        {
            float elapsed = _simTime - rig.BornSimTime;
            float activeFade = elapsed <= rig.ActiveDuration
                ? (1f - Mathf.SmoothStep(rig.ActiveDuration * 0.78f, rig.ActiveDuration, elapsed))
                : 0f;
            float moltenFade = elapsed <= rig.ActiveDuration
                ? 1f
                : (1f - Mathf.SmoothStep(rig.ActiveDuration, rig.TotalLifetime, elapsed));

            SetRendererTintAlpha(rig.MuzzleFlareRenderer, new Color(PlayerCyan.r * 2.5f, PlayerCyan.g * 2.5f, PlayerCyan.b * 2.5f, 1f), scale * activeFade);
            SetRendererTintAlpha(rig.FocusRingInnerRenderer, new Color(PlayerCyan.r * 2.6f, PlayerCyan.g * 2.6f, PlayerCyan.b * 2.6f, 1f), scale * activeFade);
            SetRendererTintAlpha(rig.FocusRingOuterRenderer, new Color(PlayerCyan.r * 2.0f, PlayerCyan.g * 2.0f, PlayerCyan.b * 2.0f, 1f), scale * activeFade * 0.85f);
            SetRendererTintAlpha(rig.HitSplashRenderer, new Color(0.75f, 0.96f, 1.0f, 1f) * 1.8f, scale * activeFade * 0.75f);
            Color moltenCol = Color.Lerp(new Color(2.8f, 1.05f, 0.28f, 1f), new Color(1.4f, 0.28f, 0.04f, 1f), 1f - moltenFade);
            SetRendererTintAlpha(rig.HitMoltenRenderer, moltenCol, scale * moltenFade);

            for (int i = 0; i < rig.ParticleSystems.Count; i++)
            {
                PsBackup b = rig.ParticleSystems[i];
                if (b.Ps == null) continue;
                var main = b.Ps.main;
                main.startColor = ScaleGradientAlpha(b.OriginalStartColor, scale);
            }
        }

        private void SetRendererTintAlpha(Renderer r, Color rgb, float alpha)
        {
            if (r == null) return;
            rgb.a = Mathf.Clamp01(alpha);
            _mpb.Clear();
            r.GetPropertyBlock(_mpb);
            _mpb.SetColor(BaseColorId, rgb);
            _mpb.SetColor(ColorId, rgb);
            _mpb.SetFloat(FlashAlphaScaleId, Mathf.Clamp01(alpha));
            r.SetPropertyBlock(_mpb);
        }

        private GameObject CreateQuadChild(string name, Vector3 worldPos, Quaternion worldRot, float scale, Transform parent, Material mat)
        {
            EnsureFallbackAssets();
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = worldPos;
            go.transform.rotation = worldRot;
            go.transform.localScale = Vector3.one * scale;
            go.AddComponent<MeshFilter>().sharedMesh = _quadMesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go;
        }

        private static GameObject CreateMeshChild(string name, Vector3 worldPos, Quaternion worldRot, float scale, Transform parent, Mesh mesh, Material mat)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = worldPos;
            go.transform.rotation = worldRot;
            go.transform.localScale = Vector3.one * scale;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go;
        }

        private void RegisterRigPs(CuttingBeamRigEntry rig, ParticleSystem ps)
        {
            if (ps == null) return;
            rig.ParticleSystems.Add(new PsBackup { Ps = ps, OriginalStartColor = ps.main.startColor });
            if (IsPaused) ps.Pause(true);
        }

        private ParticleSystem CreateRuntimePs(
            string name, Vector3 pos, Quaternion rot, Transform parent, Material mat,
            float duration, int maxParticles, float rateOverTime, int burst,
            float lifeMin, float lifeMax, float speedMin, float speedMax, float sizeMin, float sizeMax,
            float gravityMod, float coneAngle, float radius, bool stretched, float lengthScale, Color startColor)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = pos;
            go.transform.rotation = rot;
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration = Mathf.Max(0.1f, duration);
            main.loop = false;
            main.playOnAwake = true;
            main.maxParticles = maxParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(lifeMin, lifeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(speedMin, speedMax);
            main.startSize = new ParticleSystem.MinMaxCurve(sizeMin, sizeMax);
            main.startColor = startColor;
            main.gravityModifier = gravityMod;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            var em = ps.emission;
            em.rateOverTime = rateOverTime;
            if (burst > 0) em.SetBursts(new[] { new ParticleSystem.Burst(0f, burst) });
            var sh = ps.shape;
            sh.shapeType = ParticleSystemShapeType.Cone;
            sh.angle = coneAngle;
            sh.radius = radius;
            var col = ps.colorOverLifetime;
            col.enabled = true;
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(0.85f, 0.5f), new GradientAlphaKey(0f, 1f) });
            col.color = g;
            var psr = go.GetComponent<ParticleSystemRenderer>();
            psr.sharedMaterial = mat != null ? mat : GetFallbackLineMaterial();
            psr.shadowCastingMode = ShadowCastingMode.Off;
            psr.receiveShadows = false;
            if (stretched)
            {
                psr.renderMode = ParticleSystemRenderMode.Stretch;
                psr.lengthScale = lengthScale;
                psr.velocityScale = 0.08f;
            }
            return ps;
        }

        private ParticleSystem CreateRuntimeSixWayPs(
            string name, Vector3 pos, Transform parent, Material mat,
            float duration, int maxParticles, float rateOverTime,
            float lifeMin, float lifeMax, float speedMin, float speedMax, float sizeMin, float sizeMax,
            float gravityMod, Color startColor)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = pos;
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration = Mathf.Max(0.2f, duration);
            main.loop = false;
            main.playOnAwake = true;
            main.maxParticles = maxParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(lifeMin, lifeMax);
            main.startSpeed = new ParticleSystem.MinMaxCurve(speedMin, speedMax);
            main.startSize = new ParticleSystem.MinMaxCurve(sizeMin, sizeMax);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.startColor = startColor;
            main.gravityModifier = gravityMod;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            var em = ps.emission;
            em.rateOverTime = rateOverTime;
            var sh = ps.shape;
            sh.shapeType = ParticleSystemShapeType.Cone;
            sh.angle = 25f;
            sh.radius = 0.14f;
            sh.rotation = new Vector3(-90f, 0f, 0f);
            var tsa = ps.textureSheetAnimation;
            tsa.enabled = true;
            tsa.mode = ParticleSystemAnimationMode.Grid;
            tsa.numTilesX = 8;
            tsa.numTilesY = 8;
            tsa.animation = ParticleSystemAnimationType.WholeSheet;
            tsa.frameOverTime = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0f, 1f, 0.999f));
            var sz = ps.sizeOverLifetime;
            sz.enabled = true;
            sz.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.45f, 1f, 1.45f));
            var col = ps.colorOverLifetime;
            col.enabled = true;
            var g = new Gradient();
            g.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.18f), new GradientAlphaKey(0.85f, 0.55f), new GradientAlphaKey(0f, 1f) });
            col.color = g;
            var psr = go.GetComponent<ParticleSystemRenderer>();
            psr.sharedMaterial = mat;
            psr.renderMode = ParticleSystemRenderMode.Billboard;
            psr.shadowCastingMode = ShadowCastingMode.Off;
            psr.receiveShadows = false;
            psr.SetActiveVertexStreams(new List<ParticleSystemVertexStream>
            {
                ParticleSystemVertexStream.Position,
                ParticleSystemVertexStream.Normal,
                ParticleSystemVertexStream.Color,
                ParticleSystemVertexStream.UV,
                ParticleSystemVertexStream.UV2,
                ParticleSystemVertexStream.AnimBlend,
                ParticleSystemVertexStream.AgePercent,
            });
            return ps;
        }

        private void SpawnBurstSparks(
            Vector3 pos, Vector3 normal, Material mat, int burstCount,
            float sizeMin, float sizeMax, float speedMin, float speedMax,
            float lifetime, float gravityMod, float coneAngle)
        {
            var go = new GameObject("RuntimeBurstSparks");
            go.transform.SetParent(_dynamicRoot, false);
            ParticleSystem ps = CreateRuntimePs("Sparks", pos, Quaternion.LookRotation(normal), go.transform,
                mat, lifetime, burstCount + 4, 0f, burstCount,
                lifetime * 0.4f, lifetime, speedMin, speedMax, sizeMin, sizeMax,
                gravityMod, coneAngle, 0.18f, true, 3.6f, new Color(1.0f, 0.98f, 0.78f, 1f));
            var entry = new ActiveVfxEntry { Root = go, BornSimTime = _simTime, Lifetime = lifetime + 0.25f };
            entry.ParticleSystems.Add(new PsBackup { Ps = ps, OriginalStartColor = ps.main.startColor });
            ApplyFlashScaleToEntry(entry, CurrentFlashScale);
            _activeVfx.Add(entry);
        }

        private Mesh GetOrCreateFocusRingMesh()
        {
            if (_focusRingMesh != null) return _focusRingMesh;
            // 细分段电磁聚焦刻度环（单位直径 1.0m，XY 平面，朝 +Z 对齐光束轴）
            const int totalSegs = 24;
            var verts = new List<Vector3>(totalSegs * 4);
            var uvs = new List<Vector2>(totalSegs * 4);
            var tris = new List<int>(totalSegs * 6);
            const float rOut = 0.50f;
            const float rIn = 0.415f;
            for (int i = 0; i < totalSegs; i++)
            {
                // 每 6 段留 1 段缺口形成硬科幻电磁刻度感
                if ((i % 6) == 5) continue;
                float a0 = (i / (float)totalSegs) * Mathf.PI * 2f;
                float a1 = ((i + 0.88f) / totalSegs) * Mathf.PI * 2f;
                float c0 = Mathf.Cos(a0), s0 = Mathf.Sin(a0);
                float c1 = Mathf.Cos(a1), s1 = Mathf.Sin(a1);
                int idx = verts.Count;
                verts.Add(new Vector3(c0 * rIn, s0 * rIn, 0f));
                verts.Add(new Vector3(c0 * rOut, s0 * rOut, 0f));
                verts.Add(new Vector3(c1 * rOut, s1 * rOut, 0f));
                verts.Add(new Vector3(c1 * rIn, s1 * rIn, 0f));
                uvs.Add(new Vector2(0.5f + c0 * 0.42f, 0.5f + s0 * 0.42f));
                uvs.Add(new Vector2(0.5f + c0 * 0.50f, 0.5f + s0 * 0.50f));
                uvs.Add(new Vector2(0.5f + c1 * 0.50f, 0.5f + s1 * 0.50f));
                uvs.Add(new Vector2(0.5f + c1 * 0.42f, 0.5f + s1 * 0.42f));
                tris.Add(idx + 0); tris.Add(idx + 1); tris.Add(idx + 2);
                tris.Add(idx + 0); tris.Add(idx + 2); tris.Add(idx + 3);
            }
            _focusRingMesh = new Mesh { name = "ProceduralFocusRing", hideFlags = HideFlags.DontSave };
            _focusRingMesh.SetVertices(verts);
            _focusRingMesh.SetUVs(0, uvs);
            _focusRingMesh.SetTriangles(tris, 0);
            _focusRingMesh.RecalculateNormals();
            return _focusRingMesh;
        }

        private ActiveVfxEntry SpawnPrefabVfx(GameObject prefab, Vector3 pos, Quaternion rot, float scale, float lifetime, bool isWarning)
        {
            if (prefab == null)
            {
                return null;
            }
            GameObject go = Instantiate(prefab, pos, rot, _dynamicRoot);
            go.transform.localScale = Vector3.one * scale;
            var entry = new ActiveVfxEntry
            {
                Root = go,
                BornSimTime = _simTime,
                Lifetime = lifetime,
                IsWarning = isWarning,
            };
            CaptureEntryVisuals(entry);
            ApplyFlashScaleToEntry(entry, CurrentFlashScale);
            if (IsPaused)
            {
                for (int i = 0; i < entry.ParticleSystems.Count; i++)
                {
                    entry.ParticleSystems[i].Ps.Pause(true);
                }
            }
            _activeVfx.Add(entry);
            return entry;
        }

        private void CaptureEntryVisuals(ActiveVfxEntry entry)
        {
            var psArr = entry.Root.GetComponentsInChildren<ParticleSystem>(true);
            for (int i = 0; i < psArr.Length; i++)
            {
                entry.ParticleSystems.Add(new PsBackup
                {
                    Ps = psArr[i],
                    OriginalStartColor = psArr[i].main.startColor,
                });
            }

            var renderers = entry.Root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                // 跳过 ParticleSystemRenderer：其降闪已由 startColor.a 缩放，避免双重相乘压暗至 0.20x。
                if (r is ParticleSystemRenderer) continue;
                Material m = r.sharedMaterial;
                if (m == null) continue;
                var rb = new RendererBackup
                {
                    Renderer = r,
                    HasBaseColor = m.HasProperty(BaseColorId),
                    HasColor = m.HasProperty(ColorId),
                    HasFlashAlphaScale = m.HasProperty(FlashAlphaScaleId),
                    OriginalFlashScale = m.HasProperty(FlashAlphaScaleId) ? m.GetFloat(FlashAlphaScaleId) : 1f,
                    OriginalColor = m.HasProperty(BaseColorId) ? m.GetColor(BaseColorId) : (m.HasProperty(ColorId) ? m.GetColor(ColorId) : Color.white),
                };
                entry.Renderers.Add(rb);
            }
        }

        private void ApplyFlashScaleToEntry(ActiveVfxEntry entry, float scale)
        {
            for (int i = 0; i < entry.ParticleSystems.Count; i++)
            {
                PsBackup b = entry.ParticleSystems[i];
                if (b.Ps == null) continue;
                var main = b.Ps.main;
                main.startColor = ScaleGradientAlpha(b.OriginalStartColor, scale);
            }
            for (int i = 0; i < entry.Renderers.Count; i++)
            {
                RendererBackup rb = entry.Renderers[i];
                if (rb.Renderer == null) continue;
                _mpb.Clear();
                rb.Renderer.GetPropertyBlock(_mpb);
                if (rb.HasFlashAlphaScale)
                {
                    _mpb.SetFloat(FlashAlphaScaleId, rb.OriginalFlashScale * scale);
                }
                else if (rb.HasBaseColor)
                {
                    Color c = rb.OriginalColor;
                    c.a *= scale;
                    _mpb.SetColor(BaseColorId, c);
                }
                else if (rb.HasColor)
                {
                    Color c = rb.OriginalColor;
                    c.a *= scale;
                    _mpb.SetColor(ColorId, c);
                }
                rb.Renderer.SetPropertyBlock(_mpb);
            }
        }

        private void ApplyFlashScaleToStandaloneObject(GameObject go, float scale)
        {
            if (go == null) return;
            var renderers = go.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                Material m = r.sharedMaterial;
                if (m == null) continue;
                if (m.HasProperty(FlashAlphaScaleId))
                {
                    _mpb.Clear();
                    r.GetPropertyBlock(_mpb);
                    _mpb.SetFloat(FlashAlphaScaleId, scale);
                    r.SetPropertyBlock(_mpb);
                }
            }
        }

        private static ParticleSystem.MinMaxGradient ScaleGradientAlpha(ParticleSystem.MinMaxGradient src, float scale)
        {
            switch (src.mode)
            {
                case ParticleSystemGradientMode.Color:
                    Color c = src.color;
                    c.a *= scale;
                    return new ParticleSystem.MinMaxGradient(c);
                case ParticleSystemGradientMode.TwoColors:
                    Color cMin = src.colorMin;
                    Color cMax = src.colorMax;
                    cMin.a *= scale;
                    cMax.a *= scale;
                    return new ParticleSystem.MinMaxGradient(cMin, cMax);
                case ParticleSystemGradientMode.Gradient:
                    return new ParticleSystem.MinMaxGradient(CloneGradientScaled(src.gradient, scale));
                case ParticleSystemGradientMode.TwoGradients:
                    return new ParticleSystem.MinMaxGradient(
                        CloneGradientScaled(src.gradientMin, scale),
                        CloneGradientScaled(src.gradientMax, scale));
                default:
                    return src;
            }
        }

        private static Gradient CloneGradientScaled(Gradient src, float scale)
        {
            var g = new Gradient();
            if (src == null) return g;
            var alphaKeys = src.alphaKeys;
            for (int i = 0; i < alphaKeys.Length; i++)
            {
                alphaKeys[i].alpha *= scale;
            }
            g.SetKeys(src.colorKeys, alphaKeys);
            return g;
        }

        private void UpdateActiveVfx()
        {
            for (int i = _activeVfx.Count - 1; i >= 0; i--)
            {
                ActiveVfxEntry entry = _activeVfx[i];
                if (entry.Root == null || _simTime - entry.BornSimTime >= entry.Lifetime)
                {
                    if (entry.Root != null) Destroy(entry.Root);
                    _activeVfx.RemoveAt(i);
                    continue;
                }

                if (entry.IsWarning)
                {
                    float progress = Mathf.Clamp01((_simTime - entry.BornSimTime) / Mathf.Max(0.1f, entry.Lifetime));
                    for (int j = 0; j < entry.Renderers.Count; j++)
                    {
                        Renderer r = entry.Renderers[j].Renderer;
                        if (r == null || r.sharedMaterial == null || !r.sharedMaterial.HasProperty(ProgressId))
                        {
                            continue;
                        }
                        _mpb.Clear();
                        r.GetPropertyBlock(_mpb);
                        _mpb.SetFloat(ProgressId, progress);
                        r.SetPropertyBlock(_mpb);
                    }
                }
            }
        }

        // ============================================================
        // 1500 发连射曳光弹实例化渲染（1023 + 477 分 2 批，零 GC）
        // ============================================================

        private void InitTracerBuffers()
        {
            if (_tracers != null) return;
            _tracers = new TracerState[StressTracerCount];
            _tracerBatch0Matrices = new Matrix4x4[MaxBatchSize];
            _tracerBatch1Matrices = new Matrix4x4[StressTracerCount - MaxBatchSize];
            _tracerBatch0Colors = new Vector4[MaxBatchSize];
            _tracerBatch1Colors = new Vector4[StressTracerCount - MaxBatchSize];
            _tracerMpb0 = new MaterialPropertyBlock();
            _tracerMpb1 = new MaterialPropertyBlock();
            for (int i = 0; i < StressTracerCount; i++)
            {
                _tracers[i] = new TracerState();
            }
        }

        private void SeedAll1500Tracers()
        {
            var rng = new Unity.Mathematics.Random(20261229u);
            for (int i = 0; i < StressTracerCount; i++)
            {
                // 前 1023 发为玩家青蓝齐射（批 0），后 477 发为铸造熔炉橙回射（批 1）
                bool isPlayer = i < MaxBatchSize;
                float zSpread = rng.NextFloat(-9.5f, 9.5f);
                float yStart = rng.NextFloat(0.6f, 2.2f);
                float yEnd = rng.NextFloat(0.3f, 2.4f);

                Vector3 start = isPlayer
                    ? new Vector3(rng.NextFloat(-12.5f, -6.5f), yStart, zSpread)
                    : new Vector3(rng.NextFloat(6.2f, 12.0f), yStart, zSpread);
                Vector3 end = isPlayer
                    ? new Vector3(rng.NextFloat(4.5f, 13.0f), yEnd, zSpread + rng.NextFloat(-2.4f, 2.4f))
                    : new Vector3(rng.NextFloat(-12.5f, -4.5f), yEnd, zSpread + rng.NextFloat(-2.2f, 2.2f));

                TracerState tr = _tracers[i];
                tr.Start = start;
                tr.End = end;
                tr.Direction = (end - start).normalized;
                tr.Progress = rng.NextFloat(0f, 1f);
                tr.Speed = rng.NextFloat(0.85f, 1.85f);
                tr.Length = isPlayer ? rng.NextFloat(0.60f, 1.05f) : rng.NextFloat(0.55f, 0.98f);
                tr.Width = isPlayer ? rng.NextFloat(0.15f, 0.23f) : rng.NextFloat(0.16f, 0.24f);
                tr.IsPlayer = isPlayer;
            }
            UpdateTracerMatrices();
        }

        private void UpdateTracers(float dt)
        {
            if (!_tracerStressActive) return;
            for (int i = 0; i < StressTracerCount; i++)
            {
                TracerState tr = _tracers[i];
                tr.Progress += tr.Speed * dt;
                if (tr.Progress >= 1f)
                {
                    tr.Progress -= 1f;
                }
            }
            UpdateTracerMatrices();
        }

        private void UpdateTracerMatrices()
        {
            for (int i = 0; i < StressTracerCount; i++)
            {
                TracerState tr = _tracers[i];
                Vector3 pos = Vector3.Lerp(tr.Start, tr.End, tr.Progress);
                Quaternion rot = Quaternion.LookRotation(tr.Direction);
                Vector3 scale = new Vector3(tr.Width, tr.Width, tr.Length);
                Matrix4x4 m = Matrix4x4.TRS(pos, rot, scale);
                if (i < MaxBatchSize)
                {
                    _tracerBatch0Matrices[i] = m;
                }
                else
                {
                    _tracerBatch1Matrices[i - MaxBatchSize] = m;
                }
            }
        }

        private void RefreshTracerBatchColors()
        {
            float s = CurrentFlashScale;
            // UrpProjectileTracer 内部已乘 _CoreIntensity 与 _FlashAlphaScale，这里传原始阵营色避免重复乘亮/双重降闪。
            Vector4 cyan = new Vector4(PlayerCyan.r, PlayerCyan.g, PlayerCyan.b, 1f);
            Vector4 orange = new Vector4(FoundryOrange.r, FoundryOrange.g, FoundryOrange.b, 1f);

            for (int i = 0; i < _tracerBatch0Colors.Length; i++)
            {
                _tracerBatch0Colors[i] = cyan;
            }
            for (int i = 0; i < _tracerBatch1Colors.Length; i++)
            {
                _tracerBatch1Colors[i] = orange;
            }

            _tracerMpb0.Clear();
            _tracerMpb0.SetVectorArray(BaseColorId, _tracerBatch0Colors);
            _tracerMpb0.SetFloat(FlashAlphaScaleId, s);

            _tracerMpb1.Clear();
            _tracerMpb1.SetVectorArray(BaseColorId, _tracerBatch1Colors);
            _tracerMpb1.SetFloat(FlashAlphaScaleId, s);
        }

        private void RenderTracersIfActive()
        {
            if (!_tracerStressActive) return;

            Mesh mesh = TracerMesh != null ? TracerMesh : _fallbackTracerMesh;
            Material mat0 = TracerCyanMaterial != null ? TracerCyanMaterial : _fallbackTracerMaterial;
            Material mat1 = TracerFoundryMaterial != null ? TracerFoundryMaterial : mat0;
            if (mesh == null || mat0 == null) return;

            var rp0 = new RenderParams(mat0)
            {
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                matProps = _tracerMpb0,
                worldBounds = new Bounds(Vector3.zero, new Vector3(45f, 15f, 45f)),
            };
            var rp1 = new RenderParams(mat1)
            {
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                matProps = _tracerMpb1,
                worldBounds = new Bounds(Vector3.zero, new Vector3(45f, 15f, 45f)),
            };

            Graphics.RenderMeshInstanced(rp0, mesh, 0, _tracerBatch0Matrices, MaxBatchSize);
            Graphics.RenderMeshInstanced(rp1, mesh, 0, _tracerBatch1Matrices, StressTracerCount - MaxBatchSize);
        }

        // ============================================================
        // 自由相机（右键环绕 / 滚轮缩放 / 中键平移）
        // ============================================================

        private void UpdateFreeCamera(float dt)
        {
            bool overUi = UiVisible && (PanelCollapsed ? _collapsedBtnRect.Contains(MouseGuiPos()) : _panelRect.Contains(MouseGuiPos()));

            if (Input.GetMouseButtonDown(1) && !overUi)
            {
                _draggingOrbit = true;
                _lastMousePos = Input.mousePosition;
            }
            if (Input.GetMouseButtonUp(1)) _draggingOrbit = false;

            if (Input.GetMouseButtonDown(2) && !overUi)
            {
                _draggingPan = true;
                _lastMousePos = Input.mousePosition;
            }
            if (Input.GetMouseButtonUp(2)) _draggingPan = false;

            Vector3 delta = Input.mousePosition - _lastMousePos;
            _lastMousePos = Input.mousePosition;

            if (_draggingOrbit)
            {
                _camYaw += delta.x * 0.35f;
                _camPitch = Mathf.Clamp(_camPitch - delta.y * 0.28f, 12f, 88f);
            }
            if (_draggingPan && ShowcaseCamera != null)
            {
                float panScale = _camDistance * 0.0016f;
                Vector3 right = ShowcaseCamera.transform.right;
                Vector3 fwdFlat = Vector3.ProjectOnPlane(ShowcaseCamera.transform.forward, Vector3.up).normalized;
                _camPivot -= (right * delta.x + fwdFlat * delta.y) * panScale;
            }
            if (!overUi)
            {
                float scroll = Input.mouseScrollDelta.y;
                if (Mathf.Abs(scroll) > 0.001f)
                {
                    _camDistance = Mathf.Clamp(_camDistance * (1f - scroll * 0.1f), 4.5f, 48f);
                }
            }
        }

        private static Vector2 MouseGuiPos()
        {
            return new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
        }

        private void ApplyCameraTransform()
        {
            if (ShowcaseCamera == null) return;
            Quaternion rot = Quaternion.Euler(_camPitch, _camYaw, 0f);
            Vector3 offset = rot * (Vector3.back * _camDistance);
            ShowcaseCamera.transform.position = _camPivot + offset;
            ShowcaseCamera.transform.rotation = rot;
        }

        // ============================================================
        // 辅助方法：阵位挂点、几何生成、曲线
        // ============================================================

        private Vector3 GetPlayerMuzzle(int index)
        {
            if (PlayerMuzzlePoints != null && PlayerMuzzlePoints.Length > 0)
            {
                Transform t = PlayerMuzzlePoints[Mathf.Abs(index) % PlayerMuzzlePoints.Length];
                if (t != null) return t.position;
            }
            return new Vector3(-6.8f, 1.0f, (index % 2 == 0) ? -2.2f : 2.1f);
        }

        private Vector3 GetEnemyHit(int index)
        {
            if (EnemyHitPoints != null && EnemyHitPoints.Length > 0)
            {
                Transform t = EnemyHitPoints[Mathf.Abs(index) % EnemyHitPoints.Length];
                if (t != null) return t.position;
            }
            return new Vector3(6.2f, 0.85f, (index % 2 == 0) ? -2.4f : 2.0f);
        }

        private static Vector3 EvalQuadraticBezier(Vector3 p0, Vector3 p1, Vector3 p2, float t)
        {
            float u = 1f - t;
            return u * u * p0 + 2f * u * t * p1 + t * t * p2;
        }

        private static Vector3 EvalQuadraticBezierTangent(Vector3 p0, Vector3 p1, Vector3 p2, float t)
        {
            return 2f * (1f - t) * (p1 - p0) + 2f * t * (p2 - p1);
        }

        private void EnsureDynamicRoots()
        {
            if (_dynamicRoot == null)
            {
                var go = new GameObject("[ShowcaseDynamicFx]");
                go.transform.SetParent(transform, false);
                _dynamicRoot = go.transform;
            }
            if (_scarRoot == null)
            {
                var go = new GameObject("[ShowcaseGroundScars]");
                go.transform.SetParent(_dynamicRoot, false);
                _scarRoot = go.transform;
            }
            if (_oilRoot == null)
            {
                var go = new GameObject("[ShowcaseOilAndWarnings]");
                go.transform.SetParent(_dynamicRoot, false);
                _oilRoot = go.transform;
            }
        }

        private GameObject CreateGroundQuad(string name, Vector3 pos, float diameter, float yawDeg, Transform parent)
        {
            EnsureFallbackAssets();
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = pos;
            go.transform.rotation = Quaternion.Euler(90f, yawDeg, 0f);
            go.transform.localScale = new Vector3(diameter, diameter, 1f);
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = _quadMesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = true;
            return go;
        }

        private void EnsureFallbackAssets()
        {
            if (_quadMesh == null)
            {
                _quadMesh = new Mesh { name = "ShowcaseQuad", hideFlags = HideFlags.DontSave };
                _quadMesh.vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3( 0.5f, -0.5f, 0f),
                    new Vector3( 0.5f,  0.5f, 0f),
                    new Vector3(-0.5f,  0.5f, 0f),
                };
                _quadMesh.uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f),
                };
                _quadMesh.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
                _quadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            }

            if (_fallbackTracerMesh == null)
            {
                // +Z 朝前，轴向 UV.x: 0(尾) -> 1(头)，与 UrpProjectileTracer 及 fx-baker 低模契约完全一致
                _fallbackTracerMesh = new Mesh { name = "FallbackTracerBolt", hideFlags = HideFlags.DontSave };
                _fallbackTracerMesh.vertices = new[]
                {
                    new Vector3( 0f,    0f,     0.5f),
                    new Vector3(-0.5f,  0f,     0.05f),
                    new Vector3( 0f,    0.5f,   0.05f),
                    new Vector3( 0.5f,  0f,     0.05f),
                    new Vector3( 0f,   -0.5f,   0.05f),
                    new Vector3( 0f,    0f,    -0.5f),
                };
                _fallbackTracerMesh.uv = new[]
                {
                    new Vector2(1f,   0.5f),
                    new Vector2(0.55f, 0f),
                    new Vector2(0.55f, 0.5f),
                    new Vector2(0.55f, 1f),
                    new Vector2(0.55f, 0.5f),
                    new Vector2(0f,   0.5f),
                };
                _fallbackTracerMesh.triangles = new[]
                {
                    0, 1, 2,  0, 2, 3,  0, 3, 4,  0, 4, 1,
                    5, 2, 1,  5, 3, 2,  5, 4, 3,  5, 1, 4,
                };
                _fallbackTracerMesh.RecalculateNormals();
            }

            if (_fallbackTracerMaterial == null)
            {
                Shader s = PresentationMaterials.FindProjectileTracerShader();
                _fallbackTracerMaterial = new Material(s)
                {
                    name = "FallbackTracerMat",
                    enableInstancing = true,
                    hideFlags = HideFlags.DontSave,
                };
            }
        }

        private Material GetFallbackLineMaterial()
        {
            if (_fallbackLineMaterial == null)
            {
                Shader s = PresentationMaterials.FindIndustrialArcBeamShader();
                _fallbackLineMaterial = new Material(s)
                {
                    name = "FallbackLineMat",
                    hideFlags = HideFlags.DontSave,
                };
            }
            return _fallbackLineMaterial;
        }

        private Material GetFallbackOilMaterial()
        {
            if (_fallbackLineMaterial == null)
            {
                GetFallbackLineMaterial();
            }
            return _fallbackLineMaterial;
        }

        private void UpdateFps(float unscaledDt)
        {
            _fpsSmoothAccum += unscaledDt;
            _fpsSmoothFrames++;
            if (Time.realtimeSinceStartup - _lastFpsSampleTime >= 0.25f && _fpsSmoothAccum > 0f)
            {
                CurrentFps = _fpsSmoothFrames / _fpsSmoothAccum;
                _fpsSmoothAccum = 0f;
                _fpsSmoothFrames = 0;
                _lastFpsSampleTime = Time.realtimeSinceStartup;
            }
        }

        // ============================================================
        // 通俗大白话中文控制面板（微软雅黑动态字体，零黑话、零方块）
        // ============================================================

        private void InitCjkFont()
        {
            if (_cjkFont != null) return;
            _cjkFont = Font.CreateDynamicFontFromOSFont("Microsoft YaHei", 15);
            if (_cjkFont == null)
            {
                _cjkFont = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei UI", "SimHei", "DengXian", "Arial" }, 15);
            }
        }

        private void EnsureGuiStyles()
        {
            if (_panelStyle != null) return;
            InitCjkFont();

            var bgTex = MakeSolidTex(new Color(0.08f, 0.10f, 0.13f, 0.88f));
            var btnTex = MakeSolidTex(new Color(0.17f, 0.21f, 0.26f, 0.94f));
            var btnHoverTex = MakeSolidTex(new Color(0.24f, 0.30f, 0.37f, 0.98f));
            var btnActiveTex = MakeSolidTex(new Color(0.12f, 0.48f, 0.56f, 0.98f));

            _panelStyle = new GUIStyle(GUI.skin.box)
            {
                font = _cjkFont,
                normal = { background = bgTex, textColor = Color.white },
                padding = new RectOffset(10, 10, 10, 10),
            };
            _titleStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 17,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.92f, 0.96f, 0.99f) },
            };
            _sectionStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                normal = { textColor = new Color(0.58f, 0.84f, 0.92f) },
            };
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 13,
                normal = { textColor = new Color(0.88f, 0.91f, 0.94f) },
            };
            _statStyle = new GUIStyle(GUI.skin.label)
            {
                font = _cjkFont,
                fontSize = 12,
                wordWrap = true,
                normal = { textColor = new Color(0.98f, 0.87f, 0.58f) },
            };
            _buttonStyle = new GUIStyle(GUI.skin.button)
            {
                font = _cjkFont,
                fontSize = 13,
                normal = { background = btnTex, textColor = new Color(0.93f, 0.95f, 0.97f) },
                hover = { background = btnHoverTex, textColor = Color.white },
                active = { background = btnActiveTex, textColor = Color.white },
                alignment = TextAnchor.MiddleCenter,
                fixedHeight = 27f,
            };
            _buttonActiveStyle = new GUIStyle(_buttonStyle)
            {
                normal = { background = btnActiveTex, textColor = Color.white },
                hover = { background = btnActiveTex, textColor = Color.white },
            };
            _smallButtonStyle = new GUIStyle(_buttonStyle)
            {
                fontSize = 12,
                fixedHeight = 24f,
            };
            _toggleStyle = new GUIStyle(GUI.skin.toggle)
            {
                font = _cjkFont,
                fontSize = 13,
                normal = { textColor = new Color(0.92f, 0.95f, 0.98f) },
                onNormal = { textColor = new Color(0.45f, 0.92f, 0.96f) },
            };
        }

        private static Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
            t.SetPixels(new[] { c, c, c, c });
            t.Apply();
            return t;
        }

        private void OnGUI()
        {
            if (!UiVisible) return;
            EnsureGuiStyles();

            if (PanelCollapsed)
            {
                if (GUI.Button(_collapsedBtnRect, "展开验收控制面板", _buttonStyle))
                {
                    PanelCollapsed = false;
                }
                return;
            }

            _panelRect.height = Mathf.Min(Mathf.Max(420f, Screen.height - 28f), 748f);
            GUI.Box(_panelRect, GUIContent.none, _panelStyle);
            GUILayout.BeginArea(new Rect(_panelRect.x + 10f, _panelRect.y + 8f, _panelRect.width - 20f, _panelRect.height - 16f));

            GUILayout.BeginHorizontal();
            GUILayout.Label("战火烟雾与特效验收场", _titleStyle);
            if (GUILayout.Button("收起", _smallButtonStyle, GUILayout.Width(48f)))
            {
                PanelCollapsed = true;
            }
            GUILayout.EndHorizontal();

            GUILayout.Label(
                $"实时帧率：{CurrentFps:F0}  |  在场特效：{_activeVfx.Count}  |  火光：{ActiveExplosionLightCount}/{TransientExplosionLightPool.MaxLights}\n" +
                $"同屏曳光弹：{ActiveTracerCount} 发（分 {TracerBatchCount} 批绘制） |  地面焦坑：{_groundScars.Count}",
                _statStyle);

            _panelScroll = GUILayout.BeginScrollView(_panelScroll, false, false);

            GUILayout.Space(4f);
            GUILayout.Label("场景演示与单独测试", _sectionStyle);
            if (ModeButton("一键综合混战演示（自动循环）", ShowcaseMode.CombinedCombat))
            {
                SetMode(ShowcaseMode.CombinedCombat);
            }
            if (ModeButton("1500 发连射曳光弹压测", ShowcaseMode.TracerStress1500))
            {
                SetMode(ShowcaseMode.TracerStress1500);
            }
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("重炮单发与浓烟", CurrentMode == ShowcaseMode.ArtillerySixWay ? _buttonActiveStyle : _buttonStyle))
            {
                CurrentMode = ShowcaseMode.ArtillerySixWay;
                _nextModeCycleTime = _simTime + 4.4f;
                LaunchCurvedArtillery(GetPlayerMuzzle(0), new Vector3(1.5f, 0f, -0.4f), false);
            }
            if (GUILayout.Button("重炮 10 连爆", _buttonStyle))
            {
                CurrentMode = ShowcaseMode.ArtillerySixWay;
                _nextModeCycleTime = _simTime + 5.2f;
                TriggerArtilleryBarrage10();
            }
            GUILayout.EndHorizontal();
            if (ModeButton("浓烟正下方红预警圈防遮挡", ShowcaseMode.WarningUnderSmoke))
            {
                SetMode(ShowcaseMode.WarningUnderSmoke);
            }
            if (ModeButton("油污带连锁燃爆火墙", ShowcaseMode.OilDeflagration))
            {
                SetMode(ShowcaseMode.OilDeflagration);
            }
            if (ModeButton("高压亮黄白电击短路", ShowcaseMode.ShortCircuit))
            {
                SetMode(ShowcaseMode.ShortCircuit);
            }
            if (ModeButton("激光发射口与烧熔特写", ShowcaseMode.CuttingBeamCloseup))
            {
                SetMode(ShowcaseMode.CuttingBeamCloseup);
            }
            if (ModeButton("连射枪口与跳弹特写", ShowcaseMode.MuzzleHitCloseup))
            {
                SetMode(ShowcaseMode.MuzzleHitCloseup);
            }
            if (GUILayout.Button("发射玩家青蓝切割光束", _buttonStyle))
            {
                TriggerCuttingBeam();
            }

            GUILayout.Space(6f);
            GUILayout.Label("视角一键切换（右键环绕 / 滚轮缩放 / 中键平移）", _sectionStyle);
            for (int i = 0; i < CameraPresets.Length; i++)
            {
                if (GUILayout.Button(CameraPresets[i].Label, ActiveCameraPreset == i ? _buttonActiveStyle : _smallButtonStyle))
                {
                    SetCameraPreset(i);
                }
            }

            GUILayout.Space(6f);
            GUILayout.Label("太阳光实时旋转（观察烟雾亮面与冷暗背光面）", _sectionStyle);
            GUILayout.Label($"太阳方向：{SunYaw:F0}°", _labelStyle);
            float newYaw = GUILayout.HorizontalSlider(SunYaw, 0f, 360f);
            GUILayout.Label($"太阳仰角：{SunPitch:F0}°", _labelStyle);
            float newPitch = GUILayout.HorizontalSlider(SunPitch, 15f, 70f);
            if (Mathf.Abs(newYaw - SunYaw) > 0.05f || Mathf.Abs(newPitch - SunPitch) > 0.05f)
            {
                SetSunAngles(newPitch, newYaw);
            }

            GUILayout.Space(6f);
            GUILayout.Label("护眼与画面定格", _sectionStyle);
            bool newFlash = GUILayout.Toggle(FlashReduced, " 降闪无障碍模式（透明度与火光压至 45%）", _toggleStyle);
            if (newFlash != FlashReduced)
            {
                SetFlashReduced(newFlash);
            }

            GUILayout.Space(4f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button(IsPaused ? "继续播放画面" : "暂停定格画面", IsPaused ? _buttonActiveStyle : _buttonStyle))
            {
                SetPaused(!IsPaused);
            }
            if (GUILayout.Button("清空重置场地", _buttonStyle))
            {
                ClearAll();
            }
            GUILayout.EndHorizontal();

            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }

        private bool ModeButton(string label, ShowcaseMode mode)
        {
            return GUILayout.Button(label, CurrentMode == mode ? _buttonActiveStyle : _buttonStyle);
        }
    }
}
#endif
