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
            #include "WaterOptics.cginc"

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
            float4 _BSWaterHue;         // _Hue do material da agua do jogo
            float4 _BSWaterHorizon;     // _horizonColor do material da agua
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
                // Luz do ar acima da coluna (como a luz embutida do terreno real):
                // rgb luz local, a acesso ao ceu (0..1). Ar da lua no espaco: ceu 4/16.
                nointerpolation float4 baked : TEXCOORD8;
                // Agua (face de cima): profundidade ate o fundo, 0 = sem fundo visivel.
                nointerpolation float waterDepth : TEXCOORD9;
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
                // Alfa: bit 7 agua, bits 3-6 ceu do ar. uv.x: parte inteira = luz RGB
                // (3 bits cada), fracao = matiz (o DecodeTint so usa a fracao).
                float alpha = round(v.color.a * 255.0);
                float water = alpha >= 127.5 ? 1.0 : 0.0;
                float sky = floor((alpha - water * 128.0) / 8.0 + 0.001);
                float packedLight = floor(v.uv.x);
                float3 local = float3(floor(packedLight / 64.0), floor(fmod(packedLight, 64.0) / 8.0), fmod(packedLight, 8.0));
                // Mesma escala do terreno: soma de 4 blocos em 6 bits, lida como luz/16.
                o.baked = float4(local * 2.0 / 16.0, sky / 16.0);
                o.faceUV = float3(FaceCoordinates(o.world, normal), water);
                // A fracao do vermelho da face de cima da agua traz a profundidade.
                o.waterDepth = (water > 0.5 && normal.y > 0.5) ? round(frac(v.color.r * 4.0) * 64.0) : 0.0;
                o.tint = DecodeTint(v.uv.x - packedLight);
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
                // Agua: o tile da face e o do FUNDO (a cor da agua sai do modelo da
                // agua perto, mais abaixo).

                // Mesma luz que o terreno real usa fora do alcance das sombras.
                half night = saturate(-_BSSkyLight.w);
                half lowSun = saturate(_BSSkyLight.w) * (1.0h - smoothstep(0.08h, 0.62h, _BSSkyLight.y));
                half3 skyTint = lerp(half3(0.48h, 0.55h, 0.66h), half3(0.56h, 0.51h, 0.58h), lowSun);
                skyTint = lerp(skyTint, half3(0.34h, 0.50h, 0.73h), night);
                // Mesma conta do terreno real (TerrainForward): ceu pesado pelo acesso
                // ao ceu do ar, luz local embutida somada, sol por sqrt(acesso).
                half skyAccess = (half)saturate(i.baked.a);
                half3 ambientSky = skyAccess * max(_SunLight.rgb, 0) * skyTint * lerp(0.82h, 1.0h, saturate((i.shade - 0.7) / 0.22));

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
                float3 result = albedo * max((half3)i.baked.rgb + ambientSky * 1.3h, 0.025h)
                    + albedo * sunColor * facing * 0.64h * directStrength * (skyAccess > 0.01h ? 1.0h : 0.0h);
                // Luz do sol espalhada pela atmosfera (mesma do TerrainForward).
                result += albedo * sunColor * directStrength * skyAccess * (0.62 + 0.38 * saturate(normal.y * 0.5 + 0.5)) * 0.17;

                if (i.faceUV.z > 0.5)
                {
                    // Agua distante com o mesmo modelo da agua perto (WaterSurface),
                    // como o Bliss faz no DH translucido: o fundo, iluminado pela luz
                    // que atravessa a agua, atenuado pela espessura vista; por cima o
                    // ceu refletido com Fresnel e o brilho do sol nas mesmas ondas.
                    float3 toEye = normalize(_WorldSpaceCameraPos - i.world);
                    half3 airLight = (half3)i.baked.rgb + (half)i.baked.a * max(_SunLight.rgb, 0);
                    half lightLevel = saturate(max(airLight.r, max(airLight.g, airLight.b)));
                    half3 waterTint = max((half3)_BSWaterHue.rgb, half3(0.16h, 0.38h, 0.45h));
                    half3 waterColor = waterTint * half3(0.055h, 0.19h, 0.23h) * lerp(0.42h, 1.12h, lightLevel);

                    float depthBlocks = i.waterDepth;
                    bool seabed = depthBlocks > 0.5 && depthBlocks < 39.5 && normal.y > 0.5;
                    half3 behind = 0;
                    float thickness = 28.0;
                    if (seabed)
                    {
                        // Espessura pelo raio de visao, como a agua perto (profundidade da
                        // cena menos a da superficie).
                        thickness = min(depthBlocks / max(toEye.y, 0.08), 28.0);
                        // Luz no fundo: a agua tira (15, 3, 15, 6) + 1 por bloco e tem luz
                        // propria (0, 4, 4, 4) -- a mesma propagacao do jogo.
                        float skyAir = i.baked.a * 16.0;
                        float floorSky = max(skyAir - 7.0 * depthBlocks, min(skyAir, 4.0)) / 16.0;
                        float3 floorLocal = max(i.baked.rgb * 16.0 - float3(16.0, 4.0, 16.0) * depthBlocks, float3(0.0, 4.0, 4.0)) / 16.0;
                        half3 floorAmbient = (half)floorSky * max(_SunLight.rgb, 0) * skyTint * 1.3h;
                        behind = albedo * max((half3)floorLocal + floorAmbient, 0.025h)
                            + albedo * sunColor * saturate(direction.y) * 0.64h * directStrength
                            * sqrt(saturate((half)floorSky / max(skyAccess, 0.01h)));
                    }
                    half3 transmission = exp(-half3(0.30h, 0.105h, 0.060h) * (half)thickness);
                    half3 refracted = behind * transmission + waterColor * (1.0h - transmission);

                    float detail = 1.0 - smoothstep(0.16, 0.65, footprint);
                    float2 slope = WaterWaveSlope(i.world.xz, _Time.y, detail);
                    float3 wn = normal.y > 0.5 ? normalize(float3(slope.x, 1.0, slope.y)) : normal;
                    half facingEye = saturate(dot(toEye, wn));
                    half fresnel = AirWaterFresnel(facingEye, 0.055);
                    float3 r = reflect(-toEye, wn);
                    half skyAmount = smoothstep(-0.1h, 0.72h, (half)r.y);
                    half brightness = lerp(0.36h, 1.0h, saturate(max(_SunLight.r, _SunLight.g)));
                    half3 horizonSky = any(_BSWaterHorizon.rgb > 0.0) ? (half3)_BSWaterHorizon.rgb : (half3)_BSHorizonFogColor.rgb;
                    half3 daySky = lerp(horizonSky, half3(0.26h, 0.54h, 0.82h), skyAmount) * brightness;
                    half3 moonSky = lerp(half3(0.04h, 0.06h, 0.10h), half3(0.38h, 0.50h, 0.74h), skyAmount);
                    half3 reflection = lerp(daySky, moonSky, night) * lerp(0.18h, 1.0h, saturate(lightLevel * 2.0h));

                    half lightEnergy = abs(_BSSkyLight.w);
                    half3 glintTint = _BSSkyLight.w < 0.0 ? half3(0.45h, 0.66h, 1.0h) : half3(1.0h, 0.76h, 0.45h);
                    float3 halfway = normalize(toEye + _BSSkyLight.xyz + float3(0, 0.0001, 0));
                    float alignment = saturate(dot(wn, halfway));
                    float roughnessSquared = lerp(0.013, 0.032, saturate(footprint));
                    float lobe = 1.0 - alignment * alignment * (1.0 - roughnessSquared);
                    half glint = saturate(roughnessSquared * 0.022 / max(lobe * lobe, 0.0001))
                        * saturate(dot(wn, _BSSkyLight.xyz) * 3.0) * lightEnergy * (half)CloudShadow(i.world, direction);
                    result = lerp(refracted, reflection, fresnel) + glintTint * glint * 0.72h;
                }
                else
                {
                    // So o chao: a agua perto tambem nao comprime os realces.
                    half peak = max(result.r, max(result.g, result.b));
                    half excess = max(peak - 0.78h, 0.0h);
                    half compressed = min(peak, 0.78h) + excess / (1.0h + excess / 0.22h);
                    result *= compressed / max(peak, 0.001h);
                }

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



