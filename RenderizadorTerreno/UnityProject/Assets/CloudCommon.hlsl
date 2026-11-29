#ifndef BLOCK_STORY_CLOUD_COMMON
#define BLOCK_STORY_CLOUD_COMMON

// Nuvens do mod (SkySystem.cs): uma camada de cumulos entre _BSCloudLayer.x e .y
// (altura no mundo), cobertura pelo clima do jogo e deslocadas pelo vento. A mesma
// funcao de cobertura desenha as nuvens (Clouds.shader) e projeta a sombra delas no
// terreno, nos modelos, no horizonte e nos raios.

float4 _BSCloudLayer;    // x base, y topo, z cobertura 0..1, w ativo
float4 _BSCloudWind;     // xy deslocamento acumulado (blocos), z tempo, w escuridao (chuva)

float CloudHash2(float2 p)
{
    p = frac(p * float2(0.1031, 0.1030));
    p += dot(p, p.yx + 33.33);
    return frac((p.x + p.y) * p.x);
}

float CloudValue2(float2 p)
{
    float2 i = floor(p);
    float2 f = frac(p);
    float2 u = f * f * (3.0 - 2.0 * f);
    float a = CloudHash2(i);
    float b = CloudHash2(i + float2(1, 0));
    float c = CloudHash2(i + float2(0, 1));
    float d = CloudHash2(i + float2(1, 1));
    return lerp(lerp(a, b, u.x), lerp(c, d, u.x), u.y);
}

float CloudHash3(float3 p)
{
    p = frac(p * 0.1031);
    p += dot(p, p.zyx + 31.32);
    return frac((p.x + p.y) * p.z);
}

float CloudValue3(float3 p)
{
    float3 i = floor(p);
    float3 f = frac(p);
    float3 u = f * f * (3.0 - 2.0 * f);
    float n000 = CloudHash3(i), n100 = CloudHash3(i + float3(1, 0, 0));
    float n010 = CloudHash3(i + float3(0, 1, 0)), n110 = CloudHash3(i + float3(1, 1, 0));
    float n001 = CloudHash3(i + float3(0, 0, 1)), n101 = CloudHash3(i + float3(1, 0, 1));
    float n011 = CloudHash3(i + float3(0, 1, 1)), n111 = CloudHash3(i + float3(1, 1, 1));
    return lerp(lerp(lerp(n000, n100, u.x), lerp(n010, n110, u.x), u.y),
                lerp(lerp(n001, n101, u.x), lerp(n011, n111, u.x), u.y), u.z);
}

// Cobertura 2D (0..1) no ponto xz: onde ha nuvem e quao "cheia" ela e.
float CloudCoverage(float2 xz, int octaves)
{
    float2 p = (xz + _BSCloudWind.xy) * 0.0019;
    // Evolucao: as camadas de ruido andam em direcoes diferentes com o tempo, entao
    // as nuvens crescem, se juntam e se desfazem em vez de so deslizar.
    float evolve = _BSCloudWind.z * (0.004 + 0.008 * saturate(_BSCloudWind.w));
    float n = CloudValue2(p + float2(evolve, -evolve * 0.6)) * 0.55;
    n += CloudValue2(p * 2.07 + 17.3 - float2(evolve * 1.7, evolve)) * 0.28;
    if (octaves > 2)
        n += CloudValue2(p * 4.31 + 41.7 + float2(-evolve, evolve * 2.3) * 2.0) * 0.17;
    else
        n += 0.085;
    float coverage = saturate(_BSCloudLayer.z);
    // Mais cobertura abaixa o limiar; o ceu limpo ainda tem alguns cumulos.
    float threshold = lerp(0.66, 0.10, coverage);
    // Tempo bom: bordas suaves; tempestade: massas cheias.
    float fill = lerp(1.9, 2.4, saturate(_BSCloudWind.w));
    return saturate((n - threshold) / max(1.0 - threshold, 0.05) * fill);
}

// Densidade no ponto 3D (0..1).
float CloudDensity(float3 p, bool detail)
{
    float base = _BSCloudLayer.x, top = _BSCloudLayer.y;
    float h = (p.y - base) / max(top - base, 1.0);
    if (h <= 0.0 || h >= 1.0)
        return 0;
    float cov = CloudCoverage(p.xz, detail ? 3 : 2);
    if (cov <= 0.0)
        return 0;
    // Base reta e topo arredondado: a nuvem mais cheia sobe mais.
    // Base reta e topo em torre: a nuvem mais cheia sobe ate o topo da camada.
    float tower = saturate(cov * 1.3);
    float profile = smoothstep(0.0, 0.08, h) * (1.0 - smoothstep(0.15 + 0.85 * tower, 1.0, h));
    // Mais larga embaixo, afinando para cima (cumulo).
    float d = saturate(cov * 1.25 - h * 0.35) * profile;
    if (detail && d > 0.0)
    {
        float3 q = p * 0.04 + float3(_BSCloudWind.x, 0, _BSCloudWind.y) * 0.035 + float3(0, -_BSCloudWind.z * 0.05, _BSCloudWind.z * 0.02);
        float erode = CloudValue3(q) * 0.62 + CloudValue3(q * 2.3) * 0.38;
        // Tempo bom: mais erosao (bordas desfiadas, nuvem leve).
        float storm = saturate(_BSCloudWind.w);
        d = saturate(d * lerp(1.3, 1.6, storm) - erode * (lerp(0.55, 0.45, storm) - 0.3 * d));
    }
    return d;
}

// Luz do sol que atravessa a camada ate o ponto (1 = sem nuvem). Barato: uma
// amostra de cobertura onde o raio do sol cruza o meio da camada.
float CloudShadow(float3 world, float3 sunDir)
{
    if (_BSCloudLayer.w < 0.5 || sunDir.y <= 0.02)
        return 1.0;
    float mid = (_BSCloudLayer.x + _BSCloudLayer.y) * 0.5;
    if (world.y >= _BSCloudLayer.y)
        return 1.0;
    float travel = (mid - world.y) / max(sunDir.y, 0.15);
    float2 at = world.xz + sunDir.xz * travel;
    float cov = CloudCoverage(at, 2);
    float thickness = (_BSCloudLayer.y - _BSCloudLayer.x) * cov;
    float through = exp(-thickness * 0.08);
    // Fica luz de sobra: a sombra de nuvem e suave, nao noite.
    return lerp(1.0, 0.22, 1.0 - through) ;
}

#endif
