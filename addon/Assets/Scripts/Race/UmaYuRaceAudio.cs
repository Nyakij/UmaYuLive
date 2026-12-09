using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CriWareFormats;
using NAudio.Wave;
using UmaMusumeAudio;
using UnityEngine;

/// <summary>
/// Race music for the 3D race (Plan 1 Phase 5C, scheduling rewritten in Phase 6): resolves the
/// race's own `race_bgm` row, reads the first/second `race_bgm_pattern` rows and follows the
/// race clock.
///
/// Authored `bgm_time_N` is the **remaining race time in game-clock seconds that the arrangement
/// in that column covers**, not a point on an elapsed timeline. Phase 6 measured this against
/// `race_bgm_pattern` and the AWB payloads: the second pattern's `x_race_ls_01..NN` columns carry
/// increasing times (8..80) while the clips themselves get longer in lockstep (12..79 s measured
/// at 48 kHz; the column is consistently a few seconds shorter than its own clip), i.e. one
/// arrangement per remaining-time budget. Reading the columns as elapsed boundaries is what used
/// to restart a new arrangement roughly every 2.5 s (`ls_04 → ls_05 → … → ls_99` in
/// `UmaYuLive.log`). The scheduler therefore picks **one** arrangement whose budget first covers
/// the time left to the finish, plays it once and latches it. Because the budget is a real-audio
/// measurement, the comparison uses real seconds, not the display clock scale.
///
/// The first pattern is a short/full pair (`race_short` / `race_full`) and is chosen **once** from
/// the time left before the Late Race, then looped. The second pattern takes over at the Late-Race
/// hand-off (~2/3 of the distance) and runs to the winner's finish; the result cutin and result
/// list cues play after it, the jingle once and the list as a loop.
///
/// Phase 7C adds the pre-race cues: `race_bgm.paddock_bgm_*` while the paddock is on screen,
/// `race_bgm.entrytable_bgm_*` while the entry board is, and the race's own opening cue
/// (`race.ff_cue_name`, `real_ff_cue_name` when that variant is installed) — Phase 6 opens the
/// course intro with that fanfare, and the board's lead window never repeats one already played.
/// A row whose cue column is empty stays silent and says so; no substitute music is invented.
/// Every switch fades the outgoing cue over <see cref="StageFadeSecs"/>, because no proven join
/// exists from `race_bgm`/`race` to `race_bgm_cutin.fadeout_time` (Phase 7C measurement: 0 of 8
/// cutin cues match a `race_bgm` result cue).
///
/// Playback owns its decoders (Plan 1 Phase 3): a cue is decoded once per playback source, so a
/// crossfade, an unmute restart or a replay can never have two sources reading one stream
/// position. The clip of a looped cue whose HCA carries authored loop points covers `0 .. loop
/// end` and wraps onto the authored loop start, so the intro plays once and the seam is the
/// authored one instead of a restart from 0:00; a one-shot always plays exactly once — an HCA loop
/// chunk no longer keeps a fanfare or a jingle alive forever. Both latches (the first-half length
/// choice and the Late-Race section) are cleared only on `BeginRace`, on a seek out of the Late
/// Race and on a replay out of the result board, so nothing about the arrangement is recomputed
/// while the clock runs.
///
/// Audio never drives the race: the controller's clock stays authoritative. A missing row,
/// pattern or cue makes the music silent with a reason in `race_state.audio`, and a failed
/// decode never throws into the race loop.
/// </summary>
public sealed class UmaYuRaceAudio
{
    private const float CrossfadeSecs = 0.35f;
    private const float ResultJingleGraceSecs = 0.5f;
    private const float MinAudibleVolume = 0.0001f;

    /// <summary>
    /// `bgm_time_N` value that means "this arrangement is the full-length theme": the measured
    /// rows use `999` for a full theme. Any real budget is far below it, so the sentinel is
    /// unambiguous.
    /// </summary>
    private const float OpenEndedBgmTime = 999f;

    /// <summary>Fade used between the pre-race cues (Phase 7C).</summary>
    private const float StageFadeSecs = 0.25f;

    /// <summary>
    /// Separates the looped variant of a cue from its one-shot variant in the decoded-cue cache,
    /// because a self-looping HCA is wrapped in a different clip for each.
    /// </summary>
    private const string LoopKeySuffix = "\u0001loop";

    /// <summary>Filled at load and reported once in `evt:race_ready.audio` and `race_ready.pre_race`.</summary>
    public sealed class Summary
    {
        public int RowId;
        public int FirstPatternId;
        public int SecondPatternId;
        public int FirstSegments;
        public int SecondSegments;
        public int CuesAvailable;
        public int CuesTotal;
        public float TriggerTimeAgo;
        public string TriggerCue;
        public string SkipTriggerCue;
        public string MutedReason;
        public string PaddockCue;
        public string EntryCue;
        public string FanfareCue;
        public string FanfareSheet;
        public string FanfareReason;
    }

    private enum Stage
    {
        Idle,
        Intro,
        Paddock,
        Entry,
        Fanfare,
        Race,
        ResultJingle,
        ResultList
    }

    private readonly Summary _summary = new Summary();

    /// <summary>
    /// Decoded cues, keyed by `cue` for the one-shot variant and `cue|loop` for the looped one, so
    /// a looped read and a one-shot read can never share a decoder.
    /// </summary>
    private readonly Dictionary<string, CueEntry> _entries =
        new Dictionary<string, CueEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedCues =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UmaDatabaseEntry> _awbs =
        new Dictionary<string, UmaDatabaseEntry>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, UmaDatabaseEntry> _acbs =
        new Dictionary<string, UmaDatabaseEntry>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// One decoded cue: one HCA `AwbReader`/`FileStream` plus one decoder instance and one
    /// streaming `AudioClip` per playback source, so two sources never read the same decoder
    /// state (the crossfade and the unmute restart used to corrupt a shared one).
    ///
    /// A looped cue of an HCA that carries authored loop points is exposed as a clip covering
    /// `0 .. loop end`: the first pass plays the authored intro once, and every wrap maps Unity's
    /// position 0 back onto the authored loop start, so a looped theme never stops early and never
    /// replays its intro.
    /// </summary>
    private sealed class CueEntry : IDisposable
    {
        public string Cue;
        public AwbReader Reader;
        public FileStream File;
        public bool Loop;
        public bool SelfLoops;
        public int LoopStartSamples;
        public int LengthSamples;
        public float LengthSecs;
        public readonly AudioClip[] Clips = new AudioClip[2];
        public readonly UmaWaveStream[] Streams = new UmaWaveStream[2];

        /// <summary>Per-source count of samples already delivered by the clip's reader, which is
        /// what tells a wrap (map to the loop start) from a fresh play (start at 0).</summary>
        public readonly long[] Delivered = new long[2];

        public void Dispose()
        {
            for (int index = 0; index < Clips.Length; index++)
            {
                if (Clips[index] != null) UnityEngine.Object.Destroy(Clips[index]);
                Clips[index] = null;
            }
            for (int index = 0; index < Streams.Length; index++)
            {
                try { Streams[index]?.Dispose(); } catch (Exception) { }
                Streams[index] = null;
            }
            try { Reader?.Dispose(); } catch (Exception) { }
            try { File?.Dispose(); } catch (Exception) { }
            Reader = null;
            File = null;
        }
    }

