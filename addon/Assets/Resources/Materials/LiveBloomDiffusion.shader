Shader "Hidden/UmaYu/LiveBloomDiffusion"
{
    SubShader
    {
        Tags { "RenderPipeline" = "UniversalPipeline" }

        ZWrite Off
        ZTest Always
        Cull Off

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        // Every per-frame parameter is namespaced and recorded into the CommandBuffer by the
        // pass immediately before the draw that consumes it, so a shared material is never
        // mutated twice before execution (the source of the multi-copy ghosting defect).
        float _LiveDiffusionThreshold;
        float _LiveDiffusionBrightness;
        float _LiveDiffusionSaturation;
        float _LiveDiffusionContrast;
        float _LiveDiffusionScatter;

        // Texel size of the texture sampled by the current pass: full-res for the prefilter,
        // the source mip for the pyramid steps.
        float4 _LiveDiffusionTexelSize;

        // Coarser pyramid level blended into the current upsample step.
        TEXTURE2D(_LiveDiffusionHighMipTex);

        // Final half-resolution diffusion result read by the composite pass.
        TEXTURE2D(_LiveDiffusionTex);

        half3 LiveDiffusionLuminance(half3 color)
        {
            half luma = dot(color, half3(0.2126, 0.7152, 0.0722));
            return half3(luma, luma, luma);
        }

        // Soft luminance knee and brightness gain shared by the prefilter and the composite.
        half LiveDiffusionKnee(half3 color)
        {
            half luma = LiveDiffusionLuminance(color).r;
            return saturate((luma - _LiveDiffusionThreshold)
                / max(1e-4, 1.0 - _LiveDiffusionThreshold));
        }
        ENDHLSL

        // Pass 0: full-resolution -> 1/2. Four-tap diagonal box prefilter (anti-aliased
        // downsample), then the authored soft threshold and brightness extraction.
        Pass
        {
            Name "PrefilterExtract"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragPrefilterExtract

            half4 FragPrefilterExtract(Varyings input) : SV_Target
            {
                float2 uv = input.texcoord;
                float2 halfTexel = _LiveDiffusionTexelSize.xy * 0.5;

                half3 color = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp,
                    uv + float2(-halfTexel.x, -halfTexel.y)).rgb;
                color += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp,
                    uv + float2(halfTexel.x, -halfTexel.y)).rgb;
                color += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp,
                    uv + float2(-halfTexel.x, halfTexel.y)).rgb;
                color += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp,
                    uv + float2(halfTexel.x, halfTexel.y)).rgb;
                color *= 0.25;

                half knee = LiveDiffusionKnee(color);
                return half4(color * knee * _LiveDiffusionBrightness, 1.0);
            }
            ENDHLSL
        }

        // Pass 1: Mip[i-1] -> Mip[i]. Thirteen-tap Jimenez filter; every offset is at most two
        // source texels, i.e. one destination texel, so consecutive taps stay contiguous and no
        // sparse Dirac comb can be stamped at any viewport resolution. All weights sum to 1.0.
        Pass
        {
            Name "Downsample"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragDownsample

            half4 FragDownsample(Varyings input) : SV_Target
            {
                float2 uv = input.texcoord;
                float2 texel = _LiveDiffusionTexelSize.xy;

                half3 a = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-2.0, 2.0)).rgb;
                half3 b = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(0.0, 2.0)).rgb;
                half3 c = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(2.0, 2.0)).rgb;
                half3 d = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-2.0, 0.0)).rgb;
                half3 e = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv).rgb;
                half3 f = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(2.0, 0.0)).rgb;
                half3 g = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-2.0, -2.0)).rgb;
                half3 h = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(0.0, -2.0)).rgb;
                half3 i = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(2.0, -2.0)).rgb;
                half3 j = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-1.0, 1.0)).rgb;
                half3 k = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(1.0, 1.0)).rgb;
                half3 l = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-1.0, -1.0)).rgb;
                half3 m = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(1.0, -1.0)).rgb;

                half3 result = e * 0.125;
                result += (a + c + g + i) * 0.03125;
                result += (b + d + f + h) * 0.0625;
                result += (j + k + l + m) * 0.125;
                return half4(result, 1.0);
            }
            ENDHLSL
        }

        // Pass 2: MipUp[i] = lerp(MipDown[i], Tent3x3(MipUp[i+1]), scatter). Nine-tap tent with
        // a one-texel radius at the coarser mip; weights sum to 16/16 = 1.0 so DC energy is kept.
        Pass
        {
            Name "Upsample"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragUpsample

            half4 FragUpsample(Varyings input) : SV_Target
            {
                float2 uv = input.texcoord;
                float2 texel = _LiveDiffusionTexelSize.xy;

                half3 low = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv).rgb * 4.0;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-1.0, 0.0)).rgb * 2.0;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(1.0, 0.0)).rgb * 2.0;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(0.0, -1.0)).rgb * 2.0;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(0.0, 1.0)).rgb * 2.0;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-1.0, -1.0)).rgb;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(1.0, -1.0)).rgb;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(-1.0, 1.0)).rgb;
                low += SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, uv + texel * float2(1.0, 1.0)).rgb;
                low *= 0.0625;

                half3 high = SAMPLE_TEXTURE2D(_LiveDiffusionHighMipTex, sampler_LinearClamp, uv).rgb;
                return half4(lerp(high, low, _LiveDiffusionScatter), 1.0);
            }
            ENDHLSL
        }

        // Pass 3: full-resolution composite of the 1:1 scene colour plus the saturated,
        // contrast-shaped diffusion, combined with a screen blend. The game's authored bloom/diffusion
        // blend mode is Screen, and a screen blend can never clip a lit surface to a flat white
        // plateau: the diffusion only fills the headroom the base colour leaves. The power curve is
        // NaN-safe and maps 0 -> 0 for every authored contrast, so contrast < 1.0 adds no gray veil
        // and contrast > 1.0 leaves no hard halo band edge.
        Pass
        {
            Name "Composite"

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment FragComposite

            half4 FragComposite(Varyings input) : SV_Target
            {
                half3 baseColor = SAMPLE_TEXTURE2D_X(_BlitTexture, sampler_LinearClamp, input.texcoord).rgb;
                half3 diffusion = SAMPLE_TEXTURE2D(_LiveDiffusionTex, sampler_LinearClamp, input.texcoord).rgb;
                diffusion = lerp(LiveDiffusionLuminance(diffusion), diffusion, _LiveDiffusionSaturation);

                half3 safe = saturate(diffusion);
                half3 contrasted = pow(max(safe, 1e-5), _LiveDiffusionContrast)
                    * step(half(1e-6), safe);

                return half4(baseColor + contrasted * saturate(1.0 - baseColor), 1.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
