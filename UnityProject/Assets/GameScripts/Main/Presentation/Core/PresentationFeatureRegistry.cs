// PL-INF-01 → production/design/presentation-track/handoff/PL-INF-01.md
using System;
using System.Collections.Generic;

namespace BinGames.Presentation
{
    /// <summary>当前分支用哪套默认值（D24）：PL 分支 = AI 评审通过即开；合进主线时把这里改成 false，全部回到“合主线默认”（一律关）。</summary>
    public static class PresentationBranch
    {
        public const bool IsPL = true;
    }

    /// <summary>一条功能登记：ID、开关名、两套默认值、档位键（档位文件归 PL-INF-02，暂为 "-"）。</summary>
    public sealed class PresentationFeature
    {
        public readonly string Id;
        public readonly string Switch;
        public readonly bool DefaultPL;
        public readonly bool DefaultMain;
        public readonly string TierKey;
        public readonly PresentationAccessUse AccessUse;

        public PresentationFeature(
            string id,
            string switchName,
            bool defaultPL,
            bool defaultMain,
            string tierKey,
            PresentationAccessUse accessUse = PresentationAccessUse.None)
        {
            Id = id;
            Switch = switchName;
            DefaultPL = defaultPL;
            DefaultMain = defaultMain;
            TierKey = tierKey;
            AccessUse = accessUse;
        }

        public bool Default => PresentationBranch.IsPL ? DefaultPL : DefaultMain;
    }

