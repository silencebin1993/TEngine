using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// 地球全生态（其余 8 大非草原生态）与草原零回归隔离自动化定量自检。
    /// 严格驱动真实 TerrainV6MacroPlan、Burst ChunkJob、WaterMesh、CameraGrass、EcoProp 与 AtmosphereDriver。
    /// </summary>
    public static class FgTerrainBiomesSelfCheck
    {
        private const uint EarthSeed = 20261228u;
        private const float MaxAvgChunkMs = 1.5f;

        [MenuItem("QA/Terrain/全生态其他地形与草原隔离自检", false, 321)]
        public static void RunMenu()
        {
            bool ok = RunAll(out string report);
            if (ok) Debug.Log(report);
            else Debug.LogError(report);
        }

        /// <summary>无头批处理入口：-executeMethod BinGames.Editor.QA.Terrain.FgTerrainBiomesSelfCheck.RunBatch</summary>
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
            var swAll = Stopwatch.StartNew();

            TerrainEcologyParamsBlittable prevParams = TerrainEcologySharedParams.Get();
            float prevWtGlobal = Shader.GetGlobalFloat("_GlobalWhiteTideRevealed");
            try
            {
                TerrainEcologyParamsBlittable eco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
                eco.ApplyCompositionStyle(TerrainCompositionStylePreset.StylizedOrganizedSemiReal);
                TerrainEcologySharedParams.Set(in eco);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in eco);
                Shader.SetGlobalFloat("_GlobalWhiteTideRevealed", 0f);

                // Burst / JIT 预热
                using (var warmup = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 1u)))
                {
                    warmup.GetOrGenerateChunk(0, 0);
                    warmup.GetOrGenerateChunk(2, 2);
                }

                CompiledPlanetGenData earthData = TerrainV6Config.LoadOrBuildDefault("earth", EarthSeed);
                using var earthCtx = new PlanetRuntimeContext(earthData);
                TerrainV6GridSource src = earthCtx.Source;
                TerrainV6MacroPlan plan = src.Plan;

                // 1. 草原零回归探针（ReturnValley=0 与 TemperateValley=9）
                VerifyPrairieZeroRegression(src, plan, in eco, failures, checks);

                // 2. 8 大非草原生态自动定位与逻辑语法验证
                var perfChunkCoords = new List<int2>(64);
                VerifyBiome1ShatteredCity(src, plan, in eco, perfChunkCoords, failures, checks);
                VerifyBiome2FoundryOutpost(src, plan, perfChunkCoords, failures, checks);
                VerifyBiome3SedimentLake(src, plan, perfChunkCoords, failures, checks);
                VerifyBiome4HeatDeathDatacity(src, plan, perfChunkCoords, failures, checks);
                VerifyBiome5WhiteTideTwoRounds(earthData, failures, checks);
                VerifyBiome6WastelandFringe(src, plan, in eco, perfChunkCoords, failures, checks);
                VerifyBiome7OceanShelf(src, plan, perfChunkCoords, failures, checks);
                VerifyBiome8OvergrownJungle(src, plan, in eco, perfChunkCoords, failures, checks);
                VerifyBiome10PolarIcefield(src, plan, in eco, perfChunkCoords, failures, checks);
                VerifyBiome11RedRockDesert(src, plan, in eco, perfChunkCoords, failures, checks);

                // 3. 跨生态氛围覆盖验证（10 大非草原生态差异化 + >=2.0s 过渡 + Emission>=0.90 + 草原 0/9 保持原值）
                VerifyCrossBiomeAtmosphere(failures, checks);

                // 4. 多星球回归校验：vulcan_forge 生成 0 异常
                VerifyVulcanForgeRegression(failures, checks);

                // 5. 性能门槛：跨全生态单块平均耗时预算核查（重开全新源确保真实测量未命中缓存的生成耗时）
                VerifyMultiBiomeChunkPerf(earthData, perfChunkCoords, failures, checks);

                // 6. 核心着色器编译健康检查
                VerifyTerrainShadersHealth(failures, checks);
            }
            catch (Exception ex)
            {
                failures.Add($"未捕获异常: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                TerrainEcologySharedParams.Set(in prevParams);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevParams);
                Shader.SetGlobalFloat("_GlobalWhiteTideRevealed", prevWtGlobal);
            }

            swAll.Stop();
            bool passed = failures.Count == 0;
            report = $"[FgTerrainBiomesSelfCheck] {(passed ? "PASS" : "FAIL")} ({swAll.Elapsed.TotalMilliseconds:F1}ms) | failures={failures.Count}\n" +
                     string.Join("\n", checks.Select(c => "  - " + c)) +
                     (failures.Count > 0 ? "\nFAILURES:\n" + string.Join("\n", failures.Select(f => "  [X] " + f)) : string.Empty);
            return passed;
        }

        private static void VerifyPrairieZeroRegression(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<string> failures,
            List<string> checks)
        {
            int2[] fixedProbes =
            {
                new int2(0, 0),
                new int2(14, -10),
                new int2(-18, 22),
                new int2(36, 18),
                new int2(-42, -28),
                new int2(64, -44),
            };

            int validProbes = 0;
            int returnValleyHits = 0;
            int temperateHits = 0;
            int forbiddenLeakInCore = 0;
            int meadowWeightedCells = 0;

            for (int i = 0; i < fixedProbes.Length; i++)
            {
                int2 p = fixedProbes[i];
                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, p.x, p.y);
                src.SampleSemantic(p.x, p.y, out byte code, out ChunkSemanticCell sem);
                if (float.IsNaN(cs.Height) || float.IsInfinity(cs.Height) || cs.Height < -10f || cs.Height > 35f)
                {
                    failures.Add($"草原探针({p.x},{p.y}) 高度异常: {cs.Height}");
                    continue;
                }
                validProbes++;
                if (sem.BiomeId == BiomeIdV6.ReturnValley) returnValleyHits++;
                if (sem.BiomeId == BiomeIdV6.TemperateValley) temperateHits++;
            }

            // 扫描开局 R160 核心区：确证 ReturnValley(0) 与 TemperateValley(9) 存在高草甸权重、0 酸沼/白潮泄漏
            int prairieWaterChunks = 0;
            int prairieWaterNonZeroMode = 0;
            for (int cy = -4; cy <= 4; cy++)
            {
                for (int cx = -4; cx <= 4; cx++)
                {
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    bool hasPrairieWater = false;
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            int wx = cx * 32 + lx;
                            int wy = cy * 32 + ly;
                            byte b = cd.Semantic[idx].BiomeId;
                            byte c = cd.Terrain[idx];
                            if (b == BiomeIdV6.ReturnValley) returnValleyHits++;
                            else if (b == BiomeIdV6.TemperateValley) temperateHits++;

                            if (b == BiomeIdV6.ReturnValley || b == BiomeIdV6.TemperateValley)
                            {
                                Color32 blend = cd.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                                if (blend.b >= 128) meadowWeightedCells++;
                                if (c == TerrainCodeV6.Water) hasPrairieWater = true;
                                if (wx * wx + wy * wy <= 100 * 100 &&
                                    (c == TerrainCodeV6.AcidMarsh || c == TerrainCodeV6.Glazed))
                                {
                                    forbiddenLeakInCore++;
                                }
                            }
                            if (b == BiomeIdV6.WhiteTideBeachhead)
                            {
                                forbiddenLeakInCore++;
                            }
                        }
                    }

                    if (hasPrairieWater && prairieWaterChunks < 4)
                    {
                        prairieWaterChunks++;
                        if (InspectWaterMeshModes(src, plan, cx, cy, out var modeCounts) &&
                            (modeCounts.GetValueOrDefault((byte)2) > 0 || modeCounts.GetValueOrDefault((byte)6) > 0))
                        {
                            prairieWaterNonZeroMode++;
                        }
                    }
                }
            }

            // 草原草海密度探针（确认草原 3D 草海未退化）
            int prairieGrassCount = 0;
            using (var gScratch = new TerrainV6CameraGrassScratch())
            {
                var gM = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
                var gW = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
                var gS = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
                var gF = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
                var gC = new int[TerrainV6CameraGrassConst.CountSlots];
                for (int tz = -2; tz <= 2; tz++)
                {
                    for (int tx = -2; tx <= 2; tx++)
                    {
                        TerrainV6CameraGrassRunner.RunTileManaged(plan, in eco, Vector3.zero, tx, tz, 0, gScratch, gM, gW, gS, gF, gC);
                        prairieGrassCount += gC[0];
                    }
                }
            }

            if (returnValleyHits == 0) failures.Add("草原回归: 未命中 ReturnValley(0)");
            if (temperateHits == 0) failures.Add("草原回归: 未命中 TemperateValley(9)");
            if (meadowWeightedCells < 500) failures.Add($"草原回归: 草甸权重格数过低 ({meadowWeightedCells} < 500)");
            if (forbiddenLeakInCore > 0) failures.Add($"草原回归: 核心草原区泄漏酸沼/玻璃/白潮格数={forbiddenLeakInCore}");
            if (prairieWaterNonZeroMode > 0) failures.Add($"草原回归: 草原河湖水面误染非清水 modeB ({prairieWaterNonZeroMode} 块)");
            if (prairieGrassCount < 500) failures.Add($"草原回归: 核心草原 3D 草海退化 (meadowGrass={prairieGrassCount} < 500)");

            checks.Add($"1.草原零回归探针: fixedProbes={validProbes}/{fixedProbes.Length}, ReturnValley={returnValleyHits}, Temperate={temperateHits}, meadowCells={meadowWeightedCells}, prairieGrass={prairieGrassCount}, waterCleanChunks={prairieWaterChunks - prairieWaterNonZeroMode}/{prairieWaterChunks}");
        }

        private static void VerifyBiome1ShatteredCity(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.ShatteredCity, out MacroZoneV6 z))
            {
                failures.Add("Biome 1 (ShatteredCity): MacroPlan 未找到 Territory Zone");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, ruinCells = 0, coverCells = 0, roadBlocked = 0, narrowPinchCells = 0;

            for (int dy = -3; dy <= 3; dy++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            ChunkSemanticCell sem = cd.Semantic[idx];
                            byte c = cd.Terrain[idx];
                            if (sem.BiomeId != BiomeIdV6.ShatteredCity) continue;
                            biomeCells++;
                            if (c == TerrainCodeV6.Ruin) ruinCells++;
                            else if (c == TerrainCodeV6.CoverWall) coverCells++;

                            if ((sem.TacticalFlags & TacticalFlagBits.MainCorridor) != 0 &&
                                (c == TerrainCodeV6.Ruin || c == TerrainCodeV6.CoverWall || c == TerrainCodeV6.Cliff))
                            {
                                roadBlocked++;
                            }

                            // 检验 1 格宽卡车窄缝：内部可走格左右(或上下)紧贴 Ruin/CoverWall 且垂直方向通透
                            if (lx >= 1 && lx <= 30 && ly >= 1 && ly <= 30 &&
                                (c == TerrainCodeV6.Buildable || c == TerrainCodeV6.Road))
                            {
                                bool lBlock = IsCityObstacle(cd.Terrain[ly * 32 + (lx - 1)]);
                                bool rBlock = IsCityObstacle(cd.Terrain[ly * 32 + (lx + 1)]);
                                bool dBlock = IsCityObstacle(cd.Terrain[(ly - 1) * 32 + lx]);
                                bool uBlock = IsCityObstacle(cd.Terrain[(ly + 1) * 32 + lx]);
                                if ((lBlock && rBlock && !dBlock && !uBlock) ||
                                    (dBlock && uBlock && !lBlock && !rBlock))
                                {
                                    narrowPinchCells++;
                                }
                            }
                        }
                    }
                }
            }

            // 验证破碎都市核心纯区不长草原绿草
            int cityLushGrass = CountLushCameraGrassInArea(plan, in eco, z.Ax, z.Ay, 1, BiomeIdV6.ShatteredCity);

            if (biomeCells < 200) failures.Add($"Biome 1 (ShatteredCity): 命中格数不足 ({biomeCells})");
            if (ruinCells <= 0) failures.Add("Biome 1 (ShatteredCity): 未命中 Ruin(5)");
            if (coverCells <= 0) failures.Add("Biome 1 (ShatteredCity): 未命中 CoverWall(17)");
            if (roadBlocked > 0) failures.Add($"Biome 1 (ShatteredCity): 主干道被阻挡格数={roadBlocked}");
            if (narrowPinchCells > 0) failures.Add($"Biome 1 (ShatteredCity): 存在 1 格卡车窄缝格数={narrowPinchCells}");
            if (cityLushGrass > 0) failures.Add($"Biome 1 (ShatteredCity): 未净化都市误生绿草={cityLushGrass}");

            checks.Add($"2.1 Biome 1 破碎都市 @ ({z.Ax},{z.Ay}): biome={biomeCells}, Ruin={ruinCells}, CoverWall={coverCells}, narrowPinch={narrowPinchCells}, lushGrass={cityLushGrass}");
        }

        private static void VerifyBiome2FoundryOutpost(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.FoundryOutpost, out MacroZoneV6 z))
            {
                failures.Add("Biome 2 (FoundryOutpost): MacroPlan 未找到 Territory Zone");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, rampCells = 0, coverCells = 0, oreMetalCells = 0, scorchedCells = 0, highHazardCells = 0;
            float minH = 999f, maxH = -999f;
            int flatTerraceSamples = 0;

            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId != BiomeIdV6.FoundryOutpost) continue;
                            biomeCells++;
                            byte c = cd.Terrain[idx];
                            if (c == TerrainCodeV6.Ramp) rampCells++;
                            else if (c == TerrainCodeV6.CoverWall) coverCells++;
                            else if (c == TerrainCodeV6.OreMetal) oreMetalCells++;
                            else if (c == TerrainCodeV6.Scorched) scorchedCells++;
                            if (cd.Hazard[idx] >= 1) highHazardCells++;

                            if ((lx & 7) == 0 && (ly & 7) == 0)
                            {
                                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, cx * 32 + lx, cy * 32 + ly);
                                if (cs.Height < minH) minH = cs.Height;
                                if (cs.Height > maxH) maxH = cs.Height;
                                if (cs.Height >= 1.4f && cs.SlopeGrade < 0.14f) flatTerraceSamples++;
                            }
                        }
                    }
                }
            }

            if (biomeCells < 200) failures.Add($"Biome 2 (FoundryOutpost): 命中格数不足 ({biomeCells})");
            if (maxH - minH < 1.8f || flatTerraceSamples < 4) failures.Add($"Biome 2 (FoundryOutpost): 工业梯田台地特征不足 (relief={maxH - minH:F2}m, flatTerraces={flatTerraceSamples})");
            if (rampCells <= 0) failures.Add("Biome 2 (FoundryOutpost): 未命中 Ramp(15)");
            if (coverCells <= 0) failures.Add("Biome 2 (FoundryOutpost): 未命中 CoverWall(17)");
            if (oreMetalCells <= 0) failures.Add("Biome 2 (FoundryOutpost): 未命中 OreMetal(3)");
            if (scorchedCells <= 0 && highHazardCells <= 0) failures.Add("Biome 2 (FoundryOutpost): 未命中焦土热区 (Scorched/Hazard)");
            if (scorchedCells <= 0) failures.Add("Biome 2 (FoundryOutpost): 未命中 Scorched(7) 熔渣热槽");

            checks.Add($"2.2 Biome 2 铸造前哨 @ ({z.Ax},{z.Ay}): biome={biomeCells}, relief={maxH - minH:F1}m(terraces={flatTerraceSamples}), Ramp={rampCells}, CoverWall={coverCells}, OreMetal={oreMetalCells}, Scorched={scorchedCells}");
        }

        private static void VerifyBiome3SedimentLake(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.LakeBasin, BiomeIdV6.SedimentLake, out MacroZoneV6 lake))
            {
                if (!TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.SedimentLake, out lake))
                {
                    failures.Add("Biome 3 (SedimentLake): MacroPlan 未找到 LakeBasin/Territory Zone");
                    return;
                }
            }

            int baseCx = TerrainV6Math.FloorDiv(lake.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(lake.Ay, 32);
            int lakeRadius = math.max(80, lake.Radius);
            int scanChunkR = math.clamp((lake.OuterRadius + 96) / 32, 5, 13);

            int waterCells = 0, islandDryCells = 0, acidMarshCells = 0;
            int mainRoadCells = 0, mainRoadHighHazard = 0, mainRoadBlocked = 0;
            int acidWaterModeVerts = 0;
            int waterChunksChecked = 0;

            for (int dy = -scanChunkR; dy <= scanChunkR; dy++)
            {
                for (int dx = -scanChunkR; dx <= scanChunkR; dx++)
                {
                    // 外圈跨步加速（湖心全扫，远环每隔1块采）
                    if (math.max(math.abs(dx), math.abs(dy)) > 5 && ((dx + dy) & 1) != 0) continue;
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));

                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    bool chunkHasLakeWater = false;
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            byte c = cd.Terrain[idx];
                            ChunkSemanticCell sem = cd.Semantic[idx];
                            if (sem.BiomeId != BiomeIdV6.SedimentLake) continue;

                            int wx = cx * 32 + lx;
                            int wy = cy * 32 + ly;
                            float distCenter = math.sqrt((float)(wx - lake.Ax) * (wx - lake.Ax) + (float)(wy - lake.Ay) * (wy - lake.Ay));

                            if (c == TerrainCodeV6.Water)
                            {
                                waterCells++;
                                chunkHasLakeWater = true;
                            }
                            else if (c == TerrainCodeV6.AcidMarsh)
                            {
                                acidMarshCells++;
                            }

                            // 湖心内部高于水面的浅岛检测（距湖心 < 0.85*Radius 且非道路、非水域且连续高度 > 水面+0.25m）
                            if (distCenter < lakeRadius * 0.85f &&
                                c != TerrainCodeV6.Water && c != TerrainCodeV6.DeepWater &&
                                c != TerrainCodeV6.Road && (sem.TacticalFlags & TacticalFlagBits.MainCorridor) == 0)
                            {
                                float h = TerrainV6ContinuousField.SampleHeight(plan, wx, wy);
                                if (h >= TerrainV6Const.DefaultWaterLevelY + 0.25f)
                                {
                                    islandDryCells++;
                                }
                            }

                            // 主干道/堤道低污染畅通校验
                            if (c == TerrainCodeV6.Road || (sem.TacticalFlags & TacticalFlagBits.MainCorridor) != 0)
                            {
                                mainRoadCells++;
                                if (cd.Hazard[idx] >= 2) mainRoadHighHazard++;
                                if (c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater || c == TerrainCodeV6.Cliff || c == TerrainCodeV6.AcidMarsh)
                                {
                                    mainRoadBlocked++;
                                }
                            }
                        }
                    }

                    if (chunkHasLakeWater && waterChunksChecked < 6)
                    {
                        waterChunksChecked++;
                        if (InspectWaterMeshModes(src, plan, cx, cy, out var modeCounts))
                        {
                            acidWaterModeVerts += modeCounts.GetValueOrDefault((byte)2);
                        }
                    }
                }
            }

            if (waterCells < 100) failures.Add($"Biome 3 (SedimentLake): 湖心 Water(1) 格数不足 ({waterCells})");
            if (islandDryCells < 8) failures.Add($"Biome 3 (SedimentLake): 未命中湖中浅岛 (islandDryCells={islandDryCells})");
            if (acidMarshCells < 50) failures.Add($"Biome 3 (SedimentLake): 外圈 AcidMarsh(13) 格数不足 ({acidMarshCells})");
            if (acidWaterModeVerts <= 0) failures.Add($"Biome 3 (SedimentLake): 酸液水体网格未命中 modeB==2 (checkedChunks={waterChunksChecked})");
            if (mainRoadCells > 0 && (mainRoadHighHazard > 0 || mainRoadBlocked > 0))
            {
                failures.Add($"Biome 3 (SedimentLake): 主干道/堤道受阻或高污染 (blocked={mainRoadBlocked}, highHazard={mainRoadHighHazard}/{mainRoadCells})");
            }

            checks.Add($"2.3 Biome 3 沉淀湖 @ ({lake.Ax},{lake.Ay}): Water={waterCells}, islands={islandDryCells}, AcidMarsh={acidMarshCells}, waterMode2Verts={acidWaterModeVerts}, roadCells={mainRoadCells}(blocked={mainRoadBlocked},hiHaz={mainRoadHighHazard})");
        }

        private static void VerifyBiome4HeatDeathDatacity(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.Territory, BiomeIdV6.HeatDeathDatacity, out MacroZoneV6 z))
            {
                failures.Add("Biome 4 (HeatDeathDatacity): MacroPlan 未找到 Territory Zone");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, lowCliffCells = 0, waterCells = 0, scorchedCells = 0, glazedCells = 0, trenchCells = 0;
            int coolantModeVerts = 0;
            int waterChunksChecked = 0;

            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));

                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    bool chunkHasWater = false;
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId != BiomeIdV6.HeatDeathDatacity) continue;
                            biomeCells++;
                            byte c = cd.Terrain[idx];
                            if (c == TerrainCodeV6.LowCliff) lowCliffCells++;
                            else if (c == TerrainCodeV6.Water) { waterCells++; chunkHasWater = true; }
                            else if (c == TerrainCodeV6.Scorched) scorchedCells++;
                            else if (c == TerrainCodeV6.Glazed) glazedCells++;

                            if ((lx & 3) == 0 && (ly & 3) == 0)
                            {
                                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, cx * 32 + lx, cy * 32 + ly);
                                if (cs.Height < 0.0f && cs.SlopeGrade >= 0.20f) trenchCells++;
                            }
                        }
                    }

                    if (chunkHasWater && waterChunksChecked < 6)
                    {
                        waterChunksChecked++;
                        if (InspectWaterMeshModes(src, plan, cx, cy, out var modeCounts))
                        {
                            coolantModeVerts += modeCounts.GetValueOrDefault((byte)6);
                        }
                    }
                }
            }

            if (biomeCells < 200) failures.Add($"Biome 4 (HeatDeathDatacity): 命中格数不足 ({biomeCells})");
            if (lowCliffCells <= 0) failures.Add("Biome 4 (HeatDeathDatacity): 未命中散热沟槽 LowCliff(14)");
            if (waterCells <= 0) failures.Add("Biome 4 (HeatDeathDatacity): 未命中冷却水池 Water(1)");
            if (coolantModeVerts <= 0) failures.Add($"Biome 4 (HeatDeathDatacity): 冷却液水体网格未命中 modeB==6 (checkedChunks={waterChunksChecked})");
            if (scorchedCells + glazedCells <= 0) failures.Add("Biome 4 (HeatDeathDatacity): 未命中 Scorched(7)/Glazed(8)");

            checks.Add($"2.4 Biome 4 热寂数据城 @ ({z.Ax},{z.Ay}): biome={biomeCells}, trenches={trenchCells}, LowCliff={lowCliffCells}, Water={waterCells}, coolantMode6Verts={coolantModeVerts}, Scorched={scorchedCells}, Glazed={glazedCells}");
        }

        private static void VerifyBiome5WhiteTideTwoRounds(
            CompiledPlanetGenData earthData,
            List<string> failures,
            List<string> checks)
        {
            using var wtCtx = new PlanetRuntimeContext(earthData);
            TerrainV6GridSource wtSrc = wtCtx.Source;
            TerrainV6MacroPlan wtPlan = wtSrc.Plan;

            if (!wtPlan.TryGetWhiteTideReserve(out int wtX, out int wtY, out int wtR))
            {
                failures.Add("Biome 5 (WhiteTideBeachhead): MacroPlan 未找到 WhiteTideReserve");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(wtX, 32);
            int baseCy = TerrainV6Math.FloorDiv(wtY, 32);

            // Round 1: 揭示前必须严格 0 格 BiomeId == 5（守 FGR-GEN-041）
            int beforeBiome5 = 0;
            for (int dy = -3; dy <= 3; dy++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    TerrainV6GridSource.ChunkData cd = wtSrc.GetOrGenerateChunk(baseCx + dx, baseCy + dy);
                    for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
                    {
                        if (cd.Semantic[i].BiomeId == BiomeIdV6.WhiteTideBeachhead) beforeBiome5++;
                    }
                }
            }

            // 绑定调色板检查揭示前 _GlobalWhiteTideRevealed == 0
            using var binder = new TerrainV6PaletteBinder();
            binder.BindToMaterials(null, null, null, null, "earth", whiteTideRevealed: false);
            float gBefore = Shader.GetGlobalFloat("_GlobalWhiteTideRevealed");

            // Round 2: 先排空缓存与在飞异步预取，再激活 SetWhiteTideActive(true, ...) + _GlobalWhiteTideRevealed = 1
            wtSrc.ClearChunkCache();
            wtPlan.SetWhiteTideActive(true, wtX, wtY, wtR);
            binder.BindToMaterials(null, null, null, null, "earth", whiteTideRevealed: true);
            float gAfter = Shader.GetGlobalFloat("_GlobalWhiteTideRevealed");

            int afterBiome5 = 0, afterGlazed = 0, afterScorched = 0;
            for (int dy = -3; dy <= 3; dy++)
            {
                for (int dx = -3; dx <= 3; dx++)
                {
                    TerrainV6GridSource.ChunkData cd = wtSrc.GetOrGenerateChunk(baseCx + dx, baseCy + dy);
                    for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
                    {
                        if (cd.Semantic[i].BiomeId != BiomeIdV6.WhiteTideBeachhead) continue;
                        afterBiome5++;
                        if (cd.Terrain[i] == TerrainCodeV6.Glazed) afterGlazed++;
                        else if (cd.Terrain[i] == TerrainCodeV6.Scorched) afterScorched++;
                    }
                }
            }

            // 复位全局白潮开关防止污染后续检查
            binder.BindToMaterials(null, null, null, null, "earth", whiteTideRevealed: false);

            if (beforeBiome5 != 0) failures.Add($"Biome 5 (FGR-GEN-041): 揭示前出现 BiomeId==5 格数={beforeBiome5} (必须严格==0)");
            if (Mathf.Abs(gBefore) > 0.01f) failures.Add($"Biome 5: 揭示前 _GlobalWhiteTideRevealed={gBefore:F2} != 0");
            if (Mathf.Abs(gAfter - 1f) > 0.01f) failures.Add($"Biome 5: 揭示后 _GlobalWhiteTideRevealed={gAfter:F2} != 1");
            if (afterBiome5 <= 0) failures.Add("Biome 5: 激活后未命中 BiomeId==5");
            if (afterGlazed <= 0 || afterScorched <= 0) failures.Add($"Biome 5: 激活后未同时命中 Glazed(8) 与 Scorched(7) (Glazed={afterGlazed}, Scorched={afterScorched})");

            checks.Add($"2.5 Biome 5 白潮滩头两轮 @ ({wtX},{wtY},R={wtR}): beforeBiome5={beforeBiome5}(g={gBefore:F0}), afterBiome5={afterBiome5}(g={gAfter:F0}, Glazed={afterGlazed}, Scorched={afterScorched})");
        }

        private static void VerifyBiome6WastelandFringe(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryLocatePureBiome6Center(src, plan, out int wxCenter, out int wyCenter, out int pureCells))
            {
                failures.Add("Biome 6 (WastelandFringe): 未能在外延带定位纯荒原区块");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(wxCenter, 32);
            int baseCy = TerrainV6Math.FloorDiv(wyCenter, 32);
            perfCoords.Add(new int2(baseCx, baseCy));
            perfCoords.Add(new int2(baseCx + 1, baseCy));

            // 1. 验证纯 Biome 6 区块内 meadowW == 0 且 CameraGrass 0 绿草
            int meadowLeakCells = 0;
            TerrainV6GridSource.ChunkData centerChunk = src.GetOrGenerateChunk(baseCx, baseCy);
            for (int ly = 0; ly < 32; ly++)
            {
                for (int lx = 0; lx < 32; lx++)
                {
                    int idx = ly * 32 + lx;
                    if (centerChunk.Semantic[idx].BiomeId != BiomeIdV6.WastelandFringe) continue;
                    Color32 blend = centerChunk.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                    if (blend.b > 12) meadowLeakCells++;
                }
            }

            int lushGrass = CountLushCameraGrassInArea(plan, in eco, wxCenter, wyCenter, 2, BiomeIdV6.WastelandFringe);

            // 2. 验证 EcoProp：0 茂盛绿树/花树/绿灌木，且命中枯立木/树桩/枯灌木/碎石
            int lushTreesInBiome6 = 0;
            int deadSnag = 0, stump = 0, shrubDry = 0, scree = 0;
            int baseTx = Mathf.FloorToInt(wxCenter / TerrainV6EcoPropConst.TileSizeM);
            int baseTz = Mathf.FloorToInt(wyCenter / TerrainV6EcoPropConst.TileSizeM);

            using (var ecoScratch = new TerrainV6EcoPropScratch())
            {
                TerrainPropInstance[][] ecoSlots = AllocateEcoSlots();
                var ecoCounts = new int[TerrainV6EcoPropConst.CountSlots];
                int[] lushSlots = { 0, 1, 2, 15, 16, 17, 19 }; // Oak, Birch, Willow, Umbrella, SlenderTall, Blossom, ShrubLush

                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        TerrainV6EcoPropRunner.RunTileManaged(plan, in eco, Vector3.zero, baseTx + dx, baseTz + dz, ecoScratch, ecoSlots, ecoCounts);
                        foreach (int ls in lushSlots)
                        {
                            for (int k = 0; k < ecoCounts[ls]; k++)
                            {
                                float3 p = ecoSlots[ls][k].PositionWS;
                                src.SampleSemantic(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.z), out _, out ChunkSemanticCell sem);
                                if (sem.BiomeId == BiomeIdV6.WastelandFringe) lushTreesInBiome6++;
                            }
                        }

                        deadSnag += CountEcoSlotInBiome(src, ecoSlots[4], ecoCounts[4], BiomeIdV6.WastelandFringe);
                        stump += CountEcoSlotInBiome(src, ecoSlots[6], ecoCounts[6], BiomeIdV6.WastelandFringe);
                        shrubDry += CountEcoSlotInBiome(src, ecoSlots[20], ecoCounts[20], BiomeIdV6.WastelandFringe);
                        scree += CountEcoSlotInBiome(src, ecoSlots[11], ecoCounts[11], BiomeIdV6.WastelandFringe)
                                 + CountEcoSlotInBiome(src, ecoSlots[12], ecoCounts[12], BiomeIdV6.WastelandFringe);
                    }
                }
            }

            if (meadowLeakCells > 0) failures.Add($"Biome 6 (WastelandFringe): 荒原带泄漏 meadowW 格数={meadowLeakCells}");
            if (lushGrass > 0) failures.Add($"Biome 6 (WastelandFringe): 荒原带误生绿草={lushGrass}");
            if (lushTreesInBiome6 > 0) failures.Add($"Biome 6 (WastelandFringe): 荒原带误生茂盛绿树/绿灌木={lushTreesInBiome6}");
            if (deadSnag + stump + shrubDry <= 0) failures.Add($"Biome 6 (WastelandFringe): 未生成枯木/树桩/枯灌木 (snag={deadSnag}, stump={stump}, dryShrub={shrubDry})");
            if (scree <= 0) failures.Add("Biome 6 (WastelandFringe): 未生成碎石 (ScreeA/B)");

            checks.Add($"2.6 Biome 6 荒原外延带 @ ({wxCenter},{wyCenter}): pureCells={pureCells}, meadowLeak={meadowLeakCells}, lushGrass={lushGrass}, lushTrees={lushTreesInBiome6}, deadSnag={deadSnag}, stump={stump}, shrubDry={shrubDry}, scree={scree}");
        }

        private static void VerifyBiome7OceanShelf(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.OceanSector, BiomeIdV6.OceanShelf, out MacroZoneV6 ocean))
            {
                failures.Add("Biome 7 (OceanShelf): MacroPlan 未找到 OceanSector Zone");
                return;
            }

            // 找 Dock 船坞地标
            bool hasDock = false;
            PlannedLandmarkSlot dockSlot = default;
            if (plan.Landmarks.IsCreated)
            {
                for (int i = 0; i < plan.Landmarks.Length; i++)
                {
                    if (plan.Landmarks[i].Category == LandmarkCategoryV6.Dock)
                    {
                        hasDock = true;
                        dockSlot = plan.Landmarks[i];
                        break;
                    }
                }
            }

            float midRad = ((int)ocean.SubSeed) * Mathf.Deg2Rad;
            int probeX = hasDock ? dockSlot.OriginX : Mathf.RoundToInt(Mathf.Cos(midRad) * ocean.Radius);
            int probeY = hasDock ? dockSlot.OriginY : Mathf.RoundToInt(Mathf.Sin(midRad) * ocean.Radius);
            int baseCx = TerrainV6Math.FloorDiv(probeX, 32);
            int baseCy = TerrainV6Math.FloorDiv(probeY, 32);

            int deepWaterCells = 0, coastCells = 0, coastalReefProps = 0, oceanWaterNonZeroMode = 0, waterChecked = 0;
            bool dockHasLandAccess = false, dockHasWaterAccess = false;

            using var buildRing = new TerrainV6ChunkBuildRing(1);
            var code36 = new byte[TerrainV6Const.MeshHaloCells];
            var code34 = new byte[TerrainV6Const.ControlCells];
            var sem36 = new ChunkSemanticCell[TerrainV6Const.MeshHaloCells];
            var tmpMesh = new Mesh();
            var tmpWater = new Mesh();

            try
            {
                for (int dy = -4; dy <= 4; dy++)
                {
                    for (int dx = -4; dx <= 4; dx++)
                    {
                        int cx = baseCx + dx;
                        int cy = baseCy + dy;
                        if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));

                        TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                        bool hasCoast = false, hasDeep = false;
                        for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
                        {
                            byte c = cd.Terrain[i];
                            if (c == TerrainCodeV6.DeepWater) { deepWaterCells++; hasDeep = true; }
                            else if (c == TerrainCodeV6.Coast) { coastCells++; hasCoast = true; }
                        }

                        if ((hasCoast || hasDeep) && waterChecked < 6)
                        {
                            waterChecked++;
                            FillHalo36And34FromSource(src, cx, cy, code36, code34, sem36);
                            int slotIdx = buildRing.TrySchedule(
                                plan, TerrainV6Math.PackChunkKey(cx, cy), cx, cy,
                                TerrainV6LodLevel.Lod0_Full32, 0, 0, true, false, "earth", Vector3.zero,
                                code36, code34, cd.Hazard, sem36, cd.ControlPixels34, cd.BlendPixels34);
                            if (slotIdx >= 0)
                            {
                                var dummyCounts = new int[24];
                                var dummyBuckets = new byte[24][];
                                for (int bi = 0; bi < 24; bi++) dummyBuckets[bi] = new byte[640 * 32];
                                buildRing.CompleteApply(slotIdx, 0, tmpMesh, tmpWater, out bool hasW,
                                    dummyBuckets, dummyCounts, 0, 7, 8, 16, 18, 22, 23);

                                // 统计海岸礁石（Trim 0..6 + RiverBoulder 23）
                                for (int ti = 0; ti < 7; ti++) coastalReefProps += dummyCounts[ti];
                                coastalReefProps += dummyCounts[23];

                                if (hasW && tmpWater.vertexCount > 0)
                                {
                                    Color32[] cols = tmpWater.colors32;
                                    for (int vi = 0; vi < cols.Length; vi++)
                                    {
                                        if (cols[vi].b != 0) { oceanWaterNonZeroMode++; break; }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(tmpMesh);
                Object.DestroyImmediate(tmpWater);
            }

            // 船坞连通性检查（半径 24 格内同时连通陆路可走格与水域/深水格）
            if (hasDock)
            {
                for (int oy = -24; oy <= 24; oy += 2)
                {
                    for (int ox = -24; ox <= 24; ox += 2)
                    {
                        src.Sample(dockSlot.OriginX + ox, dockSlot.OriginY + oy, out byte c, out _);
                        if (c == TerrainCodeV6.Buildable || c == TerrainCodeV6.Road || c == TerrainCodeV6.Coast) dockHasLandAccess = true;
                        if (c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater) dockHasWaterAccess = true;
                    }
                }
            }

            if (deepWaterCells < 200) failures.Add($"Biome 7 (OceanShelf): DeepWater(11) 格数不足 ({deepWaterCells})");
            if (coastCells < 30) failures.Add($"Biome 7 (OceanShelf): Coast(12) 格数不足 ({coastCells})");
            if (coastalReefProps <= 0) failures.Add("Biome 7 (OceanShelf): 海岸线未生成任何礁石/岩块道具");
            if (!hasDock || !dockHasLandAccess || !dockHasWaterAccess)
            {
                failures.Add($"Biome 7 (OceanShelf): 船坞连通校验失败 (hasDock={hasDock}, land={dockHasLandAccess}, water={dockHasWaterAccess})");
            }
            if (oceanWaterNonZeroMode > 0) failures.Add($"Biome 7 (OceanShelf): 外海清水模式异常 ({oceanWaterNonZeroMode} 块 modeB!=0)");

            checks.Add($"2.7 Biome 7 外海陆架 @ ({probeX},{probeY}): DeepWater={deepWaterCells}, Coast={coastCells}, reefs={coastalReefProps}, dockOk={hasDock && dockHasLandAccess && dockHasWaterAccess}");
        }

        private static void VerifyBiome8OvergrownJungle(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.OvergrownJungle, out MacroZoneV6 z))
            {
                failures.Add("Biome 8 (OvergrownJungle): MacroPlan 未找到 NaturalBiomePatch(BiomeId=8)");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, highJungleWCells = 0;

            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId == BiomeIdV6.OvergrownJungle) biomeCells++;
                            Color32 blend = cd.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                            if (blend.g >= 180) highJungleWCells++;
                        }
                    }
                }
            }

            // 检验丛林 3D 密林 / 灌木 / 藤蔓（EcoPropTileJob）
            int jungleTrees = 0, jungleShrubs = 0, jungleVines = 0;
            int baseTx = Mathf.FloorToInt(z.Ax / TerrainV6EcoPropConst.TileSizeM);
            int baseTz = Mathf.FloorToInt(z.Ay / TerrainV6EcoPropConst.TileSizeM);

            using (var ecoScratch = new TerrainV6EcoPropScratch())
            {
                TerrainPropInstance[][] ecoSlots = AllocateEcoSlots();
                var ecoCounts = new int[TerrainV6EcoPropConst.CountSlots];
                for (int dz = -2; dz <= 2; dz++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        TerrainV6EcoPropRunner.RunTileManaged(plan, in eco, Vector3.zero, baseTx + dx, baseTz + dz, ecoScratch, ecoSlots, ecoCounts);
                        jungleTrees += CountEcoSlotPackedBiome(ecoSlots[0], ecoCounts[0], BiomeIdV6.OvergrownJungle)
                                       + CountEcoSlotPackedBiome(ecoSlots[15], ecoCounts[15], BiomeIdV6.OvergrownJungle)
                                       + CountEcoSlotPackedBiome(ecoSlots[16], ecoCounts[16], BiomeIdV6.OvergrownJungle);
                        jungleShrubs += CountEcoSlotPackedBiome(ecoSlots[19], ecoCounts[19], BiomeIdV6.OvergrownJungle);
                        jungleVines += CountEcoSlotPackedBiome(ecoSlots[21], ecoCounts[21], BiomeIdV6.OvergrownJungle);
                    }
                }
            }

            if (biomeCells < 100) failures.Add($"Biome 8 (OvergrownJungle): 命中格数不足 ({biomeCells})");
            if (highJungleWCells < 100) failures.Add($"Biome 8 (OvergrownJungle): 高 jungleW(>=0.7) 格数不足 ({highJungleWCells})");
            if (jungleTrees <= 0) failures.Add("Biome 8 (OvergrownJungle): 3D 密林树木生成数为 0");
            if (jungleShrubs <= 0) failures.Add("Biome 8 (OvergrownJungle): 丛林灌木生成数为 0");
            if (jungleVines <= 0) failures.Add("Biome 8 (OvergrownJungle): 丛林垂藤生成数为 0");

            checks.Add($"2.8 Biome 8 蔓生丛林 @ ({z.Ax},{z.Ay}): biome={biomeCells}, highJungleW={highJungleWCells}, trees={jungleTrees}, shrubs={jungleShrubs}, vines={jungleVines}");
        }

        private static void VerifyBiome10PolarIcefield(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.PolarIcefield, out MacroZoneV6 z))
            {
                failures.Add("Biome 10 (PolarIcefield): MacroPlan 未找到 NaturalBiomePatch(BiomeId=10)");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, cliffCells = 0, waterOrIceCells = 0, frozenCells = 0;
            float minH = 999f, maxH = -999f;

            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId != BiomeIdV6.PolarIcefield) continue;
                            biomeCells++;
                            byte c = cd.Terrain[idx];
                            if (c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff) cliffCells++;
                            if (c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater) waterOrIceCells++;
                            if (c == TerrainCodeV6.Frozen || c == TerrainCodeV6.IceBridge) frozenCells++;
                            if ((lx & 3) == 0 && (ly & 3) == 0)
                            {
                                float h = TerrainV6ContinuousField.SampleHeight(plan, cx * 32 + lx, cy * 32 + ly);
                                if (h < minH) minH = h;
                                if (h > maxH) maxH = h;
                            }
                        }
                    }
                }
            }

            int lushGrass = CountLushCameraGrassInArea(plan, in eco, z.Ax, z.Ay, 2, BiomeIdV6.PolarIcefield);
            int aquaticFlora = CountAquaticInArea(plan, in eco, z.Ax, z.Ay, 2, BiomeIdV6.PolarIcefield);
            float relief = maxH > minH ? (maxH - minH) : 0f;

            if (biomeCells < 200) failures.Add($"Biome 10 (PolarIcefield): 命中格数不足 ({biomeCells})");
            if (relief < 5.0f) failures.Add($"Biome 10 (PolarIcefield): 冰川裂谷高差不足 ({relief:F2}m < 5.0m)");
            if (cliffCells <= 0) failures.Add("Biome 10 (PolarIcefield): 未命中冰川裂谷 Cliff/LowCliff 峭壁");
            if (waterOrIceCells + frozenCells <= 0) failures.Add("Biome 10 (PolarIcefield): 未命中地热温泉池 Water 或裂谷冰面 Frozen/IceBridge");
            if (lushGrass > 0) failures.Add($"Biome 10 (PolarIcefield): 极地冰原误生绿草={lushGrass}");
            if (aquaticFlora > 0) failures.Add($"Biome 10 (PolarIcefield): 极地冰原误生淡水睡莲/芦苇={aquaticFlora}");

            checks.Add($"2.9 Biome 10 极地冰原 @ ({z.Ax},{z.Ay}): biome={biomeCells}, relief={relief:F1}m, Cliff={cliffCells}, Water={waterOrIceCells}, Frozen={frozenCells}, lushGrass={lushGrass}, aquatic={aquaticFlora}");
        }

        private static void VerifyBiome11RedRockDesert(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            List<int2> perfCoords,
            List<string> failures,
            List<string> checks)
        {
            if (!TryFindZone(plan, MacroZoneKind.NaturalBiomePatch, BiomeIdV6.RedRockDesert, out MacroZoneV6 z))
            {
                failures.Add("Biome 11 (RedRockDesert): MacroPlan 未找到 NaturalBiomePatch(BiomeId=11)");
                return;
            }

            int baseCx = TerrainV6Math.FloorDiv(z.Ax, 32);
            int baseCy = TerrainV6Math.FloorDiv(z.Ay, 32);
            int biomeCells = 0, cliffCells = 0, dryBedCells = 0, dryBedWaterLeaks = 0;
            float minH = 999f, maxH = -999f;

            float ang = (z.SubSeed & 0xFFu) * (Mathf.PI / 256f);
            float sa = Mathf.Sin(ang);
            float ca = Mathf.Cos(ang);

            for (int dy = -2; dy <= 2; dy++)
            {
                for (int dx = -2; dx <= 2; dx++)
                {
                    int cx = baseCx + dx;
                    int cy = baseCy + dy;
                    if (math.abs(dx) <= 1 && math.abs(dy) <= 1) perfCoords.Add(new int2(cx, cy));
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId != BiomeIdV6.RedRockDesert) continue;
                            biomeCells++;
                            byte c = cd.Terrain[idx];
                            if (c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff) cliffCells++;

                            int wx = cx * 32 + lx;
                            int wz = cy * 32 + ly;
                            float ddx = wx - z.Ax;
                            float ddz = wz - z.Ay;
                            float rx = ddx * ca - ddz * sa;
                            float rz = ddx * sa + ddz * ca;
                            if (math.abs(rx) < 48f && math.abs(rz) < 7f)
                            {
                                dryBedCells++;
                                if (c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater) dryBedWaterLeaks++;
                            }

                            if ((lx & 3) == 0 && (ly & 3) == 0)
                            {
                                float h = TerrainV6ContinuousField.SampleHeight(plan, wx, wz);
                                if (h < minH) minH = h;
                                if (h > maxH) maxH = h;
                            }
                        }
                    }
                }
            }

            int lushGrass = CountLushCameraGrassInArea(plan, in eco, z.Ax, z.Ay, 2, BiomeIdV6.RedRockDesert);
            int aquaticFlora = CountAquaticInArea(plan, in eco, z.Ax, z.Ay, 2, BiomeIdV6.RedRockDesert);
            float relief = maxH > minH ? (maxH - minH) : 0f;

            if (biomeCells < 200) failures.Add($"Biome 11 (RedRockDesert): 命中格数不足 ({biomeCells})");
            if (relief < 3.0f) failures.Add($"Biome 11 (RedRockDesert): 雅丹断崖与沙丘高差不足 ({relief:F2}m < 3.0m)");
            if (cliffCells <= 0) failures.Add("Biome 11 (RedRockDesert): 未命中红砂岩雅丹 Cliff/LowCliff 峭壁");
            if (dryBedWaterLeaks > 0) failures.Add($"Biome 11 (RedRockDesert): 干涸辫状河床内出现明水格={dryBedWaterLeaks}/{dryBedCells}");
            if (lushGrass > 0) failures.Add($"Biome 11 (RedRockDesert): 红岩荒漠误生绿草={lushGrass}");
            if (aquaticFlora > 0) failures.Add($"Biome 11 (RedRockDesert): 红岩荒漠误生淡水植物={aquaticFlora}");

            checks.Add($"2.10 Biome 11 风蚀红岩荒漠 @ ({z.Ax},{z.Ay}): biome={biomeCells}, relief={relief:F1}m, Cliff={cliffCells}, dryBed={dryBedCells}(water={dryBedWaterLeaks}), lushGrass={lushGrass}, aquatic={aquaticFlora}");
        }

        private static int CountAquaticInArea(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            int wxCenter,
            int wyCenter,
            int tileRadius,
            byte targetBiome)
        {
            int count = 0;
            int baseTx = Mathf.FloorToInt(wxCenter / TerrainV6AquaticConst.TileSizeM);
            int baseTz = Mathf.FloorToInt(wyCenter / TerrainV6AquaticConst.TileSizeM);
            using var aqScratch = new TerrainV6AquaticScratch();
            var slots = new TerrainPropInstance[TerrainV6AquaticConst.CountSlots][];
            slots[0] = new TerrainPropInstance[TerrainV6AquaticConst.CapSubmergedPerTile];
            slots[1] = new TerrainPropInstance[TerrainV6AquaticConst.CapFloatingPerTile];
            slots[2] = new TerrainPropInstance[TerrainV6AquaticConst.CapTallReedPerTile];
            slots[3] = new TerrainPropInstance[TerrainV6AquaticConst.CapCattailPerTile];
            slots[4] = new TerrainPropInstance[TerrainV6AquaticConst.CapRiparianSedgePerTile];
            var counts = new int[TerrainV6AquaticConst.CountSlots];

            for (int dz = -tileRadius; dz <= tileRadius; dz++)
            {
                for (int dx = -tileRadius; dx <= tileRadius; dx++)
                {
                    TerrainV6AquaticRunner.RunTileManaged(plan, in eco, Vector3.zero, baseTx + dx, baseTz + dz, TerrainV6Const.DefaultWaterLevelY, aqScratch, slots, counts);
                    for (int s = 0; s < TerrainV6AquaticConst.CountSlots; s++)
                    {
                        for (int i = 0; i < counts[s]; i++)
                        {
                            ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, slots[s][i].PositionWS.x, slots[s][i].PositionWS.z);
                            if (cs.DominantBiome == targetBiome) count++;
                        }
                    }
                }
            }
            return count;
        }

        private static void VerifyCrossBiomeAtmosphere(List<string> failures, List<string> checks)
        {
            var profile = new PlanetAtmosphereProfile
            {
                DayFogColor = new Color(0.68f, 0.76f, 0.84f, 1f),
                NightFogColor = new Color(0.08f, 0.11f, 0.16f, 1f),
                SunriseAngleDeg = 17.5f,
                NoonAngleDeg = 18.5f,
                SunsetAngleDeg = 17.2f,
                MinEmissionRatioAtNight = 0.92f,
            };

            var fogByBiome = new Color[12];
            var sunByBiome = new Color[12];
            int slowTransitionOk = 0;

            for (byte b = 0; b <= 11; b++)
            {
                using var driver = new TerrainV6AtmosphereDriver();
                // 先稳定到对照生态（0，测 0 时先从 8 切入）
                byte initB = b == 0 ? (byte)8 : (byte)0;
                driver.Update(profile, null, initB, 0.50f, 5.0f, null);
                Color startFog = driver.CurrentFogColor;

                // 切到目标生态：推进 0.8s 应仍在过渡中（验证过渡时长 >= 2.0s），推进 4.0s 应收敛
                driver.Update(profile, null, b, 0.50f, 0.8f, null);
                Color midFog = driver.CurrentFogColor;
                driver.Update(profile, null, b, 0.50f, 4.0f, null);
                Color endFog = driver.CurrentFogColor;

                fogByBiome[b] = endFog;
                sunByBiome[b] = driver.CurrentSnapshot.SunColor;

                float fullDelta = ColorDist(startFog, endFog);
                if (fullDelta > 0.005f)
                {
                    float midDelta = ColorDist(midFog, endFog);
                    // 若过渡时长 >= 2.0s，0.8s 时最多完成 40%，离终点距离应 > 50% * fullDelta
                    if (midDelta >= fullDelta * 0.45f) slowTransitionOk++;
                    else failures.Add($"Atmosphere Biome {b}: 过渡时长不足 2.0s (midDelta={midDelta:F4} vs full={fullDelta:F4})");
                }

                // 夜间 Emission 保留率校验
                driver.Update(profile, null, b, 0.02f, 0.1f, null);
                if (driver.EffectiveEmissionPreservation < 0.90f)
                {
                    failures.Add($"Atmosphere Biome {b}: EffectiveEmissionPreservation={driver.EffectiveEmissionPreservation:F3} < 0.90");
                }
            }

            // 验证 Biome 0 / 9 严格保持原值
            Color expectedDayFog0 = profile.DayFogColor; // FogTint = Color.white -> baseFog * 1.0
            Color expectedDayFog9 = profile.DayFogColor * Color.Lerp(Color.white, new Color(0.95f, 0.97f, 1.00f, 1f), 0.35f);
            if (ColorDist(fogByBiome[0], expectedDayFog0) > 0.015f)
            {
                failures.Add($"Atmosphere Biome 0 草原雾色偏离原值: got={fogByBiome[0]} expected={expectedDayFog0}");
            }
            if (ColorDist(fogByBiome[9], expectedDayFog9) > 0.015f)
            {
                failures.Add($"Atmosphere Biome 9 温带河谷雾色偏离原值: got={fogByBiome[9]} expected={expectedDayFog9}");
            }

            // 验证 10 个非草原生态（1..8, 10, 11）两两之间雾色或太阳色温可区分
            byte[] nonPrairieIds = { 1, 2, 3, 4, 5, 6, 7, 8, 10, 11 };
            int distinctPairs = 0;
            int totalPairs = 0;
            for (int i = 0; i < nonPrairieIds.Length; i++)
            {
                for (int j = i + 1; j < nonPrairieIds.Length; j++)
                {
                    byte a = nonPrairieIds[i];
                    byte b = nonPrairieIds[j];
                    totalPairs++;
                    float dFog = ColorDist(fogByBiome[a], fogByBiome[b]);
                    float dSun = ColorDist(sunByBiome[a], sunByBiome[b]);
                    if (dFog + dSun > 0.015f) distinctPairs++;
                    else failures.Add($"Atmosphere Biome {a} 与 Biome {b} 氛围雾色/色温雷同 (dFog={dFog:F4}, dSun={dSun:F4})");
                }
            }

            checks.Add($"3.跨生态氛围覆盖: distinctPairs={distinctPairs}/{totalPairs}, slowTransitionsOk={slowTransitionOk}, Biome0/9=原值保持, Emission>=0.90");
        }

        private static void VerifyVulcanForgeRegression(List<string> failures, List<string> checks)
        {
            CompiledPlanetGenData vulcan = TerrainV6Config.LoadOrBuildDefault("vulcan_forge", 777777u);
            using var src = new TerrainV6GridSource(vulcan);
            int generated = 0;
            for (int cy = -2; cy <= 2; cy++)
            {
                for (int cx = -2; cx <= 2; cx++)
                {
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    if (cd != null && cd.Terrain.Length == TerrainV6Const.ChunkCells) generated++;
                }
            }
            if (generated != 25) failures.Add($"vulcan_forge 回归: 生成区块数={generated} != 25");
            checks.Add($"4.多星球回归 (vulcan_forge): {generated}/25 区块 0 异常");
        }

        private static void VerifyMultiBiomeChunkPerf(
            CompiledPlanetGenData earthData,
            List<int2> sampleCoords,
            List<string> failures,
            List<string> checks)
        {
            var unique = new List<int2>(64);
            var seen = new HashSet<long>();
            for (int i = 0; i < sampleCoords.Count && unique.Count < 48; i++)
            {
                long k = TerrainV6Math.PackChunkKey(sampleCoords[i].x, sampleCoords[i].y);
                if (seen.Add(k)) unique.Add(sampleCoords[i]);
            }
            if (unique.Count < 16)
            {
                for (int cy = -2; cy <= 2; cy++)
                    for (int cx = -2; cx <= 2; cx++)
                        if (seen.Add(TerrainV6Math.PackChunkKey(cx, cy))) unique.Add(new int2(cx, cy));
            }

            using var perfSrc = new TerrainV6GridSource(earthData);
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < unique.Count; i++)
            {
                perfSrc.GetOrGenerateChunk(unique[i].x, unique[i].y);
            }
            sw.Stop();
            float avgMs = (float)(sw.Elapsed.TotalMilliseconds / math.max(1, unique.Count));
            if (avgMs > MaxAvgChunkMs)
            {
                failures.Add($"多生态性能超标: avgChunkMs={avgMs:F3}ms > {MaxAvgChunkMs:F2}ms (n={unique.Count})");
            }
            checks.Add($"5.多生态单块性能: avgChunkMs={avgMs:F3}ms (budget<={MaxAvgChunkMs:F2}ms, n={unique.Count})");
        }

        private static void VerifyTerrainShadersHealth(List<string> failures, List<string> checks)
        {
            string[] shaders =
            {
                TerrainV6ChunkRenderer.GroundShaderName,
                TerrainV6ChunkRenderer.WaterShaderName,
                TerrainV6ChunkRenderer.PropIndirectShaderName,
                TerrainV6ChunkRenderer.DecalShaderName,
                "BinGames/Terrain/PlanetGrassV6",
                "BinGames/Terrain/PlanetCutbankV6",
                "BinGames/Terrain/PlanetAquaticV6",
            };
            int okCnt = 0;
            foreach (string sn in shaders)
            {
                Shader sh = Shader.Find(sn);
                if (sh == null || !sh.isSupported)
                {
                    failures.Add($"Shader 缺失或不支持: {sn}");
                    continue;
                }
                int msgCnt = ShaderUtil.GetShaderMessageCount(sh);
                if (msgCnt > 0)
                {
                    failures.Add($"Shader {sn} 存在 {msgCnt} 条编译告警/错误");
                    continue;
                }
                okCnt++;
            }
            checks.Add($"6.着色器编译健康: {okCnt}/{shaders.Length} 零警告通过");
        }

        private static bool TryFindZone(TerrainV6MacroPlan plan, MacroZoneKind kind, byte biomeId, out MacroZoneV6 found)
        {
            found = default;
            if (!plan.Zones.IsCreated) return false;
            for (int i = 0; i < plan.Zones.Length; i++)
            {
                MacroZoneV6 z = plan.Zones[i];
                if (z.Kind == kind && z.BiomeId == biomeId)
                {
                    found = z;
                    return true;
                }
            }
            return false;
        }

        private static bool TryLocatePureBiome6Center(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            out int bestWx,
            out int bestWy,
            out int bestPureCells)
        {
            bestWx = 0;
            bestWy = 0;
            bestPureCells = 0;

            // 在距核心 260..460m 环形扫描（覆盖荒原外延带）
            for (int deg = 0; deg < 360; deg += 15)
            {
                float rad = deg * Mathf.Deg2Rad;
                for (int dist = 270; dist <= 450; dist += 60)
                {
                    int wx = Mathf.RoundToInt(Mathf.Cos(rad) * dist);
                    int wy = Mathf.RoundToInt(Mathf.Sin(rad) * dist);
                    int cx = TerrainV6Math.FloorDiv(wx, 32);
                    int cy = TerrainV6Math.FloorDiv(wy, 32);
                    TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);
                    int pure = 0;
                    for (int ly = 0; ly < 32; ly++)
                    {
                        for (int lx = 0; lx < 32; lx++)
                        {
                            int idx = ly * 32 + lx;
                            if (cd.Semantic[idx].BiomeId != BiomeIdV6.WastelandFringe) continue;
                            Color32 blend = cd.BlendPixels34[(ly + 1) * TerrainV6Const.ControlSize + (lx + 1)];
                            if (blend.b == 0 && blend.g == 0) pure++;
                        }
                    }
                    if (pure > bestPureCells)
                    {
                        bestPureCells = pure;
                        bestWx = cx * 32 + 16;
                        bestWy = cy * 32 + 16;
                        if (pure >= 980) return true;
                    }
                }
            }
            return bestPureCells >= 256;
        }

        private static bool InspectWaterMeshModes(
            TerrainV6GridSource src,
            TerrainV6MacroPlan plan,
            int cx,
            int cy,
            out Dictionary<byte, int> modeCounts)
        {
            modeCounts = new Dictionary<byte, int>();
            var code36 = new byte[TerrainV6Const.MeshHaloCells];
            var code34 = new byte[TerrainV6Const.ControlCells];
            var sem36 = new ChunkSemanticCell[TerrainV6Const.MeshHaloCells];
            FillHalo36And34FromSource(src, cx, cy, code36, code34, sem36);
            TerrainV6GridSource.ChunkData cd = src.GetOrGenerateChunk(cx, cy);

            using var ring = new TerrainV6ChunkBuildRing(1);
            var gMesh = new Mesh();
            var wMesh = new Mesh();
            try
            {
                int slot = ring.TrySchedule(
                    plan, TerrainV6Math.PackChunkKey(cx, cy), cx, cy,
                    TerrainV6LodLevel.Lod0_Full32, 0, 0, false, false, "earth", Vector3.zero,
                    code36, code34, cd.Hazard, sem36, cd.ControlPixels34, cd.BlendPixels34);
                if (slot < 0) return false;
                ring.CompleteApply(slot, 0, gMesh, wMesh, out bool hasWater, null, null, 0, 7, 8, 16, 18, 22, 23);
                if (!hasWater || wMesh.vertexCount == 0) return false;
                Color32[] cols = wMesh.colors32;
                for (int i = 0; i < cols.Length; i++)
                {
                    byte m = cols[i].b;
                    modeCounts.TryGetValue(m, out int prev);
                    modeCounts[m] = prev + 1;
                }
                return true;
            }
            finally
            {
                Object.DestroyImmediate(gMesh);
                Object.DestroyImmediate(wMesh);
            }
        }

        private static void FillHalo36And34FromSource(
            TerrainV6GridSource src,
            int cx,
            int cy,
            byte[] dstCode36,
            byte[] dstCode34,
            ChunkSemanticCell[] dstSem36)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo36 = TerrainV6Const.MeshHaloSize;
            const int Margin = TerrainV6Const.MeshHaloMargin;
            const int Halo34 = TerrainV6Const.ControlSize;

            var grid3x3 = new TerrainV6GridSource.ChunkData[9];
            for (int oy = -1; oy <= 1; oy++)
            {
                for (int ox = -1; ox <= 1; ox++)
                {
                    grid3x3[(oy + 1) * 3 + (ox + 1)] = src.GetOrGenerateChunk(cx + ox, cy + oy);
                }
            }

            for (int hy = 0; hy < Halo36; hy++)
            {
                int gy = hy - Margin;
                int oy = gy < 0 ? 0 : (gy >= CS ? 2 : 1);
                int ly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                for (int hx = 0; hx < Halo36; hx++)
                {
                    int gx = hx - Margin;
                    int ox = gx < 0 ? 0 : (gx >= CS ? 2 : 1);
                    int lx = gx < 0 ? CS + gx : (gx >= CS ? gx - CS : gx);
                    TerrainV6GridSource.ChunkData ncd = grid3x3[oy * 3 + ox];
                    int sIdx = ly * CS + lx;
                    int dIdx = hy * Halo36 + hx;
                    dstCode36[dIdx] = ncd.Terrain[sIdx];
                    dstSem36[dIdx] = ncd.Semantic[sIdx];
                }
            }

            for (int hy = 0; hy < Halo34; hy++)
            {
                for (int hx = 0; hx < Halo34; hx++)
                {
                    dstCode34[hy * Halo34 + hx] = dstCode36[(hy + 1) * Halo36 + (hx + 1)];
                }
            }
        }

        private static int CountLushCameraGrassInArea(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            int wxCenter,
            int wyCenter,
            int tileRadius,
            byte targetBiome)
        {
            int count = 0;
            int baseTx = Mathf.FloorToInt(wxCenter / TerrainV6CameraGrassConst.TileSizeM);
            int baseTz = Mathf.FloorToInt(wyCenter / TerrainV6CameraGrassConst.TileSizeM);
            using var gScratch = new TerrainV6CameraGrassScratch();
            var gM = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
            var gW = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
            var gS = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
            var gF = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
            var gC = new int[TerrainV6CameraGrassConst.CountSlots];

            for (int dz = -tileRadius; dz <= tileRadius; dz++)
            {
                for (int dx = -tileRadius; dx <= tileRadius; dx++)
                {
                    TerrainV6CameraGrassRunner.RunTileManaged(plan, in eco, Vector3.zero, baseTx + dx, baseTz + dz, 0, gScratch, gM, gW, gS, gF, gC);
                    count += CountGrassInstancesInBiome(plan, gM, gC[0], targetBiome);
                    count += CountGrassInstancesInBiome(plan, gW, gC[1], targetBiome);
                    count += CountGrassInstancesInBiome(plan, gF, gC[3], targetBiome);
                }
            }
            return count;
        }

        private static int CountGrassInstancesInBiome(TerrainV6MacroPlan plan, TerrainPropInstance[] arr, int len, byte targetBiome)
        {
            int cnt = 0;
            for (int i = 0; i < len; i++)
            {
                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, arr[i].PositionWS.x, arr[i].PositionWS.z);
                if (cs.DominantBiome == targetBiome) cnt++;
            }
            return cnt;
        }

        private static TerrainPropInstance[][] AllocateEcoSlots()
        {
            var slots = new TerrainPropInstance[TerrainV6EcoPropConst.CountSlots][];
            slots[0] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
            slots[1] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
            slots[2] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
            slots[3] = new TerrainPropInstance[TerrainV6EcoPropConst.CapTreeSpeciesPerTile];
            slots[4] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
            slots[5] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
            slots[6] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDeadwoodPerTile];
            slots[7] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
            slots[8] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
            slots[9] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
            slots[10] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCutbankPerTile];
            slots[11] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
            slots[12] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
            slots[13] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
            slots[14] = new TerrainPropInstance[TerrainV6EcoPropConst.CapRockClusterPerTile];
            slots[15] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
            slots[16] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
            slots[17] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
            slots[18] = new TerrainPropInstance[TerrainV6EcoPropConst.CapDiverseTreePerTile];
            slots[19] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
            slots[20] = new TerrainPropInstance[TerrainV6EcoPropConst.CapShrubPerTile];
            slots[21] = new TerrainPropInstance[TerrainV6EcoPropConst.CapVinePerTile];
            slots[22] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
            slots[23] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
            slots[24] = new TerrainPropInstance[TerrainV6EcoPropConst.CapCragPerTile];
            slots[25] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
            slots[26] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
            slots[27] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
            slots[28] = new TerrainPropInstance[TerrainV6EcoPropConst.CapStoryPropPerTile];
            return slots;
        }

        private static int CountEcoSlotInBiome(TerrainV6GridSource src, TerrainPropInstance[] arr, int len, byte targetBiome)
        {
            int cnt = 0;
            for (int i = 0; i < len; i++)
            {
                float3 p = arr[i].PositionWS;
                src.SampleSemantic(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.z), out _, out ChunkSemanticCell sem);
                if (sem.BiomeId == targetBiome) cnt++;
            }
            return cnt;
        }

        private static int CountEcoSlotPackedBiome(TerrainPropInstance[] arr, int len, byte targetBiome)
        {
            int cnt = 0;
            for (int i = 0; i < len; i++)
            {
                if ((arr[i].VisualPack & 0x0Fu) == targetBiome) cnt++;
            }
            return cnt;
        }

        private static bool IsCityObstacle(byte code) =>
            code == TerrainCodeV6.CoverWall || code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.Meltpit;

        private static float ColorDist(Color a, Color b)
        {
            float dr = a.r - b.r;
            float dg = a.g - b.g;
            float db = a.b - b.b;
            return Mathf.Sqrt(dr * dr + dg * dg + db * db);
        }
    }
}
