// PL-TER-02 微地形纯表现缓起伏 HLSL（CPU MicroRelief.cs 与 GPU 同源整数哈希，只往下凹 h ∈ [-0.12, 0]）
#ifndef PL_MICRO_RELIEF_INCLUDED
#define PL_MICRO_RELIEF_INCLUDED

float PL_MR_Hash2(int2 p, int seed)
{
    uint h = (uint)(p.x * 374761393 + p.y * 668265263 + seed * 1442695041);
    h = (h ^ (h >> 13)) * 1274126177u;
    h = h ^ (h >> 16);
    return (float)(h & 0xFFFFu) / 65535.0;
}

float PL_MR_ValueNoise(float2 xz, float wavelength, int seed)
{
    float2 g = xz / max(wavelength, 0.001);
    int2 i = (int2)floor(g);
    float2 f = frac(g);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = PL_MR_Hash2(i, seed);
    float b = PL_MR_Hash2(i + int2(1, 0), seed);
    float c = PL_MR_Hash2(i + int2(0, 1), seed);
    float d = PL_MR_Hash2(i + int2(1, 1), seed);
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float PL_SampleMicroRelief(float2 xz, int seed, float amplitude, float walkableWeight, float structureMask)
{
    float n1 = PL_MR_ValueNoise(xz, 12.0, seed);
    float n2 = PL_MR_ValueNoise(xz, 6.0, seed + 17) * 0.35;
    float h01 = saturate((n1 + n2) / 1.35);
    float amp = min(max(amplitude, 0.0), 0.12);
    return -amp * h01 * saturate(walkableWeight) * saturate(1.0 - structureMask);
}

#endif
