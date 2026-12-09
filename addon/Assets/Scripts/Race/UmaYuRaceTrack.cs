using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Track geometry for the 3D race. The racing line is decoded from the game's authored
/// `race/course/{track}/pos/an_pos_race*` lane clips (Plan 1 Phase 2/3): absolute course
/// coordinates, true elevation and per-sample orientation, read through
/// <see cref="UmaYuRacePosClip"/>. Positions are re-parameterized by arc length so the
/// simulator's distance maps linearly onto the real course, and the lane offset grows toward
/// the measured outward side (left of travel on right-turn courses, right of travel on left-turn
/// courses) so every lane stays on the authored surface.
///
/// The schematic constructor stays as the last-resort fallback for a course whose clip is not
/// installed. Nothing here simulates physics: positions come from the Rust trace and are
/// converted with <see cref="PoseAt"/>.
/// </summary>
public sealed class UmaYuRaceTrack
{
    /// <summary>Gate slots the race overlay always exposes, matching the game's 18-horse fields.</summary>
    public const int GateSlots = 18;

    /// <summary>
    /// Stalls per half of the authored gate row. Measured in Plan 1 Phase 2: the shared
    /// `pfb_env_race00000_gate000_000` prefab carries `startgate_door_01..18` with one wider gap
    /// across the middle, so the row is two halves of nine stalls.
    /// </summary>
    private const int GateStallsPerHalf = 9;

    /// <summary>Authored stall pitch in metres, measured on the shared gate prefab.</summary>
    private const float GateStallPitch = 0.625f;

    /// <summary>
    /// Centre-to-centre distance across the gate's middle pair, in metres. The authored row is
    /// 0.625 m per stall except for this one wider gap, so the stall centres cannot be derived
    /// from the simulator's uniform lane width.
    /// </summary>
    private const float GateCentreGap = 1.00625f;

    /// <summary>Measured door-opening clip suffix on each stall's `Animation` component.</summary>
    private const string GateDoorOpenSuffix = "_door_open_bg";

    /// <summary>Measured door-closing clip suffix on each stall's `Animation` component.</summary>
    private const string GateDoorCloseSuffix = "_door_close_bg";

    /// <summary>Front and rear gate child-name prefixes, measured in Plan 1 Phase 2.</summary>
    private const string GateDoorPrefix = "startgate_door";
    private const string GateRearDoorPrefix = "back_door";

    /// <summary>Spacing of the schematic fallback samples, in metres.</summary>
    private const float SampleStep = 1f;

    /// <summary>Corners tighter than this would fold the schematic path; clamped and reported.</summary>
    private const float MinArcRadius = 5f;

    private const float MarkerHeight = 1.4f;
    private const float LineHeight = 0.25f;

    /// <summary>Fewer decoded samples than this is not a racing line.</summary>
    private const int MinimumAuthoredSamples = 8;

    /// <summary>
    /// Largest tolerated gap between the clip's declared distance and the session's course
    /// distance, in metres. Every installed course ships its own clip, so a larger gap means the
    /// candidate belongs to a different course and must not be drawn.
    /// </summary>
    private const int MaximumDistanceSkewMetres = 2;

    /// <summary>Smallest horizontal extent a racing line must span to be a real course.</summary>
    private const float MinimumHorizontalSpan = 100f;

    /// <summary>An overrun clip is joined only when its start lands this close to the finish.</summary>
    private const float OverrunJoinMetres = 25f;

    /// <summary>An overrun clip must head the same way as the finish straight (cosine).</summary>
    private const float OverrunHeadingDot = 0.9f;

    /// <summary>Course geometry as sent by Rust; every distance is in metres.</summary>
    public sealed class Layout
    {
        public float Distance;
        public float HorseLane = 11.25f / 18f;
        public float MaxLaneDistance = 18f;
        /// <summary>1 right, 2 left, other straight.</summary>
        public int Turn;
        public readonly List<Section> Corners = new List<Section>();
        public readonly List<Section> Straights = new List<Section>();
        public readonly List<Slope> Slopes = new List<Slope>();
    }

    /// <summary>One authored course section; straights use `End`, corners use `Length`.</summary>
    public sealed class Section
    {
        public float Start;
        public float Length;
        public float End;
        public int FrontType;
    }

    /// <summary>One authored slope; `Value` is in 1/10000 units, used when no clip is available.</summary>
    public sealed class Slope
    {
        public float Start;
        public float Length;
        public float Value;
    }

    /// <summary>A point on the track and its forward direction, both in world space.</summary>
    public struct Pose
    {
        public Vector3 Position;
        public Vector3 Forward;
    }

    /// <summary>What the build actually produced, reported to Rust in `evt:race_ready.track`.</summary>
    public sealed class Summary
    {
        public string Method = "none";
        public float Distance;
        public int Samples;
        public float Length;
        public float LengthError;
        public float ClosureError;
        public bool Monotone;
        public int Corners;
        public int Straights;
        public int GateSlots;
        public string GateSource = "none";
        /// <summary>Stalls the placed prefab actually carries; 0 when it fell back to markers.</summary>
        public int GateStallDoors;
        /// <summary>Door animations the gate played an open clip on, for the door check.</summary>
        public int GateDoorsOpened;
        public string GoalSource = "none";
        public string Fit = "unknown";
        public string Anchor = "origin";
        /// <summary>Manifest entry the racing line came from, or null for the schematic path.</summary>
        public string Source;
        /// <summary>Manifest entry the overrun tail came from, or null when it is extrapolated.</summary>
        public string OverrunSource;
        /// <summary>Arc metres the decoded line covers per declared course metre.</summary>
        public float DistanceScale = 1f;
        /// <summary>True elevation range of the racing line, in metres.</summary>
        public float ElevationRange;
    }

    private struct Segment
    {
        public bool Corner;
        public float Start;
        public float Length;
    }

    private readonly List<Vector3> _points = new List<Vector3>();
    private readonly List<Vector3> _forwards = new List<Vector3>();
    private readonly List<float> _arc = new List<float>();
    private readonly List<Slope> _slopes = new List<Slope>();
    private readonly List<Vector3> _overrunPoints = new List<Vector3>();
    private readonly List<Vector3> _overrunForwards = new List<Vector3>();
    private readonly List<float> _overrunArc = new List<float>();
    private readonly List<Material> _createdMaterials = new List<Material>();
    private GameObject _root;
    private GameObject _gate;
    private readonly List<Animation> _gateDoors = new List<Animation>();
    private readonly List<float> _gateStalls = new List<float>();
    private Material _yellowMarker;
    private Material _whiteMarker;
    private float _distance;
    private float _horseLane;
    private float _maxLaneDistance;
    private float _arcScale = 1f;
    private int _turn;
    private Layout _layout;
    private bool _authored;
    private bool _gateOpen;
    private bool _gateMirrored;
    private bool _gateReversed;
    private Vector3 _gateForward = Vector3.forward;

