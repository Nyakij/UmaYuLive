using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// Builds and tears down the 3D race world used from Plan 1 Phase 3B onward: the course mesh,
/// the season/weather environment prefab, a fixed wide debug camera and the lighting override.
/// Later phases attach the spline, gate, characters, camera director and result overlay here;
/// this builder owns only the course environment for now and never simulates physics.
/// </summary>
public sealed class UmaYuRaceSceneBuilder
{
    private const string RootName = "UmaYuRaceWorld";
    private const string CameraName = "UmaYuRaceCamera";
    private const float CameraFrameFactor = 1.35f;

    /// <summary>
    /// Sun pose used when the course prefab brings no directional light of its own. The azimuth is
    /// what the contact shadows are stretched along, so it is read back from the light that ends up
    /// in the scene rather than duplicated as a direction constant.
    /// </summary>
    private const float SunPitchDegrees = 52f;
    private const float SunYawDegrees = -35f;
    private const float SunIntensity = 1.15f;

    /// <summary>
    /// Per-light depth and normal bias for the 140 m / four-cascade race shadow map. The pipeline
    /// asset's own bias is tuned for the 50 m default; at 140 m a toon silhouette at 1.6 m needs a
    /// slightly deeper depth bias to avoid acne on the turf and a normal bias large enough that the
    /// outline quads do not self-shadow.
    /// </summary>
    private const float SunShadowDepthBias = 0.05f;
    private const float SunShadowNormalBias = 0.45f;
    private const float SunShadowNearPlane = 0.2f;

    /// <summary>
    /// Clip planes of the race lenses. Every broadcast station sits within 160 m of the field, so a
    /// 3000 m far plane keeps the depth buffer precise enough for the 0.3 m near plane (z-fighting
    /// and distant rail shimmer were both measured with the old radius-derived 6700-9600 m plane).
    /// The authored wide diorama shot keeps its own, larger plane because it frames the whole course.
    /// </summary>
    private const float RaceNearClipMetres = 0.3f;
    private const float RaceFarClipMetres = 3000f;

    private readonly UmaYuRaceAssets _assets = new UmaYuRaceAssets();
    private readonly UmaYuRaceMaterials _materials = new UmaYuRaceMaterials();
    private readonly UmaYuRaceTrack _track = new UmaYuRaceTrack();
    private readonly UmaYuRaceShadows _shadows = new UmaYuRaceShadows();
    private readonly List<Camera> _disabledCameras = new List<Camera>();
    private readonly List<string> _missing = new List<string>();
    private readonly List<GameObject> _scenery = new List<GameObject>();
    private UmaYuRaceAssets.Environment _environment;
    private GameObject _root;
    private GameObject _course;
    private Camera _camera;
    private UniversalAdditionalCameraData _cameraData;
    private Light _sun;
    private Vector3 _widePosition;
    private Quaternion _wideRotation;
    private float _wideFov = 45f;
    private float _wideNearClip = 0.3f;
    private float _wideFarClip = 3000f;
    private bool _hasWidePose;
    private bool _renderSettingsSaved;
    private bool _savedFog;
    private AmbientMode _savedAmbientMode;
    private Color _savedAmbientLight;

    /// <summary>True once a race world exists, even if the course itself degraded.</summary>
    public bool HasScene => _root != null;

    /// <summary>True when the course mesh resolved and is on screen.</summary>
    public bool HasCourse => _environment != null && _environment.HasCourse;

    /// <summary>Assets the current course needed but the install could not provide.</summary>
    public IReadOnlyList<string> MissingAssets => _missing;

    /// <summary>Documented fallbacks taken while resolving the current course.</summary>
    public IReadOnlyList<string> Notes =>
        _environment != null ? (IReadOnlyList<string>)_environment.Notes : Array.Empty<string>();

    /// <summary>Material classification counts of the current course.</summary>
    public UmaYuRaceMaterials.Summary MaterialSummary => _materials.LastApplied;

    /// <summary>
    /// The Phase 5 report: how many whole-scene trackside prefabs were instantiated, the movable-rail
    /// selection the course's `race_fence_set` resolved, and the finish props placed on their
    /// authored anchors, so an automated run can prove each path resolved instead of degrading
    /// silently.
    /// </summary>
    public sealed class SceneryReport
    {
        public int Prefabs;
        public readonly List<string> Entries = new List<string>();

