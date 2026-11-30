#ifndef BLOCK_STORY_MESH_QUERY
#define BLOCK_STORY_MESH_QUERY

#include "TerrainAtlas.hlsl"

int BlockTile(float packedTile)
{
    int packed = (int)floor(packedTile + 0.5);
    int column = packed >> 5;
    int row = packed & 31;
    return (row << 3) | column;
}

void BlockReflection(float tile, bool transparent, out float strength, out float roughness)
{
    int id = BlockTile(tile);
    strength = 0;
    roughness = 1;
    if (transparent)
    {
        // 32 vidro claro, 40 janela com moldura de madeira. (28 e a trelica de madeira
        // e 13 as barras de ferro: nao sao vidro e refletiam como espelho.)
        if (id == 32 || id == 40)
        {
            strength = 0.78;
            roughness = 0.06;
            return;
        }
        if (id == 20)
        {
            strength = 0.72;
            roughness = 0.16;
            return;
        }
        if (id == 10 || id == 11 || id == 12 || id == 42)
        {
            strength = 0.34;
            roughness = 0.28;
            return;
        }
        if (id == 86 || id == 87)
        {
            strength = 0.18;
            roughness = 0.55;
            return;
        }
        return;
    }
    if (id == 15 || id == 37 || id == 54 || id == 57 || id == 105 || id == 117 || id == 118 || id == 119)
    {
        strength = 0.4;
        roughness = 0.36;
        return;
    }
    if (id == 20)
    {
        strength = 0.62;
        roughness = 0.22;
        return;
    }
    if (id == 34)
    {
        strength = 0.34;
        roughness = 0.32;
        return;
    }
    if (id == 70 || id == 76)
    {
        strength = 0.22;
        roughness = 0.48;
        return;
    }
    if (id == 75 || id == 77 || id == 90)
    {
        strength = 0.16;
        roughness = 0.58;
        return;
    }
}

#if defined(BS_MESH_RT)

#include "ScreenLight.cginc"

// Ceu e sol publicados pelo passe de tela (mesmas formulas do terreno).
float4 _BSSceneSky;
float4 _BSSceneSun;

RaytracingAccelerationStructure _BSAccel;
RaytracingAccelerationStructure _BSReflectAccel;
StructuredBuffer<float4> _BSSurfColor;
float _BSSurfCount;
float _BSMeshRt;
float _BSCutCount;

struct CutTri
{
    float4 uv01;
    float4 uv2pad;
    float4 p0;
    float4 p1;
    float4 p2;
    float4 color;
};

struct CutInst
{
    uint4 start0;
    uint4 count0;
    uint4 start1;
    uint4 count1;
    float4 st;
    float cutoff;
    uint tex;
    uint flags;
    uint pad;
};

StructuredBuffer<CutTri> _BSCutTri;
StructuredBuffer<CutInst> _BSCutInst;
StructuredBuffer<uint> _BSInstMap;
float _BSMapCount;

uint CutSlot(uint instanceIndex, uint instanceId)
{
    if (instanceIndex < (uint)_BSMapCount)
    {
        uint mapped = _BSInstMap[instanceIndex];
        if (mapped != 0)
            return mapped;
    }
    return instanceId;
}
Texture2D _BSCutTex0;
Texture2D _BSCutTex1;
Texture2D _BSCutTex2;
Texture2D _BSCutTex3;
SamplerState sampler_BSCutTex0;
StructuredBuffer<CutTri> _BSReflectTri;
StructuredBuffer<CutInst> _BSReflectInst;
float _BSReflectCount;
Texture2D _BSReflectTex0;
Texture2D _BSReflectTex1;
Texture2D _BSReflectTex2;
Texture2D _BSReflectTex3;
SamplerState sampler_BSReflectTex0;

