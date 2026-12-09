using System;
using System.Collections.Generic;
using Gallop.Live;
using Gallop.Live.Cutt;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// <summary>
/// UmaYu Live DevTools plug-in core. Builds the object inventory of the currently loaded
/// live (CUTT object tracks resolved against StageObjectMap, hand-held character props,
/// special song effects and the characters themselves), and renders per-object PNG
/// thumbnails offscreen, throttled to at most two objects per frame so the live render
/// never stalls. It also drives the Phase 4 visual dev tools: the Xray material swap and
/// the skeleton Lines overlay, both scoped to the running live and fully restored on
/// disable or session end. Attached next to UmaYuIpcServer; answers flow back to the
/// desktop client through the IPC server as `dev_objects` / `dev_thumb` events.
/// </summary>
public class UmaYuLiveDevTools : MonoBehaviour
{
    /// <summary>Session singleton (same GameObject as UmaYuIpcServer).</summary>
    public static UmaYuLiveDevTools Instance { get; private set; }

    private const int ThumbSize = 128;
    private const int MaxThumbRendersPerFrame = 2;
    /// <summary>Project layer 31 is unused - dedicated to DevTools thumbnail isolation.</summary>
    private const int ThumbLayer = 31;

    /// <summary>One inventoried object of the currently loaded live.</summary>
    private sealed class DevObject
    {
        public string Name;
        public string Kind;
        public GameObject Go;
        /// <summary>Authored visibility windows in seconds [start, end] (empty = always/unknown).</summary>
        public List<Vector2> Windows = new List<Vector2>();
        public bool HasRenderer;
        public bool ThumbDone;
    }

    /// <summary>Runtime visibility override for one object (DevTools plug-in; lives only in
    /// RAM — the persisted copy is the JSON file owned by the UmaYu desktop client).</summary>
    private sealed class OverrideEntry
    {
        /// <summary>Visible only inside these windows (seconds); empty = no window rule.</summary>
        public readonly List<Vector2> Windows = new List<Vector2>();
        /// <summary>Force switch on top of the windows: null = follow windows, "on"/"off" = always.</summary>
        public string Forced;
    }

    private readonly Dictionary<string, OverrideEntry> _overrides
        = new Dictionary<string, OverrideEntry>();


    private readonly List<DevObject> _objects = new List<DevObject>();
    private readonly Queue<DevObject> _thumbQueue = new Queue<DevObject>();
    private Camera _thumbCamera;
    private RenderTexture _thumbRt;

    private bool _xrayEnabled;
    private bool _skeletonEnabled;
    /// <summary>Original sharedMaterials per renderer, saved while Xray is enabled.</summary>
    private readonly Dictionary<Renderer, Material[]> _xraySaved = new Dictionary<Renderer, Material[]>();
    /// <summary>Per-kind Xray material instances (created once, destroyed on teardown).</summary>
    private readonly Dictionary<string, Material> _xrayMaterials = new Dictionary<string, Material>();
    /// <summary>The single skeleton Lines mesh (refilled every LateUpdate while enabled).</summary>
    private Mesh _skeletonMesh;
    private Material _skeletonLineMaterial;
    private readonly HashSet<Transform> _skeletonBones = new HashSet<Transform>();
    private int _skeletonDrawLayer;
    private readonly List<Vector3> _skeletonVerts = new List<Vector3>();
    private readonly List<int> _skeletonIndices = new List<int>();

    private void Awake()
    {
        Instance = this;
    }

    private void OnDestroy()
    {
        if (Instance == this) Instance = null;
        SetXray(false);
        SetSkeleton(false);
        DestroyThumbSession();
        _objects.Clear();
        _thumbQueue.Clear();
        DestroyXrayMaterials();
    }

    /// <summary>
    /// Rebuilds the inventory of the currently loaded live: CUTT object tracks (merged with
    /// their authored renderEnable windows), hand-held character props (authored windows from
    /// the active LiveSongProfile), profile-declared specials/effects and the characters.
    /// </summary>
    public void RebuildInventory()
    {
        var director = Director.instance;
        _objects.Clear();
        _thumbQueue.Clear();
        if (director == null || !director._isLiveSetup) return;

        CollectStageObjects(director);
        CollectCharacterProps(director);
        CollectCharacters(director);
        CollectProfileSpecials(director);
        CollectProfileEffects(director);
    }

