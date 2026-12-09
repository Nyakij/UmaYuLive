using System;
using System.Collections.Generic;
using System.Data;
using UnityEngine;

/// <summary>
/// Race 3D asset layer (Plan 1 Phase 3B): reads the master.mdb race tables through the
/// read-only connection and resolves the course environment prefabs from the local game
/// install. Missing assets and degraded choices are collected in the returned
/// <see cref="Environment"/> instead of thrown, so a race always starts and reports why it
/// looks reduced.
/// </summary>
public sealed class UmaYuRaceAssets
{
    /// <summary>One `race_course_set` row; the course identity used by the viewer.</summary>
    public sealed class CourseSet
    {
        public int Id;
        public int TrackId;
        public int Distance;
        public int Ground;
        public int Inout;
        public int Turn;
        public int FenceSet;
        public int FloatLaneMax;
    }

    /// <summary>One `race_track` row; per-track presentation switches.</summary>
    public sealed class TrackInfo
    {
        public int Id;
        public int InitialLaneType;
        public int OverrunResultType;
        public int ResultBoardType;
        public int GatePanelType;
    }

    /// <summary>One `race_fence_set` row; the eight fence slots used by Phase 3C.</summary>
    public sealed class FenceSet
    {
        public int Id;
        public readonly int[] Fences = new int[8];
    }

    /// <summary>One `race` row's start-gate identity; the gate prefab group is `race{StartGate:00000}`.</summary>
    public sealed class RaceGateRow
    {
        public int Id;
        public int CourseSet;
        public int StartGate;
        public int StartGatePanel;
        public int PaddockBgId;

        /// <summary>`race.goal_gate`: the authored finish-gate design id (`0` = the track default).</summary>
        public int GoalGate;

        /// <summary>`race.goal_flower`: the authored finish-flower design id (`0` = none).</summary>
        public int GoalFlower;
    }

    /// <summary>
    /// One `race` row's opening-cue set (Phase 1A Q9): `ff_camera`/`ff_camera_sub` select the
    /// authored title camera clip `anm_fan_race{track}_{ff_camera:000}_{sub:00}_cam`, and
    /// `ff_cue_name` (with the `real_` variant when the row carries one) is the opening sound cue.
    /// </summary>
    public sealed class RaceIntroRow
    {
        public int Id;
        public int CourseSet;
        public int FfCamera;
        public int FfCameraSub;
        public int FfAnim;
        public string FfCue;
        public string FfCuesheet;
        public string RealFfCue;
        public string RealFfCuesheet;
    }

    /// <summary>
    /// One `race_bgm` row: the game's own race → music mapping. The paddock/entry cues are
    /// resolved here for Phase 7C; the race and result cues are consumed by Phase 5C. The three
    /// result cue variants are kept in order so the audio layer can fall back to the next one
    /// when a cue is not installed.
    /// </summary>
    public sealed class RaceBgmRow
    {
        public int Id;
        public int RaceInstanceId;
        public int Grade;
        public int FirstPattern;
        public int SecondPattern;
        public string PaddockCue;
        public string PaddockSheet;
        public string EntryCue;
        public string EntrySheet;
        public readonly string[] ResultCutinCues = new string[3];
        public readonly string[] ResultCutinSheets = new string[3];
        public readonly string[] ResultListCues = new string[3];
        public readonly string[] ResultListSheets = new string[3];
    }

    /// <summary>
    /// One `race_bgm_pattern` row flattened into a column table. `EndSecs[i]` is the authored
    /// `bgm_time_N` of that column, which Phase 6 measured as the **remaining race time the
    /// arrangement covers** (see `UmaYuRaceAudio`), so the columns are alternative lengths of one
    /// cue rather than successive boundaries; `999` marks a full-length theme.
    /// </summary>
    public sealed class RaceBgmPattern
    {
        public int Id;
        public readonly List<float> EndSecs = new List<float>();
        public readonly List<string> Cues = new List<string>();
        public readonly List<string> Sheets = new List<string>();
        public float TriggerTimeAgo;
        public string TriggerCue;
        public string SkipTriggerCue;

        public int SegmentCount => Cues.Count;
    }

    /// <summary>
    /// One authored race camera prefab. The manifest name is
    /// `race/course/{track}/camera/pfb_cam_race{track}_00_{distance}_{ground-1:00}_{inout-1}_{variant}`;
    /// the field layout was confirmed in Phase 6A against the manifest and the `race_course_set`
    /// rows (the four probed courses resolved exactly).
    /// </summary>
    public sealed class CameraPrefab
    {
        public string Entry;
        public string Name;
        public int TrackId;
        public int Distance;
        public int GroundIndex;
        public int InoutIndex;
        public int Variant;
    }

    /// <summary>One `race_player_camera` row; the situation category stays uninterpreted.</summary>
    public sealed class RaceCameraRow
    {
        public int Id;
        public int Priority;
        public int Category;
        public string PrefabName;
    }

    /// <summary>Everything one race course resolves to at the asset layer.</summary>
    public sealed class Environment
    {        public int CourseId;
        public int TrackId;
        public int Inout;
        public int EnvResource;
        public string BaseEntry;
        public string OuterEntry;
        public string VariantEntry;
        public GameObject BasePrefab;
        public GameObject OuterPrefab;
        public GameObject VariantPrefab;

        /// <summary>
        /// Every environment resource id `race_env_define` defines for this track, ordered so the
        /// session's own resource comes first. The material layer walks it for a same-track
        /// seasonal albedo fallback, which is how a season whose texture is not installed still
        /// gets an authored surface instead of an untextured one.
        /// </summary>
        public readonly List<int> AlbedoResources = new List<int>();

        /// <summary>Trackside prefabs that resolved, keyed by manifest entry.</summary>
        public readonly List<string> SceneryEntries = new List<string>();

        /// <summary>Assets the course needs but the install cannot provide.</summary>
        public readonly List<string> Missing = new List<string>();

        /// <summary>Assets that resolved through a documented fallback.</summary>
        public readonly List<string> Notes = new List<string>();

        internal readonly List<UmaDatabaseEntry> LoadedEntries = new List<UmaDatabaseEntry>();
        internal readonly Dictionary<string, GameObject> LoadedPrefabs =
            new Dictionary<string, GameObject>();
        internal readonly Dictionary<string, Texture2D> LoadedTextures =
            new Dictionary<string, Texture2D>();

        /// <summary>True when the course mesh itself resolved.</summary>
        public bool HasCourse => BasePrefab != null;
    }

    private readonly Dictionary<int, CourseSet> _courses = new Dictionary<int, CourseSet>();
    private readonly Dictionary<int, TrackInfo> _tracks = new Dictionary<int, TrackInfo>();
    private readonly Dictionary<int, FenceSet> _fences = new Dictionary<int, FenceSet>();
    private readonly Dictionary<int, RaceGateRow> _gates = new Dictionary<int, RaceGateRow>();
    private readonly Dictionary<int, RaceGateRow> _gatesByTrack = new Dictionary<int, RaceGateRow>();
    private readonly Dictionary<int, RaceGateRow> _gatesByRace = new Dictionary<int, RaceGateRow>();
    private readonly Dictionary<int, RaceIntroRow> _intros = new Dictionary<int, RaceIntroRow>();
    private readonly Dictionary<string, int> _envResources = new Dictionary<string, int>();
    private readonly Dictionary<int, SortedSet<int>> _envResourcesByTrack =
        new Dictionary<int, SortedSet<int>>();
    private readonly Dictionary<int, RaceBgmPattern> _bgmPatterns =
        new Dictionary<int, RaceBgmPattern>();
    private readonly Dictionary<int, RaceBgmRow> _bgmByInstance =
        new Dictionary<int, RaceBgmRow>();
    private readonly Dictionary<int, RaceBgmRow> _bgmByGrade =
        new Dictionary<int, RaceBgmRow>();
    private readonly Dictionary<int, List<int>> _instancesByRace =
        new Dictionary<int, List<int>>();
    private RaceBgmRow _defaultBgm;
    private readonly List<CameraPrefab> _cameraPrefabs = new List<CameraPrefab>();
    private readonly List<RaceCameraRow> _playerCameras = new List<RaceCameraRow>();
    private bool _cameraIndexBuilt;
    private bool _playerCamerasAttempted;
    private string _lastCameraError;
    private bool _bgmLoadAttempted;
    private bool _bgmAvailable;
    private bool _loadAttempted;
    private bool _tablesAvailable;
    private string _lastError;
    private string _lastBgmError;

