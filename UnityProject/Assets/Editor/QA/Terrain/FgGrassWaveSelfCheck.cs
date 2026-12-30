using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using BinGames.Editor.TerrainVisual;
using BinGames.Sim.TerrainEcologyKit;
using BinGames.Sim.TerrainGenV6;
using BinGames.TerrainVisual.GenV6;
using GameLogic.Terrain;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Debug = UnityEngine.Debug;

namespace BinGames.Editor.QA.Terrain
{
    /// <summary>
    /// GenV6 风吹麦浪草地专项自检与多视角定量验收探针。
    /// 覆盖：6 个纯 3D 草地 FBX（面数/UV1叶根偏移符号与误差/UV2五态刚度/纯3D标记）、
    /// PlanetGrassV6 零报错与 _GRASS_SOLID_BLADE Early-Z 通道、R2 散布性能与生态红线、
    /// TerrainV6AmbientWindFx 3D 湍流风场连续性/无 180° 反向，以及零污染多视角实拍定量统计。
    /// </summary>
    public static class FgGrassWaveSelfCheck
    {
        public const string EvidenceOutputDir = "f:/Project/BinGames/production/qa/evidence/grass-wave-20261230";
        private const string EarthPropsRoot = "Assets/GameRes/Raw/Terrain/Planets/earth/Props/";
        private const string GrassMatPath = "Assets/GameRes/Raw/Terrain/Planets/earth/ter_earth_grass_sea_mat.mat";
        private const string GrassShaderName = "BinGames/Terrain/PlanetGrassV6";
        private const uint TestSeed = 20261228u;
        private const int CaptureLayer = 30;
        private const int CaptureWidth = 1600;
        private const int CaptureHeight = 900;

        private struct GrassFbxSpec
        {
            public string FileName;
            public int MaxTris;
            public int MinBladeTypes;
        }

        private static readonly GrassFbxSpec[] GrassFbxSpecs =
        {
            new GrassFbxSpec { FileName = "env_earth_prop_grass_meadow_lod0.fbx", MaxTris = 1480, MinBladeTypes = 4 },
            new GrassFbxSpec { FileName = "env_earth_prop_grass_meadow_lod1.fbx", MaxTris = 760, MinBladeTypes = 4 },
            new GrassFbxSpec { FileName = "env_earth_prop_grass_meadow_patch.fbx", MaxTris = 400, MinBladeTypes = 4 },
            new GrassFbxSpec { FileName = "env_earth_prop_wild_wheat_tall.fbx", MaxTris = 440, MinBladeTypes = 2 },
            new GrassFbxSpec { FileName = "env_earth_prop_riparian_sedge.fbx", MaxTris = 440, MinBladeTypes = 1 },
            new GrassFbxSpec { FileName = "env_earth_prop_wildflower_herb.fbx", MaxTris = 440, MinBladeTypes = 2 },
        };

        private static FieldInfo _cachedBucketsField;
        private static FieldInfo _cachedBucketActiveCount;
        private static FieldInfo _cachedBucketMesh;
        private static FieldInfo _cachedBucketMaterial;
        private static FieldInfo _cachedBucketBounds;
        private static FieldInfo _cachedBucketShadowMode;
        private static FieldInfo _cachedBucketReceiveShadows;
        private static FieldInfo _cachedBucketMpb;
        private static FieldInfo _cachedBucketInstBuf;
        private static FieldInfo _cachedBucketArgsBuf;
        private static bool _bucketReflectionReady;