    /// <summary>Serializes the inventory as the `dev_objects` event payload.</summary>
    public JObject BuildObjectsEvent(int musicId)
    {
        var objects = new JArray();
        foreach (var obj in _objects)
        {
            var windows = new JArray();
            foreach (var window in obj.Windows)
            {
                windows.Add(new JObject
                {
                    ["start"] = Math.Round((double)window.x, 3),
                    ["end"] = Math.Round((double)window.y, 3),
                });
            }
            objects.Add(new JObject
            {
                ["name"] = obj.Name,
                ["kind"] = obj.Kind,
                ["active"] = obj.Go != null && obj.Go.activeInHierarchy,
                ["windows"] = windows,
                ["has_thumb"] = obj.HasRenderer,
            });
        }
        return new JObject
        {
            ["evt"] = "dev_objects",
            ["music_id"] = musicId,
            ["objects"] = objects,
        };
    }

    /// <summary>
    /// Final visibility gate, consulted after all authored logic has produced its answer
    /// (timeline renderEnable, prop windows). When the DevTools table holds an override for
    /// `name` (normalized, `(Clone)` stripped): "on"/"off" forces the result, otherwise the
    /// windows rule wins (visible inside any window). Everything else passes through
    /// untouched, so the cost for an unmodified live is one dictionary emptiness check.
    /// </summary>
    public static bool ApplyVisibilityFilter(string name, bool authored)
    {
        var inst = Instance;
        if (inst == null || inst._overrides.Count == 0 || string.IsNullOrEmpty(name)) return authored;

        string key = name.Replace("(Clone)", "").Trim();
        if (!inst._overrides.TryGetValue(key, out var overrideEntry)) return authored;

        if (overrideEntry.Forced == "on") return true;
        if (overrideEntry.Forced == "off") return false;
        if (overrideEntry.Windows.Count > 0)
        {
            float now = Director.instance != null ? Director.instance._liveCurrentTime : 0f;
            foreach (var window in overrideEntry.Windows)
            {
                if (now >= window.x && now < window.y) return true;
            }
            return false;
        }
        return authored;
    }

    /// <summary>
    /// Replaces the runtime override table with the given entries (the UmaYu desktop client
    /// owns the persisted copy and pushes the full song list on load and on each save).
    /// Times are seconds, clamped to [0, song duration]; invalid spans are dropped.
    /// </summary>
    public void SetOverrides(
        IEnumerable<(string name, List<Vector2> windows, string forced)> entries)
    {
        _overrides.Clear();
        float duration = Director.instance != null ? Director.instance.totalTime : 0f;
        foreach (var (name, windows, forced) in entries)
        {
            if (string.IsNullOrEmpty(name)) continue;
            var entry = new OverrideEntry { Forced = forced == "on" || forced == "off" ? forced : null };
            foreach (var w in windows)
            {
                float start = Mathf.Clamp(w.x, 0f, duration);
                float end = Mathf.Clamp(w.y, 0f, duration);
                if (end > start) entry.Windows.Add(new Vector2(start, end));
            }
            entry.Windows.Sort((a, b) => a.x.CompareTo(b.x));
            _overrides[name.Replace("(Clone)", "").Trim()] = entry;
        }
    }

    /// <summary>
    /// Removes override entries: specific names when provided, the whole table otherwise.
    /// </summary>
    public void ClearOverrides(IEnumerable<string> names)
    {
        if (names == null)
        {
            _overrides.Clear();
            return;
        }
        foreach (var name in names)
        {
            _overrides.Remove(name.Replace("(Clone)", "").Trim());
        }
    }

    /// <summary>Whether the Xray material swap is currently active.</summary>
    public bool XrayEnabled => _xrayEnabled;

    /// <summary>Whether the skeleton Lines overlay is currently active.</summary>
    public bool SkeletonEnabled => _skeletonEnabled;

    /// <summary>
    /// Enables or disables the Xray view (idempotent). While enabled, every mesh renderer
    /// in the live scene (excluding particle/trail/line renderers and the DevTools thumbnail
    /// layer) draws with a per-kind tinted transparent URP material: characters cyan,
    /// hand-held props amber, stage objects magenta, anything else white. Original
    /// sharedMaterials are cached and restored exactly on disable or session end. Note:
    /// authored MaterialPropertyBlock effects (rim, BgColor1) are lost while Xray is on —
    /// an accepted characteristic of this dev tool.
    /// </summary>
    public void SetXray(bool on)
    {
        if (on == _xrayEnabled) return;
        _xrayEnabled = on;
        if (on) EnableXray(); else DisableXray();
    }