    /// <summary>
    /// PL 功能登记表（唯一真相；FEATURES.md 与它逐行一致，PresentationValidate.FeaturesDoc 断言）。
    /// 新功能在 <see cref="Table"/> 里加一行；运行时开关只经 <see cref="Set"/> / <see cref="SetAll"/>，宿主每帧按它启停模块。
    /// </summary>
    public static class PresentationFeatureRegistry
    {
        /// <summary>宿主总开关：关 = 全部 PL 模块停用、画面回到现状。</summary>
        public const string HostId = "pl.host";
        /// <summary>宿主自检探针（每帧建 / 移 64 个方块）；只在自检里登记进宿主，默认两套都关。</summary>
        public const string ProbeId = "pl.probe";
        /// <summary>PL-QA-01 采集标定靶（编辑器里的 PresentationCaptureTarget）：只在采集 / 自检里登记进宿主，默认两套都关。</summary>
        public const string CaptureId = "pl.capture";
        /// <summary>PL-RP-01 渲染管线试验垫片（编辑器里的 RpTrialShim：URP 试验影子里把 Standard / 地形 surface shader 换成 URP 能画的）：只在试验采集 / 自检里登记，默认两套都关。</summary>
        public const string RpTrialId = "pl.rptrial";
        /// <summary>PL-VEH-02 机器表现 Rig（VehicleRigModule：掉头先转车身、起步抬头、急停前倾、转弯侧倾、悬浮浮动）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string VehRigId = "pl.vehrig";
        /// <summary>M3 / PL-VEH-03a 地表采样与贴地悬挂（VehicleGroundModule：4 点微地形采样、临界阻尼俯仰/侧倾/高度补偿）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string VehGroundId = "pl.vehground";
        /// <summary>PL-ART-01 运行时正式美术装配管道（PresentationArtModule：内容 ID 映射、多部件装配、三段键、引用计数、战痕贴图）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string ArtId = "pl.art";
        /// <summary>M4 / PL-VEH-05 炮塔平滑转向与开火后坐（TurretRigModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string TurretRigId = "pl.turretrig";
        /// <summary>M4 / PL-MORPH-01 接入形变演出（MorphShowcaseModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string MorphId = "pl.morph";
        /// <summary>M4 / PL-VFX-01 统一特效对象池（VfxPoolModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string VfxId = "pl.vfx";
        /// <summary>M4 / PL-LOG-02 建筑工作动效（BuildingWorkAnimModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string BldAnimId = "pl.bldanim";
        /// <summary>M5 / PL-EVT-01 世界事件演出调度与八项事件视觉（WorldEventsPresentationModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string EventsId = "pl.events";
        /// <summary>PL-INF-08 可访问性订阅桥（PresentationAccessBridge）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string AccessId = "pl.access";
        /// <summary>PL-AUD-01 音频框架（PresentationAudio：定位发声、并发上限、循环与闪避）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string AudioId = "pl.audio";
        /// <summary>PL-CMB-01 内核实例化单位与弹体立体化（CombatFormModule）：正式游戏登记，PL 分支开、合主线关。</summary>
        public const string CmbFormsId = "pl.cmbforms";
        /// <summary>PL-LOG-01b 管线流体叠加层（PipeFlowOverlay）。</summary>
        public const string PipeFlowId = "pl.pipeflow";
        /// <summary>PL-LOG-01a 传送带近景弧形带面与货块起伏（BeltDetailOverlay）。</summary>
        public const string BeltDetailId = "pl.beltdetail";
        /// <summary>PL-MAT-03 选中圈、命令涟漪与网点体积幽灵（SelectionDecalRenderer / BuildGhostView）。</summary>
        public const string IndicatorsId = "pl.indicators";
        /// <summary>PL-HUD-01a/01c 血量读数、冷却环、叠层与读条。</summary>
        public const string HudId = "pl.hud";
        /// <summary>PL-HUD-02 威胁方向边缘箭头与抵达圈。</summary>
        public const string ThreatId = "pl.threat";
        /// <summary>PL-UI-01 UI Toolkit 轻量动效预设。</summary>
        public const string UiMotionId = "pl.uimotion";
        /// <summary>PL-CAM-04 拍照模式与宣传机位。</summary>
        public const string PhotoModeId = "pl.photomode";
        /// <summary>PL-CAM-01 RTS 相机平滑缩放与惯性。</summary>
        public const string CamFeelId = "pl.camfeel";
        /// <summary>PL-CAM-03 镜头序列扩展。</summary>
        public const string CutscenesId = "pl.cutscenes";
        /// <summary>PL-HUD-01b 伤害数字（B+C 混合聚合）。</summary>
        public const string DmgNumId = "pl.dmgnum";
        /// <summary>PL-LOG-01c 信号网络数据流与静默夜熄灭。</summary>
        public const string SignalNetId = "pl.signalnet";
        /// <summary>PL-INF-06 画质注册表与滞回自动降级。</summary>
        public const string QualityId = "pl.quality";
        /// <summary>PL-TER-02 微地形纯表现缓起伏。</summary>
        public const string MicroReliefId = "pl.microrelief";
        /// <summary>PL-TER-05 建造格线贴合起伏与不可建淡出。</summary>
        public const string BuildGridId = "pl.buildgrid";
        /// <summary>PL-TER-06 远景环低精度地貌。</summary>
        public const string FarRingId = "pl.farring";
        /// <summary>PL-VEH-06 底盘读法数据驱动档位。</summary>
        public const string ChassisId = "pl.chassis";
        /// <summary>PL-VEH-07 履带/轮印 4096 段环形缓冲。</summary>
        public const string TrackTrailId = "pl.tracktrail";
        /// <summary>PL-LIQ-04 涉液涟漪与 V 形尾迹。</summary>
        public const string RipplesId = "pl.ripples";
        /// <summary>PL-LOOK-01 三套整体观感预设（默认 B_WarmDust）。</summary>
        public const string LookId = "pl.look";
        /// <summary>PL-MAT-01 写实 PBR-lite 色板与 VAT 着色器。</summary>
        public const string MatPaletteId = "pl.matpalette";
        /// <summary>PL-MAT-02 受损 2 级与可选磨损。</summary>
        public const string MatDamageId = "pl.matdamage";
        /// <summary>PL-MAT-04 接地软阴影与接缝压暗。</summary>
        public const string ContactShadowId = "pl.contactshadow";
        /// <summary>PL-TER-04 地形 shader 家族（含湿润/霜与软雾互斥）。</summary>
        public const string GroundFamilyId = "pl.groundfamily";
        /// <summary>PL-TER-03 群系遮罩与领地边界羽化。</summary>
        public const string BiomesId = "pl.biomes";
        /// <summary>PL-LIQ-00 液体折射源（URP Opaque Texture）。</summary>
        public const string RefractionId = "pl.refraction";
        /// <summary>PL-LIQ-01 液体家族 9 预设。</summary>
        public const string LiquidsId = "pl.liquids";
        /// <summary>PL-LIQ-02 岸线泡沫与浅滩渐变。</summary>
        public const string ShorelineId = "pl.shoreline";
        /// <summary>PL-LIQ-03b 17 种物质纹样 v2。</summary>
        public const string MatterGlyphsId = "pl.matterglyphs";
        /// <summary>PL-ATM-01 天空、雾、昼夜联动。</summary>
        public const string AtmosphereId = "pl.atmosphere";
        /// <summary>PL-ATM-02 天气表现升级。</summary>
        public const string WeatherFxId = "pl.weatherfx";
        /// <summary>PL-NIGHT-01 静默夜与夜间假灯。</summary>
        public const string NightLightsId = "pl.nightlights";
        /// <summary>PL-FAC-01 阵营轮廓与发光语言。</summary>
        public const string FactionLangId = "pl.factionlang";
        /// <summary>PL-MENU-01 主菜单 3D 背景小景。</summary>
        public const string MenuDioramaId = "pl.menudiorama";

