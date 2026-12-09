using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Gallop.Live.Cutt;
using UnityEngine;

namespace Gallop.Live
{
    /// <summary>Drives the authored CUTT <c>effectList</c> tracks: every track prefab is
    /// instantiated once at load time, then played, stopped, positioned and tinted from the
    /// timeline keys so continuous playback, pausing and seeking all reproduce the authored
    /// frame. The prefab of a track is resolved from its authored name against the asset list;
    /// no song id, prefab list or frame window is hard-coded here.</summary>
    public class LiveEffectController : MonoBehaviour
    {
        /// <summary>Owner value the game writes for stage/world anchored effects.</summary>
        private const int OwnerStage = 18;

        /// <summary>Owner value the game writes for camera anchored effects.</summary>
        private const int OwnerCamera = 19;

        /// <summary>Occurrence spot every stage-owned key carries, and the neutral slot a
        /// character-owned key uses when its prefab is authored at the character root.</summary>
        private const int NeutralOccurrenceSpot = 9;

        /// <summary>Sockets a non-neutral authored occurrence spot resolves to. The CUTT spot index
        /// is a slot on the owner character, not a bone name; the face slots the character effects
        /// of this rig author against (nose, mouth, head) all live on the head socket, which is the
        /// only face socket the exported skeleton carries.</summary>
        private static readonly string[] FaceSpotJointCandidates = { "Head_attach", "Head" };

        /// <summary>Elapsed time below which a freshly activated system is left at frame zero
        /// instead of being simulated forward.</summary>
        private const float MinSimulateSeconds = 0.05f;

        /// <summary>Steady-state prewarm ceiling for looping systems: a genuine seek never
        /// simulates more than this many seconds (or one authored loop, when longer), so landing
        /// deep inside a song costs the same main-thread time as landing five seconds in.</summary>
        private const float MaxLoopSimulateSeconds = 5f;

        private static readonly int ColorPropertyId = Shader.PropertyToID("_Color");
        private static readonly int BaseColorPropertyId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorPowerPropertyId = Shader.PropertyToID("_ColorPower");

        /// <summary>Loaded state of one authored effect track.</summary>
        private sealed class EffectTrack
        {
            public string trackName;
            public GameObject instance;
            public readonly List<ParticleSystem> particles = new List<ParticleSystem>();
            public readonly List<Renderer> renderers = new List<Renderer>();
            public readonly MaterialPropertyBlock properties = new MaterialPropertyBlock();
            public Color appliedColor = new Color(-1f, -1f, -1f, -1f);
            public float appliedColorPower = -1f;
            public bool active;
            public int triggerFrame = int.MinValue;
            public int owner;
            public int occurrenceSpot;
            public string anchor;
            public string materialInfo;
        }

        /// <summary>Read-only state of one loaded effect track, reported through
        /// <c>dump_state.fx_effects</c> so a capture can prove which authored track is playing,
        /// what it is anchored to and where its instance sits.</summary>
        public struct EffectState
        {
            public string track;
            public string instance;
            public bool active;
            public int owner;
            public int occurrenceSpot;
            public string anchor;
            public Vector3 position;
            public int particles;
            public int renderers;
            public string materials;
        }

        private Director _director;
        private readonly Dictionary<LiveTimelineEffectData, EffectTrack> _tracks
            = new Dictionary<LiveTimelineEffectData, EffectTrack>();
        private readonly List<EffectTrack> _orderedTracks = new List<EffectTrack>();
        private bool _paused;
        private bool _stageFxEnabled = true;

        /// <summary>Number of authored effect tracks that resolved to a prefab and were
        /// instantiated.</summary>
        public int LoadedCount => _tracks.Count;

        /// <summary>Copies the state of every loaded authored effect track into
        /// <paramref name="states"/> for the read-only <c>dump_state.fx_effects</c> payload: the
        /// authored track, its resolved anchor rule, the authored owner/occurrence spot and the
        /// instance pose the key applied.</summary>
        public void CollectStates(List<EffectState> states)
        {
            if (states == null) return;

            for (int i = 0; i < _orderedTracks.Count; i++)
            {
                EffectTrack track = _orderedTracks[i];
                if (track == null || track.instance == null) continue;

                states.Add(new EffectState
                {
                    track = track.trackName,
                    instance = track.instance.name,
                    active = track.active,
                    owner = track.owner,
                    occurrenceSpot = track.occurrenceSpot,
                    anchor = track.anchor,
                    position = track.instance.transform.position,
                    particles = track.particles.Count,
                    renderers = track.renderers.Count,
                    materials = DescribeMaterials(track),
                });
            }
        }