    /// <summary>Swaps every eligible renderer's sharedMaterials to the per-kind Xray
    /// material, caching the original arrays per renderer instance.</summary>
    private void EnableXray()
    {
        // The kind tints resolve against the inventory; build it on demand so the
        // toggle also works when the DevTools UI never requested the object list.
        if (_objects.Count == 0) RebuildInventory();
        var shader = Resources.Load<Shader>("Materials/UmaXray");
        if (shader == null)
        {
            UmaYuIpcServer.Instance?.Log("devtools xray shader missing");
            _xrayEnabled = false;
            return;
        }

        var kindRoots = new Dictionary<GameObject, string>();
        foreach (var obj in _objects)
        {
            if (obj.Go != null && !kindRoots.ContainsKey(obj.Go)) kindRoots.Add(obj.Go, obj.Kind);
        }

        foreach (var renderer in UnityEngine.Object.FindObjectsOfType<Renderer>())
        {
            if (renderer is ParticleSystemRenderer || renderer is TrailRenderer
                || renderer is LineRenderer || renderer.gameObject.layer == ThumbLayer) continue;

            Mesh mesh = renderer is SkinnedMeshRenderer skinned
                ? skinned.sharedMesh
                : (renderer.GetComponent<MeshFilter>() != null
                    ? renderer.GetComponent<MeshFilter>().sharedMesh
                    : null);
            if (mesh == null || _xraySaved.ContainsKey(renderer)) continue;

            _xraySaved[renderer] = renderer.sharedMaterials;
            var mats = renderer.sharedMaterials;
            var xray = GetXrayMaterial(ResolveKind(renderer.transform, kindRoots), shader);
            for (int i = 0; i < mats.Length; i++) mats[i] = xray;
            renderer.sharedMaterials = mats;
        }
    }

    /// <summary>Restores every cached original sharedMaterials array exactly as found.</summary>
    private void DisableXray()
    {
        foreach (var pair in _xraySaved)
        {
            if (pair.Key != null) pair.Key.sharedMaterials = pair.Value;
        }
        _xraySaved.Clear();
    }

    /// <summary>Returns the cached per-kind Xray material, creating it on first use.</summary>
    private Material GetXrayMaterial(string kind, Shader shader)
    {
        if (_xrayMaterials.TryGetValue(kind, out var mat)) return mat;

        Color tint;
        switch (kind)
        {
            case "chara": tint = new Color(0.30f, 0.80f, 1.00f, 0.35f); break;
            case "chara_prop": tint = new Color(1.00f, 0.70f, 0.20f, 0.35f); break;
            case "stage": tint = new Color(1.00f, 0.30f, 0.90f, 0.35f); break;
            default: tint = new Color(1.00f, 1.00f, 1.00f, 0.35f); break;
        }
        mat = new Material(shader);
        mat.SetColor("_BaseColor", tint);
        _xrayMaterials[kind] = mat;
        return mat;
    }

    /// <summary>Destroys the per-kind Xray material instances (OnDestroy teardown).</summary>
    private void DestroyXrayMaterials()
    {
        foreach (var mat in _xrayMaterials.Values)
        {
            if (mat != null) UnityEngine.Object.Destroy(mat);
        }
        _xrayMaterials.Clear();
    }

    /// <summary>Walks up the transform ancestors to find the inventoried root and its kind;
    /// "other" when the renderer belongs to nothing inventoried.</summary>
    private static string ResolveKind(Transform transform, Dictionary<GameObject, string> kindRoots)
    {
        while (transform != null)
        {
            if (kindRoots.TryGetValue(transform.gameObject, out var kind)) return kind;
            transform = transform.parent;
        }
        return "other";
    }