    /// <summary>Why the last <see cref="LoadTables"/> call failed, or null after success.</summary>
    public string LastError => _lastError;

    /// <summary>Why the last <see cref="LoadBgmTables"/> call failed, or null after success.</summary>
    public string LastBgmError => _lastBgmError;

    /// <summary>
    /// Reads `race_course_set`, `race_env_define`, `race_track` and `race_fence_set` once.
    /// Returns false when master.mdb or the tables are unavailable.
    /// </summary>
    public bool LoadTables()
    {
        if (_loadAttempted) return _tablesAvailable;
        _loadAttempted = true;

        UmaDatabaseController database = UmaDatabaseController.Instance;
        if (database == null || database.MetaEntries == null)
        {
            _lastError = "meta asset list is not loaded";
            Debug.LogWarning("[race] master database is unavailable; race assets cannot resolve");
            return false;
        }

        foreach (DataRow row in database.ReadRaceTable("race_course_set"))
        {
            int id = GetInt(row, "id");
            if (id <= 0) continue;
            _courses[id] = new CourseSet
            {
                Id = id,
                TrackId = GetInt(row, "race_track_id"),
                Distance = GetInt(row, "distance"),
                Ground = GetInt(row, "ground"),
                Inout = GetInt(row, "inout"),
                Turn = GetInt(row, "turn"),
                FenceSet = GetInt(row, "fence_set"),
                FloatLaneMax = GetInt(row, "float_lane_max")
            };
        }

        foreach (DataRow row in database.ReadRaceTable("race_track"))
        {
            int id = GetInt(row, "id");
            if (id <= 0) continue;
            _tracks[id] = new TrackInfo
            {
                Id = id,
                InitialLaneType = GetInt(row, "initial_lane_type"),
                OverrunResultType = GetInt(row, "overrun_result_type"),
                ResultBoardType = GetInt(row, "result_board_type"),
                GatePanelType = GetInt(row, "gate_panel_type")
            };
        }

        foreach (DataRow row in database.ReadRaceTable("race_fence_set"))
        {            int id = GetInt(row, "id");
            if (id <= 0) continue;
            var fenceSet = new FenceSet { Id = id };
            for (int slot = 0; slot < fenceSet.Fences.Length; slot++)
            {
                fenceSet.Fences[slot] = GetInt(row, "fence_" + (slot + 1));
            }
            _fences[id] = fenceSet;
        }

        foreach (DataRow row in database.ReadRaceTable("race"))
        {
            int id = GetInt(row, "id");
            int courseSet = GetInt(row, "course_set");
            if (id <= 0 || courseSet <= 0) continue;

            _intros[id] = new RaceIntroRow
            {
                Id = id,
                CourseSet = courseSet,
                FfCamera = GetInt(row, "ff_camera"),
                FfCameraSub = GetInt(row, "ff_camera_sub"),
                FfAnim = GetInt(row, "ff_anim"),
                FfCue = GetString(row, "ff_cue_name"),
                FfCuesheet = GetString(row, "ff_cuesheet_name"),
                RealFfCue = GetString(row, "real_ff_cue_name"),
                RealFfCuesheet = GetString(row, "real_ff_cuesheet_name")
            };

            var gateRow = new RaceGateRow
            {
                Id = id,
                CourseSet = courseSet,
                StartGate = GetInt(row, "start_gate"),
                StartGatePanel = GetInt(row, "start_gate_panel"),
                PaddockBgId = GetInt(row, "paddock_bg_id"),
                GoalGate = GetInt(row, "goal_gate"),
                GoalFlower = GetInt(row, "goal_flower")
            };
            _gatesByRace[id] = gateRow;
            if (!_gates.ContainsKey(courseSet))
            {
                _gates[courseSet] = gateRow;
                if (_courses.TryGetValue(courseSet, out CourseSet course)
                    && !_gatesByTrack.ContainsKey(course.TrackId))
                {
                    _gatesByTrack[course.TrackId] = gateRow;
                }
            }
        }

        foreach (DataRow row in database.ReadRaceTable("race_env_define"))
        {
            int trackId = GetInt(row, "race_track_id");
            int season = GetInt(row, "season");
            int weather = GetInt(row, "weather");
            int time = GetInt(row, "timezone");
            int resource = GetInt(row, "resource");
            if (trackId <= 0 || resource <= 0) continue;
            _envResources[EnvKey(trackId, season, weather, time)] = resource;
            if (!_envResourcesByTrack.TryGetValue(trackId, out SortedSet<int> trackResources))
            {
                trackResources = new SortedSet<int>();
                _envResourcesByTrack[trackId] = trackResources;
            }
            trackResources.Add(resource);
        }

        _tablesAvailable = _courses.Count > 0;
        if (!_tablesAvailable)
        {
            _lastError = database.LastRaceTableError ?? "race_course_set returned no rows";
            Debug.LogWarning("[race] race_course_set is empty; the race environment cannot resolve");
        }
        return _tablesAvailable;
    }

    public CourseSet FindCourse(int courseId)
    {
        return _courses.TryGetValue(courseId, out CourseSet course) ? course : null;
    }

    public TrackInfo FindTrack(int trackId)
    {
        return _tracks.TryGetValue(trackId, out TrackInfo track) ? track : null;
    }

    public FenceSet FindFenceSet(int fenceSetId)
    {
        return _fences.TryGetValue(fenceSetId, out FenceSet fences) ? fences : null;
    }

