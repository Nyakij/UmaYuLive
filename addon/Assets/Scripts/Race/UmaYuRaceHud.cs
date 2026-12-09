using System;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Broadcast HUD of a Race 3D session (Plan 1 Phase 9): the top `START ---- GOAL` progress bar with
/// one marker per uma, the player's live rank, the remaining distance, a Last Spurt badge and
/// skill-activation popups.
///
/// The HUD is presentation only. Every value it draws is fed by <see
/// cref="UmaYuRaceController"/> from the streamed traces and the `race_load` metadata, so it can
/// never disagree with the wire: the rank is the controller's own live order, the distance comes
/// from the same trace samples the field is posed from, and a popup only appears for a skill the
/// simulator actually recorded. Skill labels resolve through `race_load.skill_names`; a skill whose
/// id the session did not name is counted but never makes up a caption.
///
/// It never consumes input (a transparent <see cref="CanvasGroup"/> disables raycasts), hides
/// itself during the pre-race stages and while the result board owns the screen, re-arms a skill
/// trigger whenever the clock jumps back before its `start_m`, and destroys every object it created
/// in <see cref="Close"/>.
/// </summary>
public sealed class UmaYuRaceHud
{
    /// <summary>Canvas order of the HUD: above the world, under the pre-race board (23000).</summary>
    public const int SortingOrder = 22000;

    /// <summary>How long one skill popup stays on screen.</summary>
    public const float ToastSeconds = 2.2f;

    /// <summary>Course fraction at which the Last Spurt badge appears (same hand-off as the audio).</summary>
    public const float LastSpurtFraction = 2f / 3f;

    private const int MaxToasts = 4;
    private const float ToastFadeSeconds = 0.35f;
    private const float StripWidth = 1180f;
    private const float StripHeight = 104f;
    private const float BarInset = 68f;
    private const float BarWidth = StripWidth - BarInset * 2f;
    private const float MarkerSize = 13f;
    private const float PlayerMarkerSize = 19f;
    private const float ToastWidth = 330f;
    private const float ToastHeight = 46f;
    private const float ToastTop = 132f;

    /// <summary>
    /// A clock jump larger than this is a seek, not playback: the skills it skipped are marked as
    /// already fired instead of popping up in a burst.
    /// </summary>
    private const float SeekJumpMs = 1000f;

    /// <summary>One field slot as the HUD draws it.</summary>
    public struct Entry
    {
        public int Slot;
        public string Name;
        public bool IsPlayer;
    }

    /// <summary>One slot's skill queue with its own re-armable trigger flags.</summary>
    private sealed class SlotSkill
    {
        public UmaYuRaceTrace.Skill[] Skills = Array.Empty<UmaYuRaceTrace.Skill>();
        public string[] Names = Array.Empty<string>();
        public bool[] Fired = Array.Empty<bool>();
    }

    private GameObject _root;
    private Image _stripImage;
    private RectTransform[] _markers = Array.Empty<RectTransform>();
    private Image[] _markerImages = Array.Empty<Image>();
    private Text[] _rankLabels = Array.Empty<Text>();
    private Text _rankText;
    private Text _remainText;
    private GameObject _spurtBadge;
    private Image _spurtBadgeImage;
    private Text _spurtBadgeText;
    private Text _startLabel;
    private Text _goalLabel;
    private Image _trackImage;
    private CanvasGroup[] _toastGroups = Array.Empty<CanvasGroup>();
    private Image[] _toastImages = Array.Empty<Image>();
    private Image[] _toastStripes = Array.Empty<Image>();
    private Text[] _toastNames = Array.Empty<Text>();
    private Text[] _toastSkills = Array.Empty<Text>();
    private float[] _toastAges = Array.Empty<float>();
    private int[] _lastRankOrder = Array.Empty<int>();
    private int _toastCursor;
    private Entry[] _entries = Array.Empty<Entry>();
    private SlotSkill[] _slots = Array.Empty<SlotSkill>();
    private float _distance;
    private float _lastPosMs = -1f;
    private float _leaderMetres;
    private float _remainingMetres;
    private int _playerRank;
    private bool _lastSpurt;
    private int _skillsFired;
    private int _toastsShown;
    private string _lastSkill;

    /// <summary>True once <see cref="Build"/> created the canvas.</summary>
    public bool IsBuilt => _root != null;

    /// <summary>True while the canvas is drawn.</summary>
    public bool IsVisible => _root != null && _root.activeSelf;

