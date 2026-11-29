#ifndef BLOCK_STORY_TERRAIN_LIGHT
#define BLOCK_STORY_TERRAIN_LIGHT

float4 _BSSkyLight;
float _BSSunShadowRange;
float4 _BSWorldEmitters[8];
float4 _BSEmitterWeightsA;
float4 _BSEmitterWeightsB;
float4 _BSExtraDirect[2];

half DirectReach(float4 emitter, half weight, float3 position)
{
    if (emitter.w <= 0.05 || weight <= 0.001h)
        return 0;
    float reach = emitter.w;
    float distanceToLight = distance(position, emitter.xyz);
    return weight * (1.0h - smoothstep(reach * 0.78, reach, distanceToLight));
}

half3 BakedLocalLight(float3 position, half3 baked)
{
    half mask = 0;
    mask = max(mask, DirectReach(_BSWorldEmitters[0], _BSEmitterWeightsA.x, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[1], _BSEmitterWeightsA.y, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[2], _BSEmitterWeightsA.z, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[3], _BSEmitterWeightsA.w, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[4], _BSEmitterWeightsB.x, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[5], _BSEmitterWeightsB.y, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[6], _BSEmitterWeightsB.z, position));
    mask = max(mask, DirectReach(_BSWorldEmitters[7], _BSEmitterWeightsB.w, position));
    mask = max(mask, DirectReach(_BSExtraDirect[0], 1, position));
    mask = max(mask, DirectReach(_BSExtraDirect[1], 1, position));
    return baked * (1.0h - saturate(mask));
}

half3 TerrainKeyColor(half3 direction, half3 lightColor)
{
    half elevation = saturate(direction.y);
    half daylight = smoothstep(0.08h, 0.72h, elevation);
    half3 temperature = lerp(half3(1.18h, 0.69h, 0.41h), half3(1.05h, 0.98h, 0.89h), daylight);
    half3 sunColor = max(lightColor, 0) * temperature * 1.42h;
    if (_BSSkyLight.w < 0.0h)
    {
        half3 moonColor = max(lightColor, half3(0.18h, 0.23h, 0.34h));
        sunColor = moonColor * half3(0.56h, 0.79h, 1.06h);
    }
    return sunColor;
}

half ContactShade(half occlusion)
{
    // Page coverage used to darken a disk around the player as tiles baked in.
    return 1.0h;
}

#include "VoxelTrace.cginc"

#endif