    private GameObject _root;
    private AudioSource _sourceA;
    private AudioSource _sourceB;
    private AudioSource _active;
    private AudioSource _fadingOut;
    private float _fadeElapsed;
    private float _fadeDuration;
    private bool _fading;

    private bool _loaded;
    private bool _enabled = true;
    private float _volume = 0.8f;
    private float _clockScale = 1.18f;
    private bool _paused;
    private float _lastPosMs;

    /// <summary>Race-clock time at which the field enters the Late Race (~2/3 of the distance).</summary>
    private float _lastSpurtMs;

    /// <summary>Race-clock time at which the winner crosses the finish line.</summary>
    private float _finishMs;

    /// <summary>True once the single Late-Race arrangement has been chosen and started.</summary>
    private bool _spurtFired;

    /// <summary>Index of the chosen Late-Race arrangement inside the second pattern.</summary>
    private int _spurtIndex = -1;

    /// <summary>True while the result jingle or the result list owns the music.</summary>
    private bool _resultPlaying;

    /// <summary>Length of the result jingle that is playing, 0 when none is.</summary>
    private float _jingleSecs;

    /// <summary>True once the start fanfare was played, so the board's lead window never repeats it.</summary>
    private bool _fanfarePlayed;

    private UmaYuRaceAssets.RaceBgmRow _row;
    private UmaYuRaceAssets.RaceBgmPattern _first;
    private UmaYuRaceAssets.RaceBgmPattern _second;
    private Stage _stage = Stage.Idle;
    private int _patternId;
    private int _segmentIndex = -1;

    /// <summary>True once the first-half arrangement has been chosen for this race; it is a
    /// length choice, so it is latched and never re-picked while the clock runs down.</summary>
    private bool _firstLatched;

    /// <summary>Column index inside `_first` that the latch chose.</summary>
    private int _firstIndex = -1;

    private string _cue;
    private bool _cueMissing;
    private string _missingReason;
    private string _stageReason;
    private CueEntry _pendingEntry;
    private int _pendingGeneration;

    /// <summary>
    /// Bumped on every stage change so a queued pre-race hand-off from a stage the session has
    /// already left is discarded instead of overwriting the music that replaced it.
    /// </summary>
    private int _generation;

    private int _switches;
    private float _lastSwitchPosMs;
    private float _resultElapsed;
    private string _readyMutedReason;

    /// <summary>The `race_ready.audio` report for the loaded race.</summary>
    public Summary ReadyInfo => _summary;

    /// <summary>Applied volume, 0..1.</summary>
    public float Volume => _volume;

    /// <summary>The cue at the race clock's current segment, or null before the start.</summary>
    public string CurrentCue => _cue;

    /// <summary>Id of the pattern currently scoring the race, 0 when none applies.</summary>
    public int PatternId => _patternId;

    /// <summary>1-based index of the Late-Race arrangement that was chosen, 0 before the hand-off.</summary>
    public int LateRaceSection => _spurtIndex < 0 ? 0 : _spurtIndex + 1;

    /// <summary>True once the Late-Race arrangement started; it never restarts afterwards.</summary>
    public bool LateRaceStarted => _spurtFired;

    /// <summary>True once the race's start fanfare has been heard in this session.</summary>
    public bool FanfarePlayed => _fanfarePlayed;

    /// <summary>1-based segment inside the current pattern, 0 when none applies.</summary>
    public int Segment => _segmentIndex < 0 ? 0 : _segmentIndex + 1;

    /// <summary>Authored segment count of the current pattern.</summary>
    public int SegmentCount => CurrentPattern != null ? CurrentPattern.SegmentCount : 0;

    /// <summary>Number of cue transitions scheduled so far, including silent ones.</summary>
    public int SwitchCount => _switches;

    /// <summary>Race-clock position (ms) of the last scheduled transition.</summary>
    public float LastSwitchPosMs => _lastSwitchPosMs;

    /// <summary>`"idle"`, `"intro"`, `"paddock"`, `"entry"`, `"fanfare"`, `"race"` or `"result"`.</summary>
    public string StageName
    {
        get
        {
            switch (_stage)
            {
                case Stage.Intro: return "intro";
                case Stage.Paddock: return "paddock";
                case Stage.Entry: return "entry";
                case Stage.Fanfare: return "fanfare";
                case Stage.Race: return "race";
                case Stage.ResultJingle:
                case Stage.ResultList: return "result";
                default: return "idle";
            }
        }
    }

    /// <summary>True when no music is audible, with the reason in <see cref="MutedReason"/>.</summary>
    public bool Muted => MutedReason != null;

    /// <summary>True while one of the Phase 7C pre-race stages owns the music.</summary>
    public bool IsPreRace => _stage == Stage.Paddock || _stage == Stage.Entry
        || _stage == Stage.Fanfare;

    /// <summary>
    /// Why the music is silent: `"disabled"` from the command/settings, `"no_row"` /
    /// `"no_pattern"` when the tables have nothing, `"not_started"` before `race_start`,
    /// `"asset_missing"`/`"cue_not_found"`/`"decode_error"` for a cue the install lacks,
    /// `"no_cue_column"` when the race's row names no pre-race cue, and `"no_result_cue"` when
    /// the result row names nothing playable. Null while music plays.
    /// </summary>
    public string MutedReason
    {
        get
        {
            if (!_enabled) return "disabled";
            if (_cue == null)
            {
                if (_stage == Stage.Idle || _stage == Stage.Intro)
                {
                    return _readyMutedReason ?? "not_started";
                }
                if (IsPreRace)
                {
                    return _stageReason ?? _readyMutedReason ?? "no_cue_column";
                }
                return "no_pattern";
            }
            return _cueMissing ? _missingReason : null;
        }
    }

    /// <summary>AudioSources currently playing above the audible floor (0, 1, or 2 mid-fade).</summary>
    public int ActiveSourceCount
    {
        get
        {
            int count = 0;
            if (_sourceA != null && _sourceA.isPlaying && _sourceA.volume > MinAudibleVolume)
            {
                count++;
            }
            if (_sourceB != null && _sourceB.isPlaying && _sourceB.volume > MinAudibleVolume)
            {
                count++;
            }
            return count;
        }
    }

    private UmaYuRaceAssets.RaceBgmPattern CurrentPattern
    {
        get
        {
            if (_patternId <= 0) return null;
            if (_first != null && _first.Id == _patternId) return _first;
            if (_second != null && _second.Id == _patternId) return _second;
            return null;
        }
    }

    /// <summary>One-line summary for `race_progress` and the log.</summary>
    public string Describe()
    {
        return "row " + _summary.RowId + " pattern " + _summary.FirstPatternId + "/"
            + _summary.SecondPatternId + " segments " + _summary.FirstSegments + "/"
            + _summary.SecondSegments + " cues " + _summary.CuesAvailable + "/"
            + _summary.CuesTotal
            + (_readyMutedReason == null ? "" : " muted=" + _readyMutedReason);
    }

