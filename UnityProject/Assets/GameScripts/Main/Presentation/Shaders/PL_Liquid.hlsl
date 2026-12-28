// PL-LIQ-01 液体家族共用 HLSL（合规版天空渐变假高光默认，零法线贴图、零 GrabPass）
#ifndef PL_LIQUID_INCLUDED
#define PL_LIQUID_INCLUDED

float3 PL_LiquidSkySpecular(float3 viewDir, float3 baseCol, float gloss)
{
    float fresnel = pow(1.0 - saturate(viewDir.y), 3.0);
    float3 sky = float3(0.72, 0.80, 0.88);
    return lerp(baseCol, sky, fresnel * gloss);
}

#endif
