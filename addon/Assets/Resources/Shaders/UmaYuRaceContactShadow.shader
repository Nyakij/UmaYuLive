// Plan 1 Phase 6: soft grounded contact shadow drawn under every race runner.
//
// The radial gradient is generated at runtime by `UmaYuRaceShadows`, so the patch has no texture
// dependency and cannot go missing with a course download. It is drawn on the built-in unlit
// transparent path — the same path the material layer's albedo-only surfaces already use in this
// project — because that path is measured to render under the URP asset, while a custom URP forward
// pass never appeared in the capture.

Shader "UmaYu/RaceContactShadow"
{
    Properties
    {
        _MainTex("Contact Gradient", 2D) = "white" {}
        _Color("Shadow Colour", Color) = (0.12, 0.12, 0.19, 0.5)
        _FadeDistance("Camera Fade Start (m)", Float) = 220
        _Softness("Edge Softness", Range(0.01, 1)) = 0.55
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "RenderType" = "Transparent" "IgnoreProjector" = "True" }

        Blend SrcAlpha OneMinusSrcAlpha
        ZWrite Off
        ZTest LEqual
        Cull Off
        Offset -1, -1

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            float _FadeDistance;
            float _Softness;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 worldPos : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float coverage = tex2D(_MainTex, i.uv).a;
                // Squaring the gradient keeps the patch dense at the feet and airy at its rim, so a
                // 1.4 m patch does not read as a painted ellipse on the turf.
                coverage *= coverage;

                float fade = 1.0 - saturate(
                    (distance(i.worldPos, _WorldSpaceCameraPos) - _FadeDistance)
                    / max(_FadeDistance, 1.0));
                float alpha = saturate(coverage / max(_Softness, 0.01)) * _Color.a * fade;
                clip(alpha - 0.004);
                return fixed4(_Color.rgb, alpha);
            }
            ENDCG
        }
    }

    Fallback Off
}