    /// <summary>
    /// Resolves the race's music from the master tables and prepares the cue index. Cheap: no
    /// cue is decoded until the clock reaches its segment.
    /// </summary>
    public void Load(UmaYuRaceAssets assets, int raceId, int raceGrade, float clockScale,
        bool enabled, float volume)
    {
        Close();
        _loaded = true;
        _enabled = enabled;
        _volume = Mathf.Clamp01(volume);
        _clockScale = clockScale >= 1f ? clockScale : 1.18f;

        _row = assets != null ? assets.FindBgmForRace(raceId, raceGrade) : null;
        if (_row == null)
        {
            Log("race_bgm unresolved: " + (assets != null
                ? assets.LastBgmError ?? "no matching row"
                : "no asset layer"));
        }
        _first = _row != null ? assets.FindBgmPattern(_row.FirstPattern) : null;
        _second = _row != null ? assets.FindBgmPattern(_row.SecondPattern) : null;
        BuildSoundIndex();

        _summary.RowId = _row != null ? _row.Id : 0;
        _summary.FirstPatternId = _first != null ? _first.Id : 0;
        _summary.SecondPatternId = _second != null ? _second.Id : 0;
        _summary.FirstSegments = _first != null ? _first.SegmentCount : 0;
        _summary.SecondSegments = _second != null ? _second.SegmentCount : 0;
        _summary.TriggerTimeAgo = _first != null ? _first.TriggerTimeAgo : 0f;
        _summary.TriggerCue = _first != null ? _first.TriggerCue : null;
        _summary.SkipTriggerCue = _first != null ? _first.SkipTriggerCue : null;

        CountCues();
        _readyMutedReason = ReadyReason();
        _summary.MutedReason = _readyMutedReason;
        ResolveStageCues(assets, raceId);
        Log("audio " + Describe());
    }

    /// <summary>
    /// Sets the two race-clock anchors the scheduler needs: the Late-Race hand-off and the
    /// winner's finish. Both come from the trace, never from a distance ratio alone, so a race
    /// whose pace changes still hands over where the field actually reaches 2/3 of the course.
    /// </summary>
    public void SetRaceAnchors(float lastSpurtMs, float finishMs)
    {
        _lastSpurtMs = Mathf.Max(0f, lastSpurtMs);
        _finishMs = Mathf.Max(_lastSpurtMs, finishMs);
    }

    /// <summary>
    /// Starts the paddock cue (Phase 7C): `race_bgm.paddock_bgm_cue_name` while the paddock level
    /// is on screen. A row with an empty column stays silent with `"no_cue_column"`, and a cue the
    /// install lacks stays silent with its own reason; neither is replaced with other music.
    /// </summary>
    public void BeginPaddock()
    {
        BeginStage(Stage.Paddock, _row != null ? _row.PaddockCue : null,
            _row != null ? _row.PaddockSheet : null, "paddock_bgm_cue_name");
    }

    /// <summary>Starts the entry-table cue (Phase 7C): `race_bgm.entrytable_bgm_cue_name`.</summary>
    public void BeginEntry()
    {
        BeginStage(Stage.Entry, _row != null ? _row.EntryCue : null,
            _row != null ? _row.EntrySheet : null, "entrytable_bgm_cue_name");
    }

    /// <summary>
    /// Starts the start fanfare at the gate moment (Phase 7C): the race's own `race.ff_cue_name`,
    /// with the `real_ff_cue_name` variant used when that variant is installed. Phase 1A Q9
    /// resolved the column as the per-race opening sound but not its exact semantics, so a race
    /// whose cue is missing stays silent and reports it rather than substituting anything.
    /// </summary>
    public void BeginFanfare()
    {
        if (_fanfarePlayed) return;
        BeginStage(Stage.Fanfare, _summary.FanfareCue, _summary.FanfareSheet, "ff_cue_name",
            _summary.FanfareReason);
        _fanfarePlayed = true;
    }

    /// <summary>
    /// Ends the pre-race music without starting the race music: used when the staging ends and
    /// the clock has not started yet (a manual start mode waits there). The outgoing cue fades
    /// over the stage fade instead of cutting, so the fanfare never overlaps a later race cue.
    /// </summary>
    public void EndPreRace()
    {
        if (!IsPreRace) return;
        _stage = Stage.Idle;
        _cue = null;
        _cueMissing = false;
        _missingReason = null;
        _stageReason = null;
        // A pre-race hand-off queued behind the fade belongs to the moment that just ended.
        _generation++;
        _pendingEntry = null;
        FadeOutSources();
    }

    /// <summary>Starts the race music from <paramref name="posMs"/>; called by `race_start`.</summary>
    public void BeginRace(float posMs)
    {
        if (!_loaded) return;
        _stage = Stage.Race;
        _paused = false;
        _resultPlaying = false;
        _lastPosMs = posMs;
        _patternId = 0;
        _segmentIndex = -1;
        _firstLatched = false;
        _firstIndex = -1;
        _spurtIndex = -1;
        _spurtFired = false;
        _cue = null;
        _cueMissing = false;
        _missingReason = null;
        _stageReason = null;
        _generation++;
        _pendingEntry = null;
        Schedule(posMs, true);
        PlayActive();
    }

    /// <summary>
    /// Opens the course intro with the race's own start fanfare (Phase 6): `race.ff_cue_name`
    /// with its `real_` variant preferred when installed. The fanfare is a one-shot that owns the
    /// intro's whole length, so lengthening the flyover (Phase 7) lengthens the music with it
    /// instead of leaving three silent seconds before the gate.
    ///
    /// A race whose fanfare column is empty or uninstalled keeps the previous behaviour and plays
    /// the first pattern's first segment, which is the theme the game itself uses over the track
    /// introduction; it never invents music.
    /// </summary>
    public void BeginIntro()
    {
        if (!_loaded) return;
        _stage = Stage.Intro;
        _paused = false;
        _resultPlaying = false;
        _lastPosMs = 0f;
        _cue = null;
        _cueMissing = false;
        _missingReason = null;
        _stageReason = null;

        if (!string.IsNullOrEmpty(_summary.FanfareCue))
        {
            _fanfarePlayed = true;
            BeginStage(Stage.Fanfare, _summary.FanfareCue, _summary.FanfareSheet, "ff_cue_name",
                _summary.FanfareReason);
            return;
        }

        if (_first == null || _first.SegmentCount == 0)
        {
            _cueMissing = true;
            _missingReason = _readyMutedReason ?? "no_pattern";
            StopSources();
            return;
        }
        _patternId = _first.Id;
        _segmentIndex = 0;
        SwitchCue(_first.Cues[0], _first.Sheets[0], 0f, true, false);
    }