        /// <summary>The authored movable-rail selection; null before a world is built.</summary>
        public UmaYuRaceAssets.RailSelection Rails;

        /// <summary>Finish props and start-gate plate placed at their authored anchors.</summary>
        public readonly List<PropReport> Props = new List<PropReport>();

        /// <summary>Props that ended up at the world origin instead of their anchor.</summary>
        public int StackedAtOrigin;
    }

    /// <summary>One placed trackside prop.</summary>
    public sealed class PropReport
    {
        public string Role;
        public string Entry;
        public string Locator;
        public Vector3 Position;

        /// <summary>True when the prop instance exists in the world.</summary>
        public bool Placed;

        /// <summary>True when the prop is the race's authored design; false for a documented fallback.</summary>
        public bool Authored;
    }

    /// <summary>The scenery that resolved for the current world.</summary>
    public SceneryReport Scenery { get; private set; } = new SceneryReport();

    /// <summary>The racing line and its gate/finish markers (Phase 3C).</summary>
    public UmaYuRaceTrack Track => _track;

    /// <summary>The Phase 6 shadow layer: ground shadow reception and per-runner contact patches.</summary>
    public UmaYuRaceShadows Shadows => _shadows;

    /// <summary>The directional light the shadow layer aligns to, or null before a world is built.</summary>
    public Light Sun => _sun;

    /// <summary>What the last track build produced, reported in `evt:race_ready.track`.</summary>
    public UmaYuRaceTrack.Summary TrackSummary => _track.LastSummary;

    /// <summary>The race window camera the field's far level-of-detail check measures against.</summary>
    public Camera Camera => _camera;

    /// <summary>The race world root; Phase 7A parents the paddock prop here.</summary>
    public Transform Root => _root != null ? _root.transform : null;

    /// <summary>The course id of the current world; Phase 7B resolves the intro row with it.</summary>
    public int CourseId { get; private set; }

    /// <summary>The race id of the current world; `0` when the session sent none.</summary>
    public int RaceId { get; private set; }

    /// <summary>The track id of the current world; Phase 7B resolves the title camera with it.</summary>
    public int TrackId { get; private set; }

    /// <summary>Base course mesh bounds; the debug camera frames this box.</summary>
    public Bounds CourseBounds { get; private set; }

    /// <summary>The scene's read-only race-table access, shared with later phases.</summary>
    public UmaYuRaceAssets Assets => _assets;

    /// <summary>The bundles and prefabs the current course resolved, for Phase 6A's camera probe.</summary>
    public UmaYuRaceAssets.Environment Environment => _environment;

