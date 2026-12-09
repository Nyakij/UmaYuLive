using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Course intro for a Race 3D session (Plan 1 Phase 7B, completed in 7D): the shot that opens a
/// race before the field lines up, plus the dynamic race title card that runs over it.
///
/// The authored clip is `3d/motion/racetitle/camera/{track}/anm_fan_race{track}_{ff_camera:000}_{sub:00}_cam`,
/// selected by `race.ff_camera` / `race.ff_camera_sub`. The clips carry their motion as a generic
/// root transform (no curve bindings, so `AnimationClip.SampleAnimation` drives nothing), and an
/// `Animator` with the project's own `Camera Controller` override at speed 0 reproduces position,
/// rotation and the FOV channel the rig stores in `localScale.x`.
///
/// A track whose authored clip is not installed still gets an intro: the procedural aerial flyover
/// glides along the load's own racing line from the homestretch over the course down to the start
/// gate. Only `race_load.intro = "off"` skips the intro entirely; a missing asset is never a silent
/// `off`.
///
/// The shot lasts <see cref="ShotSeconds"/>: the authored clip is shown for its own measured length
/// clamped to <see cref="MinShotSeconds"/>..<see cref="MaxShotSeconds"/>, so a 23 s clip plays its
/// first 18 s and a 16 s clip plays whole. The title card reads nothing but the session's own
/// metadata (`race_load.course_name` / `track_name` / `race.name` / conditions / grade), which the
/// controller resolves from the game's tables, so no race is ever titled from a constant.
/// </summary>
public sealed class UmaYuRaceIntro
{
    public const string LevelCamera = "camera";
    public const string LevelProcedural = "procedural";
    public const string LevelMovie = "movie";
    public const string LevelOff = "off";

    /// <summary>Shortest authored shot; a shorter clip is shown whole.</summary>
    private const float MinShotSeconds = 8f;

    /// <summary>Longest authored shot; the tail of longer clips is not shown.</summary>
    private const float MaxShotSeconds = 18f;

    /// <summary>Length of the procedural aerial flyover when no authored clip resolved.</summary>
    private const float ProceduralShotSeconds = 11f;

    /// <summary>Fade from black at the start and to black at the end.</summary>
    private const float FadeSeconds = 0.5f;

    /// <summary>Animator states the project's camera override exposes (`clip_1` / `motion_1`).</summary>
    private const string CameraState = "motion_1";
    private const string CameraClipSlot = "clip_1";

    /// <summary>Field of view the clip authors through the rig's scale channel, clamped for sanity.</summary>
    private const float MinFieldOfView = 15f;
    private const float MaxFieldOfView = 90f;

    private const int SortingOrder = 24000;
    private const float CardWidth = 920f;
    private const float CardHeight = 150f;

    /// <summary>Procedural flyover keyframes: course fraction, height, lane offset, in order.</summary>
    private static readonly float[] FlyoverFractions = { 0.94f, 0.78f, 0.6f, 0.42f, 0.24f, 0.08f, 0f };
    private static readonly float[] FlyoverHeights = { 48f, 40f, 33f, 25f, 16f, 9f, 6f };
    private static readonly float[] FlyoverLanes = { 7f, 6f, 5f, 4f, 2.5f, 1f, 0f };
    private const float FlyoverLookBackMetres = 80f;
    private const float FlyoverFieldOfViewStart = 52f;
    private const float FlyoverFieldOfViewEnd = 42f;

    /// <summary>
    /// Display metadata for the title card, filled by the controller from `race_load` and the
    /// game's own race tables. Every field is optional: a missing value is left out of the card
    /// instead of being replaced with a constant.
    /// </summary>
    public sealed class TitleInfo
    {
        public int CourseId;
        public string RaceName;
        public string CourseName;
        public string TrackName;
        public int Distance;
        /// <summary>`race_load.surface`: 1 turf, 2 dirt.</summary>
        public int Surface;
        /// <summary>`race_course_set.turn`: 1 right, 2 left, 3/4 straight.</summary>
        public int Turn;
        /// <summary>`race_course_set.inout`: 1 inner, 2 outer.</summary>
        public int Inout;
        public int Ground;
        public int Weather;
        public int Season;
        public int Time;
        /// <summary>`race.grade` code (G1 = 100 … Debut = 900), 0 when the session sent none.</summary>
        public int Grade;

