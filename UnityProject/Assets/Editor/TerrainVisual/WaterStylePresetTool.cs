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

        private const string NormalMacroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_macro.png";
        private const string NormalMicroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_micro.png";
        private const string CausticsPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_caustics.png";

        [MenuItem("BinGames/地形/水体效果与参数实时调参台")]
        public static void OpenWaterTuningWindow()
        {
            TerrainWaterTuningWindow.Open();
        }

        [MenuItem("BinGames/地形/水面风格：老版自然河谷加强（默认）")]
        public static void ApplyLegacyRiverEnhancedPreset()
        {
            ApplyMode(WaterStyleMode.LegacyRiverEnhanced, "老版自然河谷加强（默认）");
        }

        [MenuItem("BinGames/地形/水面风格：新版清澈玻璃水（视频同款）")]
        public static void ApplyCrystalGlassPreset()
        {
            ApplyMode(WaterStyleMode.CrystalClearNew, "新版清澈玻璃水（视频同款）");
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

            if (mode == WaterStyleMode.CrystalClearNew)
            {
                // 确保视频同款预设材质中的扩展细节也被同步过来
                var preset = AssetDatabase.LoadAssetAtPath<Material>(CrystalPresetPath);
                if (preset)
                {
                    target.CopyMatchingPropertiesFromMaterial(preset);
                    BindCommonTexturesAndWaves(target);
                }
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
                profile.ApplyPreset(WaterStyleMode.LegacyRiverEnhanced);
                AssetDatabase.CreateAsset(profile, WaterProfilePath);
                AssetDatabase.SaveAssets();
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

            SetVectorIfExists(mat, "_WaveA", new Vector4(0.86f, 0.51f, 1.0f, 1.0f));
            SetVectorIfExists(mat, "_WaveB", new Vector4(0.35f, -0.94f, 0.78f, 0.67f));
            SetVectorIfExists(mat, "_WaveC", new Vector4(-0.64f, 0.77f, 0.58f, 0.43f));
            SetVectorIfExists(mat, "_WaveD", new Vector4(0.95f, -0.31f, 0.42f, 0.29f));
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
            win.minSize = new Vector2(430f, 560f);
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
            EditorGUILayout.HelpBox("点按钮可一键切换三种水面感觉；打开“启用实时覆写预览”后，拖动下方开关或滑杆会立刻在画面中生效，满意后点“写入保存至地球水材质”。", MessageType.Info);

            // 一键风格按钮
            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("一、一键切换风格", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("老版自然河谷加强\n（默认推荐）", GUILayout.Height(38f)))
            {
                ApplyPresetInWindow(WaterStyleMode.LegacyRiverEnhanced, "老版自然河谷加强（默认）");
            }
            if (GUILayout.Button("新版清澈玻璃水\n（视频同款）", GUILayout.Height(38f)))
            {
                ApplyPresetInWindow(WaterStyleMode.CrystalClearNew, "新版清澈玻璃水（视频同款）");
            }
            if (GUILayout.Button("老版原始柔和\n（原味对照）", GUILayout.Height(38f)))
            {
                ApplyPresetInWindow(WaterStyleMode.LegacyRiverOriginal, "老版原始柔和（原味对照）");
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(6f);
            EditorGUI.BeginChangeCheck();
            Undo.RecordObject(_profile, "调整水体参数");

            // 总开关与保存按钮
            _profile.EnableLiveOverride = EditorGUILayout.ToggleLeft("启用实时覆写预览（拖动滑杆 0 延迟立刻生效）", _profile.EnableLiveOverride, EditorStyles.boldLabel);
            if (GUILayout.Button("写入保存至地球水材质（保持材质引用不变）", GUILayout.Height(28f)))
            {
                SaveToMaterial();
            }

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("二、新版特性独立开关", EditorStyles.boldLabel);
            _profile.EnableGerstnerAndTess = EditorGUILayout.ToggleLeft("立体波浪与自动细化（近景起伏更真实）", _profile.EnableGerstnerAndTess);
            _profile.EnableWaveNormalMap = EditorGUILayout.ToggleLeft("高清波纹法线混合（更细碎自然的波纹）", _profile.EnableWaveNormalMap);
            _profile.EnableRefractionDepthGuard = EditorGUILayout.ToggleLeft("折射深度保护（防止石头和荷叶边缘重影）", _profile.EnableRefractionDepthGuard);
            _profile.EnableDynamicInteract = EditorGUILayout.ToggleLeft("涉水动态涟漪（单位经过产生水波与白沫）", _profile.EnableDynamicInteract);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("三、水波起伏与波纹", EditorStyles.boldLabel);
            _profile.WaveAmplitudeMul = EditorGUILayout.Slider("立体波浪振幅倍率", _profile.WaveAmplitudeMul, 0f, 2f);
            _profile.WaveNormalMul = EditorGUILayout.Slider("波纹清晰度倍率", _profile.WaveNormalMul, 0f, 2f);
            _profile.SpecIntensity = EditorGUILayout.Slider("太阳波光亮度", _profile.SpecIntensity, 0f, 4f);
            _profile.CrestFoamStrength = EditorGUILayout.Slider("浪尖白沫强度", _profile.CrestFoamStrength, 0f, 1.2f);
            _profile.CrestSSSStrength = EditorGUILayout.Slider("浪尖透光感", _profile.CrestSSSStrength, 0f, 1.5f);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("四、水流速度与流丝", EditorStyles.boldLabel);
            _profile.FlowSpeedMul = EditorGUILayout.Slider("水流速度倍率", _profile.FlowSpeedMul, 0f, 2.5f);
            _profile.FlowStreakStrength = EditorGUILayout.Slider("顺流白丝清晰度", _profile.FlowStreakStrength, 0f, 1.5f);
            _profile.FlowNormalScale = EditorGUILayout.Slider("水流细纹密度", _profile.FlowNormalScale, 0.5f, 5f);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("五、岸沫与拍岸尾迹", EditorStyles.boldLabel);
            _profile.ShoreFoamWidth = EditorGUILayout.Slider("岸边泡沫宽度（米）", _profile.ShoreFoamWidth, 0.05f, 1.2f);
            _profile.ShoreFoamStrength = EditorGUILayout.Slider("岸边蕾丝泡沫强度", _profile.ShoreFoamStrength, 0f, 1.5f);
            _profile.SwashFoamIntensity = EditorGUILayout.Slider("拍岸浪脊白沫强度", _profile.SwashFoamIntensity, 0f, 1.5f);
            _profile.ObstacleWakeStrength = EditorGUILayout.Slider("石头下游尾迹泡沫", _profile.ObstacleWakeStrength, 0f, 1.8f);

            EditorGUILayout.Space(8f);
            EditorGUILayout.LabelField("六、清澈度与自然生态", EditorStyles.boldLabel);
            _profile.ClarityMode01 = EditorGUILayout.Slider("底色风格（0老河谷 → 1青绿玻璃）", _profile.ClarityMode01, 0f, 1f);
            _profile.AbsorptionCoeff = EditorGUILayout.Slider("深水遮底程度", _profile.AbsorptionCoeff, 0.1f, 2f);
            _profile.TurbidityStrength = EditorGUILayout.Slider("滞水浑浊层次", _profile.TurbidityStrength, 0f, 1f);
            _profile.AlgaeStrength = EditorGUILayout.Slider("水面浮藻膜", _profile.AlgaeStrength, 0f, 1f);
            _profile.CausticsIntensity = EditorGUILayout.Slider("水底光斑（焦散）强度", _profile.CausticsIntensity, 0f, 1.8f);
            _profile.RefractionStrength = EditorGUILayout.Slider("水底折射扭曲幅度", _profile.RefractionStrength, 0f, 0.06f);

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
