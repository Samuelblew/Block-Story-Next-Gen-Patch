Shader "BlockStory/Terrain"
{
    Properties
    {
        _MainTex ("Albedo atlas", 2D) = "white" {}
        _NormalAtlas ("Normal atlas", 2D) = "bump" {}
        _SpecAtlas ("Specular atlas", 2D) = "black" {}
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
            #pragma vertex Vert
            #pragma fragment FragBase
            #include "BlockStoryTerrain.hlsl"
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ForwardAdd" }
            Blend One One
            ZWrite Off
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma multi_compile_fwdadd
            #pragma vertex Vert
            #pragma fragment FragAdd
            #include "BlockStoryTerrain.hlsl"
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
            #include "BlockStoryAtlas.hlsl"

            struct ShadowAttributes
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
            };

            float4 ShadowVert(ShadowAttributes v) : SV_POSITION
            {
                float3 normal = FaceNormal(v.color);
                float4 clip = UnityClipSpaceShadowCasterPos(v.vertex, normal);
                return UnityApplyLinearShadowBias(clip);
            }

            half4 ShadowFrag() : SV_Target { return 0; }
            ENDHLSL
        }
    }
}
