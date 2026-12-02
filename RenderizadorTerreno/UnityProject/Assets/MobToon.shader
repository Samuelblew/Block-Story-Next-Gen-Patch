Shader "BlockStoryMod/MobToon"
{
    // Mobs proprios do mod (arte do artista). Toon do "Toon Dinamico" do Blender com UMA
    // luz: a principal do jogo (sol/lua/espaco) e a sombra dela. Como no Blender:
    // luz direta em degrau, sombra tingida, brilho recortado, borda escurecida e contorno
    // por casca invertida (no Blender era o material "Lijn", por raycast do Cycles).
    // _BSUnlit = cor pura sem luz (olhos, dentes, lingua: no Blender a cor ia direto
    // para a saida do material).
    Properties
    {
        _MainTex ("Albedo", 2D) = "white" {}
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Cutoff ("Cutoff", Float) = 0.5
        _BSCutout ("Cutout", Float) = 0
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _BSUnlit ("Sem luz (cor pura)", Float) = 0
        [Header(Toon)]
        _ToonLightPower ("Forca da luz", Range(0, 3)) = 1
        _ToonMinLevel ("Brilho minimo (noite)", Range(0, 1)) = 0.75
        _ToonNightTint ("Tom da noite", Color) = (0.62, 0.76, 1, 1)
        _ToonLocalPower ("Luz do cenario a noite", Range(0, 2)) = 0.7
        _ToonStepMin ("Degrau: inicio", Range(0, 1)) = 0.143
        _ToonStepMax ("Degrau: fim", Range(0, 1)) = 0.177
        _ToonShadowTint ("Tom da sombra (linear)", Color) = (0.704, 0.641, 0.561, 1)
        _ToonShadowStrength ("Forca do tom da sombra", Range(0, 1)) = 0.75
        _ToonSaturation ("Saturacao da cor da luz", Range(0, 1)) = 0.55
        _ToonShadowLightTint ("Cor da luz na sombra", Range(0, 1)) = 0.3
        [Header(Contorno)]
        _OutlineWidth ("Espessura do contorno (blocos)", Range(0, 0.05)) = 0.006
        _OutlineBias ("Contorno: recuo contra manchas (blocos)", Range(0, 0.3)) = 0.08
        _OutlineColor ("Cor do contorno", Color) = (0.08, 0.05, 0.035, 1)
    }

    SubShader
    {
        Tags { "Queue"="Geometry+10" "RenderType"="Opaque" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Back
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex ModelVert
            #pragma fragment ModelFragBase
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
            #define BS_CHARACTER 1
            #define BS_TOON 1
            #include "ModelForward.cginc"
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ForwardAdd" }
            Cull Back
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
            #define BS_TOON 1
            #include "ModelForward.cginc"
            ENDHLSL
        }

        // Contorno: a malha inflada pela normal, so as faces de tras, cor solida.
        Pass
        {
            Name "Outline"
            Tags { "LightMode"="Always" }
            Cull Front
            ZWrite On
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex OutlineVert
            #pragma fragment OutlineFrag
            #pragma multi_compile_fog
            #include "UnityCG.cginc"
            float _OutlineWidth, _OutlineBias, _BSUnlit;
            float4 _OutlineColor, _ThunderColor, _Color;
            struct OutlineInput
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };
            struct OutlineOutput
            {
                float4 pos : SV_POSITION;
                UNITY_FOG_COORDS(0)
            };
            OutlineOutput OutlineVert(OutlineInput v)
            {
                OutlineOutput o;
                float3 world = mul(unity_ObjectToWorld, v.vertex).xyz;
                float3 n = normalize(UnityObjectToWorldNormal(v.normal));
                // Sem contorno nas pecas "sem luz" (olhos/dentes) e no esmaecimento.
                float width = (_BSUnlit > 0.5 || _Color.a < 0.999) ? 0 : _OutlineWidth;
                // Para tras da malha (em relacao a camera): onde a pele dobra, a casca atravessava
                // a pele e virava mancha preta. So a silhueta fica para fora.
                float3 away = normalize(world - _WorldSpaceCameraPos) * _OutlineBias;
                o.pos = UnityWorldToClipPos(float4(world + n * width + away, 1));
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }
            fixed4 OutlineFrag(OutlineOutput i) : SV_Target
            {
                fixed4 c = fixed4(lerp(_OutlineColor.rgb, _ThunderColor.rgb, _ThunderColor.a), 1);
                UNITY_APPLY_FOG(i.fogCoord, c);
                return c;
            }
            ENDCG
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
