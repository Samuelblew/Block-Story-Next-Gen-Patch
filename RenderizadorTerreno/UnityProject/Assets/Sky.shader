Shader "BlockStoryMod/Sky"
{
    // Substitui o material da esfera do ceu do jogo (DayTimeManager.skyMaterial).
    // Ceu por dispersao (Rayleigh + Mie), disco do sol, lua com fases, estrelas e a
    // passagem para o espaco. Le os mesmos parametros que o jogo escreve no material
    // original: _FogColor, _SpaceTransition, _DepthHue (caverna), _WaterHue.
    Properties
    {
        _FogColor ("Fog", Color) = (0.6, 0.7, 0.8, 1)
        _SpaceTransition ("Space", Float) = 0
        _DepthHue ("Depth hue", Color) = (0, 0, 0, 0)
        _WaterHue ("Water hue", Color) = (0, 0, 0, 0)
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off
        ZWrite Off

        Pass
        {
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma target 4.5
            #include "UnityCG.cginc"
            #include "CloudCommon.hlsl"

            float4 _FogColor, _DepthHue, _WaterHue;
            float _SpaceTransition;

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float3 world : TEXCOORD0;
            };

            Varyings Vert(float4 vertex : POSITION)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(vertex);
                // No fundo: atras de tudo, sem depender do raio da esfera.
                #if defined(UNITY_REVERSED_Z)
                o.pos.z = o.pos.w * 1e-6;
                #else
                o.pos.z = o.pos.w * (1.0 - 1e-6);
                #endif
                o.world = mul(unity_ObjectToWorld, vertex).xyz;
                return o;
            }

            #include "Atmosphere.hlsl"

            // ------------------------------------------------------------------
            float Hash31(float3 p)
            {
                p = frac(p * 0.3183099 + 0.1);
                p *= 17.0;
                return frac(p.x * p.y * p.z * (p.x + p.y + p.z));
            }

            float3 Stars(float3 dir)
            {
                // Gira com o ceu do jogo (mesmo eixo X da esfera).
                float a = _BSSkyStars.x;
                float c = cos(a), s = sin(a);
                float3 d = float3(dir.x, c * dir.y - s * dir.z, s * dir.y + c * dir.z);
                float3 result = 0;
                [unroll]
                for (int layer = 0; layer < 2; layer++)
                {
                    float scale = layer == 0 ? 180.0 : 420.0;
                    float3 cell = floor(d * scale);
                    float h = Hash31(cell + layer * 71.0);
                    if (h > 0.985 - layer * 0.006)
                    {
                        float3 center = (cell + 0.5 + (float3(Hash31(cell + 3.1), Hash31(cell + 7.7), Hash31(cell + 1.3)) - 0.5) * 0.6) / scale;
                        float dist = length(normalize(center) - d) * scale;
                        float bright = pow(saturate(1.0 - dist * 1.6), 3.0) * (0.4 + 0.6 * frac(h * 97.0));
                        float twinkle = 0.75 + 0.25 * sin(_Time.y * (2.0 + frac(h * 53.0) * 4.0) + h * 40.0);
                        float3 tint = lerp(float3(0.75, 0.82, 1.0), float3(1.0, 0.86, 0.7), frac(h * 13.0));
                        result += tint * bright * twinkle * (layer == 0 ? 1.0 : 0.5);
                    }
                }
                return result;
            }

            float3 Moon(float3 dir, float3 moonDir, float phase, float3 sunDir)
            {
                const float radius = 0.022;
                float3 axisX = normalize(cross(float3(0, 1, 0.001), moonDir));
                float3 axisY = cross(moonDir, axisX);
                float2 uv = float2(dot(dir, axisX), dot(dir, axisY)) / radius;
                float r2 = dot(uv, uv);
                if (dot(dir, moonDir) <= 0 || r2 > 1.0)
                    return 0;
                float3 n = float3(uv, sqrt(1.0 - r2));
                // Fase: luz vindo de um "sol" que gira em volta da lua conforme os dias.
                float angle = (phase - 0.5) * 6.2831853;
                float3 light = float3(sin(angle), 0, cos(angle));
                float lit = saturate(dot(n, light) * 4.0 + 0.05);
                float mare = CloudValue2(uv * 2.6 + 3.0) * 0.6 + CloudValue2(uv * 6.0) * 0.4;
                float3 albedo = lerp(float3(0.55, 0.56, 0.6), float3(0.92, 0.92, 0.9), smoothstep(0.35, 0.65, mare));
                float edge = smoothstep(1.0, 0.92, r2);
                return albedo * (lit * 1.3 + 0.025) * edge;
            }

            // ------------------------------------------------------------------
            // Ceu do espaco: sem ar. O sol e a luz fixa do espaco (spaceLight), sem
            // dispersao: disco nitido com coroa. Estrelas em toda volta (tambem
            // abaixo do horizonte, as ilhas flutuam no vazio), faixa da galaxia com
            // nebulosa e a lua iluminada por esse sol.
            float3 StarDir(float3 dir)
            {
                float a = _BSSkyStars.x;
                float c = cos(a), s = sin(a);
                return float3(dir.x, c * dir.y - s * dir.z, s * dir.y + c * dir.z);
            }

            float Nebula(float3 d)
            {
                float n = CloudValue3(d * 3.0) * 0.5 + CloudValue3(d * 7.0 + 11.0) * 0.3 + CloudValue3(d * 17.0 + 5.0) * 0.2;
                return n;
            }

            float3 SpaceMoon(float3 dir, float3 moonDir, float3 sunDir)
            {
                const float radius = 0.03;
                float3 axisX = normalize(cross(float3(0, 1, 0.001), moonDir));
                float3 axisY = cross(moonDir, axisX);
                float2 uv = float2(dot(dir, axisX), dot(dir, axisY)) / radius;
                float r2 = dot(uv, uv);
                if (dot(dir, moonDir) <= 0 || r2 > 1.0)
                    return 0;
                // Normal da esfera em mundo (o lado visivel olha para a camera).
                float3 n = axisX * uv.x + axisY * uv.y - moonDir * sqrt(1.0 - r2);
                float lit = saturate(dot(n, sunDir) * 3.0 + 0.02);
                float mare = CloudValue2(uv * 2.6 + 3.0) * 0.6 + CloudValue2(uv * 6.0) * 0.4;
                float3 albedo = lerp(float3(0.5, 0.51, 0.55), float3(0.9, 0.9, 0.88), smoothstep(0.35, 0.65, mare));
                return albedo * (lit * 1.4 + 0.015) * smoothstep(1.0, 0.94, r2);
            }

            float3 SpaceSky(float3 dir, float3 moonDir)
            {
                float3 d = StarDir(dir);
                // Faixa da galaxia: um plano inclinado, mais denso e com nebulosa.
                float3 plane = normalize(float3(0.35, 0.82, 0.45));
                float across = dot(d, plane);
                float band = exp(-across * across * 18.0);
                float cloud = Nebula(d);
                float dust = smoothstep(0.42, 0.75, cloud);
                float3 nebulaColor = lerp(float3(0.10, 0.05, 0.16), float3(0.05, 0.10, 0.18), smoothstep(0.3, 0.7, Nebula(d * 0.7 + 3.0)));
                float3 color = float3(0.0012, 0.001, 0.003);
                color += nebulaColor * band * (0.25 + dust * 0.75) * 0.22;
                // Poeira escura cortando a faixa.
                color *= 1.0 - band * smoothstep(0.55, 0.8, Nebula(d * 2.3 + 7.0)) * 0.6;
                color += Stars(dir) * (1.3 + band * 1.2);

                float3 sunDir = normalize(_BSSkySpace.xyz);
                float sunOn = saturate(_BSSkySpace.w * 4.0);
                float3 tint = max(_BSSkySpaceColor.rgb, 0.0001);
                tint /= max(max(tint.r, tint.g), tint.b);
                float mu = dot(dir, sunDir);
                float disc = smoothstep(0.99985, 0.99993, mu);
                float corona = pow(saturate(mu), 3000.0) * 3.0 + pow(saturate(mu), 300.0) * 0.35
                    + pow(saturate(mu), 40.0) * 0.04 + pow(saturate(mu), 6.0) * 0.012;
                color += (disc * 8.0 + corona) * lerp(float3(1.0, 0.97, 0.92), tint, 0.35) * sunOn;
                color += SpaceMoon(dir, moonDir, sunOn > 0.01 ? sunDir : normalize(_BSSkySun.xyz));
                return color;
            }

            float4 Frag(Varyings i) : SV_Target
            {
                float3 dir = normalize(i.world - _WorldSpaceCameraPos);
                float3 sunDir = normalize(_BSSkySun.xyz);
                float3 moonDir = normalize(_BSSkyMoon.xyz);

                // Dia: dispersao com o sol. Noite: a mesma conta com a lua, fraca e fria.
                float3 sunTransmit = 0, moonTransmit = 0;
                float3 day = 0, night = 0;
                if (sunDir.y > -0.3)
                    day = Scatter(dir, sunDir, float3(20, 20, 20), sunTransmit);
                if (sunDir.y < 0.12)
                    night = Scatter(dir, moonDir, float3(0.06, 0.075, 0.11), moonTransmit) * saturate((0.12 - sunDir.y) * 8.0);
                float3 sky = day + night + float3(0.0015, 0.002, 0.004);

                // Disco do sol (ja atenuado pela atmosfera).
                float mu = dot(dir, sunDir);
                float disc = smoothstep(0.99985, 0.99993, mu);
                float glow = pow(saturate(mu), 900.0) * 0.6;
                float horizonCut = smoothstep(-0.02, 0.01, dir.y);
                sky += sunTransmit * (disc * 60.0 + glow * 4.0) * horizonCut;

                float exposure = max(_BSSkyStars.y, 0.1);
                float3 color = 1.0 - exp(-sky * exposure);

                float darkness = 1.0 - saturate(max(sunDir.y + 0.1, 0) * 6.0);
                float3 stars = Stars(dir) * darkness * horizonCut;
                float3 moon = Moon(dir, moonDir, _BSSkyMoon.w, sunDir) * horizonCut;

                // Nublado: o ceu acinzenta e as estrelas somem.
                float overcast = saturate(_BSCloudLayer.z * 1.2 - 0.25);
                float grey = dot(color, float3(0.3, 0.55, 0.15));
                color = lerp(color, grey.xxx * float3(0.95, 0.97, 1.0), overcast * 0.65);
                stars *= 1.0 - overcast;
                moon *= 1.0 - overcast * 0.8;
                color += stars + moon;

                // Abaixo do horizonte: a cor da neblina do jogo (casa com o horizonte DH).
                float below = smoothstep(0.02, -0.12, dir.y);
                color = lerp(color, _FogColor.rgb, below);
                // Faixa perto do horizonte puxada para a neblina (sem costura com o terreno).
                float band = exp(-max(dir.y, 0) * 14.0) * 0.45;
                color = lerp(color, _FogColor.rgb, band * (1.0 - below));

                // Espaco: ceu proprio (sem ar, sol da spaceLight), em toda a volta.
                float space = saturate(_SpaceTransition);
                if (space > 0.001)
                    color = lerp(color, SpaceSky(dir, moonDir), space);

                // Caverna e debaixo d'agua: como o jogo.
                color = lerp(color, _DepthHue.rgb, saturate(_DepthHue.a));
                color = lerp(color, _WaterHue.rgb, saturate(_WaterHue.a));
                return float4(color, 1);
            }
            ENDHLSL
        }
    }
    Fallback Off
}