    /// <summary>Course metres of the leading uma at the last tick (clamped to the distance).</summary>
    public float LeaderMetres => _leaderMetres;

    /// <summary>Course metres left for the leader at the last tick.</summary>
    public float RemainingMetres => _remainingMetres;

    /// <summary>Best live 1-based rank among the player umas, 0 when none is loaded.</summary>
    public int PlayerRank => _playerRank;

    /// <summary>True once the leader is past the Late Race hand-off.</summary>
    public bool LastSpurt => _lastSpurt;

    /// <summary>Player skill activations triggered since the last reset.</summary>
    public int SkillsFired => _skillsFired;

    /// <summary>Skill popups actually drawn since the last reset.</summary>
    public int ToastsShown => _toastsShown;

    /// <summary>Label of the last drawn popup, or null when none was drawn yet.</summary>
    public string LastSkill => _lastSkill;

    /// <summary>Skills installed across the field, so a client can tell "no skills" from "none fired".</summary>
    public int SkillCount
    {
        get
        {
            int total = 0;
            for (int slot = 0; slot < _slots.Length; slot++) total += _slots[slot].Skills.Length;
            return total;
        }
    }

    /// <summary>
    /// Builds the canvas for one field. `entries` is the load's own slot list, so the markers are
    /// drawn in slot order and the player umas keep their identity from `race_load`.
    /// </summary>
    public void Build(Entry[] entries, float distance)
    {
        Close();

        _entries = entries ?? Array.Empty<Entry>();
        _distance = Mathf.Max(0f, distance);
        _remainingMetres = _distance;
        _slots = new SlotSkill[_entries.Length];
        for (int index = 0; index < _slots.Length; index++) _slots[index] = new SlotSkill();
        _markers = new RectTransform[_entries.Length];
        _markerImages = new Image[_entries.Length];
        _rankLabels = new Text[_entries.Length];
        _lastRankOrder = Array.Empty<int>();

        BuildCanvas();
        BuildStrip();
        BuildToasts();

        _root.SetActive(false);
        ResetTriggers();
    }

    /// <summary>Installs one slot's skill queue plus the display names resolved from `race_load`.</summary>
    public void SetSkills(int slot, UmaYuRaceTrace.Skill[] skills, string[] names)
    {
        if (slot < 0 || slot >= _slots.Length) return;

        SlotSkill queue = _slots[slot];
        queue.Skills = skills ?? Array.Empty<UmaYuRaceTrace.Skill>();
        queue.Fired = new bool[queue.Skills.Length];
        queue.Names = new string[queue.Skills.Length];
        for (int index = 0; index < queue.Names.Length; index++)
        {
            queue.Names[index] = names != null && index < names.Length ? names[index] : null;
        }
    }

    /// <summary>
    /// Clears every trigger and counter, so a seek to the start or a replay fires the skills again
    /// from a clean slate instead of inheriting the previous run's latches.
    /// </summary>
    public void ResetTriggers()
    {
        for (int slot = 0; slot < _slots.Length; slot++)
        {
            SlotSkill queue = _slots[slot];
            if (queue.Fired.Length == queue.Skills.Length) Array.Clear(queue.Fired, 0, queue.Fired.Length);
            else queue.Fired = new bool[queue.Skills.Length];
        }
        _skillsFired = 0;
        _toastsShown = 0;
        _lastSkill = null;
        _lastPosMs = -1f;
    }

    /// <summary>Shows or hides the canvas without rebuilding it.</summary>
    public void SetVisible(bool visible)
    {
        if (_root == null) return;
        if (_root.activeSelf == visible) return;
        _root.SetActive(visible);
    }

    /// <summary>Hides the canvas.</summary>
    public void Hide()
    {
        SetVisible(false);
    }

