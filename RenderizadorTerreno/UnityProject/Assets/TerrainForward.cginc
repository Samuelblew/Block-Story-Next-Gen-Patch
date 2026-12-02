#include "UnityCG.cginc"
#include "Lighting.cginc"
#include "AutoLight.cginc"
#include "TerrainAtlas.hlsl"
#include "TerrainBounce.cginc"
#include "TerrainLight.cginc"
#include "MeshQuery.hlsl"
#include "ScreenLight.cginc"
#include "CloudCommon.hlsl"
float4 _BSWetness;   // x molhado 0..1, y tempo, z intensidade da chuva agora
float4 _BSLayerSky;  // x ceu do ar aberto da camada /16 (lua 4/16), y brilho do ceu (0..1)
#if defined(BS_CUTOUT)
#include "TerrainVegetation.hlsl"
#endif

Texture2D _MainTex;
Texture2D _NormalAtlas;
Texture2D _SpecAtlas;
SamplerState sampler_MainTex;
SamplerState sampler_NormalAtlas;
SamplerState sampler_SpecAtlas;
#if defined(BS_GLASS)
float _BSRenderingReflection;
#endif
float4 _MainTex_ST, _SunLight, _ThunderColor, _BSTestTorch;

float3 SafeTerrainNormal(float3 direction)
{
    float squareLength = dot(direction, direction);
    return squareLength > 1e-12 && squareLength < 1e20
        ? direction * rsqrt(squareLength) : float3(0, 1, 0);
}

struct Attributes
{
    float4 vertex : POSITION;
    float2 uv : TEXCOORD0;
    float2 texcoord1 : TEXCOORD1;
    float2 sway : TEXCOORD2;
    float4 color : COLOR;
};

struct Varyings
{
    float4 pos : SV_POSITION;
    float3 world : TEXCOORD0;
    float2 tile : TEXCOORD1;
    float2 faceUV : TEXCOORD2;
    float3 normal : TEXCOORD3;
    float3 tangent : TEXCOORD4;
    float4 baked : TEXCOORD5;
    float3 tint : COLOR;
    float tileId : TEXCOORD8;
    LIGHTING_COORDS(6, 7)
};

Varyings Vert(Attributes v)
{
    Varyings o;
    UNITY_INITIALIZE_OUTPUT(Varyings, o);
    float3 normal = FaceNormal(v.color);
    float4 originalVertex = v.vertex;
    #if defined(BS_CROSS)
    v.vertex.xyz = VegetationPosition(v.vertex.xyz, v.sway, v.texcoord1.y);
    #elif defined(BS_CUTOUT)
    v.vertex.xyz = VegetationPosition(v.vertex.xyz, v.sway, 1.0);
    #endif
    o.pos = UnityObjectToClipPos(v.vertex);
    o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.normal = UnityObjectToWorldNormal(normal);
    o.tangent = UnityObjectToWorldDir(float3(normal.y - normal.z, 0, normal.x));
    o.tileId = v.uv.y;
    #if defined(BS_CROSS)
    o.tile = 0;
    o.faceUV = v.uv;
    o.tint = DecodeTint(v.texcoord1.x);
    #else
    o.tile = TileOrigin(v.uv.y, _MainTex_ST);
    o.faceUV = v.uv.x < 0.0 ? v.texcoord1 : FaceCoordinates(originalVertex.xyz, normal);
    o.tint = v.uv.x < 0.0 ? 1.0 : DecodeTint(v.uv.x);
    #endif
    o.baked = frac(v.color * 4.0);
    TRANSFER_VERTEX_TO_FRAGMENT(o);
    return o;
}

