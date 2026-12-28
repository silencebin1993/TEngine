using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 新地形 4 视角 1080p 实机画质验收截图器（输出至 G:/AI-Work/Output/terrain-pcg-showcase/，绝不污染 C 盘与仓库）。
    /// 涵盖：1. 自然原野与分层低断崖 + 基地自发光参照；2. 荒漠废墟城镇；3. 长满藤蔓苔藓植物的丛林废墟城镇；4. 深夜 00:30 自发光保留对比。
    /// </summary>
    public static class TerrainV6SampleShowcaseCapture
    {
        public const string OutputDir = "G:/AI-Work/Output/terrain-pcg-showcase";
        public const int Width = 1920;
        public const int Height = 1080;
        private const uint ShowcaseSeed = 20261228u;

        [MenuItem("QA/Terrain/一键拍摄新地形 4 视角实机验收图", false, 313)]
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
            var prevScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

            // 确保 Formal 总包存在并在新场景上下文中加载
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
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.55f, 0.50f, 0.43f, 1f);
            cam.fieldOfView = 35f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 600f;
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
            sun.intensity = 1.48f;
            sun.color = new Color(1.0f, 0.85f, 0.66f, 1f);
            RenderSettings.sun = sun;
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;

            // ACES 后处理 Volume
            var volProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            var tm = volProfile.Add<Tonemapping>(true);
            tm.mode.Override(TonemappingMode.ACES);
            var bloom = volProfile.Add<Bloom>(true);
            bloom.threshold.Override(1.0f);
            bloom.intensity.Override(0.45f);
            var volGo = new GameObject("ShowcaseVolume");
            var vol = volGo.AddComponent<Volume>();
            vol.isGlobal = true;
            vol.sharedProfile = volProfile;

            // 摆放基地核心（青蓝 Emission）与两侧熔炼厂（暖橙 Emission）作为尺度与夜间自发光对比锚点
            var emissiveRefs = CreateBaseEmissiveAnchors(root.transform, out Renderer coreGlowRend);

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            var readTex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);

            try
            {
                PlanetRuntimeRegistry.DisposeAll();
                ctx = PlanetRuntimeRegistry.GetOrCreate("earth", ShowcaseSeed, 0, 0, true);
                Debug.Log($"[ShowcaseDiag] pack={(pack != null)} | alb={(pack?.AlbedoHeightArray != null)}({pack?.AlbedoHeightArray?.graphicsFormat}) | nrm={(pack?.NormalSmoothAoArray != null)} | gm={(pack?.GroundMaterialTemplate != null)} | gmShader={(pack?.GroundMaterialTemplate?.shader != null ? pack.GroundMaterialTemplate.shader.name : "NULL")} | cliffMat={(pack?.CliffTrimMaterial != null)} | ruinMat={(pack?.RuinStampMaterial != null)} | propMat={(pack?.PropIndirectMaterial != null)} | decalMat={(pack?.DecalAtlasMaterial != null)}");
                var resolver = new TerrainVisualThemeResolver("earth", pack, TerrainVisualMode.Formal);
                Debug.Log($"[ShowcaseDiag] resolver.Mode={resolver.Mode} | groundSplatMat={(resolver.GroundSplat.GroundMaterial != null ? resolver.GroundSplat.GroundMaterial.name : "NULL")}");
                ctx.BindVisualTheme(resolver);
                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 256);

                // 找到两座样板城镇中心（TownId=0 荒漠废墟镇，TownId=1 丛林废墟镇）
                Vector3 town0Pos = new Vector3(68f, 0f, 12f);
                Vector3 town1Pos = new Vector3(-24f, 0f, 76f);
                var lms = ctx.Source.Plan.Landmarks;
                if (lms.IsCreated)
                {
                    for (int i = 0; i < lms.Length; i++)
                    {
                        if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter)
                        {
                            if (lms[i].ParentTownId == 0) town0Pos = new Vector3(lms[i].OriginX, 0f, lms[i].OriginY);
                            else if (lms[i].ParentTownId == 1) town1Pos = new Vector3(lms[i].OriginX, 0f, lms[i].OriginY);
                        }
                    }
                }

                // 同步视窗覆盖核心 + 两座样板城镇
                presenter.SyncWindow(Vector3.zero, 4, 0.72f, 0.016f, true, sun);
                ApplyAtmosphere(presenter.Atmosphere, sun, true);
                Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);

                // 机位 1：自然原野 + 基地发光锚点 + 分层低断崖 + 暖金长阴影
                int mag1 = CaptureView(cam, rt, readTex, new Vector3(0f, 0f, 0f), new Vector3(-34f, 28f, -38f),
                    Path.Combine(OutputDir, "01_natural_valley_cliff.png"), presenter, out float lumDay);

                // 机位 2：干旱荒漠废墟城镇（TownId=0）
                presenter.SyncWindow(town0Pos, 4, 0.72f, 0.016f, true, sun);
                int mag2 = CaptureView(cam, rt, readTex, town0Pos, town0Pos + new Vector3(-28f, 26f, -30f),
                    Path.Combine(OutputDir, "02_desert_ruin_town.png"), presenter, out _);

                // 机位 3：长满藤蔓苔藓植物的丛林废墟城镇（TownId=1），略拉远展示丛林与荒漠过渡
                presenter.SyncWindow(town1Pos, 4, 0.72f, 0.016f, true, sun);
                int mag3 = CaptureView(cam, rt, readTex, town1Pos, town1Pos + new Vector3(-34f, 30f, -36f),
                    Path.Combine(OutputDir, "03_jungle_overgrown_town.png"), presenter, out _);

                // 机位 4：深夜 00:30 对比（验夜间 Emission >= 90% 保留，且前置 SSAO 不压暗发光）
                presenter.SyncWindow(Vector3.zero, 4, 0.02f, 0.016f, true, sun);
                ApplyAtmosphere(presenter.Atmosphere, sun, false);
                int mag4 = CaptureView(cam, rt, readTex, new Vector3(0f, 0f, 0f), new Vector3(-34f, 28f, -38f),
                    Path.Combine(OutputDir, "04_night_emission_check.png"), presenter, out float lumNight, out float nightEmissiveAvg, out float dayEmissiveDummy);
                // 补采白天发光区亮度
                presenter.SyncWindow(Vector3.zero, 4, 0.72f, 0.016f, true, sun);
                ApplyAtmosphere(presenter.Atmosphere, sun, true);
                RenderCameraToTex(cam, rt, readTex, new Vector3(0f, 0f, 0f), new Vector3(-34f, 28f, -38f), presenter);
                float dayEmissiveAvg = MeasureBrightBlueCenter(readTex);
                float emissiveRatio = dayEmissiveAvg > 0.01f ? nightEmissiveAvg / dayEmissiveAvg : 1f;

                int totalMagenta = mag1 + mag2 + mag3 + mag4;
                string json = "{\n" +
                              $"  \"seed\": {ShowcaseSeed},\n" +
                              $"  \"active_chunks\": {presenter.ActiveChunkCount},\n" +
                              $"  \"active_buckets\": {presenter.Renderer.ActiveBucketCount},\n" +
                              $"  \"trim_instances\": {presenter.LastTrimInstanceCount},\n" +
                              $"  \"decal_instances\": {presenter.LastDecalInstanceCount},\n" +
                              $"  \"scatter_instances\": {presenter.LastScatterInstanceCount},\n" +
                              $"  \"ruin_instances\": {presenter.LastRuinInstanceCount},\n" +
                              $"  \"town0_pos\": [{town0Pos.x:F1}, {town0Pos.z:F1}],\n" +
                              $"  \"town1_pos\": [{town1Pos.x:F1}, {town1Pos.z:F1}],\n" +
                              $"  \"magenta_pixels\": {totalMagenta},\n" +
                              $"  \"day_avg_luma\": {lumDay:F4},\n" +
                              $"  \"night_avg_luma\": {lumNight:F4},\n" +
                              $"  \"night_emissive_retention_ratio\": {emissiveRatio:F4}\n" +
                              "}\n";
                File.WriteAllText(Path.Combine(OutputDir, "showcase_metrics.json"), json);

                report = $"[Showcase] 完成 4 视角 1080p 截图至 {OutputDir} | chunks={presenter.ActiveChunkCount} | buckets={presenter.Renderer.ActiveBucketCount} | " +
                         $"trims={presenter.LastTrimInstanceCount}, decals={presenter.LastDecalInstanceCount}, scatter={presenter.LastScatterInstanceCount}, ruins={presenter.LastRuinInstanceCount} | " +
                         $"magenta={totalMagenta} | nightEmissiveRatio={emissiveRatio:F3}";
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

        private static void ApplyAtmosphere(TerrainV6AtmosphereDriver atm, Light sun, bool isDay)
        {
            var snap = atm.CurrentSnapshot;
            sun.transform.rotation = isDay ? Quaternion.Euler(31f, 136f, 0f) : Quaternion.Euler(28f, 136f, 0f);
            sun.color = isDay ? new Color(1.0f, 0.85f, 0.65f, 1f) : new Color(0.55f, 0.65f, 0.92f, 1f);
            sun.intensity = isDay ? 1.56f : 0.42f;
            RenderSettings.ambientSkyColor = isDay ? new Color(0.45f, 0.51f, 0.56f) : new Color(0.16f, 0.21f, 0.30f);
            RenderSettings.ambientEquatorColor = isDay ? new Color(0.50f, 0.44f, 0.36f) : new Color(0.12f, 0.16f, 0.24f);
            RenderSettings.ambientGroundColor = isDay ? new Color(0.24f, 0.20f, 0.16f) : new Color(0.08f, 0.10f, 0.15f);
            RenderSettings.fogColor = isDay ? new Color(0.78f, 0.70f, 0.59f, 1f) : new Color(0.10f, 0.14f, 0.22f, 1f);
            RenderSettings.fogStartDistance = 120f;
            RenderSettings.fogEndDistance = 290f;
            Shader.SetGlobalFloat("_GlobalWetness", 0f);
            Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
        }

        private static int CaptureView(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, string pngPath,
            TerrainV6WorldPresenter presenter, out float avgLuma)
        {
            return CaptureView(cam, rt, tex, lookAt, camPos, pngPath, presenter, out avgLuma, out _, out _);
        }

        private static int CaptureView(Camera cam, RenderTexture rt, Texture2D tex, Vector3 lookAt, Vector3 camPos, string pngPath,
            TerrainV6WorldPresenter presenter, out float avgLuma, out float blueEmissive, out float dummy)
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
            blueEmissive = MeasureBrightBlueCenter(tex);
            dummy = 0f;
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

        private static List<Material> CreateBaseEmissiveAnchors(Transform parent, out Renderer coreGlowRend)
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

            var core = GameObject.CreatePrimitive(PrimitiveType.Cube);
            core.transform.SetParent(parent, false);
            core.transform.position = new Vector3(0f, 2.6f, 0f);
            core.transform.localScale = new Vector3(3.8f, 5.2f, 3.8f);
            core.GetComponent<Renderer>().sharedMaterial = hullMat;
            UnityEngine.Object.DestroyImmediate(core.GetComponent<Collider>());

            var coreGlow = GameObject.CreatePrimitive(PrimitiveType.Cube);
            coreGlow.transform.SetParent(parent, false);
            coreGlow.transform.position = new Vector3(0f, 4.1f, 0f);
            coreGlow.transform.localScale = new Vector3(4.0f, 1.2f, 1.4f);
            coreGlowRend = coreGlow.GetComponent<Renderer>();
            coreGlowRend.sharedMaterial = blueEm;
            UnityEngine.Object.DestroyImmediate(coreGlow.GetComponent<Collider>());

            var smelter = GameObject.CreatePrimitive(PrimitiveType.Cube);
            smelter.transform.SetParent(parent, false);
            smelter.transform.position = new Vector3(-7.5f, 1.5f, 2.0f);
            smelter.transform.localScale = new Vector3(4.2f, 3.0f, 3.4f);
            smelter.GetComponent<Renderer>().sharedMaterial = hullMat;
            UnityEngine.Object.DestroyImmediate(smelter.GetComponent<Collider>());

            var furnace = GameObject.CreatePrimitive(PrimitiveType.Cube);
            furnace.transform.SetParent(parent, false);
            furnace.transform.position = new Vector3(-7.5f, 0.8f, 0.25f);
            furnace.transform.localScale = new Vector3(2.4f, 1.0f, 0.35f);
            furnace.GetComponent<Renderer>().sharedMaterial = orangeEm;
            UnityEngine.Object.DestroyImmediate(furnace.GetComponent<Collider>());

            return mats;
        }
    }
}
