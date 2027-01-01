using System;
using System.Collections.Generic;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace GameLogic.Terrain
{
    /// <summary>
    /// GenV6 五档高度全尺度缩放与俯视角优化统一调度中枢（零 GC）：
    /// - 五档 ±8% 滞回状态机：T0(8~28m) / T1(28~85m) / T2(85~260m) / T3(260~680m) / T4(>680m)；
    /// - 相机四角射线求交地面紧致梯形（含 [-4m, +32m] 高程外扩 + >=16m 身后缓冲 + 水平射线防无穷钳制）；
    /// - 统一发布 <see cref="TerrainV6ZoomLodBus.Current"/> 与全局 Shader 参数 _TerrainZoomPixelFootprint / _TerrainZoomAltitudeAGL；
    /// - 30 帧滑动平均帧率自适应油门阀 [0.65, 1.0]；
    /// - 安全管控相机 ClearFlags（免天空盒）、requiresColorOption（高空省 OpaqueCopy）、renderShadows 与运行时阴影距，
    ///   且在退出 Play / OnDisable / Dispose / 域重载时 100% 恢复原值，严禁脏写磁盘 URP Asset。
    /// </summary>
    public sealed class TerrainV6ZoomLodController : IDisposable
    {
        // 五档基准边界（米）与 ±8% 滞回死区
        private const float Tier01BaseM = 28f;
        private const float Tier12BaseM = 85f;
        private const float Tier23BaseM = 260f;
        private const float Tier34BaseM = 680f;
        private const float HysteresisRatio = 0.08f;

        private const float FastZoomThresholdMps = 40f;
        private const float StaticPosThresholdSqr = 0.25f * 0.25f;
        private const float StaticRotThresholdDeg = 0.5f;
        private const float RearBufferMinM = 16f;
        private const float GroundMinRelY = -4f;
        private const float GroundMaxRelY = 32f;
        private const float RefFovDeg = 40f;
        private static readonly float RefHalfFovTan = Mathf.Tan(RefFovDeg * 0.5f * Mathf.Deg2Rad);

        // 30 帧滑动平均油门阀常量（仅在低于 50 FPS 时轻度介入，高于 69 FPS 即恢复，防 45m 流畅期误杀草海）
        private const int FrameRingSize = 30;
        private const float HighLoadMs = 20.0f;
        private const float LowLoadMs = 14.5f;
        private const float LowLoadRecoverDelaySec = 3.0f;
        private const float BudgetMinScale = 0.72f;
        private const float BudgetTargetThrottle = 0.85f;

        private static readonly int PropZoomPixelFootprint = Shader.PropertyToID("_TerrainZoomPixelFootprint");
        private static readonly int PropZoomAltitudeAgl = Shader.PropertyToID("_TerrainZoomAltitudeAGL");
        private static readonly int PropEcoTransitionFadeA = Shader.PropertyToID("_EcoTransitionFadeA");
        private static readonly int PropEcoTransitionFadeB = Shader.PropertyToID("_EcoTransitionFadeB");
        private static readonly int PropTerrainCurvatureParams = Shader.PropertyToID("_TerrainCurvatureParams");

        private static readonly List<TerrainV6ZoomLodController> ActiveControllers = new List<TerrainV6ZoomLodController>(4);

        private int _currentTier = -1;
        private bool _hasPrevPose;
        private float _prevAgl;
        private Vector3 _prevCamPos;
        private Quaternion _prevCamRot = Quaternion.identity;

        // 梯形视锥静止复用锚点（与锚点而非上一帧比较，防止微小位移累积漂移）
        private bool _hasQuadCache;
        private Vector3 _quadAnchorCamPos;
        private Quaternion _quadAnchorCamRot = Quaternion.identity;
        private float _quadAnchorFov;
        private float _quadAnchorOrtho;
        private float _quadAnchorGroundY;
        private Vector2 _cachedQuadMinXZ;
        private Vector2 _cachedQuadMaxXZ;
        private Vector2 _cachedC0, _cachedC1, _cachedC2, _cachedC3;
        private bool _cachedHasGroundFrustum;
        private bool _cachedDisableSkybox;

        // 30 帧滑动平均环缓冲
        private readonly float[] _frameDtRing = new float[FrameRingSize];
        private int _frameRingHead;
        private int _frameRingCount;
        private float _frameDtSum;
        private float _lowLoadAccumSec;
        private float _adaptiveBudgetScale = 1f;

        // 相机与 URP 原始状态保存（退出时 100% 恢复，绝不脏写磁盘资产）
        private Camera _boundCamera;
        private CameraClearFlags _origClearFlags;
        private Color _origBackgroundColor;
        private bool _hasSavedCameraFlags;
        private UniversalAdditionalCameraData _boundUacd;
        private CameraOverrideOption _origRequiresColorOption;
        private bool _origRenderShadows;
        private bool _hasSavedUacd;

        private static readonly Color DeepSpaceBgColor = new Color(0.010f, 0.018f, 0.036f, 1.0f);

        private static UniversalRenderPipelineAsset _savedUrpAsset;
        private static float _savedUrpShadowDistance;
        private static bool _hasSavedUrpShadowDistance;
        private bool _ownsUrpShadowOverride;

        private TerrainV6ZoomLodSnapshot _lastSnapshot;
        private bool _disposed;

        /// <summary>
        /// 真 3D 星球模式开关：开启后强制清零假曲率与 GroundToGlobe dither 溶解、隐藏 FarRing，
        /// 并仅在低空纯俯视关闭天空盒，高空自然过渡到深空底色。
        /// </summary>
        public bool IsTrueSphereMode { get; set; }

        public TerrainV6ZoomLodSnapshot CurrentSnapshot => _lastSnapshot;

        public TerrainV6ZoomLodController()
        {
            if (!ActiveControllers.Contains(this))
            {
                ActiveControllers.Add(this);
            }
        }

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
        private static void RegisterEditorSafetyHooks()
        {
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload -= HandleGlobalCleanup;
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += HandleGlobalCleanup;
            UnityEditor.EditorApplication.playModeStateChanged -= HandlePlayModeStateChanged;
            UnityEditor.EditorApplication.playModeStateChanged += HandlePlayModeStateChanged;
        }

        private static void HandlePlayModeStateChanged(UnityEditor.PlayModeStateChange state)
        {
            if (state == UnityEditor.PlayModeStateChange.ExitingPlayMode ||
                state == UnityEditor.PlayModeStateChange.EnteredEditMode)
            {
                HandleGlobalCleanup();
            }
        }
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void RegisterRuntimeQuitHook()
        {
            Application.quitting -= HandleGlobalCleanup;
            Application.quitting += HandleGlobalCleanup;
        }

        private static void HandleGlobalCleanup()
        {
            for (int i = ActiveControllers.Count - 1; i >= 0; i--)
            {
                ActiveControllers[i]?.Restore();
            }
            ForceRestoreStaticUrpShadowDistance();
            TerrainV6ZoomLodBus.Reset();
            Shader.SetGlobalFloat(PropZoomPixelFootprint, 0f);
            Shader.SetGlobalFloat(PropZoomAltitudeAgl, 0f);
            ResetTransitionShaderGlobals();
        }

        /// <summary>
        /// 每帧驱动：计算五档滞回状态、地面梯形视锥与自适应油门阀，并发布至 <see cref="TerrainV6ZoomLodBus.Current"/>。
        /// </summary>
        public TerrainV6ZoomLodSnapshot UpdateForCamera(
            Camera cam,
            Vector3 focusWorldPos,
            float focusGroundY,
            float deltaTime,
            Vector3 viewOriginOffset = default,
            bool isTeleport = false,
            bool applyCameraOverrides = true)
        {
            if (_disposed || cam == null)
            {
                TerrainV6ZoomLodBus.Reset();
                _lastSnapshot = default;
                return _lastSnapshot;
            }

            CaptureCameraOriginalsIfNeeded(cam);

            Transform camTr = cam.transform;
            Vector3 camScenePos = camTr.position;
            Vector3 camWorldPos = camScenePos - viewOriginOffset;
            Quaternion camRot = camTr.rotation;
            Vector3 camFwd = camTr.forward;
            float pitchDeg = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(-camFwd.y, -1f, 1f)) * Mathf.Rad2Deg, 0f, 90f);

            // 1. 统一等效 AGL 与中心像素覆地宽度（兼容透视、正交与旧战役固定 145.9m 缩 FOV 望远镜模式）
            float rawAgl = Mathf.Max(0.5f, camWorldPos.y - focusGroundY);
            float distToFocus = Mathf.Max(1f, Vector3.Distance(camWorldPos, focusWorldPos));
            float halfViewH;
            float effectiveAgl;
            if (cam.orthographic)
            {
                halfViewH = Mathf.Max(0.5f, cam.orthographicSize);
                float sinPitch = Mathf.Clamp(Mathf.Sin(pitchDeg * Mathf.Deg2Rad), 0.2f, 1f);
                effectiveAgl = Mathf.Max(0.5f, (halfViewH / RefHalfFovTan) * sinPitch);
            }
            else
            {
                float tanHalfFov = Mathf.Tan(Mathf.Clamp(cam.fieldOfView, 1f, 150f) * 0.5f * Mathf.Deg2Rad);
                halfViewH = distToFocus * tanHalfFov;
                if (cam.fieldOfView < 34f)
                {
                    effectiveAgl = Mathf.Max(0.5f, rawAgl * (tanHalfFov / RefHalfFovTan));
                }
                else
                {
                    effectiveAgl = rawAgl;
                }
            }

            float pixelFootprint = (2f * halfViewH) / Mathf.Max(1, cam.pixelHeight);

            // 2. 垂直缩放速度与相机静止检测（瞬移机位时清零速度，避免误触高速缩放冻结）
            float safeDt = deltaTime > 1e-4f ? Mathf.Min(deltaTime, 0.25f) : (1f / 60f);
            bool poseJump = isTeleport || !_hasPrevPose || (camWorldPos - _prevCamPos).sqrMagnitude > 50f * 50f;
            float verticalSpeedMps = poseJump ? 0f : (effectiveAgl - _prevAgl) / safeDt;
            bool isFastZooming = !poseJump && Mathf.Abs(verticalSpeedMps) > FastZoomThresholdMps;

            bool frameStatic = !poseJump &&
                               (camWorldPos - _prevCamPos).sqrMagnitude < StaticPosThresholdSqr &&
                               Quaternion.Angle(camRot, _prevCamRot) < StaticRotThresholdDeg;
            bool anchorStatic = _hasQuadCache &&
                                !poseJump &&
                                (camWorldPos - _quadAnchorCamPos).sqrMagnitude < StaticPosThresholdSqr &&
                                Quaternion.Angle(camRot, _quadAnchorCamRot) < StaticRotThresholdDeg &&
                                Mathf.Abs(cam.fieldOfView - _quadAnchorFov) < 0.05f &&
                                Mathf.Abs(cam.orthographicSize - _quadAnchorOrtho) < 0.05f &&
                                Mathf.Abs(focusGroundY - _quadAnchorGroundY) < 0.5f;
            bool isCameraStatic = frameStatic && anchorStatic;

            _hasPrevPose = true;
            _prevAgl = effectiveAgl;
            _prevCamPos = camWorldPos;
            _prevCamRot = camRot;

            // 3. 五档 ±8% 滞回状态机
            int tier = EvaluateTierWithHysteresis(effectiveAgl, isTeleport);
            _currentTier = tier;

            // 4. 地面梯形视锥与天空盒可见性（静止时直接复用缓存）
            if (!anchorStatic)
            {
                ComputeGroundFrustumAndSky(
                    cam,
                    camWorldPos,
                    viewOriginOffset,
                    focusGroundY,
                    effectiveAgl,
                    tier,
                    IsTrueSphereMode,
                    out _cachedHasGroundFrustum,
                    out _cachedQuadMinXZ,
                    out _cachedQuadMaxXZ,
                    out _cachedC0,
                    out _cachedC1,
                    out _cachedC2,
                    out _cachedC3,
                    out _cachedDisableSkybox);

                _hasQuadCache = true;
                _quadAnchorCamPos = camWorldPos;
                _quadAnchorCamRot = camRot;
                _quadAnchorFov = cam.fieldOfView;
                _quadAnchorOrtho = cam.orthographicSize;
                _quadAnchorGroundY = focusGroundY;
            }
            else
            {
                // 仅更新 Tier 门限对天空盒的约束
                if (IsTrueSphereMode ? (effectiveAgl >= 160f) : (tier >= 3))
                {
                    _cachedDisableSkybox = false;
                }
            }

            // 5. 30 帧滑动平均自适应帧率油门阀
            UpdateAdaptiveBudget(deltaTime);

            // 6. 组装零 GC 连续平滑快照（全元素起止高度均从运行期配置读取并做安全防除零夹紧）
            TerrainSeamlessRuntimeConfig rawCfg = TerrainSeamlessRuntimeConfig.Current;
            if (!rawCfg.IsInitialized)
            {
                rawCfg = TerrainSeamlessRuntimeConfig.Default;
            }
            SanitizeRange(rawCfg.GrassFadeStartAglM, rawCfg.GrassFadeEndAglM, 42f, 110f, out float grassStartM, out float grassEndM);
            SanitizeRange(rawCfg.AquaticFadeStartAglM, rawCfg.AquaticFadeEndAglM, 40f, 85f, out float aquaticStartM, out float aquaticEndM);
            SanitizeRange(rawCfg.MinorPropFadeStartAglM, rawCfg.MinorPropFadeEndAglM, 55f, 125f, out float minorStartM, out float minorEndM);
            SanitizeRange(rawCfg.TreeImpostorStartAglM, rawCfg.TreeImpostorEndAglM, 80f, 130f, out float treeImpStartM, out float treeImpEndM);
            SanitizeRange(rawCfg.TreeFadeStartAglM, rawCfg.TreeFadeEndAglM, 160f, 320f, out float treeFadeStartM, out float treeFadeEndM);
            SanitizeRange(rawCfg.MajorPropFadeStartAglM, rawCfg.MajorPropFadeEndAglM, 200f, 380f, out float majorStartM, out float majorEndM);
            SanitizeRange(rawCfg.WaterFarBlendStartAglM, rawCfg.WaterFarBlendEndAglM, 65f, 150f, out float waterStartM, out float waterEndM);
            SanitizeRange(rawCfg.PlanetCurvatureStartAglM, rawCfg.PlanetCurvatureFullAglM, 95f, 460f, out float curvStartM, out float curvFullM);
            SanitizeRange(rawCfg.GroundToGlobeBlendStartAglM, rawCfg.GroundToGlobeBlendEndAglM, 280f, 540f, out float g2gStartM, out float g2gEndM);
            float curvRadiusM = (!float.IsNaN(rawCfg.PlanetCurvatureRadiusM) && !float.IsInfinity(rawCfg.PlanetCurvatureRadiusM) && rawCfg.PlanetCurvatureRadiusM > 1f)
                ? Mathf.Max(120f, rawCfg.PlanetCurvatureRadiusM)
                : 420f;

            float grassDensityScale = 1f - SmoothStep01(grassStartM, grassEndM, effectiveAgl);
            bool grassDisabled = effectiveAgl >= (grassEndM + 8f) || grassDensityScale <= 0.002f;
            float aquaticFade01 = 1f - SmoothStep01(aquaticStartM, aquaticEndM, effectiveAgl);
            bool aquaticDisabled = aquaticFade01 <= 0.005f;
            float minorPropFade01 = 1f - SmoothStep01(minorStartM, minorEndM, effectiveAgl);
            bool hideMinorProps = minorPropFade01 <= 0.005f;
            float treeImpostorBlend01 = SmoothStep01(treeImpStartM, treeImpEndM, effectiveAgl);
            bool useTreeImpostor = treeImpostorBlend01 > 0.01f;
            float treeFinalFade01 = 1f - SmoothStep01(treeFadeStartM, treeFadeEndM, effectiveAgl);
            bool hideAllTrees = treeFinalFade01 <= 0.005f;
            float majorPropFade01 = 1f - SmoothStep01(majorStartM, majorEndM, effectiveAgl);
            bool hideAllEcoProps = majorPropFade01 <= 0.005f && hideAllTrees && hideMinorProps;
            float waterFarBlend01 = SmoothStep01(waterStartM, waterEndM, effectiveAgl);
            // 未完全过渡到远景柔和水面前绝不关闭 OpaqueCopy，防黑屏断档
            bool waterOpaqueCopyEnabled = waterFarBlend01 < 0.995f;
            float ambientFxFade01 = 1f - SmoothStep01(35f, 75f, effectiveAgl);
            float curvatureWeight01 = IsTrueSphereMode ? 0f : SmoothStep01(curvStartM, curvFullM, effectiveAgl);
            float groundToGlobeBlend01 = IsTrueSphereMode ? 0f : SmoothStep01(g2gStartM, g2gEndM, effectiveAgl);
            bool hideFarRing = IsTrueSphereMode || (pitchDeg >= 68f && effectiveAgl < 95f && tier < 2);

            int waterTier = tier == 0 ? 0 : ((tier == 1 && effectiveAgl < 65f) ? 1 : 2);
            float shadowDist = tier == 0 ? 100f : (tier == 1 ? 135f : 0f);
            int lod0Cheb = tier == 0 ? 2 : (tier == 1 ? 1 : 0);

            var snap = new TerrainV6ZoomLodSnapshot
            {
                IsValid = true,
                Tier = tier,
                AltitudeAGL = effectiveAgl,
                PixelFootprint = pixelFootprint,
                VerticalSpeedMps = verticalSpeedMps,
                IsFastZooming = isFastZooming,
                IsCameraStatic = isCameraStatic,
                PitchDeg = pitchDeg,
                HasGroundFrustum = _cachedHasGroundFrustum,
                QuadMinXZ = _cachedQuadMinXZ,
                QuadMaxXZ = _cachedQuadMaxXZ,
                QuadC0 = _cachedC0,
                QuadC1 = _cachedC1,
                QuadC2 = _cachedC2,
                QuadC3 = _cachedC3,
                GrassDensityScale = grassDensityScale,
                GrassDisabled = grassDisabled,
                AquaticDisabled = aquaticDisabled,
                TrampleSuspended = effectiveAgl >= 55f,
                WaterComputeTier = waterTier,
                WaterOpaqueCopyEnabled = waterOpaqueCopyEnabled,
                HideMinorProps = hideMinorProps,
                UseTreeImpostor = useTreeImpostor,
                HideAllTrees = hideAllTrees,
                HideAllEcoProps = hideAllEcoProps,
                ShadowDistanceOverride = shadowDist,
                DynamicLod0Cheb = lod0Cheb,
                DisableSkybox = _cachedDisableSkybox,
                HideFarRing = hideFarRing,
                AdaptiveBudgetScale = _adaptiveBudgetScale,
                AquaticFade01 = aquaticFade01,
                MinorPropFade01 = minorPropFade01,
                TreeImpostorBlend01 = treeImpostorBlend01,
                TreeFinalFade01 = treeFinalFade01,
                MajorPropFade01 = majorPropFade01,
                WaterFarBlend01 = waterFarBlend01,
                AmbientFxFade01 = ambientFxFade01,
                CurvatureWeight01 = curvatureWeight01,
                GroundToGlobeBlend01 = groundToGlobeBlend01,
                CurvatureAnchorWS = focusWorldPos,
            };

            _lastSnapshot = snap;
            TerrainV6ZoomLodBus.Current = snap;
            TerrainV6ZoomLodBus.LastUpdatedFrame = Time.frameCount;

            // 7. 同步全局 Shader 参数与底层模拟挂起开关（只改 ZoomLod 原因位，避免与战略图/轨道视角互踩）
            Shader.SetGlobalFloat(PropZoomPixelFootprint, snap.PixelFootprint);
            Shader.SetGlobalFloat(PropZoomAltitudeAgl, snap.AltitudeAGL);
            Shader.SetGlobalVector(PropEcoTransitionFadeA, new Vector4(snap.AquaticFade01, snap.MinorPropFade01, snap.TreeImpostorBlend01, snap.TreeFinalFade01));
            Shader.SetGlobalVector(PropEcoTransitionFadeB, new Vector4(snap.MajorPropFade01, snap.WaterFarBlend01, snap.GroundToGlobeBlend01, 1.0f));
            Shader.SetGlobalVector(PropTerrainCurvatureParams, new Vector4(snap.CurvatureAnchorWS.x, snap.CurvatureAnchorWS.z, snap.CurvatureWeight01, curvRadiusM));

            TerrainGrassTrampleSystem.SetExternalSuspended(TerrainSuspendReason.ZoomLod, snap.TrampleSuspended);
            TerrainWaterInteractSystem.SetExternalSuspended(TerrainSuspendReason.ZoomLod, snap.WaterComputeTier >= 2);

            if (applyCameraOverrides)
            {
                ApplyCameraOverrides(cam);
            }

            return snap;
        }

        /// <summary>
        /// 在 Atmosphere.ApplyToScene 之后应用相机覆写（免天空盒、高空关 OpaqueCopy 与阴影、Play 模式收紧阴影距），
        /// 防止 Atmosphere.ApplyToScene 将 clearFlags 改回 Skybox。
        /// </summary>
        public void ApplyCameraOverrides(Camera cam)
        {
            if (_disposed || cam == null || !_lastSnapshot.IsValid)
            {
                return;
            }

            CaptureCameraOriginalsIfNeeded(cam);

            // 免天空盒（低空俯视省去 ProceduralSky FBM；真球模式高空平滑切至深空底色）
            if (IsTrueSphereMode && _lastSnapshot.AltitudeAGL >= 380f)
            {
                if (cam.clearFlags != CameraClearFlags.SolidColor)
                {
                    cam.clearFlags = CameraClearFlags.SolidColor;
                }
                float spaceT = SmoothStep01(380f, 880f, _lastSnapshot.AltitudeAGL);
                Color wantBg = Color.Lerp(_origBackgroundColor, DeepSpaceBgColor, spaceT);
                cam.backgroundColor = wantBg;
            }
            else
            {
                CameraClearFlags wantClear = _lastSnapshot.DisableSkybox ? CameraClearFlags.SolidColor : _origClearFlags;
                if (cam.clearFlags != wantClear)
                {
                    cam.clearFlags = wantClear;
                }
                if (IsTrueSphereMode && cam.backgroundColor != _origBackgroundColor)
                {
                    cam.backgroundColor = _origBackgroundColor;
                }
            }

            if (_boundUacd != null)
            {
                CameraOverrideOption wantColorOpt = _lastSnapshot.WaterOpaqueCopyEnabled
                    ? _origRequiresColorOption
                    : CameraOverrideOption.Off;
                if (_boundUacd.requiresColorOption != wantColorOpt)
                {
                    _boundUacd.requiresColorOption = wantColorOpt;
                }

                bool wantShadows = _lastSnapshot.ShadowDistanceOverride > 0.5f && _origRenderShadows;
                if (_boundUacd.renderShadows != wantShadows)
                {
                    _boundUacd.renderShadows = wantShadows;
                }
            }

            // 仅在 Play 模式动态收紧运行时阴影距离（静态共享首次磁盘原值，杜绝多实例覆盖原值，退出/域重载 100% 恢复）
            if (Application.isPlaying && _lastSnapshot.ShadowDistanceOverride > 0.5f)
            {
                if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset urp)
                {
                    if (!_hasSavedUrpShadowDistance || _savedUrpAsset != urp)
                    {
                        ForceRestoreStaticUrpShadowDistance();
                        _savedUrpAsset = urp;
                        _savedUrpShadowDistance = urp.shadowDistance;
                        _hasSavedUrpShadowDistance = true;
                    }
                    _ownsUrpShadowOverride = true;
                    float wantDist = Mathf.Min(_savedUrpShadowDistance, _lastSnapshot.ShadowDistanceOverride);
                    if (Mathf.Abs(urp.shadowDistance - wantDist) > 0.5f)
                    {
                        urp.shadowDistance = wantDist;
                    }
                }
            }
            else if (_ownsUrpShadowOverride)
            {
                ReleaseUrpShadowOverride();
            }
        }

        /// <summary>无条件恢复全部相机、URP 运行时阴影距、全局 Shader 属性与模拟挂起状态。</summary>
        public void Restore()
        {
            if (_boundCamera != null && _hasSavedCameraFlags)
            {
                _boundCamera.clearFlags = _origClearFlags;
                _boundCamera.backgroundColor = _origBackgroundColor;
            }
            if (_boundUacd != null && _hasSavedUacd)
            {
                _boundUacd.requiresColorOption = _origRequiresColorOption;
                _boundUacd.renderShadows = _origRenderShadows;
            }
            _boundCamera = null;
            _boundUacd = null;
            _hasSavedCameraFlags = false;
            _hasSavedUacd = false;

            ReleaseUrpShadowOverride();

            TerrainGrassTrampleSystem.SetExternalSuspended(TerrainSuspendReason.ZoomLod, false);
            TerrainWaterInteractSystem.SetExternalSuspended(TerrainSuspendReason.ZoomLod, false);

            Shader.SetGlobalFloat(PropZoomPixelFootprint, 0f);
            Shader.SetGlobalFloat(PropZoomAltitudeAgl, 0f);
            ResetTransitionShaderGlobals();

            TerrainV6ZoomLodBus.Reset();
            _lastSnapshot = default;
            _currentTier = -1;
            _hasPrevPose = false;
            _hasQuadCache = false;
            ResetAdaptiveBudget();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Restore();
            ActiveControllers.Remove(this);
        }

        private void ReleaseUrpShadowOverride()
        {
            _ownsUrpShadowOverride = false;
            for (int i = 0; i < ActiveControllers.Count; i++)
            {
                TerrainV6ZoomLodController other = ActiveControllers[i];
                if (other != null && !other._disposed && other._ownsUrpShadowOverride)
                {
                    return;
                }
            }
            ForceRestoreStaticUrpShadowDistance();
        }

        private static void ForceRestoreStaticUrpShadowDistance()
        {
            if (_hasSavedUrpShadowDistance && _savedUrpAsset != null)
            {
                _savedUrpAsset.shadowDistance = _savedUrpShadowDistance;
            }
            _savedUrpAsset = null;
            _hasSavedUrpShadowDistance = false;
        }

        private void CaptureCameraOriginalsIfNeeded(Camera cam)
        {
            if (_boundCamera == cam && _hasSavedCameraFlags)
            {
                return;
            }
            if (_boundCamera != null && _boundCamera != cam)
            {
                if (_hasSavedCameraFlags)
                {
                    _boundCamera.clearFlags = _origClearFlags;
                    _boundCamera.backgroundColor = _origBackgroundColor;
                }
                if (_boundUacd != null && _hasSavedUacd)
                {
                    _boundUacd.requiresColorOption = _origRequiresColorOption;
                    _boundUacd.renderShadows = _origRenderShadows;
                }
            }

            _boundCamera = cam;
            _origClearFlags = cam.clearFlags;
            _origBackgroundColor = cam.backgroundColor;
            _hasSavedCameraFlags = true;

            _boundUacd = cam.GetUniversalAdditionalCameraData();
            if (_boundUacd != null)
            {
                _origRequiresColorOption = _boundUacd.requiresColorOption;
                _origRenderShadows = _boundUacd.renderShadows;
                _hasSavedUacd = true;
            }
            else
            {
                _hasSavedUacd = false;
            }
        }

        private int EvaluateTierWithHysteresis(float agl, bool forceImmediate)
        {
            if (_currentTier < 0 || forceImmediate)
            {
                if (agl < Tier01BaseM) return 0;
                if (agl < Tier12BaseM) return 1;
                if (agl < Tier23BaseM) return 2;
                if (agl < Tier34BaseM) return 3;
                return 4;
            }

            int tier = _currentTier;
            // 支持单帧大幅跳跃连续升/降多档，边界处严格应用 ±8% 滞回死区
            while (tier < 4)
            {
                float upLimit = TierUpThreshold(tier);
                if (agl > upLimit) tier++;
                else break;
            }
            while (tier > 0)
            {
                float downLimit = TierDownThreshold(tier);
                if (agl < downLimit) tier--;
                else break;
            }
            return tier;
        }

        private static float TierUpThreshold(int fromTier)
        {
            float baseM = fromTier == 0 ? Tier01BaseM
                : fromTier == 1 ? Tier12BaseM
                : fromTier == 2 ? Tier23BaseM
                : Tier34BaseM;
            return baseM * (1f + HysteresisRatio);
        }

        private static float TierDownThreshold(int fromTier)
        {
            float baseM = fromTier == 1 ? Tier01BaseM
                : fromTier == 2 ? Tier12BaseM
                : fromTier == 3 ? Tier23BaseM
                : Tier34BaseM;
            return baseM * (1f - HysteresisRatio);
        }

        private static void ComputeGroundFrustumAndSky(
            Camera cam,
            Vector3 camWorldPos,
            Vector3 viewOriginOffset,
            float focusGroundY,
            float effectiveAgl,
            int tier,
            bool isTrueSphereMode,
            out bool hasFrustum,
            out Vector2 minXZ,
            out Vector2 maxXZ,
            out Vector2 c0,
            out Vector2 c1,
            out Vector2 c2,
            out Vector2 c3,
            out bool disableSkybox)
        {
            Ray rBL = cam.ViewportPointToRay(new Vector3(0f, 0f, 0f));
            Ray rBR = cam.ViewportPointToRay(new Vector3(1f, 0f, 0f));
            Ray rTR = cam.ViewportPointToRay(new Vector3(1f, 1f, 0f));
            Ray rTL = cam.ViewportPointToRay(new Vector3(0f, 1f, 0f));

            float maxTopRayY = Mathf.Max(rTL.direction.y, rTR.direction.y);
            disableSkybox = isTrueSphereMode
                ? (maxTopRayY < -0.02f && effectiveAgl < 160f)
                : (maxTopRayY < -0.02f && tier < 3);

            float maxRayDist = Mathf.Min(Mathf.Max(cam.farClipPlane, 120f), Mathf.Max(220f, effectiveAgl * 6.5f));
            float yLow = focusGroundY + GroundMinRelY;
            float yHigh = focusGroundY + GroundMaxRelY;

            // 近边（屏幕底部）可能命中高地（+32m）更靠近相机；远边（屏幕顶部）可能命中低谷（-4m）更远离相机
            Vector2 pBL = ProjectCornerRayToGround(rBL, viewOriginOffset, focusGroundY, yHigh, isNearEdge: true, maxRayDist);
            Vector2 pBR = ProjectCornerRayToGround(rBR, viewOriginOffset, focusGroundY, yHigh, isNearEdge: true, maxRayDist);
            Vector2 pTR = ProjectCornerRayToGround(rTR, viewOriginOffset, focusGroundY, yLow, isNearEdge: false, maxRayDist);
            Vector2 pTL = ProjectCornerRayToGround(rTL, viewOriginOffset, focusGroundY, yLow, isNearEdge: false, maxRayDist);

            // 沿相机水平右/前基向量外扩安全边距，严格保持凸梯形并保障身后 >= 16m 缓冲防回拉闪现
            Vector3 right3 = cam.transform.right;
            Vector2 rightXZ = new Vector2(right3.x, right3.z);
            if (rightXZ.sqrMagnitude < 1e-6f) rightXZ = Vector2.right;
            else rightXZ.Normalize();

            Vector2 nearMid = (pBL + pBR) * 0.5f;
            Vector2 farMid = (pTL + pTR) * 0.5f;
            Vector2 fwdXZ = farMid - nearMid;
            if (fwdXZ.sqrMagnitude < 1e-4f)
            {
                Vector3 upOrFwd = Mathf.Abs(cam.transform.forward.y) > 0.95f ? cam.transform.up : cam.transform.forward;
                fwdXZ = new Vector2(upOrFwd.x, upOrFwd.z);
            }
            if (fwdXZ.sqrMagnitude < 1e-6f) fwdXZ = Vector2.up;
            else fwdXZ.Normalize();

            float sidePad = Mathf.Clamp(16f + effectiveAgl * 0.08f, 16f, 48f);
            float rearPad = Mathf.Max(RearBufferMinM, sidePad);
            float farPad = sidePad;

            c0 = pBL - rightXZ * sidePad - fwdXZ * rearPad;
            c1 = pBR + rightXZ * sidePad - fwdXZ * rearPad;
            c2 = pTR + rightXZ * sidePad + fwdXZ * farPad;
            c3 = pTL - rightXZ * sidePad + fwdXZ * farPad;

            minXZ = new Vector2(
                Mathf.Min(Mathf.Min(c0.x, c1.x), Mathf.Min(c2.x, c3.x)),
                Mathf.Min(Mathf.Min(c0.y, c1.y), Mathf.Min(c2.y, c3.y)));
            maxXZ = new Vector2(
                Mathf.Max(Mathf.Max(c0.x, c1.x), Mathf.Max(c2.x, c3.x)),
                Mathf.Max(Mathf.Max(c0.y, c1.y), Mathf.Max(c2.y, c3.y)));

            bool finite = !float.IsNaN(minXZ.x) && !float.IsNaN(minXZ.y) &&
                          !float.IsInfinity(minXZ.x) && !float.IsInfinity(minXZ.y) &&
                          !float.IsNaN(maxXZ.x) && !float.IsNaN(maxXZ.y) &&
                          !float.IsInfinity(maxXZ.x) && !float.IsInfinity(maxXZ.y);
            hasFrustum = finite && (maxXZ.x - minXZ.x) > 1f && (maxXZ.y - minXZ.y) > 1f;
        }

        private static Vector2 ProjectCornerRayToGround(
            Ray ray,
            Vector3 viewOriginOffset,
            float focusGroundY,
            float altPlaneY,
            bool isNearEdge,
            float maxRayDist)
        {
            Vector3 originW = ray.origin - viewOriginOffset;
            Vector3 dir = ray.direction;
            float dy = dir.y;

            float t;
            if (dy < -0.03f)
            {
                float tFocus = (focusGroundY - originW.y) / dy;
                if (isNearEdge)
                {
                    float clampedHigh = Mathf.Min(originW.y - 1f, altPlaneY);
                    float tHigh = (clampedHigh - originW.y) / dy;
                    t = Mathf.Min(tFocus, tHigh);
                }
                else
                {
                    float tLow = (altPlaneY - originW.y) / dy;
                    t = Mathf.Max(tFocus, tLow);
                }
                t = Mathf.Clamp(t, 0.5f, maxRayDist);
                return new Vector2(originW.x + dir.x * t, originW.z + dir.z * t);
            }

            // 射线接近水平或朝上：安全沿水平方向钳制至 maxRayDist，严禁除零或飞向无穷
            Vector2 horiz = new Vector2(dir.x, dir.z);
            float hLen = horiz.magnitude;
            if (hLen > 1e-4f)
            {
                horiz /= hLen;
            }
            else
            {
                horiz = Vector2.up;
            }
            float clampDist = isNearEdge ? Mathf.Min(maxRayDist, 16f) : maxRayDist;
            return new Vector2(originW.x + horiz.x * clampDist, originW.z + horiz.y * clampDist);
        }

        private void UpdateAdaptiveBudget(float deltaTime)
        {
            if (!Application.isPlaying)
            {
                _adaptiveBudgetScale = 1f;
                return;
            }
            if (deltaTime <= 1e-5f || deltaTime > 0.5f)
            {
                return;
            }

            if (_frameRingCount == FrameRingSize)
            {
                _frameDtSum -= _frameDtRing[_frameRingHead];
            }
            else
            {
                _frameRingCount++;
            }
            _frameDtRing[_frameRingHead] = deltaTime;
            _frameDtSum += deltaTime;
            _frameRingHead = (_frameRingHead + 1) % FrameRingSize;

            if (_frameRingCount < 8)
            {
                return;
            }

            float avgMs = (_frameDtSum / _frameRingCount) * 1000f;
            if (avgMs > HighLoadMs)
            {
                _lowLoadAccumSec = 0f;
                float target = avgMs > 18f ? BudgetMinScale : BudgetTargetThrottle;
                _adaptiveBudgetScale = Mathf.MoveTowards(_adaptiveBudgetScale, target, 0.25f * deltaTime);
            }
            else if (avgMs < LowLoadMs)
            {
                _lowLoadAccumSec += deltaTime;
                if (_lowLoadAccumSec >= LowLoadRecoverDelaySec)
                {
                    _adaptiveBudgetScale = Mathf.MoveTowards(_adaptiveBudgetScale, 1f, 0.20f * deltaTime);
                }
            }
            else
            {
                _lowLoadAccumSec = 0f;
            }
            _adaptiveBudgetScale = Mathf.Clamp(_adaptiveBudgetScale, BudgetMinScale, 1f);
        }

        private void ResetAdaptiveBudget()
        {
            Array.Clear(_frameDtRing, 0, _frameDtRing.Length);
            _frameRingHead = 0;
            _frameRingCount = 0;
            _frameDtSum = 0f;
            _lowLoadAccumSec = 0f;
            _adaptiveBudgetScale = 1f;
        }

        private static void ResetTransitionShaderGlobals()
        {
            Shader.SetGlobalVector(PropEcoTransitionFadeA, new Vector4(1f, 1f, 0f, 1f));
            Shader.SetGlobalVector(PropEcoTransitionFadeB, new Vector4(1f, 0f, 0f, 1f));
            Shader.SetGlobalVector(PropTerrainCurvatureParams, new Vector4(0f, 0f, 0f, 420f));
        }

        private static void SanitizeRange(float rawStart, float rawEnd, float defStart, float defEnd, out float start, out float end)
        {
            bool badStart = float.IsNaN(rawStart) || float.IsInfinity(rawStart);
            bool badEnd = float.IsNaN(rawEnd) || float.IsInfinity(rawEnd);
            if (badStart || badEnd || rawEnd <= 0.001f)
            {
                start = defStart;
                end = defEnd;
                return;
            }
            start = Mathf.Max(0f, rawStart);
            end = Mathf.Max(start + 1.5f, rawEnd);
        }

        private static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = Mathf.Clamp01((x - edge0) / Mathf.Max(1e-4f, edge1 - edge0));
            return t * t * (3f - 2f * t);
        }
    }
}
