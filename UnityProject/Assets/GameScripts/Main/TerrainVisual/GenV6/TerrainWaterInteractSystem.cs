using System.Collections.Generic;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 水体模拟与草地踏平的外部挂起原因位掩码（避免缩放中枢、战略图、轨道视角互相覆盖）。
    /// </summary>
    [System.Flags]
    public enum TerrainSuspendReason
    {
        None = 0,
        LegacyExternal = 1 << 0,
        ZoomLod = 1 << 1,
        StrategicMap = 1 << 2,
        OrbitSpace = 1 << 3,
    }

    /// <summary>
    /// 90Hz 512x512 GPU 浅水波与流固耦合 + 正向光路追踪三层焦散全局驱动器。
    /// 主路径：Compute Shader (PlanetWaterPhysicsSim.compute) 3-Kernel：
    ///   - EvolveShallowWater   (90Hz 稳定拉普拉斯波方程 + CFL + 动量回溯平流 + 障碍反弹 + 拍湿记忆)
    ///   - InjectFluidCoupling  (穿水高度场、船首 V 波、动量注入与水中岩石绕流)
    ///   - TraceForwardCaustics (n=1.333 斯涅尔折射 + 3 层水深平面雅可比汇聚焦散)
    /// 回退路径：不支持 Compute Shader 时无缝降级至 PlanetWaterInteractSim 像素着色器。
    /// </summary>
    [DefaultExecutionOrder(20)]
    public sealed class TerrainWaterInteractSystem : MonoBehaviour
    {
        public const int SimResolution = 512;
        public const int FallbackSimResolution = 256;
        public const int MaxImpulsesPerFrame = 32;
        public const float DefaultAreaSize = 48f;
        public const float DefaultDispHeightM = 0.22f;
        public const float DefaultNormalStrength = 1.35f;
        public const float DefaultFoamStrength = 0.65f;

        private const string ComputeAssetPath = "Assets/GameRes/Raw/Terrain/GenV6/Shaders/PlanetWaterPhysicsSim.compute";
        private const string SimShaderName = "Hidden/BinGames/Terrain/PlanetWaterInteractSim";
        private const string WaterShaderName = "BinGames/Terrain/PlanetWaterV6";
        private const float FixedSimDt = 1f / 90f;
        private const int MaxSubstepsPerFrame = 4;
        private const float PerfTier0Dt = 1f / 60f;
        private const int PerfTier0MaxSubsteps = 2;
        private const float PerfTier1Dt = 1f / 30f;
        private const int PerfTier1MaxSubsteps = 1;
        private const float WaterRescanRetryIntervalSec = 12.0f;
        private const float FallbackProbeIntervalSec = 0.08f;
        private const float FallbackRefreshIntervalSec = 15.0f;
        private const float IdleTier2ReleaseDelaySec = 3.0f;
        private const int MaxFallbackCandidates = 12;
        private const float FallbackDepthTolerance = 1.8f;

        private static readonly int PropWaterInteractTex = Shader.PropertyToID("_WaterInteractTex");
        private static readonly int PropWaterInteractArea = Shader.PropertyToID("_WaterInteractArea");
        private static readonly int PropWaterInteractParams = Shader.PropertyToID("_WaterInteractParams");
        private static readonly int PropWaterCausticsTex = Shader.PropertyToID("_WaterCausticsFieldTex");
        private static readonly int PropWaterCausticsArea = Shader.PropertyToID("_WaterCausticsArea");
        private static readonly int PropWaterMomentumTex = Shader.PropertyToID("_WaterMomentumTex");
        private static readonly int PropWaterSunDirWS = Shader.PropertyToID("_WaterSunDirWS");
        private static readonly int PropWaterTessScale = Shader.PropertyToID("_TerrainWaterTessScale");

        private static readonly int PropPrevHeightTex = Shader.PropertyToID("_PrevHeightTex");
        private static readonly int PropCurrHeightTex = Shader.PropertyToID("_CurrHeightTex");
        private static readonly int PropShiftUV = Shader.PropertyToID("_ShiftUV");
        private static readonly int PropTexelSize = Shader.PropertyToID("_TexelSize");
        private static readonly int PropAreaParams = Shader.PropertyToID("_AreaParams");
        private static readonly int PropDamping = Shader.PropertyToID("_Damping");
        private static readonly int PropFoamDecay = Shader.PropertyToID("_FoamDecay");
        private static readonly int PropGradScale = Shader.PropertyToID("_GradScale");
        private static readonly int PropImpulseCount = Shader.PropertyToID("_ImpulseCount");
        private static readonly int PropImpulsesPosRad = Shader.PropertyToID("_ImpulsesPosRad");
        private static readonly int PropImpulsesVelStr = Shader.PropertyToID("_ImpulsesVelStr");
        private static readonly int PropImpulsesSubmerge = Shader.PropertyToID("_ImpulsesSubmerge");

        // Compute Shader 专属属性 ID
        private static readonly int PropSimResolution = Shader.PropertyToID("_SimResolution");
        private static readonly int PropSimStepParams = Shader.PropertyToID("_SimStepParams");
        private static readonly int PropMomParams = Shader.PropertyToID("_MomParams");
        private static readonly int PropSunDirWS = Shader.PropertyToID("_SunDirWS");
        private static readonly int PropBaseFlowDirXZ = Shader.PropertyToID("_BaseFlowDirXZ");
        private static readonly int PropPrevStateTex = Shader.PropertyToID("_PrevStateTex");
        private static readonly int PropCurrStateTex = Shader.PropertyToID("_CurrStateTex");
        private static readonly int PropCurrMomentumTex = Shader.PropertyToID("_CurrMomentumTex");
        private static readonly int PropNextStateTex = Shader.PropertyToID("_NextStateTex");
        private static readonly int PropNextMomentumTex = Shader.PropertyToID("_NextMomentumTex");
        private static readonly int PropCausticsOutTex = Shader.PropertyToID("_CausticsOutTex");

        private static TerrainWaterInteractSystem _instance;
        private static bool _isQuitting;
        private static readonly HashSet<TerrainWaterInteractor> RegisteredInteractors = new HashSet<TerrainWaterInteractor>();
        private static readonly List<TerrainWaterInteractor> InteractorSnapshot = new List<TerrainWaterInteractor>(32);
        private static readonly HashSet<Material> RegisteredWaterMaterials = new HashSet<Material>();
        private static readonly HashSet<Rigidbody> RegisteredFluidBodies = new HashSet<Rigidbody>();

        private static readonly Vector4[] PendingPosRad = new Vector4[MaxImpulsesPerFrame];
        private static readonly Vector4[] PendingVelStr = new Vector4[MaxImpulsesPerFrame];
        private static readonly Vector4[] PendingSubmerge = new Vector4[MaxImpulsesPerFrame];
        private static int _pendingCount;

        public static bool GlobalEnabled = true;
        private static TerrainSuspendReason _externalSuspendMask;
        public static TerrainSuspendReason ExternalSuspendedMask => _externalSuspendMask;

        /// <summary>按原因独立设置/清除外部挂起位（多源合成，互不踩踏）。</summary>
        public static void SetExternalSuspended(TerrainSuspendReason reason, bool suspended)
        {
            if (suspended) _externalSuspendMask |= reason;
            else _externalSuspendMask &= ~reason;
        }

        public static void ClearAllExternalSuspends()
        {
            _externalSuspendMask = TerrainSuspendReason.None;
        }

        public static bool ExternalSuspended
        {
            get => _externalSuspendMask != TerrainSuspendReason.None;
            set => SetExternalSuspended(TerrainSuspendReason.LegacyExternal, value);
        }
        public static float WaterLevelY { get; set; } = -0.45f;
        public static float CapillaryStrength { get; set; } = 0.90f;
        public static ComputeShader OverrideComputeShader { get; set; }
        public static Vector2 BaseFlowDirXZ { get; set; } = new Vector2(0.86f, 0.51f);
        public static float BaseFlowSpeed { get; set; } = 0.72f;
        public static float FixedSimTimeOverride { get; set; } = -1f;

        public float AreaSize { get; set; } = DefaultAreaSize;
        public float DispHeightM { get; set; } = DefaultDispHeightM;
        public float NormalStrength { get; set; } = DefaultNormalStrength;
        public float FoamStrength { get; set; } = DefaultFoamStrength;
        public float WaveSpeedMps { get; set; } = 3.2f;
        public float Damping { get; set; } = 0.986f;
        public float FoamDecay { get; set; } = 0.970f;
        public float MomentumDecay { get; set; } = 0.968f;
        public float AdvectionScale { get; set; } = 0.85f;
        public float WetMemoryDecay { get; set; } = 0.992f;

        private RenderTexture _rtPrev;
        private RenderTexture _rtCurr;
        private RenderTexture _rtNext;
        private RenderTexture _rtMomCurr;
        private RenderTexture _rtMomNext;
        private RenderTexture _rtCaustics;

        private ComputeShader _computeShader;
        private int _kEvolve = -1;
        private int _kInject = -1;
        private int _kCaustics = -1;
        private bool _usingCompute;

        private Material _simMat;
        private Shader _simShader;

        private Vector2 _centerXZ;
        private bool _hasCenter;
        private bool _isSimActive;
        private bool _hasCausticsReady;
        private bool _hasActiveWaterRenderer;
        private bool _hardwareSupported;
        private bool _resourcesReady;
        private int _activeRes = SimResolution;

        private float _simAccum;
        private float _simTimeSec;
        private int _perfTier;
        private bool _tierDrivenByBus;
        private float _tier2IdleTimer;
        private bool _waterInitScanned;
        private float _waterDetectTimer;
        private bool _fallbackInitScanned;
        private float _fallbackProbeTimer;
        private float _fallbackRefreshTimer;

        private readonly List<Rigidbody> _fallbackBodies = new List<Rigidbody>(MaxFallbackCandidates);
        private readonly Dictionary<Transform, Vector3> _fallbackPrevPos = new Dictionary<Transform, Vector3>(MaxFallbackCandidates);
        private readonly List<Transform> _pruneKeys = new List<Transform>(MaxFallbackCandidates);

        public RenderTexture ActiveInteractTexture => _rtCurr;
        public RenderTexture ActiveCausticsTexture => _rtCaustics;
        public RenderTexture ActiveMomentumTexture => _rtMomCurr;
        public Vector2 CurrentCenterXZ => _centerXZ;
        public bool IsSimulationActive => _isSimActive;
        public bool IsUsingComputePath => _usingCompute;
        public bool HasForwardCausticsReady => _hasCausticsReady;
        public int ActiveResolution => _activeRes;
        public int PerformanceTier => _perfTier;

        /// <summary>
        /// 运行时水体性能档位控制（不影响编辑模式 StepSimulationForTest）：
        /// 0 = 60Hz（上限 2 substep，全细分）；1 = 30Hz（上限 1 substep，0.5× 细分）；2+ = 暂停全部 Dispatch 并关闭细分。
        /// </summary>
        public void SetPerformanceTier(int tier)
        {
            _perfTier = Mathf.Max(0, tier);
            if (_perfTier < 2) _tier2IdleTimer = 0f;
            float tessScale = _perfTier <= 0 ? 1.0f : (_perfTier == 1 ? 0.5f : 0.001f);
            Shader.SetGlobalFloat(PropWaterTessScale, tessScale);
            if (_perfTier >= 2)
            {
                _simAccum = 0f;
                SetInactiveState();
            }
        }

        public static void RegisterWaterMaterial(Material mat)
        {
            if (mat != null)
                RegisteredWaterMaterials.Add(mat);
        }

        public static void UnregisterWaterMaterial(Material mat)
        {
            if (mat != null)
                RegisteredWaterMaterials.Remove(mat);
        }

        public static void RegisterFluidBody(Rigidbody rb)
        {
            if (rb != null)
                RegisteredFluidBodies.Add(rb);
        }

        public static void UnregisterFluidBody(Rigidbody rb)
        {
            if (rb != null)
                RegisteredFluidBodies.Remove(rb);
        }

        public static TerrainWaterInteractSystem Instance => EnsureInstance();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void AutoBootstrap()
        {
            _isQuitting = false;
            EnsureInstance();
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterEditorCleanup()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeAssemblyReload;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
        }

        private static void HandleBeforeAssemblyReload()
        {
            if (_instance != null)
            {
                _instance.ReleaseResources();
            }
            ResetWaterTessScale();
            PublishDisabledGlobals();
        }
#endif

        public static TerrainWaterInteractSystem EnsureInstance()
        {
            if (_instance != null)
                return _instance;

            if (_isQuitting)
                return null;

            TerrainWaterInteractSystem existing = FindFirstObjectByType<TerrainWaterInteractSystem>();
            if (existing != null)
            {
                _instance = existing;
                return _instance;
            }

            GameObject go = new GameObject("TerrainWaterInteractSystem")
            {
                hideFlags = HideFlags.DontSave
            };
            if (Application.isPlaying)
            {
                DontDestroyOnLoad(go);
            }

            _instance = go.AddComponent<TerrainWaterInteractSystem>();
            return _instance;
        }

        public static void RegisterInteractor(TerrainWaterInteractor interactor)
        {
            if (interactor != null)
                RegisteredInteractors.Add(interactor);
        }

        public static void UnregisterInteractor(TerrainWaterInteractor interactor)
        {
            if (interactor != null)
                RegisteredInteractors.Remove(interactor);
        }

        public static void PushImpulse(Vector3 worldPos, float radiusM, float strength, float foamStrength = 0.55f, Vector3 velocity = default)
        {
            PushCouplingBody(worldPos, radiusM, strength, foamStrength, velocity, submergeDepth: 0.55f, displacementFactor: 1.0f, isStaticObstacle: false);
        }

        /// <summary>
        /// 推送带穿水高度与障碍绕流语义的流固耦合体（零 GC，上限 32/帧）。
        /// </summary>
        public static void PushCouplingBody(
            Vector3 worldPos,
            float radiusM,
            float strength,
            float foamStrength,
            Vector3 velocity,
            float submergeDepth,
            float displacementFactor = 1.0f,
            bool isStaticObstacle = false)
        {
            if (_pendingCount >= MaxImpulsesPerFrame)
                return;

            float horizSpeedSq = velocity.x * velocity.x + velocity.z * velocity.z;
            float mode = isStaticObstacle ? 2f : (horizSpeedSq > 0.04f ? 1f : 0f);

            PendingPosRad[_pendingCount] = new Vector4(
                worldPos.x,
                worldPos.z,
                Mathf.Max(radiusM, 0.2f),
                mode);
            PendingVelStr[_pendingCount] = new Vector4(
                velocity.x,
                velocity.z,
                Mathf.Clamp(strength, -2.0f, 2.0f),
                Mathf.Clamp01(foamStrength));
            PendingSubmerge[_pendingCount] = new Vector4(
                Mathf.Clamp(submergeDepth, 0.05f, 2.5f),
                Mathf.Clamp(displacementFactor, 0.2f, 2.0f),
                isStaticObstacle ? 1f : 0f,
                0f);
            _pendingCount++;
        }

        public static void ResetSimulation()
        {
            _pendingCount = 0;
            ResetWaterTessScale();
            if (_instance == null)
                return;

            _instance._fallbackPrevPos.Clear();
            _instance._simAccum = 0f;
            _instance._hasCausticsReady = false;
            if (_instance._resourcesReady)
            {
                _instance.ClearAllRenderTextures();
                Shader.SetGlobalTexture(PropWaterInteractTex, _instance._rtCurr);
                Shader.SetGlobalTexture(PropWaterCausticsTex, _instance._rtCaustics);
            }
        }

        public static void SetCenterForTest(Vector2 centerXZ)
        {
            TerrainWaterInteractSystem sys = EnsureInstance();
            if (sys == null)
                return;

            Vector2 quantized = sys.QuantizeCenter(centerXZ);
            sys._centerXZ = quantized;
            sys._hasCenter = true;
            sys.PublishGlobals(sys._isSimActive ? 1f : 0f);
        }

        /// <summary>
        /// 供编辑模式/离屏自检直接推进 90Hz 模拟 + 正向光路追踪焦散并绑定全局纹理。
        /// </summary>
        public void StepSimulationForTest(float dt, Vector2 centerXZ)
        {
            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            if (!_hardwareSupported || !EnsureResources())
            {
                _isSimActive = false;
                PublishDisabledGlobals();
                return;
            }

            Vector2 targetCenter = QuantizeCenter(centerXZ);
            float stepDt = dt > 1e-4f ? Mathf.Min(dt, 0.025f) : FixedSimDt;

            SampleRegisteredInteractors(stepDt);
            StepSimulationInternal(targetCenter, stepDt, true, updateCaustics: true);
            _isSimActive = true;
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                if (Application.isPlaying) Destroy(gameObject);
                else DestroyImmediate(gameObject);
                return;
            }

            _instance = this;
            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            PublishDisabledGlobals();
        }

        private void OnEnable()
        {
            if (_instance == null)
                _instance = this;
            _isQuitting = false;
        }

        private void OnDisable()
        {
            _isSimActive = false;
            ResetWaterTessScale();
            PublishDisabledGlobals();
        }

        private void OnApplicationQuit()
        {
            _isQuitting = true;
            ReleaseResources();
            ResetWaterTessScale();
            PublishDisabledGlobals();
        }

        private void OnDestroy()
        {
            ReleaseResources();
            if (_instance == this)
            {
                _instance = null;
                ResetWaterTessScale();
                PublishDisabledGlobals();
            }
        }

        private void Update()
        {
            if (!Application.isPlaying)
                return;

            // Phase 2：主动接入统一缩放状态机（退出 Bus 接管或 IsValid==false 时安全复位为 0，杜绝永久卡死在 2）
            if (TerrainV6ZoomLodBus.Current.IsValid)
            {
                _tierDrivenByBus = true;
                int busTier = TerrainV6ZoomLodBus.Current.WaterComputeTier;
                if (busTier != _perfTier)
                {
                    SetPerformanceTier(busTier);
                }
            }
            else if (_tierDrivenByBus)
            {
                _tierDrivenByBus = false;
                if (_perfTier != 0)
                {
                    SetPerformanceTier(0);
                }
            }

            if (!GlobalEnabled || ExternalSuspended || _perfTier >= 2)
            {
                SetInactiveState();
                // 连续处于 T2+ 或外部挂起超过 3 秒，安全释放 6 张 512x512 物理 RT（省 12MB 显存），回 T0/T1 自动惰性重建
                if (_perfTier >= 2 && _resourcesReady)
                {
                    _tier2IdleTimer += Time.unscaledDeltaTime;
                    if (_tier2IdleTimer >= IdleTier2ReleaseDelaySec)
                    {
                        _tier2IdleTimer = 0f;
                        ReleaseResources();
                    }
                }
                return;
            }
            _tier2IdleTimer = 0f;

            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            if (!_hardwareSupported)
            {
                SetInactiveState();
                return;
            }

            // 优先消费静态注册水体材质（自动清理已销毁的 null 引用），否则仅初始化扫描 1 次并缓存（未找到时 >=12s 低频重试，杜绝 1.5s 全场景卡顿）
            if (HasAnyValidRegisteredWaterMaterial())
            {
                _hasActiveWaterRenderer = true;
                _waterInitScanned = true;
            }
            else if (!_waterInitScanned)
            {
                _waterInitScanned = true;
                _waterDetectTimer = 0f;
                _hasActiveWaterRenderer = DetectActiveWaterRenderer();
            }
            else if (!_hasActiveWaterRenderer)
            {
                _waterDetectTimer += Time.unscaledDeltaTime;
                if (_waterDetectTimer >= WaterRescanRetryIntervalSec)
                {
                    _waterDetectTimer = 0f;
                    _hasActiveWaterRenderer = DetectActiveWaterRenderer();
                }
            }

            if (!_hasActiveWaterRenderer || !EnsureResources())
            {
                SetInactiveState();
                return;
            }

            float dt = Mathf.Min(Time.deltaTime, 0.08f);
            if (dt <= 1e-5f)
                return;

            UpdateFallbackProbes(dt);

            float effFixedDt = _perfTier == 1 ? PerfTier1Dt : PerfTier0Dt;
            int effMaxSubsteps = _perfTier == 1 ? PerfTier1MaxSubsteps : PerfTier0MaxSubsteps;

            Vector2 targetCenter = ComputeCameraFocusCenterXZ();
            _simAccum += dt;
            if (_simAccum < effFixedDt)
            {
                PublishGlobals(1f);
                _isSimActive = true;
                return;
            }

            SampleRegisteredInteractors(_simAccum);

            int steps = 0;
            while (_simAccum >= effFixedDt && steps < effMaxSubsteps)
            {
                _simAccum -= effFixedDt;
                StepSimulationInternal(targetCenter, effFixedDt, injectImpulses: steps == 0, updateCaustics: false);
                steps++;
            }

            // 低帧率达到 substep 上限后截断剩余累加时间，杜绝时间债持续堆积
            if (_simAccum > effFixedDt)
            {
                _simAccum = effFixedDt;
            }

            // 无论本帧执行几步浅水波演化，正向光路追踪焦散严格每帧最多 Dispatch 1 次（使用本帧最新波高梯度）
            if (steps > 0 && _usingCompute && _computeShader != null)
            {
                DispatchForwardCausticsOnly();
                PublishGlobals(1f);
            }

            _isSimActive = true;
        }

        private static void ResetWaterTessScale()
        {
            Shader.SetGlobalFloat(PropWaterTessScale, 1.0f);
        }

        private static bool HasAnyValidRegisteredWaterMaterial()
        {
            if (RegisteredWaterMaterials.Count == 0)
                return false;
            RegisteredWaterMaterials.RemoveWhere(m => m == null);
            return RegisteredWaterMaterials.Count > 0;
        }

        private void SetInactiveState()
        {
            if (_isSimActive)
            {
                _isSimActive = false;
                _hasCausticsReady = false;
                _pendingCount = 0;
            }
            PublishDisabledGlobals();
        }

        private ComputeShader ResolveComputeShader()
        {
            if (OverrideComputeShader != null)
                return OverrideComputeShader;
            if (TerrainWaterProfile.ActiveProfile != null && TerrainWaterProfile.ActiveProfile.PhysicsSimCompute != null)
                return TerrainWaterProfile.ActiveProfile.PhysicsSimCompute;
#if UNITY_EDITOR
            var cs = UnityEditor.AssetDatabase.LoadAssetAtPath<ComputeShader>(ComputeAssetPath);
            if (cs != null)
                return cs;
#endif
            return null;
        }

        private bool EnsureResources()
        {
            if (_resourcesReady && _rtPrev != null && _rtCurr != null && _rtNext != null)
            {
                if (_usingCompute && _computeShader != null && _rtMomCurr != null && _rtMomNext != null && _rtCaustics != null)
                    return true;
                if (!_usingCompute && _simMat != null)
                    return true;
            }

            if (!_hardwareSupported)
                return false;

            ReleaseResources();

            // 优先使用 512x512 Compute Shader 主路径（90Hz 浅水波 + 动量平流 + 正向三层焦散）
            ComputeShader cs = SystemInfo.supportsComputeShaders ? ResolveComputeShader() : null;
            if (cs != null)
            {
                int kEv = cs.FindKernel("EvolveShallowWater");
                int kIn = cs.FindKernel("InjectFluidCoupling");
                int kCa = cs.FindKernel("TraceForwardCaustics");
                if (kEv >= 0 && kIn >= 0 && kCa >= 0)
                {
                    _computeShader = cs;
                    _kEvolve = kEv;
                    _kInject = kIn;
                    _kCaustics = kCa;
                    _usingCompute = true;
                    _activeRes = SimResolution;

                    _rtPrev = CreateSimRT("WaterInteract_Prev_512", _activeRes, enableRandomWrite: true);
                    _rtCurr = CreateSimRT("WaterInteract_Curr_512", _activeRes, enableRandomWrite: true);
                    _rtNext = CreateSimRT("WaterInteract_Next_512", _activeRes, enableRandomWrite: true);
                    _rtMomCurr = CreateSimRT("WaterMomentum_Curr_512", _activeRes, enableRandomWrite: true);
                    _rtMomNext = CreateSimRT("WaterMomentum_Next_512", _activeRes, enableRandomWrite: true);
                    _rtCaustics = CreateSimRT("WaterCaustics_512", _activeRes, enableRandomWrite: true);

                    ClearAllRenderTextures();
                    _resourcesReady = true;
                    return true;
                }
            }

            // 回退路径：PlanetWaterInteractSim 像素着色器
            Shader shader = _simShader != null ? _simShader : Shader.Find(SimShaderName);
            if (shader == null || !shader.isSupported)
                return false;

            _usingCompute = false;
            _activeRes = FallbackSimResolution;
            _simShader = shader;
            _rtPrev = CreateSimRT("WaterInteract_Prev_FB", _activeRes, enableRandomWrite: false);
            _rtCurr = CreateSimRT("WaterInteract_Curr_FB", _activeRes, enableRandomWrite: false);
            _rtNext = CreateSimRT("WaterInteract_Next_FB", _activeRes, enableRandomWrite: false);
            _simMat = new Material(_simShader)
            {
                name = "PlanetWaterInteractSim_RuntimeMat",
                hideFlags = HideFlags.DontSave
            };

            ClearAllRenderTextures();
            _resourcesReady = true;
            return true;
        }

        private static RenderTexture CreateSimRT(string rtName, int res, bool enableRandomWrite)
        {
            RenderTexture rt = new RenderTexture(res, res, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = rtName,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                useMipMap = false,
                autoGenerateMips = false,
                enableRandomWrite = enableRandomWrite,
                hideFlags = HideFlags.DontSave
            };
            rt.Create();
            return rt;
        }

        private void ClearAllRenderTextures()
        {
            RenderTexture prevActive = RenderTexture.active;
            try
            {
                ClearSingleRT(_rtPrev);
                ClearSingleRT(_rtCurr);
                ClearSingleRT(_rtNext);
                ClearSingleRT(_rtMomCurr);
                ClearSingleRT(_rtMomNext);
                ClearSingleRT(_rtCaustics);
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        private static void ClearSingleRT(RenderTexture rt)
        {
            if (rt == null)
                return;
            RenderTexture.active = rt;
            GL.Clear(false, true, Color.clear);
        }

        private void ReleaseResources()
        {
            _resourcesReady = false;
            _isSimActive = false;
            _hasCausticsReady = false;

            DestroyRT(ref _rtPrev);
            DestroyRT(ref _rtCurr);
            DestroyRT(ref _rtNext);
            DestroyRT(ref _rtMomCurr);
            DestroyRT(ref _rtMomNext);
            DestroyRT(ref _rtCaustics);

            if (_simMat != null)
            {
                if (Application.isPlaying) Destroy(_simMat);
                else DestroyImmediate(_simMat);
                _simMat = null;
            }

            _simShader = null;
            _computeShader = null;
            _usingCompute = false;
            _fallbackBodies.Clear();
            _fallbackPrevPos.Clear();
            _pruneKeys.Clear();
        }

        private static void DestroyRT(ref RenderTexture rt)
        {
            if (rt == null)
                return;
            if (RenderTexture.active == rt)
                RenderTexture.active = null;
            rt.Release();
            if (Application.isPlaying) Destroy(rt);
            else DestroyImmediate(rt);
            rt = null;
        }

        private void StepSimulationInternal(Vector2 quantizedTargetCenter, float dt, bool injectImpulses, bool updateCaustics)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            float texelWorldSize = safeArea / _activeRes;
            Vector2 shiftUV = Vector2.zero;

            if (!_hasCenter)
            {
                _centerXZ = quantizedTargetCenter;
                _hasCenter = true;
            }
            else
            {
                Vector2 delta = quantizedTargetCenter - _centerXZ;
                shiftUV = delta / safeArea;
                if (Mathf.Abs(shiftUV.x) >= 1f || Mathf.Abs(shiftUV.y) >= 1f)
                {
                    ClearAllRenderTextures();
                    shiftUV = Vector2.zero;
                }
                _centerXZ = quantizedTargetCenter;
            }

            _simTimeSec += dt;
            float effTime = FixedSimTimeOverride >= 0f ? FixedSimTimeOverride : _simTimeSec;

            Vector3 sunDir = Vector3.Normalize(new Vector3(0.32f, 0.52f, 0.79f));
            if (RenderSettings.sun != null)
            {
                sunDir = -RenderSettings.sun.transform.forward;
            }

            if (_usingCompute && _computeShader != null)
            {
                DispatchComputeStep(safeArea, texelWorldSize, shiftUV, dt, effTime, sunDir, injectImpulses, updateCaustics);
            }
            else
            {
                DispatchBlitFallbackStep(safeArea, texelWorldSize, shiftUV, injectImpulses);
            }

            Shader.SetGlobalVector(PropWaterSunDirWS, new Vector4(sunDir.x, sunDir.y, sunDir.z, 1f));
            PublishGlobals(1f);
        }

        private void DispatchComputeStep(
            float safeArea,
            float texelWorldSize,
            Vector2 shiftUV,
            float dt,
            float effTime,
            Vector3 sunDir,
            bool injectImpulses,
            bool updateCaustics)
        {
            int groups = Mathf.CeilToInt(_activeRes / 8.0f);
            Vector2 flowDir = BaseFlowDirXZ.sqrMagnitude > 1e-4f ? BaseFlowDirXZ.normalized : new Vector2(0.86f, 0.51f);

            _computeShader.SetInt(PropSimResolution, _activeRes);
            _computeShader.SetVector(PropAreaParams, new Vector4(_centerXZ.x, _centerXZ.y, safeArea, texelWorldSize));
            _computeShader.SetVector(PropShiftUV, new Vector4(shiftUV.x, shiftUV.y, 0f, 0f));
            _computeShader.SetVector(PropSimStepParams, new Vector4(dt, WaveSpeedMps, Mathf.Clamp(Damping, 0.92f, 0.9985f), Mathf.Clamp(FoamDecay, 0.88f, 0.995f)));
            _computeShader.SetVector(PropMomParams, new Vector4(MomentumDecay, AdvectionScale, WetMemoryDecay, effTime));
            _computeShader.SetVector(PropSunDirWS, new Vector4(sunDir.x, sunDir.y, sunDir.z, 1f));
            _computeShader.SetVector(PropBaseFlowDirXZ, new Vector4(flowDir.x, flowDir.y, BaseFlowSpeed, CapillaryStrength));

            // Kernel 0: 2D 拉普拉斯浅水波演化 + 动量回溯平流 + 障碍反射 + 拍湿记忆
            _computeShader.SetTexture(_kEvolve, PropPrevStateTex, _rtPrev);
            _computeShader.SetTexture(_kEvolve, PropCurrStateTex, _rtCurr);
            _computeShader.SetTexture(_kEvolve, PropCurrMomentumTex, _rtMomCurr);
            _computeShader.SetTexture(_kEvolve, PropNextStateTex, _rtNext);
            _computeShader.SetTexture(_kEvolve, PropNextMomentumTex, _rtMomNext);
            _computeShader.Dispatch(_kEvolve, groups, groups, 1);

            // 轮转三缓冲 + 双缓冲动量场
            RenderTexture oldPrev = _rtPrev;
            _rtPrev = _rtCurr;
            _rtCurr = _rtNext;
            _rtNext = oldPrev;

            RenderTexture oldMom = _rtMomCurr;
            _rtMomCurr = _rtMomNext;
            _rtMomNext = oldMom;

            // Kernel 1: 批量流固耦合注入（穿水高度场、船首 V 波、动量尾迹、静态障碍）
            if (injectImpulses && _pendingCount > 0)
            {
                _computeShader.SetInt(PropImpulseCount, _pendingCount);
                _computeShader.SetVectorArray(PropImpulsesPosRad, PendingPosRad);
                _computeShader.SetVectorArray(PropImpulsesVelStr, PendingVelStr);
                _computeShader.SetVectorArray(PropImpulsesSubmerge, PendingSubmerge);

                _computeShader.SetTexture(_kInject, PropCurrStateTex, _rtCurr);
                _computeShader.SetTexture(_kInject, PropCurrMomentumTex, _rtMomCurr);
                _computeShader.SetTexture(_kInject, PropNextStateTex, _rtNext);
                _computeShader.SetTexture(_kInject, PropNextMomentumTex, _rtMomNext);
                _computeShader.Dispatch(_kInject, groups, groups, 1);

                RenderTexture swapS = _rtCurr;
                _rtCurr = _rtNext;
                _rtNext = swapS;

                RenderTexture swapM = _rtMomCurr;
                _rtMomCurr = _rtMomNext;
                _rtMomNext = swapM;

                _pendingCount = 0;
            }

            // Kernel 2: 正向光路追踪 3 层水深平面雅可比焦散场（由调用方控制每帧最多 1 次）
            if (updateCaustics)
            {
                DispatchForwardCausticsOnly();
            }
        }

        private void DispatchForwardCausticsOnly()
        {
            if (!_usingCompute || _computeShader == null || _rtCurr == null || _rtCaustics == null)
                return;
            int groups = Mathf.CeilToInt(_activeRes / 8.0f);
            _computeShader.SetTexture(_kCaustics, PropCurrStateTex, _rtCurr);
            _computeShader.SetTexture(_kCaustics, PropCausticsOutTex, _rtCaustics);
            _computeShader.Dispatch(_kCaustics, groups, groups, 1);
            _hasCausticsReady = true;
        }

        private void DispatchBlitFallbackStep(float safeArea, float texelWorldSize, Vector2 shiftUV, bool injectImpulses)
        {
            RenderTexture prevActive = RenderTexture.active;
            try
            {
                _simMat.SetTexture(PropPrevHeightTex, _rtPrev);
                _simMat.SetTexture(PropCurrHeightTex, _rtCurr);
                _simMat.SetVector(PropShiftUV, new Vector4(shiftUV.x, shiftUV.y, 0f, 0f));
                _simMat.SetVector(PropTexelSize, new Vector4(1f / _activeRes, 1f / _activeRes, _activeRes, _activeRes));
                _simMat.SetVector(PropAreaParams, new Vector4(_centerXZ.x, _centerXZ.y, safeArea, texelWorldSize));
                _simMat.SetFloat(PropDamping, Mathf.Clamp(Damping, 0.90f, 0.996f));
                _simMat.SetFloat(PropFoamDecay, Mathf.Clamp(FoamDecay, 0.85f, 0.995f));
                _simMat.SetFloat(PropGradScale, 0.5f / texelWorldSize);

                Graphics.Blit(_rtCurr, _rtNext, _simMat, 0);

                RenderTexture oldPrev = _rtPrev;
                _rtPrev = _rtCurr;
                _rtCurr = _rtNext;
                _rtNext = oldPrev;

                if (injectImpulses && _pendingCount > 0)
                {
                    _simMat.SetTexture(PropCurrHeightTex, _rtCurr);
                    _simMat.SetInt(PropImpulseCount, _pendingCount);
                    _simMat.SetVectorArray(PropImpulsesPosRad, PendingPosRad);
                    _simMat.SetVectorArray(PropImpulsesVelStr, PendingVelStr);

                    Graphics.Blit(_rtCurr, _rtNext, _simMat, 1);

                    RenderTexture swap = _rtCurr;
                    _rtCurr = _rtNext;
                    _rtNext = swap;

                    _pendingCount = 0;
                }
                _hasCausticsReady = false;
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        private void PublishGlobals(float activeFlag)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            float invArea = 1f / safeArea;
            Shader.SetGlobalTexture(PropWaterInteractTex, _rtCurr);
            Shader.SetGlobalVector(PropWaterInteractArea, new Vector4(_centerXZ.x, _centerXZ.y, invArea, activeFlag));
            Shader.SetGlobalVector(PropWaterInteractParams, new Vector4(DispHeightM, NormalStrength, FoamStrength, _usingCompute ? 1f : 0f));

            if (_hasCausticsReady && _rtCaustics != null)
            {
                Shader.SetGlobalTexture(PropWaterCausticsTex, _rtCaustics);
                Shader.SetGlobalVector(PropWaterCausticsArea, new Vector4(_centerXZ.x, _centerXZ.y, invArea, activeFlag));
            }
            else
            {
                Shader.SetGlobalVector(PropWaterCausticsArea, new Vector4(_centerXZ.x, _centerXZ.y, invArea, 0f));
            }

            if (_usingCompute && _rtMomCurr != null)
            {
                Shader.SetGlobalTexture(PropWaterMomentumTex, _rtMomCurr);
            }
        }

        private static void PublishDisabledGlobals()
        {
            Shader.SetGlobalVector(PropWaterInteractArea, new Vector4(0f, 0f, 1f / DefaultAreaSize, 0f));
            Shader.SetGlobalTexture(PropWaterInteractTex, null);
            Shader.SetGlobalVector(PropWaterCausticsArea, new Vector4(0f, 0f, 1f / DefaultAreaSize, 0f));
            Shader.SetGlobalTexture(PropWaterCausticsTex, null);
        }

        private Vector2 QuantizeCenter(Vector2 rawCenterXZ)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            float texelWorldSize = safeArea / _activeRes;
            float qx = Mathf.Round(rawCenterXZ.x / texelWorldSize) * texelWorldSize;
            float qz = Mathf.Round(rawCenterXZ.y / texelWorldSize) * texelWorldSize;
            return new Vector2(qx, qz);
        }

        private Vector2 ComputeCameraFocusCenterXZ()
        {
            Camera cam = Camera.main;
            if (cam == null)
                return _hasCenter ? _centerXZ : Vector2.zero;

            Vector3 camPos = cam.transform.position;
            Vector3 fwd = cam.transform.forward;
            Vector3 focus = camPos;

            if (fwd.y < -0.04f)
            {
                float t = (WaterLevelY - camPos.y) / fwd.y;
                if (t > 0f)
                {
                    // 随相机离水面高度自适应最大射线距离，避免高空俯视时被固定 36m 截断在半空
                    float maxDist = Mathf.Clamp(Mathf.Abs(camPos.y - WaterLevelY) * 3.0f, 36f, 220f);
                    t = Mathf.Min(t, maxDist);
                    focus = camPos + fwd * t;
                }
            }
            else
            {
                focus = camPos + new Vector3(fwd.x, 0f, fwd.z) * 16f;
            }

            return QuantizeCenter(new Vector2(focus.x, focus.z));
        }

        private static bool DetectActiveWaterRenderer()
        {
            Renderer[] renderers = FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || !r.enabled)
                    continue;

                Material[] mats = r.sharedMaterials;
                if (mats == null)
                    continue;

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat != null && mat.shader != null && mat.shader.name == WaterShaderName)
                        return true;
                }
            }
            return false;
        }

        private void SampleRegisteredInteractors(float dt)
        {
            if (RegisteredInteractors.Count == 0)
                return;

            InteractorSnapshot.Clear();
            foreach (TerrainWaterInteractor it in RegisteredInteractors)
            {
                if (it != null && it.isActiveAndEnabled)
                    InteractorSnapshot.Add(it);
            }

            for (int i = 0; i < InteractorSnapshot.Count; i++)
            {
                InteractorSnapshot[i].SampleAndPush(dt);
            }
        }

        private void UpdateFallbackProbes(float dt)
        {
            if (!_fallbackInitScanned)
            {
                _fallbackInitScanned = true;
                _fallbackRefreshTimer = 0f;
                RefreshFallbackCandidates();
            }
            else if (RegisteredFluidBodies.Count == 0)
            {
                _fallbackRefreshTimer += dt;
                if (_fallbackRefreshTimer >= FallbackRefreshIntervalSec)
                {
                    _fallbackRefreshTimer = 0f;
                    RefreshFallbackCandidates();
                }
            }
            else
            {
                _fallbackBodies.Clear();
                foreach (Rigidbody rb in RegisteredFluidBodies)
                {
                    if (_fallbackBodies.Count >= MaxFallbackCandidates) break;
                    if (rb != null && !rb.isKinematic && !rb.gameObject.isStatic)
                        _fallbackBodies.Add(rb);
                }
            }

            _fallbackProbeTimer += dt;
            if (_fallbackProbeTimer < FallbackProbeIntervalSec)
                return;

            float probeDt = _fallbackProbeTimer;
            _fallbackProbeTimer = 0f;

            if (_fallbackBodies.Count == 0)
                return;

            for (int i = 0; i < _fallbackBodies.Count; i++)
            {
                Rigidbody rb = _fallbackBodies[i];
                if (rb == null || !rb.gameObject.activeInHierarchy || rb.gameObject.isStatic)
                    continue;

                Transform tr = rb.transform;
                Vector3 pos = tr.position;
                if (!_fallbackPrevPos.TryGetValue(tr, out Vector3 prevPos))
                {
                    _fallbackPrevPos[tr] = pos;
                    continue;
                }

                _fallbackPrevPos[tr] = pos;
                if (Mathf.Abs(pos.y - WaterLevelY) > FallbackDepthTolerance)
                    continue;

                Vector3 vel = (pos - prevPos) / Mathf.Max(probeDt, 1e-4f);
                float horizSpeed = new Vector2(vel.x, vel.z).magnitude;
                if (horizSpeed < 0.20f || horizSpeed > 30f)
                    continue;

                float speed01 = Mathf.Clamp01(horizSpeed / 4.0f);
                float subDepth = Mathf.Clamp(WaterLevelY - pos.y + 0.55f, 0.10f, 1.8f);
                PushCouplingBody(
                    new Vector3(pos.x, WaterLevelY, pos.z),
                    1.20f,
                    Mathf.Lerp(0.22f, 0.58f, speed01),
                    Mathf.Lerp(0.20f, 0.58f, speed01),
                    vel,
                    subDepth,
                    1.0f,
                    false);
            }
        }

        private void RefreshFallbackCandidates()
        {
            _fallbackBodies.Clear();
            Rigidbody[] allBodies = FindObjectsByType<Rigidbody>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < allBodies.Length && _fallbackBodies.Count < MaxFallbackCandidates; i++)
            {
                Rigidbody rb = allBodies[i];
                if (rb == null || rb.isKinematic || rb.gameObject.isStatic)
                    continue;
                if (rb.GetComponent<TerrainWaterInteractor>() != null)
                    continue;
                _fallbackBodies.Add(rb);
            }

            _pruneKeys.Clear();
            foreach (KeyValuePair<Transform, Vector3> kv in _fallbackPrevPos)
            {
                if (kv.Key == null)
                    _pruneKeys.Add(kv.Key);
            }
            for (int i = 0; i < _pruneKeys.Count; i++)
            {
                _fallbackPrevPos.Remove(_pruneKeys[i]);
            }
        }
    }
}
