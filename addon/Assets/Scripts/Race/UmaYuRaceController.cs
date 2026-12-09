using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Race 3D session on the Unity side: validates the `race_*` commands, stores the streamed traces, runs the race clock and answers
/// with `evt:race_ready`, `evt:race_trace_ack`, `evt:race_state` and `evt:race_progress`.
/// Phase 3B adds the course environment (see <see cref="UmaYuRaceSceneBuilder"/>); Phase 4A adds
/// the gate field (see <see cref="UmaYuRaceField"/>); Phase 5A closes the playback contract:
/// traces are only accepted in the ready phase, a seek re-poses the field before it reports,
/// and the race clock is the single source of position. Phase 5B owns the finish: the final order
/// comes from the trace finish times (ties by the simulator's order), the field trots out into
/// the overrun area, and the 2D result board (<see cref="UmaYuRaceResult"/>) shows the
/// classification. The camera director and audio attach in later phases. The controller never
/// simulates physics, it only plays back the trace Rust computed.
/// </summary>
public class UmaYuRaceController : MonoBehaviour
{
    /// <summary>Wire version this build speaks (`race_ready.protocol`).</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Cadence of `evt:race_state` while the clock runs, matching the live state event.</summary>
    private const float StateEventInterval = 0.25f;

    /// <summary>Provisional pace for `duration_est_secs` until a trace replaces it (~16 m/s).</summary>
    private const float ProvisionalPaceMps = 16f;

    /// <summary>Longest wait for the viewer's shader bundle before the scene builds anyway.</summary>
    private const float ShaderWaitTimeoutSecs = 10f;

    /// <summary>
    /// Course fraction at which the Late Race opens. Phase 6 measured the authored last-spurt
    /// patterns as one arrangement per remaining-time budget starting from a 2/3-distance
    /// hand-off, which is also the point where the reference race switches to its climax cue.
    /// </summary>
    private const float LateRaceFraction = 2f / 3f;

    /// <summary>
    /// Length of the post-finish celebration window: the winner overrun shot plays unblocked for
    /// this long before the 2D result board takes the screen. It is a wall clock, not race time,
    /// because the race clock is frozen at the line by then.
    /// </summary>
    private const float CelebrationSeconds = 4f;

    private const string DefaultStaging = "entry";
    private const string DefaultIntro = "camera";

    private enum RacePhase
    {
        Idle,
        Loading,
        Ready,
        Playing,
        Paused,
        Finished,
        Closed
    }
    /// <summary>Per-uma appearance identity; stats stay in Rust because it owns the simulation.</summary>
    private sealed class UmaLoad
    {
        public int Slot;
        public int CharaId;
        public int DressId;
        public int HeadId;
        public string Name;
        public int Strategy;
        public bool IsPlayer;
    }

    /// <summary>Race conditions as `race_load.conditions` sends them (1-based codes).</summary>
    private struct RaceConditions
    {
        public int Ground;
        public int Weather;
        public int Season;
        public int Time;
    }

    private sealed class RaceLoad
    {
        public string SessionId;
        public int CourseId;
        public int TrackId;
        public int Distance;
        public int Surface;
        public string Staging;
        public string Intro;
        public bool AudioEnabled;
        public float AudioVolume;
        public float ClockScale;
        public int RaceId;
        public int RaceGrade;
        public bool DebugTrack;
        public UmaYuRaceTrack.Layout Layout;
        public UmaLoad[] Umas;
        /// <summary>Human-readable course name from `race_load.course_name`, or null.</summary>
        public string CourseName;
        /// <summary>Track name from `race_load.track_name`, or null.</summary>
        public string TrackName;
        /// <summary>Authored race name from `race_load.race.name`, or null.</summary>
        public string RaceName;
        /// <summary>`race_load.skill_names`: display name per skill id the session named.</summary>
        public Dictionary<int, string> SkillNames;
        /// <summary>The session's conditions, kept for the title card and the result header.</summary>
        public RaceConditions Conditions;
    }

    private struct RaceError
    {
        public string Code;
        public string Message;
    }

    public static UmaYuRaceController Instance { get; private set; }

    private RacePhase _phase = RacePhase.Idle;
    private RaceLoad _load;
    private string _sessionId;
    private readonly HashSet<string> _usedSessionIds = new HashSet<string>();
    private UmaYuRaceTrace[] _slots;
    private int[] _rankOrder;
    private int[] _sortScratch;
    private int _loadedSlots;
    private float _dtMs;
    private float _durationMs;
    private float _posMs;
    private float _rate = 1f;
    private float _stateTimer;
    private bool _finished;
    /// <summary>Wall-clock seconds since <see cref="MarkFinished"/>, for the overrun and celebration.</summary>
    private float _postFinishSecs;
    private bool _resultVisible;
    /// <summary>True once the celebration window handed over to the board, so it opens only once.</summary>
    private bool _resultShown;
    private string _cameraMode = "auto";
    private string _lastStaleSession;
    private readonly UmaYuRaceSceneBuilder _scene = new UmaYuRaceSceneBuilder();
    private readonly UmaYuRaceField _field = new UmaYuRaceField();
    private readonly UmaYuRaceCamera _camera = new UmaYuRaceCamera();
    private readonly UmaYuRaceResult _result = new UmaYuRaceResult();
    private readonly UmaYuRaceHud _hud = new UmaYuRaceHud();
    private readonly UmaYuRaceAudio _audio = new UmaYuRaceAudio();
    private readonly UmaYuRaceStaging _staging = new UmaYuRaceStaging();
    private readonly UmaYuRaceIntro _intro = new UmaYuRaceIntro();

    /// <summary>Global toon-outline scale written by <see cref="UmaViewerGlobalShader"/>.</summary>
    private static readonly int OutlineFovId = Shader.PropertyToID("_GlobalCameraFov");
    private UmaYuRaceResult.Row[] _resultRows;
    /// <summary>Scratch buffer of one sampled course metre per slot, reused by the HUD each frame.</summary>
    private float[] _hudPositions;
    private string _reportedAudioCue;
    private string _reportedCameraShot;
    private string _preRaceMoment;

    /// <summary>True once the race environment is in the scene and can be captured.</summary>
    public bool HasVisibleScene => _scene.HasScene;

    /// <summary>Creates (once) and returns the race controller on the IPC host object.</summary>
    public static UmaYuRaceController Ensure(GameObject host)
    {
        if (Instance != null) return Instance;
        var existing = host.GetComponent<UmaYuRaceController>();
        if (existing != null)
        {
            Instance = existing;
            return existing;
        }
        return host.AddComponent<UmaYuRaceController>();
    }

    private void Awake()
    {
        Instance = this;
        // Hiding or restoring the board by hand is a state change like any other, so it is reported
        // on the event the client already reads instead of only on the next command.
        _result.Toggled = () => SendState();
    }

    private void OnDestroy()
    {
        _field.Close();
        _camera.Close();
        _staging.Close();
        _intro.Close();
        _scene.Close();
        _result.Close();
        _hud.Close();
        _audio.Close();
        if (Instance == this) Instance = null;
    }

    private void Update()
    {
        if (_scene.HasScene) _scene.UpdateFrame();

        // Phase 7D sequence: entry board -> course intro -> gate beat. Each stage owns the screen in
        // turn; the intro is only started once the board has cleared, so the roster and the flyover
        // never share a frame. Both run inside the `ready` phase because the contract only accepts
        // traces there and enumerates the `phase` values, so the report rides `intro_detail` and
        // `staging_detail` instead of a new phase.
        if (_staging.ConsumeBoardFinished())
        {
            if (_intro.IsPrepared)
            {
                // The board has cleared, so the fanfare takes over from the roster cue here: the
                // intro's own shot is what the fanfare scores.
                _intro.Begin();
                _audio.BeginIntro();
            }
            else
            {
                _staging.SkipIntro();
            }
            SendState();
        }

        if (_intro.IsActive)
        {
            _intro.Tick(Time.unscaledDeltaTime);
            if (_intro.ConsumeFinished()) BeginGateBeatAfterIntro();
        }

        // Phase 7A: the pre-race moment runs on its own wall clock while the session is ready, so
        // streamed traces never skip it. It reports its own completion once, and the board's, the
        // intro's and the gate beat's clocks share the same 250 ms state cadence, so a viewer sees
        // one continuous pre-race event stream.
        if (_staging.IsActive)
        {
            _staging.Tick(Time.unscaledDeltaTime);
            if (_staging.ConsumeFinished()) SendState();
        }

        // Phase 7C: the pre-race music follows the board's own moment, so paddock -> entry ->
        // fanfare is driven by the staging clock rather than by a second timer. A phase change is
        // applied once per transition; the audio layer fades the outgoing cue so no two cues
        // overlap.
        SyncPreRaceAudio();

        if ((_intro.IsActive || _staging.IsActive)
            && _phase != RacePhase.Playing && _phase != RacePhase.Paused)
        {
            _stateTimer += Time.unscaledDeltaTime;
            if (_stateTimer >= StateEventInterval)
            {
                _stateTimer = 0f;
                SendState();
            }
        }

        PoseField();

        // Phase 9: the broadcast HUD reads the same traces the field was just posed from, so its
        // markers, rank and skill popups cannot disagree with the rendered field.
        UpdateHud();

        // The celebration window is reported on the same 250 ms cadence as a running race, so a
        // client can observe `celebrating`/`result_visible` and the overrun clock while it lasts.
        // The finish keeps that cadence after the board opens too: the field is still running its
        // post-race ceremony behind it, and `field.min_finish_gap_m`/`finish_looping` are what prove
        // the parade stays spread instead of piling onto one point.
        if (_phase == RacePhase.Playing || _phase == RacePhase.Paused
            || _phase == RacePhase.Finished)
        {
            _stateTimer += Time.unscaledDeltaTime;
            if (_stateTimer >= StateEventInterval)
            {
                _stateTimer = 0f;
                SendState();
            }
        }

        if (_phase == RacePhase.Playing)
        {
            _posMs += Time.unscaledDeltaTime * 1000f * _rate;
            if (_posMs >= _durationMs)
            {
                _posMs = _durationMs;
                MarkFinished();
            }
            else if (AllPastFinishLine())
            {
                MarkFinished();
            }
        }

        // Phase 8: the finish keeps its own wall clock. The race clock froze at the line, so the
        // overrun trot, the winner celebration and the length of the celebration window all run on
        // this timer; the board opens when it runs out, or at once when there is no window left.
        if (_phase == RacePhase.Finished)
        {
            _postFinishSecs += Time.unscaledDeltaTime;
            if (!_resultShown && _postFinishSecs >= CelebrationSeconds) ShowResult();
        }

        // The music follows the clock after it moved; it also keeps fading and advancing the
        // result jingle while the clock is paused or finished.
        _audio.Tick(Time.unscaledDeltaTime, _posMs, _phase == RacePhase.Playing);

        // The result cue changes once (jingle -> list) after the finish, outside the 250 ms
        // playing cadence, so that transition gets its own state event. The camera's post-finish
        // shot change (finish-line -> winner orbit) is reported the same way.
        if (_phase == RacePhase.Finished
            && (_audio.CurrentCue != _reportedAudioCue
                || _camera.Shot != _reportedCameraShot))
        {
            SendState();
        }
    }

    /// <summary>
    /// Slot indices of the session's player umas (`race_load.umas[].is_player`), used by the
    /// broadcast director to keep the player's runner framed. Empty when the session names none.
    /// </summary>
    private int[] FocusSlots()
    {
        if (_load == null || _load.Umas == null) return new int[0];
        int count = 0;
        for (int index = 0; index < _load.Umas.Length; index++)
        {
            if (_load.Umas[index] != null && _load.Umas[index].IsPlayer) count++;
        }
        if (count == 0) return new int[0];
        var slots = new int[count];
        int cursor = 0;
        for (int index = 0; index < _load.Umas.Length; index++)
        {
            if (_load.Umas[index] == null || !_load.Umas[index].IsPlayer) continue;
            slots[cursor++] = _load.Umas[index].Slot;
        }
        return slots;
    }

