// PL-TER-04 地形 shader 家族（URP 兼容、<=16 变体、11 地形码槽 0..10、零法线贴图、零 GrabPass）
Shader "BinGames/PL_GroundFamily"
{
    Properties
    {
        _BaseColor ("Base Color", Color) = (0.40, 0.39, 0.36, 1.0)
        _PL_Wetness ("Wetness", Range(0, 1)) = 0.0
        _PL_Frost ("Frost", Range(0, 1)) = 0.0
        _ReliefAmp ("Relief Amp", Range(0, 0.12)) = 0.10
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
                float _PL_Wetness;
                float _PL_Frost;
                float _ReliefAmp;
                float _ReliefSeed;
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float3 normalOS : NORMAL; };
            struct Varyings { float4 positionCS : SV_POSITION; float3 worldPos : TEXCOORD0; float3 normalWS : TEXCOORD1; };

            Varyings vert(Attributes IN)
            {
                Varyings OUT;
                float3 ws = TransformObjectToWorld(IN.positionOS.xyz);
                ws.y += PL_SampleMicroRelief(ws.xz, (int)_ReliefSeed, _ReliefAmp, 1.0, 0.0);
                OUT.positionCS = TransformWorldToHClip(ws);
                OUT.worldPos = ws;
                OUT.normalWS = TransformObjectToWorldNormal(IN.normalOS);
                return OUT;
            }

            half4 frag(Varyings IN) : SV_Target
            {
                // 去重复噪声
                float n = PL_MR_ValueNoise(IN.worldPos.xz, 7.3, (int)_ReliefSeed + 31);
                float3 col = _BaseColor.rgb * lerp(0.92, 1.08, n);
                // 湿润压暗
                col *= lerp(1.0, 0.72, _PL_Wetness);
                // 寒潮朝上面白霜
                float up = saturate(normalize(IN.normalWS).y);
                col = lerp(col, float3(0.86, 0.90, 0.94), _PL_Frost * up * 0.65);
                return half4(col, 1.0);
            }
            ENDHLSL
        }
    }
    Fallback "BinGames/SimInstancedUnlit"
}
