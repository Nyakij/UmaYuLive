using System;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Pre-race staging for a Race 3D session (Plan 1 Phase 7A, re-sequenced in Phase 7D). It turns the
/// hard cut from the loaded course straight into the gate into the authentic pre-race flow of the
/// reference race:
///
/// 1. <b>Entry board</b> — the field roster with the course/race names, ~5 s, over
///    `race_bgm.entrytable_bgm_cue_name` (or the paddock cue in the `paddock` level).
/// 2. <b>Course intro</b> — owned by <see cref="UmaYuRaceIntro"/>; the board is off screen while it
///    plays and staging stays `active` so the Rust side keeps holding the start.
/// 3. <b>Gate beat</b> — ~2 s with the field lined up in its stalls and nothing covering the shot,
///    then staging reports itself finished and Rust sends `race_start`.
///
/// The levels are the ones the contract carries in `race_load.staging`:
/// - <c>entry</c> — the mandatory path, drawn by <see cref="UmaYuLiveUi"/>, reading nothing from the
///   install, so it cannot fail on a missing asset.
/// - <c>paddock</c> — the conditional path: the authored `pfb_env_race*_rachi*` prop is resolved
///   through <see cref="UmaYuRaceAssets.LoadPaddock"/>, placed behind the gate and framed by a fixed
///   shot while the same board runs. A miss degrades to <c>entry</c> and reports why.
/// - <c>gate</c> — no board at all; the field is simply held on the gate.
///
/// An early `race_start` cancels the whole pre-race moment (contract §5.3).
/// </summary>
public sealed class UmaYuRaceStaging
{
    public const string LevelPaddock = "paddock";
    public const string LevelEntry = "entry";
    public const string LevelGate = "gate";

    /// <summary>Seconds the entry/paddock board stays up.</summary>
    private const float CountdownSeconds = 5f;

    /// <summary>Seconds the gate holds the lined-up field after the intro, before the release.</summary>
    private const float GateBeatSeconds = 2f;

    /// <summary>Length of the fade from the board to the gate pose.</summary>
    private const float FadeSeconds = 0.6f;

    /// <summary>
    /// How long before the release the start fanfare begins when no course intro runs. With the
    /// Phase 7D sequence the fanfare normally belongs to the intro; this lead window keeps a
    /// session with `intro = "off"` from reaching the gate in silence.
    /// </summary>
    private const float FanfareLeadSeconds = 3f;

    /// <summary>How far behind the gate line the paddock prop is placed.</summary>
    private const float PaddockSetbackMetres = 26f;

    /// <summary>Camera offset from the paddock prop: behind it, elevated.</summary>
    private const float PaddockCameraDistance = 18f;
    private const float PaddockCameraHeight = 8f;
    private const float PaddockFieldOfView = 46f;

    private const int SortingOrder = 23000;
    private const float CardWidth = 760f;
    private const float RowHeight = 26f;
    private const float RowsTop = 140f;

    /// <summary>One entry-board row: who starts in this slot and how it runs.</summary>
    public struct Row
    {
        public int Slot;
        public string Name;
        public int Strategy;
        public bool IsPlayer;
    }

    private enum Stage
    {
        Inactive,
        Entry,
        Paddock,
        Fading,
        AwaitingIntro,
        GateBeat,
        Done
    }

    private UmaYuRaceSceneBuilder _scene;
    private GameObject _paddockProp;
    private GameObject _root;
    private CanvasGroup _canvasGroup;
    private Image _scrimImage;
    private Image _cardImage;
    private Image _accentImage;
    private Text _titleText;
    private Text _subtitleText;
    private Image _dividerImage;
    private Text _slotHeaderText;
    private Text _nameHeaderText;
    private Text _styleHeaderText;
    private Image _countdownTrackImage;
    private Image _countdownFillImage;
    private RectTransform _countdownFill;
    private Text _countdownText;
    private Text _footerText;
    private Image[] _rowBgImages = Array.Empty<Image>();
    private Text[] _rowSlotTexts = Array.Empty<Text>();
    private Text[] _rowNameTexts = Array.Empty<Text>();
    private Text[] _rowStyleTexts = Array.Empty<Text>();
    private UmaYuRaceIntro.TitleInfo _titleInfo;
    private Row[] _rows = Array.Empty<Row>();
    private string _requested = LevelEntry;
    private string _level = LevelEntry;
    private string _reason;
    private Stage _stage = Stage.Inactive;
    private float _remaining;
    private float _fade;
    private float _beat;
    private bool _finishedEvent;
    private bool _introCancelledBoard;

