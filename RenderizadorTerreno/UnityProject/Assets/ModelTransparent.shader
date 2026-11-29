Shader "BlockStoryMod/ModelTransparent"
{
    Properties
    {
        _MainTex ("Albedo", 2D) = "white" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _TorchColor ("Torch", Color) = (0, 0, 0, 0)
        _TorchIntensity ("Torch intensity", Float) = 0
        _TorchExtraDistance ("Torch distance", Float) = 0
    }

    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Cull Off

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex ModelVert
            #pragma fragment ModelFragBase
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
            #define BS_MODEL_TRANSPARENT 1
            #include "ModelForward.cginc"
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
            #pragma vertex ModelVert
            #pragma fragment ModelFragAdd
            #pragma multi_compile_fwdadd_fullshadows
            #define BS_MODEL_TRANSPARENT 1
            #include "ModelForward.cginc"
            ENDHLSL
        }
    }
    Fallback Off
}
