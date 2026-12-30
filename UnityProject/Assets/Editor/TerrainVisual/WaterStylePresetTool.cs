using UnityEditor;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    /// <summary>
    /// 一键切换地球水面材质风格预设（就地修改 ter_earth_water_mat.mat，保留材质 GUID 与引用，不触碰场景与 ArtPack）。
    /// </summary>
    public static class WaterStylePresetTool
    {
        public const string TargetMaterialPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_mat.mat";
        public const string CrystalPresetPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_water_crystal_preset_mat.mat";

        private const string NormalMacroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_macro.png";
        private const string NormalMicroPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_normal_micro.png";
        private const string CausticsPath = "Assets/GameRes/Raw/Terrain/GenV6/Textures/tex_water_caustics.png";

        [MenuItem("BinGames/地形/水面风格：清澈写实山溪（默认）")]
        public static void ApplyCreekDefaultPreset()
        {
            var target = AssetDatabase.LoadAssetAtPath<Material>(TargetMaterialPath);
            if (!target)
            {
                Debug.LogError($"[WaterStylePresetTool] 未找到目标水体材质：{TargetMaterialPath}");
                return;
            }

            Undo.RecordObject(target, "切换水面风格：清澈写实山溪（默认）");
            ApplyCommonTexturesAndWaves(target);

            // 曲面细分 & 格斯特纳波（山溪默认）
            SetFloatIfExists(target, "_TessEnable", 1f);
            SetFloatIfExists(target, "_TessMaxFactor", 6f);
            SetFloatIfExists(target, "_TessMinDist", 12f);
            SetFloatIfExists(target, "_TessMaxDist", 95f);
            SetFloatIfExists(target, "_GerstnerEnable", 1f);
            SetFloatIfExists(target, "_GerstnerAmplitude", 0.068f);
            SetFloatIfExists(target, "_GerstnerSteepness", 0.32f);
            SetFloatIfExists(target, "_GerstnerWavelength", 5.4f);
            SetFloatIfExists(target, "_GerstnerSpeed", 1.0f);

            // 法线混合 & 折射深度保护 & 焦散贴图
            SetFloatIfExists(target, "_UseWaveNormalMap", 1f);
            SetFloatIfExists(target, "_WaveNormalTilingA", 0.16f);
            SetFloatIfExists(target, "_WaveNormalTilingB", 0.44f);
            SetFloatIfExists(target, "_WaveNormalStrengthA", 0.65f);
            SetFloatIfExists(target, "_WaveNormalStrengthB", 0.48f);
            SetFloatIfExists(target, "_RefractionDepthGuard", 1f);
            SetFloatIfExists(target, "_UseCausticsMap", 1f);
            SetFloatIfExists(target, "_CausticsChromatic", 0.006f);
            SetFloatIfExists(target, "_EnableRefraction", 1f);

            // 清澈自然写实山溪配色与光学参数
            SetFloatIfExists(target, "_TurbidityStrength", 0.12f);
            SetFloatIfExists(target, "_AlgaeStrength", 0.06f);
            SetColorIfExists(target, "_ShallowColor", new Color(0.32f, 0.66f, 0.68f, 0.30f));
            SetColorIfExists(target, "_DeepColor", new Color(0.06f, 0.28f, 0.44f, 0.88f));
            SetFloatIfExists(target, "_AbsorptionCoeff", 0.55f);
            SetFloatIfExists(target, "_ShoreTransparentDepth", 0.85f);
            SetColorIfExists(target, "_CrestSSSColor", new Color(0.16f, 0.76f, 0.72f, 1.0f));
            SetFloatIfExists(target, "_CrestSSSStrength", 0.48f);
            SetFloatIfExists(target, "_CrestFoamThreshold", 0.58f);
            SetFloatIfExists(target, "_CrestFoamStrength", 0.30f);
            SetFloatIfExists(target, "_ShoreFoamWidth", 0.18f);
            SetFloatIfExists(target, "_ShoreFoamStrength", 0.52f);
            SetFloatIfExists(target, "_SwashFoamIntensity", 0.38f);
            SetFloatIfExists(target, "_CausticsIntensity", 0.68f);
            SetFloatIfExists(target, "_SpecRoughness", 0.028f);
            SetFloatIfExists(target, "_SpecIntensity", 2.1f);
            SetFloatIfExists(target, "_RefractionStrength", 0.018f);

            // 保留兼容基础参数（确保来回切换 100% 无损一致）
            SetFloatIfExists(target, "_BedClipThreshold", 0.005f);
            SetFloatIfExists(target, "_CausticsScale", 1.85f);
            SetFloatIfExists(target, "_CausticsSpeed", 0.55f);
            SetFloatIfExists(target, "_CustomTime", -1f);
            SetFloatIfExists(target, "_FlowNormalScale", 1.65f);
            SetFloatIfExists(target, "_FlowStreakStrength", 0.56f);
            SetFloatIfExists(target, "_LiquidMode", 0f);
            SetFloatIfExists(target, "_ObstacleWakeStrength", 0.78f);
            SetFloatIfExists(target, "_SpecularPower", 48f);
            SetFloatIfExists(target, "_SwashWaveSpeed", 1.25f);
            SetFloatIfExists(target, "_WaterLevelY", -0.45f);
            SetFloatIfExists(target, "_WaveMicroScale", 3.25f);
            SetFloatIfExists(target, "_WaveMicroStrength", 0.26f);
            SetFloatIfExists(target, "_WaveNormalStrength", 0.2f);
            SetFloatIfExists(target, "_WaveScale", 0.68f);
            SetFloatIfExists(target, "_WaveSpeed", 0.44f);
            SetFloatIfExists(target, "_WetBandDarken", 0.12f);
            SetFloatIfExists(target, "_WetBandWidth", 0.38f);
            SetColorIfExists(target, "_AlgaeMatColor", new Color(0.24f, 0.33f, 0.12f, 1f));
            SetColorIfExists(target, "_EmissionColor", new Color(0f, 0f, 0f, 1f));
            SetColorIfExists(target, "_ShoreFoamColor", new Color(0.88f, 0.93f, 0.96f, 0.34f));
            SetColorIfExists(target, "_TurbidDeepColor", new Color(0.11f, 0.14f, 0.07f, 1f));
            SetColorIfExists(target, "_TurbidShallowColor", new Color(0.28f, 0.30f, 0.16f, 1f));

            EditorUtility.SetDirty(target);
            AssetDatabase.SaveAssets();
            Debug.Log("[WaterStylePresetTool] 已切换水面风格：清澈写实山溪（默认），材质 GUID 保持不变。");
        }

        [MenuItem("BinGames/地形/水面风格：清透青绿玻璃水（视频同款）")]
        public static void ApplyCrystalGlassPreset()
        {
            var target = AssetDatabase.LoadAssetAtPath<Material>(TargetMaterialPath);
            if (!target)
            {
                Debug.LogError($"[WaterStylePresetTool] 未找到目标水体材质：{TargetMaterialPath}");
                return;
            }

            var preset = AssetDatabase.LoadAssetAtPath<Material>(CrystalPresetPath);
            if (!preset)
            {
                Debug.LogError($"[WaterStylePresetTool] 未找到青绿玻璃水预设材质：{CrystalPresetPath}");
                return;
            }

            Undo.RecordObject(target, "切换水面风格：清透青绿玻璃水（视频同款）");
            target.CopyMatchingPropertiesFromMaterial(preset);
            ApplyCommonTexturesAndWaves(target);

            EditorUtility.SetDirty(target);
            AssetDatabase.SaveAssets();
            Debug.Log("[WaterStylePresetTool] 已切换水面风格：清透青绿玻璃水（视频同款），材质 GUID 保持不变。");
        }

        private static void ApplyCommonTexturesAndWaves(Material mat)
        {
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

        private static void SetFloatIfExists(Material mat, string prop, float value)
        {
            if (mat.HasProperty(prop)) mat.SetFloat(prop, value);
        }

        private static void SetColorIfExists(Material mat, string prop, Color value)
        {
            if (mat.HasProperty(prop)) mat.SetColor(prop, value);
        }

        private static void SetVectorIfExists(Material mat, string prop, Vector4 value)
        {
            if (mat.HasProperty(prop)) mat.SetVector(prop, value);
        }
    }
}
