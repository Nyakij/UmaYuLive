using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// UmaYu Live UI Design Kit & Runtime 4-Column Layout.
/// Provides procedural uGUI elements, standard Dark palette, and builds the
/// modern 4-column concert interface for UmaYu Live 3D without legacy artifacts.
/// </summary>
public static class UmaYuLiveUi
{
    // ==========================================
    // 1. PALETTE (DARK THEME)
    // ==========================================
    public static readonly Color BgRail = new Color32(0x1E, 0x1F, 0x22, 0xFF);          // #1e1f22
    public static readonly Color BgSidebar = new Color32(0x2B, 0x2D, 0x31, 0xFF);       // #2b2d31
    public static readonly Color BgContent = new Color32(0x31, 0x33, 0x38, 0xFF);       // #313338
    public static readonly Color BgHeader = new Color(0.192f, 0.200f, 0.220f, 0.94f);   // #313338 translucent
    public static readonly Color BgControl = new Color32(0x38, 0x3A, 0x40, 0xFF);      // #383a40
    public static readonly Color BgControlHover = new Color32(0x40, 0x42, 0x49, 0xFF); // #404249

    public static readonly Color TextPrimary = new Color32(0xDB, 0xDE, 0xE1, 0xFF);     // #dbdee1
    public static readonly Color TextMuted = new Color32(0x94, 0x9B, 0xA4, 0xFF);       // #949ba4
    public static readonly Color TextActive = new Color32(0xF2, 0xF3, 0xF5, 0xFF);      // #f2f3f5

    public static readonly Color Accent = new Color32(0x58, 0x65, 0xF2, 0xFF);          // #5865F2
    public static readonly Color AccentHover = new Color32(0x47, 0x52, 0xC4, 0xFF);     // #4752c4
    public static readonly Color Green = new Color32(0x23, 0xA5, 0x59, 0xFF);           // #23a559
    public static readonly Color GreenHover = new Color32(0x1D, 0x82, 0x47, 0xFF);      // #1d8247
    public static readonly Color Red = new Color32(0xDA, 0x37, 0x3C, 0xFF);             // #da373c
    public static readonly Color RedHover = new Color32(0xA1, 0x28, 0x2C, 0xFF);        // #a1282c
    public static readonly Color Yellow = new Color32(0xF0, 0xB2, 0x32, 0xFF);          // #f0b232

    public static readonly Color ItemHover = new Color(0.306f, 0.314f, 0.345f, 0.35f);  // rgba(78,80,88,0.35)
    public static readonly Color DividerColor = new Color(1.0f, 1.0f, 1.0f, 0.06f);     // rgba(255,255,255,0.06)
    public static readonly Color ScrollThumb = new Color32(0x1A, 0x1B, 0x1E, 0xFF);     // #1a1b1e
    public static readonly Color ScrollThumbHover = new Color32(0x2B, 0x2D, 0x31, 0xFF);// #2b2d31

    // ==========================================
    // 2. PROCEDURAL SPRITES (NO EXTERNAL ASSETS)
    // ==========================================
    private static Sprite _flatSprite;
    private static Sprite _rounded8Sprite;
    private static Sprite _rounded16Sprite;
    private static Sprite _circleSprite;
    private static Font _cachedFont;

    public static Sprite GetFlatSprite()
    {
        if (_flatSprite != null) return _flatSprite;
        Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
        Color[] cols = new Color[] { Color.white, Color.white, Color.white, Color.white };
        tex.SetPixels(cols);
        tex.Apply();
        _flatSprite = Sprite.Create(tex, new Rect(0, 0, 2, 2), new Vector2(0.5f, 0.5f), 100f);
        return _flatSprite;
    }

    public static Sprite GetRoundedRectSprite(int radius = 8)
    {
        if (radius <= 8 && _rounded8Sprite != null) return _rounded8Sprite;
        if (radius > 8 && _rounded16Sprite != null) return _rounded16Sprite;

        int size = radius * 4;
        Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        Color[] cols = new Color[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int cornerX = x < radius ? radius - 1 - x : (x >= size - radius ? x - (size - radius) : 0);
                int cornerY = y < radius ? radius - 1 - y : (y >= size - radius ? y - (size - radius) : 0);

                if (cornerX > 0 && cornerY > 0)
                {
                    float dist = Mathf.Sqrt(cornerX * cornerX + cornerY * cornerY);
                    float alpha = Mathf.Clamp01(radius - dist + 0.5f);
                    cols[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
                else
                {
                    cols[y * size + x] = Color.white;
                }
            }
        }
        tex.SetPixels(cols);
        tex.Apply();

        Vector4 border = new Vector4(radius, radius, radius, radius);
        Sprite spr = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, border);

        if (radius <= 8) _rounded8Sprite = spr;
        else _rounded16Sprite = spr;

        return spr;
    }

    public static Sprite GetCircleSprite()
    {
        if (_circleSprite != null) return _circleSprite;
        int size = 64;
        float r = (size - 1) * 0.5f;
        Vector2 center = new Vector2(r, r);
        Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
        Color[] cols = new Color[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dist = Vector2.Distance(new Vector2(x, y), center);
                float alpha = Mathf.Clamp01(r - dist + 0.5f);
                cols[y * size + x] = new Color(1f, 1f, 1f, alpha);
            }
        }
        tex.SetPixels(cols);
        tex.Apply();
        _circleSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f);
        return _circleSprite;
    }

    public static Font GetDefaultFont()
    {
        if (_cachedFont != null) return _cachedFont;

        Text[] allTexts = GameObject.FindObjectsOfType<Text>(true);
        foreach (var t in allTexts)
        {
            if (t != null && t.font != null)
            {
                _cachedFont = t.font;
                return _cachedFont;
            }
        }
        _cachedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
        if (_cachedFont == null)
        {
            _cachedFont = Font.CreateDynamicFontFromOSFont("Segoe UI", 14);
        }
        return _cachedFont;
    }

    // ==========================================
    // 3. UI ELEMENT FACTORY HELPERS
    // ==========================================
    public static GameObject CreatePanel(Transform parent, string name, Color color, Sprite sprite = null)
    {
        GameObject go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        Image img = go.GetComponent<Image>();
        img.color = color;
        if (sprite != null)
        {
            img.sprite = sprite;
            img.type = sprite.border != Vector4.zero ? Image.Type.Sliced : Image.Type.Simple;
        }
        img.raycastTarget = true;
        return go;
    }

    public static Text CreateText(Transform parent, string name, string content, int fontSize, Color color, FontStyle style = FontStyle.Normal, TextAnchor alignment = TextAnchor.MiddleLeft)
    {
        GameObject go = new GameObject(name, typeof(RectTransform), typeof(Text));
        go.transform.SetParent(parent, false);
        Text text = go.GetComponent<Text>();
        text.font = GetDefaultFont();
        text.text = content;
        text.fontSize = fontSize;
        text.color = color;
        text.fontStyle = style;
        text.alignment = alignment;
        text.raycastTarget = false;
        return text;
    }

    public static GameObject CreateButton(Transform parent, string name, string label, Color bgColor, Color textColor, Action onClick, Sprite sprite = null, int fontSize = 13)
    {
        GameObject go = CreatePanel(parent, name, bgColor, sprite != null ? sprite : GetRoundedRectSprite(8));
        Button btn = go.AddComponent<Button>();
        btn.targetGraphic = go.GetComponent<Image>();

        ColorBlock cb = btn.colors;
        cb.normalColor = Color.white;
        cb.highlightedColor = new Color(1.15f, 1.15f, 1.15f, 1f);
        cb.pressedColor = new Color(0.85f, 0.85f, 0.85f, 1f);
        cb.selectedColor = Color.white;
        btn.colors = cb;

        Text txt = CreateText(go.transform, "Label", label, fontSize, textColor, FontStyle.Bold, TextAnchor.MiddleCenter);
        RectTransform txtRect = txt.rectTransform;
        txtRect.anchorMin = Vector2.zero;
        txtRect.anchorMax = Vector2.one;
        txtRect.sizeDelta = Vector2.zero;

        if (onClick != null)
        {
            btn.onClick.AddListener(() => onClick());
        }
        return go;
    }

    public static GameObject CreateDivider(Transform parent)
    {
        GameObject div = CreatePanel(parent, "Divider", DividerColor, GetFlatSprite());
        LayoutElement le = div.AddComponent<LayoutElement>();
        le.preferredHeight = 1f;
        le.flexibleWidth = 1f;
        return div;
    }

    public static GameObject CreateSectionHeader(Transform parent, string title)
    {
        GameObject go = new GameObject("SectionHeader", typeof(RectTransform), typeof(Text), typeof(LayoutElement));
        go.transform.SetParent(parent, false);
        Text txt = go.GetComponent<Text>();
        txt.font = GetDefaultFont();
        txt.text = title.ToUpperInvariant();
        txt.fontSize = 11;
        txt.fontStyle = FontStyle.Bold;
        txt.color = TextMuted;
        txt.alignment = TextAnchor.MiddleLeft;
        txt.raycastTarget = false;

        LayoutElement le = go.GetComponent<LayoutElement>();
        le.preferredHeight = 26f;
        le.flexibleWidth = 1f;
        return go;
    }

    // ==========================================
    // 4. MAIN ENTRY: APPLY 4-COLUMN LIVE UI
    // ==========================================
    public static void ApplyLiveUI(LiveViewerUI ui)
    {
        if (ui == null || UmaYuLiveBootstrap.IpcEnabled) return;

        UmaYuLiveUiRuntime existing = ui.GetComponent<UmaYuLiveUiRuntime>();
        if (existing != null)
        {
            existing.RefreshPerformers();
            return;
        }

        UmaYuLiveUiRuntime runtime = ui.gameObject.AddComponent<UmaYuLiveUiRuntime>();
        runtime.BuildInterface(ui);
    }

    // ==========================================
    // 5. MAIN ENTRY: APPLY 4-COLUMN EDITOR UI
    // ==========================================
    public static void ApplyToViewerUI(UmaViewerUI ui)
    {
        if (ui == null || UmaYuLiveBootstrap.IpcEnabled) return;

        UmaYuLiveEditorUiRuntime existing = ui.GetComponent<UmaYuLiveEditorUiRuntime>();
        if (existing != null)
        {
            existing.RefreshInterface();
            return;
        }

        UmaYuLiveEditorUiRuntime runtime = ui.gameObject.AddComponent<UmaYuLiveEditorUiRuntime>();
        runtime.BuildInterface(ui);
    }

    public static void RefreshViewerUI()
    {
        if (UmaYuLiveBootstrap.IpcEnabled) return;
        UmaYuLiveEditorUiRuntime runtime = GameObject.FindObjectOfType<UmaYuLiveEditorUiRuntime>();
        if (runtime != null)
        {
            runtime.RefreshInterface();
        }
    }
}

/// <summary>
/// Runtime controller for the UmaYu Live 4-column concert interface.
/// Handles responsive auto-hide, stage control, camera modes, fx toggles,
/// performers list, karaoke lyrics restyling, and progress scrubbing.
/// </summary>
public class UmaYuLiveUiRuntime : MonoBehaviour
{
    private LiveViewerUI _ui;

    // Root containers
    private RectTransform _leftContainer;  // Column 1 (Rail) + Column 2 (Sidebar)
    private RectTransform _rightContainer; // Column 4 (Performers)
    private RectTransform _headerBar;      // Column 3 (Top Header)
    private RectTransform _miniProgress;   // Bottom scrubbing bar when sidebar is hidden

    // Sidebar Interactive Controls
    private Text _timeText;
    private Text _playPauseBtnText;
    private Image _playPauseBtnImg;
    private Slider _mainSlider;
    private Slider _miniSlider;
    private bool _isScrubbing = false;
    private ScrollRect _sidebarScrollRect;

    // Pin & State
    private bool _isPinned = false;
    private Image _pinBtnImg;
    private Image _headerPinBtnImg;

    // Camera Mode Item Buttons & Indicators
    private readonly Dictionary<string, Image> _cameraModeIndicators = new Dictionary<string, Image>();
    private readonly Dictionary<string, Text> _cameraModeTexts = new Dictionary<string, Text>();
    private GameObject _fovDistancePanel;
    private Slider _fovDistanceSlider;
    private Text _fovDistanceValText;

    // Stage FX Toggle Buttons & Indicators
    private readonly Dictionary<string, Image> _fxIndicators = new Dictionary<string, Image>();
    private readonly Dictionary<string, RectTransform> _fxIndicatorRects = new Dictionary<string, RectTransform>();

    // FPS Button Highlights
    private readonly Dictionary<int, Image> _fpsBtnImgs = new Dictionary<int, Image>();
    private readonly Dictionary<int, Text> _fpsBtnTexts = new Dictionary<int, Text>();

    // Lyrics Toggle Visual
    private Image _lyricsBtnImg;
    private Text _lyricsBtnText;

    // Screenshot Controls & Feedback
    private Image _scale1xBtnImg;
    private Text _scale1xBtnText;
    private Image _scale2xBtnImg;
    private Text _scale2xBtnText;
    private Text _screenshotStatusText;
    private float _screenshotStatusTimer = 0f;

    // Header Song Title
    private Text _songTitleText;

    // Performers Container
    private Transform _performersContent;
    private Text _performersCountText;
    private int _lastPerformerCount = -1;

    // Auto-hide State
    private float _leftTargetX = 0f;
    private float _rightTargetX = 240f;
    private float _mouseLeaveTimer = 0f;
    private float _rightLeaveTimer = 0f;
    private bool _rightSidebarVisible = false;
    private const float AutoHideDelay = 2.5f;

    public void BuildInterface(LiveViewerUI ui)
    {
        _ui = ui;
        Canvas canvas = ui.GetComponentInParent<Canvas>();
        if (canvas == null) return;

        Transform canvasRoot = canvas.transform;

        BuildLeftContainer(canvasRoot);
        BuildHeaderBar(canvasRoot);
        BuildRightSidebar(canvasRoot);
        BuildMiniProgressBar(canvasRoot);
        RestyleLyricsDisplay();

        HideLegacyLiveUI();
        RefreshPerformers();
        RefreshPinButtons();
    }

