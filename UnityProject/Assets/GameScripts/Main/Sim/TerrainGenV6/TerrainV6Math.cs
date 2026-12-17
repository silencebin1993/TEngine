using System;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// GenV6 纯整数 / 16.16 定点确定性数学库。
    /// 保证跨平台、Burst Worker 与托管测试路径逐字节一致，严禁使用浮点三角函数与随机流。
    /// </summary>
    public static class TerrainV6Math
    {
        public const int OneQ16 = 65536;
        public const int HalfQ16 = 32768;

        public const uint SaltPlanet = 0x504C4E54u; // "PLNT"
        public const uint SaltStage = 0x50415353u;  // "PASS"
        public const uint SaltChunk = 0x43484E4Bu;  // "CHNK"
        public const uint SaltCell = 0x43454C4Cu;   // "CELL"
        public const uint SaltProp = 0x50524F50u;   // "PROP"

        public static uint Hash(uint a, uint b, uint c, uint salt)
        {
            uint h = 2166136261u ^ salt;
            h = (h ^ a) * 16777619u;
            h = (h ^ b) * 16777619u;
            h = (h ^ c) * 16777619u;
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return h;
        }

        public static uint DerivePlanetSeed(uint worldSeed, uint planetSalt) =>
            Hash(worldSeed, planetSalt, 0u, SaltPlanet);

        public static uint DeriveStageSeed(uint planetSeed, uint passOpId, int genVersion) =>
            Hash(planetSeed, passOpId, unchecked((uint)genVersion), SaltStage);

        public static uint DeriveChunkSeed(uint stageSeed, int cx, int cy) =>
            Hash(stageSeed, unchecked((uint)cx), unchecked((uint)cy), SaltChunk);

        public static uint DeriveCellHash(uint chunkSeed, int lx, int ly, uint salt) =>
            Hash(chunkSeed, unchecked((uint)(lx | (ly << 5))), salt, SaltCell);

        public static int RangeInt(uint hash, int minInclusive, int maxExclusive)
        {
            if (maxExclusive <= minInclusive) return minInclusive;
            uint span = unchecked((uint)(maxExclusive - minInclusive));
            return minInclusive + (int)(hash % span);
        }

        public static int FloorDiv(int a, int b)
        {
            int q = a / b;
            int r = a % b;
            if (r != 0 && ((r < 0) != (b < 0))) q--;
            return q;
        }

        public static long PackChunkKey(int cx, int cy) =>
            ((long)cx << 32) | (uint)cy;

        /// <summary>16.16 定点值噪声，返回 [0, 65536]。</summary>
        public static int ValueNoiseQ16(int xQ16, int yQ16, uint seed)
        {
            int ix = xQ16 >> 16;
            int iy = yQ16 >> 16;
            int fx = xQ16 & 0xFFFF;
            int fy = yQ16 & 0xFFFF;

            // Hermite 3t^2 - 2t^3 in Q16
            int ux = SmoothQ16(fx);
            int uy = SmoothQ16(fy);

            int v00 = LatticeQ16(ix, iy, seed);
            int v10 = LatticeQ16(ix + 1, iy, seed);
            int v01 = LatticeQ16(ix, iy + 1, seed);
            int v11 = LatticeQ16(ix + 1, iy + 1, seed);

            int a = v00 + (int)(((long)(v10 - v00) * ux) >> 16);
            int b = v01 + (int)(((long)(v11 - v01) * ux) >> 16);
            return a + (int)(((long)(b - a) * uy) >> 16);
        }

        /// <summary>3-Octave 定点 FBM，返回 [0, 65536]。</summary>
        public static int Fbm3Q16(int wx, int wy, int freqQ16, uint seed)
        {
            int x1 = wx * freqQ16;
            int y1 = wy * freqQ16;
            int n1 = ValueNoiseQ16(x1, y1, seed);
            int n2 = ValueNoiseQ16(x1 << 1, y1 << 1, seed ^ 0x9E3779B9u);
            int n3 = ValueNoiseQ16(x1 << 2, y1 << 2, seed ^ 0x85EBCA6Bu);
            // 权重 4/7 + 2/7 + 1/7
            return (n1 * 4 + n2 * 2 + n3) / 7;
        }

        /// <summary>Ridged 山脊噪声 [0, 65536]，用于连续山脉/峡谷脊线。</summary>
        public static int RidgedQ16(int wx, int wy, int freqQ16, uint seed)
        {
            int n = Fbm3Q16(wx, wy, freqQ16, seed);
            int d = math.abs(n - HalfQ16) * 2; // 0..65536
            return OneQ16 - d;
        }

        /// <summary>定点域翘曲（Domain Warping），消除硬直线/正圆边界。</summary>
        public static void DomainWarp(int wx, int wy, int ampCells, int freqQ16, uint seed, out int warpedX, out int warpedY)
        {
            int nx = ValueNoiseQ16(wx * freqQ16, wy * freqQ16, seed ^ 0x11A3F9B1u) - HalfQ16;
            int ny = ValueNoiseQ16(wx * freqQ16, wy * freqQ16, seed ^ 0x72C49D37u) - HalfQ16;
            warpedX = wx + (int)(((long)nx * ampCells) >> 15);
            warpedY = wy + (int)(((long)ny * ampCells) >> 15);
        }

        public static long DistSqToSegment(int px, int py, int ax, int ay, int bx, int by)
        {
            long vx = bx - ax;
            long vy = by - ay;
            long wx = px - ax;
            long wy = py - ay;
            long lenSq = vx * vx + vy * vy;
            if (lenSq <= 0) return wx * wx + wy * wy;
            long dot = wx * vx + wy * vy;
            if (dot <= 0) return wx * wx + wy * wy;
            if (dot >= lenSq)
            {
                long dx = px - bx;
                long dy = py - by;
                return dx * dx + dy * dy;
            }
            // |w x v|^2 / |v|^2，避免浮点溢出
            long cross = wx * vy - wy * vx;
            return (cross * cross) / lenSq;
        }

        /// <summary>确定性整角近似三角函数（deg 0..359），返回 Q16 [-65536, 65536]。</summary>
        public static void SinCosDegQ16(int deg, out int sinQ16, out int cosQ16)
        {
            int d = ((deg % 360) + 360) % 360;
            sinQ16 = SinDegPositiveQ16(d);
            cosQ16 = SinDegPositiveQ16((d + 90) % 360);
        }

        private static int SinDegPositiveQ16(int deg)
        {
            // Bhaskara I 整数有理近似，最大误差 < 0.0016，纯整数跨平台逐字节一致
            if (deg == 0 || deg == 180) return 0;
            if (deg == 90) return OneQ16;
            if (deg == 270) return -OneQ16;
            bool neg = deg > 180;
            int x = neg ? deg - 180 : deg;
            long p = (long)x * (180 - x);
            long num = 4L * p * OneQ16;
            long den = 40500L - p;
            int val = (int)(num / den);
            return neg ? -val : val;
        }

        /// <summary>极简确定性整型开方（向上取整边界安全）。</summary>
        public static int IntSqrt(long x)
        {
            if (x <= 0) return 0;
            long r = (long)math.sqrt((double)x);
            while ((r + 1) * (r + 1) <= x) r++;
            while (r * r > x) r--;
            return (int)r;
        }

        public static int AbsAngleDiffDeg(int a, int b)
        {
            int d = math.abs((a - b) % 360);
            return d > 180 ? 360 - d : d;
        }

        /// <summary>
        /// 16.16 定点对比度拉伸：将集中在中区 [lowQ16, highQ16] 的 FBM/Ridged 噪声线性映射到完整 [0, 65536]，
        /// 确保生态百分比阈值能稳定产出连绵高山与自然湖泊。
        /// </summary>
        public static int ContrastStretchQ16(int valQ16, int lowQ16 = 17500, int highQ16 = 48000)
        {
            if (valQ16 <= lowQ16) return 0;
            if (valQ16 >= highQ16) return OneQ16;
            long span = highQ16 - lowQ16;
            if (span <= 0) return HalfQ16;
            return (int)(((long)(valQ16 - lowQ16) * OneQ16) / span);
        }

        private static int SmoothQ16(int t)
        {
            long t2 = ((long)t * t) >> 16;
            long t3 = (t2 * t) >> 16;
            return (int)(3L * t2 - 2L * t3);
        }

        private static int LatticeQ16(int ix, int iy, uint seed)
        {
            uint h = Hash(unchecked((uint)ix), unchecked((uint)iy), 0u, seed);
            return (int)(h & 0xFFFFu);
        }
    }
}