    /// <summary>
    /// Re-syncs the music after a seek. The Late-Race arrangement is latched, so seeking back
    /// before the hand-off re-arms it (the first pattern resumes) and seeking into the Late Race
    /// starts the matching arrangement once, at its authored offset.
    /// </summary>
    public void Seek(float posMs)
    {
        _lastPosMs = posMs;
        if (!_loaded || _stage == Stage.Idle) return;
        if (_stage == Stage.Intro) _stage = Stage.Race;
        if (_stage == Stage.ResultJingle || _stage == Stage.ResultList)
        {
            // A seek out of the result board is a replay: both latches drop so the arrangement for
            // the seek position is chosen again and the jingle can open once, on its own finish.
            _stage = Stage.Race;
            _resultPlaying = false;
            _jingleSecs = 0f;
            _spurtFired = false;
            _spurtIndex = -1;
            _firstLatched = false;
            _firstIndex = -1;
        }

        _generation++;
        _pendingEntry = null;
        if (posMs < _lastSpurtMs && _spurtFired)
        {
            _spurtFired = false;
            _spurtIndex = -1;
            // Back before the hand-off: the first-half arrangement covers the clock again, so it is
            // re-chosen once for the seek position instead of keeping the earlier length.
            _firstLatched = false;
            _firstIndex = -1;
        }
        Schedule(posMs, true);
        PlayActive();
    }

    /// <summary>Freezes/unfreezes the active music without moving the race clock.</summary>
    public void SetPaused(bool paused)
    {
        _paused = paused;
        if (_active == null) return;
        if (paused)
        {
            _active.Pause();
        }
        else if (_active.clip != null)
        {
            _active.UnPause();
        }
    }

    /// <summary>Mutes (stops) or restarts the music; the race clock is untouched.</summary>
    public void SetEnabled(bool enabled)
    {
        if (_enabled == enabled) return;
        _enabled = enabled;
        _generation++;
        if (!enabled)
        {
            StopSources();
            return;
        }

        if (_stage == Stage.ResultJingle || _stage == Stage.ResultList)
        {
            // Re-arming the result music clears the latch so the jingle can open again; the list
            // loop restarts directly when the jingle is already over.
            bool jingle = _stage == Stage.ResultJingle;
            _resultPlaying = false;
            if (jingle) PlayResult();
            else BeginResultList();
            return;
        }
        if (_stage == Stage.Intro)
        {
            _patternId = 0;
            _segmentIndex = -1;
            _cue = null;
            _cueMissing = false;
            _missingReason = null;
            BeginIntro();
            return;
        }
        if (IsPreRace)
        {
            RestartPreRace();
            return;
        }
        if (_stage != Stage.Race) return;

        // Unmuting mid-race restarts the arrangement the clock is currently in. The old path just
        // cleared the pattern and re-scheduled, which on a late-race unmute hit the `_spurtFired`
        // early return and left `_cue == null` for good: the permanent `no_pattern` mute.
        _cueMissing = false;
        _missingReason = null;
        if (ResumeRaceCue()) return;

        _patternId = 0;
        _segmentIndex = -1;
        _cue = null;
        Schedule(_lastPosMs, true);
        PlayActive();
    }

    /// <summary>
    /// Restarts the arrangement the race clock is inside after the music was muted. The Late-Race
    /// hand-off keeps its section, and the first half keeps its latched length; only the playback
    /// is restarted. Returns false when no arrangement has been chosen yet, so the caller falls
    /// back to the normal schedule.
    /// </summary>
    private bool ResumeRaceCue()
    {
        if (_spurtFired && _second != null && _spurtIndex >= 0
            && _spurtIndex < _second.SegmentCount)
        {
            _patternId = _second.Id;
            _segmentIndex = _spurtIndex;
            SwitchCue(_second.Cues[_spurtIndex], _second.Sheets[_spurtIndex], _lastPosMs, true,
                false);
            return true;
        }
        if (_firstLatched && _first != null && _firstIndex >= 0
            && _firstIndex < _first.SegmentCount)
        {
            _patternId = _first.Id;
            _segmentIndex = _firstIndex;
            SwitchCue(_first.Cues[_firstIndex], _first.Sheets[_firstIndex], _lastPosMs, true, true);
            return true;
        }
        return false;
    }

    /// <summary>Applies a new volume, clamped to 0..1.</summary>
    public void SetVolume(float volume)
    {
        _volume = Mathf.Clamp01(volume);
        if (_active != null) _active.volume = TargetVolume();
    }

    /// <summary>
    /// Starts the result music once the winner is decided: the cutin jingle plays **once**, then
    /// the result-list loop starts when that jingle actually ends. Re-entrant calls are ignored so
    /// a second finish report can never restart the jingle; falling back to the list cue directly
    /// when no cutin cue is playable.
    /// </summary>
    public void PlayResult()
    {
        if (!_loaded || _resultPlaying) return;
        _resultPlaying = true;
        _stage = Stage.ResultJingle;
        _resultElapsed = 0f;
        _jingleSecs = 0f;

        string cue;
        string sheet;
        if (FindResultCue(_row != null ? _row.ResultCutinCues : null,
                _row != null ? _row.ResultCutinSheets : null, out cue, out sheet))
        {
            if (!_enabled)
            {
                _cue = null;
                _cueMissing = true;
                _missingReason = "disabled";
                StopSources();
                return;
            }

            CueEntry entry = GetEntry(cue, sheet, false, out string reason);
            if (entry == null)
            {
                BeginResultList();
                return;
            }
            _jingleSecs = entry.LengthSecs;
            SwitchCue(cue, sheet, _lastPosMs, true, false);
            return;
        }
        BeginResultList();
    }

    /// <summary>Advances the scheduler, the cross-fade and the result hand-off.</summary>
    public void Tick(float deltaTime, float posMs, bool playing)
    {
        _lastPosMs = posMs;
        UpdateFade(deltaTime);

        if (_stage == Stage.Race)
        {
            if (playing && !_paused) Schedule(posMs, false);
        }
        else if (_stage == Stage.ResultJingle)
        {
            _resultElapsed += deltaTime;
            // The jingle is a one-shot: the list loop only starts after it has truly run out, so
            // the two cues never overlap and the jingle never repeats.
            float limit = _jingleSecs > 0f ? _jingleSecs : ResultJingleGraceSecs;
            if (_resultElapsed >= limit && !IsPlaying(_active))
            {
                BeginResultList();
            }
        }
    }

    /// <summary>Stops playback and releases every clip, stream and reader this session loaded.</summary>
    public void Close()
    {
        StopSources();
        if (_root != null)
        {
            UnityEngine.Object.Destroy(_root);
            _root = null;
        }
        _sourceA = null;
        _sourceB = null;

        foreach (CueEntry entry in _entries.Values)
        {
            entry.Dispose();
        }
        _entries.Clear();
        _failedCues.Clear();
        _awbs.Clear();
        _acbs.Clear();

        _row = null;
        _first = null;
        _second = null;
        _stage = Stage.Idle;
        _loaded = false;
        _paused = false;
        _patternId = 0;
        _segmentIndex = -1;
        _firstLatched = false;
        _firstIndex = -1;
        _cue = null;
        _cueMissing = false;
        _missingReason = null;
        _readyMutedReason = null;
        _switches = 0;
        _lastSwitchPosMs = 0f;
        _resultElapsed = 0f;
        _jingleSecs = 0f;
        _lastPosMs = 0f;
        _lastSpurtMs = 0f;
        _finishMs = 0f;
        _spurtFired = false;
        _spurtIndex = -1;
        _resultPlaying = false;
        _fanfarePlayed = false;

        _summary.RowId = 0;
        _summary.FirstPatternId = 0;
        _summary.SecondPatternId = 0;
        _summary.FirstSegments = 0;
        _summary.SecondSegments = 0;
        _summary.CuesAvailable = 0;
        _summary.CuesTotal = 0;
        _summary.TriggerTimeAgo = 0f;
        _summary.TriggerCue = null;
        _summary.SkipTriggerCue = null;
        _summary.MutedReason = null;
        _summary.PaddockCue = null;
        _summary.EntryCue = null;
        _summary.FanfareCue = null;
        _summary.FanfareSheet = null;
        _summary.FanfareReason = null;
        _stageReason = null;
        _pendingEntry = null;
        _pendingGeneration = 0;
        _generation++;
    }

