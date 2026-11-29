#ifndef BLOCKSTORY_TERRAIN_ATLAS
#define BLOCKSTORY_TERRAIN_ATLAS

float3 FaceNormal(float4 packedColor)
{
    return floor(packedColor.rgb * 4.0 - 1.0);
}

float2 FaceCoordinates(float3 position, float3 normal)
{
    float3 tangent = float3(normal.y - normal.z, 0, normal.x);
    return float2(dot(tangent, position), dot(cross(tangent, normal), position));
}

float2 TileOrigin(float tile, float4 textureSize)
{
    float column = floor(tile / 32.0);
    float row = tile - 32.0 * column;
    return float2(column, row) * textureSize.xy + textureSize.zw;
}

float3 DecodeTint(float value)
{
    float4 digits = frac(value * float4(1, 16, 256, 4096));
    return digits.xyz - digits.yzw / 16.0;
}

#endif

