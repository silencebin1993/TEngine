using System;
using System.IO;
using BinGames.Editor.TerrainVisual;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using UnityEngine.SceneManagement;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 新地形自由飞图验收场景（TerrainLab.unity）一键重建与离屏实拍验证工具。
    /// 严禁修改 EditorBuildSettings.scenes，保证正式主游戏打包不受影响。
    /// </summary>
    public static class TerrainV6LabSceneBuilder
    {
        public const string ScenePath = "Assets/GameRes/Raw/TerrainLab/Scenes/TerrainLab.unity";
        public const string VerifyOutputDir = "G:/AI-Work/Output/terrain-pcg-showcase";
        private const int VerifyWidth = 1600;
        private const int VerifyHeight = 900;

        [MenuItem("QA/Terrain/重建新地形自由验收场景 (TerrainLab)", false, 314)]
        public static void RebuildFromMenu()
        {
            bool ok = RebuildScene(out string summary);
            Debug.Log(summary);
            if (!ok) EditorUtility.DisplayDialog("重建失败", summary, "确定");
            else EditorUtility.DisplayDialog("重建完成", summary + "\n\n打开 TerrainLab.unity 点播放即可自由飞图验收。", "确定");
        }

        /// <summary>无头批处理入口：重建 TerrainLab.unity 并重新打开磁盘场景实拍 2 张验收图。</summary>
        public static void RebuildAndVerifyBatch()
        {
            if (!RebuildScene(out string buildSummary))
            {
                Debug.LogError(buildSummary);
                EditorApplication.Exit(1);
                return;
            }
            Debug.Log(buildSummary);

            if (!VerifySavedScene(out string verifyReport))
            {
                Debug.LogError(verifyReport);
                EditorApplication.Exit(1);
                return;
            }
            Debug.Log(verifyReport);
        }

        public static bool RebuildScene(out string summary)
        {
            // 先确保正式美术总包已存在，再新建空场景并在新场景上下文中重新加载资产引用（防 NewScene 销毁 SO）
            PlanetArtPack preCheck = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(TerrainEarthArtPackBuilder.ArtPackPath);
            if (preCheck == null)
            {
                if (!TerrainEarthArtPackBuilder.Build(out string packMsg))
                {
                    summary = $"[TerrainLabBuilder] 打包 PlanetArtPack 失败: {packMsg}";
                    return false;
                }
            }

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            PlanetArtPack pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(TerrainEarthArtPackBuilder.ArtPackPath);
            if (pack == null)
            {
                summary = $"[TerrainLabBuilder] 新建场景后加载 PlanetArtPack 失败: {TerrainEarthArtPackBuilder.ArtPackPath}";
                return false;
            }

            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.45f, 0.51f, 0.56f);
            RenderSettings.ambientEquatorColor = new Color(0.50f, 0.44f, 0.36f);
            RenderSettings.ambientGroundColor = new Color(0.24f, 0.20f, 0.16f);
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = new Color(0.78f, 0.70f, 0.59f, 1f);
            RenderSettings.fogStartDistance = 120f;
            RenderSettings.fogEndDistance = 295f;

            var sunGo = new GameObject("下午日光");
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = new Color(1.0f, 0.85f, 0.65f, 1f);
            sun.intensity = 1.56f;
            sun.shadows = LightShadows.Soft;
            sun.shadowStrength = 0.78f;
            sun.shadowBias = 0.03f;
            sun.shadowNormalBias = 0.35f;
            sunGo.transform.rotation = Quaternion.Euler(31f, 136f, 0f);
            RenderSettings.sun = sun;

            var camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            var cam = camGo.AddComponent<Camera>();
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = RenderSettings.fogColor;
            cam.fieldOfView = 40f;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 650f;
            var uacd = cam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            camGo.transform.position = new Vector3(-34f, 28f, -38f);
            camGo.transform.LookAt(Vector3.zero);

            var viewer = camGo.AddComponent<TerrainV6LabViewer>();
            viewer.EarthArtPack = pack;
            viewer.SunLight = sun;
            viewer.InitialSeed = 20261228;
            viewer.ViewRadiusChunks = 4;

            Directory.CreateDirectory(Path.GetDirectoryName(ScenePath));
            bool saved = EditorSceneManager.SaveScene(scene, ScenePath);
            if (!saved)
            {
                summary = $"[TerrainLabBuilder] 保存场景失败: {ScenePath}";
                return false;
            }

            summary = $"[TerrainLabBuilder] 已重建 {ScenePath} | ArtPack={pack.name} | Seed={viewer.InitialSeed} | ViewRadius={viewer.ViewRadiusChunks}";
            return true;
        }

        public static bool VerifySavedScene(out string report)
        {
            Directory.CreateDirectory(VerifyOutputDir);
            Scene opened = EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
            if (!opened.IsValid())
            {
                report = $"[TerrainLabVerify] 打开场景失败: {ScenePath}";
                return false;
            }

            int missingScripts = 0;
            foreach (GameObject root in opened.GetRootGameObjects())
            {
                foreach (Transform tr in root.GetComponentsInChildren<Transform>(true))
                {
                    missingScripts += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(tr.gameObject);
                }
            }
            if (missingScripts > 0)
            {
                report = $"[TerrainLabVerify] 检测到 Missing Script 数量={missingScripts}";
                return false;
            }

            Camera cam = Camera.main;
            TerrainV6LabViewer viewer = UnityEngine.Object.FindFirstObjectByType<TerrainV6LabViewer>();
            if (cam == null || viewer == null || viewer.EarthArtPack == null || viewer.SunLight == null)
            {
                report = $"[TerrainLabVerify] 关键绑定缺失: cam={cam != null}, viewer={viewer != null}, pack={viewer?.EarthArtPack != null}, sun={viewer?.SunLight != null}";
                return false;
            }

            var rt = new RenderTexture(VerifyWidth, VerifyHeight, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
            var readTex = new Texture2D(VerifyWidth, VerifyHeight, TextureFormat.RGBA32, false);
            try
            {
                viewer.InitializeForPreview();

                viewer.FocusPreset(0);
                int magStart = CaptureView(cam, rt, readTex, viewer, Path.Combine(VerifyOutputDir, "terrainlab_verify_start.png"));

                viewer.FocusPreset(2);
                int magJungle = CaptureView(cam, rt, readTex, viewer, Path.Combine(VerifyOutputDir, "terrainlab_verify_jungle.png"));

                viewer.FocusPreset(3);
                int magLake = CaptureView(cam, rt, readTex, viewer, Path.Combine(VerifyOutputDir, "terrainlab_verify_lake_road.png"));

                int totalMag = magStart + magJungle + magLake;
                bool ok = totalMag == 0
                          && viewer.ActiveChunkCount >= 49
                          && viewer.ActiveBucketCount >= 12
                          && viewer.TrimCount > 0
                          && viewer.RuinCount > 0
                          && viewer.DecalCount > 0
                          && viewer.ScatterCount > 0;

                report = $"[TerrainLabVerify] pass={ok} | missingScripts={missingScripts} | chunks={viewer.ActiveChunkCount} | buckets={viewer.ActiveBucketCount} | " +
                         $"trims={viewer.TrimCount}, ruins={viewer.RuinCount}, decals={viewer.DecalCount}, scatter={viewer.ScatterCount} | " +
                         $"magentaStart={magStart}, magentaJungle={magJungle}, magentaLake={magLake} | town0={viewer.Town0Pos}, town1={viewer.Town1Pos}";
                return ok;
            }
            finally
            {
                viewer.DisposeRuntime();
                cam.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(rt);
                UnityEngine.Object.DestroyImmediate(readTex);
            }
        }

        private static int CaptureView(Camera cam, RenderTexture rt, Texture2D tex, TerrainV6LabViewer viewer, string pngPath)
        {
            cam.targetTexture = rt;
            Action<ScriptableRenderContext, Camera> onBeginCam = (sCtx, c) =>
            {
                if (c == cam) viewer.SubmitIndirectForCamera(cam);
            };
            RenderPipelineManager.beginCameraRendering += onBeginCam;
            try
            {
                viewer.SubmitIndirectForCamera(cam);
                cam.Render();
            }
            finally
            {
                RenderPipelineManager.beginCameraRendering -= onBeginCam;
            }

            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, VerifyWidth, VerifyHeight), 0, 0);
            tex.Apply(false, false);
            RenderTexture.active = prev;
            cam.targetTexture = null;

            File.WriteAllBytes(pngPath, tex.EncodeToPNG());
            Color32[] px = tex.GetPixels32();
            int magenta = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i].r > 220 && px[i].b > 220 && px[i].g < 35) magenta++;
            }
            return magenta;
        }
    }
}
