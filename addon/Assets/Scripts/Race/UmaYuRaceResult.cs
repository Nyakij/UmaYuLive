using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Result board of a Race 3D session (Plan 1 Phase 5B, upgraded in Phase 9): the classification as
/// a 2D canvas overlay inside the Unity window, built with the same Live UI kit (<see
/// cref="UmaYuLiveUi"/>) as the rest of UmaYuLive.
///
/// The board lists every uma in final order: rank badge, name, the gap to the winner and the
/// finish time **on the game clock** (`simulator seconds × race_load.clock_scale`, exactly what the
/// 2D Race tab prints). The header names the real race and course from `race_load` instead of a
/// course id. A dismiss tab stays on screen after the board is shown, so the user can hide the
/// overlay to watch the 3D winner and bring the standings back without replaying the race.
///
/// The canvas survives between shows and is destroyed by <see cref="Close"/>.
/// </summary>
public sealed class UmaYuRaceResult
{
    /// <summary>One row of the final classification, already ranked by the controller.</summary>
    public struct Row
    {
        public int Slot;
        public int Order;
        public string Name;
        /// <summary>Simulator finish time, in seconds (the value the trace carried).</summary>
        public float TimeSecs;
        /// <summary>Game-clock finish time (`TimeSecs × clock_scale`), what the board prints.</summary>
        public float GameTimeSecs;
        /// <summary>Game-clock seconds behind the winner, 0 on the winning row.</summary>
        public float GapSecs;
        public bool IsPlayer;
    }

    private const int SortingOrder = 24000;
    private const float CardWidth = 900f;
    private const float RowHeight = 30f;
    private const float RowsTop = 110f;
    private const float TabWidth = 148f;
    private const float TabHeight = 34f;

    private GameObject _root;
    private GameObject _content;
    private GameObject _tab;
    private Image _tabImage;
    private Text _tabLabel;
    private Image _scrimImage;
    private Image _cardImage;
    private Image _accentImage;
    private Text _titleText;
    private Text _subtitleText;
    private Image _dividerImage;
    private Text _rankHeaderText;
    private Text _nameHeaderText;
    private Text _gapHeaderText;
    private Text _timeHeaderText;
    private Text _footerText;
    private Image[] _rowBgImages = new Image[0];
    private Image[] _badgeImages = new Image[0];
    private Text[] _rankTexts = new Text[0];
    private Text[] _nameTexts = new Text[0];
    private Text[] _gapTexts = new Text[0];
    private Text[] _timeTexts = new Text[0];
    private Row[] _rows = new Row[0];
    private string _subtitleFallback = string.Empty;
    private System.Func<string> _subtitleBuilder;

    /// <summary>Invoked when the user taps the dismiss/restore tab.</summary>
    public System.Action Toggled;

    /// <summary>True while the standings are on screen (the dismiss tab alone does not count).</summary>
    public bool IsVisible => _content != null && _content.activeSelf;

    /// <summary>True once the board exists for a finished field, visible or not.</summary>
    public bool IsOpen => _root != null && _content != null;

    /// <summary>Builds (or rebuilds) the board for `rows` and shows it.</summary>
    public void Show(Row[] rows, string subtitle, System.Func<string> subtitleBuilder = null)
    {
        EnsureRoot();

        _rows = rows ?? new Row[0];
        _subtitleFallback = subtitle ?? string.Empty;
        _subtitleBuilder = subtitleBuilder;

        if (_content != null) Object.Destroy(_content);
        _content = BuildContent(_rows, ResolveSubtitle());
        _root.SetActive(true);
        _content.SetActive(true);
        RefreshTab();
    }

    /// <summary>Hides the standings but keeps the dismiss tab so they can be restored.</summary>
    public void Hide()
    {
        if (_content != null) _content.SetActive(false);
        RefreshTab();
    }

    /// <summary>Restores the standings of the finished field after a <see cref="Hide"/>.</summary>
    public void Restore()
    {
        if (_content == null) return;
        _content.SetActive(true);
        RefreshTab();
    }

    /// <summary>Destroys the canvas and every object it created.</summary>
    public void Close()
    {
        if (_root != null) Object.Destroy(_root);
        _root = null;
        _content = null;
        _tab = null;
        _tabImage = null;
        _tabLabel = null;
        _scrimImage = null;
        _cardImage = null;
        _accentImage = null;
        _titleText = null;
        _subtitleText = null;
        _dividerImage = null;
        _rankHeaderText = null;
        _nameHeaderText = null;
        _gapHeaderText = null;
        _timeHeaderText = null;
        _footerText = null;
        _rowBgImages = new Image[0];
        _badgeImages = new Image[0];
        _rankTexts = new Text[0];
        _nameTexts = new Text[0];
        _gapTexts = new Text[0];
        _timeTexts = new Text[0];
        _rows = new Row[0];
        _subtitleFallback = string.Empty;
        _subtitleBuilder = null;
    }

