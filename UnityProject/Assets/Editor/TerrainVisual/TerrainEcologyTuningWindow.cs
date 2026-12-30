// TerrainEcologyTuningWindow — Standalone, zero-game-dependency EditorWindow for live tuning
// all 60 Post-Human Earth Ecology & Ghibli LookDev parameters (8 Chinese groups, 4 presets,
// JSON import/export, 0ms LiveShader preview, <2ms LiveTile update, 1-click terrain rebuild & compare).

using System;
using System.IO;
using BinGames.TerrainVisual.GenV6;
using UnityEditor;
using UnityEngine;

namespace BinGames.TerrainVisual.Editor
{
    public sealed class TerrainEcologyTuningWindow : EditorWindow
    {
        private TerrainEcologyProfile _profile;
        private Vector2 _scroll;
        private bool _pendingTerrainRegen;
        private string _statusMessage = "";
        private MessageType _statusType = MessageType.Info;

        private readonly bool[] _groupExpanded = { true, true, true, true, true, true, true, true, true, true };
        private static readonly string[] GroupTitles =
        {
            "1. 地质产土、裸斑与重力碎石 (8 项 · ECO-R01/R02)",
            "2. 河流曲流、内凹断层与辫状砾石洲 (9 项 · ECO-R03/R04)",
            "3. 森林核化聚生、4 树种生态位与自疏龄级 (9 项 · ECO-R05/R06)",
            "4. 树冠抑草、林下腐殖与倒木微生境 (7 项 · ECO-R07/R08)",
            "5. 镜头加密草、3 类“不合群草”与护石微生境 (8 项 · ECO-R02/R09)",
            "6. 荒废双道车辙与百年遗迹返野 (7 项 · ECO-R11/R12)",
            "7. 写实日照光影、雪峰高度雾与画面后期 (16 项)",
            "8. 动态阵风倒伏、麦浪流场高光、飘叶风滚草与水波氛围 (18 项)",
            "9. 构图留白、三级林缘与边缘藏缝 (10 项 · ECO-R13~R15/R17)",
            "10. 雪线绝生区、河岸聚团与故事引导 (8 项 · ECO-R16~R19)",
        };

        private string _searchFilter = "";

        [MenuItem("BinGames/地形/自然生态实时调参台", false, 320)]
        public static void Open()
        {
            var win = GetWindow<TerrainEcologyTuningWindow>("自然生态实时调参台");
            win.minSize = new Vector2(540f, 640f);
        }

        private void OnEnable()
        {
            EnsureProfileLoaded();
            if (_profile != null)
            {
                _profile.ApplyToRuntime(notifyLive: true, notifyTiles: false);
            }
        }

