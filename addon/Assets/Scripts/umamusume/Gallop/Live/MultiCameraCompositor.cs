using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Gallop.Live
{
    /// <summary>
    /// One MultiCamera bank handed to <see cref="MultiCameraCompositor"/> for the current frame.
    /// A full-screen crossfade overlay covers the whole viewport; a split-screen bank declares the
    /// region it owns, and its camera renders its own authored view into a region-sized texture so
    /// the panel keeps the authored framing instead of a slice of the full-frame image.
    /// </summary>
    public struct MultiCameraOverlay
    {
        /// <summary>Authored bank index (index into the cutt multi-camera tracks).</summary>
        public int Bank;

        /// <summary>Bank camera posed by the timeline at this frame.</summary>
        public Camera Camera;

        /// <summary>Blend alpha of the bank over the main camera image (1 = opaque).</summary>
        public float Alpha;

        /// <summary>Culling mask the bank renders with (main layers + its own bank layer), or zero
        /// to mirror the main camera mask exactly.</summary>
        public int CullingMask;

        /// <summary>Viewport region the bank owns, in 0..1 units with the origin at the bottom left.</summary>
        public Rect Panel;

        /// <summary>Divider edges of the panel: 1 left, 2 right, 4 bottom, 8 top (0 = no divider).</summary>
        public int DividerEdges;

        /// <summary>Side of the frame the mask keeps: +1 right/bottom, -1 left/top, 0 unused.</summary>
        public float MaskAxisX;

        /// <summary>Vertical counterpart of <see cref="MaskAxisX"/>, used by corner masks.</summary>
        public float MaskAxisY;

        /// <summary>True for the rotated custom mask, which cuts a full-frame quad with a half-plane.</summary>
        public bool MaskRotated;

        /// <summary>Divider direction of a rotated mask in degrees from the horizontal axis.</summary>
        public float MaskRoll;

        /// <summary>Divider position of a rotated mask in viewport units.</summary>
        public Vector2 MaskCenter;

        /// <summary>True when the authored key draws a coloured divider along the cut edge.</summary>
        public bool LineEnabled;

        /// <summary>Divider thickness in pixels.</summary>
        public float LineWidth;

        /// <summary>Authored divider colour.</summary>
        public Color LineColor;
    }

    /// <summary>
    /// Composites CUTT MultiCamera banks over the main camera image. A bank whose authored
    /// <c>fadeTime</c> crossfade is running, or whose key authors a split-screen mask, renders into
    /// its own render texture and is drawn on a screen-space quad ordered below the post-film
    /// colour layers, so the authored colour/vignette pass keeps covering the composited frame.
    /// Split-screen banks render at the size of their own panel, which preserves the authored
    /// framing (a full-frame render cut down to the panel would show a slice of the shot).
    /// Cameras and textures are allocated per active bank and released as soon as the bank leaves
    /// the frame: outside a crossfade or split-screen window no secondary camera, no render
    /// texture and no overlay object is alive.
    /// </summary>
    public sealed class MultiCameraCompositor : MonoBehaviour
    {
        private const string CanvasName = "MultiCameraCompositeCanvas";
        private const string ImageName = "RawImage_MultiCamera";
        private const string ShaderName = "MultiCameraComposite";

        /// <summary>Below the post-film colour layers (2990) and above the 3D stage draw.</summary>
        private const int SortingOrder = 2980;

        private const int TextureDepth = 24;
        private const int MinTextureSize = 16;

        /// <summary>
        /// Format of the bank composite target. A bank renders the same tonemapped, display-space
        /// image the backbuffer presents, and the quad blends that image in display space, so an
        /// 8-bit sRGB target is the parity choice: an HDR target would hand the dissolve HDR values
        /// the LDR blend cannot reproduce and pops the exposure at the hand-over to the main camera.
        /// </summary>
        private const RenderTextureFormat CompositeFormat = RenderTextureFormat.ARGB32;

        /// <summary>Below this a bank contributes nothing, so its camera and texture are released.</summary>
        private const float MinVisibleAlpha = 0.001f;

        /// <summary>Sub-pixel ramp on the rotated mask edge, in pixels.</summary>
        private const float MaskSoftness = 1f;

        /// <summary>Sub-pixel ramp on the authored divider line edges, in pixels.</summary>
        private const float LineSoftness = 1f;

        private sealed class Overlay
        {
            public int Bank;
            public Camera Camera;
            public RenderTexture Texture;
            public RawImage Image;
            public Material Material;
        }

        private readonly List<Overlay> _overlays = new List<Overlay>();
        private Canvas _canvas;
        private int _activeCount;
        private int _primaryBank = -1;
        private float _primaryAlpha;

        /// <summary>True while at least one bank quad is drawing over the main camera image.</summary>
        public bool IsActive => _activeCount > 0;

        /// <summary>Number of banks composited over the main camera at this frame.</summary>
        public int ActiveOverlayCount => _activeCount;

        /// <summary>First bank index composited over the main camera, or -1 when inactive.</summary>
        public int ActiveBank => _activeCount > 0 ? _primaryBank : -1;

        /// <summary>Blend alpha of the first composited bank (0 = main camera only).</summary>
        public float Alpha => _activeCount > 0 ? _primaryAlpha : 0f;

        /// <summary>Pixel size of the first composite texture, or zero while nothing is composited.</summary>
        public Vector2Int TextureSize
        {
            get
            {
                RenderTexture texture = _activeCount > 0 ? _overlays[0].Texture : null;
                return texture != null ? new Vector2Int(texture.width, texture.height) : Vector2Int.zero;
            }
        }

        /// <summary>Format of the first composite texture, for the `camera_debug` payload.</summary>
        public string TextureFormatName => _activeCount > 0 ? CompositeFormat.ToString() : "none";

        /// <summary>Clear state the active bank camera renders with, for the `camera_debug` payload.</summary>
        public string ClearStateName
        {
            get
            {
                Camera camera = _activeCount > 0 ? _overlays[0].Camera : null;
                return camera != null ? camera.clearFlags.ToString() : "none";
            }
        }

        /// <summary>Background colour the active bank camera clears to, for the `camera_debug` payload.</summary>
        public Color ClearColor
        {
            get
            {
                Camera camera = _activeCount > 0 ? _overlays[0].Camera : null;
                return camera != null ? camera.backgroundColor : Color.clear;
            }
        }

        /// <summary>True when the active bank camera renders with the URP post-processing stack on.</summary>
        public bool PostProcessingEnabled
        {
            get
            {
                if (_activeCount <= 0 || _overlays[0].Camera == null)
                {
                    return false;
                }

                UniversalAdditionalCameraData data =
                    _overlays[0].Camera.GetComponent<UniversalAdditionalCameraData>();
                return data != null && data.renderPostProcessing;
            }
        }

        /// <summary>Builds the overlay root under the live root and leaves it empty until needed.</summary>
        public static MultiCameraCompositor Create(Transform parent)
        {
            var root = new GameObject("MultiCameraCompositor");
            root.transform.SetParent(parent, false);
            return root.AddComponent<MultiCameraCompositor>();
        }

        /// <summary>
        /// Draws the given banks over the main camera image for this frame, in list order
        /// (full-screen crossfades first, then the split-screen banks by authored index). Banks
        /// missing from the list, or no longer visible, release their camera and texture.
        /// </summary>
        public void Show(IReadOnlyList<MultiCameraOverlay> overlays)
        {
            int count = overlays != null ? overlays.Count : 0;
            int visible = 0;
            for (int i = 0; i < count; i++)
            {
                if (overlays[i].Camera != null && overlays[i].Alpha > MinVisibleAlpha)
                {
                    visible++;
                }
            }

            if (visible == 0)
            {
                Hide();
                return;
            }

            EnsureCanvas();

            _activeCount = 0;
            _primaryBank = -1;
            _primaryAlpha = 0f;

            for (int i = 0; i < count; i++)
            {
                MultiCameraOverlay overlay = overlays[i];
                if (overlay.Camera == null || overlay.Alpha <= MinVisibleAlpha)
                {
                    continue;
                }

                Overlay entry = EnsureOverlay(overlay.Bank);
                if (entry == null)
                {
                    continue;
                }

                Apply(entry, overlay, _activeCount);
                _activeCount++;

                if (_primaryBank < 0)
                {
                    _primaryBank = overlay.Bank;
                    _primaryAlpha = overlay.Alpha;
                }
            }

            if (_activeCount == 0)
            {
                Hide();
                return;
            }

            ReleaseUnused(overlays);
        }

        /// <summary>
        /// Stops compositing: every bank camera goes back to a disabled, screen-free state, the
        /// quads are hidden and all composite textures are released, so a song outside a crossfade
        /// or split-screen window holds no secondary camera and no render texture at all.
        /// </summary>
        public void Hide()
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                Overlay entry = _overlays[i];
                ReleaseCamera(entry);
                ReleaseTexture(entry);
                if (entry.Image != null)
                {
                    entry.Image.enabled = false;
                }
            }

            _activeCount = 0;
            _primaryBank = -1;
            _primaryAlpha = 0f;

            if (_canvas != null && _canvas.gameObject.activeSelf)
            {
                _canvas.gameObject.SetActive(false);
            }
        }

        private void OnDestroy()
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                Overlay entry = _overlays[i];
                ReleaseCamera(entry);
                ReleaseTexture(entry);
                if (entry.Material != null)
                {
                    Destroy(entry.Material);
                }
            }

            _overlays.Clear();
        }

        /// <summary>Finds the entry for a bank, creating its quad and material on demand.</summary>
        private Overlay EnsureOverlay(int bank)
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                if (_overlays[i].Bank == bank)
                {
                    return _overlays[i];
                }
            }

            Shader shader = Resources.Load<Shader>(ShaderName);
            if (shader == null)
            {
                return null;
            }

            var imageObject = new GameObject(ImageName + "_" + bank);
            imageObject.transform.SetParent(_canvas.transform, false);

            var image = imageObject.AddComponent<RawImage>();
            image.raycastTarget = false;
            image.material = new Material(shader) { name = "MultiCameraComposite_" + bank };

            var entry = new Overlay
            {
                Bank = bank,
                Image = image,
                Material = image.material
            };
            _overlays.Add(entry);
            return entry;
        }

        /// <summary>
        /// Applies one overlay to its entry: renders the bank at the size of its panel, lays the
        /// quad over that panel and hands the authored divider to the material.
        /// </summary>
        private static void Apply(Overlay entry, MultiCameraOverlay overlay, int order)
        {
            Rect panel = overlay.MaskRotated ? new Rect(0f, 0f, 1f, 1f) : ClampPanel(overlay.Panel);
            Vector2Int size = PanelPixelSize(panel);
            EnsureTexture(entry, size);

            entry.Camera = overlay.Camera;
            MirrorMainCamera(overlay.Camera, overlay.CullingMask);
            overlay.Camera.rect = new Rect(0f, 0f, 1f, 1f);
            overlay.Camera.targetTexture = entry.Texture;
            overlay.Camera.enabled = true;

            RectTransform rect = entry.Image.rectTransform;
            rect.anchorMin = new Vector2(panel.xMin, panel.yMin);
            rect.anchorMax = new Vector2(panel.xMax, panel.yMax);
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
            rect.pivot = new Vector2(0.5f, 0.5f);

            entry.Image.texture = entry.Texture;
            entry.Image.color = new Color(1f, 1f, 1f, Mathf.Clamp01(overlay.Alpha));
            entry.Image.enabled = true;
            entry.Image.transform.SetSiblingIndex(order);

            Material material = entry.Material;
            material.SetVector("_QuadSize", new Vector4(size.x, size.y, 0f, 0f));
            material.SetFloat("_LineEdges", overlay.LineEnabled ? overlay.DividerEdges : 0);
            material.SetFloat("_LineWidth", overlay.LineEnabled ? overlay.LineWidth : 0f);
            material.SetColor("_LineColor", overlay.LineColor);
            material.SetFloat("_LineSoftness", LineSoftness);
            material.SetFloat("_MaskRotated", overlay.MaskRotated ? 1f : 0f);
            material.SetFloat("_MaskRoll", overlay.MaskRoll);
            material.SetVector("_MaskCenter", new Vector4(overlay.MaskCenter.x, overlay.MaskCenter.y, 0f, 0f));
            material.SetFloat("_MaskSoftness", MaskSoftness);
        }

        /// <summary>Releases every entry whose bank is absent from the current overlay list.</summary>
        private void ReleaseUnused(IReadOnlyList<MultiCameraOverlay> overlays)
        {
            int count = overlays != null ? overlays.Count : 0;
            for (int i = 0; i < _overlays.Count; i++)
            {
                Overlay entry = _overlays[i];
                bool used = false;
                for (int j = 0; j < count; j++)
                {
                    if (overlays[j].Bank == entry.Bank && overlays[j].Camera != null &&
                        overlays[j].Alpha > MinVisibleAlpha)
                    {
                        used = true;
                        break;
                    }
                }

                if (used)
                {
                    continue;
                }

                ReleaseCamera(entry);
                ReleaseTexture(entry);
                if (entry.Image != null)
                {
                    entry.Image.enabled = false;
                }
            }
        }

        private static void ReleaseCamera(Overlay entry)
        {
            if (entry.Camera != null)
            {
                entry.Camera.targetTexture = null;
                entry.Camera.enabled = false;
            }

            entry.Camera = null;
        }

        private static void ReleaseTexture(Overlay entry)
        {
            if (entry.Texture == null)
            {
                return;
            }

            entry.Texture.Release();
            Destroy(entry.Texture);
            entry.Texture = null;
        }

        /// <summary>Creates the overlay canvas on first use and keeps it enabled while it is used.</summary>
        private void EnsureCanvas()
        {
            if (_canvas == null)
            {
                var canvasObject = new GameObject(CanvasName);
                canvasObject.transform.SetParent(transform, false);

                _canvas = canvasObject.AddComponent<Canvas>();
                _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                _canvas.sortingOrder = SortingOrder;
            }

            if (!_canvas.gameObject.activeSelf)
            {
                _canvas.gameObject.SetActive(true);
            }
        }

        /// <summary>
        /// Keeps the composite texture of one bank at the size of its panel. A fresh target is
        /// cleared before it is handed to the camera, so uninitialized VRAM can never be sampled by
        /// the quad on the first frame of a fade or a split-screen window.
        /// </summary>
        private static void EnsureTexture(Overlay entry, Vector2Int size)
        {
            if (entry.Texture != null && entry.Texture.width == size.x && entry.Texture.height == size.y)
            {
                return;
            }

            ReleaseTexture(entry);
            entry.Texture = new RenderTexture(size.x, size.y, TextureDepth, CompositeFormat, RenderTextureReadWrite.sRGB)
            {
                name = "MultiCameraCompositeRT_" + entry.Bank,
                filterMode = FilterMode.Bilinear
            };
            entry.Texture.Create();

            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = entry.Texture;
            GL.Clear(true, true, Color.black);
            RenderTexture.active = previous;
        }

        /// <summary>Clamps an authored panel into the viewport and keeps it at least one pixel wide.</summary>
        private static Rect ClampPanel(Rect panel)
        {
            float minX = Mathf.Clamp01(panel.xMin);
            float minY = Mathf.Clamp01(panel.yMin);
            float maxX = Mathf.Clamp01(panel.xMax);
            float maxY = Mathf.Clamp01(panel.yMax);
            return new Rect(minX, minY, Mathf.Max(0f, maxX - minX), Mathf.Max(0f, maxY - minY));
        }

        /// <summary>Pixel size of one panel at the current screen resolution.</summary>
        private static Vector2Int PanelPixelSize(Rect panel)
        {
            int width = Mathf.Max(MinTextureSize, Mathf.RoundToInt(Screen.width * Mathf.Max(panel.width, 0.01f)));
            int height = Mathf.Max(MinTextureSize, Mathf.RoundToInt(Screen.height * Mathf.Max(panel.height, 0.01f)));
            return new Vector2Int(width, height);
        }

        /// <summary>
        /// Mirrors the rendering state of the camera being replaced onto a bank camera so the bank
        /// image matches the frame it is composited over. The clear state is resolved explicitly
        /// instead of being copied verbatim, because a copied <c>Skybox</c> flag without an assigned
        /// skybox would clear the target to the inherited LiveScene background (a debug green with
        /// alpha 0). The URP camera data is mirrored too, so the bank runs the same render type,
        /// post-processing stack, volume layers and NaN guard as the main camera and the hand-over
        /// at the end of a fade has no exposure or colour pop. A bank layer mask (main layers plus
        /// the bank's own layer) is applied when the song authors stage objects into MultiCamera
        /// banks, so each panel only shows the props its keys name.
        /// </summary>
        private static void MirrorMainCamera(Camera bankCamera, int cullingMask)
        {
            Director director = Director.instance;
            Camera mainCamera = director != null ? director.ActiveCamera : Camera.main;
            if (mainCamera == null || ReferenceEquals(mainCamera, bankCamera))
            {
                return;
            }

            ApplyClearState(bankCamera, mainCamera);
            bankCamera.cullingMask = cullingMask != 0 ? cullingMask : mainCamera.cullingMask;
            bankCamera.allowHDR = mainCamera.allowHDR;
            bankCamera.allowMSAA = mainCamera.allowMSAA;
            MirrorCameraData(bankCamera, mainCamera);
        }

        /// <summary>
        /// Gives the bank camera a deterministic per-frame clear state. URP draws a skybox only when
        /// <see cref="RenderSettings.skybox"/> is assigned, which is why the Skybox flag is kept only
        /// in that case; otherwise the bank clears to opaque black, so the composite target always
        /// starts from a known opaque colour instead of the inherited debug background and additive
        /// particle shaders that write low alpha cannot punch transparent holes into the dissolve.
        /// </summary>
        private static void ApplyClearState(Camera bankCamera, Camera mainCamera)
        {
            if (RenderSettings.skybox != null)
            {
                bankCamera.clearFlags = CameraClearFlags.Skybox;
                bankCamera.backgroundColor = mainCamera.backgroundColor;
                return;
            }

            bankCamera.clearFlags = CameraClearFlags.SolidColor;
            bankCamera.backgroundColor = new Color(0f, 0f, 0f, 1f);
        }

        /// <summary>
        /// Mirrors the URP camera data of the main camera onto the bank camera. The bank always
        /// renders as a base camera into its own target (an overlay camera would composite over the
        /// target's previous contents instead of clearing it), evaluates the same volume layers and
        /// post-processing switch, asks for the same depth/opaque helper textures, and stops NaN
        /// colour from reaching the composite quad.
        /// </summary>
        private static void MirrorCameraData(Camera bankCamera, Camera mainCamera)
        {
            UniversalAdditionalCameraData bankData = bankCamera.GetComponent<UniversalAdditionalCameraData>();
            if (bankData == null)
            {
                bankData = bankCamera.gameObject.AddComponent<UniversalAdditionalCameraData>();
            }

            UniversalAdditionalCameraData mainData = mainCamera.GetComponent<UniversalAdditionalCameraData>();
            bankData.renderType = CameraRenderType.Base;
            bankData.stopNaN = true;
            if (mainData == null)
            {
                return;
            }

            bankData.renderPostProcessing = mainData.renderPostProcessing;
            bankData.volumeLayerMask = mainData.volumeLayerMask;
            bankData.volumeTrigger = mainData.volumeTrigger;
            bankData.requiresDepthOption = mainData.requiresDepthOption;
            bankData.requiresColorOption = mainData.requiresColorOption;
        }
    }
}
