using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using UnityEngine;

/// <summary>
/// Builds the race field: loads one <see cref="UmaContainerCharacter"/> per `race_load.umas[]`
/// entry through <see cref="UmaViewerBuilder"/>, places them on the start-gate stalls from
/// <see cref="UmaYuRaceTrack.GateSlotPose"/> and plays the authored gate idle clip
/// (`3d/motion/racegate/body/type{NN}/anm_gat_type{NN}_idle*`).
///
/// Loading is stepped by the caller one character per frame, so the window keeps rendering while
/// an 18-uma field is assembled. Every slot reports its own failure instead of throwing: a dress
/// whose body prefab is missing falls back to the character's default body, and a slot that still
/// cannot load is recorded in <see cref="Failures"/> for `evt:race_ready`.
///
/// The field owns the visual presentation of a trace, never its physics. The simulator's
/// `gate_lane` can repeat across slots under `sync_rng`, so each character is given a distinct
/// visual stall, fans from that stall onto its traced lane over the opening metres, and is pushed
/// apart from an overlapping neighbour by a bounded visual-only offset that a damped, speed-limited
/// lane state follows. `pos[t]`, the finish order and every value Rust reads back stay exactly what
/// the trace says.
///
/// A character past its finish time stops the run cycle, plays the authored celebration clip and
/// decelerates along the real overrun tail: the rank-1 uma keeps the longest, fastest cool-down and
/// every later finisher settles a fixed gap behind her, so the field ends as a rank-ordered parade
/// instead of one shared stopping point.
/// </summary>
public sealed class UmaYuRaceField
{
    private const string FieldRootName = "UmaYuRaceField";
    private const string GateMotionRoot = "3d/motion/racegate/body/";
    private const string RunMotionRoot = "3d/motion/racemain/body/";
    private const string DefaultMotionRoot = "3d/motion/racemain/_default/";
    private const string GateIdleVariants = "abcd";

    /// <summary>Speed the authored run cycle is played at 1:1 (the same pace the sim estimates).</summary>
    private const float ReferenceSpeedMps = 16f;

    /// <summary>Animator speed clamp from Plan 1 Phase 4B.</summary>
    private const float MinRunAnimatorSpeed = 0.6f;
    private const float MaxRunAnimatorSpeed = 1.8f;

    /// <summary>Camera distance hysteresis for the `run_far_plus` level-of-detail clip.</summary>
    private const float FarLodEnterMetres = 40f;
    private const float FarLodExitMetres = 32f;

    /// <summary>
    /// Speed a runner still carries across the finish line, in m/s. It is the pace the authored run
    /// cycle is played at (<see cref="ReferenceSpeedMps"/>), so the overrun begins at the speed the
    /// race ended with instead of snapping to a trot on the line.
    /// </summary>
    private const float OverrunEntrySpeedMps = ReferenceSpeedMps;

    /// <summary>Time the overrun spends shedding the race pace down to the celebration trot.</summary>
    private const float OverrunShedSeconds = 2f;

    /// <summary>Time a finished runner holds her celebration trot before cooling down.</summary>
    private const float OverrunJogSeconds = 10f;

    /// <summary>Time the cool-down takes to bring a runner from her trot to a standstill.</summary>
    private const float OverrunCoolDownSeconds = 6f;

    /// <summary>
    /// Seconds of the cool-down profile that scale with the settled trot speed. The settled distance
    /// of a rank is `trot * this + <see cref="OverrunEntrySpeedMps"/> * OverrunShedSeconds / 2`.
    /// </summary>
    private const float OverrunSettleSeconds = OverrunShedSeconds * 0.5f
        + OverrunJogSeconds + OverrunCoolDownSeconds * 0.5f;

    /// <summary>
    /// Celebration trot of the winning runner, in m/s. Every later finisher trots a little slower,
    /// which is what settles the field into a rank-ordered parade instead of one shared point.
    /// </summary>
    private const float OverrunLeadJogSpeedMps = 5.6f;

    /// <summary>
    /// Longitudinal gap the settled parade keeps between two adjacent finishing ranks, in metres.
    /// The per-rank trot drop is derived from it (see <see cref="OverrunJogSpeedFor"/>), so the row
    /// spacing is the authored number and the speed follows from it.
    /// </summary>
    private const float OverrunRankSpacingMetres = 2.2f;

    /// <summary>Slowest trot a back-marker may cool down at, so a large field cannot walk backwards.</summary>
    private const float OverrunMinJogSpeedMps = 1.6f;

    /// <summary>
    /// Metres of the authored overrun tail a settled rank keeps clear, so a short tail can never
    /// draw two runners on its clamped last sample.
    /// </summary>
    private const float OverrunTailMarginMetres = 6f;

    /// <summary>
    /// Longest distance a finished uma travels past the line: the winning rank's settled cool-down
    /// point. The camera's winner-shot fallback reads the same profile.
    /// </summary>
    public const float RunOutMetres = OverrunLeadJogSpeedMps * OverrunSettleSeconds
        + OverrunEntrySpeedMps * OverrunShedSeconds * 0.5f;

    /// <summary>Lateral clearance kept between two runners that have both finished, in metres.</summary>
    private const float PostRaceSeparationMetres = 1.15f;

    /// <summary>Longitudinal span over which the post-race clearance decays to zero, in metres.</summary>
    private const float PostRaceOverlapFadeMetres = 3.4f;

    /// <summary>
    /// Metres past the finish line after <paramref name="seconds"/> of a cool-down that settles at
    /// <paramref name="jogSpeed"/>: shed the race pace under a constant deceleration, hold the
    /// celebration trot, then ease to a standstill. Closed form, so a seek lands exactly where the
    /// running clock would have taken the same runner.
    /// </summary>
    private static float OverrunDistance(float seconds, float jogSpeed)
    {
        float time = Mathf.Max(0f, seconds);

        float shed = Mathf.Min(time, OverrunShedSeconds);
        float distance = OverrunEntrySpeedMps * shed
            + (jogSpeed - OverrunEntrySpeedMps) * shed * shed / (2f * OverrunShedSeconds);
        if (time <= OverrunShedSeconds) return distance;

        float jog = Mathf.Min(time - OverrunShedSeconds, OverrunJogSeconds);
        distance += jogSpeed * jog;
        if (time <= OverrunShedSeconds + OverrunJogSeconds) return distance;

        float cool = Mathf.Min(time - OverrunShedSeconds - OverrunJogSeconds,
            OverrunCoolDownSeconds);
        float eased = cool / OverrunCoolDownSeconds;
        return distance + jogSpeed * (cool - OverrunCoolDownSeconds
            * (eased * eased * eased - 0.5f * eased * eased * eased * eased));
    }

    /// <summary>
    /// Celebration trot of one finishing rank, in m/s. Rank 1 keeps
    /// <see cref="OverrunLeadJogSpeedMps"/>; each later rank sheds
    /// <see cref="OverrunRankSpacingMetres"/> divided by <see cref="OverrunSettleSeconds"/>, which is
    /// the settled distance that gap costs, so the parade spacing is exact and independent of how
    /// many runners finished.
    /// </summary>
    private static float OverrunJogSpeedFor(int order)
    {
        int rank = Mathf.Max(1, order);
        float jog = OverrunLeadJogSpeedMps
            - (rank - 1) * OverrunRankSpacingMetres / OverrunSettleSeconds;
        return Mathf.Max(OverrunMinJogSpeedMps, jog);
    }

    /// <summary>
    /// Metres the winning rank travels past the line after <paramref name="seconds"/>: the same
    /// cool-down the field animates, exposed so the camera's winner shot follows one profile
    /// instead of a second estimate.
    /// </summary>
    public static float RunOutFor(float seconds)
    {
        return OverrunDistance(seconds, OverrunLeadJogSpeedMps);
    }

    /// <summary>Distance over which a character blends from its stall onto its traced lane.</summary>
    private const float GateBlendMetres = 105f;

    /// <summary>Smallest lateral gap the visual de-overlap pass keeps between two runners, in metres.</summary>
    private const float LateralSeparationMetres = 0.9f;

    /// <summary>
    /// Largest visual lateral offset the de-overlap pass may apply from the lane the trace asked
    /// for, in metres per side. Wide enough for a three-body chain that shares one traced lane.
    /// </summary>
    private const float MaxVisualOffsetMetres = 1f;

    /// <summary>Longitudinal gap at or below which two runners count as fully overlapping, in metres.</summary>
    private const float OverlapCoreMetres = 0.9f;

    /// <summary>Longitudinal gap at which the de-overlap weight has decayed to zero, in metres.</summary>
    private const float OverlapFadeMetres = 2.4f;

    /// <summary>Soft repulsion passes per frame; a chain of stacked runners needs more than one.</summary>
    private const int DeOverlapPasses = 5;

    /// <summary>Largest lateral push one pair may receive in one pass, in metres.</summary>
    private const float DeOverlapStepMetres = 0.22f;

