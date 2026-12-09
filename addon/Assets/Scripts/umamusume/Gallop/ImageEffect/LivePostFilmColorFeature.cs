using System;
using System.Globalization;
using System.Reflection;
using Gallop.Live;
using Gallop.Live.Cutt;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Gallop.ImageEffect
{
    /// <summary>
    /// Resolved payload of one authored multiply post-film layer (<c>Mul</c> / <c>VignetteMul</c>)
    /// at the current frame: the authored key values already interpolated, clamped and converted to
    /// the linear space of the HDR camera colour buffer. Published by
    /// <see cref="Gallop.Live.PostFilmColorLayers"/>; this pass never re-evaluates the cutt keys.
    /// </summary>
    public struct LivePostFilmLayerValues
    {
        public PostFilmMode Mode;
        public PostColorType ColorType;

        /// <summary>
        /// Authored <c>filmPower</c> clamped to 0..1 and scaled by
        /// <see cref="LivePostFilmColorDiagnostics.MultiplyGain"/>, i.e. the weight this pass
        /// applies. It is a linear-light weight, not the retired display-space gain.
        /// </summary>
        public float Power;

        /// <summary>Linear tint, alpha included in <c>w</c>.</summary>
        public Vector4 Color0;
        public Vector4 Color1;
        public Vector4 Color2;
        public Vector4 Color3;

        /// <summary>Mask centre in screen uv (0..1, bottom-left origin).</summary>
        public Vector2 Center;
        public float Radius;
        public float Feather;
        public float Aspect;
        public float RollSin;
        public float RollCos;
        public Vector2 Scale;

        /// <summary>Mask-space distance from the authored centre to the farthest frame corner, i.e.
        /// where the continued mask falloff reaches its full tail.</summary>
        public float CornerDistance;

        /// <summary>Authored <c>depthPower</c> and <c>DepthClip</c>; a clip above 1 is the
        /// authored "no clipping" sentinel.</summary>
        public float DepthPower;
        public float DepthClip;

        /// <summary>Authored <c>colorBlend</c> (0 = None, which keeps <see cref="Mode"/>
        /// authoritative) and its <c>colorBlendFactor</c>.</summary>
        public int BlendMode;
        public float BlendFactor;
    }

    /// <summary>
    /// Renderer feature that composites the authored multiply post-film layers into the HDR scene
    /// colour before the tonemap, in authored order.
    ///
    /// The multiply family is the one family whose authored value is a linear darkening weight, so
    /// compositing it on the already tonemapped screen-space canvas (the retired behaviour) turned
    /// a shaped vignette into a flat veil. The additive / lerp / monochrome families keep that
    /// canvas and its fitted display gain — their authored power is not a linear weight, and a
    /// single HDR gain cannot serve both the 0.02 the 4 s keys need and the ≥ 0.15 the 15 / 17 /
    /// 59 / 113 / 115 s keys need (measured in the v6 session).
    ///
    /// The feature installs itself into the active URP renderer at runtime and is inert for every
    /// non-live camera (monitor cameras and MultiCamera bank cameras).
    /// </summary>
    public class LivePostFilmColorFeature : ScriptableRendererFeature
    {
        /// <summary>Resources path of the multiply-family full-screen shader.</summary>
        private const string ShaderResourcePath = "Materials/LivePostFilmColor";

        /// <summary>Runtime settings; the pass event can be changed without touching the code.</summary>
        [Serializable]
        public class Settings
        {
            public RenderPassEvent passEvent = RenderPassEvent.BeforeRenderingPostProcessing;
        }

        public Settings settings = new Settings();

        private LivePostFilmColorPass _pass;
        private Material _material;

        /// <summary>Builds the material and the pass. Called again on every renderer rebuild.</summary>
        public override void Create()
        {
            if (_material == null)
            {
                Shader shader = Resources.Load<Shader>(ShaderResourcePath);
                if (shader != null && shader.isSupported)
                {
                    _material = new Material(shader)
                    {
                        hideFlags = HideFlags.HideAndDontSave
                    };

                    LivePostFilmColorDiagnostics.ShaderName = shader.name;
                    LivePostFilmColorDiagnostics.Ready = true;
                }
                else
                {
                    LivePostFilmColorDiagnostics.ShaderName = "none";
                    LivePostFilmColorDiagnostics.Ready = false;
                    Debug.LogWarning("[LivePostFilmColorFeature] shader '" + ShaderResourcePath
                        + "' is missing or unsupported; the multiply post-film layers fall back to the LDR canvas.");
                }
            }

            if (_pass == null)
            {
                _pass = new LivePostFilmColorPass();
            }

            _pass.renderPassEvent = settings.passEvent;
            _pass.material = _material;
            LivePostFilmColorDiagnostics.PassEvent = settings.passEvent.ToString();
        }

        /// <summary>Enqueues the multiply pass only for the live camera while the bridge switch is
        /// ON and at least one authored multiply layer is visible. While the switch is OFF the pass
        /// is never enqueued and its scratch targets are released, so the effect costs no pass and
        /// no VRAM.</summary>
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (_material == null || _pass == null)
                return;

            if (!UmaYuLiveBootstrap.PostFilmColorEnabled)
            {
                _pass.ReleaseRuntimeTargets();
                LivePostFilmColorDiagnostics.AppliedLayers = 0;
                return;
            }

            // The monitor cameras and the MultiCamera banks must never receive the layers; the
            // diffusion feature owns that single live-camera predicate.
            if (!LiveBloomDiffusionPass.IsLiveCamera(renderingData.cameraData))
                return;

            PostFilmOverlayDriver driver = PostFilmOverlayDriver.Instance;
            if (driver == null || !driver.ColorLayers.HasVisibleHdrLayer)
                return;

            renderer.EnqueuePass(_pass);
        }

        protected override void Dispose(bool disposing)
        {
            if (_pass != null)
            {
                _pass.Dispose();
                _pass = null;
            }

            if (_material != null)
            {
                CoreUtils.Destroy(_material);
                _material = null;
            }

            LivePostFilmColorDiagnostics.Ready = false;
        }
    }

    /// <summary>
    /// Read-only state of the pre-tonemap multiply compositor, reported through
    /// <c>dump_state.post_film</c> so a capture can prove which colour space each layer took and
    /// which weight the shipped build applied.
    /// </summary>
    public static class LivePostFilmColorDiagnostics
    {
        /// <summary>Colour space the multiply layers are composited in. Fixed: the pass runs on the
        /// HDR camera colour buffer, before the tonemap.</summary>
        public const string Space = "hdr";

        /// <summary>Default linear weight of the authored multiply power (see <see cref="MultiplyGain"/>).</summary>
        private const float DefaultMultiplyGain = 0.5f;

        /// <summary>Default tail gain of the continued mask falloff (see <see cref="MaskTailGain"/>).</summary>
        private const float DefaultMaskTailGain = 0.35f;

        /// <summary>Environment lever used to re-fit <see cref="MultiplyGain"/> on one build.</summary>
        private const string MultiplyGainEnv = "UMAYU_POSTFILM_MUL_GAIN";

        /// <summary>Environment lever used to re-fit <see cref="MaskTailGain"/>; 0 restores the
        /// retired plateau mask, so one build can A/B the falloff.</summary>
        private const string MaskTailGainEnv = "UMAYU_POSTFILM_MASK_TAIL";

        /// <summary>Width of the depth probe grid the CPU reports fractions on.</summary>
        public const int DepthGridColumns = 64;

        /// <summary>Height of the depth probe grid the CPU reports fractions on.</summary>
        public const int DepthGridRows = 36;

        /// <summary>True when the shader resolved and the feature is installed.</summary>
        public static bool Ready;

        /// <summary>Shader name bound to the compositor material, or "none".</summary>
        public static string ShaderName = "none";

        /// <summary>Render pass event the compositor runs at.</summary>
        public static string PassEvent = "none";

        /// <summary>Position of the compositor pass relative to the bloom diffusion pass.</summary>
        public static string PassOrder = "none";

        /// <summary>Layers the compositor applied on the last executed frame.</summary>
        public static int AppliedLayers;

        /// <summary>
        /// Linear weight of the authored multiply power. It keeps the numeric value the retired
        /// canvas path used (<c>MultiplyDisplayGain</c>), so a layer darkens by the same authored
        /// amount on both paths — only its colour space and its placement change, which is the
        /// whole point of the phase. Measured on the built player over the 52 Song 1181
        /// checkpoints (mean |Δframe| against the reference): 0.75 -> 67.89, 0.5 -> 67.06, and the
        /// pre-plan build 69.38. The two goals pull apart — a heavier weight darkens 31.6 s towards
        /// the reference but crushes the multiply windows 113 / 115 s (mean level 69.4 against
        /// 126.8 pre-plan and 132.5 reference), and the frames read as an artificial spotlight. The
        /// fit range explored was 0.4-1.0; 1.0 blacks out every full-mask region.
        /// <see cref="MultiplyGainEnv"/> overrides it for a re-fit on a single build.
        /// </summary>
        public static float MultiplyGain = ResolveMultiplyGain();

        /// <summary>
        /// Gain of the continued mask falloff: past the authored ring (`radius + feather`) the mask
        /// weight keeps rising towards the farthest frame corner by up to this fraction, so a layer
        /// shapes the whole frame instead of holding a constant plateau. The retired mask saturated
        /// at 1 at the end of the ring, which is what read as a pasted disc edge — the measured
        /// live/off ratio was flat to three decimals over the outer 45 % of the radius. 0 restores
        /// that plateau (the A/B lever); 1 doubles the weight at the corner. The shipped value
        /// keeps the product below 1 for every authored power in the 7-song audit, so the ramp is
        /// never clamped back into a plateau.
        /// <see cref="MaskTailGainEnv"/> overrides it for a re-fit on a single build.
        /// </summary>
        public static float MaskTailGain = ResolveMaskTailGain();

        /// <summary>Normalised linear depth of the scene under the last depth probe, row-major from
        /// the bottom-left texel, or null while no probe has completed.</summary>
        public static float[] DepthGrid;

        private static float ResolveMultiplyGain()
        {
            return ResolveGain(MultiplyGainEnv, DefaultMultiplyGain);
        }

        private static float ResolveMaskTailGain()
        {
            return ResolveGain(MaskTailGainEnv, DefaultMaskTailGain);
        }

        private static float ResolveGain(string variable, float fallback)
        {
            string raw = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrEmpty(raw)
                && float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float value))
                return Mathf.Clamp(value, 0f, 2f);

            return fallback;
        }
    }

    /// <summary>
    /// Full-screen pass that stacks every visible authored multiply layer over the camera colour
    /// target. The intermediate results ping-pong between two camera-sized HDR targets so no draw
    /// reads the target it writes, and the result is copied back onto the camera colour once.
    /// </summary>
    internal sealed class LivePostFilmColorPass : ScriptableRenderPass
    {
        private const int LayerPass = 0;
        private const int DepthProbePass = 1;

        /// <summary>Frames between two depth probes: the reported statistic tracks the frame, not
        /// every frame, and each probe costs one small readback.</summary>
        private const int DepthProbeIntervalFrames = 30;

        private static readonly int Color0Id = Shader.PropertyToID("_LivePostFilmColor0");
        private static readonly int Color1Id = Shader.PropertyToID("_LivePostFilmColor1");
        private static readonly int Color2Id = Shader.PropertyToID("_LivePostFilmColor2");
        private static readonly int Color3Id = Shader.PropertyToID("_LivePostFilmColor3");
        private static readonly int ColorTypeId = Shader.PropertyToID("_LivePostFilmColorType");
        private static readonly int ModeId = Shader.PropertyToID("_LivePostFilmMode");
        private static readonly int PowerId = Shader.PropertyToID("_LivePostFilmPower");
        private static readonly int CenterId = Shader.PropertyToID("_LivePostFilmCenter");
        private static readonly int RadiusId = Shader.PropertyToID("_LivePostFilmRadius");
        private static readonly int FeatherId = Shader.PropertyToID("_LivePostFilmFeather");
        private static readonly int AspectId = Shader.PropertyToID("_LivePostFilmAspect");
        private static readonly int RollId = Shader.PropertyToID("_LivePostFilmRoll");
        private static readonly int ScaleId = Shader.PropertyToID("_LivePostFilmScale");
        private static readonly int CornerDistanceId = Shader.PropertyToID("_LivePostFilmCornerDistance");
        private static readonly int MaskTailGainId = Shader.PropertyToID("_LivePostFilmMaskTailGain");
        private static readonly int DepthPowerId = Shader.PropertyToID("_LivePostFilmDepthPower");
        private static readonly int DepthClipId = Shader.PropertyToID("_LivePostFilmDepthClip");
        private static readonly int BlendModeId = Shader.PropertyToID("_LivePostFilmBlendMode");
        private static readonly int BlendFactorId = Shader.PropertyToID("_LivePostFilmBlendFactor");

        private readonly LivePostFilmLayerValues[] _pending =
            new LivePostFilmLayerValues[PostFilmColorLayers.LayerCount];

        public Material material;

        private RTHandle _targetA;
        private RTHandle _targetB;
        private RTHandle _depthProbe;
        private int _cameraWidth;
        private int _cameraHeight;
        private GraphicsFormat _format;
        private bool _targetWarningLogged;
        private int _nextProbeFrame;
        private bool _probeInFlight;

        /// <summary>Declares the camera colour and the camera depth as inputs of this pass.</summary>
        public override void Configure(CommandBuffer cmd, RenderTextureDescriptor cameraTextureDescriptor)
        {
            ConfigureInput(ScriptableRenderPassInput.Color | ScriptableRenderPassInput.Depth);
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (material == null)
                return;

            int layerCount = CollectLayers();
            if (layerCount == 0)
            {
                LivePostFilmColorDiagnostics.AppliedLayers = 0;
                return;
            }

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            int cameraWidth = Mathf.Max(2, descriptor.width);
            int cameraHeight = Mathf.Max(2, descriptor.height);
            if (!EnsureTargets(cameraWidth, cameraHeight, descriptor.graphicsFormat))
                return;

            CommandBuffer cmd = CommandBufferPool.Get("LivePostFilmColor");
            RTHandle source = renderingData.cameraData.renderer.cameraColorTargetHandle;

            RTHandle read = source;
            bool writeToA = true;
            for (int i = 0; i < layerCount; i++)
            {
                RTHandle write = writeToA ? _targetA : _targetB;
                RecordLayer(cmd, _pending[i]);
                Blitter.BlitCameraTexture(cmd, read, write, material, LayerPass);

                read = write;
                writeToA = !writeToA;
            }

            Blitter.BlitCameraTexture(cmd, read, source);
            bool probing = RecordDepthProbe(cmd, read, layerCount);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            if (probing)
                RequestDepthReadback();

            LivePostFilmColorDiagnostics.AppliedLayers = layerCount;
        }

        /// <summary>Releases both camera-sized scratch targets and the depth probe target. Idempotent:
        /// safe to call on every frame while the compositor is switched off.</summary>
        public void Dispose()
        {
            ReleaseRuntimeTargets();
        }

        /// <summary>
        /// Copies the visible multiply layers of the current frame in authored order into the fixed
        /// pending buffer and returns how many were collected.
        /// </summary>
        private int CollectLayers()
        {
            PostFilmOverlayDriver driver = PostFilmOverlayDriver.Instance;
            if (driver == null)
                return 0;

            PostFilmColorLayers layers = driver.ColorLayers;
            int count = 0;
            for (int layer = 0; layer < PostFilmColorLayers.LayerCount; layer++)
            {
                if (!layers.TryGetHdrLayer(layer, out LivePostFilmLayerValues values))
                    continue;

                _pending[count] = values;
                count++;
            }

            return count;
        }

        /// <summary>Records one layer payload right before the draw that consumes it.</summary>
        private static void RecordLayer(CommandBuffer cmd, in LivePostFilmLayerValues values)
        {
            cmd.SetGlobalVector(Color0Id, values.Color0);
            cmd.SetGlobalVector(Color1Id, values.Color1);
            cmd.SetGlobalVector(Color2Id, values.Color2);
            cmd.SetGlobalVector(Color3Id, values.Color3);
            cmd.SetGlobalFloat(ColorTypeId, (float)(int)values.ColorType);
            cmd.SetGlobalFloat(PowerId, values.Power);
            cmd.SetGlobalVector(CenterId, new Vector4(values.Center.x, values.Center.y, 0f, 0f));
            cmd.SetGlobalFloat(RadiusId, values.Radius);
            cmd.SetGlobalFloat(FeatherId, values.Feather);
            cmd.SetGlobalFloat(AspectId, values.Aspect);
            cmd.SetGlobalVector(RollId, new Vector4(values.RollSin, values.RollCos, 0f, 0f));
            cmd.SetGlobalVector(ScaleId, new Vector4(values.Scale.x, values.Scale.y, 0f, 0f));
            cmd.SetGlobalFloat(CornerDistanceId, values.CornerDistance);
            cmd.SetGlobalFloat(MaskTailGainId, LivePostFilmColorDiagnostics.MaskTailGain);
            cmd.SetGlobalFloat(DepthPowerId, values.DepthPower);
            cmd.SetGlobalFloat(DepthClipId, values.DepthClip);
            cmd.SetGlobalFloat(BlendModeId, values.BlendMode);
            cmd.SetGlobalFloat(BlendFactorId, values.BlendFactor);
        }

        /// <summary>
        /// Records the depth probe when at least one pending layer authors an active depth pair and
        /// no probe is in flight. Returns true when a probe was recorded, so the caller requests
        /// its readback after the commands ran.
        /// </summary>
        private bool RecordDepthProbe(CommandBuffer cmd, RTHandle source, int layerCount)
        {
            if (_probeInFlight || Time.frameCount < _nextProbeFrame)
                return false;

            bool active = false;
            for (int i = 0; i < layerCount; i++)
            {
                LivePostFilmLayerValues values = _pending[i];
                if (values.DepthPower > 0f && values.DepthClip > 0f && values.DepthClip <= 1f)
                {
                    active = true;
                    break;
                }
            }

            if (!active)
            {
                LivePostFilmColorDiagnostics.DepthGrid = null;
                return false;
            }

            if (_depthProbe == null)
            {
                _depthProbe = RTHandles.Alloc(
                    LivePostFilmColorDiagnostics.DepthGridColumns,
                    LivePostFilmColorDiagnostics.DepthGridRows,
                    colorFormat: GraphicsFormat.R32_SFloat,
                    filterMode: FilterMode.Point,
                    wrapMode: TextureWrapMode.Clamp,
                    name: "LivePostFilmDepthProbe");
            }

            Blitter.BlitCameraTexture(cmd, source, _depthProbe, material, DepthProbePass);
            _nextProbeFrame = Time.frameCount + DepthProbeIntervalFrames;
            _probeInFlight = true;
            return true;
        }

        /// <summary>Reads the recorded probe back asynchronously; the grid lands on the diagnostics
        /// once the GPU finishes, and a failed request leaves it unset.</summary>
        private void RequestDepthReadback()
        {
            RenderTexture target = _depthProbe != null ? _depthProbe.rt : null;
            if (target == null)
            {
                _probeInFlight = false;
                return;
            }

            AsyncGPUReadback.Request(target, 0, TextureFormat.RFloat, request =>
            {
                _probeInFlight = false;
                if (request.hasError)
                    return;

                float[] samples = request.GetData<float>().ToArray();
                if (samples.Length == LivePostFilmColorDiagnostics.DepthGridColumns
                    * LivePostFilmColorDiagnostics.DepthGridRows)
                    LivePostFilmColorDiagnostics.DepthGrid = samples;
            });
        }

        /// <summary>
        /// Allocates the two camera-sized scratch targets, reusing them while the camera size and
        /// colour format stay the same. Returns false when they are unavailable so the caller can
        /// skip the pass instead of writing the frame through a wrong-sized target.
        /// </summary>
        private bool EnsureTargets(int cameraWidth, int cameraHeight, GraphicsFormat format)
        {
            if (_targetA != null && cameraWidth == _cameraWidth && cameraHeight == _cameraHeight
                && format == _format)
                return true;

            ReleaseRuntimeTargets();
            _cameraWidth = cameraWidth;
            _cameraHeight = cameraHeight;
            _format = format;

            try
            {
                _targetA = RTHandles.Alloc(cameraWidth, cameraHeight, colorFormat: format,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LivePostFilmColorA");
                _targetB = RTHandles.Alloc(cameraWidth, cameraHeight, colorFormat: format,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LivePostFilmColorB");
            }
            catch (Exception)
            {
                if (!_targetWarningLogged)
                {
                    _targetWarningLogged = true;
                    Debug.LogWarning("LivePostFilmColor: the scratch colour targets could not be "
                        + "allocated; the multiply post-film layers are skipped.");
                }

                ReleaseRuntimeTargets();
                return false;
            }

            return true;
        }

        /// <summary>Releases the two camera-sized scratch targets and the depth probe target, so a
        /// switched-off compositor holds no VRAM and a resized camera reallocates cleanly.</summary>
        public void ReleaseRuntimeTargets()
        {
            if (_targetA != null)
            {
                RTHandles.Release(_targetA);
                _targetA = null;
            }

            if (_targetB != null)
            {
                RTHandles.Release(_targetB);
                _targetB = null;
            }

            if (_depthProbe != null)
            {
                RTHandles.Release(_depthProbe);
                _depthProbe = null;
            }

            _cameraWidth = 0;
            _cameraHeight = 0;
        }
    }

    /// <summary>
    /// Installs <see cref="LivePostFilmColorFeature"/> into the renderer of the active URP asset at
    /// runtime, right next to the bloom diffusion feature, so the live-only feature needs no
    /// authored renderer asset. The insertion index decides whether the multiply layers feed the
    /// diffusion input or land on top of it; <see cref="InstallBeforeBloomDiffusion"/> records the
    /// measured choice.
    /// </summary>
    public sealed class LivePostFilmColorInstaller : MonoBehaviour
    {
        private const float CheckIntervalSeconds = 1f;

        /// <summary>
        /// The compositor is installed before the bloom diffusion pass. Measured on the 14
        /// checkpoint A/B of the v6 session (mean |frame difference| against the reference): before
        /// the diffusion 66.4, after it 67.2, so the authored glow feeds the diffusion input
        /// instead of landing on an already diffused frame.
        /// </summary>
        private const bool InstallBeforeBloomDiffusion = true;

        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private LivePostFilmColorFeature _feature;
        private float _nextCheckAt;

        /// <summary>Creates the host object once per process, without touching any scene.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var host = new GameObject("UmaYuLivePostFilmColor")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(host);
            host.AddComponent<LivePostFilmColorInstaller>();
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextCheckAt)
                return;

            _nextCheckAt = Time.unscaledTime + CheckIntervalSeconds;
            EnsureInstalled();
        }

        /// <summary>
        /// Adds the feature to the active renderer data and keeps it at the decided position
        /// relative to the bloom diffusion feature. The pipeline asset can be replaced at runtime
        /// (region change, MSAA clone) and the two installers bootstrap in an undefined order, so
        /// the position is re-checked once per second.
        /// </summary>
        private void EnsureInstalled()
        {
            if (RendererDataListField == null)
                return;

            var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (urp == null)
                return;

            var dataList = RendererDataListField.GetValue(urp) as ScriptableRendererData[];
            if (dataList == null || dataList.Length == 0)
                return;

            int index = DefaultRendererIndexField != null
                ? (int)DefaultRendererIndexField.GetValue(urp)
                : 0;
            index = Mathf.Clamp(index, 0, dataList.Length - 1);

            ScriptableRendererData rendererData = dataList[index];
            if (rendererData == null)
                return;

            if (_feature == null)
            {
                _feature = ScriptableObject.CreateInstance<LivePostFilmColorFeature>();
                _feature.hideFlags = HideFlags.DontSave;
            }

            LivePostFilmColorDiagnostics.PassOrder = InstallBeforeBloomDiffusion ? "before" : "after";

            int desired = ResolveInsertIndex(rendererData.rendererFeatures, InstallBeforeBloomDiffusion);
            if (rendererData.rendererFeatures.Contains(_feature))
            {
                if (desired < rendererData.rendererFeatures.Count
                    && rendererData.rendererFeatures[desired] == _feature)
                    return;

                rendererData.rendererFeatures.Remove(_feature);
                desired = ResolveInsertIndex(rendererData.rendererFeatures, InstallBeforeBloomDiffusion);
            }

            rendererData.rendererFeatures.Insert(desired, _feature);
            rendererData.SetDirty();

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, 0, 0.0, "postFX",
                "post-film multiply colour installed",
                "renderer=" + rendererData.name + ";index=" + desired
                + ";order=" + LivePostFilmColorDiagnostics.PassOrder);
        }

        /// <summary>
        /// Position of the colour feature in the renderer list: in front of the bloom diffusion
        /// feature when the layers must feed its input, otherwise directly behind it.
        /// </summary>
        private static int ResolveInsertIndex(
            System.Collections.Generic.List<ScriptableRendererFeature> features, bool installBefore)
        {
            int diffusion = -1;
            for (int i = 0; i < features.Count; i++)
            {
                if (features[i] is LiveBloomDiffusionFeature)
                {
                    diffusion = i;
                    break;
                }
            }

            if (diffusion < 0)
                return installBefore ? 0 : features.Count;

            return installBefore ? diffusion : diffusion + 1;
        }
    }
}