        /// <summary>The race's own name, or null when the session carries none.</summary>
        public string Title => string.IsNullOrEmpty(RaceName) ? null : RaceName;

        /// <summary>"Nakayama · Turf · 2500 m · Right · Inner", built only from known values.</summary>
        public string CourseLine()
        {
            var parts = new List<string>(5);
            string place = !string.IsNullOrEmpty(TrackName) ? TrackName : CourseName;
            if (!string.IsNullOrEmpty(place)) parts.Add(place);
            string surface = UmaYuRaceUiTheme.SurfaceLabel(Surface);
            if (surface != null) parts.Add(surface);
            if (Distance > 0) parts.Add(Distance + " m");
            string turn = UmaYuRaceUiTheme.TurnLabel(Turn);
            if (turn != null) parts.Add(turn);
            string inout = UmaYuRaceUiTheme.InoutLabel(Inout);
            if (inout != null) parts.Add(inout);
            return string.Join(" · ", parts);
        }

        /// <summary>"Sunny · Spring · Firm · Midday", built only from known values.</summary>
        public string ConditionLine()
        {
            var parts = new List<string>(4);
            string weather = UmaYuRaceUiTheme.WeatherLabel(Weather);
            if (weather != null) parts.Add(weather);
            string season = UmaYuRaceUiTheme.SeasonLabel(Season);
            if (season != null) parts.Add(season);
            string ground = UmaYuRaceUiTheme.GroundLabel(Ground);
            if (ground != null) parts.Add(ground);
            string time = UmaYuRaceUiTheme.TimeLabel(Time);
            if (time != null) parts.Add(time);
            return string.Join(" · ", parts);
        }

        /// <summary>The grade badge ("G1" … "Debut"), or null when the session sent no grade.</summary>
        public string GradeLabel()
        {
            for (int index = 0; index < GradeCodes.Length; index++)
            {
                if (GradeCodes[index] == Grade) return GradeNames[index];
            }
            return null;
        }

        private static readonly int[] GradeCodes = { 100, 200, 300, 400, 700, 800, 900, 999, 1000 };
        private static readonly string[] GradeNames =
        {
            "G1", "G2", "G3", "OP/L", "Pre-OP", "Maiden", "Debut", "URA Finals", "Aoharu"
        };
    }

    private enum Stage
    {
        Inactive,
        Prepared,
        Playing,
        Done
    }

    private Transform _root;
    private Animator _animator;
    private Camera _camera;
    private GameObject _overlay;
    private Image _cardImage;
    private Image _accentImage;
    private Text _titleText;
    private Text _courseText;
    private Text _conditionText;
    private Image _gradeBadgeImage;
    private Text _gradeLabelText;
    private CanvasGroup _cardGroup;
    private CanvasGroup _curtainGroup;
    private AnimationClip _clip;
    private TitleInfo _title;
    private readonly List<Vector3> _flyoverPositions = new List<Vector3>();
    private readonly List<Vector3> _flyoverTargets = new List<Vector3>();
    private string _requested = LevelCamera;
    private string _level = LevelOff;
    private string _entry;
    private string _reason;
    private Stage _stage = Stage.Inactive;
    private float _elapsed;
    private float _shotSeconds;
    private float _duration;
    private bool _finishedEvent;
    private float _lastFieldOfView = 45f;

    /// <summary>Intro level actually in use; reported as `intro` in both events.</summary>
    public string Level => _level;

    /// <summary>Level `race_load.intro` asked for.</summary>
    public string Requested => _requested;

