Shader "BlockStory/Leaves"
{
    Properties
    {
        _MainTex ("Albedo atlas", 2D) = "white" {}
        _NormalAtlas ("Normal atlas", 2D) = "bump" {}
        _SpecAtlas ("Specular atlas", 2D) = "black" {}
        _SunLight ("Existing sky lighting", Color) = (0.78, 0.78, 0.78, 1)
        _ThunderColor ("Weather", Color) = (1, 1, 1, 0)
        _TorchColor ("Torch", Color) = (1, 0.72, 0.38, 1)
        _TorchIntensity ("Torch intensity", Float) = 0
        _TorchExtraDistance ("Torch distance", Float) = 3
        _Cutoff ("Alpha cutoff", Range(0, 1)) = 0.5
        _WindStrength ("Wind strength", Float) = 0.6
        _WindSpeed ("Wind speed", Float) = 3.5
        _WindDirection ("Wind direction", Vector) = (1, 0, 0, 0)
        _SwayHorizontal ("Horizontal sway", Float) = 0.03
        _SwayVertical ("Vertical sway", Float) = 0.03
        _Fade ("Chunk fade", Float) = 1
    }

    SubShader
    {
        Tags { "Queue"="AlphaTest" "RenderType"="TransparentCutout" }

        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Cull Off
            HLSLPROGRAM
            #pragma target 6.5
            #pragma require inlineraytracing
            #define BS_CUTOUT 1
            #pragma multi_compile __ BS_MESH_RT
            #pragma multi_compile_fwdbase
            #pragma vertex Vert
            #pragma fragment FragBase
            #include "BlockStoryTerrain.hlsl"
            ENDHLSL
        }

        Pass
        {
            Tags { "LightMode"="ShadowCaster" }
            Cull Off
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex ShadowVert
            #pragma fragment ShadowFrag
            #include "UnityCG.cginc"
            #include "BlockStoryAtlas.hlsl"
            #include "BlockStoryWind.hlsl"

            Texture2D _MainTex;
            SamplerState sampler_MainTex;
            float4 _MainTex_ST;

            struct ShadowAttributes
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
                float2 sway : TEXCOORD2;
                float4 color : COLOR;
            };

            struct ShadowVaryings
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            ShadowVaryings ShadowVert(ShadowAttributes v)
            {
                ShadowVaryings o;
                float3 normal = FaceNormal(v.color);
                float2 face = FaceCoordinates(v.vertex.xyz, normal);
                v.vertex.xyz = VegetationPosition(v.vertex.xyz, v.sway, 1.0);
                o.pos = UnityApplyLinearShadowBias(UnityClipSpaceShadowCasterPos(v.vertex, normal));
                o.uv = TileOrigin(v.uv.y, _MainTex_ST) + frac(face) * _MainTex_ST.xy;
                return o;
            }

            half4 ShadowFrag(ShadowVaryings i) : SV_Target
            {
                clip(_MainTex.Sample(sampler_MainTex, i.uv).a - _Cutoff);
                return 0;
            }
            ENDHLSL
        }
    }
}