    /// <summary>
    /// Resolves the Phase 7C pre-race cues once at load. The race row names
    /// `paddock_bgm_cue_name` / `entrytable_bgm_cue_name`; the opening cue comes from
    /// `race.ff_cue_name` with the `real_ff_cue_name` variant preferred only when that variant is
    /// installed, because Phase 1A Q9 measured the `real_` sheets as absent on this install.
    /// </summary>
    private void ResolveStageCues(UmaYuRaceAssets assets, int raceId)
    {
        _summary.PaddockCue = _row != null ? _row.PaddockCue : null;
        _summary.EntryCue = _row != null ? _row.EntryCue : null;
        _summary.FanfareCue = null;
        _summary.FanfareSheet = null;
        _summary.FanfareReason = null;

        UmaYuRaceAssets.RaceIntroRow intro = assets != null ? assets.FindIntroRow(raceId) : null;
        if (intro == null)
        {
            _summary.FanfareReason = "no_race_row";
            return;
        }
        if (string.IsNullOrEmpty(intro.FfCue) && string.IsNullOrEmpty(intro.RealFfCue))
        {
            _summary.FanfareReason = "no_cue_column";
            return;
        }

        string realSheet = !string.IsNullOrEmpty(intro.RealFfCuesheet)
            ? intro.RealFfCuesheet
            : intro.RealFfCue;
        if (!string.IsNullOrEmpty(realSheet) && HasAwbFile(realSheet))
        {
            _summary.FanfareCue = string.IsNullOrEmpty(intro.RealFfCue) ? realSheet : intro.RealFfCue;
            _summary.FanfareSheet = realSheet;
            return;
        }
        if (string.IsNullOrEmpty(intro.FfCue))
        {
            _summary.FanfareReason = "no_cue_column";
            return;
        }
        _summary.FanfareCue = intro.FfCue;
        _summary.FanfareSheet = string.IsNullOrEmpty(intro.FfCuesheet) ? intro.FfCue : intro.FfCuesheet;
        if (!HasAwbFile(_summary.FanfareSheet))
        {
            _summary.FanfareReason = "asset_missing";
        }
        else if (!string.IsNullOrEmpty(realSheet))
        {
            _summary.FanfareReason = "real_ff_cue_name is not installed; using ff_cue_name";
        }
    }

    /// <summary>
    /// Hands the music to one pre-race stage. An empty or unplayable cue makes that stage silent
    /// with the reason recorded: the game itself has rows with no pre-race cue, so substituting
    /// another track would be inventing music the race does not own.
    /// </summary>
    private void BeginStage(Stage stage, string cue, string sheet, string column,
        string unavailableReason = null)
    {
        if (!_loaded) return;
        _stage = stage;
        _paused = false;
        _stageReason = null;
        _generation++;
        _pendingEntry = null;

        if (string.IsNullOrEmpty(cue))
        {
            _stageReason = unavailableReason ?? "no_cue_column";
            _cue = null;
            _cueMissing = true;
            _missingReason = _stageReason;
            FadeOutSources();
            Log("audio " + stage.ToString().ToLowerInvariant() + " silent: " + _stageReason
                + " (" + column + ")");
            return;
        }

        _switches++;
        Log("audio switch pos_ms=" + _lastPosMs.ToString("F1") + " field=" + StageName
            + " cue=" + cue + " (" + column + ")");
        if (!_enabled)
        {
            StopSources();
            return;
        }

        CueEntry entry = GetEntry(cue, string.IsNullOrEmpty(sheet) ? cue : sheet, false,
            out string reason);
        if (entry == null)
        {
            _cue = null;
            _cueMissing = true;
            _missingReason = reason;
            _stageReason = reason;
            FadeOutSources();
            Log("audio pre-race cue unavailable: " + cue + " (" + reason + ")");
            return;
        }

        _cue = cue;
        _cueMissing = false;
        _missingReason = null;

        // Sequential hand-off, not a crossfade: the outgoing cue fades out completely before the
        // next one starts, so the pre-race sequence can never report two audible sources at once.
        if (IsPlaying(_sourceA) || IsPlaying(_sourceB))
        {
            _pendingEntry = entry;
            _pendingGeneration = _generation;
            FadeOutSources();
            return;
        }
        StartClip(entry, true, false);
    }

    /// <summary>
    /// Fades the audible source out and leaves no cue active. Used where a pre-race moment ends
    /// without a following cue the tables name, so the outgoing music is never cut mid-note.
    /// </summary>
    private void FadeOutSources()
    {
        if (_sourceA == null || _sourceB == null)
        {
            StopSources();
            return;
        }
        if (!IsPlaying(_sourceA) && !IsPlaying(_sourceB))
        {
            StopSources();
            return;
        }

        AudioSource outgoing = IsPlaying(_sourceA) ? _sourceA : _sourceB;
        AudioSource other = outgoing == _sourceA ? _sourceB : _sourceA;
        other.Stop();
        other.clip = null;

        _fadingOut = outgoing;
        _active = null;
        _fadeElapsed = 0f;
        _fadeDuration = StageFadeSecs;
        _fading = true;
    }

    /// <summary>Re-arms the pre-race cue after the music was muted and re-enabled.</summary>
    private void RestartPreRace()
    {
        Stage stage = _stage;
        _cue = null;
        _cueMissing = false;
        _missingReason = null;
        _stageReason = null;

        if (stage == Stage.Paddock)
        {
            BeginStage(stage, _row != null ? _row.PaddockCue : null,
                _row != null ? _row.PaddockSheet : null, "paddock_bgm_cue_name");
            return;
        }
        if (stage == Stage.Entry)
        {
            BeginStage(stage, _row != null ? _row.EntryCue : null,
                _row != null ? _row.EntrySheet : null, "entrytable_bgm_cue_name");
            return;
        }
        BeginStage(stage, _summary.FanfareCue, _summary.FanfareSheet, "ff_cue_name",
            _summary.FanfareReason);
    }

    private void BeginResultList()
    {
        _stage = Stage.ResultList;
        string cue;
        string sheet;
        if (!FindResultCue(_row != null ? _row.ResultListCues : null,
                _row != null ? _row.ResultListSheets : null, out cue, out sheet))
        {
            _cue = null;
            _cueMissing = true;
            _missingReason = "no_result_cue";
            StopSources();
            return;
        }
        SwitchCue(cue, sheet, _lastPosMs, false, true);
    }