    /// <summary>
    /// Poses the whole field for the current race clock. `Update` calls it every frame so the
    /// gate hold, a seek, a pause and the finish all show the clock's true position, and the
    /// seek/start handlers call it before emitting `evt:race_state`, so the reported pose error
    /// belongs to the position that event carries. `started` stays false while the field waits on
    /// the gate; `animate` is false only while the clock is paused, so the gate idle and the
    /// finish trot keep playing during the ready and finished phases.
    /// </summary>
    private void PoseField()
    {
        if (_slots == null || _load == null) return;
        bool started = _posMs > 0f || _phase == RacePhase.Playing || _phase == RacePhase.Paused
            || _phase == RacePhase.Finished;
        bool animate = _phase == RacePhase.Loading || _phase == RacePhase.Ready
            || _phase == RacePhase.Playing || _phase == RacePhase.Finished;
        _field.ApplyTime(_posMs, started, animate, _scene.Camera, _postFinishSecs,
            Time.unscaledDeltaTime);

        // The authored gate doors follow the clock itself: they snap open once the field leaves the
        // gate and swing shut again the moment the clock returns to zero, so a replay starts from a
        // closed gate instead of an already-open one.
        if (_scene.HasScene) _scene.Track.SetGateOpen(_posMs > 0f);

        // Phase 7D: the intro owns the camera while it plays, so the race camera director does not
        // fight the authored shot. Phase 7A's paddock level frames its own prop; every other level
        // leaves the gate and the run to the camera director, which frames the lined-up field during
        // the gate beat.
        if (_intro.ControlsCamera)
        {
            _intro.PoseCamera();
            return;
        }
        if (_staging.ControlsCamera)
        {
            _staging.PoseCamera();
            return;
        }
        _camera.Tick(Time.unscaledDeltaTime, _posMs, started, _phase == RacePhase.Finished,
            _postFinishSecs);
    }

    /// <summary>
    /// Hands the screen from the Phase 7D intro to the gate beat: the lined-up field is held for a
    /// beat on the gate shot before the release. Called once, when the intro's shot ends on its own.
    /// </summary>
    private void BeginGateBeatAfterIntro()
    {
        _staging.BeginGateBeat();
        SendState();
    }

    /// <summary>
    /// Maps the board's moment to the pre-race cue: the paddock cue while the paddock is on screen,
    /// the entry cue while the entry board is, and the start fanfare once the countdown enters its
    /// lead window. Each transition is applied once and emits one `race_state`, which is the
    /// cue-transition log: every entry names the moment and the audible cue with its timestamp.
    ///
    /// The course intro owns the music while it plays (Phase 6 opens it on the race's own fanfare)
    /// and the board is not on screen then, so the board's moment is not mapped at all until the
    /// intro hands over; otherwise a hidden board would cut the fanfare off mid-phrase.
    /// </summary>
    private void SyncPreRaceAudio()
    {
        if (_phase != RacePhase.Ready || _intro.IsActive || _intro.IsPrepared)
        {
            _preRaceMoment = null;
            return;
        }

        // The fanfare opens FanfareLeadSeconds before the board clears, inside the entry/paddock
        // moment, for a session whose intro will not score it.
        string moment = _staging.IsActive ? _staging.MomentName : null;
        if (_staging.IsFanfareDue) moment = UmaYuRaceStaging.MomentFanfare;
        if (string.Equals(moment, _preRaceMoment, StringComparison.Ordinal)) return;
        _preRaceMoment = moment;

        if (moment == UmaYuRaceStaging.MomentFanfare)
        {
            _audio.BeginFanfare();
        }
        else if (moment == UmaYuRaceStaging.MomentPaddock)
        {
            _audio.BeginPaddock();
        }
        else if (moment == UmaYuRaceStaging.MomentEntry)
        {
            _audio.BeginEntry();
        }
        else if (_audio.IsPreRace)
        {
            _audio.EndPreRace();
        }
        SendState();
    }

    /// <summary>Dispatches one `race_*` command forwarded by <see cref="UmaYuIpcServer"/>.</summary>
    public void HandleCommand(JObject message, int? requestId)
    {
        string cmd = message.Value<string>("cmd");
        RaceError? error;
        switch (cmd)
        {
            case "race_load":
                error = HandleLoad(message);
                break;
            case "race_trace":
                error = HandleTrace(message);
                break;
            case "race_start":
                error = HandleStart(message);
                break;
            case "race_pause":
                error = HandlePause(message);
                break;
            case "race_resume":
                error = HandleResume(message);
                break;
            case "race_seek":
                error = HandleSeek(message);
                break;
            case "race_speed":
                error = HandleSpeed(message);
                break;
            case "race_audio":
                error = HandleAudio(message);
                break;
            case "race_camera":
                error = HandleCamera(message);
                break;
            case "race_hud":
                error = HandleHud(message);
                break;
            case "race_ui":
                error = HandleUi(message);
                break;
            case "race_close":
                error = HandleClose(message);
                break;
            default:
                error = Bad("unknown race command " + cmd);
                break;
        }

        if (error.HasValue && UmaYuIpcServer.Instance != null)
        {
            UmaYuIpcServer.Instance.ReportRaceError(requestId, error.Value.Code, error.Value.Message);
        }
    }

    /// <summary>Drops the session without emitting events; used by `quit` and window teardown.</summary>
    public void CloseForQuit()
    {
        if (_phase == RacePhase.Idle) return;
        _field.Close();
        _camera.Close();
        _staging.Close();
        _intro.Close();
        _scene.Close();
        _result.Close();
        _hud.Close();
        _audio.Close();
        _resultRows = null;
        _phase = RacePhase.Closed;
        _slots = null;
        _load = null;
        _sessionId = null;
        _finished = false;
    }

    private RaceError? HandleLoad(JObject message)
    {
        RacePhase previous = _phase;
        _phase = RacePhase.Loading;
        RaceError? error = ValidateAndApplyLoad(message);
        if (error.HasValue)
        {
            _phase = previous;
            return error;
        }
        return null;
    }

    private RaceError? ValidateAndApplyLoad(JObject message)
    {
        JToken protocolToken = message["protocol"];
        if (protocolToken != null && protocolToken.Type != JTokenType.Null)
        {
            if (protocolToken.Type != JTokenType.Integer
                || protocolToken.Value<long>() != ProtocolVersion)
            {
                return new RaceError
                {
                    Code = "unsupported_protocol",
                    Message = "protocol " + protocolToken + " not supported"
                };
            }
        }

        string sessionId = message.Value<string>("session_id");
        if (!IsValidSessionId(sessionId)) return Bad("bad session_id");
        if (_usedSessionIds.Contains(sessionId)) return Bad("session_id already used");

        RaceError? error;
        if (!TryInt(message, "course_id", 10101, 11504, out int courseId, out error)) return error;
        if (!TryInt(message, "track_id", 1, 999999, out int trackId, out error)) return error;
        if (!TryInt(message, "distance", 1000, 3600, out int distance, out error)) return error;
        if (!TryInt(message, "surface", 1, 2, out int surface, out error)) return error;

        JToken conditionsToken = message["conditions"];
        if (conditionsToken == null || !(conditionsToken is JObject conditions))
        {
            return Bad("bad conditions");
        }
        if (!TryInt(conditions, "ground", 1, 4, out int ground, out error)) return error;
        if (!TryInt(conditions, "weather", 1, 4, out int weather, out error)) return error;
        if (!TryInt(conditions, "season", 1, 4, out int season, out error)) return error;
        if (!TryInt(conditions, "time", 2, 4, out int time, out error)) return error;

        if (!TryOptionalNumber(message, "clock_scale", 1.0, 2.0, 1.18,
                out double clockScale, out error)) return error;

        string[] stagingValues = { "paddock", "entry", "gate" };
        string[] introValues = { "camera", "movie", "off" };
        if (!TryOptionalEnum(message, "staging", stagingValues, DefaultStaging,
                out string staging, out error)) return error;
        if (!TryOptionalEnum(message, "intro", introValues, DefaultIntro,
                out string intro, out error)) return error;

        bool audioEnabled = true;
        float audioVolume = 0.8f;
        JToken audioToken = message["audio"];
        if (audioToken != null && audioToken.Type != JTokenType.Null)
        {
            if (!(audioToken is JObject audio)) return Bad("bad audio");
            if (!TryOptionalBool(audio, "enabled", true, out audioEnabled, out error)) return error;
            if (!TryOptionalNumber(audio, "volume", 0.0, 1.0, 0.8,
                    out double volume, out error)) return error;
            audioVolume = (float)volume;
        }

        if (!TryNumber(message, "seed", double.MinValue, double.MaxValue,
                out _, out error)) return error;

        JToken raceToken = message["race"];
        int raceId = 0;
        int raceGrade = 0;
        string raceName = null;
        if (raceToken != null && raceToken.Type != JTokenType.Null)
        {
            if (!(raceToken is JObject race)) return Bad("bad race");
            if (!TryOptionalInt(race, "id", 1, int.MaxValue, 0, out raceId, out error)) return error;
            if (!TryOptionalInt(race, "instance_id", 1, int.MaxValue, 0,
                    out _, out error)) return error;
            if (!TryOptionalInt(race, "grade", -1, 999, 0,
                    out raceGrade, out error)) return error;
            if (!TryOptionalInt(race, "group", 0, int.MaxValue, 0, out _, out error)) return error;
            if (!TryOptionalDisplayString(race, "name", 96, out raceName, out error)) return error;
        }

        // Additive display metadata (contract §5.1 D22): the Rust side resolves these from its own
        // knowledge base, so the intro title card and the result header never name a course by id.
        if (!TryOptionalDisplayString(message, "course_name", 96, out string courseName, out error))
        {
            return error;
        }
        if (!TryOptionalDisplayString(message, "track_name", 96, out string trackName, out error))
        {
            return error;
        }
        if (!TrySkillNames(message, out Dictionary<int, string> skillNames, out error)) return error;

        if (!TryLayout(message, distance, out UmaYuRaceTrack.Layout layout, out error)) return error;

        if (!TryOptionalBool(message, "debug_track", false, out bool debugTrack, out error))
        {
            return error;
        }

        string uiLang = null;
        string uiTheme = null;
        string uiAccent = null;
        bool hasUi = false;
        JToken uiToken = message["ui"];
        if (uiToken != null && uiToken.Type != JTokenType.Null)
        {
            if (!(uiToken is JObject uiObj)) return Bad("bad ui");
            if (!TryOptionalUiString(uiObj, "lang", out uiLang, out error)) return error;
            if (!TryOptionalUiString(uiObj, "theme", out uiTheme, out error)) return error;
            if (!TryOptionalUiString(uiObj, "accent", out uiAccent, out error)) return error;
            hasUi = true;
        }

        JToken countToken = message["uma_count"];
        if (countToken == null || countToken.Type != JTokenType.Integer)
        {
            return Error("uma_count_mismatch", "uma_count is required");
        }
        long rawCount = countToken.Value<long>();
        if (rawCount < 2 || rawCount > 18)
        {
            return Error("uma_count_mismatch", "uma_count must be 2..18");
        }
        int umaCount = (int)rawCount;

        JToken umasToken = message["umas"];
        if (!(umasToken is JArray umasArray) || umasArray.Count != umaCount)
        {
            return Error("uma_count_mismatch", "uma_count does not match umas");
        }

        var umas = new UmaLoad[umaCount];
        var slotsSeen = new bool[umaCount];
        for (int index = 0; index < umaCount; index++)
        {
            if (!(umasArray[index] is JObject uma)) return Bad("bad umas[" + index + "]");

            if (!TryInt(uma, "slot", 0, umaCount - 1, out int slot, out error)) return error;
            if (slotsSeen[slot]) return Bad("duplicate slot " + slot);
            slotsSeen[slot] = true;

            if (!TryInt(uma, "chara_id", 1, int.MaxValue, out int charaId, out error)) return error;
            if (!TryInt(uma, "dress_id", 1, int.MaxValue, out int dressId, out error)) return error;
            if (!TryOptionalInt(uma, "head_id", 0, int.MaxValue, 0,
                    out int headId, out error)) return error;

            string name = null;
            JToken nameToken = uma["name"];
            if (nameToken != null && nameToken.Type != JTokenType.Null)
            {
                if (nameToken.Type != JTokenType.String) return Bad("bad name");
                name = nameToken.Value<string>();
                if (name.Length > 64) return Bad("bad name");
            }

            if (!TryInt(uma, "strategy", 1, 5, out int strategy, out error)) return error;
            if (!TryBool(uma, "is_player", out bool isPlayer, out error)) return error;
            if (!TryNumber(uma, "speed", 1.0, 2000.0, out _, out error)) return error;
            if (!TryNumber(uma, "stamina", 1.0, 2000.0, out _, out error)) return error;
            if (!TryNumber(uma, "power", 1.0, 2000.0, out _, out error)) return error;
            if (!TryNumber(uma, "guts", 1.0, 2000.0, out _, out error)) return error;
            if (!TryNumber(uma, "wisdom", 1.0, 2000.0, out _, out error)) return error;
            if (!TryInt(uma, "distance_apt", 0, 7, out _, out error)) return error;
            if (!TryInt(uma, "surface_apt", 0, 7, out _, out error)) return error;
            if (!TryInt(uma, "strategy_apt", 0, 7, out _, out error)) return error;
            if (!TryOptionalInt(uma, "mood", -2, 2, 2, out _, out error)) return error;

            umas[slot] = new UmaLoad
            {
                Slot = slot,
                CharaId = charaId,
                DressId = dressId,
                HeadId = headId,
                Name = name,
                Strategy = strategy,
                IsPlayer = isPlayer
            };
        }

        // Every accepted load replaces the field; the old characters and their bundles go now.
        _field.Close();
        _camera.Close();
        _staging.Close();
        _intro.Close();
        _result.Close();
        _hud.Close();
        _resultRows = null;
        _audio.Close();
        UmaYuRaceUiTheme.ResetToDefaults();
        if (hasUi) UmaYuRaceUiTheme.Apply(uiLang, uiTheme, uiAccent);
        _load = new RaceLoad
        {
            SessionId = sessionId,
            CourseId = courseId,
            TrackId = trackId,
            Distance = distance,
            Surface = surface,
            Staging = staging,
            Intro = intro,
            AudioEnabled = audioEnabled,
            AudioVolume = audioVolume,
            ClockScale = (float)clockScale,
            RaceId = raceId,
            RaceGrade = raceGrade,
            DebugTrack = debugTrack,
            Layout = layout,
            Umas = umas,
            CourseName = courseName,
            TrackName = trackName,
            RaceName = raceName,
            SkillNames = skillNames,
            Conditions = new RaceConditions
            {
                Ground = ground,
                Weather = weather,
                Season = season,
                Time = time
            }
        };
        _sessionId = sessionId;
        _usedSessionIds.Add(sessionId);
        _slots = new UmaYuRaceTrace[umaCount];
        _rankOrder = new int[umaCount];
        _sortScratch = new int[umaCount];
        _loadedSlots = 0;
        _dtMs = 0f;
        _durationMs = 0f;
        _posMs = 0f;
        _rate = 1f;
        _finished = false;
        _cameraMode = "auto";
        _stateTimer = 0f;
        _lastStaleSession = null;
        _reportedAudioCue = null;
        _reportedCameraShot = null;
        _preRaceMoment = null;
        _phase = RacePhase.Loading;

        // The environment is built once the viewer's shader bundle exists, then `race_ready`
        // reports what the install could actually provide.
        StartCoroutine(BuildSceneThenReady(sessionId, courseId, trackId, season, weather, time,
            layout, raceId));
        return null;
    }

