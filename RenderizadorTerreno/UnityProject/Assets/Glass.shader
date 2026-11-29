Shader "BlockStoryMod/Glass"
{
    Properties
    {
        _MainTex ("Albedo atlas", 2D) = "white" {}
        _NormalAtlas ("Normal atlas", 2D) = "bump" {}
        _SpecAtlas ("Specular atlas", 2D) = "black" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _Fade ("Chunk fade", Float) = 1
        _InteractiveLeaves ("Vegetation moves", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="Transparent-3" "RenderType"="Transparent" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite On
            Offset -1, -1
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex Vert
            #pragma fragment FragBase
            #pragma multi_compile_fwdbase
            #define BS_GLASS 1
            #include "TerrainForward.cginc"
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
            #pragma vertex Vert
            #pragma fragment FragAdd
            #pragma multi_compile_fwdadd_fullshadows
            #define BS_GLASS 1
            #include "TerrainForward.cginc"
            ENDHLSL
        }

    }
    Fallback Off
}