float4 SampleCut(uint index, float2 uv)
{
    if (index == 1)
        return _BSCutTex1.SampleLevel(sampler_BSCutTex0, uv, 0);
    if (index == 2)
        return _BSCutTex2.SampleLevel(sampler_BSCutTex0, uv, 0);
    if (index == 3)
        return _BSCutTex3.SampleLevel(sampler_BSCutTex0, uv, 0);
    return _BSCutTex0.SampleLevel(sampler_BSCutTex0, uv, 0);
}

bool CutoutSolid(uint id, uint geo, uint prim, float2 bary)
{
    if (_BSCutCount < 1 || id == 0 || id >= (uint)_BSCutCount)
        return true;
    CutInst inst = _BSCutInst[id];
    uint start = 0;
    uint count = 0;
    if (geo < 4)
    {
        start = inst.start0[geo];
        count = inst.count0[geo];
    }
    else if (geo < 8)
    {
        start = inst.start1[geo - 4];
        count = inst.count1[geo - 4];
    }
    if (count == 0 || prim >= count)
        return true;
    CutTri tri = _BSCutTri[start + prim];
    float3 weight = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    float2 uv = tri.uv01.xy * weight.x + tri.uv01.zw * weight.y + tri.uv2pad.xy * weight.z;
    float3 position = tri.p0.xyz * weight.x + tri.p1.xyz * weight.y + tri.p2.xyz * weight.z;
    float2 tex = inst.flags != 0
        ? uv * inst.st.xy + inst.st.zw
        : TileOrigin(uv.y, inst.st) + frac(FaceCoordinates(position, FaceNormal(tri.color))) * inst.st.xy;
    return SampleCut(inst.tex, tex).a >= inst.cutoff;
}

float MeshTravel(float3 origin, float3 dir, float reach)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.08;
    ray.TMax = max(reach, 0.1);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_BSAccel, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES, 0xFF, ray);
    query.Proceed();
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return -1;
    return query.CommittedRayT();
}

bool MeshHit(float3 origin, float3 dir, float reach)
{
    return MeshTravel(origin, dir, reach) >= 0;
}

bool MeshQuery(RaytracingAccelerationStructure accel, float3 origin, float3 dir, float reach, out float dist, out uint id)
{
    dist = -1;
    id = 0;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.08;
    ray.TMax = max(reach, 0.1);
    RayQuery<RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(accel, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES, 0xFF, ray);
    query.Proceed();
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    dist = query.CommittedRayT();
    id = query.CommittedInstanceID();
    return true;
}

float TraceSun(float3 world, float3 faceNormal, float3 dir, out float3 bounced)
{
    bounced = 0;
    if (_BSMeshRt < 0.5)
        return -1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    float dist;
    uint id;
    if (!MeshQuery(_BSAccel, world + normal * 0.12, dir, 80, dist, id))
        return 1;
    if (id < (uint)_BSSurfCount)
        bounced = _BSSurfColor[id].rgb;
    return 0;
}

float MeshSun(float3 world, float3 faceNormal, float3 dir, float2 pixel, out float3 bounced)
{
#if defined(SHADER_STAGE_FRAGMENT)
    uint lane = (uint(pixel.x) & 1u) | ((uint(pixel.y) & 1u) << 1u);
    bounced = 0;
    float lit = 1;
    if (lane == 0)
        lit = TraceSun(world, faceNormal, dir, bounced);
    lit = QuadReadLaneAt(lit, 0);
    bounced = QuadReadLaneAt(bounced, 0);
    return lit;
#else
    return TraceSun(world, faceNormal, dir, bounced);
#endif
}

void AmbientRay(float3 origin, float3 dir, inout float open, inout float3 ink, inout float inkWeight)
{
    float dist;
    uint id;
    if (!MeshQuery(_BSAccel, origin, dir, 1.6, dist, id))
    {
        open += 1;
        return;
    }
    float clear = smoothstep(0.1, 1.6, dist);
    open += clear;
    float blocked = 1 - clear;
    if (blocked > 0.02 && id < (uint)_BSSurfCount)
    {
        ink += _BSSurfColor[id].rgb * blocked;
        inkWeight += blocked;
    }
}