    /// <summary>True once a usable path exists.</summary>
    public bool IsBuilt => _points.Count > 1;

    /// <summary>True when the path came from the game's authored racing line.</summary>
    public bool IsAuthored => _authored;

    /// <summary>World-space bounds of the racing line; the debug camera frames it too.</summary>
    public Bounds Bounds { get; private set; }

    /// <summary>Latest build report.</summary>
    public Summary LastSummary { get; private set; } = new Summary();

    /// <summary>
    /// Builds the path, its overrun tail and its gate/finish props under `root`. The authored
    /// racing line wins; the schematic line is built only when no clip is readable.
    /// `surface` is the course surface (`race_load.surface`: 1 turf, 2 dirt) and selects the
    /// authored clip; `courseBounds` is the authored course mesh box, used to report where the
    /// line sits and to anchor the schematic fallback.
    /// </summary>
    public Summary Build(Layout layout, int courseId, int raceId, int trackId, int surface,
        int inout, UmaYuRaceAssets assets, UmaYuRaceAssets.Environment environment, Transform root,
        Bounds courseBounds, int fieldSize, bool debugTrack, List<string> missing, List<string> notes)
    {
        Close();

        var summary = new Summary();
        LastSummary = summary;
        if (layout == null)
        {
            notes?.Add("the session did not send course_layout; no racing line was built");
            return summary;
        }

        _distance = Mathf.Max(1f, layout.Distance);
        _horseLane = Mathf.Max(0.1f, layout.HorseLane);
        _maxLaneDistance = Mathf.Max(_horseLane, layout.MaxLaneDistance);
        _turn = layout.Turn;
        _layout = layout;
        _slopes.AddRange(layout.Slopes);

        var rootObject = new GameObject("UmaYuRaceTrack");
        rootObject.transform.SetParent(root, false);
        _root = rootObject;

        summary.Distance = _distance;
        summary.GateSlots = GateSlots;
        summary.Corners = CountCorners(layout);
        summary.Straights = Mathf.Max(0, layout.Straights.Count);

        if (!TryBuildAuthored(trackId, surface, inout, assets, summary, notes))
        {
            BuildSchematic(layout);
            summary.Method = "fallback_schematic";
            if (CenterOn(courseBounds)) summary.Anchor = "bounds-center";
        }

        summary.Samples = _points.Count;
        summary.Length = _arc[_arc.Count - 1];
        summary.LengthError = Mathf.Abs(summary.Length - _distance) / _distance;
        summary.ClosureError = Vector3.Distance(_points[0], _points[_points.Count - 1]);
        summary.Monotone = IsMonotone();
        if (!summary.Monotone)
        {
            notes?.Add("racing line metre samples are not monotone");
        }
        if (summary.LengthError > 0.03f)
        {
            notes?.Add("racing line length " + summary.Length.ToString("F2") + " m differs from "
                + _distance.ToString("F2") + " m by " + (summary.LengthError * 100f).ToString("F2")
                + "%");
        }

        Bounds = ComputePathBounds();
        summary.Fit = DescribeFit(Bounds, courseBounds);
        summary.DistanceScale = _arcScale;

        BuildOverrun(trackId, surface, assets, summary, notes);

        if (debugTrack) BuildDebugLine(rootObject.transform);
        summary.GoalSource = BuildFinishMarker(rootObject.transform);
        summary.GateSource = BuildGate(rootObject.transform, assets, environment, courseId, raceId,
            fieldSize, debugTrack, missing, notes);
        summary.GateStallDoors = _gateStalls.Count;

        ReportFences(assets, courseId, notes);
        return summary;
    }

    /// <summary>
    /// World pose at `metres` along the course with `laneMetres` outward from the lane-0
    /// reference the solver uses. Positions beyond the course clamp to the start/finish.
    /// </summary>
    public Pose PoseAt(float metres, float laneMetres)
    {
        if (_points.Count == 0)
        {
            return new Pose { Position = Vector3.zero, Forward = Vector3.forward };
        }

        float clamped = Mathf.Clamp(metres, 0f, _distance) * _arcScale;
        int upper = FindSample(_arc, clamped);
        int lower = Mathf.Max(0, upper - 1);
        float span = _arc[upper] - _arc[lower];
        float t = span > 0.0001f ? (clamped - _arc[lower]) / span : 0f;

        Vector3 position = Vector3.Lerp(_points[lower], _points[upper], t);
        Vector3 forward = Vector3.Lerp(_forwards[lower], _forwards[upper], t);
        if (forward.sqrMagnitude < 0.0001f) forward = Vector3.forward;
        forward.Normalize();

        float lane = Mathf.Clamp(laneMetres, 0f, _maxLaneDistance);
        return new Pose
        {
            Position = position + Lateral(forward) * lane,
            Forward = forward
        };
    }

    /// <summary>
    /// World pose at `metres` along the course, continuing past the finish line along the
    /// authored overrun tail when the install provides one and extrapolating along the final
    /// tangent otherwise. Positions on or before the line answer exactly like
    /// <see cref="PoseAt"/>; the caller clamps the run-out distance.
    /// </summary>
    public Pose PoseAtRunOut(float metres, float laneMetres)
    {
        if (metres <= _distance) return PoseAt(metres, laneMetres);
        if (_points.Count == 0)
        {
            return new Pose { Position = Vector3.zero, Forward = Vector3.forward };
        }

        float extra = metres - _distance;
        float lane = Mathf.Clamp(laneMetres, 0f, _maxLaneDistance);

        if (_overrunPoints.Count > 1)
        {
            Vector3 position;
            Vector3 forward;
            if (extra >= _overrunArc[_overrunArc.Count - 1])
            {
                position = _overrunPoints[_overrunPoints.Count - 1];
                forward = _overrunForwards[_overrunForwards.Count - 1];
            }
            else
            {
                int upper = FindSample(_overrunArc, extra);
                int lower = Mathf.Max(0, upper - 1);
                float span = _overrunArc[upper] - _overrunArc[lower];
                float t = span > 0.0001f ? (extra - _overrunArc[lower]) / span : 0f;
                position = Vector3.Lerp(_overrunPoints[lower], _overrunPoints[upper], t);
                forward = Vector3.Lerp(_overrunForwards[lower], _overrunForwards[upper], t);
            }
            if (forward.sqrMagnitude < 0.0001f) forward = _forwards[_forwards.Count - 1];
            forward.Normalize();
            return new Pose { Position = position + Lateral(forward) * lane, Forward = forward };
        }

        Pose end = PoseAt(_distance, laneMetres);
        return new Pose
        {
            Position = end.Position + end.Forward * extra,
            Forward = end.Forward
        };
    }

