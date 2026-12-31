using System;
using System.Collections.Generic;
using System.Diagnostics;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// GenV6 俯视穿云与星球全尺度缩放自动化自检。
    /// 覆盖 6 项硬断言（全部使用独立临时对象，零场景污染）：
    /// 1. 五档滞回状态机升降防抖（±8% 死区，0→1→2→3→4→3→2→1→0）；
    /// 2. 55° 俯视地面梯形视锥裁剪率（>= 45%）；
    /// 3. T2 (120m) / T3 (350m) 高空硬熔断开关；
    /// 4. PlanetCloudVeilTransition 满遮窗口原子切换与下行预热；
    /// 5. PlanetOrbitalGlobeRenderer 防剧透硬锁（FGR-GEN-041：揭示前白潮像素=0，揭示后>0）；
    /// 6. 7 个核心 Shader 编译健康（isSupported + 0 Error / 0 Warning + PlanetWaterV6 双 SubShader）。
    /// </summary>
    public static class FgTerrainZoomScaleSelfCheck
    {
        private const uint TestSeed = 20261228u;
        private const float StepMaxDeltaM = 25f;

        private static readonly string[] CoreShaders =
        {
            "BinGames/Terrain/PlanetGrassV6",
            "BinGames/Terrain/PlanetGroundV6",
            "BinGames/Terrain/PlanetWaterV6",
            "BinGames/Terrain/PlanetFarRingV6",
            "BinGames/Terrain/PlanetFoliageV6",
            PlanetCloudVeilTransition.CloudVeilShaderName,
            PlanetOrbitalGlobeRenderer.GlobeShaderName,
        };

        [MenuItem("QA/Terrain/GenV6 俯视穿云与星球全尺度缩放自检", false, 320)]
        public static void RunMenu()
        {
            bool ok = RunAll(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
        }

        public static void RunBatch()
        {
            bool ok = RunAll(out string report);
            Debug.Log(report);
            if (!ok)
            {
                EditorApplication.Exit(1);
            }
        }

        public static bool RunAll(out string report)
        {
            var failures = new List<string>();
            var notes = new List<string>();
            var sw = Stopwatch.StartNew();

            CheckZoomTierHysteresis(failures, notes);
            CheckTopDownFrustumCulling(failures, notes);
            CheckHighAltitudeKillSwitches(failures, notes);
            CheckCloudVeilAtomicSwitch(failures, notes);
            CheckOrbitalGlobeAntiSpoiler(failures, notes);
            CheckCoreShadersHealth(failures, notes);

            sw.Stop();
            bool passed = failures.Count == 0;
            report = $"[FgTerrainZoomScaleSelfCheck] {(passed ? "PASS" : "FAIL")} ({sw.ElapsedMilliseconds}ms) | " +
                     $"failures={failures.Count}\n" +
                     string.Join("\n", notes) +
                     (failures.Count > 0 ? "\nFailures:\n - " + string.Join("\n - ", failures) : string.Empty);
            return passed;
        }

        private static GameObject CreateTempCamera(float fov, float aspect, out Camera cam)
        {
            var go = new GameObject("_TempZoomScaleProbeCam")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            cam = go.AddComponent<Camera>();
            cam.enabled = false;
            cam.orthographic = false;
            cam.fieldOfView = fov;
            cam.aspect = aspect;
            cam.nearClipPlane = 0.5f;
            cam.farClipPlane = 3200f;
            return go;
        }

        private static void PlaceCameraAtAltitude(Camera cam, float agl, float pitchDeg = 55f)
        {
            float rad = Mathf.Clamp(pitchDeg, 10f, 89f) * Mathf.Deg2Rad;
            float horiz = agl / Mathf.Tan(rad);
            cam.transform.position = new Vector3(0f, agl, -horiz);
            cam.transform.LookAt(Vector3.zero);
        }

        /// <summary>
        /// 按 <= 25m 步长连续推进高度，避免触发 Controller 内 50m 位移 poseJump→forceImmediate，
        /// 从而真实检验 ±8% 滞回死区。
        /// </summary>
        private static TerrainV6ZoomLodSnapshot AdvanceSmoothToAltitude(
            TerrainV6ZoomLodController ctrl,
            Camera cam,
            ref float currentAgl,
            float targetAgl,
            float pitchDeg = 55f)
        {
            TerrainV6ZoomLodSnapshot snap = default;
            int safety = 0;
            while (safety++ < 128)
            {
                float diff = targetAgl - currentAgl;
                if (Mathf.Abs(diff) <= StepMaxDeltaM)
                {
                    currentAgl = targetAgl;
                    PlaceCameraAtAltitude(cam, currentAgl, pitchDeg);
                    snap = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: false, applyCameraOverrides: false);
                    break;
                }
                currentAgl += Mathf.Sign(diff) * StepMaxDeltaM;
                PlaceCameraAtAltitude(cam, currentAgl, pitchDeg);
                snap = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: false, applyCameraOverrides: false);
            }
            return snap;
        }

        // ① 五档滞回状态机升降防抖
        private static void CheckZoomTierHysteresis(List<string> failures, List<string> notes)
        {
            GameObject camGo = null;
            TerrainV6ZoomLodController ctrl = null;
            try
            {
                camGo = CreateTempCamera(40f, 16f / 9f, out Camera cam);
                ctrl = new TerrainV6ZoomLodController();

                // 基准边界 28/85/260/680，±8% 滞回上/下阈：
                // 0↔1: [25.76, 30.24], 1↔2: [78.20, 91.80], 2↔3: [239.20, 280.80], 3↔4: [625.60, 734.40]
                // 注：700m 处于 T3→T4 死区内（700 < 734.4），故在 700 断言停留 T3，再升至 750 断言进入 T4，确保完整覆盖 0→1→2→3→4→3→2→1→0。
                (float agl, int expectTier, string tag)[] seq =
                {
                    (15f,   0, "init T0"),
                    (28.5f, 0, "deadzone 0->1 hold"),
                    (31f,   1, "up T1"),
                    (86f,   1, "deadzone 1->2 hold"),
                    (94f,   2, "up T2"),
                    (265f,  2, "deadzone 2->3 hold"),
                    (285f,  3, "up T3"),
                    (700f,  3, "deadzone 3->4 hold"),
                    (750f,  4, "up T4"),
                    (650f,  4, "deadzone 4->3 hold"),
                    (610f,  3, "down T3"),
                    (250f,  3, "deadzone 3->2 hold"),
                    (230f,  2, "down T2"),
                    (82f,   2, "deadzone 2->1 hold"),
                    (75f,   1, "down T1"),
                    (25f,   0, "down T0"),
                };

                float curAgl = 15f;
                PlaceCameraAtAltitude(cam, curAgl, 89f); // 近似垂直，保证步进位移仅由高度主导 < 50m
                TerrainV6ZoomLodSnapshot initSnap = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: true, applyCameraOverrides: false);
                var transitions = new List<int> { initSnap.Tier };

                for (int i = 0; i < seq.Length; i++)
                {
                    TerrainV6ZoomLodSnapshot snap = i == 0
                        ? initSnap
                        : AdvanceSmoothToAltitude(ctrl, cam, ref curAgl, seq[i].agl, pitchDeg: 89f);

                    if (snap.Tier != seq[i].expectTier)
                    {
                        failures.Add($"[TierHysteresis] agl={seq[i].agl}m ({seq[i].tag}): expected T{seq[i].expectTier}, got T{snap.Tier}");
                    }
                    if (transitions[transitions.Count - 1] != snap.Tier)
                    {
                        transitions.Add(snap.Tier);
                    }
                }

                string path = string.Join("->", transitions);
                const string expectedPath = "0->1->2->3->4->3->2->1->0";
                if (path != expectedPath)
                {
                    failures.Add($"[TierHysteresis] 状态序列不匹配: actual={path}, expected={expectedPath}");
                }
                notes.Add($"  [1-Hysteresis] seq={path}");
            }
            catch (Exception e)
            {
                failures.Add($"[TierHysteresis] 异常: {e.Message}");
            }
            finally
            {
                ctrl?.Restore();
                ctrl?.Dispose();
                if (camGo != null) Object.DestroyImmediate(camGo);
            }
        }

        // ② 俯视地面梯形视锥裁剪率
        private static void CheckTopDownFrustumCulling(List<string> failures, List<string> notes)
        {
            GameObject camGo = null;
            TerrainV6ZoomLodController ctrl = null;
            try
            {
                camGo = CreateTempCamera(40f, 16f / 9f, out Camera cam);
                PlaceCameraAtAltitude(cam, 45f, 55f);
                ctrl = new TerrainV6ZoomLodController();
                TerrainV6ZoomLodSnapshot snap = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: true, applyCameraOverrides: false);

                if (!snap.HasGroundFrustum)
                {
                    failures.Add("[FrustumCull] 55°/45m 俯视未生成有效地面梯形视锥");
                    return;
                }

                // 13×13 地形 Chunk（32m/块）
                const int chunkHalf = 6;
                const float chunkSize = 32f;
                int chunkTotal = (chunkHalf * 2 + 1) * (chunkHalf * 2 + 1);
                int chunkCulled = 0;
                for (int cz = -chunkHalf; cz <= chunkHalf; cz++)
                {
                    for (int cx = -chunkHalf; cx <= chunkHalf; cx++)
                    {
                        float minX = cx * chunkSize - chunkSize * 0.5f;
                        float minZ = cz * chunkSize - chunkSize * 0.5f;
                        if (!snap.IntersectsAabbXZ(minX, minZ, minX + chunkSize, minZ + chunkSize))
                        {
                            chunkCulled++;
                        }
                    }
                }
                float chunkCullRatio = chunkCulled / (float)chunkTotal;

                // 16m 草海瓦片（覆盖半径 118m 圆盘）
                const float tileSize = 16f;
                const int tileHalf = 8; // 8*16 = 128m >= 118m
                const float r2 = 118f * 118f;
                int tileTotal = 0;
                int tileCulled = 0;
                for (int tz = -tileHalf; tz <= tileHalf; tz++)
                {
                    for (int tx = -tileHalf; tx <= tileHalf; tx++)
                    {
                        float cx = tx * tileSize;
                        float cz = tz * tileSize;
                        if (cx * cx + cz * cz > r2) continue;
                        tileTotal++;
                        if (!snap.IntersectsAabbXZ(cx - tileSize * 0.5f, cz - tileSize * 0.5f, cx + tileSize * 0.5f, cz + tileSize * 0.5f))
                        {
                            tileCulled++;
                        }
                    }
                }
                float tileCullRatio = tileTotal > 0 ? tileCulled / (float)tileTotal : 0f;

                if (chunkCullRatio < 0.45f)
                {
                    failures.Add($"[FrustumCull] 13x13 Chunk 剔除率不足: {chunkCullRatio:P1} ({chunkCulled}/{chunkTotal}) < 45%");
                }
                if (tileCullRatio < 0.45f)
                {
                    failures.Add($"[FrustumCull] 16m 草海瓦片剔除率不足: {tileCullRatio:P1} ({tileCulled}/{tileTotal}) < 45%");
                }
                notes.Add($"  [2-FrustumCull] chunks={chunkCulled}/{chunkTotal} ({chunkCullRatio:P1}), grassTiles={tileCulled}/{tileTotal} ({tileCullRatio:P1}), quad=({snap.QuadMinXZ.x:F1},{snap.QuadMinXZ.y:F1})..({snap.QuadMaxXZ.x:F1},{snap.QuadMaxXZ.y:F1})");
            }
            catch (Exception e)
            {
                failures.Add($"[FrustumCull] 异常: {e.Message}");
            }
            finally
            {
                ctrl?.Restore();
                ctrl?.Dispose();
                if (camGo != null) Object.DestroyImmediate(camGo);
            }
        }

        // ③ 高空硬熔断开关
        private static void CheckHighAltitudeKillSwitches(List<string> failures, List<string> notes)
        {
            GameObject camGo = null;
            TerrainV6ZoomLodController ctrl = null;
            try
            {
                camGo = CreateTempCamera(40f, 16f / 9f, out Camera cam);
                ctrl = new TerrainV6ZoomLodController();

                PlaceCameraAtAltitude(cam, 120f, 75f);
                TerrainV6ZoomLodSnapshot t2 = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: true, applyCameraOverrides: false);
                if (t2.Tier != 2) failures.Add($"[KillSwitch] 120m 应为 T2，实测 T{t2.Tier}");
                if (!t2.GrassDisabled) failures.Add("[KillSwitch] T2(120m) GrassDisabled 应为 true");
                if (!t2.AquaticDisabled) failures.Add("[KillSwitch] T2(120m) AquaticDisabled 应为 true");
                if (!t2.TrampleSuspended) failures.Add("[KillSwitch] T2(120m) TrampleSuspended 应为 true");
                if (t2.WaterComputeTier < 2) failures.Add($"[KillSwitch] T2(120m) WaterComputeTier={t2.WaterComputeTier} < 2");
                if (!t2.UseTreeImpostor) failures.Add("[KillSwitch] T2(120m) UseTreeImpostor 应为 true");
                if (t2.ShadowDistanceOverride > 0f) failures.Add($"[KillSwitch] T2(120m) ShadowDistanceOverride={t2.ShadowDistanceOverride} > 0");
                if (t2.DynamicLod0Cheb != 0) failures.Add($"[KillSwitch] T2(120m) DynamicLod0Cheb={t2.DynamicLod0Cheb} != 0");

                PlaceCameraAtAltitude(cam, 350f, 82f);
                TerrainV6ZoomLodSnapshot t3 = ctrl.UpdateForCamera(cam, Vector3.zero, 0f, 1f / 60f, Vector3.zero, isTeleport: true, applyCameraOverrides: false);
                if (t3.Tier != 3) failures.Add($"[KillSwitch] 350m 应为 T3，实测 T{t3.Tier}");
                if (!t3.HideAllEcoProps) failures.Add("[KillSwitch] T3(350m) HideAllEcoProps 应为 true");

                notes.Add($"  [3-KillSwitch] T2(120m) grassOff={t2.GrassDisabled}, aqOff={t2.AquaticDisabled}, trampleOff={t2.TrampleSuspended}, waterTier={t2.WaterComputeTier}, imp={t2.UseTreeImpostor}, shd={t2.ShadowDistanceOverride}, lod0={t2.DynamicLod0Cheb} | T3(350m) ecoOff={t3.HideAllEcoProps}");
            }
            catch (Exception e)
            {
                failures.Add($"[KillSwitch] 异常: {e.Message}");
            }
            finally
            {
                ctrl?.Restore();
                ctrl?.Dispose();
                if (camGo != null) Object.DestroyImmediate(camGo);
            }
        }

        // ④ 穿云云幕满遮原子切换
        private static void CheckCloudVeilAtomicSwitch(List<string> failures, List<string> notes)
        {
            PlanetCloudVeilTransition veil = null;
            try
            {
                veil = new PlanetCloudVeilTransition(null);
                var switchEvents = new List<bool>(4);
                int prewarmEvents = 0;
                veil.OnOpaqueCloudSwitch += toOrbit => switchEvents.Add(toOrbit);
                veil.OnDescentPrewarmRequested += _ => prewarmEvents++;

                float[] seq = { 200f, 280f, 360f, 440f, 580f, 750f, 560f, 430f, 390f, 200f };
                float peakOpacity = 0f;
                for (int i = 0; i < seq.Length; i++)
                {
                    veil.UpdateForAltitude(seq[i], Vector3.zero, null, 0.8f, 1f / 60f);
                    if (veil.CloudVeilOpacity > peakOpacity)
                    {
                        peakOpacity = veil.CloudVeilOpacity;
                    }
                }

                if (peakOpacity < 0.98f)
                {
                    failures.Add($"[CloudVeil] 满遮窗峰值 opacity={peakOpacity:F3} < 0.98");
                }
                if (veil.SwitchToOrbitCount != 1)
                {
                    failures.Add($"[CloudVeil] SwitchToOrbitCount={veil.SwitchToOrbitCount} != 1");
                }
                if (veil.SwitchToGroundCount != 1)
                {
                    failures.Add($"[CloudVeil] SwitchToGroundCount={veil.SwitchToGroundCount} != 1");
                }
                if (veil.DescentPrewarmCount < 1 || prewarmEvents < 1)
                {
                    failures.Add($"[CloudVeil] 下行预热未触发: count={veil.DescentPrewarmCount}, events={prewarmEvents}");
                }
                if (veil.IsInOrbitSpace)
                {
                    failures.Add("[CloudVeil] 回落至 200m 后 IsInOrbitSpace 仍为 true");
                }
                if (veil.CloudVeilOpacity >= 0.05f)
                {
                    failures.Add($"[CloudVeil] 回落至 200m 后 CloudVeilOpacity={veil.CloudVeilOpacity:F3} >= 0.05");
                }
                if (switchEvents.Count != 2 || !switchEvents[0] || switchEvents[1])
                {
                    failures.Add($"[CloudVeil] OnOpaqueCloudSwitch 事件序列异常: count={switchEvents.Count}");
                }

                notes.Add($"  [4-CloudVeil] peakOpacity={peakOpacity:F3}, toOrbit={veil.SwitchToOrbitCount}, toGround={veil.SwitchToGroundCount}, prewarm={veil.DescentPrewarmCount}, endOrbit={veil.IsInOrbitSpace}, endOpacity={veil.CloudVeilOpacity:F3}");
            }
            catch (Exception e)
            {
                failures.Add($"[CloudVeil] 异常: {e.Message}");
            }
            finally
            {
                veil?.Dispose();
            }
        }

        // ⑤ 3D 星球防剧透硬锁（FGR-GEN-041）
        private static void CheckOrbitalGlobeAntiSpoiler(List<string> failures, List<string> notes)
        {
            Texture2D hiddenTex = null;
            Texture2D shownTex = null;
            try
            {
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", TestSeed);
                using var source = new TerrainV6GridSource(earth);
                TerrainV6MacroPlan plan = source.Plan;

                hiddenTex = PlanetOrbitalGlobeRenderer.BakePlanetMacroTextureForTest(plan, whiteTideRevealed: false, out int hiddenWtCount, 256, 128);
                shownTex = PlanetOrbitalGlobeRenderer.BakePlanetMacroTextureForTest(plan, whiteTideRevealed: true, out int shownWtCount, 256, 128);

                if (hiddenTex == null || shownTex == null)
                {
                    failures.Add("[OrbitalAntiSpoiler] BakePlanetMacroTextureForTest 返回 null 纹理");
                    return;
                }
                if (hiddenWtCount != 0)
                {
                    failures.Add($"[OrbitalAntiSpoiler] FGR-GEN-041 违例！揭示前 whiteTidePixelCount={hiddenWtCount} != 0");
                }
                if (shownWtCount <= 0)
                {
                    failures.Add($"[OrbitalAntiSpoiler] 揭示后 whiteTidePixelCount={shownWtCount} <= 0（未渲染白潮区域）");
                }

                Color32[] pxHidden = hiddenTex.GetPixels32();
                Color32[] pxShown = shownTex.GetPixels32();
                int diffPixels = 0;
                int len = Math.Min(pxHidden.Length, pxShown.Length);
                for (int i = 0; i < len; i++)
                {
                    if (pxHidden[i].r != pxShown[i].r || pxHidden[i].g != pxShown[i].g || pxHidden[i].b != pxShown[i].b)
                    {
                        diffPixels++;
                    }
                }
                if (diffPixels <= 0)
                {
                    failures.Add("[OrbitalAntiSpoiler] 揭示前后星球 Macro 纹理像素完全相同");
                }

                notes.Add($"  [5-AntiSpoiler] hiddenWt={hiddenWtCount}, shownWt={shownWtCount}, diffPixels={diffPixels}/{len}");
            }
            catch (Exception e)
            {
                failures.Add($"[OrbitalAntiSpoiler] 异常: {e.Message}");
            }
            finally
            {
                if (hiddenTex != null) Object.DestroyImmediate(hiddenTex);
                if (shownTex != null) Object.DestroyImmediate(shownTex);
            }
        }

        // ⑥ 7 个核心 Shader 编译健康检查
        private static void CheckCoreShadersHealth(List<string> failures, List<string> notes)
        {
            int okCount = 0;
            for (int i = 0; i < CoreShaders.Length; i++)
            {
                string sn = CoreShaders[i];
                Shader sh = Shader.Find(sn);
                if (sh == null)
                {
                    failures.Add($"[ShaderHealth] 找不到 Shader: {sn}");
                    continue;
                }
                if (!sh.isSupported)
                {
                    failures.Add($"[ShaderHealth] Shader 不支持当前平台: {sn}");
                    continue;
                }
                if (sn == "BinGames/Terrain/PlanetWaterV6" && sh.subshaderCount != 2)
                {
                    failures.Add($"[ShaderHealth] PlanetWaterV6 subshaderCount={sh.subshaderCount} != 2");
                }

                int errCount = 0;
                int warnCount = 0;
                ShaderMessage[] msgs = ShaderUtil.GetShaderMessages(sh);
                if (msgs != null)
                {
                    for (int m = 0; m < msgs.Length; m++)
                    {
                        if (msgs[m].severity == ShaderCompilerMessageSeverity.Error)
                        {
                            errCount++;
                            failures.Add($"[ShaderHealth][Error] {sn} ({msgs[m].platform}:L{msgs[m].line}): {msgs[m].message}");
                        }
                        else if (msgs[m].severity == ShaderCompilerMessageSeverity.Warning)
                        {
                            warnCount++;
                            failures.Add($"[ShaderHealth][0-Warning Gate] {sn} ({msgs[m].platform}:L{msgs[m].line}): {msgs[m].message}");
                        }
                    }
                }
                if (errCount == 0 && warnCount == 0)
                {
                    okCount++;
                }
                notes.Add($"  [6-Shader] {sn}: supported={sh.isSupported}, subshaders={sh.subshaderCount}, errors={errCount}, warnings={warnCount}");
            }
            if (okCount != CoreShaders.Length)
            {
                notes.Add($"  [6-Shader] healthy={okCount}/{CoreShaders.Length}");
            }
        }
    }
}
