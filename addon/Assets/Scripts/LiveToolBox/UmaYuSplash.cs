using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Custom splash overlay for UmaYu Live.
/// Replaces the default built-in Unity splash screen with a customizable
/// splash screen displaying custom background from %APPDATA%\UmaYu\unity_ui\splash.png
/// (or default Dark theme surface), UmaYu Live wordmark, loading skeleton shimmer,
/// and a modest "Made with Unity" attribution for license compliance.
/// Fades out smoothly when the main viewer catalog or Live scene is ready.
/// </summary>
public class UmaYuSplash : MonoBehaviour
{
    public static UmaYuSplash Instance { get; private set; }

    private Canvas _canvas;
    private CanvasGroup _canvasGroup;
    private RectTransform _skeletonShimmer;
    private bool _dismissing = false;
    private float _timeAlive = 0f;

    // [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Bootstrap()
    {
        // Disabled for Zero-Splash Background Preload
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
        BuildSplashUI();
    }

    private void BuildSplashUI()
    {
        // Canvas setup
        _canvas = gameObject.AddComponent<Canvas>();
        _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvas.sortingOrder = 32767;

        CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;

        gameObject.AddComponent<GraphicRaycaster>();
        _canvasGroup = gameObject.AddComponent<CanvasGroup>();
        _canvasGroup.alpha = 1f;

        // 1. Fullscreen Background Image
        GameObject bgGo = new GameObject("Background", typeof(RectTransform), typeof(Image));
        bgGo.transform.SetParent(transform, false);
        RectTransform bgRect = bgGo.GetComponent<RectTransform>();
        bgRect.anchorMin = Vector2.zero;
        bgRect.anchorMax = Vector2.one;
        bgRect.offsetMin = Vector2.zero;
        bgRect.offsetMax = Vector2.zero;

        Image bgImage = bgGo.GetComponent<Image>();
        bgImage.raycastTarget = true;

        string customSplashPath = UmaYuSharedConfig.SplashBgPath;
        Sprite customSprite = UmaYuSharedConfig.LoadSpriteFromFile(customSplashPath);
        if (customSprite != null)
        {
            bgImage.sprite = customSprite;
            bgImage.type = Image.Type.Simple;
            bgImage.preserveAspect = false;
            bgImage.color = Color.white;
        }
        else
        {
            bgImage.color = UmaYuLiveUi.BgRail;
        }

        // Vignette overlay to keep text legible on light backgrounds
        GameObject overlayGo = new GameObject("VignetteOverlay", typeof(RectTransform), typeof(Image));
        overlayGo.transform.SetParent(transform, false);
        RectTransform overlayRect = overlayGo.GetComponent<RectTransform>();
        overlayRect.anchorMin = Vector2.zero;
        overlayRect.anchorMax = Vector2.one;
        overlayRect.offsetMin = Vector2.zero;
        overlayRect.offsetMax = Vector2.zero;
        Image overlayImg = overlayGo.GetComponent<Image>();
        overlayImg.color = new Color(0f, 0f, 0f, 0.45f);
        overlayImg.raycastTarget = false;

        // 2. Center Content Container
        GameObject centerGo = new GameObject("CenterContent", typeof(RectTransform));
        centerGo.transform.SetParent(transform, false);
        RectTransform centerRect = centerGo.GetComponent<RectTransform>();
        centerRect.anchorMin = new Vector2(0.5f, 0.5f);
        centerRect.anchorMax = new Vector2(0.5f, 0.5f);
        centerRect.pivot = new Vector2(0.5f, 0.5f);
        centerRect.sizeDelta = new Vector2(600, 200);

        // Wordmark: UMAYU LIVE
        Text titleText = UmaYuLiveUi.CreateText(
            centerGo.transform,
            "Wordmark",
            "UMAYU LIVE",
            44,
            UmaYuLiveUi.TextActive,
            FontStyle.Bold,
            TextAnchor.MiddleCenter
        );
        RectTransform titleRect = titleText.rectTransform;
        titleRect.anchorMin = new Vector2(0.5f, 0.65f);
        titleRect.anchorMax = new Vector2(0.5f, 0.65f);
        titleRect.pivot = new Vector2(0.5f, 0.5f);
        titleRect.sizeDelta = new Vector2(600, 60);

        // Subtitle
        Text subText = UmaYuLiveUi.CreateText(
            centerGo.transform,
            "Subtitle",
            "Winning Live Stage Viewer & 3D Concert Experience",
            14,
            UmaYuLiveUi.TextMuted,
            FontStyle.Normal,
            TextAnchor.MiddleCenter
        );
        RectTransform subRect = subText.rectTransform;
        subRect.anchorMin = new Vector2(0.5f, 0.42f);
        subRect.anchorMax = new Vector2(0.5f, 0.42f);
        subRect.pivot = new Vector2(0.5f, 0.5f);
        subRect.sizeDelta = new Vector2(600, 28);

        // 3. Skeleton Loading Indicator bar
        GameObject skeletonTrack = UmaYuLiveUi.CreatePanel(centerGo.transform, "SkeletonTrack", UmaYuLiveUi.BgControl, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform trackRect = skeletonTrack.GetComponent<RectTransform>();
        trackRect.anchorMin = new Vector2(0.5f, 0.2f);
        trackRect.anchorMax = new Vector2(0.5f, 0.2f);
        trackRect.pivot = new Vector2(0.5f, 0.5f);
        trackRect.sizeDelta = new Vector2(260, 6);

        // Shimmer fill
        GameObject shimmerGo = UmaYuLiveUi.CreatePanel(skeletonTrack.transform, "SkeletonShimmer", UmaYuLiveUi.Accent, UmaYuLiveUi.GetRoundedRectSprite(4));
        _skeletonShimmer = shimmerGo.GetComponent<RectTransform>();
        _skeletonShimmer.anchorMin = new Vector2(0f, 0f);
        _skeletonShimmer.anchorMax = new Vector2(0f, 1f);
        _skeletonShimmer.pivot = new Vector2(0.5f, 0.5f);
        _skeletonShimmer.sizeDelta = new Vector2(80, 0);

        // 4. Footer Attribution: "Made with Unity"
        GameObject footerGo = new GameObject("Footer", typeof(RectTransform));
        footerGo.transform.SetParent(transform, false);
        RectTransform footerRect = footerGo.GetComponent<RectTransform>();
        footerRect.anchorMin = new Vector2(0.5f, 0f);
        footerRect.anchorMax = new Vector2(0.5f, 0f);
        footerRect.pivot = new Vector2(0.5f, 0f);
        footerRect.anchoredPosition = new Vector2(0, 28);
        footerRect.sizeDelta = new Vector2(400, 30);

        Text footerText = UmaYuLiveUi.CreateText(
            footerGo.transform,
            "Attribution",
            "Made with Unity",
            12,
            new Color(UmaYuLiveUi.TextMuted.r, UmaYuLiveUi.TextMuted.g, UmaYuLiveUi.TextMuted.b, 0.7f),
            FontStyle.Normal,
            TextAnchor.MiddleCenter
        );
        RectTransform footerTextRect = footerText.rectTransform;
        footerTextRect.anchorMin = Vector2.zero;
        footerTextRect.anchorMax = Vector2.one;
        footerTextRect.offsetMin = Vector2.zero;
        footerTextRect.offsetMax = Vector2.zero;
    }

    private void Update()
    {
        _timeAlive += Time.unscaledDeltaTime;

        if (_skeletonShimmer != null)
        {
            float pingPong = Mathf.PingPong(_timeAlive * 1.6f, 1f);
            float xPos = Mathf.Lerp(20f, 240f, pingPong);
            _skeletonShimmer.anchoredPosition = new Vector2(xPos, 0f);
        }

        if (_timeAlive > 15f && !_dismissing)
        {
            Dismiss();
        }
    }

    public static void Dismiss()
    {
        if (Instance == null || Instance._dismissing) return;
        Instance.StartCoroutine(Instance.DismissCoroutine());
    }

    private IEnumerator DismissCoroutine()
    {
        _dismissing = true;
        // Keep splash visible for at least 1.0 second so the brand splash is clean and discernible
        while (_timeAlive < 1.0f)
        {
            yield return null;
        }

        float duration = 0.35f;
        float elapsed = 0f;

        while (elapsed < duration)
        {
            elapsed += Time.unscaledDeltaTime;
            float t = Mathf.Clamp01(elapsed / duration);
            if (_canvasGroup != null)
            {
                _canvasGroup.alpha = Mathf.Lerp(1f, 0f, t);
            }
            yield return null;
        }

        Destroy(gameObject);
        Instance = null;
    }
}
