using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Race 3D camera director (Plan 1 Phase 6A/6B). It resolves the authored `pfb_cam_race*` set for
/// the loaded course and probes what a prefab actually contains. The installed prefabs carry only a
/// transform and one stripped gameplay script — no Camera component and no clip — so the shipping
/// path is <see cref="UmaYuRaceProceduralCamera"/>. The probe result, the resolved prefab and the
/// reason are reported in `evt:race_state.camera`, and when an install does provide a camera the
/// authored pose holds for <see cref="AuthoredHoldMs"/> of race time and then hands over to the
/// procedural shots with a blend instead of an authored-timeline cut.
///
/// `chase`, `wide`, `gate` and `free` are explicit overrides; `free` attaches the project's
/// existing <see cref="FreeCam"/> controller to the race camera and leaves the wheel to the user.
/// </summary>
public sealed class UmaYuRaceCamera
{
    public const string ModeAuto = "auto";

    private const float SnapPosMs = 2000f;
    private const float AuthoredHoldMs = 8000f;

    /// <summary>What one frame of the camera reports through `evt:race_state`.</summary>
    public sealed class Status
    {
        public string Mode = ModeAuto;
        public string Shot = "none";
        public string Source = "procedural";
        public string Prefab;
        public string Entry;
        public string Reason;
        public int Variants;
        public int PlayerCameras;
        public float Clearance;
        /// <summary>Course metres the shot anchors on (leader, or the winner's overrun point).</summary>
        public float AnchorMetres;
        public Vector3 Position;
    }

    private UmaYuRaceSceneBuilder _scene;
    private UmaYuRaceTrack _track;
    private Camera _camera;
    private UmaYuRaceProceduralCamera _procedural;
    private UmaYuRaceAssets.CameraPrefab _prefab;
    private string _mode = ModeAuto;
    private string _shot = "none";
    private string _source = "procedural";
    private string _reason = "camera not built";
    private int _variants;
    private int _playerCameras;
    private float _lastPosMs;
    private bool _authoredUsable;
    private bool _authoredHandedOver;
    private Vector3 _authoredPosition;
    private Quaternion _authoredRotation = Quaternion.identity;
    private float _authoredFieldOfView = 45f;
    private FreeCam _freeCam;

    /// <summary>Current report; read by the controller when it emits `evt:race_state`.</summary>
    public Status Current
    {
        get
        {
            return new Status
            {
                Mode = _mode,
                Shot = _shot,
                Source = _source,
                Prefab = _prefab != null ? _prefab.Name : null,
                Entry = _prefab != null ? _prefab.Entry : null,
                Reason = _reason,
                Variants = _variants,
                PlayerCameras = _playerCameras,
                Clearance = _procedural != null ? _procedural.Clearance : 0f,
                AnchorMetres = _procedural != null ? _procedural.AnchorMetres : 0f,
                Position = _camera != null ? _camera.transform.position : Vector3.zero
            };
        }
    }

    /// <summary>True once a race scene camera exists and the director drives it.</summary>
    public bool IsAttached => _camera != null;

    /// <summary>
    /// The window camera this director drives, or null. Read by the global shader hook so the toon
    /// outline scale is computed from the lens that is actually rendering the race.
    /// </summary>
    public Camera WindowCamera => _camera;

    /// <summary>Current shot id, allocation-free for the per-frame finish check.</summary>
    public string Shot => _shot;

    /// <summary>
    /// Course metres the current shot anchors on, allocation-free so the per-frame outline hook can
    /// read it without building a <see cref="Status"/>.
    /// </summary>
    public float AnchorMetres => _procedural != null ? _procedural.AnchorMetres : 0f;

    /// <summary>
    /// Attaches to the built scene and resolves the course's authored camera set. Never throws for
    /// a missing asset: an unresolved set leaves the procedural path active and records why.
    /// <paramref name="field"/> and <paramref name="focusSlots"/> feed the procedural director's
    /// live winner pose and player focus window; both may be null.
    /// </summary>
    public void Build(UmaYuRaceSceneBuilder scene, int trackId, int courseId, int distance,
        UmaYuRaceTrace[] slots, UmaYuRaceField field, int[] focusSlots)
    {
        Close();
        _scene = scene;
        _mode = ModeAuto;
        if (scene == null || scene.Camera == null)
        {
            _reason = "race window camera is unavailable";
            _shot = "none";
            return;
        }
        _camera = scene.Camera;
        _track = scene.Track;
        if (_track == null || !_track.IsBuilt)
        {
            _reason = "racing line is unavailable";
            _shot = "none";
            return;
        }
        _procedural = new UmaYuRaceProceduralCamera(_camera, _track, slots, distance, field,
            focusSlots);

        var assets = scene.Assets;
        _playerCameras = assets.LoadPlayerCameras().Count;
        IReadOnlyList<UmaYuRaceAssets.CameraPrefab> prefabs = Array.Empty<UmaYuRaceAssets.CameraPrefab>();
        UmaYuRaceAssets.CourseSet course = assets.FindCourse(courseId);
        if (course != null)
        {
            prefabs = assets.FindCameraPrefabs(trackId, course.Distance, course.Ground, course.Inout);
            if (prefabs.Count == 0)
            {
                prefabs = assets.FindCameraPrefabs(trackId, distance, course.Ground, course.Inout);
            }
            _reason = prefabs.Count == 0 ? "no authored camera prefab for this course" : null;
        }
        else
        {
            _reason = "race_course_set has no row for course " + courseId;
        }

        _variants = prefabs.Count;
        if (prefabs.Count > 0)
        {
            _prefab = prefabs[0];
            bool usable = assets.ProbeCameraPrefab(scene.Environment, _prefab,
                out string detail, out string probeReason);
            if (usable && TryReadAuthoredPose(scene.Environment, _prefab, assets))
            {
                _authoredUsable = true;
                _source = "prefab";
                _reason = detail;
            }
            else
            {
                _authoredUsable = false;
                _source = "procedural";
                _reason = probeReason ?? detail ?? "authored camera prefab is unusable";
            }
            Log("camera: " + (_reason ?? "authored camera resolved"));
        }
        else
        {
            Log("camera: " + _reason);
        }

        _procedural.Tick(0f, 0f, false, false, true, false, 0f);
        _shot = _procedural.Shot;
        _scene.ApplyRaceOptics();
    }

