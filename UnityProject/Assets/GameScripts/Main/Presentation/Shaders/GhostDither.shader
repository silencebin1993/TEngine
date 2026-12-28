// PL-MAT-03 建造幽灵网点镂空着色器（不透明队列 screen-space dither clip，零排序错误、零 GrabPass）
Shader "BinGames/PL_GhostDither"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.2, 0.9, 0.4, 1.0)
        _Illegal ("Illegal Stripe", Float) = 0.0
        _Density ("Dither Density", Range(0.2, 0.8)) = 0.5
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Cull Back
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _Illegal;
                float _Density;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float3 positionWS_dummy : TEXCOORD0; };
            struct Varyings { float4 positionCS : SV_POSITION; float4 screenPos : TEXCOORD0; float3 worldPos : TEXCOORD1; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                float3 ws = TransformObjectToWorld(IN.positionOS.xyz);
                OUT.positionCS = TransformWorldToHClip(ws);
                OUT.screenPos = ComputeScreenPos(OUT.positionCS);
                OUT.worldPos = ws;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float2 px = floor(IN.positionCS.xy);
                float checker = fmod(px.x + px.y, 2.0);
                float threshold = lerp(0.1, 0.9, _Density);
                if (checker > threshold) discard;

                float3 col = _BaseColor.rgb;
                if (_Illegal > 0.5)
                {
                    float stripe = step(0.5, frac((IN.worldPos.x + IN.worldPos.z) * 2.5));
                    col = lerp(col * 0.65, float3(1.0, 0.25, 0.2), stripe);
                }
                return half4(col, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