    /// <summary>Lane index (0 = inside rail) to metres outward, clamped to the course maximum.</summary>
    public float LaneOffsetMetres(int laneIndex)
    {
        return Mathf.Clamp(laneIndex * _horseLane, 0f, _maxLaneDistance);
    }

    /// <summary>
    /// Lateral offset of one gate stall from the lane-0 rail, in metres. With the authored prefab
    /// on the ground this is the prefab's own measured stall centre (see <see cref="_gateStalls"/>),
    /// which the uniform simulator lane grid cannot reproduce; without one it falls back to
    /// <see cref="LaneOffsetMetres"/> so both paths line up on the same rail.
    /// </summary>
    public float GateStallLaneMetres(int slot)
    {
        int index = Mathf.Clamp(slot, 0, GateSlots - 1);
        if (_gate == null) return LaneOffsetMetres(index);
        return Mathf.Max(0f, _gateStalls[GateStallRowIndex(index)]);
    }

    /// <summary>
    /// True when the authored gate's stall row is wide enough for `fieldSize` horses. A per-track
    /// prefab can carry fewer stalls than the 18-slot overlay (Ooi's `race00100` row has 16), so the
    /// caller only accepts it when every slot in play has its own door.
    /// </summary>
    public bool GateFits(int fieldSize)
    {
        return _gate == null || fieldSize <= _gateStalls.Count;
    }

    /// <summary>Stall doors the placed authored gate carries (0 without a prefab).</summary>
    public int GateStallDoors => _gateStalls.Count;

    /// <summary>
    /// Authored offset of one stall from the row's inside end, in metres, on the shared
    /// `pfb_env_race00000_gate000_000` row that Plan 1 Phase 2 measured: 0.625 m pitch with one
    /// 1.00625 m gap across the middle pair. Used only as the documented fallback layout while no
    /// authored gate is on the ground; a loaded prefab is measured instead (see
    /// <see cref="GateStallLaneMetres"/>), because per-track rows differ — Ooi's carries 16 stalls
    /// on a uniform 0.625 m pitch with no centre gap.
    /// </summary>
    public static float GateStallOffsetMetres(int slot)
    {
        int index = Mathf.Clamp(slot, 0, GateSlots - 1);
        if (index < GateStallsPerHalf) return index * GateStallPitch;
        return (GateStallsPerHalf - 1) * GateStallPitch + GateCentreGap
            + (index - GateStallsPerHalf) * GateStallPitch;
    }

    /// <summary>
    /// Row index of one overlay slot inside the placed prefab's own stall list. A right-turn
    /// course grows its lanes away from the prefab's +X end, so the row is read back to front.
    /// </summary>
    private int GateStallRowIndex(int slot)
    {
        int count = _gateStalls.Count;
        if (count == 0) return 0;
        int index = Mathf.Clamp(slot, 0, GateSlots - 1);
        if (_gateMirrored) index = count - 1 - Mathf.Min(index, count - 1);
        return Mathf.Clamp(index, 0, count - 1);
    }

    /// <summary>
    /// Local X of one stall inside the authored gate prefab, measured from the row's own stall
    /// list. The prefab's +X is the row axis and its origin is the inside end (stall 1 at x = 0), so
    /// a mirrored course reads the same list from its far end.
    /// </summary>
    private float GateStallLocalX(int slot)
    {
        return _gateStalls[GateStallRowIndex(slot)];
    }

    /// <summary>
    /// World pose of one start-gate stall. With an authored gate on the ground this follows the
    /// prefab's own stall centres and opening direction; without one it falls back to the uniform
    /// lane offsets so a field can still be lined up.
    /// </summary>
    public Pose GateSlotPose(int slot)
    {
        int index = Mathf.Clamp(slot, 0, GateSlots - 1);
        if (_gate != null)
        {
            Transform gate = _gate.transform;
            Vector3 local = new Vector3(GateStallLocalX(index), 0f, 0f);
            return new Pose
            {
                Position = gate.TransformPoint(local),
                // A rear-facing prefab is yawed half a turn so its doors stand ahead of the field;
                // the horses must still look down the course, so the pose keeps the track heading.
                Forward = _gateForward
            };
        }
        return PoseAt(0f, LaneOffsetMetres(index));
    }

    /// <summary>World position of one of the 18 start-gate slots.</summary>
    public Vector3 GateSlotPosition(int slot)
    {
        return GateSlotPose(slot).Position;
    }

    /// <summary>Middle of the 18 gate slots; the close-up camera aims here.</summary>
    public Vector3 GateCenter
    {
        get
        {
            int middle = GateSlots / 2;
            return (GateSlotPosition(middle) + GateSlotPosition(middle - 1)) * 0.5f;
        }
    }

    /// <summary>
    /// The placed start-gate prefab's transform, or null when no gate resolved. Its `+X` runs along
    /// the stall row from the first stall, which is the convention the gate's own name plate is
    /// authored in, so a caller can parent that plate without recomputing the row.
    /// </summary>
    public Transform GateTransform => _gate != null ? _gate.transform : null;

    /// <summary>Width of the gate row, in metres: the placed prefab's own measured row when it exists.</summary>
    public float GateWidth
    {
        get
        {
            if (_gate != null && _gateStalls.Count > 1)
            {
                return _gateStalls[_gateStalls.Count - 1] - _gateStalls[0];
            }
            return GateSlots * _horseLane;
        }
    }

    /// <summary>Widest lane offset the course allows, in metres, matching <see cref="PoseAt"/>.</summary>
    public float MaxLaneMetres => _maxLaneDistance;