    private void HideLegacyLiveUI()
    {
        if (_ui.BottonUITransform != null)
        {
            Image backdrop = _ui.BottonUITransform.GetComponent<Image>();
            if (backdrop != null) backdrop.enabled = false;

            Transform settingBtns = _ui.BottonUITransform.Find("Setting_Btns");
            if (settingBtns != null) settingBtns.gameObject.SetActive(false);

            Transform pauseBtn = _ui.BottonUITransform.Find("Pause");
            if (pauseBtn != null) pauseBtn.gameObject.SetActive(false);

            _ui.BottonUITransform.gameObject.SetActive(false);
        }

        Canvas canvas = _ui.GetComponentInParent<Canvas>();
        if (canvas != null)
        {
            Transform panelTrans = canvas.transform.Find("Panel");
            if (panelTrans != null) panelTrans.gameObject.SetActive(false);

            Transform bgTrans = canvas.transform.Find("Background");
            if (bgTrans != null) bgTrans.gameObject.SetActive(false);
        }
    }

    // -------------------------------------------------------------
    // COLUMN 1 (RAIL) + COLUMN 2 (SIDEBAR)
    // -------------------------------------------------------------
    private void BuildLeftContainer(Transform root)
    {
        GameObject leftGo = new GameObject("LeftContainer", typeof(RectTransform));
        leftGo.transform.SetParent(root, false);
        _leftContainer = leftGo.GetComponent<RectTransform>();
        _leftContainer.anchorMin = new Vector2(0f, 0f);
        _leftContainer.anchorMax = new Vector2(0f, 1f);
        _leftContainer.pivot = new Vector2(0f, 0.5f);
        _leftContainer.sizeDelta = new Vector2(312f, 0f);
        _leftContainer.anchoredPosition = Vector2.zero;

        // Column 1: Icon Rail (72px)
        GameObject railGo = UmaYuLiveUi.CreatePanel(_leftContainer, "Column1_Rail", UmaYuLiveUi.BgRail, UmaYuLiveUi.GetFlatSprite());
        RectTransform railRect = railGo.GetComponent<RectTransform>();
        railRect.anchorMin = new Vector2(0f, 0f);
        railRect.anchorMax = new Vector2(0f, 1f);
        railRect.pivot = new Vector2(0f, 0.5f);
        railRect.sizeDelta = new Vector2(72f, 0f);
        railRect.anchoredPosition = Vector2.zero;

        BuildRailItems(railGo.transform);

        // Column 2: Navigation & Controls Sidebar (240px)
        GameObject sidebarGo = UmaYuLiveUi.CreatePanel(_leftContainer, "Column2_Sidebar", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        RectTransform sidebarRect = sidebarGo.GetComponent<RectTransform>();
        sidebarRect.anchorMin = new Vector2(0f, 0f);
        sidebarRect.anchorMax = new Vector2(0f, 1f);
        sidebarRect.pivot = new Vector2(0f, 0.5f);
        sidebarRect.sizeDelta = new Vector2(240f, 0f);
        sidebarRect.anchoredPosition = new Vector2(72f, 0f);

        BuildSidebarContent(sidebarGo.transform);
    }

    private void BuildRailItems(Transform rail)
    {
        // Top Brand Icon / Home (Active Pill)
        CreateRailButton(rail, "Btn_Home", "🎵", UmaYuLiveUi.Accent, 65f, true, () => {
            ToggleSidebar();
            if (_sidebarScrollRect != null) _sidebarScrollRect.verticalNormalizedPosition = 1f;
        });

        // Camera Switch Icon
        CreateRailButton(rail, "Btn_Cam", "🎥", UmaYuLiveUi.BgControl, 120f, false, () => {
            OpenSidebar();
            if (_sidebarScrollRect != null) _sidebarScrollRect.verticalNormalizedPosition = 0.70f;
        });

        // Stage FX Icon
        CreateRailButton(rail, "Btn_Fx", "✨", UmaYuLiveUi.BgControl, 175f, false, () => {
            OpenSidebar();
            if (_sidebarScrollRect != null) _sidebarScrollRect.verticalNormalizedPosition = 0.45f;
        });

        // Performers List Icon
        CreateRailButton(rail, "Btn_Perf", "👥", UmaYuLiveUi.BgControl, 230f, false, () => {
            TogglePerformersSidebar();
        });

        // Quick Screenshot Icon
        CreateRailButton(rail, "Btn_Snap", "📸", UmaYuLiveUi.BgControl, 285f, false, () => {
            TakeScreenshot();
        });

        // Exit Live Button (↩)
        GameObject exitLiveGo = UmaYuLiveUi.CreatePanel(rail, "Btn_ExitLive", UmaYuLiveUi.BgControl, UmaYuLiveUi.GetCircleSprite());
        RectTransform exitLiveRect = exitLiveGo.GetComponent<RectTransform>();
        exitLiveRect.anchorMin = new Vector2(0.5f, 0f);
        exitLiveRect.anchorMax = new Vector2(0.5f, 0f);
        exitLiveRect.sizeDelta = new Vector2(44f, 44f);
        exitLiveRect.anchoredPosition = new Vector2(0f, 84f);

        Button exitLiveBtn = exitLiveGo.AddComponent<Button>();
        exitLiveBtn.targetGraphic = exitLiveGo.GetComponent<Image>();
        exitLiveBtn.onClick.AddListener(() => {
            if (Gallop.Live.Director.Instance != null)
            {
                Gallop.Live.Director.Instance.RequestExitLive();
            }
        });

        Text exitLiveTxt = UmaYuLiveUi.CreateText(exitLiveGo.transform, "Icon", "↩", 18, UmaYuLiveUi.TextPrimary, FontStyle.Bold, TextAnchor.MiddleCenter);
        exitLiveTxt.rectTransform.anchorMin = Vector2.zero;
        exitLiveTxt.rectTransform.anchorMax = Vector2.one;
        exitLiveTxt.rectTransform.sizeDelta = Vector2.zero;

        // Bottom Quit Window Button (Red ✕)
        GameObject quitGo = UmaYuLiveUi.CreatePanel(rail, "Btn_Quit", UmaYuLiveUi.Red, UmaYuLiveUi.GetCircleSprite());
        RectTransform quitRect = quitGo.GetComponent<RectTransform>();
        quitRect.anchorMin = new Vector2(0.5f, 0f);
        quitRect.anchorMax = new Vector2(0.5f, 0f);
        quitRect.sizeDelta = new Vector2(44f, 44f);
        quitRect.anchoredPosition = new Vector2(0f, 28f);

        Button quitBtn = quitGo.AddComponent<Button>();
        quitBtn.targetGraphic = quitGo.GetComponent<Image>();
        quitBtn.onClick.AddListener(() => {
            UmaYuIpcServer.RequestQuit();
        });

        Text quitTxt = UmaYuLiveUi.CreateText(quitGo.transform, "Icon", "✕", 20, Color.white, FontStyle.Bold, TextAnchor.MiddleCenter);
        quitTxt.rectTransform.anchorMin = Vector2.zero;
        quitTxt.rectTransform.anchorMax = Vector2.one;
        quitTxt.rectTransform.sizeDelta = Vector2.zero;
    }

    private void ToggleSidebar()
    {
        if (_leftTargetX < -150f)
        {
            _leftTargetX = 0f;
            _mouseLeaveTimer = 0f;
        }
        else
        {
            _leftTargetX = -312f;
        }
    }

    private void OpenSidebar()
    {
        _leftTargetX = 0f;
        _mouseLeaveTimer = 0f;
    }

    private void TogglePerformersSidebar()
    {
        _rightSidebarVisible = !_rightSidebarVisible;
        _rightTargetX = _rightSidebarVisible ? 0f : 240f;
        _rightLeaveTimer = 0f;
        if (_rightSidebarVisible) RefreshPerformers();
    }

    private void TogglePinSidebar()
    {
        _isPinned = !_isPinned;
        RefreshPinButtons();
    }

    private void RefreshPinButtons()
    {
        Color activeCol = _isPinned ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;

        if (_pinBtnImg != null) _pinBtnImg.color = activeCol;
        if (_headerPinBtnImg != null) _headerPinBtnImg.color = activeCol;

        if (_isPinned)
        {
            _leftTargetX = 0f;
            _mouseLeaveTimer = 0f;
        }
    }

    private void CreateRailButton(Transform parent, string name, string icon, Color color, float topY, bool isActive, Action onClick)
    {
        // Pill indicator on the left
        GameObject pillGo = UmaYuLiveUi.CreatePanel(parent, name + "_Pill", Color.white, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform pillRect = pillGo.GetComponent<RectTransform>();
        pillRect.anchorMin = new Vector2(0f, 1f);
        pillRect.anchorMax = new Vector2(0f, 1f);
        pillRect.pivot = new Vector2(0f, 0.5f);
        pillRect.sizeDelta = new Vector2(4f, isActive ? 40f : 0f);
        pillRect.anchoredPosition = new Vector2(0f, -topY);

        // Circular Rail Icon Button
        GameObject btnGo = UmaYuLiveUi.CreatePanel(parent, name, color, UmaYuLiveUi.GetCircleSprite());
        RectTransform btnRect = btnGo.GetComponent<RectTransform>();
        btnRect.anchorMin = new Vector2(0.5f, 1f);
        btnRect.anchorMax = new Vector2(0.5f, 1f);
        btnRect.sizeDelta = new Vector2(48f, 48f);
        btnRect.anchoredPosition = new Vector2(0f, -topY);

        Button btn = btnGo.AddComponent<Button>();
        btn.targetGraphic = btnGo.GetComponent<Image>();
        if (onClick != null) btn.onClick.AddListener(() => onClick());

        Text txt = UmaYuLiveUi.CreateText(btnGo.transform, "Icon", icon, 18, Color.white, FontStyle.Normal, TextAnchor.MiddleCenter);
        txt.rectTransform.anchorMin = Vector2.zero;
        txt.rectTransform.anchorMax = Vector2.one;
        txt.rectTransform.sizeDelta = Vector2.zero;
    }

    private void BuildSidebarContent(Transform sidebar)
    {
        // Header title + Pin + Collapse
        GameObject headerGo = new GameObject("SidebarHeader", typeof(RectTransform));
        headerGo.transform.SetParent(sidebar, false);
        RectTransform hRect = headerGo.GetComponent<RectTransform>();
        hRect.anchorMin = new Vector2(0f, 1f);
        hRect.anchorMax = new Vector2(1f, 1f);
        hRect.pivot = new Vector2(0.5f, 1f);
        hRect.sizeDelta = new Vector2(0f, 48f);
        hRect.anchoredPosition = Vector2.zero;

        Text titleText = UmaYuLiveUi.CreateText(headerGo.transform, "Title", "UMAYU LIVE", 14, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform tRect = titleText.rectTransform;
        tRect.anchorMin = new Vector2(0f, 0f);
        tRect.anchorMax = new Vector2(1f, 1f);
        tRect.offsetMin = new Vector2(16f, 0f);
        tRect.offsetMax = new Vector2(-70f, 0f);

        // Pin button (📌)
        GameObject pinGo = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_Pin", "📌", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            TogglePinSidebar();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        RectTransform pinRect = pinGo.GetComponent<RectTransform>();
        pinRect.anchorMin = new Vector2(1f, 0.5f);
        pinRect.anchorMax = new Vector2(1f, 0.5f);
        pinRect.sizeDelta = new Vector2(28f, 28f);
        pinRect.anchoredPosition = new Vector2(-42f, 0f);
        _pinBtnImg = pinGo.GetComponent<Image>();

        // Collapse button (◀)
        GameObject colGo = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_Collapse", "◀", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            _leftTargetX = -312f;
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        RectTransform colRect = colGo.GetComponent<RectTransform>();
        colRect.anchorMin = new Vector2(1f, 0.5f);
        colRect.anchorMax = new Vector2(1f, 0.5f);
        colRect.sizeDelta = new Vector2(28f, 28f);
        colRect.anchoredPosition = new Vector2(-10f, 0f);

        GameObject div = UmaYuLiveUi.CreatePanel(sidebar, "TopDivider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform dRect = div.GetComponent<RectTransform>();
        dRect.anchorMin = new Vector2(0f, 1f);
        dRect.anchorMax = new Vector2(1f, 1f);
        dRect.sizeDelta = new Vector2(0f, 1f);
        dRect.anchoredPosition = new Vector2(0f, -48f);

        // Scroll Area for Controls
        GameObject scrollGo = new GameObject("SidebarScrollView", typeof(RectTransform), typeof(ScrollRect));
        scrollGo.transform.SetParent(sidebar, false);
        RectTransform sRect = scrollGo.GetComponent<RectTransform>();
        sRect.anchorMin = Vector2.zero;
        sRect.anchorMax = Vector2.one;
        sRect.offsetMin = new Vector2(8f, 12f);
        sRect.offsetMax = new Vector2(-8f, -49f);

        ScrollRect sr = scrollGo.GetComponent<ScrollRect>();
        sr.horizontal = false;
        sr.vertical = true;
        sr.scrollSensitivity = 20f;
        _sidebarScrollRect = sr;

        // Viewport
        GameObject viewportGo = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D));
        viewportGo.transform.SetParent(scrollGo.transform, false);
        RectTransform vpRect = viewportGo.GetComponent<RectTransform>();
        vpRect.anchorMin = Vector2.zero;
        vpRect.anchorMax = Vector2.one;
        vpRect.sizeDelta = Vector2.zero;
        sr.viewport = vpRect;

        // Content
        GameObject contentGo = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
        contentGo.transform.SetParent(viewportGo.transform, false);
        RectTransform cRect = contentGo.GetComponent<RectTransform>();
        cRect.anchorMin = new Vector2(0f, 1f);
        cRect.anchorMax = new Vector2(1f, 1f);
        cRect.pivot = new Vector2(0.5f, 1f);
        cRect.sizeDelta = new Vector2(0f, 0f);
        sr.content = cRect;

        VerticalLayoutGroup vlg = contentGo.GetComponent<VerticalLayoutGroup>();
        vlg.spacing = 6f;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;

        ContentSizeFitter csf = contentGo.GetComponent<ContentSizeFitter>();
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

        // Section 1: PLAYBACK
        UmaYuLiveUi.CreateSectionHeader(contentGo.transform, "Phát Nhạc");
        BuildPlaybackControls(contentGo.transform);

        UmaYuLiveUi.CreateDivider(contentGo.transform);

        // Section 2: CAMERA MODES (5 modes)
        UmaYuLiveUi.CreateSectionHeader(contentGo.transform, "Góc Quay Camera");
        BuildCameraControls(contentGo.transform);

        UmaYuLiveUi.CreateDivider(contentGo.transform);

        // Section 3: STAGE EFFECTS (5 effects)
        UmaYuLiveUi.CreateSectionHeader(contentGo.transform, "Hiệu Ứng Sân Khấu");
        BuildStageFxControls(contentGo.transform);

        UmaYuLiveUi.CreateDivider(contentGo.transform);

        // Section 4: SCREENSHOT
        UmaYuLiveUi.CreateSectionHeader(contentGo.transform, "Ảnh Chụp Sân Khấu");
        BuildScreenshotControls(contentGo.transform);

        UmaYuLiveUi.CreateDivider(contentGo.transform);

        // Section 5: SETTINGS & EXIT (FPS, Lyrics, Exit)
        UmaYuLiveUi.CreateSectionHeader(contentGo.transform, "Cài Đặt & Thoát");
        BuildSettingsControls(contentGo.transform);
    }

    private void BuildPlaybackControls(Transform parent)
    {
        // Row: Play/Pause button + Stop button + Time text
        GameObject row = new GameObject("PlaybackRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
        row.transform.SetParent(parent, false);
        row.GetComponent<LayoutElement>().preferredHeight = 36f;

        HorizontalLayoutGroup hlg = row.GetComponent<HorizontalLayoutGroup>();
        hlg.spacing = 8f;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;
        hlg.childControlWidth = false;
        hlg.childControlHeight = true;

        // Play / Pause Button
        GameObject playGo = UmaYuLiveUi.CreateButton(row.transform, "Btn_PlayPause", "❚❚", UmaYuLiveUi.Green, Color.white, () => {
            TogglePlayPause();
        }, UmaYuLiveUi.GetRoundedRectSprite(8), 14);
        playGo.GetComponent<LayoutElement>().preferredWidth = 44f;
        _playPauseBtnImg = playGo.GetComponent<Image>();
        _playPauseBtnText = playGo.GetComponentInChildren<Text>();

        // Stop Button
        GameObject stopGo = UmaYuLiveUi.CreateButton(row.transform, "Btn_Stop", "■", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            StopPlayback();
        }, UmaYuLiveUi.GetRoundedRectSprite(8), 14);
        stopGo.GetComponent<LayoutElement>().preferredWidth = 36f;

        // Time Text
        _timeText = UmaYuLiveUi.CreateText(row.transform, "TimeText", "00:00 / 00:00", 12, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleRight);
        LayoutElement timeLe = _timeText.gameObject.AddComponent<LayoutElement>();
        timeLe.flexibleWidth = 1f;

        // Progress Bar Slider (reusing _ui.ProgressBar or fallback)
        if (_ui.ProgressBar != null)
        {
            _mainSlider = _ui.ProgressBar;
            _mainSlider.transform.SetParent(parent, false);

            LayoutElement le = _mainSlider.GetComponent<LayoutElement>();
            if (le == null) le = _mainSlider.gameObject.AddComponent<LayoutElement>();
            le.preferredHeight = 22f;
            le.flexibleWidth = 1f;

            // Restyle track, fill, handle
            Transform bgTrans = _mainSlider.transform.Find("Background");
            if (bgTrans != null)
            {
                Image bgImg = bgTrans.GetComponent<Image>();
                if (bgImg != null)
                {
                    bgImg.color = UmaYuLiveUi.ScrollThumb;
                    bgImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(4);
                }
            }
            Transform fillTrans = _mainSlider.transform.Find("Fill Area/Fill");
            if (fillTrans != null)
            {
                Image fillImg = fillTrans.GetComponent<Image>();
                if (fillImg != null)
                {
                    fillImg.color = UmaYuLiveUi.Accent;
                    fillImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(4);
                }
            }
            Transform handleTrans = _mainSlider.transform.Find("Handle Slide Area/Handle");
            if (handleTrans != null)
            {
                Image handleImg = handleTrans.GetComponent<Image>();
                if (handleImg != null)
                {
                    handleImg.color = Color.white;
                    handleImg.sprite = UmaYuLiveUi.GetCircleSprite();
                }
            }

            EventTrigger trigger = _mainSlider.gameObject.GetComponent<EventTrigger>();
            if (trigger == null) trigger = _mainSlider.gameObject.AddComponent<EventTrigger>();
            trigger.triggers.Clear();

            EventTrigger.Entry down = new EventTrigger.Entry { eventID = EventTriggerType.PointerDown };
            down.callback.AddListener((data) => { _isScrubbing = true; });
            trigger.triggers.Add(down);

            EventTrigger.Entry up = new EventTrigger.Entry { eventID = EventTriggerType.PointerUp };
            up.callback.AddListener((data) => {
                _isScrubbing = false;
                OnUserSeek(_mainSlider.value);
            });
            trigger.triggers.Add(up);

            _mainSlider.onValueChanged.RemoveAllListeners();
            _mainSlider.onValueChanged.AddListener((val) => {
                if (_isScrubbing) OnUserSeek(val);
            });
        }
        else
        {
            _mainSlider = CreateStyledSlider(parent, "MainSlider", (val) => {
                OnUserSeek(val);
            });
        }
    }

    private Slider CreateStyledSlider(Transform parent, string name, Action<float> onSeek)
    {
        GameObject sliderGo = new GameObject(name, typeof(RectTransform), typeof(Slider), typeof(LayoutElement));
        sliderGo.transform.SetParent(parent, false);
        sliderGo.GetComponent<LayoutElement>().preferredHeight = 22f;

        Slider slider = sliderGo.GetComponent<Slider>();
        slider.minValue = 0f;
        slider.maxValue = 1f;

        // Track Background
        GameObject bg = UmaYuLiveUi.CreatePanel(sliderGo.transform, "Background", UmaYuLiveUi.ScrollThumb, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform bgRect = bg.GetComponent<RectTransform>();
        bgRect.anchorMin = new Vector2(0f, 0.4f);
        bgRect.anchorMax = new Vector2(1f, 0.6f);
        bgRect.sizeDelta = Vector2.zero;

        // Fill Area
        GameObject fillArea = new GameObject("Fill Area", typeof(RectTransform));
        fillArea.transform.SetParent(sliderGo.transform, false);
        RectTransform fillAreaRect = fillArea.GetComponent<RectTransform>();
        fillAreaRect.anchorMin = new Vector2(0f, 0.4f);
        fillAreaRect.anchorMax = new Vector2(1f, 0.6f);
        fillAreaRect.sizeDelta = Vector2.zero;

        GameObject fill = UmaYuLiveUi.CreatePanel(fillArea.transform, "Fill", UmaYuLiveUi.Accent, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform fillRect = fill.GetComponent<RectTransform>();
        fillRect.sizeDelta = Vector2.zero;
        slider.fillRect = fillRect;

        // Handle
        GameObject handleArea = new GameObject("Handle Slide Area", typeof(RectTransform));
        handleArea.transform.SetParent(sliderGo.transform, false);
        RectTransform handleAreaRect = handleArea.GetComponent<RectTransform>();
        handleAreaRect.anchorMin = new Vector2(0f, 0f);
        handleAreaRect.anchorMax = new Vector2(1f, 1f);
        handleAreaRect.sizeDelta = Vector2.zero;

        GameObject handle = UmaYuLiveUi.CreatePanel(handleArea.transform, "Handle", Color.white, UmaYuLiveUi.GetCircleSprite());
        RectTransform handleRect = handle.GetComponent<RectTransform>();
        handleRect.sizeDelta = new Vector2(14f, 14f);
        slider.handleRect = handleRect;
        slider.targetGraphic = handle.GetComponent<Image>();

        // Event listener
        EventTrigger trigger = sliderGo.AddComponent<EventTrigger>();

        EventTrigger.Entry down = new EventTrigger.Entry { eventID = EventTriggerType.PointerDown };
        down.callback.AddListener((data) => { _isScrubbing = true; });
        trigger.triggers.Add(down);

        EventTrigger.Entry up = new EventTrigger.Entry { eventID = EventTriggerType.PointerUp };
        up.callback.AddListener((data) => {
            _isScrubbing = false;
            if (onSeek != null) onSeek(slider.value);
        });
        trigger.triggers.Add(up);

        slider.onValueChanged.AddListener((val) => {
            if (_isScrubbing && onSeek != null) onSeek(val);
        });

        return slider;
    }

    private Slider CreateCustomSlider(Transform parent, string name, float min, float max, Action<float> onValChanged)
    {
        GameObject sliderGo = new GameObject(name, typeof(RectTransform), typeof(Slider), typeof(LayoutElement));
        sliderGo.transform.SetParent(parent, false);
        sliderGo.GetComponent<LayoutElement>().preferredHeight = 20f;

        Slider slider = sliderGo.GetComponent<Slider>();
        slider.minValue = min;
        slider.maxValue = max;

        GameObject bg = UmaYuLiveUi.CreatePanel(sliderGo.transform, "Background", UmaYuLiveUi.ScrollThumb, UmaYuLiveUi.GetRoundedRectSprite(3));
        RectTransform bgRect = bg.GetComponent<RectTransform>();
        bgRect.anchorMin = new Vector2(0f, 0.4f);
        bgRect.anchorMax = new Vector2(1f, 0.6f);
        bgRect.sizeDelta = Vector2.zero;

        GameObject fillArea = new GameObject("Fill Area", typeof(RectTransform));
        fillArea.transform.SetParent(sliderGo.transform, false);
        RectTransform fillAreaRect = fillArea.GetComponent<RectTransform>();
        fillAreaRect.anchorMin = new Vector2(0f, 0.4f);
        fillAreaRect.anchorMax = new Vector2(1f, 0.6f);
        fillAreaRect.sizeDelta = Vector2.zero;

        GameObject fill = UmaYuLiveUi.CreatePanel(fillArea.transform, "Fill", UmaYuLiveUi.Accent, UmaYuLiveUi.GetRoundedRectSprite(3));
        RectTransform fillRect = fill.GetComponent<RectTransform>();
        fillRect.sizeDelta = Vector2.zero;
        slider.fillRect = fillRect;

        GameObject handleArea = new GameObject("Handle Slide Area", typeof(RectTransform));
        handleArea.transform.SetParent(sliderGo.transform, false);
        RectTransform handleAreaRect = handleArea.GetComponent<RectTransform>();
        handleAreaRect.anchorMin = new Vector2(0f, 0f);
        handleAreaRect.anchorMax = new Vector2(1f, 1f);
        handleAreaRect.sizeDelta = Vector2.zero;

        GameObject handle = UmaYuLiveUi.CreatePanel(handleArea.transform, "Handle", Color.white, UmaYuLiveUi.GetCircleSprite());
        RectTransform handleRect = handle.GetComponent<RectTransform>();
        handleRect.sizeDelta = new Vector2(12f, 12f);
        slider.handleRect = handleRect;
        slider.targetGraphic = handle.GetComponent<Image>();

        slider.onValueChanged.AddListener((val) => {
            if (onValChanged != null) onValChanged(val);
        });

        return slider;
    }

    private void BuildCameraControls(Transform parent)
    {
        string[] modes = new string[] { "auto", "free", "stage", "face", "fov", "live" };
        string[] labels = new string[] { "🎥 Tự Động (Auto)", "🖱 Tự Do (Free)", "🏟 Toàn Cảnh Sân Khấu", "🤳 Cận Mặt (Face Cam)", "👁 Góc Nhìn Thứ Nhất (FOV)", "🎤 Quay Livestream Cầm Tay" };

        for (int i = 0; i < modes.Length; i++)
        {
            string mode = modes[i];
            string label = labels[i];

            GameObject item = UmaYuLiveUi.CreatePanel(parent, "Cam_" + mode, UmaYuLiveUi.BgControl, UmaYuLiveUi.GetRoundedRectSprite(6));
            item.AddComponent<LayoutElement>().preferredHeight = 32f;

            Button btn = item.AddComponent<Button>();
            Image img = item.GetComponent<Image>();
            btn.targetGraphic = img;

            Text txt = UmaYuLiveUi.CreateText(item.transform, "Label", label, 12, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
            RectTransform txtRect = txt.rectTransform;
            txtRect.anchorMin = Vector2.zero;
            txtRect.anchorMax = Vector2.one;
            txtRect.offsetMin = new Vector2(12f, 0f);
            txtRect.offsetMax = new Vector2(-8f, 0f);

            btn.onClick.AddListener(() => {
                SetCameraMode(mode);
            });

            _cameraModeIndicators[mode] = img;
            _cameraModeTexts[mode] = txt;
        }

        _fovDistancePanel = UmaYuLiveUi.CreatePanel(parent, "FovDistancePanel", new Color(0.14f, 0.15f, 0.18f, 0.95f), UmaYuLiveUi.GetRoundedRectSprite(6));
        LayoutElement fovLe = _fovDistancePanel.AddComponent<LayoutElement>();
        fovLe.preferredHeight = 52f;

        VerticalLayoutGroup fovVlg = _fovDistancePanel.AddComponent<VerticalLayoutGroup>();
        fovVlg.padding = new RectOffset(10, 10, 6, 6);
        fovVlg.spacing = 3f;
        fovVlg.childControlWidth = true;
        fovVlg.childControlHeight = false;
        fovVlg.childForceExpandWidth = true;
        fovVlg.childForceExpandHeight = false;

        GameObject hdrRow = new GameObject("FovHdrRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
        hdrRow.transform.SetParent(_fovDistancePanel.transform, false);
        hdrRow.GetComponent<LayoutElement>().preferredHeight = 16f;

        HorizontalLayoutGroup hdrHlg = hdrRow.GetComponent<HorizontalLayoutGroup>();
        hdrHlg.childControlWidth = false;
        hdrHlg.childControlHeight = true;
        hdrHlg.childForceExpandWidth = false;
        hdrHlg.childForceExpandHeight = true;

        Text fovTitle = UmaYuLiveUi.CreateText(hdrRow.transform, "Title", "📏 Cự Ly Cận Mặt", 11, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        fovTitle.rectTransform.sizeDelta = new Vector2(130f, 16f);

        _fovDistanceValText = UmaYuLiveUi.CreateText(hdrRow.transform, "Val", "0.55m", 11, UmaYuLiveUi.Accent, FontStyle.Bold, TextAnchor.MiddleRight);
        _fovDistanceValText.rectTransform.sizeDelta = new Vector2(70f, 16f);

        _fovDistanceSlider = CreateCustomSlider(_fovDistancePanel.transform, "FovDistSlider", 0.25f, 2.0f, (val) => {
            var dir = Gallop.Live.Director.Instance;
            if (dir != null)
            {
                dir.FovDistance = val;
            }
            if (_fovDistanceValText != null)
            {
                _fovDistanceValText.text = $"{val:0.00}m";
            }
        });

        _fovDistancePanel.SetActive(false);
    }

    private void BuildStageFxControls(Transform parent)
    {
        string[] fxKeys = new string[] { "face", "stage", "cyalume", "monitor", "laser" };
        string[] fxLabels = new string[] { "😊 Biểu Cảm Mặt", "💡 Đèn Sân Khấu", "🔦 Đèn Cyalume", "📺 Màn Hình LED", "⚡ Hiệu Ứng Laser" };

        for (int i = 0; i < fxKeys.Length; i++)
        {
            string key = fxKeys[i];
            string label = fxLabels[i];

            GameObject row = UmaYuLiveUi.CreatePanel(parent, "Fx_" + key, UmaYuLiveUi.BgControl, UmaYuLiveUi.GetRoundedRectSprite(6));
            row.AddComponent<LayoutElement>().preferredHeight = 32f;

            Button btn = row.AddComponent<Button>();
            Image rowImg = row.GetComponent<Image>();
            btn.targetGraphic = rowImg;

            Text txt = UmaYuLiveUi.CreateText(row.transform, "Label", label, 12, UmaYuLiveUi.TextPrimary, FontStyle.Normal, TextAnchor.MiddleLeft);
            txt.rectTransform.anchorMin = Vector2.zero;
            txt.rectTransform.anchorMax = Vector2.one;
            txt.rectTransform.offsetMin = new Vector2(12f, 0f);
            txt.rectTransform.offsetMax = new Vector2(-46f, 0f);

            // Toggle background pill (container for switch)
            GameObject switchBg = UmaYuLiveUi.CreatePanel(row.transform, "SwitchBg", new Color(0.12f, 0.13f, 0.15f, 1f), UmaYuLiveUi.GetRoundedRectSprite(8));
            RectTransform sRect = switchBg.GetComponent<RectTransform>();
            sRect.anchorMin = new Vector2(1f, 0.5f);
            sRect.anchorMax = new Vector2(1f, 0.5f);
            sRect.sizeDelta = new Vector2(34f, 18f);
            sRect.anchoredPosition = new Vector2(-12f, 0f);

            // Toggle Indicator Dot
            GameObject dotGo = UmaYuLiveUi.CreatePanel(switchBg.transform, "Dot", UmaYuLiveUi.Accent, UmaYuLiveUi.GetCircleSprite());
            RectTransform dotRect = dotGo.GetComponent<RectTransform>();
            dotRect.anchorMin = new Vector2(0.5f, 0.5f);
            dotRect.anchorMax = new Vector2(0.5f, 0.5f);
            dotRect.sizeDelta = new Vector2(12f, 12f);
            dotRect.anchoredPosition = new Vector2(7f, 0f);

            Image dotImg = dotGo.GetComponent<Image>();
            _fxIndicators[key] = dotImg;
            _fxIndicatorRects[key] = dotRect;

            btn.onClick.AddListener(() => {
                ToggleFx(key);
            });
        }
    }

    private void BuildScreenshotControls(Transform parent)
    {
        // 1. Take Screenshot Button
        GameObject snapGo = UmaYuLiveUi.CreateButton(parent, "Btn_TakeScreenshot", "📸 Chụp Ảnh Sân Khấu", UmaYuLiveUi.Accent, Color.white, () => {
            TakeScreenshot();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 12);
        snapGo.AddComponent<LayoutElement>().preferredHeight = 34f;

        // 2. Resolution Scale Row (1x, 2x)
        GameObject scaleRow = new GameObject("ScaleRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
        scaleRow.transform.SetParent(parent, false);
        scaleRow.GetComponent<LayoutElement>().preferredHeight = 28f;

        HorizontalLayoutGroup hlg = scaleRow.GetComponent<HorizontalLayoutGroup>();
        hlg.spacing = 6f;
        hlg.childForceExpandWidth = false;
        hlg.childForceExpandHeight = true;
        hlg.childControlWidth = false;
        hlg.childControlHeight = true;

        Text scaleLabel = UmaYuLiveUi.CreateText(scaleRow.transform, "ScaleLabel", "Độ phân giải:", 11, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        scaleLabel.gameObject.AddComponent<LayoutElement>().preferredWidth = 90f;

        // 1x Button
        GameObject btn1x = UmaYuLiveUi.CreateButton(scaleRow.transform, "Scale_1x", "1x", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            SetScreenshotScale(1);
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        btn1x.GetComponent<LayoutElement>().preferredWidth = 48f;
        _scale1xBtnImg = btn1x.GetComponent<Image>();
        _scale1xBtnText = btn1x.GetComponentInChildren<Text>();

        // 2x Button
        GameObject btn2x = UmaYuLiveUi.CreateButton(scaleRow.transform, "Scale_2x", "2x", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            SetScreenshotScale(2);
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        btn2x.GetComponent<LayoutElement>().preferredWidth = 48f;
        _scale2xBtnImg = btn2x.GetComponent<Image>();
        _scale2xBtnText = btn2x.GetComponentInChildren<Text>();

        RefreshScreenshotScaleButtons();

        // 3. Open Folder Button
        GameObject folderGo = UmaYuLiveUi.CreateButton(parent, "Btn_OpenScreenshotFolder", "📁 Mở Thư Mục Ảnh", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            UmaYuSharedConfig.OpenScreenshotFolder();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        folderGo.AddComponent<LayoutElement>().preferredHeight = 28f;

        // 4. Feedback Status Text
        _screenshotStatusText = UmaYuLiveUi.CreateText(parent, "ScreenshotStatus", "", 11, UmaYuLiveUi.Green, FontStyle.Normal, TextAnchor.MiddleCenter);
        _screenshotStatusText.gameObject.AddComponent<LayoutElement>().preferredHeight = 20f;
    }

    private void BuildSettingsControls(Transform parent)
    {
        // FPS Pill Buttons
        GameObject fpsLabel = UmaYuLiveUi.CreateText(parent, "FpsLabel", "Tốc Độ Khung Hình (FPS):", 12, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft).gameObject;
        fpsLabel.AddComponent<LayoutElement>().preferredHeight = 20f;

        GameObject fpsRow = new GameObject("FpsRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
        fpsRow.transform.SetParent(parent, false);
        fpsRow.GetComponent<LayoutElement>().preferredHeight = 30f;

        HorizontalLayoutGroup hlg = fpsRow.GetComponent<HorizontalLayoutGroup>();
        hlg.spacing = 6f;
        hlg.childForceExpandWidth = true;
        hlg.childForceExpandHeight = true;
        hlg.childControlWidth = true;
        hlg.childControlHeight = true;

        int[] fpsValues = new int[] { 30, 60, 120 };
        for (int i = 0; i < fpsValues.Length; i++)
        {
            int fps = fpsValues[i];
            int idx = (fps == 30) ? 1 : ((fps == 120) ? 2 : 0);

            GameObject fpsBtnGo = UmaYuLiveUi.CreateButton(fpsRow.transform, "Fps_" + fps, fps.ToString(), UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
                _ui.SetFrameRate(idx);
                RefreshFpsButtons();
            }, UmaYuLiveUi.GetRoundedRectSprite(6), 12);

            _fpsBtnImgs[fps] = fpsBtnGo.GetComponent<Image>();
            _fpsBtnTexts[fps] = fpsBtnGo.GetComponentInChildren<Text>();
        }
        RefreshFpsButtons();

        // Toggle Lyrics Button
        GameObject lyricsRow = UmaYuLiveUi.CreateButton(parent, "Btn_LyricsToggle", "📝 Lời Bài Hát (Karaoke)", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            ToggleLyricsDisplay();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 12);
        lyricsRow.AddComponent<LayoutElement>().preferredHeight = 32f;
        _lyricsBtnImg = lyricsRow.GetComponent<Image>();
        _lyricsBtnText = lyricsRow.GetComponentInChildren<Text>();

        // Exit Live Button (↩)
        GameObject exitLiveRow = UmaYuLiveUi.CreateButton(parent, "Btn_ExitLive", "↩ Thoát Màn Diễn (Exit Live)", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            if (Gallop.Live.Director.Instance != null)
            {
                Gallop.Live.Director.Instance.RequestExitLive();
            }
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 12);
        exitLiveRow.AddComponent<LayoutElement>().preferredHeight = 32f;

        // Quit Application Button (✕)
        GameObject quitRow = UmaYuLiveUi.CreateButton(parent, "Btn_QuitApp", "✕ Đóng Cửa Sổ (Quit)", UmaYuLiveUi.Red, Color.white, () => {
            UmaYuIpcServer.RequestQuit();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 12);
        quitRow.AddComponent<LayoutElement>().preferredHeight = 32f;
    }

    // -------------------------------------------------------------
    // COLUMN 3: HEADER BAR (TOP)
    // -------------------------------------------------------------
    private void BuildHeaderBar(Transform root)
    {
        GameObject headerGo = UmaYuLiveUi.CreatePanel(root, "HeaderBar", new Color(0.12f, 0.125f, 0.135f, 0.90f), UmaYuLiveUi.GetFlatSprite());
        _headerBar = headerGo.GetComponent<RectTransform>();
        _headerBar.anchorMin = new Vector2(0f, 1f);
        _headerBar.anchorMax = new Vector2(1f, 1f);
        _headerBar.pivot = new Vector2(0.5f, 1f);
        _headerBar.sizeDelta = new Vector2(0f, 42f);
        _headerBar.anchoredPosition = Vector2.zero;

        // Song Title
        string songName = "Winning Live Concert";
        if (Gallop.Live.Director.Instance != null && Gallop.Live.Director.Instance.live != null)
        {
            if (!string.IsNullOrEmpty(Gallop.Live.Director.Instance.live.SongName))
                songName = Gallop.Live.Director.Instance.live.SongName;
            else if (Gallop.Live.Director.Instance.live.MusicId > 0)
                songName = "Live " + Gallop.Live.Director.Instance.live.MusicId;
        }

        _songTitleText = UmaYuLiveUi.CreateText(headerGo.transform, "SongTitle", "🎵  " + songName, 13, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform tRect = _songTitleText.rectTransform;
        tRect.anchorMin = new Vector2(0f, 0f);
        tRect.anchorMax = new Vector2(0.5f, 1f);
        tRect.offsetMin = new Vector2(16f, 0f);
        tRect.offsetMax = new Vector2(0f, 0f);

        // Recording Badge & VMD save info
        if (_ui.RecordingUI != null)
        {
            _ui.RecordingUI.transform.SetParent(headerGo.transform, false);
            RectTransform recRect = _ui.RecordingUI.GetComponent<RectTransform>();
            recRect.anchorMin = new Vector2(0.5f, 0.5f);
            recRect.anchorMax = new Vector2(0.5f, 0.5f);
            recRect.sizeDelta = new Vector2(200f, 28f);
            recRect.anchoredPosition = Vector2.zero;

            if (_ui.RecordingText != null)
            {
                _ui.RecordingText.color = UmaYuLiveUi.Red;
                _ui.RecordingText.font = UmaYuLiveUi.GetDefaultFont();
                _ui.RecordingText.fontSize = 12;
                _ui.RecordingText.alignment = TextAnchor.MiddleCenter;
            }
        }

        // Pin UI button on the right
        GameObject pinGo = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_PinSidebar", "📌 Ghim", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            TogglePinSidebar();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        RectTransform pinRect = pinGo.GetComponent<RectTransform>();
        pinRect.anchorMin = new Vector2(1f, 0.5f);
        pinRect.anchorMax = new Vector2(1f, 0.5f);
        pinRect.sizeDelta = new Vector2(76f, 28f);
        pinRect.anchoredPosition = new Vector2(-114f, 0f);
        _headerPinBtnImg = pinGo.GetComponent<Image>();

        // Toggle Performers Sidebar Button on the Right
        GameObject perfBtnGo = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_TogglePerformers", "👥 Đội Hình", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            TogglePerformersSidebar();
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);

        RectTransform pbRect = perfBtnGo.GetComponent<RectTransform>();
        pbRect.anchorMin = new Vector2(1f, 0.5f);
        pbRect.anchorMax = new Vector2(1f, 0.5f);
        pbRect.sizeDelta = new Vector2(90f, 28f);
        pbRect.anchoredPosition = new Vector2(-16f, 0f);

        // Bottom thin border
        GameObject div = UmaYuLiveUi.CreatePanel(headerGo.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform divRect = div.GetComponent<RectTransform>();
        divRect.anchorMin = new Vector2(0f, 0f);
        divRect.anchorMax = new Vector2(1f, 0f);
        divRect.sizeDelta = new Vector2(0f, 1f);
        divRect.anchoredPosition = Vector2.zero;
    }

    // -------------------------------------------------------------
    // COLUMN 4: RIGHT SIDEBAR (PERFORMERS)
    // -------------------------------------------------------------
    private void BuildRightSidebar(Transform root)
    {
        GameObject rightGo = UmaYuLiveUi.CreatePanel(root, "Column4_Performers", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        _rightContainer = rightGo.GetComponent<RectTransform>();
        _rightContainer.anchorMin = new Vector2(1f, 0f);
        _rightContainer.anchorMax = new Vector2(1f, 1f);
        _rightContainer.pivot = new Vector2(1f, 0.5f);
        _rightContainer.sizeDelta = new Vector2(240f, 0f);
        _rightContainer.anchoredPosition = new Vector2(240f, 0f); // Closed by default

        // Header Title
        GameObject headerGo = new GameObject("Header", typeof(RectTransform));
        headerGo.transform.SetParent(rightGo.transform, false);
        RectTransform hRect = headerGo.GetComponent<RectTransform>();
        hRect.anchorMin = new Vector2(0f, 1f);
        hRect.anchorMax = new Vector2(1f, 1f);
        hRect.pivot = new Vector2(0.5f, 1f);
        hRect.sizeDelta = new Vector2(0f, 48f);
        hRect.anchoredPosition = Vector2.zero;

        _performersCountText = UmaYuLiveUi.CreateText(headerGo.transform, "Title", "ĐỘI HÌNH", 13, UmaYuLiveUi.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        _performersCountText.rectTransform.anchorMin = Vector2.zero;
        _performersCountText.rectTransform.anchorMax = Vector2.one;
        _performersCountText.rectTransform.offsetMin = new Vector2(16f, 0f);
        _performersCountText.rectTransform.offsetMax = new Vector2(-44f, 0f);

        // Close button (✕)
        GameObject closeGo = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_ClosePerf", "✕", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            _rightSidebarVisible = false;
            _rightTargetX = 240f;
        }, UmaYuLiveUi.GetRoundedRectSprite(6), 11);
        RectTransform closeRect = closeGo.GetComponent<RectTransform>();
        closeRect.anchorMin = new Vector2(1f, 0.5f);
        closeRect.anchorMax = new Vector2(1f, 0.5f);
        closeRect.sizeDelta = new Vector2(26f, 26f);
        closeRect.anchoredPosition = new Vector2(-12f, 0f);

        GameObject div = UmaYuLiveUi.CreatePanel(rightGo.transform, "Divider", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform dRect = div.GetComponent<RectTransform>();
        dRect.anchorMin = new Vector2(0f, 1f);
        dRect.anchorMax = new Vector2(1f, 1f);
        dRect.sizeDelta = new Vector2(0f, 1f);
        dRect.anchoredPosition = new Vector2(0f, -48f);

        // Performers Scroll View
        GameObject scrollGo = new GameObject("PerformersScroll", typeof(RectTransform), typeof(ScrollRect));
        scrollGo.transform.SetParent(rightGo.transform, false);
        RectTransform sRect = scrollGo.GetComponent<RectTransform>();
        sRect.anchorMin = Vector2.zero;
        sRect.anchorMax = Vector2.one;
        sRect.offsetMin = new Vector2(8f, 12f);
        sRect.offsetMax = new Vector2(-8f, -49f);

        ScrollRect sr = scrollGo.GetComponent<ScrollRect>();
        sr.horizontal = false;
        sr.vertical = true;
        sr.scrollSensitivity = 20f;

        GameObject vpGo = new GameObject("Viewport", typeof(RectTransform), typeof(RectMask2D));
        vpGo.transform.SetParent(scrollGo.transform, false);
        RectTransform vpRect = vpGo.GetComponent<RectTransform>();
        vpRect.anchorMin = Vector2.zero;
        vpRect.anchorMax = Vector2.one;
        vpRect.sizeDelta = Vector2.zero;
        sr.viewport = vpRect;

        GameObject contentGo = new GameObject("Content", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
        contentGo.transform.SetParent(vpGo.transform, false);
        _performersContent = contentGo.transform;

        RectTransform cRect = contentGo.GetComponent<RectTransform>();
        cRect.anchorMin = new Vector2(0f, 1f);
        cRect.anchorMax = new Vector2(1f, 1f);
        cRect.pivot = new Vector2(0.5f, 1f);
        sr.content = cRect;

        VerticalLayoutGroup vlg = contentGo.GetComponent<VerticalLayoutGroup>();
        vlg.spacing = 6f;
        vlg.childForceExpandWidth = true;
        vlg.childForceExpandHeight = false;
        vlg.childControlWidth = true;
        vlg.childControlHeight = true;

        ContentSizeFitter csf = contentGo.GetComponent<ContentSizeFitter>();
        csf.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
    }

    public void RefreshPerformers()
    {
        if (_performersContent == null) return;

        // Clear previous items
        for (int i = _performersContent.childCount - 1; i >= 0; i--)
        {
            Destroy(_performersContent.GetChild(i).gameObject);
        }

        var director = Gallop.Live.Director.Instance;
        if (director == null || director.CharaContainerScript == null) return;

        int count = director.CharaContainerScript.Count;
        if (_performersCountText != null)
        {
            _performersCountText.text = $"ĐỘI HÌNH — {count} THÀNH VIÊN";
        }

        for (int i = 0; i < count; i++)
        {
            var container = director.CharaContainerScript[i];
            if (container == null) continue;

            string charaName = $"Umamusume #{i + 1}";
            Sprite icon = null;
            if (container.CharaEntry != null)
            {
                charaName = container.CharaEntry.GetName();
                icon = container.CharaEntry.Icon;
            }

            string role = (i == 0) ? "Center (Chính)" : $"Vũ công {i + 1}";

            // Performer Item Card
            GameObject card = UmaYuLiveUi.CreatePanel(_performersContent, "Performer_" + i, UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetRoundedRectSprite(6));
            card.AddComponent<LayoutElement>().preferredHeight = 44f;

            // Avatar Container
            GameObject avatarGo = UmaYuLiveUi.CreatePanel(card.transform, "Avatar", icon != null ? Color.white : UmaYuLiveUi.Accent, icon != null ? icon : UmaYuLiveUi.GetCircleSprite());
            RectTransform avRect = avatarGo.GetComponent<RectTransform>();
            avRect.anchorMin = new Vector2(0f, 0.5f);
            avRect.anchorMax = new Vector2(0f, 0.5f);
            avRect.sizeDelta = new Vector2(32f, 32f);
            avRect.anchoredPosition = new Vector2(22f, 0f);

            // Online indicator dot
            GameObject dotGo = UmaYuLiveUi.CreatePanel(avatarGo.transform, "OnlineDot", UmaYuLiveUi.Green, UmaYuLiveUi.GetCircleSprite());
            RectTransform dotRect = dotGo.GetComponent<RectTransform>();
            dotRect.anchorMin = new Vector2(1f, 0f);
            dotRect.anchorMax = new Vector2(1f, 0f);
            dotRect.sizeDelta = new Vector2(10f, 10f);
            dotRect.anchoredPosition = new Vector2(1f, 1f);

            // Name Text
            Text nameTxt = UmaYuLiveUi.CreateText(card.transform, "Name", charaName, 12, UmaYuLiveUi.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
            nameTxt.rectTransform.anchorMin = new Vector2(0f, 0.5f);
            nameTxt.rectTransform.anchorMax = new Vector2(1f, 1f);
            nameTxt.rectTransform.offsetMin = new Vector2(44f, 0f);
            nameTxt.rectTransform.offsetMax = new Vector2(-8f, 0f);

            // Role Subtext
            Text roleTxt = UmaYuLiveUi.CreateText(card.transform, "Role", role, 10, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
            roleTxt.rectTransform.anchorMin = new Vector2(0f, 0f);
            roleTxt.rectTransform.anchorMax = new Vector2(1f, 0.5f);
            roleTxt.rectTransform.offsetMin = new Vector2(44f, 0f);
            roleTxt.rectTransform.offsetMax = new Vector2(-8f, 0f);
        }
    }

    // -------------------------------------------------------------
    // COLUMN 3: MINI PROGRESS BAR & LYRICS RESTYLE
    // -------------------------------------------------------------
    private void BuildMiniProgressBar(Transform root)
    {
        GameObject miniGo = new GameObject("MiniProgressBarRoot", typeof(RectTransform));
        miniGo.transform.SetParent(root, false);
        _miniProgress = miniGo.GetComponent<RectTransform>();
        _miniProgress.anchorMin = new Vector2(0f, 0f);
        _miniProgress.anchorMax = new Vector2(1f, 0f);
        _miniProgress.sizeDelta = new Vector2(0f, 8f);
        _miniProgress.anchoredPosition = Vector2.zero;

        _miniSlider = CreateStyledSlider(_miniProgress.transform, "MiniSlider", (val) => {
            OnUserSeek(val);
        });
        RectTransform msRect = _miniSlider.GetComponent<RectTransform>();
        msRect.anchorMin = Vector2.zero;
        msRect.anchorMax = Vector2.one;
        msRect.sizeDelta = Vector2.zero;

        _miniProgress.gameObject.SetActive(false);
    }

    private void RestyleLyricsDisplay()
    {
        if (_ui.LyricsText == null) return;

        // Position lyrics at the bottom center of the main stage viewport
        RectTransform lRect = _ui.LyricsText.rectTransform;
        lRect.anchorMin = new Vector2(0.5f, 0f);
        lRect.anchorMax = new Vector2(0.5f, 0f);
        lRect.pivot = new Vector2(0.5f, 0f);
        float w = Mathf.Min(960f, Screen.width * 0.88f);
        lRect.sizeDelta = new Vector2(w, 64f);
        lRect.anchoredPosition = new Vector2(0f, 36f);

        _ui.LyricsText.color = UmaYuLiveUi.TextActive;
        _ui.LyricsText.font = UmaYuLiveUi.GetDefaultFont();
        _ui.LyricsText.fontSize = 24;
        _ui.LyricsText.fontStyle = FontStyle.Bold;
        _ui.LyricsText.alignment = TextAnchor.MiddleCenter;

        // Ensure high contrast on stage with shadow and outline
        Outline outline = _ui.LyricsText.GetComponent<Outline>();
        if (outline == null) outline = _ui.LyricsText.gameObject.AddComponent<Outline>();
        outline.effectColor = new Color(0f, 0f, 0f, 0.95f);
        outline.effectDistance = new Vector2(2f, -2f);

        Shadow shadow = _ui.LyricsText.GetComponent<Shadow>();
        if (shadow == null) shadow = _ui.LyricsText.gameObject.AddComponent<Shadow>();
        shadow.effectColor = new Color(0f, 0f, 0f, 0.85f);
        shadow.effectDistance = new Vector2(3f, -3f);
    }

    // -------------------------------------------------------------
    // FRAME UPDATE & DYNAMIC INTERACTIONS
    // -------------------------------------------------------------
    private void Update()
    {
        UpdateClockAndScrubber();
        UpdateCameraModeHighlights();
        UpdateFxIndicators();
        UpdateLyricsButtonVisual();
        UpdateScreenshotTimer();
        UpdateAutoHide();
        CheckSongTitleUpdate();
        CheckPerformerUpdates();
    }

    private void CheckSongTitleUpdate()
    {
        if (_songTitleText == null) return;
        var director = Gallop.Live.Director.Instance;
        if (director == null || director.live == null) return;

        string songName = null;
        if (!string.IsNullOrEmpty(director.live.SongName))
            songName = director.live.SongName;
        else if (director.live.MusicId > 0)
            songName = "Live " + director.live.MusicId;

        if (!string.IsNullOrEmpty(songName))
        {
            string expected = "🎵  " + songName;
            if (_songTitleText.text != expected)
            {
                _songTitleText.text = expected;
            }
        }
    }

    private void CheckPerformerUpdates()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null || director.CharaContainerScript == null) return;
        int count = director.CharaContainerScript.Count;
        if (count != _lastPerformerCount && count > 0)
        {
            _lastPerformerCount = count;
            RefreshPerformers();
        }
    }

    private void UpdateLyricsButtonVisual()
    {
        if (_ui == null || _ui.LyricsText == null) return;
        bool lyricsOn = _ui.LyricsText.gameObject.activeSelf;
        if (_lyricsBtnImg != null)
        {
            _lyricsBtnImg.color = lyricsOn ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;
        }
        if (_lyricsBtnText != null)
        {
            _lyricsBtnText.color = lyricsOn ? UmaYuLiveUi.TextActive : UmaYuLiveUi.TextMuted;
            _lyricsBtnText.fontStyle = lyricsOn ? FontStyle.Bold : FontStyle.Normal;
        }
    }

    private void UpdateScreenshotTimer()
    {
        if (_screenshotStatusTimer > 0f)
        {
            _screenshotStatusTimer -= Time.deltaTime;
            if (_screenshotStatusTimer <= 0f && _screenshotStatusText != null)
            {
                _screenshotStatusText.text = "";
            }
        }
    }

    private void UpdateClockAndScrubber()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        float curTime = director._liveCurrentTime;
        float totalTime = director.totalTime > 0 ? director.totalTime : 1f;

        if (_timeText != null)
        {
            TimeSpan cur = TimeSpan.FromSeconds(Mathf.Max(0, curTime));
            TimeSpan tot = TimeSpan.FromSeconds(Mathf.Max(0, totalTime));
            _timeText.text = $"{cur:mm\\:ss} / {tot:mm\\:ss}";
        }

        if (!_isScrubbing)
        {
            float norm = Mathf.Clamp01(curTime / totalTime);
            if (_mainSlider != null) _mainSlider.SetValueWithoutNotify(norm);
            if (_miniSlider != null) _miniSlider.SetValueWithoutNotify(norm);
        }

        // Update Play/Pause button visual
        bool isPaused = director._isPaused;
        if (_playPauseBtnText != null)
        {
            _playPauseBtnText.text = isPaused ? "▶" : "❚❚";
        }
        if (_playPauseBtnImg != null)
        {
            _playPauseBtnImg.color = isPaused ? UmaYuLiveUi.Green : UmaYuLiveUi.Accent;
        }
    }

    private void UpdateCameraModeHighlights()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        string currentMode = director.CameraMode;
        foreach (var pair in _cameraModeIndicators)
        {
            bool isCurrent = string.Equals(pair.Key, currentMode, StringComparison.OrdinalIgnoreCase);
            pair.Value.color = isCurrent ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;

            if (_cameraModeTexts.TryGetValue(pair.Key, out Text txt))
            {
                txt.color = isCurrent ? UmaYuLiveUi.TextActive : UmaYuLiveUi.TextMuted;
                txt.fontStyle = isCurrent ? FontStyle.Bold : FontStyle.Normal;
            }
        }

        bool isFace = string.Equals(currentMode, "face", StringComparison.OrdinalIgnoreCase);
        if (_fovDistancePanel != null && _fovDistancePanel.activeSelf != isFace)
        {
            _fovDistancePanel.SetActive(isFace);
        }

        if (isFace && _fovDistanceSlider != null)
        {
            float dist = director.FovDistance;
            if (!Mathf.Approximately(_fovDistanceSlider.value, dist))
            {
                _fovDistanceSlider.SetValueWithoutNotify(dist);
                if (_fovDistanceValText != null)
                {
                    _fovDistanceValText.text = $"{dist:0.00}m";
                }
            }
        }
    }

    private void UpdateFxIndicators()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        SetDotColor("face", director.FaceEnabled);
        SetDotColor("stage", director.FxStageEnabled);
        SetDotColor("cyalume", director.FxCyalumeEnabled);
        SetDotColor("monitor", director.FxMonitorEnabled);
        SetDotColor("laser", director.FxLaserEnabled);
    }

    private void SetDotColor(string key, bool enabled)
    {
        if (_fxIndicators.TryGetValue(key, out Image img))
        {
            img.color = enabled ? UmaYuLiveUi.Green : new Color(0.45f, 0.48f, 0.53f, 1f);
        }
        if (_fxIndicatorRects.TryGetValue(key, out RectTransform rect))
        {
            rect.anchoredPosition = new Vector2(enabled ? 7f : -7f, 0f);
        }
    }

    private void RefreshFpsButtons()
    {
        int currentFps = Config.Instance != null ? Config.Instance.GetTargetFrameRate() : 60;
        foreach (var pair in _fpsBtnImgs)
        {
            bool isCurrent = (pair.Key == currentFps);
            pair.Value.color = isCurrent ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;

            if (_fpsBtnTexts.TryGetValue(pair.Key, out Text txt))
            {
                txt.color = isCurrent ? UmaYuLiveUi.TextActive : UmaYuLiveUi.TextMuted;
            }
        }
    }

    private void UpdateAutoHide()
    {
        Vector2 mouse = Input.mousePosition;
        float screenW = Screen.width;
        float screenH = Screen.height;

        bool mouseOnLeft = mouse.x < 320f && mouse.y >= 0 && mouse.y <= screenH;
        bool mouseAtLeftEdge = mouse.x < 48f && mouse.y >= 0 && mouse.y <= screenH;
        bool mouseAtBottom = mouse.y < 28f;

        if (_isPinned)
        {
            _leftTargetX = 0f;
            _mouseLeaveTimer = 0f;
        }
        else
        {
            bool isSidebarVisible = (_leftContainer != null && _leftContainer.anchoredPosition.x > -200f);
            if (isSidebarVisible)
            {
                if (mouseOnLeft)
                {
                    _mouseLeaveTimer = 0f;
                    _leftTargetX = 0f;
                }
                else
                {
                    _mouseLeaveTimer += Time.deltaTime;
                    if (_mouseLeaveTimer > AutoHideDelay)
                    {
                        _leftTargetX = -312f;
                    }
                }
            }
            else
            {
                if (mouseAtLeftEdge)
                {
                    _mouseLeaveTimer = 0f;
                    _leftTargetX = 0f;
                }
                else
                {
                    _leftTargetX = -312f;
                }
            }
        }

        // Animate left container
        if (_leftContainer != null)
        {
            Vector2 cur = _leftContainer.anchoredPosition;
            cur.x = Mathf.Lerp(cur.x, _leftTargetX, Time.deltaTime * 10f);
            _leftContainer.anchoredPosition = cur;
        }

        // Auto-hide Right container (Performers)
        if (_rightContainer != null)
        {
            bool mouseOnRight = mouse.x > (screenW - 260f) && mouse.y >= 0 && mouse.y <= screenH;
            if (_rightSidebarVisible)
            {
                if (!mouseOnRight)
                {
                    _rightLeaveTimer += Time.deltaTime;
                    if (_rightLeaveTimer > 4.0f)
                    {
                        _rightSidebarVisible = false;
                        _rightTargetX = 240f;
                    }
                }
                else
                {
                    _rightLeaveTimer = 0f;
                }
            }

            Vector2 cur = _rightContainer.anchoredPosition;
            cur.x = Mathf.Lerp(cur.x, _rightTargetX, Time.deltaTime * 10f);
            _rightContainer.anchoredPosition = cur;
        }

        // Mini progress bar: show when sidebar is hidden
        if (_miniProgress != null)
        {
            bool shouldShowMini = (_leftContainer != null && _leftContainer.anchoredPosition.x < -150f);
            _miniProgress.gameObject.SetActive(shouldShowMini);
            if (shouldShowMini && mouseAtBottom)
            {
                _miniProgress.sizeDelta = new Vector2(0f, 16f);
            }
            else if (shouldShowMini)
            {
                _miniProgress.sizeDelta = new Vector2(0f, 6f);
            }
        }
    }

    // -------------------------------------------------------------
    // ACTION HANDLERS
    // -------------------------------------------------------------
    private void TogglePlayPause()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        if (director._isPaused)
            director.ResumeLive();
        else
            director.PauseLive();

        UmaYuIpcServer.NotifyStateChanged();
    }

    private void StopPlayback()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        director.SeekLive(0f);
        director.PauseLive();

        UmaYuIpcServer.NotifyStateChanged();
    }

    private void OnUserSeek(float norm)
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        float targetSecs = norm * director.totalTime;
        director.SeekLive(targetSecs);

        if (_mainSlider != null)
        {
            _mainSlider.SetValueWithoutNotify(norm);
        }

        UmaYuIpcServer.NotifyStateChanged();
    }

    private void SetCameraMode(string mode)
    {
        var director = Gallop.Live.Director.Instance;
        if (director != null)
        {
            director.SetCameraMode(mode);
            UmaYuIpcServer.NotifyStateChanged();
        }
    }

    private void CycleCameraMode()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        string[] modes = new string[] { "auto", "free", "stage", "face", "fov", "live" };
        int idx = Array.IndexOf(modes, director.CameraMode);
        int next = (idx + 1) % modes.Length;
        director.SetCameraMode(modes[next]);
        UmaYuIpcServer.NotifyStateChanged();
    }

    private void ToggleFx(string key)
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        switch (key)
        {
            case "face": director.SetFaceEnabled(!director.FaceEnabled); break;
            case "stage": director.SetFxStage(!director.FxStageEnabled); break;
            case "cyalume": director.SetFxCyalume(!director.FxCyalumeEnabled); break;
            case "monitor": director.SetFxMonitor(!director.FxMonitorEnabled); break;
            case "laser": director.SetFxLaser(!director.FxLaserEnabled); break;
        }

        UmaYuIpcServer.NotifyStateChanged();
    }

    private void ToggleAllFx()
    {
        var director = Gallop.Live.Director.Instance;
        if (director == null) return;

        bool targetState = !director.FxStageEnabled;
        director.SetFaceEnabled(targetState);
        director.SetFxStage(targetState);
        director.SetFxCyalume(targetState);
        director.SetFxMonitor(targetState);
        director.SetFxLaser(targetState);

        UmaYuIpcServer.NotifyStateChanged();
    }

    private void TakeScreenshot()
    {
        string path = UmaYuSharedConfig.GenerateScreenshotPath();
        int scale = UmaYuSharedConfig.ScreenshotScale;
        SetScreenshotFeedback("⏳ Đang chụp ảnh...");

        StartCoroutine(UmaYuSharedConfig.CaptureScreenshotCoroutine(path, scale, (success, result) =>
        {
            if (success)
            {
                SetScreenshotFeedback("📸 Đã lưu: " + System.IO.Path.GetFileName(result));
                UmaYuIpcServer.ReportScreenshotSaved(result);
            }
            else
            {
                SetScreenshotFeedback("⚠ Lỗi: " + result);
            }
        }));
    }

    private void SetScreenshotScale(int scale)
    {
        UmaYuSharedConfig.ScreenshotScale = scale;
        UmaYuSharedConfig.Save();
        RefreshScreenshotScaleButtons();
    }

    private void RefreshScreenshotScaleButtons()
    {
        int curScale = UmaYuSharedConfig.ScreenshotScale;
        if (_scale1xBtnImg != null)
        {
            _scale1xBtnImg.color = (curScale == 1) ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;
        }
        if (_scale1xBtnText != null)
        {
            _scale1xBtnText.color = (curScale == 1) ? UmaYuLiveUi.TextActive : UmaYuLiveUi.TextMuted;
            _scale1xBtnText.fontStyle = (curScale == 1) ? FontStyle.Bold : FontStyle.Normal;
        }

        if (_scale2xBtnImg != null)
        {
            _scale2xBtnImg.color = (curScale == 2) ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;
        }
        if (_scale2xBtnText != null)
        {
            _scale2xBtnText.color = (curScale == 2) ? UmaYuLiveUi.TextActive : UmaYuLiveUi.TextMuted;
            _scale2xBtnText.fontStyle = (curScale == 2) ? FontStyle.Bold : FontStyle.Normal;
        }
    }

    private void SetScreenshotFeedback(string msg)
    {
        if (_screenshotStatusText != null)
        {
            _screenshotStatusText.text = msg;
            _screenshotStatusTimer = 3.5f;
        }
    }

    private void ToggleLyricsDisplay()
    {
        if (_ui.LyricsText != null)
        {
            bool active = !_ui.LyricsText.gameObject.activeSelf;
            _ui.LyricsText.gameObject.SetActive(active);
        }
    }
}

/// <summary>
/// Runtime controller for the UmaYu Live 4-column manual editor interface.
/// Replaces legacy editor navigation with a modern 4-column Dark theme layout:
/// - Column 1 (72px Rail): Module icons (Model, Mini, Animation, Facial, Live, Jukebox, Audio, Prop, Map, Settings, HideUI)
/// - Column 2 (260px Sidebar): Primary selection lists (Characters, Animations, Live songs, etc.)
/// - Column 3 (Center 3D Viewport): Stage / model view + Top Header Bar
/// - Column 4 (300px Right Sidebar): Details and secondary controls (Costumes, morph sliders, settings, clips)
/// </summary>
public class UmaYuLiveEditorUiRuntime : MonoBehaviour
{
    private UmaViewerUI _ui;

    // Root containers & overlays
    private RectTransform _rail;
    private RectTransform _headerBar;
    private RectTransform _col2Bg;
    private RectTransform _col4Bg;

    // Header labels
    private Text _headerTitleText;
    private Text _headerSubtitleText;

    // Rail elements
    private readonly Dictionary<string, Image> _railPills = new Dictionary<string, Image>();
    private readonly Dictionary<string, Image> _railIcons = new Dictionary<string, Image>();

    // Modal dark backdrops
    private GameObject _charaSelectBackdrop;
    private GameObject _jukeboxBackdrop;
    private GameObject _messageBackdrop;

    private string _currentModule = "model";
    private bool _uiHidden = false;
    private float _rescanTimer = 0f;

    public void BuildInterface(UmaViewerUI ui)
    {
        _ui = ui;
        Transform uiTransform = ui.transform;

        HideLegacyElements(uiTransform);
        BuildColumn1Rail(uiTransform);
        BuildColumn3HeaderBar(uiTransform);
        BuildSidebarBackgrounds(uiTransform);
        BuildModalBackdrops(uiTransform);
        AdjustPanelLayouts(uiTransform);
        RestyleModals();
        RestyleAll();

        SwitchModule("model");
    }

    public void RefreshInterface()
    {
        RestyleVisibleContainers();
    }

    private void Update()
    {
        _rescanTimer += Time.unscaledDeltaTime;
        if (_rescanTimer >= 0.5f)
        {
            _rescanTimer = 0f;
            RestyleVisibleContainers();
        }

        if (_charaSelectBackdrop != null && _ui != null)
        {
            bool csActive = _ui.SelectCharacterPannel != null && _ui.SelectCharacterPannel.activeSelf;
            if (_charaSelectBackdrop.activeSelf != csActive)
            {
                _charaSelectBackdrop.SetActive(csActive);
                if (csActive) RestyleElement(_ui.SelectCharacterPannel.transform);
            }
        }

        if (_jukeboxBackdrop != null && _ui != null)
        {
            bool jbActive = _ui.JukeboxPanel != null && _ui.JukeboxPanel.gameObject.activeSelf;
            if (_jukeboxBackdrop.activeSelf != jbActive)
            {
                _jukeboxBackdrop.SetActive(jbActive);
                if (jbActive) RestyleElement(_ui.JukeboxPanel.transform);
            }
        }

        if (_messageBackdrop != null && _ui != null)
        {
            bool msgActive = _ui.MessageScrollRect != null && _ui.MessageScrollRect.gameObject.activeSelf;
            if (_messageBackdrop.activeSelf != msgActive)
            {
                _messageBackdrop.SetActive(msgActive);
            }
        }
    }

    private void HideLegacyElements(Transform uiTransform)
    {
        Transform topBar = uiTransform.Find("TopBar");
        if (topBar != null) topBar.gameObject.SetActive(false);

        Transform settingsBtn = uiTransform.Find("Settings");
        if (settingsBtn != null) settingsBtn.gameObject.SetActive(false);

        Transform hideBtn = uiTransform.Find("Hide UI");
        if (hideBtn != null) hideBtn.gameObject.SetActive(false);

        Transform hideBtnAlpha = uiTransform.Find("Hide UI \u03B1");
        if (hideBtnAlpha != null) hideBtnAlpha.gameObject.SetActive(false);

        if (uiTransform.parent != null)
        {
            Transform bgCanvas = uiTransform.parent.Find("BackgroundCanvas");
            if (bgCanvas != null) bgCanvas.gameObject.SetActive(false);

            Transform bg = uiTransform.parent.Find("Background");
            if (bg != null) bg.gameObject.SetActive(false);

            Transform title = uiTransform.parent.Find("Title");
            if (title != null) title.gameObject.SetActive(false);
        }
    }

    private void BuildColumn1Rail(Transform root)
    {
        GameObject railGo = UmaYuLiveUi.CreatePanel(root, "Column1_EditorRail", UmaYuLiveUi.BgRail, UmaYuLiveUi.GetFlatSprite());
        _rail = railGo.GetComponent<RectTransform>();
        _rail.anchorMin = new Vector2(0f, 0f);
        _rail.anchorMax = new Vector2(0f, 1f);
        _rail.pivot = new Vector2(0f, 0.5f);
        _rail.sizeDelta = new Vector2(72f, 0f);
        _rail.anchoredPosition = Vector2.zero;
        _rail.SetAsLastSibling();

        GameObject logoGo = UmaYuLiveUi.CreatePanel(railGo.transform, "BrandLogo", UmaYuLiveUi.Accent, UmaYuLiveUi.GetCircleSprite());
        RectTransform logoRect = logoGo.GetComponent<RectTransform>();
        logoRect.anchorMin = new Vector2(0.5f, 1f);
        logoRect.anchorMax = new Vector2(0.5f, 1f);
        logoRect.sizeDelta = new Vector2(44f, 44f);
        logoRect.anchoredPosition = new Vector2(0f, -28f);

        Text logoTxt = UmaYuLiveUi.CreateText(logoGo.transform, "LogoTxt", "YU", 16, Color.white, FontStyle.Bold, TextAnchor.MiddleCenter);
        logoTxt.rectTransform.anchorMin = Vector2.zero;
        logoTxt.rectTransform.anchorMax = Vector2.one;
        logoTxt.rectTransform.sizeDelta = Vector2.zero;

        CreateRailItem(railGo.transform, "model", "👤", 78f, () => SwitchModule("model"));
        CreateRailItem(railGo.transform, "mini", "🧸", 130f, () => SwitchModule("mini"));
        CreateRailItem(railGo.transform, "animation", "🎬", 182f, () => SwitchModule("animation"));
        CreateRailItem(railGo.transform, "facial", "😊", 234f, () => SwitchModule("facial"));
        CreateRailItem(railGo.transform, "live", "🎵", 286f, () => SwitchModule("live"));
        CreateRailItem(railGo.transform, "jukebox", "📻", 338f, () => SwitchModule("jukebox"));
        CreateRailItem(railGo.transform, "sounds", "🔊", 390f, () => SwitchModule("sounds"));
        CreateRailItem(railGo.transform, "props", "📦", 442f, () => SwitchModule("props"));
        CreateRailItem(railGo.transform, "scenes", "🗺️", 494f, () => SwitchModule("scenes"));

        GameObject divGo = UmaYuLiveUi.CreateDivider(railGo.transform);
        RectTransform divRect = divGo.GetComponent<RectTransform>();
        divRect.anchorMin = new Vector2(0.5f, 1f);
        divRect.anchorMax = new Vector2(0.5f, 1f);
        divRect.sizeDelta = new Vector2(36f, 1f);
        divRect.anchoredPosition = new Vector2(0f, -548f);

        CreateRailItem(railGo.transform, "settings", "⚙️", 562f, () => SwitchModule("settings"));
        CreateRailBottomItem(railGo.transform, "hide_ui", "👁️", () => ToggleUiVisibility());
    }

    private void CreateRailItem(Transform parent, string modKey, string icon, float topY, Action onClick)
    {
        GameObject pillGo = UmaYuLiveUi.CreatePanel(parent, modKey + "_Pill", Color.white, UmaYuLiveUi.GetRoundedRectSprite(4));
        RectTransform pillRect = pillGo.GetComponent<RectTransform>();
        pillRect.anchorMin = new Vector2(0f, 1f);
        pillRect.anchorMax = new Vector2(0f, 1f);
        pillRect.pivot = new Vector2(0f, 0.5f);
        pillRect.sizeDelta = new Vector2(4f, 0f);
        pillRect.anchoredPosition = new Vector2(0f, -topY);
        _railPills[modKey] = pillGo.GetComponent<Image>();

        GameObject btnGo = UmaYuLiveUi.CreatePanel(parent, "Btn_" + modKey, UmaYuLiveUi.BgControl, UmaYuLiveUi.GetCircleSprite());
        RectTransform btnRect = btnGo.GetComponent<RectTransform>();
        btnRect.anchorMin = new Vector2(0.5f, 1f);
        btnRect.anchorMax = new Vector2(0.5f, 1f);
        btnRect.sizeDelta = new Vector2(44f, 44f);
        btnRect.anchoredPosition = new Vector2(0f, -topY);

        Button btn = btnGo.AddComponent<Button>();
        btn.targetGraphic = btnGo.GetComponent<Image>();
        if (onClick != null) btn.onClick.AddListener(() => onClick());

        Text txt = UmaYuLiveUi.CreateText(btnGo.transform, "Icon", icon, 18, Color.white, FontStyle.Normal, TextAnchor.MiddleCenter);
        txt.rectTransform.anchorMin = Vector2.zero;
        txt.rectTransform.anchorMax = Vector2.one;
        txt.rectTransform.sizeDelta = Vector2.zero;

        _railIcons[modKey] = btnGo.GetComponent<Image>();
    }

    private void CreateRailBottomItem(Transform parent, string modKey, string icon, Action onClick)
    {
        GameObject btnGo = UmaYuLiveUi.CreatePanel(parent, "Btn_" + modKey, UmaYuLiveUi.BgControl, UmaYuLiveUi.GetCircleSprite());
        RectTransform btnRect = btnGo.GetComponent<RectTransform>();
        btnRect.anchorMin = new Vector2(0.5f, 0f);
        btnRect.anchorMax = new Vector2(0.5f, 0f);
        btnRect.sizeDelta = new Vector2(44f, 44f);
        btnRect.anchoredPosition = new Vector2(0f, 28f);

        Button btn = btnGo.AddComponent<Button>();
        btn.targetGraphic = btnGo.GetComponent<Image>();
        if (onClick != null) btn.onClick.AddListener(() => onClick());

        Text txt = UmaYuLiveUi.CreateText(btnGo.transform, "Icon", icon, 18, Color.white, FontStyle.Normal, TextAnchor.MiddleCenter);
        txt.rectTransform.anchorMin = Vector2.zero;
        txt.rectTransform.anchorMax = Vector2.one;
        txt.rectTransform.sizeDelta = Vector2.zero;

        _railIcons[modKey] = btnGo.GetComponent<Image>();
    }

    private void BuildColumn3HeaderBar(Transform root)
    {
        GameObject headerGo = UmaYuLiveUi.CreatePanel(root, "Column3_EditorHeaderBar", UmaYuLiveUi.BgHeader, UmaYuLiveUi.GetFlatSprite());
        _headerBar = headerGo.GetComponent<RectTransform>();
        _headerBar.anchorMin = new Vector2(0f, 1f);
        _headerBar.anchorMax = new Vector2(1f, 1f);
        _headerBar.pivot = new Vector2(0f, 1f);
        _headerBar.anchoredPosition = new Vector2(72f, 0f);
        _headerBar.sizeDelta = new Vector2(-72f, 48f);
        _headerBar.SetAsLastSibling();

        _headerTitleText = UmaYuLiveUi.CreateText(headerGo.transform, "HeaderTitle", "CHARACTERS", 15, UmaYuLiveUi.TextPrimary, FontStyle.Bold, TextAnchor.MiddleLeft);
        RectTransform titleRect = _headerTitleText.rectTransform;
        titleRect.anchorMin = new Vector2(0f, 0.5f);
        titleRect.anchorMax = new Vector2(0f, 0.5f);
        titleRect.pivot = new Vector2(0f, 0.5f);
        titleRect.anchoredPosition = new Vector2(16f, 8f);
        titleRect.sizeDelta = new Vector2(300f, 22f);

        _headerSubtitleText = UmaYuLiveUi.CreateText(headerGo.transform, "HeaderSubtitle", "Select an Umamusume character to inspect 3D model and costumes", 11, UmaYuLiveUi.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        RectTransform subRect = _headerSubtitleText.rectTransform;
        subRect.anchorMin = new Vector2(0f, 0.5f);
        subRect.anchorMax = new Vector2(0f, 0.5f);
        subRect.pivot = new Vector2(0f, 0.5f);
        subRect.anchoredPosition = new Vector2(16f, -10f);
        subRect.sizeDelta = new Vector2(500f, 18f);

        GameObject shotBtn = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_Snapshot", "📸 Snapshot", UmaYuLiveUi.Accent, Color.white, () => {
            Screenshot.TakeScreenshot();
        }, null, 12);
        RectTransform shotRect = shotBtn.GetComponent<RectTransform>();
        shotRect.anchorMin = new Vector2(1f, 0.5f);
        shotRect.anchorMax = new Vector2(1f, 0.5f);
        shotRect.pivot = new Vector2(1f, 0.5f);
        shotRect.anchoredPosition = new Vector2(-16f, 0f);
        shotRect.sizeDelta = new Vector2(100f, 32f);

        GameObject camBtn = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_ResetCam", "🔄 Reset Cam", UmaYuLiveUi.BgControl, UmaYuLiveUi.TextPrimary, () => {
            if (CameraOrbit.instance != null)
            {
                CameraOrbit.instance.TargetCenter = Vector3.up * 0.9f;
            }
        }, null, 12);
        RectTransform camRect = camBtn.GetComponent<RectTransform>();
        camRect.anchorMin = new Vector2(1f, 0.5f);
        camRect.anchorMax = new Vector2(1f, 0.5f);
        camRect.pivot = new Vector2(1f, 0.5f);
        camRect.anchoredPosition = new Vector2(-124f, 0f);
        camRect.sizeDelta = new Vector2(100f, 32f);

        GameObject unloadBtn = UmaYuLiveUi.CreateButton(headerGo.transform, "Btn_Unload", "🗑️ Unload", UmaYuLiveUi.Red, Color.white, () => {
            if (UmaViewerBuilder.Instance != null)
            {
                UmaViewerBuilder.Instance.UnloadUma();
                UmaViewerBuilder.Instance.UnloadProp();
            }
        }, null, 12);
        RectTransform unloadRect = unloadBtn.GetComponent<RectTransform>();
        unloadRect.anchorMin = new Vector2(1f, 0.5f);
        unloadRect.anchorMax = new Vector2(1f, 0.5f);
        unloadRect.pivot = new Vector2(1f, 0.5f);
        unloadRect.anchoredPosition = new Vector2(-232f, 0f);
        unloadRect.sizeDelta = new Vector2(85f, 32f);

        GameObject borderGo = UmaYuLiveUi.CreatePanel(headerGo.transform, "BorderLine", UmaYuLiveUi.DividerColor, UmaYuLiveUi.GetFlatSprite());
        RectTransform borderRect = borderGo.GetComponent<RectTransform>();
        borderRect.anchorMin = new Vector2(0f, 0f);
        borderRect.anchorMax = new Vector2(1f, 0f);
        borderRect.sizeDelta = new Vector2(0f, 1f);
        borderRect.anchoredPosition = Vector2.zero;
    }

    private void BuildSidebarBackgrounds(Transform root)
    {
        GameObject go2 = UmaYuLiveUi.CreatePanel(root, "Column2_SidebarBg", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        _col2Bg = go2.GetComponent<RectTransform>();
        _col2Bg.anchorMin = new Vector2(0f, 0f);
        _col2Bg.anchorMax = new Vector2(0f, 1f);
        _col2Bg.pivot = new Vector2(0f, 0.5f);
        _col2Bg.anchoredPosition = new Vector2(72f, -24f);
        _col2Bg.sizeDelta = new Vector2(260f, -48f);
        _col2Bg.SetSiblingIndex(1);

        GameObject go4 = UmaYuLiveUi.CreatePanel(root, "Column4_SidebarBg", UmaYuLiveUi.BgSidebar, UmaYuLiveUi.GetFlatSprite());
        _col4Bg = go4.GetComponent<RectTransform>();
        _col4Bg.anchorMin = new Vector2(1f, 0f);
        _col4Bg.anchorMax = new Vector2(1f, 1f);
        _col4Bg.pivot = new Vector2(1f, 0.5f);
        _col4Bg.anchoredPosition = new Vector2(0f, -24f);
        _col4Bg.sizeDelta = new Vector2(300f, -48f);
        _col4Bg.SetSiblingIndex(2);
    }

    private void BuildModalBackdrops(Transform root)
    {
        _charaSelectBackdrop = CreateModalBackdrop(root, "CharaSelect_Backdrop");
        _jukeboxBackdrop = CreateModalBackdrop(root, "Jukebox_Backdrop");
        _messageBackdrop = CreateModalBackdrop(root, "Message_Backdrop");
    }

    private GameObject CreateModalBackdrop(Transform parent, string name)
    {
        GameObject go = UmaYuLiveUi.CreatePanel(parent, name, new Color32(0x11, 0x12, 0x14, 0xBF), UmaYuLiveUi.GetFlatSprite());
        RectTransform rt = go.GetComponent<RectTransform>();
        rt.anchorMin = Vector2.zero;
        rt.anchorMax = Vector2.one;
        rt.sizeDelta = Vector2.zero;
        rt.anchoredPosition = Vector2.zero;
        go.SetActive(false);
        return go;
    }

    private void AdjustPanelLayouts(Transform root)
    {
        Transform panels = root.Find("Panels");
        if (panels == null) return;

        Transform charaPanel = panels.Find("Characters");
        if (charaPanel != null)
        {
            Transform type = charaPanel.Find("Type");
            SetRect(type, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(72f, -48f), new Vector2(260f, 36f));

            Transform norm = charaPanel.Find("NormalCharacters");
            if (norm != null)
            {
                SetRect(norm.Find("Character List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
                SetRect(norm.Find("Costume List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
                SetRect(norm.Find("Head List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            }

            Transform mob = charaPanel.Find("MobCharacters");
            if (mob != null)
            {
                SetRect(mob.Find("Character List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
                SetRect(mob.Find("Costume List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            }

            Transform mini = charaPanel.Find("MiniCharacters");
            if (mini != null)
            {
                SetRect(mini.Find("Mini Character List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
                SetRect(mini.Find("Mini Costume List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            }
        }

        Transform aniPanel = panels.Find("Animations");
        if (aniPanel != null)
        {
            Transform type = aniPanel.Find("Type");
            SetRect(type, new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(72f, -48f), new Vector2(260f, 36f));

            Transform norm = aniPanel.Find("NormalAnimations");
            if (norm != null)
            {
                SetRect(norm.Find("Animation Set List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
                SetRect(norm.Find("Animation List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            }

            Transform mini = aniPanel.Find("MiniAnimations");
            if (mini != null)
            {
                SetRect(mini.Find("Mini Animation Set List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
                SetRect(mini.Find("Mini Animation List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            }

            Transform pose = aniPanel.Find("CustomPose");
            SetRect(pose, new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -24f), new Vector2(300f, -48f));
        }

        Transform facialPanel = panels.Find("Facial");
        if (facialPanel != null)
        {
            SetRect(facialPanel.Find("Type"), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(72f, -48f), new Vector2(260f, 36f));
            SetRect(facialPanel.Find("Emotion List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
            SetRect(facialPanel.Find("Facial List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -24f), new Vector2(300f, -48f));
        }

        Transform showsPanel = panels.Find("Shows");
        if (showsPanel != null)
        {
            SetRect(showsPanel.Find("Panel"), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(72f, -48f), new Vector2(260f, 36f));
            SetRect(showsPanel.Find("Live List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
            SetRect(showsPanel.Find("Gacha List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
        }

        Transform soundsPanel = panels.Find("Sounds");
        if (soundsPanel != null)
        {
            SetRect(soundsPanel.Find("Panel"), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(0f, 1f), new Vector2(72f, -48f), new Vector2(260f, 36f));
            SetRect(soundsPanel.Find("NormalSound List/NormalSound"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
            SetRect(soundsPanel.Find("NormalSound List/NormalSoundSubList"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
            SetRect(soundsPanel.Find("LiveSound List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -42f), new Vector2(260f, -84f));
            SetRect(soundsPanel.Find("LiveCharaSound List"), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -42f), new Vector2(300f, -84f));
        }

        Transform propPanel = panels.Find("Props");
        if (propPanel != null)
        {
            SetRect(propPanel.Find("Prop List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -24f), new Vector2(260f, -48f));
        }

        Transform scenePanel = panels.Find("Scenes");
        if (scenePanel != null)
        {
            SetRect(scenePanel.Find("Scene List"), new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(0f, 0.5f), new Vector2(72f, -24f), new Vector2(260f, -48f));
        }

        Transform settingsPanel = panels.Find("Settings");
        if (settingsPanel != null)
        {
            SetRect(settingsPanel, new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(1f, 0.5f), new Vector2(0f, -24f), new Vector2(320f, -48f));
        }

        Transform charaSelect = panels.Find("CharaSelect");
        if (charaSelect != null)
        {
            SetRect(charaSelect, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(820f, 680f));
        }

        Transform jukebox = panels.Find("jukebox");
        if (jukebox != null)
        {
            SetRect(jukebox, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(820f, 720f));
        }
    }

    private void SetRect(Transform t, Vector2 min, Vector2 max, Vector2 pivot, Vector2 pos, Vector2 size)
    {
        if (t == null) return;
        RectTransform rt = t.GetComponent<RectTransform>();
        if (rt == null) return;
        rt.anchorMin = min;
        rt.anchorMax = max;
        rt.pivot = pivot;
        rt.anchoredPosition = pos;
        rt.sizeDelta = size;
    }

    private void RestyleModals()
    {
        Transform panels = _ui.transform.Find("Panels");
        if (panels == null) return;

        Transform cs = panels.Find("CharaSelect");
        if (cs != null)
        {
            Image csBg = cs.GetComponent<Image>();
            if (csBg != null)
            {
                csBg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8);
                csBg.color = UmaYuLiveUi.BgContent;
            }

            Transform cancelBtn = cs.Find("CancelButtton");
            if (cancelBtn != null)
            {
                Image cancelImg = cancelBtn.GetComponent<Image>();
                if (cancelImg != null) { cancelImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8); cancelImg.color = UmaYuLiveUi.Red; }
            }

            Transform playBtn = cs.Find("PlayButtton");
            if (playBtn != null)
            {
                Image playImg = playBtn.GetComponent<Image>();
                if (playImg != null) { playImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8); playImg.color = UmaYuLiveUi.Green; }
            }
        }

        Transform jb = panels.Find("jukebox");
        if (jb != null)
        {
            Image jbBg = jb.GetComponent<Image>();
            if (jbBg != null)
            {
                jbBg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8);
                jbBg.color = UmaYuLiveUi.BgContent;
            }

            Transform cancelBtn = jb.Find("CancelButtton");
            if (cancelBtn != null)
            {
                Image cancelImg = cancelBtn.GetComponent<Image>();
                if (cancelImg != null) { cancelImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8); cancelImg.color = UmaYuLiveUi.Red; }
            }

            Transform playBtn = jb.Find("PlayButtton");
            if (playBtn != null)
            {
                Image playImg = playBtn.GetComponent<Image>();
                if (playImg != null) { playImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8); playImg.color = UmaYuLiveUi.Green; }
            }
        }
    }

    public void SwitchModule(string mod)
    {
        _currentModule = mod;

        foreach (var kv in _railPills)
        {
            bool isActive = kv.Key == mod;
            kv.Value.rectTransform.sizeDelta = new Vector2(4f, isActive ? 40f : 0f);
            if (_railIcons.ContainsKey(kv.Key))
            {
                _railIcons[kv.Key].color = isActive ? UmaYuLiveUi.Accent : UmaYuLiveUi.BgControl;
            }
        }

        Transform panels = _ui.transform.Find("Panels");
        if (panels != null)
        {
            for (int i = 0; i < panels.childCount; i++)
            {
                Transform child = panels.GetChild(i);
                string cname = child.name;
                if (cname != "CharaSelect" && cname != "jukebox" && cname != "Message" && cname != "Lyrics")
                {
                    child.gameObject.SetActive(false);
                }
            }
        }

        bool showCol2 = true;
        bool showCol4 = true;

        switch (mod)
        {
            case "model":
                SetHeader("CHARACTERS", "Select an Umamusume character to inspect 3D model and costumes");
                ActivatePanel("Characters");
                EnsureCharacterSubTab("normal");
                showCol2 = true;
                showCol4 = true;
                break;
            case "mini":
                SetHeader("MINI CHARACTERS", "Browse chibi mini models and costumes");
                ActivatePanel("Characters");
                EnsureCharacterSubTab("mini");
                showCol2 = true;
                showCol4 = true;
                break;
            case "animation":
                SetHeader("ANIMATIONS & POSES", "Select motion sets, dance clips and custom poses");
                ActivatePanel("Animations");
                showCol2 = true;
                showCol4 = true;
                break;
            case "facial":
                SetHeader("FACIAL EXPRESSIONS", "Control emotions and face morph target keys");
                ActivatePanel("Facial");
                showCol2 = true;
                showCol4 = true;
                break;
            case "live":
                SetHeader("WINNING LIVE CONCERTS", "Choose live concert songs and stage formations");
                ActivatePanel("Shows");
                showCol2 = true;
                showCol4 = false;
                break;
            case "jukebox":
                SetHeader("JUKEBOX PLAYER", "Listen to game music and winning live tracks");
                showCol2 = false;
                showCol4 = false;
                if (_ui.JukeboxButton != null)
                {
                    _ui.JukeboxButton.onClick.Invoke();
                }
                break;
            case "sounds":
                SetHeader("GAME AUDIO", "Browse BGM, sound effects and character voice clips");
                ActivatePanel("Sounds");
                showCol2 = true;
                showCol4 = true;
                break;
            case "props":
                SetHeader("PROPS VIEWER", "Inspect 3D props, items and accessories");
                ActivatePanel("Props");
                showCol2 = true;
                showCol4 = false;
                break;
            case "scenes":
                SetHeader("SCENES & STAGES", "Explore concert stages and environmental 3D scenes");
                ActivatePanel("Scenes");
                showCol2 = true;
                showCol4 = false;
                break;
            case "settings":
                SetHeader("SETTINGS", "Configure camera controls, graphics, audio and display");
                ActivatePanel("Settings");
                showCol2 = false;
                showCol4 = true;
                break;
        }

        if (_col2Bg != null) _col2Bg.gameObject.SetActive(showCol2);
        if (_col4Bg != null) _col4Bg.gameObject.SetActive(showCol4);

        RestyleAll();
    }

    private void SetHeader(string title, string subtitle)
    {
        if (_headerTitleText != null) _headerTitleText.text = title;
        if (_headerSubtitleText != null) _headerSubtitleText.text = subtitle;
    }

    private void ActivatePanel(string panelName)
    {
        Transform panels = _ui.transform.Find("Panels");
        if (panels != null)
        {
            Transform target = panels.Find(panelName);
            if (target != null)
            {
                target.gameObject.SetActive(true);
            }
        }
    }

    private void EnsureCharacterSubTab(string type)
    {
        Transform charaPanel = _ui.transform.Find("Panels/Characters");
        if (charaPanel == null) return;

        Transform norm = charaPanel.Find("NormalCharacters");
        Transform mob = charaPanel.Find("MobCharacters");
        Transform mini = charaPanel.Find("MiniCharacters");

        if (type == "normal")
        {
            if (norm != null) norm.gameObject.SetActive(true);
            if (mob != null) mob.gameObject.SetActive(false);
            if (mini != null) mini.gameObject.SetActive(false);
        }
        else if (type == "mob")
        {
            if (norm != null) norm.gameObject.SetActive(false);
            if (mob != null) mob.gameObject.SetActive(true);
            if (mini != null) mini.gameObject.SetActive(false);
        }
        else if (type == "mini")
        {
            if (norm != null) norm.gameObject.SetActive(false);
            if (mob != null) mob.gameObject.SetActive(false);
            if (mini != null) mini.gameObject.SetActive(true);
        }
    }

    public void ToggleUiVisibility()
    {
        _uiHidden = !_uiHidden;

        Transform panels = _ui.transform.Find("Panels");
        if (panels != null) panels.gameObject.SetActive(!_uiHidden);

        if (_headerBar != null) _headerBar.gameObject.SetActive(!_uiHidden);
        if (_col2Bg != null) _col2Bg.gameObject.SetActive(!_uiHidden && (_currentModule != "settings" && _currentModule != "jukebox"));
        if (_col4Bg != null) _col4Bg.gameObject.SetActive(!_uiHidden && (_currentModule != "live" && _currentModule != "props" && _currentModule != "scenes" && _currentModule != "jukebox"));

        if (_railIcons.ContainsKey("hide_ui"))
        {
            _railIcons["hide_ui"].color = _uiHidden ? UmaYuLiveUi.Yellow : UmaYuLiveUi.BgControl;
        }
    }

    public void RestyleAll()
    {
        Transform panels = _ui.transform.Find("Panels");
        if (panels != null)
        {
            RestyleElement(panels);
        }
        RestyleVisibleContainers();
    }

    private void RestyleElement(Transform t)
    {
        if (t == null) return;

        Image img = t.GetComponent<Image>();
        if (img != null)
        {
            if (img.sprite == null || img.sprite.name == "UISprite" || img.sprite.name == "Background")
            {
                img.sprite = UmaYuLiveUi.GetRoundedRectSprite(8);
                if (img.color == Color.white)
                {
                    img.color = UmaYuLiveUi.BgControl;
                }
            }
        }

        Button btn = t.GetComponent<Button>();
        if (btn != null && btn.targetGraphic is Image btnImg)
        {
            if (btnImg.sprite == null || btnImg.sprite.name == "UISprite")
            {
                btnImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8);
            }
            ColorBlock cb = btn.colors;
            if (cb.normalColor == Color.white)
            {
                cb.normalColor = UmaYuLiveUi.BgControl;
                cb.highlightedColor = UmaYuLiveUi.BgControlHover;
                cb.pressedColor = new Color32(0x28, 0x2A, 0x2E, 0xFF);
                cb.selectedColor = UmaYuLiveUi.BgControlHover;
                btn.colors = cb;
            }
        }

        Text txt = t.GetComponent<Text>();
        if (txt != null && (txt.color == Color.white || txt.color == Color.black))
        {
            txt.color = UmaYuLiveUi.TextPrimary;
        }

        TMPro.TextMeshProUGUI tmp = t.GetComponent<TMPro.TextMeshProUGUI>();
        if (tmp != null && (tmp.color == Color.white || tmp.color == Color.black))
        {
            tmp.color = UmaYuLiveUi.TextPrimary;
        }

        Scrollbar sb = t.GetComponent<Scrollbar>();
        if (sb != null)
        {
            RectTransform sbrt = sb.GetComponent<RectTransform>();
            if (sbrt != null && sb.direction == Scrollbar.Direction.BottomToTop)
            {
                sbrt.sizeDelta = new Vector2(8f, sbrt.sizeDelta.y);
            }
            Image trackImg = sb.GetComponent<Image>();
            if (trackImg != null)
            {
                trackImg.color = Color.clear;
            }
            if (sb.handleRect != null)
            {
                Image handleImg = sb.handleRect.GetComponent<Image>();
                if (handleImg != null)
                {
                    handleImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(4);
                    handleImg.color = UmaYuLiveUi.ScrollThumb;
                }
            }
        }

        Slider sl = t.GetComponent<Slider>();
        if (sl != null)
        {
            if (sl.fillRect != null)
            {
                Image fillImg = sl.fillRect.GetComponent<Image>();
                if (fillImg != null)
                {
                    fillImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(4);
                    fillImg.color = UmaYuLiveUi.Accent;
                }
            }
            if (sl.handleRect != null)
            {
                Image handleImg = sl.handleRect.GetComponent<Image>();
                if (handleImg != null)
                {
                    handleImg.sprite = UmaYuLiveUi.GetCircleSprite();
                    handleImg.color = Color.white;
                }
            }
        }

        Toggle tog = t.GetComponent<Toggle>();
        if (tog != null && tog.graphic != null)
        {
            Image checkImg = tog.graphic as Image;
            if (checkImg != null)
            {
                checkImg.color = UmaYuLiveUi.Accent;
            }
        }

        for (int i = 0; i < t.childCount; i++)
        {
            Transform child = t.GetChild(i);
            if (child.name == "Column1_EditorRail" || child.name == "Column3_EditorHeaderBar" || child.name == "LeftContainer")
                continue;

            RestyleElement(child);
        }
    }

    private void RestyleVisibleContainers()
    {
        if (_ui == null) return;
        RestyleScrollRect(_ui.CharactersList);
        RestyleScrollRect(_ui.MobCharactersList);
        RestyleScrollRect(_ui.CostumeList);
        RestyleScrollRect(_ui.HeadCostumeList);
        RestyleScrollRect(_ui.MiniCharactersList);
        RestyleScrollRect(_ui.MiniCostumeList);
        RestyleScrollRect(_ui.AnimationSetList);
        RestyleScrollRect(_ui.AnimationList);
        RestyleScrollRect(_ui.MiniAnimationSetList);
        RestyleScrollRect(_ui.MiniAnimationList);
        RestyleScrollRect(_ui.PropList);
        RestyleScrollRect(_ui.SceneList);
        RestyleScrollRect(_ui.LiveList);
        RestyleScrollRect(_ui.LiveSoundList);
        RestyleScrollRect(_ui.LiveCharaSoundList);
        RestyleScrollRect(_ui.NormalSoundList);
        RestyleScrollRect(_ui.NormalSubSoundList);
        RestyleScrollRect(_ui.EmotionList);
        RestyleScrollRect(_ui.DressColorSetList);
    }

    private void RestyleScrollRect(ScrollRect sr)
    {
        if (sr == null || sr.content == null) return;
        for (int i = 0; i < sr.content.childCount; i++)
        {
            Transform child = sr.content.GetChild(i);
            UmaUIContainer container = child.GetComponent<UmaUIContainer>();
            if (container != null)
            {
                RestyleContainer(container);
            }
        }
    }

    private void RestyleContainer(UmaUIContainer c)
    {
        if (c == null) return;
        if (c.Button != null && c.Button.targetGraphic is Image btnImg)
        {
            btnImg.sprite = UmaYuLiveUi.GetRoundedRectSprite(8);
            ColorBlock cb = c.Button.colors;
            cb.normalColor = UmaYuLiveUi.BgControl;
            cb.highlightedColor = UmaYuLiveUi.BgControlHover;
            cb.pressedColor = new Color32(0x28, 0x2A, 0x2E, 0xFF);
            cb.selectedColor = UmaYuLiveUi.Accent;
            c.Button.colors = cb;
        }
        if (c.ToggleImage != null)
        {
            c.ToggleImage.color = UmaYuLiveUi.Accent;
        }
        if (c.Text != null && (c.Text.color == Color.white || c.Text.color == Color.black))
        {
            c.Text.color = UmaYuLiveUi.TextPrimary;
        }
        if (c.TextMesh != null && (c.TextMesh.color == Color.white || c.TextMesh.color == Color.black))
        {
            c.TextMesh.color = UmaYuLiveUi.TextPrimary;
        }
    }
}