    /// <summary>
    /// Follows the race clock with the pattern rules measured in Phase 6.
    ///
    /// The first pattern (`race_short` / `race_mid` / `race_full`) covers the race up to the
    /// Late-Race hand-off: its column with the smallest `bgm_time_N` that still covers the time
    /// left is chosen once and looped. The second pattern (`x_race_ls_01..NN`) covers the Late
    /// Race: the arrangement whose `bgm_time_N` first covers the time remaining to the finish is
    /// started **once**, un-looped, and latched. Nothing walks the authored columns one by one,
    /// which is what used to restart an arrangement every couple of seconds.
    /// </summary>
    private void Schedule(float posMs, bool immediate)
    {
        bool lateRace = _second != null && _second.SegmentCount > 0 && posMs >= _lastSpurtMs
            && _lastSpurtMs < _finishMs;

        if (lateRace)
        {
            if (_spurtFired) return;
            if (!StartLateRace(posMs, immediate))
            {
                StartFirstHalf(posMs, immediate);
            }
            return;
        }

        if (_spurtFired)
        {
            // A seek (or a clock walk-back) left the Late Race: the first pattern owns the music
            // again and the hand-off is re-armed by <see cref="Seek"/>.
            _spurtFired = false;
            _spurtIndex = -1;
        }
        StartFirstHalf(posMs, immediate);
    }

    /// <summary>
    /// Chooses and starts the first-pattern column that covers the time left before the Late
    /// Race. Its arrangements are lengths of the same theme, so the column is a length choice,
    /// not a movement: the smallest budget that still covers the remaining time is the one that
    /// ends closest to the hand-off.
    ///
    /// The budget is compared in **real** seconds, because that is what it measures: the measured
    /// clips are as long as their budget plus a few seconds of tail, independent of the display
    /// clock scale.
    /// </summary>
    private void StartFirstHalf(float posMs, bool immediate)
    {
        if (_first == null || _first.SegmentCount == 0)
        {
            _patternId = 0;
            _segmentIndex = -1;
            if (_cue != null || _active != null)
            {
                StopSources();
                _cue = null;
                _cueMissing = true;
                _missingReason = _readyMutedReason ?? "no_pattern";
            }
            return;
        }

        // The arrangement is a length choice and is latched: it is picked once for this race. Picking
        // it again as the clock ran down is what restarted the theme from 0:00 mid-race whenever the
        // remaining time fell below the next authored budget.
        if (_firstLatched) return;

        float remainingRealSecs = Mathf.Max(0f, (_lastSpurtMs - posMs) / 1000f);
        _firstLatched = true;
        _firstIndex = BudgetIndex(_first, remainingRealSecs, 0);
        _patternId = _first.Id;
        _segmentIndex = _firstIndex;
        SwitchCue(_first.Cues[_firstIndex], _first.Sheets[_firstIndex], posMs, immediate, true);
    }

    /// <summary>
    /// Picks the single Late-Race arrangement whose `bgm_time_N` first covers the time left to
    /// the finish, starts it un-looped and latches it. Returns false when the pattern holds no
    /// playable arrangement, so the caller keeps the first half playing.
    /// </summary>
    private bool StartLateRace(float posMs, bool immediate)
    {
        float remainingRealSecs = Mathf.Max(0f, (_finishMs - posMs) / 1000f);
        int index = BudgetIndex(_second, remainingRealSecs, -1);
        if (index < 0) return false;

        _patternId = _second.Id;
        _segmentIndex = index;
        _spurtIndex = index;
        _spurtFired = true;
        Log("audio late race pos_ms=" + posMs.ToString("F1") + " remaining_s="
            + remainingRealSecs.ToString("F1") + " section=" + (index + 1) + "/"
            + _second.SegmentCount + " cue=" + _second.Cues[index]);
        // One shot by construction: the arrangement already ends at the finish line, so letting
        // Unity loop it is exactly the repeat the log used to show.
        SwitchCue(_second.Cues[index], _second.Sheets[index], posMs, immediate, false);
        return true;
    }

    /// <summary>
    /// Index of the column whose `bgm_time_N` budget first covers <paramref name="seconds"/>.
    /// Columns are authored in increasing budget order; an open-ended column (`99`/`999`) counts
    /// as covering anything. Returns <paramref name="fallback"/> when the pattern is empty, and
    /// the last coverable column when every budget is too small.
    /// </summary>
    private static int BudgetIndex(UmaYuRaceAssets.RaceBgmPattern pattern, float seconds,
        int fallback)
    {
        if (pattern == null || pattern.SegmentCount == 0) return fallback;

        int lastCoverable = -1;
        for (int index = 0; index < pattern.SegmentCount; index++)
        {
            float budget = pattern.EndSecs[index];
            bool openEnded = budget >= OpenEndedBgmTime;
            if (openEnded) return index;
            lastCoverable = index;
            if (budget >= seconds) return index;
        }
        return lastCoverable;
    }

    private void SwitchCue(string cue, string sheet, float posMs, bool immediate, bool loop)
    {
        _cue = cue;
        _cueMissing = false;
        _missingReason = null;
        _switches++;
        _lastSwitchPosMs = posMs;
        Log("audio switch pos_ms=" + posMs.ToString("F1") + " game_s="
            + GameSeconds(posMs).ToString("F1") + " pattern=" + _patternId + " segment="
            + Segment + " cue=" + cue);

        if (!_enabled)
        {
            StopSources();
            return;
        }

        string reason;
        CueEntry entry = GetEntry(cue, sheet, loop, out reason);
        if (entry == null)
        {
            _cueMissing = true;
            _missingReason = reason;
            StopSources();
            Log("audio cue unavailable: " + cue + " (" + reason + ")");
            return;
        }
        StartClip(entry, immediate, loop);
    }