    /// <summary>
    /// Reads `race_bgm`, `race_bgm_pattern` and `race_instance` once. The race's own row wins,
    /// then the row authored for its grade, then the region default row (lowest id), so a course
    /// with no authored music still gets the game's default race theme instead of silence.
    /// </summary>
    public bool LoadBgmTables()
    {
        if (_bgmLoadAttempted) return _bgmAvailable;
        _bgmLoadAttempted = true;

        UmaDatabaseController database = UmaDatabaseController.Instance;
        if (database == null)
        {
            _lastBgmError = "master database is unavailable";
            Debug.LogWarning("[race] race_bgm cannot resolve: " + _lastBgmError);
            return false;
        }

        foreach (DataRow row in database.ReadRaceTable("race_instance"))
        {
            int id = GetInt(row, "id");
            int raceId = GetInt(row, "race_id");
            if (id <= 0 || raceId <= 0) continue;
            if (!_instancesByRace.TryGetValue(raceId, out List<int> instances))
            {
                instances = new List<int>();
                _instancesByRace[raceId] = instances;
            }
            instances.Add(id);
        }

        foreach (DataRow row in database.ReadRaceTable("race_bgm"))
        {
            int id = GetInt(row, "id");
            if (id <= 0) continue;
            var bgm = new RaceBgmRow
            {
                Id = id,
                RaceInstanceId = GetInt(row, "race_instance_id"),
                Grade = GetInt(row, "grade"),
                FirstPattern = GetInt(row, "first_bgm_pattern"),
                SecondPattern = GetInt(row, "second_bgm_pattern"),
                PaddockCue = GetString(row, "paddock_bgm_cue_name"),
                PaddockSheet = GetString(row, "paddock_bgm_cuesheet_name"),
                EntryCue = GetString(row, "entrytable_bgm_cue_name"),
                EntrySheet = GetString(row, "entrytable_bgm_cuesheet_name")
            };
            for (int index = 0; index < 3; index++)
            {
                int variant = index + 1;
                bgm.ResultCutinCues[index] =
                    GetString(row, "result_cutin_bgm_cue_name_" + variant);
                bgm.ResultCutinSheets[index] =
                    GetString(row, "result_cutin_bgm_cuesheet_name_" + variant);
                bgm.ResultListCues[index] =
                    GetString(row, "result_list_bgm_cue_name_" + variant);
                bgm.ResultListSheets[index] =
                    GetString(row, "result_list_bgm_cuesheet_name_" + variant);
            }

            if (bgm.RaceInstanceId > 0 && !_bgmByInstance.ContainsKey(bgm.RaceInstanceId))
            {
                _bgmByInstance[bgm.RaceInstanceId] = bgm;
            }
            else if (bgm.RaceInstanceId <= 0 && bgm.Grade > 0)
            {
                if (!_bgmByGrade.TryGetValue(bgm.Grade, out RaceBgmRow graded)
                    || bgm.Id < graded.Id)
                {
                    _bgmByGrade[bgm.Grade] = bgm;
                }
            }
            else if (bgm.RaceInstanceId <= 0
                && (_defaultBgm == null || bgm.Id < _defaultBgm.Id))
            {
                _defaultBgm = bgm;
            }
        }

        foreach (DataRow row in database.ReadRaceTable("race_bgm_pattern"))
        {
            int id = GetInt(row, "id");
            if (id <= 0) continue;
            var pattern = new RaceBgmPattern
            {
                Id = id,
                TriggerTimeAgo = GetFloat(row, "bgm_trigger_time_ago"),
                TriggerCue = GetString(row, "bgm_trigger_cue_name"),
                SkipTriggerCue = GetString(row, "bgm_skip_trigger_cue_name")
            };

            float previous = 0f;
            for (int index = 1; index <= 30; index++)
            {
                string cue = GetString(row, "bgm_cue_name_" + index);
                if (string.IsNullOrEmpty(cue)) continue;
                float end = GetFloat(row, "bgm_time_" + index);
                if (end <= previous) end = previous + 0.1f;
                string sheet = GetString(row, "bgm_cuesheet_name_" + index);
                pattern.EndSecs.Add(end);
                pattern.Cues.Add(cue);
                pattern.Sheets.Add(string.IsNullOrEmpty(sheet) ? cue : sheet);
                previous = end;
            }

            if (pattern.SegmentCount > 0) _bgmPatterns[id] = pattern;
        }

        _bgmAvailable = _defaultBgm != null && _bgmPatterns.Count > 0;
        if (!_bgmAvailable)
        {
            _lastBgmError = database.LastRaceTableError ?? "race_bgm tables are empty";
            Debug.LogWarning("[race] race_bgm is empty: the race will run without music");
        }
        return _bgmAvailable;
    }

    /// <summary>
    /// Resolves the `race_bgm` row for a race: its own instance row first, then the grade
    /// default, then the region default. Returns null only when the tables are unavailable.
    /// </summary>
    public RaceBgmRow FindBgmForRace(int raceId, int raceGrade)
    {
        if (!LoadBgmTables()) return null;

        if (raceId > 0 && _instancesByRace.TryGetValue(raceId, out List<int> instances))
        {
            for (int index = 0; index < instances.Count; index++)
            {
                if (_bgmByInstance.TryGetValue(instances[index], out RaceBgmRow row)) return row;
            }
        }
        if (raceGrade > 0 && _bgmByGrade.TryGetValue(raceGrade, out RaceBgmRow graded))
        {
            return graded;
        }
        return _defaultBgm;
    }

    /// <summary>Returns the segment table for one `race_bgm_pattern` id, or null when absent.</summary>
    public RaceBgmPattern FindBgmPattern(int patternId)
    {
        if (!LoadBgmTables() || patternId <= 0) return null;
        return _bgmPatterns.TryGetValue(patternId, out RaceBgmPattern pattern) ? pattern : null;
    }

    /// <summary>Why the last camera index build failed, or null when it resolved.</summary>
    public string LastCameraError => _lastCameraError;

    /// <summary>
    /// The authored camera prefabs for one course: `race_course_set` gives the distance, ground
    /// and inout, and the manifest key then selects `..._00_{distance}_{ground-1}_{inout-1}_*`.
    /// A course with no authored set returns an empty list (the caller degrades to procedural).
    /// </summary>
    public IReadOnlyList<CameraPrefab> FindCameraPrefabs(int trackId, int distance, int ground,
        int inout)
    {
        EnsureCameraIndex();
        var matches = new List<CameraPrefab>();
        int groundIndex = Mathf.Max(0, ground - 1);
        int inoutIndex = Mathf.Max(0, inout - 1);
        for (int index = 0; index < _cameraPrefabs.Count; index++)
        {
            CameraPrefab prefab = _cameraPrefabs[index];
            if (prefab.TrackId != trackId || prefab.Distance != distance) continue;
            if (prefab.GroundIndex != groundIndex || prefab.InoutIndex != inoutIndex) continue;
            matches.Add(prefab);
        }
        matches.Sort((left, right) => left.Variant.CompareTo(right.Variant));
        return matches;
    }

    /// <summary>
    /// The `race_player_camera` rows, sorted by category and priority. Phase 1A could not prove
    /// what the categories mean, so the camera layer reports the count and plays the course set
    /// in authored variant order instead of inventing a situation mapping.
    /// </summary>
    public IReadOnlyList<RaceCameraRow> LoadPlayerCameras()
    {
        if (_playerCamerasAttempted) return _playerCameras;
        _playerCamerasAttempted = true;

        UmaDatabaseController database = UmaDatabaseController.Instance;
        if (database == null) return _playerCameras;
        foreach (DataRow row in database.ReadRaceTable("race_player_camera"))
        {
            int id = GetInt(row, "id");
            if (id <= 0) continue;
            _playerCameras.Add(new RaceCameraRow
            {
                Id = id,
                Priority = GetInt(row, "priority"),
                Category = GetInt(row, "category"),
                PrefabName = GetString(row, "prefab_name")
            });
        }
        _playerCameras.Sort((left, right) =>
        {
            int category = left.Category.CompareTo(right.Category);
            return category != 0 ? category : left.Priority.CompareTo(right.Priority);
        });
        return _playerCameras;
    }

