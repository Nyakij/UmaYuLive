// Full-screen post-film colour layer compositor used by Gallop.Live.PostFilmColorLayers.
// The CUTT `postFilm*Keys` tracks describe colour/vignette layers (filmMode 1..7), so this shader
// reproduces the official vocabulary: Lerp / Add / Mul plus their Vignette variants and
// Monochrome. Blend factors are supplied per material (Blend [_SrcBlend] [_DstBlend]) because the
// mode is authored per key, not per layer.
//
// Vignette mask: the authored `filmOptionParam` (radius, feather) plus `filmOffsetParam`,
// `filmScale` and `RollAngle` describe the spot a vignette layer acts on. Every family acts on
// the region *outside* that spot: an additive key glows as a rim light (which is what
// `VignetteAdd` authors in the shipped songs) and a multiply key darkens the frame towards its
// edges (which is what `VignetteMul` authors). The authored spot itself is never brightened or
// darkened by the layer.
Shader "Gallop/Live/PostFilmColorOverlay"
{
    Properties
    {
        [PerRendererData] _MainTex ("Texture", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
        _SrcBlend ("Source Blend", Float) = 5
        _DstBlend ("Destination Blend", Float) = 10
        _PostFilmMode ("Post Film Mode", Float) = 1
        _PostFilmColorType ("Colour Type", Float) = 0
        _PostFilmPower ("Power", Float) = 0
        _PostFilmColor0 ("Colour 0", Color) = (0,0,0,1)
        _PostFilmColor1 ("Colour 1", Color) = (0,0,0,1)
        _PostFilmColor2 ("Colour 2", Color) = (0,0,0,1)
        _PostFilmColor3 ("Colour 3", Color) = (0,0,0,1)
        _VignetteCenter ("Vignette Center", Vector) = (0.5,0.5,0,0)
        _VignetteRadius ("Vignette Radius", Float) = 0.5
        _VignetteFeather ("Vignette Feather", Float) = 0.5
        _VignetteAspect ("Vignette Aspect", Float) = 1.78
        _VignetteRoll ("Vignette Roll (sin, cos)", Vector) = (0,1,0,0)
        _VignetteScale ("Vignette Scale", Vector) = (1,1,0,0)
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
        Blend [_SrcBlend] [_DstBlend]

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

            fixed4 _Color;
            float _PostFilmMode;
            float _PostFilmColorType;
            float _PostFilmPower;
            fixed4 _PostFilmColor0;
            fixed4 _PostFilmColor1;
            fixed4 _PostFilmColor2;
            fixed4 _PostFilmColor3;
            float4 _VignetteCenter;
            float _VignetteRadius;
            float _VignetteFeather;
            float _VignetteAspect;
            float4 _VignetteRoll;
            float4 _VignetteScale;

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = v.uv;
                o.color = v.color * _Color;
                return o;
            }

            // ColorAll / Color2TopBottom / Color2LeftRight / Color4, matching PostColorType.
            fixed4 ResolveLayerColor (float2 uv)
            {
                if (_PostFilmColorType < 0.5)
                {
                    return _PostFilmColor0;
                }

                if (_PostFilmColorType < 1.5)
                {
                    return lerp(_PostFilmColor0, _PostFilmColor1, saturate(uv.y));
                }

                if (_PostFilmColorType < 2.5)
                {
                    return lerp(_PostFilmColor0, _PostFilmColor1, saturate(uv.x));
                }

                fixed4 bottom = lerp(_PostFilmColor0, _PostFilmColor1, saturate(uv.x));
                fixed4 top = lerp(_PostFilmColor2, _PostFilmColor3, saturate(uv.x));
                return lerp(bottom, top, saturate(uv.y));
            }

            fixed4 frag (v2f i) : SV_Target
            {
                fixed4 tint = ResolveLayerColor(i.uv);
                float power = saturate(_PostFilmPower);
                float alpha = power * tint.a * i.color.a;

                // FilmOffsetParam places the mask centre, FilmScale stretches it per axis and
                // RollAngle rotates it; FilmOptionParam carries its radius + feather.
                // A key that authors neither is a full-frame layer; every other key is a radial
                // mask (which is what the shipped songs author, in every film mode).
                if (_VignetteRadius > 0.0 || _VignetteFeather > 0.0)
                {
                    float2 offset = i.uv - _VignetteCenter.xy;
                    float2 rotated = float2(
                        offset.x * _VignetteRoll.y - offset.y * _VignetteRoll.x,
                        offset.x * _VignetteRoll.x + offset.y * _VignetteRoll.y);

                    float2 scale = max(abs(_VignetteScale.xy), float2(0.001, 0.001));
                    float2 scaled = rotated / scale;
                    scaled.x *= _VignetteAspect;

                    float distanceToCenter = length(scaled);
                    float feather = max(_VignetteFeather, 0.001);
                    alpha *= smoothstep(_VignetteRadius, _VignetteRadius + feather, distanceToCenter);
                }

                if (_PostFilmMode > 1.5 && _PostFilmMode < 2.5)
                {
                    // Additive: dst + src * power, alpha channel stays untouched.
                    return fixed4(tint.rgb * alpha, 0.0);
                }

                if (_PostFilmMode > 2.5 && _PostFilmMode < 3.5)
                {
                    // Multiply: dst * lerp(1, src, power).
                    return fixed4(lerp(fixed3(1.0, 1.0, 1.0), tint.rgb, alpha), 1.0);
                }

                if (_PostFilmMode > 4.5 && _PostFilmMode < 5.5)
                {
                    return fixed4(tint.rgb * alpha, 0.0);
                }

                if (_PostFilmMode > 5.5 && _PostFilmMode < 6.5)
                {
                    return fixed4(lerp(fixed3(1.0, 1.0, 1.0), tint.rgb, alpha), 1.0);
                }

                // Lerp / VignetteLerp / Monochrome (the CPU side flattens Monochrome to luminance).
                return fixed4(tint.rgb, alpha);
            }

            ENDCG
        }
    }
}