    /// <summary>
    /// Replaces the current race world with the course for the session. Never throws for a
    /// missing asset: the degradation is collected in <see cref="MissingAssets"/>.
    /// </summary>
    public void Build(int courseId, int trackId, int season, int weather, int time,
        UmaYuRaceTrack.Layout layout, int raceId, int surface, int fieldSize, bool debugTrack)
    {
        Close();

        CourseId = courseId;
        TrackId = trackId;
        RaceId = raceId;

        _environment = _assets.LoadEnvironment(courseId, trackId, season, weather, time);
        _root = new GameObject(RootName);
        Scenery = new SceneryReport();

        CourseBounds = new Bounds(Vector3.zero, Vector3.one * 100f);
        if (_environment.BasePrefab != null)
        {
            _course = UnityEngine.Object.Instantiate(
                _environment.BasePrefab, _root.transform);
            _course.name = "race_course";
            CourseBounds = ComputeBounds(_course);
        }
        if (_environment.OuterPrefab != null)
        {
            GameObject outer = UnityEngine.Object.Instantiate(
                _environment.OuterPrefab, _root.transform);
            outer.name = "race_course_outer";
        }
        if (_environment.VariantPrefab != null)
        {
            GameObject variant = UnityEngine.Object.Instantiate(
                _environment.VariantPrefab, _root.transform);
            variant.name = "race_environment";
        }

        // The course prefab ships every movable-rail variant at once; the course's own
        // `race_fence_set` row decides which of them the venue draws.
        if (_course != null)
        {
            Scenery.Rails = _assets.ApplyRails(_course, courseId);
        }

        _materials.Apply(_root, _assets, _environment);
        AddScenery();
        _missing.Clear();
        _missing.AddRange(_environment.Missing);
        _missing.AddRange(_materials.MissingAssets);

        Bounds surfaceBounds = _course != null
            ? ComputeSurfaceBounds(_course)
            : new Bounds(Vector3.zero, Vector3.zero);
        if (surfaceBounds.size.x < 1f) surfaceBounds = CourseBounds;
        UmaYuRaceAssets.CourseSet courseRow = _assets.FindCourse(courseId);
        int inout = courseRow != null ? Mathf.Clamp(courseRow.Inout, 1, 2) : 1;
        _track.Build(layout, courseId, raceId, trackId, surface, inout, _assets, _environment,
            _root.transform, surfaceBounds, fieldSize, debugTrack, _missing, _environment.Notes);
        if (_track.IsBuilt)
        {
            Bounds combined = CourseBounds;
            combined.Encapsulate(_track.Bounds);
            CourseBounds = combined;
        }

        AddFinishProps(surface);

        SetupRenderSettings();
        SetupLighting();
        SetupCamera();

        // Phase 6: the shadow pipeline is configured and the course overlays are built after the
        // camera exists, so the graphics pass is applied to the pipeline the first frame renders
        // through. Restored in Close(), which is what keeps Live 3D on its own settings.
        UmaYuLiveBootstrap.ApplyRaceGraphics(true);
        _shadows.Build(_root, _sun);
        // The start gate is authored with its own shader, which ships no `ShadowCaster` pass either,
        // so its silhouette is projected onto the ground the same way a runner's is.
        if (_track.GateTransform != null)
        {
            _shadows.AttachCaster(_track.GateTransform.gameObject);
        }

        foreach (string note in _environment.Notes)
        {
            Debug.Log("[race] environment note: " + note);
        }
        foreach (string missing in _missing)
        {
            Debug.LogWarning("[race] environment missing: " + missing);
        }
    }

    /// <summary>
    /// Instantiates the trackside scenery families that are authored as a whole-course placement
    /// (seasonal `_6000` overlay and the `_guest000` stand block). They are added to the world root
    /// before the material layer runs, so their materials receive the same lightmap/albedo policy
    /// as the course; they need no transform fix-up because both families are authored at the
    /// world origin (measured in the Phase 5 probe).
    /// </summary>
    private void AddScenery()
    {
        List<GameObject> prefabs = _assets.LoadScenery(_environment);
        for (int index = 0; index < prefabs.Count; index++)
        {
            GameObject instance = UnityEngine.Object.Instantiate(prefabs[index], _root.transform);
            instance.name = "race_scenery_" + index.ToString("D2");
            _scenery.Add(instance);
        }
        Scenery.Prefabs = _scenery.Count;
        if (_environment != null) Scenery.Entries.AddRange(_environment.SceneryEntries);
        for (int index = 0; index < _scenery.Count; index++)
        {
            _materials.ApplyScenery(_scenery[index], _environment);
        }
        if (prefabs.Count > 0)
        {
            Debug.Log("[race] scenery prefabs: " + prefabs.Count);
        }
    }

    /// <summary>
    /// Places the authored finish props on the course's own anchor transforms: the finish gate
    /// (`race.goal_gate`), its flower arrangement (`race.goal_flower`) and the start-gate name plate.
    /// Each anchor is a locator inside the course prefab (`pos_goal_{turf|dirt}`,
    /// `pos_goal_flower_{turf|dirt}`, measured in the Phase 5 probe), so no world position is
    /// invented here; a missing locator is recorded and the prop is not placed.
    /// </summary>
    private void AddFinishProps(int surface)
    {
        if (_root == null || _environment == null) return;

        string ground = surface == 2 ? "dirt" : "turf";
        UmaYuRaceAssets.RaceGateRow row = _assets.FindRaceRow(RaceId)
            ?? _assets.FindStartGate(CourseId, RaceId);
        int goalGate = row != null ? row.GoalGate : 0;
        int goalFlower = row != null ? row.GoalFlower : 0;

        PlaceProp("goal_gate", goalGate, false, "pos_goal_" + ground);
        PlaceProp("goal_flower", goalFlower, true, "pos_goal_flower_" + ground);
        PlaceGatePlate();

        if (Scenery.Props.Count > 0)
        {
            Debug.Log("[race] finish props: " + Scenery.Props.Count + " placed");
        }
    }

