using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// Compatibility notice shown when <c>UmaYuLive.exe</c> is launched directly as a standalone
/// executable instead of being spawned by the UmaYu desktop application.
///
/// The companion player still ships the legacy UmaViewer standalone interface, which is no longer
/// maintained: it can corrupt layout/session state or make the process crash or exit. A user who
/// double-clicks the exe therefore gets a blocking modal (English only, Dark palette) offering a
/// clean exit or an explicit "continue anyway" that leaves a persistent reminder pill on screen.
///
/// Every bridge session (Live 3D / Race 3D started by UmaYu with <c>--port</c>,
/// <c>--data-path</c>, …) sets <see cref="UmaYuLiveBootstrap.IpcEnabled"/> before the first scene
/// loads, so <see cref="Spawn"/> returns immediately and no canvas, texture or callback is
/// allocated for it.
/// </summary>
public class UmaYuStandaloneNotice : MonoBehaviour
{
    // Copy is English-only by design (the notice targets a direct standalone launch, which is not
    // localized in this companion), and lives in named constants so no string is buried in layout
    // code. Keep the lines short enough to fit the card at the 1920x1080 reference resolution.
    private const string TitleText = "Compatibility Notice — Standalone Mode Unsupported";
    private const string LaunchLineText =
        "UmaYuLive.exe was launched directly, outside the UmaYu desktop application.";
    private const string RiskText =
        "The legacy standalone interface and its built-in controls are outdated and no longer " +
        "maintained. Using standalone mode may break features, corrupt the layout or saved state, " +
        "cause visual glitches, or make the application crash or exit unexpectedly.";
    private const string RecommendationText =
        "For full compatibility, stability and up-to-date Live 3D / Race 3D controls, please close " +
        "this window and launch 3D mode from inside UmaYu (umayu.exe).";
    private const string BridgeNoteText =
        "This notice only appears when the executable is opened on its own. Sessions started from " +
        "UmaYu are unaffected.";
    private const string CloseButtonText = "Close App (Recommended)";
    private const string ContinueButtonText = "Continue Anyway (Outdated Mode)";
    private const string StatusPillText = "Standalone Mode — Outdated / Unsupported";

    /// <summary>Canvas order above <c>UmaYuBootScreen</c> (20000) / editor UI, below the splash (32767).</summary>
    private const int CanvasSortingOrder = 32500;

    /// <summary>Reference resolution the card is laid out against (CanvasScaler ScaleWithScreenSize).</summary>
    private static readonly Vector2 ReferenceResolution = new Vector2(1920f, 1080f);

    private const float CardWidth = 1020f;
    private const float CardHeight = 560f;
    private const float CardPadding = 48f;
    private const float ButtonHeight = 58f;
    private const float ButtonBottomMargin = 40f;

    private static readonly Color BackdropColor = new Color(0f, 0f, 0f, 0.78f);

    private GameObject _modalRoot;
    private GameObject _statusPill;

    /// <summary>The live instance, or null when the notice is not active (bridge launch, or after it was destroyed).</summary>
    public static UmaYuStandaloneNotice Instance { get; private set; }

    /// <summary>
    /// Creates the notice once per process, after the first scene is loaded, and only for a
    /// standalone launch. A second invocation (another scene load, a re-entered play mode session)
    /// is ignored so the user's decision is never overwritten.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void Spawn()
    {
        if (UmaYuLiveBootstrap.IpcEnabled) return;
        if (Instance != null) return;

        GameObject host = new GameObject("UmaYuStandaloneNotice");
        DontDestroyOnLoad(host);
        host.AddComponent<UmaYuStandaloneNotice>();
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }

        Instance = this;
        EnsureEventSystem();
        BuildNoticeUi();
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    /// <summary>
    /// Guarantees the modal's buttons receive clicks even when the scene has no EventSystem (a
    /// failed scene bootstrap or a missing <c>Config.json</c> leaves the standalone viewer without
    /// one). The project uses the legacy Input Manager (<c>activeInputHandler = 0</c>), so
    /// <see cref="StandaloneInputModule"/> is the matching module.
    /// </summary>
    private static void EnsureEventSystem()
    {
        if (EventSystem.current != null) return;

        GameObject host = new GameObject("UmaYuStandaloneEventSystem");
        DontDestroyOnLoad(host);
        host.AddComponent<EventSystem>();
        host.AddComponent<StandaloneInputModule>();
    }