        private void EnsureProfileLoaded()
        {
            if (_profile != null) return;
            _profile = AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
            if (_profile != null) return;

            string[] guids = AssetDatabase.FindAssets("t:TerrainEcologyProfile");
            if (guids != null && guids.Length > 0)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[0]);
                _profile = AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(path);
            }
        }

        private void OnGUI()
        {
            DrawHeaderToolbar();
            if (_profile == null)
            {
                EditorGUILayout.HelpBox(
                    "尚未找到生态参数配置文件（TerrainEcologyProfile）。点击下方按钮即可一键创建默认配置开始实时调参。",
                    MessageType.Warning);
                if (GUILayout.Button("一键创建默认自然生态配置 (planet_earth_ecology_profile.asset)", GUILayout.Height(34f)))
                {
                    CreateDefaultProfileAsset();
                }
                return;
            }

            DrawPresetAndIoBar();

            // 搜索栏
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("快速筛选参数：", GUILayout.Width(96f));
            _searchFilter = EditorGUILayout.TextField(_searchFilter, EditorStyles.toolbarSearchField);
            if (GUILayout.Button("全展", EditorStyles.toolbarButton, GUILayout.Width(42f)))
            {
                for (int i = 0; i < _groupExpanded.Length; i++) _groupExpanded[i] = true;
            }
            if (GUILayout.Button("全收", EditorStyles.toolbarButton, GUILayout.Width(42f)))
            {
                for (int i = 0; i < _groupExpanded.Length; i++) _groupExpanded[i] = false;
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(_statusMessage))
            {
                EditorGUILayout.HelpBox(_statusMessage, _statusType);
            }

            _scroll = EditorGUILayout.BeginScrollView(_scroll);

            bool anyLiveChanged = false;
            bool anyTileChanged = false;
            bool anyRegenChanged = false;

            // ── 组 1：地质产土、裸斑与重力碎石（8 项） ──
            if (BeginGroup(0))
            {
                SliderFloat("谷底最大土层深度(m)", "控制谷底最深可堆积土层厚度", ref _profile.SoilMaxDepthM, 0.80f, 2.60f, "需点重建", ref anyRegenChanged);
                SliderFloat("裸岩露头土深门禁(m)", "低于此土深强制无草露岩", ref _profile.SoilBareCutoffM, 0.04f, 0.30f, "需点重建", ref anyRegenChanged, 0.08f, 0.18f, "建议保持 0.08~0.18m");
                SliderFloat("阔叶大树最低土深(m)", "宽冠橡/榉扎根所需的最低土深", ref _profile.SoilTreeMinDepthM, 0.20f, 0.80f, "需点重建", ref anyRegenChanged, 0.35f, 0.60f, "过低会在绝壁长出大橡树");
                SliderFloat("陡坡土层流失速率", "越大山肩越容易变薄露岩", ref _profile.SoilSlopeDecayLambda, 1.20f, 4.50f, "需点重建", ref anyRegenChanged);
                SliderFloat("凸肩剥蚀/凹洼积土对比度", "正曲率凸肩减薄、负曲率洼地增厚强度", ref _profile.SoilCurvWeight, 0.15f, 1.00f, "需点重建", ref anyRegenChanged);
                SliderFloatBoth("草原无草裸斑出现阈值", "越低草原露出的无草裸土斑块越多", ref _profile.BarePatchThreshold, 0.30f, 0.85f, "即时+瓦片", ref anyLiveChanged, ref anyTileChanged);
                SliderFloat("裸斑尖角锯齿锐度", "越小边缘越干脆锯齿（Tight Height-Blend）", ref _profile.BareEdgeSharpness, 0.04f, 0.22f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("裸斑风化碎石与母子岩密度", "控制陡肩裸斑碎石簇与顺坡扇尾碎石数量", ref _profile.ScreeClusterDensity, 0.00f, 2.50f, "瓦片 <2ms", ref anyTileChanged);
                EndGroup();
            }

            // ── 组 2：河流曲流、内凹断层与辫状砾石洲（9 项） ──
            if (BeginGroup(1))
            {
                SliderFloat("外弯掏蚀下游滞后比", "外弯最大冲刷点相对几何弯顶向下游偏移比例", ref _profile.MeanderLagRatio, 0.05f, 0.45f, "需点重建", ref anyRegenChanged, 0.15f, 0.35f, "建议 0.15~0.35 保持真实河曲力学");
                SliderFloat("外弯触发内凹断层曲率阈值", "越接近 0 触发 3D 内凹悬挑断层的岸段越多", ref _profile.CutbankMinBendCurv, -0.50f, -0.10f, "需点重建", ref anyRegenChanged);
                SliderFloat("悬挑草唇下内凹阴影深度", "草皮悬挑下方物理掏蚀暗腔的压暗系数", ref _profile.CutbankCavityAO, 0.15f, 0.60f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("断层崖脚毛细湿润上升(m)", "河水毛细作用浸润断层底部的高度", ref _profile.CutbankWetRiseM, 0.15f, 1.20f, "即时 0ms", ref anyLiveChanged);
                SliderFloatBoth("砾石洲顺流尖长比(L:W)", "越大沙洲越细长尖锐，告别圆香肠", ref _profile.BarAnisoRatio, 2.00f, 6.50f, "即时+重建", ref anyLiveChanged, ref anyRegenChanged, 3.0f, 5.5f, "低于 2.5 容易退化成圆形沙包");
                SliderFloatBoth("砾石洲顺流尺度频率", "控制单个辫状砾石洲纵向长度尺度", ref _profile.BarFlowFreqAlong, 0.03f, 0.14f, "即时+重建", ref anyLiveChanged, ref anyRegenChanged);
                SliderFloatBoth("活水河床零草高差红线(m)", "高于水面不足此值强制 0% 长草", ref _profile.ActiveBedNoGrassHandM, 0.05f, 0.35f, "瓦片+重建", ref anyTileChanged, ref anyRegenChanged, 0.12f, 0.25f, "低于 0.12m 可能出现河水里长草");
                SliderFloat("岸线毛细湿润带压暗系数", "贴水 0.3~1.2m 湿润岸带反照率压暗比例", ref _profile.ShoreWetDarken, 0.42f, 0.85f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("岸线湿润带水光光滑度", "贴水湿润鹅卵石与泥滩的反光光泽度", ref _profile.ShoreWetSmoothness, 0.45f, 0.95f, "即时 0ms", ref anyLiveChanged);
                EndGroup();
            }

            // ── 组 3：森林核化聚生、4 树种生态位与自疏龄级（9 项） ──
            if (BeginGroup(2))
            {
                SliderFloat("林团核化网格间距(m)", "越小树林团块越密集，越大草原越开阔", ref _profile.CopseGridSizeM, 24.0f, 64.0f, "需点重建", ref anyRegenChanged);
                SliderFloat("草原树林团块总体密度倍率", "整体增减草原核化树林出现概率", ref _profile.CopseDensityScale, 0.00f, 2.20f, "需点重建", ref anyRegenChanged);
                SliderInt("单团块最大树木株数", "每个自然聚生树林团块内最多容纳株数", ref _profile.CopseMaxTrees, 3, 18, "需点重建", ref anyRegenChanged);
                SliderFloat("自疏树冠排斥系数", "控制相邻大树间距（Yoda -3/2 自疏律）", ref _profile.SelfThinningExclK, 0.65f, 1.15f, "需点重建", ref anyRegenChanged, 0.80f, 1.10f, "低于 0.80 容易导致两棵大树树冠穿透糊团");
                SliderFloat("团块中心老巨树核心圈比例", "决定团块内高大老树占比半径", ref _profile.AgeCohortCoreRatio, 0.15f, 0.50f, "需点重建", ref anyRegenChanged);
                SliderFloat("外圈幼树基础缩放比例", "控制团块最外缘年轻幼树与灌丛高度", ref _profile.SaplingOuterScale, 0.28f, 0.65f, "需点重建", ref anyRegenChanged);
                SliderFloat("河岸垂柳/赤杨生态位权重", "提高后河岸湿润走廊林垂枝柳更丰茂", ref _profile.RiparianWillowWeight, 0.00f, 2.00f, "需点重建", ref anyRegenChanged);
                SliderFloat("阶地/路缘白桦生态位权重", "提高后林缘与荒废路旁白桦树更突出", ref _profile.BirchPioneerWeight, 0.00f, 2.00f, "需点重建", ref anyRegenChanged);
                SliderFloat("高坡/阳坡耐旱苍松权重", "提高后高阶地与向阳干坡苍松占比增加", ref _profile.UplandPineWeight, 0.00f, 2.00f, "需点重建", ref anyRegenChanged);
                EndGroup();
            }

            // ── 组 4：树冠抑草、林下腐殖与倒木微生境（7 项） ──
            if (BeginGroup(3))
            {
                SliderFloat("树下主草自然稀疏抑草率", "默认 0.62 保留约 28%–42% 斑驳稀疏矮草（严禁 0% 秃盘）", ref _profile.CanopyGrassSuppressMax, 0.25f, 0.95f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("抑草与落叶带外扩冠径倍数", "决定树下暗土落叶圈相对树冠半径大小", ref _profile.CanopyDriplineExpand, 0.85f, 1.45f, "需点重建", ref anyRegenChanged);
                SliderFloat("树下枯叶腐殖土混入强度", "调节树冠下方枯叶暗土层（Slice 16）浓淡", ref _profile.UnderstoryLitterGain, 0.20f, 1.80f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("树下北侧/湿区青苔浓度", "树下背阴北坡与高湿侧青苔覆层浓度", ref _profile.UnderstoryMossBoost, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("树冠下地表柔暗阴影系数", "林下地面环境压暗系数（越低越阴凉）", ref _profile.UnderstoryAO, 0.62f, 0.96f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("老林倒木与枯立木占比", "成熟老林中自然倒伏苔藓倒木与枯桩比例", ref _profile.DeadwoodRatio, 0.00f, 0.18f, "需点重建", ref anyRegenChanged);
                SliderFloat("倒木顶面青苔披覆强度", "控制倒木朝上受湿面的青苔覆绿程度", ref _profile.NurseLogMossWeight, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                EndGroup();
            }

            // ── 组 5：镜头加密草、3 类“不合群草”与护石微生境（8 项） ──
            if (BeginGroup(4))
            {
                SliderFloat("镜头近景密草加密倍率", "控制 0~42m 前景视锥草海蓬松加密程度", ref _profile.GrassRing0DensityMult, 1.00f, 5.00f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloatBoth("近景高密草环半径(m)", "Ring 0 最高密草海距离相机焦点半径", ref _profile.GrassRing0RadiusM, 24.0f, 60.0f, "即时+瓦片", ref anyLiveChanged, ref anyTileChanged);
                SliderFloatBoth("中景过渡草环半径(m)", "Ring 1 中景草海过渡半径（自动 >= Ring0+12）", ref _profile.GrassRing1RadiusM, 55.0f, 100.0f, "即时+瓦片", ref anyLiveChanged, ref anyTileChanged);
                SliderFloat("异质草① 4 色高草与野麦穗占比", "深绿/橄榄/自然麦金/古铜褐 4 色高草混合占比", ref _profile.WildWheatRatio, 0.00f, 0.28f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("异质草② 水岸/古河槽莎草密度", "河缘与废弃古河槽深绿高莎草密度倍率", ref _profile.RiparianSedgeDensity, 0.00f, 2.20f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("异质草③ 克制细碎野花占比", "林缘与护石周围克制写实小花漂带占比（默认 0.016）", ref _profile.WildflowerDriftDensity, 0.00f, 0.12f, "瓦片 <2ms", ref anyTileChanged, 0.00f, 0.05f, "高于 5% 容易显得繁杂花哨");
                SliderFloat("林缘过渡带高草与野花倍率", "树冠外缘 1.3~2.0 倍冠径处的生态跃迁增幅", ref _profile.EcotoneForbBoost, 0.80f, 2.20f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("巨岩背阴脚护卫草增高倍率", "紧贴巨岩背阴侧 0.3~1.2m 的护卫草高度倍率", ref _profile.NurseRockHeightBoost, 1.00f, 2.10f, "瓦片 <2ms", ref anyTileChanged);
                EndGroup();
            }

            // ── 组 6：荒废双道车辙与百年遗迹返野（7 项） ──
            if (BeginGroup(5))
            {
                SliderFloatBoth("车辙半轮距(m)", "双道车辙距路中线的半距（0.75 = 标准 1.5m 轮距）", ref _profile.RoadHalfGaugeM, 0.55f, 0.95f, "即时+重建", ref anyLiveChanged, ref anyRegenChanged, 0.72f, 0.82f, "标准车辆轮距推荐 0.72~0.82m");
                SliderFloatBoth("单条车辙半宽(m)", "控制单道轮辙粗细与中央草脊宽度", ref _profile.RoadRutHalfWidthM, 0.12f, 0.30f, "即时+重建", ref anyLiveChanged, ref anyRegenChanged);
                SliderFloatBoth("废弃车辙整体留存显隐度", "越低旧路越若隐若现融入草海，越高越清晰", ref _profile.RoadBasePersist, 0.10f, 1.00f, "即时+瓦片", ref anyLiveChanged, ref anyTileChanged);
                SliderFloat("车辙边缘高频锯齿杂草侵入(m)", "野草从边缘与中脊啃蚀车辙的碎裂幅度", ref _profile.RoadGrassEncroachM, 0.02f, 0.24f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("显露车辙底压实土抑草率", "清晰轮辙槽内部压实土对长草的抑制程度", ref _profile.RoadRutGrassSuppress, 0.30f, 0.98f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("人类离开年数（返野演替度）", "控制草原向先锋白桦/顶级橡林及荒路吞没演替", ref _profile.WorldAbandonYears, 15.0f, 150.0f, "需点重建", ref anyRegenChanged);
                SliderFloat("残桥/废墟青苔与缝隙返野度", "旧混凝土与石桥表面返野青苔覆层强度", ref _profile.RuinMossStrength, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                EndGroup();
            }

            // ── 组 7：3A 写实日照光影、色调与树冠着色（7 项） ──
            if (BeginGroup(6))
            {
                SliderFloat("全局画面饱和度（写实基准）", "ACES 后处理饱和度（默认 0.0 保持 3A 写实自然色）", ref _profile.PostSaturation, -6.0f, 12.0f, "即时 0ms", ref anyLiveChanged, -3.0f, 4.0f, "过高容易偏离 3A 写实变成卡通艳绿");
                SliderFloat("全局画面明暗对比度", "ACES 后处理对比度（拉实树影与草坡层次）", ref _profile.PostContrast, 4.0f, 18.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("晴朗暖阳主光强度", "3A 写实日光主方向光强度（默认 2.65）", ref _profile.SunIntensity, 1.80f, 4.00f, "即时 0ms", ref anyLiveChanged, 2.20f, 3.20f, "过高会让草地过曝淹没白机甲");
                SliderFloat("阴影冷青天光偏色强度", "克制天光冷色补光（默认 0.32 防阴影洗白）", ref _profile.ShadowBlueShift, 0.00f, 1.20f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("自然远雾起雾距(m)", "远景空气透视薄霭起始距离（默认 165m）", ref _profile.DayFogStartM, 60.0f, 260.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("树冠法线柔化度（低值写实）", "默认 0.18 保真实枝叶立体明暗，拒绝球面气球", ref _profile.CanopyNormalSmooth, 0.00f, 0.95f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("树冠受光边缘自然透光 SSS", "斜阳穿透枝叶边缘的自然暖光透感强度", ref _profile.CanopySSSStrength, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("画面整体曝光微调", "控制整张画面的明暗基准（默认 0.08 明朗通透）", ref _profile.PostExposure, -1.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("水面与反光柔和光晕", "高阈值轻度光晕，只提亮水面波光和发光单位", ref _profile.PostBloomIntensity, 0.00f, 0.80f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("画面四角柔和暗角", "轻微收暗四角让视线自然聚焦中央", ref _profile.PostVignetteIntensity, 0.00f, 0.45f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("高山积雪起始高度(m)", "高于此海拔的山坡与峰脊开始自然积雪", ref _profile.AlpineSnowLineY, 10.0f, 75.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("陡壁露岩坡度门槛", "比此坡度更陡的绝壁留出冷灰岩石，不积厚雪（0.30 约 45° 以上必露岩）", ref _profile.AlpineSnowSlopeMax, 0.15f, 0.95f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("高山积雪浓厚程度", "调节山顶积雪覆盖的明亮干净程度", ref _profile.AlpineSnowStrength, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("岩壁棱角切面立体感", "加强高山岩石的锐利折面和明暗交界", ref _profile.AlpineRockFacetStrength, 0.00f, 1.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("山谷低雾消散快慢", "越大低谷空气薄雾消散越快，远峰越清晰", ref _profile.HeightFogFalloff, 0.002f, 0.080f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("山谷低雾最浓比例", "控制远处河谷底部轻雾的遮挡程度", ref _profile.HeightFogMaxOpacity, 0.00f, 0.90f, "即时 0ms", ref anyLiveChanged);
                EndGroup();
            }

            // ── 组 8：动态自然氛围与盛行风微气候（12 项） ──
            if (BeginGroup(7))
            {
                SliderFloatBoth("盛行风向角(度)", "统一驱动草海麦浪、流动云影、飘叶与旗形树倾角", ref _profile.PrevailingWindYawDeg, 0.0f, 360.0f, "即时+重建", ref anyLiveChanged, ref anyRegenChanged);
                SliderFloat("平时微风草叶倾角", "没有强阵风时草地保持的轻微顺风斜度", ref _profile.WindBaseLean, 0.00f, 0.65f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("阵风吹倒强度", "一阵风扫过时草浪和树梢俯伏的幅度", ref _profile.WindGustStrength, 0.00f, 1.50f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("阵风推进速度(m/s)", "草浪一阵阵向前滚过去的速度", ref _profile.WindGustSpeed, 0.50f, 10.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("不同草片风向偏转角(度)", "控制一大片和另一大片草倒向不同角度，最大限制 70° 确保相邻草不会顶牛", ref _profile.WindMaxDeflectDeg, 15.0f, 70.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("主风向缓慢变化速度", "控制整体风向随时间来回摆动的快慢", ref _profile.WindDriftSpeed, 0.005f, 0.25f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("飘落树叶与花瓣数量", "调节镜头周围随风飞舞的落叶和花瓣多少", ref _profile.AmbientLeavesDensity, 0.00f, 2.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("滚动风滚草数量", "调节开阔草原上顺风弹跳滚动的干草球多少", ref _profile.AmbientTumbleweedDensity, 0.00f, 2.00f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("流动云影压暗强度", "白天大尺度飘过草原的天蓝流动云影对比度", ref _profile.CloudShadowStrength, 0.00f, 0.65f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("流动云影单云团直径(m)", "每朵云影在大地上投射的物理跨度", ref _profile.CloudScaleM, 120.0f, 450.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("35~65m 风吹麦浪波峰透光", "草海迎风波峰暖金次表面散射提亮强度", ref _profile.GrassWaveSSS, 0.00f, 0.80f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("浅滩水底双层实时焦散强度", "浅水鹅卵石底的日光折射水波光斑强度", ref _profile.WaterCausticsIntensity, 0.00f, 0.90f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("草地风梳流场梳理强度", "无风时也保留顺滑梳理的麦浪纹理感", ref _profile.GrassFlowStrength, 0.00f, 1.50f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("草地风梳流场跨度(m)", "单道顺风梳理丝带的横向跨度大小", ref _profile.GrassFlowScaleM, 8.0f, 60.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("风梳亮脊与暗缝反差", "拉大草叶汇集亮脊与分开露根暗缝的立体层次", ref _profile.GrassRidgeContrast, 0.00f, 1.20f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("3D 阵风湍流波带尺度(m)", "控制大阵风连绵扫过草海时的波带宽度", ref _profile.GrassTurbulenceScaleM, 10.0f, 80.0f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("阳光草尖丝绸高光强度", "草尖随风泛起的暖橄榄金丝绸亮带强度", ref _profile.GrassSilkSpecStrength, 0.00f, 1.80f, "即时 0ms", ref anyLiveChanged, 0.00f, 1.00f, "建议保持 <= 1.00，过高会让草地泛白压低白机甲辨识度");
                SliderFloat("天光冷青丝绒反光强度", "草叶被风压弯朝向天空时泛起的冷青丝绒质感", ref _profile.GrassSkySheenStrength, 0.00f, 1.20f, "即时 0ms", ref anyLiveChanged);
                EndGroup();
            }

            // ── 组 9：构图留白、三级林缘与边缘藏缝（10 项 · ECO-R13~R15 / R17） ──
            if (BeginGroup(8))
            {
                SliderFloatBoth("开阔地目标留白比例", "保持开阔草原通透清爽（0.72~0.80），把细节聚到边缘角落", ref _profile.OpenMeadowWhitespaceRatio, 0.50f, 0.90f, "瓦片+重建", ref anyTileChanged, ref anyRegenChanged);
                SliderFloat("道具向边缘锚点聚拢强度", "林缘/路弯/岩脚/水湾/遗迹边集中摆放中大型非草道具", ref _profile.EdgeAnchorClustering, 0.20f, 1.00f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("林团高度三级离散差", "主/次/幼三级高矮错落对比，消除等高克隆树干墙", ref _profile.ForestTierHeightSpread, 0.10f, 0.40f, "需点重建", ref anyRegenChanged);
                SliderFloat("林缘灌木裙覆盖率", "林团面向草坡外圈灌木裙覆盖弧长比例", ref _profile.ForestEdgeShrubSkirtRatio, 0.20f, 0.85f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("陡坎顶灌木与垂藤遮缝率", "遮盖陡坎刀切上沿的比例（保留部分自然断层露面）", ref _profile.CutbankTopHideRatio, 0.20f, 0.80f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("陡坎脚滚石与碎石裙密度", "陡坎坡脚半埋咬合滚石与碎石裙收口密度", ref _profile.CutbankBaseRubbleDensity, 0.30f, 1.80f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("陡坎材质去黄压暗系数", "降低土黄饱和度，消除刺眼拉丝黄年糕观感", ref _profile.CutbankSaturationScale, 0.45f, 1.20f, "即时 0ms", ref anyLiveChanged);
                SliderFloat("陡坎背阴最低环境光底线", "抬升陡坎背阴天光底线，彻底消灭死黑炭条", ref _profile.CutbankMinAmbientFloor, 0.25f, 0.72f, "即时 0ms", ref anyLiveChanged);
                SliderInt("岩石群最少贴身子岩数量", "每块主岩强制搭配的咬合子岩数量（告别孤立灰土豆）", ref _profile.RockClusterMinChildren, 1, 4, "瓦片 <2ms", ref anyTileChanged);
                SliderFloatBoth("岩石距道路中心额外净距(m)", "防止任何主岩或子岩卡进车辙/侵占路面", ref _profile.RockRoadClearanceM, 0.50f, 2.00f, "瓦片+重建", ref anyTileChanged, ref anyRegenChanged, 0.70f, 1.60f, "低于 0.7m 可能导致大石头擦边车辙");
                EndGroup();
            }

            // ── 组 10：雪线绝生区、河岸聚团与故事引导（8 项 · ECO-R16~R19） ──
            if (BeginGroup(9))
            {
                SliderFloatBoth("高山雪线绝生海拔(m)", "高于此海拔 100% 禁生草、绿灌木、藤蔓、栅栏与杂物", ref _profile.SnowlineNoFloraY, 9.5f, 15.0f, "瓦片+重建", ref anyTileChanged, ref anyRegenChanged, 10.5f, 14.0f, "过高会让雪顶长草或插栅栏");
                SliderFloat("陡岩禁生坡度阈值(度)", "比此更陡的裸岩面禁止一切立式植物", ref _profile.SteepRockNoFloraSlopeDeg, 26.0f, 45.0f, "瓦片 <2ms", ref anyTileChanged, 28.0f, 40.0f, "过高会让绝壁长出小灌木");
                SliderFloat("尖山包棱角岩块包覆密度", "平滑尖峰三阶棱角岩块+碎石扇叠搭密度", ref _profile.CragArmorClusterDensity, 0.30f, 1.60f, "需点重建", ref anyRegenChanged);
                SliderFloat("河岸挺水植物允许覆盖占比", "强制保留 55%~65% 干净卵石/湿砂透气岸线", ref _profile.BankFloraClusterCoverage, 0.15f, 0.70f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("芦苇羽穗去荧光饱和上限", "压住羽穗饱和度，拒绝荧光亮黄火柴棍", ref _profile.ReedPlumeMaxSat, 0.18f, 0.55f, "即时 0ms", ref anyLiveChanged, 0.18f, 0.42f, "高于 0.42 羽穗会显得发亮荧光");
                SliderFloat("路弯桥头故事配景稀疏度", "仅限 5 类锚点断续摆放残栅栏/矮石墙/路标（<3%）", ref _profile.RoadsideStoryDensity, 0.00f, 1.50f, "瓦片 <2ms", ref anyTileChanged);
                SliderFloat("裸斑去正圆破碎度", "增强域扭曲与尖角锐化，禁止直径>3m正圆白秃盘", ref _profile.BarePatchBreakupStrength, 0.20f, 0.85f, "即时 0ms", ref anyLiveChanged);
                SliderFloatBoth("场景整体轮廓概括度开关", "0=半写实细腻质感，1=清爽风格化干净大块面", ref _profile.StylizedSilhouetteSimplify, 0.00f, 1.00f, "即时+瓦片", ref anyLiveChanged, ref anyTileChanged);
                EndGroup();
            }

            EditorGUILayout.EndScrollView();

            if (anyLiveChanged || anyTileChanged || anyRegenChanged)
            {
                if (_profile.GrassRing1RadiusM < _profile.GrassRing0RadiusM + 12f)
                {
                    _profile.GrassRing1RadiusM = Mathf.Clamp(_profile.GrassRing0RadiusM + 12f, 55f, 100f);
                }
                EditorUtility.SetDirty(_profile);
                _profile.ApplyToRuntime(notifyLive: anyLiveChanged || anyTileChanged, notifyTiles: anyTileChanged);
                if (anyRegenChanged)
                {
                    _pendingTerrainRegen = true;
                }
                SceneView.RepaintAll();
            }
        }

        private void DrawHeaderToolbar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("后人类自然生态规则 · 60 项全开放实时调参台", EditorStyles.boldLabel);
            GUILayout.FlexibleSpace();
            EditorGUI.BeginChangeCheck();
            _profile = (TerrainEcologyProfile)EditorGUILayout.ObjectField(_profile, typeof(TerrainEcologyProfile), false, GUILayout.Width(210f));
            if (EditorGUI.EndChangeCheck() && _profile != null)
            {
                _profile.ApplyToRuntime(notifyLive: true, notifyTiles: true);
                _pendingTerrainRegen = false;
            }
            EditorGUILayout.EndHorizontal();

            if (_profile == null)
            {
                EditorGUILayout.EndVertical();
                return;
            }

            EditorGUILayout.Space(4f);
            EditorGUILayout.BeginHorizontal();
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = _pendingTerrainRegen ? new Color(0.32f, 0.85f, 0.45f) : new Color(0.42f, 0.72f, 0.92f);
            string rebuildLabel = _pendingTerrainRegen
                ? "★ 应用规则并重新生成地形（有未生效规则改动）"
                : "应用规则并重新生成地形";
            if (GUILayout.Button(rebuildLabel, GUILayout.Height(30f)))
            {
                AssetDatabase.SaveAssets();
                _pendingTerrainRegen = false;
                _profile.RequestRegenerateTerrain();
                SetStatus($"已按「{_profile.PresetLabel}」规则重新生成当前场景地形。", MessageType.Info);
                SceneView.RepaintAll();
            }
            GUI.backgroundColor = new Color(0.95f, 0.78f, 0.36f);
            if (GUILayout.Button("一键拍多参数对比图", GUILayout.Width(150f), GUILayout.Height(30f)))
            {
                AssetDatabase.SaveAssets();
                _profile.RequestCaptureCompare();
                SetStatus("已触发 4 套生态预设重建地形对比截图（输出至 G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p2/）。", MessageType.Info);
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void DrawPresetAndIoBar()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("一键切换预设：", GUILayout.Width(86f));
            if (GUILayout.Button("吉卜力默认")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.GhibliPrairieDefault);
            if (GUILayout.Button("茂密森林河谷")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.DenseForestValley);
            if (GUILayout.Button("粗犷多岩浅滩")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.RockyBraidedShoal);
            if (GUILayout.Button("荒野高草返野")) ApplyPresetAndRebuild(TerrainEcologyVisualPreset.WildOvergrownMeadow);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(2f);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("构图风格预设：", GUILayout.Width(86f));
            if (GUILayout.Button($"半写实艺术整理（推荐）{(_profile.CompositionStyleLabel == "半写实艺术整理" ? " ✓" : "")}"))
                ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset.StylizedOrganizedSemiReal);
            if (GUILayout.Button($"清爽风格化（备选）{(_profile.CompositionStyleLabel == "清爽风格化" ? " ✓" : "")}"))
                ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset.CleanStylizedPrairie);
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(2f);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("恢复默认"))
            {
                Undo.RecordObject(_profile, "恢复生态默认参数");
                _profile.ResetToDefault();
                EditorUtility.SetDirty(_profile);
                _profile.RequestRegenerateTerrain();
                _pendingTerrainRegen = false;
                SetStatus("已恢复为「吉卜力默认草原河谷」全部 60 项参数并重建地形。", MessageType.Info);
            }
            if (GUILayout.Button("另存为新预设"))
            {
                SaveAsNewPresetAsset();
            }
            if (GUILayout.Button("导出 JSON"))
            {
                ExportPresetJson();
            }
            if (GUILayout.Button("导入 JSON"))
            {
                ImportPresetJson();
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private void ApplyPresetAndRebuild(TerrainEcologyVisualPreset preset)
        {
            Undo.RecordObject(_profile, "切换生态预设");
            _profile.ApplyPreset(preset);
            EditorUtility.SetDirty(_profile);
            _pendingTerrainRegen = false;
            _profile.RequestRegenerateTerrain();
            SetStatus($"已切换至预设「{TerrainEcologyProfile.GetPresetDisplayName(preset)}」并同步应用规则与画面。", MessageType.Info);
            SceneView.RepaintAll();
        }

        private void ApplyCompositionStyleAndRebuild(TerrainCompositionStyleVisualPreset style)
        {
            Undo.RecordObject(_profile, "切换构图风格预设");
            _profile.ApplyCompositionStyle(style);
            EditorUtility.SetDirty(_profile);
            _pendingTerrainRegen = false;
            _profile.RequestRegenerateTerrain();
            SetStatus($"已切换构图风格为「{TerrainEcologyProfile.GetCompositionStyleDisplayName(style)}」并重建当前场景地形。", MessageType.Info);
            SceneView.RepaintAll();
        }

        private bool BeginGroup(int idx)
        {
            bool hasFilter = !string.IsNullOrWhiteSpace(_searchFilter);
            if (hasFilter)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.LabelField(GroupTitles[idx], EditorStyles.boldLabel);
                return true;
            }
            _groupExpanded[idx] = EditorGUILayout.Foldout(_groupExpanded[idx], GroupTitles[idx], true, EditorStyles.foldoutHeader);
            if (!_groupExpanded[idx]) return false;
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            return true;
        }

        private static void EndGroup()
        {
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(3f);
        }

        private bool MatchesFilter(string label, string tooltip)
        {
            if (string.IsNullOrWhiteSpace(_searchFilter)) return true;
            return label.IndexOf(_searchFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   tooltip.IndexOf(_searchFilter, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void SliderFloat(
            string label,
            string tooltip,
            ref float value,
            float min,
            float max,
            string modeTag,
            ref bool dirtyFlag,
            float guardMin = float.NegativeInfinity,
            float guardMax = float.PositiveInfinity,
            string guardTip = null)
        {
            if (!MatchesFilter(label, tooltip)) return;
            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            float next = EditorGUILayout.Slider(new GUIContent(label, tooltip), value, min, max);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(_profile, "调整生态参数 " + label);
                value = next;
                dirtyFlag = true;
            }
            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(64f));
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(guardTip) && (value < guardMin || value > guardMax))
            {
                EditorGUILayout.HelpBox($"[自然规律提醒] {guardTip}（仍允许自由试验对比）", MessageType.Warning);
            }
        }

        private void SliderFloatBoth(
            string label,
            string tooltip,
            ref float value,
            float min,
            float max,
            string modeTag,
            ref bool dirtyFlagA,
            ref bool dirtyFlagB,
            float guardMin = float.NegativeInfinity,
            float guardMax = float.PositiveInfinity,
            string guardTip = null)
        {
            bool changed = false;
            SliderFloat(label, tooltip, ref value, min, max, modeTag, ref changed, guardMin, guardMax, guardTip);
            if (changed)
            {
                dirtyFlagA = true;
                dirtyFlagB = true;
            }
        }

        private void SliderInt(
            string label,
            string tooltip,
            ref int value,
            int min,
            int max,
            string modeTag,
            ref bool dirtyFlag)
        {
            if (!MatchesFilter(label, tooltip)) return;
            EditorGUILayout.BeginHorizontal();
            EditorGUI.BeginChangeCheck();
            int next = EditorGUILayout.IntSlider(new GUIContent(label, tooltip), value, min, max);
            if (EditorGUI.EndChangeCheck())
            {
                Undo.RecordObject(_profile, "调整生态参数 " + label);
                value = next;
                dirtyFlag = true;
            }
            GUILayout.Label(modeTag, EditorStyles.miniLabel, GUILayout.Width(64f));
            EditorGUILayout.EndHorizontal();
        }

        private void CreateDefaultProfileAsset()
        {
            string dir = Path.GetDirectoryName(TerrainEcologyProfile.DefaultAssetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var asset = CreateInstance<TerrainEcologyProfile>();
            asset.ResetToDefault();
            AssetDatabase.CreateAsset(asset, TerrainEcologyProfile.DefaultAssetPath);
            AssetDatabase.SaveAssets();
            _profile = asset;
            _profile.ApplyToRuntime(notifyLive: true, notifyTiles: true);
            SetStatus($"已创建默认生态配置文件：{TerrainEcologyProfile.DefaultAssetPath}", MessageType.Info);
        }

        private void SaveAsNewPresetAsset()
        {
            string path = EditorUtility.SaveFilePanelInProject(
                "另存为新生态预设",
                "ecology_preset_custom",
                "asset",
                "选择保存新生态配置文件的位置（支持跨生态/跨项目直接复用）",
                "Assets/GameRes/Raw/Terrain/Planets/earth");
            if (string.IsNullOrEmpty(path)) return;
            var clone = Instantiate(_profile);
            clone.PresetLabel = Path.GetFileNameWithoutExtension(path);
            AssetDatabase.CreateAsset(clone, path);
            AssetDatabase.SaveAssets();
            _profile = clone;
            SetStatus($"已另存为独立预设资产：{path}", MessageType.Info);
        }

        private void ExportPresetJson()
        {
            const string defaultDir = "G:/AI-Work/Output/terrain-pcg-showcase/presets";
            Directory.CreateDirectory(defaultDir);
            string path = EditorUtility.SaveFilePanel("导出生态参数 JSON", defaultDir, "ecology_preset", "json");
            if (string.IsNullOrEmpty(path)) return;
            File.WriteAllText(path, _profile.ExportJson(prettyPrint: true));
            SetStatus($"已导出 60 项参数 JSON：{path}", MessageType.Info);
        }

        private void ImportPresetJson()
        {
            const string defaultDir = "G:/AI-Work/Output/terrain-pcg-showcase/presets";
            string startDir = Directory.Exists(defaultDir) ? defaultDir : "G:/AI-Work/Output";
            string path = EditorUtility.OpenFilePanel("导入生态参数 JSON", startDir, "json");
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            Undo.RecordObject(_profile, "导入生态参数 JSON");
            if (_profile.ImportJson(File.ReadAllText(path)))
            {
                EditorUtility.SetDirty(_profile);
                _pendingTerrainRegen = false;
                _profile.RequestRegenerateTerrain();
                SetStatus($"已导入并应用 JSON 预设：{Path.GetFileName(path)}", MessageType.Info);
            }
            else
            {
                SetStatus($"导入 JSON 失败，请检查文件格式：{path}", MessageType.Error);
            }
        }

        private void SetStatus(string msg, MessageType type)
        {
            _statusMessage = msg;
            _statusType = type;
        }
    }
}
