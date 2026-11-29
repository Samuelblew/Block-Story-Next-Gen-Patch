#ifndef BLOCKSTORY_MODEL
#define BLOCKSTORY_MODEL

#include "UnityCG.cginc"
#include "Lighting.cginc"
#include "AutoLight.cginc"
#include "BlockStoryLight.hlsl"

Texture2D _MainTex;
SamplerState sampler_MainTex;
float4 _MainTex_ST;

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
};

ModelVaryings ModelVert(ModelAttributes v)
{
    ModelVaryings o;
    UNITY_INITIALIZE_OUTPUT(ModelVaryings, o);
    o.pos = UnityObjectToClipPos(v.vertex);
    o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.uv = v.uv * _MainTex_ST.xy + _MainTex_ST.zw;
    o.normal = UnityObjectToWorldNormal(v.normal);
    o.tint = max(v.color.rgb, 0.04);
    TRANSFER_VERTEX_TO_FRAGMENT(o);
    return o;
}

fixed4 ModelFrag(ModelVaryings i) : SV_Target
{
    half4 sample = _MainTex.Sample(sampler_MainTex, i.uv);
#if defined(BS_MODEL_TRANSPARENT)
    clip(sample.a - 0.02h);
#endif
    half3 normal = SafeDirection(i.normal);
    half3 albedo = sample.rgb * i.tint;
    half3 color = albedo * max(SkyAmbient(1), 0.08h);
    UNITY_LIGHT_ATTENUATION(mapShadow, i, i.world);
    half3 direction = SafeDirection(UnityWorldSpaceLightDir(i.world));
    half facing = saturate(dot(normal, direction));
    half visibility = SunVisibility(i.world, normal, direction, i.pos.xy, mapShadow, 1);
    half3 sun = SunColor(direction, _LightColor0.rgb);
    color += albedo * sun * facing * 0.64h * visibility;
    color = Finish(color);
#if defined(BS_MODEL_TRANSPARENT)
    return half4(color, sample.a);
#else
    return half4(color, 1);
#endif
}

#endif