        /// <summary>Compact description of the materials of one effect instance: material, shader
        /// and bound texture per renderer slot, plus the conversion result captured at load.</summary>
        private static string DescribeMaterials(EffectTrack track)
        {
            var parts = new List<string>();
            for (int i = 0; i < track.renderers.Count; i++)
            {
                Renderer renderer = track.renderers[i];
                if (renderer == null) continue;

                var materials = renderer.sharedMaterials;
                for (int m = 0; m < materials.Length; m++)
                {
                    Material material = materials[m];
                    if (material == null)
                    {
                        parts.Add("null");
                        continue;
                    }

                    Texture texture = material.HasProperty("_BaseMap") ? material.GetTexture("_BaseMap") : null;
                    if (texture == null && material.HasProperty("_MainTex")) texture = material.GetTexture("_MainTex");
                    parts.Add(
                        material.name + "/" +
                        (material.shader != null ? material.shader.name : "<null>") + "/" +
                        (texture != null ? texture.name : "no-tex") + "/" +
                        (material.HasProperty("_Color") ? material.GetColor("_Color").ToString() : "-"));
                }
            }

            string converted = string.IsNullOrEmpty(track.materialInfo) ? "converted=-" : "converted=" + track.materialInfo;
            return converted + ";slots=" + string.Join("|", parts);
        }

        /// <summary>Instantiates every effect prefab declared by the worksheets of
        /// <paramref name="control"/>. Missing assets are reported once and skipped; a track is
        /// only loaded once even when several worksheets reference it.</summary>
        public int Load(LiveTimelineControl control)
        {
            Clear();
            _director = Director.instance;

            if (control == null || control.data == null || control.data.worksheetList == null)
                return 0;

            int loaded = 0;
            var missing = new StringBuilder();
            var resolved = new StringBuilder();
            var materials = new StringBuilder();

            for (int w = 0; w < control.data.worksheetList.Count; w++)
            {
                LiveTimelineWorkSheet sheet = control.data.worksheetList[w];
                if (sheet == null || sheet.effectList == null) continue;

                for (int i = 0; i < sheet.effectList.Count; i++)
                {
                    LiveTimelineEffectData track = sheet.effectList[i];
                    if (track == null || track.keys == null || track.keys.Count <= 0) continue;
                    if (_tracks.ContainsKey(track)) continue;

                    GameObject prefab = ResolvePrefab(track.name);
                    if (prefab == null)
                    {
                        if (missing.Length > 0) missing.Append(',');
                        missing.Append(track.name);
                        continue;
                    }

                    GameObject instance = Instantiate(prefab, transform);
                    instance.name = prefab.name;
                    instance.transform.localPosition = Vector3.zero;
                    instance.transform.localRotation = Quaternion.identity;
                    instance.transform.localScale = Vector3.one;

                    string materialInfo = Director.SetupLiveEffectMaterialShaders(instance);

                    var state = new EffectTrack
                    {
                        trackName = track.name,
                        instance = instance,
                        materialInfo = materialInfo,
                    };
                    var systems = instance.GetComponentsInChildren<ParticleSystem>(true);
                    for (int p = 0; p < systems.Length; p++)
                    {
                        ParticleSystem system = systems[p];
                        ParticleSystem.MainModule main = system.main;
                        main.playOnAwake = false;
                        state.particles.Add(system);
                    }

                    var renderers = instance.GetComponentsInChildren<Renderer>(true);
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        state.renderers.Add(renderers[r]);
                    }

                    instance.SetActive(false);
                    _tracks.Add(track, state);
                    _orderedTracks.Add(state);

                    if (resolved.Length > 0) resolved.Append('|');
                    resolved.Append(track.name).Append("->").Append(prefab.name);
                    loaded++;

                    if (materials.Length > 0) materials.Append('|');
                    materials.Append(track.name).Append(':').Append(prefab.name).Append(':').Append(materialInfo);
                }
            }

            int musicId = _director != null ? _director.MusicId : 0;
            string message = string.Format(
                CultureInfo.InvariantCulture,
                "loaded={0};missing={1};{2}",
                loaded,
                missing.Length == 0 ? "-" : missing.ToString(),
                resolved.ToString());
            UmaYuTrace.Trace(UmaYuTrace.CategoryFx, musicId, 0.0, "effect_assets", "effectList prefab load", message);
            UmaYuTrace.Trace(
                UmaYuTrace.CategoryFx,
                musicId,
                0.0,
                "effect_materials",
                "URP conversion of authored effect materials",
                materials.Length == 0 ? "-" : materials.ToString());

            return loaded;
        }

