Shader "Hidden/UmaYu/LiveAntiAliasing"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZWrite Off
        ZTest Always
        Cull Off
        Blend Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        // SMAA 1x runs on URP's own reference kernel (Jorge Jimenez et al.) instead of a private
        // re-derivation, so the blend weights stay in sync with the area/search LUTs URP ships.
        // Every knob the kernel reads is bound below as a global uniform the pass records with
        // cmd.SetGlobal* immediately before the blit that consumes it; the shared material is never
        // mutated between recording and execution.
        #define SMAA_HLSL_4_1
        #define SMAA_RT_METRICS _LiveAaRtMetrics
        #define SMAA_AREATEX_SELECT(sample) sample.rg
        #define SMAA_SEARCHTEX_SELECT(sample) sample.a
        #define LinearSampler sampler_LinearClamp
        #define PointSampler sampler_PointClamp
        #define SMAA_THRESHOLD _LiveAaSmaaThreshold
        #define SMAA_MAX_SEARCH_STEPS _LiveAaSmaaSteps
        #define SMAA_MAX_SEARCH_STEPS_DIAG _LiveAaSmaaStepsDiag

        // The reference kernel declares its colour-edge path regardless of which detection the
        // project uses, so the gamma exponent it expects has to exist before the include.
        #if UNITY_COLORSPACE_GAMMA
        #define GAMMA_FOR_EDGE_DETECTION (1)
        #else
        #define GAMMA_FOR_EDGE_DETECTION (1 / 2.2)
        #endif

        // 1/w, 1/h, w, h of the frame the pass is processing.
        float4 _LiveAaRtMetrics;

        // SMAA knobs. The threshold moves from 0.15 (weight 0) to 0.05 (weight 1) so the slider
        // catches more edges as it rises; the search budget widens from 8 to 24 steps.
        float _LiveAaSmaaThreshold;
        float _LiveAaSmaaSteps;
        float _LiveAaSmaaStepsDiag;
        float _LiveAaSmaaWeight;

        // FXAA knobs: the perceptual edge range gate, the span reduction that decides how far the
        // kernel reaches into subpixel detail, and the final continuous strength.
        float _LiveAaFxaaEdgeThreshold;
        float _LiveAaFxaaReduceMul;
        float _LiveAaFxaaWeight;

        TEXTURE2D_X(_LiveAaEdgeTex);
        TEXTURE2D_X(_LiveAaBlendTex);
        TEXTURE2D(_LiveAaAreaTex);
        TEXTURE2D(_LiveAaSearchTex);

        #include "Packages/com.unity.render-pipelines.universal/Shaders/PostProcessing/SubpixelMorphologicalAntialiasing.hlsl"

        // Luma and the FXAA span search both look for perceptual (gamma-encoded) differences: the
        // live camera colour is linear after the tonemap, and a linear luma treats a dark 1-code
        // step as invisible while a bright one dominates.
        float LiveAaPerceptualLuma(float3 color)
        {
            float3 perceptual = PositivePow(max(color, 0.0), 1.0 / 2.2);
            return dot(perceptual, float3(0.2126, 0.7152, 0.0722));
        }

        float3 LiveAaPerceptual(float3 color)
        {
            return PositivePow(max(color, 0.0), 1.0 / 2.2);
        }

        float3 LiveAaLinear(float3 color)
        {
            return PositivePow(max(color, 0.0), 2.2);
        }
        ENDHLSL

        // Pass 0: luma edge detection, gamma-corrected and gated by the weight-scaled threshold.
        // The result is the (west, north) edge pair of every pixel, written for the whole frame so
        // the target never has to be cleared.
        Pass
        {
            Name "SmaaEdgeDetection"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragSmaaEdges

            float2 FragSmaaEdges(Varyings input) : SV_Target
            {
                float2 texcoord = input.texcoord;
                float4 offset[3];
                SMAAEdgeDetectionVS(texcoord, offset);

                float centerLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, texcoord).rgb);
                float leftLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[0].xy).rgb);
                float topLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[0].zw).rgb);

                float2 threshold = float2(_LiveAaSmaaThreshold, _LiveAaSmaaThreshold);
                float2 delta = abs(centerLuma - float2(leftLuma, topLuma));
                float2 edges = step(threshold, delta);

                if (dot(edges, float2(1.0, 1.0)) == 0.0)
                    return float2(0.0, 0.0);

                float rightLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[1].xy).rgb);
                float bottomLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[1].zw).rgb);

                float2 maxDelta = max(delta, abs(centerLuma - float2(rightLuma, bottomLuma)));

                float leftLeftLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[2].xy).rgb);
                float topTopLuma = LiveAaPerceptualLuma(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_PointClamp, offset[2].zw).rgb);

                maxDelta = max(maxDelta, abs(float2(leftLuma, topLuma)
                    - float2(leftLeftLuma, topTopLuma)));

                float finalDelta = max(maxDelta.x, maxDelta.y);

                // Local contrast adaptation: an edge next to a much stronger one is hidden by it.
                edges.xy *= step(finalDelta, 2.0 * delta.xy);
                return edges;
            }
            ENDHLSL
        }

        // Pass 1: horizontal/vertical/diagonal pattern search into the area and search LUTs. The
        // search budget comes from the weight slider, so a low weight only resolves short edges.
        Pass
        {
            Name "SmaaBlendWeights"

            HLSLPROGRAM
            #pragma vertex VertSmaaBlend
            #pragma fragment FragSmaaBlend

            struct VaryingsSmaaBlend
            {
                float4 positionCS : SV_POSITION;
                float2 texcoord : TEXCOORD0;
                float2 pixcoord : TEXCOORD1;
                float4 offsets[3] : TEXCOORD2;
            };

            VaryingsSmaaBlend VertSmaaBlend(Attributes input)
            {
                VaryingsSmaaBlend output;

                #if SHADER_API_GLES
                output.positionCS = input.positionOS;
                float2 uv = input.uv;
                #else
                output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
                float2 uv = GetFullScreenTriangleTexCoord(input.vertexID);
                #endif

                output.texcoord = uv * _BlitScaleBias.xy + _BlitScaleBias.zw;
                SMAABlendingWeightCalculationVS(output.texcoord, output.pixcoord, output.offsets);
                return output;
            }

            float4 FragSmaaBlend(VaryingsSmaaBlend input) : SV_Target
            {
                // The edge texture is the blit source, but the kernel addresses every tap through
                // its own sampler, so both names refer to the same texture.
                return SMAABlendingWeightCalculationPS(input.texcoord, input.pixcoord, input.offsets,
                    _BlitTexture, _LiveAaAreaTex, _LiveAaSearchTex, float4(0.0, 0.0, 0.0, 0.0));
            }
            ENDHLSL
        }

        // Pass 2: neighbourhood blend. Mixes the two pixels the weights point at, then applies the
        // continuous SMAA weight so 0 % is a pixel-exact copy of the input.
        Pass
        {
            Name "SmaaNeighborhoodBlend"

            HLSLPROGRAM
            #pragma vertex VertSmaaNeighbor
            #pragma fragment FragSmaaNeighbor

            struct VaryingsSmaaNeighbor
            {
                float4 positionCS : SV_POSITION;
                float2 texcoord : TEXCOORD0;
                float4 offset : TEXCOORD1;
            };

            VaryingsSmaaNeighbor VertSmaaNeighbor(Attributes input)
            {
                VaryingsSmaaNeighbor output;

                #if SHADER_API_GLES
                output.positionCS = input.positionOS;
                float2 uv = input.uv;
                #else
                output.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
                float2 uv = GetFullScreenTriangleTexCoord(input.vertexID);
                #endif

                output.texcoord = uv * _BlitScaleBias.xy + _BlitScaleBias.zw;
                SMAANeighborhoodBlendingVS(output.texcoord, output.offset);
                return output;
            }

            float4 FragSmaaNeighbor(VaryingsSmaaNeighbor input) : SV_Target
            {
                float4 original = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, input.texcoord);
                float4 blended = SMAANeighborhoodBlendingPS(input.texcoord, input.offset,
                    _BlitTexture, _LiveAaBlendTex);
                return lerp(original, blended, _LiveAaSmaaWeight);
            }
            ENDHLSL
        }

        // Pass 3: FXAA 3.11 quality, 12 taps. Five luma taps decide whether the pixel sits on an
        // edge at all, four diagonal lumas estimate the edge direction, and the two span ends are
        // averaged when the average stays inside the local luma range. The whole kernel works in
        // perceptual space and the result is converted back before the continuous weight mix.
        Pass
        {
            Name "FxaaQuality"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragFxaa

            static const float FxaaSpanMax = 8.0;
            static const float FxaaReduceMin = 1.0 / 128.0;

            float3 LiveAaSamplePerceptual(float2 texcoord)
            {
                return LiveAaPerceptual(
                    SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, texcoord).rgb);
            }

            float4 FragFxaa(Varyings input) : SV_Target
            {
                float2 texcoord = input.texcoord;
                float2 texel = _LiveAaRtMetrics.xy;

                float4 center = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, texcoord);

                float3 centerColor = LiveAaPerceptual(center.rgb);
                float3 northWestColor = LiveAaSamplePerceptual(texcoord + float2(-1.0, -1.0) * texel);
                float3 northEastColor = LiveAaSamplePerceptual(texcoord + float2(1.0, -1.0) * texel);
                float3 southWestColor = LiveAaSamplePerceptual(texcoord + float2(-1.0, 1.0) * texel);
                float3 southEastColor = LiveAaSamplePerceptual(texcoord + float2(1.0, 1.0) * texel);

                const float3 lumaWeights = float3(0.299, 0.587, 0.114);

                float centerLuma = dot(centerColor, lumaWeights);
                float northWestLuma = dot(northWestColor, lumaWeights);
                float northEastLuma = dot(northEastColor, lumaWeights);
                float southWestLuma = dot(southWestColor, lumaWeights);
                float southEastLuma = dot(southEastColor, lumaWeights);

                float lumaMin = min(centerLuma, min(min(northWestLuma, northEastLuma),
                    min(southWestLuma, southEastLuma)));
                float lumaMax = max(centerLuma, max(max(northWestLuma, northEastLuma),
                    max(southWestLuma, southEastLuma)));

                // No perceptual edge inside this 3x3 window: copy the pixel through untouched.
                if (lumaMax - lumaMin < _LiveAaFxaaEdgeThreshold)
                    return center;

                float2 direction;
                direction.x = -((northWestLuma + northEastLuma) - (southWestLuma + southEastLuma));
                direction.y = (northWestLuma + southWestLuma) - (northEastLuma + southEastLuma);

                float directionReduce = max(
                    (northWestLuma + northEastLuma + southWestLuma + southEastLuma)
                        * _LiveAaFxaaReduceMul,
                    FxaaReduceMin);
                float inverseDirectionMin =
                    1.0 / (min(abs(direction.x), abs(direction.y)) + directionReduce);
                direction = clamp(direction * inverseDirectionMin, -FxaaSpanMax, FxaaSpanMax);
                direction *= float2(texel.x, texel.y);

                float3 nearA = LiveAaSamplePerceptual(texcoord + direction * (-1.0 / 3.0));
                float3 nearB = LiveAaSamplePerceptual(texcoord + direction * (1.0 / 3.0));
                float3 averageNear = 0.5 * (nearA + nearB);

                float3 farA = LiveAaSamplePerceptual(texcoord + direction * -1.0);
                float3 farB = LiveAaSamplePerceptual(texcoord + direction * 1.0);
                float3 averageFar = averageNear * 0.5 + 0.25 * (farA + farB);

                float farLuma = dot(averageFar, lumaWeights);
                float3 antialiased = (farLuma < lumaMin || farLuma > lumaMax)
                    ? averageNear
                    : averageFar;

                float3 result = lerp(centerColor, antialiased, _LiveAaFxaaWeight);
                return float4(LiveAaLinear(result), center.a);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
