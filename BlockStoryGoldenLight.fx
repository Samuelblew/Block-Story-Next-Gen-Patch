texture2D SceneColor : COLOR;
sampler2D SceneSampler
{
    Texture = SceneColor;
    AddressU = CLAMP;
    AddressV = CLAMP;
};

uniform float Warmth < ui_type = "slider"; ui_min = 0.0; ui_max = 1.0; > = 0.45;
uniform float Bloom < ui_type = "slider"; ui_min = 0.0; ui_max = 0.6; > = 0.24;
uniform float Contrast < ui_type = "slider"; ui_min = 0.8; ui_max = 1.25; > = 1.06;

float4 FullscreenVS(uint id : SV_VertexID, out float2 uv : TEXCOORD0) : SV_Position
{
    uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
}

float3 Highlights(float2 uv)
{
    float3 color = tex2D(SceneSampler, uv).rgb;
    float peak = max(color.r, max(color.g, color.b));
    return color * smoothstep(0.70, 1.0, peak);
}

float4 GoldenLightPS(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    float4 scene = tex2D(SceneSampler, uv);
    float2 pixel = float2(BUFFER_RCP_WIDTH, BUFFER_RCP_HEIGHT) * 4.0;
    float3 halo = Highlights(uv) * 2.0;
    halo += Highlights(uv + float2(pixel.x, 0.0));
    halo += Highlights(uv - float2(pixel.x, 0.0));
    halo += Highlights(uv + float2(0.0, pixel.y));
    halo += Highlights(uv - float2(0.0, pixel.y));
    halo += Highlights(uv + pixel);
    halo += Highlights(uv - pixel);
    halo += Highlights(uv + float2(pixel.x, -pixel.y));
    halo += Highlights(uv + float2(-pixel.x, pixel.y));

    float luma = dot(scene.rgb, float3(0.2126, 0.7152, 0.0722));
    float3 tint = lerp(float3(0.96, 0.99, 1.04), float3(1.10, 1.035, 0.90), smoothstep(0.12, 0.85, luma));
    float3 grade = scene.rgb * lerp(float3(1.0, 1.0, 1.0), tint, Warmth);
    grade = (grade - 0.5) * Contrast + 0.5;
    grade += (1.0 - saturate(grade)) * halo * (Bloom / 10.0);
    return float4(saturate(grade), scene.a);
}

technique BlockStoryGoldenLight
{
    pass
    {
        VertexShader = FullscreenVS;
        PixelShader = GoldenLightPS;
    }
}
