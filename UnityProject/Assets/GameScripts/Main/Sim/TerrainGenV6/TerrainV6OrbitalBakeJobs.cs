using System;
using System.Runtime.CompilerServices;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 星球轨道 2K 双贴图后台 Burst 异步烘焙句柄（AOT 零托管 GC、完全脱离 MacroPlan 生命周期）：
    /// - 调度时一次性深拷贝宏观只读索引快照（< 50KB，< 0.05ms），即使调用方随后重建/销毁 MacroPlan 也绝不悬垂崩溃；
    /// - Stage 1（512×256）：多核 Burst 精确采样唯一真源 TerrainV6ContinuousField.EvaluatePointCore（零高斯模糊，保锐利海岸与山脊）；
    /// - Stage 2（2048×1024）：多核 Burst 双线性 + 球面 3D FBM 合成 AlbedoAndWater（sRGB）与 ReliefAndDetail（Linear）；
    /// - 严格遵守 FGR-GEN-041 防剧透硬锁：whiteTideRevealed == false 时绝不产出任何白潮像素且 whiteTidePixelCount 恒为 0。
    /// </summary>
    public sealed class TerrainV6OrbitalBakeHandle : IDisposable
    {
        public const float WorldMetersPerRad = 950f;
        public const float CoreLonSpanRad = 1.45f;
        public const float CoreLatSpanRad = 1.25f;

        public readonly int Width;
        public readonly int Height;
        public readonly int GridWidth;
        public readonly int GridHeight;
        public readonly bool WhiteTideRevealed;

        // 独立持有的 MacroPlan 快照（与外部 plan.Dispose() 完全解耦）
        private NativeArray<MacroZoneV6> _zonesCopy;
        private NativeHashMap<long, int2> _bucketRangesCopy;
        private NativeArray<int> _bucketZoneIndicesCopy;
        private NativeArray<BiomeOverrideZone> _runtimeOverridesCopy;

        // Stage 1 密网格中间通道
        private NativeArray<float> _gridHeight;
        private NativeArray<float> _gridWaterDepth;
        private NativeArray<float> _gridOcean;
        private NativeArray<float3> _gridLandRgb;
        private NativeArray<float> _gridMoisture;
        private NativeArray<float> _gridWhiteTide;

        // Stage 2 双贴图输出与逐行白潮计数
        private NativeArray<Color32> _outAlbedoAndWater;
        private NativeArray<Color32> _outReliefAndDetail;
        private NativeArray<int> _outRowWhiteTideCounts;

        private JobHandle _jobHandle;
        private bool _scheduled;
        private bool _completed;
        private bool _disposed;

        public bool IsDisposed => _disposed;
        public bool IsCompleted => !_disposed && _scheduled && (_completed || _jobHandle.IsCompleted);
        public NativeArray<Color32> OutAlbedoAndWater => _outAlbedoAndWater;
        public NativeArray<Color32> OutReliefAndDetail => _outReliefAndDetail;

        private TerrainV6OrbitalBakeHandle(int width, int height, int gridWidth, int gridHeight, bool whiteTideRevealed)
        {
            Width = width;
            Height = height;
            GridWidth = gridWidth;
            GridHeight = gridHeight;
            WhiteTideRevealed = whiteTideRevealed;
        }

        /// <summary>
        /// 在后台 Worker 线程异步调度 2K 星球双贴图烘焙（主线程开销 < 1ms）。
        /// </summary>
        public static TerrainV6OrbitalBakeHandle ScheduleAsync(
            TerrainV6MacroPlan plan,
            bool whiteTideRevealed,
            int width = 2048,
            int height = 1024)
        {
            if (plan == null || !plan.IsCreated)
            {
                return null;
            }

            int w = math.clamp(width, 32, 2048);
            int h = math.clamp(height, 16, 1024);
            int gridW = math.clamp(math.min(w, 512), 32, 512);
            int gridH = math.clamp(math.min(h, 256), 16, 256);

            var handle = new TerrainV6OrbitalBakeHandle(w, h, gridW, gridH, whiteTideRevealed);
            try
            {
                // 1. 极速拷贝 MacroPlan 只读 Native 容器快照，彻底隔离外部重建/销毁竞争
                int zoneLen = plan.Zones.IsCreated ? plan.Zones.Length : 0;
                handle._zonesCopy = new NativeArray<MacroZoneV6>(zoneLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (zoneLen > 0)
                {
                    NativeArray<MacroZoneV6>.Copy(plan.Zones, handle._zonesCopy, zoneLen);
                }

                int idxLen = plan.BucketZoneIndices.IsCreated ? plan.BucketZoneIndices.Length : 0;
                handle._bucketZoneIndicesCopy = new NativeArray<int>(idxLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (idxLen > 0)
                {
                    NativeArray<int>.Copy(plan.BucketZoneIndices, handle._bucketZoneIndicesCopy, idxLen);
                }

                int mapCount = plan.BucketRanges.IsCreated ? plan.BucketRanges.Count : 0;
                handle._bucketRangesCopy = new NativeHashMap<long, int2>(math.max(16, mapCount), Allocator.Persistent);
                if (mapCount > 0)
                {
                    using (var kva = plan.BucketRanges.GetKeyValueArrays(Allocator.Temp))
                    {
                        for (int i = 0; i < kva.Length; i++)
                        {
                            handle._bucketRangesCopy.TryAdd(kva.Keys[i], kva.Values[i]);
                        }
                    }
                }

                int ovLen = plan.RuntimeBiomeOverrides.IsCreated ? plan.RuntimeBiomeOverrides.Length : 0;
                handle._runtimeOverridesCopy = new NativeArray<BiomeOverrideZone>(ovLen, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                if (ovLen > 0)
                {
                    NativeArray<BiomeOverrideZone>.Copy(plan.RuntimeBiomeOverrides.AsArray(), handle._runtimeOverridesCopy, ovLen);
                }

                // 2. 分配 Stage 1 密网格与 Stage 2 双贴图缓冲
                int gridCount = gridW * gridH;
                handle._gridHeight = new NativeArray<float>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._gridWaterDepth = new NativeArray<float>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._gridOcean = new NativeArray<float>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._gridLandRgb = new NativeArray<float3>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._gridMoisture = new NativeArray<float>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._gridWhiteTide = new NativeArray<float>(gridCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

                int pixelCount = w * h;
                handle._outAlbedoAndWater = new NativeArray<Color32>(pixelCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._outReliefAndDetail = new NativeArray<Color32>(pixelCount, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                handle._outRowWhiteTideCounts = new NativeArray<int>(h, Allocator.Persistent, NativeArrayOptions.ClearMemory);

                TerrainV6ContinuousField.GetOceanZone(plan, out int hasOceanZone, out MacroZoneV6 oceanZone);
                bool hasWtReserve = plan.TryGetWhiteTideReserve(out int wtCx, out int wtCy, out int wtR);
                TerrainEcologyParamsBlittable eco = TerrainEcologySharedParams.Get();

                // 3. Stage 1：512×256 精确密网格采样（0 高斯模糊）
                var stage1 = new JobSampleOrbitalDenseGridV6
                {
                    Planet = plan.Planet,
                    PlanetSeed = plan.PlanetSeed,
                    HasOceanZone = hasOceanZone,
                    OceanZone = oceanZone,
                    Eco = eco,
                    GridW = gridW,
                    GridH = gridH,
                    WhiteTideRevealed = (byte)(whiteTideRevealed ? 1 : 0),
                    Zones = handle._zonesCopy,
                    BucketRanges = handle._bucketRangesCopy,
                    BucketZoneIndices = handle._bucketZoneIndicesCopy,
                    RuntimeOverrides = handle._runtimeOverridesCopy,
                    OutHeight = handle._gridHeight,
                    OutWaterDepth = handle._gridWaterDepth,
                    OutOcean = handle._gridOcean,
                    OutLandRgb = handle._gridLandRgb,
                    OutMoisture = handle._gridMoisture,
                    OutWhiteTide = handle._gridWhiteTide,
                };
                JobHandle stage1Handle = stage1.Schedule(gridH, 4);

                // 4. Stage 2：2048×1024 并行合成 AlbedoAndWater + ReliefAndDetail
                var stage2 = new JobSynthesizeOrbitalAtlasV6
                {
                    PlanetSeed = plan.PlanetSeed,
                    CoreX = plan.Planet.CoreX,
                    CoreY = plan.Planet.CoreY,
                    HasOcean = plan.Planet.HasOcean,
                    WhiteTideRevealed = (byte)(whiteTideRevealed ? 1 : 0),
                    HasWtReserve = (byte)(hasWtReserve ? 1 : 0),
                    WtCenterX = wtCx,
                    WtCenterY = wtCy,
                    WtRadiusSafe = math.max(60f, (float)wtR),
                    Width = w,
                    Height = h,
                    GridW = gridW,
                    GridH = gridH,
                    GridHeight = handle._gridHeight,
                    GridWaterDepth = handle._gridWaterDepth,
                    GridOcean = handle._gridOcean,
                    GridLandRgb = handle._gridLandRgb,
                    GridMoisture = handle._gridMoisture,
                    GridWhiteTide = handle._gridWhiteTide,
                    OutAlbedoAndWater = handle._outAlbedoAndWater,
                    OutReliefAndDetail = handle._outReliefAndDetail,
                    OutRowWhiteTideCounts = handle._outRowWhiteTideCounts,
                };
                handle._jobHandle = stage2.Schedule(h, 8, stage1Handle);
                handle._scheduled = true;

                // 立即唤醒 Worker 线程并行开算
                JobHandle.ScheduleBatchedJobs();
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        /// <summary>完成烘焙任务并汇总白潮像素数（可幂等重复调用）。</summary>
        public void Complete(out int whiteTidePixelCount)
        {
            whiteTidePixelCount = 0;
            if (_disposed || !_scheduled)
            {
                return;
            }
            if (!_completed)
            {
                _jobHandle.Complete();
                _completed = true;
            }
            if (!WhiteTideRevealed || !_outRowWhiteTideCounts.IsCreated)
            {
                return;
            }
            int total = 0;
            for (int i = 0; i < _outRowWhiteTideCounts.Length; i++)
            {
                total += _outRowWhiteTideCounts[i];
            }
            whiteTidePixelCount = total;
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

            if (_zonesCopy.IsCreated) _zonesCopy.Dispose();
            if (_bucketRangesCopy.IsCreated) _bucketRangesCopy.Dispose();
            if (_bucketZoneIndicesCopy.IsCreated) _bucketZoneIndicesCopy.Dispose();
            if (_runtimeOverridesCopy.IsCreated) _runtimeOverridesCopy.Dispose();

            if (_gridHeight.IsCreated) _gridHeight.Dispose();
            if (_gridWaterDepth.IsCreated) _gridWaterDepth.Dispose();
            if (_gridOcean.IsCreated) _gridOcean.Dispose();
            if (_gridLandRgb.IsCreated) _gridLandRgb.Dispose();
            if (_gridMoisture.IsCreated) _gridMoisture.Dispose();
            if (_gridWhiteTide.IsCreated) _gridWhiteTide.Dispose();

            if (_outAlbedoAndWater.IsCreated) _outAlbedoAndWater.Dispose();
            if (_outReliefAndDetail.IsCreated) _outReliefAndDetail.Dispose();
            if (_outRowWhiteTideCounts.IsCreated) _outRowWhiteTideCounts.Dispose();
        }
    }

    /// <summary>
    /// Stage 1 Burst Job：按行并行精确采样 512×256 连续真源地貌网格（分段批量收集空间桶 Zone，彻底去除高斯模糊）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct JobSampleOrbitalDenseGridV6 : IJobParallelFor
    {
        private const int SegmentCols = 32;

        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;
        public TerrainEcologyParamsBlittable Eco;
        public int GridW;
        public int GridH;
        public byte WhiteTideRevealed;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> OutHeight;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> OutWaterDepth;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> OutOcean;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float3> OutLandRgb;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> OutMoisture;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> OutWhiteTide;

        public void Execute(int gy)
        {
            float vGrid = (gy + 0.5f) / GridH;
            float lat = (vGrid - 0.5f) * (2.0f * TerrainV6OrbitalBakeHandle.CoreLatSpanRad);
            float wz = Planet.CoreY + lat * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;
            int rowBase = gy * GridW;

            int minWy = (int)math.floor(wz - 2.0f);
            int maxWy = (int)math.ceil(wz + 2.0f);

            var segZones = new NativeList<int>(48, Allocator.Temp);

            for (int gxStart = 0; gxStart < GridW; gxStart += SegmentCols)
            {
                int gxEnd = math.min(gxStart + SegmentCols, GridW);
                float u0 = (gxStart + 0.5f) / GridW;
                float u1 = (gxEnd - 0.5f) / GridW;
                float wx0 = Planet.CoreX + (u0 - 0.5f) * (2.0f * TerrainV6OrbitalBakeHandle.CoreLonSpanRad) * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;
                float wx1 = Planet.CoreX + (u1 - 0.5f) * (2.0f * TerrainV6OrbitalBakeHandle.CoreLonSpanRad) * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;
                int minWx = (int)math.floor(math.min(wx0, wx1) - 2.0f);
                int maxWx = (int)math.ceil(math.max(wx0, wx1) + 2.0f);

                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    minWx, minWy, maxWx, maxWy,
                    ref segZones);
                NativeArray<int> sortedArr = segZones.AsArray();

                for (int gx = gxStart; gx < gxEnd; gx++)
                {
                    float uGrid = (gx + 0.5f) / GridW;
                    float lon = (uGrid - 0.5f) * (2.0f * TerrainV6OrbitalBakeHandle.CoreLonSpanRad);
                    float wx = Planet.CoreX + lon * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;

                    float h = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet,
                        PlanetSeed,
                        HasOceanZone,
                        in OceanZone,
                        in Zones,
                        in sortedArr,
                        in RuntimeOverrides,
                        in Eco,
                        wx,
                        wz,
                        out _,
                        out _,
                        out _,
                        out _,
                        out byte biome,
                        out _,
                        out byte isOcean,
                        out float jungleW,
                        out float meadowW,
                        out _);

                    int idx = rowBase + gx;
                    float waterDepth = math.max(0.0f, TerrainV6Const.DefaultWaterLevelY - h);
                    float depthOcean = OrbitalBakeMath.SmoothStep01(-0.10f, 0.28f, TerrainV6Const.DefaultWaterLevelY - h);
                    float oceanW = isOcean != 0 ? 1.0f : depthOcean;

                    // FGR-GEN-041 防剧透硬锁：基础生态底色永不混入白潮色，白潮标志严格受 WhiteTideRevealed 门控
                    float wtFlag = 0.0f;
                    if (biome == BiomeIdV6.WhiteTideBeachhead)
                    {
                        wtFlag = WhiteTideRevealed != 0 ? 1.0f : 0.0f;
                        biome = Planet.FringeBiomeId;
                    }

                    float3 baseBio = OrbitalBakeMath.ResolveBiomeOrbitalColor(biome, h, jungleW, meadowW);
                    float moisture = math.saturate(jungleW * 0.92f + meadowW * 0.62f + math.saturate(waterDepth * 0.5f) * 0.35f + (1.0f - oceanW) * 0.18f);

                    OutHeight[idx] = h;
                    OutWaterDepth[idx] = waterDepth;
                    OutOcean[idx] = oceanW;
                    OutLandRgb[idx] = baseBio;
                    OutMoisture[idx] = moisture;
                    OutWhiteTide[idx] = wtFlag;
                }
            }

            segZones.Dispose();
        }
    }

    /// <summary>
    /// Stage 2 Burst Job：按行并行合成 2048×1024 高清 AlbedoAndWater + ReliefAndDetail 双贴图（无模糊、锐利岸线与大陆架浅滩）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    internal struct JobSynthesizeOrbitalAtlasV6 : IJobParallelFor
    {
        public uint PlanetSeed;
        public int CoreX;
        public int CoreY;
        public byte HasOcean;
        public byte WhiteTideRevealed;
        public byte HasWtReserve;
        public int WtCenterX;
        public int WtCenterY;
        public float WtRadiusSafe;

        public int Width;
        public int Height;
        public int GridW;
        public int GridH;

        [ReadOnly] public NativeArray<float> GridHeight;
        [ReadOnly] public NativeArray<float> GridWaterDepth;
        [ReadOnly] public NativeArray<float> GridOcean;
        [ReadOnly] public NativeArray<float3> GridLandRgb;
        [ReadOnly] public NativeArray<float> GridMoisture;
        [ReadOnly] public NativeArray<float> GridWhiteTide;

        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<Color32> OutAlbedoAndWater;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<Color32> OutReliefAndDetail;
        [WriteOnly] public NativeArray<int> OutRowWhiteTideCounts;

        public void Execute(int py)
        {
            float v = (py + 0.5f) / Height;
            float lat = (v - 0.5f) * math.PI;
            float absLat = math.abs(lat);
            float cosLat = math.cos(lat);
            float sinLat = math.sin(lat);
            float wz = CoreY + lat * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;
            int rowBase = py * Width;
            int rowWtCount = 0;

            float invLonSpan2 = 1.0f / (2.0f * TerrainV6OrbitalBakeHandle.CoreLonSpanRad);
            float invLatSpan2 = 1.0f / (2.0f * TerrainV6OrbitalBakeHandle.CoreLatSpanRad);
            float vCore = lat * invLatSpan2 + 0.5f;
            float edgeV = 1.0f - OrbitalBakeMath.SmoothStep01(0.37f, 0.50f, math.abs(vCore - 0.5f));

            uint seed = PlanetSeed;
            float seaThresh = HasOcean != 0 ? 0.485f : 0.14f;

            for (int px = 0; px < Width; px++)
            {
                float u = (px + 0.5f) / Width;
                float lon = (u - 0.5f) * (math.PI * 2.0f);
                float wx = CoreX + lon * TerrainV6OrbitalBakeHandle.WorldMetersPerRad;

                // 无接缝 3D 球面单位方向
                math.sincos(lon, out float sinLon, out float cosLon);
                float sx = cosLat * sinLon;
                float sy = cosLat * cosLon;
                float sz = sinLat;

                float contN = OrbitalBakeMath.EvalSphereFbm(sx, sy, sz, seed);
                float detailN = OrbitalBakeMath.EvalSphereDetail(sx, sy, sz, seed ^ 0x51A7u);
                float ridgeN = OrbitalBakeMath.EvalSphereRidge(sx, sy, sz, seed ^ 0x3C6Eu);
                float coastWarpU = (OrbitalBakeMath.EvalSphereDetail(sx + 1.3f, sy - 0.7f, sz + 0.9f, seed ^ 0x9E37u) - 0.5f) * 0.0085f;
                float coastWarpV = (OrbitalBakeMath.EvalSphereDetail(sx - 0.8f, sy + 1.4f, sz - 0.6f, seed ^ 0x7F4Au) - 0.5f) * 0.0085f;

                // ── 远半球高精度卫星行星底色与连续高程/浅海大陆架（对标 Blue Marble 湛蓝海洋与明亮陆地） ──
                float farSeaDist = seaThresh - contN;
                float farDeepT = math.saturate(farSeaDist / math.max(0.06f, seaThresh));
                // 近海浅滩渐变：0=深海，1=紧贴海岸的浅海碧蓝大陆架
                float farShallowShelf = math.saturate(1.0f - OrbitalBakeMath.SmoothStep01(0.006f, 0.110f, farSeaDist))
                                      * (1.0f - OrbitalBakeMath.SmoothStep01(-0.018f, 0.010f, -farSeaDist));
                float3 farDeepCol = new float3(0.022f, 0.125f, 0.345f);
                float3 farMidCol = new float3(0.048f, 0.275f, 0.565f);
                float3 farShallowCol = new float3(0.110f, 0.545f, 0.700f);
                float3 farOceanCol = math.lerp(farMidCol, farDeepCol, farDeepT);
                farOceanCol = math.lerp(farOceanCol, farShallowCol, farShallowShelf * 0.82f);

                float landElevRaw = math.saturate((contN - seaThresh) / math.max(0.08f, 1.0f - seaThresh));
                float mountainRange = math.saturate(ridgeN * (0.45f + 0.95f * landElevRaw));
                float farElevNorm = math.saturate(0.22f + landElevRaw * 0.48f + mountainRange * 0.30f);

                // 纬度气候带：赤道雨林 -> 温带绿原 -> 副热带暖金荒漠高原 -> 高寒岩脊雪峰
                float tropicalMask = 1.0f - OrbitalBakeMath.SmoothStep01(0.18f, 0.52f, absLat);
                float aridBand = math.saturate(1.0f - math.abs(absLat - 0.42f) * 2.55f) * (0.35f + 0.65f * detailN);
                float farMoisture = math.saturate(tropicalMask * 0.85f + (1.0f - aridBand) * 0.45f - landElevRaw * 0.25f);

                float3 deepForest = new float3(0.175f, 0.345f, 0.165f);
                float3 lushForest = new float3(0.245f, 0.425f, 0.205f);
                float3 prairie = new float3(0.435f, 0.505f, 0.275f);
                float3 savanna = new float3(0.605f, 0.520f, 0.325f);
                float3 desert = new float3(0.715f, 0.565f, 0.375f);
                float3 rockPeak = new float3(0.485f, 0.475f, 0.485f);
                float3 alpineSnow = new float3(0.93f, 0.96f, 0.99f);

                float3 farLandCol = math.lerp(lushForest, prairie, math.saturate(detailN * 1.15f));
                farLandCol = math.lerp(farLandCol, deepForest, tropicalMask * (0.45f + 0.35f * (1.0f - detailN)));
                farLandCol = math.lerp(farLandCol, savanna, aridBand * 0.48f);
                farLandCol = math.lerp(farLandCol, desert, OrbitalBakeMath.SmoothStep01(0.36f, 0.78f, aridBand) * 0.78f);

                float farRockT = OrbitalBakeMath.SmoothStep01(0.56f, 0.84f, farElevNorm);
                farLandCol = math.lerp(farLandCol, rockPeak, farRockT * 0.82f);
                float farSnowT = OrbitalBakeMath.SmoothStep01(0.76f, 0.94f, farElevNorm);
                farLandCol = math.lerp(farLandCol, alpineSnow, farSnowT * 0.92f);

                // 锐利而不锯齿的海岸过渡
                float farLandMask = OrbitalBakeMath.SmoothStep01(seaThresh - 0.014f, seaThresh + 0.014f, contN);
                float farCoastalSand = OrbitalBakeMath.SmoothStep01(seaThresh - 0.005f, seaThresh + 0.008f, contN)
                                     * (1.0f - OrbitalBakeMath.SmoothStep01(seaThresh + 0.008f, seaThresh + 0.032f, contN));
                farLandCol = math.lerp(farLandCol, new float3(0.60f, 0.55f, 0.41f), farCoastalSand * 0.38f);

                float3 farCol = math.lerp(farOceanCol, farLandCol, farLandMask);
                float farWaterMask = 1.0f - farLandMask;
                float farHeight01 = math.lerp(0.05f + 0.16f * (1.0f - farDeepT), farElevNorm, farLandMask);
                float farShelf01 = farShallowShelf * farWaterMask;
                float farCityMask = (1.0f - farWaterMask) * (1.0f - farRockT) * (1.0f - aridBand * 0.7f) * (1.0f - OrbitalBakeMath.SmoothStep01(0.95f, 1.25f, absLat));

                // ── 叠加核心可玩大陆 512×256 精确无模糊真源 ──
                float uCore = lon * invLonSpan2 + 0.5f;
                float edgeU = 1.0f - OrbitalBakeMath.SmoothStep01(0.37f, 0.50f, math.abs(uCore - 0.5f));
                float coreWeight = edgeU * edgeV;

                float3 finalCol = farCol;
                float waterMask = farWaterMask;
                float elev01 = farHeight01;
                float shelf01 = farShelf01;
                float moisture01 = farMoisture;
                float cityOrWtMask = farCityMask * 0.55f;

                if (coreWeight > 0.002f)
                {
                    float uSample = math.saturate(uCore + coastWarpU);
                    float vSample = math.saturate(vCore + coastWarpV);
                    OrbitalBakeMath.SampleBilinearGrid(
                        in GridHeight, in GridWaterDepth, in GridOcean,
                        in GridLandRgb, in GridMoisture, in GridWhiteTide,
                        GridW, GridH, uSample, vSample,
                        out float sHeight, out float sWaterDepth, out float sOcean,
                        out float3 sLandCol, out float sMoisture, out float sWhiteTide);

                    // 高频微地貌起伏（无模糊，保持锐利山谷河道与生态界）
                    float microTone = math.lerp(0.87f, 1.13f, detailN);
                    float3 coreLandCol = math.saturate(sLandCol * microTone);

                    // 清晰河道与湖溪
                    float rivT = OrbitalBakeMath.SmoothStep01(0.02f, 0.20f, sWaterDepth);
                    coreLandCol = math.lerp(coreLandCol, new float3(0.11f, 0.40f, 0.54f), rivT * 0.84f);

                    // 山脊裸岩与高山雪顶
                    float rockT = OrbitalBakeMath.SmoothStep01(10.5f, 19.0f, sHeight + (ridgeN - 0.5f) * 2.8f);
                    coreLandCol = math.lerp(coreLandCol, new float3(0.41f, 0.42f, 0.45f), rockT * 0.78f);

                    float snowT = OrbitalBakeMath.SmoothStep01(17.5f, 25.0f, sHeight + (detailN - 0.5f) * 1.8f);
                    coreLandCol = math.lerp(coreLandCol, new float3(0.92f, 0.95f, 0.98f), snowT * 0.93f);

                    // 锐利海岸线 + 仅在外海海岸线生成自然大陆架浅滩（内陆湖泊不画 1px 刺眼青色描边）
                    float oceanSignal = math.max(sOcean, OrbitalBakeMath.SmoothStep01(0.12f, 0.38f, sWaterDepth)) + (detailN - 0.5f) * 0.06f;
                    float waterBlend = OrbitalBakeMath.SmoothStep01(0.42f, 0.58f, oceanSignal);
                    float dT = math.saturate(math.max(sWaterDepth * 0.22f, OrbitalBakeMath.SmoothStep01(0.52f, 0.95f, oceanSignal) * 0.88f));
                    float openOceanMask = OrbitalBakeMath.SmoothStep01(0.35f, 0.85f, sOcean);
                    float coreShelf = waterBlend * openOceanMask * (1.0f - OrbitalBakeMath.SmoothStep01(0.10f, 0.72f, dT));

                    float3 coreOceanCol = math.lerp(new float3(0.055f, 0.275f, 0.545f), new float3(0.022f, 0.125f, 0.345f), dT);
                    coreOceanCol = math.lerp(coreOceanCol, new float3(0.115f, 0.545f, 0.695f), coreShelf * 0.82f);

                    // 紧贴水线的细腻沙岸
                    float shoreBelt = OrbitalBakeMath.SmoothStep01(0.32f, 0.46f, oceanSignal) * (1.0f - OrbitalBakeMath.SmoothStep01(0.46f, 0.60f, oceanSignal));
                    coreLandCol = math.lerp(coreLandCol, new float3(0.60f, 0.56f, 0.42f), shoreBelt * 0.38f);

                    float3 coreCol = math.lerp(coreLandCol, coreOceanCol, waterBlend);
                    float coreWater = math.max(waterBlend, rivT * 0.78f);

                    // 归一化连续高程（供 Shader 有限差分山脉浮雕法线：0.22=海平面，0.22..1.0=山地高峰）
                    float coreElevLand = math.saturate(0.22f + math.max(0.0f, sHeight - TerrainV6Const.DefaultWaterLevelY) * (0.76f / 26.0f));
                    float coreElevSea = math.saturate(0.22f - math.min(0.20f, sWaterDepth * 0.04f));
                    float coreElev = math.lerp(coreElevLand, coreElevSea, waterBlend);
                    float coreCity = (1.0f - coreWater) * (1.0f - rockT) * 0.75f;

                    // FGR-GEN-041 防剧透硬锁：仅 WhiteTideRevealed != 0 才显色白潮并累加像素数
                    if (WhiteTideRevealed != 0)
                    {
                        float wtMask = OrbitalBakeMath.SmoothStep01(0.22f, 0.62f, sWhiteTide);
                        if (HasWtReserve != 0)
                        {
                            float dx = wx - WtCenterX;
                            float dz = wz - WtCenterY;
                            float dist = math.sqrt(dx * dx + dz * dz);
                            float noiseR = WtRadiusSafe * (0.86f + 0.28f * detailN);
                            float resMask = 1.0f - OrbitalBakeMath.SmoothStep01(noiseR * 0.82f, noiseR * 1.04f, dist);
                            wtMask = math.max(wtMask, resMask);
                        }
                        if (wtMask > 0.12f && coreWeight > 0.15f)
                        {
                            float3 wtFrost = math.lerp(new float3(0.24f, 0.28f, 0.34f), new float3(0.87f, 0.92f, 0.98f), 0.58f + 0.36f * detailN);
                            coreCol = math.lerp(coreCol, wtFrost, wtMask * 0.92f);
                            coreWater = math.lerp(coreWater, 0.15f, wtMask);
                            coreCity = math.max(coreCity, wtMask);
                            rowWtCount++;
                        }
                    }

                    finalCol = math.lerp(farCol, coreCol, coreWeight);
                    waterMask = math.lerp(farWaterMask, coreWater, coreWeight);
                    elev01 = math.lerp(farHeight01, coreElev, coreWeight);
                    shelf01 = math.lerp(farShelf01, coreShelf, coreWeight);
                    moisture01 = math.lerp(farMoisture, sMoisture, coreWeight);
                    cityOrWtMask = math.lerp(farCityMask * 0.55f, coreCity, coreWeight);
                }

                // 极地冰盖（南北极高纬自然雪白冰原）
                float polarLine = 1.18f + (detailN - 0.5f) * 0.15f;
                float polarT = OrbitalBakeMath.SmoothStep01(polarLine, polarLine + 0.19f, absLat);
                if (polarT > 0.01f)
                {
                    finalCol = math.lerp(finalCol, new float3(0.90f, 0.94f, 0.98f), polarT * 0.94f);
                    waterMask = math.lerp(waterMask, 0.45f, polarT);
                    shelf01 *= (1.0f - polarT);
                    elev01 = math.lerp(elev01, 0.42f + detailN * 0.12f, polarT * 0.65f);
                }

                int outIdx = rowBase + px;
                OutAlbedoAndWater[outIdx] = new Color32(
                    OrbitalBakeMath.ToByte(finalCol.x),
                    OrbitalBakeMath.ToByte(finalCol.y),
                    OrbitalBakeMath.ToByte(finalCol.z),
                    OrbitalBakeMath.ToByte(waterMask));

                OutReliefAndDetail[outIdx] = new Color32(
                    OrbitalBakeMath.ToByte(elev01),
                    OrbitalBakeMath.ToByte(shelf01),
                    OrbitalBakeMath.ToByte(moisture01),
                    OrbitalBakeMath.ToByte(cityOrWtMask));
            }

            OutRowWhiteTideCounts[py] = WhiteTideRevealed != 0 ? rowWtCount : 0;
        }
    }

    internal static class OrbitalBakeMath
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static byte ToByte(float v)
        {
            return (byte)math.clamp((int)math.round(math.saturate(v) * 255.0f), 0, 255);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float SmoothStep01(float edge0, float edge1, float x)
        {
            float t = math.saturate((x - edge0) / math.max(1e-4f, edge1 - edge0));
            return t * t * (3.0f - 2.0f * t);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void SampleBilinearGrid(
            in NativeArray<float> heights,
            in NativeArray<float> waterDepths,
            in NativeArray<float> oceans,
            in NativeArray<float3> landRgb,
            in NativeArray<float> moistures,
            in NativeArray<float> whiteTides,
            int gridW,
            int gridH,
            float u,
            float v,
            out float outH,
            out float outWaterDepth,
            out float outOcean,
            out float3 outLandRgb,
            out float outMoisture,
            out float outWhiteTide)
        {
            float fx = math.clamp(u * gridW - 0.5f, 0.0f, gridW - 1.0001f);
            float fy = math.clamp(v * gridH - 0.5f, 0.0f, gridH - 1.0001f);
            int x0 = (int)math.floor(fx);
            int y0 = (int)math.floor(fy);
            int x1 = math.min(x0 + 1, gridW - 1);
            int y1 = math.min(y0 + 1, gridH - 1);
            float tx = fx - x0;
            float ty = fy - y0;

            int i00 = y0 * gridW + x0;
            int i10 = y0 * gridW + x1;
            int i01 = y1 * gridW + x0;
            int i11 = y1 * gridW + x1;

            outH = Bilerp(in heights, i00, i10, i01, i11, tx, ty);
            outWaterDepth = Bilerp(in waterDepths, i00, i10, i01, i11, tx, ty);
            outOcean = Bilerp(in oceans, i00, i10, i01, i11, tx, ty);
            outMoisture = Bilerp(in moistures, i00, i10, i01, i11, tx, ty);
            outWhiteTide = Bilerp(in whiteTides, i00, i10, i01, i11, tx, ty);

            float3 c0 = math.lerp(landRgb[i00], landRgb[i10], tx);
            float3 c1 = math.lerp(landRgb[i01], landRgb[i11], tx);
            outLandRgb = math.lerp(c0, c1, ty);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Bilerp(in NativeArray<float> arr, int i00, int i10, int i01, int i11, float tx, float ty)
        {
            return math.lerp(math.lerp(arr[i00], arr[i10], tx), math.lerp(arr[i01], arr[i11], tx), ty);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float3 ResolveBiomeOrbitalColor(byte biomeId, float heightY, float jungleW, float meadowW)
        {
            float3 baseCol;
            switch (biomeId)
            {
                case BiomeIdV6.ReturnValley:
                case BiomeIdV6.TemperateValley:
                    baseCol = new float3(0.40f, 0.53f, 0.24f);
                    break;
                case BiomeIdV6.OvergrownJungle:
                    baseCol = new float3(0.19f, 0.37f, 0.17f);
                    break;
                case BiomeIdV6.ShatteredCity:
                    baseCol = new float3(0.52f, 0.50f, 0.48f);
                    break;
                case BiomeIdV6.FoundryOutpost:
                    baseCol = new float3(0.49f, 0.35f, 0.24f);
                    break;
                case BiomeIdV6.SedimentLake:
                    baseCol = new float3(0.64f, 0.66f, 0.50f);
                    break;
                case BiomeIdV6.HeatDeathDatacity:
                    baseCol = new float3(0.28f, 0.25f, 0.24f);
                    break;
                case BiomeIdV6.WastelandFringe:
                    baseCol = new float3(0.65f, 0.55f, 0.37f);
                    break;
                case BiomeIdV6.OceanShelf:
                    baseCol = new float3(0.64f, 0.58f, 0.43f);
                    break;
                case BiomeIdV6.PolarIcefield:
                    baseCol = new float3(0.86f, 0.92f, 0.97f);
                    break;
                case BiomeIdV6.RedRockDesert:
                    baseCol = new float3(0.72f, 0.42f, 0.26f);
                    break;
                default:
                    baseCol = new float3(0.54f, 0.49f, 0.36f);
                    break;
            }

            // 融合连续森林与草原权重，使卫星视角下林带/河谷过渡明亮自然
            if (jungleW > 0.01f)
            {
                baseCol = math.lerp(baseCol, new float3(0.18f, 0.36f, 0.16f), math.saturate(jungleW) * 0.62f);
            }
            if (meadowW > 0.01f)
            {
                baseCol = math.lerp(baseCol, new float3(0.38f, 0.52f, 0.24f), math.saturate(meadowW) * 0.44f);
            }

            float shade = math.lerp(0.88f, 1.12f, math.saturate((heightY + 2.0f) / 14.0f));
            return math.saturate(baseCol * shade);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvalSphereFbm(float x, float y, float z, uint seed)
        {
            float v = ValueNoise3(x * 2.1f, y * 2.1f, z * 2.1f, seed) * 0.54f;
            v += ValueNoise3(x * 4.4f + 5.1f, y * 4.4f - 3.7f, z * 4.4f + 2.3f, seed + 31u) * 0.27f;
            v += ValueNoise3(x * 9.2f - 4.3f, y * 9.2f + 7.1f, z * 9.2f - 6.2f, seed + 67u) * 0.13f;
            v += ValueNoise3(x * 18.5f + 2.9f, y * 18.5f - 8.4f, z * 18.5f + 4.7f, seed + 131u) * 0.06f;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvalSphereDetail(float x, float y, float z, uint seed)
        {
            float v = ValueNoise3(x * 6.5f + 1.9f, y * 6.5f - 2.4f, z * 6.5f + 3.1f, seed) * 0.62f;
            v += ValueNoise3(x * 15.0f - 7.2f, y * 15.0f + 4.8f, z * 15.0f - 1.5f, seed + 101u) * 0.38f;
            return v;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float EvalSphereRidge(float x, float y, float z, uint seed)
        {
            float n1 = 1.0f - math.abs(ValueNoise3(x * 5.2f - 2.1f, y * 5.2f + 3.4f, z * 5.2f - 1.7f, seed) * 2.0f - 1.0f);
            float n2 = 1.0f - math.abs(ValueNoise3(x * 11.4f + 6.3f, y * 11.4f - 4.9f, z * 11.4f + 5.1f, seed + 53u) * 2.0f - 1.0f);
            return math.saturate(n1 * n1 * 0.64f + n2 * n2 * 0.36f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float ValueNoise3(float x, float y, float z, uint seed)
        {
            int ix = (int)math.floor(x);
            int iy = (int)math.floor(y);
            int iz = (int)math.floor(z);
            float fx = x - ix;
            float fy = y - iy;
            float fz = z - iz;
            float ux = fx * fx * (3.0f - 2.0f * fx);
            float uy = fy * fy * (3.0f - 2.0f * fy);
            float uz = fz * fz * (3.0f - 2.0f * fz);

            float c000 = Hash3(ix, iy, iz, seed);
            float c100 = Hash3(ix + 1, iy, iz, seed);
            float c010 = Hash3(ix, iy + 1, iz, seed);
            float c110 = Hash3(ix + 1, iy + 1, iz, seed);
            float c001 = Hash3(ix, iy, iz + 1, seed);
            float c101 = Hash3(ix + 1, iy, iz + 1, seed);
            float c011 = Hash3(ix, iy + 1, iz + 1, seed);
            float c111 = Hash3(ix + 1, iy + 1, iz + 1, seed);

            float x00 = math.lerp(c000, c100, ux);
            float x10 = math.lerp(c010, c110, ux);
            float x01 = math.lerp(c001, c101, ux);
            float x11 = math.lerp(c011, c111, ux);
            return math.lerp(math.lerp(x00, x10, uy), math.lerp(x01, x11, uy), uz);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Hash3(int x, int y, int z, uint seed)
        {
            unchecked
            {
                uint h = (uint)x * 374761393u + (uint)y * 668265263u + (uint)z * 1597334677u + seed * 1442695041u;
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0x00FFFFFFu) * (1.0f / 16777215.0f);
            }
        }
    }
}
