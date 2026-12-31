using System;
using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 四套内置一键风格对比预设枚举（纯 UnityEngine 层，0 BinGames.Sim 依赖，可整套移植至任意项目）。
    /// </summary>
    public enum TerrainEcologyVisualPreset : byte
    {
        GhibliPrairieDefault = 0, // 吉卜力默认草原河谷
        DenseForestValley = 1,    // 茂密森林河谷
        RockyBraidedShoal = 2,    // 粗犷多岩辫状浅滩
        WildOvergrownMeadow = 3,  // 荒野高草深返野
    }

    /// <summary>
    /// 两套可一键切换的非草非水场景构图风格预设（纯 UnityEngine 层，与 4 套生态预设正交叠加）。
    /// </summary>
    public enum TerrainCompositionStyleVisualPreset : byte
    {
        StylizedOrganizedSemiReal = 0, // 预设 A · 半写实艺术整理（推荐默认）
        CleanStylizedPrairie = 1,      // 预设 B · 清爽风格化（备选）
    }

    /// <summary>
    /// 独立可移植的后人类自然生态规则与实时调参配置资产（60 项全开放参数，按 8 大主题中文分组）。
    /// - 零业务/Sim 程序集依赖：纯 UnityEngine 层，编译顺序最先，可随时独立拷给其他游戏；
    /// - 画面/材质参数通过 ApplyLiveShaderGlobals() 推送全部 _Eco* 全局 Uniform（0ms 即时生效）；
    /// - 规则参数通过 OnLiveParamsChanged / OnTileParamsChanged / OnRegenerateTerrainRequested 事件低耦合通知 Burst 侧同步。
    /// </summary>
    [CreateAssetMenu(fileName = "planet_earth_ecology_profile", menuName = "BinGames/地形/自然生态规则与调参配置 (TerrainEcologyProfile)")]
    public sealed class TerrainEcologyProfile : ScriptableObject
    {
        public const string DefaultAssetPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_ecology_profile.asset";

        // ── 全部 _Eco* 全局 Shader Uniform 静态 PropertyID 契约（供 @shader-lookdev 直接消费） ──
        public static readonly int PropEcoEnabled = Shader.PropertyToID("_EcoEnabled");
        public static readonly int PropEcoSoilBareCutoff = Shader.PropertyToID("_EcoSoilBareCutoff");
        public static readonly int PropEcoBareThreshold = Shader.PropertyToID("_EcoBareThreshold");
        public static readonly int PropEcoBareSharpness = Shader.PropertyToID("_EcoBareSharpness");
        public static readonly int PropEcoCutbankCavityAO = Shader.PropertyToID("_EcoCutbankCavityAO");
        public static readonly int PropEcoCutbankWetRise = Shader.PropertyToID("_EcoCutbankWetRise");
        public static readonly int PropEcoBarAnisoRatio = Shader.PropertyToID("_EcoBarAnisoRatio");
        public static readonly int PropEcoBarFlowFreq = Shader.PropertyToID("_EcoBarFlowFreq");
        public static readonly int PropEcoActiveBedHand = Shader.PropertyToID("_EcoActiveBedHand");
        public static readonly int PropEcoShoreWetDarken = Shader.PropertyToID("_EcoShoreWetDarken");
        public static readonly int PropEcoShoreWetSmooth = Shader.PropertyToID("_EcoShoreWetSmooth");
        public static readonly int PropEcoUnderstoryLitter = Shader.PropertyToID("_EcoUnderstoryLitter");
        public static readonly int PropEcoUnderstoryMoss = Shader.PropertyToID("_EcoUnderstoryMoss");
        public static readonly int PropEcoUnderstoryAO = Shader.PropertyToID("_EcoUnderstoryAO");
        public static readonly int PropEcoNurseLogMoss = Shader.PropertyToID("_EcoNurseLogMoss");
        public static readonly int PropEcoGrassRing0M = Shader.PropertyToID("_EcoGrassRing0M");
        public static readonly int PropEcoGrassRing1M = Shader.PropertyToID("_EcoGrassRing1M");
        public static readonly int PropEcoRoadHalfGauge = Shader.PropertyToID("_EcoRoadHalfGauge");
        public static readonly int PropEcoRoadRutHalfW = Shader.PropertyToID("_EcoRoadRutHalfW");
        public static readonly int PropEcoRoadPersist = Shader.PropertyToID("_EcoRoadPersist");
        public static readonly int PropEcoRoadEncroach = Shader.PropertyToID("_EcoRoadEncroach");
        public static readonly int PropEcoRuinMoss = Shader.PropertyToID("_EcoRuinMoss");
        public static readonly int PropEcoShadowBlue = Shader.PropertyToID("_EcoShadowBlue");
        public static readonly int PropEcoFogStartM = Shader.PropertyToID("_EcoFogStartM");
        public static readonly int PropEcoCanopySmooth = Shader.PropertyToID("_EcoCanopySmooth");
        public static readonly int PropEcoCanopySSS = Shader.PropertyToID("_EcoCanopySSS");
        public static readonly int PropEcoWindDir = Shader.PropertyToID("_EcoWindDir");
        public static readonly int PropEcoCloudStrength = Shader.PropertyToID("_EcoCloudStrength");
        public static readonly int PropEcoCloudScaleM = Shader.PropertyToID("_EcoCloudScaleM");
        public static readonly int PropEcoGrassWaveSSS = Shader.PropertyToID("_EcoGrassWaveSSS");
        public static readonly int PropEcoWaterCaustics = Shader.PropertyToID("_EcoWaterCaustics");
        public static readonly int PropEcoPostSaturation = Shader.PropertyToID("_EcoPostSaturation");
        public static readonly int PropEcoPostContrast = Shader.PropertyToID("_EcoPostContrast");
        public static readonly int PropEcoSunIntensity = Shader.PropertyToID("_EcoSunIntensity");
        public static readonly int PropEcoWindFieldParams = Shader.PropertyToID("_EcoWindFieldParams");
        public static readonly int PropEcoWindPatchParams = Shader.PropertyToID("_EcoWindPatchParams");
        public static readonly int PropEcoAlpineSnowParams = Shader.PropertyToID("_EcoAlpineSnowParams");
        public static readonly int PropEcoHeightFogParams = Shader.PropertyToID("_EcoHeightFogParams");
        public static readonly int PropEcoGrassFlowParams = Shader.PropertyToID("_EcoGrassFlowParams");
        public static readonly int PropEcoGrassSheenParams = Shader.PropertyToID("_EcoGrassSheenParams");
        public static readonly int PropEcoCutbankSatScale = Shader.PropertyToID("_EcoCutbankSatScale");
        public static readonly int PropEcoCutbankMinAmbient = Shader.PropertyToID("_EcoCutbankMinAmbient");
        public static readonly int PropEcoReedPlumeMaxSat = Shader.PropertyToID("_EcoReedPlumeMaxSat");
        public static readonly int PropEcoBareBreakup = Shader.PropertyToID("_EcoBareBreakup");
        public static readonly int PropEcoSilhouetteSimplify = Shader.PropertyToID("_EcoSilhouetteSimplify");

        public static Vector2 ActiveWindDir { get; private set; } = new Vector2(0.819152f, 0.573576f); // 35°
        public static TerrainEcologyProfile ActiveProfile { get; private set; }

        // ── 低耦合回调桥（供调参台与不同场景/不同游戏零耦合对接） ──
        public static event Action<TerrainEcologyProfile> OnLiveParamsChanged;
        public static event Action<TerrainEcologyProfile> OnTileParamsChanged;
        public static event Action<TerrainEcologyProfile> OnRegenerateTerrainRequested;
        public static event Action<TerrainEcologyProfile> OnCaptureCompareRequested;

        public string PresetLabel = "3A写实默认草原河谷";
        public string CompositionStyleLabel = "半写实艺术整理";

        [Header("1. 地质产土、裸斑与重力碎石 (ECO-R01 / R02)")]
        [Tooltip("谷底最大稳态土层深度(m) [RegenTerrain]")]
        [Range(0.80f, 2.60f)] public float SoilMaxDepthM = 1.60f;
        [Tooltip("裸岩露头土深门禁(m) [Guard: 建议 0.08~0.18] [RegenTerrain]")]
        [Range(0.04f, 0.30f)] public float SoilBareCutoffM = 0.12f;
        [Tooltip("深根阔叶大树最低土深(m) [Guard: 建议 0.35~0.60] [RegenTerrain]")]
        [Range(0.20f, 0.80f)] public float SoilTreeMinDepthM = 0.45f;
        [Tooltip("陡坡土层蠕移流失速率（越大山肩越易露岩）[RegenTerrain]")]
        [Range(1.20f, 4.50f)] public float SoilSlopeDecayLambda = 2.60f;
        [Tooltip("凸肩剥蚀与凹洼积土的对比强度 [RegenTerrain]")]
        [Range(0.15f, 1.00f)] public float SoilCurvWeight = 0.55f;
        [Tooltip("草原无草裸斑出现阈值（越低裸斑越多）[LiveShader + LiveTile]")]
        [Range(0.30f, 0.85f)] public float BarePatchThreshold = 0.58f;
        [Tooltip("裸斑尖角锯齿高度混合锐度（越低边缘越锋利）[LiveShader]")]
        [Range(0.04f, 0.22f)] public float BareEdgeSharpness = 0.09f;
        [Tooltip("裸斑区风化碎石簇与顺坡母子岩密度倍率 [LiveTile]")]
        [Range(0.00f, 2.50f)] public float ScreeClusterDensity = 1.00f;

        [Header("2. 河流曲流、内凹断层与辫状砾石洲 (ECO-R03 / R04)")]
        [Tooltip("外弯掏蚀中心相对几何弯顶的下游滞后比 [Guard: 建议 0.15~0.35] [RegenTerrain]")]
        [Range(0.05f, 0.45f)] public float MeanderLagRatio = 0.25f;
        [Tooltip("外弯触发内凹悬挑断层模块的曲率阈值 [RegenTerrain]")]
        [Range(-0.50f, -0.10f)] public float CutbankMinBendCurv = -0.25f;
        [Tooltip("悬挑草唇下方内凹掏蚀阴影腔深度 [LiveShader]")]
        [Range(0.15f, 0.60f)] public float CutbankCavityAO = 0.32f;
        [Tooltip("断层崖脚水际毛细湿润上升高度(m) [LiveShader]")]
        [Range(0.15f, 1.20f)] public float CutbankWetRiseM = 0.55f;
        [Tooltip("砾石洲沿水流方向拉伸长宽比 L:W [LiveShader + RegenTerrain]")]
        [Range(2.00f, 6.50f)] public float BarAnisoRatio = 4.50f;
        [Tooltip("砾石洲沿流向尺度频率 [LiveShader + RegenTerrain]")]
        [Range(0.03f, 0.14f)] public float BarFlowFreqAlong = 0.06f;
        [Tooltip("活水冲刷河床强制零草高差红线(m) [Guard: 建议 >=0.12] [LiveTile + RegenTerrain]")]
        [Range(0.05f, 0.35f)] public float ActiveBedNoGrassHandM = 0.15f;
        [Tooltip("水线毛细浸润湿带反照率压暗系数 [LiveShader]")]
        [Range(0.42f, 0.85f)] public float ShoreWetDarken = 0.62f;
        [Tooltip("水线毛细湿润带高光光滑度 [LiveShader]")]
        [Range(0.45f, 0.95f)] public float ShoreWetSmoothness = 0.82f;

        [Header("3. 森林核化聚生、4 树种生态位与自疏龄级 (ECO-R05 / R06)")]
        [Tooltip("林团世界对齐核化网格间距(m) [RegenTerrain]")]
        [Range(24.0f, 64.0f)] public float CopseGridSizeM = 40.0f;
        [Tooltip("草原树林团块总体出现密度倍率 [RegenTerrain]")]
        [Range(0.00f, 2.20f)] public float CopseDensityScale = 1.00f;
        [Tooltip("单个自然团块内最大树木株数 [RegenTerrain]")]
        [Range(3, 18)] public int CopseMaxTrees = 10;
        [Tooltip("Yoda 自疏树冠排斥系数 [Guard: 建议 >=0.80 防树冠糊成团] [RegenTerrain]")]
        [Range(0.65f, 1.15f)] public float SelfThinningExclK = 0.85f;
        [Tooltip("团块中心老巨树核心圈半径占比 [RegenTerrain]")]
        [Range(0.15f, 0.50f)] public float AgeCohortCoreRatio = 0.32f;
        [Tooltip("最外圈幼树基础缩放比例 [RegenTerrain]")]
        [Range(0.28f, 0.65f)] public float SaplingOuterScale = 0.45f;
        [Tooltip("河岸垂枝柳/赤杨生态位权重 [RegenTerrain]")]
        [Range(0.00f, 2.00f)] public float RiparianWillowWeight = 1.00f;
        [Tooltip("阶地/路缘纤细白桦生态位权重 [RegenTerrain]")]
        [Range(0.00f, 2.00f)] public float BirchPioneerWeight = 1.00f;
        [Tooltip("高坡/阳坡耐旱苍松生态位权重 [RegenTerrain]")]
        [Range(0.00f, 2.00f)] public float UplandPineWeight = 1.00f;

        [Header("4. 树冠抑草、林下腐殖与倒木微生境 (ECO-R07 / R08)")]
        [Tooltip("树冠下主草自然稀疏抑草比例（默认 0.62 保留约 28%–42% 稀疏矮草）[LiveTile]")]
        [Range(0.25f, 0.95f)] public float CanopyGrassSuppressMax = 0.62f;
        [Tooltip("树下抑草与落叶腐殖带外扩冠径倍数 [RegenTerrain]")]
        [Range(0.85f, 1.45f)] public float CanopyDriplineExpand = 1.08f;
        [Tooltip("林下枯叶腐殖暗土混入强度 [LiveShader]")]
        [Range(0.20f, 1.80f)] public float UnderstoryLitterGain = 0.68f;
        [Tooltip("林下北坡/湿润侧青苔混合浓度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float UnderstoryMossBoost = 0.45f;
        [Tooltip("树冠阴影区地表微暗柔光系数 [LiveShader]")]
        [Range(0.62f, 0.96f)] public float UnderstoryAO = 0.88f;
        [Tooltip("老龄林倒木与枯立木占总树点数比例 [RegenTerrain]")]
        [Range(0.00f, 0.18f)] public float DeadwoodRatio = 0.075f;
        [Tooltip("倒木顶面湿润青苔披覆强度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float NurseLogMossWeight = 0.75f;

        [Header("5. 镜头加密草、3 类“不合群草”与护石微生境 (ECO-R02 / R09)")]
        [Tooltip("镜头近景 Ring0 高密草加密倍率（相对一期）[LiveTile]")]
        [Range(1.00f, 5.00f)] public float GrassRing0DensityMult = 3.60f;
        [Tooltip("近景高密草环地距半径(m) [LiveTile + LiveShader]")]
        [Range(24.0f, 60.0f)] public float GrassRing0RadiusM = 42.0f;
        [Tooltip("中景过渡草环地距半径(m) [LiveTile + LiveShader]")]
        [Range(55.0f, 100.0f)] public float GrassRing1RadiusM = 74.0f;
        [Tooltip("异质草① 4 色自然高草与野麦穗占比 [LiveTile]")]
        [Range(0.00f, 0.28f)] public float WildWheatRatio = 0.15f;
        [Tooltip("异质草② 水岸与古河槽深绿高莎草密度倍率 [LiveTile]")]
        [Range(0.00f, 2.20f)] public float RiparianSedgeDensity = 1.00f;
        [Tooltip("异质草③ 草原零星克制细碎野花占比 [LiveTile]")]
        [Range(0.00f, 0.12f)] public float WildflowerDriftDensity = 0.016f;
        [Tooltip("林缘过渡带高杂草与野花跃迁倍率 [LiveTile]")]
        [Range(0.80f, 2.20f)] public float EcotoneForbBoost = 1.35f;
        [Tooltip("巨岩背阴脚护卫草增高倍率（绝不剃秃环）[LiveTile]")]
        [Range(1.00f, 2.10f)] public float NurseRockHeightBoost = 1.55f;

        [Header("6. 荒废双道车辙与百年遗迹返野 (ECO-R11 / R12)")]
        [Tooltip("标准车辆双道车辙半轮距(m) [Guard: 建议 0.72~0.82 对应 1.5m 轮距] [LiveShader + RegenTerrain]")]
        [Range(0.55f, 0.95f)] public float RoadHalfGaugeM = 0.75f;
        [Tooltip("单条车辙半宽(m) [LiveShader + RegenTerrain]")]
        [Range(0.12f, 0.30f)] public float RoadRutHalfWidthM = 0.18f;
        [Tooltip("废弃车辙整体留存显隐度（越低越若隐若现）[LiveShader + LiveTile]")]
        [Range(0.10f, 1.00f)] public float RoadBasePersist = 0.55f;
        [Tooltip("车辙边缘高频锯齿杂草侵入撕裂幅度(m) [LiveShader]")]
        [Range(0.02f, 0.24f)] public float RoadGrassEncroachM = 0.11f;
        [Tooltip("显露车辙底压实土对草海的抑制率 [LiveTile]")]
        [Range(0.30f, 0.98f)] public float RoadRutGrassSuppress = 0.82f;
        [Tooltip("人类离开年数（宏观推演林草演替返野程度）[RegenTerrain]")]
        [Range(15.0f, 150.0f)] public float WorldAbandonYears = 65.0f;
        [Tooltip("残桥/废墟青苔与缝隙老化覆盖度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float RuinMossStrength = 0.70f;

        [Header("7. 3A 写实日照光影、色调与树冠着色 (ECO-R05 / R10)")]
        [Tooltip("全局 ACES 后处理画面饱和度（默认 +0.5 明朗写实自然色）[LiveShader]")]
        [Range(-6.0f, 12.0f)] public float PostSaturation = 0.5f;
        [Tooltip("全局 ACES 后处理明暗对比度（默认 9.5 通透不过压暗部）[LiveShader]")]
        [Range(4.0f, 18.0f)] public float PostContrast = 9.5f;
        [Tooltip("晴朗 3A 写实暖阳主方向光强度（默认 3.05，兼顾 55° 瓷白机甲可读性）[LiveShader]")]
        [Range(1.80f, 4.00f)] public float SunIntensity = 3.05f;
        [Tooltip("阴影冷青天光偏色强度（克制写实，防阴影洗白）[LiveShader]")]
        [Range(0.00f, 1.20f)] public float ShadowBlueShift = 0.32f;
        [Tooltip("远景自然空气透视起雾距离(m) [LiveShader]")]
        [Range(60.0f, 260.0f)] public float DayFogStartM = 165.0f;
        [Tooltip("树冠轻度法线柔化度（低值 0.18 保真实枝叶立体明暗，拒绝球面气球）[LiveShader]")]
        [Range(0.00f, 0.95f)] public float CanopyNormalSmooth = 0.18f;
        [Tooltip("树冠受光边缘自然透光 SSS 强度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float CanopySSSStrength = 0.36f;

        [Header("8. 动态自然氛围与盛行风微气候 (ECO-R04 / R09 / R10)")]
        [Tooltip("区域盛行风向角(度，统一联动草浪/云影/旗形树/风倒木) [LiveShader + RegenTerrain]")]
        [Range(0.0f, 360.0f)] public float PrevailingWindYawDeg = 35.0f;
        [Tooltip("大尺度流动云影白天压暗强度（夜间自动归零）[LiveShader]")]
        [Range(0.00f, 0.65f)] public float CloudShadowStrength = 0.28f;
        [Tooltip("大尺度流动云影单云团直径(m) [LiveShader]")]
        [Range(120.0f, 450.0f)] public float CloudScaleM = 340.0f;
        [Tooltip("35~65m 风吹麦浪波峰暖柠金 SSS 透光强度 [LiveShader]")]
        [Range(0.00f, 0.80f)] public float GrassWaveSSS = 0.38f;
        [Tooltip("浅滩水底双层实时焦散强度（夜间自动归零）[LiveShader]")]
        [Range(0.00f, 0.90f)] public float WaterCausticsIntensity = 0.42f;

        [Header("9. 阵风倒伏、阿尔卑斯雪峰高度雾与写实后期活体特效")]
        [Tooltip("持续基础风压倾角权重 [LiveShader]")]
        [Range(0.00f, 0.65f)] public float WindBaseLean = 0.22f;
        [Tooltip("不稳定阵风强倒伏波动强度 [LiveShader]")]
        [Range(0.00f, 1.50f)] public float WindGustStrength = 0.78f;
        [Tooltip("阵风推进速度(m/s) [LiveShader]")]
        [Range(0.50f, 10.00f)] public float WindGustSpeed = 3.80f;
        [Tooltip("相邻片区风向最大偏转角(度，限幅 <=70° 杜绝 180° 反向冲突) [LiveShader]")]
        [Range(15.0f, 70.0f)] public float WindMaxDeflectDeg = 62.0f;
        [Tooltip("全局主风向缓慢漂移速度 [LiveShader]")]
        [Range(0.005f, 0.25f)] public float WindDriftSpeed = 0.055f;
        [Tooltip("阿尔卑斯积雪起始海拔高度(m) [LiveShader]")]
        [Range(10.0f, 75.0f)] public float AlpineSnowLineY = 38.0f;
        [Tooltip("陡峭绝壁自然露岩坡度阈值（1-N.y，0.30 约 >45° 必露暗岩）[LiveShader]")]
        [Range(0.15f, 0.95f)] public float AlpineSnowSlopeMax = 0.30f;
        [Tooltip("山峰积雪覆盖强度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float AlpineSnowStrength = 0.92f;
        [Tooltip("岩壁棱角折面明暗强度 [LiveShader]")]
        [Range(0.00f, 1.00f)] public float AlpineRockFacetStrength = 0.72f;
        [Tooltip("低谷高度空气透视雾衰减系数 [LiveShader]")]
        [Range(0.002f, 0.080f)] public float HeightFogFalloff = 0.018f;
        [Tooltip("低谷高度空气透视雾最大浓度 [LiveShader]")]
        [Range(0.00f, 0.90f)] public float HeightFogMaxOpacity = 0.55f;
        [Tooltip("写实 ACES 全局画面曝光微调 [LiveShader]")]
        [Range(-1.00f, 1.00f)] public float PostExposure = 0.08f;
        [Tooltip("克制泛光强度（仅提亮水面波光与自发光）[LiveShader]")]
        [Range(0.00f, 0.80f)] public float PostBloomIntensity = 0.28f;
        [Tooltip("柔和四角暗角强度 [LiveShader]")]
        [Range(0.00f, 0.45f)] public float PostVignetteIntensity = 0.15f;
        [Tooltip("随风飘落树叶与花瓣密度倍率 [LiveShader]")]
        [Range(0.00f, 2.00f)] public float AmbientLeavesDensity = 1.00f;
        [Tooltip("草原贴地滚动风滚草密度倍率 [LiveShader]")]
        [Range(0.00f, 2.00f)] public float AmbientTumbleweedDensity = 1.00f;

        [Header("10. 风吹麦浪静态流场、3D 湍流与双路丝绸高光")]
        [Tooltip("多层扭曲噪声静态风梳流场梳理强度 [LiveShader]")]
        [Range(0.00f, 1.50f)] public float GrassFlowStrength = 0.88f;
        [Tooltip("静态风梳流场波纹跨度(m) [LiveShader]")]
        [Range(8.0f, 60.0f)] public float GrassFlowScaleM = 12.0f;
        [Tooltip("风梳亮脊拱起与暗缝露根对比度 [LiveShader]")]
        [Range(0.00f, 1.20f)] public float GrassRidgeContrast = 0.82f;
        [Tooltip("连续 3D 阵风湍流波带尺度(m) [LiveShader]")]
        [Range(10.0f, 80.0f)] public float GrassTurbulenceScaleM = 16.0f;
        [Tooltip("Kajiya-Kay 阳光暖橄榄金草尖丝绸高光强度（建议 <=1.00 保瓷白机甲可读性）[LiveShader]")]
        [Range(0.00f, 1.80f)] public float GrassSilkSpecStrength = 0.78f;
        [Tooltip("Kajiya-Kay 天光冷青丝绒副高光强度 [LiveShader]")]
        [Range(0.00f, 1.20f)] public float GrassSkySheenStrength = 0.52f;

        [Header("11. 场景构图留白、三级林缘与边缘藏缝 (ECO-R13~R15 / R17)")]
        [Tooltip("开阔草原目标留白比例 [LiveTile + RegenTerrain]")]
        [Range(0.50f, 0.90f)] public float OpenMeadowWhitespaceRatio = 0.72f;
        [Tooltip("中大型非草道具向林缘/路弯/岩脚/水湾/遗迹锚点聚拢强度 [LiveTile]")]
        [Range(0.20f, 1.00f)] public float EdgeAnchorClustering = 0.70f;
        [Tooltip("树林大中小三级体量高度离散差 [RegenTerrain]")]
        [Range(0.10f, 0.40f)] public float ForestTierHeightSpread = 0.24f;
        [Tooltip("林缘外圈面向草坡弧段灌木裙覆盖率 [LiveTile]")]
        [Range(0.20f, 0.85f)] public float ForestEdgeShrubSkirtRatio = 0.58f;
        [Tooltip("陡坎顶沿低灌木与垂藤遮缝率 [LiveTile]")]
        [Range(0.20f, 0.80f)] public float CutbankTopHideRatio = 0.55f;
        [Tooltip("陡坎脚半埋滚石与碎石裙密度 [LiveTile]")]
        [Range(0.30f, 1.80f)] public float CutbankBaseRubbleDensity = 1.10f;
        [Tooltip("陡坎材质去黄压暗系数（避免刺眼亮黄）[LiveShader]")]
        [Range(0.45f, 1.20f)] public float CutbankSaturationScale = 0.78f;
        [Tooltip("陡坎背阴面最低环境光底线（消灭死黑炭条）[LiveShader]")]
        [Range(0.25f, 0.72f)] public float CutbankMinAmbientFloor = 0.42f;
        [Tooltip("每组岩石群最少贴身子岩数量（告别孤立灰土豆）[LiveTile]")]
        [Range(1, 4)] public int RockClusterMinChildren = 2;
        [Tooltip("岩石距道路中心额外安全净距(m) [Guard] [LiveTile + RegenTerrain]")]
        [Range(0.50f, 2.00f)] public float RockRoadClearanceM = 0.90f;

        [Header("12. 雪线绝生区、河岸聚团与故事引导 (ECO-R16~R19)")]
        [Tooltip("高山雪线绝生海拔(m)：以上 100% 禁生植被/栅栏/杂物 [Guard] [LiveTile + RegenTerrain]")]
        [Range(9.5f, 15.0f)] public float SnowlineNoFloraY = 11.5f;
        [Tooltip("陡岩禁生坡度阈值(度)：以上 100% 禁生立式植物 [Guard] [LiveTile]")]
        [Range(26.0f, 45.0f)] public float SteepRockNoFloraSlopeDeg = 34.0f;
        [Tooltip("尖山包棱角岩块三阶包覆密度 [RegenTerrain]")]
        [Range(0.30f, 1.60f)] public float CragArmorClusterDensity = 1.00f;
        [Tooltip("河岸挺水植物允许覆盖占比（留白 55%~65%）[LiveTile]")]
        [Range(0.15f, 0.70f)] public float BankFloraClusterCoverage = 0.40f;
        [Tooltip("芦苇羽穗去荧光饱和度上限 [LiveShader]")]
        [Range(0.18f, 0.55f)] public float ReedPlumeMaxSat = 0.34f;
        [Tooltip("路弯/桥头/坡缘故事引导点缀稀疏度 [LiveTile]")]
        [Range(0.00f, 1.50f)] public float RoadsideStoryDensity = 0.65f;
        [Tooltip("地面裸斑去正圆破碎度 [LiveShader]")]
        [Range(0.20f, 0.85f)] public float BarePatchBreakupStrength = 0.55f;
        [Tooltip("场景整体轮廓概括度开关（0=写实细腻, 1=清爽大块面）[LiveShader + LiveTile]")]
        [Range(0.00f, 1.00f)] public float StylizedSilhouetteSimplify = 0.35f;

        public void ResetToDefault()
        {
            PresetLabel = "3A写实默认草原河谷";
            SoilMaxDepthM = 1.60f;
            SoilBareCutoffM = 0.12f;
            SoilTreeMinDepthM = 0.45f;
            SoilSlopeDecayLambda = 2.60f;
            SoilCurvWeight = 0.55f;
            BarePatchThreshold = 0.58f;
            BareEdgeSharpness = 0.09f;
            ScreeClusterDensity = 1.00f;
            MeanderLagRatio = 0.25f;
            CutbankMinBendCurv = -0.25f;
            CutbankCavityAO = 0.32f;
            CutbankWetRiseM = 0.55f;
            BarAnisoRatio = 4.50f;
            BarFlowFreqAlong = 0.06f;
            ActiveBedNoGrassHandM = 0.15f;
            ShoreWetDarken = 0.62f;
            ShoreWetSmoothness = 0.82f;
            CopseGridSizeM = 40.0f;
            CopseDensityScale = 1.00f;
            CopseMaxTrees = 10;
            SelfThinningExclK = 0.85f;
            AgeCohortCoreRatio = 0.32f;
            SaplingOuterScale = 0.45f;
            RiparianWillowWeight = 1.00f;
            BirchPioneerWeight = 1.00f;
            UplandPineWeight = 1.00f;
            CanopyGrassSuppressMax = 0.62f;
            CanopyDriplineExpand = 1.08f;
            UnderstoryLitterGain = 0.68f;
            UnderstoryMossBoost = 0.45f;
            UnderstoryAO = 0.88f;
            DeadwoodRatio = 0.075f;
            NurseLogMossWeight = 0.75f;
            GrassRing0DensityMult = 3.60f;
            GrassRing0RadiusM = 42.0f;
            GrassRing1RadiusM = 74.0f;
            WildWheatRatio = 0.15f;
            RiparianSedgeDensity = 1.00f;
            WildflowerDriftDensity = 0.016f;
            EcotoneForbBoost = 1.35f;
            NurseRockHeightBoost = 1.55f;
            RoadHalfGaugeM = 0.75f;
            RoadRutHalfWidthM = 0.18f;
            RoadBasePersist = 0.55f;
            RoadGrassEncroachM = 0.11f;
            RoadRutGrassSuppress = 0.82f;
            WorldAbandonYears = 65.0f;
            RuinMossStrength = 0.70f;
            PostSaturation = 0.5f;
            PostContrast = 9.5f;
            SunIntensity = 3.05f;
            ShadowBlueShift = 0.32f;
            DayFogStartM = 165.0f;
            CanopyNormalSmooth = 0.18f;
            CanopySSSStrength = 0.36f;
            PrevailingWindYawDeg = 35.0f;
            CloudShadowStrength = 0.28f;
            CloudScaleM = 340.0f;
            GrassWaveSSS = 0.38f;
            WaterCausticsIntensity = 0.42f;
            WindBaseLean = 0.22f;
            WindGustStrength = 0.78f;
            WindGustSpeed = 3.80f;
            WindMaxDeflectDeg = 62.0f;
            WindDriftSpeed = 0.055f;
            AlpineSnowLineY = 38.0f;
            AlpineSnowSlopeMax = 0.30f;
            AlpineSnowStrength = 0.92f;
            AlpineRockFacetStrength = 0.72f;
            HeightFogFalloff = 0.018f;
            HeightFogMaxOpacity = 0.55f;
            PostExposure = 0.08f;
            PostBloomIntensity = 0.28f;
            PostVignetteIntensity = 0.15f;
            AmbientLeavesDensity = 1.00f;
            AmbientTumbleweedDensity = 1.00f;
            GrassFlowStrength = 0.88f;
            GrassFlowScaleM = 12.0f;
            GrassRidgeContrast = 0.82f;
            GrassTurbulenceScaleM = 16.0f;
            GrassSilkSpecStrength = 0.78f;
            GrassSkySheenStrength = 0.52f;
            ApplyCompositionStyle(TerrainCompositionStyleVisualPreset.StylizedOrganizedSemiReal);
        }

        public void ApplyCompositionStyle(TerrainCompositionStyleVisualPreset style)
        {
            CompositionStyleLabel = GetCompositionStyleDisplayName(style);
            if (style == TerrainCompositionStyleVisualPreset.CleanStylizedPrairie)
            {
                OpenMeadowWhitespaceRatio = 0.80f;
                EdgeAnchorClustering = 0.82f;
                ForestTierHeightSpread = 0.28f;
                ForestEdgeShrubSkirtRatio = 0.48f;
                CutbankTopHideRatio = 0.45f;
                CutbankBaseRubbleDensity = 0.75f;
                CutbankSaturationScale = 0.88f;
                CutbankMinAmbientFloor = 0.55f;
                RockClusterMinChildren = 2;
                RockRoadClearanceM = 1.10f;
                SnowlineNoFloraY = 11.5f;
                SteepRockNoFloraSlopeDeg = 32.0f;
                CragArmorClusterDensity = 0.78f;
                BankFloraClusterCoverage = 0.32f;
                ReedPlumeMaxSat = 0.38f;
                RoadsideStoryDensity = 0.85f;
                BarePatchBreakupStrength = 0.42f;
                StylizedSilhouetteSimplify = 0.78f;
            }
            else
            {
                OpenMeadowWhitespaceRatio = 0.72f;
                EdgeAnchorClustering = 0.70f;
                ForestTierHeightSpread = 0.24f;
                ForestEdgeShrubSkirtRatio = 0.58f;
                CutbankTopHideRatio = 0.55f;
                CutbankBaseRubbleDensity = 1.10f;
                CutbankSaturationScale = 0.78f;
                CutbankMinAmbientFloor = 0.42f;
                RockClusterMinChildren = 2;
                RockRoadClearanceM = 0.90f;
                SnowlineNoFloraY = 11.5f;
                SteepRockNoFloraSlopeDeg = 34.0f;
                CragArmorClusterDensity = 1.00f;
                BankFloraClusterCoverage = 0.40f;
                ReedPlumeMaxSat = 0.34f;
                RoadsideStoryDensity = 0.65f;
                BarePatchBreakupStrength = 0.55f;
                StylizedSilhouetteSimplify = 0.35f;
            }
        }

        public static string GetCompositionStyleDisplayName(TerrainCompositionStyleVisualPreset style)
        {
            return style == TerrainCompositionStyleVisualPreset.CleanStylizedPrairie
                ? "清爽风格化"
                : "半写实艺术整理";
        }

        public void ApplyPreset(TerrainEcologyVisualPreset preset)
        {
            ResetToDefault();
            PresetLabel = GetPresetDisplayName(preset);
            switch (preset)
            {
                case TerrainEcologyVisualPreset.DenseForestValley:
                    SoilSlopeDecayLambda = 1.90f;
                    BarePatchThreshold = 0.72f;
                    ScreeClusterDensity = 0.55f;
                    CutbankMinBendCurv = -0.30f;
                    CutbankCavityAO = 0.28f;
                    BarAnisoRatio = 3.80f;
                    CopseGridSizeM = 28.0f;
                    CopseDensityScale = 1.75f;
                    CopseMaxTrees = 15;
                    RiparianWillowWeight = 1.40f;
                    BirchPioneerWeight = 1.10f;
                    UplandPineWeight = 0.80f;
                    CanopyGrassSuppressMax = 0.74f;
                    UnderstoryLitterGain = 0.95f;
                    UnderstoryMossBoost = 0.68f;
                    DeadwoodRatio = 0.11f;
                    GrassRing0DensityMult = 3.10f;
                    WildWheatRatio = 0.10f;
                    RiparianSedgeDensity = 1.45f;
                    WildflowerDriftDensity = 0.022f;
                    NurseRockHeightBoost = 1.60f;
                    RoadBasePersist = 0.40f;
                    RoadGrassEncroachM = 0.13f;
                    WorldAbandonYears = 110.0f;
                    PostSaturation = 0.5f;
                    PostContrast = 10.0f;
                    SunIntensity = 2.95f;
                    ShadowBlueShift = 0.38f;
                    CloudShadowStrength = 0.24f;
                    GrassWaveSSS = 0.24f;
                    WaterCausticsIntensity = 0.35f;
                    WindGustStrength = 0.58f;
                    AmbientLeavesDensity = 1.45f;
                    AmbientTumbleweedDensity = 0.35f;
                    HeightFogMaxOpacity = 0.62f;
                    GrassFlowStrength = 0.60f;
                    GrassRidgeContrast = 0.58f;
                    GrassSilkSpecStrength = 0.40f;
                    GrassSkySheenStrength = 0.38f;
                    break;
                case TerrainEcologyVisualPreset.RockyBraidedShoal:
                    SoilSlopeDecayLambda = 3.60f;
                    BarePatchThreshold = 0.42f;
                    ScreeClusterDensity = 1.95f;
                    CutbankMinBendCurv = -0.16f;
                    CutbankCavityAO = 0.24f;
                    BarAnisoRatio = 5.40f;
                    CopseGridSizeM = 52.0f;
                    CopseDensityScale = 0.50f;
                    CopseMaxTrees = 6;
                    RiparianWillowWeight = 0.70f;
                    BirchPioneerWeight = 0.60f;
                    UplandPineWeight = 1.75f;
                    CanopyGrassSuppressMax = 0.58f;
                    UnderstoryLitterGain = 0.58f;
                    UnderstoryMossBoost = 0.25f;
                    DeadwoodRatio = 0.05f;
                    GrassRing0DensityMult = 2.60f;
                    WildWheatRatio = 0.16f;
                    RiparianSedgeDensity = 0.75f;
                    WildflowerDriftDensity = 0.010f;
                    NurseRockHeightBoost = 1.45f;
                    RoadBasePersist = 0.78f;
                    RoadGrassEncroachM = 0.07f;
                    WorldAbandonYears = 45.0f;
                    PostSaturation = 0.0f;
                    PostContrast = 10.2f;
                    SunIntensity = 3.00f;
                    ShadowBlueShift = 0.26f;
                    CloudShadowStrength = 0.32f;
                    GrassWaveSSS = 0.22f;
                    WaterCausticsIntensity = 0.62f;
                    WindGustStrength = 0.95f;
                    AlpineSnowLineY = 34.0f;
                    AlpineRockFacetStrength = 0.85f;
                    AmbientLeavesDensity = 0.55f;
                    AmbientTumbleweedDensity = 1.55f;
                    GrassFlowStrength = 0.80f;
                    GrassTurbulenceScaleM = 14.5f;
                    GrassSilkSpecStrength = 0.54f;
                    break;
                case TerrainEcologyVisualPreset.WildOvergrownMeadow:
                    SoilSlopeDecayLambda = 2.20f;
                    BarePatchThreshold = 0.68f;
                    ScreeClusterDensity = 0.85f;
                    CutbankMinBendCurv = -0.24f;
                    CutbankCavityAO = 0.34f;
                    BarAnisoRatio = 4.20f;
                    CopseGridSizeM = 36.0f;
                    CopseDensityScale = 1.15f;
                    CopseMaxTrees = 11;
                    RiparianWillowWeight = 1.30f;
                    BirchPioneerWeight = 1.55f;
                    UplandPineWeight = 0.75f;
                    CanopyGrassSuppressMax = 0.56f;
                    UnderstoryLitterGain = 0.78f;
                    UnderstoryMossBoost = 0.55f;
                    DeadwoodRatio = 0.12f;
                    GrassRing0DensityMult = 4.20f;
                    WildWheatRatio = 0.22f;
                    RiparianSedgeDensity = 1.65f;
                    WildflowerDriftDensity = 0.036f;
                    NurseRockHeightBoost = 1.80f;
                    RoadBasePersist = 0.28f;
                    RoadGrassEncroachM = 0.17f;
                    WorldAbandonYears = 95.0f;
                    PostSaturation = 1.0f;
                    PostContrast = 9.2f;
                    SunIntensity = 3.10f;
                    ShadowBlueShift = 0.34f;
                    CloudShadowStrength = 0.28f;
                    GrassWaveSSS = 0.36f;
                    WaterCausticsIntensity = 0.40f;
                    WindGustStrength = 0.92f;
                    WindGustSpeed = 4.30f;
                    AmbientLeavesDensity = 1.25f;
                    AmbientTumbleweedDensity = 1.20f;
                    GrassFlowStrength = 0.88f;
                    GrassRidgeContrast = 0.78f;
                    GrassSilkSpecStrength = 0.56f;
                    GrassSkySheenStrength = 0.40f;
                    break;
            }
        }

        public static string GetPresetDisplayName(TerrainEcologyVisualPreset preset)
        {
            switch (preset)
            {
                case TerrainEcologyVisualPreset.DenseForestValley: return "茂密森林河谷";
                case TerrainEcologyVisualPreset.RockyBraidedShoal: return "粗犷多岩辫状浅滩";
                case TerrainEcologyVisualPreset.WildOvergrownMeadow: return "荒野高草深返野";
                default: return "3A写实默认草原河谷";
            }
        }

        public void ClampAll()
        {
            SoilMaxDepthM = Mathf.Clamp(SoilMaxDepthM, 0.80f, 2.60f);
            SoilBareCutoffM = Mathf.Clamp(SoilBareCutoffM, 0.04f, 0.30f);
            SoilTreeMinDepthM = Mathf.Clamp(SoilTreeMinDepthM, 0.20f, 0.80f);
            SoilSlopeDecayLambda = Mathf.Clamp(SoilSlopeDecayLambda, 1.20f, 4.50f);
            SoilCurvWeight = Mathf.Clamp(SoilCurvWeight, 0.15f, 1.00f);
            BarePatchThreshold = Mathf.Clamp(BarePatchThreshold, 0.30f, 0.85f);
            BareEdgeSharpness = Mathf.Clamp(BareEdgeSharpness, 0.04f, 0.22f);
            ScreeClusterDensity = Mathf.Clamp(ScreeClusterDensity, 0.00f, 2.50f);
            MeanderLagRatio = Mathf.Clamp(MeanderLagRatio, 0.05f, 0.45f);
            CutbankMinBendCurv = Mathf.Clamp(CutbankMinBendCurv, -0.50f, -0.10f);
            CutbankCavityAO = Mathf.Clamp(CutbankCavityAO, 0.15f, 0.60f);
            CutbankWetRiseM = Mathf.Clamp(CutbankWetRiseM, 0.15f, 1.20f);
            BarAnisoRatio = Mathf.Clamp(BarAnisoRatio, 2.00f, 6.50f);
            BarFlowFreqAlong = Mathf.Clamp(BarFlowFreqAlong, 0.03f, 0.14f);
            ActiveBedNoGrassHandM = Mathf.Clamp(ActiveBedNoGrassHandM, 0.05f, 0.35f);
            ShoreWetDarken = Mathf.Clamp(ShoreWetDarken, 0.42f, 0.85f);
            ShoreWetSmoothness = Mathf.Clamp(ShoreWetSmoothness, 0.45f, 0.95f);
            CopseGridSizeM = Mathf.Clamp(CopseGridSizeM, 24.0f, 64.0f);
            CopseDensityScale = Mathf.Clamp(CopseDensityScale, 0.00f, 2.20f);
            CopseMaxTrees = Mathf.Clamp(CopseMaxTrees, 3, 18);
            SelfThinningExclK = Mathf.Clamp(SelfThinningExclK, 0.65f, 1.15f);
            AgeCohortCoreRatio = Mathf.Clamp(AgeCohortCoreRatio, 0.15f, 0.50f);
            SaplingOuterScale = Mathf.Clamp(SaplingOuterScale, 0.28f, 0.65f);
            RiparianWillowWeight = Mathf.Clamp(RiparianWillowWeight, 0.00f, 2.00f);
            BirchPioneerWeight = Mathf.Clamp(BirchPioneerWeight, 0.00f, 2.00f);
            UplandPineWeight = Mathf.Clamp(UplandPineWeight, 0.00f, 2.00f);
            CanopyGrassSuppressMax = Mathf.Clamp(CanopyGrassSuppressMax, 0.25f, 0.95f);
            CanopyDriplineExpand = Mathf.Clamp(CanopyDriplineExpand, 0.85f, 1.45f);
            UnderstoryLitterGain = Mathf.Clamp(UnderstoryLitterGain, 0.20f, 1.80f);
            UnderstoryMossBoost = Mathf.Clamp(UnderstoryMossBoost, 0.00f, 1.00f);
            UnderstoryAO = Mathf.Clamp(UnderstoryAO, 0.62f, 0.96f);
            DeadwoodRatio = Mathf.Clamp(DeadwoodRatio, 0.00f, 0.18f);
            NurseLogMossWeight = Mathf.Clamp(NurseLogMossWeight, 0.00f, 1.00f);
            GrassRing0DensityMult = Mathf.Clamp(GrassRing0DensityMult, 1.00f, 5.00f);
            GrassRing0RadiusM = Mathf.Clamp(GrassRing0RadiusM, 24.0f, 60.0f);
            GrassRing1RadiusM = Mathf.Clamp(GrassRing1RadiusM, Mathf.Max(GrassRing0RadiusM + 12.0f, 55.0f), 100.0f);
            WildWheatRatio = Mathf.Clamp(WildWheatRatio, 0.00f, 0.28f);
            RiparianSedgeDensity = Mathf.Clamp(RiparianSedgeDensity, 0.00f, 2.20f);
            WildflowerDriftDensity = Mathf.Clamp(WildflowerDriftDensity, 0.00f, 0.12f);
            EcotoneForbBoost = Mathf.Clamp(EcotoneForbBoost, 0.80f, 2.20f);
            NurseRockHeightBoost = Mathf.Clamp(NurseRockHeightBoost, 1.00f, 2.10f);
            RoadHalfGaugeM = Mathf.Clamp(RoadHalfGaugeM, 0.55f, 0.95f);
            RoadRutHalfWidthM = Mathf.Clamp(RoadRutHalfWidthM, 0.12f, 0.30f);
            RoadBasePersist = Mathf.Clamp(RoadBasePersist, 0.10f, 1.00f);
            RoadGrassEncroachM = Mathf.Clamp(RoadGrassEncroachM, 0.02f, 0.24f);
            RoadRutGrassSuppress = Mathf.Clamp(RoadRutGrassSuppress, 0.30f, 0.98f);
            WorldAbandonYears = Mathf.Clamp(WorldAbandonYears, 15.0f, 150.0f);
            RuinMossStrength = Mathf.Clamp(RuinMossStrength, 0.00f, 1.00f);
            PostSaturation = Mathf.Clamp(PostSaturation, -6.0f, 12.0f);
            PostContrast = Mathf.Clamp(PostContrast, 4.0f, 18.0f);
            SunIntensity = Mathf.Clamp(SunIntensity, 1.80f, 4.00f);
            ShadowBlueShift = Mathf.Clamp(ShadowBlueShift, 0.00f, 1.20f);
            DayFogStartM = Mathf.Clamp(DayFogStartM, 60.0f, 260.0f);
            CanopyNormalSmooth = Mathf.Clamp(CanopyNormalSmooth, 0.00f, 0.95f);
            CanopySSSStrength = Mathf.Clamp(CanopySSSStrength, 0.00f, 1.00f);
            PrevailingWindYawDeg = ((PrevailingWindYawDeg % 360.0f) + 360.0f) % 360.0f;
            CloudShadowStrength = Mathf.Clamp(CloudShadowStrength, 0.00f, 0.65f);
            CloudScaleM = Mathf.Clamp(CloudScaleM, 120.0f, 450.0f);
            GrassWaveSSS = Mathf.Clamp(GrassWaveSSS, 0.00f, 0.80f);
            WaterCausticsIntensity = Mathf.Clamp(WaterCausticsIntensity, 0.00f, 0.90f);
            WindBaseLean = Mathf.Clamp(WindBaseLean, 0.00f, 0.65f);
            WindGustStrength = Mathf.Clamp(WindGustStrength, 0.00f, 1.50f);
            WindGustSpeed = Mathf.Clamp(WindGustSpeed, 0.50f, 10.00f);
            WindMaxDeflectDeg = Mathf.Clamp(WindMaxDeflectDeg, 15.0f, 70.0f);
            WindDriftSpeed = Mathf.Clamp(WindDriftSpeed, 0.005f, 0.25f);
            AlpineSnowLineY = Mathf.Clamp(AlpineSnowLineY, 10.0f, 75.0f);
            AlpineSnowSlopeMax = Mathf.Clamp(AlpineSnowSlopeMax, 0.15f, 0.95f);
            AlpineSnowStrength = Mathf.Clamp(AlpineSnowStrength, 0.00f, 1.00f);
            AlpineRockFacetStrength = Mathf.Clamp(AlpineRockFacetStrength, 0.00f, 1.00f);
            HeightFogFalloff = Mathf.Clamp(HeightFogFalloff, 0.002f, 0.080f);
            HeightFogMaxOpacity = Mathf.Clamp(HeightFogMaxOpacity, 0.00f, 0.90f);
            PostExposure = Mathf.Clamp(PostExposure, -1.00f, 1.00f);
            PostBloomIntensity = Mathf.Clamp(PostBloomIntensity, 0.00f, 0.80f);
            PostVignetteIntensity = Mathf.Clamp(PostVignetteIntensity, 0.00f, 0.45f);
            AmbientLeavesDensity = Mathf.Clamp(AmbientLeavesDensity, 0.00f, 2.00f);
            AmbientTumbleweedDensity = Mathf.Clamp(AmbientTumbleweedDensity, 0.00f, 2.00f);
            if (GrassFlowScaleM <= 0.001f && GrassTurbulenceScaleM <= 0.001f)
            {
                GrassFlowStrength = 0.72f;
                GrassFlowScaleM = 13.0f;
                GrassRidgeContrast = 0.68f;
                GrassTurbulenceScaleM = 16.5f;
                GrassSilkSpecStrength = 0.50f;
                GrassSkySheenStrength = 0.34f;
            }
            else
            {
                if (GrassFlowScaleM <= 0.001f) GrassFlowScaleM = 13.0f;
                if (GrassTurbulenceScaleM <= 0.001f) GrassTurbulenceScaleM = 16.5f;
            }
            GrassFlowStrength = Mathf.Clamp(GrassFlowStrength, 0.00f, 1.50f);
            GrassFlowScaleM = Mathf.Clamp(GrassFlowScaleM, 8.0f, 60.0f);
            GrassRidgeContrast = Mathf.Clamp(GrassRidgeContrast, 0.00f, 1.20f);
            GrassTurbulenceScaleM = Mathf.Clamp(GrassTurbulenceScaleM, 10.0f, 80.0f);
            GrassSilkSpecStrength = Mathf.Clamp(GrassSilkSpecStrength, 0.00f, 1.50f);
            GrassSkySheenStrength = Mathf.Clamp(GrassSkySheenStrength, 0.00f, 1.20f);

            // 旧资产反序列化零值安全迁移（绝不把 18 项新构图参数当 0 跑）
            if (SnowlineNoFloraY <= 0.001f && OpenMeadowWhitespaceRatio <= 0.001f)
            {
                ApplyCompositionStyle(TerrainCompositionStyleVisualPreset.StylizedOrganizedSemiReal);
            }
            else
            {
                if (OpenMeadowWhitespaceRatio <= 0.001f) OpenMeadowWhitespaceRatio = 0.72f;
                if (EdgeAnchorClustering <= 0.001f) EdgeAnchorClustering = 0.70f;
                if (ForestTierHeightSpread <= 0.001f) ForestTierHeightSpread = 0.24f;
                if (ForestEdgeShrubSkirtRatio <= 0.001f) ForestEdgeShrubSkirtRatio = 0.58f;
                if (CutbankTopHideRatio <= 0.001f) CutbankTopHideRatio = 0.55f;
                if (CutbankBaseRubbleDensity <= 0.001f) CutbankBaseRubbleDensity = 1.10f;
                if (CutbankSaturationScale <= 0.001f) CutbankSaturationScale = 0.78f;
                if (CutbankMinAmbientFloor <= 0.001f) CutbankMinAmbientFloor = 0.42f;
                if (RockClusterMinChildren <= 0) RockClusterMinChildren = 2;
                if (RockRoadClearanceM <= 0.001f) RockRoadClearanceM = 0.90f;
                if (SnowlineNoFloraY <= 0.001f) SnowlineNoFloraY = 11.5f;
                if (SteepRockNoFloraSlopeDeg <= 0.001f) SteepRockNoFloraSlopeDeg = 34.0f;
                if (CragArmorClusterDensity <= 0.001f) CragArmorClusterDensity = 1.00f;
                if (BankFloraClusterCoverage <= 0.001f) BankFloraClusterCoverage = 0.40f;
                if (ReedPlumeMaxSat <= 0.001f) ReedPlumeMaxSat = 0.34f;
                if (BarePatchBreakupStrength <= 0.001f) BarePatchBreakupStrength = 0.55f;
            }
            OpenMeadowWhitespaceRatio = Mathf.Clamp(OpenMeadowWhitespaceRatio, 0.50f, 0.90f);
            EdgeAnchorClustering = Mathf.Clamp(EdgeAnchorClustering, 0.20f, 1.00f);
            ForestTierHeightSpread = Mathf.Clamp(ForestTierHeightSpread, 0.10f, 0.40f);
            ForestEdgeShrubSkirtRatio = Mathf.Clamp(ForestEdgeShrubSkirtRatio, 0.20f, 0.85f);
            CutbankTopHideRatio = Mathf.Clamp(CutbankTopHideRatio, 0.20f, 0.80f);
            CutbankBaseRubbleDensity = Mathf.Clamp(CutbankBaseRubbleDensity, 0.30f, 1.80f);
            CutbankSaturationScale = Mathf.Clamp(CutbankSaturationScale, 0.45f, 1.20f);
            CutbankMinAmbientFloor = Mathf.Clamp(CutbankMinAmbientFloor, 0.25f, 0.72f);
            RockClusterMinChildren = Mathf.Clamp(RockClusterMinChildren, 1, 4);
            RockRoadClearanceM = Mathf.Clamp(RockRoadClearanceM, 0.50f, 2.00f);
            SnowlineNoFloraY = Mathf.Clamp(SnowlineNoFloraY, 9.5f, 15.0f);
            SteepRockNoFloraSlopeDeg = Mathf.Clamp(SteepRockNoFloraSlopeDeg, 26.0f, 45.0f);
            CragArmorClusterDensity = Mathf.Clamp(CragArmorClusterDensity, 0.30f, 1.60f);
            BankFloraClusterCoverage = Mathf.Clamp(BankFloraClusterCoverage, 0.15f, 0.70f);
            ReedPlumeMaxSat = Mathf.Clamp(ReedPlumeMaxSat, 0.18f, 0.55f);
            RoadsideStoryDensity = Mathf.Clamp(RoadsideStoryDensity, 0.00f, 1.50f);
            BarePatchBreakupStrength = Mathf.Clamp(BarePatchBreakupStrength, 0.20f, 0.85f);
            StylizedSilhouetteSimplify = Mathf.Clamp(StylizedSilhouetteSimplify, 0.00f, 1.00f);
        }

        /// <summary>将全部实时 Shader 全局变量推送给 GPU（0ms 零 GC 即时生效）。</summary>
        public void ApplyLiveShaderGlobals()
        {
            ClampAll();
            PushLiveShaderGlobals(
                SoilBareCutoffM, BarePatchThreshold, BareEdgeSharpness,
                CutbankCavityAO, CutbankWetRiseM, BarAnisoRatio, BarFlowFreqAlong,
                ActiveBedNoGrassHandM, ShoreWetDarken, ShoreWetSmoothness,
                UnderstoryLitterGain, UnderstoryMossBoost, UnderstoryAO, NurseLogMossWeight,
                GrassRing0RadiusM, GrassRing1RadiusM,
                RoadHalfGaugeM, RoadRutHalfWidthM, RoadBasePersist, RoadGrassEncroachM, RuinMossStrength,
                PostSaturation, PostContrast, SunIntensity, ShadowBlueShift, DayFogStartM,
                CanopyNormalSmooth, CanopySSSStrength,
                PrevailingWindYawDeg, CloudShadowStrength, CloudScaleM, GrassWaveSSS, WaterCausticsIntensity,
                WindBaseLean, WindGustStrength, WindGustSpeed, WindMaxDeflectDeg, WindDriftSpeed,
                AlpineSnowLineY, AlpineSnowSlopeMax, AlpineSnowStrength, AlpineRockFacetStrength,
                HeightFogFalloff, HeightFogMaxOpacity,
                GrassFlowStrength, GrassFlowScaleM, GrassRidgeContrast, GrassTurbulenceScaleM,
                GrassSilkSpecStrength, GrassSkySheenStrength,
                CutbankSaturationScale, CutbankMinAmbientFloor, ReedPlumeMaxSat,
                BarePatchBreakupStrength, StylizedSilhouetteSimplify);
        }

        public static void PushLiveShaderGlobals(
            float soilBareCutoff, float bareThreshold, float bareSharpness,
            float cutbankCavityAO, float cutbankWetRise, float barAnisoRatio, float barFlowFreq,
            float activeBedHand, float shoreWetDarken, float shoreWetSmooth,
            float understoryLitter, float understoryMoss, float understoryAO, float nurseLogMoss,
            float grassRing0M, float grassRing1M,
            float roadHalfGauge, float roadRutHalfW, float roadPersist, float roadEncroach, float ruinMoss,
            float postSaturation, float postContrast, float sunIntensity, float shadowBlue, float dayFogStartM,
            float canopySmooth, float canopySSS,
            float windYawDeg, float cloudStrength, float cloudScaleM, float grassWaveSSS, float waterCaustics)
        {
            PushLiveShaderGlobals(
                soilBareCutoff, bareThreshold, bareSharpness,
                cutbankCavityAO, cutbankWetRise, barAnisoRatio, barFlowFreq,
                activeBedHand, shoreWetDarken, shoreWetSmooth,
                understoryLitter, understoryMoss, understoryAO, nurseLogMoss,
                grassRing0M, grassRing1M,
                roadHalfGauge, roadRutHalfW, roadPersist, roadEncroach, ruinMoss,
                postSaturation, postContrast, sunIntensity, shadowBlue, dayFogStartM,
                canopySmooth, canopySSS,
                windYawDeg, cloudStrength, cloudScaleM, grassWaveSSS, waterCaustics,
                0.22f, 0.78f, 3.80f, 62.0f, 0.055f,
                38.0f, 0.30f, 0.92f, 0.72f,
                0.018f, 0.55f);
        }

        public static void PushLiveShaderGlobals(
            float soilBareCutoff, float bareThreshold, float bareSharpness,
            float cutbankCavityAO, float cutbankWetRise, float barAnisoRatio, float barFlowFreq,
            float activeBedHand, float shoreWetDarken, float shoreWetSmooth,
            float understoryLitter, float understoryMoss, float understoryAO, float nurseLogMoss,
            float grassRing0M, float grassRing1M,
            float roadHalfGauge, float roadRutHalfW, float roadPersist, float roadEncroach, float ruinMoss,
            float postSaturation, float postContrast, float sunIntensity, float shadowBlue, float dayFogStartM,
            float canopySmooth, float canopySSS,
            float windYawDeg, float cloudStrength, float cloudScaleM, float grassWaveSSS, float waterCaustics,
            float windBaseLean, float windGustStrength, float windGustSpeed, float windMaxDeflectDeg, float windDriftSpeed,
            float alpineSnowLineY, float alpineSnowSlopeMax, float alpineSnowStrength, float alpineRockFacetStrength,
            float heightFogFalloff, float heightFogMaxOpacity)
        {
            PushLiveShaderGlobals(
                soilBareCutoff, bareThreshold, bareSharpness,
                cutbankCavityAO, cutbankWetRise, barAnisoRatio, barFlowFreq,
                activeBedHand, shoreWetDarken, shoreWetSmooth,
                understoryLitter, understoryMoss, understoryAO, nurseLogMoss,
                grassRing0M, grassRing1M,
                roadHalfGauge, roadRutHalfW, roadPersist, roadEncroach, ruinMoss,
                postSaturation, postContrast, sunIntensity, shadowBlue, dayFogStartM,
                canopySmooth, canopySSS,
                windYawDeg, cloudStrength, cloudScaleM, grassWaveSSS, waterCaustics,
                windBaseLean, windGustStrength, windGustSpeed, windMaxDeflectDeg, windDriftSpeed,
                alpineSnowLineY, alpineSnowSlopeMax, alpineSnowStrength, alpineRockFacetStrength,
                heightFogFalloff, heightFogMaxOpacity,
                0.72f, 13.0f, 0.68f, 16.5f, 0.50f, 0.34f);
        }

        public static void PushLiveShaderGlobals(
            float soilBareCutoff, float bareThreshold, float bareSharpness,
            float cutbankCavityAO, float cutbankWetRise, float barAnisoRatio, float barFlowFreq,
            float activeBedHand, float shoreWetDarken, float shoreWetSmooth,
            float understoryLitter, float understoryMoss, float understoryAO, float nurseLogMoss,
            float grassRing0M, float grassRing1M,
            float roadHalfGauge, float roadRutHalfW, float roadPersist, float roadEncroach, float ruinMoss,
            float postSaturation, float postContrast, float sunIntensity, float shadowBlue, float dayFogStartM,
            float canopySmooth, float canopySSS,
            float windYawDeg, float cloudStrength, float cloudScaleM, float grassWaveSSS, float waterCaustics,
            float windBaseLean, float windGustStrength, float windGustSpeed, float windMaxDeflectDeg, float windDriftSpeed,
            float alpineSnowLineY, float alpineSnowSlopeMax, float alpineSnowStrength, float alpineRockFacetStrength,
            float heightFogFalloff, float heightFogMaxOpacity,
            float grassFlowStrength, float grassFlowScaleM, float grassRidgeContrast, float grassTurbulenceScaleM,
            float grassSilkSpecStrength, float grassSkySheenStrength)
        {
            PushLiveShaderGlobals(
                soilBareCutoff, bareThreshold, bareSharpness,
                cutbankCavityAO, cutbankWetRise, barAnisoRatio, barFlowFreq,
                activeBedHand, shoreWetDarken, shoreWetSmooth,
                understoryLitter, understoryMoss, understoryAO, nurseLogMoss,
                grassRing0M, grassRing1M,
                roadHalfGauge, roadRutHalfW, roadPersist, roadEncroach, ruinMoss,
                postSaturation, postContrast, sunIntensity, shadowBlue, dayFogStartM,
                canopySmooth, canopySSS,
                windYawDeg, cloudStrength, cloudScaleM, grassWaveSSS, waterCaustics,
                windBaseLean, windGustStrength, windGustSpeed, windMaxDeflectDeg, windDriftSpeed,
                alpineSnowLineY, alpineSnowSlopeMax, alpineSnowStrength, alpineRockFacetStrength,
                heightFogFalloff, heightFogMaxOpacity,
                grassFlowStrength, grassFlowScaleM, grassRidgeContrast, grassTurbulenceScaleM,
                grassSilkSpecStrength, grassSkySheenStrength,
                0.78f, 0.42f, 0.34f, 0.55f, 0.35f);
        }

        public static void PushLiveShaderGlobals(
            float soilBareCutoff, float bareThreshold, float bareSharpness,
            float cutbankCavityAO, float cutbankWetRise, float barAnisoRatio, float barFlowFreq,
            float activeBedHand, float shoreWetDarken, float shoreWetSmooth,
            float understoryLitter, float understoryMoss, float understoryAO, float nurseLogMoss,
            float grassRing0M, float grassRing1M,
            float roadHalfGauge, float roadRutHalfW, float roadPersist, float roadEncroach, float ruinMoss,
            float postSaturation, float postContrast, float sunIntensity, float shadowBlue, float dayFogStartM,
            float canopySmooth, float canopySSS,
            float windYawDeg, float cloudStrength, float cloudScaleM, float grassWaveSSS, float waterCaustics,
            float windBaseLean, float windGustStrength, float windGustSpeed, float windMaxDeflectDeg, float windDriftSpeed,
            float alpineSnowLineY, float alpineSnowSlopeMax, float alpineSnowStrength, float alpineRockFacetStrength,
            float heightFogFalloff, float heightFogMaxOpacity,
            float grassFlowStrength, float grassFlowScaleM, float grassRidgeContrast, float grassTurbulenceScaleM,
            float grassSilkSpecStrength, float grassSkySheenStrength,
            float cutbankSatScale, float cutbankMinAmbient, float reedPlumeMaxSat,
            float barePatchBreakup, float silhouetteSimplify)
        {
            Shader.SetGlobalFloat(PropEcoEnabled, 1.0f);
            Shader.SetGlobalFloat(PropEcoSoilBareCutoff, soilBareCutoff);
            Shader.SetGlobalFloat(PropEcoBareThreshold, bareThreshold);
            Shader.SetGlobalFloat(PropEcoBareSharpness, bareSharpness);
            Shader.SetGlobalFloat(PropEcoCutbankCavityAO, cutbankCavityAO);
            Shader.SetGlobalFloat(PropEcoCutbankWetRise, cutbankWetRise);
            Shader.SetGlobalFloat(PropEcoBarAnisoRatio, barAnisoRatio);
            Shader.SetGlobalFloat(PropEcoBarFlowFreq, barFlowFreq);
            Shader.SetGlobalFloat(PropEcoActiveBedHand, activeBedHand);
            Shader.SetGlobalFloat(PropEcoShoreWetDarken, shoreWetDarken);
            Shader.SetGlobalFloat(PropEcoShoreWetSmooth, shoreWetSmooth);
            Shader.SetGlobalFloat(PropEcoUnderstoryLitter, understoryLitter);
            Shader.SetGlobalFloat(PropEcoUnderstoryMoss, understoryMoss);
            Shader.SetGlobalFloat(PropEcoUnderstoryAO, understoryAO);
            Shader.SetGlobalFloat(PropEcoNurseLogMoss, nurseLogMoss);
            Shader.SetGlobalFloat(PropEcoGrassRing0M, grassRing0M);
            Shader.SetGlobalFloat(PropEcoGrassRing1M, grassRing1M);
            Shader.SetGlobalFloat(PropEcoRoadHalfGauge, roadHalfGauge);
            Shader.SetGlobalFloat(PropEcoRoadRutHalfW, roadRutHalfW);
            Shader.SetGlobalFloat(PropEcoRoadPersist, roadPersist);
            Shader.SetGlobalFloat(PropEcoRoadEncroach, roadEncroach);
            Shader.SetGlobalFloat(PropEcoRuinMoss, ruinMoss);
            Shader.SetGlobalFloat(PropEcoShadowBlue, shadowBlue);
            Shader.SetGlobalFloat(PropEcoFogStartM, dayFogStartM);
            Shader.SetGlobalFloat(PropEcoCanopySmooth, canopySmooth);
            Shader.SetGlobalFloat(PropEcoCanopySSS, canopySSS);

            float rad = windYawDeg * Mathf.Deg2Rad;
            Vector2 wDir = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
            ActiveWindDir = wDir;
            Shader.SetGlobalVector(PropEcoWindDir, new Vector4(wDir.x, wDir.y, windYawDeg, 1.0f));
            Shader.SetGlobalFloat(PropEcoCloudStrength, cloudStrength);
            Shader.SetGlobalFloat(PropEcoCloudScaleM, cloudScaleM);
            Shader.SetGlobalFloat(PropEcoGrassWaveSSS, grassWaveSSS);
            Shader.SetGlobalFloat(PropEcoWaterCaustics, waterCaustics);
            Shader.SetGlobalFloat(PropEcoPostSaturation, postSaturation);
            Shader.SetGlobalFloat(PropEcoPostContrast, postContrast);
            Shader.SetGlobalFloat(PropEcoSunIntensity, sunIntensity);

            Shader.SetGlobalVector(PropEcoWindFieldParams, new Vector4(
                windBaseLean,
                windGustStrength,
                windGustSpeed,
                Mathf.Clamp(windMaxDeflectDeg, 15.0f, 70.0f) * Mathf.Deg2Rad));
            Shader.SetGlobalVector(PropEcoWindPatchParams, new Vector4(
                1.0f / 82.0f,
                1.0f / 46.0f,
                windDriftSpeed,
                1.0f));
            Shader.SetGlobalVector(PropEcoAlpineSnowParams, new Vector4(
                alpineSnowLineY,
                alpineSnowSlopeMax,
                alpineSnowStrength,
                alpineRockFacetStrength));
            Shader.SetGlobalVector(PropEcoHeightFogParams, new Vector4(
                -0.5f,
                heightFogFalloff,
                heightFogMaxOpacity,
                1.0f));

            float safeFlowScale = Mathf.Clamp(grassFlowScaleM > 0.001f ? grassFlowScaleM : 13.0f, 8.0f, 60.0f);
            float safeTurbScale = Mathf.Clamp(grassTurbulenceScaleM > 0.001f ? grassTurbulenceScaleM : 16.5f, 10.0f, 80.0f);
            Shader.SetGlobalVector(PropEcoGrassFlowParams, new Vector4(
                Mathf.Clamp(grassFlowStrength, 0.0f, 1.5f),
                1.0f / safeFlowScale,
                Mathf.Clamp(grassRidgeContrast, 0.0f, 1.2f),
                1.0f / safeTurbScale));
            Shader.SetGlobalVector(PropEcoGrassSheenParams, new Vector4(
                Mathf.Clamp(grassSilkSpecStrength, 0.0f, 1.5f),
                Mathf.Clamp(grassSkySheenStrength, 0.0f, 1.2f),
                1.0f,
                0.0f));

            Shader.SetGlobalFloat(PropEcoCutbankSatScale, Mathf.Clamp(cutbankSatScale, 0.45f, 1.20f));
            Shader.SetGlobalFloat(PropEcoCutbankMinAmbient, Mathf.Clamp(cutbankMinAmbient, 0.25f, 0.72f));
            Shader.SetGlobalFloat(PropEcoReedPlumeMaxSat, Mathf.Clamp(reedPlumeMaxSat, 0.18f, 0.55f));
            Shader.SetGlobalFloat(PropEcoBareBreakup, Mathf.Clamp(barePatchBreakup, 0.20f, 0.85f));
            Shader.SetGlobalFloat(PropEcoSilhouetteSimplify, Mathf.Clamp(silhouetteSimplify, 0.00f, 1.00f));
        }

        public void ApplyToRuntime(bool notifyLive = true, bool notifyTiles = false)
        {
            ActiveProfile = this;
            ApplyLiveShaderGlobals();
            if (notifyLive) OnLiveParamsChanged?.Invoke(this);
            if (notifyTiles) OnTileParamsChanged?.Invoke(this);
        }

        public void RequestRegenerateTerrain()
        {
            ApplyToRuntime(notifyLive: true, notifyTiles: true);
            OnRegenerateTerrainRequested?.Invoke(this);
        }

        public void RequestCaptureCompare()
        {
            ApplyToRuntime(notifyLive: true, notifyTiles: true);
            OnCaptureCompareRequested?.Invoke(this);
        }

        public string ExportJson(bool prettyPrint = true) => JsonUtility.ToJson(this, prettyPrint);

        public bool ImportJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return false;
            try
            {
                JsonUtility.FromJsonOverwrite(json, this);
                ClampAll();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void OnValidate()
        {
            ClampAll();
            if (ActiveProfile == this)
            {
                ApplyToRuntime(notifyLive: true, notifyTiles: true);
            }
        }
    }
}
