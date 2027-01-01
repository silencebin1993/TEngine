using System;
using System.Runtime.InteropServices;
using BinGames.Sim.TerrainEcologyKit;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace BinGames.Sim.TerrainGenV6
{
    public enum TerrainV6LodLevel : byte
    {
        Lod0_Full32 = 0,   // 32x32 格 -> 2048 三角面
        Lod1_Half16 = 1,   // 16x16 格 -> 512 三角面
        Lod2_Coarse8 = 2,  // 8x8 格   -> 128 三角面
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TerrainV6Vertex
    {
        public float3 Position;
        public float3 Normal;
        public float4 Tangent;
        public float3 Uv;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TerrainV6WaterVertex
    {
        public float3 Position;
        public float3 Normal;
        public float4 Tangent;
        public Color32 Color;
        public float2 Uv;
    }

    /// <summary>
    /// Burst 3 级 Chunk LOD 兼容地表网格构建（保留供旧 34×34 Halo 路径使用）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildTerrainMeshV6Halo : IJob
    {
        public int GridDim; // 32 (LOD0), 16 (LOD1), 8 (LOD2)
        public float TierStepMeters;
        public int ControlSlice;
        public int ChunkX;
        public int ChunkY;

        [ReadOnly] public NativeArray<byte> TerrainCode34;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic34;
        [ReadOnly] public NativeArray<TerrainStampV6> Stamps;
        [WriteOnly] public NativeArray<TerrainV6Vertex> OutVerts;
        [WriteOnly] public NativeArray<uint> OutIndices;

        private static bool IsHighObstacleCode(byte code) =>
            code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall;

        private static bool IsLiquidCode(byte code) =>
            code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.AcidMarsh;

        private static float Hash2D(int x, int y)
        {
            uint h = (uint)(x * 374761393 + y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h = h ^ (h >> 16);
            return (h & 0x00FFFFFFu) / 16777215.0f;
        }

        private static float WorldValueNoise(float x, float z)
        {
            int ix = (int)math.floor(x);
            int iz = (int)math.floor(z);
            float fx = x - ix;
            float fz = z - iz;
            float ux = fx * fx * (3f - 2f * fx);
            float uz = fz * fz * (3f - 2f * fz);
            float a = Hash2D(ix, iz);
            float b = Hash2D(ix + 1, iz);
            float c = Hash2D(ix, iz + 1);
            float d = Hash2D(ix + 1, iz + 1);
            return math.lerp(math.lerp(a, b, ux), math.lerp(c, d, ux), uz);
        }

        public void Execute()
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.ControlSize; // 34
            int step = CS / GridDim;
            int vDim = GridDim + 1;
            int extDim = vDim + 2;

            var rawHeights = new NativeArray<float>(extDim * extDim, Allocator.Temp);
            var smoothWaterFlags = new NativeArray<byte>(extDim * extDim, Allocator.Temp);
            var clampCliffFootFlags = new NativeArray<byte>(extDim * extDim, Allocator.Temp);

            for (int ey = 0; ey < extDim; ey++)
            {
                int vy = ey - 1;
                int baseGy = vy * step;
                for (int ex = 0; ex < extDim; ex++)
                {
                    int vx = ex - 1;
                    int baseGx = vx * step;

                    float sumAll = 0f;
                    float flatSum = 0f;
                    float flatMax = -32f;
                    int cntAll = 0;
                    int flatCnt = 0;
                    int cliffCnt = 0;
                    int liquidCnt = 0;

                    for (int dy = -1; dy <= 0; dy++)
                    {
                        int hy = math.clamp(baseGy + dy + 1, 0, Halo - 1);
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int hx = math.clamp(baseGx + dx + 1, 0, Halo - 1);
                            int hIdx = hy * Halo + hx;
                            byte code = TerrainCode34[hIdx];
                            float ch = TerrainV6Height.DecodeCellHeight(code, Semantic34[hIdx].HeightTierAndRelief, TierStepMeters);
                            sumAll += ch;
                            cntAll++;

                            if (IsHighObstacleCode(code)) cliffCnt++;
                            else if (IsLiquidCode(code)) liquidCnt++;
                            else
                            {
                                flatSum += ch;
                                if (ch > flatMax) flatMax = ch;
                                flatCnt++;
                            }
                        }
                    }

                    int eIdx = ey * extDim + ex;
                    float vertexH = cntAll > 0 ? (sumAll / cntAll) : 0f;
                    if (cliffCnt > 0 && flatCnt > 0)
                    {
                        float flatRef = flatSum / flatCnt;
                        vertexH = math.min(flatRef + 0.22f, flatMax + 0.25f);
                        clampCliffFootFlags[eIdx] = 1;
                    }
                    else if (cliffCnt == 0 && liquidCnt > 0)
                    {
                        smoothWaterFlags[eIdx] = 1;
                    }
                    rawHeights[eIdx] = vertexH;
                }
            }

            float cellWorldSpan = step;
            float invDim = 1.0f / GridDim;
            float worldBaseX = ChunkX * (float)CS;
            float worldBaseZ = ChunkY * (float)CS;

            var heights = new NativeArray<float>(vDim * vDim, Allocator.Temp);
            for (int vy = 0; vy < vDim; vy++)
            {
                int ey = vy + 1;
                float wz = worldBaseZ + vy * cellWorldSpan;
                for (int vx = 0; vx < vDim; vx++)
                {
                    int ex = vx + 1;
                    int eIdx = ey * extDim + ex;
                    float h = rawHeights[eIdx];

                    if (clampCliffFootFlags[eIdx] == 0 && (smoothWaterFlags[eIdx] != 0 || h < -0.02f))
                    {
                        bool allowSmooth = true;
                        float wSum = 0f;
                        float wTotal = 0f;
                        for (int oy = -1; oy <= 1; oy++)
                        {
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                int nIdx = (ey + oy) * extDim + (ex + ox);
                                if (clampCliffFootFlags[nIdx] != 0) allowSmooth = false;
                                float w = (ox == 0 && oy == 0) ? 4f : ((ox == 0 || oy == 0) ? 2f : 1f);
                                wSum += rawHeights[nIdx] * w;
                                wTotal += w;
                            }
                        }

                        if (allowSmooth && wTotal > 0f) h = math.lerp(h, wSum / wTotal, 0.72f);

                        if (h < -0.02f)
                        {
                            float wx = worldBaseX + vx * cellWorldSpan;
                            float nLow = WorldValueNoise(wx * 0.22f, wz * 0.22f) - 0.5f;
                            float nMid = WorldValueNoise(wx * 0.53f + 17.3f, wz * 0.53f - 9.1f) - 0.5f;
                            float organic = nLow * 0.34f + nMid * 0.14f;
                            float bankBlend = math.saturate((-h - 0.02f) / 0.28f);
                            h += organic * bankBlend;
                            if (h > -0.005f) h = -0.005f;
                        }
                    }

                    if (Stamps.Length > 0)
                    {
                        float wx = worldBaseX + vx * cellWorldSpan;
                        for (int si = 0; si < Stamps.Length; si++) h = Stamps[si].EvaluateHeight(wx, wz, h);
                    }

                    heights[vy * vDim + vx] = h;
                }
            }

            rawHeights.Dispose();
            smoothWaterFlags.Dispose();
            clampCliffFootFlags.Dispose();

            for (int vy = 0; vy < vDim; vy++)
            {
                for (int vx = 0; vx < vDim; vx++)
                {
                    int vIdx = vy * vDim + vx;
                    float hL = heights[vy * vDim + math.max(0, vx - 1)];
                    float hR = heights[vy * vDim + math.min(vDim - 1, vx + 1)];
                    float hD = heights[math.max(0, vy - 1) * vDim + vx];
                    float hU = heights[math.min(vDim - 1, vy + 1) * vDim + vx];

                    float spanX = (vx == 0 || vx == vDim - 1) ? cellWorldSpan : cellWorldSpan * 2.0f;
                    float spanZ = (vy == 0 || vy == vDim - 1) ? cellWorldSpan : cellWorldSpan * 2.0f;
                    float3 normal = math.normalize(new float3((hL - hR) / spanX, 1.0f, (hD - hU) / spanZ));

                    OutVerts[vIdx] = new TerrainV6Vertex
                    {
                        Position = new float3(vx * cellWorldSpan, heights[vIdx], vy * cellWorldSpan),
                        Normal = normal,
                        Tangent = new float4(1f, 0f, 0f, 1f),
                        Uv = new float3(vx * invDim, vy * invDim, ControlSlice),
                    };
                }
            }

            EmitAdaptiveIndices(heights, GridDim, vDim, OutIndices);
            heights.Dispose();
        }

        internal static void EmitAdaptiveIndices(NativeArray<float> heights, int gridDim, int vDim, NativeArray<uint> outIndices)
        {
            int write = 0;
            for (int gy = 0; gy < gridDim; gy++)
            {
                for (int gx = 0; gx < gridDim; gx++)
                {
                    uint v00 = (uint)(gy * vDim + gx);
                    uint v10 = v00 + 1;
                    uint v01 = (uint)((gy + 1) * vDim + gx);
                    uint v11 = v01 + 1;

                    float d01 = math.abs(heights[(int)v00] - heights[(int)v11]);
                    float d10 = math.abs(heights[(int)v10] - heights[(int)v01]);

                    if (d10 < d01 - 1e-3f)
                    {
                        outIndices[write++] = v00;
                        outIndices[write++] = v01;
                        outIndices[write++] = v10;
                        outIndices[write++] = v10;
                        outIndices[write++] = v01;
                        outIndices[write++] = v11;
                    }
                    else
                    {
                        outIndices[write++] = v00;
                        outIndices[write++] = v01;
                        outIndices[write++] = v11;
                        outIndices[write++] = v00;
                        outIndices[write++] = v11;
                        outIndices[write++] = v10;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Burst 连续无极自然地表网格构建（0 托管 GC、0 MeshCollider、0 块间裂隙）：
    /// - 生产模式（UseContinuousField=1）：直接采样 TerrainV6ContinuousField（FastNoiseLite + 解析水力侵蚀 + 弯曲道路 + 连续湖盆），
    ///   在 extDim=(GridDim+3) 外扩 1 环上精确求值顶点高程与平滑中心差分法线，跨 Chunk 公共边高度差与法线差严格为 0；
    /// - 合成兼容模式（UseContinuousField=0）：保留 36×36 Halo 解码路径，保障纯合成单元测试零回归；
    /// - 保持精确 LOD 三角面预算：LOD0=2048 / LOD1=512 / LOD2=128。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildTerrainMeshV6Continuous : IJob
    {
        public int GridDim; // 32 (LOD0), 16 (LOD1), 8 (LOD2)
        public float TierStepMeters;
        public float WaterLevelY;
        public int ControlSlice;
        public int ChunkX;
        public int ChunkY;

        public byte UseContinuousField;
        public PlanetGenConfigBlittable Planet;
        public uint PlanetSeed;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        [ReadOnly] public NativeArray<byte> TerrainCode36;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic36;
        [ReadOnly] public NativeArray<TerrainStampV6> Stamps;
        [WriteOnly] public NativeArray<TerrainV6Vertex> OutVerts;
        [WriteOnly] public NativeArray<uint> OutIndices;

        private const byte KindFlat = 0;
        private const byte KindCliffFoot = 1;
        private const byte KindShoreShoulder = 2;
        private const byte KindPureCliff = 3;
        private const byte KindPureWater = 4;

        private static bool IsHighObstacleCode(byte code) =>
            code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall;

        private static bool IsWaterBedCode(byte code) =>
            code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater;

        private static float Hash2D(int x, int y)
        {
            uint h = (uint)(x * 374761393 + y * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h = h ^ (h >> 16);
            return (h & 0x00FFFFFFu) / 16777215.0f;
        }

        private static float WorldValueNoise(float x, float z)
        {
            int ix = (int)math.floor(x);
            int iz = (int)math.floor(z);
            float fx = x - ix;
            float fz = z - iz;
            float ux = fx * fx * (3f - 2f * fx);
            float uz = fz * fz * (3f - 2f * fz);
            float a = Hash2D(ix, iz);
            float b = Hash2D(ix + 1, iz);
            float c = Hash2D(ix, iz + 1);
            float d = Hash2D(ix + 1, iz + 1);
            return math.lerp(math.lerp(a, b, ux), math.lerp(c, d, ux), uz);
        }

        public void Execute()
        {
            if (UseContinuousField != 0)
            {
                ExecuteContinuousField();
                return;
            }
            ExecuteLegacyHaloFallback();
        }

        private void ExecuteContinuousField()
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;     // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            int step = CS / GridDim;
            int vDim = GridDim + 1;
            int extDim = vDim + 2; // 外扩 1 环 (-1..GridDim+1)，使边界顶点法线与邻块严格一致

            float cellWorldSpan = step;
            float invDim = 1.0f / GridDim;
            float worldBaseX = ChunkX * (float)CS;
            float worldBaseZ = ChunkY * (float)CS;

            int minWx = ChunkX * CS - step - 2;
            int minWy = ChunkY * CS - step - 2;
            int maxWx = ChunkX * CS + CS + step + 2;
            int maxWy = ChunkY * CS + CS + step + 2;

            var localZones = new NativeList<int>(32, Allocator.Temp);
            TerrainV6ContinuousField.CollectRegionZonesSorted(
                in Zones, in BucketRanges, in BucketZoneIndices,
                minWx, minWy, maxWx, maxWy, ref localZones);
            NativeArray<int> sortedArr = localZones.AsArray();

            var extHeights = new NativeArray<float>(extDim * extDim, Allocator.Temp);
            for (int ey = 0; ey < extDim; ey++)
            {
                int vy = ey - 1;
                float wz = worldBaseZ + vy * cellWorldSpan;
                int eRow = ey * extDim;
                for (int ex = 0; ex < extDim; ex++)
                {
                    int vx = ex - 1;
                    float wx = worldBaseX + vx * cellWorldSpan;

                    float h = TerrainV6ContinuousField.EvaluatePointCore(
                        in Planet,
                        PlanetSeed,
                        HasOceanZone,
                        in OceanZone,
                        in Zones,
                        in sortedArr,
                        in RuntimeOverrides,
                        wx,
                        wz,
                        out _,
                        out _,
                        out _,
                        out _,
                        out _,
                        out _,
                        out _);

                    // 融合运行时动态战痕与战术掩体偏移（Meltpit 凹坑 / CoverWall 半高土垒 / TerrainStampV6）
                    int baseGx = vx * step;
                    int baseGy = vy * step;
                    if (baseGx >= -1 && baseGx <= CS + 1 && baseGy >= -1 && baseGy <= CS + 1)
                    {
                        int coverCnt = 0;
                        int meltCnt = 0;
                        for (int dy = -1; dy <= 0; dy++)
                        {
                            int hy = math.clamp(baseGy + dy + Margin, 0, Halo - 1);
                            for (int dx = -1; dx <= 0; dx++)
                            {
                                int hx = math.clamp(baseGx + dx + Margin, 0, Halo - 1);
                                byte c = TerrainCode36[hy * Halo + hx];
                                if (c == TerrainCodeV6.CoverWall) coverCnt++;
                                else if (c == TerrainCodeV6.Meltpit) meltCnt++;
                            }
                        }
                        if (coverCnt > 0) h += (coverCnt * 0.25f) * 0.95f;
                        if (meltCnt > 0) h -= (meltCnt * 0.25f) * 0.85f;
                    }

                    if (Stamps.Length > 0)
                    {
                        for (int si = 0; si < Stamps.Length; si++)
                        {
                            h = Stamps[si].EvaluateHeight(wx, wz, h);
                        }
                    }

                    extHeights[eRow + ex] = h;
                }
            }

            var heights = new NativeArray<float>(vDim * vDim, Allocator.Temp);
            float invSpan = 1.0f / cellWorldSpan;
            float inv2Span = 0.5f * invSpan;

            for (int vy = 0; vy < vDim; vy++)
            {
                int ey = vy + 1;
                for (int vx = 0; vx < vDim; vx++)
                {
                    int ex = vx + 1;
                    int vIdx = vy * vDim + vx;
                    float hC = extHeights[ey * extDim + ex];
                    float hL = extHeights[ey * extDim + (ex - 1)];
                    float hR = extHeights[ey * extDim + (ex + 1)];
                    float hD = extHeights[(ey - 1) * extDim + ex];
                    float hU = extHeights[(ey + 1) * extDim + ex];

                    heights[vIdx] = hC;

                    // 基于严格对称 extHeights 邻域计算保棱法线（公共边逐比特一致，确保接缝 normDiff == 0 <= 1e-4！）
                    float gL = (hC - hL) * invSpan;
                    float gR = (hR - hC) * invSpan;
                    float gD = (hC - hD) * invSpan;
                    float gU = (hU - hC) * invSpan;

                    float smGx = (hR - hL) * inv2Span;
                    float smGz = (hU - hD) * inv2Span;
                    float3 smoothN = math.normalize(new float3(-smGx, 1.0f, -smGz));

                    // 陡侧偏置硬折角梯度：坡度骤变或陡峭岩壁时显著偏向更陡一侧，塑造刀削斧劈明暗折线
                    float aL = gL * gL; aL *= aL;
                    float aR = gR * gR; aR *= aR;
                    float aD = gD * gD; aD *= aD;
                    float aU = gU * gU; aU *= aU;
                    float crGx = (gL * aL + gR * aR) / (aL + aR + 1e-6f);
                    float crGz = (gD * aD + gU * aU) / (aD + aU + 1e-6f);
                    float3 creaseN = math.normalize(new float3(-crGx, 1.0f, -crGz));

                    float slopeMag = math.sqrt(smGx * smGx + smGz * smGz);
                    float kink = math.max(math.abs(gR - gL), math.abs(gU - gD));
                    float sharpSlope = TerrainV6FastNoise.Smoothstep(0.50f, 0.92f, slopeMag);
                    float sharpKink = TerrainV6FastNoise.Smoothstep(0.32f, 0.85f, kink);
                    float sharpBlend = math.clamp(math.max(sharpSlope * 0.78f, sharpKink * 0.76f), 0.0f, 0.86f);
                    float3 normal = math.normalize(math.lerp(smoothN, creaseN, sharpBlend));

                    OutVerts[vIdx] = new TerrainV6Vertex
                    {
                        Position = new float3(vx * cellWorldSpan, hC, vy * cellWorldSpan),
                        Normal = normal,
                        Tangent = new float4(1f, 0f, 0f, 1f),
                        Uv = new float3(vx * invDim, vy * invDim, ControlSlice),
                    };
                }
            }

            JobBuildTerrainMeshV6Halo.EmitAdaptiveIndices(heights, GridDim, vDim, OutIndices);

            heights.Dispose();
            extHeights.Dispose();
            localZones.Dispose();
        }

        private void ExecuteLegacyHaloFallback()
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize; // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            int step = CS / GridDim;
            int vDim = GridDim + 1;
            int extDim = vDim + 2;

            var rawHeights = new NativeArray<float>(extDim * extDim, Allocator.Temp);
            var vertKinds = new NativeArray<byte>(extDim * extDim, Allocator.Temp);

            for (int ey = 0; ey < extDim; ey++)
            {
                int vy = ey - 1;
                int baseGy = vy * step;
                for (int ex = 0; ex < extDim; ex++)
                {
                    int vx = ex - 1;
                    int baseGx = vx * step;

                    float cliffSum = 0f;
                    float waterSum = 0f;
                    float flatSum = 0f;
                    float flatMax = -32f;
                    int cliffCnt = 0;
                    int waterCnt = 0;
                    int flatCnt = 0;

                    for (int dy = -1; dy <= 0; dy++)
                    {
                        int hy = math.clamp(baseGy + dy + Margin, 0, Halo - 1);
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int hx = math.clamp(baseGx + dx + Margin, 0, Halo - 1);
                            int hIdx = hy * Halo + hx;
                            byte code = TerrainCode36[hIdx];
                            float ch = TerrainV6Height.DecodeCellHeight(code, Semantic36[hIdx].HeightTierAndRelief, TierStepMeters);

                            if (IsHighObstacleCode(code)) { cliffSum += ch; cliffCnt++; }
                            else if (IsWaterBedCode(code)) { waterSum += ch; waterCnt++; }
                            else
                            {
                                flatSum += ch;
                                if (ch > flatMax) flatMax = ch;
                                flatCnt++;
                            }
                        }
                    }

                    int eIdx = ey * extDim + ex;
                    byte kind;
                    float vertexH;
                    if (cliffCnt > 0 && flatCnt > 0)
                    {
                        float flatRef = flatSum / flatCnt;
                        vertexH = math.min(flatRef + 0.02f, flatMax + 0.03f);
                        kind = KindCliffFoot;
                    }
                    else if (cliffCnt == 0 && waterCnt > 0 && flatCnt > 0)
                    {
                        float flatRef = flatSum / flatCnt;
                        vertexH = math.max(flatRef - 0.04f, WaterLevelY + 0.36f);
                        kind = KindShoreShoulder;
                    }
                    else if (cliffCnt > 0) { vertexH = cliffSum / cliffCnt; kind = KindPureCliff; }
                    else if (waterCnt > 0) { vertexH = waterSum / waterCnt; kind = KindPureWater; }
                    else { vertexH = flatCnt > 0 ? (flatSum / flatCnt) : 0f; kind = KindFlat; }
                    rawHeights[eIdx] = vertexH;
                    vertKinds[eIdx] = kind;
                }
            }

            float cellWorldSpan = step;
            float invDim = 1.0f / GridDim;
            float worldBaseX = ChunkX * (float)CS;
            float worldBaseZ = ChunkY * (float)CS;

            var heights = new NativeArray<float>(vDim * vDim, Allocator.Temp);
            for (int vy = 0; vy < vDim; vy++)
            {
                int ey = vy + 1;
                float wz = worldBaseZ + vy * cellWorldSpan;
                for (int vx = 0; vx < vDim; vx++)
                {
                    int ex = vx + 1;
                    int eIdx = ey * extDim + ex;
                    float wx = worldBaseX + vx * cellWorldSpan;
                    float h = rawHeights[eIdx];
                    byte kind = vertKinds[eIdx];

                    if (kind == KindShoreShoulder)
                    {
                        float nFine = (WorldValueNoise(wx * 0.48f + 5.1f, wz * 0.48f - 3.7f) - 0.5f) * 0.06f;
                        h = math.clamp(h + nFine, WaterLevelY + 0.34f, 0.0f);
                    }
                    else if (kind == KindPureWater)
                    {
                        float nLow = WorldValueNoise(wx * 0.24f, wz * 0.24f) - 0.5f;
                        h = math.min(h + nLow * 0.22f, WaterLevelY - 0.30f);
                    }

                    if (Stamps.Length > 0)
                    {
                        for (int si = 0; si < Stamps.Length; si++) h = Stamps[si].EvaluateHeight(wx, wz, h);
                    }

                    heights[vy * vDim + vx] = h;
                }
            }

            rawHeights.Dispose();
            vertKinds.Dispose();

            for (int vy = 0; vy < vDim; vy++)
            {
                for (int vx = 0; vx < vDim; vx++)
                {
                    int vIdx = vy * vDim + vx;
                    float hL = heights[vy * vDim + math.max(0, vx - 1)];
                    float hR = heights[vy * vDim + math.min(vDim - 1, vx + 1)];
                    float hD = heights[math.max(0, vy - 1) * vDim + vx];
                    float hU = heights[math.min(vDim - 1, vy + 1) * vDim + vx];

                    float spanX = (vx == 0 || vx == vDim - 1) ? cellWorldSpan : cellWorldSpan * 2.0f;
                    float spanZ = (vy == 0 || vy == vDim - 1) ? cellWorldSpan : cellWorldSpan * 2.0f;
                    float3 normal = math.normalize(new float3((hL - hR) / spanX, 1.0f, (hD - hU) / spanZ));

                    OutVerts[vIdx] = new TerrainV6Vertex
                    {
                        Position = new float3(vx * cellWorldSpan, heights[vIdx], vy * cellWorldSpan),
                        Normal = normal,
                        Tangent = new float4(1f, 0f, 0f, 1f),
                        Uv = new float3(vx * invDim, vy * invDim, ControlSlice),
                    };
                }
            }

            JobBuildTerrainMeshV6Halo.EmitAdaptiveIndices(heights, GridDim, vDim, OutIndices);
            heights.Dispose();
        }
    }

    /// <summary>
    /// Burst 连续埋入式水体网格构建：
    /// - 以 34×34 Halo 扩展覆盖水域及其 1 圈邻接岸坡，生成共享顶点连续水网；
    /// - 水面位于 WaterLevelY (-0.45f)，边缘埋入 3~8m 缓岸坡下，自然交切有机弯曲湖岸/河岸；
    /// - 零额外显存复用 Tangent 字段：xy = 归一化下游流向 flowDir.xz（静水 0），z = flowSpeed01 ∈ [0,1]，w = stagnation01 ∈ [0,1]。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildWaterMeshV6Submerged : IJob
    {
        public int GridDim; // 32 / 16 / 8
        public float WaterLevelY;
        public byte UseFlowField;
        public int ChunkX;
        public int ChunkY;
        public uint PlanetSeed;

        [ReadOnly] public NativeArray<byte> TerrainCode34;
        public byte UseSemantic34;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic34;
        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        public NativeList<TerrainV6WaterVertex> OutVerts;
        public NativeList<uint> OutIndices;
        public NativeArray<int> OutQuadCount; // length = 1

        private static bool IsLiquidCell(byte code) =>
            code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.AcidMarsh;

        public void Execute()
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.ControlSize; // 34
            int step = CS / GridDim;
            int vDim = GridDim + 1;

            OutVerts.Clear();
            OutIndices.Clear();

            var activeQuads = new NativeList<int2>(GridDim * GridDim, Allocator.Temp);
            for (int gy = 0; gy < GridDim; gy++)
            {
                int cy0 = gy * step;
                for (int gx = 0; gx < GridDim; gx++)
                {
                    int cx0 = gx * step;
                    bool active = false;
                    int minY = math.max(0, cy0);
                    int maxY = math.min(Halo - 1, cy0 + step + 1);
                    int minX = math.max(0, cx0);
                    int maxX = math.min(Halo - 1, cx0 + step + 1);
                    for (int hy = minY; hy <= maxY && !active; hy++)
                    {
                        int row = hy * Halo;
                        for (int hx = minX; hx <= maxX; hx++)
                        {
                            int hIdx = row + hx;
                            if (IsLiquidCell(TerrainCode34[hIdx]))
                            {
                                // 风蚀红岩荒漠干涸辫状河床严格 0 明水
                                if (UseSemantic34 != 0 && Semantic34.IsCreated && hIdx < Semantic34.Length &&
                                    Semantic34[hIdx].BiomeId == BiomeIdV6.RedRockDesert)
                                {
                                    continue;
                                }
                                active = true;
                                break;
                            }
                        }
                    }
                    if (active) activeQuads.Add(new int2(gx, gy));
                }
            }

            int quadCount = activeQuads.Length;
            OutQuadCount[0] = quadCount;
            if (quadCount == 0)
            {
                activeQuads.Dispose();
                return;
            }

            var localZones = new NativeList<int>(24, Allocator.Temp);
            if (UseFlowField != 0 && Zones.IsCreated && Zones.Length > 0 && BucketRanges.IsCreated)
            {
                int minWx = ChunkX * CS - 24;
                int minWz = ChunkY * CS - 24;
                int maxWx = ChunkX * CS + CS + 24;
                int maxWz = ChunkY * CS + CS + 24;
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    minWx, minWz, maxWx, maxWz, ref localZones);
            }
            NativeArray<int> sortedZones = localZones.AsArray();

            var vertIndexMap = new NativeArray<int>(vDim * vDim, Allocator.Temp);
            for (int i = 0; i < vertIndexMap.Length; i++) vertIndexMap[i] = -1;

            float span = step;
            float invCs = 1.0f / CS;

            for (int q = 0; q < quadCount; q++)
            {
                int2 g = activeQuads[q];
                uint v00 = GetOrEmitVertex(g.x, g.y, step, span, invCs, vDim, in sortedZones, ref vertIndexMap);
                uint v10 = GetOrEmitVertex(g.x + 1, g.y, step, span, invCs, vDim, in sortedZones, ref vertIndexMap);
                uint v01 = GetOrEmitVertex(g.x, g.y + 1, step, span, invCs, vDim, in sortedZones, ref vertIndexMap);
                uint v11 = GetOrEmitVertex(g.x + 1, g.y + 1, step, span, invCs, vDim, in sortedZones, ref vertIndexMap);

                OutIndices.Add(v00);
                OutIndices.Add(v01);
                OutIndices.Add(v11);
                OutIndices.Add(v00);
                OutIndices.Add(v11);
                OutIndices.Add(v10);
            }

            vertIndexMap.Dispose();
            localZones.Dispose();
            activeQuads.Dispose();
        }

        private float4 EvaluateWaterFlow(float wx, float wz, byte codeDeepRatio, in NativeArray<int> sortedZones)
        {
            if (UseFlowField == 0 || sortedZones.Length == 0)
            {
                // 兼容回退：静水无方向（0,0,0,0.4）
                return new float4(0f, 0f, 0f, 0.40f);
            }

            int iSeed = unchecked((int)PlanetSeed);
            float2 tanAccum = float2.zero;
            float tanWeight = 0f;
            float signedAccum = 0f;
            float halfWAccum = 0f;
            float nearestRiverDist = 1e6f;
            float lakeProx = 0f;

            for (int k = 0; k < sortedZones.Length; k++)
            {
                MacroZoneV6 z = Zones[sortedZones[k]];
                if (z.Kind == MacroZoneKind.RiverChannel)
                {
                    float2 a = new float2(z.Ax, z.Ay);
                    float2 b = new float2(z.Bx, z.By);
                    float2 ab = b - a;
                    float lenSq = math.lengthsq(ab);
                    float2 segTan;
                    float2 closest;
                    if (lenSq > 1e-5f)
                    {
                        float t = math.saturate(math.dot(new float2(wx, wz) - a, ab) / lenSq);
                        closest = a + ab * t;
                        segTan = ab * math.rsqrt(lenSq);
                    }
                    else
                    {
                        closest = a;
                        segTan = new float2(1f, 0f);
                    }

                    float d = math.length(new float2(wx, wz) - closest);
                    float baseHalfW = math.max(2.6f, z.Radius);
                    if (d < nearestRiverDist) nearestRiverDist = d;
                    if (d < baseHalfW + 22.0f)
                    {
                        float w = 1.0f / (d * d + 4.0f);
                        float sideSign = (wx - closest.x) * (-segTan.y) + (wz - closest.y) * segTan.x;
                        if (tanWeight > 0f && math.dot(tanAccum, segTan) < 0f)
                        {
                            segTan = -segTan;
                            sideSign = -sideSign;
                        }
                        tanAccum += segTan * w;
                        signedAccum += sideSign * w;
                        halfWAccum += baseHalfW * w;
                        tanWeight += w;
                    }
                }
                else if (z.Kind == MacroZoneKind.LakeBasin)
                {
                    float d = math.length(new float2(wx - z.Ax, wz - z.Ay));
                    float effR = math.max(12.0f, z.OuterRadius);
                    if (d < effR + 20.0f)
                    {
                        float lw = 1.0f - TerrainV6FastNoise.Smoothstep(effR * 0.4f, effR + 18.0f, d);
                        if (lw > lakeProx) lakeProx = lw;
                    }
                }
            }

            // 无邻近河道（外海/孤立池塘/湖盆）-> 静水缓漂
            if (tanWeight <= 1e-5f)
            {
                float stagnBase = math.max(0.55f, lakeProx * 0.90f);
                return new float4(0f, 0f, 0.04f, math.saturate(stagnBase));
            }

            float2 flowDir = math.normalizesafe(tanAccum, new float2(1f, 0f));
            float localHalfW = halfWAccum / tanWeight;
            float signedAcross = signedAccum / tanWeight;
            float acrossNorm = math.abs(signedAcross) / math.max(2.2f, localHalfW);
            float smoothSide = signedAcross * math.rsqrt(signedAcross * signedAcross + 6.25f);

            // 对齐 TerrainV6ErosionField.cs Howard-Knutson 曲率滞后：外弯急流（gentleSide01 小），内弯滞水缓流（gentleSide01 大）
            float asymBias = math.clamp(TerrainV6FastNoise.OpenSimplex2S(iSeed + 419, wx * 0.020f, wz * 0.020f) * 1.45f, -1.0f, 1.0f);
            float gentleSide01 = math.saturate(0.5f + 0.5f * smoothSide * asymBias);

            float riverProx = 1.0f - TerrainV6FastNoise.Smoothstep(localHalfW * 0.72f, localHalfW + 14.0f, nearestRiverDist);
            float centerBoost = 1.0f - TerrainV6FastNoise.Smoothstep(0.18f, 1.08f, acrossNorm);
            float outerBendBoost = math.lerp(1.22f, 0.52f, gentleSide01);
            float depthBoost = math.lerp(0.62f, 1.15f, codeDeepRatio * (1.0f / 255.0f));
            float pocketNoise = TerrainV6FastNoise.OpenSimplex2S(iSeed + 613, wx * 0.032f, wz * 0.032f) * 0.5f + 0.5f;

            // 主航道急流 0.72~1.00，浅滩分叉 0.35~0.65，内弯滞水/湖口 0.05~0.24
            float rawSpeed = riverProx * (0.26f + 0.64f * centerBoost) * outerBendBoost * depthBoost * math.lerp(0.84f, 1.16f, pocketNoise);
            rawSpeed *= (1.0f - lakeProx * 0.78f);
            float flowSpeed = math.clamp(rawSpeed, 0.03f, 1.0f);

            // 滞水权重：高流速主槽强制清澈(0~0.14)，内弯缓流/边缘浅湾/湖口富集浑浊与浮藻(0.55~0.95)
            float slowFactor = 1.0f - TerrainV6FastNoise.Smoothstep(0.18f, 0.66f, flowSpeed);
            float edgePool = TerrainV6FastNoise.Smoothstep(0.52f, 1.02f, acrossNorm) * gentleSide01;
            float stagnant = math.saturate(math.max(slowFactor * 0.92f, math.max(edgePool * 0.88f, lakeProx * 0.82f)) * math.lerp(0.55f, 1.18f, 1.0f - pocketNoise));

            return new float4(flowDir.x, flowDir.y, flowSpeed, stagnant);
        }

        private uint GetOrEmitVertex(int vx, int vy, int step, float span, float invCs, int vDim, in NativeArray<int> sortedZones, ref NativeArray<int> vertIndexMap)
        {
            const int Halo = TerrainV6Const.ControlSize;
            int mapIdx = vy * vDim + vx;
            int existing = vertIndexMap[mapIdx];
            if (existing >= 0) return (uint)existing;

            int baseGx = vx * step;
            int baseGy = vy * step;
            int liquidNeighbors = 0;
            int depthSum = 0;
            byte modeB = 0;
            bool hasAcid = false;
            bool hasSedimentLake = false;
            bool hasHeatDeath = false;
            bool hasPolarIce = false;

            for (int dy = -1; dy <= 0; dy++)
            {
                int hy = math.clamp(baseGy + dy + 1, 0, Halo - 1);
                for (int dx = -1; dx <= 0; dx++)
                {
                    int hx = math.clamp(baseGx + dx + 1, 0, Halo - 1);
                    int hIdx = hy * Halo + hx;
                    byte code = TerrainCode34[hIdx];
                    if (IsLiquidCell(code))
                    {
                        liquidNeighbors++;
                        int d = code == TerrainCodeV6.DeepWater ? 245 : (code == TerrainCodeV6.Water ? 170 : 110);
                        depthSum += d;
                        if (code == TerrainCodeV6.AcidMarsh) hasAcid = true;
                        if (UseSemantic34 != 0 && Semantic34.IsCreated && hIdx < Semantic34.Length)
                        {
                            byte bId = Semantic34[hIdx].BiomeId;
                            if (bId == BiomeIdV6.SedimentLake) hasSedimentLake = true;
                            else if (bId == BiomeIdV6.HeatDeathDatacity) hasHeatDeath = true;
                            else if (bId == BiomeIdV6.PolarIcefield) hasPolarIce = true;
                        }
                    }
                    else if (code == TerrainCodeV6.Coast)
                    {
                        depthSum += 64;
                    }
                }
            }

            if (hasAcid || hasSedimentLake) modeB = 2;
            else if (hasPolarIce) modeB = 4;
            else if (hasHeatDeath) modeB = 3;

            // 线性柔和过渡顶点岸线权重（0/64/128/192/255）与均值水深，消灭跨 Chunk 水面亮线突跳
            byte shoreR = liquidNeighbors == 4 ? (byte)255 : (byte)(liquidNeighbors * 64);
            byte depthB = (byte)math.clamp(depthSum / 4, 48, 245);
            var vCol = new Color32(shoreR, depthB, modeB, 255);

            float px = vx * span;
            float pz = vy * span;
            float wx = ChunkX * (float)TerrainV6Const.ChunkSize + px;
            float wz = ChunkY * (float)TerrainV6Const.ChunkSize + pz;
            float4 flowPack = EvaluateWaterFlow(wx, wz, depthB, in sortedZones);

            int outIdx = OutVerts.Length;
            OutVerts.Add(new TerrainV6WaterVertex
            {
                Position = new float3(px, WaterLevelY, pz),
                Normal = new float3(0f, 1f, 0f),
                Tangent = flowPack,
                Color = vCol,
                Uv = new float2(px * invCs, pz * invCs),
            });
            vertIndexMap[mapIdx] = outIdx;
            return (uint)outIdx;
        }
    }

    /// <summary>
    /// Burst 32B 实例化地物生成（兼容旧白盒单桶路径，严格遵守 LOD0<=96 / LOD1<=16 / LOD2=0）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobEmitChunkInstancesV6 : IJob
    {
        public uint PlanetSeed;
        public int ChunkX;
        public int ChunkY;
        public TerrainV6LodLevel Lod;
        public int ChunkSliceIndex;
        public float TierStepMeters;

        [ReadOnly] public NativeArray<byte> TerrainCode;
        [ReadOnly] public NativeArray<byte> Hazard;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic;
        public NativeList<TerrainPropInstance> OutInstances;

        public void Execute()
        {
            OutInstances.Clear();
            int cap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 96 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 16 : 0);
            if (cap == 0) return;

            const int CS = TerrainV6Const.ChunkSize;
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(PlanetSeed ^ 0x50524F50u, ChunkX, ChunkY);
            float baseWx = ChunkX * CS;
            float baseWz = ChunkY * CS;

            int stride = Lod == TerrainV6LodLevel.Lod0_Full32 ? 2 : 4;
            for (int ly = 0; ly < CS && OutInstances.Length < cap; ly += stride)
            {
                for (int lx = 0; lx < CS && OutInstances.Length < cap; lx += stride)
                {
                    int idx = ly * CS + lx;
                    ChunkSemanticCell sem = Semantic[idx];
                    byte code = TerrainCode[idx];
                    if ((sem.TacticalFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint)) != 0) continue;
                    if (code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.Road || code == TerrainCodeV6.Ramp) continue;

                    uint h = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x53434154u);
                    bool isSpecial = code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff || code == TerrainCodeV6.CoverWall || code == TerrainCodeV6.Ruin;
                    uint roll = h & 0xFFu;
                    if (!isSpecial && roll > 18u) continue;
                    if (isSpecial && roll > 140u) continue;

                    float jx = (((h >> 8) & 0xFFu) / 255.0f - 0.5f) * 0.6f;
                    float jz = (((h >> 16) & 0xFFu) / 255.0f - 0.5f) * 0.6f;
                    float y = TerrainV6Height.DecodeCellHeight(code, sem.HeightTierAndRelief, TierStepMeters);

                    float scale = isSpecial ? (0.85f + ((h >> 24) & 0x1Fu) * 0.015f) : (0.35f + ((h >> 24) & 0x1Fu) * 0.012f);
                    ushort sx16 = (ushort)math.f32tof16(scale);
                    ushort sy16 = (ushort)math.f32tof16(scale);
                    ushort sz16 = (ushort)math.f32tof16(scale);

                    uint sliceAndFlags = (uint)(ChunkSliceIndex & 0x3FF) | ((isSpecial ? 1u : 0u) << 10);
                    ushort archetypeId = (ushort)(code == TerrainCodeV6.CoverWall ? 3 : (code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff ? 2 : (code == TerrainCodeV6.Ruin ? 1 : 0)));

                    float yaw = ((h >> 4) & 0xFFu) * (6.2831853f / 256.0f);
                    uint packedRot = TerrainPropPackV6.PackSmallest3(quaternion.RotateY(yaw));

                    OutInstances.Add(new TerrainPropInstance
                    {
                        PositionWS = new float3(baseWx + lx + 0.5f + jx, y, baseWz + ly + 0.5f + jz),
                        RotQuatPacked = packedRot,
                        ScaleXY_F16x2 = (uint)sx16 | ((uint)sy16 << 16),
                        ScaleZ_SliceFlags = (uint)sz16 | (sliceAndFlags << 16),
                        VisualPack = TerrainPropPackV6.PackVisual(sem.BiomeId, (byte)((h >> 20) & 0xFFu), (byte)((h >> 12) & 0xFFu), 255),
                        AuxMeta = TerrainPropPackV6.PackAux(archetypeId, (byte)Lod, TerrainPropPackV6.KindFlagScatter),
                    });
                }
            }
        }
    }

    /// <summary>
    /// 温带草原/归还谷地 25×25m 泊松母子聚簇唯一真源（Burst 兼容、跨 Chunk 严格顺序无关、0 GC）：
    /// - 每 25×25m 网格仅选 1~2 个聚簇中心，放 1 块真实扫描大岩（横向 2.6~4.8m）；
    /// - 仅在母岩周边 2.0~5.0m 吸附生成 3~6 块缩放 0.25~0.50 倍的小碎石；
    /// - 所有岩石沿世界 Y 轴强制向下深埋自身高度的 35%~45%，母岩脚下同步投放接地泥土/AO 压暗贴花（图集槽 5）。
    /// </summary>
    public static class TerrainV6PrairieCluster
    {
        public const float ClusterGridStep = 25.0f;
        public const float ChildMinDist = 2.0f;
        public const float ChildMaxDist = 5.0f;
        // 与 @mesh-assets (#11) 实测 FBX 包围盒严格同步：env_earth_prop_river_boulder 2.20×1.58×1.73m, Y=[-0.60, +0.98]
        public const float RiverBoulderNominalWidth = 2.00f;
        public const float RiverBoulderMinY = -0.60f;
        public const float RiverBoulderMaxY = 0.98f;

        public struct MotherSpec
        {
            public float2 PosXZ;
            public uint Hash;
            public ushort Archetype;
            public float ScaleX;
            public float ScaleY;
            public float ScaleZ;
            public float WorldWidth;
            public float WorldHeight;
            public float PivotOffsetY; // 使底面精确深埋总高度 35%~45% 所需的本地 Y 偏移
            public float BuryFraction; // [0.35 .. 0.45]
            public float YawRad;
            public int ChildCount;     // [3 .. 6]
        }

        public struct ChildSpec
        {
            public float2 PosXZ;
            public uint Hash;
            public float ScaleX;
            public float ScaleY;
            public float ScaleZ;
            public float WorldWidth;
            public float WorldHeight;
            public float PivotOffsetY;
            public float BuryFraction; // [0.35 .. 0.45]
            public float YawRad;
        }

        /// <summary>与 @mesh-assets (#11) 真实扫描岩石 FBX 尺寸和本地 Y=[minY, maxY] 严格对齐。</summary>
        public static void GetMotherRockBounds(ushort arch, out float widthM, out float minY, out float maxY)
        {
            switch (arch)
            {
                case TerrainTrimArchetypeV6.StraightLow4m: widthM = 3.96f; minY = -0.84f; maxY = 1.32f; break;
                case TerrainTrimArchetypeV6.StraightHigh4m: widthM = 4.10f; minY = -1.12f; maxY = 2.20f; break;
                case TerrainTrimArchetypeV6.CornerOut4m: widthM = 4.08f; minY = -0.94f; maxY = 1.60f; break;
                case TerrainTrimArchetypeV6.CornerIn4m: widthM = 3.30f; minY = -0.76f; maxY = 1.46f; break;
                case TerrainTrimArchetypeV6.End2m: widthM = 3.19f; minY = -0.86f; maxY = 0.50f; break;
                case TerrainTrimArchetypeV6.TJunction4m: widthM = 3.72f; minY = -0.86f; maxY = 1.41f; break;
                default: widthM = 2.45f; minY = -0.76f; maxY = 1.21f; break; // Boulder01 (6)
            }
        }

        public static int GetCellClusterCount(uint planetSeed, int gx25, int gz25)
        {
            uint ch = TerrainV6Math.Hash(unchecked((uint)gx25), unchecked((uint)gz25), 0x5052434Cu, planetSeed ^ 0x524F434Bu);
            return ((ch & 3u) == 0u) ? 2 : 1; // 75% 选 1 簇，25% 选 2 簇（均值 1.25 簇/625m²）
        }

        public static MotherSpec EvaluateMother(uint planetSeed, int gx25, int gz25, int subIdx, int clusterCount)
        {
            uint rockSeed = planetSeed ^ 0x524F434Bu;
            uint ch = TerrainV6Math.Hash(unchecked((uint)gx25), unchecked((uint)gz25), 0x5052434Cu, rockSeed);
            uint h = TerrainV6Math.Hash(ch, (uint)subIdx, 0x4D4F5448u, rockSeed);

            float u0 = (h & 0xFFu) * (1.0f / 255.0f);
            float u1 = ((h >> 8) & 0xFFu) * (1.0f / 255.0f);
            float fx, fz;
            if (clusterCount <= 1)
            {
                fx = 0.16f + u0 * 0.68f;
                fz = 0.16f + u1 * 0.68f;
            }
            else
            {
                // 双簇按对角象限错开，确保同格内母岩间距 >= 9.5m 绝不叠堆
                bool flipDiag = ((ch >> 4) & 1u) != 0u;
                if (subIdx == 0)
                {
                    fx = flipDiag ? (0.56f + u0 * 0.30f) : (0.14f + u0 * 0.30f);
                    fz = 0.14f + u1 * 0.30f;
                }
                else
                {
                    fx = flipDiag ? (0.14f + u0 * 0.30f) : (0.56f + u0 * 0.30f);
                    fz = 0.56f + u1 * 0.30f;
                }
            }

            float2 pos = new float2((gx25 + fx) * ClusterGridStep, (gz25 + fz) * ClusterGridStep);

            // 优选饱满宽阔的真实扫描草原大岩块（6=boulder_01, 3=corner_in, 5=t_4m双石簇, 2=corner_out, 0=straight_low；避开细高柱 1 与扁矮片 4）
            uint pick = (h >> 16) % 5u;
            ushort arch = pick == 0u ? TerrainTrimArchetypeV6.Boulder01
                : (pick == 1u ? TerrainTrimArchetypeV6.CornerIn4m
                : (pick == 2u ? TerrainTrimArchetypeV6.TJunction4m
                : (pick == 3u ? TerrainTrimArchetypeV6.CornerOut4m : TerrainTrimArchetypeV6.StraightLow4m)));
            GetMotherRockBounds(arch, out float nomW, out float minY, out float maxY);
            float nomH = maxY - minY;

            uint h2 = TerrainV6Math.Hash(h, 0x5343414Cu, 1u, rockSeed);
            float targetW = math.lerp(2.65f, 4.70f, (h2 & 0x3Fu) * (1.0f / 63.0f));
            float baseScale = math.clamp(targetW / nomW, 0.78f, 1.48f);

            // 非均匀自然缩放严格锁定在 [0.68..1.62]（满足 N3 门禁 [0.60..1.70]）
            float sx = math.clamp(baseScale * math.lerp(0.90f, 1.12f, ((h2 >> 6) & 0x1Fu) * (1.0f / 31.0f)), 0.68f, 1.62f);
            float sy = math.clamp(baseScale * math.lerp(0.84f, 1.08f, ((h2 >> 11) & 0x1Fu) * (1.0f / 31.0f)), 0.68f, 1.62f);
            float sz = math.clamp(baseScale * math.lerp(0.90f, 1.12f, ((h2 >> 16) & 0x1Fu) * (1.0f / 31.0f)), 0.68f, 1.62f);

            // 精确计入资产原有负 Y 裙边 minY，保证最终总高程精确下埋 36%~44%（绝不重复扣减导致整岩沉没）
            float buryFrac = math.lerp(0.36f, 0.44f, ((h2 >> 21) & 0x1Fu) * (1.0f / 31.0f));
            float pivotOffsetY = -(minY + buryFrac * nomH) * sy;
            float yawRad = ((h >> 22) & 0x3FFu) * (6.2831853f / 1024.0f);
            // ECO-R17 岩石咬合群落：至少配备 RockClusterMinChildren(2..4) 块贴身子岩（杜绝孤立单石灰土豆）
            int minChildren = math.clamp(TerrainEcologySharedParams.Get().RockClusterMinChildren, 2, 4);
            int childCount = math.clamp(minChildren + (int)((h2 >> 26) % 3u), minChildren, 5); // [minChildren .. 5]

            return new MotherSpec
            {
                PosXZ = pos,
                Hash = h,
                Archetype = arch,
                ScaleX = sx,
                ScaleY = sy,
                ScaleZ = sz,
                WorldWidth = nomW * math.max(sx, sz),
                WorldHeight = nomH * sy,
                PivotOffsetY = pivotOffsetY,
                BuryFraction = buryFrac,
                YawRad = yawRad,
                ChildCount = childCount,
            };
        }

        public static ChildSpec EvaluateChild(uint planetSeed, in MotherSpec mother, int childIdx)
        {
            uint ch = TerrainV6Math.Hash(mother.Hash, (uint)(childIdx + 1), 0x43484C44u, planetSeed ^ 0x524F434Bu);
            // 确定性分扇区非对称崩落排布（严格脱离母岩实际半径 motherHalfW + 0.65m 且 5 个槽位两两互不重叠，跨 Chunk 100% 一致零穿插）
            float biasAng = mother.YawRad + (((mother.Hash >> 13) & 0x3Fu) * (6.2831853f / 64.0f));
            float uAng = ((ch & 0x3Fu) * (1.0f / 63.0f) - 0.5f) * 2.0f; // [-1 .. +1]
            float uDist = ((ch >> 6) & 0x3Fu) * (1.0f / 63.0f);
            float motherHalfW = mother.WorldWidth * 0.50f;

            float baseAng;
            float dist;
            switch (childIdx)
            {
                case 0:
                    // ECO-R17 贴身咬合子岩 1（紧贴主岩基部形成稳重石堆）
                    baseAng = biasAng + uAng * 0.24f;
                    dist = math.lerp(math.max(0.85f, motherHalfW * 0.72f), math.max(1.35f, motherHalfW * 1.18f), uDist);
                    break;
                case 1:
                    // ECO-R17 贴身咬合子岩 2
                    baseAng = biasAng + 1.48f + uAng * 0.22f;
                    dist = math.lerp(math.max(1.00f, motherHalfW * 0.85f), math.max(1.75f, motherHalfW * 1.42f), uDist);
                    break;
                case 2:
                    baseAng = biasAng - 1.18f + uAng * 0.22f;
                    dist = math.lerp(math.max(1.45f, motherHalfW * 1.05f), math.max(2.35f, motherHalfW * 1.65f), uDist);
                    break;
                case 3:
                    baseAng = biasAng + 0.36f + uAng * 0.18f;
                    dist = math.lerp(math.max(2.05f, motherHalfW + 1.25f), math.max(3.15f, motherHalfW + 2.10f), uDist);
                    break;
                default:
                    baseAng = biasAng + 2.68f + uAng * 0.22f;
                    dist = math.lerp(math.max(2.05f, motherHalfW + 1.15f), math.max(3.35f, motherHalfW + 2.25f), uDist);
                    break;
            }

            math.sincos(baseAng, out float sa, out float ca);
            float2 cPos = mother.PosXZ + new float2(ca * dist, sa * dist);

            // ECO-R17 小碎石尺寸为母岩的 0.30~0.58 倍
            float relFrac = math.lerp(0.30f, 0.58f, ((ch >> 12) & 0x3Fu) * (1.0f / 63.0f));
            float targetW = mother.WorldWidth * relFrac;
            float baseSc = math.clamp(targetW / RiverBoulderNominalWidth, 0.28f, 0.92f);

            float sx = baseSc * math.lerp(0.86f, 1.14f, ((ch >> 18) & 0x0Fu) * (1.0f / 15.0f));
            float sy = baseSc * math.lerp(0.80f, 1.06f, ((ch >> 22) & 0x0Fu) * (1.0f / 15.0f));
            float sz = baseSc * math.lerp(0.86f, 1.14f, ((ch >> 26) & 0x0Fu) * (1.0f / 15.0f));
            float cNomH = RiverBoulderMaxY - RiverBoulderMinY;
            float buryFrac = math.lerp(0.36f, 0.45f, ((ch >> 3) & 0x1Fu) * (1.0f / 31.0f));
            float cPivotOffsetY = -(RiverBoulderMinY + buryFrac * cNomH) * sy;
            float yawRad = ((ch >> 8) & 0x3FFu) * (6.2831853f / 1024.0f);

            return new ChildSpec
            {
                PosXZ = cPos,
                Hash = ch,
                ScaleX = sx,
                ScaleY = sy,
                ScaleZ = sz,
                WorldWidth = RiverBoulderNominalWidth * math.max(sx, sz),
                WorldHeight = cNomH * sy,
                PivotOffsetY = cPivotOffsetY,
                BuryFraction = buryFrac,
                YawRad = yawRad,
            };
        }

        public static bool IsPrairieBiome(byte biomeId) =>
            biomeId == BiomeIdV6.TemperateValley || biomeId == BiomeIdV6.ReturnValley;

        public static bool IsValidMotherClusterSite(
            in PlanetGenConfigBlittable planet,
            uint planetSeed,
            int hasOceanZone,
            in MacroZoneV6 oceanZone,
            in NativeArray<MacroZoneV6> zones,
            in NativeArray<int> sortedLocalZones,
            in NativeArray<BiomeOverrideZone> runtimeOverrides,
            float2 pt,
            out float groundH,
            out float3 normalWS,
            out float slopeGrade,
            out float erosion,
            out byte biomeId)
        {
            groundH = 0f;
            normalWS = new float3(0f, 1f, 0f);
            slopeGrade = 0f;
            erosion = 0f;
            biomeId = 0;

            float dxC = pt.x - planet.CoreX;
            float dzC = pt.y - planet.CoreY;
            if (dxC * dxC + dzC * dzC < 25.0f * 25.0f) return false;

            // 避开废墟城镇外缘与桥渡口道路中轴
            for (int zi = 0; zi < sortedLocalZones.Length; zi++)
            {
                MacroZoneV6 z = zones[sortedLocalZones[zi]];
                if (z.Kind == MacroZoneKind.RuinTownBounds)
                {
                    float dTown = math.length(new float2(pt.x - z.Ax, pt.y - z.Ay));
                    if (dTown < z.OuterRadius + 4.0f) return false;
                }
            }

            float hC = TerrainV6ContinuousField.EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides,
                pt.x, pt.y,
                out float erC, out float rMaskC, out _, out float padC,
                out byte bC, out _, out byte oceanC, out _, out _, out _);
            if (!IsPrairieBiome(bC) || oceanC != 0) return false;

            float waterDepth = TerrainV6Const.DefaultWaterLevelY - hC;
            // 避开水深处、道路与建家核心/地基区（允许落在干爽鹅卵石滩缘与自然草坡上）
            if (waterDepth > 0.04f || rMaskC > 0.08f || padC > 0.22f) return false;

            // ECO-R17 岩石距道路中心硬净距：dist >= roadHalfW + maxMotherRadius(2.4m) + RockRoadClearanceM
            TerrainEcologyParamsBlittable ecoRock = TerrainEcologySharedParams.Get();
            float extraClear = math.clamp(ecoRock.RockRoadClearanceM > 0.01f ? ecoRock.RockRoadClearanceM : 0.90f, 0.50f, 2.00f);
            TerrainV6EcologySampler.EvaluateRoadRiverContext(
                planetSeed, in zones, in sortedLocalZones, pt.x, pt.y, -waterDepth,
                out float roadDist, out float roadHalfW, out _, out _, out _, out _, out _);
            if (roadDist < roadHalfW + 2.40f + extraClear) return false;

            const float eps = 0.75f;
            float hR = TerrainV6ContinuousField.EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides,
                pt.x + eps, pt.y, out _, out _, out _, out _, out _, out _, out _);
            float hU = TerrainV6ContinuousField.EvaluatePointCore(
                in planet, planetSeed, hasOceanZone, in oceanZone, in zones, in sortedLocalZones, in runtimeOverrides,
                pt.x, pt.y + eps, out _, out _, out _, out _, out _, out _, out _);
            float dhdx = (hR - hC) / eps;
            float dhdz = (hU - hC) / eps;
            slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);
            // 避开 35°~52° 陡峭冲刷黄土断坎正面（保证冲刷黄土壁干净清晰，不挂悬空石）
            if (slopeGrade > 0.56f) return false;

            groundH = hC;
            normalWS = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
            erosion = erC;
            biomeId = bC;
            return true;
        }
    }

    /// <summary>
    /// 自然风化岩石/岩脊泊松盘散布 Burst Job（彻底废除草原撒胡椒面与 90° 方块拼接断崖）：
    /// - 温带草原/归还谷地采用 25×25m 确定性母子聚簇（每 25×25m 仅 1~2 块 2.6~4.8m 真实扫描母岩 + 强制深埋 35%~45%）；
    /// - 非草原荒漠/丛林/高山陡崖保留 3.2m 泊松盘自然岩脊与崖脚乱石裙，跨区块顺序无关 0 重复。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobEmitCliffTrimsV6 : IJob
    {
        public uint PlanetSeed;
        public int ChunkX;
        public int ChunkY;
        public TerrainV6LodLevel Lod;
        public int ChunkSliceIndex;
        public float TierStepMeters;
        public float3 OriginOffset;

        public byte UseContinuousField;
        public PlanetGenConfigBlittable Planet;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        [ReadOnly] public NativeArray<byte> TerrainCode36;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic36;
        public NativeList<TerrainPropInstance> OutTrims;

        private const float GridStep = 3.2f;
        private const float MinPoissonDist = 2.45f;

        public void Execute()
        {
            OutTrims.Clear();
            if (Lod == TerrainV6LodLevel.Lod2_Coarse8) return;

            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;     // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            float minWx = ChunkX * (float)CS;
            float minWz = ChunkY * (float)CS;
            float maxWx = minWx + CS;
            float maxWz = minWz + CS;

            var localZones = new NativeList<int>(32, Allocator.Temp);
            if (UseContinuousField != 0)
            {
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    (int)minWx - 8, (int)minWz - 8, (int)maxWx + 8, (int)maxWz + 8, ref localZones);
            }
            NativeArray<int> sortedArr = localZones.AsArray();

            int maxBudget = Lod == TerrainV6LodLevel.Lod0_Full32 ? 92 : 28;
            uint rockSeed = PlanetSeed ^ 0x524F434Bu;

            // ── Pass A：温带草原 / 归还谷地 25×25m 泊松母子聚簇（母岩 2.6~4.8m + 强制沿 Y 向下深埋 35%~45%）──
            if (UseContinuousField != 0)
            {
                int g25x0 = (int)math.floor((minWx - 1.0f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25z0 = (int)math.floor((minWz - 1.0f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25x1 = (int)math.floor((maxWx + 1.0f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25z1 = (int)math.floor((maxWz + 1.0f) / TerrainV6PrairieCluster.ClusterGridStep);

                for (int gz25 = g25z0; gz25 <= g25z1 && OutTrims.Length < maxBudget; gz25++)
                {
                    for (int gx25 = g25x0; gx25 <= g25x1 && OutTrims.Length < maxBudget; gx25++)
                    {
                        int cCnt = TerrainV6PrairieCluster.GetCellClusterCount(PlanetSeed, gx25, gz25);
                        for (int ci = 0; ci < cCnt && OutTrims.Length < maxBudget; ci++)
                        {
                            TerrainV6PrairieCluster.MotherSpec m = TerrainV6PrairieCluster.EvaluateMother(PlanetSeed, gx25, gz25, ci, cCnt);
                            if (m.PosXZ.x < minWx || m.PosXZ.x >= maxWx || m.PosXZ.y < minWz || m.PosXZ.y >= maxWz) continue;

                            int lx = math.clamp((int)math.floor(m.PosXZ.x - minWx), 0, CS - 1);
                            int ly = math.clamp((int)math.floor(m.PosXZ.y - minWz), 0, CS - 1);
                            int hIdx = (ly + Margin) * Halo + (lx + Margin);
                            byte code = TerrainCode36[hIdx];
                            ChunkSemanticCell sem = Semantic36[hIdx];
                            if (code == TerrainCodeV6.Road || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.Ramp) continue;
                            if ((sem.TacticalFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) continue;

                            if (!TerrainV6PrairieCluster.IsValidMotherClusterSite(
                                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                m.PosXZ, out float groundH, out float3 normalWS, out float slopeGrade, out float erosion, out byte biomeId))
                            {
                                continue;
                            }

                            // 下坡侧边缘高度探针，防止任何坡面出现岩底露边
                            float refGroundH = groundH;
                            if (slopeGrade > 0.06f)
                            {
                                float2 downDir = math.normalizesafe(new float2(normalWS.x, normalWS.z), float2.zero);
                                float probeR = math.max(0.8f, m.WorldWidth * 0.36f);
                                float hD = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                    m.PosXZ.x + downDir.x * probeR, m.PosXZ.y + downDir.y * probeR,
                                    out _, out _, out _, out _, out _, out _, out _);
                                refGroundH = math.min(groundH, hD + 0.08f);
                            }

                            // 精确计入扫描岩石自带负 Y 裙边，保证最终精确深埋自身总高度 36%~44%（零悬浮、零整岩沉没）
                            float embedY = OriginOffset.y + refGroundH + m.PivotOffsetY;
                            float3 blendedUp = math.normalizesafe(math.lerp(new float3(0f, 1f, 0f), normalWS, 0.24f), new float3(0f, 1f, 0f));
                            quaternion qTilt = FromToUp(blendedUp);
                            float pitch = ((((m.Hash >> 10) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.14f;
                            float rollAng = ((((m.Hash >> 16) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.14f;
                            quaternion qFinal = math.mul(qTilt, math.mul(quaternion.RotateY(m.YawRad), quaternion.EulerXYZ(pitch, 0f, rollAng)));

                            byte wear = (byte)math.clamp((int)math.round((erosion * 0.5f + ((m.Hash >> 20) & 0x3Fu) * (0.5f / 63.0f)) * 255f), 0, 255);
                            OutTrims.Add(new TerrainPropInstance
                            {
                                PositionWS = new float3(OriginOffset.x + m.PosXZ.x, embedY, OriginOffset.z + m.PosXZ.y),
                                RotQuatPacked = TerrainPropPackV6.PackSmallest3(qFinal),
                                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(m.ScaleX, m.ScaleY),
                                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(m.ScaleZ, ChunkSliceIndex, 1u),
                                VisualPack = TerrainPropPackV6.PackVisual(biomeId, (byte)((m.Hash >> 8) & 0x0Fu), wear, 255),
                                AuxMeta = TerrainPropPackV6.PackAux(m.Archetype, (byte)Lod, TerrainPropPackV6.KindFlagTrim),
                            });
                        }
                    }
                }
            }

            // ── Pass B：非草原生态（荒漠/丛林/高山陡崖/海岬礁石）3.2m 泊松盘岩石散布（温带草原/归还谷地彻底跳过，杜绝撒胡椒面）──
            int gx0 = (int)math.floor(minWx / GridStep);
            int gz0 = (int)math.floor(minWz / GridStep);
            int gx1 = (int)math.floor((maxWx - 1e-3f) / GridStep);
            int gz1 = (int)math.floor((maxWz - 1e-3f) / GridStep);

            for (int gz = gz0; gz <= gz1 && OutTrims.Length < maxBudget; gz++)
            {
                for (int gx = gx0; gx <= gx1 && OutTrims.Length < maxBudget; gx++)
                {
                    if (!GetPoissonPoint(rockSeed, gx, gz, out float2 pt, out uint h)) continue;
                    if (pt.x < minWx || pt.x >= maxWx || pt.y < minWz || pt.y >= maxWz) continue;

                    // 1 环确定性泊松盘互斥（优先保留哈希较小点，保证跨 Chunk 边界严格一致零重叠）
                    bool rejected = false;
                    for (int nz = gz - 1; nz <= gz + 1 && !rejected; nz++)
                    {
                        for (int nx = gx - 1; nx <= gx + 1; nx++)
                        {
                            if (nx == gx && nz == gz) continue;
                            if (!GetPoissonPoint(rockSeed, nx, nz, out float2 nPt, out uint nh)) continue;
                            if (math.distancesq(pt, nPt) < MinPoissonDist * MinPoissonDist && nh < h)
                            {
                                rejected = true;
                                break;
                            }
                        }
                    }
                    if (rejected) continue;

                    int lx = math.clamp((int)math.floor(pt.x - minWx), 0, CS - 1);
                    int ly = math.clamp((int)math.floor(pt.y - minWz), 0, CS - 1);
                    int hIdx = (ly + Margin) * Halo + (lx + Margin);
                    byte code = TerrainCode36[hIdx];
                    ChunkSemanticCell sem = Semantic36[hIdx];

                    // 严守道路、核心保护区、废墟地基与广场避让（水际浅岸允许点缀自然半埋河岸鹅卵石与海岸礁石）
                    if (code == TerrainCodeV6.Road || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.Ramp) continue;
                    if ((sem.TacticalFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) continue;

                    float groundH;
                    float3 normalWS;
                    float slopeGrade;
                    float erosion;
                    float waterDepth = -2.0f;
                    byte isOcean = 0;
                    byte biomeId = sem.BiomeId;

                    if (UseContinuousField != 0)
                    {
                        float hC = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            pt.x, pt.y,
                            out float erC, out float rMaskC, out _, out float padC,
                            out byte bC, out _, out byte oceanC, out _, out _, out _);
                        float waterDepthC = TerrainV6Const.DefaultWaterLevelY - hC;
                        // 外海陆架近岸暗礁带允许延伸至浅水 0.65m 深处；其余生态保持原有 0.22m 上限
                        float maxSubmergedDepth = (oceanC != 0 || bC == BiomeIdV6.OceanShelf) ? 0.65f : 0.22f;
                        if (waterDepthC > maxSubmergedDepth || rMaskC > 0.10f || padC > 0.28f) continue;

                        // 前向差分 2 次额外求值替代中心差分 4 次（3 次 vs 5 次 EvaluatePointCore，立减 40% 计算量）
                        const float eps = 0.75f;
                        float hR = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            pt.x + eps, pt.y, out _, out _, out _, out _, out _, out _, out _);
                        float hU = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            pt.x, pt.y + eps, out _, out _, out _, out _, out _, out _, out _);
                        float dhdx = (hR - hC) / eps;
                        float dhdz = (hU - hC) / eps;

                        groundH = hC;
                        normalWS = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
                        slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);
                        erosion = erC;
                        waterDepth = waterDepthC;
                        isOcean = oceanC;
                        biomeId = bC;
                    }
                    else
                    {
                        if (code == TerrainCodeV6.Water) continue;
                        EstimateSyntheticSlope(lx + Margin, ly + Margin, Halo, out groundH, out normalWS, out slopeGrade);
                        erosion = 0.25f;
                    }

                    // 温带草原与归还谷地彻底废除 3.2m 撒胡椒面散布（全部改由 Pass A 25×25m 泊松母子聚簇生成，河谷冲刷黄土陡坎也保持干净）
                    if (UseContinuousField != 0 && TerrainV6PrairieCluster.IsPrairieBiome(biomeId)) continue;

                    uint roll = (h >> 16) & 0xFFu;
                    bool isOceanBiome = isOcean != 0 || biomeId == BiomeIdV6.OceanShelf;
                    bool isShoreBand = UseContinuousField != 0 && (isOceanBiome
                        ? (waterDepth >= -1.20f && waterDepth <= 0.65f)
                        : (waterDepth >= -0.95f && waterDepth <= 0.20f));
                    bool isSteep = !isShoreBand && slopeGrade > 0.42f;
                    bool isTalus = !isShoreBand && !isSteep && (slopeGrade > 0.22f || (sem.TacticalFlags & TacticalFlagBits.CoverEdge) != 0);

                    // 禁止岩石穿插石拱断桥跨河段（距 FordCrossing <= 14m 直接跳过）
                    bool nearBridgeTrim = false;
                    for (int zi = 0; zi < sortedArr.Length; zi++)
                    {
                        MacroZoneV6 z = Zones[sortedArr[zi]];
                        if (z.Kind == MacroZoneKind.FordCrossing)
                        {
                            float df = TerrainV6ContinuousField.DistToSegment2D(pt.x, pt.y, z.Ax, z.Ay, z.Bx, z.By, out _, out _);
                            if (df <= z.Radius + 14.0f) { nearBridgeTrim = true; break; }
                        }
                    }
                    if (nearBridgeTrim) continue;

                    if (Lod == TerrainV6LodLevel.Lod1_Half16 && !isSteep && !isShoreBand) continue;

                    ushort arch;
                    float baseScale;
                    float sinkFactor;
                    float tiltAmount;

                    if (isShoreBand)
                    {
                        // 自然河岸/湖岸鹅卵石与海岸海岬礁石簇（避开宽阔船坞平沙，深埋 -0.45m 零浮空）
                        if (isOceanBiome)
                        {
                            float reefNoise = TerrainV6FastNoise.OpenSimplex2S(unchecked((int)PlanetSeed) ^ 0x52454546, pt.x * 0.042f, pt.y * 0.042f);
                            bool rockyCape = slopeGrade > 0.11f || reefNoise > 0.28f;
                            if (!rockyCape) continue;
                            uint shoreRollMax = slopeGrade > 0.18f ? 84u : 56u;
                            if (Lod == TerrainV6LodLevel.Lod1_Half16) shoreRollMax /= 2u;
                            if (roll > shoreRollMax) continue;
                            uint pick = (h >> 8) % 3u;
                            arch = pick == 0 ? TerrainTrimArchetypeV6.Boulder01 : (pick == 1 ? TerrainTrimArchetypeV6.CornerOut4m : TerrainTrimArchetypeV6.TJunction4m);
                            baseScale = 0.72f + ((h >> 24) & 0x3Fu) * (0.48f / 63.0f); // [0.72 .. 1.20]
                            sinkFactor = 0.45f;
                            tiltAmount = 0.14f;
                        }
                        else
                        {
                            uint shoreRollMax = 38u;
                            if (Lod == TerrainV6LodLevel.Lod1_Half16) shoreRollMax /= 2u;
                            if (roll > shoreRollMax) continue;
                            uint pick = (h >> 8) % 3u;
                            arch = pick == 0 ? (ushort)6 : (pick == 1 ? (ushort)3 : (ushort)5);
                            baseScale = 0.68f + ((h >> 24) & 0x3Fu) * (0.36f / 63.0f); // [0.68 .. 1.04]
                            sinkFactor = 0.56f;
                            tiltAmount = 0.16f;
                        }
                    }
                    else if (isSteep)
                    {
                        bool verySteepCliff = slopeGrade > 0.85f;
                        uint maxRoll = Lod == TerrainV6LodLevel.Lod0_Full32
                            ? (verySteepCliff ? 105u : 175u)
                            : (verySteepCliff ? 60u : 105u);
                        if (roll > maxRoll) continue;
                        // 陡坡：高处偏向宽大层理岩脊(0)、低矮岩板(3)、三联乱石簇(5)与少量稳重岩柱(1)，让天然层状大悬崖干净雄伟
                        uint pick = (h >> 8) % 10u;
                        if (verySteepCliff)
                        {
                            arch = pick < 4 ? (ushort)0 : (pick < 7 ? (ushort)5 : (pick < 9 ? (ushort)2 : (ushort)3));
                        }
                        else if (groundH > 4.2f)
                        {
                            arch = pick < 4 ? (ushort)0 : (pick < 6 ? (ushort)2 : (pick < 8 ? (ushort)5 : (ushort)1));
                        }
                        else
                        {
                            arch = pick < 3 ? (ushort)0 : (pick < 5 ? (ushort)2 : (pick < 8 ? (ushort)4 : (ushort)5));
                        }
                        baseScale = 0.76f + ((h >> 24) & 0x3Fu) * (0.72f / 63.0f); // [0.76 .. 1.48]
                        sinkFactor = 0.68f;
                        tiltAmount = 0.08f;
                    }
                    else if (isTalus)
                    {
                        if (roll > 64u) continue;
                        // 崖脚与滑坡裙边：低平岩板(3)、三联乱石簇(5)、圆润风化巨石(6)
                        uint pick = (h >> 8) % 3u;
                        arch = pick == 0 ? (ushort)3 : (pick == 1 ? (ushort)5 : (ushort)6);
                        baseScale = 0.65f + ((h >> 24) & 0x3Fu) * (0.58f / 63.0f); // [0.65 .. 1.23]
                        sinkFactor = 0.36f;
                        tiltAmount = 0.12f;
                    }
                    else if (biomeId == BiomeIdV6.WhiteTideBeachhead)
                    {
                        // 白潮滩头（仅运行时激活命中）：低矮棱角岩块阵列
                        if (roll > 82u) continue;
                        arch = ((h >> 8) & 1u) == 0u ? TerrainTrimArchetypeV6.CornerOut4m : TerrainTrimArchetypeV6.End2m;
                        baseScale = 0.68f + ((h >> 24) & 0x3Fu) * (0.50f / 63.0f);
                        sinkFactor = 0.42f;
                        tiltAmount = 0.08f;
                    }
                    else if (biomeId == BiomeIdV6.WastelandFringe)
                    {
                        // 荒原外延带：风蚀岩块聚簇露头
                        float windClump = TerrainV6FastNoise.OpenSimplex2S(unchecked((int)PlanetSeed) ^ 0x574C524B, pt.x * 0.048f, pt.y * 0.048f);
                        uint wlMax = windClump > 0.22f ? 52u : 18u;
                        if (roll > wlMax) continue;
                        uint pick = (h >> 8) % 4u;
                        arch = pick == 0 ? TerrainTrimArchetypeV6.StraightLow4m : (pick == 1 ? TerrainTrimArchetypeV6.CornerOut4m : (pick == 2 ? TerrainTrimArchetypeV6.CornerIn4m : TerrainTrimArchetypeV6.Boulder01));
                        baseScale = 0.66f + ((h >> 24) & 0x3Fu) * (0.54f / 63.0f);
                        sinkFactor = 0.34f;
                        tiltAmount = 0.10f;
                    }
                    else
                    {
                        // 开阔荒原极稀疏自然露头（仅低平岩板 3 与圆巨石 6，绝不堵道）
                        if (roll > 7u) continue;
                        arch = ((h >> 8) & 1u) == 0u ? (ushort)6 : (ushort)3;
                        baseScale = 0.65f + ((h >> 24) & 0x3Fu) * (0.42f / 63.0f); // [0.65 .. 1.07]
                        sinkFactor = 0.28f;
                        tiltAmount = 0.08f;
                    }

                    // 非均匀自然缩放（严格约束在 [0.65, 1.65] 区间，绝无千篇一律复制感）
                    float sx = math.clamp(baseScale * (0.86f + (((h >> 2) & 0x1Fu) * (0.28f / 31.0f))), 0.65f, 1.65f);
                    float sy = math.clamp(baseScale * (0.82f + (((h >> 7) & 0x1Fu) * (0.34f / 31.0f))), 0.65f, 1.65f);
                    float sz = math.clamp(baseScale * (0.86f + (((h >> 12) & 0x1Fu) * (0.28f / 31.0f))), 0.65f, 1.65f);

                    // 0..360° 任意角旋转 + 顺应等高线/随机微倾角（彻底告别 90° 旋转锁定）
                    float yawRad;
                    if (isSteep && (arch == 0 || arch == 2))
                    {
                        float contourRad = math.atan2(normalWS.x, normalWS.z) + 1.5707963f;
                        float jitter = (((h >> 4) & 0xFFu) * (1.0f / 255.0f) - 0.5f) * 2.2f; // ±63° 顺坡自然偏角
                        yawRad = contourRad + jitter;
                    }
                    else
                    {
                        yawRad = ((h >> 4) & 0x3FFu) * (6.2831853f / 1024.0f);
                    }

                    // 微倾角：稳重竖立、轻度贴合坡面（防陡坡岩柱歪斜外突浮空）
                    float3 blendedUp = math.normalizesafe(math.lerp(new float3(0f, 1f, 0f), normalWS, tiltAmount), new float3(0f, 1f, 0f));
                    quaternion qTilt = FromToUp(blendedUp);
                    float pitch = ((((h >> 10) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.12f;
                    float rollAng = ((((h >> 18) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.12f;
                    quaternion qFinal = math.mul(qTilt, math.mul(quaternion.RotateY(yawRad), quaternion.EulerXYZ(pitch, 0f, rollAng)));

                    // 陡坡强化下坡侧探头防护：采样下坡 1.4m 高度并向山体内缩 0.52*sx，确保 50°~64° 悬崖底边 0 悬空
                    float2 placeXZ = pt;
                    float refGroundH = groundH;
                    if (isSteep && UseContinuousField != 0)
                    {
                        float2 downDir = math.normalizesafe(new float2(normalWS.x, normalWS.z), float2.zero);
                        float probeR = 1.65f * sx;
                        float hD = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            pt.x + downDir.x * probeR, pt.y + downDir.y * probeR,
                            out _, out _, out _, out _, out _, out _, out _);
                        float hU = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            pt.x - downDir.x * probeR, pt.y - downDir.y * probeR,
                            out _, out _, out _, out _, out _, out _, out _);
                        // 严禁在孤立尖峰顶点顶“石头帽”：若沿坡双侧均显著更低则跳过该岩体
                        if (hD < groundH - 0.50f && hU < groundH - 0.35f) continue;

                        refGroundH = math.min(groundH, hD + 0.24f);
                        placeXZ -= downDir * (0.58f * sx);
                    }
                    float embedY = OriginOffset.y + refGroundH - sinkFactor * sy - 0.68f * math.min(slopeGrade, 1.5f);
                    float3 posWS = new float3(OriginOffset.x + placeXZ.x, embedY, OriginOffset.z + placeXZ.y);
                    byte wear = (byte)math.clamp((int)math.round((erosion * 0.6f + ((h >> 20) & 0x3Fu) * (0.4f / 63.0f)) * 255f), 0, 255);

                    OutTrims.Add(new TerrainPropInstance
                    {
                        PositionWS = posWS,
                        RotQuatPacked = TerrainPropPackV6.PackSmallest3(qFinal),
                        ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sx, sy),
                        ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sz, ChunkSliceIndex, 1u),
                        VisualPack = TerrainPropPackV6.PackVisual(biomeId, (byte)((h >> 8) & 0x0Fu), wear, 255),
                        AuxMeta = TerrainPropPackV6.PackAux(arch, (byte)Lod, TerrainPropPackV6.KindFlagTrim),
                    });
                }
            }

            localZones.Dispose();
        }

        private static bool GetPoissonPoint(uint seed, int gx, int gz, out float2 pt, out uint hash)
        {
            hash = TerrainV6Math.Hash(unchecked((uint)gx), unchecked((uint)gz), 0x504F4953u, seed);
            float jx = 0.14f + (hash & 0xFFu) * (0.72f / 255.0f);
            float jz = 0.14f + ((hash >> 8) & 0xFFu) * (0.72f / 255.0f);
            pt = new float2((gx + jx) * GridStep, (gz + jz) * GridStep);
            return true;
        }

        private void EstimateSyntheticSlope(int hx, int hy, int halo, out float hC, out float3 nrm, out float slopeGrade)
        {
            int idx = hy * halo + hx;
            hC = TerrainV6Height.DecodeCellHeight(TerrainCode36[idx], Semantic36[idx].HeightTierAndRelief, TierStepMeters);
            int hxL = math.max(0, hx - 1);
            int hxR = math.min(halo - 1, hx + 1);
            int hyD = math.max(0, hy - 1);
            int hyU = math.min(halo - 1, hy + 1);
            float hL = TerrainV6Height.DecodeCellHeight(TerrainCode36[hy * halo + hxL], Semantic36[hy * halo + hxL].HeightTierAndRelief, TierStepMeters);
            float hR = TerrainV6Height.DecodeCellHeight(TerrainCode36[hy * halo + hxR], Semantic36[hy * halo + hxR].HeightTierAndRelief, TierStepMeters);
            float hD = TerrainV6Height.DecodeCellHeight(TerrainCode36[hyD * halo + hx], Semantic36[hyD * halo + hx].HeightTierAndRelief, TierStepMeters);
            float hU = TerrainV6Height.DecodeCellHeight(TerrainCode36[hyU * halo + hx], Semantic36[hyU * halo + hx].HeightTierAndRelief, TierStepMeters);
            float dhdx = (hR - hL) * 0.5f;
            float dhdz = (hU - hD) * 0.5f;
            slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);
            nrm = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
        }

        private static quaternion FromToUp(float3 targetUp)
        {
            float3 up = new float3(0f, 1f, 0f);
            float d = math.dot(up, targetUp);
            if (d >= 0.9995f) return quaternion.identity;
            float3 axis = math.normalizesafe(math.cross(up, targetUp), new float3(1f, 0f, 0f));
            float angle = math.acos(math.clamp(d, -1f, 1f));
            return quaternion.AxisAngle(axis, angle);
        }
    }

    /// <summary>
    /// 贴地印花（Decal 0..7）与生态/崖脚散点（Scatter 0..7）合一 Burst Job：
    /// - 全部贴合连续起伏地表高度与坡面法线；
    /// - 弯曲道路车辙印花严格沿 Catmull-Rom 道路切线（0~360° 任意角 + 贴合坡面法线）排布，彻底告别 90° 网格车辙；
    /// - 严守 LOD0<=96 / LOD1<=16 / LOD2=0 与 NoPropScatter / MainCorridor / LandmarkFootprint 避让红线。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobEmitDecalsAndScatterV6 : IJob
    {
        public uint PlanetSeed;
        public int ChunkX;
        public int ChunkY;
        public TerrainV6LodLevel Lod;
        public int ChunkSliceIndex;
        public float TierStepMeters;
        public float3 OriginOffset;

        public byte UseContinuousField;
        public PlanetGenConfigBlittable Planet;
        public int HasOceanZone;
        public MacroZoneV6 OceanZone;

        [ReadOnly] public NativeArray<MacroZoneV6> Zones;
        [ReadOnly] public NativeHashMap<long, int2> BucketRanges;
        [ReadOnly] public NativeArray<int> BucketZoneIndices;
        [ReadOnly] public NativeArray<BiomeOverrideZone> RuntimeOverrides;

        [ReadOnly] public NativeArray<byte> TerrainCode36;
        [ReadOnly] public NativeArray<byte> Hazard32;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic36;
        public byte SkipVisualOnly; // 1 = 跳过纯视觉草海/贴花/河岸草皮发射（供 TerrainV6StaticObstacleBaker 烘焙提速）
        public NativeList<TerrainPropInstance> OutDecals;
        public NativeList<TerrainPropInstance> OutScatter;
        public NativeList<TerrainPropInstance> OutGrass;
        public NativeList<TerrainPropInstance> OutLinear;
        public NativeList<TerrainPropInstance> OutBanks;
        public NativeList<TerrainPropInstance> OutRiverBoulders;

        public void Execute()
        {
            OutDecals.Clear();
            OutScatter.Clear();
            OutGrass.Clear();
            OutLinear.Clear();
            OutBanks.Clear();
            OutRiverBoulders.Clear();
            int cap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 96 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 16 : 0);
            int grassCap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 580 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 128 : 0);
            int linearCap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 64 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 16 : 0);
            int boulderCap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 64 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 24 : 0);
            if (cap == 0) return;

            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;     // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(PlanetSeed ^ 0x4445434Cu, ChunkX, ChunkY);
            int iSeed = unchecked((int)PlanetSeed);
            float baseWx = ChunkX * (float)CS;
            float baseWz = ChunkY * (float)CS;
            float maxWx = baseWx + CS;
            float maxWz = baseWz + CS;
            int stride = Lod == TerrainV6LodLevel.Lod0_Full32 ? 2 : 4;

            var localZones = new NativeList<int>(32, Allocator.Temp);
            if (UseContinuousField != 0)
            {
                TerrainV6ContinuousField.CollectRegionZonesSorted(
                    in Zones, in BucketRanges, in BucketZoneIndices,
                    ChunkX * CS - 8, ChunkY * CS - 8, ChunkX * CS + CS + 8, ChunkY * CS + CS + 8, ref localZones);
            }
            NativeArray<int> sortedArr = localZones.AsArray();

            // ── 温带草原 / 归还谷地 25×25m 母子聚簇配套 pass：母岩脚下接地 AO 贴花（槽 5） + 3~6 块吸附小碎石（0.25~0.50x + 强制深埋 35%~45%）──
            // 同时收集附近母岩聚簇圆心供草海做自然退让，彻底消除岩石与草海的悬浮/穿模感
            var prairieMotherCenters = new NativeList<float3>(16, Allocator.Temp);
            if (UseContinuousField != 0)
            {
                int g25x0 = (int)math.floor((baseWx - 6.5f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25z0 = (int)math.floor((baseWz - 6.5f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25x1 = (int)math.floor((maxWx + 6.5f) / TerrainV6PrairieCluster.ClusterGridStep);
                int g25z1 = (int)math.floor((maxWz + 6.5f) / TerrainV6PrairieCluster.ClusterGridStep);

                for (int gz25 = g25z0; gz25 <= g25z1; gz25++)
                {
                    for (int gx25 = g25x0; gx25 <= g25x1; gx25++)
                    {
                        int cCnt = TerrainV6PrairieCluster.GetCellClusterCount(PlanetSeed, gx25, gz25);
                        for (int ci = 0; ci < cCnt; ci++)
                        {
                            TerrainV6PrairieCluster.MotherSpec m = TerrainV6PrairieCluster.EvaluateMother(PlanetSeed, gx25, gz25, ci, cCnt);
                            if (m.PosXZ.x < baseWx - 6.5f || m.PosXZ.x > maxWx + 6.5f || m.PosXZ.y < baseWz - 6.5f || m.PosXZ.y > maxWz + 6.5f) continue;

                            if (!TerrainV6PrairieCluster.IsValidMotherClusterSite(
                                in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                m.PosXZ, out float mGroundH, out float3 mNormalWS, out _, out _, out byte mBiomeId))
                            {
                                continue;
                            }

                            prairieMotherCenters.Add(new float3(m.PosXZ.x, m.PosXZ.y, m.WorldWidth * 0.50f));

                            // (1) 母岩聚簇中心脚下同步投放 1 张收紧尺寸的接地泥土/AO 压暗贴花（图集下标 5，收紧至 1.25~1.40x 母岩宽即 3.0~5.4m）
                            if (SkipVisualOnly == 0 && m.PosXZ.x >= baseWx && m.PosXZ.x < maxWx && m.PosXZ.y >= baseWz && m.PosXZ.y < maxWz && OutDecals.Length < cap)
                            {
                                int mlx = math.clamp((int)math.floor(m.PosXZ.x - baseWx), 0, CS - 1);
                                int mly = math.clamp((int)math.floor(m.PosXZ.y - baseWz), 0, CS - 1);
                                int mhIdx = (mly + Margin) * Halo + (mlx + Margin);
                                byte mCode = TerrainCode36[mhIdx];
                                byte mFlags = Semantic36[mhIdx].TacticalFlags;
                                if (mCode != TerrainCodeV6.Road && mCode != TerrainCodeV6.DeepWater &&
                                    (mFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) == 0)
                                {
                                    // Phase 3 收紧巨岩接地贴花尺寸（与软羽化贴花协同，杜绝大块暗灰方形外溢草地）
                                    float decalSize = math.clamp(m.WorldWidth * 1.12f, 2.0f, 3.6f);
                                    byte mWear = (byte)(128u + ((m.Hash >> 16) & 0x5Fu));
                                    AddInstanceAligned(
                                        ref OutDecals,
                                        new float3(OriginOffset.x + m.PosXZ.x, OriginOffset.y + mGroundH, OriginOffset.z + m.PosXZ.y),
                                        m.YawRad,
                                        mNormalWS,
                                        decalSize,
                                        1.0f,
                                        decalSize,
                                        TerrainDecalArchetypeV6.ScorchSoot,
                                        mBiomeId,
                                        0,
                                        mWear,
                                        TerrainPropPackV6.KindFlagDecal);
                                }
                            }

                            // (2) 仅在母岩周边 2.0~5.0m 吸附生成 3~6 块缩放 0.25~0.50x 的小碎石（同样强制沿 Y 深埋 35%~45%）
                            int childEmitMax = Lod == TerrainV6LodLevel.Lod0_Full32 ? m.ChildCount : math.min(2, m.ChildCount);
                            for (int k = 0; k < childEmitMax && OutRiverBoulders.Length < boulderCap; k++)
                            {
                                TerrainV6PrairieCluster.ChildSpec c = TerrainV6PrairieCluster.EvaluateChild(PlanetSeed, in m, k);
                                if (c.PosXZ.x < baseWx || c.PosXZ.x >= maxWx || c.PosXZ.y < baseWz || c.PosXZ.y >= maxWz) continue;

                                int clx = math.clamp((int)math.floor(c.PosXZ.x - baseWx), 0, CS - 1);
                                int cly = math.clamp((int)math.floor(c.PosXZ.y - baseWz), 0, CS - 1);
                                int chIdx = (cly + Margin) * Halo + (clx + Margin);
                                byte cCode = TerrainCode36[chIdx];
                                byte cFlags = Semantic36[chIdx].TacticalFlags;
                                if (cCode == TerrainCodeV6.Road || cCode == TerrainCodeV6.DeepWater || cCode == TerrainCodeV6.Ramp) continue;
                                if ((cFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) continue;

                                float cdx = c.PosXZ.x - Planet.CoreX;
                                float cdz = c.PosXZ.y - Planet.CoreY;
                                if (cdx * cdx + cdz * cdz < 25.0f * 25.0f) continue;

                                float chC = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                    c.PosXZ.x, c.PosXZ.y,
                                    out _, out float cRoadM, out _, out float cPadM,
                                    out byte cBiomeId, out _, out byte cOcean, out _, out _, out _);
                                float cWaterDepth = TerrainV6Const.DefaultWaterLevelY - chC;
                                if (cOcean != 0 || cRoadM > 0.08f || cPadM > 0.22f || cWaterDepth > 0.08f) continue;

                                // ECO-R17 子岩同样严格执行道路硬净距（严禁子石卡进车辙或压路面）
                                TerrainEcologyParamsBlittable ecoChild = TerrainEcologySharedParams.Get();
                                float childClear = math.clamp(ecoChild.RockRoadClearanceM > 0.01f ? ecoChild.RockRoadClearanceM : 0.90f, 0.50f, 2.00f);
                                TerrainV6EcologySampler.EvaluateRoadRiverContext(
                                    PlanetSeed, in Zones, in sortedArr, c.PosXZ.x, c.PosXZ.y, -cWaterDepth,
                                    out float cRoadDist, out float cRoadHW, out _, out _, out _, out _, out _);
                                if (cRoadDist < cRoadHW + c.WorldWidth * 0.50f + childClear) continue;

                                const float cEps = 0.6f;
                                float chR = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                    c.PosXZ.x + cEps, c.PosXZ.y, out _, out _, out _, out _, out _, out _, out _);
                                float chU = TerrainV6ContinuousField.EvaluatePointCore(
                                    in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                    c.PosXZ.x, c.PosXZ.y + cEps, out _, out _, out _, out _, out _, out _, out _);
                                float cdhdx = (chR - chC) / cEps;
                                float cdhdz = (chU - chC) / cEps;
                                float cSlope = math.sqrt(cdhdx * cdhdx + cdhdz * cdhdz);
                                if (cSlope > 0.62f) continue;

                                float3 cNrm = math.normalize(new float3(-cdhdx, 1.0f, -cdhdz));
                                float cRefH = chC;
                                if (cSlope > 0.08f)
                                {
                                    float2 cDown = math.normalizesafe(new float2(cNrm.x, cNrm.z), float2.zero);
                                    float cProbe = math.max(0.45f, c.WorldWidth * 0.35f);
                                    float chD = TerrainV6ContinuousField.EvaluatePointCore(
                                        in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                                        c.PosXZ.x + cDown.x * cProbe, c.PosXZ.y + cDown.y * cProbe,
                                        out _, out _, out _, out _, out _, out _, out _);
                                    cRefH = math.min(chC, chD + 0.06f);
                                }

                                float cEmbedY = OriginOffset.y + cRefH + c.PivotOffsetY;
                                float3 cUp = math.normalizesafe(math.lerp(new float3(0f, 1f, 0f), cNrm, 0.32f), new float3(0f, 1f, 0f));
                                quaternion cqTilt = FromToUpLocal(cUp);
                                float cpitch = ((((c.Hash >> 10) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.20f;
                                float croll = ((((c.Hash >> 16) & 0x3Fu) * (1.0f / 63.0f)) - 0.5f) * 0.20f;
                                quaternion cqFinal = math.mul(cqTilt, math.mul(quaternion.RotateY(c.YawRad), quaternion.EulerXYZ(cpitch, 0f, croll)));

                                byte cWear = (byte)((c.Hash >> 20) & 0xFFu);
                                AddInstanceQuat(
                                    ref OutRiverBoulders,
                                    new float3(OriginOffset.x + c.PosXZ.x, cEmbedY, OriginOffset.z + c.PosXZ.y),
                                    cqFinal,
                                    c.ScaleX,
                                    c.ScaleY,
                                    c.ScaleZ,
                                    TerrainHeroArchetypeV6.RiverBoulder,
                                    cBiomeId,
                                    0,
                                    cWear,
                                    TerrainPropPackV6.KindFlagHero);
                            }
                        }
                    }
                }
            }

            // 预采样 (sampleDim+2)x(sampleDim+2) 连续场网格，将 256*5=1,280 次 EvaluatePointCore 骤降至 18*18=324 次（提速 ~4x）
            int sampleDim = CS / stride;
            int padDim = sampleDim + 2;
            NativeArray<float> gridH = default;
            NativeArray<float> gridRoad = default;
            NativeArray<float2> gridTan = default;
            NativeArray<float> gridErosion = default;
            NativeArray<byte> gridBiome = default;
            NativeArray<byte> gridOcean = default;
            if (UseContinuousField != 0)
            {
                int totalPts = padDim * padDim;
                gridH = new NativeArray<float>(totalPts, Allocator.Temp);
                gridRoad = new NativeArray<float>(totalPts, Allocator.Temp);
                gridTan = new NativeArray<float2>(totalPts, Allocator.Temp);
                gridErosion = new NativeArray<float>(totalPts, Allocator.Temp);
                gridBiome = new NativeArray<byte>(totalPts, Allocator.Temp);
                gridOcean = new NativeArray<byte>(totalPts, Allocator.Temp);
                for (int gy = 0; gy < padDim; gy++)
                {
                    float wzS = baseWz + (gy - 1) * stride + 0.5f;
                    int rowS = gy * padDim;
                    for (int gx = 0; gx < padDim; gx++)
                    {
                        float wxS = baseWx + (gx - 1) * stride + 0.5f;
                        int pIdx = rowS + gx;
                        gridH[pIdx] = TerrainV6ContinuousField.EvaluatePointCore(
                            in Planet, PlanetSeed, HasOceanZone, in OceanZone, in Zones, in sortedArr, in RuntimeOverrides,
                            wxS, wzS,
                            out float erS, out float rmS, out float2 rtS, out _,
                            out byte bS, out _, out byte ocS, out _, out _, out _);
                        gridRoad[pIdx] = rmS;
                        gridTan[pIdx] = rtS;
                        gridErosion[pIdx] = erS;
                        gridBiome[pIdx] = bS;
                        gridOcean[pIdx] = ocS;
                    }
                }
            }

            float inv2Stride = 0.5f / stride;
            for (int sy = 0; sy < sampleDim; sy++)
            {
                int ly = sy * stride;
                int hy = ly + Margin;
                int pRow = (sy + 1) * padDim;
                for (int sx = 0; sx < sampleDim; sx++)
                {
                    int lx = sx * stride;
                    int hx = lx + Margin;
                    int hIdx = hy * Halo + hx;
                    int idx32 = ly * CS + lx;
                    byte code = TerrainCode36[hIdx];
                    ChunkSemanticCell sem = Semantic36[hIdx];
                    byte biomeId = sem.BiomeId;
                    byte flags = sem.TacticalFlags;

                    if (code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater) continue;

                    uint h = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x44533631u);
                    float wx = baseWx + lx + 0.5f;
                    float wz = baseWz + ly + 0.5f;
                    float dxCore = wx - Planet.CoreX;
                    float dzCore = wz - Planet.CoreY;
                    float distCoreSq = dxCore * dxCore + dzCore * dzCore;
                    float y;
                    float rawH;
                    float3 normalWS = new float3(0f, 1f, 0f);
                    float slopeGrade = 0f;
                    float roadMask = code == TerrainCodeV6.Road ? 1.0f : 0f;
                    float2 roadTan = new float2(0f, 1f);
                    float erosion = 0f;
                    float waterDepth = -2.0f;
                    byte isOcean = 0;

                    if (UseContinuousField != 0)
                    {
                        int pIdx = pRow + (sx + 1);
                        float hC = gridH[pIdx];
                        float wd = TerrainV6Const.DefaultWaterLevelY - hC;
                        if (wd > -0.02f) continue;

                        float dhdx = (gridH[pIdx + 1] - gridH[pIdx - 1]) * inv2Stride;
                        float dhdz = (gridH[pIdx + padDim] - gridH[pIdx - padDim]) * inv2Stride;
                        rawH = hC;
                        y = OriginOffset.y + rawH;
                        normalWS = math.normalize(new float3(-dhdx, 1.0f, -dhdz));
                        slopeGrade = math.sqrt(dhdx * dhdx + dhdz * dhdz);
                        roadMask = gridRoad[pIdx];
                        roadTan = gridTan[pIdx];
                        erosion = gridErosion[pIdx];
                        waterDepth = wd;
                        isOcean = gridOcean[pIdx];
                        biomeId = gridBiome[pIdx];
                    }
                    else
                    {
                        rawH = TerrainV6Height.DecodeCellHeight(code, sem.HeightTierAndRelief, TierStepMeters);
                        y = OriginOffset.y + rawH;
                    }

                    // 采样单一真源炮弹坑信息（彻底避开开局草原/归还谷地与近景 125m 范围）
                    float craterBowl01 = 0f;
                    float craterRim01 = 0f;
                    if (UseContinuousField != 0 && distCoreSq > 125f * 125f && !TerrainV6PrairieCluster.IsPrairieBiome(biomeId) &&
                        waterDepth < -0.45f && roadMask < 0.08f && slopeGrade < 0.45f &&
                        (flags & (TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) == 0)
                    {
                        TerrainV6ContinuousField.EvaluateShellCrater(iSeed, wx, wz, out craterBowl01, out craterRim01);
                    }

                    // 低频森林斑块噪音（乔木抱团成林，灌木依附林缘，消灭草原撒胡椒面）
                    float forestMask = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x464F5253, wx * (1.0f / 46.0f), wz * (1.0f / 46.0f));

                    float cellX = OriginOffset.x + wx;
                    float cellZ = OriginOffset.z + wz;
                    byte wear = (byte)((h >> 16) & 0xFFu);

                    if (SkipVisualOnly == 0 && OutDecals.Length < cap)
                    {
                        EmitCellDecal(hx, hy, Halo, code, biomeId, flags, cellX, y, cellZ, normalWS, slopeGrade, roadMask, roadTan, erosion, craterBowl01, h, wear);
                    }

                    if (waterDepth <= -0.08f && OutScatter.Length < cap)
                    {
                        EmitCellScatter(hx, hy, Halo, code, biomeId, flags, Hazard32[idx32], cellX, y, cellZ, wx, wz, rawH, normalWS.y, slopeGrade, roadMask, roadTan, waterDepth, isOcean, forestMask, distCoreSq, h, wear);
                    }

                    if (SkipVisualOnly == 0 && OutGrass.Length < grassCap && code != TerrainCodeV6.AcidMarsh)
                    {
                        EmitCellGrass(code, biomeId, flags, cellX, y, cellZ, wx, wz, rawH, normalWS, slopeGrade, roadMask, waterDepth, isOcean, forestMask, distCoreSq, iSeed, h, wear, in prairieMotherCenters);
                    }

                    if (OutLinear.Length < linearCap)
                    {
                        EmitCellLinear(hx, hy, Halo, code, biomeId, flags, Hazard32[idx32], cellX, y, cellZ, rawH, normalWS, slopeGrade, roadMask, roadTan, waterDepth, isOcean, craterRim01, distCoreSq, h, wear);
                    }
                    // 彻底停止投放假资产 OutBanks (EarthRiverBank 绿色海绵土坎块) 与随机撒胡椒面式 RiverBoulder
                }
            }

            prairieMotherCenters.Dispose();
            if (gridH.IsCreated)
            {
                gridH.Dispose();
                gridRoad.Dispose();
                gridTan.Dispose();
                gridErosion.Dispose();
                gridBiome.Dispose();
                gridOcean.Dispose();
            }
            localZones.Dispose();
        }

        private void EmitCellDecal(
            int hx,
            int hy,
            int halo,
            byte code,
            byte biomeId,
            byte flags,
            float x,
            float y,
            float z,
            float3 normalWS,
            float slopeGrade,
            float roadMask,
            float2 roadTan,
            float erosion,
            float craterBowl01,
            uint h,
            byte wear)
        {
            uint roll = h & 0xFFu;
            bool isJungleOrTemp = biomeId == BiomeIdV6.OvergrownJungle || biomeId == BiomeIdV6.TemperateValley;
            bool flatGround = code == TerrainCodeV6.Road || code == TerrainCodeV6.Ruin || slopeGrade > 0.16f ||
                              (flags & (TacticalFlagBits.CoverEdge | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.MainCorridor)) != 0;
            byte decalFlag = (byte)(TerrainPropPackV6.KindFlagDecal | (flatGround ? 1 : 0));

            // (a) 弯曲道路双轨车辙已升级至 PlanetGroundV6.shader 沿连续 blendW.r 无缝程序生成（彻底消灭断开黑杠补丁与路外溢出）
            if (code == TerrainCodeV6.Road || roadMask >= 0.55f)
            {
                return;
            }

            // (a2) 炮弹坑中心补焦土战痕印花（5）
            if (craterBowl01 > 0.55f && roll <= 170u)
            {
                float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                float sz = 2.8f + craterBowl01 * 1.4f;
                AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.ScorchSoot, biomeId, 0, wear, decalFlag);
                return;
            }

            // (b) 焦土战痕 = 5
            if (code == TerrainCodeV6.Scorched || code == TerrainCodeV6.Glazed)
            {
                uint scChance = biomeId == BiomeIdV6.WhiteTideBeachhead ? 195u : ((biomeId == BiomeIdV6.HeatDeathDatacity || biomeId == BiomeIdV6.FoundryOutpost) ? 165u : 140u);
                if (roll > scChance) return;
                float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                float sz = biomeId == BiomeIdV6.WhiteTideBeachhead ? (3.4f + ((h >> 20) & 0x0Fu) * 0.08f) : 3.2f;
                AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.ScorchSoot, biomeId, 0, wear, decalFlag);
                return;
            }

            // (b2) 8 大非草原生态专属贴花分流（严格不触碰 Biome 0 ReturnValley 与 Biome 9 TemperateValley！）
            if (biomeId == BiomeIdV6.WhiteTideBeachhead)
            {
                // 白潮滩头（对齐 ref_09 银白喀斯特灰岩）：严禁深色焦黑贴花/锈污/泥垢
                return;
            }
            if (biomeId == BiomeIdV6.PolarIcefield)
            {
                // 极地冰原：洁净风蚀积雪与幽蓝冰川（地热矿壳由 Shader 驱动）
                return;
            }
            if (biomeId == BiomeIdV6.RedRockDesert)
            {
                if (slopeGrade <= 0.48f && (code == TerrainCodeV6.Buildable || code == TerrainCodeV6.Coast) && roll <= 78u)
                {
                    float contourYaw = math.atan2(normalWS.x, normalWS.z);
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), contourYaw, normalWS, 3.6f, 1f, 2.8f, TerrainDecalArchetypeV6.CliffSandDrift, biomeId, 0, wear, decalFlag);
                }
                return;
            }
            if (biomeId == BiomeIdV6.ShatteredCity && slopeGrade <= 0.45f)
            {
                if (code == TerrainCodeV6.Ruin)
                {
                    if (roll <= 165u)
                    {
                        float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                        ushort arch = (roll & 1u) == 0u ? TerrainDecalArchetypeV6.ConcreteCrack : TerrainDecalArchetypeV6.RuinBrickEdge;
                        AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, 3.6f, 1f, 3.6f, arch, biomeId, 0, wear, decalFlag);
                    }
                    return;
                }
                if (code == TerrainCodeV6.Buildable && roll <= 56u)
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    ushort arch = (roll % 3u) == 0u ? TerrainDecalArchetypeV6.RuinBrickEdge : TerrainDecalArchetypeV6.ConcreteCrack;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, 3.2f, 1f, 3.2f, arch, biomeId, 0, wear, decalFlag);
                    return;
                }
            }
            if (biomeId == BiomeIdV6.FoundryOutpost && slopeGrade <= 0.45f)
            {
                uint fChance = (code == TerrainCodeV6.Ruin || (flags & TacticalFlagBits.CoverEdge) != 0 || slopeGrade >= 0.14f) ? 115u : 46u;
                if ((code == TerrainCodeV6.Buildable || code == TerrainCodeV6.Ruin) && roll <= fChance)
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    float sz = 2.8f + ((h >> 20) & 0x0Fu) * 0.10f;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.ScorchSoot, biomeId, 0, wear, decalFlag);
                    return;
                }
            }
            if (biomeId == BiomeIdV6.SedimentLake && slopeGrade <= 0.45f)
            {
                if ((code == TerrainCodeV6.Coast || code == TerrainCodeV6.Buildable || code == TerrainCodeV6.AcidMarsh) && roll <= 88u)
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    float sz = 2.6f + ((h >> 20) & 0x0Fu) * 0.12f;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.JungleMudMoss, biomeId, 0, wear, decalFlag);
                    return;
                }
            }
            if (biomeId == BiomeIdV6.HeatDeathDatacity && slopeGrade <= 0.45f)
            {
                uint hdChance = (code == TerrainCodeV6.Ruin || (flags & TacticalFlagBits.CoverEdge) != 0) ? 148u : 68u;
                if ((code == TerrainCodeV6.Buildable || code == TerrainCodeV6.Ruin) && roll <= hdChance)
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    ushort arch = (roll % 3u) == 0u ? TerrainDecalArchetypeV6.ConcreteCrack : TerrainDecalArchetypeV6.ScorchSoot;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, 3.3f, 1f, 3.3f, arch, biomeId, 0, wear, decalFlag);
                    return;
                }
            }
            if (biomeId == BiomeIdV6.WastelandFringe && slopeGrade <= 0.48f)
            {
                uint wlChance = (slopeGrade >= 0.14f || erosion > 0.20f) ? 120u : 40u;
                if ((code == TerrainCodeV6.Buildable || code == TerrainCodeV6.Coast) && roll <= wlChance)
                {
                    float contourYaw = math.atan2(normalWS.x, normalWS.z);
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), contourYaw, normalWS, 3.4f, 1f, 2.7f, TerrainDecalArchetypeV6.CliffSandDrift, biomeId, 0, wear, decalFlag);
                    return;
                }
            }
            if (biomeId == BiomeIdV6.OvergrownJungle && slopeGrade <= 0.45f && (code == TerrainCodeV6.Coast || code == TerrainCodeV6.Buildable))
            {
                if (roll <= (code == TerrainCodeV6.Coast ? 112u : 72u))
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    float sz = 2.6f + ((h >> 20) & 0x0Fu) * 0.11f;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.JungleMudMoss, biomeId, 0, wear, decalFlag);
                    return;
                }
            }

            // (c) 废墟水泥裂纹 = 2 / 碎砖边 = 7（任意角防正交重复）
            if (code == TerrainCodeV6.Ruin)
            {
                if (roll > 95u) return;
                float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                ushort arch = (flags & TacticalFlagBits.LandmarkFootprint) != 0 ? TerrainDecalArchetypeV6.ConcreteCrack : TerrainDecalArchetypeV6.RuinBrickEdge;
                AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, 3.4f, 1f, 3.4f, arch, biomeId, 0, wear, decalFlag);
                return;
            }

            if (code != TerrainCodeV6.Buildable && code != TerrainCodeV6.Coast) return;
            if (slopeGrade > 0.50f) return; // 极陡岩壁由 Shader 三平面与 3D 岩石承担，不贴漂浮平面印花

            // (d) 废墟建筑外裙碎砖 / 丛林湿泥青苔
            bool adjLandmark =
                (Semantic36[(hy + 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[(hy - 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx + 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx - 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0;
            if (adjLandmark && (flags & TacticalFlagBits.LandmarkFootprint) == 0 && roll <= 135u)
            {
                float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                ushort arch = (biomeId == BiomeIdV6.OvergrownJungle && (roll & 1u) == 0u) ? TerrainDecalArchetypeV6.JungleMudMoss : TerrainDecalArchetypeV6.RuinBrickEdge;
                AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, 3.2f, 1f, 3.2f, arch, biomeId, 0, wear, (byte)(TerrainPropPackV6.KindFlagDecal | 1));
                return;
            }

            // (e) 山脚滑坡/冲沟积沙裙（3）或温带草原/丛林自然湿泥青苔腐殖(6)与风化碎砾(7)
            if (((flags & TacticalFlagBits.CoverEdge) != 0 || slopeGrade >= 0.16f || erosion > 0.24f))
            {
                if (!isJungleOrTemp && roll <= 110u)
                {
                    float contourYaw = math.atan2(normalWS.x, normalWS.z);
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), contourYaw, normalWS, 3.4f, 1f, 2.6f, TerrainDecalArchetypeV6.CliffSandDrift, biomeId, 0, wear, decalFlag);
                    return;
                }
                if (isJungleOrTemp && roll <= (code == TerrainCodeV6.Coast ? 96u : 42u))
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    float sz = 2.4f + ((h >> 20) & 0x0Fu) * 0.11f;
                    ushort natArch = (code == TerrainCodeV6.Coast || erosion > 0.30f || (roll & 1u) == 0u)
                        ? TerrainDecalArchetypeV6.JungleMudMoss
                        : TerrainDecalArchetypeV6.RuinBrickEdge;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, natArch, biomeId, 0, wear, decalFlag);
                    return;
                }
            }

            // (f) 崖脚/坡脚/路肩边缘及草原自然湿洼岸边点缀碎石卵石(4)与零星青苔腐殖斑(6)，丰富地表细节层次
            if ((flags & TacticalFlagBits.LandmarkFootprint) == 0)
            {
                if (!isJungleOrTemp && (slopeGrade >= 0.12f || roadMask >= 0.10f) && roll <= 16u)
                {
                    float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                    float sz = 1.9f + ((h >> 20) & 0x0Fu) * 0.08f;
                    AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, TerrainDecalArchetypeV6.FlatPebbles, biomeId, 0, wear, decalFlag);
                }
                else if (isJungleOrTemp && (code == TerrainCodeV6.Coast || slopeGrade >= 0.08f || roadMask >= 0.08f || roll <= 14u))
                {
                    uint prairieDecalChance = code == TerrainCodeV6.Coast ? 72u : (roadMask >= 0.08f ? 44u : 28u);
                    if (roll <= prairieDecalChance)
                    {
                        float yaw = ((h >> 8) & 0xFFu) * (6.2831853f / 256.0f);
                        float sz = 2.0f + ((h >> 20) & 0x0Fu) * 0.10f;
                        ushort natArch = (code == TerrainCodeV6.Coast || ((h >> 16) & 3u) == 0u)
                            ? TerrainDecalArchetypeV6.FlatPebbles
                            : TerrainDecalArchetypeV6.JungleMudMoss;
                        AddInstanceAligned(ref OutDecals, new float3(x, y, z), yaw, normalWS, sz, 1f, sz, natArch, biomeId, 0, wear, decalFlag);
                    }
                }
            }
        }

        private void EmitCellScatter(
            int hx,
            int hy,
            int halo,
            byte code,
            byte biomeId,
            byte flags,
            byte hazard,
            float x,
            float y,
            float z,
            float wx,
            float wz,
            float rawH,
            float normalY,
            float slopeGrade,
            float roadMask,
            float2 roadTan,
            float waterDepth,
            byte isOcean,
            float forestMask,
            float distCoreSq,
            uint h,
            byte wear)
        {
            uint roll = (h >> 4) & 0xFFu;
            bool isJungle = biomeId == BiomeIdV6.OvergrownJungle;
            bool isTemp = biomeId == BiomeIdV6.TemperateValley;
            bool isReturn = biomeId == BiomeIdV6.ReturnValley;

            if ((flags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) return;
            if (roadMask > 0.14f || code == TerrainCodeV6.Road || code == TerrainCodeV6.Ramp || code == TerrainCodeV6.CoverWall || code == TerrainCodeV6.AcidMarsh) return;
            if (distCoreSq < 25f * 25f) return;

            // 白潮滩头 / 极地冰原 / 风蚀红岩荒漠：严格 0 植被、0 人类碎杂物（专属巨构与晶簇走 EcoProp 扩展桶）
            if (biomeId == BiomeIdV6.WhiteTideBeachhead ||
                biomeId == BiomeIdV6.PolarIcefield ||
                biomeId == BiomeIdV6.RedRockDesert)
            {
                return;
            }

            // ECO-R16 高山雪线绝生区与陡岩禁生硬门禁（100% 禁生灌木、藤蔓、树木与杂物）
            TerrainEcologyParamsBlittable ecoSc = TerrainEcologySharedParams.Get();
            float scSlopeDeg = math.degrees(math.atan(slopeGrade));
            float scSnow = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(wx, wz), rawH, normalY, in ecoSc);
            if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(rawH, scSlopeDeg, scSnow, in ecoSc)) return;

            // (a) 山脊/缓坡枯黄草簇（4）或丛林坡地灌木/藤蔓（5/6）；草原/归还谷地冲刷黄土陡坡彻底清空
            if (code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff)
            {
                if (isTemp || isReturn) return;
                if (slopeGrade > 0.72f) return; // 极陡悬崖不插立式植被
                if (roll > (isJungle ? 58u : 28u)) return;
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                float sc = 0.85f + ((h >> 20) & 0x0Fu) * 0.025f;
                ushort arch = isJungle
                    ? (((roll & 1u) == 0u) ? TerrainScatterArchetypeV6.JungleVine : TerrainScatterArchetypeV6.JungleShrub)
                    : TerrainScatterArchetypeV6.DryScrub;
                AddInstanceYaw(ref OutScatter, new float3(x, y - 0.08f, z), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // 预先判定是否邻接废墟/地标（温带/归还草原彻底清空“绿汤圆”灌木、孤立杂乱树与无关工业杂物，保持大草坡干净通透如 img_x2）
            bool adjRuinSc =
                TerrainCode36[(hy + 1) * halo + hx] == TerrainCodeV6.Ruin ||
                TerrainCode36[(hy - 1) * halo + hx] == TerrainCodeV6.Ruin ||
                TerrainCode36[hy * halo + (hx + 1)] == TerrainCodeV6.Ruin ||
                TerrainCode36[hy * halo + (hx - 1)] == TerrainCodeV6.Ruin;
            bool adjLandmark =
                (Semantic36[(hy + 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[(hy - 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx + 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx - 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0;
            bool isPrairieBio = isTemp || isReturn;
            bool isOpenPrairieSc = isPrairieBio && !adjRuinSc && !adjLandmark;

            // 开阔草原直接清零一切灌木/杂树/工业杂物，仅靠蓬松呼吸草海与 25m 母子岩簇构建大草坡质感
            if (isOpenPrairieSc) return;

            bool adjRoad =
                TerrainCode36[(hy + 1) * halo + hx] == TerrainCodeV6.Road ||
                TerrainCode36[(hy - 1) * halo + hx] == TerrainCodeV6.Road ||
                TerrainCode36[hy * halo + (hx + 1)] == TerrainCodeV6.Road ||
                TerrainCode36[hy * halo + (hx - 1)] == TerrainCodeV6.Road;

            // ── 非草原 7 大生态差异化散点分流（严格 0 影响 ReturnValley/TemperateValley；未净化区严禁绿草/绿灌木/绿树） ──
            if (biomeId == BiomeIdV6.ShatteredCity && slopeGrade < 0.36f)
            {
                if (adjRoad && roadMask >= 0.05f && roll <= 88u)
                {
                    float roadYaw = math.degrees(math.atan2(-roadTan.y, roadTan.x));
                    ushort arch = (roll % 3u) != 0u ? TerrainScatterArchetypeV6.TiltedLamp : TerrainScatterArchetypeV6.BarrelCrate;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.02f, z), roadYaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    return;
                }
                if ((code == TerrainCodeV6.Ruin || adjRuinSc || adjLandmark || (flags & TacticalFlagBits.CoverEdge) != 0) && roll <= 118u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    float sc = 0.88f + ((h >> 20) & 0x0Fu) * 0.025f;
                    uint m = roll % 4u;
                    ushort arch = m == 0u ? TerrainScatterArchetypeV6.IronSheet : (m == 1u ? TerrainScatterArchetypeV6.BarrelCrate : (m == 2u ? TerrainScatterArchetypeV6.TiltedLamp : TerrainScatterArchetypeV6.WoodFrame));
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    return;
                }
                if (code == TerrainCodeV6.Buildable && roll <= 32u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    ushort arch = (roll & 1u) == 0u ? TerrainScatterArchetypeV6.IronSheet : TerrainScatterArchetypeV6.BarrelCrate;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, 0.92f, 0.92f, 0.92f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }
            if (biomeId == BiomeIdV6.FoundryOutpost && slopeGrade < 0.36f)
            {
                if (adjRoad && roadMask >= 0.05f && roll <= 64u)
                {
                    float roadYaw = math.degrees(math.atan2(-roadTan.y, roadTan.x));
                    ushort arch = (roll & 1u) == 0u ? TerrainScatterArchetypeV6.BarrelCrate : TerrainScatterArchetypeV6.TiltedLamp;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.02f, z), roadYaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    return;
                }
                if ((code == TerrainCodeV6.Ruin || adjRuinSc || (flags & TacticalFlagBits.CoverEdge) != 0) && roll <= 112u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    uint m = roll % 3u;
                    ushort arch = m == 0u ? TerrainScatterArchetypeV6.IronSheet : (m == 1u ? TerrainScatterArchetypeV6.BarrelCrate : TerrainScatterArchetypeV6.WoodFrame);
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.04f, z), yaw, 0.96f, 0.96f, 0.96f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    return;
                }
                if (code == TerrainCodeV6.Buildable && roll <= 36u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    ushort arch = (roll & 1u) == 0u ? TerrainScatterArchetypeV6.IronSheet : TerrainScatterArchetypeV6.BarrelCrate;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.04f, z), yaw, 0.94f, 0.94f, 0.94f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }
            if (biomeId == BiomeIdV6.SedimentLake && slopeGrade < 0.42f)
            {
                // 清除原绿灌木/芦苇，改为零星废弃化工油桶/铁皮 + 枯萎干草簇
                if (waterDepth >= -1.80f && waterDepth <= -0.05f && (code == TerrainCodeV6.Coast || code == TerrainCodeV6.Buildable))
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    if (roll <= 34u)
                    {
                        ushort arch = (roll & 1u) == 0u ? TerrainScatterArchetypeV6.BarrelCrate : TerrainScatterArchetypeV6.IronSheet;
                        AddInstanceYaw(ref OutScatter, new float3(x, y - 0.04f, z), yaw, 0.95f, 0.95f, 0.95f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    }
                    else if (roll <= 86u)
                    {
                        float sc = 0.74f + ((h >> 24) & 0x0Fu) * 0.025f;
                        AddInstanceYaw(ref OutScatter, new float3(x, y - 0.04f, z), yaw, sc, sc, sc, TerrainScatterArchetypeV6.DryScrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    }
                    return;
                }
                if (code == TerrainCodeV6.Buildable && roll <= 26u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    ushort arch = roll <= 10u ? TerrainScatterArchetypeV6.BarrelCrate : TerrainScatterArchetypeV6.DryScrub;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, 0.88f, 0.88f, 0.88f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }
            if (biomeId == BiomeIdV6.HeatDeathDatacity && slopeGrade < 0.38f)
            {
                // 沿散热沟槽和服务器废墟边缘布放倾斜通信/散热柱与焦黑铁板，严格 0 绿植
                if ((code == TerrainCodeV6.Ruin || adjRuinSc || adjRoad || (flags & TacticalFlagBits.CoverEdge) != 0) && roll <= 108u)
                {
                    float yaw = adjRoad ? math.degrees(math.atan2(-roadTan.y, roadTan.x)) : ((h >> 12) & 0xFFu) * (360f / 256f);
                    ushort arch = (roll % 3u) == 0u ? TerrainScatterArchetypeV6.TiltedLamp : ((roll % 3u) == 1u ? TerrainScatterArchetypeV6.IronSheet : TerrainScatterArchetypeV6.BarrelCrate);
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, 0.96f, 0.96f, 0.96f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    return;
                }
                if (code == TerrainCodeV6.Buildable && roll <= 28u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    ushort arch = (roll & 1u) == 0u ? TerrainScatterArchetypeV6.IronSheet : TerrainScatterArchetypeV6.TiltedLamp;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, 0.92f, 0.92f, 0.92f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }
            if (biomeId == BiomeIdV6.WastelandFringe && slopeGrade < 0.38f)
            {
                if (code == TerrainCodeV6.Buildable && roll <= 20u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    float sc = 0.78f + ((h >> 24) & 0x0Fu) * 0.03f;
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, sc, sc, sc, TerrainScatterArchetypeV6.DryScrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }
            if (biomeId == BiomeIdV6.OceanShelf)
            {
                // 保持海湾沙滩干净清爽，仅高地极稀疏干草
                if (waterDepth < -2.2f && code == TerrainCodeV6.Buildable && slopeGrade < 0.34f && roll <= 10u)
                {
                    float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                    AddInstanceYaw(ref OutScatter, new float3(x, y - 0.03f, z), yaw, 0.82f, 0.82f, 0.82f, TerrainScatterArchetypeV6.DryScrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
                return;
            }

            // (b) 崖脚依附散点（斜倚锈铁皮=0、破木架=1、油桶木箱=2；草原绝不投放绿汤圆灌木）
            if ((flags & TacticalFlagBits.CoverEdge) != 0 && code == TerrainCodeV6.Buildable && slopeGrade < 0.34f)
            {
                if (isPrairieBio || roll > 62u) return;
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                float sc = 0.90f + ((h >> 20) & 0x0Fu) * 0.02f;
                ushort arch;
                if (isJungle && (roll % 3u) == 0u) arch = TerrainScatterArchetypeV6.JungleVine;
                else if (isJungle && (roll % 4u) == 1u) arch = TerrainScatterArchetypeV6.JungleShrub;
                else
                {
                    uint m = roll % 3u;
                    arch = m == 0u ? TerrainScatterArchetypeV6.IronSheet : (m == 1u ? TerrainScatterArchetypeV6.WoodFrame : TerrainScatterArchetypeV6.BarrelCrate);
                }
                AddInstanceYaw(ref OutScatter, new float3(x, y - 0.04f, z), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (c) 废墟街肩与弯路路侧：沿公路切线排布歪斜断电路灯=3、油桶木箱=2；丛林废墟墙角加攀墙藤蔓
            if ((adjLandmark || adjRuinSc) && isJungle && roll <= 135u)
            {
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                float sc = 0.92f + ((h >> 20) & 0x0Fu) * 0.025f;
                AddInstanceYaw(ref OutScatter, new float3(x, y, z), yaw, sc, sc, sc, TerrainScatterArchetypeV6.JungleVine, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }
            if (!isPrairieBio && adjRoad && roadMask >= 0.06f && roll <= 38u && slopeGrade < 0.30f)
            {
                float roadYaw = math.degrees(math.atan2(-roadTan.y, roadTan.x));
                ushort arch = (roll % 3u) != 0u ? TerrainScatterArchetypeV6.TiltedLamp : TerrainScatterArchetypeV6.BarrelCrate;
                AddInstanceYaw(ref OutScatter, new float3(x, y - 0.02f, z), roadYaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }
            if (code == TerrainCodeV6.Ruin && roll <= 26u && slopeGrade < 0.30f)
            {
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                AddInstanceYaw(ref OutScatter, new float3(x, y, z), yaw, 1f, 1f, 1f, TerrainScatterArchetypeV6.BarrelCrate, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (c2) 非草原河岸/湖岸水际灌木带（草原河谷禁止投放绿汤圆灌木，保留明亮鹅卵石滩与蓬松野草）
            bool onFreshShore = !isPrairieBio && isOcean == 0 && waterDepth >= -1.45f && waterDepth <= -0.10f && slopeGrade < 0.42f;
            if (onFreshShore && (code == TerrainCodeV6.Coast || code == TerrainCodeV6.Buildable) && roll <= 48u)
            {
                float jx = (((h >> 12) & 0x3Fu) / 63f - 0.5f) * 0.60f;
                float jz = (((h >> 18) & 0x3Fu) / 63f - 0.5f) * 0.60f;
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);
                float sc = 0.72f + ((h >> 24) & 0x0Fu) * 0.028f;
                ushort arch = (isJungle || (roll & 1u) == 0u)
                    ? TerrainScatterArchetypeV6.JungleShrub
                    : TerrainScatterArchetypeV6.DryScrub;
                AddInstanceYaw(ref OutScatter, new float3(x + jx, y - 0.05f, z + jz), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (d) 非草原自然植被（丛林抱团成林，荒漠极稀疏干草；温带草原/归还谷地彻底不撒绿球灌木与孤立杂树；严守林线 y < 12.2m）
            if (!isPrairieBio && code == TerrainCodeV6.Buildable && slopeGrade < 0.36f && y < 12.2f)
            {
                float jx = (((h >> 12) & 0x3Fu) / 63f - 0.5f) * 0.85f;
                float jz = (((h >> 18) & 0x3Fu) / 63f - 0.5f) * 0.85f;
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);

                if (isJungle)
                {
                    if (forestMask > 0.14f && roll <= 68u && !adjRoad)
                    {
                        float sc = 0.80f + ((h >> 24) & 0x1Fu) * (0.65f / 31.0f); // [0.80 .. 1.45]
                        AddInstanceYaw(ref OutScatter, new float3(x + jx, y - 0.06f, z + jz), yaw, sc, sc, sc, TerrainScatterArchetypeV6.JungleTree, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    }
                    else if (forestMask >= -0.05f && roll <= 42u)
                    {
                        float sc = 0.78f + ((h >> 24) & 0x0Fu) * 0.032f;
                        AddInstanceYaw(ref OutScatter, new float3(x + jx, y - 0.04f, z + jz), yaw, sc, sc, sc, TerrainScatterArchetypeV6.JungleShrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                    }
                }
                else if (roll <= 12u && forestMask > 0.05f)
                {
                    float sc = 0.78f + ((h >> 24) & 0x0Fu) * 0.03f;
                    AddInstanceYaw(ref OutScatter, new float3(x + jx, y - 0.03f, z + jz), yaw, sc, sc, sc, TerrainScatterArchetypeV6.DryScrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                }
            }
        }

        private void EmitCellGrass(
            byte code,
            byte biomeId,
            byte flags,
            float x,
            float y,
            float z,
            float wx,
            float wz,
            float rawH,
            float3 normalWS,
            float slopeGrade,
            float roadMask,
            float waterDepth,
            byte isOcean,
            float forestMask,
            float distCoreSq,
            int iSeed,
            uint h,
            byte wear,
            in NativeList<float3> prairieMotherCenters)
        {
            if (distCoreSq < 6.5f * 6.5f) return;
            if ((flags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) return;
            if (code == TerrainCodeV6.Road || code == TerrainCodeV6.Cliff || code == TerrainCodeV6.CoverWall || roadMask > 0.30f || slopeGrade > 0.38f) return;

            // ECO-R16 高山雪线绝生区硬门禁
            TerrainEcologyParamsBlittable ecoGr = TerrainEcologySharedParams.Get();
            float grSlopeDeg = math.degrees(math.atan(slopeGrade));
            float grSnow = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(wx, wz), rawH, normalWS.y, in ecoGr);
            if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(rawH, grSlopeDeg, grSnow, in ecoGr)) return;

            bool isTemp = biomeId == BiomeIdV6.TemperateValley;
            bool isJungle = biomeId == BiomeIdV6.OvergrownJungle;
            bool isReturn = biomeId == BiomeIdV6.ReturnValley;
            bool isPrairie = isTemp || isReturn;

            // 未净化/战区/危害/白潮/极地冰原/红岩荒漠严格禁绿草与水际芦苇（0 影响 ReturnValley/TemperateValley/OvergrownJungle）
            if (biomeId == BiomeIdV6.ShatteredCity ||
                biomeId == BiomeIdV6.FoundryOutpost ||
                biomeId == BiomeIdV6.SedimentLake ||
                biomeId == BiomeIdV6.HeatDeathDatacity ||
                biomeId == BiomeIdV6.WhiteTideBeachhead ||
                biomeId == BiomeIdV6.WastelandFringe ||
                biomeId == BiomeIdV6.PolarIcefield ||
                biomeId == BiomeIdV6.RedRockDesert)
            {
                return;
            }

            // 二期视锥高密 4 态草海流式器启用时，草原/归还谷地的草海全部交由 TerrainV6CameraGrassStreamer 接管（0 重复渲染，0 视锥外浪费）
            if (isPrairie && TerrainEcologySharedParams.IsCameraGrassStreamerActive) return;

            float invNy = 1.0f / math.max(normalWS.y, 0.35f);
            float distCore = math.sqrt(distCoreSq);
            float coreFade = math.saturate((distCore - 7.5f) / 5.5f);
            // 路缘高频自然毛边退让（避免野径两侧留出整齐直线光带，让 3D 细草叶自然啃咬土路边缘）
            float roadJitter = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x52444A54, wx * 0.42f, wz * 0.42f) * 0.08f;
            float roadFade = math.saturate((0.25f + roadJitter - roadMask) / 0.19f);
            float slopeFade = math.saturate((0.36f - slopeGrade) / 0.16f);

            // 岩石聚簇脚下紧贴自然退让：母岩核心内清空，外缘 1.0~1.5x 半径迅速柔和回接草海（不留过大秃环）
            float rockRetreat = 1.0f;
            if (isPrairie && prairieMotherCenters.Length > 0)
            {
                for (int ri = 0; ri < prairieMotherCenters.Length; ri++)
                {
                    float3 mc = prairieMotherCenters[ri];
                    float d = math.length(new float2(wx - mc.x, wz - mc.y));
                    float innerR = math.max(0.85f, mc.z * 0.92f);
                    float outerR = math.max(innerR + 1.15f, mc.z * 1.52f);
                    if (d < outerR)
                    {
                        float rW = TerrainV6FastNoise.Smoothstep(innerR, outerR, d);
                        rockRetreat = math.min(rockRetreat, rW);
                    }
                }
                if (rockRetreat < 0.06f) return;
            }

            float edgeFade = roadFade * slopeFade * coreFade * rockRetreat;

            // (1) 干燥鹅卵石沙洲岛脊心与草岛外裙点缀自然团簇 3D 野草（严守水线 +0.18m 以上，保留 2~3m 明亮干净的湿/干鹅卵石滩边，对标 img_x2）
            bool onDryGravelBar = isOcean == 0 && code == TerrainCodeV6.Coast && waterDepth >= -0.36f && waterDepth <= -0.18f && slopeGrade < 0.24f;
            if (onDryGravelBar)
            {
                float barClump = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x42415247, wx * 0.13f, wz * 0.13f) * 0.5f + 0.5f;
                float barDetail = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x42415248, wx * 0.31f, wz * 0.31f) * 0.5f + 0.5f;
                float barElevBonus = math.saturate((-waterDepth - 0.18f) * 3.5f) * 0.18f;
                float barMask = barClump * 0.72f + barDetail * 0.28f + barElevBonus;
                if (barMask > 0.46f && ((h >> 8) & 0xFFu) <= 185u)
                {
                    float ox = (((h >> 12) & 0x3Fu) / 63f - 0.5f) * 0.75f;
                    float oz = (((h >> 18) & 0x3Fu) / 63f - 0.5f) * 0.75f;
                    float subY = y - (normalWS.x * ox + normalWS.z * oz) * invNy;
                    float yaw = (h & 0xFFu) * (360f / 256f);
                    float tuftT = math.saturate((barMask - 0.46f) / 0.40f);
                    float scXZ = math.lerp(0.68f, 1.04f, tuftT) * (0.88f + ((h >> 24) & 0x0Fu) * 0.015f);
                    float scY = math.lerp(0.68f, 1.08f, tuftT) * (0.86f + ((h >> 20) & 0x0Fu) * 0.018f);
                    AddInstanceYaw(ref OutGrass, new float3(x + ox, subY - 0.04f, z + oz), yaw, scXZ, scY, scXZ, TerrainGrassArchetypeV6.MeadowGrassPatch, biomeId, 0, wear, TerrainPropPackV6.KindFlagGrass);
                }
                return;
            }

            // (2) 河岸水际芦苇：草原河谷彻底废除旧版糊状平面卡 ShoreReeds（#57 实锤根因，已由真 3D RiparianSedge 取代），丛林湖岸保留
            if (isOcean == 0 && waterDepth >= -0.68f && waterDepth <= -0.04f && (code == TerrainCodeV6.Coast || code == TerrainCodeV6.Buildable))
            {
                if (isPrairie)
                {
                    return;
                }
                int reedEmit = Lod == TerrainV6LodLevel.Lod0_Full32 ? 2 : 1;
                for (int ri = 0; ri < reedEmit; ri++)
                {
                    uint rh = TerrainV6Math.Hash(h, (uint)(ri + 1), 0u, 0x52454544u);
                    if (((rh >> 8) & 0xFFu) > 195u) continue;
                    float ox = (((rh >> 12) & 0x3Fu) / 63f - 0.5f) * 1.15f;
                    float oz = (((rh >> 18) & 0x3Fu) / 63f - 0.5f) * 1.15f;
                    float subY = y - (normalWS.x * ox + normalWS.z * oz) * invNy;
                    float yaw = (rh & 0xFFu) * (360f / 256f);
                    float sc = 0.86f + ((rh >> 24) & 0x0Fu) * 0.028f;
                    byte subWear = (byte)((rh >> 16) & 0xFFu);
                    AddInstanceYaw(ref OutGrass, new float3(x + ox, subY - 0.03f, z + oz), yaw, sc, sc, sc, TerrainGrassArchetypeV6.ShoreReeds, biomeId, 0, subWear, TerrainPropPackV6.KindFlagGrass);
                }
                return;
            }

            if (waterDepth > -0.14f || code != TerrainCodeV6.Buildable) return;
            if (!isTemp && !isJungle && !(isReturn && forestMask > -0.45f)) return;

            // (3) 连续柔软 3D 真细叶绒草海散布（适配 @mesh-assets 新 2.0~2.4m 90~105 根真实 3D 弧形细尖草叶丛，0 AlphaClip 过绘）：
            // 主草坡呈约 92% 连续柔和连绵草海（以 30m 风浪薄厚高低起伏替代硬秃洞，约 8% 轻薄呼吸区 + 路边/陡坎/母岩自然退让），控预算稳跑 90~120 FPS
            float macroWave = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x47524153, wx * 0.026f, wz * 0.026f) * 0.5f + 0.5f;
            float mesoPatch = TerrainV6FastNoise.OpenSimplex2S(iSeed ^ 0x47524D32, wx * 0.092f, wz * 0.092f) * 0.5f + 0.5f;
            float rawField = macroWave * 0.56f + mesoPatch * 0.44f;
            float breathSoft = math.lerp(0.22f, 1.0f, TerrainV6FastNoise.Smoothstep(0.14f, 0.34f, rawField));
            float organic01 = math.saturate((0.28f + macroWave * 0.44f + mesoPatch * 0.34f) * breathSoft);
            float vigor = organic01 * edgeFade;

            if (vigor < 0.08f) return;

            int emitCount;
            bool isLod1 = Lod == TerrainV6LodLevel.Lod1_Half16;
            if (!isLod1)
            {
                emitCount = isPrairie ? (vigor > 0.56f ? 2 : 1)
                    : (isJungle ? (vigor > 0.50f ? 2 : 1) : 1);
            }
            else
            {
                // LOD1 (4m 步距，中远景 55° 草坡)：按风浪浓淡投放 1~2 簇宽展 3D 草丛，无缝连绵铺展至 125m 渐隐线
                emitCount = (isPrairie && vigor > 0.64f) ? 2 : (vigor > 0.14f ? 1 : 0);
            }
            if (emitCount <= 0) return;

            float baseAng = (h & 0xFFu) * (6.2831853f / 256.0f);
            float lodScaleXZ = isLod1 ? 1.32f : 1.0f;
            float lodScaleY = isLod1 ? 1.14f : 1.0f;
            for (int si = 0; si < emitCount; si++)
            {
                uint sh = TerrainV6Math.Hash(h, (uint)(si + 1), (uint)wear, 0x47524153u);
                float ang = baseAng + si * 2.3999632f;
                float rad = emitCount == 1 ? 0f : ((isLod1 ? 1.05f : 0.66f) + (((sh >> 4) & 0x0Fu) / 15f) * (isLod1 ? 0.65f : 0.42f));
                float ox = (emitCount == 1 ? 0f : math.cos(ang) * rad) + (((sh >> 12) & 0x3Fu) / 63f - 0.5f) * (emitCount == 1 ? 1.55f : 0.74f);
                float oz = (emitCount == 1 ? 0f : math.sin(ang) * rad) + (((sh >> 18) & 0x3Fu) / 63f - 0.5f) * (emitCount == 1 ? 1.55f : 0.74f);
                float subY = y - (normalWS.x * ox + normalWS.z * oz) * invNy;
                float yaw = (sh & 0xFFu) * (360f / 256f);
                float randXZ = ((sh >> 24) & 0x0Fu) * (1.0f / 15.0f);
                float randY = ((sh >> 20) & 0x0Fu) * (1.0f / 15.0f);
                // 配合 55° 中远景立体蓬松麦浪感：整体缩放微扩 1.12x~1.18x（不增实例数，稳保 < 5.5ms / 180+ FPS）
                float scXZ = math.lerp(0.98f, 1.32f, randXZ) * math.lerp(0.86f, 1.10f, vigor) * lodScaleXZ;
                float scY = math.lerp(0.88f, 1.34f, randY) * math.lerp(0.70f, 1.16f, vigor) * lodScaleY;
                byte subWear = (byte)((sh >> 8) & 0xFFu);
                AddInstanceYaw(ref OutGrass, new float3(x + ox, subY - 0.04f, z + oz), yaw, scXZ, scY, scXZ, TerrainGrassArchetypeV6.MeadowGrassPatch, biomeId, 0, subWear, TerrainPropPackV6.KindFlagGrass);
            }
        }

        private void EmitCellLinear(
            int hx,
            int hy,
            int halo,
            byte code,
            byte biomeId,
            byte flags,
            byte hazard,
            float x,
            float y,
            float z,
            float rawH,
            float3 normalWS,
            float slopeGrade,
            float roadMask,
            float2 roadTan,
            float waterDepth,
            byte isOcean,
            float craterRim01,
            float distCoreSq,
            uint h,
            byte wear)
        {
            if (distCoreSq < 25f * 25f || isOcean != 0 || waterDepth > -0.25f) return;
            if ((flags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) return;
            if (code == TerrainCodeV6.Road || code == TerrainCodeV6.Cliff || code == TerrainCodeV6.Ramp || code == TerrainCodeV6.AcidMarsh) return;
            if (biomeId == BiomeIdV6.WhiteTideBeachhead ||
                biomeId == BiomeIdV6.PolarIcefield ||
                biomeId == BiomeIdV6.RedRockDesert) return; // 白潮/冰原/红岩荒漠：严格 0 零散街边杂物

            // ECO-R16 高山雪线绝生区硬门禁（禁止任何木栅栏/矮石墙/沙袋/残骸跑上雪山或极陡岩壁）
            TerrainEcologyParamsBlittable ecoLin = TerrainEcologySharedParams.Get();
            float linSlopeDeg = math.degrees(math.atan(slopeGrade));
            float linSnow = TerrainEcologyField.EstimateSceneSnowWeight01(new float2(x - OriginOffset.x, z - OriginOffset.z), rawH, normalWS.y, in ecoLin);
            if (TerrainEcologyField.IsInSnowOrSteepNoFloraZone(rawH, linSlopeDeg, linSnow, in ecoLin)) return;

            uint roll = (h >> 12) & 0xFFu;
            bool adjRuin =
                TerrainCode36[(hy + 1) * halo + hx] == TerrainCodeV6.Ruin ||
                TerrainCode36[(hy - 1) * halo + hx] == TerrainCodeV6.Ruin ||
                TerrainCode36[hy * halo + (hx + 1)] == TerrainCodeV6.Ruin ||
                TerrainCode36[hy * halo + (hx - 1)] == TerrainCodeV6.Ruin;
            bool isValleyBiome = biomeId == BiomeIdV6.TemperateValley || biomeId == BiomeIdV6.ReturnValley;
            bool isOpenPrairie = isValleyBiome && !adjRuin;

            // 1. 沿公路外肩（roadMask ∈ [0.16..0.36]）严格顺公路切线排布水泥护栏/路障（仅限废墟镇周边，开阔草原彻底清空野地护栏）
            if (!isOpenPrairie && roadMask >= 0.16f && roadMask <= 0.36f && slopeGrade < 0.28f)
            {
                uint barrierChance = (biomeId == BiomeIdV6.ShatteredCity || biomeId == BiomeIdV6.FoundryOutpost) ? 96u : 52u;
                if (roll <= barrierChance)
                {
                    float yaw = math.degrees(math.atan2(-roadTan.y, roadTan.x));
                    AddInstanceYaw(ref OutLinear, new float3(x, y - 0.04f, z), yaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.RoadBarrier, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    return;
                }
            }

            if (roadMask > 0.16f) return;

            // 1b. 非草原战地/都市/热寂专属线性套件（严格 0 影响 ReturnValley/TemperateValley）
            if (biomeId == BiomeIdV6.ShatteredCity && slopeGrade < 0.30f)
            {
                if (code == TerrainCodeV6.Ruin || adjRuin || (flags & TacticalFlagBits.CoverEdge) != 0)
                {
                    if (roll <= 62u)
                    {
                        float yaw = math.degrees(math.atan2(-normalWS.z, normalWS.x)) + 90f;
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.04f, z), yaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.RoadBarrier, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                    else if (roll >= 200u)
                    {
                        float yaw = (h & 0xFFu) * (360f / 256f);
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.14f, z), yaw, 0.94f, 0.94f, 0.94f, TerrainLinearArchetypeV6.BattleWreck, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                }
                return;
            }
            if (biomeId == BiomeIdV6.FoundryOutpost && slopeGrade < 0.32f)
            {
                bool onDefenseLine = adjRuin || craterRim01 > 0.18f || (flags & TacticalFlagBits.CoverEdge) != 0 ||
                                     (slopeGrade >= 0.05f && TerrainV6ContinuousField.IsTerraceRiserContour(rawH));
                if (onDefenseLine)
                {
                    float yaw = math.degrees(math.atan2(-normalWS.z, normalWS.x)) + 90f;
                    if (roll <= 52u)
                    {
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.06f, z), yaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.SandbagFence, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                    else if (roll <= 92u)
                    {
                        ushort arch = (roll & 1u) == 0u ? TerrainLinearArchetypeV6.StoneWall : TerrainLinearArchetypeV6.RoadBarrier;
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.05f, z), yaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                    else if (roll >= 224u)
                    {
                        float wYaw = (h & 0xFFu) * (360f / 256f);
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.14f, z), wYaw, 0.94f, 0.94f, 0.94f, TerrainLinearArchetypeV6.BattleWreck, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                }
                return;
            }
            if (biomeId == BiomeIdV6.HeatDeathDatacity && slopeGrade < 0.32f)
            {
                if (code == TerrainCodeV6.Ruin || adjRuin || (flags & TacticalFlagBits.CoverEdge) != 0 || slopeGrade >= 0.14f)
                {
                    if (roll <= 48u)
                    {
                        float wYaw = (h & 0xFFu) * (360f / 256f);
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.14f, z), wYaw, 0.92f, 0.92f, 0.92f, TerrainLinearArchetypeV6.BattleWreck, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                    else if (roll <= 72u)
                    {
                        float yaw = math.degrees(math.atan2(-normalWS.z, normalWS.x)) + 90f;
                        AddInstanceYaw(ref OutLinear, new float3(x, y - 0.04f, z), yaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.RoadBarrier, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                    }
                }
                return;
            }
            if (biomeId == BiomeIdV6.SedimentLake) return;

            // 2. 沿弹坑群外缘与废墟街口前沿排布战地沙袋掩体与少量战损残骸（开阔草原不放野地沙袋与残骸）
            if (!isOpenPrairie && craterRim01 > 0.24f && slopeGrade < 0.32f && distCoreSq > 24f * 24f)
            {
                if (roll <= 22u)
                {
                    float yaw = math.degrees(math.atan2(-normalWS.z, normalWS.x)) + 90f;
                    AddInstanceYaw(ref OutLinear, new float3(x, y - 0.06f, z), yaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.SandbagFence, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                }
                else if (roll >= 248u)
                {
                    float yaw = (h & 0xFFu) * (360f / 256f);
                    AddInstanceYaw(ref OutLinear, new float3(x, y - 0.14f, z), yaw, 0.92f, 0.92f, 0.92f, TerrainLinearArchetypeV6.BattleWreck, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                }
                return;
            }

            // 3. 沿梯田土坎等高线（1.15m 阶距）与废墟镇外缘排布风化干砌石墙（开阔草原连同矮石墙一并清零）
            if (isOpenPrairie) return;
            if (adjRuin && code == TerrainCodeV6.Buildable && slopeGrade < 0.28f && roll <= 44u)
            {
                float yaw = math.degrees(math.atan2(-normalWS.z, normalWS.x)) + 90f;
                ushort arch = (roll & 1u) == 0u ? TerrainLinearArchetypeV6.StoneWall : TerrainLinearArchetypeV6.SandbagFence;
                AddInstanceYaw(ref OutLinear, new float3(x, y - 0.05f, z), yaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
                return;
            }

            bool isValley = biomeId == BiomeIdV6.TemperateValley || biomeId == BiomeIdV6.ReturnValley;
            if (isValley && code == TerrainCodeV6.Buildable && slopeGrade >= 0.04f && slopeGrade <= 0.18f &&
                TerrainV6ContinuousField.IsTerraceRiserContour(rawH) && roll <= 32u)
            {
                float contourYaw = math.degrees(math.atan2(normalWS.x, normalWS.z));
                AddInstanceYaw(ref OutLinear, new float3(x, y - 0.06f, z), contourYaw, 1f, 1f, 1f, TerrainLinearArchetypeV6.StoneWall, biomeId, hazard, wear, TerrainPropPackV6.KindFlagLinear);
            }
        }

        private void AddInstanceAligned(
            ref NativeList<TerrainPropInstance> dst,
            float3 posWS,
            float yawRad,
            float3 normalWS,
            float sx,
            float sy,
            float sz,
            ushort archetypeId,
            byte biomeId,
            byte variant,
            byte wearSeed,
            byte kindFlag)
        {
            math.sincos(yawRad, out float s, out float c);
            float3 fwd = new float3(s, 0f, c);
            fwd = math.normalizesafe(fwd - normalWS * math.dot(fwd, normalWS), new float3(0f, 0f, 1f));
            quaternion q = quaternion.LookRotationSafe(fwd, normalWS);
            AddInstanceQuat(ref dst, posWS, q, sx, sy, sz, archetypeId, biomeId, variant, wearSeed, kindFlag);
        }

        private void AddInstanceYaw(
            ref NativeList<TerrainPropInstance> dst,
            float3 posWS,
            float yawDeg,
            float sx,
            float sy,
            float sz,
            ushort archetypeId,
            byte biomeId,
            byte variant,
            byte wearSeed,
            byte kindFlag)
        {
            AddInstanceQuat(ref dst, posWS, quaternion.RotateY(math.radians(yawDeg)), sx, sy, sz, archetypeId, biomeId, variant, wearSeed, kindFlag);
        }

        private static quaternion FromToUpLocal(float3 targetUp)
        {
            float3 up = new float3(0f, 1f, 0f);
            float d = math.dot(up, targetUp);
            if (d >= 0.9995f) return quaternion.identity;
            float3 axis = math.normalizesafe(math.cross(up, targetUp), new float3(1f, 0f, 0f));
            float angle = math.acos(math.clamp(d, -1f, 1f));
            return quaternion.AxisAngle(axis, angle);
        }

        private void AddInstanceQuat(
            ref NativeList<TerrainPropInstance> dst,
            float3 posWS,
            quaternion q,
            float sx,
            float sy,
            float sz,
            ushort archetypeId,
            byte biomeId,
            byte variant,
            byte wearSeed,
            byte kindFlag)
        {
            dst.Add(new TerrainPropInstance
            {
                PositionWS = posWS,
                RotQuatPacked = TerrainPropPackV6.PackSmallest3(q),
                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sx, sy),
                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sz, ChunkSliceIndex, kindFlag),
                VisualPack = TerrainPropPackV6.PackVisual(biomeId, variant, wearSeed, 255),
                AuxMeta = TerrainPropPackV6.PackAux(archetypeId, (byte)Lod, kindFlag),
            });
        }
    }

    /// <summary>
    /// 供 HotFix 调用的非泛型网格与实例构建门面（内部使用池化原生数组与 Burst 执行）。
    /// </summary>
    public static class TerrainV6MeshBuilder
    {
        public static int GridDimForLod(TerrainV6LodLevel lod)
        {
            switch (lod)
            {
                case TerrainV6LodLevel.Lod1_Half16: return 16;
                case TerrainV6LodLevel.Lod2_Coarse8: return 8;
                default: return 32;
            }
        }

        public static void BuildChunkTerrainMesh(
            byte[] terrainCode,
            ChunkSemanticCell[] semantic,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters,
            int controlSlice = 0)
        {
            if (terrainCode == null || semantic == null || targetMesh == null) return;
            if (terrainCode.Length != TerrainV6Const.ChunkCells || semantic.Length != TerrainV6Const.ChunkCells) return;

            var t36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.TempJob);
            var s36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.TempJob);
            FillHalo36From32Clamped(terrainCode, semantic, t36, s36);

            BuildChunkTerrainMeshContinuousInternal(null, 0, 0, t36, s36, lod, targetMesh, tierStepMeters, TerrainV6Const.DefaultWaterLevelY, controlSlice, null);

            t36.Dispose();
            s36.Dispose();
        }

        public static void BuildChunkTerrainMeshWithHalo(
            int chunkX,
            int chunkY,
            byte[] terrainCode34,
            ChunkSemanticCell[] semantic34,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters,
            int controlSlice = 0,
            string planetId = "earth")
        {
            if (terrainCode34 == null || semantic34 == null || targetMesh == null) return;
            if (terrainCode34.Length != TerrainV6Const.ControlCells || semantic34.Length != TerrainV6Const.ControlCells) return;

            var t36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.TempJob);
            var s36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.TempJob);
            FillHalo36From34Clamped(terrainCode34, semantic34, t36, s36);

            BuildChunkTerrainMeshContinuousInternal(null, chunkX, chunkY, t36, s36, lod, targetMesh, tierStepMeters, TerrainV6Const.DefaultWaterLevelY, controlSlice, planetId);
            t36.Dispose();
            s36.Dispose();
        }

        /// <summary>兼容 36×36 Halo 合成网格构建（plan == null 走离散解码回退）。</summary>
        public static void BuildChunkTerrainMeshWithHalo36(
            int chunkX,
            int chunkY,
            byte[] terrainCode36,
            ChunkSemanticCell[] semantic36,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY,
            int controlSlice = 0,
            string planetId = "earth")
        {
            BuildChunkTerrainMeshContinuous(null, chunkX, chunkY, terrainCode36, semantic36, lod, targetMesh, tierStepMeters, waterLevelY, controlSlice, planetId);
        }

        /// <summary>
        /// 连续自然起伏地表主构建入口：当 plan != null 时直接从 TerrainV6ContinuousField 精确求值顶点高度与平滑法线（0 块间裂隙、0 阶梯方块）。
        /// </summary>
        public static void BuildChunkTerrainMeshContinuous(
            TerrainV6MacroPlan plan,
            int chunkX,
            int chunkY,
            byte[] terrainCode36,
            ChunkSemanticCell[] semantic36,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY,
            int controlSlice = 0,
            string planetId = "earth")
        {
            if (terrainCode36 == null || semantic36 == null || targetMesh == null) return;
            if (terrainCode36.Length != TerrainV6Const.MeshHaloCells || semantic36.Length != TerrainV6Const.MeshHaloCells) return;

            var t36 = new NativeArray<byte>(terrainCode36, Allocator.TempJob);
            var s36 = new NativeArray<ChunkSemanticCell>(semantic36, Allocator.TempJob);
            BuildChunkTerrainMeshContinuousInternal(plan, chunkX, chunkY, t36, s36, lod, targetMesh, tierStepMeters, waterLevelY, controlSlice, planetId);
            t36.Dispose();
            s36.Dispose();
        }

        private static void FillHalo36From32Clamped(
            byte[] src32,
            ChunkSemanticCell[] srcSem32,
            NativeArray<byte> dst36,
            NativeArray<ChunkSemanticCell> dstSem36)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;
            const int Margin = TerrainV6Const.MeshHaloMargin;
            for (int hy = 0; hy < Halo; hy++)
            {
                int sy = math.clamp(hy - Margin, 0, CS - 1);
                int sRow = sy * CS;
                int dRow = hy * Halo;
                for (int hx = 0; hx < Halo; hx++)
                {
                    int sx = math.clamp(hx - Margin, 0, CS - 1);
                    dst36[dRow + hx] = src32[sRow + sx];
                    dstSem36[dRow + hx] = srcSem32[sRow + sx];
                }
            }
        }

        private static void FillHalo36From34Clamped(
            byte[] src34,
            ChunkSemanticCell[] srcSem34,
            NativeArray<byte> dst36,
            NativeArray<ChunkSemanticCell> dstSem36)
        {
            const int CS34 = TerrainV6Const.ControlSize;
            const int Halo = TerrainV6Const.MeshHaloSize;
            for (int hy = 0; hy < Halo; hy++)
            {
                int sy = math.clamp(hy - 1, 0, CS34 - 1);
                int sRow = sy * CS34;
                int dRow = hy * Halo;
                for (int hx = 0; hx < Halo; hx++)
                {
                    int sx = math.clamp(hx - 1, 0, CS34 - 1);
                    dst36[dRow + hx] = src34[sRow + sx];
                    dstSem36[dRow + hx] = srcSem34[sRow + sx];
                }
            }
        }

        private static void FillCodeHalo34Clamped(byte[] src32, NativeArray<byte> dst34)
        {
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.ControlSize;
            for (int hy = 0; hy < Halo; hy++)
            {
                int sy = math.clamp(hy - 1, 0, CS - 1);
                int sRow = sy * CS;
                int dRow = hy * Halo;
                for (int hx = 0; hx < Halo; hx++)
                {
                    int sx = math.clamp(hx - 1, 0, CS - 1);
                    dst34[dRow + hx] = src32[sRow + sx];
                }
            }
        }

        private static void BuildChunkTerrainMeshContinuousInternal(
            TerrainV6MacroPlan plan,
            int chunkX,
            int chunkY,
            NativeArray<byte> naCode36,
            NativeArray<ChunkSemanticCell> naSem36,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float tierStepMeters,
            float waterLevelY,
            int controlSlice,
            string planetId)
        {
            const int CS = TerrainV6Const.ChunkSize;
            int dim = GridDimForLod(lod);
            int vDim = dim + 1;
            int vertexCount = vDim * vDim;
            int indexCount = dim * dim * 6;

            var stamps = new NativeList<TerrainStampV6>(4, Allocator.TempJob);
            if (!string.IsNullOrEmpty(planetId))
            {
                float minX = chunkX * (float)CS;
                float minZ = chunkY * (float)CS;
                TerrainV6StampRegistry.CopyOverlapping(planetId, minX, minZ, minX + CS, minZ + CS, stamps);
            }
            NativeArray<TerrainStampV6> stampArr = stamps.AsArray();

            var outVerts = new NativeArray<TerrainV6Vertex>(vertexCount, Allocator.TempJob);
            var outIndices = new NativeArray<uint>(indexCount, Allocator.TempJob);

            bool useCont = plan != null && plan.IsCreated;
            NativeArray<MacroZoneV6> dummyZones = default;
            NativeHashMap<long, int2> dummyBuckets = default;
            NativeArray<int> dummyIndices = default;
            NativeArray<BiomeOverrideZone> dummyOverrides = default;
            int hasOcean = 0;
            MacroZoneV6 oceanZone = default;

            if (useCont)
            {
                TerrainV6ContinuousField.GetOceanZone(plan, out hasOcean, out oceanZone);
            }
            else
            {
                dummyZones = new NativeArray<MacroZoneV6>(0, Allocator.TempJob);
                dummyBuckets = new NativeHashMap<long, int2>(1, Allocator.TempJob);
                dummyIndices = new NativeArray<int>(0, Allocator.TempJob);
                dummyOverrides = new NativeArray<BiomeOverrideZone>(0, Allocator.TempJob);
            }

            var job = new JobBuildTerrainMeshV6Continuous
            {
                GridDim = dim,
                TierStepMeters = tierStepMeters,
                WaterLevelY = waterLevelY,
                ControlSlice = controlSlice,
                ChunkX = chunkX,
                ChunkY = chunkY,
                UseContinuousField = (byte)(useCont ? 1 : 0),
                Planet = useCont ? plan.Planet : default,
                PlanetSeed = useCont ? plan.PlanetSeed : 0u,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = useCont ? plan.Zones : dummyZones,
                BucketRanges = useCont ? plan.BucketRanges : dummyBuckets,
                BucketZoneIndices = useCont ? plan.BucketZoneIndices : dummyIndices,
                RuntimeOverrides = useCont ? plan.RuntimeBiomeOverrides.AsArray() : dummyOverrides,
                TerrainCode36 = naCode36,
                Semantic36 = naSem36,
                Stamps = stampArr,
                OutVerts = outVerts,
                OutIndices = outIndices,
            };
            job.Run();

            Mesh.MeshDataArray mda = Mesh.AllocateWritableMeshData(1);
            Mesh.MeshData md = mda[0];
            var layout = new NativeArray<VertexAttributeDescriptor>(4, Allocator.Temp);
            layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
            layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
            layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
            layout[3] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 3);
            md.SetVertexBufferParams(vertexCount, layout);
            md.SetIndexBufferParams(indexCount, IndexFormat.UInt32);
            layout.Dispose();

            md.GetVertexData<TerrainV6Vertex>().CopyFrom(outVerts);
            md.GetIndexData<uint>().CopyFrom(outIndices);
            md.subMeshCount = 1;
            md.SetSubMesh(0, new SubMeshDescriptor(0, indexCount, MeshTopology.Triangles),
                MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);

            Mesh.ApplyAndDisposeWritableMeshData(mda, targetMesh, MeshUpdateFlags.DontRecalculateBounds);
            targetMesh.bounds = new Bounds(new Vector3(16f, 12f, 16f), new Vector3(32f, 48f, 32f));

            outVerts.Dispose();
            outIndices.Dispose();
            stamps.Dispose();
            if (!useCont)
            {
                dummyZones.Dispose();
                dummyBuckets.Dispose();
                dummyIndices.Dispose();
                dummyOverrides.Dispose();
            }
        }

        public static bool BuildChunkWaterMesh(
            byte[] terrainCode,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY)
        {
            return BuildChunkWaterMesh(terrainCode, null, lod, targetMesh, waterLevelY);
        }

        public static bool BuildChunkWaterMesh(
            byte[] terrainCode,
            ChunkSemanticCell[] semantic,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY)
        {
            if (terrainCode == null || targetMesh == null) return false;
            bool isHalo34 = terrainCode.Length == TerrainV6Const.ControlCells;
            if (!isHalo34 && terrainCode.Length != TerrainV6Const.ChunkCells) return false;

            int dim = GridDimForLod(lod);
            NativeArray<byte> naCode34 = isHalo34
                ? new NativeArray<byte>(terrainCode, Allocator.TempJob)
                : new NativeArray<byte>(TerrainV6Const.ControlCells, Allocator.TempJob);
            if (!isHalo34) FillCodeHalo34Clamped(terrainCode, naCode34);

            bool hasSem34 = semantic != null && (semantic.Length == TerrainV6Const.ControlCells || semantic.Length == TerrainV6Const.ChunkCells);
            NativeArray<ChunkSemanticCell> naSem34 = hasSem34
                ? new NativeArray<ChunkSemanticCell>(TerrainV6Const.ControlCells, Allocator.TempJob)
                : new NativeArray<ChunkSemanticCell>(0, Allocator.TempJob);
            if (hasSem34)
            {
                if (semantic.Length == TerrainV6Const.ControlCells)
                {
                    naSem34.CopyFrom(semantic);
                }
                else
                {
                    const int CS = TerrainV6Const.ChunkSize;
                    const int Halo = TerrainV6Const.ControlSize;
                    for (int hy = 0; hy < Halo; hy++)
                    {
                        int sy = math.clamp(hy - 1, 0, CS - 1);
                        int sRow = sy * CS;
                        int dRow = hy * Halo;
                        for (int hx = 0; hx < Halo; hx++)
                        {
                            int sx = math.clamp(hx - 1, 0, CS - 1);
                            naSem34[dRow + hx] = semantic[sRow + sx];
                        }
                    }
                }
            }

            var outVerts = new NativeList<TerrainV6WaterVertex>((dim + 1) * (dim + 1), Allocator.TempJob);
            var outIndices = new NativeList<uint>(dim * dim * 6, Allocator.TempJob);
            var outQuad = new NativeArray<int>(1, Allocator.TempJob);
            var emptyZones = new NativeArray<MacroZoneV6>(0, Allocator.TempJob);
            var emptyBuckets = new NativeHashMap<long, int2>(1, Allocator.TempJob);
            var emptyBucketIdx = new NativeArray<int>(0, Allocator.TempJob);

            var job = new JobBuildWaterMeshV6Submerged
            {
                GridDim = dim,
                WaterLevelY = waterLevelY,
                UseFlowField = 0,
                ChunkX = 0,
                ChunkY = 0,
                PlanetSeed = 0u,
                TerrainCode34 = naCode34,
                UseSemantic34 = (byte)(hasSem34 ? 1 : 0),
                Semantic34 = naSem34,
                Zones = emptyZones,
                BucketRanges = emptyBuckets,
                BucketZoneIndices = emptyBucketIdx,
                OutVerts = outVerts,
                OutIndices = outIndices,
                OutQuadCount = outQuad,
            };
            job.Run();
            naSem34.Dispose();
            emptyZones.Dispose();
            emptyBuckets.Dispose();
            emptyBucketIdx.Dispose();

            int quads = outQuad[0];
            Mesh.MeshDataArray mda = Mesh.AllocateWritableMeshData(1);
            Mesh.MeshData md = mda[0];
            var layout = new NativeArray<VertexAttributeDescriptor>(5, Allocator.Temp);
            layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
            layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
            layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
            layout[3] = new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4);
            layout[4] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2);

            if (quads <= 0 || outVerts.Length <= 0 || outIndices.Length <= 0)
            {
                md.SetVertexBufferParams(0, layout);
                md.SetIndexBufferParams(0, IndexFormat.UInt32);
                layout.Dispose();
                md.subMeshCount = 1;
                md.SetSubMesh(0, new SubMeshDescriptor(0, 0, MeshTopology.Triangles));
                Mesh.ApplyAndDisposeWritableMeshData(mda, targetMesh, MeshUpdateFlags.DontRecalculateBounds);
            }
            else
            {
                md.SetVertexBufferParams(outVerts.Length, layout);
                md.SetIndexBufferParams(outIndices.Length, IndexFormat.UInt32);
                layout.Dispose();
                md.GetVertexData<TerrainV6WaterVertex>().CopyFrom(outVerts.AsArray());
                md.GetIndexData<uint>().CopyFrom(outIndices.AsArray());
                md.subMeshCount = 1;
                md.SetSubMesh(0, new SubMeshDescriptor(0, outIndices.Length, MeshTopology.Triangles),
                    MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                Mesh.ApplyAndDisposeWritableMeshData(mda, targetMesh, MeshUpdateFlags.DontRecalculateBounds);
                targetMesh.bounds = new Bounds(new Vector3(16f, waterLevelY, 16f), new Vector3(32f, 2f, 32f));
            }

            naCode34.Dispose();
            outVerts.Dispose();
            outIndices.Dispose();
            outQuad.Dispose();
            return quads > 0;
        }

        public static void EmitChunkInstances(
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode,
            byte[] hazard,
            ChunkSemanticCell[] semantic,
            NativeList<TerrainPropInstance> outInstances,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters)
        {
            if (!outInstances.IsCreated) return;
            outInstances.Clear();
            if (lod == TerrainV6LodLevel.Lod2_Coarse8) return;
            if (terrainCode == null || hazard == null || semantic == null) return;

            var naCode = new NativeArray<byte>(terrainCode, Allocator.TempJob);
            var naHaz = new NativeArray<byte>(hazard, Allocator.TempJob);
            var naSem = new NativeArray<ChunkSemanticCell>(semantic, Allocator.TempJob);

            var job = new JobEmitChunkInstancesV6
            {
                PlanetSeed = planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                TerrainCode = naCode,
                Hazard = naHaz,
                Semantic = naSem,
                OutInstances = outInstances,
            };
            job.Run();

            naCode.Dispose();
            naHaz.Dispose();
            naSem.Dispose();
        }
    }

    /// <summary>
    /// 供 HotFix TerrainV6WorldPresenter 零 GC 零原生容器调用的多桶实例生成与打包门面：
    /// 支持传入 TerrainV6MacroPlan 进行连续高度场驱动的泊松盘自然岩石（0..6）、沿弯道切线贴地印花（7）与生态散点（8..15）生成。
    /// </summary>
    public sealed class TerrainV6DetailBatchEmitter : IDisposable
    {
        private NativeArray<byte> _code36;
        private NativeArray<byte> _haz32;
        private NativeArray<ChunkSemanticCell> _sem36;
        private NativeList<TerrainPropInstance> _tmpTrims;
        private NativeList<TerrainPropInstance> _tmpDecals;
        private NativeList<TerrainPropInstance> _tmpScatter;
        private NativeList<TerrainPropInstance> _tmpGrass;
        private NativeList<TerrainPropInstance> _tmpLinear;
        private NativeList<TerrainPropInstance> _tmpBanks;
        private NativeList<TerrainPropInstance> _tmpRiverBoulders;
        private NativeArray<MacroZoneV6> _emptyZones;
        private NativeHashMap<long, int2> _emptyBuckets;
        private NativeArray<int> _emptyBucketIndices;
        private NativeArray<BiomeOverrideZone> _emptyOverrides;
        private bool _disposed;

        public TerrainV6DetailBatchEmitter()
        {
            _code36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _haz32 = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent);
            _sem36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _tmpTrims = new NativeList<TerrainPropInstance>(256, Allocator.Persistent);
            _tmpDecals = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
            _tmpScatter = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
            _tmpGrass = new NativeList<TerrainPropInstance>(640, Allocator.Persistent);
            _tmpLinear = new NativeList<TerrainPropInstance>(96, Allocator.Persistent);
            _tmpBanks = new NativeList<TerrainPropInstance>(64, Allocator.Persistent);
            _tmpRiverBoulders = new NativeList<TerrainPropInstance>(80, Allocator.Persistent);
            _emptyZones = new NativeArray<MacroZoneV6>(0, Allocator.Persistent);
            _emptyBuckets = new NativeHashMap<long, int2>(1, Allocator.Persistent);
            _emptyBucketIndices = new NativeArray<int>(0, Allocator.Persistent);
            _emptyOverrides = new NativeArray<BiomeOverrideZone>(0, Allocator.Persistent);
        }

        /// <summary>兼容旧签名（plan=null 走合成坡度近似）。</summary>
        public void GenerateForChunk(
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode36,
            byte[] hazard32,
            ChunkSemanticCell[] semantic36,
            Vector3 originOffset,
            out int trimCount,
            out int decalCount,
            out int scatterCount,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters)
        {
            GenerateForChunk(null, planetSeed, chunkX, chunkY, lod, sliceIndex, terrainCode36, hazard32, semantic36, originOffset, out trimCount, out decalCount, out scatterCount, tierStepMeters);
        }

        /// <summary>生产主入口：基于 TerrainV6MacroPlan 连续高度场与弯道切线生成自然岩石、贴地车辙印花与生态散点（0 托管 GC）。</summary>
        public void GenerateForChunk(
            TerrainV6MacroPlan plan,
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode36,
            byte[] hazard32,
            ChunkSemanticCell[] semantic36,
            Vector3 originOffset,
            out int trimCount,
            out int decalCount,
            out int scatterCount,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters)
        {
            trimCount = 0;
            decalCount = 0;
            scatterCount = 0;
            if (_disposed || lod == TerrainV6LodLevel.Lod2_Coarse8) return;
            if (terrainCode36 == null || hazard32 == null || semantic36 == null) return;
            if (terrainCode36.Length != TerrainV6Const.MeshHaloCells ||
                hazard32.Length != TerrainV6Const.ChunkCells ||
                semantic36.Length != TerrainV6Const.MeshHaloCells) return;

            _code36.CopyFrom(terrainCode36);
            _haz32.CopyFrom(hazard32);
            _sem36.CopyFrom(semantic36);

            bool useCont = plan != null && plan.IsCreated;
            int hasOcean = 0;
            MacroZoneV6 oceanZone = default;
            if (useCont)
            {
                TerrainV6ContinuousField.GetOceanZone(plan, out hasOcean, out oceanZone);
            }

            float3 off = new float3(originOffset.x, originOffset.y, originOffset.z);

            var trimJob = new JobEmitCliffTrimsV6
            {
                PlanetSeed = useCont ? plan.PlanetSeed : planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = off,
                UseContinuousField = (byte)(useCont ? 1 : 0),
                Planet = useCont ? plan.Planet : default,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = useCont ? plan.Zones : _emptyZones,
                BucketRanges = useCont ? plan.BucketRanges : _emptyBuckets,
                BucketZoneIndices = useCont ? plan.BucketZoneIndices : _emptyBucketIndices,
                RuntimeOverrides = useCont ? plan.RuntimeBiomeOverrides.AsArray() : _emptyOverrides,
                TerrainCode36 = _code36,
                Semantic36 = _sem36,
                OutTrims = _tmpTrims,
            };
            trimJob.Run();

            var dsJob = new JobEmitDecalsAndScatterV6
            {
                PlanetSeed = useCont ? plan.PlanetSeed : planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = off,
                UseContinuousField = (byte)(useCont ? 1 : 0),
                Planet = useCont ? plan.Planet : default,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = useCont ? plan.Zones : _emptyZones,
                BucketRanges = useCont ? plan.BucketRanges : _emptyBuckets,
                BucketZoneIndices = useCont ? plan.BucketZoneIndices : _emptyBucketIndices,
                RuntimeOverrides = useCont ? plan.RuntimeBiomeOverrides.AsArray() : _emptyOverrides,
                TerrainCode36 = _code36,
                Hazard32 = _haz32,
                Semantic36 = _sem36,
                OutDecals = _tmpDecals,
                OutScatter = _tmpScatter,
                OutGrass = _tmpGrass,
                OutLinear = _tmpLinear,
                OutBanks = _tmpBanks,
                OutRiverBoulders = _tmpRiverBoulders,
            };
            dsJob.Run();

            trimCount = _tmpTrims.Length;
            decalCount = _tmpDecals.Length;
            scatterCount = _tmpScatter.Length;
        }

        public int TrimCount => _tmpTrims.IsCreated ? _tmpTrims.Length : 0;
        public int DecalCount => _tmpDecals.IsCreated ? _tmpDecals.Length : 0;
        public int ScatterCount => _tmpScatter.IsCreated ? _tmpScatter.Length : 0;
        public int GrassCount => _tmpGrass.IsCreated ? _tmpGrass.Length : 0;
        public int LinearCount => _tmpLinear.IsCreated ? _tmpLinear.Length : 0;
        public int BankCount => _tmpBanks.IsCreated ? _tmpBanks.Length : 0;
        public int RiverBoulderCount => _tmpRiverBoulders.IsCreated ? _tmpRiverBoulders.Length : 0;

        public int CopyTrimBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpTrims, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyDecalBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpDecals, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyScatterBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpScatter, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyGrassBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpGrass, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyLinearBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpLinear, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyBankBytes(byte[] dstBuffer, int dstInstanceOffset) =>
            CopyFilteredBytes(_tmpBanks, dstBuffer, dstInstanceOffset, -1);

        public int CopyRiverBoulderBytes(byte[] dstBuffer, int dstInstanceOffset) =>
            CopyFilteredBytes(_tmpRiverBoulders, dstBuffer, dstInstanceOffset, -1);

        /// <summary>将单个 PlannedLandmarkSlot 打包为 32B TerrainPropInstance（使用连续 GroundY 与任意角 YawDegrees）。</summary>
        public static bool WriteLandmarkInstance(
            in PlannedLandmarkSlot slot,
            Vector3 originOffset,
            int sliceIndex,
            byte lod,
            byte[] dstBuffer,
            int dstInstanceOffset)
        {
            if (dstBuffer == null || dstInstanceOffset < 0 || (dstInstanceOffset + 1) * 32 > dstBuffer.Length) return false;
            // 方案 A：纯自然草原河谷单区验收跳过方块积木感 StoneArchBridge（同步不产生桥面悬空藤蔓与桥墩碰撞，保留枚举/字段与城镇废墟逻辑）
            if (slot.Category == LandmarkCategoryV6.StoneArchBridge &&
                TerrainV6PrairieCluster.IsPrairieBiome(slot.BiomeId))
            {
                return false;
            }
            float baseGroundY = math.abs(slot.GroundY) > 1e-5f
                ? slot.GroundY
                : TerrainV6Height.TierBaseMeters(slot.ElevationTier);
            float y = originOffset.y + baseGroundY;
            float yawDeg = math.abs(slot.YawDegrees) > 1e-4f ? slot.YawDegrees : (slot.Rotation90 & 3) * 90f;
            quaternion q = quaternion.RotateY(math.radians(yawDeg));
            float px = slot.OriginX + originOffset.x + 0.5f;
            float pz = slot.OriginY + originOffset.z + 0.5f;
            uint rot = TerrainPropPackV6.PackSmallest3(q);
            uint sxy = TerrainPropPackV6.PackScaleXY(1f, 1f);
            uint szf = TerrainPropPackV6.PackScaleZSliceFlags(1f, sliceIndex, TerrainPropPackV6.KindFlagLandmark);
            uint vis = TerrainPropPackV6.PackVisual(slot.BiomeOverlayId, slot.ArchetypeVariant, (byte)(slot.SeedHash & 0xFFu), 255);
            uint aux = TerrainPropPackV6.PackAux(slot.ArchetypeVariant, lod, TerrainPropPackV6.KindFlagLandmark);

            int o = dstInstanceOffset * 32;
            WriteU32LE(dstBuffer, o + 0, math.asuint(px));
            WriteU32LE(dstBuffer, o + 4, math.asuint(y));
            WriteU32LE(dstBuffer, o + 8, math.asuint(pz));
            WriteU32LE(dstBuffer, o + 12, rot);
            WriteU32LE(dstBuffer, o + 16, sxy);
            WriteU32LE(dstBuffer, o + 20, szf);
            WriteU32LE(dstBuffer, o + 24, vis);
            WriteU32LE(dstBuffer, o + 28, aux);
            return true;
        }

        private static void WriteU32LE(byte[] buf, int offset, uint val)
        {
            buf[offset] = (byte)(val & 0xFFu);
            buf[offset + 1] = (byte)((val >> 8) & 0xFFu);
            buf[offset + 2] = (byte)((val >> 16) & 0xFFu);
            buf[offset + 3] = (byte)((val >> 24) & 0xFFu);
        }

        private static int CopyFilteredBytes(NativeList<TerrainPropInstance> list, byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter)
        {
            if (!list.IsCreated || list.Length == 0 || dstBuffer == null || dstInstanceOffset < 0) return 0;
            int maxSlots = dstBuffer.Length / 32 - dstInstanceOffset;
            if (maxSlots <= 0) return 0;

            if (archetypeFilter < 0)
            {
                int n = math.min(list.Length, maxSlots);
                NativeArray<byte> src = list.AsArray().Reinterpret<byte>(32);
                NativeArray<byte>.Copy(src, 0, dstBuffer, dstInstanceOffset * 32, n * 32);
                return n;
            }

            // 零 Allocator.Temp 分配直接过滤写入目标托管数组
            NativeArray<TerrainPropInstance> arr = list.AsArray();
            int len = arr.Length;
            int written = 0;
            int baseByteOff = dstInstanceOffset * 32;
            uint filterU = (uint)archetypeFilter;
            for (int i = 0; i < len && written < maxSlots; i++)
            {
                TerrainPropInstance item = arr[i];
                if ((item.AuxMeta & 0xFFFFu) == filterU)
                {
                    int o = baseByteOff + written * 32;
                    WriteU32LE(dstBuffer, o + 0, math.asuint(item.PositionWS.x));
                    WriteU32LE(dstBuffer, o + 4, math.asuint(item.PositionWS.y));
                    WriteU32LE(dstBuffer, o + 8, math.asuint(item.PositionWS.z));
                    WriteU32LE(dstBuffer, o + 12, item.RotQuatPacked);
                    WriteU32LE(dstBuffer, o + 16, item.ScaleXY_F16x2);
                    WriteU32LE(dstBuffer, o + 20, item.ScaleZ_SliceFlags);
                    WriteU32LE(dstBuffer, o + 24, item.VisualPack);
                    WriteU32LE(dstBuffer, o + 28, item.AuxMeta);
                    written++;
                }
            }
            return written;
        }

        /// <summary>单遍分桶写出多个连续 Archetype（替代 7/8/4/2 次全列表重复扫描）。</summary>
        public static void ScatterListByArchetype(NativeList<TerrainPropInstance> list, byte[][] dstBuckets, int dstSlotBase, int archCount, int[] dstCounts)
        {
            for (int a = 0; a < archCount; a++) dstCounts[dstSlotBase + a] = 0;
            if (!list.IsCreated || list.Length == 0) return;

            NativeArray<TerrainPropInstance> arr = list.AsArray();
            int len = arr.Length;
            for (int i = 0; i < len; i++)
            {
                TerrainPropInstance item = arr[i];
                int arch = (int)(item.AuxMeta & 0xFFFFu);
                if (arch < 0 || arch >= archCount) continue;
                int slot = dstSlotBase + arch;
                byte[] buf = dstBuckets[slot];
                int cnt = dstCounts[slot];
                int o = cnt * 32;
                if (o + 32 > buf.Length) continue;
                WriteU32LE(buf, o + 0, math.asuint(item.PositionWS.x));
                WriteU32LE(buf, o + 4, math.asuint(item.PositionWS.y));
                WriteU32LE(buf, o + 8, math.asuint(item.PositionWS.z));
                WriteU32LE(buf, o + 12, item.RotQuatPacked);
                WriteU32LE(buf, o + 16, item.ScaleXY_F16x2);
                WriteU32LE(buf, o + 20, item.ScaleZ_SliceFlags);
                WriteU32LE(buf, o + 24, item.VisualPack);
                WriteU32LE(buf, o + 28, item.AuxMeta);
                dstCounts[slot] = cnt + 1;
            }
        }

        public static int CopyRawBytes(NativeList<TerrainPropInstance> list, byte[] dstBuffer) =>
            CopyFilteredBytes(list, dstBuffer, 0, -1);

        public void ScatterAllToDetailBuckets(byte[][] dstBuckets, int[] dstCounts, int trimSlotBase, int decalSlot, int scatterSlotBase, int grassSlotBase, int linearSlotBase, int bankSlot, int boulderSlot)
        {
            ScatterListByArchetype(_tmpTrims, dstBuckets, trimSlotBase, TerrainTrimArchetypeV6.Count, dstCounts);
            dstCounts[decalSlot] = CopyFilteredBytes(_tmpDecals, dstBuckets[decalSlot], 0, -1);
            ScatterListByArchetype(_tmpScatter, dstBuckets, scatterSlotBase, TerrainScatterArchetypeV6.Count, dstCounts);
            ScatterListByArchetype(_tmpGrass, dstBuckets, grassSlotBase, TerrainGrassArchetypeV6.Count, dstCounts);
            ScatterListByArchetype(_tmpLinear, dstBuckets, linearSlotBase, TerrainLinearArchetypeV6.Count, dstCounts);
            dstCounts[bankSlot] = CopyFilteredBytes(_tmpBanks, dstBuckets[bankSlot], 0, -1);
            dstCounts[boulderSlot] = CopyFilteredBytes(_tmpRiverBoulders, dstBuckets[boulderSlot], 0, -1);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_code36.IsCreated) _code36.Dispose();
            if (_haz32.IsCreated) _haz32.Dispose();
            if (_sem36.IsCreated) _sem36.Dispose();
            if (_tmpTrims.IsCreated) _tmpTrims.Dispose();
            if (_tmpDecals.IsCreated) _tmpDecals.Dispose();
            if (_tmpScatter.IsCreated) _tmpScatter.Dispose();
            if (_tmpGrass.IsCreated) _tmpGrass.Dispose();
            if (_tmpLinear.IsCreated) _tmpLinear.Dispose();
            if (_tmpBanks.IsCreated) _tmpBanks.Dispose();
            if (_tmpRiverBoulders.IsCreated) _tmpRiverBoulders.Dispose();
            if (_emptyZones.IsCreated) _emptyZones.Dispose();
            if (_emptyBuckets.IsCreated) _emptyBuckets.Dispose();
            if (_emptyBucketIndices.IsCreated) _emptyBucketIndices.Dispose();
            if (_emptyOverrides.IsCreated) _emptyOverrides.Dispose();
        }
    }

    /// <summary>
    /// AOT 侧 32B 实例累加器（将 NativeList/NativeArray 原生内存完全封装在 Main/Sim，HotFix 层零原生容器引用）。
    /// </summary>
    public sealed class TerrainV6PropAccumulator : IDisposable
    {
        private NativeList<TerrainPropInstance> _all;
        private NativeList<TerrainPropInstance> _chunkTmp;
        private bool _disposed;

        public int Count => _all.IsCreated ? _all.Length : 0;

        public TerrainV6PropAccumulator(int initialCapacity = 1024)
        {
            _all = new NativeList<TerrainPropInstance>(math.max(64, initialCapacity), Allocator.Persistent);
            _chunkTmp = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
        }

        public void Clear()
        {
            if (_all.IsCreated) _all.Clear();
        }

        public void AppendChunk(
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode,
            byte[] hazard,
            ChunkSemanticCell[] semantic,
            int maxTotalInstances)
        {
            if (_disposed || !_all.IsCreated || _all.Length >= maxTotalInstances) return;
            TerrainV6MeshBuilder.EmitChunkInstances(planetSeed, chunkX, chunkY, lod, sliceIndex, terrainCode, hazard, semantic, _chunkTmp);
            for (int i = 0; i < _chunkTmp.Length && _all.Length < maxTotalInstances; i++)
            {
                _all.Add(_chunkTmp[i]);
            }
        }

        public int CopyPackedBytes(byte[] dstBuffer)
        {
            if (_disposed || !_all.IsCreated || dstBuffer == null || _all.Length == 0) return 0;
            int maxByBuf = dstBuffer.Length / 32;
            int copyCount = math.min(_all.Length, maxByBuf);
            if (copyCount <= 0) return 0;
            NativeArray<byte> srcBytes = _all.AsArray().Reinterpret<byte>(32);
            NativeArray<byte>.Copy(srcBytes, 0, dstBuffer, 0, copyCount * 32);
            return copyCount;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_all.IsCreated) _all.Dispose();
            if (_chunkTmp.IsCreated) _chunkTmp.Dispose();
        }
    }

    /// <summary>
    /// 异步并行 Chunk 网格 + 水体 + 全 24 槽位实例构建环（AOT 侧完全封装原生缓冲与 JobHandle）：
    /// 将原本在主线程同步阻塞 ~5.5ms/块的 4 个 Burst Job 全部下放 Worker 线程并行执行，主线程仅做轻量 MeshData 上传与单遍分桶写出（<0.4ms/块）。
    /// </summary>
    public sealed class TerrainV6ChunkBuildRing : IDisposable
    {
        public sealed class BuildSlot
        {
            public bool InUse;
            public long ChunkKey;
            public int ChunkX;
            public int ChunkY;
            public TerrainV6LodLevel Lod;
            public int Stamp;
            public int ControlSlice;
            public int VertexCount;
            public int IndexCount;
            public bool HasFormalBuckets;
            public bool GroundShadowCast;
            public JobHandle Handle;

            public NativeArray<byte> Code36;
            public NativeArray<byte> Code34;
            public NativeArray<byte> Haz32;
            public NativeArray<ChunkSemanticCell> Sem36;
            public NativeArray<ChunkSemanticCell> Sem34;
            public NativeList<TerrainStampV6> Stamps;

            public NativeArray<TerrainV6Vertex> OutVerts;
            public NativeArray<uint> OutIndices;
            public NativeList<TerrainV6WaterVertex> OutWaterVerts;
            public NativeList<uint> OutWaterIndices;
            public NativeArray<int> OutWaterQuad;

            public NativeList<TerrainPropInstance> OutTrims;
            public NativeList<TerrainPropInstance> OutDecals;
            public NativeList<TerrainPropInstance> OutScatter;
            public NativeList<TerrainPropInstance> OutGrass;
            public NativeList<TerrainPropInstance> OutLinear;
            public NativeList<TerrainPropInstance> OutBanks;
            public NativeList<TerrainPropInstance> OutRiverBoulders;

            public Color32[] Control34Copy = new Color32[TerrainV6Const.ControlCells];
            public Color32[] Blend34Copy = new Color32[TerrainV6Const.ControlCells];
        }

        private readonly BuildSlot[] _slots;
        private readonly NativeArray<MacroZoneV6> _emptyZones;
        private readonly NativeHashMap<long, int2> _emptyBuckets;
        private readonly NativeArray<int> _emptyBucketIndices;
        private readonly NativeArray<BiomeOverrideZone> _emptyOverrides;
        private TerrainV6MacroPlan _cachedOceanPlan;
        private int _cachedHasOcean;
        private MacroZoneV6 _cachedOceanZone;
        private bool _disposed;

        public int SlotCapacity => _slots.Length;

        public int InFlightCount
        {
            get
            {
                int n = 0;
                for (int i = 0; i < _slots.Length; i++) if (_slots[i].InUse) n++;
                return n;
            }
        }

        public TerrainV6ChunkBuildRing(int slotCount = 6)
        {
            int count = slotCount < 1 ? 1 : slotCount;
            _slots = new BuildSlot[count];
            for (int i = 0; i < count; i++)
            {
                _slots[i] = new BuildSlot
                {
                    Code36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.Persistent),
                    Code34 = new NativeArray<byte>(TerrainV6Const.ControlCells, Allocator.Persistent),
                    Haz32 = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent),
                    Sem36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.Persistent),
                    Sem34 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.ControlCells, Allocator.Persistent),
                    Stamps = new NativeList<TerrainStampV6>(4, Allocator.Persistent),
                    OutVerts = new NativeArray<TerrainV6Vertex>(33 * 33, Allocator.Persistent),
                    OutIndices = new NativeArray<uint>(32 * 32 * 6, Allocator.Persistent),
                    OutWaterVerts = new NativeList<TerrainV6WaterVertex>(33 * 33, Allocator.Persistent),
                    OutWaterIndices = new NativeList<uint>(32 * 32 * 6, Allocator.Persistent),
                    OutWaterQuad = new NativeArray<int>(1, Allocator.Persistent),
                    OutTrims = new NativeList<TerrainPropInstance>(256, Allocator.Persistent),
                    OutDecals = new NativeList<TerrainPropInstance>(128, Allocator.Persistent),
                    OutScatter = new NativeList<TerrainPropInstance>(128, Allocator.Persistent),
                    OutGrass = new NativeList<TerrainPropInstance>(640, Allocator.Persistent),
                    OutLinear = new NativeList<TerrainPropInstance>(96, Allocator.Persistent),
                    OutBanks = new NativeList<TerrainPropInstance>(64, Allocator.Persistent),
                    OutRiverBoulders = new NativeList<TerrainPropInstance>(80, Allocator.Persistent),
                };
            }
            _emptyZones = new NativeArray<MacroZoneV6>(0, Allocator.Persistent);
            _emptyBuckets = new NativeHashMap<long, int2>(1, Allocator.Persistent);
            _emptyBucketIndices = new NativeArray<int>(0, Allocator.Persistent);
            _emptyOverrides = new NativeArray<BiomeOverrideZone>(0, Allocator.Persistent);
        }

        public bool TryGetCompletedSlot(out int slotIndex)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].InUse && _slots[i].Handle.IsCompleted)
                {
                    slotIndex = i;
                    return true;
                }
            }
            slotIndex = -1;
            return false;
        }

        public BuildSlot GetSlot(int slotIndex) => _slots[slotIndex];

        public int TrySchedule(
            TerrainV6MacroPlan plan,
            long chunkKey,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int stamp,
            int controlSlice,
            bool hasFormalBuckets,
            bool groundShadowCast,
            string planetId,
            Vector3 originOffset,
            byte[] code36,
            byte[] code34,
            byte[] haz32,
            ChunkSemanticCell[] sem36,
            Color32[] controlPixels34,
            Color32[] blendPixels34,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY)
        {
            if (_disposed) return -1;
            int free = -1;
            for (int i = 0; i < _slots.Length; i++)
            {
                if (!_slots[i].InUse) { free = i; break; }
            }
            if (free < 0) return -1;

            BuildSlot s = _slots[free];
            s.InUse = true;
            s.ChunkKey = chunkKey;
            s.ChunkX = chunkX;
            s.ChunkY = chunkY;
            s.Lod = lod;
            s.Stamp = stamp;
            s.ControlSlice = controlSlice;
            s.HasFormalBuckets = hasFormalBuckets;
            s.GroundShadowCast = groundShadowCast;

            int dim = TerrainV6MeshBuilder.GridDimForLod(lod);
            s.VertexCount = (dim + 1) * (dim + 1);
            s.IndexCount = dim * dim * 6;

            s.Code36.CopyFrom(code36);
            s.Code34.CopyFrom(code34);
            s.Haz32.CopyFrom(haz32);
            s.Sem36.CopyFrom(sem36);
            for (int hy = 0; hy < TerrainV6Const.ControlSize; hy++)
            {
                int srcRow = (hy + 1) * TerrainV6Const.MeshHaloSize + 1;
                int dstRow = hy * TerrainV6Const.ControlSize;
                for (int hx = 0; hx < TerrainV6Const.ControlSize; hx++)
                {
                    s.Sem34[dstRow + hx] = sem36[srcRow + hx];
                }
            }
            Array.Copy(controlPixels34, s.Control34Copy, TerrainV6Const.ControlCells);
            Array.Copy(blendPixels34, s.Blend34Copy, TerrainV6Const.ControlCells);

            s.Stamps.Clear();
            if (!string.IsNullOrEmpty(planetId))
            {
                const int CS = TerrainV6Const.ChunkSize;
                float minX = chunkX * (float)CS;
                float minZ = chunkY * (float)CS;
                TerrainV6StampRegistry.CopyOverlapping(planetId, minX, minZ, minX + CS, minZ + CS, s.Stamps);
            }

            bool useCont = plan != null && plan.IsCreated;
            int hasOcean = 0;
            MacroZoneV6 oceanZone = default;
            if (useCont)
            {
                if (!ReferenceEquals(plan, _cachedOceanPlan))
                {
                    TerrainV6ContinuousField.GetOceanZone(plan, out _cachedHasOcean, out _cachedOceanZone);
                    _cachedOceanPlan = plan;
                }
                hasOcean = _cachedHasOcean;
                oceanZone = _cachedOceanZone;
            }

            NativeArray<MacroZoneV6> zones = useCont ? plan.Zones : _emptyZones;
            NativeHashMap<long, int2> bRanges = useCont ? plan.BucketRanges : _emptyBuckets;
            NativeArray<int> bIdx = useCont ? plan.BucketZoneIndices : _emptyBucketIndices;
            NativeArray<BiomeOverrideZone> overrides = useCont ? plan.RuntimeBiomeOverrides.AsArray() : _emptyOverrides;
            PlanetGenConfigBlittable pCfg = useCont ? plan.Planet : default;
            uint pSeed = useCont ? plan.PlanetSeed : 0u;
            float3 off = new float3(originOffset.x, originOffset.y, originOffset.z);

            var groundJob = new JobBuildTerrainMeshV6Continuous
            {
                GridDim = dim,
                TierStepMeters = tierStepMeters,
                WaterLevelY = waterLevelY,
                ControlSlice = controlSlice,
                ChunkX = chunkX,
                ChunkY = chunkY,
                UseContinuousField = (byte)(useCont ? 1 : 0),
                Planet = pCfg,
                PlanetSeed = pSeed,
                HasOceanZone = hasOcean,
                OceanZone = oceanZone,
                Zones = zones,
                BucketRanges = bRanges,
                BucketZoneIndices = bIdx,
                RuntimeOverrides = overrides,
                TerrainCode36 = s.Code36,
                Semantic36 = s.Sem36,
                Stamps = s.Stamps.AsArray(),
                OutVerts = s.OutVerts,
                OutIndices = s.OutIndices,
            };
            JobHandle hGround = groundJob.Schedule();

            var waterJob = new JobBuildWaterMeshV6Submerged
            {
                GridDim = dim,
                WaterLevelY = waterLevelY,
                UseFlowField = (byte)(useCont ? 1 : 0),
                ChunkX = chunkX,
                ChunkY = chunkY,
                PlanetSeed = pSeed,
                TerrainCode34 = s.Code34,
                UseSemantic34 = 1,
                Semantic34 = s.Sem34,
                Zones = zones,
                BucketRanges = bRanges,
                BucketZoneIndices = bIdx,
                OutVerts = s.OutWaterVerts,
                OutIndices = s.OutWaterIndices,
                OutQuadCount = s.OutWaterQuad,
            };
            JobHandle hWater = waterJob.Schedule();

            JobHandle combined = JobHandle.CombineDependencies(hGround, hWater);

            if (hasFormalBuckets && lod != TerrainV6LodLevel.Lod2_Coarse8)
            {
                var trimJob = new JobEmitCliffTrimsV6
                {
                    PlanetSeed = pSeed,
                    ChunkX = chunkX,
                    ChunkY = chunkY,
                    Lod = lod,
                    ChunkSliceIndex = controlSlice,
                    TierStepMeters = tierStepMeters,
                    OriginOffset = off,
                    UseContinuousField = (byte)(useCont ? 1 : 0),
                    Planet = pCfg,
                    HasOceanZone = hasOcean,
                    OceanZone = oceanZone,
                    Zones = zones,
                    BucketRanges = bRanges,
                    BucketZoneIndices = bIdx,
                    RuntimeOverrides = overrides,
                    TerrainCode36 = s.Code36,
                    Semantic36 = s.Sem36,
                    OutTrims = s.OutTrims,
                };
                JobHandle hTrim = trimJob.Schedule();

                var dsJob = new JobEmitDecalsAndScatterV6
                {
                    PlanetSeed = pSeed,
                    ChunkX = chunkX,
                    ChunkY = chunkY,
                    Lod = lod,
                    ChunkSliceIndex = controlSlice,
                    TierStepMeters = tierStepMeters,
                    OriginOffset = off,
                    UseContinuousField = (byte)(useCont ? 1 : 0),
                    Planet = pCfg,
                    HasOceanZone = hasOcean,
                    OceanZone = oceanZone,
                    Zones = zones,
                    BucketRanges = bRanges,
                    BucketZoneIndices = bIdx,
                    RuntimeOverrides = overrides,
                    TerrainCode36 = s.Code36,
                    Hazard32 = s.Haz32,
                    Semantic36 = s.Sem36,
                    OutDecals = s.OutDecals,
                    OutScatter = s.OutScatter,
                    OutGrass = s.OutGrass,
                    OutLinear = s.OutLinear,
                    OutBanks = s.OutBanks,
                    OutRiverBoulders = s.OutRiverBoulders,
                };
                JobHandle hDs = dsJob.Schedule();
                combined = JobHandle.CombineDependencies(combined, JobHandle.CombineDependencies(hTrim, hDs));
            }
            else
            {
                s.OutTrims.Clear();
                s.OutDecals.Clear();
                s.OutScatter.Clear();
                s.OutGrass.Clear();
                s.OutLinear.Clear();
                s.OutBanks.Clear();
                s.OutRiverBoulders.Clear();
            }

            s.Handle = combined;
            JobHandle.ScheduleBatchedJobs();
            return free;
        }

        public void CompleteDiscard(int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= _slots.Length) return;
            BuildSlot s = _slots[slotIndex];
            if (!s.InUse) return;
            s.Handle.Complete();
            s.InUse = false;
        }

        public void CompleteApply(
            int slotIndex,
            int finalControlSlice,
            Mesh groundMesh,
            Mesh waterMesh,
            out bool hasWater,
            byte[][] dstDetailBuckets,
            int[] dstDetailCounts,
            int trimSlotBase,
            int decalSlot,
            int scatterSlotBase,
            int grassSlotBase,
            int linearSlotBase,
            int bankSlot,
            int boulderSlot,
            float waterLevelY = TerrainV6Const.DefaultWaterLevelY)
        {
            hasWater = false;
            BuildSlot s = _slots[slotIndex];
            s.Handle.Complete();

            // 覆盖写入最终分配到的真实 controlSlice（如果调度时与落盘时一致则几乎零额外成本）
            if (finalControlSlice != s.ControlSlice)
            {
                NativeArray<TerrainV6Vertex> verts = s.OutVerts;
                for (int i = 0; i < s.VertexCount; i++)
                {
                    TerrainV6Vertex v = verts[i];
                    v.Uv.z = finalControlSlice;
                    verts[i] = v;
                }
                PatchSliceFlag(s.OutTrims, finalControlSlice);
                PatchSliceFlag(s.OutDecals, finalControlSlice);
                PatchSliceFlag(s.OutScatter, finalControlSlice);
                PatchSliceFlag(s.OutGrass, finalControlSlice);
                PatchSliceFlag(s.OutLinear, finalControlSlice);
                PatchSliceFlag(s.OutBanks, finalControlSlice);
                PatchSliceFlag(s.OutRiverBoulders, finalControlSlice);
            }

            // 应用地表网格
            if (groundMesh != null)
            {
                Mesh.MeshDataArray mda = Mesh.AllocateWritableMeshData(1);
                Mesh.MeshData md = mda[0];
                var layout = new NativeArray<VertexAttributeDescriptor>(4, Allocator.Temp);
                layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
                layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
                layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
                layout[3] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 3);
                md.SetVertexBufferParams(s.VertexCount, layout);
                md.SetIndexBufferParams(s.IndexCount, IndexFormat.UInt32);
                layout.Dispose();
                NativeArray<TerrainV6Vertex>.Copy(s.OutVerts, 0, md.GetVertexData<TerrainV6Vertex>(), 0, s.VertexCount);
                NativeArray<uint>.Copy(s.OutIndices, 0, md.GetIndexData<uint>(), 0, s.IndexCount);
                md.subMeshCount = 1;
                md.SetSubMesh(0, new SubMeshDescriptor(0, s.IndexCount, MeshTopology.Triangles),
                    MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                Mesh.ApplyAndDisposeWritableMeshData(mda, groundMesh, MeshUpdateFlags.DontRecalculateBounds);
                groundMesh.bounds = new Bounds(new Vector3(16f, 12f, 16f), new Vector3(32f, 48f, 32f));
            }

            // 应用水面网格
            int quads = s.OutWaterQuad[0];
            hasWater = quads > 0 && s.OutWaterVerts.Length > 0 && s.OutWaterIndices.Length > 0;
            if (waterMesh != null)
            {
                Mesh.MeshDataArray mda = Mesh.AllocateWritableMeshData(1);
                Mesh.MeshData md = mda[0];
                var layout = new NativeArray<VertexAttributeDescriptor>(5, Allocator.Temp);
                layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
                layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
                layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
                layout[3] = new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4);
                layout[4] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2);
                if (!hasWater)
                {
                    md.SetVertexBufferParams(0, layout);
                    md.SetIndexBufferParams(0, IndexFormat.UInt32);
                    layout.Dispose();
                    md.subMeshCount = 1;
                    md.SetSubMesh(0, new SubMeshDescriptor(0, 0, MeshTopology.Triangles));
                    Mesh.ApplyAndDisposeWritableMeshData(mda, waterMesh, MeshUpdateFlags.DontRecalculateBounds);
                }
                else
                {
                    md.SetVertexBufferParams(s.OutWaterVerts.Length, layout);
                    md.SetIndexBufferParams(s.OutWaterIndices.Length, IndexFormat.UInt32);
                    layout.Dispose();
                    md.GetVertexData<TerrainV6WaterVertex>().CopyFrom(s.OutWaterVerts.AsArray());
                    md.GetIndexData<uint>().CopyFrom(s.OutWaterIndices.AsArray());
                    md.subMeshCount = 1;
                    md.SetSubMesh(0, new SubMeshDescriptor(0, s.OutWaterIndices.Length, MeshTopology.Triangles),
                        MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
                    Mesh.ApplyAndDisposeWritableMeshData(mda, waterMesh, MeshUpdateFlags.DontRecalculateBounds);
                    waterMesh.bounds = new Bounds(new Vector3(16f, waterLevelY, 16f), new Vector3(32f, 2f, 32f));
                }
            }

            if (s.HasFormalBuckets && s.Lod != TerrainV6LodLevel.Lod2_Coarse8 && dstDetailBuckets != null && dstDetailCounts != null)
            {
                TerrainV6DetailBatchEmitter.ScatterListByArchetype(s.OutTrims, dstDetailBuckets, trimSlotBase, TerrainTrimArchetypeV6.Count, dstDetailCounts);
                dstDetailCounts[decalSlot] = TerrainV6DetailBatchEmitter.CopyRawBytes(s.OutDecals, dstDetailBuckets[decalSlot]);
                TerrainV6DetailBatchEmitter.ScatterListByArchetype(s.OutScatter, dstDetailBuckets, scatterSlotBase, TerrainScatterArchetypeV6.Count, dstDetailCounts);
                TerrainV6DetailBatchEmitter.ScatterListByArchetype(s.OutGrass, dstDetailBuckets, grassSlotBase, TerrainGrassArchetypeV6.Count, dstDetailCounts);
                TerrainV6DetailBatchEmitter.ScatterListByArchetype(s.OutLinear, dstDetailBuckets, linearSlotBase, TerrainLinearArchetypeV6.Count, dstDetailCounts);
                dstDetailCounts[bankSlot] = TerrainV6DetailBatchEmitter.CopyRawBytes(s.OutBanks, dstDetailBuckets[bankSlot]);
                dstDetailCounts[boulderSlot] = TerrainV6DetailBatchEmitter.CopyRawBytes(s.OutRiverBoulders, dstDetailBuckets[boulderSlot]);
            }

            s.InUse = false;
        }

        private static void PatchSliceFlag(NativeList<TerrainPropInstance> list, int sliceIndex)
        {
            if (!list.IsCreated || list.Length == 0) return;
            uint sliceBits = ((uint)math.clamp(sliceIndex, 0, 1023)) << 16;
            for (int i = 0; i < list.Length; i++)
            {
                TerrainPropInstance item = list[i];
                uint low16 = item.ScaleZ_SliceFlags & 0xFFFFu;
                uint flags6 = item.ScaleZ_SliceFlags & 0xFC000000u;
                item.ScaleZ_SliceFlags = low16 | sliceBits | flags6;
                list[i] = item;
            }
        }

        public void CancelAllInFlight()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                if (_slots[i].InUse)
                {
                    _slots[i].Handle.Complete();
                    _slots[i].InUse = false;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cachedOceanPlan = null;
            for (int i = 0; i < _slots.Length; i++)
            {
                BuildSlot s = _slots[i];
                if (s.InUse)
                {
                    s.Handle.Complete();
                    s.InUse = false;
                }
                if (s.Code36.IsCreated) s.Code36.Dispose();
                if (s.Code34.IsCreated) s.Code34.Dispose();
                if (s.Haz32.IsCreated) s.Haz32.Dispose();
                if (s.Sem36.IsCreated) s.Sem36.Dispose();
                if (s.Sem34.IsCreated) s.Sem34.Dispose();
                if (s.Stamps.IsCreated) s.Stamps.Dispose();
                if (s.OutVerts.IsCreated) s.OutVerts.Dispose();
                if (s.OutIndices.IsCreated) s.OutIndices.Dispose();
                if (s.OutWaterVerts.IsCreated) s.OutWaterVerts.Dispose();
                if (s.OutWaterIndices.IsCreated) s.OutWaterIndices.Dispose();
                if (s.OutWaterQuad.IsCreated) s.OutWaterQuad.Dispose();
                if (s.OutTrims.IsCreated) s.OutTrims.Dispose();
                if (s.OutDecals.IsCreated) s.OutDecals.Dispose();
                if (s.OutScatter.IsCreated) s.OutScatter.Dispose();
                if (s.OutGrass.IsCreated) s.OutGrass.Dispose();
                if (s.OutLinear.IsCreated) s.OutLinear.Dispose();
                if (s.OutBanks.IsCreated) s.OutBanks.Dispose();
                if (s.OutRiverBoulders.IsCreated) s.OutRiverBoulders.Dispose();
            }
            if (_emptyZones.IsCreated) _emptyZones.Dispose();
            if (_emptyBuckets.IsCreated) _emptyBuckets.Dispose();
            if (_emptyBucketIndices.IsCreated) _emptyBucketIndices.Dispose();
            if (_emptyOverrides.IsCreated) _emptyOverrides.Dispose();
        }
    }
}