void Surface(Varyings i, out half3 albedo, out half3 normal, out half3 specular, out half smoothness, out half opacity)
{
    float2 dx = clamp(ddx(i.faceUV), -0.5, 0.5) * _MainTex_ST.xy;
    float2 dy = clamp(ddy(i.faceUV), -0.5, 0.5) * _MainTex_ST.xy;
    float2 uv = i.tile + frac(i.faceUV) * _MainTex_ST.xy;
    #if defined(BS_CROSS)
    uv = i.faceUV * _MainTex_ST.xy + _MainTex_ST.zw;
    #endif
    half4 color = _MainTex.SampleGrad(sampler_MainTex, uv, dx, dy);
    #if defined(BS_CUTOUT)
    clip(color.a - _Cutoff);
    #endif
    albedo = color.rgb * i.tint;
    opacity = color.a;
    #if defined(BS_CROSS)
    normal = SafeTerrainNormal(cross(ddx(i.world), ddy(i.world)));
    specular = 0;
    smoothness = 0;
    #else
    half4 packed = _NormalAtlas.SampleGrad(sampler_NormalAtlas, uv, dx, dy);
    half2 xy = half2(packed.r * packed.a, packed.g) * 2 - 1;
    half3 n = SafeTerrainNormal(i.normal);
    half3 t = SafeTerrainNormal(i.tangent);
    normal = SafeTerrainNormal(xy.x * t + xy.y * cross(t, n) + sqrt(saturate(1 - dot(xy, xy))) * n);
    half4 spec = _SpecAtlas.SampleGrad(sampler_SpecAtlas, uv, dx, dy);
    specular = spec.rgb;
    smoothness = spec.a;
    #endif
}

half SurfaceRoughness(half3 geometric, half3 mapped, half3 albedo, half3 specular, half smoothness)
{
    half bump = 1.0h - saturate(dot(SafeTerrainNormal(geometric), SafeTerrainNormal(mapped)));
    half grain = saturate(dot(abs(ddx(albedo)) + abs(ddy(albedo)), 1.0h) * 5.0h);
    half roughness = lerp(0.74h, 0.93h, saturate(grain * 0.65h + bump * 1.4h));
    half atlas = max(smoothness, max(specular.r, max(specular.g, specular.b)));
    if (atlas > 0.04h)
        roughness = lerp(roughness, saturate(1.0h - smoothness), 0.8h);
    return saturate(roughness);
}

