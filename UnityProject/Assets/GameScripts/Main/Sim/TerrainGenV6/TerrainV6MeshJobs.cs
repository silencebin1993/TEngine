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
    /// Burst 3 级 Chunk LOD 地表网格构建（0 托管 GC、0 CombineMeshes、0 MeshCollider）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildTerrainMeshV6 : IJob
    {
        public int GridDim; // 32 (LOD0), 16 (LOD1), 8 (LOD2)
        public float TierStepMeters;
        public int ControlSlice;

        [ReadOnly] public NativeArray<byte> TerrainCode;
        [ReadOnly] public NativeArray<ChunkSemanticCell> Semantic;
        [WriteOnly] public NativeArray<TerrainV6Vertex> OutVerts;
        [WriteOnly] public NativeArray<uint> OutIndices;

        public void Execute()
        {
            const int CS = TerrainV6Const.ChunkSize;
            int step = CS / GridDim;
            int vDim = GridDim + 1;
            int vertexCount = vDim * vDim;

            var heights = new NativeArray<float>(vertexCount, Allocator.Temp);
            for (int vy = 0; vy < vDim; vy++)
            {
                int cy = math.min(vy * step, CS - 1);
                for (int vx = 0; vx < vDim; vx++)
                {
                    int cx = math.min(vx * step, CS - 1);
                    // 周边 4 格高程均值消除相邻坡/平地顶点裂隙
                    float sumH = 0f;
                    int cnt = 0;
                    for (int dy = -1; dy <= 0; dy++)
                    {
                        int sy = math.clamp(vy * step + dy, 0, CS - 1);
                        for (int dx = -1; dx <= 0; dx++)
                        {
                            int sx = math.clamp(vx * step + dx, 0, CS - 1);
                            int sIdx = sy * CS + sx;
                            sumH += TerrainV6Height.DecodeCellHeight(TerrainCode[sIdx], Semantic[sIdx].HeightTierAndRelief, TierStepMeters);
                            cnt++;
                        }
                    }
                    heights[vy * vDim + vx] = cnt > 0 ? (sumH / cnt) : TerrainV6Height.DecodeCellHeight(TerrainCode[cy * CS + cx], Semantic[cy * CS + cx].HeightTierAndRelief, TierStepMeters);
                }
            }

            float cellWorldSpan = step;
            float invDim = 1.0f / GridDim;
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
            heights.Dispose();

            int write = 0;
            for (int gy = 0; gy < GridDim; gy++)
            {
                for (int gx = 0; gx < GridDim; gx++)
                {
                    uint v00 = (uint)(gy * vDim + gx);
                    uint v10 = v00 + 1;
                    uint v01 = (uint)((gy + 1) * vDim + gx);
                    uint v11 = v01 + 1;

                    // Unity 左手系顺时针正面 (+Y 朝上)
                    OutIndices[write++] = v00;
                    OutIndices[write++] = v01;
                    OutIndices[write++] = v11;
                    OutIndices[write++] = v00;
                    OutIndices[write++] = v11;
                    OutIndices[write++] = v10;
                }
            }
        }
    }

    /// <summary>
    /// Burst 水体网格构建（单块仅含 Water/DeepWater/AcidMarsh 区域面片，附带顶点烘焙深度/岸距/液体模式，无水域输出 0 顶点）。
    /// </summary>
    [BurstCompile(CompileSynchronously = true)]
    public struct JobBuildWaterMeshV6 : IJob
    {
        public int GridDim; // 32 / 16 / 8
        public float WaterLevelY;

        [ReadOnly] public NativeArray<byte> TerrainCode;
        public Mesh.MeshData MeshData;
        public NativeArray<int> OutQuadCount; // length = 1

        private static bool IsLiquidCell(byte code) =>
            code == TerrainCodeV6.Water || code == TerrainCodeV6.DeepWater || code == TerrainCodeV6.AcidMarsh;

        public void Execute()
        {
            const int CS = TerrainV6Const.ChunkSize;
            int step = CS / GridDim;

            var waterCells = new NativeList<int4>(GridDim * GridDim, Allocator.Temp); // x, y, depthByte, modeByte
            for (int gy = 0; gy < GridDim; gy++)
            {
                int cy = gy * step;
                for (int gx = 0; gx < GridDim; gx++)
                {
                    int cx = gx * step;
                    bool hasWater = false;
                    byte maxDepth = 0;
                    byte mode = 0;
                    for (int dy = 0; dy < step; dy++)
                    {
                        for (int dx = 0; dx < step; dx++)
                        {
                            byte code = TerrainCode[(cy + dy) * CS + (cx + dx)];
                            if (IsLiquidCell(code))
                            {
                                hasWater = true;
                                byte d = code == TerrainCodeV6.DeepWater ? (byte)245 : (code == TerrainCodeV6.Water ? (byte)170 : (byte)110);
                                if (d > maxDepth) maxDepth = d;
                                if (code == TerrainCodeV6.AcidMarsh && mode == 0) mode = 2;
                            }
                        }
                    }
                    if (hasWater) waterCells.Add(new int4(gx, gy, maxDepth, mode));
                }
            }

            int quadCount = waterCells.Length;
            OutQuadCount[0] = quadCount;

            var layout = new NativeArray<VertexAttributeDescriptor>(5, Allocator.Temp);
            layout[0] = new VertexAttributeDescriptor(VertexAttribute.Position, VertexAttributeFormat.Float32, 3);
            layout[1] = new VertexAttributeDescriptor(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3);
            layout[2] = new VertexAttributeDescriptor(VertexAttribute.Tangent, VertexAttributeFormat.Float32, 4);
            layout[3] = new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4);
            layout[4] = new VertexAttributeDescriptor(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2);

            if (quadCount == 0)
            {
                MeshData.SetVertexBufferParams(0, layout);
                MeshData.SetIndexBufferParams(0, IndexFormat.UInt32);
                layout.Dispose();
                MeshData.subMeshCount = 1;
                MeshData.SetSubMesh(0, new SubMeshDescriptor(0, 0, MeshTopology.Triangles));
                waterCells.Dispose();
                return;
            }

            int vertexCount = quadCount * 4;
            int indexCount = quadCount * 6;
            MeshData.SetVertexBufferParams(vertexCount, layout);
            MeshData.SetIndexBufferParams(indexCount, IndexFormat.UInt32);
            layout.Dispose();

            NativeArray<TerrainV6WaterVertex> verts = MeshData.GetVertexData<TerrainV6WaterVertex>();
            NativeArray<uint> indices = MeshData.GetIndexData<uint>();

            float span = step;
            float invCs = 1.0f / CS;
            const float bankOverlap = 0.16f;
            for (int q = 0; q < quadCount; q++)
            {
                int4 g = waterCells[q];
                int cx0 = g.x * step;
                int cy0 = g.y * step;
                int cx1 = math.min(CS - 1, cx0 + step - 1);
                int cy1 = math.min(CS - 1, cy0 + step - 1);

                // 贴岸一侧微微外延 0.16m 埋入倾斜岸坡，彻底消除水岸缝隙
                bool padL = cx0 > 0 && !IsLiquidCell(TerrainCode[cy0 * CS + (cx0 - 1)]);
                bool padR = cx1 < CS - 1 && !IsLiquidCell(TerrainCode[cy0 * CS + (cx1 + 1)]);
                bool padD = cy0 > 0 && !IsLiquidCell(TerrainCode[(cy0 - 1) * CS + cx0]);
                bool padU = cy1 < CS - 1 && !IsLiquidCell(TerrainCode[(cy1 + 1) * CS + cx0]);

                float x0 = g.x * span - (padL ? bankOverlap : 0f);
                float z0 = g.y * span - (padD ? bankOverlap : 0f);
                float x1 = g.x * span + span + (padR ? bankOverlap : 0f);
                float z1 = g.y * span + span + (padU ? bankOverlap : 0f);

                byte depthB = (byte)g.z;
                byte modeB = (byte)g.w;
                byte shoreR = (padL || padR || padD || padU) ? (byte)115 : (byte)255;
                var vCol = new Color32(shoreR, depthB, modeB, 255);

                int vBase = q * 4;
                verts[vBase + 0] = new TerrainV6WaterVertex { Position = new float3(x0, WaterLevelY, z0), Normal = new float3(0, 1, 0), Tangent = new float4(1, 0, 0, 1), Color = vCol, Uv = new float2(x0 * invCs, z0 * invCs) };
                verts[vBase + 1] = new TerrainV6WaterVertex { Position = new float3(x1, WaterLevelY, z0), Normal = new float3(0, 1, 0), Tangent = new float4(1, 0, 0, 1), Color = vCol, Uv = new float2(x1 * invCs, z0 * invCs) };
                verts[vBase + 2] = new TerrainV6WaterVertex { Position = new float3(x0, WaterLevelY, z1), Normal = new float3(0, 1, 0), Tangent = new float4(1, 0, 0, 1), Color = vCol, Uv = new float2(x0 * invCs, z1 * invCs) };
                verts[vBase + 3] = new TerrainV6WaterVertex { Position = new float3(x1, WaterLevelY, z1), Normal = new float3(0, 1, 0), Tangent = new float4(1, 0, 0, 1), Color = vCol, Uv = new float2(x1 * invCs, z1 * invCs) };

                int iBase = q * 6;
                uint u0 = (uint)vBase;
                indices[iBase + 0] = u0 + 0;
                indices[iBase + 1] = u0 + 2;
                indices[iBase + 2] = u0 + 3;
                indices[iBase + 3] = u0 + 0;
                indices[iBase + 4] = u0 + 3;
                indices[iBase + 5] = u0 + 1;
            }

            MeshData.subMeshCount = 1;
            MeshData.SetSubMesh(0, new SubMeshDescriptor(0, indexCount, MeshTopology.Triangles),
                MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices);
            waterCells.Dispose();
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

            int dim = GridDimForLod(lod);
            int vDim = dim + 1;
            int vertexCount = vDim * vDim;
            int indexCount = dim * dim * 6;

            var naCode = new NativeArray<byte>(terrainCode, Allocator.TempJob);
            var naSem = new NativeArray<ChunkSemanticCell>(semantic, Allocator.TempJob);
            var outVerts = new NativeArray<TerrainV6Vertex>(vertexCount, Allocator.TempJob);
            var outIndices = new NativeArray<uint>(indexCount, Allocator.TempJob);

            var job = new JobBuildTerrainMeshV6
            {
                GridDim = dim,
                TierStepMeters = tierStepMeters,
                ControlSlice = controlSlice,
                TerrainCode = naCode,
                Semantic = naSem,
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
            naCode.Dispose();
            naSem.Dispose();
        }

        public static bool BuildChunkWaterMesh(
            byte[] terrainCode,
            TerrainV6LodLevel lod,
            Mesh targetMesh,
            float waterLevelY = -0.18f)
        {
            if (terrainCode == null || targetMesh == null || terrainCode.Length != TerrainV6Const.ChunkCells) return false;

            int dim = GridDimForLod(lod);
            var naCode = new NativeArray<byte>(terrainCode, Allocator.TempJob);
            var outQuad = new NativeArray<int>(1, Allocator.TempJob);
            Mesh.MeshDataArray mda = Mesh.AllocateWritableMeshData(1);

            var job = new JobBuildWaterMeshV6
            {
                GridDim = dim,
                WaterLevelY = waterLevelY,
                TerrainCode = naCode,
                MeshData = mda[0],
                OutQuadCount = outQuad,
            };
            job.Run();

            int quads = outQuad[0];
            Mesh.ApplyAndDisposeWritableMeshData(mda, targetMesh, MeshUpdateFlags.DontRecalculateBounds);
            targetMesh.bounds = new Bounds(new Vector3(16f, waterLevelY, 16f), new Vector3(32f, 2f, 32f));

            naCode.Dispose();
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
