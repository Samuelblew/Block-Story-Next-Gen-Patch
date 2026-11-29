#ifndef BLOCKSTORY_RAY
#define BLOCKSTORY_RAY

#if defined(BS_MESH_RT)
RaytracingAccelerationStructure _BSAccel;
float _BSMeshRt;
float _BSRayReach;

float SunRay(float3 world, float3 faceNormal, float3 lightDir)
{
    if (_BSMeshRt < 0.5)
        return 1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    RayDesc ray;
    ray.Origin = world + normal * 0.12;
    ray.Direction = lightDir;
    ray.TMin = 0.05;
    ray.TMax = max(_BSRayReach, 1);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_BSAccel, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES, 0xFF, ray);
    query.Proceed();
    return query.CommittedStatus() == COMMITTED_TRIANGLE_HIT ? 0 : 1;
}
#else
float SunRay(float3 world, float3 faceNormal, float3 lightDir)
{
    return 1;
}
#endif

float SunRayShared(float3 world, float3 faceNormal, float3 lightDir, float2 pixel)
{
#if defined(SHADER_STAGE_FRAGMENT) && defined(BS_MESH_RT)
    uint lane = (uint(pixel.x) & 1u) | ((uint(pixel.y) & 1u) << 1u);
    float shade = 1;
    if (lane == 0)
        shade = SunRay(world, faceNormal, lightDir);
    return QuadReadLaneAt(shade, 0);
#else
    return SunRay(world, faceNormal, lightDir);
#endif
}

#endif