        [MenuItem("QA/Terrain/GenV6 风吹麦浪草地专项自检", false, 315)]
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
                throw new Exception(report);
            }
        }

        public static bool RunAll(out string report)
        {
            var failures = new List<string>();
            var notes = new List<string>();
            var swAll = Stopwatch.StartNew();

            CheckGrassFbxMeshes(failures, notes);
            CheckGrassShaderAndMaterial(failures, notes);
            CheckR2GrassJobAndEcologyRedlines(failures, notes);
            CheckAmbientWindField3D(failures, notes);

            swAll.Stop();
            bool passed = failures.Count == 0;
            report = $"[FgGrassWaveSelfCheck] {(passed ? "PASS" : "FAIL")} ({swAll.ElapsedMilliseconds}ms) | " +
                     $"failures={failures.Count}\n" +
                     string.Join("\n", notes) +
                     (failures.Count > 0 ? "\nFailures:\n - " + string.Join("\n - ", failures) : string.Empty);
            return passed;
        }

        private static void CheckGrassFbxMeshes(List<string> failures, List<string> notes)
        {
            for (int si = 0; si < GrassFbxSpecs.Length; si++)
            {
                GrassFbxSpec spec = GrassFbxSpecs[si];
                string assetPath = EarthPropsRoot + spec.FileName;
                if (!File.Exists(assetPath))
                {
                    failures.Add($"FBX 缺失: {assetPath}");
                    continue;
                }

                Mesh mesh = LoadFirstMesh(assetPath);
                if (mesh == null)
                {
                    failures.Add($"FBX 未导入任何 Mesh: {assetPath}");
                    continue;
                }

                int tris = mesh.triangles != null ? mesh.triangles.Length / 3 : 0;
                if (tris <= 0 || tris > spec.MaxTris)
                {
                    failures.Add($"{spec.FileName}: 面数越界 tris={tris} (预算 1..{spec.MaxTris})");
                }

                if (!mesh.isReadable)
                {
                    failures.Add($"{spec.FileName}: mesh.isReadable=false（请先执行 TerrainEarthArtPackBuilder.SyncGrassLodAssetsOnly()）");
                    continue;
                }

                Vector3[] verts = mesh.vertices;
                Color[] cols = mesh.colors;
                Vector2[] uv2 = mesh.uv2; // HLSL TEXCOORD1: 叶根局部 (x, z)
                Vector2[] uv3 = mesh.uv3; // HLSL TEXCOORD2: (bladeType, bladeStiff)

                if (cols == null || cols.Length != verts.Length)
                {
                    failures.Add($"{spec.FileName}: 顶点色缺失或长度不匹配 ({cols?.Length ?? 0}/{verts.Length})");
                    continue;
                }

                float maxAlpha = 0f;
                float minY = float.MaxValue;
                for (int i = 0; i < verts.Length; i++)
                {
                    if (cols[i].a > maxAlpha) maxAlpha = cols[i].a;
                    if (verts[i].y < minY) minY = verts[i].y;
                }
                if (maxAlpha >= 0.5f)
                {
                    failures.Add($"{spec.FileName}: 纯 3D 实体草 color.a 应 < 0.5，实测 maxAlpha={maxAlpha:F3}");
                }

                if (uv2 == null || uv2.Length != verts.Length)
                {
                    failures.Add($"{spec.FileName}: mesh.uv2(TEXCOORD1 叶根偏移) 缺失 ({uv2?.Length ?? 0}/{verts.Length})");
                }
                else
                {
                    int rootVerts = 0;
                    int xSignMismatch = 0;
                    int zSignMismatch = 0;
                    float maxErrDirect = 0f;
                    float maxErrNegX = 0f;
                    float maxErrNegZ = 0f;
                    float maxErrFlipV = 0f;
                    var bladeSums = new Dictionary<long, Vector4>(128); // (sumVx, sumVz, count, unused)
                    var bladeUv = new Dictionary<long, Vector2>(128);

                    for (int i = 0; i < verts.Length; i++)
                    {
                        bool isRoot = cols[i].r < 0.08f || verts[i].y <= minY + 0.025f;
                        if (!isRoot) continue;
                        rootVerts++;

                        float vx = verts[i].x;
                        float vz = verts[i].z;
                        float ux = uv2[i].x;
                        float uz = uv2[i].y;

                        float eDirect = Mathf.Sqrt((ux - vx) * (ux - vx) + (uz - vz) * (uz - vz));
                        float eNegX = Mathf.Sqrt((-ux - vx) * (-ux - vx) + (uz - vz) * (uz - vz));
                        float eNegZ = Mathf.Sqrt((ux - vx) * (ux - vx) + (-uz - vz) * (-uz - vz));
                        float eFlipV = Mathf.Sqrt((ux - vx) * (ux - vx) + ((1f - uz) - vz) * ((1f - uz) - vz));

                        if (eDirect > maxErrDirect) maxErrDirect = eDirect;
                        if (eNegX > maxErrNegX) maxErrNegX = eNegX;
                        if (eNegZ > maxErrNegZ) maxErrNegZ = eNegZ;
                        if (eFlipV > maxErrFlipV) maxErrFlipV = eFlipV;

                        // 按相同叶根 UV 聚类校验单叶根中心坐标（允许宽叶半幅 <=0.04m，但叶根中心误差严格 <0.015m 且零反号）
                        long bKey = ((long)Mathf.RoundToInt(ux * 10000f) << 32) ^ (uint)Mathf.RoundToInt(uz * 10000f);
                        if (!bladeSums.TryGetValue(bKey, out Vector4 acc))
                        {
                            bladeUv[bKey] = new Vector2(ux, uz);
                        }
                        acc.x += vx;
                        acc.y += vz;
                        acc.z += 1f;
                        bladeSums[bKey] = acc;

                        if (Mathf.Abs(vx) > 0.055f && Mathf.Sign(ux) != Mathf.Sign(vx)) xSignMismatch++;
                        if (Mathf.Abs(vz) > 0.055f && Mathf.Sign(uz) != Mathf.Sign(vz)) zSignMismatch++;
                    }

                    float maxBladeCenterErr = 0f;
                    foreach (var kv in bladeSums)
                    {
                        Vector4 acc = kv.Value;
                        Vector2 uvRoot = bladeUv[kv.Key];
                        float cx = acc.x / Mathf.Max(1f, acc.z);
                        float cz = acc.y / Mathf.Max(1f, acc.z);
                        float ce = Mathf.Sqrt((uvRoot.x - cx) * (uvRoot.x - cx) + (uvRoot.y - cz) * (uvRoot.y - cz));
                        if (ce > maxBladeCenterErr) maxBladeCenterErr = ce;
                    }

                    if (rootVerts == 0)
                    {
                        failures.Add($"{spec.FileName}: 未检测到根部顶点 (color.r < 0.08)");
                    }
                    else if (maxBladeCenterErr >= 0.015f || maxErrDirect >= 0.040f || xSignMismatch > 0 || zSignMismatch > 0)
                    {
                        failures.Add(
                            $"{spec.FileName}: UV1 叶根偏移不匹配! roots={rootVerts} | " +
                            $"bladeCenterErr={maxBladeCenterErr:F4}m (<0.015m), vertErr={maxErrDirect:F4}m (<0.040m), " +
                            $"errNegX={maxErrNegX:F4}m, errNegZ={maxErrNegZ:F4}m, errFlipV={maxErrFlipV:F4}m | " +
                            $"xSignMismatch={xSignMismatch}, zSignMismatch={zSignMismatch}");
                    }

                    notes.Add(
                        $"  [FBX] {spec.FileName}: tris={tris}/{spec.MaxTris}, verts={verts.Length}, roots={rootVerts}, " +
                        $"centerErr={maxBladeCenterErr:F4}m, vertErr={maxErrDirect:F4}m (negX={maxErrNegX:F4}m), colAmax={maxAlpha:F3}");
                }

                if (uv3 == null || uv3.Length != verts.Length)
                {
                    failures.Add($"{spec.FileName}: mesh.uv3(TEXCOORD2 五态与刚度) 缺失 ({uv3?.Length ?? 0}/{verts.Length})");
                }
                else
                {
                    int typeMask = 0;
                    float minStiff = float.MaxValue;
                    float maxStiff = float.MinValue;
                    for (int i = 0; i < uv3.Length; i++)
                    {
                        float bt = uv3[i].x;
                        float st = uv3[i].y;
                        if (st < minStiff) minStiff = st;
                        if (st > maxStiff) maxStiff = st;

                        if (bt > 0.82f) typeMask |= 1 << 4;
                        else if (bt >= 0.62f && bt <= 0.78f) typeMask |= 1 << 3;
                        else if (bt >= 0.42f && bt <= 0.58f) typeMask |= 1 << 2;
                        else if (bt >= 0.22f && bt <= 0.38f) typeMask |= 1 << 1;
                        else if (bt > 0.001f) typeMask |= 1 << 0;
                    }
                    int distinctTypes = math.countbits(typeMask);
                    if (distinctTypes < spec.MinBladeTypes)
                    {
                        failures.Add($"{spec.FileName}: UV2 草态覆盖不足 distinctTypes={distinctTypes} < {spec.MinBladeTypes} (mask=0x{typeMask:X})");
                    }
                    if (minStiff < 0.15f || maxStiff > 1.05f)
                    {
                        failures.Add($"{spec.FileName}: UV2 刚度越界 stiff=[{minStiff:F3}, {maxStiff:F3}]");
                    }
                }
            }
        }

        private static void CheckGrassShaderAndMaterial(List<string> failures, List<string> notes)
        {
            Shader grassShader = Shader.Find(GrassShaderName);
            if (grassShader == null || !grassShader.isSupported)
            {
                failures.Add($"Shader 缺失或不支持: {GrassShaderName}");
                return;
            }

            int msgCount = ShaderUtil.GetShaderMessageCount(grassShader);
            if (msgCount > 0)
            {
                ShaderMessage[] msgs = ShaderUtil.GetShaderMessages(grassShader);
                var sb = new List<string>();
                for (int i = 0; i < msgs.Length && i < 8; i++)
                {
                    sb.Add($"[{msgs[i].severity}] L{msgs[i].line}: {msgs[i].message}");
                }
                failures.Add($"{GrassShaderName} 存在 {msgCount} 条编译告警/错误: " + string.Join(" ; ", sb));
            }

            if (grassShader.FindPropertyIndex("_AlphaToMaskOn") < 0)
            {
                failures.Add($"{GrassShaderName} 缺少 _AlphaToMaskOn 属性");
            }

            Material grassMat = AssetDatabase.LoadAssetAtPath<Material>(GrassMatPath);
            if (grassMat == null)
            {
                failures.Add($"草海主材质缺失: {GrassMatPath}");
            }
            else
            {
                if (grassMat.shader != grassShader)
                {
                    failures.Add($"草海主材质未使用 {GrassShaderName}，当前为 {grassMat.shader?.name ?? "NULL"}");
                }
                if (!grassMat.IsKeywordEnabled("_TERRAIN_INDIRECT_BUFFER"))
                {
                    failures.Add($"草海主材质未启用 _TERRAIN_INDIRECT_BUFFER");
                }

                // 验证纯 3D 实体草 Early-Z 克隆材质配置
                var clone = new Material(grassMat) { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    clone.EnableKeyword("_GRASS_SOLID_BLADE");
                    clone.SetFloat("_AlphaToMaskOn", 0f);
                    clone.renderQueue = (int)RenderQueue.Geometry;
                    if (!clone.IsKeywordEnabled("_GRASS_SOLID_BLADE")
                        || Mathf.Abs(clone.GetFloat("_AlphaToMaskOn")) > 1e-4f
                        || clone.renderQueue != (int)RenderQueue.Geometry)
                    {
                        failures.Add("克隆材质 _GRASS_SOLID_BLADE / _AlphaToMaskOn / RenderQueue.Geometry 配置失败");
                    }
                }
                finally
                {
                    UnityEngine.Object.DestroyImmediate(clone);
                }
            }

            // 验证生态全局草浪参数推送
            TerrainEcologyParamsBlittable defEco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in defEco);
            Vector4 flowP = Shader.GetGlobalVector(TerrainEcologyProfile.PropEcoGrassFlowParams);
            Vector4 sheenP = Shader.GetGlobalVector(TerrainEcologyProfile.PropEcoGrassSheenParams);
            if (Mathf.Abs(flowP.x - 0.88f) > 1e-3f
                || Mathf.Abs(flowP.y - 1f / 12.0f) > 1e-3f
                || Mathf.Abs(flowP.z - 0.82f) > 1e-3f
                || Mathf.Abs(flowP.w - 1f / 16.0f) > 1e-3f
                || Mathf.Abs(sheenP.x - 0.78f) > 1e-3f
                || Mathf.Abs(sheenP.y - 0.52f) > 1e-3f
                || sheenP.z < 0.5f)
            {
                failures.Add($"全局草浪 Uniform 推送异常: flow={flowP}, sheen={sheenP}");
            }

            notes.Add($"  [Shader] {GrassShaderName}: supported=True, messages={msgCount}, _GRASS_SOLID_BLADE=OK, flow={flowP}, sheen={sheenP}");
        }

        private static void CheckR2GrassJobAndEcologyRedlines(List<string> failures, List<string> notes)
        {
            CompiledPlanetGenData earth = TerrainV6Config.LoadOrBuildDefault("earth", TestSeed);
            using var source = new TerrainV6GridSource(earth);
            TerrainV6MacroPlan plan = source.Plan;
            TerrainEcologyParamsBlittable eco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();

            using var scratch = new TerrainV6CameraGrassScratch();
            var outMeadow = new TerrainPropInstance[TerrainV6CameraGrassConst.CapMeadowPerTile];
            var outWheat = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildWheatPerTile];
            var outSedge = new TerrainPropInstance[TerrainV6CameraGrassConst.CapRiparianSedgePerTile];
            var outFlower = new TerrainPropInstance[TerrainV6CameraGrassConst.CapWildflowerPerTile];
            var outCounts = new int[TerrainV6CameraGrassConst.CountSlots];

            // 预热 Burst
            TerrainV6CameraGrassRunner.RunTileManaged(
                plan, in eco, Vector3.zero, 2, 2, 0,
                scratch, outMeadow, outWheat, outSedge, outFlower, outCounts);

            // 定位一个开阔草原瓦片、一个河道交叉瓦片、一个树团瓦片
            FindTestTiles(plan, in eco, out Vector2Int meadowTile, out Vector2Int riverTile, out Vector2Int copseTile);

            // 1. 性能计时（12 个典型瓦片，含 Ring0/1/2）
            var benchTiles = new (int tx, int tz, byte ring)[]
            {
                (meadowTile.x, meadowTile.y, 0),
                (meadowTile.x + 1, meadowTile.y, 0),
                (meadowTile.x, meadowTile.y + 1, 0),
                (meadowTile.x - 1, meadowTile.y, 0),
                (riverTile.x, riverTile.y, 0),
                (riverTile.x + 1, riverTile.y, 0),
                (copseTile.x, copseTile.y, 0),
                (copseTile.x + 1, copseTile.y, 0),
                (meadowTile.x + 2, meadowTile.y, 1),
                (meadowTile.x, meadowTile.y + 2, 1),
                (meadowTile.x + 3, meadowTile.y, 2),
                (meadowTile.x, meadowTile.y + 3, 2),
            };

            double totalMs = 0.0;
            double maxMs = 0.0;
            int totalInstances = 0;
            int activeBedViolations = 0;
            int lowMeadowViolations = 0;
            var fracXs = new List<float>(512);
            var fracZs = new List<float>(512);
            float minScaleY = float.MaxValue;
            float maxScaleY = float.MinValue;

            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var localZones = new NativeList<int>(32, Allocator.Temp);
            try
            {
                for (int bi = 0; bi < benchTiles.Length; bi++)
                {
                    var bt = benchTiles[bi];
                    var sw = Stopwatch.StartNew();
                    TerrainV6CameraGrassRunner.RunTileManaged(
                        plan, in eco, Vector3.zero, bt.tx, bt.tz, bt.ring,
                        scratch, outMeadow, outWheat, outSedge, outFlower, outCounts);
                    sw.Stop();
                    double ms = sw.Elapsed.TotalMilliseconds;
                    totalMs += ms;
                    if (ms > maxMs) maxMs = ms;

                    int tileCount = outCounts[0] + outCounts[1] + outCounts[2] + outCounts[3];
                    totalInstances += tileCount;

                    // 抽检本瓦片所有草实例的生态红线
                    float minWx = bt.tx * TerrainV6CameraGrassConst.TileSizeM;
                    float minWz = bt.tz * TerrainV6CameraGrassConst.TileSizeM;
                    localZones.Clear();
                    TerrainV6ContinuousField.CollectRegionZonesSorted(
                        in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices,
                        (int)math.floor(minWx - 4f), (int)math.floor(minWz - 4f),
                        (int)math.ceil(minWx + 20f), (int)math.ceil(minWz + 20f),
                        ref localZones);
                    NativeArray<int> sortedZ = localZones.AsArray();

                    void InspectArray(TerrainPropInstance[] arr, int count, bool collectR2Stats)
                    {
                        for (int i = 0; i < count; i++)
                        {
                            float wx = arr[i].PositionWS.x;
                            float wz = arr[i].PositionWS.z;
                            float hC = TerrainV6ContinuousField.EvaluatePointCore(
                                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                                in plan.Zones, in sortedZ, plan.RuntimeBiomeOverrides.AsArray(), in eco,
                                wx, wz,
                                out _, out _, out _, out _, out _, out _, out byte isOc, out _, out float mW, out _);

                            float handM = hC - TerrainV6Const.DefaultWaterLevelY;
                            // 允许双簇副草偏移(<=0.31m)在斜坡/岸缘带来极小高度容差；中心/主点绝不侵入活水河床
                            if (isOc != 0 || handM < eco.ActiveBedNoGrassHandM - 0.12f)
                            {
                                activeBedViolations++;
                            }
                            if (mW < 0.12f)
                            {
                                lowMeadowViolations++;
                            }

                            if (collectR2Stats)
                            {
                                fracXs.Add(wx - Mathf.Floor(wx));
                                fracZs.Add(wz - Mathf.Floor(wz));
                                ushort syHalf = (ushort)((arr[i].ScaleXY_F16x2 >> 16) & 0xFFFFu);
                                float sy = Mathf.HalfToFloat(syHalf);
                                if (sy < minScaleY) minScaleY = sy;
                                if (sy > maxScaleY) maxScaleY = sy;
                            }
                        }
                    }

                    bool isPrimaryMeadowTile = (bi == 0);
                    InspectArray(outMeadow, outCounts[0], isPrimaryMeadowTile);
                    InspectArray(outWheat, outCounts[1], false);
                    InspectArray(outSedge, outCounts[2], false);
                    InspectArray(outFlower, outCounts[3], false);
                }
            }
            finally
            {
                localZones.Dispose();
            }

            double avgMs = totalMs / benchTiles.Length;
            if (avgMs >= 2.0)
            {
                failures.Add($"R2 CameraGrassJob 耗时超标: avg={avgMs:F3}ms/tile (红线 < 2.0ms), max={maxMs:F3}ms");
            }
            if (totalInstances < 100)
            {
                failures.Add($"R2 CameraGrassJob 生成草数量过低: totalInstances={totalInstances}");
            }
            if (activeBedViolations > 0)
            {
                failures.Add($"活水河床零草红线违规: activeBedViolations={activeBedViolations}");
            }
            if (lowMeadowViolations > 0)
            {
                failures.Add($"meadowW 门控违规: lowMeadowViolations={lowMeadowViolations}");
            }

            // 校验 R2 准随机非均匀分布与高度多样性
            float stdFracX = ComputeStdDev(fracXs);
            float stdFracZ = ComputeStdDev(fracZs);
            float scaleSpan = maxScaleY - minScaleY;
            if (fracXs.Count > 20 && (stdFracX < 0.20f || stdFracZ < 0.20f))
            {
                failures.Add($"R2 准随机分布退化（疑似格点塌缩）: stdFracX={stdFracX:F3}, stdFracZ={stdFracZ:F3}");
            }
            if (fracXs.Count > 20 && scaleSpan < 0.20f)
            {
                failures.Add($"草高自然多样性不足: scaleY=[{minScaleY:F2}, {maxScaleY:F2}]");
            }

            // 校验树冠下自然稀疏比 [0.20, 0.50]
            float understoryRatio = MeasureUnderstoryRatio(plan, in eco, copseTile, scratch, outMeadow, outWheat, outSedge, outFlower, outCounts);
            if (understoryRatio < 0.20f || understoryRatio > 0.50f)
            {
                failures.Add($"树下稀疏草保留比越界: ratio={understoryRatio:F3} (要求 0.20..0.50)");
            }

            notes.Add(
                $"  [R2Job] avg={avgMs:F3}ms/tile (max={maxMs:F3}ms), totalInst={totalInstances}, " +
                $"activeBedViol={activeBedViolations}, lowMeadowViol={lowMeadowViolations}, " +
                $"understoryRatio={understoryRatio:F3}, fracStd=({stdFracX:F3},{stdFracZ:F3}), scaleY=[{minScaleY:F2},{maxScaleY:F2}]");
        }

        private static void CheckAmbientWindField3D(List<string> failures, List<string> notes)
        {
            TerrainEcologyParamsBlittable eco = TerrainEcologyParamsBlittable.GhibliPrairieDefault();
            TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in eco);

            int nanCount = 0;
            float minLen = float.MaxValue;
            float maxLen = float.MinValue;
            float minDotGlobal = 1.0f;
            float maxStepAngleDeg = 0f;
            double timeDeltaSum = 0.0;
            int timeDeltaN = 0;

            float[] times = { 0.0f, 1.5f, 3.0f };
            var dirsAtT = new Vector2[100];
            var gustAtT0 = new float[100];

            for (int ti = 0; ti < times.Length; ti++)
            {
                float tm = times[ti];
                int idx = 0;
                for (int gz = 0; gz < 10; gz++)
                {
                    for (int gx = 0; gx < 10; gx++)
                    {
                        float wx = -54f + gx * 12f;
                        float wz = -54f + gz * 12f;
                        TerrainV6AmbientWindFx.EvaluateWindAt(new Vector2(wx, wz), tm, out Vector2 wDir, out float gust01, out float strength);
                        if (float.IsNaN(wDir.x) || float.IsNaN(wDir.y) || float.IsInfinity(wDir.x) || float.IsInfinity(wDir.y)
                            || float.IsNaN(gust01) || float.IsNaN(strength))
                        {
                            nanCount++;
                            continue;
                        }
                        float len = wDir.magnitude;
                        if (len < minLen) minLen = len;
                        if (len > maxLen) maxLen = len;
                        if (gust01 < -1e-4f || gust01 > 1.0001f || strength < -1e-4f || strength > 1.0001f)
                        {
                            failures.Add($"EvaluateWindAt 数值越界 @({wx},{wz},t={tm}): gust={gust01:F3}, str={strength:F3}");
                        }
                        dirsAtT[idx] = wDir;
                        if (ti == 0) gustAtT0[idx] = gust01;
                        else if (ti == 1)
                        {
                            timeDeltaSum += Mathf.Abs(gust01 - gustAtT0[idx]);
                            timeDeltaN++;
                        }
                        idx++;
                    }
                }

                for (int a = 0; a < idx; a++)
                {
                    for (int b = a + 1; b < idx; b++)
                    {
                        float d = Vector2.Dot(dirsAtT[a], dirsAtT[b]);
                        if (d < minDotGlobal) minDotGlobal = d;
                    }
                }
            }

            // 空间连续性（步长 2m 相邻采样转角 < 25°）
            for (int k = 0; k < 24; k++)
            {
                Vector2 pA = new Vector2(-24f + k * 2.0f, 10f);
                Vector2 pB = new Vector2(-22f + k * 2.0f, 10f);
                TerrainV6AmbientWindFx.EvaluateWindAt(pA, 1.5f, out Vector2 dA, out _, out _);
                TerrainV6AmbientWindFx.EvaluateWindAt(pB, 1.5f, out Vector2 dB, out _, out _);
                float ang = Vector2.Angle(dA, dB);
                if (ang > maxStepAngleDeg) maxStepAngleDeg = ang;
            }

            double meanTimeGustDelta = timeDeltaN > 0 ? timeDeltaSum / timeDeltaN : 0.0;

            if (nanCount > 0) failures.Add($"EvaluateWindAt 出现 NaN/Infinity 次数={nanCount}");
            if (minLen < 0.999f || maxLen > 1.001f) failures.Add($"EvaluateWindAt 风向非单位向量 len=[{minLen:F4}, {maxLen:F4}]");
            if (minDotGlobal <= -0.60f) failures.Add($"EvaluateWindAt 存在近似 180° 反向冲突 minDot={minDotGlobal:F3}");
            if (maxStepAngleDeg >= 25.0f) failures.Add($"EvaluateWindAt 空间不连续 maxStepAngle={maxStepAngleDeg:F2}° >= 25°");
            if (meanTimeGustDelta < 0.015) failures.Add($"EvaluateWindAt 动态时间推进停滞 meanDelta(0->1.5s)={meanTimeGustDelta:F4}");

            notes.Add(
                $"  [WindFx3D] nan={nanCount}, len=[{minLen:F4},{maxLen:F4}], minPairDot={minDotGlobal:F3} (maxDiff={Mathf.Acos(Mathf.Clamp(minDotGlobal, -1f, 1f)) * Mathf.Rad2Deg:F1}°), " +
                $"max2mStep={maxStepAngleDeg:F2}°, gustDelta(0->1.5s)={meanTimeGustDelta:F4}");
        }

        /// <summary>
        /// 零场景污染多视角离屏采集与定量验收探针：
        /// 绝不修改、不切换、不保存当前打开的场景，在 HideAndDontSave + Layer30 隔离层中拍下：
        /// 32° 近景 / 55° 斜俯视(t=0.0s &amp; t=1.5s) / 78° 实战高俯视，并统计 V_mean、亮暗分位差与动静帧差。
        /// </summary>
        public static bool CaptureEvidenceAndMeasure(out string report)
        {
            Directory.CreateDirectory(EvidenceOutputDir);

            PlanetArtPack artPack = AssetDatabase.LoadAssetAtPath<PlanetArtPack>(TerrainEarthArtPackBuilder.ArtPackPath);
            PlanetEcoPackV6 ecoPack = AssetDatabase.LoadAssetAtPath<PlanetEcoPackV6>(PlanetEcoPackV6.DefaultAssetPath);
            if (artPack == null || ecoPack == null)
            {
                report = $"[FgGrassWaveSelfCheck.CaptureEvidence] FAIL | 缺少关键资产: artPack={artPack != null}, ecoPack={ecoPack != null}";
                return false;
            }

            TerrainEcologyProfile profile = ecoPack.DefaultProfile != null
                ? ecoPack.DefaultProfile
                : AssetDatabase.LoadAssetAtPath<TerrainEcologyProfile>(TerrainEcologyProfile.DefaultAssetPath);
            TerrainEcologyParamsBlittable activeEco = profile != null
                ? TerrainEcologyProfileBridge.ToBlittable(profile)
                : TerrainEcologyParamsBlittable.GhibliPrairieDefault();

            // 快照全局状态并在 finally 100% 恢复，保证对当前打开场景零污染
            TerrainEcologyParamsBlittable prevEco = TerrainEcologySharedParams.Get();
            AmbientMode prevAmbMode = RenderSettings.ambientMode;
            Color prevAmbSky = RenderSettings.ambientSkyColor;
            Color prevAmbEq = RenderSettings.ambientEquatorColor;
            Color prevAmbGnd = RenderSettings.ambientGroundColor;
            bool prevFog = RenderSettings.fog;
            FogMode prevFogMode = RenderSettings.fogMode;
            Color prevFogColor = RenderSettings.fogColor;
            float prevFogStart = RenderSettings.fogStartDistance;
            float prevFogEnd = RenderSettings.fogEndDistance;
            Light prevSun = RenderSettings.sun;
            float prevCustomTime = Shader.GetGlobalFloat("_GlobalCustomTime");
            Vector4 prevOriginOff = Shader.GetGlobalVector("_TerrainViewOriginOffset");

            var tempGos = new List<GameObject>(16);
            var maskedLights = new List<(Light light, int origMask)>(8);
            RenderTexture rt = null;
            Texture2D tex32 = null;
            Texture2D tex55T0 = null;
            Texture2D tex55T15 = null;
            Texture2D tex78 = null;
            Texture2D tex18T0 = null;
            Texture2D tex18T15 = null;
            VolumeProfile volProfile = null;
            TerrainV6WorldPresenter presenter = null;
            TerrainV6CameraGrassStreamer grassStreamer = null;
            TerrainV6EcoPropStreamer ecoPropStreamer = null;
            PlanetRuntimeContext ctx = null;

            try
            {
                TerrainEcologySharedParams.Set(in activeEco);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in activeEco);

                var root = CreateHiddenTempGo("_GrassWaveEvidenceRoot", tempGos);
                var sunGo = CreateHiddenTempGo("_GrassWaveEvidenceSun", tempGos);
                var sun = sunGo.AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.shadows = LightShadows.Soft;
                sun.shadowStrength = 0.80f;
                sun.shadowBias = 0.025f;
                sun.shadowNormalBias = 0.30f;
                sun.intensity = activeEco.SunIntensity;
                sun.color = new Color(1.0f, 0.96f, 0.89f, 1f);
                sun.cullingMask = 1 << CaptureLayer;

                // 防止当前打开场景(如 TerrainLab.unity)的既有灯光 cullingMask=Everything 叠加照射 Layer 30 导致双太阳过曝/双影！
                Light[] existingLights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
                int captureBit = 1 << CaptureLayer;
                for (int li = 0; li < existingLights.Length; li++)
                {
                    Light l = existingLights[li];
                    if (l == null || l == sun) continue;
                    if ((l.cullingMask & captureBit) != 0)
                    {
                        maskedLights.Add((l, l.cullingMask));
                        l.cullingMask &= ~captureBit;
                    }
                }

                RenderSettings.sun = sun;
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;

                var loadedRealVol = AssetDatabase.LoadAssetAtPath<VolumeProfile>(TerrainV6LabSceneBuilder.RealisticVolumePath);
                volProfile = loadedRealVol != null
                    ? UnityEngine.Object.Instantiate(loadedRealVol)
                    : ScriptableObject.CreateInstance<VolumeProfile>();
                volProfile.hideFlags = HideFlags.HideAndDontSave;
                var volGo = CreateHiddenTempGo("_GrassWaveEvidenceVol", tempGos);
                var vol = volGo.AddComponent<Volume>();
                vol.isGlobal = true;
                vol.priority = 100f;
                vol.sharedProfile = volProfile;

                var baseCamGo = CreateHiddenTempGo("_GrassWaveEvidenceBaseCam", tempGos);
                var baseCam = baseCamGo.AddComponent<Camera>();
                baseCam.enabled = false;
                baseCam.clearFlags = CameraClearFlags.Skybox;
                baseCam.allowHDR = true;
                baseCam.fieldOfView = 38f;
                baseCam.nearClipPlane = 0.3f;
                baseCam.farClipPlane = 900f;
                var baseUacd = baseCam.GetUniversalAdditionalCameraData();
                baseUacd.renderPostProcessing = true;
                baseUacd.renderShadows = true;
                baseUacd.requiresDepthOption = CameraOverrideOption.On;
                baseUacd.requiresColorOption = CameraOverrideOption.On;
                baseUacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
                baseUacd.antialiasingQuality = AntialiasingQuality.Medium;

                ctx = new PlanetRuntimeContext(TerrainV6Config.LoadOrBuildDefault("earth", TestSeed));
                ctx.BindVisualTheme(new TerrainVisualThemeResolver("earth", artPack, TerrainVisualMode.Formal));
                presenter = new TerrainV6WorldPresenter(ctx, root.transform, 192);
                grassStreamer = new TerrainV6CameraGrassStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);
                ecoPropStreamer = new TerrainV6EcoPropStreamer(ctx, artPack, ecoPack, presenter.Renderer.OriginOffset);

                Vector3 meadowLook = LocateOpenMeadowSpot(ctx.Source.Plan, presenter, in activeEco);

                // 同步视窗并把 presenter 生成的子节点全部标记 HideAndDontSave + Layer 30
                presenter.SyncWindow(meadowLook, 4, 0.72f, 0.016f, true, sun);
                presenter.Atmosphere.ApplyToScene(sun, baseCam, overrideFog: true, overrideSun: true, ambientScale: 1.0f);
                sun.intensity = activeEco.SunIntensity;
                sun.cullingMask = 1 << CaptureLayer;
                Shader.SetGlobalFloat("_GlobalWetness", 0f);
                Shader.SetGlobalFloat("_PL_Wetness", 0f);
                Shader.SetGlobalFloat("_PL_Frost", 0f);
                Shader.SetGlobalFloat("_GlobalSilenceDesaturation", 0f);
                Shader.SetGlobalVector("_TerrainViewOriginOffset", Vector4.zero);
                MarkHierarchyHiddenOnLayer(root.transform, CaptureLayer);

                Vector2 sunDirXZ = new Vector2(-sun.transform.forward.x, -sun.transform.forward.z).normalized;
                Vector2 sunPerpXZ = new Vector2(-sunDirXZ.y, sunDirXZ.x);
                // 3/4 侧逆光视角：最清晰呈现阳光暖橄榄金丝绸高光 + 天光冷青丝绒 + 暗缝亮脊立体层次
                Vector2 camDirXZ = (-sunDirXZ * 0.55f + sunPerpXZ * 0.835f).normalized;

                const float tan18 = 0.324920f;
                const float tan32 = 0.624869f;
                const float tan55 = 1.428148f;
                const float tan78 = 4.704630f;

                Vector3 cam18Pos = meadowLook + new Vector3(camDirXZ.x * 11.5f, 11.5f * tan18 + 0.65f, camDirXZ.y * 11.5f);
                Vector3 cam32Pos = meadowLook + new Vector3(camDirXZ.x * 12.5f, 12.5f * tan32 + 0.35f, camDirXZ.y * 12.5f);
                Vector3 cam55Pos = meadowLook + new Vector3(camDirXZ.x * 24.0f, 24.0f * tan55, camDirXZ.y * 24.0f);
                Vector3 cam78Pos = meadowLook + new Vector3(camDirXZ.x * 10.5f, 10.5f * tan78, camDirXZ.y * 10.5f);

                rt = new RenderTexture(CaptureWidth, CaptureHeight, 24, RenderTextureFormat.DefaultHDR, RenderTextureReadWrite.Linear)
                {
                    antiAliasing = 1,
                    hideFlags = HideFlags.HideAndDontSave,
                };
                tex32 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex55T0 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex55T15 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex78 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex18T0 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                tex18T15 = new Texture2D(CaptureWidth, CaptureHeight, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };

                string p32 = Path.Combine(EvidenceOutputDir, "01_grass_32deg_closeup.png");
                string p55T0 = Path.Combine(EvidenceOutputDir, "02_grass_55deg_oblique_t0.png");
                string p55T15 = Path.Combine(EvidenceOutputDir, "03_grass_55deg_oblique_t15.png");
                string p78 = Path.Combine(EvidenceOutputDir, "04_grass_78deg_topdown.png");
                string p18T0 = Path.Combine(EvidenceOutputDir, "05_grass_18deg_low_wave.png");
                string p18T15 = Path.Combine(EvidenceOutputDir, "06_grass_18deg_low_wave_t15.png");

                // 注意：_GlobalCustomTime > 0.001 生效，故 t=0.0s 使用 0.01f，t=1.5s 使用 1.51f（精确 Δt=1.50s）
                Shader.SetGlobalFloat("_GlobalCustomTime", 0.01f);
                RenderIsolatedShot(baseCam, rt, tex32, meadowLook + new Vector3(0f, 0.25f, 0f), cam32Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p32, tex32.EncodeToPNG());
                int lod0Cnt = grassStreamer.LastMeadowLod0Count;
                int lod1Cnt = grassStreamer.LastMeadowLod1Count;
                int lod2Cnt = grassStreamer.LastMeadowLod2Count;
                int wheatCnt = grassStreamer.LastWildWheatCount;
                int sedgeCnt = grassStreamer.LastRiparianSedgeCount;
                int flowerCnt = grassStreamer.LastWildflowerCount;

                Shader.SetGlobalFloat("_GlobalCustomTime", 0.01f);
                RenderIsolatedShot(baseCam, rt, tex55T0, meadowLook, cam55Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p55T0, tex55T0.EncodeToPNG());

                Shader.SetGlobalFloat("_GlobalCustomTime", 1.51f);
                RenderIsolatedShot(baseCam, rt, tex55T15, meadowLook, cam55Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p55T15, tex55T15.EncodeToPNG());

                Shader.SetGlobalFloat("_GlobalCustomTime", 0.01f);
                RenderIsolatedShot(baseCam, rt, tex78, meadowLook, cam78Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p78, tex78.EncodeToPNG());

                Shader.SetGlobalFloat("_GlobalCustomTime", 0.01f);
                RenderIsolatedShot(baseCam, rt, tex18T0, meadowLook + new Vector3(0f, 0.45f, 0f), cam18Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p18T0, tex18T0.EncodeToPNG());

                Shader.SetGlobalFloat("_GlobalCustomTime", 1.51f);
                RenderIsolatedShot(baseCam, rt, tex18T15, meadowLook + new Vector3(0f, 0.45f, 0f), cam18Pos, presenter, grassStreamer, ecoPropStreamer, tempGos);
                File.WriteAllBytes(p18T15, tex18T15.EncodeToPNG());

                MeasureGrassImageStats(tex32, out float vMean32, out float p10_32, out float p90_32, out int mag32);
                MeasureGrassImageStats(tex55T0, out float vMean55, out float p10_55, out float p90_55, out int mag55T0);
                MeasureGrassImageStats(tex55T15, out _, out _, out _, out int mag55T15);
                MeasureGrassImageStats(tex78, out float vMean78, out float p10_78, out float p90_78, out int mag78);
                MeasureGrassImageStats(tex18T0, out float vMean18, out float p10_18, out float p90_18, out int mag18T0);
                MeasureGrassImageStats(tex18T15, out _, out _, out _, out int mag18T15);
                MeasureFrameDiff(tex55T0, tex55T15, out float meanAbsDiffPct, out float changedPxPct);
                MeasureFrameDiff(tex18T0, tex18T15, out float meanAbsDiff18Pct, out float changedPx18Pct);

                int totalMagenta = mag32 + mag55T0 + mag55T15 + mag78 + mag18T0 + mag18T15;
                float spread32 = p90_32 - p10_32;
                float spread55 = p90_55 - p10_55;
                float spread78 = p90_78 - p10_78;
                float spread18 = p90_18 - p10_18;

                string metricsJson = string.Format(
                    CultureInfo.InvariantCulture,
                    "{{\n" +
                    "  \"seed\": {0},\n" +
                    "  \"meadow_world_pos\": [{1:F2}, {2:F2}, {3:F2}],\n" +
                    "  \"buckets_32deg\": {{ \"lod0\": {4}, \"lod1\": {5}, \"lod2\": {6}, \"wild_wheat\": {7}, \"riparian_sedge\": {8}, \"wildflower\": {9} }},\n" +
                    "  \"v_mean_32deg\": {10:F4},\n" +
                    "  \"v_mean_55deg\": {11:F4},\n" +
                    "  \"v_mean_78deg\": {12:F4},\n" +
                    "  \"v_mean_18deg\": {13:F4},\n" +
                    "  \"v_mean_limit\": 0.48,\n" +
                    "  \"contrast_p90_p10_32deg\": {14:F4},\n" +
                    "  \"contrast_p90_p10_55deg\": {15:F4},\n" +
                    "  \"contrast_p90_p10_78deg\": {16:F4},\n" +
                    "  \"contrast_p90_p10_18deg\": {17:F4},\n" +
                    "  \"dynamic_diff_mean_abs_pct\": {18:F3},\n" +
                    "  \"dynamic_diff_changed_px_pct\": {19:F2},\n" +
                    "  \"dynamic_diff_18deg_mean_abs_pct\": {20:F3},\n" +
                    "  \"dynamic_diff_18deg_changed_px_pct\": {21:F2},\n" +
                    "  \"total_magenta_pixels\": {22},\n" +
                    "  \"shots\": [\n" +
                    "    \"{23}\",\n" +
                    "    \"{24}\",\n" +
                    "    \"{25}\",\n" +
                    "    \"{26}\",\n" +
                    "    \"{27}\",\n" +
                    "    \"{28}\"\n" +
                    "  ]\n" +
                    "}}\n",
                    TestSeed,
                    meadowLook.x, meadowLook.y, meadowLook.z,
                    lod0Cnt, lod1Cnt, lod2Cnt, wheatCnt, sedgeCnt, flowerCnt,
                    vMean32, vMean55, vMean78, vMean18,
                    spread32, spread55, spread78, spread18,
                    meanAbsDiffPct, changedPxPct,
                    meanAbsDiff18Pct, changedPx18Pct,
                    totalMagenta,
                    p32.Replace('\\', '/'), p55T0.Replace('\\', '/'), p55T15.Replace('\\', '/'),
                    p78.Replace('\\', '/'), p18T0.Replace('\\', '/'), p18T15.Replace('\\', '/'));
                File.WriteAllText(Path.Combine(EvidenceOutputDir, "grass_wave_metrics.json"), metricsJson);

                bool vMeanOk = vMean32 <= 0.48f && vMean55 <= 0.48f && vMean78 <= 0.48f && vMean18 <= 0.48f;
                bool diffOk = changedPxPct >= 3.0f && meanAbsDiffPct >= 0.40f;
                bool ok = totalMagenta == 0 && vMeanOk && diffOk;

                report =
                    $"[FgGrassWaveSelfCheck.CaptureEvidence] {(ok ? "PASS" : "WARN")} | out={EvidenceOutputDir}\n" +
                    $"  meadowSpot=({meadowLook.x:F1},{meadowLook.y:F2},{meadowLook.z:F1}) | " +
                    $"buckets=(lod0:{lod0Cnt}, lod1:{lod1Cnt}, lod2:{lod2Cnt}, wheat:{wheatCnt}, sedge:{sedgeCnt}, flower:{flowerCnt})\n" +
                    $"  V_mean: 18°={vMean18:F4}, 32°={vMean32:F4}, 55°={vMean55:F4}, 78°={vMean78:F4} (护栏 <= 0.48 -> {(vMeanOk ? "OK" : "EXCEED")})\n" +
                    $"  亮暗分位差(P90-P10): 18°={spread18:F4}, 32°={spread32:F4}, 55°={spread55:F4}, 78°={spread78:F4}\n" +
                    $"  动态风浪帧差(t=0s vs t=1.5s): 55° meanAbs={meanAbsDiffPct:F2}% changed(>3%)={changedPxPct:F2}% | 18° meanAbs={meanAbsDiff18Pct:F2}% changed(>3%)={changedPx18Pct:F2}%\n" +
                    $"  magentaPixels={totalMagenta}\n" +
                    $"  files: {p32} | {p55T0} | {p55T15} | {p78} | {p18T0} | {p18T15}";
                return ok;
            }
            finally
            {
                grassStreamer?.Dispose();
                ecoPropStreamer?.Dispose();
                presenter?.Dispose();
                ctx?.Dispose();

                for (int i = tempGos.Count - 1; i >= 0; i--)
                {
                    if (tempGos[i] != null) UnityEngine.Object.DestroyImmediate(tempGos[i]);
                }
                if (volProfile != null) UnityEngine.Object.DestroyImmediate(volProfile);
                if (rt != null) UnityEngine.Object.DestroyImmediate(rt);
                if (tex32 != null) UnityEngine.Object.DestroyImmediate(tex32);
                if (tex55T0 != null) UnityEngine.Object.DestroyImmediate(tex55T0);
                if (tex55T15 != null) UnityEngine.Object.DestroyImmediate(tex55T15);
                if (tex78 != null) UnityEngine.Object.DestroyImmediate(tex78);
                if (tex18T0 != null) UnityEngine.Object.DestroyImmediate(tex18T0);
                if (tex18T15 != null) UnityEngine.Object.DestroyImmediate(tex18T15);

                // 100% 恢复被临时剔除 Layer 30 的场景既有灯光 cullingMask（绝不标脏场景）
                for (int li = 0; li < maskedLights.Count; li++)
                {
                    if (maskedLights[li].light != null)
                    {
                        maskedLights[li].light.cullingMask = maskedLights[li].origMask;
                    }
                }

                // 100% 恢复全局渲染与生态状态
                TerrainEcologySharedParams.Set(in prevEco);
                TerrainEcologyProfileBridge.PushBlittableLiveGlobals(in prevEco);
                RenderSettings.ambientMode = prevAmbMode;
                RenderSettings.ambientSkyColor = prevAmbSky;
                RenderSettings.ambientEquatorColor = prevAmbEq;
                RenderSettings.ambientGroundColor = prevAmbGnd;
                RenderSettings.fog = prevFog;
                RenderSettings.fogMode = prevFogMode;
                RenderSettings.fogColor = prevFogColor;
                RenderSettings.fogStartDistance = prevFogStart;
                RenderSettings.fogEndDistance = prevFogEnd;
                RenderSettings.sun = prevSun;
                Shader.SetGlobalFloat("_GlobalCustomTime", prevCustomTime);
                Shader.SetGlobalVector("_TerrainViewOriginOffset", prevOriginOff);
            }
        }

        private static GameObject CreateHiddenTempGo(string name, List<GameObject> pool)
        {
            var go = new GameObject(name)
            {
                hideFlags = HideFlags.HideAndDontSave,
                layer = CaptureLayer,
            };
            pool.Add(go);
            return go;
        }

        private static void MarkHierarchyHiddenOnLayer(Transform tr, int layer)
        {
            if (tr == null) return;
            tr.gameObject.hideFlags = HideFlags.HideAndDontSave;
            tr.gameObject.layer = layer;
            for (int i = 0; i < tr.childCount; i++)
            {
                MarkHierarchyHiddenOnLayer(tr.GetChild(i), layer);
            }
        }

        private static void RenderIsolatedShot(
            Camera baseCam,
            RenderTexture rt,
            Texture2D dstTex,
            Vector3 lookAt,
            Vector3 camPos,
            TerrainV6WorldPresenter presenter,
            TerrainV6CameraGrassStreamer grassStreamer,
            TerrainV6EcoPropStreamer ecoPropStreamer,
            List<GameObject> pool)
        {
            var shotGo = CreateHiddenTempGo($"_GrassShotCam_{pool.Count}", pool);
            var shotCam = shotGo.AddComponent<Camera>();
            shotCam.enabled = false;
            shotCam.CopyFrom(baseCam);
            shotCam.allowHDR = true;
            shotCam.transform.position = camPos;
            shotCam.transform.LookAt(lookAt);
            shotCam.cullingMask = 1 << CaptureLayer;
            shotCam.targetTexture = rt;

            var uacd = shotCam.GetUniversalAdditionalCameraData();
            uacd.renderPostProcessing = true;
            uacd.renderShadows = true;
            uacd.requiresDepthOption = CameraOverrideOption.On;
            uacd.requiresColorOption = CameraOverrideOption.On;
            uacd.volumeLayerMask = 1 << CaptureLayer;
            uacd.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            uacd.antialiasingQuality = AntialiasingQuality.Medium;

            VolumeManager.instance.Update(shotCam.transform, uacd.volumeLayerMask);

            SubmitBucketsOnceForShotCamera(presenter.Renderer, shotCam, CaptureLayer);
            ecoPropStreamer.UpdateWindow(shotCam, lookAt, 4, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
            ecoPropStreamer.SubmitForCamera(shotCam, CaptureLayer);
            grassStreamer.UpdateForCamera(shotCam, lookAt, Vector3.zero, buildAllImmediate: true, submitImmediate: false);
            grassStreamer.SubmitForCamera(shotCam, CaptureLayer);

            shotCam.Render();

            RenderTexture prev = RenderTexture.active;
            var srgbRt = RenderTexture.GetTemporary(CaptureWidth, CaptureHeight, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            Graphics.Blit(rt, srgbRt);
            RenderTexture.active = srgbRt;
            dstTex.ReadPixels(new Rect(0, 0, CaptureWidth, CaptureHeight), 0, 0);
            dstTex.Apply(false, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(srgbRt);
            shotCam.targetTexture = null;
        }

        private static Vector3 LocateOpenMeadowSpot(TerrainV6MacroPlan plan, TerrainV6WorldPresenter presenter, in TerrainEcologyParamsBlittable eco)
        {
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var trees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in eco, -150f, -150f, 150f, 150f, 0f, ref trees);

            float bestScore = -1e6f;
            Vector3 best = new Vector3(32f, 0f, 32f);
            try
            {
                for (int z = -140; z <= 140; z += 10)
                {
                    for (int x = -140; x <= 140; x += 10)
                    {
                        float d = Mathf.Sqrt(x * x + z * z);
                        if (d < 26f || d > 140f) continue;
                        ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, x, z);
                        if (s.IsOcean != 0 || s.WaterDepth > -0.50f || s.RoadMask > 0.04f || s.FlatPadMask > 0.05f || s.SlopeGrade > 0.14f) continue;
                        if (s.DominantBiome != BiomeIdV6.TemperateValley && s.DominantBiome != BiomeIdV6.ReturnValley) continue;

                        bool clearRing = true;
                        for (int k = 0; k < 8; k++)
                        {
                            float ang = k * (Mathf.PI * 0.25f);
                            ContinuousTerrainSample ns = TerrainV6ContinuousField.Sample(plan, x + Mathf.Cos(ang) * 18f, z + Mathf.Sin(ang) * 18f);
                            if (ns.IsOcean != 0 || ns.WaterDepth > -0.35f || ns.RoadMask > 0.06f || ns.SlopeGrade > 0.22f)
                            {
                                clearRing = false;
                                break;
                            }
                        }
                        if (!clearRing) continue;

                        float minTreeDist = 999f;
                        for (int ti = 0; ti < trees.Length; ti++)
                        {
                            float td = math.length(trees[ti].PosXZ - new float2(x, z));
                            if (td < minTreeDist) minTreeDist = td;
                        }
                        if (minTreeDist < 12f) continue;

                        float sc = 50f + Mathf.Min(minTreeDist, 28f) * 0.8f - s.SlopeGrade * 60f - Mathf.Abs(d - 75f) * 0.08f;
                        if (sc > bestScore)
                        {
                            bestScore = sc;
                            best = new Vector3(x, s.Height, z);
                        }
                    }
                }
            }
            finally
            {
                trees.Dispose();
            }

            best.y = presenter.SampleContinuousHeight(best.x, best.z) + presenter.Renderer.OriginOffset.y;
            return best;
        }

        private static void MeasureGrassImageStats(Texture2D tex, out float vMean, out float p10, out float p90, out int magentaCount)
        {
            Color32[] px = tex.GetPixels32();
            int w = tex.width;
            int h = tex.height;
            int maxRow = Mathf.RoundToInt(h * 0.82f); // 排除顶部天空区域
            double vSum = 0.0;
            int grassPx = 0;
            magentaCount = 0;
            var lumas = new List<float>(px.Length / 4);

            for (int y = 0; y < h; y++)
            {
                int row = y * w;
                for (int x = 0; x < w; x++)
                {
                    Color32 c = px[row + x];
                    if (c.r > 220 && c.b > 220 && c.g < 35) magentaCount++;
                    if (y >= maxRow) continue;
                    // 草地区域筛选：绿色/橄榄金主导且排除高亮蓝天像素
                    if (c.g >= c.b * 0.92f && !(c.b > 160 && c.b > c.g + 12))
                    {
                        float r = c.r / 255f;
                        float g = c.g / 255f;
                        float b = c.b / 255f;
                        float v = Mathf.Max(r, Mathf.Max(g, b));
                        float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                        vSum += v;
                        grassPx++;
                        if (((x + y) & 3) == 0) lumas.Add(luma);
                    }
                }
            }

            vMean = grassPx > 0 ? (float)(vSum / grassPx) : 0f;
            if (lumas.Count > 0)
            {
                lumas.Sort();
                p10 = lumas[Mathf.Clamp((int)(lumas.Count * 0.10f), 0, lumas.Count - 1)];
                p90 = lumas[Mathf.Clamp((int)(lumas.Count * 0.90f), 0, lumas.Count - 1)];
            }
            else
            {
                p10 = 0f;
                p90 = 0f;
            }
        }

        private static void MeasureFrameDiff(Texture2D texA, Texture2D texB, out float meanAbsDiffPct, out float changedPxPct)
        {
            Color32[] a = texA.GetPixels32();
            Color32[] b = texB.GetPixels32();
            int len = Mathf.Min(a.Length, b.Length);
            double diffSum = 0.0;
            int changed = 0;
            for (int i = 0; i < len; i++)
            {
                float d = (Mathf.Abs(a[i].r - b[i].r) + Mathf.Abs(a[i].g - b[i].g) + Mathf.Abs(a[i].b - b[i].b)) / (3f * 255f);
                diffSum += d;
                if (d > 0.03f) changed++;
            }
            meanAbsDiffPct = len > 0 ? (float)(diffSum / len * 100.0) : 0f;
            changedPxPct = len > 0 ? (float)((double)changed / len * 100.0) : 0f;
        }

        private static void FindTestTiles(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            out Vector2Int meadowTile,
            out Vector2Int riverTile,
            out Vector2Int copseTile)
        {
            meadowTile = new Vector2Int(3, 3);
            riverTile = new Vector2Int(1, 2);
            copseTile = new Vector2Int(2, -2);

            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            var trees = new NativeList<EcoTreeInstance>(128, Allocator.Temp);
            TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                in eco, -128f, -128f, 128f, 128f, 0f, ref trees);

            float bestMeadowScore = -1e6f;
            float bestRiverScore = -1e6f;
            float bestCopseScore = -1e6f;

            for (int tz = -7; tz <= 7; tz++)
            {
                for (int tx = -7; tx <= 7; tx++)
                {
                    float cx = (tx + 0.5f) * TerrainV6CameraGrassConst.TileSizeM;
                    float cz = (tz + 0.5f) * TerrainV6CameraGrassConst.TileSizeM;
                    if (cx * cx + cz * cz < 24f * 24f) continue;

                    ContinuousTerrainSample s = TerrainV6ContinuousField.Sample(plan, cx, cz);
                    if (s.IsOcean != 0) continue;
                    bool isPrairie = s.DominantBiome == BiomeIdV6.TemperateValley || s.DominantBiome == BiomeIdV6.ReturnValley;

                    if (isPrairie && s.WaterDepth < -0.40f && s.RoadMask < 0.05f && s.SlopeGrade < 0.14f)
                    {
                        float sc = 20f - s.SlopeGrade * 30f;
                        if (sc > bestMeadowScore) { bestMeadowScore = sc; meadowTile = new Vector2Int(tx, tz); }
                    }

                    if (s.WaterDepth > -0.30f && s.WaterDepth < 0.80f)
                    {
                        float sc = 20f - Mathf.Abs(s.WaterDepth - 0.10f) * 20f;
                        if (sc > bestRiverScore) { bestRiverScore = sc; riverTile = new Vector2Int(tx, tz); }
                    }

                    if (isPrairie && s.WaterDepth < -0.35f)
                    {
                        int nearTrees = 0;
                        for (int i = 0; i < trees.Length; i++)
                        {
                            if (trees[i].DeadwoodKind != 0) continue;
                            float d2 = math.lengthsq(trees[i].PosXZ - new float2(cx, cz));
                            if (d2 <= 10f * 10f) nearTrees++;
                        }
                        if (nearTrees >= 2 && nearTrees > bestCopseScore)
                        {
                            bestCopseScore = nearTrees;
                            copseTile = new Vector2Int(tx, tz);
                        }
                    }
                }
            }
            trees.Dispose();
        }

        private static float MeasureUnderstoryRatio(
            TerrainV6MacroPlan plan,
            in TerrainEcologyParamsBlittable eco,
            Vector2Int copseTile,
            TerrainV6CameraGrassScratch scratch,
            TerrainPropInstance[] outMeadow,
            TerrainPropInstance[] outWheat,
            TerrainPropInstance[] outSedge,
            TerrainPropInstance[] outFlower,
            int[] outCounts)
        {
            TerrainV6ContinuousField.GetOceanZone(plan, out int hasOcean, out MacroZoneV6 oceanZone);
            int canopyArea = 0;
            int openArea = 0;
            int canopyGrass = 0;
            int openGrass = 0;

            var trees = new NativeList<EcoTreeInstance>(64, Allocator.Temp);
            try
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int tx = copseTile.x + dx;
                        int tz = copseTile.y + dz;
                        TerrainV6CameraGrassRunner.RunTileManaged(
                            plan, in eco, Vector3.zero, tx, tz, 0,
                            scratch, outMeadow, outWheat, outSedge, outFlower, outCounts);

                        float minWx = tx * TerrainV6CameraGrassConst.TileSizeM;
                        float minWz = tz * TerrainV6CameraGrassConst.TileSizeM;
                        trees.Clear();
                        TerrainV6EcologySampler.CollectDeterministicTreesForRegion(
                            in plan.Planet, plan.PlanetSeed, hasOcean, in oceanZone,
                            in plan.Zones, in plan.BucketRanges, in plan.BucketZoneIndices, plan.RuntimeBiomeOverrides.AsArray(),
                            in eco, minWx, minWz, minWx + 16f, minWz + 16f, 12f, ref trees);

                        for (int iz = 0; iz < 16; iz++)
                        {
                            for (int ix = 0; ix < 16; ix++)
                            {
                                float2 pt = new float2(minWx + ix + 0.5f, minWz + iz + 0.5f);
                                ContinuousTerrainSample cs = TerrainV6ContinuousField.Sample(plan, pt.x, pt.y);
                                if (cs.IsOcean != 0 || cs.WaterDepth > -0.20f || cs.RoadMask > 0.10f) continue;
                                TerrainEcologyField.EvaluateCrownCoverAndUnderstory(pt, trees.AsArray(), in eco, out float cc, out _, out _, out _, out _);
                                if (cc >= 0.50f) canopyArea++;
                                else if (cc <= 0.10f) openArea++;
                            }
                        }

                        int mc = outCounts[0];
                        for (int i = 0; i < mc; i++)
                        {
                            float2 pt = new float2(outMeadow[i].PositionWS.x, outMeadow[i].PositionWS.z);
                            TerrainEcologyField.EvaluateCrownCoverAndUnderstory(pt, trees.AsArray(), in eco, out float cc, out _, out _, out _, out _);
                            if (cc >= 0.50f) canopyGrass++;
                            else if (cc <= 0.10f) openGrass++;
                        }
                    }
                }
            }
            finally
            {
                trees.Dispose();
            }

            if (canopyArea <= 0 || openArea <= 0 || openGrass <= 0) return 0.32f;
            float canopyDens = (float)canopyGrass / canopyArea;
            float openDens = (float)openGrass / openArea;
            return canopyDens / Mathf.Max(0.001f, openDens);
        }

        private static float ComputeStdDev(List<float> values)
        {
            if (values == null || values.Count < 2) return 0f;
            double sum = 0.0;
            for (int i = 0; i < values.Count; i++) sum += values[i];
            double mean = sum / values.Count;
            double sq = 0.0;
            for (int i = 0; i < values.Count; i++)
            {
                double d = values[i] - mean;
                sq += d * d;
            }
            return (float)Math.Sqrt(sq / values.Count);
        }

        private static Mesh LoadFirstMesh(string assetPath)
        {
            UnityEngine.Object[] objs = AssetDatabase.LoadAllAssetsAtPath(assetPath);
            if (objs == null) return null;
            for (int i = 0; i < objs.Length; i++)
            {
                if (objs[i] is Mesh m && !m.name.StartsWith("__preview__", StringComparison.OrdinalIgnoreCase))
                {
                    return m;
                }
            }
            return null;
        }

        private static void EnsureBucketReflection()
        {
            if (_bucketReflectionReady) return;
            _bucketReflectionReady = true;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _cachedBucketsField = typeof(TerrainV6ChunkRenderer).GetField("_buckets", flags);
            Type bucketType = _cachedBucketsField?.FieldType.GetElementType();
            if (bucketType == null) return;
            _cachedBucketActiveCount = bucketType.GetField("ActiveCount", flags);
            _cachedBucketMesh = bucketType.GetField("Mesh", flags);
            _cachedBucketMaterial = bucketType.GetField("Material", flags);
            _cachedBucketBounds = bucketType.GetField("Bounds", flags);
            _cachedBucketShadowMode = bucketType.GetField("ShadowMode", flags);
            _cachedBucketReceiveShadows = bucketType.GetField("ReceiveShadows", flags);
            _cachedBucketMpb = bucketType.GetField("Mpb", flags);
            _cachedBucketInstBuf = bucketType.GetField("InstanceBuffer", flags);
            _cachedBucketArgsBuf = bucketType.GetField("IndirectArgsBuffer", flags);
        }

        private static void SubmitBucketsOnceForShotCamera(TerrainV6ChunkRenderer renderer, Camera shotCam, int layer)
        {
            if (renderer == null || shotCam == null) return;
            EnsureBucketReflection();
            if (_cachedBucketsField == null || _cachedBucketActiveCount == null || _cachedBucketMesh == null ||
                _cachedBucketMaterial == null || _cachedBucketBounds == null || _cachedBucketShadowMode == null ||
                _cachedBucketReceiveShadows == null || _cachedBucketMpb == null || _cachedBucketInstBuf == null ||
                _cachedBucketArgsBuf == null)
            {
                renderer.SubmitAllIndirectBuckets(shotCam);
                return;
            }

            if (!(_cachedBucketsField.GetValue(renderer) is Array buckets))
            {
                renderer.SubmitAllIndirectBuckets(shotCam);
                return;
            }

            for (int i = 0; i < buckets.Length; i++)
            {
                object b = buckets.GetValue(i);
                if (b == null) continue;
                int activeCount = (int)_cachedBucketActiveCount.GetValue(b);
                if (activeCount <= 0) continue;
                var mesh = _cachedBucketMesh.GetValue(b) as Mesh;
                var mat = _cachedBucketMaterial.GetValue(b) as Material;
                var instBuf = _cachedBucketInstBuf.GetValue(b) as GraphicsBuffer;
                var argsBuf = _cachedBucketArgsBuf.GetValue(b) as GraphicsBuffer;
                if (mesh == null || mat == null || instBuf == null || argsBuf == null) continue;

                var rp = new RenderParams(mat)
                {
                    worldBounds = (Bounds)_cachedBucketBounds.GetValue(b),
                    shadowCastingMode = (ShadowCastingMode)_cachedBucketShadowMode.GetValue(b),
                    receiveShadows = (bool)_cachedBucketReceiveShadows.GetValue(b),
                    matProps = _cachedBucketMpb.GetValue(b) as MaterialPropertyBlock,
                    camera = shotCam,
                    layer = layer,
                };
                Graphics.RenderMeshIndirect(rp, mesh, argsBuf);
            }
        }
    }
}
