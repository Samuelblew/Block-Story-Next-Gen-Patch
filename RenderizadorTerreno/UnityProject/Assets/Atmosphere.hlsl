#ifndef BLOCK_STORY_ATMOSPHERE
#define BLOCK_STORY_ATMOSPHERE

// Atmosfera do ceu do mod, compartilhada pelo Sky.shader e pelas nuvens: a mesma
// luz do ceu e do sol filtrado pelo ar em todo lugar.

float4 _BSSkySun;      // xyz direcao ao sol, w intensidade
float4 _BSSkyMoon;     // xyz direcao a lua, w fase (0 nova, 0.5 cheia)
float4 _BSSkyStars;    // x angulo do ceu (rad), y exposicao, z ativo
float4 _BSSkySpace;    // xyz direcao ao sol do espaco (spaceLight do jogo), w intensidade (0 fora do espaco)
float4 _BSSkySpaceColor;

#ifndef UNITY_PI
#define UNITY_PI 3.14159265
#endif
// ------------------------------------------------------------------
// Atmosfera (km). Terra de 6360 km, ar ate 6420 km.
static const float Rg = 6360.0;
static const float Rt = 6420.0;
static const float3 BetaR = float3(5.8e-3, 13.5e-3, 33.1e-3);
static const float BetaM = 21e-3;
static const float HR = 8.0;
static const float HM = 1.2;

float2 RaySphere(float3 o, float3 d, float r)
{
    float b = dot(o, d);
    float c = dot(o, o) - r * r;
    float h = b * b - c;
    if (h < 0)
        return float2(-1, -1);
    h = sqrt(h);
    return float2(-b - h, -b + h);
}

// Profundidade optica (Rayleigh, Mie) do ponto ate o topo, na direcao.
float2 Optical(float3 p, float3 d)
{
    if (RaySphere(p, d, Rg).x > 0)
        return float2(1e5, 1e5);   // a Terra tapa a luz
    float t = RaySphere(p, d, Rt).y;
    float step = t / 4.0;
    float2 acc = 0;
    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float3 q = p + d * (step * (i + 0.5));
        float h = length(q) - Rg;
        acc += exp(-max(h, 0) / float2(HR, HM));
    }
    return acc * step;
}

float3 Scatter(float3 dir, float3 sunDir, float3 sunColor, out float3 sunTransmit)
{
    float3 o = float3(0, Rg + 0.2, 0);
    float tMax = RaySphere(o, dir, Rt).y;
    float2 ground = RaySphere(o, dir, Rg);
    if (ground.x > 0)
        tMax = min(tMax, ground.x);
    float2 sunOpt = Optical(o, sunDir);
    sunTransmit = exp(-(BetaR * sunOpt.x + BetaM * 1.1 * sunOpt.y));

    float step = tMax / 12.0;
    float3 sumR = 0, sumM = 0;
    float2 view = 0;
    [loop]
    for (int i = 0; i < 12; i++)
    {
        float3 p = o + dir * (step * (i + 0.5));
        float h = max(length(p) - Rg, 0);
        float2 dens = exp(-h / float2(HR, HM)) * step;
        view += dens;
        float2 light = Optical(p, sunDir);
        float3 att = exp(-(BetaR * (view.x + light.x) + BetaM * 1.1 * (view.y + light.y)));
        sumR += dens.x * att;
        sumM += dens.y * att;
    }
    float mu = dot(dir, sunDir);
    float phaseR = 3.0 / (16.0 * UNITY_PI) * (1.0 + mu * mu);
    const float g = 0.76;
    float phaseM = 3.0 / (8.0 * UNITY_PI) * ((1.0 - g * g) * (1.0 + mu * mu))
        / ((2.0 + g * g) * pow(max(1.0 + g * g - 2.0 * g * mu, 1e-4), 1.5));
    return sunColor * (sumR * BetaR * phaseR + sumM * BetaM * phaseM);
}
// Luz do ceu (HDR) vista na direcao: dia (sol) + noite (lua).
float3 SkyRadiance(float3 dir, out float3 sunTransmit, out float3 moonTransmit)
{
    float3 sunDir = normalize(_BSSkySun.xyz);
    float3 moonDir = normalize(_BSSkyMoon.xyz);
    sunTransmit = 0;
    moonTransmit = 0;
    float3 day = 0, night = 0;
    if (sunDir.y > -0.3)
        day = Scatter(dir, sunDir, float3(20, 20, 20), sunTransmit);
    if (sunDir.y < 0.12)
        night = Scatter(dir, moonDir, float3(0.06, 0.075, 0.11), moonTransmit) * saturate((0.12 - sunDir.y) * 8.0);
    return day + night + float3(0.0015, 0.002, 0.004);
}

float SkyExposure()
{
    return max(_BSSkyStars.y, 0.1);
}

float3 SkyTonemap(float3 hdr)
{
    return 1.0 - exp(-hdr * SkyExposure());
}

#endif
