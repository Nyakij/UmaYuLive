using UnityEngine;

/// <summary>
/// Procedural shot library for the Race 3D camera (Plan 1 Phase 6B; broadcast rework in Plan 1
/// Phase 1 of the visual/motion/audio parity plan). It is the path that frames every race today,
/// because the installed `pfb_cam_race*` prefabs carry no Camera component, and it is also the
/// documented fallback for any course whose authored set is missing.
///
/// The library is a broadcast director built on the course's own geometry. Instead of walking
/// fixed progress percentages, it reads the authored <see cref="UmaYuRaceTrack.Layout"/> sections
/// Rust sends in `course_layout` and anchors each station on the real metres where the course
/// actually bends: <c>corner-sweep</c> fires on a real corner, <c>final-bend</c> on the final
/// corner, <c>homestretch</c> on the final straight, and <c>finish-line</c> on the last stretch
/// into the wire. A 1200 m sprint and a 2500 m staying race therefore get their own correct
/// sequences without a hardcoded course id or percentage table.
///
/// Lenses are broadcast telephoto, not drone wide: the rail-level tracking shots stand on the
/// measured infield side (<see cref="UmaYuRaceTrack.InfieldDirection"/>) at 1.55-2.6 m height with
/// 26-31 degree fields of view, so runners fill the frame and the rail provides parallax. The
/// gate shots stand in front of the stalls, showing the doors snap open toward the lens; the
/// winner shot is a front portrait dolly that retreats ahead of the winning uma's overrun trot
/// with a gentle yaw sway instead of a 360 degree orbit.
///
/// Focus follows the player's uma(s) when the session names them (`uma.is_player`), blended back
/// toward the contested leader as the gap opens and clamped to the leader over the final 350 m so
/// the finish is always legible. A minimum dwell plus corner lead/tail margins stop a runner
/// hovering on a section boundary from flipping the shot. A section change blends over
/// <see cref="BlendSeconds"/> when the two stations are close and cuts when they are not; a seek
/// snaps. Every pose is clamped above the course surface and a cheap sightline probe lifts the
/// lens off scenery that would otherwise pass directly in front of it.
/// </summary>
public sealed class UmaYuRaceProceduralCamera
{
    public const string ShotEntryWide = "entry-wide";
    public const string ShotGateClose = "gate-close";
    public const string ShotChase = "chase";
    public const string ShotStartAerial = "start-aerial";
    public const string ShotPackSide = "pack-side";
    public const string ShotCornerSweep = "corner-sweep";
    public const string ShotFinalBend = "final-bend";
    public const string ShotHomestretch = "homestretch";
    public const string ShotFinishLine = "finish-line";
    public const string ShotWinner = "winner";

    /// <summary>Race time and leader distance that end the gate release close-up.</summary>
    private const float GateCloseMs = 2200f;
    private const float GateCloseLeaderMetres = 35f;

    /// <summary>Leader metres after which the elevated start frame hands over to the rail pan.</summary>
    private const float StartAerialEndMetres = 165f;

    /// <summary>Last metres into the finish where the trackside wire camera takes over.</summary>
    private const float FinishZoneMetres = 70f;

    /// <summary>
    /// How early a corner station takes over before the corner starts and how long it holds after
    /// the corner ends. A real director sets the bend camera before the pack arrives.
    /// </summary>
    private const float CornerLeadMetres = 28f;
    private const float CornerTailMetres = 18f;

    /// <summary>
    /// Corners separated by no more than this are one continuous bend (Nakayama's first and second
    /// corners share a boundary), so they get one station instead of the lens hopping between two
    /// stations mid-bend.
    /// </summary>
    private const float CornerMergeGapMetres = 40f;

    /// <summary>How early the final straight opens its grandstand overview before the straight.</summary>
    private const float FinalStraightLeadMetres = 25f;

    /// <summary>Fraction of the final straight spent on the high overview before the head-on push.</summary>
    private const float HomestretchHeadOnFraction = 0.5f;

    /// <summary>Final 350 m always frame the actual leader, whoever the player is tracking.</summary>
    private const float FinalFocusMetres = 350f;

    /// <summary>Player-to-leader gap over which the focus blends from the player to the leader.</summary>
    private const float FocusGapStartMetres = 25f;
    private const float FocusGapFullMetres = 90f;

    private const float MinimumDwellSeconds = 1.4f;
    private const float BlendSeconds = 0.55f;

    /// <summary>
    /// Longest camera travel a section change may glide over. Stations on opposite sides of the
    /// course sit hundreds of metres apart and gliding there would fly the lens across the whole
    /// track, so a longer change cuts like a real broadcast switcher.
    /// </summary>
    private const float MaxBlendMetres = 45f;

    /// <summary>A target jump inside one shot (homestretch overview to head-on) triggers a blend.</summary>
    private const float TargetJumpMetres = 14f;

    private const float SmoothingPerSecond = 6f;
    private const float AimSmoothingPerSecond = 9f;

    /// <summary>Minimum height of the lens above the course surface under it.</summary>
    private const float MinCameraClearanceMetres = 0.5f;

