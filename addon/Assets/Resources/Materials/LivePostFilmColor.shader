// Pre-tonemap compositor for the authored post-film colour/vignette layers that must be mixed in
// linear light: the multiply family (`Mul` / `VignetteMul`) always, plus every layer of a frame
// whose authored layer order interleaves the families (see `PostFilmColorLayers.ApplyFrame`).
//
// The additive / lerp / monochrome families keep the screen-space UGUI canvas
// (`PostFilmColorOverlay.shader`) whenever they are authored after the last multiply layer,
// because an HDR additive weight has no single linear value: their authored `filmPower` needs
// about 0.02 at 4 s and >= 0.15 at 15 / 17 / 59 / 113 / 115 s, so they keep their fitted display
// gain. Only when a multiply layer is authored *after* a non-multiply layer is the whole stack
// promoted here, which preserves the authored order inside a single colour space.
//
// Each layer is one full-screen draw that reads the frame through `_BlitTexture`, applies
// `dst * lerp(1, tint, weight * mask)` and writes the result back. The blend is done in the shader
// with the destination read explicitly and `Blend Off` on the pass, so a layer can never *replace*
// the frame: a per-family GPU blend state is not honoured reliably through the URP blit path
// (measured in the v6 session — every layer replaced the frame, correlation with the unfiltered
// frame 0.00-0.31).
//
// Vignette mask: the authored `filmOptionParam` (radius, feather) plus `filmOffsetParam`,
// `filmScale` and `RollAngle` describe the spot a vignette layer acts on, and a multiply key
// darkens the region *outside* that spot. The authored spot itself is never darkened by the layer.
Shader "Hidden/UmaYu/LivePostFilmColor"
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
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

        // Per-layer payload; the pass records it into the CommandBuffer immediately before the
        // draw that consumes it. Colours are linear, alpha included.
        float4 _LivePostFilmColor0;
        float4 _LivePostFilmColor1;
        float4 _LivePostFilmColor2;
        float4 _LivePostFilmColor3;
        float _LivePostFilmColorType;
        float _LivePostFilmMode;
        float _LivePostFilmPower;

        // Mask: centre and radius/feather in screen uv, scale and roll of the authored ellipse.
        float4 _LivePostFilmCenter;
        float _LivePostFilmRadius;
        float _LivePostFilmFeather;
        float _LivePostFilmAspect;
        float4 _LivePostFilmRoll;
        float4 _LivePostFilmScale;

        // Mask-space distance of the farthest frame corner (end of the continued falloff) and the
        // fitted gain of that falloff.
        float _LivePostFilmCornerDistance;
        float _LivePostFilmMaskTailGain;

        // Authored depth pair and authored colour blend payload.
        float _LivePostFilmDepthPower;
        float _LivePostFilmDepthClip;
        float _LivePostFilmBlendMode;
        float _LivePostFilmBlendFactor;

        // ColorAll / Color2TopBottom / Color2LeftRight / Color4, matching PostColorType.
        half4 LivePostFilmResolveColor(float2 uv)
        {
            if (_LivePostFilmColorType < 0.5)
            {
                return _LivePostFilmColor0;
            }

            if (_LivePostFilmColorType < 1.5)
            {
                return lerp(_LivePostFilmColor0, _LivePostFilmColor1, saturate(uv.y));
            }

            if (_LivePostFilmColorType < 2.5)
            {
                return lerp(_LivePostFilmColor0, _LivePostFilmColor1, saturate(uv.x));
            }

            half4 bottom = lerp(_LivePostFilmColor0, _LivePostFilmColor1, saturate(uv.x));
            half4 top = lerp(_LivePostFilmColor2, _LivePostFilmColor3, saturate(uv.x));
            return lerp(bottom, top, saturate(uv.y));
        }

        // A key that authors neither radius nor feather is a full-frame layer; every other key is
        // a radial mask (which is what the shipped songs author, in every film mode).
        half LivePostFilmMaskAlpha(float2 uv)
        {
            if (_LivePostFilmRadius <= 0.0 && _LivePostFilmFeather <= 0.0)
            {
                return 1.0;
            }

            float2 offset = uv - _LivePostFilmCenter.xy;
            float2 rotated = float2(
                offset.x * _LivePostFilmRoll.y - offset.y * _LivePostFilmRoll.x,
                offset.x * _LivePostFilmRoll.x + offset.y * _LivePostFilmRoll.y);

            float2 scale = max(abs(_LivePostFilmScale.xy), float2(0.001, 0.001));
            float2 scaled = rotated / scale;
            scaled.x *= _LivePostFilmAspect;

            float distanceToCenter = length(scaled);
            float feather = max(_LivePostFilmFeather, 0.001);
            float edge = _LivePostFilmRadius + feather;
            half ring = smoothstep(_LivePostFilmRadius, edge, distanceToCenter);

            // Continued falloff: the authored ring ends at `edge`, and past it the weight keeps
            // rising to its full value at the farthest frame corner instead of holding a constant
            // plateau (the plateau is what read as a pasted disc edge). The normalisation keeps the
            // corner weight equal to the retired plateau and lowers the ring end by
            // `tailGain / (1 + tailGain)`, so the shape is a ramp, never a clamped step.
            float span = max(_LivePostFilmCornerDistance - edge, 0.001);
            float outer = saturate((distanceToCenter - edge) / span);
            half normal = 1.0 + _LivePostFilmMaskTailGain;
            return saturate(ring * (1.0 + _LivePostFilmMaskTailGain * outer) / normal);
        }

        // Normalised linear eye depth of the scene surface under one screen texel.
        float LivePostFilmLinearDepth01(float2 uv)
        {
            float raw = SampleSceneDepth(uv);
            float eye = LinearEyeDepth(raw, _ZBufferParams);
            float near = max(_ProjectionParams.y, 0.0001);
            float far = max(_ProjectionParams.z, near + 0.0001);
            return saturate((eye - near) / (far - near));
        }

        // Authored depth pair. `DepthClip` is a fraction of the camera depth range, and a key that
        // authors more than 1 (the shipped sentinel is 2) disables clipping, which is how the
        // official pass maps it. `depthPower` is the strength of the ramp: 0 leaves the layer
        // untouched, 1 suppresses it completely in front of the authored clip distance, so scene
        // geometry between the camera and that distance is never painted over.
        half LivePostFilmDepthMask(float2 uv)
        {
            half strength = saturate(_LivePostFilmDepthPower);
            if (strength <= 0.0 || _LivePostFilmDepthClip <= 0.0 || _LivePostFilmDepthClip > 1.0)
            {
                return 1.0;
            }

            float sceneDepth = LivePostFilmLinearDepth01(uv);
            half band = saturate((sceneDepth - _LivePostFilmDepthClip)
                / max(1.0 - _LivePostFilmDepthClip, 0.001));
            return lerp(1.0, band, strength);
        }

        // One layer over the current frame. `_LivePostFilmBlendMode` is the authored `colorBlend`;
        // `None` keeps the key's `filmMode` authoritative, which is the state of every key in the
        // shipped songs.
        half3 LivePostFilmApply(half3 base, float2 uv)
        {
            half4 tint = LivePostFilmResolveColor(uv);
            half weight = saturate(_LivePostFilmPower * saturate(tint.a)
                * LivePostFilmMaskAlpha(uv) * LivePostFilmDepthMask(uv));

            int blend = (int)(_LivePostFilmBlendMode + 0.5);
            if (blend != 0)
            {
                half blended = weight * saturate(_LivePostFilmBlendFactor);
                if (blend == 1)
                {
                    return lerp(base, tint.rgb, blended);
                }

                if (blend == 2)
                {
                    return base + tint.rgb * blended;
                }

                return base * lerp(half3(1.0, 1.0, 1.0), tint.rgb, blended);
            }

            int family = (int)round(_LivePostFilmMode);
            if (family == 2 || family == 5)
            {
                return base + tint.rgb * weight;
            }

            if (family == 3 || family == 6)
            {
                return base * lerp(half3(1.0, 1.0, 1.0), tint.rgb, weight);
            }

            return lerp(base, tint.rgb, weight);
        }
        ENDHLSL

        Pass
        {
            Name "Layer"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragLayer

            half4 FragLayer(Varyings input) : SV_Target
            {
                half3 base = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, input.texcoord).rgb;
                return half4(LivePostFilmApply(base, input.texcoord), 1.0);
            }
            ENDHLSL
        }

        // Depth probe: downsamples the camera depth to the normalised linear depth the CPU needs
        // to report `depth_attenuated_fraction` through `dump_state.post_film`. It never writes
        // the frame.
        Pass
        {
            Name "DepthProbe"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDepthProbe

            half4 FragDepthProbe(Varyings input) : SV_Target
            {
                return half4(LivePostFilmLinearDepth01(input.texcoord), 0.0, 0.0, 1.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
