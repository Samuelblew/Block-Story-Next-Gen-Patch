Shader "BlockStory/Model"
{
    Properties
    {
        _MainTex ("Albedo", 2D) = "white" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _TorchColor ("Torch", Color) = (1, 0.72, 0.38, 1)
        _TorchIntensity ("Torch intensity", Float) = 0
        _TorchExtraDistance ("Torch distance", Float) = 3
        _Fade ("Chunk fade", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma multi_compile_fwdbase
            #pragma vertex ModelVert
            #pragma fragment ModelFrag
            #include "BlockStoryModel.hlsl"
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #include "UnityCG.cginc"

            struct ShadowAttributes
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };

            float4 ShadowVert(ShadowAttributes v) : SV_POSITION
            {
                float4 clip = UnityClipSpaceShadowCasterPos(v.vertex, v.normal);
                return UnityApplyLinearShadowBias(clip);
            }

            half4 ShadowFrag() : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
