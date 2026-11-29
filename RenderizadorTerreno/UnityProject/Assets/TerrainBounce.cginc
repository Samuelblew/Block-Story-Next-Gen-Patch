#ifndef BLOCK_STORY_TERRAIN_BOUNCE
#define BLOCK_STORY_TERRAIN_BOUNCE

sampler2D _BSBounceImageFine, _BSBounceTableFine, _BSBounceImageBroad, _BSBounceTableBroad;
float4 _BSBounceSettingsFine, _BSBounceSettingsBroad;
float3 _BSBounceSun;
float _BSBounceStrength, _BSBounceClock;

float3 BounceSlot(float3 page, float4 settings)
{
    float3 dims = float3(settings.y, settings.z, settings.y);
    return page - floor(page / dims) * dims;
}

float4 BounceEntry(sampler2D table, float3 page, float4 settings)
{
    float3 slot = BounceSlot(page, settings);
    float horizontal = slot.x + slot.z * settings.y;
    return tex2Dlod(table, float4((horizontal + 0.5) / (settings.y * settings.y),
        (slot.y + 0.5) / settings.z, 0, 0));
}

float BounceCoverage(float4 entry, float3 page)
{
    return entry.a > 0.0 && all(abs(entry.xyz - page) < 0.25)
        ? smoothstep(0.0, 0.65, _BSBounceClock - (entry.a - 1.0)) : 0.0;
}

half4 BounceSlice(sampler2D image, float2 start, float3 cell, float2 imageSize, float offset)
{
    float z = floor(cell.z);
    float2 xy = start + float2(cell.x, cell.y + z * 14.0 + offset);
    half4 low = tex2Dlod(image, float4(xy / imageSize, 0, 0));
    half4 high = tex2Dlod(image, float4((xy + float2(0, 14.0)) / imageSize, 0, 0));
    return lerp(low, high, frac(cell.z));
}

half3 BouncePage(sampler2D image, sampler2D table, float3 world, float4 settings, out float coverage, out half occlusion)
{
    coverage = 0;
    occlusion = 1;
    if (settings.x < 0.5)
        return 0;

    float3 position = world / (12.0 * settings.x);
    float3 page = floor(position);
    float3 fraction = saturate(position - page);
    coverage = BounceCoverage(BounceEntry(table, page, settings), page);
    if (coverage <= 0)
        return 0;

    float3 border = min(fraction, 1.0 - fraction);
    if (border.x < 0.24)
    {
        float3 neighbor = page + float3(fraction.x < 0.5 ? -1 : 1, 0, 0);
        coverage *= lerp(smoothstep(0.0, 0.24, border.x), 1.0, BounceCoverage(BounceEntry(table, neighbor, settings), neighbor));
    }
    if (border.y < 0.24)
    {
        float3 neighbor = page + float3(0, fraction.y < 0.5 ? -1 : 1, 0);
        coverage *= lerp(smoothstep(0.0, 0.24, border.y), 1.0, BounceCoverage(BounceEntry(table, neighbor, settings), neighbor));
    }
    if (border.z < 0.24)
    {
        float3 neighbor = page + float3(0, 0, fraction.z < 0.5 ? -1 : 1);
        coverage *= lerp(smoothstep(0.0, 0.24, border.z), 1.0, BounceCoverage(BounceEntry(table, neighbor, settings), neighbor));
    }

    float3 slot = BounceSlot(page, settings);
    float index = slot.x + slot.z * settings.y + slot.y * settings.y * settings.y;
    float row = floor(index / 16.0);
    float2 start = float2((index - row * 16.0) * 14.0, row * 392.0);
    float2 imageSize = float2(224.0, settings.w * 392.0);
    // Texel centers of the 12 content cells. The page keeps a one-cell border, so
    // bilinear filtering stays inside this page.
    float3 cell = lerp(float3(1.5, 1.5, 1.0), float3(12.5, 12.5, 12.0), fraction);
    half4 daylight = BounceSlice(image, start, cell, imageSize, 0);
    half4 local = BounceSlice(image, start, cell, imageSize, 196.0);
    occlusion = lerp(1.0h, min(daylight.a, local.a), coverage);
    return (daylight.rgb * _BSBounceSun + local.rgb) * 0.5h;
}

half3 DiffuseBounce(float3 world, half3 normal, out half occlusion)
{
    occlusion = 1;
    if (_BSBounceStrength <= 0)
        return 0;
    float3 position = world + normal * 0.64;
    float fine;
    half fineOcclusion;
    half3 energy = BouncePage(_BSBounceImageFine, _BSBounceTableFine, position, _BSBounceSettingsFine, fine, fineOcclusion);
    occlusion = fineOcclusion;
    if (fine < 0.999)
    {
        float broad;
        half broadOcclusion;
        half3 distant = BouncePage(_BSBounceImageBroad, _BSBounceTableBroad, position, _BSBounceSettingsBroad, broad, broadOcclusion);
        energy = lerp(distant * broad, energy, fine);
        occlusion = lerp(broadOcclusion, fineOcclusion, fine);
    }
    return min(energy * _BSBounceStrength, 0.50h);
}

#endif
