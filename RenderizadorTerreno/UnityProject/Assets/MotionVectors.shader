Shader "Hidden/BlockStoryMod/MotionVectors"
{
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "UnityCG.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4x4 _BSInvVP;
            float4x4 _BSPrevVP;
            float4 _BSMotionSize;

            struct VertIn
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct VertOut
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            VertOut Vert(VertIn input)
            {
                VertOut output;
                output.pos = UnityObjectToClipPos(input.vertex);
                output.uv = input.uv;
                return output;
            }

            float2 NdcToUv(float2 ndc)
            {
                float2 uv = ndc * 0.5 + 0.5;
                #if UNITY_UV_STARTS_AT_TOP
                uv.y = 1.0 - uv.y;
                #endif
                return uv;
            }

            float4 Frag(VertOut input) : SV_Target
            {
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, input.uv);
                float2 ndc = input.uv * 2.0 - 1.0;
                #if UNITY_UV_STARTS_AT_TOP
                ndc.y = -ndc.y;
                #endif
                float4 world = mul(_BSInvVP, float4(ndc, depth, 1.0));
                world.xyz /= max(world.w, 1e-6);
                float4 previous = mul(_BSPrevVP, float4(world.xyz, 1.0));
                float2 previousUv = NdcToUv(previous.xy / max(previous.w, 1e-6));
                float2 motion = (previousUv - input.uv) * _BSMotionSize.xy;
                return float4(motion, 0.0, 0.0);
            }
            ENDCG
        }
    }
}