    /// <summary>
    /// Waits briefly for the viewer's shader bundle, builds the course environment and only then
    /// answers with `evt:race_ready`, so Rust never starts a race against an empty scene. The
    /// build stays on the main thread because the asset bundles load synchronously.
    /// </summary>
    private IEnumerator BuildSceneThenReady(string sessionId, int courseId, int trackId,
        int season, int weather, int time, UmaYuRaceTrack.Layout layout, int raceId)
    {
        float deadline = Time.realtimeSinceStartup + ShaderWaitTimeoutSecs;
        while (!ShadersReady() && Time.realtimeSinceStartup < deadline) yield return null;
        if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;

        bool shadersReady = ShadersReady();
        SendProgress("environment", 0f, "loading");
        _scene.Build(courseId, trackId, season, weather, time, layout, raceId, _load.Surface,
            _load.Umas != null ? _load.Umas.Length : 0, _load.DebugTrack);
        _camera.Build(_scene, _load.TrackId, _load.CourseId, _load.Distance, _slots, _field,
            FocusSlots());
        // Phase 6: the field's runners get their contact patches from the scene's shadow layer; the
        // layer is attached before the characters are assembled so no runner is ever drawn without one.
        _field.AttachShadows(_scene.Shadows);
        SendProgress("materials", 100f, _scene.MaterialSummary.Describe());
        UmaYuRaceTrack.Summary track = _scene.TrackSummary;
        SendProgress("track", 100f, track.Method + " " + track.Length.ToString("F1") + " m, "
            + track.Samples + " samples, gate " + track.GateSource);
        if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;

        // The field is assembled one character per frame before `race_ready`, so the reply means
        // the gate actually holds the requested umas.
        yield return LoadCharacters(sessionId);
        if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;

        // Phase 9: the broadcast HUD is built with the field, so its markers exist before the first
        // trace arrives and the pre-race stages can reveal it without a build hitch at the start.
        SendProgress("hud", 0f, "building broadcast hud");
        BuildHud();
        SendProgress("hud", 100f, _hud.SkillCount + " skills in field");

        SendProgress("audio", 0f, "resolving race_bgm");
        _audio.Load(_scene.Assets, _load.RaceId, _load.RaceGrade, _load.ClockScale,
            _load.AudioEnabled, _load.AudioVolume);
        SendProgress("audio", 100f, _audio.Describe());

        // Phase 7D: the pre-race moment opens once the gate holds the field, so the board lists
        // the umas that actually loaded and the paddock prop can be placed behind the gate.
        if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;
        SendProgress("staging", 0f, "resolving " + _load.Staging);
        UmaYuRaceIntro.TitleInfo title = BuildTitleInfo();
        _staging.Build(_scene, _load.Staging, _load.CourseId, _load.RaceId, BuildStagingRows(), title);
        _load.Staging = _staging.Level;
        SendProgress("staging", 100f, _staging.Describe());

        // Phase 7B/7D: the course intro is resolved and posed on its frame 0 now, but it starts
        // only after the entry board clears, so the two never share the frame. A session whose
        // intro is `off` (or could not resolve anything) cascades straight into the gate beat.
        if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;
        SendProgress("intro", 0f, "resolving " + _load.Intro);
        _intro.Build(_scene, _load.Intro, title);
        _load.Intro = _intro.Level;
        if (!_staging.IsActive)
        {
            // No board to wait for (`staging = gate`, or a board that never opened): the intro
            // starts immediately and the fanfare opens with it.
            _intro.Begin();
            if (_intro.IsActive) _audio.BeginIntro();
        }
        SendProgress("intro", 100f, _intro.Describe());

        // Phase 7D: the world, the field, the board and the intro's opening frame all exist before
        // the window is revealed, so the user never sees a half-built stadium or umas popping in.
        _intro.PoseCamera();
        UmaYuLiveBootstrap.RevealLiveWindow();

        _phase = RacePhase.Ready;
        SendProgress("environment", 100f, _scene.HasCourse ? "ready" : "degraded");
        if (!shadersReady)
        {
            Debug.LogWarning("[race] shader bundle was not ready; the course may render unlit");
        }
        SendReady(!shadersReady);
        SendState();
    }

    private static bool ShadersReady()
    {
        UmaViewerBuilder builder = UmaViewerBuilder.Instance;
        return builder != null && builder.ShaderList != null && builder.ShaderList.Count > 0;
    }

    /// <summary>
    /// Builds the intro title card's metadata: the session's own display names, the course row's
    /// real distance/surface/turn/inout, the session's conditions and the race grade. Everything
    /// comes from `race_load` and the game's `race_course_set` row; a field the session did not
    /// send stays null and is simply left off the card.
    /// </summary>
    private UmaYuRaceIntro.TitleInfo BuildTitleInfo()
    {
        UmaYuRaceAssets.CourseSet course = _scene.Assets.FindCourse(_load.CourseId);
        return new UmaYuRaceIntro.TitleInfo
        {
            CourseId = _load.CourseId,
            RaceName = _load.RaceName,
            CourseName = _load.CourseName,
            TrackName = _load.TrackName,
            Distance = _load.Distance,
            Surface = _load.Surface,
            Turn = course != null ? course.Turn : 0,
            Inout = course != null ? course.Inout : 0,
            Ground = _load.Conditions.Ground,
            Weather = _load.Conditions.Weather,
            Season = _load.Conditions.Season,
            Time = _load.Conditions.Time,
            Grade = _load.RaceGrade
        };
    }

    /// <summary>Builds the Phase 7A entry-board rows from the loaded field, in slot order.</summary>
    private UmaYuRaceStaging.Row[] BuildStagingRows()
    {
        UmaLoad[] umas = _load.Umas;
        var rows = new UmaYuRaceStaging.Row[umas.Length];
        for (int slot = 0; slot < umas.Length; slot++)
        {
            UmaLoad uma = umas[slot];
            rows[slot] = new UmaYuRaceStaging.Row
            {
                Slot = slot,
                Name = string.IsNullOrEmpty(uma.Name) ? "Uma " + uma.CharaId : uma.Name,
                Strategy = uma.Strategy,
                IsPlayer = uma.IsPlayer
            };
        }
        return rows;
    }

    /// <summary>
    /// Loads the gate field for the current load, emitting `stage: "characters"` progress after
    /// every character so the window keeps painting during an 18-uma build.
    /// </summary>
    private IEnumerator LoadCharacters(string sessionId)
    {
        UmaLoad[] umas = _load.Umas;
        var entries = new UmaYuRaceField.Entry[umas.Length];
        for (int slot = 0; slot < umas.Length; slot++)
        {
            UmaLoad uma = umas[slot];
            entries[slot] = new UmaYuRaceField.Entry
            {
                Slot = uma.Slot,
                CharaId = uma.CharaId,
                DressId = uma.DressId,
                HeadId = uma.HeadId,
                Name = uma.Name
            };
        }

        _field.Begin(entries, _scene.Track, null);
        SendProgress("characters", 0f, _field.Describe());
        while (_field.IsLoading)
        {
            _field.Step();
            SendProgress("characters", _field.Progress * 100f, _field.Describe());
            yield return null;
            if (_phase != RacePhase.Loading || _sessionId != sessionId) yield break;
        }

        SendProgress("characters", 100f, _field.Describe());
        foreach (string note in _field.Notes)
        {
            Debug.Log("[race] field note: " + note);
        }
    }

