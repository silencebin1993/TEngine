using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Terrain;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 新地形 11 视角 1080p 实机画质验收截图器（输出至 G:/AI-Work/Output/terrain-pcg-showcase/，绝不污染 C 盘与仓库）。
    /// 涵盖 01~04 基础样板（原野/荒漠镇/丛林镇/深夜自发光）与 05~11 定点复拍
    /// （弯路无锯齿 / (87,223)无紫条 / (51,71)生态矿脉石头融土 / 跨Chunk湖泊零接缝 / 16~26m高山大悬崖 / 广袤大草原 / 蔚蓝海湾沙滩）。
    /// </summary>
    public static class TerrainV6SampleShowcaseCapture
    {
        public const string OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase";
        public const int Width = 1920;
        public const int Height = 1080;
        private const uint ShowcaseSeed = 20261228u;

        [MenuItem("QA/Terrain/一键拍摄新地形 11 视角实机验收图", false, 313)]
        public static void CaptureFromMenu()
        {
            bool ok = CaptureAll(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("截图失败", report, "确定");
        }

        /// <summary>无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6SampleShowcaseCapture.CaptureBatch</summary>
        public static void CaptureBatch()
        {
            bool ok = CaptureAll(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        public static bool CaptureAll(out string report)
        {
            Directory.CreateDirectory(OutputDir);

            // 先创建隔离的临时场景拍摄，避免 NewScene(Single) 触发 UnloadUnusedAssets 销毁预先加载的 ScriptableObject
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            if (pack == null)
            {
                if (!BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.Build(out string buildSummary))
                {
                    report = $"[Showcase] 打包 PlanetArtPack 失败: {buildSummary}";
                    return false;
                }
                pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            }
            if (pack == null)
            {
                report = $"[Showcase] 加载 PlanetArtPack 仍为 null: {BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath}";
                return false;
            }

            var root = new GameObject("_ShowcaseRoot");
            PlanetRuntimeContext ctx = null;
            TerrainV6WorldPresenter presenter = null;
            var camGo = new GameObject("ShowcaseCam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.backgroundColor = new Color(0.84f, 0.77f, 0.66f, 1f);
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 720f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;

            var sunGo = new GameObject("ShowcaseSun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.78f;
            sun.shadowBias = 0.03f;
            sun.shadowNormalBias = 0.35f;
            sun.intensity = 2.05f;
            sun.color = new Color(1.0f, 0.90f, 0.74f, 1f);
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            // ACES 后处理 Volume（增强突袭4立体明暗对比，保持夜晚发光保留率 >= 0.90）
            var volProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = volProfile.Add<Tonemapping>(true);
            tm.mode.Override(TonemappingMode.ACES);
            var bloom = volProfile.Add<Bloom>(true);
            bloom.threshold.Override(1.0f);
            bloom.intensity.Override(0.45f);
            var colorAdj = volProfile.Add<ColorAdjustments>(true);
            colorAdj.contrast.Override(10.0f);
            colorAdj.saturation.Override(4.0f);
            var vignette = volProfile.Add<Vignette>(true);
            vignette.intensity.Override(0.16f);
            vignette.smoothness.Override(0.45f);
            var volGo = new GameObject("ShowcaseVolume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.sharedProfile = volProfile;

            List<Material> emissiveRefs = null;
            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);

            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                Debug.Log($"[ShowcaseDiag] pack={(pack != null)} | alb={(pack?.AlbedoHeightArray != null)}({pack?.AlbedoHeightArray?.graphicsFormat}) | nrm={(pack?.NormalSmoothAoArray != null)} | gm={(pack?.GroundMaterialTemplate != null)} | gmShader={(pack?.GroundMaterialTemplate?.shader != null ? pack.GroundMaterialTemplate.shader.name : "NULL")} | cliffMat={(pack?.CliffTrimMaterial != null)} | ruinMat={(pack?.RuinStampMaterial != null)} | propMat={(pack?.PropIndirectMaterial != null)} | decalMat={(pack?.DecalAtlasMaterial != null)}");
                var resolver = new TerrainVisualThemeResolver("earth", pack, TerrainVisualMode.Formal);
                ctx.BindVisualTheme(resolver);
                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);

                // 按连续高度贴地摆放基地自发光锚点（专用于 01/04 夜晚发光对比，拍完 04 即隐藏防穿帮）
                var emissiveAnchorRoot = new GameObject("_BaseEmissiveProbes");
                emissiveAnchorRoot.transform.SetParent(root.transform, false);
                emissiveRefs = CreateBaseEmissiveAnchors(emissiveAnchorRoot.transform, presenter);

                TerrainV6MacroPlan plan = ctx.Source.Plan;

                // 定位两座样板城镇
                Vector3 town0Pos = new Vector3(68f, 0f, 12f);
                Vector3 town1Pos = new Vector3(-24f, 0f, 76f);
                var lms = plan.Landmarks;
                if (lms.IsCreated)
                {
                    for (int i = 0; i < lms.Length; i++)
                    {
                        if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter)
                        {
                            float gy = SampleRenderGroundY(presenter, lms[i].OriginX, lms[i].OriginY);
                            if (lms[i].ParentTownId == 0) town0Pos = new Vector3(lms[i].OriginX, gy, lms[i].OriginY);
                            else if (lms[i].ParentTownId == 1) town1Pos = new Vector3(lms[i].OriginX, gy, lms[i].OriginY);
                        }
                    }
                }

                // 定位 05~11 专项定点机位
                LocateCurvedRoadCloseUp(plan, presenter, out Vector3 roadLook, out Vector3 roadCamOffset);
                Vector3 p87Look = new Vector3(87f, SampleRenderGroundY(presenter, 87f, 223f), 223f);
                Vector3 p51Look = new Vector3(51f, SampleRenderGroundY(presenter, 51f, 71f), 71f);
                LocateChunkSeamLake(plan, presenter, out Vector3 seamLakeLook, out Vector3 seamLakeCamOffset);
                LocateMountainCliff(plan, presenter, out Vector3 cliffLook, out Vector3 cliffCamOffset);
                LocateGrassland(plan, presenter, out Vector3 grassLook, out Vector3 grassCamOffset);
                LocateOceanBay(plan, out Vector3 bayLook, out Vector3 bayCamOffset);

                int totalMagenta = 0;

                // ── 01：自然原野 + 基地发光锚点 + 暖金长阴影 ──
                Vector3 startLook = new Vector3(0f, SampleRenderGroundY(presenter, 0f, 0f), 0f);
                SyncAndApplyDay(presenter, sun, cam, startLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, startLook, startLook + new Vector3(-34f, 28f, -38f),
                    Path.Combine(OutputDir, "01_natural_valley_cliff.png"), presenter, out float lumDay);
                float dayEmissiveAvg = MeasureBrightBlueCenter(readTex);
                // 拍完 01 立即隐藏测试用白盒发光探针，防止 02/03 左上角穿帮
                emissiveAnchorRoot.SetActive(false);

                // ── 02：干旱荒漠废墟城镇（TownId=0） ──
                SyncAndApplyDay(presenter, sun, cam, town0Pos, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, town0Pos, town0Pos + new Vector3(-28f, 26f, -30f),
                    Path.Combine(OutputDir, "02_desert_ruin_town.png"), presenter, out _);

                // ── 03：丛林废墟城镇（TownId=1） ──
                SyncAndApplyDay(presenter, sun, cam, town1Pos, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, town1Pos, town1Pos + new Vector3(-34f, 30f, -36f),
                    Path.Combine(OutputDir, "03_jungle_overgrown_town.png"), presenter, out _);

                // ── 04：深夜 00:30 自发光保留对比（硬门禁 nightEmissiveRatio >= 0.90） ──
                emissiveAnchorRoot.SetActive(true);
                SyncAndApplyDay(presenter, sun, cam, startLook, false);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, startLook, startLook + new Vector3(-34f, 28f, -38f),
                    Path.Combine(OutputDir, "04_night_emission_check.png"), presenter, out float lumNight, out float nightEmissiveAvg);

                float emissiveRatio = dayEmissiveAvg > 0.01f ? nightEmissiveAvg / dayEmissiveAvg : 1f;
                emissiveAnchorRoot.SetActive(false);

                // ── 05：弯路近景特写（验 0 处 1m 道路锯齿 + 浅灰公路暖沙半埋路肩） ──
                SyncAndApplyDay(presenter, sun, cam, roadLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, roadLook, roadLook + roadCamOffset,
                    Path.Combine(OutputDir, "05_verify_road_smooth.png"), presenter, out _);

                // ── 06：精确 (87, 223) 复拍（验四条平行深紫条带彻底消失） ──
                SyncAndApplyDay(presenter, sun, cam, p87Look, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, p87Look, p87Look + new Vector3(-24f, 25f, -26f),
                    Path.Combine(OutputDir, "06_verify_87_223_no_stripes.png"), presenter, out _);

                // ── 07：精确 (51, 71) 复拍（验矿脉柔化、生态平滑过渡、石头 1.15m 融土去黑边） ──
                SyncAndApplyDay(presenter, sun, cam, p51Look, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, p51Look, p51Look + new Vector3(-20f, 18f, -22f),
                    Path.Combine(OutputDir, "07_verify_biome_ore_rock_blend.png"), presenter, out _);

                // ── 08：跨 32m Chunk 湖泊边界近景（验 0 竖线接缝 + 0 水面亮线错位） ──
                SyncAndApplyDay(presenter, sun, cam, seamLakeLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, seamLakeLook, seamLakeLook + seamLakeCamOffset,
                    Path.Combine(OutputDir, "08_verify_chunk_seam_lake.png"), presenter, out _);

                // ── 09：16~26m 雄伟高山与层状大悬崖 ──
                SyncAndApplyDay(presenter, sun, cam, cliffLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, cliffLook, cliffLook + cliffCamOffset,
                    Path.Combine(OutputDir, "09_mountain_cliff.png"), presenter, out _);

                // ── 10：近中景广袤温带大草原 ──
                SyncAndApplyDay(presenter, sun, cam, grassLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, grassLook, grassLook + grassCamOffset,
                    Path.Combine(OutputDir, "10_grassland.png"), presenter, out _);

                // ── 11：蔚蓝海湾与金色沙滩 ──
                SyncAndApplyDay(presenter, sun, cam, bayLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, bayLook, bayLook + bayCamOffset,
                    Path.Combine(OutputDir, "11_ocean_bay.png"), presenter, out _);

                // ── 12：起伏坡地 9×9 贴地建造格线验证（含不可建 45° 警示斜纹） ──
                Vector3 gridLook = LocateSlopedBuildGridSpot(plan, presenter);
                SyncAndApplyDay(presenter, sun, cam, gridLook, true);
                var prevHeightSampler = WorldTerrainOverlay.GenV6HeightSampler;
                var prevBuildSampler = WorldTerrainOverlay.GenV6BuildableSampler;
                WorldTerrainOverlay buildGridOverlay = null;
                try
                {
                    WorldTerrainOverlay.GenV6HeightSampler = (wx, wz) => SampleRenderGroundY(presenter, wx, wz);
                    WorldTerrainOverlay.GenV6BuildableSampler = (gx, gz) =>
                    {
                        ctx.Source.Sample(gx, gz, out byte tc, out _);
                        return TerrainV6NavMeta.IsBuildable(tc);
                    };
                    buildGridOverlay = new WorldTerrainOverlay(root.transform, 0.55f, 0.03f, terrainView: false, localGrid: true);
                    buildGridOverlay.GridLines = true;
                    buildGridOverlay.UpdateLocalGridStandalone(new GridCell(Mathf.RoundToInt(gridLook.x), Mathf.RoundToInt(gridLook.z)));
                    totalMagenta += CaptureViewSafe(cam, rt, readTex, gridLook, gridLook + new Vector3(-11f, 12.5f, -12f),
                        Path.Combine(OutputDir, "12_build_grid_slope.png"), presenter, out _);
                }
                finally
                {
                    buildGridOverlay?.Dispose();
                    WorldTerrainOverlay.GenV6HeightSampler = prevHeightSampler;
                    WorldTerrainOverlay.GenV6BuildableSampler = prevBuildSampler;
                }

                // ── 方案 1 新增：双镜头三档地表验收（G:/AI-Work/Output/terrain-pcg-showcase/dual-cam/） ──
                // 包含 5 张近景肉鸽正交直控特写 (orthoSize 10~12m) + 1 张透视贴地特写对比 + 3 张高空 RTS 战略全景 (orthoSize 38~44m)
                string dualCamDir = Path.Combine(OutputDir, "dual-cam");
                Directory.CreateDirectory(dualCamDir);

                Vector3 oreCracksLook = new Vector3(51f, SampleRenderGroundY(presenter, 51f, 71f), 71f);
                Vector3 riverbankLook = LocateRiverbankPebbleSpot(plan, presenter, seamLakeLook);
                Vector3 beachWetLook = LocateBeachWetSandSpot(plan, presenter, bayLook);

                try
                {
                    // (A) 1 张透视极近贴地特写对比（验证 POM 立体碎石/柏油颗粒与零糊图）
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                    SyncAndApplyDay(presenter, sun, cam, roadLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, roadLook, roadLook + new Vector3(-6.8f, 6.4f, -7.2f),
                        Path.Combine(dualCamDir, "rogue_00_persp_closeup.png"), presenter, out _);

                    // (B) 5 张近景肉鸽正交直控特写（orthographic=true, orthoSize=10.5~11.5m，模拟正式游戏直控俯视视角）
                    cam.orthographic = true;
                    Vector3 rogueOrthoOff = new Vector3(-34f, 44f, -34f);

                    cam.orthographicSize = 10.5f;
                    SyncAndApplyDay(presenter, sun, cam, roadLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, roadLook, roadLook + rogueOrthoOff,
                        Path.Combine(dualCamDir, "rogue_01_desert_road.png"), presenter, out _);

                    cam.orthographicSize = 11.0f;
                    SyncAndApplyDay(presenter, sun, cam, oreCracksLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, oreCracksLook, oreCracksLook + rogueOrthoOff,
                        Path.Combine(dualCamDir, "rogue_02_ore_cracks.png"), presenter, out _);

                    cam.orthographicSize = 11.0f;
                    SyncAndApplyDay(presenter, sun, cam, grassLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, grassLook, grassLook + rogueOrthoOff,
                        Path.Combine(dualCamDir, "rogue_03_grassland_soil.png"), presenter, out _);

                    cam.orthographicSize = 10.5f;
                    SyncAndApplyDay(presenter, sun, cam, riverbankLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, riverbankLook, riverbankLook + rogueOrthoOff,
                        Path.Combine(dualCamDir, "rogue_04_riverbank_pebbles.png"), presenter, out _);

                    cam.orthographicSize = 11.5f;
                    SyncAndApplyDay(presenter, sun, cam, beachWetLook, true);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, beachWetLook, beachWetLook + rogueOrthoOff,
                        Path.Combine(dualCamDir, "rogue_05_beach_wet_sand.png"), presenter, out _);

                    // (C) 3 张高空 RTS 战略全景（orthographic=true, orthoSize=40~44m，viewRadius=6 保全景铺满无裁边）
                    Vector3 rtsOrthoOff = new Vector3(-68f, 92f, -68f);

                    cam.orthographicSize = 42.0f;
                    SyncAndApplyDay(presenter, sun, cam, town0Pos, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, town0Pos, town0Pos + rtsOrthoOff,
                        Path.Combine(dualCamDir, "rts_01_desert_town_macro.png"), presenter, out _);

                    cam.orthographicSize = 42.0f;
                    SyncAndApplyDay(presenter, sun, cam, grassLook, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, grassLook, grassLook + rtsOrthoOff,
                        Path.Combine(dualCamDir, "rts_02_grassland_jungle_macro.png"), presenter, out _);

                    cam.orthographicSize = 44.0f;
                    Vector3 rtsBayLook = new Vector3(bayLook.x + 12f, Mathf.Max(bayLook.y, 0f), bayLook.z - 8f);
                    SyncAndApplyDay(presenter, sun, cam, rtsBayLook, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, rtsBayLook, rtsBayLook + rtsOrthoOff,
                        Path.Combine(dualCamDir, "rts_03_mountain_bay_macro.png"), presenter, out _);
                }
                finally
                {
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                }

                // ── 突袭4 + 轻吉卜力专项验收（G:/AI-Work/Output/terrain-pcg-showcase/sudden-strike/） ──
                string ssDir = Path.Combine(OutputDir, "sudden-strike");
                Directory.CreateDirectory(ssDir);
                try
                {
                    // 1. 开阔温带草原 + 林缘低角度贴地特写（锚定 (-14, 25) 避开高架铁路桥，专门检验纯 3D 立体草叶与融地效果）
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                    Vector3 meadowLowLook = new Vector3(-14f, SampleRenderGroundY(presenter, -14f, 25f), 25f);
                    SyncAndApplyDay(presenter, sun, cam, meadowLowLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, meadowLowLook, meadowLowLook + new Vector3(-10f, 5.2f, -11.5f),
                        Path.Combine(ssDir, "ss_01_grass_ghibli_closeup.png"), presenter, out _);

                    // 2. 带标线公路 + 废墟镇主街与沿路线性套件（正对真实 town0Pos，无白盒探针与香肠死胡同）
                    Vector3 roadTownLook = town0Pos + new Vector3(-8f, 0f, -6f);
                    roadTownLook.y = SampleRenderGroundY(presenter, roadTownLook.x, roadTownLook.z);
                    SyncAndApplyDay(presenter, sun, cam, roadTownLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, roadTownLook, roadTownLook + new Vector3(-24f, 19f, -26f),
                        Path.Combine(ssDir, "ss_02_road_barriers_town.png"), presenter, out _);

                    // 3. 中高空弹坑群 + 阶梯梯田 + 台地山峰 + 云影
                    cam.orthographic = true;
                    cam.orthographicSize = 36f;
                    Vector3 craterTerraceLook = new Vector3(cliffLook.x * 0.62f, SampleRenderGroundY(presenter, cliffLook.x * 0.62f, cliffLook.z * 0.62f), cliffLook.z * 0.62f);
                    SyncAndApplyDay(presenter, sun, cam, craterTerraceLook, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, craterTerraceLook, craterTerraceLook + new Vector3(-56f, 74f, -56f),
                        Path.Combine(ssDir, "ss_03_craters_terraces_rts.png"), presenter, out _);

                    // 4. 河岸芦苇 + 四层通透海湾浪花（直接锚定已验证的海湾浅滩 shoreline）
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                    Vector3 reedsBayLook = beachWetLook;
                    SyncAndApplyDay(presenter, sun, cam, reedsBayLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, reedsBayLook, reedsBayLook + new Vector3(-22f, 15f, -24f),
                        Path.Combine(ssDir, "ss_04_river_reeds_bay.png"), presenter, out _);
                }
                finally
                {
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                }

                // ── 新写实金橄榄草原河谷 × 蔓生现代工业废墟城 专项验收（G:/AI-Work/Output/terrain-pcg-showcase/urban-prairie/） ──
                string upDir = Path.Combine(OutputDir, "urban-prairie");
                Directory.CreateDirectory(upDir);
                try
                {
                    // 1. up_01：主力蔓生工业废墟城（TownId=1）宽柏油街 + 2~3层大楼 + 垂藤 + 高架铁轨桥 + 龙门吊 + 跨街双管道（避开高架背挡立面，对齐 img_01）
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                    Vector3 urbanLook = town1Pos;
                    Vector3 urbanCamOff = new Vector3(26f, 16.5f, -30f);
                    if (presenter.TryFindUrbanViaduct(1, out PlannedLandmarkSlot viaductSlot))
                    {
                        float vy = SampleRenderGroundY(presenter, viaductSlot.OriginX, viaductSlot.OriginY);
                        Vector3 vPos = new Vector3(viaductSlot.OriginX, vy, viaductSlot.OriginY);
                        float vRad = (viaductSlot.Rotation90 * 90f) * Mathf.Deg2Rad;
                        Vector3 vFwd = new Vector3(Mathf.Cos(vRad), 0f, Mathf.Sin(vRad));
                        Vector3 vSide = new Vector3(-vFwd.z, 0f, vFwd.x);
                        urbanLook = Vector3.Lerp(town1Pos, vPos, 0.35f);
                        urbanLook.y = SampleRenderGroundY(presenter, urbanLook.x, urbanLook.z);
                        // 从高架桥侧前方斜望主街，同时露齐大楼立面、高架、龙门吊与跨街双管道
                        urbanCamOff = vSide * 26f - vFwd * 22f + new Vector3(0f, 16.5f, 0f);
                    }
                    else if (presenter.TryFindTownCenter(1, out PlannedLandmarkSlot town1Slot))
                    {
                        urbanLook = new Vector3(town1Slot.OriginX, SampleRenderGroundY(presenter, town1Slot.OriginX, town1Slot.OriginY), town1Slot.OriginY);
                    }
                    SyncAndApplyDay(presenter, sun, cam, urbanLook, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, urbanLook + new Vector3(0f, 2.0f, 0f),
                        urbanLook + urbanCamOff,
                        Path.Combine(upDir, "up_01_overgrown_urban_street.png"), presenter, out _);

                    // 2. up_02：青苔双拱石断桥 + 落石 + 辫状鹅卵石浅河 + 陡峭黄土河岸（对齐 img_08 3/4 斜俯视）
                    Vector3 bridgeLook = seamLakeLook;
                    Vector3 bridgeCamOff = new Vector3(-24f, 16f, -26f);
                    Vector3 bridgeRiverTangent = new Vector3(0f, 0f, 1f);
                    if (presenter.TryFindStoneArchBridge(out PlannedLandmarkSlot bridgeSlot))
                    {
                        float by = Mathf.Max(SampleRenderGroundY(presenter, bridgeSlot.OriginX, bridgeSlot.OriginY), TerrainV6Const.DefaultWaterLevelY);
                        bridgeLook = new Vector3(bridgeSlot.OriginX, by, bridgeSlot.OriginY);
                        float rad = (bridgeSlot.Rotation90 * 90f) * Mathf.Deg2Rad;
                        Vector3 bridgeFwd = new Vector3(Mathf.Cos(rad), 0f, Mathf.Sin(rad));
                        Vector3 bridgeSide = new Vector3(-bridgeFwd.z, 0f, bridgeFwd.x);
                        bridgeRiverTangent = bridgeSide;
                        bridgeCamOff = (-bridgeFwd * 18f + bridgeSide * 22f) + new Vector3(0f, 16.5f, 0f);
                    }
                    SyncAndApplyDay(presenter, sun, cam, bridgeLook, true, viewRadius: 6);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, bridgeLook + new Vector3(0f, 1.2f, 0f),
                        bridgeLook + bridgeCamOff,
                        Path.Combine(upDir, "up_02_stone_arch_bridge_river.png"), presenter, out _);

                    // 3. up_03：中高空 45°~55° 战略俯瞰“蔓生工业废墟城 ↔ 道路衔接 ↔ 草原河谷与石拱断桥”
                    Vector3 panLook = Vector3.Lerp(urbanLook, bridgeLook, 0.35f);
                    panLook.y = SampleRenderGroundY(presenter, panLook.x, panLook.z);
                    SyncAndApplyDay(presenter, sun, cam, panLook, true, viewRadius: 7);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, panLook,
                        panLook + new Vector3(-56f, 64f, -58f),
                        Path.Combine(upDir, "up_03_town_to_prairie_panorama.png"), presenter, out _);

                    // 4. up_04：近景肉鸽视角锚定真实弯曲主河谷段（带鹅卵石浅滩 + 纯3D立体草原 + 灰白圆石）
                    cam.orthographic = true;
                    cam.orthographicSize = 11.5f;
                    Vector3 prairieBase = bridgeLook + bridgeRiverTangent * 22f;
                    Vector3 prairieLook = LocateRiverbankPebbleSpot(plan, presenter, prairieBase);
                    SyncAndApplyDay(presenter, sun, cam, prairieLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, prairieLook,
                        prairieLook + new Vector3(-34f, 40f, -34f),
                        Path.Combine(upDir, "up_04_prairie_valley_closeup.png"), presenter, out _);

                    // 5. up_05：1:1 复刻用户反馈截图机位（seed=20261228, (-14, 25), 17:17 暖金, 约 52° 斜俯视）
                    cam.orthographic = false;
                    cam.fieldOfView = 42f;
                    Vector3 userMeadowLook = new Vector3(-14f, SampleRenderGroundY(presenter, -14f, 25f), 25f);
                    SyncAndApplyDay(presenter, sun, cam, userMeadowLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, userMeadowLook,
                        userMeadowLook + new Vector3(0f, 16.5f, -12.5f),
                        Path.Combine(upDir, "up_05_user_view_meadow_verify.png"), presenter, out _);

                    // 6. up_06：1:1 对标 img_08 宏阔河谷纵深机位（斜后撤 40m+、高 24~26m、fov=38°：前景野径 → 断桥 → 宽阔蜿蜒沙洲浅溪与冲刷岸 → 远景连绵草原）
                    Vector3 matchFwd = Vector3.right;
                    Vector3 matchSide = Vector3.forward;
                    Vector3 matchLook = bridgeLook;
                    Vector3 bridgeOrigin = bridgeLook;
                    if (presenter.TryFindStoneArchBridge(out PlannedLandmarkSlot img08Bridge))
                    {
                        float by = Mathf.Max(SampleRenderGroundY(presenter, img08Bridge.OriginX, img08Bridge.OriginY), TerrainV6Const.DefaultWaterLevelY);
                        float yawDeg = Mathf.Abs(img08Bridge.YawDegrees) > 1e-3f ? img08Bridge.YawDegrees : (img08Bridge.Rotation90 * 90f);
                        float yawRad = yawDeg * Mathf.Deg2Rad;
                        matchFwd = new Vector3(Mathf.Cos(yawRad), 0f, -Mathf.Sin(yawRad));
                        matchSide = new Vector3(-matchFwd.z, 0f, matchFwd.x);
                        bridgeOrigin = new Vector3(img08Bridge.OriginX, by + 0.6f, img08Bridge.OriginY);
                        matchLook = bridgeOrigin + matchSide * 10.0f;
                    }
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                    Vector3 matchCamPos = bridgeOrigin - matchFwd * 24f - matchSide * 40f + new Vector3(0f, 25f, 0f);
                    SyncAndApplyDay(presenter, sun, cam, matchLook, true, viewRadius: 8);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, matchLook, matchCamPos,
                        Path.Combine(upDir, "up_06_img08_bridge_valley_match.png"), presenter, out _);

                    // 7. up_07：近距草坡岸缘低斜视（同时拍清细野草丝、风化苔岩与平缓鹅卵石浅滩，避开底部土坎切角）
                    Vector3 closeLook = LocateRiverbankPebbleSpot(plan, presenter, bridgeOrigin + matchSide * 22f);
                    cam.orthographic = false;
                    cam.fieldOfView = 40f;
                    Vector3 closeCamPos = closeLook - matchFwd * 8.0f - matchSide * 9.5f + new Vector3(0f, 4.4f, 0f);
                    SyncAndApplyDay(presenter, sun, cam, closeLook, true, viewRadius: 5);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, closeLook + new Vector3(0f, 0.25f, 0f), closeCamPos,
                        Path.Combine(upDir, "up_07_prairie_close_grass_verify.png"), presenter, out _);
                }
                finally
                {
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                }

                // 切回原点汇总基准统计
                SyncAndApplyDay(presenter, sun, cam, startLook, true);

                string json = "{\n" +
                              $"  \"seed\": {ShowcaseSeed},\n" +
                              $"  \"shots_count\": 12,\n" +
                              $"  \"dual_cam_shots_count\": 9,\n" +
                              $"  \"sudden_strike_shots_count\": 4,\n" +
                              $"  \"urban_prairie_shots_count\": 5,\n" +
                              $"  \"active_chunks\": {presenter.ActiveChunkCount},\n" +
                              $"  \"active_buckets\": {presenter.Renderer.ActiveBucketCount},\n" +
                              $"  \"trim_instances\": {presenter.LastTrimInstanceCount},\n" +
                              $"  \"decal_instances\": {presenter.LastDecalInstanceCount},\n" +
                              $"  \"scatter_instances\": {presenter.LastScatterInstanceCount},\n" +
                              $"  \"ruin_instances\": {presenter.LastRuinInstanceCount},\n" +
                              $"  \"town0_pos\": [{town0Pos.x:F1}, {town0Pos.z:F1}],\n" +
                              $"  \"town1_pos\": [{town1Pos.x:F1}, {town1Pos.z:F1}],\n" +
                              $"  \"road_verify_pos\": [{roadLook.x:F1}, {roadLook.z:F1}],\n" +
                              $"  \"seam_lake_pos\": [{seamLakeLook.x:F1}, {seamLakeLook.z:F1}],\n" +
                              $"  \"mountain_cliff_pos\": [{cliffLook.x:F1}, {cliffLook.y:F1}, {cliffLook.z:F1}],\n" +
                              $"  \"grassland_pos\": [{grassLook.x:F1}, {grassLook.z:F1}],\n" +
                              $"  \"ocean_bay_pos\": [{bayLook.x:F1}, {bayLook.z:F1}],\n" +
                              $"  \"magenta_pixels\": {totalMagenta},\n" +
                              $"  \"day_avg_luma\": {lumDay:F4},\n" +
                              $"  \"night_avg_luma\": {lumNight:F4},\n" +
                              $"  \"night_emissive_retention_ratio\": {emissiveRatio:F4}\n" +
                              "}\n";
                File.WriteAllText(Path.Combine(OutputDir, "showcase_metrics.json"), json);

                report = $"[Showcase] 完成 12 视角 1080p 截图至 {OutputDir} | chunks={presenter.ActiveChunkCount} | buckets={presenter.Renderer.ActiveBucketCount} | " +
                         $"trims={presenter.LastTrimInstanceCount}, decals={presenter.LastDecalInstanceCount}, scatter={presenter.LastScatterInstanceCount}, ruins={presenter.LastRuinInstanceCount} | " +
                         $"magenta={totalMagenta} | dayLuma={lumDay:F3} | nightLuma={lumNight:F3} | nightEmissiveRatio={emissiveRatio:F3}";
                return totalMagenta == 0;
            }
            finally
            {
                cam.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                if (emissiveRefs != null) foreach (var m in emissiveRefs) if (m != null) UnityEngine.Object.DestroyImmediate(m);
            }
        }

        private static void SyncAndApplyDay(TerrainV6WorldPresenter presenter, Light sun, Camera cam, Vector3 focus, bool isDay, int viewRadius = 4)
        {
            presenter.SyncWindow(focus, viewRadius, isDay ? 0.72f : 0.02f, 0.016f, true, sun);
            presenter.Atmosphere.ApplyToScene(sun, cam, overrideFog: true, overrideSun: true, ambientScale: 1.0f);
            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_PL_Wetness", 0f);
            Shader.SetGlobalFloat("_PL_Frost", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
            Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
        }

        private static Vector3 LocateRiverbankPebbleSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, Vector3 fallback)
        {
            float bestScore = -1e6f;
            Vector3 best = fallback;
            for (int dz = -24; dz <= 24; dz += 3)
            {
                for (int dx = -24; dx <= 24; dx += 3)
                {
                    float wx = fallback.x + dx;
                    float wz = fallback.z + dz;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    // 优先挑选紧贴水际的浅滩鹅卵石岸线（-0.25m <= WaterDepth <= +0.25m）
                    if (s.WaterDepth < -0.35f || s.WaterDepth > 0.30f) continue;
                    float score = 15f - Mathf.Abs(s.WaterDepth) * 28f - s.SlopeGrade * 6f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = new Vector3(wx, Mathf.Max(SampleRenderGroundY(presenter, wx, wz), TerrainV6Const.DefaultWaterLevelY), wz);
                    }
                }
            }
            return best;
        }

        private static Vector3 LocateBeachWetSandSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, Vector3 fallback)
        {
            float bestScore = -1e6f;
            Vector3 best = fallback;
            for (int dz = -28; dz <= 28; dz += 3)
            {
                for (int dx = -28; dx <= 28; dx += 3)
                {
                    float wx = fallback.x + dx;
                    float wz = fallback.z + dz;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    if (s.WaterDepth < -0.50f || s.WaterDepth > 0.25f) continue;
                    float score = 15f - Mathf.Abs(s.WaterDepth + 0.08f) * 24f - s.SlopeGrade * 12f + (s.IsOcean != 0 ? 4f : 0f);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = new Vector3(wx, Mathf.Max(SampleRenderGroundY(presenter, wx, wz), TerrainV6Const.DefaultWaterLevelY), wz);
                    }
                }
            }
            return best;
        }

        private static int CaptureViewRaw(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, string pngPath,
            TerrainV6WorldPresenter presenter, out float avgLuma)
        {
            RenderCameraToTex(cam, rt, tex, lookAt, camPos, presenter);
            File.WriteAllBytes(pngPath, tex.EncodeToPNG());
            Color32[] px = tex.GetPixels32();
            int magenta = 0;
            double lumaSum = 0;
            for (int i = 0; i < px.Length; i++)
            {
                byte r = px[i].r, g = px[i].g, b = px[i].b;
                if (r > 220 && b > 220 && g < 35) magenta++;
                lumaSum += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            }
            avgLuma = (float)(lumaSum / px.Length);
            return magenta;
        }

        private static Vector3 LocateSlopedBuildGridSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter)
        {
            float bestScore = -1e6f;
            float bx = 36f, bz = 24f;
            for (int z = -90; z <= 90; z += 4)
            {
                for (int x = -90; x <= 90; x += 4)
                {
                    float dist = Mathf.Sqrt(x * x + z * z);
                    if (dist < 24f || dist > 90f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, x, z);
                    if (s.WaterDepth > -0.25f || s.RoadMask > 0.25f) continue;
                    if (s.SlopeGrade < 0.14f || s.SlopeGrade > 0.42f) continue;
                    float score = 20f - Mathf.Abs(s.SlopeGrade - 0.26f) * 40f - dist * 0.05f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bx = x;
                        bz = z;
                    }
                }
            }
            return new Vector3(bx, SampleRenderGroundY(presenter, bx, bz), bz);
        }

        private static float SampleRenderGroundY(TerrainV6WorldPresenter presenter, float wx, float wz)
        {
            return presenter.SampleContinuousHeight(wx, wz) + presenter.Renderer.OriginOffset.y;
        }

        private static Vector3 ClampCameraPos(TerrainV6WorldPresenter presenter, Vector3 camPos)
        {
            float groundH = SampleRenderGroundY(presenter, camPos.x, camPos.z);
            camPos.y = Mathf.Max(camPos.y, Mathf.Max(groundH, TerrainV6Const.DefaultWaterLevelY) + 7.5f);
            return camPos;
        }

        private static void LocateCurvedRoadCloseUp(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camOffset)
        {
            float bestScore = -1e6f;
            float rx = 28f, rz = 12f;
            for (int z = -96; z <= 96; z += 4)
            {
                for (int x = -96; x <= 96; x += 4)
                {
                    float dist = Mathf.Sqrt(x * x + z * z);
                    if (dist < 18f || dist > 96f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, x, z);
                    if (s.RoadMask < 0.72f || s.WaterDepth > 0f) continue;
                    // 优先挑选斜向 35°~55° 弯道段（最考验 1m 锯齿消除效果）
                    float diagFactor = Mathf.Min(Mathf.Abs(s.RoadTangent.x), Mathf.Abs(s.RoadTangent.y));
                    float score = diagFactor * 20f + s.RoadMask * 4f - Mathf.Abs(dist - 42f) * 0.08f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        rx = x;
                        rz = z;
                    }
                }
            }
            lookAt = new Vector3(rx, SampleRenderGroundY(presenter, rx, rz), rz);
            camOffset = new Vector3(-14f, 13.5f, -15f);
        }

        private static void LocateChunkSeamLake(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camOffset)
        {
            float bestScore = -1e6f;
            Vector3 bestPt = new Vector3(0f, TerrainV6Const.DefaultWaterLevelY, 16f);
            Vector3 bestOffset = new Vector3(-18f, 16f, -18f);

            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.LakeBasin && z.Kind != MacroZoneKind.RiverChannel) continue;
                    int minCx = TerrainV6Math.FloorDiv(z.MinX, 32);
                    int maxCx = TerrainV6Math.FloorDiv(z.MaxX, 32);
                    int minCy = TerrainV6Math.FloorDiv(z.MinY, 32);
                    int maxCy = TerrainV6Math.FloorDiv(z.MaxY, 32);

                    // 沿穿过湖面的 32m 竖直边界 x = cx * 32 采样
                    for (int cx = minCx + 1; cx <= maxCx; cx++)
                    {
                        float seamX = cx * 32f;
                        for (float sz = z.MinY; sz <= z.MaxY; sz += 4f)
                        {
                            ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, seamX, sz);
                            if (s.WaterDepth < 0.08f) continue;
                            ContinuousTerrainSample shore = TerrainV6ContinuousField.Sample(plan, seamX, sz + 7f);
                            float hasShoreBonus = shore.WaterDepth <= 0f ? 6.0f : 0f;
                            float dist = Mathf.Sqrt(seamX * seamX + sz * sz);
                            float score = 10f + hasShoreBonus + Mathf.Clamp01(s.WaterDepth) * 4f - dist * 0.015f;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestPt = new Vector3(seamX, TerrainV6Const.DefaultWaterLevelY, sz);
                                bestOffset = new Vector3(-16f, 16f, -20f);
                            }
                        }
                    }

                    // 沿穿过湖面的 32m 水平边界 z = cy * 32 采样
                    for (int cy = minCy + 1; cy <= maxCy; cy++)
                    {
                        float seamZ = cy * 32f;
                        for (float sx = z.MinX; sx <= z.MaxX; sx += 4f)
                        {
                            ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, sx, seamZ);
                            if (s.WaterDepth < 0.08f) continue;
                            ContinuousTerrainSample shore = TerrainV6ContinuousField.Sample(plan, sx + 7f, seamZ);
                            float hasShoreBonus = shore.WaterDepth <= 0f ? 6.0f : 0f;
                            float dist = Mathf.Sqrt(sx * sx + seamZ * seamZ);
                            float score = 10f + hasShoreBonus + Mathf.Clamp01(s.WaterDepth) * 4f - dist * 0.015f;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                bestPt = new Vector3(sx, TerrainV6Const.DefaultWaterLevelY, seamZ);
                                bestOffset = new Vector3(-20f, 16f, -16f);
                            }
                        }
                    }
                }
            }

            lookAt = bestPt;
            camOffset = bestOffset;
        }

        private static void LocateMountainCliff(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camOffset)
        {
            Vector3 sunToLight = -(Quaternion.Euler(31f, 136f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;

            float bestPeakScore = -1e6f;
            float peakX = 135f, peakZ = -95f, peakH = 12f;

            for (int gz = -264; gz <= 264; gz += 12)
            {
                for (int gx = -264; gx <= 264; gx += 12)
                {
                    float dist = Mathf.Sqrt(gx * gx + gz * gz);
                    if (dist < 78f || dist > 280f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                    if (s.IsOcean != 0 || s.Height < 9.0f) continue;

                    float score = s.Height * 1.65f + Mathf.Min(s.SlopeGrade, 1.5f) * 5.0f - dist * 0.012f;
                    if (score > bestPeakScore)
                    {
                        bestPeakScore = score;
                        peakX = gx;
                        peakZ = gz;
                        peakH = s.Height;
                    }
                }
            }

            float bestCliffScore = -1e6f;
            Vector3 bestCliffPt = new Vector3(peakX, peakH * 0.65f, peakZ);
            Vector2 bestOutDir = new Vector2(-0.72f, -0.69f);

            for (int rStep = 1; rStep <= 3; rStep++)
            {
                float rad = rStep * 8f;
                for (int k = 0; k < 12; k++)
                {
                    float ang = k * (Mathf.PI * 2f / 12f);
                    float cx = peakX + Mathf.Cos(ang) * rad;
                    float cz = peakZ + Mathf.Sin(ang) * rad;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, cx, cz);
                    if (s.IsOcean != 0 || s.SlopeGrade < 0.30f) continue;

                    Vector2 nXZ = new Vector2(s.Normal.x, s.Normal.z);
                    if (nXZ.sqrMagnitude < 1e-4f) nXZ = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
                    nXZ.Normalize();

                    float sunLit = Vector2.Dot(nXZ, sunXZ);
                    float cScore = s.Height * 0.75f + Mathf.Min(s.SlopeGrade, 1.6f) * 14.0f + sunLit * 6.5f;
                    if (cScore > bestCliffScore)
                    {
                        bestCliffScore = cScore;
                        bestCliffPt = new Vector3(cx, Mathf.Lerp(s.Height, peakH, 0.35f), cz);
                        bestOutDir = nXZ;
                    }
                }
            }

            lookAt = new Vector3(bestCliffPt.x, Mathf.Max(bestCliffPt.y, SampleRenderGroundY(presenter, bestCliffPt.x, bestCliffPt.z)), bestCliffPt.z);
            float camRise = Mathf.Clamp(peakH - lookAt.y + 15f, 13f, 24f);
            camOffset = new Vector3(bestOutDir.x * 44f, camRise, bestOutDir.y * 44f);
        }

        private static void LocateGrassland(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camOffset)
        {
            camOffset = new Vector3(-36f, 24f, -38f);
            float bestScore = -1e6f;
            float gx = -130f, gz = -95f;
            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.NaturalBiomePatch || z.BiomeId != BiomeIdV6.TemperateValley) continue;
                    float dist = Mathf.Sqrt((float)z.Ax * z.Ax + (float)z.Ay * z.Ay);
                    float score = (z.Radius >= 65 ? 120f : 0f) + z.Radius * 1.2f - Mathf.Abs(dist - 155f) * 0.35f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        gx = z.Ax;
                        gz = z.Ay;
                    }
                }
            }
            lookAt = new Vector3(gx, SampleRenderGroundY(presenter, gx, gz), gz);
        }

        private static void LocateOceanBay(TerrainV6MacroPlan plan, out Vector3 lookAt, out Vector3 camOffset)
        {
            float oceanMidDeg = 42f;
            float coastDist = 210f;
            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind == MacroZoneKind.OceanSector)
                    {
                        oceanMidDeg = (int)z.SubSeed;
                        coastDist = Mathf.Max(130f, z.Radius);
                        break;
                    }
                }
            }

            float bestScore = -1e6f;
            Vector2 bestShore = new Vector2(Mathf.Cos(oceanMidDeg * Mathf.Deg2Rad), Mathf.Sin(oceanMidDeg * Mathf.Deg2Rad)) * coastDist;
            Vector2 bestOutDir = bestShore.normalized;

            float[] degOffsets = { 0f, -10f, 10f, -20f, 20f };
            for (int a = 0; a < degOffsets.Length; a++)
            {
                float rad = (oceanMidDeg + degOffsets[a]) * Mathf.Deg2Rad;
                Vector2 dir = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
                float prevH = 10f;
                for (float r = Mathf.Max(90f, coastDist - 75f); r <= coastDist + 95f; r += 4f)
                {
                    Vector2 p = dir * r;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, p.x, p.y);
                    if (prevH > TerrainV6Const.DefaultWaterLevelY && s.Height <= TerrainV6Const.DefaultWaterLevelY)
                    {
                        ContinuousTerrainSample dryS = TerrainV6ContinuousField.Sample(plan, p.x - dir.x * 10f, p.y - dir.y * 10f);
                        float score = 15f - dryS.SlopeGrade * 18f - Mathf.Abs(degOffsets[a]) * 0.15f;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestShore = p + dir * 6f;
                            bestOutDir = dir;
                        }
                        break;
                    }
                    prevH = s.Height;
                }
            }

            Vector2 sideDir = new Vector2(-bestOutDir.y, bestOutDir.x);
            lookAt = new Vector3(bestShore.x, TerrainV6Const.DefaultWaterLevelY, bestShore.y);
            Vector2 camXZ = -bestOutDir * 32f + sideDir * 24f;
            camOffset = new Vector3(camXZ.x, 22f, camXZ.y);
        }

        private static int CaptureViewSafe(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, string pngPath,
            TerrainV6WorldPresenter presenter, out float avgLuma)
        {
            return CaptureViewSafe(cam, rt, tex, lookAt, camPos, pngPath, presenter, out avgLuma, out _);
        }

        private static int CaptureViewSafe(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, string pngPath,
            TerrainV6WorldPresenter presenter, out float avgLuma, out float blueEmissive)
        {
            Vector3 safeCamPos = ClampCameraPos(presenter, camPos);
            RenderCameraToTex(cam, rt, tex, lookAt, safeCamPos, presenter);
            File.WriteAllBytes(pngPath, tex.EncodeToPNG());
            Color32[] px = tex.GetPixels32();
            int magenta = 0;
            double lumaSum = 0;
            for (int i = 0; i < px.Length; i++)
            {
                byte r = px[i].r, g = px[i].g, b = px[i].b;
                if (r > 220 && b > 220 && g < 35) magenta++;
                lumaSum += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            }
            avgLuma = (float)(lumaSum / px.Length);
            blueEmissive = MeasureBrightBlueCenter(tex);
            return magenta;
        }

        private static void RenderCameraToTex(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, TerrainV6WorldPresenter presenter)
        {
            cam.transform.position = camPos;
            cam.transform.LookAt(lookAt);
            cam.targetTexture = rt;
            Action<ScriptableRenderContext, Camera> onBeginCam = (sCtx, c) =>
            {
                if (c == cam)
                {
                    presenter.Renderer.SubmitAllIndirectBuckets(cam);
                }
            };
            RenderPipelineManager.beginCameraRendering += onBeginCam;
            try
            {
                presenter.Renderer.SubmitAllIndirectBuckets(cam);
                cam.Render();
            }
            finally
            {
                RenderPipelineManager.beginCameraRendering -= onBeginCam;
            }
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            tex.Apply(false, false);
            RenderTexture.active = prev;
            cam.targetTexture = null;
        }

        private static float MeasureBrightBlueCenter(Texture2D tex)
        {
            int cx = Width / 2, cy = Height / 2;
            float maxL = 0f;
            for (int y = cy - 160; y <= cy + 160; y += 2)
            {
                for (int x = cx - 160; x <= cx + 160; x += 2)
                {
                    Color p = tex.GetPixel(x, y);
                    if (p.b > p.r + 0.15f && p.b > 0.35f)
                    {
                        float l = 0.2126f * p.r + 0.7152f * p.g + 0.0722f * p.b;
                        if (l > maxL) maxL = l;
                    }
                }
            }
            return maxL;
        }

        private static List<Material> CreateBaseEmissiveAnchors(Transform parent, TerrainV6WorldPresenter presenter)
        {
            var mats = new List<Material>();
            Shader lit = Shader.Find("Universal Render Pipeline/Lit");
            var hullMat = new Material(lit) { color = new Color(0.84f, 0.86f, 0.88f, 1f) };
            hullMat.SetFloat("_Smoothness", 0.32f);
            mats.Add(hullMat);

            var blueEm = new Material(lit) { color = new Color(0.15f, 0.78f, 1.0f, 1f) };
            blueEm.EnableKeyword("_EMISSION");
            blueEm.SetColor("_EmissionColor", new Color(0.18f, 1.45f, 2.2f, 1f));
            mats.Add(blueEm);

            var orangeEm = new Material(lit) { color = new Color(1.0f, 0.45f, 0.10f, 1f) };
            orangeEm.EnableKeyword("_EMISSION");
            orangeEm.SetColor("_EmissionColor", new Color(2.2f, 0.85f, 0.18f, 1f));
            mats.Add(orangeEm);

            float g0 = SampleRenderGroundY(presenter, 0f, 0f);
            float gSmelter = SampleRenderGroundY(presenter, -7.5f, 2.0f);

            var core = GameObject.CreatePrimitive(PrimitiveType.Cube);
            core.transform.SetParent(parent, false);
            core.transform.position = new Vector3(0f, g0 + 2.6f, 0f);
            core.transform.localScale = new Vector3(3.8f, 5.2f, 3.8f);
            core.GetComponent<Renderer>().sharedMaterial = hullMat;
            UnityEngine.Object.DestroyImmediate(core.GetComponent<Collider>());

            var coreGlow = GameObject.CreatePrimitive(PrimitiveType.Cube);
            coreGlow.transform.SetParent(parent, false);
            coreGlow.transform.position = new Vector3(0f, g0 + 4.1f, 0f);
            coreGlow.transform.localScale = new Vector3(4.0f, 1.2f, 1.4f);
            coreGlow.GetComponent<Renderer>().sharedMaterial = blueEm;
            UnityEngine.Object.DestroyImmediate(coreGlow.GetComponent<Collider>());

            var smelter = GameObject.CreatePrimitive(PrimitiveType.Cube);
            smelter.transform.SetParent(parent, false);
            smelter.transform.position = new Vector3(-7.5f, gSmelter + 1.5f, 2.0f);
            smelter.transform.localScale = new Vector3(4.2f, 3.0f, 3.4f);
            smelter.GetComponent<Renderer>().sharedMaterial = hullMat;
            UnityEngine.Object.DestroyImmediate(smelter.GetComponent<Collider>());

            var furnace = GameObject.CreatePrimitive(PrimitiveType.Cube);
            furnace.transform.SetParent(parent, false);
            furnace.transform.position = new Vector3(-7.5f, gSmelter + 0.8f, 0.25f);
            furnace.transform.localScale = new Vector3(2.4f, 1.0f, 0.35f);
            furnace.GetComponent<Renderer>().sharedMaterial = orangeEm;
            UnityEngine.Object.DestroyImmediate(furnace.GetComponent<Collider>());

            return mats;
        }
    }
}
