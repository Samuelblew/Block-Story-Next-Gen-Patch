Shader "BlockStory/Water"
{
    Properties
    {
        _BumpMap ("Water ripples", 2D) = "bump" {}
        _Hue ("Water tint", Color) = (0.61, 0.88, 0.86, 0.55)
        _horizonColor ("Horizon", Color) = (0.61, 0.71, 0.89, 0)
        _SunLight ("Sky ambient", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _TorchColor ("Torch", Color) = (0, 0, 0, 0)
        _TorchIntensity ("Torch intensity", Float) = 0
        _TorchExtraDistance ("Torch distance", Float) = 0
        _Fade ("Chunk fade", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="Transparent+15" "RenderType"="Transparent" }
        Cull Off
        ZWrite Off
        GrabPass { "_BSWaterGrab" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"
            #include "BlockStoryAtlas.hlsl"
            #include "BlockStoryLight.hlsl"

            sampler2D _BSWaterGrab, _BumpMap;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4 _Hue, _horizonColor;

            struct Attributes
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
            };

            Varyings Vert(Attributes v)
            {
                Varyings o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.grab = ComputeGrabScreenPos(o.pos);
                o.screen = ComputeScreenPos(o.pos);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.view = UnityObjectToViewPos(v.vertex);
                o.face = UnityObjectToWorldNormal(FaceNormal(v.packed));
                float4 baked = frac(v.packed * 4.0);
                o.lighting = baked.rgb + baked.a * max(_SunLight.rgb, 0);
                return o;
            }

            float SceneDepth(float2 uv)
            {
                return LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
            }

            float AirWaterFresnel(float cosine)
            {
                float grazing = 1.0 - saturate(cosine);
                float powered = grazing * grazing * grazing * grazing * grazing;
                return 0.02 + 0.98 * powered;
            }

            half4 Frag(Varyings i) : SV_Target
            {
                float3 face = SafeDirection(i.face);
                float3 towardCamera = SafeDirection(_WorldSpaceCameraPos - i.world);
                float3 tangent = abs(face.y) > 0.5 ? float3(1, 0, 0) : SafeDirection(cross(float3(0, 1, 0), face));
                float3 bitangent = cross(face, tangent);
                float2 p = float2(dot(tangent, i.world), dot(bitangent, i.world));
                float time = _Time.y;
                float2 uvA = p * 0.16 + time * float2(0.041, 0.021);
                float2 uvB = float2(dot(p, float2(0.79, 0.61)), dot(p, float2(-0.61, 0.79))) * 0.27 + time * float2(-0.026, 0.037);
                float2 ripple = UnpackNormal(tex2D(_BumpMap, uvA)).xy * 0.08 + UnpackNormal(tex2D(_BumpMap, uvB)).xy * 0.05;
                float3 normal = SafeDirection(face + tangent * ripple.x + bitangent * ripple.y);
                if (dot(normal, towardCamera) < 0)
                    normal = -normal;

                float2 uv = i.screen.xy / i.screen.w;
                float surfaceDepth = max(-i.view.z, 0.05);
                float thickness = max(0.0, SceneDepth(uv) - surfaceDepth);
                float2 offset = ripple * min(0.028, thickness * 0.004);
                float2 grabUV = i.grab.xy / i.grab.w;
                #if UNITY_UV_STARTS_AT_TOP
                offset.y = -offset.y;
                #endif
                grabUV = saturate(grabUV + float2(offset.x, offset.y * _ProjectionParams.x));
                half3 behind = tex2D(_BSWaterGrab, grabUV).rgb;

                half light = saturate(max(i.lighting.r, max(i.lighting.g, i.lighting.b)));
                half3 tint = max(_Hue.rgb, half3(0.16h, 0.38h, 0.45h));
                half3 waterColor = tint * half3(0.055h, 0.19h, 0.23h) * lerp(0.55h, 1.05h, light);
                half3 transmission = exp(-half3(0.30h, 0.105h, 0.060h) * min(thickness, 28.0));
                half3 refracted = behind * transmission + waterColor * (1.0h - transmission);

                half facing = saturate(dot(towardCamera, normal));
                half fresnel = AirWaterFresnel(facing);
                float3 reflectedRay = reflect(-towardCamera, normal);
                half skyAmount = smoothstep(-0.1h, 0.72h, reflectedRay.y);
                half3 sky = lerp(_horizonColor.rgb, half3(0.26h, 0.54h, 0.82h), skyAmount);
                sky *= lerp(0.36h, 1.0h, saturate(max(_SunLight.r, _SunLight.g)));
                half3 reflection = sky * lerp(0.25h, 1.0h, light);
                half3 color = lerp(refracted, reflection, fresnel * 0.85h);

                half3 sunDir = _BSSkyLight.xyz;
                half sunEnergy = abs(_BSSkyLight.w);
                if (sunEnergy > 0.01h)
                {
                    half3 glintTint = _BSSkyLight.w < 0 ? half3(0.45h, 0.66h, 1) : half3(1, 0.76h, 0.45h);
                    half3 halfway = SafeDirection(towardCamera + sunDir);
                    half alignment = saturate(dot(normal, halfway));
                    half glint = pow(alignment, 180) * saturate(dot(normal, sunDir) * 3) * sunEnergy;
                    color += glintTint * glint * 0.45h;
                }
                return half4(Finish(color), 1);
            }
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            ColorMask 0
            ZWrite Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"
            float4 Vert(float4 vertex : POSITION) : SV_POSITION { return UnityObjectToClipPos(vertex); }
            half4 Frag() : SV_Target { clip(-1); return 0; }
            ENDHLSL
        }
    }
    Fallback Off
}
