Shader "BlockStoryMod/Horizon"
{
    Properties
    {
        _MainTex ("Albedo atlas", 2D) = "white" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
    }

    SubShader
    {
        Tags { "Queue"="Geometry+1" "RenderType"="Opaque" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Back
            ZWrite On
            // Empurra o horizonte para tras: onde ele coincide com o terreno real,
            // o terreno real vence sem z-fighting. So constante: o termo de
            // inclinacao empurrava o chao visto de raspao para tras das saias de
            // borda, desenhando linhas entre as secoes.
            Offset 0, 2

            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"
            #include "TerrainAtlas.hlsl"
            #include "CloudCommon.hlsl"

            Texture2D _MainTex;
            SamplerState sampler_MainTex;
            float4 _MainTex_ST;
            float4 _MainTex_TexelSize;
            float4 _SunLight;
            float4 _LightColor0;

            // Publicados pelo plugin.
            float4 _BSSkyLight;
            float4 _BSHorizonHoleMin;   // xyz minimo, w = 1 quando ativo
            float4 _BSHorizonHoleMax;
            Texture2D _BSHorizonMask;     // por coluna de chunk: carregado, cy minimo e maximo (+128)
            float4 _BSHorizonMaskOrigin;  // x, z do canto em chunks, tamanho, ativo
            float4 _BSHorizonHaze;      // x inicio, y fim, z forca
            float4 _BSHorizonFogColor;
            float4 _BSHorizonSqueeze;   // x inicio, y fim comprimido, z distancia maxima, w ativo
            Texture2D _BSTileAverage;   // cor media de cada tile, ponderada pelo alfa
            float4 _BSTileGrid;         // colunas, linhas, ativo
            // Atlas de cada submesh do chunk: 0 opaco (_MainTex), 1 liquido,
            // 2 transparente, 3 modelo, 4 folhas.
            Texture2D _BSAtlas1, _BSAtlas2, _BSAtlas3, _BSAtlas4;
            float4 _BSAtlasST[5];       // escala e deslocamento do tile em cada atlas
            float4 _BSAtlasGrid[5];     // colunas, linhas, linha inicial nas medias, ativo
            #if defined(BS_MESH_RT)
            RaytracingAccelerationStructure _BSFarAccel;
            float4 _BSFarParams;        // ativo, inicio, alcance
            #endif

            float4 SampleAtlas(int atlas, float2 uv, float2 dx, float2 dy)
            {
                float4 color = _MainTex.SampleGrad(sampler_MainTex, uv, dx, dy);
                [branch] if (atlas == 1) color = _BSAtlas1.SampleGrad(sampler_MainTex, uv, dx, dy);
                else if (atlas == 2) color = _BSAtlas2.SampleGrad(sampler_MainTex, uv, dx, dy);
                else if (atlas == 3) color = _BSAtlas3.SampleGrad(sampler_MainTex, uv, dx, dy);
                else if (atlas == 4) color = _BSAtlas4.SampleGrad(sampler_MainTex, uv, dx, dy);
                return color;
            }

            struct Attributes
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                float4 color : COLOR;
            };

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float3 normal : TEXCOORD0;
                float2 tile : TEXCOORD1;
                float3 faceUV : TEXCOORD2;  // z = agua
                float3 tint : TEXCOORD3;
                float3 world : TEXCOORD4;
                float shade : TEXCOORD5;
                nointerpolation float4 atlasST : TEXCOORD6;
                nointerpolation float atlas : TEXCOORD7;
            };

            Varyings Vert(Attributes v)
            {
                Varyings o;
                float3 normal = FaceNormal(v.color);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                // O far clip da camera e o do jogo. Alem do terreno real, a distancia
                // e comprimida (log) ao longo do raio de visao ate caber antes do far:
                // a posicao na tela nao muda, so a profundidade, que segue em ordem.
                float3 view = mul(UNITY_MATRIX_V, float4(o.world, 1.0)).xyz;
                float depth = -view.z;
                if (_BSHorizonSqueeze.w > 0.5 && depth > _BSHorizonSqueeze.x)
                {
                    float start = _BSHorizonSqueeze.x;
                    float span = max(_BSHorizonSqueeze.y - start, 1.0);
                    float range = max(_BSHorizonSqueeze.z - start, 1.0);
                    const float knee = 64.0;
                    float t = log(1.0 + (depth - start) / knee) / log(1.0 + range / knee);
                    view *= (start + span * saturate(t)) / depth;
                }
                o.pos = mul(UNITY_MATRIX_P, float4(view, 1.0));
                o.normal = UnityObjectToWorldNormal(normal);
                // uv.y = tile empacotado + atlas * 1024.
                float atlas = floor(v.uv.y / 1024.0 + 0.0001);
                float4 st = _BSAtlasST[(int)atlas];
                if (st.x <= 0.0)
                {
                    st = _MainTex_ST;
                    atlas = 0.0;
                }
                o.atlas = atlas;
                o.atlasST = st;
                o.tile = TileOrigin(v.uv.y - atlas * 1024.0, st);
                // Coordenadas em mundo: a textura repete por bloco como no terreno real.
                o.faceUV = float3(FaceCoordinates(o.world, normal), v.color.a > 0.9 ? 1.0 : 0.0);
                o.tint = DecodeTint(v.uv.x);
                // Luz embutida da face (0.70 a 0.92): igual nos tres canais.
                o.shade = frac(v.color.g * 4.0);
                return o;
            }

            half3 KeyColor(half3 direction, half3 lightColor)
            {
                half elevation = saturate(direction.y);
                half daylight = smoothstep(0.08h, 0.72h, elevation);
                half3 temperature = lerp(half3(1.18h, 0.69h, 0.41h), half3(1.05h, 0.98h, 0.89h), daylight);
                half3 sunColor = max(lightColor, 0) * temperature * 1.42h;
                if (_BSSkyLight.w < 0.0h)
                    sunColor = max(lightColor, half3(0.18h, 0.23h, 0.34h)) * half3(0.56h, 0.79h, 1.06h);
                return sunColor;
            }

            float4 Frag(Varyings i) : SV_Target
            {
                // Mascara do terreno real: onde o jogo ja desenha o chunk, o horizonte
                // some. O ponto e puxado para dentro do bloco da face, para a face na
                // divisa entre chunks pertencer a coluna certa.
                if (_BSHorizonMaskOrigin.w > 0.5)
                {
                    float3 inside = i.world - normalize(i.normal) * 0.05;
                    float3 chunk = floor(inside / 32.0);
                    int2 cell = int2(chunk.xz - _BSHorizonMaskOrigin.xy);
                    int size = (int)_BSHorizonMaskOrigin.z;
                    if (all(cell >= 0) && all(cell < size))
                    {
                        float4 mask = _BSHorizonMask.Load(int3(cell, 0));
                        if (mask.r > 0.5)
                        {
                            float low = round(mask.g * 255.0) - 128.0;
                            float high = round(mask.b * 255.0) - 128.0;
                            if (chunk.y >= low && chunk.y <= high)
                                discard;
                        }
                    }
                }

                // Longe, a textura de 16 px vira ruido. Troca pela media do tile
                // conforme a pegada do pixel passa de meio bloco.
                float2 dx = ddx(i.faceUV.xy), dy = ddy(i.faceUV.xy);
                float footprint = max(length(dx), length(dy));
                int atlas = (int)(i.atlas + 0.5);
                float4 st = i.atlasST;
                float2 cdx = clamp(dx, -0.5, 0.5) * st.xy;
                float2 cdy = clamp(dy, -0.5, 0.5) * st.xy;
                float2 uv = i.tile + frac(i.faceUV.xy) * st.xy;
                float4 detail = SampleAtlas(atlas, uv, cdx, cdy);
                float4 grid = _BSAtlasGrid[atlas];
                float3 average;
                if (_BSTileGrid.z > 0.5 && grid.w > 0.5)
                {
                    float2 cell = floor((i.tile - st.zw) / st.xy + 0.001);
                    cell = clamp(cell, 0, grid.xy - 1) + float2(0, grid.z);
                    average = _BSTileAverage.Load(int3(cell, 0)).rgb;
                }
                else
                {
                    float tilePixels = max(1.0, _MainTex_ST.x * _MainTex_TexelSize.z);
                    average = _MainTex.SampleLevel(sampler_MainTex, i.tile + 0.5 * _MainTex_ST.xy, log2(tilePixels)).rgb;
                }
                // Furos de folha e vidro: o horizonte e opaco, entao o furo leva a cor
                // media do tile em vez do pixel transparente (cinza) do atlas.
                float3 near = detail.a < 0.5 ? average : detail.rgb;
                float3 albedo = lerp(near, average, smoothstep(0.5, 2.0, footprint)) * i.tint;
                // Agua: cor propria, como no Distant Horizons. O shader de agua do
                // jogo nao usa o tile do atlas; o tom segue o do WaterSurface.
                if (i.faceUV.z > 0.5)
                    albedo = float3(0.12, 0.40, 0.44);

                // Mesma luz que o terreno real usa fora do alcance das sombras.
                half night = saturate(-_BSSkyLight.w);
                half lowSun = saturate(_BSSkyLight.w) * (1.0h - smoothstep(0.08h, 0.62h, _BSSkyLight.y));
                half3 skyTint = lerp(half3(0.48h, 0.55h, 0.66h), half3(0.56h, 0.51h, 0.58h), lowSun);
                skyTint = lerp(skyTint, half3(0.34h, 0.50h, 0.73h), night);
                half3 ambientSky = max(_SunLight.rgb, 0) * skyTint * lerp(0.82h, 1.0h, saturate((i.shade - 0.7) / 0.22));

                float3 normal = normalize(i.normal);
                float3 direction = normalize(_WorldSpaceLightPos0.xyz);
                half keyMatch = any(_BSSkyLight.xyz != 0) ? smoothstep(0.985h, 0.998h, dot(direction, _BSSkyLight.xyz)) : 1.0h;
                half directStrength = (any(_BSSkyLight != 0) ? saturate(abs(_BSSkyLight.w)) : 1.0h) * keyMatch;
                half facing = saturate(dot(normal, direction));
                half3 sunColor = KeyColor(direction, _LightColor0.rgb);

                #if defined(BS_MESH_RT)
                // Sombra do sol por raio na estrutura do horizonte: montanhas
                // distantes fazem sombra no terreno distante.
                // Um raio por bloco de 2x2 pixels, dividido entre os quatro.
                float shadowed = 0;
                uint lane = (uint(i.pos.x) & 1u) | ((uint(i.pos.y) & 1u) << 1u);
                if (lane == 0 && facing > 0.0h && directStrength > 0.001h && _BSFarParams.x > 0.5)
                {
                    RayDesc ray;
                    float lift = 1.0 + 0.002 * distance(i.world, _WorldSpaceCameraPos);
                    ray.Origin = i.world + normal * lift;
                    ray.Direction = direction;
                    ray.TMin = 0.5;
                    ray.TMax = min(_BSFarParams.z, 6000.0);
                    RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
                    query.TraceRayInline(_BSFarAccel, RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, 0xFF, ray);
                    query.Proceed();
                    if (query.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                        shadowed = 1;
                }
                shadowed = QuadReadLaneAt(shadowed, 0);
                directStrength *= lerp(1.0h, 0.08h, (half)shadowed);
                #endif
                directStrength *= (half)CloudShadow(i.world, direction);
                float3 result = albedo * max(ambientSky * 1.3h, 0.025h) + albedo * sunColor * facing * 0.64h * directStrength;
                // Luz do sol espalhada pela atmosfera (mesma do TerrainForward).
                result += albedo * sunColor * directStrength * (0.62 + 0.38 * saturate(normal.y * 0.5 + 0.5)) * 0.17;

                if (i.faceUV.z > 0.5)
                {
                    // Agua distante: escurece o fundo e reflete o ceu no angulo raso.
                    // Mesmo modelo da agua perto (WaterSurface): ceu em degrade pelo
                    // raio refletido, Fresnel com realce e brilho do sol nas ondas.
                    float3 toEye = normalize(_WorldSpaceCameraPos - i.world);
                    float2 wp = i.world.xz;
                    float wt = _Time.y;
                    float2 wave = float2(sin(wp.x * 0.21 + wp.y * 0.13 + wt * 0.9), cos(wp.y * 0.19 - wp.x * 0.11 + wt * 0.7));
                    float waveFade = 1.0 - smoothstep(0.5, 6.0, footprint);
                    float3 wn = normalize(float3(wave.x * 0.035 * waveFade, 1.0, wave.y * 0.035 * waveFade));
                    float3 r = reflect(-toEye, wn);
                    float c = saturate(dot(toEye, wn));
                    // Mesmo indice da agua perto com raios (0.055): mais corpo, menos espelho.
                    float fresnel = 0.055 + 0.945 * pow(1.0 - c, 5.0);
                    half skyAmount = smoothstep(-0.1h, 0.72h, (half)r.y);
                    half brightness = lerp(0.36h, 1.0h, saturate(max(_SunLight.r, _SunLight.g)));
                    half3 daySky = lerp(_BSHorizonFogColor.rgb, half3(0.26h, 0.54h, 0.82h), skyAmount) * brightness;
                    half3 moonSky = lerp(half3(0.04h, 0.06h, 0.10h), half3(0.38h, 0.50h, 0.74h), skyAmount);
                    float3 reflection = lerp(daySky, moonSky, night);
                    #if 0
                    // (Desligado: o raio rasante batia em quase tudo e trocava o ceu por
                    // terra escura, deixando a agua azul-marinho opaca.)
                    float mirrored = 0;
                    if (lane == 0 && _BSFarParams.x > 0.5 && r.y > 0.0)
                    {
                        RayDesc rr;
                        rr.Origin = i.world + float3(0, 0.6, 0);
                        rr.Direction = r;
                        rr.TMin = 1.0;
                        rr.TMax = min(_BSFarParams.z, 4000.0);
                        RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> rq;
                        rq.TraceRayInline(_BSFarAccel, RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH, 0xFF, rr);
                        rq.Proceed();
                        if (rq.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
                            mirrored = 1.0 - saturate(rq.CommittedRayT() / 4000.0) * 0.6;
                    }
                    mirrored = QuadReadLaneAt(mirrored, 0);
                    float3 land = max(ambientSky, 0.025h) * float3(0.30, 0.36, 0.26) + sunColor * 0.12 * directStrength;
                    reflection = lerp(reflection, lerp(land, _BSHorizonFogColor.rgb, 0.35), mirrored);
                    #endif
                    result = lerp(result * 1.1, reflection, saturate(fresnel));
                    float3 halfDir = normalize(direction + toEye);
                    float rough = lerp(0.013, 0.05, saturate(footprint * 0.2));
                    float align = saturate(dot(wn, halfDir));
                    float lobe = 1.0 - align * align * (1.0 - rough);
                    result += sunColor * saturate(rough * 0.022 / max(lobe * lobe, 0.0001)) * 0.5 * directStrength;
                }

                half peak = max(result.r, max(result.g, result.b));
                half excess = max(peak - 0.78h, 0.0h);
                half compressed = min(peak, 0.78h) + excess / (1.0h + excess / 0.22h);
                result *= compressed / max(peak, 0.001h);

                float distanceToEye = distance(i.world.xz, _WorldSpaceCameraPos.xz);
                float t = saturate((distanceToEye - _BSHorizonHaze.x) / max(1.0, _BSHorizonHaze.y - _BSHorizonHaze.x));
                float hazeAmount = _BSHorizonHaze.z * (1.0 - exp(-3.0 * t * t));
                result = lerp(result, _BSHorizonFogColor.rgb, saturate(hazeAmount));
                return float4(result, 1);
            }
            ENDHLSL
        }

        // Profundidade da camera (_CameraDepthTexture): as nuvens e os passes de tela
        // precisam saber que o horizonte esta ali. Fora dos mapas de sombra (projecao
        // ortografica da luz direcional): o horizonte nao projeta sombra.
        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            Cull Back
            ZWrite On
            Offset 0, 2
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex CastVert
            #pragma fragment CastFrag
            #include "UnityCG.cginc"
            #include "TerrainAtlas.hlsl"
            float4 _BSHorizonSqueeze;
            Texture2D _BSHorizonMask;
            float4 _BSHorizonMaskOrigin;

            struct CastOut
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;
                float3 normal : TEXCOORD1;
            };

            CastOut CastVert(float4 vertex : POSITION, float4 color : COLOR)
            {
                CastOut o;
                o.world = mul(unity_ObjectToWorld, vertex).xyz;
                o.normal = UnityObjectToWorldNormal(FaceNormal(color));
                float3 view = mul(UNITY_MATRIX_V, float4(o.world, 1.0)).xyz;
                float depth = -view.z;
                if (_BSHorizonSqueeze.w > 0.5 && depth > _BSHorizonSqueeze.x)
                {
                    float start = _BSHorizonSqueeze.x;
                    float span = max(_BSHorizonSqueeze.y - start, 1.0);
                    float range = max(_BSHorizonSqueeze.z - start, 1.0);
                    const float knee = 64.0;
                    float t = log(1.0 + (depth - start) / knee) / log(1.0 + range / knee);
                    view *= (start + span * saturate(t)) / depth;
                }
                o.pos = mul(UNITY_MATRIX_P, float4(view, 1.0));
                // Mapa de sombra (ortografico): fora.
                if (UNITY_MATRIX_P[3][3] > 0.5)
                    o.pos = float4(0, 0, -2, 1);
                return o;
            }

            float4 CastFrag(CastOut i) : SV_Target
            {
                if (_BSHorizonMaskOrigin.w > 0.5)
                {
                    // Mesmo ponto do Frag: puxado para dentro do bloco da face. Sem isso,
                    // na agua (divisa entre chunks) a profundidade guardava o horizonte
                    // onde a imagem ja o escondia: triangulos bugados na agua real.
                    float3 inside = i.world - normalize(i.normal) * 0.05;
                    float3 chunk = floor(inside / 32.0);
                    int2 cell = int2(chunk.xz - _BSHorizonMaskOrigin.xy);
                    int size = (int)_BSHorizonMaskOrigin.z;
                    if (all(cell >= 0) && all(cell < size))
                    {
                        float4 mask = _BSHorizonMask.Load(int3(cell, 0));
                        if (mask.r > 0.5)
                        {
                            float low = round(mask.g * 255.0) - 128.0;
                            float high = round(mask.b * 255.0) - 128.0;
                            if (chunk.y >= low && chunk.y <= high)
                                discard;
                        }
                    }
                }
                return 0;
            }
            ENDHLSL
        }
    }
}



