// PL-INF-03a → production/design/presentation-track/handoff/PL-INF-03a.md
using System;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-INF-03a Burst 友好双线性地表瓦片采样器（值类型，零虚调用，无 GC）。
    /// 供散点、尘土、履带印、液体与贴地悬挂在 Burst Job 中高频查询。
    /// </summary>
    public struct SurfaceTile : IDisposable
    {
        public NativeArray<float> Heights;
        public NativeArray<byte> SurfaceKinds;
        public int Width;
        public int Height;
        public float2 OriginXZ;
        public float CellSize;

        public bool IsCreated => Heights.IsCreated && SurfaceKinds.IsCreated;

        public static SurfaceTile Create(int width, int height, float2 originXZ, float cellSize, Allocator allocator)
        {
            return new SurfaceTile
            {
                Heights = new NativeArray<float>(math.max(1, width * height), allocator),
                SurfaceKinds = new NativeArray<byte>(math.max(1, width * height), allocator),
                Width = math.max(1, width),
                Height = math.max(1, height),
                OriginXZ = originXZ,
                CellSize = math.max(0.01f, cellSize),
            };
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float SampleHeightBilinear(float2 worldXZ)
        {
            if (!Heights.IsCreated || Width <= 0 || Height <= 0) return 0f;
            float gx = (worldXZ.x - OriginXZ.x) / CellSize;
            float gz = (worldXZ.y - OriginXZ.y) / CellSize;
            int x0 = math.clamp((int)math.floor(gx), 0, Width - 1);
            int z0 = math.clamp((int)math.floor(gz), 0, Height - 1);
            int x1 = math.min(x0 + 1, Width - 1);
            int z1 = math.min(z0 + 1, Height - 1);
            float tx = math.clamp(gx - x0, 0f, 1f);
            float tz = math.clamp(gz - z0, 0f, 1f);

            float h00 = Heights[z0 * Width + x0];
            float h10 = Heights[z0 * Width + x1];
            float h01 = Heights[z1 * Width + x0];
            float h11 = Heights[z1 * Width + x1];
            return math.lerp(math.lerp(h00, h10, tx), math.lerp(h01, h11, tx), tz);
        }

        public byte SampleKind(float2 worldXZ)
        {
            if (!SurfaceKinds.IsCreated) return 0;
            int x = math.clamp((int)math.round((worldXZ.x - OriginXZ.x) / CellSize), 0, Width - 1);
            int z = math.clamp((int)math.round((worldXZ.y - OriginXZ.y) / CellSize), 0, Height - 1);
            return SurfaceKinds[z * Width + x];
        }

        public void Dispose()
        {
            if (Heights.IsCreated) Heights.Dispose();
            if (SurfaceKinds.IsCreated) SurfaceKinds.Dispose();
        }
    }
}