    private void PlaceProp(string role, int designId, bool flower, string locatorName)
    {
        Transform locator = FindChild(_course != null ? _course.transform : null, locatorName);
        if (locator == null)
        {
            Scenery.Props.Add(new PropReport { Role = role, Locator = locatorName, Placed = false });
            if (_environment != null)
            {
                _environment.Notes.Add(role + " anchor " + locatorName
                    + " is not authored on this course");
            }
            return;
        }

        bool resolved = _assets.LoadFinishProp(_environment, TrackId, designId, flower,
            out GameObject prefab, out string entry, out string reason);
        if (prefab == null)
        {
            Scenery.Props.Add(new PropReport
            {
                Role = role,
                Entry = entry,
                Locator = locatorName,
                Position = locator.position,
                Placed = false
            });
            // A race that authors no design is normal and silent; a design that failed to load is
            // recorded so a missing download is visible in the notes.
            if (designId > 0 && reason != null && _environment != null)
            {
                _environment.Notes.Add(reason);
            }
            return;
        }

        GameObject instance = UnityEngine.Object.Instantiate(prefab, _root.transform);
        instance.name = role;
        instance.transform.SetPositionAndRotation(locator.position, locator.rotation);
        _scenery.Add(instance);
        _materials.ApplyFinishProp(instance);
        Scenery.Props.Add(new PropReport
        {
            Role = role,
            Entry = entry,
            Locator = locatorName,
            Position = instance.transform.position,
            Placed = true,
            Authored = resolved
        });
        if (instance.transform.position.magnitude < 0.5f) Scenery.StackedAtOrigin++;
    }