    /// <summary>Applies one explicit camera mode from `race_camera` (`auto|chase|wide|gate|free`).</summary>
    public void SetMode(string mode)
    {
        if (string.IsNullOrEmpty(mode)) mode = ModeAuto;
        _mode = mode;
        SetFreeCam(mode == "free");
        switch (mode)
        {
            case "gate":
                PoseGate();
                _shot = "gate";
                break;
            case "wide":
                PoseWide();
                _shot = "wide";
                break;
            case "free":
                _shot = "free";
                break;
            case "chase":
                _shot = "chase";
                break;
            default:
                _shot = _procedural != null ? _procedural.Shot : "entry-wide";
                break;
        }
    }

    /// <summary>
    /// Advances the shot for the current race clock. A seek snaps instead of gliding, so the camera
    /// never travels across the course in view; a normal shot change blends position, rotation and
    /// field of view through the procedural director. <paramref name="postFinishSecs"/> is the
    /// controller's wall clock since the finish, which times the celebration orbit.
    /// </summary>
    public void Tick(float deltaTime, float posMs, bool started, bool finished,
        float postFinishSecs)
    {
        if (_camera == null || _track == null) return;
        if (_mode == "free") return;

        if (_mode == "wide")
        {
            PoseWide();
            _shot = "wide";
            return;
        }
        if (_mode == "gate")
        {
            PoseGate();
            _shot = "gate";
            return;
        }
        // A load without a usable racing line cannot be directed; the IPC still answers so the
        // protocol stays testable (the smoke load fixture carries no `course_layout`).
        if (_procedural == null) return;

        // Phase 6: every broadcast station keeps the tight 0.3-3000 m clip range; the authored wide
        // diorama is the only shot that restores the course-wide planes.
        _scene.ApplyRaceOptics();

        bool seeked = Mathf.Abs(posMs - _lastPosMs) > SnapPosMs;
        _lastPosMs = posMs;

        if (_mode == ModeAuto && _authoredUsable && !_authoredHandedOver)
        {
            if (!started || posMs < AuthoredHoldMs)
            {
                _camera.transform.position = _authoredPosition;
                _camera.transform.rotation = _authoredRotation;
                _camera.fieldOfView = _authoredFieldOfView;
                _shot = "authored";
                return;
            }
            _authoredHandedOver = true;
            _source = "procedural";
            _reason = "authored set holds a pose only; procedural shots continue from it";
            _procedural.BeginBlendFrom(_camera.transform.position, _camera.transform.rotation,
                _camera.fieldOfView);
            Log("camera: " + _reason);
        }

        _procedural.Tick(deltaTime, posMs, started, finished, seeked, _mode == "chase",
            postFinishSecs);
        _shot = _procedural.Shot;
    }

    /// <summary>Drops the camera control, removes the free-fly component and clears the report.</summary>
    public void Close()
    {
        SetFreeCam(false);
        _camera = null;
        _track = null;
        _scene = null;
        _procedural = null;
        _prefab = null;
        _authoredUsable = false;
        _authoredHandedOver = false;
        _variants = 0;
        _playerCameras = 0;
        _shot = "none";
        _source = "procedural";
        _reason = "camera not built";
        _lastPosMs = 0f;
    }

    private bool TryReadAuthoredPose(UmaYuRaceAssets.Environment environment,
        UmaYuRaceAssets.CameraPrefab prefab, UmaYuRaceAssets assets)
    {
        if (!assets.TryLoadCameraPrefab(environment, prefab, out GameObject root,
                out string reason))
        {
            _reason = reason;
            return false;
        }
        Camera authored = root.GetComponentInChildren<Camera>(true);
        if (authored == null) return false;
        _authoredPosition = authored.transform.position;
        _authoredRotation = authored.transform.rotation;
        _authoredFieldOfView = authored.fieldOfView;
        return true;
    }

    private void SetFreeCam(bool enabled)
    {
        if (_camera == null) return;
        if (enabled && _freeCam == null)
        {
            _freeCam = _camera.gameObject.AddComponent<FreeCam>();
        }
        else if (!enabled && _freeCam != null)
        {
            UnityEngine.Object.Destroy(_freeCam);
            _freeCam = null;
            Cursor.visible = true;
            Cursor.lockState = CursorLockMode.None;
        }
    }

    private void PoseGate()
    {
        if (_scene != null) _scene.FocusStartGate();
    }

    private void PoseWide()
    {
        if (_scene != null) _scene.FocusWide();
    }

    /// <summary>Writes one camera line to the bridge log that release builds keep.</summary>
    private static void Log(string message)
    {
        UmaYuIpcServer server = UmaYuIpcServer.Instance;
        if (server != null) server.Log("[race] " + message);
        else Debug.Log("[race] " + message);
    }
}