    /// <summary>
    /// Advances the HUD for one frame: leader, remaining distance, player rank, Last Spurt state,
    /// the marker positions and the skill toasts. `positions[slot]` is the sampled course metre of
    /// that slot, or a negative value when the slot has no trace yet.
    /// </summary>
    public void Tick(float posMs, float deltaTime, int[] rankOrder, float[] positions, bool running)
    {
        if (_root == null || !_root.activeSelf) return;

        float leader = 0f;
        bool any = false;
        for (int index = 0; index < _markers.Length; index++)
        {
            float metres = positions != null && index < positions.Length ? positions[index] : -1f;
            RectTransform marker = _markers[index];
            if (marker == null) continue;
            if (metres < 0f)
            {
                if (marker.gameObject.activeSelf) marker.gameObject.SetActive(false);
                continue;
            }
            if (!marker.gameObject.activeSelf) marker.gameObject.SetActive(true);

            float norm = _distance > 0f ? Mathf.Clamp01(metres / _distance) : 0f;
            marker.anchoredPosition = new Vector2(norm * BarWidth, 0f);
            if (!any || metres > leader)
            {
                leader = metres;
                any = true;
            }
        }

        _leaderMetres = any ? Mathf.Min(leader, _distance) : 0f;
        _remainingMetres = Mathf.Max(0f, _distance - _leaderMetres);
        _lastSpurt = _distance > 0f && _leaderMetres >= _distance * LastSpurtFraction;

        UpdateLabels(rankOrder);
        // A paused clock leaves the trigger latches untouched, so a skill whose start the user
        // paused on still pops up once playback resumes instead of being swallowed.
        if (running) UpdateTriggers(posMs, positions);
        UpdateToasts(deltaTime);
        _lastPosMs = posMs;
    }

    /// <summary>Destroys the canvas and every object it created.</summary>
    public void Close()
    {
        if (_root != null) UnityEngine.Object.Destroy(_root);
        _root = null;
        _stripImage = null;
        _markers = Array.Empty<RectTransform>();
        _markerImages = Array.Empty<Image>();
        _rankLabels = Array.Empty<Text>();
        _rankText = null;
        _remainText = null;
        _spurtBadge = null;
        _spurtBadgeImage = null;
        _spurtBadgeText = null;
        _startLabel = null;
        _goalLabel = null;
        _trackImage = null;
        _toastGroups = Array.Empty<CanvasGroup>();
        _toastImages = Array.Empty<Image>();
        _toastStripes = Array.Empty<Image>();
        _toastNames = Array.Empty<Text>();
        _toastSkills = Array.Empty<Text>();
        _toastAges = Array.Empty<float>();
        _lastRankOrder = Array.Empty<int>();
        _toastCursor = 0;
        _entries = Array.Empty<Entry>();
        _slots = Array.Empty<SlotSkill>();
        _distance = 0f;
        _lastPosMs = -1f;
        _leaderMetres = 0f;
        _remainingMetres = 0f;
        _playerRank = 0;
        _lastSpurt = false;
        _skillsFired = 0;
        _toastsShown = 0;
        _lastSkill = null;
    }

    /// <summary>Updates theme colors and localized labels on the Broadcast HUD.</summary>
    public void RefreshUi()
    {
        if (_root == null) return;

        if (_stripImage != null) _stripImage.color = UmaYuRaceUiTheme.HudStripBg;
        if (_rankText != null) _rankText.color = UmaYuRaceUiTheme.TextActive;
        if (_remainText != null) _remainText.color = UmaYuRaceUiTheme.TextPrimary;
        if (_spurtBadgeImage != null) _spurtBadgeImage.color = UmaYuRaceUiTheme.AccentFill;
        if (_spurtBadgeText != null)
        {
            _spurtBadgeText.text = UmaYuRaceUiTheme.HudLastSpurt();
            _spurtBadgeText.color = UmaYuRaceUiTheme.OnAccent;
        }
        if (_startLabel != null)
        {
            _startLabel.text = UmaYuRaceUiTheme.HudStart();
            _startLabel.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_goalLabel != null)
        {
            _goalLabel.text = UmaYuRaceUiTheme.HudGoal();
            _goalLabel.color = UmaYuRaceUiTheme.TextMuted;
        }
        if (_trackImage != null) _trackImage.color = UmaYuRaceUiTheme.TrackBg;

        for (int index = 0; index < _entries.Length; index++)
        {
            bool player = _entries[index].IsPlayer;
            if (index < _markerImages.Length && _markerImages[index] != null)
            {
                _markerImages[index].color = player
                    ? UmaYuRaceUiTheme.AccentOnHud
                    : UmaYuRaceUiTheme.TextMuted;
            }
            if (index < _rankLabels.Length && _rankLabels[index] != null)
            {
                _rankLabels[index].color = UmaYuRaceUiTheme.AccentOnHud;
            }
        }

        for (int index = 0; index < _toastImages.Length; index++)
        {
            if (_toastImages[index] != null) _toastImages[index].color = UmaYuRaceUiTheme.ToastBg;
            if (_toastStripes[index] != null) _toastStripes[index].color = UmaYuRaceUiTheme.AccentFill;
            if (_toastNames[index] != null) _toastNames[index].color = UmaYuRaceUiTheme.TextMuted;
            if (_toastSkills[index] != null) _toastSkills[index].color = UmaYuRaceUiTheme.TextActive;
        }

        UpdateLabels(_lastRankOrder);
    }