    /// <summary>Staging level actually in use; reported as `staging` in both events.</summary>
    public string Level => _level;

    /// <summary>Level `race_load.staging` asked for.</summary>
    public string Requested => _requested;

    /// <summary>Why the requested level was reduced, or null when it was honored.</summary>
    public string Reason => _reason;

    /// <summary>Entries listed on the board.</summary>
    public int RowCount => _rows.Length;

    /// <summary>
    /// The moment the board is in, for the pre-race music hand-off: `"paddock"`, `"entry"`,
    /// `"fading"` (the board is clearing), `"gate"` (the lined-up beat) or `"inactive"`.
    /// </summary>
    public string MomentName
    {
        get
        {
            switch (_stage)
            {
                case Stage.Paddock: return MomentPaddock;
                case Stage.Entry: return MomentEntry;
                case Stage.Fading: return MomentFading;
                case Stage.GateBeat: return MomentGate;
                default: return MomentInactive;
            }
        }
    }

    /// <summary>Moment names reported by <see cref="MomentName"/>.</summary>
    public const string MomentPaddock = "paddock";
    public const string MomentEntry = "entry";
    public const string MomentFading = "fading";
    public const string MomentFanfare = "fanfare";
    public const string MomentGate = "gate";
    public const string MomentInactive = "inactive";

    /// <summary>True while any part of the pre-race moment is running, intro included.</summary>
    public bool IsActive => _stage == Stage.Entry || _stage == Stage.Paddock
        || _stage == Stage.Fading || _stage == Stage.AwaitingIntro || _stage == Stage.GateBeat;

    /// <summary>Staging clock left before the release, in milliseconds.</summary>
    public float RemainingMs => Mathf.Max(0f, _stage == Stage.GateBeat ? _beat : _remaining) * 1000f;

    /// <summary>
    /// True once the countdown has entered the fanfare lead window of a session that has no course
    /// intro to score. False while the board is still in its entry/paddock music, and false during
    /// the fade and the gate beat, whose fanfare (if any) belongs to the intro.
    /// </summary>
    public bool IsFanfareDue => (_stage == Stage.Entry || _stage == Stage.Paddock)
        && _remaining <= FanfareLeadSeconds;

    /// <summary>
    /// True while the staging owns the race camera. Only the paddock level does, so the procedural
    /// director does not fight the paddock framing; every other level leaves the camera director in
    /// charge of the gate pose.
    /// </summary>
    public bool ControlsCamera => _paddockProp != null
        && (_stage == Stage.Paddock || _stage == Stage.Fading);

    /// <summary>One-line summary for `evt:race_progress` and the ready log.</summary>
    public string Describe()
    {
        string text = _level + " · " + Mathf.CeilToInt(RemainingMs / 1000f) + "s · "
            + _rows.Length + " umas";
        if (_level != _requested) text += " (requested " + _requested + ")";
        if (_reason != null) text += ": " + _reason;
        return text;
    }

    /// <summary>
    /// Resolves the requested level and builds the board. Never throws for a missing asset: the
    /// reduction to `entry` is recorded in <see cref="Reason"/> and reported in `race_ready`.
    /// </summary>
    public void Build(UmaYuRaceSceneBuilder scene, string requested, int courseId, int raceId,
        Row[] rows, UmaYuRaceIntro.TitleInfo title)
    {
        Close();

        _scene = scene;
        _rows = rows ?? Array.Empty<Row>();
        _requested = Normalize(requested);
        _level = _requested;
        _finishedEvent = false;
        _introCancelledBoard = false;

        if (_requested == LevelGate)
        {
            _stage = Stage.Done;
            _remaining = 0f;
            return;
        }

        if (_requested == LevelPaddock && !BuildPaddock(courseId, raceId))
        {
            _level = LevelEntry;
        }

        _stage = _level == LevelPaddock ? Stage.Paddock : Stage.Entry;
        _remaining = CountdownSeconds;
        _titleInfo = title;
        BuildOverlay(UmaYuRaceUiTheme.StagingTitle(_level == LevelPaddock), title);
    }