    /// <summary>
    /// Only scenery this close to the lens counts as a lens obstruction, so the subject itself and
    /// the far-side grandstands can never push the camera.
    /// </summary>
    private const float LensGuardMetres = 6f;
    private const float LensGuardLiftMetres = 0.45f;
    private const float LensGuardSideMetres = 0.6f;

    private const float WinnerDelaySeconds = 1.2f;
    private const float WinnerSwayDegrees = 4f;
    private const float WinnerSwayHertz = 0.22f;

    private const float EntryAheadMetres = 26f;
    private const float EntryHeightMetres = 2.4f;
    private const float EntryAimHeightMetres = 1.15f;
    private const float EntryFieldOfView = 30f;

    private const float ReleaseAheadMetres = 9f;
    private const float ReleaseSideMetres = 5.5f;
    private const float ReleaseHeightMetres = 1.55f;
    private const float ReleaseAimHeightMetres = 1f;
    private const float ReleaseFieldOfView = 27f;

    private const float AerialBackMetres = 22f;
    private const float AerialSideMetres = 11f;
    private const float AerialHeightMetres = 14f;
    private const float AerialAimAheadMetres = 14f;
    private const float AerialAimHeightMetres = 1.1f;
    private const float AerialFieldOfView = 34f;

    /// <summary>Rail pan clearance outside the outermost lane, plus a share of the lane width.</summary>
    private const float PackSideBaseMetres = 3f;
    private const float PackSideLaneFactor = 0.5f;
    private const float PackSideMinimumMetres = 3.5f;
    private const float PackSideMaximumMetres = 9f;
    private const float PackSideHeightMetres = 1.9f;
    private const float PackSideAimHeightMetres = 1.15f;
    private const float PackSideFieldOfView = 22f;

    private const float CornerSideBaseMetres = 4.2f;
    private const float CornerSideLaneFactor = 0.2f;
    private const float CornerSideMaximumMetres = 8f;
    private const float CornerStationFraction = 0.55f;
    private const float CornerHeightMetres = 2f;
    private const float CornerAimHeightMetres = 1.1f;
    private const float CornerFieldOfView = 25f;

    private const float FinalBendSideMetres = 6f;
    private const float FinalBendHeightMetres = 2.6f;
    private const float FinalBendFieldOfView = 26f;

    private const float HomestretchOverviewAheadMetres = 45f;
    private const float HomestretchOverviewSideMetres = 18f;
    private const float HomestretchOverviewHeightMetres = 9.5f;
    private const float HomestretchOverviewFieldOfView = 36f;
    private const float HomestretchHeadOnAheadMetres = 13f;
    private const float HomestretchHeadOnSideMetres = 5.5f;
    private const float HomestretchHeadOnHeightMetres = 2f;
    private const float HomestretchHeadOnFieldOfView = 23f;

    private const float FinishAheadMetres = 10f;
    private const float FinishSideMetres = 6.5f;
    private const float FinishHeightMetres = 2.6f;
    private const float FinishAimHeightMetres = 1.2f;
    private const float FinishFieldOfView = 22f;

    private const float ChaseBackMetres = 8f;
    private const float ChaseSideMetres = 3f;
    private const float ChaseHeightMetres = 2.2f;
    private const float ChaseFieldOfView = 30f;

    private const float WinnerDollyMetres = 3.2f;
    private const float WinnerSideMetres = 0.6f;
    private const float WinnerHeightMetres = 1.5f;
    private const float WinnerAimHeightMetres = 1.2f;
    private const float WinnerFieldOfView = 31f;

    private readonly Camera _camera;
    private readonly UmaYuRaceTrack _track;
    private readonly UmaYuRaceTrace[] _slots;
    private readonly UmaYuRaceField _field;
    private readonly bool[] _focus;
    private readonly float _distance;

    private string _shot = ShotEntryWide;
    private float _shotAge;
    private float _blendAge = -1f;
    private Vector3 _blendFromPosition;
    private Quaternion _blendFromRotation = Quaternion.identity;
    private float _blendFromFieldOfView = PackSideFieldOfView;
    private bool _hasPose;
    private bool _hasAim;
    private Vector3 _aim;
    private bool _hasTarget;
    private Vector3 _lastTargetPosition;
    private float _leaderMetres;
    private float _postFinishSecs;
    private float _anchorMetres;
    private float _cameraAnchorMetres;

    /// <summary>Shot currently driving the camera; reported in `evt:race_state.camera.shot`.</summary>
    public string Shot => _shot;

    /// <summary>
    /// Course metres the current shot is anchoring on (the focused runner while racing, the
    /// leader in the final stretch, the winner's overrun point during the celebration). Reported
    /// in `camera.anchor_m` so a headless run can prove the shot follows the field.
    /// </summary>
    public float AnchorMetres => _anchorMetres;

