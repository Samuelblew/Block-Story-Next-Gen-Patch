#include "UnityRayTracingMeshUtils.cginc"
#include "TerrainAtlas.hlsl"

Texture2D<float4> _MainTex;
SamplerState sampler_MainTex;
float4 _MainTex_ST;
float _Cutoff;

struct FoliageAttributes
{
    float2 barycentrics;
};

struct FoliagePayload
{
    float value;
};

#if defined(SHADER_API_D3D12)
[shader("anyhit")]
void FoliageAnyHit(inout FoliagePayload payload : SV_RayPayload, FoliageAttributes attributes : SV_IntersectionAttributes)
{
    uint3 triangle = UnityRayTracingFetchTriangleIndices(PrimitiveIndex());
    float3 weight = float3(1.0 - attributes.barycentrics.x - attributes.barycentrics.y, attributes.barycentrics.x, attributes.barycentrics.y);
    float2 uv0 = UnityRayTracingFetchVertexAttribute2(triangle.x, kVertexAttributeTexCoord0);
    float2 uv1 = UnityRayTracingFetchVertexAttribute2(triangle.y, kVertexAttributeTexCoord0);
    float2 uv2 = UnityRayTracingFetchVertexAttribute2(triangle.z, kVertexAttributeTexCoord0);
    float2 uv = uv0 * weight.x + uv1 * weight.y + uv2 * weight.z;
    float3 p0 = UnityRayTracingFetchVertexAttribute3(triangle.x, kVertexAttributePosition);
    float3 p1 = UnityRayTracingFetchVertexAttribute3(triangle.y, kVertexAttributePosition);
    float3 p2 = UnityRayTracingFetchVertexAttribute3(triangle.z, kVertexAttributePosition);
    float3 position = p0 * weight.x + p1 * weight.y + p2 * weight.z;
    float4 color = UnityRayTracingFetchVertexAttribute4(triangle.x, kVertexAttributeColor);
    float3 normal = FaceNormal(color);
#if defined(BS_CROSS)
    float2 tex = uv * _MainTex_ST.xy + _MainTex_ST.zw;
#else
    float2 tex = TileOrigin(uv.y, _MainTex_ST) + frac(FaceCoordinates(position, normal)) * _MainTex_ST.xy;
#endif
    if (_MainTex.SampleLevel(sampler_MainTex, tex, 0).a < _Cutoff)
        IgnoreHit();
}
#endif