    /// <summary>
    /// Arc length of the authored overrun tail, in metres (a full lap: the clip starts on the
    /// finish line and returns to it). <see cref="PoseAtRunOut"/> clamps at this point, so the
    /// field keeps its post-finish cool-down inside it instead of stacking every runner on the
    /// last sample. Zero when the tail is extrapolated from the final tangent, which has no end.
    /// </summary>
    public float OverrunLengthMetres =>
        _overrunArc.Count > 1 ? _overrunArc[_overrunArc.Count - 1] : 0f;

    /// <summary>
    /// Sign of the lateral axis in a yaw measured about world up. A right-turn course grows its
    /// lanes to the left of travel, a left-turn (or straight) course to the right, so the field
    /// reads this to yaw and lean a runner toward the lane she is moving into.
    /// </summary>
    public int LateralSign => _turn == 1 ? -1 : 1;

    /// <summary>
    /// The authored course sections sent by Rust (`course_layout`), kept so the broadcast camera
    /// can anchor its shots on the real corners and straights. Null when the session sent none.
    /// </summary>
    public Layout CourseLayout => _layout;

    /// <summary>The forward direction at the start gate.</summary>
    public Vector3 StartForward => PoseAt(0f, 0f).Forward;

    /// <summary>
    /// Unit direction pointing away from the racing line toward the open infield at
    /// <paramref name="metres"/>. Lanes grow outward (see <see cref="Lateral"/>), so the infield
    /// lies on the opposite side; Phase 8 measured that against the decoded lap centre on six
    /// courses (Nakayama +494.5°, Hakodate +179.8° and Ooi +179.9° right-turn, Tokyo −359.8°,
    /// Niigata −185.5° and Longchamp −359.9° left-turn), where the centroid sat on the inside of
    /// the turn every time. A camera standing here looks across the running pack from open ground
    /// instead of from inside the grandstands that line the outer side.
    /// </summary>
    public Vector3 InfieldDirection(float metres)
    {
        return -Lateral(PoseAt(metres, 0f).Forward);
    }

    /// <summary>
    /// Opens or closes the authored gate doors through the clips each door already carries
    /// (`*_door_open_bg` / `*_door_close_bg`, measured in Plan 1 Phase 2). Returns false when no
    /// authored gate is on the ground, so the caller can leave the door state alone.
    /// </summary>
    public bool SetGateOpen(bool open)
    {
        if (_gateDoors.Count == 0 || _gateOpen == open) return _gateDoors.Count > 0;

        string suffix = open ? GateDoorOpenSuffix : GateDoorCloseSuffix;
        int opened = 0;
        for (int index = 0; index < _gateDoors.Count; index++)
        {
            Animation door = _gateDoors[index];
            if (door == null) continue;
            string clip = FindDoorClip(door, suffix);
            if (clip == null) continue;
            door.Stop();
            door.Play(clip);
            if (open) opened++;
        }
        if (opened > 0 || !open)
        {
            _gateOpen = open;
            if (open) LastSummary.GateDoorsOpened = opened;
        }
        return opened > 0 || !open;
    }

    /// <summary>True while the authored gate doors are in their open state.</summary>
    public bool IsGateOpen => _gateOpen;

    /// <summary>The door clip name whose suffix matches, or null when the door carries none.</summary>
    private static string FindDoorClip(Animation door, string suffix)
    {
        foreach (AnimationState state in door)
        {
            if (state == null || state.clip == null) continue;
            if (state.clip.name.EndsWith(suffix, StringComparison.Ordinal)) return state.clip.name;
        }
        return null;
    }

    /// <summary>
    /// Rise-over-run at `metres`: the authored line's own elevation gradient when the racing line
    /// came from a clip, otherwise the simulator's slope table (1/10000 units).
    /// </summary>
    public float SlopeAt(float metres)
    {
        if (_authored && _points.Count > 1)
        {
            float arc = Mathf.Clamp(metres, 0f, _distance) * _arcScale;
            int upper = FindSample(_arc, arc);
            int lower = Mathf.Max(0, upper - 1);
            float run = (_arc[upper] - _arc[lower]) / _arcScale;
            if (run > 0.01f)
            {
                return (_points[upper].y - _points[lower].y) / run;
            }
            return 0f;
        }

        for (int index = 0; index < _slopes.Count; index++)
        {
            Slope slope = _slopes[index];
            if (metres < slope.Start || metres > slope.Start + slope.Length) continue;
            return slope.Value / 10000f;
        }
        return 0f;
    }

    /// <summary>Destroys the markers, the authored gate instance and the materials it created.</summary>
    public void Close()
    {
        if (_root != null)
        {
            UnityEngine.Object.Destroy(_root);
        }
        _root = null;
        for (int index = 0; index < _createdMaterials.Count; index++)
        {
            if (_createdMaterials[index] != null)
            {
                UnityEngine.Object.Destroy(_createdMaterials[index]);
            }
        }
        _createdMaterials.Clear();
        _yellowMarker = null;
        _whiteMarker = null;
        _gate = null;
        _gateDoors.Clear();
        _gateOpen = false;
        _gateMirrored = false;
        _gateReversed = false;
        _gateForward = Vector3.forward;
        _points.Clear();
        _forwards.Clear();
        _arc.Clear();
        _slopes.Clear();
        _overrunPoints.Clear();
        _overrunForwards.Clear();
        _overrunArc.Clear();
        _arcScale = 1f;
        _authored = false;
        _layout = null;
    }

    private static int CountCorners(Layout layout)
    {
        int corners = 0;
        for (int index = 0; index < layout.Corners.Count; index++)
        {
            if (layout.Corners[index].Length > 0f) corners++;
        }
        return corners;
    }

    /// <summary>
    /// Fills the path from the first readable authored racing line. Candidates are ordered exact
    /// course first by <see cref="UmaYuRaceAssets.FindPosClipCandidates"/>, so the loop stops at
    /// the first clip that decodes into a real course of the expected length.
    /// </summary>
    private bool TryBuildAuthored(int trackId, int surface, int inout, UmaYuRaceAssets assets,
        Summary summary, List<string> notes)
    {
        if (assets == null || trackId <= 0) return false;

        List<string> candidates = assets.FindPosClipCandidates(trackId,
            Mathf.RoundToInt(_distance), surface, inout);
        for (int index = 0; index < candidates.Count; index++)
        {
            string entry = candidates[index];
            if (!UmaYuRaceAssets.TryLoadPosClip(entry, out UmaYuRacePosClip.Data data,
                    out string reason))
            {
                notes?.Add("race line " + entry + ": " + reason);
                continue;
            }
            if (!Accept(data, out string reject))
            {
                notes?.Add("race line " + entry + ": " + reject);
                continue;
            }

            FillFromClip(data);
            summary.Method = "authored_pos";
            summary.Source = entry;
            summary.Anchor = "authored";
            summary.ElevationRange = ElevationRange();
            notes?.Add("racing line " + entry + " (arc " + _arc[_arc.Count - 1].ToString("F1")
                + " m, " + _points.Count + " samples, elevation " + summary.ElevationRange
                    .ToString("F2") + " m)");
            return true;
        }
        return false;
    }