    /// <summary>
    /// Height of the camera above the course surface under it, in metres. A negative value means
    /// the lens is below the course, which the headless check rejects.
    /// </summary>
    public float Clearance
    {
        get
        {
            if (_camera == null || _track == null) return 0f;
            float metres = Mathf.Clamp(_cameraAnchorMetres, 0f, Mathf.Max(0f, _distance));
            return _camera.transform.position.y - _track.PoseAt(metres, 0f).Position.y;
        }
    }

    /// <summary>
    /// Creates the library for one race session; nothing is posed until <see cref="Tick"/>.
    /// <paramref name="focusSlots"/> are the session's player uma slots (null or empty when the
    /// session names none) and <paramref name="field"/> is the live field whose rendered poses the
    /// celebration dolly reads; both are optional and degrade to trace-only framing.
    /// </summary>
    public UmaYuRaceProceduralCamera(Camera camera, UmaYuRaceTrack track,
        UmaYuRaceTrace[] slots, float distance, UmaYuRaceField field, int[] focusSlots)
    {
        _camera = camera;
        _track = track;
        _slots = slots;
        _distance = distance;
        _field = field;
        _focus = new bool[slots != null ? slots.Length : 0];
        if (focusSlots == null) return;
        for (int index = 0; index < focusSlots.Length; index++)
        {
            int slot = focusSlots[index];
            if (slot >= 0 && slot < _focus.Length) _focus[slot] = true;
        }
    }

    /// <summary>Returns to the initial entry-wide state, used when a session is torn down.</summary>
    public void Reset()
    {
        _shot = ShotEntryWide;
        _shotAge = 0f;
        _blendAge = -1f;
        _hasPose = false;
        _hasAim = false;
        _aim = Vector3.zero;
        _hasTarget = false;
        _lastTargetPosition = Vector3.zero;
        _leaderMetres = 0f;
        _postFinishSecs = 0f;
        _anchorMetres = 0f;
        _cameraAnchorMetres = 0f;
    }

    /// <summary>
    /// Starts a blend from a camera pose the director already applied (the authored handoff), so
    /// the first procedural shot continues from that pose instead of jumping to it.
    /// </summary>
    public void BeginBlendFrom(Vector3 position, Quaternion rotation, float fieldOfView)
    {
        Reset();
        _blendFromPosition = position;
        _blendFromRotation = rotation;
        _blendFromFieldOfView = fieldOfView;
        _blendAge = 0f;
        _hasPose = true;
        _shotAge = MinimumDwellSeconds;
    }

    /// <summary>
    /// Advances the director for one frame. <paramref name="seeked"/> is true on a clock jump, which
    /// snaps the new shot instead of gliding across the course; <paramref name="postFinishSecs"/> is
    /// the controller's wall clock since the finish, which times the celebration dolly.
    /// </summary>
    public void Tick(float deltaTime, float posMs, bool started, bool finished, bool seeked,
        bool forceChase, float postFinishSecs)
    {
        if (_camera == null || _track == null) return;
        float dt = Mathf.Max(0f, deltaTime);
        _postFinishSecs = Mathf.Max(0f, postFinishSecs);
        if (seeked)
        {
            _blendAge = -1f;
            _shotAge = MinimumDwellSeconds;
            _hasPose = false;
            _hasAim = false;
            _hasTarget = false;
        }

        bool hasSample = Sample(posMs, out FieldSample sample);
        if (hasSample)
        {
            _leaderMetres = sample.Leader;
            _anchorMetres = sample.Aim;
        }

        bool shotChanged = AdvanceShot(
            Select(posMs, started, finished, hasSample, sample, forceChase), dt);
        Apply(Compute(_shot, posMs, hasSample, sample), dt, seeked, shotChanged);
    }

    /// <summary>
    /// Picks the shot from the course's own sections. The gate, the opening burst, the last 70 m
    /// and the celebration are states; everything between is decided by whether the leader is on a
    /// straight, inside a real corner, or inside the final bend.
    /// </summary>
    private string Select(float posMs, bool started, bool finished, bool hasSample,
        FieldSample sample, bool forceChase)
    {
        if (!started || posMs <= 0.01f) return ShotEntryWide;
        if (finished) return _postFinishSecs >= WinnerDelaySeconds ? ShotWinner : ShotFinishLine;
        if (forceChase) return ShotChase;
        if (!hasSample) return posMs <= GateCloseMs ? ShotGateClose : ShotPackSide;
        if (posMs <= GateCloseMs && sample.Leader <= GateCloseLeaderMetres) return ShotGateClose;
        if (sample.Leader <= StartAerialEndMetres) return ShotStartAerial;
        if (sample.Leader >= _distance - FinishZoneMetres) return ShotFinishLine;
        if (TryCornerComplex(sample.Leader, out _, out _, out bool final))
        {
            return final ? ShotFinalBend : ShotCornerSweep;
        }
        if (InsideFinalStraight(sample.Leader)) return ShotHomestretch;
        return ShotPackSide;
    }

