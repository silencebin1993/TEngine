using BinGames.TerrainVisual.GenV6;
using UnityEditor;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    /// <summary>
    /// 一键切换地球水面风格预设（就地修改 ter_earth_water_mat.mat，保留材质 GUID 与引用，不触碰场景与 ArtPack）。
    /// </summary>
    public static class WaterStylePresetTool
    {
        public const string TargetMaterialPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_mat.mat";
        public const string CrystalPresetPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_crystal_preset_mat.mat";
        public const string WaterProfilePath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset";
        private const string PhysicsComputePath = "Assets/GameRes/Raw/Terrain/GenV6/Shaders/PlanetWaterPhysicsSim.compute";

        private const string NormalMacroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_macro.png";
        private const string NormalMicroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_micro.png";
        private const string CausticsPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_caustics.png";

        [MenuItem("BinGames/地形/水体效果与参数实时调参台")]
        public static void OpenWaterTuningWindow()
        {
            TerrainWaterTuningWindow.Open();
        }

        [MenuItem("BinGames/地形/水面风格：物理清溪与深海（默认·视频同款）")]
        public static void ApplyPhysicalStreamPreset()
        {
            ApplyMode(WaterStyleMode.PhysicalRealisticStream, "物理清溪与深海（默认·视频同款）");
        }

        [MenuItem("BinGames/地形/水面风格：老版自然河谷加强（对照）")]
        public static void ApplyLegacyRiverEnhancedPreset()
        {
            ApplyMode(WaterStyleMode.LegacyRiverEnhanced, "老版自然河谷加强（对照）");
        }

        [MenuItem("BinGames/地形/水面风格：新版清澈玻璃水（浅青对照）")]
        public static void ApplyCrystalGlassPreset()
        {
            ApplyMode(WaterStyleMode.CrystalClearNew, "新版清澈玻璃水（浅青对照）");
        }

        [MenuItem("BinGames/地形/水面风格：老版原始柔和（原味对照）")]
        public static void ApplyLegacyRiverOriginalPreset()
        {
            ApplyMode(WaterStyleMode.LegacyRiverOriginal, "老版原始柔和（原味对照）");
        }

        public static void ApplyMode(WaterStyleMode mode, string label)
        {
            var target = AssetDatabase.LoadAssetAtPath<Material>(TargetMaterialPath);
            if (!target)
            {
                Debug.LogError($"[WaterStylePresetTool] 未找到目标水体材质：{TargetMaterialPath}");
                return;
            }

            Undo.RecordObject(target, $"切换水面风格：{label}");
            BindCommonTexturesAndWaves(target);

            var profile = LoadOrCreateProfile();
            if (profile)
            {
                Undo.RecordObject(profile, $"切换水面风格：{label}");
                profile.PhysicsSimCompute = AssetDatabase.LoadAssetAtPath<ComputeShader>(PhysicsComputePath);
                profile.ApplyPreset(mode);
                profile.ApplyToMaterial(target);
                if (profile.EnableLiveOverride) profile.ApplyLiveShaderGlobals();
                else TerrainWaterProfile.ClearLiveOverride();
                EditorUtility.SetDirty(profile);
            }
            else if (mode == WaterStyleMode.CrystalClearNew)
            {
                var preset = AssetDatabase.LoadAssetAtPath<Material>(CrystalPresetPath);
                if (preset) target.CopyMatchingPropertiesFromMaterial(preset);
                BindCommonTexturesAndWaves(target);
            }

            EditorUtility.SetDirty(target);
            AssetDatabase.SaveAssets();
            SceneView.RepaintAll();
            Debug.Log($"[WaterStylePresetTool] 已切换水面风格：{label}，材质 GUID 保持不变。");
        }

        public static TerrainWaterProfile LoadOrCreateProfile()
        {
            var profile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>(WaterProfilePath);
            if (!profile)
            {
                profile = ScriptableObject.CreateInstance<TerrainWaterProfile>();
                profile.PhysicsSimCompute = AssetDatabase.LoadAssetAtPath<ComputeShader>(PhysicsComputePath);
                profile.ApplyPreset(WaterStyleMode.PhysicalRealisticStream);
                AssetDatabase.CreateAsset(profile, WaterProfilePath);
                AssetDatabase.SaveAssets();
            }
            else if (profile.PhysicsSimCompute == null)
            {
                profile.PhysicsSimCompute = AssetDatabase.LoadAssetAtPath<ComputeShader>(PhysicsComputePath);
                EditorUtility.SetDirty(profile);
            }
            return profile;
        }

        public static void BindCommonTexturesAndWaves(Material mat)
        {
            if (!mat) return;
            var normalMacro = AssetDatabase.LoadAssetAtPath<Texture2D>(NormalMacroPath);
            var normalMicro = AssetDatabase.LoadAssetAtPath<Texture2D>(NormalMicroPath);
            var caustics = AssetDatabase.LoadAssetAtPath<Texture2D>(CausticsPath);

            if (normalMacro && mat.HasProperty("_WaveNormalMapA"))
            {
                mat.SetTexture("_WaveNormalMapA", normalMacro);
                mat.SetTextureScale("_WaveNormalMapA", Vector2.one);
                mat.SetTextureOffset("_WaveNormalMapA", Vector2.zero);
            }
            if (normalMicro && mat.HasProperty("_WaveNormalMapB"))
            {
                mat.SetTexture("_WaveNormalMapB", normalMicro);
                mat.SetTextureScale("_WaveNormalMapB", Vector2.one);
                mat.SetTextureOffset("_WaveNormalMapB", Vector2.zero);
            }
            if (caustics && mat.HasProperty("_CausticsMap"))
            {
                mat.SetTexture("_CausticsMap", caustics);
                mat.SetTextureScale("_CausticsMap", Vector2.one);
                mat.SetTextureOffset("_CausticsMap", Vector2.zero);
            }

            SetVectorIfExists(mat, "_WaveA", new Vector4(0.84f, 0.54f, 1.0f, 1.0f));
            SetVectorIfExists(mat, "_WaveB", new Vector4(0.29f, -0.96f, 0.72f, 0.713f));
            SetVectorIfExists(mat, "_WaveC", new Vector4(-0.73f, 0.68f, 0.56f, 0.447f));
            SetVectorIfExists(mat, "_WaveD", new Vector4(0.97f, -0.24f, 0.44f, 0.289f));
            SetVectorIfExists(mat, "_WaveE", new Vector4(-0.41f, -0.91f, 0.34f, 0.193f));
            SetVectorIfExists(mat, "_WaveF", new Vector4(-0.92f, -0.39f, 0.26f, 0.137f));
        }

        private static void SetVectorIfExists(Material mat, string prop, Vector4 value)
        {
            if (mat.HasProperty(prop)) mat.SetVector(prop, value);
        }
    }

    /// <summary>
    /// 独立水体效果与参数实时调参台（全部中文大白话，拖动 0ms 实时生效）。
    /// </summary>
    public sealed class TerrainWaterTuningWindow : EditorWindow
    {
        private TerrainWaterProfile _profile;
        private Vector2 _scroll;

        public static void Open()
        {
            var win = GetWindow<TerrainWaterTuningWindow>("水体调参台");
            win.minSize = new Vector2(440f, 620f);
            win.Show();
        }

        private void OnEnable()
        {
            _profile = WaterStylePresetTool.LoadOrCreateProfile();
        }

        private void OnGUI()
        {
            if (!_profile)
            {
                _profile = WaterStylePresetTool.LoadOrCreateProfile();
                if (!_profile)
                {
                    EditorGUILayout.HelpBox("未找到或无法创建水体参数档案。", MessageType.Error);
                    return;
                }
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            EditorGUILayout.LabelField("水体效果与参数实时调参台", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("默认已升级为「物理清溪与深海（视频同款）」：包含 90Hz 浅水波模拟、正向光路追踪焦散、精确双偏振反射、水线湿润清漆和半水镜头弯月面。打开实时预览后拖动滑杆立刻生效。", MessageType.Info);

            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("一、一键切换风格", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("物理清溪与深海\n（新默认推荐）", GUILayout.Height(38f)))
            {
                ApplyPresetInWindow(WaterStyleMode.PhysicalRealisticStream, "物理清溪与深海（默认·视频同款）");
            }
            if (GUILayout.Button("老版自然河谷\n（对照）", GUILayout.Height(38f)))
            {
                ApplyPresetInWindow(WaterStyleMode.LegacyRiverEnhanced, "老版自然河谷加强（对照）");
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("清澈玻璃水\n（浅青对照）", GUILayout.Height(32f)))
            {
                ApplyPresetInWindow(WaterStyleMode.CrystalClearNew, "新版清澈玻璃水（浅青对照）");
            }
            if (GUILayout.Button("老版原始柔和\n（原味对照）", GUILayout.Height(32f)))
            {
                ApplyPresetInWindow(WaterStyleMode.LegacyRiverOriginal, "老版原始柔和（原味对照）");
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(6f);
            EditorGUI.BeginChangeCheck();
            Undo.RecordObject(_profile, "调整水体参数");

            _profile.EnableLiveOverride = EditorGUILayout.ToggleLeft("启用实时覆写预览（拖动滑杆 0 延迟立刻生效）", _profile.EnableLiveOverride, EditorStyles.boldLabel);
            if (GUILayout.Button("写入保存至地球水材质（保持材质引用不变）", GUILayout.Height(28f)))
            {
                SaveToMaterial();
            }

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("二、四大核心物理光学开关", EditorStyles.boldLabel);
            _profile.EnableDynamicInteract = EditorGUILayout.ToggleLeft("① 90Hz 浅水波模拟与流固耦合（船首V波与尾迹）", _profile.EnableDynamicInteract);
            _profile.EnableForwardCaustics = EditorGUILayout.ToggleLeft("② 正向光路追踪焦散（水底真实聚焦光网）", _profile.EnableForwardCaustics);
            _profile.EnableDielectricFresnel = EditorGUILayout.ToggleLeft("③ 精确双偏振菲涅尔反射（俯视通透/斜看镜面）", _profile.EnableDielectricFresnel);
            _profile.EnableSubmergeLens = EditorGUILayout.ToggleLeft("④ 半水/水下镜头弯月面光学（空中自动零开销关闭）", _profile.EnableSubmergeLens);
            _profile.EnableGerstnerAndTess = EditorGUILayout.ToggleLeft("立体波浪与自动细化（近景起伏更真实）", _profile.EnableGerstnerAndTess);
            _profile.EnableWaveNormalMap = EditorGUILayout.ToggleLeft("高清波纹法线混合（更细碎自然的波纹）", _profile.EnableWaveNormalMap);
            _profile.EnableRefractionDepthGuard = EditorGUILayout.ToggleLeft("折射深度保护（防止石头和荷叶边缘重影）", _profile.EnableRefractionDepthGuard);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("三、波浪、毛细波与水线清漆", EditorStyles.boldLabel);
            _profile.CapillaryWaveStrength = EditorGUILayout.Slider("三频流动毛细波强度", _profile.CapillaryWaveStrength, 0f, 1.5f);
            _profile.ShoreWetClearcoatStrength = EditorGUILayout.Slider("岸石水线暗化与清漆水膜", _profile.ShoreWetClearcoatStrength, 0f, 1.5f);
            _profile.WaveAmplitudeMul = EditorGUILayout.Slider("立体波浪振幅倍率", _profile.WaveAmplitudeMul, 0f, 2f);
            _profile.WaveNormalMul = EditorGUILayout.Slider("波纹清晰度倍率", _profile.WaveNormalMul, 0f, 2f);
            _profile.SpecIntensity = EditorGUILayout.Slider("太阳波光亮度", _profile.SpecIntensity, 0f, 4f);
            _profile.CrestFoamStrength = EditorGUILayout.Slider("浪尖细碎水花强度", _profile.CrestFoamStrength, 0f, 1.2f);
            _profile.CrestSSSStrength = EditorGUILayout.Slider("浪尖透光感", _profile.CrestSSSStrength, 0f, 1.5f);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("四、水流速度与岸沫", EditorStyles.boldLabel);
            _profile.FlowSpeedMul = EditorGUILayout.Slider("水流速度倍率", _profile.FlowSpeedMul, 0f, 2.5f);
            _profile.FlowStreakStrength = EditorGUILayout.Slider("顺流细水丝清晰度", _profile.FlowStreakStrength, 0f, 1.5f);
            _profile.ShoreFoamWidth = EditorGUILayout.Slider("岸边微沫宽度（米）", _profile.ShoreFoamWidth, 0.05f, 1.2f);
            _profile.ShoreFoamStrength = EditorGUILayout.Slider("岸边微沫强度", _profile.ShoreFoamStrength, 0f, 1.5f);
            _profile.SwashFoamIntensity = EditorGUILayout.Slider("拍岸水花强度", _profile.SwashFoamIntensity, 0f, 1.5f);
            _profile.ObstacleWakeStrength = EditorGUILayout.Slider("石头下游气泡丝强度", _profile.ObstacleWakeStrength, 0f, 1.8f);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("五、清澈度与水底焦散", EditorStyles.boldLabel);
            _profile.AbsorptionCoeff = EditorGUILayout.Slider("深水光吸收程度", _profile.AbsorptionCoeff, 0.1f, 2f);
            _profile.TurbidityStrength = EditorGUILayout.Slider("滞水浑浊层次", _profile.TurbidityStrength, 0f, 1f);
            _profile.AlgaeStrength = EditorGUILayout.Slider("水面浮藻膜", _profile.AlgaeStrength, 0f, 1f);
            _profile.CausticsIntensity = EditorGUILayout.Slider("正向水底焦散强度", _profile.CausticsIntensity, 0f, 1.8f);
            _profile.RefractionStrength = EditorGUILayout.Slider("视深折射扭曲幅度", _profile.RefractionStrength, 0f, 0.06f);

            if (EditorGUI.EndChangeCheck())
            {
                EditorUtility.SetDirty(_profile);
                if (_profile.EnableLiveOverride)
                {
                    _profile.ApplyLiveShaderGlobals();
                }
                else
                {
                    TerrainWaterProfile.ClearLiveOverride();
                    TerrainWaterInteractSystem.GlobalEnabled = _profile.EnableDynamicInteract;
                    TerrainWaterSubmergeLensSystem.GlobalEnabled = _profile.EnableSubmergeLens;
                }
                SceneView.RepaintAll();
            }

            EditorGUILayout.EndScrollView();
        }

        private void ApplyPresetInWindow(WaterStyleMode mode, string label)
        {
            Undo.RecordObject(_profile, $"切换风格：{label}");
            _profile.ApplyPreset(mode);
            if (_profile.EnableLiveOverride)
            {
                _profile.ApplyLiveShaderGlobals();
            }
            else
            {
                TerrainWaterProfile.ClearLiveOverride();
            }
            EditorUtility.SetDirty(_profile);
            WaterStylePresetTool.ApplyMode(mode, label);
            SceneView.RepaintAll();
        }

        private void SaveToMaterial()
        {
            var mat = AssetDatabase.LoadAssetAtPath<Material>(WaterStylePresetTool.TargetMaterialPath);
            if (!mat)
            {
                Debug.LogError($"[TerrainWaterTuningWindow] 未找到地球水材质：{WaterStylePresetTool.TargetMaterialPath}");
                return;
            }
            Undo.RecordObject(mat, "保存水体参数至地球水材质");
            WaterStylePresetTool.BindCommonTexturesAndWaves(mat);
            _profile.ApplyToMaterial(mat);
            EditorUtility.SetDirty(mat);
            EditorUtility.SetDirty(_profile);
            AssetDatabase.SaveAssets();
            SceneView.RepaintAll();
            Debug.Log("[TerrainWaterTuningWindow] 已将当前水体参数写入保存至 ter_earth_water_mat.mat。");
        }
    }
}
