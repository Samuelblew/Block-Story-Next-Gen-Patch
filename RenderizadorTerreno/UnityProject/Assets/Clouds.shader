Shader "Hidden/BlockStoryMod/Clouds"
{
    // Nuvens volumetricas (SkySystem.cs). Passe 0: marcha de raio em meia resolucao
    // -> rgb luz da nuvem (pre-multiplicada), a transmitancia; segundo alvo: distancia
    // da frente da nuvem. Passe 1: compoe na imagem, so onde a nuvem esta na frente
    // da cena (borda de montanha sem halo da meia resolucao).
    SubShader
    {
        ZWrite Off
        ZTest Always
        Cull Off

        HLSLINCLUDE
        #include "UnityCG.cginc"
        #include "CloudCommon.hlsl"
        #include "Atmosphere.hlsl"

        float4x4 _BSCloudInvViewProj;   // clip -> mundo (relativo a camera)
        float4 _BSCloudSunDir;          // xyz direcao a luz principal (sol ou lua)
        float4 _BSCloudSun;             // rgb cor x intensidade da luz principal
        float4 _BSCloudAmbient;         // rgb luz do ceu
        float4 _BSCloudFog;             // rgb neblina, w distancia de meia perda
        float4 _BSHorizonSqueeze;       // como no Horizon.shader
        float4 _BSCloudFrame;           // x quadro, y z tamanho cheio, w 1 = linha 0 e o pe da tela
        Texture2D<float> _CameraDepthTexture;
        float4 _BSCloudForward;         // frente da camera no mundo
        Texture2D _BSCloudColor;
        Texture2D<float> _BSCloudFront;
        SamplerState sampler_linear_clamp;

        struct Varyings
        {
            float4 pos : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings VertFull(uint id : SV_VertexID)
        {
            Varyings o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * 2.0 - 1.0, 0.5, 1.0);
            o.uv = uv;
            #if UNITY_UV_STARTS_AT_TOP
            o.uv.y = 1.0 - o.uv.y;
            #endif
            return o;
        }

        // Tudo em pixels de memoria (SV_Position): o alvo da camera, a profundidade e
        // a textura das nuvens usam a mesma orientacao, seja ela qual for. Para virar
        // direcao no mundo, _BSCloudFrame.w diz se a linha 0 da memoria e o pe da tela
        // (alvo intermediario, o caso com bloom/DLSS) ou o topo.
        float2 FullSize()
        {
            uint w, h;
            _CameraDepthTexture.GetDimensions(w, h);
            return float2(w, h);
        }

        float3 RayDirPixel(float2 fullPixel)
        {
            float2 ndc = fullPixel / FullSize() * 2.0 - 1.0;
            if (_BSCloudFrame.w < 0.5)
                ndc.y = -ndc.y;
            // Matrizes de visao e projecao da camera deste quadro (as mesmas com que a
            // cena acabou de ser desenhada). Projecao invertida a mao: so escala,
            // e o sinal do eixo y fica com _BSCloudFrame.w (a projecao de GPU vira o y
            // quando o alvo e uma textura).
            float4 p = mul(_BSCloudInvViewProj, float4(ndc, 0.5, 1.0));
            return normalize(p.xyz / p.w);
        }

        // Distancia real da cena no pixel (desfaz a compressao do horizonte).
        float SceneDistance(float2 fullPixel, float3 dir)
        {
            int2 px = clamp(int2(fullPixel), 0, int2(FullSize()) - 1);
            float raw = _CameraDepthTexture.Load(int3(px, 0)).r;
            #if defined(UNITY_REVERSED_Z)
            if (raw <= 1e-6)
                return 1e7;
            #else
            if (raw >= 1.0 - 1e-6)
                return 1e7;
            #endif
            float eye = LinearEyeDepth(raw);
            if (_BSHorizonSqueeze.w > 0.5 && eye > _BSHorizonSqueeze.x)
            {
                float start = _BSHorizonSqueeze.x;
                float span = max(_BSHorizonSqueeze.y - start, 1.0);
                float range = max(_BSHorizonSqueeze.z - start, 1.0);
                const float knee = 64.0;
                float t = saturate((eye - start) / span);
                eye = start + knee * (exp(t * log(1.0 + range / knee)) - 1.0);
            }
            float3 forward = normalize(_BSCloudForward.xyz);
            return eye / max(dot(dir, forward), 1e-3);
        }
        float HG(float mu, float g)
        {
            float g2 = g * g;
            return (1.0 - g2) / (12.566 * pow(max(1.0 + g2 - 2.0 * g * mu, 1e-4), 1.5));
        }

        struct MarchOut
        {
            float4 color : SV_Target0;
            float front : SV_Target1;
        };

        MarchOut FragMarch(Varyings i)
        {
            MarchOut o;
            o.color = float4(0, 0, 0, 1);
            o.front = 1e7;
            if (_BSCloudLayer.w < 0.5)
                return o;
            float2 full = i.pos.xy / _BSCloudFrame.yz * FullSize();   // yz: tamanho da textura das nuvens
            float3 dir = RayDirPixel(full);
            float3 eye = _WorldSpaceCameraPos;
            float base = _BSCloudLayer.x, top = _BSCloudLayer.y;
            // Trecho do raio dentro da camada.
            float t0, t1;
            if (abs(dir.y) < 1e-4)
            {
                if (eye.y < base || eye.y > top)
                    return o;
                t0 = 0; t1 = 30000;
            }
            else
            {
                float a = (base - eye.y) / dir.y;
                float b = (top - eye.y) / dir.y;
                t0 = max(min(a, b), 0);
                t1 = max(a, b);
            }
            if (t1 <= 0)
                return o;
            float scene = SceneDistance(full, dir);
            t1 = min(min(t1, scene), t0 + 9000.0);
            if (t1 <= t0)
                return o;

            const int Steps = 48;
            float stepLength = (t1 - t0) / Steps;
            // Ruido intercalado por pixel e quadro: o DLSS/TAA alisa.
            float2 px = i.pos.xy;
            float jitter = frac(52.9829189 * frac(dot(px, float2(0.06711056, 0.00583715)) ));
            float t = t0 + stepLength * jitter;

            // Luz da atmosfera do ceu do mod (Atmosphere.hlsl), em HDR:
            //  - sol (ou lua) filtrado pelo ar: laranja no nascer, nada a noite;
            //  - luz ambiente do ceu acima;
            //  - ao longe a nuvem se funde ao ceu daquela direcao (perspectiva aerea),
            //    entao nem todas ficam da mesma cor ao mesmo tempo.
            float3 sunAt = normalize(_BSSkySun.xyz);
            float3 moonAt = normalize(_BSSkyMoon.xyz);
            float3 skyView, sunT3, moonT3;
            skyView = SkyRadiance(dir, sunT3, moonT3);
            float3 upSun, upMoon;
            float3 skyUp = SkyRadiance(float3(0, 1, 0), upSun, upMoon);
            bool useSun = sunAt.y > -0.05;
            float3 sunDir = useSun ? sunAt : moonAt;
            float3 lightColor = useSun ? sunT3 * 20.0 : moonT3 * 0.06 * 1.2;
            float mu = dot(dir, sunDir);
            float phase = lerp(HG(mu, 0.6), HG(mu, -0.25), 0.3);
            float darkness = saturate(_BSCloudWind.w);
            float3 sun = lightColor * (1.0 - darkness * 0.7);
            float3 ambient = skyUp * 1.6 * (1.0 - darkness * 0.45);

            float transmit = 1.0;
            float3 light = 0;
            float front = 1e7;
            [loop]
            for (int s = 0; s < Steps; s++)
            {
                float3 p = eye + dir * t;
                float coarse = CloudDensity(p, false);
                if (coarse > 0.01)
                {
                    float d = CloudDensity(p, true);
                    if (d > 0.005)
                    {
                        front = min(front, t);
                        float shadow = 0;
                        float ls = (top - base) * 0.12;
                        [unroll]
                        for (int k = 1; k <= 4; k++)
                            shadow += CloudDensity(p + sunDir * (ls * k), false);
                        float sunT = exp(-shadow * ls * lerp(0.07, 0.12, darkness));
                        float powder = 1.0 - exp(-d * 6.0);
                        float h = saturate((p.y - base) / (top - base));
                        // Espalhamento multiplo aproximado: parte do sol chega na sombra.
                        float3 lit = sun * (sunT * phase * lerp(0.6, 1.0, powder) + lerp(0.02, 0.008, darkness) * lerp(0.5, 1.0, sunT))
                            + ambient * lerp(lerp(0.65, 0.28, darkness), 1.05, h * h * (3.0 - 2.0 * h));
                        float extinction = d * lerp(0.09, 0.2, darkness);
                        float stepT = exp(-extinction * stepLength);
                        light += transmit * lit * (1.0 - stepT);
                        transmit *= stepT;
                        if (transmit < 0.02)
                            break;
                    }
                }
                t += stepLength;
            }
            float coverage = 1.0 - transmit;
            if (front < 1e6)
            {
                float fade = exp(-front / 7000.0);
                light = lerp(skyView * coverage, light, fade);
            }
            // Mesmo mapeamento de tom do ceu: a nuvem casa com ele.
            float3 radiance = light / max(coverage, 1e-3);
            light = SkyTonemap(radiance) * coverage;
            o.color = float4(light, transmit);            o.front = front;
            return o;
        }

        float4 FragComposite(Varyings i) : SV_Target
        {
            float2 uv = i.pos.xy / FullSize();   // mesma orientacao de memoria
            float4 c = _BSCloudColor.SampleLevel(sampler_linear_clamp, uv, 0);
            float front = _BSCloudFront.SampleLevel(sampler_linear_clamp, uv, 0);
            float3 dir = RayDirPixel(i.pos.xy);
            float scene = SceneDistance(i.pos.xy, dir);
            // Cena na frente da nuvem (borda fina de montanha): sem nuvem aqui.
            if (scene < front * 0.98)
                return float4(0, 0, 0, 1);
            return c;
        }

        // ---------------------------------------------------------------- chuva e neve
        // Camadas a distancias crescentes ao longo do raio de cada pixel; em cada uma,
        // gotas (ou flocos) presas numa grade do mundo, caindo e inclinadas pelo
        // vento. Paralaxe de verdade, cortadas pela cena na frente, mais fracas sob teto.
        float4 _BSPrecip;        // x quantidade, y neve (0..1), z abrigo (0..1), w tempo
        float4 _BSPrecipLight;   // rgb luz que as gotas refletem
        float4 _BSPrecipWind;    // xz inclinacao (blocos por bloco de queda)

        float PrecipHash(float3 p)
        {
            p = frac(p * float3(0.1031, 0.1030, 0.0973));
            p += dot(p, p.yzx + 33.33);
            return frac((p.x + p.y) * p.z);
        }

        // Camada = cilindro vertical de raio r em volta do jogador. Gotas sao linhas
        // verticais nesse cilindro: no espaco (arco, altura) viram riscos 2D, entao cada
        // camada cobre a tela inteira. A altura e a do mundo (o chao nao arrasta a
        // chuva) e o angulo e o do mundo (girar a camera nao arrasta).
        float PrecipLayer(float arc, float y, float r, float layer, float snow, float time, float slant)
        {
            float circumference = 6.2831853 * r;
            float cellTarget = lerp(0.6, 0.7, snow) * (1.0 + layer * 0.08);
            float n = max(round(circumference / cellTarget), 3.0);
            float cell = circumference / n;            // inteiro de celulas: sem costura
            float speed = lerp(32.0, 2.2, snow);
            float fall = time * speed;
            float yy = y + fall;
            float a = arc;
            float id = floor(a / cell);
            id = id - n * floor(id / n);                // volta completa: mesma celula
            float local = frac(a / cell) - 0.5;
            float h = PrecipHash(float3(id, layer, 1.7));
            if (h > lerp(0.3, 0.45, snow) * (0.4 + 0.6 * _BSPrecip.x))
                return 0;
            float offset = (PrecipHash(float3(id, layer, 9.1)) - 0.5) * 0.7;
            offset += snow * 0.25 * sin(time * 1.3 + h * 40.0);
            float period = lerp(7.0, 3.5, snow);
            float yLocal = frac((yy + h * period * 3.1) / period) * period - period * 0.5;
            // Vento inclina so dentro do proprio risco (antes multiplicava a queda
            // acumulada e dobrava as gotas em U).
            float across = abs((local - offset) * cell - slant * yLocal);
            if (snow > 0.5)
            {
                float radius = 0.04 + 0.03 * h;
                return saturate(1.0 - length(float2(across, yLocal)) / radius);
            }
            float width = 0.012 + 0.006 * h;
            float len = 0.55 + 0.4 * h;
            float along = saturate(1.0 - abs(yLocal) / len);
            return saturate(1.0 - across / width) * along;
        }

        float4 FragPrecip(Varyings i) : SV_Target
        {
            // Abrigo do jogo conta folhas e blocos em volta: so teto cheio apaga a chuva.
            float sheltered = saturate(_BSPrecip.z);
            float amount = saturate(_BSPrecip.x) * (1.0 - sheltered * sheltered * 0.9);
            if (amount <= 0.001)
                return 0;
            float3 dir = RayDirPixel(i.pos.xy);
            float scene = SceneDistance(i.pos.xy, dir);
            float horizontal = length(dir.xz);
            // Olhando muito para cima ou para baixo os cilindros aparecem de lado (arcos):
            // a chuva some suave nesses angulos.
            float steep = smoothstep(0.35, 0.7, horizontal);
            if (steep <= 0.001)
                return 0;
            float3 eye = _WorldSpaceCameraPos;
            float snow = saturate(_BSPrecip.y);
            float time = _BSPrecip.w;
            float theta = atan2(dir.z, dir.x);
            // Vento: componente tangente ao cilindro nesta direcao.
            float2 tangent = float2(-dir.z, dir.x) / horizontal;
            float slant = dot(_BSPrecipWind.xz, tangent);
            float cover = 0;
            const int Layers = 7;
            float r = 2.2;
            [loop]
            for (int l = 0; l < Layers; l++)
            {
                float t = r / horizontal;
                if (t >= scene)
                    break;
                float y = eye.y + dir.y * t;
                float c = PrecipLayer(theta * r, y, r, l * 13.0, snow, time, slant);
                cover += c * (1.0 - cover) * lerp(0.9, 0.35, l / (float)Layers);
                r *= 1.65;
            }
            float alpha = saturate(cover * amount * steep * lerp(0.6, 0.85, snow));
            float3 tint = max(_BSPrecipLight.rgb, 0.08) * lerp(1.15, 1.3, snow);
            return float4(tint, alpha);
        }
        ENDHLSL

        Pass
        {
            HLSLPROGRAM
            #pragma vertex VertFull
            #pragma fragment FragMarch
            #pragma target 4.5
            ENDHLSL
        }

        Pass
        {
            // destino = nuvem + destino * transmitancia
            Blend One SrcAlpha
            HLSLPROGRAM
            #pragma vertex VertFull
            #pragma fragment FragComposite
            #pragma target 4.5
            ENDHLSL
        }

        Pass
        {
            // Chuva e neve por cima da cena.
            Blend SrcAlpha OneMinusSrcAlpha
            HLSLPROGRAM
            #pragma vertex VertFull
            #pragma fragment FragPrecip
            #pragma target 4.5
            ENDHLSL
        }
    }
    Fallback Off
}