float TraceAmbient(float3 world, float3 faceNormal, out float3 bleed)
{
    bleed = 1;
    if (_BSMeshRt < 0.5)
        return -1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    float3 helper = abs(normal.y) > 0.85 ? float3(1, 0, 0) : float3(0, 1, 0);
    float3 tangent = normalize(cross(helper, normal));
    float3 bitangent = cross(normal, tangent);
    float3 origin = world + normal * 0.14;
    float open = 0;
    float3 ink = 0;
    float inkWeight = 0;
    AmbientRay(origin, normal, open, ink, inkWeight);
    AmbientRay(origin, normalize(normal + tangent + bitangent), open, ink, inkWeight);
    if (inkWeight > 0.001)
        bleed = ink / inkWeight;
    return open / 2.0;
}

float MeshAmbient(float3 world, float3 faceNormal, float2 pixel, out float3 bleed)
{
#if defined(SHADER_STAGE_FRAGMENT)
    uint lane = (uint(pixel.x) & 1u) | ((uint(pixel.y) & 1u) << 1u);
    bleed = 1;
    float open = 1;
    if (lane == 0)
        open = TraceAmbient(world, faceNormal, bleed);
    open = QuadReadLaneAt(open, 0);
    bleed = QuadReadLaneAt(bleed, 0);
    return open;
#else
    return TraceAmbient(world, faceNormal, bleed);
#endif
}

float MeshBlocks(float3 world, float3 faceNormal, float3 dir, float reach)
{
    if (_BSMeshRt < 0.5)
        return -1;
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 1e-8 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    return MeshHit(world + normal * 0.05, dir, reach) ? 0 : -1;
}

float4 SampleReflect(uint index, float2 uv)
{
    if (index == 1)
        return _BSReflectTex1.SampleLevel(sampler_BSReflectTex0, uv, 0);
    if (index == 2)
        return _BSReflectTex2.SampleLevel(sampler_BSReflectTex0, uv, 0);
    if (index == 3)
        return _BSReflectTex3.SampleLevel(sampler_BSReflectTex0, uv, 0);
    return _BSReflectTex0.SampleLevel(sampler_BSReflectTex0, uv, 0);
}

float3 ReflectAlbedo(uint id, uint geo, uint prim, float2 bary, out bool foliage, out float4 baked, out float3 faceNormal, out bool cross, out bool mirror, out float response)
{
    foliage = false;
    baked = float4(0.35, 0.35, 0.35, 0.45);
    faceNormal = float3(0, 1, 0);
    cross = false;
    mirror = false;
    response = 0;
    float3 average = float3(0.45, 0.42, 0.32);
    if (id < (uint)_BSSurfCount)
    {
        float4 surface = _BSSurfColor[id];
        average = surface.rgb;
        foliage = surface.a > 0.5;
    }
    if (_BSReflectCount < 1 || id >= (uint)_BSReflectCount)
        return average;
    CutInst inst = _BSReflectInst[id];
    float profileStrength = inst.flags == 1u ? 0.5 : 0;
    float profileRough = inst.flags == 1u ? 0.22 : 1;
    uint start = 0;
    uint count = 0;
    if (geo < 4)
    {
        start = inst.start0[geo];
        count = inst.count0[geo];
    }
    else if (geo < 8)
    {
        start = inst.start1[geo - 4];
        count = inst.count1[geo - 4];
    }
    if (count == 0 || prim >= count)
        return average;
    CutTri tri = _BSReflectTri[start + prim];
    float3 weight = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    float2 uv = tri.uv01.xy * weight.x + tri.uv01.zw * weight.y + tri.uv2pad.xy * weight.z;
    float3 position = tri.p0.xyz * weight.x + tri.p1.xyz * weight.y + tri.p2.xyz * weight.z;
    // Marca: bit 0 cruz, bit 1 face clara (recorte ou vidro), bit 2 vidro; textura nos bits 3+.
    uint packed = (uint)(tri.uv2pad.z + 0.5);
    cross = (packed & 1u) != 0u;
    if (!cross && inst.flags != 1u)
        BlockReflection(tri.uv01.y, (packed & 2u) != 0u, profileStrength, profileRough);
    response = profileStrength * (1.0 - profileRough);
    mirror = response > 0.04;
    faceNormal = cross ? float3(0, 1, 0) : FaceNormal(tri.color);
    baked = frac(tri.color * 4.0);
    float2 tex = cross
        ? uv * inst.st.xy + inst.st.zw
        : TileOrigin(tri.uv01.y, inst.st) + frac(FaceCoordinates(position, faceNormal)) * inst.st.xy;
    uint textureIndex = packed >> 3;
    if (textureIndex > 3)
        return average;
    float4 texel = SampleReflect(textureIndex, tex);
    if (texel.a < tri.uv2pad.w)
        return average;
    float3 tint = cross ? float3(1, 1, 1) : DecodeTint(tri.uv01.x);
    return texel.rgb * tint;
}