    /// <summary>Builds the blocking modal (dimmed backdrop + warning card) via the procedural UI kit.</summary>
    private void BuildNoticeUi()
    {
        Canvas canvas = gameObject.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = CanvasSortingOrder;

        CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = ReferenceResolution;
        scaler.matchWidthOrHeight = 0.5f;

        gameObject.AddComponent<GraphicRaycaster>();

        // Full-screen dim: raycast target on, so clicks can never reach the outdated UI behind.
        GameObject backdrop = UmaYuLiveUi.CreatePanel(
            transform, "Backdrop", BackdropColor, UmaYuLiveUi.GetFlatSprite());
        StretchFull(backdrop);

        GameObject card = UmaYuLiveUi.CreatePanel(
            backdrop.transform, "Card", UmaYuLiveUi.BgContent, UmaYuLiveUi.GetRoundedRectSprite(16));
        RectTransform cardRect = card.GetComponent<RectTransform>();
        cardRect.anchorMin = new Vector2(0.5f, 0.5f);
        cardRect.anchorMax = new Vector2(0.5f, 0.5f);
        cardRect.pivot = new Vector2(0.5f, 0.5f);
        cardRect.anchoredPosition = Vector2.zero;
        cardRect.sizeDelta = new Vector2(CardWidth, CardHeight);

        GameObject accentBar = UmaYuLiveUi.CreatePanel(
            card.transform, "WarningAccent", UmaYuLiveUi.Yellow, UmaYuLiveUi.GetFlatSprite());
        RectTransform accentRect = accentBar.GetComponent<RectTransform>();
        accentRect.anchorMin = new Vector2(0f, 1f);
        accentRect.anchorMax = new Vector2(1f, 1f);
        accentRect.pivot = new Vector2(0.5f, 1f);
        accentRect.offsetMin = new Vector2(0f, -6f);
        accentRect.offsetMax = new Vector2(0f, 0f);

        Text title = UmaYuLiveUi.CreateText(
            card.transform, "Title", TitleText, 32, UmaYuLiveUi.TextActive,
            FontStyle.Bold, TextAnchor.MiddleLeft);
        WrapText(title);
        StretchTop(title.gameObject, CardPadding, 44f, CardPadding, 44f);

        Text launchLine = UmaYuLiveUi.CreateText(
            card.transform, "LaunchLine", LaunchLineText, 17, UmaYuLiveUi.TextMuted,
            FontStyle.Normal, TextAnchor.MiddleLeft);
        WrapText(launchLine);
        StretchTop(launchLine.gameObject, CardPadding, 96f, CardPadding, 26f);

        Text risk = UmaYuLiveUi.CreateText(
            card.transform, "Risk", RiskText, 19, UmaYuLiveUi.TextPrimary,
            FontStyle.Normal, TextAnchor.UpperLeft);
        WrapText(risk);
        risk.lineSpacing = 1.35f;
        StretchTop(risk.gameObject, CardPadding, 146f, CardPadding, 96f);

        Text recommendation = UmaYuLiveUi.CreateText(
            card.transform, "Recommendation", RecommendationText, 19, UmaYuLiveUi.TextPrimary,
            FontStyle.Normal, TextAnchor.UpperLeft);
        WrapText(recommendation);
        recommendation.lineSpacing = 1.35f;
        StretchTop(recommendation.gameObject, CardPadding, 258f, CardPadding, 72f);

        Text bridgeNote = UmaYuLiveUi.CreateText(
            card.transform, "BridgeNote", BridgeNoteText, 16, UmaYuLiveUi.TextMuted,
            FontStyle.Normal, TextAnchor.UpperLeft);
        WrapText(bridgeNote);
        bridgeNote.lineSpacing = 1.3f;
        StretchTop(bridgeNote.gameObject, CardPadding, 344f, CardPadding, 62f);

        GameObject divider = UmaYuLiveUi.CreatePanel(
            card.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform dividerRect = divider.GetComponent<RectTransform>();
        dividerRect.anchorMin = new Vector2(0f, 1f);
        dividerRect.anchorMax = new Vector2(1f, 1f);
        dividerRect.pivot = new Vector2(0.5f, 1f);
        dividerRect.offsetMin = new Vector2(CardPadding, -424f);
        dividerRect.offsetMax = new Vector2(-CardPadding, -423f);

        float secondaryWidth = 372f;
        float primaryWidth = 340f;

        GameObject continueButton = UmaYuLiveUi.CreateButton(
            card.transform, "ContinueButton", ContinueButtonText, UmaYuLiveUi.BgControl,
            UmaYuLiveUi.TextPrimary, OnContinueAnyway, UmaYuLiveUi.GetRoundedRectSprite(8), 16);
        PlaceBottomLeft(continueButton, CardPadding, ButtonBottomMargin, secondaryWidth, ButtonHeight);

        GameObject closeButton = UmaYuLiveUi.CreateButton(
            card.transform, "CloseButton", CloseButtonText, UmaYuLiveUi.Accent,
            UmaYuLiveUi.TextActive, OnCloseApp, UmaYuLiveUi.GetRoundedRectSprite(8), 16);
        PlaceBottomLeft(
            closeButton, CardWidth - CardPadding - primaryWidth, ButtonBottomMargin, primaryWidth, ButtonHeight);

        _modalRoot = backdrop;
    }

    /// <summary>Clean exit: stops play mode in the editor, otherwise quits the player process.</summary>
    private static void OnCloseApp()
    {
        Debug.Log("[UmaYuStandaloneNotice] Close App chosen: quitting the standalone player.");
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    /// <summary>
    /// Dismisses the modal but leaves a slim, non-blocking reminder pill in the top-right corner
    /// for the rest of the standalone session, so the outdated-mode warning stays visible.
    /// </summary>
    private void OnContinueAnyway()
    {
        Debug.Log("[UmaYuStandaloneNotice] Continue Anyway chosen: standalone mode is unmaintained.");

        if (_modalRoot != null) Destroy(_modalRoot);
        _modalRoot = null;

        if (_statusPill != null) return;

        GameObject pill = UmaYuLiveUi.CreatePanel(
            transform, "StandaloneStatusPill", UmaYuLiveUi.Yellow, UmaYuLiveUi.GetRoundedRectSprite(8));
        RectTransform pillRect = pill.GetComponent<RectTransform>();
        pillRect.anchorMin = new Vector2(1f, 1f);
        pillRect.anchorMax = new Vector2(1f, 1f);
        pillRect.pivot = new Vector2(1f, 1f);
        pillRect.anchoredPosition = new Vector2(-28f, -28f);
        pillRect.sizeDelta = new Vector2(392f, 34f);

        Image pillImage = pill.GetComponent<Image>();
        if (pillImage != null) pillImage.raycastTarget = false;

        Text label = UmaYuLiveUi.CreateText(
            pill.transform, "Label", StatusPillText, 14, UmaYuLiveUi.BgRail,
            FontStyle.Bold, TextAnchor.MiddleCenter);
        RectTransform labelRect = label.rectTransform;
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = new Vector2(12f, 0f);
        labelRect.offsetMax = new Vector2(-12f, 0f);

        _statusPill = pill;
    }

    private static void StretchFull(GameObject go)
    {
        RectTransform rect = go.GetComponent<RectTransform>();
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    /// <summary>
    /// Anchors <paramref name="go"/> to the top edge of its parent and stretches it horizontally,
    /// leaving <paramref name="left"/>/<paramref name="right"/> margins and
    /// <paramref name="top"/> pixels of space above it.
    /// </summary>
    private static void StretchTop(GameObject go, float left, float top, float right, float height)
    {
        RectTransform rect = go.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(0f, 1f);
        rect.anchorMax = new Vector2(1f, 1f);
        rect.pivot = new Vector2(0.5f, 1f);
        rect.offsetMin = new Vector2(left, -(top + height));
        rect.offsetMax = new Vector2(-right, -top);
    }

    /// <summary>Anchors <paramref name="go"/> to the bottom-left corner of its parent.</summary>
    private static void PlaceBottomLeft(GameObject go, float left, float bottom, float width, float height)
    {
        RectTransform rect = go.GetComponent<RectTransform>();
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.zero;
        rect.pivot = Vector2.zero;
        rect.anchoredPosition = new Vector2(left, bottom);
        rect.sizeDelta = new Vector2(width, height);
    }

    /// <summary>Multi-line text: wrap horizontally, never clip vertically.</summary>
    private static void WrapText(Text text)
    {
        text.horizontalOverflow = HorizontalWrapMode.Wrap;
        text.verticalOverflow = VerticalWrapMode.Overflow;
    }
}