    /// <summary>
    /// Loads one authored camera prefab and reports what it actually contains. A prefab is usable
    /// as a shot only when it carries a Camera component; the installed race prefabs carry a
    /// transform and a stripped gameplay script, no camera and no clips (Phase 6A audit), so this
    /// probe is what decides between the authored path and the procedural fallback.
    /// </summary>
    public bool ProbeCameraPrefab(Environment environment, CameraPrefab prefab,
        out string detail, out string reason)
    {
        detail = null;
        reason = null;
        if (prefab == null)
        {
            reason = "no authored camera prefab for this course";
            return false;
        }
        if (!TryLoadPrefab(prefab.Entry, environment, out GameObject root, out string loadReason))
        {
            reason = "authored camera prefab unavailable: " + loadReason;
            return false;
        }

        int cameras = root.GetComponentsInChildren<Camera>(true).Length;
        int animations = root.GetComponentsInChildren<Animation>(true).Length;
        int animators = root.GetComponentsInChildren<Animator>(true).Length;
        int renderers = root.GetComponentsInChildren<Renderer>(true).Length;
        detail = prefab.Name + ": camera=" + cameras + " animation=" + animations
            + " animator=" + animators + " renderer=" + renderers;
        if (cameras == 0)
        {
            reason = "authored prefab carries no Camera component (" + detail
                + "); using the procedural shot";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Resolves the optional 3D paddock prop for a race (Phase 7A). Phase 1A found no downloaded
    /// 3D paddock scene, and `race.paddock_bg_id` is 0 for 2790 of 2924 rows, so a miss is the
    /// normal outcome and the entry board is the mandatory staging path. The candidate name is
    /// derived from `race.paddock_bg_id` and falls back to the shared `race00000_rachi000` group.
    /// </summary>
    public bool LoadPaddock(Environment environment, int courseId, int raceId,
        out GameObject prefab, out string entry, out int paddockBgId, out string reason)
    {
        prefab = null;
        entry = null;
        reason = null;
        paddockBgId = 0;

        if (environment == null)
        {
            reason = "no race environment";
            return false;
        }
        RaceGateRow row = FindStartGate(courseId, raceId);
        if (row == null)
        {
            reason = "no race row for course " + courseId;
            return false;
        }
        paddockBgId = row.PaddockBgId;
        if (paddockBgId <= 0)
        {
            reason = "race.paddock_bg_id is 0 for this race";
            return false;
        }

        string[] groups = { paddockBgId.ToString("D5"), "00000" };
        string last = null;
        for (int index = 0; index < groups.Length; index++)
        {
            string group = groups[index];
            string candidate = "3d/env/race/race" + group + "/race" + group
                + "_rachi000/pfb_env_race" + group + "_rachi000_000";
            if (TryLoadPrefab(candidate, environment, out prefab, out last))
            {
                entry = candidate;
                return true;
            }
        }

        entry = "3d/env/race/race" + groups[0] + "/race" + groups[0]
            + "_rachi000/pfb_env_race" + groups[0] + "_rachi000_000";
        reason = last ?? "no paddock prefab";
        return false;
    }

    /// <summary>Loads one authored camera prefab through the environment's bundle bookkeeping.</summary>
    public bool TryLoadCameraPrefab(Environment environment, CameraPrefab prefab,
        out GameObject root, out string reason)
    {
        root = null;
        reason = null;
        if (prefab == null)
        {
            reason = "no authored camera prefab for this course";
            return false;
        }
        return TryLoadPrefab(prefab.Entry, environment, out root, out reason);
    }

    private void EnsureCameraIndex()
    {
        if (_cameraIndexBuilt) return;
        _cameraIndexBuilt = true;

        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null)
        {
            _lastCameraError = "asset list is not loaded";
            return;
        }

        foreach (KeyValuePair<string, UmaDatabaseEntry> pair in main.AbList)
        {
            CameraPrefab prefab = ParseCameraName(pair.Key);
            if (prefab != null) _cameraPrefabs.Add(prefab);
        }
        _cameraPrefabs.Sort((left, right) =>
        {
            int track = left.TrackId.CompareTo(right.TrackId);
            if (track != 0) return track;
            int distance = left.Distance.CompareTo(right.Distance);
            if (distance != 0) return distance;
            int ground = left.GroundIndex.CompareTo(right.GroundIndex);
            if (ground != 0) return ground;
            int inout = left.InoutIndex.CompareTo(right.InoutIndex);
            return inout != 0 ? inout : left.Variant.CompareTo(right.Variant);
        });
        if (_cameraPrefabs.Count == 0) _lastCameraError = "no race camera prefab in the manifest";
    }

    /// <summary>
    /// Parses one manifest key into its authored camera fields. Returns null for any key that is
    /// not `race/course/{track}/camera/pfb_cam_race{track}_00_{dist}_{g}_{i}_{variant}`.
    /// </summary>
    private static CameraPrefab ParseCameraName(string entry)
    {
        if (string.IsNullOrEmpty(entry) || !entry.StartsWith("race/course/", StringComparison.Ordinal))
        {
            return null;
        }
        string[] path = entry.Split('/');
        if (path.Length != 5 || path[3] != "camera") return null;
        string[] leaf = path[4].Split('_');
        if (leaf.Length != 8 || leaf[0] != "pfb" || leaf[1] != "cam") return null;
        if (!int.TryParse(leaf[4], out int distance) || !int.TryParse(leaf[5], out int groundIndex)
            || !int.TryParse(leaf[6], out int inoutIndex)
            || !int.TryParse(leaf[7], out int variant))
        {
            return null;
        }
        if (!int.TryParse(path[2], out int trackId) || trackId <= 0) return null;
        return new CameraPrefab
        {
            Entry = entry,
            Name = path[4],
            TrackId = trackId,
            Distance = distance,
            GroundIndex = groundIndex,
            InoutIndex = inoutIndex,
            Variant = variant
        };
    }

    /// <summary>The start-gate identity for a course; `raceId` picks one row when the caller knows it.</summary>
    public RaceGateRow FindStartGate(int courseId, int raceId)
    {
        if (_gates.TryGetValue(courseId, out RaceGateRow row) && (raceId <= 0 || row.Id == raceId))
        {
            return row;
        }
        // Training and special course sets have no `race` row of their own; their track's
        // gate group is still the authored one for that venue.
        if (_courses.TryGetValue(courseId, out CourseSet course)
            && _gatesByTrack.TryGetValue(course.TrackId, out RaceGateRow trackRow))
        {
            return trackRow;
        }
        return null;
    }

    /// <summary>
    /// The opening-cue row for one `race.id`, without needing the course set. Phase 7C reads it for
    /// the start fanfare, which belongs to the race row rather than to the course.
    /// </summary>
    public RaceIntroRow FindIntroRow(int raceId)
    {
        if (!LoadTables() || raceId <= 0) return null;
        return _intros.TryGetValue(raceId, out RaceIntroRow row) ? row : null;
    }

    /// <summary>
    /// The `race` row of one race id, including its `goal_gate` / `goal_flower` design ids. The
    /// per-course row (`<see cref="FindStartGate(int, int)"/>) is the first race of that course,
    /// which is not necessarily the session's race, so the finish props are resolved from here.
    /// </summary>
    public RaceGateRow FindRaceRow(int raceId)
    {
        if (!LoadTables() || raceId <= 0) return null;
        return _gatesByRace.TryGetValue(raceId, out RaceGateRow row) ? row : null;
    }

    /// <summary>
    /// One course's authored movable-rail selection. `race_fence_set.fence_1..fence_8` is the
    /// sorted set of `rachi_NN` groups the course draws (measured in the Phase 5 probe: every value
    /// is bounded by the number of `rachi` groups the course prefab ships — 2 on Hakodate, 10 on
    /// Nakayama, 13 on Sapporo — and every row is ascending).
    /// </summary>
    public sealed class RailSelection
    {
        public int FenceSetId;

        /// <summary>True when a `race_fence_set` row was read; false leaves the prefab untouched.</summary>
        public bool Authored;

        /// <summary>Rail group indices the course draws.</summary>
        public readonly List<int> Enabled = new List<int>();

        /// <summary>Rail group names the prefab ships and this course does not draw.</summary>
        public readonly List<string> Hidden = new List<string>();

        /// <summary>How many of the authored groups the prefab actually carries.</summary>
        public int Applied;

        /// <summary>Why the selection is not authored, or null when it is.</summary>
        public string Reason;
    }

    /// <summary>
    /// Enables exactly the `rachi_NN` movable-rail groups the course's `race_fence_set` row lists
    /// and disables the rest. The course prefab ships every rail variant it owns at once, so
    /// without this the same infield boundary is drawn at several different offsets and the extra
    /// rails cut across the running lanes. Groups the
    /// prefab does not carry are ignored, and an unreadable table leaves the prefab as authored.
    /// </summary>
    public RailSelection ApplyRails(GameObject courseRoot, int courseId)
    {
        var result = new RailSelection();
        if (!LoadTables())
        {
            result.Reason = "race tables are unavailable";
            return result;
        }

        CourseSet course = FindCourse(courseId);
        if (course == null)
        {
            result.Reason = "no race_course_set row for course " + courseId;
            return result;
        }
        result.FenceSetId = course.FenceSet;
        FenceSet fences = FindFenceSet(course.FenceSet);
        if (fences == null)
        {
            result.Reason = "race_fence_set/" + course.FenceSet + " is not readable";
            return result;
        }

        for (int slot = 0; slot < fences.Fences.Length; slot++)
        {
            int index = fences.Fences[slot];
            if (index > 0 && !result.Enabled.Contains(index)) result.Enabled.Add(index);
        }
        result.Enabled.Sort();
        result.Authored = true;

        Transform rails = FindChild(courseRoot != null ? courseRoot.transform : null, "rachi");
        if (rails == null)
        {
            result.Reason = "course prefab ships no rachi group";
            return result;
        }

        for (int index = 0; index < rails.childCount; index++)
        {
            Transform group = rails.GetChild(index);
            if (group == null) continue;
            if (!TryParseRailIndex(group.name, out int railIndex)) continue;
            bool enabled = result.Enabled.Contains(railIndex);
            group.gameObject.SetActive(enabled);
            if (enabled) result.Applied++;
            else result.Hidden.Add(group.name);
        }
        return result;
    }

    /// <summary>
    /// Whether a `rachi` group is authored for a course, without touching the prefab: used to
    /// report a course whose rail table resolved but whose prefab has no matching group.
    /// </summary>
    public static bool TryParseRailIndex(string name, out int index)
    {
        index = 0;
        if (string.IsNullOrEmpty(name)) return false;
        const string prefix = "rachi_";
        if (!name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        return int.TryParse(name.Substring(prefix.Length), out index);
    }

    /// <summary>
    /// Resolves and loads the authored finish prop for a race: `race.goal_gate` selects the finish
    /// gate and `race.goal_flower` the flower arrangement. The measured grammar is
    /// `pfb_env_race{track}_{asset:0000}_000` under `race{track}_2000/`, with `asset = 2000 + id`
    /// for the standard designs and `asset = 2300 + (id - 300)` for the 301..313 finish boards
    /// (Nakayama ships 2001..2006 and 2301..2313, Sapporo 2001..2009). A design the install does
    /// not carry falls back to the track default `2000` and records why.
    /// </summary>
    public bool LoadFinishProp(Environment environment, int trackId, int designId, bool flower,
        out GameObject prefab, out string entry, out string reason)
    {
        prefab = null;
        entry = null;
        reason = null;
        if (environment == null || trackId <= 0)
        {
            reason = "no race environment";
            return false;
        }
        if (designId <= 0 && flower)
        {
            reason = "the race authors no goal flower";
            return false;
        }

        string track = trackId.ToString();
        string directory = "3d/env/race/race" + track + "/race" + track + "_2000/";
        foreach (int asset in FinishPropAssets(designId, flower))
        {
            string candidate = directory + "pfb_env_race" + track + "_" + asset.ToString("D4")
                + "_000";
            if (TryLoadPrefab(candidate, environment, out prefab, out reason))
            {
                entry = candidate;
                return true;
            }
        }

        string fallback = directory + "pfb_env_race" + track + "_" + DefaultFinishAsset(flower)
            .ToString("D4") + "_000";
        reason = (flower ? "goal_flower/" : "goal_gate/") + designId
            + " is not installed for track " + track + " (" + (reason ?? "not in the manifest")
            + "); the track default is used";
        environment.Notes.Add(reason);
        entry = fallback;
        return false;
    }

    /// <summary>
    /// The asset ids a finish design may resolve to, best first. The measured manifest grammar is
    /// `20NN` for the finish gate and `23NN` for the flower arrangement: Nakayama ships
    /// `2001..2006` beside `2301..2313`, and the `race.goal_gate` / `race.goal_flower` values
    /// 1..99 map onto those two families. Finish gates 301..313 use the `23NN` family directly.
    /// Design 0 is the track default gate; a flower design of 0 means the race authors none.
    /// </summary>
    private static IEnumerable<int> FinishPropAssets(int designId, bool flower)
    {
        if (designId >= 300 && designId < 400) yield return 2300 + (designId - 300);
        else if (designId > 0 && designId < 100) yield return (flower ? 2300 : 2000) + designId;
        else if (designId == 0 && !flower) yield return 2000;
    }

    private static int DefaultFinishAsset(bool flower)
    {
        return flower ? 2300 : 2000;
    }

    /// <summary>
    /// The start-gate name plate for a track: the widest `_1000`-family plate the install carries,
    /// measured from its own mesh bounds. The family ships complete (12 m) and half (6 m) rows, and
    /// every course fields an 18-stall row, so the widest plate is the one that spans it without a
    /// per-track table.
    /// </summary>
    public bool LoadGateNamePlate(Environment environment, int trackId, out GameObject prefab,
        out string entry, out string reason)
    {
        prefab = null;
        entry = null;
        reason = null;

        List<string> candidates = FindTracksideEntries(trackId, "_1000/");
        float best = 0f;
        for (int index = 0; index < candidates.Count; index++)
        {
            if (!TryLoadPrefab(candidates[index], environment, out GameObject candidate,
                out string candidateReason))
            {
                reason = candidateReason;
                continue;
            }
            float width = PrefabWidth(candidate);
            if (width <= best) continue;
            best = width;
            prefab = candidate;
            entry = candidates[index];
        }
        if (prefab == null) reason = reason ?? "no gate name plate in the manifest";
        return prefab != null;
    }

    /// <summary>Width of a prefab in its own local space, from its mesh bounds.</summary>
    private static float PrefabWidth(GameObject prefab)
    {
        float width = 0f;
        foreach (MeshFilter filter in prefab.GetComponentsInChildren<MeshFilter>(true))
        {
            if (filter == null || filter.sharedMesh == null) continue;
            width = Mathf.Max(width, filter.sharedMesh.bounds.size.x);
        }
        return width;
    }

    /// <summary>First child transform with the given name, searched depth first.</summary>
    private static Transform FindChild(Transform root, string name)
    {
        if (root == null) return null;
        if (root.name == name) return root;
        for (int index = 0; index < root.childCount; index++)
        {
            Transform found = FindChild(root.GetChild(index), name);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>
    /// The opening-cue row for a course (Phase 1A Q9): the session's own `race.id` when the caller
    /// knows it, otherwise the first authored row of the same course set. Returns null when the
    /// tables carry no row, which the intro reports instead of guessing a clip.
    /// </summary>
    public RaceIntroRow FindIntro(int courseId, int raceId)
    {
        if (!LoadTables() || courseId <= 0) return null;
        if (raceId > 0 && _intros.TryGetValue(raceId, out RaceIntroRow exact)) return exact;
        foreach (KeyValuePair<int, RaceIntroRow> pair in _intros)
        {
            if (pair.Value.CourseSet == courseId) return pair.Value;
        }
        return null;
    }

    /// <summary>
    /// The authored title camera clip for a race: `race.ff_camera` names the shot and
    /// `ff_camera_sub` its variant, `anm_fan_race{track}_{ff_camera:000}_{sub:00}_cam`. Measured
    /// against the manifest (Phase 1A Q9, Phase 7B probe): 2 227 of 2 924 race rows resolve.
    /// </summary>
    public string FindIntroClip(int trackId, RaceIntroRow intro)
    {
        if (intro == null || trackId <= 0 || intro.FfCamera <= 0) return null;

        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null) return null;

        string root = "3d/motion/racetitle/camera/" + trackId + "/anm_fan_race" + trackId + "_"
            + intro.FfCamera.ToString("D3") + "_" + Mathf.Max(0, intro.FfCameraSub).ToString("D2")
            + "_cam";
        if (main.AbList.ContainsKey(root)) return root;
        return null;
    }

    /// <summary>
    /// Every title camera clip the manifest lists for a track, sorted, with the race row's own
    /// authored shot first. The manifest also lists clips that were never downloaded, so the caller
    /// must still attempt each one; this only orders the attempts deterministically.
    /// </summary>
    public List<string> FindIntroClipCandidates(int trackId, RaceIntroRow intro)
    {
        var candidates = new List<string>();
        string authored = FindIntroClip(trackId, intro);
        if (authored != null) candidates.Add(authored);

        UmaViewerMain main = UmaViewerMain.Instance;
        if (trackId > 0 && main != null && main.AbList != null)
        {
            string prefix = "3d/motion/racetitle/camera/" + trackId + "/anm_fan_race" + trackId + "_";
            var rest = new List<string>();
            foreach (string key in main.AbList.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal)
                    && key.EndsWith("_cam", StringComparison.Ordinal)
                    && !string.Equals(key, authored, StringComparison.Ordinal))
                {
                    rest.Add(key);
                }
            }
            rest.Sort(StringComparer.Ordinal);
            candidates.AddRange(rest);
        }
        return candidates;
    }

    /// <summary>
    /// Loads the intro camera clip through the environment's bundle bookkeeping, so it is released
    /// with the race world. Returns null with a reason when the clip is not installed.
    /// </summary>
    public bool LoadIntroClip(Environment environment, string entryName, out AnimationClip clip,
        out string reason)
    {
        clip = null;
        reason = null;
        if (environment == null || string.IsNullOrEmpty(entryName))
        {
            reason = "no intro clip resolved";
            return false;
        }

        AssetBundle bundle = EnsureBundle(entryName, environment, out reason);
        if (bundle == null) return false;

        clip = bundle.LoadAsset<AnimationClip>(entryName.Substring(entryName.LastIndexOf('/') + 1));
        if (clip == null)
        {
            foreach (AnimationClip candidate in bundle.LoadAllAssets<AnimationClip>())
            {
                clip = candidate;
                break;
            }
        }
        if (clip == null)
        {
            reason = "bundle contains no AnimationClip";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Loads the authored start gate for a course through the environment's bundle bookkeeping.
    /// Tries the course's own `gate000/001/010/011` prefabs in that order, then the shared
    /// `race00000_gate*` pair, which Plan 1 Phase 2 measured as the same 18-stall row. The manifest
    /// ships only some groups, so a miss is a recorded fallback, never an exception.
    /// </summary>
    public bool LoadGate(Environment environment, int courseId, int raceId,
        out GameObject prefab, out string entry, out string reason)
    {
        prefab = null;
        entry = null;
        reason = null;
        RaceGateRow gate = FindStartGate(courseId, raceId);
        if (gate == null)
        {
            reason = "no race row for course " + courseId;
            return false;
        }

        string group = gate.StartGate.ToString("D5");
        string directory = "3d/env/race/race" + group + "/race" + group + "_gate000/";
        string[] variants = { "000", "001", "010", "011" };
        string last = null;
        for (int index = 0; index < variants.Length; index++)
        {
            string candidate = directory + "pfb_env_race" + group + "_gate" + variants[index] + "_000";
            if (TryLoadPrefab(candidate, environment, out prefab, out last))
            {
                entry = candidate;
                return true;
            }
        }

        string courseEntry = directory + "pfb_env_race" + group + "_gate000_000";
        if (LoadSharedGate(environment, out prefab, out entry, out string sharedReason))
        {
            return true;
        }

        entry = courseEntry;
        reason = last ?? sharedReason ?? "no gate prefab";
        return false;
    }

    /// <summary>
    /// Every authored racing-line entry the manifest lists for a course, best first. The measured
    /// grammar is `race/course/{track}/pos/an_pos_race{track}_00_{distance}_{ground-1:02}_{inout-1}_{variant}`.
    /// Order: this distance with this ground and this inout, then the same distance with the other
    /// inout, then the same distance on any ground — a course's ribbons are metres apart, while a
    /// different distance is a different course and is never substituted. `surface` is
    /// `race_load.surface` (1 turf, 2 dirt), which is the clip's authored ground.
    /// </summary>
    public List<string> FindPosClipCandidates(int trackId, int distance, int surface, int inout)
    {
        var exact = new List<string>();
        var otherInout = new List<string>();
        var anyGround = new List<string>();
        if (trackId <= 0 || distance <= 0) return exact;

        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null) return exact;

        int groundIndex = Mathf.Max(0, surface - 1);
        int inoutIndex = Mathf.Max(0, inout - 1);
        string prefix = "race/course/" + trackId + "/pos/an_pos_race" + trackId + "_00_" + distance
            + "_";
        foreach (string key in main.AbList.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string[] parts = key.Substring(prefix.Length).Split('_');
            if (parts.Length != 3) continue;
            if (!int.TryParse(parts[0], out int groundValue)) continue;
            if (!int.TryParse(parts[1], out int inoutValue)) continue;
            if (groundValue == groundIndex && inoutValue == inoutIndex)
            {
                exact.Add(key);
            }
            else if (groundValue == groundIndex)
            {
                otherInout.Add(key);
            }
            else
            {
                anyGround.Add(key);
            }
        }
        exact.Sort(StringComparer.Ordinal);
        otherInout.Sort(StringComparer.Ordinal);
        anyGround.Sort(StringComparer.Ordinal);
        exact.AddRange(otherInout);
        exact.AddRange(anyGround);
        return exact;
    }

    /// <summary>
    /// The authored overrun path for a track: `an_pos_race{track}_01_0000_{ground-1:02}_{inout-1}`
    /// is a closed lap that starts a few metres past the finish line heading the same way
    /// (measured on Nakayama and Tokyo: join 0.0–2.2 m, heading within 1°), so the field keeps
    /// running along real course geometry after the line instead of off the map.
    /// `surface` is `race_load.surface` (1 turf, 2 dirt).
    /// </summary>
    public List<string> FindOverrunClipCandidates(int trackId, int surface)
    {
        var ordered = new List<string>();
        if (trackId <= 0) return ordered;

        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null) return ordered;

        int groundIndex = Mathf.Max(0, surface - 1);
        string prefix = "race/course/" + trackId + "/pos/an_pos_race" + trackId + "_01_0000_";
        var sameGround = new List<string>();
        var rest = new List<string>();
        foreach (string key in main.AbList.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string leaf = key.Substring(prefix.Length);
            string[] parts = leaf.Split('_');
            if (parts.Length != 3) continue;
            if (int.TryParse(parts[0], out int groundValue) && groundValue == groundIndex)
            {
                sameGround.Add(key);
            }
            else
            {
                rest.Add(key);
            }
        }
        sameGround.Sort(StringComparer.Ordinal);
        rest.Sort(StringComparer.Ordinal);
        ordered.AddRange(sameGround);
        ordered.AddRange(rest);
        return ordered;
    }

    /// <summary>
    /// Decodes one authored racing-line bundle through <see cref="UmaYuRacePosClip"/>. The bundle is
    /// read from disk and closed again, so nothing stays loaded and the world's teardown is
    /// unaffected. Returns false with a reason when the entry or its file is missing.
    /// </summary>
    public static bool TryLoadPosClip(string entryName, out UmaYuRacePosClip.Data data,
        out string reason)
    {
        data = null;
        reason = null;
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null)
        {
            reason = "asset list is not loaded";
            return false;
        }
        if (!main.AbList.TryGetValue(entryName, out UmaDatabaseEntry entry))
        {
            reason = "no manifest entry";
            return false;
        }
        return UmaYuRacePosClip.TryLoadFile(entry.Path, entry.FKey, out data, out reason);
    }

