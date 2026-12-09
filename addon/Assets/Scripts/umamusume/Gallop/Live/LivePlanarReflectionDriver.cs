using Gallop.ImageEffect;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Gallop.Live
{
    /// <summary>
    /// Renders the stage-floor reflection of the live camera into a half-resolution HDR target.
    ///
    /// The driver owns the mirrored camera, its projection matrix and the lazily allocated target.
    /// While Planar Reflection is off (the default) it allocates nothing and renders nothing, so the
    /// accepted JP baseline frame stays pixel-identical. The floor height is derived from the
    /// authored character standing roots of the loaded live instead of a per-song constant, and the
    /// authored <see cref="MirrorReflection"/> surfaces of the stage are reported so the composite
    /// shader can suppress the overlay inside their footprint.
    ///
    /// The reflected camera renders with a target texture and without post-processing, which keeps
    /// <see cref="LiveBloomDiffusionPass.IsLiveCamera"/> false for it: no live-only renderer feature
    /// runs inside the reflection, so the reflection can never recurse.
    /// </summary>
    [DisallowMultipleComponent]
    [DefaultExecutionOrder(20001)]
    public class LivePlanarReflectionDriver : MonoBehaviour
    {
        /// <summary>Weight at or below this value is treated as "off", so a slider at 0 % never
        /// renders a reflection.</summary>
        internal const float MinWeight = 0.001f;

        /// <summary>Fraction of the live camera resolution the reflection is rendered at.</summary>
        private const float ResolutionScale = 0.5f;

        /// <summary>Upper bound of the reflection target, so a 4K live does not pay a 4K mirror.</summary>
        private const int MaxTargetWidth = 1920;
        private const int MaxTargetHeight = 1080;

        /// <summary>Depth buffer bits of the reflection target; the mirror camera needs real depth
        /// so the reflection renders with correct occlusions.</summary>
        private const int TargetDepthBits = 24;

        /// <summary>Distance the oblique near plane is pushed above the floor, so geometry that sits
        /// exactly on the floor (props, foot contact shadows) cannot leak into the reflection.</summary>
        private const float ClipOffset = 0.04f;

        /// <summary>A camera at or below the floor plane has nothing to reflect.</summary>
        private const float MinCameraHeightAboveFloor = 0.01f;

        /// <summary>Number of authored mirror footprints the composite can mask out at once.</summary>
        internal const int MaxAuthoredMirrors = 4;

        /// <summary>Frames to wait for the character standing roots before falling back to 0 m.</summary>
        private const int FloorResolveAttempts = 30;

        private const string CameraName = "UmaYuPlanarReflectionCamera";
        private const string TargetName = "LivePlanarReflectionColor";

        private Camera _mirrorCamera;
        private RenderTexture _target;
        private int _targetWidth;
        private int _targetHeight;

        private float _floorY;
        private bool _floorResolved;
        private int _floorAttempts;

        private Matrix4x4 _viewProjection = Matrix4x4.identity;
        private readonly Vector4[] _mirrorRects = new Vector4[MaxAuthoredMirrors];
        private int _mirrorRectCount;
        private int _musicId;
        private bool _tracedActive;

        private static readonly UniversalRenderPipeline.SingleCameraRequest ReflectionRequest =
            new UniversalRenderPipeline.SingleCameraRequest();

        /// <summary>
        /// Returns the driver on <paramref name="owner"/>, adding it when missing. Called by
        /// <see cref="GallopImageEffect"/> so the driver lives beside the other live post-processing
        /// components of the director.
        /// </summary>
        public static LivePlanarReflectionDriver Ensure(GameObject owner)
        {
            if (owner == null)
            {
                return null;
            }

            LivePlanarReflectionDriver driver = owner.GetComponent<LivePlanarReflectionDriver>();
            return driver != null ? driver : owner.AddComponent<LivePlanarReflectionDriver>();
        }

        /// <summary>Releases every live driver and its resources when a live exits.</summary>
        public static void ReleaseAll()
        {
            LivePlanarReflectionDriver[] drivers = FindObjectsOfType<LivePlanarReflectionDriver>(true);
            for (int i = 0; i < drivers.Length; i++)
            {
                if (drivers[i] != null)
                {
                    drivers[i].ReleaseScene();
                }
            }

            LivePlanarReflectionDiagnostics.ReleaseSnapshot();
        }

        /// <summary>
        /// Renders the reflection for the current frame, or releases everything while the feature is
        /// off. Runs in <c>LateUpdate</c> so the timeline has already placed the camera and the
        /// characters for this frame.
        /// </summary>
        private void LateUpdate()
        {
            Director director = Director.instance;
            Camera baseCamera = director != null ? director.ActiveCamera : null;
            UmaYuLiveDevTools devTools = UmaYuLiveDevTools.Instance;
            bool overlaysActive = devTools != null && (devTools.XrayEnabled || devTools.SkeletonEnabled);

            bool requested = director != null
                && director._isLiveSetup
                && baseCamera != null
                && baseCamera.targetTexture == null
                && UmaYuLiveBootstrap.PlanarReflectionEnabled
                && UmaYuLiveBootstrap.PlanarReflectionWeight > MinWeight
                && !overlaysActive;

            if (!requested)
            {
                ReleaseScene();
                return;
            }

            // The characters may not be spawned on the very first requested frame; retrying must
            // not release the scene, or the attempt counter would restart every frame and the
            // reflection would never begin.
            if (!ResolveFloor(director))
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            if (!EnsureMirrorCamera(baseCamera) || !EnsureTarget(baseCamera))
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            _mirrorRectCount = director.CollectVisibleAuthoredMirrorRects(_mirrorRects, MaxAuthoredMirrors);
            _musicId = director.MusicId;

            if (!RenderReflection(baseCamera))
            {
                LivePlanarReflectionDiagnostics.Active = false;
                return;
            }

            LivePlanarReflectionDiagnostics.Publish(
                _target,
                _viewProjection,
                _floorY,
                UmaYuLiveBootstrap.PlanarReflectionWeight,
                _mirrorRects,
                _mirrorRectCount,
                _mirrorRectCount > 0,
                _targetWidth,
                _targetHeight);

            if (!_tracedActive)
            {
                _tracedActive = true;
                UmaYuTrace.Trace(UmaYuTrace.CategoryFx, _musicId, director._liveCurrentTime, "planarReflection",
                    "reflection active", "plane_y=" + _floorY.ToString("0.###")
                        + ";rt=" + _targetWidth + "x" + _targetHeight
                        + ";weight=" + UmaYuLiveBootstrap.PlanarReflectionWeight.ToString("0.###")
                        + ";authored_mirror=" + (_mirrorRectCount > 0));
            }
        }

        private void OnDestroy()
        {
            ReleaseScene();
        }

        /// <summary>
        /// Resolves the floor height once per live from the authored standing roots. A live whose
        /// characters are not spawned yet is retried for a few frames, then falls back to the
        /// documented 0 m plane instead of blocking the effect forever.
        /// </summary>
        private bool ResolveFloor(Director director)
        {
            if (_floorResolved)
            {
                return true;
            }

            if (director.TryGetCharacterStandingHeight(out float standingHeight))
            {
                _floorY = standingHeight;
                _floorResolved = true;
                LivePlanarReflectionDiagnostics.FloorSource = "characters";
                return true;
            }

            _floorAttempts++;
            if (_floorAttempts < FloorResolveAttempts)
            {
                return false;
            }

            _floorY = 0f;
            _floorResolved = true;
            LivePlanarReflectionDiagnostics.FloorSource = "fallback";
            return true;
        }

        /// <summary>Creates the hidden mirrored camera on first use.</summary>
        private bool EnsureMirrorCamera(Camera baseCamera)
        {
            if (_mirrorCamera != null)
            {
                return true;
            }

            var host = new GameObject(CameraName)
            {
                hideFlags = HideFlags.HideAndDontSave
            };
            host.transform.SetParent(transform, false);

            _mirrorCamera = host.AddComponent<Camera>();
            _mirrorCamera.enabled = false;
            _mirrorCamera.allowHDR = true;
            _mirrorCamera.allowMSAA = false;
            _mirrorCamera.clearFlags = CameraClearFlags.SolidColor;
            _mirrorCamera.stereoTargetEye = StereoTargetEyeMask.None;
            _mirrorCamera.depth = baseCamera.depth - 1f;

            UniversalAdditionalCameraData cameraData = host.AddComponent<UniversalAdditionalCameraData>();
            cameraData.renderPostProcessing = false;
            cameraData.antialiasing = AntialiasingMode.None;

            // The reflection must not touch the shared shadow atlas: URP renders shadows once per
            // frame for the first camera that asks, and a half-resolution mirror camera with an
            // oblique projection would leave its own cascade split in the atlas for the live frame.
            cameraData.renderShadows = false;

            return true;
        }

        /// <summary>Allocates (or re-allocates after a window resize) the half-resolution HDR target.</summary>
        private bool EnsureTarget(Camera baseCamera)
        {
            int width;
            int height;
            TargetSize(baseCamera, out width, out height);

            if (_target != null && _targetWidth == width && _targetHeight == height && _target.IsCreated())
            {
                return true;
            }

            ReleaseTarget();

            _target = new RenderTexture(width, height, TargetDepthBits, RenderTextureFormat.DefaultHDR)
            {
                name = TargetName,
                hideFlags = HideFlags.HideAndDontSave,
                useMipMap = false,
                autoGenerateMips = false,
                antiAliasing = 1,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            if (!_target.Create())
            {
                Debug.LogWarning("[LivePlanarReflection] the reflection target could not be created; planar reflection is skipped.");
                ReleaseTarget();
                return false;
            }

            _targetWidth = width;
            _targetHeight = height;
            _mirrorCamera.targetTexture = _target;
            return true;
        }

        /// <summary>Half of the live camera resolution, clamped to the documented 1920x1080 ceiling.</summary>
        private static void TargetSize(Camera baseCamera, out int width, out int height)
        {
            float scale = ResolutionScale;
            float rawWidth = Mathf.Max(2, baseCamera.pixelWidth) * scale;
            float rawHeight = Mathf.Max(2, baseCamera.pixelHeight) * scale;

            float clamp = Mathf.Min(1f, Mathf.Min(MaxTargetWidth / Mathf.Max(1f, rawWidth),
                MaxTargetHeight / Mathf.Max(1f, rawHeight)));
            scale *= clamp;

            width = Mathf.Max(2, Mathf.RoundToInt(Mathf.Max(2, baseCamera.pixelWidth) * scale));
            height = Mathf.Max(2, Mathf.RoundToInt(Mathf.Max(2, baseCamera.pixelHeight) * scale));
        }

        /// <summary>
        /// Mirrors the live camera about the floor plane, applies the oblique near plane and submits
        /// one reflection render into the target.
        /// </summary>
        private bool RenderReflection(Camera baseCamera)
        {
            Transform baseTransform = baseCamera.transform;
            Vector3 cameraPosition = baseTransform.position;
            if (cameraPosition.y <= _floorY + MinCameraHeightAboveFloor)
            {
                return false;
            }

            Vector3 planeNormal = Vector3.up;
            Vector3 planePoint = new Vector3(0f, _floorY, 0f);
            Vector3 forward = baseTransform.forward;
            Vector3 up = baseTransform.up;

            Transform mirrorTransform = _mirrorCamera.transform;
            mirrorTransform.position = new Vector3(cameraPosition.x, 2f * _floorY - cameraPosition.y, cameraPosition.z);
            mirrorTransform.rotation = Quaternion.LookRotation(
                new Vector3(forward.x, -forward.y, forward.z),
                new Vector3(up.x, -up.y, up.z));

            // Camera parameters first: assigning the projection matrix below overwrites them.
            _mirrorCamera.fieldOfView = baseCamera.fieldOfView;
            _mirrorCamera.aspect = baseCamera.aspect;
            _mirrorCamera.nearClipPlane = baseCamera.nearClipPlane;
            _mirrorCamera.farClipPlane = baseCamera.farClipPlane;
            _mirrorCamera.backgroundColor = baseCamera.backgroundColor;
            _mirrorCamera.cullingMask = ReflectionCullingMask(baseCamera);

            float planeD = -Vector3.Dot(planeNormal, planePoint);
            Matrix4x4 reflection = ReflectionMatrix(planeNormal, planeD);
            _mirrorCamera.worldToCameraMatrix = baseCamera.worldToCameraMatrix * reflection;
            _mirrorCamera.cullingMatrix = baseCamera.cullingMatrix * reflection;

            Matrix4x4 view = _mirrorCamera.worldToCameraMatrix;
            Vector3 clipPoint = planePoint + planeNormal * ClipOffset;
            Vector3 viewNormal = view.MultiplyVector(planeNormal);
            Vector3 viewPoint = view.MultiplyPoint(clipPoint);
            var clipPlane = new Vector4(viewNormal.x, viewNormal.y, viewNormal.z,
                -Vector3.Dot(viewPoint, viewNormal));

            Matrix4x4 projection = ObliqueProjection(baseCamera.projectionMatrix, clipPlane);
            _mirrorCamera.projectionMatrix = projection;
            _viewProjection = projection * view;

            bool previousInvert = GL.invertCulling;
            try
            {
                GL.invertCulling = !previousInvert;
                return SubmitReflectionRender();
            }
            finally
            {
                GL.invertCulling = previousInvert;
                _mirrorCamera.ResetWorldToCameraMatrix();
                _mirrorCamera.ResetProjectionMatrix();
                _mirrorCamera.ResetCullingMatrix();
            }
        }

        /// <summary>Submits the reflection through the render pipeline, falling back to
        /// <c>Camera.Render</c> when the active pipeline carries no render-request support.</summary>
        private bool SubmitReflectionRender()
        {
            ReflectionRequest.destination = _target;
            if (UnityEngine.Rendering.RenderPipeline.SupportsRenderRequest(_mirrorCamera, ReflectionRequest))
            {
                UnityEngine.Rendering.RenderPipeline.SubmitRenderRequest(_mirrorCamera, ReflectionRequest);
                return true;
            }

            _mirrorCamera.targetTexture = _target;
            _mirrorCamera.Render();
            return true;
        }

        /// <summary>Stage layers only: no UI overlay, no UI handles and no MultiCamera bank layers.</summary>
        private static int ReflectionCullingMask(Camera baseCamera)
        {
            int mask = MultiCameraBankLayers.WithoutBankLayers(baseCamera.cullingMask);
            mask &= ~LayerMask.GetMask("UI");
            mask &= ~LayerMask.GetMask("UIHandle");
            return mask;
        }

        /// <summary>Releases the target, the mirrored camera and the per-live floor cache.</summary>
        private void ReleaseScene()
        {
            if (_mirrorCamera != null)
            {
                if (_target != null)
                {
                    _mirrorCamera.targetTexture = null;
                }

                Destroy(_mirrorCamera.gameObject);
                _mirrorCamera = null;
            }

            ReleaseTarget();

            _floorResolved = false;
            _floorAttempts = 0;
            _floorY = 0f;
            _mirrorRectCount = 0;
            _tracedActive = false;
            LivePlanarReflectionDiagnostics.ReleaseSnapshot();
        }

        private void ReleaseTarget()
        {
            if (_target == null)
            {
                return;
            }

            if (_target.IsCreated())
            {
                _target.Release();
            }

            Destroy(_target);
            _target = null;
            _targetWidth = 0;
            _targetHeight = 0;
        }

        /// <summary>Reflection matrix about the plane <c>dot(normal, p) + d = 0</c>.</summary>
        private static Matrix4x4 ReflectionMatrix(Vector3 normal, float planeD)
        {
            var matrix = new Matrix4x4();
            matrix.m00 = 1f - 2f * normal.x * normal.x;
            matrix.m01 = -2f * normal.x * normal.y;
            matrix.m02 = -2f * normal.x * normal.z;
            matrix.m03 = -2f * normal.x * planeD;

            matrix.m10 = -2f * normal.y * normal.x;
            matrix.m11 = 1f - 2f * normal.y * normal.y;
            matrix.m12 = -2f * normal.y * normal.z;
            matrix.m13 = -2f * normal.y * planeD;

            matrix.m20 = -2f * normal.z * normal.x;
            matrix.m21 = -2f * normal.z * normal.y;
            matrix.m22 = 1f - 2f * normal.z * normal.z;
            matrix.m23 = -2f * normal.z * planeD;

            matrix.m30 = 0f;
            matrix.m31 = 0f;
            matrix.m32 = 0f;
            matrix.m33 = 1f;
            return matrix;
        }

        /// <summary>
        /// Builds an oblique near plane from a camera-space clip plane, so nothing below the stage
        /// floor can appear in the reflection (Lengyel's projection skew).
        /// </summary>
        private static Matrix4x4 ObliqueProjection(Matrix4x4 projection, Vector4 clipPlane)
        {
            var oblique = projection;
            Vector4 cameraSpacePlane = clipPlane;

            Vector4 q = oblique.inverse * new Vector4(
                Mathf.Sign(cameraSpacePlane.x),
                Mathf.Sign(cameraSpacePlane.y),
                1f,
                1f);

            Vector4 c = cameraSpacePlane * (2f / Vector4.Dot(cameraSpacePlane, q));
            oblique.m02 = c.x - oblique.m03;
            oblique.m12 = c.y - oblique.m13;
            oblique.m22 = c.z - oblique.m23;
            oblique.m32 = c.w - oblique.m33;
            return oblique;
        }
    }
}
