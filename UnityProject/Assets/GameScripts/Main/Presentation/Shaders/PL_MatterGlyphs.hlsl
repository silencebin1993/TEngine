// PL-LIQ-03b 17 种物质程序纹样 HLSL v2（保持 v1 拓扑语义，色盲安全，零 GrabPass）
#ifndef PL_MATTER_GLYPHS_INCLUDED
#define PL_MATTER_GLYPHS_INCLUDED

float PL_EvaluateMatterGlyph(float2 uv, int patternCode, float colorblindBoost)
{
    float2 p = uv * 2.0 - 1.0;
    float r = length(p);
    float g = 0.0;
    // 17 纹样各有唯一方向/密度/拓扑骨架
    if (patternCode == 0) g = sin(r * 18.0);
    else if (patternCode == 1) g = sin(r * 10.0) * cos(atan2(p.y, p.x) * 2.0);
    else if (patternCode == 2) g = abs(frac(p.x * 3.0) - 0.5) + abs(frac(p.y * 3.0) - 0.5);
    else if (patternCode == 3) g = step(0.65, frac((p.x + p.y) * 4.0));
    else if (patternCode == 4) g = step(0.5, sin(length(frac(p * 3.0) - 0.5) * 14.0));
    else if (patternCode == 5) g = sin(p.x * 16.0 + sin(p.y * 6.0));
    else if (patternCode == 6) g = step(0.4, max(abs(p.x), abs(p.y)));
    else if (patternCode == 7) g = step(0.7, frac(p.x * 5.0 - p.y * 2.0));
    else if (patternCode == 8) g = step(0.3, abs(p.x * p.y) * 4.0);
    else if (patternCode == 9) g = step(0.5, frac(atan2(p.y, p.x) * 3.0 + r * 2.0));
    else if (patternCode == 10) g = sin(p.y * 12.0 + p.x * 4.0);
    else if (patternCode == 11) g = cos(r * 12.0);
    else if (patternCode == 12) g = step(0.6, frac(p.x * 6.0));
    else if (patternCode == 13) g = step(0.6, frac(p.y * 6.0));
    else if (patternCode == 14) g = step(0.75, abs(sin((p.x + p.y) * 8.0) * sin((p.x - p.y) * 8.0)));
    else if (patternCode == 15) g = step(0.5, frac((p.x - p.y) * 5.0));
    else g = step(0.55, length(frac(p * 2.5) - 0.5) * 2.0);
    return saturate(g * (1.0 + colorblindBoost * 0.45));
}

#endif
