Shader "Hidden/BlockStoryMod/TerrainBloom"
{
    Properties
    {
        [HideInInspector] _MainTex ("Scene", 2D) = "black" {}
        [HideInInspector] _BloomTex ("Bloom", 2D) = "black" {}
        [HideInInspector] _WaterScatterTex ("Water scattering", 2D) = "black" {}
        [HideInInspector] _BlurAxis ("Blur direction", Vector) = (0, 0, 0, 0)
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        CGINCLUDE
        #include "UnityCG.cginc"
        sampler2D _MainTex, _BloomTex, _WaterScatterTex, _AirShaftTex;
        float4 _WaterScatterSize;
        float4 _BSSunScreen;
        float _AirShaftWeight;
        sampler2D _BSCloudColor;     // passe de nuvens: a = transmitancia
        float4 _BSCloudLayer;
        float4 _MainTex_TexelSize;
        float4 _BlurAxis;
        #include "WaterOptics.cginc"
        UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
        float4 _BSWaterProjection;
        float _BSWaterImmersion;
        float4 _BSSkyLight, _BSWaterSurface;
        float4x4 _BSWaterCameraToWorld;
        static const float3 WaterExtinction = float3(0.162, 0.079, 0.050);

        float EyeDepth(float2 uv)
        {
            #if UNITY_UV_STARTS_AT_TOP
            if (_MainTex_TexelSize.y < 0)
                uv.y = 1.0 - uv.y;
            #endif
            return LinearEyeDepth(SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv));
        }

        float3 ViewPoint(float2 uv, float depth)
        {
            return float3((uv * 2.0 - 1.0) * depth / max(_BSWaterProjection.xy, 0.01), depth);
        }

        float3 RefractedSun()
        {
            float2 horizontal = _BSSkyLight.xz / 1.333;
            return float3(horizontal.x, sqrt(max(0.01, 1.0 - dot(horizontal, horizontal))), horizontal.y);
        }

        float WaterPathLength(float3 ray, float objectDistance)
        {
            float path = min(objectDistance, 90.0);
            if (_BSWaterSurface.z > 0.5 && ray.y > 0.001)
                path = min(path, _BSWaterSurface.y / ray.y);
            return path;
        }

        float3 UnderwaterShafts(float3 origin, float3 ray, float distanceInWater, float3 sunlight, float daylight)
        {
            if (daylight < 0.01h || _BSWaterSurface.z < 0.5 || _BSSkyLight.y <= 0.01)
                return 0;

            float2 surfaceSlope = sunlight.xz / sunlight.y;
            float stepLength = min(distanceInWater, 32.0) / 10.0;
            float t = _Time.y;
            float3 shafts = 0;
            float3 stepTransmission = exp(-WaterExtinction * stepLength);
            float3 viewTransmission = sqrt(stepTransmission);
            float3 segment = (1.0 - stepTransmission) / WaterExtinction;
            [loop]
            for (int sampleIndex = 0; sampleIndex < 10; ++sampleIndex)
            {
                float distanceToEye = (sampleIndex + 0.5) * stepLength;
                float3 samplePosition = origin + ray * distanceToEye;
                float depthBelowSurface = max(0, _BSWaterSurface.x - samplePosition.y);
                float2 entry = samplePosition.xz + depthBelowSurface * surfaceSlope;
                float detail = 1.0 - smoothstep(1.0, 6.0, depthBelowSurface + stepLength * 0.4);
                float focus = WaterWaveFocus(entry, t, detail);
                float3 incoming = exp(-WaterExtinction * (depthBelowSurface / sunlight.y));
                shafts += focus * incoming * viewTransmission;
                viewTransmission *= stepTransmission;
            }
            float phase = 1.0 + 0.32 * 0.32 - 0.64 * dot(ray, sunlight);
            float scattering = lerp(0.35, 0.92, saturate(0.35 * rsqrt(phase) / phase));
            float energy = sqrt(daylight) * smoothstep(0.01, 0.21, _BSSkyLight.y);
            return shafts * segment * float3(0.042, 0.069, 0.065) * (scattering * energy);
        }

        half4 GatherWaterScatter(v2f_img i) : SV_Target
        {
            float3 view = ViewPoint(i.uv, min(EyeDepth(i.uv), 100.0));
            float3 travel = mul((float3x3)_BSWaterCameraToWorld, float3(view.xy, -view.z));
            float objectDistance = max(length(travel), 0.001);
            float3 ray = travel / objectDistance;
            float path = min(32.0, WaterPathLength(ray, objectDistance));
            float3 shafts = UnderwaterShafts(_BSWaterCameraToWorld._m03_m13_m23,
                ray, path, RefractedSun(), abs(_BSSkyLight.w));
            if (_BSSkyLight.w < 0.0)
                shafts *= float3(0.55, 0.72, 1.15);
            return half4(shafts, path / 32.0);
        }

        float3 SampleWaterScatter(float2 uv, float waterDistance)
        {
            float2 grid = uv * _WaterScatterSize.zw - 0.5;
            float2 corner = (floor(grid) + 0.5) * _WaterScatterSize.xy;
            float2 offset = frac(grid);
            float4 bilinear = float4((1.0 - offset.x) * (1.0 - offset.y), offset.x * (1.0 - offset.y),
                (1.0 - offset.x) * offset.y, offset.x * offset.y);
            float4 a = tex2D(_WaterScatterTex, corner);
            float4 b = tex2D(_WaterScatterTex, corner + float2(_WaterScatterSize.x, 0));
            float4 c = tex2D(_WaterScatterTex, corner + float2(0, _WaterScatterSize.y));
            float4 d = tex2D(_WaterScatterTex, corner + _WaterScatterSize.xy);
            float4 distanceError = abs(float4(a.a, b.a, c.a, d.a) * 32.0 - min(32.0, waterDistance));
            float4 weights = bilinear * (1.0 - smoothstep(0.65, 3.0, distanceError));
            return (a.rgb * weights.x + b.rgb * weights.y + c.rgb * weights.z + d.rgb * weights.w)
                / max(dot(weights, float4(1, 1, 1, 1)), 0.01);
        }

        half3 UnderwaterGrade(float2 uv, half3 color)
        {
            float depth = min(EyeDepth(uv), 100.0);
            float3 view = ViewPoint(uv, depth);
            float3 world = mul(_BSWaterCameraToWorld, float4(view.xy, -view.z, 1)).xyz;
            float3 origin = _BSWaterCameraToWorld._m03_m13_m23;
            float3 travel = world - origin;
            float objectDistance = max(length(travel), 0.001);
            float3 ray = travel / objectDistance;
            float waterDistance = WaterPathLength(ray, objectDistance);

            half daylight = saturate(_BSSkyLight.w);
            half moonlight = saturate(-_BSSkyLight.w);
            float midDepth = max(0, _BSWaterSurface.y - ray.y * waterDistance * 0.5);
            half overhead = _BSWaterSurface.z > 0.5 ? exp(-midDepth * 0.055) : 0.25h;
            float3 transmission = exp(-WaterExtinction * waterDistance);
            half angular = saturate(dot(ray, _BSSkyLight.xyz) * 0.5h + 0.5h);
            half3 ambient = lerp(half3(0.008h, 0.033h, 0.053h),
                half3(0.045h, 0.185h, 0.227h), daylight * overhead);
            ambient += half3(0.025h, 0.075h, 0.095h) * daylight * overhead * angular * angular;
            ambient += half3(0.003h, 0.010h, 0.021h) * moonlight * overhead;

            float3 water = color * transmission + ambient * (1.0 - transmission);
            if (_BSWaterSurface.z > 0.5 && daylight > 0.01)
            {
                float depthBelowSurface = _BSWaterSurface.x - world.y;
                if (depthBelowSurface > 0.08 && depth < _BSWaterProjection.z * 0.99 && objectDistance < 25.0)
                {
                    float3 sunlight = RefractedSun();
                    float2 entry = world.xz + depthBelowSurface * sunlight.xz / sunlight.y;
                    float detail = 1.0 - smoothstep(3.0, 14.0, depthBelowSurface + objectDistance * 0.3);
                    float focus = WaterWaveFocus(entry, _Time.y, detail);
                    float caustic = focus * focus * exp(-depthBelowSurface * 0.16) * daylight
                        * exp(-objectDistance * 0.04);
                    water += color * transmission * caustic * float3(0.29, 0.57, 0.47);
                }
                if (_WaterScatterSize.z > 0)
                    water += SampleWaterScatter(uv, waterDistance);
            }
            return lerp(color, water, saturate(_BSWaterImmersion));
        }

        half4 AirShafts(v2f_img i) : SV_Target
        {
            float2 sun = _BSSunScreen.xy;
            if (_BSSunScreen.z < 0.5 || _BSSunScreen.w < 0.12 || _BSWaterImmersion > 0.2)
                return 0;
            float outside = max(max(-sun.x, sun.x - 1.0), max(-sun.y, sun.y - 1.0));
            half presence = saturate(1.0 - outside);
            if (presence <= 0.001)
                return 0;
            // Feixes: marcha da tela ate o sol somando o ceu livre. Blocos, folhas e
            // nuvens (transmitancia do passe de nuvens) tapam; a luz que passa pelos
            // buracos vira raios.
            const int Samples = 20;
            float2 delta = (sun - i.uv) * (0.85 / Samples);
            float jitter = frac(52.9829189 * frac(dot(i.uv * _ScreenParams.xy, float2(0.06711056, 0.00583715))));
            float2 uv = i.uv + delta * jitter;
            half light = 0;
            half weight = 1.0h;
            [loop]
            for (int sampleIndex = 0; sampleIndex < Samples; sampleIndex++)
            {
                float2 at = saturate(uv);
                float depth = EyeDepth(at);
                half sky = smoothstep(_BSWaterProjection.z * 0.93, _BSWaterProjection.z * 0.995, depth);
                if (_BSCloudLayer.w > 0.5)
                    sky *= (half)tex2Dlod(_BSCloudColor, float4(at, 0, 0)).a;
                light += sky * weight;
                weight *= 0.93h;
                uv += delta;
            }
            // Perto do sol o brilho e forte; longe, so os feixes.
            half falloff = saturate(1.0h - length((i.uv - sun) * float2(_ScreenParams.x / _ScreenParams.y, 1.0)) * 0.9h);
            half3 tint = _BSSkyLight.w < 0.0 ? half3(0.55h, 0.70h, 1.0h) : half3(1.0h, 0.80h, 0.55h);
            return half4(tint * saturate(light * 0.11h) * falloff * presence, 1);
        }

        half4 Extract(v2f_img i) : SV_Target
        {
            float2 spread = abs(_MainTex_TexelSize.xy) * 1.5;
            half3 color = (tex2D(_MainTex, i.uv + spread).rgb
                + tex2D(_MainTex, i.uv - spread).rgb
                + tex2D(_MainTex, i.uv + spread * float2(1,-1)).rgb
                + tex2D(_MainTex, i.uv + spread * float2(-1,1)).rgb) * 0.25h;
            half peak = max(color.r, max(color.g, color.b));
            half day = saturate(_BSSkyLight.w);
            half night = saturate(-_BSSkyLight.w);
            half celestial = max(day, night);
            half threshold = lerp(0.78h, lerp(0.52h, 0.58h, night), celestial);
            half response = smoothstep(threshold, threshold + 0.22h, peak);
            half3 glow = color * response * lerp(1.0h, 0.62h, night);
            return half4(glow, 1);
        }

        half4 Blur(v2f_img i) : SV_Target
        {
            half3 result = tex2D(_MainTex, i.uv).rgb * 0.227027h;
            result += (tex2D(_MainTex, i.uv + _BlurAxis.xy * 1.384615).rgb
                + tex2D(_MainTex, i.uv - _BlurAxis.xy * 1.384615).rgb) * 0.316216h;
            result += (tex2D(_MainTex, i.uv + _BlurAxis.xy * 3.230769).rgb
                + tex2D(_MainTex, i.uv - _BlurAxis.xy * 3.230769).rgb) * 0.070270h;
            return half4(result, 1);
        }

        half4 Combine(v2f_img i) : SV_Target
        {
            half4 scene = tex2D(_MainTex, i.uv);
            float2 bloomUV = i.uv;
            #if UNITY_UV_STARTS_AT_TOP
            if (_MainTex_TexelSize.y < 0)
                bloomUV.y = 1.0 - bloomUV.y;
            #endif
            half3 glow = tex2D(_BloomTex, bloomUV).rgb * 0.34h;
            half3 color = scene.rgb + glow * (1.0h - saturate(scene.rgb) * 0.6h);
            if (_AirShaftWeight > 0.001)
                color += tex2D(_AirShaftTex, bloomUV).rgb * _AirShaftWeight;
            if (_BSWaterImmersion > 0.001)
                color = UnderwaterGrade(i.uv, color);
            return half4(color, scene.a);
        }
        ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Extract
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment Blur
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma target 3.0
            #pragma fragment Combine
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment GatherWaterScatter
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma target 3.0
            #pragma vertex vert_img
            #pragma fragment AirShafts
            ENDCG
        }
    }
    Fallback Off
}




