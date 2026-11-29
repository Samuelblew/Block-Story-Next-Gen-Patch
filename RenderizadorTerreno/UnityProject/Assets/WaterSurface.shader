Shader "BlockStoryMod/Water"
{
    Properties
    {
        _BumpMap ("Water ripples", 2D) = "bump" {}
        _Hue ("Original water tint", Color) = (0.61, 0.88, 0.86, 0.55)
        _horizonColor ("Horizon", Color) = (0.61, 0.71, 0.89, 0)
        _SunLight ("Sky ambient", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
    }
    SubShader
    {
        Tags { "Queue"="Transparent+15" "RenderType"="Transparent" }
        Cull Off
        ZWrite Off
        GrabPass { "_BSWaterScene" }

        Pass
        {
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #pragma multi_compile __ BS_MESH_RT
            #pragma vertex VertWater
            #pragma fragment FragWater
            #include "UnityCG.cginc"
            #include "TerrainAtlas.hlsl"
            #include "WaterOptics.cginc"
            #include "VoxelTrace.cginc"
            #include "MeshQuery.hlsl"

            sampler2D _BSWaterScene, _BumpMap, _BSPlanarReflection;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4 _Hue, _horizonColor, _SunLight, _ThunderColor, _BSSkyLight;
            float _BSWaterImmersion, _BSRenderingReflection;
            float4 _BSPlanarPlane;
            float4x4 _BSPlanarVP;

            struct Input
            {
                float4 vertex : POSITION;
                float4 packed : COLOR;
            };

            struct Varyings
            {
                float4 pos : SV_POSITION;
                float4 grab : TEXCOORD0;
                float4 screen : TEXCOORD1;
                float3 world : TEXCOORD2;
                float3 face : TEXCOORD3;
                float3 lighting : TEXCOORD4;
                float3 view : TEXCOORD5;
                float sky : TEXCOORD6;   // acesso ao ceu gravado no bloco (0 em lugar fechado)
            };

            Varyings VertWater(Input v)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(v.vertex);
                if (_BSRenderingReflection > 0.5)
                    o.pos = float4(0, 0, 2, 1);
                o.grab = ComputeGrabScreenPos(o.pos);
                o.screen = ComputeScreenPos(o.pos);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.view = UnityObjectToViewPos(v.vertex);
                o.face = UnityObjectToWorldNormal(FaceNormal(v.packed));
                float4 baked = frac(v.packed * 4.0);
                o.lighting = baked.rgb + baked.a * _SunLight.rgb;
                o.sky = baked.a;
                return o;
            }

            float Depth(float2 uv)
            {
                return LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
            }

            half3 ReflectedScene(float3 origin, float3 worldReflection, half3 fallback)
            {
                float3 ray = mul((float3x3)UNITY_MATRIX_V, worldReflection);
                float previousGap = 0.0;
                float distanceAlongRay = 0.35;
                [loop]
                for (int i = 0; i < 6; ++i)
                {
                    float3 hit = origin + ray * distanceAlongRay;
                    float4 clip = mul(UNITY_MATRIX_P, float4(hit, 1));
                    if (clip.w <= 0.0)
                        break;
                    float4 screen = ComputeScreenPos(clip);
                    float2 uv = screen.xy / screen.w;
                    if (any(uv < 0.01) || any(uv > 0.99))
                        break;
                    float behind = Depth(uv);
                    float gap = -hit.z - behind;
                    if (i > 0 && previousGap < 0.0 && gap >= 0.0 &&
                        gap < 0.22 + distanceAlongRay * 0.17 && behind < _ProjectionParams.z * 0.995)
                    {
                        float4 screenGrab = ComputeGrabScreenPos(clip);
                        half edge = saturate(min(min(uv.x, 1.0 - uv.x), min(uv.y, 1.0 - uv.y)) * 12.0);
                        return lerp(fallback, tex2D(_BSWaterScene, screenGrab.xy / screenGrab.w).rgb, edge);
                    }
                    previousGap = gap;
                    distanceAlongRay = distanceAlongRay * 1.48 + 0.28;
                }
                return fallback;
            }

            half3 ReflectedHit(float3 world, float3 dir, float travel, half3 fallback, bool foliage)
            {
                float3 hit = world + dir * (0.12 + travel);
                float4 clip = mul(UNITY_MATRIX_VP, float4(hit, 1));
                if (clip.w <= 0.001)
                    return fallback;
                float4 screen = ComputeScreenPos(clip);
                float2 suv = screen.xy / screen.w;
                if (any(suv < 0.01) || any(suv > 0.99))
                    return fallback;
                float hitEye = -mul(UNITY_MATRIX_V, float4(hit, 1)).z;
                float sceneEye = Depth(suv);
                float slack = foliage ? 1.15 : 0.75;
                if (abs(sceneEye - hitEye) < max(slack, hitEye * 0.06))
                {
                    float4 grab = ComputeGrabScreenPos(clip);
                    return tex2D(_BSWaterScene, grab.xy / grab.w).rgb;
                }
                return fallback;
            }

            half4 FragWater(Varyings i) : SV_Target
            {
                float3 face = normalize(i.face);
                float3 towardCamera = normalize(_WorldSpaceCameraPos - i.world);
                float3 tangent = abs(face.y) > 0.5 ? float3(1, 0, 0) : normalize(cross(float3(0, 1, 0), face));
                float3 bitangent = cross(face, tangent);
                float2 p = float2(dot(tangent, i.world), dot(bitangent, i.world));
                float t = _Time.y;
                float2 warp = float2(sin(p.y * 0.19 + t * 0.18), cos(p.x * 0.16 - t * 0.22));
                float2 uvA = (p + warp * 0.75) * 0.16 + t * float2(0.041, 0.021);
                float2 rotated = float2(dot(p, float2(0.79, 0.61)), dot(p, float2(-0.61, 0.79)));
                float2 uvB = (rotated - warp.yx * 0.9) * 0.27 + t * float2(-0.026, 0.037);
                float2 rippleA = UnpackNormal(tex2D(_BumpMap, uvA)).xy;
                float2 rippleB = UnpackNormal(tex2D(_BumpMap, uvB)).xy;
                float2 swell = float2(sin(dot(p, float2(1.2, 0.7)) + warp.x * 1.1 - t * 1.1),
                    cos(dot(p, float2(-0.65, 1.5)) + warp.y * 1.3 + t * 0.9));
                float footprint = max(length(ddx(p)), length(ddy(p)));
                float detail = 1.0 - smoothstep(0.16, 0.65, footprint);
                bool horizontal = abs(face.y) > 0.5;
                float2 slope = WaterWaveSlope(i.world.xz, t, detail);
                float2 swellSlope = horizontal ? float2(slope.x, slope.y * -face.y) : swell * 0.022;
                float2 ripple = (rippleA * 0.11 + rippleB * 0.075) * detail + swellSlope;
                float3 normal = normalize(face + tangent * ripple.x + bitangent * ripple.y);
                if (dot(normal, towardCamera) < 0)
                    normal = -normal;

                float2 uv = i.screen.xy / i.screen.w;
                float2 grabUV = i.grab.xy / i.grab.w;
                float surfaceDepth = -i.view.z;
                float thickness = max(0.0, Depth(uv) - surfaceDepth);
                float2 offset = ripple * min(0.030, thickness * 0.005);
                float2 distorted = saturate(uv + offset);
                if (Depth(distorted) < surfaceDepth + 0.03)
                    offset = 0.0;
                #if UNITY_UV_STARTS_AT_TOP
                offset.y = -offset.y;
                #endif
                grabUV = saturate(grabUV + float2(offset.x, offset.y * _ProjectionParams.x));
                half3 behind = tex2D(_BSWaterScene, grabUV).rgb;

                half underwater = saturate(_BSWaterImmersion);
                half3 tint = max(_Hue.rgb, half3(0.16h, 0.38h, 0.45h));
                half3 waterColor = tint * half3(0.055h, 0.19h, 0.23h);
                waterColor *= lerp(0.42h, 1.12h, saturate(max(i.lighting.r, max(i.lighting.g, i.lighting.b))));
                half3 transmission = exp(-half3(0.30h, 0.105h, 0.060h) * min(thickness, 28.0));
                transmission = lerp(transmission, half3(0.92h, 0.96h, 0.98h), underwater);
                half3 refracted = behind * transmission + waterColor * (1.0h - transmission);

                half facing = saturate(dot(towardCamera, normal));
                half fresnel = AirWaterFresnel(facing, 0.055);
                float3 reflectedRay = reflect(-towardCamera, normal);
                half skyAmount = smoothstep(-0.1h, 0.72h, reflectedRay.y);
                half brightness = lerp(0.36h, 1.0h, saturate(max(_SunLight.r, _SunLight.g)));
                half nightSky = saturate(-_BSSkyLight.w);
                half3 daySky = lerp(_horizonColor.rgb, half3(0.26h, 0.54h, 0.82h), skyAmount) * brightness;
                half3 moonSky = lerp(half3(0.04h, 0.06h, 0.10h), half3(0.38h, 0.50h, 0.74h), skyAmount);
                half3 sky = lerp(daySky, moonSky, nightSky);
                half3 reflection = sky * lerp(0.18h, 1.0h, saturate(max(i.lighting.r, max(i.lighting.g, i.lighting.b)) * 2.0h));
                bool meshReflection;
                float3 reflectedMesh;
                float reflectedDistance;
                bool reflectedFoliage;
                meshReflection = MeshReflect(i.world, reflectedRay, reflection, _BSSkyLight, i.pos.xy, reflectedMesh, reflectedDistance, reflectedFoliage);
                if (meshReflection && underwater < 0.35h && horizontal)
                    reflection = reflectedMesh;
                else if (_BSVoxelTrace > 0.5 && underwater < 0.35h && horizontal)
                    reflection = BSReflection(i.world, reflectedRay, reflection, _BSSkyLight.xyz);
                else if (underwater < 0.35h && horizontal)
                {
                    half planarWeight = 0;
                    float planeGap = abs(i.world.y - _BSPlanarPlane.x);
                    half planeBand = 1.0h - smoothstep(0.6, 2.8, planeGap);
                    if (_BSPlanarPlane.y > 0.5 && planeBand > 0.001h)
                    {
                        float4 projected = mul(_BSPlanarVP, float4(i.world.x, _BSPlanarPlane.x, i.world.z, 1));
                        if (projected.w > 0.001)
                        {
                            float2 planarUV = projected.xy / projected.w * 0.5 + 0.5;
                            #if UNITY_UV_STARTS_AT_TOP
                            planarUV.y = 1.0 - planarUV.y;
                            #endif
                            planarUV += ripple * (0.22 + 0.18 * (1.0h - facing));
                            float2 edge = min(planarUV, 1.0 - planarUV);
                            planarWeight = smoothstep(0.005, 0.065, min(edge.x, edge.y)) * planeBand;
                            reflection = lerp(reflection, tex2D(_BSPlanarReflection, saturate(planarUV)).rgb, planarWeight);
                        }
                    }
                    half screenFade = 1.0h - smoothstep(36.0, 78.0, surfaceDepth);
                    if (planarWeight < 0.85h && screenFade > 0.001h)
                    {
                        half3 screenReflection = ReflectedScene(i.view, reflectedRay, reflection);
                        reflection = lerp(reflection, screenReflection, (1.0h - planarWeight) * screenFade);
                    }
                    fresnel = lerp(fresnel, AirWaterFresnel(facing, 0.12), planarWeight);
                }

                half lightEnergy = abs(_BSSkyLight.w);
                half3 glintTint = _BSSkyLight.w < 0.0 ? half3(0.45h, 0.66h, 1.0h) : half3(1.0h, 0.76h, 0.45h);
                float3 halfway = normalize(towardCamera + _BSSkyLight.xyz + float3(0, 0.0001, 0));
                float alignment = saturate(dot(normal, halfway));
                float roughnessSquared = lerp(0.013, 0.032, saturate(footprint));
                float lobe = 1.0 - alignment * alignment * (1.0 - roughnessSquared);
                // O sol so brilha na agua se a luz chega ali: em lugar fechado o bloco
                // gravou acesso ao ceu zero, e com raios a sombra e testada de verdade.
                // (O acesso ao ceu dos vertices nao serve aqui: a agua junta faces em
                // triangulos enormes e o valor de um canto se espalha pelo triangulo todo.)
                half sunReach = 1.0h;
                #if defined(BS_MESH_RT)
                float blocked = 0;
                uint sunLane = (uint(i.pos.x) & 1u) | ((uint(i.pos.y) & 1u) << 1u);
                if (sunLane == 0 && lightEnergy > 0.001h && _BSSkyLight.y > 0.0)
                    blocked = SceneOccluded(i.world + float3(0, 0.08, 0), _BSSkyLight.xyz, 128) ? 1.0 : 0.0;
                blocked = QuadReadLaneAt(blocked, 0);
                if (_BSMeshRt > 0.5)
                    sunReach = 1.0h - (half)blocked;
                #endif
                half glint = saturate(roughnessSquared * 0.022 / max(lobe * lobe, 0.0001))
                    * saturate(dot(normal, _BSSkyLight.xyz) * 3.0) * lightEnergy * sunReach;
                half3 result = lerp(refracted, reflection, fresnel);
                result += glintTint * glint * 0.72h;
                if (horizontal && towardCamera.y < 0)
                {
                    // The air is visible through a cone set by the water-to-air critical angle.
                    float incoming = saturate(dot(normal, towardCamera));
                    float window = smoothstep(0.63, 0.70, incoming);
                    half3 waterInterior = lerp(waterColor, refracted, 0.42h);
                    half3 fromBelow = lerp(waterInterior, refracted, window);
                    result = lerp(result, fromBelow, underwater);
                }
                if (underwater > 0.2h && surfaceDepth < 3.0)
                    result = lerp(refracted, result, smoothstep(0.2, 2.6, surfaceDepth));
                return half4(lerp(result, _ThunderColor.rgb, _ThunderColor.a), 1);
            }
            ENDHLSL
        }

        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ColorMask 0
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"
            float4 Vert(float4 vertex : POSITION) : SV_POSITION
            {
                return UnityObjectToClipPos(vertex);
            }
            float4 Frag() : SV_Target
            {
                clip(-1);
                return 0;
            }
            ENDHLSL
        }
    }
    Fallback Off
}