    /// <summary>
    /// Enables or disables the skeleton overlay (idempotent). While enabled, a single
    /// Lines-topology mesh is refilled every LateUpdate from the parent-child pairs of the
    /// SkinnedMeshRenderer bones of characters and boned props, and drawn with
    /// Graphics.DrawMesh using the lime unlit overlay material. ZTest Always makes the
    /// lines draw through every object; Graphics.DrawMesh follows whatever camera is
    /// active, so no camera callback is needed.
    /// </summary>
    public void SetSkeleton(bool on)
    {
        if (on == _skeletonEnabled) return;
        _skeletonEnabled = on;
        if (on) EnableSkeleton(); else DisableSkeleton();
    }

    /// <summary>Creates the skeleton Lines mesh and its lime overlay material.</summary>
    private void EnableSkeleton()
    {
        var shader = Resources.Load<Shader>("Materials/UmaSkeletonLines");
        if (shader == null)
        {
            UmaYuIpcServer.Instance?.Log("devtools skeleton shader missing");
            _skeletonEnabled = false;
            return;
        }

        _skeletonLineMaterial = new Material(shader);
        _skeletonLineMaterial.SetColor("_BaseColor", new Color(0.2f, 1.0f, 0.2f, 1.0f));
        if (_skeletonMesh == null)
        {
            _skeletonMesh = new Mesh { name = "UmaYuSkeletonLines" };
        }
        _skeletonDrawLayer = 0;
    }

    /// <summary>Destroys the skeleton mesh and material, and clears the bone set.</summary>
    private void DisableSkeleton()
    {
        if (_skeletonMesh != null)
        {
            UnityEngine.Object.Destroy(_skeletonMesh);
            _skeletonMesh = null;
        }
        if (_skeletonLineMaterial != null)
        {
            UnityEngine.Object.Destroy(_skeletonLineMaterial);
            _skeletonLineMaterial = null;
        }
        _skeletonBones.Clear();
    }

    /// <summary>Refills the skeleton Lines mesh from the bone parent-child pairs and draws
    /// it over the scene; runs only while the overlay is enabled.</summary>
    private void LateUpdate()
    {
        if (!_skeletonEnabled || _skeletonMesh == null || _skeletonLineMaterial == null) return;

        RefreshSkeletonBones();
        _skeletonVerts.Clear();
        _skeletonIndices.Clear();
        foreach (var bone in _skeletonBones)
        {
            if (bone == null || bone.parent == null) continue;
            if (!_skeletonBones.Contains(bone.parent)) continue;
            _skeletonIndices.Add(_skeletonVerts.Count);
            _skeletonVerts.Add(bone.parent.position);
            _skeletonIndices.Add(_skeletonVerts.Count);
            _skeletonVerts.Add(bone.position);
        }
        if (_skeletonIndices.Count == 0) return;

        _skeletonMesh.Clear();
        _skeletonMesh.SetVertices(_skeletonVerts);
        _skeletonMesh.SetIndices(_skeletonIndices, MeshTopology.Lines, 0);
        _skeletonMesh.RecalculateBounds();

        Graphics.DrawMesh(_skeletonMesh, Matrix4x4.identity, _skeletonLineMaterial,
            _skeletonDrawLayer);
    }

