// PL-TER-02 → production/design/presentation-track/handoff/PL-TER-02.md
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-TER-02 纯表现微地形（与 PL_MicroRelief.hlsl 同源整数哈希，h ∈ [-0.12, 0]，只往下凹）。
    /// </summary>
    public static class MicroRelief
    {
        public const float MaxAmplitudeMeters = 0.12f;

        private static float Hash2(int2 p, int seed)
        {
            unchecked
            {
                uint h = (uint)(p.x * 374761393 + p.y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h = h ^ (h >> 16);
                return (h & 0xFFFFu) / 65535f;
            }
        }

        private static float ValueNoise(float2 xz, float wavelength, int seed)
        {
            float2 g = xz / math.max(wavelength, 0.001f);
            int2 i = (int2)math.floor(g);
            float2 f = g - i;
            float2 u = f * f * (3f - 2f * f);
            float a = Hash2(i, seed);
            float b = Hash2(i + new int2(1, 0), seed);
            float c = Hash2(i + new int2(0, 1), seed);
            float d = Hash2(i + new int2(1, 1), seed);
            return math.lerp(math.lerp(a, b, u.x), math.lerp(c, d, u.x), u.y);
        }

        public static float Sample(float2 xz, int seed, float amplitude, float walkableWeight, float structureMask)
        {
            float n1 = ValueNoise(xz, 12f, seed);
            float n2 = ValueNoise(xz, 6f, seed + 17) * 0.35f;
            float h01 = math.clamp((n1 + n2) / 1.35f, 0f, 1f);
            float amp = math.clamp(amplitude, 0f, MaxAmplitudeMeters);
            return -amp * h01 * math.clamp(walkableWeight, 0f, 1f) * math.clamp(1f - structureMask, 0f, 1f);
        }
    }
}