    /// <summary>Manifest entry of the clip that plays, or null when no authored clip runs.</summary>
    public string ClipEntry => _entry;

    /// <summary>Why the requested level was reduced or a level was used, or null when honored.</summary>
    public string Reason => _reason;

    /// <summary>True while the intro is on screen.</summary>
    public bool IsActive => _stage == Stage.Playing;

    /// <summary>True once the shot is resolved and posed, waiting for the entry board to clear.</summary>
    public bool IsPrepared => _stage == Stage.Prepared;

    /// <summary>True while the intro owns the race camera.</summary>
    public bool ControlsCamera => IsActive;

    /// <summary>Length of the shot in milliseconds, including both fades.</summary>
    public float DurationMs => _duration * 1000f;

    /// <summary>Shot clock elapsed, in milliseconds.</summary>
    public float ElapsedMs => Mathf.Min(_elapsed, _duration) * 1000f;

    /// <summary>One-line summary for `evt:race_progress` and the ready log.</summary>
    public string Describe()
    {
        string clip = _entry != null ? _entry.Substring(_entry.LastIndexOf('/') + 1) : null;
        return _level + " · " + Mathf.CeilToInt((_duration - _elapsed) * 1000f) + "ms left"
            + (clip != null ? " · " + clip : "")
            + (_level != _requested ? " (requested " + _requested + ")" : "")
            + (_reason != null ? ": " + _reason : "");
    }

    /// <summary>
    /// Resolves the requested level and prepares the shot. An authored clip is preferred; when the
    /// track ships none the procedural flyover plays instead, and only an explicit `off` (or a
    /// world with no racing line at all) leaves the session without an intro.
    /// </summary>
    public void Build(UmaYuRaceSceneBuilder scene, string requested, TitleInfo title)
    {
        Close();

        _requested = Normalize(requested);
        if (_requested == LevelOff)
        {
            _level = LevelOff;
            _stage = Stage.Done;
            return;
        }

        if (_requested == LevelMovie)
        {
            // No Sofdec decoder in this project, so the movie level degrades to the camera path
            // instead of showing a black frame with no explanation.
            _reason = "usm title movie is not decodable; using the camera intro";
        }

        if (BuildAuthoredShot(scene))
        {
            _level = LevelCamera;
        }
        else if (BuildProceduralShot(scene))
        {
            _level = LevelProcedural;
        }
        else
        {
            _level = LevelOff;
            _stage = Stage.Done;
            return;
        }

        _stage = Stage.Prepared;
        _elapsed = 0f;
        _finishedEvent = false;
        _title = title;
        Log("[race] intro: " + Describe());
    }

    /// <summary>
    /// Starts the prepared shot. The controller calls it when the entry board has cleared, so the
    /// roster and the flyover never share the frame and the intro still owns the camera from its
    /// first frame.
    /// </summary>
    public void Begin()
    {
        if (_stage != Stage.Prepared) return;
        _stage = Stage.Playing;
        _elapsed = 0f;
        BuildOverlay(_title);
        PoseCamera();
    }

    /// <summary>Advances the fades and the shot playhead, and poses the camera.</summary>
    public void Tick(float deltaTime)
    {
        if (!IsActive) return;

        _elapsed += deltaTime;
        ApplyFades();
        PoseCamera();

        if (_elapsed >= _duration) Finish();
    }