// ---------------------------------------------------------------------------
// Tracado de cena unico (luz indireta, sombras, reflexos). Usa a estrutura que
// tem toda a geometria em volta da camera. Triangulos recortados (folha, grama)
// chegam como candidatos nao opacos e passam pelo teste de alfa da textura: o
// raio atravessa os buracos. Vidro deixa a luz passar quando passGlass.

struct SceneHit
{
    float t;
    uint id;
    uint geo;
    uint prim;
    float2 bary;
};

bool SceneTri(uint id, uint geo, uint prim, out CutInst inst, out CutTri tri)
{
    inst = (CutInst)0;
    tri = (CutTri)0;
    if (_BSReflectCount < 1 || id >= (uint)_BSReflectCount)
        return false;
    inst = _BSReflectInst[id];
    uint start = 0;
    uint count = 0;
    if (geo < 4)
    {
        start = inst.start0[geo];
        count = inst.count0[geo];
    }
    else if (geo < 8)
    {
        start = inst.start1[geo - 4];
        count = inst.count1[geo - 4];
    }
    if (count == 0 || prim >= count)
        return false;
    tri = _BSReflectTri[start + prim];
    return true;
}

bool SceneSolid(uint id, uint geo, uint prim, float2 bary, bool passGlass)
{
    CutInst inst;
    CutTri tri;
    if (!SceneTri(id, geo, prim, inst, tri))
        return true;
    uint packed = (uint)(tri.uv2pad.z + 0.5);
    if ((packed & 4u) != 0u)
        return !passGlass;
    uint textureIndex = packed >> 3;
    if (textureIndex > 3)
        return true;
    float3 weight = float3(1.0 - bary.x - bary.y, bary.x, bary.y);
    float2 uv = tri.uv01.xy * weight.x + tri.uv01.zw * weight.y + tri.uv2pad.xy * weight.z;
    float3 position = tri.p0.xyz * weight.x + tri.p1.xyz * weight.y + tri.p2.xyz * weight.z;
    bool cross = (packed & 1u) != 0u;
    float3 normal = cross ? float3(0, 1, 0) : FaceNormal(tri.color);
    float2 tex = cross
        ? uv * inst.st.xy + inst.st.zw
        : TileOrigin(tri.uv01.y, inst.st) + frac(FaceCoordinates(position, normal)) * inst.st.xy;
    float cutoff = tri.uv2pad.w > 0.001 ? tri.uv2pad.w : 0.5;
    return SampleReflect(textureIndex, tex).a >= cutoff;
}