    /// <summary>
    /// The shared `race00000_gate000_000` / `_gate001_000` fallback. Some course sets ship no
    /// authored gate of their own, but the shared pair is the same 18-stall prefab (measured in
    /// Plan 1 Phase 2), so a gate is always available.
    /// </summary>
    public bool LoadSharedGate(Environment environment, out GameObject prefab, out string entry,
        out string reason)
    {
        prefab = null;
        entry = null;
        reason = null;
        string[] groups = { "00000" };
        string[] variants = { "000", "001", "010", "011" };
        string last = null;
        for (int groupIndex = 0; groupIndex < groups.Length; groupIndex++)
        {
            string group = groups[groupIndex];
            string directory = "3d/env/race/race" + group + "/race" + group + "_gate000/";
            for (int index = 0; index < variants.Length; index++)
            {
                string candidate = directory + "pfb_env_race" + group + "_gate" + variants[index]
                    + "_000";
                if (TryLoadPrefab(candidate, environment, out prefab, out last))
                {
                    entry = candidate;
                    return true;
                }
            }
        }
        reason = last ?? "no shared gate prefab";
        return false;
    }

    /// <summary>
    /// Resolves and loads the course mesh plus the season/weather/time environment prefab.
    /// The base mesh is `pfb_env_race{track}_{inout-1:0000}_002`; the variant is the
    /// `race_env_define` resource prefab, per track when present and from the shared
    /// `race00000_9000` group otherwise.
    /// </summary>
    public Environment LoadEnvironment(int courseId, int trackId, int season, int weather, int time)
    {
        var result = new Environment { CourseId = courseId, TrackId = trackId };
        if (!LoadTables())
        {
            result.Missing.Add("master.mdb race tables are unavailable: "
                + (_lastError ?? "unknown reason"));
            return result;
        }

        CourseSet course = FindCourse(courseId);
        if (course == null)
        {
            result.Missing.Add("race_course_set/" + courseId);
        }
        else if (course.TrackId != trackId)
        {
            result.Notes.Add("course " + courseId + " is authored for track " + course.TrackId
                + " but the session asked for track " + trackId);
        }

        int inout = course != null ? Mathf.Clamp(course.Inout, 1, 2) : 1;
        result.Inout = inout;

        string track = trackId.ToString();
        string courseDirectory = "3d/env/race/race" + track + "/race" + track + "_0000";
        string baseEntry = courseDirectory + "/pfb_env_race" + track + "_0000_002";

        GameObject basePrefab = null;
        if (!TryLoadPrefab(baseEntry, result, out basePrefab, out string baseReason))
        {
            string fallbackEntry = courseDirectory + "/pfb_env_race" + track + "_0001_002";
            if (TryLoadPrefab(fallbackEntry, result, out basePrefab, out string fallbackReason))
            {
                result.Notes.Add(baseReason + "; using " + fallbackEntry);
                baseEntry = fallbackEntry;
            }
            else
            {
                result.Missing.Add(baseEntry + ": " + (fallbackReason ?? baseReason));
            }
        }
        result.BaseEntry = baseEntry;
        result.BasePrefab = basePrefab;

        // Outer courses (inout 2) add the authored outer ribbon on top of the base mesh.
        if (inout == 2)
        {
            string outerEntry = courseDirectory + "/pfb_env_race" + track + "_0001_002";
            if (outerEntry == baseEntry)
            {
                result.Notes.Add("outer course overlay is the same asset as the base mesh");
            }
            else if (TryLoadPrefab(outerEntry, result, out GameObject outer, out string outerReason))
            {
                result.OuterPrefab = outer;
                result.OuterEntry = outerEntry;
            }
            else
            {
                result.Notes.Add("outer course overlay unavailable: " + outerReason);
            }
        }

        if (!_envResources.TryGetValue(EnvKey(trackId, season, weather, time), out int resource))
        {
            result.Missing.Add("race_env_define/" + trackId + "/" + season + "/" + weather
                + "/" + time);
            return result;
        }

        result.EnvResource = resource;
        FillAlbedoResources(result, trackId, resource);
        string asset = "pfb_env_race" + track + "_9000_" + resource.ToString("D3");
        string perTrack = "3d/env/race/race" + track + "/race" + track + "_9000/" + asset;
        string sharedAsset = "pfb_env_race00000_9000_" + resource.ToString("D3");
        string shared = "3d/env/race/race00000/race00000_9000/" + sharedAsset;

        bool perTrackOk = TryLoadPrefab(perTrack, result, out GameObject variant,
            out string variantReason);
        bool sharedOk = false;
        if (!perTrackOk)
        {
            sharedOk = TryLoadPrefab(shared, result, out variant, out variantReason);
        }

        if (perTrackOk || sharedOk)
        {
            result.VariantEntry = perTrackOk ? perTrack : shared;
            result.VariantPrefab = variant;
        }
        else
        {
            result.Missing.Add(shared + ": " + variantReason);
        }

        foreach (string note in result.Notes) Debug.Log("[race] environment: " + note);
        foreach (string missing in result.Missing) Debug.LogWarning("[race] missing asset: " + missing);

        return result;
    }

