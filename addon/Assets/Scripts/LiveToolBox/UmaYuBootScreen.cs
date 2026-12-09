using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Modern 4-column Boot & Asset Loading Screen for UmaYu Live.
/// Replaces the legacy LoadingProgressPanel with a full Dark-theme 4-column layout:
/// - Column 1: Rail with active UmaYu Live brand indicator.
/// - Column 2: Sidebar showing initialization and asset loading steps with live progress checkmarks.
/// - Column 3: Main stage area with a large empty state or custom background (%APPDATA%\UmaYu\unity_ui\boot.png),
///   plus a sleek progress bar and skeleton shimmer.
/// - Column 4: Session info (mode, target song, IPC port, game region, engine version).
/// Automatically fades out when catalog/stage initialization completes or entering Live scene.
/// </summary>
public class UmaYuBootScreen : MonoBehaviour
{
    public static UmaYuBootScreen Instance { get; private set; }

    private Canvas _canvas;
    private CanvasGroup _canvasGroup;
    private RectTransform _progressFill;
    private RectTransform _progressShimmer;
    private Text _detailText;
    private Text _percentText;
    private Image _bgCustomImage;
    private GameObject _emptyStateContainer;

    private readonly List<StepItemView> _stepViews = new List<StepItemView>();
    private bool _dismissing = false;
    private float _timeAlive = 0f;
    private float _currentProgress = 0f;
    private float _targetProgress = 0f;

