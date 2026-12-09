using System.Globalization;
using Gallop.ImageEffect;
using Gallop.Live.Cutt;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UI;

namespace Gallop.Live
{
    /// <summary>Resolved colour/vignette state of one authored post-film layer at the current
    /// frame, already interpolated between its keys.</summary>
    public struct PostFilmColorState
    {
        public PostFilmMode mode;
        public PostColorType colorType;
        public float power;
        public Color color0;
        public Color color1;
        public Color color2;
        public Color color3;
        public Vector2 offsetParam;
        public Vector4 optionParam;
        public Vector2 filmScale;
        public float rollAngle;
        public int keyFrame;
        /// <summary>Authored MultiCamera bank the state was read from, or -1 for the main track.</summary>
        public int multiCameraBank;
        /// <summary>Authored <c>depthPower</c>: strength of the depth term, 0 = no attenuation.</summary>
        public float depthPower;
        /// <summary>Authored <c>DepthClip</c>: fraction of the camera depth range the layer starts
        /// at; a key that authors more than 1 disables clipping (the shipped sentinel is 2).</summary>
        public float depthClip;
        /// <summary>Authored <c>colorBlend</c>; <c>None</c> keeps <see cref="mode"/> authoritative.</summary>
        public LiveTimelineKeyPostFilmData.ColorBlend colorBlend;
        /// <summary>Authored <c>colorBlendFactor</c>, scaling the blend weight when a blend is set.</summary>
        public float colorBlendFactor;
    }

    /// <summary>Renders the three stacked authored post-film colour/vignette layers
    /// (<c>postFilmKeys</c>, <c>postFilm2Keys</c>, <c>postFilm3Keys</c>) with the official
    /// PostFilmMode blend vocabulary, routing every frame to one colour space:
    ///
    /// - a frame whose multiply layer (<c>Mul</c> / <c>VignetteMul</c>) is authored last, or that
    ///   authors no multiply layer, keeps the screen-space canvas for the additive / lerp /
    ///   monochrome families with the measured display gain, the additive family blending in
    ///   screen so a bright frame keeps its highlight rolloff;
    /// - a frame that authors a multiply layer keeps it (plus any later layer) on the pre-tonemap
    ///   <c>LivePostFilmColorFeature</c>, because its authored <c>filmPower</c> is a linear
    ///   darkening weight;
    /// - a frame whose authored order interleaves the families (an additive layer *before* a
    ///   multiply layer) is promoted as a whole to the pre-tonemap pass, so the authored order is
    ///   preserved inside a single colour space.
    ///
    /// The canvas is also the fallback: while the pre-tonemap compositor is not ready every family
    /// draws on the canvas exactly as before, so a build can never silently lose a layer. A layer
    /// with no active key is disabled, so a song without colour layers draws nothing.</summary>
    public sealed class PostFilmColorLayers
    {
        /// <summary>Number of stacked authored layers (postFilm, postFilm2, postFilm3).</summary>
        public const int LayerCount = 3;

        private const string CanvasName = "PostFilmColorCanvas";
        private const string LayerObjectName = "PostFilmColorLayer";
        private const string ShaderResourceName = "PostFilmColorOverlay";

        /// <summary>Below the UV movie overlay (3000) so a cut-in movie stays on top.</summary>
        private const int SortingOrder = 2990;

        private const float MinVisiblePower = 0.001f;

        // Authored `filmPower` is written for the game's HDR post pass: the additive pass sums
        // colour * power before the scene tonemap, so a unit of authored power is a fraction of a
        // display-space step. The canvas composites in LDR, so an additive layer is scaled by the
        // display gain measured against the reference capture (an authored additive sum of ~1.2
        // lands ~38 display levels above the unfiltered frame). The multiply family is only scaled
        // here on the fallback path: the shipped path composites it in linear light at
        // LivePostFilmColorDiagnostics.MultiplyGain, so a raw 1.0 weight can no longer bake the
        // authored spot to black in display space.
        private const float AdditiveDisplayGain = 0.15f;
        private const float MultiplyDisplayGain = 0.5f;
        private const float MaxPower = 1f;

