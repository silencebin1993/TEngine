using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// 28 号文档模块 E（非草非水地编美学与 PCG 场景摆放规则 ECO-R13 ~ ECO-R19）自动化定量自检。
    /// 全程驱动真实 TerrainV6MacroPlan 与真实 Burst Job，绝不做假字段校验。
    /// </summary>
    public static class FgTerrainCompositionSelfCheck
    {
        [MenuItem("QA/Terrain/场景构图与非草非水规则自检 (ECO-R13~R19)", false, 317)]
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
                // 1. 契约完整性：18 项新构图参数、5 个新 _Eco* Shader 全局量与双预设切换差异
                var presetA = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
                presetA.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
                var presetB = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
                presetB.ApplyCompositionStyle(TerrainCompositionStylePreset.CleanStylizedPrairie);

                if (presetA.SnowlineNoFloraY < 9.5f || presetA.RockClusterMinChildren < 2)
                    failures.Add("PresetA 默认参数异常");
                if (Mathf.Abs(presetB.OpenMeadowWhitespaceRatio - presetA.OpenMeadowWhitespaceRatio) < 0.05f ||
                    Mathf.Abs(presetB.StylizedSilhouetteSimplify - presetA.StylizedSilhouetteSimplify) < 0.30f)
                    failures.Add("PresetA/B 构图预设差异过小");

                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in presetA);
                float gSat = Shader.GetGlobalFloat(TerrainEcologyProfile.PropEcoCutbankSatScale);
                float gAmb = Shader.GetGlobalFloat(TerrainEcologyProfile.PropEcoCutbankMinAmbient);
                float gReed = Shader.GetGlobalFloat(TerrainEcologyProfile.PropEcoReedPlumeMaxSat);
                float gBare = Shader.GetGlobalFloat(TerrainEcologyProfile.PropEcoBareBreakup);
                float gSimp = Shader.GetGlobalFloat(TerrainEcologyProfile.PropEcoSilhouetteSimplify);
                if (Mathf.Abs(gSat - 0.78f) > 0.02f || Mathf.Abs(gAmb - 0.42f) > 0.02f ||
                    Mathf.Abs(gReed - 0.34f) > 0.02f || Mathf.Abs(gBare - 0.55f) > 0.02f ||
                    Mathf.Abs(gSimp - 0.35f) > 0.02f)
                {
                    failures.Add($"新 _Eco* 全局量推送异常: sat={gSat:F2} amb={gAmb:F2} reed={gReed:F2} bare={gBare:F2} simp={gSimp:F2}");
                }
                checks.Add($"1.契约与双预设: A(ws={presetA.OpenMeadowWhitespaceRatio:F2},simp={presetA.StylizedSilhouetteSimplify:F2}) vs B(ws={presetB.OpenMeadowWhitespaceRatio:F2},simp={presetB.StylizedSilhouetteSimplify:F2})");

                // 使用真实地球种子 20261228 跑全套 Burst 验证
                TerrainEcologySharedParams.Set(in presetA);
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", 20261228u);
                using var source = new TerrainV6GridSource(earth);
                TerrainV6MacroPlan plan = source.Plan;
                TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
                var runtimeOverrides = plan.RuntimeBiomeOverrides.AsArray();

                // 2. ECO-R13 开局 R25m 绝对清场与边缘聚拢门控
                var coreTrees = new NativeList<EcoTreeInstance>(32, Allocator.Temp);
                var coreStories = new NativeList<EcoStoryPropPlacement>(16, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, in runtimeOverrides, in presetA,
                    plan.Planet.CoreX - 24f, plan.Planet.CoreY - 24f, plan.Planet.CoreX + 24f, plan.Planet.CoreY + 24f, 0f, ref coreTrees);
                TerrainV6EcologySampler.CollectDeterministicRoadsideStoryPropsForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, in runtimeOverrides, in presetA,
                    plan.Planet.CoreX - 24f, plan.Planet.CoreY - 24f, plan.Planet.CoreX + 24f, plan.Planet.CoreY + 24f, ref coreStories);

                int coreViolations = 0;
                for (int i = 0; i < coreTrees.Length; i++)
                {
                    if (math.length(coreTrees[i].PosXZ - new float2(plan.Planet.CoreX, plan.Planet.CoreY)) < 22.8f) coreViolations++;
                }
                for (int i = 0; i < coreStories.Length; i++)
                {
                    if (math.length(new float2(coreStories[i].PositionWS.x - plan.Planet.CoreX, coreStories[i].PositionWS.z - plan.Planet.CoreY)) < 24.8f) coreViolations++;
                }
                coreTrees.Dispose();
                coreStories.Dispose();
                if (coreViolations > 0) failures.Add($"ECO-R13 开局 R25m 违约摆件数={coreViolations}");

                float wsOpenSum = 0f, wsEdgeSum = 0f;
                int wsN = 0;
                for (int iz = -4; iz <= 4; iz++)
                {
                    for (int ix = -4; ix <= 4; ix++)
                    {
                        float2 p = new float2(ix * 28f, iz * 28f);
                        wsOpenSum += TerrainEcologyField.EvaluateCompositionWhitespaceGate(20261228, p, 0.0f, in presetA);
                        wsEdgeSum += TerrainEcologyField.EvaluateCompositionWhitespaceGate(20261228, p, 0.90f, in presetA);
                        wsN++;
                    }
                }
                float avgOpen = wsOpenSum / wsN;
                float avgEdge = wsEdgeSum / wsN;
                if (avgEdge <= avgOpen + 0.30f)
                    failures.Add($"ECO-R13 边缘聚拢对比不足: open={avgOpen:F2} edge={avgEdge:F2}");
                checks.Add($"2.ECO-R13 留白与清场: coreViolations={coreViolations}, openProb={avgOpen:F2} vs edgeProb={avgEdge:F2}");

                // 3. ECO-R14 树林三级阶梯、同级邻树高差 >= 17.5% 与林缘灌木裙
                var allTrees = new NativeList<EcoTreeInstance>(256, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, in runtimeOverrides, in presetA,
                    -160f, -160f, 160f, 160f, 0f, ref allTrees);

                int cTier0 = 0, cTier1 = 0, cTier2 = 0;
                int sameTierClosePairs = 0;
                int sameTierDiffOk = 0;
                for (int i = 0; i < allTrees.Length; i++)
                {
                    EcoTreeInstance t = allTrees[i];
                    if (t.DeadwoodKind != 0) continue;
                    if (t.AgeCohort == 0) cTier0++;
                    else if (t.AgeCohort == 1) cTier1++;
                    else cTier2++;
                }
                for (int i = 0; i < allTrees.Length; i++)
                {
                    if (allTrees[i].DeadwoodKind != 0) continue;
                    for (int j = i + 1; j < allTrees.Length; j++)
                    {
                        if (allTrees[j].DeadwoodKind != 0 || allTrees[j].AgeCohort != allTrees[i].AgeCohort) continue;
                        if (math.length(allTrees[i].PosXZ - allTrees[j].PosXZ) > 12.0f) continue;
                        sameTierClosePairs++;
                        float diff = math.abs(allTrees[i].ScaleY - allTrees[j].ScaleY) / math.max(allTrees[i].ScaleY, allTrees[j].ScaleY);
                        if (diff >= 0.175f) sameTierDiffOk++;
                    }
                }
                float diffPassRatio = sameTierClosePairs > 0 ? (float)sameTierDiffOk / sameTierClosePairs : 1.0f;
                if (cTier0 == 0 || cTier1 == 0 || cTier2 == 0)
                    failures.Add($"ECO-R14 树林缺少三级阶梯: tier0={cTier0}, tier1={cTier1}, tier2={cTier2}");
                if (sameTierClosePairs > 5 && diffPassRatio < 0.72f)
                    failures.Add($"ECO-R14 相邻同级树高度差不足: {sameTierDiffOk}/{sameTierClosePairs} ({diffPassRatio:P0})");

                // 统计 EcoPropTileJob（林缘灌木裙、陡坎藏缝、雪线绝生、故事点缀）
                using var ecoScratch = new TerrainV6EcoPropScratch();
                var ecoSlots = new TerrainPropInstance[TerrainV6EcoPropConst.CountSlots][];
                ecoSlots[0] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                ecoSlots[1] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                ecoSlots[2] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                ecoSlots[3] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
                ecoSlots[4] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                ecoSlots[5] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                ecoSlots[6] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
                ecoSlots[7] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                ecoSlots[8] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                ecoSlots[9] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                ecoSlots[10] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
                ecoSlots[11] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                ecoSlots[12] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                ecoSlots[13] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                ecoSlots[14] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
                ecoSlots[15] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                ecoSlots[16] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                ecoSlots[17] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                ecoSlots[18] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
                ecoSlots[19] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
                ecoSlots[20] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
                ecoSlots[21] = new TerrainPropInstance[TerrainV6EcoPropConst.CapVinePerTile];
                ecoSlots[22] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                ecoSlots[23] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                ecoSlots[24] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
                ecoSlots[25] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                ecoSlots[26] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                ecoSlots[27] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                ecoSlots[28] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
                var ecoCounts = new int[TerrainV6EcoPropConst.CountSlots];

                int totalShrub = 0, totalVine = 0, totalCutbank = 0, totalScree = 0, totalCrag = 0, totalStory = 0;
                int snowFloraViolations = 0;
                int storySnowViolations = 0;

                for (int tz = -6; tz <= 6; tz++)
                {
                    for (int tx = -6; tx <= 6; tx++)
                    {
                        TerrainV6EcoPropRunner.RunTileManaged(plan, in presetA, Vector3.zero, tx, tz, ecoScratch, ecoSlots, ecoCounts);
                        totalShrub += ecoCounts[19] + ecoCounts[20];
                        totalVine += ecoCounts[21];
                        totalCutbank += ecoCounts[7] + ecoCounts[8] + ecoCounts[9];
                        totalScree += ecoCounts[11] + ecoCounts[12];
                        totalCrag += ecoCounts[22] + ecoCounts[23] + ecoCounts[24];
                        totalStory += ecoCounts[25] + ecoCounts[26] + ecoCounts[27] + ecoCounts[28];

                        // 校验所有树（0..3, 15..18）、灌木（19..20）严禁越过 SnowlineNoFloraY
                        int[] treeSlots = { 0, 1, 2, 3, 15, 16, 17, 18, 19, 20 };
                        foreach (int s in treeSlots)
                        {
                            for (int k = 0; k < ecoCounts[s]; k++)
                            {
                                if (ecoSlots[s][k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f)
                                    snowFloraViolations++;
                            }
                        }
                        for (int s = 25; s <= 28; s++)
                        {
                            for (int k = 0; k < ecoCounts[s]; k++)
                            {
                                if (ecoSlots[s][k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f)
                                    storySnowViolations++;
                            }
                        }
                    }
                }
                allTrees.Dispose();

                if (totalShrub <= 0) failures.Add("ECO-R14/R15 未生成任何灌木裙或陡坎顶灌木");
                if (totalVine <= 0) failures.Add("ECO-R15 未生成任何陡坎/老树垂挂藤蔓");
                if (totalScree <= 0) failures.Add("ECO-R15/R16 未生成任何陡坎脚/峰脚碎石裙");
                if (totalCrag <= 0) failures.Add("ECO-R16 高山/尖山包三阶棱角岩块叠搭数量为 0");
                if (snowFloraViolations > 0 || storySnowViolations > 0)
                    failures.Add($"ECO-R16 雪线以上出现违禁植物/故事杂物: flora={snowFloraViolations}, story={storySnowViolations}");

                checks.Add($"3.ECO-R14 三级林团: T0={cTier0}, T1={cTier1}, T2={cTier2}, 同级高差达标率={diffPassRatio:P0}, shrubs={totalShrub}");
                checks.Add($"4.ECO-R15 陡坎藏缝: cutbanks={totalCutbank}, vines={totalVine}, screeRubble={totalScree}");
                checks.Add($"5.ECO-R16 雪线绝生与岩峰叠搭: snowFloraViolations={snowFloraViolations}, storySnowViolations={storySnowViolations}, crags={totalCrag}");

                // 4. 校验 CameraGrassJob 雪线绝生（扫描高海拔雪峰周边瓦片）
                int grassSnowViolations = 0;
                float highPeakX = 0f, highPeakZ = 0f, highPeakY = -100f;
                for (int gz = -240; gz <= 240; gz += 12)
                {
                    for (int gx = -240; gx <= 240; gx += 12)
                    {
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, gx, gz);
                        if (s.IsOcean == 0 && s.Height > highPeakY)
                        {
                            highPeakY = s.Height; highPeakX = gx; highPeakZ = gz;
                        }
                    }
                }
                using var gScratch = new TerrainV6CameraGrassScratch();
                var gM = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
                var gW = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
                var gS = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
                var gF = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
                var gC = new int[TerrainV6CameraGrassConst.CountSlots];
                int pTx = Mathf.FloorToInt(highPeakX / TerrainV6CameraGrassConst.TileSizeM);
                int pTz = Mathf.FloorToInt(highPeakZ / TerrainV6CameraGrassConst.TileSizeM);
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        TerrainV6CameraGrassRunner.RunTileManaged(plan, in presetA, Vector3.zero, pTx + dx, pTz + dz, 0, gScratch, gM, gW, gS, gF, gC);
                        for (int k = 0; k < gC[0]; k++) if (gM[k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f) grassSnowViolations++;
                        for (int k = 0; k < gC[1]; k++) if (gW[k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f) grassSnowViolations++;
                        for (int k = 0; k < gC[2]; k++) if (gS[k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f) grassSnowViolations++;
                        for (int k = 0; k < gC[3]; k++) if (gF[k].PositionWS.y >= presetA.SnowlineNoFloraY + 0.05f) grassSnowViolations++;
                    }
                }
                if (grassSnowViolations > 0) failures.Add($"ECO-R16 高山草海雪线违禁={grassSnowViolations}");
                checks.Add($"5b.ECO-R16 高山草海绝生: peak={highPeakY:F1}m @ ({highPeakX:F0},{highPeakZ:F0}), grassSnowViolations={grassSnowViolations}");

                // 5. ECO-R17 岩石咬合群落与道路硬净距
                var motherRocks = new NativeList<EcoAnchorRock>(64, Allocator.Temp);
                TerrainV6EcologySampler.CollectDeterministicMotherRocksForRegion(
                    in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                    in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, in runtimeOverrides,
                    -160f, -160f, 160f, 160f, 0f, ref motherRocks);
                int rockRoadViolations = 0;
                var localZonesTmp = new NativeList<int>(24, Allocator.Temp);
                for (int i = 0; i < motherRocks.Length; i++)
                {
                    EcoAnchorRock r = motherRocks[i];
                    TerrainV6ContinuousField.CollectRegionZonesSorted(
                        in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices,
                        (int)r.PosXZ.x - 16, (int)r.PosXZ.y - 16, (int)r.PosXZ.x + 16, (int)r.PosXZ.y + 16, ref localZonesTmp);
                    TerrainV6EcologySampler.EvaluateRoadRiverContext(
                        plan.PlanetSeed, in plan.Zones, localZonesTmp.AsArray(), r.PosXZ.x, r.PosXZ.y, r.GroundY - TerrainV6Const.DefaultWaterLevelY,
                        out float rDist, out float rHalfW, out _, out _, out _, out _, out _);
                    if (rDist < rHalfW + r.RadiusM + presetA.RockRoadClearanceM - 0.05f) rockRoadViolations++;
                }
                localZonesTmp.Dispose();
                if (rockRoadViolations > 0) failures.Add($"ECO-R17 母岩侵入道路净距违约数={rockRoadViolations}");
                checks.Add($"6.ECO-R17 岩石群落与道路净距: motherRocks={motherRocks.Length}, roadViolations={rockRoadViolations}");
                motherRocks.Dispose();

                // 6. ECO-R18 河岸植物聚团与透气留白
                int bankTotalSamples = 0, bankAllowedSamples = 0;
                float minScaleY = 99f, maxScaleY = 0f;
                int reedCount = 0;
                using var aqScratch = new TerrainV6AquaticScratch();
                var aqSlots = new TerrainPropInstance[TerrainV6AquaticConst.CountSlots][];
                aqSlots[0] = new TerrainPropInstance[TerrainV6AquaticConst.CapSubmergedPerTile];
                aqSlots[1] = new TerrainPropInstance[TerrainV6AquaticConst.CapFloatingPerTile];
                aqSlots[2] = new TerrainPropInstance[TerrainV6AquaticConst.CapTallReedPerTile];
                aqSlots[3] = new TerrainPropInstance[TerrainV6AquaticConst.CapCattailPerTile];
                aqSlots[4] = new TerrainPropInstance[TerrainV6AquaticConst.CapRiparianSedgePerTile];
                var aqCounts = new int[TerrainV6AquaticConst.CountSlots];

                for (int zi = 0; zi < plan.Zones.Length && bankTotalSamples < 320; zi++)
                {
                    MacroZoneV6 z = plan.Zones[zi];
                    if (z.Kind != MacroZoneKind.RiverChannel) continue;
                    float mx = (z.Ax + z.Bx) * 0.5f;
                    float mz = (z.Ay + z.By) * 0.5f;
                    float2 dir = math.normalizesafe(new float2(z.Bx - z.Ax, z.By - z.Ay), new float2(1f, 0f));
                    for (int sp = -3; sp <= 3; sp++)
                    {
                        float2 pt = new float2(mx, mz) + dir * (sp * 4.5f);
                        bankTotalSamples++;
                        if (TerrainEcologyField.EvaluateRiparianClusterGate(
                            unchecked((int)plan.PlanetSeed), pt, dir, 0f, 0.5f, 0.25f, in presetA, out _))
                        {
                            bankAllowedSamples++;
                        }
                    }
                    int aTx = Mathf.FloorToInt(mx / TerrainV6AquaticConst.TileSizeM);
                    int aTz = Mathf.FloorToInt(mz / TerrainV6AquaticConst.TileSizeM);
                    TerrainV6AquaticRunner.RunTileManaged(plan, in presetA, Vector3.zero, aTx, aTz, TerrainV6Const.DefaultWaterLevelY, aqScratch, aqSlots, aqCounts);
                    for (int k = 0; k < aqCounts[2]; k++)
                    {
                        float sy = Mathf.HalfToFloat((ushort)((aqSlots[2][k].ScaleXY_F16x2 >> 16) & 0xFFFFu));
                        if (sy < minScaleY) minScaleY = sy;
                        if (sy > maxScaleY) maxScaleY = sy;
                        reedCount++;
                    }
                }
                float bankCoverage = bankTotalSamples > 0 ? (float)bankAllowedSamples / bankTotalSamples : 0f;
                if (bankCoverage < 0.20f || bankCoverage > 0.60f)
                    failures.Add($"ECO-R18 河岸聚团覆盖率越界: {bankCoverage:P1} (目标 20%~60%，留白 40%~80%)");
                checks.Add($"7.ECO-R18 河岸聚团留白: coverage={bankCoverage:P1}, whitespace={(1f - bankCoverage):P1}, reeds={reedCount}, heightRange=[{minScaleY:F2},{maxScaleY:F2}]");

                // 7. ECO-R19 路缘故事点缀
                if (totalStory <= 0) failures.Add("ECO-R19 未在 5 类锚点生成任何路缘故事引导点缀");
                checks.Add($"8.ECO-R19 路缘故事点缀: storyCount={totalStory} (in 13x13 tiles)");

                // 8. 核心着色器编译健康检查
                string[] shaderNames =
                {
                    "BinGames/Terrain/PlanetGroundV6",
                    "BinGames/Terrain/PlanetCutbankV6",
                    "BinGames/Terrain/PlanetAquaticV6",
                };
                foreach (string sn in shaderNames)
                {
                    Shader sh = Shader.Find(sn);
                    if (sh == null || !sh.isSupported)
                        failures.Add($"Shader 缺失或不支持: {sn}");
                }
                checks.Add($"9.着色器检查: {shaderNames.Length}/{shaderNames.Length} 可用");
            }
            finally
            {
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
            }

            bool passed = failures.Count == 0;
            report = $"[FgTerrainCompositionSelfCheck] {(passed ? "PASS" : "FAIL")} | failures={failures.Count}\n" +
                     string.Join("\n", checks.Select(c => "  - " + c)) +
                     (failures.Count > 0 ? "\nFAILURES:\n" + string.Join("\n", failures.Select(f => "  [X] " + f)) : string.Empty);
            return passed;
        }
    }
}