    /// <summary>Smoothing time of the drawn lateral coordinate, in seconds.</summary>
    private const float LaneSmoothTime = 0.18f;

    /// <summary>
    /// Fastest a runner may slide sideways, in metres per second. This is the hard bound that makes
    /// a single-frame lateral teleport impossible even when the solver target jumps.
    /// </summary>
    private const float MaxLaneSpeedMps = 3.6f;

    /// <summary>Race-clock jump that counts as a seek, so the drawn lanes snap instead of sliding.</summary>
    private const float SeekSnapMs = 250f;

    /// <summary>Largest heading lead a lane change may add to the track tangent, in degrees.</summary>
    private const float MaxHeadingYawDeg = 18f;

    /// <summary>Time the heading lead needs to reach a new target, in seconds.</summary>
    private const float HeadingYawTime = 0.35f;

    /// <summary>Largest inward roll from a bend or a lane change, in degrees.</summary>
    private const float MaxBankDeg = 8f;

    /// <summary>Roll a runner leans into a bend with, in degrees.</summary>
    private const float TurnBankDeg = 4.5f;

    /// <summary>Smoothing time of the roll, in seconds.</summary>
    private const float BankSmoothTime = 0.3f;

    /// <summary>Clip crossfade used for every Gate -> Start -> Run -> Finish swap, in seconds.</summary>
    private const float MotionCrossfadeSeconds = 0.18f;

    /// <summary>Rate the run cycle's animator speed ramps at out of the gate, in speed units per second.</summary>
    private const float AnimatorSpeedRampPerSecond = 3.2f;

    /// <summary>
    /// Typed body directory the manifest settles on when a running type ships no clips of its own.
    /// Every installed body ships `type01`, so this is the documented last link of the fallback
    /// chain rather than a per-character exception.
    /// </summary>
    private const int FallbackBodyType = 1;

    /// <summary>
    /// Lateral suffix chains. Typed entries always carry `_l`/`_r`, while the shared `_default`
    /// overrun family carries neither (measured from the install's own asset list), so the chain
    /// ends with the bare family name and every root resolves with one uniform walk.
    /// </summary>
    private static readonly string[] WaveSuffixesRight = { "_r", "_l", string.Empty };

    private static readonly string[] WaveSuffixesLeft = { "_l", "_r", string.Empty };

    /// <summary>Suffix chain for the families that have no lateral variants.</summary>
    private static readonly string[] NoWaveSuffix = { string.Empty };

    /// <summary>Run clip families, in the order Phase 1A found them per body type.</summary>
    private static readonly string[] RunFamilies =
        { "run02_base", "run03_base", "run05_base", "run04" };

    /// <summary>
    /// Start families. The first move off the gate is authored per lead foot, so even and odd
    /// slots leave on different feet and the field does not break as one synchronized block.
    /// </summary>
    private static readonly string[] StartFamiliesEven =
        { "start_go_l", "start_go_r", "start_set_l", "start_loop_l" };

    private static readonly string[] StartFamiliesOdd =
        { "start_go_r", "start_go_l", "start_set_l", "start_loop_l" };

    private static readonly string[] FarFamilies = { "run_far_plus" };

    /// <summary>
    /// Generic post-finish families. `overrun01` ships only a loop (there is no `overrun01_start`
    /// anywhere in the install), so the trot transition comes from `overrun02` or `overrun03`.
    /// </summary>
    private static readonly string[] OverrunStartFamilies = { "overrun02_start", "overrun03_start" };

    private static readonly string[] OverrunLoopFamilies =
        { "overrun02_loop", "overrun01_loop", "overrun03_loop" };

    /// <summary>
    /// Winner celebration family. Only the `_default` root ships `overrunfinishorder_*`, and it
    /// carries no lateral suffix, so this pair resolves through the bare-name link.
    /// </summary>
    private static readonly string[] WinnerStartFamilies = { "overrunfinishorder_start" };

    private static readonly string[] WinnerLoopFamilies = { "overrunfinishorder_loop" };

    private enum MotionPhase
    {
        Gate,
        Start,
        Run,
        Finish
    }

    /// <summary>Which authored clip of a finishing runner's ceremony is playing.</summary>
    private enum FinishStage
    {
        /// <summary>No finish clip resolved, or a seek put the runner back into the race.</summary>
        None,
        /// <summary>The authored one-shot (`overrunNN_start` / `overrunfinishorder_start`).</summary>
        Start,
        /// <summary>The authored loop (`overrunNN_loop` / `overrunfinishorder_loop`).</summary>
        Loop
    }

    /// <summary>One slot from `race_load.umas[]`; stats stay in Rust because it owns the sim.</summary>
    public sealed class Entry
    {
        public int Slot;
        public int CharaId;
        public int DressId;
        public int HeadId;
        public string Name;
    }

    private sealed class Character
    {
        public Entry Source;
        public GameObject Root;
        public UmaContainerCharacter Container;
        /// <summary>Lane the simulator drew for this uma; may repeat across slots under `sync_rng`.</summary>
        public int GateLane;
        /// <summary>Gate stall this character is drawn in: always unique across the field.</summary>
        public int VisualStall;
        public bool HasTraceLane;
        public int RunningType;
        public bool Loaded;
        /// <summary>True once one authored clip has been played, so later swaps never rebind.</summary>
        public bool AnimatorInitialised;
        public readonly List<UmaDatabaseEntry> Bundles = new List<UmaDatabaseEntry>();
        public UmaYuRaceTrace Trace;
        public MotionPhase Motion = MotionPhase.Gate;
        public AnimationClip GateClip;
        public AnimationClip StartClip;
        public AnimationClip RunClip;
        public AnimationClip FarRunClip;
        public AnimationClip OverrunClip;
        public AnimationClip OverrunLoopClip;
        public AnimationClip WinnerClip;
        public AnimationClip WinnerLoopClip;
        public float StartClipMs;
        /// <summary>
        /// Wall clock since this runner's own finish, in seconds: the race clock past her finish
        /// time plus the controller's post-finish clock, so it keeps advancing after the whole
        /// field is marked finished and the race clock freezes.
        /// </summary>
        public float FinishElapsedSecs;
        /// <summary>Which finish clip is playing; <see cref="FinishStage.None"/> outside the ceremony.</summary>
        public FinishStage Finish;
        /// <summary>Length of her finish transition clip, in milliseconds.</summary>
        public float FinishStartMs;
        /// <summary>Loop clip of her finish family; null when the body ships only the transition.</summary>
        public AnimationClip FinishLoopClip;
        /// <summary>Times the loop clip had to be restarted because Mecanim held its last frame.</summary>
        public int LoopRestarts;
        /// <summary>True when the manifest resolved no finish clip for this body at all.</summary>
        public bool MissingFinishClip;
        public float AnimatorSpeed = 1f;
        public bool FarLod;
        public float RunOut;
        /// <summary>Course metres this runner was last drawn at (the overrun point once finished).</summary>
        public float DrawnMetres;
        /// <summary>Lateral coordinate actually drawn this frame, in metres from the lane-0 rail.</summary>
        public float VisualLane;
        /// <summary>Rate of change of <see cref="VisualLane"/>, in metres per second.</summary>
        public float VisualLaneVelocity;
        public bool VisualLaneReady;
        /// <summary>Heading lead from the current lane change, in degrees about world up.</summary>
        public float HeadingYaw;
        /// <summary>Inward roll from the current bend or lane change, in degrees about forward.</summary>
        public float Bank;
        public float BankVelocity;
        /// <summary>Normalised start phase of this slot's run cycle, so 18 runners are not clones.</summary>
        public float RunPhase;
        /// <summary>True while the alternate animator state (`motion_1`) holds the current clip.</summary>
        public bool MotionSlotB;
    }

    /// <summary>One character's sampled state for a single pose pass.</summary>
    private struct PoseState
    {
        public Character Character;
        public float Pos;
        public float Speed;
        public bool Finished;
        /// <summary>Lane the trace (blended with the gate stall) asked for, before de-overlap.</summary>
        public float Lanes;
        /// <summary>De-overlapped lane target; the drawn lane eases toward it at a bounded speed.</summary>
        public float LaneMetres;
    }

    private readonly List<Character> _characters = new List<Character>();
    private readonly List<PoseState> _poses = new List<PoseState>();
    private UmaYuRaceShadows _shadows;
    private readonly List<string> _failures = new List<string>();
    private readonly List<string> _notes = new List<string>();
    private readonly List<string> _clipWarnings = new List<string>();
    private GameObject _root;
    private UmaYuRaceTrack _track;
    private int _next;
    private int _loaded;
    private int _idleCount;
    private int _motionReady;
    private int _farLodCount;
    private float _maxPoseError;
    private float _maxRunOut;
    private float _minFinishGap;
    private int _missingOverrun;
    private int _finishLooping;
    private int _loopRestarts;
    private float _minAnimatorSpeed;
    private float _maxAnimatorSpeed;
    private float _maxLateralStep;
    private float _laneSpan;
    private float _lastPosMs = float.NaN;