    /// <summary>Updates theme colors and localized labels on the existing Result Board.</summary>
    public void RefreshUi()
    {
        if (_root == null) return;
        RefreshTab();
        if (_content == null) return;

        if (_scrimImage != null) _scrimImage.color = UmaYuRaceUiTheme.ScrimResult;
        if (_cardImage != null) _cardImage.color = UmaYuRaceUiTheme.CardBg;
        if (_accentImage != null) _accentImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_titleText != null)
        {
            _titleText.text = UmaYuRaceUiTheme.ResultTitle();
            _titleText.color = UmaYuRaceUiTheme.TextActive;
        }
        if (_subtitleText != null)
        {
            _subtitleText.text = ResolveSubtitle();
            _subtitleText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_dividerImage != null) _dividerImage.color = UmaYuRaceUiTheme.Divider;
        if (_rankHeaderText != null)
        {
            _rankHeaderText.text = UmaYuRaceUiTheme.ResultRankHeader();
            _rankHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_nameHeaderText != null)
        {
            _nameHeaderText.text = UmaYuRaceUiTheme.ResultNameHeader();
            _nameHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_gapHeaderText != null)
        {
            _gapHeaderText.text = UmaYuRaceUiTheme.ResultMarginHeader();
            _gapHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_timeHeaderText != null)
        {
            _timeHeaderText.text = UmaYuRaceUiTheme.ResultTimeHeader();
            _timeHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_footerText != null)
        {
            _footerText.text = UmaYuRaceUiTheme.ResultFooter();
            _footerText.color = UmaYuRaceUiTheme.TextMuted;
        }

