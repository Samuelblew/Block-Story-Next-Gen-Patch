#include "UnityCG.cginc"
#include "Lighting.cginc"
#include "AutoLight.cginc"
#include "TerrainBounce.cginc"
#include "TerrainLight.cginc"
#include "MeshQuery.hlsl"
#include "ScreenLight.cginc"
#include "CloudCommon.hlsl"

Texture2D _MainTex;
SamplerState sampler_MainTex;
float4 _MainTex_ST;
#if defined(BS_MODEL_TRANSPARENT)
float _BSRenderingReflection;
#endif
float4 _ThunderColor;
#if defined(BS_CHARACTER)
// Personagens e mobs: cor do material em vez da cor por vertice, e o esmaecimento
// do jogo (alfa de _Color) vira pontilhado: continuam opacos na profundidade.
float4 _Color;
float _BSCutout;
float _Cutoff;
void CharacterClip(float2 pixel, half texAlpha)
{
    if (_BSCutout > 0.5)
        clip(texAlpha - max(_Cutoff, 0.05));
    float fade = saturate(_Color.a);
    if (fade < 0.999)
    {
        uint2 p = uint2(pixel) & 3u;
        const float bayer[16] = { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 };
        clip(fade - (bayer[p.y * 4 + p.x] + 0.5) / 16.0);
    }
}
#endif

float3 SafeModelNormal(float3 direction)
{
    float squareLength = dot(direction, direction);
    return squareLength > 1e-12 && squareLength < 1e20
        ? direction * rsqrt(squareLength) : float3(0, 1, 0);
}

struct ModelAttributes
{
    float4 vertex : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float4 color : COLOR;
};

struct ModelVaryings
{
    float4 pos : SV_POSITION;
    float3 world : TEXCOORD0;
    float2 uv : TEXCOORD1;
    float3 normal : TEXCOORD2;
    float3 tint : TEXCOORD3;
    LIGHTING_COORDS(4, 5)
    UNITY_FOG_COORDS(6)
};

ModelVaryings ModelVert(ModelAttributes v)
{
    ModelVaryings o;
    UNITY_INITIALIZE_OUTPUT(ModelVaryings, o);
    o.pos = UnityObjectToClipPos(v.vertex);
    o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.uv = TRANSFORM_TEX(v.uv, _MainTex);
    o.normal = UnityObjectToWorldNormal(v.normal);
    #if defined(BS_CHARACTER)
    o.tint = max(_Color.rgb, 0.04);
    #else
    o.tint = max(v.color.rgb, 0.04);
    #endif
    TRANSFER_VERTEX_TO_FRAGMENT(o);
    UNITY_TRANSFER_FOG(o, o.pos);
    return o;
}