    private RaceError? HandleTrace(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        // Contract §5.2: traces arrive after `evt:race_ready` and before `race_start`. A trace
        // during loading would be stored but never attached (the gate field is still building),
        // and one after the start would mutate a clock that is already playing.
        if (_phase != RacePhase.Ready)
        {
            return Bad("race_trace requires the ready phase, not " + PhaseName());
        }

        if (!TryInt(message, "slot", 0, _slots.Length - 1, out int slot, out error)) return error;
        if (_slots[slot] != null) return Bad("slot " + slot + " already loaded");

        if (!TryInt(message, "count", 1, 6000, out int count, out error)) return error;
        if (!TryNumber(message, "dt_ms", double.Epsilon, double.MaxValue,
                out double dt, out error)) return error;
        float dtMs = (float)dt;
        if (_loadedSlots > 0 && dtMs != _dtMs) return Bad("dt_ms differs between slots");

        if (!TrySamples(message, "pos", count, 0f, _load.Distance + 50f, true,
                out float[] pos, out error)) return error;
        if (!TrySamples(message, "speed", count, 0f, 40f, false,
                out float[] speed, out error)) return error;
        if (!TrySamples(message, "lane", count, 0f, 20f, false,
                out float[] lane, out error)) return error;
        if (!TrySamples(message, "hp", count, 0f, 5000f, false,
                out float[] hp, out error)) return error;

        if (!TryInt(message, "gate_lane", 0, 17, out int gateLane, out error)) return error;
        if (!TryNumber(message, "start_delay_ms", 0.0, 1000.0,
                out double startDelay, out error)) return error;
        if (!TryNumber(message, "finish_time_secs", double.Epsilon, double.MaxValue,
                out double finishTime, out error)) return error;
        if (!TryInt(message, "order", 1, _slots.Length, out int order, out error)) return error;

        for (int i = 0; i < _slots.Length; i++)
        {
            if (i != slot && _slots[i] != null && _slots[i].Order == order)
            {
                return Bad("duplicate order " + order);
            }
        }

        if (!TrySkills(message, out UmaYuRaceTrace.Skill[] skills, out error)) return error;

        var trace = new UmaYuRaceTrace();
        trace.Load(slot, count, dtMs, pos, speed, lane, hp, gateLane, (float)startDelay,
            (float)finishTime, order, skills);
        _slots[slot] = trace;
        if (_loadedSlots == 0) _dtMs = dtMs;
        _loadedSlots++;
        _field.SetGateLane(slot, gateLane);
        _field.SetTrace(slot, trace);
        InstallHudSkills(slot);

        float slotDuration = count * dtMs;
        if (slotDuration > _durationMs) _durationMs = slotDuration;

        SendTraceAck(message, slot, count);
        SendProgress("trace", 100f * _loadedSlots / _slots.Length,
            _loadedSlots + "/" + _slots.Length);
        return null;
    }

