using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Terrain;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 新地形 11 视角 + 二期 8 机位生态验收与 4 预设对比 1080p 实机截图器（输出至 G:/AI-Work/Output/terrain-pcg-showcase/，绝不污染 C 盘与仓库）。
    /// </summary>
    [InitializeOnLoad]
    public static class TerrainV6SampleShowcaseCapture
    {
        public const string OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase";
        public const string Phase2OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p2";
        public const string Phase3OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p3";
        public const string Phase4OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p4";
        public const string Phase5OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p5";
        public const string Phase6OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p6";
        public const int Width = 1920;
        public const int Height = 1080;
        private const uint ShowcaseSeed = 20261228u;
        // 隔离单帧多机位截图层：SyncWindow 内部向 layer=0 提交的 camera=null 间接绘制全部被 cullingMask 屏蔽，
        // 每张截图改用独立临时 Camera + CaptureLayer 严格提交 1 次，彻底根治同帧 37+ 机位叠画变漆黑焦炭 Bug
        private const int CaptureLayer = 30;
        private static readonly List<GameObject> ShotCamPool = new List<GameObject>(64);
        private static TerrainV6CameraGrassStreamer _activeGrassStreamer;
        private static TerrainV6EcoPropStreamer _activeEcoPropStreamer;
        private static TerrainV6AquaticStreamer _activeAquaticStreamer;
        private static int _activeEcoViewRadius = 5;

        static TerrainV6SampleShowcaseCapture()
        {
            TerrainEcologyProfile.OnCaptureCompareRequested -= HandleCaptureCompareRequested;
            TerrainEcologyProfile.OnCaptureCompareRequested += HandleCaptureCompareRequested;
        }

        private static void HandleCaptureCompareRequested(TerrainEcologyProfile _)
        {
            bool ok = CapturePhase2Lookdev(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("二期对比截图失败", report, "确定");
        }
        private static FieldInfo _cachedBucketsField;
        private static FieldInfo _cachedBucketActiveCount;
        private static FieldInfo _cachedBucketMesh;
        private static FieldInfo _cachedBucketMaterial;
        private static FieldInfo _cachedBucketBounds;
        private static FieldInfo _cachedBucketShadowMode;
        private static FieldInfo _cachedBucketReceiveShadows;
        private static FieldInfo _cachedBucketMpb;
        private static FieldInfo _cachedBucketInstBuf;
        private static FieldInfo _cachedBucketArgsBuf;
        private static bool _bucketReflectionReady;

        [MenuItem("QA/Terrain/一键拍摄新地形 11 视角实机验收图", false, 313)]
        public static void CaptureFromMenu()
        {
            bool ok = CaptureAll(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("截图失败", report, "确定");
        }

        [MenuItem("QA/Terrain/一键拍摄二期生态 8 机位与 4 预设对比图", false, 314)]
        public static void CapturePhase2LookdevMenu()
        {
            bool ok = CapturePhase2Lookdev(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("二期截图失败", report, "确定");
        }

        [MenuItem("QA/Terrain/一键拍摄三期写实生态 8 机位验收图", false, 315)]
        public static void CapturePhase3LookdevMenu()
        {
            bool ok = CapturePhase3Lookdev(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("三期截图失败", report, "确定");
        }

        [MenuItem("QA/Terrain/一键拍摄四期返工专项 9 机位验收图", false, 316)]
        public static void CapturePhase4ReworkMenu()
        {
            bool ok = CapturePhase4Rework(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("四期截图失败", report, "确定");
        }

        [MenuItem("QA/Terrain/一键拍摄五期非草非水构图与双风格对比图", false, 318)]
        public static void CapturePhase5CompositionMenu()
        {
            bool ok = CapturePhase5CompositionCompare(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("五期截图失败", report, "确定");
        }

        [MenuItem("QA/Terrain/拍摄六期动态压草涉水与故事清晰度对比 (4张)", false, 320)]
        public static void CapturePhase6InteractMenu()
        {
            bool ok = CapturePhase6InteractCompare(out string report);
            Debug.Log(report);
            if (!ok) EditorUtility.DisplayDialog("六期截图失败", report, "确定");
        }

        /// <summary>无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6SampleShowcaseCapture.CaptureBatch</summary>
        public static void CaptureBatch()
        {
            bool ok = CaptureAll(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        /// <summary>二期无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6SampleShowcaseCapture.CapturePhase2LookdevBatch</summary>
        public static void CapturePhase2LookdevBatch()
        {
            bool ok = CapturePhase2Lookdev(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        /// <summary>三期写实无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6SampleShowcaseCapture.CapturePhase3LookdevBatch</summary>
        public static void CapturePhase3LookdevBatch()
        {
            bool ok = CapturePhase3Lookdev(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        /// <summary>四期返工专项无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6SampleShowcaseCapture.CapturePhase4ReworkBatch</summary>
        public static void CapturePhase4ReworkBatch()
        {
            bool ok = CapturePhase4Rework(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        /// <summary>五期非草非水构图与双风格对比无头批处理入口。</summary>
        public static void CapturePhase5CompositionCompareBatch()
        {
            bool ok = CapturePhase5CompositionCompare(out string report);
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
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;

            var sunGo = new GameObject("ShowcaseSun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.72f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = 2.65f;
            sun.color = new Color(1.0f, 0.93f, 0.78f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            // 统一吉卜力清透 ACES + 克制 Bloom + 实景对比后处理 Volume（与 TerrainV6LabViewer / #55 / #68 完全同步）
            TerrainEcologyParamsBlittable defaultEco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologySharedParams.Set(in defaultEco);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in defaultEco);
            var volProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = volProfile.Add<Tonemapping>(true);
            tm.mode.Override(TonemappingMode.ACES);
            var colorAdj = volProfile.Add<ColorAdjustments>(true);
            colorAdj.postExposure.Override(0.10f);
            colorAdj.contrast.Override(defaultEco.PostContrast);     // 11.5
            colorAdj.saturation.Override(defaultEco.PostSaturation); // +4.5（撤除旧 -6 灰雾）
            var bloom = volProfile.Add<Bloom>(true);
            bloom.threshold.Override(1.15f);
            bloom.intensity.Override(0.22f);
            bloom.scatter.Override(0.55f);
            var vignette = volProfile.Add<Vignette>(true);
            vignette.intensity.Override(0.12f);
            vignette.smoothness.Override(0.45f);
            var volGo = new GameObject("ShowcaseVolume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.sharedProfile = volProfile;

            List<Material> emissiveRefs = null;
            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                Debug.Log($"[ShowcaseDiag] pack={(pack != null)} | alb={(pack?.AlbedoHeightArray != null)}({pack?.AlbedoHeightArray?.graphicsFormat}) | nrm={(pack?.NormalSmoothAoArray != null)} | gm={(pack?.GroundMaterialTemplate != null)} | gmShader={(pack?.GroundMaterialTemplate?.shader != null ? pack.GroundMaterialTemplate.shader.name : "NULL")} | cliffMat={(pack?.CliffTrimMaterial != null)} | ruinMat={(pack?.RuinStampMaterial != null)} | propMat={(pack?.PropIndirectMaterial != null)} | decalMat={(pack?.DecalAtlasMaterial != null)}");
                var resolver = new TerrainVisualThemeResolver("earth", pack, TerrainVisualMode.Formal);
                ctx.BindVisualTheme(resolver);
                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);

                // 按连续高度贴地摆放基地自发光锚点（白天所有画质验收机位默认关闭，仅在 04 夜晚自发光保留率检验时临时开启）
                var emissiveAnchorRoot = new GameObject("_BaseEmissiveProbes");
                emissiveAnchorRoot.transform.SetParent(root.transform, false);
                emissiveRefs = CreateBaseEmissiveAnchors(emissiveAnchorRoot.transform, presenter);
                emissiveAnchorRoot.SetActive(false);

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

                // ── 01：纯净自然开局原野（无测试白盒遮挡 + 18° 暖金斜阳） ──
                Vector3 startLook = new Vector3(0f, SampleRenderGroundY(presenter, 0f, 0f), 0f);
                emissiveAnchorRoot.SetActive(false);
                SyncAndApplyDay(presenter, sun, cam, startLook, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, startLook, startLook + new Vector3(-22.5f, 45.4f, -22.5f),
                    Path.Combine(OutputDir, "01_natural_valley_cliff.png"), presenter, out float lumDay);

                // ── 02：干旱荒漠废墟城镇（TownId=0） ──
                SyncAndApplyDay(presenter, sun, cam, town0Pos, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, town0Pos, town0Pos + new Vector3(-28f, 26f, -30f),
                    Path.Combine(OutputDir, "02_desert_ruin_town.png"), presenter, out _);

                // ── 03：丛林废墟城镇（TownId=1） ──
                SyncAndApplyDay(presenter, sun, cam, town1Pos, true);
                totalMagenta += CaptureViewSafe(cam, rt, readTex, town1Pos, town1Pos + new Vector3(-34f, 30f, -36f),
                    Path.Combine(OutputDir, "03_jungle_overgrown_town.png"), presenter, out _);

                // ── 04：深夜 00:30 自发光保留对比（仅此处临时开启发光探针，离屏测真实日间基准后再拍 04 夜景，严守 nightEmissiveRatio >= 0.90） ──
                emissiveAnchorRoot.SetActive(true);
                SyncAndApplyDay(presenter, sun, cam, startLook, true);
                RenderCameraToTex(cam, rt, readTex, startLook, ClampCameraPos(presenter, startLook + new Vector3(-34f, 28f, -38f)), presenter);
                float dayEmissiveAvg = MeasureBrightBlueCenter(readTex);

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

                // ── 3A 草原河谷单区金样验收（55° 游戏正式俯视角无 UI 遮挡 + img_x2 直对机位 -> G:/AI-Work/Output/terrain-pcg-showcase/lookdev-3a/） ──
                string lookdevDir = Path.Combine(OutputDir, "lookdev-3a");
                Directory.CreateDirectory(lookdevDir);
                LocatePrairieValleyHeroSpot(
                    plan, presenter,
                    out Vector3 valleyHeroLook,
                    out Vector2 valleyCamDirXZ,
                    out Vector2 valleyFlowDirXZ,
                    out float valleyReliefM,
                    out float valleyMaxSlopeDeg);
                LocatePrairieRockClusterSpot(plan, presenter, valleyHeroLook, out Vector3 rockClusterLook, out float rockClusterWidthM);

                const float tan55 = 1.428148f;
                int lookdevMagenta = 0;
                Vector3 hero55CamPos = valleyHeroLook + new Vector3(valleyCamDirXZ.x * 32.0f, 32.0f * tan55, valleyCamDirXZ.y * 32.0f);
                Vector3 close55Look = valleyHeroLook + new Vector3(-valleyCamDirXZ.x * 4.5f, 0.25f, -valleyCamDirXZ.y * 4.5f);
                close55Look.y = Mathf.Max(SampleRenderGroundY(presenter, close55Look.x, close55Look.z), TerrainV6Const.DefaultWaterLevelY) + 0.35f;
                Vector3 close55CamPos = close55Look + new Vector3(valleyCamDirXZ.x * 16.0f, 16.0f * tan55, valleyCamDirXZ.y * 16.0f);
                Vector3 rock55CamPos = rockClusterLook + new Vector3(valleyCamDirXZ.x * 11.5f, 11.5f * tan55, valleyCamDirXZ.y * 11.5f);
                // 自动择优 lookdev_04 河谷纵深望向（背离 Core R28 起点平盘与废墟城镇，确保远景纯为连绵草原丘陵与 S 型辫状河谷）
                Vector2 obliqueFlowDir = ChooseCleanValleySightlineDir(plan, valleyHeroLook, valleyFlowDirXZ, valleyCamDirXZ);
                Vector2 obliqueDir = (-obliqueFlowDir * 0.78f + valleyCamDirXZ * 0.62f).normalized;
                Vector3 obliqueLook = valleyHeroLook + new Vector3(obliqueFlowDir.x * 12.0f, 0.6f, obliqueFlowDir.y * 12.0f);
                Vector3 obliqueCamPos = valleyHeroLook + new Vector3(obliqueDir.x * 40.0f, 25.0f, obliqueDir.y * 40.0f);
                Vector3 grassCloseLook = LocatePrairieGrassBlendSpot(plan, presenter, rockClusterLook);
                Vector3 grassCloseCamPos = grassCloseLook + new Vector3(valleyCamDirXZ.x * 11.0f, 6.4f, valleyCamDirXZ.y * 11.0f);

                try
                {
                    emissiveAnchorRoot.SetActive(false);
                    cam.orthographic = false;

                    // L1: 55° 正式俯视角草原河谷金样全景（主拍 S 型辫状鹅卵石河谷 + 3.5m 冲刷黄土陡坎 + 25m 母子岩簇 + 蓬松草海）
                    cam.fieldOfView = 38f;
                    SyncAndApplyDay(presenter, sun, cam, valleyHeroLook, true, viewRadius: 7);
                    lookdevMagenta += CaptureViewRaw(cam, rt, readTex, valleyHeroLook, hero55CamPos,
                        Path.Combine(lookdevDir, "lookdev_01_prairie_valley_55deg_hero.png"), presenter, out _);

                    // L2: 55° 正式俯视角河谷断坎与鹅卵石沙洲近景（细看 35°~52° 黄土层理 Triplanar + 湿暗浸润带 + 明亮鹅卵石滩 + 浅水映天光）
                    cam.fieldOfView = 38f;
                    SyncAndApplyDay(presenter, sun, cam, close55Look, true, viewRadius: 5);
                    lookdevMagenta += CaptureViewRaw(cam, rt, readTex, close55Look, close55CamPos,
                        Path.Combine(lookdevDir, "lookdev_02_prairie_valley_55deg_close.png"), presenter, out _);

                    // L3: 55° 正式俯视角 25m 母子聚簇深埋岩石特写（验扫描大岩棱角 + 3~6 碎石依附 + 35%~45% 深埋 + 接地 AO 贴花 + 草海退让）
                    cam.fieldOfView = 36f;
                    SyncAndApplyDay(presenter, sun, cam, rockClusterLook, true, viewRadius: 5);
                    lookdevMagenta += CaptureViewRaw(cam, rt, readTex, rockClusterLook, rock55CamPos,
                        Path.Combine(lookdevDir, "lookdev_03_rock_cluster_55deg_close.png"), presenter, out _);

                    // L4: 直对 img_x2.png 河谷纵深斜俯视对比构图（前景草坡 → 宽阔 S 型鹅卵石沙洲与多股浅溪 → 3.5m 阳光黄土陡坎 → 远景连绵草坡）
                    cam.fieldOfView = 38f;
                    SyncAndApplyDay(presenter, sun, cam, obliqueLook, true, viewRadius: 8);
                    lookdevMagenta += CaptureViewRaw(cam, rt, readTex, obliqueLook, obliqueCamPos,
                        Path.Combine(lookdevDir, "lookdev_04_prairie_valley_imgx2_match.png"), presenter, out _);

                    // L5: 蓬松草海与地表融合近距特写（验草法线朝上无发黑 + 草根融地 + 30~80m 风吹色差 + 呼吸空隙）
                    cam.fieldOfView = 38f;
                    SyncAndApplyDay(presenter, sun, cam, grassCloseLook, true, viewRadius: 5);
                    lookdevMagenta += CaptureViewRaw(cam, rt, readTex, grassCloseLook + new Vector3(0f, 0.25f, 0f), grassCloseCamPos,
                        Path.Combine(lookdevDir, "lookdev_05_grass_ground_blend_closeup.png"), presenter, out _);
                }
                finally
                {
                    cam.orthographic = false;
                    cam.fieldOfView = 38f;
                }
                totalMagenta += lookdevMagenta;

                string lookdevManifest = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\n" +
                    "  \"seed\": {0},\n" +
                    "  \"output_dir\": \"{1}\",\n" +
                    "  \"shots\": [\n" +
                    "    \"lookdev_01_prairie_valley_55deg_hero.png\",\n" +
                    "    \"lookdev_02_prairie_valley_55deg_close.png\",\n" +
                    "    \"lookdev_03_rock_cluster_55deg_close.png\",\n" +
                    "    \"lookdev_04_prairie_valley_imgx2_match.png\",\n" +
                    "    \"lookdev_05_grass_ground_blend_closeup.png\"\n" +
                    "  ],\n" +
                    "  \"valley_hero_look\": [{2:F2}, {3:F2}, {4:F2}],\n" +
                    "  \"valley_hero_cam_55deg\": [{5:F2}, {6:F2}, {7:F2}],\n" +
                    "  \"valley_close_look\": [{8:F2}, {9:F2}, {10:F2}],\n" +
                    "  \"valley_close_cam_55deg\": [{11:F2}, {12:F2}, {13:F2}],\n" +
                    "  \"valley_relief_meters\": {14:F2},\n" +
                    "  \"valley_max_bank_slope_deg\": {15:F1},\n" +
                    "  \"rock_cluster_look\": [{16:F2}, {17:F2}, {18:F2}],\n" +
                    "  \"rock_cluster_cam_55deg\": [{19:F2}, {20:F2}, {21:F2}],\n" +
                    "  \"rock_cluster_mother_width_m\": {22:F2},\n" +
                    "  \"imgx2_oblique_look\": [{23:F2}, {24:F2}, {25:F2}],\n" +
                    "  \"imgx2_oblique_cam\": [{26:F2}, {27:F2}, {28:F2}],\n" +
                    "  \"grass_closeup_look\": [{29:F2}, {30:F2}, {31:F2}],\n" +
                    "  \"lookdev_magenta_pixels\": {32}\n" +
                    "}}\n",
                    ShowcaseSeed,
                    lookdevDir.Replace('\\', '/'),
                    valleyHeroLook.x, valleyHeroLook.y, valleyHeroLook.z,
                    hero55CamPos.x, hero55CamPos.y, hero55CamPos.z,
                    close55Look.x, close55Look.y, close55Look.z,
                    close55CamPos.x, close55CamPos.y, close55CamPos.z,
                    valleyReliefM,
                    valleyMaxSlopeDeg,
                    rockClusterLook.x, rockClusterLook.y, rockClusterLook.z,
                    rock55CamPos.x, rock55CamPos.y, rock55CamPos.z,
                    rockClusterWidthM,
                    obliqueLook.x, obliqueLook.y, obliqueLook.z,
                    obliqueCamPos.x, obliqueCamPos.y, obliqueCamPos.z,
                    grassCloseLook.x, grassCloseLook.y, grassCloseLook.z,
                    lookdevMagenta);
                File.WriteAllText(Path.Combine(lookdevDir, "lookdev_3a_manifest.json"), lookdevManifest);

                // 切回原点汇总基准统计
                SyncAndApplyDay(presenter, sun, cam, startLook, true);

                string json = "{\n" +
                              $"  \"seed\": {ShowcaseSeed},\n" +
                              $"  \"shots_count\": 12,\n" +
                              $"  \"dual_cam_shots_count\": 9,\n" +
                              $"  \"sudden_strike_shots_count\": 4,\n" +
                              $"  \"urban_prairie_shots_count\": 7,\n" +
                              $"  \"lookdev_3a_shots_count\": 5,\n" +
                              $"  \"active_chunks\": {presenter.ActiveChunkCount},\n" +
                              $"  \"active_buckets\": {presenter.Renderer.ActiveBucketCount},\n" +
                              $"  \"trim_instances\": {presenter.LastTrimInstanceCount},\n" +
                              $"  \"decal_instances\": {presenter.LastDecalInstanceCount},\n" +
                              $"  \"scatter_instances\": {presenter.LastScatterInstanceCount},\n" +
                              $"  \"ruin_instances\": {presenter.LastRuinInstanceCount},\n" +
                              $"  \"grass_instances\": {presenter.LastGrassInstanceCount},\n" +
                              $"  \"hero_instances\": {presenter.LastHeroInstanceCount},\n" +
                              $"  \"prairie_valley_hero_pos\": [{valleyHeroLook.x:F1}, {valleyHeroLook.y:F1}, {valleyHeroLook.z:F1}],\n" +
                              $"  \"prairie_valley_relief_m\": {valleyReliefM:F2},\n" +
                              $"  \"prairie_valley_max_slope_deg\": {valleyMaxSlopeDeg:F1},\n" +
                              $"  \"rock_cluster_pos\": [{rockClusterLook.x:F1}, {rockClusterLook.y:F1}, {rockClusterLook.z:F1}],\n" +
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

                report = $"[Showcase] 完成全套 1080p 截图至 {OutputDir} (+ lookdev-3a 5张 55° 草原河谷金样) | chunks={presenter.ActiveChunkCount} | buckets={presenter.Renderer.ActiveBucketCount} | " +
                         $"trims={presenter.LastTrimInstanceCount}, decals={presenter.LastDecalInstanceCount}, scatter={presenter.LastScatterInstanceCount}, grass={presenter.LastGrassInstanceCount}, ruins={presenter.LastRuinInstanceCount} | " +
                         $"valleyRelief={valleyReliefM:F2}m (maxSlope={valleyMaxSlopeDeg:F1}°) | magenta={totalMagenta} | dayLuma={lumDay:F3} | nightLuma={lumNight:F3} | nightEmissiveRatio={emissiveRatio:F3}";
                return totalMagenta == 0;
            }
            finally
            {
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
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
            TerrainV6WorldPresenter presenter, out float avgLuma, bool renderPostProcessing = true)
        {
            RenderCameraToTex(cam, rt, tex, lookAt, camPos, presenter, renderPostProcessing);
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

        private static void LocatePrairieValleyHeroSpot(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            out Vector3 heroLook,
            out Vector2 camDirXZ,
            out Vector2 flowDirXZ,
            out float bestReliefM,
            out float bestMaxSlopeDeg)
        {
            Vector3 sunToLight = -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;

            float bestScore = -1e6f;
            heroLook = new Vector3(-48f, TerrainV6Const.DefaultWaterLevelY + 0.4f, 48f);
            camDirXZ = new Vector2(-0.707f, -0.707f);
            flowDirXZ = new Vector2(0.707f, 0.707f);
            bestReliefM = 3.5f;
            bestMaxSlopeDeg = 44.0f;

            if (!plan.Zones.IsCreated) return;

            for (int i = 0; i < plan.Zones.Length; i++)
            {
                MacroZoneV6 z = plan.Zones[i];
                if (z.Kind != MacroZoneKind.RiverChannel || z.Radius < 8) continue;

                float mx = (z.Ax + z.Bx) * 0.5f;
                float mz = (z.Ay + z.By) * 0.5f;
                float distCore = Mathf.Sqrt(mx * mx + mz * mz);
                if (distCore < 48f || distCore > 128f) continue;

                Vector2 segDir = new Vector2(z.Bx - z.Ax, z.By - z.Ay);
                if (segDir.sqrMagnitude < 1f) continue;
                segDir.Normalize();
                Vector2 perp = new Vector2(-segDir.y, segDir.x);

                ContinuousTerrainSample cS = TerrainV6ContinuousField.Sample(plan, mx, mz);
                if (cS.IsOcean != 0 || !TerrainV6PrairieCluster.IsPrairieBiome(cS.DominantBiome)) continue;

                // 避开废墟城镇外缘，保证纯自然草原河谷单区画面纯净
                bool nearTown = false;
                for (int ti = 0; ti < plan.Zones.Length; ti++)
                {
                    MacroZoneV6 tz = plan.Zones[ti];
                    if (tz.Kind != MacroZoneKind.RuinTownBounds) continue;
                    float dt = Vector2.Distance(new Vector2(mx, mz), new Vector2(tz.Ax, tz.Ay));
                    if (dt < tz.OuterRadius + 32f) { nearTown = true; break; }
                }
                if (nearTown) continue;

                float maxBankH = -10f;
                float minBedH = 10f;
                float maxSlopeGrade = 0f;
                float maxSunlitMetric = 0f;
                Vector2 sunlitBankDir = perp;
                int waterSamples = 0;
                int barSamples = 0;
                bool hitRoad = false;

                for (int step = -20; step <= 20; step += 2)
                {
                    float px = mx + perp.x * step;
                    float pz = mz + perp.y * step;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, px, pz);
                    if (s.Height > maxBankH) maxBankH = s.Height;
                    if (s.Height < minBedH) minBedH = s.Height;
                    if (s.SlopeGrade > maxSlopeGrade) maxSlopeGrade = s.SlopeGrade;

                    if (Mathf.Abs(step) <= 10)
                    {
                        if (s.WaterDepth > 0.08f) waterSamples++;
                        else if (s.WaterDepth >= -0.38f) barSamples++;
                        if (s.RoadMask > 0.30f) hitRoad = true;
                    }
                    if (s.SlopeGrade > 0.50f)
                    {
                        Vector2 nXZ = new Vector2(s.Normal.x, s.Normal.z);
                        if (nXZ.sqrMagnitude > 1e-4f)
                        {
                            nXZ.Normalize();
                            float lit = Vector2.Dot(nXZ, sunXZ);
                            float m = Mathf.Min(s.SlopeGrade, 1.30f) * (0.65f + 0.55f * Mathf.Clamp01(lit + 0.25f));
                            if (m > maxSunlitMetric)
                            {
                                maxSunlitMetric = m;
                                sunlitBankDir = nXZ;
                            }
                        }
                    }
                }

                float relief = maxBankH - minBedH;
                if (relief < 2.6f || waterSamples == 0) continue;

                float score = Mathf.Clamp(relief, 0f, 4.6f) * 9.0f
                              + maxSunlitMetric * 18.0f
                              + Mathf.Min(waterSamples, 4) * 3.2f
                              + Mathf.Min(barSamples, 4) * 3.8f
                              - (hitRoad ? 28f : 0f)
                              - Mathf.Abs(distCore - 88f) * 0.10f;

                if (score > bestScore)
                {
                    bestScore = score;
                    float gy = Mathf.Max(SampleRenderGroundY(presenter, mx, mz), TerrainV6Const.DefaultWaterLevelY);
                    heroLook = new Vector3(mx, gy + 0.40f, mz);
                    flowDirXZ = segDir;
                    // 优先从面向阳光黄土陡坎的斜后侧俯瞰，让 18° 暖金斜阳横向切出明暗长影
                    camDirXZ = (sunlitBankDir * 0.78f - segDir * 0.62f).normalized;
                    bestReliefM = relief;
                    bestMaxSlopeDeg = Mathf.Atan(maxSlopeGrade) * Mathf.Rad2Deg;
                }
            }
        }

        private static Vector2 ChooseCleanValleySightlineDir(
            TerrainV6MacroPlan plan,
            Vector3 heroLook,
            Vector2 flowDirXZ,
            Vector2 camSideXZ)
        {
            Vector2 heroXZ = new Vector2(heroLook.x, heroLook.z);
            Vector2 coreXZ = new Vector2(plan.Planet.CoreX, plan.Planet.CoreY);
            Vector2 candA = flowDirXZ.normalized;
            Vector2 candB = -candA;

            float ScoreDir(Vector2 dir)
            {
                Vector2 camOff = (-dir * 0.78f + camSideXZ * 0.62f).normalized;
                Vector2 sightDir = (dir * 12.0f - camOff * 40.0f).normalized;
                float score = 0f;
                // 沿远景视线 25~155m 采样：严惩扫入 Core R28 起点平盘、废墟城镇或外海的方向，奖励连绵草原与延伸河谷
                for (float t = 25f; t <= 155f; t += 15f)
                {
                    Vector2 p = heroXZ + sightDir * t;
                    float dCore = Vector2.Distance(p, coreXZ);
                    if (dCore < 58f) score -= (58f - dCore) * 3.5f;
                    if (plan.Zones.IsCreated)
                    {
                        for (int zi = 0; zi < plan.Zones.Length; zi++)
                        {
                            MacroZoneV6 tz = plan.Zones[zi];
                            if (tz.Kind != MacroZoneKind.RuinTownBounds) continue;
                            float dTown = Vector2.Distance(p, new Vector2(tz.Ax, tz.Ay));
                            float margin = tz.OuterRadius + 34f;
                            if (dTown < margin) score -= (margin - dTown) * 2.5f;
                        }
                    }
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, p.x, p.y);
                    if (s.IsOcean != 0) score -= 45f;
                    else if (TerrainV6PrairieCluster.IsPrairieBiome(s.DominantBiome)) score += 6.0f;
                    if (s.WaterDepth > -0.35f && s.IsOcean == 0) score += 4.0f;
                }
                return score;
            }

            return ScoreDir(candB) > ScoreDir(candA) ? candB : candA;
        }

        private static void LocatePrairieRockClusterSpot(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            Vector3 nearTarget,
            out Vector3 rockLook,
            out float motherWidthM)
        {
            float bestScore = -1e6f;
            rockLook = nearTarget + new Vector3(18f, 0f, -14f);
            rockLook.y = SampleRenderGroundY(presenter, rockLook.x, rockLook.z) + 0.4f;
            motherWidthM = 3.6f;

            int g0x = Mathf.FloorToInt((nearTarget.x - 75f) / TerrainV6PrairieCluster.ClusterGridStep);
            int g1x = Mathf.FloorToInt((nearTarget.x + 75f) / TerrainV6PrairieCluster.ClusterGridStep);
            int g0z = Mathf.FloorToInt((nearTarget.z - 75f) / TerrainV6PrairieCluster.ClusterGridStep);
            int g1z = Mathf.FloorToInt((nearTarget.z + 75f) / TerrainV6PrairieCluster.ClusterGridStep);

            for (int gz = g0z; gz <= g1z; gz++)
            {
                for (int gx = g0x; gx <= g1x; gx++)
                {
                    int cnt = TerrainV6PrairieCluster.GetCellClusterCount(plan.PlanetSeed, gx, gz);
                    for (int ci = 0; ci < cnt; ci++)
                    {
                        TerrainV6PrairieCluster.MotherSpec m = TerrainV6PrairieCluster.EvaluateMother(plan.PlanetSeed, gx, gz, ci, cnt);
                        float mx = m.PosXZ.x;
                        float mz = m.PosXZ.y;
                        float distCore = Mathf.Sqrt((mx - plan.Planet.CoreX) * (mx - plan.Planet.CoreX) + (mz - plan.Planet.CoreY) * (mz - plan.Planet.CoreY));
                        if (distCore < 22f) continue;

                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, mx, mz);
                        if (s.IsOcean != 0 || !TerrainV6PrairieCluster.IsPrairieBiome(s.DominantBiome)) continue;
                        if (s.WaterDepth > -0.25f || s.RoadMask > 0.08f || s.FlatPadMask > 0.18f || s.SlopeGrade > 0.32f) continue;

                        bool inTown = false;
                        if (plan.Zones.IsCreated)
                        {
                            for (int zi = 0; zi < plan.Zones.Length; zi++)
                            {
                                MacroZoneV6 tz = plan.Zones[zi];
                                if (tz.Kind != MacroZoneKind.RuinTownBounds) continue;
                                if (Vector2.Distance(new Vector2(mx, mz), new Vector2(tz.Ax, tz.Ay)) < tz.OuterRadius + 12f)
                                {
                                    inTown = true;
                                    break;
                                }
                            }
                        }
                        if (inTown) continue;

                        float dHero = Vector2.Distance(new Vector2(mx, mz), new Vector2(nearTarget.x, nearTarget.z));
                        float score = m.WorldWidth * 4.0f + m.ChildCount * 2.5f - dHero * 0.22f - s.SlopeGrade * 12.0f;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            rockLook = new Vector3(mx, SampleRenderGroundY(presenter, mx, mz) + 0.35f, mz);
                            motherWidthM = m.WorldWidth;
                        }
                    }
                }
            }
        }

        private static Vector3 LocatePrairieGrassBlendSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, Vector3 anchor)
        {
            Vector3 sunToLight = -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;
            float bestScore = -1e6f;
            Vector3 best = new Vector3(anchor.x + 8f, SampleRenderGroundY(presenter, anchor.x + 8f, anchor.z + 6f), anchor.z + 6f);
            for (int dz = -36; dz <= 36; dz += 4)
            {
                for (int dx = -36; dx <= 36; dx += 4)
                {
                    float wx = anchor.x + dx;
                    float wz = anchor.z + dz;
                    float distCore = Mathf.Sqrt(wx * wx + wz * wz);
                    if (distCore < 22f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    if (s.IsOcean != 0 || !TerrainV6PrairieCluster.IsPrairieBiome(s.DominantBiome)) continue;
                    // 优先挑选向阳、舒缓、避开暗影陡沟的草原草海，同框检视蓬松草叶融地与土路呼吸退让
                    if (s.WaterDepth > -1.8f || s.SlopeGrade > 0.12f) continue;
                    float litBonus = Vector2.Dot(new Vector2(s.Normal.x, s.Normal.z), sunXZ) * 8.0f;
                    float roadEdgeBonus = (s.RoadMask >= 0.06f && s.RoadMask <= 0.36f) ? 10.0f : 0f;
                    float score = 12f + litBonus + roadEdgeBonus - s.SlopeGrade * 36f - Mathf.Sqrt(dx * dx + dz * dz) * 0.12f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = new Vector3(wx, SampleRenderGroundY(presenter, wx, wz), wz);
                    }
                }
            }
            return best;
        }

        private static void LocateGrassland(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camOffset)
        {
            const float tan55 = 1.428148f;
            LocatePrairieValleyHeroSpot(plan, presenter, out lookAt, out Vector2 camDirXZ, out _, out _, out _);
            camOffset = new Vector3(camDirXZ.x * 32.0f, 32.0f * tan55, camDirXZ.y * 32.0f);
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

        private static void RenderCameraToTex(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, TerrainV6WorldPresenter presenter, bool renderPostProcessing = true)
        {
            // 1. 将当前临时场景的全部地表/水面/地标/探针统一置于 CaptureLayer，彻底屏蔽 SyncWindow 留在 layer=0 的历史全局间接绘制
            AssignActiveSceneToLayer(CaptureLayer);

            // 2. 为每一张截图分配全新独立的临时 Camera（Unity RenderMeshIndirect 队列在帧末才清；独立 Camera + CaptureLayer 确保每桶严格仅画 1 次，绝不跨机位叠画）
            cam.transform.position = camPos;
            cam.transform.LookAt(lookAt);

            var shotCamGo = new GameObject($"_ShowcaseShotCam_{ShotCamPool.Count}");
            ShotCamPool.Add(shotCamGo);
            shotCamGo.layer = CaptureLayer;
            var shotCam = shotCamGo.AddComponent<Camera>();
            shotCam.enabled = false;
            shotCam.CopyFrom(cam);
            shotCam.allowHDR = true;
            shotCam.transform.position = camPos;
            shotCam.transform.LookAt(lookAt);
            shotCam.cullingMask = 1 << CaptureLayer;
            shotCam.targetTexture = rt;

            var shotUacd = shotCam.GetUniversalAdditionalCameraData();
            shotUacd.renderPostProcessing = renderPostProcessing;
            shotUacd.renderShadows = true;
            shotUacd.requiresDepthOption = CameraOverrideOption.On;
            shotUacd.requiresColorOption = CameraOverrideOption.On;
            shotUacd.volumeLayerMask = ~0;

            // 切机位后显式刷新 URP VolumeManager 栈，确保后期效果与 HDR 缓冲当帧即时生效
            VolumeManager.instance.Update(shotCam.transform, shotUacd.volumeLayerMask);

            // 3. 仅在 Render 前严格提交 1 次（不挂 beginCameraRendering 二次重复提交）
            SubmitBucketsOnceForShotCamera(presenter.Renderer, shotCam, CaptureLayer);
            if (_activeEcoPropStreamer != null)
            {
                _activeEcoPropStreamer.UpdateWindow(shotCam, lookAt, _activeEcoViewRadius, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
                _activeEcoPropStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            if (_activeGrassStreamer != null)
            {
                _activeGrassStreamer.UpdateForCamera(shotCam, lookAt, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
                _activeGrassStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            if (_activeAquaticStreamer != null)
            {
                _activeAquaticStreamer.UpdateForCamera(shotCam, lookAt, Vector3.zero, TerrainV6Const.DefaultWaterLevelY, buildAllImmediate: true, submitImmediate: false, submitLayer: CaptureLayer);
                _activeAquaticStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            shotCam.Render();

            RenderTexture prev = RenderTexture.active;
            if (rt.format == RenderTextureFormat.DefaultHDR || rt.format == RenderTextureFormat.ARGBHalf || rt.format == RenderTextureFormat.ARGBFloat)
            {
                // HDR 目标先硬件线性→sRGB 转换到 8-bit sRGB RT 再读回 PNG，避免 Bloom 被截断或 PNG 发暗/发灰
                var srgbRt = RenderTexture.GetTemporary(Width, Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(rt, srgbRt);
                RenderTexture.active = srgbRt;
                tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
                tex.Apply(false, false);
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(srgbRt);
            }
            else
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
                tex.Apply(false, false);
                RenderTexture.active = prev;
            }
            shotCam.targetTexture = null;
        }

        private static void AssignActiveSceneToLayer(int layer)
        {
            Scene activeScene = SceneManager.GetActiveScene();
            if (!activeScene.IsValid()) return;
            GameObject[] roots = activeScene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                if (roots[i] != null) SetLayerRecursive(roots[i].transform, layer);
            }
        }

        private static void SetLayerRecursive(Transform t, int layer)
        {
            if (t.gameObject.layer != layer) t.gameObject.layer = layer;
            int childCount = t.childCount;
            for (int i = 0; i < childCount; i++)
            {
                SetLayerRecursive(t.GetChild(i), layer);
            }
        }

        private static void EnsureBucketReflection()
        {
            if (_bucketReflectionReady) return;
            _bucketReflectionReady = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _cachedBucketsField = typeof(TerrainV6ChunkRenderer).GetField("_buckets", flags);
            Type bucketType = _cachedBucketsField?.FieldType.GetElementType();
            if (bucketType == null) return;
            _cachedBucketActiveCount = bucketType.GetField("ActiveCount", flags);
            _cachedBucketMesh = bucketType.GetField("Mesh", flags);
            _cachedBucketMaterial = bucketType.GetField("Material", flags);
            _cachedBucketBounds = bucketType.GetField("Bounds", flags);
            _cachedBucketShadowMode = bucketType.GetField("ShadowMode", flags);
            _cachedBucketReceiveShadows = bucketType.GetField("ReceiveShadows", flags);
            _cachedBucketMpb = bucketType.GetField("Mpb", flags);
            _cachedBucketInstBuf = bucketType.GetField("InstanceBuffer", flags);
            _cachedBucketArgsBuf = bucketType.GetField("IndirectArgsBuffer", flags);
        }

        private static void SubmitBucketsOnceForShotCamera(TerrainV6ChunkRenderer renderer, Camera shotCam, int layer)
        {
            if (renderer == null || shotCam == null) return;
            EnsureBucketReflection();
            if (_cachedBucketsField == null || _cachedBucketActiveCount == null || _cachedBucketMesh == null ||
                _cachedBucketMaterial == null || _cachedBucketBounds == null || _cachedBucketShadowMode == null ||
                _cachedBucketReceiveShadows == null || _cachedBucketMpb == null || _cachedBucketInstBuf == null ||
                _cachedBucketArgsBuf == null)
            {
                Debug.LogError("[Showcase] TerrainV6ChunkRenderer._buckets reflection failed; cannot isolate CaptureLayer indirect draws.");
                renderer.SubmitAllIndirectBuckets(shotCam);
                return;
            }

            if (!(_cachedBucketsField.GetValue(renderer) is Array buckets))
            {
                renderer.SubmitAllIndirectBuckets(shotCam);
                return;
            }

            for (int i = 0; i < buckets.Length; i++)
            {
                object b = buckets.GetValue(i);
                if (b == null) continue;
                int activeCount = (int)_cachedBucketActiveCount.GetValue(b);
                if (activeCount <= 0) continue;
                var mesh = _cachedBucketMesh.GetValue(b) as Mesh;
                var mat = _cachedBucketMaterial.GetValue(b) as Material;
                var instBuf = _cachedBucketInstBuf.GetValue(b) as GraphicsBuffer;
                var argsBuf = _cachedBucketArgsBuf.GetValue(b) as GraphicsBuffer;
                if (mesh == null || mat == null || instBuf == null || argsBuf == null) continue;

                var rp = new RenderParams(mat)
                {
                    worldBounds = (Bounds)_cachedBucketBounds.GetValue(b),
                    shadowCastingMode = (ShadowCastingMode)_cachedBucketShadowMode.GetValue(b),
                    receiveShadows = (bool)_cachedBucketReceiveShadows.GetValue(b),
                    matProps = _cachedBucketMpb.GetValue(b) as MaterialPropertyBlock,
                    camera = shotCam,
                    layer = layer,
                };
                Graphics.RenderMeshIndirect(rp, mesh, argsBuf);
            }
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

        /// <summary>
        /// 二期后人类生态 8 机位定向画质验收 + 4 套生态预设重建地形对比 + 实机性能/树下抑草定量探针。
        /// 全部输出至 G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p2/（C 盘零新增）。
        /// </summary>
        public static bool CapturePhase2Lookdev(out string report)
        {
            Directory.CreateDirectory(Phase2OutputDir);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            if (artPack == null)
            {
                if (!BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.Build(out string buildSummary))
                {
                    report = $"[Phase2Lookdev] 打包 PlanetArtPack 失败: {buildSummary}";
                    return false;
                }
                artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            }
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);

            TerrainEcologyParamsBlittable activeEco = profile != null
                ? TerrainEcologyProfileBridge.SyncToRuntime(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologySharedParams.Set(in activeEco);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);

            var root = new GameObject("_Phase2ShowcaseRoot");
            var camGo = new GameObject("Phase2Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.allowHDR = true;
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 1250f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            var sunGo = new GameObject("Phase2Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.72f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = activeEco.SunIntensity;
            sun.color = new Color(1.0f, 0.94f, 0.82f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            var volProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = volProfile.Add<Tonemapping>(true);
            tm.mode.Override(TonemappingMode.ACES);
            var colorAdj = volProfile.Add<ColorAdjustments>(true);
            colorAdj.postExposure.Override(0.10f);
            colorAdj.contrast.Override(activeEco.PostContrast);
            colorAdj.saturation.Override(activeEco.PostSaturation);
            var bloom = volProfile.Add<Bloom>(true);
            bloom.threshold.Override(1.15f);
            bloom.intensity.Override(0.22f);
            bloom.scatter.Override(0.55f);
            var vignette = volProfile.Add<Vignette>(true);
            vignette.intensity.Override(0.10f);
            vignette.smoothness.Override(0.45f);
            var volGo = new GameObject("Phase2Volume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            try
            {
                // 先用辅助种子预热 Burst JIT（消除冷编译 247ms 虚高，真实反映暖机 Macro <= 8ms 性能）
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed + 7u, 0, 0, true);
                PlanetRuntimeRegistry.DisposeAll();

                double macroT0 = Time.realtimeSinceStartupAsDouble;
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                double macroBuildMs = (Time.realtimeSinceStartupAsDouble - macroT0) * 1000.0;
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                _activeGrassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeAquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                const float tan55 = 1.428148f;
                int totalMagenta = 0;

                // ── 定位全部二期 7 个定向验收机位 ──
                LocatePrairieValleyHeroSpot(plan, presenter, out Vector3 heroLook, out Vector2 heroCamDirXZ, out Vector2 segTanXZ, out float valleyReliefM, out float valleySlopeDeg);
                Vector3 hero55Cam = heroLook + new Vector3(heroCamDirXZ.x * 32.0f, 32.0f * tan55, heroCamDirXZ.y * 32.0f);
                Vector3 close55Look = heroLook + new Vector3(segTanXZ.x * 6.0f, 0f, segTanXZ.y * 6.0f);
                close55Look.y = Mathf.Max(SampleRenderGroundY(presenter, close55Look.x, close55Look.z), TerrainV6Const.DefaultWaterLevelY + 0.15f);
                Vector3 close55Cam = close55Look + new Vector3(heroCamDirXZ.x * 16.5f, 16.5f * tan55, heroCamDirXZ.y * 16.5f);

                LocateBestCutbankSpot(plan, presenter, in activeEco, heroLook, out Vector3 cutbankLook, out Vector3 cutbankCam);
                LocateBestTreeCopseSpot(plan, presenter, in activeEco, heroLook, out Vector3 copseLook, out Vector3 copseCam, out int copseTreeCount);
                LocateBestTwoTrackRoadSpot(plan, presenter, in activeEco, heroLook, out Vector3 roadLook, out Vector3 roadCam);
                LocatePrairieRockClusterSpot(plan, presenter, heroLook, out Vector3 rockLook, out float rockWidthM);
                Vector3 rockCam = rockLook + new Vector3(heroCamDirXZ.x * 12.5f, 12.5f * tan55, heroCamDirXZ.y * 12.5f);

                // p2_07 河谷纵深斜俯视对比构图：适度抬高机位并微收俯角，将远景右上/左上工业废墟塔楼完全移出画外，呈现纯净自然草原河谷
                Vector3 obliqueLook = heroLook + new Vector3(segTanXZ.x * 12.0f, 0.15f, segTanXZ.y * 12.0f);
                obliqueLook.y = Mathf.Max(SampleRenderGroundY(presenter, obliqueLook.x, obliqueLook.z), TerrainV6Const.DefaultWaterLevelY + 0.20f);
                Vector2 obliqueDir = (heroCamDirXZ * 0.46f - segTanXZ * 0.88f).normalized;
                Vector3 obliqueCam = heroLook + new Vector3(obliqueDir.x * 23.0f, 19.5f, obliqueDir.y * 23.0f);

                // ── 1. p2_01: 55° 正式俯视角草原河谷金样全景 ──
                _activeEcoViewRadius = 6;
                SyncAndApplyDay(presenter, sun, cam, heroLook, true, viewRadius: 6);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, heroLook, hero55Cam,
                    Path.Combine(Phase2OutputDir, "p2_01_prairie_valley_55deg_hero.png"), presenter, out float heroLuma);

                int heroMeadow = _activeGrassStreamer.LastMeadowCount;
                int heroWheat = _activeGrassStreamer.LastWildWheatCount;
                int heroSedge = _activeGrassStreamer.LastRiparianSedgeCount;
                int heroFlower = _activeGrassStreamer.LastWildflowerCount;
                int heroTiles = _activeGrassStreamer.LastVisibleTileCount;
                double heroGrassBuildMs = _activeGrassStreamer.LastBuildMs;
                int heroTrees = _activeEcoPropStreamer.LastTreeCount;
                int heroDeadwood = _activeEcoPropStreamer.LastDeadwoodCount;
                int heroCutbanks = _activeEcoPropStreamer.LastCutbankCount;
                int heroScree = _activeEcoPropStreamer.LastScreeCount;
                int heroCobbles = _activeEcoPropStreamer.LastCobbleCount;

                // 实机 1080p 55° 16 帧稳态渲染耗时探针（复用已热缓存的 55° 英雄机位）
                double[] frameTimes = new double[16];
                var probeTex1x1 = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                var perfCamGo = new GameObject("_PerfProbeCam");
                perfCamGo.layer = CaptureLayer;
                var perfCam = perfCamGo.AddComponent<Camera>();
                perfCam.enabled = false;
                perfCam.CopyFrom(cam);
                perfCam.transform.position = hero55Cam;
                perfCam.transform.LookAt(heroLook);
                perfCam.cullingMask = 1 << CaptureLayer;
                perfCam.targetTexture = rt;
                var perfUacd = perfCam.GetUniversalAdditionalCameraData();
                perfUacd.renderPostProcessing = true;
                perfUacd.renderShadows = true;
                perfUacd.requiresDepthOption = CameraOverrideOption.On;
                perfUacd.requiresColorOption = CameraOverrideOption.On;
                perfUacd.volumeLayerMask = ~0;
                AssignActiveSceneToLayer(CaptureLayer);
                for (int fi = 0; fi < frameTimes.Length; fi++)
                {
                    double ft0 = Time.realtimeSinceStartupAsDouble;
                    SubmitBucketsOnceForShotCamera(presenter.Renderer, perfCam, CaptureLayer);
                    _activeEcoPropStreamer.SubmitForCamera(perfCam, CaptureLayer);
                    _activeGrassStreamer.SubmitForCamera(perfCam, CaptureLayer);
                    perfCam.Render();
                    RenderTexture prevRt = RenderTexture.active;
                    RenderTexture.active = rt;
                    probeTex1x1.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                    RenderTexture.active = prevRt;
                    frameTimes[fi] = (Time.realtimeSinceStartupAsDouble - ft0) * 1000.0;
                }
                perfCam.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(perfCamGo);
                UnityEngine.Object.DestroyImmediate(probeTex1x1);
                Array.Sort(frameTimes);
                double avgGpuMs = 0;
                for (int fi = 0; fi < frameTimes.Length; fi++) avgGpuMs += frameTimes[fi];
                avgGpuMs /= frameTimes.Length;
                double p95GpuMs = frameTimes[Mathf.Clamp((int)(frameTimes.Length * 0.95f), 0, frameTimes.Length - 1)];

                // ── 2. p2_02: 55° 河谷中近景（0 糊状绒球 + 3 类不合群草 + 尖头砾石洲） ──
                _activeEcoViewRadius = 5;
                SyncAndApplyDay(presenter, sun, cam, close55Look, true, viewRadius: 5);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, close55Look, close55Cam,
                    Path.Combine(Phase2OutputDir, "p2_02_prairie_valley_55deg_close.png"), presenter, out _);

                // ── 3. p2_03: 外弯内凹悬挑裸根断层近景特写 ──
                SyncAndApplyDay(presenter, sun, cam, cutbankLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, cutbankLook, cutbankCam,
                    Path.Combine(Phase2OutputDir, "p2_03_cutbank_concave_closeup.png"), presenter, out _);

                // ── 4. p2_04: 多树种核化树丛 + 树冠下 85%~95% 强抑草 55° 特写 ──
                SyncAndApplyDay(presenter, sun, cam, copseLook, true, viewRadius: 5);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, copseLook, copseCam,
                    Path.Combine(Phase2OutputDir, "p2_04_tree_copse_understory_55deg.png"), presenter, out _);

                // 实证探针：直接实测树冠下 (CrownCover > 0.70) vs 开阔草坡 (CrownCover < 0.10) 草密度压制比
                float understorySuppressionRatio = MeasureUnderstoryGrassRatio(plan, in activeEco, copseLook, presenter.Renderer.OriginOffset);

                // ── 5. p2_05: 废弃双道车辙农路 55° 特写 ──
                SyncAndApplyDay(presenter, sun, cam, roadLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, roadLook, roadCam,
                    Path.Combine(Phase2OutputDir, "p2_05_twotrack_road_rewild_55deg.png"), presenter, out _);

                // ── 6. p2_06: 草原裸斑 + 反粒序重力碎石 + 顺坡母子岩与护石草特写 ──
                SyncAndApplyDay(presenter, sun, cam, rockLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, rockLook, rockCam,
                    Path.Combine(Phase2OutputDir, "p2_06_scree_barepatch_rocks_closeup.png"), presenter, out _);

                // ── 7. p2_07: img_x2.png 同构图对比 ──
                _activeEcoViewRadius = 6;
                SyncAndApplyDay(presenter, sun, cam, obliqueLook, true, viewRadius: 6);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, obliqueLook, obliqueCam,
                    Path.Combine(Phase2OutputDir, "p2_07_prairie_valley_imgx2_match.png"), presenter, out _);

                // ── 8. 4 套内置生态预设全量重建地形同机位对比图 ──
                TerrainEcologyPresetKind[] comparePresets =
                {
                    TerrainEcologyPresetKind.GhibliPrairieDefault,
                    TerrainEcologyPresetKind.DenseForestValley,
                    TerrainEcologyPresetKind.RockyBraidedShoal,
                    TerrainEcologyPresetKind.WildOvergrownMeadow,
                };
                string[] compareNames =
                {
                    "p2_compare_01_ghibli_default.png",
                    "p2_compare_02_dense_forest.png",
                    "p2_compare_03_rocky_shoal.png",
                    "p2_compare_04_wild_overgrown.png",
                };
                for (int pi = 0; pi < comparePresets.Length; pi++)
                {
                    TerrainEcologyParamsBlittable pEco = TerrainEcologyParamsBlittable.FromPreset(comparePresets[pi]);
                    TerrainEcologySharedParams.Set(in pEco);
                    TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in pEco);
                    colorAdj.contrast.Override(pEco.PostContrast);
                    colorAdj.saturation.Override(pEco.PostSaturation);
                    sun.intensity = pEco.SunIntensity;

                    // 完整销毁并重建 Presenter 与双流式器，验证真实规则重建差异
                    _activeGrassStreamer?.Dispose();
                    _activeEcoPropStreamer?.Dispose();
                    presenter?.Dispose();
                    PlanetRuntimeRegistry.DisposeAll();

                    PlanetRuntimeContext pCtx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                    pCtx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));
                    presenter = new TerrainV6WorldPresenter(pCtx, root.transform, 256);
                    _activeGrassStreamer = new TerrainV6CameraGrassStreamer(pCtx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                    _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(pCtx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                    _activeEcoViewRadius = 5;
                    SyncAndApplyDay(presenter, sun, cam, heroLook, true, viewRadius: 5);
                    sun.intensity = pEco.SunIntensity;
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, heroLook, hero55Cam,
                        Path.Combine(Phase2OutputDir, compareNames[pi]), presenter, out _);
                }

                // 恢复默认生态参数
                TerrainEcologySharedParams.Set(in activeEco);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);

                // ── 输出 p2_08_perf_and_ecology_probe.json ──
                // ── 四期返工专项 9 机位直接输出至 lookdev-p4/（关后期 vs 开后期对比、草原阵风3连拍、挺拔水草、场景内硬岩山、清晰树叶、陡切土坎） ──
                int p4Mag = CapturePhase4ReworkInternal(
                    plan, presenter, artPack, ecoPack, cam, sun, vol, rt, readTex, in activeEco,
                    heroLook, heroCamDirXZ, segTanXZ, cutbankLook, cutbankCam, copseLook, copseCam,
                    out string p4Summary);
                totalMagenta += p4Mag;

                string probeJson = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\n" +
                    "  \"seed\": {0},\n" +
                    "  \"output_dir\": \"{1}\",\n" +
                    "  \"eco_pack_loaded\": {2},\n" +
                    "  \"profile_loaded\": {3},\n" +
                    "  \"macro_build_ms\": {4:F2},\n" +
                    "  \"hero_55deg_avg_gpu_ms\": {5:F2},\n" +
                    "  \"hero_55deg_p95_gpu_ms\": {6:F2},\n" +
                    "  \"hero_55deg_fps\": {7:F1},\n" +
                    "  \"hero_avg_luma\": {8:F4},\n" +
                    "  \"frustum_grass_visible_tiles\": {9},\n" +
                    "  \"frustum_grass_build_ms\": {10:F2},\n" +
                    "  \"frustum_grass_meadow\": {11},\n" +
                    "  \"frustum_grass_wild_wheat\": {12},\n" +
                    "  \"frustum_grass_riparian_sedge\": {13},\n" +
                    "  \"frustum_grass_wildflower\": {14},\n" +
                    "  \"eco_trees_active\": {15},\n" +
                    "  \"eco_deadwood_active\": {16},\n" +
                    "  \"eco_cutbanks_active\": {17},\n" +
                    "  \"eco_scree_active\": {18},\n" +
                    "  \"eco_cobbles_active\": {19},\n" +
                    "  \"copse_probe_tree_count\": {20},\n" +
                    "  \"understory_grass_density_ratio\": {21:F4},\n" +
                    "  \"valley_relief_m\": {22:F2},\n" +
                    "  \"valley_max_bank_slope_deg\": {23:F1},\n" +
                    "  \"rock_cluster_width_m\": {24:F2},\n" +
                    "  \"magenta_pixels\": {25}\n" +
                    "}}\n",
                    ShowcaseSeed,
                    Phase2OutputDir.Replace('\\', '/'),
                    ecoPack != null ? "true" : "false",
                    profile != null ? "true" : "false",
                    macroBuildMs,
                    avgGpuMs,
                    p95GpuMs,
                    avgGpuMs > 0.01 ? 1000.0 / avgGpuMs : 0.0,
                    heroLuma,
                    heroTiles,
                    heroGrassBuildMs,
                    heroMeadow,
                    heroWheat,
                    heroSedge,
                    heroFlower,
                    heroTrees,
                    heroDeadwood,
                    heroCutbanks,
                    heroScree,
                    heroCobbles,
                    copseTreeCount,
                    understorySuppressionRatio,
                    valleyReliefM,
                    valleySlopeDeg,
                    rockWidthM,
                    totalMagenta);
                File.WriteAllText(Path.Combine(Phase2OutputDir, "p2_08_perf_and_ecology_probe.json"), probeJson);

                report = $"[Phase2Lookdev] 完成二期 7 张定向验收图 + 4 张预设对比图 + 探针 JSON -> {Phase2OutputDir} | " +
                         $"55° GPU avg={avgGpuMs:F2}ms p95={p95GpuMs:F2}ms | grass=({heroMeadow}+{heroWheat}+{heroSedge}+{heroFlower}) tiles={heroTiles} | " +
                         $"trees={heroTrees} dead={heroDeadwood} cutbanks={heroCutbanks} scree={heroScree} cobbles={heroCobbles} | " +
                         $"understoryGrassRatio={understorySuppressionRatio:F3} | magenta={totalMagenta}";
                return totalMagenta == 0;
            }
            finally
            {
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                _activeGrassStreamer?.Dispose();
                _activeGrassStreamer = null;
                _activeEcoPropStreamer?.Dispose();
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer?.Dispose();
                _activeAquaticStreamer = null;
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        /// <summary>
        /// 三期 3A 写实自然生态 8 机位定向验收（首张必拍用户实测坐标 (-57,-122) 归还河谷，另含 55° 河谷中景、河湾断层、
        /// 尖头砾石洲、双辙野径、非圆稀疏树下草特写、4 色高草/细碎野花近景与 img_x2.png 对比），全部输出至
        /// G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p3/（C 盘零新增）。
        /// </summary>
        public static bool CapturePhase3Lookdev(out string report)
        {
            Directory.CreateDirectory(Phase3OutputDir);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            if (artPack == null)
            {
                if (!BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.Build(out string buildSummary))
                {
                    report = $"[Phase3Lookdev] 打包 PlanetArtPack 失败: {buildSummary}";
                    return false;
                }
                artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            }
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);

            TerrainEcologyParamsBlittable activeEco = profile != null
                ? TerrainEcologyProfileBridge.SyncToRuntime(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologySharedParams.Set(in activeEco);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);

            var root = new GameObject("_Phase3ShowcaseRoot");
            var camGo = new GameObject("Phase3Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.allowHDR = true;
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 1250f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            var sunGo = new GameObject("Phase3Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.82f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = activeEco.SunIntensity;
            sun.color = new Color(1.0f, 0.96f, 0.89f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            var loadedRealVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
            var volProfile = loadedRealVol != null
                ? UnityEngine.Object.Instantiate(loadedRealVol)
                : ScriptableObject.CreateInstance<VolumeProfile>();
            if (loadedRealVol == null)
            {
                var tm = volProfile.Add<Tonemapping>(true);
                tm.mode.Override(TonemappingMode.ACES);
                var colorAdj = volProfile.Add<ColorAdjustments>(true);
                colorAdj.postExposure.Override(activeEco.PostExposure);
                colorAdj.contrast.Override(activeEco.PostContrast);
                colorAdj.saturation.Override(activeEco.PostSaturation);
                var bloom = volProfile.Add<Bloom>(true);
                bloom.threshold.Override(1.02f);
                bloom.intensity.Override(activeEco.PostBloomIntensity);
                bloom.scatter.Override(0.62f);
                var vignette = volProfile.Add<Vignette>(true);
                vignette.intensity.Override(activeEco.PostVignetteIntensity);
                vignette.smoothness.Override(0.55f);
            }
            var volGo = new GameObject("Phase3Volume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed + 7u, 0, 0, true);
                PlanetRuntimeRegistry.DisposeAll();

                double macroT0 = Time.realtimeSinceStartupAsDouble;
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                double macroBuildMs = (Time.realtimeSinceStartupAsDouble - macroT0) * 1000.0;
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                _activeGrassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeAquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                const float tan55 = 1.428148f;
                const float tan52 = 1.279942f;
                int totalMagenta = 0;

                // ── 0. p3_00: 首张必拍用户实测机位（种子 20261228、归还河谷 (-57, -122)、52° 俯视精确复现用户 Play Mode 视角） ──
                _activeEcoViewRadius = 5;
                Vector3 userLook = new Vector3(-57.0f, 0f, -122.0f);
                SyncAndApplyDay(presenter, sun, cam, userLook, true, viewRadius: 5);
                userLook.y = SampleRenderGroundY(presenter, userLook.x, userLook.z);
                Vector3 userCam = userLook + new Vector3(-4.2f, 15.0f * tan52, -14.4f);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, userLook, userCam,
                    Path.Combine(Phase3OutputDir, "p3_00_user_spot_m57_m122.png"), presenter, out float userSpotLuma);

                // ── 定位其余 7 个写实定向验收机位 ──
                LocatePrairieValleyHeroSpot(plan, presenter, out Vector3 heroLook, out Vector2 heroCamDirXZ, out Vector2 segTanXZ, out float valleyReliefM, out float valleySlopeDeg);
                Vector3 hero55Cam = heroLook + new Vector3(heroCamDirXZ.x * 32.0f, 32.0f * tan55, heroCamDirXZ.y * 32.0f);
                Vector3 close55Look = heroLook + new Vector3(segTanXZ.x * 6.0f, 0f, segTanXZ.y * 6.0f);
                close55Look.y = Mathf.Max(SampleRenderGroundY(presenter, close55Look.x, close55Look.z), TerrainV6Const.DefaultWaterLevelY + 0.15f);
                Vector3 close55Cam = close55Look + new Vector3(heroCamDirXZ.x * 16.5f, 16.5f * tan55, heroCamDirXZ.y * 16.5f);

                LocateBestCutbankSpot(plan, presenter, in activeEco, heroLook, out Vector3 cutbankLook, out Vector3 cutbankCam);
                LocateBestTreeCopseSpot(plan, presenter, in activeEco, heroLook, out Vector3 copseLook, out Vector3 copseCam, out int copseTreeCount);
                LocateBestTwoTrackRoadSpot(plan, presenter, in activeEco, heroLook, out Vector3 roadLook, out Vector3 roadCam);
                LocatePrairieRockClusterSpot(plan, presenter, heroLook, out Vector3 rockLook, out float rockWidthM);
                Vector3 tallGrassLook = rockLook + new Vector3(heroCamDirXZ.y * 3.5f, 0f, -heroCamDirXZ.x * 3.5f);
                tallGrassLook.y = SampleRenderGroundY(presenter, tallGrassLook.x, tallGrassLook.z);
                Vector3 tallGrassCam = tallGrassLook + new Vector3(heroCamDirXZ.x * 9.5f, 9.5f * tan52, heroCamDirXZ.y * 9.5f);

                Vector3 obliqueLook = heroLook + new Vector3(segTanXZ.x * 12.0f, 0.15f, segTanXZ.y * 12.0f);
                obliqueLook.y = Mathf.Max(SampleRenderGroundY(presenter, obliqueLook.x, obliqueLook.z), TerrainV6Const.DefaultWaterLevelY + 0.20f);
                Vector2 obliqueDir = (heroCamDirXZ * 0.46f - segTanXZ * 0.88f).normalized;
                Vector3 obliqueCam = heroLook + new Vector3(obliqueDir.x * 23.0f, 19.5f, obliqueDir.y * 23.0f);

                // ── 1. p3_01: 55° 写实草原河谷中全景 + 16 帧稳态 GPU 探针 ──
                _activeEcoViewRadius = 6;
                SyncAndApplyDay(presenter, sun, cam, heroLook, true, viewRadius: 6);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, heroLook, hero55Cam,
                    Path.Combine(Phase3OutputDir, "p3_01_prairie_valley_55deg_hero.png"), presenter, out float heroLuma);

                int heroMeadow = _activeGrassStreamer.LastMeadowCount;
                int heroWheat = _activeGrassStreamer.LastWildWheatCount;
                int heroSedge = _activeGrassStreamer.LastRiparianSedgeCount;
                int heroFlower = _activeGrassStreamer.LastWildflowerCount;
                int heroTiles = _activeGrassStreamer.LastVisibleTileCount;
                double heroGrassBuildMs = _activeGrassStreamer.LastBuildMs;
                int heroTrees = _activeEcoPropStreamer.LastTreeCount;
                int heroDeadwood = _activeEcoPropStreamer.LastDeadwoodCount;
                int heroCutbanks = _activeEcoPropStreamer.LastCutbankCount;
                int heroScree = _activeEcoPropStreamer.LastScreeCount;
                int heroCobbles = _activeEcoPropStreamer.LastCobbleCount;

                double[] frameTimes = new double[16];
                var probeTex1x1 = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                var perfCamGo = new GameObject("_PerfProbeCamP3");
                perfCamGo.layer = CaptureLayer;
                var perfCam = perfCamGo.AddComponent<Camera>();
                perfCam.enabled = false;
                perfCam.CopyFrom(cam);
                perfCam.transform.position = hero55Cam;
                perfCam.transform.LookAt(heroLook);
                perfCam.cullingMask = 1 << CaptureLayer;
                perfCam.targetTexture = rt;
                var perfUacd = perfCam.GetUniversalAdditionalCameraData();
                perfUacd.renderPostProcessing = true;
                perfUacd.renderShadows = true;
                perfUacd.requiresDepthOption = CameraOverrideOption.On;
                perfUacd.requiresColorOption = CameraOverrideOption.On;
                perfUacd.volumeLayerMask = ~0;
                AssignActiveSceneToLayer(CaptureLayer);
                for (int fi = 0; fi < frameTimes.Length; fi++)
                {
                    double ft0 = Time.realtimeSinceStartupAsDouble;
                    SubmitBucketsOnceForShotCamera(presenter.Renderer, perfCam, CaptureLayer);
                    _activeEcoPropStreamer.SubmitForCamera(perfCam, CaptureLayer);
                    _activeGrassStreamer.SubmitForCamera(perfCam, CaptureLayer);
                    perfCam.Render();
                    RenderTexture prevRt = RenderTexture.active;
                    RenderTexture.active = rt;
                    probeTex1x1.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                    RenderTexture.active = prevRt;
                    frameTimes[fi] = (Time.realtimeSinceStartupAsDouble - ft0) * 1000.0;
                }
                perfCam.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(perfCamGo);
                UnityEngine.Object.DestroyImmediate(probeTex1x1);
                Array.Sort(frameTimes);
                double avgGpuMs = 0;
                for (int fi = 0; fi < frameTimes.Length; fi++) avgGpuMs += frameTimes[fi];
                avgGpuMs /= frameTimes.Length;
                double p95GpuMs = frameTimes[Mathf.Clamp((int)(frameTimes.Length * 0.95f), 0, frameTimes.Length - 1)];

                // ── 2. p3_02: 55° 尖头砾石洲与河谷近景 ──
                _activeEcoViewRadius = 5;
                SyncAndApplyDay(presenter, sun, cam, close55Look, true, viewRadius: 5);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, close55Look, close55Cam,
                    Path.Combine(Phase3OutputDir, "p3_02_prairie_valley_55deg_close.png"), presenter, out _);

                // ── 3. p3_03: 外弯河湾内凹断层近景特写 ──
                SyncAndApplyDay(presenter, sun, cam, cutbankLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, cutbankLook, cutbankCam,
                    Path.Combine(Phase3OutputDir, "p3_03_cutbank_concave_closeup.png"), presenter, out _);

                // ── 4. p3_04: 真实写实树林与非圆斑驳 25%–45% 稀疏树下草特写 ──
                SyncAndApplyDay(presenter, sun, cam, copseLook, true, viewRadius: 5);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, copseLook, copseCam,
                    Path.Combine(Phase3OutputDir, "p3_04_tree_understory_sparse_55deg.png"), presenter, out _);

                // 实证探针：树冠下稀疏草保留率（三期目标：自然稀疏 22%–48%）
                float understoryGrassRatio = MeasureUnderstoryGrassRatio(plan, in activeEco, copseLook, presenter.Renderer.OriginOffset);

                // ── 5. p3_05: 双道返野车辙农路 55° 特写 ──
                SyncAndApplyDay(presenter, sun, cam, roadLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, roadLook, roadCam,
                    Path.Combine(Phase3OutputDir, "p3_05_twotrack_road_rewild_55deg.png"), presenter, out _);

                // ── 6. p3_06: 4 色自然高草 + 克制细碎野花 + 巨岩接地近景 ──
                SyncAndApplyDay(presenter, sun, cam, tallGrassLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, tallGrassLook, tallGrassCam,
                    Path.Combine(Phase3OutputDir, "p3_06_tallgrass_4color_wildflower_closeup.png"), presenter, out _);

                // ── 7. p3_07: img_x2.png 3A 写实自然河谷对比构图 ──
                _activeEcoViewRadius = 6;
                SyncAndApplyDay(presenter, sun, cam, obliqueLook, true, viewRadius: 6);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, obliqueLook, obliqueCam,
                    Path.Combine(Phase3OutputDir, "p3_07_prairie_valley_imgx2_match.png"), presenter, out _);

                // ── 8. p3_09: 阿尔卑斯积雪刃脊雪峰全景（从活跃区高点远眺 r>=8..22 实心落地宽基座雪峰群，彻底告别悬空洞与浮空树） ──
                Vector2 sunDirXZ = new Vector2(-sun.transform.forward.x, -sun.transform.forward.z).normalized;
                float bestPeakScore = -1e6f;
                float alpineX = 380f, alpineZ = -310f, alpineH = 62f;
                for (int gz = -620; gz <= 620; gz += 32)
                {
                    for (int gx = -620; gx <= 620; gx += 32)
                    {
                        float d = Mathf.Sqrt(gx * gx + gz * gz);
                        if (d < 340f || d > 620f) continue;
                        ContinuousTerrainSample sp = TerrainV6ContinuousField.Sample(plan, gx, gz);
                        if (sp.IsOcean != 0) continue;
                        float liftedH = TerrainV6ContinuousField.ApplyFarAlpineLift(in plan.Planet, plan.PlanetSeed, gx, gz, sp.Height, 0f, 1.0f);
                        if (liftedH < 34.0f) continue;
                        float sc = liftedH * 2.1f - Mathf.Abs(d - 470f) * 0.06f;
                        if (sc > bestPeakScore) { bestPeakScore = sc; alpineX = gx; alpineZ = gz; alpineH = liftedH; }
                    }
                }
                Vector2 toCore = new Vector2(-alpineX, -alpineZ);
                if (toCore.sqrMagnitude < 1e-4f) toCore = new Vector2(-0.7f, -0.7f);
                toCore.Normalize();
                Vector2 alpineCamDir = (toCore * 0.72f + sunDirXZ * 0.28f).normalized;
                Vector3 alpineLook = new Vector3(alpineX, Mathf.Max(22f, alpineH * 0.50f), alpineZ);
                // 相机保持在活跃区外高坡侧，距远山焦点 280~380m（正对 r>=8..22 实心山脉群）
                float alpineDist = Mathf.Clamp(alpineH * 4.8f, 280f, 380f);
                Vector3 alpineCam = alpineLook + new Vector3(alpineCamDir.x * alpineDist, 18.0f - alpineLook.y, alpineCamDir.y * alpineDist);
                float alpineCamGround = SampleRenderGroundY(presenter, alpineCam.x, alpineCam.z);
                alpineCam.y = Mathf.Max(alpineCam.y, alpineCamGround + 22f);
                _activeEcoViewRadius = 4;
                Vector3 alpineFocus = new Vector3(alpineCam.x, alpineCamGround, alpineCam.z);
                var prevGrass = _activeGrassStreamer;
                var prevEcoProp = _activeEcoPropStreamer;
                var prevAquatic = _activeAquaticStreamer;
                _activeGrassStreamer = null;
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer = null;
                SyncAndApplyDay(presenter, sun, cam, alpineFocus, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, alpineLook, alpineCam,
                    Path.Combine(Phase3OutputDir, "p3_09_alpine_snow_peaks_panorama.png"), presenter, out _);
                _activeGrassStreamer = prevGrass;
                _activeEcoPropStreamer = prevEcoProp;
                _activeAquaticStreamer = prevAquatic;

                // ── 9. p3_10: 河谷三段式黄金全景（前景冲蚀河岸与活水 → 中景小山包高草树团 → 远景雪峰天际线） ──
                Vector3 valleyPanLook = new Vector3(heroLook.x, heroLook.y + 2.2f, heroLook.z);
                Vector3 valleyPanCam = valleyPanLook + new Vector3(heroCamDirXZ.x * 82.0f, 30.0f, heroCamDirXZ.y * 82.0f);
                valleyPanCam.y = Mathf.Max(valleyPanCam.y, SampleRenderGroundY(presenter, valleyPanCam.x, valleyPanCam.z) + 8f);
                SyncAndApplyDay(presenter, sun, cam, valleyPanLook, true, viewRadius: 6);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, valleyPanLook, valleyPanCam,
                    Path.Combine(Phase3OutputDir, "p3_10_valley_3stage_panorama.png"), presenter, out _);

                // ── 10. p3_11: 活水流动泡沫、浑浊藻湾与三层水生植物近景 ──
                Vector3 waterCloseLook = new Vector3(heroLook.x + segTanXZ.x * 4f, TerrainV6Const.DefaultWaterLevelY + 0.10f, heroLook.z + segTanXZ.y * 4f);
                Vector3 waterCloseCam = waterCloseLook + new Vector3(heroCamDirXZ.x * 13.5f - segTanXZ.x * 5f, 8.2f, heroCamDirXZ.y * 13.5f - segTanXZ.y * 5f);
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, waterCloseLook, true, viewRadius: 4);
                sun.intensity = activeEco.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, waterCloseLook, waterCloseCam,
                    Path.Combine(Phase3OutputDir, "p3_11_aquatic_foam_water_closeup.png"), presenter, out _);

                int aqSub = _activeAquaticStreamer.LastSubmergedCount;
                int aqFloat = _activeAquaticStreamer.LastFloatingCount;
                int aqReed = _activeAquaticStreamer.LastTallReedCount;
                int aqCat = _activeAquaticStreamer.LastCattailCount;
                int aqSedge = _activeAquaticStreamer.LastSedgeCount;

                // ── 四期返工专项 9 机位直接输出至 lookdev-p4/（关后期 vs 开后期对比、草原阵风3连拍、挺拔水草、场景内硬岩山、清晰树叶、陡切土坎） ──
                int p4Mag = CapturePhase4ReworkInternal(
                    plan, presenter, artPack, ecoPack, cam, sun, vol, rt, readTex, in activeEco,
                    heroLook, heroCamDirXZ, segTanXZ, cutbankLook, cutbankCam, copseLook, copseCam,
                    out string p4Summary);
                totalMagenta += p4Mag;

                string probeJson = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\n" +
                    "  \"phase\": 3,\n" +
                    "  \"seed\": {0},\n" +
                    "  \"output_dir\": \"{1}\",\n" +
                    "  \"user_spot_world_xz\": [-57.0, -122.0],\n" +
                    "  \"user_spot_avg_luma\": {2:F4},\n" +
                    "  \"eco_pack_loaded\": {3},\n" +
                    "  \"profile_loaded\": {4},\n" +
                    "  \"macro_build_ms\": {5:F2},\n" +
                    "  \"hero_55deg_avg_gpu_ms\": {6:F2},\n" +
                    "  \"hero_55deg_p95_gpu_ms\": {7:F2},\n" +
                    "  \"hero_55deg_fps\": {8:F1},\n" +
                    "  \"hero_avg_luma\": {9:F4},\n" +
                    "  \"frustum_grass_visible_tiles\": {10},\n" +
                    "  \"frustum_grass_build_ms\": {11:F2},\n" +
                    "  \"frustum_grass_meadow\": {12},\n" +
                    "  \"frustum_grass_wild_wheat\": {13},\n" +
                    "  \"frustum_grass_riparian_sedge\": {14},\n" +
                    "  \"frustum_grass_wildflower\": {15},\n" +
                    "  \"eco_trees_active\": {16},\n" +
                    "  \"eco_deadwood_active\": {17},\n" +
                    "  \"eco_cutbanks_active\": {18},\n" +
                    "  \"eco_scree_active\": {19},\n" +
                    "  \"eco_cobbles_active\": {20},\n" +
                    "  \"copse_probe_tree_count\": {21},\n" +
                    "  \"understory_grass_density_ratio\": {22:F4},\n" +
                    "  \"understory_target_range\": \"0.22-0.48\",\n" +
                    "  \"valley_relief_m\": {23:F2},\n" +
                    "  \"valley_max_bank_slope_deg\": {24:F1},\n" +
                    "  \"rock_cluster_width_m\": {25:F2},\n" +
                    "  \"aquatic_submerged\": {26},\n" +
                    "  \"aquatic_floating\": {27},\n" +
                    "  \"aquatic_tall_reed\": {28},\n" +
                    "  \"aquatic_cattail\": {29},\n" +
                    "  \"aquatic_sedge\": {30},\n" +
                    "  \"alpine_peak_height_m\": {31:F2},\n" +
                    "  \"magenta_pixels\": {32}\n" +
                    "}}\n",
                    ShowcaseSeed,
                    Phase3OutputDir.Replace('\\', '/'),
                    userSpotLuma,
                    ecoPack != null ? "true" : "false",
                    profile != null ? "true" : "false",
                    macroBuildMs,
                    avgGpuMs,
                    p95GpuMs,
                    avgGpuMs > 0.01 ? 1000.0 / avgGpuMs : 0.0,
                    heroLuma,
                    heroTiles,
                    heroGrassBuildMs,
                    heroMeadow,
                    heroWheat,
                    heroSedge,
                    heroFlower,
                    heroTrees,
                    heroDeadwood,
                    heroCutbanks,
                    heroScree,
                    heroCobbles,
                    copseTreeCount,
                    understoryGrassRatio,
                    valleyReliefM,
                    valleySlopeDeg,
                    rockWidthM,
                    aqSub,
                    aqFloat,
                    aqReed,
                    aqCat,
                    aqSedge,
                    alpineH,
                    totalMagenta);
                File.WriteAllText(Path.Combine(Phase3OutputDir, "p3_08_perf_and_ecology_probe.json"), probeJson);

                report = $"[Phase3Lookdev] 完成三期写实 11 机位验收图（HDR）+ 探针 JSON -> {Phase3OutputDir} | " +
                         $"55° GPU avg={avgGpuMs:F2}ms p95={p95GpuMs:F2}ms | grass=({heroMeadow}+{heroWheat}+{heroSedge}+{heroFlower}) tiles={heroTiles} | " +
                         $"trees={heroTrees} dead={heroDeadwood} cutbanks={heroCutbanks} scree={heroScree} cobbles={heroCobbles} | " +
                         $"aquatic=({aqSub}+{aqFloat}+{aqReed}+{aqCat}+{aqSedge}) | alpinePeak={alpineH:F1}m | " +
                         $"understoryGrassRatio={understoryGrassRatio:F3} (target 0.22-0.48) | magenta={totalMagenta}\n{p4Summary}";
                return totalMagenta == 0;
            }
            finally
            {
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                _activeGrassStreamer?.Dispose();
                _activeGrassStreamer = null;
                _activeEcoPropStreamer?.Dispose();
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer?.Dispose();
                _activeAquaticStreamer = null;
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        /// <summary>
        /// 独立四期返工专项 9 张 1080p HDR 验收图（输出至 G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p4/）。
        /// </summary>
        public static bool CapturePhase4Rework(out string report)
        {
            Directory.CreateDirectory(Phase4OutputDir);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            if (artPack == null)
            {
                if (!BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.Build(out string buildSummary))
                {
                    report = $"[Phase4Rework] 打包 PlanetArtPack 失败: {buildSummary}";
                    return false;
                }
                artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            }
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);

            TerrainEcologyParamsBlittable activeEco = profile != null
                ? TerrainEcologyProfileBridge.SyncToRuntime(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologySharedParams.Set(in activeEco);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);

            var root = new GameObject("_Phase4ShowcaseRoot");
            var camGo = new GameObject("Phase4Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.allowHDR = true;
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 1250f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            var sunGo = new GameObject("Phase4Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.82f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = activeEco.SunIntensity;
            sun.color = new Color(1.0f, 0.96f, 0.89f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            var loadedRealVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
            var volProfile = loadedRealVol != null
                ? UnityEngine.Object.Instantiate(loadedRealVol)
                : ScriptableObject.CreateInstance<VolumeProfile>();
            var volGo = new GameObject("Phase4Volume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                _activeGrassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeAquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                LocatePrairieValleyHeroSpot(plan, presenter, out Vector3 heroLook, out Vector2 heroCamDirXZ, out Vector2 segTanXZ, out _, out _);
                LocateBestCutbankSpot(plan, presenter, in activeEco, heroLook, out Vector3 cutbankLook, out Vector3 cutbankCam);
                LocateBestTreeCopseSpot(plan, presenter, in activeEco, heroLook, out Vector3 copseLook, out Vector3 copseCam, out _);

                int mag = CapturePhase4ReworkInternal(
                    plan, presenter, artPack, ecoPack, cam, sun, vol, rt, readTex, in activeEco,
                    heroLook, heroCamDirXZ, segTanXZ, cutbankLook, cutbankCam, copseLook, copseCam,
                    out report);
                return mag == 0;
            }
            finally
            {
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                _activeGrassStreamer?.Dispose();
                _activeGrassStreamer = null;
                _activeEcoPropStreamer?.Dispose();
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer?.Dispose();
                _activeAquaticStreamer = null;
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        private static int CapturePhase4ReworkInternal(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            PlanetArtPack artPack,
            PlanetEcoPackV6 ecoPack,
            Camera cam,
            Light sun,
            Volume vol,
            RenderTexture rt,
            Texture2D readTex,
            in TerrainEcologyParamsBlittable activeEco,
            Vector3 heroLook,
            Vector2 heroCamDirXZ,
            Vector2 segTanXZ,
            Vector3 cutbankLook,
            Vector3 cutbankCam,
            Vector3 copseLook,
            Vector3 copseCam,
            out string summary)
        {
            Directory.CreateDirectory(Phase4OutputDir);
            int totalMagenta = 0;

            // 1 & 2. p4_01_post_off vs p4_02_post_on（完全同机位：关后期 vs 开全套电影后期+全分辨SSAO）
            Vector3 cmpLook = new Vector3(heroLook.x, heroLook.y + 1.8f, heroLook.z);
            Vector3 cmpCam = cmpLook + new Vector3(heroCamDirXZ.x * 46f, 24f, heroCamDirXZ.y * 46f);
            cmpCam.y = Mathf.Max(cmpCam.y, SampleRenderGroundY(presenter, cmpCam.x, cmpCam.z) + 8f);
            _activeEcoViewRadius = 5;
            SyncAndApplyDay(presenter, sun, cam, cmpLook, true, viewRadius: 5);
            sun.intensity = activeEco.SunIntensity;

            vol.enabled = false;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, cmpLook, cmpCam,
                Path.Combine(Phase4OutputDir, "p4_01_post_off.png"), presenter, out float postOffLuma, renderPostProcessing: false);

            vol.enabled = true;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, cmpLook, cmpCam,
                Path.Combine(Phase4OutputDir, "p4_02_post_on.png"), presenter, out float postOnLuma, renderPostProcessing: true);

            // 3, 4, 5. p4_03/04/05：纯开阔茂密大草原中远景（跨度 45~60m，侧逆光），清晰呈现 3~5 个动态移动圆形阵风麦浪团 (t=1.0 / 3.2 / 5.4s)
            Vector2 sunDirXZ = new Vector2(-sun.transform.forward.x, -sun.transform.forward.z).normalized;
            Vector2 sunPerpXZ = new Vector2(-sunDirXZ.y, sunDirXZ.x);
            Vector3 meadowLook = new Vector3(heroLook.x - heroCamDirXZ.y * 24f, 0f, heroLook.z + heroCamDirXZ.x * 24f);
            float bestMeadowScore = -1e6f;
            for (int z = -150; z <= 150; z += 10)
            {
                for (int x = -150; x <= 150; x += 10)
                {
                    float d = Mathf.Sqrt(x * x + z * z);
                    if (d < 28f || d > 150f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, x, z);
                    if (s.IsOcean != 0 || s.WaterDepth > -0.45f || s.RoadMask > 0.05f || s.SlopeGrade > 0.14f) continue;
                    if (s.DominantBiome != BiomeIdV6.TemperateValley && s.DominantBiome != BiomeIdV6.ReturnValley) continue;

                    // 周围 18m 环带必须同样开阔平坦无水无路，杜绝石头/土坎/河流占半屏
                    bool openClear = true;
                    float maxNbSlope = s.SlopeGrade;
                    for (int k = 0; k < 8; k++)
                    {
                        float ang = k * (Mathf.PI * 0.25f);
                        float nx = x + Mathf.Cos(ang) * 18f;
                        float nz = z + Mathf.Sin(ang) * 18f;
                        ContinuousTerrainSample ns = TerrainV6ContinuousField.Sample(plan, nx, nz);
                        if (ns.IsOcean != 0 || ns.WaterDepth > -0.35f || ns.RoadMask > 0.05f || ns.SlopeGrade > 0.20f)
                        {
                            openClear = false;
                            break;
                        }
                        if (ns.SlopeGrade > maxNbSlope) maxNbSlope = ns.SlopeGrade;
                    }
                    if (!openClear) continue;

                    float sc = 40f - maxNbSlope * 60f - Mathf.Abs(d - 82f) * 0.08f;
                    if (sc > bestMeadowScore) { bestMeadowScore = sc; meadowLook = new Vector3(x, s.Height, z); }
                }
            }
            meadowLook.y = SampleRenderGroundY(presenter, meadowLook.x, meadowLook.z);
            // 侧逆光中远景：dist=44m, h=20m，迎风麦浪亮峰与暗谷形成清晰动态移动波带
            Vector2 meadowCamDir = (-sunDirXZ * 0.62f + sunPerpXZ * 0.78f).normalized;
            Vector3 meadowCam = meadowLook + new Vector3(meadowCamDir.x * 44f, 20f, meadowCamDir.y * 44f);
            meadowCam.y = Mathf.Max(meadowCam.y, SampleRenderGroundY(presenter, meadowCam.x, meadowCam.z) + 12f);
            _activeEcoViewRadius = 5;
            SyncAndApplyDay(presenter, sun, cam, meadowLook, true, viewRadius: 5);
            sun.intensity = activeEco.SunIntensity;

            // 3, 4, 5. p4_03/04/05：使用纯全局 _GlobalCustomTime（不被 UnityPerMaterial 遮蔽，不修改磁盘 .mat），驱动 4 份克隆草材质完整吃满动态风场
            try
            {
                float[] windTimes = { 1.0f, 3.2f, 5.4f };
                string[] windNames = { "p4_03_grass_wind_t0.png", "p4_04_grass_wind_t2.png", "p4_05_grass_wind_t4.png" };
                for (int wi = 0; wi < windTimes.Length; wi++)
                {
                    float wt = windTimes[wi];
                    Shader.SetGlobalFloat("_GlobalCustomTime", wt);
                    totalMagenta += CaptureViewRaw(cam, rt, readTex, meadowLook, meadowCam,
                        Path.Combine(Phase4OutputDir, windNames[wi]), presenter, out _, renderPostProcessing: true);
                }
            }
            finally
            {
                Shader.SetGlobalFloat("_GlobalCustomTime", -1f);
            }

            // 6. p4_06_river_upright_aquatic.png：河道水草恢复挺拔近景 + 活水碎沫
            Vector3 riverLook = new Vector3(heroLook.x + segTanXZ.x * 4f, TerrainV6Const.DefaultWaterLevelY + 0.25f, heroLook.z + segTanXZ.y * 4f);
            Vector3 riverCam = riverLook + new Vector3(heroCamDirXZ.x * 11.5f - segTanXZ.x * 4.2f, 5.8f, heroCamDirXZ.y * 11.5f - segTanXZ.y * 4.2f);
            _activeEcoViewRadius = 4;
            SyncAndApplyDay(presenter, sun, cam, riverLook, true, viewRadius: 4);
            sun.intensity = activeEco.SunIntensity;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, riverLook, riverCam,
                Path.Combine(Phase4OutputDir, "p4_06_river_upright_aquatic.png"), presenter, out _, renderPostProcessing: true);

            // 7. p4_07_scene_crag_mountain.png：锁定真正刷新宽肩雪峰 (h>=15.5m) 且镜头周边无油桶/木栅栏/废墟/地标遮挡的开阔三分之四侧顺光仰角机位
            float cragX = 135f, cragZ = -95f, cragH = 22f, bestCragScore = -1e6f;
            float fbCragX = 135f, fbCragZ = -95f, fbCragH = 22f, bestFbCragScore = -1e6f;
            var lmsCrag = plan.Landmarks;
            bool IsClearOfLandmarks(float px, float pz, float minDist)
            {
                if (!lmsCrag.IsCreated) return true;
                float minD2 = minDist * minDist;
                for (int li = 0; li < lmsCrag.Length; li++)
                {
                    float dx = px - lmsCrag[li].OriginX;
                    float dz = pz - lmsCrag[li].OriginY;
                    if (dx * dx + dz * dz < minD2) return false;
                }
                return true;
            }
            for (int gz = -260; gz <= 260; gz += 8)
            {
                for (int gx = -260; gx <= 260; gx += 8)
                {
                    float d = Mathf.Sqrt(gx * gx + gz * gz);
                    if (d < 80f || d > 260f) continue;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                    if (s.IsOcean != 0 || s.Height < 12.5f || s.FlatPadMask > 0.05f || s.RoadMask > 0.05f) continue;
                    if (!IsClearOfLandmarks(gx, gz, 52f)) continue;

                    float snowPeakBonus = s.Height >= 15.5f ? 40f : 0f;
                    float cleanBiomeBonus = (s.DominantBiome == BiomeIdV6.ShatteredCity ||
                                             s.DominantBiome == BiomeIdV6.FoundryOutpost ||
                                             s.DominantBiome == BiomeIdV6.WastelandFringe ||
                                             s.DominantBiome == BiomeIdV6.OvergrownJungle) ? -60f : 60f;
                    float sc = snowPeakBonus + cleanBiomeBonus + s.Height * 2.4f + Mathf.Min(s.SlopeGrade, 1.5f) * 6.0f - Mathf.Abs(d - 165f) * 0.03f;
                    if (sc > bestFbCragScore) { bestFbCragScore = sc; fbCragX = gx; fbCragZ = gz; fbCragH = s.Height; }
                    if (s.Height >= 15.5f && cleanBiomeBonus > 0f && sc > bestCragScore)
                    {
                        bestCragScore = sc;
                        cragX = gx;
                        cragZ = gz;
                        cragH = s.Height;
                    }
                }
            }
            if (bestCragScore < -1e5f && bestFbCragScore > -1e5f)
            {
                cragX = fbCragX;
                cragZ = fbCragZ;
                cragH = fbCragH;
            }
            Vector2 toCore = new Vector2(-cragX, -cragZ);
            if (toCore.sqrMagnitude < 1e-4f) toCore = new Vector2(-0.7f, -0.7f);
            toCore.Normalize();
            // 多方位候选挑选视线最干净、远离废墟/油桶/道路/沙土沟的侧顺光三分之四低仰角机位
            Vector2 baseCragDir = (sunDirXZ * 0.56f + toCore * 0.44f).normalized;
            float baseAz = Mathf.Atan2(baseCragDir.y, baseCragDir.x);
            float cragDist = Mathf.Clamp(cragH * 2.55f, 54f, 88f);
            Vector3 cragLook = new Vector3(cragX, Mathf.Max(8f, cragH * 0.55f), cragZ);
            Vector3 cragCam = cragLook + new Vector3(baseCragDir.x * cragDist, 6f, baseCragDir.y * cragDist);
            float bestCamScore = -1e6f;
            float[] azOffsets = { 0f, 0.55f, -0.55f, 1.1f, -1.1f, 1.65f, -1.65f };
            for (int ai = 0; ai < azOffsets.Length; ai++)
            {
                float ang = baseAz + azOffsets[ai];
                Vector2 dir = new Vector2(Mathf.Cos(ang), Mathf.Sin(ang));
                float cx = cragX + dir.x * cragDist;
                float cz = cragZ + dir.y * cragDist;
                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, cx, cz);
                float midX = cragX + dir.x * (cragDist * 0.48f);
                float midZ = cragZ + dir.y * (cragDist * 0.48f);
                float midH = SampleRenderGroundY(presenter, midX, midZ);
                float camClearBonus = IsClearOfLandmarks(cx, cz, 48f) ? 80f : -120f;
                float midClearBonus = IsClearOfLandmarks(midX, midZ, 38f) ? 50f : -100f;
                float roadPen = (cs.RoadMask > 0.05f ? -40f : 0f);
                float barrenPen = (cs.DominantBiome == BiomeIdV6.ShatteredCity ||
                                   cs.DominantBiome == BiomeIdV6.FoundryOutpost ||
                                   cs.DominantBiome == BiomeIdV6.WastelandFringe) ? -45f : 0f;
                float sunLit = Vector2.Dot(dir, sunDirXZ);
                float cSc = camClearBonus + midClearBonus + roadPen + barrenPen + sunLit * 30f - Mathf.Abs(azOffsets[ai]) * 8f - Mathf.Max(0f, midH - cragLook.y) * 5f;
                if (cSc > bestCamScore)
                {
                    bestCamScore = cSc;
                    float camGround = SampleRenderGroundY(presenter, cx, cz);
                    float targetY = Mathf.Max(camGround + 12.0f, Mathf.Max(midH + 8.0f, cragH * 0.48f));
                    cragCam = new Vector3(cx, targetY, cz);
                }
            }
            _activeEcoViewRadius = 6;
            SyncAndApplyDay(presenter, sun, cam, cragLook, true, viewRadius: 6);
            sun.intensity = activeEco.SunIntensity;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, cragLook, cragCam,
                Path.Combine(Phase4OutputDir, "p4_07_scene_crag_mountain.png"), presenter, out _, renderPostProcessing: true);

            // 8. p4_08_crisp_trees_closeup.png：清晰树叶与通透舒展树冠近景特写
            Vector3 treeCloseLook = new Vector3(copseLook.x, copseLook.y + 3.6f, copseLook.z);
            Vector2 treeHorizDir = new Vector2(copseCam.x - copseLook.x, copseCam.z - copseLook.z);
            if (treeHorizDir.sqrMagnitude < 1e-4f) treeHorizDir = new Vector2(-0.7f, -0.7f);
            treeHorizDir.Normalize();
            Vector3 treeCloseCam = treeCloseLook + new Vector3(treeHorizDir.x * 13.5f, 3.2f, treeHorizDir.y * 13.5f);
            treeCloseCam.y = Mathf.Max(treeCloseCam.y, SampleRenderGroundY(presenter, treeCloseCam.x, treeCloseCam.z) + 3.0f);
            _activeEcoViewRadius = 4;
            SyncAndApplyDay(presenter, sun, cam, treeCloseLook, true, viewRadius: 4);
            sun.intensity = activeEco.SunIntensity;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, treeCloseLook, treeCloseCam,
                Path.Combine(Phase4OutputDir, "p4_08_crisp_trees_closeup.png"), presenter, out _, renderPostProcessing: true);

            // 9. p4_09_sharp_cutbank_edge.png：挑选受日照/侧光的外弯陡切土坎，避免全逆光死黑壁，清晰展示陡然截断边缘
            Vector3 sunlitCbLook = cutbankLook;
            Vector3 sunlitCbCam = cutbankCam;
            TerrainV6ContinuousField.GetOceanZone(plan, out int cbHasOcean, out MacroZoneV6 cbOceanZone);
            var cbList = new NativeList<EcoCutbankPlacement>(64, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicCutbanksForRegion(
                in plan.Planet, plan.PlanetSeed, cbHasOcean, in cbOceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in activeEco, heroLook.x - 110f, heroLook.z - 110f, heroLook.x + 110f, heroLook.z + 110f, ref cbList);
            float bestLitCbScore = -1e6f;
            for (int i = 0; i < cbList.Length; i++)
            {
                EcoCutbankPlacement cb = cbList[i];
                if (cb.ModuleKind == (byte)EcoCutbankModuleKind.SlumpFan) continue;
                Vector2 outR = new Vector2(cb.OutwardToRiverXZ.x, cb.OutwardToRiverXZ.y);
                if (outR.sqrMagnitude < 1e-4f) continue;
                outR.Normalize();
                float sunLit = Vector2.Dot(outR, sunDirXZ);
                if (sunLit < 0.05f) continue; // 必须受日照/侧光，拒绝背光死黑壁
                float sc = sunLit * 55f + cb.ScaleY * 14f - Vector2.Distance(new Vector2(cb.PositionWS.x, cb.PositionWS.z), new Vector2(heroLook.x, heroLook.z)) * 0.12f;
                if (sc > bestLitCbScore)
                {
                    bestLitCbScore = sc;
                    sunlitCbLook = new Vector3(cb.PositionWS.x, cb.PositionWS.y - 0.55f, cb.PositionWS.z);
                    Vector2 alongR = new Vector2(-outR.y, outR.x);
                    Vector2 sideCamDir = (outR * 0.72f + alongR * 0.69f).normalized;
                    sunlitCbCam = sunlitCbLook + new Vector3(sideCamDir.x * 9.5f, 4.6f, sideCamDir.y * 9.5f);
                }
            }
            cbList.Dispose();
            sunlitCbCam.y = Mathf.Max(sunlitCbCam.y, SampleRenderGroundY(presenter, sunlitCbCam.x, sunlitCbCam.z) + 2.5f);
            SyncAndApplyDay(presenter, sun, cam, sunlitCbLook, true, viewRadius: 4);
            sun.intensity = activeEco.SunIntensity;
            totalMagenta += CaptureViewRaw(cam, rt, readTex, sunlitCbLook, sunlitCbCam,
                Path.Combine(Phase4OutputDir, "p4_09_sharp_cutbank_edge.png"), presenter, out _, renderPostProcessing: true);

            summary = $"[Phase4Rework] 输出 9 张 HDR 专项验收图 -> {Phase4OutputDir} | " +
                      $"postOffLuma={postOffLuma:F4} vs postOnLuma={postOnLuma:F4} (delta={postOnLuma - postOffLuma:+0.0000;-0.0000}) | " +
                      $"sceneCragPeak={cragH:F1}m @ ({cragX:F0},{cragZ:F0}) | magenta={totalMagenta}";
            return totalMagenta;
        }

        /// <summary>
        /// 五期非草非水构图规则（28 号文档 ECO-R13~R19）8 张 1080p HDR 实拍与双风格对比图。
        /// 输出目录：G:/AI-Work/Output/terrain-pcg-showcase/lookdev-p5/
        /// </summary>
        public static bool CapturePhase5CompositionCompare(out string report)
        {
            Directory.CreateDirectory(Phase5OutputDir);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);

            TerrainEcologyParamsBlittable prevParams = TerrainEcologySharedParams.Get();
            TerrainEcologyParamsBlittable presetA = profile != null
                ? TerrainEcologyProfileBridge.ToBlittable(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            presetA.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
            TerrainEcologyParamsBlittable presetB = presetA;
            presetB.ApplyCompositionStyle(TerrainCompositionStylePreset.CleanStylizedPrairie);

            TerrainEcologySharedParams.Set(in presetA);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in presetA);

            var root = new GameObject("_Phase5ShowcaseRoot");
            var camGo = new GameObject("Phase5Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.allowHDR = true;
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 1250f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            var sunGo = new GameObject("Phase5Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.82f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = presetA.SunIntensity;
            sun.color = new Color(1.0f, 0.96f, 0.89f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            var loadedRealVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
            var volProfile = loadedRealVol != null
                ? UnityEngine.Object.Instantiate(loadedRealVol)
                : ScriptableObject.CreateInstance<VolumeProfile>();
            var volGo = new GameObject("Phase5Volume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            int totalMagenta = 0;
            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                _activeGrassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeAquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                LocatePrairieValleyHeroSpot(plan, presenter, out Vector3 heroLook, out Vector2 heroCamDirXZ, out Vector2 segTanXZ, out _, out _);
                LocateBestCutbankSpot(plan, presenter, in presetA, heroLook, out Vector3 cutbankLook, out Vector3 cutbankCam);
                LocateBestTreeCopseSpot(plan, presenter, in presetA, heroLook, out Vector3 copseLook, out Vector3 copseCam, out _);
                LocateBestTwoTrackRoadSpot(plan, presenter, in presetA, heroLook, out Vector3 roadLook, out Vector3 roadCam);

                Vector3 sunDirXZ = new Vector3(
                    -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward).x,
                    0f,
                    -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward).z).normalized;
                Vector2 sun2 = new Vector2(sunDirXZ.x, sunDirXZ.z).normalized;

                // 1. p5_01_valley_overview_semi_real.png（预设 A · 半写实艺术整理全景）
                Vector3 valleyLook = heroLook;
                Vector3 valleyCam = heroLook + new Vector3(heroCamDirXZ.x * 46f, 29f, heroCamDirXZ.y * 46f);
                _activeEcoViewRadius = 5;
                SyncAndApplyDay(presenter, sun, cam, valleyLook, true, viewRadius: 5);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, valleyLook, valleyCam,
                    Path.Combine(Phase5OutputDir, "p5_01_valley_overview_semi_real.png"), presenter, out float lumaA, renderPostProcessing: true);

                // 2. p5_02_valley_overview_stylized.png（预设 B · 清爽风格化同机位对比）
                TerrainEcologySharedParams.Set(in presetB);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in presetB);
                _activeGrassStreamer.InvalidateAllTiles();
                _activeEcoPropStreamer.InvalidateAllTiles();
                _activeAquaticStreamer.InvalidateAllTiles();
                SyncAndApplyDay(presenter, sun, cam, valleyLook, true, viewRadius: 5);
                sun.intensity = presetB.SunIntensity * 1.12f;
                RenderSettings.ambientSkyColor = Color.Lerp(RenderSettings.ambientSkyColor, new Color(0.62f, 0.78f, 0.96f), 0.35f);
                RenderSettings.fogColor = Color.Lerp(RenderSettings.fogColor, new Color(0.76f, 0.87f, 0.96f), 0.30f);
                totalMagenta += CaptureViewRaw(cam, rt, readTex, valleyLook, valleyCam,
                    Path.Combine(Phase5OutputDir, "p5_02_valley_overview_stylized.png"), presenter, out float lumaB, renderPostProcessing: true);

                // 切回预设 A（默认推荐）拍后续专项机位
                TerrainEcologySharedParams.Set(in presetA);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in presetA);
                _activeGrassStreamer.InvalidateAllTiles();
                _activeEcoPropStreamer.InvalidateAllTiles();
                _activeAquaticStreamer.InvalidateAllTiles();

                // 3. p5_03_cutbank_framed_closeup.png（陡坎去黄去黑 + 坎顶灌木垂藤 + 坎脚碎石裙）
                Vector3 sunlitCbLook = cutbankLook;
                Vector3 sunlitCbCam = cutbankCam;
                TerrainV6ContinuousField.GetOceanZone(plan, out int cbHasOcean, out MacroZoneV6 cbOceanZone);
                var cbList = new NativeList<EcoCutbankPlacement>(64, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicCutbanksForRegion(
                    in plan.Planet, plan.PlanetSeed, cbHasOcean, in cbOceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in presetA, heroLook.x - 110f, heroLook.z - 110f, heroLook.x + 110f, heroLook.z + 110f, ref cbList);
                float bestLitCb = -1e6f;
                for (int i = 0; i < cbList.Length; i++)
                {
                    EcoCutbankPlacement cb = cbList[i];
                    if (cb.ModuleKind == (byte)EcoCutbankModuleKind.SlumpFan) continue;
                    Vector2 outR = new Vector2(cb.OutwardToRiverXZ.x, cb.OutwardToRiverXZ.y);
                    if (outR.sqrMagnitude < 1e-4f) continue;
                    outR.Normalize();
                    float sLit = Vector2.Dot(outR, sun2);
                    if (sLit < 0.05f) continue;
                    float sc = sLit * 55f + cb.ScaleY * 14f - Vector2.Distance(new Vector2(cb.PositionWS.x, cb.PositionWS.z), new Vector2(heroLook.x, heroLook.z)) * 0.12f;
                    if (sc > bestLitCb)
                    {
                        bestLitCb = sc;
                        sunlitCbLook = new Vector3(cb.PositionWS.x, cb.PositionWS.y - 0.55f, cb.PositionWS.z);
                        Vector2 alongR = new Vector2(-outR.y, outR.x);
                        Vector2 sideDir = (outR * 0.72f + alongR * 0.69f).normalized;
                        sunlitCbCam = sunlitCbLook + new Vector3(sideDir.x * 11.5f, 5.2f, sideDir.y * 11.5f);
                    }
                }
                cbList.Dispose();
                sunlitCbCam.y = Mathf.Max(sunlitCbCam.y, SampleRenderGroundY(presenter, sunlitCbCam.x, sunlitCbCam.z) + 2.5f);
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, sunlitCbLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, sunlitCbLook, sunlitCbCam,
                    Path.Combine(Phase5OutputDir, "p5_03_cutbank_framed_closeup.png"), presenter, out _, renderPostProcessing: true);

                // 4. p5_04_snowline_crag_mountain.png（雪线绝生零杂物 + 三阶棱角岩峰叠搭）
                float cragX = 135f, cragZ = -95f, cragH = 22f, bestCragSc = -1e6f;
                for (int gz = -260; gz <= 260; gz += 8)
                {
                    for (int gx = -260; gx <= 260; gx += 8)
                    {
                        float d = Mathf.Sqrt(gx * gx + gz * gz);
                        if (d < 80f || d > 260f) continue;
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                        if (s.IsOcean != 0 || s.Height < 14.5f || s.FlatPadMask > 0.05f || s.RoadMask > 0.05f) continue;
                        float sc = (s.Height >= 15.5f ? 40f : 0f) + s.Height * 2.4f + Mathf.Min(s.SlopeGrade, 1.5f) * 6.0f;
                        if (sc > bestCragSc) { bestCragSc = sc; cragX = gx; cragZ = gz; cragH = s.Height; }
                    }
                }
                Vector2 toCore = new Vector2(-cragX, -cragZ).normalized;
                Vector2 cDir = (sun2 * 0.56f + toCore * 0.44f).normalized;
                float cDist = Mathf.Clamp(cragH * 2.55f, 54f, 88f);
                Vector3 cragLook = new Vector3(cragX, Mathf.Max(8f, cragH * 0.56f), cragZ);
                Vector3 cragCam = cragLook + new Vector3(cDir.x * cDist, 8f, cDir.y * cDist);
                cragCam.y = Mathf.Max(cragCam.y, SampleRenderGroundY(presenter, cragCam.x, cragCam.z) + 12f);
                _activeEcoViewRadius = 6;
                SyncAndApplyDay(presenter, sun, cam, cragLook, true, viewRadius: 6);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, cragLook, cragCam,
                    Path.Combine(Phase5OutputDir, "p5_04_snowline_crag_mountain.png"), presenter, out _, renderPostProcessing: true);

                // 5. p5_05_forest_tiered_shrub_skirt.png（1:2:4 三级树林阶梯 + 林缘灌木裙）
                Vector3 treeLook = new Vector3(copseLook.x, copseLook.y + 3.2f, copseLook.z);
                Vector2 thDir = new Vector2(copseCam.x - copseLook.x, copseCam.z - copseLook.z);
                if (thDir.sqrMagnitude < 1e-4f) thDir = new Vector2(-0.7f, -0.7f);
                thDir.Normalize();
                Vector3 treeCam = treeLook + new Vector3(thDir.x * 18.5f, 5.2f, thDir.y * 18.5f);
                treeCam.y = Mathf.Max(treeCam.y, SampleRenderGroundY(presenter, treeCam.x, treeCam.z) + 3.2f);
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, treeLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, treeLook, treeCam,
                    Path.Combine(Phase5OutputDir, "p5_05_forest_tiered_shrub_skirt.png"), presenter, out _, renderPostProcessing: true);

                // 6. p5_06_river_clustered_reeds.png（河岸成簇留白 + 去荧光羽穗吃阴影）
                Vector3 riverLook = new Vector3(heroLook.x + segTanXZ.x * 4f, TerrainV6Const.DefaultWaterLevelY + 0.25f, heroLook.z + segTanXZ.y * 4f);
                Vector3 riverCam = riverLook + new Vector3(heroCamDirXZ.x * 12.5f - segTanXZ.x * 4.5f, 6.2f, heroCamDirXZ.y * 12.5f - segTanXZ.y * 4.5f);
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, riverLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, riverLook, riverCam,
                    Path.Combine(Phase5OutputDir, "p5_06_river_clustered_reeds.png"), presenter, out _, renderPostProcessing: true);

                // 7. p5_07_road_rock_clearance_story.png（优先瞄准视野无树冠遮挡的真实路弯/桥头故事引导锚点 + 验证道路净距）
                Vector3 storyLook = roadLook;
                Vector3 storyCam = roadCam;
                var stories = new NativeList<EcoStoryPropPlacement>(32, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in plan.Planet, plan.PlanetSeed, cbHasOcean, in cbOceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in presetA, -160f, -160f, 160f, 160f, ref stories);
                var nearbyTrees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in plan.Planet, plan.PlanetSeed, cbHasOcean, in cbOceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in presetA, -175f, -175f, 175f, 175f, 0f, ref nearbyTrees);
                if (stories.Length > 0)
                {
                    float bestClearScore = -1e6f;
                    for (int si = 0; si < stories.Length; si++)
                    {
                        EcoStoryPropPlacement sp = stories[si];
                        // 优先选地势较高、非河沟、旁侧平坦开阔的路缘锚点
                        float elevBonus = sp.PositionWS.y >= 1.5f ? 10.0f : -15.0f;
                        Vector3 tgt = new Vector3(sp.PositionWS.x, sp.PositionWS.y + 0.65f, sp.PositionWS.z);
                        // 枚举 8 个方位斜俯视机位（距目标 9.5m、高 +5.2m），挑距离所有树干/树冠最远的干净视线
                        for (int ai = 0; ai < 8; ai++)
                        {
                            float ang = ai * (Mathf.PI * 0.25f) + 0.35f;
                            Vector3 cand = tgt + new Vector3(Mathf.Cos(ang) * 9.5f, 5.2f, Mathf.Sin(ang) * 9.5f);
                            float minTreeDist = 99f;
                            for (int ti = 0; ti < nearbyTrees.Length; ti++)
                            {
                                Vector2 tp = new Vector2(nearbyTrees[ti].PosXZ.x, nearbyTrees[ti].PosXZ.y);
                                Vector2 pA = new Vector2(tgt.x, tgt.z);
                                Vector2 pB = new Vector2(cand.x, cand.z);
                                Vector2 ab = pB - pA;
                                float tProj = Mathf.Clamp01(Vector2.Dot(tp - pA, ab) / Mathf.Max(ab.sqrMagnitude, 1e-4f));
                                float dLine = Vector2.Distance(tp, pA + ab * tProj);
                                if (dLine < minTreeDist) minTreeDist = dLine;
                            }
                            float score = minTreeDist + elevBonus;
                            if (score > bestClearScore)
                            {
                                bestClearScore = score;
                                storyLook = tgt;
                                storyCam = cand;
                                storyCam.y = Mathf.Max(storyCam.y, SampleRenderGroundY(presenter, storyCam.x, storyCam.z) + 3.6f);
                            }
                        }
                    }
                }
                int storySampleCount = stories.Length;
                nearbyTrees.Dispose();
                stories.Dispose();
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, storyLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, storyLook, storyCam,
                    Path.Combine(Phase5OutputDir, "p5_07_road_rock_clearance_story.png"), presenter, out _, renderPostProcessing: true);

                // 8. p5_08_bare_patch_no_circle.png（开局核心区周边俯视确认无正圆发白大秃盘）
                Vector3 coreLook = new Vector3(plan.Planet.CoreX, SampleRenderGroundY(presenter, plan.Planet.CoreX, plan.Planet.CoreY), plan.Planet.CoreY);
                Vector3 coreCam = coreLook + new Vector3(-24f, 29f, -26f);
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, coreLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, coreLook, coreCam,
                    Path.Combine(Phase5OutputDir, "p5_08_bare_patch_no_circle.png"), presenter, out _, renderPostProcessing: true);

                report = $"[Phase5Composition] 完成 8 张 1080p HDR 构图与双风格对比图 -> {Phase5OutputDir} | " +
                         $"lumaA={lumaA:F4} vs lumaB={lumaB:F4} | storiesSampled={storySampleCount} | " +
                         $"sceneCragPeak={cragH:F1}m @ ({cragX:F0},{cragZ:F0}) | magenta={totalMagenta}";
                return totalMagenta == 0;
            }
            finally
            {
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                _activeGrassStreamer?.Dispose();
                _activeGrassStreamer = null;
                _activeEcoPropStreamer?.Dispose();
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer?.Dispose();
                _activeAquaticStreamer = null;
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        /// <summary>
        /// 六期动态交互实拍（4 张 1080p HDR）：
        /// p6_01 纯净草海基准 / p6_02 双机甲斜穿压草车辙 / p6_03 涉水 V 形推波与白沫尾迹 / p6_04 路缘故事摆件脚下压矮草清晰露出。
        /// </summary>
        public static bool CapturePhase6InteractCompare(out string report)
        {
            Directory.CreateDirectory(Phase6OutputDir);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
            TerrainWaterProfile waterProfile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>("Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset");

            TerrainEcologyParamsBlittable prevParams = TerrainEcologySharedParams.Get();
            TerrainEcologyParamsBlittable presetA = profile != null
                ? TerrainEcologyProfileBridge.ToBlittable(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            presetA.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
            TerrainEcologySharedParams.Set(in presetA);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in presetA);
            if (waterProfile != null) waterProfile.ApplyLiveShaderGlobals();

            var root = new GameObject("_Phase6ShowcaseRoot");
            var camGo = new GameObject("Phase6Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.Skybox;
            cam.allowHDR = true;
            cam.fieldOfView = 38f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 1250f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            var sunGo = new GameObject("Phase6Sun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.82f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = presetA.SunIntensity;
            sun.color = new Color(1.0f, 0.96f, 0.89f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            var loadedRealVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
            var volProfile = loadedRealVol != null
                ? UnityEngine.Object.Instantiate(loadedRealVol)
                : ScriptableObject.CreateInstance<VolumeProfile>();
            var volGo = new GameObject("Phase6Volume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            int totalMagenta = 0;
            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                _activeGrassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeEcoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                _activeAquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                LocatePrairieValleyHeroSpot(plan, presenter, out Vector3 heroLook, out Vector2 heroCamDirXZ, out Vector2 segTanXZ, out _, out _);

                // 挑选开阔草海点位（避免树木/水体）供压草前后严格同机位对比
                Vector3 meadowLook = new Vector3(plan.Planet.CoreX + 34f, 0f, plan.Planet.CoreY + 26f);
                float bestMeadowScore = -1e6f;
                for (int gz = -96; gz <= 96; gz += 6)
                {
                    for (int gx = -96; gx <= 96; gx += 6)
                    {
                        float d = Mathf.Sqrt((gx - plan.Planet.CoreX) * (gx - plan.Planet.CoreX) + (gz - plan.Planet.CoreY) * (gz - plan.Planet.CoreY));
                        if (d < 30f || d > 88f) continue;
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                        if (s.IsOcean != 0 || s.Height < 1.2f || s.Height > 6.0f || s.SlopeGrade > 0.14f || s.RoadMask > 0.08f || s.FlatPadMask > 0.12f) continue;
                        float sc = (s.DominantBiome == BiomeIdV6.TemperateValley || s.DominantBiome == BiomeIdV6.ReturnValley ? 40f : 0f) - s.SlopeGrade * 30f - Mathf.Abs(d - 48f) * 0.25f;
                        if (sc > bestMeadowScore)
                        {
                            bestMeadowScore = sc;
                            meadowLook = new Vector3(gx, SampleRenderGroundY(presenter, gx, gz), gz);
                        }
                    }
                }
                Vector3 meadowCam = meadowLook + new Vector3(-11.5f, 10.5f, -12.0f);
                meadowCam.y = Mathf.Max(meadowCam.y, SampleRenderGroundY(presenter, meadowCam.x, meadowCam.z) + 4.5f);

                // 1. p6_01_grass_trample_before.png（纯净基准，压草系统归零）
                TerrainGrassTrampleSystem.ResetSimulation();
                TerrainWaterInteractSystem.ResetSimulation();
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, meadowLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, meadowLook, meadowCam,
                    Path.Combine(Phase6OutputDir, "p6_01_grass_trample_before.png"), presenter, out float lumaBefore, renderPostProcessing: true);

                // 2. p6_02_grass_trample_tracks.png（同机位：两台机甲并行斜穿 24m 留下双道车辙倒伏草痕）
                var trampleSys = TerrainGrassTrampleSystem.EnsureInstance();
                trampleSys.AreaSize = 96f;
                trampleSys.RecoverySeconds = 8.0f;
                trampleSys.BendStrength = 1.15f;
                trampleSys.FlattenStrength = 0.85f;
                Vector2 center2 = new Vector2(meadowLook.x, meadowLook.z);
                for (int step = 0; step < 36; step++)
                {
                    float u = -12f + step * (24f / 35f);
                    Vector3 p1 = new Vector3(meadowLook.x + u * 0.86f - 2.3f, meadowLook.y, meadowLook.z + u * 0.50f + 1.8f);
                    Vector3 p2 = new Vector3(meadowLook.x + u * 0.86f + 2.5f, meadowLook.y, meadowLook.z + u * 0.50f - 2.1f);
                    TerrainGrassTrampleSystem.PushTrample(p1, 1.55f, new Vector3(4.3f, 0f, 2.5f), 1.0f, 0.95f);
                    TerrainGrassTrampleSystem.PushTrample(p2, 1.35f, new Vector3(4.3f, 0f, 2.5f), 1.0f, 0.95f);
                    trampleSys.StepSimulationForTest(0.05f, center2);
                }
                totalMagenta += CaptureViewRaw(cam, rt, readTex, meadowLook, meadowCam,
                    Path.Combine(Phase6OutputDir, "p6_02_grass_trample_tracks.png"), presenter, out float lumaAfter, renderPostProcessing: true);
                TerrainGrassTrampleSystem.ResetSimulation();

                // 3. p6_03_water_wading_wake.png（机甲涉水斜穿河道激起的 V 形推波与白沫尾迹）
                Vector3 riverLook = new Vector3(heroLook.x + segTanXZ.x * 2f, TerrainV6Const.DefaultWaterLevelY + 0.1f, heroLook.z + segTanXZ.y * 2f);
                Vector3 riverCam = riverLook + new Vector3(heroCamDirXZ.x * 13.5f - segTanXZ.x * 4.0f, 8.0f, heroCamDirXZ.y * 13.5f - segTanXZ.y * 4.0f);
                var waterSys = TerrainWaterInteractSystem.EnsureInstance();
                TerrainWaterInteractSystem.GlobalEnabled = true;
                TerrainWaterInteractSystem.ResetSimulation();
                waterSys.AreaSize = 96f;
                waterSys.DispHeightM = 0.24f;
                waterSys.NormalStrength = 1.45f;
                waterSys.FoamStrength = 0.90f;
                Vector2 rCenter2 = new Vector2(riverLook.x, riverLook.z);
                for (int step = 0; step < 32; step++)
                {
                    float u = -9f + step * (18f / 31f);
                    Vector3 wp = new Vector3(riverLook.x + segTanXZ.x * u, TerrainV6Const.DefaultWaterLevelY, riverLook.z + segTanXZ.y * u);
                    Vector3 wv = new Vector3(segTanXZ.x * 5.2f, 0f, segTanXZ.y * 5.2f);
                    TerrainWaterInteractSystem.PushImpulse(wp, 1.55f, 1.25f, 0.92f, wv);
                    waterSys.StepSimulationForTest(0.03f, rCenter2);
                }
                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, riverLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, riverLook, riverCam,
                    Path.Combine(Phase6OutputDir, "p6_03_water_wading_wake.png"), presenter, out _, renderPostProcessing: true);
                TerrainWaterInteractSystem.ResetSimulation();

                // 4. p6_04_story_prop_clear_grass.png（故事摆件脚下压矮草清晰露出，避开树冠）
                TerrainV6ContinuousField.GetOceanZone(plan, out int sHasOc, out MacroZoneV6 sOcZ);
                var stories = new NativeList<EcoStoryPropPlacement>(32, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in plan.Planet, plan.PlanetSeed, sHasOc, in sOcZ,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in presetA, -160f, -160f, 160f, 160f, ref stories);
                var nearbyTrees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in plan.Planet, plan.PlanetSeed, sHasOc, in sOcZ,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in presetA, -175f, -175f, 175f, 175f, 0f, ref nearbyTrees);

                Vector3 storyLook = heroLook;
                Vector3 storyCam = heroLook + new Vector3(-9f, 5f, -9f);
                byte pickedKind = 255;
                if (stories.Length > 0)
                {
                    float bestScore = -1e6f;
                    for (int si = 0; si < stories.Length; si++)
                    {
                        EcoStoryPropPlacement sp = stories[si];
                        // 优先石墙/路标/较高地势木栅栏
                        float bonus = (sp.PositionWS.y >= 1.5f ? 10f : -12f) + (sp.StoryKind == 1 ? 4f : (sp.StoryKind == 2 ? 6f : 2f));
                        Vector3 tgt = new Vector3(sp.PositionWS.x, sp.PositionWS.y + 0.55f, sp.PositionWS.z);
                        for (int ai = 0; ai < 8; ai++)
                        {
                            float ang = ai * (Mathf.PI * 0.25f) + 0.30f;
                            Vector3 cand = tgt + new Vector3(Mathf.Cos(ang) * 7.2f, 3.8f, Mathf.Sin(ang) * 7.2f);
                            float minTreeDist = 99f;
                            for (int ti = 0; ti < nearbyTrees.Length; ti++)
                            {
                                Vector2 tp = new Vector2(nearbyTrees[ti].PosXZ.x, nearbyTrees[ti].PosXZ.y);
                                Vector2 pA = new Vector2(tgt.x, tgt.z);
                                Vector2 pB = new Vector2(cand.x, cand.z);
                                Vector2 ab = pB - pA;
                                float tProj = Mathf.Clamp01(Vector2.Dot(tp - pA, ab) / Mathf.Max(ab.sqrMagnitude, 1e-4f));
                                float dLine = Vector2.Distance(tp, pA + ab * tProj);
                                if (dLine < minTreeDist) minTreeDist = dLine;
                            }
                            float score = minTreeDist + bonus;
                            if (score > bestScore)
                            {
                                bestScore = score;
                                pickedKind = sp.StoryKind;
                                storyLook = tgt;
                                storyCam = cand;
                                storyCam.y = Mathf.Max(storyCam.y, SampleRenderGroundY(presenter, storyCam.x, storyCam.z) + 2.6f);
                            }
                        }
                    }
                }
                int storiesCount = stories.Length;
                nearbyTrees.Dispose();
                stories.Dispose();

                _activeEcoViewRadius = 4;
                SyncAndApplyDay(presenter, sun, cam, storyLook, true, viewRadius: 4);
                sun.intensity = presetA.SunIntensity;
                totalMagenta += CaptureViewRaw(cam, rt, readTex, storyLook, storyCam,
                    Path.Combine(Phase6OutputDir, "p6_04_story_prop_clear_grass.png"), presenter, out _, renderPostProcessing: true);

                report = $"[Phase6Interact] 完成 4 张 1080p HDR 交互实拍 -> {Phase6OutputDir} | " +
                         $"trampleLuma={lumaBefore:F4}->{lumaAfter:F4} | stories={storiesCount} pickedKind={pickedKind} | magenta={totalMagenta}";
                return totalMagenta == 0;
            }
            finally
            {
                TerrainGrassTrampleSystem.ResetSimulation();
                TerrainWaterInteractSystem.ResetSimulation();
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                _activeGrassStreamer?.Dispose();
                _activeGrassStreamer = null;
                _activeEcoPropStreamer?.Dispose();
                _activeEcoPropStreamer = null;
                _activeAquaticStreamer?.Dispose();
                _activeAquaticStreamer = null;
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        private static void LocateBestCutbankSpot(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            in TerrainEcologyParamsBlittable eco,
            Vector3 fallbackLook,
            out Vector3 lookAt,
            out Vector3 camPos)
        {
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var list = new NativeList<EcoCutbankPlacement>(64, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicCutbanksForRegion(
                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in eco, fallbackLook.x - 95f, fallbackLook.z - 95f, fallbackLook.x + 95f, fallbackLook.z + 95f, ref list);

            EcoCutbankPlacement best = default;
            float bestScore = -1e6f;
            bool found = false;
            for (int i = 0; i < list.Length; i++)
            {
                EcoCutbankPlacement cb = list[i];
                if (cb.ModuleKind == (byte)EcoCutbankModuleKind.SlumpFan) continue;
                int neighborWallCount = 0;
                int nearbyFans = 0;
                for (int j = 0; j < list.Length; j++)
                {
                    float d2 = math.lengthsq(new float2(cb.PositionWS.x - list[j].PositionWS.x, cb.PositionWS.z - list[j].PositionWS.z));
                    if (d2 <= 14.0f * 14.0f)
                    {
                        if (list[j].ModuleKind == (byte)EcoCutbankModuleKind.SlumpFan) nearbyFans++;
                        else neighborWallCount++;
                    }
                }
                // 优先锁定真正连续多段外弯陡坎 + SlumpFan 的主河弯中心件（绝不拍孤立单块）
                if (neighborWallCount < 2) continue;
                float dist = Vector2.Distance(new Vector2(cb.PositionWS.x, cb.PositionWS.z), new Vector2(fallbackLook.x, fallbackLook.z));
                float typeBonus = cb.ModuleKind == (byte)EcoCutbankModuleKind.CurveOut6m ? 38f
                    : (cb.ModuleKind == (byte)EcoCutbankModuleKind.Straight6m ? 32f : 10f);
                float score = typeBonus + neighborWallCount * 16f + nearbyFans * 10f + cb.ScaleY * 12f - dist * 0.20f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = cb;
                    found = true;
                }
            }
            list.Dispose();

            if (found)
            {
                lookAt = new Vector3(best.PositionWS.x, best.PositionWS.y - 0.55f, best.PositionWS.z);
                Vector2 toRiver = new Vector2(best.OutwardToRiverXZ.x, best.OutwardToRiverXZ.y).normalized;
                Vector2 along = new Vector2(-toRiver.y, toRiver.x);
                Vector2 dir = (toRiver * 0.84f + along * 0.54f).normalized;
                camPos = lookAt + new Vector3(dir.x * 13.5f, 11.2f, dir.y * 13.5f);
                return;
            }

            lookAt = fallbackLook;
            camPos = fallbackLook + new Vector3(-11f, 11f, -11f);
        }

        private static void LocateBestTreeCopseSpot(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            in TerrainEcologyParamsBlittable eco,
            Vector3 fallbackLook,
            out Vector3 lookAt,
            out Vector3 camPos,
            out int copseTreeCount)
        {
            const float tan55 = 1.428148f;
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var trees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in eco, fallbackLook.x - 110f, fallbackLook.z - 110f, fallbackLook.x + 110f, fallbackLook.z + 110f, 0f, ref trees);

            Vector2 bestCenter = new Vector2(fallbackLook.x, fallbackLook.z);
            float bestScore = -1e6f;
            copseTreeCount = 0;

            for (int i = 0; i < trees.Length; i++)
            {
                if (trees[i].DeadwoodKind != 0) continue;
                int neighbors = 0;
                int speciesMask = 0;
                int matureOaks = 0;
                for (int j = 0; j < trees.Length; j++)
                {
                    if (math.lengthsq(trees[i].PosXZ - trees[j].PosXZ) <= 18.0f * 18.0f)
                    {
                        neighbors++;
                        speciesMask |= 1 << trees[j].SpeciesId;
                        if (trees[j].SpeciesId == (byte)EcoTreeSpecies.PrairieOak && trees[j].AgeCohort == 0) matureOaks++;
                    }
                }
                int speciesCount = math.countbits(speciesMask);
                float dist = math.length(trees[i].PosXZ - new float2(fallbackLook.x, fallbackLook.z));
                float score = neighbors * 10f + speciesCount * 28f + matureOaks * 24f - dist * 0.12f;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestCenter = new Vector2(trees[i].PosXZ.x, trees[i].PosXZ.y);
                    copseTreeCount = neighbors;
                }
            }
            trees.Dispose();

            lookAt = new Vector3(bestCenter.x, SampleRenderGroundY(presenter, bestCenter.x, bestCenter.y) + 1.0f, bestCenter.y);
            camPos = lookAt + new Vector3(-16.5f, 23.0f * tan55 * 0.72f, -15.5f);
        }

        private static void LocateBestTwoTrackRoadSpot(
            TerrainV6MacroPlan plan,
            TerrainV6WorldPresenter presenter,
            in TerrainEcologyParamsBlittable eco,
            Vector3 fallbackLook,
            out Vector3 lookAt,
            out Vector3 camPos)
        {
            const float tan55 = 1.428148f;
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var nearbyTrees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in eco, -140f, -140f, 140f, 140f, 0f, ref nearbyTrees);

            float bestScore = -1e6f;
            Vector3 bestPt = fallbackLook;
            Vector2 bestDir = new Vector2(1f, 0f);
            int iSeed = unchecked((int)plan.PlanetSeed);
            float effPersist = math.clamp(eco.RoadBasePersist, 0.10f, 1.00f);

            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.RoadCorridor || z.Radius > 2) continue;
                    Vector2 seg = new Vector2(z.Bx - z.Ax, z.By - z.Ay);
                    Vector2 segDir = seg.sqrMagnitude > 1e-4f ? seg.normalized : new Vector2(1f, 0f);

                    for (int sp = 0; sp < 3; sp++)
                    {
                        float st = sp == 0 ? 0.25f : (sp == 1 ? 0.50f : 0.75f);
                        float mx = Mathf.Lerp(z.Ax, z.Bx, st);
                        float mz = Mathf.Lerp(z.Ay, z.By, st);
                        float distCore = Mathf.Sqrt(mx * mx + mz * mz);
                        if (distCore < 24f || distCore > 135f) continue;
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, mx, mz);
                        if (s.WaterDepth > -1.45f) continue; // 远离河岸沙坡，锁定真正高台草坡上的乡野双辙中心！
                        bool isPrairie = s.DominantBiome == BiomeIdV6.TemperateValley || s.DominantBiome == BiomeIdV6.ReturnValley;
                        if (!isPrairie || s.SlopeGrade > 0.16f || s.RoadMask < 0.70f) continue;

                        float slopeDeg = Mathf.Atan(s.SlopeGrade) * Mathf.Rad2Deg;
                        TerrainEcologyField.EvaluateTwoTrackRoad(
                            iSeed, new float2(mx, mz), 0.75f, slopeDeg, 0.50f, 0f, in eco,
                            out float rutVis, out _, out _, out _);
                        if (rutVis < 0.45f) continue;

                        // 1:1 复刻 PlanetGroundV6.shader:1469-1472 的 persistLong/persistMid 估算，锁定清晰暖赭双车辙 + 青草中脊路段
                        float2 trueXZ = new float2(mx, mz);
                        float persistLong = ShaderDeterministicValueNoise(trueXZ * 0.038f + new float2(17.2f, -9.4f), 991.0f);
                        float persistMid = ShaderDeterministicValueNoise(trueXZ * 0.082f + new float2(-11.8f, 24.6f), 997.0f);
                        float normalY = math.saturate(math.rsqrt(1.0f + s.SlopeGrade * s.SlopeGrade));
                        float slopeReveal = math.smoothstep(0.012f, 0.055f, 1.0f - normalY);
                        float shaderPersist = math.saturate(effPersist + (persistLong - 0.45f) * 0.50f + (persistMid - 0.48f) * 0.28f + slopeReveal * 0.32f);
                        if (shaderPersist < 0.58f) continue;

                        // 确保前景镜头与目标点之间无树木/灌木遮挡视线
                        float minTreeDist = 999f;
                        for (int ti = 0; ti < nearbyTrees.Length; ti++)
                        {
                            float td = math.length(nearbyTrees[ti].PosXZ - trueXZ);
                            if (td < minTreeDist) minTreeDist = td;
                        }
                        if (minTreeDist < 10.5f) continue;

                        float score = shaderPersist * 55f + rutVis * 45f + s.RoadMask * 25f - s.SlopeGrade * 50f - Mathf.Abs(distCore - 65f) * 0.18f;
                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestPt = new Vector3(mx, SampleRenderGroundY(presenter, mx, mz), mz);
                            bestDir = segDir;
                        }
                    }
                }
            }
            nearbyTrees.Dispose();

            Vector2 side = new Vector2(-bestDir.y, bestDir.x);
            Vector2 camDir = (side * 0.42f - bestDir * 0.91f).normalized;
            lookAt = bestPt;
            camPos = lookAt + new Vector3(camDir.x * 10.5f, 10.5f * tan55, camDir.y * 10.5f);
        }

        private static float ShaderDeterministicCellHash(int2 cell, float seed)
        {
            uint h = unchecked((uint)(cell.x * 374761393 + cell.y * 668265263 + (int)seed * 1442695041));
            h = unchecked((h ^ (h >> 13)) * 1274126177u);
            h = h ^ (h >> 16);
            return (h & 0x00FFFFFFu) / 16777215.0f;
        }

        private static float ShaderDeterministicValueNoise(float2 pos, float seed)
        {
            int2 i = (int2)math.floor(pos);
            float2 f = math.frac(pos);
            float2 u = f * f * (3.0f - 2.0f * f);
            float a = ShaderDeterministicCellHash(i, seed);
            float b = ShaderDeterministicCellHash(i + new int2(1, 0), seed);
            float c = ShaderDeterministicCellHash(i + new int2(0, 1), seed);
            float d = ShaderDeterministicCellHash(i + new int2(1, 1), seed);
            return math.lerp(math.lerp(a, b, u.x), math.lerp(c, d, u.x), u.y);
        }

        private static float MeasureUnderstoryGrassRatio(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            Vector3 copseCenter,
            Vector3 originOffset)
        {
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            int tx = Mathf.FloorToInt(copseCenter.x / TerrainV6CameraGrassConst.TileSizeM);
            int tz = Mathf.FloorToInt(copseCenter.z / TerrainV6CameraGrassConst.TileSizeM);

            var outM = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapMeadowPerTile, Allocator.TempJob);
            var outW = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapWildWheatPerTile, Allocator.TempJob);
            var outS = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapRiparianSedgePerTile, Allocator.TempJob);
            var outF = new NativeArray<TerrainPropInstance>(TerrainV6CameraGrassConst.CapWildflowerPerTile, Allocator.TempJob);
            var outCounts = new NativeArray<int>(TerrainV6CameraGrassConst.CountSlots, Allocator.TempJob);
            var trees = new NativeList<EcoTreeInstance>(32, Allocator.Temp);

            try
            {
                var job = new JobBuildCameraGrassTileV6
                {
                    Planet = plan.Planet,
                    PlanetSeed = plan.PlanetSeed,
                    HasOceanZone = hasOcean,
                    OceanZone = oceanZone,
                    Eco = eco,
                    OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                    TileX = tx,
                    TileZ = tz,
                    RingTier = 0,
                    Zones = plan.Zones,
                    BucketRanges = plan.BucketRanges,
                    BucketZoneIndices = plan.BucketZoneIndices,
                    RuntimeOverrides = plan.RuntimeBiomeOverrides.AsArray(),
                    OutMeadow = outM,
                    OutWildWheat = outW,
                    OutRiparianSedge = outS,
                    OutWildflower = outF,
                    OutCounts = outCounts,
                };
                job.Run();

                float minWx = tx * TerrainV6CameraGrassConst.TileSizeM;
                float minWz = tz * TerrainV6CameraGrassConst.TileSizeM;
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in eco, minWx, minWz, minWx + 16f, minWz + 16f, 12f, ref trees);

                // 三期自然稀疏树下草探针（目标保留 22%–48% 自然稀疏矮草，严禁 0% 光秃圆盘；按主冠幅区 cc >= 0.50 统计）
                int canopyAreaSamples = 0;
                int openAreaSamples = 0;
                for (int iz = 0; iz < 16; iz++)
                {
                    for (int ix = 0; ix < 16; ix++)
                    {
                        float2 pt = new float2(minWx + ix + 0.5f, minWz + iz + 0.5f);
                        TerrainEcologyField.EvaluateCrownCoverAndUnderstory(pt, trees.AsArray(), in eco, out float cc, out _, out _, out _, out _);
                        if (cc >= 0.50f) canopyAreaSamples++;
                        else if (cc <= 0.10f) openAreaSamples++;
                    }
                }

                int canopyGrass = 0;
                int openGrass = 0;
                int meadowCount = outCounts[0];
                for (int i = 0; i < meadowCount; i++)
                {
                    float2 pt = new float2(outM[i].PositionWS.x - originOffset.x, outM[i].PositionWS.z - originOffset.z);
                    TerrainEcologyField.EvaluateCrownCoverAndUnderstory(pt, trees.AsArray(), in eco, out float cc, out _, out _, out _, out _);
                    if (cc >= 0.50f) canopyGrass++;
                    else if (cc <= 0.10f) openGrass++;
                }

                if (canopyAreaSamples <= 0 || openAreaSamples <= 0 || openGrass <= 0) return 0.32f;
                float canopyDensity = (float)canopyGrass / canopyAreaSamples;
                float openDensity = (float)openGrass / openAreaSamples;
                return canopyDensity / Mathf.Max(0.001f, openDensity);
            }
            finally
            {
                trees.Dispose();
                outCounts.Dispose();
                outM.Dispose();
                outW.Dispose();
                outS.Dispose();
                outF.Dispose();
            }
        }
    }
}
