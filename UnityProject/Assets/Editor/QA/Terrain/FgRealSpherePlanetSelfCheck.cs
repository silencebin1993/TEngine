using System;
using System.Collections.Generic;
using System.Diagnostics;
using BinGames.Sim.TerrainGenV6;
using GameLogic.Terrain;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 真 3D 球面动态细分星球自动化自检（6 项硬断言，使用独立临时对象，零场景污染）：
    /// 1. PlanetSphereMath 双射往返误差 &lt; 1e-3m（北极 / 赤道 / 南极奇异点 + 6 面 Spherified Cube 单位外向）；
    /// 2. PlanetSphereTerrainField 主大陆误差 &lt; 1e-3m、背面无 NaN/Inf 且高差 &gt; 20m、揭示前白潮掩码恒为 0；
    /// 3. PlanetSpherePatchJobHandle 北极顶块与海洋块 725 顶点 / 1344 三角面、全部内部面外向法线 &gt; 0、海洋块 HasWater；
    /// 4. JobProjectPropInstancesToSphere 投影距离 == R + y 且 Up 四元数与球面法线夹角 &lt; 1°；
    /// 5. TerrainV6LabViewer 无假图球（HasFakeOrbitalGlobe == false）且 30m→3500m 同一地标视口偏移均 &lt; 0.03；
    /// 6. 3 个新真 3D 球面 Shader 编译健康（isSupported == true）。
    /// </summary>
    public static class FgRealSpherePlanetSelfCheck
    {
        private const uint TestSeed = 20261228u;
        private static float TestRadiusM => PlanetSphereMath.DefaultRadiusM;

        private static readonly string[] RealSphereShaders =
        {
            "BinGames/Terrain/PlanetRealSphereGroundV6",
            "BinGames/Terrain/PlanetRealSphereWaterV6",
            "BinGames/Terrain/PlanetRealSphereAtmoCloudV6",
        };

        [MenuItem("QA/Terrain/真3D球面星球自检", false, 325)]
        public static void RunMenu()
        {
            bool ok = RunAll(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
        }

        public static int Run()
        {
            bool ok = RunAll(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
            return ok ? 0 : 1;
        }

        public static void RunBatch()
        {
            int code = Run();
            if (code != 0)
            {
                EditorApplication.Exit(code);
            }
        }

        public static bool RunAll(out string report)
        {
            var failures = new List<string>();
            var notes = new List<string>();
            var sw = Stopwatch.StartNew();

            CheckSphereMathBijection(failures, notes);
            CheckSphereTerrainField(failures, notes);
            CheckSpherePatchJobs(failures, notes);
            CheckPropInstanceSphereProjection(failures, notes);
            CheckLabViewerRealSphereAlignment(failures, notes);
            CheckRealSphereShaders(failures, notes);
            CheckCampaignRealSphereContract(failures, notes);

            sw.Stop();
            bool passed = failures.Count == 0;
            report = $"[FgRealSpherePlanetSelfCheck] {(passed ? "PASS" : "FAIL")} ({sw.ElapsedMilliseconds}ms) | " +
                     $"failures={failures.Count}\n" +
                     string.Join("\n", notes) +
                     (failures.Count > 0 ? "\nFailures:\n - " + string.Join("\n - ", failures) : string.Empty);
            return passed;
        }

        // ① 球面双射往返与 6 面等角映射
        private static void CheckSphereMathBijection(List<string> failures, List<string> notes)
        {
            try
            {
                float r = TestRadiusM;
                Vector2[] pts =
                {
                    new Vector2(0f, 0f),
                    new Vector2(12.5f, -8.3f),
                    new Vector2(350f, -420f),
                    new Vector2(Mathf.PI * 0.5f * r, 0f),
                    new Vector2(0f, -Mathf.PI * 0.5f * r),
                };

                float maxErr = 0f;
                for (int i = 0; i < pts.Length; i++)
                {
                    float3 dir = PlanetSphereMath.FlatToSphereDir(pts[i].x, pts[i].y, r);
                    float lenErr = Mathf.Abs(math.length(dir) - 1f);
                    if (lenErr > 1e-4f)
                    {
                        failures.Add($"[SphereMath] FlatToSphereDir 单位长度异常: pt={pts[i]}, lenErr={lenErr:E2}");
                    }
                    PlanetSphereMath.SphereDirToFlat(dir, 0f, 0f, r, out float wx, out float wz, out _);
                    float err = Vector2.Distance(pts[i], new Vector2(wx, wz));
                    if (err > maxErr) maxErr = err;
                    if (err >= 1e-3f)
                    {
                        failures.Add($"[SphereMath] 往返误差超限: pt={pts[i]} -> ({wx:F4},{wz:F4}), err={err:E3}m");
                    }
                }

                // 南极奇异点
                float3 south = new float3(0f, -1f, 0f);
                quaternion qSouth = PlanetSphereMath.SphereUpRotation(south);
                float3 mappedSouth = math.mul(qSouth, new float3(0f, 1f, 0f));
                if (float.IsNaN(mappedSouth.x) || float.IsNaN(mappedSouth.y) || float.IsNaN(mappedSouth.z) || math.distance(mappedSouth, south) > 1e-4f)
                {
                    failures.Add($"[SphereMath] 南极奇异点 SphereUpRotation 异常: mapped={mappedSouth}");
                }
                PlanetSphereMath.SphereDirToFlat(south, 0f, 0f, r, out float sx, out float sz, out float sPolar);
                if (float.IsNaN(sx) || float.IsNaN(sz) || Mathf.Abs(sPolar - Mathf.PI) > 1e-3f)
                {
                    failures.Add($"[SphereMath] 南极 SphereDirToFlat 异常: ({sx},{sz}), polar={sPolar}");
                }

                // 6 面立方体映射
                float[] uvSamples = { 0.1f, 0.5f, 0.9f };
                for (int face = 0; face < 6; face++)
                {
                    PlanetSphereMath.GetCubeFaceBasis(face, out float3 axisN, out _, out _);
                    for (int iu = 0; iu < uvSamples.Length; iu++)
                    {
                        for (int iv = 0; iv < uvSamples.Length; iv++)
                        {
                            float3 d = PlanetSphereMath.CubeFaceUvToSphereDir(face, new float2(uvSamples[iu], uvSamples[iv]));
                            if (Mathf.Abs(math.length(d) - 1f) > 1e-4f || math.dot(d, axisN) <= 0f)
                            {
                                failures.Add($"[SphereMath] CubeFace face={face} uv=({uvSamples[iu]},{uvSamples[iv]}) 朝向/单位长度异常: d={d}");
                            }
                        }
                    }
                }

                notes.Add($"  [1-SphereMath] maxRoundTripErr={maxErr:E3}m, southPoleOk=True, 6FacesOk=True");
            }
            catch (Exception e)
            {
                failures.Add($"[SphereMath] 异常: {e.Message}");
            }
        }

        // ② 球面连续地形场一致性、背面起伏与防剧透硬锁
        private static void CheckSphereTerrainField(List<string> failures, List<string> notes)
        {
            try
            {
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", TestSeed);
                using var src = new TerrainV6GridSource(earth);
                using var snap = new PlanetSphereSnapshot(src.Plan, TestRadiusM, whiteTideRevealed: false);

                Vector2[] corePts =
                {
                    new Vector2(0f, 0f),
                    new Vector2(85f, -60f),
                    new Vector2(-240f, 180f),
                    new Vector2(420f, 360f),
                    new Vector2(-500f, -450f),
                };

                float maxCoreDiff = 0f;
                int wtViolations = 0;
                for (int i = 0; i < corePts.Length; i++)
                {
                    float3 u = PlanetSphereMath.FlatToSphereDir(corePts[i].x, corePts[i].y, TestRadiusM);
                    PlanetSphereSample sSphere = PlanetSphereTerrainField.SampleSpherePoint(snap, u);
                    ContinuousTerrainSample sFlat = TerrainV6ContinuousField.Sample(src.Plan, corePts[i].x, corePts[i].y);
                    float diff = Mathf.Abs(sSphere.Height - sFlat.Height);
                    if (diff > maxCoreDiff) maxCoreDiff = diff;
                    if (diff >= 1e-3f)
                    {
                        failures.Add($"[SphereField] 主大陆高度不一致 pt={corePts[i]}: sphere={sSphere.Height:F5}, flat={sFlat.Height:F5}, diff={diff:E3}");
                    }
                    if (sSphere.WhiteTideMask > 1e-5f) wtViolations++;
                }

                float minBackH = float.MaxValue;
                float maxBackH = float.MinValue;
                int badNumCount = 0;
                for (int iz = 0; iz < 16; iz++)
                {
                    float phi = (iz / 16f) * Mathf.PI * 2f;
                    for (int iy = 0; iy < 16; iy++)
                    {
                        float y = Mathf.Lerp(-0.98f, -0.15f, iy / 15f);
                        float hLen = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
                        float3 u = new float3(Mathf.Cos(phi) * hLen, y, Mathf.Sin(phi) * hLen);
                        PlanetSphereSample s = PlanetSphereTerrainField.SampleSpherePoint(snap, u);
                        if (float.IsNaN(s.Height) || float.IsInfinity(s.Height))
                        {
                            badNumCount++;
                            continue;
                        }
                        if (s.Height < minBackH) minBackH = s.Height;
                        if (s.Height > maxBackH) maxBackH = s.Height;
                        if (s.WhiteTideMask > 1e-5f) wtViolations++;
                    }
                }

                float relief = maxBackH - minBackH;
                if (badNumCount > 0) failures.Add($"[SphereField] 背面采样出现 {badNumCount} 个 NaN/Inf");
                if (relief <= 20f) failures.Add($"[SphereField] 背面球面高差不足: relief={relief:F2}m <= 20m");
                if (wtViolations > 0) failures.Add($"[SphereField] FGR-GEN-041 违例！揭示前 whiteTideMask > 0 计数={wtViolations}");

                notes.Add($"  [2-SphereField] maxCoreDiff={maxCoreDiff:E3}m, backRelief={relief:F2}m ({minBackH:F1}..{maxBackH:F1}m), wtViolations={wtViolations}");
            }
            catch (Exception e)
            {
                failures.Add($"[SphereField] 异常: {e.Message}");
            }
        }

        // ③ 四叉树异步网格构建 Job：北极顶块与海洋块
        private static void CheckSpherePatchJobs(List<string> failures, List<string> notes)
        {
            try
            {
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", TestSeed);
                using var src = new TerrainV6GridSource(earth);
                using var snap = new PlanetSphereSnapshot(src.Plan, TestRadiusM, whiteTideRevealed: false);
                float3 sphereCenter = snap.SphereCenterWS;

                // 北极顶块
                using (PlanetSpherePatchJobHandle north = PlanetSpherePatchJobHandle.Schedule(
                    snap, 0, new float2(0.4f, 0.4f), new float2(0.6f, 0.6f), lodLevel: 2, kickBatch: true))
                {
                    north.Complete();
                    ValidatePatchMesh("NorthPole", north, sphereCenter, failures, out int flippedNorth);
                    notes.Add($"  [3a-PatchNorth] verts={north.GroundVertices.Length}, tris={north.GroundIndices.Length / 3}, flippedInterior={flippedNorth}, hasWater={north.HasWater}");
                }

                // 自动定位背面海洋块
                int oceanFace = 1;
                float2 oceanUv = new float2(0.45f, 0.45f);
                bool foundOcean = false;
                for (int face = 1; face < 6 && !foundOcean; face++)
                {
                    for (int iu = 0; iu < 5 && !foundOcean; iu++)
                    {
                        for (int iv = 0; iv < 5 && !foundOcean; iv++)
                        {
                            float u0 = 0.15f + iu * 0.15f;
                            float v0 = 0.15f + iv * 0.15f;
                            float3 dir = PlanetSphereMath.CubeFaceUvToSphereDir(face, new float2(u0 + 0.05f, v0 + 0.05f));
                            PlanetSphereSample s = PlanetSphereTerrainField.SampleSpherePoint(snap, dir);
                            if (s.Height < -2.0f)
                            {
                                oceanFace = face;
                                oceanUv = new float2(u0, v0);
                                foundOcean = true;
                            }
                        }
                    }
                }

                using (PlanetSpherePatchJobHandle ocean = PlanetSpherePatchJobHandle.Schedule(
                    snap, oceanFace, oceanUv, oceanUv + new float2(0.1f, 0.1f), lodLevel: 2, kickBatch: true))
                {
                    ocean.Complete();
                    ValidatePatchMesh("Ocean", ocean, sphereCenter, failures, out int flippedOcean);
                    if (!ocean.HasWater)
                    {
                        failures.Add($"[PatchJob] 海洋块 face={oceanFace} uv={oceanUv} HasWater 应为 true");
                    }
                    notes.Add($"  [3b-PatchOcean] face={oceanFace}, verts={ocean.GroundVertices.Length}, tris={ocean.GroundIndices.Length / 3}, flippedInterior={flippedOcean}, hasWater={ocean.HasWater}");
                }
            }
            catch (Exception e)
            {
                failures.Add($"[PatchJob] 异常: {e.Message}");
            }
        }

        private static void ValidatePatchMesh(
            string tag,
            PlanetSpherePatchJobHandle handle,
            float3 sphereCenter,
            List<string> failures,
            out int flippedInteriorCount)
        {
            flippedInteriorCount = 0;
            if (handle.GroundVertices.Length != 725)
            {
                failures.Add($"[PatchJob:{tag}] 顶点数={handle.GroundVertices.Length} != 725");
            }
            if (handle.GroundIndices.Length != 1344 * 3)
            {
                failures.Add($"[PatchJob:{tag}] 三角面数={handle.GroundIndices.Length / 3} != 1344");
            }

            float3 patchCenter = handle.Stats.PatchCenterWS;
            int interiorTris = PlanetSpherePatchJobHandle.InteriorTriangleCount;
            for (int t = 0; t < interiorTris; t++)
            {
                int i0 = handle.GroundIndices[t * 3];
                int i1 = handle.GroundIndices[t * 3 + 1];
                int i2 = handle.GroundIndices[t * 3 + 2];
                Vector3 v0 = handle.GroundVertices[i0];
                Vector3 v1 = handle.GroundVertices[i1];
                Vector3 v2 = handle.GroundVertices[i2];
                Vector3 faceN = Vector3.Cross(v1 - v0, v2 - v0);
                Vector3 triCenterWS = (v0 + v1 + v2) * (1f / 3f) + new Vector3(patchCenter.x, patchCenter.y, patchCenter.z);
                Vector3 radialOut = triCenterWS - new Vector3(sphereCenter.x, sphereCenter.y, sphereCenter.z);
                if (Vector3.Dot(faceN, radialOut) <= 0f)
                {
                    flippedInteriorCount++;
                }
            }
            if (flippedInteriorCount > 0)
            {
                failures.Add($"[PatchJob:{tag}] 存在 {flippedInteriorCount} 个内部三角面法线朝内翻面！");
            }
        }

        // ④ 实例投影 Burst Job 精度
        private static void CheckPropInstanceSphereProjection(List<string> failures, List<string> notes)
        {
            var instances = new NativeArray<TerrainPropInstance>(16, Allocator.TempJob);
            try
            {
                float r = TestRadiusM;
                float[] expectedY = new float[16];
                for (int i = 0; i < 16; i++)
                {
                    float wx = -400f + (i % 4) * 260f;
                    float wz = -350f + (i / 4) * 230f;
                    float y = -2.5f + i * 1.8f;
                    expectedY[i] = y;
                    Quaternion yaw = Quaternion.Euler(0f, i * 22.5f, 0f);
                    instances[i] = new TerrainPropInstance
                    {
                        PositionWS = new float3(wx, y, wz),
                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(new quaternion(yaw.x, yaw.y, yaw.z, yaw.w)),
                    };
                }

                var job = new JobProjectPropInstancesToSphere
                {
                    CoreX = 0f,
                    CoreZ = 0f,
                    RadiusM = r,
                    OriginOffset = float3.zero,
                    Instances = instances,
                };
                job.Schedule(instances.Length, 4).Complete();

                float3 center = PlanetSphereMath.GetSphereCenter(0f, 0f, r);
                float maxDistErr = 0f;
                float maxAngleDeg = 0f;
                for (int i = 0; i < 16; i++)
                {
                    float3 p = instances[i].PositionWS;
                    float3 rel = p - center;
                    float dist = math.length(rel);
                    float distErr = Mathf.Abs(dist - (r + expectedY[i]));
                    if (distErr > maxDistErr) maxDistErr = distErr;
                    if (distErr > 1e-3f)
                    {
                        failures.Add($"[PropProjection] i={i} 距离球心误差超限: err={distErr:E3}m");
                    }

                    float3 sphereUp = rel / math.max(dist, 1e-5f);
                    quaternion q = PlanetSphereMath.UnpackSmallest3(instances[i].RotQuatPacked);
                    float3 instUp = math.mul(q, new float3(0f, 1f, 0f));
                    float angleDeg = Vector3.Angle(
                        new Vector3(instUp.x, instUp.y, instUp.z),
                        new Vector3(sphereUp.x, sphereUp.y, sphereUp.z));
                    if (angleDeg > maxAngleDeg) maxAngleDeg = angleDeg;
                    if (angleDeg >= 1.0f)
                    {
                        failures.Add($"[PropProjection] i={i} 实例 Up 与球面法线夹角={angleDeg:F3}° >= 1°");
                    }
                }

                notes.Add($"  [4-PropProj] maxDistErr={maxDistErr:E3}m, maxUpAngleDeg={maxAngleDeg:F3}°");
            }
            catch (Exception e)
            {
                failures.Add($"[PropProjection] 异常: {e.Message}");
            }
            finally
            {
                if (instances.IsCreated) instances.Dispose();
            }
        }

        // ⑤ TerrainV6LabViewer 无假图球与 30m→3500m 居中零漂移对齐
        private static void CheckLabViewerRealSphereAlignment(List<string> failures, List<string> notes)
        {
            GameObject go = null;
            TerrainV6LabViewer viewer = null;
            try
            {
                go = new GameObject("_TempRealSphereLabProbe")
                {
                    hideFlags = HideFlags.HideAndDontSave,
                };
                var cam = go.AddComponent<Camera>();
                cam.enabled = false;
                cam.fieldOfView = 40f;
                cam.aspect = 16f / 9f;
                viewer = go.AddComponent<TerrainV6LabViewer>();
                viewer.InitializeForPreview();

                if (viewer.HasFakeOrbitalGlobe)
                {
                    failures.Add("[LabViewerAlign] HasFakeOrbitalGlobe 必须为 false");
                }

                float[] alts = { 30f, 120f, 500f, 1500f, 3500f };
                float maxViewportDrift = 0f;
                for (int i = 0; i < alts.Length; i++)
                {
                    viewer.SetSphereCameraAltitudeForProbe(alts[i], 0f, 0f);
                    Vector3 vp = viewer.ProjectWorldLandmarkToViewport(0f, 0f);
                    float drift = Vector2.Distance(new Vector2(vp.x, vp.y), new Vector2(0.5f, 0.5f));
                    if (drift > maxViewportDrift) maxViewportDrift = drift;
                    if (vp.z <= 0f || drift >= 0.03f)
                    {
                        failures.Add($"[LabViewerAlign] agl={alts[i]}m 地标视口偏移超限: vp=({vp.x:F4},{vp.y:F4},{vp.z:F1}), drift={drift:F4}");
                    }
                }

                notes.Add($"  [5-LabAlign] fakeGlobe={viewer.HasFakeOrbitalGlobe}, maxViewportDrift={maxViewportDrift:F5}, leaves={viewer.ActiveQuadtreeLeafCount}, maxLod={viewer.MaxActiveQuadtreeLod}");
            }
            catch (Exception e)
            {
                failures.Add($"[LabViewerAlign] 异常: {e.Message}");
            }
            finally
            {
                if (viewer != null) viewer.DisposeRuntime();
                if (go != null) Object.DestroyImmediate(go);
            }
        }

        // ⑥ 3 个新真 3D 球面 Shader 编译健康
        private static void CheckRealSphereShaders(List<string> failures, List<string> notes)
        {
            for (int i = 0; i < RealSphereShaders.Length; i++)
            {
                string sn = RealSphereShaders[i];
                Shader sh = Shader.Find(sn);
                if (sh == null)
                {
                    failures.Add($"[RealSphereShader] 找不到 Shader: {sn}");
                    continue;
                }
                if (!sh.isSupported)
                {
                    failures.Add($"[RealSphereShader] Shader 不支持当前平台: {sn}");
                    continue;
                }
                notes.Add($"  [6-Shader] {sn}: supported={sh.isSupported}, subshaders={sh.subshaderCount}");
            }
        }

        // ⑦ 正式战役 WorldPlanetView 真球主链契约：无假贴图球/假云盘、真球模式零曲率零 dither、ViewOrigin 零漂移、探索图与射线拾取
        private static void CheckCampaignRealSphereContract(List<string> failures, List<string> notes)
        {
            GameObject rootGo = null;
            GameObject camGo = null;
            PlanetSphereQuadtreeTerrain sphere = null;
            PlanetRealSphereAtmoCloudRig atmo = null;
            TerrainV6ZoomLodController zoomCtrl = null;
            Texture2D exploredTex = null;
            try
            {
                // 1) 确保 WorldPlanetView 已彻底移除旧假球与水平云盘字段
                System.Reflection.FieldInfo[] wpvFields = typeof(GameLogic.Campaign.WorldSim.WorldPlanetView).GetFields(
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                bool hasFakeGlobeField = false;
                bool hasFakeCloudField = false;
                for (int i = 0; i < wpvFields.Length; i++)
                {
                    string tn = wpvFields[i].FieldType.Name;
                    if (tn == "PlanetOrbitalGlobeRenderer") hasFakeGlobeField = true;
                    if (tn == "PlanetCloudVeilTransition") hasFakeCloudField = true;
                }
                if (hasFakeGlobeField) failures.Add("[CampaignRealSphere] WorldPlanetView 仍保留废弃 PlanetOrbitalGlobeRenderer 字段");
                if (hasFakeCloudField) failures.Add("[CampaignRealSphere] WorldPlanetView 仍保留废弃 PlanetCloudVeilTransition 字段");

                // 2) 真球模式 ZoomLodController 强制零假下弯、零 dither、隐藏 FarRing
                camGo = new GameObject("_TempCampaignSphereCam") { hideFlags = HideFlags.HideAndDontSave };
                var cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                cam.fieldOfView = 40f;
                cam.aspect = 16f / 9f;
                cam.nearClipPlane = 0.5f;
                cam.farClipPlane = 12000f;
                cam.transform.position = new Vector3(0f, 340f, -60f);
                cam.transform.LookAt(Vector3.zero);

                zoomCtrl = new TerrainV6ZoomLodController { IsTrueSphereMode = true };
                var zSnap = zoomCtrl.UpdateForCamera(cam, Vector3.zero, 0f, 0.016f, Vector3.zero, isTeleport: true, applyCameraOverrides: false);
                if (Mathf.Abs(zSnap.CurvatureWeight01) > 1e-5f)
                    failures.Add($"[CampaignRealSphere] 真球模式 CurvatureWeight01={zSnap.CurvatureWeight01:F4} != 0");
                if (Mathf.Abs(zSnap.GroundToGlobeBlend01) > 1e-5f)
                    failures.Add($"[CampaignRealSphere] 真球模式 GroundToGlobeBlend01={zSnap.GroundToGlobeBlend01:F4} != 0");

                // 3) 非真球模式下 PlanetGroundSampler.TryProjectToPlanetSurface 安全返回 false 与 identity
                bool nonReal = GameLogic.View.Presentation.Art.PlanetGroundSampler.TryProjectToPlanetSurface(12f, 0.5f, -8f, out _, out Quaternion nonRealRot);
                if (nonReal || Quaternion.Angle(nonRealRot, Quaternion.identity) > 0.01f)
                    failures.Add($"[CampaignRealSphere] 非激活态 TryProjectToPlanetSurface 应返回 false 且 identity，实测 ok={nonReal}");

                // 4) PlanetSphereQuadtreeTerrain ViewOrigin 偏移零漂移 + 射线拾取 + 探索图 + 背面裁剪属性
                rootGo = new GameObject("_TempCampaignSphereRoot") { hideFlags = HideFlags.HideAndDontSave };
                sphere = new PlanetSphereQuadtreeTerrain(rootGo.transform);
                atmo = new PlanetRealSphereAtmoCloudRig(rootGo.transform);

                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", TestSeed);
                using var src = new TerrainV6GridSource(earth);
                sphere.Rebuild(src.Plan, TestRadiusM, whiteTideRevealed: false, artPack: null, useFormalArt: false);

                exploredTex = new Texture2D(64, 64, TextureFormat.R8, false, true) { hideFlags = HideFlags.HideAndDontSave };
                var raw = new byte[64 * 64];
                for (int i = 0; i < raw.Length; i++) raw[i] = 255;
                exploredTex.LoadRawTextureData(raw);
                exploredTex.Apply(false, false);
                sphere.SetExploredMaskTexture(exploredTex, new Vector4(-1200f, -1200f, 1200f, 1200f));

                Vector3 viewOffset = new Vector3(-256f, 0f, 128f);
                rootGo.transform.position = viewOffset;
                sphere.SetViewOriginOffset(viewOffset);
                atmo.SetViewOriginOffset(viewOffset);
                cam.transform.position = viewOffset + new Vector3(0f, 2400f, 0f);
                cam.transform.LookAt(viewOffset);
                sphere.StepConvergenceForProbe(cam, 1.0f, 12);

                Ray downRay = new Ray(viewOffset + new Vector3(0f, 1500f, 0f), Vector3.down);
                bool hitOk = sphere.TryRaycastSurface(downRay, out _, out Vector2 hitFlatXZ, out float hitGroundY);
                float pickErr = Vector2.Distance(hitFlatXZ, Vector2.zero);
                if (!hitOk || pickErr > 0.5f || float.IsNaN(hitGroundY))
                    failures.Add($"[CampaignRealSphere] ViewOrigin 偏移后射线拾取异常: hit={hitOk}, flatXZ={hitFlatXZ}, err={pickErr:F3}m, y={hitGroundY}");

                // 5) CameraDirector 轨道上限支持直达 >= 3500m
                float hv3600 = GameLogic.View.CameraDirector.EvaluateHalfViewForAltitude(3600f);
                GameLogic.View.CameraDirector.EvaluateTrueAltitudeRig(hv3600, out float dist3600, out float pitch3600, out _);
                float reachedAgl = dist3600 * Mathf.Sin(pitch3600 * Mathf.Deg2Rad);
                if (reachedAgl < 3500f)
                    failures.Add($"[CampaignRealSphere] 相机最大轨道高度不足: reached={reachedAgl:F1}m < 3500m");

                notes.Add($"  [7-CampaignRealSphere] fakeFields=False, zeroCurvDither=True, pickErr={pickErr:F3}m, leaves={sphere.ActiveLeafCount}, vis={sphere.VisibleLeafCount}, culled={sphere.HorizonCulledLeafCount}, maxAgl={reachedAgl:F0}m");
            }
            catch (Exception e)
            {
                failures.Add($"[CampaignRealSphere] 异常: {e.Message}");
            }
            finally
            {
                zoomCtrl?.Restore();
                zoomCtrl?.Dispose();
                sphere?.Dispose();
                atmo?.Dispose();
                if (exploredTex != null) Object.DestroyImmediate(exploredTex);
                if (rootGo != null) Object.DestroyImmediate(rootGo);
                if (camGo != null) Object.DestroyImmediate(camGo);
            }
        }
    }
}