        // Additive layers promoted to the pre-tonemap pass (an authored order that interleaves the
        // families) keep the same numeric weight the canvas uses, so the promoted frame differs
        // from the canvas frame only by its colour space, exactly like the multiply family.
        private const float AdditiveLinearGain = AdditiveDisplayGain;

        // The diagnostics sample the mask formula on this grid to report the share of the frame a
        // layer covers with full alpha. 64 x 36 keeps one sample per 20x20 screen px at 1280x720,
        // which is finer than the smallest authored feather (0.05 of the frame height).
        private const int MaskSampleColumns = 64;
        private const int MaskSampleRows = 36;
        private const float MaskFullAlphaThreshold = 0.999f;
        private const float MaskMinAlpha = 0.001f;

        // FilmOffsetParam is authored in half-screen units around the frame centre, and
        // FilmOptionParam carries the vignette radius + feather in frame widths.
        private const float OffsetToCenterScale = 0.5f;

        // A zero authored FilmScale would collapse the mask coordinate space, so a missing scale
        // is treated as unit scale.
        private const float MinFilmScale = 0.001f;

        private static readonly int SrcBlendId = Shader.PropertyToID("_SrcBlend");
        private static readonly int DstBlendId = Shader.PropertyToID("_DstBlend");
        private static readonly int ModeId = Shader.PropertyToID("_PostFilmMode");
        private static readonly int ColorTypeId = Shader.PropertyToID("_PostFilmColorType");
        private static readonly int PowerId = Shader.PropertyToID("_PostFilmPower");
        private static readonly int Color0Id = Shader.PropertyToID("_PostFilmColor0");
        private static readonly int Color1Id = Shader.PropertyToID("_PostFilmColor1");
        private static readonly int Color2Id = Shader.PropertyToID("_PostFilmColor2");
        private static readonly int Color3Id = Shader.PropertyToID("_PostFilmColor3");
        private static readonly int VignetteCenterId = Shader.PropertyToID("_VignetteCenter");
        private static readonly int VignetteRadiusId = Shader.PropertyToID("_VignetteRadius");
        private static readonly int VignetteFeatherId = Shader.PropertyToID("_VignetteFeather");
        private static readonly int VignetteAspectId = Shader.PropertyToID("_VignetteAspect");
        private static readonly int VignetteRollId = Shader.PropertyToID("_VignetteRoll");
        private static readonly int VignetteScaleId = Shader.PropertyToID("_VignetteScale");

        private readonly RawImage[] _images = new RawImage[LayerCount];
        private readonly Material[] _materials = new Material[LayerCount];
        private readonly PostFilmColorState[] _applied = new PostFilmColorState[LayerCount];
        private readonly float[] _appliedPower = new float[LayerCount];
        private readonly bool[] _visible = new bool[LayerCount];

        /// <summary>Per-frame payload of the layers routed to the pre-tonemap pass.</summary>
        private readonly LivePostFilmLayerValues[] _hdrValues = new LivePostFilmLayerValues[LayerCount];
        private readonly bool[] _hdrVisible = new bool[LayerCount];

        /// <summary>Share of the frame each applied layer covers with full mask alpha.</summary>
        private readonly float[] _maskedFraction = new float[LayerCount];

        /// <summary>Share of the frame the authored depth term removes from each applied layer.</summary>
        private readonly float[] _depthFraction = new float[LayerCount];

        /// <summary>Colour space the last frame composited in, as reported by <see cref="FrameSpace"/>.</summary>
        private string _frameSpace = "none";

        /// <summary>Per-frame visibility of the authored layers, resolved before routing.</summary>
        private readonly bool[] _resolved = new bool[LayerCount];

        private Canvas _canvas;
        private bool _created;

        /// <summary>True when the shader resolved and the three layer quads exist.</summary>
        public bool IsCreated => _created;

        /// <summary>True when at least one multiply layer was routed to the pre-tonemap pass on the
        /// last applied frame.</summary>
        public bool HasVisibleHdrLayer
        {
            get
            {
                for (int i = 0; i < LayerCount; i++)
                {
                    if (_hdrVisible[i])
                        return true;
                }

                return false;
            }
        }