    /// <summary>
    /// Adopts the wanted shot when the dwell allows it and records the pose the transition starts
    /// from. Returns true when the shot changed on this frame, so <see cref="Apply"/> can decide
    /// between a broadcast cut and a glide for that one transition.
    /// </summary>
    private bool AdvanceShot(string wanted, float deltaTime)
    {
        if (wanted == _shot)
        {
            _shotAge += deltaTime;
            return false;
        }

        bool allowed = IsStateShot(wanted) || IsStateShot(_shot)
            || _shotAge >= MinimumDwellSeconds;
        _shotAge += deltaTime;
        if (!allowed) return false;

        _shot = wanted;
        _shotAge = 0f;
        _hasTarget = false;
        if (!_hasPose) return true;
        _blendFromPosition = _camera.transform.position;
        _blendFromRotation = _camera.transform.rotation;
        _blendFromFieldOfView = _camera.fieldOfView;
        _blendAge = 0f;
        return true;
    }

    private Target Compute(string shot, float posMs, bool hasSample, FieldSample sample)
    {
        switch (shot)
        {
            case ShotGateClose:
                return ReleaseTarget(hasSample, sample);
            case ShotChase:
                return hasSample ? ChaseTarget(sample) : GateTarget();
            case ShotStartAerial:
                return hasSample ? StartAerialTarget(sample) : GateTarget();
            case ShotPackSide:
                return hasSample ? PackSideTarget(sample) : GateTarget();
            case ShotCornerSweep:
                return hasSample ? CornerSweepTarget(sample) : GateTarget();
            case ShotFinalBend:
                return hasSample ? FinalBendTarget(sample) : GateTarget();
            case ShotHomestretch:
                return hasSample ? HomestretchTarget(sample) : FinishTarget();
            case ShotFinishLine:
                return FinishTarget();
            case ShotWinner:
                return WinnerTarget(posMs);
            default:
                return GateTarget();
        }
    }

    /// <summary>
    /// Samples every trace once for the leader's position and the player focus window used as the
    /// aim point. The focus blends from the player's own uma toward the leader as the gap grows, and
    /// the final 350 m always aim at the actual leader.
    /// </summary>
    private bool Sample(float posMs, out FieldSample sample)
    {
        sample = default;
        if (_slots == null || _slots.Length == 0) return false;
        float leader = float.MinValue;
        float leaderLane = 0f;
        float playerLead = float.MinValue;
        float playerLane = 0f;
        bool any = false;
        bool anyPlayer = false;
        for (int index = 0; index < _slots.Length; index++)
        {
            UmaYuRaceTrace slot = _slots[index];
            if (slot == null) continue;
            if (!slot.TrySample(posMs, out float metres, out float lane, out _)) continue;
            any = true;
            if (metres > leader)
            {
                leader = metres;
                leaderLane = lane;
            }
            if (index < _focus.Length && _focus[index] && metres > playerLead)
            {
                playerLead = metres;
                playerLane = lane;
                anyPlayer = true;
            }
        }
        if (!any) return false;

        float aim = leader;
        float aimLane = leaderLane;
        if (anyPlayer)
        {
            float gap = leader - playerLead;
            float blend = Mathf.InverseLerp(FocusGapStartMetres, FocusGapFullMetres, gap);
            aim = Mathf.Lerp(playerLead, leader, blend);
            aimLane = Mathf.Lerp(playerLane, leaderLane, blend);
        }
        if (leader >= _distance - FinalFocusMetres)
        {
            aim = leader;
            aimLane = leaderLane;
        }

        sample.Leader = leader;
        sample.Aim = aim;
        sample.AimLane = aimLane;
        return true;
    }

    /// <summary>Wide establishing frame ahead of the gate, looking back across the stalls.</summary>
    private Target GateTarget()
    {
        Vector3 center = _track.GateCenter;
        Vector3 forward = _track.StartForward;
        return new Target
        {
            Position = center + forward * EntryAheadMetres + Vector3.up * EntryHeightMetres,
            Aim = center + Vector3.up * EntryAimHeightMetres,
            FieldOfView = EntryFieldOfView,
            Anchor = 0f
        };
    }

    /// <summary>
    /// Low front three-quarter on the stall doors at the release: the camera stands ahead of the
    /// gate and to the infield side so the doors snap open toward it and the field drives past the
    /// lens, then the aim picks up the first runner who has left the stalls.
    /// </summary>
    private Target ReleaseTarget(bool hasSample, FieldSample sample)
    {
        Vector3 center = _track.GateCenter;
        Vector3 forward = _track.StartForward;
        Vector3 infield = _track.InfieldDirection(0f);
        Vector3 aim = center;
        if (hasSample && sample.Aim > ReleaseAheadMetres)
        {
            aim = _track.PoseAt(sample.Aim, sample.AimLane).Position;
        }
        return new Target
        {
            Position = center + forward * ReleaseAheadMetres + infield * ReleaseSideMetres
                + Vector3.up * ReleaseHeightMetres,
            Aim = aim + Vector3.up * ReleaseAimHeightMetres,
            FieldOfView = ReleaseFieldOfView,
            Anchor = ReleaseAheadMetres
        };
    }

