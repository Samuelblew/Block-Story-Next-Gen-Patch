#ifndef BLOCK_STORY_VOXEL_TRACE
#define BLOCK_STORY_VOXEL_TRACE

sampler3D _BSClip0, _BSClip1, _BSClip2;
float4 _BSClipOrigin0, _BSClipOrigin1, _BSClipOrigin2;
float4 _BSClipSize;
float _BSVoxelTrace;

float4 BSSampleShell(sampler3D volume, float4 origin, float shellSize, float3 world)
{
    float3 local = (world - origin.xyz) / max(origin.w, 0.001);
    if (any(local < 0.0) || any(local >= shellSize))
        return float4(0, 0, 0, -1);
    float3 uv = (floor(local) + 0.5) / shellSize;
    return tex3Dlod(volume, float4(uv, 0));
}

float BSStepAt(float3 world)
{
    float3 nearLocal = (world - _BSClipOrigin0.xyz) / max(_BSClipOrigin0.w, 0.001);
    if (all(nearLocal >= 0.0) && all(nearLocal < _BSClipSize.x))
        return _BSClipOrigin0.w;
    float3 midLocal = (world - _BSClipOrigin1.xyz) / max(_BSClipOrigin1.w, 0.001);
    if (all(midLocal >= 0.0) && all(midLocal < _BSClipSize.y))
        return _BSClipOrigin1.w;
    float3 farLocal = (world - _BSClipOrigin2.xyz) / max(_BSClipOrigin2.w, 0.001);
    if (all(farLocal >= 0.0) && all(farLocal < _BSClipSize.z))
        return _BSClipOrigin2.w;
    return -1;
}

float4 BSSampleWorld(float3 world)
{
    float4 nearVoxel = BSSampleShell(_BSClip0, _BSClipOrigin0, _BSClipSize.x, world);
    if (nearVoxel.a >= 0.0)
        return nearVoxel;
    float4 midVoxel = BSSampleShell(_BSClip1, _BSClipOrigin1, _BSClipSize.y, world);
    if (midVoxel.a >= 0.0)
        return midVoxel;
    return BSSampleShell(_BSClip2, _BSClipOrigin2, _BSClipSize.z, world);
}

float BSMarch(float3 pos, float3 dir, float reach, int steps, out float hitDistance)
{
    float visibility = 1.0;
    float travel = 0.0;
    hitDistance = reach;
    [loop]
    for (int i = 0; i < steps; i++)
    {
        float step = BSStepAt(pos);
        if (step < 0.0)
            return travel > 0.0 ? visibility : -1.0;
        if (travel > reach)
            return visibility;
        float alpha = BSSampleWorld(pos).a;
        if (alpha >= 0.72)
        {
            hitDistance = travel;
            return 0.0;
        }
        if (alpha >= 0.44)
            visibility *= 0.58;
        if (visibility < 0.06)
        {
            hitDistance = travel;
            return 0.0;
        }
        float advance = max(step * 0.8, 0.75);
        pos += dir * advance;
        travel += advance;
    }
    return visibility;
}

float BSTraceLight(float3 world, float3 faceNormal, float3 dir, float reach)
{
    if (_BSVoxelTrace < 0.5)
        return -1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    float3 origin = world + normal * 0.7;
    if (BSStepAt(origin) < 0.0)
        return -1;
    float ignored;
    return BSMarch(origin, dir, reach, 12, ignored);
}

float BSDetail(float3 world)
{
    float step = BSStepAt(world);
    if (step < 0.0)
        return 0.0;
    if (step < 1.5)
        return 1.0;
    if (step < 2.5)
        return 0.45;
    return 0.18;
}

float BSSunShadow(float3 world, float3 faceNormal, float3 dir)
{
    if (_BSVoxelTrace < 0.5)
        return -1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    float3 origin = world + normal * 0.7;
    if (BSStepAt(origin) < 0.0)
        return -1;
    float hitDistance;
    float mainRay = BSMarch(origin, dir, 64, 14, hitDistance);
    float3 axis = abs(dir.y) > 0.85 ? float3(1, 0, 0) : float3(0, 1, 0);
    float3 side = normalize(cross(dir, axis));
    float spread = lerp(0.28, 0.62, saturate(hitDistance / 12.0));
    float ignored;
    float left = BSMarch(origin, normalize(dir + side * spread), 24, 7, ignored);
    float right = BSMarch(origin, normalize(dir - side * spread), 24, 7, ignored);
    return (mainRay + left + right) / 3.0;
}

float BSSkyVisibility(float3 world, float3 faceNormal)
{
    float3 up = normalize(faceNormal * 0.35 + float3(0, 1, 0));
    return BSTraceLight(world, faceNormal, up, 18);
}

float3 BSReflection(float3 world, float3 dir, float3 sky, float3 sunDir)
{
    float3 pos = world + dir * 0.45;
    float3 color = sky * saturate(dir.y * 0.65 + 0.35);
    float3 lightDir = normalize(sunDir + float3(0, 0.15, 0));
    [loop]
    for (int i = 0; i < 18; i++)
    {
        float step = BSStepAt(pos);
        if (step < 0.0)
            return color;
        float4 voxel = BSSampleWorld(pos);
        if (voxel.a >= 0.72 || voxel.a > 0.9)
        {
            float ignored;
            float light = BSMarch(pos + dir * step, lightDir, 18, 6, ignored);
            if (light < 0.0)
                light = 1.0;
            return voxel.rgb * (0.22 + 0.78 * saturate(light));
        }
        pos += dir * max(step * 0.8, 0.75);
    }
    return color;
}

#endif
