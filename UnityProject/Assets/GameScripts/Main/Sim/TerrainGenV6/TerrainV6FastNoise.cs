// Portions derived from FastNoiseLite v1.1.1 (https://github.com/Auburn/FastNoiseLite)
// MIT License
// Copyright (c) 2023 Jordan Peck (jordan.me2@gmail.com)
// Copyright (c) 2023 Contributors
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
// Burst-compatible, zero-GC, stateless deterministic 2D OpenSimplex2S (with analytical derivatives),
// Ridged fractal, Cellular/Voronoi, and progressive Domain Warping for TerrainGenV6.

using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace BinGames.Sim.TerrainGenV6
{
    /// <summary>
    /// FastNoiseLite (MIT) 核心算法 Burst 无 GC 静态移植：
    /// - OpenSimplex2S（含精确解析一阶导数，直供水力侵蚀滤波器与平滑法线）；
    /// - 旋转八度 FBM 与平滑 Ridged 山脊（彻底消除网格轴向对齐）；
    /// - Cellular/Voronoi (F1, F2, F2-F1) 地质裂谷与自然湖盆；
    /// - 多级渐进域翘曲 DomainWarp2D。
    /// </summary>
    public static class TerrainV6FastNoise
    {
        private const int PrimeX = 501125321;
        private const int PrimeY = 1136930381;
        private const float Sqrt3 = 1.7320508075688773f;
        private const float F2 = 0.5f * (Sqrt3 - 1.0f);       // 0.3660254037844386
        private const float G2 = (3.0f - Sqrt3) / 6.0f;       // 0.2113248654051871
        private const float InvNorm2S = 18.24196194486065f;
        private const float Tau = 6.2831853071795865f;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FastFloor(float f) => f >= 0f ? (int)f : (int)f - 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FastRound(float f) => f >= 0f ? (int)(f + 0.5f) : (int)(f - 0.5f);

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
        public static float Hash2D01(uint seed, int x, int y)
        {
            uint h = TerrainV6Math.Hash(unchecked((uint)x), unchecked((uint)y), 0x9E3779B9u, seed);
            return (h & 0x00FFFFFFu) * (1.0f / 16777216.0f);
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
        /// 2D OpenSimplex2S 单层噪声与解析梯度：
        /// 返回 float3(value in [-1..1], dVal/dx, dVal/dy)。
        /// </summary>
        public static float3 OpenSimplex2SWithDeriv(int seed, float x, float y)
        {
            // Skew to simplex grid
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

            // Vertex 0: (i, j)
            AccumSimplex2SVertex(seed, i, j, x0, y0, ref val, ref ddx, ref ddy);

            // Vertex 1: (i+1, j+1)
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
        public static float OpenSimplex2S(int seed, float x, float y) => OpenSimplex2SWithDeriv(seed, x, y).x;

        /// <summary>
        /// 旋转八度 OpenSimplex2S FBM（含解析梯度），返回 float3(val in [-1..1], dVal/dx, dVal/dy)。
        /// 每八度施以正交旋转矩阵 [[0.8,-0.6],[0.6,0.8]] 消除任何方向偏好。
        /// </summary>
        public static float3 FbmOpenSimplex2SWithDeriv(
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

            // 跟踪累积线性变换矩阵 J: p = J * [x, y]^T
            float j00 = frequency;
            float j01 = 0f;
            float j10 = 0f;
            float j11 = frequency;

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
                // J_next = lacunarity * R * J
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
        public static float FbmOpenSimplex2S(int seed, float x, float y, float frequency, int octaves = 4, float lacunarity = 2.02f, float gain = 0.5f) =>
            FbmOpenSimplex2SWithDeriv(seed, x, y, frequency, octaves, lacunarity, gain).x;

        /// <summary>
        /// 平滑圆顶 Ridged 山脊分形（C1 连续导数，无硬尖棱伪影），返回 float3(val in [0..1], dVal/dx, dVal/dy)。
        /// </summary>
        public static float3 RidgedOpenSimplex2SWithDeriv(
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

            float j00 = frequency;
            float j01 = 0f;
            float j10 = 0f;
            float j11 = frequency;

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

                float rWeighted = r * weight;
                float scaleW = amp * weight;

                sum += rWeighted * amp;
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

        /// <summary>
        /// 锐利阿尔卑斯刃脊分形（极窄 ridgeEps + 幂次折棱 + 强级联权重），输出清晰刀锋山脊与折面陡壁。
        /// 返回 float3(val in [0..1], dVal/dx, dVal/dy)。
        /// </summary>
        public static float3 SharpRidgedOpenSimplex2SWithDeriv(
            int seed,
            float x,
            float y,
            float frequency,
            int octaves = 4,
            float lacunarity = 2.12f,
            float gain = 0.52f,
            float sharpness = 1.85f)
        {
            float sum = 0f;
            float gx = 0f;
            float gy = 0f;
            float amp = 1.0f;
            float ampSum = 0f;
            float weight = 1.0f;

            float j00 = frequency;
            float j01 = 0f;
            float j10 = 0f;
            float j11 = frequency;

            const float rotC = 0.8f;
            const float rotS = 0.6f;
            const float ridgeEps = 0.0015f;
            float sharpT = math.saturate(sharpness - 1.0f);

            for (int o = 0; o < octaves; o++)
            {
                float px = j00 * x + j01 * y;
                float py = j10 * x + j11 * y;
                float3 n = OpenSimplex2SWithDeriv(seed + o * 1847, px, py);

                float s = math.sqrt(n.x * n.x + ridgeEps);
                float u = math.saturate(1.0f - s);
                // 无超越函数快速折棱近似（在 sharpness=1 与 2 处精确相等，Burst 性能提升数倍）
                float r = math.lerp(u, u * u, sharpT);
                float drdu = math.lerp(1.0f, 2.0f * u, sharpT);
                float drdn = u > 1e-5f ? (drdu * (-n.x / s)) : 0f;

                float rWeighted = r * weight;
                float scaleW = amp * weight;

                sum += rWeighted * amp;
                gx += scaleW * drdn * (n.y * j00 + n.z * j10);
                gy += scaleW * drdn * (n.y * j01 + n.z * j11);
                ampSum += amp;

                // 强权重级联：让次级刃脊紧贴主山脊脊线刻出陡峻棱面
                weight = math.clamp(r * 1.35f, 0.08f, 1.0f);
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

        /// <summary>
        /// FastNoiseLite Euclidean Cellular/Voronoi，返回 float3(F1, F2, F2 - F1)。
        /// </summary>
        public static float3 CellularVoronoi(int seed, float x, float y, float frequency, float jitter = 0.90f)
        {
            float sx = x * frequency;
            float sy = y * frequency;
            int xr = FastRound(sx);
            int yr = FastRound(sy);

            float d0 = 1e9f;
            float d1 = 1e9f;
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

                    d1 = math.max(math.min(d1, distSq), d0);
                    if (distSq < d0) d0 = distSq;

                    yPrimed = unchecked(yPrimed + PrimeY);
                }
                xPrimed = unchecked(xPrimed + PrimeX);
            }

            float f1 = math.sqrt(d0);
            float f2 = math.sqrt(d1);
            return new float3(f1, f2, f2 - f1);
        }

        /// <summary>
        /// 渐进 OpenSimplex2S 二维域翘曲，彻底打破任何直线/正圆/轴向边界。
        /// </summary>
        public static float2 DomainWarp2D(int seed, float x, float y, float frequency, float amplitude, int octaves = 2)
        {
            float wx = x;
            float wy = y;
            float freq = frequency;
            float amp = amplitude;
            for (int o = 0; o < octaves; o++)
            {
                float dx = OpenSimplex2S(seed + o * 2027, wx * freq, wy * freq);
                float dy = OpenSimplex2S(seed + o * 2027 + 7919, (wx + 31.7f) * freq, (wy - 47.3f) * freq);
                wx += dx * amp;
                wy += dy * amp;
                freq *= 2.05f;
                amp *= 0.48f;
            }
            return new float2(wx, wy);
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
        public static float QuinticSmoothstep(float edge0, float edge1, float x)
        {
            float d = edge1 - edge0;
            if (math.abs(d) < 1e-5f) return x >= edge1 ? 1.0f : 0.0f;
            float t = math.saturate((x - edge0) / d);
            return t * t * t * (t * (t * 6.0f - 15.0f) + 10.0f);
        }
    }
}