    /// <summary>
    /// Poses the race camera on the shot: the authored clip's root pose in course space or the
    /// procedural flyover's interpolated pose. Used by the controller before it reveals the window,
    /// so the first visible frame is already the opening shot instead of a half-built stadium.
    /// </summary>
    public void PoseCamera()
    {
        if (!IsActive || _camera == null) return;

        float shotSeconds = Mathf.Max(0.0001f, _shotSeconds);
        float progress = Mathf.Clamp01((_elapsed - FadeSeconds) / shotSeconds);

        if (_clip != null && _root != null && _animator != null)
        {
            float clipTime = Mathf.Clamp01(progress * shotSeconds / Mathf.Max(0.0001f, _clip.length));
            _animator.Play(CameraState, 0, clipTime);
            _animator.Update(0f);

            _camera.transform.position = _root.position;
            _camera.transform.rotation = _root.rotation;
            float fieldOfView = _root.localScale.x;
            if (fieldOfView >= MinFieldOfView && fieldOfView <= MaxFieldOfView)
            {
                _lastFieldOfView = fieldOfView;
            }
            _camera.fieldOfView = _lastFieldOfView;
            return;
        }

        if (_flyoverPositions.Count < 2) return;
        int last = _flyoverPositions.Count - 1;
        float scaled = progress * last;
        int index = Mathf.Clamp(Mathf.FloorToInt(scaled), 0, last - 1);
        float blend = Mathf.SmoothStep(0f, 1f, scaled - index);
        _camera.transform.position = Vector3.Lerp(
            _flyoverPositions[index], _flyoverPositions[index + 1], blend);
        _camera.transform.LookAt(Vector3.Lerp(
            _flyoverTargets[index], _flyoverTargets[index + 1], blend));
        _camera.fieldOfView = Mathf.Lerp(FlyoverFieldOfViewStart, FlyoverFieldOfViewEnd, progress);
    }

    /// <summary>
    /// Cancels the shot at once (an early `race_start`) and restores the camera to the director.
    /// The overlay is hidden instead of faded, so the gate pose is never shown through it.
    /// </summary>
    public void Cancel()
    {
        if (!IsActive) return;
        _stage = Stage.Done;
        _elapsed = 0f;
        if (_overlay != null) _overlay.SetActive(false);
    }

    /// <summary>True once when the shot ended by itself; the controller advances to staging.</summary>
    public bool ConsumeFinished()
    {
        if (!_finishedEvent) return false;
        _finishedEvent = false;
        return true;
    }

    /// <summary>Destroys the rig, the overlay and the flyover path, and clears the report.</summary>
    public void Close()
    {
        if (_animator != null)
        {
            var controller = _animator.runtimeAnimatorController as AnimatorOverrideController;
            _animator.runtimeAnimatorController = null;
            if (controller != null) UnityEngine.Object.Destroy(controller);
        }
        if (_root != null) UnityEngine.Object.Destroy(_root.gameObject);
        if (_overlay != null) UnityEngine.Object.Destroy(_overlay);

        _root = null;
        _animator = null;
        _camera = null;
        _overlay = null;
        _cardImage = null;
        _accentImage = null;
        _titleText = null;
        _courseText = null;
        _conditionText = null;
        _gradeBadgeImage = null;
        _gradeLabelText = null;
        _cardGroup = null;
        _curtainGroup = null;
        _clip = null;
        _title = null;
        _entry = null;
        _reason = null;
        _level = LevelOff;
        _stage = Stage.Inactive;
        _elapsed = 0f;
        _shotSeconds = 0f;
        _duration = 0f;
        _finishedEvent = false;
        _lastFieldOfView = 45f;
        _flyoverPositions.Clear();
        _flyoverTargets.Clear();
    }