fixed4 ModelFragBase(ModelVaryings i) : SV_Target
{
    half4 color = _MainTex.Sample(sampler_MainTex, i.uv);
    #if defined(BS_MODEL_TRANSPARENT)
    clip(color.a - 0.02h);
    #endif
    #if defined(BS_CHARACTER)
    CharacterClip(i.pos.xy, color.a);
    color.a = 1;
    #endif
    half3 normal = SafeModelNormal(i.normal);
    half3 albedo = color.rgb * i.tint;
    // Passe de luz de tela (raios ou raster), como no terreno.
    float4 screen;
    float screenWeight = ScreenLightAt(i.world, screen);
    int screenMode = ScreenLightMode();
    half rayWeight = screenMode == BS_SCREEN_RAYS ? (half)screenWeight : 0.0h;
    half rasterWeight = screenMode == BS_SCREEN_RASTER ? (half)screenWeight : 0.0h;
    half3 ambient = ShadeSH9(float4(normal, 1)) * albedo;
    if (rayWeight < 0.999h)
    {
        float3 aoTint = 1;
        float ao = MeshAmbient(i.world, i.normal, i.pos.xy, aoTint);
        if (ao >= 0)
        {
            ambient *= lerp(0.62h, 1.0h, (half)ao);
            ambient = lerp(ambient, ambient * max((half3)aoTint, 0.2h), (1.0h - (half)ao) * 0.45h);
        }
    }
    ambient *= lerp(1.0h, (half)screen.r, rasterWeight);
    ambient = lerp(ambient, albedo * (half3)max(screen.rgb, 0), rayWeight);
    half occlusion;
    half3 bounce = DiffuseBounce(i.world, normal, occlusion);
    half3 result = ambient + albedo * bounce * (1.0h - rayWeight);
    occlusion = lerp(occlusion, 1.0h, rayWeight);

    #if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    half3 direction = SafeModelNormal(UnityWorldSpaceLightDir(i.world));
    UNITY_LIGHT_ATTENUATION(attenuation, i, i.world);
    float3 sunBounce = 0;
    float meshSun = -1;
    if (rayWeight < 0.999h)
        meshSun = attenuation <= 0.02h || dot(normal, direction) <= 0.02h
            ? 0.0 : MeshSun(i.world, i.normal, direction, i.pos.xy, sunBounce);
    if (meshSun >= 0)
        attenuation = min(attenuation, (half)meshSun);
    attenuation = lerp(attenuation, (half)screen.a, rayWeight);
    attenuation = min(attenuation, lerp(1.0h, (half)screen.a, rasterWeight));
    half keyMatch = smoothstep(0.985h, 0.998h, dot(direction, _BSSkyLight.xyz));
    half directStrength = saturate(abs(_BSSkyLight.w)) * keyMatch;
    half facing = saturate(dot(normal, direction));
    float eyeDepth = -UnityWorldToViewPos(i.world).z;
    float shadowRange = min(_BSSunShadowRange, _ProjectionParams.z);
    half farFade = shadowRange > 0.0 ? smoothstep(shadowRange * 0.97, shadowRange, eyeDepth) : 0.0h;
    farFade *= 1.0h - rayWeight;
    half visibility = lerp(attenuation, 0.72h, farFade) * directStrength * (half)CloudShadow(i.world, direction);
    half3 sunColor = TerrainKeyColor(direction, _LightColor0.rgb);
    half3 viewDir = SafeModelNormal(_WorldSpaceCameraPos - i.world);
    half3 halfDir = SafeModelNormal(direction + viewDir);
    half highlight = pow(saturate(dot(normal, halfDir)), 28);
    result += albedo * sunColor * facing * visibility * 0.72h;
    // Luz do sol espalhada pela atmosfera (mesma do TerrainForward).
    result += albedo * sunColor * directStrength * (0.62h + 0.38h * saturate(normal.y * 0.5h + 0.5h)) * 0.17h;
    result += sunColor * highlight * facing * visibility * 0.06h;
    if (meshSun == 0)
        result += albedo * sunBounce * sunColor * 0.28h * (1.0h - rayWeight);
    #endif

    result *= ContactShade(occlusion);
    #if defined(BS_MODEL_TRANSPARENT)
    {
        float3 toEye = SafeModelNormal(_WorldSpaceCameraPos - i.world);
        float3 face = normal;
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
        if (_BSRenderingReflection < 0.5 && MeshReflect(i.world, reflectedRay, glassSky, _BSSkyLight, i.pos.xy, reflectedColor, reflectedDistance, reflectedFoliage))
        {
            half fresnel = lerp(0.64h, 0.94h, pow(1.0h - saturate(dot(face, toEye)), 2.5h));
            result = lerp(result, reflectedColor, fresnel);
            color.a = max(color.a, fresnel);
        }
    }
    #endif
    result = lerp(result, _ThunderColor.rgb, _ThunderColor.a);
    fixed4 output = fixed4(result, color.a);
    UNITY_APPLY_FOG(i.fogCoord, output);
    return output;
}

fixed4 ModelFragAdd(ModelVaryings i) : SV_Target
{
    #if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    return 0;
    #endif
    half4 color = _MainTex.Sample(sampler_MainTex, i.uv);
    #if defined(BS_CHARACTER)
    CharacterClip(i.pos.xy, color.a);
    #endif
    half3 normal = SafeModelNormal(i.normal);
    half3 albedo = color.rgb * i.tint;
    half3 direction = SafeModelNormal(UnityWorldSpaceLightDir(i.world));
    half diffuse = saturate(dot(normal, direction));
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
    half3 local = _LightColor0.rgb * attenuation * diffuse;
    half3 response = local / (1.0h + local);
    half3 contribution = response * albedo;
    #if defined(BS_MODEL_TRANSPARENT)
    contribution *= color.a;
    #endif
    return half4(contribution, 0);
}

