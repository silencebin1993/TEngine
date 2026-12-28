// PL-MAT-03 地面选中圈/命令涟漪贴花着色器（线型区分阵营，色盲友好，零 GrabPass）
Shader "BinGames/PL_GroundRing"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.2, 0.85, 0.95, 0.9)
        _LineStyle ("0=Solid 1=Dashed 2=Dotted", Float) = 0.0
        _Thickness ("Thickness", Float) = 0.08
    }
    SubShader
    {
        Tags { "Queue"="Transparent+5" "RenderType"="Transparent" "RenderPipeline"="UniversalPipeline" }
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
                float _LineStyle;
                float _Thickness;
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
                float2 p = IN.uv * 2.0 - 1.0;
                float r = length(p);
                float ring = smoothstep(1.0, 0.96, r) * smoothstep(1.0 - _Thickness - 0.04, 1.0 - _Thickness, r);
                float ang = atan2(p.y, p.x);
                float pattern = 1.0;
                if (_LineStyle > 1.5) pattern = step(0.55, frac(ang * 3.8197));
                else if (_LineStyle > 0.5) pattern = step(0.4, frac(ang * 1.9098));
                float alpha = ring * pattern * _BaseColor.a;
                if (alpha < 0.01) discard;
                return half4(_BaseColor.rgb, alpha);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
