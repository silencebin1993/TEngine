using System;
using System.Runtime.InteropServices;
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
    /// Burst 3 级 Chunk LOD 地表网格构建（0 托管 GC、0 CombineMeshes、0 MeshCollider）：
    /// - 支持 34×34 Halo 邻边采样，跨区块公共边 0 裂隙；
    /// - 山脚边界严格收紧至可走平地边缘不外溢，防车头 visual 穿山；
    /// - 河床/水岸带 3×3 连续平滑 + 世界空间有机噪声 + 连续高程印章融合；
    /// - 网格对角线按等高线自适应翻转（0 额外顶点数，保持 LOD0=2048 / LOD1=512 / LOD2=128）。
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
            int extDim = vDim + 2; // 含外圈 1 环 (-1..GridDim+1)，使公共边平滑绝对对称 0 裂隙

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

                            if (IsHighObstacleCode(code))
                            {
                                cliffCnt++;
                            }
                            else if (IsLiquidCode(code))
                            {
                                liquidCnt++;
                            }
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
                    // 山脚边界对齐：当顶点邻接“可走平地”与“高崖”时，压低坡脚至平地上限 +0.25m，山崖从山格内侧拔起不侵占平地车位
                    if (cliffCnt > 0 && flatCnt > 0)
                    {
                        float flatRef = flatSum / flatCnt;
                        vertexH = math.min(flatRef + 0.22f, flatMax + 0.25f);
                        clampCliffFootFlags[eIdx] = 1;
                    }
                    else if (cliffCnt == 0 && (liquidCnt > 0))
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

                    // 对水体及邻水过渡带执行 3×3 连续平滑 + 亚格有机噪声（平地 >= -0.01m 保持严格平整护建筑）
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
                                if (clampCliffFootFlags[nIdx] != 0)
                                {
                                    allowSmooth = false;
                                }
                                float w = (ox == 0 && oy == 0) ? 4f : ((ox == 0 || oy == 0) ? 2f : 1f);
                                wSum += rawHeights[nIdx] * w;
                                wTotal += w;
                            }
                        }

                        if (allowSmooth && wTotal > 0f)
                        {
                            h = math.lerp(h, wSum / wTotal, 0.72f);
                        }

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

                    // 局部连续高程印章融合（Spline / Stamp 接口，默认无印章 0 开销）
                    if (Stamps.Length > 0)
                    {
                        float wx = worldBaseX + vx * cellWorldSpan;
                        for (int si = 0; si < Stamps.Length; si++)
                        {
                            h = Stamps[si].EvaluateHeight(wx, wz, h);
                        }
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

            // 自适应对角线翻转（沿等高线最小高差连边，消除斜向岸线锯齿，0 额外顶点数）
            int write = 0;
            for (int gy = 0; gy < GridDim; gy++)
            {
                for (int gx = 0; gx < GridDim; gx++)
                {
                    uint v00 = (uint)(gy * vDim + gx);
                    uint v10 = v00 + 1;
                    uint v01 = (uint)((gy + 1) * vDim + gx);
                    uint v11 = v01 + 1;

                    float d01 = math.abs(heights[(int)v00] - heights[(int)v11]);
                    float d10 = math.abs(heights[(int)v10] - heights[(int)v01]);

                    if (d10 < d01 - 1e-3f)
                    {
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v10;
                        OutIndices[write++] = v10;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v11;
                    }
                    else
                    {
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v11;
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v11;
                        OutIndices[write++] = v10;
                    }
                }
            }

            heights.Dispose();
        }
    }

    /// <summary>
    /// 新一代 Burst 连续地表网格构建（36×36 Halo 邻域 + 0 淹没岸肩 + 缓坡山麓退台，严禁破坏既有 JobBuildTerrainMeshV6Halo 结构体布局）：
    /// - 以 36×36 Halo 保障相邻 Chunk 公共边对称 3×3 邻域 0 裂隙；
    /// - 邻水可走平地锁定在 WaterLevelY + 0.36m 以上，彻底解决水面淹没车轮；
    /// - 紧邻平地的陡崖第 1 圈坡脚缓坡退让（<=1.12m），第 2 圈起保留 6.5m~15.5m 雄伟山峰；
    /// - 等高线最小高差自适应对角线翻转，0 额外顶点数（LOD0=2048/LOD1=512/LOD2=128）。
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
            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize; // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            int step = CS / GridDim;
            int vDim = GridDim + 1;
            int extDim = vDim + 2; // 含外圈 1 环 (-1..GridDim+1)，使公共边平滑绝对对称 0 裂隙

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

                            if (IsHighObstacleCode(code))
                            {
                                cliffSum += ch;
                                cliffCnt++;
                            }
                            else if (IsWaterBedCode(code))
                            {
                                waterSum += ch;
                                waterCnt++;
                            }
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
                    else if (cliffCnt > 0)
                    {
                        vertexH = cliffSum / cliffCnt;
                        kind = KindPureCliff;
                    }
                    else if (waterCnt > 0)
                    {
                        vertexH = waterSum / waterCnt;
                        kind = KindPureWater;
                    }
                    else
                    {
                        vertexH = flatCnt > 0 ? (flatSum / flatCnt) : 0f;
                        kind = KindFlat;
                    }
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

                    if (kind == KindCliffFoot)
                    {
                        // 紧贴平地与山体的坡脚锁定在平地高度，绝不侵占平地车道
                    }
                    else if (kind == KindShoreShoulder)
                    {
                        float nFine = (WorldValueNoise(wx * 0.48f + 5.1f, wz * 0.48f - 3.7f) - 0.5f) * 0.06f;
                        h = math.clamp(h + nFine, WaterLevelY + 0.34f, 0.0f);
                    }
                    else if (kind == KindPureCliff)
                    {
                        bool adjFlatOrFoot = false;
                        float wSum = 0f;
                        float wTotal = 0f;
                        for (int oy = -1; oy <= 1; oy++)
                        {
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                int nIdx = (ey + oy) * extDim + (ex + ox);
                                byte nk = vertKinds[nIdx];
                                if (nk == KindCliffFoot || nk == KindFlat || nk == KindShoreShoulder)
                                {
                                    adjFlatOrFoot = true;
                                }
                                float w = (ox == 0 && oy == 0) ? 4f : ((ox == 0 || oy == 0) ? 2f : 1f);
                                wSum += rawHeights[nIdx] * w;
                                wTotal += w;
                            }
                        }
                        if (adjFlatOrFoot)
                        {
                            // 最外第 1 圈纯山体顶点缓坡退台，确保边格中点高度 <= 1.15m 杜绝 8m 悬崖垂直吞车
                            float organic = WorldValueNoise(wx * 0.31f + 11.7f, wz * 0.31f + 7.3f) - 0.5f;
                            float foothillH = 0.72f + math.saturate(h / 15.5f) * 0.35f + organic * 0.16f;
                            h = math.min(h, foothillH);
                        }
                        else if (wTotal > 0f)
                        {
                            h = math.lerp(h, wSum / wTotal, 0.15f);
                        }
                    }
                    else if (kind == KindPureWater)
                    {
                        bool adjShore = false;
                        float wSum = 0f;
                        float wTotal = 0f;
                        for (int oy = -1; oy <= 1; oy++)
                        {
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                int nIdx = (ey + oy) * extDim + (ex + ox);
                                byte nk = vertKinds[nIdx];
                                if (nk == KindShoreShoulder || nk == KindFlat || nk == KindCliffFoot)
                                {
                                    adjShore = true;
                                }
                                float w = (ox == 0 && oy == 0) ? 4f : ((ox == 0 || oy == 0) ? 2f : 1f);
                                wSum += rawHeights[nIdx] * w;
                                wTotal += w;
                            }
                        }
                        float nLow = WorldValueNoise(wx * 0.24f, wz * 0.24f) - 0.5f;
                        float nMid = WorldValueNoise(wx * 0.57f + 17.3f, wz * 0.57f - 9.1f) - 0.5f;
                        if (adjShore)
                        {
                            // 近岸第 1 圈水底塑造自然斜滩，使 -0.48m 水面在水格内侧自然交切出有机弯曲河岸
                            h = math.clamp(-0.88f + nLow * 0.32f + nMid * 0.14f, -1.25f, -0.64f);
                        }
                        else
                        {
                            if (wTotal > 0f)
                            {
                                h = math.lerp(h, wSum / wTotal, 0.55f);
                            }
                            h = math.min(h + nLow * 0.22f + nMid * 0.10f, WaterLevelY - 0.30f);
                        }
                    }

                    // 局部连续高程印章融合（Spline / Stamp 接口，默认无印章 0 开销）
                    if (Stamps.Length > 0)
                    {
                        for (int si = 0; si < Stamps.Length; si++)
                        {
                            h = Stamps[si].EvaluateHeight(wx, wz, h);
                        }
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

            int write = 0;
            for (int gy = 0; gy < GridDim; gy++)
            {
                for (int gx = 0; gx < GridDim; gx++)
                {
                    uint v00 = (uint)(gy * vDim + gx);
                    uint v10 = v00 + 1;
                    uint v01 = (uint)((gy + 1) * vDim + gx);
                    uint v11 = v01 + 1;

                    float d01 = math.abs(heights[(int)v00] - heights[(int)v11]);
                    float d10 = math.abs(heights[(int)v10] - heights[(int)v01]);

                    if (d10 < d01 - 1e-3f)
                    {
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v10;
                        OutIndices[write++] = v10;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v11;
                    }
                    else
                    {
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v01;
                        OutIndices[write++] = v11;
                        OutIndices[write++] = v00;
                        OutIndices[write++] = v11;
                        OutIndices[write++] = v10;
                    }
                }
            }

            heights.Dispose();
        }
    }

    /// <summary>
    /// Burst 连续埋入式水体网格构建：
    /// - 以 34×34 Halo 扩展覆盖水域及其 1 圈邻接岸坡，生成共享顶点连续水网；
    /// - 边缘自然埋入倾斜连续河床之下，配合 Shader 真实深度裁剪形成无极弯曲岸线；
    /// - 完全采用 NativeList 原生输出并由主线程 CopyFrom 到 MeshData，杜绝热重载 Burst SafetyID 冲突。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildWaterMeshV6Submerged : IJob
    {
        public int GridDim; // 32 / 16 / 8
        public float WaterLevelY;

        [ReadOnly] public NativeArray<byte> TerrainCode34;
        public NativeList<TerrainV6WaterVertex> OutVerts;
        public NativeList<uint> OutIndices;
        public NativeArray<int> OutQuadCount; // length = 1

        private static bool IsLiquidCell(byte code) =>
            code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater;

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
                    // 检查本网格单元及周边 1 格邻域（利用 34×34 Halo）是否含液态水域
                    int minY = math.max(0, cy0);
                    int maxY = math.min(Halo - 1, cy0 + step + 1);
                    int minX = math.max(0, cx0);
                    int maxX = math.min(Halo - 1, cx0 + step + 1);
                    for (int hy = minY; hy <= maxY && !active; hy++)
                    {
                        int row = hy * Halo;
                        for (int hx = minX; hx <= maxX; hx++)
                        {
                            if (IsLiquidCell(TerrainCode34[row + hx]))
                            {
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

            var vertIndexMap = new NativeArray<int>(vDim * vDim, Allocator.Temp);
            for (int i = 0; i < vertIndexMap.Length; i++) vertIndexMap[i] = -1;

            float span = step;
            float invCs = 1.0f / CS;

            for (int q = 0; q < quadCount; q++)
            {
                int2 g = activeQuads[q];
                uint v00 = GetOrEmitVertex(g.x, g.y, step, span, invCs, vDim, ref vertIndexMap);
                uint v10 = GetOrEmitVertex(g.x + 1, g.y, step, span, invCs, vDim, ref vertIndexMap);
                uint v01 = GetOrEmitVertex(g.x, g.y + 1, step, span, invCs, vDim, ref vertIndexMap);
                uint v11 = GetOrEmitVertex(g.x + 1, g.y + 1, step, span, invCs, vDim, ref vertIndexMap);

                OutIndices.Add(v00);
                OutIndices.Add(v01);
                OutIndices.Add(v11);
                OutIndices.Add(v00);
                OutIndices.Add(v11);
                OutIndices.Add(v10);
            }

            vertIndexMap.Dispose();
            activeQuads.Dispose();
        }

        private uint GetOrEmitVertex(int vx, int vy, int step, float span, float invCs, int vDim, ref NativeArray<int> vertIndexMap)
        {
            const int Halo = TerrainV6Const.ControlSize;
            int mapIdx = vy * vDim + vx;
            int existing = vertIndexMap[mapIdx];
            if (existing >= 0) return (uint)existing;

            int baseGx = vx * step;
            int baseGy = vy * step;
            int liquidNeighbors = 0;
            byte maxDepth = 0;
            byte modeB = 0;

            for (int dy = -1; dy <= 0; dy++)
            {
                int hy = math.clamp(baseGy + dy + 1, 0, Halo - 1);
                for (int dx = -1; dx <= 0; dx++)
                {
                    int hx = math.clamp(baseGx + dx + 1, 0, Halo - 1);
                    byte code = TerrainCode34[hy * Halo + hx];
                    if (IsLiquidCell(code))
                    {
                        liquidNeighbors++;
                        byte d = code == TerrainCodeV6.DeepWater ? (byte)245 : (code == TerrainCodeV6.Water ? (byte)170 : (byte)110);
                        if (d > maxDepth) maxDepth = d;
                        if (code == TerrainCodeV6.AcidMarsh && modeB == 0) modeB = 2;
                    }
                }
            }

            byte shoreR = liquidNeighbors == 4 ? (byte)255 : (liquidNeighbors == 3 ? (byte)155 : (byte)75);
            byte depthB = liquidNeighbors > 0 ? maxDepth : (byte)75;
            var vCol = new Color32(shoreR, depthB, modeB, 255);

            float px = vx * span;
            float pz = vy * span;
            int outIdx = OutVerts.Length;
            OutVerts.Add(new TerrainV6WaterVertex
            {
                Position = new float3(px, WaterLevelY, pz),
                Normal = new float3(0f, 1f, 0f),
                Tangent = new float4(1f, 0f, 0f, 1f),
                Color = vCol,
                Uv = new float2(px * invCs, pz * invCs),
            });
            vertIndexMap[mapIdx] = outIdx;
            return (uint)outIdx;
        }
    }

    /// <summary>
    /// Burst 32B 实例化地物生成（严格遵守 LOD0<=96 / LOD1<=16 / LOD2=0 与 MainCorridor/NoPropScatter 避让）。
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

                    // 严守道路、竞技场核心、地标与建筑避让红线
                    if ((sem.TacticalFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint)) != 0)
                    {
                        continue;
                    }
                    if (code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.Road || code == TerrainCodeV6.Ramp)
                    {
                        continue;
                    }

                    uint h = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x53434154u);
                    // 掩体、崖边、废墟提升生成概率，平地仅稀疏 L0 碎屑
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

                    // 旋转四元数打包 (smallest-3, 默认绕 Y 轴旋转)
                    float yaw = ((h >> 4) & 0xFFu) * (6.2831853f / 256.0f);
                    quaternion q = quaternion.RotateY(yaw);
                    uint packedRot = PackSmallest3(q);

                    OutInstances.Add(new TerrainPropInstance
                    {
                        PositionWS = new float3(baseWx + lx + 0.5f + jx, y, baseWz + ly + 0.5f + jz),
                        RotQuatPacked = packedRot,
                        ScaleXY_F16x2 = (uint)sx16 | ((uint)sy16 << 16),
                        ScaleZ_SliceFlags = (uint)sz16 | (sliceAndFlags << 16),
                        VisualPack = (uint)(sem.BiomeId & 0xFF) | ((uint)(Hazard[idx] & 0x0F) << 16),
                        AuxMeta = (uint)archetypeId | ((uint)Lod << 16),
                    });
                }
            }
        }

        private static uint PackSmallest3(quaternion q)
        {
            float4 v = q.value;
            float4 a = math.abs(v);
            int maxIdx = 0;
            float maxVal = a.x;
            if (a.y > maxVal) { maxVal = a.y; maxIdx = 1; }
            if (a.z > maxVal) { maxVal = a.z; maxIdx = 2; }
            if (a.w > maxVal) { maxIdx = 3; }

            float sign = (maxIdx == 0 ? v.x : maxIdx == 1 ? v.y : maxIdx == 2 ? v.z : v.w) < 0f ? -1f : 1f;
            float3 c = float3.zero;
            if (maxIdx == 0) c = new float3(v.y, v.z, v.w) * sign;
            else if (maxIdx == 1) c = new float3(v.x, v.z, v.w) * sign;
            else if (maxIdx == 2) c = new float3(v.x, v.y, v.w) * sign;
            else c = new float3(v.x, v.y, v.z) * sign;

            const float invSqrt2 = 1.41421356f;
            uint ix = (uint)math.clamp((int)math.round((c.x * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            uint iy = (uint)math.clamp((int)math.round((c.y * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            uint iz = (uint)math.clamp((int)math.round((c.z * invSqrt2 * 0.5f + 0.5f) * 1023f), 0, 1023);
            return ((uint)maxIdx << 30) | (ix << 20) | (iy << 10) | iz;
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

            BuildChunkTerrainMeshContinuousInternal(0, 0, t36, s36, lod, targetMesh, tierStepMeters, TerrainV6Const.DefaultWaterLevelY, controlSlice, null);

            t36.Dispose();
            s36.Dispose();
        }

        /// <summary>
        /// 带 34×34 邻边 Halo 兼容入口（自动外扩为 36×36 连续网格）。
        /// </summary>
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

            BuildChunkTerrainMeshContinuousInternal(chunkX, chunkY, t36, s36, lod, targetMesh, tierStepMeters, TerrainV6Const.DefaultWaterLevelY, controlSlice, planetId);
            t36.Dispose();
            s36.Dispose();
        }

        /// <summary>
        /// 带 36×36 双环 Halo 与世界坐标的连续无极地表构建（跨块公共边 0 裂隙 + 0 淹没岸肩 + 缓坡山麓）。
        /// </summary>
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
            if (terrainCode36 == null || semantic36 == null || targetMesh == null) return;
            if (terrainCode36.Length != TerrainV6Const.MeshHaloCells || semantic36.Length != TerrainV6Const.MeshHaloCells) return;

            var t36 = new NativeArray<byte>(terrainCode36, Allocator.TempJob);
            var s36 = new NativeArray<ChunkSemanticCell>(semantic36, Allocator.TempJob);
            BuildChunkTerrainMeshContinuousInternal(chunkX, chunkY, t36, s36, lod, targetMesh, tierStepMeters, waterLevelY, controlSlice, planetId);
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

            var job = new JobBuildTerrainMeshV6Continuous
            {
                GridDim = dim,
                TierStepMeters = tierStepMeters,
                WaterLevelY = waterLevelY,
                ControlSlice = controlSlice,
                ChunkX = chunkX,
                ChunkY = chunkY,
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
            targetMesh.bounds = new Bounds(new Vector3(16f, 6f, 16f), new Vector3(32f, 28f, 32f));

            outVerts.Dispose();
            outIndices.Dispose();
            stamps.Dispose();
        }

        /// <summary>
        /// 构建水体网格（同时兼容 32×32=1024 与带邻边 Halo 34×34=1156 数组）。
        /// </summary>
        public static bool BuildChunkWaterMesh(
            byte[] terrainCode,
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
            if (!isHalo34)
            {
                FillCodeHalo34Clamped(terrainCode, naCode34);
            }

            var outVerts = new NativeList<TerrainV6WaterVertex>((dim + 1) * (dim + 1), Allocator.TempJob);
            var outIndices = new NativeList<uint>(dim * dim * 6, Allocator.TempJob);
            var outQuad = new NativeArray<int>(1, Allocator.TempJob);

            var job = new JobBuildWaterMeshV6Submerged
            {
                GridDim = dim,
                WaterLevelY = waterLevelY,
                TerrainCode34 = naCode34,
                OutVerts = outVerts,
                OutIndices = outIndices,
                OutQuadCount = outQuad,
            };
            job.Run();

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
}
