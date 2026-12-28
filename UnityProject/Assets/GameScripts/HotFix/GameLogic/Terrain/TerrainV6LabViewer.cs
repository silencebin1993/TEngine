using System;
using System.Collections.Generic;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace GameLogic.Terrain
{
    /// <summary>
    /// 地球新地形自由飞图验收场漫游组件（仅挂载于 TerrainLab.unity 开发验收场景）。
    /// 支持无战争迷雾自由飞行、切换种子、一键瞬移原野/废墟镇/自然湖泊与弯道、切换昼夜时刻、
    /// 对比正式高清贴图与白盒、以及开关低空风沙和贴合连续起伏地表的起点基地发光参照建筑。
    /// </summary>
    public sealed class TerrainV6LabViewer : MonoBehaviour
    {
        public const string DefaultEarthArtPackPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_artpack.asset";

        [Header("资源与场景绑定")]
        public PlanetArtPack EarthArtPack;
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
        private TerrainV6AmbientDust _ambientDust;
        private GameObject _runtimeRoot;
        private GameObject _terrainRoot;
        private GameObject _baseAnchorRoot;
        private GameObject _volumeGo;
        private VolumeProfile _volumeProfile;
        private readonly List<Material> _ownedMaterials = new List<Material>();
        private readonly List<AnchorPlacement> _anchorPlacements = new List<AnchorPlacement>(8);
        private Camera _cam;

        private int _seed;
        private string _seedInput = "";
        private float _timeOfDay01 = 0.72f; // 默认暖金黄昏长投影
        private bool _useFormalArt = true;
        private bool _showDust = true;
        private bool _showBaseAnchors = true;
        private bool _showUi = true;
        private bool _initialized;

        private Vector3 _town0Pos = new Vector3(68f, 0f, 12f);
        private Vector3 _town1Pos = new Vector3(-24f, 0f, 76f);
        private Vector3 _lakeCurvePos = new Vector3(0f, 0f, 18f);
        private Vector3 _lakeCurveCamOffset = new Vector3(-26f, 22f, -24f);
        private Vector3 _currentFocusPos = Vector3.zero;

        private float _yaw;
        private float _pitch;
        private float _smoothedFrame = 1f / 60f;
        private int _lastViewRadius = -1;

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

        /// <summary>向指定相机提交全部间接合批绘制桶（仅限编辑器离屏截图或自定义相机回调使用）。</summary>
        public void SubmitIndirectForCamera(Camera targetCamera)
        {
            _presenter?.Renderer.SubmitAllIndirectBuckets(targetCamera);
        }

        /// <summary>切换镜头预设：0=开局原野，1=荒漠废墟镇，2=丛林废墟镇，3=自然湖泊与弯道。</summary>
        public void FocusPreset(int presetIndex)
        {
            Vector3 lookAt;
            Vector3 camOffset;
            if (presetIndex == 1)
            {
                lookAt = _town0Pos;
                camOffset = new Vector3(-28f, 26f, -30f);
            }
            else if (presetIndex == 2)
            {
                lookAt = _town1Pos;
                camOffset = new Vector3(-34f, 30f, -36f);
            }
            else if (presetIndex == 3)
            {
                lookAt = _lakeCurvePos;
                camOffset = _lakeCurveCamOffset;
            }
            else
            {
                float h0 = SampleGroundHeight(0f, 0f);
                lookAt = new Vector3(0f, h0, 0f);
                camOffset = new Vector3(-34f, 28f, -38f);
            }

            lookAt.y = Mathf.Max(SampleGroundHeight(lookAt.x, lookAt.z), TerrainV6Const.DefaultWaterLevelY);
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
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true, SunLight);
                ApplyAtmosphereToScene();
                _ambientDust?.Follow(_currentFocusPos, GetDayFactor());
            }
        }

        private void EnsureVisualRig()
        {
            _cam = GetComponent<Camera>();
            if (_cam == null) _cam = Camera.main;
            if (_cam != null)
            {
                _cam.fieldOfView = 40f;
                _cam.nearClipPlane = 0.5f;
                _cam.farClipPlane = 650f;
                var uacd = _cam.GetUniversalAdditionalCameraData();
                if (uacd != null)
                {
                    uacd.renderPostProcessing = true;
                    uacd.renderShadows = true;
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
                SunLight.shadowStrength = 0.78f;
                SunLight.shadowBias = 0.03f;
                SunLight.shadowNormalBias = 0.35f;
                RenderSettings.sun = SunLight;
            }

#if UNITY_EDITOR
            if (EarthArtPack == null)
            {
                EarthArtPack = UnityEditor.AssetDatabase.LoadAssetAtPath<PlanetArtPack>(DefaultEarthArtPackPath);
            }
#endif

            if (_runtimeRoot == null)
            {
                _runtimeRoot = new GameObject("_TerrainV6LabRuntime");
            }

            if (_volumeGo == null)
            {
                _volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                _volumeProfile.name = "TerrainLab_VolumeProfile";
                var tm = _volumeProfile.Add<Tonemapping>(true);
                tm.mode.Override(TonemappingMode.ACES);
                var bloom = _volumeProfile.Add<Bloom>(true);
                bloom.threshold.Override(1.0f);
                bloom.intensity.Override(0.45f);

                _volumeGo = new GameObject("TerrainLab_GlobalVolume");
                _volumeGo.transform.SetParent(_runtimeRoot.transform, false);
                var vol = _volumeGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.sharedProfile = _volumeProfile;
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
            LocateSamplePoints();
            AlignBaseAnchorsToGround();

            if (resetCamera)
            {
                FocusPreset(0);
            }
            else
            {
                _currentFocusPos = ComputeCameraGroundFocus();
                _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, 0.016f, buildAllImmediate: true, SunLight);
                ApplyAtmosphereToScene();
                _ambientDust?.Follow(_currentFocusPos, GetDayFactor());
            }
        }

        private void LocateSamplePoints()
        {
            _town0Pos = new Vector3(68f, 0f, 12f);
            _town1Pos = new Vector3(-24f, 0f, 76f);
            _lakeCurvePos = new Vector3(-0.5f, 0f, 16.5f);
            _lakeCurveCamOffset = new Vector3(-26f, 22f, -24f);
            if (_context?.Source == null) return;

            TerrainV6MacroPlan plan = _context.Source.Plan;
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

            // 定位最佳“自然湖泊与弯道”观景点：在近中景水体区优先挑靠路弯且水面开阔的湖岸
            float bestScore = -1f;
            Vector3 bestPt = new Vector3(-0.5f, SampleGroundHeight(-0.5f, 16.5f), 16.5f);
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

                    // 向外沿湖岸找邻近弯道的视角锚点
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

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestPt = new Vector3(cx, Mathf.Max(SampleGroundHeight(cx, cz), TerrainV6Const.DefaultWaterLevelY), cz);
                    }
                }
            }
            _lakeCurvePos = bestPt;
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

            if (Input.GetMouseButton(1))
            {
                _yaw += Input.GetAxisRaw("Mouse X") * 2.2f;
                _pitch = Mathf.Clamp(_pitch - Input.GetAxisRaw("Mouse Y") * 2.2f, 8f, 84f);
                transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            }

            float speed = (Input.GetKey(KeyCode.LeftShift) ? 90f : 34f) * dt;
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

            Vector3 pos = transform.position + move * speed + transform.forward * (Input.mouseScrollDelta.y * 6.5f);
            float groundH = SampleGroundHeight(pos.x, pos.z);
            float minCamY = Mathf.Max(groundH, TerrainV6Const.DefaultWaterLevelY) + 2.5f;
            pos.y = Mathf.Clamp(pos.y, minCamY, 240f);
            transform.position = pos;

            _currentFocusPos = ComputeCameraGroundFocus();
            bool radiusChanged = ViewRadiusChunks != _lastViewRadius;
            if (radiusChanged) _lastViewRadius = ViewRadiusChunks;

            // Play 模式下 SyncWindow 内部已统一提交间接绘制桶，不要再挂 beginCameraRendering 重复提交
            _presenter.SyncWindow(_currentFocusPos, ViewRadiusChunks, _timeOfDay01, dt, buildAllImmediate: radiusChanged, SunLight);
            ApplyAtmosphereToScene();
            _ambientDust?.Follow(_currentFocusPos, GetDayFactor());
        }

        private float GetDayFactor()
        {
            float t = Mathf.Repeat(_timeOfDay01, 1f);
            return Mathf.Clamp01(Mathf.Sin(t * Mathf.PI));
        }

        private void ApplyAtmosphereToScene()
        {
            float t = Mathf.Repeat(_timeOfDay01, 1f);
            float dayFactor = GetDayFactor();
            float noonBlend = Mathf.Clamp01((dayFactor - 0.85f) / 0.15f);
            float twilightBand = Mathf.Clamp01(1f - Mathf.Abs(dayFactor - 0.77f) * 2.5f);

            // 太阳角度：夜晚保持冷月斜光，黄昏保持低仰角暖金长投影，正午适度抬高
            float elev = Mathf.Lerp(28f, Mathf.Lerp(31f, 52f, noonBlend), dayFactor);
            float azim = Mathf.Lerp(136f, 146f, t);

            Color nightSun = new Color(0.55f, 0.65f, 0.92f, 1f);
            Color duskSun = new Color(1.0f, 0.85f, 0.65f, 1f);
            Color noonSun = new Color(1.0f, 0.95f, 0.87f, 1f);
            Color daySun = Color.Lerp(noonSun, duskSun, Mathf.Max(twilightBand, 0.25f * (1f - noonBlend)));
            Color finalSun = Color.Lerp(nightSun, daySun, Mathf.SmoothStep(0f, 1f, dayFactor));
            float finalIntensity = Mathf.Lerp(0.42f, Mathf.Lerp(1.56f, 1.62f, noonBlend), dayFactor);

            if (SunLight != null)
            {
                SunLight.transform.rotation = Quaternion.Euler(elev, azim, 0f);
                SunLight.color = finalSun;
                SunLight.intensity = finalIntensity;
            }

            Color ambSky = Color.Lerp(new Color(0.16f, 0.21f, 0.30f), new Color(0.45f, 0.51f, 0.56f), dayFactor);
            Color ambEq = Color.Lerp(new Color(0.12f, 0.16f, 0.24f), new Color(0.50f, 0.44f, 0.36f), dayFactor);
            Color ambGnd = Color.Lerp(new Color(0.08f, 0.10f, 0.15f), new Color(0.24f, 0.20f, 0.16f), dayFactor);
            Color fogCol = Color.Lerp(new Color(0.10f, 0.14f, 0.22f, 1f), new Color(0.78f, 0.70f, 0.59f, 1f), dayFactor);

            if (_presenter != null)
            {
                var snap = _presenter.Atmosphere.CurrentSnapshot;
                if (snap.FogColor.a > 0.001f && dayFactor > 0.15f)
                {
                    fogCol = Color.Lerp(fogCol, snap.FogColor, 0.35f);
                }
            }

            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = ambSky;
            RenderSettings.ambientEquatorColor = ambEq;
            RenderSettings.ambientGroundColor = ambGnd;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = fogCol;
            RenderSettings.fogStartDistance = 135f;
            RenderSettings.fogEndDistance = 320f;

            if (_cam != null)
            {
                _cam.backgroundColor = fogCol;
            }

            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
            Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
        }

        /// <summary>从连续自然高度场实时采样精确渲染地表高度（对齐网格 OriginOffset.y，0 悬空 0 半埋）。</summary>
        private float SampleGroundHeight(float wx, float wz)
        {
            if (_context?.Source == null) return 0f;
            float offsetY = _presenter != null ? _presenter.Renderer.OriginOffset.y : -0.04f;
            return TerrainV6ContinuousField.SampleHeight(_context.Source.Plan, wx, wz) + offsetY;
        }

        /// <summary>沿相机视线迭代求交连续起伏地形高度，确保在山丘/谷地漫游时焦点始终准确。</summary>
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
            Shader lit = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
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

            GUILayout.BeginArea(new Rect(18, 18, 392, 512), _panelStyle);
            GUILayout.Label("地球新地形 · 自由飞图验收场", _titleStyle);
            GUILayout.Label("WASD 移动 · 右键转动视角 · 滚轮推拉 · Q/E 升降\nShift 加速 · 1~4 快速切机位 · 空格回起点 · Tab 隐藏面板", _labelStyle);
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("种子", _labelStyle, GUILayout.Width(36));
            _seedInput = GUILayout.TextField(_seedInput, GUILayout.Width(138));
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
            GUILayout.Label("一键飞到重点区域：", _labelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1 开局原野", _buttonStyle)) FocusPreset(0);
            if (GUILayout.Button("2 荒漠废墟镇", _buttonStyle)) FocusPreset(1);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("3 丛林废墟镇", _buttonStyle)) FocusPreset(2);
            if (GUILayout.Button("4 自然湖泊与弯道", _buttonStyle)) FocusPreset(3);
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            int totalMinutes = Mathf.RoundToInt(Mathf.Repeat(_timeOfDay01, 1f) * 1440f) % 1440;
            GUILayout.Label($"当前时刻：{totalMinutes / 60:00}:{totalMinutes % 60:00}", _labelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("暖金黄昏", _buttonStyle)) { _timeOfDay01 = 0.72f; ApplyAtmosphereToScene(); }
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
            GUILayout.Label($"显示视野范围：{ViewRadiusChunks} 圈", _labelStyle);
            ViewRadiusChunks = Mathf.RoundToInt(GUILayout.HorizontalSlider(ViewRadiusChunks, 3f, 6f));

            GUILayout.Space(6);
            float fx = _currentFocusPos.x;
            float fz = _currentFocusPos.z;
            ContinuousTerrainSample cs = _context != null
                ? TerrainV6ContinuousField.Sample(_context.Source.Plan, fx, fz)
                : default;
            float slopeDeg = Mathf.Atan(cs.SlopeGrade) * Mathf.Rad2Deg;
            string extraTag = cs.WaterDepth > 0.05f
                ? $"水深 {cs.WaterDepth:F2}m"
                : (cs.RoadMask > 0.35f ? "弯曲土路" : "自然地表");
            float fps = 1f / Mathf.Max(0.001f, _smoothedFrame);
            GUILayout.Label($"当前生态：{BiomeDisplayName(cs.DominantBiome)} | 坐标 ({fx:F0}, {fz:F0}) | {fps:F0} 帧/秒", _labelStyle);
            GUILayout.Label($"连续海拔：{cs.Height:F2}m · 坡度 {slopeDeg:F1}° · {extraTag}", _labelStyle);
            GUILayout.Label($"已加载 {ActiveChunkCount} 块地形 · 风化巨岩 {TrimCount} 块 · 废墟 {RuinCount} 组", _labelStyle);
            GUILayout.Label($"贴地印花 {DecalCount} 处 · 植物与散件 {ScatterCount} 处", _labelStyle);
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
                case BiomeIdV6.TemperateValley: return "温带草甸河谷";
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

            if (_volumeProfile != null)
            {
                SafeDestroy(_volumeProfile);
                _volumeProfile = null;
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
            if (_volumeGo != null)
            {
                SafeDestroy(_volumeGo);
                _volumeGo = null;
            }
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
