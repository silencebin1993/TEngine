// PL-LOG-01b 管线流体叠加着色器（URP 兼容，Queue Geometry+21，零 GrabPass）
Shader "BinGames/PL_PipeFlowOverlay"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.2, 0.7, 0.9, 0.85)
        _PulseSpeed ("Pulse Speed", Float) = 1.0
        _Phase ("Phase", Float) = 0.0
        _Dim ("Dim Factor", Float) = 1.0
        _Bottleneck ("Bottleneck", Float) = 0.0
    }
    SubShader
    {
        Tags { "Queue"="Geometry+21" "RenderType"="Transparent" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _PulseSpeed;
                float _Phase;
                float _Dim;
                float _Bottleneck;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.uv = IN.uv;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                UNITY_SETUP_INSTANCE_ID(IN);
                float flow = sin((IN.uv.y - _Phase) * 12.56637) * 0.5 + 0.5;
                float stripe = step(0.5, frac((IN.uv.x + IN.uv.y) * 4.0 + _Phase * 0.5));
                float3 col = _BaseColor.rgb * _Dim * lerp(0.75, 1.35, flow);
                if (_Bottleneck > 0.5)
                {
                    col = lerp(col, float3(1.0, 0.72, 0.15), stripe * 0.75);
                }
                return half4(col, _BaseColor.a * lerp(0.45, 0.95, flow));
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
