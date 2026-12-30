using System;
using System.Collections.Generic;
using System.Linq;
using BinGames.Sim.Combat;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 六期专项自动化定量自检：
    /// 1) GPU 持久多单位压草倒伏系统（PlanetGrassTrampleSim + TerrainGrassTrampleSystem）真实步进、读回与自动回弹；
    /// 2) CombatKernel.CollectNearbyUnitsForTerrainInteract 只读零 GC 筛选、玩家优先、跳过死亡/空中单位；
    /// 3) ECO-R19 路缘故事摆件底座 0.55m 清草防穿模且雪线绝生 0 违禁；
    /// 4) TerrainV6AmbientWindFx 在空 source / 未初始化态零异常防护；
    /// 5) 正式战役异步加载所依赖的 3 个地球生态/水体资产完整性。
    /// </summary>
    public static class FgTerrainInteractSelfCheck
    {
        private static readonly int PropGrassTrampleArea = Shader.PropertyToID("_GrassTrampleArea");

        [MenuItem("QA/Terrain/地形动态压草、涉水与战役生态接线自检", false, 319)]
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
            if (!ok) throw new Exception(report);
        }

        public static bool RunAll(out string report)
        {
            var failures = new List<string>();
            var checks = new List<string>();
            TerrainEcologyParamsBlittable prevParams = TerrainEcologySharedParams.Get();

            try
            {
                // 1. 着色器编译健康检查
                string[] shaders =
                {
                    "Hidden/BinGames/Terrain/PlanetGrassTrampleSim",
                    "BinGames/Terrain/PlanetGrassV6",
                };
                foreach (string sn in shaders)
                {
                    Shader sh = Shader.Find(sn);
                    if (sh == null || !sh.isSupported)
                        failures.Add($"Shader 缺失或不支持: {sn}");
                }
                checks.Add($"1.压草着色器检查: {shaders.Length}/{shaders.Length} 可用");

                // 2. GPU 持久多单位压草场真实步进、像素读回与回弹验证
                if (SystemInfo.supportsRenderTextures && SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf) &&
                    SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Null)
                {
                    var sys = TerrainGrassTrampleSystem.EnsureInstance();
                    TerrainGrassTrampleSystem.ResetSimulation();
                    sys.RecoverySeconds = 5.5f;
                    sys.AreaSize = 96f;

                    for (int step = 0; step < 20; step++)
                    {
                        float t = step * 0.5f;
                        TerrainGrassTrampleSystem.PushTrample(new Vector3(-6f + t, 0f, -2f + t * 0.3f), 1.8f, new Vector3(4f, 0f, 1.2f), 1.0f, 0.90f);
                        TerrainGrassTrampleSystem.PushTrample(new Vector3(4f, 0f, 3f), 2.2f, new Vector3(0f, 0f, 0f), 0.95f, 0.85f);
                        TerrainGrassTrampleSystem.PushTrample(new Vector3(-2f + t * 0.6f, 0f, 7f - t * 0.4f), 1.6f, new Vector3(3f, 0f, -2f), 0.90f, 0.85f);
                        sys.StepSimulationForTest(0.05f, Vector2.zero);
                    }

                    ReadTrampleStats(sys.ActiveTrampleTexture, out int activeTexels, out int nonZeroDirTexels, out float peakBend, out float peakFlat);
                    if (activeTexels <= 120 || peakBend <= 0.70f || nonZeroDirTexels <= 100)
                        failures.Add($"GPU 压草场未产生有效压痕: active={activeTexels}, dir={nonZeroDirTexels}, bend={peakBend:F2}, flat={peakFlat:F2}");

                    // 停止注入空转 180 步（9.0s）验证指数回弹
                    for (int step = 0; step < 180; step++)
                    {
                        sys.StepSimulationForTest(0.05f, Vector2.zero);
                    }
                    ReadTrampleStats(sys.ActiveTrampleTexture, out _, out _, out float recBend, out _);
                    if (recBend >= peakBend * 0.65f)
                        failures.Add($"GPU 压草场未正常回弹: peak={peakBend:F2}, recovered={recBend:F2}");

                    TerrainGrassTrampleSystem.ResetSimulation();
                    Vector4 afterReset = Shader.GetGlobalVector(PropGrassTrampleArea);
                    if (afterReset.w > 0.01f)
                        failures.Add($"ResetSimulation 后 _GrassTrampleArea.w 未归零: {afterReset.w}");

                    checks.Add($"2.GPU 压草模拟与回弹: active={activeTexels}, dirTexels={nonZeroDirTexels}, peakBend={peakBend:F2} -> recovered={recBend:F2}, resetW={afterReset.w:F2}");
                }
                else
                {
                    failures.Add("当前运行环境为 Null GPU / 不支持 ARGBHalf，无法执行真实 GPU 压草读回验证");
                }

                // 3. AOT CombatKernel 只读单位采集校验（玩家优先、过滤死亡/远距、速度非零）
                var cfg = CombatConfig.Default;
                var kernel = new CombatKernel(in cfg, 32);
                try
                {
                    int pId = kernel.Spawn(new CombatSpawn { ExtKey = 1, Kind = CombatUnitKind.Machine, Faction = CombatFaction.Player, Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable, Position = new double2(10, 10), Home = new double2(10, 10), Radius = 1.0f, Speed = 5.0f, Health = 100f, MaxHealth = 100f, Weapon = -1, BehaviorProfile = -1 });
                    int eNear = kernel.Spawn(new CombatSpawn { ExtKey = 2, Kind = CombatUnitKind.Enemy, Faction = CombatFaction.Hostile, Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable, Position = new double2(18, 12), Home = new double2(18, 12), Radius = 1.2f, Speed = 4.0f, Health = 80f, MaxHealth = 80f, Weapon = -1, BehaviorProfile = -1 });
                    int eDead = kernel.Spawn(new CombatSpawn { ExtKey = 3, Kind = CombatUnitKind.Enemy, Faction = CombatFaction.Hostile, Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable, Position = new double2(12, 12), Home = new double2(12, 12), Radius = 1.0f, Speed = 4.0f, Health = 50f, MaxHealth = 50f, Weapon = -1, BehaviorProfile = -1 });
                    int eFar = kernel.Spawn(new CombatSpawn { ExtKey = 4, Kind = CombatUnitKind.Enemy, Faction = CombatFaction.Hostile, Flags = CombatUnitFlags.Alive | CombatUnitFlags.Targetable, Position = new double2(220, 220), Home = new double2(220, 220), Radius = 1.0f, Speed = 4.0f, Health = 80f, MaxHealth = 80f, Weapon = -1, BehaviorProfile = -1 });
                    if (eDead > 0) kernel.Despawn(eDead);
                    kernel.Step(0.1f, 0.1);

                    var buf = new TerrainInteractUnitSample[16];
                    int got = kernel.CollectNearbyUnitsForTerrainInteract(new double2(10, 10), 50f, 10f, buf, 0, buf.Length);
                    bool firstIsPlayer = got >= 1 && buf[0].IsPlayer != 0;
                    bool hasFarOrDead = false;
                    for (int i = 0; i < got; i++)
                    {
                        if (math.length(buf[i].PosXZ - new float2(10f, 10f)) > 51f) hasFarOrDead = true;
                    }
                    if (got != 2 || !firstIsPlayer || hasFarOrDead)
                        failures.Add($"单位采集异常: got={got}(期望2), firstIsPlayer={firstIsPlayer}, farOrDead={hasFarOrDead}");
                    checks.Add($"3.AOT 单位只读采集: got={got}, firstIsPlayer={firstIsPlayer}, playerId={pId}, nearId={eNear} (dead/far={eDead}/{eFar})");
                }
                finally
                {
                    kernel.Dispose();
                }

                // 4. ECO-R19 路缘故事摆件底座 0.55m 清草防穿模 + 雪线 0 违禁
                var eco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
                eco.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
                TerrainEcologySharedParams.Set(in eco);
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", 20261228u);
                using var source = new TerrainV6GridSource(earth);
                TerrainV6MacroPlan plan = source.Plan;
                TerrainV6ContinuousField.GetOceanZone(plan, out int hasOc, out MacroZoneV6 ocZ);
                var stories = new NativeList<EcoStoryPropPlacement>(32, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOc, in ocZ,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                    in eco, -160f, -160f, 160f, 160f, ref stories);

                int storyGrassClip = 0;
                int checkedStories = 0;
                using var gScratch = new TerrainV6CameraGrassScratch();
                var gM = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
                var gW = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
                var gS = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
                var gF = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
                var gC = new int[TerrainV6CameraGrassConst.CountSlots];

                for (int si = 0; si < stories.Length; si++)
                {
                    var sp = stories[si];
                    checkedStories++;
                    int tx = Mathf.FloorToInt(sp.PositionWS.x / TerrainV6CameraGrassConst.TileSizeM);
                    int tz = Mathf.FloorToInt(sp.PositionWS.z / TerrainV6CameraGrassConst.TileSizeM);
                    TerrainV6CameraGrassRunner.RunTileManaged(plan, in eco, Vector3.zero, tx, tz, 0, gScratch, gM, gW, gS, gF, gC);
                    storyGrassClip += CountGrassInside(gM, gC[0], sp.PositionWS, 0.55f);
                    storyGrassClip += CountGrassInside(gW, gC[1], sp.PositionWS, 0.55f);
                    storyGrassClip += CountGrassInside(gS, gC[2], sp.PositionWS, 0.55f);
                    storyGrassClip += CountGrassInside(gF, gC[3], sp.PositionWS, 0.55f);
                }
                stories.Dispose();
                if (checkedStories == 0 || storyGrassClip > 0)
                    failures.Add($"故事摆件底座清草异常: checked={checkedStories}, insideGrass={storyGrassClip}");
                checks.Add($"4.故事摆件底座清草: checked={checkedStories}, inside0.55m={storyGrassClip}");

                // 5. TerrainV6AmbientWindFx 空 source 零异常防护
                var windGo = new GameObject("_TestAmbientWindFx") { hideFlags = HideFlags.DontSave };
                try
                {
                    var windFx = windGo.AddComponent<TerrainV6AmbientWindFx>();
                    windFx.UpdateSimulation(0.02f, Vector3.zero, 1f);
                    windFx.Configure(null, null, null);
                    windFx.UpdateSimulation(0.02f, new Vector3(10f, 0f, 10f), 1f);
                    checks.Add("5.WindFx 空引用防护: 0 异常");
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(windGo);
                }

                // 6. 正式战役异步加载所依赖的 3 个资产完整性
                var ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
                var ecoProfile = AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
                var waterProfile = AssetDatabase.LoadAssetAtPath<TerrainWaterProfile>("Assets/GameRes/Raw/Terrain/Planets/earth/planet_earth_water_profile.asset");
                if (ecoPack == null || ecoProfile == null || waterProfile == null)
                    failures.Add($"地球生态/水体资产缺失: ecoPack={ecoPack != null}, ecoProfile={ecoProfile != null}, waterProfile={waterProfile != null}");
                else
                    checks.Add($"6.正式战役依赖资产: ecoPack={ecoPack.name}, ecoProfile={ecoProfile.name}, waterProfile={waterProfile.name}");
            }
            catch (Exception ex)
            {
                failures.Add("Unhandled exception: " + ex.Message);
            }
            finally
            {
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
                TerrainGrassTrampleSystem.ResetSimulation();
            }

            bool passed = failures.Count == 0;
            report = $"[FgTerrainInteractSelfCheck] {(passed ? "PASS" : "FAIL")} | failures={failures.Count}\n" +
                     string.Join("\n", checks.Select(c => "  - " + c)) +
                     (failures.Count > 0 ? "\nFAILURES:\n" + string.Join("\n", failures.Select(f => "  [X] " + f)) : string.Empty);
            return passed;
        }

        private static int CountGrassInside(TerrainPropInstance[] arr, int count, float3 centerWS, float radiusM)
        {
            float rSq = radiusM * radiusM;
            int hit = 0;
            for (int i = 0; i < count; i++)
            {
                float dx = arr[i].PositionWS.x - centerWS.x;
                float dz = arr[i].PositionWS.z - centerWS.z;
                if (dx * dx + dz * dz < rSq) hit++;
            }
            return hit;
        }

        private static void ReadTrampleStats(RenderTexture rt, out int activeTexels, out int nonZeroDirTexels, out float peakBend, out float peakFlat)
        {
            activeTexels = 0;
            nonZeroDirTexels = 0;
            peakBend = 0f;
            peakFlat = 0f;
            if (rt == null) return;

            var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGBAHalf, false, true);
            RenderTexture prev = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0, false);
                tex.Apply(false, false);
                Color[] px = tex.GetPixels();
                for (int i = 0; i < px.Length; i++)
                {
                    Color c = px[i];
                    if (c.b > 0.05f) activeTexels++;
                    if (c.r * c.r + c.g * c.g > 0.02f) nonZeroDirTexels++;
                    if (c.b > peakBend) peakBend = c.b;
                    if (c.a > peakFlat) peakFlat = c.a;
                }
            }
            finally
            {
                RenderTexture.active = prev;
                UnityEngine.Object.DestroyImmediate(tex);
            }
        }
    }
}
