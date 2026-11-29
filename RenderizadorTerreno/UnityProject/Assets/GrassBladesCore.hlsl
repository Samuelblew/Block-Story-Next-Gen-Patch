#ifndef BLOCK_STORY_GRASS_CORE
#define BLOCK_STORY_GRASS_CORE

// Corpo do compute dos tufos (GrassBlades.compute e GrassBladesRT.compute): uma vez
// por tufo por quadro (GrassField.cs) faz sorteio, posicao, vento, pisada, cor e luz
// (ceu, tochas, sol com nuvens). O shader de desenho so le o resultado.

#include "UnityCG.cginc"
#include "TerrainAtlas.hlsl"
#include "Trample.hlsl"
#include "CloudCommon.hlsl"

StructuredBuffer<float4> _BSGrassPatches;     // pares: (centro do topo, textura+tom), (luz rgb, ceu)
RWStructuredBuffer<float4> _BSGrassBlades;    // 5 por tufo
Texture2D _MainTex;
SamplerState sampler_linear_clamp;
float4 _BSGrassAtlasST;
float4 _BSGrassParams;       // x tufos por bloco, y altura, z raio de corte (0 = sem), w escala do anel
float4 _BSGrassLod;          // x primeiro patch do anel, y raio do anel, z tufos ate a borda, w vertices
float4 _BSGrassWind;         // xz direcao, y forca, w velocidade
float4 _BSGrassLight;        // rgb ceu
float4 _BSGrassSun;          // rgb sol
float4 _BSGrassCamera;       // xyz camera, w tempo
float4 _BSGrassSunDir;       // xyz direcao ao sol (luz principal)
float4 _BSGrassJob;          // x tufos neste anel, y primeiro tufo na saida
float4 _BSGrassRings;        // x raio perto, y raio meio, z raio total, w tufos por bloco perto
Texture2D _BSPlantAtlas;     // atlas das plantas (textura do tufo)
float4 _BSPlantST;
float4 _BSTerrainST;         // tile do atlas do terreno (topo do bloco de grama)
float4 _BSSkyLight;
float4 _BSWetness;

float Hash(float2 p)
{
    p = frac(p * float2(0.1031, 0.1030));
    p += dot(p, p.yx + 33.33);
    return frac((p.x + p.y) * p.x);
}