    /// <summary>
    /// Rejects a decoded clip that cannot be this course: a course distance too far off the
    /// session's own, too few samples, or a line that spans less than a real track.
    /// </summary>
    private bool Accept(UmaYuRacePosClip.Data data, out string reason)
    {
        reason = null;
        if (data == null || data.Count < MinimumAuthoredSamples)
        {
            reason = "clip has " + (data?.Count ?? 0) + " usable samples";
            return false;
        }
        if (data.Distance <= 0
            || Mathf.Abs(data.Distance - _distance) > MaximumDistanceSkewMetres)
        {
            reason = "clip is authored for " + data.Distance + " m, not "
                + _distance.ToString("F0") + " m";
            return false;
        }

        float minX = data.X[0];
        float maxX = data.X[0];
        float minZ = data.Z[0];
        float maxZ = data.Z[0];
        for (int index = 1; index < data.Count; index++)
        {
            minX = Mathf.Min(minX, data.X[index]);
            maxX = Mathf.Max(maxX, data.X[index]);
            minZ = Mathf.Min(minZ, data.Z[index]);
            maxZ = Mathf.Max(maxZ, data.Z[index]);
        }
        if (Mathf.Max(maxX - minX, maxZ - minZ) < MinimumHorizontalSpan)
        {
            reason = "clip spans only " + Mathf.Max(maxX - minX, maxZ - minZ).ToString("F1")
                + " m";
            return false;
        }
        return true;
    }

    /// <summary>Copies one decoded clip into the arc-length table the sampler queries.</summary>
    private void FillFromClip(UmaYuRacePosClip.Data data)
    {
        _points.Clear();
        _forwards.Clear();
        _arc.Clear();
        _authored = true;

        float travelled = 0f;
        for (int index = 0; index < data.Count; index++)
        {
            _points.Add(new Vector3(data.X[index], data.Y[index], data.Z[index]));
            if (index > 0)
            {
                travelled += Vector3.Distance(_points[index - 1], _points[index]);
            }
            _arc.Add(travelled);
        }

        for (int index = 0; index < _points.Count; index++)
        {
            int from = Mathf.Max(0, index - 1);
            int to = Mathf.Min(_points.Count - 1, index + 1);
            Vector3 delta = _points[to] - _points[from];
            var horizontal = new Vector3(delta.x, 0f, delta.z);
            _forwards.Add(horizontal.sqrMagnitude > 0.0001f ? horizontal.normalized : Vector3.forward);
        }
        // The decoded line never exactly reaches the declared distance, so the sampler scales
        // distances by the measured arc; the finish then lands on the authored last sample.
        _arcScale = travelled > 1f ? travelled / _distance : 1f;
    }

    private float ElevationRange()
    {
        float min = _points[0].y;
        float max = _points[0].y;
        for (int index = 1; index < _points.Count; index++)
        {
            min = Mathf.Min(min, _points[index].y);
            max = Mathf.Max(max, _points[index].y);
        }
        return max - min;
    }

    /// <summary>
    /// Builds the post-finish tail from the track's `an_pos_race{track}_01_0000_*` lap clip: it
    /// starts at the finish line heading the same way and follows the real course, so a finishing
    /// field keeps running on track instead of leaving the map. Candidates whose start does not
    /// land on this finish are skipped, and no clip leaves the tail to extrapolate the tangent.
    /// </summary>
    private void BuildOverrun(int trackId, int surface, UmaYuRaceAssets assets, Summary summary,
        List<string> notes)
    {
        _overrunPoints.Clear();
        _overrunForwards.Clear();
        _overrunArc.Clear();
        summary.OverrunSource = null;
        if (assets == null || _points.Count < 2 || trackId <= 0) return;

        Vector3 finish = _points[_points.Count - 1];
        Vector3 heading = _forwards[_forwards.Count - 1];
        List<string> candidates = assets.FindOverrunClipCandidates(trackId, surface);
        for (int index = 0; index < candidates.Count; index++)
        {
            string entry = candidates[index];
            if (!UmaYuRaceAssets.TryLoadPosClip(entry, out UmaYuRacePosClip.Data data,
                    out string reason))
            {
                notes?.Add("overrun " + entry + ": " + reason);
                continue;
            }
            if (data == null || data.Count < MinimumAuthoredSamples)
            {
                notes?.Add("overrun " + entry + ": only " + (data?.Count ?? 0) + " samples");
                continue;
            }

            var points = new List<Vector3>(data.Count);
            for (int sample = 0; sample < data.Count; sample++)
            {
                points.Add(new Vector3(data.X[sample], data.Y[sample], data.Z[sample]));
            }

            // The lap clip is authored as a closed circuit that begins a few metres past the
            // finish and ends back on it (measured: 0.0–2.2 m, heading within 1°), so the overrun
            // tail is the clip read from its first sample.
            float joinDistance = Vector3.Distance(points[0], finish);
            if (joinDistance > OverrunJoinMetres)
            {
                notes?.Add("overrun " + entry + ": starts " + joinDistance.ToString("F1")
                    + " m from the finish");
                continue;
            }
            Vector3 joinHeading = points[3] - points[0];
            joinHeading.y = 0f;
            if (joinHeading.sqrMagnitude < 0.0001f
                || Vector3.Dot(joinHeading.normalized, heading) < OverrunHeadingDot)
            {
                notes?.Add("overrun " + entry + ": heads away from the finish straight");
                continue;
            }

            // Shift the tail so its join coincides with the drawn finish point exactly.
            Vector3 shift = finish - points[0];
            float travelled = 0f;
            for (int sample = 0; sample < points.Count; sample++)
            {
                Vector3 point = points[sample] + shift;
                _overrunPoints.Add(point);
                if (_overrunPoints.Count > 1)
                {
                    travelled += Vector3.Distance(_overrunPoints[_overrunPoints.Count - 2], point);
                }
                _overrunArc.Add(travelled);
            }
            for (int sample = 0; sample < _overrunPoints.Count; sample++)
            {
                int from = Mathf.Max(0, sample - 1);
                int to = Mathf.Min(_overrunPoints.Count - 1, sample + 1);
                Vector3 delta = _overrunPoints[to] - _overrunPoints[from];
                var horizontal = new Vector3(delta.x, 0f, delta.z);
                _overrunForwards.Add(horizontal.sqrMagnitude > 0.0001f
                    ? horizontal.normalized
                    : heading);
            }

            summary.OverrunSource = entry;
            notes?.Add("overrun " + entry + " (" + (_overrunPoints.Count)
                + " samples from the finish line)");
            return;
        }
    }