        /// <summary>Shader name currently bound to the layer materials (diagnostics).</summary>
        public string ShaderName => _materials[0] != null && _materials[0].shader != null
            ? _materials[0].shader.name
            : "none";

        /// <summary>Blend factors the additive family draws with on the canvas, as
        /// <c>src/dst</c> (diagnostics, so a capture can prove which composition model ran).</summary>
        public string AdditiveBlend => "One/OneMinusSrcColor";

        /// <summary>True when the layer quad currently draws.</summary>
        public bool IsLayerVisible(int layer)
        {
            return layer >= 0 && layer < LayerCount && _visible[layer];
        }

        /// <summary>State of the layer applied on the last frame (diagnostics).</summary>
        public PostFilmColorState AppliedState(int layer)
        {
            return layer >= 0 && layer < LayerCount ? _applied[layer] : default;
        }

        /// <summary>Clamped power of the layer applied on the last frame (diagnostics).</summary>
        public float AppliedPower(int layer)
        {
            return layer >= 0 && layer < LayerCount ? _appliedPower[layer] : 0f;
        }

        /// <summary>True and the pre-tonemap payload of the layer when the layer was routed to the
        /// multiply compositor on the last frame.</summary>
        public bool TryGetHdrLayer(int layer, out LivePostFilmLayerValues values)
        {
            if (layer >= 0 && layer < LayerCount && _hdrVisible[layer])
            {
                values = _hdrValues[layer];
                return true;
            }

            values = default;
            return false;
        }

        /// <summary>Colour space the layer was composited in on the last frame: <c>hdr</c> for the
        /// pre-tonemap pass, <c>ldr</c> for the canvas (diagnostics).</summary>
        public string LayerSpace(int layer)
        {
            if (layer < 0 || layer >= LayerCount)
                return "none";

            return _hdrVisible[layer] ? LivePostFilmColorDiagnostics.Space : "ldr";
        }

        /// <summary>Colour space the whole last frame composited in: <c>hdr</c> (every visible layer
        /// pre-tonemap), <c>ldr</c> (every visible layer on the canvas) or <c>mixed</c> (multiply
        /// layers pre-tonemap, later families on the canvas).</summary>
        public string FrameSpace => _frameSpace;

        /// <summary>Share of the frame the layer covered with full mask alpha on the last frame.</summary>
        public float MaskedFraction(int layer)
        {
            return layer >= 0 && layer < LayerCount ? _maskedFraction[layer] : 0f;
        }

        /// <summary>Share of the frame the authored depth pair removed from the layer on the last
        /// frame; 0 while the pair is inactive, which is the state of the audited songs.</summary>
        public float DepthAttenuatedFraction(int layer)
        {
            return layer >= 0 && layer < LayerCount ? _depthFraction[layer] : 0f;
        }

        /// <summary>Runtime state of the layer canvas and quads (diagnostics).</summary>
        public string DescribeState()
        {
            if (!_created)
                return "created=0";

            RawImage image = _images[0];
            CanvasRenderer renderer = image != null ? image.canvasRenderer : null;
            Vector2 size = image != null ? image.rectTransform.rect.size : Vector2.zero;
            return "canvas_active=" + (_canvas != null && _canvas.gameObject.activeInHierarchy ? 1 : 0)
                + ";canvas_enabled=" + (_canvas != null && _canvas.enabled ? 1 : 0)
                + ";image_enabled=" + (image != null && image.enabled ? 1 : 0)
                + ";rect=" + Mathf.RoundToInt(size.x) + "x" + Mathf.RoundToInt(size.y)
                + ";cull=" + (renderer != null && renderer.cull ? 1 : 0)
                + ";mat=" + (renderer != null && renderer.GetMaterial() != null ? 1 : 0)
                + ";supported=" + (_materials[0] != null && _materials[0].shader != null && _materials[0].shader.isSupported ? 1 : 0)
                + ";passes=" + (_materials[0] != null ? _materials[0].passCount : -1)
                + ";hdr=" + DescribeHdrLayers()
                + ";layer=" + (_canvas != null ? _canvas.sortingOrder : -1);
        }