    /// <summary>
    /// Fills the material layer's candidate resource list: the session's own resource first, then
    /// every other resource `race_env_define` defines for the same track, ordered by id. Ordering
    /// keeps the fallback deterministic, and the set comes from the table rather than from a
    /// hard-coded season list.
    /// </summary>
    private void FillAlbedoResources(Environment environment, int trackId, int resource)
    {
        environment.AlbedoResources.Add(resource);
        if (!_envResourcesByTrack.TryGetValue(trackId, out SortedSet<int> trackResources)) return;
        foreach (int candidate in trackResources)
        {
            if (candidate != resource) environment.AlbedoResources.Add(candidate);
        }
    }

    /// <summary>
    /// Resolves and loads the trackside scenery families that are authored as one whole-course
    /// placement, so they can be instantiated at the world origin without repositioning. The
    /// Phase 5 probe measured which families those are: `_6000` (seasonal grass / flower overlay,
    /// 800-1000 m across) and `_guest000` (audience stand block, ~209 m). The piece families
    /// (`_1000` rails, `_2000` goal posts, `_3000` buildings, `_4000.._5000`, `_7000`) are single
    /// 5-12 m objects whose world placement lives in game runtime data this pass does not have, so
    /// they are deliberately not instantiated: doing so would stack every copy at the origin.
    ///
    /// `_6000` ships one prefab per environment resource with identical geometry, so exactly one is
    /// instantiated: the variant whose own material names carry the session's resource, preferring
    /// the same weather/time digit and then the lowest resource id.
    /// </summary>
    public List<GameObject> LoadScenery(Environment environment)
    {
        var scenery = new List<GameObject>();
        if (environment == null || environment.TrackId <= 0) return scenery;

        List<string> seasonal = FindTracksideEntries(environment.TrackId, "_6000/");
        string chosen = SelectSeasonalScenery(environment, seasonal);
        if (chosen != null) seasonal = new List<string> { chosen };
        else seasonal.Clear();

        List<string> stands = FindTracksideEntries(environment.TrackId, "_guest000/");
        seasonal.AddRange(stands);

        foreach (string entry in seasonal)
        {
            if (!TryLoadPrefab(entry, environment, out GameObject prefab, out string reason))
            {
                environment.Notes.Add("scenery unavailable: " + entry + " (" + reason + ")");
                continue;
            }
            scenery.Add(prefab);
            environment.SceneryEntries.Add(entry);
        }
        if (scenery.Count == 0)
        {
            environment.Notes.Add("no whole-scene trackside prefab resolved for track "
                + environment.TrackId);
        }
        return scenery;
    }