    /// <summary>
    /// Elevated sweep over the opening burst: a drone-height frame that travels with the field from
    /// the gate out to <see cref="StartAerialEndMetres"/>, showing the pack converge inward.
    /// </summary>
    private Target StartAerialTarget(FieldSample sample)
    {
        float metres = Mathf.Max(0f, sample.Leader);
        UmaYuRaceTrack.Pose pose = _track.PoseAt(metres, 0f);
        Vector3 infield = _track.InfieldDirection(metres);
        return new Target
        {
            Position = pose.Position - pose.Forward * AerialBackMetres
                + infield * AerialSideMetres + Vector3.up * AerialHeightMetres,
            Aim = pose.Position + pose.Forward * AerialAimAheadMetres
                + Vector3.up * AerialAimHeightMetres,
            FieldOfView = AerialFieldOfView,
            Anchor = Mathf.Max(0f, metres - AerialBackMetres)
        };
    }

    /// <summary>
    /// Infield rail pan: the lens stands just outside the outermost lane at chest height and tracks
    /// the focused runner, so she fills the frame and the panels of the rail provide parallax. The
    /// rest of her pack stays in view because the pan looks along the running line, not across it.
    /// </summary>
    private Target PackSideTarget(FieldSample sample)
    {
        float centreMetres = Mathf.Clamp(sample.Aim, 0f, _distance);
        UmaYuRaceTrack.Pose centre = _track.PoseAt(centreMetres, 0f);
        Vector3 infield = _track.InfieldDirection(centreMetres);
        float side = Mathf.Clamp(PackSideBaseMetres + _track.MaxLaneMetres * PackSideLaneFactor,
            PackSideMinimumMetres, PackSideMaximumMetres);
        UmaYuRaceTrack.Pose aim = _track.PoseAt(sample.Aim, sample.AimLane);
        return new Target
        {
            Position = centre.Position + infield * side + Vector3.up * PackSideHeightMetres
                - centre.Forward * (side * 0.2f),
            Aim = aim.Position + Vector3.up * PackSideAimHeightMetres,
            FieldOfView = PackSideFieldOfView,
            Anchor = centreMetres
        };
    }

    /// <summary>
    /// Fixed telephoto station at the apex of the real corner the leader is inside: the pack banks
    /// around the bend toward and past the lens. The station is measured from
    /// <see cref="UmaYuRaceTrack.Layout.Corners"/>, never from a progress percentage.
    /// </summary>
    private Target CornerSweepTarget(FieldSample sample)
    {
        if (!TryCornerComplex(sample.Leader, out float start, out float end, out bool final)
            || final)
        {
            return PackSideTarget(sample);
        }
        float station = Mathf.Clamp(start + (end - start) * CornerStationFraction,
            0f, _distance);
        UmaYuRaceTrack.Pose pose = _track.PoseAt(station, 0f);
        Vector3 infield = _track.InfieldDirection(station);
        float side = Mathf.Min(CornerSideBaseMetres + _track.MaxLaneMetres * CornerSideLaneFactor,
            CornerSideMaximumMetres);
        UmaYuRaceTrack.Pose aim = _track.PoseAt(sample.Aim, sample.AimLane);
        return new Target
        {
            Position = pose.Position + infield * side + Vector3.up * CornerHeightMetres
                + pose.Forward * 1.5f,
            Aim = aim.Position + Vector3.up * CornerAimHeightMetres,
            FieldOfView = CornerFieldOfView,
            Anchor = station
        };
    }

    /// <summary>
    /// Fixed station at the midpoint of the real final corner, tightening into an aggressive
    /// mid-low angle as the field enters its Last Spurt.
    /// </summary>
    private Target FinalBendTarget(FieldSample sample)
    {
        if (!TryCornerComplex(sample.Leader, out float start, out float end, out bool final)
            || !final)
        {
            return PackSideTarget(sample);
        }
        float station = Mathf.Clamp(start + (end - start) * 0.5f, 0f, _distance);
        UmaYuRaceTrack.Pose pose = _track.PoseAt(station, 0f);
        Vector3 infield = _track.InfieldDirection(station);
        UmaYuRaceTrack.Pose aim = _track.PoseAt(sample.Aim, sample.AimLane);
        return new Target
        {
            Position = pose.Position + infield * FinalBendSideMetres
                + Vector3.up * FinalBendHeightMetres,
            Aim = aim.Position + Vector3.up * CornerAimHeightMetres,
            FieldOfView = FinalBendFieldOfView,
            Anchor = station
        };
    }

