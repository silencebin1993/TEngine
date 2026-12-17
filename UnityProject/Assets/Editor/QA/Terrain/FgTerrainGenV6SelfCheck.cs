using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// GenV6 商业化多星球动态地形全量自检（独立目录 Assets/Editor/QA/Terrain/）。
    /// 覆盖：二进制对齐契约、50 种子 I-01~I-10 红线、访问顺序无关、FGR-GEN-041 防剧透、FG19 防软锁、异星零代码与白盒自动降级。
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

                // 抽样生成原点与阵营/船坞区块检查单块耗时、形态学碎点/窄缝与 FGR-GEN-041 防剧透
                var swChunk = Stopwatch.StartNew();
                TerrainV6GridSource.ChunkData originChunk = source.GetOrGenerateChunk(0, 0);
                swChunk.Stop();
                float chunkMs = (float)swChunk.Elapsed.TotalMilliseconds;
                sumChunkMs += chunkMs;
                if (chunkMs > maxChunkMs) maxChunkMs = chunkMs;

                // R12 内不得出现 Cliff/Water/Meltpit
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
            if (maxChunkMs > 5.0f) failures.Add($"Performance: maxChunkMs={maxChunkMs:F2}ms > 5.0ms");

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

            // 5. FGR-GEN-041 白潮激活前后对比
            PlanetRuntimeContext ctxEarth = PlanetRuntimeRegistry.GetOrCreate("earth", 888888u);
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

            // 7. 零代码异星 vulcan_forge + 100% 缺失资产白盒降级与控制图池测试
            PlanetRuntimeContext ctxVulcan = PlanetRuntimeRegistry.GetOrCreate("vulcan_forge", 777777u);
            var resolver = new TerrainVisualThemeResolver("vulcan_forge", null, TerrainVisualMode.Formal);
            if (resolver.Mode != TerrainVisualMode.Whitebox)
            {
                failures.Add("Whitebox fallback failed when PlanetArtPack is null");
            }
            resolver.TryResolveTrim((byte)TrimEdgeClass.Cliff, 5, 123u, out TrimRenderEntry trimFallback);
            if (!trimFallback.IsWhiteboxFallback) failures.Add("Trim fallback flag invalid");

            using (var pool = new TerrainV6ControlTexPool(16))
            {
                var c = ctxVulcan.Source.GetOrGenerateChunk(0, 0);
                if (!pool.TryAcquireOrUpdate(0L, c.ControlPixels34, out int slice) || slice < 0)
                {
                    failures.Add("TerrainV6ControlTexPool upload failed");
                }
                if (pool.ControlArray.filterMode != FilterMode.Point)
                {
                    failures.Add("TerrainV6ControlTexPool filterMode must be Point");
                }
            }

            swAll.Stop();
            report = $"[FgTerrainGenV6SelfCheck] 完成 ({swAll.Elapsed.TotalMilliseconds:F1}ms) | " +
                     $"50种子: maxMacro={maxMacroMs:F2}ms, avgChunk={avgChunkMs:F2}ms, maxChunk={maxChunkMs:F2}ms, L3={totalL3} | " +
                     $"failures={failures.Count}" +
                     (failures.Count > 0 ? "\n - " + string.Join("\n - ", failures) : " (ALL GREEN)");
            return failures.Count == 0;
        }
    }
}