    private void BuildCanvas()
    {
        _root = new GameObject("UmaYuRaceHud");
        Canvas canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = SortingOrder;

        CanvasScaler scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        // The HUD is read-only: it must never swallow a click meant for the scoreboard or the scene.
        CanvasGroup group = _root.AddComponent<CanvasGroup>();
        group.blocksRaycasts = false;
        group.interactable = false;
    }

    private void BuildStrip()
    {
        GameObject strip = UmaYuLiveUi.CreatePanel(_root.transform, "Strip",
            UmaYuRaceUiTheme.HudStripBg, UmaYuLiveUi.GetRoundedRectSprite(10));
        _stripImage = strip.GetComponent<Image>();
        RectTransform stripRect = strip.GetComponent<RectTransform>();
        stripRect.anchorMin = new Vector2(0.5f, 1f);
        stripRect.anchorMax = new Vector2(0.5f, 1f);
        stripRect.pivot = new Vector2(0.5f, 1f);
        stripRect.anchoredPosition = new Vector2(0f, -16f);
        stripRect.sizeDelta = new Vector2(StripWidth, StripHeight);

        _rankText = UmaYuLiveUi.CreateText(strip.transform, "PlayerRank", string.Empty, 18,
            UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_rankText.rectTransform, 24f, 12f, 260f, 26f);

        _remainText = UmaYuLiveUi.CreateText(strip.transform, "Remaining", string.Empty, 15,
            UmaYuRaceUiTheme.TextPrimary, FontStyle.Bold, TextAnchor.MiddleCenter);
        RectTransform remainRect = _remainText.rectTransform;
        remainRect.anchorMin = new Vector2(0.5f, 1f);
        remainRect.anchorMax = new Vector2(0.5f, 1f);
        remainRect.pivot = new Vector2(0.5f, 1f);
        remainRect.anchoredPosition = new Vector2(0f, -12f);
        remainRect.sizeDelta = new Vector2(360f, 24f);

        GameObject badge = UmaYuLiveUi.CreatePanel(strip.transform, "LastSpurt", UmaYuRaceUiTheme.AccentFill,
            UmaYuLiveUi.GetRoundedRectSprite(9));
        _spurtBadgeImage = badge.GetComponent<Image>();
        RectTransform badgeRect = badge.GetComponent<RectTransform>();
        PlaceTopRight(badgeRect, 24f, 12f, 136f, 26f);
        _spurtBadgeText = UmaYuLiveUi.CreateText(badge.transform, "Label",
            UmaYuRaceUiTheme.HudLastSpurt(), 11,
            UmaYuRaceUiTheme.OnAccent, FontStyle.Bold, TextAnchor.MiddleCenter);
        Stretch(_spurtBadgeText.rectTransform);
        _spurtBadge = badge;
        _spurtBadge.SetActive(false);

        _startLabel = UmaYuLiveUi.CreateText(strip.transform, "StartLabel",
            UmaYuRaceUiTheme.HudStart(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
        PlaceTopLeft(_startLabel.rectTransform, 24f, 48f, 96f, 16f);

        _goalLabel = UmaYuLiveUi.CreateText(strip.transform, "GoalLabel",
            UmaYuRaceUiTheme.HudGoal(), 10,
            UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleRight);
        PlaceTopRight(_goalLabel.rectTransform, 24f, 48f, 96f, 16f);

        GameObject track = UmaYuLiveUi.CreatePanel(strip.transform, "Track",
            UmaYuRaceUiTheme.TrackBg, UmaYuLiveUi.GetRoundedRectSprite(4));
        _trackImage = track.GetComponent<Image>();
        RectTransform trackRect = track.GetComponent<RectTransform>();
        PlaceTopLeft(trackRect, BarInset, 72f, BarWidth, 8f);

        GameObject markers = new GameObject("Markers", typeof(RectTransform));
        markers.transform.SetParent(strip.transform, false);
        RectTransform markersRect = markers.GetComponent<RectTransform>();
        PlaceTopLeft(markersRect, BarInset, 72f, BarWidth, 8f);

        for (int index = 0; index < _entries.Length; index++)
        {
            Entry entry = _entries[index];
            bool player = entry.IsPlayer;
            float size = player ? PlayerMarkerSize : MarkerSize;

            GameObject marker = UmaYuLiveUi.CreatePanel(markersRect, "Marker_" + index,
                player ? UmaYuRaceUiTheme.AccentOnHud : UmaYuRaceUiTheme.TextMuted,
                UmaYuLiveUi.GetCircleSprite());
            _markerImages[index] = marker.GetComponent<Image>();
            RectTransform markerRect = marker.GetComponent<RectTransform>();
            markerRect.anchorMin = new Vector2(0f, 0.5f);
            markerRect.anchorMax = new Vector2(0f, 0.5f);
            markerRect.pivot = new Vector2(0.5f, 0.5f);
            markerRect.sizeDelta = new Vector2(size, size);
            markerRect.anchoredPosition = Vector2.zero;
            marker.SetActive(false);
            _markers[index] = markerRect;

            if (!player) continue;

            Text rankLabel = UmaYuLiveUi.CreateText(marker.transform, "RankLabel", string.Empty,
                11, UmaYuRaceUiTheme.AccentOnHud, FontStyle.Bold, TextAnchor.MiddleCenter);
            RectTransform rankRect = rankLabel.rectTransform;
            rankRect.anchorMin = new Vector2(0.5f, 1f);
            rankRect.anchorMax = new Vector2(0.5f, 1f);
            rankRect.pivot = new Vector2(0.5f, 0f);
            rankRect.anchoredPosition = new Vector2(0f, 4f);
            rankRect.sizeDelta = new Vector2(72f, 16f);
            rankLabel.horizontalOverflow = HorizontalWrapMode.Overflow;
            _rankLabels[index] = rankLabel;
        }
    }

    private void BuildToasts()
    {
        GameObject column = new GameObject("Toasts", typeof(RectTransform));
        column.transform.SetParent(_root.transform, false);
        RectTransform columnRect = column.GetComponent<RectTransform>();
        columnRect.anchorMin = new Vector2(1f, 1f);
        columnRect.anchorMax = new Vector2(1f, 1f);
        columnRect.pivot = new Vector2(1f, 1f);
        columnRect.anchoredPosition = new Vector2(-24f, -ToastTop);
        columnRect.sizeDelta = new Vector2(ToastWidth, ToastHeight * MaxToasts + 8f * (MaxToasts - 1));

        _toastGroups = new CanvasGroup[MaxToasts];
        _toastImages = new Image[MaxToasts];
        _toastStripes = new Image[MaxToasts];
        _toastNames = new Text[MaxToasts];
        _toastSkills = new Text[MaxToasts];
        _toastAges = new float[MaxToasts];

        for (int index = 0; index < MaxToasts; index++)
        {
            GameObject toast = UmaYuLiveUi.CreatePanel(column.transform, "Toast_" + index,
                UmaYuRaceUiTheme.ToastBg, UmaYuLiveUi.GetRoundedRectSprite(8));
            _toastImages[index] = toast.GetComponent<Image>();
            RectTransform toastRect = toast.GetComponent<RectTransform>();
            PlaceTopLeft(toastRect, 0f, index * (ToastHeight + 8f), ToastWidth, ToastHeight);

            GameObject stripe = UmaYuLiveUi.CreatePanel(toast.transform, "Stripe",
                UmaYuRaceUiTheme.AccentFill, UmaYuLiveUi.GetRoundedRectSprite(2));
            _toastStripes[index] = stripe.GetComponent<Image>();
            RectTransform stripeRect = stripe.GetComponent<RectTransform>();
            stripeRect.anchorMin = new Vector2(0f, 0f);
            stripeRect.anchorMax = new Vector2(0f, 1f);
            stripeRect.pivot = new Vector2(0f, 0.5f);
            stripeRect.anchoredPosition = new Vector2(0f, 0f);
            stripeRect.sizeDelta = new Vector2(3f, -14f);

            _toastNames[index] = UmaYuLiveUi.CreateText(toast.transform, "Name", string.Empty, 10,
                UmaYuRaceUiTheme.TextMuted, FontStyle.Bold, TextAnchor.MiddleLeft);
            PlaceTopLeft(_toastNames[index].rectTransform, 14f, 6f, ToastWidth - 28f, 14f);

            _toastSkills[index] = UmaYuLiveUi.CreateText(toast.transform, "Skill", string.Empty, 14,
                UmaYuRaceUiTheme.TextActive, FontStyle.Bold, TextAnchor.MiddleLeft);
            PlaceTopLeft(_toastSkills[index].rectTransform, 14f, 21f, ToastWidth - 28f, 20f);
            _toastSkills[index].horizontalOverflow = HorizontalWrapMode.Overflow;

            CanvasGroup group = toast.AddComponent<CanvasGroup>();
            group.alpha = 0f;
            group.blocksRaycasts = false;
            group.interactable = false;
            _toastGroups[index] = group;
        }
    }

    private void UpdateLabels(int[] rankOrder)
    {
        if (rankOrder != null && rankOrder.Length > 0)
        {
            if (_lastRankOrder.Length != rankOrder.Length) _lastRankOrder = new int[rankOrder.Length];
            Array.Copy(rankOrder, _lastRankOrder, rankOrder.Length);
        }

        int best = 0;
        for (int index = 0; index < _entries.Length; index++)
        {
            Entry entry = _entries[index];
            if (!entry.IsPlayer) continue;

            int rank = rankOrder != null && entry.Slot >= 0 && entry.Slot < rankOrder.Length
                ? rankOrder[entry.Slot]
                : 0;
            if (rank <= 0) continue;
            if (best == 0 || rank < best) best = rank;

            Text label = _rankLabels[index];
            if (label == null) continue;
            string text = UmaYuRaceUiTheme.HudRankOrdinal(rank);
            if (label.text != text) label.text = text;
        }

        string rankText = best > 0 ? "★ " + UmaYuRaceUiTheme.HudRankOrdinal(best) : string.Empty;
        if (_rankText != null && _rankText.text != rankText) _rankText.text = rankText;

        string remainText = UmaYuRaceUiTheme.HudRemainingMetres(Mathf.CeilToInt(_remainingMetres));
        if (_remainText != null && _remainText.text != remainText) _remainText.text = remainText;

        if (_spurtBadge != null && _spurtBadge.activeSelf != _lastSpurt)
        {
            _spurtBadge.SetActive(_lastSpurt);
        }
        _playerRank = best;
    }

    private void UpdateTriggers(float posMs, float[] positions)
    {
        bool jump = _lastPosMs < 0f || Mathf.Abs(posMs - _lastPosMs) > SeekJumpMs;

        for (int index = 0; index < _entries.Length; index++)
        {
            if (!_entries[index].IsPlayer) continue;

            SlotSkill queue = _slots[index];
            float metres = positions != null && index < positions.Length ? positions[index] : -1f;
            if (metres < 0f) continue;

            for (int skill = 0; skill < queue.Skills.Length; skill++)
            {
                UmaYuRaceTrace.Skill activation = queue.Skills[skill];
                if (metres < activation.StartM)
                {
                    queue.Fired[skill] = false;
                    continue;
                }
                if (queue.Fired[skill]) continue;
                queue.Fired[skill] = true;
                _skillsFired++;
                if (jump) continue;
                ShowToast(_entries[index].Name, queue.Names[skill]);
            }
        }
    }

    private void ShowToast(string umaName, string skillName)
    {
        if (string.IsNullOrEmpty(skillName)) return;

        int index = _toastCursor;
        _toastCursor = (_toastCursor + 1) % MaxToasts;

        if (_toastNames[index] != null)
        {
            _toastNames[index].text = string.IsNullOrEmpty(umaName) ? "Uma" : umaName;
        }
        if (_toastSkills[index] != null) _toastSkills[index].text = skillName;
        _toastAges[index] = ToastSeconds;
        if (_toastGroups[index] != null) _toastGroups[index].alpha = 1f;
        _toastsShown++;
        _lastSkill = skillName;
    }

    private void UpdateToasts(float deltaTime)
    {
        for (int index = 0; index < _toastGroups.Length; index++)
        {
            CanvasGroup group = _toastGroups[index];
            if (group == null || group.alpha <= 0f) continue;

            _toastAges[index] -= deltaTime;
            if (_toastAges[index] <= 0f)
            {
                _toastAges[index] = 0f;
                group.alpha = 0f;
                continue;
            }
            group.alpha = Mathf.Clamp01(_toastAges[index] / ToastFadeSeconds);
        }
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