    /// <summary>True while slots are still waiting for their character.</summary>
    public bool IsLoading => _next < _characters.Count;

    /// <summary>Slots that produced a body and a head.</summary>
    public int LoadedCount => _loaded;

    /// <summary>Loaded slots that also found and started their gate idle clip.</summary>
    public int IdleCount => _idleCount;

    /// <summary>Loaded slots whose run-cycle clip resolved (from the body type or `_default`).</summary>
    public int MotionReadyCount => _motionReady;

    /// <summary>Running characters currently on the distance `run_far_plus` clip.</summary>
    public int FarLodCount => _farLodCount;

    /// <summary>Largest position error between a posed character and `Track.PoseAt`, in metres.</summary>
    public float MaxPoseError => _maxPoseError;

    /// <summary>Longest trot-out distance any finished uma travelled past the line, in metres.</summary>
    public float MaxRunOut => _maxRunOut;

    /// <summary>
    /// Smallest longitudinal gap between two runners that are both past the line, in metres. Zero
    /// while fewer than two have finished. `evt:race_state` reports it as `field.min_finish_gap_m`:
    /// a value near zero after the celebration is the old single-point pile-up.
    /// </summary>
    public float MinFinishGapMetres => _minFinishGap;

    /// <summary>
    /// Slots whose body shipped no finish clip in any fallback root, i.e. would freeze in their
    /// last running frame. Reported as `field.missing_overrun_clips`; it must stay 0.
    /// </summary>
    public int MissingOverrunClipCount => _missingOverrun;

    /// <summary>
    /// Finished runners currently playing their authored looping celebration clip. Reported as
    /// `field.finish_looping`; it has to equal the number of runners past the line, otherwise a
    /// body is still holding its transition's last frame.
    /// </summary>
    public int FinishLoopingCount => _finishLooping;

    /// <summary>
    /// Most times any one runner's loop clip had to be restarted because Mecanim held its last
    /// frame, i.e. the authored clip is not flagged as looping. Reported as
    /// `field.finish_loop_restarts`.
    /// </summary>
    public int FinishLoopRestarts => _loopRestarts;

    /// <summary>Slowest animator speed among running characters in the last pose update.</summary>
    public float MinAnimatorSpeed => _minAnimatorSpeed;

    /// <summary>Fastest animator speed among running characters in the last pose update.</summary>
    public float MaxAnimatorSpeed => _maxAnimatorSpeed;

    /// <summary>
    /// Largest single-frame change of the drawn lateral coordinate in the last pose update, in
    /// metres. `evt:race_state` reports it as `field.lateral_step_max_m`: it stays bounded by the
    /// lateral speed limit, so a value that jumps is a lateral teleport.
    /// </summary>
    public float MaxLateralStepMetres => _maxLateralStep;

    /// <summary>
    /// Spread of the drawn lateral coordinates across the posed field, in metres. Reported as
    /// `field.lane_span_m`; it is what proves the trace lane is read as metres instead of being
    /// multiplied by the lane width a second time.
    /// </summary>
    public float LaneSpanMetres => _laneSpan;

    /// <summary>Motion families that could not be resolved for a body type, one line per slot.</summary>
    public IReadOnlyList<string> ClipWarnings => _clipWarnings;

    /// <summary>Slots that could not be built at all.</summary>
    public int FailedCount => _failures.Count;

    /// <summary>Expected number of characters in this field.</summary>
    public int Count => _characters.Count;

    /// <summary>Fraction of the field already processed, in 0..1.</summary>
    public float Progress => _characters.Count == 0 ? 1f : (float)_next / _characters.Count;

    /// <summary>Per-slot failures, prefixed with the slot number.</summary>
    public IReadOnlyList<string> Failures => _failures;

    /// <summary>Fallbacks taken while resolving outfits (default body instead of the request).</summary>
    public IReadOnlyList<string> Notes => _notes;

    /// <summary>One-line field summary used by `evt:race_progress` and the ready event.</summary>
    public string Describe()
    {
        string text = _loaded + "/" + _characters.Count + " loaded";
        if (_failures.Count > 0) text += ", " + _failures.Count + " failed";
        return text;
    }

    /// <summary>
    /// Starts a new field: drops the previous characters and their bundles, then queues `umas`.
    /// Every character is given a distinct visual stall up front, because the field is drawn before
    /// the traces arrive and two umas must never be assembled inside one stall. Nothing loads until
    /// <see cref="Step"/> is called.
    /// </summary>
    public void Begin(Entry[] umas, UmaYuRaceTrack track, Transform parent)
    {
        Close();

        _track = track;
        _root = new GameObject(FieldRootName);
        if (parent != null) _root.transform.SetParent(parent, false);

        if (umas != null)
        {
            for (int index = 0; index < umas.Length; index++)
            {
                Entry source = umas[index];
                if (source == null) continue;
                _characters.Add(new Character
                {
                    Source = source,
                    GateLane = Mathf.Clamp(source.Slot, 0, UmaYuRaceTrack.GateSlots - 1)
                });
            }
        }

        AssignVisualStalls();

        // Race characters stand at the gate; eye tracking would need a main camera, which the race
        // world does not own (the race camera is not tagged MainCamera).
        if (UmaViewerUI.Instance != null)
        {
            UmaViewerUI.Instance.ModelSettings.SetEyeTrackingEnable(false);
        }
    }

    /// <summary>Processes the next pending slot. One call per frame keeps the load progressive.</summary>
    public void Step()
    {
        if (!IsLoading) return;

        Character character = _characters[_next++];
        try
        {
            LoadCharacter(character);
        }
        catch (Exception exception)
        {
            Debug.LogWarning("[race] field slot " + character.Source.Slot + " failed: "
                + exception.Message);
            Discard(character);
            Fail(character, exception.Message);
        }
    }

    /// <summary>
    /// Moves the visual stall of `slot` onto the lane the trace reported. Under `sync_rng` every
    /// slot can draw the same `gate_lane`, so the reported lane is kept when it is still free and
    /// otherwise the character stays in the stall it already had; <see cref="AssignVisualStalls"/>
    /// then re-resolves the rest of the field so no two stalls collide.
    /// </summary>
    public void SetGateLane(int slot, int gateLane)
    {
        Character character = FindCharacter(slot);
        if (character == null || !character.Loaded) return;

        int lane = Mathf.Clamp(gateLane, 0, UmaYuRaceTrack.GateSlots - 1);
        character.GateLane = lane;
        character.HasTraceLane = true;
        RelayoutGate();
    }

    /// <summary>
    /// Gives every loaded-or-pending character a stall no other character holds. Traced lanes win
    /// in slot order while they are free, so a field whose lanes are already unique keeps the
    /// simulator's own draw; a colliding lane and every untouched slot then fill the remaining
    /// stalls in slot order. A field of at most 18 umas therefore always has 18 distinct stalls.
    /// </summary>
    private void AssignVisualStalls()
    {
        var taken = new bool[UmaYuRaceTrack.GateSlots];
        for (int index = 0; index < _characters.Count; index++)
        {
            _characters[index].VisualStall = -1;
        }
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            if (!character.HasTraceLane) continue;
            if (taken[character.GateLane]) continue;
            taken[character.GateLane] = true;
            character.VisualStall = character.GateLane;
        }

        int cursor = 0;
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            if (character.VisualStall >= 0) continue;

