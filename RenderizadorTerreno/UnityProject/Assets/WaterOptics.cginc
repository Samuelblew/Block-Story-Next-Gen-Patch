#ifndef BLOCK_STORY_WATER_OPTICS
#define BLOCK_STORY_WATER_OPTICS

// A slowly moving envelope breaks up the spacing and direction of the swells.
float4 WaterWavePhases(float2 p, float time)
{
    float warp = sin(dot(p, float2(0.115, -0.152)) + time * 0.29);
    return float4(dot(p, float2(0.91, 0.34)), dot(p, float2(-0.53, 0.82)),
        dot(p, float2(1.58, -1.31)), dot(p, float2(2.21, 1.47)))
        + warp * float4(1.27, -0.88, 1.42, 1.74)
        + time * float4(-0.78, 0.61, -1.12, 1.28);
}

float2 WaterWaveSlope(float2 p, float time, float detail)
{
    float4 waves = cos(WaterWavePhases(p, time));
    return waves.x * float2(0.030, 0.011) + waves.y * float2(-0.020, 0.031)
        + detail * (waves.z * float2(0.019, -0.016) + waves.w * float2(0.013, 0.009));
}

float WaterWaveFocus(float2 p, float time, float detail)
{
    float4 crest = sin(WaterWavePhases(p, time));
    float major = crest.x * 0.55 + crest.y * 0.45;
    float minor = crest.z * 0.62 + crest.w * 0.38;
    return smoothstep(0.06, 0.92, major + minor * 0.38 * detail);
}

float AirWaterFresnel(float cosine, float normalReflectance)
{
    float grazing = 1.0 - saturate(cosine);
    return normalReflectance + (1.0 - normalReflectance) * grazing * grazing * grazing * grazing * grazing;
}

#endif
