// Depth-only occluder used by the stage `DepthOnlyCube*` tracks.
//
// The authored BiRP shader (`Gallop/3D/Live/Stage/StageDepthOnly`) feeds the camera depth texture
// for depth-driven post effects. It is applied to a zero-thickness perimeter shell around the shot
// (`#1195` places one wall 28 m in front of the camera), so it must never draw or depth-cull
// anything in the colour pass. An earlier URP replacement also wrote depth from an
// `SRPDefaultUnlit` pass, which put the shell in front of every backdrop behind it and erased the
// sky dome (`pfb_env_live_cmn_sky002`, 52.8 m), the clouds and the distant skyline.
//
// The shader therefore exposes the depth-texture pass only: URP draws objects tagged `DepthOnly`
// into `_CameraDepthTexture` when it runs a depth prepass and never matches them in the colour
// pass, so the occluder keeps its authored depth role without touching the visible frame.
Shader "Gallop/Live/StageDepthOnly"
{
    Properties
    {
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
            "RenderPipeline" = "UniversalPipeline"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode" = "DepthOnly" }

            Cull Front
            ZWrite On
            ColorMask 0

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
            };

            Varyings vert (Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                return output;
            }

            half4 frag (Varyings input) : SV_Target
            {
                return half4(0.0, 0.0, 0.0, 0.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
