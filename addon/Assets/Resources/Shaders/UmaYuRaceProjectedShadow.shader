// Plan 1 Phase 6: sun-projected silhouette shadow for the race field and the start gate.
//
// Why this and not a shadow-map caster: the measured install ships character body shaders
// (`Gallop/3D/Chara/Toon*`) and the gate prop shaders with no `ShadowCaster` pass, while the course
// ground shaders (`Gallop/3D/Bg/LightmapColorFog`) never sample URP's shadow map — so a shadow map
// would have neither a caster nor a receiver, and a pass cannot be appended to a bundled shader at
// runtime. This shader instead projects the *actual animated mesh* along the directional light onto
// the horizontal plane the runner stands on and draws the result as a soft dark tint: the shadow is
// sun-aligned by construction, follows the real pose, stays crisp at every lens distance, and never
// touches the track's baked lightmap.
//
// It uses the built-in unlit transparent path (legacy CG, no URP include) because that path is
// measured to render under this URP asset — the material layer draws every albedo-only course slot
// the same way — while a custom URP forward pass never appeared in the capture.
//
// Per-body values arrive through a MaterialPropertyBlock: `_PlaneHeightWS` is the ground height under
// that runner (updated as she moves along the course); `_LightDirectionWS` is the scene sun.

Shader "UmaYu/RaceProjectedShadow"
{
    Properties
    {
        _Color("Shadow Colour", Color) = (0.16, 0.16, 0.24, 0.5)
        _FadeDistance("Camera Fade Start (m)", Float) = 200
        _LiftMetres("Lift Above Ground (m)", Float) = 0.015
        _LightDirectionWS("Light Direction (world)", Vector) = (0.5, -0.8, 0.3, 0)
        _PlaneHeightWS("Ground Height (world Y)", Float) = 0
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        Blend SrcAlpha OneMinusSrcAlpha
        // ZWrite On collapses the flattened body to its nearest fragment, so overlapping limbs
        // darken once instead of stacking into a solid plate.
        ZWrite On
        ZTest LEqual
        Cull Off
        Offset -1, -1

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            fixed4 _Color;
            float _FadeDistance;
            float _LiftMetres;
            float4 _LightDirectionWS;
            float _PlaneHeightWS;

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float3 worldPos : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                float3 positionWS = mul(unity_ObjectToWorld, v.vertex).xyz;
                float3 normalWS = UnityObjectToWorldNormal(v.normal);

                // March each vertex along the light until it reaches the ground plane. A sun at or
                // below the horizon cannot project a usable silhouette, so the ray is clamped just
                // short of horizontal instead of producing an infinite shadow.
                float3 lightDir = normalize(_LightDirectionWS.xyz);
                float down = min(lightDir.y, -0.05);
                float travel = max((_PlaneHeightWS - positionWS.y) / down, 0.0);
                float3 projected = positionWS + lightDir * travel;
                projected.y = _PlaneHeightWS + _LiftMetres;

                o.worldPos = projected;
                o.normalWS = normalWS;
                o.pos = UnityWorldToClipPos(projected);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float3 lightDir = normalize(_LightDirectionWS.xyz);
                // A limb facing the light lies on the lit side of the body, so its projected patch is
                // faded: what remains reads as the silhouette the sun actually blocks.
                float facing = saturate(dot(normalize(i.normalWS), -lightDir));
                float fade = 1.0 - saturate(
                    (distance(i.worldPos, _WorldSpaceCameraPos) - _FadeDistance)
                    / max(_FadeDistance, 1.0));
                float alpha = _Color.a * lerp(0.45, 1.0, facing) * fade;
                clip(alpha - 0.004);
                return fixed4(_Color.rgb, alpha);
            }
            ENDCG
        }
    }

    Fallback Off
}