    /// <summary>
    /// Places the start-gate name plate on the gate row the track build placed. The plate and the
    /// gate prefab share the authored convention (`+X` along the stall row, origin at the first
    /// stall), so the plate inherits the gate's transform instead of recomputing the row.
    /// </summary>
    private void PlaceGatePlate()
    {
        Transform gate = _track.GateTransform;
        if (!_track.IsBuilt || gate == null) return;
        if (!_assets.LoadGateNamePlate(_environment, TrackId, out GameObject prefab,
            out string entry, out string reason))
        {
            Scenery.Props.Add(new PropReport { Role = "gate_plate", Entry = entry, Placed = false });
            if (reason != null && _environment != null) _environment.Notes.Add(reason);
            return;
        }

        GameObject instance = UnityEngine.Object.Instantiate(prefab, _root.transform);
        instance.name = "gate_plate";
        instance.transform.SetPositionAndRotation(gate.position, gate.rotation);
        _scenery.Add(instance);
        _materials.ApplyFinishProp(instance);
        Scenery.Props.Add(new PropReport
        {
            Role = "gate_plate",
            Entry = entry,
            Locator = "start_gate",
            Position = instance.transform.position,
            Placed = true,
            Authored = true
        });
        if (instance.transform.position.magnitude < 0.5f) Scenery.StackedAtOrigin++;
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
    /// Per-frame scene upkeep: the distance-based LOD exchange for the course chunks. Safe to
    /// call before the camera exists; it simply does nothing then.
    /// </summary>
    public void UpdateFrame()
    {
        if (_camera == null) return;
        _materials.UpdateLod(_camera.transform.position);
    }

    /// <summary>
    /// Frame the start gate close up, so the 18 slots are visible for Phase 3C verification.
    /// The wide course shot is restored by <see cref="FocusWide"/>.
    /// </summary>
    public void FocusStartGate()
    {
        if (_camera == null || !_track.IsBuilt) return;
        Vector3 center = _track.GateCenter;
        Vector3 forward = _track.StartForward;
        _camera.transform.position = center - forward * 22f + Vector3.up * 7f;
        _camera.transform.LookAt(center + Vector3.up * 0.8f);
        _camera.fieldOfView = 45f;
        ApplyRaceOptics();
    }

    /// <summary>
    /// Applies the tight race-lens clip planes to the window camera. Called by every broadcast shot
    /// and by the finish framing, so the depth range stays 0.3-3000 m for the whole race and only
    /// the authored wide diorama restores the course-wide range.
    /// </summary>
    public void ApplyRaceOptics()
    {
        if (_camera == null) return;
        _camera.nearClipPlane = RaceNearClipMetres;
        _camera.farClipPlane = RaceFarClipMetres;
    }

    /// <summary>Restores the course-wide debug shot saved when the camera was built.</summary>
    public void FocusWide()
    {
        if (_camera == null || !_hasWidePose) return;
        _camera.transform.position = _widePosition;
        _camera.transform.rotation = _wideRotation;
        _camera.fieldOfView = _wideFov;
        _camera.nearClipPlane = _wideNearClip;
        _camera.farClipPlane = _wideFarClip;
    }

    /// <summary>Destroys the race world, releases its bundles and restores the viewer state.</summary>
    public void Close()
    {
        // Phase 6: the shadow overlays belong to the course transform being destroyed, and the
        // process-wide graphics overrides must be undone before the Live 3D rig renders again.
        _shadows.Close();
        UmaYuLiveBootstrap.ApplyRaceGraphics(false);
        _cameraData = null;
        _sun = null;

        for (int index = 0; index < _disabledCameras.Count; index++)
        {
            if (_disabledCameras[index] != null) _disabledCameras[index].enabled = true;
        }
        _disabledCameras.Clear();

        if (_root != null)
        {
            // Deactivate first so the still-visible frame does not lose the materials that
            // AssetBundle.Unload(true) destroys at the end of this call.
            _root.SetActive(false);
            _materials.Close();
            _track.Close();
            UnityEngine.Object.Destroy(_root);
            _root = null;
        }
        _camera = null;
        _hasWidePose = false;
        _missing.Clear();
        _scenery.Clear();
        _course = null;

        UmaYuRaceAssets.Unload(_environment);
        _environment = null;

        RestoreRenderSettings();
        CourseBounds = default;
    }


    private void SetupRenderSettings()
    {
        _savedFog = RenderSettings.fog;
        _savedAmbientMode = RenderSettings.ambientMode;
        _savedAmbientLight = RenderSettings.ambientLight;
        _renderSettingsSaved = true;

        RenderSettings.fog = false;
        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = new Color(0.52f, 0.55f, 0.6f);
    }

    private void RestoreRenderSettings()
    {
        if (!_renderSettingsSaved) return;
        RenderSettings.fog = _savedFog;
        RenderSettings.ambientMode = _savedAmbientMode;
        RenderSettings.ambientLight = _savedAmbientLight;
        _renderSettingsSaved = false;
    }

    private void SetupLighting()
    {
        foreach (Light light in UnityEngine.Object.FindObjectsOfType<Light>())
        {
            if (light != null && light.enabled && light.type == LightType.Directional)
            {
                _sun = light;
                break;
            }
        }

        if (_sun == null)
        {
            var sun = new GameObject("UmaYuRaceSun");
            sun.transform.SetParent(_root.transform, false);
            sun.transform.rotation = Quaternion.Euler(SunPitchDegrees, SunYawDegrees, 0f);
            _sun = sun.AddComponent<Light>();
            _sun.type = LightType.Directional;
            _sun.color = Color.white;
            _sun.intensity = SunIntensity;
        }

        ConfigureSunShadows(_sun);
    }

    /// <summary>
    /// Gives the directional light the shadow settings the 140 m race map needs. The bias values are
    /// per light because the pipeline asset's bias is shared with every other camera in the process
    /// and was tuned for a 50 m map; the strength keeps the toon bodies readable on a bright turf.
    /// </summary>
    private static void ConfigureSunShadows(Light sun)
    {
        if (sun == null) return;
        sun.shadows = LightShadows.Soft;
        sun.shadowStrength = 0.85f;
        sun.shadowBias = SunShadowDepthBias;
        sun.shadowNormalBias = SunShadowNormalBias;
        sun.shadowNearPlane = SunShadowNearPlane;
    }

    private void SetupCamera()
    {
        var cameraObject = new GameObject(CameraName);
        cameraObject.transform.SetParent(_root.transform, false);
        _camera = cameraObject.AddComponent<Camera>();
        _camera.depth = 100f;
        _camera.fieldOfView = 45f;
        _camera.clearFlags = RenderSettings.skybox != null
            ? CameraClearFlags.Skybox
            : CameraClearFlags.SolidColor;
        if (_camera.clearFlags == CameraClearFlags.SolidColor)
        {
            _camera.backgroundColor = new Color(0.55f, 0.72f, 0.9f);
        }

        SetupCameraData(cameraObject);

        Bounds bounds = CourseBounds;
        float radius = Mathf.Max(1f, bounds.extents.magnitude);
        Vector3 direction = new Vector3(-0.9f, 0.62f, -0.9f).normalized;
        _camera.transform.position = bounds.center + direction * radius * CameraFrameFactor;
        _camera.transform.LookAt(bounds.center);
        _wideNearClip = Mathf.Max(0.1f, radius * 0.0005f);
        _wideFarClip = Mathf.Max(1000f, radius * 8f);
        _camera.nearClipPlane = _wideNearClip;
        _camera.farClipPlane = _wideFarClip;

        _widePosition = _camera.transform.position;
        _wideRotation = _camera.transform.rotation;
        _wideFov = _camera.fieldOfView;
        _hasWidePose = true;

        foreach (Camera existing in Camera.allCameras)
        {
            if (existing == null || existing == _camera || !existing.enabled) continue;
            existing.enabled = false;
            _disabledCameras.Add(existing);
        }
    }

    /// <summary>
    /// Attaches URP's per-camera data and switches on what a URP camera does not do by default:
    /// shadow rendering, MSAA, HDR and post-processing. The antialiasing fallback is only selected
    /// when the user's MSAA request is 0, so the two never stack — SMAA on top of 4x MSAA would
    /// soften the very outline this phase is sharpening.
    /// </summary>
    private void SetupCameraData(GameObject cameraObject)
    {
        _cameraData = cameraObject.GetComponent<UniversalAdditionalCameraData>();
        if (_cameraData == null) _cameraData = cameraObject.AddComponent<UniversalAdditionalCameraData>();
        _cameraData.renderShadows = true;
        _cameraData.renderPostProcessing = true;
        _cameraData.stopNaN = true;
        _cameraData.dithering = false;
        // MSAA and HDR are camera-level switches in URP 14; the pipeline asset decides the sample
        // count, the camera only opts in.
        _camera.allowMSAA = true;
        _camera.allowHDR = true;
        _cameraData.antialiasing = UmaYuLiveBootstrap.MsaaEffective == 0
            ? AntialiasingMode.SubpixelMorphologicalAntiAliasing
            : AntialiasingMode.None;
    }

    private static Bounds ComputeSurfaceBounds(GameObject instance)
    {
        Renderer[] renderers = instance.GetComponentsInChildren<Renderer>(true);
        bool hasBounds = false;
        Bounds bounds = default;
        for (int index = 0; index < renderers.Length; index++)
        {
            Renderer renderer = renderers[index];
            if (renderer == null || !renderer.enabled) continue;
            Material material = renderer.sharedMaterial;
            if (material == null) continue;
            string name = material.name;
            bool surface = name.Contains("_base00") || name.Contains("_turf00")
                || name.Contains("_dirt00");
            if (!surface || name.EndsWith("_H") || name.Contains("_far")) continue;
            if (!hasBounds)
            {
                bounds = renderer.bounds;
                hasBounds = true;
            }
            else
            {
                bounds.Encapsulate(renderer.bounds);
            }
        }
        return bounds;
    }

    private static Bounds ComputeBounds(GameObject instance)
    {
        Renderer[] renderers = instance.GetComponentsInChildren<Renderer>(true);
        bool hasBounds = false;
        Bounds bounds = new Bounds(instance.transform.position, Vector3.one * 100f);
        for (int index = 0; index < renderers.Length; index++)
        {
            Renderer renderer = renderers[index];
            if (renderer == null || renderer is ParticleSystemRenderer
                || renderer is TrailRenderer || renderer is LineRenderer)
            {
                continue;
            }
            if (!hasBounds)
            {
                bounds = renderer.bounds;
                hasBounds = true;
            }
            else
            {
                bounds.Encapsulate(renderer.bounds);
            }
        }
        return bounds;
    }
}
