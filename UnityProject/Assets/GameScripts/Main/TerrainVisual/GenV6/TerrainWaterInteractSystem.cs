using System.Collections.Generic;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GPU 浅水波动模拟全局驱动器。
    /// 自动探测场景中使用 BinGames/Terrain/PlanetWaterV6 的活跃水面渲染器，
    /// 驱动 3 张 256x256 ARGBHalf RenderTexture Ping-Pong 浅水波动模拟，并发布全局 Shader 变量：
    ///   - _WaterInteractTex (R=H, G=dH/dx, B=dH/dz, A=foam)
    ///   - _WaterInteractArea (xy=centerXZ, z=1/areaSize, w=activeFlag)
    ///   - _WaterInteractParams (x=dispHeightM, y=normalStrength, z=foamStrength, w=0)
    /// </summary>
    [DefaultExecutionOrder(20)]
    public sealed class TerrainWaterInteractSystem : MonoBehaviour
    {
        public const int SimResolution = 256;
        public const int MaxImpulsesPerFrame = 32;
        public const float DefaultAreaSize = 96f;
        public const float DefaultDispHeightM = 0.22f;
        public const float DefaultNormalStrength = 1.25f;
        public const float DefaultFoamStrength = 0.72f;

        private const string SimShaderName = "Hidden/BinGames/Terrain/PlanetWaterInteractSim";
        private const string WaterShaderName = "BinGames/Terrain/PlanetWaterV6";
        private const float FixedSimDt = 1f / 60f;
        private const int MaxSubstepsPerFrame = 3;
        private const float WaterDetectIntervalSec = 1.5f;
        private const float FallbackProbeIntervalSec = 0.1f;
        private const float FallbackRefreshIntervalSec = 2.0f;
        private const int MaxFallbackCandidates = 12;
        private const float FallbackDepthTolerance = 1.8f;

        private static readonly int PropWaterInteractTex = Shader.PropertyToID("_WaterInteractTex");
        private static readonly int PropWaterInteractArea = Shader.PropertyToID("_WaterInteractArea");
        private static readonly int PropWaterInteractParams = Shader.PropertyToID("_WaterInteractParams");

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

        private static TerrainWaterInteractSystem _instance;
        private static bool _isQuitting;
        private static readonly HashSet<TerrainWaterInteractor> RegisteredInteractors = new HashSet<TerrainWaterInteractor>();
        private static readonly List<TerrainWaterInteractor> InteractorSnapshot = new List<TerrainWaterInteractor>(32);

        private static readonly Vector4[] PendingPosRad = new Vector4[MaxImpulsesPerFrame];
        private static readonly Vector4[] PendingVelStr = new Vector4[MaxImpulsesPerFrame];
        private static int _pendingCount;

        public static bool GlobalEnabled = true;
        public static float WaterLevelY { get; set; } = -0.45f;

        public float AreaSize { get; set; } = DefaultAreaSize;
        public float DispHeightM { get; set; } = DefaultDispHeightM;
        public float NormalStrength { get; set; } = DefaultNormalStrength;
        public float FoamStrength { get; set; } = DefaultFoamStrength;
        public float Damping { get; set; } = 0.982f;
        public float FoamDecay { get; set; } = 0.965f;

        private RenderTexture _rtPrev;
        private RenderTexture _rtCurr;
        private RenderTexture _rtNext;
        private Material _simMat;
        private Shader _simShader;

        private Vector2 _centerXZ;
        private bool _hasCenter;
        private bool _isSimActive;
        private bool _hasActiveWaterRenderer;
        private bool _hardwareSupported;
        private bool _resourcesReady;

        private float _simAccum;
        private float _waterDetectTimer = WaterDetectIntervalSec;
        private float _fallbackProbeTimer;
        private float _fallbackRefreshTimer = FallbackRefreshIntervalSec;

        private readonly List<Rigidbody> _fallbackBodies = new List<Rigidbody>(MaxFallbackCandidates);
        private readonly Dictionary<Transform, Vector3> _fallbackPrevPos = new Dictionary<Transform, Vector3>(MaxFallbackCandidates);
        private readonly List<Transform> _pruneKeys = new List<Transform>(MaxFallbackCandidates);

        public RenderTexture ActiveInteractTexture => _rtCurr;
        public Vector2 CurrentCenterXZ => _centerXZ;
        public bool IsSimulationActive => _isSimActive;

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

        public static void PushImpulse(Vector3 worldPos, float radiusM, float strength, float foamStrength = 0.65f, Vector3 velocity = default)
        {
            if (_pendingCount >= MaxImpulsesPerFrame)
                return;

            float horizSpeedSq = velocity.x * velocity.x + velocity.z * velocity.z;
            float mode = horizSpeedSq > 0.04f ? 1f : 0f;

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
            _pendingCount++;
        }

        public static void ResetSimulation()
        {
            _pendingCount = 0;
            if (_instance == null)
                return;

            _instance._fallbackPrevPos.Clear();
            _instance._simAccum = 0f;
            if (_instance._resourcesReady)
            {
                _instance.ClearAllRenderTextures();
                Shader.SetGlobalTexture(PropWaterInteractTex, _instance._rtCurr);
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
        /// 供编辑模式/离屏自检直接推进一帧模拟并绑定全局纹理（跳过低频水面探测器门控）。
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
            float stepDt = dt > 1e-4f ? Mathf.Min(dt, 0.05f) : FixedSimDt;

            SampleRegisteredInteractors(stepDt);
            StepSimulationInternal(targetCenter, true);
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
            PublishDisabledGlobals();
        }

        private void OnApplicationQuit()
        {
            _isQuitting = true;
            ReleaseResources();
            PublishDisabledGlobals();
        }

        private void OnDestroy()
        {
            ReleaseResources();
            if (_instance == this)
            {
                _instance = null;
                PublishDisabledGlobals();
            }
        }

        private void Update()
        {
            if (!Application.isPlaying)
                return;

            if (!GlobalEnabled)
            {
                SetInactiveState();
                return;
            }

            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            if (!_hardwareSupported)
            {
                SetInactiveState();
                return;
            }

            _waterDetectTimer += Time.unscaledDeltaTime;
            if (_waterDetectTimer >= WaterDetectIntervalSec)
            {
                _waterDetectTimer = 0f;
                _hasActiveWaterRenderer = DetectActiveWaterRenderer();
            }

            if (!_hasActiveWaterRenderer || !EnsureResources())
            {
                SetInactiveState();
                return;
            }

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (dt <= 1e-5f)
                return;

            UpdateFallbackProbes(dt);

            Vector2 targetCenter = ComputeCameraFocusCenterXZ();
            _simAccum += dt;
            if (_simAccum < FixedSimDt)
            {
                // 高帧率未达固定步长时保持全局绑定活跃
                PublishGlobals(1f);
                _isSimActive = true;
                return;
            }

            SampleRegisteredInteractors(_simAccum);

            int steps = 0;
            while (_simAccum >= FixedSimDt && steps < MaxSubstepsPerFrame)
            {
                _simAccum -= FixedSimDt;
                StepSimulationInternal(targetCenter, steps == 0);
                steps++;
            }

            _isSimActive = true;
        }

        private void SetInactiveState()
        {
            if (_isSimActive)
            {
                _isSimActive = false;
                _pendingCount = 0;
                PublishDisabledGlobals();
            }
            else
            {
                PublishDisabledGlobals();
            }
        }

        private bool EnsureResources()
        {
            if (_resourcesReady && _rtPrev != null && _rtCurr != null && _rtNext != null && _simMat != null)
                return true;

            if (!_hardwareSupported)
                return false;

            Shader shader = _simShader != null ? _simShader : Shader.Find(SimShaderName);
            if (shader == null || !shader.isSupported)
                return false;

            ReleaseResources();

            _simShader = shader;
            _rtPrev = CreateSimRT("WaterInteract_Prev");
            _rtCurr = CreateSimRT("WaterInteract_Curr");
            _rtNext = CreateSimRT("WaterInteract_Next");
            _simMat = new Material(_simShader)
            {
                name = "PlanetWaterInteractSim_RuntimeMat",
                hideFlags = HideFlags.DontSave
            };

            ClearAllRenderTextures();
            _resourcesReady = true;
            return true;
        }

        private static RenderTexture CreateSimRT(string rtName)
        {
            RenderTexture rt = new RenderTexture(SimResolution, SimResolution, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = rtName,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
                useMipMap = false,
                autoGenerateMips = false,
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

            DestroyRT(ref _rtPrev);
            DestroyRT(ref _rtCurr);
            DestroyRT(ref _rtNext);

            if (_simMat != null)
            {
                if (Application.isPlaying) Destroy(_simMat);
                else DestroyImmediate(_simMat);
                _simMat = null;
            }

            _simShader = null;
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

        private void StepSimulationInternal(Vector2 quantizedTargetCenter, bool injectImpulses)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            float texelWorldSize = safeArea / SimResolution;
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

            RenderTexture prevActive = RenderTexture.active;
            try
            {
                // Pass 0: 波动演化 + 平移重投影 + 中心差分梯度 + 尾迹白沫扩散衰减
                _simMat.SetTexture(PropPrevHeightTex, _rtPrev);
                _simMat.SetTexture(PropCurrHeightTex, _rtCurr);
                _simMat.SetVector(PropShiftUV, new Vector4(shiftUV.x, shiftUV.y, 0f, 0f));
                _simMat.SetVector(PropTexelSize, new Vector4(1f / SimResolution, 1f / SimResolution, SimResolution, SimResolution));
                _simMat.SetVector(PropAreaParams, new Vector4(_centerXZ.x, _centerXZ.y, safeArea, texelWorldSize));
                _simMat.SetFloat(PropDamping, Mathf.Clamp(Damping, 0.90f, 0.996f));
                _simMat.SetFloat(PropFoamDecay, Mathf.Clamp(FoamDecay, 0.85f, 0.995f));
                _simMat.SetFloat(PropGradScale, 0.5f / texelWorldSize);

                // 目标 _rtNext 与源 _rtCurr/_rtPrev 完全分离
                Graphics.Blit(_rtCurr, _rtNext, _simMat, 0);

                // 轮转三缓冲: oldCurr -> prev, oldNext -> curr, oldPrev -> next (scratch)
                RenderTexture oldPrev = _rtPrev;
                _rtPrev = _rtCurr;
                _rtCurr = _rtNext;
                _rtNext = oldPrev;

                // Pass 1: 批量涉水扰动注入 (读 _rtCurr 写到独立 _rtNext，随后交换)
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
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            PublishGlobals(1f);
        }

        private void PublishGlobals(float activeFlag)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            Shader.SetGlobalTexture(PropWaterInteractTex, _rtCurr);
            Shader.SetGlobalVector(PropWaterInteractArea, new Vector4(_centerXZ.x, _centerXZ.y, 1f / safeArea, activeFlag));
            Shader.SetGlobalVector(PropWaterInteractParams, new Vector4(DispHeightM, NormalStrength, FoamStrength, 0f));
        }

        private static void PublishDisabledGlobals()
        {
            Shader.SetGlobalVector(PropWaterInteractArea, new Vector4(0f, 0f, 1f / DefaultAreaSize, 0f));
            Shader.SetGlobalTexture(PropWaterInteractTex, null);
        }

        private Vector2 QuantizeCenter(Vector2 rawCenterXZ)
        {
            float safeArea = Mathf.Max(AreaSize, 4f);
            float texelWorldSize = safeArea / SimResolution;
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
                    t = Mathf.Min(t, 36f);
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
            _fallbackRefreshTimer += dt;
            if (_fallbackRefreshTimer >= FallbackRefreshIntervalSec)
            {
                _fallbackRefreshTimer = 0f;
                RefreshFallbackCandidates();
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
                if (horizSpeed < 0.25f || horizSpeed > 30f)
                    continue;

                float speed01 = Mathf.Clamp01(horizSpeed / 4.0f);
                PushImpulse(
                    new Vector3(pos.x, WaterLevelY, pos.z),
                    1.25f,
                    Mathf.Lerp(0.18f, 0.50f, speed01),
                    Mathf.Lerp(0.20f, 0.60f, speed01),
                    vel);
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
                // 已有显式 TerrainWaterInteractor 的物体走主路径，不重复触发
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
