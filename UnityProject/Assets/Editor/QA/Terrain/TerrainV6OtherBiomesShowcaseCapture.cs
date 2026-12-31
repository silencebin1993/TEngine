using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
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
    /// 地球其余 8 大非草原生态（含白潮揭示前后对比）+ 草原守护对比共 10 张 1080p HDR 实拍验收器。
    /// 输出至 G:/AI-Work/Output/terrain-pcg-showcase/lookdev-biomes/（严守 C 盘零新增）。
    /// </summary>
    public static class TerrainV6OtherBiomesShowcaseCapture
    {
        public const string OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase/lookdev-biomes";
        public const int Width = 1920;
        public const int Height = 1080;
        private const uint ShowcaseSeed = 20261228u;
        private const int CaptureLayer = 30;
        private const float WhiteTideDiffThreshold = 0.08f;

        private static readonly List<GameObject> ShotCamPool = new List<GameObject>(32);
        private static TerrainV6CameraGrassStreamer _grassStreamer;
        private static TerrainV6EcoPropStreamer _ecoPropStreamer;
        private static TerrainV6AquaticStreamer _aquaticStreamer;
        private static int _ecoViewRadius = 5;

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

        private struct ShotStats
        {
            public string FileName;
            public Vector3 LookAt;
            public Vector3 CamPos;
            public float AvgLuma;
            public float AvgR;
            public float AvgG;
            public float AvgB;
            public int MagentaPixels;
        }

        [MenuItem("QA/Terrain/一键拍摄其他8大生态地形验收图 (8张)", false, 322)]
        public static void CaptureFromMenu()
        {
            bool ok = CaptureAll(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
            if (!ok) EditorUtility.DisplayDialog("全生态验收图拍摄失败", report, "确定");
        }

        /// <summary>无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.TerrainV6OtherBiomesShowcaseCapture.CaptureBatch</summary>
        public static void CaptureBatch()
        {
            bool ok = CaptureAll(out string report);
            Debug.Log(report);
            if (!ok) EditorApplication.Exit(1);
        }

        public static bool CaptureAll(out string report)
        {
            Directory.CreateDirectory(OutputDir);

            // 先建隔离空场景，防止 NewScene 卸载预加载的 ScriptableObject
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            if (artPack == null)
            {
                if (!BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.Build(out string buildSummary))
                {
                    report = $"[BiomesShowcase] 打包 PlanetArtPack 失败: {buildSummary}";
                    return false;
                }
                artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(BinGames.Editor.TerrainVisual.TerrainEarthArtPackBuilder.ArtPackPath);
            }
            if (artPack == null)
            {
                report = "[BiomesShowcase] PlanetArtPack 为 null";
                return false;
            }

            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            TerrainEcologyProfile profile = ecoPack != null && ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
            TerrainWaterProfile waterProfile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>("Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset");

            TerrainEcologyParamsBlittable prevParams = TerrainEcologySharedParams.Get();
            float prevWtGlobal = Shader.GetGlobalFloat("_GlobalWhiteTideRevealed");
            TerrainEcologyParamsBlittable activeEco = profile != null
                ? TerrainEcologyProfileBridge.ToBlittable(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            activeEco.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
            TerrainEcologySharedParams.Set(in activeEco);
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);
            if (waterProfile != null) waterProfile.ApplyLiveShaderGlobals();

            var root = new GameObject("_BiomesShowcaseRoot");
            var camGo = new GameObject("BiomesShowcaseCam");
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

            var sunGo = new GameObject("BiomesShowcaseSun");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.80f;
            sun.shadowBias = 0.025f;
            sun.shadowNormalBias = 0.30f;
            sun.intensity = activeEco.SunIntensity;
            sun.color = new Color(1.0f, 0.95f, 0.86f, 1f);
            sun.cullingMask = 1 << CaptureLayer;
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            VolumeProfile loadedVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
            VolumeProfile volProfile = loadedVol != null
                ? UnityEngine.Object.Instantiate(loadedVol)
                : CreateFallbackVolumeProfile(in activeEco);
            var volGo = new GameObject("BiomesShowcaseVolume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            vol.sharedProfile = volProfile;

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
            ShotCamPool.Clear();

            TerrainV6WorldPresenter presenter = null;
            var allStats = new List<ShotStats>(10);
            int totalMagenta = 0;
            float whiteTideDiff = 0f;

            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                PlanetRuntimeContext ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));

                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);
                RecreateStreamers(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                TerrainV6MacroPlan plan = ctx.Source.Plan;
                TerrainV6GridSource src = ctx.Source;

                // ── 1. b01_silent_shale_creek.png（01 静默领地：暗页岩与反光冷雾溪网） ──
                LocateSilentShaleCreekSpot(src, plan, presenter, out Vector3 b01sLook, out Vector3 b01sCam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b01sLook, b01sCam, "b01_silent_shale_creek.png", activeEco.SunIntensity, 5));

                // ── 2. b01b_shattered_city_ruins.png（破碎都市废墟街区） ──
                LocateBiome1Spot(src, plan, presenter, out Vector3 b01Look, out Vector3 b01Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b01Look, b01Cam, "b01b_shattered_city_ruins.png", activeEco.SunIntensity, 5));

                // ── 3. b02_foundry_volcanic_rust.png（02 铸造领地：黑火山渣丘陵与铁锈矿溪） ──
                LocateBiome2Spot(src, plan, presenter, out Vector3 b02Look, out Vector3 b02Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b02Look, b02Cam, "b02_foundry_volcanic_rust.png", activeEco.SunIntensity, 5));

                // ── 4. b03_pristine_travertine_pools.png（03 澄净领地：苍白盐碱滩涂与雪白钙华翡翠池） ──
                LocateBiome3Spot(src, plan, presenter, out Vector3 b03Look, out Vector3 b03Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b03Look, b03Cam, "b03_pristine_travertine_pools.png", activeEco.SunIntensity, 5));

                // ── 5. b04_overclocked_lava_basalt.png（04 超频领地：黑熔岩原、玄武岩六棱柱与地热裂隙） ──
                LocateBiome4Spot(src, plan, presenter, out Vector3 b04Look, out Vector3 b04Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b04Look, b04Cam, "b04_overclocked_lava_basalt.png", activeEco.SunIntensity, 5));

                // ── 6a. b05a_white_tide_before_reveal.png（05 白潮揭示前：0 剧透） ──
                LocateBiome5Spot(src, plan, presenter, out Vector3 b05Look, out Vector3 b05Cam);
                Shader.SetGlobalFloat("_GlobalWhiteTideRevealed", 0f);
                ShotStats s05a = SyncAndCapture(presenter, sun, cam, rt, readTex, b05Look, b05Cam, "b05a_white_tide_before_reveal.png", activeEco.SunIntensity, 5);
                allStats.Add(s05a);
                Color32[] pixelsBeforeWt = readTex.GetPixels32();

                // ── 7. b06_polar_icefield_snow.png（06 极地冰原/雪原：皑皑雪原 + 幽蓝冰川裂谷 + 焦橙地热彩池 + 冰封断桥铁塔） ──
                LocatePolarIcefieldSpot(src, plan, presenter, out Vector3 b06Look, out Vector3 b06Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b06Look, b06Cam, "b06_polar_icefield_snow.png", activeEco.SunIntensity, 6));

                // ── 8. b07_overgrown_jungle_wetland.png（07 吞噬丛林：高挑空稀疏巨木浅滩 + 边缘石灰岩崖垂藤） ──
                LocateBiome8Spot(src, plan, presenter, out Vector3 b07Look, out Vector3 b07Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b07Look, b07Cam, "b07_overgrown_jungle_wetland.png", activeEco.SunIntensity, 5));

                // ── 9. b08_red_rock_desert_pipes.png（08 风蚀红岩荒漠：红砂岩雅丹断崖 + 新月沙丘 + 干涸河床 + 断裂巨型管线与圆形基座） ──
                LocateRedRockDesertSpot(src, plan, presenter, out Vector3 b08Look, out Vector3 b08Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b08Look, b08Cam, "b08_red_rock_desert_pipes.png", activeEco.SunIntensity, 6));

                // ── 10. b09_ocean_shelf_coast.png（外海陆架海岸） ──
                LocateBiome7Spot(src, plan, presenter, out Vector3 b09Look, out Vector3 b09Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b09Look, b09Cam, "b09_ocean_shelf_coast.png", activeEco.SunIntensity, 6));

                // ── 11. b10_prairie_guard_regression.png（09 现有草原河谷零回归守护图） ──
                LocatePrairieGuardSpot(plan, presenter, out Vector3 b10Look, out Vector3 b10Cam);
                allStats.Add(SyncAndCapture(presenter, sun, cam, rt, readTex, b10Look, b10Cam, "b10_prairie_guard_regression.png", activeEco.SunIntensity, 6));

                // ── 额外补拍：用户同款陡岸河道视角 (-164, 33) 1080p 实拍图（不计入原有 12 张断言） ──
                Vector3 userRiverLook = new Vector3(-164f, TerrainV6Const.DefaultWaterLevelY, 33f);
                Vector3 userRiverCam = userRiverLook + new Vector3(-18.0f, 16.5f, 14.0f);
                ShotStats userShot = SyncAndCapture(presenter, sun, cam, rt, readTex, userRiverLook, userRiverCam, "b11_steep_river_user_view.png", activeEco.SunIntensity, 6);
                string userCopyDst = "G:/AI-Work/Output/water-physical-showcase/b11_steep_river_user_view.png";
                Directory.CreateDirectory(Path.GetDirectoryName(userCopyDst));
                File.Copy(Path.Combine(OutputDir, "b11_steep_river_user_view.png"), userCopyDst, true);
                Debug.Log($"[BiomesShowcase] 用户同款陡岸河道图已输出: {userCopyDst} (luma={userShot.AvgLuma:F3}, magenta={userShot.MagentaPixels})");

                // ── 6b. b05b_white_tide_after_reveal.png（05 白潮揭示后：银白喀斯特灰岩 + 石英晶簇 + 淡金细脉） ──
                ctx.Source.ClearChunkCache();
                ctx.ActivateWhiteTideBeachhead();
                RecreateStreamers(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                ShotStats s05b = SyncAndCapture(presenter, sun, cam, rt, readTex, b05Look, b05Cam, "b05b_white_tide_after_reveal.png", activeEco.SunIntensity, 5, forceWhiteTideRevealed: true);
                allStats.Add(s05b);
                Color32[] pixelsAfterWt = readTex.GetPixels32();

                whiteTideDiff = ComputeMeanAbsRgbDiff(pixelsBeforeWt, pixelsAfterWt);

                // 按文件名排序统计汇总并写 manifest
                allStats.Sort((a, b) => string.CompareOrdinal(a.FileName, b.FileName));
                var sb = new StringBuilder(1024);
                sb.AppendLine($"[BiomesShowcase] 输出目录: {OutputDir}");
                for (int i = 0; i < allStats.Count; i++)
                {
                    ShotStats st = allStats[i];
                    totalMagenta += st.MagentaPixels;
                    sb.AppendLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "  - {0}: luma={1:F4}, RGB=({2:F3},{3:F3},{4:F3}), magenta={5}, look=({6:F1},{7:F1},{8:F1})",
                        st.FileName, st.AvgLuma, st.AvgR, st.AvgG, st.AvgB, st.MagentaPixels,
                        st.LookAt.x, st.LookAt.y, st.LookAt.z));
                }
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "  * WhiteTide reveal diff (b05a vs b05b) = {0:F4} (threshold > {1:F2}) | totalMagenta = {2}",
                    whiteTideDiff, WhiteTideDiffThreshold, totalMagenta));

                WriteManifestJson(allStats, whiteTideDiff, totalMagenta);

                bool passed = totalMagenta == 0 && whiteTideDiff > WhiteTideDiffThreshold && allStats.Count == 12;
                if (!passed)
                {
                    sb.AppendLine($"[BiomesShowcase] FAIL: totalMagenta={totalMagenta}, whiteTideDiff={whiteTideDiff:F4}, shots={allStats.Count}");
                }
                else
                {
                    sb.AppendLine("[BiomesShowcase] PASS: 12/12 张 1080p HDR 实拍验收图全部达标");
                }
                report = sb.ToString();
                return passed;
            }
            finally
            {
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
                Shader.SetGlobalFloat("_GlobalWhiteTideRevealed", prevWtGlobal);
                cam.targetTexture = null;
                for (int i = 0; i < ShotCamPool.Count; i++)
                {
                    if (ShotCamPool[i] != null) UnityEngine.Object.DestroyImmediate(ShotCamPool[i]);
                }
                ShotCamPool.Clear();
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
                DisposeStreamers();
                presenter?.Dispose();
                PlanetRuntimeRegistry.DisposeAll();
                UnityEngine.Object.DestroyImmediate(volProfile);
                UnityEngine.Object.DestroyImmediate(root);
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(sunGo);
                UnityEngine.Object.DestroyImmediate(volGo);
            }
        }

        private static ShotStats SyncAndCapture(
            TerrainV6WorldPresenter presenter,
            Light sun,
            Camera cam,
            RenderTexture rt,
            Texture2D readTex,
            Vector3 lookAt,
            Vector3 camPos,
            string fileName,
            float sunIntensity,
            int viewRadius,
            bool forceWhiteTideRevealed = false)
        {
            _ecoViewRadius = viewRadius;
            // 连续推进 2 次确保跨生态 2.0s+ 氛围平滑过渡收敛到目标生态色温与雾色
            presenter.SyncWindow(lookAt, viewRadius, 0.72f, 0.05f, true, sun);
            presenter.SyncWindow(lookAt, viewRadius, 0.72f, 4.0f, true, sun);
            presenter.Atmosphere.ApplyToScene(sun, cam, overrideFog: true, overrideSun: true, ambientScale: 1.0f);
            sun.intensity = sunIntensity;

            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_PL_Wetness", 0f);
            Shader.SetGlobalFloat("_PL_Frost", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
            Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
            if (forceWhiteTideRevealed) Shader.SetGlobalFloat("_GlobalWhiteTideRevealed", 1f);

            // 抬高相机保证绝不穿入地表或水下
            float camGroundY = Mathf.Max(SampleRenderGroundY(presenter, camPos.x, camPos.z), TerrainV6Const.DefaultWaterLevelY);
            Vector3 safeCamPos = new Vector3(camPos.x, Mathf.Max(camPos.y, camGroundY + 5.5f), camPos.z);

            RenderCameraToTex(cam, rt, readTex, lookAt, safeCamPos, presenter);
            string pngPath = Path.Combine(OutputDir, fileName);
            File.WriteAllBytes(pngPath, readTex.EncodeToPNG());

            Color32[] px = readTex.GetPixels32();
            int magenta = 0;
            double lumaSum = 0, rSum = 0, gSum = 0, bSum = 0;
            for (int i = 0; i < px.Length; i++)
            {
                byte r = px[i].r, g = px[i].g, b = px[i].b;
                if (r > 220 && b > 220 && g < 35) magenta++;
                rSum += r / 255.0;
                gSum += g / 255.0;
                bSum += b / 255.0;
                lumaSum += (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255.0;
            }
            double invN = 1.0 / Math.Max(1, px.Length);
            return new ShotStats
            {
                FileName = fileName,
                LookAt = lookAt,
                CamPos = safeCamPos,
                AvgLuma = (float)(lumaSum * invN),
                AvgR = (float)(rSum * invN),
                AvgG = (float)(gSum * invN),
                AvgB = (float)(bSum * invN),
                MagentaPixels = magenta,
            };
        }

        // ── 各生态标志性机位自动定位 ──

        private static void LocateSilentShaleCreekSpot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            const float tan55 = 1.428148f;
            TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.ShatteredCity, out MacroZoneV6 z);
            Vector2 bestXZ = new Vector2(z.Ax, z.Ay);
            float bestScore = -1e6f;

            for (int dz = -140; dz <= 140; dz += 10)
            {
                for (int dx = -140; dx <= 140; dx += 10)
                {
                    int wx = z.Ax + dx;
                    int wz = z.Ay + dz;
                    src.SampleSemantic(wx, wz, out byte c, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.ShatteredCity) continue;
                    int ruins = 0, water = 0, lowRelief = 0;
                    for (int oz = -16; oz <= 16; oz += 4)
                    {
                        for (int ox = -16; ox <= 16; ox += 4)
                        {
                            src.Sample(wx + ox, wz + oz, out byte nc, out _);
                            if (nc == TerrainCodeV6.Ruin) ruins++;
                            else if (nc == TerrainCodeV6.Water || nc == TerrainCodeV6.Coast) water++;
                            float h = TerrainV6ContinuousField.SampleHeight(plan, wx + ox, wz + oz);
                            if (h >= TerrainV6Const.DefaultWaterLevelY - 0.35f && h <= TerrainV6Const.DefaultWaterLevelY + 2.5f) lowRelief++;
                        }
                    }
                    // 避开核心废墟街区，优先锁定暗页岩溪网原生地貌
                    if (ruins > 6) continue;
                    float sc = math.min(water, 18) * 6.5f + math.min(lowRelief, 32) * 1.8f - ruins * 4.0f - math.abs(math.sqrt(dx * dx + dz * dz) - 85f) * 0.12f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = Mathf.Max(SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y), TerrainV6Const.DefaultWaterLevelY);
            lookAt = new Vector3(bestXZ.x, gy + 0.4f, bestXZ.y);
            camPos = lookAt + new Vector3(-24f, 24f * tan55 * 0.85f, -24f);
        }

        private static void LocatePolarIcefieldSpot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            const float tan55 = 1.428148f;
            if (!TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.PolarIcefield, out MacroZoneV6 z))
            {
                lookAt = new Vector3(400f, 2f, 400f);
                camPos = lookAt + new Vector3(-34f, 34f * tan55 * 0.82f, -34f);
                return;
            }
            // 按 #37 几何契约直接对准 (z.Ax, z.Ay) 主裂谷 + 断桥 + 偏侧地热温泉彩池
            float ang = (z.SubSeed & 0xFFu) * (Mathf.PI / 256f);
            float sa = Mathf.Sin(ang);
            float ca = Mathf.Cos(ang);
            // 沿 rz 正方向略偏移 8m，同时框入主冰川裂谷(rz=0)、跨谷断桥(rx=0)、焦橙温泉彩池(rz=+30)
            float ox = -sa * 10f;
            float oz = ca * 10f;
            float lx = z.Ax + ox;
            float lz = z.Ay + oz;
            float gy = Mathf.Max(SampleRenderGroundY(presenter, lx, lz), TerrainV6Const.DefaultWaterLevelY + 0.5f);
            lookAt = new Vector3(lx, gy + 0.8f, lz);
            // 从斜侧 55° 高机位沿裂谷轴向斜俯瞰（兼顾冰崖立体高度与深裂谷+彩池）
            Vector2 camDir = new Vector2(ca * 0.72f - sa * 0.69f, sa * 0.72f + ca * 0.69f).normalized;
            camPos = lookAt + new Vector3(camDir.x * 38f, 38f * tan55 * 0.72f, camDir.y * 38f);
        }

        private static void LocateRedRockDesertSpot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            const float tan55 = 1.428148f;
            if (!TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.RedRockDesert, out MacroZoneV6 z))
            {
                lookAt = new Vector3(-400f, 2f, -400f);
                camPos = lookAt + new Vector3(-34f, 34f * tan55 * 0.82f, -34f);
                return;
            }
            // 按 #37 几何契约直接对准 (z.Ax, z.Ay) 干涸辫状河床 + 横跨河床的断裂巨型管线(rx=0) + 两侧红岩雅丹断崖与新月沙丘
            float ang = (z.SubSeed & 0xFFu) * (Mathf.PI / 256f);
            float sa = Mathf.Sin(ang);
            float ca = Mathf.Cos(ang);
            float gy = Mathf.Max(SampleRenderGroundY(presenter, z.Ax, z.Ay), TerrainV6Const.DefaultWaterLevelY + 0.4f);
            lookAt = new Vector3(z.Ax, gy + 1.0f, z.Ay);
            Vector2 camDir = new Vector2(ca * 0.78f - sa * 0.62f, sa * 0.78f + ca * 0.62f).normalized;
            camPos = lookAt + new Vector3(camDir.x * 36f, 36f * tan55 * 0.70f, camDir.y * 36f);
        }

        private static void LocateBiome1Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.ShatteredCity, out MacroZoneV6 z);
            Vector2 bestXZ = new Vector2(z.Ax, z.Ay);
            float bestScore = -1e6f;

            for (int dz = -96; dz <= 96; dz += 8)
            {
                for (int dx = -96; dx <= 96; dx += 8)
                {
                    int wx = z.Ax + dx;
                    int wz = z.Ay + dz;
                    src.SampleSemantic(wx, wz, out byte c, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.ShatteredCity || c == TerrainCodeV6.Water) continue;

                    int ruins = 0, covers = 0, roads = 0;
                    for (int oz = -14; oz <= 14; oz += 2)
                    {
                        for (int ox = -14; ox <= 14; ox += 2)
                        {
                            src.Sample(wx + ox, wz + oz, out byte nc, out _);
                            if (nc == TerrainCodeV6.Ruin) ruins++;
                            else if (nc == TerrainCodeV6.CoverWall) covers++;
                            else if (nc == TerrainCodeV6.Road) roads++;
                        }
                    }
                    float sc = math.min(ruins, 32) * 3.0f + math.min(covers, 12) * 6.5f + math.min(roads, 16) * 1.5f - math.sqrt(dx * dx + dz * dz) * 0.08f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y);
            lookAt = new Vector3(bestXZ.x, gy + 0.5f, bestXZ.y);
            camPos = lookAt + new Vector3(-24f, 22f, -26f);
        }

        private static void LocateBiome2Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.FoundryOutpost, out MacroZoneV6 z);
            Vector2 bestXZ = new Vector2(z.Ax, z.Ay);
            float bestScore = -1e6f;

            for (int dz = -112; dz <= 112; dz += 8)
            {
                for (int dx = -112; dx <= 112; dx += 8)
                {
                    int wx = z.Ax + dx;
                    int wz = z.Ay + dz;
                    src.SampleSemantic(wx, wz, out _, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.FoundryOutpost) continue;

                    int ramps = 0, covers = 0, ores = 0, scorch = 0;
                    float hMin = 99f, hMax = -99f;
                    for (int oz = -16; oz <= 16; oz += 4)
                    {
                        for (int ox = -16; ox <= 16; ox += 4)
                        {
                            src.Sample(wx + ox, wz + oz, out byte nc, out _);
                            if (nc == TerrainCodeV6.Ramp) ramps++;
                            else if (nc == TerrainCodeV6.CoverWall) covers++;
                            else if (nc == TerrainCodeV6.OreMetal) ores++;
                            else if (nc == TerrainCodeV6.Scorched) scorch++;
                            float h = TerrainV6ContinuousField.SampleHeight(plan, wx + ox, wz + oz);
                            if (h < hMin) hMin = h;
                            if (h > hMax) hMax = h;
                        }
                    }
                    float relief = hMax - hMin;
                    float sc = math.min(ramps, 8) * 10f + math.min(covers, 10) * 7f + math.min(ores, 10) * 6f + math.min(scorch, 12) * 5.5f + math.min(relief, 4.5f) * 8f - math.sqrt(dx * dx + dz * dz) * 0.06f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y);
            lookAt = new Vector3(bestXZ.x, gy + 0.6f, bestXZ.y);
            camPos = lookAt + new Vector3(-26f, 24f, -28f);
        }

        private static void LocateBiome3Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            if (!TryFindZone(plan, MacroZoneKind.LakeBasin, BiomeIdV6.SedimentLake, out MacroZoneV6 lake))
            {
                TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.SedimentLake, out lake);
            }
            Vector2 bestXZ = new Vector2(lake.Ax + lake.Radius * 0.65f, lake.Ay);
            float bestScore = -1e6f;

            int scanR = math.clamp(lake.OuterRadius + 64, 120, 320);
            for (int dz = -scanR; dz <= scanR; dz += 12)
            {
                for (int dx = -scanR; dx <= scanR; dx += 12)
                {
                    int wx = lake.Ax + dx;
                    int wz = lake.Ay + dz;
                    src.SampleSemantic(wx, wz, out _, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.SedimentLake) continue;

                    int water = 0, saltShore = 0, acidMarsh = 0;
                    for (int oz = -20; oz <= 20; oz += 4)
                    {
                        for (int ox = -20; ox <= 20; ox += 4)
                        {
                            src.Sample(wx + ox, wz + oz, out byte nc, out _);
                            if (nc == TerrainCodeV6.Water) water++;
                            else if (nc == TerrainCodeV6.AcidMarsh) acidMarsh++;
                            float h = TerrainV6ContinuousField.SampleHeight(plan, wx + ox, wz + oz);
                            if (h >= TerrainV6Const.DefaultWaterLevelY + 0.08f && h <= TerrainV6Const.DefaultWaterLevelY + 2.0f) saltShore++;
                        }
                    }
                    if (water < 6 || saltShore < 6) continue;
                    float sc = math.min(water, 35) * 2.8f + math.min(saltShore, 35) * 3.5f + math.min(acidMarsh, 24) * 5.0f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = Mathf.Max(SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y), TerrainV6Const.DefaultWaterLevelY);
            lookAt = new Vector3(bestXZ.x, gy + 0.35f, bestXZ.y);
            camPos = lookAt + new Vector3(-28f, 24f, -30f);
        }

        private static void LocateBiome4Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.HeatDeathDatacity, out MacroZoneV6 z);
            Vector2 bestXZ = new Vector2(z.Ax, z.Ay);
            float bestScore = -1e6f;

            for (int dz = -128; dz <= 128; dz += 8)
            {
                for (int dx = -128; dx <= 128; dx += 8)
                {
                    int wx = z.Ax + dx;
                    int wz = z.Ay + dz;
                    src.SampleSemantic(wx, wz, out _, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.HeatDeathDatacity) continue;

                    int water = 0, lowCliff = 0, scorched = 0, glazed = 0, ruins = 0;
                    for (int oz = -18; oz <= 18; oz += 3)
                    {
                        for (int ox = -18; ox <= 18; ox += 3)
                        {
                            src.Sample(wx + ox, wz + oz, out byte nc, out _);
                            if (nc == TerrainCodeV6.Water) water++;
                            else if (nc == TerrainCodeV6.LowCliff) lowCliff++;
                            else if (nc == TerrainCodeV6.Scorched) scorched++;
                            else if (nc == TerrainCodeV6.Glazed) glazed++;
                            else if (nc == TerrainCodeV6.Ruin) ruins++;
                        }
                    }
                    float sc = math.min(water, 18) * 9.0f + math.min(lowCliff, 20) * 5.0f + math.min(scorched + glazed, 30) * 3.0f + math.min(ruins, 12) * 3.5f - math.sqrt(dx * dx + dz * dz) * 0.05f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = Mathf.Max(SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y), TerrainV6Const.DefaultWaterLevelY);
            lookAt = new Vector3(bestXZ.x, gy + 0.4f, bestXZ.y);
            camPos = lookAt + new Vector3(-25f, 23f, -27f);
        }

        private static void LocateBiome5Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            plan.TryGetWhiteTideReserve(out int wtX, out int wtY, out int wtR);
            Vector2 bestXZ = new Vector2(wtX, wtY);
            float bestScore = -1e6f;
            int searchR = math.clamp(wtR / 3, 24, 64);

            for (int dz = -searchR; dz <= searchR; dz += 6)
            {
                for (int dx = -searchR; dx <= searchR; dx += 6)
                {
                    int wx = wtX + dx;
                    int wz = wtY + dz;
                    ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    if (cs.WaterDepth > -0.25f || cs.RoadMask > 0.20f) continue;
                    float sc = 20f - cs.SlopeGrade * 16f - math.sqrt(dx * dx + dz * dz) * 0.15f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y);
            lookAt = new Vector3(bestXZ.x, gy + 0.3f, bestXZ.y);
            camPos = lookAt + new Vector3(-22f, 22f, -24f);
        }

        private static void LocateBiome6Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            Vector2 bestXZ = new Vector2(320f, 0f);
            float bestScore = -1e6f;

            for (int deg = 0; deg < 360; deg += 12)
            {
                float rad = deg * Mathf.Deg2Rad;
                for (int dist = 270; dist <= 460; dist += 45)
                {
                    int wx = Mathf.RoundToInt(Mathf.Cos(rad) * dist);
                    int wz = Mathf.RoundToInt(Mathf.Sin(rad) * dist);
                    src.SampleSemantic(wx, wz, out byte c, out ChunkSemanticCell sem);
                    if (sem.BiomeId != BiomeIdV6.WastelandFringe || c == TerrainCodeV6.Water) continue;

                    ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    // 避开高山雪峰（严禁拍到雪山顶），锁定海拔 0.8~6.8m 的风蚀干旱荒原台地
                    if (cs.IsOcean != 0 || cs.WaterDepth > -0.35f || cs.Height < 0.6f || cs.Height > 6.8f) continue;

                    int cx = TerrainV6Math.FloorDiv(wx, 32);
                    int cy = TerrainV6Math.FloorDiv(wz, 32);
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    int pure = 0, hiHaz = 0;
                    for (int ly = 0; ly < 32; ly += 2)
                    {
                        for (int lx = 0; lx < 32; lx += 2)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId == BiomeIdV6.WastelandFringe)
                            {
                                Color32 blend = cd.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                                if (blend.b == 0 && blend.g == 0) pure++;
                                if (cd.Hazard[idx] >= 2) hiHaz++;
                            }
                        }
                    }
                    if (pure < 240) continue;
                    float sc = pure * 0.8f + hiHaz * 0.55f + math.clamp(cs.SlopeGrade, 0.05f, 0.28f) * 35f - math.abs(cs.Height - 3.2f) * 4.0f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y);
            lookAt = new Vector3(bestXZ.x, gy + 0.5f, bestXZ.y);
            camPos = lookAt + new Vector3(-22f, 17f, -24f);
        }

        private static void LocateBiome7Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            float oceanMidDeg = 42f;
            float coastDist = 420f;
            if (TryFindZone(plan, MacroZoneKind.OceanSector, BiomeIdV6.OceanShelf, out MacroZoneV6 oc))
            {
                oceanMidDeg = (int)oc.SubSeed;
                coastDist = math.max(150f, oc.Radius);
            }

            Vector2 bestShore = new Vector2(Mathf.Cos(oceanMidDeg * Mathf.Deg2Rad), Mathf.Sin(oceanMidDeg * Mathf.Deg2Rad)) * coastDist;
            Vector2 bestOutDir = bestShore.normalized;
            float bestScore = -1e6f;

            for (float dOff = -28f; dOff <= 28f; dOff += 7f)
            {
                float rad = (oceanMidDeg + dOff) * Mathf.Deg2Rad;
                Vector2 dir = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
                float prevH = 10f;
                for (float r = math.max(100f, coastDist - 120f); r <= coastDist + 140f; r += 4f)
                {
                    Vector2 p = dir * r;
                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, p.x, p.y);
                    if (prevH > TerrainV6Const.DefaultWaterLevelY && s.Height <= TerrainV6Const.DefaultWaterLevelY)
                    {
                        // 寻找同时有沙滩缓岸 + 局部海岬陡礁的构图点
                        ContinuousTerrainSample landS = TerrainV6ContinuousField.Sample(plan, p.x - dir.x * 12f, p.y - dir.y * 12f);
                        Vector2 side = new Vector2(-dir.y, dir.x);
                        ContinuousTerrainSample headlandS = TerrainV6ContinuousField.Sample(plan, p.x + side.x * 14f - dir.x * 6f, p.y + side.y * 14f - dir.y * 6f);
                        float sc = 15f + math.clamp(headlandS.Height, 0f, 5f) * 3.5f + math.clamp(headlandS.SlopeGrade, 0f, 0.8f) * 14f - math.abs(landS.SlopeGrade - 0.14f) * 18f - math.abs(dOff) * 0.12f;
                        if (sc > bestScore)
                        {
                            bestScore = sc;
                            bestShore = p + dir * 4f;
                            bestOutDir = dir;
                        }
                        break;
                    }
                    prevH = s.Height;
                }
            }

            Vector2 sideDir = new Vector2(-bestOutDir.y, bestOutDir.x);
            lookAt = new Vector3(bestShore.x, TerrainV6Const.DefaultWaterLevelY + 0.4f, bestShore.y);
            Vector2 camXZ = -bestOutDir * 28f + sideDir * 26f;
            camPos = lookAt + new Vector3(camXZ.x, 20f, camXZ.y);
        }

        private static void LocateBiome8Spot(TerrainV6GridSource src, TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.OvergrownJungle, out MacroZoneV6 z);
            Vector2 bestXZ = new Vector2(z.Ax, z.Ay);
            float bestScore = -1e6f;

            for (int dz = -64; dz <= 64; dz += 8)
            {
                for (int dx = -64; dx <= 64; dx += 8)
                {
                    int wx = z.Ax + dx;
                    int wz = z.Ay + dz;
                    ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, wx, wz);
                    if (cs.DominantBiome != BiomeIdV6.OvergrownJungle || cs.WaterDepth > -0.25f) continue;

                    int cx = TerrainV6Math.FloorDiv(wx, 32);
                    int cy = TerrainV6Math.FloorDiv(wz, 32);
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    int lx = wx - cx * 32;
                    int ly = wz - cy * 32;
                    Color32 blend = cd.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                    byte code = cd.Terrain[ly * 32 + lx];
                    // 优先挑选带林间废墟/微林隙的纯丛林区，同时看清多层密林树冠、垂藤与潮湿苔地
                    float ruinBonus = (code == TerrainCodeV6.Ruin || cs.RoadMask > 0.15f) ? 28f : 0f;
                    float sc = blend.g * 0.5f + ruinBonus - cs.SlopeGrade * 18f - math.sqrt(dx * dx + dz * dz) * 0.15f;
                    if (sc > bestScore) { bestScore = sc; bestXZ = new Vector2(wx, wz); }
                }
            }
            float gy = SampleRenderGroundY(presenter, bestXZ.x, bestXZ.y);
            lookAt = new Vector3(bestXZ.x, gy + 1.6f, bestXZ.y);
            camPos = lookAt + new Vector3(-28f, 27f, -30f);
        }

        private static void LocatePrairieGuardSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, out Vector3 lookAt, out Vector3 camPos)
        {
            const float tan55 = 1.428148f;
            Vector3 sunToLight = -(Quaternion.Euler(18f, 142f, 0f) * Vector3.forward);
            Vector2 sunXZ = new Vector2(sunToLight.x, sunToLight.z).normalized;

            float bestScore = -1e6f;
            lookAt = new Vector3(-48f, TerrainV6Const.DefaultWaterLevelY + 0.4f, 48f);
            Vector2 camDirXZ = new Vector2(-0.707f, -0.707f);

            if (plan.Zones.IsCreated)
            {
                for (int i = 0; i < plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = plan.Zones[i];
                    if (z.Kind != MacroZoneKind.RiverChannel || z.Radius < 8) continue;
                    float mx = (z.Ax + z.Bx) * 0.5f;
                    float mz = (z.Ay + z.By) * 0.5f;
                    float distCore = Mathf.Sqrt(mx * mx + mz * mz);
                    if (distCore < 48f || distCore > 128f) continue;

                    ContinuousTerrainSample cS = TerrainV6ContinuousField.Sample(plan, mx, mz);
                    if (cS.IsOcean != 0 || !TerrainV6PrairieCluster.IsPrairieBiome(cS.DominantBiome)) continue;

                    Vector2 segDir = new Vector2(z.Bx - z.Ax, z.By - z.Ay);
                    if (segDir.sqrMagnitude < 1f) continue;
                    segDir.Normalize();
                    Vector2 perp = new Vector2(-segDir.y, segDir.x);

                    float maxBankH = -10f, minBedH = 10f, maxSunlit = 0f;
                    Vector2 sunlitBankDir = perp;
                    int waterSamples = 0;
                    for (int step = -20; step <= 20; step += 2)
                    {
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, mx + perp.x * step, mz + perp.y * step);
                        if (s.Height > maxBankH) maxBankH = s.Height;
                        if (s.Height < minBedH) minBedH = s.Height;
                        if (Mathf.Abs(step) <= 10 && s.WaterDepth > 0.08f) waterSamples++;
                        if (s.SlopeGrade > 0.50f)
                        {
                            Vector2 nXZ = new Vector2(s.Normal.x, s.Normal.z);
                            if (nXZ.sqrMagnitude > 1e-4f)
                            {
                                nXZ.Normalize();
                                float m = Mathf.Min(s.SlopeGrade, 1.3f) * (0.65f + 0.55f * Mathf.Clamp01(Vector2.Dot(nXZ, sunXZ) + 0.25f));
                                if (m > maxSunlit) { maxSunlit = m; sunlitBankDir = nXZ; }
                            }
                        }
                    }

                    float relief = maxBankH - minBedH;
                    if (relief < 2.6f || waterSamples == 0) continue;
                    float sc = Mathf.Clamp(relief, 0f, 4.6f) * 9f + maxSunlit * 18f + Mathf.Min(waterSamples, 4) * 3.2f - Mathf.Abs(distCore - 88f) * 0.10f;
                    if (sc > bestScore)
                    {
                        bestScore = sc;
                        float gy = Mathf.Max(SampleRenderGroundY(presenter, mx, mz), TerrainV6Const.DefaultWaterLevelY);
                        lookAt = new Vector3(mx, gy + 0.4f, mz);
                        camDirXZ = (sunlitBankDir * 0.78f - segDir * 0.62f).normalized;
                    }
                }
            }
            camPos = lookAt + new Vector3(camDirXZ.x * 32.0f, 32.0f * tan55, camDirXZ.y * 32.0f);
        }

        // ── 单机位 CaptureLayer=30 隔离渲染管线（防止跨机位间接绘制叠画发黑） ──

        private static void RenderCameraToTex(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, TerrainV6WorldPresenter presenter)
        {
            AssignActiveSceneToLayer(CaptureLayer);

            cam.transform.position = camPos;
            cam.transform.LookAt(lookAt);

            var shotCamGo = new GameObject($"_BiomesShotCam_{ShotCamPool.Count}");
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
            shotUacd.renderPostProcessing = true;
            shotUacd.renderShadows = true;
            shotUacd.requiresDepthOption = CameraOverrideOption.On;
            shotUacd.requiresColorOption = CameraOverrideOption.On;
            shotUacd.volumeLayerMask = ~0;

            VolumeManager.instance.Update(shotCam.transform, shotUacd.volumeLayerMask);

            SubmitBucketsOnceForShotCamera(presenter.Renderer, shotCam, CaptureLayer);
            if (_ecoPropStreamer != null)
            {
                _ecoPropStreamer.UpdateWindow(shotCam, lookAt, _ecoViewRadius, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
                _ecoPropStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            if (_grassStreamer != null)
            {
                _grassStreamer.UpdateForCamera(shotCam, lookAt, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
                _grassStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            if (_aquaticStreamer != null)
            {
                _aquaticStreamer.UpdateForCamera(shotCam, lookAt, Vector3.zero, TerrainV6Const.DefaultWaterLevelY, buildAllImmediate: true, submitImmediate: false, submitLayer: CaptureLayer);
                _aquaticStreamer.SubmitForCamera(shotCam, CaptureLayer);
            }
            shotCam.Render();

            RenderTexture prev = RenderTexture.active;
            var srgbRt = RenderTexture.GetTemporary(Width, Height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(rt, srgbRt);
            RenderTexture.active = srgbRt;
            tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            tex.Apply(false, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(srgbRt);
            shotCam.targetTexture = null;
        }

        private static void RecreateStreamers(PlanetRuntimeContext ctx, PlanetArtPack artPack, PlanetEcoPackV6 ecoPack, Vector3 originOffset)
        {
            DisposeStreamers();
            _grassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, originOffset);
            _ecoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, originOffset);
            _aquaticStreamer = new TerrainV6AquaticStreamer(ctx, artPack, ecoPack, originOffset);
        }

        private static void DisposeStreamers()
        {
            _grassStreamer?.Dispose();
            _grassStreamer = null;
            _ecoPropStreamer?.Dispose();
            _ecoPropStreamer = null;
            _aquaticStreamer?.Dispose();
            _aquaticStreamer = null;
        }

        private static bool TryFindZone(TerrainV6MacroPlan plan, MacroZoneKind kind, byte biomeId, out MacroZoneV6 found)
        {
            found = default;
            if (!plan.Zones.IsCreated) return false;
            for (int i = 0; i < plan.Zones.Length; i++)
            {
                if (plan.Zones[i].Kind == kind && plan.Zones[i].BiomeId == biomeId)
                {
                    found = plan.Zones[i];
                    return true;
                }
            }
            return false;
        }

        private static float SampleRenderGroundY(TerrainV6WorldPresenter presenter, float wx, float wz) =>
            presenter.SampleContinuousHeight(wx, wz) + presenter.Renderer.OriginOffset.y;

        private static float ComputeMeanAbsRgbDiff(Color32[] a, Color32[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0f;
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
            {
                sum += Math.Abs(a[i].r - b[i].r) + Math.Abs(a[i].g - b[i].g) + Math.Abs(a[i].b - b[i].b);
            }
            return (float)(sum / (a.Length * 3.0 * 255.0));
        }

        private static VolumeProfile CreateFallbackVolumeProfile(in TerrainEcologyParamsBlittable eco)
        {
            var vp = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = vp.Add<Tonemapping>(true);
            tm.mode.Override(TonemappingMode.ACES);
            var ca = vp.Add<ColorAdjustments>(true);
            ca.postExposure.Override(0.10f);
            ca.contrast.Override(eco.PostContrast);
            ca.saturation.Override(eco.PostSaturation);
            var bloom = vp.Add<Bloom>(true);
            bloom.threshold.Override(1.15f);
            bloom.intensity.Override(0.22f);
            bloom.scatter.Override(0.55f);
            var vig = vp.Add<Vignette>(true);
            vig.intensity.Override(0.10f);
            vig.smoothness.Override(0.45f);
            return vp;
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
            int n = t.childCount;
            for (int i = 0; i < n; i++) SetLayerRecursive(t.GetChild(i), layer);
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
            if (_cachedBucketsField == null || !(_cachedBucketsField.GetValue(renderer) is Array buckets))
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

        private static void WriteManifestJson(List<ShotStats> stats, float whiteTideDiff, int totalMagenta)
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine("{");
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"seed\": {0},", ShowcaseSeed));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"output_dir\": \"{0}\",", OutputDir));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"white_tide_reveal_diff\": {0:F5},", whiteTideDiff));
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "  \"total_magenta_pixels\": {0},", totalMagenta));
            sb.AppendLine("  \"shots\": [");
            for (int i = 0; i < stats.Count; i++)
            {
                ShotStats st = stats[i];
                string comma = i + 1 < stats.Count ? "," : string.Empty;
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "    {{\"file\": \"{0}\", \"luma\": {1:F4}, \"rgb\": [{2:F4}, {3:F4}, {4:F4}], \"magenta\": {5}, \"look\": [{6:F2}, {7:F2}, {8:F2}], \"cam\": [{9:F2}, {10:F2}, {11:F2}]}}{12}",
                    st.FileName, st.AvgLuma, st.AvgR, st.AvgG, st.AvgB, st.MagentaPixels,
                    st.LookAt.x, st.LookAt.y, st.LookAt.z, st.CamPos.x, st.CamPos.y, st.CamPos.z, comma));
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");
            File.WriteAllText(Path.Combine(OutputDir, "biomes_showcase_metrics.json"), sb.ToString(), Encoding.UTF8);
        }
    }
}