    private void BuildSchematic(Layout layout)
    {
        List<Segment> segments = BuildSegments(layout);
        float cornerLength = 0f;
        for (int index = 0; index < segments.Count; index++)
        {
            if (!segments[index].Corner) continue;
            cornerLength += segments[index].Length;
        }
        float radius = cornerLength > 0f
            ? Mathf.Max(MinArcRadius, cornerLength / (2f * Mathf.PI))
            : 0f;
        Sample(segments, radius);
        _arcScale = _arc[_arc.Count - 1] > 1f ? _arc[_arc.Count - 1] / _distance : 1f;
    }

    private static List<Segment> BuildSegments(Layout layout)
    {
        var events = new List<Segment>();
        for (int index = 0; index < layout.Corners.Count; index++)
        {
            Section corner = layout.Corners[index];
            if (corner.Length <= 0f) continue;
            events.Add(new Segment { Corner = true, Start = corner.Start, Length = corner.Length });
        }
        for (int index = 0; index < layout.Straights.Count; index++)
        {
            Section straight = layout.Straights[index];
            float length = straight.End - straight.Start;
            if (length <= 0f) continue;
            events.Add(new Segment { Corner = false, Start = straight.Start, Length = length });
        }
        events.Sort((a, b) =>
        {
            int byStart = a.Start.CompareTo(b.Start);
            if (byStart != 0) return byStart;
            return a.Corner == b.Corner ? 0 : (a.Corner ? -1 : 1);
        });

        var segments = new List<Segment>();
        float cursor = 0f;
        for (int index = 0; index < events.Count; index++)
        {
            Segment segment = events[index];
            if (segment.Start > cursor + 0.0001f)
            {
                segments.Add(new Segment { Corner = false, Start = cursor, Length = segment.Start - cursor });
                cursor = segment.Start;
            }
            float end = segment.Start + segment.Length;
            if (end <= cursor + 0.0001f) continue;
            float start = Mathf.Max(segment.Start, cursor);
            segments.Add(new Segment
            {
                Corner = segment.Corner,
                Start = start,
                Length = end - start
            });
            cursor = end;
        }
        if (cursor < layout.Distance - 0.0001f)
        {
            segments.Add(new Segment
            {
                Corner = false,
                Start = cursor,
                Length = layout.Distance - cursor
            });
        }
        return segments;
    }

