// Screen-space composite of CUTT MultiCamera banks used by Gallop.Live.MultiCameraCompositor.
// A bank whose key authors a split-screen mask (Left/Right/Up/Down/corner) owns one region of the
// frame, so its camera renders its own authored view into a region-sized texture and the quad is
// laid over that region only; the authored divider (`LineType == Color`) is drawn along the cut
// edge inside the quad. The rotated custom mask keeps a full-frame quad and cuts it with a
// half-plane, which is how the authored maskRoll sweep works. Full-screen crossfades use the same
// shader with every divider edge disabled, so the quad alpha alone drives the dissolve.
Shader "Gallop/Live/MultiCameraComposite"
{
    Properties
    {
        [PerRendererData] _MainTex ("Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)

        // Size of the quad in pixels, used to place the divider inside the quad.
        _QuadSize ("Quad Size (px)", Vector) = (1280,720,0,0)

        // Divider edges of the quad: 1 = left, 2 = right, 4 = bottom, 8 = top.
        _LineEdges ("Divider Edges", Float) = 0
        _LineWidth ("Divider Width (px)", Float) = 2
        _LineColor ("Divider Colour", Color) = (1,1,1,1)
        _LineSoftness ("Divider Softness (px)", Float) = 1

        // Rotated custom mask: a half-plane through _MaskCenter rotated by _MaskRoll degrees,
        // where 0 is horizontal and -90 is vertical, keeping the side its normal points at.
        _MaskRotated ("Rotated Mask", Float) = 0
        _MaskRoll ("Mask Roll (deg)", Float) = 0
        _MaskCenter ("Mask Center", Vector) = (0.5,0.5,0,0)
        _MaskSoftness ("Mask Softness (px)", Float) = 1
    }

    SubShader
    {
        Tags
        {
            "Queue" = "Overlay"
            "RenderType" = "Transparent"
            "IgnoreProjector" = "True"
            "PreviewType" = "Plane"
        }

        Cull Off
        Lighting Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };

            sampler2D _MainTex;
            fixed4 _Color;
            float4 _QuadSize;
            float _LineEdges;
            float _LineWidth;
            fixed4 _LineColor;
            float _LineSoftness;
            float _MaskRotated;
            float _MaskRoll;
            float4 _MaskCenter;
            float _MaskSoftness;

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.color = v.color * _Color;
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                float2 pixel = i.uv * _QuadSize.xy;
                float maskAlpha = 1.0;
                float lineDistance = 1.0e6;

                if (_MaskRotated > 0.5)
                {
                    float softness = max(_MaskSoftness, 0.001);
                    float2 screenSize = _ScreenParams.xy;
                    float2 offset = i.uv * screenSize - _MaskCenter.xy * screenSize;
                    float radians = _MaskRoll * 0.01745329252;
                    float2 normal = float2(-sin(radians), cos(radians));
                    float distanceToDivider = dot(offset, normal);
                    maskAlpha = smoothstep(-softness, softness, distanceToDivider);
                    lineDistance = abs(distanceToDivider);
                }
                else
                {
                    int edges = (int)_LineEdges;
                    if ((edges & 1) != 0)
                    {
                        lineDistance = min(lineDistance, pixel.x);
                    }
                    if ((edges & 2) != 0)
                    {
                        lineDistance = min(lineDistance, _QuadSize.x - pixel.x);
                    }
                    if ((edges & 4) != 0)
                    {
                        lineDistance = min(lineDistance, pixel.y);
                    }
                    if ((edges & 8) != 0)
                    {
                        lineDistance = min(lineDistance, _QuadSize.y - pixel.y);
                    }
                }

                float halfWidth = max(_LineWidth, 0.0) * 0.5;
                float lineSoft = max(_LineSoftness, 0.001);
                float dividerAlpha = halfWidth > 0.0 && lineDistance < halfWidth + lineSoft
                    ? 1.0 - smoothstep(halfWidth, halfWidth + lineSoft, lineDistance)
                    : 0.0;

                // The bank target is an 8-bit UNORM sRGB texture, so the sampled colour is already
                // clamped to 0..1 and free of NaN/Inf: no extra guard is needed before the blend.
                // The tint alpha only drives the dissolve weight; scaling RGB by it would darken the
                // bank image by alpha squared and let additive beams written with a low alpha punch
                // transparent holes through the crossfade.
                fixed4 bankColor = tex2D(_MainTex, i.uv);
                float alpha = saturate(max(maskAlpha, dividerAlpha * _LineColor.a) * i.color.a);
                fixed3 rgb = lerp(bankColor.rgb * i.color.rgb, _LineColor.rgb, saturate(dividerAlpha));
                return fixed4(rgb, alpha);
            }

            ENDCG
        }
    }
}
