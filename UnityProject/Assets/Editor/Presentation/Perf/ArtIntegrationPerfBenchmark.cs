// M6 Large-scale URP rendering performance benchmark (120 formal multi-part mechs + 800 formal buildings).
// Pure command-line entry via -executeMethod; intentionally has no menu item attribute.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BinGames.Presentation;
using GameLogic.View.Presentation.Vehicle;
using Unity.Profiling;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace GameLogic.EditorTools
{
    public static class ArtIntegrationPerfBenchmark
    {
        public const int ScreenWidth = 1280;
        public const int ScreenHeight = 720;
        public const float CameraPitchDeg = 55f;
        public const float CameraOrthoSize = 78f;
        public const int WarmupFrames = 5;
        public const int MeasuredFrames = 30;
        public const int TargetMechsPerType = 30;
        public const int TargetBuildingCount = 800;
        public const int MaxInstancesPerBatch = 1023;
        public const double FrameBudgetMs60Fps = 16.67;

        public const string EvidenceDir = "f:/Project/BinGames/production/qa/evidence/art_integration_m6";
        public const string ScreenshotPath = "f:/Project/BinGames/production/qa/evidence/art_integration_m6/perf_120mech_800bld.png";
        public const string PrimaryReportPath = "f:/Project/BinGames/production/qa/evidence/art_integration_m6/perf_120mech_800bld_report.json";
        public const string TempReportPath = "G:/AI-Work/Temp/art_integration/m6_perf.json";

        private const string WheeledPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_wheeled_base/mch_player_wheeled_base.prefab";
        private const string TrackedPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_tracked_base/mch_player_tracked_base.prefab";
        private const string HoverPrefabPath = "Assets/GameRes/Raw/Actor/Machine/mch_player_hover_base/mch_player_hover_base.prefab";
        private const string BuildingSearchFolder = "Assets/GameRes/Raw/Actor/Building";

        private const int BuildingCols = 40;
        private const int BuildingRowsPerBand = 10;
        private const float BuildingSpacingX = 6.0f;
        private const float BuildingSpacingZ = 6.0f;
        private const float BandGapInnerZ = 18.0f;
        private const int MechCols = 30;
        private const float MechSpacingX = 6.0f;
        private const float MechRowSpacingZ = 6.0f;

        [Serializable]
        private sealed class MechCountsByType
        {
            public int wheeled;
            public int tracked;
            public int hover;
            public int leggedVat;
        }

        [Serializable]
        private sealed class SceneGeometrySummary
        {
            public int rendererCount;
            public long totalTriangles;
            public long totalVertices;
            public int uniqueMeshCount;
            public int uniqueMaterialCount;
            public int instancingEnabledMaterialCount;
            public int instancingDisabledMaterialCount;
        }

        [Serializable]
        private sealed class InstancedComparisonReport
        {
            public bool supported;
            public string note;
            public int batchCallsPerFrame;
            public int totalInstancesSubmitted;
            public int materialsRequiringTempInstancingClone;
            public double avgMs;
            public double p50Ms;
            public double p95Ms;
            public double minMs;
            public double maxMs;
            public double estimatedFps;
            public double speedupRatio;
            public int drawCalls;
            public int batches;
            public int setPassCalls;
            public int triangles;
            public int vertices;
            public List<double> frameTimesMs = new List<double>();
        }

        [Serializable]
        private sealed class PerfReport
        {
            public string schemaVersion = "1.0";
            public string timestampUtc;
            public string unityVersion;
            public string renderPipeline;
            public string colorSpace;
            public string gpuVendor;
            public string gpuDeviceName;
            public string graphicsDeviceType;
            public int screenWidth;
            public int screenHeight;
            public float cameraPitchDeg;
            public float orthographicSize;
            public int warmupFrames;
            public int measuredFrames;
            public int actualMechCount;
            public MechCountsByType actualMechCountsByType = new MechCountsByType();
            public int actualBuildingCount;
            public int uniqueBuildingPrefabCount;
            public double avgMs;
            public double p50Ms;
            public double p95Ms;
            public double minMs;
            public double maxMs;
            public double estimatedFps;
            public List<double> frameTimesMs = new List<double>();
            public int drawCalls;
            public int batches;
            public int setPassCalls;
            public int triangles;
            public int vertices;
            public long profilerDrawCalls;
            public long profilerBatches;
            public long profilerSetPassCalls;
            public string statsNote;
            public double totalAllocatedMemoryMB;
            public double monoUsedMemoryMB;
            public double totalReservedMemoryMB;
            public SceneGeometrySummary sceneGeometry = new SceneGeometrySummary();
            public string screenshotPath;
            public float magentaRatio;
            public float blackRatio;
            public InstancedComparisonReport instancedComparison = new InstancedComparisonReport();
            public List<string> warnings = new List<string>();
            public List<string> errors = new List<string>();
            public bool passed;
        }

        private readonly struct BatchKey : IEquatable<BatchKey>
        {
            public readonly Mesh Mesh;
            public readonly int SubmeshIndex;
            public readonly Material Material;

            public BatchKey(Mesh mesh, int submeshIndex, Material material)
            {
                Mesh = mesh;
                SubmeshIndex = submeshIndex;
                Material = material;
            }

            public bool Equals(BatchKey other)
            {
                return ReferenceEquals(Mesh, other.Mesh)
                    && SubmeshIndex == other.SubmeshIndex
                    && ReferenceEquals(Material, other.Material);
            }

            public override bool Equals(object obj)
            {
                return obj is BatchKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = Mesh != null ? Mesh.GetHashCode() : 0;
                    h = (h * 397) ^ SubmeshIndex;
                    h = (h * 397) ^ (Material != null ? Material.GetHashCode() : 0);
                    return h;
                }
            }
        }

        private sealed class InstancedBatchChunk
        {
            public Mesh Mesh;
            public int SubmeshIndex;
            public Material Material;
            public Matrix4x4[] Matrices;
            public MaterialPropertyBlock PropertyBlock;
        }

        private sealed class BatchBuilder
        {
            public Mesh Mesh;
            public int SubmeshIndex;
            public Material SourceMaterial;
            public readonly List<Matrix4x4> Matrices = new List<Matrix4x4>();
            public bool HasVatProps;
            public readonly List<float> VatPhases = new List<float>();
            public readonly List<float> VatSpeeds = new List<float>();
        }

        public static void RunFromCommandLine()
        {
            EnsureParentDir(PrimaryReportPath);
            EnsureParentDir(TempReportPath);
            EnsureParentDir(ScreenshotPath);

            var report = new PerfReport
            {
                timestampUtc = DateTime.UtcNow.ToString("o"),
                unityVersion = Application.unityVersion,
                renderPipeline = GraphicsSettings.currentRenderPipeline != null
                    ? GraphicsSettings.currentRenderPipeline.GetType().Name
                    : "BuiltIn",
                colorSpace = QualitySettings.activeColorSpace.ToString(),
                gpuVendor = SystemInfo.graphicsDeviceVendor,
                gpuDeviceName = SystemInfo.graphicsDeviceName,
                graphicsDeviceType = SystemInfo.graphicsDeviceType.ToString(),
                screenWidth = ScreenWidth,
                screenHeight = ScreenHeight,
                cameraPitchDeg = CameraPitchDeg,
                orthographicSize = CameraOrthoSize,
                warmupFrames = WarmupFrames,
                measuredFrames = MeasuredFrames,
                screenshotPath = ScreenshotPath,
            };

            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
            {
                report.errors.Add("GraphicsDeviceType is Null. Remove -nographics to run offscreen URP benchmark.");
                report.passed = false;
                WriteReports(report);
                Debug.LogError("[ArtIntegrationPerfBenchmark] GraphicsDeviceType is Null. Remove -nographics.");
                if (Application.isBatchMode) EditorApplication.Exit(1);
                return;
            }

            var createdObjects = new List<GameObject>();
            var actorRoots = new List<GameObject>();
            var vatRenderers = new HashSet<Renderer>();
            var vatMeta = new Dictionary<Renderer, Vector2>();
            var tempMaterials = new List<Material>();
            RenderTexture rt = null;
            Texture2D readbackTex = null;
            ProfilerRecorder drawRecorder = default;
            ProfilerRecorder batchRecorder = default;
            ProfilerRecorder setPassRecorder = default;

            try
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

                // Create offscreen targets only AFTER NewScene and mark DontSave.
                rt = new RenderTexture(ScreenWidth, ScreenHeight, 24, RenderTextureFormat.ARGB32)
                {
                    name = "M6PerfRT",
                    antiAliasing = 1,
                    hideFlags = HideFlags.DontSave,
                };
                rt.Create();

                readbackTex = new Texture2D(ScreenWidth, ScreenHeight, TextureFormat.RGBA32, false)
                {
                    name = "M6PerfReadback",
                    hideFlags = HideFlags.DontSave,
                };

                // Load formal assets.
                GameObject wheeledPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(WheeledPrefabPath);
                GameObject trackedPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(TrackedPrefabPath);
                GameObject hoverPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(HoverPrefabPath);
                Mesh leggedVatMesh = AssetDatabase.LoadAssetAtPath<Mesh>(LeggedVatDriver.MergedMeshAssetPath);
                var leggedVatMats = new Material[LeggedVatDriver.VatMaterialAssetPaths.Length];
                for (int m = 0; m < leggedVatMats.Length; m++)
                {
                    leggedVatMats[m] = AssetDatabase.LoadAssetAtPath<Material>(LeggedVatDriver.VatMaterialAssetPaths[m]);
                    if (leggedVatMats[m] == null)
                    {
                        throw new InvalidOperationException("Missing VAT material: " + LeggedVatDriver.VatMaterialAssetPaths[m]);
                    }
                }

                if (wheeledPrefab == null) throw new InvalidOperationException("Missing prefab: " + WheeledPrefabPath);
                if (trackedPrefab == null) throw new InvalidOperationException("Missing prefab: " + TrackedPrefabPath);
                if (hoverPrefab == null) throw new InvalidOperationException("Missing prefab: " + HoverPrefabPath);
                if (leggedVatMesh == null) throw new InvalidOperationException("Missing VAT mesh: " + LeggedVatDriver.MergedMeshAssetPath);
                if (leggedVatMesh.subMeshCount != leggedVatMats.Length)
                {
                    throw new InvalidOperationException($"Expected {leggedVatMats.Length} submeshes in VAT mesh, got {leggedVatMesh.subMeshCount}");
                }

                List<GameObject> buildingPrefabs = LoadFormalBuildingPrefabs();
                if (buildingPrefabs.Count == 0)
                {
                    throw new InvalidOperationException("No formal building prefabs found in: " + BuildingSearchFolder);
                }
                report.uniqueBuildingPrefabCount = buildingPrefabs.Count;

                // Setup lighting: 1 main directional light + 1 flat ambient fill light.
                var sunGo = new GameObject("MainDirectionalLight");
                var sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.intensity = 1.55f;
                sun.color = new Color(1.0f, 0.96f, 0.90f);
                sun.shadows = LightShadows.Soft;
                sunGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
                createdObjects.Add(sunGo);

                var fillGo = new GameObject("AmbientFillLight");
                var fill = fillGo.AddComponent<Light>();
                fill.type = LightType.Directional;
                fill.intensity = 0.45f;
                fill.color = new Color(0.68f, 0.78f, 0.92f);
                fill.shadows = LightShadows.None;
                fillGo.transform.rotation = Quaternion.Euler(35f, 145f, 0f);
                createdObjects.Add(fillGo);

                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.30f, 0.34f, 0.40f);

                // Ground plane via PresentationMaterials (zero Shader.Find).
                var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
                ground.name = "PerfGround";
                ground.transform.position = Vector3.zero;
                ground.transform.localScale = new Vector3(30f, 1f, 22f);
                var groundRenderer = ground.GetComponent<MeshRenderer>();
                Shader litShader = PresentationMaterials.FindShader(PresentationMaterialUse.Lit);
                if (litShader == null)
                {
                    throw new InvalidOperationException("PresentationMaterials.FindShader(Lit) returned null.");
                }
                var groundMat = new Material(litShader)
                {
                    name = "M6PerfGroundMat",
                    color = new Color(0.24f, 0.26f, 0.28f),
                    enableInstancing = true,
                    hideFlags = HideFlags.DontSave,
                };
                tempMaterials.Add(groundMat);
                groundRenderer.sharedMaterial = groundMat;
                createdObjects.Add(ground);

                // 55-deg orthographic top-down camera framing all 120 mechs + 800 buildings.
                var camGo = new GameObject("PerfBenchmarkCamera");
                var cam = camGo.AddComponent<Camera>();
                cam.orthographic = true;
                cam.orthographicSize = CameraOrthoSize;
                cam.nearClipPlane = 0.5f;
                cam.farClipPlane = 500f;
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.11f, 0.13f, 0.16f);
                cam.aspect = (float)ScreenWidth / ScreenHeight;
                cam.transform.rotation = Quaternion.Euler(CameraPitchDeg, 0f, 0f);
                cam.transform.position = Vector3.zero - cam.transform.forward * 220f;
                cam.targetTexture = rt;
                createdObjects.Add(camGo);

                // Place 120 mechs along the central avenue (4 rows x 30 cols).
                var mechsRoot = new GameObject("Mechs_120");
                createdObjects.Add(mechsRoot);
                PlaceMechs(mechsRoot.transform, wheeledPrefab, trackedPrefab, hoverPrefab, leggedVatMesh, leggedVatMats,
                    actorRoots, vatRenderers, vatMeta, report);

                // Place 800 buildings in two flanking 40 x 10 bands (North + South).
                var buildingsRoot = new GameObject("Buildings_800");
                createdObjects.Add(buildingsRoot);
                PlaceBuildings(buildingsRoot.transform, buildingPrefabs, actorRoots, report);

                // Collect geometry audit across all placed actors.
                report.sceneGeometry = ComputeSceneGeometry(actorRoots);

                // Start profiler recorders (informational in EditMode).
                drawRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
                batchRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count");
                setPassRecorder = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");

                // Warmup pass.
                for (int i = 0; i < WarmupFrames; i++)
                {
                    cam.Render();
                }

                // Measured 30-frame baseline URP GameObject render pass.
                var baselineMs = new List<double>(MeasuredFrames);
                var sw = new Stopwatch();
                for (int i = 0; i < MeasuredFrames; i++)
                {
                    sw.Restart();
                    cam.Render();
                    sw.Stop();
                    baselineMs.Add(sw.Elapsed.TotalMilliseconds);
                }

                ApplyFrameStats(baselineMs, report.frameTimesMs,
                    out report.avgMs, out report.p50Ms, out report.p95Ms,
                    out report.minMs, out report.maxMs, out report.estimatedFps);

                report.drawCalls = UnityStats.drawCalls;
                report.batches = UnityStats.batches;
                report.setPassCalls = UnityStats.setPassCalls;
                report.triangles = UnityStats.triangles;
                report.vertices = UnityStats.vertices;

                report.profilerDrawCalls = drawRecorder.Valid ? drawRecorder.LastValue : 0;
                report.profilerBatches = batchRecorder.Valid ? batchRecorder.LastValue : 0;
                report.profilerSetPassCalls = setPassRecorder.Valid ? setPassRecorder.LastValue : 0;

                if (report.drawCalls == 0 && report.profilerDrawCalls == 0)
                {
                    report.statsNote = "UnityStats and ProfilerRecorder returned 0 after EditMode cam.Render(); see sceneGeometry for exact scene totals.";
                }
                else if (report.profilerDrawCalls == 0)
                {
                    report.statsNote = "EditMode cam.Render() populates UnityStats; ProfilerRecorder requires PlayMode frame boundaries.";
                }
                else
                {
                    report.statsNote = "Populated from UnityStats and ProfilerRecorder.";
                }

                report.totalAllocatedMemoryMB = BytesToMB(Profiler.GetTotalAllocatedMemoryLong());
                report.monoUsedMemoryMB = BytesToMB(Profiler.GetMonoUsedSizeLong());
                report.totalReservedMemoryMB = BytesToMB(Profiler.GetTotalReservedMemoryLong());

                // Read back screenshot and check magenta/black pixel ratios from the baseline pass.
                RenderTexture prev = RenderTexture.active;
                RenderTexture.active = rt;
                readbackTex.ReadPixels(new Rect(0, 0, ScreenWidth, ScreenHeight), 0, 0);
                readbackTex.Apply();
                RenderTexture.active = prev;

                AnalyzePixels(readbackTex, out report.magentaRatio, out report.blackRatio);
                File.WriteAllBytes(ScreenshotPath, readbackTex.EncodeToPNG());

                // Record DEBT warnings without failing exit code.
                if (report.avgMs > FrameBudgetMs60Fps)
                {
                    report.warnings.Add($"DEBT: Baseline avgMs={report.avgMs:F2} exceeds 60 FPS budget ({FrameBudgetMs60Fps:F2} ms).");
                }
                if (report.p95Ms > FrameBudgetMs60Fps)
                {
                    report.warnings.Add($"DEBT: Baseline p95Ms={report.p95Ms:F2} exceeds 60 FPS budget ({FrameBudgetMs60Fps:F2} ms).");
                }
                if (report.magentaRatio > 0.005f)
                {
                    report.warnings.Add($"DEBT: Magenta pixel ratio {report.magentaRatio:P3} exceeds 0.5%.");
                }

                // Lightweight GPU Instancing direct-draw comparison using Graphics.RenderMeshInstanced.
                report.instancedComparison = RunInstancedComparison(
                    cam, mechsRoot, buildingsRoot, actorRoots, vatRenderers, vatMeta,
                    report.avgMs, tempMaterials, report.warnings);

                report.passed = true;
            }
            catch (Exception ex)
            {
                report.errors.Add(ex.ToString());
                report.passed = false;
                Debug.LogError("[ArtIntegrationPerfBenchmark] Benchmark failed: " + ex);
            }
            finally
            {
                if (drawRecorder.Valid) drawRecorder.Dispose();
                if (batchRecorder.Valid) batchRecorder.Dispose();
                if (setPassRecorder.Valid) setPassRecorder.Dispose();

                foreach (GameObject go in createdObjects)
                {
                    if (go != null) Object.DestroyImmediate(go);
                }
                foreach (Material m in tempMaterials)
                {
                    if (m != null) Object.DestroyImmediate(m);
                }
                if (rt != null)
                {
                    rt.Release();
                    Object.DestroyImmediate(rt);
                }
                if (readbackTex != null)
                {
                    Object.DestroyImmediate(readbackTex);
                }
                PresentationMaterials.ReleaseAll();
            }

            WriteReports(report);
            Debug.Log(
                $"[ArtIntegrationPerfBenchmark] passed={report.passed} mechs={report.actualMechCount} bld={report.actualBuildingCount} " +
                $"avg={report.avgMs:F2}ms p50={report.p50Ms:F2}ms p95={report.p95Ms:F2}ms fps={report.estimatedFps:F1} " +
                $"dc={report.drawCalls} batches={report.batches} setPass={report.setPassCalls} " +
                $"instAvg={report.instancedComparison.avgMs:F2}ms warnings={report.warnings.Count} errors={report.errors.Count}");

            if (Application.isBatchMode)
            {
                EditorApplication.Exit(report.passed ? 0 : 1);
            }
        }

        private static List<GameObject> LoadFormalBuildingPrefabs()
        {
            var result = new List<GameObject>();
            string[] guids = AssetDatabase.FindAssets("t:Prefab", new[] { BuildingSearchFolder });
            var paths = new List<string>(guids.Length);
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (!string.IsNullOrEmpty(path))
                {
                    paths.Add(path);
                }
            }
            paths.Sort(StringComparer.Ordinal);

            for (int i = 0; i < paths.Count; i++)
            {
                GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(paths[i]);
                if (prefab == null) continue;
                MeshRenderer[] renderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
                if (renderers != null && renderers.Length > 0)
                {
                    result.Add(prefab);
                }
            }
            return result;
        }

        private static void PlaceMechs(
            Transform parent,
            GameObject wheeledPrefab,
            GameObject trackedPrefab,
            GameObject hoverPrefab,
            Mesh leggedVatMesh,
            Material[] leggedVatMats,
            List<GameObject> actorRoots,
            HashSet<Renderer> vatRenderers,
            Dictionary<Renderer, Vector2> vatMeta,
            PerfReport report)
        {
            float halfWidth = (MechCols - 1) * 0.5f * MechSpacingX;
            float[] rowZ =
            {
                -1.5f * MechRowSpacingZ,
                -0.5f * MechRowSpacingZ,
                0.5f * MechRowSpacingZ,
                1.5f * MechRowSpacingZ,
            };

            // Row 0: Wheeled (30)
            for (int i = 0; i < TargetMechsPerType; i++)
            {
                Vector3 pos = new Vector3(i * MechSpacingX - halfWidth, 0f, rowZ[0]);
                GameObject go = Object.Instantiate(wheeledPrefab, pos, Quaternion.Euler(0f, (i % 4) * 90f, 0f), parent);
                go.name = $"mech_wheeled_{i:D2}";
                actorRoots.Add(go);
                report.actualMechCountsByType.wheeled++;
            }

            // Row 1: Tracked (30)
            for (int i = 0; i < TargetMechsPerType; i++)
            {
                Vector3 pos = new Vector3(i * MechSpacingX - halfWidth, 0f, rowZ[1]);
                GameObject go = Object.Instantiate(trackedPrefab, pos, Quaternion.Euler(0f, (i % 4) * 90f, 0f), parent);
                go.name = $"mech_tracked_{i:D2}";
                actorRoots.Add(go);
                report.actualMechCountsByType.tracked++;
            }

            // Row 2: Hover (30)
            for (int i = 0; i < TargetMechsPerType; i++)
            {
                Vector3 pos = new Vector3(i * MechSpacingX - halfWidth, 0.35f, rowZ[2]);
                GameObject go = Object.Instantiate(hoverPrefab, pos, Quaternion.Euler(0f, (i % 4) * 90f, 0f), parent);
                go.name = $"mech_hover_{i:D2}";
                actorRoots.Add(go);
                report.actualMechCountsByType.hover++;
            }

            // Row 3: 6-legged VAT (30) using single merged mesh + shared material + per-instance MPB.
            for (int i = 0; i < TargetMechsPerType; i++)
            {
                Vector3 pos = new Vector3(i * MechSpacingX - halfWidth, 0f, rowZ[3]);
                var go = new GameObject($"mech_legged_vat_{i:D2}");
                go.transform.SetParent(parent, false);
                go.transform.position = pos;
                go.transform.rotation = Quaternion.Euler(0f, (i % 4) * 90f, 0f);
                var mf = go.AddComponent<MeshFilter>();
                var mr = go.AddComponent<MeshRenderer>();
                float phase = LeggedVatDriver.DeterministicPhase(1000 + i);
                float speed = 0.8f + (i % 5) * 0.25f;
                if (!LeggedVatDriver.TryApplyMergedVatSetup(mf, mr, leggedVatMesh, leggedVatMats, phase, speed))
                {
                    throw new InvalidOperationException($"LeggedVatDriver.TryApplyMergedVatSetup failed for index {i}");
                }
                actorRoots.Add(go);
                vatRenderers.Add(mr);
                vatMeta[mr] = new Vector2(phase, speed);
                report.actualMechCountsByType.leggedVat++;
            }

            report.actualMechCount = report.actualMechCountsByType.wheeled
                + report.actualMechCountsByType.tracked
                + report.actualMechCountsByType.hover
                + report.actualMechCountsByType.leggedVat;
        }

        private static void PlaceBuildings(
            Transform parent,
            List<GameObject> buildingPrefabs,
            List<GameObject> actorRoots,
            PerfReport report)
        {
            float halfWidth = (BuildingCols - 1) * 0.5f * BuildingSpacingX;
            int placed = 0;

            for (int band = 0; band < 2; band++)
            {
                float sign = band == 0 ? 1f : -1f;
                for (int r = 0; r < BuildingRowsPerBand; r++)
                {
                    float z = sign * (BandGapInnerZ + r * BuildingSpacingZ);
                    for (int c = 0; c < BuildingCols; c++)
                    {
                        if (placed >= TargetBuildingCount) break;
                        float x = c * BuildingSpacingX - halfWidth;
                        GameObject prefab = buildingPrefabs[placed % buildingPrefabs.Count];
                        GameObject go = Object.Instantiate(prefab, new Vector3(x, 0f, z), Quaternion.Euler(0f, ((placed % 4) * 90f), 0f), parent);
                        go.name = $"bld_{placed:D3}_{prefab.name}";
                        actorRoots.Add(go);
                        placed++;
                    }
                }
            }

            report.actualBuildingCount = placed;
        }

        private static SceneGeometrySummary ComputeSceneGeometry(List<GameObject> actorRoots)
        {
            var summary = new SceneGeometrySummary();
            var uniqueMeshes = new HashSet<Mesh>();
            var uniqueMaterials = new HashSet<Material>();

            for (int i = 0; i < actorRoots.Count; i++)
            {
                GameObject root = actorRoots[i];
                if (root == null) continue;
                MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(true);
                for (int f = 0; f < filters.Length; f++)
                {
                    MeshFilter mf = filters[f];
                    Mesh mesh = mf != null ? mf.sharedMesh : null;
                    if (mesh == null) continue;
                    MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                    if (mr == null || !mr.enabled) continue;

                    summary.rendererCount++;
                    uniqueMeshes.Add(mesh);
                    summary.totalVertices += mesh.vertexCount;
                    for (int s = 0; s < mesh.subMeshCount; s++)
                    {
                        summary.totalTriangles += mesh.GetIndexCount(s) / 3;
                    }

                    Material[] mats = mr.sharedMaterials;
                    if (mats != null)
                    {
                        for (int m = 0; m < mats.Length; m++)
                        {
                            if (mats[m] != null) uniqueMaterials.Add(mats[m]);
                        }
                    }
                }
            }

            summary.uniqueMeshCount = uniqueMeshes.Count;
            summary.uniqueMaterialCount = uniqueMaterials.Count;
            foreach (Material mat in uniqueMaterials)
            {
                if (mat.enableInstancing) summary.instancingEnabledMaterialCount++;
                else summary.instancingDisabledMaterialCount++;
            }
            return summary;
        }

        private static InstancedComparisonReport RunInstancedComparison(
            Camera cam,
            GameObject mechsRoot,
            GameObject buildingsRoot,
            List<GameObject> actorRoots,
            HashSet<Renderer> vatRenderers,
            Dictionary<Renderer, Vector2> vatMeta,
            double baselineAvgMs,
            List<Material> tempMaterials,
            List<string> warnings)
        {
            var result = new InstancedComparisonReport();
            if (!SystemInfo.supportsInstancing)
            {
                result.supported = false;
                result.note = "SystemInfo.supportsInstancing is false.";
                return result;
            }

            try
            {
                // Collect world matrices from active hierarchy BEFORE disabling GameObjects.
                var builders = new Dictionary<BatchKey, BatchBuilder>();
                int totalInstances = 0;

                for (int i = 0; i < actorRoots.Count; i++)
                {
                    GameObject root = actorRoots[i];
                    if (root == null) continue;
                    MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(false);
                    for (int f = 0; f < filters.Length; f++)
                    {
                        MeshFilter mf = filters[f];
                        Mesh mesh = mf != null ? mf.sharedMesh : null;
                        if (mesh == null) continue;
                        MeshRenderer mr = mf.GetComponent<MeshRenderer>();
                        if (mr == null || !mr.enabled) continue;

                        Material[] mats = mr.sharedMaterials;
                        if (mats == null || mats.Length == 0) continue;

                        int subMeshCount = mesh.subMeshCount;
                        Matrix4x4 l2w = mf.transform.localToWorldMatrix;
                        bool isVat = vatRenderers.Contains(mr);
                        Vector2 vatParams = Vector2.zero;
                        if (isVat) vatMeta.TryGetValue(mr, out vatParams);

                        for (int s = 0; s < subMeshCount; s++)
                        {
                            Material mat = s < mats.Length ? mats[s] : mats[mats.Length - 1];
                            if (mat == null) continue;

                            var key = new BatchKey(mesh, s, mat);
                            if (!builders.TryGetValue(key, out BatchBuilder builder))
                            {
                                builder = new BatchBuilder
                                {
                                    Mesh = mesh,
                                    SubmeshIndex = s,
                                    SourceMaterial = mat,
                                    HasVatProps = isVat,
                                };
                                builders[key] = builder;
                            }

                            builder.Matrices.Add(l2w);
                            if (builder.HasVatProps)
                            {
                                builder.VatPhases.Add(vatParams.x);
                                builder.VatSpeeds.Add(vatParams.y);
                            }
                            totalInstances++;
                        }
                    }
                }

                // Prepare <=1023-instance chunks and ensure instancing-enabled materials without mutating assets.
                var instancedMatMap = new Dictionary<Material, Material>();
                int clonedCount = 0;
                var chunks = new List<InstancedBatchChunk>();

                foreach (BatchBuilder builder in builders.Values)
                {
                    if (!instancedMatMap.TryGetValue(builder.SourceMaterial, out Material drawMat))
                    {
                        if (builder.SourceMaterial.enableInstancing)
                        {
                            drawMat = builder.SourceMaterial;
                        }
                        else
                        {
                            drawMat = new Material(builder.SourceMaterial)
                            {
                                name = builder.SourceMaterial.name + "_TempInstanced",
                                enableInstancing = true,
                                hideFlags = HideFlags.DontSave,
                            };
                            tempMaterials.Add(drawMat);
                            clonedCount++;
                        }
                        instancedMatMap[builder.SourceMaterial] = drawMat;
                    }

                    int count = builder.Matrices.Count;
                    for (int offset = 0; offset < count; offset += MaxInstancesPerBatch)
                    {
                        int chunkCount = Math.Min(MaxInstancesPerBatch, count - offset);
                        var matrices = new Matrix4x4[chunkCount];
                        builder.Matrices.CopyTo(offset, matrices, 0, chunkCount);

                        MaterialPropertyBlock mpb = null;
                        if (builder.HasVatProps && builder.VatPhases.Count == count && builder.VatSpeeds.Count == count)
                        {
                            var phases = new float[chunkCount];
                            var speeds = new float[chunkCount];
                            builder.VatPhases.CopyTo(offset, phases, 0, chunkCount);
                            builder.VatSpeeds.CopyTo(offset, speeds, 0, chunkCount);
                            mpb = new MaterialPropertyBlock();
                            mpb.SetFloatArray(LeggedVatDriver.VatPhaseId, phases);
                            mpb.SetFloatArray(LeggedVatDriver.VatSpeedId, speeds);
                        }

                        chunks.Add(new InstancedBatchChunk
                        {
                            Mesh = builder.Mesh,
                            SubmeshIndex = builder.SubmeshIndex,
                            Material = drawMat,
                            Matrices = matrices,
                            PropertyBlock = mpb,
                        });
                    }
                }

                // Disable GameObject hierarchies so only RenderMeshInstanced draws actors.
                mechsRoot.SetActive(false);
                buildingsRoot.SetActive(false);

                var sceneBounds = new Bounds(Vector3.zero, new Vector3(320f, 80f, 240f));

                for (int w = 0; w < WarmupFrames; w++)
                {
                    SubmitInstancedChunks(cam, sceneBounds, chunks);
                    cam.Render();
                }

                var times = new List<double>(MeasuredFrames);
                var sw = new Stopwatch();
                for (int i = 0; i < MeasuredFrames; i++)
                {
                    sw.Restart();
                    SubmitInstancedChunks(cam, sceneBounds, chunks);
                    cam.Render();
                    sw.Stop();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }

                result.supported = true;
                result.batchCallsPerFrame = chunks.Count;
                result.totalInstancesSubmitted = totalInstances;
                result.materialsRequiringTempInstancingClone = clonedCount;
                ApplyFrameStats(times, result.frameTimesMs,
                    out result.avgMs, out result.p50Ms, out result.p95Ms,
                    out result.minMs, out result.maxMs, out result.estimatedFps);
                result.speedupRatio = result.avgMs > 0.0001 ? baselineAvgMs / result.avgMs : 0.0;
                result.drawCalls = UnityStats.drawCalls;
                result.batches = UnityStats.batches;
                result.setPassCalls = UnityStats.setPassCalls;
                result.triangles = UnityStats.triangles;
                result.vertices = UnityStats.vertices;
                result.note = "Direct Graphics.RenderMeshInstanced comparison with actor GameObjects disabled (ground and lights kept active).";
            }
            catch (Exception ex)
            {
                result.supported = false;
                result.note = "Instanced comparison failed: " + ex.Message;
                warnings.Add("DEBT: Graphics.RenderMeshInstanced comparison encountered an error: " + ex.Message);
            }
            finally
            {
                if (mechsRoot != null) mechsRoot.SetActive(true);
                if (buildingsRoot != null) buildingsRoot.SetActive(true);
            }

            return result;
        }

        private static void SubmitInstancedChunks(Camera cam, Bounds sceneBounds, List<InstancedBatchChunk> chunks)
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                InstancedBatchChunk chunk = chunks[i];
                var rp = new RenderParams(chunk.Material)
                {
                    camera = cam,
                    worldBounds = sceneBounds,
                    shadowCastingMode = ShadowCastingMode.On,
                    receiveShadows = true,
                    matProps = chunk.PropertyBlock,
                };
                Graphics.RenderMeshInstanced(in rp, chunk.Mesh, chunk.SubmeshIndex, chunk.Matrices, chunk.Matrices.Length);
            }
        }

        private static void ApplyFrameStats(
            List<double> samples,
            List<double> targetRaw,
            out double avgMs,
            out double p50Ms,
            out double p95Ms,
            out double minMs,
            out double maxMs,
            out double estimatedFps)
        {
            targetRaw.Clear();
            targetRaw.AddRange(samples);

            var sorted = new List<double>(samples);
            sorted.Sort();

            double sum = 0.0;
            for (int i = 0; i < sorted.Count; i++)
            {
                sum += sorted[i];
            }

            avgMs = sorted.Count > 0 ? sum / sorted.Count : 0.0;
            minMs = sorted.Count > 0 ? sorted[0] : 0.0;
            maxMs = sorted.Count > 0 ? sorted[sorted.Count - 1] : 0.0;
            p50Ms = sorted.Count > 0 ? sorted[sorted.Count / 2] : 0.0;
            int p95Idx = sorted.Count > 0 ? Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1) : 0;
            p95Ms = sorted.Count > 0 ? sorted[Math.Max(0, p95Idx)] : 0.0;
            estimatedFps = avgMs > 0.0001 ? 1000.0 / avgMs : 0.0;
        }

        private static void AnalyzePixels(Texture2D tex, out float magentaRatio, out float blackRatio)
        {
            Color32[] pixels = tex.GetPixels32();
            int magenta = 0;
            int black = 0;
            for (int i = 0; i < pixels.Length; i++)
            {
                Color32 p = pixels[i];
                if (p.r > 200 && p.b > 200 && p.g < 60) magenta++;
                if (p.r < 6 && p.g < 6 && p.b < 6) black++;
            }
            magentaRatio = pixels.Length > 0 ? (float)magenta / pixels.Length : 0f;
            blackRatio = pixels.Length > 0 ? (float)black / pixels.Length : 0f;
        }

        private static double BytesToMB(long bytes)
        {
            return Math.Round(bytes / (1024.0 * 1024.0), 2);
        }

        private static void EnsureParentDir(string filePath)
        {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        private static void WriteReports(PerfReport report)
        {
            string json = JsonUtility.ToJson(report, true);
            EnsureParentDir(PrimaryReportPath);
            EnsureParentDir(TempReportPath);
            File.WriteAllText(PrimaryReportPath, json);
            File.WriteAllText(TempReportPath, json);
        }
    }
}
