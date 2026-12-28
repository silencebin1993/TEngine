// PL-LOG-01a 传送带近景弧形带面与伪 3D 货块着色器（URP 兼容，零 GrabPass）
Shader "BinGames/PL_BeltDetail"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.35, 0.37, 0.4, 1.0)
    }
    SubShader
    {
        Tags { "Queue"="Geometry+18" "RenderType"="Opaque" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Cull Back
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_instancing
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; UNITY_VERTEX_INPUT_INSTANCE_ID };
            struct Varyings { float4 positionCS : SV_POSITION; float3 normalWS : TEXCOORD0; UNITY_VERTEX_INPUT_INSTANCE_ID };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                UNITY_SETUP_INSTANCE_ID(IN);
                UNITY_TRANSFER_INSTANCE_ID(IN, OUT);
                OUT.positionCS = TransformObjectToHClip(IN.positionOS.xyz);
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float ndl = saturate(dot(normalize(IN.normalWS), normalize(float3(0.4, 0.9, 0.2))));
                float shade = lerp(0.52, 1.08, ndl);
                return half4(_BaseColor.rgb * shade, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
