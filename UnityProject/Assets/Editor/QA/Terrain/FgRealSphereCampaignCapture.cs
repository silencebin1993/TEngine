using System;
using System.IO;
using System.Reflection;
using BinGames.Sim;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Regions;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
using GameLogic.Terrain;
using GameLogic.View;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 正式战役真 3D 球面星球多高度离屏实拍工具（图形模式 batchmode）：
    /// 启动正式战役主链（地球 PlanetArtPack + EcoPack + Volume + Sun + CampaignState(TerrainV6GridSource)
    /// + HomeValleyController + WorldPlanetView 真球 + PlanetRealSphereAtmoCloudRig），
    /// 导出 5 张 1920×1080 PNG 至 F:/Project/BinGames/production/qa/evidence/real-sphere-nav-verify/
    /// 并核查 4 个核心真球 Shader 编译健康（isSupported / Error / Warning）。
    /// </summary>
    public static class FgRealSphereCampaignCapture
    {
        private const int CaptureWidth = 1920;
        private const int CaptureHeight = 1080;
        private const int TestSeed = 20261228;
        private const string EarthArtPackPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_artpack.asset";
        private const string EarthEcoPackPath = "Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_eco_pack.asset";
        private const string EarthVolumePath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_realistic_volume.asset";
        private const string OutputDir = "F:/Project/BinGames/production/qa/evidence/real-sphere-nav-verify";

        private static readonly string[] RequiredShaders =
        {
            "BinGames/Terrain/PlanetRealSphereGroundV6",
            "BinGames/Terrain/PlanetRealSphereWaterV6",
            "BinGames/Terrain/PlanetRealSphereAtmoCloudV6",
            "BinGames/CombatInstanced",
        };

        [MenuItem("QA/Terrain/实拍正式战役真3D球面5机位", false, 326)]
        public static void CaptureMenu()
        {
            bool ok = RunCapture(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
        }

        public static void CaptureBatch()
        {
            bool ok = RunCapture(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
            if (!ok && Application.isBatchMode)
            {
                EditorApplication.Exit(1);
            }
        }

        public static bool RunCapture(out string report)
        {
            Directory.CreateDirectory(OutputDir);
            var sb = new System.Text.StringBuilder();
            bool ok = true;

            // 1. 核查 4 个核心真球 Shader 编译健康
            sb.AppendLine("[FgRealSphereCampaignCapture] Shader Health:");
            for (int i = 0; i < RequiredShaders.Length; i++)
            {
                string sn = RequiredShaders[i];
                Shader sh = Shader.Find(sn);
                if (sh == null || !sh.isSupported)
                {
                    ok = false;
                    sb.AppendLine($"  FAIL {sn}: found={sh != null}, supported={(sh != null && sh.isSupported)}");
                    continue;
                }
                int errs = 0;
                int warns = 0;
                ShaderMessage[] msgs = ShaderUtil.GetShaderMessages(sh);
                if (msgs != null)
                {
                    for (int m = 0; m < msgs.Length; m++)
                    {
                        if (msgs[m].severity == ShaderCompilerMessageSeverity.Error) errs++;
                        else if (msgs[m].severity == ShaderCompilerMessageSeverity.Warning) warns++;
                    }
                }
                if (errs > 0) ok = false;
                sb.AppendLine($"  {(errs == 0 ? "OK" : "FAIL")} {sn}: supported={sh.isSupported}, errors={errs}, warnings={warns}");
            }

            // 2. 启动正式战役主链（独立临时对象，零污染当前场景）
            GameObject camGo = null;
            GameObject sunGo = null;
            GameObject volGo = null;
            VolumeProfile volRuntime = null;
            RenderTexture rt = null;
            Texture2D tex = null;
            Light prevSun = RenderSettings.sun;
            bool prevFog = RenderSettings.fog;
            float prevFogStart = RenderSettings.fogStartDistance;
            float prevFogEnd = RenderSettings.fogEndDistance;
            Color prevFogColor = RenderSettings.fogColor;
            CampaignState origSession = CampaignSession.Current;
            int origSlot = CampaignSession.ActiveSlotIndex;
            HomeValleyController home = null;

            try
            {
                var artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(EarthArtPackPath);
                var ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(EarthEcoPackPath);
                var volAsset = AssetDatabase.LoadAssetAtPath<VolumeProfile>(EarthVolumePath);
                if (artPack == null)
                {
                    sb.AppendLine($"  WARN 未加载到 {EarthArtPackPath}，将使用白盒材质");
                }
                else
                {
                    TerrainV6CampaignBridge.BindPlanetArtPack("earth", artPack, TerrainVisualMode.Formal);
                }

                // 创建独立主相机（URP）与太阳光、写实后处理 Volume
                camGo = new GameObject("_RealSphereCaptureCam") { hideFlags = HideFlags.HideAndDontSave };
                Camera cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                cam.orthographic = false;
                cam.fieldOfView = 40f;
                cam.nearClipPlane = 0.5f;
                cam.farClipPlane = 12000f;
                cam.allowHDR = true;
                var uacd = cam.GetUniversalAdditionalCameraData();
                if (uacd != null)
                {
                    uacd.renderShadows = true;
                    uacd.renderPostProcessing = volAsset != null;
                    uacd.requiresDepthOption = CameraOverrideOption.On;
                    uacd.requiresColorOption = CameraOverrideOption.On;
                    uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                    uacd.antialiasingQuality = AntialiasingQuality.Medium;
                }

                sunGo = new GameObject("_RealSphereCaptureSun") { hideFlags = HideFlags.HideAndDontSave };
                Light sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.intensity = 1.65f;
                sun.color = new Color(1.0f, 0.96f, 0.89f, 1.0f);
                sun.shadows = LightShadows.Soft;
                sunGo.transform.rotation = Quaternion.Euler(46f, -38f, 0f);
                RenderSettings.sun = sun;

                if (volAsset != null)
                {
                    volRuntime = Object.Instantiate(volAsset);
                    volGo = new GameObject("_RealSphereCaptureVolume") { hideFlags = HideFlags.HideAndDontSave };
                    var vol = volGo.AddComponent<Volume>();
                    vol.isGlobal = true;
                    vol.priority = 50f;
                    vol.profile = volRuntime;
                }

                // 注入正式美术包与生态包到 WorldPlanetView（避免 batchmode 未启动 YooAsset）
                WorldPlanetView.SetVisible(true);
                SetPrivateStaticField(typeof(WorldPlanetView), "_earthArtPack", artPack);
                SetPrivateStaticField(typeof(WorldPlanetView), "_earthEcoPack", ecoPack);
                SetPrivateStaticField(typeof(WorldPlanetView), "_earthEcoPackOwnedByYoo", false);
                SetPrivateStaticField(typeof(WorldView), "_camera", cam);

                // 构建正式 CampaignState（GenV6 地球地形源）与家园基地
                CampaignState state = MainMenuUI.BuildNewCampaignState(
                    "real-sphere-capture",
                    TestSeed,
                    WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                    DifficultyService.Preset(DifficultyService.Standard));
                state.Grid.TerrainSourceId = TerrainV6GridSource.Id;
                CampaignSession.Set(0, state);
                GridCell core = HomeGridService.CorePivot(state);
                HomeGridService.MapFor(state);
                HomeGridService.RevealArea(state, new Vector2(core.X, core.Y), 180f);
                WorldSimulation.ResetSessionState();
                home = new HomeValleyController();
                home.Enter(false);
                home.SetObserved(true);

                // 配置 WorldPlanetView 首次 Tick（建立真球四叉树、云大气、基地与生态）
                WorldPlanetView.Tick(state, core);
                if (!WorldPlanetView.IsRealSphereActive)
                {
                    ok = false;
                    sb.AppendLine("  FAIL WorldPlanetView.IsRealSphereActive == false after Tick!");
                    report = sb.ToString();
                    return false;
                }

                PlanetSphereQuadtreeTerrain sphere = WorldPlanetView.GenV6SphereTerrain;
                float radiusM = WorldPlanetView.ActiveSphereRadiusM;
                Vector3 sphereCenterLocal = new Vector3(core.X, -radiusM, core.Y);
                float coreGroundY = WorldPlanetView.SampleGroundY(core.X, core.Y);
                sb.AppendLine($"  WorldPlanetView real sphere ready: R={radiusM:F0}m, core=({core.X},{core.Y}), coreY={coreGroundY:F2}m");

                rt = new RenderTexture(CaptureWidth, CaptureHeight, 24, RenderTextureFormat.ARGB32)
                {
                    name = "_RealSphereCaptureRT",
                    antiAliasing = 1,
                };
                rt.Create();
                tex = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGB24, false);

                // 5 组必拍机位
                CaptureShot(cam, rt, tex, sphere, state, core, sphereCenterLocal, radiusM, coreGroundY,
                    agl: 34f, pitchDeg: 58f, yawDeg: 0f, orbitBackDeg: 0f, "01_ground_34m.png", sb);
                CaptureShot(cam, rt, tex, sphere, state, core, sphereCenterLocal, radiusM, coreGroundY,
                    agl: 240f, pitchDeg: 80f, yawDeg: 0f, orbitBackDeg: 0f, "02_mid_240m.png", sb);
                CaptureShot(cam, rt, tex, sphere, state, core, sphereCenterLocal, radiusM, coreGroundY,
                    agl: 520f, pitchDeg: 84f, yawDeg: 0f, orbitBackDeg: 0f, "03_high_520m.png", sb);
                CaptureShot(cam, rt, tex, sphere, state, core, sphereCenterLocal, radiusM, coreGroundY,
                    agl: 2400f, pitchDeg: 90f, yawDeg: 0f, orbitBackDeg: 0f, "04_orbit_2400m_front.png", sb);
                CaptureShot(cam, rt, tex, sphere, state, core, sphereCenterLocal, radiusM, coreGroundY,
                    agl: 2600f, pitchDeg: 90f, yawDeg: 0f, orbitBackDeg: 140f, "05_orbit_2600m_back.png", sb);
            }
            catch (Exception e)
            {
                ok = false;
                sb.AppendLine($"  EXCEPTION: {e}");
            }
            finally
            {
                if (home != null)
                {
                    try { home.Exit(); } catch { }
                }
                WorldPlanetView.Shutdown();
                TerrainV6CampaignBridge.ClearPlanetArtPack("earth");
                HomeGridService.Invalidate();
                ViewOrigin.Reset();
                if (origSession != null) CampaignSession.Set(origSlot, origSession);
                else CampaignSession.Clear();
                SetPrivateStaticField(typeof(WorldView), "_camera", null);

                RenderSettings.sun = prevSun;
                RenderSettings.fog = prevFog;
                RenderSettings.fogStartDistance = prevFogStart;
                RenderSettings.fogEndDistance = prevFogEnd;
                RenderSettings.fogColor = prevFogColor;

                if (tex != null) Object.DestroyImmediate(tex);
                if (rt != null)
                {
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
                if (volRuntime != null) Object.DestroyImmediate(volRuntime);
                if (volGo != null) Object.DestroyImmediate(volGo);
                if (sunGo != null) Object.DestroyImmediate(sunGo);
                if (camGo != null) Object.DestroyImmediate(camGo);
            }

            report = sb.ToString();
            return ok;
        }

        private static void CaptureShot(
            Camera cam,
            RenderTexture rt,
            Texture2D tex,
            PlanetSphereQuadtreeTerrain sphere,
            CampaignState state,
            GridCell core,
            Vector3 sphereCenterLocal,
            float radiusM,
            float coreGroundY,
            float agl,
            float pitchDeg,
            float yawDeg,
            float orbitBackDeg,
            string fileName,
            System.Text.StringBuilder sb)
        {
            Vector3 viewOrigin = ViewOrigin.ToView(Vector3.zero);
            Vector3 sphereCenterView = sphereCenterLocal + viewOrigin;

            if (orbitBackDeg > 0.01f || agl >= 1000f)
            {
                Quaternion rotOrbit = Quaternion.AngleAxis(orbitBackDeg, Vector3.right);
                Vector3 upDir = (rotOrbit * Vector3.up).normalized;
                Vector3 lookUp = (rotOrbit * Vector3.forward).normalized;
                cam.transform.position = sphereCenterView + upDir * (radiusM + agl);
                cam.transform.rotation = Quaternion.LookRotation(-upDir, lookUp);
                cam.fieldOfView = 45f;
                cam.nearClipPlane = Mathf.Lerp(0.35f, 8.0f, Mathf.Clamp01((agl - 30f) / 1500f));
                cam.farClipPlane = Mathf.Clamp(agl + radiusM * 2.6f + 1600f, 2000f, 12000f);
            }
            else
            {
                float rad = pitchDeg * Mathf.Deg2Rad;
                float dist = agl / Mathf.Max(0.25f, Mathf.Sin(rad));
                Quaternion rot = Quaternion.Euler(pitchDeg, yawDeg, 0f);
                Vector3 focusLocal = new Vector3(core.X, coreGroundY, core.Y);
                cam.transform.position = focusLocal + viewOrigin - (rot * Vector3.forward) * dist;
                cam.transform.rotation = rot;
                cam.fieldOfView = agl < 60f ? 36f : 42f;
                cam.nearClipPlane = Mathf.Lerp(0.35f, 8.0f, Mathf.Clamp01((agl - 30f) / 1500f));
                cam.farClipPlane = Mathf.Clamp(agl + radiusM * 2.6f + 1600f, 2000f, 12000f);
            }

            WorldPlanetView.Tick(state, core);
            sphere?.StepConvergenceForProbe(cam, 1.0f, 28);
            WorldPlanetView.Tick(state, core);

            cam.targetTexture = rt;
            cam.Render();
            cam.targetTexture = null;

            RenderTexture prevActive = RenderTexture.active;
            RenderTexture.active = rt;
            tex.ReadPixels(new Rect(0, 0, CaptureWidth, CaptureHeight), 0, 0);
            tex.Apply();
            RenderTexture.active = prevActive;

            string outPath = Path.Combine(OutputDir, fileName);
            File.WriteAllBytes(outPath, tex.EncodeToPNG());
            sb.AppendLine($"  SHOT {fileName}: agl={agl:F0}m, backDeg={orbitBackDeg:F0}, leaves={sphere?.ActiveLeafCount ?? 0}, vis={sphere?.VisibleLeafCount ?? 0}, culled={sphere?.HorizonCulledLeafCount ?? 0}, path={outPath}");
        }

        private static void SetPrivateStaticField(Type type, string fieldName, object value)
        {
            FieldInfo fi = type.GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi != null) fi.SetValue(null, value);
        }
    }
}
