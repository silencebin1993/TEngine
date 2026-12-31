using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    public enum WaterStyleMode : byte
    {
        LegacyRiverEnhanced = 0,
        CrystalClearNew = 1,
        LegacyRiverOriginal = 2,
        PhysicalRealisticStream = 3
    }

    /// <summary>
    /// 水体风格与实时参数档案。支持一键切换物理清溪与深海（新默认·视频同款）、
    /// 老版自然河谷加强版、新版清澈玻璃水、老版原始柔和四套预设，
    /// 并通过全局 _WaterTune* 向量零开销实时覆写或持久化写入材质。
    /// </summary>
    [CreateAssetMenu(fileName = "planet_earth_water_profile", menuName = "BinGames/地形/水体效果参数档案")]
    public sealed class TerrainWaterProfile : ScriptableObject
    {
        public static readonly int TuneFlagsId = Shader.PropertyToID("_WaterTuneFlags");
        public static readonly int TuneWavesId = Shader.PropertyToID("_WaterTuneWaves");
        public static readonly int TuneFoamId = Shader.PropertyToID("_WaterTuneFoam");
        public static readonly int TuneClarityId = Shader.PropertyToID("_WaterTuneClarity");
        public static readonly int TuneLookId = Shader.PropertyToID("_WaterTuneLook");
        public static readonly int TunePhysId = Shader.PropertyToID("_WaterTunePhys");

        public static TerrainWaterProfile ActiveProfile;

        [Header("风格与实时覆写开关")]
        public WaterStyleMode StyleMode = WaterStyleMode.PhysicalRealisticStream;
        public bool EnableLiveOverride = false;
        [Range(0f, 1f)] public float ClarityMode01 = 0.65f;

        [Header("物理水体核心管线引用")]
        public ComputeShader PhysicsSimCompute;

        [Header("新版特性独立开关")]
        public bool EnableGerstnerAndTess = true;
        public bool EnableWaveNormalMap = true;
        public bool EnableRefractionDepthGuard = true;
        public bool EnableDynamicInteract = true;
        public bool EnableForwardCaustics = true;
        public bool EnableDielectricFresnel = true;
        public bool EnableSubmergeLens = true;

        [Header("物理光学与湿润清漆")]
        [Range(0f, 1.5f)] public float CapillaryWaveStrength = 0.95f;
        [Range(0f, 1.5f)] public float ShoreWetClearcoatStrength = 0.92f;

        [Header("水波起伏与波纹")]
        [Range(0f, 2f)] public float WaveAmplitudeMul = 1f;
        [Range(0f, 2f)] public float WaveNormalMul = 1f;
        [Range(0f, 0.35f)] public float GerstnerAmplitude = 0.115f;
        [Range(0f, 0.8f)] public float GerstnerSteepness = 0.48f;
        [Range(1.5f, 16f)] public float GerstnerWavelength = 5.6f;
        [Range(0f, 3f)] public float GerstnerSpeed = 1.24f;
        [Range(0f, 2f)] public float WaveNormalStrengthA = 0.60f;
        [Range(0f, 2f)] public float WaveNormalStrengthB = 0.44f;
        [Range(0.02f, 1f)] public float WaveNormalTilingA = 0.18f;
        [Range(0.05f, 2f)] public float WaveNormalTilingB = 0.46f;
        [Range(0.1f, 3f)] public float WaveScale = 0.74f;
        [Range(0f, 2f)] public float WaveNormalStrength = 0.36f;
        [Range(0.5f, 8f)] public float WaveMicroScale = 3.4f;
        [Range(0f, 2f)] public float WaveMicroStrength = 0.44f;
        [Range(1f, 12f)] public float TessMaxFactor = 6f;

        [Header("水流速度与流丝")]
        [Range(0f, 2.5f)] public float FlowSpeedMul = 1f;
        [Range(0f, 3f)] public float WaveSpeed = 1.12f;
        [Range(0.5f, 5f)] public float FlowNormalScale = 2.55f;
        [Range(0f, 1.5f)] public float FlowStreakStrength = 0.54f;

        [Header("岸沫与拍岸尾迹")]
        [Range(0.05f, 1.2f)] public float ShoreFoamWidth = 0.28f;
        [Range(0f, 1.5f)] public float ShoreFoamStrength = 0.62f;
        [Range(0.2f, 4f)] public float SwashWaveSpeed = 1.55f;
        [Range(0f, 1.5f)] public float SwashFoamIntensity = 0.48f;
        [Range(0f, 1.8f)] public float ObstacleWakeStrength = 0.78f;
        public Color ShoreFoamColor = new Color(0.92f, 0.96f, 0.98f, 0.85f);
        [Range(0f, 1.2f)] public float WetBandWidth = 0.55f;
        [Range(0f, 0.6f)] public float WetBandDarken = 0.28f;
        [Range(0f, 1f)] public float CrestFoamThreshold = 0.68f;
        [Range(0f, 1.2f)] public float CrestFoamStrength = 0.24f;

        [Header("清澈度与自然生态")]
        public Color ShallowColor = new Color(0.14f, 0.38f, 0.36f, 0.28f);
        public Color DeepColor = new Color(0.03f, 0.14f, 0.19f, 0.92f);
        public Color TurbidShallowColor = new Color(0.24f, 0.28f, 0.18f, 1f);
        public Color TurbidDeepColor = new Color(0.08f, 0.12f, 0.08f, 1f);
        public Color AlgaeMatColor = new Color(0.20f, 0.30f, 0.12f, 1f);
        public Color CrestSSSColor = new Color(0.12f, 0.56f, 0.50f, 1f);
        [Range(0f, 1.5f)] public float CrestSSSStrength = 0.46f;
        [Range(0.1f, 2f)] public float AbsorptionCoeff = 0.62f;
        [Range(0.1f, 2.5f)] public float ShoreTransparentDepth = 0.88f;
        [Range(0f, 1f)] public float TurbidityStrength = 0.08f;
        [Range(0f, 1f)] public float AlgaeStrength = 0.0f;
        [Range(0f, 1.8f)] public float CausticsIntensity = 0.92f;
        [Range(0f, 0.04f)] public float CausticsChromatic = 0.008f;
        [Range(0.01f, 0.25f)] public float SpecRoughness = 0.024f;
        [Range(0f, 4f)] public float SpecIntensity = 2.15f;
        [Range(0f, 0.06f)] public float RefractionStrength = 0.020f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void SyncActiveProfileOnLoad()
        {
            if (ActiveProfile != null)
            {
                ActiveProfile.ApplyLiveShaderGlobals();
            }
        }

        public void ApplyPreset(WaterStyleMode mode)
        {
            StyleMode = mode;
            WaveAmplitudeMul = 1f;
            WaveNormalMul = 1f;
            FlowSpeedMul = 1f;
            TessMaxFactor = 6f;

            switch (mode)
            {
                case WaterStyleMode.PhysicalRealisticStream:
                    ClarityMode01 = 0.65f;
                    EnableGerstnerAndTess = true;
                    EnableWaveNormalMap = true;
                    EnableRefractionDepthGuard = true;
                    EnableDynamicInteract = true;
                    EnableForwardCaustics = true;
                    EnableDielectricFresnel = true;
                    EnableSubmergeLens = true;
                    CapillaryWaveStrength = 0.95f;
                    ShoreWetClearcoatStrength = 0.92f;

                    ShallowColor = new Color(0.14f, 0.38f, 0.36f, 0.28f);
                    DeepColor = new Color(0.03f, 0.14f, 0.19f, 0.92f);
                    AbsorptionCoeff = 0.62f;
                    ShoreTransparentDepth = 0.88f;
                    TurbidityStrength = 0.08f;
                    AlgaeStrength = 0.0f;
                    TurbidShallowColor = new Color(0.24f, 0.28f, 0.18f, 1f);
                    TurbidDeepColor = new Color(0.08f, 0.12f, 0.08f, 1f);
                    AlgaeMatColor = new Color(0.20f, 0.30f, 0.12f, 1f);
                    CausticsIntensity = 0.92f;
                    CausticsChromatic = 0.008f;
                    RefractionStrength = 0.020f;

                    GerstnerAmplitude = 0.115f;
                    GerstnerSteepness = 0.48f;
                    GerstnerWavelength = 5.6f;
                    GerstnerSpeed = 1.24f;
                    WaveNormalTilingA = 0.18f;
                    WaveNormalTilingB = 0.46f;
                    WaveNormalStrengthA = 0.60f;
                    WaveNormalStrengthB = 0.44f;
                    WaveScale = 0.74f;
                    WaveNormalStrength = 0.36f;
                    WaveMicroScale = 3.4f;
                    WaveMicroStrength = 0.44f;
                    SpecRoughness = 0.024f;
                    SpecIntensity = 2.15f;
                    CrestSSSColor = new Color(0.12f, 0.56f, 0.50f, 1f);
                    CrestSSSStrength = 0.46f;
                    CrestFoamThreshold = 0.68f;
                    CrestFoamStrength = 0.24f;

                    WaveSpeed = 1.12f;
                    FlowNormalScale = 2.55f;
                    FlowStreakStrength = 0.54f;

                    ShoreFoamWidth = 0.28f;
                    ShoreFoamStrength = 0.62f;
                    SwashWaveSpeed = 1.55f;
                    SwashFoamIntensity = 0.48f;
                    ObstacleWakeStrength = 0.78f;
                    ShoreFoamColor = new Color(0.92f, 0.96f, 0.98f, 0.85f);
                    WetBandWidth = 0.55f;
                    WetBandDarken = 0.28f;
                    break;

                case WaterStyleMode.CrystalClearNew:
                    ClarityMode01 = 1f;
                    EnableGerstnerAndTess = true;
                    EnableWaveNormalMap = true;
                    EnableRefractionDepthGuard = true;
                    EnableDynamicInteract = true;
                    EnableForwardCaustics = true;
                    EnableDielectricFresnel = true;
                    EnableSubmergeLens = true;
                    CapillaryWaveStrength = 0.72f;
                    ShoreWetClearcoatStrength = 0.82f;

                    ShallowColor = new Color(0.28f, 0.82f, 0.78f, 0.24f);
                    DeepColor = new Color(0.04f, 0.36f, 0.62f, 0.88f);
                    AbsorptionCoeff = 0.42f;
                    ShoreTransparentDepth = 1.15f;
                    TurbidityStrength = 0f;
                    AlgaeStrength = 0f;
                    TurbidShallowColor = new Color(0.28f, 0.30f, 0.16f, 1f);
                    TurbidDeepColor = new Color(0.11f, 0.14f, 0.07f, 1f);
                    AlgaeMatColor = new Color(0.24f, 0.33f, 0.12f, 1f);
                    CausticsIntensity = 0.95f;
                    CausticsChromatic = 0.012f;
                    RefractionStrength = 0.022f;

                    GerstnerAmplitude = 0.082f;
                    GerstnerSteepness = 0.36f;
                    GerstnerWavelength = 5.4f;
                    GerstnerSpeed = 1.0f;
                    WaveNormalTilingA = 0.16f;
                    WaveNormalTilingB = 0.44f;
                    WaveNormalStrengthA = 0.65f;
                    WaveNormalStrengthB = 0.48f;
                    WaveScale = 0.68f;
                    WaveNormalStrength = 0.20f;
                    WaveMicroScale = 3.25f;
                    WaveMicroStrength = 0.26f;
                    SpecRoughness = 0.024f;
                    SpecIntensity = 2.5f;
                    CrestSSSColor = new Color(0.18f, 0.94f, 0.88f, 1f);
                    CrestSSSStrength = 0.68f;
                    CrestFoamThreshold = 0.58f;
                    CrestFoamStrength = 0.30f;

                    WaveSpeed = 0.44f;
                    FlowNormalScale = 1.65f;
                    FlowStreakStrength = 0.42f;

                    ShoreFoamWidth = 0.18f;
                    ShoreFoamStrength = 0.42f;
                    SwashWaveSpeed = 1.25f;
                    SwashFoamIntensity = 0.28f;
                    ObstacleWakeStrength = 0.62f;
                    ShoreFoamColor = new Color(0.88f, 0.93f, 0.96f, 0.45f);
                    WetBandWidth = 0.42f;
                    WetBandDarken = 0.18f;
                    break;

                case WaterStyleMode.LegacyRiverOriginal:
                    ClarityMode01 = 0f;
                    EnableGerstnerAndTess = false;
                    EnableWaveNormalMap = false;
                    EnableRefractionDepthGuard = false;
                    EnableDynamicInteract = false;
                    EnableForwardCaustics = false;
                    EnableDielectricFresnel = false;
                    EnableSubmergeLens = false;
                    CapillaryWaveStrength = 0.0f;
                    ShoreWetClearcoatStrength = 0.25f;

                    ShallowColor = new Color(0.34f, 0.56f, 0.66f, 0.34f);
                    DeepColor = new Color(0.09f, 0.24f, 0.38f, 0.86f);
                    AbsorptionCoeff = 0.60f;
                    ShoreTransparentDepth = 0.65f;
                    TurbidityStrength = 0.85f;
                    AlgaeStrength = 0.72f;
                    TurbidShallowColor = new Color(0.28f, 0.30f, 0.16f, 1f);
                    TurbidDeepColor = new Color(0.11f, 0.14f, 0.07f, 1f);
                    AlgaeMatColor = new Color(0.24f, 0.33f, 0.12f, 1f);
                    CausticsIntensity = 0.42f;
                    CausticsChromatic = 0f;
                    RefractionStrength = 0.014f;

                    GerstnerAmplitude = 0f;
                    GerstnerSteepness = 0.25f;
                    GerstnerWavelength = 5.4f;
                    GerstnerSpeed = 0.8f;
                    WaveNormalTilingA = 0.16f;
                    WaveNormalTilingB = 0.44f;
                    WaveNormalStrengthA = 0.4f;
                    WaveNormalStrengthB = 0.25f;
                    WaveScale = 0.68f;
                    WaveNormalStrength = 0.20f;
                    WaveMicroScale = 3.25f;
                    WaveMicroStrength = 0.26f;
                    SpecRoughness = 0.032f;
                    SpecIntensity = 1.55f;
                    CrestSSSColor = new Color(0.18f, 0.52f, 0.54f, 1f);
                    CrestSSSStrength = 0f;
                    CrestFoamThreshold = 0.75f;
                    CrestFoamStrength = 0f;

                    WaveSpeed = 0.44f;
                    FlowNormalScale = 1.65f;
                    FlowStreakStrength = 0.56f;

                    ShoreFoamWidth = 0.22f;
                    ShoreFoamStrength = 0.68f;
                    SwashWaveSpeed = 1.25f;
                    SwashFoamIntensity = 0.58f;
                    ObstacleWakeStrength = 0.78f;
                    ShoreFoamColor = new Color(0.88f, 0.93f, 0.96f, 0.34f);
                    WetBandWidth = 0.38f;
                    WetBandDarken = 0.12f;
                    break;

                default: // LegacyRiverEnhanced
                    ClarityMode01 = 0f;
                    EnableGerstnerAndTess = true;
                    EnableWaveNormalMap = true;
                    EnableRefractionDepthGuard = true;
                    EnableDynamicInteract = true;
                    EnableForwardCaustics = true;
                    EnableDielectricFresnel = true;
                    EnableSubmergeLens = true;
                    CapillaryWaveStrength = 0.65f;
                    ShoreWetClearcoatStrength = 0.78f;

                    ShallowColor = new Color(0.31f, 0.52f, 0.60f, 0.42f);
                    DeepColor = new Color(0.08f, 0.22f, 0.35f, 0.90f);
                    AbsorptionCoeff = 0.85f;
                    ShoreTransparentDepth = 0.56f;
                    TurbidityStrength = 0.78f;
                    AlgaeStrength = 0.56f;
                    TurbidShallowColor = new Color(0.28f, 0.30f, 0.16f, 1f);
                    TurbidDeepColor = new Color(0.11f, 0.14f, 0.07f, 1f);
                    AlgaeMatColor = new Color(0.24f, 0.33f, 0.12f, 1f);
                    CausticsIntensity = 0.46f;
                    CausticsChromatic = 0.004f;
                    RefractionStrength = 0.016f;

                    GerstnerAmplitude = 0.135f;
                    GerstnerSteepness = 0.56f;
                    GerstnerWavelength = 5.8f;
                    GerstnerSpeed = 1.32f;
                    WaveNormalTilingA = 0.20f;
                    WaveNormalTilingB = 0.52f;
                    WaveNormalStrengthA = 1.12f;
                    WaveNormalStrengthB = 0.88f;
                    WaveScale = 0.78f;
                    WaveNormalStrength = 0.52f;
                    WaveMicroScale = 3.6f;
                    WaveMicroStrength = 0.56f;
                    SpecRoughness = 0.030f;
                    SpecIntensity = 2.05f;
                    CrestSSSColor = new Color(0.18f, 0.52f, 0.54f, 1f);
                    CrestSSSStrength = 0.32f;
                    CrestFoamThreshold = 0.48f;
                    CrestFoamStrength = 0.68f;

                    WaveSpeed = 0.96f;
                    FlowNormalScale = 2.65f;
                    FlowStreakStrength = 0.85f;

                    ShoreFoamWidth = 0.52f;
                    ShoreFoamStrength = 1.00f;
                    SwashWaveSpeed = 1.95f;
                    SwashFoamIntensity = 0.95f;
                    ObstacleWakeStrength = 1.12f;
                    ShoreFoamColor = new Color(0.96f, 0.98f, 1.00f, 0.95f);
                    WetBandWidth = 0.45f;
                    WetBandDarken = 0.18f;
                    break;
            }
        }

        public void ApplyLiveShaderGlobals()
        {
            ActiveProfile = this;
            Shader.SetGlobalVector(TuneFlagsId, new Vector4(
                EnableLiveOverride ? 1f : 0f,
                Mathf.Clamp01(ClarityMode01),
                EnableGerstnerAndTess ? 1f : 0f,
                EnableWaveNormalMap ? 1f : 0f));
            Shader.SetGlobalVector(TuneWavesId, new Vector4(
                WaveAmplitudeMul,
                WaveNormalMul,
                FlowSpeedMul,
                FlowStreakStrength));
            Shader.SetGlobalVector(TuneFoamId, new Vector4(
                ShoreFoamWidth,
                ShoreFoamStrength,
                SwashFoamIntensity,
                ObstacleWakeStrength));
            Shader.SetGlobalVector(TuneClarityId, new Vector4(
                AbsorptionCoeff,
                TurbidityStrength,
                AlgaeStrength,
                CausticsIntensity));
            Shader.SetGlobalVector(TuneLookId, new Vector4(
                SpecIntensity,
                RefractionStrength,
                EnableRefractionDepthGuard ? 1f : 0f,
                CrestFoamStrength));
            Shader.SetGlobalVector(TunePhysId, new Vector4(
                EnableForwardCaustics ? 1f : 0f,
                EnableDielectricFresnel ? 1f : 0f,
                CapillaryWaveStrength,
                ShoreWetClearcoatStrength));

            TerrainWaterInteractSystem.GlobalEnabled = EnableDynamicInteract;
            TerrainWaterInteractSystem.CapillaryStrength = CapillaryWaveStrength;
            if (PhysicsSimCompute != null)
            {
                TerrainWaterInteractSystem.OverrideComputeShader = PhysicsSimCompute;
            }
            TerrainWaterSubmergeLensSystem.GlobalEnabled = EnableSubmergeLens;
        }

        public static void ClearLiveOverride()
        {
            Shader.SetGlobalVector(TuneFlagsId, Vector4.zero);
            Shader.SetGlobalVector(TunePhysId, new Vector4(1f, 1f, 0.95f, 0.92f));
        }

        public void ApplyToMaterial(Material mat)
        {
            if (!mat) return;

            float waveAmpEff = EnableGerstnerAndTess ? GerstnerAmplitude * WaveAmplitudeMul : 0f;
            float flowSpeedEff = WaveSpeed * FlowSpeedMul;
            float gerstnerSpeedEff = GerstnerSpeed * FlowSpeedMul;

            SetFloat(mat, "_TessEnable", EnableGerstnerAndTess ? 1f : 0f);
            SetFloat(mat, "_TessMaxFactor", TessMaxFactor);
            SetFloat(mat, "_TessMinDist", 12f);
            SetFloat(mat, "_TessMaxDist", 95f);

            SetFloat(mat, "_GerstnerEnable", EnableGerstnerAndTess ? 1f : 0f);
            SetFloat(mat, "_GerstnerAmplitude", waveAmpEff);
            SetFloat(mat, "_GerstnerSteepness", GerstnerSteepness);
            SetFloat(mat, "_GerstnerWavelength", GerstnerWavelength);
            SetFloat(mat, "_GerstnerSpeed", gerstnerSpeedEff);
            SetVector(mat, "_WaveA", new Vector4(0.84f, 0.54f, 1.00f, 1.00f));
            SetVector(mat, "_WaveB", new Vector4(0.29f, -0.96f, 0.72f, 0.713f));
            SetVector(mat, "_WaveC", new Vector4(-0.73f, 0.68f, 0.56f, 0.447f));
            SetVector(mat, "_WaveD", new Vector4(0.97f, -0.24f, 0.44f, 0.289f));
            SetVector(mat, "_WaveE", new Vector4(-0.41f, -0.91f, 0.34f, 0.193f));
            SetVector(mat, "_WaveF", new Vector4(-0.92f, -0.39f, 0.26f, 0.137f));

            SetFloat(mat, "_UseWaveNormalMap", EnableWaveNormalMap ? 1f : 0f);
            SetFloat(mat, "_WaveNormalTilingA", WaveNormalTilingA);
            SetFloat(mat, "_WaveNormalTilingB", WaveNormalTilingB);
            SetFloat(mat, "_WaveNormalStrengthA", WaveNormalStrengthA * WaveNormalMul);
            SetFloat(mat, "_WaveNormalStrengthB", WaveNormalStrengthB * WaveNormalMul);
            SetFloat(mat, "_WaveScale", WaveScale);
            SetFloat(mat, "_WaveNormalStrength", WaveNormalStrength * WaveNormalMul);
            SetFloat(mat, "_WaveMicroScale", WaveMicroScale);
            SetFloat(mat, "_WaveMicroStrength", WaveMicroStrength * WaveNormalMul);

            SetFloat(mat, "_WaveSpeed", flowSpeedEff);
            SetFloat(mat, "_FlowNormalScale", FlowNormalScale);
            SetFloat(mat, "_FlowStreakStrength", FlowStreakStrength);

            SetFloat(mat, "_ShoreFoamWidth", ShoreFoamWidth);
            SetFloat(mat, "_ShoreFoamStrength", ShoreFoamStrength);
            SetFloat(mat, "_SwashWaveSpeed", SwashWaveSpeed * Mathf.Max(0.25f, FlowSpeedMul));
            SetFloat(mat, "_SwashFoamIntensity", SwashFoamIntensity);
            SetFloat(mat, "_ObstacleWakeStrength", ObstacleWakeStrength);
            SetColor(mat, "_ShoreFoamColor", ShoreFoamColor);
            SetFloat(mat, "_WetBandWidth", WetBandWidth);
            SetFloat(mat, "_WetBandDarken", WetBandDarken);

            SetColor(mat, "_ShallowColor", ShallowColor);
            SetColor(mat, "_DeepColor", DeepColor);
            SetColor(mat, "_TurbidShallowColor", TurbidShallowColor);
            SetColor(mat, "_TurbidDeepColor", TurbidDeepColor);
            SetColor(mat, "_AlgaeMatColor", AlgaeMatColor);
            SetColor(mat, "_CrestSSSColor", CrestSSSColor);
            SetFloat(mat, "_CrestSSSStrength", CrestSSSStrength);
            SetFloat(mat, "_CrestFoamThreshold", CrestFoamThreshold);
            SetFloat(mat, "_CrestFoamStrength", CrestFoamStrength);
            SetFloat(mat, "_AbsorptionCoeff", AbsorptionCoeff);
            SetFloat(mat, "_ShoreTransparentDepth", ShoreTransparentDepth);
            SetFloat(mat, "_TurbidityStrength", TurbidityStrength);
            SetFloat(mat, "_AlgaeStrength", AlgaeStrength);
            SetFloat(mat, "_CausticsIntensity", CausticsIntensity);
            SetFloat(mat, "_UseCausticsMap", EnableWaveNormalMap ? 1f : 0f);
            SetFloat(mat, "_CausticsChromatic", CausticsChromatic);
            SetFloat(mat, "_SpecRoughness", SpecRoughness);
            SetFloat(mat, "_SpecIntensity", SpecIntensity);
            SetFloat(mat, "_EnableRefraction", 1f);
            SetFloat(mat, "_RefractionStrength", RefractionStrength);
            SetFloat(mat, "_RefractionDepthGuard", EnableRefractionDepthGuard ? 1f : 0f);

            TerrainWaterInteractSystem.GlobalEnabled = EnableDynamicInteract;
            TerrainWaterInteractSystem.CapillaryStrength = CapillaryWaveStrength;
            if (PhysicsSimCompute != null)
            {
                TerrainWaterInteractSystem.OverrideComputeShader = PhysicsSimCompute;
            }
            TerrainWaterSubmergeLensSystem.GlobalEnabled = EnableSubmergeLens;
            Shader.SetGlobalVector(TunePhysId, new Vector4(
                EnableForwardCaustics ? 1f : 0f,
                EnableDielectricFresnel ? 1f : 0f,
                CapillaryWaveStrength,
                ShoreWetClearcoatStrength));
        }

        private void OnValidate()
        {
            if (EnableLiveOverride)
            {
                ApplyLiveShaderGlobals();
            }
        }

        private static void SetFloat(Material mat, string prop, float value)
        {
            if (mat.HasProperty(prop)) mat.SetFloat(prop, value);
        }

        private static void SetColor(Material mat, string prop, Color value)
        {
            if (mat.HasProperty(prop)) mat.SetColor(prop, value);
        }

        private static void SetVector(Material mat, string prop, Vector4 value)
        {
            if (mat.HasProperty(prop)) mat.SetVector(prop, value);
        }
    }
}