fixed4 FragBase(Varyings i) : SV_Target
{
    half3 albedo, normal, specular;
    half smoothness, opacity;
    Surface(i, albedo, normal, specular, smoothness, opacity);
    // Chuva: o que ve o ceu escurece e brilha; no chao plano surgem pocas que
    // crescem com o tempo de chuva (_BSWetness.x, 0..1, sobe e seca devagar).
    half wet = (half)saturate(_BSWetness.x) * smoothstep(0.35h, 0.8h, (half)saturate(i.baked.a));
    half puddle = 0;
    #if !defined(BS_CROSS) && !defined(BS_GLASS) && !defined(BS_CUTOUT)
    if (wet > 0.001h && i.normal.y > 0.9)
    {
        float2 pxz = i.world.xz;
        float pn = CloudValue2(pxz * 0.16) * 0.65 + CloudValue2(pxz * 0.55 + 7.3) * 0.35;
        float level = 1.0 - wet * 0.62;
        puddle = (half)smoothstep(level, level + 0.06, pn);
        if (puddle > 0.001h)
        {
            // Aneis das gotas: uma gota por celula de 0,6 bloco, em ciclos.
            float2 cell = floor(pxz / 0.6);
            float2 fracp = frac(pxz / 0.6) - 0.5;
            float seed = CloudHash2(cell);
            float phase = frac(_BSWetness.y * 1.4 + seed);
            float2 centre = (float2(CloudHash2(cell + 3.1), CloudHash2(cell + 5.7)) - 0.5) * 0.5;
            float r = length(fracp - centre);
            float ring = sin((r - phase * 0.45) * 60.0) * saturate(1.0 - abs(r - phase * 0.45) * 14.0) * (1.0 - phase);
            float2 slope = (r > 1e-3 ? (fracp - centre) / r : 0) * ring * 0.18 * _BSWetness.z;
            half3 flat = SafeTerrainNormal(i.normal);
            normal = SafeTerrainNormal(lerp(normal, flat + half3(slope.x, 0, slope.y), puddle));
        }
    }
    #endif
    // Molhado escurece (agua nos poros); a poca escurece mais.
    albedo *= lerp(1.0h, 0.6h, wet * 0.8h + puddle * 0.2h);
    // Passe de luz de tela: com raios, luz indireta e sombra tracadas; no raster,
    // oclusao de ambiente e sombra de contato. Peso zero fora do alcance ou quando
    // o pixel nao e desta camera, e o shader cai no caminho antigo.
    float4 screen;
    float screenWeight = ScreenLightAtN(i.world, i.normal, screen);
    #if defined(BS_GLASS)
    // O passe de tela nao ve o vidro (so a profundidade do que esta atras): a luz
    // dele seria a da superficie de tras. Vidro usa a luz normal.
    screenWeight = 0;
    #endif
    int screenMode = ScreenLightMode();
    half rayWeight = screenMode == BS_SCREEN_RAYS ? (half)screenWeight : 0.0h;
    half rasterWeight = screenMode == BS_SCREEN_RASTER ? (half)screenWeight : 0.0h;
    half skyAccess = saturate(i.baked.a);
    half night = saturate(-_BSSkyLight.w);
    half lowSun = saturate(_BSSkyLight.w) * (1.0h - smoothstep(0.08h, 0.62h, _BSSkyLight.y));
    half3 skyTint = lerp(half3(0.48h, 0.55h, 0.66h), half3(0.56h, 0.51h, 0.58h), lowSun);
    skyTint = lerp(skyTint, half3(0.34h, 0.50h, 0.73h), night);
    half3 ambientSky = skyAccess * max(_SunLight.rgb, 0) * skyTint * 1.3h;
    #if !defined(BS_CUTOUT)
    if (rayWeight < 0.999h)
    {
        float3 aoTint = 1;
        float ao = MeshAmbient(i.world, i.normal, i.pos.xy, aoTint);
        if (ao >= 0)
        {
            ambientSky *= lerp(0.62h, 1.0h, (half)ao);
            ambientSky = lerp(ambientSky, ambientSky * max((half3)aoTint, 0.2h), (1.0h - (half)ao) * 0.55h);
        }
    }
    #endif
    ambientSky *= lerp(1.0h, (half)screen.r, rasterWeight);
    // A luz indireta tracada ja inclui o ceu ocluido e o rebote colorido.
    ambientSky = lerp(ambientSky, (half3)max(screen.rgb, 0), rayWeight);
    half3 result = albedo * max(BakedLocalLight(i.world, i.baked.rgb) + ambientSky, 0.025h);
    half occlusion;
    #if defined(BS_CROSS)
    result += albedo * DiffuseBounce(i.world, half3(0, 1, 0), occlusion) * (1.0h - rayWeight);
    #else
    half3 bounce = DiffuseBounce(i.world, SafeTerrainNormal(i.normal), occlusion);
    #if !defined(BS_GLASS)
    result += albedo * bounce * (1.0h - rayWeight);
    #endif
    #endif
    occlusion = lerp(occlusion, 1.0h, rayWeight);

    #if defined(BS_CROSS)
    half roughness = 0.94h;
    #else
    float profileStrength, profileRough;
    BlockReflection(i.tileId,
        #if defined(BS_GLASS)
        true
        #else
        false
        #endif
        , profileStrength, profileRough);
    half roughness = SurfaceRoughness(i.normal, normal, albedo, specular, smoothness);
    if (profileStrength > 0.04)
        roughness = (half)profileRough;
    else
        roughness = max(roughness, 0.62h);
    #endif
    roughness = lerp(roughness, min(roughness, 0.42h), wet);
    roughness = lerp(roughness, 0.04h, puddle);
    half gloss = 1.0h - roughness;

    #if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    half3 direction = SafeTerrainNormal(UnityWorldSpaceLightDir(i.world));
    UNITY_LIGHT_ATTENUATION(attenuation, i, i.world);
    float3 sunBounce = 0;
    float meshSun = -1;
    if (rayWeight < 0.999h)
    {
        #if defined(BS_CROSS)
        meshSun = attenuation <= 0.02h ? 0.0 : MeshSun(i.world, i.normal, direction, i.pos.xy, sunBounce);
        #else
        meshSun = attenuation <= 0.02h || dot(SafeTerrainNormal(i.normal), direction) <= 0.02h
            ? 0.0 : MeshSun(i.world, i.normal, direction, i.pos.xy, sunBounce);
        #endif
    }
    if (meshSun >= 0)
        attenuation = min(attenuation, (half)meshSun);
    // Raios: sombra suave tracada ate o alcance dos raios (o mapa so vai a 64).
    attenuation = lerp(attenuation, (half)screen.a, rayWeight);
    // Raster: sombra de contato soma ao mapa de sombra.
    attenuation = min(attenuation, lerp(1.0h, (half)screen.a, rasterWeight));
    // Attenuation belongs to Unity's current main light. Use it only when that
    // light matches the selected sun or moon for this frame.
    half keyMatch = smoothstep(0.985h, 0.998h, dot(direction, _BSSkyLight.xyz));
    half directStrength = saturate(abs(_BSSkyLight.w)) * keyMatch;
    half3 sunColor = TerrainKeyColor(direction, _LightColor0.rgb);

    // Luz do sol espalhada pela atmosfera (e devolvida pelo chao): chega de todas
    // as direcoes a tudo que ve o ceu, com a cor do sol. Sem ela a sombra fica so
    // com o azul fraco do ceu e o sol parece um holofote.
    {
        half3 n = SafeTerrainNormal(i.normal);
        half wrap = 0.62h + 0.38h * saturate(n.y * 0.5h + 0.5h)
            + 0.18h * saturate(dot(n.xz, -direction.xz));   // lado oposto ao sol
        result += albedo * sunColor * directStrength * skyAccess * wrap * 0.17h
            * lerp(1.0h, (half)screen.r, rasterWeight);
    }

    #if defined(BS_CROSS)
    half facing = abs(dot(normal, direction));
    #else
    half3 surfaceNormal = SafeTerrainNormal(lerp(i.normal, normal, 0.85h));
    half facing = saturate(dot(surfaceNormal, direction));
    #endif

    float eyeDepth = -UnityWorldToViewPos(i.world).z;
    float shadowRange = min(_BSSunShadowRange, _ProjectionParams.z);
    half farFade = shadowRange > 0.0 ? smoothstep(shadowRange * 0.97, shadowRange, eyeDepth) : 0.0h;
    farFade *= 1.0h - rayWeight;
    // Abertura para o ceu relativa ao ar aberto da camada: na lua o ar aberto grava
    // ceu 4, e ali o sol chega inteiro (o sqrt(acesso) e para caverna, nao para a lua).
    half openness = _BSLayerSky.x > 0.01 ? saturate(skyAccess / (half)_BSLayerSky.x) : skyAccess;
    half distantVisibility = lerp(0.24h, 1.0h, smoothstep(0.28h, 0.94h, openness));
    half visibility = lerp(attenuation, distantVisibility, farFade) * directStrength * sqrt(openness)
        * (half)CloudShadow(i.world, direction);
    half3 directDiffuse = albedo * sunColor * facing * 0.64h;
    half3 viewDir = SafeTerrainNormal(_WorldSpaceCameraPos - i.world);
    half3 halfDir = SafeTerrainNormal(direction + viewDir);
    half highlight = pow(saturate(dot(normal, halfDir)), lerp(6.0h, 56.0h, gloss));
    half specWeight = lerp(0.015h, 0.20h, gloss);
    half3 specColor = max(specular, albedo * 0.18h);
    half3 directSpecular = specColor * sunColor * highlight * facing * specWeight;
    result += (directDiffuse + directSpecular) * visibility;
    if (meshSun == 0)
        result += albedo * sunBounce * sunColor * 0.28h * (1.0h - rayWeight);
    #endif

    result *= ContactShade(occlusion);
    // Compress near-white highlights without separately clipping the color channels.
    half peak = max(result.r, max(result.g, result.b));
    half excess = max(peak - 0.78h, 0.0h);
    half compressed = min(peak, 0.78h) + excess / (1.0h + excess / 0.22h);
    result *= compressed / max(peak, 0.001h);
    #if defined(BS_MESH_RT) && !defined(BS_GLASS) && !defined(BS_CROSS) && !defined(BS_CUTOUT)
    // Superficies brilhantes (pedra polida, metais): reflexo tracado da cena, com a
    // mesma luz dela, pesado por Fresnel, rugosidade e forca do perfil do bloco.
    if (rayWeight > 0.01h && ((profileStrength > 0.15 && profileRough < 0.5 && _BSRtFeatures.y > 0.5) || puddle > 0.05h))
    {
        float3 toEyeGloss = SafeTerrainNormal(_WorldSpaceCameraPos - i.world);
        float3 glossNormal = SafeTerrainNormal(lerp(i.normal, normal, 0.5h));
        float3 glossRay = reflect(-toEyeGloss, glossNormal);
        half nightGloss = saturate(-_BSSkyLight.w);
        half liftGloss = saturate(glossRay.y);
        half3 glossSky = lerp(lerp(half3(0.58h, 0.62h, 0.66h), half3(0.30h, 0.50h, 0.78h), liftGloss),
            lerp(half3(0.04h, 0.05h, 0.08h), half3(0.26h, 0.36h, 0.58h), liftGloss), nightGloss) * skyAccess;
        float3 glossColor;
        float glossDistance;
        bool glossFoliage;
        if (MeshReflect(i.world, glossRay, glossSky, _BSSkyLight, i.pos.xy, glossColor, glossDistance, glossFoliage))
        {
            half fresnelGloss = 0.04h + 0.96h * pow(1.0h - saturate(dot(glossNormal, toEyeGloss)), 5.0h);
            half amount = saturate((half)profileStrength * (1.0h - (half)profileRough)) * lerp(0.35h, 1.0h, fresnelGloss);
            if (profileStrength <= 0.15 || profileRough >= 0.5)
                amount = 0;
            amount = max(amount, puddle * lerp(0.3h, 0.95h, fresnelGloss));
            result = lerp(result, (half3)max(glossColor, 0), amount * rayWeight);
        }
    }
    #endif
    #if !defined(BS_CROSS)
    #if defined(BS_GLASS)
    if (profileStrength < 0.2)
    #endif
    {
        half3 sheenNormal = SafeTerrainNormal(lerp(i.normal, normal, 0.85h));
        half3 toEye = SafeTerrainNormal(_WorldSpaceCameraPos - i.world);
        half facingEye = saturate(dot(sheenNormal, toEye));
        half grazing = pow(1.0h - facingEye, 5.0h);
        half3 reflectedRay = reflect(-toEye, sheenNormal);
        half lift = saturate(reflectedRay.y);
        half nightSky = saturate(-_BSSkyLight.w);
        half3 daySky = lerp(half3(0.58h, 0.62h, 0.66h), half3(0.30h, 0.50h, 0.78h), lift);
        half3 moonSky = lerp(half3(0.04h, 0.05h, 0.08h), half3(0.26h, 0.36h, 0.58h), lift);
        half3 skySheen = lerp(daySky, moonSky, nightSky);
        half weight = (0.006h + 0.030h * grazing) * gloss * skyAccess;
        weight *= lerp(0.28h, 1.0h, saturate(abs(_BSSkyLight.w)));
        result += skySheen * weight;
        // Poca sem raios (ou fora do alcance deles): reflete o ceu com Fresnel.
        if (puddle > 0.001h)
        {
            half fresnelPuddle = 0.04h + 0.96h * pow(1.0h - facingEye, 5.0h);
            half brightness = lerp(0.3h, 1.0h, saturate(abs(_BSSkyLight.w)));
            half3 puddleSky = skySheen * brightness * skyAccess;
            result = lerp(result, puddleSky, puddle * lerp(0.25h, 0.9h, fresnelPuddle) * (1.0h - rayWeight));
        }
    }
    #endif
    // Depuracao do passe de tela (F6): 1 validade (verde usa, vermelho rejeita),
    // 2 luz do passe (indireta ou AO), 3 sombra do passe.
    if (_BSRtParams.w > 0.5)
    {
        int debugView = (int)(_BSRtParams.w + 0.5);
        if (debugView == 1)
            return half4(screenWeight > 0 ? half3(0.1h, screenWeight, 0.1h) : half3(0.9h, 0.1h, 0.1h), 1);
        if (debugView == 2)
            return half4(screenWeight > 0 ? (half3)screen.rgb : half3(0.5h, 0, 0.5h), 1);
        return half4(screenWeight > 0 ? (half3)screen.aaa : half3(0.5h, 0, 0.5h), 1);
    }
    #if defined(BS_GLASS)
    if (_BSRenderingReflection > 0.5)
        return half4(lerp(result, _ThunderColor.rgb, _ThunderColor.a), opacity);
    float3 toEye = SafeTerrainNormal(_WorldSpaceCameraPos - i.world);
    half atlasMask = max(specular.r, max(specular.g, specular.b));
    if (atlasMask > 0.04h && smoothness > 0.2h)
        profileRough *= lerp(1.0, 0.6, smoothness);
    // So o painel de vidro (pixel semitransparente na textura) se comporta como vidro.
    // Frame de madeira/ferro e barras sao opacos (alfa ~1) e os vaos entre barras sao
    // vazios (alfa ~0): esses ficam como a textura manda, sem reflexo nem opacidade
    // minima. Antes o bloco inteiro refletia e o vao das barras virava vidro cinza.
    // (Atlas textures_tr: vidro claro alfa ~0,30, janela ~0,31 no vidro e 1 na moldura,
    // vidros coloridos ~0,80. A moldura e as barras sao 1; os vaos, 0.)
    half pane = smoothstep(0.02h, 0.12h, opacity) * (1.0h - smoothstep(0.93h, 0.99h, opacity));
    float response = profileStrength * (1.0 - profileRough) * pane;
    if (profileStrength > 0.5h)
        opacity = lerp(opacity, max(opacity, 0.5h), pane);
    else if (profileStrength > 0.04h)
        opacity = lerp(opacity, max(opacity, 0.28h), pane);
    float3 face = SafeTerrainNormal(lerp(i.normal, normal, 0.85h));
    if (dot(face, toEye) < 0)
        face = -face;
    float3 reflectedRay = reflect(-toEye, face);
    half nightSky = saturate(-_BSSkyLight.w);
    half3 dayGlass = lerp(half3(0.55h, 0.62h, 0.68h), half3(0.32h, 0.55h, 0.82h), saturate(reflectedRay.y));
    half3 moonGlass = lerp(half3(0.08h, 0.10h, 0.16h), half3(0.42h, 0.55h, 0.82h), saturate(reflectedRay.y));
    half3 glassSky = lerp(dayGlass, moonGlass, nightSky);
    float3 reflectedColor;
    float reflectedDistance;
    bool reflectedFoliage;
    if (response > 0.03 && MeshReflectPixel(i.world, reflectedRay, glassSky, _BSSkyLight, reflectedColor, reflectedDistance, reflectedFoliage))
    {
        // Reflexo do vidro: visivel de frente (~18% no vidro claro) e quase espelho de
        // raspao. (58-90% sempre parecia espelho; o Fresnel fisico puro, 4%, sumia.)
        // Vidro claro e janela (perfil 0,78): ~18% de frente, quase espelho de raspao.
        // Gelo (perfil 0,72) e vidros coloridos ficam com a curva original (a nova
        // deixava o gelo quase sem reflexo).
        half facingCurve = pow(1.0h - saturate(dot(face, toEye)), 2.5h);
        half fresnel;
        if (profileStrength > 0.75h)
            fresnel = lerp(0.18h, 0.9h, pow(1.0h - saturate(dot(face, toEye)), 3.0h));
        else if (profileStrength > 0.65h)
            fresnel = lerp(0.58h, 0.9h, facingCurve);
        else
            fresnel = lerp((half)response * 0.45h, (half)response, facingCurve);
        fresnel *= pane;
        result = lerp(result, reflectedColor, fresnel);
        opacity = max(opacity, fresnel * (profileStrength > 0.6 ? 1.0h : 0.35h));
    }
    return half4(lerp(result, _ThunderColor.rgb, _ThunderColor.a), opacity);
    #else
    return half4(lerp(result, _ThunderColor.rgb, _ThunderColor.a), 1);
    #endif
}