    /// <summary>
    /// The final straight opens on a high diagonal grandstand overview of the whole stretch and the
    /// chasing pack, then hands over to a low front three-quarter head-on push toward the goal.
    /// </summary>
    private Target HomestretchTarget(FieldSample sample)
    {
        float start = 0f;
        float end = _distance;
        if (TryFinalStraight(out UmaYuRaceTrack.Section straight))
        {
            start = straight.Start;
            end = Mathf.Max(straight.Start + 1f, straight.End);
        }
        float fraction = Mathf.Clamp01((sample.Leader - start) / (end - start));
        UmaYuRaceTrack.Pose aim = _track.PoseAt(sample.Aim, sample.AimLane);
        if (fraction < HomestretchHeadOnFraction)
        {
            float aheadMetres = Mathf.Min(sample.Leader + HomestretchOverviewAheadMetres, _distance);
            UmaYuRaceTrack.Pose ahead = _track.PoseAt(aheadMetres, 0f);
            return new Target
            {
                Position = ahead.Position + _track.InfieldDirection(aheadMetres)
                    * HomestretchOverviewSideMetres + Vector3.up * HomestretchOverviewHeightMetres,
                Aim = aim.Position + Vector3.up * EntryAimHeightMetres,
                FieldOfView = HomestretchOverviewFieldOfView,
                Anchor = aheadMetres
            };
        }

        float headOnMetres = Mathf.Min(sample.Leader + HomestretchHeadOnAheadMetres, _distance);
        UmaYuRaceTrack.Pose headOn = _track.PoseAt(headOnMetres, 0f);
        return new Target
        {
            Position = headOn.Position + _track.InfieldDirection(headOnMetres)
                * HomestretchHeadOnSideMetres + Vector3.up * HomestretchHeadOnHeightMetres,
            Aim = aim.Position + Vector3.up * EntryAimHeightMetres,
            FieldOfView = HomestretchHeadOnFieldOfView,
            Anchor = headOnMetres
        };
    }

    /// <summary>
    /// Trackside wire camera just past the goal. While the field is still approaching it frames the
    /// goal; once the clock has passed the line it follows the winner's live pose so the post-finish
    /// seconds never cut to an empty strip of turf before the celebration dolly takes over.
    /// </summary>
    private Target FinishTarget()
    {
        UmaYuRaceTrack.Pose end = _track.PoseAt(_distance, 0f);
        Vector3 infield = _track.InfieldDirection(_distance);
        Vector3 aim = end.Position;
        bool pastLine = _leaderMetres >= _distance;
        if (pastLine && _field != null
            && _field.TryGetWinnerPose(out Vector3 winner, out _))
        {
            aim = winner;
        }
        else if (!pastLine)
        {
            aim = _track.PoseAt(Mathf.Min(_leaderMetres, _distance), 0f).Position;
        }
        return new Target
        {
            Position = end.Position + end.Forward * FinishAheadMetres
                + infield * FinishSideMetres + Vector3.up * FinishHeightMetres,
            Aim = aim + Vector3.up * FinishAimHeightMetres,
            FieldOfView = FinishFieldOfView,
            Anchor = _distance
        };
    }

    /// <summary>Tight trailing shot used by the manual `chase` mode.</summary>
    private Target ChaseTarget(FieldSample sample)
    {
        UmaYuRaceTrack.Pose leader = _track.PoseAt(sample.Aim, sample.AimLane);
        Vector3 infield = _track.InfieldDirection(sample.Aim);
        return new Target
        {
            Position = leader.Position - leader.Forward * ChaseBackMetres
                + infield * ChaseSideMetres + Vector3.up * ChaseHeightMetres,
            Aim = leader.Position + Vector3.up * PackSideAimHeightMetres,
            FieldOfView = ChaseFieldOfView,
            Anchor = Mathf.Max(0f, sample.Aim - ChaseBackMetres)
        };
    }

    /// <summary>
    /// Front portrait dolly: the lens stands ahead of the winning uma on her own overrun heading,
    /// backs away as she jogs and waves, and sways a few degrees so the celebration breathes
    /// without orbiting her head.
    /// </summary>
    private Target WinnerTarget(float posMs)
    {
        if (!TryWinnerPose(posMs, out UmaYuRaceTrack.Pose winner)) return FinishTarget();
        float sway = Mathf.Sin(_postFinishSecs * Mathf.PI * 2f * WinnerSwayHertz)
            * WinnerSwayDegrees;
        Vector3 infield = _track.InfieldDirection(_distance);
        Vector3 offset = Quaternion.AngleAxis(sway, Vector3.up)
            * (winner.Forward * WinnerDollyMetres + infield * WinnerSideMetres);
        return new Target
        {
            Position = winner.Position + offset + Vector3.up * WinnerHeightMetres,
            Aim = winner.Position + Vector3.up * WinnerAimHeightMetres,
            FieldOfView = WinnerFieldOfView,
            Anchor = _distance
        };
    }

