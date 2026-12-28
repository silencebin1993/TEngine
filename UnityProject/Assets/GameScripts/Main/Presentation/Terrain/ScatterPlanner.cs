// PL-TER-01 → production/design/presentation-track/handoff/PL-TER-01.md
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    public struct ScatterInstance
    {
        public float3 Position;
        public float YawRad;
        public float Scale;
        public float Height;
        public float FootprintRadius;
        public byte Variant;
    }

    /// <summary>
    /// PL-TER-01 确定性地物散布器（纯整数哈希，严格避让占用/带/管/资源/熔坑/未探索/核心框）。
    /// 可走格高 ≤ 0.2m、占地半径 ≤ 0.35m；单区块 ≤ 160 实例；稳态 0 GC。
    /// </summary>
    public static class ScatterPlanner
    {
        public const int MaxPerChunk = 160;
        public const float MaxWalkableHeight = 0.20f;
        public const float MaxWalkableRadius = 0.35f;

        public static uint Hash(int seed, int x, int z)
        {
            uint h = (uint)seed ^ 0x9E3779B9u;
            h ^= (uint)x * 0x85EBCA6Bu;
            h = (h << 13) | (h >> 19);
            h ^= (uint)z * 0xC2B2AE35u;
            h ^= h >> 16;
            h *= 0x7FEB352Du;
            h ^= h >> 15;
            return h;
        }

        public static bool CanPlaceOnCell(bool explored, bool occupied, bool hasBeltOrPipe, bool isResource, bool isMeltPit, bool inCoreReserve)
        {
            return explored && !occupied && !hasBeltOrPipe && !isResource && !isMeltPit && !inCoreReserve;
        }

        public static int GenerateCellScatter(
            int seed,
            int cellX,
            int cellZ,
            bool isCliff,
            ScatterInstance[] outBuf,
            int outOffset,
            int maxOut)
        {
            if (outBuf == null || outOffset >= maxOut || outOffset >= outBuf.Length) return 0;
            uint h = Hash(seed, cellX, cellZ);
            if ((h & 3u) != 0u) return 0; // ~25% 稀疏散布

            float fx = ((h >> 8) & 0xFFu) / 255f - 0.5f;
            float fz = ((h >> 16) & 0xFFu) / 255f - 0.5f;
            float yaw = ((h >> 24) & 0xFFu) / 255f * math.PI * 2f;
            float maxH = isCliff ? 0.95f : MaxWalkableHeight;
            float maxR = isCliff ? 0.45f : MaxWalkableRadius;
            float t = ((h >> 4) & 0xFu) / 15f;

            outBuf[outOffset] = new ScatterInstance
            {
                Position = new float3(cellX + fx * 0.6f, 0f, cellZ + fz * 0.6f),
                YawRad = yaw,
                Scale = 0.6f + t * 0.5f,
                Height = math.lerp(0.06f, maxH, t),
                FootprintRadius = math.lerp(0.12f, maxR, t),
                Variant = (byte)((h >> 2) & 3u),
            };
            return 1;
        }
    }
}