bool SceneTrace(float3 origin, float3 dir, float tmin, float tmax, bool anyHit, bool passGlass, out SceneHit hit)
{
    hit = (SceneHit)0;
    hit.t = -1;
    if (_BSMeshRt < 0.5)
        return false;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = tmin;
    ray.TMax = tmax;
    RayQuery<RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_BSReflectAccel, anyHit ? RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH : RAY_FLAG_NONE, 0xFF, ray);
    // Teto de candidatos: num campo de grama o raio rasante testaria centenas de
    // folhas; passado o teto, o resto conta como solido e a busca termina.
    uint budget = 48;
    [loop]
    while (query.Proceed())
    {
        if (--budget == 0)
        {
            if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE)
                query.CommitNonOpaqueTriangleHit();
            query.Abort();
            break;
        }
        if (query.CandidateType() == CANDIDATE_NON_OPAQUE_TRIANGLE &&
            SceneSolid(query.CandidateInstanceID(), query.CandidateGeometryIndex(), query.CandidatePrimitiveIndex(),
                query.CandidateTriangleBarycentrics(), passGlass))
            query.CommitNonOpaqueTriangleHit();
    }
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    hit.t = query.CommittedRayT();
    hit.id = query.CommittedInstanceID();
    hit.geo = query.CommittedGeometryIndex();
    hit.prim = query.CommittedPrimitiveIndex();
    hit.bary = query.CommittedTriangleBarycentrics();
    return true;
}

bool SceneOccluded(float3 origin, float3 dir, float reach)
{
    SceneHit ignored;
    return SceneTrace(origin, dir, 0.01, reach, true, true, ignored);
}

// ---------------------------------------------------------------------------
// Horizonte na cena de raios: estrutura so com as secoes do horizonte. Os raios
// comecam alem da area carregada (_BSFarParams.y): ali dentro o horizonte fica
// debaixo do terreno real e acertaria tudo.

RaytracingAccelerationStructure _BSFarAccel;
float4 _BSFarParams;   // x ativo, y inicio do raio, z alcance

bool FarHit(float3 origin, float3 dir, out float t)
{
    t = -1;
    if (_BSFarParams.x < 0.5)
        return false;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = max(_BSFarParams.y, 0.5);
    ray.TMax = max(_BSFarParams.z, ray.TMin + 1.0);
    RayQuery<RAY_FLAG_FORCE_OPAQUE | RAY_FLAG_SKIP_PROCEDURAL_PRIMITIVES> query;
    query.TraceRayInline(_BSFarAccel, RAY_FLAG_FORCE_OPAQUE, 0xFF, ray);
    query.Proceed();
    if (query.CommittedStatus() != COMMITTED_TRIANGLE_HIT)
        return false;
    t = query.CommittedRayT();
    return true;
}

bool FarOccluded(float3 origin, float3 dir)
{
    float ignored;
    return FarHit(origin, dir, ignored);
}

// Terreno distante visto por um raio: sem textura por triangulo no horizonte,
// um chao medio iluminado pelo ceu.
float3 FarRadiance(float3 sky)
{
    return sky * 0.32;
}

// ---------------------------------------------------------------------------
// Sombreamento unico do ponto atingido por um raio (luz indireta e reflexos).
// Se o ponto esta na tela, usa a luz que o passe de tela ja calculou nele (luz
// indireta e sombra suave): os reflexos batem com a cena e a luz indireta ganha
// rebotes infinitos. Fora da tela: sol com raio de sombra, ceu e luz local.

bool ScreenIrradiance(Texture2D<float4> lightTex, Texture2D<float4> posTex, float4x4 viewProj, float3 camPos,
    float3 world, out float4 light)
{
    light = 0;
    float3 relative = world - camPos;
    float4 clip = mul(viewProj, float4(relative, 1.0));
    if (clip.w <= 1e-4)
        return false;
    uint width, height;
    posTex.GetDimensions(width, height);
    float2 ndc = clip.xy / clip.w;
    int2 pixel = int2((ndc.x * 0.5 + 0.5) * width, (0.5 - ndc.y * 0.5) * height);
    if (any(pixel < 0) || pixel.x >= (int)width || pixel.y >= (int)height)
        return false;
    float4 stored = posTex.Load(int3(pixel, 0));
    if (stored.w <= 0 || distance(stored.xyz, relative) > 0.2 + length(relative) * 0.01)
        return false;
    light = lightTex.Load(int3(pixel, 0));
    return !any(isnan(light)) && !any(isinf(light));
}

