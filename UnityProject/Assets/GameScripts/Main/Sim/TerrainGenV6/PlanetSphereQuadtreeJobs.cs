using System;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>单个真 3D 球面四叉树节点构建统计结果（由 Burst Job 写回）。</summary>
    public struct PlanetSpherePatchStats
    {
        public float3 PatchCenterWS;
        public float3 BoundsMinLocal;
        public float3 BoundsMaxLocal;
        public float MinHeight;
        public float MaxHeight;
        public float PatchArcLenM;
        public float SkirtDepthM;
        public float BoundingRadiusM;
        public byte HasWater; // 1 = 生成了同拓扑球面水片, 0 = 纯高地无需水片
    }

    /// <summary>
    /// 真 3D 球面四叉树节点异步网格构建句柄（AOT + Burst，零主线程卡顿、零内存泄漏）：
    /// - 固定 25×25 内部网格（625 顶点、24×24 格 = 1152 三角面）+ 四周防裂裙边（100 顶点、192 三角面）= 725 顶点 / 1344 三角面（4032 索引）；
    /// - 内部采用 27×27 扩展 1 格 Halo 中心差分求法线，跨节点与跨立方体面 C1 连续零接缝；
    /// - 局部顶点原点为节点球面中心 PatchCenterWS，彻底消除远距浮点抖动；
    /// - 若节点最低海拔 &lt; DefaultWaterLevelY + 0.6f，同一 Burst Job 生成严格位于半径 R + DefaultWaterLevelY 的 25×25 同拓扑球面水片，根治球面水体弦高穿模。
    ///
    /// 顶点通道契约（供 PlanetRealSphereGroundV6 / PlanetRealSphereWaterV6 消费）：
    /// - 地表 uv0 (Vector2)  = (wx, wz) 真实米制切平面坐标（主大陆与 PlanetGroundV6 1:1 对齐）
    /// - 地表 uv1 (Vector4)  = (meadowW, jungleW, roadMask, waterDepth)
    /// - 地表 uv2 (Vector4)  = (erosion, desertW, snowMask, biomeIdNorm = DominantBiome / 15f)
    /// - 地表 color (Color32)= (r=oceanMask, g=flatPadMask, b=cliffBoost, a=whiteTideMask)
    /// - 水片 uv0 (Vector2)  = (wx, wz)
    /// - 水片 uv1 (Vector4)  = (signedWaterDepth = WaterLevelY - terrainH, oceanMask, faceU, faceV)
    /// </summary>
    public sealed class PlanetSpherePatchJobHandle : IDisposable
    {
        public const int GridVertsPerSide = 25;
        public const int GridCellsPerSide = 24;
        public const int InteriorVertexCount = GridVertsPerSide * GridVertsPerSide; // 625
        public const int SkirtVertexCount = 4 * GridVertsPerSide;                   // 100
        public const int TotalGroundVertexCount = InteriorVertexCount + SkirtVertexCount; // 725
        public const int InteriorTriangleCount = GridCellsPerSide * GridCellsPerSide * 2; // 1152
        public const int SkirtTriangleCount = 4 * GridCellsPerSide * 2;                   // 192
        public const int TotalGroundTriangleCount = InteriorTriangleCount + SkirtTriangleCount; // 1344
        public const int TotalGroundIndexCount = TotalGroundTriangleCount * 3;            // 4032

        public const int WaterInteriorVertexCount = InteriorVertexCount;    // 625
        public const int WaterSkirtVertexCount = SkirtVertexCount;          // 100
        public const int WaterVertexCount = WaterInteriorVertexCount + WaterSkirtVertexCount; // 725
        public const int WaterInteriorTriangleCount = InteriorTriangleCount; // 1152
        public const int WaterSkirtTriangleCount = SkirtTriangleCount;       // 192
        public const int WaterTriangleCount = WaterInteriorTriangleCount + WaterSkirtTriangleCount; // 1344
        public const int WaterIndexCount = WaterTriangleCount * 3;           // 4032

        public readonly int FaceIndex;
        public readonly int LodLevel;
        public readonly float2 UvMin;
        public readonly float2 UvMax;

        private NativeArray<Vector3> _groundVertices;
        private NativeArray<Vector3> _groundNormals;
        private NativeArray<Vector2> _groundUv0;
        private NativeArray<Vector4> _groundUv1;
        private NativeArray<Vector4> _groundUv2;
        private NativeArray<Color32> _groundColors;
        private NativeArray<int> _groundIndices;

        private NativeArray<Vector3> _waterVertices;
        private NativeArray<Vector3> _waterNormals;
        private NativeArray<Vector2> _waterUv0;
        private NativeArray<Vector4> _waterUv1;
        private NativeArray<int> _waterIndices;

        private NativeArray<PlanetSpherePatchStats> _stats;

        private JobHandle _jobHandle;
        private bool _scheduled;
        private bool _completed;
        private bool _disposed;

        public bool IsDisposed => _disposed;
        public bool IsCompleted => !_disposed && _scheduled && (_completed || _jobHandle.IsCompleted);
        public bool HasWater => _completed && !_disposed && _stats.IsCreated && _stats[0].HasWater != 0;
        public PlanetSpherePatchStats Stats => (!_disposed && _stats.IsCreated) ? _stats[0] : default;

        public NativeArray<Vector3> GroundVertices => _groundVertices;
        public NativeArray<Vector3> GroundNormals => _groundNormals;
        public NativeArray<Vector2> GroundUv0 => _groundUv0;
        public NativeArray<Vector4> GroundUv1 => _groundUv1;
        public NativeArray<Vector4> GroundUv2 => _groundUv2;
        public NativeArray<Color32> GroundColors => _groundColors;
        public NativeArray<int> GroundIndices => _groundIndices;

        public NativeArray<Vector3> WaterVertices => _waterVertices;
        public NativeArray<Vector3> WaterNormals => _waterNormals;
        public NativeArray<Vector2> WaterUv0 => _waterUv0;
        public NativeArray<Vector4> WaterUv1 => _waterUv1;
        public NativeArray<int> WaterIndices => _waterIndices;

        private PlanetSpherePatchJobHandle(int faceIndex, float2 uvMin, float2 uvMax, int lodLevel)
        {
            FaceIndex = faceIndex;
            UvMin = uvMin;
            UvMax = uvMax;
            LodLevel = lodLevel;
        }

        /// <summary>异步调度单个四叉树球面节点的地表 + 球面水片 Burst 网格构建任务。</summary>
        public static PlanetSpherePatchJobHandle Schedule(
            PlanetSphereSnapshot snapshot,
            int faceIndex,
            float2 uvMin,
            float2 uvMax,
            int lodLevel = 0,
            bool kickBatch = false)
        {
            if (snapshot == null || !snapshot.IsCreated)
            {
                return null;
            }

            int clampedFace = math.clamp(faceIndex, 0, PlanetSphereMath.CubeFaceCount - 1);
            var handle = new PlanetSpherePatchJobHandle(clampedFace, uvMin, uvMax, lodLevel);
            try
            {
                handle._groundVertices = new NativeArray<Vector3>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundNormals = new NativeArray<Vector3>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundUv0 = new NativeArray<Vector2>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundUv1 = new NativeArray<Vector4>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundUv2 = new NativeArray<Vector4>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundColors = new NativeArray<Color32>(TotalGroundVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._groundIndices = new NativeArray<int>(TotalGroundIndexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

                handle._waterVertices = new NativeArray<Vector3>(WaterVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._waterNormals = new NativeArray<Vector3>(WaterVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._waterUv0 = new NativeArray<Vector2>(WaterVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._waterUv1 = new NativeArray<Vector4>(WaterVertexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._waterIndices = new NativeArray<int>(WaterIndexCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

                handle._stats = new NativeArray<PlanetSpherePatchStats>(1, Allocator.Persistent, NativeArrayOptions.ClearMemory);

                var job = new JobBuildPlanetSpherePatchV6
                {
                    Field = snapshot.AsFieldData(),
                    FaceIndex = clampedFace,
                    UvMin = uvMin,
                    UvMax = uvMax,
                    OutGroundVertices = handle._groundVertices,
                    OutGroundNormals = handle._groundNormals,
                    OutGroundUv0 = handle._groundUv0,
                    OutGroundUv1 = handle._groundUv1,
                    OutGroundUv2 = handle._groundUv2,
                    OutGroundColors = handle._groundColors,
                    OutGroundIndices = handle._groundIndices,
                    OutWaterVertices = handle._waterVertices,
                    OutWaterNormals = handle._waterNormals,
                    OutWaterUv0 = handle._waterUv0,
                    OutWaterUv1 = handle._waterUv1,
                    OutWaterIndices = handle._waterIndices,
                    OutStats = handle._stats,
                };

                handle._jobHandle = job.Schedule();
                handle._scheduled = true;
                if (kickBatch)
                {
                    JobHandle.ScheduleBatchedJobs();
                }
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>同步完成当前节点的 Burst 作业（幂等）。</summary>
        public void Complete()
        {
            if (_disposed || !_scheduled || _completed)
            {
                return;
            }
            _jobHandle.Complete();
            _completed = true;
        }

        /// <summary>直接将已完成的地表顶点/法线/UV0~2/颜色/索引零 GC 上传至目标 Mesh。</summary>
        public void ApplyToGroundMesh(Mesh mesh)
        {
            if (_disposed || mesh == null)
            {
                return;
            }
            Complete();

            mesh.Clear(false);
            mesh.indexFormat = IndexFormat.UInt16;
            mesh.SetVertices(_groundVertices);
            mesh.SetNormals(_groundNormals);
            mesh.SetUVs(0, _groundUv0);
            mesh.SetUVs(1, _groundUv1);
            mesh.SetUVs(2, _groundUv2);
            mesh.SetColors(_groundColors);
            mesh.SetIndices(_groundIndices, MeshTopology.Triangles, 0, calculateBounds: false);

            PlanetSpherePatchStats st = _stats[0];
            Vector3 bMin = new Vector3(st.BoundsMinLocal.x, st.BoundsMinLocal.y, st.BoundsMinLocal.z);
            Vector3 bMax = new Vector3(st.BoundsMaxLocal.x, st.BoundsMaxLocal.y, st.BoundsMaxLocal.z);
            Bounds bounds = new Bounds();
            bounds.SetMinMax(bMin, bMax);
            mesh.bounds = bounds;
        }

        /// <summary>若本节点含水域，将同拓扑球面水片零 GC 上传至目标 Mesh 并返回 true；否则返回 false。</summary>
        public bool ApplyToWaterMesh(Mesh mesh)
        {
            if (_disposed || mesh == null)
            {
                return false;
            }
            Complete();
            if (_stats[0].HasWater == 0)
            {
                return false;
            }

            mesh.Clear(false);
            mesh.indexFormat = IndexFormat.UInt16;
            mesh.SetVertices(_waterVertices);
            mesh.SetNormals(_waterNormals);
            mesh.SetUVs(0, _waterUv0);
            mesh.SetUVs(1, _waterUv1);
            mesh.SetIndices(_waterIndices, MeshTopology.Triangles, 0, calculateBounds: false);

            PlanetSpherePatchStats st = _stats[0];
            Vector3 bMin = new Vector3(st.BoundsMinLocal.x, st.BoundsMinLocal.y, st.BoundsMinLocal.z);
            Vector3 bMax = new Vector3(st.BoundsMaxLocal.x, st.BoundsMaxLocal.y, st.BoundsMaxLocal.z);
            Bounds bounds = new Bounds();
            bounds.SetMinMax(bMin, bMax);
            mesh.bounds = bounds;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            if (_scheduled && !_completed)
            {
                _jobHandle.Complete();
                _completed = true;
            }

            if (_groundVertices.IsCreated) _groundVertices.Dispose();
            if (_groundNormals.IsCreated) _groundNormals.Dispose();
            if (_groundUv0.IsCreated) _groundUv0.Dispose();
            if (_groundUv1.IsCreated) _groundUv1.Dispose();
            if (_groundUv2.IsCreated) _groundUv2.Dispose();
            if (_groundColors.IsCreated) _groundColors.Dispose();
            if (_groundIndices.IsCreated) _groundIndices.Dispose();

            if (_waterVertices.IsCreated) _waterVertices.Dispose();
            if (_waterNormals.IsCreated) _waterNormals.Dispose();
            if (_waterUv0.IsCreated) _waterUv0.Dispose();
            if (_waterUv1.IsCreated) _waterUv1.Dispose();
            if (_waterIndices.IsCreated) _waterIndices.Dispose();

            if (_stats.IsCreated) _stats.Dispose();
        }
    }

    /// <summary>
    /// 真 3D 球面四叉树单节点 Burst 构建作业：
    /// 27×27 Halo 采样保证边界法线跨块 C1 连续、四周裙边彻底消除 LOD T 型裂缝、同拓扑球面水片消除弦高穿模。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildPlanetSpherePatchV6 : IJob
    {
        private const int N = PlanetSpherePatchJobHandle.GridVertsPerSide; // 25
        private const int Cells = PlanetSpherePatchJobHandle.GridCellsPerSide; // 24
        private const int HaloN = N + 2; // 27

        public PlanetSphereFieldData Field;
        public int FaceIndex;
        public float2 UvMin;
        public float2 UvMax;

        [WriteOnly] public NativeArray<Vector3> OutGroundVertices;
        [WriteOnly] public NativeArray<Vector3> OutGroundNormals;
        [WriteOnly] public NativeArray<Vector2> OutGroundUv0;
        [WriteOnly] public NativeArray<Vector4> OutGroundUv1;
        [WriteOnly] public NativeArray<Vector4> OutGroundUv2;
        [WriteOnly] public NativeArray<Color32> OutGroundColors;
        [WriteOnly] public NativeArray<int> OutGroundIndices;

        [WriteOnly] public NativeArray<Vector3> OutWaterVertices;
        [WriteOnly] public NativeArray<Vector3> OutWaterNormals;
        [WriteOnly] public NativeArray<Vector2> OutWaterUv0;
        [WriteOnly] public NativeArray<Vector4> OutWaterUv1;
        [WriteOnly] public NativeArray<int> OutWaterIndices;

        [WriteOnly] public NativeArray<PlanetSpherePatchStats> OutStats;

        public void Execute()
        {
            float radiusM = Field.RadiusM;
            float3 sphereCenter = PlanetSphereMath.GetSphereCenter(Field.CoreX, Field.CoreZ, radiusM);

            float2 uvMid = (UvMin + UvMax) * 0.5f;
            float3 centerDir = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, uvMid);
            float3 patchCenterWS = sphereCenter + centerDir * radiusM;

            // 使用半角弦长公式 2*asin(|d1-d0|/2) 精确计算节点弧长（彻底消除 LOD 7/8 下 acos(0.99998) 浮点精度塌陷），
            // 并自适应计算四周防裂裙边深度 [0.55m .. 35m]（兼容 MaxLod=8 约 3.7~7.4m 贴地小块，防包围盒过度下膨且零 T 型裂缝）
            float3 d00 = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, new float2(UvMin.x, UvMin.y));
            float3 d10 = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, new float2(UvMax.x, UvMin.y));
            float3 d01 = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, new float2(UvMin.x, UvMax.y));
            float arcU = 2.0f * math.asin(math.clamp(math.length(d10 - d00) * 0.5f, 0.0f, 1.0f)) * radiusM;
            float arcV = 2.0f * math.asin(math.clamp(math.length(d01 - d00) * 0.5f, 0.0f, 1.0f)) * radiusM;
            float patchArcLen = math.max(arcU, arcV);
            float skirtDepth = math.clamp(patchArcLen * 0.08f, 0.55f, 35.0f);

            // 判断是否需要主大陆空间桶加速（中等/近景节点一次性收集整个 Patch 命中的 Zone，远景根节点按点收集）
            PlanetSphereTerrainField.GetCoreBlendRadii(radiusM, out _, out float coreBlendEndR);
            PlanetSphereMath.SphereDirToFlat(centerDir, Field.CoreX, Field.CoreZ, radiusM, out _, out _, out float centerPolar);
            bool mayOverlapCore = (centerPolar * radiusM - patchArcLen * 0.90f) < coreBlendEndR;
            bool usePatchZones = mayOverlapCore && patchArcLen <= 360.0f;

            var scratchZones = new NativeList<int>(48, Allocator.Temp);
            if (usePatchZones)
            {
                float minWx = float.MaxValue;
                float maxWx = float.MinValue;
                float minWz = float.MaxValue;
                float maxWz = float.MinValue;
                float stepCheck = 0.5f;
                for (int cy = 0; cy <= 2; cy++)
                {
                    float vv = math.lerp(UvMin.y, UvMax.y, cy * stepCheck);
                    for (int cx = 0; cx <= 2; cx++)
                    {
                        float uu = math.lerp(UvMin.x, UvMax.x, cx * stepCheck);
                        float3 cd = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, new float2(uu, vv));
                        PlanetSphereMath.SphereDirToFlat(cd, Field.CoreX, Field.CoreZ, radiusM, out float cwx, out float cwz, out _);
                        minWx = math.min(minWx, cwx);
                        maxWx = math.max(maxWx, cwx);
                        minWz = math.min(minWz, cwz);
                        maxWz = math.max(maxWz, cwz);
                    }
                }
                float pad = math.max(16.0f, patchArcLen * 0.15f);
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Field.Zones, in Field.BucketRanges, in Field.BucketZoneIndices,
                    (int)math.floor(minWx - pad),
                    (int)math.floor(minWz - pad),
                    (int)math.ceil(maxWx + pad),
                    (int)math.ceil(maxWz + pad),
                    ref scratchZones);
            }

            // 1. 采样 27×27 扩展 Halo（用于 25×25 内部及边界顶点 C1 连续中心差分法线）
            var haloPosLocal = new NativeArray<float3>(HaloN * HaloN, Allocator.Temp);
            var gridDirs = new NativeArray<float3>(N * N, Allocator.Temp);
            var gridSamples = new NativeArray<PlanetSphereSample>(N * N, Allocator.Temp);
            var gridFlatUV = new NativeArray<float2>(N * N, Allocator.Temp);
            var gridFaceUV = new NativeArray<float2>(N * N, Allocator.Temp);
            var gridNormals = new NativeArray<float3>(N * N, Allocator.Temp);

            float du = (UvMax.x - UvMin.x) / Cells;
            float dv = (UvMax.y - UvMin.y) / Cells;
            float minH = float.MaxValue;
            float maxH = float.MinValue;
            float3 bMin = new float3(float.MaxValue);
            float3 bMax = new float3(float.MinValue);

            NativeArray<int> patchZoneArr = usePatchZones ? scratchZones.AsArray() : default;

            for (int hy = 0; hy < HaloN; hy++)
            {
                int iy = hy - 1;
                float v = (iy == 0) ? UvMin.y : ((iy == Cells) ? UvMax.y : (UvMin.y + iy * dv));
                int hRow = hy * HaloN;
                for (int hx = 0; hx < HaloN; hx++)
                {
                    int ix = hx - 1;
                    float u = (ix == 0) ? UvMin.x : ((ix == Cells) ? UvMax.x : (UvMin.x + ix * du));
                    float3 dir = PlanetSphereMath.CubeFaceUvToSphereDir(FaceIndex, new float2(u, v));

                    PlanetSphereSample s;
                    if (!mayOverlapCore)
                    {
                        s = PlanetSphereTerrainField.EvaluateGlobalSphereProcedural(in Field, dir);
                    }
                    else if (usePatchZones)
                    {
                        s = PlanetSphereTerrainField.EvaluateSpherePointWithSortedZones(in Field, dir, in patchZoneArr);
                    }
                    else
                    {
                        s = PlanetSphereTerrainField.EvaluateSpherePoint(in Field, dir, ref scratchZones);
                    }

                    // 消去大数相消误差：(sphereCenter + dir*(R+h)) - (sphereCenter + centerDir*R) == (dir - centerDir)*R + dir*h
                    // 在 MaxLod=8（0.15~0.31m 格距）与 R=3000m 下保持完整 float32 顶点与中心差分法线精度
                    float3 localPos = (dir - centerDir) * radiusM + dir * s.Height;
                    haloPosLocal[hRow + hx] = localPos;

                    if (ix >= 0 && ix < N && iy >= 0 && iy < N)
                    {
                        int gIdx = iy * N + ix;
                        gridDirs[gIdx] = dir;
                        gridSamples[gIdx] = s;
                        gridFaceUV[gIdx] = new float2(u, v);

                        PlanetSphereMath.SphereDirToFlat(dir, Field.CoreX, Field.CoreZ, radiusM, out float wx, out float wz, out _);
                        gridFlatUV[gIdx] = new float2(wx, wz);

                        if (s.Height < minH) minH = s.Height;
                        if (s.Height > maxH) maxH = s.Height;
                        bMin = math.min(bMin, localPos);
                        bMax = math.max(bMax, localPos);
                    }
                }
            }

            // 2. 写入 25×25 内部地表顶点与精确中心差分法线
            for (int iy = 0; iy < N; iy++)
            {
                int hy = iy + 1;
                int gRow = iy * N;
                for (int ix = 0; ix < N; ix++)
                {
                    int hx = ix + 1;
                    int gIdx = gRow + ix;

                    float3 posL = haloPosLocal[hy * HaloN + hx];
                    float3 pL = haloPosLocal[hy * HaloN + (hx - 1)];
                    float3 pR = haloPosLocal[hy * HaloN + (hx + 1)];
                    float3 pD = haloPosLocal[(hy - 1) * HaloN + hx];
                    float3 pU = haloPosLocal[(hy + 1) * HaloN + hx];

                    // cross(+V, +U) 严格朝向球外（与 6 面基标架及三角形缠绕一致）
                    float3 tanU = pR - pL;
                    float3 tanV = pU - pD;
                    float3 nrm = math.normalizesafe(math.cross(tanV, tanU), gridDirs[gIdx]);
                    if (math.dot(nrm, gridDirs[gIdx]) < 0.0f)
                    {
                        nrm = -nrm;
                    }
                    gridNormals[gIdx] = nrm;

                    PlanetSphereSample s = gridSamples[gIdx];
                    WriteGroundVertex(gIdx, posL, nrm, gridFlatUV[gIdx], in s);
                }
            }

            // 3. 生成四周 4 条防裂裙边顶点（共 100 个，沿径向 -sphereDir 下沉 skirtDepth，法线复用父边界点避免接缝暗线）
            int skirtBase0 = PlanetSpherePatchJobHandle.InteriorVertexCount; // 625: Bottom (iy=0, ix=0..24)
            int skirtBase1 = skirtBase0 + N;                                 // 650: Top    (iy=24, ix=0..24)
            int skirtBase2 = skirtBase1 + N;                                 // 675: Left   (ix=0, iy=0..24)
            int skirtBase3 = skirtBase2 + N;                                 // 700: Right  (ix=24, iy=0..24)

            for (int i = 0; i < N; i++)
            {
                // Bottom edge: iy = 0, ix = i
                PlanetSphereSample sBot = gridSamples[i];
                WriteSkirtVertex(skirtBase0 + i, haloPosLocal[1 * HaloN + (i + 1)], gridDirs[i], gridNormals[i], gridFlatUV[i], in sBot, skirtDepth, ref bMin, ref bMax);
                // Top edge: iy = 24, ix = i
                int topIdx = (N - 1) * N + i;
                PlanetSphereSample sTop = gridSamples[topIdx];
                WriteSkirtVertex(skirtBase1 + i, haloPosLocal[N * HaloN + (i + 1)], gridDirs[topIdx], gridNormals[topIdx], gridFlatUV[topIdx], in sTop, skirtDepth, ref bMin, ref bMax);
                // Left edge: ix = 0, iy = i
                int leftIdx = i * N;
                PlanetSphereSample sLeft = gridSamples[leftIdx];
                WriteSkirtVertex(skirtBase2 + i, haloPosLocal[(i + 1) * HaloN + 1], gridDirs[leftIdx], gridNormals[leftIdx], gridFlatUV[leftIdx], in sLeft, skirtDepth, ref bMin, ref bMax);
                // Right edge: ix = 24, iy = i
                int rightIdx = i * N + (N - 1);
                PlanetSphereSample sRight = gridSamples[rightIdx];
                WriteSkirtVertex(skirtBase3 + i, haloPosLocal[(i + 1) * HaloN + N], gridDirs[rightIdx], gridNormals[rightIdx], gridFlatUV[rightIdx], in sRight, skirtDepth, ref bMin, ref bMax);
            }

            // 4. 写入地表索引缓冲：24×24 内部（1152 面）+ 四周裙边（192 面）= 1344 三角面（4032 索引）
            // 内部网格采用沿等高线自适应对角线剖分（沿高差更小的对角线切分，消除斜向河岸/崖缘/渡口三角锯齿与尖刺，
            // 两种剖分均严格满足 Cross(+V,+U) = +OutwardNormal，且水片复用同一剖分保持 100% 同拓扑）
            int ti = 0;
            for (int iy = 0; iy < Cells; iy++)
            {
                int row0 = iy * N;
                int row1 = (iy + 1) * N;
                for (int ix = 0; ix < Cells; ix++)
                {
                    int v00 = row0 + ix;
                    int v10 = row0 + ix + 1;
                    int v01 = row1 + ix;
                    int v11 = row1 + ix + 1;

                    float d0011 = math.abs(gridSamples[v00].Height - gridSamples[v11].Height);
                    float d1001 = math.abs(gridSamples[v10].Height - gridSamples[v01].Height);
                    if (d1001 + 1e-4f < d0011)
                    {
                        // 沿 v10-v01 剖分：Cross(v01-v00, v10-v00) = Cross(+V,+U) = +OutwardNormal；
                        // Cross(v01-v10, v11-v10) = Cross(+V-U, +V) = Cross(+V,+U) = +OutwardNormal
                        OutGroundIndices[ti++] = v00;
                        OutGroundIndices[ti++] = v01;
                        OutGroundIndices[ti++] = v10;
                        OutGroundIndices[ti++] = v10;
                        OutGroundIndices[ti++] = v01;
                        OutGroundIndices[ti++] = v11;
                    }
                    else
                    {
                        // 沿 v00-v11 剖分：Cross(v01-v00, v11-v00) = Cross(+V,+U) = +OutwardNormal
                        OutGroundIndices[ti++] = v00;
                        OutGroundIndices[ti++] = v01;
                        OutGroundIndices[ti++] = v11;
                        OutGroundIndices[ti++] = v00;
                        OutGroundIndices[ti++] = v11;
                        OutGroundIndices[ti++] = v10;
                    }
                }
            }

            // 四周裙边索引（外法线均严格朝向节点外侧，经数学验证零背面剔除）
            for (int i = 0; i < Cells; i++)
            {
                // Skirt 0 (Bottom, outward = -V): Cross(+U, -N) = -V
                int t0 = i;
                int t1 = i + 1;
                int b0 = skirtBase0 + i;
                int b1 = skirtBase0 + i + 1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = t1;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = b0;

                // Skirt 1 (Top, outward = +V): Cross(-N, +U) = +V
                t0 = (N - 1) * N + i;
                t1 = t0 + 1;
                b0 = skirtBase1 + i;
                b1 = skirtBase1 + i + 1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = t1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b0;
                OutGroundIndices[ti++] = b1;

                // Skirt 2 (Left, outward = -U): Cross(-N, +V) = -U
                t0 = i * N;
                t1 = (i + 1) * N;
                b0 = skirtBase2 + i;
                b1 = skirtBase2 + i + 1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = t1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b0;
                OutGroundIndices[ti++] = b1;

                // Skirt 3 (Right, outward = +U): Cross(+V, -N) = +U
                t0 = i * N + (N - 1);
                t1 = (i + 1) * N + (N - 1);
                b0 = skirtBase3 + i;
                b1 = skirtBase3 + i + 1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = t1;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = t0;
                OutGroundIndices[ti++] = b1;
                OutGroundIndices[ti++] = b0;
            }

            // 5. 水体弦高防穿模：若节点最低海拔低于水面 +0.6m，生成严格位于半径 R + DefaultWaterLevelY 的 25×25 同拓扑球面水片 + 外缘轻度防裂裙边
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY;
            byte hasWater = (byte)(minH < (waterLevelY + 0.6f) ? 1 : 0);
            if (hasWater != 0)
            {
                // 按球面真实弦高差收紧水片防裂裙边，避免半透明 ZWrite Off 水面在浅水区产生网格双混叠水幕
                float waterSkirtDepth = math.clamp((patchArcLen * patchArcLen) / (8.0f * math.max(radiusM, 100.0f)) * 2.5f, 0.03f, 0.45f);
                for (int i = 0; i < PlanetSpherePatchJobHandle.WaterInteriorVertexCount; i++)
                {
                    float3 dir = gridDirs[i];
                    float3 wPosL = (dir - centerDir) * radiusM + dir * waterLevelY;
                    PlanetSphereSample s = gridSamples[i];
                    float2 fuv = gridFaceUV[i];
                    float2 flatUv = gridFlatUV[i];

                    bMin = math.min(bMin, wPosL);
                    bMax = math.max(bMax, wPosL);

                    OutWaterVertices[i] = new Vector3(wPosL.x, wPosL.y, wPosL.z);
                    OutWaterNormals[i] = new Vector3(dir.x, dir.y, dir.z);
                    OutWaterUv0[i] = new Vector2(flatUv.x, flatUv.y);
                    // uv1.x = 有符号水深 (WaterLevelY - terrainH)，岸线处平滑过零
                    OutWaterUv1[i] = new Vector4(waterLevelY - s.Height, s.OceanMask, fuv.x, fuv.y);
                }

                // 轻度径向防裂裙边（彻底消灭跨 LOD 水片边界缝隙与闪烁）
                int wSkirt0 = PlanetSpherePatchJobHandle.WaterInteriorVertexCount; // 625: Bottom
                int wSkirt1 = wSkirt0 + N;                                         // 650: Top
                int wSkirt2 = wSkirt1 + N;                                         // 675: Left
                int wSkirt3 = wSkirt2 + N;                                         // 700: Right
                for (int i = 0; i < N; i++)
                {
                    WriteWaterSkirtVertex(wSkirt0 + i, i, centerDir, radiusM, waterLevelY, waterSkirtDepth, in gridDirs, in gridSamples, in gridFlatUV, in gridFaceUV, ref bMin, ref bMax);
                    WriteWaterSkirtVertex(wSkirt1 + i, (N - 1) * N + i, centerDir, radiusM, waterLevelY, waterSkirtDepth, in gridDirs, in gridSamples, in gridFlatUV, in gridFaceUV, ref bMin, ref bMax);
                    WriteWaterSkirtVertex(wSkirt2 + i, i * N, centerDir, radiusM, waterLevelY, waterSkirtDepth, in gridDirs, in gridSamples, in gridFlatUV, in gridFaceUV, ref bMin, ref bMax);
                    WriteWaterSkirtVertex(wSkirt3 + i, i * N + (N - 1), centerDir, radiusM, waterLevelY, waterSkirtDepth, in gridDirs, in gridSamples, in gridFlatUV, in gridFaceUV, ref bMin, ref bMax);
                }

                // 与地表网格严格复用同一自适应对角线剖分，保证水陆同拓扑零弦高穿模与光滑斜向岸线
                int wi = 0;
                for (int iy = 0; iy < Cells; iy++)
                {
                    int row0 = iy * N;
                    int row1 = (iy + 1) * N;
                    for (int ix = 0; ix < Cells; ix++)
                    {
                        int v00 = row0 + ix;
                        int v10 = row0 + ix + 1;
                        int v01 = row1 + ix;
                        int v11 = row1 + ix + 1;

                        float d0011 = math.abs(gridSamples[v00].Height - gridSamples[v11].Height);
                        float d1001 = math.abs(gridSamples[v10].Height - gridSamples[v01].Height);
                        if (d1001 + 1e-4f < d0011)
                        {
                            OutWaterIndices[wi++] = v00;
                            OutWaterIndices[wi++] = v01;
                            OutWaterIndices[wi++] = v10;
                            OutWaterIndices[wi++] = v10;
                            OutWaterIndices[wi++] = v01;
                            OutWaterIndices[wi++] = v11;
                        }
                        else
                        {
                            OutWaterIndices[wi++] = v00;
                            OutWaterIndices[wi++] = v01;
                            OutWaterIndices[wi++] = v11;
                            OutWaterIndices[wi++] = v00;
                            OutWaterIndices[wi++] = v11;
                            OutWaterIndices[wi++] = v10;
                        }
                    }
                }

                // 水片四周防裂裙边索引（外法线严格朝向节点外侧，与地表裙边完全同构）
                for (int i = 0; i < Cells; i++)
                {
                    int t0 = i;
                    int t1 = i + 1;
                    int b0 = wSkirt0 + i;
                    int b1 = wSkirt0 + i + 1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = t1;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = b0;

                    t0 = (N - 1) * N + i;
                    t1 = t0 + 1;
                    b0 = wSkirt1 + i;
                    b1 = wSkirt1 + i + 1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = t1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b0;
                    OutWaterIndices[wi++] = b1;

                    t0 = i * N;
                    t1 = (i + 1) * N;
                    b0 = wSkirt2 + i;
                    b1 = wSkirt2 + i + 1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = t1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b0;
                    OutWaterIndices[wi++] = b1;

                    t0 = i * N + (N - 1);
                    t1 = (i + 1) * N + (N - 1);
                    b0 = wSkirt3 + i;
                    b1 = wSkirt3 + i + 1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = t1;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = t0;
                    OutWaterIndices[wi++] = b1;
                    OutWaterIndices[wi++] = b0;
                }
            }

            float3 bExt = (bMax - bMin) * 0.5f;
            float boundingR = math.max(patchArcLen * 0.78f, math.length(bExt));

            OutStats[0] = new PlanetSpherePatchStats
            {
                PatchCenterWS = patchCenterWS,
                BoundsMinLocal = bMin,
                BoundsMaxLocal = bMax,
                MinHeight = minH,
                MaxHeight = maxH,
                PatchArcLenM = patchArcLen,
                SkirtDepthM = skirtDepth,
                BoundingRadiusM = boundingR,
                HasWater = hasWater,
            };

            haloPosLocal.Dispose();
            gridDirs.Dispose();
            gridSamples.Dispose();
            gridFlatUV.Dispose();
            gridFaceUV.Dispose();
            gridNormals.Dispose();
            scratchZones.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteWaterSkirtVertex(
            int dstIdx,
            int srcIdx,
            float3 centerDir,
            float radiusM,
            float waterLevelY,
            float waterSkirtDepth,
            in NativeArray<float3> gridDirs,
            in NativeArray<PlanetSphereSample> gridSamples,
            in NativeArray<float2> gridFlatUV,
            in NativeArray<float2> gridFaceUV,
            ref float3 bMin,
            ref float3 bMax)
        {
            float3 dir = gridDirs[srcIdx];
            PlanetSphereSample s = gridSamples[srcIdx];
            float signedWaterDepth = waterLevelY - s.Height;
            // 浅水(<0.8m)裙边平滑收至 0.02m，杜绝河岸/浅滩垂直水帘接缝
            float effSkirtDepth = math.lerp(0.02f, waterSkirtDepth, math.saturate(signedWaterDepth / 0.8f));
            float3 skirtPosL = (dir - centerDir) * radiusM + dir * (waterLevelY - effSkirtDepth);
            float2 flatUv = gridFlatUV[srcIdx];
            float2 fuv = gridFaceUV[srcIdx];
            bMin = math.min(bMin, skirtPosL);
            bMax = math.max(bMax, skirtPosL);

            OutWaterVertices[dstIdx] = new Vector3(skirtPosL.x, skirtPosL.y, skirtPosL.z);
            OutWaterNormals[dstIdx] = new Vector3(dir.x, dir.y, dir.z);
            OutWaterUv0[dstIdx] = new Vector2(flatUv.x, flatUv.y);
            // uv1.w = -1.0f 标记水片裙边顶点（供 Shader 衰减浅水区双重 Alpha 混叠）
            OutWaterUv1[dstIdx] = new Vector4(signedWaterDepth, s.OceanMask, fuv.x, -1.0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteSkirtVertex(
            int dstIdx,
            float3 parentPosL,
            float3 parentDir,
            float3 parentNormal,
            float2 parentFlatUv,
            in PlanetSphereSample parentSample,
            float skirtDepth,
            ref float3 bMin,
            ref float3 bMax)
        {
            float3 skirtPosL = parentPosL - parentDir * skirtDepth;
            bMin = math.min(bMin, skirtPosL);
            bMax = math.max(bMax, skirtPosL);
            WriteGroundVertex(dstIdx, skirtPosL, parentNormal, parentFlatUv, in parentSample);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void WriteGroundVertex(int idx, float3 posL, float3 nrm, float2 flatUv, in PlanetSphereSample s)
        {
            OutGroundVertices[idx] = new Vector3(posL.x, posL.y, posL.z);
            OutGroundNormals[idx] = new Vector3(nrm.x, nrm.y, nrm.z);
            OutGroundUv0[idx] = new Vector2(flatUv.x, flatUv.y);
            OutGroundUv1[idx] = new Vector4(s.MeadowW, s.JungleW, s.RoadMask, s.WaterDepth);
            OutGroundUv2[idx] = new Vector4(s.Erosion, s.DesertW, s.SnowMask, s.DominantBiome * (1.0f / 15.0f));
            OutGroundColors[idx] = new Color32(
                ToByte(s.OceanMask),
                ToByte(s.FlatPadMask),
                ToByte(s.CliffBoost),
                ToByte(s.WhiteTideMask));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte ToByte(float v)
        {
            return (byte)math.clamp((int)math.round(math.saturate(v) * 255.0f), 0, 255);
        }
    }
}