    private class StepItemView
    {
        public GameObject Root;
        public Text IconText;
        public Text LabelText;
        public Image Background;
    }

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
        BuildBootScreenUI();
    }

    private void BuildBootScreenUI()
    {
        // 1. Canvas Setup (sortingOrder 20000, under Splash 32767, above regular UI)
        _canvas = gameObject.AddComponent<Canvas>();
        _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        _canvas.sortingOrder = 20000;

        CanvasScaler scaler = gameObject.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;

        gameObject.AddComponent<GraphicRaycaster>();
        _canvasGroup = gameObject.AddComponent<CanvasGroup>();
        _canvasGroup.alpha = 1f;

        // 2. Fullscreen Dark Root
        GameObject root = UmaYuLiveUi.CreatePanel(transform, "Root", new Color32(0x11, 0x12, 0x14, 0xFF), UmaYuLiveUi.GetFlatSprite());
        RectTransform rootRect = root.GetComponent<RectTransform>();
        rootRect.anchorMin = Vector2.zero;
        rootRect.anchorMax = Vector2.one;
        rootRect.sizeDelta = Vector2.zero;

        // ============================================================
        // COLUMN 1: RAIL (72px, #1e1f22)
        // ============================================================
        GameObject rail = UmaYuLiveUi.CreatePanel(root.transform, "Rail", UmaYuLiveUi.BgRail, UmaYuLiveUi.GetFlatSprite());
        RectTransform railRect = rail.GetComponent<RectTransform>();
        railRect.anchorMin = new Vector2(0f, 0f);
        railRect.anchorMax = new Vector2(0f, 1f);
        railRect.pivot = new Vector2(0f, 0.5f);
        railRect.anchoredPosition = Vector2.zero;
        railRect.sizeDelta = new Vector2(72, 0);

        // Right divider
        GameObject railDivider = UmaYuLiveUi.CreatePanel(rail.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform railDivRect = railDivider.GetComponent<RectTransform>();
        railDivRect.anchorMin = new Vector2(1f, 0f);
        railDivRect.anchorMax = new Vector2(1f, 1f);
        railDivRect.sizeDelta = new Vector2(1, 0);
        railDivRect.anchoredPosition = Vector2.zero;

        // Active pill on left
        GameObject brandPill = UmaYuLiveUi.CreatePanel(rail.transform, "BrandPill", UmaYuLiveUi.TextActive, UmaYuLiveUi.GetRoundedRectSprite(2));
        RectTransform brandPillRect = brandPill.GetComponent<RectTransform>();
        brandPillRect.anchorMin = new Vector2(0f, 1f);
        brandPillRect.anchorMax = new Vector2(0f, 1f);
        brandPillRect.pivot = new Vector2(0f, 1f);
        brandPillRect.anchoredPosition = new Vector2(0, -20);
        brandPillRect.sizeDelta = new Vector2(4, 38);

        // Circular Brand Icon (YU / LIVE)
        GameObject brandIcon = UmaYuLiveUi.CreatePanel(rail.transform, "BrandIcon", UmaYuLiveUi.Accent, UmaYuLiveUi.GetCircleSprite());
        RectTransform brandIconRect = brandIcon.GetComponent<RectTransform>();
        brandIconRect.anchorMin = new Vector2(0.5f, 1f);
        brandIconRect.anchorMax = new Vector2(0.5f, 1f);
        brandIconRect.pivot = new Vector2(0.5f, 1f);
        brandIconRect.anchoredPosition = new Vector2(0, -16);
        brandIconRect.sizeDelta = new Vector2(46, 46);

        Text brandText = UmaYuLiveUi.CreateText(brandIcon.transform, "BrandLabel", "YU", 16, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleCenter);
        brandText.rectTransform.anchorMin = Vector2.zero;
        brandText.rectTransform.anchorMax = Vector2.one;
        brandText.rectTransform.sizeDelta = Vector2.zero;

        // Decorative Rail Icons
        CreateRailDecorativeIcon(rail.transform, "LiveIcon", "🎵", -74);
        CreateRailDecorativeIcon(rail.transform, "SettingsIcon", "⚙️", -124);

        // ============================================================
        // COLUMN 2: SIDEBAR (260px, left: 72px, #2b2d31)
        // ============================================================
        GameObject sidebar = UmaYuLiveUi.CreatePanel(root.transform, "Sidebar", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        RectTransform sidebarRect = sidebar.GetComponent<RectTransform>();
        sidebarRect.anchorMin = new Vector2(0f, 0f);
        sidebarRect.anchorMax = new Vector2(0f, 1f);
        sidebarRect.pivot = new Vector2(0f, 0.5f);
        sidebarRect.anchoredPosition = new Vector2(72, 0);
        sidebarRect.sizeDelta = new Vector2(260, 0);

        // Right divider
        GameObject sideDivider = UmaYuLiveUi.CreatePanel(sidebar.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform sideDivRect = sideDivider.GetComponent<RectTransform>();
        sideDivRect.anchorMin = new Vector2(1f, 0f);
        sideDivRect.anchorMax = new Vector2(1f, 1f);
        sideDivRect.sizeDelta = new Vector2(1, 0);
        sideDivRect.anchoredPosition = Vector2.zero;

        // Header
        Text sideHeader = UmaYuLiveUi.CreateText(sidebar.transform, "Header", "TIẾN TRÌNH KHỞI TẠO", 12, UmaYuLiveUi.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform sideHeadRect = sideHeader.rectTransform;
        sideHeadRect.anchorMin = new Vector2(0f, 1f);
        sideHeadRect.anchorMax = new Vector2(1f, 1f);
        sideHeadRect.pivot = new Vector2(0f, 1f);
        sideHeadRect.anchoredPosition = new Vector2(16, -18);
        sideHeadRect.sizeDelta = new Vector2(-32, 22);

        Text sideSub = UmaYuLiveUi.CreateText(sidebar.transform, "SubHeader", "Nạp dữ liệu & sân khấu 3D", 11, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        RectTransform sideSubRect = sideSub.rectTransform;
        sideSubRect.anchorMin = new Vector2(0f, 1f);
        sideSubRect.anchorMax = new Vector2(1f, 1f);
        sideSubRect.pivot = new Vector2(0f, 1f);
        sideSubRect.anchoredPosition = new Vector2(16, -40);
        sideSubRect.sizeDelta = new Vector2(-32, 18);

        GameObject headerDiv = UmaYuLiveUi.CreatePanel(sidebar.transform, "HeaderDiv", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform hDivRect = headerDiv.GetComponent<RectTransform>();
        hDivRect.anchorMin = new Vector2(0f, 1f);
        hDivRect.anchorMax = new Vector2(1f, 1f);
        hDivRect.pivot = new Vector2(0.5f, 1f);
        hDivRect.anchoredPosition = new Vector2(0, -66);
        hDivRect.sizeDelta = new Vector2(-24, 1);

        // Step list
        BuildStepList(sidebar.transform);

        // ============================================================
        // COLUMN 4: RIGHT SIDEBAR (260px, right: 0, #2b2d31)
        // ============================================================
        GameObject rightSidebar = UmaYuLiveUi.CreatePanel(root.transform, "RightSidebar", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        RectTransform rightRect = rightSidebar.GetComponent<RectTransform>();
        rightRect.anchorMin = new Vector2(1f, 0f);
        rightRect.anchorMax = new Vector2(1f, 1f);
        rightRect.pivot = new Vector2(1f, 0.5f);
        rightRect.anchoredPosition = Vector2.zero;
        rightRect.sizeDelta = new Vector2(260, 0);

        // Left divider
        GameObject rDiv = UmaYuLiveUi.CreatePanel(rightSidebar.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform rDivRect = rDiv.GetComponent<RectTransform>();
        rDivRect.anchorMin = new Vector2(0f, 0f);
        rDivRect.anchorMax = new Vector2(0f, 1f);
        rDivRect.sizeDelta = new Vector2(1, 0);
        rDivRect.anchoredPosition = Vector2.zero;

        // Right Header
        Text rightHeader = UmaYuLiveUi.CreateText(rightSidebar.transform, "Header", "THÔNG TIN PHIÊN", 12, UmaYuLiveUi.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform rightHeadRect = rightHeader.rectTransform;
        rightHeadRect.anchorMin = new Vector2(0f, 1f);
        rightHeadRect.anchorMax = new Vector2(1f, 1f);
        rightHeadRect.pivot = new Vector2(0f, 1f);
        rightHeadRect.anchoredPosition = new Vector2(16, -18);
        rightHeadRect.sizeDelta = new Vector2(-32, 22);

        Text rightSub = UmaYuLiveUi.CreateText(rightSidebar.transform, "SubHeader", "Tham số hệ thống & kết nối", 11, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        RectTransform rightSubRect = rightSub.rectTransform;
        rightSubRect.anchorMin = new Vector2(0f, 1f);
        rightSubRect.anchorMax = new Vector2(1f, 1f);
        rightSubRect.pivot = new Vector2(0f, 1f);
        rightSubRect.anchoredPosition = new Vector2(16, -40);
        rightSubRect.sizeDelta = new Vector2(-32, 18);

        GameObject rHeaderDiv = UmaYuLiveUi.CreatePanel(rightSidebar.transform, "HeaderDiv", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform rhDivRect = rHeaderDiv.GetComponent<RectTransform>();
        rhDivRect.anchorMin = new Vector2(0f, 1f);
        rhDivRect.anchorMax = new Vector2(1f, 1f);
        rhDivRect.pivot = new Vector2(0.5f, 1f);
        rhDivRect.anchoredPosition = new Vector2(0, -66);
        rhDivRect.sizeDelta = new Vector2(-24, 1);

        // Session Cards
        BuildSessionCards(rightSidebar.transform);

        // ============================================================
        // COLUMN 3: MAIN STAGE CONTENT (left: 332px, right: 260px, #313338)
        // ============================================================
        GameObject mainArea = UmaYuLiveUi.CreatePanel(root.transform, "MainArea", UmaYuLiveUi.BgContent, UmaYuLiveUi.GetFlatSprite());
        RectTransform mainRect = mainArea.GetComponent<RectTransform>();
        mainRect.anchorMin = new Vector2(0f, 0f);
        mainRect.anchorMax = new Vector2(1f, 1f);
        mainRect.offsetMin = new Vector2(332, 0);
        mainRect.offsetMax = new Vector2(-260, 0);

        // 1. Top Header Bar (48px)
        GameObject topBar = UmaYuLiveUi.CreatePanel(mainArea.transform, "TopBar", UmaYuLiveUi.BgHeader, UmaYuLiveUi.GetFlatSprite());
        RectTransform topBarRect = topBar.GetComponent<RectTransform>();
        topBarRect.anchorMin = new Vector2(0f, 1f);
        topBarRect.anchorMax = new Vector2(1f, 1f);
        topBarRect.pivot = new Vector2(0.5f, 1f);
        topBarRect.anchoredPosition = Vector2.zero;
        topBarRect.sizeDelta = new Vector2(0, 48);

        Text topTitle = UmaYuLiveUi.CreateText(topBar.transform, "Title", "UMAYU LIVE  —  KHỞI TẠO TÀI NGUYÊN SÂN KHẤU", 13, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform topTitleRect = topTitle.rectTransform;
        topTitleRect.anchorMin = new Vector2(0f, 0f);
        topTitleRect.anchorMax = new Vector2(1f, 1f);
        topTitleRect.offsetMin = new Vector2(20, 0);
        topTitleRect.offsetMax = new Vector2(-120, 0);

        GameObject badgeGo = UmaYuLiveUi.CreatePanel(topBar.transform, "Badge", new Color(0.345f, 0.396f, 0.949f, 0.2f), UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform badgeRect = badgeGo.GetComponent<RectTransform>();
        badgeRect.anchorMin = new Vector2(1f, 0.5f);
        badgeRect.anchorMax = new Vector2(1f, 0.5f);
        badgeRect.pivot = new Vector2(1f, 0.5f);
        badgeRect.anchoredPosition = new Vector2(-20, 0);
        badgeRect.sizeDelta = new Vector2(80, 24);

        Text badgeText = UmaYuLiveUi.CreateText(badgeGo.transform, "BadgeText", "BOOTING", 11, UmaYuLiveUi.Accent, FontStyle.Bold, TextAnchor.MiddleCenter);
        badgeText.rectTransform.anchorMin = Vector2.zero;
        badgeText.rectTransform.anchorMax = Vector2.one;
        badgeText.rectTransform.sizeDelta = Vector2.zero;

        GameObject topDiv = UmaYuLiveUi.CreatePanel(topBar.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform topDivRect = topDiv.GetComponent<RectTransform>();
        topDivRect.anchorMin = new Vector2(0f, 0f);
        topDivRect.anchorMax = new Vector2(1f, 0f);
        topDivRect.sizeDelta = new Vector2(0, 1);
        topDivRect.anchoredPosition = Vector2.zero;

        // 2. Central Empty State / Custom Background Container
        GameObject centerBox = new GameObject("CenterContentBox", typeof(RectTransform));
        centerBox.transform.SetParent(mainArea.transform, false);
        RectTransform centerRect = centerBox.GetComponent<RectTransform>();
        centerRect.anchorMin = new Vector2(0f, 0f);
        centerRect.anchorMax = new Vector2(1f, 1f);
        centerRect.offsetMin = new Vector2(0, 84);
        centerRect.offsetMax = new Vector2(0, -48);

        // Custom Background Image Component
        GameObject bgGo = new GameObject("BootBackground", typeof(RectTransform), typeof(Image));
        bgGo.transform.SetParent(centerBox.transform, false);
        RectTransform bgRect = bgGo.GetComponent<RectTransform>();
        bgRect.anchorMin = Vector2.zero;
        bgRect.anchorMax = Vector2.one;
        bgRect.sizeDelta = Vector2.zero;

        _bgCustomImage = bgGo.GetComponent<Image>();
        _bgCustomImage.type = Image.Type.Simple;
        _bgCustomImage.preserveAspect = false;

        Sprite customBootSprite = UmaYuSharedConfig.GetCustomBootSprite();
        if (customBootSprite != null)
        {
            _bgCustomImage.sprite = customBootSprite;
            _bgCustomImage.color = Color.white;

            // Semi-transparent overlay to ensure contrast
            GameObject scrimGo = UmaYuLiveUi.CreatePanel(centerBox.transform, "VignetteScrim", new Color(0f, 0f, 0f, 0.35f), UmaYuLiveUi.GetFlatSprite());
            RectTransform scrimRect = scrimGo.GetComponent<RectTransform>();
            scrimRect.anchorMin = Vector2.zero;
            scrimRect.anchorMax = Vector2.one;
            scrimRect.sizeDelta = Vector2.zero;
        }
        else
        {
            _bgCustomImage.color = UmaYuLiveUi.BgContent;
        }

        // Empty state container (centered friendly illustration)
        _emptyStateContainer = new GameObject("EmptyState", typeof(RectTransform));
        _emptyStateContainer.transform.SetParent(centerBox.transform, false);
        RectTransform esRect = _emptyStateContainer.GetComponent<RectTransform>();
        esRect.anchorMin = new Vector2(0.5f, 0.5f);
        esRect.anchorMax = new Vector2(0.5f, 0.5f);
        esRect.pivot = new Vector2(0.5f, 0.5f);
        esRect.sizeDelta = new Vector2(600, 200);

        Text mascotText = UmaYuLiveUi.CreateText(_emptyStateContainer.transform, "Mascot", "✨  ( ╹▽╹ )  🎵", 30, UmaYuLiveUi.Accent, FontStyle.Bold, TextAnchor.MiddleCenter);
        mascotText.rectTransform.anchorMin = new Vector2(0.5f, 0.72f);
        mascotText.rectTransform.anchorMax = new Vector2(0.5f, 0.72f);
        mascotText.rectTransform.sizeDelta = new Vector2(600, 40);

        Text esTitle = UmaYuLiveUi.CreateText(_emptyStateContainer.transform, "Title", "Đang Chuẩn Bị Sân Khấu UmaYu Live", 20, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleCenter);
        esTitle.rectTransform.anchorMin = new Vector2(0.5f, 0.46f);
        esTitle.rectTransform.anchorMax = new Vector2(0.5f, 0.46f);
        esTitle.rectTransform.sizeDelta = new Vector2(600, 32);

        Text esDesc = UmaYuLiveUi.CreateText(_emptyStateContainer.transform, "Desc", "Hệ thống đang chuẩn bị mô hình nhân vật, vũ đạo và dữ liệu biểu diễn.", 13, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleCenter);
        esDesc.rectTransform.anchorMin = new Vector2(0.5f, 0.22f);
        esDesc.rectTransform.anchorMax = new Vector2(0.5f, 0.22f);
        esDesc.rectTransform.sizeDelta = new Vector2(600, 26);

        // 3. Bottom Progress Bar Dock (84px)
        GameObject bottomDock = UmaYuLiveUi.CreatePanel(mainArea.transform, "BottomDock", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        RectTransform botDockRect = bottomDock.GetComponent<RectTransform>();
        botDockRect.anchorMin = new Vector2(0f, 0f);
        botDockRect.anchorMax = new Vector2(1f, 0f);
        botDockRect.pivot = new Vector2(0.5f, 0f);
        botDockRect.anchoredPosition = Vector2.zero;
        botDockRect.sizeDelta = new Vector2(0, 84);

        GameObject botDiv = UmaYuLiveUi.CreatePanel(bottomDock.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform botDivRect = botDiv.GetComponent<RectTransform>();
        botDivRect.anchorMin = new Vector2(0f, 1f);
        botDivRect.anchorMax = new Vector2(1f, 1f);
        botDivRect.sizeDelta = new Vector2(0, 1);
        botDivRect.anchoredPosition = Vector2.zero;

        // Progress text info
        _detailText = UmaYuLiveUi.CreateText(bottomDock.transform, "DetailText", "Đang khởi tạo các thành phần...", 13, UmaYuLiveUi.TextPrimary, FontStyle.Normal, TextAnchor.MiddleLeft);
        RectTransform dtRect = _detailText.rectTransform;
        dtRect.anchorMin = new Vector2(0f, 1f);
        dtRect.anchorMax = new Vector2(1f, 1f);
        dtRect.pivot = new Vector2(0f, 1f);
        dtRect.anchoredPosition = new Vector2(24, -14);
        dtRect.sizeDelta = new Vector2(-120, 24);

        _percentText = UmaYuLiveUi.CreateText(bottomDock.transform, "PercentText", "0%", 14, UmaYuLiveUi.Accent, FontStyle.Bold, TextAnchor.MiddleRight);
        RectTransform ptRect = _percentText.rectTransform;
        ptRect.anchorMin = new Vector2(1f, 1f);
        ptRect.anchorMax = new Vector2(1f, 1f);
        ptRect.pivot = new Vector2(1f, 1f);
        ptRect.anchoredPosition = new Vector2(-24, -14);
        ptRect.sizeDelta = new Vector2(80, 24);

        // Progress Track
        GameObject trackGo = UmaYuLiveUi.CreatePanel(bottomDock.transform, "ProgressTrack", UmaYuLiveUi.BgControl, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform trackRect = trackGo.GetComponent<RectTransform>();
        trackRect.anchorMin = new Vector2(0f, 0f);
        trackRect.anchorMax = new Vector2(1f, 0f);
        trackRect.pivot = new Vector2(0.5f, 0f);
        trackRect.anchoredPosition = new Vector2(0, 22);
        trackRect.sizeDelta = new Vector2(-48, 8);

        // Progress Fill Bar
        GameObject fillGo = UmaYuLiveUi.CreatePanel(trackGo.transform, "ProgressFill", UmaYuLiveUi.Accent, UmaYuLiveUi.GetRoundedRectSprite(4));
        _progressFill = fillGo.GetComponent<RectTransform>();
        _progressFill.anchorMin = new Vector2(0f, 0f);
        _progressFill.anchorMax = new Vector2(0f, 1f);
        _progressFill.pivot = new Vector2(0f, 0.5f);
        _progressFill.anchoredPosition = Vector2.zero;
        _progressFill.sizeDelta = Vector2.zero;

        // Progress Shimmer
        GameObject shimmerGo = UmaYuLiveUi.CreatePanel(trackGo.transform, "ProgressShimmer", new Color(1f, 1f, 1f, 0.4f), UmaYuLiveUi.GetRoundedRectSprite(4));
        _progressShimmer = shimmerGo.GetComponent<RectTransform>();
        _progressShimmer.anchorMin = new Vector2(0f, 0f);
        _progressShimmer.anchorMax = new Vector2(0f, 1f);
        _progressShimmer.pivot = new Vector2(0.5f, 0.5f);
        _progressShimmer.sizeDelta = new Vector2(60, 0);
    }

    private void CreateRailDecorativeIcon(Transform parent, string name, string icon, float yOffset)
    {
        GameObject go = UmaYuLiveUi.CreatePanel(parent, name, UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetCircleSprite());
        RectTransform rect = go.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(0.5f, 1f);
        rect.anchorMax = new Vector2(0.5f, 1f);
        rect.pivot = new Vector2(0.5f, 1f);
        rect.anchoredPosition = new Vector2(0, yOffset);
        rect.sizeDelta = new Vector2(40, 40);

        Text txt = UmaYuLiveUi.CreateText(go.transform, "Icon", icon, 16, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleCenter);
        txt.rectTransform.anchorMin = Vector2.zero;
        txt.rectTransform.anchorMax = Vector2.one;
        txt.rectTransform.sizeDelta = Vector2.zero;
    }

    private void BuildStepList(Transform parent)
    {
        string[] steps = UmaYuLiveBootstrap.IpcEnabled
            ? new string[]
            {
                "Dữ liệu Nhân vật (Characters)",
                "Dữ liệu Đám đông (Mobs)",
                "Dữ liệu Trang phục (Costumes)",
                "Dữ liệu Sân khấu (Live Shows)",
                "Tài nguyên & Đồ họa (Assets & Shaders)"
            }
            : new string[]
            {
                "Bản dịch Tên (Translations)",
                "Dữ liệu Nhân vật (Characters)",
                "Dữ liệu Đám đông (Mobs)",
                "Dữ liệu Trang phục (Costumes)",
                "Dữ liệu Sân khấu (Live Shows)",
                "Giao diện Model (Model UI)",
                "Giao diện Chibi (Mini Model UI)",
                "Giao diện Đạo cụ (Props UI)",
                "Giao diện Bản đồ (Maps UI)",
                "Giao diện Bài hát (Live Shows UI)"
            };

        float startY = -76f;
        float itemH = 36f;

        for (int i = 0; i < steps.Length; i++)
        {
            GameObject item = UmaYuLiveUi.CreatePanel(parent, "Step_" + i, Color.clear, UmaYuLiveUi.GetRoundedRectSprite(6));
            RectTransform itemRect = item.GetComponent<RectTransform>();
            itemRect.anchorMin = new Vector2(0f, 1f);
            itemRect.anchorMax = new Vector2(1f, 1f);
            itemRect.pivot = new Vector2(0f, 1f);
            itemRect.anchoredPosition = new Vector2(12, startY - (i * itemH));
            itemRect.sizeDelta = new Vector2(-24, 32);

            // Icon / Status badge (○ pending, ▶ active, ✓ complete)
            Text icon = UmaYuLiveUi.CreateText(item.transform, "Icon", "○", 13, UmaYuLiveUi.TextMuted, FontStyle.Bold, TextAnchor.MiddleCenter);
            RectTransform iconRect = icon.rectTransform;
            iconRect.anchorMin = new Vector2(0f, 0.5f);
            iconRect.anchorMax = new Vector2(0f, 0.5f);
            iconRect.pivot = new Vector2(0f, 0.5f);
            iconRect.anchoredPosition = new Vector2(6, 0);
            iconRect.sizeDelta = new Vector2(20, 20);

            // Step Label
            Text label = UmaYuLiveUi.CreateText(item.transform, "Label", steps[i], 12, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
            RectTransform labelRect = label.rectTransform;
            labelRect.anchorMin = new Vector2(0f, 0f);
            labelRect.anchorMax = new Vector2(1f, 1f);
            labelRect.offsetMin = new Vector2(30, 0);
            labelRect.offsetMax = new Vector2(-6, 0);

            _stepViews.Add(new StepItemView
            {
                Root = item,
                IconText = icon,
                LabelText = label,
                Background = item.GetComponent<Image>()
            });
        }
    }

    private void BuildSessionCards(Transform parent)
    {
        float startY = -76f;
        float cardH = 68f;

        string modeVal = UmaYuLiveBootstrap.IpcEnabled ? "UmaYu Bridge (IPC)" : "Thủ công (Manual)";
        string songVal = UmaYuLiveBootstrap.BootMusicId > 0 ? $"Live Song #{UmaYuLiveBootstrap.BootMusicId}" : "Sẵn sàng (Standby)";
        string ipcVal = UmaYuLiveBootstrap.IpcEnabled ? "127.0.0.1:59124" : "Không kết nối";
        string regionVal = Config.Instance != null && Config.Instance.Language == Language.En ? "Global (English)" : "Japan (Japanese)";

        CreateSessionCard(parent, "CHẾ ĐỘ KẾT NỐI", modeVal, UmaYuLiveBootstrap.IpcEnabled ? UmaYuLiveUi.Green : UmaYuLiveUi.Accent, startY);
        CreateSessionCard(parent, "BÀI HÁT MỤC TIÊU", songVal, UmaYuLiveUi.TextPrimary, startY - cardH);
        CreateSessionCard(parent, "CỔNG IPC LOOPBACK", ipcVal, UmaYuLiveUi.TextPrimary, startY - (cardH * 2));
        CreateSessionCard(parent, "VÙNG DỮ LIỆU", regionVal, UmaYuLiveUi.TextPrimary, startY - (cardH * 3));
        CreateSessionCard(parent, "BỘ KẾT XUẤT", "Unity 2022.3 (IL2CPP)", UmaYuLiveUi.TextMuted, startY - (cardH * 4));
    }

    private void CreateSessionCard(Transform parent, string title, string val, Color valColor, float yPos)
    {
        GameObject card = UmaYuLiveUi.CreatePanel(parent, "Card_" + title, UmaYuLiveUi.BgControl, UmaYuLiveUi.GetRoundedRectSprite(8));
        RectTransform cardRect = card.GetComponent<RectTransform>();
        cardRect.anchorMin = new Vector2(0f, 1f);
        cardRect.anchorMax = new Vector2(1f, 1f);
        cardRect.pivot = new Vector2(0f, 1f);
        cardRect.anchoredPosition = new Vector2(12, yPos);
        cardRect.sizeDelta = new Vector2(-24, 58);

        Text tText = UmaYuLiveUi.CreateText(card.transform, "Title", title, 10, UmaYuLiveUi.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform tr = tText.rectTransform;
        tr.anchorMin = new Vector2(0f, 1f);
        tr.anchorMax = new Vector2(1f, 1f);
        tr.pivot = new Vector2(0f, 1f);
        tr.anchoredPosition = new Vector2(10, -8);
        tr.sizeDelta = new Vector2(-20, 16);

        Text vText = UmaYuLiveUi.CreateText(card.transform, "Val", val, 12, valColor, FontStyle.Normal, TextAnchor.MiddleLeft);
        RectTransform vr = vText.rectTransform;
        vr.anchorMin = new Vector2(0f, 0f);
        vr.anchorMax = new Vector2(1f, 1f);
        vr.offsetMin = new Vector2(10, 6);
        vr.offsetMax = new Vector2(-10, -22);
    }

    private void Update()
    {
        _timeAlive += Time.unscaledDeltaTime;

        // Animate smooth progress interpolation
        _currentProgress = Mathf.MoveTowards(_currentProgress, _targetProgress, Time.unscaledDeltaTime * 2.5f);
        if (_progressFill != null)
        {
            _progressFill.anchorMax = new Vector2(_currentProgress, 1f);
        }

        // Shimmer animation along progress bar
        if (_progressShimmer != null)
        {
            float pingPong = Mathf.PingPong(_timeAlive * 1.5f, 1f);
            _progressShimmer.anchorMin = new Vector2(Mathf.Clamp01(pingPong - 0.05f), 0f);
            _progressShimmer.anchorMax = new Vector2(Mathf.Clamp01(pingPong + 0.05f), 1f);
        }
    }

    /// <summary>
    /// Updates the loading progress and highlights current step.
    /// </summary>
    public void UpdateProgress(int curren, int target, string message = null)
    {
        if (_dismissing) return;

        if (curren == -1)
        {
            _targetProgress = 1f;
            _currentProgress = 1f;
            if (_percentText != null) _percentText.text = "100%";
            if (_detailText != null) _detailText.text = "Hoàn tất nạp dữ liệu! Sẵn sàng vào giao diện...";

            // Mark all steps complete
            foreach (var step in _stepViews)
            {
                step.IconText.text = "✓";
                step.IconText.color = UmaYuLiveUi.Green;
                step.LabelText.color = UmaYuLiveUi.TextPrimary;
                step.Background.color = Color.clear;
            }

            DismissWithDelay(0.35f);
            return;
        }

        if (target > 0)
        {
            float fraction = Mathf.Clamp01((float)curren / target);
            _targetProgress = fraction;

            int pct = Mathf.RoundToInt(fraction * 100f);
            if (_percentText != null)
            {
                _percentText.text = $"{pct}%";
            }

            if (_detailText != null)
            {
                if (!string.IsNullOrEmpty(message))
                {
                    _detailText.text = $"{message} ({curren}/{target})";
                }
                else
                {
                    _detailText.text = $"Đang nạp dữ liệu... ({curren}/{target})";
                }
            }

            // Update step list statuses
            int activeStepIndex = Mathf.Clamp(curren, 0, _stepViews.Count - 1);
            for (int i = 0; i < _stepViews.Count; i++)
            {
                var s = _stepViews[i];
                if (i < activeStepIndex)
                {
                    s.IconText.text = "✓";
                    s.IconText.color = UmaYuLiveUi.Green;
                    s.LabelText.color = UmaYuLiveUi.TextPrimary;
                    s.Background.color = Color.clear;
                }
                else if (i == activeStepIndex)
                {
                    s.IconText.text = "▶";
                    s.IconText.color = UmaYuLiveUi.Accent;
                    s.LabelText.color = UmaYuLiveUi.TextActive;
                    s.Background.color = UmaYuLiveUi.ItemHover;
                }
                else
                {
                    s.IconText.text = "○";
                    s.IconText.color = UmaYuLiveUi.TextMuted;
                    s.LabelText.color = UmaYuLiveUi.TextMuted;
                    s.Background.color = Color.clear;
                }
            }
        }
    }

    private void DismissWithDelay(float delay)
    {
        if (_dismissing) return;
        StartCoroutine(DismissCoroutine(delay));
    }

    public static void Dismiss()
    {
        if (Instance == null || Instance._dismissing) return;
        Instance.StartCoroutine(Instance.DismissCoroutine(0f));
    }

    private IEnumerator DismissCoroutine(float delay)
    {
        _dismissing = true;
        if (delay > 0f)
        {
            yield return new WaitForSecondsRealtime(delay);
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
