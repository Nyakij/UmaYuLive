using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Gallop.ImageEffect
{
    /// <summary>
    /// Renderer feature that composites the stage-floor reflection produced by
    /// <see cref="Gallop.Live.LivePlanarReflectionDriver"/> onto the live frame.
    ///
    /// The feature is inert by construction: it enqueues nothing while Planar Reflection is off, it
    /// allocates no scratch target until the pass actually runs, and it never touches a non-live
    /// camera (monitor, mirror and MultiCamera-bank cameras are excluded by the same predicate the
    /// diffusion composite uses, so Race 3D frames stay untouched). It installs itself into the
    /// active URP renderer at runtime and re-installs after the MSAA runtime asset clone.
    /// </summary>
    public class LivePlanarReflectionFeature : ScriptableRendererFeature
    {
        /// <summary>Resources path of the planar reflection full-screen shader.</summary>
        private const string ShaderResourcePath = "Materials/LivePlanarReflection";

        /// <summary>A weight at or below this value is treated as "off".</summary>
        internal const float MinWeight = 0.001f;

        /// <summary>Runtime settings; the pass event can be changed without touching the code.
        /// The overlay belongs after the skybox and before transparent stage effects.</summary>
        [Serializable]
        public class Settings
        {
            public RenderPassEvent passEvent = RenderPassEvent.AfterRenderingSkybox;
        }

        public Settings settings = new Settings();

        private LivePlanarReflectionPass _pass;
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

                    LivePlanarReflectionDiagnostics.ShaderName = shader.name;
                    LivePlanarReflectionDiagnostics.Ready = true;
                }
                else
                {
                    LivePlanarReflectionDiagnostics.ShaderName = "none";
                    LivePlanarReflectionDiagnostics.Ready = false;
                    Debug.LogWarning("[LivePlanarReflectionFeature] shader '" + ShaderResourcePath
                        + "' is missing or unsupported; planar reflection stays disabled.");
                }
            }

            if (_pass == null)
            {
                _pass = new LivePlanarReflectionPass();
            }

            _pass.renderPassEvent = settings.passEvent;
            _pass.material = _material;
            LivePlanarReflectionDiagnostics.PassEvent = settings.passEvent.ToString();
        }

        /// <summary>
        /// Enqueues the composite only for the live camera, while planar reflection is enabled and
        /// weighted above zero, the driver published a reflection for this frame, and the DevTools
        /// Xray/skeleton overlays are not active.
        /// </summary>
        public override void AddRenderPasses(ScriptableRenderer renderer, ref RenderingData renderingData)
        {
            if (_material == null || _pass == null)
                return;

            if (!LiveBloomDiffusionPass.IsLiveCamera(renderingData.cameraData))
                return;

            bool requested = UmaYuLiveBootstrap.PlanarReflectionEnabled
                && UmaYuLiveBootstrap.PlanarReflectionWeight > MinWeight;

            UmaYuLiveDevTools devTools = UmaYuLiveDevTools.Instance;
            bool overlaysActive = devTools != null
                && (devTools.XrayEnabled || devTools.SkeletonEnabled);

            if (!requested || overlaysActive || !LivePlanarReflectionDiagnostics.HasRenderableSnapshot)
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            _pass.material = _material;
            _pass.renderPassEvent = settings.passEvent;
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

            LivePlanarReflectionDiagnostics.Ready = false;
            LivePlanarReflectionDiagnostics.Active = false;
        }
    }

    /// <summary>
    /// Read-only state of the planar reflection chain, reported through
    /// <c>dump_state.lighting_fx.planar_reflection</c>. The driver publishes the per-frame snapshot
    /// (reflection target, mirrored view-projection, floor height, authored-mirror footprints) that
    /// the composite records into its command buffer.
    /// </summary>
    public static class LivePlanarReflectionDiagnostics
    {
        /// <summary>True when the shader resolved and the feature is installed.</summary>
        public static bool Ready;

        /// <summary>Shader name bound to the reflection material, or "none".</summary>
        public static string ShaderName = "none";

        /// <summary>True when the composite actually ran on the last live frame.</summary>
        public static bool Active;

        /// <summary>Floor plane height the reflection of the current live is mirrored about.</summary>
        public static float PlaneY;

        /// <summary>Where <see cref="PlaneY"/> came from: "characters", "fallback" or "none".</summary>
        public static string FloorSource = "none";

        /// <summary>Size of the reflection target, "<c>{w}x{h}</c>" while it exists, else "none".</summary>
        public static string RtSize = "none";

        /// <summary>True when an authored <c>MirrorReflection</c> surface overlaps the live view.</summary>
        public static bool AuthoredMirrorActive;

        /// <summary>Weight the last published reflection was rendered with.</summary>
        public static float Weight;

        /// <summary>Render pass event the composite runs at.</summary>
        public static string PassEvent = "AfterRenderingSkybox";

        /// <summary>Reflection target of the current live, null while the feature is off.</summary>
        internal static RenderTexture Texture;

        /// <summary>View-projection of the mirrored camera, used to project world positions.</summary>
        internal static Matrix4x4 ViewProjection = Matrix4x4.identity;

        /// <summary>Authored mirror footprints as (minX, minZ, maxX, maxZ) world rectangles.</summary>
        internal static readonly Vector4[] MirrorRects =
            new Vector4[Gallop.Live.LivePlanarReflectionDriver.MaxAuthoredMirrors];

        internal static int MirrorRectCount;

        internal static int RtWidth;
        internal static int RtHeight;

        /// <summary>True while a reflection target and its mirrored view-projection are available.</summary>
        internal static bool HasRenderableSnapshot => Texture != null && RtWidth > 1 && RtHeight > 1;

        /// <summary>Publishes the snapshot of the frame the driver just rendered.</summary>
        internal static void Publish(RenderTexture texture, Matrix4x4 viewProjection, float planeY,
            float weight, Vector4[] mirrorRects, int mirrorRectCount, bool authoredMirrorActive,
            int width, int height)
        {
            Texture = texture;
            ViewProjection = viewProjection;
            PlaneY = planeY;
            Weight = weight;
            MirrorRectCount = Mathf.Clamp(mirrorRectCount, 0, MirrorRects.Length);
            for (int i = 0; i < MirrorRectCount; i++)
            {
                MirrorRects[i] = mirrorRects[i];
            }

            AuthoredMirrorActive = authoredMirrorActive;
            RtWidth = width;
            RtHeight = height;
            RtSize = width > 1 && height > 1 ? width + "x" + height : "none";
        }

        /// <summary>Clears the snapshot and reports the honest "nothing rendered" state.</summary>
        internal static void ReleaseSnapshot()
        {
            Texture = null;
            ViewProjection = Matrix4x4.identity;
            MirrorRectCount = 0;
            RtWidth = 0;
            RtHeight = 0;
            RtSize = "none";
            Active = false;
            PlaneY = 0f;
            FloorSource = "none";
            AuthoredMirrorActive = false;
        }
    }

    /// <summary>
    /// Full-resolution composite that blends the reflection onto the live frame in place.
    ///
    /// The pass never reads the camera colour: it writes the reflected radiance with
    /// <c>Blend SrcAlpha OneMinusSrcAlpha</c> and the floor mask as the source alpha, so the
    /// hardware performs <c>lerp(frame, reflection, blend)</c> per sample. That keeps the camera
    /// target multisampled (no premature MSAA resolve, which reading it through a scratch target
    /// would force) and every pixel outside the floor mask is discarded, leaving it bit-identical.
    /// All parameters are recorded into the command buffer with <c>cmd.SetGlobal*</c> immediately
    /// before the draw that consumes them.
    /// </summary>
    internal sealed class LivePlanarReflectionPass : ScriptableRenderPass
    {
        private const int CompositePass = 0;

        /// <summary>Upper bound of the reflected radiance, so a bright LED wall cannot bloom a
        /// floor pixel into a white plateau.</summary>
        private const float MaxReflectionHdr = 8f;

        private static readonly int ReflectionTexId = Shader.PropertyToID("_LivePlanarReflectionTex");
        private static readonly int ReflectionVpId = Shader.PropertyToID("_LivePlanarReflectionVP");
        private static readonly int PlaneYId = Shader.PropertyToID("_LivePlanarPlaneY");
        private static readonly int WeightId = Shader.PropertyToID("_LivePlanarWeight");
        private static readonly int MirrorCountId = Shader.PropertyToID("_LivePlanarMirrorCount");
        private static readonly int MirrorRectId = Shader.PropertyToID("_LivePlanarMirrorRect");
        private static readonly int InvViewProjId = Shader.PropertyToID("_LivePlanarInvViewProj");
        private static readonly int MaxHdrId = Shader.PropertyToID("_LivePlanarMaxHdr");
        private static readonly int CameraMetricsId = Shader.PropertyToID("_LivePlanarCameraMetrics");
        private static readonly int ReflectionMetricsId = Shader.PropertyToID("_LivePlanarReflectionMetrics");

        public Material material;

        public LivePlanarReflectionPass()
        {
            ConfigureInput(ScriptableRenderPassInput.Color | ScriptableRenderPassInput.Depth);
        }

        /// <summary>No render target is owned by this pass, so there is nothing to release.</summary>
        public void Dispose()
        {
        }

        public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
        {
            if (material == null || !LivePlanarReflectionDiagnostics.HasRenderableSnapshot)
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            Camera camera = renderingData.cameraData.camera;
            if (camera == null)
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            RenderTextureDescriptor descriptor = renderingData.cameraData.cameraTargetDescriptor;
            int width = Mathf.Max(2, descriptor.width);
            int height = Mathf.Max(2, descriptor.height);

            CommandBuffer cmd = CommandBufferPool.Get("LivePlanarReflection");

            Matrix4x4 gpuProjection = GL.GetGPUProjectionMatrix(camera.projectionMatrix, true);
            Matrix4x4 inverseViewProjection = (gpuProjection * camera.worldToCameraMatrix).inverse;

            cmd.SetGlobalTexture(ReflectionTexId, LivePlanarReflectionDiagnostics.Texture);
            cmd.SetGlobalMatrix(ReflectionVpId, LivePlanarReflectionDiagnostics.ViewProjection);
            cmd.SetGlobalMatrix(InvViewProjId, inverseViewProjection);
            cmd.SetGlobalFloat(PlaneYId, LivePlanarReflectionDiagnostics.PlaneY);
            cmd.SetGlobalFloat(WeightId, LivePlanarReflectionDiagnostics.Weight);
            cmd.SetGlobalFloat(MaxHdrId, MaxReflectionHdr);
            cmd.SetGlobalFloat(MirrorCountId, LivePlanarReflectionDiagnostics.MirrorRectCount);
            cmd.SetGlobalVectorArray(MirrorRectId, LivePlanarReflectionDiagnostics.MirrorRects);
            cmd.SetGlobalVector(CameraMetricsId, new Vector4(1f / width, 1f / height, width, height));
            cmd.SetGlobalVector(ReflectionMetricsId, new Vector4(
                1f / LivePlanarReflectionDiagnostics.RtWidth,
                1f / LivePlanarReflectionDiagnostics.RtHeight,
                LivePlanarReflectionDiagnostics.RtWidth,
                LivePlanarReflectionDiagnostics.RtHeight));

            RTHandle colorTarget = renderingData.cameraData.renderer.cameraColorTargetHandle;
            cmd.SetRenderTarget(colorTarget, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
            cmd.DrawProcedural(Matrix4x4.identity, material, CompositePass, MeshTopology.Triangles, 3, 1);

            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);

            LivePlanarReflectionDiagnostics.Active = true;
        }
    }

    /// <summary>
    /// Installs <see cref="LivePlanarReflectionFeature"/> into the renderer of the active URP asset
    /// at runtime, so the live-only feature needs no authored renderer asset. The installer also
    /// re-installs after the MSAA runtime asset clone replaces the pipeline asset.
    /// </summary>
    public sealed class LivePlanarReflectionInstaller : MonoBehaviour
    {
        private const float CheckIntervalSeconds = 1f;

        private static readonly FieldInfo RendererDataListField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_RendererDataList", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo DefaultRendererIndexField =
            typeof(UniversalRenderPipelineAsset).GetField(
                "m_DefaultRendererIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private LivePlanarReflectionFeature _feature;
        private float _nextCheckAt;

        /// <summary>Creates the host object once per process, without touching any scene.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            var host = new GameObject("UmaYuLivePlanarReflection")
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            DontDestroyOnLoad(host);
            host.AddComponent<LivePlanarReflectionInstaller>();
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
                _feature = ScriptableObject.CreateInstance<LivePlanarReflectionFeature>();
                _feature.hideFlags = HideFlags.DontSave;
            }

            if (rendererData.rendererFeatures.Contains(_feature))
                return;

            rendererData.rendererFeatures.Add(_feature);
            rendererData.SetDirty();

            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, 0, 0.0, "planarReflection",
                "reflection feature installed", "renderer=" + rendererData.name);
        }
    }
}