        private static readonly PresentationFeature[] Table =
        {
            new PresentationFeature(HostId, "PresentationHost.Enabled", true, false, "-"),
            new PresentationFeature(ProbeId, "PresentationProbeModule", false, false, "-"),
            new PresentationFeature(CaptureId, "PresentationCaptureTarget", false, false, "-"),
            new PresentationFeature(RpTrialId, "RpTrialShim", false, false, "-"),
            new PresentationFeature(VehRigId, "VehicleRigModule", true, false, "VehicleRig"),
            new PresentationFeature(VehGroundId, "VehicleGroundModule", true, false, "-"),
            new PresentationFeature(ArtId, "PresentationArt", true, false, "-"),
            new PresentationFeature(TurretRigId, "TurretRigModule", true, false, "TurretRig", PresentationAccessUse.Flash),
            new PresentationFeature(MorphId, "MorphShowcaseModule", true, false, "-", PresentationAccessUse.Flash | PresentationAccessUse.Shake | PresentationAccessUse.Nudge),
            new PresentationFeature(VfxId, "VfxPoolModule", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(BldAnimId, "BuildingWorkAnimModule", true, false, "-"),
            new PresentationFeature(EventsId, "WorldEventsPresentationModule", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(AccessId, "PresentationAccess", true, false, "-"),
            new PresentationFeature(AudioId, "PresentationAudio", true, false, "-"),
            new PresentationFeature(CmbFormsId, "CombatFormModule", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(PipeFlowId, "PipeFlowOverlay", true, false, "-"),
            new PresentationFeature(BeltDetailId, "BeltDetailOverlay", true, false, "-"),
            new PresentationFeature(IndicatorsId, "SelectionIndicators", true, false, "-", PresentationAccessUse.Colorblind),
            new PresentationFeature(HudId, "WorldHudReadouts", true, false, "-", PresentationAccessUse.Colorblind),
            new PresentationFeature(ThreatId, "ThreatIndicators", true, false, "-", PresentationAccessUse.Flash | PresentationAccessUse.Colorblind),
            new PresentationFeature(UiMotionId, "UiMotion", true, false, "-", PresentationAccessUse.Shake | PresentationAccessUse.SlowMotion | PresentationAccessUse.Nudge),
            new PresentationFeature(PhotoModeId, "PhotoMode", true, false, "-"),
            new PresentationFeature(CamFeelId, "CameraFeel", true, false, "-"),
            new PresentationFeature(CutscenesId, "CutsceneShots", true, false, "-", PresentationAccessUse.Nudge),
            new PresentationFeature(DmgNumId, "DamageNumbers", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(SignalNetId, "SignalNetView", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(QualityId, "PresentationQuality", true, false, "-"),
            new PresentationFeature(MicroReliefId, "MicroRelief", true, false, "-"),
            new PresentationFeature(BuildGridId, "BuildGridConform", true, false, "-", PresentationAccessUse.Colorblind),
            new PresentationFeature(FarRingId, "FarRing", true, false, "-"),
            new PresentationFeature(ChassisId, "ChassisProfiles", true, false, "-"),
            new PresentationFeature(TrackTrailId, "TrackTrail", true, false, "-"),
            new PresentationFeature(RipplesId, "LiquidRipples", true, false, "-"),
            new PresentationFeature(LookId, "LookPresets", true, false, "-"),
            new PresentationFeature(MatPaletteId, "PalettePbrLite", true, false, "-"),
            new PresentationFeature(MatDamageId, "DamageTiers", true, false, "-"),
            new PresentationFeature(ContactShadowId, "ContactShadows", true, false, "-"),
            new PresentationFeature(GroundFamilyId, "GroundFamily", true, false, "-"),
            new PresentationFeature(BiomesId, "BiomeMask", true, false, "-"),
            new PresentationFeature(RefractionId, "RefractionSource", true, false, "-"),
            new PresentationFeature(LiquidsId, "LiquidFamily", true, false, "-"),
            new PresentationFeature(ShorelineId, "Shoreline", true, false, "-"),
            new PresentationFeature(MatterGlyphsId, "MatterGlyphsV2", true, false, "-", PresentationAccessUse.Colorblind),
            new PresentationFeature(AtmosphereId, "AtmosphereDirector", true, false, "-"),
            new PresentationFeature(WeatherFxId, "WeatherFxDirector", true, false, "-", PresentationAccessUse.Flash),
            new PresentationFeature(NightLightsId, "NightLightsView", true, false, "-"),
            new PresentationFeature(FactionLangId, "FactionLanguage", true, false, "-"),
            new PresentationFeature(MenuDioramaId, "MenuDiorama", true, false, "-", PresentationAccessUse.Nudge | PresentationAccessUse.Shake | PresentationAccessUse.SlowMotion),
        };

        private static readonly Dictionary<string, bool> State = new Dictionary<string, bool>(StringComparer.Ordinal);

        static PresentationFeatureRegistry()
        {
            ResetToDefaults();
        }

        public static IReadOnlyList<PresentationFeature> Features => Table;

        /// <summary>每次开关变化 +1（宿主据此判断要不要对账，零分配）。</summary>
        public static int Revision { get; private set; }

        public static bool IsRegistered(string id) => id != null && State.ContainsKey(id);

        /// <summary>未登记的 ID 一律当关。</summary>
        public static bool IsOn(string id) => id != null && State.TryGetValue(id, out bool on) && on;

        public static void Set(string id, bool on)
        {
            if (!IsRegistered(id))
            {
                throw new ArgumentException($"PL 功能 {id} 没在 PresentationFeatureRegistry 登记");
            }
            if (State[id] != on)
            {
                State[id] = on;
                Revision++;
            }
        }

        public static void SetAll(bool on)
        {
            foreach (PresentationFeature f in Table)
            {
                Set(f.Id, on);
            }
        }

        public static void ResetToDefaults()
        {
            foreach (PresentationFeature f in Table)
            {
                State[f.Id] = f.Default;
            }
            Revision++;
        }
    }
}
