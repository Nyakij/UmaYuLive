using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Gallop.ImageEffect
{
    /// <summary>
    /// Renderer feature that runs the live-only SMAA 1x and FXAA 3.11 anti-aliasing passes on the
    /// post-processed live frame, so both can be toggled and weighted independently of hardware
    /// MSAA.
    ///
    /// The feature is inert by construction: it enqueues nothing and allocates no render target
    /// while SMAA and FXAA are both off, and it never touches a non-live camera (monitor cameras,
    /// mirror cameras and the MultiCamera banks are excluded by the same predicate the diffusion
    /// composite uses, so Race 3D frames are untouched). It installs itself into the active URP
    /// renderer at runtime and re-installs itself after the MSAA runtime asset clone.
    /// </summary>
    public class LiveAntiAliasingFeature : ScriptableRendererFeature
    {
        /// <summary>Resources path of the SMAA/FXAA full-screen shader.</summary>
        private const string ShaderResourcePath = "Materials/LiveAntiAliasing";

        /// <summary>A weight at or below this value is treated as "off" so a slider at 0 % never
        /// spends a pass.</summary>
        internal const float MinWeight = 0.001f;

        /// <summary>Runtime settings; the pass event can be changed without touching the code.
        /// Anti-aliasing must land on the tonemapped frame, i.e. after URP post-processing resolved
        /// MSAA and before the screen-space overlay copy.</summary>
        [Serializable]
        public class Settings
        {
            public RenderPassEvent passEvent = RenderPassEvent.AfterRenderingPostProcessing;
        }

        public Settings settings = new Settings();

        private LiveAntiAliasingPass _pass;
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

                    LiveAntiAliasingDiagnostics.ShaderName = shader.name;
                    LiveAntiAliasingDiagnostics.Ready = true;
                }
                else
                {
                    LiveAntiAliasingDiagnostics.ShaderName = "none";
                    LiveAntiAliasingDiagnostics.Ready = false;
                    Debug.LogWarning("[LiveAntiAliasingFeature] shader '" + ShaderResourcePath
                        + "' is missing or unsupported; SMAA and FXAA stay disabled.");
                }
            }

            if (_pass == null)
            {
                _pass = new LiveAntiAliasingPass();
            }

            _pass.renderPassEvent = settings.passEvent;
            _pass.material = _material;
            LiveAntiAliasingDiagnostics.PassEvent = settings.passEvent.ToString();
        }

        /// <summary>
        /// Enqueues the anti-aliasing pass only for the live camera while SMAA or FXAA is enabled,
        /// weighted above zero, and the DevTools Xray/skeleton overlays are not active.
        /// </summary>
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (_material == null || _pass == null)
                return;

            if (!LiveBloomDiffusionPass.IsLiveCamera(renderingData.cameraData))
                return;

            bool smaaRequested = UmaYuLiveBootstrap.SmaaEnabled
                && UmaYuLiveBootstrap.SmaaWeight > MinWeight;
            bool fxaaRequested = UmaYuLiveBootstrap.FxaaEnabled
                && UmaYuLiveBootstrap.FxaaWeight > MinWeight;

            UmaYuLiveDevTools devTools = UmaYuLiveDevTools.Instance;
            bool overlaysActive = devTools != null
                && (devTools.XrayEnabled || devTools.SkeletonEnabled);

            if (overlaysActive || (!smaaRequested && !fxaaRequested))
            {
                LiveAntiAliasingDiagnostics.SmaaActive = false;
                LiveAntiAliasingDiagnostics.FxaaActive = false;
                return;
            }

            _pass.material = _material;
            _pass.renderPassEvent = settings.passEvent;
            _pass.smaaRequested = smaaRequested;
            _pass.fxaaRequested = fxaaRequested;
            _pass.smaaWeight = UmaYuLiveBootstrap.SmaaWeight;
            _pass.fxaaWeight = UmaYuLiveBootstrap.FxaaWeight;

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

            LiveAntiAliasingDiagnostics.Ready = false;
            LiveAntiAliasingDiagnostics.SmaaActive = false;
            LiveAntiAliasingDiagnostics.FxaaActive = false;
        }
    }

    /// <summary>
    /// Read-only state of the live anti-aliasing chain, reported through
    /// <c>dump_state.anti_aliasing</c> so a capture can prove which kernel ran with which weight.
    /// </summary>
    public static class LiveAntiAliasingDiagnostics
    {
        /// <summary>True when the shader resolved and the feature is installed.</summary>
        public static bool Ready;

        /// <summary>Shader name bound to the anti-aliasing material, or "none".</summary>
        public static string ShaderName = "none";

        /// <summary>True when the SMAA chain actually ran on the last live frame.</summary>
        public static bool SmaaActive;

        /// <summary>True when the FXAA kernel actually ran on the last live frame. The kernel also
        /// runs as the analytic fallback when SMAA is requested but URP's LUTs are unavailable.</summary>
        public static bool FxaaActive;

        /// <summary>True when both SMAA LUTs resolved from the active URP renderer data.</summary>
        public static bool LutsBound;

        /// <summary>Render pass event the anti-aliasing chain runs at.</summary>
        public static string PassEvent = "AfterRenderingPostProcessing";
    }

    /// <summary>
    /// Resolves URP's SMAA area/search LUTs from the active renderer data. The textures ship with
    /// the URP post-process data asset, so no bytes are copied into the project; a failed lookup is
    /// retried on the next frame so a late pipeline assignment still binds them.
    /// </summary>
    internal static class LiveAntiAliasingLuts
    {
        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private static bool _resolved;
        private static Texture2D _area;
        private static Texture2D _search;

        /// <summary>Returns both LUTs, or false when this build's renderer data carries none.</summary>
        public static bool TryGet(out Texture2D area, out Texture2D search)
        {
            if (!_resolved)
                Resolve();

            area = _area;
            search = _search;
            return area != null && search != null;
        }

        private static void Resolve()
        {
            _resolved = false;

            var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            if (urp == null || RendererDataListField == null)
                return;

            var dataList = RendererDataListField.GetValue(urp) as ScriptableRendererData[];
            if (dataList == null || dataList.Length == 0)
                return;

            int index = DefaultRendererIndexField != null
                ? (int)DefaultRendererIndexField.GetValue(urp)
                : 0;
            index = Mathf.Clamp(index, 0, dataList.Length - 1);

            var rendererData = dataList[index] as UniversalRendererData;
            PostProcessData data = rendererData != null ? rendererData.postProcessData : null;
            if (data == null || data.textures == null)
                return;

            _area = data.textures.smaaAreaTex;
            _search = data.textures.smaaSearchTex;
            _resolved = _area != null && _search != null;
        }
    }

    /// <summary>
    /// SMAA 1x and FXAA 3.11 as one composable pass chain on the post-processed live frame.
    ///
    /// SMAA runs first (morphological preservation of the crisp anime outlines) and FXAA second
    /// (residual subpixel shimmer), both on full-resolution scratch targets that are released as
    /// soon as the feature is off or the camera size changes. All per-pass parameters are recorded
    /// into the <see cref="CommandBuffer"/> with <c>cmd.SetGlobal*</c> immediately before the blit
    /// that consumes them; the shared material is never mutated between recording and execution.
    /// </summary>
    internal sealed class LiveAntiAliasingPass : ScriptableRenderPass
    {
        private const int SmaaEdgePass = 0;
        private const int SmaaBlendWeightsPass = 1;
        private const int SmaaNeighborhoodBlendPass = 2;
        private const int FxaaQualityPass = 3;

        /// <summary>Edge threshold at weight 0 and weight 1: a rising weight catches fainter edges.</summary>
        private const float SmaaThresholdAtZeroWeight = 0.15f;
        private const float SmaaThresholdAtFullWeight = 0.05f;

        /// <summary>Search budget at weight 0 and weight 1, in edge-texture steps.</summary>
        private const float SmaaStepsAtZeroWeight = 8f;
        private const float SmaaStepsAtFullWeight = 24f;
        private const float SmaaDiagonalStepsAtZeroWeight = 4f;
        private const float SmaaDiagonalStepsAtFullWeight = 12f;

        /// <summary>FXAA perceptual edge range gate at weight 0 and weight 1.</summary>
        private const float FxaaThresholdAtZeroWeight = 0.20f;
        private const float FxaaThresholdAtFullWeight = 0.063f;

        /// <summary>FXAA span reduction at weight 0 and weight 1: a rising weight reaches further
        /// into subpixel detail.</summary>
        private const float FxaaReduceMulAtZeroWeight = 0.125f;
        private const float FxaaReduceMulAtFullWeight = 0.03125f;

        private static readonly int RtMetricsId = Shader.PropertyToID("_LiveAaRtMetrics");
        private static readonly int SmaaThresholdId = Shader.PropertyToID("_LiveAaSmaaThreshold");
        private static readonly int SmaaStepsId = Shader.PropertyToID("_LiveAaSmaaSteps");
        private static readonly int SmaaStepsDiagId = Shader.PropertyToID("_LiveAaSmaaStepsDiag");
        private static readonly int SmaaWeightId = Shader.PropertyToID("_LiveAaSmaaWeight");
        private static readonly int SmaaBlendTexId = Shader.PropertyToID("_LiveAaBlendTex");
        private static readonly int SmaaAreaTexId = Shader.PropertyToID("_LiveAaAreaTex");
        private static readonly int SmaaSearchTexId = Shader.PropertyToID("_LiveAaSearchTex");
        private static readonly int FxaaEdgeThresholdId = Shader.PropertyToID("_LiveAaFxaaEdgeThreshold");
        private static readonly int FxaaReduceMulId = Shader.PropertyToID("_LiveAaFxaaReduceMul");
        private static readonly int FxaaWeightId = Shader.PropertyToID("_LiveAaFxaaWeight");

        public Material material;
        public bool smaaRequested;
        public bool fxaaRequested;
        public float smaaWeight;
        public float fxaaWeight;

        private RTHandle _edgeTarget;
        private RTHandle _blendTarget;
        private RTHandle _colorTarget;
        private int _width;
        private int _height;
        private GraphicsFormat _colorFormat;

        /// <summary>Releases every scratch target; called when the feature is disposed.</summary>
        public void Dispose()
        {
            ReleaseTargets();
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (material == null)
                return;

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            int width = Mathf.Max(2, descriptor.width);
            int height = Mathf.Max(2, descriptor.height);
            GraphicsFormat format = descriptor.graphicsFormat == GraphicsFormat.None
                ? GraphicsFormat.R8G8B8A8_UNorm
                : descriptor.graphicsFormat;
            if (!EnsureTargets(width, height, format))
                return;

            bool lutsBound = LiveAntiAliasingLuts.TryGet(out Texture2D areaTex, out Texture2D searchTex);

            // SMAA needs both LUTs. Without them the requested weight keeps antialiasing the frame
            // through the analytic FXAA kernel, which needs no lookup table.
            bool runSmaa = smaaRequested && lutsBound;
            bool runFxaa = fxaaRequested || (smaaRequested && !lutsBound);
            if (!runSmaa && !runFxaa)
            {
                LiveAntiAliasingDiagnostics.SmaaActive = false;
                LiveAntiAliasingDiagnostics.FxaaActive = false;
                LiveAntiAliasingDiagnostics.LutsBound = lutsBound;
                return;
            }

            CommandBuffer cmd = CommandBufferPool.Get("LiveAntiAliasing");
            RTHandle source = renderingData.cameraData.renderer.cameraColorTargetHandle;
            RTHandle result = source;

            cmd.SetGlobalVector(RtMetricsId, new Vector4(1f / width, 1f / height, width, height));

            if (runSmaa)
            {
                cmd.SetGlobalFloat(SmaaThresholdId, Mathf.Lerp(SmaaThresholdAtZeroWeight,
                    SmaaThresholdAtFullWeight, smaaWeight));
                cmd.SetGlobalFloat(SmaaStepsId, Mathf.Lerp(SmaaStepsAtZeroWeight,
                    SmaaStepsAtFullWeight, smaaWeight));
                cmd.SetGlobalFloat(SmaaStepsDiagId, Mathf.Lerp(SmaaDiagonalStepsAtZeroWeight,
                    SmaaDiagonalStepsAtFullWeight, smaaWeight));

                // Luma edges of the tonemapped frame into the edge scratch target.
                Blitter.BlitCameraTexture(cmd, source, _edgeTarget, material, SmaaEdgePass);

                // Pattern search into the blend-weight scratch target.
                cmd.SetGlobalTexture(SmaaAreaTexId, areaTex);
                cmd.SetGlobalTexture(SmaaSearchTexId, searchTex);
                Blitter.BlitCameraTexture(cmd, _edgeTarget, _blendTarget, material,
                    SmaaBlendWeightsPass);

                // Neighbourhood blend of the scene colour, weighted by the slider.
                cmd.SetGlobalTexture(SmaaBlendTexId, _blendTarget.nameID);
                cmd.SetGlobalFloat(SmaaWeightId, smaaWeight);
                Blitter.BlitCameraTexture(cmd, source, _colorTarget, material,
                    SmaaNeighborhoodBlendPass);
                result = _colorTarget;
            }

            if (runFxaa)
            {
                // Without an explicit FXAA request the SMAA weight drives the fallback kernel.
                float weight = fxaaRequested ? fxaaWeight : smaaWeight;
                cmd.SetGlobalFloat(FxaaEdgeThresholdId, Mathf.Lerp(FxaaThresholdAtZeroWeight,
                    FxaaThresholdAtFullWeight, weight));
                cmd.SetGlobalFloat(FxaaReduceMulId, Mathf.Lerp(FxaaReduceMulAtZeroWeight,
                    FxaaReduceMulAtFullWeight, weight));
                cmd.SetGlobalFloat(FxaaWeightId, weight);

                RTHandle destination = ReferenceEquals(result, source) ? _colorTarget : _blendTarget;
                Blitter.BlitCameraTexture(cmd, result, destination, material, FxaaQualityPass);
                result = destination;
            }

            if (!ReferenceEquals(result, source))
                Blitter.BlitCameraTexture(cmd, result, source);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            LiveAntiAliasingDiagnostics.SmaaActive = runSmaa;
            LiveAntiAliasingDiagnostics.FxaaActive = runFxaa;
            LiveAntiAliasingDiagnostics.LutsBound = lutsBound;
        }

        /// <summary>
        /// Allocates the two lookup-free scratch targets and the colour scratch target, reusing them
        /// while the camera size and colour format stay the same.
        /// </summary>
        private bool EnsureTargets(int width, int height, GraphicsFormat format)
        {
            if (_edgeTarget != null && width == _width && height == _height && format == _colorFormat)
                return true;

            ReleaseTargets();
            _width = width;
            _height = height;
            _colorFormat = format;

            try
            {
                _edgeTarget = RTHandles.Alloc(width, height, colorFormat: GraphicsFormat.R8G8B8A8_UNorm,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveAaEdges");
                _blendTarget = RTHandles.Alloc(width, height, colorFormat: GraphicsFormat.R8G8B8A8_UNorm,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveAaBlendWeights");
                _colorTarget = RTHandles.Alloc(width, height, colorFormat: format,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveAaColor");
            }
            catch (Exception)
            {
                ReleaseTargets();
                Debug.LogWarning("LiveAntiAliasing: the scratch colour targets could not be "
                    + "allocated; SMAA and FXAA are skipped this frame.");
                return false;
            }

            return true;
        }

        private void ReleaseTargets()
        {
            if (_edgeTarget != null)
            {
                RTHandles.Release(_edgeTarget);
                _edgeTarget = null;
            }

            if (_blendTarget != null)
            {
                RTHandles.Release(_blendTarget);
                _blendTarget = null;
            }

            if (_colorTarget != null)
            {
                RTHandles.Release(_colorTarget);
                _colorTarget = null;
            }

            _width = 0;
            _height = 0;
        }
    }

    /// <summary>
    /// Installs <see cref="LiveAntiAliasingFeature"/> into the renderer of the active URP asset at
    /// runtime, so the live-only feature needs no authored renderer asset. The installer also
    /// re-installs after the MSAA runtime asset clone replaces the pipeline asset.
    /// </summary>
    public sealed class LiveAntiAliasingInstaller : MonoBehaviour
    {
        private const float CheckIntervalSeconds = 1f;

        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private LiveAntiAliasingFeature _feature;
        private float _nextCheckAt;

        /// <summary>Creates the host object once per process, without touching any scene.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var host = new GameObject("UmaYuLiveAntiAliasing")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(host);
            host.AddComponent<LiveAntiAliasingInstaller>();
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextCheckAt)
                return;

            _nextCheckAt = Time.unscaledTime + CheckIntervalSeconds;
            EnsureInstalled();
        }

        /// <summary>
        /// Adds the feature to the active renderer data when it is missing and marks the data dirty
        /// so URP rebuilds the renderer. The pipeline asset can be replaced at runtime (region
        /// change, MSAA clone), so the check runs once per second.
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
                _feature = ScriptableObject.CreateInstance<LiveAntiAliasingFeature>();
                _feature.hideFlags = HideFlags.DontSave;
            }

            if (rendererData.rendererFeatures.Contains(_feature))
                return;

            rendererData.rendererFeatures.Add(_feature);
            rendererData.SetDirty();

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, 0, 0.0, "postFX",
                "anti-aliasing installed", "renderer=" + rendererData.name);
        }
    }
}