    /// <summary>
    /// Advances the board countdown, the fade and the gate beat. The board is independent of the
    /// race clock: staging runs while the session is `ready`, so a streamed trace never skips it.
    /// </summary>
    public void Tick(float deltaTime)
    {
        if (!IsActive) return;

        if (_stage == Stage.AwaitingIntro) return;

        if (_stage == Stage.GateBeat)
        {
            _beat -= deltaTime;
            if (_beat <= 0f)
            {
                _beat = 0f;
                Finish();
            }
            return;
        }

        if (_stage == Stage.Fading)
        {
            _fade += deltaTime;
            if (_canvasGroup != null)
            {
                _canvasGroup.alpha = 1f - Mathf.Clamp01(_fade / FadeSeconds);
            }
            if (_fade >= FadeSeconds) EnterAwaitingIntro();
            return;
        }

        _remaining -= deltaTime;
        if (_remaining <= 0f)
        {
            _remaining = 0f;
            BeginFade();
            return;
        }
        UpdateCountdown();
    }

    /// <summary>Poses the race camera on the paddock prop while the paddock level is in use.</summary>
    public void PoseCamera()
    {
        if (!ControlsCamera || _scene == null || _scene.Camera == null) return;
        Camera camera = _scene.Camera;
        Vector3 forward = Vector3.forward;
        if (_scene.Track != null && _scene.Track.IsBuilt)
        {
            forward = _scene.Track.PoseAt(0f, 0f).Forward;
        }
        Vector3 anchor = _paddockProp.transform.position;
        camera.transform.position = anchor + forward * PaddockCameraDistance
            + Vector3.up * PaddockCameraHeight;
        camera.transform.LookAt(anchor + Vector3.up * 1.5f);
        camera.fieldOfView = PaddockFieldOfView;
    }

    /// <summary>
    /// Cascades the board into the intro: an intro-less session skips straight to the gate beat,
    /// and a session whose intro is already over starts the beat as well. Called once the board
    /// finished and the intro resolved to `off` (or could not run at all).
    /// </summary>
    public void SkipIntro()
    {
        if (_stage != Stage.AwaitingIntro) return;
        BeginGateBeat();
    }

    /// <summary>
    /// Starts the gate beat: the board is gone and the field is held in its stalls for
    /// <see cref="GateBeatSeconds"/> before the release. The camera director frames the gate.
    /// </summary>
    public void BeginGateBeat()
    {
        if (!IsActive) return;
        _stage = Stage.GateBeat;
        _beat = GateBeatSeconds;
        _remaining = 0f;
        if (_root != null) _root.SetActive(false);
        if (_paddockProp != null) _paddockProp.SetActive(false);
    }

    /// <summary>
    /// Cancels the pre-race moment (an early `race_start`) and returns the camera to the director.
    /// The board is hidden at once instead of fading, so the gate pose is never shown through it.
    /// </summary>
    public void Cancel()
    {
        if (!IsActive) return;
        _stage = Stage.Done;
        _remaining = 0f;
        _beat = 0f;
        if (_root != null) _root.SetActive(false);
        if (_paddockProp != null) _paddockProp.SetActive(false);
    }

    /// <summary>True once when staging (board, intro wait and gate beat) ended by itself.</summary>
    public bool ConsumeFinished()
    {
        if (!_finishedEvent) return false;
        _finishedEvent = false;
        return true;
    }

    /// <summary>True once when the board cleared; the controller starts the course intro.</summary>
    public bool ConsumeBoardFinished()
    {
        if (!_introCancelledBoard) return false;
        _introCancelledBoard = false;
        return true;
    }

    /// <summary>Destroys the board and the paddock prop, and clears the report.</summary>
    public void Close()
    {
        if (_paddockProp != null) UnityEngine.Object.Destroy(_paddockProp);
        if (_root != null) UnityEngine.Object.Destroy(_root);
        _paddockProp = null;
        _root = null;
        _canvasGroup = null;
        _scrimImage = null;
        _cardImage = null;
        _accentImage = null;
        _titleText = null;
        _subtitleText = null;
        _dividerImage = null;
        _slotHeaderText = null;
        _nameHeaderText = null;
        _styleHeaderText = null;
        _countdownTrackImage = null;
        _countdownFillImage = null;
        _countdownText = null;
        _countdownFill = null;
        _footerText = null;
        _rowBgImages = Array.Empty<Image>();
        _rowSlotTexts = Array.Empty<Text>();
        _rowNameTexts = Array.Empty<Text>();
        _rowStyleTexts = Array.Empty<Text>();
        _titleInfo = null;
        _rows = Array.Empty<Row>();
        _scene = null;
        _stage = Stage.Inactive;
        _remaining = 0f;
        _fade = 0f;
        _beat = 0f;
        _finishedEvent = false;
        _introCancelledBoard = false;
        _reason = null;
    }

