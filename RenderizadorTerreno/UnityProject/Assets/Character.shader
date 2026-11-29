Shader "BlockStoryMod/Character"
{
    // Personagens, mobs e NPCs (no jogo: Legacy Diffuse, Standard e
    // Transparent/DiffuseCullOff). Opaco: entra na profundidade, recebe sombra e a
    // luz do passe de tela como o resto do mod. O esmaecimento vira pontilhado.
    Properties
    {
        _MainTex ("Albedo", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Cutoff ("Cutoff", Float) = 0.5
        _BSCutout ("Cutout", Float) = 0
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
    }

    SubShader
    {
        Tags { "Queue"="Geometry+10" "RenderType"="Opaque" }
        Cull Off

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
            #define BS_CHARACTER 1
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
            #define BS_CHARACTER 1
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
            sampler2D _MainTex;
            float4 _MainTex_ST;
            float4 _Color;
            float _Cutoff, _BSCutout;
            struct CasterInput
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float2 uv : TEXCOORD0;
            };
            struct CasterOutput
            {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
            };
            CasterOutput CastVert(CasterInput v)
            {
                CasterOutput o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }
            float4 CastFrag(CasterOutput i) : SV_Target
            {
                if (_BSCutout > 0.5)
                    clip(tex2D(_MainTex, i.uv).a - max(_Cutoff, 0.05));
                clip(_Color.a - 0.5);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDCG
        }
    }
    Fallback Off
}
