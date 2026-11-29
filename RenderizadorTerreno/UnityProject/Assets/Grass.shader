Shader "BlockStoryMod/Grass"
{
    Properties
    {
        _MainTex ("Albedo atlas", 2D) = "white" {}
        _NormalAtlas ("Normal atlas", 2D) = "bump" {}
        _SpecAtlas ("Specular atlas", 2D) = "black" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
        _InteractiveGrass ("Vegetation moves", Float) = 1
        _WindStrength ("Wind strength", Float) = 0.6
        _WindSpeed ("Wind speed", Float) = 3.5
        _WindDirection ("Wind direction", Vector) = (1,0,0,0)
        _SwayHorizontal ("Horizontal sway", Float) = 0.03
        _SwayVertical ("Vertical sway", Float) = 0.03
        _Fade ("Chunk fade", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" }

        Cull Off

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
            #define BS_CUTOUT 1
            #define BS_CROSS 1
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
            #define BS_CUTOUT 1
            #define BS_CROSS 1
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
            #define BS_CUTOUT 1
            #define BS_CROSS 1
            #include "TerrainAtlas.hlsl"
            #include "TerrainVegetation.hlsl"
            sampler2D _MainTex;
            float4 _MainTex_ST;
            struct CasterInput
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
                float2 data : TEXCOORD1;
                float2 sway : TEXCOORD2;
            };
            struct CasterOutput { V2F_SHADOW_CASTER; float2 tile : TEXCOORD1; float2 faceUV : TEXCOORD2; };
            CasterOutput CastVert(CasterInput v)
            {
                CasterOutput o;
                v.normal = FaceNormal(v.color);
                #if defined(BS_CROSS)
                o.tile = 0;
                o.faceUV = v.uv;
                v.vertex.xyz = VegetationPosition(v.vertex.xyz, v.sway, v.data.y);
                #else
                o.tile = TileOrigin(v.uv.y, _MainTex_ST);
                o.faceUV = FaceCoordinates(v.vertex.xyz, v.normal);
                v.vertex.xyz = VegetationPosition(v.vertex.xyz, v.sway, 1.0);
                #endif
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                return o;
            }
            float4 CastFrag(CasterOutput i) : SV_Target
            {
                #if defined(BS_CROSS)
                float2 uv = i.faceUV * _MainTex_ST.xy + _MainTex_ST.zw;
                #else
                float2 uv = i.tile + frac(i.faceUV) * _MainTex_ST.xy;
                #endif
                clip(tex2D(_MainTex, uv).a - _Cutoff);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    Fallback Off
}