    /// <summary>Updates theme colors and localized strings on the active staging overlay.</summary>
    public void RefreshUi()
    {
        if (_root == null) return;

        if (_scrimImage != null) _scrimImage.color = UmaYuRaceUiTheme.ScrimStaging;
        if (_cardImage != null) _cardImage.color = UmaYuRaceUiTheme.CardBg;
        if (_accentImage != null) _accentImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_titleText != null)
        {
            _titleText.text = UmaYuRaceUiTheme.StagingTitle(_level == LevelPaddock);
            _titleText.color = UmaYuRaceUiTheme.TextActive;
        }
        if (_subtitleText != null)
        {
            _subtitleText.text = SubtitleFor(_titleInfo);
            _subtitleText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_dividerImage != null) _dividerImage.color = UmaYuRaceUiTheme.Divider;
        if (_slotHeaderText != null)
        {
            _slotHeaderText.text = UmaYuRaceUiTheme.StagingGateHeader();
            _slotHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_nameHeaderText != null)
        {
            _nameHeaderText.text = UmaYuRaceUiTheme.StagingNameHeader();
            _nameHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_styleHeaderText != null)
        {
            _styleHeaderText.text = UmaYuRaceUiTheme.StagingStrategyHeader();
            _styleHeaderText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_countdownTrackImage != null) _countdownTrackImage.color = UmaYuRaceUiTheme.TrackBg;
        if (_countdownFillImage != null) _countdownFillImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_countdownText != null)
        {
            _countdownText.text = _stage == Stage.Fading
                ? UmaYuRaceUiTheme.StagingReady()
                : UmaYuRaceUiTheme.StagingStartsIn(_remaining);
            _countdownText.color = UmaYuRaceUiTheme.TextActive;
        }
        if (_footerText != null)
        {
            _footerText.text = UmaYuRaceUiTheme.StagingFooter();
            _footerText.color = UmaYuRaceUiTheme.TextMuted;
        }

        for (int index = 0; index < _rows.Length; index++)
        {
            Row row = _rows[index];
            if (index < _rowBgImages.Length && _rowBgImages[index] != null)
            {
                _rowBgImages[index].color = row.IsPlayer ? UmaYuRaceUiTheme.RowHighlight : Color.clear;
            }
            if (index < _rowSlotTexts.Length && _rowSlotTexts[index] != null)
            {
                _rowSlotTexts[index].color = UmaYuRaceUiTheme.TextMuted;
            }
            if (index < _rowNameTexts.Length && _rowNameTexts[index] != null)
            {
                _rowNameTexts[index].color = row.IsPlayer
                    ? UmaYuRaceUiTheme.Accent
                    : UmaYuRaceUiTheme.TextPrimary;
            }
            if (index < _rowStyleTexts.Length && _rowStyleTexts[index] != null)
            {
                _rowStyleTexts[index].text = UmaYuRaceUiTheme.StrategyName(row.Strategy);
                _rowStyleTexts[index].color = UmaYuRaceUiTheme.TextMuted;
            }
        }
    }

    private void BeginFade()
    {
        _stage = Stage.Fading;
        _fade = 0f;
        if (_countdownText != null) _countdownText.text = UmaYuRaceUiTheme.StagingReady();
        if (_countdownFill != null) _countdownFill.anchorMax = new Vector2(1f, 1f);
    }

    private void EnterAwaitingIntro()
    {
        _stage = Stage.AwaitingIntro;
        if (_root != null) _root.SetActive(false);
        if (_paddockProp != null) _paddockProp.SetActive(false);
        _introCancelledBoard = true;
    }

    private void Finish()
    {
        _stage = Stage.Done;
        _finishedEvent = true;
    }

    private void UpdateCountdown()
    {
        if (_countdownText != null)
        {
            _countdownText.text = UmaYuRaceUiTheme.StagingStartsIn(_remaining);
        }
        if (_countdownFill != null)
        {
            float progress = CountdownSeconds > 0f
                ? 1f - Mathf.Clamp01(_remaining / CountdownSeconds)
                : 1f;
            _countdownFill.anchorMax = new Vector2(progress, 1f);
        }
    }

    /// <summary>
    /// Resolves and places the optional paddock prop. A miss is a normal outcome on this install
    /// (Phase 1A Q5), so it returns false with a reason instead of degrading the race.
    /// </summary>
    private bool BuildPaddock(int courseId, int raceId)
    {
        if (_scene == null || _scene.Environment == null || _scene.Track == null
            || !_scene.Track.IsBuilt)
        {
            _reason = "the race world has no course to place a paddock in";
            return false;
        }

        if (!_scene.Assets.LoadPaddock(_scene.Environment, courseId, raceId,
                out GameObject prefab, out string entry, out _, out string why))
        {
            _reason = why;
            return false;
        }
        if (prefab == null)
        {
            _reason = "paddock prefab resolved without a GameObject";
            return false;
        }

        _paddockProp = UnityEngine.Object.Instantiate(prefab, _scene.Root, false);
        _paddockProp.name = "race_paddock";
        Vector3 forward = _scene.Track.PoseAt(0f, 0f).Forward;
        _paddockProp.transform.position = _scene.Track.GateSlotPosition(0)
            - forward * PaddockSetbackMetres;
        _paddockProp.transform.rotation = Quaternion.LookRotation(-forward);

        _reason = null;
        Debug.Log("[race] staging: paddock prop resolved (" + entry + ")");
        return true;
    }

    /// <summary>
    /// The board subtitle: the race's own name and course line when the session carries them, so
    /// the roster is titled from real data instead of a course id.
    /// </summary>
    private string SubtitleFor(UmaYuRaceIntro.TitleInfo title)
    {
        if (title == null) return UmaYuRaceUiTheme.UmasCount(_rows.Length);
        string course = title.CourseLine();
        string heading = title.Title;
        string parts = heading != null ? heading : course;
        if (heading != null && !string.IsNullOrEmpty(course)) parts += " · " + course;
        string conditions = title.ConditionLine();
        if (!string.IsNullOrEmpty(conditions)) parts += " · " + conditions;
        return string.IsNullOrEmpty(parts) ? UmaYuRaceUiTheme.UmasCount(_rows.Length) : parts;
    }

    private void BuildOverlay(string title, UmaYuRaceIntro.TitleInfo info)
    {
        _root = new GameObject("UmaYuRaceStaging");
        Canvas canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        _canvasGroup = _root.AddComponent<CanvasGroup>();
        _canvasGroup.alpha = 1f;

        int count = _rows.Length;
        float cardHeight = RowsTop + RowHeight * Mathf.Max(1, count) + 96f;

        GameObject scrim = UmaYuLiveUi.CreatePanel(_root.transform, "Scrim",
            UmaYuRaceUiTheme.ScrimStaging, UmaYuLiveUi.GetFlatSprite());
        _scrimImage = scrim.GetComponent<Image>();
        Stretch(scrim.GetComponent<RectTransform>());

        GameObject card = UmaYuLiveUi.CreatePanel(_root.transform, "Card",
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

        _titleText = UmaYuLiveUi.CreateText(card.transform, "Title", title, 26,
            UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_titleText.rectTransform, 24f, 18f, 640f, 34f);

        _subtitleText = UmaYuLiveUi.CreateText(card.transform, "Subtitle",
            SubtitleFor(info), 12, UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_subtitleText.rectTransform, 24f, 54f, CardWidth - 48f, 18f);
        _subtitleText.horizontalOverflow = HorizontalWrapMode.Overflow;

        GameObject divider = UmaYuLiveUi.CreatePanel(card.transform, "Divider",
            UmaYuRaceUiTheme.Divider, UmaYuLiveUi.GetFlatSprite());
        _dividerImage = divider.GetComponent<Image>();
        PlaceTopLeft(divider.GetComponent<RectTransform>(), 24f, 82f, CardWidth - 48f, 1f);

        _slotHeaderText = UmaYuLiveUi.CreateText(card.transform, "SlotHeader",
            UmaYuRaceUiTheme.StagingGateHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_slotHeaderText.rectTransform, 24f, 92f, 48f, 18f);

        _nameHeaderText = UmaYuLiveUi.CreateText(card.transform, "NameHeader",
            UmaYuRaceUiTheme.StagingNameHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_nameHeaderText.rectTransform, 80f, 92f, 420f, 18f);

        _styleHeaderText = UmaYuLiveUi.CreateText(card.transform, "StyleHeader",
            UmaYuRaceUiTheme.StagingStrategyHeader(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleRight);
        PlaceTopRight(_styleHeaderText.rectTransform, 24f, 92f, 220f, 18f);

        _rowBgImages = new Image[count];
        _rowSlotTexts = new Text[count];
        _rowNameTexts = new Text[count];
        _rowStyleTexts = new Text[count];

        for (int index = 0; index < count; index++)
        {
            BuildRow(card.transform, _rows[index], index);
        }

        GameObject bar = UmaYuLiveUi.CreatePanel(card.transform, "CountdownTrack",
            UmaYuRaceUiTheme.TrackBg, UmaYuLiveUi.GetRoundedRectSprite(4));
        _countdownTrackImage = bar.GetComponent<Image>();
        RectTransform barRect = bar.GetComponent<RectTransform>();
        PlaceTopLeft(barRect, 24f, RowsTop + RowHeight * Mathf.Max(1, count) + 10f,
            CardWidth - 48f, 6f);

        GameObject fill = UmaYuLiveUi.CreatePanel(bar.transform, "CountdownFill",
            UmaYuRaceUiTheme.AccentFill, UmaYuLiveUi.GetRoundedRectSprite(4));
        _countdownFillImage = fill.GetComponent<Image>();
        _countdownFill = fill.GetComponent<RectTransform>();
        _countdownFill.anchorMin = Vector2.zero;
        _countdownFill.anchorMax = new Vector2(0f, 1f);
        _countdownFill.offsetMin = Vector2.zero;
        _countdownFill.offsetMax = Vector2.zero;

        _countdownText = UmaYuLiveUi.CreateText(card.transform, "Countdown",
            UmaYuRaceUiTheme.StagingStartsIn(CountdownSeconds), 13,
            UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleCenter);
        PlaceTopLeft(_countdownText.rectTransform, 24f,
            RowsTop + RowHeight * Mathf.Max(1, count) + 24f, CardWidth - 48f, 22f);

        _footerText = UmaYuLiveUi.CreateText(card.transform, "Footer",
            UmaYuRaceUiTheme.StagingFooter(), 11, UmaYuRaceUiTheme.TextMuted,
            FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_footerText.rectTransform, 24f,
            RowsTop + RowHeight * Mathf.Max(1, count) + 56f, CardWidth - 48f, 20f);
    }

    private void BuildRow(Transform parent, Row row, int index)
    {
        float y = RowsTop + RowHeight * index;
        GameObject line = UmaYuLiveUi.CreatePanel(parent, "Row_" + index,
            row.IsPlayer ? UmaYuRaceUiTheme.RowHighlight : Color.clear,
            UmaYuLiveUi.GetRoundedRectSprite(6));
        _rowBgImages[index] = line.GetComponent<Image>();
        PlaceTopLeft(line.GetComponent<RectTransform>(), 12f, y - 2f, CardWidth - 24f, 24f);

        Text slot = UmaYuLiveUi.CreateText(line.transform, "Slot", (row.Slot + 1).ToString(), 12,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(slot.rectTransform, 12f, 0f, 44f, 24f);
        _rowSlotTexts[index] = slot;

        Text name = UmaYuLiveUi.CreateText(line.transform, "Name",
            row.IsPlayer ? "★ " + row.Name : row.Name, 13,
            row.IsPlayer ? UmaYuRaceUiTheme.Accent : UmaYuRaceUiTheme.TextPrimary, FontStyle.Normal,
            TextAnchor.MiddleLeft);
        PlaceTopLeft(name.rectTransform, 56f, 0f, 420f, 24f);
        name.horizontalOverflow = HorizontalWrapMode.Overflow;
        name.verticalOverflow = VerticalWrapMode.Truncate;
        _rowNameTexts[index] = name;

        Text style = UmaYuLiveUi.CreateText(line.transform, "Style",
            UmaYuRaceUiTheme.StrategyName(row.Strategy),
            12, UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleRight);
        PlaceTopRight(style.rectTransform, 12f, 0f, 230f, 24f);
        _rowStyleTexts[index] = style;
    }

    private static string Normalize(string level)
    {
        if (level == LevelPaddock) return LevelPaddock;
        if (level == LevelGate) return LevelGate;
        return LevelEntry;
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
