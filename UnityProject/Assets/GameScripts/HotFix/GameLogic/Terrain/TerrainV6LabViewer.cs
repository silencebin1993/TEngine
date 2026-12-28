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
    /// 支持无战争迷雾自由飞行、切换种子、一键瞬移原野与废墟镇、切换昼夜时刻、
    /// 对比正式高清贴图与白盒、以及开关低空风沙和起点基地发光参照建筑。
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

        private PlanetRuntimeContext _context;
        private TerrainV6WorldPresenter _presenter;
        private TerrainV6AmbientDust _ambientDust;
        private GameObject _runtimeRoot;
        private GameObject _terrainRoot;
        private GameObject _baseAnchorRoot;
        private GameObject _volumeGo;
        private VolumeProfile _volumeProfile;
        private readonly List<Material> _ownedMaterials = new List<Material>();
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

        /// <summary>切换镜头预设：0=开局原野，1=荒漠废墟镇，2=丛林废墟镇。</summary>
        public void FocusPreset(int presetIndex)
        {
            Vector3 lookAt;
            Vector3 camPos;
            if (presetIndex == 1)
            {
                lookAt = _town0Pos;
                camPos = _town0Pos + new Vector3(-28f, 26f, -30f);
            }
            else if (presetIndex == 2)
            {
                lookAt = _town1Pos;
                camPos = _town1Pos + new Vector3(-34f, 30f, -36f);
            }
            else
            {
                lookAt = Vector3.zero;
                camPos = new Vector3(-34f, 28f, -38f);
            }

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

            LocateSampleTowns();
            _presenter = new TerrainV6WorldPresenter(_context, _terrainRoot.transform, 256);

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

        private void LocateSampleTowns()
        {
            _town0Pos = new Vector3(68f, 0f, 12f);
            _town1Pos = new Vector3(-24f, 0f, 76f);
            if (_context?.Source == null) return;

            var lms = _context.Source.Plan.Landmarks;
            if (!lms.IsCreated) return;
            for (int i = 0; i < lms.Length; i++)
            {
                if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter)
                {
                    if (lms[i].ParentTownId == 0) _town0Pos = new Vector3(lms[i].OriginX, 0f, lms[i].OriginY);
                    else if (lms[i].ParentTownId == 1) _town1Pos = new Vector3(lms[i].OriginX, 0f, lms[i].OriginY);
                }
            }
        }

        private void Update()
        {
            if (!_initialized || _presenter == null || _context == null) return;

            float dt = Mathf.Max(0.0001f, Time.unscaledDeltaTime);
            _smoothedFrame = Mathf.Lerp(_smoothedFrame, dt, 0.05f);

            if (Input.GetKeyDown(KeyCode.Tab)) _showUi = !_showUi;
            if (Input.GetKeyDown(KeyCode.Space)) FocusPreset(0);

            if (Input.GetMouseButton(1))
            {
                _yaw += Input.GetAxisRaw("Mouse X") * 2.2f;
                _pitch = Mathf.Clamp(_pitch - Input.GetAxisRaw("Mouse Y") * 2.2f, 10f, 82f);
                transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            }

            float speed = (Input.GetKey(KeyCode.LeftShift) ? 85f : 32f) * dt;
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

            Vector3 pos = transform.position + move * speed + transform.forward * (Input.mouseScrollDelta.y * 6f);
            float groundH = SampleGroundHeight(pos.x, pos.z);
            pos.y = Mathf.Clamp(pos.y, Mathf.Max(groundH + 2.5f, 2.5f), 220f);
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
            RenderSettings.fogStartDistance = 120f;
            RenderSettings.fogEndDistance = 295f;

            if (_cam != null)
            {
                _cam.backgroundColor = fogCol;
            }

            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
            Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
        }

        private float SampleGroundHeight(float wx, float wz)
        {
            if (_context?.Source == null) return 0f;
            if (_context.Source.SampleSemantic(Mathf.FloorToInt(wx), Mathf.FloorToInt(wz), out byte code, out ChunkSemanticCell sem))
            {
                return TerrainV6Height.DecodeCellHeight(code, sem.HeightTierAndRelief, TerrainV6Const.DefaultTierStepMeters);
            }
            return 0f;
        }

        private Vector3 ComputeCameraGroundFocus()
        {
            Vector3 origin = transform.position;
            Vector3 fwd = transform.forward;
            if (fwd.y < -0.05f)
            {
                float dist = -origin.y / fwd.y;
                dist = Mathf.Clamp(dist, 0f, 60f);
                return new Vector3(origin.x + fwd.x * dist, 0f, origin.z + fwd.z * dist);
            }
            Vector3 flatFwd = Vector3.ProjectOnPlane(fwd, Vector3.up).normalized;
            return new Vector3(origin.x + flatFwd.x * 32f, 0f, origin.z + flatFwd.z * 32f);
        }

        private void BuildBaseEmissiveAnchors(Transform parent)
        {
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

            CreateAnchorBox(parent, "BaseCore", new Vector3(0f, 2.6f, 0f), new Vector3(3.8f, 5.2f, 3.8f), hullMat);
            CreateAnchorBox(parent, "BaseCoreGlow", new Vector3(0f, 4.1f, 0f), new Vector3(4.0f, 1.2f, 1.4f), blueEm);
            CreateAnchorBox(parent, "SmelterHull", new Vector3(-7.5f, 1.5f, 2.0f), new Vector3(4.2f, 3.0f, 3.4f), hullMat);
            CreateAnchorBox(parent, "SmelterFurnaceGlow", new Vector3(-7.5f, 0.8f, 0.25f), new Vector3(2.4f, 1.0f, 0.35f), orangeEm);
        }

        private static void CreateAnchorBox(Transform parent, string objName, Vector3 pos, Vector3 scale, Material mat)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = objName;
            go.transform.SetParent(parent, false);
            go.transform.position = pos;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().sharedMaterial = mat;
            Collider col = go.GetComponent<Collider>();
            if (col != null) SafeDestroy(col);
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

            GUILayout.BeginArea(new Rect(18, 18, 378, 462), _panelStyle);
            GUILayout.Label("地球新地形 · 自由飞图验收场", _titleStyle);
            GUILayout.Label("WASD 移动 · 右键转动视角 · 滚轮推拉\nQ/E 升降 · Shift 加速 · 空格回起点 · Tab 隐藏面板", _labelStyle);
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("种子", _labelStyle, GUILayout.Width(36));
            _seedInput = GUILayout.TextField(_seedInput, GUILayout.Width(130));
            if (GUILayout.Button("生成", _buttonStyle, GUILayout.Width(72)) && int.TryParse(_seedInput, out int parsed))
            {
                RebuildWorld(parsed, resetCamera: false);
            }
            if (GUILayout.Button("换一张", _buttonStyle, GUILayout.Width(82)))
            {
                RebuildWorld(unchecked(_seed + 104729), resetCamera: false);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            GUILayout.Label("一键飞到重点区域：", _labelStyle);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("开局原野", _buttonStyle)) FocusPreset(0);
            if (GUILayout.Button("荒漠废墟镇", _buttonStyle)) FocusPreset(1);
            if (GUILayout.Button("丛林废墟镇", _buttonStyle)) FocusPreset(2);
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
            int fx = Mathf.FloorToInt(_currentFocusPos.x);
            int fz = Mathf.FloorToInt(_currentFocusPos.z);
            byte biomeId = 0;
            if (_context != null && _context.Source.SampleSemantic(fx, fz, out _, out ChunkSemanticCell sem))
            {
                biomeId = sem.BiomeId;
            }
            float fps = 1f / Mathf.Max(0.001f, _smoothedFrame);
            GUILayout.Label($"当前生态：{BiomeDisplayName(biomeId)} | 坐标 ({fx}, {fz}) | {fps:F0} 帧/秒", _labelStyle);
            GUILayout.Label($"已加载 {ActiveChunkCount} 块地形 · 断崖 {TrimCount} 段 · 废墟 {RuinCount} 组", _labelStyle);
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
            return Mathf.Clamp(p, 10f, 82f);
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
