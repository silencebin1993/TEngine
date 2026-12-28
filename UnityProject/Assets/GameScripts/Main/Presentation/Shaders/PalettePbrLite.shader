// PL-MAT-01 写实 PBR-lite 色板着色器（URP 兼容、SRP Batcher、Texture2DArray、_VAT_ON、零法线贴图、零 GrabPass）
Shader "BinGames/PL_PalettePbrLite"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (1, 1, 1, 1)
        _PaletteLayer ("Palette Layer", Float) = 0
        _Phase ("VAT Phase", Float) = 0
        _Speed ("VAT Speed", Float) = 1
        _EmissionTint ("Emission Tint", Color) = (0, 0, 0, 1)
        _DustStrength ("Lower Dust Strength", Range(0, 1)) = 0.25
        _GlossStrength ("GGX Gloss", Range(0, 1)) = 0.22
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #pragma shader_feature_local _VAT_ON
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _PaletteLayer;
                float _Phase;
                float _Speed;
                float4 _EmissionTint;
                float _DustStrength;
                float _GlossStrength;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float4 color : COLOR;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 normalWS : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
                float ao : TEXCOORD2;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);
                float3 pos = IN.positionOS.xyz;
                #if defined(_VAT_ON)
                    pos.y += sin((_Time.y * _Speed + _Phase) * 6.28318) * 0.015;
                #endif
                float3 ws = TransformObjectToWorld(pos);
                OUT.positionCS = TransformWorldToHClip(ws);
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                OUT.worldPos = ws;
                OUT.ao = IN.color.a > 0.001 ? IN.color.a : 1.0;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(IN);
                float3 n = normalize(IN.normalWS);
                float3 l = normalize(float3(0.4, 0.85, 0.25));
                float halfLambert = dot(n, l) * 0.5 + 0.5;
                float dust = (1.0 - saturate(IN.worldPos.y * 0.8)) * _DustStrength;
                float3 albedo = lerp(_BaseColor.rgb, float3(0.36, 0.33, 0.29), dust);
                float spec = pow(saturate(dot(n, normalize(l + float3(0, 1, 0)))), 16.0) * _GlossStrength;
                float3 col = albedo * lerp(0.55, 1.15, halfLambert) * IN.ao + spec + _EmissionTint.rgb;
                return half4(col, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
