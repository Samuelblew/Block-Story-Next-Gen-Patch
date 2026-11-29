Shader "Hidden/BlockStoryMod/GrassBlades"
{
    // Tufos de grama 3D (GrassField.cs) no estilo da grama do jogo: dois planos
    // cruzados com a textura da grama alta (atlas das plantas), recorte pelo alfa.
    // Posicao, curva e luz de cada tufo vem do GrassBlades.compute.
    Properties
    {
        _MainTex ("Atlas das plantas", 2D) = "white" {}
    }
    SubShader
    {
        Tags { "Queue"="AlphaTest+20" "RenderType"="TransparentCutout" }
        Cull Off

        HLSLINCLUDE
        #include "UnityCG.cginc"

        StructuredBuffer<float4> _BSGrassBlades;
        Texture2D _MainTex;
        SamplerState sampler_MainTex;
        float4 _BSGrassDraw;     // x primeiro tufo deste anel
        float4 _BSGrassTuftST;   // escala e deslocamento do tile no atlas das plantas

        static const float2 Corner[6] =
        {
            float2(0, 0), float2(1, 0), float2(0, 1),
            float2(1, 0), float2(1, 1), float2(0, 1)
        };

        // Sem instancias: lista unica de vertices, 12 por tufo (2 planos x 2 triangulos).
        void TuftVertex(uint vertexId, out float3 world, out float2 uv, out float t, out uint blade)
        {
            uint iid = vertexId / 12u;
            uint vid = vertexId - iid * 12u;
            blade = ((uint)_BSGrassDraw.x + iid) * 5u;
            float4 b0 = _BSGrassBlades[blade];
            float4 b1 = _BSGrassBlades[blade + 1u];
            float4 b2 = _BSGrassBlades[blade + 2u];
            float2 c = Corner[vid % 6u];
            float3 side = float3(b1.x, 0, b1.y);
            float3 axis = vid < 6u ? side : float3(-side.z, 0, side.x);
            t = c.y;
            world = b0.xyz + axis * ((c.x - 0.5) * b1.z) + float3(0, t * b0.w, 0) + b2.xyz * (t * t);
            if (b2.w < 0.5)
                world = float3(0, -100000, 0);
            // Plantas em X (MeshBuilder.AddCrossFace): coluna = textura & 7, linha = textura >> 3.
            uint texIndex = (uint)_BSGrassBlades[blade + 3u].w;
            float2 tile = float2(texIndex & 7u, texIndex >> 3) * _BSGrassTuftST.xy + _BSGrassTuftST.zw;
            uv = tile + float2(lerp(0.02, 0.98, c.x), lerp(0.01, 0.98, t)) * _BSGrassTuftST.xy;
        }

        // Alfa que nao some com a distancia: o mip borra o alfa e o recorte pisca.
        float TuftAlpha(float2 uv)
        {
            float4 tex = _MainTex.Sample(sampler_MainTex, uv);
            float lod = _MainTex.CalculateLevelOfDetail(sampler_MainTex, uv);
            return tex.a * (1.0 + max(lod, 0.0) * 0.3);
        }
        ENDHLSL

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma multi_compile_fwdbase
            #include "Lighting.cginc"
            #include "AutoLight.cginc"

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float3 ambient : TEXCOORD0;
                float3 sun : TEXCOORD1;
                float3 world : TEXCOORD2;
                float2 uv : TEXCOORD3;
                float2 shade : TEXCOORD4;   // x altura no tufo, y fade
                SHADOW_COORDS(5)
            };

            Varyings Vert(uint vertexId : SV_VertexID)
            {
                Varyings o;
                UNITY_INITIALIZE_OUTPUT(Varyings, o);
                float3 world;
                float2 uv;
                float t;
                uint blade;
                TuftVertex(vertexId, world, uv, t, blade);
                o.world = world;
                o.pos = UnityWorldToClipPos(world);
                o.uv = uv;
                o.shade = float2(t, _BSGrassBlades[blade + 1u].w);
                o.ambient = _BSGrassBlades[blade + 3u].rgb;
                o.sun = _BSGrassBlades[blade + 4u].rgb;
                TRANSFER_SHADOW(o);
                return o;
            }

            float4 Frag(Varyings i) : SV_Target
            {
                float4 tex = _MainTex.Sample(sampler_MainTex, i.uv);
                clip(TuftAlpha(i.uv) - 0.45);
                // Borda do recorte: o mip mistura os texels transparentes (pretos) com a
                // grama. Tira esse preto dividindo pelo alfa e limita o escuro pela cor
                // media do tile (sem contorno preto em volta de cada tufo).
                float3 rgb = tex.rgb / max(tex.a, 0.25);
                float4 mean = _MainTex.SampleLevel(sampler_MainTex, i.uv, 5.0);
                float3 meanRgb = mean.rgb / max(mean.a, 0.1);
                rgb = max(rgb, meanRgb * 0.55);
                tex.rgb = saturate(rgb);
                UNITY_LIGHT_ATTENUATION(atten, i, i.world);
                // Pe mais escuro so no tufo inteiro: o tufo encolhendo na borda do
                // alcance nao vira um anel escuro.
                float ao = lerp(1.0, lerp(0.55, 1.0, i.shade.x), saturate(i.shade.y));
                // Tufos se sombreiam: o pe de cada um recebe menos sol que a ponta.
                float selfShade = lerp(1.0, lerp(0.4, 1.0, i.shade.x), saturate(i.shade.y));
                float3 color = tex.rgb * (i.ambient * ao + i.sun * atten * selfShade);
                float peak = max(color.r, max(color.g, color.b));
                float excess = max(peak - 0.78, 0.0);
                float compressed = min(peak, 0.78) + excess / (1.0 + excess / 0.22);
                color *= compressed / max(peak, 0.001);
                return float4(color, 1);
            }
            ENDHLSL
        }

        // Profundidade da camera: a grama existe para a luz de tela, nuvens, chuva e
        // agua (antes era "transparente" para eles). Fora dos mapas de sombra.
        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            HLSLPROGRAM
            #pragma target 5.0
            #pragma vertex CastVert
            #pragma fragment CastFrag
            struct CastOut
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };
            CastOut CastVert(uint vertexId : SV_VertexID)
            {
                CastOut o;
                float3 world;
                float2 uv;
                float t;
                uint blade;
                TuftVertex(vertexId, world, uv, t, blade);
                o.pos = UnityWorldToClipPos(world);
                o.uv = uv;
                if (UNITY_MATRIX_P[3][3] > 0.5)
                    o.pos = float4(0, 0, -2, 1);
                return o;
            }
            float4 CastFrag(CastOut i) : SV_Target
            {
                clip(TuftAlpha(i.uv) - 0.45);
                return 0;
            }
            ENDHLSL
        }
    }
    Fallback Off
}
