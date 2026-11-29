Shader "BlockStory/ModelTransparent"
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
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #define BS_MODEL_TRANSPARENT 1
            #pragma multi_compile __ BS_MESH_RT
            #pragma multi_compile_fwdbase
            #pragma vertex ModelVert
            #pragma fragment ModelFrag
            #include "BlockStoryModel.hlsl"
            ENDHLSL
        }
    }
}
