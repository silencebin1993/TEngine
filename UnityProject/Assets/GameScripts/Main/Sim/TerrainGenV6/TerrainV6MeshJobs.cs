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
                        // 去除圆顶馒头山平滑与首圈软泥坡压低：保持硬朗平坦的分层桌山顶面（由 3D 砂岩断崖 Trim 包覆崖壁）
                        bool adjFlatOrFoot = false;
                        for (int oy = -1; oy <= 1 && !adjFlatOrFoot; oy++)
                        {
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                byte nk = vertKinds[(ey + oy) * extDim + (ex + ox)];
                                if (nk == KindCliffFoot || nk == KindFlat || nk == KindShoreShoulder)
                                {
                                    adjFlatOrFoot = true;
                                    break;
                                }
                            }
                        }
                        // 仅当 5~7m 边界高崖无台地过渡直接紧邻平地时，外沿退让至二层台地阶梯肩(2.6m)避免单格拉长竖面
                        if (adjFlatOrFoot && h > 3.2f)
                        {
                            h = 2.6f;
                        }
                        else
                        {
                            // 顶面保持平坦硬朗，仅叠加微弱风化噪点 (±0.04m)
                            float microFlat = (WorldValueNoise(wx * 0.42f + 11.7f, wz * 0.42f + 7.3f) - 0.5f) * 0.08f;
                            h += microFlat;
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
                        VisualPack = TerrainPropPackV6.PackVisual(sem.BiomeId, (byte)((h >> 20) & 0xFFu), (byte)((h >> 12) & 0xFFu), 255),
                        AuxMeta = TerrainPropPackV6.PackAux(archetypeId, (byte)Lod, TerrainPropPackV6.KindFlagScatter),
                    });
                }
            }
        }

        private static uint PackSmallest3(quaternion q) => TerrainPropPackV6.PackSmallest3(q);
    }

    /// <summary>
    /// Dual-Grid 2×2 阶梯对偶断崖自动包边 Burst Job：
    /// - 直接采样 36×36 Halo（TerrainCode36 + Semantic36），0 托管 GC、0 扩展 ChunkSemanticCell(4B)；
    /// - 每 Chunk 唯一负责本地 16×16 偶数对偶节点 (vx,vy in {0,2..30})，跨 Chunk 公共边 0 重复 0 遗漏；
    /// - 原生零歧义区分 OuterCorner(2) / InnerCorner(3) / Straight(世界坐标模 4 合并 4m=0/1) / End2m(4 及 Ramp 侧翼) / TJunction(5) / Boulder(6)；
    /// - 迎平地侧退让 0.28m、裙边下沉 -0.35m，VisualPack 低 8 位携带 biomeId 驱动荒漠沙尘/丛林青苔覆层。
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

        [ReadOnly] public NativeArray<byte> TerrainCode36;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic36;
        public NativeList<TerrainPropInstance> OutTrims;

        private const int DualDim = 16; // 32 / 2
        private const int DualCells = DualDim * DualDim;
        private const float InsetMeters = 0.28f;
        private const float SinkOffsetY = -0.35f;

        public void Execute()
        {
            OutTrims.Clear();
            if (Lod == TerrainV6LodLevel.Lod2_Coarse8) return;

            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;     // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(PlanetSeed ^ 0x5452494Du, ChunkX, ChunkY);
            float baseWx = ChunkX * (float)CS + OriginOffset.x;
            float baseWz = ChunkY * (float)CS + OriginOffset.z;

            // 对两个阶梯层分别做 Dual-Grid 对偶扫描：L=1 (1.5~3.0m 台地), L=2 (5.0~7.0m 边界高崖)
            var masks = new NativeArray<byte>(DualCells, Allocator.Temp);
            var nearRamps = new NativeArray<byte>(DualCells, Allocator.Temp);
            var nodeBiomes = new NativeArray<byte>(DualCells, Allocator.Temp);
            var consumed = new NativeArray<byte>(DualCells, Allocator.Temp);

            for (int layer = 1; layer <= 2; layer++)
            {
                for (int i = 0; i < DualCells; i++)
                {
                    masks[i] = 0;
                    nearRamps[i] = 0;
                    nodeBiomes[i] = 0;
                    consumed[i] = 0;
                }

                // 1. 计算 16×16 对偶节点的 4-bit 高程阶梯掩码 (BL=1, BR=2, TR=4, TL=8)
                for (int dyIdx = 0; dyIdx < DualDim; dyIdx++)
                {
                    int vy = dyIdx * 2;
                    int hy0 = vy - 1 + Margin; // >= 1
                    int hy1 = vy + Margin;     // <= 32
                    for (int dxIdx = 0; dxIdx < DualDim; dxIdx++)
                    {
                        int vx = dxIdx * 2;
                        int hx0 = vx - 1 + Margin; // >= 1
                        int hx1 = vx + Margin;     // <= 32

                        int iBL = hy0 * Halo + hx0;
                        int iBR = hy0 * Halo + hx1;
                        int iTR = hy1 * Halo + hx1;
                        int iTL = hy1 * Halo + hx0;

                        byte cBL = TerrainCode36[iBL];
                        byte cBR = TerrainCode36[iBR];
                        byte cTR = TerrainCode36[iTR];
                        byte cTL = TerrainCode36[iTL];

                        byte lBL = TerrainV6Height.GetCliffLayer(cBL, Semantic36[iBL].HeightTierAndRelief);
                        byte lBR = TerrainV6Height.GetCliffLayer(cBR, Semantic36[iBR].HeightTierAndRelief);
                        byte lTR = TerrainV6Height.GetCliffLayer(cTR, Semantic36[iTR].HeightTierAndRelief);
                        byte lTL = TerrainV6Height.GetCliffLayer(cTL, Semantic36[iTL].HeightTierAndRelief);

                        byte m = 0;
                        if (lBL >= layer) m |= 1;
                        if (lBR >= layer) m |= 2;
                        if (lTR >= layer) m |= 4;
                        if (lTL >= layer) m |= 8;

                        int dIdx = dyIdx * DualDim + dxIdx;
                        masks[dIdx] = m;
                        nearRamps[dIdx] = (byte)((cBL == TerrainCodeV6.Ramp || cBR == TerrainCodeV6.Ramp || cTR == TerrainCodeV6.Ramp || cTL == TerrainCodeV6.Ramp) ? 1 : 0);
                        nodeBiomes[dIdx] = lTR >= layer ? Semantic36[iTR].BiomeId :
                                           (lTL >= layer ? Semantic36[iTL].BiomeId :
                                           (lBR >= layer ? Semantic36[iBR].BiomeId : Semantic36[iBL].BiomeId));
                    }
                }

                float layerBaseY = OriginOffset.y + (layer == 1 ? 0f : TierStepMeters) + SinkOffsetY;
                float layerScaleY = layer == 1 ? 1.0f : 1.0f;

                // 2. 发射 Straight (优先按世界坐标模 4 跑长合并为 4m 直墙)、OuterCorner、InnerCorner、End2m、TJunction
                for (int dyIdx = 0; dyIdx < DualDim; dyIdx++)
                {
                    for (int dxIdx = 0; dxIdx < DualDim; dxIdx++)
                    {
                        int dIdx = dyIdx * DualDim + dxIdx;
                        if (consumed[dIdx] != 0) continue;
                        byte m = masks[dIdx];
                        if (m == 0 || m == 15) continue;

                        int vx = dxIdx * 2;
                        int vy = dyIdx * 2;
                        byte bId = nodeBiomes[dIdx];
                        bool isRampEdge = nearRamps[dIdx] != 0;
                        uint h = TerrainV6Math.DeriveCellHash(chunkSeed, vx, vy, (uint)(0x7700 + layer));
                        byte wear = (byte)((h >> 16) & 0xFFu);
                        byte variant = (byte)((h >> 8) & 0x0Fu);

                        // 斜坡口保护：绝不发射挡住坡道的正交墙；仅在直墙平行于坡道边缘时发射 End2m 挡土侧翼
                        if (isRampEdge)
                        {
                            if (m == 3 || m == 12 || m == 6 || m == 9)
                            {
                                GetStraightTransform(m, out float yawDeg, out float2 insetDir);
                                float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                                EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.End2m, bId, variant, wear);
                            }
                            consumed[dIdx] = 1;
                            continue;
                        }

                        // 直边 Straight：尝试与相邻偶数节点按世界坐标模 4 合并为 4m 直墙（零跨块切分冲突）
                        if (m == 3 || m == 12)
                        {
                            GetStraightTransform(m, out float yawDeg, out float2 insetDir);
                            bool evenWorldX = ((ChunkX * DualDim + dxIdx) & 1) == 0;
                            int nextIdx = dIdx + 1;
                            if (evenWorldX && dxIdx + 1 < DualDim && consumed[nextIdx] == 0 && masks[nextIdx] == m && nearRamps[nextIdx] == 0)
                            {
                                consumed[dIdx] = 1;
                                consumed[nextIdx] = 1;
                                ushort arch = layer == 1 ? TerrainTrimArchetypeV6.StraightLow4m : TerrainTrimArchetypeV6.StraightHigh4m;
                                float3 pos = new float3(baseWx + vx + 1.0f + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                                EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, arch, bId, variant, wear);
                            }
                            else
                            {
                                consumed[dIdx] = 1;
                                float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                                EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.End2m, bId, variant, wear);
                            }
                            continue;
                        }
                        if (m == 6 || m == 9)
                        {
                            GetStraightTransform(m, out float yawDeg, out float2 insetDir);
                            bool evenWorldY = ((ChunkY * DualDim + dyIdx) & 1) == 0;
                            int nextIdx = dIdx + DualDim;
                            if (evenWorldY && dyIdx + 1 < DualDim && consumed[nextIdx] == 0 && masks[nextIdx] == m && nearRamps[nextIdx] == 0)
                            {
                                consumed[dIdx] = 1;
                                consumed[nextIdx] = 1;
                                ushort arch = layer == 1 ? TerrainTrimArchetypeV6.StraightLow4m : TerrainTrimArchetypeV6.StraightHigh4m;
                                float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + 1.0f + insetDir.y * InsetMeters);
                                EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, arch, bId, variant, wear);
                            }
                            else
                            {
                                consumed[dIdx] = 1;
                                float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                                EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.End2m, bId, variant, wear);
                            }
                            continue;
                        }

                        consumed[dIdx] = 1;

                        // 外凸 90° 拐角 OuterCorner (1 象限高: BL=1, BR=2, TR=4, TL=8)
                        if (m == 1 || m == 2 || m == 4 || m == 8)
                        {
                            float yawDeg = m == 1 ? 0f : (m == 2 ? 90f : (m == 4 ? 180f : 270f));
                            float2 insetDir = m == 1 ? new float2(-0.707f, -0.707f) :
                                              (m == 2 ? new float2(0.707f, -0.707f) :
                                              (m == 4 ? new float2(0.707f, 0.707f) : new float2(-0.707f, 0.707f)));
                            float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                            EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.CornerOut4m, bId, variant, wear);
                            continue;
                        }

                        // 内凹 90° 拐角 InnerCorner (3 象限高: 14缺BL, 13缺BR, 11缺TR, 7缺TL)
                        if (m == 7 || m == 11 || m == 13 || m == 14)
                        {
                            float yawDeg = m == 14 ? 0f : (m == 13 ? 90f : (m == 11 ? 180f : 270f));
                            float2 insetDir = m == 14 ? new float2(0.707f, 0.707f) :
                                              (m == 13 ? new float2(-0.707f, 0.707f) :
                                              (m == 11 ? new float2(-0.707f, -0.707f) : new float2(0.707f, -0.707f)));
                            float3 pos = new float3(baseWx + vx + insetDir.x * InsetMeters, layerBaseY, baseWz + vy + insetDir.y * InsetMeters);
                            EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.CornerIn4m, bId, variant, wear);
                            continue;
                        }

                        // 对角鞍点残余 (5 或 10) -> TJunction4m 兜底收口
                        if (m == 5 || m == 10)
                        {
                            float yawDeg = m == 5 ? 0f : 90f;
                            float3 pos = new float3(baseWx + vx, layerBaseY, baseWz + vy);
                            EmitTrim(pos, yawDeg, 1f, layerScaleY, 1f, TerrainTrimArchetypeV6.TJunction4m, bId, variant, wear);
                        }
                    }
                }
            }

            // 3. 崖脚/荒原稀疏独立砂岩巨石 Boulder01（仅 LOD0，严禁侵入主街/广场/核心保护区）
            if (Lod == TerrainV6LodLevel.Lod0_Full32)
            {
                int boulderBudget = 6;
                for (int ly = 2; ly < CS - 1 && boulderBudget > 0; ly += 4)
                {
                    int hy = ly + Margin;
                    for (int lx = 2; lx < CS - 1 && boulderBudget > 0; lx += 4)
                    {
                        int hx = lx + Margin;
                        int hIdx = hy * Halo + hx;
                        ChunkSemanticCell sem = Semantic36[hIdx];
                        byte c = TerrainCode36[hIdx];
                        if (c != TerrainCodeV6.Buildable) continue;
                        if ((sem.TacticalFlags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0) continue;
                        if ((sem.TacticalFlags & TacticalFlagBits.CoverEdge) == 0) continue;

                        uint bh = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x424C4452u);
                        if ((bh & 0xFFu) > 22u) continue;
                        float yaw = ((bh >> 8) & 0xFFu) * (360f / 256f);
                        float sc = 0.72f + ((bh >> 16) & 0x1Fu) * 0.014f;
                        float3 pos = new float3(baseWx + lx + 0.5f, OriginOffset.y - 0.12f, baseWz + ly + 0.5f);
                        EmitTrim(pos, yaw, sc, sc, sc, TerrainTrimArchetypeV6.Boulder01, sem.BiomeId, 0, (byte)(bh >> 24));
                        boulderBudget--;
                    }
                }
            }

            masks.Dispose();
            nearRamps.Dispose();
            nodeBiomes.Dispose();
            consumed.Dispose();
        }

        private static void GetStraightTransform(byte mask, out float yawDeg, out float2 insetDir)
        {
            // insetDir 始终指向高地内部，使岩面退让 0.28m 不侵入平地车道
            switch (mask)
            {
                case 3:  yawDeg = 0f;   insetDir = new float2(0f, -1f); break; // S 高，面朝 +Z
                case 6:  yawDeg = 90f;  insetDir = new float2(1f, 0f);  break; // E 高，面朝 -X
                case 12: yawDeg = 180f; insetDir = new float2(0f, 1f);  break; // N 高，面朝 -Z
                default: yawDeg = 270f; insetDir = new float2(-1f, 0f); break; // W 高，面朝 +X
            }
        }

        private void EmitTrim(float3 posWS, float yawDeg, float sx, float sy, float sz, ushort archetypeId, byte biomeId, byte variant, byte wearSeed)
        {
            quaternion q = quaternion.RotateY(math.radians(yawDeg));
            OutTrims.Add(new TerrainPropInstance
            {
                PositionWS = posWS,
                RotQuatPacked = TerrainPropPackV6.PackSmallest3(q),
                ScaleXY_F16x2 = TerrainPropPackV6.PackScaleXY(sx, sy),
                ScaleZ_SliceFlags = TerrainPropPackV6.PackScaleZSliceFlags(sz, ChunkSliceIndex, 1u),
                VisualPack = TerrainPropPackV6.PackVisual(biomeId, variant, wearSeed, 255),
                AuxMeta = TerrainPropPackV6.PackAux(archetypeId, (byte)Lod, TerrainPropPackV6.KindFlagTrim),
            });
        }
    }

    /// <summary>
    /// 贴地印花（Decal 0..7）与生态/崖脚散点（Scatter 0..7）合一 Burst Job：
    /// - 全部输出纯 4B 对齐 32B TerrainPropInstance，严格遵守 LOD0<=96 / LOD1<=16 / LOD2=0 与 NoPropScatter 红线；
    /// - 贴地印花：直/弯车辙、水泥裂纹、崖脚黄沙裙、碎石、焦痕、丛林湿泥青苔、废墟碎砖边；
    /// - 生态散点：崖脚铁皮/木架/油桶木箱/歪路灯/枯黄草；丛林 BiomeId=8 原野与废墟周边发射攀墙藤蔓(5)/阔叶灌木(6)/丛林矮乔木(7)。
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

        [ReadOnly] public NativeArray<byte> TerrainCode36;
        [ReadOnly] public NativeArray<byte> Hazard32;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic36;
        public NativeList<TerrainPropInstance> OutDecals;
        public NativeList<TerrainPropInstance> OutScatter;

        public void Execute()
        {
            OutDecals.Clear();
            OutScatter.Clear();
            int cap = Lod == TerrainV6LodLevel.Lod0_Full32 ? 96 : (Lod == TerrainV6LodLevel.Lod1_Half16 ? 16 : 0);
            if (cap == 0) return;

            const int CS = TerrainV6Const.ChunkSize;
            const int Halo = TerrainV6Const.MeshHaloSize;     // 36
            const int Margin = TerrainV6Const.MeshHaloMargin; // 2
            uint chunkSeed = TerrainV6Math.DeriveChunkSeed(PlanetSeed ^ 0x4445434Cu, ChunkX, ChunkY);
            float baseWx = ChunkX * (float)CS + OriginOffset.x;
            float baseWz = ChunkY * (float)CS + OriginOffset.z;
            int stride = Lod == TerrainV6LodLevel.Lod0_Full32 ? 2 : 4;

            for (int ly = 0; ly < CS; ly += stride)
            {
                int hy = ly + Margin;
                for (int lx = 0; lx < CS; lx += stride)
                {
                    int hx = lx + Margin;
                    int hIdx = hy * Halo + hx;
                    int idx32 = ly * CS + lx;
                    byte code = TerrainCode36[hIdx];
                    ChunkSemanticCell sem = Semantic36[hIdx];
                    byte biomeId = sem.BiomeId;
                    byte flags = sem.TacticalFlags;

                    if (code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater) continue;

                    uint h = TerrainV6Math.DeriveCellHash(chunkSeed, lx, ly, 0x44533631u);
                    float y = OriginOffset.y + TerrainV6Height.DecodeCellHeight(code, sem.HeightTierAndRelief, TierStepMeters);
                    float cellX = baseWx + lx + 0.5f;
                    float cellZ = baseWz + ly + 0.5f;
                    byte wear = (byte)((h >> 16) & 0xFFu);

                    // ── 1. 贴地印花 Decal (0..7，无碰撞，严守 cap) ──
                    if (OutDecals.Length < cap)
                    {
                        EmitCellDecal(hx, hy, Halo, code, biomeId, flags, cellX, y, cellZ, h, wear);
                    }

                    // ── 2. 生态与崖脚散点 Scatter (0..7，严守 NoPropScatter/MainCorridor/LandmarkFootprint 与 cap) ──
                    if (OutScatter.Length < cap)
                    {
                        EmitCellScatter(hx, hy, Halo, code, biomeId, flags, Hazard32[idx32], cellX, y, cellZ, h, wear);
                    }
                }
            }
        }

        private void EmitCellDecal(int hx, int hy, int halo, byte code, byte biomeId, byte flags, float x, float y, float z, uint h, byte wear)
        {
            uint roll = h & 0xFFu;
            bool isJungleOrTemp = biomeId == BiomeIdV6.OvergrownJungle || biomeId == BiomeIdV6.TemperateValley;
            // 对齐 PlanetDecalV6.shader auxMeta bit24：道路/废墟/崖脚不随微地形下凹（与 PlanetGroundV6 一致）
            bool flatGround = code == TerrainCodeV6.Road || code == TerrainCodeV6.Ruin ||
                              (flags & (TacticalFlagBits.CoverEdge | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.MainCorridor)) != 0;
            byte decalFlag = (byte)(TerrainPropPackV6.KindFlagDecal | (flatGround ? 1 : 0));

            // (a) 道路双轨车辙（宽路内部以主轴直辙为主，仅真 L 型拐角放稀疏弯辙，彻底杜绝满地弧线堆叠）
            if (code == TerrainCodeV6.Road)
            {
                if (roll > 56u) return;
                int rN = TerrainCode36[(hy + 1) * halo + hx] == TerrainCodeV6.Road ? 1 : 0;
                int rS = TerrainCode36[(hy - 1) * halo + hx] == TerrainCodeV6.Road ? 1 : 0;
                int rE = TerrainCode36[hy * halo + (hx + 1)] == TerrainCodeV6.Road ? 1 : 0;
                int rW = TerrainCode36[hy * halo + (hx - 1)] == TerrainCodeV6.Road ? 1 : 0;
                int ns = rN + rS;
                int ew = rE + rW;
                bool isTrueCorner = (ns == 1 && ew == 1);
                if (isTrueCorner && roll <= 36u)
                {
                    float yaw = (rN == 1 && rE == 1) ? 0f : (rE == 1 && rS == 1 ? 90f : (rS == 1 && rW == 1 ? 180f : 270f));
                    AddInstance(ref OutDecals, new float3(x, y, z), yaw, 3.0f, 1f, 3.0f, TerrainDecalArchetypeV6.TireRutCurve, biomeId, 0, wear, decalFlag);
                }
                else
                {
                    float yaw = ew > ns ? 90f : 0f;
                    AddInstance(ref OutDecals, new float3(x, y, z), yaw, 2.0f, 1f, 3.4f, TerrainDecalArchetypeV6.TireRutStraight, biomeId, 0, wear, decalFlag);
                }
                return;
            }

            // (b) 焦土战痕/烟渍 = 5
            if (code == TerrainCodeV6.Scorched)
            {
                if (roll > 140u) return;
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);
                AddInstance(ref OutDecals, new float3(x, y, z), yaw, 3.2f, 1f, 3.2f, TerrainDecalArchetypeV6.ScorchSoot, biomeId, 0, wear, decalFlag);
                return;
            }

            // (c) 废墟水泥裂纹 = 2 / 废墟外裙碎砖边 = 7
            if (code == TerrainCodeV6.Ruin)
            {
                if (roll > 95u) return;
                float yaw = ((h >> 8) & 3u) * 90f;
                ushort arch = (flags & TacticalFlagBits.LandmarkFootprint) != 0 ? TerrainDecalArchetypeV6.ConcreteCrack : TerrainDecalArchetypeV6.RuinBrickEdge;
                AddInstance(ref OutDecals, new float3(x, y, z), yaw, 3.4f, 1f, 3.4f, arch, biomeId, 0, wear, decalFlag);
                return;
            }

            if (code != TerrainCodeV6.Buildable && code != TerrainCodeV6.Coast) return;

            // (d) 紧贴废墟印章外围 1 格平地：碎砖边=7（丛林内混出青苔泥=6）
            bool adjLandmark =
                (Semantic36[(hy + 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[(hy - 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx + 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx - 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0;
            if (adjLandmark && (flags & TacticalFlagBits.LandmarkFootprint) == 0 && roll <= 135u)
            {
                float yaw = ((h >> 8) & 3u) * 90f;
                ushort arch = (biomeId == BiomeIdV6.OvergrownJungle && (roll & 1u) == 0u) ? TerrainDecalArchetypeV6.JungleMudMoss : TerrainDecalArchetypeV6.RuinBrickEdge;
                AddInstance(ref OutDecals, new float3(x, y, z), yaw, 3.2f, 1f, 3.2f, arch, biomeId, 0, wear, (byte)(TerrainPropPackV6.KindFlagDecal | 1));
                return;
            }

            // (e) 崖脚过渡带（CoverEdge）：荒漠放风积黄沙裙=3，丛林/温带放湿泥青苔=6
            if ((flags & TacticalFlagBits.CoverEdge) != 0 && roll <= 150u)
            {
                GetNearestCliffDir(hx, hy, halo, out float wallYaw, out _);
                ushort arch = isJungleOrTemp ? TerrainDecalArchetypeV6.JungleMudMoss : TerrainDecalArchetypeV6.CliffSandDrift;
                AddInstance(ref OutDecals, new float3(x, y, z), wallYaw, 3.6f, 1f, 2.4f, arch, biomeId, 0, wear, decalFlag);
                return;
            }

            // (f) 开阔地表稀疏碎石=4 / 丛林湿苔=6
            if ((flags & TacticalFlagBits.LandmarkFootprint) == 0 && roll <= (isJungleOrTemp ? 36u : 18u))
            {
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);
                float sz = 1.9f + ((h >> 20) & 0x0Fu) * 0.08f;
                ushort arch = isJungleOrTemp ? TerrainDecalArchetypeV6.JungleMudMoss : TerrainDecalArchetypeV6.FlatPebbles;
                AddInstance(ref OutDecals, new float3(x, y, z), yaw, sz, 1f, sz, arch, biomeId, 0, wear, decalFlag);
            }
        }

        private void EmitCellScatter(int hx, int hy, int halo, byte code, byte biomeId, byte flags, byte hazard, float x, float y, float z, uint h, byte wear)
        {
            uint roll = (h >> 4) & 0xFFu;
            bool isJungle = biomeId == BiomeIdV6.OvergrownJungle;
            bool isTemp = biomeId == BiomeIdV6.TemperateValley;

            // 严守道路、竞技场中心、核心保护区与废墟内部禁散点红线
            if ((flags & (TacticalFlagBits.NoPropScatter | TacticalFlagBits.MainCorridor | TacticalFlagBits.LandmarkFootprint | TacticalFlagBits.ArenaFloor)) != 0)
            {
                return;
            }
            if (code == TerrainCodeV6.Road || code == TerrainCodeV6.Ramp || code == TerrainCodeV6.CoverWall)
            {
                return;
            }

            // (a) 崖顶稀疏枯黄草簇（4）或丛林崖顶灌木/藤蔓（5/6）
            if (code == TerrainCodeV6.Cliff || code == TerrainCodeV6.LowCliff)
            {
                if (roll > (isJungle ? 58u : 28u)) return;
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                float sc = 0.85f + ((h >> 20) & 0x0Fu) * 0.025f;
                ushort arch = isJungle
                    ? (((roll & 1u) == 0u) ? TerrainScatterArchetypeV6.JungleVine : TerrainScatterArchetypeV6.JungleShrub)
                    : TerrainScatterArchetypeV6.DryScrub;
                AddInstance(ref OutScatter, new float3(x, y - 0.05f, z), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (b) 崖脚依附散点（标杆图二灵魂细节：斜倚锈铁皮=0、破木架=1、油桶木箱=2；丛林崖脚加攀藤=5）
            if ((flags & TacticalFlagBits.CoverEdge) != 0 && code == TerrainCodeV6.Buildable)
            {
                if (roll > 64u) return;
                GetNearestCliffDir(hx, hy, halo, out float wallYaw, out float2 towardCliff);
                float jAlong = (((h >> 12) & 0x3Fu) / 63f - 0.5f) * 0.45f;
                float3 pos = new float3(x + towardCliff.x * 0.34f - towardCliff.y * jAlong, y, z + towardCliff.y * 0.34f + towardCliff.x * jAlong);
                float sc = 0.90f + ((h >> 20) & 0x0Fu) * 0.02f;
                ushort arch;
                if (isJungle && (roll % 3u) == 0u)
                {
                    arch = TerrainScatterArchetypeV6.JungleVine;
                }
                else
                {
                    uint m = roll % 3u;
                    arch = m == 0u ? TerrainScatterArchetypeV6.IronSheet : (m == 1u ? TerrainScatterArchetypeV6.WoodFrame : TerrainScatterArchetypeV6.BarrelCrate);
                }
                AddInstance(ref OutScatter, pos, wallYaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (c) 废墟街肩与路侧：歪斜断电路灯=3、油桶木箱=2；丛林废墟外缘加攀墙藤蔓=5
            bool adjRoad =
                TerrainCode36[(hy + 1) * halo + hx] == TerrainCodeV6.Road ||
                TerrainCode36[(hy - 1) * halo + hx] == TerrainCodeV6.Road ||
                TerrainCode36[hy * halo + (hx + 1)] == TerrainCodeV6.Road ||
                TerrainCode36[hy * halo + (hx - 1)] == TerrainCodeV6.Road;
            bool adjLandmark =
                (Semantic36[(hy + 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[(hy - 1) * halo + hx].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx + 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0 ||
                (Semantic36[hy * halo + (hx - 1)].TacticalFlags & TacticalFlagBits.LandmarkFootprint) != 0;

            if (adjLandmark && isJungle && roll <= 95u)
            {
                float yaw = ((h >> 12) & 3u) * 90f;
                float sc = 0.95f + ((h >> 20) & 0x0Fu) * 0.025f;
                AddInstance(ref OutScatter, new float3(x, y, z), yaw, sc, sc, sc, TerrainScatterArchetypeV6.JungleVine, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }
            if ((adjRoad || code == TerrainCodeV6.Ruin) && roll <= 26u)
            {
                float yaw = ((h >> 12) & 0xFFu) * (360f / 256f);
                ushort arch = (adjRoad && (roll & 1u) == 0u) ? TerrainScatterArchetypeV6.TiltedLamp : TerrainScatterArchetypeV6.BarrelCrate;
                AddInstance(ref OutScatter, new float3(x, y, z), yaw, 1f, 1f, 1f, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }

            // (d) 丛林 BiomeId=8（及温带草甸 BiomeId=9）原野植被：阔叶灌木=6、废土丛林矮乔木=7
            if (isJungle && code == TerrainCodeV6.Buildable)
            {
                if (roll > 52u) return;
                float jx = (((h >> 12) & 0x3Fu) / 63f - 0.5f) * 0.55f;
                float jz = (((h >> 18) & 0x3Fu) / 63f - 0.5f) * 0.55f;
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);
                bool isTree = roll <= 16u && !adjRoad;
                float sc = isTree ? (0.88f + ((h >> 24) & 0x0Fu) * 0.024f) : (0.80f + ((h >> 24) & 0x0Fu) * 0.03f);
                ushort arch = isTree ? TerrainScatterArchetypeV6.JungleTree : TerrainScatterArchetypeV6.JungleShrub;
                AddInstance(ref OutScatter, new float3(x + jx, y, z + jz), yaw, sc, sc, sc, arch, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
                return;
            }
            if (isTemp && code == TerrainCodeV6.Buildable && roll <= 20u)
            {
                float yaw = ((h >> 8) & 0xFFu) * (360f / 256f);
                float sc = 0.78f + ((h >> 24) & 0x0Fu) * 0.022f;
                AddInstance(ref OutScatter, new float3(x, y, z), yaw, sc, sc, sc, TerrainScatterArchetypeV6.JungleShrub, biomeId, hazard, wear, TerrainPropPackV6.KindFlagScatter);
            }
        }

        private void GetNearestCliffDir(int hx, int hy, int halo, out float wallYawDeg, out float2 towardCliff)
        {
            if (IsCliff(TerrainCode36[(hy + 1) * halo + hx])) { wallYawDeg = 180f; towardCliff = new float2(0f, 1f); return; }
            if (IsCliff(TerrainCode36[(hy - 1) * halo + hx])) { wallYawDeg = 0f;   towardCliff = new float2(0f, -1f); return; }
            if (IsCliff(TerrainCode36[hy * halo + (hx + 1)])) { wallYawDeg = 90f;  towardCliff = new float2(1f, 0f); return; }
            if (IsCliff(TerrainCode36[hy * halo + (hx - 1)])) { wallYawDeg = 270f; towardCliff = new float2(-1f, 0f); return; }
            wallYawDeg = 0f;
            towardCliff = float2.zero;
        }

        private static bool IsCliff(byte c) => c == TerrainCodeV6.Cliff || c == TerrainCodeV6.LowCliff;

        private void AddInstance(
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
            quaternion q = quaternion.RotateY(math.radians(yawDeg));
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

        /// <summary>托管包装：生成单 Chunk Dual-Grid 砂岩断崖 Trim 32B 实例（读取 36×36 Halo，0 GC 复算）。</summary>
        public static void EmitChunkCliffTrims(
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode36,
            ChunkSemanticCell[] semantic36,
            NativeList<TerrainPropInstance> outTrims,
            Vector3 originOffset,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters)
        {
            if (!outTrims.IsCreated) return;
            outTrims.Clear();
            if (lod == TerrainV6LodLevel.Lod2_Coarse8 || terrainCode36 == null || semantic36 == null) return;
            if (terrainCode36.Length != TerrainV6Const.MeshHaloCells || semantic36.Length != TerrainV6Const.MeshHaloCells) return;

            var naCode36 = new NativeArray<byte>(terrainCode36, Allocator.TempJob);
            var naSem36 = new NativeArray<ChunkSemanticCell>(semantic36, Allocator.TempJob);

            var job = new JobEmitCliffTrimsV6
            {
                PlanetSeed = planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TerrainCode36 = naCode36,
                Semantic36 = naSem36,
                OutTrims = outTrims,
            };
            job.Run();

            naCode36.Dispose();
            naSem36.Dispose();
        }

        /// <summary>托管包装：生成单 Chunk 贴地印花（0..7）与生态/崖脚散点（0..7）32B 实例。</summary>
        public static void EmitChunkDecalsAndScatter(
            uint planetSeed,
            int chunkX,
            int chunkY,
            TerrainV6LodLevel lod,
            int sliceIndex,
            byte[] terrainCode36,
            byte[] hazard32,
            ChunkSemanticCell[] semantic36,
            NativeList<TerrainPropInstance> outDecals,
            NativeList<TerrainPropInstance> outScatter,
            Vector3 originOffset,
            float tierStepMeters = TerrainV6Const.DefaultTierStepMeters)
        {
            if (outDecals.IsCreated) outDecals.Clear();
            if (outScatter.IsCreated) outScatter.Clear();
            if (lod == TerrainV6LodLevel.Lod2_Coarse8 || !outDecals.IsCreated || !outScatter.IsCreated) return;
            if (terrainCode36 == null || hazard32 == null || semantic36 == null) return;
            if (terrainCode36.Length != TerrainV6Const.MeshHaloCells ||
                hazard32.Length != TerrainV6Const.ChunkCells ||
                semantic36.Length != TerrainV6Const.MeshHaloCells) return;

            var naCode36 = new NativeArray<byte>(terrainCode36, Allocator.TempJob);
            var naHaz32 = new NativeArray<byte>(hazard32, Allocator.TempJob);
            var naSem36 = new NativeArray<ChunkSemanticCell>(semantic36, Allocator.TempJob);

            var job = new JobEmitDecalsAndScatterV6
            {
                PlanetSeed = planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = new float3(originOffset.x, originOffset.y, originOffset.z),
                TerrainCode36 = naCode36,
                Hazard32 = naHaz32,
                Semantic36 = naSem36,
                OutDecals = outDecals,
                OutScatter = outScatter,
            };
            job.Run();

            naCode36.Dispose();
            naHaz32.Dispose();
            naSem36.Dispose();
        }
    }

    /// <summary>
    /// 供阶段 2 HotFix TerrainV6WorldPresenter 零 GC 零原生容器调用的多桶实例生成与打包门面：
    /// 内部预分配持久原生工作缓冲（TerrainCode36 / Hazard32 / Semantic36 + Trim/Decal/Scatter 输出列表），
    /// 直接输出纯 32B 打包字节数组，稳态 0 B/帧 托管 GC。
    /// </summary>
    public sealed class TerrainV6DetailBatchEmitter : IDisposable
    {
        private NativeArray<byte> _code36;
        private NativeArray<byte> _haz32;
        private NativeArray<ChunkSemanticCell> _sem36;
        private NativeList<TerrainPropInstance> _tmpTrims;
        private NativeList<TerrainPropInstance> _tmpDecals;
        private NativeList<TerrainPropInstance> _tmpScatter;
        private bool _disposed;

        public TerrainV6DetailBatchEmitter()
        {
            _code36 = new NativeArray<byte>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _haz32 = new NativeArray<byte>(TerrainV6Const.ChunkCells, Allocator.Persistent);
            _sem36 = new NativeArray<ChunkSemanticCell>(TerrainV6Const.MeshHaloCells, Allocator.Persistent);
            _tmpTrims = new NativeList<TerrainPropInstance>(256, Allocator.Persistent);
            _tmpDecals = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
            _tmpScatter = new NativeList<TerrainPropInstance>(128, Allocator.Persistent);
        }

        /// <summary>
        /// 为单个 Chunk 同步生成全部断崖 Trim、贴地印花 Decal 与生态散点 Scatter（纯 Burst，0 托管分配），
        /// 结果暂存于原生缓冲，随后可用 Copy*PackedBytes 直接拷入对应渲染桶。
        /// </summary>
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

            float3 off = new float3(originOffset.x, originOffset.y, originOffset.z);

            var trimJob = new JobEmitCliffTrimsV6
            {
                PlanetSeed = planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = off,
                TerrainCode36 = _code36,
                Semantic36 = _sem36,
                OutTrims = _tmpTrims,
            };
            trimJob.Run();

            var dsJob = new JobEmitDecalsAndScatterV6
            {
                PlanetSeed = planetSeed,
                ChunkX = chunkX,
                ChunkY = chunkY,
                Lod = lod,
                ChunkSliceIndex = sliceIndex,
                TierStepMeters = tierStepMeters,
                OriginOffset = off,
                TerrainCode36 = _code36,
                Hazard32 = _haz32,
                Semantic36 = _sem36,
                OutDecals = _tmpDecals,
                OutScatter = _tmpScatter,
            };
            dsJob.Run();

            trimCount = _tmpTrims.Length;
            decalCount = _tmpDecals.Length;
            scatterCount = _tmpScatter.Length;
        }

        public int TrimCount => _tmpTrims.IsCreated ? _tmpTrims.Length : 0;
        public int DecalCount => _tmpDecals.IsCreated ? _tmpDecals.Length : 0;
        public int ScatterCount => _tmpScatter.IsCreated ? _tmpScatter.Length : 0;

        /// <summary>按原型编号筛选并追加拷出 32B 字节（archetypeFilter &lt; 0 表示全部拷出，如贴地印花合进单张 4×2 图集桶）。</summary>
        public int CopyTrimBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpTrims, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyDecalBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpDecals, dstBuffer, dstInstanceOffset, archetypeFilter);

        public int CopyScatterBytes(byte[] dstBuffer, int dstInstanceOffset, int archetypeFilter = -1) =>
            CopyFilteredBytes(_tmpScatter, dstBuffer, dstInstanceOffset, archetypeFilter);

        /// <summary>将单个 PlannedLandmarkSlot 打包为 32B TerrainPropInstance 并写入目标字节数组（供废墟印章合批）。</summary>
        public static bool WriteLandmarkInstance(
            in PlannedLandmarkSlot slot,
            Vector3 originOffset,
            int sliceIndex,
            byte lod,
            byte[] dstBuffer,
            int dstInstanceOffset)
        {
            if (dstBuffer == null || dstInstanceOffset < 0 || (dstInstanceOffset + 1) * 32 > dstBuffer.Length) return false;
            float y = originOffset.y + TerrainV6Height.TierBaseMeters(slot.ElevationTier);
            quaternion q = quaternion.RotateY(math.radians((slot.Rotation90 & 3) * 90f));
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

            var filtered = new NativeList<TerrainPropInstance>(math.min(list.Length, maxSlots), Allocator.Temp);
            for (int i = 0; i < list.Length && filtered.Length < maxSlots; i++)
            {
                TerrainPropInstance item = list[i];
                if ((item.AuxMeta & 0xFFFFu) == (uint)archetypeFilter)
                {
                    filtered.Add(item);
                }
            }
            int written = filtered.Length;
            if (written > 0)
            {
                NativeArray<byte> src = filtered.AsArray().Reinterpret<byte>(32);
                NativeArray<byte>.Copy(src, 0, dstBuffer, dstInstanceOffset * 32, written * 32);
            }
            filtered.Dispose();
            return written;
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
