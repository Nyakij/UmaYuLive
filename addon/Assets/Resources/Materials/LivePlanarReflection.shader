Shader "Hidden/UmaYu/LivePlanarReflection"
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
        // Declares the shared linear-clamp sampler the reflection target is sampled with; the
        // composite draws its own full-screen triangle instead of using the blit quad.
        #include "Packages/com.unity.render-pipelines.core/Runtime/Utilities/Blit.hlsl"

        // Reflection target rendered by LivePlanarReflectionDriver (half resolution, HDR, no
        // post-processing) and the mirrored camera's projection * view.
        TEXTURE2D_X(_LivePlanarReflectionTex);
        float4x4 _LivePlanarReflectionVP;

        // Inverse of the live camera's GPU projection times its view matrix, used to rebuild the
        // world position of a depth sample.
        float4x4 _LivePlanarInvViewProj;

        // (1/w, 1/h, w, h) of the live camera and of the reflection target.
        float4 _LivePlanarCameraMetrics;
        float4 _LivePlanarReflectionMetrics;

        // Floor plane the live is mirrored about, the user weight and the reflected-radiance clamp.
        float _LivePlanarPlaneY;
        float _LivePlanarWeight;
        float _LivePlanarMaxHdr;

        // Authored MirrorReflection footprints as (minX, minZ, maxX, maxZ) world rectangles: the
        // overlay is suppressed inside them so the game's own mirror never gets a second reflection.
        float _LivePlanarMirrorCount;
        float4 _LivePlanarMirrorRect[4];

        // Floor gate: only a nearly horizontal, upward-facing surface receives the overlay.
        static const float FloorNormalMin = 0.86;
        static const float FloorNormalMax = 0.96;

        // Height band around the floor plane: the reflection lives on the floor, not on the risers
        // or on the characters standing on it.
        static const float FloorBandInner = 0.08;
        static const float FloorBandOuter = 0.45;

        // Grazing-angle Fresnel: a polished floor reflects far more at a shallow view angle.
        static const float FresnelBase = 0.18;
        static const float FresnelPower = 3.0;

        // Distance fade, in metres, so the far end of a large arena does not turn into a mirror.
        static const float FadeStartMetres = 18.0;
        static const float FadeEndMetres = 45.0;

        // Soft edge of an authored-mirror footprint, in metres.
        static const float MirrorFeatherMetres = 0.35;

        // A device depth closer to the far plane than this is sky (reversed-Z on D3D, forward-Z on GL).
        static const float SkyDepthEpsilon = 1.0e-5;

        bool LivePlanarIsSky(float rawDepth)
        {
        #if UNITY_REVERSED_Z
            return rawDepth <= SkyDepthEpsilon;
        #else
            return rawDepth >= 1.0 - SkyDepthEpsilon;
        #endif
        }

        /// <summary>Reconstructs the world position of a depth sample.</summary>
        float3 LivePlanarWorldPosition(float2 uv, float rawDepth)
        {
            return ComputeWorldSpacePosition(uv, rawDepth, _LivePlanarInvViewProj);
        }

        /// <summary>View-space position of a depth sample; invalid on sky pixels.</summary>
        float3 LivePlanarViewPosition(float2 uv, out bool valid)
        {
            float rawDepth = SampleSceneDepth(uv);
            valid = !LivePlanarIsSky(rawDepth);
            if (!valid)
            {
                return float3(0.0, 0.0, 0.0);
            }

            return mul(unity_MatrixV, float4(LivePlanarWorldPosition(uv, rawDepth), 1.0)).xyz;
        }

        /// <summary>
        /// Edge-preserving world normal from four depth taps. On both axes the neighbour with the
        /// smaller depth delta is used, so a silhouette never mixes foreground and background
        /// samples into a bogus normal (the classic depth-derivative halo on anime outlines).
        /// </summary>
        float3 LivePlanarNormal(float2 uv, float3 centerWorld, float3 centerView)
        {
            float2 texel = _LivePlanarCameraMetrics.xy;

            bool validLeft;
            bool validRight;
            bool validDown;
            bool validUp;
            float3 viewLeft = LivePlanarViewPosition(uv - float2(texel.x, 0.0), validLeft);
            float3 viewRight = LivePlanarViewPosition(uv + float2(texel.x, 0.0), validRight);
            float3 viewDown = LivePlanarViewPosition(uv + float2(0.0, texel.y), validDown);
            float3 viewUp = LivePlanarViewPosition(uv - float2(0.0, texel.y), validUp);

            float3 worldLeft = validLeft ? LivePlanarWorldPosition(uv - float2(texel.x, 0.0), SampleSceneDepth(uv - float2(texel.x, 0.0))) : centerWorld;
            float3 worldRight = validRight ? LivePlanarWorldPosition(uv + float2(texel.x, 0.0), SampleSceneDepth(uv + float2(texel.x, 0.0))) : centerWorld;
            float3 worldDown = validDown ? LivePlanarWorldPosition(uv + float2(0.0, texel.y), SampleSceneDepth(uv + float2(0.0, texel.y))) : centerWorld;
            float3 worldUp = validUp ? LivePlanarWorldPosition(uv - float2(0.0, texel.y), SampleSceneDepth(uv - float2(0.0, texel.y))) : centerWorld;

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

            // "along" points up the screen, "across" to the right. The tangent pair defines the
            // surface plane; its orientation is normalised so the normal always faces the camera,
            // which makes the gate independent of the camera roll and of the uv origin.
            float3 normal = normalize(cross(across, along));
            if (dot(normal, _WorldSpaceCameraPos.xyz - centerWorld) < 0.0)
            {
                normal = -normal;
            }

            return normal;
        }

        /// <summary>1 outside every authored mirror footprint, 0 inside it.</summary>
        float LivePlanarAuthoredMirrorMask(float2 worldXZ)
        {
            float mask = 1.0;
            [unroll]
            for (int i = 0; i < 4; i++)
            {
                if (i >= (int)_LivePlanarMirrorCount)
                {
                    break;
                }

                float4 rect = _LivePlanarMirrorRect[i];
                float insideX = smoothstep(rect.x - MirrorFeatherMetres, rect.x + MirrorFeatherMetres, worldXZ.x)
                    * (1.0 - smoothstep(rect.z - MirrorFeatherMetres, rect.z + MirrorFeatherMetres, worldXZ.x));
                float insideZ = smoothstep(rect.y - MirrorFeatherMetres, rect.y + MirrorFeatherMetres, worldXZ.y)
                    * (1.0 - smoothstep(rect.w - MirrorFeatherMetres, rect.w + MirrorFeatherMetres, worldXZ.y));
                mask = min(mask, 1.0 - insideX * insideZ);
            }

            return mask;
        }

        /// <summary>Projects a world position into the mirrored camera and samples the reflection.</summary>
        float3 LivePlanarSampleReflection(float3 worldPosition)
        {
            float4 clipPosition = mul(_LivePlanarReflectionVP, float4(worldPosition, 1.0));
            float denominator = max(abs(clipPosition.w), 1.0e-5);
            float2 reflectionUv = clipPosition.xy / denominator * 0.5 + 0.5;

            // NDC is Y-up, the target's texture space is Y-down on a top-left origin API.
        #if UNITY_UV_STARTS_AT_TOP
            reflectionUv.y = 1.0 - reflectionUv.y;
        #endif

            // Half-texel four-tap average: a polished floor softens the reflection rather than
            // mirroring it perfectly, and it hides the half-resolution target's aliasing.
            float2 tap = _LivePlanarReflectionMetrics.xy * 0.5;
            float3 reflection = 0.0;
            reflection += SAMPLE_TEXTURE2D_X(_LivePlanarReflectionTex, sampler_LinearClamp, reflectionUv + float2(tap.x, tap.y)).rgb;
            reflection += SAMPLE_TEXTURE2D_X(_LivePlanarReflectionTex, sampler_LinearClamp, reflectionUv + float2(-tap.x, tap.y)).rgb;
            reflection += SAMPLE_TEXTURE2D_X(_LivePlanarReflectionTex, sampler_LinearClamp, reflectionUv + float2(tap.x, -tap.y)).rgb;
            reflection += SAMPLE_TEXTURE2D_X(_LivePlanarReflectionTex, sampler_LinearClamp, reflectionUv + float2(-tap.x, -tap.y)).rgb;
            return reflection * 0.25;
        }
        ENDHLSL

        Pass
        {
            Name "PlanarReflectionComposite"

            // The frame is the destination, the reflected radiance the source: the hardware mixes
            // them per sample with the floor mask as alpha, so the camera colour is never read back.
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB

            HLSLPROGRAM
            #pragma vertex VertPlanarReflection
            #pragma fragment FragPlanarReflection

            struct PlanarReflectionVaryings
            {
                float4 positionCS : SV_POSITION;
                float2 texcoord : TEXCOORD0;
            };

            PlanarReflectionVaryings VertPlanarReflection(uint vertexID : SV_VertexID)
            {
                PlanarReflectionVaryings output;
                output.positionCS = GetFullScreenTriangleVertexPosition(vertexID);
                output.texcoord = GetFullScreenTriangleTexCoord(vertexID);
                return output;
            }

            float4 FragPlanarReflection(PlanarReflectionVaryings input) : SV_Target
            {
                float2 uv = input.texcoord;

                float rawDepth = SampleSceneDepth(uv);
                if (LivePlanarIsSky(rawDepth))
                {
                    discard;
                }

                float3 worldPosition = LivePlanarWorldPosition(uv, rawDepth);
                float3 viewPosition = mul(unity_MatrixV, float4(worldPosition, 1.0)).xyz;
                float3 worldNormal = LivePlanarNormal(uv, worldPosition, viewPosition);

                float upGate = smoothstep(FloorNormalMin, FloorNormalMax, worldNormal.y);
                float heightBand = 1.0 - smoothstep(FloorBandInner, FloorBandOuter,
                    abs(worldPosition.y - _LivePlanarPlaneY));

                float3 toCamera = _WorldSpaceCameraPos.xyz - worldPosition;
                float3 viewDirection = normalize(toCamera);
                float grazing = saturate(1.0 - dot(worldNormal, viewDirection));
                float fresnel = FresnelBase + (1.0 - FresnelBase) * pow(grazing, FresnelPower);

                float distanceFade = 1.0 - smoothstep(FadeStartMetres, FadeEndMetres,
                    length(toCamera));

                float floorMask = upGate * heightBand * fresnel * distanceFade
                    * LivePlanarAuthoredMirrorMask(worldPosition.xz);
                float blend = saturate(floorMask * _LivePlanarWeight);

                // Outside the floor mask nothing is written at all, so the pixel keeps its exact
                // multisampled value instead of being copied through a scratch target.
                if (blend <= 1.0e-4)
                {
                    discard;
                }

                float3 reflection = LivePlanarSampleReflection(worldPosition);
                reflection = min(reflection, _LivePlanarMaxHdr.xxx);

                return float4(reflection, blend);
            }
            ENDHLSL
        }
    }

    Fallback Off
}
