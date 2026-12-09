using Gallop.Live.Cutt;
using UnityEngine;
using UnityEngine.UI;

namespace Gallop.Live
{
    /// <summary>Full-screen authored fade overlay for the CUTT <c>fadeKeys</c> track. One
    /// screen-space canvas draws a single white texture quad above the stage and above the
    /// post-film layers; the canvas is disabled while the authored fade is fully transparent, so a
    /// song without a fade draws nothing per frame.</summary>
    public class LiveFadeOverlay : MonoBehaviour
    {
        private const string RootName = "LiveFadeOverlay";
        private const string CanvasName = "LiveFadeCanvas";
        private const string ImageName = "RawImage_Fade";

        /// <summary>Above the post-film layers (2990) and the UV movie layer (3000) so the
        /// authored end fade covers the whole frame.</summary>
        private const int SortingOrder = 4000;

        private const float InvisibleAlpha = 0.001f;

        private Canvas _canvas;
        private RawImage _image;

        /// <summary>Builds the overlay under the live root and hides it; the authored track decides
        /// when it becomes visible.</summary>
        public static LiveFadeOverlay Create(Transform parent)
        {
            var root = new GameObject(RootName);
            root.transform.SetParent(parent, false);
            return root.AddComponent<LiveFadeOverlay>();
        }

        /// <summary>Applies one evaluated fade key. An inactive key hides the canvas instead of
        /// drawing a fully transparent quad.</summary>
        public void Apply(in FadeUpdateInfo updateInfo)
        {
            Color color = updateInfo.active ? updateInfo.color : new Color(updateInfo.color.r, updateInfo.color.g, updateInfo.color.b, 0f);
            if (_image != null)
            {
                _image.color = color;
            }

            bool visible = color.a > InvisibleAlpha;
            if (_canvas != null && _canvas.gameObject.activeSelf != visible)
            {
                _canvas.gameObject.SetActive(visible);
            }
        }

        /// <summary>Drops every authored fade state; called when the live ends or the overlay is
        /// disabled so the next song starts from a clear frame.</summary>
        public void Clear()
        {
            if (_image != null)
            {
                _image.color = new Color(0f, 0f, 0f, 0f);
            }

            if (_canvas != null && _canvas.gameObject.activeSelf)
            {
                _canvas.gameObject.SetActive(false);
            }
        }

        private void Awake()
        {
            BuildCanvas();
            Clear();
        }

        private void BuildCanvas()
        {
            if (_canvas != null)
            {
                return;
            }

            var canvasObject = new GameObject(CanvasName);
            canvasObject.transform.SetParent(transform, false);

            _canvas = canvasObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = SortingOrder;

            var imageObject = new GameObject(ImageName);
            imageObject.transform.SetParent(canvasObject.transform, false);

            _image = imageObject.AddComponent<RawImage>();
            _image.texture = Texture2D.whiteTexture;
            _image.raycastTarget = false;

            RectTransform rect = _image.rectTransform;
            rect.anchorMin = Vector2.zero;
            rect.anchorMax = Vector2.one;
            rect.offsetMin = Vector2.zero;
            rect.offsetMax = Vector2.zero;
        }
    }
}
