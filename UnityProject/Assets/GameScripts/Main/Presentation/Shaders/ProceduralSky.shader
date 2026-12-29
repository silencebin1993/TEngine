// PL-ATM-01 + GenV6 商业级三段大气程序天空着色器（天顶/中空/地平线严格联动雾色 + 太阳 Mie 散射 + 极淡高空卷云 + 夜间星空，URP 17 兼容、零 GrabPass）
Shader "BinGames/PL_ProceduralSky"
{
    Properties
    {
        _ZenithColor ("Zenith Color", Color) = (0.28, 0.46, 0.68, 1)
        _MidSkyColor ("Mid Sky Color", Color) = (0.58, 0.68, 0.78, 1)
        _HorizonColor ("Horizon Color", Color) = (0.85, 0.77, 0.65, 1)
        _GroundColor ("Ground Horizon Color", Color) = (0.76, 0.69, 0.58, 1)
        _SunDir ("Sun Dir", Vector) = (-0.58, 0.52, 0.62, 0)
        _SunColor ("Sun Glow Color", Color) = (1.0, 0.88, 0.68, 1)
        _MieStrength ("Mie Scatter Strength", Range(0.0, 1.5)) = 0.55
        _CloudColor ("Cloud Color", Color) = (0.96, 0.91, 0.84, 1)
        _CloudCoverage ("Cloud Coverage", Range(0.0, 1.0)) = 0.36
        _CloudSpeed ("Cloud Drift Speed", Range(0.0, 0.2)) = 0.012
        _StarFade ("Star Fade", Range(0, 1)) = 0.0
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            ZWrite Off
            Cull Off
            HLSLPROGRAM
            #pragma target 3.5
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _ZenithColor;
                float4 _MidSkyColor;
                float4 _HorizonColor;
                float4 _GroundColor;
                float4 _SunDir;
                float4 _SunColor;
                float _MieStrength;
                float4 _CloudColor;
                float _CloudCoverage;
                float _CloudSpeed;
                float _StarFade;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 dir : TEXCOORD0; };

            float SkyHash21(float2 p)
            {
                p = frac(p * float2(127.1, 311.7));
                p += dot(p, p + 34.23);
                return frac(p.x * p.y);
            }

            float SkyNoise(float2 p)
            {
                float2 i = floor(p);
                float2 f = frac(p);
                float2 u = f * f * (3.0 - 2.0 * f);
                return lerp(
                    lerp(SkyHash21(i), SkyHash21(i + float2(1.0, 0.0)), u.x),
                    lerp(SkyHash21(i + float2(0.0, 1.0)), SkyHash21(i + float2(1.0, 1.0)), u.x),
                    u.y);
            }

            float SkyFbm(float2 p)
            {
                float v = SkyNoise(p) * 0.55;
                v += SkyNoise(p * 2.08 + float2(13.1, -7.4)) * 0.30;
                v += SkyNoise(p * 4.35 - float2(5.7, 19.2)) * 0.15;
                return v;
            }

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.dir = IN.positionOS.xyz;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float3 d = normalize(IN.dir);
                float3 sunDir = normalize(_SunDir.xyz);
                float y = d.y;

                // 1. 三段自然大气梯度：地平线雾带（无缝衔接 RenderSettings.fogColor）-> 中空大气层 -> 澄澈天顶
                float upperT = saturate(y);
                float lowBand = smoothstep(0.0, 0.24, upperT);
                float highBand = smoothstep(0.16, 0.85, upperT);
                float3 skyCol = lerp(_HorizonColor.rgb, _MidSkyColor.rgb, lowBand);
                skyCol = lerp(skyCol, _ZenithColor.rgb, highBand);

                // 地平线下半球平滑融入远地雾色，绝无黑缝
                if (y < 0.0)
                {
                    float gT = smoothstep(0.0, -0.25, y);
                    skyCol = lerp(_HorizonColor.rgb, _GroundColor.rgb, gT);
                }

                // 2. 暖金太阳 Mie 大气前向散射晕与柔和日盘（低角度朝霞/夕阳氛围）
                float sunDot = saturate(dot(d, sunDir));
                float mieWide = pow(sunDot, 6.0) * (1.0 - smoothstep(0.05, 0.65, abs(y))) * 0.42;
                float mieCore = pow(sunDot, 36.0) * 0.38;
                float sunDisc = smoothstep(0.9985, 0.9996, sunDot) * 0.95;
                float dayVis = 1.0 - saturate(_StarFade * 1.15);
                skyCol += _SunColor.rgb * ((mieWide + mieCore) * _MieStrength + sunDisc) * dayVis;

                // 3. 轻量高空卷云层（投影至假想高空穹顶平面，近地平线平滑融入大气雾防闪烁）
                if (y > 0.035 && _CloudCoverage > 0.01)
                {
                    float2 cloudUV = d.xz / (y + 0.22) * 1.35 + float2(_Time.y * _CloudSpeed, _Time.y * _CloudSpeed * 0.35);
                    float c1 = SkyFbm(cloudUV);
                    float c2 = SkyFbm(cloudUV * 2.15 + float2(4.2, -9.1) + c1 * 0.65);
                    float cloudRaw = c1 * 0.62 + c2 * 0.38;
                    float thresh = lerp(0.76, 0.42, saturate(_CloudCoverage));
                    float cloudMask = smoothstep(thresh, thresh + 0.24, cloudRaw);
                    float horizonFade = smoothstep(0.035, 0.24, y);
                    float sunRim = pow(sunDot, 4.0) * 0.35 * dayVis;
                    float3 cLit = lerp(_CloudColor.rgb, _SunColor.rgb * 1.08, sunRim);
                    skyCol = lerp(skyCol, cLit, cloudMask * horizonFade * 0.52);
                }

                // 4. 夜间柔和星空
                if (_StarFade > 0.01 && y > 0.06)
                {
                    float2 starGrid = floor(d.xz / (y + 0.35) * 180.0);
                    float starVal = SkyHash21(starGrid);
                    float star = smoothstep(0.994, 0.9995, starVal);
                    skyCol += float3(0.84, 0.90, 1.0) * star * _StarFade * smoothstep(0.06, 0.35, y) * 0.85;
                }

                return half4(skyCol, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
