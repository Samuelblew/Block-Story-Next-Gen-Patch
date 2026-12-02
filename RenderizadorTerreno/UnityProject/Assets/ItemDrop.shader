Shader "BlockStoryMod/ItemDrop"
{
    // Item caido em 3D (como no Minecraft): o icone do item extrudado, com recorte
    // pelo alfa. Luz: a do bloco onde o item esta (_Light: rgb ambiente+local, a ceu
    // 0..1), o sol do mod (_BSSkyLight) e a sombra simples das faces.
    Properties
    {
        _MainTex ("Atlas", 2D) = "white" {}
        _Color ("Tint", Color) = (1, 1, 1, 1)
        _Light ("Light", Color) = (1, 1, 1, 1)
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fog
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _Color, _Light, _BSSkyLight, _LightColor0;

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 normal : TEXCOORD1;
                UNITY_FOG_COORDS(2)
            };

            Varyings Vert(float4 vertex : POSITION, float3 normal : NORMAL, float2 uv : TEXCOORD0)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(vertex);
                o.uv = uv;
                o.normal = UnityObjectToWorldNormal(normal);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }

            float4 Frag(Varyings i, bool front : SV_IsFrontFace) : SV_Target
            {
                float4 color = tex2D(_MainTex, i.uv) * _Color;
                clip(color.a - 0.5);
                float3 n = normalize(i.normal) * (front ? 1.0 : -1.0);
                // Sombreamento fixo por face, como os blocos (cima claro, lados medios).
                float shade = 0.62 + 0.38 * saturate(n.y * 0.5 + 0.5) + 0.08 * abs(n.x);
                float3 light = _Light.rgb * shade;
                // Sol do mod: so onde o item ve o ceu.
                float sun = saturate(_BSSkyLight.w) * saturate(dot(n, normalize(_BSSkyLight.xyz + float3(0, 0.0001, 0))));
                light += _LightColor0.rgb * sun * 0.45 * _Light.a;
                color.rgb *= light;
                UNITY_APPLY_FOG(i.fogCoord, color);
                return float4(color.rgb, 1);
            }
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_shadowcaster
            #include "UnityCG.cginc"
            sampler2D _MainTex;
            float4 _Color;
            struct Varyings
            {
                V2F_SHADOW_CASTER;
                float2 uv : TEXCOORD1;
            };
            Varyings Vert(appdata_base v)
            {
                Varyings o;
                TRANSFER_SHADOW_CASTER_NORMALOFFSET(o)
                o.uv = v.texcoord.xy;
                return o;
            }
            float4 Frag(Varyings i) : SV_Target
            {
                clip(tex2D(_MainTex, i.uv).a * _Color.a - 0.5);
                SHADOW_CASTER_FRAGMENT(i)
            }
            ENDHLSL
        }
    }
    Fallback Off
}