        for (int index = 0; index < _rows.Length; index++)
        {
            Row row = _rows[index];
            if (index < _rowBgImages.Length && _rowBgImages[index] != null)
            {
                _rowBgImages[index].color = row.Order <= 3
                    ? UmaYuRaceUiTheme.RowHighlight
                    : Color.clear;
            }
            if (index < _badgeImages.Length && _badgeImages[index] != null)
            {
                _badgeImages[index].color = UmaYuRaceUiTheme.MedalColor(row.Order);
            }
            if (index < _rankTexts.Length && _rankTexts[index] != null)
            {
                _rankTexts[index].color = UmaYuRaceUiTheme.MedalRankTextColor(row.Order);
            }
            if (index < _nameTexts.Length && _nameTexts[index] != null)
            {
                _nameTexts[index].color = row.IsPlayer
                    ? UmaYuRaceUiTheme.Accent
                    : UmaYuRaceUiTheme.TextPrimary;
            }
            if (index < _gapTexts.Length && _gapTexts[index] != null)
            {
                _gapTexts[index].text = FormatGap(row);
                _gapTexts[index].color = UmaYuRaceUiTheme.TextMuted;
            }
            if (index < _timeTexts.Length && _timeTexts[index] != null)
            {
                _timeTexts[index].color = UmaYuRaceUiTheme.TextPrimary;
            }
        }
    }

    private string ResolveSubtitle()
    {
        return _subtitleBuilder != null ? _subtitleBuilder() : _subtitleFallback;
    }

    private void EnsureRoot()
    {
        if (_root != null) return;

        _root = new GameObject("UmaYuRaceResult");
        Canvas canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        _tab = UmaYuLiveUi.CreateButton(_root.transform, "BoardToggle", string.Empty,
            UmaYuRaceUiTheme.ControlBg, UmaYuRaceUiTheme.TextPrimary, Toggle,
            UmaYuLiveUi.GetRoundedRectSprite(8), 12);
        RectTransform tabRect = _tab.GetComponent<RectTransform>();
        tabRect.anchorMin = new Vector2(1f, 1f);
        tabRect.anchorMax = new Vector2(1f, 1f);
        tabRect.pivot = new Vector2(1f, 1f);
        tabRect.anchoredPosition = new Vector2(-24f, -24f);
        tabRect.sizeDelta = new Vector2(TabWidth, TabHeight);
        _tabImage = _tab.GetComponent<Image>();
        _tabLabel = _tab.GetComponentInChildren<Text>();

        _root.SetActive(false);
    }

    private void Toggle()
    {
        if (_content == null) return;
        if (_content.activeSelf) Hide();
        else Restore();
        Toggled?.Invoke();
    }

    private void RefreshTab()
    {
        if (_tab == null) return;
        bool visible = IsVisible;
        _tab.SetActive(_content != null);
        if (_tabLabel != null)
        {
            _tabLabel.text = UmaYuRaceUiTheme.ResultToggleLabel(visible);
            _tabLabel.color = visible ? UmaYuRaceUiTheme.TextPrimary : UmaYuRaceUiTheme.OnAccent;
        }
        if (_tabImage != null)
        {
            _tabImage.color = visible ? UmaYuRaceUiTheme.ControlBg : UmaYuRaceUiTheme.AccentFill;
        }
    }

    private GameObject BuildContent(Row[] rows, string subtitle)
    {
        int count = rows != null ? rows.Length : 0;
        float cardHeight = 160f + RowHeight * Mathf.Max(1, count);

        var content = new GameObject("ResultContent", typeof(RectTransform));
        content.transform.SetParent(_root.transform, false);
        RectTransform contentRect = content.GetComponent<RectTransform>();
        contentRect.anchorMin = Vector2.zero;
        contentRect.anchorMax = Vector2.one;
        contentRect.offsetMin = Vector2.zero;
        contentRect.offsetMax = Vector2.zero;

        GameObject scrim = UmaYuLiveUi.CreatePanel(content.transform, "Scrim",
            UmaYuRaceUiTheme.ScrimResult, UmaYuLiveUi.GetFlatSprite());
        _scrimImage = scrim.GetComponent<Image>();
        Stretch(scrim.GetComponent<RectTransform>());

        GameObject card = UmaYuLiveUi.CreatePanel(content.transform, "Card",
            UmaYuRaceUiTheme.CardBg, UmaYuLiveUi.GetRoundedRectSprite(12));
        _cardImage = card.GetComponent<Image>();
        RectTransform cardRect = card.GetComponent<RectTransform>();
        cardRect.anchorMin = new Vector2(0.5f, 0.5f);
        cardRect.anchorMax = new Vector2(0.5f, 0.5f);
        cardRect.pivot = new Vector2(0.5f, 0.5f);
        cardRect.anchoredPosition = Vector2.zero;
        cardRect.sizeDelta = new Vector2(CardWidth, cardHeight);

        GameObject accent = UmaYuLiveUi.CreatePanel(card.transform, "Accent",
            UmaYuRaceUiTheme.AccentFill, UmaYuLiveUi.GetRoundedRectSprite(2));
        _accentImage = accent.GetComponent<Image>();
        RectTransform accentRect = accent.GetComponent<RectTransform>();
        accentRect.anchorMin = new Vector2(0f, 0f);
        accentRect.anchorMax = new Vector2(0f, 1f);
        accentRect.pivot = new Vector2(0f, 0.5f);
        accentRect.anchoredPosition = Vector2.zero;
        accentRect.sizeDelta = new Vector2(4f, -24f);

        _titleText = UmaYuLiveUi.CreateText(card.transform, "Title",
            UmaYuRaceUiTheme.ResultTitle(), 26,
            UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_titleText.rectTransform, 24f, 18f, 600f, 34f);

        _subtitleText = UmaYuLiveUi.CreateText(card.transform, "Subtitle", subtitle ?? string.Empty,
            12, UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_subtitleText.rectTransform, 24f, 54f, CardWidth - 48f, 18f);
        _subtitleText.horizontalOverflow = HorizontalWrapMode.Overflow;

        GameObject divider = UmaYuLiveUi.CreatePanel(card.transform, "Divider",
            UmaYuRaceUiTheme.Divider, UmaYuLiveUi.GetFlatSprite());
        _dividerImage = divider.GetComponent<Image>();
        PlaceTopLeft(divider.GetComponent<RectTransform>(), 24f, 82f, CardWidth - 48f, 1f);

        _rankHeaderText = UmaYuLiveUi.CreateText(card.transform, "RankHeader",
            UmaYuRaceUiTheme.ResultRankHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_rankHeaderText.rectTransform, 24f, 88f, 60f, 18f);

        _nameHeaderText = UmaYuLiveUi.CreateText(card.transform, "NameHeader",
            UmaYuRaceUiTheme.ResultNameHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_nameHeaderText.rectTransform, 84f, 88f, 460f, 18f);

        _gapHeaderText = UmaYuLiveUi.CreateText(card.transform, "GapHeader",
            UmaYuRaceUiTheme.ResultMarginHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleRight);
        PlaceTopRight(_gapHeaderText.rectTransform, 214f, 88f, 130f, 18f);

        _timeHeaderText = UmaYuLiveUi.CreateText(card.transform, "TimeHeader",
            UmaYuRaceUiTheme.ResultTimeHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleRight);
        PlaceTopRight(_timeHeaderText.rectTransform, 24f, 88f, 180f, 18f);

        _rowBgImages = new Image[count];
        _badgeImages = new Image[count];
        _rankTexts = new Text[count];
        _nameTexts = new Text[count];
        _gapTexts = new Text[count];
        _timeTexts = new Text[count];

        for (int index = 0; index < count; index++)
        {
            BuildRow(card.transform, rows[index], index);
        }

        _footerText = UmaYuLiveUi.CreateText(card.transform, "Footer",
            UmaYuRaceUiTheme.ResultFooter(), 11,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_footerText.rectTransform, 24f, RowsTop + RowHeight * Mathf.Max(1, count) + 12f,
            CardWidth - 48f, 20f);

        return content;
    }

    private void BuildRow(Transform parent, Row row, int index)
    {
        float y = RowsTop + RowHeight * index;
        Color medal = UmaYuRaceUiTheme.MedalColor(row.Order);
        Color background = row.Order <= 3 ? UmaYuRaceUiTheme.RowHighlight : Color.clear;

        GameObject line = UmaYuLiveUi.CreatePanel(parent, "Row_" + index, background,
            UmaYuLiveUi.GetRoundedRectSprite(6));
        _rowBgImages[index] = line.GetComponent<Image>();
        PlaceTopLeft(line.GetComponent<RectTransform>(), 12f, y - 2f, CardWidth - 24f, 28f);

        GameObject badge = UmaYuLiveUi.CreatePanel(line.transform, "Badge", medal,
            UmaYuLiveUi.GetCircleSprite());
        _badgeImages[index] = badge.GetComponent<Image>();
        PlaceTopLeft(badge.GetComponent<RectTransform>(), 12f, 3f, 22f, 22f);

        Text rank = UmaYuLiveUi.CreateText(badge.transform, "Rank", row.Order.ToString(), 11,
            UmaYuRaceUiTheme.MedalRankTextColor(row.Order), FontStyle.Bold,
            TextAnchor.MiddleCenter);
        Stretch(rank.rectTransform);
        _rankTexts[index] = rank;

        Text name = UmaYuLiveUi.CreateText(line.transform, "Name",
            row.IsPlayer ? "★ " + row.Name : row.Name, 13,
            row.IsPlayer ? UmaYuRaceUiTheme.Accent : UmaYuRaceUiTheme.TextPrimary, FontStyle.Normal,
            TextAnchor.MiddleLeft);
        PlaceTopLeft(name.rectTransform, 46f, 0f, 460f, 28f);
        name.horizontalOverflow = HorizontalWrapMode.Overflow;
        name.verticalOverflow = VerticalWrapMode.Truncate;
        _nameTexts[index] = name;

        Text gap = UmaYuLiveUi.CreateText(line.transform, "Gap", FormatGap(row), 12,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleRight);
        PlaceTopRight(gap.rectTransform, 214f, 0f, 130f, 28f);
        _gapTexts[index] = gap;

        Text time = UmaYuLiveUi.CreateText(line.transform, "Time",
            FormatTime(row.GameTimeSecs), 13, UmaYuRaceUiTheme.TextPrimary, FontStyle.Normal,
            TextAnchor.MiddleRight);
        PlaceTopRight(time.rectTransform, 24f, 0f, 180f, 28f);
        _timeTexts[index] = time;
    }

    /// <summary>The winner reads "Win"/"Thắng"; the rest are "+ 2.15 s" behind on the game clock.</summary>
    private static string FormatGap(Row row)
    {
        if (row.Order == 1) return UmaYuRaceUiTheme.ResultWinLabel();
        if (row.GapSecs <= 0f) return "—";
        return "+ " + row.GapSecs.ToString("0.00") + " s";
    }

    /// <summary>Formats seconds as `m:ss.mmm`; an unknown time (0) reads as dashes.</summary>
    private static string FormatTime(float seconds)
    {
        if (seconds <= 0f) return "--:--.---";
        int totalMs = Mathf.RoundToInt(seconds * 1000f);
        int minutes = totalMs / 60000;
        int secs = (totalMs / 1000) % 60;
        int millis = totalMs % 1000;
        return string.Format("{0}:{1:00}.{2:000}", minutes, secs, millis);
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private static void PlaceTopLeft(RectTransform rect, float left, float top,
        float width, float height)
    {
        rect.anchorMin = new Vector2(0f, 1f);
        rect.anchorMax = new Vector2(0f, 1f);
        rect.pivot = new Vector2(0f, 1f);
        rect.anchoredPosition = new Vector2(left, -top);
        rect.sizeDelta = new Vector2(width, height);
    }

    private static void PlaceTopRight(RectTransform rect, float right, float top,
        float width, float height)
    {
        rect.anchorMin = new Vector2(1f, 1f);
        rect.anchorMax = new Vector2(1f, 1f);
        rect.pivot = new Vector2(1f, 1f);
        rect.anchoredPosition = new Vector2(-right, -top);
        rect.sizeDelta = new Vector2(width, height);
    }
}
