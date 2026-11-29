Shader "BlockStoryMod/OpaqueTerrain"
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
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex Vert
            #pragma fragment FragBase
            #pragma multi_compile_fwdbase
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
            #include "TerrainForward.cginc"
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
            #include "TerrainAtlas.hlsl"
            struct CasterInput
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float3 normal : NORMAL;
            };
            struct CasterOutput { V2F_SHADOW_CASTER; };
            CasterOutput CastVert(CasterInput v)
            {
                CasterOutput o;
                v.normal = FaceNormal(v.color);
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



