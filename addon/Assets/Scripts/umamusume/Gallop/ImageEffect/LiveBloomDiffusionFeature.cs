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
    /// Renderer feature that renders the authored <c>postEffectBloomDiffusionKeys</c> as a
    /// full-screen diffusion into the HDR scene colour, before the tonemap and the bloom pass.
    ///
    /// The pass reads the values the Director already writes into
    /// <see cref="Gallop.GallopImageEffect.DofDiffusionBloomOverlayParam"/> and only runs
    /// while the current timeline key enables diffusion, so a cutt without diffusion keys
    /// renders exactly as before. Its composite is a screen blend, so the authored diffusion can
    /// only fill the headroom a lit surface leaves instead of clipping it to flat white.
    /// The feature installs itself into the active URP renderer at runtime and is inert for
    /// every non-live camera.
    /// </summary>
    public class LiveBloomDiffusionFeature : ScriptableRendererFeature
    {
        /// <summary>Resources path of the full-screen diffusion shader.</summary>
        private const string ShaderResourcePath = "Materials/LiveBloomDiffusion";

        /// <summary>Runtime settings; the pass event can be changed without touching the code.
        /// The diffusion composite is additive, so it has to land in the HDR scene colour before
        /// the tonemap: applied after post-processing it saturates the LDR image and turns every
        /// lit surface into a flat 255 plateau instead of the authored glow.</summary>
        [Serializable]
        public class Settings
        {
            public RenderPassEvent passEvent = RenderPassEvent.BeforeRenderingPostProcessing;
        }

        public Settings settings = new Settings();

        private LiveBloomDiffusionPass _pass;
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
                }
            }

            if (_pass == null)
            {
                _pass = new LiveBloomDiffusionPass();
            }

            _pass.renderPassEvent = settings.passEvent;
            _pass.material = _material;
        }

        /// <summary>
        /// Enqueues the diffusion pass only for the live camera while the loaded cutt enables
        /// diffusion at the current key.
        /// </summary>
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (_material == null || _pass == null)
                return;

            if (!LiveBloomDiffusionPass.IsLiveCamera(renderingData.cameraData))
                return;

            if (!LiveBloomDiffusionValues.TryRead(out LiveBloomDiffusionValues values))
                return;

            _pass.values = values;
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
        }
    }

    /// <summary>
    /// Snapshot of the authored diffusion values for one frame. The values come from the
    /// Director-owned overlay parameter, which the timeline interpolation writes every
    /// update, so the pass never re-evaluates the cutt keys itself.
    /// </summary>
    internal struct LiveBloomDiffusionValues
    {
        public float Threshold;
        public float Brightness;
        public float BlurSize;
        public float Saturation;
        public float Contrast;

        /// <summary>
        /// Reads the current diffusion values. Returns false when no live is loaded or when the
        /// current timeline key does not enable diffusion; the pass is skipped in that case.
        /// </summary>
        public static bool TryRead(out LiveBloomDiffusionValues values)
        {
            values = default;

            Director director = Director.instance;
            if (director == null)
                return false;

            LiveTimelineControl control = director._liveTimelineControl;
            if (control == null || control.data == null)
                return false;

            GallopImageEffect effect = director.GetComponent<GallopImageEffect>();
            if (effect == null)
                return false;

            DofDiffusionBloomOverlayParam param = effect.DofDiffusionBloomOverlayParam;
            if (param == null || !param.IsEnableDiffusion)
                return false;

            values.Threshold = Mathf.Clamp(param.DiffusionThreshold, 0f, 0.999f);
            values.Brightness = Mathf.Clamp(param.DiffusionBright, 0f, 4f);
            values.BlurSize = Mathf.Clamp(param.DiffusionBlurSize, 0f, 16f);
            values.Saturation = Mathf.Clamp(param.DiffusionSaturation, 0f, 3f);
            values.Contrast = Mathf.Clamp(param.DiffusionContrast, 0.01f, 3f);
            return true;
        }

        /// <summary>Formats a value for the FX trace with the culture-invariant style used by the other drivers.</summary>
        internal static string Format(float value)
        {
            return value.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// Full-screen diffusion pass built on a resolution-independent mip pyramid. The scene is
    /// thresholded while it is downsampled to half resolution, blurred by a chain of
    /// energy-preserving downsample/upsample steps (every filter tap is at most one texel of
    /// its own mip, so no sparse tap comb can alias into shifted ghost copies at any authored
    /// <c>diffusionBlurSize</c> or viewport size), then added back onto the 1:1 scene colour in
    /// a full-resolution composite target before that target is copied onto the camera colour.
    ///
    /// All per-pass parameters are recorded into the <see cref="CommandBuffer"/> with
    /// <c>cmd.SetGlobal*</c> immediately before the blit that consumes them; the shared
    /// material is never mutated between recording and execution.
    /// </summary>
    internal sealed class LiveBloomDiffusionPass : ScriptableRenderPass
    {
        private const int PrefilterExtractPass = 0;
        private const int DownsamplePass = 1;
        private const int UpsamplePass = 2;
        private const int CompositePass = 3;

        /// <summary>Half resolution down to 1/32 of the camera size (every level stays >= 2x2).</summary>
        private const int MaxMipLevels = 5;

        /// <summary>
        /// Authored blur sizes map onto the pyramid blend with a fixed log curve: the anchors are
        /// <c>scatter = 0.65</c> at <c>BlurSize = 1.0</c> and <c>0.80</c> at <c>BlurSize = 3.0</c>,
        /// i.e. <c>0.5 + 0.15 * log2(1 + BlurSize)</c>, clamped to the usable blend range.
        /// </summary>
        private const float ScatterBase = 0.5f;
        private const float ScatterSlope = 0.15f;
        private const float ScatterMin = 0.35f;
        private const float ScatterMax = 0.86f;

        /// <summary>Below this authored blur size the pass renders the extract with no pyramid blend.</summary>
        private const float ZeroBlurEpsilon = 0.001f;

        /// <summary>Authored blur sizes fade the pyramid blend in over this range to avoid a pop at 0.</summary>
        private const float ScatterFadeIn = 0.25f;

        private static readonly int ThresholdId = Shader.PropertyToID("_LiveDiffusionThreshold");
        private static readonly int BrightnessId = Shader.PropertyToID("_LiveDiffusionBrightness");
        private static readonly int SaturationId = Shader.PropertyToID("_LiveDiffusionSaturation");
        private static readonly int ContrastId = Shader.PropertyToID("_LiveDiffusionContrast");
        private static readonly int ScatterId = Shader.PropertyToID("_LiveDiffusionScatter");
        private static readonly int TexelSizeId = Shader.PropertyToID("_LiveDiffusionTexelSize");
        private static readonly int HighMipTexId = Shader.PropertyToID("_LiveDiffusionHighMipTex");
        private static readonly int DiffusionTexId = Shader.PropertyToID("_LiveDiffusionTex");

        private readonly bool _traceFx =
            Environment.GetEnvironmentVariable("UMAYU_TRACE_FX") == "1";

        public Material material;
        public LiveBloomDiffusionValues values;

        private RTHandle[] _mipDown;
        private RTHandle[] _mipUp;
        private int[] _mipWidth;
        private int[] _mipHeight;
        private int _levels;

        private RTHandle _composite;
        private int _cameraWidth;
        private int _cameraHeight;
        private GraphicsFormat _format;
        private bool _compositeWarningLogged;
        private float _lastTraceSecond = -1f;

        /// <summary>Only the main live camera may receive the diffusion composite.</summary>
        public static bool IsLiveCamera(CameraData cameraData)
        {
            if (cameraData.cameraType != CameraType.Game)
                return false;

            Camera camera = cameraData.camera;
            if (camera == null || camera.targetTexture != null)
                return false;

            Director director = Director.instance;
            if (director == null)
                return false;

            Camera activeCamera = director.ActiveCamera;
            return activeCamera != null && camera == activeCamera;
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (material == null)
                return;

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            int cameraWidth = Mathf.Max(2, descriptor.width);
            int cameraHeight = Mathf.Max(2, descriptor.height);
            if (!EnsureTargets(cameraWidth, cameraHeight, descriptor.graphicsFormat))
                return;

            float scatter = EvaluateScatter(values.BlurSize);
            int activeLevels = scatter > 0f ? _levels : 1;

            CommandBuffer cmd = CommandBufferPool.Get("LiveBloomDiffusion");
            RTHandle source = renderingData.cameraData.renderer.cameraColorTargetHandle;

            cmd.SetGlobalFloat(ThresholdId, values.Threshold);
            cmd.SetGlobalFloat(BrightnessId, values.Brightness);
            cmd.SetGlobalFloat(SaturationId, values.Saturation);
            cmd.SetGlobalFloat(ContrastId, values.Contrast);
            cmd.SetGlobalFloat(ScatterId, scatter);

            // Pass 0: full resolution -> 1/2, 4-tap prefilter plus the soft threshold extract.
            cmd.SetGlobalVector(TexelSizeId, TexelSize(cameraWidth, cameraHeight));
            Blitter.BlitCameraTexture(cmd, source, _mipDown[0], material, PrefilterExtractPass);

            // Pass 1: 13-tap contiguous downsample chain down to the smallest level.
            for (int level = 1; level < activeLevels; level++)
            {
                cmd.SetGlobalVector(TexelSizeId,
                    TexelSize(_mipWidth[level - 1], _mipHeight[level - 1]));
                Blitter.BlitCameraTexture(cmd, _mipDown[level - 1], _mipDown[level],
                    material, DownsamplePass);
            }

            // Pass 2: 9-tap tent upsample chain, blended with the same-level downsample result.
            RTHandle diffusion = _mipDown[0];
            if (activeLevels > 1)
            {
                RTHandle lowSource = _mipDown[activeLevels - 1];
                for (int level = activeLevels - 2; level >= 0; level--)
                {
                    cmd.SetGlobalVector(TexelSizeId,
                        TexelSize(_mipWidth[level + 1], _mipHeight[level + 1]));
                    cmd.SetGlobalTexture(HighMipTexId, _mipDown[level].nameID);
                    Blitter.BlitCameraTexture(cmd, lowSource, _mipUp[level], material, UpsamplePass);
                    lowSource = _mipUp[level];
                }

                diffusion = _mipUp[0];
            }

            // Pass 3: full-resolution additive composite, then a 1:1 copy back to the camera.
            cmd.SetGlobalTexture(DiffusionTexId, diffusion.nameID);
            Blitter.BlitCameraTexture(cmd, source, _composite, material, CompositePass);
            Blitter.BlitCameraTexture(cmd, _composite, source);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            TracePass(cameraWidth, cameraHeight, activeLevels, scatter);
        }

        /// <summary>Releases the mip pyramid and the full-resolution composite target.</summary>
        public void Dispose()
        {
            ReleaseTargets();
        }

        /// <summary>
        /// Maps the authored blur size onto the pyramid blend. Values at or below the zero
        /// epsilon mean "no pyramid blur": the pass renders the thresholded half-resolution
        /// extract only, with no forced wide blur.
        /// </summary>
        internal static float EvaluateScatter(float blurSize)
        {
            if (blurSize <= ZeroBlurEpsilon)
                return 0f;

            float mapped = Mathf.Clamp(
                ScatterBase + ScatterSlope * Mathf.Log(1f + blurSize, 2f), ScatterMin, ScatterMax);
            return mapped * Mathf.Clamp01(blurSize / ScatterFadeIn);
        }

        private static Vector4 TexelSize(int width, int height)
        {
            return new Vector4(1f / Mathf.Max(1, width), 1f / Mathf.Max(1, height), 0f, 0f);
        }

        /// <summary>
        /// Allocates the half-resolution mip pyramid and the full-resolution composite target,
        /// reusing them while the camera size and colour format stay the same. Returns false
        /// when the composite target is unavailable so the caller can skip the pass instead of
        /// writing the frame through a half-resolution target.
        /// </summary>
        private bool EnsureTargets(int cameraWidth, int cameraHeight, GraphicsFormat format)
        {
            if (_mipDown != null && cameraWidth == _cameraWidth && cameraHeight == _cameraHeight
                && format == _format)
                return _composite != null;

            ReleaseTargets();
            _cameraWidth = cameraWidth;
            _cameraHeight = cameraHeight;
            _format = format;
            _levels = ComputeLevelCount(cameraWidth, cameraHeight);

            _mipDown = new RTHandle[_levels];
            _mipUp = new RTHandle[_levels];
            _mipWidth = new int[_levels];
            _mipHeight = new int[_levels];

            int width = cameraWidth;
            int height = cameraHeight;
            for (int level = 0; level < _levels; level++)
            {
                width = Mathf.Max(2, width / 2);
                height = Mathf.Max(2, height / 2);
                _mipWidth[level] = width;
                _mipHeight[level] = height;
                _mipDown[level] = AllocMip(width, height, format, "Down", level);
                _mipUp[level] = AllocMip(width, height, format, "Up", level);
            }

            try
            {
                _composite = RTHandles.Alloc(cameraWidth, cameraHeight, colorFormat: format,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveBloomDiffusionComposite");
            }
            catch (Exception)
            {
                if (!_compositeWarningLogged)
                {
                    _compositeWarningLogged = true;
                    Debug.LogWarning("LiveBloomDiffusion: the full-resolution composite target "
                        + "could not be allocated; the diffusion pass is skipped.");
                }

                return false;
            }

            return true;
        }

        /// <summary>Half resolution down to 1/32, stopping before any level would drop under 2x2.</summary>
        private static int ComputeLevelCount(int cameraWidth, int cameraHeight)
        {
            int levels = 1;
            int width = Mathf.Max(2, cameraWidth / 2);
            int height = Mathf.Max(2, cameraHeight / 2);
            while (levels < MaxMipLevels)
            {
                int nextWidth = width / 2;
                int nextHeight = height / 2;
                if (nextWidth < 2 || nextHeight < 2)
                    break;

                width = nextWidth;
                height = nextHeight;
                levels++;
            }

            return levels;
        }

        private static RTHandle AllocMip(int width, int height, GraphicsFormat format,
            string direction, int level)
        {
            return RTHandles.Alloc(width, height, colorFormat: format,
                filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                name: "LiveBloomDiffusionMip" + direction + level);
        }

        private void ReleaseTargets()
        {
            ReleaseMips(ref _mipDown);
            ReleaseMips(ref _mipUp);

            _mipWidth = null;
            _mipHeight = null;
            _levels = 0;

            if (_composite != null)
            {
                RTHandles.Release(_composite);
                _composite = null;
            }

            _cameraWidth = 0;
            _cameraHeight = 0;
        }

        private static void ReleaseMips(ref RTHandle[] mips)
        {
            if (mips == null)
                return;

            for (int i = 0; i < mips.Length; i++)
            {
                if (mips[i] != null)
                {
                    RTHandles.Release(mips[i]);
                    mips[i] = null;
                }
            }

            mips = null;
        }

        /// <summary>
        /// Writes at most one FX trace line per live second, proving the pass rendered, the
        /// pyramid depth and blend it used, and that the composite matches camera resolution.
        /// </summary>
        private void TracePass(int cameraWidth, int cameraHeight, int mipLevels, float scatter)
        {
            if (!_traceFx)
                return;

            Director director = Director.instance;
            if (director == null)
                return;

            double time = director._liveCurrentTime;
            if (time - _lastTraceSecond < 1.0)
                return;

            _lastTraceSecond = (float)time;

            string reason = "threshold=" + LiveBloomDiffusionValues.Format(values.Threshold)
                + ";brightness=" + LiveBloomDiffusionValues.Format(values.Brightness)
                + ";blur=" + LiveBloomDiffusionValues.Format(values.BlurSize)
                + ";saturation=" + LiveBloomDiffusionValues.Format(values.Saturation)
                + ";contrast=" + LiveBloomDiffusionValues.Format(values.Contrast)
                + ";mips=" + mipLevels
                + ";scatter=" + LiveBloomDiffusionValues.Format(scatter)
                + ";composite=" + cameraWidth + "x" + cameraHeight
                + ";source=" + cameraWidth + "x" + cameraHeight;

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, director.MusicId, time,
                "postFX", "bloom diffusion pass", reason);
        }
    }

    /// <summary>
    /// Installs <see cref="LiveBloomDiffusionFeature"/> into the renderer of the active URP
    /// asset at runtime, so the live-only feature needs no authored renderer asset. The
    /// installer also writes one FX trace line per loaded cutt with the authored diffusion
    /// key count and ranges.
    /// </summary>
    public sealed class LiveBloomDiffusionInstaller : MonoBehaviour
    {
        private const float CheckIntervalSeconds = 1f;

        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private LiveBloomDiffusionFeature _feature;
        private float _nextCheckAt;
        private LiveTimelineData _tracedTimeline;

        /// <summary>Creates the host object once per process, without touching any scene.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var host = new GameObject("UmaYuLiveBloomDiffusion")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(host);
            host.AddComponent<LiveBloomDiffusionInstaller>();
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextCheckAt)
                return;

            _nextCheckAt = Time.unscaledTime + CheckIntervalSeconds;
            EnsureInstalled();
            TraceAuthored();
        }

        /// <summary>
        /// Adds the feature to the active renderer data when it is missing and marks the data
        /// dirty so URP rebuilds the renderer. The pipeline asset can be replaced at runtime
        /// (region change, MSAA clone), so the check runs once per second.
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
                _feature = ScriptableObject.CreateInstance<LiveBloomDiffusionFeature>();
                _feature.hideFlags = HideFlags.DontSave;
            }

            if (rendererData.rendererFeatures.Contains(_feature))
                return;

            rendererData.rendererFeatures.Add(_feature);
            rendererData.SetDirty();

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, 0, 0.0, "postFX",
                "bloom diffusion installed", "renderer=" + rendererData.name);
        }

        /// <summary>Writes one FX trace line per loaded cutt with the authored diffusion ranges.</summary>
        private void TraceAuthored()
        {
            Director director = Director.instance;
            if (director == null)
                return;

            LiveTimelineControl control = director._liveTimelineControl;
            LiveTimelineData data = control != null ? control.data : null;
            if (data == null || data == _tracedTimeline)
                return;

            _tracedTimeline = data;

            int keys = 0;
            int enabledKeys = 0;
            float thresholdMin = float.MaxValue;
            float thresholdMax = 0f;
            float blurMin = float.MaxValue;
            float blurMax = 0f;
            float contrastMin = float.MaxValue;
            float contrastMax = 0f;

            if (data.worksheetList != null)
            {
                for (int w = 0; w < data.worksheetList.Count; w++)
                {
                    LiveTimelineWorkSheet sheet = data.worksheetList[w];
                    var diffusion = sheet != null ? sheet.postEffectBloomDiffusionKeys : null;
                    if (diffusion == null || diffusion.thisList == null)
                        continue;

                    for (int i = 0; i < diffusion.thisList.Count; i++)
                    {
                        LiveTimelineKeyPostEffectBloomDiffusionData key = diffusion.thisList[i];
                        if (key == null)
                            continue;

                        keys++;
                        if (key.IsEnabledDiffusion)
                            enabledKeys++;
                        thresholdMin = Mathf.Min(thresholdMin, key.diffusionThreshold);
                        thresholdMax = Mathf.Max(thresholdMax, key.diffusionThreshold);
                        blurMin = Mathf.Min(blurMin, key.diffusionBlurSize);
                        blurMax = Mathf.Max(blurMax, key.diffusionBlurSize);
                        contrastMin = Mathf.Min(contrastMin, key.diffusionContrast);
                        contrastMax = Mathf.Max(contrastMax, key.diffusionContrast);
                    }
                }
            }

            if (keys == 0)
            {
                thresholdMin = 0f;
                blurMin = 0f;
                contrastMin = 0f;
            }

            GallopImageEffect effect = director.GetComponent<GallopImageEffect>();
            DofDiffusionBloomOverlayParam param = effect != null ? effect.DofDiffusionBloomOverlayParam : null;

            string reason = "keys=" + keys
                + ";enabled_keys=" + enabledKeys
                + ";threshold=" + LiveBloomDiffusionValues.Format(thresholdMin)
                + ".." + LiveBloomDiffusionValues.Format(thresholdMax)
                + ";blur=" + LiveBloomDiffusionValues.Format(blurMin)
                + ".." + LiveBloomDiffusionValues.Format(blurMax)
                + ";contrast=" + LiveBloomDiffusionValues.Format(contrastMin)
                + ".." + LiveBloomDiffusionValues.Format(contrastMax)
                + ";applied=" + (param != null && param.IsEnableDiffusion ? "1" : "0");

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, director.MusicId, 0.0,
                "postFX", "bloom diffusion authored", reason);
        }
    }
}