    /// <summary>
    /// Where the winning uma is at this instant. The field's rendered pose wins (it already carries
    /// the smoothed overrun the viewer sees); when the character has not resolved yet the pose is
    /// rebuilt from the same <see cref="UmaYuRaceField.RunOutFor"/> trot the field animates.
    /// </summary>
    private bool TryWinnerPose(float posMs, out UmaYuRaceTrack.Pose pose)
    {
        pose = default;
        if (_field != null && _field.TryGetWinnerPose(out Vector3 position, out Vector3 forward))
        {
            pose.Position = position;
            pose.Forward = forward;
            return true;
        }
        if (_slots == null) return false;
        for (int index = 0; index < _slots.Length; index++)
        {
            UmaYuRaceTrace slot = _slots[index];
            if (slot == null || slot.Order != 1) continue;
            if (!slot.TrySample(slot.DurationMs, out _, out float lane, out _)) return false;
            float pastFinishSecs = Mathf.Max(0f, posMs - slot.FinishTimeSecs * 1000f) * 0.001f;
            float metres = _distance
                + UmaYuRaceField.RunOutFor(pastFinishSecs + _postFinishSecs);
            _anchorMetres = metres;
            pose = _track.PoseAtRunOut(metres, lane);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Writes the pose for this frame. A seek, the first pose, any section change that travels
    /// further than <see cref="MaxBlendMetres"/>, and a target jump inside one shot cut or blend
    /// explicitly; ordinary following glides with exponential damping. The aim point has its own
    /// damping so a pan reads like an operator following a runner rather than a rigid lock.
    /// </summary>
    private void Apply(Target target, float deltaTime, bool seeked, bool shotChanged)
    {
        float dt = Mathf.Max(deltaTime, 0.0001f);
        target = ClampClearance(target);
        target = ClearSightline(target);
        _cameraAnchorMetres = target.Anchor;

        if (seeked || !_hasPose)
        {
            _aim = target.Aim;
            _hasAim = true;
            Write(target.Position,
                Quaternion.LookRotation((target.Aim - target.Position).normalized, Vector3.up),
                target.FieldOfView);
            _blendAge = -1f;
            return;
        }

        if (shotChanged && _blendAge >= 0f
            && Vector3.Distance(_blendFromPosition, target.Position) > MaxBlendMetres)
        {
            _aim = target.Aim;
            _hasAim = true;
            Write(target.Position,
                Quaternion.LookRotation((target.Aim - target.Position).normalized, Vector3.up),
                target.FieldOfView);
            _blendAge = -1f;
            return;
        }

        if (!shotChanged && _hasTarget
            && Vector3.Distance(_lastTargetPosition, target.Position) > TargetJumpMetres
            && _blendAge < 0f)
        {
            if (Vector3.Distance(_lastTargetPosition, target.Position) > MaxBlendMetres)
            {
                _aim = target.Aim;
                _hasAim = true;
                Write(target.Position,
                    Quaternion.LookRotation((target.Aim - target.Position).normalized, Vector3.up),
                    target.FieldOfView);
                _lastTargetPosition = target.Position;
                return;
            }
            _blendFromPosition = _camera.transform.position;
            _blendFromRotation = _camera.transform.rotation;
            _blendFromFieldOfView = _camera.fieldOfView;
            _blendAge = 0f;
        }
        _lastTargetPosition = target.Position;
        _hasTarget = true;

        if (_blendAge >= 0f)
        {
            _blendAge += dt;
            float fraction = Mathf.Clamp01(_blendAge / BlendSeconds);
            float ease = fraction * fraction * (3f - 2f * fraction);
            float lift = Mathf.Min(Vector3.Distance(_blendFromPosition, target.Position) * 0.12f, 6f)
                * Mathf.Sin(Mathf.PI * ease);
            Vector3 position = Vector3.Lerp(_blendFromPosition, target.Position, ease)
                + Vector3.up * lift;
            Vector3 look = target.Aim - position;
            Quaternion rotation = look.sqrMagnitude > 0.0001f
                ? Quaternion.Slerp(_blendFromRotation,
                    Quaternion.LookRotation(look.normalized, Vector3.up), ease)
                : _blendFromRotation;
            _aim = target.Aim;
            _hasAim = true;
            Write(position, rotation, Mathf.Lerp(_blendFromFieldOfView, target.FieldOfView, ease));
            if (fraction >= 1f) _blendAge = -1f;
            return;
        }

        _aim = _hasAim
            ? Vector3.Lerp(_aim, target.Aim, 1f - Mathf.Exp(-dt * AimSmoothingPerSecond))
            : target.Aim;
        _hasAim = true;
        float smoothing = 1f - Mathf.Exp(-dt * SmoothingPerSecond);
        Vector3 nextPosition = Vector3.Lerp(_camera.transform.position, target.Position, smoothing);
        Vector3 nextLook = _aim - nextPosition;
        Quaternion nextRotation = nextLook.sqrMagnitude > 0.0001f
            ? Quaternion.LookRotation(nextLook.normalized, Vector3.up)
            : _camera.transform.rotation;
        Write(nextPosition, nextRotation,
            Mathf.Lerp(_camera.fieldOfView, target.FieldOfView, smoothing));
    }

    /// <summary>Keeps the lens at least <see cref="MinCameraClearanceMetres"/> above the course.</summary>
    private Target ClampClearance(Target target)
    {
        float metres = Mathf.Clamp(target.Anchor, 0f, Mathf.Max(0f, _distance));
        float surface = _track.PoseAt(metres, 0f).Position.y;
        if (target.Position.y < surface + MinCameraClearanceMetres)
        {
            target.Position.y = surface + MinCameraClearanceMetres;
        }
        return target;
    }

    /// <summary>
    /// Lifts the lens off scenery that sits directly in front of it (trackside poles, furlong
    /// markers, rail posts). Only hits within <see cref="LensGuardMetres"/> of the camera count, so
    /// the framed runners and the far grandstands can never nudge the shot.
    /// </summary>
    private Target ClearSightline(Target target)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            Vector3 delta = target.Position - target.Aim;
            float length = delta.magnitude;
            if (length < 1f) return target;
            if (!Physics.Linecast(target.Aim, target.Position, out RaycastHit hit, ~0,
                    QueryTriggerInteraction.Ignore))
            {
                return target;
            }
            if (length - hit.distance > LensGuardMetres) return target;
            Vector3 infield = _track.InfieldDirection(
                Mathf.Clamp(target.Anchor, 0f, Mathf.Max(0f, _distance)));
            target.Position += Vector3.up * LensGuardLiftMetres + infield * LensGuardSideMetres;
        }
        return ClampClearance(target);
    }

