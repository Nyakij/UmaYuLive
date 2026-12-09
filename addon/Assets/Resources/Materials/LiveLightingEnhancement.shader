Shader "Hidden/UmaYu/LiveLightingEnhancement"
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
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
        // Declares the shared linear-clamp sampler and the full-screen triangle helpers; the passes
        // draw their own triangle instead of using the blit quad.
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        // Half-resolution buffer the feature owns: rgb = indirect radiance, a = occlusion factor.
        TEXTURE2D_X(_LiveLightingHalfTex);

        // (1/w, 1/h, w, h) of the live camera and of the half-resolution buffer.
        float4 _LiveLightingCameraMetrics;
        float4 _LiveLightingHalfMetrics;

        // Inverse of the live camera's GPU projection times its view matrix, used to rebuild the
        // world position of a depth sample.
        float4x4 _LiveLightingInvViewProj;

        // Half-resolution pixels per world unit at one metre: world radius -> screen radius.
        float _LiveLightingProjScale;

        // Separable blur direction (1, 0) horizontal, (0, 1) vertical.
        float4 _LiveLightingBlurDirection;

        // Ambient occlusion: sampling radius, tangent-plane bias and the tuning gain that turns the
        // raw occlusion sum into an occlusion factor.
        float _LiveLightingAoRadius;
        float _LiveLightingAoBias;
        float _LiveLightingAoIntensity;
        float _LiveLightingSsaoWeight;
        float _LiveLightingAoFloor;

        // Indirect radiance: gather radius, energy clamp and the user weight / gain.
        float _LiveLightingGiRadius;
        float _LiveLightingSsgiWeight;
        float _LiveLightingGiMaxEnergy;
        float _LiveLightingGiGain;

        // Contact shadows: travel direction of the key light (xyz), ray length, depth bias,
        // strength and the thickness a bounce sample may sit behind the centre surface.
        float4 _LiveLightingLightDir;
        float _LiveLightingContactLength;
        float _LiveLightingContactBias;
        float _LiveLightingContactStrength;
        float _LiveLightingThickness;

        // Depth difference, in metres, at which a blur tap stops contributing.
        float _LiveLightingDepthThreshold;

        static const float3 LumaWeights = float3(0.2126, 0.7152, 0.0722);

        // A device depth closer to the far plane than this is sky (reversed-Z on D3D, forward-Z on GL).
        static const float SkyDepthEpsilon = 1.0e-5;

        static const float Pi = 3.14159265359;

        // Two interleaved radii for the occlusion horizon, and the tap budget they consume.
        static const int AoDirections = 8;
        static const int AoSamplesPerDirection = 2;

        // Six-step screen-space ray for the contact shadow march.
        static const int ContactSteps = 6;

        // Eight screen-space directions by four exponentially spaced steps for the bounce gather.
        static const int GiDirections = 8;
        static const int GiSamplesPerDirection = 4;

        bool LiveLightingIsSky(float rawDepth)
        {
        #if UNITY_REVERSED_Z
            return rawDepth <= SkyDepthEpsilon;
        #else
            return rawDepth >= 1.0 - SkyDepthEpsilon;
        #endif
        }

        /// <summary>Rotated-grid noise, so two neighbouring pixels do not take the same directions.</summary>
        float LiveLightingNoise(float2 pixel)
        {
            return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
        }

        /// <summary>World position of a depth sample.</summary>
        float3 LiveLightingWorldPosition(float2 uv, float rawDepth)
        {
            return ComputeWorldSpacePosition(uv, rawDepth, _LiveLightingInvViewProj);
        }

        /// <summary>View-space position of a depth sample.</summary>
        float3 LiveLightingViewPosition(float2 uv, float rawDepth)
        {
            return mul(unity_MatrixV, float4(LiveLightingWorldPosition(uv, rawDepth), 1.0)).xyz;
        }

        /// <summary>
        /// Edge-preserving world normal from four depth taps. On both axes the neighbour with the
        /// smaller depth delta is used, and the result is flipped toward the camera, so a silhouette
        /// never mixes foreground and background samples into a bogus normal.
        /// </summary>
        float3 LiveLightingNormal(float2 uv, float3 centerWorld, float3 centerView)
        {
            float2 texel = _LiveLightingCameraMetrics.xy;

            float2 uvLeft = uv - float2(texel.x, 0.0);
            float2 uvRight = uv + float2(texel.x, 0.0);
            float2 uvDown = uv + float2(0.0, texel.y);
            float2 uvUp = uv - float2(0.0, texel.y);

            float rawLeft = SampleSceneDepth(uvLeft);
            float rawRight = SampleSceneDepth(uvRight);
            float rawDown = SampleSceneDepth(uvDown);
            float rawUp = SampleSceneDepth(uvUp);

            bool validLeft = !LiveLightingIsSky(rawLeft);
            bool validRight = !LiveLightingIsSky(rawRight);
            bool validDown = !LiveLightingIsSky(rawDown);
            bool validUp = !LiveLightingIsSky(rawUp);

            float3 viewLeft = validLeft ? LiveLightingViewPosition(uvLeft, rawLeft) : centerView;
            float3 viewRight = validRight ? LiveLightingViewPosition(uvRight, rawRight) : centerView;
            float3 viewDown = validDown ? LiveLightingViewPosition(uvDown, rawDown) : centerView;
            float3 viewUp = validUp ? LiveLightingViewPosition(uvUp, rawUp) : centerView;

            float3 worldLeft = validLeft ? LiveLightingWorldPosition(uvLeft, rawLeft) : centerWorld;
            float3 worldRight = validRight ? LiveLightingWorldPosition(uvRight, rawRight) : centerWorld;
            float3 worldDown = validDown ? LiveLightingWorldPosition(uvDown, rawDown) : centerWorld;
            float3 worldUp = validUp ? LiveLightingWorldPosition(uvUp, rawUp) : centerWorld;

            float3 across;
            if (validLeft && validRight)
            {
                across = abs(viewRight.z - centerView.z) <= abs(centerView.z - viewLeft.z)
                    ? worldRight - centerWorld
                    : centerWorld - worldLeft;
            }
            else
            {
                across = validRight ? worldRight - centerWorld : centerWorld - worldLeft;
            }

            float3 along;
            if (validDown && validUp)
            {
                along = abs(viewUp.z - centerView.z) <= abs(centerView.z - viewDown.z)
                    ? worldUp - centerWorld
                    : centerWorld - worldDown;
            }
            else
            {
                along = validUp ? worldUp - centerWorld : centerWorld - worldDown;
            }

            if (dot(across, across) < 1.0e-12 || dot(along, along) < 1.0e-12)
            {
                return float3(0.0, 1.0, 0.0);
            }

            float3 normal = normalize(cross(across, along));
            if (dot(normal, _WorldSpaceCameraPos.xyz - centerWorld) < 0.0)
            {
                normal = -normal;
            }

            return normal;
        }

        /// <summary>
        /// Horizon-style screen-space occlusion on the half-resolution grid. A sample contributes
        /// only while it sits inside the world radius and in front of the centre tangent plane,
        /// which is what keeps fast anime silhouettes free of dark halos.
        /// </summary>
        float LiveLightingAmbientOcclusion(float2 uv, float3 centerView, float centerDepth,
            float3 viewNormal)
        {
            float radius = _LiveLightingAoRadius;
            float radiusPixels = radius * _LiveLightingProjScale / max(centerDepth, 0.05);
            float2 texel = _LiveLightingHalfMetrics.xy;
            float noise = LiveLightingNoise(uv * _LiveLightingHalfMetrics.zw);
            float occlusion = 0.0;

            [unroll]
            for (int direction = 0; direction < AoDirections; direction++)
            {
                float angle = (direction + noise) * (2.0 * Pi / AoDirections);
                float2 step = float2(cos(angle), sin(angle));

                [unroll]
                for (int sample = 1; sample <= AoSamplesPerDirection; sample++)
                {
                    float2 sampleUv = uv + step * radiusPixels * (sample / (float)AoSamplesPerDirection) * texel;
                    if (sampleUv.x < 0.0 || sampleUv.y < 0.0 || sampleUv.x > 1.0 || sampleUv.y > 1.0)
                    {
                        continue;
                    }

                    float rawDepth = SampleSceneDepth(sampleUv);
                    if (LiveLightingIsSky(rawDepth))
                    {
                        continue;
                    }

                    float3 sampleView = LiveLightingViewPosition(sampleUv, rawDepth);
                    float3 delta = sampleView - centerView;
                    float distance = length(delta);
                    if (distance < 0.01 || distance > radius * 2.5)
                    {
                        continue;
                    }

                    float cosAngle = dot(delta / distance, viewNormal);
                    float horizon = saturate(cosAngle - _LiveLightingAoBias);
                    occlusion += horizon * saturate(1.0 - distance / (radius * 1.5));
                }
            }

            float budget = (float)(AoDirections * AoSamplesPerDirection);
            return saturate(1.0 - occlusion / budget * _LiveLightingAoIntensity);
        }

        /// <summary>
        /// Short screen-space ray march along the key light. A blocker that hides the ray point in
        /// the depth buffer means the surface is shadowed by nearby geometry (feet on the stage
        /// floor, props on counters) without needing a shadow map.
        /// </summary>
        float LiveLightingContactShadow(float2 uv, float3 worldPosition, float3 worldNormal)
        {
            float3 toLight = -normalize(_LiveLightingLightDir.xyz);
            float facing = saturate(dot(worldNormal, toLight));
            if (facing <= 0.05)
            {
                return 1.0;
            }

            float contact = 1.0;
            [unroll]
            for (int step = 1; step <= ContactSteps; step++)
            {
                float travelled = _LiveLightingContactLength * (step / (float)ContactSteps);
                float4 clip = TransformWorldToHClip(worldPosition + toLight * travelled);
                if (clip.w <= 0.0)
                {
                    continue;
                }

                float2 sampleUv = clip.xy / clip.w * 0.5 + 0.5;
                if (sampleUv.x < 0.0 || sampleUv.y < 0.0 || sampleUv.x > 1.0 || sampleUv.y > 1.0)
                {
                    continue;
                }

                // Skip the pixels right under the origin: they are the surface's own depth, not a
                // blocker, and treating them as one would darken every lit surface.
                float2 deltaPixels = abs(sampleUv - uv) * _LiveLightingHalfMetrics.zw;
                if (max(deltaPixels.x, deltaPixels.y) < 2.0)
                {
                    continue;
                }

                float rawDepth = SampleSceneDepth(sampleUv);
                if (LiveLightingIsSky(rawDepth))
                {
                    continue;
                }

                float sceneDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
                if (sceneDepth < clip.w - _LiveLightingContactBias)
                {
                    // Closer to the surface means a tighter contact: darken more the first few
                    // centimetres, and fade the term out as the ray reaches its full length.
                    contact = min(contact, saturate(travelled / max(_LiveLightingContactLength, 1.0e-4)));
                }
            }

            return lerp(1.0, contact, _LiveLightingContactStrength * facing);
        }

        /// <summary>
        /// Screen-space indirect radiance from the opaque colour buffer. Samples behind the tangent
        /// hemisphere or hidden by a closer surface are rejected, then the gathered radiance is
        /// attenuated by distance, softly knee-compressed and energy-clamped.
        /// </summary>
        float3 LiveLightingIndirect(float2 uv, float3 centerView, float centerDepth, float3 viewNormal)
        {
            float radius = _LiveLightingGiRadius;
            float radiusPixels = radius * _LiveLightingProjScale / max(centerDepth, 0.05);
            float2 texel = _LiveLightingHalfMetrics.xy;
            float noise = LiveLightingNoise(uv * _LiveLightingHalfMetrics.zw + 0.37);

            float3 radiance = float3(0.0, 0.0, 0.0);
            float weightSum = 0.0;

            [unroll]
            for (int direction = 0; direction < GiDirections; direction++)
            {
                float angle = (direction + noise) * (2.0 * Pi / GiDirections);
                float2 step = float2(cos(angle), sin(angle));

                [unroll]
                for (int sample = 1; sample <= GiSamplesPerDirection; sample++)
                {
                    float t = sample / (float)GiSamplesPerDirection;
                    float2 sampleUv = uv + step * radiusPixels * t * t * texel;
                    if (sampleUv.x < 0.0 || sampleUv.y < 0.0 || sampleUv.x > 1.0 || sampleUv.y > 1.0)
                    {
                        continue;
                    }

                    float rawDepth = SampleSceneDepth(sampleUv);
                    if (LiveLightingIsSky(rawDepth))
                    {
                        continue;
                    }

                    float sampleDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
                    if (sampleDepth < centerDepth - _LiveLightingThickness)
                    {
                        continue;
                    }

                    float3 sampleView = LiveLightingViewPosition(sampleUv, rawDepth);
                    float3 delta = sampleView - centerView;
                    float distance = length(delta);
                    if (distance < 0.02 || distance > radius)
                    {
                        continue;
                    }

                    float facing = saturate(-dot(viewNormal, delta / distance));
                    float weight = (1.0 - distance / radius) * (0.25 + 0.75 * facing);
                    radiance += SampleSceneColor(sampleUv) * weight;
                    weightSum += weight;
                }
            }

            if (weightSum <= 1.0e-4)
            {
                return float3(0.0, 0.0, 0.0);
            }

            float3 indirect = radiance / weightSum;
            float luma = dot(indirect, LumaWeights);
            indirect *= 1.0 - smoothstep(0.75, 3.0, luma) * 0.6;
            return min(indirect, _LiveLightingGiMaxEnergy.xxx);
        }

        struct LiveLightingVaryings
        {
            float4 positionCS : SV_POSITION;
            float2 texcoord : TEXCOORD0;
        };

        LiveLightingVaryings VertLiveLighting(uint vertexID : SV_VertexID)
        {
            LiveLightingVaryings output;
            output.positionCS = GetFullScreenTriangleVertexPosition(vertexID);
            output.texcoord = GetFullScreenTriangleTexCoord(vertexID);
            return output;
        }

        float4 SampleHalf(float2 uv)
        {
            return SAMPLE_TEXTURE2D_X(_LiveLightingHalfTex, sampler_LinearClamp, uv);
        }
        ENDHLSL

        // Half-resolution occlusion + indirect radiance: rgb = bounce, a = occlusion factor.
        Pass
        {
            Name "LightingEnhancement"

            HLSLPROGRAM
            #pragma vertex VertLiveLighting
            #pragma fragment FragLightingEnhancement

            float4 FragLightingEnhancement(LiveLightingVaryings input) : SV_Target
            {
                float2 uv = input.texcoord;
                float rawDepth = SampleSceneDepth(uv);
                if (LiveLightingIsSky(rawDepth))
                {
                    return float4(0.0, 0.0, 0.0, 1.0);
                }

                float3 worldPosition = LiveLightingWorldPosition(uv, rawDepth);
                float3 viewPosition = mul(unity_MatrixV, float4(worldPosition, 1.0)).xyz;
                float centerDepth = LinearEyeDepth(rawDepth, _ZBufferParams);
                float3 worldNormal = LiveLightingNormal(uv, worldPosition, viewPosition);
                float3 viewNormal = normalize(mul((float3x3)unity_MatrixV, worldNormal));

                float occlusion = 1.0;
                if (_LiveLightingSsaoWeight > 0.0)
                {
                    occlusion = LiveLightingAmbientOcclusion(uv, viewPosition, centerDepth, viewNormal);
                    occlusion *= LiveLightingContactShadow(uv, worldPosition, worldNormal);
                }

                float3 indirect = float3(0.0, 0.0, 0.0);
                if (_LiveLightingSsgiWeight > 0.0)
                {
                    indirect = LiveLightingIndirect(uv, viewPosition, centerDepth, viewNormal);
                }

                return float4(indirect, occlusion);
            }
            ENDHLSL
        }

        // Depth-aware separable blur of both channels, so the interleaved noise of the lighting
        // pass disappears without bleeding across a silhouette.
        Pass
        {
            Name "BilateralBlur"

            HLSLPROGRAM
            #pragma vertex VertLiveLighting
            #pragma fragment FragBilateralBlur

            float4 FragBilateralBlur(LiveLightingVaryings input) : SV_Target
            {
                float2 uv = input.texcoord;
                float4 center = SampleHalf(uv);

                float centerRaw = SampleSceneDepth(uv);
                if (LiveLightingIsSky(centerRaw))
                {
                    return center;
                }

                float centerDepth = LinearEyeDepth(centerRaw, _ZBufferParams);
                float threshold = max(_LiveLightingDepthThreshold, centerDepth * 0.04);
                float2 texel = _LiveLightingHalfMetrics.xy * _LiveLightingBlurDirection.xy;

                float4 sum = center;
                float weightSum = 1.0;

                [unroll]
                for (int tap = 1; tap <= 4; tap++)
                {
                    float spatial = exp(-0.5 * (tap * tap) / 2.25);
                    float2 tapUv = uv + texel * (float)tap;

                    float tapRaw = SampleSceneDepth(tapUv);
                    if (LiveLightingIsSky(tapRaw))
                    {
                        continue;
                    }

                    float tapDepth = LinearEyeDepth(tapRaw, _ZBufferParams);
                    float depthWeight = saturate(1.0 - abs(tapDepth - centerDepth) / threshold);
                    float weight = spatial * depthWeight;
                    sum += SAMPLE_TEXTURE2D_X(_LiveLightingHalfTex, sampler_LinearClamp, tapUv) * weight;
                    weightSum += weight;
                }

                return sum / weightSum;
            }
            ENDHLSL
        }

        // Occlusion composite: the hardware multiplies the frame by the occluded brightness
        // (out = dst * src), so the multisampled camera colour is never read back.
        Pass
        {
            Name "CompositeOcclusion"

            Blend DstColor Zero
            ColorMask RGB

            HLSLPROGRAM
            #pragma vertex VertLiveLighting
            #pragma fragment FragCompositeOcclusion

            float4 FragCompositeOcclusion(LiveLightingVaryings input) : SV_Target
            {
                float2 uv = input.texcoord;
                if (LiveLightingIsSky(SampleSceneDepth(uv)))
                {
                    discard;
                }

                float occlusion = saturate(SampleHalf(uv).a);
                float weight = saturate(_LiveLightingSsaoWeight);
                float factor = lerp(1.0, occlusion, weight);

                // Occlusion must not extinguish a region that is already dark: the factor never
                // drops below the floor, so the authored flat shadow keeps its value instead of
                // being crushed to pure black.
                factor = max(factor, lerp(1.0, _LiveLightingAoFloor, weight));
                return float4(factor, factor, factor, 1.0);
            }
            ENDHLSL
        }

        // Radiance composite: additive, weighted by the user strength and a gentle albedo
        // approximation so dark surfaces bounce less instead of glowing.
        Pass
        {
            Name "CompositeRadiance"

            Blend One One
            ColorMask RGB

            HLSLPROGRAM
            #pragma vertex VertLiveLighting
            #pragma fragment FragCompositeRadiance

            float4 FragCompositeRadiance(LiveLightingVaryings input) : SV_Target
            {
                float2 uv = input.texcoord;
                if (LiveLightingIsSky(SampleSceneDepth(uv)))
                {
                    discard;
                }

                float3 indirect = SampleHalf(uv).rgb;
                if (dot(indirect, indirect) < 1.0e-8)
                {
                    discard;
                }

                float albedoLuma = dot(SampleSceneColor(uv), LumaWeights);
                indirect *= lerp(0.55, 1.0, saturate(albedoLuma));
                indirect *= _LiveLightingSsgiWeight * _LiveLightingGiGain;
                indirect = min(indirect, _LiveLightingGiMaxEnergy.xxx);

                if (dot(indirect, indirect) < 1.0e-8)
                {
                    discard;
                }

                return float4(indirect, 1.0);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