fixed4 FragAdd(Varyings i) : SV_Target
{
    // Celestial lighting is resolved with its shadow map in ForwardBase.
    #if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    return 0;
    #endif
    half3 albedo, normal, specular;
    half smoothness, opacity;
    Surface(i, albedo, normal, specular, smoothness, opacity);
    half3 direction = SafeTerrainNormal(UnityWorldSpaceLightDir(i.world));
    half3 view = SafeTerrainNormal(_WorldSpaceCameraPos - i.world);
    #if defined(BS_CROSS)
    half diffuse = abs(dot(normal, direction));
    #else
    half diffuse = saturate(dot(SafeTerrainNormal(lerp(i.normal, normal, 0.85h)), direction));
    #endif
    half pointRough = SurfaceRoughness(i.normal, normal, albedo, specular, smoothness);
    #if defined(BS_CROSS)
    pointRough = 0.94h;
    #else
    pointRough = max(pointRough, 0.62h);
    #endif
    half highlight = pow(saturate(dot(normal, SafeTerrainNormal(direction + view))), lerp(6.0h, 56.0h, 1.0h - pointRough));
    UNITY_LIGHT_ATTENUATION(attenuation, i, i.world);
    #if defined(POINT) || defined(SPOT)
    {
        float3 towardLight = _WorldSpaceLightPos0.xyz - i.world;
        float lightDistance = length(towardLight);
        float lightRay = attenuation <= 0.03h ? -1.0
            : MeshBlocks(i.world, i.normal, towardLight / max(lightDistance, 0.001), lightDistance);
        if (lightRay < 0)
            lightRay = BSTraceLight(i.world, i.normal, towardLight / max(lightDistance, 0.001), lightDistance);
        if (lightRay >= 0)
            attenuation *= (half)lightRay;
    }
    #endif
    half lightStrength = attenuation;
    #if defined(POINT)
    if (_BSTestTorch.w > 0 && distance(_WorldSpaceLightPos0.xyz, _BSTestTorch.xyz) < 0.05)
    {
        float radiusFraction = distance(i.world, _BSTestTorch.xyz) / _BSTestTorch.w;
        half radial = 1.0h - smoothstep(0.12, 1.0, radiusFraction);
        lightStrength = radial * radial * UNITY_SHADOW_ATTENUATION(i, i.world);
    }
    #endif
    half3 bakedLight = max(BakedLocalLight(i.world, i.baked.rgb) + i.baked.a * _SunLight.rgb, 0.025h);
    half3 headroom = saturate(1.0h - albedo * bakedLight);
    half3 local = _LightColor0.rgb * lightStrength * diffuse;
    half3 response = local / (1.0h + local);
    half3 contribution = response * headroom * (albedo + 0.18h * highlight * specular);
    #if defined(BS_GLASS)
    contribution *= opacity;
    #endif
    return half4(contribution, 0);
}

