        /// <summary>Number of layers routed to the pre-tonemap compositor on the last frame.</summary>
        private string DescribeHdrLayers()
        {
            int count = 0;
            for (int i = 0; i < LayerCount; i++)
            {
                if (_hdrVisible[i])
                    count++;
            }

            return count.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Builds the overlay canvas and its three layer quads. Nothing is visible until
        /// an authored key is applied.</summary>
        public void Create()
        {
            if (_created)
                return;

            Shader shader = Resources.Load<Shader>(ShaderResourceName);
            if (shader == null)
            {
                Debug.LogWarning("[PostFilmColorLayers] shader '" + ShaderResourceName + "' is missing; colour post-film layers stay off.");
                return;
            }

            var canvasObject = new GameObject(CanvasName);
            Object.DontDestroyOnLoad(canvasObject);

            _canvas = canvasObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = SortingOrder;

            for (int i = 0; i < LayerCount; i++)
            {
                var layerObject = new GameObject(LayerObjectName + i);
                layerObject.transform.SetParent(canvasObject.transform, false);

                var image = layerObject.AddComponent<RawImage>();
                image.texture = Texture2D.whiteTexture;
                image.raycastTarget = false;

                RectTransform rect = image.rectTransform;
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;

                var material = new Material(shader)
                {
                    hideFlags = HideFlags.HideAndDontSave
                };
                image.material = material;

                _images[i] = image;
                _materials[i] = material;
                image.enabled = false;
            }

            _canvas.gameObject.SetActive(true);
            _created = true;
        }

        /// <summary>Resolves the routing of one whole frame and applies every layer in it: a
        /// multiply layer is always routed pre-tonemap, an additive / lerp / monochrome layer is
        /// routed pre-tonemap only when it is authored *before* a multiply layer (the whole stack
        /// is then promoted so the authored order survives), and the canvas takes every other
        /// case. A mode without visible power disables its layer instead of drawing a transparent
        /// quad.</summary>
        public void ApplyFrame(PostFilmColorState[] states)
        {
            if (states == null || states.Length < LayerCount)
            {
                HideAll();
                return;
            }

            int firstMultiply = LayerCount;
            for (int layer = 0; layer < LayerCount; layer++)
            {
                PostFilmColorState state = states[layer];
                _resolved[layer] = state.mode != PostFilmMode.None
                    && ResolvePower(state) > MinVisiblePower;

                if (_resolved[layer] && IsMultiply(state.mode) && firstMultiply == LayerCount)
                    firstMultiply = layer;
            }

            bool compositor = LivePostFilmColorDiagnostics.Ready && firstMultiply < LayerCount;
            bool promoted = false;
            if (compositor)
            {
                for (int layer = 0; layer < firstMultiply; layer++)
                {
                    if (_resolved[layer] && !IsMultiply(states[layer].mode))
                    {
                        promoted = true;
                        break;
                    }
                }
            }

            bool anyPreTonemap = false;
            bool anyCanvas = false;
            for (int layer = 0; layer < LayerCount; layer++)
            {
                if (!_resolved[layer])
                {
                    Hide(layer);
                    continue;
                }

                if (compositor && (IsMultiply(states[layer].mode) || promoted))
                {
                    PublishHdrLayer(layer, states[layer]);
                    anyPreTonemap = true;
                }
                else
                {
                    ApplyCanvasLayer(layer, states[layer]);
                    anyCanvas = true;
                }
            }

            if (!anyPreTonemap)
                _frameSpace = anyCanvas ? "ldr" : "none";
            else
                _frameSpace = anyCanvas ? "mixed" : LivePostFilmColorDiagnostics.Space;
        }

        /// <summary>Applies one layer on the screen-space canvas quad (the LDR path).</summary>
        private void ApplyCanvasLayer(int layer, in PostFilmColorState state)
        {
            float power = ResolvePower(state);

            if (!_created)
                return;

            Material material = _materials[layer];
            RawImage image = _images[layer];
            if (material == null || image == null)
                return;

            Color color0 = ResolveTint(state.mode, state.color0);
            Color color1 = ResolveTint(state.mode, state.color1);
            Color color2 = ResolveTint(state.mode, state.color2);
            Color color3 = ResolveTint(state.mode, state.color3);

            material.SetFloat(ModeId, (int)state.mode);
            material.SetFloat(ColorTypeId, (int)state.colorType);
            material.SetFloat(PowerId, power);
            material.SetColor(Color0Id, color0);
            material.SetColor(Color1Id, color1);
            material.SetColor(Color2Id, color2);
            material.SetColor(Color3Id, color3);

            Vector2 center = new Vector2(0.5f, 0.5f) + state.offsetParam * OffsetToCenterScale;
            material.SetVector(VignetteCenterId, new Vector4(center.x, center.y, 0f, 0f));
            material.SetFloat(VignetteRadiusId, Mathf.Max(state.optionParam.x, 0f));
            material.SetFloat(VignetteFeatherId, Mathf.Max(state.optionParam.y, MinVisiblePower));
            material.SetFloat(VignetteAspectId, ResolveAspect());
            material.SetVector(VignetteRollId, new Vector4(Mathf.Sin(state.rollAngle), Mathf.Cos(state.rollAngle), 0f, 0f));
            material.SetVector(VignetteScaleId, new Vector4(
                Mathf.Max(Mathf.Abs(state.filmScale.x), MinFilmScale),
                Mathf.Max(Mathf.Abs(state.filmScale.y), MinFilmScale),
                0f,
                0f));

            ApplyBlendMode(material, state.mode);

            _hdrVisible[layer] = false;
            _applied[layer] = state;
            _appliedPower[layer] = power;
            _visible[layer] = true;
            MeasureMask(layer, state);
            if (!image.enabled)
                image.enabled = true;
        }

        /// <summary>Publishes one layer to the pre-tonemap compositor: the authored key values are
        /// converted to the linear space of the HDR buffer, the power is scaled by the family
        /// weight and the canvas quad of the layer is switched off so the layer is composited
        /// exactly once.</summary>
        private void PublishHdrLayer(int layer, in PostFilmColorState state)
        {
            float aspect = ResolveAspect();
            Vector2 center = new Vector2(0.5f, 0.5f) + state.offsetParam * OffsetToCenterScale;
            Vector2 scale = new Vector2(
                Mathf.Max(Mathf.Abs(state.filmScale.x), MinFilmScale),
                Mathf.Max(Mathf.Abs(state.filmScale.y), MinFilmScale));
            float cornerDistance = ResolveCornerDistance(center, scale, aspect, state.rollAngle);

            _hdrValues[layer] = new LivePostFilmLayerValues
            {
                Mode = state.mode,
                ColorType = state.colorType,
                Power = ResolveHdrPower(state),
                Color0 = ToLinearTint(state.color0),
                Color1 = ToLinearTint(state.color1),
                Color2 = ToLinearTint(state.color2),
                Color3 = ToLinearTint(state.color3),
                Center = center,
                Radius = Mathf.Max(state.optionParam.x, 0f),
                Feather = Mathf.Max(state.optionParam.y, MinVisiblePower),
                Aspect = aspect,
                RollSin = Mathf.Sin(state.rollAngle),
                RollCos = Mathf.Cos(state.rollAngle),
                Scale = scale,
                CornerDistance = cornerDistance,
                DepthPower = state.depthPower,
                DepthClip = state.depthClip,
                BlendMode = (int)state.colorBlend,
                BlendFactor = Mathf.Clamp01(state.colorBlendFactor)
            };

            _hdrVisible[layer] = true;
            _applied[layer] = state;
            _appliedPower[layer] = ResolveHdrPower(state);
            _visible[layer] = true;
            MeasureMask(layer, state);
            MeasureDepth(layer, state, center, scale, aspect, cornerDistance);

            RawImage image = _images[layer];
            if (image != null && image.enabled)
                image.enabled = false;
        }

        /// <summary>Hides one layer.</summary>
        public void Hide(int layer)
        {
            if (layer < 0 || layer >= LayerCount)
                return;

            _visible[layer] = false;
            _hdrVisible[layer] = false;
            _appliedPower[layer] = 0f;
            _maskedFraction[layer] = 0f;
            _depthFraction[layer] = 0f;

            RawImage image = _images[layer];
            if (image != null && image.enabled)
                image.enabled = false;
        }

        /// <summary>Hides every layer; used on seek resets, overlay disable and song exit.</summary>
        public void HideAll()
        {
            for (int i = 0; i < LayerCount; i++)
                Hide(i);

            _frameSpace = "none";
        }

        /// <summary>Destroys the canvas and its materials.</summary>
        public void Dispose()
        {
            for (int i = 0; i < LayerCount; i++)
            {
                if (_materials[i] != null)
                {
                    Object.Destroy(_materials[i]);
                    _materials[i] = null;
                }

                _images[i] = null;
                _visible[i] = false;
                _hdrVisible[i] = false;
                _appliedPower[i] = 0f;
            }

            if (_canvas != null)
            {
                Object.Destroy(_canvas.gameObject);
                _canvas = null;
            }

            _created = false;
        }

        /// <summary>Clamps the authored power to the LDR ceiling of the overlay and applies the
        /// measured display gain of the layer family. Only reached by the canvas path: a multiply
        /// layer that the pre-tonemap compositor handles is weighted in linear light instead.</summary>
        private static float ResolvePower(in PostFilmColorState state)
        {
            float power = Mathf.Clamp(state.power, 0f, MaxPower);
            if (state.mode == PostFilmMode.Add || state.mode == PostFilmMode.VignetteAdd)
                return power * AdditiveDisplayGain;

            if (IsMultiply(state.mode))
                return power * MultiplyDisplayGain;

            return power;
        }

        /// <summary>The multiply modes whose authored power is a linear darkening weight.</summary>
        private static bool IsMultiply(PostFilmMode mode)
        {
            return mode == PostFilmMode.Mul || mode == PostFilmMode.VignetteMul;
        }

        /// <summary>Weight the pre-tonemap compositor applies: the multiply family keeps
        /// <see cref="LivePostFilmColorDiagnostics.MultiplyGain"/>, a promoted additive layer keeps
        /// the display gain as a linear weight, and the lerp / monochrome families use the authored
        /// power as-is.</summary>
        private static float ResolveHdrPower(in PostFilmColorState state)
        {
            float power = Mathf.Clamp(state.power, 0f, MaxPower);
            if (IsMultiply(state.mode))
                return power * LivePostFilmColorDiagnostics.MultiplyGain;

            if (state.mode == PostFilmMode.Add || state.mode == PostFilmMode.VignetteAdd)
                return power * AdditiveLinearGain;

            return power;
        }

        /// <summary>
        /// Mask-space distance from the authored mask centre to the farthest frame corner: the
        /// point where the continued falloff reaches its full tail. It mirrors the distance the
        /// shader computes (offset, roll, per-axis film scale, aspect).
        /// </summary>
        private static float ResolveCornerDistance(
            Vector2 center, Vector2 scale, float aspect, float rollAngle)
        {
            float rollSin = Mathf.Sin(rollAngle);
            float rollCos = Mathf.Cos(rollAngle);
            float farthest = 0f;
            for (int corner = 0; corner < 4; corner++)
            {
                Vector2 offset = new Vector2(
                    (corner & 1) - center.x,
                    ((corner >> 1) & 1) - center.y);
                Vector2 rotated = new Vector2(
                    offset.x * rollCos - offset.y * rollSin,
                    offset.x * rollSin + offset.y * rollCos);
                float x = rotated.x / scale.x * aspect;
                float y = rotated.y / scale.y;
                farthest = Mathf.Max(farthest, Mathf.Sqrt(x * x + y * y));
            }

            return Mathf.Max(farthest, MinFilmScale);
        }

        /// <summary>Share of the frame the layer covers with full mask alpha (diagnostics).</summary>
        private void MeasureMask(int layer, in PostFilmColorState state)
        {
            float aspect = ResolveAspect();
            Vector2 center = new Vector2(0.5f, 0.5f) + state.offsetParam * OffsetToCenterScale;
            Vector2 scale = new Vector2(
                Mathf.Max(Mathf.Abs(state.filmScale.x), MinFilmScale),
                Mathf.Max(Mathf.Abs(state.filmScale.y), MinFilmScale));
            float cornerDistance = ResolveCornerDistance(center, scale, aspect, state.rollAngle);

            int full = 0;
            for (int row = 0; row < MaskSampleRows; row++)
            {
                float v = (row + 0.5f) / MaskSampleRows;
                for (int column = 0; column < MaskSampleColumns; column++)
                {
                    float u = (column + 0.5f) / MaskSampleColumns;
                    float ring = MaskRingAt(
                        u, v, center, scale, aspect, state.rollAngle, state.optionParam);
                    if (ring >= MaskFullAlphaThreshold)
                        full++;
                }
            }

            _maskedFraction[layer] = (float)full / (MaskSampleColumns * MaskSampleRows);
        }

        /// <summary>
        /// Share of the frame the authored depth pair removes from the layer (diagnostics). The
        /// term is inactive for every key the 7-song audit covers, which is why the reported value
        /// is 0 there; the probe grid lets the same number stay honest on a song that authors one.
        /// </summary>
        private void MeasureDepth(
            int layer, in PostFilmColorState state,
            Vector2 center, Vector2 scale, float aspect, float cornerDistance)
        {
            _depthFraction[layer] = 0f;

            float strength = Mathf.Clamp01(state.depthPower);
            if (strength <= 0f || state.depthClip <= 0f || state.depthClip > 1f)
                return;

            float[] depth = LivePostFilmColorDiagnostics.DepthGrid;
            if (depth == null || depth.Length != LivePostFilmColorDiagnostics.DepthGridColumns
                * LivePostFilmColorDiagnostics.DepthGridRows)
                return;

            int columns = LivePostFilmColorDiagnostics.DepthGridColumns;
            int rows = LivePostFilmColorDiagnostics.DepthGridRows;
            int attenuated = 0;
            for (int row = 0; row < rows; row++)
            {
                float v = (row + 0.5f) / rows;
                for (int column = 0; column < columns; column++)
                {
                    float u = (column + 0.5f) / columns;
                    float alpha = MaskAlphaAt(
                        u, v, center, scale, aspect, state.rollAngle,
                        state.optionParam, cornerDistance);
                    if (alpha <= MaskMinAlpha)
                        continue;

                    float sceneDepth = depth[row * columns + column];
                    float band = Mathf.Clamp01((sceneDepth - state.depthClip)
                        / Mathf.Max(1f - state.depthClip, MinFilmScale));
                    float depthMask = Mathf.Lerp(1f, band, strength);
                    if (depthMask < MaskFullAlphaThreshold)
                        attenuated++;
                }
            }

            _depthFraction[layer] = (float)attenuated / (columns * rows);
        }

        /// <summary>Mask alpha of one screen position, mirroring the shader's mask formula: the
        /// authored ring, then the continued ramp whose corner value equals the retired plateau.</summary>
        private static float MaskAlphaAt(
            float u, float v, Vector2 center, Vector2 scale, float aspect, float rollAngle,
            Vector4 optionParam, float cornerDistance)
        {
            float ring = MaskRingAt(u, v, center, scale, aspect, rollAngle, optionParam);
            float radius = Mathf.Max(optionParam.x, 0f);
            float feather = Mathf.Max(optionParam.y, MinFilmScale);
            if (radius <= 0f && optionParam.y <= 0f)
                return 1f;

            float edge = radius + feather;
            float span = Mathf.Max(cornerDistance - edge, MinFilmScale);
            float outer = Mathf.Clamp01((MaskDistanceAt(u, v, center, scale, aspect, rollAngle) - edge) / span);
            float gain = LivePostFilmColorDiagnostics.MaskTailGain;
            return Mathf.Clamp01(ring * (1f + gain * outer) / (1f + gain));
        }

        /// <summary>Authored ring of the mask: 0 inside the spot, 1 at the end of the authored
        /// feather. It is also the region the diagnostics report as fully covered.</summary>
        private static float MaskRingAt(
            float u, float v, Vector2 center, Vector2 scale, float aspect, float rollAngle,
            Vector4 optionParam)
        {
            float radius = Mathf.Max(optionParam.x, 0f);
            float feather = Mathf.Max(optionParam.y, MinFilmScale);
            if (radius <= 0f && optionParam.y <= 0f)
                return 1f;

            float distance = MaskDistanceAt(u, v, center, scale, aspect, rollAngle);
            return Smoothstep(radius, radius + feather, distance);
        }

        /// <summary>Mask-space distance of one screen position.</summary>
        private static float MaskDistanceAt(
            float u, float v, Vector2 center, Vector2 scale, float aspect, float rollAngle)
        {
            float offsetX = u - center.x;
            float offsetY = v - center.y;
            float rollSin = Mathf.Sin(rollAngle);
            float rollCos = Mathf.Cos(rollAngle);
            float rotatedX = offsetX * rollCos - offsetY * rollSin;
            float rotatedY = offsetX * rollSin + offsetY * rollCos;
            float x = rotatedX / scale.x * aspect;
            float y = rotatedY / scale.y;
            return Mathf.Sqrt(x * x + y * y);
        }

        private static float Smoothstep(float edge0, float edge1, float value)
        {
            if (edge1 <= edge0)
                return value >= edge1 ? 1f : 0f;

            float t = Mathf.Clamp01((value - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }

        /// <summary>Authored colour converted to the linear space of the HDR buffer; alpha is
        /// carried unchanged.</summary>
        private static Vector4 ToLinearTint(Color color)
        {
            Color linear = color.linear;
            return new Vector4(linear.r, linear.g, linear.b, color.a);
        }

        /// <summary>Monochrome keys carry a colour that the official pass flattens to luminance
        /// before lerping; every other mode keeps the authored colour.</summary>
        private static Color ResolveTint(PostFilmMode mode, Color color)
        {
            if (mode != PostFilmMode.Monochrome)
                return color;

            float luminance = color.grayscale;
            return new Color(luminance, luminance, luminance, color.a);
        }

        /// <summary>Selects the blend factors of the authored mode on the layer material.
        /// <para>The additive family blends with <c>One OneMinusSrcColor</c> (screen) instead of
        /// <c>One One</c>: the canvas composites after the tonemap, so a plain add cannot roll off and
        /// drives a bright frame to a flat white plateau (measured at 29.0 s, where two near-full-frame
        /// authored veils sat on a close-up that already matched the reference: 33.4 % of the frame
        /// clipped to exactly 255, 0.11 % with screen). Screen is the only fixed-function blend that
        /// cannot push a channel past the destination, so it reproduces the highlight rolloff the
        /// game's pre-tonemap sum gets from the tonemap itself. The pre-tonemap path is unaffected: it
        /// already adds in linear light before the tonemap.</para></summary>
        private static void ApplyBlendMode(Material material, PostFilmMode mode)
        {
            switch (mode)
            {
                case PostFilmMode.Add:
                case PostFilmMode.VignetteAdd:
                    material.SetFloat(SrcBlendId, (float)BlendMode.One);
                    material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcColor);
                    break;

                case PostFilmMode.Mul:
                case PostFilmMode.VignetteMul:
                    material.SetFloat(SrcBlendId, (float)BlendMode.Zero);
                    material.SetFloat(DstBlendId, (float)BlendMode.SrcColor);
                    break;

                default:
                    material.SetFloat(SrcBlendId, (float)BlendMode.SrcAlpha);
                    material.SetFloat(DstBlendId, (float)BlendMode.OneMinusSrcAlpha);
                    break;
            }
        }

        private static float ResolveAspect()
        {
            int height = Mathf.Max(Screen.height, 1);
            return (float)Screen.width / height;
        }
    }
}
