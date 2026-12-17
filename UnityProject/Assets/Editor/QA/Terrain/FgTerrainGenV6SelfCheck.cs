using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BinGames.Sim.Nav;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic;
using GameLogic.Campaign;
using GameLogic.Campaign.Defense;
using GameLogic.Campaign.Grid;
using GameLogic.Campaign.Nav;
using GameLogic.Campaign.WorldGen;
using GameLogic.Campaign.WorldSim;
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
    /// GenV6 商业化多星球动态地形全量自检（独立目录 Assets/Editor/QA/Terrain/）。
    /// 覆盖 Phase 1~3 全链路：二进制对齐、50 种子 I-01~I-10、FGR-GEN-041 防剧透、I-07 防软锁、
    /// 异星零代码、白盒降级、3 级 Chunk LOD 网格、水体网格、32B 实例避让与上限、URP Shader 编译与 0 MeshCollider。
    /// </summary>
    public static class FgTerrainGenV6SelfCheck
    {
        [MenuItem("QA/Terrain/GenV6 商业化地形全量自检", false, 310)]
        public static void RunMenu()
        {
            bool ok = RunAll(out string report);
            if (ok)
            {
                Debug.Log(report);
            }
            else
            {
                Debug.LogError(report);
            }
        }

        public static void RunBatch()
        {
            bool ok = RunAll(out string report);
            Debug.Log(report);
            if (!ok)
            {
                throw new Exception(report);
            }
        }

        public static bool RunAll(out string report)
        {
            var failures = new List<string>();
            var swAll = Stopwatch.StartNew();

            // 1. 二进制对齐契约
            int semSize = Marshal.SizeOf<ChunkSemanticCell>();
            int propSize = Marshal.SizeOf<TerrainPropInstance>();
            if (semSize != 4) failures.Add($"ChunkSemanticCell size {semSize} != 4");
            if (propSize != 32) failures.Add($"TerrainPropInstance size {propSize} != 32");

            // 2. ramp(15) 坡面高度连续性与 DDA 拾取校验
            float prevH = -999f;
            for (int step = 0; step < 32; step++)
            {
                float h = TerrainV6Height.DecodeCellHeight(TerrainCodeV6.Ramp, TerrainV6Height.EncodeRampByte(TerrainV6Height.TierBase0, step));
                if (h <= prevH) failures.Add($"Ramp height not monotonic at step {step}: {h} <= {prevH}");
                prevH = h;
            }
            bool rayHit = TerrainV6Raycast.Raycast(
                new Vector3(5.5f, 10f, 5.5f),
                Vector3.down,
                20f,
                (int wx, int wy, out byte c, out byte hb) =>
                {
                    c = TerrainCodeV6.Ramp;
                    hb = TerrainV6Height.EncodeRampByte(TerrainV6Height.TierBase0, 16);
                    return true;
                },
                out int hitX,
                out int hitY,
                out Vector3 hitPt);
            if (!rayHit || hitX != 5 || hitY != 5 || Mathf.Abs(hitPt.y - 1.03125f) > 0.05f)
            {
                failures.Add($"TerrainV6Raycast failed: hit={rayHit} cell=({hitX},{hitY}) pt={hitPt}");
            }

            // 3. 预热 Burst / JIT 后执行 50 种子地球 CI 集验证
            using (var warmup = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 1u)))
            {
                warmup.GetOrGenerateChunk(0, 0);
                warmup.GetOrGenerateChunk(3, 3);
            }

            float maxMacroMs = 0f;
            float maxChunkMs = 0f;
            float sumChunkMs = 0f;
            int totalL3 = 0;
            for (int i = 0; i < 50; i++)
            {
                uint seed = (uint)(10001 + i * 7919);
                CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", seed);
                using var source = new TerrainV6GridSource(earth);
                MacroPlanSummary sum = source.Plan.Summary;
                if (sum.ElapsedMs > maxMacroMs) maxMacroMs = sum.ElapsedMs;
                totalL3 += sum.L3FallbackCount;

                if (sum.MinFactionAngleDeg < 60) failures.Add($"Seed {seed}: minAngle {sum.MinFactionAngleDeg} < 60");
                if (sum.NonOverlapPassed == 0) failures.Add($"Seed {seed}: territory overlap");
                if (sum.HomeClearPassed == 0) failures.Add($"Seed {seed}: territory intruded R200 home");
                if (sum.ReachabilityPassed == 0) failures.Add($"Seed {seed}: reachability failed");
                if (!sum.StartReport.AllPassed(true)) failures.Add($"Seed {seed}: StartGuarantee 5-level failed");
                if (sum.L3FallbackCount > 0) failures.Add($"Seed {seed}: L3FallbackCount={sum.L3FallbackCount} > 0");

                var swChunk = Stopwatch.StartNew();
                TerrainV6GridSource.ChunkData originChunk = source.GetOrGenerateChunk(0, 0);
                swChunk.Stop();
                float chunkMs = (float)swChunk.Elapsed.TotalMilliseconds;
                sumChunkMs += chunkMs;
                if (chunkMs > maxChunkMs) maxChunkMs = chunkMs;

                for (int ly = 0; ly < 32; ly++)
                {
                    for (int lx = 0; lx < 32; lx++)
                    {
                        int idx = ly * 32 + lx;
                        if (lx * lx + ly * ly <= 144 && (originChunk.Terrain[idx] == TerrainCodeV6.Cliff || originChunk.Terrain[idx] == TerrainCodeV6.Water))
                        {
                            failures.Add($"Seed {seed}: R12 start zone blocked at ({lx},{ly}) code={originChunk.Terrain[idx]}");
                            break;
                        }
                        if (originChunk.Semantic[idx].BiomeId == 5)
                        {
                            failures.Add($"Seed {seed}: FGR-GEN-041 spoiler BiomeId=5 at origin");
                            break;
                        }
                    }
                }
            }
            float avgChunkMs = sumChunkMs / 50f;
            if (maxMacroMs > 8.0f) failures.Add($"Performance: maxMacroMs={maxMacroMs:F2}ms > 8.0ms");
            if (avgChunkMs > 1.5f) failures.Add($"Performance: avgChunkMs={avgChunkMs:F2}ms > 1.5ms");
            if (maxChunkMs > 16.0f) failures.Add($"Performance: maxChunkMs={maxChunkMs:F2}ms > 16.0ms");
            else if (maxChunkMs > 5.0f) Debug.LogWarning($"[FgTerrainGenV6SelfCheck] 单次突发峰值受批处理/GC调度影响: maxChunkMs={maxChunkMs:F2}ms (avg={avgChunkMs:F2}ms <= 1.5ms)");

            // 4. 访问顺序无关验证 (FGR-GEN-002)
            CompiledPlanetGenData orderCfg = TerrainV6Config.LoadOrBuildDefault("earth", 424242u);
            using (var srcA = new TerrainV6GridSource(orderCfg))
            using (var srcB = new TerrainV6GridSource(orderCfg))
            {
                for (int y = -2; y <= 1; y++)
                    for (int x = -2; x <= 1; x++)
                        srcA.GetOrGenerateChunk(x, y);

                for (int y = 1; y >= -2; y--)
                    for (int x = 1; x >= -2; x--)
                        srcB.GetOrGenerateChunk(x, y);

                var cA = srcA.GetOrGenerateChunk(0, 0);
                var cB = srcB.GetOrGenerateChunk(0, 0);
                for (int k = 0; k < TerrainV6Const.ChunkCells; k++)
                {
                    if (cA.Terrain[k] != cB.Terrain[k] || cA.Semantic[k].BiomeId != cB.Semantic[k].BiomeId)
                    {
                        failures.Add($"FGR-GEN-002 order independence broken at cell {k}");
                        break;
                    }
                }
            }

            // 5. FGR-GEN-041 白潮激活前后对比（使用独立局部上下文，确保多次执行 100% 幂等不污染全局注册表）
            using var ctxEarth = new PlanetRuntimeContext(TerrainV6Config.LoadOrBuildDefault("earth", 888888u));
            if (ctxEarth.Source.Plan.TryGetWhiteTideReserve(out int wtX, out int wtY, out _))
            {
                ctxEarth.Source.SampleSemantic(wtX, wtY, out _, out ChunkSemanticCell beforeWt);
                if (beforeWt.BiomeId == 5) failures.Add("FGR-GEN-041 failed: BiomeId=5 appeared before activation");
                ctxEarth.ActivateWhiteTideBeachhead();
                ctxEarth.Source.SampleSemantic(wtX, wtY, out _, out ChunkSemanticCell afterWt);
                if (afterWt.BiomeId != 5) failures.Add("FGR-GEN-041 failed: BiomeId=5 not active after Beachhead activation");
            }

            // 6. I-07 FG19 防软锁门禁
            if (ctxEarth.CanModifyTerrainCell(0, 0, TerrainCodeV6.Meltpit))
            {
                failures.Add("I-07 failed: allowed Meltpit inside core R12 protection");
            }

            // 7. 零代码异星 vulcan_forge + 白盒降级 + 控制图池校验
            PlanetRuntimeContext ctxVulcan = PlanetRuntimeRegistry.GetOrCreate("vulcan_forge", 777777u);
            var resolver = new TerrainVisualThemeResolver("vulcan_forge", null, TerrainVisualMode.Formal);
            if (resolver.Mode != TerrainVisualMode.Whitebox)
            {
                failures.Add("Whitebox fallback failed when PlanetArtPack is null");
            }
            resolver.TryResolveTrim((byte)TrimEdgeClass.Cliff, 5, 123u, out TrimRenderEntry trimFallback);
            if (!trimFallback.IsWhiteboxFallback) failures.Add("Trim fallback flag invalid");

            // 8. Phase 2+3：URP 正式着色器真编译校验
            Shader groundShader = Shader.Find(TerrainV6ChunkRenderer.GroundShaderName);
            Shader waterShader = Shader.Find(TerrainV6ChunkRenderer.WaterShaderName);
            if (groundShader == null || !groundShader.isSupported)
            {
                failures.Add($"URP shader missing or unsupported: {TerrainV6ChunkRenderer.GroundShaderName}");
            }
            if (waterShader == null || !waterShader.isSupported)
            {
                failures.Add($"URP shader missing or unsupported: {TerrainV6ChunkRenderer.WaterShaderName}");
            }
            foreach (string sname in new[] { TerrainV6ChunkRenderer.GroundShaderName, TerrainV6ChunkRenderer.WaterShaderName, "BinGames/Terrain/MatteProps" })
            {
                Shader sh = Shader.Find(sname);
                if (sh == null)
                {
                    failures.Add($"Shader missing: {sname}");
                }
                else
                {
                    int msgCount = ShaderUtil.GetShaderMessageCount(sh);
                    if (msgCount > 0)
                    {
                        failures.Add($"Shader {sname} has {msgCount} compiler warning/error(s)");
                    }
                }
            }

            // 9. Phase 2：Burst 3 级 LOD 网格、水体网格与 32B 实例红线校验
            var testMesh = new Mesh();
            TerrainV6GridSource.ChunkData sampleChunk = ctxEarth.Source.GetOrGenerateChunk(0, 0);
            TerrainV6MeshBuilder.BuildChunkTerrainMesh(sampleChunk.Terrain, sampleChunk.Semantic, TerrainV6LodLevel.Lod0_Full32, testMesh);
            int tris0 = testMesh.triangles.Length / 3;
            TerrainV6MeshBuilder.BuildChunkTerrainMesh(sampleChunk.Terrain, sampleChunk.Semantic, TerrainV6LodLevel.Lod1_Half16, testMesh);
            int tris1 = testMesh.triangles.Length / 3;
            TerrainV6MeshBuilder.BuildChunkTerrainMesh(sampleChunk.Terrain, sampleChunk.Semantic, TerrainV6LodLevel.Lod2_Coarse8, testMesh);
            int tris2 = testMesh.triangles.Length / 3;

            if (tris0 != 2048 || tris1 != 512 || tris2 != 128)
            {
                failures.Add($"LOD triangle counts mismatch: {tris0}/{tris1}/{tris2} != 2048/512/128");
            }
            // 400 块极限缩远场景三角面预算校验（25*LOD0 + 96*LOD1 + 279*LOD2 <= 450,000）
            int zoom400Tris = 25 * tris0 + 96 * tris1 + 279 * tris2;
            if (zoom400Tris > 450000)
            {
                failures.Add($"400-chunk zoom-out tris {zoom400Tris} > 450000");
            }

            // 水体网格：全干地 0 顶点；含水域区块 > 0 顶点
            var dryCode = new byte[TerrainV6Const.ChunkCells];
            bool hasDryWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(dryCode, TerrainV6LodLevel.Lod0_Full32, testMesh);
            if (hasDryWater || testMesh.vertexCount != 0)
            {
                failures.Add("Dry chunk should produce 0 water vertices");
            }
            var wetCode = new byte[TerrainV6Const.ChunkCells];
            wetCode[0] = TerrainCodeV6.Water;
            wetCode[1] = TerrainCodeV6.DeepWater;
            bool hasWetWater = TerrainV6MeshBuilder.BuildChunkWaterMesh(wetCode, TerrainV6LodLevel.Lod0_Full32, testMesh);
            if (!hasWetWater || testMesh.vertexCount != 8)
            {
                failures.Add($"Wet chunk water mesh vertexCount {testMesh.vertexCount} != 8");
            }
            Object.DestroyImmediate(testMesh);

            // 实例数量上限 & 0 侵占红线
            var instList = new NativeList<TerrainPropInstance>(128, Allocator.TempJob);
            TerrainV6MeshBuilder.EmitChunkInstances(ctxEarth.Source.Plan.PlanetSeed, 1, 1, TerrainV6LodLevel.Lod0_Full32, 0,
                sampleChunk.Terrain, sampleChunk.Hazard, sampleChunk.Semantic, instList);
            if (instList.Length > 96) failures.Add($"LOD0 instances {instList.Length} > 96");
            TerrainV6MeshBuilder.EmitChunkInstances(ctxEarth.Source.Plan.PlanetSeed, 1, 1, TerrainV6LodLevel.Lod1_Half16, 0,
                sampleChunk.Terrain, sampleChunk.Hazard, sampleChunk.Semantic, instList);
            if (instList.Length > 16) failures.Add($"LOD1 instances {instList.Length} > 16");
            TerrainV6MeshBuilder.EmitChunkInstances(ctxEarth.Source.Plan.PlanetSeed, 1, 1, TerrainV6LodLevel.Lod2_Coarse8, 0,
                sampleChunk.Terrain, sampleChunk.Hazard, sampleChunk.Semantic, instList);
            if (instList.Length != 0) failures.Add($"LOD2 instances {instList.Length} != 0");
            instList.Dispose();

            // 10. Phase 2+3：真实驱动 TerrainV6WorldPresenter + 0 MeshCollider + Whitebox/Formal 零 Sim 漂移
            var testRoot = new GameObject("_TerrainV6SelfCheckRoot");
            try
            {
                using var presenter = new TerrainV6WorldPresenter(ctxVulcan, testRoot.transform, 64);
                presenter.SyncWindow(Vector3.zero, 2, 0.35f, 0.016f, buildAllImmediate: true);
                if (presenter.Renderer.ActiveChunkCount != 25)
                {
                    failures.Add($"Presenter active chunk count {presenter.Renderer.ActiveChunkCount} != 25");
                }
                if (presenter.Renderer.ControlPool.ControlArray.filterMode != FilterMode.Point)
                {
                    failures.Add("ControlTexPool filterMode must be Point");
                }
                Collider[] colliders = testRoot.GetComponentsInChildren<Collider>(true);
                if (colliders != null && colliders.Length > 0)
                {
                    failures.Add($"Found {colliders.Length} unexpected Collider(s) on TerrainV6 render tree");
                }
                if (presenter.Atmosphere.EffectiveEmissionPreservation < 0.90f)
                {
                    failures.Add($"Night emission preservation {presenter.Atmosphere.EffectiveEmissionPreservation} < 0.90");
                }

                // 切换视觉模式前后 Sim 区块数据逐字节一致
                byte[] beforeSwitch = new byte[TerrainV6Const.ChunkCells];
                Array.Copy(ctxVulcan.Source.GetOrGenerateChunk(0, 0).Terrain, beforeSwitch, TerrainV6Const.ChunkCells);
                presenter.SetVisualMode(TerrainVisualMode.Formal);
                presenter.SyncWindow(Vector3.zero, 2, 0.85f, 0.016f, buildAllImmediate: true);
                byte[] afterSwitch = ctxVulcan.Source.GetOrGenerateChunk(0, 0).Terrain;
                for (int k = 0; k < TerrainV6Const.ChunkCells; k++)
                {
                    if (beforeSwitch[k] != afterSwitch[k])
                    {
                        failures.Add($"Sim drift after visual mode switch at cell {k}");
                        break;
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(testRoot);
            }

            // 11. Phase 4：正式战役主线接线与老存档兼容实测
            try
            {
                // 11a. 新开局 GenV6 数据源、NavService 8类掩码、WorldPlanetView 3D URP 真实驱动
                CampaignState genV6Campaign = MainMenuUI.BuildNewCampaignState(
                    "genv6-phase4-check",
                    20261217,
                    WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                    DifficultyService.Preset(DifficultyService.Standard));
                genV6Campaign.Grid.TerrainSourceId = TerrainV6GridSource.Id;

                HomeGridMap mapV6 = HomeGridService.MapFor(genV6Campaign);
                if (!(mapV6.TerrainSource is TerrainV6GridSource))
                {
                    failures.Add("Phase 4: HomeGridService.MapFor did not bind TerrainV6GridSource");
                }
                if (!WorldGenService.UsesWorldGen(genV6Campaign))
                {
                    failures.Add("Phase 4: WorldGenService.UsesWorldGen returned false for GenV6");
                }
                if (!WorldGenService.ValidateForLoad(genV6Campaign, out SaveFailureReason loadReason, out string loadMsg))
                {
                    failures.Add($"Phase 4: ValidateForLoad rejected GenV6 ({loadReason}: {loadMsg})");
                }

                NavService.Bind(genV6Campaign);
                ushort[] navTable = TerrainV6GridSource.BuildNavTerrainCellTable();

                // 验证 GenV6 远距坐标寻路走廊自动推送（杜绝遗产/突袭点返回 NavStatus.Failed(3)）
                foreach (var targetCell in new[] { new GridCell(-352, -160), new GridCell(320, 280) })
                {
                    GridCell dst = targetCell;
                    for (int r = 0; r <= 12; r++)
                    {
                        if (WorldGenQuery.IsWalkableGenerated(genV6Campaign, targetCell.X + r, targetCell.Y))
                        {
                            dst = new GridCell(targetCell.X + r, targetCell.Y);
                            break;
                        }
                    }
                    bool started = NavService.StartBackground(
                        NavService.OwnerHeritageReach, 1, 900 + dst.X,
                        NavConst.ClassPlayer, HomeGridService.CorePivot(genV6Campaign), dst, allowPartial: true);
                    var pts = new List<int2>();
                    NavResult navRes = default;
                    bool collected = started && NavService.CollectBackground(pts, out navRes);
                    if (!started || !collected || navRes.Status == NavStatus.Failed)
                    {
                        failures.Add($"Phase 4: GenV6 distant nav failed to ({dst.X},{dst.Y}): started={started} collected={collected} status={navRes.Status}");
                    }
                }

                // 验证 GenV6 下全部剧情遗产(Story==1，最远 > 2300m) 均可从核心寻路到达
                GameLogic.Campaign.Env.HeritageService.EnsurePlaced(genV6Campaign);
                var expState = GameLogic.Campaign.Env.HomeExplorationService.StateOf(genV6Campaign);
                int storyChecked = 0;
                for (int hi = 0; hi < (expState?.HeritageIds?.Length ?? 0); hi++)
                {
                    var hRow = GameLogic.Campaign.Env.HeritageService.Find(expState.HeritageIds[hi]);
                    if (hRow == null || hRow.Story != 1) continue;
                    string relicId = expState.HeritageRelics[hi];
                    if (!GameLogic.Campaign.Env.HomeExplorationService.TryGetRelic(genV6Campaign, relicId, out var rInfo))
                    {
                        failures.Add($"Phase 4: Heritage {hRow.Id} missing relic {relicId}");
                        continue;
                    }
                    bool hStarted = NavService.StartBackground(
                        NavService.OwnerHeritageReach, hi + 1, 1200 + hi,
                        NavConst.ClassPlayer, HomeGridService.CorePivot(genV6Campaign), new GridCell(rInfo.X, rInfo.Y), allowPartial: true);
                    var hPts = new List<int2>();
                    NavResult hRes = default;
                    bool hCol = hStarted && NavService.CollectBackground(hPts, out hRes);
                    bool hNear = hRes.Status == NavStatus.Partial && hPts.Count > 0 &&
                                 ((long)(hRes.End.x - rInfo.X) * (hRes.End.x - rInfo.X) + (long)(hRes.End.y - rInfo.Y) * (hRes.End.y - rInfo.Y) <= 4);
                    if (!hCol || (hRes.Status != NavStatus.Ok && !hNear))
                    {
                        failures.Add($"Phase 4: Story heritage {hRow.Id} unreachable at ({rInfo.X},{rInfo.Y}): status={hRes.Status}");
                    }
                    storyChecked++;
                }
                if (storyChecked == 0)
                {
                    failures.Add("Phase 4: No story heritage relics found for GenV6 reachability check");
                }
                if ((navTable[TerrainCodeV6.DeepWater] & (1 << NavConst.ClassPlayer)) == 0 ||
                    (navTable[TerrainCodeV6.DeepWater] & (1 << NavConst.ClassNaval)) != 0)
                {
                    failures.Add("Phase 4: NavTable deep_water mask invalid");
                }
                if ((navTable[TerrainCodeV6.LowCliff] & (1 << NavConst.ClassPlayer)) == 0 ||
                    (navTable[TerrainCodeV6.LowCliff] & (1 << NavConst.ClassClimb)) != 0)
                {
                    failures.Add("Phase 4: NavTable low_cliff mask invalid");
                }
                if ((navTable[TerrainCodeV6.Road] & (1 << NavConst.ClassPlayer)) != 0 ||
                    (navTable[TerrainCodeV6.Road] & (1 << NavConst.ClassNaval)) == 0)
                {
                    failures.Add("Phase 4: NavTable road mask invalid");
                }

                WorldPlanetView.SetVisible(true);
                WorldPlanetView.Tick(genV6Campaign, HomeGridService.CorePivot(genV6Campaign));
                if (!WorldPlanetView.GenV6Active || !WorldPlanetView.TerrainShown)
                {
                    failures.Add("Phase 4: WorldPlanetView failed to activate GenV6 presenter");
                }
                if (WorldPlanetView.GenV6Presenter == null || WorldPlanetView.GenV6Presenter.ActiveChunkCount <= 0)
                {
                    failures.Add("Phase 4: GenV6Presenter active chunk count == 0");
                }
                else
                {
                    var rend = WorldPlanetView.GenV6Presenter.Renderer;
                    if (rend.GroundShaderNameLoaded != TerrainV6ChunkRenderer.GroundShaderName)
                    {
                        failures.Add($"Phase 4: Unexpected ground shader '{rend.GroundShaderNameLoaded}'");
                    }
                    if (rend.WaterShaderNameLoaded != TerrainV6ChunkRenderer.WaterShaderName)
                    {
                        failures.Add($"Phase 4: Unexpected water shader '{rend.WaterShaderNameLoaded}'");
                    }
                    if (Vector3.Distance(rend.OriginOffset, new Vector3(-0.5f, -0.04f, -0.5f)) > 0.001f)
                    {
                        failures.Add($"Phase 4: OriginOffset mismatch {rend.OriginOffset}");
                    }
                }

                // 验证 ViewOrigin 浮动原点漂移后依然刷新零异常
                BinGames.Sim.ViewOrigin.SetOrigin(new double2(128.0, -96.0));
                WorldPlanetView.Tick(genV6Campaign, HomeGridService.CorePivot(genV6Campaign));
                BinGames.Sim.ViewOrigin.Reset();

                // 11b. v5 老存档兼容：逻辑层保持 WorldTerrainSource 且不崩，画面自动走 GenV6 3D 升级
                CampaignState legacyV5 = MainMenuUI.BuildNewCampaignState(
                    "genv6-v5compat-check",
                    20261217,
                    WorldSettings.Resolve(WorldGenVersions.Current, WorldGenContent.DefaultPresetId),
                    DifficultyService.Preset(DifficultyService.Standard));
                HomeGridMap mapV5 = HomeGridService.MapFor(legacyV5);
                if (!(mapV5.TerrainSource is WorldTerrainSource))
                {
                    failures.Add("Phase 4: Legacy v5 campaign did not stay on WorldTerrainSource");
                }
                WorldPlanetView.Tick(legacyV5, HomeGridService.CorePivot(legacyV5));
                if (!WorldPlanetView.GenV6Active || WorldPlanetView.GenV6Presenter.ActiveChunkCount <= 0)
                {
                    failures.Add("Phase 4: Legacy v5 campaign failed GenV6 visual upgrade render");
                }
            }
            finally
            {
                WorldPlanetView.Shutdown();
                NavService.Unload();
                HomeGridService.Invalidate();
                BinGames.Sim.ViewOrigin.Reset();
            }

            // 12. 真实地貌视觉密度实证：扫描核心周边 [-3..3]x[-3..3] 共 49 区块，确认稳定生出连绵高山与河道水域
            int mountainCells = 0;
            int waterCells = 0;
            float maxPeakMeters = 0f;
            int waterChunksWithMesh = 0;
            using (var checkSrc = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 20261217u)))
            {
                var waterProbeMesh = new Mesh();
                for (int cy = -3; cy <= 3; cy++)
                {
                    for (int cx = -3; cx <= 3; cx++)
                    {
                        var cd = checkSrc.GetOrGenerateChunk(cx, cy);
                        bool hasAnyWaterInChunk = false;
                        for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
                        {
                            byte code = cd.Terrain[i];
                            if (code == TerrainCodeV6.Cliff)
                            {
                                mountainCells++;
                                float hm = TerrainV6Height.DecodeCellHeight(code, cd.Semantic[i].HeightTierAndRelief);
                                if (hm > maxPeakMeters) maxPeakMeters = hm;
                            }
                            else if (code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.AcidMarsh)
                            {
                                waterCells++;
                                hasAnyWaterInChunk = true;
                            }
                        }
                        if (hasAnyWaterInChunk && TerrainV6MeshBuilder.BuildChunkWaterMesh(cd.Terrain, TerrainV6LodLevel.Lod0_Full32, waterProbeMesh) && waterProbeMesh.vertexCount > 0)
                        {
                            waterChunksWithMesh++;
                        }
                    }
                }
                Object.DestroyImmediate(waterProbeMesh);
            }
            if (mountainCells < 500 || maxPeakMeters < 9.0f)
            {
                failures.Add($"Visual density failed: mountainCells={mountainCells} (<500), maxPeak={maxPeakMeters:F2}m (<9.0m)");
            }
            if (waterCells < 300 || waterChunksWithMesh == 0)
            {
                failures.Add($"Visual density failed: waterCells={waterCells} (<300), waterChunks={waterChunksWithMesh}");
            }

            swAll.Stop();
            report = $"[FgTerrainGenV6SelfCheck] 完成 ({swAll.Elapsed.TotalMilliseconds:F1}ms) | " +
                     $"50种子: maxMacro={maxMacroMs:F2}ms, avgChunk={avgChunkMs:F2}ms, maxChunk={maxChunkMs:F2}ms, L3={totalL3} | " +
                     $"近景[-3..3]: mountain={mountainCells}格(峰顶{maxPeakMeters:F1}m), water={waterCells}格({waterChunksWithMesh}水块) | " +
                     $"LOD={tris0}/{tris1}/{tris2} (400块={zoom400Tris}) | failures={failures.Count}" +
                     (failures.Count > 0 ? "\n - " + string.Join("\n - ", failures) : " (ALL GREEN)");
            return failures.Count == 0;
        }
    }
}