    private void Write(Vector3 position, Quaternion rotation, float fieldOfView)
    {
        _camera.transform.position = position;
        _camera.transform.rotation = rotation;
        _camera.fieldOfView = fieldOfView;
        _hasPose = true;
    }

    /// <summary>
    /// Finds the continuous bend the leader is inside (or approaching, within
    /// <see cref="CornerLeadMetres"/>) as one merged span. Corners that share a boundary or sit no
    /// more than <see cref="CornerMergeGapMetres"/> apart are one complex, so the lens keeps a
    /// single station through a double apex instead of jumping to a second camera mid-bend.
    /// <paramref name="final"/> is true for the complex that holds the course's last corner.
    /// </summary>
    private bool TryCornerComplex(float metres, out float start, out float end, out bool final)
    {
        start = 0f;
        end = 0f;
        final = false;
        UmaYuRaceTrack.Layout layout = _track.CourseLayout;
        if (layout == null) return false;
        int finalIndex = FinalCornerIndex(layout);
        if (finalIndex < 0) return false;
        float finalStart = layout.Corners[finalIndex].Start;

        int index = 0;
        while (index < layout.Corners.Count)
        {
            UmaYuRaceTrack.Section first = layout.Corners[index++];
            if (first.Length <= 0f) continue;
            float complexStart = first.Start;
            float complexEnd = first.Start + first.Length;
            while (index < layout.Corners.Count)
            {
                UmaYuRaceTrack.Section next = layout.Corners[index];
                if (next.Length <= 0f)
                {
                    index++;
                    continue;
                }
                if (next.Start > complexEnd + CornerMergeGapMetres) break;
                complexEnd = Mathf.Max(complexEnd, next.Start + next.Length);
                index++;
            }

            bool isFinal = complexStart <= finalStart && finalStart <= complexEnd;
            if (metres < complexStart - CornerLeadMetres) continue;
            if (metres > complexEnd + CornerTailMetres) continue;
            start = complexStart;
            end = complexEnd;
            final = isFinal;
            return true;
        }
        return false;
    }

    private static int FinalCornerIndex(UmaYuRaceTrack.Layout layout)
    {
        int index = -1;
        float start = float.MinValue;
        for (int candidate = 0; candidate < layout.Corners.Count; candidate++)
        {
            UmaYuRaceTrack.Section section = layout.Corners[candidate];
            if (section.Length <= 0f || section.Start < start) continue;
            start = section.Start;
            index = candidate;
        }
        return index;
    }

    private bool InsideFinalStraight(float metres)
    {
        if (!TryFinalStraight(out UmaYuRaceTrack.Section straight)) return false;
        return metres >= straight.Start - FinalStraightLeadMetres && metres <= straight.End;
    }

    private bool TryFinalStraight(out UmaYuRaceTrack.Section straight)
    {
        straight = default;
        UmaYuRaceTrack.Layout layout = _track.CourseLayout;
        if (layout == null || layout.Straights.Count == 0) return false;
        int index = -1;
        float end = float.MinValue;
        for (int candidate = 0; candidate < layout.Straights.Count; candidate++)
        {
            UmaYuRaceTrack.Section section = layout.Straights[candidate];
            if (section.End <= section.Start || section.End < end) continue;
            end = section.End;
            index = candidate;
        }
        if (index < 0) return false;
        straight = layout.Straights[index];
        return true;
    }

    private static bool IsStateShot(string shot)
    {
        return shot == ShotEntryWide || shot == ShotGateClose || shot == ShotFinishLine
            || shot == ShotWinner;
    }

    private struct Target
    {
        public Vector3 Position;
        public Vector3 Aim;
        public float FieldOfView;
        /// <summary>Course metre under the station, used for ground clearance and lens nudges.</summary>
        public float Anchor;
    }

    private struct FieldSample
    {
        public float Leader;
        /// <summary>Course metre the shot should aim at (player window, leader, or blend).</summary>
        public float Aim;
        public float AimLane;
    }
}
