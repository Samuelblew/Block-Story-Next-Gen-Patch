#ifndef BLOCK_STORY_SCREEN_LIGHT
#define BLOCK_STORY_SCREEN_LIGHT

// Leitura do passe de luz de tela (ScreenLighting.cs) no forward.
// _BSRtParams.x: 0 desligado, 1 raios (rgb luz indireta, a sombra do sol),
// 2 raster (rgb oclusao de ambiente, a sombra de contato).

Texture2D<float4> _BSRtLight;
Texture2D<float4> _BSRtPos;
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
    // O passe roda em meia resolucao: na borda de um bloco o pixel mais perto pode
    // ser de outra superficie. Testa ele e os 3 vizinhos do lado mais proximo e fica
    // com o que guardou a posicao mais parecida.
    float distanceToEye = length(relative);
    bool hasNormal = dot(normal, normal) > 0.25;
    if (hasNormal)
        normal = normalize(normal);
    float tolerance = hasNormal ? 0.06 + distanceToEye * 0.003 : 0.08 + distanceToEye * 0.004;
    int2 step = int2(frac(at.x) < 0.5 ? -1 : 1, frac(at.y) < 0.5 ? -1 : 1);
    int2 best = int2(-1, -1);
    float bestError = tolerance;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 p = pixel + int2((k & 1) ? step.x : 0, (k & 2) ? step.y : 0);
        if (any(p < 0) || p.x >= (int)width || p.y >= (int)height)
            continue;
        float4 stored = _BSRtPos.Load(int3(p, 0));
        if (stored.w <= 0)
            continue;
        float3 d = stored.xyz - relative;
        float error;
        if (hasNormal)
        {
            // Mesmo plano (perpendicular pequeno) e perto o bastante ao longo dele.
            float across = abs(dot(d, normal));
            float along = length(d - normal * dot(d, normal));
            error = (along < 0.75 + distanceToEye * 0.03) ? across + along * 0.02 : 1e9;
        }
        else
            error = length(d);
        if (error < bestError)
        {
            bestError = error;
            best = p;
        }
    }
    if (best.x < 0)
        return 0;
    light = _BSRtLight.Load(int3(best, 0));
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
