#ifndef BLOCKSTORY_LIGHT
#define BLOCKSTORY_LIGHT

#include "BlockStoryRay.hlsl"

float4 _BSSkyLight, _SunLight, _ThunderColor;
float _BSSunIntensity, _BSSunShadowRange;

float3 SafeDirection(float3 direction)
{
    float squareLength = dot(direction, direction);
    return squareLength > 1e-12 && squareLength < 1e20
        ? direction * rsqrt(squareLength) : float3(0, 1, 0);
}

half3 SkyAmbient(half skyAccess)
{
    half night = saturate(-_BSSkyLight.w);
    half lowSun = saturate(_BSSkyLight.w) * (1.0h - smoothstep(0.08h, 0.62h, _BSSkyLight.y));
    half3 tint = lerp(half3(0.48h, 0.55h, 0.66h), half3(0.56h, 0.51h, 0.58h), lowSun);
    tint = lerp(tint, half3(0.34h, 0.50h, 0.73h), night);
    return skyAccess * max(_SunLight.rgb, 0) * tint;
}

half3 SunColor(half3 direction, half3 lightColor)
{
    half elevation = saturate(direction.y);
    half daylight = smoothstep(0.08h, 0.72h, elevation);
    half3 temperature = lerp(half3(1.18h, 0.69h, 0.41h), half3(1.05h, 0.98h, 0.89h), daylight);
    half3 sun = max(lightColor, 0) * temperature * 1.42h * _BSSunIntensity;
    if (_BSSkyLight.w < 0.0h)
    {
        half3 moon = max(lightColor, half3(0.18h, 0.23h, 0.34h));
        sun = moon * half3(0.56h, 0.79h, 1.06h) * _BSSunIntensity;
    }
    return sun;
}

half SunVisibility(float3 world, float3 geometricNormal, float3 lightDir, float2 pixel, half mapShadow, half skyAccess)
{
    half ray = 1;
    if (mapShadow > 0.02h && dot(geometricNormal, lightDir) > 0.02h)
        ray = (half)SunRayShared(world, geometricNormal, lightDir, pixel);
    half occlusion = min(mapShadow, ray);
    float range = max(_BSSunShadowRange, 1);
    float depth = -UnityWorldToViewPos(world).z;
    half farFade = smoothstep(range * 0.97, range, depth);
    half distant = lerp(0.24h, 1.0h, smoothstep(0.28h, 0.94h, skyAccess));
    half keyMatch = smoothstep(0.985h, 0.998h, dot(lightDir, _BSSkyLight.xyz));
    half directStrength = saturate(abs(_BSSkyLight.w)) * keyMatch;
    return lerp(occlusion, distant, farFade) * directStrength * sqrt(max(skyAccess, 0.001h));
}

half3 Finish(half3 color)
{
    half peak = max(color.r, max(color.g, color.b));
    half excess = max(peak - 0.78h, 0.0h);
    half compressed = min(peak, 0.78h) + excess / (1.0h + excess / 0.22h);
    color *= compressed / max(peak, 0.001h);
    return lerp(color, _ThunderColor.rgb, _ThunderColor.a);
}

#endif
