// PL-ATM-01 程序天空渐变着色器（天顶/地平线联动雾色 + 太阳盘 + 星空与轨道光点接口，URP 兼容、零 GrabPass）
Shader "BinGames/PL_ProceduralSky"
{
    Properties
    {
        _ZenithColor ("Zenith Color", Color) = (0.12, 0.19, 0.28, 1)
        _HorizonColor ("Horizon Color", Color) = (0.55, 0.52, 0.48, 1)
        _SunDir ("Sun Dir", Vector) = (0.4, 0.7, 0.3, 0)
        _StarFade ("Star Fade", Range(0, 1)) = 0.0
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            ZWrite Off
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _ZenithColor;
                float4 _HorizonColor;
                float4 _SunDir;
                float _StarFade;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 dir : TEXCOORD0; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.dir = normalize(IN.positionOS.xyz);
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float h = saturate(IN.dir.y * 1.4);
                float3 col = lerp(_HorizonColor.rgb, _ZenithColor.rgb, h);
                float sun = pow(saturate(dot(normalize(IN.dir), normalize(_SunDir.xyz))), 128.0);
                col += float3(1.0, 0.92, 0.78) * sun * 0.85;
                if (_StarFade > 0.01)
                {
                    float star = step(0.996, frac(sin(dot(floor(IN.dir.xz * 220.0), float2(12.9898, 78.233))) * 43758.5453));
                    col += star * _StarFade * saturate(IN.dir.y * 2.0);
                }
                return half4(col, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