            while (cursor < taken.Length && taken[cursor]) cursor++;
            if (cursor >= taken.Length) break;
            taken[cursor] = true;
            character.VisualStall = cursor;
        }
    }

    /// <summary>
    /// Installs the trace the race computed for `slot`. From then on <see cref="ApplyTime"/> drives
    /// the character's position, lane and run clip; before that it holds the gate pose.
    /// </summary>
    public void SetTrace(int slot, UmaYuRaceTrace trace)
    {
        Character character = FindCharacter(slot);
        if (character == null || !character.Loaded || trace == null) return;
        character.Trace = trace;
    }

    /// <summary>
    /// Poses every character for `posMs` of the race clock. Positions come from the interpolated
    /// trace and are converted through the track spline; once a character passes its finish time
    /// she sheds her race pace along <see cref="OverrunDistance"/> and settles at her rank's point
    /// in the parade a fixed gap behind the runner ahead, inside
    /// <see cref="OverrunTailMarginMetres"/> of the authored tail's end. The run clip's animator
    /// speed follows the interpolated trace speed, so motion and position stay on one clock.
    /// `started` is false while the race waits on the gate, which keeps the gate idle even at
    /// `posMs == 0`; `animate` is false only while the clock is paused, so the gate idle and the
    /// finish ceremony keep playing during the ready and finished phases instead of freezing on
    /// their first frame.
    ///
    /// <paramref name="postFinishSecs"/> is the controller's wall clock since the finish. The race
    /// clock stops on the last sample when the field is marked finished, so the overrun has to run
    /// on this timer instead: it is what keeps the whole field trotting out and the winner
    /// celebrating after the line, rather than freezing every character on the frame that finished
    /// the race. It is added to the clock term, so a live pause or a seek back into the race still
    /// repaints from the trace alone.
    ///
    /// The pass runs in four stages: sample every trace, resolve the visual-only lateral targets,
    /// ease each runner's drawn lane toward its target at a bounded speed, then pose and animate.
    /// Sampling first is what lets the de-overlap pass see the whole field at once, and keeping the
    /// lanes visual-only is what preserves D1 parity: the reported `pose_error_m` still measures the
    /// position the spline asked for, and no trace value changes.
    /// </summary>
    public void ApplyTime(float posMs, bool started, bool animate, Camera camera,
        float postFinishSecs, float deltaSeconds)
    {
        _maxPoseError = 0f;
        _farLodCount = 0;
        _maxRunOut = 0f;
        _minFinishGap = 0f;
        _finishLooping = 0;
        _minAnimatorSpeed = 0f;
        _maxAnimatorSpeed = 0f;
        _maxLateralStep = 0f;
        _laneSpan = 0f;
        if (_track == null || !_track.IsBuilt) return;

        float delta = Mathf.Clamp(deltaSeconds, 0f, 0.1f);

        // A gate hold, a first pose or a jump in the race clock (seek, replay, scrub) all mean the
        // drawn lanes must land on their target in one pass instead of sliding there.
        bool snapLanes = !started || float.IsNaN(_lastPosMs)
            || Mathf.Abs(posMs - _lastPosMs) > SeekSnapMs;
        _lastPosMs = posMs;

        float distance = _track.LastSummary.Distance;
        // The tail is a full lap on every installed course, so this only guards a short tail: no
        // runner is ever drawn on the tail's clamped last sample.
        float overrunCap = _track.OverrunLengthMetres > 0f
            ? Mathf.Max(0f, _track.OverrunLengthMetres - OverrunTailMarginMetres)
            : RunOutMetres;
        _poses.Clear();
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            if (!character.Loaded || character.Root == null) continue;
            if (character.Trace == null)
            {
                // The gate hold before `race_trace` arrives (and the pre-race board): the character
                // already stands on her stall, so her contact patch belongs under her root even
                // though there is no trace to sample.
                _shadows?.UpdateContact(character.Source.Slot, character.Root.transform.position);
                continue;
            }
            if (!character.Trace.TrySample(posMs, out float pos, out float lane, out float speed))
            {
                continue;
            }

            float finishMs = character.Trace.FinishTimeSecs * 1000f;
            // The controller ends the race as soon as every sampled position is past the line
            // (`AllPastFinishLine`), which can be a frame or two before the last uma's
            // `finish_time_secs` because that value carries Rust's own extrapolation. Both tests
            // must agree, or a finished race reports a character still in its run cycle.
            bool finished = started && finishMs > 0f
                && (posMs >= finishMs || pos >= distance);
            if (finished)
            {
                // The overrun is driven by the clock *and* by the controller's post-finish wall
                // clock: the clock freezes on the last sample once the field is marked finished,
                // so without the second term every character would stop dead at the line.
                character.FinishElapsedSecs = Mathf.Max(0f, posMs - finishMs) * 0.001f
                    + Mathf.Max(0f, postFinishSecs);
                // A constant trot capped at one distance walked all 18 runners onto the same
                // point. The cool-down now sheds the race pace on the line and settles each
                // finishing rank a fixed gap behind the one before it, so the field ends in a
                // rank-ordered parade instead of a pile.
                character.RunOut = Mathf.Min(
                    OverrunDistance(character.FinishElapsedSecs,
                        OverrunJogSpeedFor(character.Trace.Order)),
                    overrunCap);
                _maxRunOut = Mathf.Max(_maxRunOut, character.RunOut);
            }

            // `trace.lane` is metres from the lane-0 rail, the same unit `PoseAt` takes, so it is
            // used directly. It used to go through `LaneOffsetMetres((int)lane)`, which truncated
            // the continuous value and multiplied it by the lane width a second time: lanes froze
            // and then snapped sideways at every metre, and 18 runners were squashed into 62 % of
            // the course width.
            float laneMetres = Mathf.Clamp(lane, 0f, _track.MaxLaneMetres);

            // The gate draw can repeat under `sync_rng`, so a character leaves her own stall and
            // fans onto the lane the trace really runs in. An S-curve over the opening metres keeps
            // the merge free of the velocity corner a linear blend put at the end of the fan-out.
            float blend = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(pos / GateBlendMetres));
            if (blend < 1f)
            {
                laneMetres = Mathf.Lerp(_track.GateStallLaneMetres(character.VisualStall), laneMetres,
                    blend);
            }

            _poses.Add(new PoseState
            {
                Character = character,
                Pos = finished ? distance + character.RunOut : pos,
                Speed = speed,
                Finished = finished,
                Lanes = laneMetres,
                LaneMetres = laneMetres
            });
        }

        ResolveLateralSeparation(posMs, started);
        AdvanceVisualLanes(snapLanes, delta);
        MeasureFinishGap();

        float distanceM = _track.LastSummary.Distance;
        bool anySpeed = false;
        for (int index = 0; index < _poses.Count; index++)
        {
            PoseState state = _poses[index];
            Character character = state.Character;

            UmaYuRaceTrack.Pose pose = _track.PoseAtRunOut(state.Pos, character.VisualLane);
            float slopeMetres = Mathf.Clamp(state.Pos, 0f, distanceM);
            float pitch = state.Finished ? 0f : -Mathf.Atan(_track.SlopeAt(slopeMetres)) * Mathf.Rad2Deg;
            Quaternion rotation = Quaternion.LookRotation(pose.Forward, Vector3.up);
            if (Mathf.Abs(pitch) > 0.01f)
            {
                rotation *= Quaternion.AngleAxis(pitch, Vector3.right);
            }
            if (Mathf.Abs(character.HeadingYaw) > 0.01f)
            {
                rotation = Quaternion.AngleAxis(character.HeadingYaw, Vector3.up) * rotation;
            }
            if (Mathf.Abs(character.Bank) > 0.01f)
            {
                rotation *= Quaternion.AngleAxis(character.Bank, Vector3.forward);
            }
            character.Root.transform.SetPositionAndRotation(pose.Position, rotation);
            _maxPoseError = Mathf.Max(_maxPoseError,
                Vector3.Distance(character.Root.transform.position, pose.Position));
            character.DrawnMetres = state.Pos;
            _shadows?.UpdateContact(character.Source.Slot, pose.Position);

            UpdateMotion(character, posMs, state.Speed, started, state.Finished, animate, camera,
                delta);
            if (character.Motion == MotionPhase.Finish)
            {
                // Every runner past the line has to end up in an authored looping celebration, not
                // frozen on the transition's last frame; `field.finish_looping` counts that and
                // `field.finish_loop_restarts` proves the manual wrap actually fired.
                if (character.Finish == FinishStage.Loop) _finishLooping++;
                _loopRestarts = Mathf.Max(_loopRestarts, character.LoopRestarts);
            }
            if (character.Motion != MotionPhase.Run) continue;

            if (character.FarLod) _farLodCount++;
            if (!anySpeed)
            {
                _minAnimatorSpeed = character.AnimatorSpeed;
                anySpeed = true;
            }
            else
            {
                _minAnimatorSpeed = Mathf.Min(_minAnimatorSpeed, character.AnimatorSpeed);
            }
            _maxAnimatorSpeed = Mathf.Max(_maxAnimatorSpeed, character.AnimatorSpeed);
        }

        // A slot that produced no pose this frame (a paused replay, a seek before the traces are
        // attached) must not leave last frame's contact patch on the track.
        _shadows?.EndFrame();
    }

    /// <summary>
    /// Smallest longitudinal gap between two runners that are both past the line, in metres. The
    /// parade spacing is what proves the field is not stacking on one point; a field with fewer
    /// than two finishers reports zero.
    /// </summary>
    private void MeasureFinishGap()
    {
        float best = float.PositiveInfinity;
        int finished = 0;
        for (int first = 0; first < _poses.Count; first++)
        {
            PoseState a = _poses[first];
            if (!a.Finished) continue;
            finished++;
            for (int second = first + 1; second < _poses.Count; second++)
            {
                PoseState b = _poses[second];
                if (!b.Finished) continue;
                best = Mathf.Min(best, Mathf.Abs(b.Pos - a.Pos));
            }
        }
        _minFinishGap = finished < 2 || float.IsInfinity(best) ? 0f : best;
    }

    /// <summary>
    /// Pushes apart the lateral targets of runners that share almost the same point on the course.
    /// The push is weighted by a smooth longitudinal envelope (full inside
    /// <see cref="OverlapCoreMetres"/>, fading to zero at <see cref="OverlapFadeMetres"/>, or at
    /// <see cref="PostRaceOverlapFadeMetres"/> once both runners have finished), applied over
    /// <see cref="DeOverlapPasses"/> soft passes so a chain of stacked runners resolves instead of
    /// the single pair a one-pass solve could reach, and capped at
    /// <see cref="MaxVisualOffsetMetres"/> from the lane the trace asked for and inside the rails.
    ///
    /// Two runners on the identical lane at the identical position would have no side to push
    /// toward, so the pair breaks by visual stall order: the decision is deterministic and stable
    /// across frames, which is what keeps the field from oscillating.
    /// </summary>
    private void ResolveLateralSeparation(float posMs, bool started)
    {
        if (!started && posMs <= 0f) return;
        if (_poses.Count < 2) return;

        float laneMax = _track.MaxLaneMetres;
        for (int pass = 0; pass < DeOverlapPasses; pass++)
        {
            bool moved = false;
            for (int first = 0; first < _poses.Count; first++)
            {
                PoseState a = _poses[first];
                for (int second = first + 1; second < _poses.Count; second++)
                {
                    PoseState b = _poses[second];
                    if (b.Finished != a.Finished) continue;

                    // A finished pair stands in the parade at a wider, more comfortable spacing
                    // than the running pack, and over a longer span, so adjacent finishing ranks
                    // fan into distinct lateral lanes instead of a straight line of bodies.
                    float fade = a.Finished ? PostRaceOverlapFadeMetres : OverlapFadeMetres;
                    float clearance = a.Finished ? PostRaceSeparationMetres : LateralSeparationMetres;

                    float longitudinal = Mathf.Abs(b.Pos - a.Pos);
                    if (longitudinal >= fade) continue;

                    float weight = 1f - Mathf.Clamp01(
                        (longitudinal - OverlapCoreMetres) / (fade - OverlapCoreMetres));
                    float gap = b.LaneMetres - a.LaneMetres;
                    float missing = clearance * weight - Mathf.Abs(gap);
                    if (missing <= 0.001f) continue;

                    int sign = Mathf.Abs(gap) > 0.01f
                        ? (gap < 0f ? -1 : 1)
                        : (b.Character.VisualStall >= a.Character.VisualStall ? 1 : -1);
                    float push = Mathf.Min(missing * 0.5f, DeOverlapStepMetres);

                    a.LaneMetres = Mathf.Clamp(a.LaneMetres - push * sign,
                        Mathf.Max(0f, a.Lanes - MaxVisualOffsetMetres),
                        Mathf.Min(laneMax, a.Lanes + MaxVisualOffsetMetres));
                    b.LaneMetres = Mathf.Clamp(b.LaneMetres + push * sign,
                        Mathf.Max(0f, b.Lanes - MaxVisualOffsetMetres),
                        Mathf.Min(laneMax, b.Lanes + MaxVisualOffsetMetres));
                    _poses[first] = a;
                    _poses[second] = b;
                    moved = true;
                }
            }
            if (!moved) break;
        }
    }

    /// <summary>
    /// Eases each runner's drawn lateral coordinate toward the de-overlapped target and derives the
    /// heading lead and bank that sell the move. The drawn coordinate is persistent per character
    /// and bounded by <see cref="MaxLaneSpeedMps"/>, so no target change can ever move a body
    /// sideways in one frame. A gate hold or a seek snaps instead, because there the field has to
    /// land exactly where the trace says it is.
    ///
    /// The reported `lateral_step_max_m` and `lane_span_m` come from this pass, which is what makes
    /// the de-overlap and the unit fix measurable over the IPC state.
    /// </summary>
    private void AdvanceVisualLanes(bool snap, float deltaSeconds)
    {
        float laneMax = _track.MaxLaneMetres;
        float minLane = float.PositiveInfinity;
        float maxLane = float.NegativeInfinity;

        for (int index = 0; index < _poses.Count; index++)
        {
            PoseState state = _poses[index];
            Character character = state.Character;
            float target = Mathf.Clamp(state.LaneMetres, 0f, laneMax);

            if (snap || !character.VisualLaneReady)
            {
                character.VisualLane = target;
                character.VisualLaneVelocity = 0f;
                character.HeadingYaw = 0f;
                character.Bank = 0f;
                character.BankVelocity = 0f;
                character.VisualLaneReady = true;
            }
            else if (deltaSeconds > 0f)
            {
                float previous = character.VisualLane;
                character.VisualLane = Mathf.SmoothDamp(character.VisualLane, target,
                    ref character.VisualLaneVelocity, LaneSmoothTime, MaxLaneSpeedMps, deltaSeconds);
                _maxLateralStep = Mathf.Max(_maxLateralStep,
                    Mathf.Abs(character.VisualLane - previous));
                UpdateLean(character, state, deltaSeconds);
            }

            minLane = Mathf.Min(minLane, character.VisualLane);
            maxLane = Mathf.Max(maxLane, character.VisualLane);
        }

        if (_poses.Count > 0 && maxLane > minLane) _laneSpan = maxLane - minLane;
    }

    /// <summary>
    /// Heading lead and inward roll for one runner. The lead points her body where the lane change
    /// is taking her (`atan2(lateral speed, forward speed)`, clamped to
    /// <see cref="MaxHeadingYawDeg"/>) instead of sliding her sideways while she faces the tangent,
    /// and the roll leans into that move plus into a real bend from the course corners, so a lane
    /// change reads as a stride across instead of a crab walk.
    /// </summary>
    private void UpdateLean(Character character, PoseState state, float deltaSeconds)
    {
        int lateralSign = _track.LateralSign;
        float forwardSpeed = Mathf.Max(state.Speed, 3f);
        float yawTarget = lateralSign
            * Mathf.Atan2(character.VisualLaneVelocity, forwardSpeed) * Mathf.Rad2Deg;
        yawTarget = Mathf.Clamp(yawTarget, -MaxHeadingYawDeg, MaxHeadingYawDeg);
        character.HeadingYaw = Mathf.MoveTowards(character.HeadingYaw, yawTarget,
            MaxHeadingYawDeg / HeadingYawTime * deltaSeconds);

        float bankTarget = Mathf.Clamp(character.VisualLaneVelocity * -lateralSign,
            -MaxBankDeg, MaxBankDeg);
        if (state.Finished) bankTarget = 0f;
        else if (InCorner(state.Pos)) bankTarget += lateralSign * TurnBankDeg;
        character.Bank = Mathf.SmoothDampAngle(character.Bank, bankTarget, ref character.BankVelocity,
            BankSmoothTime, Mathf.Infinity, deltaSeconds);
    }

    /// <summary>True while `metres` sits inside one of the course's authored corners.</summary>
    private bool InCorner(float metres)
    {
        UmaYuRaceTrack.Layout layout = _track.CourseLayout;
        if (layout == null) return false;
        for (int index = 0; index < layout.Corners.Count; index++)
        {
            UmaYuRaceTrack.Section corner = layout.Corners[index];
            if (corner.Length <= 0f) continue;
            if (metres >= corner.Start && metres <= corner.Start + corner.Length) return true;
        }
        return false;
    }

    private void UpdateMotion(Character character, float posMs, float speed, bool started,
        bool finished, bool animate, Camera camera, float deltaSeconds)
    {
        MotionPhase wanted;
        if (finished)
        {
            wanted = MotionPhase.Finish;
        }
        else if (started && posMs >= character.Trace.StartDelayMs + character.StartClipMs)
        {
            wanted = MotionPhase.Run;
        }
        else if (started && posMs >= character.Trace.StartDelayMs)
        {
            wanted = MotionPhase.Start;
        }
        else
        {
            wanted = MotionPhase.Gate;
        }

        if (wanted != character.Motion)
        {
            switch (wanted)
            {
                case MotionPhase.Gate:
                    PlayClip(character, character.GateClip, false, MotionCrossfadeSeconds);
                    break;
                case MotionPhase.Start:
                    PlayClip(character, character.StartClip, false, MotionCrossfadeSeconds);
                    break;
                case MotionPhase.Run:
                {
                    // `RunPhase` starts each slot's cycle at a slightly different point, so the
                    // field's strides are not one synchronized block, and the animator speed starts
                    // at the slowest run pace so the ramp out of the gate has somewhere to climb.
                    float phaseSeconds = character.RunClip != null
                        ? character.RunPhase * character.RunClip.length
                        : 0f;
                    PlayClip(character, character.RunClip, true, MotionCrossfadeSeconds, phaseSeconds);
                    character.FarLod = false;
                    character.AnimatorSpeed = MinRunAnimatorSpeed;
                    break;
                }
                case MotionPhase.Finish:
                    BeginFinish(character);
                    break;
            }
            if (wanted != MotionPhase.Finish)
            {
                // A seek back into the race (or a replay) rewinds the ceremony, so the next finish
                // starts from the transition clip again instead of a stale loop.
                character.Finish = FinishStage.None;
                character.FinishElapsedSecs = 0f;
                character.RunOut = 0f;
            }
            character.Motion = wanted;
        }

        Animator animator = character.Container != null ? character.Container.UmaAnimator : null;
        if (animator == null) return;

        // `AnimatorSpeed` describes the run cycle only. Leaving the last run value in place made
        // `race_state.field.anim_speed_max` report a running character after the whole field had
        // finished, which reads as "still running" from the state alone.
        if (character.Motion == MotionPhase.Finish)
        {
            AdvanceFinish(character, animator, animate);
            character.AnimatorSpeed = 0f;
            return;
        }

        if (character.Motion != MotionPhase.Run)
        {
            animator.speed = animate ? 1f : 0f;
            character.AnimatorSpeed = 0f;
            return;
        }

        if (character.FarRunClip != null && character.Root != null && camera != null)
        {
            float cameraDistance = Vector3.Distance(camera.transform.position,
                character.Root.transform.position);
            if (!character.FarLod && cameraDistance > FarLodEnterMetres)
            {
                PlayClip(character, character.FarRunClip, true, MotionCrossfadeSeconds);
                character.FarLod = true;
            }
            else if (character.FarLod && cameraDistance < FarLodExitMetres)
            {
                PlayClip(character, character.RunClip, true, MotionCrossfadeSeconds);
                character.FarLod = false;
            }
        }

        // The run cycle follows the trace speed, but it climbs to it instead of jumping there, so
        // the first stride out of the gate accelerates with the body instead of starting mid-stride
        // at full pace.
        float target = Mathf.Clamp(speed / ReferenceSpeedMps, MinRunAnimatorSpeed,
            MaxRunAnimatorSpeed);
        character.AnimatorSpeed = Mathf.MoveTowards(character.AnimatorSpeed, target,
            AnimatorSpeedRampPerSecond * deltaSeconds);
        animator.speed = animate ? character.AnimatorSpeed : 0f;
    }

    /// <summary>
    /// Enters the finish ceremony. The winning rank plays her own `overrunfinishorder_*` family
    /// (the crowd-facing celebration), every other rank the generic `overrunNN_*` cool-down trot,
    /// so the two families can no longer overwrite each other on the frame the race ends. A body
    /// that ships only a loop clip goes straight into it, a body with only the transition holds its
    /// last frame, and a body with neither is counted in <see cref="MissingOverrunClipCount"/> when
    /// it loads.
    /// </summary>
    private static void BeginFinish(Character character)
    {
        bool winner = character.Trace != null && character.Trace.Order == 1;
        AnimationClip start = winner && character.WinnerClip != null
            ? character.WinnerClip
            : character.OverrunClip;
        AnimationClip loop = winner && character.WinnerLoopClip != null
            ? character.WinnerLoopClip
            : character.OverrunLoopClip;

        character.FinishLoopClip = loop;
        character.FinishStartMs = start != null ? start.length * 1000f : 0f;

        if (start != null && (loop == null
            || character.FinishElapsedSecs * 1000f < character.FinishStartMs))
        {
            PlayClip(character, start, false);
            character.Finish = FinishStage.Start;
            return;
        }
        if (loop != null)
        {
            PlayClip(character, loop, true);
            character.Finish = FinishStage.Loop;
            return;
        }
        character.Finish = FinishStage.None;
    }

    /// <summary>
    /// Drives one finished runner's ceremony: the authored transition first, then its loop, which
    /// is restarted by hand whenever Mecanim holds the last frame. The authored race clips are not
    /// flagged as looping, so a state does not wrap on its own; restarting into the alternate
    /// animator slot rewinds the clip without a `Rebind()` T-pose flash. The ceremony clock is the
    /// runner's own post-finish wall clock, so it keeps running after the race clock freezes and the
    /// last finisher of an 18-uma field reaches her waving loop as reliably as the winner.
    /// </summary>
    private static void AdvanceFinish(Character character, Animator animator, bool animate)
    {
        if (character.Finish == FinishStage.None)
        {
            // No authored finish clip resolved for this body: hold the last running frame.
            animator.speed = 0f;
            return;
        }

        if (character.Finish == FinishStage.Start)
        {
            bool playedOut = character.FinishStartMs > 0f
                && character.FinishElapsedSecs * 1000f >= character.FinishStartMs;
            if (!playedOut && !animator.IsInTransition(0))
            {
                playedOut = animator.GetCurrentAnimatorStateInfo(0).normalizedTime >= 1f;
            }
            if (!playedOut)
            {
                animator.speed = animate ? 1f : 0f;
                return;
            }
            character.Finish = FinishStage.Loop;
            if (character.FinishLoopClip == null)
            {
                // A one-shot ceremony ends on its own last frame.
                animator.speed = animate ? 1f : 0f;
                return;
            }
            PlayClip(character, character.FinishLoopClip, true);
        }

        if (!animate)
        {
            animator.speed = 0f;
            return;
        }
        animator.speed = 1f;
        if (character.FinishLoopClip == null || animator.IsInTransition(0)) return;

        if (animator.GetCurrentAnimatorStateInfo(0).normalizedTime >= 0.999f)
        {
            character.LoopRestarts++;
            PlayClip(character, character.FinishLoopClip, true);
        }
    }

    /// <summary>
    /// Plays one clip through one of the body animator's two motion slots and returns its length in
    /// milliseconds. Run cycles are forced to loop because the race main clips carry no `_loop`
    /// suffix and their authored wrap mode cannot be proven read-only (Phase 1A payload gap).
    ///
    /// The slot alternates between `clip_2`/`motion_2` and `clip_1`/`motion_1`. Replacing the clip of
    /// the state that is already playing does not restart it reliably (Unity keeps the state's own
    /// time, so a swap can stall on the last frame), which is why every swap writes the state that
    /// is not playing and crossfades to it. `Animator.Rebind()` is issued only for the very first
    /// clip a character plays, before the gate pose is ever shown; tearing the animator back to its
    /// bind pose on a later swap would flash a T-pose for one frame, which the field used to do at
    /// every Gate -> Start -> Run -> Finish transition.
    /// </summary>
    private static float PlayClip(Character character, AnimationClip clip, bool loop,
        float fadeSeconds = MotionCrossfadeSeconds, float startSeconds = 0f)
    {
        if (clip == null || character.Container == null) return 0f;
        Animator animator = character.Container.UmaAnimator;
        if (animator == null) return 0f;

        clip.wrapMode = loop ? WrapMode.Loop : WrapMode.Once;
        character.Container.UpBodyReset();

        if (!character.AnimatorInitialised)
        {
            float positionWeight = animator.GetLayerWeight(2);
            animator.Rebind();
            animator.SetLayerWeight(2, positionWeight);
            character.AnimatorInitialised = true;
            character.MotionSlotB = false;
            character.Container.OverrideController["clip_2"] = clip;
            animator.Play("motion_2", 0, 0f);
            animator.speed = 1f;
            return clip.length * 1000f;
        }

        character.MotionSlotB = !character.MotionSlotB;
        character.Container.OverrideController[character.MotionSlotB ? "clip_1" : "clip_2"] = clip;
        animator.CrossFadeInFixedTime(character.MotionSlotB ? "motion_1" : "motion_2", fadeSeconds, 0,
            startSeconds);
        animator.speed = 1f;
        return clip.length * 1000f;
    }

    /// <summary>
    /// Loads a motion entry once per character and keeps its bundle reference for
    /// <see cref="Close"/>. Only the run family is essential, so only it reports a warning when it
    /// cannot be resolved; start/far/overrun clips degrade to the next candidate silently.
    /// </summary>
    private AnimationClip LoadClip(Character character, UmaDatabaseEntry entry, bool loop,
        bool essential, string family)
    {
        if (entry == null)
        {
            if (essential) WarnClip(character, "no " + family + " clip for running type "
                + character.RunningType + " (body type and _default both missing)");
            return null;
        }

        try
        {
            AnimationClip clip = entry.Get<AnimationClip>();
            if (clip == null)
            {
                if (essential) WarnClip(character, "no AnimationClip in " + entry.Name);
                return null;
            }
            clip.wrapMode = loop ? WrapMode.Loop : WrapMode.Once;
            character.Bundles.Add(entry);
            return clip;
        }
        catch (Exception exception)
        {
            WarnClip(character, entry.Name + " failed to load: " + exception.Message);
            return null;
        }
    }

    private void WarnClip(Character character, string message)
    {
        string line = "slot " + character.Source.Slot + ": " + message;
        _clipWarnings.Add(line);
        Log("field " + line);
    }

    /// <summary>
    /// Appends one `[race]` line to the bridge log (`UmaYuLive.log`), which is what a headless run
    /// reads to see which finish family every body resolved instead of digging in `Player.log`.
    /// </summary>
    private static void Log(string message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log("[race] " + message);
        else Debug.Log("[race] " + message);
    }

    private Character FindCharacter(int slot)
    {
        for (int index = 0; index < _characters.Count; index++)
        {
            if (_characters[index].Source.Slot == slot) return _characters[index];
        }
        return null;
    }

    /// <summary>
    /// Live world pose of one loaded slot: the exact transform the renderer is showing this frame,
    /// including the visual-only lateral de-overlap offset. The broadcast camera reads this so a
    /// framed runner is the same uma the viewer sees, not a second estimate from the trace.
    /// </summary>
    public bool TryGetCharacterPose(int slot, out Vector3 position, out Vector3 forward)
    {
        position = Vector3.zero;
        forward = Vector3.forward;
        Character character = FindCharacter(slot);
        if (character == null || !character.Loaded || character.Root == null) return false;
        position = character.Root.transform.position;
        forward = character.Root.transform.forward;
        return true;
    }

    /// <summary>
    /// Live world pose of the race winner (`trace.order == 1`), used by the front celebration
    /// dolly. Returns false while the field has not resolved that character.
    /// </summary>
    public bool TryGetWinnerPose(out Vector3 position, out Vector3 forward)
    {
        position = Vector3.zero;
        forward = Vector3.forward;
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            if (character.Trace == null || character.Trace.Order != 1) continue;
            if (!character.Loaded || character.Root == null) return false;
            position = character.Root.transform.position;
            forward = character.Root.transform.forward;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Live world pose of the loaded runner nearest to `metres` along the course, i.e. the runner the
    /// current broadcast shot is framing. Read by the global shader hook so the toon outline width is
    /// derived from the lens-to-body distance of the race camera instead of a disabled camera at the
    /// world origin.
    /// </summary>
    public bool TryGetFramedPose(float metres, out Vector3 position)
    {
        position = Vector3.zero;
        Character best = null;
        float bestGap = float.MaxValue;
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            // A body without a trace yet (the gate hold before `race_trace` arrives) is still drawn
            // at the gate, so it stays a valid outline reference: the lens framing the start row
            // needs an ancestor's width, not the Live stage's fallback.
            if (!character.Loaded || character.Root == null) continue;
            float gap = Mathf.Abs(character.DrawnMetres - metres);
            if (gap >= bestGap) continue;
            bestGap = gap;
            best = character;
        }
        if (best == null) return false;
        position = best.Root.transform.position;
        return true;
    }

    /// <summary>Destroys every character, releases the bundles it loaded and resets the field.</summary>
    public void Close()
    {
        _shadows?.DetachContacts();
        if (_root != null) _root.SetActive(false);

        for (int index = 0; index < _characters.Count; index++)
        {
            ReleaseBundles(_characters[index]);
        }

        if (_root != null) UnityEngine.Object.Destroy(_root);
        _root = null;
        _track = null;
        _characters.Clear();
        _poses.Clear();
        _failures.Clear();
        _notes.Clear();
        _clipWarnings.Clear();
        _next = 0;
        _loaded = 0;
        _idleCount = 0;
        _motionReady = 0;
        _farLodCount = 0;
        _maxPoseError = 0f;
        _maxRunOut = 0f;
        _minFinishGap = 0f;
        _missingOverrun = 0;
        _finishLooping = 0;
        _loopRestarts = 0;
        _minAnimatorSpeed = 0f;
        _maxAnimatorSpeed = 0f;
        _maxLateralStep = 0f;
        _laneSpan = 0f;
        _lastPosMs = float.NaN;
    }

    /// <summary>Closest distance between two loaded characters, in metres (0 with fewer than two).</summary>
    public float MinimumSpacing()
    {
        float best = float.PositiveInfinity;
        int count = 0;
        for (int first = 0; first < _characters.Count; first++)
        {
            Character a = _characters[first];
            if (!a.Loaded || a.Root == null) continue;
            count++;
            for (int second = first + 1; second < _characters.Count; second++)
            {
                Character b = _characters[second];
                if (!b.Loaded || b.Root == null) continue;
                best = Mathf.Min(best,
                    Vector3.Distance(a.Root.transform.position, b.Root.transform.position));
            }
        }
        return count < 2 || float.IsInfinity(best) ? 0f : best;
    }

    private void LoadCharacter(Character character)
    {
        Entry source = character.Source;
        UmaViewerBuilder builder = UmaViewerBuilder.Instance;
        UmaViewerMain main = UmaViewerMain.Instance;
        if (builder == null || main == null)
        {
            Fail(character, "viewer is not ready");
            return;
        }

        CharaEntry chara = main.Characters.FirstOrDefault(entry => entry.Id == source.CharaId);
        if (chara == null)
        {
            Fail(character, "character " + source.CharaId + " is not in the character catalog");
            return;
        }

        string costumeId;
        string error;
        if (!TryResolveOutfit(chara, source.DressId, out costumeId, out error))
        {
            Fail(character, error);
            return;
        }
        if (error != null) _notes.Add("slot " + source.Slot + ": " + error);

        string headCostumeId = source.HeadId > 0
            ? FindAssetSub(chara.Id, source.HeadId, "pfb_chr", UmaDatabaseController.HeadPath)
              ?? source.HeadId.ToString("00")
            : string.Empty;

        // LoadUma performs the whole build before its first yield, so the container is populated
        // when StartCoroutine returns; the character is then re-parented under the field root.
        builder.StartCoroutine(builder.LoadUma(chara, costumeId, false, headCostumeId));
        UmaContainerCharacter container = builder.CurrentUMAContainer;
        character.Container = container;

        if (container == null || container.Body == null || container.Head == null)
        {
            Discard(character);
            Fail(character, "body or head prefab is missing (dress " + source.DressId
                + ", body " + costumeId + ")");
            return;
        }

        character.Root = container.gameObject;
        character.Root.name = "race_uma_" + source.Slot.ToString("D2")
            + "_chara" + source.CharaId;
        character.Root.transform.SetParent(_root.transform, true);
        PlaceAtGate(character);

        int runningType = ReadRaceRunningType(chara);
        character.RunningType = runningType;
        // Each slot starts its run cycle a little further in than the last, so 18 runners do not
        // strike the same foot on the same frame.
        character.RunPhase = (source.Slot % 5) * 0.05f;
        // The grandstands line the outer side of the course, so the ceremony has to face the
        // positive lane axis: a runner turns right when that axis lies to her right.
        string[] waveSuffixes = _track != null && _track.LateralSign < 0
            ? WaveSuffixesLeft
            : WaveSuffixesRight;
        character.GateClip = LoadClip(character, FindGateIdle(runningType), false, false,
            "gate idle");
        if (character.GateClip != null)
        {
            PlayClip(character, character.GateClip, false);
            _idleCount++;
        }
        else
        {
            Debug.LogWarning("[race] field slot " + source.Slot
                + " has no gate idle clip for running type " + runningType);
        }

        character.StartClip = LoadClip(character,
            FindMotion(runningType,
                source.Slot % 2 == 0 ? StartFamiliesEven : StartFamiliesOdd, NoWaveSuffix),
            false, false, "start");
        if (character.StartClip != null)
        {
            character.StartClipMs = character.StartClip.length * 1000f;
        }
        character.RunClip = LoadClip(character,
            FindMotion(runningType, RunFamilies, NoWaveSuffix), true, true, "run");
        if (character.RunClip != null) _motionReady++;
        character.FarRunClip = LoadClip(character,
            FindMotion(runningType, FarFamilies, NoWaveSuffix), true, false, "far run");

        UmaDatabaseEntry overrunStart = FindMotion(runningType, OverrunStartFamilies, waveSuffixes);
        UmaDatabaseEntry overrunLoop = FindMotion(runningType, OverrunLoopFamilies, waveSuffixes);
        UmaDatabaseEntry winnerStart = FindMotion(runningType, WinnerStartFamilies, NoWaveSuffix);
        UmaDatabaseEntry winnerLoop = FindMotion(runningType, WinnerLoopFamilies, NoWaveSuffix);
        character.OverrunClip = LoadClip(character, overrunStart, false, false, "overrun start");
        character.OverrunLoopClip = LoadClip(character, overrunLoop, true, false, "overrun loop");
        character.WinnerClip = LoadClip(character, winnerStart, false, false,
            "winner celebration");
        character.WinnerLoopClip = LoadClip(character, winnerLoop, true, false,
            "winner celebration loop");

        if (character.OverrunClip == null && character.OverrunLoopClip == null)
        {
            // Both generic families are missing, so this runner would hold her last running frame
            // for the whole celebration. Counted in `field.missing_overrun_clips`.
            character.MissingFinishClip = true;
            _missingOverrun++;
            WarnClip(character, "no finish clip for running type " + runningType);
        }
        else
        {
            Log("field slot " + source.Slot + " finish: " + EntryName(overrunStart) + " -> "
                + EntryName(overrunLoop) + ", winner " + EntryName(winnerStart) + " -> "
                + EntryName(winnerLoop));
        }

        character.Bundles.AddRange(container.GetAssetsList());
        character.Loaded = true;
        _loaded++;
        // Phase 6: the body gets its contact patch as soon as it exists, so the gate hold is already
        // grounded instead of popping shadows in on the first race frame.
        _shadows?.AttachContact(character.Source.Slot, character.Root);
        RelayoutGate();
    }

    /// <summary>
    /// Hands the field the scene's shadow layer. A field loaded before the layer existed (or a
    /// rebuild) gets every already-loaded runner attached at once, so the contract is the same
    /// whether the characters or the layer came first.
    /// </summary>
    public void AttachShadows(UmaYuRaceShadows shadows)
    {
        _shadows = shadows;
        if (_shadows == null) return;
        for (int index = 0; index < _characters.Count; index++)
        {
            Character character = _characters[index];
            if (!character.Loaded || character.Root == null) continue;
            _shadows.AttachContact(character.Source.Slot, character.Root);
        }
    }

    /// <summary>
    /// Re-resolves the visual stalls and re-places every loaded character on her stall. Called when
    /// the field grows or a trace claims a lane, so the row is always collision free.
    /// </summary>
    private void RelayoutGate()
    {
        AssignVisualStalls();
        for (int index = 0; index < _characters.Count; index++)
        {
            PlaceAtGate(_characters[index]);
        }
    }

    private void PlaceAtGate(Character character)
    {
        if (character.Root == null) return;

        Vector3 position;
        Quaternion rotation;
        if (_track != null && _track.IsBuilt)
        {
            UmaYuRaceTrack.Pose pose = _track.GateSlotPose(character.VisualStall);
            position = pose.Position;
            rotation = Quaternion.LookRotation(pose.Forward, Vector3.up);
        }
        else
        {
            // No course sent: spread the slots in a row so they never share one point.
            position = new Vector3(character.VisualStall * 0.8f, 0f, 0f);
            rotation = Quaternion.identity;
        }

        character.Root.transform.position = position;
        character.Root.transform.rotation = rotation;
    }

    private static UmaDatabaseEntry FindGateIdle(int runningType)
    {
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null) return null;

        string type = Mathf.Clamp(runningType, 0, 99).ToString("00");
        for (int index = 0; index < GateIdleVariants.Length; index++)
        {
            string entry = GateMotionRoot + "type" + type + "/anm_gat_type" + type
                + "_idle" + GateIdleVariants[index];
            if (main.AbList.TryGetValue(entry, out UmaDatabaseEntry clip) && clip != null)
            {
                return clip;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a race-main clip from the manifest's real naming: the body's own typed family first
    /// (`3d/motion/racemain/body/type{NN}/anm_rac_type{NN}_{family}{wave}`), then the shared
    /// `_default/anm_rac_typexx_{family}{wave}` family, then the documented fallback body type.
    /// Inside a root the family candidates are tried in order and each one against the whole
    /// lateral suffix chain.
    ///
    /// The roots are walked outermost because a typed entry always carries `_l`/`_r` while the
    /// `_default` overrun family carries neither, so a body that ships only the trot loop still
    /// resolves a clip instead of being left without a finish animation.
    /// </summary>
    private static UmaDatabaseEntry FindMotion(int runningType, string[] families,
        string[] waveSuffixes)
    {
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || families == null || waveSuffixes == null) return null;

        for (int root = 0; root < 3; root++)
        {
            string prefix;
            if (root == 1)
            {
                prefix = DefaultMotionRoot + "anm_rac_typexx_";
            }
            else
            {
                int bodyType = Mathf.Clamp(root == 0 ? runningType : FallbackBodyType, 0, 99);
                string type = bodyType.ToString("00");
                prefix = RunMotionRoot + "type" + type + "/anm_rac_type" + type + "_";
            }

            for (int family = 0; family < families.Length; family++)
            {
                for (int wave = 0; wave < waveSuffixes.Length; wave++)
                {
                    if (main.AbList.TryGetValue(prefix + families[family] + waveSuffixes[wave],
                        out UmaDatabaseEntry entry) && entry != null)
                    {
                        return entry;
                    }
                }
            }
        }
        return null;
    }

    /// <summary>File name of a manifest entry, for the finish-clip log line.</summary>
    private static string EntryName(UmaDatabaseEntry entry)
    {
        if (entry == null) return "none";
        return entry.Name.Substring(entry.Name.LastIndexOf('/') + 1);
    }

    /// <summary>The gate/run motion family of a character (`chara_data.race_running_type`).</summary>
    private static int ReadRaceRunningType(CharaEntry chara)
    {
        DataRow data = UmaDatabaseController.ReadCharaData(chara);
        if (data == null || !data.Table.Columns.Contains("race_running_type")) return 1;
        object value = data["race_running_type"];
        if (value == null || value == DBNull.Value) return 1;
        return Convert.ToInt32(value);
    }

    /// <summary>
    /// Resolves the costume id string <see cref="UmaViewerBuilder"/> expects for a dress, with the
    /// character's default body as the fallback. A non-null <paramref name="error"/> with a
    /// successful result means the fallback was used.
    /// </summary>
    private static bool TryResolveOutfit(CharaEntry chara, int dressId, out string costumeId,
        out string error)
    {
        costumeId = null;
        error = null;

        UmaDatabaseController database = UmaDatabaseController.Instance;
        DataRow dress = database?.DressData?.FirstOrDefault(
            row => Convert.ToInt32(row["id"]) == dressId);
        if (dress != null)
        {
            int bodyType = Convert.ToInt32(dress["body_type"]);
            int bodySub = Convert.ToInt32(dress["body_type_sub"]);
            int dressChara = Convert.ToInt32(dress["chara_id"]);
            bool personal = dressChara > 0 || dressId >= 100000;

            if (personal)
            {
                int owner = dressChara > 0 ? dressChara : chara.Id;
                string sub = FindAssetSub(owner, bodySub, "pfb_bdy",
                    UmaDatabaseController.BodyPath) ?? bodySub.ToString("00");
                if (BodyPrefabExists("bdy" + owner + "_" + sub + "/pfb_bdy" + owner + "_" + sub))
                {
                    costumeId = sub;
                }
            }
            else
            {
                string generic = bodyType.ToString("0000") + "_"
                    + bodySub.ToString("00") + "_00";
                DataRow data = UmaDatabaseController.ReadCharaData(chara);
                string height = data != null ? data["height"].ToString() : "1";
                string shape = data != null ? data["shape"].ToString() : "0";
                string bust = data != null ? data["bust"].ToString() : "2";
                string shortId = generic.Substring(0, generic.LastIndexOf('_'));
                if (BodyPrefabExists("bdy" + shortId + "/pfb_bdy" + generic + "_" + height
                        + "_" + shape + "_" + bust))
                {
                    costumeId = generic;
                }
            }

            if (costumeId == null) error = "dress " + dressId + " has no body prefab";
        }
        else
        {
            error = "dress " + dressId + " is not in dress_data";
        }

        if (costumeId != null) return true;

        if (BodyPrefabExists("bdy" + chara.Id + "_00/pfb_bdy" + chara.Id + "_00"))
        {
            costumeId = "00";
            error += "; using the default body";
            return true;
        }
        return false;
    }

    private static bool BodyPrefabExists(string bodyKey)
    {
        UmaViewerMain main = UmaViewerMain.Instance;
        return main != null
            && main.AbList.ContainsKey(UmaDatabaseController.BodyPath + bodyKey);
    }

    /// <summary>
    /// Finds the exact sub-id string the game's asset names use for a prefab family
    /// ("pfb_bdy{id}_…" / "pfb_chr{id}_…") whose numeric value equals <paramref name="sub"/>.
    /// </summary>
    private static string FindAssetSub(int ownerId, int sub, string prefabTag, string pathPrefix)
    {
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null) return null;
        string marker = prefabTag + ownerId + "_";
        foreach (UmaDatabaseEntry entry in main.AbChara)
        {
            if (!entry.Name.StartsWith(pathPrefix) || !entry.Name.Contains(marker)) continue;
            string rest = entry.Name.Substring(entry.Name.IndexOf(marker) + marker.Length);
            if (int.TryParse(rest, out int value) && value == sub) return rest;
        }
        return null;
    }

    private void Fail(Character character, string reason)
    {
        character.Loaded = false;
        string message = "slot " + character.Source.Slot + ": " + reason;
        _failures.Add(message);
        Debug.LogWarning("[race] field " + message);
    }

    private void Discard(Character character)
    {
        if (character.Container != null)
        {
            List<UmaDatabaseEntry> assets = character.Container.GetAssetsList();
            if (character.Container.gameObject != null)
            {
                character.Container.gameObject.SetActive(false);
            }
            for (int index = 0; index < assets.Count; index++)
            {
                UmaAssetManager.UnloadAssetBundle(assets[index], false);
            }
            if (character.Container.gameObject != null)
            {
                UnityEngine.Object.Destroy(character.Container.gameObject);
            }
        }
        character.Container = null;
        character.Root = null;
        character.Bundles.Clear();
    }

    private static void ReleaseBundles(Character character)
    {
        if (character.Container != null && character.Container.gameObject != null)
        {
            character.Container.gameObject.SetActive(false);
        }
        for (int index = 0; index < character.Bundles.Count; index++)
        {
            UmaAssetManager.UnloadAssetBundle(character.Bundles[index], false);
        }
        character.Bundles.Clear();
    }
}
