// PL-LOG-01c 信号网络数据流贴地连线着色器（URP 兼容，零 GrabPass）
Shader "BinGames/PL_SignalLink"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.2, 0.85, 0.95, 0.85)
        _Disconnected ("Disconnected", Float) = 0.0
        _PacketPhase ("Packet Phase", Float) = 0.0
        _StaticStripe ("Static Stripe", Float) = 0.0
    }
    SubShader
    {
        Tags { "Queue"="Transparent+10" "RenderType"="Transparent" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _Disconnected;
                float _PacketPhase;
                float _StaticStripe;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.uv = IN.uv;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float3 col = _Disconnected > 0.5 ? float3(1.0, 0.25, 0.25) : _BaseColor.rgb;
                float packet = _Disconnected > 0.5 ? 0.0 : smoothstep(0.85, 1.0, frac(IN.uv.x * 3.0 - _PacketPhase));
                float stripe = _StaticStripe > 0.5 ? step(0.5, frac(IN.uv.x * 8.0)) : 1.0;
                col = lerp(col, float3(1.0, 1.0, 1.0), packet * 0.7);
                return half4(col, _BaseColor.a * stripe);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
