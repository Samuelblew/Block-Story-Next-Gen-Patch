#ifndef BLOCK_STORY_SCREEN_LIGHT
#define BLOCK_STORY_SCREEN_LIGHT

// Leitura do passe de luz de tela (ScreenLighting.cs) no forward.
// _BSRtParams.x: 0 desligado, 1 raios (rgb luz indireta, a sombra do sol),
// 2 raster (rgb oclusao de ambiente, a sombra de contato).

Texture2D<float4> _BSRtLight;
Texture2D<float4> _BSRtPos;
Texture2D<float4> _BSRtNrm;
float4x4 _BSRtViewProj;
float4 _BSRtCamPos;
float4 _BSRtParams;
float4 _BSRtFeatures;   // x horizonte nos raios, y reflexos brilhantes

#define BS_SCREEN_RAYS 1
#define BS_SCREEN_RASTER 2

int ScreenLightMode()
{
    return (int)(_BSRtParams.x + 0.5);
}

// Peso (0..1) com que a luz de tela vale neste ponto. Zero quando o passe esta
// desligado, quando a camera e outra (reflexo da agua), quando o pixel guardado e
// de outra superficie (borda, transparente) e alem do alcance dos raios.
// normal (opcional, mundo): com ela a comparacao e contra o plano da superficie.
// No chao visto de raspao um pixel cobre uma faixa longa; pela distancia simples
// a luz era rejeitada a partir de certa distancia (linha que andava com a camera).
float ScreenLightAtN(float3 world, float3 normal, out float4 light)
{
    light = float4(1, 1, 1, 1);
    if (_BSRtParams.x < 0.5)
        return 0;
    float3 relative = world - _BSRtCamPos.xyz;
    float4 clip = mul(_BSRtViewProj, float4(relative, 1.0));
    if (clip.w <= 1e-4)
        return 0;
    uint width, height;
    _BSRtLight.GetDimensions(width, height);
    float2 ndc = clip.xy / clip.w;
    float2 at = float2((ndc.x * 0.5 + 0.5) * width, (0.5 - ndc.y * 0.5) * height);
    int2 pixel = int2(at);
    if (any(pixel < 0) || pixel.x >= (int)width || pixel.y >= (int)height)
        return 0;
    // O passe roda em meia resolucao (e com resolucao baixa os pixels dele ficam
    // grandes). Mistura bilinear dos 4 vizinhos, mas so dos que sao da MESMA face:
    // mesmo plano e mesma normal. Antes pegava um pixel so, e na quina do bloco o
    // pixel da lateral passava no teste do plano do topo: borda serrilhada.
    float distanceToEye = length(relative);
    bool hasNormal = dot(normal, normal) > 0.25;
    if (hasNormal)
        normal = normalize(normal);
    float tolerance = hasNormal ? 0.06 + distanceToEye * 0.003 : 0.08 + distanceToEye * 0.004;
    float2 pc = at - 0.5;
    int2 base = int2(floor(pc));
    float2 f = pc - base;
    float4 sum = 0;
    float weightSum = 0;
    // Janela 4x4 em volta do ponto. Os 4 do meio pesam pela bilinear; o anel de fora
    // pesa muito pouco e so decide quando nenhum do meio e da mesma face (na quina do
    // bloco os 4 mais perto podem ser todos da outra face; antes o RT era abandonado
    // ali e a quina ficava com a luz comum: um traco de outra cor).
    [unroll]
    for (int k = 0; k < 16; k++)
    {
        int2 o = int2(k & 3, k >> 2) - 1;
        int2 p = base + o;
        if (any(p < 0) || p.x >= (int)width || p.y >= (int)height)
            continue;
        float4 stored = _BSRtPos.Load(int3(p, 0));
        if (stored.w <= 0)
            continue;
        float3 d = stored.xyz - relative;
        float error;
        if (hasNormal)
        {
            if (dot(_BSRtNrm.Load(int3(p, 0)).xyz, normal) < 0.8)
                continue;
            // Mesmo plano (perpendicular pequeno) e perto o bastante ao longo dele.
            float across = abs(dot(d, normal));
            float along = length(d - normal * dot(d, normal));
            error = (along < 1.5 + distanceToEye * 0.06) ? across + along * 0.02 : 1e9;
        }
        else
            error = length(d);
        if (error >= tolerance * (all(o >= 0 && o <= 1) ? 1.0 : 1.5))
            continue;
        float4 value = _BSRtLight.Load(int3(p, 0));
        if (any(isnan(value)) || any(isinf(value)))
            continue;
        float2 t = max(1.0 - abs(float2(o) - f), 0.0);
        float w = all(o >= 0 && o <= 1) ? t.x * t.y + 1e-3 : 1e-4;
        sum += value * w;
        weightSum += w;
    }
    if (weightSum <= 0)
        return 0;
    light = sum / weightSum;
    if (any(isnan(light)) || any(isinf(light)))
    {
        light = float4(1, 1, 1, 1);
        return 0;
    }
    return 1.0 - smoothstep(_BSRtParams.y, _BSRtParams.z, distanceToEye);
}

float ScreenLightAt(float3 world, out float4 light)
{
    return ScreenLightAtN(world, float3(0, 0, 0), light);
}

#endif