    /// <summary>Rebuilds the bone set from the characters and boned props of the current
    /// inventory (every LateUpdate, so seek/spawn changes stay reflected). The draw layer
    /// is taken from the first character container.</summary>
    private void RefreshSkeletonBones()
    {
        _skeletonBones.Clear();
        _skeletonDrawLayer = 0;
        var director = Director.instance;
        if (director == null || !director._isLiveSetup) return;
        // Bones come from the inventory (characters + boned props); build it on demand
        // so the overlay also works when the DevTools UI never requested the object list.
        if (_objects.Count == 0) RebuildInventory();

        foreach (var obj in _objects)
        {
            if (obj.Go == null || (obj.Kind != "chara" && obj.Kind != "chara_prop")) continue;
            if (obj.Kind == "chara" && _skeletonDrawLayer == 0) _skeletonDrawLayer = obj.Go.layer;
            foreach (var smr in obj.Go.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr.sharedMesh == null || smr.bones == null) continue;
                foreach (var bone in smr.bones)
                {
                    if (bone != null) _skeletonBones.Add(bone);
                }
            }
        }
    }

    /// <summary>
    /// Queues thumbnail rendering for the requested object names (empty/null = every
    /// inventoried object with a renderable mesh). Runs on the Unity main thread.
    /// </summary>
    public void EnqueueThumbs(IEnumerable<string> names)
    {
        if (_objects.Count == 0) return;
        if (names == null)
        {
            foreach (var obj in _objects)
            {
                if (obj.HasRenderer && !obj.ThumbDone) _thumbQueue.Enqueue(obj);
            }
            return;
        }
        var wanted = new HashSet<string>(names);
        foreach (var obj in _objects)
        {
            if (obj.HasRenderer && wanted.Contains(obj.Name))
            {
                // Explicitly named objects re-render even if a thumbnail already exists.
                obj.ThumbDone = false;
                _thumbQueue.Enqueue(obj);
            }
        }
    }

    private void Update()
    {
        var director = Director.instance;
        if (director == null || !director._isLiveSetup)
        {
            // The live ended: drop the override table and the thumbnail queue, and free
            // the offscreen resources — overrides must never leak into the next session.
            if (_overrides.Count > 0) _overrides.Clear();
            _thumbQueue.Clear();
            DestroyThumbSession();
            // Restore the Xray materials and drop the skeleton mesh before the scene is
            // dismantled, so virtual materials never leak into the next session.
            SetXray(false);
            SetSkeleton(false);
            return;
        }

        int budget = MaxThumbRendersPerFrame;
        while (_thumbQueue.Count > 0 && budget-- > 0)
        {
            EnsureCameraAndRt();
            RenderThumb(_thumbQueue.Dequeue());
        }
        if (_thumbQueue.Count == 0) DestroyThumbSession();
    }

    private void EnsureCameraAndRt()
    {
        if (_thumbCamera == null)
        {
            var go = new GameObject("UmaYuDevToolsThumbCamera");
            _thumbCamera = go.AddComponent<Camera>();
            _thumbCamera.enabled = false;
            _thumbCamera.cullingMask = 1 << ThumbLayer;
            _thumbCamera.clearFlags = CameraClearFlags.SolidColor;
            _thumbCamera.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _thumbCamera.orthographic = true;
            _thumbCamera.nearClipPlane = 0.01f;
            _thumbCamera.farClipPlane = 2000f;
            _thumbCamera.stereoTargetEye = StereoTargetEyeMask.None;
        }
        if (_thumbRt == null)
        {
            _thumbRt = new RenderTexture(ThumbSize, ThumbSize, 16, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            _thumbRt.antiAliasing = 4;
        }
    }

    /// <summary>
    /// Renders one object into the offscreen RT and sends the PNG as a `dev_thumb` event.
    /// The object is temporarily moved to the DevTools layer (and activated if authored
    /// hidden) so the thumbnail camera sees it alone on a transparent background, then
    /// everything is restored within the same frame.
    /// </summary>
    private void RenderThumb(DevObject obj)
    {
        if (obj == null) return;
        obj.ThumbDone = true;
        if (obj.Go == null)
        {
            SendThumbEvent(obj, null);
            return;
        }
        var renderers = obj.Go.GetComponentsInChildren<Renderer>(true);
        if (renderers == null || renderers.Length == 0)
        {
            obj.HasRenderer = false;
            SendThumbEvent(obj, null);
            return;
        }
        if (!TryGetWorldBounds(renderers, out Bounds bounds))
        {
            obj.HasRenderer = false;
            SendThumbEvent(obj, null);
            return;
        }

        bool wasActive = obj.Go.activeSelf;
        if (!wasActive) obj.Go.SetActive(true);

        // Layer isolation: save every transform's layer, move the whole hierarchy to the
        // DevTools layer, render, then restore exactly as found.
        var transforms = obj.Go.GetComponentsInChildren<Transform>(true);
        var savedLayers = new int[transforms.Length];
        for (int i = 0; i < transforms.Length; i++)
        {
            savedLayers[i] = transforms[i].gameObject.layer;
            transforms[i].gameObject.layer = ThumbLayer;
        }

        byte[] png = null;
        try
        {
            EnsureCameraAndRt();
            FrameCamera(bounds);
            _thumbCamera.targetTexture = _thumbRt;
            _thumbCamera.Render();
            _thumbCamera.targetTexture = null;

            RenderTexture.active = _thumbRt;
            var readback = new Texture2D(ThumbSize, ThumbSize, TextureFormat.RGBA32, false);
            readback.ReadPixels(new Rect(0, 0, ThumbSize, ThumbSize), 0, 0);
            readback.Apply();
            RenderTexture.active = null;
            png = readback.EncodeToPNG();
            UnityEngine.Object.Destroy(readback);
        }
        catch (Exception ex)
        {
            UmaYuIpcServer.Instance?.Log($"devtools thumbnail failed for {obj.Name}: {ex.Message}");
            png = null;
        }
        finally
        {
            for (int i = 0; i < transforms.Length; i++)
            {
                transforms[i].gameObject.layer = savedLayers[i];
            }
            if (!wasActive) obj.Go.SetActive(false);
        }

        obj.HasRenderer = png != null;
        SendThumbEvent(obj, png);
    }

    /// <summary>Positions the orthographic thumbnail camera to frame `bounds` from a fixed
    /// three-quarter view.</summary>
    private void FrameCamera(Bounds bounds)
    {
        var dir = new Vector3(0.55f, 0.4f, -1f).normalized;
        float fit = Mathf.Max(bounds.extents.x, Mathf.Max(bounds.extents.y, bounds.extents.z));
        float distance = fit * 3f + 2f;
        _thumbCamera.orthographicSize = Mathf.Max(fit * 1.2f, 0.05f);
        _thumbCamera.transform.position = bounds.center + dir * distance;
        _thumbCamera.transform.LookAt(bounds.center);
    }

    /// <summary>Computes the world bounds of the renderers, approximating skinned meshes
    /// through their shared mesh so it also works while the object is deactivated.</summary>
    private static bool TryGetWorldBounds(Renderer[] renderers, out Bounds bounds)
    {
        bounds = new Bounds(Vector3.zero, Vector3.zero);
        bool any = false;
        foreach (var r in renderers)
        {
            if (r == null) continue;
            Mesh mesh = null;
            if (r is SkinnedMeshRenderer smr) mesh = smr.sharedMesh;
            else if (r is MeshRenderer) mesh = r.GetComponent<MeshFilter>() != null
                ? r.GetComponent<MeshFilter>().sharedMesh
                : null;
            if (mesh == null) continue;
            var local = mesh.bounds;
            var matrix = r.transform.localToWorldMatrix;
            var center = matrix.MultiplyPoint(local.center);
            var extents = Vector3.Scale(local.extents, new Vector3(
                matrix.GetColumn(0).magnitude,
                matrix.GetColumn(1).magnitude,
                matrix.GetColumn(2).magnitude));
            var world = new Bounds(center, extents * 2f);
            if (!any) { bounds = world; any = true; }
            else bounds.Encapsulate(world);
        }
        return any;
    }

    /// <summary>Sends the `dev_thumb` event (empty `png_b64` = no thumbnail available).</summary>
    private void SendThumbEvent(DevObject obj, byte[] png)
    {
        if (UmaYuIpcServer.Instance == null) return;
        var evt = new JObject
        {
            ["evt"] = "dev_thumb",
            ["name"] = obj.Name,
            ["png_b64"] = png != null ? Convert.ToBase64String(png) : string.Empty,
        };
        UmaYuIpcServer.Instance.SendEventToClient(evt);
    }

    /// <summary>Frees the offscreen camera and render texture.</summary>
    private void DestroyThumbSession()
    {
        if (_thumbCamera != null)
        {
            UnityEngine.Object.Destroy(_thumbCamera.gameObject);
            _thumbCamera = null;
        }
        if (_thumbRt != null)
        {
            _thumbRt.Release();
            UnityEngine.Object.Destroy(_thumbRt);
            _thumbRt = null;
        }
    }

    /// <summary>Collects the CUTT object-track entries that resolve to a stage object, merging
    /// their authored renderEnable windows across worksheets.</summary>
    private void CollectStageObjects(Director director)
    {
        var tlc = director._liveTimelineControl;
        if (tlc == null || tlc.data == null || tlc.data.worksheetList == null) return;

        float totalFrames = director.totalTime > 0f
            ? director.totalTime * 60f
            : tlc.data.timeLength;

        var windowsByName = new Dictionary<string, List<Vector2>>();
        foreach (var sheet in tlc.data.worksheetList)
        {
            if (sheet == null) continue;
            if (sheet.objectList != null)
            {
                foreach (var objectEntry in sheet.objectList)
                {
                    if (objectEntry == null || objectEntry.keys == null
                        || string.IsNullOrEmpty(objectEntry.name)) continue;
                    if (!IsKnownStageObject(objectEntry.name)) continue;
                    var keys = objectEntry.keys;
                    if (keys.Count <= 0
                        || keys.HasAttribute(LiveTimelineKeyDataListAttr.Disable)
                        || !keys.EnablePlayModeTimeline(tlc.PlayMode)) continue;

                    float? openStart = null;
                    var list = keys.thisList;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var key = list[i];
                        if (key == null) continue;
                        if (key.renderEnable)
                        {
                            if (openStart == null) openStart = key.frame * LiveTimelineControl.kFrameToSec;
                        }
                        else if (openStart != null)
                        {
                            AddWindow(windowsByName, objectEntry.name,
                                openStart.Value, key.frame * LiveTimelineControl.kFrameToSec);
                            openStart = null;
                        }
                    }
                    if (openStart != null)
                    {
                        AddWindow(windowsByName, objectEntry.name,
                            openStart.Value, totalFrames * LiveTimelineControl.kFrameToSec);
                    }
                }
            }

            if (sheet.blinkLightList != null)
            {
                foreach (var blinkEntry in sheet.blinkLightList)
                {
                    if (blinkEntry == null || blinkEntry.keys == null
                        || string.IsNullOrEmpty(blinkEntry.name)) continue;
                    if (!IsKnownStageObject(blinkEntry.name)) continue;
                    var keys = blinkEntry.keys;
                    if (keys.Count <= 0
                        || keys.HasAttribute(LiveTimelineKeyDataListAttr.Disable)
                        || !keys.EnablePlayModeTimeline(tlc.PlayMode)) continue;

                    AddWindow(windowsByName, blinkEntry.name,
                        0f, totalFrames * LiveTimelineControl.kFrameToSec);
                }
            }
        }

        foreach (var pair in windowsByName)
        {
            string timelineName = pair.Key;
            string lookup = timelineName.Replace("(Clone)", "").Trim();
            if (!director._stageController.StageObjectMap.TryGetValue(lookup, out var go) &&
                !director._stageController.StageObjectMap.TryGetValue(timelineName, out go))
            {
                if (director._stageController.StageObjectUnitMap != null &&
                    director._stageController.StageObjectUnitMap.TryGetValue(lookup, out var unit) &&
                    unit != null && unit.ChildObjects != null)
                {
                    for (int c = 0; c < unit.ChildObjects.Length; c++)
                    {
                        var ch = unit.ChildObjects[c];
                        if (ch != null)
                        {
                            string chName = ch.name.Replace("(Clone)", "").Trim();
                            if (director._stageController.StageObjectMap.TryGetValue(chName, out go) && go != null)
                                break;
                        }
                    }
                }
            }
            _objects.Add(new DevObject
            {
                Name = lookup,
                Kind = "stage",
                Go = go,
                Windows = pair.Value,
                HasRenderer = HasRenderableMesh(go),
            });
        }
    }

    /// <summary>Merges a window into the per-object list, fusing overlapping/touching spans.</summary>
    private static void AddWindow(Dictionary<string, List<Vector2>> windowsByName, string name, float start, float end)
    {
        if (end <= start) return;
        if (!windowsByName.TryGetValue(name, out var list))
        {
            list = new List<Vector2>();
            windowsByName.Add(name, list);
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (start > list[i].y + 0.001f) continue;
            if (end < list[i].x - 0.001f) break;
            list[i] = new Vector2(Mathf.Min(list[i].x, start), Mathf.Max(list[i].y, end));
            return;
        }
        list.Add(new Vector2(start, end));
        list.Sort((a, b) => a.x.CompareTo(b.x));
    }

    /// <summary>Timeline object tracks are playable when the name resolves to a stage object
    /// (same gate as LiveTimelineControl.AlterUpdate_ObjectControl).</summary>
    private static bool IsKnownStageObject(string objectName)
    {
        if (string.IsNullOrEmpty(objectName)) return false;
        var controller = Director.instance != null ? Director.instance._stageController : null;
        if (controller == null) return false;
        if (controller.StageObjectMap != null &&
            (controller.StageObjectMap.ContainsKey(objectName)
             || controller.StageObjectMap.ContainsKey(objectName.Replace("(Clone)", "").Trim())))
        {
            return true;
        }
        return controller.StageObjectUnitMap != null && controller.StageObjectUnitMap.ContainsKey(objectName);
    }

    /// <summary>Collects the hand-held character prop instances via the read-only Director
    /// accessors, resolving authored windows from the active LiveSongProfile.</summary>
    private void CollectCharacterProps(Director director)
    {
        int count = director.LiveCharacterPropCount;
        for (int i = 0; i < count; i++)
        {
            if (!director.TryGetLiveCharacterProp(i, out var go, out int charaIndex,
                    out int majorId, out int minorId, out string jointName, out var windows))
            {
                continue;
            }

            if (windows == null)
            {
                windows = director.CurrentProfile.GetAuthoredPropWindows(majorId, charaIndex, jointName);
            }

            _objects.Add(new DevObject
            {
                Name = $"prop{majorId}_{minorId}@chara{charaIndex}@{jointName}",
                Kind = "chara_prop",
                Go = go,
                Windows = windows ?? new List<Vector2>(),
                HasRenderer = HasRenderableMesh(go),
            });
        }
    }

    /// <summary>Collects the performing characters themselves.</summary>
    private void CollectCharacters(Director director)
    {
        if (director.CharaContainerScript == null) return;
        for (int i = 0; i < director.CharaContainerScript.Count; i++)
        {
            var container = director.CharaContainerScript[i];
            if (container == null) continue;
            _objects.Add(new DevObject
            {
                Name = $"chara{i}",
                Kind = "chara",
                Go = container.gameObject,
                HasRenderer = HasRenderableMesh(container.gameObject),
            });
        }
    }

    /// <summary>Collects the profile-declared special prop and effect group (for example the
    /// Song 1156 doll and heart confetti) with their authored windows.</summary>
    private void CollectProfileSpecials(Director director)
    {
        var profile = director.CurrentProfile;

        var specialProp = profile.SpecialProp;
        var propInstance = director.SpecialPropInstance;
        if (specialProp != null && propInstance != null)
        {
            _objects.Add(new DevObject
            {
                Name = specialProp.Name,
                Kind = "chara_prop",
                Go = propInstance,
                Windows = FramesToWindows(specialProp.VisibleStartFrame, specialProp.VisibleEndFrame),
                HasRenderer = HasRenderableMesh(propInstance),
            });
        }

        var specialEffect = profile.SpecialEffect;
        if (specialEffect != null && director.SpecialEffectInstanceCount > 0)
        {
            _objects.Add(new DevObject
            {
                Name = specialEffect.Name,
                Kind = "effect",
                Go = director.GetSpecialEffectInstance(0),
                Windows = FramesToWindows(specialEffect.VisibleStartFrame, specialEffect.VisibleEndFrame),
                HasRenderer = false,
            });
        }
    }

    /// <summary>Collects the profile-declared live effect instances into the dev inventory.</summary>
    private void CollectProfileEffects(Director director)
    {
        int count = director.ProfileEffectCount;
        for (int i = 0; i < count; i++)
        {
            var go = director.GetProfileEffect(i);
            var name = director.GetProfileEffectName(i);
            var windows = director.GetProfileEffectWindows(i);
            if (go == null || string.IsNullOrEmpty(name)) continue;

            _objects.Add(new DevObject
            {
                Name = name,
                Kind = "effect",
                Go = go,
                Windows = windows != null ? new List<Vector2>(windows) : new List<Vector2>(),
                HasRenderer = HasRenderableMesh(go),
            });
        }
    }

    /// <summary>Converts one authored frame window to the inventory's seconds format.</summary>
    private static List<Vector2> FramesToWindows(float startFrame, float endFrame)
    {
        return new List<Vector2> { new Vector2(startFrame / 60f, endFrame / 60f) };
    }

    /// <summary>Whether the hierarchy carries at least one mesh renderer (renderable thumbnail).</summary>
    private static bool HasRenderableMesh(GameObject go)
    {
        if (go == null) return false;
        foreach (var r in go.GetComponentsInChildren<Renderer>(true))
        {
            if (r is SkinnedMeshRenderer smr && smr.sharedMesh != null) return true;
            if (r is MeshRenderer && r.GetComponent<MeshFilter>() != null
                && r.GetComponent<MeshFilter>().sharedMesh != null) return true;
        }
        return false;
    }
}

