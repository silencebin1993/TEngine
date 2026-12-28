// PL-ART-01 / M2 离屏对比拍图（home / city / foundry 的 pl.art off/on 成对渲染 + 品红/黑块检测），无 [MenuItem]。
using System;
using System.Collections.Generic;
using System.IO;
using BinGames.Presentation;
using GameLogic.Campaign;
using GameLogic.View;
using GameLogic.View.Presentation.Art;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class ArtIntegrationCapture
    {
        public const int Width = 1280;
        public const int Height = 720;
        public const float MagentaMaxRatio = 0.005f; // < 0.5%

        [Serializable]
        private sealed class ShotReport
        {
            public string site;
            public string state;
            public string file;
            public float magentaRatio;
            public float blackRatio;
            public int dressedCount;
            public int activeArtCount;
            public int fallbackCount;
            public bool passed;
            public string error;
        }

        [Serializable]
        private sealed class CaptureReport
        {
            public string device;
            public string colorSpace;
            public int width;
            public int height;
            public int passed;
            public int failed;
            public List<ShotReport> shots = new List<ShotReport>();
        }

        private sealed class StageSpec
        {
            public string SiteKey;
            public Color GroundColor;
            public (string Kind, string ContentId, Vector3 Pos, Vector3 Scale)[] Entities;
            public int[] ScarKinds;
        }

        private static readonly StageSpec[] Stages =
        {
            new StageSpec
            {
                SiteKey = "home",
                GroundColor = new Color(0.28f, 0.30f, 0.27f),
                Entities = new[]
                {
                    ("building", "reclamation_core", new Vector3(0f, 1.5f, 0f), new Vector3(4f, 3f, 4f)),
                    ("building", "generator", new Vector3(-6f, 1.25f, 2f), new Vector3(3f, 2.5f, 3f)),
                    ("building", "parts_workshop", new Vector3(6f, 1.25f, 2f), new Vector3(3.5f, 2.5f, 3f)),
                    ("turret", "turret_light", new Vector3(0f, 0.5f, 6f), Vector3.one),
                    ("chassis", "chassis_wheel", new Vector3(-3.5f, 1f, -4.5f), Vector3.one),
                    ("chassis", "chassis_track", new Vector3(3.5f, 1f, -4.5f), Vector3.one),
                },
                ScarKinds = new[] { 2, 3, 4 },
            },
            new StageSpec
            {
                SiteKey = "city",
                GroundColor = new Color(0.24f, 0.25f, 0.28f),
                Entities = new[]
                {
                    ("enemy", "enemy_scout", new Vector3(-5f, 1f, 3f), Vector3.one),
                    ("enemy", "enemy_jammer", new Vector3(0f, 1f, 4.5f), Vector3.one),
                    ("enemy", "enemy_prism", new Vector3(5f, 1f, 3f), Vector3.one),
                    ("chassis", "chassis_hover", new Vector3(-2.5f, 1f, -4f), Vector3.one),
                    ("chassis", "chassis_legged", new Vector3(3f, 1f, -4f), Vector3.one),
                },
                ScarKinds = new[] { 2, 3 },
            },
            new StageSpec
            {
                SiteKey = "foundry",
                GroundColor = new Color(0.30f, 0.22f, 0.19f),
                Entities = new[]
                {
                    ("boss", "enemy_core_boss", new Vector3(0f, 1f, 4f), Vector3.one),
                    ("boss", "enemy_core_node", new Vector3(-5.5f, 1f, 2f), Vector3.one),
                    ("enemy", "enemy_core_node", new Vector3(5.5f, 1f, 2f), Vector3.one),
                    ("chassis", "chassis_track", new Vector3(-3f, 1f, -4.5f), Vector3.one),
                    ("turret", "turret_heavy", new Vector3(3f, 0.5f, -4.5f), Vector3.one),
                },
                ScarKinds = new[] { 2, 4 },
            },
        };

        public static void CaptureM2CompareFromCommandLine()
        {
            string outDir = "f:/Project/BinGames/production/qa/evidence/art_integration_m2";
            Directory.CreateDirectory(outDir);

            var report = new CaptureReport
            {
                device = $"{SystemInfo.graphicsDeviceName} ({SystemInfo.graphicsDeviceType})",
                colorSpace = QualitySettings.activeColorSpace.ToString(),
                width = Width,
                height = Height,
            };

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                Debug.LogError("[ArtIntegrationCapture] 需要移除 -nographics（无图形设备无法离屏渲染）");
                report.failed = 1;
                File.WriteAllText(Path.Combine(outDir, "report.json"), JsonUtility.ToJson(report, true));
                if (Application.isBatchMode) EditorApplication.Exit(1);
                return;
            }

            bool savedHost = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.HostId);
            bool savedArt = PresentationFeatureRegistry.IsOn(PresentationFeatureRegistry.ArtId);
            var source = new EditorArtAssetSource();
            ArtContentMap map = null;
            try
            {
                string mapPath = "Assets/GameRes/Raw/Configs/ArtBinding/art_content_map.json";
                if (File.Exists(mapPath))
                {
                    map = ArtContentMap.LoadFromJson(File.ReadAllText(mapPath), out _, out _);
                }

                ArtViewFactory.SetAssetSource(source);
                if (map != null && map.IsValid) ArtViewFactory.SetContentMap(map);

                foreach (StageSpec stage in Stages)
                {
                    foreach (bool artOn in new[] { false, true })
                    {
                        ShotReport shot = CaptureOne(stage, artOn, outDir, map);
                        report.shots.Add(shot);
                        if (shot.passed) report.passed++;
                        else report.failed++;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ArtIntegrationCapture] 未预期异常: {ex}");
                report.failed++;
            }
            finally
            {
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                ArtViewFactory.ResetOverrides();
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, savedHost);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, savedArt);
            }

            File.WriteAllText(Path.Combine(outDir, "report.json"), JsonUtility.ToJson(report, true));
            Debug.Log($"[ArtIntegrationCapture] 完成：passed={report.passed}, failed={report.failed}, out={outDir}");
            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.failed == 0 ? 0 : 1);
            }
        }

        private static ShotReport CaptureOne(StageSpec stage, bool artOn, string outDir, ArtContentMap map)
        {
            string state = artOn ? "on" : "off";
            string fileName = $"{stage.SiteKey}_{state}.png";
            var shot = new ShotReport { site = stage.SiteKey, state = state, file = fileName };

            RenderTexture rt = null;
            Texture2D tex = null;
            var created = new List<GameObject>();
            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.HostId, true);
                PresentationFeatureRegistry.Set(PresentationFeatureRegistry.ArtId, artOn);
                ArtViewFactory.ClearDiagnostics();

                // 灯光（主光 + 柔和补光）
                var sunGo = new GameObject("Sun");
                var sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.intensity = 1.6f;
                sun.color = new Color(1f, 0.96f, 0.9f);
                sunGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
                sun.shadows = LightShadows.Soft;
                created.Add(sunGo);

                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.36f, 0.40f, 0.46f);

                // 地面
                var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.name = "Ground";
                ground.transform.localScale = new Vector3(4f, 1f, 4f);
                ground.GetComponent<MeshRenderer>().sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, stage.GroundColor);
                created.Add(ground);

                // 55° 俯视正交相机
                var camGo = new GameObject("CaptureCamera");
                var cam = camGo.AddComponent<Camera>();
                cam.orthographic = true;
                cam.orthographicSize = 8.5f;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 100f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.14f, 0.16f, 0.20f);
                cam.transform.rotation = Quaternion.Euler(55f, 0f, 0f);
                cam.transform.position = new Vector3(0f, 0f, 0f) - cam.transform.forward * 24f;
                created.Add(camGo);

                // 构建实体并驱动真实 ArtViewFactory / PresentationArt
                foreach (var (kind, contentId, pos, scale) in stage.Entities)
                {
                    GameObject go;
                    ArtAnchorLayout layout;
                    if (kind == "building")
                    {
                        go = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        go.GetComponent<MeshRenderer>().sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.55f, 0.62f, 0.68f));
                        layout = ArtAnchorLayout.BuildingCube;
                    }
                    else if (kind == "turret")
                    {
                        go = new GameObject($"Turret_{contentId}");
                        GameObject dome = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                        dome.transform.SetParent(go.transform, false);
                        dome.transform.localScale = new Vector3(0.9f, 0.25f, 0.9f);
                        dome.GetComponent<MeshRenderer>().sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.52f, 0.58f, 0.64f));
                        GameObject barrel = GameObject.CreatePrimitive(PrimitiveType.Cube);
                        barrel.transform.SetParent(go.transform, false);
                        barrel.transform.localPosition = new Vector3(0f, 0.1f, 0.6f);
                        barrel.transform.localScale = new Vector3(0.18f, 0.18f, 0.9f);
                        barrel.GetComponent<MeshRenderer>().sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, new Color(0.32f, 0.36f, 0.40f));
                        layout = ArtAnchorLayout.TurretHead;
                    }
                    else
                    {
                        go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                        Color placeholderCol = kind == "enemy" || kind == "boss"
                            ? new Color(0.75f, 0.30f, 0.28f)
                            : new Color(0.35f, 0.62f, 0.78f);
                        go.GetComponent<MeshRenderer>().sharedMaterial = PresentationMaterials.Get(PresentationMaterialUse.Lit, placeholderCol);
                        layout = ArtAnchorLayout.UnitCapsule;
                    }

                    go.name = $"{kind}_{contentId}";
                    go.transform.position = pos;
                    go.transform.localScale = scale;
                    created.Add(go);

                    if (artOn)
                    {
                        shot.dressedCount++;
                        string weaponId = contentId == "turret_light" || contentId == "turret_heavy" ? "comp_gun" : null;
                        ArtInstanceHandle h = ArtViewFactory.DressAsync(go, kind, contentId, layout, weaponId).GetAwaiter().GetResult();
                        if (h != null && h.HasActiveArt) shot.activeArtCount++;
                        else shot.fallbackCount++;
                    }
                }

                // 战痕无缝地面贴图（仅 pl.art 开时）
                if (artOn && stage.ScarKinds != null && stage.ScarKinds.Length > 0)
                {
                    var scars = new List<GroundMarkRecord>();
                    for (int i = 0; i < stage.ScarKinds.Length; i++)
                    {
                        string scarKind = GroundScarVisuals.ScarKindOf(stage.ScarKinds[i]);
                        if (scarKind != null)
                        {
                            PresentationArt.PreloadGroundScarTextureAsync(scarKind).GetAwaiter().GetResult();
                            scars.Add(new GroundMarkRecord
                            {
                                Kind = stage.ScarKinds[i],
                                X = (i - (stage.ScarKinds.Length - 1) * 0.5f) * 5.2f,
                                Y = -1.2f,
                                Radius = 1.6f,
                            });
                        }
                    }
                    GroundScarVisuals.SyncRecords(scars);
                }

                rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32) { antiAliasing = 1 };
                tex = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
                cam.targetTexture = rt;
                cam.aspect = (float)Width / Height;
                for (int w = 0; w < 3; w++)
                {
                    cam.Render();
                }

                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
                tex.Apply();
                RenderTexture.active = prev;

                Color32[] pixels = tex.GetPixels32();
                int magenta = 0;
                int black = 0;
                for (int i = 0; i < pixels.Length; i++)
                {
                    Color32 p = pixels[i];
                    if (p.r > 200 && p.b > 200 && p.g < 60) magenta++;
                    if (p.r < 6 && p.g < 6 && p.b < 6) black++;
                }

                shot.magentaRatio = (float)magenta / pixels.Length;
                shot.blackRatio = (float)black / pixels.Length;
                File.WriteAllBytes(Path.Combine(outDir, fileName), tex.EncodeToPNG());

                shot.passed = shot.magentaRatio < MagentaMaxRatio && (!artOn || shot.activeArtCount > 0);
                if (!shot.passed)
                {
                    shot.error = $"magenta={shot.magentaRatio:P3}, active={shot.activeArtCount}, fallback={shot.fallbackCount}";
                }
            }
            catch (Exception ex)
            {
                shot.passed = false;
                shot.error = ex.Message;
            }
            finally
            {
                ArtViewFactory.ClearAll();
                GroundScarVisuals.Clear();
                PresentationArt.ReleaseGroundScarTextures();
                foreach (GameObject g in created)
                {
                    if (g != null) Object.DestroyImmediate(g);
                }
                if (rt != null)
                {
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
                if (tex != null)
                {
                    Object.DestroyImmediate(tex);
                }
            }

            return shot;
        }
    }
}