    private void Sample(List<Segment> segments, float radius)
    {
        int sign = _turn == 1 ? 1 : (_turn == 2 ? -1 : 0);
        Vector3 point = Vector3.zero;
        float yaw = 0f;
        float travelled = 0f;
        _points.Add(point);
        _forwards.Add(Vector3.forward);
        _arc.Add(0f);

        for (int index = 0; index < segments.Count; index++)
        {
            Segment segment = segments[index];
            int steps = Mathf.Max(1, Mathf.CeilToInt(segment.Length / SampleStep));
            float stepLength = segment.Length / steps;
            for (int step = 0; step < steps; step++)
            {
                if (segment.Corner && radius > 0f && sign != 0)
                {
                    float turn = sign * stepLength / radius;
                    yaw += turn;
                }
                point += new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw)) * stepLength;
                travelled += stepLength;
                _points.Add(point);
                _forwards.Add(new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw)));
                _arc.Add(travelled);
            }
        }

        // A corner-only course without a direction cannot bend; the segments still form a line.
        if (_arc[_arc.Count - 1] <= 0f)
        {
            _arc.Add(_distance);
            _points.Add(Vector3.forward * _distance);
            _forwards.Add(Vector3.forward);
        }
    }

    private bool IsMonotone()
    {
        for (int index = 1; index < _arc.Count; index++)
        {
            if (_arc[index] < _arc[index - 1] - 0.001f) return false;
        }
        return true;
    }

    /// <summary>Index of the first sample at or past `metres` on a cumulative arc table.</summary>
    private static int FindSample(List<float> arc, float metres)
    {
        int low = 0;
        int high = arc.Count - 1;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (arc[middle] < metres)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }
        return low;
    }

    /// <summary>
    /// Outward direction from the lane-0 reference at this heading. Measured in Phase 3 against
    /// the authored lap centre: a right-turn course keeps its infield on the right of travel, so
    /// lanes grow to the left, and a left-turn course mirrors that.
    /// </summary>
    private Vector3 Lateral(Vector3 forward)
    {
        Vector3 right = Vector3.Cross(Vector3.up, forward);
        if (right.sqrMagnitude < 0.0001f) return Vector3.right;
        right.Normalize();
        return _turn == 1 ? -right : right;
    }

    /// <summary>
    /// Moves the schematic loop so its horizontal centre matches the authored course surface.
    /// The path length is unchanged (translation only) and the authored line is never shifted.
    /// </summary>
    private bool CenterOn(Bounds course)
    {
        if (course.size.x < 1f || course.size.z < 1f) return false;
        Bounds path = new Bounds(_points[0], Vector3.one);
        for (int index = 0; index < _points.Count; index++)
        {
            path.Encapsulate(_points[index]);
        }
        var delta = new Vector3(course.center.x - path.center.x, 0f,
            course.center.z - path.center.z);
        if (delta.sqrMagnitude < 0.0001f) return false;
        for (int index = 0; index < _points.Count; index++)
        {
            _points[index] += delta;
        }
        return true;
    }

    private Bounds ComputePathBounds()
    {
        Bounds bounds = new Bounds(_points[0], Vector3.one);
        for (int index = 0; index < _points.Count; index++)
        {
            bounds.Encapsulate(_points[index]);
        }
        for (int index = 0; index < _overrunPoints.Count; index++)
        {
            bounds.Encapsulate(_overrunPoints[index]);
        }
        float width = GateSlots * _horseLane;
        bounds.Expand(new Vector3(width, MarkerHeight, width));
        return bounds;
    }

    private static string DescribeFit(Bounds path, Bounds course)
    {
        if (course.size.sqrMagnitude < 0.001f) return "unknown";
        Bounds expanded = course;
        expanded.Expand(new Vector3(20f, 20f, 20f));
        bool minInside = expanded.Contains(new Vector3(path.min.x, expanded.center.y, path.min.z));
        bool maxInside = expanded.Contains(new Vector3(path.max.x, expanded.center.y, path.max.z));
        if (minInside && maxInside) return "inside";
        return minInside || maxInside ? "partial" : "outside";
    }

    private void BuildDebugLine(Transform parent)
    {
        Shader shader = Shader.Find("Sprites/Default");
        if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null) shader = Shader.Find("Unlit/Color");
        if (shader == null) return;

        var material = new Material(shader);
        SetMaterialColor(material, new Color(1f, 0.85f, 0.1f));
        _createdMaterials.Add(material);

        var lineObject = new GameObject("UmaYuRaceSpline");
        lineObject.transform.SetParent(parent, false);
        LineRenderer line = lineObject.AddComponent<LineRenderer>();
        line.useWorldSpace = false;
        line.widthMultiplier = 0.4f;
        line.sharedMaterial = material;
        line.startColor = new Color(1f, 0.85f, 0.1f);
        line.endColor = new Color(1f, 0.85f, 0.1f);

        int stride = Mathf.Max(1, Mathf.RoundToInt(2f / SampleStep));
        int count = 1 + (_points.Count - 1) / stride;
        var positions = new Vector3[count];
        int written = 0;
        for (int index = 0; index < _points.Count; index += stride)
        {
            positions[written++] = _points[index] + Vector3.up * LineHeight;
        }
        positions[count - 1] = _points[_points.Count - 1] + Vector3.up * LineHeight;
        line.positionCount = count;
        line.SetPositions(positions);
    }

    /// <summary>
    /// Places the finish line as a thin unobtrusive strip laid on the surface between the rails.
    /// The authored goal props arrive with the Phase 5 trackside load, so this only needs to read
    /// as a line on the ground from a broadcast camera rather than a floating white box.
    /// </summary>
    private string BuildFinishMarker(Transform parent)
    {
        Pose pose = PoseAt(_distance, 0f);
        float width = GateSlots * _horseLane;
        var marker = GameObject.CreatePrimitive(PrimitiveType.Cube);
        marker.name = "UmaYuRaceFinishLine";
        marker.transform.SetParent(parent, false);
        marker.transform.position = pose.Position + Lateral(pose.Forward) * (width * 0.5f)
            + Vector3.up * 0.02f;
        marker.transform.rotation = Quaternion.LookRotation(pose.Forward, Vector3.up);
        marker.transform.localScale = new Vector3(width, 0.02f, 0.3f);
        ApplyMarkerMaterial(marker, Color.white);
        return "marker";
    }

    /// <summary>
    /// Instantiates the authored start gate and lines its stall row up with the racing line.
    /// The prefab's origin is the inside end of the row (stall 1 at x = 0, measured in Plan 1
    /// Phase 2), so the instance is anchored from whichever end puts stall 1 on the inside rail and
    /// its local +X is rotated onto the track's lateral axis. Without an authored prefab the row of
    /// slot markers is the only gate, which keeps a field lineable on a degraded install.
    /// </summary>
    private string BuildGate(Transform parent, UmaYuRaceAssets assets,
        UmaYuRaceAssets.Environment environment, int courseId, int raceId, int fieldSize,
        bool debugTrack, List<string> missing, List<string> notes)
    {
        string source = "markers";
        _gate = null;
        _gateDoors.Clear();
        _gateOpen = false;
        _gateForward = PoseAt(0f, 0f).Forward;

        if (assets != null && environment != null)
        {
            if (assets.LoadGate(environment, courseId, raceId, out GameObject prefab,
                    out string entry, out string reason))
            {
                if (!TryPlaceGate(prefab, fieldSize, parent, out string shortReason))
                {
                    // A per-track prefab can carry fewer stalls than the field (Ooi's row has 16)
                    // or the install can be damaged; the shared 18-stall row is the documented
                    // fallback, so a field is never drawn onto a partial gate.
                    missing?.Add(entry + ": " + shortReason);
                    string sharedShort = null;
                    if (assets.LoadSharedGate(environment, out GameObject shared,
                            out string sharedEntry, out string sharedReason)
                        && TryPlaceGate(shared, fieldSize, parent, out sharedShort))
                    {
                        entry = sharedEntry;
                    }
                    else
                    {
                        missing?.Add((sharedEntry ?? "shared gate") + ": "
                            + (sharedShort ?? "not placed") + " (" + sharedReason + ")");
                    }
                }

                if (_gate != null)
                {
                    source = "prefab";
                    Renderer[] renderers = _gate.GetComponentsInChildren<Renderer>(true);
                    notes?.Add("start gate " + entry + " loaded (" + renderers.Length
                        + " renderers, " + _gateDoors.Count + " doors, " + _gateStalls.Count
                        + " stalls"
                        + (_gateMirrored ? ", mirrored row" : string.Empty)
                        + (_gateReversed ? ", reversed facing" : string.Empty) + ")");
                }
            }
            else
            {
                missing?.Add(entry + ": " + reason);
            }
        }

        // The slot markers are debug geometry: with an authored gate on the ground the row is
        // already legible, so the yellow posts and numbers only appear when asked for.
        if (debugTrack || _gate == null) BuildSlotMarkers(parent);
        return source;
    }

    /// <summary>
    /// Instantiates one gate prefab, measures its own stall row, rejects it when the row has fewer
    /// stalls than the field in play, and aligns it onto the racing line. The prefab's authored
    /// facing is measured rather than assumed: `gate000`-style rows put the door boxes on local +Z
    /// and `gate001`-style rows on local −Z (Plan 1 Phase 2 / the 2026-11-21 probe), so a
    /// rear-facing variant is yawed 180° to keep its doors ahead of the horses while the horses
    /// themselves still face the running direction. Returns false without touching the scene when
    /// the prefab is unusable.
    /// </summary>
    private bool TryPlaceGate(GameObject prefab, int fieldSize, Transform parent, out string reason)
    {
        reason = null;
        if (prefab == null)
        {
            reason = "no prefab";
            return false;
        }

        var gate = UnityEngine.Object.Instantiate(prefab, parent);
        gate.name = "race_start_gate";
        gate.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);

        var stallDoors = new List<Animation>();
        var allDoors = new List<Animation>();
        Animation[] animations = gate.GetComponentsInChildren<Animation>(true);
        for (int index = 0; index < animations.Length; index++)
        {
            Animation animation = animations[index];
            if (animation == null) continue;
            string name = animation.gameObject.name;
            if (name.StartsWith(GateDoorPrefix, StringComparison.Ordinal))
            {
                stallDoors.Add(animation);
                allDoors.Add(animation);
            }
            else if (name.StartsWith(GateRearDoorPrefix, StringComparison.Ordinal))
            {
                allDoors.Add(animation);
            }
        }

        // The row's own centres are measured, not assumed: the shared row has 18 stalls with a
        // wider middle gap, while a per-track row may have 16 or 9 stalls evenly spaced.
        stallDoors.Sort(CompareDoorName);
        var stallCentres = new List<float>(stallDoors.Count);
        Vector3 doorSum = Vector3.zero;
        for (int index = 0; index < stallDoors.Count; index++)
        {
            Transform door = stallDoors[index].transform;
            stallCentres.Add(door.localPosition.x);
            doorSum += door.localPosition;
        }

        int needed = Mathf.Clamp(fieldSize, 1, GateSlots);
        if (stallCentres.Count < needed)
        {
            reason = "prefab carries " + stallCentres.Count + " stall doors, the field needs "
                + needed;
            UnityEngine.Object.Destroy(gate);
            return false;
        }

        // Doors ahead of the row's origin have positive local Z. A negative mean means the prefab
        // was authored for the opposite running direction, so it is yawed half a turn.
        float meanLocalZ = stallCentres.Count > 0 ? doorSum.z / stallCentres.Count : 0f;
        _gateReversed = meanLocalZ < 0f;

        Pose start = PoseAt(0f, 0f);
        Vector3 outward = Lateral(start.Forward);
        Quaternion face = Quaternion.LookRotation(start.Forward, Vector3.up);
        if (_gateReversed) face *= Quaternion.Euler(0f, 180f, 0f);

        // The row's +X runs from its first stall to its last and its doors look along the running
        // direction, so +X maps onto the world right of travel. On a right-turn course the lanes
        // grow to the left instead, so the row is anchored from its far end and the stalls are
        // mapped back to front. Both choices are read off the track's own outward axis.
        _gateMirrored = Vector3.Dot(face * Vector3.right, outward) < 0f;
        float rowLength = stallCentres[stallCentres.Count - 1] - stallCentres[0];
        Vector3 origin = start.Position + (_gateMirrored ? outward * rowLength : Vector3.zero);
        gate.transform.SetPositionAndRotation(origin, face);

        _gate = gate;
        _gateDoors.Clear();
        _gateDoors.AddRange(allDoors);
        _gateStalls.Clear();
        for (int index = 0; index < stallCentres.Count; index++)
        {
            _gateStalls.Add(stallCentres[index] - stallCentres[0]);
        }
        _gateOpen = false;
        return true;
    }

    /// <summary>Orders door transforms by their authored stall number (`startgate_door_01…`).</summary>
    private static int CompareDoorName(Animation left, Animation right)
    {
        return string.CompareOrdinal(left.gameObject.name, right.gameObject.name);
    }

    private void BuildSlotMarkers(Transform parent)
    {
        var slots = new GameObject("UmaYuRaceGateSlots");
        slots.transform.SetParent(parent, false);
        for (int slot = 0; slot < GateSlots; slot++)
        {
            Pose pose = GateSlotPose(slot);
            var post = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            post.name = "gate_slot_" + (slot + 1).ToString("D2");
            post.transform.SetParent(slots.transform, false);
            post.transform.position = pose.Position + Vector3.up * (MarkerHeight * 0.5f);
            post.transform.localScale = new Vector3(0.12f, MarkerHeight * 0.5f, 0.12f);
            ApplyMarkerMaterial(post, new Color(1f, 0.9f, 0.2f));

            var label = new GameObject("gate_slot_label_" + (slot + 1).ToString("D2"));
            label.transform.SetParent(slots.transform, false);
            label.transform.position = pose.Position + Vector3.up * (MarkerHeight + 0.35f);
            label.transform.rotation = Quaternion.LookRotation(pose.Forward, Vector3.up);
            TextMesh text = label.AddComponent<TextMesh>();
            text.text = (slot + 1).ToString();
            text.fontSize = 64;
            text.characterSize = 0.12f;
            text.anchor = TextAnchor.MiddleCenter;
            text.alignment = TextAlignment.Center;
            text.color = Color.black;
        }
    }

    /// <summary>
    /// Records a course whose `race_fence_set` row cannot be read. The rail selection itself is
    /// applied by <see cref="UmaYuRaceAssets.ApplyRails"/> on the course prefab and reported in
    /// `evt:race_ready.scenery.rails`, so this only reports the unreadable case.
    /// </summary>
    private static void ReportFences(UmaYuRaceAssets assets, int courseId, List<string> notes)
    {
        UmaYuRaceAssets.CourseSet course = assets?.FindCourse(courseId);
        if (course == null || course.FenceSet <= 0) return;
        UmaYuRaceAssets.FenceSet fences = assets.FindFenceSet(course.FenceSet);
        if (fences == null)
        {
            notes?.Add("race_fence_set/" + course.FenceSet + " is not readable");
        }
    }

    private static void SetMaterialColor(Material material, Color color)
    {
        material.color = color;
        if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", color);
    }

    private void ApplyMarkerMaterial(GameObject target, Color color)
    {
        Material material = color.r > 0.9f && color.g > 0.9f && color.b > 0.9f
            ? _whiteMarker
            : _yellowMarker;
        if (material == null)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) shader = Shader.Find("Unlit/Color");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            if (shader == null) return;

            material = new Material(shader) { color = color };
            SetMaterialColor(material, color);
            _createdMaterials.Add(material);
            if (material.color.r > 0.9f && material.color.g > 0.9f && material.color.b > 0.9f)
            {
                _whiteMarker = material;
            }
            else
            {
                _yellowMarker = material;
            }
        }
        Renderer renderer = target.GetComponent<Renderer>();
        if (renderer != null) renderer.sharedMaterial = material;
    }
}
