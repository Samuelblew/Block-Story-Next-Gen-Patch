#ifndef BLOCKSTORY_TERRAIN
#define BLOCKSTORY_TERRAIN

#include "UnityCG.cginc"
#include "Lighting.cginc"
#include "AutoLight.cginc"
#include "BlockStoryAtlas.hlsl"
#include "BlockStoryWind.hlsl"
#include "BlockStoryLight.hlsl"

Texture2D _MainTex, _NormalAtlas, _SpecAtlas;
SamplerState sampler_MainTex, sampler_NormalAtlas, sampler_SpecAtlas;
float4 _MainTex_ST;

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
#if defined(BS_CROSS)
    o.tile = 0;
    o.faceUV = v.uv;
    o.tint = DecodeTint(v.texcoord1.x);
#else
    o.tile = TileOrigin(v.uv.y, _MainTex_ST);
    o.faceUV = FaceCoordinates(originalVertex.xyz, normal);
    o.tint = DecodeTint(v.uv.x);
#endif
    o.baked = frac(v.color * 4.0);
    TRANSFER_VERTEX_TO_FRAGMENT(o);
    return o;
}

void Surface(Varyings i, out half3 albedo, out half3 normal, out half smoothness, out half opacity)
{
    float2 dx = clamp(ddx(i.faceUV), -0.5, 0.5) * _MainTex_ST.xy;
    float2 dy = clamp(ddy(i.faceUV), -0.5, 0.5) * _MainTex_ST.xy;
    float2 uv = i.tile + frac(i.faceUV) * _MainTex_ST.xy;
#if defined(BS_CROSS)
    uv = i.faceUV * _MainTex_ST.xy + _MainTex_ST.zw;
#endif
    half4 color = _MainTex.SampleGrad(sampler_MainTex, uv, dx, dy);
#if defined(BS_CUTOUT) || defined(BS_CROSS)
    clip(color.a - _Cutoff);
#endif
    albedo = color.rgb * i.tint;
    opacity = color.a;
#if defined(BS_CROSS)
    normal = SafeDirection(cross(ddx(i.world), ddy(i.world)));
    smoothness = 0;
#else
    half4 packed = _NormalAtlas.SampleGrad(sampler_NormalAtlas, uv, dx, dy);
    half2 xy = half2(packed.r * packed.a, packed.g) * 2 - 1;
    half3 geometric = SafeDirection(i.normal);
    half3 tangent = SafeDirection(i.tangent);
    normal = SafeDirection(xy.x * tangent + xy.y * cross(tangent, geometric) + sqrt(saturate(1 - dot(xy, xy))) * geometric);
    smoothness = _SpecAtlas.SampleGrad(sampler_SpecAtlas, uv, dx, dy).a;
#endif
}

fixed4 FragBase(Varyings i) : SV_Target
{
    half3 albedo, normal;
    half smoothness, opacity;
    Surface(i, albedo, normal, smoothness, opacity);
    half skyAccess = saturate(i.baked.a);
    half3 color = albedo * max(i.baked.rgb + SkyAmbient(skyAccess), 0.025h);

#if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    half3 direction = SafeDirection(UnityWorldSpaceLightDir(i.world));
    UNITY_LIGHT_ATTENUATION(mapShadow, i, i.world);
    half3 geometric = SafeDirection(i.normal);
#if defined(BS_CROSS)
    half facing = abs(dot(normal, direction));
#else
    half facing = saturate(dot(SafeDirection(lerp(geometric, normal, 0.38h)), direction));
#endif
    half visibility = SunVisibility(i.world, geometric, direction, i.pos.xy, mapShadow, skyAccess);
    half3 sun = SunColor(direction, _LightColor0.rgb);
    half3 view = SafeDirection(_WorldSpaceCameraPos - i.world);
    half highlight = pow(saturate(dot(normal, SafeDirection(direction + view))), lerp(8.0h, 70.0h, smoothness));
    color += albedo * sun * facing * 0.64h * visibility;
    color += sun * highlight * facing * smoothness * 0.16h * visibility;
#endif

    color = Finish(color);
#if defined(BS_GLASS)
    half3 toEye = SafeDirection(_WorldSpaceCameraPos - i.world);
    half3 face = SafeDirection(i.normal);
    if (dot(face, toEye) < 0)
        face = -face;
    half3 reflected = reflect(-toEye, face);
    half3 glassSky = lerp(half3(0.55h, 0.62h, 0.68h), half3(0.32h, 0.55h, 0.82h), saturate(reflected.y));
    half fresnel = lerp(0.18h, 0.72h, pow(1.0h - saturate(dot(face, toEye)), 2.5h));
    color = lerp(color, glassSky * max(skyAccess, 0.35h), fresnel);
    opacity = max(opacity, fresnel);
    return half4(color, opacity);
#else
    return half4(color, 1);
#endif
}

fixed4 FragAdd(Varyings i) : SV_Target
{
#if defined(DIRECTIONAL) || defined(DIRECTIONAL_COOKIE)
    return 0;
#else
    half3 albedo, normal;
    half smoothness, opacity;
    Surface(i, albedo, normal, smoothness, opacity);
    UNITY_LIGHT_ATTENUATION(attenuation, i, i.world);
    half3 direction = SafeDirection(UnityWorldSpaceLightDir(i.world));
    half diffuse = saturate(dot(normal, direction));
    half3 color = _LightColor0.rgb * attenuation * diffuse * albedo;
    color = color / (1.0h + color);
#if defined(BS_GLASS)
    color *= opacity;
#endif
    return half4(color, 0);
#endif
}

#endif
