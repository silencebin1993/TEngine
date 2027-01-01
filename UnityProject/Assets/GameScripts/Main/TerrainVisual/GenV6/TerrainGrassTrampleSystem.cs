using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// GPU 持久多单位压草倒伏系统（256x256 ARGBHalf Ping-Pong）。
    /// 对齐 TerrainWaterInteractSystem 设计：零 GC、零新变体、休眠零 GPU 开销。
    /// 发布全局 Shader 属性：
    ///   - _GrassTrampleTex (R=压倒方向X, G=压倒方向Z, B=压倒弯折强度, A=压扁贴地强度)
    ///   - _GrassTrampleArea (xy=centerXZ, z=1/areaSize, w=activeFlag)
    ///   - _GrassTrampleParams (x=bendStrength, y=flattenStrength, z=0, w=0)
    /// </summary>
    [DefaultExecutionOrder(22)]
    public sealed class TerrainGrassTrampleSystem : MonoBehaviour
    {
        public const int SimResolution = 256;
        public const int MaxStampsPerFrame = 32;
        public const float DefaultAreaSize = 96f;
        public const float DefaultRecoverySeconds = 5.5f;

        private const string SimShaderName = "Hidden/BinGames/Terrain/PlanetGrassTrampleSim";

        private static readonly int PropGrassTrampleTex = Shader.PropertyToID("_GrassTrampleTex");
        private static readonly int PropGrassTrampleArea = Shader.PropertyToID("_GrassTrampleArea");
        private static readonly int PropGrassTrampleParams = Shader.PropertyToID("_GrassTrampleParams");

        private static readonly int PropPrevTrampleTex = Shader.PropertyToID("_PrevTrampleTex");
        private static readonly int PropShiftUV = Shader.PropertyToID("_ShiftUV");
        private static readonly int PropAreaParams = Shader.PropertyToID("_AreaParams");
        private static readonly int PropRecoveryDecay = Shader.PropertyToID("_RecoveryDecay");
        private static readonly int PropStampCount = Shader.PropertyToID("_StampCount");
        private static readonly int PropStampsPosRad = Shader.PropertyToID("_StampsPosRad");
        private static readonly int PropStampsDirFlat = Shader.PropertyToID("_StampsDirFlat");

        private static TerrainGrassTrampleSystem _instance;
        private static bool _isQuitting;
        private static readonly Vector4[] PendingPosRad = new Vector4[MaxStampsPerFrame];
        private static readonly Vector4[] PendingDirFlat = new Vector4[MaxStampsPerFrame];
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

        /// <summary>外部高空/穿云/战略地图挂起开关（true 时跳过 LateUpdate Blit，零 GPU 开销）。</summary>
        public static bool ExternalSuspended
        {
            get => _externalSuspendMask != TerrainSuspendReason.None;
            set => SetExternalSuspended(TerrainSuspendReason.LegacyExternal, value);
        }

        public float AreaSize { get; set; } = DefaultAreaSize;
        public float RecoverySeconds { get; set; } = DefaultRecoverySeconds;
        public float BendStrength { get; set; } = 1.0f;
        public float FlattenStrength { get; set; } = 0.72f;

        private RenderTexture _rtCurr;
        private RenderTexture _rtNext;
        private Material _simMat;
        private Shader _simShader;

        private Vector2 _centerXZ;
        private Vector2 _desiredFocusXZ;
        private bool _hasCenter;
        private bool _isSimActive;
        private bool _resourcesReady;
        private bool _hardwareSupported;
        private float _activeRemainSec;

        public RenderTexture ActiveTrampleTexture => _rtCurr;
        public Vector2 CurrentCenterXZ => _centerXZ;
        public bool IsSimulationActive => _isSimActive;

        public static TerrainGrassTrampleSystem Instance => EnsureInstance();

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

        public static TerrainGrassTrampleSystem EnsureInstance()
        {
            if (_instance != null) return _instance;
            if (_isQuitting) return null;

            TerrainGrassTrampleSystem existing = FindFirstObjectByType<TerrainGrassTrampleSystem>();
            if (existing != null)
            {
                _instance = existing;
                return _instance;
            }

            var go = new GameObject("TerrainGrassTrampleSystem")
            {
                hideFlags = HideFlags.DontSave
            };
            if (Application.isPlaying)
            {
                DontDestroyOnLoad(go);
            }
            _instance = go.AddComponent<TerrainGrassTrampleSystem>();
            return _instance;
        }

        /// <summary>向压草场压入一个单位/载具压痕（零 GC，上限 32/帧）。</summary>
        public static void PushTrample(Vector3 worldPos, float radiusM, Vector3 velocity, float strength = 1.0f, float flattenMult = 0.85f)
        {
            if (_pendingCount >= MaxStampsPerFrame) return;
            PendingPosRad[_pendingCount] = new Vector4(
                worldPos.x,
                worldPos.z,
                Mathf.Max(radiusM, 0.25f),
                Mathf.Clamp01(strength));
            PendingDirFlat[_pendingCount] = new Vector4(
                velocity.x,
                velocity.z,
                Mathf.Clamp(flattenMult, 0f, 1.5f),
                0f);
            _pendingCount++;
        }

        /// <summary>设置跟随焦点世界 XZ（供战役/预览镜头量化滚动窗口）。</summary>
        public void SetFocusWorldPos(Vector2 focusXZ)
        {
            _desiredFocusXZ = QuantizeCenter(focusXZ);
        }

        public static void ResetSimulation()
        {
            _pendingCount = 0;
            if (_instance != null)
            {
                _instance._activeRemainSec = 0f;
                _instance._isSimActive = false;
                _instance._hasCenter = false;
                if (_instance._resourcesReady)
                {
                    _instance.ClearAllRenderTextures();
                }
            }
            PublishDisabledGlobals();
        }

        /// <summary>供自检与离屏实拍在 EditMode 直接步进 GPU 模拟并绑定全局纹理。</summary>
        public void StepSimulationForTest(float dt, Vector2 centerXZ)
        {
            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            if (!_hardwareSupported || !EnsureResources())
            {
                _isSimActive = false;
                PublishDisabledGlobals();
                return;
            }

            float stepDt = dt > 1e-4f ? Mathf.Min(dt, 0.1f) : (1f / 60f);
            Vector2 qCenter = QuantizeCenter(centerXZ);
            _desiredFocusXZ = qCenter;
            if (_pendingCount > 0)
            {
                _activeRemainSec = Mathf.Max(RecoverySeconds, 0.5f) * 3.0f + 0.5f;
            }
            StepSimulationInternal(stepDt, qCenter);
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

        private void LateUpdate()
        {
            if (!Application.isPlaying) return;
            if (ExternalSuspended)
            {
                _pendingCount = 0;
                _activeRemainSec = 0f;
                if (_isSimActive)
                {
                    _isSimActive = false;
                    PublishDisabledGlobals();
                }
                return;
            }

            if (!GlobalEnabled)
            {
                _pendingCount = 0;
                _activeRemainSec = 0f;
                if (_isSimActive)
                {
                    _isSimActive = false;
                    PublishDisabledGlobals();
                }
                return;
            }

            if (_pendingCount > 0)
            {
                _activeRemainSec = Mathf.Max(RecoverySeconds, 0.5f) * 1.6f + 0.5f;
            }

            // 无残留且无新注入时自动休眠（0 GPU 开销）
            if (_activeRemainSec <= 0f)
            {
                if (_isSimActive)
                {
                    _isSimActive = false;
                    ClearAllRenderTextures();
                    PublishDisabledGlobals();
                }
                return;
            }

            _hardwareSupported = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf);
            if (!_hardwareSupported || !EnsureResources())
            {
                _pendingCount = 0;
                _isSimActive = false;
                PublishDisabledGlobals();
                return;
            }

            float dt = Mathf.Min(Time.deltaTime, 0.1f);
            if (dt <= 1e-5f) return;

            _activeRemainSec = Mathf.Max(0f, _activeRemainSec - dt);
            Vector2 targetCenter = _hasCenter ? _desiredFocusXZ : QuantizeCenter(_desiredFocusXZ);
            StepSimulationInternal(dt, targetCenter);
            _isSimActive = true;
        }

        private bool EnsureResources()
        {
            if (_resourcesReady && _rtCurr != null && _rtNext != null && _simMat != null)
                return true;

            if (!_hardwareSupported) return false;

            Shader shader = _simShader != null ? _simShader : Shader.Find(SimShaderName);
            if (shader == null || !shader.isSupported) return false;

            ReleaseResources();

            _simShader = shader;
            _rtCurr = CreateSimRT("GrassTrample_Curr");
            _rtNext = CreateSimRT("GrassTrample_Next");
            _simMat = new Material(_simShader)
            {
                name = "PlanetGrassTrampleSim_RuntimeMat",
                hideFlags = HideFlags.DontSave
            };

            ClearAllRenderTextures();
            _resourcesReady = true;
            return true;
        }

        private static RenderTexture CreateSimRT(string rtName)
        {
            var rt = new RenderTexture(SimResolution, SimResolution, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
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
                if (_rtCurr != null) { RenderTexture.active = _rtCurr; GL.Clear(false, true, Color.clear); }
                if (_rtNext != null) { RenderTexture.active = _rtNext; GL.Clear(false, true, Color.clear); }
            }
            finally
            {
                RenderTexture.active = prevActive;
            }
        }

        private void ReleaseResources()
        {
            _resourcesReady = false;
            _isSimActive = false;
            DestroyRT(ref _rtCurr);
            DestroyRT(ref _rtNext);
            if (_simMat != null)
            {
                if (Application.isPlaying) Destroy(_simMat);
                else DestroyImmediate(_simMat);
                _simMat = null;
            }
            _simShader = null;
        }

        private static void DestroyRT(ref RenderTexture rt)
        {
            if (rt == null) return;
            if (RenderTexture.active == rt) RenderTexture.active = null;
            rt.Release();
            if (Application.isPlaying) Destroy(rt);
            else DestroyImmediate(rt);
            rt = null;
        }

        private void StepSimulationInternal(float dt, Vector2 quantizedTargetCenter)
        {
            float safeArea = Mathf.Max(AreaSize, 8f);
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

            float decay = Mathf.Exp(-dt / Mathf.Max(RecoverySeconds, 0.25f));
            RenderTexture prevActive = RenderTexture.active;
            try
            {
                _simMat.SetTexture(PropPrevTrampleTex, _rtCurr);
                _simMat.SetVector(PropShiftUV, new Vector4(shiftUV.x, shiftUV.y, 0f, 0f));
                _simMat.SetVector(PropAreaParams, new Vector4(_centerXZ.x, _centerXZ.y, safeArea, texelWorldSize));
                _simMat.SetFloat(PropRecoveryDecay, decay);
                _simMat.SetInt(PropStampCount, _pendingCount);
                if (_pendingCount > 0)
                {
                    _simMat.SetVectorArray(PropStampsPosRad, PendingPosRad);
                    _simMat.SetVectorArray(PropStampsDirFlat, PendingDirFlat);
                }

                Graphics.Blit(_rtCurr, _rtNext, _simMat, 0);

                RenderTexture swap = _rtCurr;
                _rtCurr = _rtNext;
                _rtNext = swap;
                _pendingCount = 0;
            }
            finally
            {
                RenderTexture.active = prevActive;
            }

            PublishGlobals(1f);
        }

        private void PublishGlobals(float activeFlag)
        {
            float safeArea = Mathf.Max(AreaSize, 8f);
            Shader.SetGlobalTexture(PropGrassTrampleTex, _rtCurr);
            Shader.SetGlobalVector(PropGrassTrampleArea, new Vector4(_centerXZ.x, _centerXZ.y, 1f / safeArea, activeFlag));
            Shader.SetGlobalVector(PropGrassTrampleParams, new Vector4(BendStrength, FlattenStrength, 0f, 0f));
        }

        private static void PublishDisabledGlobals()
        {
            Shader.SetGlobalVector(PropGrassTrampleArea, new Vector4(0f, 0f, 1f / DefaultAreaSize, 0f));
            Shader.SetGlobalTexture(PropGrassTrampleTex, null);
        }

        private Vector2 QuantizeCenter(Vector2 rawCenterXZ)
        {
            float safeArea = Mathf.Max(AreaSize, 8f);
            float texelWorldSize = safeArea / SimResolution;
            float qx = Mathf.Round(rawCenterXZ.x / texelWorldSize) * texelWorldSize;
            float qz = Mathf.Round(rawCenterXZ.y / texelWorldSize) * texelWorldSize;
            return new Vector2(qx, qz);
        }
    }
}