    /// <summary>
    /// Builds the authored shot. Returns false with the reason recorded when the track ships no
    /// readable clip, so the caller can fall back to the procedural flyover.
    /// </summary>
    private bool BuildAuthoredShot(UmaYuRaceSceneBuilder scene)
    {
        if (scene == null || scene.Camera == null)
        {
            _reason = AppendReason(_reason, "race window camera is unavailable");
            return false;
        }

        UmaYuRaceAssets assets = scene.Assets;
        UmaYuRaceAssets.RaceIntroRow row = assets.FindIntro(scene.CourseId, scene.RaceId);
        List<string> candidates = assets.FindIntroClipCandidates(scene.TrackId, row);
        if (candidates.Count == 0)
        {
            _reason = AppendReason(_reason, row == null
                ? "no race row for course " + scene.CourseId
                : "no title camera clip for track " + scene.TrackId);
            return false;
        }

        AnimationClip clip = null;
        string entry = null;
        string lastWhy = null;
        string authored = assets.FindIntroClip(scene.TrackId, row);
        for (int index = 0; index < candidates.Count; index++)
        {
            if (!assets.LoadIntroClip(scene.Environment, candidates[index], out AnimationClip loaded,
                    out string why))
            {
                lastWhy = why;
                continue;
            }
            clip = loaded;
            entry = candidates[index];
            if (!string.Equals(entry, authored, StringComparison.Ordinal))
            {
                _reason = AppendReason(_reason, "the authored shot is not installed; using "
                    + entry.Substring(entry.LastIndexOf('/') + 1));
            }
            break;
        }

        if (clip == null)
        {
            _reason = AppendReason(_reason, "no installed title camera clip for track "
                + scene.TrackId + " (" + (lastWhy ?? "not in the manifest") + ")");
            return false;
        }

        AnimatorOverrideController template = UmaViewerBuilder.Instance != null
            ? UmaViewerBuilder.Instance.CameraOverrideController
            : null;
        if (template == null)
        {
            _reason = AppendReason(_reason, "the camera animation controller template is unavailable");
            return false;
        }

        _root = new GameObject("UmaYuRaceIntroCamera").transform;
        if (scene.Root != null) _root.SetParent(scene.Root, false);
        _root.localPosition = Vector3.zero;
        _root.localRotation = Quaternion.identity;
        _root.localScale = Vector3.one;

        _animator = _root.gameObject.AddComponent<Animator>();
        var controller = new AnimatorOverrideController(template);
        controller[CameraClipSlot] = clip;
        _animator.runtimeAnimatorController = controller;
        _animator.applyRootMotion = false;
        _animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
        _animator.speed = 0f;
        _animator.Play(CameraState, 0, 0f);
        _animator.Update(0f);

        _clip = clip;
        _entry = entry;
        _camera = scene.Camera;
        // The authored clips run 16–23 s; the shot is their own length clamped to the frame the
        // reference race gives the sweep, so a long clip never spends 20 s on the title.
        _shotSeconds = Mathf.Clamp(clip.length, MinShotSeconds, MaxShotSeconds);
        _duration = _shotSeconds + FadeSeconds * 2f;

        Log("[race] intro: " + entry + " (" + clip.length.ToString("F2")
            + "s clip, showing " + _shotSeconds.ToString("F1") + "s)"
            + (_reason != null ? " — " + _reason : ""));
        return true;
    }

    /// <summary>
    /// Builds the procedural aerial flyover along the session's own racing line: high above the
    /// homestretch, sweeping over the course and descending onto the start gate. Returns false when
    /// the world carries no racing line, which the caller reports instead of inventing a shot.
    /// </summary>
    private bool BuildProceduralShot(UmaYuRaceSceneBuilder scene)
    {
        if (scene == null || scene.Camera == null)
        {
            return false;
        }
        UmaYuRaceTrack track = scene.Track;
        UmaYuRaceTrack.Summary summary = scene.TrackSummary;
        if (track == null || !track.IsBuilt || summary == null || summary.Distance <= 0f)
        {
            _reason = AppendReason(_reason,
                "the racing line is unavailable; no course camera could be placed");
            return false;
        }

        _camera = scene.Camera;
        _clip = null;
        _entry = null;
        _flyoverPositions.Clear();
        _flyoverTargets.Clear();

        float distance = summary.Distance;
        for (int index = 0; index < FlyoverFractions.Length; index++)
        {
            float metres = FlyoverFractions[index] * distance;
            UmaYuRaceTrack.Pose pose = track.PoseAt(metres, FlyoverLanes[index]);
            _flyoverPositions.Add(pose.Position + Vector3.up * FlyoverHeights[index]);

            float targetMetres = Mathf.Max(0f, metres - FlyoverLookBackMetres);
            Vector3 target = targetMetres <= 0.01f
                ? track.GateCenter
                : track.PoseAt(targetMetres, 0f).Position;
            _flyoverTargets.Add(target + Vector3.up * 2f);
        }

        _shotSeconds = ProceduralShotSeconds;
        _duration = _shotSeconds + FadeSeconds * 2f;
        _reason = AppendReason(_reason, "the track ships no title camera clip; playing the "
            + "procedural aerial flyover");
        Log("[race] intro: procedural flyover over " + FlyoverFractions.Length
            + " keyframes, " + _shotSeconds.ToString("F1") + "s"
            + (_reason != null ? " — " + _reason : ""));
        return true;
    }