    /// <summary>
    /// Returns the decoded entry for `cue`, opening and caching it on first use. The caller passes
    /// the `loop` flag it will play with, because the looped variant of a self-looping HCA is a
    /// different clip (the authored loop region) and therefore a different decoder instance.
    /// </summary>
    private CueEntry GetEntry(string cue, string sheet, bool loop, out string reason)
    {
        reason = null;
        string key = loop ? cue + LoopKeySuffix : cue;
        if (_entries.TryGetValue(key, out CueEntry cached)) return cached;
        if (_failedCues.Contains(key))
        {
            reason = "asset_missing";
            return null;
        }

        string sheetKey = string.IsNullOrEmpty(sheet) ? cue : sheet;
        if (!_awbs.TryGetValue(sheetKey, out UmaDatabaseEntry awb))
        {
            return Fail(key, "awb_missing:" + sheetKey, out reason);
        }
        string awbPath = awb.Path;
        if (!File.Exists(awbPath))
        {
            return Fail(key, "asset_missing:" + sheetKey, out reason);
        }

        FileStream stream = null;
        AwbReader reader = null;
        CueEntry entry = null;
        try
        {
            stream = File.OpenRead(awbPath);
            reader = new AwbReader(stream);
            List<Wave> waves = reader.Waves;
            List<int> targets = ResolveWaveIds(waves, sheetKey, cue);
            if (targets.Count == 0)
            {
                reader.Dispose();
                stream.Dispose();
                return Fail(key, "cue_not_found:" + cue, out reason);
            }

            Wave wave = waves.FirstOrDefault(item => item.WaveId == targets[0]);
            if (wave.Length <= 0)
            {
                reader.Dispose();
                stream.Dispose();
                return Fail(key, "empty_wave:" + cue, out reason);
            }

            entry = new CueEntry
            {
                Cue = cue,
                Reader = reader,
                File = stream,
                Loop = loop
            };
            // One decoder per playback source: a shared instance corrupted its position whenever a
            // crossfade, an unmute restart or a replay had two sources reading it at once.
            for (int source = 0; source < entry.Streams.Length; source++)
            {
                entry.Streams[source] = new UmaWaveStream(reader, wave.WaveId);
            }
            MeasureLoop(entry, entry.Streams[0]);
            for (int source = 0; source < entry.Clips.Length; source++)
            {
                entry.Clips[source] = BuildClip(entry, entry.Streams[source], source);
                if (entry.Clips[source] == null)
                {
                    entry.Dispose();
                    return Fail(key, "decode_failed:" + cue, out reason);
                }
            }

            _entries[key] = entry;
            // Data-driven evidence in the log: the decoded length and whether the clip is the
            // whole wave, an authored loop, or a one-shot that ignores the loop chunk.
            string shape;
            if (!entry.SelfLoops)
            {
                shape = ", whole clip";
            }
            else if (entry.Loop)
            {
                shape = ", loop 0.." + entry.LengthSamples + " wrapping to "
                    + entry.LoopStartSamples;
            }
            else
            {
                shape = ", HCA loop chunk ignored (one-shot)";
            }
            Log("audio cue " + cue + " ready: " + entry.LengthSecs.ToString("F1") + " s" + shape);
            return entry;
        }
        catch (Exception ex)
        {
            if (entry != null)
            {
                entry.Dispose();
            }
            if (reader != null)
            {
                try { reader.Dispose(); } catch (Exception) { }
            }
            if (stream != null)
            {
                try { stream.Dispose(); } catch (Exception) { }
            }
            return Fail(key, "decode_error:" + ex.Message, out reason);
        }
    }

    /// <summary>
    /// Records the sample window the clip must cover. A looped cue whose HCA carries authored loop
    /// points covers `0 .. loop end` and wraps onto `loop start`, which is the authored seam; every
    /// other case covers the whole wave.
    /// </summary>
    private static void MeasureLoop(CueEntry entry, UmaWaveStream stream)
    {
        int samples = stream.Info.SampleCount;
        entry.SelfLoops = stream.Loop;

        int loopStart = 0;
        int end = samples;
        if (entry.Loop && stream.Loop && stream.LoopStartSample >= 0
            && stream.LoopEndSample > stream.LoopStartSample
            && stream.LoopEndSample <= samples)
        {
            loopStart = (int)stream.LoopStartSample;
            end = (int)stream.LoopEndSample;
        }

        int sampleRate = Mathf.Max(1, stream.WaveFormat.SampleRate);
        entry.LoopStartSamples = loopStart;
        entry.LengthSamples = Mathf.Max(1, end);
        entry.LengthSecs = (float)entry.LengthSamples / sampleRate;
    }

    /// <summary>
    /// Wraps one decoder instance in a streaming `AudioClip` covering `0 .. entry.LengthSamples`.
    /// When the cue loops with authored loop points, the position callback sends a wrap
    /// (`delivered >= length`) back to `LoopStartSamples`, so the first pass plays the intro once
    /// and every later pass continues at the authored seam. The reader always answers the whole
    /// buffer: a short read would leave the previous callback's samples in the tail, which is the
    /// click heard at the end of a one-shot.
    /// </summary>
    private static AudioClip BuildClip(CueEntry entry, UmaWaveStream stream, int slot)
    {
        if (entry.LengthSamples <= 0) return null;

        WaveFormat format = stream.WaveFormat;
        int channels = Mathf.Max(1, format.Channels);
        int bytesPerFrame = channels * Mathf.Max(1, format.BitsPerSample / 8);
        int sampleRate = Mathf.Max(1, format.SampleRate);

        // The decoder wraps only where the clip does: a one-shot never wraps, and a looped cue wraps
        // inside the authored region when the HCA carries loop points.
        stream.Loop = entry.Loop && entry.SelfLoops;
        stream.Position = 0L;
        entry.Delivered[slot] = 0L;

        ISampleProvider provider = stream.ToSampleProvider();
        return AudioClip.Create(entry.Cue, entry.LengthSamples, channels, sampleRate, true,
            data =>
            {
                int read = provider.Read(data, 0, data.Length);
                if (read < data.Length) Array.Clear(data, read, data.Length - read);
                entry.Delivered[slot] += read / channels;
            },
            position =>
            {
                int first = entry.Delivered[slot] >= entry.LengthSamples
                    ? entry.LoopStartSamples
                    : 0;
                stream.Position = (first + position) * bytesPerFrame;
            });
    }

    private CueEntry Fail(string key, string reason, out string reported)
    {
        reported = reason;
        _failedCues.Add(key);
        return null;
    }

    /// <summary>
    /// Finds the wave ids whose ACB cue name matches. A one-wave AWB is used directly, which is
    /// how the `_ls_NN` section files ship; a multi-wave AWB is resolved through its ACB.
    /// </summary>
    private List<int> ResolveWaveIds(List<Wave> waves, string sheetKey, string cue)
    {
        var result = new List<int>();
        if (waves == null || waves.Count == 0) return result;
        if (waves.Count == 1)
        {
            result.Add(waves[0].WaveId);
            return result;
        }
        if (!_acbs.TryGetValue(sheetKey, out UmaDatabaseEntry acb)) return result;

        string acbPath = acb.Path;
        if (!File.Exists(acbPath)) return result;

        try
        {
            using (FileStream stream = File.OpenRead(acbPath))
            {
                var loader = new AcbNameLoader(stream);
                foreach (Wave wave in waves)
                {
                    string names;
                    try
                    {
                        names = loader.LoadWaveName(wave.WaveId, -1, false);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (ContainsCue(names, cue)) result.Add(wave.WaveId);
                }
            }
        }
        catch (Exception)
        {
            result.Clear();
        }
        return result;
    }

    private static bool ContainsCue(string resolvedNames, string cue)
    {
        if (string.IsNullOrWhiteSpace(resolvedNames) || string.IsNullOrWhiteSpace(cue))
        {
            return false;
        }

        string[] names = resolvedNames.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in names)
        {
            string candidate = raw.Trim();
            if (candidate.EndsWith(" [pre]", StringComparison.OrdinalIgnoreCase))
            {
                candidate = candidate.Substring(0, candidate.Length - " [pre]".Length).TrimEnd();
            }
            if (string.Equals(candidate, cue, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Indexes the install's `.acb`/`.awb` entries by their leaf name.</summary>
    private void BuildSoundIndex()
    {
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbSounds == null) return;

        foreach (UmaDatabaseEntry entry in main.AbSounds)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Name)) continue;
            string name = entry.Name.Replace('\\', '/');
            string extension = Path.GetExtension(name);
            if (string.IsNullOrEmpty(extension)) continue;
            string leaf = Path.GetFileNameWithoutExtension(name);
            if (string.IsNullOrEmpty(leaf)) continue;

            if (extension.Equals(".awb", StringComparison.OrdinalIgnoreCase))
            {
                _awbs[leaf] = entry;
            }
            else if (extension.Equals(".acb", StringComparison.OrdinalIgnoreCase))
            {
                _acbs[leaf] = entry;
            }
        }
    }