        /// <summary>Publishes the playback state the particle systems have to follow. Particle
        /// systems cannot know whether the timeline is paused or whether stage FX are toggled off,
        /// so the owner pushes that state before the timeline evaluates a frame.</summary>
        public void SetPlaybackState(bool paused, bool stageFxEnabled)
        {
            _paused = paused;
            _stageFxEnabled = stageFxEnabled;
        }

        /// <summary>Destroys every instantiated effect prefab and forgets the loaded tracks.</summary>
        public void Clear()
        {
            foreach (KeyValuePair<LiveTimelineEffectData, EffectTrack> pair in _tracks)
            {
                EffectTrack track = pair.Value;
                if (track == null || track.instance == null) continue;

                for (int i = 0; i < track.particles.Count; i++)
                {
                    if (track.particles[i] != null)
                    {
                        track.particles[i].Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                }

                Destroy(track.instance);
            }

            _tracks.Clear();
            _orderedTracks.Clear();
        }

        /// <summary>Resolves the prefab of an authored track name through the shared asset-name
        /// resolution (authored name, <c>pfb_</c> prefixed name, file-name match).</summary>
        private static GameObject ResolvePrefab(string trackName)
        {
            UmaDatabaseEntry entry = Director.ResolveLiveAssetEntry(trackName);
            return entry != null ? entry.Get<GameObject>() : null;
        }

        /// <summary>Applies one resolved effect state to its instance. Called once per authored
        /// track and frame by <see cref="LiveTimelineControl"/>.</summary>
        public void Apply(ref EffectUpdateInfo info)
        {
            EffectTrack track;
            if (info.data == null || !_tracks.TryGetValue(info.data, out track) || track.instance == null)
                return;

            if (!_stageFxEnabled || !info.active)
            {
                Deactivate(track);
                return;
            }

            Transform anchor = ResolveAnchor(ref info, out string anchorPath);
            ApplyTransform(track.instance.transform, anchor, ref info);
            ApplyColor(track, info.color, info.colorPower);

            track.owner = info.owner;
            track.occurrenceSpot = info.occurrenceSpot;
            track.anchor = anchorPath;

            bool keyChanged = track.triggerFrame != info.keyFrame;
            bool retrigger = !track.active || info.seek || (keyChanged && info.restart);

            if (retrigger)
            {
                Restart(track, info.elapsed);
                track.triggerFrame = info.keyFrame;
            }
            else
            {
                // A continuation key (`0x80000`) that only moves the emitter keeps the running
                // simulation; restarting it would clear and re-simulate every particle whenever
                // the authored key changes.
                if (keyChanged) track.triggerFrame = info.keyFrame;
                if (_paused) Pause(track);
                else Resume(track);
            }

            track.active = true;
        }

        /// <summary>Anchor transform of an effect key: the authored stage object when the key
        /// names one, the active camera for the camera owner value, the authored occurrence spot of
        /// the owning formation slot (its head socket for the face slots, its container otherwise),
        /// and the stage root for world-owned effects. <paramref name="path"/> reports which rule
        /// answered, so a capture can prove the anchoring.</summary>
        private Transform ResolveAnchor(ref EffectUpdateInfo info, out string path)
        {
            path = "none";
            if (_director == null) return null;

            if (!string.IsNullOrEmpty(info.parentStageObjectName) &&
                _director._stageController != null &&
                _director._stageController.StageObjectMap.TryGetValue(info.parentStageObjectName, out var stageObject) &&
                stageObject != null)
            {
                path = "stage_object:" + info.parentStageObjectName;
                return stageObject.transform;
            }

            if (info.owner == OwnerCamera)
            {
                Camera camera = _director.ActiveCamera;
                path = "camera";
                return camera != null ? camera.transform : null;
            }

            if (info.owner != OwnerStage &&
                _director.CharaContainerScript != null &&
                info.owner >= 0 && info.owner < _director.CharaContainerScript.Count &&
                _director.CharaContainerScript[info.owner] != null)
            {
                var container = _director.CharaContainerScript[info.owner];
                if (info.occurrenceSpot != NeutralOccurrenceSpot)
                {
                    Transform socket = Director.FindCharacterJoint(container, FaceSpotJointCandidates);
                    if (socket != null)
                    {
                        path = "chara" + info.owner + ":spot" + info.occurrenceSpot + ":" + socket.name;
                        return socket;
                    }
                }

                path = "chara" + info.owner + ":root";
                return container.transform;
            }

            path = "stage";
            return _director._stageController != null ? _director._stageController.transform : null;
        }

        /// <summary>Places the instance from the authored offset. An axis whose owner link flag is
        /// set follows the anchor position; the other axes keep the authored world offset. The
        /// authored angle is applied in world space, or on top of the anchor rotation when the
        /// rotation is linked.</summary>
        private static void ApplyTransform(Transform target, Transform anchor, ref EffectUpdateInfo info)
        {
            if (target == null) return;

            Vector3 anchorPosition = anchor != null ? anchor.position : Vector3.zero;
            Vector3 position = info.offset;
            if (info.linkPositionX) position.x += anchorPosition.x;
            if (info.linkPositionY) position.y += anchorPosition.y;
            if (info.linkPositionZ) position.z += anchorPosition.z;

            Quaternion rotation = info.rotation;
            if (info.linkRotate && anchor != null) rotation = anchor.rotation * rotation;

            target.position = position;
            target.rotation = rotation;
            target.localScale = info.scale;
        }

        /// <summary>Writes the authored tint and power through a property block so the shared prefab
        /// materials are never mutated. The authored <c>colorPower</c> is the emission intensity of
        /// the key: it scales the tint alpha (0 fades the system out completely, which is how the
        /// authored steam/glow fades are keyed) and is also published as <c>_ColorPower</c> for
        /// shaders that read it. Unchanged values are skipped.</summary>
        private void ApplyColor(EffectTrack track, Color color, float colorPower)
        {
            if (track.renderers.Count == 0) return;

            Color tint = color;
            tint.a *= Mathf.Clamp01(colorPower);
            if (track.appliedColor == tint && Mathf.Approximately(track.appliedColorPower, colorPower)) return;

            track.appliedColor = tint;
            track.appliedColorPower = colorPower;

            for (int i = 0; i < track.renderers.Count; i++)
            {
                Renderer renderer = track.renderers[i];
                if (renderer == null) continue;

                renderer.GetPropertyBlock(track.properties);
                track.properties.SetColor(ColorPropertyId, tint);
                track.properties.SetColor(BaseColorPropertyId, tint);
                track.properties.SetFloat(ColorPowerPropertyId, colorPower);
                renderer.SetPropertyBlock(track.properties);
            }
        }

        /// <summary>Starts the systems of a track at the authored elapsed time, so a seek or a
        /// restart lands on the authored particle state instead of an empty emitter. <c>particles</c>
        /// already holds every system of the prefab hierarchy, so the calls never recurse into
        /// children; looping systems prewarm at most one authored loop / the steady-state ceiling
        /// and one-shot systems past their finite lifetime are stopped instead of simulated.</summary>
        private void Restart(EffectTrack track, float elapsed)
        {
            if (!track.instance.activeSelf) track.instance.SetActive(true);

            for (int i = 0; i < track.particles.Count; i++)
            {
                ParticleSystem system = track.particles[i];
                if (system == null) continue;

                ParticleSystem.MainModule main = system.main;
                system.Clear(false);

                if (main.loop)
                {
                    float prewarm = Mathf.Min(elapsed, Mathf.Max(main.duration, MaxLoopSimulateSeconds));
                    if (prewarm > MinSimulateSeconds) system.Simulate(prewarm, false, true);
                }
                else
                {
                    float lifetime = main.duration + main.startLifetime.constantMax;
                    if (elapsed > lifetime)
                    {
                        system.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                        continue;
                    }

                    if (elapsed > MinSimulateSeconds) system.Simulate(elapsed, false, true);
                }

                system.Play(false);
                if (_paused) system.Pause(false);
            }
        }

        /// <summary>Resumes the paused systems of an active track during normal playback.</summary>
        private static void Resume(EffectTrack track)
        {
            for (int i = 0; i < track.particles.Count; i++)
            {
                ParticleSystem system = track.particles[i];
                if (system != null && system.isPaused) system.Play(false);
            }
        }

        /// <summary>Freezes the running systems of an active track while the timeline is paused.</summary>
        private static void Pause(EffectTrack track)
        {
            for (int i = 0; i < track.particles.Count; i++)
            {
                ParticleSystem system = track.particles[i];
                if (system != null && system.isPlaying) system.Pause(false);
            }
        }

        /// <summary>Stops and hides a track: the authored key is stopped, parked or stage FX are
        /// toggled off.</summary>
        private static void Deactivate(EffectTrack track)
        {
            if (!track.active && track.instance != null && !track.instance.activeSelf) return;

            for (int i = 0; i < track.particles.Count; i++)
            {
                ParticleSystem system = track.particles[i];
                if (system != null) system.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            }

            if (track.instance != null) track.instance.SetActive(false);
            track.active = false;
            track.triggerFrame = int.MinValue;
        }
    }
}
