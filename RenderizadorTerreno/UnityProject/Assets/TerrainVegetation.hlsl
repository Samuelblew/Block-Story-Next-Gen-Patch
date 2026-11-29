#ifndef BLOCKSTORY_VEGETATION
#define BLOCKSTORY_VEGETATION

float _Cutoff, _WindStrength, _WindSpeed, _SwayHorizontal, _SwayVertical;
#if defined(BS_CROSS)
float _InteractiveGrass;
#define BS_WIND_ENABLED _InteractiveGrass
#else
float _InteractiveLeaves;
#define BS_WIND_ENABLED _InteractiveLeaves
#endif
float4 _WindDirection;
#include "Trample.hlsl"

float3 WindPosition(float3 positionOS, float2 sway, float anchor);

float3 VegetationPosition(float3 positionOS, float2 sway, float anchor)
{
    positionOS = WindPosition(positionOS, sway, anchor);
    #if defined(BS_CROSS)
    // Pisada: a ponta (anchor 1) tomba para longe dos pes; a base fica.
    if (anchor > 0.001)
    {
        float3 world = mul(unity_ObjectToWorld, float4(positionOS, 1)).xyz;
        float3 root = float3(world.x, world.y - anchor, world.z);
        float3 offset = TrampleOffset(root, anchor);
        positionOS += mul((float3x3)unity_WorldToObject, offset);
    }
    #endif
    return positionOS;
}

float3 WindPosition(float3 positionOS, float2 sway, float anchor)
{
    if (BS_WIND_ENABLED < 0.5 || sway.x < 0.5)
        return positionOS;
    float3 world = mul(unity_ObjectToWorld, float4(positionOS, 1)).xyz;
    // Valores do jogo podem chegar zerados (material sem a propriedade, vento
    // calmo): um minimo de balanco, como no shader original.
    float speed = _WindSpeed > 0.01 ? _WindSpeed : 3.5;
    float strength = max(_WindStrength, 0.35);
    float swayH = _SwayHorizontal > 0.0 ? _SwayHorizontal : 0.03;
    float swayV = _SwayVertical > 0.0 ? _SwayVertical : 0.03;
    float2 dir = dot(_WindDirection.xz, _WindDirection.xz) > 1e-4 ? _WindDirection.xz : float2(0.8, 0.6);
    float phase = _Time.y * speed + dot(world.xz, float2(0.35, 0.27));
    float motion = sin(phase) * sway.y * anchor * strength;
    positionOS.xz += dir * (motion * swayH);
    positionOS.y += motion * swayV;
    return positionOS;
}

#endif