    private void ApplyFades()
    {
        float inAlpha = FadeSeconds > 0f ? Mathf.Clamp01(1f - _elapsed / FadeSeconds) : 0f;
        float shotEnd = FadeSeconds + _shotSeconds;
        float outAlpha = FadeSeconds > 0f
            ? Mathf.Clamp01((_elapsed - shotEnd) / FadeSeconds)
            : 0f;
        if (_curtainGroup != null) _curtainGroup.alpha = Mathf.Max(inAlpha, outAlpha);

        if (_cardGroup != null)
        {
            float cardIn = Mathf.Clamp01((_elapsed - FadeSeconds * 0.5f) / FadeSeconds);
            float cardOut = Mathf.Clamp01((_elapsed - (shotEnd - 1f)) / 1f);
            _cardGroup.alpha = Mathf.Clamp01(cardIn - cardOut);
        }
    }

    /// <summary>Updates theme colors and localized labels on the active intro title card.</summary>
    public void RefreshUi()
    {
        if (_overlay == null || _title == null) return;

        if (_cardImage != null) _cardImage.color = UmaYuRaceUiTheme.TitleCardBg;
        if (_accentImage != null) _accentImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_titleText != null)
        {
            _titleText.text = _title.Title ?? CourseHeading(_title);
            _titleText.color = UmaYuRaceUiTheme.TextActive;
        }
        if (_courseText != null)
        {
            _courseText.text = _title.CourseLine();
            _courseText.color = UmaYuRaceUiTheme.TextPrimary;
        }
        if (_conditionText != null)
        {
            _conditionText.text = _title.ConditionLine();
            _conditionText.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_gradeBadgeImage != null) _gradeBadgeImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_gradeLabelText != null) _gradeLabelText.color = UmaYuRaceUiTheme.OnAccent;
    }

    private void BuildOverlay(TitleInfo title)
    {
        _overlay = new GameObject("UmaYuRaceIntro");
        Canvas canvas = _overlay.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = _overlay.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        GameObject curtain = UmaYuLiveUi.CreatePanel(_overlay.transform, "Curtain",
            new Color(0f, 0f, 0f, 1f), UmaYuLiveUi.GetFlatSprite());
        Stretch(curtain.GetComponent<RectTransform>());
        _curtainGroup = curtain.AddComponent<CanvasGroup>();
        _curtainGroup.alpha = 1f;

        if (title == null) return;

        string heading = title.Title ?? CourseHeading(title);
        string courseLine = title.CourseLine();
        string conditionLine = title.ConditionLine();
        string grade = title.GradeLabel();

        GameObject card = UmaYuLiveUi.CreatePanel(_overlay.transform, "TitleCard",
            UmaYuRaceUiTheme.TitleCardBg, UmaYuLiveUi.GetRoundedRectSprite(12));
        _cardImage = card.GetComponent<Image>();
        RectTransform cardRect = card.GetComponent<RectTransform>();
        cardRect.anchorMin = new Vector2(0.5f, 0f);
        cardRect.anchorMax = new Vector2(0.5f, 0f);
        cardRect.pivot = new Vector2(0.5f, 0f);
        cardRect.anchoredPosition = new Vector2(0f, 96f);
        cardRect.sizeDelta = new Vector2(CardWidth, CardHeight);
        _cardGroup = card.AddComponent<CanvasGroup>();
        _cardGroup.alpha = 0f;

        GameObject accent = UmaYuLiveUi.CreatePanel(card.transform, "Accent",
            UmaYuRaceUiTheme.AccentFill, UmaYuLiveUi.GetRoundedRectSprite(2));
        _accentImage = accent.GetComponent<Image>();
        RectTransform accentRect = accent.GetComponent<RectTransform>();
        accentRect.anchorMin = new Vector2(0f, 0f);
        accentRect.anchorMax = new Vector2(0f, 1f);
        accentRect.pivot = new Vector2(0f, 0.5f);
        accentRect.anchoredPosition = Vector2.zero;
        accentRect.sizeDelta = new Vector2(5f, -28f);

        _titleText = UmaYuLiveUi.CreateText(card.transform, "Title", heading, 30,
            UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_titleText.rectTransform, 30f, 20f, CardWidth - (grade != null ? 210f : 60f), 40f);
        _titleText.horizontalOverflow = HorizontalWrapMode.Overflow;

        _courseText = UmaYuLiveUi.CreateText(card.transform, "Course", courseLine, 16,
            UmaYuRaceUiTheme.TextPrimary, FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_courseText.rectTransform, 30f, 64f, CardWidth - 60f, 24f);
        _courseText.horizontalOverflow = HorizontalWrapMode.Overflow;

        _conditionText = UmaYuLiveUi.CreateText(card.transform, "Conditions",
            conditionLine, 13, UmaYuRaceUiTheme.TextMuted, FontStyle.Normal, TextAnchor.MiddleLeft);
        PlaceTopLeft(_conditionText.rectTransform, 30f, 94f, CardWidth - 60f, 22f);
        _conditionText.horizontalOverflow = HorizontalWrapMode.Overflow;

        if (grade != null) BuildGradeBadge(card.transform, grade);
    }

    private void BuildGradeBadge(Transform parent, string grade)
    {
        GameObject badge = UmaYuLiveUi.CreatePanel(parent, "Grade",
            UmaYuRaceUiTheme.AccentFill, UmaYuLiveUi.GetRoundedRectSprite(6));
        _gradeBadgeImage = badge.GetComponent<Image>();
        RectTransform rect = badge.GetComponent<RectTransform>();
        rect.anchorMin = new Vector2(1f, 1f);
        rect.anchorMax = new Vector2(1f, 1f);
        rect.pivot = new Vector2(1f, 1f);
        rect.anchoredPosition = new Vector2(-28f, -22f);
        rect.sizeDelta = new Vector2(92f, 34f);

        _gradeLabelText = UmaYuLiveUi.CreateText(badge.transform, "Label", grade, 17,
            UmaYuRaceUiTheme.OnAccent, FontStyle.Bold, TextAnchor.MiddleCenter);
        Stretch(_gradeLabelText.rectTransform);
    }

    private void Finish()
    {
        _stage = Stage.Done;
        _elapsed = _duration;
        if (_overlay != null) _overlay.SetActive(false);
        _finishedEvent = true;
    }

    private static string AppendReason(string existing, string addition)
    {
        if (string.IsNullOrEmpty(addition)) return existing;
        return string.IsNullOrEmpty(existing) ? addition : existing + "; " + addition;
    }

    private static string CourseHeading(TitleInfo title)
    {
        return !string.IsNullOrEmpty(title.CourseName)
            ? title.CourseName
            : UmaYuRaceUiTheme.CourseFallback(title.CourseId);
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

    /// <summary>Writes one intro line to the bridge log that release builds keep.</summary>
    private static void Log(string message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log(message);
        else Debug.Log(message);
    }

    private static string Normalize(string level)
    {
        if (level == LevelMovie) return LevelMovie;
        if (level == LevelOff) return LevelOff;
        return LevelCamera;
    }
}