float3 SceneHitRadiance(SceneHit hit, float3 origin, float3 dir, float3 sky, float3 sunColor, float4 sunDir,
    float shadowReach, bool useCache, Texture2D<float4> lightTex, Texture2D<float4> posTex, float4x4 viewProj, float3 camPos)
{
    bool foliage, cross, mirror;
    float4 baked;
    float3 n;
    float response;
    float3 albedo = ReflectAlbedo(hit.id, hit.geo, hit.prim, hit.bary, foliage, baked, n, cross, mirror, response);
    if (dot(n, dir) > 0)
        n = -n;
    float3 p = origin + dir * hit.t;
    float strength = abs(sunDir.w);
    float facing = (foliage || cross) ? 0.6 : saturate(dot(n, sunDir.xyz));
    float4 cached;
    if (useCache && ScreenIrradiance(lightTex, posTex, viewProj, camPos, p + n * 0.05, cached))
        return albedo * (max(cached.rgb, 0) + baked.rgb + sunColor * (strength * facing * 0.64 * saturate(cached.a)));
    float3 light = sky * saturate(baked.a) + baked.rgb;
    if (strength > 0.001 && facing > 0.0)
    {
        // So a cena proxima aqui: um raio a mais no horizonte por ponto atingido
        // somava raios demais por quadro em 4K (a GPU travava).
        float3 lifted = p + n * 0.03;
        if (!SceneOccluded(lifted, sunDir.xyz, shadowReach))
            light += sunColor * (strength * facing * 0.64);
    }
    return albedo * light;
}

float3 ShadeReflection(float3 albedo, float4 baked, float3 faceNormal, bool foliage, float4 skyLight)
{
    float night = saturate(-skyLight.w);
    float3 skyTint = lerp(float3(0.48, 0.55, 0.66), float3(0.34, 0.50, 0.73), night);
    float skyAccess = saturate(baked.a);
    float3 ambient = skyAccess * skyTint * lerp(0.22, 0.85, saturate(abs(skyLight.w)));
    float square = dot(faceNormal, faceNormal);
    float3 normal = square > 0.25 ? faceNormal * rsqrt(square) : float3(0, 1, 0);
    float facing = saturate(dot(normal, skyLight.xyz));
    float exposed = foliage ? 0.28 : facing * sqrt(max(skyAccess, 0.05));
    float3 key = skyLight.w < 0.0 ? float3(0.42, 0.58, 0.86) : float3(0.85, 0.72, 0.52);
    float3 base = albedo * max(baked.rgb + ambient, 0.02);
    return (base + albedo * key * exposed * saturate(abs(skyLight.w)) * 0.35) * 0.46;
}

