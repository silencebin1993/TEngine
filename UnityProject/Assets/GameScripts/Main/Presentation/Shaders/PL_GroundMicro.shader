// PL-TER-02 地形微起伏变体着色器（URP 兼容，零 GrabPass，只往下凹 <= 0.12m）
Shader "BinGames/PL_GroundMicro"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.42, 0.41, 0.39, 1.0)
        _ReliefAmp ("Relief Amplitude", Range(0.0, 0.12)) = 0.10
        _ReliefSeed ("Relief Seed", Float) = 9201
    }
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "PL_MicroRelief.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _ReliefAmp;
                float _ReliefSeed;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float reliefH : TEXCOORD0; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                float3 ws = TransformObjectToWorld(IN.positionOS.xyz);
                float h = PL_SampleMicroRelief(ws.xz, (int)_ReliefSeed, _ReliefAmp, 1.0, 0.0);
                ws.y += h;
                OUT.positionCS = TransformWorldToHClip(ws);
                OUT.reliefH = h;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float shade = lerp(0.85, 1.05, 1.0 + IN.reliefH * 1.2);
                return half4(_BaseColor.rgb * shade, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
