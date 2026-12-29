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
        ShortCircuit = 5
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
            new CameraPresetDef { Label = "40° 重炮与燃爆近景", Pivot = new Vector3(1.0f, 1.8f, -0.5f), Pitch = 40f, Yaw = 16f, Distance = 13.8f },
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
            public Vector3 Start;
            public Vector3 End;
            public int Seed;
            public float LastJitterTime;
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
        private readonly List<BeamVisualEntry> _activeBeams = new List<BeamVisualEntry>(16);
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
        private Rect _panelRect = new Rect(14f, 14f, 336f, 672f);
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
                UpdateTracers(dt);
                TransientExplosionLightPool.Tick(dt);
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
                    SetCameraPreset(2);
                    TriggerArtilleryExplosion(new Vector3(1.6f, 0f, 0.0f), true);
                    _nextModeCycleTime = _simTime + 4.6f;
                    break;

                case ShowcaseMode.OilDeflagration:
                    SetCameraPreset(1);
                    TriggerOilDeflagration(new Vector3(1.6f, 0f, -0.2f));
                    _nextModeCycleTime = _simTime + 4.8f;
                    break;

                case ShowcaseMode.ShortCircuit:
                    SetCameraPreset(1);
                    TriggerShortCircuit(new Vector3(2.2f, 0f, 0.2f));
                    _nextModeCycleTime = _simTime + 3.0f;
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
        /// 在目标点触发高压亮黄白电击短路（严禁使用青蓝，防与玩家信号混淆）。
        /// </summary>
        public void TriggerShortCircuit(Vector3 pos)
        {
            EnsureDynamicRoots();
            Vector3 center = new Vector3(pos.x, 0f, pos.z);

            SpawnPrefabVfx(PrefabReactionShortCircuit, center + Vector3.up * 0.55f, Quaternion.identity, 1.25f, 2.4f, false);
            TransientExplosionLightPool.SpawnFlash(
                center + Vector3.up * 1.15f,
                ElectricLightColor,
                16f,
                11f,
                0.30f,
                priority: 2,
                flashScale: CurrentFlashScale);

            // 在周边目标/金属构件之间生成 4 条亮黄白锯齿折线电弧
            Vector3 a = center + new Vector3(-2.1f, 0.9f, -1.0f);
            Vector3 b = center + new Vector3(0.1f, 1.2f, 0.2f);
            Vector3 c = center + new Vector3(2.3f, 0.95f, -0.7f);
            Vector3 d = center + new Vector3(1.6f, 0.85f, 2.2f);
            SpawnArcOrBeam(a, b, ElectricYellow, true, 1.4f, 11);
            SpawnArcOrBeam(b, c, ElectricYellow, true, 1.4f, 23);
            SpawnArcOrBeam(b, d, ElectricYellow, true, 1.3f, 37);
            SpawnArcOrBeam(center + new Vector3(-0.3f, 1.4f, 0.0f), center + new Vector3(0.2f, 0.1f, 0.1f), ElectricYellow, true, 1.2f, 53);
        }

        /// <summary>
        /// 触发玩家青蓝切割光束，展现冷色硬科幻信号与暖金落日战火的高级反差。
        /// </summary>
        public void TriggerCuttingBeam()
        {
            EnsureDynamicRoots();
            Vector3 start = GetPlayerMuzzle(2);
            Vector3 end = GetEnemyHit(2);
            SpawnArcOrBeam(start, end, PlayerCyan, false, 1.85f, 7);
            SpawnPrefabVfx(PrefabAttackMuzzle, start, Quaternion.LookRotation((end - start).normalized), 0.9f, 0.8f, false);
            SpawnPrefabVfx(PrefabAttackHit, end, Quaternion.LookRotation((start - end).normalized), 1.0f, 1.0f, false);
            if (PrefabCarrierBeam != null)
            {
                Vector3 dir = end - start;
                if (dir.sqrMagnitude > 0.001f)
                {
                    SpawnPrefabVfx(PrefabCarrierBeam, (start + end) * 0.5f, Quaternion.LookRotation(dir.normalized), 1.0f, 1.4f, false);
                }
            }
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
                        _nextModeCycleTime = _simTime + 2.6f;
                        TriggerShortCircuit(new Vector3(2.2f, 0f, 0.2f));
                    }
                    break;
            }
        }

        private void FireLightTracerBurst()
        {
            _combinedTracerBurstCounter++;
            Vector3 muzzle = GetPlayerMuzzle(_combinedTracerBurstCounter % 2);
            Vector3 target = GetEnemyHit(_combinedTracerBurstCounter % Mathf.Max(1, EnemyHitPoints.Length));
            target += new Vector3(UnityEngine.Random.Range(-0.9f, 0.9f), UnityEngine.Random.Range(-0.15f, 0.25f), UnityEngine.Random.Range(-0.9f, 0.9f));
            Vector3 dir = (target - muzzle).normalized;

            SpawnPrefabVfx(PrefabAttackMuzzle, muzzle, Quaternion.LookRotation(dir), 0.72f, 0.55f, false);
            SpawnPrefabVfx(PrefabCarrierProjectile, muzzle + dir * 0.45f, Quaternion.LookRotation(dir), 1.0f, 0.65f, false);
            SpawnPrefabVfx(PrefabAttackHit, target, Quaternion.LookRotation(-dir), 0.78f, 0.60f, false);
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

        private void SpawnArcOrBeam(Vector3 start, Vector3 end, Color coreColor, bool isElectric, float lifetime, int seed)
        {
            var go = new GameObject(isElectric ? "ElectricArcLine" : "CuttingBeamLine");
            go.transform.SetParent(_dynamicRoot, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = isElectric ? 14 : 2;
            lr.startWidth = isElectric ? 0.28f : 0.22f;
            lr.endWidth = isElectric ? 0.18f : 0.16f;
            lr.numCapVertices = 4;
            lr.numCornerVertices = 2;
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
                Start = start,
                End = end,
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
                if (b.IsElectric && _simTime - b.LastJitterTime >= 0.045f)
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

            int n = b.Line.positionCount;
            Vector3 diff = b.End - b.Start;
            Vector3 side = Vector3.Cross(diff.normalized, Vector3.up);
            if (side.sqrMagnitude < 0.001f) side = Vector3.right;
            side.Normalize();
            Vector3 up = Vector3.Cross(side, diff.normalized).normalized;

            for (int i = 0; i < n; i++)
            {
                float t = (float)i / (n - 1);
                Vector3 p = Vector3.Lerp(b.Start, b.End, t);
                if (i > 0 && i < n - 1)
                {
                    float env = Mathf.Sin(t * Mathf.PI);
                    float n1 = Mathf.PerlinNoise(b.Seed * 1.7f + _simTime * 22f, i * 1.37f) * 2f - 1f;
                    float n2 = Mathf.PerlinNoise(b.Seed * 3.1f - _simTime * 19f, i * 2.13f) * 2f - 1f;
                    p += (side * n1 + up * n2 * 0.65f) * (0.48f * env);
                }
                b.Line.SetPosition(i, p);
            }
        }

        private void ApplyBeamColor(BeamVisualEntry b)
        {
            if (b.Line == null) return;
            float age = Mathf.Clamp01((_simTime - b.BornSimTime) / Mathf.Max(0.05f, b.Lifetime));
            float fade = 1f - Mathf.SmoothStep(0.6f, 1f, age);
            float scale = CurrentFlashScale * fade;
            // UrpIndustrialArcBeam 自身乘 _Intensity 并用 _FlashAlphaScale 控制透明与降闪，避免重复相乘。
            Color core = b.IsElectric ? new Color(1.0f, 0.949f, 0.478f, 1f) * 2.4f : new Color(0.28f, 0.90f, 0.98f, 1f) * 1.45f;
            core.a = 1f;
            Color edge = b.IsElectric ? new Color(1.0f, 0.86f, 0.22f, 1f) * 1.2f : new Color(0.18f, 0.72f, 0.88f, 1f);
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

            GUILayout.Space(6f);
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

            GUILayout.EndArea();
        }

        private bool ModeButton(string label, ShowcaseMode mode)
        {
            return GUILayout.Button(label, CurrentMode == mode ? _buttonActiveStyle : _buttonStyle);
        }
    }
}
#endif