    /// <summary>
    /// The prefab entries of one track that belong to a family directory marker, for example
    /// `"_6000/"`. Only the families whose measured bounds are authored in world space are
    /// instantiated as-is; the piece families (`_1000` gate plates, `_2000` finish props, `_4000`
    /// flower stands, `tree000`, `prop000`) are origin-local and are placed by their own authored
    /// anchor instead (see <see cref="LoadFinishProp"/> and <see cref="LoadGateNamePlate"/>).
    /// </summary>
    public List<string> FindTracksideEntries(int trackId, string familyMarker)
    {
        var entries = new List<string>();
        UmaViewerMain main = UmaViewerMain.Instance;
        if (main == null || main.AbList == null || trackId <= 0) return entries;

        string track = trackId.ToString();
        string prefix = "3d/env/race/race" + track + "/";
        foreach (string key in main.AbList.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!key.Contains(familyMarker)) continue;
            entries.Add(key);
        }
        entries.Sort(StringComparer.Ordinal);
        return entries;
    }

    /// <summary>
    /// The `_6000` variant that belongs to the session's environment resource. Each prefab names
    /// its resource in its own material names (`..._6000_{resource}_alpha00`), which is what the
    /// Phase 5 probe measured, so the match is read from the asset instead of a season table.
    ///
    /// The variant is chosen by resource affinity only. Whether its albedo can actually be bound is
    /// decided at material time against real data, because the manifest and the bundles the player
    /// reads can come from different installs; a variant whose overlay cannot be textured is hidden
    /// there instead of guessed at here.
    /// </summary>
    private static string SelectSeasonalScenery(Environment environment, List<string> candidates)
    {
        int resource = environment.EnvResource;
        string best = null;
        int bestScore = int.MaxValue;
        foreach (string entry in candidates)
        {
            if (!TryLoadPrefab(entry, environment, out GameObject prefab, out string reason))
            {
                environment.Notes.Add("scenery unavailable: " + entry + " (" + reason + ")");
                continue;
            }
            string suffix = FindPrefabResourceSuffix(prefab);
            if (suffix == null) continue;

            int carried = ParseLeadingResource(suffix);
            int score = carried == resource ? 0
                : carried / 10 == resource / 10 ? 1
                : 2 + Math.Abs(carried - resource);
            if (score < bestScore)
            {
                bestScore = score;
                best = entry;
            }
        }
        return best;
    }

    /// <summary>The `{resource}_alphaNN` suffix carried by a scenery prefab's own materials.</summary>
    private static string FindPrefabResourceSuffix(GameObject prefab)
    {
        const string marker = "_6000_";
        foreach (Renderer renderer in prefab.GetComponentsInChildren<Renderer>(true))
        {
            if (renderer == null) continue;
            foreach (Material material in renderer.sharedMaterials)
            {
                if (material == null) continue;
                int index = material.name.IndexOf(marker, StringComparison.Ordinal);
                if (index < 0) continue;
                string tail = material.name.Substring(index + marker.Length);
                if (tail.Length < 3) continue;
                if (char.IsDigit(tail[0]) && char.IsDigit(tail[1]) && char.IsDigit(tail[2]))
                {
                    return tail;
                }
            }
        }
        return null;
    }

    private static int ParseLeadingResource(string suffix)
    {
        return int.TryParse(suffix.Substring(0, 3), out int resource) ? resource : 0;
    }

    /// <summary>Releases every bundle this environment loaded; the instances must be gone.</summary>
    public static void Unload(Environment environment)
    {
        if (environment == null) return;
        for (int index = environment.LoadedEntries.Count - 1; index >= 0; index--)
        {
            UmaAssetManager.UnloadAssetBundle(environment.LoadedEntries[index], true);
        }
        environment.LoadedEntries.Clear();
        environment.LoadedPrefabs.Clear();
        environment.LoadedTextures.Clear();
        environment.SceneryEntries.Clear();
        environment.AlbedoResources.Clear();
        environment.BasePrefab = null;
        environment.OuterPrefab = null;
        environment.VariantPrefab = null;
    }

    /// <summary>
    /// Loads one texture manifest entry through the same bookkeeping as the prefabs, so the
    /// bundle is released with the environment. The Phase 3B-2 albedo sets live in their own
    /// `textures` bundles, separate from the prefab that references them.
    /// </summary>
    public static bool TryLoadTexture(Environment environment, string entryName,
        out Texture2D texture, out string reason)
    {
        texture = null;
        reason = null;
        if (environment == null)
        {
            reason = "no race environment";
            return false;
        }
        if (environment.LoadedTextures.TryGetValue(entryName, out texture)) return true;

        AssetBundle bundle = EnsureBundle(entryName, environment, out reason);
        if (bundle == null) return false;

        string leaf = entryName.Substring(entryName.LastIndexOf('/') + 1);
        texture = bundle.LoadAsset<Texture2D>(leaf);
        if (texture == null)
        {
            foreach (Texture2D candidate in bundle.LoadAllAssets<Texture2D>())
            {
                texture = candidate;
                break;
            }
        }
        if (texture == null)
        {
            reason = "bundle contains no Texture2D";
            return false;
        }

        environment.LoadedTextures[entryName] = texture;
        return true;
    }

    private static bool TryLoadPrefab(string entryName, Environment environment,
        out GameObject prefab, out string reason)
    {
        prefab = null;
        reason = null;

        if (environment.LoadedPrefabs.TryGetValue(entryName, out GameObject cached))
        {
            prefab = cached;
            return true;
        }

        AssetBundle bundle = EnsureBundle(entryName, environment, out reason);
        if (bundle == null) return false;

        string leaf = entryName.Substring(entryName.LastIndexOf('/') + 1);
        prefab = bundle.LoadAsset<GameObject>(leaf);
        if (prefab == null)
        {
            foreach (GameObject candidate in bundle.LoadAllAssets<GameObject>())
            {
                prefab = candidate;
                break;
            }
        }
        if (prefab == null)
        {
            reason = "bundle contains no GameObject";
            return false;
        }

        environment.LoadedPrefabs[entryName] = prefab;
        return true;
    }

    /// <summary>Loads one manifest entry plus its prerequisites; null with a reason on failure.</summary>
    private static AssetBundle EnsureBundle(string entryName, Environment environment,
        out string reason)
    {
        reason = null;

        if (UmaViewerMain.Instance == null || UmaViewerMain.Instance.AbList == null)
        {
            reason = "asset list is not loaded";
            return null;
        }
        if (!UmaViewerMain.Instance.AbList.TryGetValue(entryName, out UmaDatabaseEntry entry))
        {
            reason = "no manifest entry";
            return null;
        }

        AssetBundle bundle = UmaAssetManager.LoadAssetBundle(entry, neverUnload: false, isRecursive: true);
        if (bundle == null)
        {
            reason = "bundle file is missing from the install";
            return null;
        }
        environment.LoadedEntries.Add(entry);
        return bundle;
    }

    private static string EnvKey(int trackId, int season, int weather, int time)
    {
        return trackId + "/" + season + "/" + weather + "/" + time;
    }

    private static int GetInt(DataRow row, string column)
    {
        if (row == null || !row.Table.Columns.Contains(column)) return 0;
        object value = row[column];
        if (value == null || value == DBNull.Value) return 0;
        try
        {
            return Convert.ToInt32(value);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static float GetFloat(DataRow row, string column)
    {
        if (row == null || !row.Table.Columns.Contains(column)) return 0f;
        object value = row[column];
        if (value == null || value == DBNull.Value) return 0f;
        try
        {
            return Convert.ToSingle(value);
        }
        catch (Exception)
        {
            return 0f;
        }
    }

    private static string GetString(DataRow row, string column)
    {
        if (row == null || !row.Table.Columns.Contains(column)) return null;
        object value = row[column];
        if (value == null || value == DBNull.Value) return null;
        string text = value as string ?? Convert.ToString(value);
        return string.IsNullOrEmpty(text) ? null : text;
    }
}