bool TraceReflection(float3 world, float3 dir, float3 sky, float4 skyLight, out float3 color, out float travel, out bool foliage)
{
    color = sky;
    travel = -1;
    foliage = false;
    if (_BSMeshRt < 0.5)
        return false;
    // Superficie mais proxima, com teste de alfa nas folhas (o raio antigo aceitava
    // o primeiro triangulo encontrado, que nem sempre era o da frente).
    SceneHit hit;
    float3 origin = world + dir * 0.12;
    if (!SceneTrace(origin, dir, 0.02, 176, false, true, hit))
    {
        // Alem da cena proxima: montanhas do horizonte antes do ceu.
        float farT;
        color = FarHit(origin, dir, farT) ? lerp(FarRadiance(_BSSceneSky.rgb), sky, saturate(farT / 6000.0)) : sky;
        return true;
    }
    travel = hit.t;
    bool rtLight = _BSRtParams.x > 0.5 && _BSRtParams.x < 1.5 && _BSSceneSky.w > 0.5;
    if (rtLight)
    {
        // Mesma luz da cena: usa o que o passe de tela calculou no ponto refletido.
        // Sem o atalho da luz da tela: o ponto refletido entrava e saia da tela ao
        // andar/pular e trocava entre dois sombreamentos diferentes (reflexo piscando).
        color = SceneHitRadiance(hit, origin, dir, _BSSceneSky.rgb, _BSSceneSun.rgb, skyLight, 96, false,
            _BSRtLight, _BSRtPos, _BSRtViewProj, _BSRtCamPos.xyz);
        float4 ignoredBaked;
        float3 ignoredNormal;
        bool plantHit, mirrorHit;
        float ignoredResponse;
        ReflectAlbedo(hit.id, hit.geo, hit.prim, hit.bary, foliage, ignoredBaked, ignoredNormal, plantHit, mirrorHit, ignoredResponse);
        return true;
    }
    float4 baked;
    float3 faceNormal;
    bool plant;
    bool mirror;
    float response;
    float3 albedo = ReflectAlbedo(hit.id, hit.geo, hit.prim, hit.bary, foliage, baked, faceNormal, plant, mirror, response);
    // Sol no ponto refletido: sombra de verdade em vez de so a face virada.
    float3 hitPoint = origin + dir * hit.t;
    float3 lit = faceNormal * (dot(faceNormal, dir) > 0 ? -1.0 : 1.0);
    if (skyLight.w != 0 && dot(lit, skyLight.xyz) > 0 && SceneOccluded(hitPoint + lit * 0.03, skyLight.xyz, 96))
        skyLight.w *= 0.15;
    float3 shaded = ShadeReflection(albedo, baked, faceNormal, foliage || plant, skyLight);
    color = mirror ? lerp(shaded, shaded * 1.2, saturate(response)) : shaded;
    return true;
}

bool MeshReflect(float3 world, float3 dir, float3 sky, float4 skyLight, float2 pixel, out float3 color, out float travel, out bool foliage)
{
#if defined(SHADER_STAGE_FRAGMENT)
    uint lane = (uint(pixel.x) & 1u) | ((uint(pixel.y) & 1u) << 1u);
    color = sky;
    travel = -1;
    foliage = false;
    float traced = 0;
    if (lane == 0)
        traced = TraceReflection(world, dir, sky, skyLight, color, travel, foliage) ? 1 : 0;
    traced = QuadReadLaneAt(traced, 0);
    color = QuadReadLaneAt(color, 0);
    travel = QuadReadLaneAt(travel, 0);
    foliage = QuadReadLaneAt(foliage ? 1.0 : 0.0, 0) > 0.5;
    return traced > 0.5;
#else
    return TraceReflection(world, dir, sky, skyLight, color, travel, foliage);
#endif
}

// Um raio por pixel (agua e vidro): o reflexo e o assunto principal da superficie;
// dividir um raio entre 2x2 pixels deixava ele em blocos que cintilavam ao mover.
bool MeshReflectPixel(float3 world, float3 dir, float3 sky, float4 skyLight, out float3 color, out float travel, out bool foliage)
{
    return TraceReflection(world, dir, sky, skyLight, color, travel, foliage);
}

#else

float MeshTravel(float3 origin, float3 dir, float reach) { return -1; }
bool MeshHit(float3 origin, float3 dir, float reach) { return false; }
float MeshSun(float3 world, float3 faceNormal, float3 dir, float2 pixel, out float3 bounced)
{
    bounced = 0;
    return -1;
}
float MeshAmbient(float3 world, float3 faceNormal, float2 pixel, out float3 bleed)
{
    bleed = 1;
    return -1;
}
float MeshBlocks(float3 world, float3 faceNormal, float3 dir, float reach) { return -1; }
bool MeshReflect(float3 world, float3 dir, float3 sky, float4 skyLight, float2 pixel, out float3 color, out float travel, out bool foliage)
{
    color = sky;
    travel = -1;
    foliage = false;
    return false;
}
bool MeshReflectPixel(float3 world, float3 dir, float3 sky, float4 skyLight, out float3 color, out float travel, out bool foliage)
{
    color = sky;
    travel = -1;
    foliage = false;
    return false;
}

#endif

#endif
