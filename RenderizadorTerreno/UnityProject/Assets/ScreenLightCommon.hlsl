#ifndef BLOCK_STORY_SCREEN_LIGHT_COMMON
#define BLOCK_STORY_SCREEN_LIGHT_COMMON

// Passe de luz em espaco de tela. Roda depois do depth prepass e antes do forward:
// o terreno le o resultado pela posicao do proprio pixel.
// Posicoes sao relativas a camera (precisao longe da origem do mundo).

float4x4 _InvViewProj;   // relativo a camera -> clip invertido (projecao da GPU com flip de RT)
float4x4 _ViewProj;      // relativo a camera -> clip
float4x4 _PrevViewProj;  // quadro anterior, relativo a camera anterior
float4 _CamPos;          // xyz camera
float4 _PrevCamPos;
float4 _CamForward;
float4 _Size;            // largura, altura, 1/largura, 1/altura
float4 _Frame;           // x indice do quadro, y profundidade do ceu (bruta), z alfa minimo, w 1 = sem historico
float4 _SunDir;          // xyz direcao, w forca com sinal (negativo = lua)
float4 _SunColor;        // cor do sol/lua ja com a temperatura do terreno
float4 _Sky;             // irradiancia do ceu aberto (a mesma do ambiente do terreno)
float4 _Tuning;          // x alcance da luz indireta, y alcance da sombra, z raio do disco do sol, w teto de vaga-lume
float4 _Tuning2;         // x luz local gravada, y forca do AO raster, z raio do AO raster, w passo do filtro

float Luma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

// Pixel (x, linha) <-> NDC. A mesma convencao no compute e no forward.
float3 RelativeFromDepth(uint2 pixel, float raw)
{
    float2 ndc = float2((pixel.x + 0.5) * _Size.z * 2.0 - 1.0, 1.0 - (pixel.y + 0.5) * _Size.w * 2.0);
    float4 p = mul(_InvViewProj, float4(ndc, raw, 1.0));
    return p.xyz / p.w;
}

bool PixelOf(float4x4 viewProj, float3 relative, out float2 pixel)
{
    float4 clip = mul(viewProj, float4(relative, 1.0));
    pixel = 0;
    if (clip.w <= 1e-4)
        return false;
    float2 ndc = clip.xy / clip.w;
    pixel = float2((ndc.x * 0.5 + 0.5) * _Size.x, (0.5 - ndc.y * 0.5) * _Size.y);
    return all(pixel >= 0) && all(pixel < _Size.xy);
}

// Ruido de gradiente intercalado, deslocado a cada quadro (bem distribuido na tela,
// converge rapido com o acumulo temporal).
float Noise(uint2 pixel, uint frame, uint salt)
{
    float2 p = float2(pixel) + float2(5.588238, 3.137) * float(frame + salt * 7u);
    return frac(52.9829189 * frac(dot(p, float2(0.06711056, 0.00583715))));
}

float2 Noise2(uint2 pixel, uint frame, uint salt)
{
    float a = Noise(pixel, frame, salt);
    float b = frac(a + 0.6180339887 + Noise(pixel.yx + 17u, frame, salt + 3u) * 0.5);
    return float2(a, b);
}

void Basis(float3 n, out float3 t, out float3 b)
{
    float3 helper = abs(n.y) < 0.95 ? float3(0, 1, 0) : float3(1, 0, 0);
    t = normalize(cross(helper, n));
    b = cross(n, t);
}

float3 CosineSample(float3 n, float2 u)
{
    float3 t, b;
    Basis(n, t, b);
    float r = sqrt(u.x);
    float phi = 6.2831853 * u.y;
    return normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(0.0, 1.0 - u.x)));
}

float3 ConeSample(float3 axis, float radius, float2 u)
{
    float3 t, b;
    Basis(axis, t, b);
    float r = radius * sqrt(u.x);
    float phi = 6.2831853 * u.y;
    return normalize(axis + t * (r * cos(phi)) + b * (r * sin(phi)));
}

// Ceu visto por um raio que escapou. Normalizado para que uma face aberta, virada
// para cima, receba em media a mesma luz ambiente do terreno sem raios.
float3 SkyRadiance(float3 dir)
{
    float lift = dir.y >= 0 ? 0.55 + 0.7 * dir.y : lerp(0.3, 0.55, 1.0 + dir.y);
    return _Sky.rgb * lift;
}

#endif
