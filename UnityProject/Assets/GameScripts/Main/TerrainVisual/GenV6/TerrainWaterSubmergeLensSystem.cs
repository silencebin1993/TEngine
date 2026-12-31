using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 半水 / 水下镜头球面防水罩弯月面光学驱动器。
    /// 高空俯视游玩时自动关闭对应的 URP FullScreenPassRendererFeature（0 Blit / 0 GPU 耗时）；
    /// 仅当相机贴近或潜入水面（或被测试显式激活）时启用并推送全局光学参数。
    /// 使用单次缓存反射访问 URP RendererFeature，避免给 BinGames.TerrainVisual 添加额外 asmdef 依赖。
    /// </summary>
    [DefaultExecutionOrder(25)]
    public sealed class TerrainWaterSubmergeLensSystem : MonoBehaviour
    {
        public const string FeatureName = "PlanetWaterSubmergeLens";

        private static readonly int PropLensParams = Shader.PropertyToID("_WaterLensParams");
        private static readonly int PropLensWaveParams = Shader.PropertyToID("_WaterLensWaveParams");
        private static readonly int PropLensTint = Shader.PropertyToID("_WaterLensTint");
        private static readonly int PropPlanetSphereParams = Shader.PropertyToID("_PlanetSphereParams");

        public static bool GlobalEnabled = true;
        public static float DomeRadiusM = 0.34f;
        public static float MeniscusThicknessM = 0.052f;
        public static float WaveAmpM = 0.085f;
        public static Color UnderwaterTint = new Color(0.04f, 0.22f, 0.26f, 1.0f);

        private static TerrainWaterSubmergeLensSystem _instance;
        private static bool _isQuitting;

        private static bool _overrideActive;
        private static bool _overrideEnabled;
        private static float _overrideWaterY = -0.45f;
        private static float _overrideTime = -1f;

        private object _cachedFeature;
        private MethodInfo _cachedSetActive;
        private RenderPipelineAsset _cachedPipeline;
        private bool _isFeatureActive;
        private bool _featureSearched;

        public static bool IsFeatureActive => _instance != null && _instance._isFeatureActive;

        public static TerrainWaterSubmergeLensSystem Instance => EnsureInstance();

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
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= HandleBeforeReload;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeReload;
        }

        private static void HandleBeforeReload()
        {
            _overrideActive = false;
            if (_instance != null)
            {
                _instance.SetFeatureEnabled(false);
            }
            PublishDisabledGlobals();
        }
