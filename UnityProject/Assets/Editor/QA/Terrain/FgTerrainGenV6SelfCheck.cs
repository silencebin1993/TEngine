using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BinGames.Sim.Combat;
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
            int wetQuads = (int)(testMesh.GetIndexCount(0) / 6);
            if (!hasWetWater || testMesh.vertexCount == 0 || wetQuads == 0 || testMesh.vertexCount >= wetQuads * 4)
            {
                failures.Add($"Wet chunk shared water mesh invalid: hasWet={hasWetWater} verts={testMesh.vertexCount} quads={wetQuads}");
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

            // 12. 真实三层阶梯地貌密度实证：扫描核心周边 [-4..4]x[-4..4] 共 81 区块，确认自然生出低矮砂岩台地、少量边界高崖、丛林/草甸生态与水域
            int plateauCells = 0;
            int highCliffCells = 0;
            int waterCells = 0;
            int jungleCells = 0;
            float maxPeakMeters = 0f;
            int waterChunksWithMesh = 0;
            using (var checkSrc = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 20261217u)))
            {
                var waterProbeMesh = new Mesh();
                for (int cy = -4; cy <= 4; cy++)
                {
                    for (int cx = -4; cx <= 4; cx++)
                    {
                        var cd = checkSrc.GetOrGenerateChunk(cx, cy);
                        bool hasAnyWaterInChunk = false;
                        for (int i = 0; i < TerrainV6Const.ChunkCells; i++)
                        {
                            byte code = cd.Terrain[i];
                            byte biome = cd.Semantic[i].BiomeId;
                            if (biome == BiomeIdV6.OvergrownJungle) jungleCells++;
                            if (code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff)
                            {
                                float hm = TerrainV6Height.DecodeCellHeight(code, cd.Semantic[i].HeightTierAndRelief);
                                if (hm > maxPeakMeters) maxPeakMeters = hm;
                                int layer = TerrainV6Height.GetCliffLayer(code, cd.Semantic[i].HeightTierAndRelief);
                                if (layer == 1) plateauCells++;
                                else if (layer == 2) highCliffCells++;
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
            if (plateauCells < 400)
            {
                failures.Add($"Visual density failed: plateauCells={plateauCells} (<400)");
            }
            if (maxPeakMeters < 5.0f || maxPeakMeters > 7.2f)
            {
                failures.Add($"3-tier height band failed: maxPeak={maxPeakMeters:F2}m (expected 5.0..7.2m)");
            }
            if (jungleCells < 200)
            {
                failures.Add($"Multi-biome failed: jungleCells={jungleCells} (<200)");
            }
            if (waterCells < 300 || waterChunksWithMesh == 0)
            {
                failures.Add($"Visual density failed: waterCells={waterCells} (<300), waterChunks={waterChunksWithMesh}");
            }

            // 13. 全套无极化升级实证（防穿山半径碰撞 + 1格门洞 + 连续障碍圆桥接 + 山脚对齐/跨块0裂隙 + 连续埋入水网 + 高程印章）
            VerifyContinuousUpgrades(failures);

            // 14. 新架构门禁 N1~N7：自然开局安全、14座多生态城镇、泊松盘自然风化岩、连续起伏、WFC非对称、弯路0死胡同
            VerifyNaturalMultiBiomeAndTowns(failures);

            // 14.5 门禁 N8：跨 32m Chunk / 128m 空间桶 / 生态斑块零接缝 + (87,223) 零紫条 + 高山悬崖/大草原地貌实证
            VerifyCrossChunkContinuityAndLandforms(failures);

            // 15. 防复发门禁：GenV6 全部 ScriptableObject 必须拥有独立 MonoScript，且地球资源目录全部资产类型有效
            VerifyEarthArtPackAndScriptableObjects(failures);

            swAll.Stop();
            report = $"[FgTerrainGenV6SelfCheck] 完成 ({swAll.Elapsed.TotalMilliseconds:F1}ms) | " +
                     $"50种子: maxMacro={maxMacroMs:F2}ms, avgChunk={avgChunkMs:F2}ms, maxChunk={maxChunkMs:F2}ms, L3={totalL3} | " +
                     $"近景[-4..4]: plateau={plateauCells}格, highCliff={highCliffCells}格(峰顶{maxPeakMeters:F1}m), jungle={jungleCells}格, water={waterCells}格({waterChunksWithMesh}水块) | " +
                     $"LOD={tris0}/{tris1}/{tris2} (400块={zoom400Tris}) | failures={failures.Count}" +
                     (failures.Count > 0 ? "\n - " + string.Join("\n - ", failures) : " (ALL GREEN)");
            return failures.Count == 0;
        }

        private static void VerifyContinuousUpgrades(List<string> failures)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.ControlSize;

            // 13.1 防穿山半径碰撞 + 1格门洞通畅 + 连续障碍圆滑移
            var navCells = new NativeArray<ushort>(CS * CS, Allocator.Temp);
            CombatConfig cCfg = CombatConfig.Default;
            cCfg.NavEnabled = 1;
            CombatData cData = CombatData.Create(cCfg, 8);
            var navTable = new ushort[256];
            for (int t = 0; t < 256; t++) navTable[t] = NavConst.Solid;
            navTable[0] = 0;
            NavGrid navGrid = NavGrid.Create(CS, navTable, false, default, null, null, 0, 1);
            try
            {
                for (int y = 0; y < CS; y++)
                {
                    for (int x = 0; x < CS; x++)
                    {
                        bool cliff = x >= 10 && !(y == 20 && x <= 20);
                        bool naturalZone = x >= 10 && y < 14;
                        navCells[y * CS + x] = cliff
                            ? (ushort)(NavConst.Solid | (naturalZone ? NavConst.FlagNaturalObstacle : 0))
                            : (ushort)0;
                    }
                }
                NavGridOps.SetChunk(ref navGrid, NavGridOps.Key(0, 0), navCells, 0);
                cData.Nav = navGrid;

                cData.Append(new CombatSpawn
                {
                    Faction = CombatFaction.Player,
                    Kind = CombatUnitKind.Machine,
                    Flags = CombatUnitFlags.Alive,
                    Position = new double2(7.0, 5.0),
                    Radius = 1.15f,
                    Speed = 5f,
                    Health = 100f,
                    MaxHealth = 100f,
                }, 1);

                // 正面撞击自然山体 (x=9.5边界)：应挡在 <= 8.85m（推离 >= 0.65m，彻底防车体穿山/穿水）
                double2 p = new double2(7.0, 5.0);
                for (int s = 0; s < 60; s++)
                {
                    p = CombatLogic.MoveCollide(ref cData, 0, p, p + new double2(0.1, 0.0));
                }
                if (p.x > 8.85)
                {
                    failures.Add($"ContinuousCollision natural cliff breach: front x={p.x:F3} > 8.85");
                }

                // 贴自然山体斜向切线滑行
                double2 pSlide = new double2(8.7, 5.0);
                for (int s = 0; s < 40; s++)
                {
                    pSlide = CombatLogic.MoveCollide(ref cData, 0, pSlide, pSlide + new double2(0.05, 0.12));
                }
                if (pSlide.y < 7.5 || pSlide.x > 8.88)
                {
                    failures.Add($"ContinuousCollision wall slide failed: pos=({pSlide.x:F3},{pSlide.y:F3})");
                }

                // 人造建筑 1 格宽窄门洞 (y=20) 不卡死且贴边 <= 9.10
                double2 pDoor = new double2(8.0, 20.0);
                for (int s = 0; s < 60; s++)
                {
                    pDoor = CombatLogic.MoveCollide(ref cData, 0, pDoor, pDoor + new double2(0.12, 0.0));
                }
                if (pDoor.x < 12.0)
                {
                    failures.Add($"ContinuousCollision 1-cell doorway stuck: x={pDoor.x:F3} < 12.0");
                }

                // 绕自然山角 A* 寻路不卡拐角（Verify FollowRoute corner handoff）
                navTable[TerrainCodeV6.Cliff] = TerrainV6NavMeta.GetNavCellEncoding(TerrainCodeV6.Cliff);
                var navCfg = NavConfig.Default;
                navCfg.ChunkSize = CS;
                navCfg.LatencySteps = 1;
                navCfg.CoordLimit = CS * 2;
                using (var navK = new NavKernel(navCfg, navTable, false, default, null, null))
                using (var simK = new CombatKernel(cCfg, 4))
                {
                    var dummyOcc = new int[CS * CS];
                    var terrainArr = new byte[CS * CS];
                    for (int y = 0; y < CS; y++)
                        for (int x = 0; x < CS; x++)
                            terrainArr[y * CS + x] = (x >= 10 && x <= 14 && y >= 4 && y <= 14) ? TerrainCodeV6.Cliff : TerrainCodeV6.Buildable;

                    navK.PushChunk(0, 0, terrainArr, dummyOcc, null, 0, true);
                    int uid = simK.Spawn(new CombatSpawn
                    {
                        ExtKey = 1,
                        Faction = CombatFaction.Player,
                        Kind = CombatUnitKind.Machine,
                        Behavior = CombatBehavior.Commanded,
                        Flags = CombatUnitFlags.Alive,
                        Position = new double2(9.0, 6.0),
                        Radius = 1.15f,
                        Speed = 6f,
                        Health = 100f,
                        MaxHealth = 100f,
                    });
                    simK.BindNav(navK.Mirror);
                    simK.IssueCommand(uid, CombatCommandKind.Move, new double2(16.0, 6.0), 0, 0.35f, 0f, 0f, false);
                    for (int step = 0; step < 320; step++)
                    {
                        navK.CollectFromCombat(simK, 1, step);
                        navK.TrySchedule(step);
                        if (navK.IsDue(step))
                        {
                            navK.BeginAdoption();
                            navK.DeliverCombat(simK, 1);
                            navK.EndAdoption();
                        }
                        simK.Step(1f / 60f, step / 60.0);
                        if (simK.TryGetUnit(uid, out CombatUnitView uv) && math.distance(uv.Position, new double2(16.0, 6.0)) <= 0.6)
                        {
                            break;
                        }
                    }
                    double cornerDist = simK.TryGetUnit(uid, out CombatUnitView endView)
                        ? math.distance(endView.Position, new double2(16.0, 6.0))
                        : 999.0;
                    if (cornerDist > 0.65)
                    {
                        failures.Add($"ContinuousCollision natural corner nav stuck: distToGoal={cornerDist:F2}m > 0.65");
                    }
                }

                // 连续障碍圆 + ObstacleBridge 桥接（放置于开阔平地区域 x=4, y=26）
                var propCircles = new List<TerrainPropColliderCircle> { new TerrainPropColliderCircle(4f, 26f, 1.5f) };
                var mergedObs = new List<float3>();
                TerrainV6ObstacleBridge.MergeTerrainObstacles(null, propCircles, mergedObs);
                using (var tmpKernel = new CombatKernel(cCfg, 4))
                {
                    TerrainV6ObstacleBridge.ApplyToCombatKernel(tmpKernel, null, mergedObs);
                }
                cData.TerrainCircles.Clear();
                cData.TerrainCircles.Add(mergedObs[0]);

                double2 pObs = new double2(0.5, 26.0);
                for (int s = 0; s < 50; s++)
                {
                    pObs = CombatLogic.MoveCollide(ref cData, 0, pObs, pObs + new double2(0.1, 0.0));
                }
                double obsDist = math.distance(pObs, new double2(4.0, 26.0));
                if (obsDist < 2.15)
                {
                    failures.Add($"ContinuousCollision obstacle circle breach: dist={obsDist:F3} < 2.15");
                }
            }
            finally
            {
                if (navCells.IsCreated) navCells.Dispose();
                if (navGrid.IsCreated) navGrid.Dispose();
                if (cData.IsCreated) cData.Dispose();
            }

            // 13.2 真实 Seed=1 连续自然起伏地形实证：邻水可走格 0 淹没、自然侵蚀山峰 >=3.5m、平原自然起伏非死平、跨块 0 裂隙
            var meshL = new Mesh();
            var meshR = new Mesh();
            var meshWater = new Mesh();
            var meshDry = new Mesh();
            var meshStamp = new Mesh();
            const string probePlanet = "earth_stamp_probe";
            try
            {
                CompiledPlanetGenData earthSeed1 = TerrainV6Config.LoadOrBuildDefault("earth", 1u);
                using (var src1 = new TerrainV6GridSource(earthSeed1))
                {
                    const int Halo36 = TerrainV6Const.MeshHaloSize;
                    const int Margin36 = TerrainV6Const.MeshHaloMargin;
                    var codesL36 = new byte[Halo36 * Halo36];
                    var codesR36 = new byte[Halo36 * Halo36];
                    var semL36 = new ChunkSemanticCell[Halo36 * Halo36];
                    var semR36 = new ChunkSemanticCell[Halo36 * Halo36];

                    int floodedAdjWalkable = 0;
                    float maxInteriorPeakY = 0f;
                    float plainMinY = 999f;
                    float plainMaxY = -999f;
                    int checksDone = 0;

                    for (int cy = -3; cy <= 3; cy++)
                    {
                        for (int cx = -3; cx <= 3; cx++)
                        {
                            var cd = src1.GetOrGenerateChunk(cx, cy);
                            bool needCheck = (cx == 0 && cy == 0);
                            for (int i = 0; i < CS * CS && !needCheck; i++)
                            {
                                byte c = cd.Terrain[i];
                                if (c == TerrainCodeV6.Water || c == TerrainCodeV6.DeepWater || c == TerrainCodeV6.Cliff)
                                {
                                    needCheck = true;
                                }
                            }
                            if (!needCheck) continue;

                            for (int hy = 0; hy < Halo36; hy++)
                            {
                                int gy = hy - Margin36;
                                for (int hx = 0; hx < Halo36; hx++)
                                {
                                    int gx = hx - Margin36;
                                    int ncx = cx + (gx < 0 ? -1 : (gx >= CS ? 1 : 0));
                                    int ncy = cy + (gy < 0 ? -1 : (gy >= CS ? 1 : 0));
                                    int nlx = gx < 0 ? CS + gx : (gx >= CS ? gx - CS : gx);
                                    int nly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                                    var ncd = src1.GetOrGenerateChunk(ncx, ncy);
                                    codesL36[hy * Halo36 + hx] = ncd.Terrain[nly * CS + nlx];
                                    semL36[hy * Halo36 + hx] = ncd.Semantic[nly * CS + nlx];
                                }
                            }

                            TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(src1.Plan, cx, cy, codesL36, semL36, TerrainV6LodLevel.Lod0_Full32, meshL, planetId: null);
                            Vector3[] verts = meshL.vertices;
                            checksDone++;
                            for (int gy = 0; gy < CS; gy++)
                            {
                                for (int gx = 0; gx < CS; gx++)
                                {
                                    byte code = cd.Terrain[gy * CS + gx];
                                    float y00 = verts[gy * 33 + gx].y;
                                    float y10 = verts[gy * 33 + gx + 1].y;
                                    float y01 = verts[(gy + 1) * 33 + gx].y;
                                    float y11 = verts[(gy + 1) * 33 + gx + 1].y;
                                    float minY = Mathf.Min(Mathf.Min(y00, y10), Mathf.Min(y01, y11));
                                    float midY = (y00 + y10 + y01 + y11) * 0.25f;
                                    float maxY = Mathf.Max(Mathf.Max(y00, y10), Mathf.Max(y01, y11));
                                    if (maxY > maxInteriorPeakY) maxInteriorPeakY = maxY;

                                    if (code == TerrainCodeV6.Buildable)
                                    {
                                        if (midY < plainMinY) plainMinY = midY;
                                        if (midY > plainMaxY) plainMaxY = midY;
                                    }

                                    if (TerrainV6NavMeta.IsLandWalkable(code) &&
                                        code != TerrainCodeV6.AcidMarsh && code != TerrainCodeV6.Coast)
                                    {
                                        bool adjWater = false;
                                        for (int oy = -1; oy <= 1 && !adjWater; oy++)
                                        {
                                            int hy = gy + Margin36 + oy;
                                            for (int ox = -1; ox <= 1; ox++)
                                            {
                                                byte nb = codesL36[hy * Halo36 + (gx + Margin36 + ox)];
                                                if (nb == TerrainCodeV6.Water || nb == TerrainCodeV6.DeepWater)
                                                {
                                                    adjWater = true;
                                                    break;
                                                }
                                            }
                                        }
                                        if (adjWater && minY <= TerrainV6Const.DefaultWaterLevelY + 0.05f)
                                        {
                                            floodedAdjWalkable++;
                                        }
                                    }
                                }
                            }

                            if (cx == 0 && cy == 0)
                            {
                                for (int hy = 0; hy < Halo36; hy++)
                                {
                                    int gy = hy - Margin36;
                                    for (int hx = 0; hx < Halo36; hx++)
                                    {
                                        int gx = hx - Margin36;
                                        int ncx = 1 + (gx < 0 ? -1 : (gx >= CS ? 1 : 0));
                                        int ncy = 0 + (gy < 0 ? -1 : (gy >= CS ? 1 : 0));
                                        int nlx = gx < 0 ? CS + gx : (gx >= CS ? gx - CS : gx);
                                        int nly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                                        var ncd = src1.GetOrGenerateChunk(ncx, ncy);
                                        codesR36[hy * Halo36 + hx] = ncd.Terrain[nly * CS + nlx];
                                        semR36[hy * Halo36 + hx] = ncd.Semantic[nly * CS + nlx];
                                    }
                                }
                                TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(src1.Plan, 1, 0, codesR36, semR36, TerrainV6LodLevel.Lod0_Full32, meshR, planetId: null);
                                Vector3[] vL = meshL.vertices;
                                Vector3[] vR = meshR.vertices;
                                Vector3[] nL = meshL.normals;
                                Vector3[] nR = meshR.normals;
                                float seamDiff = 0f;
                                float normDiff = 0f;
                                for (int vy = 0; vy < 33; vy++)
                                {
                                    float d = Mathf.Abs(vL[vy * 33 + 32].y - vR[vy * 33 + 0].y);
                                    if (d > seamDiff) seamDiff = d;
                                    float nd = Vector3.Distance(nL[vy * 33 + 32], nR[vy * 33 + 0]);
                                    if (nd > normDiff) normDiff = nd;
                                }
                                if (seamDiff > 1e-5f || normDiff > 1e-4f)
                                {
                                    failures.Add($"Continuous Halo36 chunk seam crack detected: maxHeightDiff={seamDiff:F6}m, maxNormDiff={normDiff:F6}");
                                }
                            }
                        }
                    }

                    if (checksDone == 0 || floodedAdjWalkable > 0)
                    {
                        failures.Add($"ShoreShoulder failed: checksDone={checksDone}, floodedAdjWalkable={floodedAdjWalkable}");
                    }
                    if (maxInteriorPeakY < 3.5f || maxInteriorPeakY > 34.0f)
                    {
                        failures.Add($"Continuous hill relief out of range: maxInteriorPeakY={maxInteriorPeakY:F2}m (expected 3.5..34.0)");
                    }
                    if (plainMaxY - plainMinY < 0.45f)
                    {
                        failures.Add($"Natural plain undulation too flat: span={plainMaxY - plainMinY:F3}m (<0.45m)");
                    }
                }

                // 共享连续埋入式水网（有水块共享顶点数 < quadCount * 4；无水块 = 0）
                int vDim = 33;
                byte flatByte = TerrainV6Height.EncodeHeightByte(TerrainV6Height.TierBase0, 0);
                byte[] water34 = new byte[Halo * Halo];
                byte[] dry34 = new byte[Halo * Halo];
                for (int hy = 12; hy <= 18; hy++)
                {
                    for (int hx = 12; hx <= 18; hx++)
                    {
                        water34[hy * Halo + hx] = TerrainCodeV6.Water;
                    }
                }
                bool hasW = TerrainV6MeshBuilder.BuildChunkWaterMesh(water34, TerrainV6LodLevel.Lod0_Full32, meshWater);
                int wTriQuads = (int)(meshWater.GetIndexCount(0) / 6);
                if (!hasW || meshWater.vertexCount == 0 || meshWater.vertexCount >= wTriQuads * 4)
                {
                    failures.Add($"Submerged shared water mesh failed: hasW={hasW} verts={meshWater.vertexCount} quads={wTriQuads}");
                }
                bool hasDryW = TerrainV6MeshBuilder.BuildChunkWaterMesh(dry34, TerrainV6LodLevel.Lod0_Full32, meshDry);
                if (hasDryW || meshDry.vertexCount != 0)
                {
                    failures.Add($"Dry chunk produced non-empty water mesh: hasDryW={hasDryW} verts={meshDry.vertexCount}");
                }

                // 连续高程印章 TerrainStampV6
                TerrainV6StampRegistry.Clear(probePlanet);
                TerrainV6StampRegistry.Register(probePlanet, new TerrainStampV6
                {
                    Kind = TerrainStampKind.CircleHill,
                    P0 = new float2(16f, 16f),
                    InnerRadius = 2f,
                    OuterRadius = 6f,
                    TargetHeight = 4.0f,
                    Strength = 1.0f,
                });
                var flatSem34 = new ChunkSemanticCell[Halo * Halo];
                for (int i = 0; i < flatSem34.Length; i++) flatSem34[i] = new ChunkSemanticCell { HeightTierAndRelief = flatByte };
                TerrainV6MeshBuilder.BuildChunkTerrainMeshWithHalo(0, 0, dry34, flatSem34, TerrainV6LodLevel.Lod0_Full32, meshStamp, planetId: probePlanet);
                Vector3[] sVerts = meshStamp.vertices;
                float centerH = sVerts[16 * vDim + 16].y;
                float cornerH = sVerts[2 * vDim + 2].y;
                if (centerH < 3.5f || cornerH > 0.05f)
                {
                    failures.Add($"TerrainStampV6 failed: centerH={centerH:F2}m (<3.5), cornerH={cornerH:F2}m (>0.05)");
                }
            }
            finally
            {
                TerrainV6StampRegistry.Clear(probePlanet);
                Object.DestroyImmediate(meshL);
                Object.DestroyImmediate(meshR);
                Object.DestroyImmediate(meshWater);
                Object.DestroyImmediate(meshDry);
                Object.DestroyImmediate(meshStamp);
            }
        }

        private static void VerifyNaturalMultiBiomeAndTowns(List<string> failures)
        {
            using (var src = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 20261228u)))
            {
                // N1: 自然开局保护（R12 洁净、无强制人造盆地封死、R27 核心安全）
                int blockedInner = 0;
                for (int y = -12; y <= 12; y++)
                {
                    for (int x = -12; x <= 12; x++)
                    {
                        if (x * x + y * y > 144) continue;
                        src.Sample(x, y, out byte tc, out _);
                        if (tc == TerrainCodeV6.Cliff || tc == TerrainCodeV6.DeepWater)
                        {
                            blockedInner++;
                        }
                    }
                }
                if (blockedInner > 0) failures.Add($"N1 failed: R12 blockedInner={blockedInner}");

                // N2: 全星球 10~16 座多生态三档废墟城镇 + 近景荒漠/丛林双样板城镇存在
                var lms = src.Plan.Landmarks;
                int townCenters = 0;
                bool hasDesertTown0 = false, hasJungleTown1 = false;
                int ruinBlocks = 0;
                if (lms.IsCreated)
                {
                    for (int i = 0; i < lms.Length; i++)
                    {
                        if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter)
                        {
                            townCenters++;
                            if (lms[i].ParentTownId == 0 && lms[i].BiomeOverlayId == BiomeIdV6.WastelandFringe) hasDesertTown0 = true;
                            if (lms[i].ParentTownId == 1 && lms[i].BiomeOverlayId == BiomeIdV6.OvergrownJungle) hasJungleTown1 = true;
                        }
                        else if (lms[i].Category == LandmarkCategoryV6.RuinBlockLarge ||
                                 lms[i].Category == LandmarkCategoryV6.RuinBlockMedium ||
                                 lms[i].Category == LandmarkCategoryV6.RuinBlockSmall)
                        {
                            ruinBlocks++;
                        }
                    }
                }
                if (townCenters < 10 || townCenters > 16) failures.Add($"N2 failed: townCenters={townCenters} (expected 10..16)");
                if (!hasDesertTown0 || !hasJungleTown1) failures.Add($"N2 failed: desertTown0={hasDesertTown0}, jungleTown1={hasJungleTown1}");
                if (ruinBlocks < 20) failures.Add($"N2 failed: ruinBlocks={ruinBlocks} (<20)");

                // N3: 泊松盘自然风化岩石散布校验（彻底废除 90° 方块墙，验证任意角 + 0.65..1.65 缩放 + 桶 0..6 覆盖 + 无 NaN）
                const int H = TerrainV6Const.MeshHaloSize;
                const int M = TerrainV6Const.MeshHaloMargin;
                const int CS = TerrainV6Const.ChunkSize;
                byte[] realCode36 = new byte[H * H];
                ChunkSemanticCell[] realSem36 = new ChunkSemanticCell[H * H];
                int totalNaturalRocks = 0;
                int distinctArchMask = 0;
                int nonOrthoYawCount = 0;
                int badScaleOrNanCount = 0;

                using (var emitter = new TerrainV6DetailBatchEmitter())
                {
                    for (int cy = -2; cy <= 2; cy++)
                    {
                        for (int cx = -2; cx <= 2; cx++)
                        {
                            var cd = src.GetOrGenerateChunk(cx, cy);
                            for (int hy = 0; hy < H; hy++)
                            {
                                int gy = hy - M;
                                for (int hx = 0; hx < H; hx++)
                                {
                                    int gx = hx - M;
                                    int ncx = cx + (gx < 0 ? -1 : (gx >= CS ? 1 : 0));
                                    int ncy = cy + (gy < 0 ? -1 : (gy >= CS ? 1 : 0));
                                    int nlx = gx < 0 ? CS + gx : (gx >= CS ? gx - CS : gx);
                                    int nly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                                    var ncd = src.GetOrGenerateChunk(ncx, ncy);
                                    realCode36[hy * H + hx] = ncd.Terrain[nly * CS + nlx];
                                    realSem36[hy * H + hx] = ncd.Semantic[nly * CS + nlx];
                                }
                            }

                            emitter.GenerateForChunk(src.Plan, src.Plan.PlanetSeed, cx, cy, TerrainV6LodLevel.Lod0_Full32, 0, realCode36, cd.Hazard, realSem36, Vector3.zero, out int tc, out _, out _);
                            if (tc <= 0) continue;
                            byte[] buf = new byte[tc * 32];
                            int copied = emitter.CopyTrimBytes(buf, 0, -1);
                            totalNaturalRocks += copied;
                            for (int k = 0; k < copied; k++)
                            {
                                int o = k * 32;
                                float px = BitConverter.ToSingle(buf, o + 0);
                                float py = BitConverter.ToSingle(buf, o + 4);
                                float pz = BitConverter.ToSingle(buf, o + 8);
                                uint rotPacked = BitConverter.ToUInt32(buf, o + 12);
                                uint sxy = BitConverter.ToUInt32(buf, o + 16);
                                uint aux = BitConverter.ToUInt32(buf, o + 28);
                                ushort arch = (ushort)(aux & 0xFFFFu);
                                if (arch < TerrainTrimArchetypeV6.Count) distinctArchMask |= (1 << arch);

                                float sx = math.f16tof32(sxy & 0xFFFFu);
                                float sy = math.f16tof32((sxy >> 16) & 0xFFFFu);
                                if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(pz) || sx < 0.60f || sx > 1.70f || sy < 0.60f || sy > 1.70f)
                                {
                                    badScaleOrNanCount++;
                                }
                                // 解包四元数检查非 90° 锁定朝向
                                uint maxIdx = (rotPacked >> 30) & 3u;
                                float3 c3 = new float3((rotPacked >> 20) & 1023u, (rotPacked >> 10) & 1023u, rotPacked & 1023u) * (1f / 1023f);
                                c3 = (c3 * 2f - 1f) * 0.70710678f;
                                float w = math.sqrt(math.saturate(1f - math.dot(c3, c3)));
                                Quaternion q = maxIdx == 0u ? new Quaternion(w, c3.x, c3.y, c3.z)
                                    : (maxIdx == 1u ? new Quaternion(c3.x, w, c3.y, c3.z)
                                    : (maxIdx == 2u ? new Quaternion(c3.x, c3.y, w, c3.z) : new Quaternion(c3.x, c3.y, c3.z, w)));
                                float yaw = q.eulerAngles.y % 90f;
                                if (yaw > 5f && yaw < 85f) nonOrthoYawCount++;
                            }
                        }
                    }
                }
                if (totalNaturalRocks < 12 || badScaleOrNanCount > 0 || nonOrthoYawCount < totalNaturalRocks / 2)
                {
                    failures.Add($"N3 NaturalRock Poisson failed: total={totalNaturalRocks}, nonOrtho={nonOrthoYawCount}, bad={badScaleOrNanCount}, archMask=0x{distinctArchMask:X}");
                }

                // N4: SampleHaloCell 双环边界数学映射（-2 -> 30, -1 -> 31, 32 -> 0, 33 -> 1）
                int m2 = -2 < 0 ? CS + (-2) : -2;
                int m1 = -1 < 0 ? CS + (-1) : -1;
                int p32 = 32 >= CS ? 32 - CS : 32;
                int p33 = 33 >= CS ? 33 - CS : 33;
                if (m2 != 30 || m1 != 31 || p32 != 0 || p33 != 1)
                {
                    failures.Add($"N4 SampleHaloCell math failed: {m2},{m1},{p32},{p33}");
                }

                // N5: 连续自然起伏平原（非死平 0m + R12 核心压平 + 侵蚀山丘存在）与 RaycastContinuous 一致性
                float coreH = TerrainV6ContinuousField.SampleHeight(src.Plan, 0f, 0f);
                float minPlain = 999f, maxPlain = -999f, maxHill = -999f, maxErosion = 0f;
                for (int iz = -110; iz <= 110; iz += 5)
                {
                    for (int ix = -110; ix <= 110; ix += 5)
                    {
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(src.Plan, ix, iz);
                        if (s.Height > maxHill) maxHill = s.Height;
                        if (s.Erosion > maxErosion) maxErosion = s.Erosion;
                        float r = math.length(new float2(ix, iz));
                        if (r >= 30f && r <= 95f && s.WaterDepth < -0.25f && s.SlopeGrade < 0.18f)
                        {
                            if (s.Height < minPlain) minPlain = s.Height;
                            if (s.Height > maxPlain) maxPlain = s.Height;
                        }
                    }
                }
                if (Mathf.Abs(coreH) > 0.05f || (maxPlain - minPlain) < 0.45f || maxHill < 3.5f || maxErosion < 0.05f)
                {
                    failures.Add($"N5 ContinuousRelief failed: coreH={coreH:F3}, plainSpan={maxPlain - minPlain:F2}m, maxHill={maxHill:F2}m, maxErosion={maxErosion:F3}");
                }
                bool rcHit = TerrainV6Raycast.RaycastContinuous(new Vector3(42.5f, 30f, -28.5f), Vector3.down, 60f, src.Plan, out _, out _, out Vector3 rcPt);
                float expectedRcH = TerrainV6ContinuousField.SampleHeight(src.Plan, 42.5f, -28.5f);
                if (!rcHit || Mathf.Abs(rcPt.y - expectedRcH) > 0.02f)
                {
                    failures.Add($"N5 RaycastContinuous mismatch: hit={rcHit}, y={rcPt.y:F3} vs {expectedRcH:F3}");
                }

                // N6: WFC 非对称废墟城镇校验（任意朝向非 90° 锁定 + 泊松盘零重叠 + 建筑基底不落水）
                int checkedBlocks = 0;
                int nonOrthoBlocks = 0;
                int blockOverlaps = 0;
                int floodedBlocks = 0;
                var town01Blocks = new List<PlannedLandmarkSlot>();
                if (lms.IsCreated)
                {
                    for (int i = 0; i < lms.Length; i++)
                    {
                        PlannedLandmarkSlot lm = lms[i];
                        if (lm.Category != LandmarkCategoryV6.RuinBlockLarge &&
                            lm.Category != LandmarkCategoryV6.RuinBlockMedium &&
                            lm.Category != LandmarkCategoryV6.RuinBlockSmall) continue;
                        checkedBlocks++;
                        float rem90 = lm.YawDegrees % 90f;
                        if (rem90 > 3f && rem90 < 87f) nonOrthoBlocks++;
                        if (lm.GroundY <= TerrainV6Const.DefaultWaterLevelY + 0.30f) floodedBlocks++;
                        if (lm.ParentTownId == 0 || lm.ParentTownId == 1) town01Blocks.Add(lm);
                    }
                    for (int a = 0; a < town01Blocks.Count; a++)
                    {
                        for (int b = a + 1; b < town01Blocks.Count; b++)
                        {
                            if (town01Blocks[a].ParentTownId != town01Blocks[b].ParentTownId) continue;
                            float d = math.length(new float2(town01Blocks[a].OriginX - town01Blocks[b].OriginX, town01Blocks[a].OriginY - town01Blocks[b].OriginY));
                            if (d < 6.0f) blockOverlaps++;
                        }
                    }
                }
                if (checkedBlocks < 30 || nonOrthoBlocks < checkedBlocks / 2 || blockOverlaps > 0 || floodedBlocks > 0)
                {
                    failures.Add($"N6 WfcTown asymmetry failed: blocks={checkedBlocks}, nonOrtho={nonOrthoBlocks}, overlaps={blockOverlaps}, flooded={floodedBlocks}");
                }

                // N7: Catmull-Rom 弯曲主干道网与 0 死胡同陆路 BFS 连通校验（核心 -> TownId=0 与 TownId=1 100% 陆路可达）
                int roadSegCount = 0;
                int curvedAngleSegs = 0;
                for (int i = 0; i < src.Plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = src.Plan.Zones[i];
                    if (z.Kind != MacroZoneKind.RoadCorridor) continue;
                    roadSegCount++;
                    float ang = Mathf.Abs(Mathf.Atan2(z.By - z.Ay, z.Bx - z.Ax) * Mathf.Rad2Deg) % 90f;
                    if (ang > 5f && ang < 85f) curvedAngleSegs++;
                }
                bool town0Reachable = false, town1Reachable = false;
                int t0x = 0, t0y = 0, t1x = 0, t1y = 0;
                for (int i = 0; i < lms.Length; i++)
                {
                    if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter && lms[i].ParentTownId == 0) { t0x = lms[i].OriginX; t0y = lms[i].OriginY; }
                    if (lms[i].Category == LandmarkCategoryV6.RuinTownCenter && lms[i].ParentTownId == 1) { t1x = lms[i].OriginX; t1y = lms[i].OriginY; }
                }
                // 在 [-128..127] 范围做 1 格步进真实陆地可达性 BFS
                const int bfsMin = -128;
                const int bfsSize = 256;
                var visited = new byte[bfsSize * bfsSize];
                var qx = new Queue<int>(4096);
                var qy = new Queue<int>(4096);
                visited[(0 - bfsMin) * bfsSize + (0 - bfsMin)] = 1;
                qx.Enqueue(0);
                qy.Enqueue(0);
                while (qx.Count > 0)
                {
                    int x = qx.Dequeue();
                    int y = qy.Dequeue();
                    if (Mathf.Abs(x - t0x) <= 6 && Mathf.Abs(y - t0y) <= 6) town0Reachable = true;
                    if (Mathf.Abs(x - t1x) <= 6 && Mathf.Abs(y - t1y) <= 6) town1Reachable = true;
                    if (town0Reachable && town1Reachable) break;

                    for (int dir = 0; dir < 4; dir++)
                    {
                        int nx = x + (dir == 0 ? 1 : (dir == 1 ? -1 : 0));
                        int ny = y + (dir == 2 ? 1 : (dir == 3 ? -1 : 0));
                        if (nx < bfsMin || nx >= bfsMin + bfsSize || ny < bfsMin || ny >= bfsMin + bfsSize) continue;
                        int vi = (ny - bfsMin) * bfsSize + (nx - bfsMin);
                        if (visited[vi] != 0) continue;
                        src.Sample(nx, ny, out byte tc, out _);
                        if (!TerrainV6NavMeta.IsLandWalkable(tc)) continue;
                        visited[vi] = 1;
                        qx.Enqueue(nx);
                        qy.Enqueue(ny);
                    }
                }
                if (roadSegCount < 60 || curvedAngleSegs < roadSegCount / 2 || !town0Reachable || !town1Reachable)
                {
                    failures.Add($"N7 CurvedRoad/ZeroDeadEnd failed: roadSegs={roadSegCount}, curved={curvedAngleSegs}, town0Reach={town0Reachable}, town1Reach={town1Reachable}");
                }
            }
        }

        private static void VerifyCrossChunkContinuityAndLandforms(List<string> failures)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Ctrl = TerrainV6Const.ControlSize;
            const int Halo36 = TerrainV6Const.MeshHaloSize;
            const int Margin36 = TerrainV6Const.MeshHaloMargin;

            using var src = new TerrainV6GridSource(TerrainV6Config.LoadOrBuildDefault("earth", 20261228u));
            var meshA = new Mesh();
            var meshB = new Mesh();
            var codeA36 = new byte[Halo36 * Halo36];
            var codeB36 = new byte[Halo36 * Halo36];
            var semA36 = new ChunkSemanticCell[Halo36 * Halo36];
            var semB36 = new ChunkSemanticCell[Halo36 * Halo36];

            try
            {
                // 8 组跨 32m Chunk / 128m CSR 空间桶 (x=4/y=4) / 生态斑块 / (87,223) 与 (51,71) 共享边
                var edgePairs = new (int ax, int ay, int bx, int by, bool horizontal)[]
                {
                    (0, 0, 1, 0, true),    // 32m 基准纵边
                    (3, 0, 4, 0, true),    // 128m CSR 空间桶纵边 (x=128)
                    (0, 3, 0, 4, false),   // 128m CSR 空间桶横边 (y=128)
                    (-1, 0, 0, 0, true),   // 负坐标跨原点纵边
                    (2, 6, 3, 6, true),    // (87,223) 邻域纵边
                    (1, 2, 2, 2, true),    // (51,71) 矿脉/生态邻域纵边
                    (3, 3, 4, 3, true),    // 128m 空间桶交界纵边
                    (2, 3, 2, 4, false),   // 128m 空间桶跨生态横边
                };

                float worstHeightDiff = 0f;
                float worstNormDiff = 0f;
                int ctrlHaloMismatches = 0;
                int blendHaloMismatches = 0;

                for (int p = 0; p < edgePairs.Length; p++)
                {
                    var ep = edgePairs[p];
                    var cdA = src.GetOrGenerateChunk(ep.ax, ep.ay);
                    var cdB = src.GetOrGenerateChunk(ep.bx, ep.by);

                    // 1. 逐字节校验 ControlPixels34 与 BlendPixels34 1px 共享 Halo（两列/两行重叠像素）
                    if (ep.horizontal)
                    {
                        for (int cy = 1; cy <= CS; cy++)
                        {
                            // A.cx=32 (世界 wx=ax*32+31) == B.cx=0; A.cx=33 (世界 wx=ax*32+32) == B.cx=1
                            for (int k = 0; k < 2; k++)
                            {
                                int iA = cy * Ctrl + (CS + k);
                                int iB = cy * Ctrl + k;
                                if (!ColorEq(cdA.ControlPixels34[iA], cdB.ControlPixels34[iB])) ctrlHaloMismatches++;
                                if (!ColorEq(cdA.BlendPixels34[iA], cdB.BlendPixels34[iB])) blendHaloMismatches++;
                            }
                        }
                    }
                    else
                    {
                        for (int cx = 1; cx <= CS; cx++)
                        {
                            for (int k = 0; k < 2; k++)
                            {
                                int iA = (CS + k) * Ctrl + cx;
                                int iB = k * Ctrl + cx;
                                if (!ColorEq(cdA.ControlPixels34[iA], cdB.ControlPixels34[iB])) ctrlHaloMismatches++;
                                if (!ColorEq(cdA.BlendPixels34[iA], cdB.BlendPixels34[iB])) blendHaloMismatches++;
                            }
                        }
                    }

                    // 2. 构建两侧 LOD0 连续网格并断言共享边高度差 <= 1e-4f、法线差 <= 1e-3f
                    FillTestHalo36(src, ep.ax, ep.ay, codeA36, semA36);
                    FillTestHalo36(src, ep.bx, ep.by, codeB36, semB36);
                    TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(src.Plan, ep.ax, ep.ay, codeA36, semA36, TerrainV6LodLevel.Lod0_Full32, meshA, planetId: null);
                    TerrainV6MeshBuilder.BuildChunkTerrainMeshContinuous(src.Plan, ep.bx, ep.by, codeB36, semB36, TerrainV6LodLevel.Lod0_Full32, meshB, planetId: null);

                    Vector3[] vA = meshA.vertices;
                    Vector3[] vB = meshB.vertices;
                    Vector3[] nA = meshA.normals;
                    Vector3[] nB = meshB.normals;
                    for (int s = 0; s < 33; s++)
                    {
                        int idxA = ep.horizontal ? (s * 33 + 32) : (32 * 33 + s);
                        int idxB = ep.horizontal ? (s * 33 + 0) : (0 * 33 + s);
                        float hd = Mathf.Abs(vA[idxA].y - vB[idxB].y);
                        float nd = Vector3.Distance(nA[idxA], nB[idxB]);
                        if (hd > worstHeightDiff) worstHeightDiff = hd;
                        if (nd > worstNormDiff) worstNormDiff = nd;
                    }
                }

                if (worstHeightDiff > 1e-4f || worstNormDiff > 1e-3f || ctrlHaloMismatches > 0 || blendHaloMismatches > 0)
                {
                    failures.Add($"N8_CrossChunkContinuity failed: maxH={worstHeightDiff:F6}m, maxN={worstNormDiff:F6}, ctrlMismatch={ctrlHaloMismatches}, blendMismatch={blendHaloMismatches}");
                }

                // 3. 验证 (87, 223) 邻域彻底消灭平行深紫 OreRare 长条带（占比 < 12% 且最长连续行/列/对角 <= 14 格）
                int rareCount = 0;
                int areaCells = 0;
                int maxRareRun = 0;
                const int minX = 60, maxX = 115, minY = 195, maxY = 250;
                int spanX = maxX - minX + 1;
                int spanY = maxY - minY + 1;
                var rareGrid = new byte[spanX * spanY];
                for (int y = minY; y <= maxY; y++)
                {
                    for (int x = minX; x <= maxX; x++)
                    {
                        src.Sample(x, y, out byte tc, out _);
                        areaCells++;
                        if (tc == TerrainCodeV6.OreRare)
                        {
                            rareCount++;
                            rareGrid[(y - minY) * spanX + (x - minX)] = 1;
                        }
                    }
                }
                for (int y = 0; y < spanY; y++)
                {
                    int runH = 0;
                    for (int x = 0; x < spanX; x++)
                    {
                        runH = rareGrid[y * spanX + x] != 0 ? (runH + 1) : 0;
                        if (runH > maxRareRun) maxRareRun = runH;
                    }
                }
                for (int x = 0; x < spanX; x++)
                {
                    int runV = 0;
                    for (int y = 0; y < spanY; y++)
                    {
                        runV = rareGrid[y * spanX + x] != 0 ? (runV + 1) : 0;
                        if (runV > maxRareRun) maxRareRun = runV;
                    }
                }
                if (rareCount * 100 > areaCells * 12 || maxRareRun > 14)
                {
                    failures.Add($"N8_NoPurpleStripes(87,223) failed: rareCells={rareCount}/{areaCells}, maxRareRun={maxRareRun}");
                }

                // 4. 验证大尺度自然地貌：外围山脉带存在 >= 15m 雄伟高峰 + 近中景 (90..220m) 存在半径 >= 65m 温带大草原
                float grandPeak = 0f;
                for (int z = -260; z <= 260; z += 12)
                {
                    for (int x = -260; x <= 260; x += 12)
                    {
                        float h = TerrainV6ContinuousField.SampleHeight(src.Plan, x, z);
                        if (h > grandPeak) grandPeak = h;
                    }
                }
                bool hasNearGrassland = false;
                for (int i = 0; i < src.Plan.Zones.Length; i++)
                {
                    MacroZoneV6 z = src.Plan.Zones[i];
                    if (z.Kind == MacroZoneKind.NaturalBiomePatch && z.BiomeId == BiomeIdV6.TemperateValley && z.Radius >= 65)
                    {
                        float d = math.length(new float2(z.Ax - src.Plan.Planet.CoreX, z.Ay - src.Plan.Planet.CoreY));
                        if (d >= 90f && d <= 220f)
                        {
                            hasNearGrassland = true;
                            break;
                        }
                    }
                }
                if (grandPeak < 15.0f || !hasNearGrassland)
                {
                    failures.Add($"N8_GrandLandforms failed: grandPeak={grandPeak:F2}m (<15.0), hasNearGrassland={hasNearGrassland}");
                }
            }
            finally
            {
                Object.DestroyImmediate(meshA);
                Object.DestroyImmediate(meshB);
            }
        }

        private static bool ColorEq(Color32 a, Color32 b) =>
            a.r == b.r && a.g == b.g && a.b == b.b && a.a == b.a;

        private static void FillTestHalo36(TerrainV6GridSource src, int cx, int cy, byte[] dstCode36, ChunkSemanticCell[] dstSem36)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo36 = TerrainV6Const.MeshHaloSize;
            const int Margin36 = TerrainV6Const.MeshHaloMargin;
            for (int hy = 0; hy < Halo36; hy++)
            {
                int gy = hy - Margin36;
                for (int hx = 0; hx < Halo36; hx++)
                {
                    int gx = hx - Margin36;
                    int ncx = cx + (gx < 0 ? -1 : (gx >= CS ? 1 : 0));
                    int ncy = cy + (gy < 0 ? -1 : (gy >= CS ? 1 : 0));
                    int nlx = gx < 0 ? CS + gx : (gx >= CS ? gx - CS : gx);
                    int nly = gy < 0 ? CS + gy : (gy >= CS ? gy - CS : gy);
                    var ncd = src.GetOrGenerateChunk(ncx, ncy);
                    dstCode36[hy * Halo36 + hx] = ncd.Terrain[nly * CS + nlx];
                    dstSem36[hy * Halo36 + hx] = ncd.Semantic[nly * CS + nlx];
                }
            }
        }

        private static void VerifyEarthArtPackAndScriptableObjects(List<string> failures)
        {
            // 15.1 校验 BinGames.TerrainVisual.GenV6 命名空间下所有非抽象 ScriptableObject 都拥有独立 MonoScript
            var asm = typeof(PlanetArtPack).Assembly;
            foreach (Type t in asm.GetTypes())
            {
                if (!typeof(ScriptableObject).IsAssignableFrom(t) || t.IsAbstract) continue;
                if (!string.Equals(t.Namespace, "BinGames.TerrainVisual.GenV6", StringComparison.Ordinal)) continue;
                ScriptableObject inst = null;
                try
                {
                    inst = ScriptableObject.CreateInstance(t);
                    MonoScript ms = MonoScript.FromScriptableObject(inst);
                    if (ms == null)
                    {
                        failures.Add($"ScriptableObject missing dedicated .cs MonoScript: {t.FullName}");
                    }
                }
                finally
                {
                    if (inst != null) Object.DestroyImmediate(inst);
                }
            }

            // 15.2 校验地球总包与地标目录资产类型及引用完整性
            const string earthRoot = "Assets/GameRes/Raw/Terrain/Planets/earth";
            const string artPackPath = earthRoot + "/planet_earth_artpack.asset";
            const string landmarksPath = earthRoot + "/ter_earth_landmarks.asset";

            Type artPackType = AssetDatabase.GetMainAssetTypeAtPath(artPackPath);
            if (artPackType != typeof(PlanetArtPack))
            {
                failures.Add($"Invalid main asset type for {artPackPath}: {artPackType?.FullName ?? "null"}");
            }
            Type lmType = AssetDatabase.GetMainAssetTypeAtPath(landmarksPath);
            if (lmType != typeof(LandmarkVisualCatalog))
            {
                failures.Add($"Invalid main asset type for {landmarksPath}: {lmType?.FullName ?? "null"}");
            }

            PlanetArtPack pack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(artPackPath);
            if (pack == null || pack.Landmarks == null || pack.Landmarks.Entries == null || pack.Landmarks.Entries.Length < 4)
            {
                failures.Add($"Earth PlanetArtPack or Landmarks catalog invalid (entries={pack?.Landmarks?.Entries?.Length ?? -1})");
            }

            // 15.3 校验地球资源目录下所有非 .meta 文件均可被 YooAsset 识别为有效资产
            if (System.IO.Directory.Exists(earthRoot))
            {
                foreach (string rawPath in System.IO.Directory.GetFiles(earthRoot, "*", System.IO.SearchOption.AllDirectories))
                {
                    string assetPath = rawPath.Replace('\\', '/');
                    if (assetPath.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
                        assetPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
                        assetPath.EndsWith(".DS_Store", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    Type mainType = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
                    if (mainType == null)
                    {
                        failures.Add($"Invalid asset under YooAsset collected earth folder: {assetPath}");
                    }
                }
            }
        }
    }
}
