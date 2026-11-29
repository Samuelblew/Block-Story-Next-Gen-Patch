#ifndef BLOCKSTORY_WIND
#define BLOCKSTORY_WIND

float _Cutoff, _WindStrength, _WindSpeed, _SwayHorizontal, _SwayVertical, _BSWind;
float4 _WindDirection;

float3 VegetationPosition(float3 positionOS, float2 sway, float anchor)
{
    if (_BSWind < 0.5 || sway.x < 0.5)
        return positionOS;
    float3 world = mul(unity_ObjectToWorld, float4(positionOS, 1)).xyz;
    float phase = _Time.y * _WindSpeed + dot(world.xz, float2(0.35, 0.27));
    float motion = sin(phase) * sway.y * anchor * _WindStrength;
    positionOS.xz += _WindDirection.xz * (motion * _SwayHorizontal);
    positionOS.y += motion * _SwayVertical;
    return positionOS;
}

#endif
