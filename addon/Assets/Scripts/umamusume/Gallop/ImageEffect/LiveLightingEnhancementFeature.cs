using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Gallop.ImageEffect
{
    /// <summary>
    /// Renderer feature that adds screen-space contact grounding (SSAO + short-range contact
    /// shadows) and screen-space indirect radiance (SSGI) to the live 3D frame.
    ///
    /// The feature is inert by construction: it enqueues nothing and allocates no scratch target
    /// while both effects are off, and it never touches a non-live camera (monitor, mirror and
    /// MultiCamera-bank cameras are excluded by the same predicate the diffusion composite uses, so
    /// Race 3D frames stay untouched). It runs after the planar reflection composite and before the
    /// transparent stage effects, so lasers and cyalume never get occluded by opaque-depth AO. It
    /// installs itself into the active URP renderer at runtime and re-installs after the MSAA
    /// runtime asset clone.
    /// </summary>
    public class LiveLightingEnhancementFeature : ScriptableRendererFeature
    {
        /// <summary>Resources path of the lighting enhancement full-screen shader.</summary>
        private const string ShaderResourcePath = "Materials/LiveLightingEnhancement";

        /// <summary>A weight at or below this value is treated as "off" so a slider at 0 % never
        /// spends a pass.</summary>
        internal const float MinWeight = 0.001f;

        /// <summary><c>AfterRenderingSkybox + 25</c>: after the planar reflection composite, before
        /// the transparent stage effects and the live post-film / bloom modules.</summary>
        internal const int PassEventValue = 425;

        /// <summary>Runtime settings; the pass event can be changed without touching the code.</summary>
        [Serializable]
        public class Settings
        {
            public RenderPassEvent passEvent = (RenderPassEvent)PassEventValue;
        }

        public Settings settings = new Settings();

        private LiveLightingEnhancementPass _pass;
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

                    LiveLightingEnhancementDiagnostics.ShaderName = shader.name;
                    LiveLightingEnhancementDiagnostics.Ready = true;
                }
                else
                {
                    LiveLightingEnhancementDiagnostics.ShaderName = "none";
                    LiveLightingEnhancementDiagnostics.Ready = false;
                    Debug.LogWarning("[LiveLightingEnhancementFeature] shader '" + ShaderResourcePath
                        + "' is missing or unsupported; SSGI and SSAO stay disabled.");
                }
            }

            if (_pass == null)
            {
                _pass = new LiveLightingEnhancementPass();
            }

            _pass.renderPassEvent = settings.passEvent;
            _pass.material = _material;
            LiveLightingEnhancementDiagnostics.PassEvent = "AfterRenderingSkybox + 25";
        }

        /// <summary>
        /// Enqueues the lighting pass only for the live camera while SSGI or SSAO is enabled,
        /// weighted above zero, and the DevTools Xray/skeleton overlays are not active. While both
        /// effects are off the scratch targets are released, so the OFF path owns no memory.
        /// </summary>
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (_material == null || _pass == null)
                return;

            if (!LiveBloomDiffusionPass.IsLiveCamera(renderingData.cameraData))
                return;

            bool ssaoRequested = UmaYuLiveBootstrap.SsaoEnabled
                && UmaYuLiveBootstrap.SsaoWeight > MinWeight;
            bool ssgiRequested = UmaYuLiveBootstrap.SsgiEnabled
                && UmaYuLiveBootstrap.SsgiWeight > MinWeight;

            UmaYuLiveDevTools devTools = UmaYuLiveDevTools.Instance;
            bool overlaysActive = devTools != null
                && (devTools.XrayEnabled || devTools.SkeletonEnabled);

            if (overlaysActive || (!ssaoRequested && !ssgiRequested))
            {
                _pass.ReleaseTargets();
                LiveLightingEnhancementDiagnostics.SsaoActive = false;
                LiveLightingEnhancementDiagnostics.SsgiActive = false;
                return;
            }

            Vector3 towardLight = LiveLightingEnhancementLight.ResolveTowardLight();
            LiveLightingEnhancementDiagnostics.LightDirection = towardLight;

            _pass.material = _material;
            _pass.renderPassEvent = settings.passEvent;
            _pass.ssaoRequested = ssaoRequested;
            _pass.ssgiRequested = ssgiRequested;
            _pass.ssaoWeight = UmaYuLiveBootstrap.SsaoWeight;
            _pass.ssgiWeight = UmaYuLiveBootstrap.SsgiWeight;
            _pass.lightTravelDirection = -towardLight;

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

            LiveLightingEnhancementDiagnostics.Ready = false;
            LiveLightingEnhancementDiagnostics.SsaoActive = false;
            LiveLightingEnhancementDiagnostics.SsgiActive = false;
        }
    }

    /// <summary>
    /// Read-only state of the lighting enhancement chain, reported through
    /// <c>dump_state.lighting_fx.ssgi</c> and <c>.ssao</c> so a capture can prove which passes ran
    /// with which weight instead of trusting the requested flags.
    /// </summary>
    public static class LiveLightingEnhancementDiagnostics
    {
        /// <summary>True when the shader resolved and the feature is installed.</summary>
        public static bool Ready;

        /// <summary>Shader name bound to the lighting material, or "none".</summary>
        public static string ShaderName = "none";

        /// <summary>True when the indirect-radiance chain ran on the last live frame.</summary>
        public static bool SsgiActive;

        /// <summary>True when the occlusion / contact-shadow chain ran on the last live frame.</summary>
        public static bool SsaoActive;

        /// <summary>Size of the half-resolution buffer, "<c>{w}x{h}</c>", or "none".</summary>
        public static string HalfResSize = "none";

        /// <summary>Unit vector pointing from the stage toward the key light.</summary>
        public static Vector3 LightDirection = LiveLightingEnhancementLight.OverheadTowardLight;

        /// <summary>Render pass event the chain runs at.</summary>
        public static string PassEvent = "AfterRenderingSkybox + 25";

        internal static void Release()
        {
            SsgiActive = false;
            SsaoActive = false;
            HalfResSize = "none";
        }
    }

    /// <summary>
    /// Resolves the key light the contact-shadow march follows: the scene sun when the game sets
    /// one, otherwise the brightest enabled directional light, otherwise an overhead default. The
    /// lookup runs on the main thread (renderer feature setup), never per pixel.
    /// </summary>
    internal static class LiveLightingEnhancementLight
    {
        /// <summary>Camera-space fallback used only when the live scene lights no direction.</summary>
        internal static readonly Vector3 OverheadTowardLight = new Vector3(0.15f, 0.96f, 0.22f).normalized;

        private const float RefreshIntervalSeconds = 5f;

        private static Light _cached;
        private static float _nextRefreshAt;

        /// <summary>Direction pointing from the stage surface toward the key light.</summary>
        public static Vector3 ResolveTowardLight()
        {
            Light sun = RenderSettings.sun;
            if (IsUsable(sun))
            {
                _cached = sun;
                return (-sun.transform.forward).normalized;
            }

            if (Time.unscaledTime >= _nextRefreshAt)
            {
                _nextRefreshAt = Time.unscaledTime + RefreshIntervalSeconds;
                _cached = FindBrightestDirectional();
            }

            if (IsUsable(_cached))
            {
                return (-_cached.transform.forward).normalized;
            }

            return OverheadTowardLight;
        }

        private static bool IsUsable(Light light)
        {
            return light != null
                && light.type == LightType.Directional
                && light.isActiveAndEnabled
                && light.intensity > 0f;
        }

        private static Light FindBrightestDirectional()
        {
            Light[] lights = UnityEngine.Object.FindObjectsOfType<Light>();
            Light best = null;
            float bestIntensity = 0f;
            for (int i = 0; i < lights.Length; i++)
            {
                Light candidate = lights[i];
                if (candidate == null || !candidate.isActiveAndEnabled || candidate.intensity <= bestIntensity)
                {
                    continue;
                }

                if (candidate.type != LightType.Directional)
                {
                    continue;
                }

                best = candidate;
                bestIntensity = candidate.intensity;
            }

            return best;
        }
    }

    /// <summary>
    /// Half-resolution occlusion + indirect radiance, a depth-aware separable blur, and two
    /// in-place composites.
    ///
    /// The composite writes the occlusion factor with <c>Blend DstColor Zero</c> (the hardware
    /// performs <c>frame * occlusion</c>) and the bounce with <c>Blend One One</c>, so the camera
    /// colour is never read back through a scratch target and stays multisampled — reading it would
    /// force an early MSAA resolve that perturbs the frame even when the effect contributes nothing.
    /// Every parameter is recorded with <c>cmd.SetGlobal*</c> immediately before the draw that
    /// consumes it.
    /// </summary>
    internal sealed class LiveLightingEnhancementPass : ScriptableRenderPass
    {
        private const int LightingPass = 0;
        private const int BlurPass = 1;
        private const int OcclusionCompositePass = 2;
        private const int RadianceCompositePass = 3;

        /// <summary>World radius the occlusion horizon samples, tuned for 1.5-1.7 m characters.</summary>
        private const float AoRadiusMetres = 0.45f;

        /// <summary>Tangent-plane bias, in cosine units, that keeps flat surfaces unoccluded.</summary>
        private const float AoBias = 0.10f;

        /// <summary>Tuning gain that maps the raw occlusion sum onto an occlusion factor.</summary>
        private const float AoIntensity = 1.25f;

        /// <summary>Brightness the occlusion factor never drops below at full weight, so an already
        /// dark region keeps its authored value instead of being crushed to pure black.</summary>
        private const float AoFloor = 0.35f;

        /// <summary>Length of the screen-space contact-shadow ray, in metres.</summary>
        private const float ContactLengthMetres = 0.35f;

        /// <summary>Depth bias of the contact-shadow ray, in metres.</summary>
        private const float ContactBiasMetres = 0.04f;

        /// <summary>How strongly a blocked contact ray darkens the surface.</summary>
        private const float ContactStrength = 0.65f;

        /// <summary>World radius the indirect-radiance gather samples.</summary>
        private const float GiRadiusMetres = 2.5f;

        /// <summary>Upper bound of one pixel's added indirect radiance.</summary>
        private const float GiMaxEnergy = 3f;

        /// <summary>Gain applied to the gathered radiance before it is clamped. The gather returns
        /// the average radiance of the nearby surfaces, i.e. their full reflected light; an indirect
        /// bounce is only a small fraction of that, so the gain keeps the effect a subtle lift
        /// instead of washing the frame out.</summary>
        private const float GiGain = 0.16f;

        /// <summary>How far behind the centre surface a bounce sample may sit, in metres.</summary>
        private const float ThicknessMetres = 0.35f;

        /// <summary>Linear depth difference at which a blur tap stops contributing, in metres.</summary>
        private const float BlurDepthThresholdMetres = 0.45f;

        private static readonly int HalfTexId = Shader.PropertyToID("_LiveLightingHalfTex");
        private static readonly int HalfMetricsId = Shader.PropertyToID("_LiveLightingHalfMetrics");
        private static readonly int CameraMetricsId = Shader.PropertyToID("_LiveLightingCameraMetrics");
        private static readonly int InvViewProjId = Shader.PropertyToID("_LiveLightingInvViewProj");
        private static readonly int ProjScaleId = Shader.PropertyToID("_LiveLightingProjScale");
        private static readonly int BlurDirectionId = Shader.PropertyToID("_LiveLightingBlurDirection");
        private static readonly int AoRadiusId = Shader.PropertyToID("_LiveLightingAoRadius");
        private static readonly int AoBiasId = Shader.PropertyToID("_LiveLightingAoBias");
        private static readonly int AoIntensityId = Shader.PropertyToID("_LiveLightingAoIntensity");
        private static readonly int SsaoWeightId = Shader.PropertyToID("_LiveLightingSsaoWeight");
        private static readonly int AoFloorId = Shader.PropertyToID("_LiveLightingAoFloor");
        private static readonly int GiRadiusId = Shader.PropertyToID("_LiveLightingGiRadius");
        private static readonly int SsgiWeightId = Shader.PropertyToID("_LiveLightingSsgiWeight");
        private static readonly int GiMaxEnergyId = Shader.PropertyToID("_LiveLightingGiMaxEnergy");
        private static readonly int GiGainId = Shader.PropertyToID("_LiveLightingGiGain");
        private static readonly int LightDirId = Shader.PropertyToID("_LiveLightingLightDir");
        private static readonly int ContactLengthId = Shader.PropertyToID("_LiveLightingContactLength");
        private static readonly int ContactBiasId = Shader.PropertyToID("_LiveLightingContactBias");
        private static readonly int ContactStrengthId = Shader.PropertyToID("_LiveLightingContactStrength");
        private static readonly int ThicknessId = Shader.PropertyToID("_LiveLightingThickness");
        private static readonly int DepthThresholdId = Shader.PropertyToID("_LiveLightingDepthThreshold");

        public Material material;
        public bool ssaoRequested;
        public bool ssgiRequested;
        public float ssaoWeight;
        public float ssgiWeight;
        public Vector3 lightTravelDirection = new Vector3(0f, -1f, 0f);

        private RTHandle _halfTarget;
        private RTHandle _blurTarget;
        private int _width;
        private int _height;

        public LiveLightingEnhancementPass()
        {
            ConfigureInput(ScriptableRenderPassInput.Color | ScriptableRenderPassInput.Depth);
        }

        /// <summary>Releases every scratch target; called when the feature is disposed.</summary>
        public void Dispose()
        {
            ReleaseTargets();
        }

        /// <summary>Drops the half-resolution buffers and reports the honest "nothing allocated"
        /// state. Called while both effects are off, on disposal, and when allocation fails.</summary>
        public void ReleaseTargets()
        {
            if (_halfTarget != null)
            {
                RTHandles.Release(_halfTarget);
                _halfTarget = null;
            }

            if (_blurTarget != null)
            {
                RTHandles.Release(_blurTarget);
                _blurTarget = null;
            }

            _width = 0;
            _height = 0;
            LiveLightingEnhancementDiagnostics.HalfResSize = "none";
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (material == null)
            {
                LiveLightingEnhancementDiagnostics.Release();
                return;
            }

            Camera camera = renderingData.cameraData.camera;
            if (camera == null)
            {
                LiveLightingEnhancementDiagnostics.Release();
                return;
            }

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            int width = Mathf.Max(2, descriptor.width);
            int height = Mathf.Max(2, descriptor.height);
            int halfWidth = Mathf.Max(2, (width + 1) / 2);
            int halfHeight = Mathf.Max(2, (height + 1) / 2);
            if (!EnsureTargets(halfWidth, halfHeight))
            {
                LiveLightingEnhancementDiagnostics.Release();
                return;
            }

            CommandBuffer cmd = CommandBufferPool.Get("LiveLightingEnhancement");

            Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(camera.projectionMatrix, true);
            Matrix4x4 inverseViewProjection = (gpuProjection * camera.worldToCameraMatrix).inverse;
            float projScale = 0.5f * halfHeight
                / Mathf.Max(0.01f, Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad));

            cmd.SetGlobalMatrix(InvViewProjId, inverseViewProjection);
            cmd.SetGlobalVector(CameraMetricsId, new Vector4(1f / width, 1f / height, width, height));
            cmd.SetGlobalVector(HalfMetricsId,
                new Vector4(1f / halfWidth, 1f / halfHeight, halfWidth, halfHeight));
            cmd.SetGlobalFloat(ProjScaleId, projScale);

            cmd.SetGlobalFloat(AoRadiusId, AoRadiusMetres);
            cmd.SetGlobalFloat(AoBiasId, AoBias);
            cmd.SetGlobalFloat(AoIntensityId, AoIntensity);
            cmd.SetGlobalFloat(AoFloorId, AoFloor);
            cmd.SetGlobalFloat(SsaoWeightId, ssaoRequested ? ssaoWeight : 0f);

            cmd.SetGlobalFloat(GiRadiusId, GiRadiusMetres);
            cmd.SetGlobalFloat(GiMaxEnergyId, GiMaxEnergy);
            cmd.SetGlobalFloat(GiGainId, GiGain);
            cmd.SetGlobalFloat(SsgiWeightId, ssgiRequested ? ssgiWeight : 0f);

            Vector3 travel = lightTravelDirection.sqrMagnitude > 1.0e-6f
                ? lightTravelDirection.normalized
                : new Vector3(0f, -1f, 0f);
            cmd.SetGlobalVector(LightDirId, new Vector4(travel.x, travel.y, travel.z, 0f));
            cmd.SetGlobalFloat(ContactLengthId, ContactLengthMetres);
            cmd.SetGlobalFloat(ContactBiasId, ContactBiasMetres);
            cmd.SetGlobalFloat(ContactStrengthId, ContactStrength);
            cmd.SetGlobalFloat(ThicknessId, ThicknessMetres);
            cmd.SetGlobalFloat(DepthThresholdId, BlurDepthThresholdMetres);

            // Half-resolution occlusion + bounce.
            Draw(cmd, _halfTarget, LightingPass);

            // Separable depth-aware blur, ping-ponging between the two half-resolution buffers.
            cmd.SetGlobalTexture(HalfTexId, _halfTarget.nameID);
            cmd.SetGlobalVector(BlurDirectionId, new Vector4(1f, 0f, 0f, 0f));
            Draw(cmd, _blurTarget, BlurPass);

            cmd.SetGlobalTexture(HalfTexId, _blurTarget.nameID);
            cmd.SetGlobalVector(BlurDirectionId, new Vector4(0f, 1f, 0f, 0f));
            Draw(cmd, _halfTarget, BlurPass);

            // In-place composites onto the multisampled camera target.
            cmd.SetGlobalTexture(HalfTexId, _halfTarget.nameID);
            RTHandle cameraTarget = renderingData.cameraData.renderer.cameraColorTargetHandle;
            if (ssaoRequested)
            {
                Draw(cmd, cameraTarget, OcclusionCompositePass);
            }

            if (ssgiRequested)
            {
                Draw(cmd, cameraTarget, RadianceCompositePass);
            }

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            LiveLightingEnhancementDiagnostics.SsaoActive = ssaoRequested;
            LiveLightingEnhancementDiagnostics.SsgiActive = ssgiRequested;
            LiveLightingEnhancementDiagnostics.HalfResSize = halfWidth + "x" + halfHeight;
        }

        /// <summary>Binds a full-screen target and draws the material pass over it.</summary>
        private void Draw(CommandBuffer cmd, RTHandle destination, int pass)
        {
            cmd.SetRenderTarget(destination, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
            cmd.DrawProcedural(Matrix4x4.identity, material, pass, MeshTopology.Triangles, 3, 1);
        }

        /// <summary>Allocates the two half-resolution buffers, reusing them while the size holds.</summary>
        private bool EnsureTargets(int width, int height)
        {
            if (_halfTarget != null && width == _width && height == _height)
            {
                return true;
            }

            ReleaseTargets();

            try
            {
                _halfTarget = RTHandles.Alloc(width, height,
                    colorFormat: GraphicsFormat.R16G16B16A16_SFloat,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveLightingHalf");
                _blurTarget = RTHandles.Alloc(width, height,
                    colorFormat: GraphicsFormat.R16G16B16A16_SFloat,
                    filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp,
                    name: "LiveLightingHalfBlur");
            }
            catch (Exception)
            {
                ReleaseTargets();
                Debug.LogWarning("LiveLightingEnhancement: the half-resolution targets could not be "
                    + "allocated; SSGI and SSAO are skipped this frame.");
                return false;
            }

            _width = width;
            _height = height;
            return true;
        }
    }

    /// <summary>
    /// Installs <see cref="LiveLightingEnhancementFeature"/> into the renderer of the active URP
    /// asset at runtime, so the live-only feature needs no authored renderer asset. The installer
    /// also re-installs after the MSAA runtime asset clone replaces the pipeline asset.
    /// </summary>
    public sealed class LiveLightingEnhancementInstaller : MonoBehaviour
    {
        private const float CheckIntervalSeconds = 1f;

        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private LiveLightingEnhancementFeature _feature;
        private float _nextCheckAt;

        /// <summary>Creates the host object once per process, without touching any scene.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var host = new GameObject("UmaYuLiveLightingEnhancement")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(host);
            host.AddComponent<LiveLightingEnhancementInstaller>();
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
                _feature = ScriptableObject.CreateInstance<LiveLightingEnhancementFeature>();
                _feature.hideFlags = HideFlags.DontSave;
            }

            if (rendererData.rendererFeatures.Contains(_feature))
                return;

            rendererData.rendererFeatures.Add(_feature);
            rendererData.SetDirty();

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, 0, 0.0, "lightingFx",
                "lighting enhancement installed", "renderer=" + rendererData.name);
        }
    }
}