[numthreads(64, 1, 1)]
void Blades(uint3 id : SV_DispatchThreadID)
{
    uint iid = id.x;
    if (iid >= (uint)_BSGrassJob.x)
        return;
    uint outBase = ((uint)_BSGrassJob.y + iid) * 5u;
    uint perBlock = max((uint)_BSGrassParams.x, 1u);
    uint local = iid / perBlock;
    uint blade = iid - local * perBlock;
    uint patchIndex = (uint)_BSGrassLod.x + local;
    float4 patch = _BSGrassPatches[patchIndex * 2u];
    float4 light = _BSGrassPatches[patchIndex * 2u + 1u];

    // Tufo no estilo da grama do jogo: dois planos cruzados com a textura da grama
    // alta. Posicao sorteada no bloco, giro, tamanho e inclinacao por tufo.
    float2 rnd = float2(Hash(patch.xz + blade * 3.1), Hash(patch.zx * 1.7 + blade * 7.9));
    float2 inBlock = (rnd - 0.5) * 0.8;
    float topY = floor(patch.y + 1e-4);
    float blockTex = round(frac(patch.y + 1e-4) * 1024.0);
    float3 root = float3(patch.x + inBlock.x, topY, patch.z + inBlock.y);

    float3 eye = _BSGrassCamera.xyz;
    float dist = distance(root.xz, eye.xz);
    // Detalhe continuo pela distancia real (nao pelo anel da varredura): quantos tufos
    // este bloco mostra e de que tamanho. O tufo k some aos poucos quando a conta
    // passa por ele; nada troca de uma vez quando a varredura refaz os aneis.
    float near = _BSGrassRings.x, mid = _BSGrassRings.y, far = _BSGrassRings.z, full = _BSGrassRings.w;
    float toMid = smoothstep(near - 10.0, near, dist);
    float toFar = smoothstep(mid - 10.0, mid, dist);
    float wanted = lerp(lerp(full, max(full / 3.0, 2.0), toMid), 1.0, toFar);
    float fade = saturate(wanted - (float)blade);
    fade *= 1.0 - smoothstep(far * 0.8, far, dist);
    float scale = lerp(lerp(1.0, 1.25, toMid), 1.7, toFar);
    float h3 = Hash(rnd * 13.7 + blade);
    float height = _BSGrassParams.y * lerp(0.6, 1.05, h3) * scale * fade;
    float width = height * lerp(0.85, 1.15, Hash(rnd.yx * 5.3));
    float yaw = Hash(rnd * 31.1) * 6.2831853;
    float2 side = float2(cos(yaw), sin(yaw));

    // Inclinacao do tufo, vento e pisada (curva t^2 no vertice).
    float3 tip = float3(side.x, 0, side.y) * ((Hash(rnd * 3.3) - 0.5) * 0.3 * height);
    float phase = _BSGrassCamera.w * _BSGrassWind.w + dot(root.xz, float2(0.35, 0.27)) + h3 * 2.0;
    float gust = sin(phase) * 0.6 + sin(phase * 2.3 + 1.7) * 0.25;
    tip.xz += _BSGrassWind.xz * (gust * _BSGrassWind.y * 0.2 * height);
    tip += TrampleOffset(root, 1.0) * (height / max(_BSTrampleParams.z, 0.01)) * 1.2;

    // Tom do bioma (o mesmo do bloco de grama embaixo).
    // Cor: a do topo do bloco de grama embaixo (media do tile x tom do bioma). O tufo
    // usa a textura da grama alta so pelo desenho: ela e mais clara e mais verde que o
    // bloco, entao e recolorida pela razao entre as duas medias.
    float hue = frac(patch.w);
    float tuftTex = floor(patch.w);
    float2 blockTile = TileOrigin(blockTex, _BSTerrainST);
    float3 blockMean = _MainTex.SampleLevel(sampler_linear_clamp, blockTile + _BSTerrainST.xy * 0.5, 7).rgb * DecodeTint(hue);
    uint ti = (uint)tuftTex;
    float2 tuftTile = float2(ti & 7u, ti >> 3) * _BSPlantST.xy + _BSPlantST.zw;
    float4 tuftMip = _BSPlantAtlas.SampleLevel(sampler_linear_clamp, tuftTile + _BSPlantST.xy * 0.5, 7);
    float3 tuftMean = tuftMip.rgb / max(tuftMip.a, 0.1);
    // Cor original do tufo (textura x tom do bioma) com um filtro leve: brilho levado
    // em direcao ao do bloco e so 20% do matiz dele (sem trocar a cor da grama).
    float3 tint = DecodeTint(hue);
    float3 tuftTinted = tuftMean * tint;
    float lumBlock = dot(blockMean, float3(0.299, 0.587, 0.114));
    float lumTuft = max(dot(tuftTinted, float3(0.299, 0.587, 0.114)), 0.02);
    float brightness = clamp(lerp(1.0, lumBlock / lumTuft, 0.7), 0.45, 1.15);
    float3 chromaBlock = blockMean / max(lumBlock, 0.02);
    float3 chromaTuft = tuftTinted / lumTuft;
    float3 hueShift = clamp(lerp(1.0, chromaBlock / max(chromaTuft, 0.05), 0.2), 0.85, 1.15);
    float3 albedo = tint * brightness * hueShift * lerp(0.9, 1.08, Hash(rnd * 9.9));

    // Luz igual ao chao. Sem luz de tela: os tufos cobrem o chao e o pixel no pe de
    // um tufo e quase sempre de outro tufo (sombra errada, piscando). Com raios: um
    // raio de sombra proprio por tufo ate o sol (arvores, blocos, folhas). Sem raios:
    // o mapa de sombra entra no pixel.
    float skyAccess = saturate(light.a);
    float3 sunDir = normalize(_BSGrassSunDir.xyz);
    float directStrength = saturate(abs(_BSSkyLight.w));
    float contact = 1.0;
    #if defined(BS_MESH_RT)
    if (_BSMeshRt > 0.5 && directStrength > 0.001 && sunDir.y > 0.0 && fade > 0.02)
        contact = SceneOccluded(root + float3(0, max(height * 0.5, 0.1), 0), sunDir, 96) ? 0.0 : 1.0;
    #endif
    float cloud = CloudShadow(root + float3(0, height * 0.5, 0), sunDir);
    float wrap = saturate(sunDir.y * 0.5 + 0.5);
    float3 ambient = _BSGrassLight.rgb * skyAccess + max(light.rgb, 0);
    float3 fill = _BSGrassSun.rgb * directStrength * skyAccess * (0.62 + 0.38 * wrap) * 0.17;
    float sunVis = contact * cloud * directStrength * sqrt(skyAccess);
    float3 sun = _BSGrassSun.rgb * wrap * sunVis * 0.64;
    albedo *= lerp(1.0, 0.65, saturate(_BSWetness.x) * skyAccess);

    _BSGrassBlades[outBase + 0u] = float4(root, height);
    _BSGrassBlades[outBase + 1u] = float4(side.x, side.y, width, fade);
    _BSGrassBlades[outBase + 2u] = float4(tip, fade > 0.02 ? 1.0 : 0.0);
    _BSGrassBlades[outBase + 3u] = float4(albedo * (ambient + fill), floor(patch.w));   // w: textura do tufo
    _BSGrassBlades[outBase + 4u] = float4(albedo * sun, 0);
}

#endif
