// FastNoiseLite — Standalone Burst-compatible, zero-GC C# port for TerrainEcologyKit
// Portions derived from FastNoiseLite v1.1.1 (https://github.com/Auburn/FastNoiseLite)
// MIT License
// Copyright (c) 2023 Jordan Peck (jordan.me2@gmail.com)
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// Zero game-logic dependencies: safe to drop TerrainEcologyKit/ into any Unity Burst project.

using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainEcologyKit
{
    /// <summary>
    /// 独立零依赖 Burst 噪声引擎（FastNoiseLite MIT 移植）：
    /// 提供 OpenSimplex2 / OpenSimplex2S（含解析梯度）、旋转 FBM、平滑 Ridged、
    /// Cellular/Voronoi (F1 / F2 / F2-F1 / CellHash)、渐进 DomainWarp2D 与流向各向异性尖角场。
    /// 全部函数严格无状态、零托管分配、跨 Chunk 100% 确定性。
    /// </summary>
    public static class FastNoiseLite
    {
        private const int PrimeX = 501125321;
        private const int PrimeY = 1136930381;
        private const float Sqrt3 = 1.7320508075688773f;
        private const float F2 = 0.5f * (Sqrt3 - 1.0f);       // 0.3660254037844386
        private const float G2 = (3.0f - Sqrt3) / 6.0f;       // 0.2113248654051871
        private const float InvNorm2S = 18.24196194486065f;
        private const float Tau = 6.2831853071795865f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastFloor(float f) => f >= 0f ? (int)f : (int)f - 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int FastRound(float f) => f >= 0f ? (int)(f + 0.5f) : (int)(f - 0.5f);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint HashUint(uint x, uint y, uint salt, uint seed)
        {
            unchecked
            {
                uint h = seed ^ (x * 0x9E3779B1u) ^ (y * 0x85EBCA77u) ^ (salt * 0xC2B2AE3Du);
                h ^= h >> 16;
                h *= 0x7FEB352Du;
                h ^= h >> 15;
                h *= 0x846CA68Bu;
                h ^= h >> 16;
                return h;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Hash01(uint seed, int x, int y, uint salt = 0u)
        {
            uint h = HashUint(unchecked((uint)x), unchecked((uint)y), salt, seed);
            return (h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float2 Hash2D01(uint seed, int x, int y, uint salt = 0u)
        {
            uint h0 = HashUint(unchecked((uint)x), unchecked((uint)y), salt, seed);
            uint h1 = HashUint(unchecked((uint)x), unchecked((uint)y), salt + 17u, seed ^ 0x517CC1B7u);
            return new float2(
                (h0 & 0x00FFFFFFu) * (1.0f / 16777216.0f),
                (h1 & 0x00FFFFFFu) * (1.0f / 16777216.0f));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Hash2(int seed, int xPrimed, int yPrimed)
        {
            unchecked
            {
                int hash = seed ^ xPrimed ^ yPrimed;
                hash *= 0x27d4eb2d;
                return hash;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Grad2D(int seed, int xPrimed, int yPrimed, out float gx, out float gy)
        {
            int hash = Hash2(seed, xPrimed, yPrimed);
            hash ^= hash >> 15;
            int idx = hash & 127;
            float angle = (idx + 0.5f) * (Tau / 128.0f);
            math.sincos(angle, out gy, out gx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void RandVec2D(int seed, int xPrimed, int yPrimed, out float rx, out float ry)
        {
            int hash = Hash2(seed, xPrimed, yPrimed);
            hash ^= hash >> 13;
            int idx = hash & 255;
            float angle = (idx + 0.5f) * (Tau / 256.0f);
            math.sincos(angle, out ry, out rx);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AccumSimplex2SVertex(
            int seed,
            int xPrimed,
            int yPrimed,
            float dx,
            float dy,
            ref float val,
            ref float ddx,
            ref float ddy)
        {
            float a = (2.0f / 3.0f) - dx * dx - dy * dy;
            if (a > 0f)
            {
                Grad2D(seed, xPrimed, yPrimed, out float gx, out float gy);
                float dot = dx * gx + dy * gy;
                float a2 = a * a;
                float a3 = a2 * a;
                float a4 = a2 * a2;
                val += a4 * dot;
                float m = -8.0f * a3 * dot;
                ddx += m * dx + a4 * gx;
                ddy += m * dy + a4 * gy;
            }
        }

        /// <summary>
        /// 2D OpenSimplex2S 单层噪声与解析梯度：返回 float3(val in [-1..1], dVal/dx, dVal/dy)。
        /// </summary>
        public static float3 OpenSimplex2SWithDeriv(int seed, float x, float y)
        {
            float s = (x + y) * F2;
            float sx = x + s;
            float sy = y + s;
            int i = FastFloor(sx);
            int j = FastFloor(sy);
            float xi = sx - i;
            float yi = sy - j;

            unchecked
            {
                i *= PrimeX;
                j *= PrimeY;
            }
            int i1 = unchecked(i + PrimeX);
            int j1 = unchecked(j + PrimeY);

            float t = (xi + yi) * G2;
            float x0 = xi - t;
            float y0 = yi - t;

            float val = 0f;
            float ddx = 0f;
            float ddy = 0f;

            AccumSimplex2SVertex(seed, i, j, x0, y0, ref val, ref ddx, ref ddy);

            float x1 = x0 - (1.0f - 2.0f * G2);
            float y1 = y0 - (1.0f - 2.0f * G2);
            AccumSimplex2SVertex(seed, i1, j1, x1, y1, ref val, ref ddx, ref ddy);

            float xmyi = xi - yi;
            if (t > G2)
            {
                if (xi + xmyi > 1.0f)
                {
                    AccumSimplex2SVertex(seed, unchecked(i + (PrimeX << 1)), j1, x0 + (3.0f * G2 - 2.0f), y0 + (3.0f * G2 - 1.0f), ref val, ref ddx, ref ddy);
                }
                else
                {
                    AccumSimplex2SVertex(seed, i, j1, x0 + G2, y0 + (G2 - 1.0f), ref val, ref ddx, ref ddy);
                }

                if (yi - xmyi > 1.0f)
                {
                    AccumSimplex2SVertex(seed, i1, unchecked(j + (PrimeY << 1)), x0 + (3.0f * G2 - 1.0f), y0 + (3.0f * G2 - 2.0f), ref val, ref ddx, ref ddy);
                }
                else
                {
                    AccumSimplex2SVertex(seed, i1, j, x0 + (G2 - 1.0f), y0 + G2, ref val, ref ddx, ref ddy);
                }
            }
            else
            {
                if (xi + xmyi < 0.0f)
                {
                    AccumSimplex2SVertex(seed, unchecked(i - PrimeX), j, x0 + (1.0f - G2), y0 - G2, ref val, ref ddx, ref ddy);
                }
                else
                {
                    AccumSimplex2SVertex(seed, i1, j, x0 + (G2 - 1.0f), y0 + G2, ref val, ref ddx, ref ddy);
                }

                if (yi < xmyi)
                {
                    AccumSimplex2SVertex(seed, i, unchecked(j - PrimeY), x0 - G2, y0 - (G2 - 1.0f), ref val, ref ddx, ref ddy);
                }
                else
                {
                    AccumSimplex2SVertex(seed, i, j1, x0 + G2, y0 + (G2 - 1.0f), ref val, ref ddx, ref ddy);
                }
            }

            return new float3(val * InvNorm2S, ddx * InvNorm2S, ddy * InvNorm2S);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float OpenSimplex2(int seed, float x, float y) => OpenSimplex2SWithDeriv(seed, x, y).x;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float OpenSimplex201(int seed, float x, float y) => math.saturate(OpenSimplex2(seed, x, y) * 0.5f + 0.5f);

        /// <summary>旋转八度 OpenSimplex2S FBM（含解析梯度），返回 float3(val in [-1..1], dVal/dx, dVal/dy)。</summary>
        public static float3 FbmWithDeriv(
            int seed,
            float x,
            float y,
            float frequency,
            int octaves = 4,
            float lacunarity = 2.02f,
            float gain = 0.5f)
        {
            float sum = 0f;
            float gx = 0f;
            float gy = 0f;
            float amp = 1.0f;
            float ampSum = 0f;

            float j00 = frequency, j01 = 0f, j10 = 0f, j11 = frequency;
            const float rotC = 0.8f;
            const float rotS = 0.6f;

            for (int o = 0; o < octaves; o++)
            {
                float px = j00 * x + j01 * y;
                float py = j10 * x + j11 * y;
                float3 n = OpenSimplex2SWithDeriv(seed + o * 1013, px, py);

                sum += n.x * amp;
                gx += amp * (n.y * j00 + n.z * j10);
                gy += amp * (n.y * j01 + n.z * j11);
                ampSum += amp;

                amp *= gain;
                float n00 = (rotC * j00 - rotS * j10) * lacunarity;
                float n01 = (rotC * j01 - rotS * j11) * lacunarity;
                float n10 = (rotS * j00 + rotC * j10) * lacunarity;
                float n11 = (rotS * j01 + rotC * j11) * lacunarity;
                j00 = n00; j01 = n01; j10 = n10; j11 = n11;
            }

            float inv = ampSum > 1e-6f ? (1.0f / ampSum) : 1.0f;
            return new float3(sum * inv, gx * inv, gy * inv);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Fbm(int seed, float x, float y, float frequency, int octaves = 4, float lacunarity = 2.02f, float gain = 0.5f) =>
            FbmWithDeriv(seed, x, y, frequency, octaves, lacunarity, gain).x;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Fbm01(int seed, float x, float y, float frequency, int octaves = 4, float lacunarity = 2.02f, float gain = 0.5f) =>
            math.saturate(Fbm(seed, x, y, frequency, octaves, lacunarity, gain) * 0.5f + 0.5f);

        /// <summary>平滑 Ridged 山脊/裂隙分形（0..1，含解析梯度）。</summary>
        public static float3 RidgedWithDeriv(
            int seed,
            float x,
            float y,
            float frequency,
            int octaves = 3,
            float lacunarity = 2.05f,
            float gain = 0.5f)
        {
            float sum = 0f;
            float gx = 0f;
            float gy = 0f;
            float amp = 1.0f;
            float ampSum = 0f;
            float weight = 1.0f;

            float j00 = frequency, j01 = 0f, j10 = 0f, j11 = frequency;
            const float rotC = 0.8f;
            const float rotS = 0.6f;
            const float ridgeEps = 0.012f;

            for (int o = 0; o < octaves; o++)
            {
                float px = j00 * x + j01 * y;
                float py = j10 * x + j11 * y;
                float3 n = OpenSimplex2SWithDeriv(seed + o * 1619, px, py);

                float s = math.sqrt(n.x * n.x + ridgeEps);
                float r = math.saturate(1.0f - s);
                float drdn = -n.x / s;

                float scaleW = amp * weight;
                sum += r * scaleW;
                gx += scaleW * drdn * (n.y * j00 + n.z * j10);
                gy += scaleW * drdn * (n.y * j01 + n.z * j11);
                ampSum += amp;

                weight = math.clamp(0.35f + 0.65f * r, 0.25f, 1.0f);
                amp *= gain;

                float n00 = (rotC * j00 - rotS * j10) * lacunarity;
                float n01 = (rotC * j01 - rotS * j11) * lacunarity;
                float n10 = (rotS * j00 + rotC * j10) * lacunarity;
                float n11 = (rotS * j01 + rotC * j11) * lacunarity;
                j00 = n00; j01 = n01; j10 = n10; j11 = n11;
            }

            float inv = ampSum > 1e-6f ? (1.0f / ampSum) : 1.0f;
            return new float3(math.saturate(sum * inv), gx * inv, gy * inv);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Ridged(int seed, float x, float y, float frequency, int octaves = 3, float lacunarity = 2.05f, float gain = 0.5f) =>
            RidgedWithDeriv(seed, x, y, frequency, octaves, lacunarity, gain).x;

        /// <summary>Euclidean Cellular/Voronoi：返回 float4(F1, F2, F2-F1, CellHash01)。</summary>
        public static float4 CellularVoronoi(int seed, float x, float y, float frequency, float jitter = 0.90f)
        {
            float sx = x * frequency;
            float sy = y * frequency;
            int xr = FastRound(sx);
            int yr = FastRound(sy);

            float d0 = 1e9f;
            float d1 = 1e9f;
            int bestHash = 0;
            float cellJitter = 0.43701595f * jitter;

            int xPrimed = unchecked((xr - 1) * PrimeX);
            int yPrimedBase = unchecked((yr - 1) * PrimeY);

            for (int xi = xr - 1; xi <= xr + 1; xi++)
            {
                int yPrimed = yPrimedBase;
                for (int yi = yr - 1; yi <= yr + 1; yi++)
                {
                    RandVec2D(seed, xPrimed, yPrimed, out float rx, out float ry);
                    float vx = (xi - sx) + rx * cellJitter;
                    float vy = (yi - sy) + ry * cellJitter;
                    float distSq = vx * vx + vy * vy;

                    if (distSq < d0)
                    {
                        d1 = d0;
                        d0 = distSq;
                        bestHash = Hash2(seed, xPrimed, yPrimed);
                    }
                    else if (distSq < d1)
                    {
                        d1 = distSq;
                    }

                    yPrimed = unchecked(yPrimed + PrimeY);
                }
                xPrimed = unchecked(xPrimed + PrimeX);
            }

            float f1 = math.sqrt(d0);
            float f2 = math.sqrt(d1);
            float cellHash01 = (unchecked((uint)bestHash) & 0x00FFFFFFu) * (1.0f / 16777216.0f);
            return new float4(f1, f2, f2 - f1, cellHash01);
        }

        /// <summary>渐进 2D 域翘曲，彻底打破任何直线/正圆/轴向伪影。</summary>
        public static float2 DomainWarp2D(int seed, float x, float y, float frequency, float amplitude, int octaves = 2)
        {
            float wx = x;
            float wy = y;
            float freq = frequency;
            float amp = amplitude;
            for (int o = 0; o < octaves; o++)
            {
                float dx = OpenSimplex2(seed + o * 2027, wx * freq, wy * freq);
                float dy = OpenSimplex2(seed + o * 2027 + 7919, (wx + 31.7f) * freq, (wy - 47.3f) * freq);
                wx += dx * amp;
                wy += dy * amp;
                freq *= 2.05f;
                amp *= 0.48f;
            }
            return new float2(wx, wy);
        }

        /// <summary>
        /// 沿指定物理方向（水流方向/坡降方向）各向异性拉伸的 Ridged + Voronoi 尖角场（0..1）。
        /// 用于 3:1~5:1 尖头辫状沙洲与顺坡锯齿无草裸斑。
        /// </summary>
        public static float AnisotropicSharpField(
            int seed,
            float2 worldXZ,
            float2 alongDir,
            float freqAlong,
            float anisoRatio,
            float ridgeWeight = 0.62f)
        {
            float lenSq = math.lengthsq(alongDir);
            float2 dir = lenSq > 1e-6f ? alongDir * math.rsqrt(lenSq) : new float2(1f, 0f);
            float2 perp = new float2(-dir.y, dir.x);

            float u = math.dot(worldXZ, dir) * freqAlong;
            float v = math.dot(worldXZ, perp) * (freqAlong * math.max(1.0f, anisoRatio));

            // 沿流向轻度域扭曲避免僵直平行带
            float2 warped = DomainWarp2D(seed + 419, u, v, 0.55f, 0.32f, 1);
            float ridged = Ridged(seed, warped.x, warped.y, 1.0f, 2);
            float4 vor = CellularVoronoi(seed + 997, warped.x, warped.y, 1.30f, 0.88f);
            float vorSharp = math.saturate(1.0f - vor.x * 1.15f) * 0.55f + math.saturate(vor.z * 1.45f) * 0.45f;
            return math.saturate(math.lerp(vorSharp, ridged, math.saturate(ridgeWeight)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Smoothstep(float edge0, float edge1, float x)
        {
            float d = edge1 - edge0;
            if (math.abs(d) < 1e-5f) return x >= edge1 ? 1.0f : 0.0f;
            float t = math.saturate((x - edge0) / d);
            return t * t * (3.0f - 2.0f * t);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Gaussian(float x, float mean, float sigma)
        {
            float z = (x - mean) / math.max(1e-4f, sigma);
            return math.exp(-0.5f * z * z);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float Triangular(float x, float low, float peak, float high)
        {
            if (x <= low || x >= high) return 0f;
            if (x <= peak) return (x - low) / math.max(1e-5f, peak - low);
            return (high - x) / math.max(1e-5f, high - peak);
        }
    }
}