    private RaceError? HandleStart(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        if (!TryOptionalNumber(message, "at_ms", 0.0, double.MaxValue, 0.0,
                out double atMs, out error)) return error;
        if (_phase == RacePhase.Playing) return Bad("already playing");
        if (_phase != RacePhase.Ready && _phase != RacePhase.Paused
            && _phase != RacePhase.Finished)
        {
            return Bad("race cannot start in phase " + PhaseName());
        }
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] == null) return Bad("trace missing for slot " + i);
        }

        _posMs = (float)atMs;
        _finished = false;
        _postFinishSecs = 0f;
        _resultVisible = false;
        _resultShown = false;
        // A new run or a seek back invalidates the classification: the board and its dismiss tab
        // both go, so the next finish rebuilds a fresh one.
        _result.Close();
        _resultRows = null;
        // Contract §5.3: an early start cancels the pre-race moment and jumps to the gate pose.
        // Phase 7D's intro is part of that moment, so it is cancelled before the board.
        _intro.Cancel();
        _staging.Cancel();
        _preRaceMoment = null;
        _phase = RacePhase.Playing;
        _stateTimer = 0f;
        // A start that jumps forward (`at_ms > 0`) skipped the skills behind it, so they must not
        // pop up in a burst; a start from the gate arms every one of them.
        _hud.ResetTriggers();
        PoseField();
        _audio.SetRaceAnchors(ComputeLateRaceMs(), ComputeFinishMs());
        // Contract §5.3: the race music replaces whatever pre-race cue was playing, in one switch,
        // so the fading board's fanfare can never overlap the race pattern's first segment.
        _audio.BeginRace(_posMs);
        SendState();
        return null;
    }

    /// <summary>
    /// Race-clock time at which the field enters the Late Race, i.e. when the leader reaches
    /// <see cref="LateRaceFraction"/> of the course distance. Phase 6 measured the authored
    /// last-spurt patterns as one arrangement per remaining-time budget, so this hand-off is
    /// where the single arrangement is chosen. The value comes from the loaded traces, never from
    /// a duration ratio, so a heavy or slow field still hands over at 2/3 of the course.
    /// </summary>
    private float ComputeLateRaceMs()
    {
        return ComputeDistanceCrossMs(_load != null ? _load.Distance * LateRaceFraction : 0f);
    }

    /// <summary>Race-clock time at which the winner crosses the finish line.</summary>
    private float ComputeFinishMs()
    {
        return ComputeDistanceCrossMs(_load != null ? _load.Distance : 0f);
    }

    /// <summary>
    /// First race-clock millisecond at which the leading trace reaches
    /// <paramref name="distanceM"/>. Falls back to the trace duration when no trace gets there.
    /// </summary>
    private float ComputeDistanceCrossMs(float distanceM)
    {
        if (_slots == null || _dtMs <= 0f || _load == null) return _durationMs;
        if (distanceM <= 0f) return 0f;

        int ticks = int.MaxValue;
        for (int slot = 0; slot < _slots.Length; slot++)
        {
            if (_slots[slot] != null && _slots[slot].Count < ticks) ticks = _slots[slot].Count;
        }
        if (ticks == int.MaxValue || ticks <= 0) return _durationMs;

        for (int tick = 0; tick < ticks; tick++)
        {
            float posMs = tick * _dtMs;
            for (int slot = 0; slot < _slots.Length; slot++)
            {
                if (_slots[slot] != null && _slots[slot].SamplePos(posMs) >= distanceM)
                {
                    return posMs;
                }
            }
        }
        return _durationMs;
    }

    private RaceError? HandlePause(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");
        if (_phase == RacePhase.Paused) return null;
        if (_phase != RacePhase.Playing) return Bad("race is not playing");

        _phase = RacePhase.Paused;
        _stateTimer = 0f;
        _audio.SetPaused(true);
        SendState();
        return null;
    }

    private RaceError? HandleResume(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");
        if (_phase == RacePhase.Playing) return null;
        if (_phase != RacePhase.Paused) return Bad("race is not paused");

        _phase = RacePhase.Playing;
        _stateTimer = 0f;
        _audio.SetPaused(false);
        SendState();
        return null;
    }

    private RaceError? HandleSeek(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        // Contract §5.5: a position outside `0..duration_ms` is clamped, not rejected.
        if (!TryNumber(message, "pos_ms", double.MinValue, double.MaxValue,
                out double posMs, out error)) return error;

        _posMs = (float)Math.Max(0.0, Math.Min(posMs, _durationMs));
        if (_phase == RacePhase.Finished)
        {
            _finished = false;
            _phase = RacePhase.Paused;
            _postFinishSecs = 0f;
            _resultVisible = false;
            _resultShown = false;
            _result.Close();
        }
        _stateTimer = 0f;
        PoseField();
        _audio.Seek(_posMs);
        _audio.SetPaused(_phase != RacePhase.Playing);
        _hud.ResetTriggers();
        SendState();
        return null;
    }

    private RaceError? HandleSpeed(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        if (!TryNumber(message, "rate", double.MinValue, double.MaxValue,
                out double rate, out error)) return error;

        _rate = (float)Math.Min(4.0, Math.Max(0.25, rate));
        SendState();
        return null;
    }

    private RaceError? HandleAudio(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        bool hasEnabled = message["enabled"] != null && message["enabled"].Type != JTokenType.Null;
        bool hasVolume = message["volume"] != null && message["volume"].Type != JTokenType.Null;
        if (!hasEnabled && !hasVolume) return Bad("race_audio needs enabled or volume");

        bool enabled = _load.AudioEnabled;
        double volume = _load.AudioVolume;
        if (hasEnabled
            && !TryOptionalBool(message, "enabled", enabled, out enabled, out error)) return error;
        if (hasVolume
            && !TryOptionalNumber(message, "volume", 0.0, 1.0, volume,
                out volume, out error)) return error;

        _load.AudioEnabled = enabled;
        _load.AudioVolume = (float)volume;
        _audio.SetEnabled(enabled);
        _audio.SetVolume((float)volume);
        SendState();
        return null;
    }

    private RaceError? HandleCamera(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        string[] modes = { "auto", "chase", "wide", "free", "gate" };
        if (!TryRequiredEnum(message, "mode", modes, out string mode, out error)) return error;

        _cameraMode = mode;
        _camera.SetMode(mode);
        SendState();
        return null;
    }

    /// <summary>
    /// Toggles the Phase 9 result board (`race_hud` with `board: true|false`). It is the wire form of
    /// the on-screen dismiss tab: hiding keeps the classification so the user can watch the 3D
    /// winner and restore it, and any later run or seek discards it as usual.
    /// </summary>
    private RaceError? HandleHud(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        bool hasBoard = message["board"] != null && message["board"].Type != JTokenType.Null;
        bool hasHud = message["hud"] != null && message["hud"].Type != JTokenType.Null;
        if (!hasBoard && !hasHud) return Bad("race_hud needs board or hud");

        if (hasBoard)
        {
            bool show;
            if (!TryOptionalBool(message, "board", _resultVisible, out show, out error)) return error;
            if (!_resultShown) return Bad("result board is not available");
            if (show) _result.Restore();
            else _result.Hide();
        }
        if (hasHud)
        {
            bool show;
            if (!TryOptionalBool(message, "hud", _hud.IsVisible, out show, out error)) return error;
            _hud.SetVisible(show);
        }

        SendState();
        return null;
    }

    /// <summary>
    /// Applies live language (`en`/`vi`), theme (`dark`/`light`), and accent (`#RRGGBB`) changes
    /// from UmaYu to every active Race 3D overlay without restarting the race.
    /// </summary>
    private RaceError? HandleUi(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return Bad("race closed");

        bool hasLang = message["lang"] != null && message["lang"].Type != JTokenType.Null;
        bool hasTheme = message["theme"] != null && message["theme"].Type != JTokenType.Null;
        bool hasAccent = message["accent"] != null && message["accent"].Type != JTokenType.Null;
        if (!hasLang && !hasTheme && !hasAccent)
        {
            return Bad("race_ui needs lang, theme or accent");
        }

        string lang = null;
        string theme = null;
        string accent = null;
        if (hasLang && !TryOptionalUiString(message, "lang", out lang, out error)) return error;
        if (hasTheme && !TryOptionalUiString(message, "theme", out theme, out error)) return error;
        if (hasAccent && !TryOptionalUiString(message, "accent", out accent, out error)) return error;

        SetUiPrefs(lang, theme, accent);
        SendState();
        return null;
    }

    /// <summary>Updates active Race 3D overlay theme and localization immediately.</summary>
    public void SetUiPrefs(string lang, string theme, string accent)
    {
        UmaYuRaceUiTheme.Apply(lang, theme, accent);
        _staging.RefreshUi();
        _intro.RefreshUi();
        _hud.RefreshUi();
        _result.RefreshUi();
    }

    private RaceError? HandleClose(JObject message)
    {
        RaceError? error;
        if (!CheckSession(message, out error)) return error;
        if (_phase == RacePhase.Closed) return null;

        _phase = RacePhase.Closed;
        _field.Close();
        _camera.Close();
        _staging.Close();
        _intro.Close();
        _scene.Close();
        _result.Close();
        _hud.Close();
        _audio.Close();
        _resultRows = null;
        _postFinishSecs = 0f;
        _resultVisible = false;
        SendState(closed: true);
        return null;
    }

    private bool CheckSession(JObject message, out RaceError? error)
    {
        string sessionId = message.Value<string>("session_id");
        if (sessionId != null && _sessionId != null && sessionId == _sessionId)
        {
            error = null;
            return true;
        }

        if (sessionId != _lastStaleSession)
        {
            _lastStaleSession = sessionId;
            if (UmaYuIpcServer.Instance != null)
            {
                UmaYuIpcServer.Instance.Log(
                    "[race] stale session ignored: " + (sessionId ?? "<missing>"));
            }
        }
        error = Error("unknown_session", "session is stale");
        return false;
    }

    /// <summary>
    /// Ends the race once: freezes the clock at the trace duration, ranks the field from the trace
    /// finish times, and emits one final `evt:race_state`. The final order and rows are stored so
    /// later states report the same classification.
    ///
    /// Phase 8 defers the board: the finish first opens a <see cref="CelebrationSeconds"/> window in
    /// which the winner's overrun shot plays unblocked (`celebrating: true`,
    /// `result_visible: false`), and only when that window ends does <see cref="ShowResult"/> open
    /// the 2D board. `finished: true` still goes out immediately, so a client that only waits for
    /// the finish is not delayed.
    /// </summary>
    private void MarkFinished()
    {
        if (_finished) return;
        _finished = true;
        _posMs = Mathf.Min(_posMs, _durationMs);
        _phase = RacePhase.Finished;
        _stateTimer = 0f;
        _postFinishSecs = 0f;
        _resultVisible = false;
        // Pose at the finish position before reporting, so the state's field block and the
        // captured frame describe the overrun pose rather than the previous frame's run pose.
        PoseField();
        BuildFinalOrder();
        _audio.PlayResult();
        SendState();
    }

    private bool AllPastFinishLine()
    {
        if (_slots == null) return false;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] == null) return false;
            if (SamplePosition(_slots[i], _posMs) < _load.Distance) return false;
        }
        return true;
    }

    private int FinishedCount()
    {
        if (_slots == null) return 0;
        int count = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            if (_slots[i] != null && SamplePosition(_slots[i], _posMs) >= _load.Distance)
            {
                count++;
            }
        }
        return count;
    }

    /// <summary>
    /// True while the winner overrun shot owns the screen, i.e. the finish is marked but the
    /// celebration window has not yet handed over to the 2D result board (contract §6.3 D26).
    /// </summary>
    private bool IsCelebrating()
    {
        return _phase == RacePhase.Finished && !_resultVisible;
    }

    private static float SamplePosition(UmaYuRaceTrace slot, float posMs)
    {
        return slot.SamplePos(posMs);
    }

    private JArray BuildOrder()
    {
        if (_finished && _rankOrder != null) return new JArray(_rankOrder);

        int ranked = 0;
        for (int i = 0; i < _slots.Length; i++)
        {
            _rankOrder[i] = 0;
            if (_slots[i] != null) _sortScratch[ranked++] = i;
        }
        InsertionSortByPosition(_sortScratch, ranked);
        for (int rank = 0; rank < ranked; rank++)
        {
            _rankOrder[_sortScratch[rank]] = rank + 1;
        }
        return new JArray(_rankOrder);
    }

    /// <summary>
    /// Final classification (Plan 1 Phase 5B): finish time from the trace, ties broken by the
    /// simulator's own `order` field, which is exactly how Rust ranks `FieldRaceResult.order`.
    /// Fills `_rankOrder` with 1-based ranks indexed by slot.
    /// </summary>
    private void BuildFinalOrder()
    {
        int count = _slots.Length;
        for (int slot = 0; slot < count; slot++)
        {
            _rankOrder[slot] = 0;
            _sortScratch[slot] = slot;
        }

        for (int index = 1; index < count; index++)
        {
            int current = _sortScratch[index];
            int position = index - 1;
            while (position >= 0 && RanksBefore(current, _sortScratch[position]))
            {
                _sortScratch[position + 1] = _sortScratch[position];
                position--;
            }
            _sortScratch[position + 1] = current;
        }

        for (int rank = 0; rank < count; rank++)
        {
            _rankOrder[_sortScratch[rank]] = rank + 1;
        }
    }

    private bool RanksBefore(int first, int second)
    {
        UmaYuRaceTrace a = _slots[first];
        UmaYuRaceTrace b = _slots[second];
        if (a == null) return false;
        if (b == null) return true;
        if (a.FinishTimeSecs < b.FinishTimeSecs) return true;
        if (a.FinishTimeSecs > b.FinishTimeSecs) return false;
        return a.Order < b.Order;
    }

    /// <summary>
    /// Builds the board rows from the final order and shows the result overlay. Called once, when
    /// the post-finish celebration window ends; repeated calls are ignored so a wall clock that
    /// crosses the threshold twice cannot rebuild the board.
    /// </summary>
    private void ShowResult()
    {
        if (_resultShown) return;
        _resultShown = true;
        _resultVisible = true;
        int count = _load.Umas.Length;
        var rows = new UmaYuRaceResult.Row[count];
        float winnerGameSecs = 0f;
        for (int slot = 0; slot < count; slot++)
        {
            UmaYuRaceTrace trace = _slots[slot];
            if (trace != null && trace.Order == 1) winnerGameSecs = GameClock(trace.FinishTimeSecs);
        }
        for (int slot = 0; slot < count; slot++)
        {
            UmaLoad uma = _load.Umas[slot];
            UmaYuRaceTrace trace = _slots[slot];
            float simSecs = trace != null ? trace.FinishTimeSecs : 0f;
            float gameSecs = GameClock(simSecs);
            rows[slot] = new UmaYuRaceResult.Row
            {
                Slot = slot,
                Order = _rankOrder[slot],
                Name = string.IsNullOrEmpty(uma.Name) ? "Uma " + uma.CharaId : uma.Name,
                TimeSecs = simSecs,
                GameTimeSecs = gameSecs,
                GapSecs = winnerGameSecs > 0f && gameSecs > 0f
                    ? Mathf.Max(0f, gameSecs - winnerGameSecs)
                    : 0f,
                IsPlayer = uma.IsPlayer
            };
        }
        Array.Sort(rows, (left, right) => left.Order.CompareTo(right.Order));
        _resultRows = rows;

        _result.Show(rows, ResultSubtitle(count), () => ResultSubtitle(count));
        _hud.Hide();
        SendState();
    }

    /// <summary>
    /// Converts a simulator finish time to the clock the 2D Race tab prints
    /// (`sim_seconds × race_load.clock_scale`). The scale is the session's own value, never a
    /// constant, so a load that carries a different clock shows its own times.
    /// </summary>
    private float GameClock(float simSecs)
    {
        if (simSecs <= 0f || _load == null) return 0f;
        return simSecs * _load.ClockScale;
    }

    /// <summary>
    /// The result board's header: the session's real race/course names and the course distance,
    /// falling back to the course id only when the load carried no display metadata.
    /// </summary>
    private string ResultSubtitle(int count)
    {
        if (_load == null) return string.Empty;
        UmaYuRaceIntro.TitleInfo title = BuildTitleInfo();
        string course = title.CourseLine();
        string header = title.Title;
        if (header == null) header = course;
        else if (!string.IsNullOrEmpty(course)) header += " · " + course;
        if (string.IsNullOrEmpty(header)) header = UmaYuRaceUiTheme.CourseFallback(_load.CourseId);
        return header + " · " + UmaYuRaceUiTheme.UmasCount(count);
    }

    /// <summary>
    /// Advances the Phase 9 broadcast HUD. It is drawn while the race and the winner celebration
    /// hold the screen — there it is the slim finish banner, and it never covers the winner — and
    /// hidden during the pre-race stages and once the result board opens. Positions are sampled from
    /// the same traces the field was posed from, so a marker cannot sit where the character is not.
    /// </summary>
    private void UpdateHud()
    {
        if (!_hud.IsBuilt || _slots == null || _load == null) return;

        bool racing = _phase == RacePhase.Playing || _phase == RacePhase.Paused;
        _hud.SetVisible((racing || IsCelebrating()) && !_resultVisible);
        if (!racing && !IsCelebrating()) return;

        if (_hudPositions == null || _hudPositions.Length != _slots.Length)
        {
            _hudPositions = new float[_slots.Length];
        }
        for (int slot = 0; slot < _slots.Length; slot++)
        {
            _hudPositions[slot] = _slots[slot] != null ? _slots[slot].SamplePos(_posMs) : -1f;
        }

        _hud.Tick(_posMs, Time.unscaledDeltaTime, LiveRanks(), _hudPositions,
            _phase == RacePhase.Playing);
    }

    /// <summary>
    /// Live 1-based ranks indexed by slot, ranked from the traces at the current clock instead of
    /// leaning on the 250 ms state cadence, so the HUD's "1st/2nd" never trails the field on screen.
    /// It shares <see cref="BuildOrder"/>'s sort so a marker's rank and `race_state.order` agree.
    /// </summary>
    private int[] LiveRanks()
    {
        if (_finished && _rankOrder != null) return _rankOrder;

        int ranked = 0;
        for (int index = 0; index < _slots.Length; index++)
        {
            _rankOrder[index] = 0;
            if (_slots[index] != null) _sortScratch[ranked++] = index;
        }
        InsertionSortByPosition(_sortScratch, ranked);
        for (int rank = 0; rank < ranked; rank++)
        {
            _rankOrder[_sortScratch[rank]] = rank + 1;
        }
        return _rankOrder;
    }

    /// <summary>
    /// Builds the broadcast HUD for the loaded field. Every slot's skill queue is installed with
    /// the display names the session resolved, so a popup captions a real activation instead of a
    /// guessed label.
    /// </summary>
    private void BuildHud()
    {
        var entries = new UmaYuRaceHud.Entry[_load.Umas.Length];
        for (int slot = 0; slot < entries.Length; slot++)
        {
            UmaLoad uma = _load.Umas[slot];
            entries[slot] = new UmaYuRaceHud.Entry
            {
                Slot = slot,
                Name = string.IsNullOrEmpty(uma.Name) ? "Uma " + uma.CharaId : uma.Name,
                IsPlayer = uma.IsPlayer
            };
        }
        _hud.Build(entries, _load.Distance);
        _hudPositions = new float[entries.Length];
    }

    /// <summary>
    /// Installs one slot's skill captions in the HUD. A skill whose id the session did not name is
    /// recorded with a null label, which counts it as an activation without inventing a caption.
    /// </summary>
    private void InstallHudSkills(int slot)
    {
        UmaYuRaceTrace trace = _slots != null && slot >= 0 && slot < _slots.Length
            ? _slots[slot]
            : null;
        if (trace == null || trace.Skills.Length == 0)
        {
            _hud.SetSkills(slot, trace != null ? trace.Skills : null, null);
            return;
        }

        var names = new string[trace.Skills.Length];
        for (int index = 0; index < names.Length; index++)
        {
            string label;
            if (_load.SkillNames != null && _load.SkillNames.TryGetValue(trace.Skills[index].Id,
                    out label))
            {
                names[index] = label;
            }
        }
        _hud.SetSkills(slot, trace.Skills, names);
    }

    private void InsertionSortByPosition(int[] slots, int count)
    {
        for (int i = 1; i < count; i++)
        {
            int current = slots[i];
            float currentPos = SamplePosition(_slots[current], _posMs);
            int j = i - 1;
            while (j >= 0)
            {
                int other = slots[j];
                float otherPos = SamplePosition(_slots[other], _posMs);
                if (otherPos > currentPos || (otherPos == currentPos && other < current)) break;
                slots[j + 1] = other;
                j--;
            }
            slots[j + 1] = current;
        }
    }

    private void SendReady(bool shadersMissing = false)
    {
        UmaYuRaceAudio.Summary audioInfo = _audio.ReadyInfo;
        var audio = new JObject
        {
            ["row"] = audioInfo.RowId > 0 ? new JValue(audioInfo.RowId) : JValue.CreateNull(),
            ["pattern"] = audioInfo.FirstPatternId > 0
                ? new JValue(audioInfo.FirstPatternId)
                : JValue.CreateNull(),
            ["pattern_second"] = audioInfo.SecondPatternId > 0
                ? new JValue(audioInfo.SecondPatternId)
                : JValue.CreateNull(),
            ["segments"] = audioInfo.FirstSegments,
            ["segments_second"] = audioInfo.SecondSegments,
            ["cues_available"] = audioInfo.CuesAvailable,
            ["cues_total"] = audioInfo.CuesTotal,
            ["muted_reason"] = audioInfo.MutedReason != null
                ? new JValue(audioInfo.MutedReason)
                : JValue.CreateNull(),
            ["trigger"] = audioInfo.TriggerCue != null
                ? new JObject
                {
                    ["time_ago"] = audioInfo.TriggerTimeAgo,
                    ["cue"] = audioInfo.TriggerCue,
                    ["skip_cue"] = audioInfo.SkipTriggerCue ?? string.Empty
                }
                : JValue.CreateNull()
        };
        var missing = new JArray();
        foreach (string asset in _scene.MissingAssets) missing.Add(asset);
        if (shadersMissing) missing.Add("shader bundle");
        var fieldFailures = new JArray();
        foreach (string failure in _field.Failures) fieldFailures.Add(failure);
        UmaYuRaceTrack.Summary track = _scene.TrackSummary;
        UmaYuRaceAssets.TrackInfo trackInfo = _scene.Assets.FindTrack(_load.TrackId);
        UmaYuRaceCamera.Status camera = _camera.Current;
        Send(new JObject
        {
            ["evt"] = "race_ready",
            ["session_id"] = _sessionId,
            ["protocol"] = ProtocolVersion,
            ["course_id"] = _load.CourseId,
            ["track_id"] = _load.TrackId,
            ["uma_count"] = _load.Umas.Length,
            ["staging"] = _load.Staging,
            ["staging_detail"] = BuildStagingBlock(),
            ["intro"] = _load.Intro,
            ["intro_detail"] = BuildIntroBlock(),
            ["pre_race"] = BuildPreRaceBlock(),
            ["duration_est_secs"] = Math.Round(_load.Distance / ProvisionalPaceMps, 3),
            ["audio"] = audio,
            ["track"] = new JObject
            {
                ["method"] = track.Method,
                ["distance_m"] = Math.Round(track.Distance, 3),
                ["samples"] = track.Samples,
                ["length_m"] = Math.Round(track.Length, 3),
                ["length_error"] = Math.Round(track.LengthError, 6),
                ["closure_error_m"] = Math.Round(track.ClosureError, 3),
                ["monotone"] = track.Monotone,
                ["corners"] = track.Corners,
                ["straights"] = track.Straights,
                ["gate_slots"] = track.GateSlots,
                ["gate_source"] = track.GateSource,
                ["gate_stall_doors"] = track.GateStallDoors,
                ["gate_doors_opened"] = track.GateDoorsOpened,
                ["goal_source"] = track.GoalSource,
                ["fit"] = track.Fit,
                ["anchor"] = track.Anchor,
                ["source"] = track.Source != null ? new JValue(track.Source) : JValue.CreateNull(),
                ["overrun_source"] = track.OverrunSource != null
                    ? new JValue(track.OverrunSource)
                    : JValue.CreateNull(),
                ["distance_scale"] = Math.Round(track.DistanceScale, 6),
                ["elevation_range_m"] = Math.Round(track.ElevationRange, 3),
                ["overrun_result_type"] = trackInfo != null ? trackInfo.OverrunResultType : 0,
                ["result_board_type"] = trackInfo != null ? trackInfo.ResultBoardType : 0,
                ["result_source"] = "canvas"
            },
            ["camera"] = new JObject
            {
                ["mode"] = camera.Mode,
                ["shot"] = camera.Shot,
                ["source"] = camera.Source,
                ["prefab"] = camera.Prefab != null ? new JValue(camera.Prefab)
                    : JValue.CreateNull(),
                ["variants"] = camera.Variants,
                ["player_cameras"] = camera.PlayerCameras,
                ["clearance"] = Math.Round(camera.Clearance, 2),
                ["reason"] = camera.Reason != null ? new JValue(camera.Reason)
                    : JValue.CreateNull()
            },
            ["assets_missing"] = missing,
            ["lighting"] = BuildLightingBlock(),
            ["scenery"] = BuildSceneryBlock(),
            ["graphics"] = BuildGraphicsBlock(),
            ["characters"] = new JObject
            {
                ["expected"] = _load.Umas.Length,
                ["loaded"] = _field.LoadedCount,
                ["failed"] = _field.FailedCount,
                ["idle"] = _field.IdleCount,
                ["min_spacing_m"] = Math.Round(_field.MinimumSpacing(), 3),
                ["failures"] = fieldFailures
            }
        });
    }

    /// <summary>
    /// The Phase 5 material report: how many renderers took the authored albedo, how many got the
    /// neutral lightmap fallback, how many fell back to another season's texture of the same track,
    /// and how many assets the install could not provide. Additive to the v1 wire.
    /// </summary>
    private JObject BuildLightingBlock()
    {
        UmaYuRaceMaterials.Summary summary = _scene.MaterialSummary;
        return new JObject
        {
            ["near_lod"] = summary.NearLod,
            ["far_lod"] = summary.FarLod,
            ["lightmap_surface"] = summary.LightmapSurface,
            ["base_materials"] = summary.BaseMaterials,
            ["depth_pass"] = summary.DepthPass,
            ["bound"] = summary.Bound,
            ["seasonal_fallback"] = summary.FallbackAlbedo,
            ["neutral_lightmap"] = summary.NeutralLightmap,
            ["unmaterialised"] = summary.Unmaterialised,
            ["overlay_skipped"] = summary.OverlaySkipped,
            ["overlay_unlit"] = summary.OverlayUnlit,
            ["shadow_decals"] = summary.ShadowDecals,
            ["far_unshaded"] = summary.FarUnshaded,
            ["missing"] = summary.Missing.Count
        };
    }

    /// <summary>
    /// The Phase 6 graphics report: the shadow, anti-aliasing and filtering state the race pipeline
    /// really renders with, the resolved shadow receivers, the runners' contact patches and the
    /// global toon-outline scale. Every value is read back from the engine, so a capture can be
    /// attributed to a setting instead of a guess. Additive to the v1 wire.
    /// </summary>
    private JObject BuildGraphicsBlock()
    {
        UmaYuLiveBootstrap.RaceGraphicsState state = UmaYuLiveBootstrap.RaceGraphics;
        UmaYuRaceShadows.Summary shadows = _scene.Shadows.LastBuilt;
        var urp = GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
        Camera window = _camera.WindowCamera;
        UniversalAdditionalCameraData data = window != null
            ? window.GetComponent<UniversalAdditionalCameraData>()
            : null;
        string reason = state.Reason ?? shadows.Reason;

        return new JObject
        {
            ["shadow_distance_m"] = Math.Round(state.ShadowDistance, 1),
            ["shadow_cascades"] = state.ShadowCascades,
            ["soft_shadows"] = state.SoftShadows,
            ["shadows_quality"] = state.ShadowQuality,
            ["aniso_filtering"] = state.AnisotropicFiltering,
            ["aniso_level"] = UmaYuRaceMaterials.TextureAnisoLevel,
            ["mipmap_limit"] = state.MipmapLimit,
            ["render_scale"] = urp != null ? Math.Round(urp.renderScale, 3) : 0,
            ["urp_msaa"] = urp != null ? urp.msaaSampleCount : 0,
            ["msaa_requested"] = UmaYuLiveBootstrap.MsaaRequested,
            ["msaa_effective"] = UmaYuLiveBootstrap.MsaaEffective,
            ["hdr"] = urp != null && urp.supportsHDR,
            ["outline_fov"] = Math.Round(Shader.GetGlobalFloat(OutlineFovId), 3),
            ["contact_shadows"] = shadows.ContactShadows,
            ["projected_shadows"] = shadows.ProjectedShadows,
            ["projected_sources"] = shadows.ProjectedSources,
            ["characters_casting"] = shadows.CharactersCasting,
            ["casting_renderers"] = shadows.CastingRenderers,
            ["sun_shadows"] = _scene.Sun != null ? _scene.Sun.shadows.ToString() : "none",
            ["sun_direction"] = new JArray(
                Math.Round(_scene.Shadows.SunDirection.x, 3),
                Math.Round(_scene.Shadows.SunDirection.y, 3),
                Math.Round(_scene.Shadows.SunDirection.z, 3)),
            ["camera_render_shadows"] = data != null && data.renderShadows,
            ["patches_drawn"] = _scene.Shadows.PatchesEnabled,
            ["patch_y"] = double.IsNaN(_scene.Shadows.PatchHeight)
                ? 0.0
                : Math.Round(_scene.Shadows.PatchHeight, 3),
            ["camera_aa"] = data != null ? data.antialiasing.ToString() : "none",
            ["near_clip_m"] = window != null ? Math.Round(window.nearClipPlane, 3) : 0,
            ["far_clip_m"] = window != null ? Math.Round(window.farClipPlane, 1) : 0,
            ["reason"] = reason != null ? new JValue(reason) : JValue.CreateNull()
        };
    }

    /// <summary>
    /// The race camera and the world position of the runner the current broadcast shot frames.
    /// Read every frame by <see cref="UmaViewerGlobalShader"/> to size the toon outline from the
    /// lens that is really rendering the race. False while no race world owns the screen.
    /// </summary>
    public bool TryGetOutlineFocus(out Camera camera, out Vector3 focus)
    {
        camera = null;
        focus = Vector3.zero;
        if (_scene == null || !_scene.HasScene) return false;
        camera = _camera.WindowCamera;
        if (camera == null || !camera.enabled) return false;
        return _field.TryGetFramedPose(_camera.AnchorMetres, out focus);
    }

    /// <summary>
    /// The Phase 5 scenery report: the whole-scene trackside prefabs that were instantiated, the
    /// authored movable-rail selection, and the finish props placed on their locators. Additive to
    /// the v1 wire.
    /// </summary>
    private JObject BuildSceneryBlock()
    {
        UmaYuRaceSceneBuilder.SceneryReport report = _scene.Scenery;
        var entries = new JArray();
        foreach (string entry in report.Entries) entries.Add(entry);

        var rails = new JObject();
        UmaYuRaceAssets.RailSelection selection = report.Rails;
        if (selection != null)
        {
            var enabled = new JArray();
            foreach (int index in selection.Enabled) enabled.Add(index);
            rails["fence_set"] = selection.FenceSetId;
            rails["authored"] = selection.Authored;
            rails["enabled"] = enabled;
            rails["applied"] = selection.Applied;
            rails["hidden"] = selection.Hidden.Count;
            rails["reason"] = selection.Reason != null ? new JValue(selection.Reason)
                : JValue.CreateNull();
        }

        var props = new JArray();
        foreach (UmaYuRaceSceneBuilder.PropReport prop in report.Props)
        {
            props.Add(new JObject
            {
                ["role"] = prop.Role,
                ["entry"] = prop.Entry != null ? new JValue(prop.Entry) : JValue.CreateNull(),
                ["locator"] = prop.Locator != null ? new JValue(prop.Locator) : JValue.CreateNull(),
                ["placed"] = prop.Placed,
                ["authored"] = prop.Authored,
                ["position"] = new JArray(
                    Math.Round(prop.Position.x, 2),
                    Math.Round(prop.Position.y, 2),
                    Math.Round(prop.Position.z, 2))
            });
        }

        return new JObject
        {
            ["prefabs"] = report.Prefabs,
            ["entries"] = entries,
            ["rails"] = rails,
            ["props"] = props,
            ["stacked_at_origin"] = report.StackedAtOrigin
        };
    }

    /// <summary>
    /// The Phase 7A staging report: the level in use, the level that was asked for, the board row
    /// count, the countdown left and why a requested level was reduced.
    /// </summary>
    private JObject BuildStagingBlock()
    {
        return new JObject
        {
            ["level"] = _staging.Level,
            ["requested"] = _staging.Requested,
            ["rows"] = _staging.RowCount,
            ["remaining_ms"] = Math.Round(_staging.RemainingMs, 1),
            ["active"] = _staging.IsActive,
            ["moment"] = _staging.MomentName,
            ["reason"] = _staging.Reason != null ? new JValue(_staging.Reason)
                : JValue.CreateNull()
        };
    }

    /// <summary>
    /// The Phase 7B/7D intro report: the level in use (authored cut or procedural flyover), the
    /// level that was asked for, the clip that plays, how long the shot runs and why a requested
    /// level was reduced.
    /// </summary>
    private JObject BuildIntroBlock()
    {
        return new JObject
        {
            ["level"] = _intro.Level,
            ["requested"] = _intro.Requested,
            ["active"] = _intro.IsActive,
            ["prepared"] = _intro.IsPrepared,
            ["clip"] = _intro.ClipEntry != null ? new JValue(_intro.ClipEntry)
                : JValue.CreateNull(),
            ["duration_ms"] = Math.Round(_intro.DurationMs, 1),
            ["elapsed_ms"] = Math.Round(_intro.ElapsedMs, 1),
            ["reason"] = _intro.Reason != null ? new JValue(_intro.Reason)
                : JValue.CreateNull()
        };
    }

    /// <summary>
    /// The Phase 7C pre-race audio report, shared by `race_ready` and `race_state`. It carries the
    /// three cues the race's own rows name (`paddock_cue`, `entry_cue`, `fanfare_cue`), why the
    /// fanfare is silent when it is (`fanfare_reason`), and the live side: the board moment, whether
    /// a pre-race cue owns the music, the audible cue and the reason it is silent. `cue` is what is
    /// audible at this state's instant, so a cue-transition log reads off the state stream.
    /// </summary>
    private JObject BuildPreRaceBlock()
    {
        UmaYuRaceAudio.Summary info = _audio.ReadyInfo;
        bool active = _audio.IsPreRace;
        return new JObject
        {
            ["moment"] = _preRaceMoment != null ? new JValue(_preRaceMoment)
                : JValue.CreateNull(),
            ["active"] = active,
            ["cue"] = active && _audio.CurrentCue != null ? new JValue(_audio.CurrentCue)
                : JValue.CreateNull(),
            ["reason"] = active && _audio.MutedReason != null ? new JValue(_audio.MutedReason)
                : JValue.CreateNull(),
            ["paddock_cue"] = info.PaddockCue != null ? new JValue(info.PaddockCue)
                : JValue.CreateNull(),
            ["entry_cue"] = info.EntryCue != null ? new JValue(info.EntryCue)
                : JValue.CreateNull(),
            ["fanfare_cue"] = info.FanfareCue != null ? new JValue(info.FanfareCue)
                : JValue.CreateNull(),
            ["fanfare_reason"] = info.FanfareReason != null ? new JValue(info.FanfareReason)
                : JValue.CreateNull()
        };
    }

    /// <summary>
    /// The start-gate block for `race_state`: where the gate came from, how many stalls the placed
    /// prefab carries, whether its doors are open right now, and how many door animations the last
    /// open played. The state stream therefore proves the Phase 4 door contract — closed at
    /// `pos_ms == 0`, open while the field runs — instead of only showing the gate on a capture.
    /// </summary>
    private JObject BuildGateBlock()
    {
        UmaYuRaceTrack track = _scene != null && _scene.HasScene ? _scene.Track : null;
        UmaYuRaceTrack.Summary summary = track != null ? track.LastSummary : null;
        return new JObject
        {
            ["source"] = summary != null ? summary.GateSource : "none",
            ["stall_doors"] = summary != null ? summary.GateStallDoors : 0,
            ["open"] = track != null && track.IsGateOpen,
            ["doors_opened"] = summary != null ? summary.GateDoorsOpened : 0
        };
    }

    private void SendTraceAck(JObject message, int slot, int ticks)
    {
        var ack = new JObject
        {
            ["evt"] = "race_trace_ack",
            ["session_id"] = _sessionId,
            ["slot"] = slot,
            ["ticks"] = ticks
        };
        int? cmdId = message.Value<int?>("cmd_id") ?? message.Value<int?>("id");
        if (cmdId.HasValue) ack["cmd_id"] = cmdId.Value;
        Send(ack);
    }

    private void SendProgress(string stage, float pct, string detail)
    {
        Send(new JObject
        {
            ["evt"] = "race_progress",
            ["session_id"] = _sessionId,
            ["stage"] = stage,
            ["pct"] = Math.Round(pct, 1),
            ["detail"] = detail
        });
    }

    private void SendState(bool closed = false)
    {
        if (_load == null) return;

        UmaYuRaceCamera.Status camera = _camera.Current;
        var message = new JObject
        {
            ["evt"] = "race_state",
            ["session_id"] = _sessionId,
            ["phase"] = PhaseName(),
            ["playing"] = _phase == RacePhase.Playing,
            ["pos_ms"] = Math.Round(_posMs, 3),
            ["duration_ms"] = Math.Round(_durationMs, 3),
            ["rate"] = Math.Round(_rate, 3),
            ["finished"] = _finished,
            ["finished_count"] = FinishedCount(),
            ["celebrating"] = IsCelebrating(),
            ["result_visible"] = _resultVisible && _result.IsVisible,
            ["post_finish_ms"] = Math.Round(_postFinishSecs * 1000f, 3),
            ["order"] = BuildOrder(),
            ["staging"] = _load.Staging,
            ["staging_detail"] = BuildStagingBlock(),
            ["intro"] = _load.Intro,
            ["intro_detail"] = BuildIntroBlock(),
            ["pre_race"] = BuildPreRaceBlock(),
            ["gate"] = BuildGateBlock(),
            ["hud"] = new JObject
            {
                ["visible"] = _hud.IsVisible,
                ["skills"] = _hud.SkillCount,
                ["skills_fired"] = _hud.SkillsFired,
                ["toasts"] = _hud.ToastsShown,
                ["last_skill"] = _hud.LastSkill != null ? new JValue(_hud.LastSkill)
                    : JValue.CreateNull(),
                ["player_rank"] = _hud.PlayerRank,
                ["leader_m"] = Math.Round(_hud.LeaderMetres, 2),
                ["remaining_m"] = Math.Round(_hud.RemainingMetres, 2),
                ["last_spurt"] = _hud.LastSpurt
            },
            ["camera"] = new JObject
            {
                ["mode"] = _cameraMode,
                ["shot"] = camera.Shot,
                ["source"] = camera.Source,
                ["prefab"] = camera.Prefab != null ? new JValue(camera.Prefab)
                    : JValue.CreateNull(),
                ["variants"] = camera.Variants,
                ["player_cameras"] = camera.PlayerCameras,
                ["clearance"] = Math.Round(camera.Clearance, 2),
                ["anchor_m"] = Math.Round(camera.AnchorMetres, 2),
                ["reason"] = camera.Reason != null ? new JValue(camera.Reason)
                    : JValue.CreateNull(),
                ["position"] = new JArray(
                    Math.Round(camera.Position.x, 2),
                    Math.Round(camera.Position.y, 2),
                    Math.Round(camera.Position.z, 2))
            },
            ["field"] = new JObject
            {
                ["motion_ready"] = _field.MotionReadyCount,
                ["pose_error_m"] = Math.Round(_field.MaxPoseError, 4),
                ["anim_speed_min"] = Math.Round(_field.MinAnimatorSpeed, 3),
                ["anim_speed_max"] = Math.Round(_field.MaxAnimatorSpeed, 3),
                ["far_lod"] = _field.FarLodCount,
                ["lane_span_m"] = Math.Round(_field.LaneSpanMetres, 3),
                ["lateral_step_max_m"] = Math.Round(_field.MaxLateralStepMetres, 4),
                ["missing_overrun_clips"] = _field.MissingOverrunClipCount,
                ["finish_looping"] = _field.FinishLoopingCount,
                ["finish_loop_restarts"] = _field.FinishLoopRestarts,
                ["min_finish_gap_m"] = Math.Round(_field.MinFinishGapMetres, 3),
                ["min_spacing_m"] = Math.Round(_field.MinimumSpacing(), 3),
                ["clip_warnings"] = BuildClipWarnings()
            },
            ["audio"] = new JObject
            {
                ["cue"] = _audio.CurrentCue != null
                    ? new JValue(_audio.CurrentCue)
                    : JValue.CreateNull(),
                ["muted"] = _audio.Muted,
                ["muted_reason"] = _audio.MutedReason != null
                    ? new JValue(_audio.MutedReason)
                    : JValue.CreateNull(),
                ["volume"] = Math.Round(_audio.Volume, 3),
                ["pattern"] = _audio.PatternId > 0
                    ? new JValue(_audio.PatternId)
                    : JValue.CreateNull(),
                ["segment"] = _audio.Segment,
                ["segments"] = _audio.SegmentCount,
                ["phase"] = _audio.StageName,
                ["switches"] = _audio.SwitchCount,
                ["last_switch_pos_ms"] = Math.Round(_audio.LastSwitchPosMs, 3),
                ["active_sources"] = _audio.ActiveSourceCount,
                ["late_race"] = _audio.LateRaceStarted,
                ["late_race_section"] = _audio.LateRaceSection,
                ["fanfare_played"] = _audio.FanfarePlayed
            },
            ["graphics"] = BuildGraphicsBlock()
        };
        if (closed) message["closed"] = true;
        if (_finished) message["result"] = BuildResult();
        _reportedAudioCue = _audio.CurrentCue;
        _reportedCameraShot = camera.Shot;
        Send(message);
    }

    /// <summary>
    /// The Phase 5B result block: what the board shows and the ranking it was built from. Only
    /// emitted while the field is finished, so mid-race states stay small.
    /// </summary>
    private JObject BuildResult()
    {
        var entries = new JArray();
        if (_resultRows != null)
        {
            for (int index = 0; index < _resultRows.Length; index++)
            {
                UmaYuRaceResult.Row row = _resultRows[index];
                entries.Add(new JObject
                {
                    ["slot"] = row.Slot,
                    ["order"] = row.Order,
                    ["name"] = row.Name,
                    ["time_secs"] = Math.Round(row.TimeSecs, 3),
                    ["game_time_secs"] = Math.Round(row.GameTimeSecs, 3),
                    ["gap_secs"] = Math.Round(row.GapSecs, 3),
                    ["is_player"] = row.IsPlayer
                });
            }
        }

        UmaYuRaceAssets.TrackInfo trackInfo = _scene.Assets.FindTrack(_load.TrackId);
        return new JObject
        {
            ["shown"] = _resultVisible && _result.IsVisible,
            ["open"] = _resultShown,
            ["available"] = _resultRows != null,
            ["source"] = "canvas",
            ["board_type"] = trackInfo != null ? trackInfo.ResultBoardType : 0,
            ["overrun_result_type"] = trackInfo != null ? trackInfo.OverrunResultType : 0,
            ["run_out_cap_m"] = UmaYuRaceField.RunOutMetres,
            ["run_out_max_m"] = Math.Round(_field.MaxRunOut, 3),
            ["entries"] = entries
        };
    }

    private JArray BuildClipWarnings()
    {
        var warnings = new JArray();
        foreach (string warning in _field.ClipWarnings) warnings.Add(warning);
        return warnings;
    }

    private static void Send(JObject message)
    {
        if (UmaYuIpcServer.Instance != null)
        {
            UmaYuIpcServer.Instance.SendEventToClient(message);
        }
    }

    private string PhaseName()
    {
        switch (_phase)
        {
            case RacePhase.Loading: return "loading";
            case RacePhase.Ready: return "ready";
            case RacePhase.Playing: return "playing";
            case RacePhase.Paused: return "paused";
            case RacePhase.Finished: return "finished";
            case RacePhase.Closed: return "closed";
            default: return "idle";
        }
    }

    private static bool IsValidSessionId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64) return false;
        if (!id.StartsWith("r3d-", StringComparison.Ordinal)) return false;
        string[] parts = id.Substring(4).Split('-');
        return parts.Length == 2 && IsDigits(parts[0]) && IsDigits(parts[1]);
    }

    private static bool IsDigits(string text)
    {
        if (text.Length == 0) return false;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] < '0' || text[i] > '9') return false;
        }
        return true;
    }

    private static bool TryInt(JObject obj, string name, int min, int max,
        out int value, out RaceError? error)
    {
        value = 0;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = Bad("missing " + name);
            return false;
        }
        if (token.Type != JTokenType.Integer)
        {
            error = Bad("bad " + name);
            return false;
        }
        long raw = token.Value<long>();
        if (raw < min || raw > max)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = (int)raw;
        error = null;
        return true;
    }

    private static bool TryOptionalInt(JObject obj, string name, int min, int max,
        int fallback, out int value, out RaceError? error)
    {
        value = fallback;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = null;
            return true;
        }
        if (token.Type != JTokenType.Integer)
        {
            error = Bad("bad " + name);
            return false;
        }
        long raw = token.Value<long>();
        if (raw < min || raw > max)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = (int)raw;
        error = null;
        return true;
    }

    private static bool TryNumber(JObject obj, string name, double min, double max,
        out double value, out RaceError? error)
    {
        value = 0;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = Bad("missing " + name);
            return false;
        }
        if (token.Type != JTokenType.Integer && token.Type != JTokenType.Float)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = token.Value<double>();
        if (double.IsNaN(value) || double.IsInfinity(value) || value < min || value > max)
        {
            error = Bad("bad " + name);
            return false;
        }
        error = null;
        return true;
    }

    private static bool TryOptionalNumber(JObject obj, string name, double min, double max,
        double fallback, out double value, out RaceError? error)
    {
        value = fallback;
        if (obj[name] == null || obj[name].Type == JTokenType.Null)
        {
            error = null;
            return true;
        }
        return TryNumber(obj, name, min, max, out value, out error);
    }

    private static bool TryBool(JObject obj, string name, out bool value, out RaceError? error)
    {
        value = false;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = Bad("missing " + name);
            return false;
        }
        if (token.Type != JTokenType.Boolean)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = token.Value<bool>();
        error = null;
        return true;
    }

    private static bool TryOptionalBool(JObject obj, string name, bool fallback,
        out bool value, out RaceError? error)
    {
        value = fallback;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = null;
            return true;
        }
        if (token.Type != JTokenType.Boolean)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = token.Value<bool>();
        error = null;
        return true;
    }

    /// <summary>
    /// Reads an optional display string. An absent or null value yields null; a value that is not a
    /// string, is blank, or exceeds <paramref name="maxLength"/> characters is rejected, so the
    /// intro card and the result header can never show a truncated or non-text label.
    /// </summary>
    private static bool TryOptionalDisplayString(JObject obj, string name, int maxLength,
        out string value, out RaceError? error)
    {
        value = null;
        JToken token = obj[name];
        if (token == null || token.Type == JTokenType.Null)
        {
            error = null;
            return true;
        }
        if (token.Type != JTokenType.String)
        {
            error = Bad("bad " + name);
            return false;
        }
        string text = token.Value<string>();
        if (string.IsNullOrEmpty(text) || text.Length > maxLength)
        {
            error = Bad("bad " + name);
            return false;
        }
        value = text;
        error = null;
        return true;
    }

    private static bool TryOptionalUiString(JObject obj, string name, out string value,
        out RaceError? error)
    {
        return TryOptionalDisplayString(obj, name, 32, out value, out error);
    }

    private static bool TryRequiredEnum(JObject obj, string name, string[] allowed,
        out string value, out RaceError? error)
    {
        value = null;
        JToken token = obj[name];
        if (token == null || token.Type != JTokenType.String)
        {
            error = Bad("bad " + name);
            return false;
        }
        string text = token.Value<string>();
        for (int i = 0; i < allowed.Length; i++)
        {
            if (allowed[i] != text) continue;
            value = text;
            error = null;
            return true;
        }
        error = Bad("bad " + name);
        return false;
    }

    private static bool TryOptionalEnum(JObject obj, string name, string[] allowed,
        string fallback, out string value, out RaceError? error)
    {
        value = fallback;
        if (obj[name] == null || obj[name].Type == JTokenType.Null)
        {
            error = null;
            return true;
        }
        return TryRequiredEnum(obj, name, allowed, out value, out error);
    }

    private static bool TrySamples(JObject obj, string name, int count, float min, float max,
        bool nonDecreasing, out float[] values, out RaceError? error)
    {
        values = null;
        if (!(obj[name] is JArray array) || array.Count != count)
        {
            error = Bad("bad " + name);
            return false;
        }

        var result = new float[count];
        float previous = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            JToken item = array[i];
            if (item == null
                || (item.Type != JTokenType.Integer && item.Type != JTokenType.Float))
            {
                error = Bad("bad " + name);
                return false;
            }
            float sample = item.Value<float>();
            if (float.IsNaN(sample) || float.IsInfinity(sample)
                || sample < min || sample > max)
            {
                error = Bad("bad " + name);
                return false;
            }
            if (nonDecreasing && sample < previous)
            {
                error = Bad("bad " + name);
                return false;
            }
            previous = sample;
            result[i] = sample;
        }

        values = result;
        error = null;
        return true;
    }

    /// <summary>
    /// Parses the optional `race_load.skill_names` map (contract §5.1, D22). Keys are the
    /// simulator's skill ids as decimal strings and values are their display names, each capped at
    /// 48 characters; a malformed entry is rejected like every other contract field, while an absent
    /// map simply leaves the HUD without captions.
    /// </summary>
    private static bool TrySkillNames(JObject obj, out Dictionary<int, string> names,
        out RaceError? error)
    {
        names = new Dictionary<int, string>();
        error = null;
        JToken token = obj["skill_names"];
        if (token == null || token.Type == JTokenType.Null) return true;
        if (!(token is JObject map))
        {
            error = Bad("bad skill_names");
            return false;
        }

        foreach (JProperty property in map.Properties())
        {
            if (!int.TryParse(property.Name, out int id) || id <= 0
                || property.Value.Type != JTokenType.String)
            {
                error = Bad("bad skill_names");
                return false;
            }
            string label = property.Value.Value<string>();
            if (string.IsNullOrEmpty(label) || label.Length > 48)
            {
                error = Bad("bad skill_names");
                return false;
            }
            names[id] = label;
        }
        return true;
    }

    private static bool TrySkills(JObject obj, out UmaYuRaceTrace.Skill[] skills, out RaceError? error)
    {
        skills = Array.Empty<UmaYuRaceTrace.Skill>();
        error = null;
        JToken token = obj["skills"];
        if (token == null || token.Type == JTokenType.Null) return true;
        if (!(token is JArray array))
        {
            error = Bad("bad skills");
            return false;
        }

        var result = new UmaYuRaceTrace.Skill[array.Count];
        for (int i = 0; i < array.Count; i++)
        {
            if (!(array[i] is JObject skill))
            {
                error = Bad("bad skills");
                return false;
            }
            if (!TryInt(skill, "id", 1, int.MaxValue, out int id, out error)) return false;
            if (!TryNumber(skill, "start_m", 0.0, double.MaxValue,
                    out double startM, out error)) return false;
            if (!TryNumber(skill, "end_m", -1.0, double.MaxValue,
                    out double endM, out error)) return false;
            result[i] = new UmaYuRaceTrace.Skill
            {
                Id = id,
                StartM = (float)startM,
                EndM = (float)endM
            };
        }

        skills = result;
        return true;
    }

    /// <summary>
    /// Parses the optional `course_layout` block (Phase 3C). A missing block is valid and simply
    /// leaves the track unbuilt; a malformed one is rejected like every other contract field.
    /// </summary>
    private static bool TryLayout(JObject message, int distance,
        out UmaYuRaceTrack.Layout layout, out RaceError? error)
    {
        layout = null;
        error = null;
        JToken token = message["course_layout"];
        if (token == null || token.Type == JTokenType.Null) return true;
        if (!(token is JObject obj))
        {
            error = Bad("bad course_layout");
            return false;
        }

        if (!TryNumber(obj, "distance", 1000.0, 3600.0, out double layoutDistance, out error))
        {
            return false;
        }
        if (Math.Abs(layoutDistance - distance) > 0.5)
        {
            error = Bad("course_layout distance does not match distance");
            return false;
        }
        if (!TryNumber(obj, "horse_lane", 0.1, 2.0, out double horseLane, out error)) return false;
        if (!TryNumber(obj, "max_lane_distance", 0.5, 1000.0,
                out double maxLane, out error)) return false;
        // `race_course_set.turn` is 1 right, 2 left, 3 straight, 4 outer-to-inner; a layout that
        // carries any other value is treated as straight.
        if (!TryOptionalInt(obj, "turn", 0, 4, 0, out int turn, out error)) return false;

        layout = new UmaYuRaceTrack.Layout
        {
            Distance = (float)layoutDistance,
            HorseLane = (float)horseLane,
            MaxLaneDistance = (float)maxLane,
            Turn = turn
        };
        if (!TrySections(obj["corners"], layoutDistance, true, layout.Corners, out error))
        {
            return false;
        }
        if (!TrySections(obj["straights"], layoutDistance, false, layout.Straights, out error))
        {
            return false;
        }
        return TrySlopes(obj["slopes"], layoutDistance, layout.Slopes, out error);
    }

    private static bool TrySections(JToken token, double distance, bool corner,
        List<UmaYuRaceTrack.Section> target, out RaceError? error)
    {
        error = null;
        if (token == null || token.Type == JTokenType.Null) return true;
        if (!(token is JArray array) || array.Count > 64)
        {
            error = Bad("bad course_layout sections");
            return false;
        }
        for (int index = 0; index < array.Count; index++)
        {
            if (!(array[index] is JObject section))
            {
                error = Bad("bad course_layout section " + index);
                return false;
            }
            if (!TryNumber(section, "start", 0.0, distance,
                    out double start, out error)) return false;
            var parsed = new UmaYuRaceTrack.Section { Start = (float)start };
            if (corner)
            {
                if (!TryNumber(section, "length", 0.001, distance,
                        out double length, out error)) return false;
                parsed.Length = (float)length;
            }
            else
            {
                if (!TryNumber(section, "end", 0.001, distance,
                        out double end, out error)) return false;
                if (end <= start)
                {
                    error = Bad("bad course_layout straight " + index);
                    return false;
                }
                parsed.End = (float)end;
            }
            target.Add(parsed);
        }
        return true;
    }

    private static bool TrySlopes(JToken token, double distance,
        List<UmaYuRaceTrack.Slope> target, out RaceError? error)
    {
        error = null;
        if (token == null || token.Type == JTokenType.Null) return true;
        if (!(token is JArray array) || array.Count > 64)
        {
            error = Bad("bad course_layout slopes");
            return false;
        }
        for (int index = 0; index < array.Count; index++)
        {
            if (!(array[index] is JObject slope))
            {
                error = Bad("bad course_layout slope " + index);
                return false;
            }
            if (!TryNumber(slope, "start", 0.0, distance,
                    out double start, out error)) return false;
            if (!TryNumber(slope, "length", 0.001, distance,
                    out double length, out error)) return false;
            if (!TryNumber(slope, "slope", -100000.0, 100000.0,
                    out double value, out error)) return false;
            target.Add(new UmaYuRaceTrack.Slope
            {
                Start = (float)start,
                Length = (float)length,
                Value = (float)value
            });
        }
        return true;
    }

    private static RaceError Bad(string message)
    {
        return new RaceError { Code = "bad_request", Message = message };
    }

    private static RaceError Error(string code, string message)
    {
        return new RaceError { Code = code, Message = message };
    }
}
