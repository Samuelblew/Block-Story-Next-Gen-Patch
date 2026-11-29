Shader "BlockStoryMod/Model"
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
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex ModelVert
            #pragma fragment ModelFragBase
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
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
            #include "ModelForward.cginc"
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex CastVert
            #pragma fragment CastFrag
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"
            struct CasterInput
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };
            struct CasterOutput { V2F_SHADOW_CASTER; };
            CasterOutput CastVert(CasterInput v)
            {
                CasterOutput o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }
            float4 CastFrag(CasterOutput i) : SV_Target
            {
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    Fallback Off
}
