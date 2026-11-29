#ifndef BLOCK_STORY_TRAMPLE
#define BLOCK_STORY_TRAMPLE

// Grama que dobra ao pisar (GrassField.cs). Ate 16 "pes": o jogador agora, mobs
// perto e o rastro recente do jogador. xyz = pe no mundo, w = raio x forca (a forca
// cai com o tempo no rastro: a grama volta devagar).
float4 _BSTramplers[16];
float4 _BSTrampleParams;   // x quantidade de pes, y forca geral (0 desliga), z altura do empurrao

// Deslocamento (mundo) para a ponta de uma planta cuja base esta em "root".
// height: 0 na base, 1 na ponta.
float3 TrampleOffset(float3 root, float height)
{
    if (_BSTrampleParams.y <= 0.001 || height <= 0.001)
        return 0;
    float2 push = 0;
    float flatten = 0;
    int count = (int)_BSTrampleParams.x;
    [loop]
    for (int i = 0; i < count; i++)
    {
        float4 t = _BSTramplers[i];
        float radius = abs(t.w);
        if (radius <= 0.01)
            continue;
        float dy = root.y - t.y;
        if (dy < -1.2 || dy > 1.6)
            continue;
        float2 d = root.xz - t.xz;
        float dist = length(d);
        if (dist >= radius)
            continue;
        float w = 1.0 - dist / radius;
        w *= w;
        push += (dist > 1e-3 ? d / dist : float2(0.7, 0.7)) * w;
        flatten = max(flatten, w);
    }
    float amount = saturate(_BSTrampleParams.y);
    float lean = min(length(push), 1.0) * amount;
    float2 dir = length(push) > 1e-4 ? normalize(push) : 0;
    float reach = _BSTrampleParams.z * height;
    // Tomba para longe do pe e abaixa (a planta deita).
    return float3(dir.x * lean * reach * 0.9, -flatten * amount * reach * 0.75, dir.y * lean * reach * 0.9);
}

#endif
