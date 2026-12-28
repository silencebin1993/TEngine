// PL-LIQ-01 液体表面着色器（URP 兼容、零 GrabPass、零法线贴图）
Shader "BinGames/PL_LiquidSurface"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.18, 0.42, 0.56, 0.86)
        _Gloss ("Sky Specular", Range(0, 1)) = 0.45
    }
    SubShader
    {
        Tags { "Queue"="Transparent-5" "RenderType"="Transparent" "RenderPipeline"="UniversalPipeline" }
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "PL_Liquid.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _BaseColor;
                float _Gloss;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 worldPos : TEXCOORD0; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                float3 ws = TransformObjectToWorld(IN.positionOS.xyz);
                OUT.positionCS = TransformWorldToHClip(ws);
                OUT.worldPos = ws;
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                float3 vd = normalize(GetCameraPositionWS() - IN.worldPos);
                float3 col = PL_LiquidSkySpecular(vd, _BaseColor.rgb, _Gloss);
                return half4(col, _BaseColor.a);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