    private void CountCues()
    {
        int total = 0;
        int available = 0;
        CountPattern(_first, ref total, ref available);
        CountPattern(_second, ref total, ref available);
        _summary.CuesTotal = total;
        _summary.CuesAvailable = available;
    }

    private void CountPattern(UmaYuRaceAssets.RaceBgmPattern pattern, ref int total,
        ref int available)
    {
        if (pattern == null) return;
        total += pattern.SegmentCount;
        for (int index = 0; index < pattern.SegmentCount; index++)
        {
            if (HasAwbFile(pattern.Sheets[index])) available++;
        }
    }

    /// <summary>True when the cuesheet's AWB is present in the install (no download is started).</summary>
    private bool HasAwbFile(string sheet)
    {
        if (string.IsNullOrEmpty(sheet)) return false;
        if (!_awbs.TryGetValue(sheet, out UmaDatabaseEntry entry)) return false;
        return File.Exists(entry.Path);
    }

    private string ReadyReason()
    {
        if (!_enabled) return "disabled";
        if (_row == null) return "no_row";
        if ((_first == null || _first.SegmentCount == 0)
            && (_second == null || _second.SegmentCount == 0))
        {
            return "no_pattern";
        }
        return null;
    }

    private bool FindResultCue(string[] cues, string[] sheets, out string cue, out string sheet)
    {
        cue = null;
        sheet = null;
        if (cues == null || sheets == null) return false;

        for (int index = 0; index < cues.Length; index++)
        {
            if (string.IsNullOrEmpty(cues[index])) continue;
            string candidate = string.IsNullOrEmpty(sheets[index]) ? cues[index] : sheets[index];
            if (!HasAwbFile(candidate)) continue;
            cue = cues[index];
            sheet = candidate;
            return true;
        }

        for (int index = 0; index < cues.Length; index++)
        {
            if (string.IsNullOrEmpty(cues[index])) continue;
            cue = cues[index];
            sheet = string.IsNullOrEmpty(sheets[index]) ? cues[index] : sheets[index];
            return true;
        }
        return false;
    }

    private void EnsureRoot()
    {
        if (_root != null) return;
        _root = new GameObject("UmaYuRaceAudio");
        GameObject parent = GameObject.Find("AudioManager/AudioControllerBgm");
        if (parent != null) _root.transform.SetParent(parent.transform, false);

        _sourceA = _root.AddComponent<AudioSource>();
        _sourceB = _root.AddComponent<AudioSource>();
        _sourceA.playOnAwake = false;
        _sourceA.loop = true;
        _sourceA.spatialBlend = 0f;
        _sourceB.playOnAwake = false;
        _sourceB.loop = true;
        _sourceB.spatialBlend = 0f;
    }

    /// <summary>
    /// Starts a cue on one of the two sources. Each source has its own decoder instance for the
    /// cue, so a crossfade, an unmute restart or a replay can never have two sources reading the
    /// same stream position.
    /// </summary>
    private void StartClip(CueEntry entry, bool immediate, bool loop)
    {
        EnsureRoot();
        if (immediate)
        {
            StopSources();
            _active = _sourceA;
            AttachClip(_active, entry, 0, loop);
            _active.volume = TargetVolume();
            if (!_paused) _active.Play();
            return;
        }

        bool nextIsA = _active != _sourceA;
        AudioSource next = nextIsA ? _sourceA : _sourceB;
        next.Stop();
        AttachClip(next, entry, nextIsA ? 0 : 1, loop);
        next.volume = 0f;
        if (!_paused) next.Play();

        _fadingOut = _active;
        _active = next;
        _fadeElapsed = 0f;
        _fadeDuration = CrossfadeSecs;
        _fading = _active != null;
    }

    /// <summary>
    /// Points a source at its own clip for <paramref name="entry"/> and rewinds that decoder
    /// **before** the clip is attached: assigning a streaming clip makes Unity pull the opening
    /// buffer at once, so a rewind afterwards played the first bars twice (the audible double
    /// start this phase fixes). `loop` is exact here — a one-shot never loops, including an HCA
    /// that carries its own loop points.
    /// </summary>
    private static void AttachClip(AudioSource source, CueEntry entry, int index, bool loop)
    {
        UmaWaveStream stream = entry.Streams[index];
        WaveFormat format = stream.WaveFormat;
        int bytesPerFrame = Mathf.Max(1, format.Channels) * Mathf.Max(1, format.BitsPerSample / 8);

        source.clip = null;
        source.loop = loop;
        source.mute = false;
        // Rewind the decoder and its delivered counter before the clip is attached: assigning a
        // streaming clip makes Unity pull the opening buffer at once, so rewinding afterwards
        // played the first bars twice.
        stream.Position = 0L;
        entry.Delivered[index] = 0L;
        source.clip = entry.Clips[index];
        source.time = 0f;
    }

    private void PlayActive()
    {
        if (_paused || !_enabled || _active == null || _active.clip == null) return;
        if (!_active.isPlaying) _active.Play();
        _active.volume = TargetVolume();
    }

    private void UpdateFade(float deltaTime)
    {
        if (!_fading) return;
        _fadeElapsed += deltaTime;
        float progress = _fadeDuration <= 0f
            ? 1f
            : Mathf.Clamp01(_fadeElapsed / _fadeDuration);
        float target = TargetVolume();
        if (_active != null) _active.volume = target * progress;
        if (_fadingOut != null) _fadingOut.volume = target * (1f - progress);

        if (progress < 1f) return;
        if (_fadingOut != null)
        {
            _fadingOut.Stop();
            _fadingOut.clip = null;
        }
        _fadingOut = null;
        _fading = false;

        // A pre-race hand-off waits for the outgoing cue to finish fading, so the sequence is
        // strictly one cue at a time; the pending cue starts here, unless the session moved to
        // another stage while the fade ran (the generation counter drops that stale hand-off).
        if (_pendingEntry != null)
        {
            CueEntry entry = _pendingEntry;
            _pendingEntry = null;
            if (_pendingGeneration == _generation) StartClip(entry, true, false);
        }
    }

    private void StopSources()
    {
        if (_sourceA != null)
        {
            _sourceA.Stop();
            _sourceA.clip = null;
        }
        if (_sourceB != null)
        {
            _sourceB.Stop();
            _sourceB.clip = null;
        }
        _active = null;
        _fadingOut = null;
        _fading = false;
        _pendingEntry = null;
        _pendingGeneration = 0;
    }

    private static bool IsPlaying(AudioSource source)
    {
        return source != null && source.isPlaying;
    }

    private float TargetVolume()
    {
        return _enabled ? _volume : 0f;
    }

    /// <summary>
    /// Writes a race audio line to the bridge log, which release builds keep (Unity's own Debug
    /// log is disabled by <see cref="ReleaseLogGate"/>). Falls back to Debug.Log when the player
    /// runs without the IPC server.
    /// </summary>
    private static void Log(string message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log("[race] " + message);
        else Debug.Log("[race] " + message);
    }

    private float GameSeconds(float simulatorMs)
    {
        return Mathf.Max(0f, simulatorMs / 1000f * _clockScale);
    }
}