#endif

        public static TerrainWaterSubmergeLensSystem EnsureInstance()
        {
            if (_instance != null) return _instance;
            if (_isQuitting) return null;

            var existing = FindFirstObjectByType<TerrainWaterSubmergeLensSystem>();
            if (existing != null)
            {
                _instance = existing;
                return _instance;
            }

            var go = new GameObject("TerrainWaterSubmergeLensSystem")
            {
                hideFlags = HideFlags.DontSave
            };
            if (Application.isPlaying)
            {
                DontDestroyOnLoad(go);
            }
            _instance = go.AddComponent<TerrainWaterSubmergeLensSystem>();
            return _instance;
        }

        /// <summary>
        /// 供离屏自检/特写实拍显式控制半水镜头状态与固定时间（测试结束务必传 enable=false 复原）。
        /// </summary>
        public static void SetOverrideForTest(bool enable, float waterLevelY = -0.45f, float fixedTime = -1f)
        {
            var sys = EnsureInstance();
            _overrideActive = enable;
            _overrideEnabled = enable;
            _overrideWaterY = waterLevelY;
            _overrideTime = fixedTime;

            if (sys == null) return;
            sys.EnsureFeatureCached();

            if (enable)
            {
                sys.PublishActiveGlobals(waterLevelY, fixedTime, 1.0f);
                sys.SetFeatureEnabled(true);
            }
            else
            {
                PublishDisabledGlobals();
                sys.SetFeatureEnabled(false);
            }
        }

        public static void ClearOverrideForTest()
        {
            _overrideActive = false;
            _overrideEnabled = false;
            if (_instance != null)
            {
                _instance.SetFeatureEnabled(false);
            }
            PublishDisabledGlobals();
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
            EnsureFeatureCached();
            SetFeatureEnabled(false);
            PublishDisabledGlobals();
        }

        private void OnDisable()
        {
            SetFeatureEnabled(false);
            PublishDisabledGlobals();
        }

        private void OnApplicationQuit()
        {
            _isQuitting = true;
            SetFeatureEnabled(false);
            PublishDisabledGlobals();
        }

        private void OnDestroy()
        {
            SetFeatureEnabled(false);
            if (_instance == this)
            {
                _instance = null;
                PublishDisabledGlobals();
            }
        }

        private void LateUpdate()
        {
            if (!Application.isPlaying && !_overrideActive)
                return;

            EnsureFeatureCached();

            if (_overrideActive)
            {
                if (_overrideEnabled)
                {
                    PublishActiveGlobals(_overrideWaterY, _overrideTime, 1.0f);
                    SetFeatureEnabled(true);
                }
                else
                {
                    PublishDisabledGlobals();
                    SetFeatureEnabled(false);
                }
                return;
            }

            if (!GlobalEnabled || !TerrainWaterInteractSystem.GlobalEnabled || TerrainWaterInteractSystem.ExternalSuspended)
            {
                if (_isFeatureActive)
                {
                    PublishDisabledGlobals();
                    SetFeatureEnabled(false);
                }
                return;
            }

            Camera cam = Camera.main;
            if (cam == null)
            {
                if (_isFeatureActive)
                {
                    PublishDisabledGlobals();
                    SetFeatureEnabled(false);
                }
                return;
            }

            float waterY = TerrainWaterInteractSystem.WaterLevelY;
            float camElev = cam.transform.position.y;
            Vector4 sphereParams = Shader.GetGlobalVector(PropPlanetSphereParams);
            if (sphereParams.w > 0.5f)
            {
                // 真 3D 球面模式：按球心径向海拔判定水位，严禁绕到南半球/背面时误触发水下青色滤镜
                var sphereCenter = new Vector3(sphereParams.x, sphereParams.y, sphereParams.z);
                camElev = Vector3.Distance(cam.transform.position, sphereCenter) - sphereParams.w;
            }

            float activeCeiling = waterY + DomeRadiusM + WaveAmpM + 0.35f;
            bool shouldEnable = camElev <= activeCeiling;

            if (!shouldEnable)
            {
                if (_isFeatureActive)
                {
                    PublishDisabledGlobals();
                    SetFeatureEnabled(false);
                }
                return;
            }

            float fadeW = Mathf.Clamp01((activeCeiling - camElev) / 0.25f);
            PublishActiveGlobals(waterY, -1f, fadeW);
            SetFeatureEnabled(true);
        }

        private void PublishActiveGlobals(float waterLevelY, float timeSec, float activeWeight)
        {
            Light sun = RenderSettings.sun;
            float dayGate = sun != null ? Mathf.Clamp01((-sun.transform.forward.y) * 6.0f) : 1.0f;

            Shader.SetGlobalVector(PropLensParams, new Vector4(waterLevelY, DomeRadiusM, MeniscusThicknessM, Mathf.Clamp01(activeWeight)));
            Shader.SetGlobalVector(PropLensWaveParams, new Vector4(WaveAmpM, timeSec, 1.0f, 1.0f));
            Shader.SetGlobalVector(PropLensTint, new Vector4(UnderwaterTint.r, UnderwaterTint.g, UnderwaterTint.b, Mathf.Max(0.10f, dayGate)));
        }

        private static void PublishDisabledGlobals()
        {
            Shader.SetGlobalVector(PropLensParams, Vector4.zero);
        }

        private void EnsureFeatureCached()
        {
            RenderPipelineAsset rp = GraphicsSettings.currentRenderPipeline;
            if (_featureSearched && _cachedPipeline == rp)
                return;

            _cachedPipeline = rp;
            _cachedFeature = null;
            _cachedSetActive = null;
            _featureSearched = true;

            if (rp == null)
                return;

            try
            {
                FieldInfo listField = rp.GetType().GetField("m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (listField == null)
                    return;

                var rendererList = listField.GetValue(rp) as Array;
                if (rendererList == null)
                    return;

                for (int i = 0; i < rendererList.Length; i++)
                {
                    object rData = rendererList.GetValue(i);
                    if (rData == null) continue;

                    PropertyInfo featProp = rData.GetType().GetProperty("rendererFeatures", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    var features = featProp?.GetValue(rData) as System.Collections.IEnumerable;
                    if (features == null) continue;

                    foreach (object feat in features)
                    {
                        if (feat == null) continue;
                        var obj = feat as UnityEngine.Object;
                        if (obj != null && obj.name == FeatureName)
                        {
                            _cachedFeature = feat;
                            _cachedSetActive = feat.GetType().GetMethod("SetActive", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null);
                            return;
                        }
                    }
                }
            }
            catch (Exception)
            {
                _cachedFeature = null;
                _cachedSetActive = null;
            }
        }

        private void SetFeatureEnabled(bool enable)
        {
            _isFeatureActive = enable && _cachedFeature != null;
            if (_cachedFeature != null && _cachedSetActive != null)
            {
                try
                {
                    _cachedSetActive.Invoke(_cachedFeature, new object[] { enable });
                }
                catch (Exception)
                {
                    _isFeatureActive = false;
                }
            }
        }
    }
}
